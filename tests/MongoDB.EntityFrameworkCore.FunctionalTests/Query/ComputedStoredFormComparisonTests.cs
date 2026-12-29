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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A property that is stored in another form (an enum as text, a value with a converter) compared with a value, inside a value that the server
/// computes: <c>g.Sum(o =&gt; o.Status == Status.Paid ? o.Total : 0)</c>. Compared with LINQ to objects over the same data.
/// </summary>
public class ComputedStoredFormComparisonTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Guid Key2 = new("00000000-0000-0000-0000-000000000002");
    private const string Ref1 = "0123456789abcdef01234561";

    [Fact]
    public void Aggregates_of_a_group()
        => Run(check =>
        {
            var paid = Status.Paid;
            Status? none = null;
            Status[] some = [Status.Paid, Status.Sent];
            check("enum", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Status == Status.Paid ? x.Total : 0) }));
            check("captured", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Status == paid ? x.Total : 0) }));
            check("reversed", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => paid != x.Status ? 1 : 0) }));
            check("max", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Max(x => x.Status != Status.Paid ? x.Total : -1) }));
            check("nullable", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Optional == Status.Paid ? 1 : 0), W = g.Sum(x => x.Optional != Status.Paid ? 1 : 0) }));
            check("null", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Optional == null ? 1 : 0), W = g.Sum(x => x.Optional != null ? 1 : 0) }));
            check("captured null", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Optional == none ? 1 : 0) }));
            check("HasValue", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Optional.HasValue ? 1 : 0) }));
            check("and or not", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => !(x.Status == Status.Paid) && (x.Total > 5 || x.Optional == Status.Sent) ? 1 : 0) }));
            check("Contains", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => some.Contains(x.Status) ? 1 : 0) }));
            check("count", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Count(x => x.Status == Status.Paid) }));
            check("filter", (o, _) => o.GroupBy(x => x.CustomerId).Where(g => g.Sum(x => x.Status == Status.Paid ? x.Total : 0) > 5).Select(g => new { g.Key }));
            check("in the key", (o, _) => o.GroupBy(x => x.Status == Status.Paid ? 1 : 2).Select(g => new { g.Key, N = g.Count() }));
            check("bool key", (o, _) => o.GroupBy(x => x.Status == Status.Paid).Select(g => new { g.Key, N = g.Count() }));
            check("part of a key", (o, _) => o.GroupBy(x => new { x.CustomerId, P = x.Status == Status.Paid }).Select(g => new { g.Key.CustomerId, g.Key.P, N = g.Count() }));
        });

    [Fact]
    public void Other_stored_forms()
        => Run(check =>
        {
            var code = "b";
            check("converter", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Code == code ? 1 : 0), W = g.Sum(x => x.Code != "a" ? 1 : 0) }));
            check("Guid as text", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Key == Key2 ? 1 : 0) }));
            check("ObjectId", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Ref == Ref1 ? 1 : 0) }));
            check("bool as text", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Flag == true ? 1 : 0), W = g.Sum(x => x.Flag == false ? 1 : 0) }));
            check("date as a number", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.When == new DateTime(2024, 2, 1, 0, 0, 0, DateTimeKind.Utc) ? 1 : 0) }));
            check("ordered enum", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Plain > Status.Open ? 1 : 0) }));
        });

    [Fact]
    public void Aggregates_over_a_related_collection()
        => Run(check =>
        {
            var paid = Status.Paid;
            check("sum", (_, c) => c.Select(y => new { y.Id, V = y.Orders.Sum(x => x.Status == Status.Paid ? x.Total : 0) }));
            check("captured", (_, c) => c.Select(y => new { y.Id, V = y.Orders.Sum(x => x.Status == paid ? 1 : 0) }));
            check("null", (_, c) => c.Select(y => new { y.Id, V = y.Orders.Sum(x => x.Optional == null ? 1 : 0) }));
            check("two properties stored alike", (_, c) => c.Select(y => new { y.Id, V = y.Orders.Sum(x => x.Status == y.Wanted ? 1 : 0) }));
            check("sort", (_, c) => c.OrderBy(y => y.Orders.Sum(x => x.Status == Status.Paid ? x.Total : 0)).ThenBy(y => y.Id).Take(1).Select(y => new { y.Id }));
            check("filter", (_, c) => c.Where(y => y.Orders.Sum(x => x.Status == Status.Paid ? x.Total : 0) > 5).Select(y => new { y.Id }));
            check("max", (_, c) => c.Select(y => new { y.Id, V = y.Orders.Max(x => (bool?)(x.Status == Status.Paid)) }));
        });

    [Fact]
    public void Values_of_the_row()
        => Run(check =>
        {
            check("sort", (o, _) => o.OrderBy(x => x.Status == Status.Paid ? 0 : 1).ThenBy(x => x.Id).Take(2).Select(x => new { x.Id }));
            check("sort by a bool", (o, _) => o.OrderByDescending(x => x.Status == Status.Paid).ThenBy(x => x.Id).Take(2).Select(x => new { x.Id }));
            check("sum", (o, _) => new object[] { o.Sum(x => x.Status == Status.Paid ? x.Total : 0) }.AsQueryable());
            check("filter on a conditional", (o, _) => o.Where(x => (x.Status == Status.Paid ? x.Total : 0) > 5).Select(x => new { x.Id }));
            check("distinct", (o, _) => o.Select(x => new { V = x.Status == Status.Paid ? 1 : 0 }).Distinct());
            check("filter after", (o, _) => o.Select(x => new { x.Id, V = x.Status == Status.Paid ? x.Total : 0 }).Where(r => r.V > 5));
            check("group after", (o, _) => o.Select(x => new { x.CustomerId, V = x.Status == Status.Paid ? x.Total : 0 }).GroupBy(r => r.CustomerId).Select(g => new { g.Key, S = g.Sum(r => r.V) }));
            check("coalesced", (o, _) => o.OrderBy(x => x.Optional == Status.Sent ? x.Total : x.Plain == Status.Paid ? 1 : 2).ThenBy(x => x.Id).Take(2).Select(x => new { x.Id }));
            check("union", (o, _) => o.Select(x => new { V = x.Status == Status.Paid ? 1 : 0 }).Union(o.Select(x => new { V = x.Optional == Status.Paid ? 3 : 4 })));
            check("join", (o, _) => o.GroupBy(x => x.Customer!.Wanted == Status.Paid ? 1 : 0).Select(g => new { g.Key, N = g.Count() }));
            check("joined sum", (o, c) => o.Join(c, x => x.CustomerId, y => y.Id, (x, y) => new { x, y }).GroupBy(r => r.y.Id).Select(g => new { g.Key, N = g.Sum(r => r.x.Status == r.y.Wanted ? 1 : 0), M = g.Sum(r => r.y.Wanted == Status.Paid ? 1 : 0) }));
            check("rows of a SelectMany", (_, c) => c.SelectMany(y => y.Orders, (y, x) => new { y.Id, x.Status, x.Total }).GroupBy(r => r.Id).Select(g => new { g.Key, V = g.Sum(r => r.Status == Status.Paid ? r.Total : 0) }));
        });

    [Fact]
    public void A_final_Select_compares_the_values_and_not_what_is_stored()
        => Run(check =>
        {
            // Stored as the texts "1.0" and "1".
            var one = 1m;
            var noObjectId = "abc";
            check("enum", (o, _) => o.Select(x => new { x.Id, V = x.Status == Status.Paid }));
            check("decimal", (o, _) => o.Select(x => new { x.Id, V = x.Price == one }));
            check("conditional", (o, _) => o.Select(x => new { x.Id, V = x.Price == 1m ? "one" : "other" }));
            check("in arithmetic", (o, _) => o.Select(x => new { x.Id, V = (x.Price == 1m ? 1 : 0) + x.Id }));
            check("nested", (o, _) => o.Select(x => new { x.Id, V = new { W = x.Price == 1m } }));
            check("text that is no ObjectId", (o, _) => o.Select(x => new { x.Id, V = x.Ref == noObjectId }));
            check("converter", (o, _) => o.Select(x => new { x.Id, V = x.Code == "b" }));
            check("null", (o, _) => o.Select(x => new { x.Id, V = x.Optional == null }));
            // "" is stored, and the converter reads it as null.
            check("null from a converter", (o, _) => o.Select(x => new { x.Id, V = x.Blank == null }));
            check("join", (o, c) => o.Join(c, x => x.CustomerId, y => y.Id, (x, y) => new { x.Id, V = x.Price == 1m, W = y.Credit == 1m ? 1 : 0 }));
            check("navigation", (o, _) => o.Select(x => new { x.Id, V = x.Customer!.Credit == 1m }));
            check("SelectMany", (_, c) => c.SelectMany(y => y.Orders, (y, x) => new { x.Id, V = x.Price == 1m, W = y.Credit == 1m }));
        });

    [Fact]
    public void A_final_Select_compares_the_values_that_an_array_operator_reads_of_the_row()
        => Run(check =>
        {
            check("list in the query", (o, _) => o.Select(x => new { x.Id, V = new[] { x.Price == 1m ? 5 : 0, x.Id }.Max() }));
            check("Contains", (o, _) => o.Select(x => new { x.Id, V = x.Nums.Contains(x.Price == 1m ? 1 : 0) }));
            check("Skip", (o, _) => o.Select(x => new { x.Id, V = x.Nums.Skip(x.Price == 1m ? 1 : 0).ToList() }));
            check("Skip count", (o, _) => o.Select(x => new { x.Id, V = x.Nums.Skip(x.Price == 1m ? 1 : 0).Count() }));
            check("ElementAt", (o, _) => o.Select(x => new { x.Id, V = x.Nums[x.Price == 1m ? 1 : 0] }));
            check("Skip enum", (o, _) => o.Select(x => new { x.Id, V = x.Nums.Skip(x.Status == Status.Paid ? 1 : 0).ToList() }));
            check("owned list", (o, _) => o.Select(x => new { x.Id, V = x.Lines.Select(l => l.Cost == 1m).ToList() }));
            check("owned list of objects", (o, _) => o.Select(x => new { x.Id, V = x.Lines.Select(l => new { l.Qty, W = l.Cost == 1m }).ToList() }));
            check("related list", (_, c) => c.Select(y => new { y.Id, V = y.Orders.OrderBy(x => x.Id).Select(x => x.Price == 1m).ToList() }));
            check("related list converter", (_, c) => c.Select(y => new { y.Id, V = y.Orders.OrderBy(x => x.Id).Select(x => x.Code == "b").ToList() }));
            check("related first", (_, c) => c.Select(y => new { y.Id, V = y.Orders.OrderBy(x => x.Id).Select(x => x.Price == 1m).FirstOrDefault() }));
        });

    [Fact]
    public void A_Select_over_a_SelectMany_or_a_join_compares_the_values()
        => Run(check =>
        {
            check("SelectMany converter", (_, c) => c.SelectMany(y => y.Orders, (y, x) => new { x.Id, V = x.Code == "b" }));
            check("SelectMany conditional", (_, c) => c.SelectMany(y => y.Orders, (y, x) => new { x.Id, V = x.Code == "b" ? y.Id : x.Id }));
            check("SelectMany null", (_, c) => c.SelectMany(y => y.Orders, (y, x) => new { x.Id, V = x.Blank == null }));
            check("SelectMany owned", (o, _) => o.SelectMany(x => x.Lines, (x, l) => new { x.Id, l.Qty, V = l.Cost == 1m, W = x.Price == 1m }));
            check("SelectMany bare", (_, c) => c.SelectMany(y => y.Orders, (y, x) => (object)(x.Price == 1m)));
            check("join converter", (o, c) => o.Join(c, x => x.CustomerId, y => y.Id, (x, y) => new { x.Id, V = x.Code == "b" ? y.Id : 0 }));
        });

    [Fact]
    public void An_aggregate_and_a_list_of_a_group_compare_what_is_stored_if_that_is_the_same()
        => Run(check =>
        {
            check("related sum converter", (_, c) => c.Select(y => new { y.Id, V = y.Orders.Sum(x => x.Code == "b" ? 1 : 0) }));
            check("related select sum converter", (_, c) => c.Select(y => new { y.Id, V = y.Orders.Select(x => x.Code == "b" ? 1 : 0).Sum() }));
            check("group select sum converter", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Select(x => x.Code == "b" ? 1 : 0).Sum() }));
            check("group list enum", (o, _) => o.OrderBy(x => x.Id).GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Select(x => x.Status == Status.Paid).ToList() }));
            check("group list where", (o, _) => o.GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.OrderBy(x => x.Id).Where(x => x.Code == "b").Select(x => x.Id).ToList() }));
        });

    [Fact]
    public void A_list_of_a_group_that_would_compare_other_text_is_refused()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        var groups = db.Set<Order>().GroupBy(x => x.CustomerId);
        Assert.ThrowsAny<InvalidOperationException>(() => groups.Select(g => new { g.Key, V = g.Select(x => x.Price == 1m).ToList() }).ToList());
        Assert.ThrowsAny<InvalidOperationException>(() => groups.Select(g => new { g.Key, V = g.Select(x => x.Blank == null).ToList() }).ToList());
        Assert.ThrowsAny<InvalidOperationException>(() => groups.Select(g => new { g.Key, V = g.Select(x => new { x.Id, W = x.Price == 1m }).ToList() }).ToList());
        Assert.ThrowsAny<InvalidOperationException>(() => groups.Select(g => new { g.Key, V = g.OrderBy(x => x.Id).Select(x => x.Price == 1m).ToList() }).ToList());
        Assert.ThrowsAny<InvalidOperationException>(() => groups.Select(g => new { g.Key, V = g.OrderBy(x => x.Id).Select(x => x.Price == 1m).First() }).ToList());
    }

