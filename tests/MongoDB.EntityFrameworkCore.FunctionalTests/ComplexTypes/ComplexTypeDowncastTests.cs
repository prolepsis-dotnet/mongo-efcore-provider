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

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using static MongoDB.EntityFrameworkCore.FunctionalTests.ComplexTypes.CompositionAssert;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.ComplexTypes;

/// <summary>
/// A member read through a DOWNCAST of a TPH root (<c>((Derived)b).Detours</c>, <c>(a as Cat)!.Vet.Code</c>) must be
/// resolved against the CAST type, never the operand's (base) type. The base type doesn't have the member, so a refusal
/// that looked there would find nothing to refuse, and the query would read or write wrong rows. One shared resolver
/// (<c>MemberOwnerType</c>) decides the owner type. Every row is hand-written.
/// </summary>
[XUnitCollection("QueryTests")]
public partial class ComplexTypeDowncastTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private DbContextOptions Options<TContext>(MongoQueryProvider mode) where TContext : DbContext
    {
        var builder = new DbContextOptionsBuilder<TContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(builder).UseQueryProvider(mode);
        return builder.Options;
    }

    private string Collection(string name, params BsonDocument[] documents)
    {
        var collection = TemporaryDatabaseFixtureBase.CreateCollectionName(name) + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(collection).InsertMany(documents.Select(d => d.DeepClone().AsBsonDocument));
        return collection;
    }

    private List<string> RawNames(string collection)
        => [.. database.MongoDatabase.GetCollection<BsonDocument>(collection).Find(FilterDefinition<BsonDocument>.Empty).ToList()
            .Select(d => d["Name"].AsString + ":" + d["Rank"].ToString()).Order(StringComparer.Ordinal)];

    private void AssertRawUnchanged(string collection, BsonDocument[] seed)
        => Assert.Equal(
            seed.Select(d => d.ToJson()).Order(StringComparer.Ordinal),
            database.MongoDatabase.GetCollection<BsonDocument>(collection).Find(FilterDefinition<BsonDocument>.Empty).ToList()
                .Select(d => d.ToJson()).Order(StringComparer.Ordinal));

    // ── EF-337 stored-ordering refusal through a downcast (every EF version) ──────────────────────────────────────

    public class Vet
    {
        public int Code { get; set; }
    }

    public class Animal
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = null!;
        public int Rank { get; set; }
    }

    public class Cat : Animal
    {
        public Vet Vet { get; set; } = null!;
        public int Lives { get; set; }
    }

    private sealed class ZooContext(DbContextOptions options, string collection) : DbContext(options)
    {
        public DbSet<Animal> Animals => Set<Animal>();

        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Animal>(b =>
            {
                b.ToCollection(collection);
                b.HasDiscriminator<string>("_t").HasValue<Animal>("A").HasValue<Cat>("C");
            });
            mb.Entity<Cat>(b =>
            {
                // Stored as strings: "10" sorts below "2", so a server-side comparison of the stored form is wrong.
                b.ComplexProperty(c => c.Vet, v => v.Property(x => x.Code).HasConversion<string>());
                b.Property(c => c.Lives).HasConversion<string>();
            });
        }
    }

    // tom (Cat, Vet.Code "10", Lives "9"), kit (Cat, Vet.Code "2", Lives "3"), rex (Animal).
    private static BsonDocument[] ZooSeed()
        =>
        [
            new() { { "_id", ObjectId.GenerateNewId() }, { "_t", "C" }, { "Name", "tom" }, { "Rank", 1 }, { "Vet", new BsonDocument("Code", "10") }, { "Lives", "9" } },
            new() { { "_id", ObjectId.GenerateNewId() }, { "_t", "C" }, { "Name", "kit" }, { "Rank", 2 }, { "Vet", new BsonDocument("Code", "2") }, { "Lives", "3" } },
            new() { { "_id", ObjectId.GenerateNewId() }, { "_t", "A" }, { "Name", "rex" }, { "Rank", 3 } }
        ];

    private Func<MongoQueryProvider, List<string>> Zoo(Func<ZooContext, IEnumerable<string>> query,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var collection = Collection(name, ZooSeed());
        return mode =>
        {
            using var db = new ZooContext(Options<ZooContext>(mode), collection);
            return query(db).ToList();
        };
    }

    [Fact]
    public void Relational_comparison_of_a_converted_complex_leaf_through_a_downcast_uses_the_number()
    {
        // The stored strings are converted, so the comparison must use the number.
        Native(Zoo(db => [.. db.Animals.Where(a => a is Cat && ((Cat)a).Vet.Code > 5).Select(a => a.Name)]),
            ["tom"]);
        Native(Zoo(db => [.. db.Animals.Where(a => a is Cat && (a as Cat)!.Vet.Code > 5).Select(a => a.Name)]),
            ["tom"]);
        Native(Zoo(db => [.. db.Animals.Where(a => a is Cat).OrderBy(a => ((Cat)a).Vet.Code).Select(a => a.Name)]),
            ["kit", "tom"]);
        Native(Zoo(db => [.. db.Animals.Where(a => a is Cat && ((Cat)(object)a).Vet.Code > 5).Select(a => a.Name)]),
            ["tom"]);
        Native(Zoo(db => [db.Animals.Where(a => a is Cat).Max(a => ((Cat)a).Vet.Code).ToString()]),
            ["10"]);
        // The OfType spelling (unchanged control).
        Native(Zoo(db => [.. db.Animals.OfType<Cat>().Where(c => c.Vet.Code > 5).Select(a => a.Name)]),
            ["tom"]);
    }

    [Fact]
    public void Equality_of_a_converted_member_through_a_downcast_uses_the_converter()
    {
        // The comparand of a member read through `(Cat)a` takes the EF property's converter (a string).
        Native(Zoo(db => [.. db.Animals.Where(a => a is Cat && ((Cat)a).Vet.Code == 10).Select(a => a.Name)]), ["tom"]);
        Native(Zoo(db => [.. db.Animals.Where(a => a is Cat && ((Cat)a).Lives == 9).Select(a => a.Name)]), ["tom"]);
        Native(Zoo(db => [.. db.Animals.OfType<Cat>().Where(c => c.Vet.Code == 10).Select(a => a.Name)]), "tom");
    }

    [Fact]
    public void Relational_comparison_of_a_converted_root_scalar_through_a_downcast_is_served()
        // A numeric root property stored as a string is compared as a number, so the downcast spelling gives the C# answer
        // [tom] like the plain spelling.
        => Native(Zoo(db => [.. db.Animals.Where(a => a is Cat && ((Cat)a).Lives > 5).Select(a => a.Name)]),
            ["tom"]);

