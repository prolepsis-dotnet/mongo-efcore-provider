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

using System.Collections;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// #280: set operations over whole numbers that the two sides store as different types of number, and over rows with a nested object, whose fields the
/// server can put in another order. Every query is compared with LINQ to objects.
/// </summary>
[XUnitCollection(nameof(SetOperationStoredNumberTests))]
public class SetOperationStoredNumberTests(SetOperationStoredNumberTests.Fixture fixture)
    : IClassFixture<SetOperationStoredNumberTests.Fixture>
{
    public class Reading
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Plain { get; set; }
        public int AsLong { get; set; }
        public int AsDouble { get; set; }
        public int AsDecimal { get; set; }
        public int AsText { get; set; }
        public int Doubled { get; set; }
        public int? Optional { get; set; }
        public int? OptionalAsLong { get; set; }
        public int? OptionalAsDouble { get; set; }
        public long Big { get; set; }
        public long BigAsDecimal { get; set; }
        public long BigAsDouble { get; set; }
        public long BigAsInt { get; set; }
        public long? OptionalBigAsInt { get; set; }
        public int AsShort { get; set; }
        public double Weight { get; set; }
        public double WeightAsDecimal { get; set; }
        public Size Size { get; set; } = new();
        public List<Part> Parts { get; set; } = [];
    }

    public class Size
    {
        public int Width { get; set; }
        public int WidthAsDouble { get; set; }
    }

    public class Part
    {
        public int CountAsDouble { get; set; }
    }

    public record Row(string Name, int Value);

    // Some values are in both sides and some in one, and some only fit a long.
    private static List<Reading> Readings()
        => Enumerable.Range(1, 4).Select(i => new Reading
        {
            Id = i, Name = "n" + i % 2, Plain = i, AsLong = i + 1, AsDouble = i + 2, AsDecimal = 5 - i, AsText = i, Doubled = i,
            Optional = i == 2 ? null : i, OptionalAsLong = i == 3 ? null : i, OptionalAsDouble = i == 1 ? null : i,
            Big = i == 4 ? 5_000_000_000 : i, BigAsDecimal = i == 1 ? 5_000_000_000 : i, BigAsDouble = i + 1, BigAsInt = i + 1,
            OptionalBigAsInt = i == 2 ? null : i + 1, AsShort = i + 1,
            Weight = i / 2.0, WeightAsDecimal = i / 4.0,
            Size = new Size { Width = i, WidthAsDouble = i + 1 },
            Parts = [new Part { CountAsDouble = i + 1 }, new Part { CountAsDouble = 7 }]
        }).ToList();

    private static readonly Dictionary<string, Func<IQueryable<Reading>, object?>> Queries = CreateQueries();

    private static Dictionary<string, Func<IQueryable<Reading>, object?>> CreateQueries()
    {
        var queries = new Dictionary<string, Func<IQueryable<Reading>, object?>>
        {
            ["Where"] = q => q.Select(x => x.Plain).Concat(q.Select(x => x.AsDouble)).Where(v => v > 3).ToList(),
            ["Where on a member"] = q => q.Select(x => new { x.Name, V = x.AsDouble }).Concat(q.Select(x => new { x.Name, V = x.Plain })).Where(x => x.V == 3).ToList(),
            ["Where with a division"] = q => q.Select(x => new { V = x.AsDouble }).Concat(q.Select(x => new { V = x.Plain })).Where(x => x.V / 2 == 1).ToList(),
            ["OrderBy and Take"] = q => q.Select(x => x.AsDouble).Union(q.Select(x => x.AsLong)).OrderByDescending(v => v).Take(3).ToList(),
            ["Sum"] = q => q.Select(x => x.AsDouble).Concat(q.Select(x => x.Plain)).Sum(),
            ["Sum of a member"] = q => q.Select(x => new { V = x.AsDouble }).Concat(q.Select(x => new { V = x.Plain })).Sum(x => x.V),
            ["Average"] = q => q.Select(x => x.Plain).Concat(q.Select(x => x.AsDouble)).Average(),
            ["Max"] = q => q.Select(x => x.AsDouble).Concat(q.Select(x => x.Plain)).Max(),
            ["Min of nullables"] = q => q.Select(x => x.OptionalAsLong).Concat(q.Select(x => x.Optional)).Min(),
            ["Count"] = q => q.Select(x => x.AsDouble).Union(q.Select(x => x.Plain)).Count(v => v > 2),
            ["Contains"] = q => q.Select(x => x.AsDouble).Union(q.Select(x => x.Plain)).Contains(6),
            ["Distinct after"] = q => q.Select(x => x.AsDouble).Concat(q.Select(x => x.Plain)).Distinct().ToList(),
            ["GroupBy the number"] = q => q.Select(x => new { x.Name, V = x.AsDouble }).Concat(q.Select(x => new { x.Name, V = x.Plain }))
                .GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }).ToList(),
            ["GroupBy with a Sum"] = q => q.Select(x => new { x.Name, V = x.AsDouble }).Concat(q.Select(x => new { x.Name, V = x.Plain }))
                .GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Sum(x => x.V), M = g.Max(x => x.V) }).ToList(),
            ["Three sides"] = q => q.Select(x => x.Plain).Concat(q.Select(x => x.AsLong)).Union(q.Select(x => x.AsDouble)).ToList(),
            ["Two sides alike, then another"] = q => q.Select(x => new { V = x.AsLong }).Concat(q.Where(x => x.Id > 2).Select(x => new { V = x.AsLong }))
                .Where(x => x.V > 2).Concat(q.Select(x => new { V = x.Plain })).ToList(),
            ["A Union as the second side"] = q => q.Select(x => x.Plain).Concat(q.Select(x => x.AsLong).Union(q.Select(x => x.AsDouble))).ToList(),
            ["A Concat of one property as the second side"] = q => q.Select(x => x.Plain)
                .Except(q.Select(x => x.AsLong).Concat(q.Where(x => x.Id > 2).Select(x => x.AsLong))).ToList(),
            ["A Distinct as the first side"] = q => q.Select(x => x.AsDouble).Distinct().Union(q.Select(x => x.Plain)).ToList(),
            ["A Distinct as the first side, then a larger number"] = q => q.Select(x => x.BigAsInt).Distinct().Union(q.Select(x => x.Big)).ToList(),
            ["A Distinct of rows as the first side, then a larger number"] = q => q.Select(x => new { x.Name, V = x.BigAsInt }).Distinct()
                .Concat(q.Select(x => new { x.Name, V = x.Big })).ToList(),
            ["A Distinct of nullables, then a larger number"] = q => q.Select(x => x.OptionalBigAsInt).Distinct().Union(q.Select(x => (long?)x.Big)).ToList(),
            ["A group key, then a larger number"] = q => q.GroupBy(x => x.BigAsInt).Select(g => new { V = g.Key, N = g.Count() })
                .Concat(q.Select(x => new { V = x.Big, N = 0 })).ToList(),
            ["A Max of a group, then a larger number"] = q => q.GroupBy(x => x.Name).Select(g => new { K = g.Key, V = g.Max(x => x.BigAsInt) })
                .Concat(q.Select(x => new { K = x.Name, V = x.Big })).ToList(),
            ["A cast to nullable of a Distinct"] = q => q.Select(x => (int?)x.AsDouble).Distinct().Union(q.Select(x => x.Optional)).ToList(),
            ["Where on nullables"] = q => q.Select(x => x.OptionalAsLong).Concat(q.Select(x => x.Optional)).Where(v => v != 1).ToList(),
            ["OrderBy on nullables"] = q => q.Select(x => new { x.Id, V = x.OptionalAsLong }).Concat(q.Select(x => new { x.Id, V = x.Optional }))
                .OrderBy(x => x.V).ThenByDescending(x => x.Id).Take(4).ToList(),
            ["A Distinct as the second side"] = q => q.Select(x => new { x.Name, V = x.Plain }).Intersect(q.Select(x => new { x.Name, V = x.AsDouble }).Distinct()).ToList(),
            ["A Distinct of nullables"] = q => q.Select(x => x.OptionalAsLong).Distinct().Union(q.Select(x => x.Optional)).ToList(),
            ["A GroupBy as the first side"] = q => q.GroupBy(x => x.AsDouble).Select(g => new { V = g.Key, N = g.Count() }).Concat(q.Select(x => new { V = x.Plain, N = 0 })).ToList(),
            ["A Max of a group"] = q => q.Select(x => new { K = x.Name, V = x.Plain }).Union(q.GroupBy(x => x.Name).Select(g => new { K = g.Key, V = g.Max(x => x.AsDouble) })).ToList(),
            ["A SelectMany"] = q => q.SelectMany(x => x.Parts, (x, p) => new { x.Name, V = p.CountAsDouble }).Union(q.Select(x => new { x.Name, V = x.Plain })).ToList(),
            ["A Join"] = q => q.Join(q, a => a.Id, b => b.Plain, (a, b) => new { a.Name, V = b.AsDouble }).Union(q.Select(x => new { x.Name, V = x.Plain })).ToList(),
            ["Several members"] = q => q.Select(x => new { A = x.AsDouble, B = x.Plain, C = x.BigAsDecimal }).Union(q.Select(x => new { A = x.Plain, B = x.AsLong, C = x.Big })).ToList(),
            // These are wrong without the numbers too: the order of the fields.
            ["Nested, a Distinct, Except"] = q => q.Select(x => new { x.Name, N = new { V = x.Plain } }).Distinct().Except(q.Select(x => new { x.Name, N = new { V = x.Plain } })).ToList(),
            ["Nested, a GroupBy, Distinct after"] = q => q.GroupBy(x => x.Name).Select(g => new { g.Key, N = new { C = g.Count() } })
                .Concat(q.Select(x => new { Key = x.Name, N = new { C = x.Plain } })).Distinct().ToList(),
            ["Nested twice"] = q => q.Select(x => new { x.Name, N = new { x.Id, M = new { V = x.Plain } } }).Distinct()
                .Intersect(q.Select(x => new { x.Name, N = new { x.Id, M = new { V = x.Plain } } })).ToList()
        };

        Add("int, Int64", x => x.Plain, x => x.AsLong);
        Add("Int64, int", x => x.AsLong, x => x.Plain);
        Add("Double, Decimal128", x => x.AsDouble, x => x.AsDecimal);
        Add("in a row", x => new { x.Name, V = x.Plain }, x => new { x.Name, V = x.AsDouble });
        Add("nullable", x => x.OptionalAsLong, x => x.Optional);
        Add("long, Decimal128", x => x.Big, x => x.BigAsDecimal);
        Add("long, Double", x => x.BigAsDouble, x => x.Big);
        // Read as it is stored on the first side, 5,000,000,000 would overflow.
        Add("long as Int32, long", x => x.BigAsInt, x => x.Big);
        Add("nullable long as Int32, long", x => x.OptionalBigAsInt, x => (long?)x.Big);
        Add("int as a short, a larger int", x => x.AsShort, x => x.Plain * 100_000);
        Add("nested long as Int32, long", x => new { x.Name, N = new { V = x.BigAsInt } }, x => new { x.Name, N = new { V = x.Big } });
        Add("a cast to nullable, nullable", x => (int?)x.AsDouble, x => x.Optional);
        Add("a cast to nullable, nullable as Int64", x => (int?)x.AsDouble, x => x.OptionalAsLong);
        Add("nullable, a cast to nullable", x => x.Optional, x => (int?)x.AsDouble);
        Add("a cast to nullable in a row", x => new { x.Name, V = (int?)x.AsDouble }, x => new { x.Name, V = x.Optional });
        Add("both stored as Double, a cast to nullable, nullable", x => (int?)x.AsDouble, x => x.OptionalAsDouble);
        Add("both stored as Double, a cast to nullable in a row", x => new { x.Name, V = (int?)x.AsDouble }, x => new { x.Name, V = x.OptionalAsDouble });
        Add("a widening cast in a row", x => new { x.Name, V = (long)x.AsDouble }, x => new { x.Name, V = x.Big });
        Add("nested nullables", x => new { x.Name, N = new { V = x.Optional } }, x => new { x.Name, N = new { V = x.OptionalAsLong } });
        Add("a constant", x => x.AsDouble, x => 4);
        Add("a computed number", x => x.AsLong, x => x.Plain + 1);
        Add("an owned object's", x => x.Size.WidthAsDouble, x => x.Size.Width);
        Add("nested", x => new { x.Name, N = new { V = x.AsDouble } }, x => new { x.Name, N = new { V = x.Plain } });
        Add("a record", x => new Row(x.Name, x.Plain), x => new Row(x.Name, x.AsDecimal));
        return queries;

        void Add<T>(string name, System.Linq.Expressions.Expression<Func<Reading, T>> first, System.Linq.Expressions.Expression<Func<Reading, T>> second)
        {
            queries.Add(name + ": Concat", q => q.Select(first).Concat(q.Select(second)).ToList());
            queries.Add(name + ": Union", q => q.Select(first).Union(q.Select(second)).ToList());
            queries.Add(name + ": Intersect", q => q.Select(first).Intersect(q.Select(second)).ToList());
            queries.Add(name + ": Except", q => q.Select(first).Except(q.Select(second)).ToList());
        }
    }

    public static IEnumerable<object[]> QueryNames()
        => Queries.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(QueryNames))]
    public void Gives_the_rows_of_LINQ_to_objects(string name)
    {
        using var db = fixture.CreateContext();

        Assert.Equal(Rows(Queries[name](Readings().AsQueryable())), Rows(Queries[name](db.Entities.AsNoTracking())));
    }

    private static readonly Dictionary<string, Func<IQueryable<Reading>, object?>> RefusedQueries = new()
    {
        // #476
        ["a number as text"] = q => q.Select(x => x.Plain).Concat(q.Select(x => x.AsText)).ToList(),
        ["a converter of the model's own"] = q => q.Select(x => x.Plain).Concat(q.Select(x => x.Doubled)).ToList(),
        // 0.1 as a Double and as a Decimal128 are different numbers.
        ["a double as a Decimal128"] = q => q.Select(x => x.Weight).Union(q.Select(x => x.WeightAsDecimal)).ToList(),
        ["one of two members"] = q => q.Select(x => new { A = x.Plain, B = x.Plain }).Concat(q.Select(x => new { A = x.AsLong, B = x.AsText })).ToList()
    };

    public static IEnumerable<object[]> RefusedQueryNames()
        => RefusedQueries.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(RefusedQueryNames))]
    public void Refuses_what_the_server_cannot_convert(string name)
    {
        using var db = fixture.CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(() => RefusedQueries[name](db.Entities.AsNoTracking()));
    }

    // The first number was replaced before the second one declined the query, which the driver then has to answer as it was written.
    [Fact]
    public void A_declined_query_still_works_through_the_fallback()
    {
        using var db = fixture.CreateContext(MongoQueryProvider.Native);

        Assert.Equal(
            Rows(RefusedQueries["one of two members"](Readings().AsQueryable())),
            Rows(RefusedQueries["one of two members"](db.Entities.AsNoTracking())));
    }

    [Fact]
    public void Only_a_number_that_is_not_stored_as_itself_is_converted()
    {
        List<string> logs = [];
        using var db = fixture.CreateContext(logs: logs);

        db.Entities.Select(x => new { V = x.Plain }).Concat(db.Entities.Select(x => new { V = x.AsDouble })).ToList();
        db.Entities.Select(x => new { V = x.AsDouble }).Concat(db.Entities.Select(x => new { V = x.AsDouble })).ToList();

        var mql = logs.Where(l => l.Contains(".aggregate(")).ToList();
        Assert.Contains("\"V\" : \"$Plain\"", mql[0]);
        Assert.Contains("\"V\" : { \"$toInt\" : \"$AsDouble\" }", mql[0]);
        Assert.DoesNotContain("$toInt", mql[1]);
    }

    // A document of another program, or from before the property was there.
    [Fact]
    public void A_missing_number_is_null_like_one_stored_as_null()
    {
        using var db = fixture.CreateContext(missing: true);

        Assert.Equal([null, 1], db.Entities.Select(x => x.OptionalAsLong).Union(db.Entities.Select(x => x.Optional)).ToList().Order());
        Assert.Equal([null, 1], db.Entities.Select(x => x.Optional).Intersect(db.Entities.Select(x => x.OptionalAsLong)).ToList().Order());
        Assert.Empty(db.Entities.Select(x => new { V = x.OptionalAsLong }).Except(db.Entities.Select(x => new { V = x.Optional })).ToList());
    }

    [Fact]
    public void A_number_of_a_document_that_is_not_there_is_null_where_it_can_be()
    {
        using var db = fixture.CreateContext();

        var joined = from a in db.Entities
                     join b in db.Entities.Where(x => x.Id != 4) on a.Id equals b.Plain into bs
                     from b in bs.DefaultIfEmpty()
                     select b.OptionalAsLong;

        Assert.Equal([null, null, null, 1, 1, 2, 3, 4], joined.Concat(db.Entities.Select(x => x.Optional)).ToList().Order());
        Assert.Equal([null, 1, 2, 3, 4], db.Entities.Select(x => x.Optional).Union(joined).ToList().Order());
    }

    // It must not be read as 0, whatever the number is in.
    private static readonly Dictionary<string, Func<IQueryable<Reading>, object?>> QueriesOfAMissingNumber = new()
    {
        ["bare, first"] = q => q.Select(x => x.AsDouble).Concat(q.Select(x => x.Plain)).ToList(),
        ["bare, second"] = q => q.Select(x => x.Plain).Concat(q.Select(x => x.AsDouble)).ToList(),
        ["in a row, first"] = q => q.Select(x => new { x.Id, V = x.AsDouble }).Concat(q.Select(x => new { x.Id, V = x.Plain })).ToList(),
        ["in a row, second"] = q => q.Select(x => new { x.Id, V = x.Plain }).Concat(q.Select(x => new { x.Id, V = x.AsDouble })).ToList(),
        ["nested, first"] = q => q.Select(x => new { x.Id, N = new { V = x.AsDouble } }).Concat(q.Select(x => new { x.Id, N = new { V = x.Plain } })).ToList(),
        ["nested, second"] = q => q.Select(x => new { x.Id, N = new { V = x.Plain } }).Concat(q.Select(x => new { x.Id, N = new { V = x.AsDouble } })).ToList(),
        ["a Distinct"] = q => q.Select(x => x.AsDouble).Distinct().Union(q.Select(x => x.Plain)).ToList(),
        ["a Distinct of rows"] = q => q.Select(x => new { x.Id, V = x.AsDouble }).Distinct().Union(q.Select(x => new { x.Id, V = x.Plain })).ToList(),
        ["a Distinct, second"] = q => q.Select(x => x.Plain).Union(q.Select(x => x.AsDouble).Distinct()).ToList(),
        ["an owned object that isn't there"] = q => q.Select(x => x.Size.WidthAsDouble).Concat(q.Select(x => x.Plain)).ToList(),
        ["an owned object that isn't there, second"] = q => q.Select(x => new { V = x.Plain }).Concat(q.Select(x => new { V = x.Size.WidthAsDouble })).ToList(),
        ["beside a computed number"] = q => q.Select(x => x.Plain + 1).Concat(q.Select(x => x.AsDouble)).ToList(),
        ["the third side"] = q => q.Select(x => new { x.Id, N = new { V = x.Plain } }).Concat(q.Select(x => new { x.Id, N = new { V = x.Plain } }))
            .Concat(q.Select(x => new { x.Id, N = new { V = x.AsDouble } })).ToList(),
        ["a nested second side"] = q => q.Select(x => new { x.Id, N = new { V = x.Plain } }).Concat(q.Where(x => x.Id == 1).Select(x => new { x.Id, N = new { V = x.Plain } })
            .Concat(q.Select(x => new { x.Id, N = new { V = x.AsDouble } }))).ToList(),
        ["the First after it"] = q => q.Select(x => new { x.Id, V = x.AsDouble }).Concat(q.Select(x => new { x.Id, V = x.Plain })).OrderBy(x => x.Id).Skip(2).First(),
        ["a group key"] = q => q.GroupBy(x => x.AsDouble).Select(g => new { V = g.Key, N = g.Count() }).Concat(q.Select(x => new { V = x.Plain, N = 0 })).ToList(),
        ["a group key, second"] = q => q.Select(x => new { V = x.Plain, N = 0 }).Concat(q.GroupBy(x => x.AsDouble).Select(g => new { V = g.Key, N = g.Count() })).ToList(),
        ["a Max of a group"] = q => q.GroupBy(x => x.Id).Select(g => new { g.Key, V = g.Max(x => x.AsDouble) }).Concat(q.Select(x => new { Key = x.Id, V = x.Plain })).ToList(),
        ["a Max of a group, second"] = q => q.Select(x => new { Key = x.Id, V = x.Plain }).Concat(q.GroupBy(x => x.Id).Select(g => new { g.Key, V = g.Max(x => x.AsDouble) })).ToList()
    };

    public static IEnumerable<object[]> MissingNumberQueryNames()
        => QueriesOfAMissingNumber.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(MissingNumberQueryNames))]
    public void A_missing_required_number_throws(string name)
    {
        using var db = fixture.CreateContext(missing: true);

        var exception = Assert.ThrowsAny<InvalidOperationException>(() => QueriesOfAMissingNumber[name](db.Entities.AsNoTracking()));

        Assert.IsNotType<NativeTranslationNotSupportedException>(exception);
    }

    // Nothing is converted for the set operation here, so a missing number is read as it is without one.
    [Fact]
    public void A_cast_in_the_query_does_not_change_how_a_missing_number_is_read()
    {
        using var db = fixture.CreateContext(missing: true);
        var weights = db.Entities.Where(x => x.Id == 1);

        Assert.Equal([1, 7], db.Entities.Where(x => x.Id == 1).Select(x => x.Plain).Concat(weights.Select(x => (int)x.Weight)).ToList().Order());
        Assert.Equal([0, 7], db.Entities.Where(x => x.Id == 4).Select(x => x.Plain).Concat(weights.Select(x => (int)x.Weight)).ToList().Order());
        Assert.Equal(
            [new { V = 0, N = 4 }, new { V = 7, N = 0 }],
            db.Entities.GroupBy(x => x.Size.Width).Select(g => new { V = g.Key, N = g.Count() })
                .Concat(weights.Select(x => new { V = (int)x.Weight, N = 0 })).ToList().OrderBy(x => x.V));
    }

    private static object? Rows(object? result)
        => result is IEnumerable rows ? rows.Cast<object?>().Select(r => r?.ToString() ?? "null").Order(StringComparer.Ordinal).ToList() : result;

    public class Fixture : TemporaryDatabaseFixture
    {
        private readonly Lazy<TestCollection<Reading>> _readings;
        private readonly Lazy<TestCollection<Reading>> _incomplete;

        public Fixture()
        {
            _readings = new(() =>
            {
                var collection = OpenCollection<Reading>("readings");
                using var db = CreateContext(collection, MongoQueryProvider.NativeOnly, logs: null);
                db.Entities.AddRange(Readings());
                db.SaveChanges();

                var first = Raw(collection).Find(d => d["_id"] == 1).Single();
                Assert.Equal(
                    [BsonType.Int32, BsonType.Int64, BsonType.Double, BsonType.Decimal128, BsonType.Decimal128, BsonType.Double, BsonType.Int32],
                    new[] { "Plain", "AsLong", "AsDouble", "AsDecimal", "BigAsDecimal", "BigAsDouble", "BigAsInt" }.Select(n => first[n].BsonType));
                return collection;
            });
            _incomplete = new(() =>
            {
                var collection = OpenCollection<Reading>("incomplete");
                Raw(collection).InsertMany(
                [
                    new BsonDocument { { "_id", 1 }, { "Plain", 1 }, { "AsDouble", 1.0 }, { "Optional", 1 }, { "OptionalAsLong", 1L }, { "Weight", 7.0 } },
                    new BsonDocument { { "_id", 2 }, { "Plain", 2 } },
                    new BsonDocument { { "_id", 3 }, { "Plain", 3 }, { "Optional", BsonNull.Value }, { "OptionalAsLong", BsonNull.Value } },
                    new BsonDocument { { "_id", 4 }, { "AsDouble", 4.0 } }
                ]);
                return collection;
            });
        }

        internal SingleEntityDbContext<Reading> CreateContext(
            MongoQueryProvider provider = MongoQueryProvider.NativeOnly, List<string>? logs = null, bool missing = false)
            => CreateContext((missing ? _incomplete : _readings).Value, provider, logs);

        private static IMongoCollection<BsonDocument> Raw(TestCollection<Reading> collection)
            => collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);

        private static SingleEntityDbContext<Reading> CreateContext(TestCollection<Reading> collection, MongoQueryProvider provider, List<string>? logs)
            => SingleEntityDbContext.Create(
                collection,
                modelBuilderAction: mb =>
                {
                    var reading = mb.Entity<Reading>();
                    reading.Property(e => e.AsLong).HasConversion<long>();
                    reading.Property(e => e.AsDouble).HasBsonRepresentation(BsonType.Double);
                    reading.Property(e => e.AsDecimal).HasBsonRepresentation(BsonType.Decimal128);
                    reading.Property(e => e.AsText).HasBsonRepresentation(BsonType.String);
                    reading.Property(e => e.Doubled).HasConversion(v => v * 2, v => v / 2);
                    reading.Property(e => e.OptionalAsLong).HasConversion<long?>();
                    reading.Property(e => e.BigAsDecimal).HasBsonRepresentation(BsonType.Decimal128);
                    reading.Property(e => e.BigAsDouble).HasBsonRepresentation(BsonType.Double);
                    reading.Property(e => e.BigAsInt).HasConversion<int>();
                    reading.Property(e => e.OptionalAsDouble).HasBsonRepresentation(BsonType.Double);
                    reading.Property(e => e.OptionalBigAsInt).HasConversion<int?>();
                    reading.Property(e => e.AsShort).HasConversion<short>();
                    reading.Property(e => e.WeightAsDecimal).HasBsonRepresentation(BsonType.Decimal128);
                    reading.OwnsOne(e => e.Size, b => b.Property(s => s.WidthAsDouble).HasBsonRepresentation(BsonType.Double));
                    reading.OwnsMany(e => e.Parts, b => b.Property(p => p.CountAsDouble).HasBsonRepresentation(BsonType.Double));
                },
                optionsBuilderAction: b =>
                {
                    b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                    if (logs != null)
                        b.LogTo(logs.Add).EnableSensitiveDataLogging();
                    new MongoDbContextOptionsBuilder(b).UseQueryProvider(provider);
                });
    }
}
