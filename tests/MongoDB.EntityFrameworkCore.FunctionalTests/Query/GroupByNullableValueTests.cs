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

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Reading the value of a nullable key or aggregate of a group, with <c>Value</c> or a cast (#520). Where there is none it throws, as in .NET.
/// </summary>
public class GroupByNullableValueTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Queries = new()
    {
        ["Value"] = q => q.GroupBy(d => d.Score).Select(g => new { g.Key!.Value, X = g.Count() }),
        ["Bare_value"] = q => q.GroupBy(d => d.Score).Select(g => (object)g.Key!.Value),
        ["Cast"] = q => q.GroupBy(d => d.Score).Select(g => new { V = (int)g.Key!, X = g.Count() }),
        ["Composite_value"] = q => q.GroupBy(d => new { d.Score, d.Name }).Select(g => new { g.Key.Score!.Value, X = g.Count() }),
        ["Composite_cast"] = q => q.GroupBy(d => new { d.Score, d.Name }).Select(g => new { V = (int)g.Key.Score!, X = g.Count() }),
        ["Value_1"] = q => q.GroupBy(d => d.Score).Select(g => new { V = g.Key!.Value + 1 }),
        ["Cast_1"] = q => q.GroupBy(d => d.Score).Select(g => new { V = (int)g.Key! + 1 }),
        ["Value_in_a_condition"] = q => q.GroupBy(d => d.Score).Select(g => new { V = g.Key.HasValue ? g.Key!.Value : -1 }),
        ["Filtered_value"] = q => q.Where(d => d.Score != null).GroupBy(d => d.Score).Select(g => new { g.Key!.Value }),
        ["Group_filtered_value"] = q => q.GroupBy(d => d.Score).Where(g => g.Key != null).Select(g => new { g.Key!.Value }),
        ["Order_by_value"] = q => q.Where(d => d.Score != null).GroupBy(d => d.Score).OrderByDescending(g => g.Key!.Value).Select(g => new { g.Key }).Take(1),
        ["Date_value_year"] = q => q.GroupBy(d => d.Date).Select(g => new { g.Key!.Value.Year }),
        ["Date_value"] = q => q.GroupBy(d => d.Date).Select(g => new { g.Key!.Value }),
        ["Enum_value"] = q => q.GroupBy(d => d.Color).Select(g => new { g.Key!.Value }),
        ["Bool_value"] = q => q.GroupBy(d => d.Flag).Select(g => new { g.Key!.Value }),
        ["Max_value"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Max(d => d.Score)!.Value }),
        ["Max_cast"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Max(d => d.Score)! }),
        ["Sum_value"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Sum(d => d.Score)!.Value }),
        ["Nested_cast"] = q => q.GroupBy(d => d.Score).Select(g => new { P = new { V = (int)g.Key! } }),
        ["Nested_max_value"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { g.Max(d => d.Score)!.Value } }),
        ["Max_value_of_null_group"] = q => q.GroupBy(d => d.Id).Select(g => new { g.Max(d => d.Score)!.Value }),
        ["Max_cast_of_null_group"] = q => q.GroupBy(d => d.Id).Select(g => new { V = (int)g.Max(d => d.Score)! }),
        ["Cast_then_order"] = q => q.GroupBy(d => d.Score).Select(g => new { V = (int)g.Key!, X = g.Count() }).OrderBy(r => r.V).Take(9),
        ["Value_then_order"] = q => q.GroupBy(d => d.Score).Select(g => new { g.Key!.Value, X = g.Count() }).OrderBy(r => r.Value).Take(9),
        ["Cast_then_distinct"] = q => q.GroupBy(d => new { d.Score, d.Name }).Select(g => new { V = (int)g.Key.Score! }).Distinct(),
        ["Cast_then_min"] = q => new object?[] { q.GroupBy(d => d.Score).Select(g => new { V = (int)g.Key! }).Min(r => r.V) },
        ["Cast_then_select"] = q => q.GroupBy(d => d.Score).Select(g => new { V = (int)g.Key!, X = g.Count() }).Select(r => new { Y = r.V + 1 }),
        ["Cast_then_concat"] = q => q.GroupBy(d => d.Score).Select(g => new { V = (int)g.Key! }).Concat(q.Select(d => new { V = d.Number })),
        ["Cast_as_nullable_long"] = q => q.GroupBy(d => d.Score).Select(g => new { V = (long)g.Key! }),
        ["Key_value_date"] = q => q.GroupBy(d => d.Date).Select(g => new { g.Key!.Value.Date }),
        ["Composite_value_year"] = q => q.GroupBy(d => new { d.Date, d.Name }).Select(g => new { Y = g.Key.Date!.Value.Year + 1 }),
        ["Max_value_year"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Max(d => d.Date)!.Value.Year }),
        ["Where_value_year"] = q => q.Where(d => d.Date != null).GroupBy(d => d.Date).Where(g => g.Key!.Value.Year > 2020).Select(g => new { g.Key }),
        ["Average_value"] = q => q.GroupBy(d => d.Id).Select(g => new { g.Average(d => d.Score)!.Value }),
        ["Sum_value_of_null_group"] = q => q.GroupBy(d => d.Id).Select(g => new { g.Sum(d => d.Score)!.Value }),
        ["First_value"] = q => q.GroupBy(d => d.Name).Select(g => new { g.OrderBy(d => d.Id).First().Score!.Value }),
        ["First_value_of_null_group"] = q => q.GroupBy(d => d.Id).Select(g => new { g.OrderBy(d => d.Id).First().Score!.Value }),
        ["Max_value_then_order"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Max(d => d.Score)!.Value }).OrderBy(r => r.Value).Take(5),
        ["Max_value_then_sum"] = q => new object?[] { q.GroupBy(d => d.Name).Select(g => new { g.Max(d => d.Score)!.Value }).Sum(r => r.Value) },
        ["Max_value_min_value"] = q => q.GroupBy(d => d.Name).Select(g => new { V = g.Max(d => d.Score)!.Value - g.Min(d => d.Score)!.Value }),
        ["Where_max_value"] = q => q.GroupBy(d => d.Name).Where(g => g.Max(d => d.Score)!.Value > 4).Select(g => new { g.Key }),
        ["Result_selector"] = q => q.GroupBy(d => d.Name, (k, g) => new { k, g.Max(d => d.Score)!.Value }),
        ["Nested_value"] = q => q.GroupBy(d => d.Score).Select(g => new { P = new { g.Key!.Value } }),
        ["Computed_then_order"] = q => q.GroupBy(d => d.Score).Select(g => new { V = (int)g.Key! + 1 }).OrderBy(r => r.V),
        ["Guarded_then_order"] = q => q.GroupBy(d => d.Score).Select(g => new { V = g.Key != null ? (int)g.Key : -1 }).OrderBy(r => r.V),
        ["Guarded_then_where"] = q => q.GroupBy(d => d.Score).Select(g => new { V = g.Key.HasValue ? g.Key.Value : -1 }).Where(r => r.V != 4),
        ["Guarded_then_min"] = q => new object?[] { q.GroupBy(d => d.Score).Select(g => new { V = g.Key.HasValue ? g.Key.Value : -1 }).Min(r => r.V) },
        ["Sum_computed_then_order"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Sum(d => d.Score)! + 1 }).OrderBy(r => r.V),
        ["Max_less_min_then_order"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Max(d => d.Score)! - (int)g.Min(d => d.Score)! }).OrderBy(r => r.V),
        ["Negated_in_a_condition"] = q => q.GroupBy(d => d.Score).Select(g => new { V = g.Key!.Value < 0 ? -g.Key.Value : g.Key.Value }),
        ["Divided_in_a_condition"] = q => q.GroupBy(d => d.Score).Select(g => new { V = g.Key!.Value > 4 ? 1 : g.Key.Value }),
        ["Coalesce_with_a_value"] = q => q.GroupBy(d => d.Score).Select(g => new { V = g.Key ?? g.Max(d => d.Score)!.Value }),
        ["Cast_to_another_type"] = q => q.GroupBy(d => d.Score).Select(g => new { V = (double)g.Key! / 2 }),
        ["Cast_to_long_computed"] = q => q.GroupBy(d => d.Score).Select(g => new { V = (long)g.Key! + 1 }),
        ["Value_of_a_sum"] = q => q.GroupBy(d => d.Score).Select(g => new { (g.Key + 1)!.Value })
    };

    // A null isn't noticed in the rows of these: a later operator on the server reads it.
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> QueriesForValues = new()
    {
        ["Cast_then_groupby"] = q => q.GroupBy(d => new { d.Score, d.Name }).Select(g => new { V = (int)g.Key.Score!, X = g.Count() }).GroupBy(r => r.V).Select(g => new { g.Key, S = g.Sum(r => r.X) }),
        ["Max_in_a_second_GroupBy"] = q => q.GroupBy(d => new { d.Score, d.Name }).Select(g => new { V = (int)g.Key.Score!, X = g.Count() }).GroupBy(r => r.X).Select(g => new { g.Key, S = g.Max(r => r.V) }),
        ["Min_and_list_in_a_second_GroupBy"] = q => q.GroupBy(d => new { d.Score, d.Name }).Select(g => new { V = (int)g.Key.Score!, X = g.Count() }).GroupBy(r => r.X).Select(g => new { g.Key, S = g.Min(r => r.V), L = g.Select(r => r.V).ToList() }),
        ["Whole_key_of_a_second_GroupBy"] = q => q.GroupBy(d => new { d.Score, d.Name }).Select(g => new { V = (int)g.Key.Score!, X = g.Count() }).GroupBy(r => new { r.V, r.X }).Select(g => new { g.Key, N = g.Count() }),
        ["Nested_key_of_a_second_GroupBy"] = q => q.GroupBy(d => new { d.Score, d.Name }).Select(g => new { V = (int)g.Key.Score!, X = g.Count() }).GroupBy(r => r.V).Select(g => new { P = new { g.Key }, B = g.Key > 4 }),
        ["Average_of_a_cast"] = q => new object?[] { q.GroupBy(d => d.Score).Select(g => (int)g.Key!).Average() },
        ["Average_of_a_distinct_cast"] = q => new object?[] { q.GroupBy(d => new { d.Score, d.Name }).Select(g => (int)g.Key.Score!).Distinct().Average() }
    };

    public static TheoryData<string, bool> Cases
    {
        get
        {
            var cases = new TheoryData<string, bool>();
            foreach (var name in Queries.Keys)
            {
                cases.Add(name, false);
                cases.Add(name, true);
            }

            return cases;
        }
    }

    public static TheoryData<string> Names => new(QueriesForValues.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Goes_on_after_a_cast(string name)
    {
        using var db = Create(withNulls: false);

        Assert.Equal(Answer(QueriesForValues[name], Rows(false).AsQueryable()), Answer(QueriesForValues[name], db.Rows.AsNoTracking()));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Answers_as_over_objects(string name, bool withNulls)
    {
        using var db = Create(withNulls);
        var rows = Rows(withNulls);

        Assert.Equal(Answer(Queries[name], rows.AsQueryable()), Answer(Queries[name], db.Rows.AsNoTracking()));
    }

    [Fact]
    public void A_filter_leaves_out_a_group_without_a_value()
    {
        using var db = Create(withNulls: true);

        Assert.Equal([5], db.Rows.GroupBy(r => r.Score).Where(g => g.Key!.Value > 4).Select(g => g.Key).ToList());
    }

    private const string NoValue = "no value";

    private static string Answer(Func<IQueryable<Row>, IEnumerable<object?>> query, IQueryable<Row> rows)
    {
        try
        {
            return string.Join("\n", query(rows).ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));
        }
        catch (InvalidOperationException e) when (e.Message.Contains("Nullable object") || e.Message.Contains("null") && !e.Message.Contains("translated"))
        {
            return NoValue;
        }
    }

    public enum Color { None, Red }

    public class Row
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Number { get; set; }
        public int? Score { get; set; }
        public DateTime? Date { get; set; }
        public Color? Color { get; set; }
        public bool? Flag { get; set; }
    }

    private static List<Row> Rows(bool withNulls)
    {
        List<Row> rows =
        [
            new() { Id = 1, Name = "a", Number = 1, Score = 4, Date = Day(2020, 1), Color = Color.Red, Flag = true },
            new() { Id = 2, Name = "a", Number = 2, Score = 4, Date = Day(2021, 1), Color = Color.None, Flag = false },
            new() { Id = 3, Name = "b", Number = 3, Score = 5, Date = Day(2021, 5), Color = Color.Red, Flag = true }
        ];
        if (withNulls)
            rows.Add(new() { Id = 4, Name = "b", Number = 4 });

        return rows;

        static DateTime Day(int year, int month) => new(year, month, 2, 3, 0, 0, DateTimeKind.Utc);
    }

    private Db Create(bool withNulls)
    {
        var name = nameof(GroupByNullableValueTests) + withNulls;
        var db = new Db(name, new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, CollectionCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        if (!db.Rows.Any())
        {
            db.AddRange(Rows(withNulls));
            db.SaveChanges();
        }

        return db;
    }

    private sealed class CollectionCacheKeyFactory : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime)
            => (context.GetType(), ((Db)context).Collection, designTime);
    }

    private class Db(string collection, DbContextOptions<Db> options) : DbContext(options)
    {
        public string Collection => collection;
        public DbSet<Row> Rows { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Row>(b =>
            {
                b.ToCollection(collection);
                b.Property(r => r.Id).ValueGeneratedNever();
            });
    }
}
