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
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A <c>GroupBy</c> whose key or aggregates read a collection navigation to another collection: <c>GroupBy(c =&gt; c.Orders.Count())</c>,
/// <c>g.Sum(c =&gt; c.Orders.Sum(o =&gt; o.Total))</c>. Compared with LINQ to objects over the same data, where Dee has no orders.
/// </summary>
public class GroupByRelatedCollectionTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Fact]
    public void A_count_or_a_sum_as_the_key()
        => Run(check =>
        {
            var least = 1;
            check("Count property", (c, _) => c.GroupBy(x => x.Orders.Count).Select(g => new { g.Key, N = g.Count() }));
            check("Count()", (c, _) => c.GroupBy(x => x.Orders.Count()).Select(g => new { g.Key, N = g.Count() }));
            check("Count of some", (c, _) => c.GroupBy(x => x.Orders.Count(o => o.Quantity > least)).Select(g => new { g.Key, N = g.Count() }));
            check("Sum", (c, _) => c.GroupBy(x => x.Orders.Sum(o => o.Total)).Select(g => new { g.Key, N = g.Count() }));
            check("Sum of some", (c, _) => c.GroupBy(x => x.Orders.Where(o => o.Paid).Sum(o => o.Total)).Select(g => new { g.Key, N = g.Count() }));
            check("computed", (c, _) => c.GroupBy(x => x.Orders.Sum(o => o.Quantity) + x.Id).Select(g => new { g.Key, N = g.Count() }));
            check("reads the customer", (c, _) => c.GroupBy(x => x.Orders.Sum(o => o.Total > x.Rank ? 1 : 0)).Select(g => new { g.Key, N = g.Count() }));
            check("a part of the key", (c, _) => c.GroupBy(x => new { x.Name, M = x.Orders.Count() }).Select(g => new { g.Key.Name, g.Key.M, N = g.Count() }));
            check("compared", (c, _) => c.GroupBy(x => x.Orders.Sum(o => o.Paid ? o.Total : 0) > 5).Select(g => new { g.Key, N = g.Count() }));
            check("no navigation", (c, orders) => c.GroupBy(x => orders.Where(o => o.AgentId == x.Id).Count()).Select(g => new { g.Key, N = g.Count() }));
            check("only the key", (c, _) => c.GroupBy(x => x.Orders.Count()).Select(g => new { K = g.Key + 1 }));
        });

    [Fact]
    public void Any_and_All_as_the_key()
        => Run(check =>
        {
            check("Any", (c, _) => c.GroupBy(x => x.Orders.Any()).Select(g => new { g.Key, N = g.Count() }));
            check("Any of some", (c, _) => c.GroupBy(x => x.Orders.Any(o => o.Paid)).Select(g => new { g.Key, N = g.Count() }));
            check("All", (c, _) => c.GroupBy(x => x.Orders.All(o => o.Paid)).Select(g => new { g.Key, N = g.Count() }));
            check("not", (c, _) => c.GroupBy(x => !x.Orders.Any(o => o.Paid)).Select(g => new { g.Key, N = g.Count() }));
            check("and", (c, _) => c.GroupBy(x => x.Orders.Any(o => o.Paid) && x.Id > 1).Select(g => new { g.Key, N = g.Count() }));
            check("conditional", (c, _) => c.GroupBy(x => x.Orders.Count() > 1 ? x.Name : "few").Select(g => new { g.Key, N = g.Count() }));
        });

    [Fact]
    public void The_largest_value_as_the_key()
        => Run(check =>
        {
            var since = new DateTime(2024, 3, 2, 0, 0, 0, DateTimeKind.Utc);
            check("number", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Orders.Max(o => o.Total)).Select(g => new { g.Key, N = g.Count() }));
            check("null", (c, _) => c.GroupBy(x => x.Orders.Max(o => (decimal?)o.Total)).Select(g => new { g.Key, N = g.Count() }));
            check("text", (c, _) => c.GroupBy(x => x.Orders.Max(o => o.Note)).Select(g => new { g.Key, N = g.Count() }));
            check("enum", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Orders.Max(o => o.Status)).Where(g => g.Key == Status.Paid).Select(g => new { g.Key, N = g.Count() }));
            check("date", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Orders.Max(o => o.PlacedAt)).Where(g => g.Key > since).Select(g => new { g.Key, N = g.Count() }));
            check("local date", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Orders.Max(o => o.LocalAt)).Select(g => new { g.Key, N = g.Count() }));
            check("part of a date", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Orders.Max(o => o.PlacedAt).Month).Select(g => new { g.Key, N = g.Count() }));
            check("part of the key", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Orders.Max(o => o.PlacedAt)).Select(g => new { g.Key.Month, N = g.Count() }));
            check("average", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Orders.Average(o => o.Quantity)).Select(g => new { g.Key, N = g.Count() }));
            check("the last", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Orders.OrderByDescending(o => o.Id).Select(o => o.Quantity).FirstOrDefault()).Select(g => new { g.Key, N = g.Count() }));
        });

    [Fact]
    public void Aggregates_of_aggregates()
        => Run(check =>
        {
            check("Sum", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Sum(x => x.Orders.Sum(o => o.Total)), W = g.Sum(x => x.Orders.Count) }));
            check("Max", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Max(x => x.Orders.Count()), W = g.Average(x => x.Orders.Count()) }));
            check("one value", (c, _) => c.GroupBy(x => x.Name).Select(g => new { V = g.Sum(x => x.Orders.Sum(o => o.Total)) / g.Count() }));
            check("several filters", (c, _) => c.GroupBy(x => x.Name).Select(g => new
            {
                g.Key, A = g.Sum(x => x.Orders.Where(o => o.Paid).Count()), B = g.Sum(x => x.Orders.Where(o => !o.Paid).Count()), C = g.Sum(x => x.Orders.Count())
            }));
            check("Max of Max", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Max(x => x.Orders.Max(o => o.Total)), W = g.Average(x => x.Orders.Max(o => o.Total)) }));
            check("Max of Max, null", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Max(x => x.Orders.Max(o => (decimal?)o.Total)), W = g.Min(x => x.Orders.Min(o => o.Note)) }));
            check("dates and enums", (c, _) => c.Where(x => x.Orders.Any()).GroupBy(x => x.Name).Select(g => new
            {
                g.Key, A = g.Max(x => x.Orders.Max(o => o.PlacedAt)), B = g.Max(x => x.Orders.Max(o => o.LocalAt)), C = g.Min(x => x.Orders.Min(o => o.Status))
            }));
            check("reads the customer", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Sum(x => x.Orders.Sum(o => o.Total > x.Rank ? 1 : 0)) }));
            check("reads the key", (c, _) => c.GroupBy(x => x.Orders.Count()).Select(g => new { g.Key, V = g.Max(x => x.Orders.Count() + g.Key) }));
            check("list", (c, _) => c.OrderBy(x => x.Id).GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Select(x => x.Orders.Count()).ToList() }));
            check("Distinct", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Select(x => x.Orders.Count()).Distinct().Count() }));
            check("element selector", (c, _) => c.GroupBy(x => x.Name, x => x.Orders.Count()).Select(g => new { g.Key, V = g.Sum() }));
            check("result selector", (c, _) => c.GroupBy(x => x.Orders.Any(), (k, g) => new { k, V = g.Sum(x => x.Orders.Count()) }));
        });

    [Fact]
    public void Conditions_on_the_elements()
        => Run(check =>
        {
            var least = 1;
            check("Any", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Count(x => x.Orders.Any()), W = g.Sum(x => x.Orders.Any() ? 1 : 0) }));
            check("Any of some", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Count(x => x.Orders.Any(o => o.Paid)), W = g.Count(x => !x.Orders.Any(o => o.Paid)) }));
            check("All", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Count(x => x.Orders.All(o => o.Paid)), W = g.Any(x => x.Orders.All(o => o.Paid)) }));
            check("and, or", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Count(x => x.Orders.Any(o => o.Paid) && x.Id > 1), W = g.Count(x => x.Orders.Any() || x.Id == 4) }));
            check("in a value", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Sum(x => x.Orders.Any(o => o.Paid) && x.Id > 1 ? 1 : 0) }));
            check("Where", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Where(x => x.Orders.Any(o => o.Quantity > least)).Sum(x => x.Rank) }));
            check("reads the customer", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Count(x => x.Orders.Any(o => o.Total > x.Rank)) }));
            check("a null", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Count(x => x.Orders.Any(o => o.AgentId < 3)), W = g.Count(x => x.Orders.Any(o => o.AgentId == null)) }));
        });

    [Fact]
    public void FirstOrDefault_of_no_elements_is_zero()
        => Run(check =>
        {
            check("key", (c, _) => c.GroupBy(x => x.Orders.OrderByDescending(o => o.Id).Select(o => o.Quantity).FirstOrDefault()).Select(g => new { g.Key, N = g.Count() }));
            check("aggregates", (c, _) => c.GroupBy(x => x.Id > 1).Select(g => new
            {
                g.Key, V = g.Average(x => x.Orders.OrderBy(o => o.Id).Select(o => o.Quantity).FirstOrDefault()),
                W = g.Min(x => x.Orders.OrderBy(o => o.Id).Select(o => o.Quantity).FirstOrDefault())
            }));
            check("condition", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Count(x => x.Orders.OrderBy(o => o.Id).Select(o => o.Quantity).FirstOrDefault() == 0) }));
            check("nullable", (c, _) => c.GroupBy(x => x.Orders.OrderBy(o => o.Id).Select(o => (int?)o.Quantity).FirstOrDefault()).Select(g => new { g.Key, N = g.Count() }));
            check("filter", (c, _) => c.Where(x => x.Orders.OrderBy(o => o.Id).Select(o => o.Quantity).FirstOrDefault() == 0).Select(x => new { x.Id }));
            check("sort", (c, _) => c.OrderBy(x => x.Orders.OrderBy(o => o.Id).Select(o => o.Quantity).FirstOrDefault()).ThenBy(x => x.Id).Take(2).Select(x => new { x.Id }));
        });

    [Fact]
    public void FirstOrDefault_of_no_dates_is_the_default_date()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        var keys = db.Customers.GroupBy(c => c.Orders.OrderBy(o => o.Id).Select(o => o.PlacedAt).FirstOrDefault()).Select(g => new { g.Key, N = g.Count() }).ToList();
        Assert.Equal([default, new DateTime(2024, 1, 1), new DateTime(2024, 2, 1), new DateTime(2024, 3, 1)], keys.Select(k => k.Key).Order());
    }

    [Fact]
    public void Operators_around_the_grouping()
        => Run(check =>
        {
            check("on the groups", (c, _) => c.GroupBy(x => x.Name).Where(g => g.Sum(x => x.Orders.Count()) > 1).OrderBy(g => g.Sum(x => x.Orders.Sum(o => o.Total))).Take(1).Select(g => new { g.Key }));
            check("Count", (c, _) => new object[] { c.GroupBy(x => x.Orders.Count()).Count(), c.GroupBy(x => x.Orders.Any()).Any(g => g.Count() > 2) }.AsQueryable());
            check("after paging", (c, _) => c.OrderBy(x => x.Id).Take(3).GroupBy(x => x.Orders.Count()).Select(g => new { g.Key, N = g.Count() }));
            check("after paging by a count", (c, _) => c.OrderBy(x => x.Orders.Count()).ThenBy(x => x.Id).Take(2).GroupBy(x => x.Orders.Any()).Select(g => new { g.Key, N = g.Count() }));
            check("after a filter on the same collection", (c, _) => c.Where(x => x.Orders.Count() > 1).GroupBy(x => x.Orders.Count() > 2).Select(g => new { g.Key, N = g.Sum(x => x.Orders.Count()) }));
            check("filter after", (c, _) => c.GroupBy(x => x.Orders.Any()).Select(g => new { g.Key, S = g.Sum(x => x.Orders.Sum(o => o.Total)) }).Where(r => r.S > 1));
            check("grouped again", (c, _) => c.GroupBy(x => x.Name).Select(g => new { g.Key, S = g.Sum(x => x.Orders.Count()) }).GroupBy(r => r.S).Select(g => new { g.Key, N = g.Count() }));
            check("Union", (c, _) => c.GroupBy(x => x.Orders.Any()).Select(g => new { g.Key, N = g.Count() }).Union(c.GroupBy(x => x.Orders.Count() > 1).Select(g => new { g.Key, N = g.Count() })));
            check("after a Union", (c, _) => c.Where(x => x.Id < 3).Union(c.Where(x => x.Id > 1)).GroupBy(x => x.Orders.Any()).Select(g => new { g.Key, N = g.Count() }));
        });

    [Fact]
    public void Any_with_a_condition_inside_a_value_without_a_grouping()
        => Run(check =>
        {
            check("not", (c, _) => c.Select(x => new { x.Id, V = !x.Orders.Any(o => o.Paid) }));
            check("and", (c, _) => c.Select(x => new { x.Id, V = x.Orders.Any(o => o.Paid) && x.Id > 1 }));
            check("sort", (c, _) => c.OrderBy(x => !x.Orders.Any(o => o.Paid)).ThenBy(x => x.Id).Take(3).Select(x => new { x.Id }));
            check("sum", (c, _) => new object[] { c.Sum(x => x.Orders.Any(o => o.Paid) && x.Id > 1 ? 1 : 0) }.AsQueryable());
        });

    [Fact]
    public void A_largest_value_that_is_not_there_throws()
    {
        // Dee has no orders.
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        Assert.Throws<InvalidOperationException>(() => db.Customers.GroupBy(c => c.Orders.Max(o => o.Total)).Select(g => new { g.Key, N = g.Count() }).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Customers.GroupBy(c => c.Orders.Max(o => o.PlacedAt)).Select(g => new { g.Key.Month }).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Customers.GroupBy(c => c.Name).Select(g => new { g.Key, V = g.Max(c => c.Orders.Max(o => o.Total)) }).ToList());
    }

    private delegate void CheckQuery(string name, Func<IQueryable<Customer>, IQueryable<Order>, IQueryable<object>> query);

    private void Run(Action<CheckQuery> checks)
    {
        var failures = new List<string>();
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode);
            checks((name, query) =>
            {
                var (customers, orders) = Data();
                var expected = Text(query(customers.AsQueryable(), orders.AsQueryable()));
                string actual;
                try
                {
                    actual = Text(query(db.Customers, db.Orders));
                }
                catch (Exception e)
                {
                    actual = $"{e.GetType().Name}: {e.Message}";
                }

                if (actual != expected)
                {
                    failures.Add($"{mode} {name}\n  expected {expected}\n  actual   {actual}");
                }
            });
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));

        static string Text(IQueryable<object> rows)
            => string.Join(" ", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));
    }

    private Db CreateContext(MongoQueryProvider mode)
    {
        var options = new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(mode);

        var db = new Db(options.Options);
        lock (SeedLock)
        {
            if (!db.Customers.Any())
            {
                var (customers, orders) = Data();
                customers.ForEach(c => c.Orders = []);
                db.AddRange(customers);
                db.AddRange(orders);
                db.SaveChanges();
                db.ChangeTracker.Clear();
            }
        }

        return db;
    }

    private static readonly object SeedLock = new();

    private static (List<Customer> Customers, List<Order> Orders) Data()
    {
        List<Customer> customers =
        [
            new() { Id = 1, Name = "Ann", Rank = 2 }, new() { Id = 2, Name = "Bob", Rank = 3 }, new() { Id = 3, Name = "Ann", Rank = 7 },
            new() { Id = 4, Name = "Dee", Rank = 1 }
        ];
        List<Order> orders =
        [
            Create(1, 1, 2, 10, 1, 1, true, "b"), Create(2, 1, null, 5, 7, 6, false, null), Create(3, 2, 1, 30, 2, 3, true, "a"),
            Create(4, 3, 3, 7, 3, 2, true, null), Create(5, 3, null, 7, 1, 6, false, "c"), Create(6, 3, 1, 2, 1, 4, false, "a")
        ];
        foreach (var customer in customers)
        {
            customer.Orders = orders.Where(o => o.CustomerId == customer.Id).ToList();
        }

        return (customers, orders);

        static Order Create(int id, int customer, int? agent, decimal total, int quantity, int month, bool paid, string? note)
            => new()
            {
                Id = id, CustomerId = customer, AgentId = agent, Total = total, Quantity = quantity, Paid = paid, Note = note, Status = paid ? Status.Paid : Status.Open,
                PlacedAt = new DateTime(2024, month, 1, 0, 0, 0, DateTimeKind.Utc), LocalAt = new DateTime(2024, month, 1, 5, 0, 0, DateTimeKind.Local)
            };
    }

    public enum Status
    {
        Open,
        Paid
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public decimal Rank { get; set; }
        public List<Order> Orders { get; set; } = [];
    }

    public class Order
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
        public int? AgentId { get; set; }
        public decimal Total { get; set; }
        public int Quantity { get; set; }
        public bool Paid { get; set; }
        public string? Note { get; set; }
        public Status Status { get; set; }
        public DateTime PlacedAt { get; set; }
        public DateTime LocalAt { get; set; }
    }

    private sealed class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Customer> Customers { get; set; } = null!;
        public DbSet<Order> Orders { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection("groupedCustomers");
                b.Property(c => c.Id).ValueGeneratedNever();
                b.HasMany(c => c.Orders).WithOne().HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection("groupedOrders");
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.LocalAt).HasDateTimeKind(DateTimeKind.Local);
            });
        }
    }
}
