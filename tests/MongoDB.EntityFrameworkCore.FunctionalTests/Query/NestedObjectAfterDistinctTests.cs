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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Operators that read a member of a nested object after a <c>Distinct</c>, or of a whole key (#530). A nested object can have the name of an owned object of the entity,
/// which they must not read (#522), or that of another object or value in the row.
/// </summary>
public class NestedObjectAfterDistinctTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Queries = new()
    {
        ["Made_where"] = q => q.Select(d => new { Address = new { City = d.Name } }).Distinct().Where(r => r.Address.City == "a"),
        ["Made_order"] = q => q.Select(d => new { Address = new { City = d.Name } }).Distinct().OrderByDescending(r => r.Address.City).Take(1),
        ["Made_group"] = q => q.Select(d => new { Address = new { City = d.Name } }).Distinct().GroupBy(r => r.Address.City).Select(g => new { g.Key, N = g.Count() }),
        ["Made_max"] = q => new object?[] { q.Select(d => new { Address = new { Zip = d.Number } }).Distinct().Max(r => r.Address.Zip) },
        ["Grouped_made_where"] = q => q.GroupBy(d => d.Name).Select(g => new { Address = new { City = g.Key } }).Distinct().Where(r => r.Address.City == "a"),
        ["Grouped_made_order"] = q => q.GroupBy(d => d.Name).Select(g => new { Address = new { City = g.Key } }).Distinct().OrderByDescending(r => r.Address.City).Take(1),
        ["Grouped_made_max"] = q => new object?[] { q.GroupBy(d => d.Name).Select(g => new { Address = new { Zip = g.Max(d => d.Number) } }).Distinct().Max(r => r.Address.Zip) },
        ["Plain_where"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Name == "a"),
        ["Plain_where_null"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Rank == null),
        ["Plain_where_not_null"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Rank != 3),
        ["Plain_where_rank"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Rank > 2),
        ["Plain_where_two"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Name == "a" && r.P.Rank == 3),
        ["Plain_where_enum"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Day == DayOfWeek.Friday),
        ["Plain_where_converted"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Converted == 4),
        ["Plain_where_deep"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Q.Deep == "b"),
        ["Plain_where_length"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Name.Length == 1),
        ["Plain_where_starts"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Name.StartsWith("a")),
        ["Plain_where_in"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => new[] { "b", "c" }.Contains(r.P.Name)),
        ["Plain_order"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().OrderByDescending(r => r.P.Name).ThenBy(r => r.P.Rank).Take(2),
        ["Plain_order_deep"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().OrderBy(r => r.P.Q.Deep).ThenByDescending(r => r.P.Rank).Take(1),
        ["Plain_group"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().GroupBy(r => r.P.Name).Select(g => new { g.Key, X = g.Count() }),
        ["Plain_group_rank"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().GroupBy(r => r.P.Rank).Select(g => new { g.Key, X = g.Count() }),
        ["Plain_group_two"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().GroupBy(r => new { r.P.Name, r.P.Rank }).Select(g => new { g.Key.Name, g.Key.Rank, X = g.Count() }),
        ["Plain_group_max"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().GroupBy(r => r.P.Name).Select(g => new { g.Key, X = g.Max(r => r.P.Rank) }),
        ["Plain_select"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Select(r => new { r.P.Name, r.P.Rank }),
        ["Plain_where_select"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Name != "b").Select(r => new { r.P.Rank }),
        ["Plain_order_select"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().OrderBy(r => r.P.Name).Select(r => r.P.Q.Deep),
        ["Plain_max"] = q => new object?[] { q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Max(r => r.P.Rank) },
        ["Plain_min_name"] = q => new object?[] { q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Min(r => r.P.Name) },
        ["Plain_sum"] = q => new object?[] { q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Sum(r => r.P.Rank) },
        ["Plain_count"] = q => new object?[] { q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Count(r => r.P.Name == "a") },
        ["Plain_any"] = q => new object?[] { q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Any(r => r.P.Rank == null) },
        ["Plain_all"] = q => new object?[] { q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().All(r => r.P.Name == "a") },
        ["Grouped_where"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Name == "a"),
        ["Grouped_where_null"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Rank == null),
        ["Grouped_where_not_null"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Rank != 3),
        ["Grouped_where_rank"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Rank > 2),
        ["Grouped_where_two"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Name == "a" && r.P.Rank == 3),
        ["Grouped_where_enum"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Day == DayOfWeek.Friday),
        ["Grouped_where_converted"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Converted == 4),
        ["Grouped_where_deep"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Q.Deep == "b"),
        ["Grouped_where_length"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Name.Length == 1),
        ["Grouped_where_starts"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Name.StartsWith("a")),
        ["Grouped_where_in"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => new[] { "b", "c" }.Contains(r.P.Name)),
        ["Grouped_order"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().OrderByDescending(r => r.P.Name).ThenBy(r => r.P.Rank).Take(2),
        ["Grouped_order_deep"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().OrderBy(r => r.P.Q.Deep).ThenByDescending(r => r.P.Rank).Take(1),
        ["Grouped_select"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Select(r => new { r.P.Name, r.P.Rank }),
        ["Grouped_where_select"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.Name != "b").Select(r => new { r.P.Rank }),
        ["Grouped_order_select"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().OrderBy(r => r.P.Name).Select(r => r.P.Q.Deep),
        ["Grouped_max"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Max(r => r.P.Rank) },
        ["Grouped_min_name"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Min(r => r.P.Name) },
        ["Grouped_sum"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Sum(r => r.P.Rank) },
        ["Grouped_count"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Count(r => r.P.Name == "a") },
        ["Grouped_any"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Any(r => r.P.Rank == null) },
        ["Grouped_all"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().All(r => r.P.Name == "a") },
        ["Plain_where_computed"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Next == 2),
        ["Plain_order_computed"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().OrderByDescending(r => r.P.Next).Take(1),
        ["Plain_group_computed"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().GroupBy(r => r.P.Next).Select(g => new { g.Key, X = g.Count() }),
        ["Plain_where_date"] = q => q.Select(d => new { P = new { d.Name, d.Number, d.Rank, d.Day, d.Date, d.Converted, Next = d.Number + 1, Q = new { Deep = d.Name } } }).Distinct().Where(r => r.P.Date.Year == 2020),
        ["Grouped_where_count"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Where(r => r.P.N == 1),
        ["Grouped_order_count"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().OrderByDescending(r => r.P.N).ThenBy(r => r.P.Name).ThenBy(r => r.P.Rank).Take(1),
        ["Grouped_max_count"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().Max(r => r.P.N) },
        ["Bare_key_where"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Distinct().Where(k => k.Name == "a"),
        ["Bare_key_order"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Distinct().OrderByDescending(k => k.Name).ThenBy(k => k.Rank).Take(1),
        ["Bare_key_where_no_distinct"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Where(k => k.Name == "a"),
        ["Plain_concat"] = q => q.Select(d => new { P = new { V = d.Name } }).Distinct().Concat(q.Select(d => new { P = new { V = d.Name } })),
        ["Year_beside_date"] = q => q.Select(d => new { P = new { d.Date, Next = d.Number + 1 }, Year = d.Number }).Distinct().Where(r => r.P.Date.Year == 2020),
        ["Year_beside_date_order"] = q => q.Select(d => new { P = new { d.Date, Next = d.Number + 1 }, Year = -d.Number }).Distinct().OrderBy(r => r.P.Date.Year).ThenBy(r => r.P.Next).ThenBy(r => r.P.Date).Take(1),
        ["Length_beside_name"] = q => q.Select(d => new { P = new { d.Name, Next = d.Number + 1 }, Length = d.Number + 5 }).Distinct().Where(r => r.P.Name.Length == 1),
        ["City_beside_address"] = q => q.Select(d => new { P = new { A = d.Address, Next = d.Number + 1 }, City = d.Name }).Distinct().Where(r => r.P.A.City == "a"),
        ["Flat_clash_where"] = q => q.Select(d => new { Address = new { City = d.Name, Next = d.Number + 1 } }).Distinct().Where(r => r.Address.City == "a"),
        ["Flat_clash_max"] = q => new object?[] { q.Select(d => new { Address = new { Zip = d.Number, Next = d.Number + 1 } }).Distinct().Max(r => r.Address.Zip) },
        ["Flat_clash_group"] = q => q.Select(d => new { Address = new { City = d.Name, Next = d.Number + 1 } }).Distinct().GroupBy(r => r.Address.City).Select(g => new { g.Key, N = g.Count() }),
        ["Plainest_where"] = q => q.Select(d => new { P = new { d.Name, d.Number } }).Distinct().Where(r => r.P.Name == "a"),
        ["Plainest_order"] = q => q.Select(d => new { P = new { d.Name, d.Number } }).Distinct().OrderByDescending(r => r.P.Name).ThenBy(r => r.P.Number).Take(1),
        ["Plainest_group"] = q => q.Select(d => new { P = new { d.Name, d.Number } }).Distinct().GroupBy(r => r.P.Name).Select(g => new { g.Key, X = g.Count() }),
        ["Plainest_where_select"] = q => q.Select(d => new { P = new { d.Name, d.Rank } }).Distinct().Where(r => r.P.Rank == null).Select(r => new { r.P.Name }),
        ["Key_where_null"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Where(k => k.Rank == null),
        ["Key_where_two"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Where(k => k.Rank > 2 && k.Name == "a"),
        ["Key_order"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).OrderByDescending(k => k.Name).ThenBy(k => k.Rank).Take(2),
        ["Key_max"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Max(k => k.Rank) },
        ["Key_count"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Count(k => k.Name == "a") },
        ["Key_any"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Any(k => k.Rank == null) },
        ["Key_group"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).GroupBy(k => k.Name).Select(g => new { g.Key, X = g.Count(), M = g.Max(k => k.Rank) }),
        ["Key_select"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Where(k => k.Name == "a").Select(k => new { k.Rank }),
        ["Key_length"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Where(k => k.Name.Length == 1),
        ["Key_union"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Union(q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key)).Where(k => k.Name == "a"),
        ["Key_concat"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Where(k => k.Name == "b").Concat(q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key)),
        ["Key_id_where"] = q => q.GroupBy(d => new { d.Id, d.Converted, d.Day, d.Date, P = new { d.Name } }).Select(g => g.Key).Where(k => k.Id == 2),
        ["Key_converted_where"] = q => q.GroupBy(d => new { d.Id, d.Converted, d.Day, d.Date, P = new { d.Name } }).Select(g => g.Key).Where(k => k.Converted == 4),
        ["Key_enum_where"] = q => q.GroupBy(d => new { d.Id, d.Converted, d.Day, d.Date, P = new { d.Name } }).Select(g => g.Key).Where(k => k.Day == DayOfWeek.Friday),
        ["Key_nested_where"] = q => q.GroupBy(d => new { d.Id, d.Converted, d.Day, d.Date, P = new { d.Name } }).Select(g => g.Key).Where(k => k.P.Name == "a"),
        ["Key_nested_order"] = q => q.GroupBy(d => new { d.Id, d.Converted, d.Day, d.Date, P = new { d.Name } }).Select(g => g.Key).OrderByDescending(k => k.P.Name).ThenBy(k => k.Id).Take(1),
        ["Key_distinct_max"] = q => new object?[] { q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Distinct().Max(k => k.Rank) },
        ["Key_distinct_group"] = q => q.GroupBy(d => new { d.Name, d.Rank }).Select(g => g.Key).Distinct().GroupBy(k => k.Name).Select(g => new { g.Key, X = g.Count() }),
        ["Made_select"] = q => q.Select(d => new { Address = new { City = d.Name } }).Distinct().Select(r => new { r.Address.City }),
        ["Grouped_made_select"] = q => q.GroupBy(d => d.Name).Select(g => new { Address = new { City = g.Key } }).Distinct().Select(r => new { r.Address.City }),
        ["Grouped_nodist_where"] = q => q.GroupBy(d => d.Name).Select(g => new { Address = new { City = g.Key } }).Where(r => r.Address.City == "a"),
        ["Owned_where"] = q => q.Select(d => new { d.Address }).Distinct().Where(r => r.Address.City == "a"),
        ["Owned_order"] = q => q.Select(d => new { d.Address }).Distinct().OrderByDescending(r => r.Address.Zip).Take(1),
        ["Swapped_where"] = q => q.Select(d => new { Address = d.Other }).Distinct().Where(r => r.Address.City == "a"),
        ["Swapped_order"] = q => q.Select(d => new { Address = d.Other }).Distinct().OrderByDescending(r => r.Address.Zip).Take(1),
        ["Swapped_select"] = q => q.Select(d => new { Address = d.Other }).Distinct().Select(r => new { r.Address.City }),
        ["Swapped_max"] = q => new object?[] { q.Select(d => new { Address = d.Other }).Distinct().Max(r => r.Address.Zip) },
        ["Same_name_where"] = q => q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } }).Distinct().Where(r => r.P.Next == 2),
        ["Same_name_inner"] = q => q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } }).Distinct().Where(r => r.P.P.Next == 1),
        ["Same_name_order"] = q => q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } }).Distinct().OrderByDescending(r => r.P.Next).Take(1),
        ["Siblings_where"] = q => q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } }).Distinct().Where(r => r.B.X == 11),
        ["Siblings_inner"] = q => q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } }).Distinct().Where(r => r.A.B.X == 1),
        ["Siblings_max"] = q => new object?[] { q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } }).Distinct().Max(r => r.B.X) },
        ["Value_object_member"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }).Distinct().Where(r => r.P.Q.A == 2),
        ["Value_beside_object"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }).Distinct().Where(r => r.Q == null),
        ["Inner_name_member"] = q => q.Select(d => new { Name = new { Name = d.Rank, N = d.Number + 1 } }).Distinct().Where(r => r.Name.Name == null),
        ["Named_where"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().Where(r => r.Address.City == "a"),
        ["Named_order"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().OrderByDescending(r => r.Address.Zip).Take(1),
        ["Named_max"] = q => new object?[] { q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().Max(r => r.Address.Zip) },
        ["Named_group"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().GroupBy(r => r.Address.City).Select(g => new { g.Key, N = g.Count() }),
        ["Made_named_where"] = q => q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().Where(r => r.P.City == "a"),
        ["Made_named_order"] = q => q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().OrderByDescending(r => r.P.Zip).Take(1),
        ["Made_named_max"] = q => new object?[] { q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().Max(r => r.P.Zip) },
        ["Made_named_group"] = q => q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().GroupBy(r => r.P.City).Select(g => new { g.Key, N = g.Count() }),
        ["Deep_named_where"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Distinct().Where(r => r.P.Address.City == "a"),
        ["Deep_named_order"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Distinct().OrderByDescending(r => r.P.Address.Zip).Take(1),
        ["Deep_named_max"] = q => new object?[] { q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Distinct().Max(r => r.P.Address.Zip) },
        ["Deep_named_group"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Distinct().GroupBy(r => r.P.Address.City).Select(g => new { g.Key, N = g.Count() }),
        ["Constant_where"] = q => q.Select(d => new { Address = new { City = "a", N = d.Number + 1 } }).Distinct().Where(r => r.Address.City == "a"),
        ["Same_name_where_concat"] = q => q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } }).Concat(q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } })).Where(r => r.P.Next == 2),
        ["Same_name_inner_concat"] = q => q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } }).Concat(q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } })).Where(r => r.P.P.Next == 1),
        ["Same_name_order_concat"] = q => q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } }).Concat(q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } })).OrderByDescending(r => r.P.Next).Take(1),
        ["Siblings_where_concat"] = q => q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } }).Concat(q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } })).Where(r => r.B.X == 11),
        ["Siblings_inner_concat"] = q => q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } }).Concat(q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } })).Where(r => r.A.B.X == 1),
        ["Siblings_max_concat"] = q => new object?[] { q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } }).Concat(q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } })).Max(r => r.B.X) },
        ["Value_object_member_concat"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }).Concat(q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank })).Where(r => r.P.Q.A == 2),
        ["Value_beside_object_concat"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }).Concat(q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank })).Where(r => r.Q == null),
        ["Inner_name_member_concat"] = q => q.Select(d => new { Name = new { Name = d.Rank, N = d.Number + 1 } }).Concat(q.Select(d => new { Name = new { Name = d.Rank, N = d.Number + 1 } })).Where(r => r.Name.Name == null),
        ["Named_where_concat"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } })).Where(r => r.Address.City == "a"),
        ["Named_order_concat"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } })).OrderByDescending(r => r.Address.Zip).Take(1),
        ["Named_max_concat"] = q => new object?[] { q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } })).Max(r => r.Address.Zip) },
        ["Named_group_concat"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } })).GroupBy(r => r.Address.City).Select(g => new { g.Key, N = g.Count() }),
        ["Made_named_where_concat"] = q => q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } })).Where(r => r.P.City == "a"),
        ["Made_named_order_concat"] = q => q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } })).OrderByDescending(r => r.P.Zip).Take(1),
        ["Made_named_max_concat"] = q => new object?[] { q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } })).Max(r => r.P.Zip) },
        ["Made_named_group_concat"] = q => q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } })).GroupBy(r => r.P.City).Select(g => new { g.Key, N = g.Count() }),
        ["Deep_named_where_concat"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Concat(q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } })).Where(r => r.P.Address.City == "a"),
        ["Deep_named_order_concat"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Concat(q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } })).OrderByDescending(r => r.P.Address.Zip).Take(1),
        ["Deep_named_max_concat"] = q => new object?[] { q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Concat(q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } })).Max(r => r.P.Address.Zip) },
        ["Deep_named_group_concat"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Concat(q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } })).GroupBy(r => r.P.Address.City).Select(g => new { g.Key, N = g.Count() }),
        ["Same_name_rows"] = q => q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } }),
        ["Same_name_distinct_rows"] = q => q.Select(d => new { P = new { P = new { Next = d.Number }, Next = d.Number + 1 } }).Distinct(),
        ["Siblings_rows"] = q => q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } }),
        ["Siblings_distinct_rows"] = q => q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10, M = d.Rank } }).Distinct(),
        ["Siblings_same_type_rows"] = q => q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10 } }),
        ["Siblings_same_type_distinct_rows"] = q => q.Select(d => new { A = new { B = new { X = d.Number }, N = d.Number + 1 }, B = new { X = d.Number + 10 } }).Distinct(),
        ["Value_rows"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }),
        ["Value_distinct_rows"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }).Distinct(),
        ["Inner_name_rows"] = q => q.Select(d => new { Name = new { Name = d.Rank, N = d.Number + 1 } }),
        ["Inner_name_distinct_rows"] = q => q.Select(d => new { Name = new { Name = d.Rank, N = d.Number + 1 } }).Distinct(),
        ["Named_rows"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }),
        ["Named_distinct_rows"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct(),
        ["Deep_named_rows"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }),
        ["Deep_named_distinct_rows"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Distinct(),
        ["Value_named_as_owned_null"] = q => q.Select(d => new { A = d.Number, Address = d.Rank }).Distinct().Where(r => r.Address == null),
        ["Value_named_as_owned_not_null"] = q => q.Select(d => new { A = d.Number, Address = d.Rank }).Distinct().Where(r => r.Address != null),
        ["Value_named_as_owned_order"] = q => q.Select(d => new { A = d.Number, Address = d.Rank }).Distinct().OrderByDescending(r => r.Address).Take(1),
        ["Cond_number_distinct"] = q => q.GroupBy(d => d.Id).Select(g => new { K = g.Count() > 1 ? g.Key : 0 }).Distinct(),
        // A member with the name that the provider gives to a row that is a single value.
        ["Alias_key_where"] = q => q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).Where(k => k._v.n == 1),
        ["Alias_key_where_both"] = q => q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).Where(k => k.n == 2 && k._v.n == 1),
        ["Alias_key_where_outer"] = q => q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).Where(k => k.n == 1),
        ["Alias_key_count"] = q => new object?[] { q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).Count(k => k._v.n == 1) },
        ["Alias_key_any"] = q => new object?[] { q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).Any(k => k._v.n == 3) },
        ["Alias_key_order"] = q => q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).OrderBy(k => k._v.n).ThenByDescending(k => k.n).Take(1),
        ["Alias_key_max"] = q => new object?[] { q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).Max(k => k._v.n) },
        ["Alias_key_group"] = q => q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).GroupBy(k => k._v.n).Select(g => new { g.Key, X = g.Count() }),
        ["Alias_key_select"] = q => q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).Where(k => k.n > 1).Select(k => new { k._v.n }),
        ["Alias_key_union"] = q => q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).Union(q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key)).Where(k => k._v.n == 1),
        ["Alias_key_concat"] = q => q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key).Concat(q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number } }).Select(g => g.Key)).Where(k => k._v.n == 1),
        ["Alias_flat_key_where"] = q => q.GroupBy(d => new { n = d.Id, _v = d.Number }).Select(g => g.Key).Where(k => k._v == 1),
        ["Alias_flat_key_order"] = q => q.GroupBy(d => new { n = d.Id, _v = d.Number }).Select(g => g.Key).OrderBy(k => k._v).ThenByDescending(k => k.n).Take(1),
        ["Alias_flat_key_max"] = q => new object?[] { q.GroupBy(d => new { n = d.Id, _v = d.Number }).Select(g => g.Key).Max(k => k._v) },
        ["Alias_only_key_where"] = q => q.GroupBy(d => new { _v = d.Number }).Select(g => g.Key).Where(k => k._v == 1),
        ["Alias_only_key_max"] = q => new object?[] { q.GroupBy(d => new { _v = d.Number }).Select(g => g.Key).Max(k => k._v) },
        ["Alias_twice_where"] = q => q.GroupBy(d => new { n = d.Id, _v = new { n = d.Number, _v = new { n = d.Number + 5 } } }).Select(g => g.Key).Where(k => k._v._v.n == 6),
        ["Alias_distinct_where"] = q => q.Select(d => new { n = d.Id, _v = new { n = d.Number } }).Distinct().Where(r => r._v.n == 1),
        ["Alias_wrapped_key_where"] = q => q.GroupBy(d => new { n = d.Id, m = d.Number }).Select(g => new { _v = g.Key }).Where(r => r._v.m == 1),
        ["Alias_wrapped_key_order"] = q => q.GroupBy(d => new { n = d.Id, m = d.Number }).Select(g => new { _v = g.Key }).OrderBy(r => r._v.m).ThenByDescending(r => r._v.n).Take(1),
        ["Alias_wrapped_value_where"] = q => q.GroupBy(d => d.Number).Select(g => new { _v = g.Key }).Where(r => r._v == 1),
        ["Alias_wrapped_value_max"] = q => new object?[] { q.GroupBy(d => d.Number).Select(g => new { _v = g.Key }).Max(r => r._v) },
        ["Alias_wrapped_own_type_count"] = q => new object?[] { q.GroupBy(d => new Node { n = d.Id, _v = new Node { n = d.Number } }).Select(g => new Node { _v = g.Key }).Count(r => r._v!.n == 1) },
        ["Alias_wrapped_own_type_flat"] = q => q.GroupBy(d => new Node { n = d.Number }).Select(g => new Node { _v = g.Key }).Where(r => r._v!.n == 1),
        ["Alias_own_type_key_count"] = q => new object?[] { q.GroupBy(d => new Node { n = d.Id, _v = new Node { n = d.Number } }).Select(g => g.Key).Count(k => k._v!.n == 1) },
        ["Key_cast_to_base_count"] = q => new object?[] { q.GroupBy(d => new DerivedKey { N = d.Number }).Select(g => (BaseKey)g.Key).Count(k => k.N == 1) },
        ["Key_cast_to_base_max"] = q => new object?[] { q.GroupBy(d => new DerivedKey { N = d.Number }).Select(g => (BaseKey)g.Key).Max(k => k.N) },
        ["Alias_key_rank_null"] = q => q.GroupBy(d => new { d.Id, _v = d.Rank }).Select(g => g.Key).Where(k => k._v == null),
        // The value of a row has a member with the name of the element: the Date of a DateTime.
        ["Date_distinct_where"] = q => Boxed(q.Select(d => d.Date).Distinct().Where(x => x.Date == new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc))),
        ["Date_distinct_after"] = q => Boxed(q.Select(d => d.Date).Distinct().Where(x => x.Date > new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc))),
        ["Date_distinct_count"] = q => new object?[] { q.Select(d => d.Date).Distinct().Count(x => x.Date == new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc)) },
        ["Date_distinct_order"] = q => Boxed(q.Select(d => d.Date).Distinct().OrderBy(x => x.Date).ThenByDescending(x => x).Take(1)),
        ["Date_distinct_select"] = q => q.Select(d => d.Date).Distinct().Select(x => new { V = x.Date }),
        ["Date_wrapped_distinct_where"] = q => Boxed(q.Select(d => new { d.Date }).Distinct().Select(r => r.Date).Where(x => x.Date == new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc))),
        ["Date_member_distinct_where"] = q => q.Select(d => new { d.Date }).Distinct().Where(r => r.Date == new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc)),
        ["Date_union_where"] = q => Boxed(q.Select(d => d.Date).Union(q.Select(d => d.Date)).Where(x => x.Date == new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc))),
        ["Date_concat_where"] = q => Boxed(q.Select(d => d.Date).Concat(q.Select(d => d.Date)).Where(x => x.Date == new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc))),
        ["Date_concat_count"] = q => new object?[] { q.Select(d => d.Date).Concat(q.Select(d => d.Date)).Count(x => x.Date == new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc)) },
        ["Date_join_distinct_where"] = q => Boxed(q.Join(q, a => a.Id, b => b.Id, (a, b) => new { A = a, B = b }).Select(x => x.B.Date).Distinct().Where(x => x.Date == new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc))),
        ["Length_distinct_where"] = q => q.Select(d => d.Length).Distinct().Where(x => x.Length == 1)
    };

    // A Distinct over an object that the shaper makes (#474), and a third step after a GroupBy (#280, #469).
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Refusals = new()
    {
        // An object that the query makes compared with null, and a constant in one before a Concat: only the driver answers these (#280).
        ["Value_object_null"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }).Distinct().Where(r => r.P.Q == null),
        ["Value_object_not_null"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }).Distinct().Where(r => r.P.Q != null),
        ["Inner_name_not_null"] = q => q.Select(d => new { Name = new { Name = d.Rank, N = d.Number + 1 } }).Distinct().Where(r => r.Name != null),
        ["Named_is_null"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().Where(r => r.Address == null),
        ["Made_named_is_null"] = q => q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Distinct().Where(r => r.P == null),
        ["Deep_named_is_null"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Distinct().Where(r => r.P.Address == null),
        ["Value_object_null_concat"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }).Concat(q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank })).Where(r => r.P.Q == null),
        ["Value_object_not_null_concat"] = q => q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank }).Concat(q.Select(d => new { P = new { Q = new { A = d.Number + 1 }, B = d.Number + 2 }, Q = d.Rank })).Where(r => r.P.Q != null),
        ["Inner_name_not_null_concat"] = q => q.Select(d => new { Name = new { Name = d.Rank, N = d.Number + 1 } }).Concat(q.Select(d => new { Name = new { Name = d.Rank, N = d.Number + 1 } })).Where(r => r.Name != null),
        ["Named_is_null_concat"] = q => q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { Address = new Place { City = d.Name, Zip = d.Number + 1 } })).Where(r => r.Address == null),
        ["Made_named_is_null_concat"] = q => q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } }).Concat(q.Select(d => new { P = new Place { City = d.Name, Zip = d.Number + 1 } })).Where(r => r.P == null),
        ["Deep_named_is_null_concat"] = q => q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } }).Concat(q.Select(d => new { P = new { Address = new Place { City = d.Name, Zip = d.Number + 1 }, N = d.Number + 2 } })).Where(r => r.P.Address == null),
        ["Constant_where_concat"] = q => q.Select(d => new { Address = new { City = "a", N = d.Number + 1 } }).Concat(q.Select(d => new { Address = new { City = "a", N = d.Number + 1 } })).Where(r => r.Address.City == "a"),
        // .NET throws: an anonymous object can't be compared.
        ["Order_by_object"] = q => q.Select(d => new { P = new { d.Name, d.Number } }).Distinct().OrderBy(r => r.P),
        // Because of the converted member of the key, and with the driver too.
        ["Key_year_where"] = q => q.GroupBy(d => new { d.Id, d.Converted, d.Day, d.Date, P = new { d.Name } }).Select(g => g.Key).Where(k => k.Date.Year == 2020),
        ["Grouped_group"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().GroupBy(r => r.P.Name).Select(g => new { g.Key, X = g.Count() }),
        ["Grouped_group_rank"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().GroupBy(r => r.P.Rank).Select(g => new { g.Key, X = g.Count() }),
        ["Grouped_group_two"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().GroupBy(r => new { r.P.Name, r.P.Rank }).Select(g => new { g.Key.Name, g.Key.Rank, X = g.Count() }),
        ["Grouped_group_max"] = q => q.GroupBy(d => new { d.Name, d.Rank, d.Converted, d.Day }).Select(g => new { P = new { g.Key.Name, g.Key.Rank, g.Key.Converted, N = g.Count(), g.Key.Day, Q = new { Deep = g.Key.Name } } }).Distinct().GroupBy(r => r.P.Name).Select(g => new { g.Key, X = g.Max(r => r.P.Rank) }),
        ["Grouped_concat"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = g.Key } }).Distinct().Concat(q.Select(d => new { P = new { V = d.Name } })),
        ["Cond_key_distinct"] = q => q.GroupBy(d => new { d.Id, d.Name }).Select(g => new { K = g.Count() > 1 ? g.Key : null }).Distinct(),
        ["Cond_obj_distinct"] = q => q.GroupBy(d => d.Id).Select(g => new { K = g.Count() > 1 ? new { Id = g.Key } : null }).Distinct(),
        // After such a Distinct a member of the key is refused whatever its name is. The rows of the set operations are not made alike.
        ["Alias_id_key_distinct_where"] = q => q.GroupBy(d => new { d.Id, _v = new { Id = d.Number } }).Select(g => g.Key).Distinct().Where(k => k._v.Id == 1),
        ["Alias_id_key_distinct_max"] = q => new object?[] { q.GroupBy(d => new { d.Id, _v = new { Id = d.Number } }).Select(g => g.Key).Distinct().Max(k => k._v.Id) },
        ["Alias_id_key_distinct_order"] = q => q.GroupBy(d => new { d.Id, _v = new { Id = d.Number } }).Select(g => g.Key).Distinct().OrderBy(k => k._v.Id).ThenByDescending(k => k.Id).Take(1),
        ["Alias_id_flat_key_distinct_where"] = q => q.GroupBy(d => new { d.Id, _v = d.Number }).Select(g => g.Key).Distinct().Where(k => k._v == 1),
        ["Alias_mixed_union_count"] = q => new object?[] { q.GroupBy(d => new { _v = d.Number }).Select(g => g.Key).Union(q.GroupBy(d => d.Number).Select(g => new { _v = g.Key })).Count() },
        ["Alias_mixed_union_rows"] = q => q.GroupBy(d => new { _v = d.Number }).Select(g => g.Key).Union(q.GroupBy(d => d.Number).Select(g => new { _v = g.Key })),
        ["Alias_mixed_concat_swapped"] = q => q.GroupBy(d => d.Number).Select(g => new { _v = g.Key }).Concat(q.GroupBy(d => new { _v = d.Number }).Select(g => g.Key)).Where(r => r._v == 1),
        ["Alias_one_object_or_another_where"] = q => q.Join(q, a => a.Id, b => b.Id, (a, b) => new { A = a, B = b }).Select(x => x.B.Name == "a" ? new { _v = x.A.Number } : new { _v = 0 }).Distinct().Where(r => r._v == 1),
        ["Alias_one_object_or_another_union"] = q => new object?[] { q.Join(q, a => a.Id, b => b.Id, (a, b) => new { A = a, B = b }).Select(x => x.B.Name == "a" ? new { _v = x.A.Number } : new { _v = 0 }).Union(q.Select(d => new { _v = d.Number })).Count() }
    };

    public static TheoryData<string> Names => new(Queries.Keys);
    public static TheoryData<string> RefusedNames => new(Refusals.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Answers_as_over_objects(string name)
    {
        using var db = CreateContext();

        Assert.Equal(Text(Queries[name](Rows.AsQueryable())), Text(Queries[name](db.Rows.AsNoTracking())));
    }

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void Is_refused(string name)
    {
        using var db = CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(() => Refusals[name](db.Rows.AsNoTracking()).ToList());
    }

    private Db CreateContext()
    {
        var db = new Db(new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        if (!db.Rows.Any())
        {
            db.AddRange(Rows);
            db.SaveChanges();
        }

        return db;
    }

    private static IEnumerable<object?> Boxed(IQueryable<DateTime> rows) => rows.ToList().Cast<object?>();

    private static string Text(IEnumerable<object?> rows)
        => string.Join("\n", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));

    private static List<Row> Rows =>
    [
        new() { Id = 1, Rank = 3, Converted = 4, Day = DayOfWeek.Friday, Date = new(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc), Name = "a", Number = 1, Address = new() { City = "x", Zip = 5 }, Other = new() { City = "b", Zip = 6 } },
        new() { Id = 2, Converted = 4, Day = DayOfWeek.Monday, Length = "ab", Date = new(2020, 1, 2, 5, 0, 0, DateTimeKind.Utc), Name = "a", Number = 1, Address = new() { City = "x", Zip = 5 }, Other = new() { City = "a", Zip = 8 } },
        new() { Id = 3, Rank = 2, Converted = 5, Day = DayOfWeek.Friday, Date = new(2021, 1, 2, 0, 0, 0, DateTimeKind.Utc), Name = "b", Number = 7, Address = new() { City = "a", Zip = 9 }, Other = new() { City = "x", Zip = 5 } }
    ];

    public class Row
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Number { get; set; }
        public int? Rank { get; set; }
        public int Converted { get; set; }
        public DayOfWeek Day { get; set; }
        public DateTime Date { get; set; }
        public string Length { get; set; } = "x";
        public Address Address { get; set; } = null!;
        public Address Other { get; set; } = null!;
    }

    public class Address
    {
        public string City { get; set; } = "";
        public int Zip { get; set; }
    }

    public record Node
    {
        public int n { get; set; }
        public Node? _v { get; set; }
    }

    public record BaseKey
    {
        public int N { get; set; }
    }

    public record DerivedKey : BaseKey;

    public record Place
    {
        public string City { get; set; } = "";
        public int Zip { get; set; }
    }

    private class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Row> Rows { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Row>(b =>
            {
                b.Property(r => r.Id).ValueGeneratedNever();
                b.Property(r => r.Converted).HasConversion(v => v * 2, v => v / 2);
                b.Property(r => r.Day).HasConversion<string>();
                b.OwnsOne(r => r.Address, a =>
                {
                    a.Property(x => x.City).HasElementName("c").HasConversion(v => "!" + v, v => v.Substring(1));
                    a.Property(x => x.Zip).HasElementName("z");
                });
                b.OwnsOne(r => r.Other, a =>
                {
                    a.Property(x => x.City).HasElementName("c");
                    a.Property(x => x.Zip).HasElementName("z");
                });
            });
    }
}
