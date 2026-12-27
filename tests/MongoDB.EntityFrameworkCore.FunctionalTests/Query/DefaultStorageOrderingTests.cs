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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

// The server orders the stored form. For every scalar type in its default storage, a sort, a relational comparison and a
// Min/Max either answer as LINQ to Objects does or are refused; they never return something else.
public class DefaultStorageOrderingTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Level
    {
        Low = -5,
        Middle = 9,
        High = 100
    }

    public class Row<T>
    {
        public ObjectId Id { get; set; }
        public int Key { get; set; }
        public T Value { get; set; } = default!;
    }

    [Fact]
    public void TimeSpan_orders_or_is_refused()
        => Check(Spans);

    [Fact]
    public void Nullable_TimeSpan_orders_or_is_refused()
        => Check(Spans.Select(s => (TimeSpan?)s).ToArray());

    [Fact]
    public void Int32_orders_or_is_refused()
        => Check([1, 2, 10, -1, -20]);

    [Fact]
    public void Int64_orders_or_is_refused()
        => Check([1L, 2L, 10L, -1L, long.MaxValue]);

    [Fact]
    public void UInt32_orders_or_is_refused()
        => Check([1u, 2u, 10u, (uint)int.MaxValue]);

    [Fact]
    public void UInt64_orders_or_is_refused()
        => Check([1UL, 2UL, 10UL, (ulong)long.MaxValue]);

    [Fact]
    public void Decimal_orders_or_is_refused()
        => Check([1m, 2.5m, 10m, -1m]);

    [Fact]
    public void Double_orders_or_is_refused()
        => Check([1d, 2.5d, 10d, -1d]);

    [Fact]
    public void Single_orders_or_is_refused()
        => Check([1f, 2.5f, 10f, -1f]);

    [Fact]
    public void Int16_orders_or_is_refused()
        => Check([(short)1, (short)10, (short)-2]);

    [Fact]
    public void Byte_orders_or_is_refused()
        => Check([(byte)1, (byte)10, (byte)200]);

    [Fact]
    public void SByte_orders_or_is_refused()
        => Check([(sbyte)1, (sbyte)10, (sbyte)-2]);

    [Fact]
    public void UInt16_orders_or_is_refused()
        => Check([(ushort)1, (ushort)10, ushort.MaxValue]);

    [Fact]
    public void Char_orders_or_is_refused()
        => Check(['a', 'B', '9', 'z']);

    [Fact]
    public void Boolean_orders_or_is_refused()
        => Check([true, false]);

    [Fact]
    public void Enum_orders_or_is_refused()
        => Check([Level.Low, Level.High, Level.Middle]);

    [Fact]
    public void String_orders_or_is_refused()
        => Check(["1", "10", "9", "b"]); // the server compares ordinally; these order alike in .NET

    [Fact]
    public void Guid_orders_or_is_refused()
        => Check(
        [
            new Guid("00000001-0000-0000-0000-000000000000"),
            new Guid("80000000-0000-0000-0000-000000000000"),
            new Guid("7fffffff-0000-0000-0000-000000000000"),
            new Guid("00000000-0000-0000-8000-000000000000")
        ]);

    [Fact]
    public void DateTime_orders_or_is_refused()
        => Check([new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(1960, 1, 1, 0, 0, 0, DateTimeKind.Utc)]);

    [Fact]
    public void DateOnly_orders_or_is_refused()
        => Check([new DateOnly(2024, 3, 1), new DateOnly(999, 12, 31), new DateOnly(1960, 1, 1)]);

    [Fact]
    public void TimeOnly_orders_or_is_refused()
        => Check([new TimeOnly(9, 0), new TimeOnly(10, 30, 15, 5), new TimeOnly(10, 30, 15), new TimeOnly(23, 0)]);

    public static TheoryData<string> SpanShapeNames => new(SpanShapes.Keys);

    // The other places a TimeSpan can be ordered or compared.
    private static readonly Dictionary<string, Func<IQueryable<Row<TimeSpan>>, string>> SpanShapes = new()
    {
        ["ThenBy"] = q => Keys(q.OrderBy(x => x.Id == ObjectId.Empty).ThenBy(x => x.Value)),
        ["LessThan"] = q => Keys(q.Where(x => x.Value < TimeSpan.FromHours(10)).OrderBy(x => x.Key)),
        ["ValueOnTheLeft"] = q => Keys(q.Where(x => TimeSpan.FromHours(10) >= x.Value).OrderBy(x => x.Key)),
        ["CompareTo"] = q => Keys(q.Where(x => x.Value.CompareTo(TimeSpan.FromHours(10)) > 0).OrderBy(x => x.Key)),
        ["CountPredicate"] = q => q.Count(x => x.Value > TimeSpan.FromHours(10)).ToString(),
        ["ConditionInProjection"] = q => string.Join(" ", q.OrderBy(x => x.Key).Select(x => x.Value > TimeSpan.FromHours(10)).ToList()),
        ["ConditionalSortKey"] = q => Keys(q.OrderBy(x => x.Key > 2 ? x.Value : TimeSpan.Zero).ThenBy(x => x.Key)),
        ["SelectThenOrderBy"] = q => string.Join(" ", q.Select(x => x.Value).OrderBy(v => v).ToList()),
        ["MemberThenOrderBy"] = q => string.Join(" ", q.Select(x => new { x.Value }).OrderBy(a => a.Value).ToList().Select(a => a.Value)),
        ["DistinctThenOrderBy"] = q => string.Join(" ", q.Select(x => x.Value).Distinct().OrderBy(v => v).ToList()),
        ["GroupKeyOrderBy"] = q => string.Join(" ", q.GroupBy(x => x.Value).OrderBy(g => g.Key).Select(g => g.Key).ToList()),
        ["GroupMax"] = q => string.Join(" ", q.GroupBy(x => x.Key > 2).OrderBy(g => g.Key).Select(g => g.Max(x => x.Value)).ToList()),
        ["ProjectionMax"] = q => q.Select(x => x.Value).Max().ToString(),
        ["UnionThenOrderBy"] = q => string.Join(" ", q.Select(x => x.Value).Union(q.Select(x => x.Value)).OrderBy(v => v).ToList()),
        ["DistinctThenMax"] = q => q.Select(x => x.Value).Distinct().Max().ToString(),
        ["UnionThenMin"] = q => q.Select(x => x.Value).Union(q.Select(x => x.Value)).Min().ToString(),
        ["GroupKeyThenMax"] = q => q.GroupBy(x => x.Value).Select(g => g.Key).Max().ToString(),
        ["GroupMin"] = q => string.Join(" ", q.GroupBy(x => x.Key > 2).OrderBy(g => g.Key).Select(g => g.Min(x => x.Value)).ToList()),
        ["GroupFilteredMax"] = q => string.Join(" ",
            q.GroupBy(x => x.Key > 2).OrderBy(g => g.Key).Select(g => g.Where(x => x.Key > 0).Max(x => x.Value)).ToList()),
        ["GroupDistinctMax"] = q => string.Join(" ",
            q.GroupBy(x => x.Key > 2).OrderBy(g => g.Key).Select(g => g.Select(x => x.Value).Distinct().Max()).ToList()),
        ["GroupOrderedFirst"] = q => string.Join(" ",
            q.GroupBy(x => x.Key > 2).OrderBy(g => g.Key).Select(g => g.OrderBy(x => x.Value).First()).ToList().Select(x => x.Key)),
        ["GroupAggregateThenOrderBy"] = q => string.Join(" ",
            q.GroupBy(x => x.Key).Select(g => new { g.Key, V = g.Max(x => x.Value) }).OrderBy(a => a.V).ToList().Select(a => a.Key))
    };

    [Theory, MemberData(nameof(SpanShapeNames))]
    public void TimeSpan_shape_answers_or_is_refused(string name)
    {
        var rows = Spans.Select((v, i) => new Row<TimeSpan> { Key = i, Value = v }).ToArray();
        var collection = database.NewCollection<Row<TimeSpan>>("Shape" + name);
        collection.Seed(rows);
        using var db = CreateContext(collection);

        var expected = SpanShapes[name](rows.AsQueryable());
        try
        {
            Assert.Equal(expected, SpanShapes[name](db.Entities.AsNoTracking()));
        }
        catch (NativeTranslationNotSupportedException)
        {
        }
    }

    public class Item
    {
        public TimeSpan Span { get; set; }
    }

    public class Holder
    {
        public ObjectId Id { get; set; }
        public int Key { get; set; }
        public List<Item> Items { get; set; } = [];
        public List<TimeSpan> Values { get; set; } = [];
    }

    public static TheoryData<string> CollectionShapeNames => new(CollectionShapes.Keys);

    // A TimeSpan inside a document's own collections.
    private static readonly Dictionary<string, Func<IQueryable<Holder>, string>> CollectionShapes = new()
    {
        ["OwnedAny"] = q => Keys(q.Where(x => x.Items.Any(i => i.Span > TimeSpan.FromHours(10)))),
        ["OwnedCount"] = q => Keys(q.Where(x => x.Items.Count(i => i.Span > TimeSpan.FromHours(10)) == 2)),
        ["OwnedMax"] = q => string.Join(" ", q.OrderBy(x => x.Key).Select(x => x.Items.Max(i => i.Span)).ToList()),
        ["OwnedOrderBy"] = q => string.Join(" ",
            q.OrderBy(x => x.Key).Select(x => x.Items.OrderBy(i => i.Span).Select(i => i.Span).First()).ToList()),
        ["OrderByOwnedMax"] = q => Keys(q.OrderBy(x => x.Items.Max(i => i.Span))),
        ["ValuesAny"] = q => Keys(q.Where(x => x.Values.Any(v => v > TimeSpan.FromHours(10)))),
        ["ValuesMax"] = q => string.Join(" ", q.OrderBy(x => x.Key).Select(x => x.Values.Max()).ToList()),
        ["ValuesOrdered"] = q => string.Join(" ",
            q.OrderBy(x => x.Key).Select(x => x.Values.OrderBy(v => v).First()).ToList()),
        ["OrderByFirstValue"] = q => Keys(q.OrderBy(x => x.Values[0]).ThenBy(x => x.Key))
    };

    [Theory, MemberData(nameof(CollectionShapeNames))]
    public void TimeSpan_in_a_collection_answers_or_is_refused(string name)
    {
        var rows = new[]
        {
            CreateHolder(0, TimeSpan.FromDays(2), TimeSpan.FromDays(11)),
            CreateHolder(1, TimeSpan.FromHours(10), TimeSpan.FromDays(1) + TimeSpan.FromHours(2)),
            CreateHolder(2, TimeSpan.FromHours(-1), TimeSpan.FromHours(-2))
        };
        var collection = database.NewCollection<Holder>("Holder" + name);
        collection.Seed(rows);
        using var db = SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });

        var expected = CollectionShapes[name](rows.AsQueryable());
        try
        {
            Assert.Equal(expected, CollectionShapes[name](db.Entities.AsNoTracking()));
        }
        catch (NativeTranslationNotSupportedException)
        {
        }
        catch (InvalidOperationException e) when (e.Message.Contains("could not be translated"))
        {
        }

        static Holder CreateHolder(int key, params TimeSpan[] spans)
            => new() { Key = key, Items = spans.Select(v => new Item { Span = v }).ToList(), Values = spans.ToList() };
    }

    private static string Keys(IQueryable<Holder> query)
        => string.Join(" ", query.ToList().Select(x => x.Key));

    // The default provider falls back to driver LINQ for what the native translator declines, and must refuse the same.
    [Theory, MemberData(nameof(SpanShapeNames))]
    public void TimeSpan_shape_answers_or_is_refused_with_the_fallback(string name)
    {
        var rows = Spans.Select((v, i) => new Row<TimeSpan> { Key = i, Value = v }).ToArray();
        var collection = database.NewCollection<Row<TimeSpan>>("Fallback" + name);
        collection.Seed(rows);
        using var db = CreateContext(collection, MongoQueryProvider.Native);

        var expected = SpanShapes[name](rows.AsQueryable());
        string actual;
        try
        {
            actual = SpanShapes[name](db.Entities.AsNoTracking());
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return;
        }

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void The_refusal_names_the_property_and_the_numeric_storage(MongoQueryProvider provider)
    {
        var collection = database.NewCollection<Row<TimeSpan>>("Message" + provider);
        using var db = CreateContext(collection, provider);

        var exception = Assert.ThrowsAny<Exception>(() => db.Entities.OrderBy(x => x.Value).ToList());

        Assert.Contains(".Value'", exception.Message);
        Assert.Contains("HasConversion<long>()", exception.Message);
    }

    // Stored as ticks, the server still cannot compute from a TimeSpan, so only client evaluation is offered.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly, "Sum")]
    [InlineData(MongoQueryProvider.Native, "Sum")]
    [InlineData(MongoQueryProvider.NativeOnly, "Member")]
    [InlineData(MongoQueryProvider.Native, "Member")]
    public void The_refusal_of_a_computation_offers_only_client_evaluation(MongoQueryProvider provider, string name)
    {
        var collection = database.NewCollection<Row<TimeSpan>>("Computed" + name + provider);
        using var db = CreateContext(collection, provider);

        var exception = Assert.ThrowsAny<Exception>(() => name == "Sum"
            ? db.Entities.Sum(x => x.Value.Ticks).ToString()
            : db.Entities.Where(x => x.Value.Hours > 1).ToList().Count.ToString());

        Assert.Contains("a TimeSpan is stored as text", exception.Message);
        Assert.Contains("AsEnumerable()", exception.Message);
        Assert.DoesNotContain("HasConversion", exception.Message);
        Assert.Equal(name == "Sum", !exception.Message.Contains("does not order"));
    }

    // The way out the message gives: stored as ticks, everything orders.
    [Theory]
    [InlineData("OrderBy")]
    [InlineData("LessThan")]
    [InlineData("SelectThenOrderBy")]
    [InlineData("ConditionInProjection")]
    public void TimeSpan_stored_as_ticks_orders_natively(string name)
    {
        var rows = Spans.Select((v, i) => new Row<TimeSpan> { Key = i, Value = v }).ToArray();
        var collection = database.NewCollection<Row<TimeSpan>>("Ticks" + name);
        Action<ModelBuilder> model = mb => mb.Entity<Row<TimeSpan>>().Property(x => x.Value).HasConversion<long>();
        collection.Seed(model, rows);
        using var db = SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: model,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });

        Func<IQueryable<Row<TimeSpan>>, string> shape = name switch
        {
            "OrderBy" => q => Keys(q.OrderBy(x => x.Value).ThenBy(x => x.Key)),
            _ => SpanShapes[name]
        };

        Assert.Equal(shape(rows.AsQueryable()), shape(db.Entities.AsNoTracking()));
    }

    private static TimeSpan[] Spans =>
    [
        new(1, 2, 3, 4), TimeSpan.FromHours(-1), new(1, 30, 30), TimeSpan.FromHours(10), TimeSpan.FromDays(2),
        TimeSpan.FromHours(-2), TimeSpan.FromDays(11)
    ];

    // Every ordering question the server can answer over one property, as "name => answer".
    private void Check<T>(T[] values, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(values))] string? label = null)
    {
        var rows = values.Select((v, i) => new Row<T> { Key = i, Value = v }).ToArray();
        var collection = database.NewCollection<Row<T>>(Guid.NewGuid().ToString("N"));
        collection.Seed(rows);

        var pivot = values[1];
        var shapes = new Dictionary<string, Func<IQueryable<Row<T>>, string>>
        {
            ["OrderBy"] = q => Keys(q.OrderBy(x => x.Value).ThenBy(x => x.Key)),
            ["OrderByDescending"] = q => Keys(q.OrderByDescending(x => x.Value).ThenBy(x => x.Key)),
            ["GreaterThan"] = q => Keys(q.Where(GreaterThan(pivot)).OrderBy(x => x.Key)),
            ["Max"] = q => q.Max(x => x.Value)?.ToString() ?? "null",
            ["Min"] = q => q.Min(x => x.Value)?.ToString() ?? "null"
        };

        using var db = CreateContext(collection);

        var wrong = new List<string>();
        foreach (var (name, shape) in shapes)
        {
            string expected;
            try
            {
                expected = shape(rows.AsQueryable());
            }
            catch (Exception)
            {
                continue; // LINQ to Objects can't ask this of the type.
            }

            try
            {
                var actual = shape(db.Entities.AsNoTracking());
                if (actual != expected)
                {
                    wrong.Add($"{name}: expected {expected}, got {actual}");
                }
            }
            catch (NativeTranslationNotSupportedException)
            {
            }
            catch (Exception e)
            {
                wrong.Add($"{name}: {e.GetType().Name} {e.Message.Split('\n')[0]}");
            }
        }

        Assert.True(wrong.Count == 0, $"{label} ({typeof(T)}):\n" + string.Join("\n", wrong));
    }

    private static SingleEntityDbContext<Row<T>> CreateContext<T>(
        TestCollection<Row<T>> collection,
        MongoQueryProvider provider = MongoQueryProvider.NativeOnly)
        => SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(provider);
            });

    private static string Keys<T>(IQueryable<Row<T>> query)
        => string.Join(" ", query.ToList().Select(x => x.Key));

    private static Expression<Func<Row<T>, bool>> GreaterThan<T>(T pivot)
    {
        var row = Expression.Parameter(typeof(Row<T>), "x");
        return Expression.Lambda<Func<Row<T>, bool>>(
            Expression.GreaterThan(Expression.Property(row, nameof(Row<T>.Value)), Expression.Constant(pivot, typeof(T))), row);
    }
}
