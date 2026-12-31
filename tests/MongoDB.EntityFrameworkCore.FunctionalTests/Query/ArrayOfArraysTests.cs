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

using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A filter on a whole array whose items are arrays too (#586): <c>{ Nested: [] }</c> also matches <c>[[]]</c>. An array is equal to one with the same
/// items on the server, and not in LINQ to objects, so the expected rows are those whose JSON is the same.
/// </summary>
public class ArrayOfArraysTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly List<List<string?>?>?[] Values =
        [
            null, [], [[]], [[], []], [["a"]], [["a"], []], [[null]], [null], [null, []], [["a", "b"], ["a"]],
            // Text that a culture takes for the same, and the server doesn't: "a" too with a character that has no width, and an e with an accent.
            [["a\u200D"]], [["\u00E9"]], [["e\u0301"]]
        ];

    // Every value, and lists of which one value is an item of another.
    private static readonly List<List<List<string?>?>?>[] Lists =
        [[], [[]], [null], [[], [[]]], [[[]], [], null], [[], [["a"]]], [[null], []], [[null], null], [[["a"]], [["a"], []]],
            [[["a"]], [["a\u200D"]], [["e\u0301"]], [["\u00E9"]]], [.. Values]];

    private static string Json(object? value) => JsonSerializer.Serialize(value);

    [Fact]
    public void Equal_to_a_value()
    {
        using var db = CreateContext(Seed());
        foreach (var value in Values)
        {
            var array = value?.Select(v => v?.ToArray()).ToArray();
            AssertIds(db, value, x => x.Nested == value, x => x.Nested != value);
            AssertIds(db, value, x => x.Arrays == array, x => x.Arrays != array);
            AssertIds(db, value, x => x.Part.Nested == value, x => x.Part.Nested != value);
            AssertIds(db, value, x => x.Parts.Any(p => p.Nested == value), x => !x.Parts.Any(p => p.Nested == value));
            AssertIds(db, value, x => x.Nested == value && x.Part.Nested == value && x.Id >= 0, x => !(x.Nested == value && x.Id >= 0));
        }

        void AssertIds(Context context, object? value, Expression<Func<Item, bool>> equal, Expression<Func<Item, bool>> notEqual)
            => AssertAre(context, id => Json(Values[id]) == Json(value), Json(value), equal, notEqual);
    }

    [Fact]
    public void One_of_a_list()
    {
        using var db = CreateContext(Seed());
        foreach (var list in Lists)
        {
            var arrays = list.Select(value => value?.Select(v => v?.ToArray()).ToArray()).ToArray();
            AssertIds(x => list.Contains(x.Nested), x => !list.Contains(x.Nested));
            AssertIds(x => arrays.Contains(x.Arrays), x => !arrays.Contains(x.Arrays));
            AssertIds(x => list.Contains(x.Part.Nested), x => !list.Contains(x.Part.Nested));
            AssertIds(x => x.Parts.Any(p => list.Contains(p.Nested)), x => !x.Parts.Any(p => list.Contains(p.Nested)));
            AssertIds(
                x => list.Contains(x.Nested) && list.Contains(x.Part.Nested) && x.Id >= 0, x => !list.Contains(x.Nested) && !list.Contains(x.Part.Nested));

            void AssertIds(Expression<Func<Item, bool>> isIn, Expression<Func<Item, bool>> isNotIn)
                => AssertAre(db, id => list.Any(value => Json(value) == Json(Values[id])), Json(list), isIn, isNotIn);
        }
    }

    // One filter for each value would take seconds on a large collection.
    [Fact]
    public void Many_values_with_an_item_among_them_share_a_filter()
    {
        var (loggerFactory, spyLogger) = SpyLoggerProvider.Create();
        using var db = CreateContext(Seed(), loggerFactory);
        List<List<List<string?>?>?> lists = [[], .. Enumerable.Range(0, 100).Select(i => new List<List<string?>?> { new() { "v" + i }, new() }), [["a"], []]];

        Assert.Equal([1, 5], db.Items.Where(x => lists.Contains(x.Nested)).Select(x => x.Id).ToList().Order());
        Assert.Equal(2, spyLogger.GetLogMessagesByEventId(MongoEventId.ExecutedMqlQuery)[^1].Split("$elemMatch").Length - 1);
    }

    [Fact]
    public void One_of_two_parameters()
    {
        using var db = CreateContext(Seed());
        foreach (var (a, b) in new[] { (Values[1], Values[2]), (Values[0], Values[1]), (Values[7], Values[4]) })
        {
            AssertAre(
                db, id => Json(Values[id]) == Json(a) || Json(Values[id]) == Json(b), Json(a) + Json(b),
                x => new[] { a, b }.Contains(x.Nested), x => !new[] { a, b }.Contains(x.Nested));
        }
    }

    // The items can hold no array, so the value can't be that of an item.
    [Fact]
    public void Only_an_array_of_arrays_gets_another_condition()
    {
        var (loggerFactory, spyLogger) = SpyLoggerProvider.Create();
        using var db = CreateContext(Seed(), loggerFactory);
        List<string> tags = ["a"];
        List<byte[]> blobs = [[1]];
        List<List<string?>?> nested = [];
        List<List<List<string?>?>?> lists = [[], [[]]];

        AssertFilter("""{ "Tags" : { "$eq" : ["a"] } }""", x => x.Tags == tags);
        AssertFilter("""{ "Blobs" : { "$eq" : [{ "$binary" : { "base64" : "AQ==", "subType" : "00" } }] } }""", x => x.Blobs == blobs);
        AssertFilter("""{ "Nested" : { "$eq" : [], "$not" : { "$elemMatch" : { "$eq" : [] } } } }""", x => x.Nested == nested);
        AssertFilter("""{ "Nested" : { "$not" : { "$eq" : [], "$not" : { "$elemMatch" : { "$eq" : [] } } } } }""", x => x.Nested != nested);
        AssertFilter(
            """{ "$or" : [{ "Nested" : { "$in" : [[]], "$not" : { "$elemMatch" : { "$in" : [[]] } } } }, { "Nested" : { "$in" : [[[]]], "$not" : { "$elemMatch" : { "$in" : [[[]]] } } } }] }""",
            x => lists.Contains(x.Nested));

        void AssertFilter(string expected, Expression<Func<Item, bool>> predicate)
        {
            _ = db.Items.Where(predicate).ToList();
            Assert.Contains($$"""[{ "$match" : {{expected}} }]""", spyLogger.GetLogMessagesByEventId(MongoEventId.ExecutedMqlQuery)[^1]);
        }
    }

    [Fact]
    public void An_index_finds_the_arrays()
    {
        var (loggerFactory, spyLogger) = SpyLoggerProvider.Create();
        var suffix = Seed();
        using var db = CreateContext(suffix, loggerFactory);
        var items = database.MongoDatabase.GetCollection<BsonDocument>("items" + suffix);
        items.Indexes.CreateOne(new CreateIndexModel<BsonDocument>("{ Nested: 1 }"));
        items.InsertMany(Enumerable.Range(100, 50).Select(id => new BsonDocument { { "_id", id }, { "Nested", new BsonArray { new BsonArray { "other" } } } }));

        List<List<string?>?> value = [["a"]];
        List<List<List<string?>?>?> lists = [[["a"]], [[]], []];
        Assert.Equal([4], db.Items.Where(x => x.Nested == value).Select(x => x.Id).ToList());
        AssertUsesIndex();
        Assert.Equal([1, 2, 4], db.Items.Where(x => lists.Contains(x.Nested)).Select(x => x.Id).ToList().Order());
        AssertUsesIndex();

        void AssertUsesIndex()
        {
            var mql = spyLogger.GetLogMessagesByEventId(MongoEventId.ExecutedMqlQuery)[^1];
            var pipeline = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonArray>(
                mql[(mql.IndexOf(".aggregate(", StringComparison.Ordinal) + 11)..mql.LastIndexOf(')')]);
            var explained = database.MongoDatabase.RunCommand<BsonDocument>(new BsonDocument
            {
                { "explain", new BsonDocument { { "aggregate", "items" + suffix }, { "pipeline", pipeline }, { "cursor", new BsonDocument() } } },
                { "verbosity", "executionStats" }
            });
            var examined = System.Text.RegularExpressions.Regex.Match(explained.ToJson(), "\"totalDocsExamined\" : (\\d+)").Groups[1].Value;
            // Two filters of an $or can both examine a document. Without the index it would be all 60.
            Assert.True(examined != "" && int.Parse(examined) <= 2 * Values.Length, $"{examined} documents examined by {mql}");
        }
    }

    // What counts is the array that is stored.
    [Fact]
    public void A_property_that_is_converted_to_an_array()
    {
        using var db = CreateContext(Seed());
        Wrapper? none = null;
        Wrapper?[] wrappers = [null, new(["b"])];
        Assert.Equal([0], Ids(x => x.Wrapped == null));
        Assert.Equal([0], Ids(x => x.Wrapped == none));
        Assert.Equal(Enumerable.Range(1, Values.Length - 1), Ids(x => x.Wrapped != none));
        Assert.Equal([0], Ids(x => wrappers.Contains(x.Wrapped)));
        wrappers = [new([null, "a"])];
        Assert.Equal(Enumerable.Range(1, Values.Length - 1), Ids(x => wrappers.Contains(x.Wrapped)));

        List<int> Ids(Expression<Func<Item, bool>> predicate)
            => db.Items.Where(predicate).OrderBy(x => x.Id).Select(x => x.Id).ToList();
    }

#if !EF8
    [Fact]
    public void ExecuteDelete_takes_only_the_array_itself()
    {
        using var db = CreateContext(Seed());
        List<List<string?>?> empty = [];
        List<List<List<string?>?>?> lists = [[["a"]], null];
        Assert.Equal(1, db.Items.Where(x => x.Nested == empty).ExecuteDelete());
        Assert.Equal(2, db.Items.Where(x => lists.Contains(x.Nested)).ExecuteDelete());
        Assert.Equal([2, 3, .. Enumerable.Range(5, Values.Length - 5)], db.Items.OrderBy(x => x.Id).Select(x => x.Id).ToList());
    }
#endif

    private static void AssertAre(
        Context db, Func<int, bool> isExpected, string because, Expression<Func<Item, bool>> predicate, Expression<Func<Item, bool>> negated)
    {
        var ids = Enumerable.Range(0, Values.Length).ToList();
        var actual = db.Items.Where(predicate).Select(x => x.Id).ToList();
        var others = db.Items.Where(negated).Select(x => x.Id).ToList();
        Assert.True(
            ids.Where(isExpected).SequenceEqual(actual.Order()) && ids.Where(id => !isExpected(id)).SequenceEqual(others.Order()),
            $"{predicate} for {because}: {string.Join(",", actual)}, and negated {string.Join(",", others)}");
    }

    private string Seed()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var db = CreateContext(suffix);
        db.AddRange(Values.Select((value, id) => new Item
        {
            Id = id,
            Nested = value,
            Arrays = value?.Select(v => v?.ToArray()).ToArray(),
            Tags = ["a"],
            Blobs = [[1]],
            Wrapped = id == 0 ? null : new Wrapper([null, "a"]),
            Part = new Part { Nested = value },
            Parts = [new Part { Nested = value }, new Part { Nested = [["z"]] }]
        }));
        db.SaveChanges();
        return suffix;
    }

    private Context CreateContext(string suffix, ILoggerFactory? loggerFactory = null)
    {
        var builder = new DbContextOptionsBuilder<Context>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .EnableSensitiveDataLogging()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        if (loggerFactory != null)
        {
            builder.UseLoggerFactory(loggerFactory);
        }

        new MongoDbContextOptionsBuilder(builder).UseQueryProvider(MongoQueryProvider.NativeOnly);
        return new Context(builder.Options, suffix);
    }

    private sealed class Context(DbContextOptions options, string suffix) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(b =>
            {
                b.ToCollection("items" + suffix);
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Wrapped).HasConversion(
                    v => v!.Items, v => new Wrapper(v), new ValueComparer<Wrapper>((x, y) => ReferenceEquals(x, y), x => 0, x => x));
                b.OwnsOne(x => x.Part);
                b.OwnsMany(x => x.Parts);
            });
    }

    public class Item
    {
        public int Id { get; set; }
        public List<List<string?>?>? Nested { get; set; }
        public string?[]?[]? Arrays { get; set; }
        public List<string> Tags { get; set; } = [];
        public List<byte[]> Blobs { get; set; } = [];
        public Wrapper? Wrapped { get; set; }
        public Part Part { get; set; } = null!;
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public List<List<string?>?>? Nested { get; set; }
    }

    public class Wrapper(IEnumerable<string?> items)
    {
        public IEnumerable<string?> Items { get; } = items;
    }
}
