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
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// EF-337: a property stored in a form whose server ordering differs from its CLR ordering (a string
/// <c>BsonRepresentation</c>, or any value converter) must never be sorted, relationally compared or aggregated on
/// its stored form. Every such query returns the LINQ-to-objects answer or throws; equality keeps working; and
/// representations the server orders exactly like the CLR value (numeric-to-numeric, string/ObjectId) stay
/// supported.
/// </summary>
/// <remarks>
/// Seeded 9 / 10 / 100: stored as strings, "9" &gt; "100" &gt; "10", <c>$sum</c> ignores strings (0), and
/// <c>{$gt: "50"}</c> matches only "9". Each case is compared with an oracle computed
/// in memory over the materialized entities (which apply the representation/converter).
/// </remarks>
public abstract class RepresentedPropertyPushdownTestsBase(TemporaryDatabaseFixture database)
{
    public class Item
    {
        public ObjectId Id { get; set; }
        public int Seq { get; set; }
        public int Group { get; set; }
        public int Price { get; set; }

        // Same value and storage as Price; for ?? shapes.
        public int? NPrice { get; set; }
    }

    public enum Storage
    {
        /// <summary><c>HasBsonRepresentation(BsonType.String)</c>: stored "9", "10", "100".</summary>
        StringRepresentation,

        /// <summary><c>HasConversion&lt;string&gt;()</c>: stored "9", "10", "100".</summary>
        StringConverter,

        /// <summary><c>HasConversion(v =&gt; v * 2, v =&gt; v / 2)</c>: order-preserving, but not provably so.</summary>
        ScalingConverter,

        /// <summary><c>HasConversion(v =&gt; -v, v =&gt; -v)</c>: reverses the order.</summary>
        NegatingConverter,

        /// <summary><c>HasBsonRepresentation(BsonType.Int64)</c>: exact, numerically ordered. Allow-listed.</summary>
        Int64Representation,

        /// <summary><c>HasBsonRepresentation(BsonType.Double)</c>: exact for int. Allow-listed.</summary>
        DoubleRepresentation,

        /// <summary><c>HasBsonRepresentation(BsonType.Decimal128)</c>: exact for int. Allow-listed.</summary>
        Decimal128Representation,

        /// <summary><c>HasConversion&lt;long&gt;()</c>: EF's built-in CastingConverter, exact. Allow-listed.</summary>
        CastingConverterToLong,

        /// <summary><c>HasConversion&lt;double&gt;()</c>: EF's built-in CastingConverter, exact for int. Allow-listed.</summary>
        CastingConverterToDouble
    }

    private static readonly int[] Prices = [9, 10, 100];

    private static BsonValue Stored(Storage storage, int price)
        => storage switch
        {
            Storage.StringRepresentation or Storage.StringConverter => price.ToString(CultureInfo.InvariantCulture),
            Storage.ScalingConverter => price * 2,
            Storage.NegatingConverter => -price,
            Storage.Int64Representation or Storage.CastingConverterToLong => (long)price,
            Storage.DoubleRepresentation or Storage.CastingConverterToDouble => (double)price,
            Storage.Decimal128Representation => new Decimal128(price),
            _ => throw new ArgumentOutOfRangeException(nameof(storage))
        };

    private static void Configure(ModelBuilder mb, Storage storage)
    {
        var price = mb.Entity<Item>().Property(e => e.Price);
        var nPrice = mb.Entity<Item>().Property(e => e.NPrice);
        switch (storage)
        {
            case Storage.StringRepresentation:
                price.HasBsonRepresentation(BsonType.String);
                nPrice.HasBsonRepresentation(BsonType.String);
                break;
            case Storage.StringConverter:
                price.HasConversion<string>();
                nPrice.HasConversion<string>();
                break;
            case Storage.ScalingConverter:
                price.HasConversion(v => v * 2, v => v / 2);
                nPrice.HasConversion(new ValueConverter<int, int>(v => v * 2, v => v / 2));
                break;
            case Storage.NegatingConverter:
                price.HasConversion(v => -v, v => -v);
                nPrice.HasConversion(new ValueConverter<int, int>(v => -v, v => -v));
                break;
            case Storage.Int64Representation:
                price.HasBsonRepresentation(BsonType.Int64);
                nPrice.HasBsonRepresentation(BsonType.Int64);
                break;
            case Storage.DoubleRepresentation:
                price.HasBsonRepresentation(BsonType.Double);
                nPrice.HasBsonRepresentation(BsonType.Double);
                break;
            case Storage.Decimal128Representation:
                price.HasBsonRepresentation(BsonType.Decimal128);
                nPrice.HasBsonRepresentation(BsonType.Decimal128);
                break;
            case Storage.CastingConverterToLong:
                price.HasConversion<long>();
                nPrice.HasConversion<long?>();
                break;
            case Storage.CastingConverterToDouble:
                price.HasConversion<double>();
                nPrice.HasConversion<double?>();
                break;
        }
    }

    private static bool IsAllowListed(Storage storage)
        => storage is Storage.Int64Representation or Storage.DoubleRepresentation or Storage.Decimal128Representation
            or Storage.CastingConverterToLong or Storage.CastingConverterToDouble;

