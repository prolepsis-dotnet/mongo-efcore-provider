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
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Distinct</c> and the set operators over the embedded objects of a document compare their contents (#407): the mapped members, whatever else
/// the stored documents hold. Owned types give the same results as complex types.
/// </summary>
public class EmbeddedSetOperatorTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    // Parts 1 and 4 are equal. Part 2 differs from them only in its second item, and part 3 in its name too.
    private const string Parts =
        """
        { Name: 'a', Note: null, Items: [{ V: 1 }, { V: 2 }], Size: { W: 1, H: null } },
        { Name: 'a', Note: null, Items: [{ V: 1 }, { V: 3 }], Size: { W: 1, H: null } },
        { Name: 'b', Note: null, Items: [{ V: 1 }, { V: 1 }], Size: { W: 1, H: null } },
        """;

    public static TheoryData<bool, string> Cases
    {
        get
        {
            var cases = new TheoryData<bool, string>();
            foreach (var part in new[]
                     {
                         "{ Name: 'a', Note: null, Items: [{ V: 1 }, { V: 2 }], Size: { W: 1, H: null } }",
                         // An element that isn't mapped, such as a key that an earlier version stored
                         "{ Name: 'a', Note: null, Items: [{ V: 1 }, { V: 2 }], Size: { W: 1, H: null }, RootId1: 0 }",
                         "{ Name: 'a', Note: null, Items: [{ V: 1, _id: { PartId: 0, Id: 1 } }, { V: 2 }], Size: { W: 1, H: null } }",
                         "{ Name: 'a', Note: null, Items: [{ V: 1 }, { V: 2 }], Size: { W: 1, H: null, Old: 'x' } }",
                         // A missing value instead of a null
                         "{ Name: 'a', Items: [{ V: 1 }, { V: 2 }], Size: { W: 1 } }",
                         // Another order
                         "{ Size: { H: null, W: 1 }, Items: [{ V: 1 }, { V: 2 }], Note: null, Name: 'a' }"
                     })
            {
                cases.Add(false, part);
#if EF10 || EF11
                cases.Add(true, part);
#endif
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Equal_contents_are_one_object(bool complex, string part4)
    {
        using var db = Create(complex, $"{{ _id: 1, Parts: [{Parts} {part4}] }}");

        Assert.Equal(3, Count(db, x => x.Parts.Distinct().Count()));
        Assert.Equal(2, Count(db, x => x.Parts.Distinct().Count(p => p.Name == "a")));
        Assert.Equal(3, Count(db, x => x.Parts.Select(p => p.Items).Distinct().Count()));
        Assert.Equal(2, Count(db, x => x.Parts.Select(p => p.Items.Where(i => i.V == 1)).Distinct().Count()));

        Assert.Equal(1, db.Roots.Count(x => x.Parts.Take(3).Union(x.Parts.Skip(3)).Count() == 3));
        Assert.Equal(1, db.Roots.Count(x => x.Parts.Take(3).Intersect(x.Parts.Skip(3)).Count() == 1));
        Assert.Equal(1, db.Roots.Count(x => x.Parts.Take(3).Except(x.Parts.Skip(3)).Count() == 2));
        Assert.Equal(1, db.Roots.Count(x => x.Parts.Take(3).Concat(x.Parts.Skip(3)).Count() == 4));
        Assert.Equal(1, db.Roots.Count(x => x.Parts.Distinct().Count() == 3));
    }

    [Theory]
    [InlineData(false)]
#if EF10 || EF11
    [InlineData(true)]
#endif
    public void Different_contents_stay_apart(bool complex)
    {
        using var db = Create(
            complex,
            """
            { _id: 1, Parts: [
              { Name: 'a', Note: null, Items: [{ V: 1 }], Size: { W: 1, H: null } },
              { Name: 'a', Note: 'n', Items: [{ V: 1 }], Size: { W: 1, H: null } },
              { Name: 'a', Note: null, Items: [], Size: { W: 1, H: null } },
              { Name: 'a', Note: null, Items: [{ V: 1 }], Size: { W: 1, H: 2 } },
              { Name: 'a', Note: null, Items: [{ V: 1 }], Size: null }] }
            """);

        Assert.Equal(5, Count(db, x => x.Parts.Distinct().Count()));
        Assert.Equal(2, Count(db, x => x.Parts.Select(p => p.Items).Distinct().Count()));
    }

    [Theory]
    [InlineData(false)]
#if EF10 || EF11
    [InlineData(true)]
#endif
    public void Whether_a_member_is_stored_cannot_be_asked_afterwards(bool complex)
    {
        using var db = Create(complex, "{ _id: 1, Parts: [{ Name: 'a', Items: [], Size: null }] }");

        Assert.Equal(0, Count(db, x => x.Parts.Count(p => Mql.Exists(p.Note))));
        Assert.ThrowsAny<InvalidOperationException>(() => Count(db, x => x.Parts.Distinct().Count(p => Mql.Exists(p.Note))));
        Assert.ThrowsAny<InvalidOperationException>(() => db.Roots.Count(x => x.Parts.Distinct().Any(p => Mql.IsMissing(p.Note))));
    }

#if EF10 || EF11
    [Fact]
    public void A_null_item_and_a_null_list_are_not_empty_ones()
    {
        using var db = Create(
            complex: true,
            """
            { _id: 1, Parts: [
              { Name: 'a', Note: null, Items: [], Size: null, Tags: null },
              { Name: 'a', Note: null, Items: [], Size: null },
              { Name: 'a', Note: null, Items: [], Size: null, Tags: [] },
              { Name: 'a', Note: null, Items: [], Size: null, Tags: [null] },
              { Name: 'a', Note: null, Items: [], Size: null, Tags: [{ T: null }] },
              { Name: 'a', Note: null, Items: [], Size: null, Tags: [{}] }] }
            """);

        // The first two are equal, and so are the last two.
        Assert.Equal(4, Count(db, x => x.Parts.Distinct().Count()));
    }
#endif

    [Fact]
    public void A_key_that_the_user_declared_counts_and_a_synthesized_one_does_not()
    {
        var name = "Embedded" + Guid.NewGuid().ToString("N");
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertOne(
            BsonDocument.Parse(
                """
                { _id: 1,
                  Declared: [{ KeyedRootId: 1, V: 1 }, { KeyedRootId: 2, V: 1 }],
                  Shadow: [{ OwnerKey: 1, V: 1 }, { OwnerKey: 2, V: 1 }] }
                """));
        using var db = new KeyedDb(database, name);

        Assert.Equal(
            ["OwnerKey"],
            db.Model.FindEntityType(typeof(ShadowKeyItem))!.GetProperties().Where(p => p.IsShadowProperty() && p.IsStoredOwnedTypeKey()).Select(p => p.Name));
        Assert.True(db.Model.FindEntityType(typeof(DeclaredKeyItem))!.FindProperty("KeyedRootId")!.IsStoredOwnedTypeKey());

        Assert.Equal(2, db.Roots.Select(x => x.Declared.Distinct().Count()).Single());
        Assert.Equal(1, db.Roots.Select(x => x.Shadow.Distinct().Count()).Single());
    }

    private static int Count(Db db, System.Linq.Expressions.Expression<Func<Root, int>> count)
        => db.Roots.Select(count).Single();

    private Db Create(bool complex, string document)
    {
        var name = "Embedded" + Guid.NewGuid().ToString("N");
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertOne(BsonDocument.Parse(document));
#if EF10 || EF11
        return complex ? new ComplexDb(database, name) : new OwnedDb(database, name);
#else
        return new OwnedDb(database, name);
#endif
    }

    public class Root
    {
        public int Id { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public string Name { get; set; } = "";
        public string? Note { get; set; }
        public List<Item> Items { get; set; } = [];
        public Size? Size { get; set; }
        public List<Tag?>? Tags { get; set; }
    }

    public class Tag
    {
        public string? T { get; set; }
    }

    public class KeyedRoot
    {
        public int Id { get; set; }
        public List<DeclaredKeyItem> Declared { get; set; } = [];
        public List<ShadowKeyItem> Shadow { get; set; } = [];
    }

    public class DeclaredKeyItem
    {
        public int KeyedRootId { get; set; }
        public int V { get; set; }
    }

    public class ShadowKeyItem
    {
        public int V { get; set; }
    }

    private sealed class KeyedDb(TemporaryDatabaseFixture fixture, string collection) : DbContext
    {
        public DbSet<KeyedRoot> Roots { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<KeyedRoot>(b =>
            {
                b.ToCollection(collection);
                b.OwnsMany(r => r.Declared);
                b.OwnsMany(r => r.Shadow, i => i.WithOwner().HasForeignKey("OwnerKey"));
            });
    }

    public class Item
    {
        public int V { get; set; }
    }

    public class Size
    {
        public int W { get; set; }
        public int? H { get; set; }
    }

    public abstract class Db(TemporaryDatabaseFixture fixture, string collection) : DbContext
    {
        public DbSet<Root> Roots { get; set; } = null!;

        protected string Collection { get; } = collection;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    }

    private sealed class OwnedDb(TemporaryDatabaseFixture fixture, string collection) : Db(fixture, collection)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Root>(b =>
            {
                b.ToCollection(Collection);
                b.OwnsMany(r => r.Parts, p => { p.OwnsMany(x => x.Items); p.OwnsOne(x => x.Size); p.Ignore(x => x.Tags); });
            });
    }

#if EF10 || EF11
    private sealed class ComplexDb(TemporaryDatabaseFixture fixture, string collection) : Db(fixture, collection)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Root>(b =>
            {
                b.ToCollection(Collection);
                b.ComplexCollection(r => r.Parts, p => { p.ComplexCollection(x => x.Items); p.ComplexProperty(x => x.Size); p.ComplexCollection(x => x.Tags); });
            });
    }
#endif
}
