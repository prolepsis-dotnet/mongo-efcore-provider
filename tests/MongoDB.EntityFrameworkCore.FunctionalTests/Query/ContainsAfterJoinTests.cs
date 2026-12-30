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
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Contains</c> over one value of the rows of a join: <c>Orders.Select(o => o.Customer.Name).Contains("Ann")</c>. The value can be one of any of the joined
/// entities, and the joins can leave out rows, so it has to be looked for after them, and after paging. The entities share the names of their members.
/// </summary>
public class ContainsAfterJoinTests(ContainsAfterJoinTests.Fixture fixture) : IClassFixture<ContainsAfterJoinTests.Fixture>
{
    // Queries that return a customer, or none.
    private static readonly Dictionary<string, Func<Source, IQueryable<Customer?>>> Customers = new()
    {
        ["reference"] = s => s.Orders.Select(o => o.Customer),
        ["reference, filtered by the order"] = s => s.Orders.Where(o => o.Rank > 1).Select(o => o.Customer),
        ["reference, filtered by it"] = s => s.Orders.Where(o => o.Customer != null && o.Customer.Rank > 1).Select(o => o.Customer),
        ["reference, paged"] = s => s.Orders.OrderBy(o => o.Id).Take(2).Select(o => o.Customer),
        ["reference, then paged"] = s => s.Orders.OrderBy(o => o.Id).Select(o => o.Customer).Take(2),
        ["reference, skipped"] = s => s.Orders.OrderBy(o => o.Id).Skip(2).Select(o => o.Customer),
        ["required reference"] = s => s.Orders.Select(o => o.Payer),
        ["required reference, paged"] = s => s.Orders.OrderByDescending(o => o.Id).Take(2).Select(o => o.Payer),
        ["join"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => c),
        ["join on a key that can be missing"] = s => s.Orders.Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => c),
        ["join, sorted and paged"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => c).OrderBy(c => c.Id).Take(2),
        ["join, filtered"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => new { o, c }).Where(r => r.o.Rank < r.c.Rank).Select(r => r.c),
        ["two joins"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => o).Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => c),
        ["left join"] = s => from o in s.Orders join c in s.Customers on o.CustomerId equals (int?)c.Id into cs from c in cs.DefaultIfEmpty() select c,
        ["left join, filtered"] = s => from o in s.Orders join c in s.Customers on o.CustomerId equals (int?)c.Id into cs from c in cs.DefaultIfEmpty() where o.Rank > 1 select c,
        ["reference of a joined entity"] = s => s.Orders.Select(o => o.Payer.Sponsor)
    };

    // Queries that return an order, after joins that leave out or repeat some.
    private static readonly Dictionary<string, Func<Source, IQueryable<Order>>> Orders = new()
    {
        ["no join"] = s => s.Orders,
        ["join"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => o),
        ["join on a key that can be missing"] = s => s.Orders.Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o),
        ["join, sorted and paged"] = s => s.Orders.Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o).OrderBy(o => o.Id).Take(2),
        ["join, skipped"] = s => s.Orders.Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o).OrderBy(o => o.Id).Skip(1),
        ["paged, joined"] = s => s.Orders.OrderBy(o => o.Id).Take(3).Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o),
        ["join that repeats"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.SponsorId, (o, c) => o).OrderBy(o => o.Id).Take(2),
        ["filtered by a reference"] = s => s.Orders.Where(o => o.Payer.Rank > 1),
        ["filtered by a reference, paged"] = s => s.Orders.Where(o => o.Payer.Rank > 1).OrderBy(o => o.Id).Take(1),
        ["sorted by a reference, paged"] = s => s.Orders.OrderBy(o => o.Payer.Name).ThenBy(o => o.Id).Take(2),
        ["left join"] = s => from o in s.Orders join c in s.Customers on o.CustomerId equals (int?)c.Id into cs from c in cs.DefaultIfEmpty() select o,
        ["two joins"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => o).Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o)
    };

    // A customer that is not there throws in LINQ to objects, so the second query says what EF Core's null propagation gives.
    private static readonly Dictionary<string, (Func<IQueryable<Customer?>, bool> Query, Func<IEnumerable<Customer?>, bool> Objects)> CustomerValues = new()
    {
        ["text"] = (q => q.Select(c => c!.Name).Contains("Ann"), q => q.Any(c => c?.Name == "Ann")),
        ["text of another"] = (q => q.Select(c => c!.Name).Contains("Bob"), q => q.Any(c => c?.Name == "Bob")),
        ["text of an order"] = (q => q.Select(c => c!.Name).Contains("o1"), q => q.Any(c => c?.Name == "o1")),
        ["captured text"] = (q => q.Select(c => c!.Name).Contains(Wanted), q => q.Any(c => c?.Name == Wanted)),
        ["null"] = (q => q.Select(c => c!.Nick).Contains(null), q => q.Any(c => c?.Nick == null)),
        ["captured null"] = (q => q.Select(c => c!.Nick).Contains(Nothing), q => q.Any(c => c?.Nick == null)),
        ["nullable text"] = (q => q.Select(c => c!.Nick).Contains("Cy"), q => q.Any(c => c?.Nick == "Cy")),
        ["number"] = (q => q.Select(c => c!.Rank).Contains(3), q => q.Any(c => c?.Rank == 3)),
        ["number, the default"] = (q => q.Select(c => c!.Rank).Contains(0), q => q.Any(c => c?.Rank == 0)),
        ["nullable number"] = (q => q.Select(c => c!.Score).Contains(7), q => q.Any(c => c?.Score == 7)),
        ["nullable number, null"] = (q => q.Select(c => c!.Score).Contains(null), q => q.Any(c => c?.Score == null)),
        ["key"] = (q => q.Select(c => c!.Id).Contains(2), q => q.Any(c => c?.Id == 2)),
        ["bool"] = (q => q.Select(c => c!.Vip).Contains(true), q => q.Any(c => c?.Vip == true)),
        ["bool, false"] = (q => q.Select(c => c!.Vip).Contains(false), q => q.Any(c => c?.Vip == false)),
        ["converted"] = (q => q.Select(c => c!.Level).Contains(Level.High), q => q.Any(c => c?.Level == Level.High)),
        ["converted, captured"] = (q => q.Select(c => c!.Level).Contains(WantedLevel), q => q.Any(c => c?.Level == WantedLevel)),
        ["date"] = (q => q.Select(c => c!.Joined).Contains(new DateTime(2024, 2, 1, 0, 0, 0, DateTimeKind.Utc)), q => q.Any(c => c?.Joined == new DateTime(2024, 2, 1))),
        ["date with another offset"] = (q => q.Select(c => c!.Seen).Contains(SecondOfMarch), q => q.Any(c => c?.Seen == SecondOfMarch)),
        ["date with an offset, none"] = (q => q.Select(c => c!.Seen).Contains(SecondOfMarch.AddTicks(1)), q => q.Any(c => c?.Seen == SecondOfMarch.AddTicks(1))),
        ["date with an offset, null"] = (q => q.Select(c => c!.Seen).Contains(null), q => q.Any(c => c?.Seen == null)),
        ["date with an offset, captured null"] = (q => q.Select(c => c!.Seen).Contains(NoDate), q => q.Any(c => c?.Seen == null)),
        ["owned"] = (q => q.Select(c => c!.Home!.City).Contains("Oslo"), q => q.Any(c => c?.Home?.City == "Oslo")),
        ["owned, null"] = (q => q.Select(c => c!.Home!.City).Contains(null), q => q.Any(c => c?.Home?.City == null)),
        ["computed text"] = (q => q.Select(c => c!.Name + "!").Contains("Ann!"), q => q.Any(c => c?.Name + "!" == "Ann!")),
        ["computed number"] = (q => q.Select(c => c!.Rank * 2).Contains(6), q => q.Any(c => c?.Rank * 2 == 6)),
        ["Distinct"] = (q => q.Select(c => c!.Name).Distinct().Contains("Ann"), q => q.Any(c => c?.Name == "Ann")),
        ["Distinct, null"] = (q => q.Select(c => c!.Nick).Distinct().Contains(null), q => q.Any(c => c?.Nick == null))
    };

    private static readonly Dictionary<string, Func<IQueryable<Order>, bool>> OrderValues = new()
    {
        ["text"] = q => q.Select(o => o.Name).Contains("o1"),
        ["text of the last"] = q => q.Select(o => o.Name).Contains("o4"),
        ["text of a customer"] = q => q.Select(o => o.Name).Contains("Ann"),
        ["captured text"] = q => q.Select(o => o.Name).Contains(WantedOrder),
        ["nullable text"] = q => q.Select(o => o.Coupon).Contains("SAVE"),
        ["null"] = q => q.Select(o => o.Coupon).Contains(null),
        ["captured null"] = q => q.Select(o => o.Coupon).Contains(Nothing),
        ["number"] = q => q.Select(o => o.Rank).Contains(2),
        ["cast"] = q => q.Select(o => (long)o.Rank).Contains(2L),
        ["cast, too large for the member"] = q => q.Select(o => (long)o.Rank).Contains(4294967298L),
        ["cast, captured"] = q => q.Select(o => (long)o.Rank).Contains(TooLarge),
        ["cast to a double"] = q => q.Select(o => (double)o.Rank).Contains(2.0),
        ["cast to a double, a fraction"] = q => q.Select(o => (double)o.Rank).Contains(2.5),
        ["cast to a decimal"] = q => q.Select(o => (decimal)o.Rank).Contains(2m),
        ["cast to a decimal, a fraction"] = q => q.Select(o => (decimal)o.Rank).Contains(2.5m),
        ["cast to a nullable"] = q => q.Select(o => (int?)o.Rank).Contains(2),
        ["cast to a nullable, null"] = q => q.Select(o => (int?)o.Rank).Contains(null),
        ["cast to a wider nullable"] = q => q.Select(o => (long?)o.Rank).Contains(2L),
        ["cast to a wider nullable, null"] = q => q.Select(o => (long?)o.Rank).Contains(null),
        ["foreign key, null"] = q => q.Select(o => o.CustomerId).Contains(null),
        ["key"] = q => q.Select(o => o.Id).Contains(3),
        ["converted"] = q => q.Select(o => o.Level).Contains(Level.High),
        ["computed"] = q => q.Select(o => o.Rank + 1).Contains(3),
        ["time"] = q => q.Select(o => o.Took).Contains(TimeSpan.FromMinutes(20)),
        ["time of the last"] = q => q.Select(o => o.Took).Contains(TimeSpan.FromMinutes(40)),
        ["Guid"] = q => q.Select(o => o.Token).Contains(new Guid(2, 0, 0, new byte[8])),
        ["day"] = q => q.Select(o => o.Due).Contains(new DateOnly(2024, 3, 1)),
        ["date with an offset"] = q => q.Select(o => o.Sent).Contains(new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero)),
        ["date with another offset"] = q => q.Select(o => o.Sent).Contains(new DateTimeOffset(2024, 2, 1, 2, 0, 0, TimeSpan.FromHours(2))),
        ["date with another offset, the same clock time"] = q => q.Select(o => o.Sent).Contains(new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.FromHours(2))),
        ["Distinct"] = q => q.Select(o => o.Coupon).Distinct().Contains("SAVE"),
        ["values paged"] = q => q.OrderBy(o => o.Id).Select(o => o.Name).Take(1).Contains("o2")
    };

    // The orders of a customer are joined for the value itself, so it has to be compared after that.
    private static readonly Dictionary<string, Func<Source, bool>> CollectionValues = new()
    {
        ["count"] = s => s.Customers.Select(c => c.Orders.Count).Contains(1),
        ["count, zero"] = s => s.Customers.Select(c => c.Orders.Count).Contains(0),
        ["count, none"] = s => s.Customers.Select(c => c.Orders.Count).Contains(2),
        ["count, not zero"] = s => s.Customers.Where(c => c.Rank > 0).Select(c => c.Orders.Count).Contains(0),
        ["count with a condition"] = s => s.Customers.Select(c => c.Orders.Count(o => o.Rank > 1)).Contains(1),
        ["count, paged"] = s => s.Customers.OrderByDescending(c => c.Id).Take(2).Select(c => c.Orders.Count).Contains(1),
        ["count, paged, none"] = s => s.Customers.OrderByDescending(c => c.Id).Take(1).Select(c => c.Orders.Count).Contains(1),
        ["count, then paged"] = s => s.Customers.OrderByDescending(c => c.Id).Select(c => c.Orders.Count).Take(2).Contains(1),
        ["count, then paged, none"] = s => s.Customers.OrderByDescending(c => c.Id).Select(c => c.Orders.Count).Take(1).Contains(1),
        ["count after a Concat"] = s => s.Customers.Where(c => c.Id == 4).Concat(s.Customers.Where(c => c.Id == 1)).Select(c => c.Orders.Count).Contains(1),
        ["count after a Concat, none"] = s => s.Customers.Where(c => c.Id == 4).Concat(s.Customers.Where(c => c.Id == 4)).Select(c => c.Orders.Count).Contains(1),
        ["count of a GroupJoin"] = s => s.Customers.GroupJoin(s.Orders, c => (int?)c.Id, o => o.CustomerId, (c, os) => os.Count()).Contains(1),
        ["sum"] = s => s.Customers.Select(c => c.Orders.Sum(o => o.Rank)).Contains(5),
        ["sum, none"] = s => s.Customers.Select(c => c.Orders.Sum(o => o.Rank)).Contains(6),
        ["greatest"] = s => s.Customers.Select(c => c.Orders.Max(o => (int?)o.Rank)).Contains(5),
        ["greatest, null"] = s => s.Customers.Select(c => c.Orders.Max(o => (int?)o.Rank)).Contains(null),
        ["greatest, not null"] = s => s.Customers.Where(c => c.Rank > 0).Select(c => c.Orders.Max(o => (int?)o.Rank)).Contains(null),
        ["least"] = s => s.Customers.Select(c => c.Orders.Min(o => (int?)o.Rank)).Contains(2),
        ["average"] = s => s.Customers.Select(c => c.Orders.Average(o => (double?)o.Rank)).Contains(5.0),
        ["computed from a count"] = s => s.Customers.Select(c => c.Orders.Count + 1).Contains(2),
        ["computed from a count, none"] = s => s.Customers.Select(c => c.Orders.Count + 1).Contains(3),
        ["computed from a count, captured"] = s => s.Customers.Select(c => c.Orders.Count + 1).Contains(Two),
        ["computed from a count and a member"] = s => s.Customers.Select(c => c.Orders.Count + c.Rank).Contains(4),
        ["computed from a count and a member, none"] = s => s.Customers.Select(c => c.Orders.Count + c.Rank).Contains(1),
        ["computed text"] = s => s.Customers.Select(c => c.Name + c.Orders.Count).Contains("Dee0"),
        ["condition on a count"] = s => s.Customers.Select(c => c.Orders.Count > 0 ? c.Nick : "none").Contains("none"),
        ["condition on a count, null"] = s => s.Customers.Select(c => c.Orders.Count > 0 ? c.Nick : "none").Contains(null),
        ["condition on a count, captured null"] = s => s.Customers.Select(c => c.Orders.Count > 0 ? c.Nick : "none").Contains(Nothing),
        ["condition on a count, not null"] = s => s.Customers.Select(c => c.Orders.Count > 0 ? c.Name : "none").Contains(null),
        ["not a number"] = s => s.Customers.Select(c => c.Orders.Count > 0 ? double.NaN : 1.0).Contains(double.NaN),
        ["any, true"] = s => s.Customers.Select(c => c.Orders.Any()).Contains(true),
        ["any, false"] = s => s.Customers.Select(c => c.Orders.Any()).Contains(false),
        ["any, not false"] = s => s.Customers.Where(c => c.Rank > 0).Select(c => c.Orders.Any()).Contains(false),
        ["any with a condition"] = s => s.Customers.Select(c => c.Orders.Any(o => o.Rank > 100)).Contains(true),
        ["name of the first"] = s => s.Customers.Select(c => c.Orders.OrderBy(o => o.Id).Select(o => o.Name).FirstOrDefault()).Contains("o2"),
        ["name of the first, null"] = s => s.Customers.Select(c => c.Orders.OrderBy(o => o.Id).Select(o => o.Name).FirstOrDefault()).Contains(null),
        ["count, filtered by it"] = s => s.Customers.Where(c => c.Orders.Count > 0).Select(c => c.Orders.Count).Contains(1),
        ["count, filtered by it, none"] = s => s.Customers.Where(c => c.Orders.Count > 0).Select(c => c.Orders.Count).Contains(0),
        ["count, sorted by it"] = s => s.Customers.OrderBy(c => c.Orders.Count).Take(1).Select(c => c.Orders.Count).Contains(0),
        ["count, sorted by it, none"] = s => s.Customers.OrderBy(c => c.Orders.Count).Take(1).Select(c => c.Orders.Count).Contains(1),
        ["count, then filtered"] = s => s.Customers.Select(c => c.Orders.Count).Where(n => n > 0).Contains(0),
        ["count, then sorted"] = s => s.Customers.Select(c => c.Orders.Count).OrderBy(n => n).Take(1).Contains(1),
        ["member of a row with a count"] = s => s.Customers.Select(c => new { c.Name, N = c.Orders.Count + 1 }).Where(r => r.Name != "Dee").Select(r => r.N).Contains(1),
        ["computed from a count, Distinct"] = s => s.Customers.Select(c => c.Orders.Count + 1).Distinct().Contains(2),
        ["computed from a count, Distinct, none"] = s => s.Customers.Select(c => c.Orders.Count + 1).Distinct().Contains(3),
        ["computed from a count after a Concat"] = s => s.Customers.Where(c => c.Id == 4).Concat(s.Customers.Where(c => c.Id == 1)).Select(c => c.Orders.Count + 1).Contains(2),
        ["computed from a GroupJoin"] = s => s.Customers.GroupJoin(s.Orders, c => (int?)c.Id, o => o.CustomerId, (c, os) => os.Count() + 1).Contains(2),
        ["count after a reference and Distinct"] = s => s.Customers.Where(c => c.Sponsor != null && c.Sponsor.Rank > 1).Distinct().Select(c => c.Orders.Count).Contains(1),
        ["count after a reference and Distinct, none"] = s => s.Customers.Where(c => c.Sponsor != null && c.Sponsor.Rank > 1).Distinct().Select(c => c.Orders.Count).Contains(0),
        ["computed from a count after Distinct"] = s => s.Customers.Distinct().Select(c => c.Orders.Count + 1).Contains(2),
        ["member beside a count"] = s => s.Customers.Where(c => c.Sponsor != null && c.Sponsor.Rank > 1).Distinct().Select(c => new { c.Name, N = c.Orders.Count }).Select(r => r.Name).Contains("Bob"),
        ["member beside a count, a date"] = s => s.Customers.Select(c => new { c.Seen, N = c.Orders.Count }).Select(r => r.Seen).Contains(SecondOfMarch),
        ["computed from an owned list"] = s => s.Orders.Select(o => o.Lines.Count + 1).Contains(3),
        ["computed from an owned list, none"] = s => s.Orders.Select(o => o.Lines.Count + 1).Contains(4)
    };

    // Queries that return a line of an order with the order and a customer.
    private static readonly Dictionary<string, Func<Source, IQueryable<LineRow>>> Lines = new()
    {
        ["joined by the order"] = s => s.Orders.SelectMany(o => o.Lines, (o, l) => new { o, l })
            .Join(s.Customers, r => r.o.CustomerId, c => (int?)c.Id, (r, c) => new LineRow { Order = r.o, Line = r.l, Customer = c }),
        ["joined by the line"] = s => s.Orders.SelectMany(o => o.Lines, (o, l) => new { o, l })
            .Join(s.Customers, r => r.l.BuyerId, c => c.Id, (r, c) => new LineRow { Order = r.o, Line = r.l, Customer = c }),
        ["paged, joined"] = s => s.Orders.SelectMany(o => o.Lines, (o, l) => new { o, l }).OrderBy(r => r.l.Rank).Take(2)
            .Join(s.Customers, r => r.l.BuyerId, c => c.Id, (r, c) => new LineRow { Order = r.o, Line = r.l, Customer = c }),
        ["joined, paged"] = s => s.Orders.SelectMany(o => o.Lines, (o, l) => new { o, l })
            .Join(s.Customers, r => r.l.BuyerId, c => c.Id, (r, c) => new LineRow { Order = r.o, Line = r.l, Customer = c }).OrderBy(r => r.Line.Rank).Take(2)
    };

    private static readonly Dictionary<string, Func<IQueryable<LineRow>, bool>> LineValues = new()
    {
        ["text of a line"] = q => q.Select(r => r.Line.Name).Contains("l2"),
        ["text of a line without a customer"] = q => q.Select(r => r.Line.Name).Contains("l4"),
        ["null"] = q => q.Select(r => r.Line.Note).Contains(null),
        ["text of the order"] = q => q.Select(r => r.Order.Name).Contains("o4"),
        ["text of the customer"] = q => q.Select(r => r.Customer.Name).Contains("Ann"),
        ["null of the customer"] = q => q.Select(r => r.Customer.Nick).Contains(null),
        ["computed"] = q => q.Select(r => r.Line.Rank + 1).Contains(3),
        ["computed, the last"] = q => q.Select(r => r.Line.Rank + 1).Contains(4),
        ["computed from the customer"] = q => q.Select(r => r.Customer.Name + "!").Contains("Ann!"),
        ["computed from both"] = q => q.Select(r => r.Customer.Name + r.Line.Name).Contains("Bobl2")
    };

    private static readonly string Wanted = "Cid";
    private static readonly int Two = 2;
    private static readonly string WantedOrder = "o2";
    private static readonly string? Nothing = null;
    private static readonly DateTimeOffset? NoDate = null;
    private static readonly DateTimeOffset SecondOfMarch = new(2024, 3, 2, 5, 0, 0, TimeSpan.FromHours(5));
    private static readonly DateTimeOffset Elsewhere = new(2024, 3, 1, 5, 0, 0, TimeSpan.FromHours(5));
    private static readonly DateTimeOffset Missing = new(2024, 9, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly int Zero = 0;
    private static readonly long TooLarge = 4294967298L;
    private static readonly Level WantedLevel = Level.High;

    public static TheoryData<string> CustomerNames => new(Customers.Keys);
    public static TheoryData<string> OrderNames => new(Orders.Keys);
    public static TheoryData<string> LineNames => new(Lines.Keys);

    [Theory]
    [MemberData(nameof(CustomerNames))]
    public void Finds_a_value_of_the_joined_entity(string rows)
        => Check(
            CustomerValues.Select(value => (value.Key, (Func<Source, bool>)(s => value.Value.Query(Customers[rows](s))),
                value.Value.Objects(Customers[rows](Fixture.Objects).AsEnumerable()))));

    [Theory]
    [MemberData(nameof(OrderNames))]
    public void Finds_a_value_of_the_first_entity(string rows)
        => Check(OrderValues.Select(value => (value.Key, (Func<Source, bool>)(s => value.Value(Orders[rows](s))), value.Value(Orders[rows](Fixture.Objects)))));

    [Fact]
    public void Finds_a_value_computed_from_a_joined_collection()
        => Check(CollectionValues.Select(value => (value.Key, value.Value, value.Value(Fixture.Objects))));

    [Fact]
    public void Finds_a_member_of_an_object_made_by_its_constructor()
        => Check(
        [
            .. Values("tuple, count", s => s.Customers.Select(c => new Tuple<string, int>(c.Name, c.Orders.Count)).Select(t => t.Item2), 0, 1, 3),
            .. Values("tuple, name", s => s.Customers.Select(c => new Tuple<string, int>(c.Name, c.Orders.Count)).Select(t => t.Item1), "Ann", "Zed"),
            .. Values("tuple, computed after", s => s.Customers.Select(c => new Tuple<string, int>(c.Name, c.Orders.Count)).Select(t => t.Item2 + 1), 1, 2, 3),
            .. Values("tuple, no list", s => s.Customers.Select(c => new Tuple<string, int>(c.Name, c.Rank)).Select(t => t.Item2), 3, 9),
            .. Values("tuple, two members", s => s.Customers.Select(c => new Tuple<string, int>(c.Name, c.Rank)).Select(t => t.Item1 + t.Item2), "Ann3", "Ann2"),
            .. Values("created tuple", s => s.Customers.Select(c => Tuple.Create(c.Name, c.Rank)).Select(t => t.Item2), 3, 9),
            .. Values("value tuple", s => s.Customers.Select(c => new ValueTuple<string, int>(c.Name, c.Orders.Count)).Select(t => t.Item2), 0, 1, 3),
            .. Values("record, count", s => s.Customers.Select(c => new Pair(c.Name, c.Orders.Count)).Select(p => p.Count), 0, 1, 3),
            .. Values("record, name", s => s.Customers.Select(c => new Pair(c.Name, c.Orders.Count)).Select(p => p.Name), "Ann", "Zed"),
            .. Values("record, no list", s => s.Customers.Select(c => new Pair(c.Name, c.Rank + 1)).Select(p => p.Count), 4, 9),
            .. Values("record, owned list", s => s.Orders.Select(o => new Pair(o.Name, o.Lines.Count)).Select(p => p.Count), 0, 2, 5),
            .. Values("record, sorted and paged", s => s.Customers.OrderBy(c => c.Id).Take(2).Select(c => new Pair(c.Name, c.Rank)).Select(p => p.Name), "Ann", "Cid"),
            .. Values("record in an object", s => s.Customers.Select(c => new { P = new Pair(c.Name, c.Rank) }).Select(r => r.P.Count), 3, 9),
            .. Values("member of an entity in a record", s => s.Customers.Select(c => new Counted(c, c.Orders.Count)).Select(r => r.Customer.Name), "Ann", "Zed"),
            .. Values("class", s => s.Customers.Select(c => new Named(c.Name, c.Orders.Count)).Select(n => n.Count), 0, 1, 3)
        ]);

    [Fact]
    public void Finds_a_quotient()
        => Check(
        [
            .. Values("by a count and one", s => s.Customers.Select(c => 10 / (c.Orders.Count + 1)), 10, 5, 3),
            .. Values("by a count and one, remainder", s => s.Customers.Select(c => c.Rank % (1 + c.Orders.Count)), 0, 1, 2),
            .. Values("by a count and one, double", s => s.Customers.Select(c => (double)c.Rank / (c.Orders.Count + 1)), 1.5, 0.5, 3.0),
            .. Values("where it isn't zero", s => s.Customers.Select(c => c.Orders.Count == 0 ? -1 : c.Rank / c.Orders.Count), -1, 3, 9),
            .. Values("where it is positive", s => s.Customers.Select(c => c.Orders.Count > 0 ? c.Rank / c.Orders.Count : -1), -1, 3, 9),
            .. Values("filtered by the count", s => s.Customers.Where(c => c.Orders.Count > 0).Select(c => c.Rank / c.Orders.Count), 3, 0, 9),
            .. Values("filtered by the count, another filter", s => s.Customers.Where(c => c.Orders.Any(o => o.Rank > 1)).Where(c => 0 != c.Orders.Count).Select(c => c.Rank / c.Orders.Count), 2, 3, 0),
            .. Values("filtered by the count, double", s => s.Customers.Where(c => c.Orders.Count > 0 && c.Rank > 1).Select(c => (double)c.Rank / c.Orders.Count), 3.0, 1.0),
            .. Values("filtered by the count, paged", s => s.Customers.Where(c => c.Orders.Count > 0).OrderBy(c => c.Id).Take(1).Select(c => c.Rank / c.Orders.Count), 3, 1),
            .. Values("filtered by Any", s => s.Customers.Where(c => c.Orders.Any()).Select(c => c.Rank / c.Orders.Count), 3, 0),
            .. Values("filtered by a member", s => s.Customers.Where(c => c.Rank >= 1).Select(c => c.Orders.Count / c.Rank), 0, 1, 2),
            .. Values("in an object, then filtered", s => s.Customers.Select(c => new { c.Rank, N = c.Orders.Count }).Where(r => r.N > 0).Select(r => r.Rank / r.N), 3, 0),
            .. Values("by a captured number", s => s.Customers.Where(c => c.Rank > 0).Select(c => (c.Orders.Count + 3) / Two), 2, 1),
            .. Values("by a count and a captured number", s => s.Customers.Select(c => 10 / (c.Orders.Count + Two)), 5, 3, 10),
            .. Values("sorted", s => s.Customers.Select(c => 10 / (c.Orders.Count + 1)).OrderByDescending(q => q), 10, 5, 3),
            .. Values("by a count with a condition", s => s.Customers.Where(c => c.Orders.Count(o => o.Rank > 1) > 0).Select(c => c.Rank * 6 / c.Orders.Count(o => o.Rank > 1)), 6, 12, 18),
            .. Values("not filtered, never zero", s => s.Orders.Select(o => (o.Lines.Count + 6) / o.PayerId), 4, 7, 5)
        ]);

    // A filter that doesn't rule out zero: the server may divide for a row that the filter leaves out. A double that is divided by zero isn't an error in .NET.
    [Fact]
    public void Refuses_a_quotient_that_can_divide_by_zero()
        => CheckRefused(
            s => s.Customers.Where(c => c.Name != "Dee").Select(c => c.Rank / c.Orders.Count).Contains(3),
            s => s.Customers.Where(c => c.Orders.Count >= 0).Select(c => c.Rank / c.Orders.Count).Contains(3),
            s => s.Customers.Where(c => c.Orders.Count > 0 || c.Rank > 0).Select(c => c.Rank / c.Orders.Count).Contains(3),
            s => s.Customers.OrderBy(c => c.Id).Take(3).Select(c => c.Rank / c.Orders.Count).Contains(3),
            s => s.Customers.Select(c => (double)c.Rank / c.Orders.Count).Contains(3.0));

    [Fact]
    public void Finds_a_computed_date_with_an_offset()
        => Check(
        [
            .. Values("coalesce", s => s.Customers.Select(c => c.Seen ?? Elsewhere), SecondOfMarch, Elsewhere, Missing),
            .. Values("coalesce, of the reference", s => s.Orders.Where(o => o.Customer != null).Select(o => o.Customer!.Seen ?? o.Sent), SecondOfMarch, Elsewhere, Missing),
            .. Values("condition", s => s.Customers.Select(c => c.Vip ? null : c.Seen), SecondOfMarch, Elsewhere, null, Missing),
            .. Values("condition on a list", s => s.Customers.Select(c => c.Orders.Any() ? c.Seen : null), SecondOfMarch, Elsewhere, null, Missing),
            .. Values("first of a list", s => s.Customers.Select(c => c.Orders.OrderBy(o => o.Id).Select(o => o.Sent).FirstOrDefault()), Elsewhere, Missing),
            .. Values("date of the first of a list", s => s.Customers.Where(c => c.Orders.Any()).Select(c => c.Orders.OrderBy(o => o.Id).FirstOrDefault()!.Sent), Elsewhere, Missing),
            .. Values("first of a list, or null", s => s.Customers.Select(c => c.Orders.OrderBy(o => o.Id).Select(o => (DateTimeOffset?)o.Sent).FirstOrDefault()), Elsewhere, null, Missing)
        ]);

    // Refused by the default mode too: the fallback would compare the stored documents, and miss the same instant with another offset.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Refuses_a_date_with_an_offset_of_a_collection_that_is_not_translated(MongoQueryProvider mode)
        => CheckRefused(
            mode,
            s => s.Customers.Where(c => c.Orders.Any()).Select(c => c.Orders.OrderBy(o => o.Id).Select(o => o.Sent).First()).Contains(Elsewhere),
            s => s.Customers.Select(c => c.Orders.Where(o => o.Rank == 5).Select(o => (DateTimeOffset?)o.Sent).SingleOrDefault()).Contains(Elsewhere),
            s => s.Customers.Where(c => c.Orders.Any()).Select(c => c.Orders.Min(o => o.Sent)).Contains(Elsewhere),
            s => s.Customers.Select(c => c.Orders.Max(o => (DateTimeOffset?)o.Sent)).Contains(Elsewhere),
            s => s.Customers.Select(c => c.Seen ?? c.Orders.Max(o => (DateTimeOffset?)o.Sent)).Contains(Elsewhere));

    // The condition on the value goes ahead of the filter that reads the reference.
    [Fact]
    public void Finds_a_value_computed_from_a_collection_after_a_filter_by_a_reference()
        => Check(
        [
            .. Values("no reference", s => s.Customers.Where(c => c.Sponsor == null).Select(c => c.Orders.Count + 1), 2, 1),
            .. Values("member of it", s => s.Customers.Where(c => c.Sponsor != null && c.Sponsor.Rank == 1).Select(c => c.Orders.Count), 0, 1, 2),
            .. Values("sorted by it", s => s.Customers.Where(c => c.Sponsor != null).OrderBy(c => c.Sponsor!.Name).ThenBy(c => c.Id).Select(c => c.Orders.Count), 0, 1, 2),
            .. Values("quotient", s => s.Customers.Where(c => c.Orders.Count > 0).Where(c => c.Sponsor != null).Select(c => c.Rank * 4 / c.Orders.Count), 8, 4, 12),
            .. Values("then filtered by the count", s => s.Customers.Where(c => c.Sponsor != null).Where(c => c.Orders.Count > 0).Select(c => c.Rank * 4 / c.Orders.Count), 8, 4, 0),
            .. Values("then OfType, filtered by the count", s => s.Customers.Where(c => c.Sponsor == null || c.Sponsor.Rank == 3).OfType<Boss>().Where(c => c.Orders.Count > 0)
                .Select(c => c.Rank / c.Orders.Count), 3, 1, 2),
            .. Values("then OfType", s => s.Customers.Where(c => c.Sponsor == null || c.Sponsor.Rank == 1).OfType<Boss>().Select(c => c.Orders.Count + 1), 2, 1),
            .. Values("then OfType, member of the type", s => s.Customers.Where(c => c.Sponsor == null || c.Sponsor.Rank == 1).OfType<Boss>().Select(c => c.Orders.Count + c.Grade), 6, 7, 1),
            .. Values("then OfType and a filter", s => s.Customers.Where(c => c.Sponsor == null || c.Sponsor.Rank == 3).OfType<Boss>().Where(c => c.Grade > 5).Select(c => c.Orders.Count + c.Grade), 6, 7),
            .. Values("OfType, then filtered", s => s.Customers.OfType<Boss>().Where(c => c.Sponsor != null && c.Sponsor.Name == "Ann").Select(c => c.Orders.Count + c.Grade), 6, 7)
        ]);

    // Ahead of the filter by the reference, the server would divide by the rank of a customer that the filter leaves out.
    [Fact]
    public void Finds_a_value_behind_a_filter_that_can_fail_before_the_one_by_a_reference()
        => Check(
        [
            ("found", s => s.Customers.Where(c => c.Sponsor != null && c.Rank > 0).OfType<Boss>().Where(c => 6 / c.Rank > c.Orders.Count).Select(c => c.Orders.Count + 1).Contains(2), true),
            ("not found", s => s.Customers.Where(c => c.Sponsor != null && c.Rank > 0).OfType<Boss>().Where(c => 6 / c.Rank > c.Orders.Count).Select(c => c.Orders.Count + 1).Contains(1), false)
        ], MongoQueryProvider.Native);

    // A parameter that isn't the value of a member, or two that are for one: the constructor computes something else, or can.
    [Fact]
    public void Refuses_a_member_of_an_object_whose_constructor_has_other_parameters()
        => CheckRefused(
            s => s.Customers.Select(c => new Scaled(c.Rank, 10)).Select(r => r.Count).Contains(30),
            s => s.Customers.Select(c => new Scaled(c.Rank, 10)).Select(r => r.Count).Contains(3),
            s => s.Customers.Select(c => new Scaled(c.Orders.Count, 10)).Select(r => r.Count).Contains(1),
            s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => new Scaled(c.Rank, 10)).Select(r => r.Count).Contains(3),
            s => s.Customers.Select(c => new Twice(c.Rank, 10)).Select(r => r.Count).Contains(3));

    // The driver translates all of the value, and the native translator only some of it.
    [Fact]
    public void Leaves_a_value_that_is_not_translated_to_the_driver()
        => Check(
        [
            ("text", s => s.Customers.Select(c => new Named(c.Name.ToUpper() + c.Orders.Count, 1)).Select(n => n.Name).Contains("ANN1"), true),
            ("other text", s => s.Customers.Select(c => new Named(c.Name.ToUpper() + c.Orders.Count, 1)).Select(n => n.Name).Contains("ANN2"), false),
            ("text and quotient", s => s.Customers.Select(c => c.Name.ToUpper() + 10 / (c.Orders.Count + 1)).Contains("ANN5"), true),
            ("enum stored as text", s => s.Customers.Select(c => 10 / (c.Orders.Count + 1) > 4 ? c.Level : Level.Low).Contains(Level.High), true),
#if !EF11
            ("enum in a tuple", s => s.Customers.Select(c => new Tuple<string, Level>(c.Name, c.Orders.Any() ? c.Level : Level.Low)).Select(t => t.Item2).Contains(Level.High), true),
#endif
            // The server would divide by the rank of an order that the filter leaves out.
            ("quotient, sorted", s => PaidByAnn(s).OrderBy(q => q).Contains(1), true),
            ("quotient, sorted, not found", s => PaidByAnn(s).OrderBy(q => q).Contains(9), false)
        ], MongoQueryProvider.Native);

    private static IQueryable<int> PaidByAnn(Source s)
        => s.Orders.GroupJoin(s.Customers, o => o.PayerId, c => c.Id, (o, cs) => new { o, cs })
            .Where(x => x.cs.Any(c => c.Rank == 3)).Select(x => x.o.Lines.Count * 2 / x.o.Rank);

    [Fact]
    public void Refuses_a_quotient_that_is_projected_ahead_of_another_operator_or_differs_on_the_server()
        => CheckRefused(
            s => PaidByAnn(s).OrderBy(q => q).Contains(1),
            s => PaidByAnn(s).Where(q => q < 5).Contains(1),
            // Ahead of the filter by the reference these would fail for the rows that it leaves out.
            s => s.Customers.Where(c => c.Sponsor != null && c.Sponsor.Name == "Nobody").Select(c => (c.Orders.Count + 1) / Zero).Contains(1),
            s => s.Customers.Where(c => c.Sponsor != null).Where(c => c.Orders.Count > 0).Where(c => 6 / c.Rank > 1).Select(c => c.Orders.Count + 1).Contains(2),
            s => s.Customers.Where(c => c.Rank > 0).Select(c => new { c, N = 6 / c.Rank }).Where(x => x.c.Sponsor != null).Select(x => x.N + x.c.Orders.Count).Contains(7),
            // The server's decimal has more digits, and it doesn't round to a float.
            s => s.Customers.Select(c => 1m / (c.Orders.Count + 2)).Contains(1m / 3),
            s => s.Customers.Select(c => 1f / (c.Orders.Count + 2)).Contains(1f / 3),
            s => s.Orders.Where(o => o.Lines.Count > 0).Select(o => o.Took / o.Lines.Count).Contains(TimeSpan.FromMinutes(5)));

    // The filter is on the outer customer, and the divisor is the rank of the inner one, which can be zero. An error, and not a wrong answer.
    [Fact]
    public void Does_not_take_a_filter_on_another_row_for_one_on_the_divisor()
    {
        using var db = fixture.Create(MongoQueryProvider.NativeOnly);

        Assert.Throws<MongoCommandException>(
            () => db.Set<Customer>().GroupJoin(db.Set<Customer>(), c => (int?)c.Id, x => x.SponsorId, (c, xs) => new { c, xs }).Where(x => x.c.Rank != 0)
                .Select(x => x.xs.Sum(c => 6.0 / c.Rank)).Contains(3.0));
    }

    [Fact]
    public void Refuses_a_member_of_the_rows_of_an_operator_with_another_selector()
        => CheckRefused(
            s => s.Orders.SelectMany((o, i) => o.Lines).Select(l => l.Rank).Contains(2),
            s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => new Named(o.Name, c.Rank), EqualityComparer<int>.Default).Select(n => n.Count).Contains(3));

    // The default mode misses the values that are there.
    [Fact]
    public void Refuses_a_value_of_a_set_operation_over_values_computed_from_a_collection()
        => CheckRefused(
            s => s.Customers.Select(c => c.Orders.Count + 1).Concat(s.Customers.Select(c => c.Rank)).Contains(2),
            s => s.Customers.Select(c => c.Orders.Count + 1).Union(s.Customers.Select(c => c.Rank)).Contains(2));

    [Fact]
    public void Finds_a_value_computed_from_a_collection_read_by_name()
    {
        using var db = fixture.Create(MongoQueryProvider.NativeOnly);
        var counts = db.Set<Customer>().Select(c => EF.Property<List<Order>>(c, "Orders").Count + 1);

        Assert.True(counts.Contains(2));
        Assert.False(counts.Contains(3));
    }

    [Theory]
    [MemberData(nameof(LineNames))]
    public void Finds_a_value_of_an_unwound_row(string rows)
        => Check(LineValues.Select(value => (value.Key, (Func<Source, bool>)(s => value.Value(Lines[rows](s))), value.Value(Lines[rows](Fixture.Objects)))));

    [Fact]
    public void Finds_a_computed_value_of_an_unwound_row_without_a_join()
        => Check(
            new (string, Func<Source, bool>)[]
            {
                ("found", s => s.Orders.SelectMany(o => o.Lines).Select(l => l.Rank + 1).Contains(3)),
                ("not found", s => s.Orders.SelectMany(o => o.Lines).Select(l => l.Rank + 1).Contains(1)),
                ("with the order", s => s.Orders.SelectMany(o => o.Lines, (o, l) => o.Name + l.Name).Contains("o2l2")),
                ("paged", s => s.Orders.SelectMany(o => o.Lines).OrderBy(l => l.Rank).Select(l => l.Rank + 1).Take(1).Contains(3))
            }.Select(q => (q.Item1, q.Item2, q.Item2(Fixture.Objects))));

    // Whether the rows have each value, also after a Distinct.
    private static IEnumerable<(string, Func<Source, bool>, bool)> Values<T>(string name, Func<Source, IQueryable<T>> rows, params T[] values)
        => values.SelectMany(value => new (string, Func<Source, bool>, bool)[]
        {
            ($"{name}, {value}", s => rows(s).Contains(value), rows(Fixture.Objects).Contains(value)),
            ($"{name}, Distinct, {value}", s => rows(s).Distinct().Contains(value), rows(Fixture.Objects).Contains(value))
        });

    private void CheckRefused(params Func<Source, bool>[] queries)
        => CheckRefused(MongoQueryProvider.NativeOnly, queries);

    private void CheckRefused(MongoQueryProvider mode, params Func<Source, bool>[] queries)
    {
        foreach (var query in queries)
        {
            using var db = fixture.Create(mode);
            var exception = Record.Exception(() => query(new(db.Set<Order>(), db.Set<Customer>())));
            Assert.True(exception is InvalidOperationException, $"Query {Array.IndexOf(queries, query)}: {exception?.GetType().Name ?? "no exception"}");
        }
    }

    private void Check(
        IEnumerable<(string Name, Func<Source, bool> Query, bool Expected)> queries, MongoQueryProvider mode = MongoQueryProvider.NativeOnly)
    {
        List<string> wrong = [];
        foreach (var (name, query, expected) in queries)
        {
            using var db = fixture.Create(mode);
            try
            {
                if (query(new(db.Set<Order>(), db.Set<Customer>())) != expected)
                    wrong.Add($"{name}: not {expected}");
            }
            catch (Exception e)
            {
                wrong.Add($"{name}: {e.GetType().Name}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    public record Source(IQueryable<Order> Orders, IQueryable<Customer> Customers);

    public record Pair(string Name, int Count);

    public record Counted(Customer Customer, int Count);

    public class Named(string name, int count)
    {
        public string Name { get; } = name;
        public int Count { get; } = count;
    }

    public class Scaled(int count, int factor)
    {
        public int Count { get; } = count * factor;
    }

#pragma warning disable CS9113 // Parameter is unread.
    public class Twice(int count, int Count)
    {
        public int Count { get; } = Count;
    }
#pragma warning restore CS9113

    public enum Level { Low, High }

    public class Order
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string? Coupon { get; set; }
        public int Rank { get; set; }
        public Level Level { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public int PayerId { get; set; }
        public Customer Payer { get; set; } = null!;
        public TimeSpan Took { get; set; }
        public Guid Token { get; set; }
        public DateOnly Due { get; set; }
        public DateTimeOffset Sent { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public string Name { get; set; } = "";
        public string? Note { get; set; }
        public int Rank { get; set; }
        public int BuyerId { get; set; }
    }

    public class LineRow
    {
        public Order Order { get; set; } = null!;
        public Line Line { get; set; } = null!;
        public Customer Customer { get; set; } = null!;
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string? Nick { get; set; }
        public int Rank { get; set; }
        public int? Score { get; set; }
        public bool Vip { get; set; }
        public Level Level { get; set; }
        public DateTime Joined { get; set; }
        public DateTimeOffset? Seen { get; set; }
        public Home? Home { get; set; }
        public int? SponsorId { get; set; }
        public Customer? Sponsor { get; set; }
        public List<Order> Orders { get; set; } = [];
    }

    public class Boss : Customer
    {
        public int Grade { get; set; }
    }

    public class Home
    {
        public string? City { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.Level).HasConversion<string>();
                b.HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId);
                b.HasOne(o => o.Payer).WithMany().HasForeignKey(o => o.PayerId).IsRequired();
                b.OwnsMany(o => o.Lines);
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.Name).HasElementName("n");
                b.Property(c => c.Level).HasConversion<string>();
                b.HasOne(c => c.Sponsor).WithMany().HasForeignKey(c => c.SponsorId);
                b.OwnsOne(c => c.Home);
            });
            modelBuilder.Entity<Boss>();
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static Source Objects
        {
            get
            {
                DateTime Day(int month) => new(2024, month, 1, 0, 0, 0, DateTimeKind.Utc);
                var ann = new Boss { Grade = 5, Id = 1, Name = "Ann", Rank = 3, Score = 7, Vip = true, Level = Level.High, Joined = Day(1), Home = new() { City = "Oslo" } };
                var bob = new Boss { Grade = 6, Id = 2, Name = "Bob", Nick = "B", Rank = 1, Joined = Day(2), Seen = SecondOfMarch.ToUniversalTime(), Home = new(), SponsorId = 1, Sponsor = ann };
                var cid = new Customer { Id = 3, Name = "Cid", Nick = "Cy", Rank = 2, Score = 0, Level = Level.High, Joined = Day(3), Seen = new DateTimeOffset(Day(3)), SponsorId = 2, Sponsor = bob };
                var dee = new Customer { Id = 4, Name = "Dee", Nick = "D", Joined = Day(4), SponsorId = 2, Sponsor = bob };
                Order[] orders =
                [
                    new() { Id = 1, Name = "o1", Rank = 1, PayerId = 2, Payer = bob,
                        Lines = [new() { Name = "l1", Rank = 1, BuyerId = 1 }, new() { Name = "l4", Note = "n", Rank = 9, BuyerId = 99 }] },
                    new() { Id = 2, Name = "o2", Coupon = "SAVE", Rank = 2, Level = Level.High, CustomerId = 3, Customer = cid, PayerId = 1, Payer = ann,
                        Lines = [new() { Name = "l2", Note = "n", Rank = 2, BuyerId = 2 }] },
                    new() { Id = 3, Name = "o3", Coupon = "X", Rank = 5, CustomerId = 2, Customer = bob, PayerId = 2, Payer = bob },
                    new() { Id = 4, Name = "o4", Coupon = "Y", CustomerId = 1, Customer = ann, PayerId = 3, Payer = cid,
                        Lines = [new() { Name = "l3", Rank = 3, BuyerId = 2 }] }
                ];
                foreach (var order in orders)
                {
                    order.Took = TimeSpan.FromMinutes(10 * order.Id);
                    order.Token = new Guid(order.Id, 0, 0, new byte[8]);
                    order.Due = new DateOnly(2024, order.Id, 1);
                    order.Sent = new DateTimeOffset(Day(order.Id));
                    order.Customer?.Orders.Add(order);
                }

                return new(orders.AsQueryable(), new[] { ann, bob, cid, dee }.AsQueryable());
            }
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create(MongoQueryProvider.NativeOnly);
            var objects = Objects;
            db.AddRange(objects.Customers);
            db.AddRange(objects.Orders);
            await db.SaveChangesAsync();
        }

        public Db Create(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder<Db>().UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
