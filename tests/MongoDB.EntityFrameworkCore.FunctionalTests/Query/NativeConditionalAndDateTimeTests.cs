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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

public class NativeConditionalAndDateTimeTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public ObjectId Id { get; set; }
        public string Label { get; set; } = "";
        public bool Flag { get; set; }
        public DateTime Occurred { get; set; }
        public DateTimeOffset? OccurredOffset { get; set; }
    }

    // Positive offset (+02:00), negative offset (-05:00), and a null OccurredOffset row — covers the
    // conditional's null branch and both reconstruction directions.
    private static readonly (string Label, bool Flag, DateTime Occurred, DateTimeOffset? OccurredOffset)[] Rows =
    [
        ("a", true, new DateTime(2024, 3, 10, 23, 30, 15, DateTimeKind.Utc),
            new DateTimeOffset(2024, 3, 10, 23, 30, 15, TimeSpan.FromHours(2))),
        ("b", false, new DateTime(2024, 3, 10, 1, 15, 45, DateTimeKind.Utc),
            new DateTimeOffset(2024, 3, 10, 1, 15, 45, TimeSpan.FromHours(-5))),
        ("c", true, new DateTime(2024, 3, 10, 12, 0, 0, DateTimeKind.Utc), null)
    ];

    private TestCollection<Row> Seed(string name)
    {
        var collection = database.NewCollection<Row>(name);
        collection.Seed(Rows.Select(r => new Row
        {
            Label = r.Label, Flag = r.Flag, Occurred = r.Occurred, OccurredOffset = r.OccurredOffset
        }));
        return collection;
    }

    private static SingleEntityDbContext<Row> CreateContext(TestCollection<Row> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

    [Fact]
    public void Conditional_null_check_over_DateTimeOffset_matches_in_memory_LINQ()
    {
        var collection = Seed(nameof(Conditional_null_check_over_DateTimeOffset_matches_in_memory_LINQ));

        using var nativeOnly = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var nativeOnlyResult = nativeOnly.Entities.AsNoTracking().OrderBy(x => x.Label)
            .Select(x => new { x.Label, DT = x.OccurredOffset == null ? (DateTime?)null : x.OccurredOffset.Value.DateTime.Date })
            .ToList();

        using var native = CreateContext(collection, MongoQueryProvider.Native);
        var nativeResult = native.Entities.AsNoTracking().OrderBy(x => x.Label)
            .Select(x => new { x.Label, DT = x.OccurredOffset == null ? (DateTime?)null : x.OccurredOffset.Value.DateTime.Date })
            .ToList();

        var inMemoryResult = Rows.OrderBy(r => r.Label)
            .Select(r => (r.Label, DT: r.OccurredOffset == null ? (DateTime?)null : r.OccurredOffset.Value.DateTime.Date))
            .ToList();

        Assert.Equal(inMemoryResult, nativeOnlyResult.Select(r => (r.Label, r.DT)));
        Assert.Equal(nativeOnlyResult.Select(r => (r.Label, r.DT)), nativeResult.Select(r => (r.Label, r.DT)));
    }

    [Theory]
    [InlineData("Year")]
    [InlineData("Month")]
    [InlineData("Day")]
    [InlineData("Hour")]
    [InlineData("Minute")]
    [InlineData("Second")]
    [InlineData("DayOfWeek")]
    [InlineData("DayOfYear")]
    public void DateTimeOffset_date_part_matches_in_memory_LINQ_under_NativeOnly(string part)
    {
        // One fixed projection per part via a switch, since a per-part expression can't be built from a string.
        // Each part is projected in its natural type and boxed only after materialization: a boxing cast inside the
        // tree (`(object)x.Foo.Year`) has no `$toX` target (MongoConvertExpression.ToOperatorFor) and declines
        // under NativeOnly for any leaf, an unrelated gap.
        var collection = Seed(nameof(DateTimeOffset_date_part_matches_in_memory_LINQ_under_NativeOnly) + part);
        using var nativeOnly = CreateContext(collection, MongoQueryProvider.NativeOnly);

        var nonNullRows = Rows.Where(r => r.OccurredOffset is not null).ToArray();

        object[] actual = part switch
        {
            "Year" => nativeOnly.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .OrderBy(x => x.Label).Select(x => x.OccurredOffset!.Value.Year).ToArray().Cast<object>().ToArray(),
            "Month" => nativeOnly.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .OrderBy(x => x.Label).Select(x => x.OccurredOffset!.Value.Month).ToArray().Cast<object>().ToArray(),
            "Day" => nativeOnly.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .OrderBy(x => x.Label).Select(x => x.OccurredOffset!.Value.Day).ToArray().Cast<object>().ToArray(),
            "Hour" => nativeOnly.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .OrderBy(x => x.Label).Select(x => x.OccurredOffset!.Value.Hour).ToArray().Cast<object>().ToArray(),
            "Minute" => nativeOnly.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .OrderBy(x => x.Label).Select(x => x.OccurredOffset!.Value.Minute).ToArray().Cast<object>().ToArray(),
            "Second" => nativeOnly.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .OrderBy(x => x.Label).Select(x => x.OccurredOffset!.Value.Second).ToArray().Cast<object>().ToArray(),
            "DayOfWeek" => nativeOnly.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .OrderBy(x => x.Label).Select(x => x.OccurredOffset!.Value.DayOfWeek).ToArray().Cast<object>().ToArray(),
            "DayOfYear" => nativeOnly.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .OrderBy(x => x.Label).Select(x => x.OccurredOffset!.Value.DayOfYear).ToArray().Cast<object>().ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(part))
        };

        object[] expected = part switch
        {
            "Year" => nonNullRows.OrderBy(r => r.Label).Select(r => (object)r.OccurredOffset!.Value.Year).ToArray(),
            "Month" => nonNullRows.OrderBy(r => r.Label).Select(r => (object)r.OccurredOffset!.Value.Month).ToArray(),
            "Day" => nonNullRows.OrderBy(r => r.Label).Select(r => (object)r.OccurredOffset!.Value.Day).ToArray(),
            "Hour" => nonNullRows.OrderBy(r => r.Label).Select(r => (object)r.OccurredOffset!.Value.Hour).ToArray(),
            "Minute" => nonNullRows.OrderBy(r => r.Label).Select(r => (object)r.OccurredOffset!.Value.Minute).ToArray(),
            "Second" => nonNullRows.OrderBy(r => r.Label).Select(r => (object)r.OccurredOffset!.Value.Second).ToArray(),
            "DayOfWeek" => nonNullRows.OrderBy(r => r.Label).Select(r => (object)r.OccurredOffset!.Value.DayOfWeek).ToArray(),
            "DayOfYear" => nonNullRows.OrderBy(r => r.Label).Select(r => (object)r.OccurredOffset!.Value.DayOfYear).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(part))
        };

        Assert.Equal(expected, actual);
    }

    public class TimeRow
    {
        public ObjectId Id { get; set; }
        public string Label { get; set; } = "";
        public DateTime When { get; set; }
        public DateTime? MaybeWhen { get; set; }
        public TimeSpan Duration { get; set; }
    }

    // Sub-second values (BSON dates keep milliseconds), one exactly at midnight, one a millisecond before it, one before
    // the Unix epoch, and a null MaybeWhen row. All Utc, as an unconfigured DateTime property materializes.
    private static readonly (string Label, DateTime When, DateTime? MaybeWhen)[] TimeRows =
    [
        ("a", new DateTime(2024, 3, 10, 23, 30, 15, 123, DateTimeKind.Utc), new DateTime(2024, 3, 10, 1, 2, 3, 456, DateTimeKind.Utc)),
        ("b", new DateTime(2024, 3, 11, 0, 0, 0, 0, DateTimeKind.Utc), new DateTime(1999, 12, 31, 23, 59, 59, 999, DateTimeKind.Utc)),
        ("c", new DateTime(2024, 3, 11, 23, 59, 59, 999, DateTimeKind.Utc), null),
        ("d", new DateTime(1970, 1, 1, 12, 0, 0, 1, DateTimeKind.Utc), new DateTime(2024, 2, 29, 12, 0, 0, 0, DateTimeKind.Utc)),
        ("e", new DateTime(1969, 12, 31, 23, 0, 0, 500, DateTimeKind.Utc), new DateTime(1969, 7, 20, 20, 17, 40, 0, DateTimeKind.Utc))
    ];

    private TestCollection<TimeRow> SeedTimeRows(string name)
    {
        var collection = database.NewCollection<TimeRow>(name);
        collection.Seed(TimeRows.Select(r => new TimeRow
        {
            Label = r.Label, When = r.When, MaybeWhen = r.MaybeWhen, Duration = TimeSpan.FromHours(12) + TimeSpan.FromMilliseconds(1)
        }));
        return collection;
    }

    private static SingleEntityDbContext<TimeRow> CreateTimeContext(TestCollection<TimeRow> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

    // A literal built in the query (`new DateTime(...)`) can reach the translator un-evaluated; it is a value like any constant.
    [Fact]
    public void A_DateTime_literal_built_in_the_predicate_goes_native_and_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(A_DateTime_literal_built_in_the_predicate_goes_native_and_matches_LINQ));

        var native = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            var before = db.Entities.AsNoTracking().Where(x => x.When < new DateTime(2024, 3, 11, 0, 0, 0, DateTimeKind.Utc))
                .OrderBy(x => x.Label).Select(x => x.Label).ToList();
            var first = db.Entities.AsNoTracking().OrderBy(x => x.When)
                .First(x => x.When > new DateTime(2024, 3, 10, 0, 0, 0, 0, DateTimeKind.Utc)).Label;
            var nullable = db.Entities.AsNoTracking().Where(x => x.MaybeWhen >= new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .OrderBy(x => x.Label).Select(x => x.Label).ToList();
            return before.Concat([first]).Concat(nullable).ToList();
        });

        Assert.Equal(["a", "d", "e", "a", "a", "d"], native);
    }

    // EF evaluates a captured value but leaves the literal in the tree; beside a computed date the two mean the same.
    [Fact]
    public void A_DateTime_literal_compared_with_a_computed_date_means_what_a_captured_value_does()
    {
        var collection = SeedTimeRows(nameof(A_DateTime_literal_compared_with_a_computed_date_means_what_a_captured_value_does));
        var captured = new DateTime(2024, 3, 11, 0, 0, 0, DateTimeKind.Utc);
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);

        List<string> Labels(Expression<Func<TimeRow, bool>> predicate)
            => db.Entities.AsNoTracking().Where(predicate).OrderBy(x => x.Label).Select(x => x.Label).ToList();

        var expected = TimeRows.Where(r => r.When.AddDays(1) > captured).Select(r => r.Label).ToList();

        Assert.Equal(expected, Labels(x => x.When.AddDays(1) > new DateTime(2024, 3, 11, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(expected, Labels(x => new DateTime(2024, 3, 11, 0, 0, 0, DateTimeKind.Utc) < x.When.AddDays(1)));
        Assert.Equal(expected, Labels(x => x.When.AddDays(1) > captured));
        Assert.Equal(["b"], Labels(x => x.When.Date == new DateTime(2024, 3, 11, 0, 0, 0, DateTimeKind.Utc) && x.When.Hour == 0));
        Assert.Equal(
            expected,
            Labels(x => (DateTime?)x.When.AddDays(1) > (DateTime?)new DateTime(2024, 3, 11, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void TimeOfDay_bare_projection_goes_native_and_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_bare_projection_goes_native_and_matches_LINQ));

        var native = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => x.When.TimeOfDay).ToList();
        });

        Assert.Equal(
            [
                new TimeSpan(0, 23, 30, 15, 123), TimeSpan.Zero, new TimeSpan(0, 23, 59, 59, 999), new TimeSpan(0, 12, 0, 0, 1),
                new TimeSpan(0, 23, 0, 0, 500)
            ],
            native);
    }

    [Fact]
    public void TimeOfDay_member_projection_goes_native_and_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_member_projection_goes_native_and_matches_LINQ));

        var native = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().OrderBy(x => x.Label)
                .Select(x => new { x.Label, T = x.When.TimeOfDay, N = x.MaybeWhen })
                .AsEnumerable().Select(x => (x.Label, x.T)).ToList();
        });

        Assert.Equal(TimeRows.OrderBy(r => r.Label).Select(r => (r.Label, r.When.TimeOfDay)).ToList(), native);
    }

    [Fact]
    public void TimeOfDay_over_a_nullable_date_goes_native_for_non_null_rows()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_over_a_nullable_date_goes_native_for_non_null_rows));

        var native = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Where(x => x.MaybeWhen != null).OrderBy(x => x.Label)
                .Select(x => x.MaybeWhen!.Value.TimeOfDay).ToList();
        });

        Assert.Equal(
            TimeRows.Where(r => r.MaybeWhen != null).OrderBy(r => r.Label).Select(r => r.MaybeWhen!.Value.TimeOfDay).ToList(),
            native);
    }

    // C# (and EF) throw "Nullable object must have a value." for `.Value` over a null; the null row must not read as
    // 00:00.
    [Fact]
    public void TimeOfDay_over_a_null_date_throws_like_CSharp()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_over_a_null_date_throws_like_CSharp));
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);

        var ex = Assert.Throws<InvalidOperationException>(
            () => db.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => x.MaybeWhen!.Value.TimeOfDay).ToList());
        Assert.Equal(NullableValueMessage(), ex.Message);
    }

    // The same hazard for every other date part: `.Value.Year` over a null must throw, not read 0.
    [Fact]
    public void Year_over_a_null_date_throws_like_CSharp()
    {
        var collection = SeedTimeRows(nameof(Year_over_a_null_date_throws_like_CSharp));
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);

        var ex = Assert.Throws<InvalidOperationException>(
            () => db.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => new { x.Label, Y = x.MaybeWhen!.Value.Year }).ToList());
        Assert.Equal(NullableValueMessage(), ex.Message);
    }

    [Fact]
    public void Year_over_a_nullable_date_goes_native_for_non_null_rows()
    {
        var collection = SeedTimeRows(nameof(Year_over_a_nullable_date_goes_native_for_non_null_rows));

        var native = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Where(x => x.MaybeWhen != null).OrderBy(x => x.Label)
                .Select(x => x.MaybeWhen!.Value.Year).ToList();
        });

        Assert.Equal([2024, 1999, 2024, 1969], native);
    }

    // EF-461: a group key over a date part of a null date must not read the null as 0 (EF throws "Nullable object must have a value."): the key
    // is flagged, so reading it throws; rows with a date group natively.
    [Fact]
    public void GroupBy_key_over_a_date_part_of_a_nullable_date_goes_native_for_non_null_rows()
    {
        var collection = SeedTimeRows(nameof(GroupBy_key_over_a_date_part_of_a_nullable_date_goes_native_for_non_null_rows));
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);

        var native = db.Entities.AsNoTracking().Where(x => x.MaybeWhen != null)
            .GroupBy(x => x.MaybeWhen!.Value.Year).Select(g => new { g.Key, C = g.Count() }).OrderBy(r => r.Key).ToList();

        Assert.Equal(
            [(1969, 1), (1999, 1), (2024, 2)],
            native.Select(r => (r.Key, r.C)).ToList());
    }

    [Fact]
    public void GroupBy_key_over_a_date_part_of_a_null_date_throws_like_CSharp()
    {
        var collection = SeedTimeRows(nameof(GroupBy_key_over_a_date_part_of_a_null_date_throws_like_CSharp));
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);

        var ex = Assert.Throws<InvalidOperationException>(() => db.Entities.AsNoTracking()
            .GroupBy(x => x.MaybeWhen!.Value.Year).Select(g => new { g.Key, C = g.Count() }).ToList());
        Assert.Equal(NullableValueMessage(), ex.Message);
    }

    [Fact]
    public void GroupBy_Max_over_a_date_part_of_a_nullable_date_throws_for_a_group_without_one()
    {
        var collection = SeedTimeRows(nameof(GroupBy_Max_over_a_date_part_of_a_nullable_date_throws_for_a_group_without_one));
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);

        // A group that has no date at all has no maximum.
        var ex = Assert.Throws<InvalidOperationException>(() => db.Entities.AsNoTracking()
            .GroupBy(x => x.Label).Select(g => g.Max(x => x.MaybeWhen!.Value.Year)).ToList());
        Assert.Equal(NullableValueMessage(), ex.Message);
        Assert.Equal([1969, 1999, 2024, 2024], db.Entities.AsNoTracking().Where(x => x.MaybeWhen != null)
            .GroupBy(x => x.Label).Select(g => g.Max(x => x.MaybeWhen!.Value.Year)).ToList().Order());
    }

    // Operators over the projected TimeOfDay alias. Each must either read the milliseconds correctly or decline; the
    // oracle is in-memory LINQ over the seeded rows.
    private static readonly TimeSpan SeededDuration = TimeSpan.FromHours(12) + TimeSpan.FromMilliseconds(1);

    private static List<TimeSpan> WhenTimes() => TimeRows.Select(r => r.When.TimeOfDay).ToList();

    [Fact]
    public void TimeOfDay_projection_then_Distinct_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_projection_then_Distinct_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Select(x => x.When.TimeOfDay).Distinct().AsEnumerable().Order().ToList();
        });

        Assert.Equal(WhenTimes().Distinct().Order().ToList(), result);
    }

    [Fact]
    public void TimeOfDay_projection_then_terminal_Max_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_projection_then_terminal_Max_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return new List<TimeSpan> { db.Entities.AsNoTracking().Select(x => x.When.TimeOfDay).Max() };
        });

        Assert.Equal(new List<TimeSpan> { WhenTimes().Max() }, result);
    }

    // Operators over the values of a projected Distinct read the server's milliseconds, not a TimeSpan's stored text.
    [Fact]
    public void TimeOfDay_Distinct_then_Max_and_Min_match_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_Distinct_then_Max_and_Min_match_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return new List<TimeSpan>
            {
                db.Entities.AsNoTracking().Select(x => x.When.TimeOfDay).Distinct().Max(),
                db.Entities.AsNoTracking().Select(x => x.When.TimeOfDay).Distinct().Min()
            };
        });

        Assert.Equal(new List<TimeSpan> { WhenTimes().Max(), WhenTimes().Min() }, result);
    }

    [Fact]
    public void TimeOfDay_member_Distinct_then_ordered_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_member_Distinct_then_ordered_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Select(x => new { T = x.When.TimeOfDay }).Distinct().OrderByDescending(a => a.T)
                .AsEnumerable().Select(a => a.T).ToList();
        });

        Assert.Equal(WhenTimes().Distinct().OrderDescending().ToList(), result);
    }

    // A filter on the distinct values compares ticks with ticks, not with a TimeSpan's stored text.
    [Fact]
    public void TimeOfDay_member_Distinct_then_filtered_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_member_Distinct_then_filtered_matches_LINQ));
        var noon = TimeSpan.FromHours(12);

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Select(x => new { T = x.When.TimeOfDay }).Distinct().Where(a => a.T > noon)
                .AsEnumerable().Select(a => a.T).Order().ToList();
        });

        Assert.Equal(WhenTimes().Where(t => t > noon).Distinct().Order().ToList(), result);
    }

    // NativeOnly only: the Native fallback for a GroupBy over a projected member crashes in EF's shaper
    // verification ("Calling 'ShapedQueryExpression.VisitChildren' is not allowed") for any member, not just TimeOfDay.
    [Theory]
    [InlineData("Key")]
    [InlineData("WhereOnKey")]
    [InlineData("OrderByKey")]
    [InlineData("MaxOfKeys")]
    [InlineData("KeyEqualsStoredTimeSpan")]
    [InlineData("UnionWithStoredTimeSpan")]
    public void GroupBy_over_a_projected_TimeOfDay_is_right_or_declines(string shape)
    {
        var collection = SeedTimeRows(nameof(GroupBy_over_a_projected_TimeOfDay_is_right_or_declines) + shape);
        var noon = TimeSpan.FromHours(12);

        List<string> Run(IQueryable<TimeRow> rows)
        {
            var projected = rows.Select(x => new { T = x.When.TimeOfDay, x.Duration });
            var keys = projected.GroupBy(a => a.T).Select(g => g.Key);
            var values = shape switch
            {
                "Key" => keys.ToList(),
                "WhereOnKey" => projected.GroupBy(a => a.T).Where(g => g.Key > noon).Select(g => g.Key).ToList(),
                "OrderByKey" => projected.GroupBy(a => a.T).OrderBy(g => g.Key).Select(g => g.Key).Take(3).ToList(),
                "MaxOfKeys" => [keys.Max()],
                "KeyEqualsStoredTimeSpan" => projected.GroupBy(a => new { a.T, a.Duration }).Where(g => g.Key.T == g.Key.Duration)
                    .Select(g => g.Key.T).ToList(),
                "UnionWithStoredTimeSpan" => keys.Union(rows.Select(x => x.Duration)).ToList(),
                _ => throw new ArgumentOutOfRangeException(nameof(shape))
            };
            return values.Select(v => v.ToString()).Order(StringComparer.Ordinal).ToList();
        }

        var expected = Run(TimeRows.Select(r => new TimeRow
        {
            Label = r.Label, When = r.When, Duration = TimeSpan.FromHours(12) + TimeSpan.FromMilliseconds(1)
        }).AsQueryable());
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);

        List<string>? actual = null;
        var exception = Record.Exception(() => actual = Run(db.Entities.AsNoTracking()));
        if (exception is null)
        {
            Assert.Equal(expected, actual);
        }
        else
        {
            Assert.IsType<NativeTranslationNotSupportedException>(exception);
        }
    }

    [Fact]
    public void TimeOfDay_projections_combined_by_Union_match_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_projections_combined_by_Union_match_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Where(x => x.Label != "a").Select(x => x.When.TimeOfDay)
                .Union(db.Entities.AsNoTracking().Where(x => x.Label != "d").Select(x => x.When.TimeOfDay))
                .AsEnumerable().Order().ToList();
        });

        Assert.Equal(WhenTimes().Distinct().Order().ToList(), result);
    }

    [Fact]
    public void TimeOfDay_projections_combined_by_Union_then_Max_match_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_projections_combined_by_Union_then_Max_match_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return new List<TimeSpan>
            {
                db.Entities.AsNoTracking().Where(x => x.Label != "a").Select(x => x.When.TimeOfDay)
                    .Union(db.Entities.AsNoTracking().Where(x => x.Label != "d").Select(x => x.When.TimeOfDay))
                    .Max()
            };
        });

        Assert.Equal(new List<TimeSpan> { WhenTimes().Max() }, result);
    }

    // The two operands store the alias differently (milliseconds vs. the TimeSpan property's own string form).
    [Fact]
    public void TimeOfDay_concatenated_with_a_TimeSpan_property_declines()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_concatenated_with_a_TimeSpan_property_declines));

        var result = NativeModeAssert.DeclinesCleanly(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Select(x => x.When.TimeOfDay)
                .Concat(db.Entities.AsNoTracking().Select(x => x.Duration))
                .AsEnumerable().Order().ToList();
        });

        Assert.Equal(WhenTimes().Concat(TimeRows.Select(_ => SeededDuration)).Order().ToList(), result);
    }

    [Fact]
    public void TimeOfDay_projection_ordered_by_it_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_projection_ordered_by_it_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Select(x => new { x.Label, T = x.When.TimeOfDay }).OrderBy(a => a.T)
                .Select(a => a.Label).ToList();
        });

        Assert.Equal(["b", "d", "e", "a", "c"], result);
    }

    // A filter or a sort key compares the time of day in ticks. A group key or accumulator is not translated: it would read the server's
    // milliseconds back through the generic TimeSpan serializer (as ticks).
    [Fact]
    public void TimeOfDay_in_a_filter_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_in_a_filter_matches_LINQ));
        var noon = TimeSpan.FromHours(12);

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Where(x => x.When.TimeOfDay > noon).OrderBy(x => x.Label).Select(x => x.Label).ToList();
        });

        Assert.Equal(["a", "c", "d", "e"], result);
    }

    public static TheoryData<string> TimeOfDayKeyShapes => new()
    {
        "KeyAndCount", "BareKey", "CompositeKey", "WholeCompositeKey", "WhereOnGroupKey", "WhereOnResult", "OrderByGroupKey",
        "OrderByResult", "MaxOfKeys", "MinOfResultMember", "DistinctOfKeys", "UnionOfKeys", "NullableKey", "KeyEqualsInWhere",
        "TakeAfterOrder"
    };

    [Theory]
    [MemberData(nameof(TimeOfDayKeyShapes))]
    public void TimeOfDay_group_key_matches_LINQ(string shape)
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_group_key_matches_LINQ) + shape);
        var noon = TimeSpan.FromHours(12);
        var midnight = TimeSpan.Zero;

        List<string> Run(IQueryable<TimeRow> rows) => shape switch
        {
            "KeyAndCount" => Show(rows.GroupBy(x => x.When.TimeOfDay).Select(g => new { g.Key, C = g.Count() })),
            "BareKey" => Show(rows.GroupBy(x => x.When.TimeOfDay).Select(g => g.Key)),
            "CompositeKey" => Show(rows.GroupBy(x => new { T = x.When.TimeOfDay, x.Label })
                .Select(g => new { g.Key.T, g.Key.Label, C = g.Count() })),
            "WholeCompositeKey" => Show(rows.GroupBy(x => new { T = x.When.TimeOfDay, x.Label }).Select(g => g.Key)),
            "WhereOnGroupKey" => Show(rows.GroupBy(x => x.When.TimeOfDay).Where(g => g.Key > noon).Select(g => new { g.Key })),
            "WhereOnResult" => Show(rows.GroupBy(x => x.When.TimeOfDay).Select(g => new { g.Key }).Where(r => r.Key > noon)),
            "OrderByGroupKey" => Show(rows.GroupBy(x => x.When.TimeOfDay).OrderByDescending(g => g.Key).Select(g => g.Key), ordered: true),
            "OrderByResult" => Show(rows.GroupBy(x => x.When.TimeOfDay).Select(g => new { g.Key }).OrderBy(r => r.Key), ordered: true),
            "MaxOfKeys" => [rows.GroupBy(x => x.When.TimeOfDay).Select(g => g.Key).Max().ToString()],
            "MinOfResultMember" => [rows.GroupBy(x => x.When.TimeOfDay).Select(g => new { g.Key }).Min(r => r.Key).ToString()],
            "DistinctOfKeys" => Show(rows.GroupBy(x => new { T = x.When.TimeOfDay, x.Label }).Select(g => g.Key.T).Distinct()),
            "UnionOfKeys" => Show(rows.GroupBy(x => x.When.TimeOfDay).Select(g => g.Key)
                .Union(rows.GroupBy(x => x.When.TimeOfDay).Select(g => g.Key))),
            "NullableKey" => Show(rows.Where(x => x.MaybeWhen != null).GroupBy(x => x.MaybeWhen!.Value.TimeOfDay)
                .Select(g => new { g.Key, C = g.Count() })),
            "KeyEqualsInWhere" => Show(rows.GroupBy(x => x.When.TimeOfDay).Where(g => g.Key == midnight).Select(g => g.Count())),
            "TakeAfterOrder" => Show(rows.GroupBy(x => x.When.TimeOfDay).OrderBy(g => g.Key).Select(g => g.Key).Take(2), ordered: true),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        static List<string> Show<T>(IEnumerable<T> values, bool ordered = false)
        {
            var shown = values.ToList().Select(v => v?.ToString() ?? "null").ToList();
            return ordered ? shown : shown.Order(StringComparer.Ordinal).ToList();
        }

        var expected = Run(TimeRows.Select(r => new TimeRow { Label = r.Label, When = r.When, MaybeWhen = r.MaybeWhen }).AsQueryable());
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);
        Assert.Equal(expected, Run(db.Entities.AsNoTracking()));
    }

    // A group key of this kind is a number of ticks, and a stored TimeSpan is text: what would read one as the other is refused.
    [Theory]
    [InlineData("KeyComparedInResult")]
    [InlineData("KeyMember")]
    [InlineData("KeyPlusTimeSpan")]
    [InlineData("KeyEqualsStoredTimeSpan")]
    [InlineData("UnionWithStoredTimeSpan")]
    [InlineData("MaxOfElements")]
    public void TimeOfDay_group_key_use_that_is_not_translated_declines(string shape)
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_group_key_use_that_is_not_translated_declines) + shape);
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);
        var rows = db.Entities.AsNoTracking();
        var noon = TimeSpan.FromHours(12);

        Action run = shape switch
        {
            "KeyComparedInResult" => () => rows.GroupBy(x => x.When.TimeOfDay).Select(g => new { Late = g.Key > noon }).ToList(),
            "KeyMember" => () => rows.GroupBy(x => x.When.TimeOfDay).Select(g => g.Key.Hours).ToList(),
            "KeyPlusTimeSpan" => () => rows.GroupBy(x => x.When.TimeOfDay).Select(g => g.Key + noon).ToList(),
            "KeyEqualsStoredTimeSpan" => () => rows.GroupBy(x => new { T = x.When.TimeOfDay, x.Duration })
                .Where(g => g.Key.T == g.Key.Duration).Select(g => g.Count()).ToList(),
            "UnionWithStoredTimeSpan" => () => rows.GroupBy(x => x.When.TimeOfDay).Select(g => g.Key)
                .Union(rows.Select(x => x.Duration)).ToList(),
            "MaxOfElements" => () => rows.GroupBy(x => x.Label).Select(g => g.Max(x => x.When.TimeOfDay)).ToList(),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        Assert.Throws<NativeTranslationNotSupportedException>(run);
    }

    [Fact]
    public void DateTimeOffset_TimeOfDay_group_key_matches_LINQ()
    {
        var collection = Seed(nameof(DateTimeOffset_TimeOfDay_group_key_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateContext(collection, mode);
            return db.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .GroupBy(x => x.OccurredOffset!.Value.TimeOfDay).Select(g => new { g.Key, C = g.Count() })
                .ToList().Select(x => (x.Key, x.C)).OrderBy(x => x.Key).ToList();
        });

        Assert.Equal(
            Rows.Where(r => r.OccurredOffset != null).GroupBy(r => r.OccurredOffset!.Value.TimeOfDay)
                .Select(g => (g.Key, C: g.Count())).OrderBy(x => x.Key).ToList(),
            result);
    }

    [Fact]
    public void DateTimeOffset_TimeOfDay_projection_goes_native_and_matches_LINQ()
    {
        var collection = Seed(nameof(DateTimeOffset_TimeOfDay_projection_goes_native_and_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateContext(collection, mode);
            return db.Entities.AsNoTracking().Where(x => x.OccurredOffset != null)
                .Select(x => x.OccurredOffset!.Value.TimeOfDay).ToList().OrderBy(t => t).ToList();
        });

        Assert.Equal(
            Rows.Where(r => r.OccurredOffset != null).Select(r => r.OccurredOffset!.Value.TimeOfDay).Order().ToList(),
            result);
    }

    // Every reader shape the leaf can land in must read the milliseconds, not the generic TimeSpan serializer's ticks.
    [Fact]
    public void TimeOfDay_in_a_positional_container_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_in_a_positional_container_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => new object[] { x.Label, x.When.TimeOfDay })
                .AsEnumerable().Select(a => ((string)a[0], (TimeSpan)a[1])).ToList();
        });

        Assert.Equal(TimeRows.OrderBy(r => r.Label).Select(r => (r.Label, r.When.TimeOfDay)).ToList(), result);
    }

    // A TimeOfDay leaf inside a nested anonymous construction is flattened into the enclosing projection and read back
    // through the milliseconds serializer.
    [Fact]
    public void TimeOfDay_in_a_nested_construction_goes_native_and_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_in_a_nested_construction_goes_native_and_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => new { x.Label, Inner = new { T = x.When.TimeOfDay } })
                .AsEnumerable().Select(a => (a.Label, a.Inner.T)).ToList();
        });

        Assert.Equal(TimeRows.OrderBy(r => r.Label).Select(r => (r.Label, r.When.TimeOfDay)).ToList(), result);
    }

    [Fact]
    public void TimeOfDay_beside_the_whole_entity_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_beside_the_whole_entity_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => new { x, T = x.When.TimeOfDay })
                .AsEnumerable().Select(a => (a.x.Label, a.T)).ToList();
        });

        Assert.Equal(TimeRows.OrderBy(r => r.Label).Select(r => (r.Label, r.When.TimeOfDay)).ToList(), result);
    }

    // The walker arm reaches a DateTimeOffset's local reconstruction too: `.Value.Year` over a null offset throws.
    [Fact]
    public void DateTimeOffset_Year_over_a_null_offset_throws_like_CSharp()
    {
        var collection = Seed(nameof(DateTimeOffset_Year_over_a_null_offset_throws_like_CSharp));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);

        var ex = Assert.Throws<InvalidOperationException>(
            () => db.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => new { x.Label, Y = x.OccurredOffset!.Value.Year }).ToList());
        Assert.Equal(NullableValueMessage(), ex.Message);
    }

    // A projected member set op must not combine a TimeOfDay leaf (milliseconds) with a TimeSpan property (its string
    // form): the server would dedup a long against a string, and only source1's reader applies. Sorted client-side:
    // Union order is unspecified.
    [Fact]
    public void TimeOfDay_member_Union_with_a_TimeSpan_property_declines()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_member_Union_with_a_TimeSpan_property_declines));

        NativeModeAssert.DeclinesCleanly(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking()
                .Select(x => new { T = x.When.TimeOfDay })
                .Union(db.Entities.AsNoTracking().Select(x => new { T = x.Duration }))
                .AsEnumerable().Select(a => a.T).Order().ToList();
        });
    }

    [Fact]
    public void TimeSpan_property_member_Union_with_TimeOfDay_declines()
    {
        var collection = SeedTimeRows(nameof(TimeSpan_property_member_Union_with_TimeOfDay_declines));

        NativeModeAssert.DeclinesCleanly(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking()
                .Select(x => new { T = x.Duration })
                .Union(db.Entities.AsNoTracking().Select(x => new { T = x.When.TimeOfDay }))
                .AsEnumerable().Select(a => a.T).Order().ToList();
        });
    }

    // A declined Intersect is a translation failure in both modes: Native's fallback has nothing to fall back to.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void TimeOfDay_member_Intersect_with_a_TimeSpan_property_declines(MongoQueryProvider mode)
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_member_Intersect_with_a_TimeSpan_property_declines) + mode);
        using var db = CreateTimeContext(collection, mode);

        Assert.Throws<InvalidOperationException>(() => db.Entities.AsNoTracking()
            .Select(x => new { T = x.When.TimeOfDay })
            .Intersect(db.Entities.AsNoTracking().Select(x => new { T = x.Duration })).ToList());
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void TimeSpan_property_member_Intersect_with_TimeOfDay_declines(MongoQueryProvider mode)
    {
        var collection = SeedTimeRows(nameof(TimeSpan_property_member_Intersect_with_TimeOfDay_declines) + mode);
        using var db = CreateTimeContext(collection, mode);

        Assert.Throws<InvalidOperationException>(() => db.Entities.AsNoTracking()
            .Select(x => new { T = x.Duration })
            .Intersect(db.Entities.AsNoTracking().Select(x => new { T = x.When.TimeOfDay })).ToList());
    }

    [Fact]
    public void TimeOfDay_member_Union_with_TimeOfDay_matches_LINQ()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_member_Union_with_TimeOfDay_matches_LINQ));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Where(x => x.Label != "a").Select(x => new { T = x.When.TimeOfDay })
                .Union(db.Entities.AsNoTracking().Where(x => x.Label != "d").Select(x => new { T = x.When.TimeOfDay }))
                .AsEnumerable().Select(a => a.T).Order().ToList();
        });

        Assert.Equal(WhenTimes().Distinct().Order().ToList(), result);
    }

    [Fact]
    public void TimeOfDay_member_Intersect_with_TimeOfDay_matches_the_oracle()
    {
        var collection = SeedTimeRows(nameof(TimeOfDay_member_Intersect_with_TimeOfDay_matches_the_oracle));
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);

        var result = db.Entities.AsNoTracking().Where(x => x.Label != "a").Select(x => new { T = x.When.TimeOfDay })
            .Intersect(db.Entities.AsNoTracking().Where(x => x.Label != "d").Select(x => new { T = x.When.TimeOfDay }))
            .AsEnumerable().Select(a => a.T).Order().ToList();

        Assert.Equal(
            TimeRows.Where(r => r.Label != "a").Select(r => r.When.TimeOfDay)
                .Intersect(TimeRows.Where(r => r.Label != "d").Select(r => r.When.TimeOfDay)).Order().ToList(),
            result);
    }

    [Fact]
    public void Boxed_TimeOfDay_projection_is_evaluated_on_the_client()
    {
        var collection = SeedTimeRows(nameof(Boxed_TimeOfDay_projection_is_evaluated_on_the_client));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => (object)x.When.TimeOfDay).ToList();
        });

        Assert.Equal(TimeRows.OrderBy(r => r.Label).Select(r => (object)r.When.TimeOfDay).ToList(), result);
    }

    [Fact]
    public void AddDays_over_a_null_date_throws_like_CSharp()
    {
        var collection = SeedTimeRows(nameof(AddDays_over_a_null_date_throws_like_CSharp));
        using var db = CreateTimeContext(collection, MongoQueryProvider.NativeOnly);

        var ex = Assert.Throws<InvalidOperationException>(() => db.Entities.AsNoTracking().OrderBy(x => x.Label)
            .Select(x => new { x.Label, D = x.MaybeWhen!.Value.AddDays(1) }).ToList());
        Assert.Equal(NullableValueMessage(), ex.Message);
    }

    // A captured non-nullable amount is never null: `x.When.AddDays(days)` over a non-nullable date has no null behind
    // its DateTime type, so a Distinct key over it is not flagged ThrowsOnNull and Max/Min over that alias stay native
    // (the $dateAdd walker arm judges a parameter amount by its CLR type). A bare `Select(x => x.When.AddDays(days))`
    // is not the host: a bare computed date doesn't bind natively at all, independent of this classification.
    [Fact]
    public void AddDays_by_a_captured_non_nullable_amount_Max_and_Min_over_a_Distinct_alias_go_native()
    {
        if (!database.TestServer.SupportsPreEpochDateAdd)
        {
            return;
        }

        var collection = SeedTimeRows(nameof(AddDays_by_a_captured_non_nullable_amount_Max_and_Min_over_a_Distinct_alias_go_native));
        var days = 3;

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return new List<DateTime>
            {
                db.Entities.AsNoTracking().Select(x => new { D = x.When.AddDays(days) }).Distinct().Max(a => a.D),
                db.Entities.AsNoTracking().Select(x => new { D = x.When.AddDays(days) }).Distinct().Min(a => a.D)
            };
        });

        Assert.Equal([TimeRows.Max(r => r.When.AddDays(days)), TimeRows.Min(r => r.When.AddDays(days))], result);
    }

    [Fact]
    public void AddDays_over_a_nullable_date_goes_native_for_non_null_rows()
    {
        var collection = SeedTimeRows(nameof(AddDays_over_a_nullable_date_goes_native_for_non_null_rows));

        var result = NativeModeAssert.NativeAndParity(mode =>
        {
            using var db = CreateTimeContext(collection, mode);
            return db.Entities.AsNoTracking().Where(x => x.MaybeWhen != null).OrderBy(x => x.Label)
                .Select(x => new { x.Label, D = x.MaybeWhen!.Value.AddDays(1) }).AsEnumerable().Select(a => a.D).ToList();
        });

        Assert.Equal(TimeRows.Where(r => r.MaybeWhen != null).OrderBy(r => r.Label).Select(r => r.MaybeWhen!.Value.AddDays(1)).ToList(), result);
    }

    [Fact]
    public void DateTimeOffset_DateTime_over_a_null_offset_throws_like_CSharp()
    {
        var collection = Seed(nameof(DateTimeOffset_DateTime_over_a_null_offset_throws_like_CSharp));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);

        var ex = Assert.Throws<InvalidOperationException>(
            () => db.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => x.OccurredOffset!.Value.DateTime).ToList());
        Assert.Equal(NullableValueMessage(), ex.Message);
    }

    private static string NullableValueMessage()
    {
        try
        {
            _ = ((int?)null)!.Value;
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }

        throw new InvalidOperationException("unreachable");
    }

    [Fact]
    public void Plain_DateTime_Date_matches_in_memory_LINQ_under_NativeOnly()
    {
        var collection = Seed(nameof(Plain_DateTime_Date_matches_in_memory_LINQ_under_NativeOnly));
        using var nativeOnly = CreateContext(collection, MongoQueryProvider.NativeOnly);

        var actual = nativeOnly.Entities.AsNoTracking().OrderBy(x => x.Label).Select(x => x.Occurred.Date).ToList();
        var expected = Rows.OrderBy(r => r.Label).Select(r => r.Occurred.Date).ToList();

        Assert.Equal(expected, actual);
    }
}
