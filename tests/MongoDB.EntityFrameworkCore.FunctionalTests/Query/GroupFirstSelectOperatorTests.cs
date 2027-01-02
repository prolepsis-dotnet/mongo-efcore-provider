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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Operators that read the values of the <c>Select</c> in <c>GroupBy(k).Select(g => g.First()).Select(..)</c> (#669). The rows of the group are whole
/// documents, so those values don't exist in them. No member of a projected row has the name of an element, and the stored form of a number
/// gives another answer than its value.
/// </summary>
[XUnitCollection("QueryTests")]
public class GroupFirstSelectOperatorTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Sale
    {
        public int Id { get; set; }
        public string Region { get; set; } = "";

        /// <summary>Stored as <c>points</c>.</summary>
        public int Rank { get; set; }

        /// <summary>Stored as <c>place</c>.</summary>
        public string City { get; set; } = "";

        /// <summary>Stored as text.</summary>
        public int Amount { get; set; }

        public int? Bonus { get; set; }

        /// <summary>Stored as text.</summary>
        public int? Discount { get; set; }

        /// <summary>Read as a local time.</summary>
        public DateTime Sold { get; set; }

        public DateTime Seen { get; set; }
    }

    // The first of each group is 1, 2 and 3.
    private static IQueryable<Sale> First(DbContext db)
        => db.Set<Sale>().GroupBy(s => s.Region).Select(g => g.First());

    // The last of each group is 4, 2 and 3.
    private static IQueryable<Sale> Latest(DbContext db)
        => db.Set<Sale>().GroupBy(s => s.Region).Select(g => g.OrderByDescending(s => s.Id).First());

    [Fact]
    public void Distinct_of_a_computed_value()
    {
        using var db = Create();

        Assert.Equal([2, 6], First(db).Select(s => new { Next = s.Rank + 1 }).Distinct().AsEnumerable().Select(r => r.Next).Order());
        Assert.Equal([2, 6, 10], Latest(db).Select(s => new { Next = s.Rank + 1 }).Distinct().AsEnumerable().Select(r => r.Next).Order());
        Assert.Equal([2, 6], First(db).Select(s => s.Rank + 1).Distinct().AsEnumerable().Order());
        Assert.Equal([2, 6, 10], Latest(db).Select(s => s.Rank + 1).Distinct().AsEnumerable().Order());
    }

    [Fact]
    public void Distinct_of_a_renamed_member()
    {
        using var db = Create();

        Assert.Equal(["Oslo", "Paris"], First(db).Select(s => new { Town = s.City }).Distinct().AsEnumerable().Select(r => r.Town).Order());
        Assert.Equal(
            ["Bergen", "Oslo", "Paris"], Latest(db).Select(s => new { Town = s.City }).Distinct().AsEnumerable().Select(r => r.Town).Order());
        Assert.Equal(["Oslo", "Paris"], First(db).Select(s => s.City).Distinct().AsEnumerable().Order());
        Assert.Equal(
            [("Oslo", 5), ("Paris", 1)],
            First(db).Select(s => new { Town = s.City, Level = s.Rank }).Distinct().AsEnumerable().Select(r => (r.Town, r.Level)).Order());
    }

    [Fact]
    public void Distinct_of_a_number_stored_as_text()
    {
        using var db = Create();

        Assert.Equal([7, 10, 55], First(db).Select(s => new { Price = s.Amount }).Distinct().AsEnumerable().Select(r => r.Price).Order());
        Assert.Equal([7, 55, 300], Latest(db).Select(s => new { Price = s.Amount }).Distinct().AsEnumerable().Select(r => r.Price).Order());
        Assert.Equal([7, 10, 55], First(db).Select(s => s.Amount).Distinct().AsEnumerable().Order());
    }

    [Fact]
    public void Distinct_of_a_value_that_is_null_or_missing()
    {
        using var db = Create();

        Assert.Equal([null, 4], First(db).Select(s => new { Extra = s.Bonus }).Distinct().AsEnumerable().Select(r => r.Extra).Order());
        Assert.Equal([null, 4, 40], Latest(db).Select(s => new { Extra = s.Bonus }).Distinct().AsEnumerable().Select(r => r.Extra).Order());
        Assert.Equal([null, 5], First(db).Select(s => new { Extra = s.Bonus + 1 }).Distinct().AsEnumerable().Select(r => r.Extra).Order());
        Assert.Equal([null, 9], First(db).Select(s => new { Off = s.Discount }).Distinct().AsEnumerable().Select(r => r.Off).Order());
        Assert.Equal([null, 9, 12], Latest(db).Select(s => new { Off = s.Discount }).Distinct().AsEnumerable().Select(r => r.Off).Order());
    }

    [Fact]
    public void Operators_after_a_Distinct_of_a_computed_value()
    {
        using var db = Create();
        var rows = First(db).Select(s => new { Next = s.Rank + 1 }).Distinct();

        Assert.Equal(2, rows.Count());
        Assert.Equal(1, rows.Count(r => r.Next > 2));
        Assert.Equal([6], rows.Where(r => r.Next > 2).AsEnumerable().Select(r => r.Next));
        Assert.Equal([6, 2], rows.OrderByDescending(r => r.Next).AsEnumerable().Select(r => r.Next));
        Assert.Equal(3, Latest(db).Select(s => new { Next = s.Rank + 1 }).Distinct().Count());
        Assert.Equal(8, First(db).Select(s => s.Rank + 1).Distinct().Sum());
        Assert.True(First(db).Select(s => s.Rank + 1).Distinct().Contains(6));
        Assert.False(First(db).Select(s => s.Rank + 1).Distinct().Contains(5));
    }

    [Fact]
    public void Operators_after_a_Distinct_of_a_renamed_member()
    {
        using var db = Create();
        var rows = First(db).Select(s => new { Town = s.City }).Distinct();

        Assert.Equal(2, rows.Count());
        Assert.Equal(["Oslo"], rows.Where(r => r.Town == "Oslo").AsEnumerable().Select(r => r.Town));
        Assert.Equal(["Paris", "Oslo"], rows.OrderByDescending(r => r.Town).AsEnumerable().Select(r => r.Town));
        Assert.Equal(["Paris"], rows.OrderByDescending(r => r.Town).Take(1).AsEnumerable().Select(r => r.Town));
    }

    [Fact]
    public void Operators_after_a_Distinct_of_a_number_stored_as_text()
    {
        using var db = Create();
        var rows = First(db).Select(s => new { Price = s.Amount }).Distinct();

        Assert.Equal(3, rows.Count());
        Assert.Equal([10, 55], rows.Where(r => r.Price > 7).AsEnumerable().Select(r => r.Price).Order());
        Assert.Equal([55, 10, 7], rows.OrderByDescending(r => r.Price).AsEnumerable().Select(r => r.Price));
        Assert.Equal(72, First(db).Select(s => s.Amount).Distinct().Sum());
        Assert.Equal(55, First(db).Select(s => s.Amount).Distinct().Max());
    }

    [Fact]
    public void Contains_reads_the_selected_value()
    {
        using var db = Create();

        Assert.True(First(db).Select(s => s.Rank + 1).Contains(6));
        Assert.False(First(db).Select(s => s.Rank + 1).Contains(5));
        Assert.False(First(db).Select(s => s.Rank + 1).Contains(10));
        Assert.True(Latest(db).Select(s => s.Rank + 1).Contains(10));

        Assert.True(First(db).Select(s => s.City).Contains("Paris"));
        Assert.False(First(db).Select(s => s.City).Contains("Bergen"));
        Assert.True(Latest(db).Select(s => s.City).Contains("Bergen"));

        Assert.True(First(db).Select(s => s.Amount).Contains(55));
        Assert.False(First(db).Select(s => s.Amount).Contains(300));
        Assert.True(Latest(db).Select(s => s.Amount).Contains(300));
    }

    [Fact]
    public void Contains_finds_a_value_that_is_null_or_missing()
    {
        using var db = Create();

        // Of these rows one has a null and one has nothing.
        Assert.True(First(db).Select(s => s.Bonus).Contains(null));
        Assert.True(First(db).Where(s => s.Id == 2).Select(s => s.Bonus).Contains(null));
        Assert.False(First(db).Where(s => s.Id == 3).Select(s => s.Bonus).Contains(null));
        Assert.True(First(db).Where(s => s.Id == 2).Select(s => s.Bonus + 1).Contains(null));
        Assert.False(First(db).Where(s => s.Id == 3).Select(s => s.Bonus + 1).Contains(null));
        Assert.True(First(db).Select(s => s.Bonus + 1).Contains(5));
        Assert.True(First(db).Select(s => s.Discount).Contains(null));
        Assert.True(First(db).Select(s => s.Discount).Contains(9));
    }

    [Fact]
    public void Aggregates_of_a_computed_value()
    {
        using var db = Create();

        Assert.Equal(14, First(db).Select(s => s.Rank + 1).Sum());
        Assert.Equal(2, First(db).Select(s => s.Rank + 1).Min());
        Assert.Equal(6, First(db).Select(s => s.Rank + 1).Max());
        Assert.Equal(14 / 3.0, First(db).Select(s => s.Rank + 1).Average(), 10);

        Assert.Equal(18, Latest(db).Select(s => s.Rank + 1).Sum());
        Assert.Equal(10, Latest(db).Select(s => s.Rank + 1).Max());
        Assert.Equal(6.0, Latest(db).Select(s => s.Rank + 1).Average(), 10);
    }

    [Fact]
    public void Aggregates_of_a_renamed_member()
    {
        using var db = Create();

        Assert.Equal(11, First(db).Select(s => s.Rank).Sum());
        Assert.Equal(1, First(db).Select(s => s.Rank).Min());
        Assert.Equal(5, First(db).Select(s => s.Rank).Max());
        Assert.Equal(11 / 3.0, First(db).Select(s => s.Rank).Average(), 10);
        Assert.Equal("Oslo", First(db).Select(s => s.City).Min());
        Assert.Equal("Bergen", Latest(db).Select(s => s.City).Min());
    }

    [Fact]
    public void Aggregates_of_a_number_stored_as_text()
    {
        using var db = Create();

        Assert.Equal(72, First(db).Select(s => s.Amount).Sum());
        Assert.Equal(7, First(db).Select(s => s.Amount).Min());
        Assert.Equal(55, First(db).Select(s => s.Amount).Max());
        Assert.Equal(24.0, First(db).Select(s => s.Amount).Average(), 10);

        Assert.Equal(362, Latest(db).Select(s => s.Amount).Sum());
        Assert.Equal(7, Latest(db).Select(s => s.Amount).Min());
        Assert.Equal(300, Latest(db).Select(s => s.Amount).Max());
        Assert.Equal(362 / 3.0, Latest(db).Select(s => s.Amount).Average(), 10);
    }

    [Fact]
    public void Aggregates_skip_a_value_that_is_null_or_missing()
    {
        using var db = Create();

        Assert.Equal(4, First(db).Select(s => s.Bonus).Sum());
        Assert.Equal(4, First(db).Select(s => s.Bonus).Min());
        Assert.Equal(44, Latest(db).Select(s => s.Bonus).Sum());
        Assert.Equal(22.0, Latest(db).Select(s => s.Bonus).Average());
        Assert.Equal(5, First(db).Select(s => s.Bonus + 1).Max());

        Assert.Equal(21, Latest(db).Select(s => s.Discount).Sum());
        Assert.Equal(9, Latest(db).Select(s => s.Discount).Min());
        Assert.Equal(12, Latest(db).Select(s => s.Discount).Max());
        Assert.Equal(10.5, Latest(db).Select(s => s.Discount).Average());
        Assert.Null(First(db).Where(s => s.Id < 3).Select(s => s.Discount).Max());
    }

    // There are three groups.
    [Fact]
    public void Aggregates_of_a_value_that_is_the_same_for_every_row()
    {
        using var db = Create();
        var captured = 5;
        int? nothing = null;

        Assert.Equal(12, First(db).Select(s => 4).Sum());
        Assert.Equal(4, First(db).Select(s => 4).Min());
        Assert.Equal(4, First(db).Select(s => 4).Max());
        Assert.Equal(4.0, First(db).Select(s => 4).Average());
        Assert.Equal(8, First(db).Where(s => s.Rank == 5).Select(s => 4).Sum());

        Assert.Equal(15, Latest(db).Select(s => captured).Sum());
        Assert.Equal(5, Latest(db).Select(s => captured).Min());
        Assert.Equal(5, Latest(db).Select(s => captured).Max());
        Assert.Equal(5.0, Latest(db).Select(s => captured).Average());
        Assert.Equal(15L, First(db).Select(s => (long)captured).Sum());
        Assert.Equal(0, First(db).Select(s => nothing).Sum());
        Assert.Null(First(db).Select(s => nothing).Max());
    }

    [Fact]
    public void Contains_of_a_value_that_is_the_same_for_every_row()
    {
        using var db = Create();
        var captured = 5;

        Assert.True(First(db).Select(s => 4).Contains(4));
        Assert.False(First(db).Select(s => 4).Contains(3));
        Assert.False(First(db).Where(s => s.Id == 9).Select(s => 4).Contains(4));
        Assert.True(First(db).Select(s => captured).Contains(5));
        Assert.False(First(db).Select(s => captured).Contains(4));
    }

    [Fact]
    public void Contains_of_a_time_of_day_is_refused()
    {
        using var db = Create();

        AssertRefused(
            "'Contains' can't be translated for this item.",
            () => First(db).Select(s => s.Seen.TimeOfDay).Contains(TimeSpan.Zero));
    }

    [Fact]
    public void Operators_between_the_group_and_the_Select_run_first()
    {
        using var db = Create();
        var firstTwo = First(db).OrderBy(s => s.Id).Take(2);

        Assert.Equal([7, 10], firstTwo.Select(s => new { Price = s.Amount }).Distinct().AsEnumerable().Select(r => r.Price).Order());
        Assert.Equal(17, firstTwo.Select(s => s.Amount).Sum());
        Assert.False(firstTwo.Select(s => s.Amount).Contains(55));
        Assert.Equal([2], First(db).Where(s => s.Rank < 5).Select(s => new { Next = s.Rank + 1 }).Distinct().AsEnumerable().Select(r => r.Next));
        // Paging that follows the Select.
        Assert.Equal(1, First(db).Where(s => s.Rank == 5).Select(s => new { Next = s.Rank + 1 }).Take(2).Distinct().Count());
    }

    [Fact]
    public void The_grouped_rows_can_come_from_a_set_operation()
    {
        using var db = Create();
        var latest = db.Entities.Where(s => s.Id < 3).Concat(db.Entities.Where(s => s.Id > 2))
            .GroupBy(s => s.Region).Select(g => g.OrderByDescending(s => s.Id).First());

        Assert.Equal([2, 6, 10], latest.Select(s => new { Next = s.Rank + 1 }).Distinct().AsEnumerable().Select(r => r.Next).Order());
        Assert.Equal(362, latest.Select(s => s.Amount).Sum());
        Assert.True(latest.Select(s => s.Rank + 1).Contains(10));
    }

    [Fact]
    public void A_local_date_keeps_its_kind()
    {
        using var db = Create();
        var expected = new DateTime(2024, 5, 3, 0, 0, 0, DateTimeKind.Utc).ToLocalTime();

        var dates = First(db).Where(s => s.Id == 3).Select(s => new { On = s.Sold }).Distinct().AsEnumerable().Select(r => r.On).ToList();
        Assert.Equal([expected], dates);
        Assert.Equal(DateTimeKind.Local, dates[0].Kind);

        var latest = First(db).Select(s => s.Sold).Max();
        Assert.Equal(expected, latest);
        Assert.Equal(DateTimeKind.Local, latest.Kind);
        Assert.True(First(db).Select(s => s.Sold).Contains(expected));
    }

    // The client changes the case, and removes what is equal only then.
    [Fact]
    public void Distinct_and_Contains_of_a_changed_case_are_finished_by_the_client()
    {
        using var db = Create();

        Assert.Equal(["OSLO", "PARIS"], First(db).Select(s => s.City.ToUpper()).Distinct().AsEnumerable().Order());
        Assert.True(First(db).Select(s => s.City.ToUpper()).Contains("OSLO"));
        Assert.False(First(db).Select(s => s.City.ToUpper()).Contains("Oslo"));
    }

    [Fact]
    public void A_third_grouping_is_refused()
    {
        using var db = Create();

        AssertRefused(
            "'GroupBy' can't be applied to these grouped rows.",
            () => First(db).Select(s => new { Next = s.Rank + 1 }).Distinct().GroupBy(r => r.Next).Select(g => g.Count()).ToList());
        AssertRefused(
            "'Distinct' can't be applied to these values.",
            () => First(db).GroupBy(s => s.City).Select(g => g.First()).Select(s => new { Next = s.Rank + 1 }).Distinct().ToList());
    }

    // The rows are the groups' documents, so the selector reads the entity.
    [Fact]
    public void An_aggregate_with_a_selector_of_its_own()
    {
        using var db = Create();
        var number = 1;

        Same(db, q => q.Sum(s => s.Rank));
        Same(db, q => q.Sum(s => s.Rank + number));
        Same(db, q => q.Max(s => s.Rank));
        Same(db, q => q.Min(s => s.Rank * 2));
        Same(db, q => q.Average(s => s.Rank));
        Same(db, q => q.Max(s => s.City));
        Same(db, q => q.Min(s => s.Seen));
        // Stored as text, where "7" is greater than "55".
        Same(db, q => q.Sum(s => s.Amount));
        Same(db, q => q.Max(s => s.Amount));
        Same(db, q => q.Average(s => s.Amount));
        // Null, missing, and a number.
        Same(db, q => q.Sum(s => s.Bonus));
        Same(db, q => q.Max(s => s.Bonus));
        Same(db, q => q.Average(s => s.Discount));
        Same(db, q => q.Select(s => new { Next = s.Rank + 1 }).Max(r => r.Next));
        Same(db, q => q.Where(s => s.Rank > 1).Sum(s => s.Amount));
        Same(db, q => q.OrderBy(s => s.Id).Skip(1).Take(1).Sum(s => s.Rank));
        Same(db, q => q.Where(s => s.Rank > 100).Sum(s => s.Rank));
        Assert.Throws<InvalidOperationException>(() => First(db).Where(s => s.Rank > 100).Max(s => s.Rank));

        var sold = First(db).Max(s => s.Sold);
        Assert.Equal(First(db).AsEnumerable().Max(s => s.Sold), sold);
        Assert.Equal(DateTimeKind.Local, sold.Kind);
    }

    [Fact]
    public void A_condition_on_the_groups_documents()
    {
        using var db = Create();
        string[] cities = ["Oslo", "Bergen"];

        Same(db, q => q.All(s => s.Rank > 0));
        Same(db, q => q.All(s => s.Rank > 1));
        Same(db, q => q.All(s => s.Amount < 100));
        Same(db, q => q.All(s => s.Bonus == null || s.Rank == 5));
        Same(db, q => q.Any(s => s.Rank > 8));
        Same(db, q => q.Count(s => cities.Contains(s.City)));
        Same(db, q => q.LongCount(s => s.Amount > 9));
    }

    [Fact]
    public void A_computed_sort_key()
    {
        using var db = Create();

        SameOrder(db, q => q.OrderBy(s => s.Rank + 1));
        SameOrder(db, q => q.OrderByDescending(s => s.Rank * -1));
        SameOrder(db, q => q.OrderBy(s => s.Rank == 5));
        SameOrder(db, q => q.OrderBy(s => s.City.Length).ThenByDescending(s => s.Rank + s.Id));
        SameOrder(db, q => q.OrderBy(s => s.Amount));
        SameOrder(db, q => q.OrderBy(s => s.Bonus + 1));
        SameOrder(db, q => q.OrderBy(s => s.Rank.Equals(5)));
        SameOrder(db, q => q.OrderBy(s => s.Rank + 1).ThenBy(s => s.Id).Take(2));
        Assert.Equal(
            Latest(db).AsEnumerable().OrderBy(s => s.Rank % 5).Select(s => s.City),
            Latest(db).OrderBy(s => s.Rank % 5).Select(s => s.City).ToList());
    }

    // The name of a value hides the entity's member of that name.
    [Fact]
    public void An_aggregate_over_a_value_with_the_name_of_another_member()
    {
        using var db = Create();

        Same(db, q => q.Select(s => new { Rank = s.Amount }).Max(r => r.Rank));
        Same(db, q => q.Select(s => new { Rank = s.Amount, Amount = s.Rank }).Sum(r => r.Rank - r.Amount));
        Same(db, q => q.Select(s => new { Rank = s.Id }).All(r => r.Rank < 4));
    }

    [Fact]
    public void All_with_a_negation_over_a_value_that_is_null_or_missing()
    {
        using var db = Create();

        Same(db, q => q.All(s => !(s.Bonus > 3)));
        Same(db, q => q.All(s => s.Bonus != 4));
        Same(db, q => q.All(s => !(s.Discount == null)));
    }

    [Fact]
    public void An_aggregate_after_a_computed_sort_and_paging()
    {
        using var db = Create();

        Same(db, q => q.OrderByDescending(s => s.Rank + s.Id).Take(2).Sum(s => s.Amount));
        Same(db, q => q.OrderBy(s => s.Rank * -1).ThenBy(s => s.Id).Skip(1).All(s => s.Rank < 6));
        Same(db, q => q.OrderBy(s => s.Id * -1).Take(1).Max(s => s.City));
    }

    [Fact]
    public void An_aggregate_over_the_groups_of_a_composite_key_or_a_filtered_source()
    {
        using var db = Create();
        IQueryable<Sale>[] queries =
        [
            db.Set<Sale>().GroupBy(s => new { s.Region, s.City }).Select(g => g.OrderBy(s => s.Id).First()),
            db.Set<Sale>().Where(s => s.Id > 1).OrderBy(s => s.Id).Take(3).GroupBy(s => s.City).Select(g => g.OrderBy(s => s.Id).First()),
            db.Set<Sale>().Where(s => s.Id < 3).Concat(db.Set<Sale>().Where(s => s.Id > 2))
                .GroupBy(s => s.Region).Select(g => g.OrderBy(s => s.Id).First())
        ];

        foreach (var rows in queries)
        {
            var loaded = rows.AsNoTracking().ToList();
            Assert.Equal(loaded.Sum(s => s.Amount), rows.Sum(s => s.Amount));
            Assert.Equal(loaded.Max(s => s.Rank + 1), rows.Max(s => s.Rank + 1));
            Assert.Equal(loaded.All(s => s.Rank > 1), rows.All(s => s.Rank > 1));
            Assert.Equal(
                loaded.OrderBy(s => s.Rank + 1).ThenBy(s => s.Id).Select(s => s.Id),
                rows.OrderBy(s => s.Rank + 1).ThenBy(s => s.Id).AsEnumerable().Select(s => s.Id));
        }
    }

    [Fact]
    public async Task A_captured_variable_is_read_at_each_execution()
    {
        using var db = Create();

        foreach (var number in (int[])[1, 5, 100])
        {
            Assert.Equal(11 + 3 * number, await First(db).SumAsync(s => s.Rank + number));
            Assert.Equal(number == 100, await First(db).AllAsync(s => s.Rank < number));
            Assert.Equal(
                First(db).AsEnumerable().OrderBy(s => s.Rank == number).ThenBy(s => s.Id).Select(s => s.Id),
                (await First(db).OrderBy(s => s.Rank == number).ThenBy(s => s.Id).ToListAsync()).Select(s => s.Id));
        }
    }

    // As without a group, and as in the released versions: the server skips a null.
    [Fact]
    public void A_null_behind_a_type_that_has_none_is_answered_as_without_a_group()
    {
        using var db = Create();
        var rows = db.Set<Sale>().Where(s => s.Id < 4);

        Assert.Equal(rows.Max(s => s.Bonus!.Value), First(db).Max(s => s.Bonus!.Value));
        Assert.Equal(rows.Sum(s => s.Bonus!.Value), First(db).Sum(s => s.Bonus!.Value));
        Assert.Equal(rows.Average(s => s.Bonus!.Value), First(db).Average(s => s.Bonus!.Value));
    }

    private static void Same<T>(DbContext db, Func<IQueryable<Sale>, T> query)
    {
        foreach (var rows in (IQueryable<Sale>[])[First(db), Latest(db)])
        {
            Assert.Equal(query(rows.AsNoTracking().ToList().AsQueryable()), query(rows));
        }
    }

    private static void SameOrder(DbContext db, Func<IQueryable<Sale>, IOrderedQueryable<Sale>> query)
        => SameOrder(db, q => (IQueryable<Sale>)query(q).ThenBy(s => s.Id));

    private static void SameOrder(DbContext db, Func<IQueryable<Sale>, IQueryable<Sale>> query)
        => Same(db, q => string.Join(" ", query(q).ToList().Select(s => s.Id)));

    private static void AssertRefused(string reason, Action query)
        => Assert.Contains(reason, Assert.Throws<NativeTranslationNotSupportedException>(query).Message);

    private SingleEntityDbContext<Sale> Create()
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(GroupFirstSelectOperatorTests)) + Guid.NewGuid().ToString("N")[..8];
        var collection = database.OpenCollection<Sale>(name);
        collection.Insert(
            new BsonDocument
            {
                { "_id", 1 }, { "Region", "N" }, { "points", 5 }, { "place", "Oslo" }, { "Amount", "10" },
                { "Bonus", BsonNull.Value }, { "Discount", BsonNull.Value }, { "Sold", Day(1) }, { "Seen", Day(1) }
            },
            new BsonDocument
            {
                { "_id", 2 }, { "Region", "S" }, { "points", 1 }, { "place", "Paris" }, { "Amount", "7" }, { "Sold", Day(2) }, { "Seen", Day(2) }
            },
            new BsonDocument
            {
                { "_id", 3 }, { "Region", "W" }, { "points", 5 }, { "place", "Oslo" }, { "Amount", "55" }, { "Bonus", 4 }, { "Discount", "9" },
                { "Sold", Day(3) }, { "Seen", Day(3) }
            },
            new BsonDocument
            {
                { "_id", 4 }, { "Region", "N" }, { "points", 9 }, { "place", "Bergen" }, { "Amount", "300" }, { "Bonus", 40 }, { "Discount", "12" },
                { "Sold", Day(4) }, { "Seen", Day(4) }
            });

        return SingleEntityDbContext.Create(
            collection,
            b =>
            {
                b.Entity<Sale>().Property(s => s.Rank).HasElementName("points");
                b.Entity<Sale>().Property(s => s.City).HasElementName("place");
                b.Entity<Sale>().Property(s => s.Amount).HasConversion<string>();
                b.Entity<Sale>().Property(s => s.Discount).HasConversion<string>();
                b.Entity<Sale>().Property(s => s.Sold).HasDateTimeKind(DateTimeKind.Local);
            },
            optionsBuilderAction: b => b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

        static BsonDateTime Day(int day) => new(new DateTime(2024, 5, day, 0, 0, 0, DateTimeKind.Utc));
    }
}
