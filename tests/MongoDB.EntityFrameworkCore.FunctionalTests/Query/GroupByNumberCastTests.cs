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
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>A cast of a key or an aggregate of a group to another type of number, which can lose the fraction (#522), and a cast of an element to a wider one (#647).</summary>
public class GroupByNumberCastTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Queries = new()
    {
        ["Key_itself"] = q => q.GroupBy(d => (int)d.Double).Select(g => new { g.Key, N = g.Count() }),
        ["Key"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (int)g.Key }),
        ["Key_nullable"] = q => q.GroupBy(d => d.Optional).Select(g => new { V = (int)g.Key!.Value }),
        ["Key_decimal"] = q => q.GroupBy(d => d.Decimal).Select(g => new { V = (int)g.Key }),
        ["Key_float_to_long"] = q => q.GroupBy(d => d.Float).Select(g => new { V = (long)g.Key }),
        ["Key_long_to_int"] = q => q.GroupBy(d => d.Long).Select(g => new { V = (int)g.Key }),
        ["Key_double_to_decimal"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (decimal)g.Key }),
        ["Key_decimal_to_double"] = q => q.GroupBy(d => d.Decimal).Select(g => new { V = (double)g.Key }),
        ["Key_double_to_float"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (float)g.Key }),
        ["Key_computed"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (int)g.Key + 1 }),
        ["Key_composite"] = q => q.GroupBy(d => new { d.Double, d.Name }).Select(g => new { V = (int)g.Key.Double }),
        ["Key_bare"] = q => q.GroupBy(d => d.Double).Select(g => (object)(int)g.Key),
        ["Key_nested"] = q => q.GroupBy(d => d.Double).Select(g => new { P = new { V = (int)g.Key } }),
        ["Key_where"] = q => q.GroupBy(d => d.Double).Where(g => (int)g.Key == 4).Select(g => new { g.Key }),
        ["Key_order"] = q => q.GroupBy(d => d.Double).OrderBy(g => (int)g.Key).ThenBy(g => g.Key).Select(g => new { g.Key }).Take(1),
        ["Max"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Max(d => d.Double) }),
        ["Max_nullable"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Max(d => d.Optional)! }),
        ["Sum"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Sum(d => d.Double) }),
        ["Average"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Average(d => d.Long) }),
        ["Sum_decimal"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (long)g.Sum(d => d.Decimal) }),
        ["Sum_of_cast"] = q => q.GroupBy(d => d.Name).Select(g => new { V = g.Sum(d => (int)d.Double) }),
        ["List_of_cast"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => (int)d.Double).ToList() }),
        ["List_object_int_to_long"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => new { V = (long)d.Id, W = (long?)d.Id }).ToList() }),
        ["List_object_int_to_double"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => new { V = (double)d.Id, W = (decimal)d.Id }).ToList() }),
        ["List_object_short_to_int"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => new { V = (int)d.Short, W = (long?)d.Short }).ToList() }),
        ["List_object_float_to_double"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => new { V = (double)d.Float, W = (double?)d.Float }).ToList() }),
        ["List_object_nullable_int_to_long"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => new { V = (long?)d.OptionalInt }).ToList() }),
        ["List_object_class"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => new Wide { V = d.Id, W = d.Short }).ToList() }),
        ["List_object_text"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => new { V = (long)d.Text }).ToList() }),
        ["Object_in_object"] = q => q.Select(d => new { d.Id, P = new { V = (long)d.Id, W = (decimal?)d.Short, X = (long)d.Day, Y = (double?)d.OptionalInt } }),
        ["List_object_owned"] = q => q.Where(d => d.Info != null).GroupBy(d => d.Name).Select(g => new { g.Key, V = g.Select(d => new { V = (long)d.Info!.N }).ToList() }),
        ["List_object_owned_nullable"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => new { V = d.Info == null ? null : (long?)d.Info.N }).ToList() }),
        ["Key_as_nullable_int"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (int?)g.Key }),
        ["Nested_max"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (int)g.Max(d => d.Double) } }),
        ["Nested_average"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, P = new { V = (int)g.Average(d => d.Long) } }),
        // The server gives a double that no float has (#677).
        ["Nested_average_float"] = q => q.GroupBy(d => 1).Select(g => new { V = g.Average(d => d.Float * d.Id), P = new { V = g.Average(d => d.Float * d.Id), W = (float?)g.Average(d => d.Float * d.Id), Q = new { V = g.Average(d => d.Float * d.Id) } } }),
        ["Nested_sum_decimal"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (long)g.Sum(d => d.Decimal) } }),
        ["Nested_twice"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { Q = new { V = (int)g.Sum(d => d.Double) } } }),
        ["Nested_nullable"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (int?)g.Max(d => d.Optional) } }),
        ["Nested_key_decimal"] = q => q.GroupBy(d => d.Decimal).Select(g => new { P = new { V = (int)g.Key, W = g.Count() } }),
        ["Bare_average"] = q => q.GroupBy(d => d.Name).Select(g => (object)(int)g.Average(d => d.Double)),
        ["Result_selector"] = q => q.GroupBy(d => d.Name, (k, g) => new { k, V = (int)g.Average(d => d.Double) }),
        ["Then_where"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Average(d => d.Double) }).Where(r => r.V == 4),
        ["Then_order"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Sum(d => d.Double) }).OrderBy(r => r.V).Take(1),
        ["Cast_back"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (double)(int)g.Key }),
        ["Array"] = q => q.GroupBy(d => d.Name).Select(g => new { V = new[] { (int)g.Max(d => d.Double), (int)g.Min(d => d.Double) } }),
        ["Distinct"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (int)g.Key }).Distinct(),
        ["Short"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (short)g.Key }),
        ["Short_nested"] = q => q.GroupBy(d => d.Double).Select(g => new { P = new { V = (short)g.Key } }),
        ["Byte"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (byte)Math.Abs(g.Max(d => d.Float)) }),
        ["Unsigned"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (uint)g.Max(d => d.Positive), W = (ulong)g.Max(d => d.Positive) }),
        ["Enum"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (DayOfWeek)(int)g.Max(d => d.Positive) }),
        ["Enum_directly"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (DayOfWeek)g.Max(d => d.Positive) }),
        ["Enum_nested"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (DayOfWeek)g.Max(d => d.Positive) } }),
        ["Enum_nullable"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (DayOfWeek?)g.Max(d => (double?)d.Positive) }),
        ["Null_nested"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, P = new { V = (int?)g.Max(d => d.Empty), W = (DayOfWeek?)g.Max(d => d.Empty), X = (short?)g.Average(d => d.Empty) } }),
        ["Null"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = (int?)g.Max(d => d.Empty), W = (DayOfWeek?)g.Max(d => d.Empty), X = (short?)g.Average(d => d.Empty) }),
        ["Null_key"] = q => q.GroupBy(d => d.Empty).Select(g => new { V = (int?)g.Key, P = new { V = (int?)g.Key } }),
        ["Null_twice_nested"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { Q = new { V = (long?)(int?)g.Max(d => d.Empty) } } }),
        ["Missing"] = q => q.GroupBy(d => new { W = d.Info == null ? 0 : d.Info.W, d.Name }).Select(g => new { V = (int)g.Key.W, P = new { V = (int)g.Key.W } }),
        ["Conditional_value"] = q => q.GroupBy(d => d.Empty).Select(g => new { P = g.Key != null ? new { Id = g.Key.Value } : null }),
        ["Converted"] = q => q.GroupBy(d => d.Converted).Select(g => new { V = (int)g.Key }),
        ["Converted_long"] = q => q.GroupBy(d => d.ConvertedInt).Select(g => new { V = (long)g.Key }),
        ["Converted_double"] = q => q.GroupBy(d => d.ConvertedInt).Select(g => new { V = (double)g.Key }),
        ["Converted_as_nullable"] = q => q.GroupBy(d => d.ConvertedInt).Select(g => new { V = (int?)g.Key }),
        ["Converted_long_nested"] = q => q.GroupBy(d => d.ConvertedInt).Select(g => new { P = new { V = (long)g.Key } }),
        ["Converted_nested"] = q => q.GroupBy(d => d.Converted).Select(g => new { P = new { V = (int)g.Key } }),
        ["Converted_composite"] = q => q.GroupBy(d => new { d.ConvertedInt, d.Name }).Select(g => new { V = (long)g.Key.ConvertedInt }),
        ["Conditional_objects_nullable"] = q => q.GroupBy(d => d.Optional).Select(g => new { P = g.Key != null ? new { Id = (int)g.Key.Value } : null }),
        ["Conditional_objects_null_key"] = q => q.GroupBy(d => d.Id == 3 ? null : d.Optional).Select(g => new { P = g.Key != null ? new { Id = (int)g.Key.Value } : null }),
        ["Converted_optional"] = q => q.GroupBy(d => d.ConvertedOptional).Select(g => new { V = (long?)g.Key, W = (double?)g.Key, P = new { V = (long?)g.Key } }),
        ["Converted_optional_value"] = q => q.Where(d => d.Id < 3).GroupBy(d => d.ConvertedOptional).Select(g => new { V = (long)g.Key!.Value, P = new { V = (long)g.Key.Value } }),
        ["Text_enum"] = q => q.GroupBy(d => d.Day).Select(g => new { V = (int)g.Key, W = (long)g.Key, P = new { V = (int)g.Key } }),
        ["Text_number"] = q => q.GroupBy(d => d.Text).Select(g => new { V = (long)g.Key, W = (double)g.Key, P = new { V = (long)g.Key } }),
        ["Converted_then_distinct"] = q => q.GroupBy(d => d.ConvertedInt).Select(g => new { V = (long)g.Key }).Distinct(),
        ["Represented"] = q => q.GroupBy(d => d.Represented).Select(g => new { V = (int)g.Key }),
        ["Nested_cast_back"] = q => q.GroupBy(d => d.Double).Select(g => new { P = new { V = (double)(int)g.Key } }),
        ["Nested_cast_back_max"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (double)(int)g.Max(d => d.Double) } }),
        ["Nested_then_where"] = q => q.GroupBy(d => d.Double).Select(g => new { P = new { V = (int)g.Key } }).Where(r => r.P.V == 4),
        ["Conditional"] = q => q.GroupBy(d => d.Double).Select(g => new { V = g.Count() > 0 ? (int)g.Key : 0 }),
        ["Conditional_objects"] = q => q.GroupBy(d => d.Double).Select(g => new { P = g.Count() > 0 ? new { Id = (int)g.Key } : null }),
        ["Conditional_objects_max"] = q => q.GroupBy(d => d.Name).Select(g => new { P = g.Count() > 1 ? new { Id = (int)g.Max(d => d.Double) } : new { Id = 0 } }),
        ["Conditional_test"] = q => q.GroupBy(d => d.Double).Select(g => new { P = (int)g.Key == 4 ? new { Id = 1 } : new { Id = 0 } })
    };

    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Refusals = new()
    {
        ["Boxed_short"] = q => q.GroupBy(d => d.Double).Select(g => (object)(short)g.Key),
        ["Enum_then_where"] = q => q.GroupBy(d => d.Positive).Select(g => new { V = (DayOfWeek)g.Key }).Where(r => r.V == DayOfWeek.Thursday),
        ["Enum_then_group"] = q => q.GroupBy(d => d.Positive).Select(g => new { V = (DayOfWeek)g.Key }).GroupBy(r => r.V).Select(g => new { g.Key, N = g.Count() }),
        ["Converted_cast_back"] = q => q.GroupBy(d => d.Converted).Select(g => new { V = (double)(int)g.Key }),
        ["Short_then_order"] = q => q.GroupBy(d => d.Positive).Select(g => new { V = (short)g.Key, g.Key }).OrderBy(r => r.V).ThenByDescending(r => r.Key).Take(1),
        ["Converted_then_order"] = q => q.GroupBy(d => d.ConvertedInt).Select(g => new { V = (long)g.Key }).OrderByDescending(r => r.V).Take(1),
        ["List_object_converted"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => new { V = (long)d.ConvertedInt, W = (double?)d.ConvertedOptional }).ToList() }),
        ["Converted_max"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Max(d => d.Converted) }),
        ["Short_then_where"] = q => q.GroupBy(d => d.Positive).Select(g => new { V = (short)g.Key }).Where(r => r.V == 4),
        ["Converted_then_where"] = q => q.GroupBy(d => d.ConvertedInt).Select(g => new { V = (long)g.Key }).Where(r => r.V == 6),
        ["Converted_first"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (long)g.OrderBy(d => d.Id).First().ConvertedInt }),
        ["Converted_then_max"] = q => new object?[] { q.GroupBy(d => d.ConvertedInt).Select(g => new { V = (long)g.Key }).Max(r => r.V) },
        ["Represented_max"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Max(d => d.Represented) })
    };

    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> NullValues = new()
    {
        ["Null_value"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Max(d => d.Empty)! }),
        ["Null_value_nested"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (int)g.Max(d => d.Empty)! } }),
        ["Null_value_boxed"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (object)(int)g.Max(d => d.Empty)! }),
        ["Null_value_nested_boxed"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (object)(int)g.Max(d => d.Empty)! } }),
        ["Null_key_nested_boxed"] = q => q.GroupBy(d => d.Empty).Select(g => new { P = new { V = (object)g.Key!.Value } }),
        ["Null_short_nested"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (short)g.Max(d => d.Empty)! } }),
        ["Null_key_nested"] = q => q.GroupBy(d => d.Empty).Select(g => new { P = new { V = (int)g.Key!.Value } }),
        ["Null_conditional"] = q => q.GroupBy(d => d.Empty).Select(g => new { P = g.Count() > 0 ? new { Id = (int)g.Key!.Value } : null }),
        ["Null_list_object"] = q => q.GroupBy(d => d.Name).Select(g => new { V = g.Select(d => new { V = (long)d.OptionalInt!.Value }).ToList() }),
        ["Null_conditional_value"] = q => q.GroupBy(d => d.Empty).Select(g => new { P = g.Count() > 0 ? new { Id = g.Key!.Value } : null })
    };

    // Read as without the cast to object, and boxed.
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Boxed = new()
    {
        ["Double_to_float"] = q => q.GroupBy(d => d.Double).Select(g => new { P = new { V = (object)(float)g.Key } }).ToList().Select(r => r.P.V),
        ["Long_to_int"] = q => q.GroupBy(d => d.Long * 1000000000).Select(g => new { P = new { V = (object)(int)g.Key } }).ToList().Select(r => r.P.V),
        ["Long_to_double"] = q => q.GroupBy(d => d.Long + 9007199254740992).Select(g => new { P = new { V = (object)(double)g.Key } }).ToList().Select(r => r.P.V),
        ["Nullable"] = q => q.GroupBy(d => d.OptionalInt).Select(g => new { P = new { V = (object?)(long?)g.Key } }).ToList().Select(r => r.P.V),
        ["Null_of_an_operand"] = q => q.GroupBy(d => d.OptionalInt).Select(g => new { P = new { V = (object?)g.Key } })
            .Concat(q.Where(d => d.Id == 1).GroupBy(d => d.OptionalInt).Select(g => new { P = new { V = (object?)g.Key!.Value } })).ToList().Select(r => r.P.V),
        ["Unboxed_key"] = q => q.GroupBy(d => (object)d.Short).Select(g => new { P = new { V = (short)g.Key } }).ToList().Select(r => (object?)r.P.V),
        ["Text_enum"] = q => q.GroupBy(d => d.Day).Select(g => new { V = (object)(int)g.Key }).ToList().Select(r => r.V),
        ["Text_enum_bare"] = q => q.GroupBy(d => d.Day).Select(g => (object)(int)g.Key),
        ["Text_enum_nested"] = q => q.GroupBy(d => d.Day).Select(g => new { P = new { V = (object)(int)g.Key } }).ToList().Select(r => r.P.V),
        ["Text_enum_itself"] = q => q.GroupBy(d => d.Day).Select(g => new { V = (object)g.Key, P = new { V = (object)g.Key } }).ToList().SelectMany(r => new[] { r.V, r.P.V }),
        ["Text_number"] = q => q.GroupBy(d => d.Text).Select(g => new { V = (object)(long)g.Key, P = new { V = (object)(long)g.Key } }).ToList().SelectMany(r => new[] { r.V, r.P.V }),
        ["Converted"] = q => q.GroupBy(d => d.ConvertedInt).Select(g => new { V = (object)(long)g.Key, P = new { V = (object)(long)g.Key } }).ToList().SelectMany(r => new[] { r.V, r.P.V })
    };

    public static TheoryData<string> BoxedNames => new(Boxed.Keys);
    public static TheoryData<string> Names => new(Queries.Keys);
    public static TheoryData<string> RefusedNames => new(Refusals.Keys);
    public static TheoryData<string> NullValueNames => new(NullValues.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Answers_as_over_objects(string name)
    {
        using var db = CreateContext();
        Assert.Equal(Text(Queries[name](Rows.AsQueryable())), Text(Queries[name](db.Rows.AsNoTracking())));
    }

    [Theory]
    [MemberData(nameof(BoxedNames))]
    public void Boxes_the_type_as_over_objects(string name)
    {
        using var db = CreateContext();
        Assert.Equal(TypedText(Boxed[name](Rows.AsQueryable())), TypedText(Boxed[name](db.Rows.AsNoTracking())));

        static IEnumerable<string> TypedText(IEnumerable<object?> values)
            => values.ToList().Select(v => FormattableString.Invariant($"{v?.GetType().Name} {v}")).Order(StringComparer.Ordinal);
    }

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void Is_refused(string name)
    {
        using var db = CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(() => Refusals[name](db.Rows.AsNoTracking()).ToList());
    }

    [Theory]
    [MemberData(nameof(NullValueNames))]
    public void Throws_for_a_null_as_over_objects(string name)
    {
        using var db = CreateContext();

        Assert.Throws<InvalidOperationException>(() => NullValues[name](Rows.AsQueryable()).ToList());
        Assert.Throws<InvalidOperationException>(() => NullValues[name](db.Rows.AsNoTracking()).ToList());
    }

    // C# reads a member of null.
    [Fact]
    public void A_widened_member_of_a_missing_object_in_a_list_throws()
    {
        using var db = CreateContext();

        Assert.Throws<InvalidOperationException>(
            () => db.Rows.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.Select(d => new { V = (long)d.Info!.N }).ToList() }).ToList());
    }

    // C# unboxes a null, which is another exception.
    [Fact]
    public void Unboxing_a_null_key_in_a_nested_object_throws()
    {
        using var db = CreateContext();

        Assert.Throws<InvalidOperationException>(
            () => db.Rows.GroupBy(d => (object?)d.OptionalInt).Select(g => new { P = new { V = (int)g.Key! } }).ToList());
    }

    private Db CreateContext()
    {
        var db = new Db(new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        if (!db.Rows.Any())
        {
            db.AddRange(Rows);
            db.SaveChanges();
        }

        return db;
    }

    private static string Text(IEnumerable<object?> rows)
        => string.Join("\n", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));

    private static List<Row> Rows =>
    [
        new() { Id = 1, Short = 3, OptionalInt = 5, Name = "a", Info = new Info { W = 2.5, N = 8 }, Double = 4.5, Optional = 4.5, Decimal = 4.5m, Long = 7, Float = 2.5f, Positive = 4.5, Converted = 4, ConvertedInt = 4, ConvertedOptional = 4, Day = DayOfWeek.Friday, Text = 10, Represented = 4 },
        new() { Id = 2, Short = 4, Name = "a", Double = 4.7, Optional = 4.7, Decimal = 4.7m, Long = 8, Float = 3.5f, Positive = 4.7, Converted = 6, ConvertedInt = 6, ConvertedOptional = 6, Day = DayOfWeek.Friday, Text = 9, Represented = 6 },
        new() { Id = 3, Short = 5, Name = "b", Double = -5.5, Optional = -5.5, Decimal = -5.5m, Long = 9, Float = -1.5f, Positive = 1.2, Converted = 8, ConvertedInt = 8, Text = 9, Represented = 8 }
    ];

    public class Wide
    {
        public long V { get; set; }
        public double? W { get; set; }
    }

    public class Info
    {
        public double W { get; set; }
        public int N { get; set; }
    }

    public class Row
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public double Double { get; set; }
        public double? Optional { get; set; }
        public double? Empty { get; set; }
        public Info? Info { get; set; }
        public decimal Decimal { get; set; }
        public long Long { get; set; }
        public float Float { get; set; }
        public double Positive { get; set; }
        public short Short { get; set; }
        public int? OptionalInt { get; set; }
        public double Converted { get; set; }
        public int ConvertedInt { get; set; }
        public int? ConvertedOptional { get; set; }
        public DayOfWeek Day { get; set; }
        public int Text { get; set; }
        public double Represented { get; set; }
    }

    private class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Row> Rows { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Row>(b =>
            {
                b.Property(r => r.Id).ValueGeneratedNever();
                b.OwnsOne(r => r.Info);
                b.Property(r => r.Converted).HasConversion(v => v * 2, v => v / 2);
                b.Property(r => r.ConvertedInt).HasConversion(v => v * 2, v => v / 2);
                b.Property(r => r.ConvertedOptional).HasConversion(new ValueConverter<int, int>(v => v * 2, v => v / 2));
                b.Property(r => r.Day).HasConversion<string>();
                b.Property(r => r.Text).HasBsonRepresentation(MongoDB.Bson.BsonType.String);
                b.Property(r => r.Represented).HasBsonRepresentation(MongoDB.Bson.BsonType.Decimal128);
            });
    }
}
