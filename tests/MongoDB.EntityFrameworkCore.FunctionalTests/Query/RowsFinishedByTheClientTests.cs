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
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Rows that the client finishes: what a condition guards isn't computed for every row (#753), objects that the query makes are compared by their members
/// (#752), and an entity that the selector doesn't take isn't tracked (#751).
/// </summary>
public class RowsFinishedByTheClientTests(RowsFinishedByTheClientTests.Fixture fixture) : IClassFixture<RowsFinishedByTheClientTests.Fixture>
{
    // Each of these is compared with the same query over objects. Some quantities are 0, and one is negative.
    private static readonly Dictionary<string, Func<IQueryable<Order>, IEnumerable<object?>>> Guarded = new()
    {
        ["Conditional_between_objects"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 / o.Qty } }),
        ["Conditional_the_other_way_round"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty != 0 ? new Dto { Id = 10 / o.Qty } : new Dto { Id = 0 } }),
        ["Conditional_between_numbers"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? 0 : 10 / o.Qty }),
        ["Conditional_in_a_conditional"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : o.Id == 1 ? new Dto { Id = 10 / o.Qty } : new Dto { Id = 20 / o.Qty } }),
        ["Test_that_divides_in_a_guarded_branch"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : 10 / o.Qty > 2 ? new Dto { Id = 1 } : new Dto { Id = 2 } }),
        ["Modulo"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 % o.Qty } }),
        ["Division_of_doubles"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 1, V = 0 } : new Dto { Id = 1, V = 10.0 / o.Qty } }),
        ["Square_root"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty < 0 ? new Dto { Id = 1, V = -1 } : new Dto { Id = 1, V = Math.Sqrt(o.Qty) } }),
        ["Logarithm"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty <= 0 ? new Dto { Id = 1, V = -1 } : new Dto { Id = 1, V = Math.Log10(o.Qty) } }),
        ["Bool_of_a_reference_beside_a_division"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? null : new Dto { Id = 1, B = o.Customer.Active && 10 / o.Qty > 1 } }),
        ["Bool_of_a_reference_or_a_division"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? null : new Dto { Id = 1, B = !o.Customer.Active || 10 / o.Qty > 1 } }),
        ["Objects_in_both_branches"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 1, B = o.Customer.Active } : new Dto { Id = 2, B = o.Customer.Active && 10 / o.Qty > 1 } }),
        ["Start_of_a_text"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Text == null || o.Text.Length < 2 ? null : new Dto { Id = 1, N = o.Text.Substring(0, o.Text.Length - 2) } }),
        ["End_of_a_text"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Text == null || o.Text.Length < 3 ? null : new Dto { Id = 1, N = o.Text.Substring(o.Text.Length - 3) } }),
        ["Cast_to_a_smaller_number"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Big > 1000 ? null : new Dto { Id = (int)o.Big } }),
        ["Cosine"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Dbl > 1000 ? null : new Dto { Id = 1, V = Math.Round(Math.Cos(o.Dbl), 6) } }),
        ["Two_guards_in_one_condition"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty != 0 && 10 / o.Qty > 2 ? new Dto { Id = 10 / o.Qty } : new Dto { Id = -1 } }),
        ["Count_with_a_division"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Id == 1 || o.Id == 4 ? null : new Dto { Id = o.Lines.Count(l => 10 / l.V > 1) } }),
        // The server writes this number as other text than .NET, so its answer to the condition is another one than the client's.
        ["SelectMany_condition_on_the_text_of_a_number"] = q => q.OrderBy(o => o.Id).SelectMany(o => o.Lines)
            .Select(l => l.Small.ToString() == "1E-05" ? ("abc" + l.V).Substring(1) : "other"),
        ["SelectMany_object_under_the_text_of_a_number"] = q => q.OrderBy(o => o.Id).SelectMany(o => o.Lines)
            .Select(l => new { l.V, R = l.Small.ToString() == "1E-05" ? new Dto { Id = 1000 / (l.V + 100) } : new Dto { Id = 2000 / (l.V + 100) } }),
        ["Product_that_is_too_large"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty > 2 ? null : new Dto { Id = o.Qty * 500000000 } }),
        ["SelectMany_start_of_a_text"] = q => q.Where(o => o.Id < 4).OrderBy(o => o.Id)
            .SelectMany(o => o.Lines, (o, l) => new { o.Id, R = o.Text!.Length < 2 ? null : new Dto { Id = l.V, N = o.Text.Substring(0, o.Text.Length - 2) } }),
        ["Division_by_a_joined_member"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Customer.Rank == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 / o.Customer.Rank } }),
        ["Division_by_a_constant"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = o.Qty / 2 } }),
        ["Own_method_after_and"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty != 0 && IsLarge(10 / o.Qty) }),
        ["Own_method_after_or"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 || IsLarge(10 / o.Qty) }),
        ["Own_method_in_a_conditional"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? 0 : Increment(10 / o.Qty) }),
        ["Own_method_after_coalesce"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Given ?? Increment(10 / o.Qty) }),
        ["SelectMany_own_method_after_and"] = q => q.OrderBy(o => o.Id).SelectMany(o => o.Lines).Select(l => l.V != 0 && IsLarge(10 / l.V)).AsEnumerable().Cast<object?>(),
        ["SelectMany_own_method_in_a_conditional"] = q => q.OrderBy(o => o.Id).SelectMany(o => o.Lines).Select(l => l.V != 0 ? Increment(10 / l.V) : 0)
            .AsEnumerable().Cast<object?>(),
        ["SelectMany_objects"] = q => q.OrderBy(o => o.Id).SelectMany(o => o.Lines, (o, l) => new { o.Id, R = l.V == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 / l.V } }),
        ["Without_a_join"] = q => q.OrderBy(o => o.Id).Select(o => new { R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 / o.Qty } }),
        ["Group"] = q => q.GroupBy(o => o.Qty).Select(g => new { g.Key, R = g.Key == 0 ? new Dto { Id = 0 } : new Dto { Id = g.Sum(o => o.Id) } })
            .AsEnumerable().OrderBy(r => r.Key),
        ["Count_of_a_list_in_a_branch"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = o.Lines.Count } })
    };

    public static TheoryData<string> GuardedCases => [.. Guarded.Keys];

    [Theory, MemberData(nameof(GuardedCases))]
    public void What_a_condition_guards_gives_what_LINQ_to_objects_gives(string name)
    {
        using var db = fixture.Create();
        Assert.Equal(Guarded[name](Fixture.Orders.AsQueryable()).Select(r => r?.ToString()).ToList(), Guarded[name](db.Orders.Where(o => o.Id < 5)).Select(r => r?.ToString()).ToList());
    }

    // `o.Id == 1 ? new Dto { .. } : o.Id == 2 ? new Dto { .. } : ..`
    [Theory]
    [InlineData("comparison")]
    [InlineData("division")]
    [InlineData("text")]
    [InlineData("reference")]
    public void A_long_chain_of_conditions_is_translated_in_time_and_not_nested_too_deeply(string kind)
    {
        var order = Expression.Parameter(typeof(Order), "o");
        Expression<Func<Order, Row>> last = o => new Row { Name = o.Customer!.Name, R = null };
        Expression<Func<Order, Dto>> made = o => new Dto { Id = 1, N = ("abc" + o.Id).Substring(1) };
        Expression<Func<Order, int, bool>> test = kind switch
        {
            "comparison" => (o, i) => o.Id == i,
            "division" => (o, i) => 1000 * o.Id / (o.Big - o.Big + 1000) == i,
            "text" => (o, i) => o.Code.StartsWith("c" + i + "."),
            _ => (o, i) => o.Customer != null && o.Customer.Id == i
        };
        Expression chain = Expression.Constant(null, typeof(Dto));
        for (var i = 120; i > 0; i--)
        {
            chain = Expression.Condition(
                new ReplacingExpressionVisitor(test.Parameters, [order, Expression.Constant(i)]).Visit(test.Body), ReplacingExpressionVisitor.Replace(made.Parameters[0], order, made.Body), chain);
        }

        var row = (MemberInitExpression)ReplacingExpressionVisitor.Replace(last.Parameters[0], order, last.Body);
        var selector = Expression.Lambda<Func<Order, Row>>(
            row.Update(row.NewExpression, [row.Bindings[0], Expression.Bind(typeof(Row).GetProperty(nameof(Row.R))!, chain)]), order);

        using var db = fixture.Create();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(["bc1", "bc2", "bc3", "bc4"], db.Orders.Where(o => o.Id < 5).OrderBy(o => o.Id).Select(selector).ToList().Select(r => r.R!.N));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(30));
    }

    // Order 5 has no customer, no text and no given number. The server makes null of what is computed from them.
    private static readonly Dictionary<string, (string Expected, Func<IQueryable<Order>, IEnumerable<object?>> Query)> Missing = new()
    {
        ["Divisor"] = ("null", q => q.Select(o => new { o.Customer!.Name, R = o.Id == 99 ? null : new Dto { Id = 1, NId = (int?)(10 / (o.Customer.Rank + 1)) } }).AsEnumerable().Select(r => (object?)r.R!.NId)),
        ["Divisor_with_a_fallback"] = ("-1", q => q.Select(o => new { o.Customer!.Name, R = o.Id == 99 ? null : new Dto { Id = (int?)(10 / (o.Customer.Rank + 1)) ?? -1 } }).AsEnumerable().Select(r => (object?)r.R!.Id)),
        ["Dividend"] = ("null", q => q.Select(o => new { o.Customer!.Name, R = o.Id == 99 ? null : new Dto { Id = 1, NId = (int?)(o.Customer.Rank / (o.Qty + 100)) } }).AsEnumerable().Select(r => (object?)r.R!.NId)),
        ["Comparison"] = ("False", q => q.Select(o => new { o.Customer!.Name, R = o.Id == 99 ? null : new Dto { Id = 1, B = 10 / (o.Customer.Rank + 1) > 2 } }).AsEnumerable().Select(r => (object?)r.R!.B)),
        ["Comparison_with_it"] = ("False", q => q.Select(o => new { o.Customer!.Name, R = o.Id == 99 ? null : new Dto { Id = 1, B = 10 / (o.Qty + 100) > o.Customer.Rank } }).AsEnumerable().Select(r => (object?)r.R!.B)),
        ["Length"] = ("null", q => q.Select(o => new { o.Customer!.Name, R = o.Id == 99 ? null : new Dto { Id = 1, NId = (int?)(o.Text!.Length / (o.Qty + 100)) } }).AsEnumerable().Select(r => (object?)r.R!.NId)),
        ["Nullable"] = ("null", q => q.Select(o => new { o.Customer!.Name, R = o.Id == 99 ? null : new Dto { Id = 1, NId = (int?)(o.Given!.Value / (o.Qty + 100)) } }).AsEnumerable().Select(r => (object?)r.R!.NId))
    };

    public static TheoryData<string> MissingCases => [.. Missing.Keys];

    [Theory, MemberData(nameof(MissingCases))]
    public void A_missing_value_behind_a_condition_is_null_as_without_it(string name)
    {
        using var db = fixture.Create();
        var (expected, query) = Missing[name];
        Assert.Equal(expected, query(db.Orders.Where(o => o.Id == 5)).ToList().Single()?.ToString() ?? "null");
    }

    [Fact]
    public void A_division_that_nothing_guards_still_fails()
    {
        using var db = fixture.Create();
        Assert.ThrowsAny<Exception>(() => db.Orders.Select(o => new { o.Customer!.Name, R = new Dto { Id = 10 / o.Qty } }).ToList());
    }

    // The names are "a", "A", "b" and null, and each customer has the same text.
    private static readonly Dictionary<string, (int Count, Func<IQueryable<Customer>, IEnumerable<object?>> Query)> Distincts = new()
    {
        ["ToUpper"] = (3, q => q.Select(c => new Dto { N = c.Name!.ToUpper() }).Distinct()),
        ["ToLower"] = (3, q => q.Select(c => new Dto { N = c.Name!.ToLower() }).Distinct()),
        ["Without_a_change_of_case"] = (4, q => q.Select(c => new Dto { N = c.Name }).Distinct()),
        ["Two_members"] = (4, q => q.Select(c => new Dto { N = c.Name!.ToUpper(), Id = c.Rank }).Distinct()),
        ["Inside_an_anonymous_object"] = (3, q => q.Select(c => new { D = new Dto { N = c.Name!.ToUpper() } }).Distinct()),
        ["Inside_an_object"] = (3, q => q.Select(c => new Outer { D = new Dto { N = c.Name!.ToUpper() } }).Distinct()),
        ["Anonymous"] = (3, q => q.Select(c => new { N = c.Name!.ToUpper() }).Distinct()),
        ["Own_Equals_is_not_asked"] = (3, q => q.Select(c => new AlwaysEqual { N = c.Name!.ToUpper() }).Distinct()),
        ["Own_Equals_is_not_asked_by_the_server_either"] = (4, q => q.Select(c => new AlwaysEqual { N = c.Name }).Distinct()),
        ["Internal_member"] = (4, q => q.Select(c => new WithInternal { N = c.Name!.ToUpper(), Hidden = c.Id }).Distinct()),
        ["Inherited_member_set_by_the_constructor"] = (3, q => q.Select(c => new Derived(c.Name!.ToUpper())).Distinct()),
        ["Inherited_member_set_by_the_query"] = (3, q => q.Select(c => new Derived { N = c.Name!.ToUpper() }).Distinct()),
        ["Owned_type"] = (3, q => q.Select(c => new Home { City = c.Name!.ToUpper() }).Distinct()),
        ["Own_Equals_where_a_parameter_has_another_name"] = (1, q => q.Select(c => new AlwaysEqual(c.Name!.ToUpper())).Distinct()),
        ["Computed_members_are_not_read"] = (3, q => q.Select(c => new WithComputed { N = c.Name!.ToUpper() }).Distinct()),
        ["Record_with_computed_members"] = (3, q => q.Select(c => new RecordWithComputed { N = c.Name!.ToUpper() }).Distinct()),
        ["Type_of_the_framework"] = (3, q => q.Select(c => new { N = c.Name!.ToUpper(), U = new Uri("rel", UriKind.Relative) }).Distinct()),
        ["Inside_a_struct"] = (3, q => q.Select(c => new Holder { D = new Dto { N = c.Name!.ToUpper() } }).Distinct().AsEnumerable().Cast<object?>().AsQueryable()),
        ["Field"] = (3, q => q.Select(c => new WithField { N = c.Name!.ToUpper() }).Distinct())
    };

    public static TheoryData<string> DistinctCases => [.. Distincts.Keys];

    [Theory, MemberData(nameof(DistinctCases))]
    public async Task Distinct_compares_the_members_of_made_objects(string name)
    {
        await using var db = fixture.Create();
        var (count, query) = Distincts[name];
        var rows = query(db.Customers);
        Assert.Equal(count, rows.ToList().Count);
        if (rows is IAsyncEnumerable<object?> queryable)
        {
            Assert.Equal(count, await queryable.CountAsync(TestContext.Current.CancellationToken));
        }
    }

    // Compared by reference, equal ones would be repeated.
    private static readonly Dictionary<string, Func<IQueryable<Customer>, IEnumerable<object?>>> Incomparable = new()
    {
        ["Parameter_with_another_name"] = q => q.Select(c => new OtherName(c.Name!.ToUpper())).Distinct(),
        ["Parameter_with_another_name_inside_an_object"] = q => q.Select(c => new { O = new OtherName(c.Name!.ToUpper()) }).Distinct(),
        ["Member_without_a_getter"] = q => q.Select(c => new WithoutGetter { N = c.Name!.ToUpper(), Hidden = 1 }).Distinct(),
        ["Made_and_stored_object_of_one_type"] = q => q.Select(c => new { H = new Home { City = c.Name!.ToUpper() }, c.Home }).Distinct()
    };

    public static TheoryData<string> IncomparableCases => [.. Incomparable.Keys];

    [Theory, MemberData(nameof(IncomparableCases))]
    public void Distinct_of_objects_that_cannot_be_compared_is_refused(string name)
    {
        using var db = fixture.Create();
        var exception = Assert.ThrowsAny<InvalidOperationException>(() => Incomparable[name](db.Customers).ToList());
        Assert.Contains("could not be translated", exception.Message);
        if (name == "Parameter_with_another_name")
            Assert.Contains("'Distinct' can't compare the objects of type 'OtherName'", exception.Message);
    }

    // A stored object beside a value that the client makes. The client would compare it by reference, or a made one of its type by too few members.
    private static readonly Dictionary<string, Func<Db, IEnumerable<object?>>> Stored = new()
    {
        ["Owned"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), p.Home }).Distinct(),
        ["Owned_in_a_class"] = db => db.People.Select(p => new Box { U = p.Name.ToUpper(), Home = p.Home }).Distinct(),
        ["Owned_in_a_nested_object"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), I = new { p.Home } }).Distinct(),
        ["Owned_in_a_conditional"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), H = p.Id > 0 ? p.Home : null }).Distinct(),
        ["Owned_list"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), p.Homes }).Distinct(),
        ["Owned_list_with_ToList"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), L = p.Homes.ToList() }).Distinct(),
        ["First_of_an_owned_list"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), F = p.Homes.First() }).Distinct(),
        ["Element_of_SelectMany"] = db => db.People.SelectMany(p => p.Homes, (p, h) => new { U = p.Name.ToUpper(), h }).Distinct(),
        ["Complex"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), p.Size }).Distinct(),
        ["Entity"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), p }).Distinct(),
        ["Reference"] = db => db.Orders.Select(o => new { U = o.Code.ToUpper(), o.Customer }).Distinct(),
        ["Reference_in_a_class"] = db => db.Orders.Select(o => new Box { U = o.Code.ToUpper(), Customer = o.Customer }).Distinct(),
        ["Owned_of_a_reference"] = db => db.Orders.Select(o => new { U = o.Code.ToUpper(), o.Customer!.Home }).Distinct(),
        ["Made_beside_owned"] = db => db.People.Select(p => new { M = new Home { City = p.Name.ToUpper() }, p.Home }).Distinct(),
        ["Made_beside_an_owned_list"] = db => db.People.Select(p => new { M = new Home { City = p.Name.ToUpper() }, p.Homes }).Distinct(),
        ["Made_beside_an_owned_list_with_ToList"] = db => db.People.Select(p => new { M = new Home { City = p.Name.ToUpper() }, L = p.Homes.ToList() }).Distinct(),
        ["Made_beside_the_entity"] = db => db.People.Select(p => new { M = new Home { City = p.Name.ToUpper() }, p }).Distinct(),
        ["Made_beside_an_element_of_SelectMany"] = db => db.People.SelectMany(p => p.Homes, (p, h) => new { M = new Home { City = p.Name.ToUpper() }, h }).Distinct(),
        ["Made_or_owned"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), H = p.Id > 9 ? new Home { City = p.Home!.City } : p.Home }).Distinct(),
        ["Made_beside_complex"] = db => db.People.Select(p => new { U = p.Name.ToUpper(), M = new Size { Width = p.Size.Width }, p.Size }).Distinct()
    };

    public static TheoryData<string, bool> StoredCases
    {
        get
        {
            var cases = new TheoryData<string, bool>();
            foreach (var name in Stored.Keys)
            {
                cases.Add(name, false);
                cases.Add(name, true);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(StoredCases))]
    public void Distinct_with_a_stored_object_that_the_client_would_compare_is_refused(string name, bool tracking)
    {
        using var db = fixture.Create();
        db.ChangeTracker.QueryTrackingBehavior = tracking ? QueryTrackingBehavior.TrackAll : QueryTrackingBehavior.NoTracking;
        var exception = Assert.ThrowsAny<Exception>(() => Stored[name](db).ToList());
        Assert.Contains(name.Contains("omplex", StringComparison.Ordinal) ? "whole complex value cannot be the operand of 'Distinct'" : "could not be translated", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_entity_that_coalesce_leaves_out_is_not_tracked(bool inObject)
    {
        using var db = fixture.Create();
        var query = db.Employees.OrderBy(e => e.Id);
        var result = inObject ? query.Select(e => new { E = e.Manager ?? e }).ToList().Select(r => r.E).ToList() : query.Select(e => e.Manager ?? e).ToList();

        Assert.Equal([1, 1], result.Select(e => e.Id));
        Assert.Same(result[0], result[1]);
        Assert.Equal(["Employee 1"], Tracked(db));
        Assert.Empty(result[0].Reports);
    }

    [Fact]
    public void An_entity_in_a_branch_that_is_not_taken_is_not_tracked()
    {
        using (var db = fixture.Create())
        {
            Assert.Equal([1, 1], db.Employees.OrderBy(e => e.Id).Select(e => e.Id == 2 ? e.Manager! : e).ToList().Select(e => e.Id));
            Assert.Equal(["Employee 1"], Tracked(db));
        }

        using (var db = fixture.Create())
        {
            _ = db.Orders.OrderBy(o => o.Id).Select(o => new { o.Id, C = o.Id > 3 ? o.Customer : null }).ToList();
            Assert.Equal(["Customer 4"], Tracked(db));
        }
    }

    [Fact]
    public void An_entity_that_is_also_taken_without_a_condition_is_tracked()
    {
        using var db = fixture.Create();
        var result = db.Employees.OrderBy(e => e.Id).Select(e => new { e, M = e.Manager ?? e }).ToList();
        Assert.Equal([1, 1], result.Select(r => r.M.Id));
        Assert.Equal(["Employee 1", "Employee 2"], Tracked(db));
        Assert.Same(result[0].e, result[1].M);
    }

    [Fact]
    public void Entities_that_are_always_taken_are_still_read_off_the_cursor()
    {
        using var db = fixture.Create();
        Assert.Multiple(
            () => AssertStreams(true, db.Orders.Select(o => new { o, o.Qty })),
            () => AssertStreams(true, db.Orders.Select(o => new { o, o.Customer })),
            () => AssertStreams(true, db.Orders.Select(o => new { o, Name = o.Customer == null ? null : o.Customer.Name })),
            () => AssertStreams(true, db.Orders.Select(o => new { o, R = o.Qty == 0 ? 0 : 1 })),
            () => AssertStreams(true, db.Employees.AsNoTracking().Select(e => e.Manager ?? e)),
            () => AssertStreams(false, db.Employees.Select(e => e.Manager ?? e)));
    }

    private static void AssertStreams<T>(bool expected, IQueryable<T> query)
    {
        using var enumerator = query.GetEnumerator();
        var rowType = enumerator.GetType().GetGenericArguments()[0];
        Assert.True(MongoProjectedRowState.IsRowType(rowType) == expected, $"{query.Expression}: {rowType}");
    }

    private static IEnumerable<string> Tracked(DbContext db)
        => db.ChangeTracker.Entries().Where(e => !e.Metadata.IsOwned()).Select(e => e.Metadata.ClrType.Name + " " + e.Property("Id").CurrentValue).Order();

    private static bool IsLarge(int value)
        => value > 3;

    private static int Increment(int value)
        => value + 1;

    public class Dto
    {
        public int Id { get; set; }
        public double V { get; set; }
        public string? N { get; set; }
        public bool B { get; set; }
        public int? NId { get; set; }

        public override string ToString()
            => FormattableString.Invariant($"{Id} {V:R} {N} {B} {NId}");
    }

    public class Row
    {
        public string? Name { get; set; }
        public Dto? R { get; set; }
    }

    public class Outer
    {
        public Dto? D { get; set; }
    }

    public class WithField
    {
        public string? N;
    }

    public class WithInternal
    {
        public string? N { get; set; }
        internal int Hidden { get; set; }
    }

    public class WithoutGetter
    {
        private int _hidden;
        public string? N { get; set; }
        public int Hidden { set => _hidden = value; }

        public override string ToString()
            => N + _hidden;
    }

    public class OtherName(string? name)
    {
        public string? N { get; } = name;
    }

    public class Base
    {
        public string? N { get; set; }
    }

    public class Derived : Base
    {
        public Derived()
        {
        }

        public Derived(string? n)
            => N = n;
    }

    public class Home
    {
        public string? City { get; set; }
        public string? Street { get; set; }
    }

    public class Size
    {
        public int Width { get; set; }
        public int Height { get; set; }
    }

    public class Box
    {
        public string? U { get; set; }
        public Home? Home { get; set; }
        public Customer? Customer { get; set; }
    }

    public class Person
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Home? Home { get; set; }
        public List<Home> Homes { get; set; } = [];
        public Size Size { get; set; } = new();
    }

    public class WithComputed
    {
        public string? N { get; set; }
        public WithComputed Self => this;
        public object Fresh => new();
        public int Throws => throw new InvalidOperationException();
    }

    public record RecordWithComputed
    {
        public string? N { get; set; }
        public List<char> Chars => [.. N ?? ""];
    }

    public struct Holder
    {
        public Dto? D { get; set; }
    }

    public class AlwaysEqual
    {
        public AlwaysEqual()
        {
        }

        public AlwaysEqual(string? name)
            => N = name;

        public string? N { get; set; }

        public override bool Equals(object? obj)
            => obj is AlwaysEqual;

        public override int GetHashCode()
            => 1;
    }

    public class Customer
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Rank { get; set; }
        public bool Active { get; set; }
        public Home? Home { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public int Qty { get; set; }
        public int? Given { get; set; }
        public string? Text { get; set; }
        public string Code { get; set; } = "";
        public long Big { get; set; }
        public double Dbl { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public double Small { get; set; } = 0.00001;
        public int V { get; set; }
    }

    public class Employee
    {
        public int Id { get; set; }
        public int? ManagerId { get; set; }
        public Employee? Manager { get; set; }
        public List<Employee> Reports { get; set; } = [];
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;
        public DbSet<Employee> Employees { get; set; } = null!;
        public DbSet<Person> People { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>().OwnsOne(c => c.Home);
            modelBuilder.Entity<Person>(b =>
            {
                b.OwnsOne(p => p.Home);
                b.OwnsMany(p => p.Homes);
                b.ComplexProperty(p => p.Size);
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.OwnsMany(o => o.Lines);
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<Employee>().HasOne(e => e.Manager).WithMany(e => e.Reports).HasForeignKey(e => e.ManagerId);
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Order> Orders =>
        [
            New(1, 5, "a", 1, null, 2, 0), New(2, 0, "A", 0, 7), New(3, -4, "b", 2, null, 5), New(4, 3, null, 3, 8, 0)
        ];

        private static Order New(int id, int qty, string? name, int rank, int? given, params int[] lines)
            => new()
            {
                Id = id, Qty = qty, Code = $"c{id}.", Given = given, Text = name == null ? null : new string(name[0], qty * qty / 5), Big = id == 2 ? long.MaxValue : id,
                Dbl = id == 3 ? double.PositiveInfinity : id, CustomerId = id, Customer = new() { Id = id, Name = name, Rank = rank, Active = id != 3, Home = new() { City = "c" } }, Lines = lines.Select(v => new Line { V = v }).ToList()
            };

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create();
            db.AddRange(Orders);
            db.Add(new Order { Id = 5, Qty = 1, CustomerId = 99 });
            db.AddRange(new Employee { Id = 1 }, new Employee { Id = 2, ManagerId = 1 });
            await db.SaveChangesAsync();
        }

        public Db Create()
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
    }
}
