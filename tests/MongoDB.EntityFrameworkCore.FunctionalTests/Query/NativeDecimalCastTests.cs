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

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A whole number cast to <see cref="decimal"/> (#271). The server divides and averages whole numbers as doubles, which keep about 15 digits, and
/// a sum or product of them that doesn't fit in a <see cref="long"/> becomes a double too, unless they are converted first. Every result is
/// compared with LINQ to Objects over the same rows.
/// </summary>
public class NativeDecimalCastTests(NativeDecimalCastTests.Fixture fixture) : IClassFixture<NativeDecimalCastTests.Fixture>
{
    public class Row
    {
        public int Id { get; set; }
        public int G { get; set; }
        public int K { get; set; }
        public int? NK { get; set; }
        public long L { get; set; }
        public short S { get; set; }
        public decimal D { get; set; }
        public List<int> Nums { get; set; } = [];
        public List<Item> Items { get; set; } = [];
    }

    public class Item
    {
        public int Id { get; set; }
        public int RowId { get; set; }
        public int N { get; set; }
        public long B { get; set; }
        public decimal D { get; set; }
    }

    // Sums and averages that a double can't hold.
    private static readonly List<Row> Small =
    [
        new() { Id = 1, G = 1, K = 1, NK = 1, L = 9007199254740993, S = 1, D = 1.1m, Nums = [1, 1, 2], Items = Items(1, 5, 1, 1, 2) },
        new() { Id = 2, G = 1, K = 1, NK = null, L = 9007199254740993, S = 1, D = 2.2m, Nums = [1, 1, 5], Items = Items(2, 5, 7, 1, 2) },
        new() { Id = 3, G = 1, K = 2, NK = 4, L = 3, S = 2, D = 3.3m, Nums = [7, 1, 2], Items = Items(3, 5, 1, 0, 0) }
    ];

    // Sums and products that a long can't hold.
    private static readonly List<Row> Large =
    [
        new() { Id = 1, G = 1, K = int.MaxValue, NK = int.MaxValue, L = long.MaxValue, S = short.MaxValue, D = 1, Nums = [int.MaxValue, 3], Items = Items(1, long.MaxValue, 1, 1) },
        new() { Id = 2, G = 1, K = int.MaxValue, NK = 1, L = long.MaxValue - 2, S = 3, D = 2, Nums = [int.MaxValue, int.MaxValue], Items = Items(2, long.MaxValue - 1, 5, 2) },
        new() { Id = 7, G = 1, K = 5, NK = 2, L = long.MaxValue - 5, S = 3, D = 3, Nums = [1, 2, 4], Items = Items(7, long.MaxValue - 7, 5, 2, 3) }
    ];

    private static List<Item> Items(int rowId, long big, params int[] numbers)
        => numbers.Select((n, i) => new Item { Id = rowId * 10 + i, RowId = rowId, N = n, B = big - i, D = n }).ToList();

    private static string List<T>(IEnumerable<T> values) => string.Join("|", values);

    private static readonly Dictionary<string, Func<IQueryable<Row>, object?>> Queries = new()
    {
        ["average_int"] = q => q.Average(x => (decimal)x.K),
        ["average_long"] = q => q.Average(x => (decimal)x.L),
        ["average_short"] = q => q.Average(x => (decimal)x.S),
        ["average_nullable"] = q => q.Average(x => (decimal?)x.NK),
        ["average_expression"] = q => q.Average(x => (decimal)x.K + 1),
        ["average_product"] = q => q.Average(x => (decimal)x.K * x.K),
        ["average_with_decimal"] = q => q.Average(x => x.K + x.D),
        ["average_decimal"] = q => q.Average(x => x.D),
        ["average_conditional"] = q => q.Average(x => x.K > 1 ? (decimal)x.K : 1),
        ["average_conditional_both"] = q => q.Average(x => x.K > 1 ? (decimal)x.K : x.S),
        ["average_coalesce"] = q => q.Average(x => (decimal?)x.NK ?? x.K),
        ["average_negated"] = q => q.Average(x => -(decimal)x.K),
        ["average_filtered"] = q => q.Where(x => x.Id > 0).Average(x => (decimal)x.K),
        ["average_after_select"] = q => q.Select(x => (decimal)x.K).Average(),
        ["average_after_distinct"] = q => q.Select(x => (decimal)x.L).Distinct().Average(),
        ["average_of_member"] = q => q.Select(x => new { V = (decimal)x.K, x.Id }).Average(x => x.V),
        ["average_int_double"] = q => q.Average(x => (double)x.K),
        ["average_plain"] = q => q.Average(x => x.K),
        ["average_of_none"] = q => q.Where(x => x.Id < 0).Average(x => (decimal?)x.K),
        ["sum_int"] = q => q.Sum(x => (decimal)x.K),
        ["sum_long"] = q => q.Sum(x => (decimal)x.L),
        ["sum_quotient"] = q => q.Sum(x => (decimal)x.K / x.Id),
        ["sum_after_select"] = q => q.Select(x => (decimal)x.L).Sum(),
        ["sum_of_none"] = q => q.Where(x => x.Id < 0).Sum(x => (decimal)x.L),
        ["max_long"] = q => q.Max(x => (decimal)x.L),
        ["group_average"] = q => q.GroupBy(x => x.G).Select(g => g.Average(x => (decimal)x.K)).ToList().Single(),
        ["group_average_long"] = q => q.GroupBy(x => x.G).Select(g => new { g.Key, V = g.Average(x => (decimal)x.L) }).ToList().Single(),
        ["group_average_filtered"] = q => q.GroupBy(x => x.G).Select(g => g.Where(x => x.Id > 1).Average(x => (decimal)x.L)).ToList().Single(),
        ["group_average_element"] = q => q.GroupBy(x => x.G, x => (decimal)x.K).Select(g => g.Average()).ToList().Single(),
        ["group_average_order"] = q => q.GroupBy(x => x.G).OrderBy(g => g.Average(x => (decimal)x.K)).Select(g => g.Average(x => (decimal)x.K)).ToList().Single(),
        ["group_average_filter"] = q => q.GroupBy(x => x.G).Where(g => g.Average(x => (decimal)x.K) > 1.3333333333333333m).Select(g => g.Key).ToList().Count,
        ["group_sum_long"] = q => q.GroupBy(x => x.G).Select(g => new { g.Key, V = g.Sum(x => (decimal)x.L) }).ToList().Single(),
        ["group_sum_filtered"] = q => q.GroupBy(x => x.G).Select(g => g.Where(x => x.Id > 1).Sum(x => (decimal)x.L)).ToList().Single(),
        ["group_sum_element"] = q => q.GroupBy(x => x.G, x => (decimal)x.L).Select(g => g.Sum()).ToList().Single(),
        ["group_quotient"] = q => q.GroupBy(x => x.G).Select(g => (decimal)g.Sum(x => x.S) / g.Count()).ToList().Single(),
        ["quotient"] = q => List(q.OrderBy(x => x.Id).Select(x => (decimal)x.K / x.Id).ToList()),
        ["quotient_long"] = q => List(q.OrderBy(x => x.Id).Select(x => (decimal)x.L / 2).ToList()),
        ["quotient_two_casts"] = q => List(q.OrderBy(x => x.Id).Select(x => (decimal)x.K / (decimal)x.Id).ToList()),
        ["quotient_of_member"] = q => List(q.OrderBy(x => x.Id).Select(x => new { x.Id, V = (decimal)x.K }).Select(x => x.V / x.Id).ToList()),
        ["quotient_filter"] = q => List(q.Where(x => (decimal)x.K / x.Id > 0.66666666666666666m).OrderBy(x => x.Id).Select(x => x.Id).ToList()),
        ["quotient_order"] = q => List(q.OrderByDescending(x => (decimal)x.K / x.Id).ThenBy(x => x.Id).Select(x => x.Id).ToList()),
        ["product_long"] = q => List(q.OrderBy(x => x.Id).Select(x => (decimal)x.L * x.S).ToList()),
        ["sum_of_two"] = q => List(q.OrderBy(x => x.Id).Select(x => (decimal)x.L + x.L).ToList()),
        ["difference"] = q => List(q.OrderBy(x => x.Id).Select(x => -(decimal)x.L - x.L).ToList()),
        ["product_filter"] = q => List(q.Where(x => (decimal)x.L * x.S > 9007199254740992m).OrderBy(x => x.Id).Select(x => x.Id).ToList()),
        ["quotient_decimal"] = q => List(q.OrderBy(x => x.Id).Select(x => x.D / 7).ToList()),
        ["remainder"] = q => List(q.OrderBy(x => x.Id).Select(x => (decimal)x.L % (x.K + 1L)).ToList()),
        ["remainder_filter"] = q => List(q.Where(x => (decimal)x.L % 2 == 1).OrderBy(x => x.Id).Select(x => x.Id).ToList()),
        ["bare_cast"] = q => List(q.OrderBy(x => x.Id).Select(x => (decimal)x.L).ToList()),
        ["array_average_filter"] = q => q.Count(x => x.Nums.Average(n => (decimal)n) > 1.3333333333333333m),
        ["array_average_select_filter"] = q => q.Count(x => x.Nums.Select(n => (decimal)n).Average() > 1.3333333333333333m),
        ["array_average_where_filter"] = q => q.Count(x => x.Nums.Select(n => (decimal)n).Where(n => n > 0).Average() > 1.3333333333333333m),
        ["array_sum_filter"] = q => q.Count(x => x.Nums.Sum(n => (decimal)n / 3) > 1.3333333333333333m),
        ["array_inline_filter"] = q => q.Count(x => new[] { (decimal)x.K, x.Id, x.G }.Average() > 1.3333333333333333m),
        ["group_distinct_average"] = q => q.GroupBy(x => x.G).Select(g => g.Select(x => x.K).Distinct().Average()).ToList().Single(),
        ["group_twice"] = q => q.GroupBy(x => x.Id).Select(g => g.Sum(x => (decimal)x.K)).Average(),
        ["group_max_average"] = q => q.GroupBy(x => x.Id).Select(g => g.Max(x => (decimal)x.K)).Average(),
        ["items_average"] = q => List(q.OrderBy(x => x.Id).Select(x => new { x.Id, V = x.Items.Average(i => (decimal)i.N) }).ToList()),
        ["items_average_long"] = q => List(q.OrderBy(x => x.Id).Select(x => new { x.Id, V = x.Items.Average(i => (decimal)i.B) }).ToList()),
        ["items_average_decimal"] = q => List(q.OrderBy(x => x.Id).Select(x => new { x.Id, V = x.Items.Average(i => i.D) }).ToList()),
        ["items_average_quotient"] = q => List(q.OrderBy(x => x.Id).Select(x => new { x.Id, V = x.Items.Average(i => (decimal)i.N / i.Id) }).ToList()),
        ["items_sum_long"] = q => List(q.OrderBy(x => x.Id).Select(x => new { x.Id, V = x.Items.Sum(i => (decimal)i.B) }).ToList()),
        ["items_max"] = q => List(q.OrderBy(x => x.Id).Select(x => new { x.Id, V = x.Items.Max(i => (decimal)i.B) }).ToList()),
        ["items_average_filter"] = q => List(q.Where(x => x.Items.Average(i => (decimal)i.N) > 1.3333333333333333m).OrderBy(x => x.Id).Select(x => x.Id).ToList())
    };

    public static TheoryData<string, bool> QueryNames
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var name in Queries.Keys)
            {
                data.Add(name, false);
                data.Add(name, true);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(QueryNames))]
    public void Is_calculated_as_in_memory(string name, bool large)
    {
        var expected = ToComparable(Queries[name]((large ? Large : Small).AsQueryable()));

        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = fixture.CreateContext(mode, large);
            Assert.Equal(expected, ToComparable(Queries[name](db.Set<Row>())));
        }
    }

    // The server calculates with 34 digits and .NET with 28, and the driver cuts off what doesn't fit, so the last digits can differ. 26 are compared.
    private static string ToComparable(object? result)
        => Regex.Replace(
            Convert.ToString(result, CultureInfo.InvariantCulture) ?? "null",
            @"(\d+)\.\d+",
            number => Math.Round(
                    decimal.Parse(number.Value, CultureInfo.InvariantCulture), Math.Max(0, 26 - number.Groups[1].Length))
                .ToString("0.############################", CultureInfo.InvariantCulture));

    private sealed class SmallContext(DbContextOptions options) : RowContext(options, "small");

    private sealed class LargeContext(DbContextOptions options) : RowContext(options, "large");

    private abstract class RowContext(DbContextOptions options, string suffix) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Row>(b =>
            {
                b.ToCollection("decimalRows_" + suffix);
                b.Property(r => r.Id).ValueGeneratedNever();
                b.HasMany(r => r.Items).WithOne().HasForeignKey(i => i.RowId);
            });
            modelBuilder.Entity<Item>().ToCollection("decimalItems_" + suffix).Property(i => i.Id).ValueGeneratedNever();
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            foreach (var large in new[] { false, true })
            {
                await using var db = CreateContext(MongoQueryProvider.NativeOnly, large);
                db.AddRange(large ? Large : Small);
                await db.SaveChangesAsync();
            }
        }

        internal DbContext CreateContext(MongoQueryProvider mode, bool large)
        {
            var options = new DbContextOptionsBuilder()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options;
            return large ? new LargeContext(options) : new SmallContext(options);
        }
    }
}
