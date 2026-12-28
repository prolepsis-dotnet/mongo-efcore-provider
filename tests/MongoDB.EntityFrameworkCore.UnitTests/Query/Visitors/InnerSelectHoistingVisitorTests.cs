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
using MongoDB.EntityFrameworkCore.Query.Visitors;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.Visitors;

public class InnerSelectHoistingVisitorTests
{
    private sealed record Item(string Name, int Price);

    private sealed record Owner(string Name, List<Item> Items);

    private static readonly IQueryable<Owner> Owners = new List<Owner>
    {
        new("Ann", [new("Widget", 9), new("Gadget", 19)]), new("Bob", [new("Widget", 2)]), new("Cid", [])
    }.AsQueryable();

    [Fact]
    public void Moves_the_select_to_the_result_selector()
        => AssertHoisted(Owners.SelectMany(o => o.Items.Select(i => new { o.Name, Item = i.Name })));

    [Fact]
    public void Moves_a_select_of_a_value()
        => AssertHoisted(Owners.SelectMany(o => o.Items.Select(i => i.Price * 2)));

    [Fact]
    public void Moves_a_select_over_a_queryable()
        => AssertHoisted(Owners.SelectMany(o => o.Items.AsQueryable().Select(i => new { o.Name, i.Price })));

    [Fact]
    public void Moves_a_select_that_is_made_a_queryable()
        => AssertHoisted(Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price }).AsQueryable()));

    [Fact]
    public void Moves_several_selects()
        => AssertHoisted(Owners.SelectMany(o => o.Items.Select(i => new { i.Name, i.Price }).Select(x => new { o.Name, x.Price })));

    [Fact]
    public void Turns_a_filter_after_the_select_into_one_of_the_elements()
        => AssertHoisted(Owners.SelectMany(o => o.Items.Where(i => i.Price > 1).Select(i => new { o.Name, i.Price }).Where(x => x.Price > 5)));

    [Fact]
    public void Keeps_a_result_selector_that_reads_the_row_more_than_once()
        => AssertHoisted(
            Owners.SelectMany(o => o.Items.Select(i => new { i.Name, i.Price }), (o, x) => new { o.Name, Item = x.Name, x.Price, Twice = x.Price * 2 }));

    [Fact]
    public void Keeps_the_operators_around_it()
        => AssertHoisted(
            Owners.Where(o => o.Name != "Bob").SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).OrderBy(x => x.Price).Take(1));

    [Fact]
    public void Moves_the_selects_of_a_nested_SelectMany()
        => AssertHoisted(Owners.SelectMany(o => Owners.SelectMany(p => p.Items.Select(i => new { o.Name, i.Price }))));

    [Fact]
    public void Leaves_other_forms_alone()
    {
        AssertUnchanged(Owners.SelectMany(o => o.Items));
        AssertUnchanged(Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }));
        AssertUnchanged(Owners.SelectMany(o => o.Items.Select((i, n) => new { i.Name, n })));
        AssertUnchanged(Owners.SelectMany(o => o.Items.Select(i => i.Name).Distinct()));
        AssertUnchanged(Owners.SelectMany(o => o.Items.Select(i => i.Name).DefaultIfEmpty()));
        AssertUnchanged(Owners.SelectMany(o => o.Items.Select(i => i.Name).Take(1)));
        AssertUnchanged(Owners.SelectMany((o, n) => o.Items.Select(i => new { i.Name, n })));
    }

    private static void AssertHoisted<T>(IQueryable<T> query)
    {
        var hoisted = InnerSelectHoistingVisitor.Hoist(query.Expression);

        Assert.False(InnerSelectFinder.Finds(hoisted));
        Assert.Equal(query.ToList(), Owners.Provider.CreateQuery<T>(hoisted).ToList());
    }

    private static void AssertUnchanged<T>(IQueryable<T> query)
        => Assert.Same(query.Expression, InnerSelectHoistingVisitor.Hoist(query.Expression));

    // A Select over the elements, which the collection selectors of these queries have and a hoisted one doesn't.
    private sealed class InnerSelectFinder : ExpressionVisitor
    {
        private bool _found;

        public static bool Finds(Expression query)
        {
            var finder = new InnerSelectFinder();
            finder.Visit(query);
            return finder._found;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            _found |= node.Method.Name == nameof(Enumerable.Select) && node.Method.GetGenericArguments()[0] == typeof(Item);
            return base.VisitMethodCall(node);
        }
    }
}
