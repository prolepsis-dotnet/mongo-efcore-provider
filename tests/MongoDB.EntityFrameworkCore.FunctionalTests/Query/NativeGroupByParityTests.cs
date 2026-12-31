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
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Grouped queries that must give the same answer as over objects, over documents in which a null is stored both as a missing element and
/// as an explicit null, and over values with converters.
/// </summary>
[XUnitCollection("QueryTests")]
public class NativeGroupByParityTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Status { New, Shipped }

    public class Row
    {
        public int Id { get; set; }
        public string Country { get; set; } = "";
        public string? City { get; set; }
        public int? Rank { get; set; }
        public bool Bo { get; set; }
        public bool BoString { get; set; }
        public Status StatusString { get; set; }
        public decimal Amount { get; set; }
    }

    private static readonly List<Row> Rows =
    [
        R(1, "US", "NY", 5, true), R(2, "US", null, null, false), R(3, "US", null, 3, true), R(4, "UK", "LON", 9, false),
        R(5, "UK", null, null, true), R(6, "FR", null, null, false), R(7, "FR", null, null, false), R(8, "DE", "BER", 1, true)
    ];

    private static Row R(int id, string country, string? city, int? rank, bool flag)
        => new()
        {
            Id = id, Country = country, City = city, Rank = rank, Bo = flag, BoString = flag,
            StatusString = flag ? Status.New : Status.Shipped, Amount = id
        };

    private static readonly Dictionary<string, Func<IQueryable<Row>, object?>> Queries = new()
    {
        // Missing and explicit nulls are one null.
        ["null key"] = r => r.GroupBy(x => x.City).Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["where key is null"] = r => r.GroupBy(x => x.City).Where(g => g.Key == null).Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["key is null as a value"] = r => r.GroupBy(x => x.City).Select(g => new { g.Key, E = g.Key == null }).ToList(),
        ["key coalesce"] = r => r.GroupBy(x => x.City).Select(g => new { K = g.Key ?? "-", N = g.Count() }).ToList(),
        ["result where key is null"] = r => r.GroupBy(x => x.City).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key == null).ToList(),
        ["composite key where member is null"] = r => r.GroupBy(x => new { x.Country, x.City }).Where(g => g.Key.City == null)
            .Select(g => new { g.Key.Country, N = g.Count() }).ToList(),
        ["composite key"] = r => r.GroupBy(x => new { x.Country, x.City }).Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["string key concat"] = r => r.GroupBy(x => x.City).Select(g => new { K = g.Key + "!", N = g.Count() }).ToList(),
        ["count is null"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, N = g.Count(o => o.City == null) }).ToList(),
        ["count not null"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, N = g.Count(o => o.City != null) }).ToList(),
        ["count less than"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, N = g.Count(o => o.Rank < 6) }).ToList(),
        ["count not less than"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, N = g.Count(o => !(o.Rank < 6)) }).ToList(),
        ["any is null"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, N = g.Any(o => o.City == null) }).ToList(),
        ["all not null"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, N = g.All(o => o.City != null) }).ToList(),
        ["sum of a null check"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, N = g.Sum(o => o.City == null ? 1 : 0) }).ToList(),
        ["aggregates of a nullable"] = r => r.GroupBy(x => x.Country)
            .Select(g => new { g.Key, S = g.Sum(o => o.Rank), N = g.Min(o => o.Rank), M = g.Max(o => o.Rank), A = g.Average(o => o.Rank) })
            .ToList(),
        ["lists with nulls"] = r => r.GroupBy(x => x.Country).Select(g => new
        {
            g.Key,
            C = g.OrderBy(o => o.Id).Select(o => o.City).ToList(),
            R = g.OrderBy(o => o.Id).Select(o => o.Rank).ToList()
        }).ToList(),
        ["first of nulls"] = r => r.GroupBy(x => x.Country)
            .Select(g => new { g.Key, F = g.OrderByDescending(o => o.Id).Select(o => o.Rank).First() }).ToList(),
        ["sort with nulls"] = r => r.GroupBy(x => x.Country)
            .Select(g => new { g.Key, F = g.OrderBy(o => o.City).ThenBy(o => o.Id).Select(o => o.Id).First() }).ToList(),
        ["distinct count"] = r => r.GroupBy(x => x.Country)
            .Select(g => new { g.Key, C = g.Select(o => o.City).Distinct().Count(), R = g.Select(o => o.Rank).Distinct().Count() }).ToList(),
        ["distinct over a null key"] = r => r.GroupBy(x => new { x.City, x.Rank }).Select(g => g.Key.City).Distinct().ToList(),
        ["union over a null key"] = r => r.GroupBy(x => x.City).Select(g => new { g.Key, N = g.Count() })
            .Union(r.GroupBy(x => x.City).Select(g => new { g.Key, N = g.Count() })).ToList(),
        ["intersect"] = r => r.GroupBy(x => x.City).Select(g => g.Key)
            .Intersect(r.Where(o => o.Id % 2 == 0).Select(o => o.City)).ToList(),
        ["except"] = r => r.GroupBy(x => x.City).Select(g => g.Key)
            .Except(r.Where(o => o.Id % 2 == 0).Select(o => o.City)).ToList(),

        // A bool as a condition.
        ["bool key filter"] = r => r.GroupBy(x => x.Bo).Where(g => g.Key).Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["bool key negated filter"] = r => r.GroupBy(x => x.Bo).Where(g => !g.Key).Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["bool key and count filter"] = r => r.GroupBy(x => x.Bo).Where(g => g.Key && g.Count() > 0).Select(g => g.Key).ToList(),
        ["bool key or count filter"] = r => r.GroupBy(x => x.Bo).Where(g => g.Key || g.Count() > 100).Select(g => g.Key).ToList(),
        ["composite bool key filter"] = r => r.GroupBy(x => new { x.Bo, x.Country }).Where(g => g.Key.Bo)
            .Select(g => new { g.Key.Country, N = g.Count() }).ToList(),
        ["result bool filter"] = r => r.GroupBy(x => x.Bo).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key).ToList(),
        ["result bool negated filter"] = r => r.GroupBy(x => x.Bo).Select(g => new { g.Key, N = g.Count() }).Where(x => !x.Key).ToList(),
        ["bare result bool filter"] = r => r.GroupBy(x => x.Bo).Select(g => g.Key).Where(k => k).ToList(),
        ["bool key conditional"] = r => r.GroupBy(x => x.Bo).Select(g => new { V = g.Key ? 1 : 0, W = !g.Key, N = g.Count() }).ToList(),
        ["bool key order"] = r => r.GroupBy(x => x.Bo).OrderByDescending(g => g.Key).Select(g => g.Key).Take(1).ToList(),
        ["bool element counts"] = r => r.GroupBy(x => x.Country)
            .Select(g => new { g.Key, N = g.Count(o => o.Bo), M = g.Count(o => !o.Bo) }).ToList(),
        ["converted bool key filter"] = r => r.GroupBy(x => x.BoString).Where(g => g.Key)
            .Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["converted bool result filter"] = r => r.GroupBy(x => x.BoString).Select(g => new { g.Key, N = g.Count() })
            .Where(x => x.Key).ToList(),
        ["converted bool conditional"] = r => r.GroupBy(x => x.BoString).Select(g => new { V = g.Key ? 1 : 0, N = g.Count() }).ToList(),

        // Converted values across set operations.
        ["converted key union"] = r => r.GroupBy(x => x.StatusString).Select(g => new { g.Key, N = g.Count() })
            .Union(r.GroupBy(x => x.StatusString).Select(g => new { g.Key, N = g.Count() })).ToList(),
        ["converted key concat then filter"] = r => r.GroupBy(x => x.StatusString).Select(g => new { g.Key, N = g.Count() })
            .Concat(r.GroupBy(x => x.StatusString).Select(g => new { g.Key, N = g.Count() })).Where(x => x.Key == Status.New).ToList(),
        ["converted first concat last"] = r => r.GroupBy(x => x.Country)
            .Select(g => new { g.Key, F = g.OrderBy(o => o.Id).Select(o => o.StatusString).First() })
            .Concat(r.GroupBy(x => x.Country).Select(g => new { g.Key, F = g.OrderBy(o => o.Id).Select(o => o.StatusString).Last() })).ToList(),
        ["converted list concat"] = r => r.GroupBy(x => x.Country)
            .Select(g => new { g.Key, L = g.OrderBy(o => o.Id).Select(o => o.StatusString).ToList() })
            .Concat(r.GroupBy(x => x.Country)
                .Select(g => new { g.Key, L = g.OrderBy(o => o.Id).Select(o => o.StatusString).ToList() })).ToList(),

        // Operators over the grouped rows.
        ["compound group filter"] = r => r.GroupBy(x => x.Country).Where(g => g.Count() > 1 && g.Key != "US")
            .Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["group filter over the elements"] = r => r.GroupBy(x => x.Country).Where(g => g.Any(o => o.Amount > 3) || g.All(o => o.Amount < 4))
            .Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["sorted and paged groups"] = r => r.GroupBy(x => x.Country).OrderBy(g => g.Count() * 2).ThenBy(g => g.Key).Skip(1).Take(2)
            .Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["count after skip"] = r => r.GroupBy(x => x.Country).Where(g => g.Count() > 1).Skip(1).Count(),
        ["all over groups"] = r => r.GroupBy(x => x.Country).All(g => g.Count() > 0 && g.Key != "XX"),
        ["single after select"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, T = g.Sum(o => o.Amount) })
            .Single(x => x.Key == "UK"),
        ["first of nothing"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, T = g.Sum(o => o.Amount) })
            .Where(x => x.Key == "ZZ").First(),
        ["first of an empty group"] = r => r.GroupBy(x => x.Country)
            .Select(g => new { g.Key, L = g.Where(e => e.Id < 0).Select(e => e.Id).First() }).ToList(),
        ["grouped twice"] = r => r.GroupBy(x => x.Country).Select(g => new { g.Key, N = g.Count() })
            .GroupBy(x => x.N).Select(g => new { g.Key, M = g.Count() }).Where(x => x.Key > 1).ToList(),
        ["distinct then grouped"] = r => r.Select(x => new { x.Country, x.City }).Distinct().GroupBy(x => x.Country)
            .Select(g => new { g.Key, N = g.Count() }).Where(x => x.N > 1).ToList()
    };

    public static TheoryData<string> Names => new(Queries.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Grouped_query_answers_as_over_objects(string name)
    {
        using var db = Create(name);
        var query = Queries[name];

        Assert.Equal(Answer(() => query(Rows.AsQueryable())), Answer(() => query(db.Entities.AsNoTracking())));
    }

    // Rows in an order the query doesn't fix are compared as a set.
    private static string Answer(Func<object?> query)
    {
        try
        {
            var result = query();
            return result is System.Collections.IEnumerable rows and not string
                ? string.Join(" | ", rows.Cast<object?>().Select(r => JsonSerializer.Serialize(r)).OrderBy(r => r, StringComparer.Ordinal))
                : JsonSerializer.Serialize(result);
        }
        catch (InvalidOperationException)
        {
            // Both sides must throw it; the messages differ.
            return nameof(InvalidOperationException);
        }
    }

    private SingleEntityDbContext<Row> Create(string name)
    {
        var collection = database.NewCollection<Row>(nameof(Grouped_query_answers_as_over_objects), name);

        // Odd ids lack a null element, even ids hold an explicit null.
        collection.Insert(Rows.Select(r =>
        {
            var document = new BsonDocument
            {
                { "_id", r.Id }, { "Country", r.Country }, { "Bo", r.Bo }, { "BoString", r.BoString ? "1" : "0" },
                { "StatusString", r.StatusString.ToString() }, { "Amount", new BsonDecimal128(r.Amount) }
            };
            if (r.City is not null)
                document["City"] = r.City;
            else if (r.Id % 2 == 0)
                document["City"] = BsonNull.Value;
            if (r.Rank is not null)
                document["Rank"] = r.Rank.Value;
            else if (r.Id % 2 == 0)
                document["Rank"] = BsonNull.Value;
            return document;
        }).ToArray());

        return SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb => mb.Entity<Row>(b =>
            {
                b.Property(x => x.BoString).HasConversion<string>();
                b.Property(x => x.StatusString).HasConversion<string>();
            }),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });
    }
}
