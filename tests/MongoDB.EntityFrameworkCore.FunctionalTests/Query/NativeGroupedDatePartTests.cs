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
/// Operators that read a part of a date, <c>x.Last.Year</c>, which is a key or an aggregate of a group (#558), a value in the rows of a <c>Distinct</c>, or chosen by
/// <c>??</c> or a conditional (#566); and those that read a single value after a <c>Distinct</c>.
/// </summary>
public class NativeGroupedDatePartTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTime Day = new(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    // A time of day that no row has, and no kind.
    private static DateTime Late => new(2020, 1, 2, 23, 0, 0);
    private static DateTime[] Lates => [Late];

    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Queries = new()
    {
        ["max, Where"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Where(x => x.Last.Year == 2020),
        ["max, Where Date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Where(x => x.Last.Date == Day),
        ["max, OrderBy"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).OrderByDescending(x => x.Last.Date).ThenBy(x => x.Key).Take(2),
        ["max, GroupBy"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).GroupBy(x => x.Last.Year).Select(g => new { g.Key, N = g.Count() }),
        ["max, Count"] = q => new object?[] { q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Count(x => x.Last.Year == 2020) },
        ["max, All"] = q => new object?[] { q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).All(x => x.Last.Year == 2020) },
        ["max, Max"] = q => new object?[] { q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Max(x => x.Last.Hour) },
        ["max, Take, Where"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).OrderBy(x => x.Key).Take(2).Where(x => x.Last.Hour > 5),
        ["max, part of a second group"] = q => q.GroupBy(d => new { d.Name, d.Number }).Select(g => new { g.Key.Name, Last = g.Max(d => d.Date) }).GroupBy(x => x.Name).Select(g => new { g.Key, M = g.Max(x => x.Last.Hour), S = g.Sum(x => x.Last.Year) }),
        ["max alone, Where"] = q => q.GroupBy(d => d.Name).Select(g => g.Max(d => d.Date)).Where(x => x.Year == 2020).Select(x => new { x }),
        ["max of a computed date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date.AddDays(1)) }).Where(x => x.Last.Day == 3),
        ["max of an owned date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Box.Date) }).Where(x => x.Last.Year == 2020),
        ["max of an element's date"] = q => q.SelectMany(d => d.Parts, (d, p) => new { d.Name, p.Date }).GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.Date) }).Where(x => x.Last.Year == 2020),
        ["max of a nullable date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Sent) }).Where(x => x.Last != null && x.Last.Value.Year == 2020),
        ["max and min"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, First = g.Min(d => d.Date), Last = g.Max(d => d.Date) }).Where(x => x.Last.Hour - x.First.Hour > 1),
        ["max with a time added"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Where(x => x.Last.AddDays(1).Day == 4),
        ["max after a Distinct"] = q => q.Select(d => new { d.Name, d.Date }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.Date) }).Where(x => x.Last.Year == 2020),
        ["max of distinct dates"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Select(d => d.Sent).Distinct().Max() }).Where(x => x.Last != null && x.Last.Value.Year == 2020),
        ["key, Where"] = q => q.GroupBy(d => d.Date).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Year == 2020),
        ["key alone, Where"] = q => q.GroupBy(d => d.When).Select(g => g.Key).Where(x => x.Date == Day).Select(x => new { x }),
        ["key, nullable"] = q => q.GroupBy(d => d.Sent).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key != null && x.Key.Value.Year == 2020),
        ["key, computed"] = q => q.GroupBy(d => d.Date.Date).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Year == 2020),
        ["whole key"] = q => q.GroupBy(d => new { d.Date, d.Name }).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Date.Year == 2020),
        ["whole key alone"] = q => q.GroupBy(d => new { d.Date, d.Name }).Select(g => g.Key).Where(x => x.Date.Date == Day),

        ["day as the key, year"] = q => q.GroupBy(d => d.Date.Date).Select(g => new { g.Key.Year, N = g.Count() }),
        ["day in the key, parts"] = q => q.GroupBy(d => new { Y = d.Date.Date, d.Name }).Select(g => new { g.Key.Y.Year, g.Key.Y.Month, g.Key.Y.Hour, g.Key.Y.DayOfWeek, g.Key.Y.Date, g.Key.Name, N = g.Count() }),
        ["day in the key, Where"] = q => q.GroupBy(d => new { Y = d.Date.Date, d.Name }).Where(g => g.Key.Y.Year == 2020).Select(g => new { g.Key.Y, N = g.Count() }),
        ["day in the key, Where Date"] = q => q.GroupBy(d => new { Y = d.Date.Date, d.Name }).Where(g => g.Key.Y.Date == Day).Select(g => new { g.Key.Y, N = g.Count() }),
        ["day in the key, OrderBy"] = q => q.GroupBy(d => new { Y = d.Date.Date, d.Name }).OrderByDescending(g => g.Key.Y.Day).ThenBy(g => g.Key.Name).Take(1).Select(g => new { g.Key.Y, N = g.Count() }),
        ["day in the key, AddDays, Where"] = q => q.GroupBy(d => d.Date.Date).Where(g => g.Key.AddDays(1).Day == 3).Select(g => new { g.Key, N = g.Count() }),
        ["day in the key and an aggregate"] = q => q.GroupBy(d => d.Date.Date).Select(g => new { X = g.Key.Year + g.Max(d => d.Number), N = g.Count(d => d.Date.Hour > g.Key.Hour) }),
        ["day in the key, chosen"] = q => q.GroupBy(d => new { Y = d.Date.Date, d.Number }).Select(g => new { H = (g.Key.Number == 1 ? g.Key.Y : Late).Hour, N = g.Count() }),
        ["changed date as the key, hour"] = q => q.GroupBy(d => d.When.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["day of an owned date as the key, day"] = q => q.GroupBy(d => d.Box.Date.Date).Select(g => new { g.Key.Day, N = g.Count() }),
        ["day of a date or another as the key, day"] = q => q.GroupBy(d => (d.Sent ?? d.When).Date).Select(g => new { g.Key.Day, N = g.Count() }),
        ["day of a conditional as the key, day"] = q => q.GroupBy(d => (d.Number == 1 ? d.Date : d.When).Date).Select(g => new { g.Key.Day, N = g.Count() }),
        ["nullable day as the key, day"] = q => q.GroupBy(d => d.Sent == null ? (DateTime?)null : d.Sent.Value.Date).Where(g => g.Key != null).Select(g => new { g.Key!.Value.Day, N = g.Count() }),
        ["nullable day as the key, null day"] = q => q.GroupBy(d => d.Sent == null ? (DateTime?)null : d.Sent.Value.Date).Select(g => new { D = g.Key == null ? (int?)null : g.Key.Value.Day, N = g.Count() }),
        ["day after a Distinct as the key, year"] = q => q.Select(d => new { d.Name, D = d.Date }).Distinct().GroupBy(x => x.D.Date).Select(g => new { g.Key.Year, N = g.Count() }),
        ["day of a max as the key, year"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, L = g.Max(d => d.Date) }).GroupBy(x => x.L.Date).Select(g => new { g.Key.Year, N = g.Count() }),
        ["first of the month as the key, year"] = q => q.GroupBy(d => new DateTime(d.Date.Year, d.Date.Month, 1)).Select(g => new { g.Key.Year, N = g.Count() }),
        ["day of a time with an offset as the key, year"] = q => q.GroupBy(d => d.At.Date).Select(g => new { g.Key.Year, g.Key.Day, N = g.Count() }),
        ["max of the dates of a list as the key, hour"] = q => q.GroupBy(d => d.Parts.Max(p => p.Date).AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["changed date of a whole key as the key, hour"] = q => q.GroupBy(d => new { Y = d.Date, d.Name }).Select(g => g.Key).GroupBy(x => x.Y.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["max of a changed date of a list as the key, hour"] = q => q.GroupBy(d => d.Parts.Select(p => p.Date.AddHours(1)).Max()).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["date of an item of a list as the key, hour"] = q => q.GroupBy(d => d.Parts[1].Date.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["day of the UTC time of an offset as the key, day"] = q => q.GroupBy(d => d.At.UtcDateTime.Date).Select(g => new { g.Key.Day, N = g.Count() }),
        ["day in the whole key, Max"] = q => new object?[] { q.GroupBy(d => new { Y = d.Date.Date, d.Name }).Select(g => g.Key).Max(x => x.Y) },
        ["day in the whole key, Min"] = q => new object?[] { q.GroupBy(d => new { Y = d.Date.Date, d.Name }).Select(g => new { g.Key, N = g.Count() }).Min(x => x.Key.Y) },
        ["day in the whole key, GroupBy"] = q => q.GroupBy(d => new { Y = d.Date.Date, d.Name }).Select(g => g.Key).GroupBy(x => x.Y).Select(g => new { g.Key, N = g.Count() }),
        ["day in the whole key, GroupBy, year"] = q => q.GroupBy(d => new { Y = d.Date.Date, d.Name }).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key.Y).Select(g => new { g.Key.Year, N = g.Sum(x => x.N) }),
        ["day in the whole key, max of a group"] = q => q.GroupBy(d => new { Y = d.Date.Date, d.Name }).Select(g => g.Key).GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Max(x => x.Y) }),
        ["day in the whole key, member, Max"] = q => new object?[] { q.GroupBy(d => new { Y = d.Date.Date, d.Name }).Select(g => new { K = new { g.Key.Y }, N = g.Count() }).Max(x => x.K.Y) },
        // Read back with the kind that the property has.
        ["local date in the whole key, Max"] = q => new object?[] { q.GroupBy(d => new { Y = d.Local, d.Name }).Select(g => g.Key).Max(x => x.Y) },
        ["local date in the whole key, GroupBy"] = q => q.GroupBy(d => new { Y = d.Local, d.Name }).Select(g => g.Key).GroupBy(x => x.Y).Select(g => new { g.Key, N = g.Count() }),
        ["max of a whole key's local date, GroupBy"] = q => q.GroupBy(d => new { Y = d.Local, d.Name }).Select(g => g.Key).GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Max(x => x.Y) }),

        ["??, Where"] = q => q.Where(d => (d.Sent ?? d.When).Hour > 0).Select(d => new { d.Id }),
        ["?? a value, Where"] = q => q.Where(d => (d.Sent ?? Day).Year == 2020).Select(d => new { d.Id }),
        ["?? a value that isn't UTC"] = q => q.Where(d => (d.Sent ?? new DateTime(2020, 1, 2, 23, 0, 0, DateTimeKind.Unspecified)).Hour == 23).Select(d => new { d.Id }),
        ["?? a captured value"] = q => q.Where(d => (d.Sent ?? Late).Hour == 23).Select(d => new { d.Id }),
        ["?? the clock"] = q => q.Where(d => (d.Sent ?? DateTime.UtcNow).Year > 2020).Select(d => new { d.Id }),
        ["??, twice"] = q => q.Where(d => (d.Sent ?? (d.Number == 1 ? d.When : Day)).Year == 2021).Select(d => new { d.Id }),
        ["??, OrderBy"] = q => q.OrderByDescending(d => (d.Sent ?? Late).Hour).ThenBy(d => d.Id).Select(d => new { d.Id }).Take(2),
        ["??, GroupBy"] = q => q.GroupBy(d => (d.Sent ?? Day).Date).Select(g => new { g.Key, N = g.Count() }),
        ["??, member of a Select"] = q => q.Select(d => new { d.Id, S = d.Sent ?? Day }).Where(x => x.S.Year == 2020),
        ["?? in a group"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, N = g.Max(d => (d.Sent ?? Late).Hour) }),
        ["?? over a max"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Sent) }).Where(x => (x.Last ?? Late).Hour == 23),
        ["?? the clock in UTC, Date"] = q => q.Where(d => (d.Sent ?? DateTime.UtcNow).AddDays(-7).Date < Day.AddYears(1)).Select(d => new { d.Id }),
        ["conditional, outer row"] = q => q.Where(d => d.Parts.Any(p => (p.Date.Hour > 4 ? p.Date : d.When).Day == 3)).Select(d => new { d.Id }),
        ["conditional, outer row, AddDays"] = q => q.Where(d => d.Parts.Any(p => (p.Date.Hour > 4 ? p.Date : d.When).AddDays(1).Day == 3)).Select(d => new { d.Id }),
        ["cast to nullable, Where"] = q => q.Select(d => new { d.Id, S = (DateTime?)d.Date }).Where(x => x.S!.Value.Hour > 4),
        ["cast to nullable, GroupBy"] = q => q.Select(d => (DateTime?)d.Box.Date).GroupBy(x => x!.Value.Year).Select(g => new { g.Key, N = g.Count() }),
        ["cast to nullable, Sum"] = q => new object?[] { q.Select(d => (DateTime?)d.When).Sum(x => (int?)x!.Value.Hour) },
        ["cast to nullable, missing"] = q => q.Where(d => d.Boss != null).Select(d => new { S = (DateTime?)d.Boss!.Date }).Where(x => x.S!.Value.Year == 2020),
        ["conditional, Where"] = q => q.Where(d => (d.Number == 1 ? d.Date : Late).Hour == 23).Select(d => new { d.Id }),
        ["cast to nullable, missing, Distinct"] = q => q.Where(d => d.Boss != null).Select(d => new { S = (DateTime?)d.Boss!.Date, d.Name }).Distinct().Where(x => x.S!.Value.Year == 2020),
        ["nullable, Union"] = q => q.Select(d => d.Sent).Union(q.Select(d => d.Sent)).Where(x => x != null && x.Value.Year == 2020).Select(x => new { x }),
        ["nullable, Concat"] = q => q.Select(d => new { d.Id, d.Sent }).Concat(q.Select(d => new { d.Id, d.Sent })).Where(x => x.Sent != null && x.Sent.Value.Hour == 5),
        ["conditional, null"] = q => q.Where(d => d.Number == 1 && (d.Number == 1 ? d.Date : (DateTime?)null)!.Value.Year == 2020).Select(d => new { d.Id }),
        ["conditional, owned"] = q => q.Where(d => (d.Number == 1 ? d.Box.Date : d.Date).Day == 3).Select(d => new { d.Id }),

        ["Distinct, GroupBy Date"] = q => q.Select(d => d.Date).Distinct().GroupBy(x => x.Date).Select(g => new { g.Key, N = g.Count() }),
        ["Distinct, GroupBy Year"] = q => q.Select(d => d.When).Distinct().GroupBy(x => x.Year).Select(g => new { g.Key, N = g.Count(), M = g.Max() }),
        ["Distinct, Take, Max"] = q => new object?[] { q.Select(d => d.Date).Distinct().OrderBy(x => x).Take(3).Max(x => x.Date) },
        ["Distinct, owned"] = q => q.Select(d => d.Box.Date).Distinct().Where(x => x.Hour == 5).Select(x => new { x }),
        ["Distinct, nullable"] = q => q.Select(d => d.Sent).Distinct().Where(x => x != null && x.Value.Hour == 5).Select(x => new { x }),
        ["Distinct, AddHours"] = q => q.Select(d => d.Date).Distinct().GroupBy(x => x.AddHours(1).Hour).Select(g => new { g.Key, N = g.Count() }),
        ["Distinct, date or null, GroupBy"] = q => q.Select(d => new { d.Id, L = d.Number == 1 ? d.Date : (DateTime?)null }).Distinct().Where(x => x.L != null).GroupBy(x => x.L!.Value.Year).Select(g => new { g.Key, N = g.Count() }),
        ["?? a value, AddHours"] = q => q.Where(d => (d.Sent ?? Late).AddHours(-1).Hour == 22).Select(d => new { d.Id }),
        ["?? a value, Date"] = q => q.Where(d => (d.Sent ?? Day).Date == Day).Select(d => new { d.Id }),
        ["max, AddHours"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Where(x => x.Last.AddHours(1).Hour == 6),
        ["Distinct, computed"] = q => q.Select(d => new { D = d.Date.AddHours(1), d.Name }).Distinct().Where(x => x.D.Hour == 1),

        ["computed max, Distinct"] = q => q.GroupBy(d => d.Name).Select(g => new { L = g.Max(d => d.Date.AddHours(1)) }).Distinct().Where(x => x.L.Hour == 6),
        ["computed max, Distinct, AddHours"] = q => q.GroupBy(d => d.Name).Select(g => new { L = g.Max(d => d.Date.AddHours(1)) }).Distinct().Where(x => x.L.AddHours(1).Hour == 7),
        ["Distinct, GroupBy, max"] = q => q.Select(d => new { d.Name, D = d.Date.AddHours(1) }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Max(x => x.D) }).Where(x => x.L.Hour == 6),
        ["Concat, GroupBy, max"] = q => q.Select(d => new { d.Name, D = d.Date }).Concat(q.Select(d => new { d.Name, D = d.When })).GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Max(x => x.D) }).Where(x => x.L.Hour == 5),

        ["value, Distinct, GroupBy"] = q => q.Select(d => d.Id).Distinct().GroupBy(x => x % 2).Select(g => new { g.Key, N = g.Count(), M = g.Max(), S = g.Sum(x => x * 2) }),
        ["value, Distinct, GroupBy itself"] = q => q.Select(d => d.Name).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }),
        ["value, Distinct, GroupBy Length"] = q => q.Select(d => d.Name).Distinct().GroupBy(x => x.Length).Select(g => new { g.Key, N = g.Count() }),
        ["value, Distinct, GroupBy object"] = q => q.Select(d => d.Id).Distinct().GroupBy(x => new { Odd = x % 2, Big = x > 3 }).Select(g => new { g.Key.Odd, g.Key.Big, N = g.Count() }),
        ["value, Distinct, Take, Sum"] = q => new object?[] { q.Select(d => d.Id).Distinct().OrderBy(x => x).Take(3).Sum(x => x * 2) },
        ["value, Distinct, Take, Max"] = q => new object?[] { q.Select(d => d.Name).Distinct().OrderBy(x => x).Take(2).Max(x => x.Length) },
        ["computed value, Distinct, GroupBy"] = q => q.Select(d => d.Id + 1).Distinct().GroupBy(x => x % 2).Select(g => new { g.Key, N = g.Count() }),
        ["converted value, Distinct, GroupBy itself"] = q => q.Select(d => d.Shifted).Distinct().GroupBy(x => x).Select(g => new { g.Key, N = g.Count() }),
        ["value of a reference, Distinct, GroupBy"] = q => q.Where(d => d.Boss != null).Select(d => d.Boss!.Number).Distinct().GroupBy(x => x % 2).Select(g => new { g.Key, N = g.Count() }),
        // The entity isn't there. The row of the Distinct isn't the document that the query began with.
        ["entity, Distinct, GroupBy null"] = q => q.Where(d => d.Boss != null).Select(d => d.Boss!.Boss).Distinct().GroupBy(x => x == null).Select(g => new { g.Key, N = g.Count() })
    };

    // The server would take the part from the stored time, which isn't the local one, or can't take it from a text.
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Refusals = new()
    {
        ["max of a local date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Local) }).Where(x => x.Last.Hour == 5),
        ["max of a local date, OrderBy"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Local) }).OrderBy(x => x.Last.Hour),
        ["max of a changed local date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Local.AddHours(1)) }).Where(x => x.Last.Hour == 5),
        ["local key"] = q => q.GroupBy(d => d.Local).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Hour == 5),
        ["whole key with a local date"] = q => q.GroupBy(d => new { d.Local, d.Name }).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Local.Hour == 5),
        ["max of distinct local dates"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Select(d => d.MaybeLocal).Distinct().Max() }).Where(x => x.Last!.Value.Hour == 5),
        ["max of a local date after a Distinct"] = q => q.Select(d => new { d.Name, d.Local }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.Local) }).Where(x => x.Last.Hour == 5),
        ["local key after a Distinct"] = q => q.Select(d => new { d.Name, d.Local }).Distinct().GroupBy(x => x.Local).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Hour == 5),
        ["max of a conditional local date, second group"] = q => q.GroupBy(d => new { d.Name, d.Number }).Select(g => new { g.Key.Name, L = g.Max(d => d.Number == 1 ? d.Local : (DateTime?)null) }).GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.L) }).Where(x => x.Last!.Value.Hour == 5),
        // A part of a missing value would be read as 0, where C# throws.
        ["key that is the value of a nullable"] = q => q.GroupBy(d => d.Sent!.Value).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key.Year).Select(g => new { g.Key, N = g.Count() }),
        ["whole key with the value of a nullable"] = q => q.GroupBy(d => new { S = d.Sent!.Value, d.Name }).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key.S.Year).Select(g => new { g.Key, N = g.Count() }),
        ["max of the value of a nullable"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Sent!.Value) }).GroupBy(x => x.Last.Year).Select(g => new { g.Key, N = g.Count() }),
        ["max of a changed date after a Distinct"] = q => q.Select(d => new { d.Name, d.Shifted }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.Shifted) }).Where(x => x.Last.Day == 2),
        ["max of a changed date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Shifted) }).Where(x => x.Last.Day == 2),
        ["Distinct of a local date, Count"] = q => new object?[] { q.Select(d => d.Local).Distinct().Count(x => x.Hour == 5) },
        ["Distinct of a local date, GroupBy"] = q => q.Select(d => d.Local).Distinct().GroupBy(x => x.Hour).Select(g => new { g.Key, N = g.Count() }),
        ["Distinct of a changed date, GroupBy"] = q => q.Select(d => d.Shifted).Distinct().GroupBy(x => x.Day).Select(g => new { g.Key, N = g.Count() }),
        ["Distinct of a conditional local date"] = q => q.Select(d => new { d.Name, L = d.Number == 1 ? d.Local : (DateTime?)null }).Distinct().Where(x => x.L!.Value.Hour == 5),
        ["local date or a value"] = q => q.Where(d => (d.MaybeLocal ?? Day).Hour == 5).Select(d => new { d.Id }),
        ["one local date or another"] = q => q.Where(d => (d.Number == 1 ? d.Date : d.Local).Hour == 5).Select(d => new { d.Id }),
        ["changed date or a value"] = q => q.Where(d => (d.Number == 1 ? d.Shifted : Day).Day == 2).Select(d => new { d.Id }),
        ["Distinct of the date of a reference"] = q => q.Where(d => d.Boss != null).Select(d => new { d.Boss!.Date, d.Name }).Distinct().Where(x => x.Date.Year == 2020),
        ["Union of the value of a nullable"] = q => q.Select(d => new { S = d.Sent!.Value }).Union(q.Select(d => new { S = d.Sent!.Value })).Where(x => x.S.Year == 2020),
        ["Concat of the value of a nullable"] = q => q.Select(d => new { S = d.Sent!.Value }).Concat(q.Select(d => new { S = d.Sent!.Value })).Where(x => x.S.Year == 2020),
        ["Distinct of the value of a nullable, GroupBy"] = q => q.Select(d => d.Sent!.Value).Distinct().GroupBy(x => x.Year).Select(g => new { g.Key, N = g.Count() }),
        // The time that a clock or a captured date shows depends on its kind, which the rows don't tell.
        ["cast of a local date"] = q => q.Where(d => ((DateTime?)d.Local)!.Value.Hour == 5).Select(d => new { d.Id }),
        ["Distinct of the clock"] = q => new object?[] { q.Select(d => DateTime.Today).Distinct().Count(x => x.Hour == 0) },
        ["Distinct of a date or a value"] = q => new object?[] { q.Select(d => new { d.Name, D = d.Number == 1 ? d.Date : Late }).Distinct().Count(x => x.D.Hour == 23) },
        ["Concat of a date or a value"] = q => new object?[] { q.Select(d => new { d.Name, D = d.Number == 1 ? d.Date : Late }).Concat(q.Select(d => new { d.Name, D = d.Date })).Count(x => x.D.Hour == 23) },
        ["max of a date or a value"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, L = g.Max(d => d.Number == 1 ? d.Date : Late) }).Where(x => x.L.Hour == 23),
        ["max of a date or a value, Distinct"] = q => q.GroupBy(d => d.Name).Select(g => new { L = g.Max(d => d.Number == 1 ? d.Date : Late) }).Distinct().Where(x => x.L.Hour == 23),
        ["Distinct of a date or a value, GroupBy, max"] = q => q.Select(d => new { d.Name, D = d.Number == 1 ? d.Date : Late }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Max(x => x.D) }).Where(x => x.L.Hour == 23),
        ["Distinct of a date or a value, GroupBy, key"] = q => q.Select(d => new { d.Name, D = d.Number == 1 ? d.Date : Late }).Distinct().GroupBy(x => x.D).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Hour == 23),
        ["Concat of a date or a value, GroupBy, max"] = q => q.Select(d => new { d.Name, D = d.Date }).Concat(q.Select(d => new { d.Name, D = d.Number == 1 ? d.Date : Late })).GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Max(x => x.D) }).Where(x => x.L.Hour == 23),
        ["day of a date or the clock"] = q => new object?[] { q.Count(d => (d.Sent ?? DateTime.Now).Date == DateTime.Today) },
        ["Distinct of a local date, AddHours"] = q => q.Select(d => d.Local).Distinct().GroupBy(x => x.AddHours(1).Hour).Select(g => new { g.Key, N = g.Count() }),
        ["max of a local date, AddHours"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, L = g.Max(d => d.Local) }).Where(x => x.L.AddHours(1).Hour == 5),
        // The rows without a boss have no value, which would be read as 0.
        ["Distinct of a missing date, GroupBy"] = q => q.Select(d => new { D = d.Boss!.Date }).Distinct().GroupBy(x => x.D.Year).Select(g => new { g.Key, N = g.Count() }),
        ["Distinct of a missing date alone, GroupBy"] = q => q.Select(d => d.Boss!.Date).Distinct().GroupBy(x => x.Year).Select(g => new { g.Key, N = g.Count() }),
        ["day of a local date as the key"] = q => q.GroupBy(d => d.Local.Date).Select(g => new { g.Key.Year, N = g.Count() }),
        ["day of a local date in the key"] = q => q.GroupBy(d => new { Y = d.Local.Date, d.Name }).Where(g => g.Key.Y.Year == 2020).Select(g => new { g.Key.Name }),
        ["changed local date as the key"] = q => q.GroupBy(d => d.Local.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["day of a date or a local date as the key"] = q => q.GroupBy(d => (d.Number == 1 ? d.Date : d.Local).Date).Select(g => new { g.Key.Day, N = g.Count() }),
        ["day of a local date in the whole key, Max"] = q => new object?[] { q.GroupBy(d => new { Y = d.Local.Date, d.Name }).Select(g => g.Key).Max(x => x.Y) },
        ["local date after a Distinct as the key"] = q => q.Select(d => new { d.Name, d.Local }).Distinct().GroupBy(x => x.Local.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["local date of a whole key as the key"] = q => q.GroupBy(d => new { Y = d.Local, d.Name }).Select(g => g.Key).GroupBy(x => x.Y).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["changed local date of a whole key as the key"] = q => q.GroupBy(d => new { Y = d.Local, d.Name }).Select(g => g.Key).GroupBy(x => x.Y.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["date or a value as the key"] = q => q.GroupBy(d => d.Number == 1 ? d.Date : Late).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["changed date or a value as the key"] = q => q.GroupBy(d => (d.Sent ?? Late).AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["changed date or the clock as the key"] = q => q.GroupBy(d => (d.Sent ?? DateTime.Now).AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["date or a value after a Distinct as the key"] = q => q.Select(d => new { d.Name, D = d.Number == 1 ? d.Date : Late }).Distinct().GroupBy(x => x.D.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["date or a value of a whole key as the key"] = q => q.GroupBy(d => new { Y = d.Number == 1 ? d.Date : Late, d.Name }).Select(g => g.Key).GroupBy(x => x.Y.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["date or a local date after a Concat as the key"] = q => q.Select(d => new { d.Name, D = d.Date }).Concat(q.Select(d => new { d.Name, D = d.Local })).GroupBy(x => x.D.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        // A captured date anywhere in the key.
        ["max of a date or a value of a list as the key"] = q => q.GroupBy(d => d.Parts.Max(p => p.Date.Hour > 4 ? p.Date : Late).AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["max of a date or a value of a list as the key, Where"] = q => q.GroupBy(d => new { Y = d.Parts.Max(p => p.Date.Hour > 4 ? p.Date : Late).AddHours(1) }).Where(g => g.Key.Y.Hour < 7).Select(g => new { N = g.Count() }),
        ["max of a date or the clock of a list as the key"] = q => q.GroupBy(d => d.Parts.Select(p => p.Date.Hour > 4 ? p.Date : DateTime.Now).Max().Date).Select(g => new { g.Key.Year, N = g.Count() }),
        ["item of an array of values as the key"] = q => q.GroupBy(d => new[] { d.Date, Late }.Max().AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["date or a value in the whole key, max of a group"] = q => q.GroupBy(d => new { Y = d.Number == 1 ? d.Date : Late, d.Name }).Select(g => g.Key).GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Max(x => x.Y) }),
        ["day of a date or a value in the whole key, max of a group"] = q => q.GroupBy(d => new { Y = (d.Sent ?? Late).Date, d.Name }).Select(g => g.Key).GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Max(x => x.Y) }),
        ["local date of a list as the key"] = q => q.GroupBy(d => d.Parts.Select(p => p.Local.AddHours(1)).Max()).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["local date of an item of a list as the key"] = q => q.GroupBy(d => d.Parts[1].Local.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["value in the whole key, max of a group"] = q => q.GroupBy(d => new { Y = Late, d.Name }).Select(g => g.Key).GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Max(x => x.Y) }),
        // The key of the rows without a date would be read as 0.
        ["value of a conditional of a whole key as the key"] = q => q.GroupBy(d => new { Y = (d.Number == 1 ? d.Date : (DateTime?)null)!.Value, d.Name }).Select(g => g.Key).GroupBy(x => x.Y).Select(g => new { g.Key, N = g.Count() }),
        ["changed value of a nullable of a whole key as the key"] = q => q.GroupBy(d => new { Y = d.Sent!.Value, d.Name }).Select(g => g.Key).GroupBy(x => x.Y.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["changed value of a nullable of a whole key and a count as the key"] = q => q.GroupBy(d => new { Y = d.Sent!.Value, d.Name }).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => new { H = x.Key.Y.AddHours(1), x.N }).Select(g => new { g.Key.H.Hour, N = g.Count() }),
        ["changed value of a nullable of a new object as the key"] = q => q.GroupBy(d => new { Y = d.Sent!.Value, d.Name }).Select(g => new { K = new { g.Key.Y } }).GroupBy(x => x.K.Y.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["changed value of a conditional of a whole key as the key"] = q => q.GroupBy(d => new { Y = (d.Number == 1 ? d.Date : (DateTime?)null)!.Value, d.Name }).Select(g => g.Key).GroupBy(x => x.Y.AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }),
        ["day of a converted date as the key"] = q => q.GroupBy(d => d.Shifted.Date).Select(g => new { g.Key.Day, N = g.Count() }),
        ["max of a text"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Text) }).Where(x => x.Last.Year == 2020),
        ["text key"] = q => q.GroupBy(d => d.Text).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Year == 2020)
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

    [Fact]
    public void A_null_in_the_rows_of_a_Distinct_is_not_read_as_0()
    {
        using var db = CreateContext();

        Assert.ThrowsAny<Exception>(
            () => db.Rows.AsNoTracking().Select(d => new { d.Id, L = d.Number == 1 ? d.Date : (DateTime?)null }).Distinct()
                .GroupBy(x => x.L!.Value.Year).Select(g => new { g.Key, N = g.Count() }).ToList());
    }

    [Fact]
    public void A_missing_number_in_the_rows_of_a_Distinct_is_not_read_as_0()
    {
        using var db = CreateContext();
        var rows = db.Rows.AsNoTracking();

        Assert.Throws<InvalidOperationException>(
            () => rows.Select(d => new { R = d.Boss!.Number }).Distinct().GroupBy(x => x.R % 2).Select(g => new { g.Key, N = g.Count() }).ToList());
        Assert.Throws<InvalidOperationException>(
            () => rows.Select(d => d.Boss!.Number).Distinct().GroupBy(x => x % 2).Select(g => new { g.Key, N = g.Count() }).ToList());
    }

    // The key of the rows without a date is null, which has no year, and isn't less than one.
    [Fact]
    public void A_day_that_is_missing_is_not_read_as_0()
    {
        using var db = CreateContext();
        var rows = db.Rows.AsNoTracking();
        var groups = rows.GroupBy(d => d.Sent!.Value.Date);

        Assert.Throws<InvalidOperationException>(() => groups.Select(g => new { g.Key.Year, N = g.Count() }).ToList());
        Assert.Throws<InvalidOperationException>(() => groups.Select(g => g.Key.Year).ToList());
        Assert.Throws<InvalidOperationException>(
            () => rows.GroupBy(d => new { D = d.Sent!.Value.Date, d.Name }).Select(g => new { g.Key.D.Year, N = g.Count() }).ToList());
        Assert.Empty(groups.Where(g => g.Key.Year < 2020).Select(g => new { N = g.Count() }).ToList());
        Assert.Equal([1, 3], groups.Where(g => g.Key.Year <= 2020).Select(g => g.Count()).ToList().Order());
    }

    [Fact]
    public void A_day_that_is_missing_is_filtered_and_sorted_as_a_missing_date_is()
    {
        using var db = CreateContext();
        var rows = db.Rows.AsNoTracking();
        var days = rows.GroupBy(d => d.Sent!.Value.Date);
        var dates = rows.GroupBy(d => d.Sent!.Value);

        Assert.Equal(dates.Where(g => !(g.Key.Year >= 2020)).Select(g => g.Count()).ToList().Order(), days.Where(g => !(g.Key.Year >= 2020)).Select(g => g.Count()).ToList().Order());
        Assert.Equal(dates.Where(g => g.Key.Year != 2020).Select(g => g.Count()).ToList().Order(), days.Where(g => g.Key.Year != 2020).Select(g => g.Count()).ToList().Order());
        Assert.Equal(dates.OrderBy(g => g.Key.Year).Select(g => g.Max(d => d.Id)).First(), days.OrderBy(g => g.Key.Year).Select(g => g.Max(d => d.Id)).First());
    }

    [Fact]
    public void Is_refused_before_the_provider_sees_it()
    {
        using var db = CreateContext();
        var rows = db.Rows.AsNoTracking();
        var late = Late;
        var lates = Lates;

        Assert.ThrowsAny<InvalidOperationException>(
            () => rows.GroupBy(d => d.Parts.Select(p => p.Date).Concat(lates).Max().AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }).ToList());
        Assert.ThrowsAny<InvalidOperationException>(
            () => rows.GroupBy(d => d.Parts.Select(p => p.Date).DefaultIfEmpty(late).Max().AddHours(1)).Select(g => new { g.Key.Hour, N = g.Count() }).ToList());

        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Rows.AsNoTracking().GroupBy(d => new { Y = d.Local.Date, d.Name }).Select(g => g.Key).GroupBy(x => x.Y)
                .Select(g => new { g.Key, N = g.Count() }).ToList());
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

    private static string Text(IEnumerable<object?> rows)
        => string.Join("\n", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));

    private static List<Row> Rows
    {
        get
        {
            List<Row> rows = [NewRow(1, "a", Day), NewRow(2, "a", Day.AddHours(5)), NewRow(3, "b", Day.AddHours(5)), NewRow(4, "b", Day.AddHours(31)), NewRow(5, "c", Day.AddYears(1).AddHours(1))];
            rows[2].Boss = rows[0];
            return rows;
        }
    }

    private static Row NewRow(int id, string name, DateTime date)
        => new()
        {
            Id = id, Name = name, Number = id % 2, Date = date, When = date, Sent = id == 5 ? null : date, Local = date.ToLocalTime(), MaybeLocal = date.ToLocalTime(), Shifted = date, Text = date, At = new(DateTime.SpecifyKind(date, DateTimeKind.Unspecified), TimeSpan.FromHours(1)),
            Box = new() { Date = date.AddDays(1) }, Parts = [new() { Date = date }, new() { Date = date.AddHours(1) }]
        };

    public class Row
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Number { get; set; }
        public int? BossId { get; set; }
        public Row? Boss { get; set; }
        public DateTime Date { get; set; }
        public DateTime When { get; set; }
        public DateTime? Sent { get; set; }
        public DateTime Local { get; set; }
        public DateTime? MaybeLocal { get; set; }
        public DateTime Shifted { get; set; }
        public DateTime Text { get; set; }
        public DateTimeOffset At { get; set; }
        public Dated Box { get; set; } = null!;
        public List<Dated> Parts { get; set; } = [];
    }

    public class Dated
    {
        public DateTime Date { get; set; }
        public DateTime Local { get; set; }
    }

    private class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Row> Rows { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Row>(b =>
            {
                b.Property(r => r.Id).ValueGeneratedNever();
                b.Property(r => r.When).HasElementName("w");
                b.Property(r => r.Local).HasDateTimeKind(DateTimeKind.Local);
                b.Property(r => r.MaybeLocal).HasDateTimeKind(DateTimeKind.Local);
                b.Property(r => r.Shifted).HasConversion(d => d.AddDays(1), d => d.AddDays(-1));
                b.Property(r => r.Text).HasConversion<string>();
                b.OwnsOne(r => r.Box, p => p.Property(x => x.Local).HasDateTimeKind(DateTimeKind.Local));
                b.OwnsMany(r => r.Parts, p => p.Property(x => x.Local).HasDateTimeKind(DateTimeKind.Local));
                b.HasOne(r => r.Boss).WithMany().HasForeignKey(r => r.BossId);
            });
    }
}