#if !EF8
    [Fact]
    public void A_setter_that_compares_what_is_stored_as_other_text_is_refused()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Set<Order>().ExecuteUpdate(s => s.SetProperty(x => x.Total, x => x.Price == 1m ? 100 : 200)));
        Assert.Equal(Data().Orders.Sum(o => o.Total), db.Set<Order>().Sum(o => o.Total));
    }
#endif

    [Fact]
    public void A_stored_form_with_another_order_is_refused()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        var february = new DateTime(2024, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Set<Order>().GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.When > february ? 1 : 0) }).ToList());
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Set<Order>().GroupBy(x => x.CustomerId).Select(g => new { g.Key, V = g.Sum(x => x.Status > Status.Open ? 1 : 0) }).ToList());
    }

    private delegate void CheckQuery(string name, Func<IQueryable<Order>, IQueryable<Customer>, IQueryable<object>> query);

    private void Run(Action<CheckQuery> checks)
    {
        var failures = new List<string>();
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode);
            checks((name, query) =>
            {
                var (orders, customers) = Data();
                var expected = Text(query(orders.AsQueryable(), customers.AsQueryable()));
                string actual;
                try
                {
                    actual = Text(query(db.Set<Order>(), db.Set<Customer>()));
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
            if (!db.Set<Customer>().Any())
            {
                var (orders, customers) = Data();
                orders.ForEach(o => o.Customer = null);
                orders.ForEach(o => o.Blank ??= "");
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

    private static (List<Order> Orders, List<Customer> Customers) Data()
    {
        List<Customer> customers = [new() { Id = 1, Wanted = Status.Paid, Credit = 1.0m }, new() { Id = 2, Wanted = Status.Sent, Credit = 1m }, new() { Id = 3, Wanted = Status.Open }];
        List<Order> orders =
        [
            Create(1, 1, Status.Paid, Status.Paid, 10, "a"), Create(2, 1, Status.Open, null, 4, "b"), Create(3, 1, Status.Paid, Status.Sent, 2.5m, "b"),
            Create(4, 2, Status.Sent, Status.Sent, 7, "a"), Create(5, 2, Status.Paid, null, 3, "c")
        ];
        foreach (var order in orders)
        {
            order.Customer = customers.Single(c => c.Id == order.CustomerId);
            order.Customer.Orders.Add(order);
        }

        return (orders, customers);

        static Order Create(int id, int customer, Status status, Status? optional, decimal total, string code)
            => new()
            {
                Id = id, CustomerId = customer, Status = status, Optional = optional, Plain = status, Total = total, Price = id % 2 == 0 ? 1.0m : 2, Code = code,
                Key = new Guid($"00000000-0000-0000-0000-00000000000{id}"), Ref = "0123456789abcdef0123456" + id, Flag = id % 2 == 0,
                When = new DateTime(2024, id, 1, 0, 0, 0, DateTimeKind.Utc), Nums = [1, id, 7], Blank = id % 2 == 0 ? null : "x",
                Lines = [new() { Qty = id, Cost = 1.0m }, new() { Qty = 10, Cost = 1m }, new() { Qty = 100, Cost = 2 }]
            };
    }

    public enum Status
    {
        Open,
        Paid,
        Sent
    }

    public class Customer
    {
        public int Id { get; set; }
        public Status Wanted { get; set; }
        public decimal Credit { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public List<Order> Orders { get; set; } = [];
    }

    public class Line
    {
        public int Qty { get; set; }
        public decimal Cost { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
        public Status Status { get; set; }
        public Status? Optional { get; set; }
        public Status Plain { get; set; }
        public decimal Total { get; set; }
        public decimal Price { get; set; }
        public string Code { get; set; } = "";
        public Guid Key { get; set; }
        public string Ref { get; set; } = "";
        public bool Flag { get; set; }
        public DateTime When { get; set; }
        public string? Blank { get; set; }
        public List<int> Nums { get; set; } = [];
        public List<Line> Lines { get; set; } = [];
        [System.Text.Json.Serialization.JsonIgnore]
        public Customer? Customer { get; set; }
    }

    private sealed class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection("storedFormCustomers");
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.Wanted).HasConversion<string>();
                b.Property(c => c.Credit).HasConversion<string>();
                b.HasMany(c => c.Orders).WithOne(o => o.Customer).HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection("storedFormOrders");
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.Status).HasConversion<string>();
                b.Property(o => o.Optional).HasConversion<string>();
                b.Property(o => o.Price).HasConversion<string>();
                b.Property(o => o.Code).HasConversion(v => "_" + v, v => v.Substring(1));
                b.Property(o => o.Key).HasConversion<string>();
                b.Property(o => o.Ref).HasBsonRepresentation(BsonType.ObjectId);
                b.Property(o => o.Flag).HasConversion<string>();
                b.Property(o => o.When).HasConversion<long>();
                b.Property(o => o.Blank).HasConversion(v => v, v => v == "" ? null : v);
                b.OwnsMany(o => o.Lines, l => l.Property(x => x.Cost).HasConversion<string>());
            });
        }
    }
}