    private static readonly Dictionary<string, Func<IQueryable<Item>, object>> OrderSensitiveQueries = new()
    {
        ["Sum"] = q => q.Sum(e => e.Price),
        ["Sum_selectorless"] = q => q.Select(e => e.Price).Sum(),
        ["Min"] = q => q.Min(e => e.Price),
        ["Max"] = q => q.Max(e => e.Price),
        ["Max_selectorless"] = q => q.Select(e => e.Price).Max(),
        ["Average"] = q => q.Average(e => e.Price),
        ["Where_greater_than"] = q => q.Where(e => e.Price > 50).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Where_constant_on_left"] = q => q.Where(e => 50 >= e.Price).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Where_less_than_parameter"] = q =>
        {
            var limit = 50;
            return q.Where(e => e.Price < limit).OrderBy(e => e.Seq).Select(e => e.Seq).ToList();
        },
        ["OrderBy"] = q => q.OrderBy(e => e.Price).Select(e => e.Seq).ToList(),
        ["OrderByDescending"] = q => q.OrderByDescending(e => e.Price).Select(e => e.Seq).ToList(),
        ["ThenBy"] = q => q.OrderBy(e => e.Group).ThenBy(e => e.Price).Select(e => e.Seq).ToList(),
        ["OrderBy_First"] = q => q.OrderBy(e => e.Price).Select(e => e.Seq).First(),
        ["GroupBy_Sum"] = q => q.GroupBy(e => e.Group).Select(g => g.Sum(e => e.Price)).ToList(),
        ["GroupBy_Max"] = q => q.GroupBy(e => e.Group).Select(g => g.Max(e => e.Price)).ToList(),
        ["GroupBy_distinct_Max"] = q => q.GroupBy(e => e.Group).Select(g => g.Select(e => e.Price).Distinct().Max()).ToList(),

        // Operators composed after a projection: the key/operand is a projected member or the bare projected value.
        ["Select_anonymous_then_OrderBy"] = q => q.Select(e => new { e.Seq, e.Price }).OrderBy(a => a.Price).Select(a => a.Seq).ToList(),
        ["Select_anonymous_then_Where"] = q => q.Select(e => new { e.Seq, e.Price }).Where(a => a.Price > 50).Select(a => a.Seq).ToList(),
        ["Select_scalar_then_OrderBy"] = q => q.Select(e => e.Price).OrderBy(p => p).ToList(),
        ["Select_scalar_then_Where"] = q => q.Select(e => e.Price).Where(p => p > 50).ToList(),
        ["Distinct_then_OrderBy"] = q => q.Select(e => e.Price).Distinct().OrderBy(p => p).ToList(),
        ["Select_scalar_then_Max"] = q => q.Select(e => new { e.Price }).Max(a => a.Price),

        // Computed keys/operands: the property is reached through ??, ?:, negation, a projected
        // computed member, g.Key, or a set operation.
        ["OrderBy_coalesce"] = q => q.OrderBy(e => e.NPrice ?? 0).Select(e => e.Seq).ToList(),
        ["Where_coalesce_gt"] = q => q.Where(e => (e.NPrice ?? 0) > 50).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Max_coalesce"] = q => q.Max(e => e.NPrice ?? 0),
        ["OrderBy_conditional"] = q => q.OrderBy(e => e.Seq > 0 ? e.Price : 0).Select(e => e.Seq).ToList(),
        ["Where_conditional_gt"] = q => q.Where(e => (e.Seq > 0 ? e.Price : 0) > 50).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["OrderBy_negated"] = q => q.OrderBy(e => -e.Price).Select(e => e.Seq).ToList(),
        ["Select_anon_computed_OrderBy"] = q => q.Select(e => new { e.Seq, P = e.Seq > 0 ? e.Price : 0 }).OrderBy(a => a.P).Select(a => a.Seq).ToList(),
        ["GroupBy_key_Max"] = q => q.GroupBy(e => e.Price).Select(g => g.Key).Max(),
        ["GroupBy_key_OrderBy"] = q => q.GroupBy(e => e.Price).Select(g => g.Key).OrderBy(k => k).ToList(),
        ["Concat_then_Max"] = q => q.Select(e => e.Price).Concat(q.Select(e => e.Price)).Max(),
        ["Distinct_then_Where"] = q => q.Select(e => e.Price).Distinct().Where(p => p > 50).ToList(),
        ["Concat_second_source_Max"] = q => q.Select(e => e.Seq).Concat(q.Select(e => e.Price)).Max(),
        // An array element (EF rewrites a[0] to ElementAt): the walk resolves the array's elements.
        ["Array_element_Max"] = q => q.Select(e => new[] { e.Price }).Select(a => a[0]).Max(),
        // A GroupBy result selector: `k` resolves to the key selector.
        ["GroupBy_result_selector_Max"] = q => q.GroupBy(e => e.Price, (k, g) => k).Max(),
        ["GroupBy_result_selector_group_Max"] = q => q.GroupBy(e => e.Seq, (k, g) => g.Max(e => e.Price)).Max(),

        // Method calls, arithmetic and nullable accessors over the property.
        ["Where_Math_Abs_gt"] = q => q.Where(e => Math.Abs(e.Price) > 50).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Where_divided_gt"] = q => q.Where(e => e.Price / 2.0 > 25).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["OrderBy_ToString"] = q => q.OrderBy(e => e.Price.ToString()).ThenBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["OrderBy_nullable_Value"] = q => q.OrderBy(e => e.NPrice!.Value).Select(e => e.Seq).ToList(),
        ["Max_GetValueOrDefault"] = q => q.Max(e => e.NPrice.GetValueOrDefault()),

