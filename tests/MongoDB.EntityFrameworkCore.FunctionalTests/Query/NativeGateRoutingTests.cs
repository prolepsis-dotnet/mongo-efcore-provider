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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Native-gate parity tests for mis-routing: the gate claiming a query is native-eligible when the native
/// pipeline can't reproduce LINQ semantics. Each shape gets a results test (hand-written expectations under
/// <see cref="MongoQueryProvider.Native"/>) and a routing test under
/// <see cref="MongoQueryProvider.NativeOnly"/>, the only reliable routing signal (MQL shape can't prove it).
/// </summary>
public class NativeGateRoutingTests(TemporaryDatabaseFixture database)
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

    /// <summary>Asserts <paramref name="query"/> returns <paramref name="expected"/> (order-sensitive) under Native.</summary>
    private void AssertResults<T, TResult>(
        TestCollection<T> collection,
        Func<IQueryable<T>, IEnumerable<TResult>> query,
        IEnumerable<TResult> expected,
        Action<ModelBuilder>? modelBuilderAction = null)
        where T : class
    {
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, modelBuilderAction);
        Assert.Equal(expected, query(db.Entities).ToList());
    }

    /// <summary>Whether <paramref name="query"/> runs under NativeOnly (false on <see cref="NativeTranslationNotSupportedException"/>).</summary>
    private bool WentNative<T, TResult>(
        TestCollection<T> collection,
        Func<IQueryable<T>, IEnumerable<TResult>> query,
        Action<ModelBuilder>? modelBuilderAction = null)
        where T : class
    {
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, modelBuilderAction);
        try
        {
            _ = query(db.Entities).ToList();
            return true;
        }
        catch (NativeTranslationNotSupportedException)
        {
            return false;
        }
    }

    private string UniqueCollectionName(string name)
        => TemporaryDatabaseFixtureBase.CreateCollectionName(name) + Guid.NewGuid().ToString("N")[..8];

    // A.1 string stored as ObjectId: the constant must serialize through the property serializer.

    private class StringIdEntity
    {
        public ObjectId Id { get; set; }
        public string StringId { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private TestCollection<StringIdEntity> SeedStringId(string name, out string targetStringId)
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        var target = ObjectId.GenerateNewId();
        targetStringId = target.ToString();
        coll.InsertMany([
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "StringId", target }, { "Name", "Alice" } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "StringId", ObjectId.GenerateNewId() }, { "Name", "Bob" } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "StringId", ObjectId.GenerateNewId() }, { "Name", "Carol" } },
        ]);
        return database.OpenCollection<StringIdEntity>(coll.CollectionNamespace.CollectionName);
    }

    private static readonly Action<ModelBuilder> StringIdModel = mb =>
        mb.Entity<StringIdEntity>().Property(e => e.StringId).HasBsonRepresentation(BsonType.ObjectId);

    [Fact]
    public void A_string_as_objectId_where_equals_results()
    {
        var collection = SeedStringId(nameof(A_string_as_objectId_where_equals_results), out var target);
        AssertResults(collection, q => q.Where(e => e.StringId == target).Select(e => e.Name), ["Alice"], StringIdModel);
    }

    [Fact]
    public void A_string_as_objectId_where_equals_routing()
    {
        var collection = SeedStringId(nameof(A_string_as_objectId_where_equals_routing), out var target);
        Assert.True(WentNative(collection, q => q.Where(e => e.StringId == target).ToList(), StringIdModel));
    }

    // A.2 enum stored as string via HasConversion<string>().

    private enum Status { Active, Suspended, Closed }

    private class EnumEntity
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = "";
        public Status Status { get; set; }
    }

    private TestCollection<EnumEntity> SeedEnum(string name)
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        coll.InsertMany([
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "Alice" }, { "Status", "Active" } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "Bob" }, { "Status", "Closed" } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "Carol" }, { "Status", "Suspended" } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "Dave" }, { "Status", "Active" } },
        ]);
        return database.OpenCollection<EnumEntity>(coll.CollectionNamespace.CollectionName);
    }

    private static readonly Action<ModelBuilder> EnumModel = mb =>
        mb.Entity<EnumEntity>().Property(e => e.Status).HasConversion<string>();

    [Fact]
    public void A_enum_as_string_where_equals_results()
    {
        var collection = SeedEnum(nameof(A_enum_as_string_where_equals_results));
        AssertResults(collection,
            q => q.Where(e => e.Status == Status.Active).OrderBy(e => e.Name).Select(e => e.Name), ["Alice", "Dave"], EnumModel);
    }

    // Sorting an enum stored as its name would order alphabetically ("Active" < "Closed" < "Suspended"), not by the
    // enum's value as C# does, so it is refused (EF-337, StoredOrdering); equality above still works.
    [Fact]
    public void A_enum_as_string_order_by_is_refused()
    {
        var collection = SeedEnum(nameof(A_enum_as_string_order_by_is_refused));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, EnumModel);
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Entities.OrderBy(e => e.Status).ThenBy(e => e.Name).Select(e => e.Name).ToList());
    }

    [Fact]
    public void A_enum_as_string_where_equals_routing()
    {
        var collection = SeedEnum(nameof(A_enum_as_string_where_equals_routing));
        // EF emits `(int)e.Status == (int)Status.Active`; the convert to the enum's underlying type is identity-like
        // (IsIdentityLikeConvert), so the constant keeps the property's serializer and renders "Active", matching
        // the string-stored rows.
        Assert.True(WentNative(collection, q => q.Where(e => e.Status == Status.Active).ToList(), EnumModel));
    }


    private class PersonWithAddress
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = "";
        public Address Address { get; set; } = null!;
    }

    private class Address
    {
        public string City { get; set; } = "";
        public string Zip { get; set; } = "";
    }

    private TestCollection<PersonWithAddress> SeedAddress(string name)
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        coll.InsertMany([
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Name", "Alice" },
                { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10001" } } }
            },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Name", "Bob" },
                { "Address", new BsonDocument { { "City", "LA" }, { "Zip", "90001" } } }
            },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Name", "Carol" },
                { "Address", new BsonDocument { { "City", "NYC" }, { "Zip", "10002" } } }
            },
        ]);
        return database.OpenCollection<PersonWithAddress>(coll.CollectionNamespace.CollectionName);
    }

    private static readonly Action<ModelBuilder> AddressModel = mb =>
        mb.Entity<PersonWithAddress>().OwnsOne(p => p.Address);

    [Fact]
    public void B_owned_subproperty_where_equals_results()
    {
        var collection = SeedAddress(nameof(B_owned_subproperty_where_equals_results));
        AssertResults(collection,
            q => q.Where(e => e.Address.City == "NYC").OrderBy(e => e.Name).Select(e => e.Name), ["Alice", "Carol"], AddressModel);
    }

    [Fact]
    public void B_owned_subproperty_order_by_results()
    {
        var collection = SeedAddress(nameof(B_owned_subproperty_order_by_results));
        AssertResults(collection,
            q => q.OrderBy(e => e.Address.City).ThenBy(e => e.Name).Select(e => e.Name), ["Bob", "Alice", "Carol"], AddressModel);
    }

    [Fact]
    public void B_owned_subproperty_where_equals_routing()
    {
        var collection = SeedAddress(nameof(B_owned_subproperty_where_equals_routing));
        Assert.True(WentNative(collection, q => q.Where(e => e.Address.City == "NYC").ToList(), AddressModel));
    }

    [Fact]
    public void B_owned_subproperty_order_by_routing()
    {
        var collection = SeedAddress(nameof(B_owned_subproperty_order_by_routing));
        Assert.True(WentNative(collection,
            q => q.OrderBy(e => e.Address.City).ThenBy(e => e.Name).ToList(), AddressModel));
    }

    [Fact]
    public void B_owned_subproperty_projection_now_goes_native()
    {
        var collection = SeedAddress(nameof(B_owned_subproperty_projection_now_goes_native));
        // A single owned-scalar leaf (e.Address.City) goes native through the shared TryResolveMember gate that
        // NativeProjectionBinder.TryTranslateLeaf uses; see the results test below.
        Assert.True(WentNative(collection, q => q.Select(e => new { e.Address.City }), AddressModel));
    }

    [Fact]
    public void B_owned_entity_projection_tracking_query_throws_EFCore_guard()
    {
        // Projecting the whole owned entity (e.Address) goes native, but a tracking query projecting an owned entity
        // without its owner is rejected by EF Core's InjectStructuralTypeMaterializers guard in every mode.
        var collection = SeedAddress(nameof(B_owned_entity_projection_tracking_query_throws_EFCore_guard));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, AddressModel);

        var ex = Assert.Throws<InvalidOperationException>(
            () => db.Entities.Select(e => new { e.Address }).ToList());
        Assert.Contains("owned entities cannot be tracked without their owner", ex.Message);
    }

    [Fact]
    public void B_owned_entity_projection_no_tracking_goes_native_under_NativeOnly()
    {
        var collection = SeedAddress(nameof(B_owned_entity_projection_no_tracking_goes_native_under_NativeOnly));
        Assert.True(WentNative(
            collection, q => q.AsNoTracking().Select(e => new { e.Address }), AddressModel));
    }

    [Fact]
    public void B_owned_subproperty_projection_results()
    {
        var collection = SeedAddress(nameof(B_owned_subproperty_projection_results));
        AssertResults(collection,
            q => q.OrderBy(e => e.Name).Select(e => new { e.Name, e.Address.City }),
            [new { Name = "Alice", City = "NYC" }, new { Name = "Bob", City = "LA" }, new { Name = "Carol", City = "NYC" }],
            AddressModel);
    }

    // Highest mis-routing risk: dropping the implicit discriminator $match for a derived-type query returns sibling rows.

    private class Animal
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = "";
    }

    private class Cat : Animal
    {
        public int Whiskers { get; set; }
    }

    private class Dog : Animal
    {
        public string Breed { get; set; } = "";
    }

    private TestCollection<Animal> SeedTph(string name)
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        coll.InsertMany([
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "_t", "Cat" }, { "Name", "Felix" }, { "Whiskers", 12 } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "_t", "Dog" }, { "Name", "Rex" }, { "Breed", "Lab" } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "_t", "Cat" }, { "Name", "Whiskers" }, { "Whiskers", 8 } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "_t", "Dog" }, { "Name", "Felix" }, { "Breed", "Pug" } },
        ]);
        return database.OpenCollection<Animal>(coll.CollectionNamespace.CollectionName);
    }

    private static readonly Action<ModelBuilder> TphModel = mb =>
    {
        mb.Entity<Animal>().HasDiscriminator<string>("_t")
            .HasValue<Animal>("Animal")
            .HasValue<Cat>("Cat")
            .HasValue<Dog>("Dog");
        mb.Entity<Cat>();
        mb.Entity<Dog>();
    };

    [Fact]
    public void C_tph_base_predicate_results()
    {
        var collection = SeedTph(nameof(C_tph_base_predicate_results));
        // The base set has no implicit discriminator, so both "Felix" rows (Cat and Dog) return, in insertion order.
        // Type tags are computed client-side (GetType() isn't server-translatable).
        AssertResults(collection,
            q => q.Where(b => b.Name == "Felix").OrderBy(b => b.Id).AsEnumerable()
                .Select(b => b.Name + ":" + b.GetType().Name),
            ["Felix:Cat", "Felix:Dog"],
            TphModel);
    }

    [Fact]
    public void C_tph_base_predicate_routing()
    {
        var collection = SeedTph(nameof(C_tph_base_predicate_routing));
        Assert.True(WentNative(collection,
            q => q.Where(b => b.Name == "Felix").OrderBy(b => b.Id).ToList(), TphModel));
    }

    [Fact]
    public void C_tph_oftype_derived_results()
    {
        var collection = SeedTph(nameof(C_tph_oftype_derived_results));
        // OfType<Cat>() adds the implicit discriminator predicate; dropping it would return Dog rows. Projection is
        // client-side so the test probes discriminator correctness only.
        AssertResults(collection,
            q => q.OfType<Cat>().OrderBy(c => c.Name).AsEnumerable().Select(c => c.Name + ":" + c.Whiskers),
            ["Felix:12", "Whiskers:8"],
            TphModel);
    }

    [Fact]
    public void C_tph_oftype_derived_routing()
    {
        var collection = SeedTph(nameof(C_tph_oftype_derived_routing));
        Assert.True(WentNative(collection,
            q => q.OfType<Cat>().OrderBy(c => c.Name).ToList(), TphModel));
    }

    private class Customer
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
    }

    private TestCollection<Customer> SeedCustomer(string name)
    {
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        coll.InsertMany([
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "Alice" }, { "Age", 30 } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "Bob" }, { "Age", 17 } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "Carol" }, { "Age", 45 } },
        ]);
        return database.OpenCollection<Customer>(coll.CollectionNamespace.CollectionName);
    }

    [Fact]
    public void D_anonymous_member_projection_runs_native_under_NativeOnly()
    {
        var collection = SeedCustomer(nameof(D_anonymous_member_projection_runs_native_under_NativeOnly));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var results = db.Entities
            .Where(c => c.Age > 21)
            .Select(c => new { c.Name, c.Age })
            .ToList();

        Assert.NotNull(results);
        Assert.Equal(2, results.Count);
    }

    [Fact]
    public void D_arithmetic_computed_projection_runs_native_under_NativeOnly()
    {
        var collection = SeedCustomer(nameof(D_arithmetic_computed_projection_runs_native_under_NativeOnly));

        Assert.True(WentNative(collection, q => q.Select(c => new { c.Name, Doubled = c.Age * 2 })));

        AssertResults(collection, q => q.OrderBy(c => c.Name).Select(c => new { c.Name, Doubled = c.Age * 2 }),
            [new { Name = "Alice", Doubled = 60 }, new { Name = "Bob", Doubled = 34 }, new { Name = "Carol", Doubled = 90 }]);

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var results = db.Entities.OrderBy(c => c.Name).Select(c => new { c.Name, Doubled = c.Age * 2 }).ToList();
        Assert.Equal(
            [("Alice", 60), ("Bob", 34), ("Carol", 90)],
            results.Select(r => (r.Name, r.Doubled)).ToArray());
    }

    [Fact]
    public void D_string_computed_projection_without_a_translation_is_evaluated_on_the_client()
    {
        // Only numeric arithmetic and string concatenation (see NativeStringConcatTests) computed leaves go native;
        // PadLeft has no native translation, so the client evaluates it.
        var collection = SeedCustomer(nameof(D_string_computed_projection_without_a_translation_is_evaluated_on_the_client));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        Assert.Equal(["       Bob", "     Alice", "     Carol"],
            db.Entities.Select(c => new { Greeting = c.Name.PadLeft(10) }).ToList().Select(r => r.Greeting).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void D_renamed_alias_projection_runs_native_under_NativeOnly_and_carries_correct_values()
    {
        var collection = SeedCustomer(nameof(D_renamed_alias_projection_runs_native_under_NativeOnly_and_carries_correct_values));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var results = db.Entities
            .OrderBy(c => c.Name)
            .Select(c => new { Renamed = c.Name, c.Age })
            .ToList();

        Assert.Equal(3, results.Count);
        Assert.Equal(["Alice", "Bob", "Carol"], results.Select(r => r.Renamed));
        Assert.Contains(results, r => r.Renamed == "Alice" && r.Age == 30);
        Assert.Contains(results, r => r.Renamed == "Bob" && r.Age == 17);
        Assert.Contains(results, r => r.Renamed == "Carol" && r.Age == 45);
    }

    private sealed class CustomerDto
    {
        public string Name { get; set; } = "";
        public int Age { get; set; }
    }

    [Fact]
    public void D_member_init_dto_projection_runs_native_under_NativeOnly_and_carries_correct_values()
    {
        var collection = SeedCustomer(nameof(D_member_init_dto_projection_runs_native_under_NativeOnly_and_carries_correct_values));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var results = db.Entities
            .OrderBy(c => c.Name)
            .Select(c => new CustomerDto { Name = c.Name, Age = c.Age })
            .ToList();

        Assert.Equal(3, results.Count);
        Assert.Equal(["Alice", "Bob", "Carol"], results.Select(r => r.Name));
        Assert.Contains(results, r => r.Name == "Alice" && r.Age == 30);
        Assert.Contains(results, r => r.Name == "Bob" && r.Age == 17);
        Assert.Contains(results, r => r.Name == "Carol" && r.Age == 45);
    }

    //  RenderProject suppresses the default _id ({ _id: 0 }) unless the projection emits an "_id" output
    //  field. Projecting the key member (element name "_id") is the only test of the non-suppress branch.

    private class KeyedDoc
    {
        public ObjectId _id { get; set; }
        public string Name { get; set; } = "";
    }

    private TestCollection<KeyedDoc> SeedKeyedDoc(string name, out ObjectId[] ids)
    {
        ids = [ObjectId.GenerateNewId(), ObjectId.GenerateNewId()];
        var coll = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        coll.InsertMany([
            new BsonDocument { { "_id", ids[0] }, { "Name", "Alpha" } },
            new BsonDocument { { "_id", ids[1] }, { "Name", "Beta" } },
        ]);
        return database.OpenCollection<KeyedDoc>(coll.CollectionNamespace.CollectionName);
    }

    [Fact]
    public void E_projected_id_member_runs_native_under_NativeOnly_and_preserves_id()
    {
        var collection = SeedKeyedDoc(nameof(E_projected_id_member_runs_native_under_NativeOnly_and_preserves_id), out var ids);

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var results = db.Entities
            .OrderBy(e => e.Name)
            .Select(e => new { e._id, e.Name })
            .ToList();

        Assert.Equal(2, results.Count);
        Assert.Equal(["Alpha", "Beta"], results.Select(r => r.Name));
        Assert.Equal(ids[0], results[0]._id);
        Assert.Equal(ids[1], results[1]._id);
    }

    [Fact]
    public void E_projected_id_member_results()
    {
        var collection = SeedKeyedDoc(nameof(E_projected_id_member_results), out var ids);
        AssertResults(collection, q => q.OrderBy(e => e.Name).Select(e => new { e._id, e.Name }),
            [new { _id = ids[0], Name = "Alpha" }, new { _id = ids[1], Name = "Beta" }]);
    }
}
