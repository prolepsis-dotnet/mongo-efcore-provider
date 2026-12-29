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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>ElementAt</c> and <c>ElementAtOrDefault</c> as the last operator of a query (#425), compared with the same query over objects. An index without a row
/// is the default for <c>ElementAtOrDefault</c>, also a negative one. <c>ElementAt</c> throws, for an index past the end as <c>First</c> does.
/// </summary>
public class NativeElementAtTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Shape> Shapes = new()
    {
        ["entity"] = Rows((o, _) => o.OrderBy(x => x.Id)),
        ["filtered entity"] = Rows((o, _) => o.Where(x => x.Total > 1).OrderBy(x => x.Id)),
        ["string"] = Rows((o, _) => o.OrderBy(x => x.Id).Select(x => x.Name)),
        ["computed"] = Rows((o, _) => o.OrderBy(x => x.Id).Select(x => x.Name + x.Total)),
        ["case mapping"] = Rows((o, _) => o.OrderBy(x => x.Id).Select(x => x.Name.ToUpper())),
        ["anonymous"] = Rows((o, _) => o.OrderBy(x => x.Id).Select(x => new { x.Name, x.Total })),
        ["owned object"] = Rows((o, _) => o.OrderBy(x => x.Id).Select(x => new { x.Id, x.Home.City })),
        ["reference"] = Rows((o, _) => o.OrderBy(x => x.Id).Select(x => x.Customer.Name)),
        ["order by a reference"] = Rows((o, _) => o.OrderBy(x => x.Customer.Name).ThenBy(x => x.Id)),
        ["join"] = Rows((o, c) => o.Join(c, x => x.CustomerId, x => x.Id, (x, y) => new { x.Id, y.Name }).OrderBy(x => x.Id)),
        ["paging"] = Rows((o, _) => o.OrderBy(x => x.Id).Skip(1).Take(2).Select(x => x.Name)),
        ["Distinct"] = Rows((o, _) => o.Select(x => x.Name).Distinct().OrderBy(x => x)),
        ["Union"] = Rows((o, _) => o.Select(x => x.Name).Union(o.Select(x => x.Home.City)).OrderBy(x => x)),
        ["groups"] = Rows((o, _) => o.GroupBy(x => x.Name).Select(g => new { g.Key, Sum = g.Sum(x => x.Total) }).OrderBy(x => x.Key)),
        ["SelectMany"] = Rows((o, _) => o.SelectMany(x => x.Lines, (x, l) => new { x.Id, l.Text }).OrderBy(x => x.Id).ThenBy(x => x.Text)),
        ["Reverse"] = Rows((o, _) => o.OrderBy(x => x.Id).Reverse().Select(x => x.Name)),
        ["empty"] = Rows((o, _) => o.Where(x => x.Total > 100).OrderBy(x => x.Id).Select(x => x.Name)),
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
    public async Task The_row_is_that_of_the_query_over_objects(string shape, MongoQueryProvider provider)
    {
        using var db = Seed(provider, out var orders, out var customers);
        await Shapes[shape].CompareAsync(db, orders, customers);
    }

    private static Shape Rows<T>(Func<IQueryable<Order>, IQueryable<Customer>, IQueryable<T>> query)
        => new Shape<T>(query);

    private abstract class Shape
    {
        public abstract Task CompareAsync(Db db, List<Order> orders, List<Customer> customers);
    }

    private sealed class Shape<T>(Func<IQueryable<Order>, IQueryable<Customer>, IQueryable<T>> shape) : Shape
    {
        public override async Task CompareAsync(Db db, List<Order> orders, List<Customer> customers)
        {
            var query = shape(db.Orders, db.Customers);
            var rows = shape(orders.AsQueryable(), customers.AsQueryable()).ToList();

            for (var index = -1; index <= rows.Count; index++)
            {
                var expected = Text(rows.ElementAtOrDefault(index));
                Assert.Equal(expected, Text(query.ElementAtOrDefault(index)));
                Assert.Equal(expected, Text(await query.ElementAtOrDefaultAsync(index, TestContext.Current.CancellationToken)));

                if (index < 0)
                {
                    Assert.Throws<ArgumentOutOfRangeException>(() => query.ElementAt(index));
                }
                else if (index == rows.Count)
                {
                    Assert.Contains(
                        "Sequence contains no elements", Assert.Throws<InvalidOperationException>(() => query.ElementAt(index)).Message);
                }
                else
                {
                    Assert.Equal(expected, Text(query.ElementAt(index)));
                    Assert.Equal(expected, Text(await query.ElementAtAsync(index, TestContext.Current.CancellationToken)));
                }
            }
        }
    }

    [Fact]
    public void The_default_of_a_value_type()
    {
        using var db = Seed(MongoQueryProvider.NativeOnly, out _, out _);
        var totals = db.Orders.OrderBy(x => x.Id).Select(x => x.Total);

        Assert.Equal(2, totals.ElementAt(1));
        Assert.Equal(0, totals.ElementAtOrDefault(50));
        Assert.Equal(0, totals.ElementAtOrDefault(-1));
    }

    [Fact]
    public void An_index_that_is_a_parameter()
    {
        using var db = Seed(MongoQueryProvider.NativeOnly, out _, out _);
        var at = EF.CompileQuery((Db context, int index) => context.Orders.OrderBy(x => x.Id).Select(x => x.Name).ElementAt(index));
        var atOrDefault = EF.CompileQuery((Db context, int index) => context.Orders.OrderBy(x => x.Id).Select(x => x.Name).ElementAtOrDefault(index));

        Assert.Equal("b", at(db, 1));
        Assert.Equal("c", at(db, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => at(db, -1));
        Assert.Throws<InvalidOperationException>(() => at(db, 4));
        Assert.Equal("b", atOrDefault(db, 1));
        Assert.Null(atOrDefault(db, -1));
        Assert.Null(atOrDefault(db, 4));
    }

    [Fact]
    public void An_entity_with_its_reference_included()
    {
        using var db = Seed(MongoQueryProvider.NativeOnly, out _, out _);

        var order = db.Orders.Include(x => x.Customer).OrderBy(x => x.Id).ElementAt(2);

        Assert.Equal((3, "y"), (order.Id, order.Customer.Name));
        Assert.Same(order, db.ChangeTracker.Entries<Order>().Single().Entity);
    }

    private static string Text(object? row)
        => row switch
        {
            null => "null",
            Order order => $"order {order.Id} {order.Name} {order.Home.City} {order.Lines.Count}",
            _ => row.ToString()!
        };

    private Db Seed(MongoQueryProvider provider, out List<Order> orders, out List<Customer> customers)
    {
        var name = Guid.NewGuid().ToString("N");
        Customer x = new() { Id = 1, Name = "x" }, y = new() { Id = 2, Name = "y" };
        customers = [x, y];
        orders =
        [
            new() { Id = 1, Name = "a", Total = 1, Customer = y, CustomerId = 2, Home = new() { City = "oslo" }, Lines = [new() { Text = "p" }] },
            new() { Id = 2, Name = "b", Total = 2, Customer = x, CustomerId = 1, Home = new() { City = "rome" } },
            new() { Id = 3, Name = "a", Total = 3, Customer = y, CustomerId = 2, Home = new() { City = "oslo" }, Lines = [new() { Text = "q" }, new() { Text = "r" }] },
            new() { Id = 4, Name = "c", Total = 4, Customer = x, CustomerId = 1, Home = new() { City = "b" } }
        ];
        using (var seed = new Db(database, name, provider))
        {
            seed.AddRange(orders);
            seed.SaveChanges();
        }

        return new Db(database, name, provider);
    }

    public class Order
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Total { get; set; }
        public int CustomerId { get; set; }
        public Customer Customer { get; set; } = null!;
        public Address Home { get; set; } = null!;
        public List<Line> Lines { get; set; } = [];
    }

    public class Address
    {
        public string City { get; set; } = "";
    }

    public class Line
    {
        public string Text { get; set; } = "";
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
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection(name + "o").Property(x => x.Id).ValueGeneratedNever();
                b.OwnsOne(x => x.Home);
                b.OwnsMany(x => x.Lines);
            });
            modelBuilder.Entity<Customer>().ToCollection(name + "c").Property(x => x.Id).ValueGeneratedNever();
        }
    }
}
