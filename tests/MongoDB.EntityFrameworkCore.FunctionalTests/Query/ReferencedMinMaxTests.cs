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

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Min</c> and <c>Max</c> of values that aren't numbers (dates, text, enums) over a collection navigation to another collection, and
/// aggregates after an inner <c>Select</c> (<c>c.Orders.Select(o =&gt; o.Total).Sum()</c>). Compared with LINQ to objects over the same
/// data, where Dee has no orders.
/// </summary>
public class ReferencedMinMaxTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTime March = new(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sort_by_a_date(bool descending)
        => AssertIds(customers => descending
            ? customers.Where(c => c.Orders.Any()).OrderByDescending(c => c.Orders.Max(o => o.PlacedAt))
            : customers.Where(c => c.Orders.Any()).OrderBy(c => c.Orders.Min(o => o.PlacedAt)));

    [Fact]
    public void Sort_by_a_nullable_date_puts_the_customer_without_orders_first()
        => AssertIds(customers => customers.OrderBy(c => c.Orders.Max(o => (DateTime?)o.PlacedAt)));

    [Fact]
    public void Sort_by_a_nullable_property_that_is_null_in_every_order()
        => AssertIds(customers => customers.OrderBy(c => c.Orders.Max(o => o.ShippedAt)).ThenBy(c => c.Id));

    [Fact]
    public void Sort_by_text()
        => AssertIds(customers => customers.OrderBy(c => c.Orders.Max(o => o.Note)).ThenBy(c => c.Id));

    [Fact]
    public void Sort_by_a_date_of_the_orders_that_a_filter_keeps()
        => AssertIds(customers => customers.OrderByDescending(c => c.Orders.Where(o => o.Paid).Max(o => (DateTime?)o.PlacedAt)).ThenBy(c => c.Id));

    [Fact]
    public void Sort_by_a_date_after_another_key_and_take_the_first()
        => AssertIds(customers => customers.OrderBy(c => c.Name).ThenByDescending(c => c.Orders.Max(o => (DateTime?)o.PlacedAt)).Take(2));

    [Fact]
    public void Sort_by_a_date_or_a_constant_where_there_are_no_orders()
        => AssertIds(customers => customers.OrderBy(c => c.Orders.Any() ? c.Orders.Max(o => o.PlacedAt) : March).ThenBy(c => c.Id));

    [Fact]
    public void Sort_by_an_enum()
        => AssertIds(customers => customers.Where(c => c.Orders.Any()).OrderBy(c => c.Orders.Max(o => o.Status)).ThenBy(c => c.Id));

    [Fact]
    public void Sort_by_a_value_that_an_inner_Select_gives()
    {
        AssertIds(customers => customers.Where(c => c.Orders.Any()).OrderBy(c => c.Orders.Select(o => o.PlacedAt).Max()));
        AssertIds(customers => customers.OrderBy(c => c.Orders.Select(o => o.Total).Sum()).ThenBy(c => c.Id));
        AssertIds(customers => customers.OrderBy(c => c.Orders.Where(o => o.Paid).Select(o => o.Total * 2).Sum()).ThenBy(c => c.Id));
    }

    [Fact]
    public void Filter_by_a_date()
    {
        AssertIds(customers => customers.Where(c => c.Orders.Any()).Where(c => c.Orders.Max(o => o.PlacedAt) > March).OrderBy(c => c.Id));
        AssertIds(customers => customers.Where(c => c.Orders.Any()).Where(c => c.Orders.Min(o => o.PlacedAt) == March).OrderBy(c => c.Id));
    }

    [Fact]
    public void Filter_by_a_date_leaves_out_the_customer_without_orders()
        => AssertIds(customers => customers.Where(c => c.Orders.Max(o => (DateTime?)o.PlacedAt) < March.AddMonths(3)).OrderBy(c => c.Id));

    [Fact]
    public void A_value_that_is_not_there_is_not_less_than_another()
    {
        // LINQ to objects throws for a Max of no values that can't be null.
        Assert.Equal([2], Ids(MongoQueryProvider.NativeOnly, customers => customers.Where(c => c.Orders.Max(o => o.PlacedAt) < March.AddMonths(1))));
        Assert.Equal([1], Ids(MongoQueryProvider.NativeOnly, customers => customers.Where(c => c.Orders.Max(o => o.Total) < 15)));
    }

    [Fact]
    public void A_bool_that_is_not_there_is_not_false()
    {
        var no = false;
        Assert.Equal([], Ids(MongoQueryProvider.NativeOnly, customers => customers.Where(c => c.Orders.Max(o => o.Paid) == false)));
        Assert.Equal([], Ids(MongoQueryProvider.NativeOnly, customers => customers.Where(c => c.Orders.Max(o => o.Paid) == no)));
        Assert.Equal([1, 3], Ids(MongoQueryProvider.NativeOnly, customers => customers.Where(c => c.Orders.Min(o => o.Paid) == false).OrderBy(c => c.Id)));
    }

    [Fact]
    public void A_Max_of_the_customers_values_is_never_false_for_one_without_orders()
        => Assert.ThrowsAny<InvalidOperationException>(
            () => Read(MongoQueryProvider.NativeOnly, customers => customers.Max(c => c.Orders.Max(o => o.Paid))));

    [Fact]
    public void A_function_that_would_ignore_a_missing_value_is_refused()
    {
        Assert.ThrowsAny<InvalidOperationException>(
            () => Ids(MongoQueryProvider.NativeOnly, customers => customers.Where(c => Math.Max(c.Orders.Max(o => o.Total), 5) > 7)));
        AssertIds(customers => customers.Where(c => Math.Max(c.Orders.Max(o => (decimal?)o.Total) ?? 0, 5) > 7).OrderBy(c => c.Id));
    }

    [Fact]
    public void A_DateTimeOffset_is_refused()
        // The same instant can be stored with different offsets, which the server compares too (#324).
        => Assert.ThrowsAny<InvalidOperationException>(
            () => Ids(MongoQueryProvider.NativeOnly, customers => customers.OrderBy(c => c.Orders.Max(o => o.Sent))));

    [Fact]
    public void Filter_by_a_date_that_is_null()
    {
        AssertIds(customers => customers.Where(c => c.Orders.Max(o => o.ShippedAt) == null).OrderBy(c => c.Id));
        AssertIds(customers => customers.Where(c => c.Orders.Max(o => o.ShippedAt).HasValue).OrderBy(c => c.Id));
        AssertIds(customers => customers.Where(c => !c.Orders.Max(o => o.ShippedAt).HasValue).OrderBy(c => c.Id));
    }

    [Fact]
    public void Filter_by_a_part_of_a_date()
    {
        AssertIds(customers => customers.Where(c => c.Orders.Any()).Where(c => c.Orders.Max(o => o.PlacedAt).Month < 6).OrderBy(c => c.Id));
        AssertIds(customers => customers.Where(c => c.Orders.Any(o => o.ShippedAt != null) && c.Orders.Max(o => o.ShippedAt)!.Value.Month > 2).OrderBy(c => c.Id));
    }

    [Fact]
    public void Filter_by_a_date_of_the_customer()
        => AssertIds(customers => customers.Where(c => c.Orders.Max(o => (DateTime?)o.PlacedAt) > c.Since).OrderBy(c => c.Id));

    [Fact]
    public void Filter_by_text_an_enum_and_a_bool()
    {
        AssertIds(customers => customers.Where(c => c.Orders.Max(o => o.Note) == "b").OrderBy(c => c.Id));
        AssertIds(customers => customers.Where(c => c.Orders.Any() && c.Orders.Min(o => o.Status) == Status.Sent).OrderBy(c => c.Id));
        AssertIds(customers => customers.Where(c => c.Orders.Any() && c.Orders.Min(o => o.Paid)).OrderBy(c => c.Id));
    }

    [Fact]
    public void A_date_of_unspecified_kind_is_sent_as_for_the_property_itself()
    {
        var value = new DateTime(2024, 3, 1);
        var direct = Log(db => db.Set<Order>().Where(o => o.LocalAt == value).ToList());
        var related = Log(db => db.Set<Customer>().Where(c => c.Orders.Max(o => o.LocalAt) == value).ToList());

        const string start = "{ \"$date\" : ";
        var date = direct[direct.IndexOf(start, StringComparison.Ordinal)..];
        Assert.Contains(date[..date.IndexOf('}')], related);
    }

    [Fact]
    public void Select_a_date_and_text()
        => Assert.Equal(
            Query(Data().AsQueryable()),
            Read(MongoQueryProvider.NativeOnly, Query));

    private static List<string> Query(IQueryable<Customer> customers)
        => customers.OrderBy(c => c.Id)
            .Select(c => new { c.Id, Last = c.Orders.Max(o => (DateTime?)o.PlacedAt), Note = c.Orders.Max(o => o.Note), Sum = c.Orders.Where(o => o.Paid).Select(o => o.Total).Sum() })
            .AsEnumerable().Select(r => $"{r.Id} {r.Last:O} {r.Note} {r.Sum}").ToList();

    [Fact]
    public void Select_a_date_of_a_required_property_throws_for_the_customer_without_orders()
        => Assert.Contains(
            "Nullable object",
            Assert.Throws<InvalidOperationException>(
                () => Read(MongoQueryProvider.NativeOnly, customers => customers.Select(c => new { Last = c.Orders.Max(o => o.PlacedAt) }).ToList())).Message);

    [Fact]
    public void Select_a_local_date_with_its_kind()
    {
        var read = Read(
            MongoQueryProvider.NativeOnly,
            customers => customers.OrderBy(c => c.Id).Select(c => new { c.Id, Last = c.Orders.Max(o => (DateTime?)o.LocalAt) }).ToList());

        Assert.Equal(Data().Select(c => c.Orders.Count == 0 ? (DateTime?)null : c.Orders.Max(o => o.LocalAt)), read.Select(r => r.Last));
        Assert.All(read.Where(r => r.Last != null), r => Assert.Equal(DateTimeKind.Local, r.Last!.Value.Kind));
    }

    [Fact]
    public void A_part_of_a_local_date_in_a_filter_is_refused()
        // The server would give the month in UTC.
        => Assert.ThrowsAny<InvalidOperationException>(
            () => Ids(MongoQueryProvider.NativeOnly, customers => customers.Where(c => c.Orders.Max(o => o.LocalAt).Month > 2)));

    [Fact]
    public void Sort_by_a_value_that_is_stored_in_another_order_is_refused()
    {
        Assert.ThrowsAny<InvalidOperationException>(
            () => Ids(MongoQueryProvider.NativeOnly, customers => customers.OrderBy(c => c.Orders.Max(o => o.StatusText))));
        Assert.ThrowsAny<InvalidOperationException>(
            () => Ids(MongoQueryProvider.NativeOnly, customers => customers.OrderBy(c => c.Orders.Max(o => o.Duration))));
    }

    private void AssertIds(Func<IQueryable<Customer>, IQueryable<Customer>> query)
    {
        var expected = query(Data().AsQueryable()).Select(c => c.Id).ToList();
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            Assert.Equal(expected, Ids(mode, query));
        }
    }

    private List<int> Ids(MongoQueryProvider mode, Func<IQueryable<Customer>, IQueryable<Customer>> query)
        => Read(mode, customers => query(customers).Select(c => c.Id).ToList());

    private T Read<T>(MongoQueryProvider mode, Func<IQueryable<Customer>, T> query)
    {
        using var db = CreateContext(mode);
        return query(db.Set<Customer>());
    }

    private string Log(Action<Db> query)
    {
        var log = new List<string>();
        using var db = CreateContext(MongoQueryProvider.NativeOnly, log);
        log.Clear();
        query(db);
        return Assert.Single(log, line => line.Contains("aggregate("));
    }

    private Db CreateContext(MongoQueryProvider mode, List<string>? log = null)
    {
        var options = new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .EnableSensitiveDataLogging();
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(mode);
        if (log != null)
        {
            options.LogTo(log.Add);
        }

        var db = new Db(options.Options);
        lock (SeedLock)
        {
            if (!db.Set<Customer>().Any())
            {
                db.AddRange(Data());
                db.SaveChanges();
                db.ChangeTracker.Clear();
            }
        }

        return db;
    }

    private static readonly object SeedLock = new();

    private static List<Customer> Data()
    {
        List<Customer> customers =
        [
            new() { Id = 1, Name = "Ann", Since = March },
            new() { Id = 2, Name = "Bob", Since = March },
            new() { Id = 3, Name = "Ann", Since = March },
            new() { Id = 4, Name = "Dee", Since = March }
        ];

        Add(1, 1, month: 1, total: 10, shipped: 2, paid: true, "b", Status.Open);
        Add(2, 1, month: 6, total: 5, shipped: null, paid: false, null, Status.Sent);
        Add(3, 2, month: 3, total: 30, shipped: null, paid: true, null, Status.Sent);
        Add(4, 3, month: 2, total: 7, shipped: 7, paid: true, "a", Status.Open);
        Add(5, 3, month: 5, total: 17, shipped: 6, paid: false, "c", Status.Open);
        return customers;

        void Add(int id, int customer, int month, decimal total, int? shipped, bool paid, string? note, Status status)
            => customers[customer - 1].Orders.Add(
                new Order
                {
                    Id = id,
                    CustomerId = customer,
                    PlacedAt = new DateTime(2024, month, 1, 0, 0, 0, DateTimeKind.Utc),
                    LocalAt = new DateTime(2024, month, 1, 5, 0, 0, DateTimeKind.Utc).ToLocalTime(),
                    ShippedAt = shipped is { } m ? new DateTime(2024, m, 1, 0, 0, 0, DateTimeKind.Utc) : null,
                    Total = total,
                    Paid = paid,
                    Note = note,
                    Status = status,
                    StatusText = status,
                    Duration = TimeSpan.FromHours(7 * month),
                    Sent = new DateTimeOffset(2024, month, 1, 0, 0, 0, TimeSpan.Zero)
                });
    }

    public enum Status
    {
        Open,
        Sent
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public DateTime Since { get; set; }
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
        public bool Paid { get; set; }
        public string? Note { get; set; }
        public Status Status { get; set; }
        public Status StatusText { get; set; }
        public TimeSpan Duration { get; set; }
        public DateTimeOffset Sent { get; set; }
    }

    private sealed class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection("minMaxCustomers");
                b.Property(c => c.Id).ValueGeneratedNever();
                b.HasMany(c => c.Orders).WithOne().HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection("minMaxOrders");
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.LocalAt).HasDateTimeKind(DateTimeKind.Local);
                b.Property(o => o.StatusText).HasConversion<string>();
            });
        }
    }
}
