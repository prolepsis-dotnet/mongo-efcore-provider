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

/// <summary>A cast of a key or an aggregate of a group to another type of number, which can lose the fraction (#522).</summary>
public class GroupByNumberCastTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Queries = new()
    {
        ["Key_itself"] = q => q.GroupBy(d => (int)d.Double).Select(g => new { g.Key, N = g.Count() }),
        ["Key"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (int)g.Key }),
        ["Key_nullable"] = q => q.GroupBy(d => d.Optional).Select(g => new { V = (int)g.Key!.Value }),
        ["Key_decimal"] = q => q.GroupBy(d => d.Decimal).Select(g => new { V = (int)g.Key }),
        ["Key_float_to_long"] = q => q.GroupBy(d => d.Float).Select(g => new { V = (long)g.Key }),
        ["Key_long_to_int"] = q => q.GroupBy(d => d.Long).Select(g => new { V = (int)g.Key }),
        ["Key_double_to_decimal"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (decimal)g.Key }),
        ["Key_decimal_to_double"] = q => q.GroupBy(d => d.Decimal).Select(g => new { V = (double)g.Key }),
        ["Key_double_to_float"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (float)g.Key }),
        ["Key_computed"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (int)g.Key + 1 }),
        ["Key_composite"] = q => q.GroupBy(d => new { d.Double, d.Name }).Select(g => new { V = (int)g.Key.Double }),
        ["Key_bare"] = q => q.GroupBy(d => d.Double).Select(g => (object)(int)g.Key),
        ["Key_nested"] = q => q.GroupBy(d => d.Double).Select(g => new { P = new { V = (int)g.Key } }),
        ["Key_where"] = q => q.GroupBy(d => d.Double).Where(g => (int)g.Key == 4).Select(g => new { g.Key }),
        ["Key_order"] = q => q.GroupBy(d => d.Double).OrderBy(g => (int)g.Key).ThenBy(g => g.Key).Select(g => new { g.Key }).Take(1),
        ["Max"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Max(d => d.Double) }),
        ["Max_nullable"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Max(d => d.Optional)! }),
        ["Sum"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Sum(d => d.Double) }),
        ["Average"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Average(d => d.Long) }),
        ["Sum_decimal"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (long)g.Sum(d => d.Decimal) }),
        ["Sum_of_cast"] = q => q.GroupBy(d => d.Name).Select(g => new { V = g.Sum(d => (int)d.Double) }),
        ["List_of_cast"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, V = g.OrderBy(d => d.Id).Select(d => (int)d.Double).ToList() }),
        ["Key_as_nullable_int"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (int?)g.Key }),
        ["Nested_max"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (int)g.Max(d => d.Double) } }),
        ["Nested_average"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, P = new { V = (int)g.Average(d => d.Long) } }),
        ["Nested_sum_decimal"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (long)g.Sum(d => d.Decimal) } }),
        ["Nested_twice"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { Q = new { V = (int)g.Sum(d => d.Double) } } }),
        ["Nested_nullable"] = q => q.GroupBy(d => d.Name).Select(g => new { P = new { V = (int?)g.Max(d => d.Optional) } }),
        ["Nested_key_decimal"] = q => q.GroupBy(d => d.Decimal).Select(g => new { P = new { V = (int)g.Key, W = g.Count() } }),
        ["Bare_average"] = q => q.GroupBy(d => d.Name).Select(g => (object)(int)g.Average(d => d.Double)),
        ["Result_selector"] = q => q.GroupBy(d => d.Name, (k, g) => new { k, V = (int)g.Average(d => d.Double) }),
        ["Then_where"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Average(d => d.Double) }).Where(r => r.V == 4),
        ["Then_order"] = q => q.GroupBy(d => d.Name).Select(g => new { V = (int)g.Sum(d => d.Double) }).OrderBy(r => r.V).Take(1),
        ["Cast_back"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (double)(int)g.Key }),
        ["Array"] = q => q.GroupBy(d => d.Name).Select(g => new { V = new[] { (int)g.Max(d => d.Double), (int)g.Min(d => d.Double) } }),
        ["Distinct"] = q => q.GroupBy(d => d.Double).Select(g => new { V = (int)g.Key }).Distinct()
    };

    public static TheoryData<string> Names => new(Queries.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Answers_as_over_objects(string name)
    {
        using var db = new Db(new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        if (!db.Rows.Any())
        {
            db.AddRange(Rows);
            db.SaveChanges();
        }

        Assert.Equal(Text(Queries[name](Rows.AsQueryable())), Text(Queries[name](db.Rows.AsNoTracking())));
    }

    private static string Text(IEnumerable<object?> rows)
        => string.Join("\n", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));

    private static List<Row> Rows =>
    [
        new() { Id = 1, Name = "a", Double = 4.5, Optional = 4.5, Decimal = 4.5m, Long = 7, Float = 2.5f },
        new() { Id = 2, Name = "a", Double = 4.7, Optional = 4.7, Decimal = 4.7m, Long = 8, Float = 3.5f },
        new() { Id = 3, Name = "b", Double = -5.5, Optional = -5.5, Decimal = -5.5m, Long = 9, Float = -1.5f }
    ];

    public class Row
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public double Double { get; set; }
        public double? Optional { get; set; }
        public decimal Decimal { get; set; }
        public long Long { get; set; }
        public float Float { get; set; }
    }

    private class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Row> Rows { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Row>().Property(r => r.Id).ValueGeneratedNever();
    }
}
