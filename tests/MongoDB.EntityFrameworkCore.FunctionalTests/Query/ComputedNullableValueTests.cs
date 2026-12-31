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
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>.Value</c> and <c>.HasValue</c> of a nullable that isn't a stored value (#566): a key or an aggregate of a group, a computed value, a cast or a part of
/// a date. A null leaves the row out of a filter, as for the <c>.Value</c> of a stored value, where C# throws. So a query that meets a null is compared
/// with the same query over objects without the <c>.Value</c>, and any other with itself.
/// </summary>
public class ComputedNullableValueTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Guid Tag = new("00000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Stamp = new(2020, 1, 2, 3, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Day = new(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Dictionary<string, (Func<IQueryable<Order>, object?> Query, Func<IQueryable<Order>, object?> Expected)> Shapes = new()
    {
        // Computed over the rows of a SelectMany (#577)
        ["many_computed"] = Same(q => q.Where(o => o.Score != null).SelectMany(o => o.Lines, (o, l) => o.Score!.Value + l.Qty)),
        ["many_computed_nullable"] = Same(q => q.SelectMany(o => o.Lines, (o, l) => new { o.Id, V = o.Score + l.Qty, W = l.Disc + 1 })),
        ["many_computed_where"] = Same(q => q.Where(o => o.Score != null).SelectMany(o => o.Lines, (o, l) => new { o.Id, V = o.Score!.Value + l.Qty }).Where(x => x.V > 3)),
        ["many_computed_distinct"] = Same(q => q.Where(o => o.Score != null).SelectMany(o => o.Lines, (o, l) => o.Score!.Value + l.Qty).Distinct()),
        ["many_computed_sum"] = Same(q => q.Where(o => o.Score != null).SelectMany(o => o.Lines, (o, l) => o.Score!.Value + l.Qty).Sum()),
        ["many_computed_group_by"] = Same(q => q.Where(o => o.Score != null).SelectMany(o => o.Lines, (o, l) => new { o.Name, V = o.Score!.Value + l.Qty }).GroupBy(x => x.Name).Select(g => new { g.Key, S = g.Sum(x => x.V) })),

        ["many_computed_average"] = Same(q => q.Where(o => o.Score != null).SelectMany(o => o.Lines, (o, l) => o.Score!.Value + l.Qty).Average()),
        ["many_computed_distinct_max"] = Same(q => q.Where(o => o.Score != null).SelectMany(o => o.Lines, (o, l) => new { o.Name, V = o.Score!.Value + l.Qty }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, S = g.Max(x => x.V) })),
        ["many_computed_distinct_average"] = Same(q => q.Where(o => o.Score != null).SelectMany(o => o.Lines, (o, l) => new { o.Name, V = o.Score!.Value + l.Qty }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, S = g.Average(x => x.V) })),
        ["many_computed_distinct_count"] = Same(q => q.Where(o => o.Score != null).SelectMany(o => o.Lines, (o, l) => new { o.Name, V = o.Score!.Value + l.Qty }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, S = g.Count(x => x.V > 3) })),

        // Null for a missing joined document too, and refused for that (#580)
        ["reference_computed_max"] = Same(q => q.Where(o => o.Score != null && o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Max()),
        ["reference_computed_min"] = Same(q => q.Where(o => o.Score != null && o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Min()),
        ["reference_computed_concat_max"] = Same(q => q.Where(o => o.Score != null && o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Concat(q.Where(o => o.Score != null && o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0))).Max()),
        ["reference_computed_concat_min"] = Same(q => q.Where(o => o.Score != null && o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Concat(q.Select(o => o.Rank)).Min()),
        ["reference_computed_concat_max_second"] = Same(q => q.Select(o => o.Rank).Concat(q.Where(o => o.Score != null && o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0))).Max()),
        ["left_join_computed_max"] = Same(q => (from o in q.Where(o => o.Score != null) join p in q on o.Id equals p.Id into j from p in j.DefaultIfEmpty() select o.Score!.Value + Math.Max(p.Rank, 0)).Max()),
        ["many_computed_nullable_intersect"] = Same(q => q.Select(o => new { o.Id, V = (int?)2 }).Intersect(q.SelectMany(o => o.Lines, (o, l) => new { o.Id, V = o.Score + l.Qty }))),

        // The distinct values of a group (#577)
        ["group_distinct_count"] = Same(q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Score != null).Select(o => o.Score).Distinct().Count() })),
        ["group_distinct_count_filtered_rows"] = Same(q => q.Where(o => o.Score != null).GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score).Distinct().Count() })),
        ["group_distinct_count_guarded"] = Same(q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score != null ? o.Score.Value : 0).Distinct().Count() })),
        ["group_distinct_count_where"] = Same(q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Score != null).Select(o => o.Score!.Value).Distinct().Count() })),
        ["group_distinct_count_where_has_value"] = Same(q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Score.HasValue && o.Rank > 0).Select(o => o.Score!.Value).Distinct().Count() })),
        ["group_distinct_count_where_less"] = Same(q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Score < 3).Select(o => o.Score!.Value).Distinct().Count() })),
        ["group_distinct_count_where_equal"] = Same(q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Score == 2).Select(o => o.Score!.Value).Distinct().Count() })),
        ["group_distinct_count_where_value"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Score!.Value < 3).Select(o => o.Score!.Value).Distinct().Count() }), q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Score < 3).Select(o => o.Score!.Value).Distinct().Count() })),
        ["group_distinct_count_where_rows"] = Same(q => q.Where(o => o.Score != null).GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score!.Value).Distinct().Count() })),
        ["group_distinct_count_where_rows_less"] = Same(q => q.Where(o => o.Score < 3 && o.Id > 0).GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => new { V = o.Score!.Value + 1 }).Distinct().Count() })),
        // Both are null in one row.
        ["group_distinct_count_where_two_fields"] = Same(q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, N = g.Where(o => o.Score <= o.CustomerId).Select(o => o.Score!.Value).Distinct().Count() })),
        ["group_distinct_count_where_two_fields_reversed"] = Same(q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, N = g.Where(o => o.CustomerId >= o.Score).Select(o => o.Score!.Value).Distinct().Count() })),
        ["group_distinct_count_coalesced"] = Same(q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score ?? 0).Distinct().Count() })),
        ["group_distinct_count_object"] = Same(q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => new { o.Rank, o.Score }).Distinct().Count() })),
        ["group_distinct_count_required"] = Same(q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Rank + 1).Distinct().Count() })),
        ["group_distinct_max"] = Same(q => q.Where(o => o.Score != null).GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score!.Value).Distinct().Max() })),
        ["group_distinct_sum"] = Same(q => q.Where(o => o.Score != null).GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score!.Value).Distinct().Sum() })),

        // A key of a group
        ["key_where"] = (q => Keys(q).Where(x => x.Key!.Value > 1), q => Keys(q).Where(x => x.Key > 1)),
        ["key_where_less"] = (q => Keys(q).Where(x => x.Key!.Value < 2), q => Keys(q).Where(x => x.Key < 2)),
        ["key_where_equal"] = (q => Keys(q).Where(x => x.Key!.Value == 2), q => Keys(q).Where(x => x.Key == 2)),
        ["key_where_two_members"] = (q => Keys(q).Where(x => x.Key!.Value > x.N), q => Keys(q).Where(x => x.Key > x.N)),
        ["key_where_computed"] = (q => Keys(q).Where(x => x.Key!.Value * 2 > 2), q => Keys(q).Where(x => x.Key * 2 > 2)),
        ["key_where_guarded"] = Same(q => Keys(q).Where(x => x.Key.HasValue && x.Key.Value < 3)),
        ["key_where_contains"] = (q => { var l = new[] { 1, 3 }; return Keys(q).Where(x => l.Contains(x.Key!.Value)); }, q => Keys(q).Where(x => x.Key == 1 || x.Key == 3)),
        ["key_count"] = (q => Keys(q).Count(x => x.Key!.Value < 3), q => Keys(q).Count(x => x.Key < 3)),
        ["key_any"] = (q => Keys(q).Any(x => x.Key!.Value < 1), q => Keys(q).Any(x => x.Key < 1)),
        ["key_sum"] = Same(q => Keys(q.Where(o => o.Score != null)).Sum(x => x.Key!.Value)),
        ["key_max"] = Same(q => Keys(q.Where(o => o.Score != null)).Max(x => x.Key!.Value)),
        ["key_min"] = Same(q => Keys(q.Where(o => o.Score != null)).Min(x => x.Key!.Value)),
        ["key_average"] = Same(q => Keys(q.Where(o => o.Score != null)).Average(x => x.Key!.Value)),
        ["key_sum_nullable"] = (q => Keys(q).Sum(x => (int?)x.Key!.Value), q => Keys(q).Sum(x => x.Key)),
        ["key_order_by"] = Same(q => Keys(q.Where(o => o.Score != null)).OrderByDescending(x => x.Key!.Value).Take(2)),
        ["key_group_by"] = Same(q => Keys(q.Where(o => o.Score != null)).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["key_select"] = Same(q => Keys(q.Where(o => o.Score != null)).Select(x => new { V = x.Key!.Value, x.N })),
        ["key_select_computed"] = Same(q => Keys(q.Where(o => o.Score != null)).Select(x => new { V = x.Key!.Value + 1 })),
        ["key_bare_where"] = (q => q.GroupBy(o => o.Score).Select(g => g.Key).Where(x => x!.Value > 1), q => q.GroupBy(o => o.Score).Select(g => g.Key).Where(x => x > 1)),
        ["key_bare_sum"] = Same(q => q.Where(o => o.Score != null).GroupBy(o => o.Score).Select(g => g.Key).Sum(x => x!.Value)),
        ["key_member_where"] = (
            q => q.GroupBy(o => new { o.Score, o.Name }).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Score!.Value > 1),
            q => q.GroupBy(o => new { o.Score, o.Name }).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Score > 1)),
        ["key_decimal"] = (
            q => q.GroupBy(o => o.Price).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value > 1.5m),
            q => q.GroupBy(o => o.Price).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key > 1.5m)),
        ["key_date"] = (
            q => q.GroupBy(o => o.Sent).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value > Day),
            q => q.GroupBy(o => o.Sent).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key > Day)),
        ["key_bool"] = (
            q => q.GroupBy(o => o.Paid).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value),
            q => q.GroupBy(o => o.Paid).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key == true)),
        ["key_not_bool"] = (
            q => q.GroupBy(o => o.Paid).Select(g => new { g.Key, N = g.Count() }).Where(x => !x.Key!.Value),
            q => q.GroupBy(o => o.Paid).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key == false)),

        ["key_enum"] = (q => q.GroupBy(o => o.Level).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value == Level.High), q => q.GroupBy(o => o.Level).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key == Level.High)),
        ["key_enum_order"] = (q => q.GroupBy(o => o.Level).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value > Level.Low), q => q.GroupBy(o => o.Level).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key > Level.Low)),
        ["key_text"] = (q => q.GroupBy(o => o.Code).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value > 2), q => q.GroupBy(o => o.Code).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key > 2)),
        ["key_text_equal"] = (q => q.GroupBy(o => o.Code).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value == 10), q => q.GroupBy(o => o.Code).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key == 10)),
        ["key_guid"] = (q => q.GroupBy(o => o.Tag).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value == Tag), q => q.GroupBy(o => o.Tag).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key == Tag)),
        ["key_offset"] = (q => q.GroupBy(o => o.Stamp).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value > Stamp), q => q.GroupBy(o => o.Stamp).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key > Stamp)),
        ["key_offset_equal"] = (q => q.GroupBy(o => o.Stamp).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value == Stamp), q => q.GroupBy(o => o.Stamp).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key == Stamp)),
        ["key_long"] = (q => q.GroupBy(o => o.Big).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value > 5L), q => q.GroupBy(o => o.Big).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key > 5L)),
        ["key_double"] = (q => q.GroupBy(o => o.Ratio).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key!.Value < 1.5), q => q.GroupBy(o => o.Ratio).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key < 1.5)),
        ["key_group_by_level"] = Same(q => q.Where(o => o.Level != null).GroupBy(o => o.Level).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["key_order_by_level"] = Same(q => q.Where(o => o.Level != null).GroupBy(o => o.Level).Select(g => new { g.Key, N = g.Count() }).OrderBy(x => x.Key!.Value).Select(x => x.N)),
        ["key_max_level"] = Same(q => q.Where(o => o.Level != null).GroupBy(o => o.Level).Select(g => new { g.Key, N = g.Count() }).Max(x => x.Key!.Value)),
        ["distinct_max_level"] = Same(q => q.Where(o => o.Level != null).Select(o => o.Level).Distinct().Max(x => x!.Value)),
        ["key_select_level"] = Same(q => q.Where(o => o.Level != null).GroupBy(o => o.Level).Select(g => new { g.Key, N = g.Count() }).Select(x => new { V = x.Key!.Value })),
        ["key_group_by_code"] = Same(q => q.Where(o => o.Code != null).GroupBy(o => o.Code).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["key_order_by_code"] = Same(q => q.Where(o => o.Code != null).GroupBy(o => o.Code).Select(g => new { g.Key, N = g.Count() }).OrderBy(x => x.Key!.Value).Select(x => x.N)),
        ["key_max_code"] = Same(q => q.Where(o => o.Code != null).GroupBy(o => o.Code).Select(g => new { g.Key, N = g.Count() }).Max(x => x.Key!.Value)),
        ["distinct_max_code"] = Same(q => q.Where(o => o.Code != null).Select(o => o.Code).Distinct().Max(x => x!.Value)),
        ["key_select_code"] = Same(q => q.Where(o => o.Code != null).GroupBy(o => o.Code).Select(g => new { g.Key, N = g.Count() }).Select(x => new { V = x.Key!.Value })),
        ["key_group_by_tag"] = Same(q => q.Where(o => o.Tag != null).GroupBy(o => o.Tag).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["key_select_tag"] = Same(q => q.Where(o => o.Tag != null).GroupBy(o => o.Tag).Select(g => new { g.Key, N = g.Count() }).Select(x => new { V = x.Key!.Value })),
        ["key_group_by_stamp"] = Same(q => q.Where(o => o.Stamp != null).GroupBy(o => o.Stamp).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["key_order_by_stamp"] = Same(q => q.Where(o => o.Stamp != null).GroupBy(o => o.Stamp).Select(g => new { g.Key, N = g.Count() }).OrderBy(x => x.Key!.Value).Select(x => x.N)),
        ["key_max_stamp"] = Same(q => q.Where(o => o.Stamp != null).GroupBy(o => o.Stamp).Select(g => new { g.Key, N = g.Count() }).Max(x => x.Key!.Value)),
        ["distinct_max_stamp"] = Same(q => q.Where(o => o.Stamp != null).Select(o => o.Stamp).Distinct().Max(x => x!.Value)),
        ["key_select_stamp"] = Same(q => q.Where(o => o.Stamp != null).GroupBy(o => o.Stamp).Select(g => new { g.Key, N = g.Count() }).Select(x => new { V = x.Key!.Value })),
        ["key_group_by_big"] = Same(q => q.Where(o => o.Big != null).GroupBy(o => o.Big).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["key_order_by_big"] = Same(q => q.Where(o => o.Big != null).GroupBy(o => o.Big).Select(g => new { g.Key, N = g.Count() }).OrderBy(x => x.Key!.Value).Select(x => x.N)),
        ["key_max_big"] = Same(q => q.Where(o => o.Big != null).GroupBy(o => o.Big).Select(g => new { g.Key, N = g.Count() }).Max(x => x.Key!.Value)),
        ["distinct_max_big"] = Same(q => q.Where(o => o.Big != null).Select(o => o.Big).Distinct().Max(x => x!.Value)),
        ["key_select_big"] = Same(q => q.Where(o => o.Big != null).GroupBy(o => o.Big).Select(g => new { g.Key, N = g.Count() }).Select(x => new { V = x.Key!.Value })),
        ["key_group_by_ratio"] = Same(q => q.Where(o => o.Ratio != null).GroupBy(o => o.Ratio).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["key_order_by_ratio"] = Same(q => q.Where(o => o.Ratio != null).GroupBy(o => o.Ratio).Select(g => new { g.Key, N = g.Count() }).OrderBy(x => x.Key!.Value).Select(x => x.N)),
        ["key_max_ratio"] = Same(q => q.Where(o => o.Ratio != null).GroupBy(o => o.Ratio).Select(g => new { g.Key, N = g.Count() }).Max(x => x.Key!.Value)),
        ["distinct_max_ratio"] = Same(q => q.Where(o => o.Ratio != null).Select(o => o.Ratio).Distinct().Max(x => x!.Value)),
        ["key_select_ratio"] = Same(q => q.Where(o => o.Ratio != null).GroupBy(o => o.Ratio).Select(g => new { g.Key, N = g.Count() }).Select(x => new { V = x.Key!.Value })),
        ["key_group_by_sent"] = Same(q => q.Where(o => o.Sent != null).GroupBy(o => o.Sent).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["key_order_by_sent"] = Same(q => q.Where(o => o.Sent != null).GroupBy(o => o.Sent).Select(g => new { g.Key, N = g.Count() }).OrderBy(x => x.Key!.Value).Select(x => x.N)),
        ["key_max_sent"] = Same(q => q.Where(o => o.Sent != null).GroupBy(o => o.Sent).Select(g => new { g.Key, N = g.Count() }).Max(x => x.Key!.Value)),
        ["distinct_max_sent"] = Same(q => q.Where(o => o.Sent != null).Select(o => o.Sent).Distinct().Max(x => x!.Value)),
        ["key_select_sent"] = Same(q => q.Where(o => o.Sent != null).GroupBy(o => o.Sent).Select(g => new { g.Key, N = g.Count() }).Select(x => new { V = x.Key!.Value })),
        ["key_group_by_price"] = Same(q => q.Where(o => o.Price != null).GroupBy(o => o.Price).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["key_order_by_price"] = Same(q => q.Where(o => o.Price != null).GroupBy(o => o.Price).Select(g => new { g.Key, N = g.Count() }).OrderBy(x => x.Key!.Value).Select(x => x.N)),
        ["key_max_price"] = Same(q => q.Where(o => o.Price != null).GroupBy(o => o.Price).Select(g => new { g.Key, N = g.Count() }).Max(x => x.Key!.Value)),
        ["distinct_max_price"] = Same(q => q.Where(o => o.Price != null).Select(o => o.Price).Distinct().Max(x => x!.Value)),
        ["key_select_price"] = Same(q => q.Where(o => o.Price != null).GroupBy(o => o.Price).Select(g => new { g.Key, N = g.Count() }).Select(x => new { V = x.Key!.Value })),
        ["distinct_sum_text"] = Same(q => q.Where(o => o.Code != null).Select(o => o.Code).Distinct().Sum(x => x!.Value)),
        ["key_sum_text"] = Same(q => q.Where(o => o.Code != null).GroupBy(o => o.Code).Select(g => new { g.Key, N = g.Count() }).Sum(x => x.Key!.Value)),
        ["computed_text"] = (q => q.Where(o => (o.Code + 1)!.Value > 3).Select(o => o.Id), q => q.Where(o => o.Code + 1 > 3).Select(o => o.Id)),
        ["stored_not_greater"] = (q => q.Where(o => !(o.Score!.Value > 1)).Select(o => o.Id), q => q.Where(o => !(o.Score > 1)).Select(o => o.Id)),
        ["stored_not_equal"] = (q => q.Where(o => o.Score!.Value != 1).Select(o => o.Id), q => q.Where(o => o.Score != 1).Select(o => o.Id)),
        ["stored_sum_nulls"] = (q => q.Sum(o => o.Score!.Value), q => q.Sum(o => o.Score)),
        ["computed_sum_nulls"] = (q => q.Sum(o => (o.Score + 1)!.Value), q => q.Sum(o => o.Score + 1)),
        ["distinct_sum_nulls"] = (q => q.Select(o => o.Score).Distinct().Sum(x => x!.Value), q => q.Select(o => o.Score).Distinct().Sum(x => x)),
        ["union_where"] = (q => q.Select(o => new { S = o.Score + 1 }).Union(q.Select(o => new { S = o.Score })).Where(x => x.S!.Value > 2), q => q.Select(o => new { S = o.Score + 1 }).Union(q.Select(o => new { S = o.Score })).Where(x => x.S > 2)),
        ["concat_sum"] = Same(q => q.Where(o => o.Score != null).Select(o => new { S = o.Score }).Concat(q.Where(o => o.Score != null).Select(o => new { S = o.Score })).Sum(x => x.S!.Value)),

        // An aggregate of a group
        ["max_where"] = (q => Maxes(q).Where(x => x.M!.Value > 1), q => Maxes(q).Where(x => x.M > 1)),
        ["max_where_less"] = (q => Maxes(q).Where(x => x.M!.Value < 3), q => Maxes(q).Where(x => x.M < 3)),
        ["max_where_guarded"] = Same(q => Maxes(q).Where(x => x.M.HasValue && x.M.Value < 3)),
        ["max_sum"] = Same(q => Maxes(q.Where(o => o.Score != null)).Sum(x => x.M!.Value)),
        ["max_order_by"] = Same(q => Maxes(q.Where(o => o.Score != null)).OrderBy(x => x.M!.Value).ThenBy(x => x.Key).Take(2)),
        ["max_group_by"] = Same(q => Maxes(q.Where(o => o.Score != null)).GroupBy(x => x.M!.Value).Select(g => new { g.Key, N = g.Count() })),

        // Computed values and casts
        ["computed_where"] = (q => q.Select(o => new { o.Id, S = o.Score + 1 }).Where(x => x.S!.Value > 2), q => q.Select(o => new { o.Id, S = o.Score + 1 }).Where(x => x.S > 2)),
        ["computed_where_less"] = (q => q.Select(o => new { o.Id, S = o.Score + 1 }).Where(x => x.S!.Value < 3), q => q.Select(o => new { o.Id, S = o.Score + 1 }).Where(x => x.S < 3)),
        ["computed_where_root"] = (q => q.Where(o => (o.Score + 1)!.Value > 2).Select(o => o.Id), q => q.Where(o => o.Score + 1 > 2).Select(o => o.Id)),
        ["computed_where_root_less"] = (q => q.Where(o => (o.Score + 1)!.Value < 3).Select(o => o.Id), q => q.Where(o => o.Score + 1 < 3).Select(o => o.Id)),
        ["computed_bare_where"] = (q => q.Select(o => o.Score + 1).Where(x => x!.Value > 2), q => q.Select(o => o.Score + 1).Where(x => x > 2)),
        ["computed_sum"] = Same(q => q.Where(o => o.Score != null).Select(o => new { S = o.Score + 1 }).Sum(x => x.S!.Value)),
        ["computed_order_by"] = Same(q => q.Where(o => o.Score != null).Select(o => new { o.Id, S = o.Score * 2 }).OrderByDescending(x => x.S!.Value).ThenBy(x => x.Id).Take(3)),
        ["computed_group_by"] = Same(q => q.Where(o => o.Score != null).Select(o => new { S = o.Score + 1 }).GroupBy(x => x.S!.Value).Select(g => new { g.Key, N = g.Count() })),
        ["computed_select"] = Same(q => q.Where(o => o.Score != null).Select(o => new { S = o.Score + 1 }).Select(x => new { V = x.S!.Value })),
        ["computed_select_root"] = Same(q => q.Where(o => o.Score != null).Select(o => new { o.Id, V = (o.Score + 1)!.Value })),
        ["computed_select_bare"] = Same(q => q.Where(o => o.Score != null).Select(o => (o.Score + 1)!.Value)),
        ["computed_select_beside_entity"] = Same(q => q.Where(o => o.Score != null).Select(o => new { V = (o.Score + 1)!.Value, o }).OrderBy(x => x.o.Id).Select(x => new { x.V, x.o.Name })),
        ["computed_select_reference"] = Same(q => q.Where(o => o.Customer != null && o.Customer.Score != null).Select(o => new { o.Id, V = (o.Customer!.Score + 1)!.Value })),
        ["cast_select"] = Same(q => q.Where(o => o.Customer != null).Select(o => new { S = (int?)o.Customer!.Rank }).Select(x => new { V = x.S!.Value })),
        ["computed_select_max"] = Same(q => q.Where(o => o.Score != null).Select(o => (o.Score + 1)!.Value).Max()),
        ["computed_select_sum"] = Same(q => q.Where(o => o.Score != null).Select(o => (o.Score + 1)!.Value).Sum()),
        ["computed_select_distinct"] = Same(q => q.Where(o => o.Score != null).Select(o => (o.Score + 1)!.Value).Distinct()),
        ["computed_select_member_distinct"] = Same(q => q.Where(o => o.Score != null).Select(o => new { V = (o.Score + 1)!.Value }).Distinct()),
        ["computed_select_union"] = Same(q => q.Where(o => o.Score != null).Select(o => (o.Score + 1)!.Value).Union(q.Select(o => o.Rank))),
        ["computed_select_contains"] = Same(q => q.Where(o => o.Score != null).Select(o => (o.Score + 1)!.Value).Contains(3)),
        ["computed_select_negated"] = Same(q => q.Where(o => o.Score != null).Select(o => (-o.Score)!.Value).Distinct()),
        ["computed_cast_max"] = Same(q => q.Where(o => o.Score != null).Select(o => (int)(o.Score + 1)!).Max()),
        ["computed_cast_distinct"] = Same(q => q.Where(o => o.Score != null).Select(o => (int)(o.Score + 1)!).Distinct()),
        ["conditional_select_distinct"] = Same(q => q.Where(o => o.Score != null).Select(o => (o.Rank > 1 ? o.Score : 0)!.Value).Distinct()),
        ["conditional_select"] = Same(q => q.Where(o => o.Score != null).Select(o => new { V = (o.Rank > 1 ? o.Score : 0)!.Value })),
        ["coalesce_select"] = Same(q => q.Select(o => new { V = (o.Score ?? (int?)o.Rank)!.Value })),
        ["computed_not_greater"] = (q => q.Where(o => !((o.Score + 1)!.Value > 2)).Select(o => o.Id), q => q.Where(o => !(o.Score + 1 > 2)).Select(o => o.Id)),
        ["computed_not_equal"] = (q => q.Where(o => (o.Score + 1)!.Value != 2).Select(o => o.Id), q => q.Where(o => o.Score + 1 != 2).Select(o => o.Id)),
        ["conditional_where"] = (q => q.Select(o => new { o.Id, S = o.Rank > 1 ? o.Score : null }).Where(x => x.S!.Value > 1), q => q.Select(o => new { o.Id, S = o.Rank > 1 ? o.Score : null }).Where(x => x.S > 1)),
        ["cast_where"] = (q => q.Select(o => new { o.Id, S = (int?)o.Customer!.Rank }).Where(x => x.S!.Value > 1), q => q.Select(o => new { o.Id, S = o.Customer == null ? null : (int?)o.Customer.Rank }).Where(x => x.S > 1)),
        ["cast_where_less"] = (q => q.Select(o => new { o.Id, S = (int?)o.Customer!.Rank }).Where(x => x.S!.Value < 2), q => q.Select(o => new { o.Id, S = o.Customer == null ? null : (int?)o.Customer.Rank }).Where(x => x.S < 2)),
        ["cast_sum"] = Same(q => q.Where(o => o.Customer != null).Select(o => new { S = (int?)o.Customer!.Rank }).Sum(x => x.S!.Value)),

        // A bare value after a Distinct
        ["distinct_sum"] = Same(q => q.Where(o => o.Score != null).Select(o => o.Score).Distinct().Sum(x => x!.Value)),
        ["distinct_average"] = Same(q => q.Where(o => o.Score != null).Select(o => o.Score).Distinct().Average(x => x!.Value)),
        ["distinct_computed_sum"] = Same(q => q.Where(o => o.Score != null).Select(o => o.Score * 2).Distinct().Sum(x => x!.Value)),
        ["distinct_max"] = Same(q => q.Where(o => o.Score != null).Select(o => o.Score).Distinct().Max(x => x!.Value)),
        ["distinct_where"] = (q => q.Select(o => o.Score).Distinct().Where(x => x!.Value > 1), q => q.Select(o => o.Score).Distinct().Where(x => x > 1)),
        ["distinct_reference_sum"] = Same(q => q.Where(o => o.Customer != null && o.Customer.Score != null).Select(o => o.Customer!.Score).Distinct().Sum(x => x!.Value)),
        ["distinct_computed_where"] = (q => q.Select(o => new { S = o.Score + 1 }).Distinct().Where(x => x.S!.Value > 2), q => q.Select(o => new { S = o.Score + 1 }).Distinct().Where(x => x.S > 2)),

        // HasValue of a part of a date
        ["part_has_value"] = (q => q.Select(o => new { o.Id, Y = (int?)o.Sent!.Value.Year }).Where(x => x.Y.HasValue), q => Years(q).Where(x => x.Y != null)),
        ["part_has_no_value"] = (q => q.Select(o => new { o.Id, Y = (int?)o.Sent!.Value.Year }).Where(x => !x.Y.HasValue), q => Years(q).Where(x => x.Y == null)),
        ["part_has_value_root"] = (q => q.Where(o => ((int?)o.Sent!.Value.Year).HasValue).Select(o => o.Id), q => q.Where(o => o.Sent != null).Select(o => o.Id)),
        ["part_value"] = (q => q.Select(o => new { o.Id, Y = (int?)o.Sent!.Value.Year }).Where(x => x.Y!.Value > 2020), q => Years(q).Where(x => x.Y > 2020)),
        ["part_date_has_value"] = (q => q.Select(o => new { o.Id, D = (DateTime?)o.Sent!.Value.Date }).Where(x => x.D.HasValue).Select(x => x.Id), q => q.Where(o => o.Sent != null).Select(o => o.Id)),
        ["part_count"] = (q => q.Select(o => new { Y = (int?)o.Sent!.Value.Year }).Count(x => x.Y.HasValue), q => q.Count(o => o.Sent != null)),
        ["part_order_by"] = (
            q => q.Select(o => new { o.Id, Y = (int?)o.Sent!.Value.Year }).OrderBy(x => x.Y.HasValue).ThenBy(x => x.Id).Take(3).Select(x => x.Id),
            q => q.OrderBy(o => o.Sent != null).ThenBy(o => o.Id).Take(3).Select(o => o.Id)),
    };

    public static TheoryData<string, MongoQueryProvider> Cases
    {
        get
        {
            var cases = new TheoryData<string, MongoQueryProvider>();
            foreach (var shape in Shapes.Keys)
            {
                cases.Add(shape, MongoQueryProvider.NativeOnly);
                cases.Add(shape, MongoQueryProvider.Native);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Matches_the_query_over_objects(string shape, MongoQueryProvider mode)
    {
        using var db = Setup(mode);
        var (query, expected) = Shapes[shape];
        Assert.Equal(Show(expected(Objects().AsQueryable())), Show(query(db.Orders)));
    }

    // Each of these meets a null. It must not be read as 0, false or the first day of year 1.
    private static readonly Dictionary<string, Func<IQueryable<Order>, object?>> NullReads = new()
    {
        ["many_computed"] = q => q.SelectMany(o => o.Lines, (o, l) => o.Score!.Value + l.Qty).ToList(),
        // There is no p for some rows, and Math.Max of its Rank would be 0.
        ["many_computed_left_join"] = q => (from o in q.Where(o => o.Score != null) from l in o.Lines join p in q.Where(o => o.Id < 2) on l.Qty equals p.Id into j from p in j.DefaultIfEmpty() select new { V = o.Score!.Value + Math.Max(p.Rank, 0) }).ToList(),
        ["left_join_computed"] = q => (from o in q.Where(o => o.Score != null) join p in q.Where(o => o.Id < 2) on o.Id equals p.Id into j from p in j.DefaultIfEmpty() select new { V = o.Score!.Value + Math.Max(p.Rank, 0) }).ToList(),
        ["many_computed_member"] = q => q.SelectMany(o => o.Lines, (o, l) => new { o.Id, V = l.Disc!.Value + 1 }).ToList(),
        ["reference_computed_concat_max_second"] = q => q.Select(o => o.Rank).Concat(q.Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0))).Max(),
        ["reference_computed_max_null"] = q => q.Where(o => o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Max(),
        ["reference_computed_min_null"] = q => q.Where(o => o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Min(),
        ["reference_computed_concat_max_null"] = q => q.Where(o => o.Score != null && o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Concat(q.Where(o => o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0))).Max(),
        ["reference_computed_concat_min_null"] = q => q.Where(o => o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Concat(q.Select(o => o.Rank)).Min(),
        ["reference_computed_max_missing"] = q => q.Where(o => o.Score != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Max(),
        ["reference_computed_min_missing"] = q => q.Where(o => o.Score != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Min(),
        ["reference_computed_concat_max_missing"] = q => q.Where(o => o.Score != null && o.Customer != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Concat(q.Where(o => o.Score != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0))).Max(),
        ["reference_computed_concat_min_missing"] = q => q.Where(o => o.Score != null).Select(o => o.Score!.Value + Math.Max(o.Customer!.Rank, 0)).Concat(q.Select(o => o.Rank)).Min(),
        ["key"] = q => Keys(q).Select(x => new { V = x.Key!.Value }).ToList(),
        ["key_computed"] = q => Keys(q).Select(x => new { V = x.Key!.Value + 1 }).ToList(),
        ["key_group_by"] = q => Keys(q).GroupBy(x => x.Key!.Value).Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["max"] = q => Maxes(q).Select(x => new { V = x.M!.Value }).ToList(),
        ["computed"] = q => q.Select(o => new { S = o.Score + 1 }).Select(x => new { V = x.S!.Value }).ToList(),
        ["computed_bare"] = q => q.Select(o => (o.Score + 1)!.Value).ToList(),
        ["computed_distinct"] = q => q.Select(o => (o.Score + 1)!.Value).Distinct().ToList(),
        ["computed_group_by"] = q => q.GroupBy(o => (o.Score + 1)!.Value).Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["computed_max_of_nulls"] = q => q.Where(o => o.Score == null).Max(o => (o.Score + 1)!.Value),
        ["distinct_max_of_nulls"] = q => q.Where(o => o.Score == null).Select(o => o.Score).Distinct().Max(x => x!.Value),
        ["distinct_average_of_nulls"] = q => q.Where(o => o.Score == null).Select(o => o.Score).Distinct().Average(x => x!.Value),
        ["cast"] = q => q.Select(o => (int)(o.Score + 1)!).ToList(),
        ["cast_reference"] = q => q.Select(o => new { V = ((int?)o.Customer!.Rank)!.Value }).ToList(),
        ["conditional_constant"] = q => q.Select(o => new { V = (o.Rank > 1 ? (int?)5 : null)!.Value }).ToList(),
        ["conditional_constant_computed"] = q => q.Select(o => new { V = (o.Rank > 1 ? (int?)5 : null)!.Value + 1 }).ToList(),
        ["conditional_constant_cast"] = q => q.Select(o => new { V = (int)(o.Rank > 1 ? (int?)5 : null)! }).ToList(),
        ["conditional_constant_distinct"] = q => q.Select(o => (o.Rank > 1 ? (int?)5 : null)!.Value).Distinct().ToList(),
        ["conditional_bool"] = q => q.Select(o => new { V = (o.Rank > 1 ? (bool?)true : null)!.Value }).ToList(),
        ["conditional_date"] = q => q.Select(o => new { V = (o.Rank > 1 ? (DateTime?)Day : null)!.Value }).ToList(),
        ["conditional_variable"] = q => { int? five = 5, none = null; return q.Select(o => new { V = (o.Rank > 1 ? five : none)!.Value }).ToList(); },
        ["conditional_field"] = q => q.Select(o => new { V = (o.Rank > 1 ? o.Score : 5)!.Value }).ToList(),
        ["coalesce_variable"] = q => { int? none = null; return q.Select(o => new { V = (o.Score ?? none)!.Value }).ToList(); },
        ["coalesce_field"] = q => q.Where(o => o.Id == 3).Select(o => new { V = (o.Score ?? o.CustomerId)!.Value }).ToList(),
        ["coalesce_reference"] = q => q.Select(o => new { V = (o.Score ?? o.Customer!.Score)!.Value }).ToList(),
        ["join"] = q => q.Join(q, a => a.Id, b => b.Id, (a, b) => new { V = (b.Score + 1)!.Value }).ToList(),
        ["join_conditional"] = q => q.Join(q, a => a.Id, b => b.Id, (a, b) => new { V = (b.Rank > 1 ? (int?)a.Rank : null)!.Value }).ToList(),
    };

    public static TheoryData<string, MongoQueryProvider> NullCases
    {
        get
        {
            var cases = new TheoryData<string, MongoQueryProvider>();
            foreach (var shape in NullReads.Keys)
            {
                cases.Add(shape, MongoQueryProvider.NativeOnly);
                cases.Add(shape, MongoQueryProvider.Native);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(NullCases))]
    public void Reading_the_value_of_a_null_throws(string shape, MongoQueryProvider mode)
    {
        using var db = Setup(mode);
        Assert.IsNotType<NativeTranslationNotSupportedException>(Assert.Throws<InvalidOperationException>(() => NullReads[shape](db.Orders)));
    }

    // C# throws for the null, which would be counted as one more value (#577).
    private static readonly Dictionary<string, Func<IQueryable<Order>, IQueryable<object>>> NullCounts = new()
    {
        ["count"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score!.Value).Distinct().Count() }),
        ["long count"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score!.Value).Distinct().LongCount() }),
        ["filtered"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Rank > 1).Select(o => o.Sent!.Value).Distinct().Count() }),
        ["cast"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => (int)o.Score!).Distinct().Count() }),
        ["computed"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score!.Value + 1).Distinct().Count() }),
        ["enum"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Level!.Value).Distinct().Count() }),
        ["filter that keeps nulls"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Score != 7).Select(o => o.Score!.Value).Distinct().Count() }),
        ["filter with or"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(o => o.Score != null || o.Id > 0).Select(o => o.Score!.Value).Distinct().Count() }),
        ["filter on another value"] = q => q.Where(o => o.Sent != null).GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score!.Value).Distinct().Count() }),
        ["filter on rows before a join"] = q => q.Where(o => o.Score != null).Join(q, a => 1, b => 1, (a, b) => new { a, b }).GroupBy(x => x.a.Name).Select(g => new { g.Key, N = g.Select(x => x.b.Score!.Value).Distinct().Count() }),
        ["filter on the other side of a join"] = q => q.Join(q, a => 1, b => 1, (a, b) => new { a, b }).GroupBy(x => x.a.Name).Select(g => new { g.Key, N = g.Where(x => x.b.Score > 0).Select(x => x.a.Score!.Value).Distinct().Count() }),
        ["filter on one side of a Concat"] = q => q.Where(o => o.Score != null).Concat(q).GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score!.Value).Distinct().Count() }),
        ["object"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => new { o.Rank, V = o.Score!.Value }).Distinct().Count() }),
        ["in a computation"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Select(o => o.Score!.Value).Distinct().Count() + 1 }),
        ["filter on groups"] = q => q.GroupBy(o => o.Name).Where(g => g.Select(o => o.Score!.Value).Distinct().Count() > 1).Select(g => new { g.Key }),
        ["order of groups"] = q => q.GroupBy(o => o.Name).OrderBy(g => g.Select(o => o.Score!.Value).Distinct().Count()).Select(g => new { g.Key }),
        ["after Distinct"] = q => q.Select(o => new { o.Name, V = o.Score!.Value }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Select(x => new { W = x.V + 1 }).Distinct().Count() }),
    };

    public static TheoryData<string> NullCountNames => new(NullCounts.Keys);

    [Theory, MemberData(nameof(NullCountNames))]
    public void Distinct_count_of_the_value_of_a_nullable_in_a_group_is_refused(string shape)
    {
        using var db = Setup(MongoQueryProvider.NativeOnly);
        Assert.Throws<NativeTranslationNotSupportedException>(() => NullCounts[shape](db.Orders).ToList());
    }

