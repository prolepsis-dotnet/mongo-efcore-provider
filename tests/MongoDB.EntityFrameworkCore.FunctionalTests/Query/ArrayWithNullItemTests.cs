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

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Linq;
using MongoDB.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Whether an array is null (#302): <c>{ Tags: null }</c> also matches an array that has a null item. Compared with LINQ to objects over the same data.
/// </summary>
public class ArrayWithNullItemTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void Queries(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "arraysWithNull");
        var failures = new List<string>();
        List<string?>? noTags = null;
        int?[]? noNumbers = null;

        Filter("null", x => x.Tags == null);
        Filter("not null", x => x.Tags != null);
        Filter("not (null)", x => !(x.Tags == null));
        Filter("null first", x => null == x.Tags);
        Filter("variable", x => x.Tags == noTags);
        Filter("not variable", x => x.Tags != noTags);
        Filter("cast", x => (object?)x.Tags == null);
        Filter("static Equals with a variable", x => object.Equals(x.Tags, noTags));
        Filter("not static Equals with a variable", x => !object.Equals(noTags, x.Tags));
        if (mode != MongoQueryProvider.NativeOnly)
        {
            // Refused natively.
            Filter("static Equals", x => Equals(x.Tags, null));
            Filter("not static Equals", x => !Equals(x.Tags, null));
        }
        Filter("numbers", x => x.Numbers == null);
        Filter("numbers with a variable", x => x.Numbers != noNumbers);
        Filter("items that can't be null", x => x.Plain == null);
        Filter("bytes", x => x.Bytes != null);
        Filter("stored as text", x => x.Joined == null);
        Filter("not stored as text", x => x.Joined != null);
        Filter("owned", x => x.Part.Tags == null);
        Filter("not owned", x => x.Part.Tags != null);
        Filter("element", x => x.Parts.Any(p => p.Tags == null));
        Filter("no element", x => !x.Parts.Any(p => p.Tags == null));
        Filter("all elements", x => x.Parts.All(p => p.Tags != null));
        Filter("counted elements", x => x.Parts.Count(p => p.Tags == null) == 1);
        Filter("with a condition", x => x.Tags != null && x.Tags.Contains("a"));
        Filter("with a null item", x => x.Tags != null && x.Tags.Contains(null));
        Filter("with a count", x => x.Tags != null && x.Tags.Count > 1);
        Filter("or", x => x.Tags == null || x.Numbers == null);
        Filter("not and", x => !(x.Tags != null && x.Id > 1));

        Check("projected", q => q.Select(x => new { x.Id, V = x.Tags == null }));
        Check("after a projection", q => q.Select(x => new { x.Id, x.Tags }).Where(r => r.Tags != null).Select(r => r.Id));
        Check("rows", q => q.SelectMany(x => x.Parts).Where(p => p.Tags != null).Select(p => p.N));
        Check("group key", q => q.GroupBy(x => x.Tags == null).Select(g => new { g.Key, N = g.Count() }));
        Check("count", q => new[] { q.Count(x => x.Tags == null), q.Count(x => x.Tags != null) }.AsQueryable());
#if EF10 || EF11
        Filter("dictionary", x => x.Lists == null);
        if (mode != MongoQueryProvider.DriverLinq)
        {
            // The driver translates an entry of the dictionary, but not whether it is there.
            Filter("entry of a dictionary", x => x.Lists != null && x.Lists["k"] == null);
            Filter("no entry of a dictionary", x => x.Lists != null && x.Lists["k"] != null);
            Filter("entry of a dictionary with a variable", x => x.Lists != null && x.Lists["k"] == noTags);
            Filter("no entry of a dictionary with a variable", x => x.Lists != null && x.Lists["k"] != noTags);
        }
#endif

        Assert.True(failures.Count == 0, string.Join("\n", failures));

        void Filter(string name, System.Linq.Expressions.Expression<Func<Item, bool>> predicate)
            => Check(name, q => q.Where(predicate).Select(x => x.Id));

        void Check<T>(string name, Func<IQueryable<Item>, IQueryable<T>> query)
        {
            var expected = Text(query(Data().AsQueryable()));
            string actual;
            try
            {
                actual = Text(query(db.Items));
            }
            catch (Exception e)
            {
                actual = $"{e.GetType().Name}: {e.Message}";
            }

            if (actual != expected)
            {
                failures.Add($"{name}: expected {expected} actual {actual}");
            }
        }

        static string Text<T>(IQueryable<T> rows)
            => string.Join(" ", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));
    }

    // An array is equal to one with the same items on the server, and not in LINQ to objects.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void The_same_query_with_an_array_and_with_null(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "arraysWithNull");

        Assert.Equal([2], Equal(["a", "b"]));
        Assert.Equal([4, 5], Equal(null));
        Assert.Equal([1], Equal([null, "a"]));
        Assert.Equal([3], Equal([]));

        Assert.Equal([1, 3, 4, 5, 6], NotEqual(["a", "b"]));
        Assert.Equal([1, 2, 3, 6], NotEqual(null));

        List<int> Equal(List<string?>? tags)
            => db.Items.Where(x => x.Tags == tags).OrderBy(x => x.Id).Select(x => x.Id).ToList();

        List<int> NotEqual(List<string?>? tags)
            => db.Items.Where(x => x.Tags != tags).OrderBy(x => x.Id).Select(x => x.Id).ToList();
    }

    // Compared with the items one by one: an array is equal to one with the same items on the server, and not in LINQ to objects.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void A_list_that_has_null_contains_the_array(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "arraysWithNull");
        List<string?> ab = ["a", "b"];
        List<string?> withNull = [null, "a"];
        List<string?> onlyNull = [null];

        // The same query each time, so its plan comes from the cache.
        foreach (var (lists, expected) in new (List<List<string?>?>, int[])[]
                 {
                     ([ab, null], [2, 4, 5]),
                     ([ab], [2]),
                     ([null], [4, 5]),
                     ([null, withNull], [1, 4, 5]),
                     ([withNull, onlyNull], [1, 6]),
                     ([null, onlyNull, null, new()], [3, 4, 5, 6]),
                     ([], [])
                 })
        {
            int[] others = [.. Enumerable.Range(1, 6).Except(expected)];
            Assert.Equal(expected, Ids(x => lists.Contains(x.Tags)));
            Assert.Equal(others, Ids(x => !lists.Contains(x.Tags)));
            Assert.Equal(expected, Ids(x => lists.Contains(x.Part.Tags)));
            Assert.Equal(expected, Ids(x => lists.Contains(x.Tags) && x.Id > 0));
            Assert.Equal(expected.Except([4, 5]), Ids(x => lists.Contains(x.Tags) && x.Tags != null));
            Assert.Equal(expected, Ids(x => x.Parts.Any(p => p.N < 10 && lists.Contains(p.Tags))));
            Assert.Equal(others, Ids(x => !x.Parts.Any(p => p.N < 10 && lists.Contains(p.Tags))));
            Assert.Equal(expected.Length, db.Items.Count(x => lists.Contains(x.Tags)));
            Assert.Equal([.. others, .. expected], db.Items.OrderBy(x => lists.Contains(x.Tags)).ThenBy(x => x.Id).Select(x => x.Id).ToList());
        }

        int?[]?[] numbers = [null, ['a', 'b']];
        Assert.Equal([2, 4, 5], Ids(x => numbers.Contains(x.Numbers)));
        Assert.Equal([1, 3, 6], Ids(x => !numbers.Contains(x.Numbers)));
        Assert.Equal([2, 4, 5], Ids(x => new List<List<string?>?> { ab, null }.Contains(x.Tags)));

        List<int> Ids(System.Linq.Expressions.Expression<Func<Item, bool>> predicate)
            => db.Items.Where(predicate).OrderBy(x => x.Id).Select(x => x.Id).ToList();
    }

    [Fact]
    public void A_list_of_parameters_contains_the_array()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly, "arraysWithNull");
        var isIn = EF.CompileQuery((Db c, List<string?>? a, List<string?>? b)
            => c.Items.Where(x => new[] { a, b }.Contains(x.Tags)).OrderBy(x => x.Id).Select(x => x.Id));
        var isNotIn = EF.CompileQuery((Db c, List<string?>? a, List<string?>? b)
            => c.Items.Where(x => !new[] { a, b }.Contains(x.Tags)).OrderBy(x => x.Id).Select(x => x.Id));

        Assert.Equal([2, 4, 5], isIn(db, ["a", "b"], null).ToList());
        Assert.Equal([1, 3, 6], isNotIn(db, ["a", "b"], null).ToList());
        Assert.Equal([2, 6], isIn(db, ["a", "b"], [null]).ToList());
        Assert.Equal([1, 3, 4, 5], isNotIn(db, ["a", "b"], [null]).ToList());

        foreach (var (a, b, expected) in new (List<string?>?, List<string?>?, int[])[] { (["a", "b"], null, [2, 4, 5]), (["a", "b"], [null], [2, 6]), (null, null, [4, 5]) })
        {
            Assert.Equal(expected, db.Items.Where(x => new[] { a, b }.Contains(x.Tags)).OrderBy(x => x.Id).Select(x => x.Id).ToList());
            Assert.Equal(
                Enumerable.Range(1, 6).Except(expected),
                db.Items.Where(x => !new[] { a, b }.Contains(x.Tags)).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        }
    }

    // The driver path needs $expr for the null, which can't use an index, so it keeps the $in beside it.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void An_index_finds_the_arrays_of_a_list_that_is_read_once(MongoQueryProvider mode)
    {
        var (loggerFactory, spyLogger) = SpyLoggerProvider.Create();
        var collection = "arraysWithNullIndex" + mode;
        using var db = CreateContext(mode, collection, loggerFactory);
        var items = database.MongoDatabase.GetCollection<BsonDocument>(collection);
        items.Indexes.CreateOne(new CreateIndexModel<BsonDocument>("{ Tags: 1 }"));
        items.InsertMany(Enumerable.Range(100, 50).Select(id => new BsonDocument { { "_id", id }, { "_t", "Item" }, { "Tags", new BsonArray { "other" } } }));

        foreach (var (lists, expected) in new (List<string?>?[], int[])[] { ([["a", "b"], null], [2, 4, 5]), ([["a", "b"]], [2]), ([null], [4, 5]) })
        {
            var unread = new Queue<List<string?>?[]>([lists]);
            var once = Once();
            Assert.Equal(expected, db.Items.Where(x => once.Contains(x.Tags)).Select(x => x.Id).ToList().Order());

            var mql = spyLogger.GetLogMessagesByEventId(MongoEventId.ExecutedMqlQuery)[^1];
            var pipeline = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonArray>(mql[(mql.IndexOf(".aggregate(", StringComparison.Ordinal) + 11)..mql.LastIndexOf(')')]);
            var explained = database.MongoDatabase.RunCommand<BsonDocument>(new BsonDocument
            {
                { "explain", new BsonDocument { { "aggregate", collection }, { "pipeline", pipeline }, { "cursor", new BsonDocument() } } },
                { "verbosity", "executionStats" }
            });
            var examined = System.Text.RegularExpressions.Regex.Match(explained.ToJson(), "\"totalDocsExamined\" : (\\d+)").Groups[1].Value;
            Assert.True(examined != "" && int.Parse(examined) <= 15, $"{examined} documents examined by {mql}");

            IEnumerable<List<string?>?> Once()
            {
                foreach (var list in unread.Dequeue())
                {
                    yield return list;
                }
            }
        }
    }

    // LINQ to objects throws for a call on null.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void Equals_called_on_the_array(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "arraysWithNull");
        List<string?>? tags = null;
        Assert.Equal([4, 5], db.Items.Where(x => x.Tags!.Equals(tags)).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Equal([1, 2, 3, 6], db.Items.Where(x => !x.Tags!.Equals(tags)).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        tags = ["a", "b"];
        Assert.Equal([2], db.Items.Where(x => x.Tags!.Equals(tags)).OrderBy(x => x.Id).Select(x => x.Id).ToList());
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void A_member_of_a_derived_type(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "arraysWithNull");
        Assert.Equal([4], db.Items.Where(x => x is SpecialItem && (x as SpecialItem)!.SpecialTags == null).Select(x => x.Id).ToList());
        Assert.Equal([2, 6], db.Items
            .Where(x => x is SpecialItem && (x as SpecialItem)!.SpecialTags != null).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Equal([4], db.Items.Where(x => x is SpecialItem && ((SpecialItem)x).SpecialTags == null).Select(x => x.Id).ToList());
    }

    // $expr would find the same documents, but without an index.
    [Fact]
    public void A_null_check_is_a_plain_filter()
    {
        var (loggerFactory, spyLogger) = SpyLoggerProvider.Create();
        using var db = CreateContext(MongoQueryProvider.NativeOnly, "arraysWithNull", loggerFactory);
        List<string?>? tags = null;

        AssertFilter("""{ "Tags" : { "$eq" : null, "$not" : { "$type" : "array" } } }""", x => x.Tags == null);
        AssertFilter("""{ "Tags" : { "$eq" : null, "$not" : { "$type" : "array" } } }""", x => x.Tags == tags);
        AssertFilter("""{ "Tags" : { "$not" : { "$eq" : null, "$not" : { "$type" : "array" } } } }""", x => x.Tags != tags);
        AssertFilter("""{ "Plain" : { "$eq" : null } }""", x => x.Plain == null);
        tags = ["a", null];
        AssertFilter("""{ "Tags" : { "$eq" : ["a", null] } }""", x => x.Tags == tags);
        AssertFilter("""{ "Tags" : { "$ne" : ["a", null] } }""", x => x.Tags != tags);

        List<List<string?>?> lists = [["a", "b"], null];
        AssertFilter(
            """{ "Tags" : { "$in" : [["a", "b"], null], "$not" : { "$type" : "array", "$nin" : [["a", "b"]] } } }""", x => lists.Contains(x.Tags));
        AssertFilter(
            """{ "Tags" : { "$not" : { "$in" : [["a", "b"], null], "$not" : { "$type" : "array", "$nin" : [["a", "b"]] } } } }""",
            x => !lists.Contains(x.Tags));
        lists = [["a", null]];
        AssertFilter("""{ "Tags" : { "$in" : [["a", null]] } }""", x => lists.Contains(x.Tags));
        AssertFilter("""{ "Tags" : { "$nin" : [["a", null]] } }""", x => !lists.Contains(x.Tags));
        List<List<int>?> plain = [[1], null];
        AssertFilter("""{ "Plain" : { "$in" : [[1], null] } }""", x => plain.Contains(x.Plain));

        void AssertFilter(string expected, System.Linq.Expressions.Expression<Func<Item, bool>> predicate)
        {
            _ = db.Items.Where(predicate).ToList();
            Assert.Contains($$"""[{ "$match" : {{expected}} }]""", spyLogger.GetLogMessagesByEventId(MongoEventId.ExecutedMqlQuery)[^1]);
        }
    }

    // Neither has an element of the document that can be missing, so the bridge can't ask whether one is. Only the driver translates Truncate.
    [Fact]
    public void An_item_of_an_array_and_a_computed_array_in_a_query_that_falls_back()
    {
        using var db = CreateContext(MongoQueryProvider.Native, "arraysWithNull");
        var hour = new DateTime(2024, 1, 1, 5, 0, 0, DateTimeKind.Utc);
        var rows = db.Items.Where(x => x.Id != 5 && x.When.Truncate(DateTimeUnit.Hour) == hour);
        Assert.Equal([1, 2, 3, 6], rows.Where(x => x.Parts[0].Tags != null).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Equal([4], rows.Where(x => x.Parts[0].Tags == null).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Equal([4], rows.Where(x => (x.Id > 0 ? x.Tags : x.Part.Tags) == null).OrderBy(x => x.Id).Select(x => x.Id).ToList());
    }

    // Only the driver translates Truncate.
    [Fact]
    public void A_query_that_falls_back()
    {
        using var db = CreateContext(MongoQueryProvider.Native, "arraysWithNull");
        var hour = new DateTime(2024, 1, 1, 5, 0, 0, DateTimeKind.Utc);
        var rows = db.Items.Where(x => x.When.Truncate(DateTimeUnit.Hour) == hour);
        Assert.Equal([4, 5], rows.Where(x => x.Tags == null).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Equal([1, 2, 3, 6], rows.Where(x => x.Tags != null).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        List<List<string?>?> lists = [["a", "b"], null];
        Assert.Equal([2, 4, 5], rows.Where(x => lists.Contains(x.Tags)).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Equal([1, 3, 6], rows.Where(x => !lists.Contains(x.Tags)).OrderBy(x => x.Id).Select(x => x.Id).ToList());
    }

#if !EF8
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void ExecuteDelete_with_a_list_that_has_null_keeps_an_array_with_a_null_item(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "arraysWithNullBulkList" + mode);
        List<List<string?>?> lists = [["a", "b"], null];
        Assert.Equal(3, db.Items.Where(x => lists.Contains(x.Tags)).ExecuteDelete());
        Assert.Equal([1, 3, 6], db.Items.OrderBy(x => x.Id).Select(x => x.Id).ToList());
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void ExecuteDelete_keeps_an_array_with_a_null_item(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "arraysWithNullBulk" + mode);
        List<string?>? noTags = null;
        Assert.Equal(1, db.Items.Where(x => x.Id != 5 && x.Tags == null).ExecuteDelete());
        Assert.Equal(1, db.Items.Where(x => x.Tags == noTags).ExecuteDelete());
        Assert.Equal([1, 2, 3, 6], db.Items.OrderBy(x => x.Id).Select(x => x.Id).ToList());
    }
#endif

#if EF10 || EF11
    [Fact]
    public void ExecuteDelete_compares_an_entry_of_a_dictionary_with_a_variable()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly, "arraysWithNullBulkEntry");
        List<string?>? tags = null;
        Assert.Equal(1, db.Items.Where(x => x.Lists != null && x.Lists["k"] == tags).ExecuteDelete());
        tags = ["a", "b"];
        Assert.Equal(1, db.Items.Where(x => x.Lists!["k"] == tags).ExecuteDelete());
        Assert.Equal([1, 4, 5, 6], db.Items.OrderBy(x => x.Id).Select(x => x.Id).ToList());
    }
#endif

    // 1 and 6 have a null item, 4 has null, and 5 doesn't have the elements. The even ones are of the derived type.
    private static List<Item> Data()
        => [Create(1, [null, "a"]), Create(2, ["a", "b"]), Create(3, []), Create(4, null), Create(5, null), Create(6, [null])];

    private static Item Create(int id, string?[]? tags)
    {
        var item = id % 2 == 0 ? new SpecialItem { SpecialTags = tags?.ToList() } : new Item();
        item.Id = id;
        item.When = new DateTime(2024, 1, 1, 5, id, 0, DateTimeKind.Utc);
        item.Tags = tags?.ToList();
        item.Numbers = tags?.Select(t => t is null ? (int?)null : t[0]).ToArray();
        item.Plain = tags is null ? null : [id];
        item.Bytes = tags is null ? null : [1];
#if EF10 || EF11
        item.Lists = tags is null ? null : new() { ["k"] = id == 3 ? null : tags.ToList() };
#endif
        item.Joined = tags?.ToList();
        item.Part = new Part { N = id, Tags = tags?.ToList() };
        item.Parts = [new Part { N = id, Tags = tags?.ToList() }, new Part { N = id + 10, Tags = ["z"] }];
        return item;
    }

    private Db CreateContext(MongoQueryProvider mode, string collection, ILoggerFactory? loggerFactory = null)
    {
        var options = new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            // The model depends on the name of the collection.
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(mode);
        if (loggerFactory != null)
        {
            options.UseLoggerFactory(loggerFactory).EnableSensitiveDataLogging();
        }

        var db = new Db(options.Options, collection);
        if (!db.Items.Any())
        {
            db.AddRange(Data());
            db.SaveChanges();
            db.ChangeTracker.Clear();
            database.MongoDatabase.GetCollection<BsonDocument>(collection).UpdateOne(
                "{ _id: 5 }",
                "{ $unset: { Tags: 1, Numbers: 1, Plain: 1, Bytes: 1, Lists: 1, Joined: 1, 'Part.Tags': 1, 'Parts.0.Tags': 1 } }");
        }

        return db;
    }

    public class Item
    {
        public int Id { get; set; }
        public DateTime When { get; set; }
        public List<string?>? Tags { get; set; }
        public int?[]? Numbers { get; set; }
        public List<int>? Plain { get; set; }
        public byte[]? Bytes { get; set; }
#if EF10 || EF11
        // EF9 can't save it.
        public Dictionary<string, List<string?>?>? Lists { get; set; }
#endif
        public List<string?>? Joined { get; set; }
        public Part Part { get; set; } = new();
        public List<Part> Parts { get; set; } = [];
    }

    public class SpecialItem : Item
    {
        public List<string?>? SpecialTags { get; set; }
    }

    public class Part
    {
        public int N { get; set; }
        public List<string?>? Tags { get; set; }
    }

    private sealed class Db(DbContextOptions<Db> options, string collection) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SpecialItem>();
            modelBuilder.Entity<Item>(b =>
            {
                b.ToCollection(collection);
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Joined).HasConversion(v => string.Join(",", v!.Select(t => t ?? "")), v => v.Split(',', StringSplitOptions.None).ToList()!);
                b.OwnsOne(x => x.Part);
                b.OwnsMany(x => x.Parts);
            });
        }
    }
}
