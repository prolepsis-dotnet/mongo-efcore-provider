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

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Sum</c>, <c>Min</c>, <c>Max</c> and <c>Average</c> of a value computed from each element of a collection navigation to another collection
/// (<c>c.Orders.Sum(o =&gt; o.Paid ? o.Total : 0)</c>), and such an aggregate as the whole result of a <c>Select</c>. Compared with LINQ to
/// objects over the same data, where Dee has no orders.
/// </summary>
public class ReferencedComputedAggregateTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Fact]
    public void Sum_of_a_conditional()
    {
        AssertValues(c => c.Orders.Sum(o => o.Paid ? o.Total : 0));
        AssertValues(c => c.Orders.Sum(o => o.Paid ? 1 : 0));
        AssertValues(c => c.Orders.Sum(o => o.Paid ? o.Total : (decimal?)null));
        AssertValues(c => c.Orders.Average(o => o.Paid ? (decimal?)o.Total : 0));
        AssertValues(c => c.Orders.Where(o => o.Quantity > 1).Sum(o => o.Paid ? o.Total : 0));
        AssertValues(c => c.Orders.Select(o => o.Paid ? o.Total : 0).Sum());
        AssertValues(c => c.Orders.Sum(o => o.Status == Status.Sent ? o.Total : -o.Total));
    }

    [Fact]
    public void A_captured_value_is_read_for_each_execution()
    {
        foreach (var limit in new[] { 6m, 20m })
        {
            AssertValues(c => c.Orders.Sum(o => o.Total > limit ? o.Total - limit : 0));
        }

        foreach (var ids in new[] { new[] { 1, 4 }, [2, 3, 5] })
        {
            AssertValues(c => c.Orders.Sum(o => ids.Contains(o.Id) ? o.Total : 0));
        }
    }

    [Fact]
    public void A_null_is_not_less_than_a_value()
    {
        AssertValues(c => c.Orders.Sum(o => o.Rating < 3 ? 1 : 0));
        AssertValues(c => c.Orders.Sum(o => !(o.Rating < 3) ? 1 : 0));
        AssertValues(c => c.Orders.Max(o => (bool?)(o.Rating < 3)));
        AssertValues(c => c.Orders.Min(o => (bool?)(o.Rating < 3)));
        AssertValues(c => c.Orders.Max(o => (bool?)!(o.Rating < 3)));
        AssertValues(c => c.Orders.Sum(o => o.Rating < c.Level ? 1 : 0));
        AssertValues(c => c.Orders.Sum(o => o.Home != null && o.Home.Zone < 3 ? 1 : 0));
    }

    [Fact]
    public void A_null_that_the_selector_replaces()
    {
        AssertValues(c => c.Orders.Sum(o => o.Rating ?? 10));
        AssertValues(c => c.Orders.Sum(o => o.Note == null ? 0 : o.Note.Length));
        AssertValues(c => c.Orders.Max(o => (int?)(o.ShippedAt == null ? 0 : o.ShippedAt.Value.Month)));
        AssertValues(c => c.Orders.Sum(o => o.Home != null ? o.Home.Zone : 5));
    }

    [Fact]
    public void A_null_is_left_out()
    {
        // LINQ to objects throws.
        Assert.Equal(["1:2", "2:3", "3:6", "4:"], Values(MongoQueryProvider.NativeOnly, c => c.Orders.Max(o => (int?)o.ShippedAt!.Value.Month)));
        Assert.Equal(["1:1", "2:0", "3:2", "4:0"], Values(MongoQueryProvider.NativeOnly, c => c.Orders.Sum(o => o.Note!.Length)));
        Assert.Equal(["1:2", "2:4", "3:3", "4:0"], Values(MongoQueryProvider.NativeOnly, c => c.Orders.Sum(o => o.Home!.Zone)));
    }

    [Fact]
    public void A_required_value_that_no_order_has_is_not_zero()
        // Bob's only order has no note.
        => Assert.ThrowsAny<InvalidOperationException>(
            () => Read(MongoQueryProvider.NativeOnly, customers => customers.Where(c => c.Id == 2).Select(c => new { V = c.Orders.Max(o => o.Note!.Length) }).ToList()));

    [Fact]
    public void A_function_that_would_take_a_null_for_a_number_is_refused()
    {
        Assert.ThrowsAny<InvalidOperationException>(
            () => Values(MongoQueryProvider.NativeOnly, c => c.Orders.Sum(o => Math.Max(o.Rating!.Value, 1))));
        Assert.ThrowsAny<InvalidOperationException>(
            () => Values(MongoQueryProvider.NativeOnly, c => c.Orders.Sum(o => Math.Max(c.Base!.Zone, 1))));
    }

    [Fact]
    public void A_missing_value_of_the_customer_is_not_less_than_another()
        // Bob and Dee have no base, for which LINQ to objects throws.
        => Assert.Equal(["1:16.50", "2:0", "3:0", "4:0"], Values(MongoQueryProvider.NativeOnly, c => c.Orders.Sum(o => c.Base!.Zone < 3 ? o.Total : 0)));

    [Fact]
    public void An_inner_lambda_that_reads_the_order_is_refused()
        => Assert.ThrowsAny<InvalidOperationException>(
            () => Values(MongoQueryProvider.NativeOnly, c => c.Orders.Sum(o => o.Lines.Sum(l => l.Pieces * o.Quantity))));

    [Fact]
    public void Parts_of_a_date_and_computed_dates()
    {
        AssertValues(c => c.Orders.Max(o => (int?)o.PlacedAt.Month));
        AssertValues(c => c.Orders.Min(o => (int?)(o.PlacedAt.Year * 100 + o.PlacedAt.Month)));
        AssertValues(c => c.Orders.Max(o => o.Paid ? (DateTime?)o.PlacedAt : null));
        AssertValues(c => c.Orders.Max(o => (DateTime?)o.PlacedAt.AddDays(o.Quantity)));
    }

    [Fact]
    public void A_computed_value_of_a_local_date_is_refused()
    {
        // The server would give the month in UTC, and a computed date has no property to say that it is local.
        Assert.ThrowsAny<InvalidOperationException>(() => Values(MongoQueryProvider.NativeOnly, c => c.Orders.Max(o => (int?)o.LocalAt.Month)));
        Assert.ThrowsAny<InvalidOperationException>(
            () => Values(MongoQueryProvider.NativeOnly, c => c.Orders.Max(o => o.Paid ? (DateTime?)o.LocalAt : null)));
    }

    [Fact]
    public void Text_and_an_enum()
    {
        AssertValues(c => c.Orders.Max(o => o.Note ?? "none"));
        var label = "$Level";
        AssertValues(c => c.Orders.Max(o => label));
        AssertValues(c => c.Orders.Max(o => "$Level"));
        AssertValues(c => c.Orders.Min(o => o.Paid ? o.Note : "zz"));
        AssertValues(c => c.Orders.Max(o => (Status?)(o.Paid ? o.Status : Status.Open)));
    }

    [Fact]
    public void A_cast_that_changes_the_number()
    {
        AssertValues(c => c.Orders.Sum(o => (int)o.Total));
        AssertValues(c => c.Orders.Max(o => (int?)o.Total));
        AssertValues(c => c.Orders.Average(o => (double?)(int)o.Total));
        AssertValues(c => c.Orders.Sum(o => (int)o.Status));
        AssertIds(customers => customers.OrderBy(c => c.Orders.Sum(o => (int)o.Total)).ThenBy(c => c.Id));
    }

    [Fact]
    public void A_number_as_an_enum()
        => AssertValues(c => c.Orders.Max(o => (Status?)o.Quantity));

    [Fact]
    public void Values_of_the_customer()
    {
        // Both have an Id, and the customer's was read from the order.
        AssertValues(c => c.Orders.Max(o => (int?)(o.Id * 10 + c.Id)));
        AssertValues(c => c.Orders.Sum(o => o.Total * c.Level));
        AssertValues(c => c.Orders.Sum(o => o.PlacedAt > c.Since ? o.Total : 0));
        AssertIds(customers => customers.Where(c => c.Orders.Sum(o => o.PlacedAt > c.Since ? o.Total : c.Id) > 8).OrderBy(c => c.Id));
    }

    [Fact]
    public void Owned_objects_and_lists_of_the_order()
    {
        AssertValues(c => c.Orders.Max(o => (int?)o.Ship.Zone));
        AssertValues(c => c.Orders.Sum(o => o.Ship.Country == "NO" ? o.Total : 0));
        AssertValues(c => c.Orders.Sum(o => o.Lines.Count));
        AssertValues(c => c.Orders.Sum(o => o.Lines.Sum(l => l.Pieces)));
    }

    [Fact]
    public void A_number_that_is_stored_as_text_and_a_shadow_property()
    {
        AssertValues(c => c.Orders.Sum(o => o.TextNumber));
        AssertValues(c => c.Orders.Sum(o => o.Paid ? o.TextNumber : 0));
        Assert.Equal(["1:6", "2:6", "3:18", "4:0"], Values(MongoQueryProvider.NativeOnly, c => c.Orders.Sum(o => EF.Property<int>(o, "Hidden") * 2)));
    }

    [Fact]
    public void Sort_and_filter()
    {
        AssertIds(customers => customers.OrderBy(c => c.Orders.Sum(o => o.Paid ? o.Total : 0)).ThenBy(c => c.Id));
        AssertIds(customers => customers.OrderByDescending(c => c.Orders.Max(o => (int?)o.PlacedAt.Month)).ThenBy(c => c.Id));
        AssertIds(customers => customers.Where(c => c.Orders.Sum(o => o.Paid ? o.Total : 0) > 9).OrderBy(c => c.Id));
        AssertIds(customers => customers.Where(c => c.Orders.Any() && c.Orders.Max(o => o.PlacedAt.Month) < 6).OrderBy(c => c.Id));
        AssertIds(customers => customers.Where(c => c.Orders.Sum(o => o.Paid ? o.Total : 0) == c.Orders.Sum(o => o.Total)).OrderBy(c => c.Id));
    }

    [Fact]
    public void Aggregate_of_the_aggregates()
        => AssertResult(customers => customers.Sum(c => c.Orders.Sum(o => o.Paid ? o.Total : 0)));

    [Fact]
    public void The_whole_result_of_a_Select()
    {
        AssertResult(customers => customers.OrderBy(c => c.Id).Select(c => c.Orders.Sum(o => o.Paid ? o.Total : 0)).ToList());
        AssertResult(customers => customers.OrderBy(c => c.Id).Select(c => c.Orders.Max(o => (DateTime?)o.PlacedAt)).ToList());
        AssertResult(customers => customers.OrderBy(c => c.Id).Select(c => c.Orders.Max(o => (DateTime?)o.LocalAt)).ToList());
        AssertResult(customers => customers.OrderBy(c => c.Id).Select(c => c.Orders.Max(o => o.Note) ?? "none").ToList());
        AssertResult(customers => customers.Where(c => c.Orders.Any()).OrderBy(c => c.Id).Select(c => c.Orders.Max(o => o.PlacedAt).Year).ToList());
        AssertResult(customers => customers.Where(c => c.Orders.Any()).OrderBy(c => c.Id).Select(c => c.Orders.Max(o => o.Total) + 1).ToList());
        AssertResult(customers => customers.Where(c => c.Orders.Any()).OrderBy(c => c.Id).Select(c => c.Orders.Sum(o => o.Total) / c.Orders.Count).ToList());
        AssertResult(customers => customers.Where(c => c.Orders.Any()).OrderBy(c => c.Id).Select(c => c.Orders.Max(o => o.Total) > 9 ? "big" : "small").ToList());
    }

    [Fact]
    public void Operators_after_such_a_Select()
    {
        AssertResult(customers => customers.Where(c => c.Orders.Any()).Select(c => c.Orders.Max(o => o.Total)).Where(x => x > 9).OrderBy(x => x).ToList());
        AssertResult(customers => customers.Where(c => c.Orders.Any()).Select(c => c.Orders.Max(o => o.PlacedAt).Year).Distinct().ToList());
        AssertResult(customers => customers.Where(c => c.Orders.Any()).Select(c => c.Orders.Max(o => o.PlacedAt)).OrderBy(x => x).Skip(1).ToList());
        AssertResult(customers => customers.Where(c => c.Orders.Any()).Select(c => c.Orders.Max(o => o.Total)).Max());
        AssertResult(customers => customers.Where(c => c.Orders.Any()).OrderBy(c => c.Id).Select(c => c.Orders.Max(o => o.Total)).First());
    }

    [Fact]
    public void A_whole_result_that_is_not_there_throws()
    {
        Assert.ThrowsAny<InvalidOperationException>(
            () => Read(MongoQueryProvider.NativeOnly, customers => customers.Select(c => c.Orders.Max(o => o.Total)).ToList()));
        Assert.ThrowsAny<InvalidOperationException>(
            () => Read(MongoQueryProvider.NativeOnly, customers => customers.Select(c => c.Orders.Max(o => o.PlacedAt).Year).ToList()));
    }

    // The value beside another one, for every customer.
    private void AssertValues<T>(Expression<Func<Customer, T>> value)
    {
        var expected = Data().AsQueryable().Select(PairedWithId(value)).AsEnumerable().Select(Text).ToList();
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            Assert.Equal(expected, Values(mode, value));
        }
    }

    private List<string> Values<T>(MongoQueryProvider mode, Expression<Func<Customer, T>> value)
        => Read(mode, customers => customers.OrderBy(c => c.Id).Select(PairedWithId(value)).AsEnumerable().Select(Text).ToList());

    private static Expression<Func<Customer, Row<T>>> PairedWithId<T>(Expression<Func<Customer, T>> value)
        => Expression.Lambda<Func<Customer, Row<T>>>(
            Expression.MemberInit(
                Expression.New(typeof(Row<T>)),
                Expression.Bind(typeof(Row<T>).GetProperty("Id")!, Expression.Property(value.Parameters[0], "Id")),
                Expression.Bind(typeof(Row<T>).GetProperty("Value")!, value.Body)),
            value.Parameters);

    private static string Text<T>(Row<T> row)
        => row.Value is DateTime date ? $"{row.Id}:{date:O}" : FormattableString.Invariant($"{row.Id}:{row.Value}");

    private void AssertIds(Func<IQueryable<Customer>, IQueryable<Customer>> query)
        => AssertResult(customers => query(customers).Select(c => c.Id).ToList());

    private void AssertResult<T>(Func<IQueryable<Customer>, T> query)
    {
        var expected = query(Data().AsQueryable());
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            Assert.Equal(expected, Read(mode, query));
        }
    }

    private T Read<T>(MongoQueryProvider mode, Func<IQueryable<Customer>, T> query)
    {
        using var db = CreateContext(mode);
        return query(db.Set<Customer>());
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
                db.AddRange(Data());
                foreach (var order in db.ChangeTracker.Entries<Order>())
                {
                    order.Property("Hidden").CurrentValue = order.Entity.Id;
                }

                db.SaveChanges();
                db.ChangeTracker.Clear();
            }
        }

        return db;
    }

    private static readonly object SeedLock = new();

    private static List<Customer> Data()
    {
        var since = new DateTime(2024, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        List<Customer> customers =
        [
            new() { Id = 1, Level = 2, Since = since, Base = new Place { Zone = 2 } },
            new() { Id = 2, Level = 3, Since = since },
            new() { Id = 3, Level = 1, Since = since, Base = new Place { Zone = 5 } },
            new() { Id = 4, Level = 1, Since = since }
        ];

        Add(1, 1, month: 1, total: 10.75m, quantity: 1, shipped: 2, paid: true, "b", Status.Open, rating: 1, zone: null);
        Add(2, 1, month: 6, total: 5.75m, quantity: 2, shipped: null, paid: false, null, Status.Sent, rating: null, zone: 2);
        Add(3, 2, month: 3, total: 30, quantity: 0, shipped: 3, paid: true, null, Status.Sent, rating: null, zone: 4);
        Add(4, 3, month: 2, total: 7.5m, quantity: 3, shipped: null, paid: true, "a", Status.Open, rating: 4, zone: null);
        Add(5, 3, month: 5, total: 17.75m, quantity: 1, shipped: 6, paid: false, "c", Status.Open, rating: 2, zone: 3);
        return customers;

        void Add(int id, int customer, int month, decimal total, int quantity, int? shipped, bool paid, string? note, Status status, int? rating, int? zone)
            => customers[customer - 1].Orders.Add(
                new Order
                {
                    Id = id,
                    CustomerId = customer,
                    PlacedAt = new DateTime(2024, month, 1, 0, 0, 0, DateTimeKind.Utc),
                    LocalAt = new DateTime(2024, month, 1, 5, 0, 0, DateTimeKind.Utc).ToLocalTime(),
                    ShippedAt = shipped is { } m ? new DateTime(2024, m, 1, 0, 0, 0, DateTimeKind.Utc) : null,
                    Total = total,
                    Quantity = quantity,
                    Paid = paid,
                    Note = note,
                    Status = status,
                    Rating = rating,
                    TextNumber = id * 7,
                    Home = zone is { } z ? new Place { Zone = z } : null,
                    Ship = new Place { Country = paid ? "NO" : "SE", Zone = month },
                    Lines = Enumerable.Range(1, quantity).Select(i => new Line { Pieces = i }).ToList()
                });
    }

    public enum Status
    {
        Open,
        Sent
    }

    public class Row<T>
    {
        public int Id { get; set; }
        public T? Value { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        public int Level { get; set; }
        public DateTime Since { get; set; }
        public Place? Base { get; set; }
        public List<Order> Orders { get; set; } = [];
    }

    public class Order
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
        public DateTime PlacedAt { get; set; }
        public DateTime LocalAt { get; set; }
        public DateTime? ShippedAt { get; set; }
        public decimal Total { get; set; }
        public int Quantity { get; set; }
        public bool Paid { get; set; }
        public string? Note { get; set; }
        public Status Status { get; set; }
        public int? Rating { get; set; }
        public int TextNumber { get; set; }
        public Place? Home { get; set; }
        public Place Ship { get; set; } = new();
        public List<Line> Lines { get; set; } = [];
    }

    public class Place
    {
        public string Country { get; set; } = "";
        public int Zone { get; set; }
    }

    public class Line
    {
        public int Pieces { get; set; }
    }

    private sealed class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection("computedAggregateCustomers");
                b.Property(c => c.Id).ValueGeneratedNever();
                b.OwnsOne(c => c.Base);
                b.HasMany(c => c.Orders).WithOne().HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection("computedAggregateOrders");
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.LocalAt).HasDateTimeKind(DateTimeKind.Local);
                b.Property(o => o.TextNumber).HasConversion<string>();
                b.Property<int>("Hidden");
                b.OwnsOne(o => o.Home);
                b.OwnsOne(o => o.Ship);
                b.OwnsMany(o => o.Lines);
            });
        }
    }
}