#if !EF8
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void ExecuteUpdate_does_not_store_a_null_in_a_required_property(MongoQueryProvider mode)
    {
        using var db = Setup(mode);
        int? none = null;
        var orders = db.Orders.Where(o => o.Id == 3);
        Assert.ThrowsAny<MongoException>(() => orders.ExecuteUpdate(s => s.SetProperty(o => o.Rank, o => (o.Score + 1)!.Value)));
        Assert.ThrowsAny<MongoException>(() => orders.ExecuteUpdate(s => s.SetProperty(o => o.Rank, o => (o.Rank > 5 ? (int?)5 : null)!.Value)));
        Assert.ThrowsAny<MongoException>(() => orders.ExecuteUpdate(s => s.SetProperty(o => o.Rank, o => (o.Score ?? none)!.Value)));
        Assert.Equal(2, orders.Select(o => o.Rank).Single());
    }
#endif

    private static (Func<IQueryable<Order>, object?>, Func<IQueryable<Order>, object?>) Same(Func<IQueryable<Order>, object?> query)
        => (query, query);

    private static IQueryable<KeyRow> Keys(IQueryable<Order> q)
        => q.GroupBy(o => o.Score).Select(g => new KeyRow { Key = g.Key, N = g.Count() });

    private static IQueryable<MaxRow> Maxes(IQueryable<Order> q)
        => q.GroupBy(o => o.Name).Select(g => new MaxRow { Key = g.Key, M = g.Max(o => o.Score) });

    private static IQueryable<YearRow> Years(IQueryable<Order> q)
        => q.Select(o => new YearRow { Id = o.Id, Y = o.Sent == null ? null : o.Sent.Value.Year });

    // The rows without an order, unless the query has one.
    private static string Show(object? result)
        => result is not IQueryable rows
            ? JsonSerializer.Serialize(result)
            : string.Join(" ", ((System.Collections.IEnumerable)rows).Cast<object?>().Select(r => JsonSerializer.Serialize(r)).OrderBy(r => rows.Expression.ToString().Contains("OrderBy") ? "" : r, StringComparer.Ordinal));

    private static readonly Lock SeedLock = new();
    private static readonly HashSet<string> Seeded = [];

    private Db Setup(MongoQueryProvider mode)
    {
        lock (SeedLock)
        {
            if (Seeded.Add(database.MongoDatabase.DatabaseNamespace.DatabaseName))
            {
                using var seed = new Db(database, MongoQueryProvider.NativeOnly);
                seed.AddRange(Objects());
                seed.SaveChanges();
            }
        }

        return new Db(database, mode);
    }

    private static List<Order> Objects()
    {
        var first = new Customer { Id = 1, Rank = 1, Score = 4 };
        var second = new Customer { Id = 2, Rank = 2 };
        return
        [
            Create(1, "a", 1, 1, 1.5m, Day, true, first), Create(2, "a", 2, 2, 2m, Day.AddHours(5), false, second), Create(3, "b", 2, null, null, null, null, null),
            Create(4, "b", 3, null, 7m, Day.AddYears(1), true, first), Create(5, "c", 1, 3, null, null, false, null), Create(6, "d", 2, 2, 1.5m, Day.AddYears(1), null, second)
        ];

        static Order Create(int id, string name, int rank, int? score, decimal? price, DateTime? sent, bool? paid, Customer? customer)
            => new() { Id = id, Name = name, Rank = rank, Score = score, Price = price, Sent = sent, Paid = paid, Customer = customer, CustomerId = customer?.Id,
                Level = score == null ? null : (Level)(score.Value % 3), Code = score == null ? null : score == 2 ? 10 : score, Tag = score == null ? null : new($"00000000-0000-0000-0000-00000000000{score}"),
                Stamp = score == null ? null : Stamp.AddHours(score.Value - 2), Big = score * 3L, Ratio = score / 2.0,
                Lines = [new() { Qty = 1, Disc = id }, new() { Qty = 2 }] };
    }

    public enum Level
    {
        Low,
        Mid,
        High
    }

    public class KeyRow
    {
        public int? Key { get; set; }
        public int N { get; set; }
    }

    public class MaxRow
    {
        public string Key { get; set; } = "";
        public int? M { get; set; }
    }

    public class YearRow
    {
        public int Id { get; set; }
        public int? Y { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        public int Rank { get; set; }
        public int? Score { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Rank { get; set; }
        public int? Score { get; set; }
        public decimal? Price { get; set; }
        public DateTime? Sent { get; set; }
        public bool? Paid { get; set; }
        public Level? Level { get; set; }
        public int? Code { get; set; }
        public Guid? Tag { get; set; }
        public DateTimeOffset? Stamp { get; set; }
        public long? Big { get; set; }
        public double? Ratio { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public int Qty { get; set; }
        public int? Disc { get; set; }
    }

    public class Db(TemporaryDatabaseFixture fixture, MongoQueryProvider mode) : DbContext
    {
        public DbSet<Order> Orders { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.Code).HasConversion<string>();
                b.OwnsMany(o => o.Lines);
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<Customer>().Property(c => c.Id).ValueGeneratedNever();
        }
    }
}
