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
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Grouping by a date that is constructed from the parts of a stored one: <c>GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1))</c>. The
/// keys are those of LINQ to objects, whose <see cref="DateTime.Kind"/> is <see cref="DateTimeKind.Unspecified"/>, or the query is refused.
/// </summary>
public class NativeGroupByConstructedDateTests(TemporaryDatabaseFixture database)
    : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Order[] Orders =
    [
        new() { Id = 1, PlacedAt = Utc(2024, 1, 1, 0, 0, 0), Total = 10, Rank = 13 },
        new() { Id = 2, PlacedAt = Utc(2024, 1, 31, 23, 59, 59), ShippedAt = Utc(2024, 2, 1, 8, 0, 0), Total = 20, Rank = 1 },
        new() { Id = 3, PlacedAt = Utc(2024, 2, 29, 12, 30, 15), ShippedAt = Utc(2024, 2, 29, 13, 0, 0), Total = 30, Rank = 2 },
        new() { Id = 4, PlacedAt = Utc(2024, 2, 29, 12, 45, 15), ShippedAt = Utc(2024, 3, 1, 0, 0, 0), Total = 40, Rank = 2 },
        new() { Id = 5, PlacedAt = Utc(2023, 1, 15, 7, 0, 0), Total = 50, Rank = 3 },
        new() { Id = 6, PlacedAt = Utc(2024, 7, 1, 0, 30, 0), ShippedAt = Utc(2024, 7, 2, 0, 0, 0), Total = 60, Rank = 4 },
        new() { Id = 7, PlacedAt = Utc(1969, 12, 31, 23, 0, 0), Total = 70, Rank = 5 }
    ];

    private static readonly DateTime February = new(2024, 2, 1);

    public static TheoryData<string, Func<IQueryable<Order>, IEnumerable>> Queries
    {
        get
        {
            var from = February;
            var utc = DateTime.SpecifyKind(February, DateTimeKind.Utc);
            var local = DateTime.SpecifyKind(February, DateTimeKind.Local);
            DateTime? optional = February;
            var months = new List<DateTime> { February, new(2024, 7, 1) };
            return new TheoryData<string, Func<IQueryable<Order>, IEnumerable>>
            {
                { "month", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "bare key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => g.Key) },
                { "result selector", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), (k, g) => new { k, Sum = g.Sum(o => o.Total) }) },
                { "element selector", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o => o.Total).Select(g => new { g.Key, Sum = g.Sum() }) },
                { "year", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, 1, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "day", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, o.PlacedAt.Day)).Select(g => new { g.Key, N = g.Count() }) },
                { "hour", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, o.PlacedAt.Day, o.PlacedAt.Hour, 0, 0)).Select(g => new { g.Key, N = g.Count() }) },
                { "second", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, o.PlacedAt.Day, o.PlacedAt.Hour, o.PlacedAt.Minute, o.PlacedAt.Second)).Select(g => new { g.Key, N = g.Count() }) },
                { "of a date", q => q.GroupBy(o => new DateTime(o.PlacedAt.Date.Year, o.PlacedAt.Date.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "optional date", q => q.Where(o => o.ShippedAt != null).GroupBy(o => new DateTime(o.ShippedAt!.Value.Year, o.ShippedAt.Value.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "in an anonymous key", q => q.GroupBy(o => new { Month = new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o.Rank }).Select(g => new { g.Key.Month, g.Key.Rank, N = g.Count() }) },
                { "whole anonymous key", q => q.GroupBy(o => new { Month = new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o.Rank }).Select(g => new { g.Key, N = g.Count() }) },
                { "bare anonymous key", q => q.GroupBy(o => new { Month = new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o.Rank }).Select(g => g.Key) },
                { "sorted before", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).OrderBy(g => g.Key).Select(g => new { g.Key, N = g.Count() }) },
                { "sorted after", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).OrderByDescending(r => r.Key) },
                { "having", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key >= from).Select(g => new { g.Key, N = g.Count() }) },
                { "having, utc", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key == utc).Select(g => new { g.Key, N = g.Count() }) },
                { "having, local", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key >= local).Select(g => new { g.Key, N = g.Count() }) },
                { "having, turned round", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => from < g.Key).Select(g => new { g.Key, N = g.Count() }) },
                { "having, literal", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key != new DateTime(2024, 2, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "having, nullable", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key == optional).Select(g => new { g.Key, N = g.Count() }) },
                { "last day of the year", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, 12, 31)).Select(g => new { g.Key, N = g.Count() }) },
                { "quarter", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, (o.PlacedAt.Month - 1) / 3 * 3 + 1, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "of a DateTimeOffset", q => q.GroupBy(o => new DateTime(o.SentAt.Year, o.SentAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "having, not", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => !(g.Key > from)).Select(g => new { g.Key, N = g.Count() }) },
                { "having, range", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key >= from && g.Key < from.AddMonths(6)).Select(g => new { g.Key, N = g.Count() }) },
                { "having, list", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => months.Contains(g.Key)).Select(g => new { g.Key, N = g.Count() }) },
                { "having, composite", q => q.GroupBy(o => new { Month = new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o.Rank }).Where(g => g.Key.Month > from).Select(g => new { g.Key.Month, N = g.Count() }) },
                { "filtered after", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).Where(r => r.Key == from) },
                { "filtered after, list", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).Where(r => months.Contains(r.Key)) },
                { "part of the key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key.Year, g.Key.Month, N = g.Count() }) },
                { "filtered by a part", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key.Year == 2024).Select(g => new { g.Key, N = g.Count() }) }
            };
        }
    }

    // Right, or refused: what may be refused is reported, and must not come back with another value or kind.
    public static TheoryData<string, Func<IQueryable<Order>, IEnumerable>> QueriesThatMayBeRefused
    {
        get
        {
            var from = February;
            var july = new DateTime(2024, 7, 1);
            var months = new List<DateTime> { February, july };
            var rows = new[] { new { Key = from, N = 2 } };
            var day = 31;
            return new TheoryData<string, Func<IQueryable<Order>, IEnumerable>>
            {
                { "having, Equals", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key.Equals(from)).Select(g => new { g.Key, N = g.Count() }) },
                { "having, CompareTo", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key.CompareTo(from) > 0).Select(g => new { g.Key, N = g.Count() }) },
                { "having, whole key", q => q.GroupBy(o => new { Month = new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o.Rank }).Where(g => g.Key == new { Month = from, Rank = 2 }).Select(g => new { g.Key.Month, N = g.Count() }) },
                { "having, difference", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => (g.Key - from).TotalDays > 1).Select(g => new { g.Key, N = g.Count() }) },
                { "compared in the result", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, New = g.Key >= from, Text = g.Key >= from ? "new" : "old" }) },
                { "filtered by a projected computed key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { End = g.Key.AddMonths(1), N = g.Count() }).Where(r => r.End > from) },
                { "filtered by a projected conditional", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = g.Count() > 1 ? g.Key : (DateTime?)null, N = g.Count() }).Where(r => r.K == from) },
                { "filtered after Distinct", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key }).Distinct().Where(r => r.Key > from) },
                { "filtered nested", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { In = new { g.Key }, N = g.Count() }).Where(r => r.In.Key > from) },
                { "coalesced", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = (g.Count() > 1 ? g.Key : (DateTime?)null) ?? from }) },
                { "conditional over the key and a value", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = g.Count() > 1 ? g.Key : from }) },
                { "conditional over a value and the key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = g.Count() > 1 ? from : g.Key }) },
                { "two kinds, distinct", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = (g.Count() > 1 ? g.Key : g.Max(o => o.PlacedAt)) }).Distinct() },
                { "two kinds, grouped again", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = (g.Count() > 1 ? g.Key : g.Max(o => o.PlacedAt)), N = g.Count() }).GroupBy(r => r.K).Select(g => new { g.Key, N = g.Count() }) },
                { "two kinds, moved", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = (g.Count() > 1 ? g.Key : g.Max(o => o.PlacedAt)).AddMonths(1) }) },
                { "two kinds, date", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = (g.Count() > 1 ? g.Key : g.Max(o => o.PlacedAt)).Date }) },
                { "two kinds, greatest", q => new[] { q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => (g.Count() > 1 ? g.Key : g.Max(o => o.PlacedAt))).Max() } },
                { "key or value, distinct", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = g.Count() > 1 ? g.Key : from }).Distinct() },
                { "key or value, listed", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => months.Contains(g.Count() > 1 ? g.Key : from)).Select(g => new { g.Key, N = g.Count() }) },
                { "key or value, sorted", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).OrderBy(g => g.Count() > 1 ? g.Key : july).Select(g => g.Key).Take(2) },
                { "key or value, compared", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => (g.Count() > 1 ? g.Key : from) == from).Select(g => new { g.Key, N = g.Count() }) },
                { "array of keys", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { D = new[] { g.Key, g.Key.AddMonths(1) } }) },
                { "greatest of an array of keys", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { M = new[] { g.Key, g.Key.AddMonths(1) }.Max() }) },
                { "filtered by the greatest of an array", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new[] { g.Key, from }.Max() > from).Select(g => g.Key) },
                { "filtered by an array", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new[] { g.Key, july }.Contains(from)).Select(g => g.Key) },
                { "filtered by an array of values", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new[] { from, july }.Contains(g.Key)).Select(g => g.Key) },
                { "object in a list of objects", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => rows.Contains(new { g.Key, N = g.Count() })).Select(g => g.Key) },
                { "objects compared", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new { g.Key, N = g.Count() }.Equals(new { Key = from, N = 2 })).Select(g => g.Key) },
                { "row compared", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).Where(r => r.Equals(new { Key = from, N = 2 })) },
                { "row in a list", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).Where(r => rows.Contains(r)) },
                { "conditional over objects", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = g.Count() > 1 ? new { g.Key } : new { Key = from } }) },
                { "ticks of the key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key.Ticks, N = g.Count() }) },
                { "time since the key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, D = g.Max(o => o.PlacedAt) - g.Key }) },
                { "grouped again, greatest", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).GroupBy(r => r.N).Select(g => new { g.Key, Last = g.Max(r => r.Key) }) },
                { "grouped again, having", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).GroupBy(r => r.N).Where(g => g.Max(r => r.Key) > from).Select(g => new { g.Key, N = g.Count() }) },
                { "grouped again, list", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).GroupBy(r => r.N).Select(g => new { g.Key, L = g.OrderBy(r => r.Key).Select(r => r.Key).ToList() }) },
                { "grouped again, first", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).GroupBy(r => r.N).Select(g => new { g.Key, F = g.OrderBy(r => r.Key).Select(r => r.Key).First() }) },
                { "grouped again, count of late", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).GroupBy(r => r.N).Select(g => new { g.Key, N = g.Count(r => r.Key > from) }) },
                { "grouped again, distinct count", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).GroupBy(r => r.N).Select(g => new { g.Key, N = g.Select(r => r.Key).Distinct().Count() }) },
                { "server clock", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key < DateTime.UtcNow).Select(g => new { g.Key, N = g.Count() }) },
                { "server local clock", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key < DateTime.Now.AddMonths(-1)).Select(g => new { g.Key, N = g.Count() }) },
                { "joined", q => q.Join(q, o => o.Id, i => i.Id, (o, i) => new { o, i }).GroupBy(x => new DateTime(x.i.PlacedAt.Year, x.i.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "left joined", q => q.GroupJoin(q.Where(i => i.Id > 3), o => o.Id, i => i.Id, (o, l) => new { o, l }).SelectMany(x => x.l.DefaultIfEmpty(), (x, i) => new { x.o, i }).Where(x => x.i != null).GroupBy(x => new DateTime(x.i!.PlacedAt.Year, x.i.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "groups of entities", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, L = g.OrderBy(o => o.Id).ToList() }) },
                { "first of the group", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, F = g.OrderBy(o => o.Id).Select(o => o.PlacedAt).First() }) },
                { "end of the month", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { End = g.Key.AddMonths(1), N = g.Count() }) },
                { "filtered by a computed key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key.AddMonths(1) > from).Select(g => new { g.Key, N = g.Count() }) },
                { "date of the key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key.Date, N = g.Count() }) },
                { "conditional key", q => q.GroupBy(o => o.Rank > 2 ? new DateTime(o.PlacedAt.Year, 1, 1) : new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "conditional key of two kinds", q => q.GroupBy(o => o.Rank > 2 ? o.PlacedAt : new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "moved key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1).AddMonths(1)).Select(g => new { g.Key, N = g.Count() }) },
                { "nullable key", q => q.GroupBy(o => (DateTime?)new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "optional key", q => q.GroupBy(o => o.ShippedAt == null ? (DateTime?)null : new DateTime(o.ShippedAt.Value.Year, o.ShippedAt.Value.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "kind given", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1, 0, 0, 0, DateTimeKind.Utc)).Select(g => new { g.Key, N = g.Count() }) },
                { "millisecond", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1, 0, 0, 0, o.PlacedAt.Millisecond)).Select(g => new { g.Key, N = g.Count() }) },
                { "greatest key", q => new[] { q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => g.Key).Max() } },
                { "least key by selector", q => new[] { q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).Min(r => r.Key) } },
                { "greatest key of the groups", q => new[] { q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Max(g => g.Key) } },
                { "first key", q => new[] { q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => g.Key).OrderBy(k => k).First() } },
                { "nested construction", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { In = new { g.Key }, N = g.Count() }) },
                { "record", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new Row(g.Key, g.Count())) },
                { "initialized", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new Dto { Month = g.Key, N = g.Count() }) },
                { "record key", q => q.GroupBy(o => new Row(new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o.Rank)).Select(g => new { g.Key.Month, N = g.Count() }) },
                { "whole record key", q => q.GroupBy(o => new Row(new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o.Rank)).Select(g => new { g.Key, N = g.Count() }) },
                { "distinct keys", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key }).Distinct() },
                { "grouped again", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).GroupBy(r => r.Key).Select(g => new { g.Key, N = g.Sum(r => r.N) }) },
                { "grouped again by a part", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).GroupBy(r => r.Key.Year).Select(g => new { g.Key, N = g.Max(r => r.Key) }) },
                { "after a Select", q => q.Select(o => new { Month = new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o.Total }).GroupBy(r => r.Month).Select(g => new { g.Key, Sum = g.Sum(r => r.Total) }) },
                { "projected again", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).Select(r => new { r.Key, r.N }) },
                { "projected again, bare", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).Select(r => r.Key) },
                { "concatenated with dates", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { D = g.Key }).Concat(q.GroupBy(o => o.PlacedAt.Date).Select(g => new { D = g.Key })) },
                { "concatenated with dates, turned round", q => q.GroupBy(o => o.PlacedAt.Date).Select(g => new { D = g.Key }).Concat(q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { D = g.Key })) },
                { "concatenated alike", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { D = g.Key }).Concat(q.GroupBy(o => new DateTime(o.PlacedAt.Year, 1, 1)).Select(g => new { D = g.Key })) },
                { "boxed", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = (object)g.Key, N = g.Count() }) },
                { "nullable cast of the key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = (DateTime?)g.Key, N = g.Count() }) },
                { "conditional over the key", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = g.Count() > 1 ? g.Key : (DateTime?)null, N = g.Count() }) },
                { "key as text", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { K = g.Key.ToString("yyyy-MM", CultureInfo.InvariantCulture), N = g.Count() }) },
                { "key compared with a stored date", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key == g.Min(o => o.PlacedAt)).Select(g => new { g.Key, N = g.Count() }) },
                { "count of late orders", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count(o => o.PlacedAt > g.Key) }) },
                { "aggregate of a constructed date", q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, Last = g.Max(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)) }) },
                { "list of constructed dates", q => q.GroupBy(o => o.PlacedAt.Year).Select(g => new { g.Key, L = g.OrderBy(o => o.Id).Select(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).ToList() }) },
                { "captured day", q => q.Where(o => o.PlacedAt.Month == 1).GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, day)).Select(g => new { g.Key, N = g.Count() }) },
                { "parts of two dates", q => q.Where(o => o.ShippedAt != null).GroupBy(o => new DateTime(o.PlacedAt.Year, o.ShippedAt!.Value.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "local date", q => q.GroupBy(o => new DateTime(o.LocalAt.Year, o.LocalAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) }
            };
        }
    }

    // .NET throws for a date that doesn't exist, where $dateFromParts carries it over into the next month or year.
    public static TheoryData<string, Func<IQueryable<Order>, IEnumerable>> QueriesOfDatesThatDoNotExist
    {
        get
        {
            var month = 13;
            return new TheoryData<string, Func<IQueryable<Order>, IEnumerable>>
            {
                { "stored month", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.Rank, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "day of another month", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, 2, o.PlacedAt.Day)).Select(g => new { g.Key, N = g.Count() }) },
                { "31st of every month", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 31)).Select(g => new { g.Key, N = g.Count() }) },
                { "part that overflows", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year * 2000000 / 2000000, 1, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "29 February of every year", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, 2, 29)).Select(g => new { g.Key, N = g.Count() }) },
                { "captured month", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "null date", q => q.GroupBy(o => new DateTime(o.ShippedAt!.Value.Year, o.ShippedAt.Value.Month, 1)).Select(g => new { g.Key, N = g.Count() }) }
            };
        }
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void Groups_by_a_constructed_date_as_over_objects(string name, Func<IQueryable<Order>, IEnumerable> query)
    {
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode, name);
            Assert.Equal(Rows(query(Orders.AsQueryable())), Rows(query(db.Entities)));
        }
    }

    [Theory]
    [MemberData(nameof(QueriesThatMayBeRefused))]
    public void Is_right_or_refused(string name, Func<IQueryable<Order>, IEnumerable> query)
    {
        Assert.SkipUnless(
            database.TestServer.SupportsSortArray || name is not ("groups of entities" or "first of the group"),
            "Sorting the elements needs $sortArray (server 5.2+).");

        using var db = CreateContext(MongoQueryProvider.NativeOnly, name);
        List<string> actual;
        try
        {
            actual = Rows(query(db.Entities));
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
        {
            Assert.Contains("translat", exception.Message);
            TestContext.Current.TestOutputHelper?.WriteLine($"REFUSED {name}: {exception.Message.Split('\n')[0]}");
            return;
        }

        Assert.Equal(Rows(query(Orders.AsQueryable())), actual);
        TestContext.Current.TestOutputHelper?.WriteLine($"RIGHT {name}");
    }

    [Theory]
    [MemberData(nameof(QueriesOfDatesThatDoNotExist))]
    public void Never_carries_a_date_over(string name, Func<IQueryable<Order>, IEnumerable> query)
    {
        Assert.ThrowsAny<Exception>(() => Rows(query(Orders.AsQueryable())));

        using var db = CreateContext(MongoQueryProvider.NativeOnly, name);
        Assert.ThrowsAny<Exception>(() => Rows(query(db.Entities)));
    }

    // The driver would compare the key in local time, which no test shows on a computer in UTC.
    public static TheoryData<string, Func<IQueryable<Order>, IEnumerable>> QueriesOfBareValuesThatCannotBeTranslated
    {
        get
        {
            var from = February;
            var july = new DateTime(2024, 7, 1);
            var rows = new[] { new { Key = from, N = 2 } };
            return new TheoryData<string, Func<IQueryable<Order>, IEnumerable>>
            {
                { "array", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new[] { g.Key, july }.Contains(from)).Select(g => g.Key) },
                { "object in a list of objects", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => rows.Contains(new { g.Key, N = g.Count() })).Select(g => g.Key) },
                { "objects compared", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new { g.Key, N = g.Count() }.Equals(new { Key = from, N = 2 })).Select(g => g.Key) },
                { "bare count", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new[] { g.Key, july }.Contains(from)).Select(g => g.Count()) },
                { "list of the group", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new[] { g.Key, july }.Contains(from)).Select(g => g.Select(o => o.Id).ToList()) },
                { "first entity of the group", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new[] { g.Key, july }.Contains(from)).Select(g => g.OrderBy(o => o.Id).First()) },
                { "key or a value", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => (g.Count() > 1 ? g.Key : from) == from).Select(g => g.Key) },
                { "whole key", q => q.GroupBy(o => new { Month = new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1), o.Rank }).Where(g => g.Key == new { Month = from, Rank = 2 }).Select(g => g.Key) },
                { "sorted", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).OrderBy(g => g.Count() > 1 ? g.Key : july).Select(g => g.Key).Take(2) },
                { "after the Select", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => g.Key).Where(k => new[] { k, july }.Contains(from)) },
                { "after Distinct", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => g.Key).Distinct().Where(k => new[] { k, july }.Contains(from)) },
                { "first", q => new[] { q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new[] { g.Key, july }.Contains(from)).Select(g => g.Key).First() } },
                { "concatenated", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => g.Key).Concat(q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => new[] { g.Key, july }.Contains(from)).Select(g => g.Key)) },
                { "grouped again", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => g.Key).Where(k => new[] { k, july }.Contains(from)).GroupBy(k => k.Year).Select(g => new { g.Key, N = g.Count() }) }
            };
        }
    }

    [Theory]
    [MemberData(nameof(QueriesOfBareValuesThatCannotBeTranslated))]
    public void Does_not_fall_back_for_bare_values(string name, Func<IQueryable<Order>, IEnumerable> query)
    {
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode, "bare " + name);
            Assert.Contains("could not be translated", Assert.ThrowsAny<InvalidOperationException>(() => Rows(query(db.Entities))).Message);
        }
    }

    [Fact]
    public void Falls_back_for_an_aggregate_or_objects()
    {
        using var db = CreateContext(MongoQueryProvider.Native, nameof(Falls_back_for_an_aggregate_or_objects));
        var groups = db.Entities.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Where(g => g.Key < DateTime.UtcNow);

        Assert.Equal(5, groups.Select(g => g.Key).Count());
        Assert.Equal(5, groups.Select(g => new { g.Key, N = g.Count() }).ToList().Count);
    }

    public static TheoryData<string, Func<IQueryable<Order>, IEnumerable>> QueriesWithAVariable
    {
        get
        {
            var from = February;
            var (year, month, day, last, hour) = (2024, 2, 15, 31, 7);
            return new TheoryData<string, Func<IQueryable<Order>, IEnumerable>>
            {
                { "year from a variable", q => q.GroupBy(o => new DateTime(year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "month from a variable", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "day from a variable", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, day)).Select(g => new { g.Key, N = g.Count() }) },
                { "computed variable", q => q.GroupBy(o => new DateTime(year - 1, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "year and month from variables", q => q.Where(o => o.PlacedAt.Day < 30).GroupBy(o => new DateTime(year, month, o.PlacedAt.Day)).Select(g => new { g.Key, N = g.Count() }) },
                { "same day of another year", q => q.GroupBy(o => new DateTime(year, o.PlacedAt.Month, o.PlacedAt.Day)).Select(g => new { g.Key, N = g.Count() }) },
                { "last day, only of January", q => q.Where(o => o.PlacedAt.Month == 1).GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, last)).Select(g => new { g.Key, N = g.Count() }) },
                { "hour from a variable", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, o.PlacedAt.Day, hour, o.PlacedAt.Minute, 0)).Select(g => new { g.Key, N = g.Count() }) },
                { "millisecond from a variable", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, 1, 1, 0, 0, 0, hour)).Select(g => new { g.Key, N = g.Count() }) },
                { "variable, bare key", q => q.GroupBy(o => new DateTime(year, o.PlacedAt.Month, 1)).Select(g => g.Key) },
                { "variable, filtered and sorted", q => q.GroupBy(o => new DateTime(year, o.PlacedAt.Month, 1)).Where(g => g.Key >= from).OrderBy(g => g.Key).Select(g => new { g.Key, N = g.Count() }) },
                { "variable, in an anonymous key", q => q.GroupBy(o => new { Month = new DateTime(year, o.PlacedAt.Month, 1), o.Rank }).Select(g => new { g.Key, N = g.Count() }) },
                { "variable, grouped again", q => q.GroupBy(o => new DateTime(year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).GroupBy(r => r.Key.Month).Select(g => new { g.Key, N = g.Sum(r => r.N) }) },
                { "variable, optional date", q => q.Where(o => o.ShippedAt != null).GroupBy(o => new DateTime(year, o.ShippedAt!.Value.Month, 1)).Select(g => new { g.Key, N = g.Count() }) }
            };
        }
    }

    public static TheoryData<string, Func<IQueryable<Order>, IEnumerable>> QueriesWithAVariableThatMakesNoDate
    {
        get
        {
            var (year, month, last, hour, zero, large, huge) = (2023, 13, 31, 24, 0, 10_000, int.MaxValue);
            return new TheoryData<string, Func<IQueryable<Order>, IEnumerable>>
            {
                { "month 13 from a variable", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "month 0 from a variable", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, zero, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "year 0 from a variable", q => q.GroupBy(o => new DateTime(zero, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "year 10000 from a variable", q => q.GroupBy(o => new DateTime(large, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
                { "last day from a variable", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, last)).Select(g => new { g.Key, N = g.Count() }) },
                { "29 February in another year", q => q.GroupBy(o => new DateTime(year, o.PlacedAt.Month, o.PlacedAt.Day)).Select(g => new { g.Key, N = g.Count() }) },
                { "hour 24 from a variable", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, o.PlacedAt.Day, hour, 0, 0)).Select(g => new { g.Key, N = g.Count() }) },
                { "month too large for the server", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, huge, 1)).Select(g => new { g.Key, N = g.Count() }) }
            };
        }
    }

    [Theory]
    [MemberData(nameof(QueriesWithAVariable))]
    public void Groups_by_a_date_with_a_variable_as_over_objects(string name, Func<IQueryable<Order>, IEnumerable> query)
        => Groups_by_a_constructed_date_as_over_objects(name, query);

    [Theory]
    [MemberData(nameof(QueriesWithAVariableThatMakesNoDate))]
    public void Throws_for_a_variable_that_makes_no_date_if_a_row_is_grouped(string name, Func<IQueryable<Order>, IEnumerable> query)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Rows(query(Orders.AsQueryable())));
        Assert.Empty(Rows(query(Orders.Where(o => o.Id > 99).AsQueryable())));

        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode, name);
            Assert.Throws<MongoCommandException>(() => Rows(query(db.Entities)));
            Assert.Empty(Rows(query(db.Entities.Where(o => o.Id > 99))));
        }
    }

    // The server would evaluate it once, before it reads a row, and fail even for a date that exists.
    [Fact]
    public void Does_not_translate_a_date_with_a_variable_and_no_part_of_a_row()
    {
        var (year, month) = (2024, 2);
        AssertFallsBack("clock", q => q.GroupBy(o => new DateTime(DateTime.UtcNow.Year, month, 1)).Select(g => new { g.Key, N = g.Count() }));
        AssertFallsBack("clock in a composite key", q => q.GroupBy(o => new { P = new DateTime(DateTime.UtcNow.Year, month, 1), o.Rank }).Select(g => new { g.Key.P, N = g.Count() }));
        AssertFallsBack("projected variable", q => q.Select(o => new { o.Rank, Year = year }).GroupBy(r => new DateTime(r.Year, 1, 1)).Select(g => new { g.Key, N = g.Count() }));

        void AssertFallsBack(string name, Func<IQueryable<Order>, IEnumerable> query)
        {
            using (var db = CreateContext(MongoQueryProvider.NativeOnly, name))
                Assert.Contains("could not be translated", Assert.ThrowsAny<InvalidOperationException>(() => Rows(query(db.Entities))).Message);

            using (var db = CreateContext(MongoQueryProvider.Native, name))
                // Not the keys: the driver takes the date for a local time.
                Assert.Equal(Rows(query(Orders.AsQueryable())).Count, Rows(query(db.Entities)).Count);
        }
    }

    [Fact]
    public void Does_not_read_a_null_variable_as_a_date()
    {
        var cast = EF.CompileQuery((SingleEntityDbContext<Order> context, int? year) =>
            context.Entities.GroupBy(o => new DateTime((int)year!, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }));
        var value = EF.CompileQuery((SingleEntityDbContext<Order> context, int? year) =>
            context.Entities.GroupBy(o => new DateTime(year!.Value, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }));
        using var db = CreateContext(MongoQueryProvider.NativeOnly, nameof(Does_not_read_a_null_variable_as_a_date));

        Assert.ThrowsAny<InvalidOperationException>(() => cast(db, null).ToList());
        Assert.ThrowsAny<InvalidOperationException>(() => value(db, null).ToList());
        Assert.Equal(4, value(db, 2024).ToList().Count);
    }

    public static TheoryData<string, Func<IQueryable<Order>, IEnumerable>> QueriesWithADayThatExistsInEveryRow
        => new()
        {
            { "31st of longer months", q => q.Where(o => o.PlacedAt.Month == 1 || o.PlacedAt.Month == 7).GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 31)).Select(g => new { g.Key, N = g.Count() }) },
            { "30th except of February", q => q.Where(o => o.PlacedAt.Month != 2).GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 30)).Select(g => g.Key) },
            { "29 February of leap years", q => q.Where(o => o.PlacedAt.Year == 2024).GroupBy(o => new DateTime(o.PlacedAt.Year, 2, 29)).Select(g => new { g.Key, N = g.Count() }) },
            { "same day of March", q => q.GroupBy(o => new DateTime(o.PlacedAt.Year, 3, o.PlacedAt.Day)).Select(g => new { g.Key, N = g.Count() }) }
        };

    [Theory]
    [MemberData(nameof(QueriesWithADayThatExistsInEveryRow))]
    public void Groups_by_a_day_that_not_every_month_has(string name, Func<IQueryable<Order>, IEnumerable> query)
        => Groups_by_a_constructed_date_as_over_objects(name, query);

    [Fact]
    public void Checks_a_variable_each_time_the_query_runs()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly, nameof(Checks_a_variable_each_time_the_query_runs));

        Assert.Equal([new(2023, 2, 10), new(2023, 7, 10)], Keys(2023, 10));
        Assert.Equal([new(2022, 2, 28), new(2022, 7, 28)], Keys(2022, 28));
        Assert.Contains("There is no such date: 2023-2-29", Assert.Throws<MongoCommandException>(() => Keys(2023, 29)).Message);
        Assert.Equal([new(2024, 2, 29), new(2024, 7, 29)], Keys(2024, 29));

        List<DateTime> Keys(int year, int day)
            => db.Entities.Where(o => o.PlacedAt.Month == 2 || o.PlacedAt.Month == 7)
                .GroupBy(o => new DateTime(year, o.PlacedAt.Month, day)).OrderBy(g => g.Key).Select(g => g.Key).ToList();
    }

    [Fact]
    public void Select_Distinct_and_GroupBy_agree()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly, nameof(Select_Distinct_and_GroupBy_agree));

        var selected = db.Entities.Select(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).ToList();
        var distinct = db.Entities.Select(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Distinct().ToList();
        var grouped = db.Entities.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => g.Key).ToList();

        Assert.Equal(5, grouped.Count);
        Assert.Equal(Rows(selected.Distinct()), Rows(distinct));
        Assert.Equal(Rows(distinct), Rows(grouped));
        Assert.All(grouped, key => Assert.Equal(DateTimeKind.Unspecified, key.Kind));
    }

    // Every value with its kind; the order of the groups isn't defined unless the query sorts, which "sorted" checks below.
    private static List<string> Rows(IEnumerable rows)
        => rows.Cast<object?>().Select(Describe).OrderBy(r => r, StringComparer.Ordinal).ToList();

    [Fact]
    public void Sorts_by_the_key()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly, nameof(Sorts_by_the_key));

        Assert.Equal(
            Orders.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).OrderByDescending(g => g.Key).Select(g => g.Key),
            db.Entities.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).OrderByDescending(g => g.Key).Select(g => g.Key).ToList());
        Assert.Equal(
            Orders.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).OrderBy(r => r.Key),
            db.Entities.GroupBy(o => new DateTime(o.PlacedAt.Year, o.PlacedAt.Month, 1)).Select(g => new { g.Key, N = g.Count() }).OrderBy(r => r.Key).ToList());
    }

    private static string Describe(object? value)
        => value switch
        {
            null => "null",
            DateTime date => $"{date:O} {date.Kind}",
            DateTimeOffset sent => sent.ToString("O", CultureInfo.InvariantCulture),
            string text => text,
            IEnumerable items => "[" + string.Join(", ", items.Cast<object?>().Select(Describe)) + "]",
            _ when value.GetType().IsPrimitive || value is decimal => Convert.ToString(value, CultureInfo.InvariantCulture)!,
            _ => "{" + string.Join(", ", value.GetType().GetProperties().Select(p => p.Name + "=" + Describe(p.GetValue(value)))) + "}"
        };

    private SingleEntityDbContext<Order> CreateContext(MongoQueryProvider mode, string name)
    {
        var collection = database.NewCollection<Order>(prefix: $"{mode}_{name.Replace(' ', '_').Replace(",", "")}");
        collection.Seed(Orders);
        return SingleEntityDbContext.Create(
            collection,
            b => b.Entity<Order>().Property(o => o.LocalAt).HasDateTimeKind(DateTimeKind.Local),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });
    }

    private static DateTime Utc(int year, int month, int day, int hour, int minute, int second)
        => new(year, month, day, hour, minute, second, DateTimeKind.Utc);

    public class Order
    {
        public int Id { get; set; }
        public DateTime PlacedAt { get; set; }
        public DateTime? ShippedAt { get; set; }
        public DateTime LocalAt { get; set; } = new(2024, 5, 31, 23, 30, 0, DateTimeKind.Local);
        public DateTimeOffset SentAt { get; set; } = new(2024, 6, 30, 23, 30, 0, TimeSpan.FromHours(2));
        public int Total { get; set; }
        public int Rank { get; set; }
    }

    public record Row(DateTime Month, int N);

    public class Dto
    {
        public DateTime Month { get; set; }
        public int N { get; set; }
    }
}
