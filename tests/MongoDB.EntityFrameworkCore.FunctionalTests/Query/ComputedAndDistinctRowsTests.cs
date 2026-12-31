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
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// #183: forms that only driver LINQ answered. Aggregates over a computed <c>Select</c>, a <c>GroupBy</c> of whole <c>Distinct</c> rows, a <c>Distinct</c> of
/// groups in a set operation, elements sorted by a number that is stored as text, and a computed value as a nullable member. Every query is compared with LINQ to objects.
/// </summary>
[XUnitCollection(nameof(ComputedAndDistinctRowsTests))]
public class ComputedAndDistinctRowsTests(ComputedAndDistinctRowsTests.Fixture fixture) : IClassFixture<ComputedAndDistinctRowsTests.Fixture>
{
    public class Order
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string Code { get; set; } = "";
        public int Rank { get; set; }
        public int? Score { get; set; }
        public decimal? Total { get; set; }
        public int Quantity { get; set; }
        public int AsText { get; set; }
        public int AsDouble { get; set; }
        public Level? Level { get; set; }
        public TimeSpan? Span { get; set; }
        public double Weight { get; set; }
        public float Ratio { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public DateTimeOffset Sent { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Customer
    {
        public int Id { get; set; }
        public int Rank { get; set; }
        public int AsText { get; set; }
        public int? Score { get; set; }
    }

    public class Line
    {
        public string Name { get; set; } = "";
        public int Quantity { get; set; }
        public int? Optional { get; set; }
    }

    public enum Level
    {
        Low,
        Middle,
        High
    }

    public record Row(string? Name, int Rank);

    private static readonly DateTimeOffset Noon = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    // Numbers whose text sorts in another order (9, 10), repeated and absent values, and one instant with two offsets.
    private static List<Order> Orders()
    {
        List<Order> orders =
        [
            new()
            {
                Id = 1, Name = "a", Code = "xyz", Rank = 1, Score = 1, Total = 1.5m, Quantity = 9, AsText = 9, Sent = Noon,
                Lines = [new() { Name = "a", Quantity = 10, Optional = 100 }, new() { Name = "b", Quantity = 9 }]
            },
            new() { Id = 2, Name = "b", Code = "x", Rank = 2, Total = 1.7m, Quantity = 10, AsText = 10, Sent = Noon.ToOffset(TimeSpan.FromHours(2)) },
            new() { Id = 3, Code = "xy", Rank = 2, Score = -4, Total = 7m, Quantity = 2, AsText = 2, Sent = Noon.AddDays(1), Lines = [new() { Name = "c", Quantity = 2, Optional = 20 }] },
            new() { Id = 4, Name = "a", Code = "xyz", Rank = 1, Score = 1, Quantity = 100, AsText = 100, Sent = Noon, Lines = [new() { Name = "d", Quantity = 100, Optional = 9 }] },
            new() { Id = 5, Rank = 3, Code = "", Total = -1m, Quantity = 9, AsText = 9, Sent = Noon.AddDays(2) }
        ];

        // The others have no customer.
        foreach (var order in orders)
        {
            order.AsDouble = order.Rank + 1;
            order.Ratio = order.Id * order.Id / 2f;
            order.Level = order.Id switch { 1 => Level.High, 3 => Level.Middle, _ => null };
            // The text of a day sorts before that of 23 hours.
            order.Span = order.Id switch { 1 => TimeSpan.FromDays(1), 3 => TimeSpan.FromHours(23), _ => null };
            // The first two are one float.
            order.Weight = order.Id switch { 1 => 0.1, 2 => 0.1 + 1e-12, _ => order.Id };
            order.Customer = order.Id is 1 or 3 ? new Customer { Id = order.Id, Rank = order.Id, AsText = order.Id == 1 ? 10 : 9 } : null;
            order.CustomerId = order.Customer?.Id;
        }

        return orders;
    }

    // The order of the rows counts only where the name starts with "sorted".
    private static readonly Dictionary<string, Func<IQueryable<Order>, object?>> Queries = new()
    {
        ["coalesced: Max"] = q => q.Select(o => o.Score ?? 0).Max(),
        ["coalesced: Min"] = q => q.Select(o => o.Score ?? 0).Min(),
        ["coalesced: Sum"] = q => q.Select(o => o.Score ?? 5).Sum(),
        ["coalesced: Average"] = q => q.Select(o => o.Score ?? 5).Average(),
        ["coalesced: no rows"] = q => q.Where(o => o.Id > 9).Select(o => o.Score ?? 5).Sum(),
        ["coalesced: only nulls"] = q => q.Where(o => o.Score == null).Select(o => o.Score ?? 5).Min(),
        ["coalesced: only nulls, Max"] = q => q.Where(o => o.Score == null).Select(o => o.Score ?? (int?)o.Total).Where(x => x == null).Max(),
        ["coalesced: only nulls, Average"] = q => q.Where(o => o.Score == null).Select(o => o.Score ?? 5).Average(),
        ["coalesced: no rows, nullable"] = q => q.Where(o => o.Id > 9).Select(o => o.Score ?? (int?)o.Total).Max(),
        ["coalesced: nullable Average"] = q => q.Select(o => o.Score ?? (int?)o.Total).Average(),
        ["coalesced: decimal"] = q => q.Select(o => o.Total ?? 0m).Sum(),
        ["coalesced: text"] = q => q.Select(o => o.Name ?? "none").Max(),
        ["coalesced: with another member"] = q => q.Select(o => o.Score ?? o.Rank).Sum(),
        ["coalesced: still nullable"] = q => q.Select(o => o.Score ?? (int?)o.Total).Max(),
        ["coalesced: after Take"] = q => q.OrderBy(o => o.Id).Take(2).Select(o => o.Score ?? 7).Max(),
        ["coalesced: Contains"] = q => q.Select(o => o.Score ?? 7).Contains(7),
        ["coalesced: Contains, not found"] = q => q.Select(o => o.Score ?? 7).Contains(8),
        ["computed: negated"] = q => q.Select(o => -o.Rank).Min(),
        ["computed: text"] = q => q.Select(o => o.Code.Substring(0, 0)).Max(),
        ["computed: position in a text"] = q => q.Select(o => o.Code.IndexOf("y")).Max(),
        ["coalesced: enum"] = q => q.Select(o => o.Level ?? Level.Low).Max(),
        ["coalesced: enum, Min"] = q => q.Select(o => o.Level ?? Level.High).Min(),
        ["coalesced: enum in the selector"] = q => q.Max(o => o.Level ?? Level.Low),
        ["coalesced: enum, Contains"] = q => q.Select(o => o.Level ?? Level.Low).Contains(Level.Middle),
        ["coalesced: enum after Concat"] = q => q.Select(o => o.Level ?? Level.Low).Concat(q.Select(o => o.Level ?? Level.High)).Max(),
        ["coalesced: first side of Concat"] = q => q.Select(o => o.Score ?? 0).Concat(q.Select(o => o.Rank)).Max(),
        ["coalesced: second side of Union"] = q => q.Select(o => o.Rank).Union(q.Select(o => o.Score ?? 9)).Sum(),
        ["computed: bool, Contains"] = q => q.Select(o => o.Name == null).Contains(true),

        ["distinct rows: value"] = q => q.Select(o => o.Rank).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: only the key"] = q => q.Select(o => o.Rank).Distinct().GroupBy(x => x).Select(g => g.Key),
        ["distinct rows: nullable value"] = q => q.Select(o => o.Score).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: text"] = q => q.Select(o => o.Name).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: computed value"] = q => q.Select(o => o.Rank + 1).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: number stored as text"] = q => q.Select(o => o.AsText).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: computed key"] = q => q.Select(o => o.Rank).Distinct().GroupBy(x => x % 2).Select(g => new { g.Key, N = g.Count(), S = g.Sum(x => x), M = g.Max(x => x) }),
        ["distinct rows: key in an object"] = q => q.Select(o => o.Rank).Distinct().GroupBy(x => new { Odd = x % 2, V = x }).Select(g => new { g.Key.Odd, g.Key.V }),
        ["distinct rows: object"] = q => q.Select(o => new { o.Rank, o.Score }).Distinct().GroupBy(x => x).Select(g => new { g.Key.Rank, g.Key.Score, N = g.Count() }),
        ["distinct rows: object as the key"] = q => q.Select(o => new { o.Rank, o.Name }).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: renamed members"] = q => q.Select(o => new { Name = o.Code, Code = o.Name }).Distinct().GroupBy(x => x).Select(g => new { g.Key.Name, g.Key.Code }),
        ["distinct rows: object in an object"] = q => q.Select(o => new { o.Rank, N = new { o.Name } }).Distinct().GroupBy(x => x).Select(g => new { g.Key.Rank, g.Key.N.Name, C = g.Count() }),
        ["distinct rows: groups filtered"] = q => q.Select(o => new { o.Rank, o.Score }).Distinct().GroupBy(x => x).Where(g => g.Key.Rank > 1).Select(g => g.Key.Score),

        ["distinct rows: reference"] = q => WithCustomer(q).Select(o => o.Customer!.Rank).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: member of a reference"] = q => WithCustomer(q).Select(o => new { o.Rank, R = o.Customer!.Rank }).Distinct().GroupBy(x => x).Select(g => g.Key),
        ["distinct rows: reference, aggregates"] = q => WithCustomer(q).Select(o => new { o.Rank, R = o.Customer!.Rank }).Distinct().GroupBy(x => x.Rank).Select(g => new { g.Key, A = g.Min(x => x.R), B = g.Average(x => x.R), C = g.Sum(x => x.R), L = g.Select(x => x.R).ToList() }),
        ["distinct rows: reference, groups filtered"] = q => WithCustomer(q).Select(o => new { R = o.Customer!.Rank }).Distinct().GroupBy(x => x.R).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key > 1),
        ["distinct rows: value of a nullable"] = q => q.Where(o => o.Score != null).Select(o => new { V = o.Score!.Value }).Distinct().GroupBy(x => x).Select(g => new { g.Key.V, N = g.Count() }),
        ["distinct rows: value of a nullable, compared"] = q => q.Where(o => o.Score != null).Select(o => new { V = o.Score!.Value }).Distinct().GroupBy(x => x.V < 1).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: checked for null"] = q => q.Select(o => new { V = o.Score.HasValue ? o.Score.Value : 0 }).Distinct().GroupBy(x => x.V < 1).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: reference, stored as text"] = q => WithCustomer(q).Select(o => new { V = o.Customer!.AsText }).Distinct().GroupBy(x => x).Select(g => new { g.Key.V, S = g.Sum(x => x.V) }),
        ["distinct rows: reference, stored as text, member"] = q => TextOfCustomer(q).GroupBy(x => x.V + 1).Select(g => new { g.Key, S = g.Sum(x => x.V) }),
        ["distinct rows: reference, stored as text, Max"] = q => TextOfCustomer(q).GroupBy(x => 1).Select(g => g.Max(x => x.V)),
        ["distinct rows: reference, stored as text, Sum"] = q => TextOfCustomer(q).Sum(x => x.V),
        ["distinct rows: reference, stored as text, Where"] = q => TextOfCustomer(q).Where(x => x.V > 9),
        ["distinct rows: reference, stored as text, Where less"] = q => TextOfCustomer(q).Where(x => x.V < 10),
        ["sorted distinct rows: reference, stored as text"] = q => TextOfCustomer(q).OrderBy(x => x.V).Select(x => x.V),

        ["distinct rows: computed from a reference"] = q => WithCustomer(q).Select(o => new { o.Rank, V = o.Customer!.Rank + 1 }).Distinct().GroupBy(x => x.Rank).Select(g => new { g.Key, M = g.Max(x => x.V), S = g.Sum(x => x.V) }),
        ["distinct rows: checked for null first"] = q => q.Select(o => new { V = o.Score == null ? 0 : o.Score.Value }).Distinct().GroupBy(x => x.V < 1).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: checked for null, in a condition"] = q => q.Select(o => new { V = o.Score == null ? 0 : o.Score.Value }).Distinct().GroupBy(x => 1).Select(g => new { g.Key, N = g.Sum(x => x.V > 0 ? 1 : 2) }),
        ["distinct rows: checked reference"] = q => q.Select(o => new { V = o.Customer != null ? o.Customer.Rank + 1 : 0 }).Distinct().GroupBy(x => x.V < 3).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: checked reference and another test"] = q => q.Select(o => new { V = o.Customer != null && o.Rank > 1 ? o.Customer.Rank + 1 : 0 }).Distinct().GroupBy(x => x.V < 3).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: checked reference in an operator"] = q => q.Select(o => (o.Customer != null ? o.Customer.Rank : 0) + 1).Distinct().GroupBy(x => x < 3).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: checked reference, Max"] = q => q.Select(o => (o.Customer != null ? o.Customer.Rank : 0) + 1).Distinct().GroupBy(x => 1).Select(g => new { M = g.Max(x => x), N = g.Count(x => x < 3) }),
        ["distinct rows: checked for null, joined"] = q => WithCustomer(q).Select(o => new { V = o.Score != null ? o.Score.Value + 1 : 0 }).Distinct().GroupBy(x => x.V < 1).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: checked for null, coalesced"] = q => q.Select(o => new { V = o.CustomerId != null ? -(o.Score ?? o.CustomerId.Value) : 0 }).Distinct().GroupBy(x => x.V < 1).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: list of values of a nullable"] = q => q.Where(o => o.Score != null).Select(o => new { o.Rank, V = o.Score!.Value }).Distinct().GroupBy(x => x.Rank).Select(g => g.Select(x => new { x.V, W = x.V + 1 }).ToList()),
        ["distinct groups: a member beside a float cast in an object"] = q => q.GroupBy(o => o.Rank).Select(g => new { P = new { F = (float)g.Max(o => o.Weight), N = g.Count() } }).Concat(q.GroupBy(o => o.Rank).Select(g => new { P = new { F = (float)g.Max(o => o.Weight), N = g.Count() } })).Where(x => x.P.N > 1),
        ["distinct rows: Math.Max as the key"] = q => q.Select(o => o.Rank).Distinct().GroupBy(x => Math.Max(x, 2)).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: Math.Max of a member as the key"] = q => q.Select(o => new { V = o.Rank }).Distinct().GroupBy(x => Math.Max(x.V, 2)).Select(g => new { g.Key, N = g.Count() }),
        ["distinct rows: distinct values of a group"] = q => q.Where(o => o.Score != null).Select(o => new { o.Rank, V = o.Score!.Value }).Distinct().GroupBy(x => x.Rank).Select(g => new { g.Key, N = g.Select(x => x.V).Distinct().Max() }),

        ["distinct groups: Union"] = q => Counts(q).Distinct().Union(Counts(q)),
        ["distinct groups: Concat"] = q => Counts(q).Distinct().Concat(Counts(q).Distinct()),
        ["distinct groups: Concat, second side"] = q => Counts(q).Concat(Counts(q.Where(o => o.Id > 1)).Distinct()),
        ["distinct groups: Union, filtered"] = q => Counts(q).Distinct().Union(Counts(q.Where(o => o.Id > 1))).Where(x => x.A > 1),
        ["distinct groups: only the key"] = q => q.GroupBy(o => o.Name).Select(g => g.Key).Distinct().Concat(q.GroupBy(o => o.Code).Select(g => g.Key).Distinct()),
        ["distinct groups: every part of the key"] = q => Parts(q).Distinct().Concat(Parts(q).Distinct()),
        ["distinct groups: a part of the key"] = q => q.GroupBy(o => new { o.Rank, o.Name }).Select(g => new { g.Key.Rank }).Distinct(),
        ["distinct groups: a changed key"] = q => q.GroupBy(o => o.Rank).Select(g => new { K = g.Key % 2 }).Distinct(),
        ["distinct groups: a cast key"] = q => q.GroupBy(o => o.Total).Select(g => new { K = (int?)g.Key }).Distinct(),
        ["distinct groups: the key and a float cast"] = q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, A = (float)g.Max(o => o.Weight) }).Distinct(),
        ["sorted distinct groups: a cast key"] = q => q.GroupBy(o => o.Rank).Select(g => new { K = (long)g.Key, N = g.Count() }).Distinct().OrderByDescending(x => x.K),
        ["distinct groups: a cast key, filtered"] = q => q.GroupBy(o => o.Rank).Select(g => new { K = (long)g.Key, N = g.Count() }).Distinct().Where(x => x.K > 1),
        ["sorted distinct groups: an enum key as a number"] = q => q.GroupBy(o => o.Level).Select(g => new { L = (int?)g.Key, N = g.Count() }).Distinct().OrderBy(x => x.L),
        ["distinct groups: the key and a float cast in an object"] = q => q.GroupBy(o => o.Rank).Select(g => new { P = new { g.Key, A = (float)g.Max(o => o.Weight) } }).Distinct(),
        ["distinct groups: a count as float"] = q => q.GroupBy(o => o.Rank).Select(g => new { F = (float)g.Count() }).Distinct(),
        ["distinct groups: a float cast, Concat"] = q => q.GroupBy(o => o.Weight).Select(g => new { F = (float)g.Key }).Concat(q.GroupBy(o => o.Weight).Select(g => new { F = (float)g.Key })),
        ["distinct groups: a nullable key"] = q => q.GroupBy(o => o.Rank).Select(g => new { K = (int?)g.Key }).Distinct().Union(q.Select(o => new { K = o.Score })),
        ["sorted distinct groups: float"] = q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, S = g.Sum(o => o.Ratio) }).Distinct().OrderBy(x => x.S),
        ["distinct groups: float, filtered"] = q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, S = g.Sum(o => o.Ratio) }).Distinct().Where(x => x.S > 7),
        ["distinct groups: float, Max"] = q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, S = g.Sum(o => o.Ratio) }).Distinct().Max(x => x.S),
        ["distinct groups: dates"] = q => q.GroupBy(o => o.Sent).Select(g => new { D = g.Key.UtcDateTime, N = g.Count() }).Distinct(),
        ["distinct groups: grouped again"] = q => Counts(q).Distinct().GroupBy(x => x.A).Select(g => new { g.Key, N = g.Count() }),
        ["distinct groups: after a second GroupBy"] = q => Counts(q).GroupBy(x => x.A).Select(g => new { g.Key, N = g.Count() }).Distinct(),
        ["distinct groups: Count"] = q => Counts(q).Distinct().Count(),
        ["sorted distinct groups: paged"] = q => Counts(q).OrderByDescending(x => x.Key).Take(2).Distinct().OrderBy(x => x.Key),

        ["sorted elements: number stored as text"] = q => q.SelectMany(o => o.Lines).OrderBy(l => l.Quantity).Select(l => l.Quantity),
        ["sorted elements: descending"] = q => q.SelectMany(o => o.Lines).OrderByDescending(l => l.Quantity).Select(l => l.Name),
        ["sorted elements: cast"] = q => q.SelectMany(o => o.Lines).OrderBy(l => (int?)l.Quantity).Select(l => l.Name),
        ["sorted elements: nullable number"] = q => q.SelectMany(o => o.Lines).OrderBy(l => l.Optional).Select(l => l.Optional),
        ["sorted elements: of the owner"] = q => q.SelectMany(o => o.Lines, (o, l) => new { o.AsText, l.Name }).OrderBy(x => x.AsText).ThenBy(x => x.Name),
        ["sorted elements: second key"] = q => q.SelectMany(o => o.Lines, (o, l) => new { o.Rank, l.Quantity }).OrderBy(x => x.Rank).ThenByDescending(x => x.Quantity),
        ["sorted elements: paged"] = q => q.SelectMany(o => o.Lines).OrderBy(l => l.Quantity).Skip(1).Take(2).Select(l => l.Name),
        ["sorted elements: in an object"] = q => q.SelectMany(o => o.Lines).Select(l => new { l.Name, l.Quantity }).OrderBy(x => x.Quantity),

        ["nullable member: alone"] = q => q.Select(o => new { o.Id, S = (int?)(o.Rank + 1) }),
        ["nullable member: Concat"] = q => q.Select(o => new { o.Id, S = (int?)(o.Rank + 1) }).Concat(q.Select(o => new { o.Id, S = o.Score })),
        ["nullable member: Concat, other way"] = q => q.Select(o => new { o.Id, S = o.Score }).Concat(q.Select(o => new { o.Id, S = (int?)(o.Rank + 1) })),
        ["nullable member: Union"] = q => q.Select(o => new { S = (int?)(o.Rank - 1) }).Union(q.Select(o => new { S = o.Score })),
        ["nullable member: Concat, nested"] = q => q.Select(o => new { o.Id, N = new { S = (int?)(o.Rank + 1) } }).Concat(q.Select(o => new { o.Id, N = new { S = (int?)(o.Rank + 2) } })),
        ["nullable member: Concat, filtered"] = q => q.Select(o => new { o.Id, S = (int?)(o.Rank + 1) }).Concat(q.Select(o => new { o.Id, S = o.Score })).Where(x => x.S < 3),
        ["nullable member: negated"] = q => q.Select(o => new { o.Id, S = (int?)-o.Rank }).Concat(q.Select(o => new { o.Id, S = o.Score })),
        ["nullable member: stored as another number"] = q => q.Select(o => new { o.Id, S = (int?)(o.AsDouble + 1) }),
        ["nullable member: stored as another number, Concat"] = q => q.Select(o => new { o.Id, S = (int?)(o.AsDouble + 1) }).Concat(q.Select(o => new { o.Id, S = o.Score })),
        ["nullable member: stored as another number, Union"] = q => q.Select(o => new { S = (int?)(o.AsDouble + 1) }).Union(q.Select(o => new { S = (int?)o.Rank })),
        ["nullable member: stored as text"] = q => q.Select(o => new { o.Id, S = (int?)(o.AsText + 1) }).Concat(q.Select(o => new { o.Id, S = o.Score })),
        ["nullable member: Distinct"] = q => q.Select(o => new { S = (int?)(o.Rank * 2) }).Distinct(),
        ["nullable member: bare"] = q => q.Select(o => (int?)(o.Rank + 1)).Concat(q.Select(o => o.Score))
    };

    private static IQueryable<Order> WithCustomer(IQueryable<Order> q) => q.Where(o => o.Customer != null);

    private static IQueryable<Value> TextOfCustomer(IQueryable<Order> q) => WithCustomer(q).Select(o => new Value { V = o.Customer!.AsText }).Distinct();

    private static IQueryable<Pair> Counts(IQueryable<Order> q) => q.GroupBy(o => o.Rank).Select(g => new Pair { Key = g.Key, A = g.Count() });

    private static IQueryable<Triple> Parts(IQueryable<Order> q)
        => q.GroupBy(o => new { o.Rank, o.Name }).Select(g => new Triple { Name = g.Key.Name, A = g.Count(), Rank = g.Key.Rank });

    public record Value
    {
        public int V { get; set; }
    }

    public record Pair
    {
        public int Key { get; set; }
        public int A { get; set; }
    }

    public record Triple
    {
        public string? Name { get; set; }
        public int A { get; set; }
        public int Rank { get; set; }
    }

    public static TheoryData<string> Names => new(Queries.Keys);

    [Theory, MemberData(nameof(Names))]
    public void Answers_as_over_objects(string name)
    {
        using var db = fixture.CreateContext();
        Assert.Equal(Text(name, Queries[name](Orders().AsQueryable())), Text(name, Queries[name](db.Entities.AsNoTracking())));
    }

    [Fact]
    public void An_aggregate_of_a_coalesced_value_throws_without_rows()
    {
        using var db = fixture.CreateContext();
        var none = db.Entities.Where(o => o.Id > 9);
        Assert.Throws<InvalidOperationException>(() => none.Select(o => o.Score ?? 0).Max());
        Assert.Throws<InvalidOperationException>(() => none.Select(o => o.Score ?? 0).Min());
        Assert.Throws<InvalidOperationException>(() => none.Select(o => o.Score ?? 0).Average());
    }

    // LINQ to objects would call the method on the null; EF gives null for it.
    [Fact]
    public void An_aggregate_of_a_function_of_a_text_leaves_out_the_nulls()
    {
        using var db = fixture.CreateContext();
        var nulls = db.Entities.Where(o => o.Name == null);
        Assert.Equal("b", db.Entities.Select(o => o.Name!.Substring(0, 1)).Max());
        Assert.Equal("a", db.Entities.Select(o => o.Name!.Substring(0, 1)).Min());
        Assert.Null(nulls.Select(o => o.Name!.Substring(0, 1)).Max());
        Assert.Equal("none", db.Entities.Select(o => o.Name!.Substring(0, 1) ?? "none").Max());
        Assert.Equal(3, db.Entities.Select(o => o.Name!.Length).Sum());
        Assert.Throws<InvalidOperationException>(() => db.Entities.Select(o => o.Name!.Length).Min());
        Assert.Throws<InvalidOperationException>(() => nulls.Select(o => o.Name!.IndexOf("a")).Max());
    }

    // An order without a customer: over objects this is `o.Customer == null ? null : ..`.
    [Fact]
    public void A_value_of_a_missing_reference_is_null()
    {
        using var db = fixture.CreateContext();
        var orders = db.Entities.AsNoTracking();
        var expected = Orders().Select(o => new { o.Id, S = o.Customer == null ? null : (int?)(o.Customer.Rank + 1) }).ToList();

        Assert.Equal(expected, orders.OrderBy(o => o.Id).Select(o => new { o.Id, S = (int?)(o.Customer!.Rank + 1) }).ToList());
        Assert.Equal(
            expected.Concat(Orders().Select(o => new { o.Id, S = o.Score })).OrderBy(x => x.Id).ThenBy(x => x.S),
            orders.Select(o => new { o.Id, S = (int?)(o.Customer!.Rank + 1) }).Concat(orders.Select(o => new { o.Id, S = o.Score }))
                .AsEnumerable().OrderBy(x => x.Id).ThenBy(x => x.S));
        Assert.Equal([2, 4, 5, 3, 1], orders.OrderBy(o => o.Customer!.AsText).ThenBy(o => o.Id).Select(o => o.Id).ToList());
        Assert.Equal(4, orders.Select(o => (int?)(o.Customer!.Rank + 1) ?? 0).Max());
    }

    // .NET throws for each: there is no customer, or no score. The null must not become a group of 0.
    [Fact]
    public void A_null_that_has_no_value_is_not_a_group_of_zero()
    {
        using var db = fixture.CreateContext();
        var orders = db.Entities.AsNoTracking();
        Throws(orders.Select(o => o.Customer!.Rank).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => o.Customer!.Rank).Distinct().GroupBy(x => x + 1).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { R = o.Customer!.Rank }).Distinct().GroupBy(x => x).Select(g => new { g.Key.R, N = g.Count() }));
        Throws(orders.Select(o => new { R = o.Customer!.Rank }).Distinct().GroupBy(x => x.R).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { o.Id, R = o.Customer!.Rank }).Distinct().GroupBy(x => x.Id).Select(g => new { g.Key, N = g.Min(x => x.R) }));
        Throws(orders.Select(o => new { V = o.Customer!.AsText }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { V = o.Score!.Value }).Distinct().GroupBy(x => x).Select(g => new { g.Key.V, N = g.Count() }));
        Throws(orders.Select(o => new { V = o.Score!.Value }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { V = o.Score!.Value + 1 }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { P = new { V = o.Score!.Value } }).Distinct().GroupBy(x => x.P.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { o.Id, V = o.Score!.Value }).Distinct().GroupBy(x => x.Id).Select(g => new { g.Key, N = g.Max(x => x.V) }));
        Throws(orders.GroupBy(o => o.Score).Select(g => new { K = g.Key!.Value, N = g.Count() }).GroupBy(x => x.K).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { V = (int?)(o.Score!.Value + 1) }));
        Throws(orders.Select(o => new { V = o.Score ?? o.CustomerId!.Value }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { V = o.Score ?? o.Customer!.Rank + 1 }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { V = o.Rank > 1 ? o.Customer!.Rank + 1 : 0 }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => o.Customer!.Rank + 1).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { V = -o.Customer!.Rank }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { V = Math.Abs(o.Customer!.Rank) }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { o.Id, V = o.Customer!.Rank + 1 }).Distinct().GroupBy(x => x.Id).Select(g => new { g.Key, N = g.Max(x => x.V) }));
        Throws(orders.Select(o => (o.Rank > 1 ? o.Customer!.Rank : -1) + 1).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { V = (o.Score ?? o.Customer!.Rank) + 1 }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => Math.Abs(o.Rank > 1 ? o.Customer!.Rank : 0)).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => new { o.Rank, V = o.Score!.Value }).Distinct().GroupBy(x => x.Rank).Select(g => g.Select(x => new { x.V }).ToList()));
        Throws(orders.Select(o => new { o.Rank, V = o.Score!.Value }).Distinct().GroupBy(x => x.Rank).Select(g => g.Select(x => new { W = x.V + 1 }).ToList()));
        Throws(orders.Select(o => o.Customer == null ? 0 : o.Customer.Score!.Value + 1));
        Throws(orders.Select(o => new { V = o.Customer != null ? o.Customer.Score!.Value + 1 : 0 }).Distinct().GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }));
        Throws(orders.Select(o => o.Name!.Length).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }));

        static void Throws<T>(IQueryable<T> query)
            => Assert.Throws<InvalidOperationException>(() => query.ToList());
    }

    // The server would compare a null as less than every number, texts instead of times, and numbers that are one float.
    [Fact]
    public void What_the_server_would_compare_otherwise_is_refused()
    {
        using var db = fixture.CreateContext();
        var orders = db.Entities.AsNoTracking();
        var none = TimeSpan.Zero;
        Refused(() => orders.OrderBy(o => o.Span ?? none).Select(o => o.Id).ToList());
        Refused(() => orders.Select(o => o.Span ?? none).Max());
        Refused(() => orders.GroupBy(o => o.Rank).Select(g => new { g.Key, M = g.Max(o => o.Span ?? none) }).ToList());
        Refused(() => orders.Where(o => (o.Span ?? TimeSpan.Zero) > TimeSpan.FromHours(20)).Select(o => o.Id).ToList());
        Refused(() => orders.Select(o => new { S = o.Span ?? TimeSpan.Zero }).Distinct().OrderBy(x => x.S).ToList());
        Refused(() => orders.Select(o => new { S = o.Span ?? TimeSpan.Zero }).Distinct().Where(x => x.S > TimeSpan.FromHours(20)).ToList());
        Refused(() => orders.Select(o => new { S = o.Span ?? TimeSpan.Zero }).Distinct().Max(x => x.S));
        Refused(() => orders.Select(o => new { V = o.Customer!.Rank + 1 }).Distinct().GroupBy(x => x.V < 3).Select(g => new { g.Key, N = g.Count() }).ToList());
        Refused(() => orders.Select(o => new { o.Rank, V = o.Score!.Value }).Distinct().GroupBy(x => x.Rank).Select(g => new { g.Key, N = g.Select(x => x.V).Distinct().Count() }).ToList());
        Refused(() => orders.GroupBy(o => o.Weight).Select(g => new { F = (float)g.Key }).Concat(orders.Select(o => new { F = o.Ratio })).Distinct().ToList());
        Refused(() => orders.GroupBy(o => o.Weight).Select(g => new { F = (float)g.Key }).Concat(orders.Select(o => new { F = o.Ratio })).GroupBy(x => x.F).Select(g => g.Count()).ToList());
        Refused(() => orders.GroupBy(o => o.Weight).Select(g => new { F = (float)g.Key }).Union(orders.GroupBy(o => o.Weight).Select(g => new { F = (float)g.Key })).ToList());
        Refused(() => orders.Select(o => new { R = o.Customer!.Rank }).Distinct().GroupBy(x => x.R < 3).Select(g => new { g.Key, N = g.Count() }).ToList());
        Refused(() => orders.Select(o => new { o.Id, R = o.Customer!.Rank }).Distinct().GroupBy(x => x.Id).Select(g => new { g.Key, N = g.Sum(x => x.R > 0 ? 1 : 2) }).ToList());
        Refused(() => orders.Select(o => new { o.Id, R = o.Customer!.Rank }).Distinct().GroupBy(x => x.Id).Select(g => new { g.Key, L = g.Select(x => new { x.R }).ToList() }).ToList());
        Refused(() => orders.Select(o => o.Span ?? TimeSpan.Zero).Max());
        Refused(() => orders.Max(o => o.Span ?? TimeSpan.Zero));
        Refused(() => orders.Select(o => o.Rank > 1 ? TimeSpan.FromDays(10) : TimeSpan.FromDays(9)).Max());
        Refused(() => orders.OrderBy(o => o.Rank > 1 ? TimeSpan.FromDays(10) : TimeSpan.FromDays(9)).Select(o => o.Id).ToList());
        Refused(() => orders.GroupBy(o => o.Weight).Select(g => new { F = (float)g.Key }).Distinct().ToList());
        Refused(() => orders.GroupBy(o => o.Weight).Select(g => new { P = new { F = (float)g.Key } }).Distinct().ToList());
        Refused(() => orders.GroupBy(o => o.Id).Select(g => new { F = (float)g.Max(o => o.Weight) }).Distinct().ToList());
        Refused(() => orders.GroupBy(o => o.Weight).Select(g => new { F = (float)g.Key }).Distinct().Union(orders.Select(o => new { F = o.Ratio })).ToList());
        Refused(() => orders.GroupBy(o => o.Weight).Select(g => new { P = new { F = (float)g.Key } }).Concat(orders.GroupBy(o => o.Weight).Select(g => new { P = new { F = (float)g.Key } })).GroupBy(x => x.P.F).Select(g => g.Count()).ToList());
        Refused(() => orders.GroupBy(o => o.Rank).Select(g => new { g.Key, F = (float)g.Max(o => o.Weight) }).Distinct().Where(x => x.F == 0.1f).ToList());
        Refused(() => orders.GroupBy(o => o.Total).Select(g => new { D = (double?)g.Key }).Distinct().ToList());

        // A null that .NET throws for would be less than every number, or left out.
        Refused(() => orders.Select(o => o.Name!.Length).Distinct().GroupBy(x => x < 3).Select(g => new { g.Key, N = g.Count() }).ToList());
        Refused(() => orders.Select(o => new { V = o.Name!.Length }).Distinct().GroupBy(x => x.V < 3).Select(g => new { g.Key, N = g.Count() }).ToList());
        Refused(() => orders.Select(o => o.Customer != null ? o.Customer.Score!.Value + 1 : 0).Distinct().GroupBy(x => x < 3).Select(g => new { g.Key, N = g.Count() }).ToList());
        Refused(() => orders.Select(o => o.Rank > 1 ? o.Customer!.Rank : 0).Distinct().GroupBy(x => 1).Select(g => g.Sum(x => x > 0 ? 1 : 2)).ToList());
        Refused(() => orders.Select(o => o.Customer!.Rank).Distinct().GroupBy(x => 1).Select(g => g.Count(x => x < 3)).ToList());
        Refused(() => orders.Select(o => o.Customer!.Rank).Distinct().GroupBy(x => 1).Select(g => g.Max(x => x)).ToList());
        Refused(() => orders.Select(o => o.Score ?? o.CustomerId!.Value).Max());
        Refused(() => orders.Select(o => o.Score ?? o.CustomerId!.Value).Sum());
        Refused(() => orders.Select(o => o.Score ?? o.CustomerId!.Value).Contains(99));

        static void Refused(Func<object?> query)
            => Assert.Throws<NativeTranslationNotSupportedException>(query);
    }

    // What a constructor makes of its arguments isn't known.
    [Fact]
    public void Distinct_rows_made_by_a_constructor_are_not_grouped_whole()
    {
        using var db = fixture.CreateContext();
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Entities.Select(o => new Row(o.Name, o.Rank)).Distinct().GroupBy(x => x).Select(g => g.Count()).ToList());
    }

    // The rows are distinct already, so there is no second $group.
    [Fact]
    public void A_distinct_of_whole_keys_adds_no_stage()
    {
        var logs = new List<string>();
        using var db = fixture.CreateContext(logs);
        _ = Counts(db.Entities).Distinct().ToList();
        Assert.Equal(2, logs.Single(l => l.Contains("aggregate([")).Split("\"$group\"").Length);
    }

    private static string Text(string name, object? result)
    {
        if (result is null or string or not IEnumerable)
            return JsonSerializer.Serialize(result);

        var rows = ((IEnumerable)result).Cast<object?>().Select(r => JsonSerializer.Serialize(r));
        return string.Join(" ", name.StartsWith("sorted", StringComparison.Ordinal) ? rows : rows.Order(StringComparer.Ordinal));
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        private readonly Lazy<TestCollection<Order>> _orders;

        public Fixture()
            => _orders = new(() =>
            {
                var collection = OpenCollection<Order>("orders");
                using var db = CreateContext(collection, logs: null);
                db.Entities.AddRange(Orders());
                db.SaveChanges();
                return collection;
            });

        internal SingleEntityDbContext<Order> CreateContext(List<string>? logs = null)
            => CreateContext(_orders.Value, logs);

        private static SingleEntityDbContext<Order> CreateContext(TestCollection<Order> collection, List<string>? logs)
            => SingleEntityDbContext.Create(
                collection,
                modelBuilderAction: mb => mb.Entity<Order>(b =>
                {
                    b.Property(o => o.AsText).HasConversion<string>();
                    b.Property(o => o.AsDouble).HasBsonRepresentation(BsonType.Double);
                    mb.Entity<Customer>().ToCollection(collection.CollectionNamespace.CollectionName + "_customers").Property(c => c.AsText).HasConversion<string>();
                    mb.Entity<Customer>().Property(c => c.Id).ValueGeneratedNever();
                    b.OwnsMany(
                        o => o.Lines, l =>
                        {
                            l.Property(x => x.Quantity).HasConversion<string>();
                            l.Property(x => x.Optional).HasConversion<string>();
                        });
                }),
                optionsBuilderAction: b =>
                {
                    b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                    if (logs != null)
                        b.LogTo(logs.Add).EnableSensitiveDataLogging();
                    new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
                });
    }
}
