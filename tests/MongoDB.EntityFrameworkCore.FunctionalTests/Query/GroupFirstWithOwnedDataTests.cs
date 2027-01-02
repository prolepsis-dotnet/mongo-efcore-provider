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
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Values are read from the first entity of each group, also if the entity has owned data. The entity itself is refused there: it would come back
/// without that data, and saving it would remove the data from the document.
/// </summary>
[XUnitCollection("QueryTests")]
public class GroupFirstWithOwnedDataTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Box
    {
        public int Id { get; set; }
        public string Kind { get; set; } = "";

        /// <summary>Stored as <c>level</c>.</summary>
        public int Rank { get; set; }

        /// <summary>Stored as text.</summary>
        public int Price { get; set; }

        public Label? Label { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class CrownedBox : Box
    {
        public Crown? Crown { get; set; }
    }

    public class Crown
    {
        public string Metal { get; set; } = "";
    }

    public class Label
    {
        /// <summary>Stored as <c>txt</c>.</summary>
        public string Text { get; set; } = "";

        public int? Size { get; set; }
    }

    public class Line
    {
        public int Quantity { get; set; }
    }

    private class BoxContext(DbContextOptions options, string collection) : DbContext(options)
    {
        public DbSet<Box> Boxes => Set<Box>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Box>(b =>
            {
                b.ToCollection(collection);
                b.Property(x => x.Rank).HasElementName("level");
                b.Property(x => x.Price).HasConversion<string>();
                b.OwnsOne(x => x.Label, l => l.Property(x => x.Text).HasElementName("txt"));
                b.OwnsMany(x => x.Lines);
            });
            modelBuilder.Entity<CrownedBox>().OwnsOne(x => x.Crown);
        }
    }

    // The first by Id of each kind is 1, 3 and 4, and the last is 2, 3 and 5.
    private static IQueryable<Box> First(BoxContext db)
        => db.Boxes.GroupBy(b => b.Kind).Select(g => g.OrderBy(b => b.Id).First());

    private static IQueryable<Box> Last(BoxContext db)
        => db.Boxes.GroupBy(b => b.Kind).Select(g => g.OrderByDescending(b => b.Id).FirstOrDefault()!);

    [Fact]
    public void Aggregates_and_conditions()
    {
        using var db = Create();

        Same(db, q => q.Sum(b => b.Rank));
        Same(db, q => q.Max(b => b.Price));
        Same(db, q => q.Average(b => b.Rank));
        Same(db, q => q.Count());
        Same(db, q => q.Count(b => b.Price > 9));
        Same(db, q => q.Any(b => b.Rank > 8));
        Same(db, q => q.All(b => b.Rank > 1));
        Same(db, q => q.Where(b => b.Rank > 1).Sum(b => b.Price));
        Same(db, q => q.Sum(b => b.Lines.Count));
    }

    [Fact]
    public void Values_of_the_entity()
    {
        using var db = Create();

        SameRows(db, q => q.Select(b => b.Rank));
        SameRows(db, q => q.Select(b => b.Price));
        SameRows(db, q => q.Select(b => new { b.Id, Cost = b.Price }));
        SameRows(db, q => q.Select(b => b.Lines.Count));
        SameRows(db, q => q.Where(b => b.Lines.Any(l => l.Quantity > 6)).Select(b => b.Id));
        SameRows(db, q => q.Select(b => b.Rank).Distinct());

        Same(db, q => string.Join(" ", q.OrderBy(b => b.Rank * -1).ThenBy(b => b.Id).Select(b => b.Id).ToList()));

        // One box has no label.
        Assert.Equal([null, "Oslo", "Rome"], First(db).Select(b => b.Label!.Text).AsEnumerable().Order());
        Assert.Equal([null, "Bonn", "Paris"], Last(db).Select(b => b.Label!.Text).AsEnumerable().Order());
        Assert.Equal(8, First(db).Max(b => b.Label!.Size));
        Assert.Equal(3, Last(db).Max(b => b.Label!.Size));
    }

    [Fact]
    public void The_first_without_an_order_is_one_of_the_group()
    {
        using var db = Create();

        Assert.Equal(["k", "m", "n"], db.Boxes.GroupBy(b => b.Kind).Select(g => g.First()).Select(b => b.Kind).AsEnumerable().Order());
        Assert.Equal(3, db.Boxes.GroupBy(b => b.Kind).Select(g => g.First()).Count(b => b.Rank > 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_entity_itself_is_refused(bool tracking)
    {
        using var db = Create();
        db.ChangeTracker.QueryTrackingBehavior = tracking ? QueryTrackingBehavior.TrackAll : QueryTrackingBehavior.NoTracking;

        foreach (var rows in Groups(db))
        {
            AssertRefused(() => rows.ToList());
            AssertRefused(() => rows.Where(b => b.Rank > 0).ToList());
            AssertRefused(() => rows.OrderBy(b => b.Id).First());
            AssertRefused(() => rows.Select(b => new { b, b.Rank }).ToList());
            AssertRefused(() => rows.Select(b => new { N = new { b } }).ToList());
            AssertRefused(() => rows.Select(b => Describe(b)).ToList());
            AssertRefused(() => rows.Select(b => new { Text = Describe(b), b.Rank }).ToList());
            AssertRefused(() => rows.Select(b => (object)b).ToList());
            AssertRefused(() => rows.Select(b => b as CrownedBox).ToList());
            AssertRefused(() => rows.Select(b => new[] { b }).ToList());
        }

        Assert.Empty(db.ChangeTracker.Entries());
    }

    // Only the number of the objects is read, or whether one is there.
    [Fact]
    public void The_entity_in_an_object_can_be_counted()
    {
        using var db = Create();

        foreach (var rows in Groups(db))
        {
            Assert.Equal(3, rows.Select(b => new { b }).Count());
            Assert.Equal(3, rows.Select(b => new { b }).Distinct().Count());
            Assert.True(rows.Select(b => new { b }).Any());
            AssertRefused(() => rows.Select(b => new { b }).ToList());
        }
    }

    // Everything that can be read is saved again after a change: the documents keep all that they had.
    [Fact]
    public void No_query_lets_a_save_remove_owned_data()
    {
        using var db = Create();
        var before = Documents(db);

        Func<IQueryable<Box>, object?>[] queries =
        [
            q => q.ToList(),
            q => q.Select(b => new { b, b.Rank }).ToList(),
            q => q.Select(b => (object)b).ToList(),
            q => q.Select(b => Describe(b)).ToList(),
            q => q.Select(b => b.Rank).ToList(),
            q => q.Select(b => b.Lines.Count).ToList(),
            q => q.Select(b => b.Label!.Text).ToList(),
            q => q.Sum(b => b.Price),
            q => q.OrderBy(b => b.Rank + 1).FirstOrDefault()
        ];

        foreach (var rows in Groups(db))
        {
            foreach (var query in queries)
            {
                try
                {
                    query(rows);
                }
                catch (NativeTranslationNotSupportedException)
                {
                }

                foreach (var entry in db.ChangeTracker.Entries<Box>().ToList())
                {
                    entry.State = EntityState.Modified;
                }

                db.SaveChanges();
                db.ChangeTracker.Clear();
                Assert.Equal(before, Documents(db));
            }
        }
    }

    // The way out that the message names.
    [Fact]
    public void The_entities_can_be_loaded_by_their_keys()
    {
        using var db = Create();
        var ids = First(db).Select(b => b.Id).ToList();
        var boxes = db.Boxes.Where(b => ids.Contains(b.Id)).OrderBy(b => b.Id).ToList();

        Assert.Equal(["1 Oslo 2", "3 - 1", "4 Rome 0"], boxes.Select(Describe));
        boxes[0].Rank = 50;
        db.SaveChanges();
        db.ChangeTracker.Clear();
        Assert.Equal("1 Oslo 2", Describe(db.Boxes.Single(b => b.Rank == 50)));
    }

    private static string Describe(Box box)
        => $"{box.Id} {box.Label?.Text ?? "-"} {box.Lines.Count}";

    private static IQueryable<Box>[] Groups(BoxContext db)
        => [First(db), Last(db)];

    private static void Same<T>(BoxContext db, Func<IQueryable<Box>, T> query)
    {
        var all = db.Boxes.AsNoTracking().ToList().GroupBy(b => b.Kind).ToList();
        Assert.Equal(query(all.Select(g => g.MinBy(b => b.Id)!).AsQueryable()), query(First(db)));
        Assert.Equal(query(all.Select(g => g.MaxBy(b => b.Id)!).AsQueryable()), query(Last(db)));
    }

    private static void SameRows<T>(BoxContext db, Func<IQueryable<Box>, IQueryable<T>> query)
        => Same(db, q => string.Join("; ", query(q).ToList().Select(r => r?.ToString()).Order(StringComparer.Ordinal)));

    private static void AssertRefused(Action query)
    {
        var message = Assert.Throws<NativeTranslationNotSupportedException>(query).Message;
        Assert.Contains("without its owned data in '", message);
        Assert.Contains("the first entity of a group", message);
    }

    private string Documents(BoxContext db)
        => string.Join(
            "\n", database.MongoDatabase.GetCollection<BsonDocument>(db.Model.FindEntityType(typeof(Box))!.GetCollectionName())
                .Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToList());

    private BoxContext Create()
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(GroupFirstWithOwnedDataTests)) + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
            new[]
            {
                "{ _id: 1, _t: 'Box', Kind: 'k', level: 1, Price: '10', Label: { txt: 'Oslo', Size: 5 }, Lines: [{ Quantity: 1 }, { Quantity: 2 }] }",
                "{ _id: 2, _t: 'CrownedBox', Kind: 'k', level: 9, Price: '7', Label: { txt: 'Bonn', Size: null }, Lines: [], Crown: { Metal: 'gold' } }",
                "{ _id: 3, _t: 'Box', Kind: 'm', level: 3, Price: '55', Lines: [{ Quantity: 7 }] }",
                "{ _id: 4, _t: 'CrownedBox', Kind: 'n', level: 2, Price: '300', Label: { txt: 'Rome', Size: 8 }, Lines: [], Crown: { Metal: 'tin' } }",
                "{ _id: 5, _t: 'Box', Kind: 'n', level: 4, Price: '9', Label: { txt: 'Paris', Size: 3 }, Lines: [{ Quantity: 9 }] }"
            }.Select(BsonDocument.Parse));

        return new BoxContext(
            new DbContextOptionsBuilder<BoxContext>()
                .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options, name);
    }
}
