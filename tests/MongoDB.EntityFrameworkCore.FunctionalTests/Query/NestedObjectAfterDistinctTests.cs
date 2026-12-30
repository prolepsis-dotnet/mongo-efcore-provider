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
/// Operators after a <c>Distinct</c> over rows with a nested object that has the name of an owned object of the entity: they must not read the entity's (#522, #530).
/// </summary>
public class NestedObjectAfterDistinctTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Queries = new()
    {
        ["Made_select"] = q => q.Select(d => new { Address = new { City = d.Name } }).Distinct().Select(r => new { r.Address.City }),
        ["Grouped_made_select"] = q => q.GroupBy(d => d.Name).Select(g => new { Address = new { City = g.Key } }).Distinct().Select(r => new { r.Address.City }),
        ["Grouped_nodist_where"] = q => q.GroupBy(d => d.Name).Select(g => new { Address = new { City = g.Key } }).Where(r => r.Address.City == "a"),
        ["Owned_where"] = q => q.Select(d => new { d.Address }).Distinct().Where(r => r.Address.City == "a"),
        ["Owned_order"] = q => q.Select(d => new { d.Address }).Distinct().OrderByDescending(r => r.Address.Zip).Take(1),
        ["Swapped_where"] = q => q.Select(d => new { Address = d.Other }).Distinct().Where(r => r.Address.City == "a"),
        ["Swapped_order"] = q => q.Select(d => new { Address = d.Other }).Distinct().OrderByDescending(r => r.Address.Zip).Take(1),
        ["Swapped_select"] = q => q.Select(d => new { Address = d.Other }).Distinct().Select(r => new { r.Address.City }),
        ["Swapped_max"] = q => new object?[] { q.Select(d => new { Address = d.Other }).Distinct().Max(r => r.Address.Zip) },
        ["Cond_number_distinct"] = q => q.GroupBy(d => d.Id).Select(g => new { K = g.Count() > 1 ? g.Key : 0 }).Distinct()
    };

    // Not translated yet (#530), or a Distinct over an object that the shaper makes (#474).
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Refusals = new()
    {
        ["Made_where"] = q => q.Select(d => new { Address = new { City = d.Name } }).Distinct().Where(r => r.Address.City == "a"),
        ["Made_order"] = q => q.Select(d => new { Address = new { City = d.Name } }).Distinct().OrderByDescending(r => r.Address.City).Take(1),
        ["Made_group"] = q => q.Select(d => new { Address = new { City = d.Name } }).Distinct().GroupBy(r => r.Address.City).Select(g => new { g.Key, N = g.Count() }),
        ["Made_max"] = q => new object?[] { q.Select(d => new { Address = new { Zip = d.Number } }).Distinct().Max(r => r.Address.Zip) },
        ["Grouped_made_where"] = q => q.GroupBy(d => d.Name).Select(g => new { Address = new { City = g.Key } }).Distinct().Where(r => r.Address.City == "a"),
        ["Grouped_made_order"] = q => q.GroupBy(d => d.Name).Select(g => new { Address = new { City = g.Key } }).Distinct().OrderByDescending(r => r.Address.City).Take(1),
        ["Grouped_made_max"] = q => new object?[] { q.GroupBy(d => d.Name).Select(g => new { Address = new { Zip = g.Max(d => d.Number) } }).Distinct().Max(r => r.Address.Zip) },
        ["Cond_key_distinct"] = q => q.GroupBy(d => new { d.Id, d.Name }).Select(g => new { K = g.Count() > 1 ? g.Key : null }).Distinct(),
        ["Cond_obj_distinct"] = q => q.GroupBy(d => d.Id).Select(g => new { K = g.Count() > 1 ? new { Id = g.Key } : null }).Distinct()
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

    private static string Text(IEnumerable<object?> rows)
        => string.Join("\n", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));

    private static List<Row> Rows =>
    [
        new() { Id = 1, Name = "a", Number = 1, Address = new() { City = "x", Zip = 5 }, Other = new() { City = "b", Zip = 6 } },
        new() { Id = 2, Name = "a", Number = 1, Address = new() { City = "x", Zip = 5 }, Other = new() { City = "a", Zip = 8 } },
        new() { Id = 3, Name = "b", Number = 7, Address = new() { City = "a", Zip = 9 }, Other = new() { City = "x", Zip = 5 } }
    ];

    public class Row
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Number { get; set; }
        public Address Address { get; set; } = null!;
        public Address Other { get; set; } = null!;
    }

    public class Address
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
