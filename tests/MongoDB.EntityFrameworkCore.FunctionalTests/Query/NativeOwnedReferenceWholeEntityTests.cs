/* Copyright 2023-present MongoDB Inc.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 * http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A whole-entity query over an entity with an owned single-reference navigation (auto-included by EF
/// convention) must go native: the gate admits the synthetic <c>Select(x => IncludeExpression(x, ownedNav))</c>.
/// </summary>
public class NativeOwnedReferenceWholeEntityTests(TemporaryDatabaseFixture database)
    : IClassFixture<TemporaryDatabaseFixture>
{
    private static SingleEntityDbContext<T> CreateContext<T>(
        TestCollection<T> collection, MongoQueryProvider mode, Action<ModelBuilder>? modelBuilderAction = null)
        where T : class
        => SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: modelBuilderAction,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

    private static SingleEntityDbContext<T> CreateContextWithLogging<T>(
        TestCollection<T> collection, MongoQueryProvider mode, Action<ModelBuilder>? modelBuilderAction,
        out SpyLoggerProvider spyLogger)
        where T : class
    {
        var (loggerFactory, provider) = SpyLoggerProvider.Create();
        spyLogger = provider;

        return SingleEntityDbContext.Create(
            collection,
            loggerFactory,
            modelBuilderAction: modelBuilderAction,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                b.EnableSensitiveDataLogging();
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });
    }

    private string UniqueCollectionName(string name)
        => TemporaryDatabaseFixtureBase.CreateCollectionName(name) + Guid.NewGuid().ToString("N")[..8];

    private class Blog
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public Address Address { get; set; } = null!;
    }

    private class Address
    {
        public string City { get; set; } = "";
        public string Zip { get; set; } = "";
    }

    private static readonly Action<ModelBuilder> BlogModel = mb => mb.Entity<Blog>().OwnsOne(b => b.Address);

    private TestCollection<Blog> SeedBlogs(string name)
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        coll.InsertMany([
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "Alpha" },
                { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } }
            },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "Beta" },
                { "Address", new BsonDocument { { "City", "LA" }, { "Zip", "90001" } } }
            },
        ]);
        return database.OpenCollection<Blog>(coll.CollectionNamespace.CollectionName);
    }

    [Fact]
    public void Owned_single_reference_whole_entity_goes_native()
    {
        var collection = SeedBlogs(nameof(Owned_single_reference_whole_entity_goes_native));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var results = db.Entities.AsNoTracking().ToList();

        Assert.Equal(2, results.Count);
        Assert.Contains(results, b => b.Title == "Alpha" && b.Address.City == "NYC");
        Assert.Contains(results, b => b.Title == "Beta" && b.Address.City == "LA");
    }

    [Fact]
    public void Owned_single_reference_whole_entity_with_root_where_goes_native()
    {
        var collection = SeedBlogs(nameof(Owned_single_reference_whole_entity_with_root_where_goes_native));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var results = db.Entities.AsNoTracking().Where(b => b.Title == "Alpha").ToList();

        var blog = Assert.Single(results);
        Assert.Equal("NYC", blog.Address.City);
    }

    [Fact]
    public void Owned_single_reference_whole_entity_with_root_orderby_goes_native()
    {
        var collection = SeedBlogs(nameof(Owned_single_reference_whole_entity_with_root_orderby_goes_native));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var results = db.Entities.AsNoTracking().OrderBy(b => b.Title).ToList();

        Assert.Equal(["Alpha", "Beta"], results.Select(b => b.Title));
        Assert.Equal("NYC", results[0].Address.City);
        Assert.Equal("LA", results[1].Address.City);
    }

    private class BlogWithTags
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public List<Tag> Tags { get; set; } = [];
    }

    private class Tag
    {
        public string Name { get; set; } = "";
    }

    private static readonly Action<ModelBuilder> BlogWithTagsModel = mb => mb.Entity<BlogWithTags>().OwnsMany(b => b.Tags);

    [Fact]
    public void Owned_collection_whole_entity_goes_native()
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(
            UniqueCollectionName(nameof(Owned_collection_whole_entity_goes_native)));
        coll.InsertOne(new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() }, { "Title", "Alpha" },
            { "Tags", new BsonArray { new BsonDocument("Name", "a"), new BsonDocument("Name", "b") } }
        });
        var collection = database.OpenCollection<BlogWithTags>(coll.CollectionNamespace.CollectionName);

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogWithTagsModel);

        var blog = Assert.Single(db.Entities.AsNoTracking().ToList());
        Assert.Equal("Alpha", blog.Title);
        Assert.Equal(["a", "b"], blog.Tags.Select(t => t.Name));
    }

    private class Order
    {
        public ObjectId Id { get; set; }
        public string OrderDescription { get; set; } = "";
        public ObjectId CustomerId { get; set; }
        public Customer Customer { get; set; } = null!;
    }

    private class Customer
    {
        public ObjectId Id { get; set; }
        public string FullName { get; set; } = "";
    }

    private static readonly Action<ModelBuilder> OrderCustomerModel = mb =>
        mb.Entity<Order>().HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);

    [Fact]
    public void Non_owned_reference_include_now_goes_native()
    {
        // A non-owned navigation's Include is not admitted by IsOwnedEmbeddedIncludeSelector's
        // !navigation.IsEmbedded() guard, but is picked up by the reference-Include recognizer
        // (TryConfirmReferenceInclude). Customer is required, so the inner $unwind drops the dangling row; the
        // resolvable row pins that the navigation is populated (an empty result alone would also match a broken query).
        var customersName = UniqueCollectionName(nameof(Non_owned_reference_include_now_goes_native)) + "Cust";
        var resolvableCustomerId = ObjectId.GenerateNewId();
        database.MongoDatabase.GetCollection<BsonDocument>(customersName).InsertOne(new BsonDocument
        {
            { "_id", resolvableCustomerId }, { "FullName", "Ada" }
        });

        var coll = database.MongoDatabase.GetCollection<BsonDocument>(
            UniqueCollectionName(nameof(Non_owned_reference_include_now_goes_native)));
        coll.InsertMany(
        [
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "OrderDescription", "Widget" },
                { "CustomerId", ObjectId.GenerateNewId() } // dangling: dropped by the inner $unwind.
            },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "OrderDescription", "Gadget" },
                { "CustomerId", resolvableCustomerId } // resolvable: kept, navigation populated.
            }
        ]);
        var collection = database.OpenCollection<Order>(coll.CollectionNamespace.CollectionName);

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly,
            mb =>
            {
                OrderCustomerModel(mb);
                mb.Entity<Customer>().ToCollection(customersName);
            });

        var results = db.Entities.AsNoTracking().Include(o => o.Customer).ToList();

        var kept = Assert.Single(results);
        Assert.Equal("Gadget", kept.OrderDescription);
        Assert.NotNull(kept.Customer);
        Assert.Equal("Ada", kept.Customer.FullName);
    }

    [Fact]
    public void Owned_single_reference_whole_entity_Single_returns_correct_entity()
    {
        var collection = SeedBlogs(nameof(Owned_single_reference_whole_entity_Single_returns_correct_entity));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var blog = db.Entities.AsNoTracking().Single(b => b.Title == "Alpha");

        Assert.Equal("Alpha", blog.Title);
        Assert.Equal("NYC", blog.Address.City);
    }

    [Fact]
    public void Owned_single_reference_whole_entity_First_returns_correct_entity()
    {
        var collection = SeedBlogs(nameof(Owned_single_reference_whole_entity_First_returns_correct_entity));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var blog = db.Entities.AsNoTracking().OrderBy(b => b.Title).First();

        Assert.Equal("Alpha", blog.Title);
        Assert.Equal("NYC", blog.Address.City);
    }

    [Fact]
    public void Present_owned_reference_materializes_stored_values()
    {
        var collection = SeedBlogs(nameof(Present_owned_reference_materializes_stored_values));

        using var db = CreateContext(collection, MongoQueryProvider.Native, BlogModel);
        var results = db.Entities.AsNoTracking().OrderBy(b => b.Title).ToList();

        Assert.Equal(
            [("Alpha", "NYC", "10001"), ("Beta", "LA", "90001")],
            results.Select(b => (b.Title, b.Address.City, b.Address.Zip)));
    }

    private class BlogOptionalAddress
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public Address? Address { get; set; }
    }

    private static readonly Action<ModelBuilder> BlogOptionalAddressModel = mb =>
    {
        mb.Entity<BlogOptionalAddress>().OwnsOne(b => b.Address);
        mb.Entity<BlogOptionalAddress>().Navigation(b => b.Address).IsRequired(false);
    };

    [Fact]
    public void Absent_owned_reference_yields_null()
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(
            UniqueCollectionName(nameof(Absent_owned_reference_yields_null)));
        coll.InsertMany([
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Title", "NoAddr" } },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "WithAddr" },
                { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } }
            }
        ]);
        var collection = database.OpenCollection<BlogOptionalAddress>(coll.CollectionNamespace.CollectionName);

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogOptionalAddressModel);
        var results = db.Entities.AsNoTracking().OrderBy(b => b.Title).ToList();

        Assert.Equal(
            [("NoAddr", null, null), ("WithAddr", "NYC", "10001")],
            results.Select(b => (b.Title, b.Address?.City, b.Address?.Zip)));
    }

    [Fact]
    public void Explicit_null_owned_reference_yields_null()
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(
            UniqueCollectionName(nameof(Explicit_null_owned_reference_yields_null)));
        coll.InsertMany([
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Title", "NullAddr" }, { "Address", BsonNull.Value } },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "WithAddr" },
                { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } }
            }
        ]);
        var collection = database.OpenCollection<BlogOptionalAddress>(coll.CollectionNamespace.CollectionName);

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogOptionalAddressModel);
        var results = db.Entities.AsNoTracking().OrderBy(b => b.Title).ToList();

        // Explicit BsonNull behaves like key-absent: both materialize a null navigation.
        Assert.Equal(
            [("NullAddr", null, null), ("WithAddr", "NYC", "10001")],
            results.Select(b => (b.Title, b.Address?.City, b.Address?.Zip)));
    }

    private class BlogRequiredAddress
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public Address Address { get; set; } = null!;
    }

    private static readonly Action<ModelBuilder> BlogRequiredAddressModel = mb =>
    {
        mb.Entity<BlogRequiredAddress>().OwnsOne(b => b.Address);
        mb.Entity<BlogRequiredAddress>().Navigation(b => b.Address).IsRequired();
    };

    [Fact]
    public void Required_owned_reference_missing_throws()
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(
            UniqueCollectionName(nameof(Required_owned_reference_missing_throws)));
        coll.InsertOne(new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Title", "NoAddr" } });
        var collection = database.OpenCollection<BlogRequiredAddress>(coll.CollectionNamespace.CollectionName);

        foreach (var mode in new[] { MongoQueryProvider.Native, MongoQueryProvider.NativeOnly })
        {
            using var db = CreateContext(collection, mode, BlogRequiredAddressModel);
            var ex = Assert.Throws<InvalidOperationException>(() => db.Entities.AsNoTracking().ToList());
            Assert.Contains("Field 'Address' required but not present", ex.Message);
        }
    }

    private class BlogNested
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public NestedAddress Address { get; set; } = null!;
    }

    private class NestedAddress
    {
        public string City { get; set; } = "";
        public Geo Geo { get; set; } = null!;
    }

    private class Geo
    {
        public double Lat { get; set; }
        public double Lng { get; set; }
    }

    private static readonly Action<ModelBuilder> BlogNestedModel = mb =>
        mb.Entity<BlogNested>().OwnsOne(b => b.Address, a => a.OwnsOne(x => x.Geo));

    [Fact]
    public void Nested_owned_reference_deep_values_are_read_and_goes_native()
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(
            UniqueCollectionName(nameof(Nested_owned_reference_deep_values_are_read_and_goes_native)));
        coll.InsertMany([
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "Alpha" },
                {
                    "Address", new BsonDocument
                    {
                        { "City", "NYC" },
                        { "Geo", new BsonDocument { { "Lat", 40.7 }, { "Lng", -74.0 } } }
                    }
                }
            },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "Beta" },
                {
                    "Address", new BsonDocument
                    {
                        { "City", "LA" },
                        { "Geo", new BsonDocument { { "Lat", 34.0 }, { "Lng", -118.2 } } }
                    }
                }
            }
        ]);
        var collection = database.OpenCollection<BlogNested>(coll.CollectionNamespace.CollectionName);

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogNestedModel);
        var results = db.Entities.AsNoTracking().OrderBy(b => b.Title).ToList();

        Assert.Equal(
            [("Alpha", "NYC", 40.7, -74.0), ("Beta", "LA", 34.0, -118.2)],
            results.Select(b => (b.Title, b.Address.City, b.Address.Geo.Lat, b.Address.Geo.Lng)));
    }

    private class BlogTwoAddresses
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public Address HomeAddress { get; set; } = null!;
        public Address WorkAddress { get; set; } = null!;
    }

    private static readonly Action<ModelBuilder> BlogTwoAddressesModel = mb =>
    {
        mb.Entity<BlogTwoAddresses>().OwnsOne(b => b.HomeAddress);
        mb.Entity<BlogTwoAddresses>().OwnsOne(b => b.WorkAddress);
    };

    [Fact]
    public void Shared_type_owned_references_read_their_own_values()
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(
            UniqueCollectionName(nameof(Shared_type_owned_references_read_their_own_values)));
        coll.InsertOne(new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() }, { "Title", "Alpha" },
            { "HomeAddress", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } },
            { "WorkAddress", new BsonDocument { { "City", "SF" }, { "Zip", "94105" } } }
        });
        var collection = database.OpenCollection<BlogTwoAddresses>(coll.CollectionNamespace.CollectionName);

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogTwoAddressesModel);
        var blog = db.Entities.AsNoTracking().Single();

        Assert.Equal(("NYC", "10001"), (blog.HomeAddress.City, blog.HomeAddress.Zip));
        Assert.Equal(("SF", "94105"), (blog.WorkAddress.City, blog.WorkAddress.Zip));
    }

    [Fact]
    public void Tracked_owned_reference_query_tracks_entities_and_round_trips_mutation()
    {
        var collection = SeedBlogs(nameof(Tracked_owned_reference_query_tracks_entities_and_round_trips_mutation));

        using (var db = CreateContext(collection, MongoQueryProvider.Native, BlogModel))
        {
            var results = db.Entities.OrderBy(b => b.Title).ToList();

            Assert.Equal(2, results.Count);
            Assert.Equal(2, db.ChangeTracker.Entries<Blog>().Count());

            var alpha = results.Single(b => b.Title == "Alpha");
            alpha.Address.City = "Brooklyn";
            db.SaveChanges();
        }

        using (var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel))
        {
            var alpha = db.Entities.AsNoTracking().Single(b => b.Title == "Alpha");
            Assert.Equal("Brooklyn", alpha.Address.City);
        }
    }

    [Fact]
    public void Owned_single_reference_flat_shape_streams_and_returns_stored_values()
    {
        var collection = SeedBlogs(nameof(Owned_single_reference_flat_shape_streams_and_returns_stored_values));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);
        var results = db.Entities.AsNoTracking().OrderBy(b => b.Title).ToList();

        Assert.Equal(
            [("Alpha", "NYC", "10001"), ("Beta", "LA", "90001")],
            results.Select(b => (b.Title, b.Address.City, b.Address.Zip)));
    }

    private class BlogMixed
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public Address Address { get; set; } = null!;
        public List<Tag> Tags { get; set; } = [];
    }

    private static readonly Action<ModelBuilder> BlogMixedModel = mb =>
    {
        mb.Entity<BlogMixed>().OwnsOne(b => b.Address);
        mb.Entity<BlogMixed>().OwnsMany(b => b.Tags);
    };

    [Fact]
    public void Mixed_owned_reference_and_owned_collection_goes_native_under_NativeOnly()
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(
            UniqueCollectionName(nameof(Mixed_owned_reference_and_owned_collection_goes_native_under_NativeOnly)));
        coll.InsertOne(new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() }, { "Title", "Alpha" },
            { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } },
            { "Tags", new BsonArray { new BsonDocument("Name", "a") } }
        });
        var collection = database.OpenCollection<BlogMixed>(coll.CollectionNamespace.CollectionName);

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogMixedModel);

        // The admit predicate accepts every embedded navigation in the auto-include chain, reference and collection.
        var blog = Assert.Single(db.Entities.AsNoTracking().ToList());
        Assert.Equal("NYC", blog.Address.City);
        Assert.Equal(["a"], blog.Tags.Select(t => t.Name));
    }

    // Owned reference entity leaf inside a projection (see TryGetOwnedReferenceNavigationLeaf).

    [Fact]
    public void Owned_reference_entity_leaf_beside_field_leaf_goes_native_and_reads_correct_values()
    {
        var collection = SeedBlogs(nameof(Owned_reference_entity_leaf_beside_field_leaf_goes_native_and_reads_correct_values));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var results = db.Entities.AsNoTracking()
            .Select(b => new { b.Address, b.Title })
            .OrderBy(r => r.Title)
            .ToList();

        Assert.Equal(2, results.Count);
        Assert.Equal("Alpha", results[0].Title);
        Assert.Equal("NYC", results[0].Address.City);
        Assert.Equal("10001", results[0].Address.Zip);
        Assert.Equal("Beta", results[1].Title);
        Assert.Equal("LA", results[1].Address.City);
    }

    [Fact]
    public void Owned_reference_entity_leaf_beside_field_leaf_emits_expected_project_stage_with_retained_id()
    {
        var collection = SeedBlogs(nameof(Owned_reference_entity_leaf_beside_field_leaf_emits_expected_project_stage_with_retained_id));
        using var db = CreateContextWithLogging(collection, MongoQueryProvider.NativeOnly, BlogModel, out var spyLogger);

        _ = db.Entities.AsNoTracking().Select(b => new { b.Address, b.Title }).ToList();

        // The nav's document path as the alias, the field sibling by name, and the retained owner _id that the owned
        // element's shadow-key read requires.
        spyLogger.AssertExecutedMqlContains("{ \"$project\" : { \"Address\" : \"$Address\", \"Title\" : \"$Title\", \"_id\" : \"$_id\" } }");
    }

    [Fact]
    public void Owned_reference_entity_leaf_reads_stored_values_in_every_row()
    {
        var collection = SeedBlogs(nameof(Owned_reference_entity_leaf_reads_stored_values_in_every_row));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);
        var results = db.Entities.AsNoTracking().Select(b => new { b.Address, b.Title })
            .OrderBy(r => r.Title)
            .ToList()
            .Select(r => (r.Title, r.Address.City, r.Address.Zip)).ToList();

        Assert.Equal([("Alpha", "NYC", "10001"), ("Beta", "LA", "90001")], results);
    }

    // Guards the unconditional _id / DocumentPath-alias-override registration in
    // NativeProjectionBinder.TryPopulateNativeProjection: reverting it breaks this shape silently. Uses a
    // parameterized StartsWith to exercise a genuine query parameter.
    [Fact]
    public void Field_sibling_projection_behind_a_parameterized_where_reads_correct_values()
    {
        var collection = SeedBlogs(nameof(Field_sibling_projection_behind_a_parameterized_where_reads_correct_values));
        var titlePrefix = "A"; // a captured local, not a constant — a genuine query parameter

        using (var nativeOnly = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel))
        {
            var nativeOnlyResults = nativeOnly.Entities.AsNoTracking()
                .Where(b => b.Title.StartsWith(titlePrefix))
                .Select(b => new { b.Address, b.Title })
                .ToList();

            var nativeOnlyRow = Assert.Single(nativeOnlyResults);
            Assert.Equal("Alpha", nativeOnlyRow.Title);
            Assert.Equal("NYC", nativeOnlyRow.Address.City);
            Assert.Equal("10001", nativeOnlyRow.Address.Zip);
        }

        using (var native = CreateContext(collection, MongoQueryProvider.Native, BlogModel))
        {
            var results = native.Entities.AsNoTracking()
                .Where(b => b.Title.StartsWith(titlePrefix))
                .Select(b => new { b.Address, b.Title })
                .ToList();

            var row = Assert.Single(results);
            Assert.Equal("Alpha", row.Title);
            Assert.Equal("NYC", row.Address.City);
            Assert.Equal("10001", row.Address.Zip);
        }
    }

    // A renamed member ("Addr") stages the owned element under its own name with a DocumentPath alias override
    // (member -> element), as an array leaf does, so the alias-addressed shaper and a whole-document read use the
    // same element.
    [Fact]
    public void Renamed_owned_reference_entity_leaf_goes_native_and_reads_correct_values()
    {
        var collection = SeedBlogs(nameof(Renamed_owned_reference_entity_leaf_goes_native_and_reads_correct_values));

        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(collection, mode, BlogModel);
            var results = db.Entities.AsNoTracking().Select(b => new { Addr = b.Address, b.Title })
                .OrderBy(r => r.Title).ToList();

            Assert.Equal(2, results.Count);
            Assert.Equal("NYC", results[0].Addr.City);
            Assert.Equal("LA", results[1].Addr.City);
        }
    }

    // `Address` (a scalar member) shares its name with the element the renamed leaf is staged under: the duplicate alias
    // declines the server projection, and the client reads both from the whole document.
    [Fact]
    public void Renamed_owned_reference_entity_leaf_colliding_with_another_alias()
    {
        var collection = SeedBlogs(nameof(Renamed_owned_reference_entity_leaf_colliding_with_another_alias));

        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(collection, mode, BlogModel);
            var results = db.Entities.AsNoTracking().OrderBy(b => b.Title).Select(b => new { Address = b.Title, Addr = b.Address }).ToList();

            Assert.Equal(2, results.Count);
            Assert.Equal("NYC", results[0].Addr.City);
            Assert.Equal("LA", results[1].Addr.City);
        }
    }

    // A nav-entity leaf mixed with a computed leaf (no document path) declines the whole projection. Expected, not a gap.
    private class BlogWithRank
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public int Rank { get; set; }
        public Address Address { get; set; } = null!;
    }

    private static readonly Action<ModelBuilder> BlogWithRankModel = mb => mb.Entity<BlogWithRank>().OwnsOne(b => b.Address);

    private TestCollection<BlogWithRank> SeedBlogsWithRank(string name)
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        coll.InsertOne(new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() }, { "Title", "Alpha" }, { "Rank", 3 },
            { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } }
        });
        return database.OpenCollection<BlogWithRank>(coll.CollectionNamespace.CollectionName);
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Owned_reference_entity_leaf_beside_computed_leaf(MongoQueryProvider mode)
    {
        var collection = SeedBlogsWithRank(
            nameof(Owned_reference_entity_leaf_beside_computed_leaf) + mode);

        using var db = CreateContext(collection, mode, BlogWithRankModel);
        var result = Assert.Single(
            db.Entities.AsNoTracking().Select(b => new { b.Address, Total = b.Rank * b.Rank }).ToList());
        Assert.Equal("NYC", result.Address.City);
        Assert.Equal(9, result.Total);
    }

    // Two sides with the same selector are combined as documents, before the Select (#252), so the owner's _id isn't compared.

    [Fact]
    public void Owned_reference_entity_leaf_in_anonymous_type_with_Concat_under_NativeOnly()
    {
        var collection = SeedBlogs(nameof(Owned_reference_entity_leaf_in_anonymous_type_with_Concat_under_NativeOnly));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var rows =
            db.Entities.AsNoTracking().Where(b => b.Title == "Alpha").Select(b => new { b.Title, b.Address })
                .Concat(db.Entities.AsNoTracking().Select(b => new { b.Title, b.Address }))
                .ToList();

        Assert.Equal(["Alpha NYC 10001", "Alpha NYC 10001", "Beta LA 90001"], rows.Select(r => $"{r.Title} {r.Address.City} {r.Address.Zip}").Order());
    }

    [Fact]
    public void Owned_reference_entity_leaf_in_anonymous_type_with_Union_under_NativeOnly()
    {
        var collection = SeedBlogs(nameof(Owned_reference_entity_leaf_in_anonymous_type_with_Union_under_NativeOnly));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var rows =
            db.Entities.AsNoTracking().Select(b => new { b.Title, b.Address })
                .Union(db.Entities.AsNoTracking().Select(b => new { b.Title, b.Address }))
                .ToList();

        Assert.Equal(["Alpha NYC 10001", "Beta LA 90001"], rows.Select(r => $"{r.Title} {r.Address.City} {r.Address.Zip}").Order());
    }

    [Fact]
    public void Owned_reference_entity_leaf_in_anonymous_type_with_Distinct_under_NativeOnly()
    {
        var collection = SeedBlogs(nameof(Owned_reference_entity_leaf_in_anonymous_type_with_Distinct_under_NativeOnly));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var rows = db.Entities.AsNoTracking().Select(b => new { b.Address }).Distinct().ToList();

        Assert.Equal(["LA 90001", "NYC 10001"], rows.Select(r => r.Address.City + " " + r.Address.Zip).Order());
    }

    // Two blogs with equal Title and Address, which a dedup including the owner _id would keep apart.
    [Fact]
    public void Owned_reference_entity_leaf_beside_field_leaf_Distinct_ignores_the_owner_under_NativeOnly()
    {
        var collection = SeedDuplicateBlogs(nameof(Owned_reference_entity_leaf_beside_field_leaf_Distinct_ignores_the_owner_under_NativeOnly));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var row = Assert.Single(db.Entities.AsNoTracking().Select(b => new { b.Title, b.Address }).Distinct().ToList());

        Assert.Equal(("Same", "NYC", "10001"), (row.Title, row.Address.City, row.Address.Zip));
    }

    // An owned object can only be tracked with its owner, as in EF Core's other providers.
    [Fact]
    public void Owned_reference_entity_leaf_Concat_with_tracking_throws()
    {
        var collection = SeedDuplicateBlogs(nameof(Owned_reference_entity_leaf_Concat_with_tracking_throws));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            db.Entities.Select(b => new { b.Title, b.Address })
                .Concat(db.Entities.Select(b => new { b.Title, b.Address }))
                .ToList());

        Assert.Contains("owned entity without a corresponding owner", exception.Message);
    }

    [Fact]
    public void Owned_reference_entity_leaf_Concat_with_identity_resolution_keeps_every_row()
    {
        var collection = SeedDuplicateBlogs(nameof(Owned_reference_entity_leaf_Concat_with_identity_resolution_keeps_every_row));
        database.MongoDatabase.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName).InsertOne(new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() }, { "Title", "Other" },
            { "Address", new BsonDocument { { "City", "LA" }, { "Zip", "90001" } } }
        });
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogModel);

        var rows = db.Entities.AsNoTrackingWithIdentityResolution().Select(b => new { b.Title, b.Address })
            .Concat(db.Entities.Select(b => new { b.Title, b.Address }))
            .ToList();

        Assert.Equal(
            ["Other LA 90001", "Other LA 90001", .. Enumerable.Repeat("Same NYC 10001", 4)],
            rows.Select(r => $"{r.Title} {r.Address.City} {r.Address.Zip}").Order());
    }

    private TestCollection<Blog> SeedDuplicateBlogs(string name)
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        coll.InsertMany([
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "Same" },
                { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } }
            },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "Same" },
                { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } }
            },
        ]);
        return database.OpenCollection<Blog>(coll.CollectionNamespace.CollectionName);
    }

    [Fact]
    public void Owned_collection_leaf_in_anonymous_type_with_Concat_under_NativeOnly()
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(
            nameof(Owned_collection_leaf_in_anonymous_type_with_Concat_under_NativeOnly)));
        coll.InsertMany([
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "Alpha" },
                { "Tags", new BsonArray { new BsonDocument("Name", "a1"), new BsonDocument("Name", "a2") } }
            },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Title", "Beta" },
                { "Tags", new BsonArray { new BsonDocument("Name", "b1") } }
            },
        ]);
        var collection = database.OpenCollection<BlogWithTags>(coll.CollectionNamespace.CollectionName);
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, BlogWithTagsModel);

        var rows =
            db.Entities.AsNoTracking().Where(b => b.Title == "Alpha").Select(b => new { b.Title, b.Tags })
                .Concat(db.Entities.AsNoTracking().Where(b => b.Title == "Beta").Select(b => new { b.Title, b.Tags }))
                .ToList();

        Assert.Equal(["Alpha: a1, a2", "Beta: b1"], rows.Select(r => $"{r.Title}: {string.Join(", ", r.Tags.Select(t => t.Name))}").Order());
    }

    private class StringKeyedBlog
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public Address Address { get; set; } = null!;
    }

    [Fact]
    public void Owned_reference_entity_leaf_with_string_owner_key_in_anonymous_type_with_Union_under_NativeOnly()
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(
            nameof(Owned_reference_entity_leaf_with_string_owner_key_in_anonymous_type_with_Union_under_NativeOnly)));
        coll.InsertMany([
            new BsonDocument
            {
                { "_id", "a" }, { "Title", "Alpha" },
                { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } }
            },
            new BsonDocument
            {
                { "_id", "b" }, { "Title", "Beta" },
                { "Address", new BsonDocument { { "City", "LA" }, { "Zip", "90001" } } }
            },
        ]);
        var collection = database.OpenCollection<StringKeyedBlog>(coll.CollectionNamespace.CollectionName);
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, mb => mb.Entity<StringKeyedBlog>().OwnsOne(b => b.Address));

        var rows =
            db.Entities.AsNoTracking().Where(b => b.Title == "Alpha").Select(b => new { b.Title, b.Address })
                .Union(db.Entities.AsNoTracking().Where(b => b.Title == "Beta").Select(b => new { b.Title, b.Address }))
                .ToList();

        Assert.Equal(["Alpha NYC 10001", "Beta LA 90001"], rows.Select(r => $"{r.Title} {r.Address.City} {r.Address.Zip}").Order());
    }
}
