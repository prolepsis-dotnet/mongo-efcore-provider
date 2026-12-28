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
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>GroupBy(key, (key, group) =&gt; result)</c>, with and without an element selector, compared with the same query over objects. It is the same query as
/// <c>GroupBy(key).Select(group =&gt; result)</c>.
/// </summary>
public class NativeGroupByResultSelectorTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Order>, object?>> Shapes = new()
    {
        ["key and count"] = o => o.GroupBy(x => x.Country, (k, g) => new { k, N = g.Count() }).ToList(),
        ["key only"] = o => o.GroupBy(x => x.Country, (k, g) => k).ToList(),
        ["aggregate only"] = o => o.GroupBy(x => x.Country, (k, g) => g.Max(x => x.Total)).ToList(),
        ["key used twice"] = o => o.GroupBy(x => x.Country, (k, g) => new { A = k, B = k + "!", S = g.Sum(x => x.Total) }).ToList(),
        ["composite key"] = o => o.GroupBy(x => new { x.Country, x.Open }, (k, g) => new { k.Country, k.Open, N = g.Count() }).ToList(),
        ["key of a reference"] = o => o.GroupBy(x => x.Customer.Name, (k, g) => new { k, S = g.Sum(x => x.Total) }).ToList(),
        ["condition in an aggregate"] = o => o.GroupBy(x => x.Country, (k, g) => new { k, N = g.Count(x => x.Open), M = g.Where(x => x.Total > 1).Max(x => (int?)x.Total) }).ToList(),
        ["elements as a list"] = o => o.GroupBy(x => x.Country, (k, g) => new { k, L = g.OrderBy(x => x.Id).Select(x => x.Total).ToList() }).ToList(),
        ["first element"] = o => o.GroupBy(x => x.Country, (k, g) => new { k, F = g.OrderByDescending(x => x.Id).Select(x => x.Total).First() }).ToList(),
        ["element selector"] = o => o.GroupBy(x => x.Country, x => x.Total, (k, g) => new { k, S = g.Sum(), M = g.Max() }).ToList(),
        ["object as an element"] = o => o.GroupBy(x => x.Country, x => new { x.Total, x.Open }, (k, g) => new { k, S = g.Sum(x => x.Total) }).ToList(),
        ["filter before"] = o => o.Where(x => x.Open).GroupBy(x => x.Country, (k, g) => new { k, N = g.Count() }).ToList(),
        ["filter and sort after"] = o => o.GroupBy(x => x.Country, (k, g) => new { k, N = g.Count() }).Where(x => x.N > 1).OrderBy(x => x.k).ToList(),
        ["paging after"] = o => o.GroupBy(x => x.Country, (k, g) => new { k, N = g.Count() }).OrderBy(x => x.k).Skip(1).Take(1).ToList(),
        ["Max of the key"] = o => o.GroupBy(x => x.Total, (k, g) => k).Max(),
        ["Max of an aggregate"] = o => o.GroupBy(x => x.Country, (k, g) => g.Max(x => x.Total)).Max(),
        ["Count after"] = o => o.GroupBy(x => x.Country, (k, g) => new { k, N = g.Count() }).Count(),
        ["second GroupBy"] = o => o.GroupBy(x => x.Country, (k, g) => new { k, N = g.Count() }).GroupBy(x => x.N, (n, g) => new { n, C = g.Count() }).ToList(),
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
    public void The_rows_are_those_of_the_query_over_objects(string shape, MongoQueryProvider provider)
    {
        var name = Guid.NewGuid().ToString("N");
        Customer a = new() { Id = 1, Name = "a" }, b = new() { Id = 2, Name = "b" };
        List<Order> orders =
        [
            new() { Id = 1, Country = "no", Total = 1, Open = true, Customer = a, CustomerId = 1 },
            new() { Id = 2, Country = "no", Total = 5, Open = false, Customer = b, CustomerId = 2 },
            new() { Id = 3, Country = "se", Total = 3, Open = true, Customer = b, CustomerId = 2 },
            new() { Id = 4, Country = "dk", Total = 4, Open = true, Customer = a, CustomerId = 1 },
            new() { Id = 5, Country = "no", Total = 2, Open = true, Customer = a, CustomerId = 1 }
        ];
        using (var seed = new Db(database, name, provider))
        {
            seed.AddRange(orders);
            seed.SaveChanges();
        }

        using var db = new Db(database, name, provider);

        Assert.Equal(Text(Shapes[shape](orders.AsQueryable())), Text(Shapes[shape](db.Orders)));
    }

    // The order of the groups isn't defined.
    private static string Text(object? result)
        => result is IEnumerable rows and not string
            ? string.Join("\n", rows.Cast<object?>().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal))
            : JsonSerializer.Serialize(result);

    public class Order
    {
        public int Id { get; set; }
        public string Country { get; set; } = "";
        public int Total { get; set; }
        public bool Open { get; set; }
        public int CustomerId { get; set; }
        public Customer Customer { get; set; } = null!;
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class Db(TemporaryDatabaseFixture fixture, string name, MongoQueryProvider provider) : DbContext
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(provider))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>().ToCollection(name + "o").Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<Customer>().ToCollection(name + "c").Property(x => x.Id).ValueGeneratedNever();
        }
    }
}