        // A stored number is converted before the server computes with it: 9 / 2 is 4, and 9.0 / 2 is 4.5.
        ["Where_integer_division"] = q => q.Where(e => e.Price / 2 == 4).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Where_remainder"] = q => q.Where(e => e.Price % 2 == 1).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Where_added_gt"] = q => q.Where(e => e.Price + 1 > 10).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Where_compared_with_plain_int"] = q => q.Where(e => e.Price > e.Seq * 5).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Where_greater_than_plain_property"] = q => q.Where(e => e.Price > e.Seq).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Where_cast_to_long_gt"] = q => q.Where(e => (long)e.Price + 1L > 10L).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Sum_computed"] = q => q.Sum(e => e.Price * 2),
        ["Sum_nullable"] = q => q.Sum(e => e.NPrice)!,
        ["Average_nullable"] = q => q.Average(e => e.NPrice)!,
        ["Average_selectorless"] = q => q.Select(e => e.Price).Average(),
        ["Min_selectorless"] = q => q.Select(e => e.Price).Min(),
        ["Distinct_then_Sum"] = q => q.Select(e => e.Price).Distinct().Sum(),
        ["GroupBy_Average"] = q => q.GroupBy(e => e.Group).Select(g => g.Average(e => e.Price)).ToList(),
        ["GroupBy_Sum_division"] = q => q.GroupBy(e => e.Group).Select(g => g.Sum(e => e.Price) / 2).ToList(),
        ["GroupBy_Min_plus"] = q => q.GroupBy(e => e.Group).Select(g => g.Min(e => e.Price) + 1).ToList(),
        ["GroupBy_filtered_Max"] = q => q.GroupBy(e => e.Group).Select(g => g.Where(e => e.Seq < 3).Max(e => e.Price)).ToList(),
        ["GroupBy_filtered_Sum"] = q => q.GroupBy(e => e.Group).Select(g => g.Where(e => e.Seq < 3).Sum(e => e.Price)).ToList(),
        ["GroupBy_element_selector_Max"] = q => q.GroupBy(e => e.Group, e => e.Price).Select(g => g.Max()).ToList(),
        ["GroupBy_element_selector_Sum"] = q => q.GroupBy(e => e.Group, e => e.Price).Select(g => g.Sum()).ToList(),
        ["GroupBy_having_Sum"] = q => q.GroupBy(e => e.Group).Where(g => g.Sum(e => e.Price) > 100).Select(g => g.Key).ToList(),
        ["GroupBy_having_Max"] = q => q.GroupBy(e => e.Group).Where(g => g.Max(e => e.Price) > 50).Select(g => g.Key).ToList(),
        // The least is 9, so a value that wasn't converted gives 4.5.
        ["GroupBy_Min_divided"] = q => q.GroupBy(e => e.Group).Select(g => new { g.Key, V = g.Min(e => e.Price) / 2 }).ToList(),
        ["GroupBy_Min_divided_bare"] = q => q.GroupBy(e => e.Group).Select(g => g.Min(e => e.Price) / 2).ToList(),
        ["GroupBy_having_Min_divided"] = q => q.GroupBy(e => e.Group).Where(g => g.Min(e => e.Price) / 2 == 4).Select(g => g.Key).ToList(),
        ["GroupBy_Min_then_Where_divided"] = q => q.GroupBy(e => e.Group).Select(g => new { g.Key, V = g.Min(e => e.Price) })
            .Where(a => a.V / 2 == 4).Select(a => a.Key).ToList(),
        ["GroupBy_key_divided"] = q => q.GroupBy(e => e.Price / 2).Select(g => new { g.Key, N = g.Count() }).OrderBy(a => a.Key).ToList(),
        ["GroupBy_key_of_the_group_divided"] = q => q.GroupBy(e => e.Price).Select(g => new { V = g.Key / 2 }).OrderBy(a => a.V).ToList(),
        ["Distinct_then_Where_divided"] = q => q.Select(e => e.Price).Distinct().Where(p => p / 2 == 4).ToList(),
        ["Select_anonymous_then_Where_divided"] = q => q.Select(e => new { e.Seq, e.Price }).Where(a => a.Price / 2 == 4).Select(a => a.Seq).ToList(),
        ["GroupBy_Max_then_Sum"] = q => q.GroupBy(e => e.Seq).Select(g => g.Max(e => e.Price)).Sum()
    };

    // Not about order: equality of the stored form is exact, so these must keep working for every storage.
    private static readonly Dictionary<string, Func<IQueryable<Item>, object>> EqualityQueries = new()
    {
        ["Where_equal"] = q => q.Where(e => e.Price == 10).Select(e => e.Seq).ToList(),
        ["Where_not_equal"] = q => q.Where(e => e.Price != 10).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Where_contains"] = q =>
        {
            var wanted = new[] { 10, 100 };
            return q.Where(e => wanted.Contains(e.Price)).OrderBy(e => e.Seq).Select(e => e.Seq).ToList();
        },
        ["Count_equal"] = q => q.Count(e => e.Price == 100),
        ["Where_equal_to_other_represented"] = q => q.Where(e => e.Price == e.NPrice).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),

        // Computed or collected from values that are read back through the property, or converted by the server.
        ["Select_integer_division"] = q => q.OrderBy(e => e.Seq).Select(e => new { V = e.Price / 2 }).ToList().Select(a => a.V).ToList(),
        ["GroupBy_list"] = q => q.GroupBy(e => e.Group).Select(g => g.Select(e => e.Price).ToList()).ToList().SelectMany(l => l).OrderBy(p => p).ToList(),

        // Keys/operands that resolve to a default-serialized member of a projection or grouping key that ALSO reads
        // Price: the walk must resolve them precisely rather than refuse because the query mentions Price.
        ["GroupBy_composite_key_safe_member_Max"] = q => q.GroupBy(e => new { e.Seq, e.Price }).Select(g => g.Key.Seq).Max()
    };

    public static IEnumerable<object[]> RefusedCases()
        => from query in OrderSensitiveQueries.Keys
           from storage in new[] { Storage.ScalingConverter, Storage.NegatingConverter }
           select new object[] { query, storage };

    public static IEnumerable<object[]> AllowListedCases()
        => from query in OrderSensitiveQueries.Keys
           from storage in Enum.GetValues<Storage>().Where(IsAllowListed)
           select new object[] { query, storage };

    // An int stored as a string is converted on the server (StoredValueConversion, EF-337), so an order-sensitive query answers
    // correctly or is refused.
    public static IEnumerable<object[]> StringStoredCases()
        => from query in OrderSensitiveQueries.Keys
           from storage in new[] { Storage.StringRepresentation, Storage.StringConverter }
           select new object[] { query, storage };

    public static IEnumerable<object[]> EqualityCases()
        => from query in EqualityQueries.Keys
           from storage in Enum.GetValues<Storage>()
           select new object[] { query, storage };

    protected static IEnumerable<object[]> ExactOrConvertedCasesFor(Storage storage)
        => AllowListedCases().Concat(StringStoredCases()).Where(c => (Storage)c[1] == storage);

    protected static IEnumerable<object[]> RichCasesFor(FlagStorage flag)
        => RichCases().Where(c => (FlagStorage)c[2] == flag);

    /// <summary>
    /// The guard: correct or loud, never a stored-form answer. Pinned to the decline (the answer can't reveal a
    /// guard that happens to get a right answer by accident, e.g. the order-preserving scaling converter).
    /// </summary>
    protected void Order_sensitive_query_over_non_order_preserving_storage_is_refusedCore(string query, Storage storage)
    {
        var (oracle, run) = Arrange(query, OrderSensitiveQueries[query], storage);

        var ex = Record.Exception(run);
        if (ex is null)
        {
            Assert.Equal(oracle, Normalize(run()));
        }

        // Some are refused by EF Core, which has no type for that.
        if (ex is not InvalidOperationException { Message: var message } || !message.Contains("could not be translated"))
        {
            Assert.IsType<NativeTranslationNotSupportedException>(ex);
        }
    }

    protected void Order_sensitive_query_over_exact_or_converted_storage_is_correctCore(string query, Storage storage)
    {
        var (oracle, run) = Arrange(query, OrderSensitiveQueries[query], storage);

        // Answers, and answers right, or is refused. A string or another type of number is converted.
        var ex = Record.Exception(run);
        if (IsRefusedOverExactOrConvertedStorage(query))
        {
            Assert.IsType<NativeTranslationNotSupportedException>(ex);
            return;
        }

        Assert.Null(ex);
        Assert.Equal(oracle, Normalize(run()));
    }

    private static bool IsRefusedOverExactOrConvertedStorage(string query)
        => NotNative.Contains(query);

    // A set operation needs both sides stored alike, and GetValueOrDefault has no native translation.
    private static readonly HashSet<string> NotNative =
        ["Concat_second_source_Max", "Max_GetValueOrDefault"];

    protected void Equality_over_any_storage_keeps_workingCore(string query, Storage storage)
    {
        var (oracle, run) = Arrange(query, EqualityQueries[query], storage);

        Assert.Equal(oracle, Normalize(run()));
    }

    private (string Oracle, Func<object> Run) Arrange(
        string query, Func<IQueryable<Item>, object> shape, Storage storage)
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(RepresentedPropertyPushdownTests), query, storage)
                   + Guid.NewGuid().ToString("N")[..8];

        // Seeded as BsonDocument: the driver's POCO serializer ignores EF's representation/converter.
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
            Prices.Select((price, i) => new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() },
                { "Seq", i + 1 },
                { "Group", 1 },
                { "Price", Stored(storage, price) },
                { "NPrice", Stored(storage, price) }
            }));

        var collection = database.OpenCollection<Item>(name);

        // Oracle: materialize through the model (applying the representation/converter), then LINQ-to-objects.
        using (var materializing = CreateContext(collection, storage))
        {
            var entities = materializing.Entities.AsNoTracking().ToList();
            Assert.Equal(Prices, entities.OrderBy(e => e.Seq).Select(e => e.Price));
            var oracle = Normalize(shape(entities.AsQueryable()));

            return (oracle, () =>
            {
                using var db = CreateContext(collection, storage);
                return Normalize(shape(db.Entities.AsNoTracking()));
            });
        }
    }

    private static SingleEntityDbContext<Item> CreateContext(TestCollection<Item> collection, Storage storage)
        => SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb => Configure(mb, storage),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });

    //
    // A string stored as an ObjectId (the canonical [BsonRepresentation(BsonType.ObjectId)] string Id) and an ObjectId
    // stored as its hex string are allow-listed: EF writes lowercase fixed-width hex, which sorts (ordinally and under
    // the default culture comparer) exactly as the 12 big-endian ObjectId bytes do. An enum is compared by its
    // underlying value in C#: allowed when stored as a number, refused when stored as its name.

    public enum Level
    {
        Low = 1,
        Mid = 2,
        High = 10
    }

    public class Tagged
    {
        public ObjectId Id { get; set; }
        public int Seq { get; set; }
        public string Ref { get; set; } = "";
        public ObjectId Oid { get; set; }
        public Level Level { get; set; }
    }

    // Hex strings where digit/letter positions and leading bytes vary, plus random ids.
    private static readonly string[] Hexes =
    [
        "000000000000000000000009", "00000000000000000000000a", "000000000000000000000010",
        "0000000000000000000000f0", "a00000000000000000000000", "100000000000000000000000",
        "9fffffffffffffffffffffff", "ffffffffffffffffffffffff", "0a0000000000000000000000",
        .. Enumerable.Range(0, 16).Select(_ => ObjectId.GenerateNewId().ToString())
    ];

    private static readonly Level[] Levels = [Level.High, Level.Low, Level.Mid];

    private const string MidHex = "0a0000000000000000000000";

    private static readonly Dictionary<string, Func<IQueryable<Tagged>, object>> TaggedOrderQueries = new()
    {
        ["OrderBy_string_as_ObjectId"] = q => q.OrderBy(e => e.Ref).Select(e => e.Seq).ToList(),
        ["OrderByDescending_string_as_ObjectId"] = q => q.OrderByDescending(e => e.Ref).Select(e => e.Seq).ToList(),
        ["CompareTo_string_as_ObjectId"] = q => q.Where(e => e.Ref.CompareTo(MidHex) > 0).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["string_Compare_string_as_ObjectId"] = q => q.Where(e => string.Compare(e.Ref, MidHex) <= 0).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Max_string_as_ObjectId"] = q => q.Max(e => e.Ref)!,
        ["OrderBy_ObjectId_as_string"] = q => q.OrderBy(e => e.Oid).Select(e => e.Seq).ToList(),
        ["Greater_ObjectId_as_string"] = q =>
        {
            var mid = ObjectId.Parse(MidHex);
            return q.Where(e => e.Oid > mid).OrderBy(e => e.Seq).Select(e => e.Seq).ToList();
        },
        ["OrderBy_enum"] = q => q.OrderBy(e => e.Level).ThenBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Greater_enum"] = q => q.Where(e => e.Level > Level.Low).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Max_enum"] = q => q.Max(e => e.Level)
    };

    public enum EnumStorage
    {
        /// <summary><c>HasBsonRepresentation(BsonType.Int64)</c>: allow-listed.</summary>
        EnumAsInt64,

        /// <summary><c>HasBsonRepresentation(BsonType.String)</c>: stored "High"/"Low"/"Mid"; refused.</summary>
        EnumAsString,

        /// <summary><c>HasConversion&lt;long&gt;()</c>: EF's built-in EnumToNumberConverter; allow-listed.</summary>
        EnumAsNumberConverter
    }

    public static IEnumerable<object[]> TaggedCases()
        => from query in TaggedOrderQueries.Keys
           from storage in Enum.GetValues<EnumStorage>()
           select new object[] { query, storage };

    // Enum stored as a string is refused; string.Compare/CompareTo are not translated (IsFoldSafe).
    private static bool IsDeclinedTaggedCase(string query, EnumStorage storage)
        => query.Contains("Compare", StringComparison.Ordinal)
           || (storage == EnumStorage.EnumAsString && query.Contains("enum", StringComparison.Ordinal));

    protected void Order_sensitive_query_over_ObjectId_or_enum_representationCore(string query, EnumStorage storage)
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(Order_sensitive_query_over_ObjectId_or_enum_representationCore), query, storage)
                   + Guid.NewGuid().ToString("N")[..8];

        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
            Hexes.Select((hex, i) => new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() },
                { "Seq", i + 1 },
                { "Ref", ObjectId.Parse(hex) },
                { "Oid", hex },
                {
                    "Level", storage == EnumStorage.EnumAsString
                        ? (BsonValue)Levels[i % Levels.Length].ToString()
                        : (long)Levels[i % Levels.Length]
                }
            }));

        var collection = database.OpenCollection<Tagged>(name);
        var shape = TaggedOrderQueries[query];

        string oracle;
        using (var materializing = CreateTaggedContext(collection, storage))
        {
            var entities = materializing.Entities.AsNoTracking().ToList();
            Assert.Equal(Hexes, entities.OrderBy(e => e.Seq).Select(e => e.Ref));
            oracle = Normalize(shape(entities.AsQueryable()));
        }

        string Run()
        {
            using var db = CreateTaggedContext(collection, storage);
            return Normalize(shape(db.Entities.AsNoTracking()));
        }

        var ex = Record.Exception(Run);
        if (IsDeclinedTaggedCase(query, storage))
        {
            if (ex is null)
            {
                Assert.Equal(oracle, Run());
            }

            Assert.IsType<NativeTranslationNotSupportedException>(ex);
            return;
        }

        // Allow-listed: answers, and answers right.
        Assert.Null(ex);
        Assert.Equal(oracle, Run());
    }

    private static SingleEntityDbContext<Tagged> CreateTaggedContext(
        TestCollection<Tagged> collection, EnumStorage storage)
        => SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb =>
            {
                var entity = mb.Entity<Tagged>();
                entity.Property(e => e.Ref).HasBsonRepresentation(BsonType.ObjectId);
                entity.Property(e => e.Oid).HasBsonRepresentation(BsonType.String);
                if (storage == EnumStorage.EnumAsNumberConverter)
                {
                    entity.Property(e => e.Level).HasConversion<long>();
                }
                else
                {
                    entity.Property(e => e.Level).HasBsonRepresentation(
                        storage == EnumStorage.EnumAsString ? BsonType.String : BsonType.Int64);
                }
            },
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });

    //
    // An element-scoped comparison (`o.Lines.Any(l => l.Price > 50)`) runs on the stored element field too.

    public class Line
    {
        public int Price { get; set; }
    }

    public class Order
    {
        public ObjectId Id { get; set; }
        public int Seq { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    protected void Owned_element_comparison_over_string_represented_property_is_convertedCore()
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(Owned_element_comparison_over_string_represented_property_is_convertedCore))
                   + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
            Prices.Select((price, i) => new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() },
                { "Seq", i + 1 },
                { "Lines", new BsonArray { new BsonDocument("Price", price.ToString(CultureInfo.InvariantCulture)) } }
            }));

        var collection = database.OpenCollection<Order>(name);
        SingleEntityDbContext<Order> Create()
            => SingleEntityDbContext.Create(
                collection,
                modelBuilderAction: mb => mb.Entity<Order>().OwnsMany(o => o.Lines, l => l.Property(x => x.Price).HasBsonRepresentation(BsonType.String)),
                optionsBuilderAction: b =>
                {
                    b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                    new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
                });

        using (var oracleDb = Create())
        {
            Assert.Equal([3], oracleDb.Entities.AsNoTracking().ToList()
                .Where(o => o.Lines.Any(l => l.Price > 50)).Select(o => o.Seq));
        }

        using var db = Create();
        List<int>? actual = null;
        var ex = Record.Exception(() => actual = db.Entities.AsNoTracking()
            .Where(o => o.Lines.Any(l => l.Price > 50)).OrderBy(o => o.Seq).Select(o => o.Seq).ToList());
        Assert.Null(ex);
        Assert.Equal([3], actual);

        Assert.Equal([2], db.Entities.AsNoTracking().Where(o => o.Lines.Any(l => l.Price == 10)).Select(o => o.Seq).ToList());
    }

    //
    // `long` stored as `int` (integral narrowing): sort and aggregates read stored values exactly and stay supported,
    // but a relational comparison against a constant outside the int range would wrap the constant (3_000_000_000L ->
    // a negative int), so it is refused. `decimal` stored as `int` (fractional -> integral) truncates constants and
    // values alike (1.5m -> 1), so every order-sensitive use is refused.

    public class Narrow
    {
        public ObjectId Id { get; set; }
        public int Seq { get; set; }
        public long Big { get; set; }
        public decimal Dec { get; set; }
    }

    private static readonly Dictionary<string, Func<IQueryable<Narrow>, object>> NarrowQueries = new()
    {
        // Dec_* shapes are refused; the Big_* range shapes are native (the constant is serialized by its CLR type).
        ["Big_gt_3e9"] = q => q.Where(e => e.Big > 3_000_000_000L).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Big_lt_5e9"] = q => q.Where(e => e.Big < 5_000_000_000L).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Dec_ge_1_5"] = q => q.Where(e => e.Dec >= 1.5m).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Dec_lt_2_5"] = q => q.Where(e => e.Dec < 2.5m).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["Dec_OrderBy"] = q => q.OrderByDescending(e => e.Dec).Select(e => e.Seq).ToList(),
        ["Dec_Max"] = q => q.Max(e => e.Dec),

        // Supported (integral narrowing, sort/aggregate only).
        ["Big_OrderByDescending"] = q => q.OrderByDescending(e => e.Big).Select(e => e.Seq).ToList(),
        ["Big_Sum"] = q => q.Sum(e => e.Big),
        ["Big_Max"] = q => q.Max(e => e.Big),
        ["Big_Average"] = q => q.Average(e => e.Big),

        ["Big_equal"] = q => q.Where(e => e.Big == 2L).Select(e => e.Seq).ToList()
    };

    public static IEnumerable<object[]> NarrowCases()
        => from query in NarrowQueries.Keys
           select new object[] { query };

    protected void Narrowing_casting_converterCore(string query)
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(Narrowing_casting_converterCore), query)
                   + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
            new[] { 1, 2, 3 }.Select(v => new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Seq", v }, { "Big", v }, { "Dec", v }
            }));
        var collection = database.OpenCollection<Narrow>(name);

        SingleEntityDbContext<Narrow> Create()
            => SingleEntityDbContext.Create(
                collection,
                modelBuilderAction: mb =>
                {
                    mb.Entity<Narrow>().Property(e => e.Big).HasConversion<int>();
                    mb.Entity<Narrow>().Property(e => e.Dec).HasConversion<int>();
                },
                optionsBuilderAction: b =>
                {
                    b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                    new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
                });

        var shape = NarrowQueries[query];
        string oracle;
        using (var materializing = Create())
        {
            oracle = Normalize(shape(materializing.Entities.AsNoTracking().ToList().AsQueryable()));
        }

        string Run()
        {
            using var db = Create();
            return Normalize(shape(db.Entities.AsNoTracking()));
        }

        var ex = Record.Exception(Run);
        // A relational comparison of the narrowing long-as-int converter against a CLR constant is native (D-EF337: the
        // constant is serialized by its CLR type, so it cannot wrap).
        var refused = query.StartsWith("Dec", StringComparison.Ordinal);
        if (!refused)
        {
            Assert.True(ex is null, $"'{query}' threw: {ex}");
            Assert.Equal(oracle, Run());
            return;
        }

        if (ex is null)
        {
            Assert.Equal(oracle, Run()); // correct or loud
        }

        Assert.IsType<NativeTranslationNotSupportedException>(ex);
    }

    //
    // A BsonRepresentation equal to the type's default BSON type stores the default form, so it isn't refused.

    public class Plain
    {
        public ObjectId Id { get; set; }
        public int Seq { get; set; }
        public string Name { get; set; } = "";
        public DateTime When { get; set; }
        public int Count { get; set; }
    }

    protected void Identity_representation_is_not_refusedCore()
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(Identity_representation_is_not_refusedCore))
                   + Guid.NewGuid().ToString("N")[..8];
        var baseDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
            new[] { (1, "b", 3, 9), (2, "c", 1, 100), (3, "a", 2, 10) }.Select(r => new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Seq", r.Item1 }, { "Name", r.Item2 },
                { "When", baseDate.AddDays(r.Item3) }, { "Count", r.Item4 }
            }));
        var collection = database.OpenCollection<Plain>(name);
        using var db = SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb =>
            {
                mb.Entity<Plain>().Property(e => e.Name).HasBsonRepresentation(BsonType.String);
                mb.Entity<Plain>().Property(e => e.When).HasBsonRepresentation(BsonType.DateTime);
                mb.Entity<Plain>().Property(e => e.Count).HasBsonRepresentation(BsonType.Int32);
            },
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });

        Assert.Equal([3, 1, 2], db.Entities.AsNoTracking().OrderBy(e => e.Name).Select(e => e.Seq).ToList());
        Assert.Equal([2, 3, 1], db.Entities.AsNoTracking().OrderBy(e => e.When).Select(e => e.Seq).ToList());
        Assert.Equal([1, 3, 2], db.Entities.AsNoTracking().OrderBy(e => e.Count).Select(e => e.Seq).ToList());
        Assert.Equal([2], db.Entities.AsNoTracking().Where(e => e.Count > 50).Select(e => e.Seq).ToList());
        Assert.Equal([2], db.Entities.AsNoTracking().Where(e => e.When < baseDate.AddDays(1.5)).Select(e => e.Seq).ToList());
    }

    public enum St
    {
        Open,
        Closed
    }

    public class Rich
    {
        public ObjectId Id { get; set; }
        public int Seq { get; set; }
        public string Name { get; set; } = "";
        public DateTime When { get; set; }
        public TimeSpan Dur { get; set; }
        public bool Flag { get; set; }
        public bool Plain { get; set; }
        public St Status { get; set; }
        public List<int> Scores { get; set; } = [];
        public List<int> Codes { get; set; } = [];
    }

    public enum FlagStorage
    {
        /// <summary><c>HasConversion&lt;string&gt;()</c>: stored "1"/"0", both truthy on the server.</summary>
        FlagAsString,

        /// <summary><c>HasConversion(v =&gt; !v, v =&gt; !v)</c>: stored inverted.</summary>
        FlagInverted
    }

    private static readonly Dictionary<string, Func<IQueryable<Rich>, object>> RichRefusedQueries = new()
    {
        // A: a member computed from a converted/represented value.
        ["Name_length_gt_4"] = q => q.Where(x => x.Name.Length > 4).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["OrderBy_Name_length"] = q => q.OrderBy(x => x.Name.Length).ThenBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["When_year_gt_2020"] = q => q.Where(x => x.When.Year > 2020).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["Dur_TotalMinutes_gt_60"] = q => q.Where(x => x.Dur.TotalMinutes > 60).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["OrderBy_Name_StartsWith"] = q => q.OrderBy(x => x.Name.StartsWith("ab")).ThenBy(x => x.Seq).Select(x => x.Seq).ToList(),

        // B: a converted bool used for its truth in a key.
        ["OrderBy_not_Flag"] = q => q.OrderBy(x => !x.Flag).ThenBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["OrderBy_Flag_conditional"] = q => q.OrderBy(x => x.Flag ? 1 : 0).ThenBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["OrderBy_Flag_and_Plain"] = q => q.OrderBy(x => x.Flag && x.Plain).ThenBy(x => x.Seq).Select(x => x.Seq).ToList(),

        // C: a primitive collection whose elements are stored as strings is still refused.
        ["Codes_any_gt_5"] = q => q.Where(x => x.Codes.Any(c => c > 5)).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["OrderBy_Codes_max"] = q => q.OrderBy(x => x.Codes.Max()).Select(x => x.Seq).ToList()
    };

    private static readonly Dictionary<string, Func<IQueryable<Rich>, object>> RichWorkingQueries = new()
    {
        // C: a default-serialized primitive collection next to an equality-only or projection-only converted property.
        ["Status_eq_and_Scores_any_gt"] = q => q.Where(x => x.Status == St.Closed && x.Scores.Any(s => s > 5)).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["Status_eq_and_Scores_max_gt"] = q => q.Where(x => x.Status == St.Closed && x.Scores.Max() > 5).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["OrderBy_Scores_max_select_Status"] = q => q.OrderBy(x => x.Scores.Max()).Select(x => new { x.Seq, x.Status }).ToList(),
        ["Scores_any_gt_only"] = q => q.Where(x => x.Scores.Any(s => s > 5)).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),

        // B: filters over the converted bool (the native truthiness guards handle these) and a default bool key.
        ["Where_not_Flag"] = q => q.Where(x => !x.Flag).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["Where_Flag"] = q => q.Where(x => x.Flag).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["Where_Flag_eq_false"] = q => q.Where(x => x.Flag == false).OrderBy(x => x.Seq).Select(x => x.Seq).ToList(),
        ["OrderBy_not_Plain"] = q => q.OrderBy(x => !x.Plain).ThenBy(x => x.Seq).Select(x => x.Seq).ToList(),

        // A: equality over the converted string still works.
        ["Name_equal"] = q => q.Where(x => x.Name == "ab").Select(x => x.Seq).ToList(),

        // D: a GroupBy with a result selector over its keys beside a converted property.
        ["Status_filter_then_GroupBy_result_selector_Max"] = q => q.Where(x => x.Status == St.Closed).GroupBy(x => x.Seq, (k, g) => k).Max(),
        ["Status_projected_GroupBy_result_selector_Max"] = q => q.Select(x => new { x.Seq, x.Status }).Distinct().GroupBy(a => a.Seq, (k, g) => k).Max()
    };

    public static IEnumerable<object[]> RichCases()
        => from refused in new[] { true, false }
           from query in (refused ? RichRefusedQueries : RichWorkingQueries).Keys
           from flag in Enum.GetValues<FlagStorage>()
           select new object[] { query, refused, flag };

    protected void Stored_value_members_truthiness_and_primitive_collectionsCore(
        string query, bool refused, FlagStorage flag)
    {
        var collection = database.OpenCollection<Rich>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(Stored_value_members_truthiness_and_primitive_collectionsCore), query, flag)
            + Guid.NewGuid().ToString("N")[..8]);

        SingleEntityDbContext<Rich> Create()
            => SingleEntityDbContext.Create(
                collection,
                modelBuilderAction: mb =>
                {
                    var entity = mb.Entity<Rich>();
                    entity.Property(x => x.Name).HasConversion(v => "pfx-" + v, v => v.Substring(4));
                    entity.Property(x => x.When).HasBsonRepresentation(BsonType.String);
                    entity.Property(x => x.Dur).HasConversion<string>();
                    if (flag == FlagStorage.FlagAsString)
                    {
                        entity.Property(x => x.Flag).HasConversion<string>();
                    }
                    else
                    {
                        entity.Property(x => x.Flag).HasConversion(v => !v, v => !v);
                    }

                    entity.Property(x => x.Status).HasConversion<string>();
                    // The collection stored through a whole-collection converter (as "1,20").
                    entity.Property(x => x.Codes).HasConversion(
                        v => string.Join(",", v.Select(i => i.ToString(CultureInfo.InvariantCulture))),
                        v => v.Split(',', StringSplitOptions.None).Select(t => int.Parse(t, CultureInfo.InvariantCulture)).ToList(),
                        new ValueComparer<List<int>>(
                            (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (h, i) => HashCode.Combine(h, i)), v => v.ToList()));
                },
                optionsBuilderAction: b =>
                {
                    b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                    new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
                });

        using (var seed = Create())
        {
            seed.Entities.AddRange(
                new Rich
                {
                    Seq = 1, Name = "abcdef", When = new DateTime(2019, 6, 1, 0, 0, 0, DateTimeKind.Utc),
                    Dur = TimeSpan.FromMinutes(50), Flag = true, Plain = true, Status = St.Open, Scores = [1, 2], Codes = [1, 20]
                },
                new Rich
                {
                    Seq = 2, Name = "ab", When = new DateTime(2021, 6, 1, 0, 0, 0, DateTimeKind.Utc),
                    Dur = TimeSpan.FromMinutes(100), Flag = false, Plain = false, Status = St.Closed, Scores = [6, 7], Codes = [3]
                },
                new Rich
                {
                    Seq = 3, Name = "abc", When = new DateTime(2022, 6, 1, 0, 0, 0, DateTimeKind.Utc),
                    Dur = TimeSpan.FromMinutes(150), Flag = true, Plain = false, Status = St.Closed, Scores = [3], Codes = [100]
                });
            seed.SaveChanges();
        }

        var raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("Seq", 1)).Single();
        Assert.Equal("pfx-abcdef", raw["Name"].AsString);
        Assert.Equal(BsonType.String, raw["When"].BsonType);
        Assert.Equal(BsonType.String, raw["Dur"].BsonType);
        Assert.Equal(flag == FlagStorage.FlagAsString ? BsonType.String : BsonType.Boolean, raw["Flag"].BsonType);
        Assert.Equal("1,20", raw["Codes"].AsString);
        Assert.Equal(BsonType.Int32, raw["Scores"].AsBsonArray[0].BsonType);

        var shape = (refused ? RichRefusedQueries : RichWorkingQueries)[query];
        string oracle;
        using (var materializing = Create())
        {
            var entities = materializing.Entities.AsNoTracking().ToList();
            Assert.Equal(["abcdef", "ab", "abc"], entities.OrderBy(e => e.Seq).Select(e => e.Name));
            oracle = Normalize(shape(entities.AsQueryable()));
        }

        string Run()
        {
            using var db = Create();
            return Normalize(shape(db.Entities.AsNoTracking()));
        }

        var ex = Record.Exception(Run);
        if (!refused)
        {
            // Must answer, and answer right.
            Assert.Null(ex);
            Assert.Equal(oracle, Run());
            return;
        }

        if (ex is null)
        {
            Assert.Equal(oracle, Run()); // correct or loud
        }

        Assert.IsType<NativeTranslationNotSupportedException>(ex);
    }

    private static string Normalize(object? value)
        => value switch
        {
            null => "null",
            string s => s,
            double d => d.ToString("0.#########", CultureInfo.InvariantCulture),
            IEnumerable e => "[" + string.Join(",", e.Cast<object?>().Select(Normalize)) + "]",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? ""
        };
}
