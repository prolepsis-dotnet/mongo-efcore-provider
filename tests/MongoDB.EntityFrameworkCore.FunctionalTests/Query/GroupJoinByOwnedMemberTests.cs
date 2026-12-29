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
/// <c>GroupBy</c> over the rows of a join or of a reference navigation, on a member of an object that the joined entity owns
/// (<c>orders.GroupBy(o =&gt; o.Customer.Address.Country)</c>). Compared with LINQ to objects over the same data.
/// </summary>
public class GroupJoinByOwnedMemberTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Order>, IQueryable<Customer>, IQueryable<object>>> Queries = new()
    {
        ["navigation"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.Country).Select(g => new { g.Key, Sum = g.Sum(o => o.Total) }),
        ["join"] = (orders, customers) =>
            from o in orders join c in customers on o.CustomerId equals c.Id
            group o by c.Address.Country into g select new { g.Key, Sum = g.Sum(o => o.Total) },
        ["join, both documents in the group"] = (orders, customers) =>
            from o in orders join c in customers on o.CustomerId equals c.Id
            group new { o, c } by c.Address.Country into g select new { g.Key, Sum = g.Sum(x => x.o.Total * x.c.Rank) },
        ["join, projected first"] = (orders, customers) =>
            orders.Join(customers, o => o.CustomerId, c => c.Id, (o, c) => new { o.Total, c.Address.Country })
                .GroupBy(x => x.Country).Select(g => new { g.Key, Sum = g.Sum(x => x.Total) }),
        ["a key of two members"] = (orders, _) => orders.GroupBy(o => new { o.Customer.Address.Country, o.Customer.Address.City })
            .Select(g => new { g.Key.Country, g.Key.City, Count = g.Count() }),
        ["a key of both documents"] = (orders, _) => orders.GroupBy(o => new { o.Customer.Address.Country, o.Paid })
            .Select(g => new { g.Key.Country, g.Key.Paid, Count = g.Count() }),
        ["the whole key"] = (orders, _) => orders.GroupBy(o => new { o.Customer.Address.Country, o.Paid }).Select(g => new { g.Key, Count = g.Count() }),
        ["nested"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.Geo.Zone).Select(g => new { g.Key, Count = g.Count() }),
        ["computed"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.Country + "/" + o.Customer.Address.City).Select(g => new { g.Key, Count = g.Count() }),
        ["length"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.City.Length).Select(g => new { g.Key, Count = g.Count() }),
        ["part of a date"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.Since.Year).Select(g => new { g.Key, Count = g.Count() }),
        ["date"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.Since).Select(g => new { g.Key, Count = g.Count() }),
        ["enum"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.Kind).Select(g => new { g.Key, Count = g.Count() }),
        ["enum stored as text"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.KindText).Select(g => new { g.Key, Count = g.Count() }),
        ["enum stored as text, of the entity itself"] = (orders, _) => orders.GroupBy(o => o.Customer.KindText).Select(g => new { g.Key, Count = g.Count() }),
        ["enum stored as text, in a key of two"] = (orders, _) => orders.GroupBy(o => new { o.Customer.Address.KindText, o.Paid })
            .Select(g => new { g.Key.KindText, g.Key.Paid, Count = g.Count() }),
        ["enum stored as text, sorted by the count"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.KindText)
            .OrderBy(g => g.Count()).Select(g => new { g.Key, Count = g.Count() }),
        ["filter and sort on the groups"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.Country)
            .Where(g => g.Count() > 1).OrderBy(g => g.Key).Select(g => new { g.Key, Count = g.Count() }),
        ["filter before"] = (orders, _) => orders.Where(o => o.Paid && o.Customer.Address.City != "Rome")
            .GroupBy(o => o.Customer.Address.Country).Select(g => new { g.Key, Count = g.Count() }),
        ["a list in the result"] = (orders, _) => orders.GroupBy(o => o.Customer.Address.Country)
            .Select(g => new { g.Key, Ids = g.OrderBy(o => o.Id).Select(o => o.Id).ToList() }),
        ["aggregates of owned members"] = (orders, customers) =>
            from o in orders join c in customers on o.CustomerId equals c.Id
            group c by c.Address.Country into g select new
            {
                g.Key,
                City = g.Max(c => c.Address.City),
                Zones = g.Sum(c => c.Address.Geo.Zone),
                Work = g.Count(c => c.Address.Kind == Kind.Work),
                WorkText = g.Count(c => c.Address.KindText == Kind.Work),
                Last = g.Max(c => c.Address.Since)
            },
        ["owned values counted once"] = (orders, customers) =>
            from o in orders join c in customers on o.CustomerId equals c.Id
            group new { o, c } by o.Paid into g select new
            {
                g.Key,
                Cities = g.Select(x => x.c.Address.City).Distinct().Count(),
                Kinds = g.Select(x => x.c.Address.KindText).Distinct().Count(),
                Zones = g.Select(x => x.c.Address.Geo.Zone).Distinct().Sum()
            },
        ["two joins"] = (orders, customers) =>
            from o in orders join c in customers on o.CustomerId equals c.Id join r in customers on c.ReferrerId equals r.Id
            group o by new { Of = c.Address.Country, By = r.Address.Country } into g select new { g.Key.Of, g.Key.By, Count = g.Count() },
        ["an optional owned object"] = (orders, _) => orders.Where(o => o.Customer.Home != null)
            .GroupBy(o => o.Customer.Home!.City).Select(g => new { g.Key, Count = g.Count() })
    };

    public static IEnumerable<object[]> Names() => Queries.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(Names))]
    public void Same_groups_as_LINQ_to_objects(string name)
    {
        var (orders, customers) = Data();
        var expected = Rows(Queries[name](orders.AsQueryable(), customers.AsQueryable()));

        using var db = CreateContext();
        Assert.Equal(expected, Rows(Queries[name](db.Set<Order>(), db.Set<Customer>())));
    }

    [Fact]
    public void Orders_without_the_reference_or_its_owned_object_are_the_group_of_null()
    {
        using var db = CreateContext();

        var agents = db.Set<Order>().GroupBy(o => o.Agent!.Address.Country).Select(g => new { g.Key, Count = g.Count() });
        Assert.Equal(["{\"Key\":\"IT\",\"Count\":1}", "{\"Key\":\"NO\",\"Count\":2}", "{\"Key\":null,\"Count\":3}"], Rows(agents));

        var homes = db.Set<Order>().GroupBy(o => o.Customer.Home!.City).Select(g => new { g.Key, Count = g.Count() });
        Assert.Equal(["{\"Key\":\"Bergen\",\"Count\":2}", "{\"Key\":null,\"Count\":4}"], Rows(homes));

        var kinds = db.Set<Order>().GroupBy(o => (Kind?)o.Agent!.Address.KindText).Select(g => new { g.Key, Count = g.Count() });
        Assert.Equal(["{\"Key\":0,\"Count\":2}", "{\"Key\":1,\"Count\":1}", "{\"Key\":null,\"Count\":3}"], Rows(kinds));
    }

    [Fact]
    public void A_number_of_a_reference_that_is_not_there_is_never_a_group_of_zero()
    {
        using var db = CreateContext();
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Set<Order>().GroupBy(o => o.Agent!.Address.Geo.Zone).Select(g => new { g.Key, Count = g.Count() }).ToList());
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Set<Order>().GroupBy(o => o.Agent!.Address.KindText).Select(g => new { g.Key, Count = g.Count() }).ToList());
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Set<Order>().GroupBy(o => o.Customer.Home!.Geo.Zone).Select(g => new { g.Key, Count = g.Count() }).ToList());

        var zones = db.Set<Order>().GroupBy(o => (int?)o.Agent!.Address.Geo.Zone).Select(g => new { g.Key, Count = g.Count() });
        Assert.Equal(["{\"Key\":1,\"Count\":2}", "{\"Key\":2,\"Count\":1}", "{\"Key\":null,\"Count\":3}"], Rows(zones));
    }

    private static List<string> Rows(IQueryable<object> query)
        => query.AsEnumerable().Select(row => JsonSerializer.Serialize(row)).Order(StringComparer.Ordinal).ToList();

    private Db CreateContext()
    {
        var options = new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(MongoQueryProvider.NativeOnly);

        var db = new Db(options.Options);
        lock (SeedLock)
        {
            if (!db.Set<Customer>().Any())
            {
                var (orders, customers) = Data();
                foreach (var order in orders)
                {
                    order.Customer = null!;
                    order.Agent = null;
                }

                db.AddRange(customers);
                db.AddRange(orders);
                db.SaveChanges();
                db.ChangeTracker.Clear();
            }
        }

        return db;
    }

    private static readonly object SeedLock = new();

    private static (List<Order>, List<Customer>) Data()
    {
        List<Customer> customers =
        [
            New(1, 2, 2, "NO", "Oslo", Kind.Home, 1, 2020, null),
            New(2, 3, 1, "IT", "Rome", Kind.Work, 2, 2021, null),
            New(3, 1, 1, "NO", "Bergen", Kind.Work, 1, 2020, "Bergen")
        ];

        return ([Order(1, 1, 2, 10, true), Order(2, 1, null, 5, false), Order(3, 2, 1, 30, true),
                Order(4, 3, null, 7, true), Order(5, 3, 1, 17, false), Order(6, 2, null, 2, true)], customers);

        Customer New(int id, int referrer, int rank, string country, string city, Kind kind, int zone, int year, string? home)
            => new()
            {
                Id = id,
                ReferrerId = referrer,
                Rank = rank,
                KindText = kind,
                Address = new Address
                {
                    Country = country, City = city, Kind = kind, KindText = kind, Geo = new Geo { Zone = zone },
                    Since = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                },
                Home = home == null ? null : new Address { Country = country, City = home, Geo = new Geo { Zone = zone } }
            };

        Order Order(int id, int customer, int? agent, int total, bool paid)
            => new()
            {
                Id = id, CustomerId = customer, AgentId = agent, Total = total, Paid = paid,
                Customer = customers[customer - 1], Agent = agent is { } a ? customers[a - 1] : null
            };
    }

    public enum Kind
    {
        Home,
        Work
    }

    public class Customer
    {
        public int Id { get; set; }
        public int ReferrerId { get; set; }
        public int Rank { get; set; }
        public Kind KindText { get; set; }
        public Address Address { get; set; } = null!;
        public Address? Home { get; set; }
    }

    public class Address
    {
        public string Country { get; set; } = "";
        public string City { get; set; } = "";
        public Kind Kind { get; set; }
        public Kind KindText { get; set; }
        public DateTime Since { get; set; }
        public Geo Geo { get; set; } = null!;
    }

    public class Geo
    {
        public int Zone { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
        public int? AgentId { get; set; }
        public int Total { get; set; }
        public bool Paid { get; set; }
        public Customer Customer { get; set; } = null!;
        public Customer? Agent { get; set; }
    }

    private sealed class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection("ownedKeyCustomers");
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.KindText).HasConversion<string>();
                b.OwnsOne(c => c.Address, a =>
                {
                    a.Property(x => x.KindText).HasConversion<string>();
                    a.OwnsOne(x => x.Geo);
                });
                b.OwnsOne(c => c.Home, a => a.OwnsOne(x => x.Geo));
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection("ownedKeyOrders");
                b.Property(o => o.Id).ValueGeneratedNever();
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
                b.HasOne(o => o.Agent).WithMany().HasForeignKey(o => o.AgentId);
            });
        }
    }
}