#if !EF8
    [Fact]
    public void Bulk_delete_filtered_by_a_converted_complex_leaf_through_a_downcast_uses_the_number()
    {
        // As strings, "10" < "5" too. The document that is not a Cat has no Vet.
        var collection = Collection(nameof(Bulk_delete_filtered_by_a_converted_complex_leaf_through_a_downcast_uses_the_number), ZooSeed());
        using var db = new ZooContext(Options<ZooContext>(MongoQueryProvider.NativeOnly), collection);
        Assert.Equal(1, db.Animals.Where(a => a is Cat && (a as Cat)!.Vet.Code < 5).ExecuteUpdate(s => s.SetProperty(a => a.Rank, 9)));
        Assert.Equal(["kit9", "rex3", "tom1"], db.Animals.OrderBy(a => a.Name).AsNoTracking().ToList().Select(a => a.Name + a.Rank));
        Assert.Equal(1, db.Animals.Where(a => a is Cat && ((Cat)a).Vet.Code < 5).ExecuteDelete());
        Assert.Equal(["rex", "tom"], db.Animals.OrderBy(a => a.Name).Select(a => a.Name).ToList());
    }
#endif

#if !EF8 && !EF9
    // ── Refusal scanner and the bulk allow-list through a downcast (complex collections: EF10) ────────────────

    public class Stop
    {
        public string City { get; set; } = null!;
        public int Floor { get; set; }
    }

    public class Crate
    {
        public List<Stop> Items { get; set; } = [];
    }

    public class Base
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = null!;
        public int Rank { get; set; }
        public List<Stop> BaseStops { get; set; } = [];
    }

    public class Derived : Base
    {
        public List<Stop> Stops { get; set; } = [];
        public List<Stop>? Detours { get; set; }
        public Crate Box { get; set; } = null!;
    }

    private sealed class FleetContext(DbContextOptions options, string collection) : DbContext(options)
    {
        public DbSet<Base> Fleet => Set<Base>();

        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Base>(b =>
            {
                b.ToCollection(collection);
                b.HasDiscriminator<string>("_t").HasValue<Base>("B").HasValue<Derived>("D");
                b.ComplexCollection(x => x.BaseStops);
            });
            mb.Entity<Derived>(b =>
            {
                b.ComplexCollection(x => x.Stops);
                b.ComplexCollection(x => x.Detours);
                b.ComplexProperty(x => x.Box, c => c.ComplexCollection(x => x.Items));
            });
        }
    }

    private static BsonDocument Oslo => new() { { "City", "Oslo" }, { "Floor", 5 } };

    /// <summary>
    /// b (Base; BaseStops [null]); d-nullelem (Stops [null], Detours [null], Box.Items [null], BaseStops [Oslo]); d-full
    /// (Stops/Detours/Box.Items [Oslo], BaseStops []); d-nullarr (Stops null, Detours null, Box.Items null, BaseStops [Oslo]).
    /// </summary>
    private static BsonDocument[] FleetSeed()
    {
        BsonValue NullElem() => new BsonArray { BsonNull.Value };
        BsonValue Full() => new BsonArray { Oslo };
        return
        [
            new() { { "_id", ObjectId.GenerateNewId() }, { "_t", "B" }, { "Name", "b" }, { "Rank", 1 }, { "BaseStops", NullElem() } },
            new()
            {
                { "_id", ObjectId.GenerateNewId() }, { "_t", "D" }, { "Name", "d-nullelem" }, { "Rank", 2 }, { "BaseStops", Full() },
                { "Stops", NullElem() }, { "Detours", NullElem() }, { "Box", new BsonDocument("Items", NullElem()) }
            },
            new()
            {
                { "_id", ObjectId.GenerateNewId() }, { "_t", "D" }, { "Name", "d-full" }, { "Rank", 3 }, { "BaseStops", new BsonArray() },
                { "Stops", Full() }, { "Detours", Full() }, { "Box", new BsonDocument("Items", Full()) }
            },
            new()
            {
                { "_id", ObjectId.GenerateNewId() }, { "_t", "D" }, { "Name", "d-nullarr" }, { "Rank", 4 }, { "BaseStops", Full() },
                { "Stops", BsonNull.Value }, { "Detours", BsonNull.Value }, { "Box", new BsonDocument("Items", BsonNull.Value) }
            }
        ];
    }

    private Func<MongoQueryProvider, List<string>> Fleet(Func<IQueryable<Base>, IEnumerable<string>> query,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var collection = Collection(name, FleetSeed());
        return mode =>
        {
            using var db = new FleetContext(Options<FleetContext>(mode), collection);
            return query(db.Fleet).ToList();
        };
    }

    private static IEnumerable<string> Names(IQueryable<Base> q) => q.Select(x => x.Name).ToList().Order(StringComparer.Ordinal);

    [Fact]
    public void Derived_collection_compared_with_null_through_a_downcast_is_refused()
    {
        // C#: [b, d-nullarr] (Detours == null is true only for a null array and for a row that is not a Derived).
        Refuses(Fleet(q => Names(q.Where(x => ((Derived)x).Detours == null))));
        Refuses(Fleet(q => Names(q.Where(x => (x as Derived)!.Detours == null))));
        // A nested downcast (through object) resolves to the outermost cast type too.
        Refuses(Fleet(q => Names(q.Where(x => ((Derived)(object)x).Detours == null))));
        // C#: [d-full, d-nullelem].
        Refuses(Fleet(q => Names(q.Where(x => ((Derived)x).Detours != null))));
        // In a projection.
        Refuses(Fleet(q => q.OrderBy(x => x.Name).Select(x => ((Derived)x).Detours == null).ToList().Select(v => v.ToString())));
    }

    [Fact]
    public void Element_predicate_through_a_downcast_skips_a_null_element()
    {
        // A null element's missing Floor orders below 1 on the server, but it matches nothing.
        Native(Fleet(q => Names(q.Where(x => ((Derived)x).Stops.Any(s => s.Floor < 1)))), []);
        Native(Fleet(q => Names(q.Where(x => (x as Derived)!.Stops.Any(s => s.Floor < 1)))), []);
        // Through a complex hop of the derived type.
        Native(Fleet(q => Names(q.Where(x => ((Derived)x).Box.Items.Any(s => s.Floor < 1)))), []);
        // In an ordering key: counting the null element would put d-nullelem first.
        Native(Fleet(q => q.OrderByDescending(x => ((Derived)x).Stops.Count(s => s.Floor < 1)).ThenBy(x => x.Name).Select(x => x.Name)),
            ["b", "d-full", "d-nullarr", "d-nullelem"]);
    }

    [Fact]
    public void Element_predicate_over_a_base_declared_collection_through_a_downcast_skips_a_null_element()
        // A null element's missing Floor orders below 1 on the server, but it matches nothing.
        => Native(Fleet(q => Names(q.Where(x => ((Derived)x).BaseStops.Any(s => s.Floor < 1)))), []);

    private const string BulkRefusal = "Inside a complex collection's element predicate a bulk operation supports";

    // Refused either when the query is compiled, for a shape with no native translation, or by the element check before any write.
    private static void AssertBulkRefused(Func<int> operation, string shape)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => operation());
        if (ex.InnerException is not NativeTranslationNotSupportedException refusal)
        {
            Assert.Contains("load the entities and use SaveChanges", ex.FullMessage());
            return;
        }

        Assert.Contains(BulkRefusal, refusal.FullMessage());
        Assert.Contains(shape, refusal.FullMessage());
        Assert.Contains("No document was modified", refusal.FullMessage());
    }

    [Fact]
    public void Bulk_operations_reading_a_derived_collection_through_a_downcast_are_refused_before_any_write()
    {
        var seed = FleetSeed();
        var collection = Collection(nameof(Bulk_operations_reading_a_derived_collection_through_a_downcast_are_refused_before_any_write), seed);
        using (var db = new FleetContext(Options<FleetContext>(MongoQueryProvider.NativeOnly), collection))
        {
            const string read = "a read of the collection other than as the source of";
            // RED (5547cfa2): deleted b, d-nullarr AND d-nullelem (C#: d-nullelem's Detours is not null).
            AssertBulkRefused(() => db.Fleet.Where(x => ((Derived)x).Detours == null).ExecuteDelete(), read);
            AssertBulkRefused(() => db.Fleet.Where(x => (x as Derived)!.Detours == null).ExecuteDelete(), read);
            // RED: updated only d-full (C#: d-nullelem too).
            AssertBulkRefused(() => db.Fleet.Where(x => ((Derived)x).Detours != null).ExecuteUpdate(s => s.SetProperty(x => x.Rank, 9)), read);
            // A setter value reading the collection through a downcast.
            AssertBulkRefused(
                () => db.Fleet.ExecuteUpdate(s => s.SetProperty(x => x.Rank, x => ((Derived)x).Detours == null ? 1 : 0)), read);
            // An operator over the OPTIONAL derived collection.
            AssertBulkRefused(() => db.Fleet.Where(x => ((Derived)x).Detours!.Any(s => s.City == "Oslo")).ExecuteDelete(),
                "'Any' over an optional complex collection");
            // A relational element predicate over the required derived collection: refused by the allow-list (it was refused
            // before only as an element lambda the check could not bind).
            AssertBulkRefused(() => db.Fleet.Where(x => ((Derived)x).Stops.Any(s => s.Floor < 1)).ExecuteDelete(), "the element predicate");
            AssertBulkRefused(() => db.Fleet.Where(x => ((Derived)x).Box.Items.Any(s => s.Floor < 1)).ExecuteDelete(), "the element predicate");
        }

        AssertRawUnchanged(collection, seed);
    }

    [Fact]
    public void Bulk_update_with_an_allowed_element_predicate_through_a_downcast()
    {
        // An allow-listed atom (`== non-null`) over a REQUIRED derived collection is admitted: d-full's Oslo matches; the null
        // element's City is missing on the server, not equal to "Oslo" (C#'s `null == "Oslo"` is false too).
        var seed = FleetSeed();
        var collection = Collection(nameof(Bulk_update_with_an_allowed_element_predicate_through_a_downcast), seed);
        using (var db = new FleetContext(Options<FleetContext>(MongoQueryProvider.NativeOnly), collection))
        {
            Assert.Equal(1, db.Fleet.Where(x => ((Derived)x).Stops.Any(s => s.City == "Oslo")).ExecuteUpdate(s => s.SetProperty(x => x.Rank, 9)));
        }

        Assert.Equal(["b:1", "d-full:9", "d-nullarr:4", "d-nullelem:2"], RawNames(collection));
    }
#endif
}
