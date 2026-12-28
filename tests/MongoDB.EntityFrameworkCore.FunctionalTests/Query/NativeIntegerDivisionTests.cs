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
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Division of whole numbers (#278). The server's <c>$divide</c> answers a <see cref="double"/>, which is exact only up to 2^53, so the quotient has
/// to be calculated as a decimal, and has to be a whole number for what is calculated from it. Every result is compared with LINQ to Objects over
/// the same rows.
/// </summary>
public class NativeIntegerDivisionTests(NativeIntegerDivisionTests.Fixture fixture) : IClassFixture<NativeIntegerDivisionTests.Fixture>
{
    public class Row
    {
        public int Id { get; set; }
        public int G { get; set; }
        public int I { get; set; }
        public uint U { get; set; }
        public long L { get; set; }
        public long M { get; set; }
        public ulong UL { get; set; }
        public long? NL { get; set; }
        public int? NI { get; set; }
        public double F { get; set; }
        public decimal D { get; set; }
        public List<long> Nums { get; set; } = [];
        public List<Part> Parts { get; set; } = [];
        public List<Item> Items { get; set; } = [];
    }

    public class Part
    {
        public long L { get; set; }
        public int I { get; set; }
    }

    public class Item
    {
        public int Id { get; set; }
        public int RowId { get; set; }
        public long L { get; set; }
        public int I { get; set; }
    }

    private static readonly List<Row> Rows =
    [
        NewRow(1, long.MaxValue, 7, int.MaxValue, long.MaxValue),
        NewRow(2, long.MaxValue - 2, long.MaxValue - 3, 7, null),
        NewRow(3, long.MinValue + 1, 2, -7, long.MinValue + 1),
        NewRow(4, 9007199254740993, -1, int.MinValue, 9007199254740993),
        NewRow(5, -9007199254740995, 3, 1, -5),
        NewRow(6, 999999999999999999, 1000000000000000000, 2, 0),
        NewRow(7, -7, 2, -1, 7)
    ];

    private static Row NewRow(int id, long l, long m, int i, long? nl)
        => new()
        {
            Id = id,
            G = id % 2,
            I = i,
            U = (uint)Math.Min(int.MaxValue, Math.Abs((long)i)),
            L = l,
            M = m,
            UL = (ulong)Math.Abs(l),
            NL = nl,
            NI = nl == null ? null : i,
            F = 0.5,
            D = 0.1m,
            Nums = [l, 9007199254740993, 5],
            Parts = [new() { L = l, I = i }, new() { L = 9007199254740993, I = 3 }],
            Items = [new() { Id = id * 10, RowId = id, L = l / 4, I = i }, new() { Id = id * 10 + 1, RowId = id, L = 9007199254740993, I = 3 }]
        };

    private static readonly long Two = 2;

    private static object?[] Each<T>(IQueryable<Row> rows, Expression<Func<Row, T>> selector)
        => rows.OrderBy(r => r.Id).Select(selector).ToList().Cast<object?>().ToArray();

    private static object?[] Ids(IQueryable<Row> rows)
        => rows.OrderBy(r => r.Id).Select(r => r.Id).ToList().Cast<object?>().ToArray();

    private static readonly Dictionary<string, Func<IQueryable<Row>, object?[]>> Queries = new()
    {
        ["long_by_constant"] = q => Each(q, x => x.L / 2),
        ["long_by_one"] = q => Each(q, x => x.L / 1),
        ["long_by_captured"] = q => { var two = 2L; return Each(q, x => x.L / two); },
        ["long_by_static"] = q => Each(q, x => x.L / Two),
        ["long_by_long"] = q => Each(q, x => x.L / x.M),
        ["long_by_int"] = q => Each(q, x => x.L / x.Id),
        ["int_by_long"] = q => Each(q, x => x.I / x.M),
        ["constant_by_long"] = q => Each(q, x => long.MaxValue / x.Id),
        ["ulong"] = q => Each(q, x => x.UL / 2),
        ["uint"] = q => Each(q, x => x.U / 2),
        ["int"] = q => Each(q, x => x.I / 2),
        ["int_by_int"] = q => Each(q, x => x.I / x.Id),
        ["uint_by_int"] = q => Each(q, x => x.U / x.Id),
        ["nullable_long"] = q => Each(q, x => x.NL / 2),
        ["nullable_by_nullable"] = q => Each(q, x => x.L / x.NI),
        ["nullable_coalesced"] = q => Each(q, x => (x.NL ?? long.MaxValue) / 2),
        ["quotient_coalesced"] = q => Each(q, x => x.NL / 2 ?? -1),
        ["member"] = q => Each(q, x => new { x.Id, V = x.L / 2 }),
        ["negated"] = q => Each(q, x => -(x.L / 2)),
        ["of_negated"] = q => Each(q, x => -x.L / 2),
        ["twice"] = q => Each(q, x => x.L / 2 / 3),
        ["then_add"] = q => Each(q, x => x.L / 2 + 1),
        ["then_multiply"] = q => Each(q, x => x.L / 10 * 10),
        ["then_modulo"] = q => Each(q, x => x.L / 2 % 10),
        ["then_add_double"] = q => Each(q, x => x.L / 2 + x.F),
        ["then_add_decimal"] = q => Each(q, x => x.L / 2 + x.D),
        ["then_multiply_double"] = q => Each(q, x => x.L / 2 * x.F),
        ["then_divide_double"] = q => Each(q, x => x.L / 2 / x.F),
        ["then_cast_decimal"] = q => Each(q, x => (decimal)(x.L / 2)),
        ["then_cast_double"] = q => Each(q, x => (double)(x.L / 2)),
        ["then_cast_float"] = q => Each(q, x => (float)(x.L / 2)),
        ["then_cast_double_nullable"] = q => Each(q, x => (double?)(x.NL / 2)),
        ["then_cast_double_member"] = q => Each(q, x => new { x.Id, V = (double)(x.L / 2) }),
        ["then_cast_double_add_int"] = q => Each(q, x => (double)(x.L / 2) + x.I),
        ["then_cast_double_negated"] = q => Each(q, x => -(double)(x.L / 2)),
        ["then_cast_double_conditional"] = q => Each(q, x => x.Id > 2 ? (double)(x.L / 2) : 1.5),
        ["then_cast_double_max"] = q => [q.Max(x => (double)(x.L / 2))],
        ["then_cast_double_sum"] = q => [q.Where(x => x.Id == 1).Sum(x => (double)(x.L / 2))],
        ["then_cast_double_group"] = q => q.GroupBy(x => x.G).Select(g => new { g.Key, V = g.Max(x => (double)(x.L / 2)) }).ToList().OrderBy(x => x.Key).Cast<object?>().ToArray(),
        ["then_cast_double_group_key"] = q => q.GroupBy(x => (double)(x.L / 2)).Select(g => g.Key).ToList().Order().Cast<object?>().ToArray(),
        ["then_cast_double_distinct"] = q => q.Select(x => (double)(x.L / 2)).Distinct().ToList().Order().Cast<object?>().ToArray(),
        ["then_cast_double_filter"] = q => Ids(q.Where(x => (double)(x.L / 2) == 4611686018427387904d)),
        ["then_cast_double_parts"] = q => q.SelectMany(x => x.Parts, (x, p) => new { x.Id, V = (double)(x.L / p.I) }).ToList().OrderBy(x => x.Id).ThenBy(x => x.V).Cast<object?>().ToArray(),
        ["then_cast_double_math"] = q => Each(q, x => Math.Round((double)(x.L / 2))),
        ["then_cast_double_add_distinct"] = q => q.Select(x => (double)(x.L / 2 + 1)).Distinct().ToList().Order().Cast<object?>().ToArray(),
        ["then_cast_double_coalesced"] = q => Each(q, x => (double)(x.NL / 2 ?? 0)),
        ["then_cast_double_coalesced_negated"] = q => Each(q, x => -(double)(x.NL / 2 ?? 0)),
        ["then_cast_double_coalesced_distinct"] = q => q.Select(x => (double)(x.NL / 2 ?? 4611686018427387900)).Distinct().ToList().Order().Cast<object?>().ToArray(),
        ["then_cast_double_coalesced_group_key"] = q => q.GroupBy(x => (double)(x.NL / 2 ?? 4611686018427387900)).Select(g => g.Key).ToList().Order().Cast<object?>().ToArray(),
        ["then_cast_double_conditional_distinct"] = q => q.Select(x => (double)(x.Id < 9 ? x.L / 2 : 0)).Distinct().ToList().Order().Cast<object?>().ToArray(),
        ["then_cast_double_abs"] = q => Each(q, x => Math.Abs((double)(x.NL / 2 ?? 0))),
        ["then_abs_cast_double_distinct"] = q => q.Select(x => (double)Math.Abs(x.L / 2)).Distinct().ToList().Order().Cast<object?>().ToArray(),
        ["int_cast_double_multiply_long"] = q => Each(q, x => (double)(x.Id / 2 + 1) * x.L),
        ["int_cast_double_nullable"] = q => Each(q, x => (double?)(x.NI / 2)),
        ["int_implicit_double"] = q => Each(q, x => x.I / 2 * x.F),
        ["cast_double_bare"] = q => Each(q, x => (double)x.L),
        ["cast_double_negated"] = q => Each(q, x => -(double)x.L),
        ["cast_double_abs"] = q => Each(q, x => Math.Abs((double)x.L)),
        ["cast_double_coalesced_negated"] = q => Each(q, x => -(double)(x.NL ?? 0)),
        ["cast_double_bare_member"] = q => Each(q, x => new { V = (double)x.L }),
        ["cast_float_bare"] = q => Each(q, x => (float)x.L),
        ["cast_double_max"] = q => [q.Max(x => (double)x.L)],
        ["cast_double_group"] = q => q.GroupBy(x => x.G).Select(g => new { g.Key, V = g.Max(x => (double)x.L) }).ToList().OrderBy(x => x.Key).Cast<object?>().ToArray(),
        ["then_cast_int"] = q => Each(q, x => (int)(x.L / 10000000000)),
        ["then_bitand"] = q => Each(q, x => x.L / 2 & 1023),
        ["then_bitand_int"] = q => Each(q, x => x.I / 2 & 1),
        ["then_abs"] = q => Each(q, x => Math.Abs(x.L / 2)),
        ["then_string"] = q => Each(q, x => (x.L / 2).ToString()),
        ["int_then_string"] = q => Each(q, x => (x.I / 2).ToString()),
        ["int_then_add_long"] = q => Each(q, x => x.I / 7 + x.L / 3),
        ["int_then_add_big"] = q => Each(q, x => x.Id / 2 + 9007199254740993),
        ["int_then_add_long_field"] = q => Each(q, x => x.Id / 7 + (x.L - 1 > 0 ? x.L - 7 : x.L + 7)),
        ["int_then_multiply_long"] = q => Each(q, x => (long)(x.Id / 7 + 1) * x.L),
        ["int_then_subtract_long"] = q => Each(q, x => x.L / 1 - x.Id / 8),
        ["int_modulo_long"] = q => Each(q, x => x.L % (x.I / 100 + 13)),
        ["int_quotient_in_long_division"] = q => Each(q, x => x.L / (x.Id / 8 + 3)),
        ["conditional"] = q => Each(q, x => x.L > 0 ? x.L / 2 : x.M),
        ["conditional_int"] = q => Each(q, x => (x.Id > 3 ? x.Id / 2 : 1) + (x.L / 5)),
        ["add_then_divide"] = q => Each(q, x => (x.L / 2 + x.Id) / 2),
        ["filter_equal"] = q => Ids(q.Where(x => x.L / 2 == 4611686018427387903)),
        ["filter_not_equal"] = q => Ids(q.Where(x => x.L / 2 != 4611686018427387903)),
        ["filter_greater"] = q => Ids(q.Where(x => x.L / 2 > 4611686018427387902)),
        ["filter_less"] = q => Ids(q.Where(x => x.L / 2 < 4611686018427387903)),
        ["filter_field"] = q => Ids(q.Where(x => x.L / 2 >= x.M)),
        ["filter_nullable"] = q => Ids(q.Where(x => x.NL / 2 != 4611686018427387903)),
        ["filter_null"] = q => Ids(q.Where(x => x.NL / 2 == null)),
        ["filter_nullable_less"] = q => Ids(q.Where(x => x.NL / 2 < 100)),
        ["filter_contains"] = q => { var v = new[] { 4611686018427387903, -3 }; return Ids(q.Where(x => v.Contains(x.L / 2))); },
        ["filter_int"] = q => Ids(q.Where(x => x.I / 2 == 3)),
        ["order"] = q => q.OrderBy(x => x.L / 2).Select(x => x.Id).ToList().Cast<object?>().ToArray(),
        ["order_descending"] = q => q.OrderByDescending(x => x.L / 2).ThenBy(x => x.Id).Select(x => x.Id).ToList().Cast<object?>().ToArray(),
        ["distinct"] = q => q.Select(x => x.L / 2).Distinct().ToList().Order().Cast<object?>().ToArray(),
        ["max"] = q => [q.Max(x => x.L / 2)],
        ["min"] = q => [q.Min(x => x.L / 2)],
        ["max_nullable"] = q => [q.Max(x => x.NL / 2)],
        ["sum"] = q => [q.Sum(x => x.L / 100)],
        ["sum_int"] = q => [q.Sum(x => x.I / 2)],
        ["sum_int_as_long"] = q => [q.Sum(x => (long)(x.Id / 2) + x.L / 100)],
        ["sum_nullable"] = q => [q.Sum(x => x.NL / 100)],
        ["average"] = q => [q.Where(x => x.Id == 1).Average(x => x.L / 2)],
        ["average_decimal"] = q => [q.Where(x => x.Id == 1).Average(x => (decimal)(x.L / 2))],
        ["select_then_filter"] = q => q.Select(x => new { x.Id, V = x.L / 2 }).Where(x => x.V == 4611686018427387903).Select(x => x.Id).ToList().Cast<object?>().ToArray(),
        ["group_key"] = q => q.GroupBy(x => x.L / 2).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(x => x.Key).Cast<object?>().ToArray(),
        ["group_key_int"] = q => q.GroupBy(x => x.Id / 2).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(x => x.Key).Cast<object?>().ToArray(),
        ["group_max"] = q => q.GroupBy(x => x.G).Select(g => new { g.Key, V = g.Max(x => x.L / 2) }).ToList().OrderBy(x => x.Key).Cast<object?>().ToArray(),
        ["group_sum"] = q => q.GroupBy(x => x.G).Select(g => new { g.Key, V = g.Sum(x => x.L / 100) }).ToList().OrderBy(x => x.Key).Cast<object?>().ToArray(),
        ["group_sum_divided"] = q => q.GroupBy(x => x.G).Select(g => new { g.Key, V = g.Max(x => x.L) / 2 }).ToList().OrderBy(x => x.Key).Cast<object?>().ToArray(),
        ["group_sum_by_count"] = q => q.GroupBy(x => x.G).Select(g => new { g.Key, V = g.Max(x => x.L) / g.Count() }).ToList().OrderBy(x => x.Key).Cast<object?>().ToArray(),
        ["group_having"] = q => q.GroupBy(x => x.G).Where(g => g.Max(x => x.L) / 2 == 4611686018427387903).Select(g => g.Key).ToList().Cast<object?>().ToArray(),
        ["items_sum"] = q => Each(q, x => new { x.Id, V = x.Items.Sum(i => i.L / 2) }),
        ["items_max"] = q => Each(q, x => new { x.Id, V = x.Items.Max(i => i.L / 2) }),
        ["items_filter"] = q => Ids(q.Where(x => x.Items.Any(i => i.L / 2 == 1152921504606846975))),
        ["items_filter_count"] = q => Ids(q.Where(x => x.Items.Count(i => i.L / 1 == 9007199254740993) == 1)),
        ["parts_filter"] = q => Ids(q.Where(x => x.Parts.Any(p => p.L / 2 == 4611686018427387903))),
        ["parts_flattened"] = q => q.SelectMany(x => x.Parts, (x, p) => new { x.Id, V = p.L / 2 }).ToList().OrderBy(x => x.Id).ThenBy(x => x.V).Cast<object?>().ToArray(),
        ["parts_flattened_across"] = q => q.SelectMany(x => x.Parts, (x, p) => new { x.Id, V = x.L / p.I }).ToList().OrderBy(x => x.Id).ThenBy(x => x.V).Cast<object?>().ToArray(),
        ["parts_flattened_across_mixed"] = q => q.SelectMany(x => x.Parts, (x, p) => new { x.Id, V = p.L - x.Id / 8 }).ToList().OrderBy(x => x.Id).ThenBy(x => x.V).Cast<object?>().ToArray(),
        ["parts_flattened_filter"] = q => q.SelectMany(x => x.Parts, (x, p) => new { x.Id, p.L, x.M }).Where(x => x.L / 2 == 4611686018427387903).Select(x => x.Id).ToList().Order().Cast<object?>().ToArray(),
        ["joined"] = q => q.Join(q, x => x.Id, y => y.Id, (x, y) => new { x.Id, V = x.L / y.M }).ToList().OrderBy(x => x.Id).Cast<object?>().ToArray(),
        ["nums_filter"] = q => Ids(q.Where(x => x.Nums.Any(n => n / 2 == 4611686018427387903))),
        ["nums_select_filter"] = q => Ids(q.Where(x => x.Nums.Select(n => n / 2).Contains(4611686018427387903))),
        ["nums_max_filter"] = q => Ids(q.Where(x => x.Nums.Max(n => n / 2) == 4611686018427387903)),
        ["boxed"] = q => Each(q, x => (object)(x.L / 2)),
        ["boxed_int"] = q => Each(q, x => (object)(x.I / 2)),
        ["int_enum"] = q => Each(q, x => (DayOfWeek)(x.Id / 2)),
        ["short"] = q => Each(q, x => (short)(x.Id / 2)),
        ["int_as_double"] = q => Each(q, x => (double)(x.I / 2) / 4),
        ["substring"] = q => Each(q, x => "abcdefgh".Substring(x.Id / 2)),
        ["cast_decimal_field"] = q => Each(q, x => (long)(x.D * 100) / 3),
        ["cast_double_field"] = q => Each(q, x => (long)(x.F * 100) / 3)
    };

    public static TheoryData<string> QueryNames => new(Queries.Keys);

    [Theory]
    [MemberData(nameof(QueryNames))]
    public void Is_calculated_as_in_memory(string name)
    {
        var expected = Queries[name](Rows.AsQueryable());

        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = fixture.CreateContext(mode);
            Assert.Equal(expected, Queries[name](db.Set<Row>().AsNoTracking()));
        }
    }

    [Fact]
    public void Division_by_zero_is_refused_by_the_server()
    {
        using var db = fixture.CreateContext(MongoQueryProvider.NativeOnly);

        Assert.ThrowsAny<MongoException>(() => db.Set<Row>().Select(x => x.L / (x.Id - 1)).ToList());
        Assert.ThrowsAny<MongoException>(() => db.Set<Row>().Select(x => x.I / (x.Id - 1)).ToList());
    }

    // C# wraps around, which the server can't do.
    [Fact]
    public void Dividend_that_overflows_a_long_is_refused_by_the_server()
    {
        using var db = fixture.CreateContext(MongoQueryProvider.NativeOnly);

        Assert.ThrowsAny<MongoException>(() => db.Set<Row>().Where(x => x.L * 10 / 4 > 0).ToList());
    }

    // JavaScript, and so the shell, stores a number as a double.
    [Fact]
    public void Long_stored_as_a_double_is_divided_exactly()
    {
        const long stored = 1234567890123457;
        var rows = fixture.NewCollection<NumberRow>();
        rows.Insert(new BsonDocument { { "_id", 1 }, { "L", (double)stored }, { "I", 7d }, { "F", 0d } });
        using var db = SingleEntityDbContext.Create(rows);

        var row = db.Entities.Select(
            x => new { ByOne = x.L / 1, ByTwo = x.L / 2, OfSum = (x.L + 2) / 1, Divisor = long.MaxValue / x.L, Self = stored / x.L, Int = x.I / 2 }).Single();

        Assert.Equal(
            new { ByOne = stored, ByTwo = stored / 2, OfSum = stored + 2, Divisor = long.MaxValue / stored, Self = 1L, Int = 3 },
            row);
    }

#if !EF8
    [Fact]
    public void ExecuteUpdate_stores_a_quotient_as_the_type_of_the_property()
    {
        var rows = fixture.NewCollection<NumberRow>();
        rows.Insert(new BsonDocument { { "_id", 1 }, { "L", long.MaxValue }, { "I", 7 }, { "F", 0d } });
        using var db = SingleEntityDbContext.Create(rows);
        var row = db.Entities.AsNoTracking();

        row.ExecuteUpdate(s => s.SetProperty(x => x.F, x => x.I / 2));
        Assert.Equal(new BsonDouble(3), rows.Single()["F"]);

        row.ExecuteUpdate(s => s.SetProperty(x => x.F, x => (long?)x.L / 2 ?? 0));
        Assert.Equal(BsonType.Double, rows.Single()["F"].BsonType);
        Assert.Equal(long.MaxValue / 2, row.Single().F);

        row.ExecuteUpdate(s => s.SetProperty(x => x.I, x => x.I / 2));
        Assert.Equal(BsonType.Int32, rows.Single()["I"].BsonType);
        Assert.Equal(3, row.Single().I);

        row.ExecuteUpdate(s => s.SetProperty(x => x.L, x => x.L / 2));
        Assert.Equal(new BsonInt64(long.MaxValue / 2), rows.Single()["L"]);
    }
#endif

    public class NumberRow
    {
        public int Id { get; set; }
        public long L { get; set; }
        public int I { get; set; }
        public double F { get; set; }
    }

    private sealed class RowContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Row>(b =>
            {
                b.ToCollection("divisionRows");
                b.Property(r => r.Id).ValueGeneratedNever();
                b.OwnsMany(r => r.Parts);
                b.HasMany(r => r.Items).WithOne().HasForeignKey(i => i.RowId);
            });
            modelBuilder.Entity<Item>().ToCollection("divisionItems").Property(i => i.Id).ValueGeneratedNever();
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = CreateContext(MongoQueryProvider.NativeOnly);
            db.AddRange(Rows);
            await db.SaveChangesAsync();
        }

        internal DbContext CreateContext(MongoQueryProvider mode)
            => new RowContext(new DbContextOptionsBuilder()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
    }
}
