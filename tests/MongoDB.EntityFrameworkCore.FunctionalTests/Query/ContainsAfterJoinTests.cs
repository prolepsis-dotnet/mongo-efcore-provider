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
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Contains</c> over one value of the rows of a join: <c>Orders.Select(o => o.Customer.Name).Contains("Ann")</c>. The value can be one of any of the joined
/// entities, and the joins can leave out rows, so it has to be looked for after them, and after paging. The entities share the names of their members.
/// </summary>
public class ContainsAfterJoinTests(ContainsAfterJoinTests.Fixture fixture) : IClassFixture<ContainsAfterJoinTests.Fixture>
{
    // Queries that return a customer, or none.
    private static readonly Dictionary<string, Func<Source, IQueryable<Customer?>>> Customers = new()
    {
        ["reference"] = s => s.Orders.Select(o => o.Customer),
        ["reference, filtered by the order"] = s => s.Orders.Where(o => o.Rank > 1).Select(o => o.Customer),
        ["reference, filtered by it"] = s => s.Orders.Where(o => o.Customer != null && o.Customer.Rank > 1).Select(o => o.Customer),
        ["reference, paged"] = s => s.Orders.OrderBy(o => o.Id).Take(2).Select(o => o.Customer),
        ["reference, then paged"] = s => s.Orders.OrderBy(o => o.Id).Select(o => o.Customer).Take(2),
        ["reference, skipped"] = s => s.Orders.OrderBy(o => o.Id).Skip(2).Select(o => o.Customer),
        ["required reference"] = s => s.Orders.Select(o => o.Payer),
        ["required reference, paged"] = s => s.Orders.OrderByDescending(o => o.Id).Take(2).Select(o => o.Payer),
        ["join"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => c),
        ["join on a key that can be missing"] = s => s.Orders.Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => c),
        ["join, sorted and paged"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => c).OrderBy(c => c.Id).Take(2),
        ["join, filtered"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => new { o, c }).Where(r => r.o.Rank < r.c.Rank).Select(r => r.c),
        ["two joins"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => o).Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => c),
        ["left join"] = s => from o in s.Orders join c in s.Customers on o.CustomerId equals (int?)c.Id into cs from c in cs.DefaultIfEmpty() select c,
        ["left join, filtered"] = s => from o in s.Orders join c in s.Customers on o.CustomerId equals (int?)c.Id into cs from c in cs.DefaultIfEmpty() where o.Rank > 1 select c,
        ["reference of a joined entity"] = s => s.Orders.Select(o => o.Payer.Sponsor)
    };

    // Queries that return an order, after joins that leave out or repeat some.
    private static readonly Dictionary<string, Func<Source, IQueryable<Order>>> Orders = new()
    {
        ["join"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => o),
        ["join on a key that can be missing"] = s => s.Orders.Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o),
        ["join, sorted and paged"] = s => s.Orders.Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o).OrderBy(o => o.Id).Take(2),
        ["join, skipped"] = s => s.Orders.Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o).OrderBy(o => o.Id).Skip(1),
        ["paged, joined"] = s => s.Orders.OrderBy(o => o.Id).Take(3).Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o),
        ["join that repeats"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.SponsorId, (o, c) => o).OrderBy(o => o.Id).Take(2),
        ["filtered by a reference"] = s => s.Orders.Where(o => o.Payer.Rank > 1),
        ["filtered by a reference, paged"] = s => s.Orders.Where(o => o.Payer.Rank > 1).OrderBy(o => o.Id).Take(1),
        ["sorted by a reference, paged"] = s => s.Orders.OrderBy(o => o.Payer.Name).ThenBy(o => o.Id).Take(2),
        ["left join"] = s => from o in s.Orders join c in s.Customers on o.CustomerId equals (int?)c.Id into cs from c in cs.DefaultIfEmpty() select o,
        ["two joins"] = s => s.Orders.Join(s.Customers, o => o.PayerId, c => c.Id, (o, c) => o).Join(s.Customers, o => o.CustomerId, c => (int?)c.Id, (o, c) => o)
    };

    // A customer that is not there throws in LINQ to objects, so the second query says what EF Core's null propagation gives.
    private static readonly Dictionary<string, (Func<IQueryable<Customer?>, bool> Query, Func<IEnumerable<Customer?>, bool> Objects)> CustomerValues = new()
    {
        ["text"] = (q => q.Select(c => c!.Name).Contains("Ann"), q => q.Any(c => c?.Name == "Ann")),
        ["text of another"] = (q => q.Select(c => c!.Name).Contains("Bob"), q => q.Any(c => c?.Name == "Bob")),
        ["text of an order"] = (q => q.Select(c => c!.Name).Contains("o1"), q => q.Any(c => c?.Name == "o1")),
        ["captured text"] = (q => q.Select(c => c!.Name).Contains(Wanted), q => q.Any(c => c?.Name == Wanted)),
        ["null"] = (q => q.Select(c => c!.Nick).Contains(null), q => q.Any(c => c?.Nick == null)),
        ["captured null"] = (q => q.Select(c => c!.Nick).Contains(Nothing), q => q.Any(c => c?.Nick == null)),
        ["nullable text"] = (q => q.Select(c => c!.Nick).Contains("Cy"), q => q.Any(c => c?.Nick == "Cy")),
        ["number"] = (q => q.Select(c => c!.Rank).Contains(3), q => q.Any(c => c?.Rank == 3)),
        ["number, the default"] = (q => q.Select(c => c!.Rank).Contains(0), q => q.Any(c => c?.Rank == 0)),
        ["nullable number"] = (q => q.Select(c => c!.Score).Contains(7), q => q.Any(c => c?.Score == 7)),
        ["nullable number, null"] = (q => q.Select(c => c!.Score).Contains(null), q => q.Any(c => c?.Score == null)),
        ["key"] = (q => q.Select(c => c!.Id).Contains(2), q => q.Any(c => c?.Id == 2)),
        ["bool"] = (q => q.Select(c => c!.Vip).Contains(true), q => q.Any(c => c?.Vip == true)),
        ["bool, false"] = (q => q.Select(c => c!.Vip).Contains(false), q => q.Any(c => c?.Vip == false)),
        ["converted"] = (q => q.Select(c => c!.Level).Contains(Level.High), q => q.Any(c => c?.Level == Level.High)),
        ["converted, captured"] = (q => q.Select(c => c!.Level).Contains(WantedLevel), q => q.Any(c => c?.Level == WantedLevel)),
        ["date"] = (q => q.Select(c => c!.Joined).Contains(new DateTime(2024, 2, 1, 0, 0, 0, DateTimeKind.Utc)), q => q.Any(c => c?.Joined == new DateTime(2024, 2, 1))),
        ["owned"] = (q => q.Select(c => c!.Home!.City).Contains("Oslo"), q => q.Any(c => c?.Home?.City == "Oslo")),
        ["owned, null"] = (q => q.Select(c => c!.Home!.City).Contains(null), q => q.Any(c => c?.Home?.City == null)),
        ["computed text"] = (q => q.Select(c => c!.Name + "!").Contains("Ann!"), q => q.Any(c => c?.Name + "!" == "Ann!")),
        ["computed number"] = (q => q.Select(c => c!.Rank * 2).Contains(6), q => q.Any(c => c?.Rank * 2 == 6)),
        ["Distinct"] = (q => q.Select(c => c!.Name).Distinct().Contains("Ann"), q => q.Any(c => c?.Name == "Ann")),
        ["Distinct, null"] = (q => q.Select(c => c!.Nick).Distinct().Contains(null), q => q.Any(c => c?.Nick == null))
    };

    private static readonly Dictionary<string, Func<IQueryable<Order>, bool>> OrderValues = new()
    {
        ["text"] = q => q.Select(o => o.Name).Contains("o1"),
        ["text of the last"] = q => q.Select(o => o.Name).Contains("o4"),
        ["text of a customer"] = q => q.Select(o => o.Name).Contains("Ann"),
        ["captured text"] = q => q.Select(o => o.Name).Contains(WantedOrder),
        ["nullable text"] = q => q.Select(o => o.Coupon).Contains("SAVE"),
        ["null"] = q => q.Select(o => o.Coupon).Contains(null),
        ["captured null"] = q => q.Select(o => o.Coupon).Contains(Nothing),
        ["number"] = q => q.Select(o => o.Rank).Contains(2),
        ["foreign key, null"] = q => q.Select(o => o.CustomerId).Contains(null),
        ["key"] = q => q.Select(o => o.Id).Contains(3),
        ["converted"] = q => q.Select(o => o.Level).Contains(Level.High),
        ["computed"] = q => q.Select(o => o.Rank + 1).Contains(3),
        ["Distinct"] = q => q.Select(o => o.Coupon).Distinct().Contains("SAVE"),
        ["values paged"] = q => q.OrderBy(o => o.Id).Select(o => o.Name).Take(1).Contains("o2")
    };

    private static readonly string Wanted = "Cid";
    private static readonly string WantedOrder = "o2";
    private static readonly string? Nothing = null;
    private static readonly Level WantedLevel = Level.High;

    public static TheoryData<string> CustomerNames => new(Customers.Keys);
    public static TheoryData<string> OrderNames => new(Orders.Keys);

    [Theory]
    [MemberData(nameof(CustomerNames))]
    public void Finds_a_value_of_the_joined_entity(string rows)
        => Check(
            CustomerValues.Select(value => (value.Key, (Func<Source, bool>)(s => value.Value.Query(Customers[rows](s))),
                value.Value.Objects(Customers[rows](Fixture.Objects).AsEnumerable()))));

    [Theory]
    [MemberData(nameof(OrderNames))]
    public void Finds_a_value_of_the_first_entity(string rows)
        => Check(OrderValues.Select(value => (value.Key, (Func<Source, bool>)(s => value.Value(Orders[rows](s))), value.Value(Orders[rows](Fixture.Objects)))));

    private void Check(IEnumerable<(string Name, Func<Source, bool> Query, bool Expected)> queries)
    {
        List<string> wrong = [];
        foreach (var (name, query, expected) in queries)
        {
            using var db = fixture.Create(MongoQueryProvider.NativeOnly);
            try
            {
                if (query(new(db.Set<Order>(), db.Set<Customer>())) != expected)
                    wrong.Add($"{name}: not {expected}");
            }
            catch (Exception e)
            {
                wrong.Add($"{name}: {e.GetType().Name}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    public record Source(IQueryable<Order> Orders, IQueryable<Customer> Customers);

    public enum Level { Low, High }

    public class Order
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string? Coupon { get; set; }
        public int Rank { get; set; }
        public Level Level { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public int PayerId { get; set; }
        public Customer Payer { get; set; } = null!;
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string? Nick { get; set; }
        public int Rank { get; set; }
        public int? Score { get; set; }
        public bool Vip { get; set; }
        public Level Level { get; set; }
        public DateTime Joined { get; set; }
        public Home? Home { get; set; }
        public int? SponsorId { get; set; }
        public Customer? Sponsor { get; set; }
    }

    public class Home
    {
        public string? City { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.Level).HasConversion<string>();
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
                b.HasOne(o => o.Payer).WithMany().HasForeignKey(o => o.PayerId).IsRequired();
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.Name).HasElementName("n");
                b.Property(c => c.Level).HasConversion<string>();
                b.HasOne(c => c.Sponsor).WithMany().HasForeignKey(c => c.SponsorId);
                b.OwnsOne(c => c.Home);
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static Source Objects
        {
            get
            {
                DateTime Day(int month) => new(2024, month, 1, 0, 0, 0, DateTimeKind.Utc);
                var ann = new Customer { Id = 1, Name = "Ann", Rank = 3, Score = 7, Vip = true, Level = Level.High, Joined = Day(1), Home = new() { City = "Oslo" } };
                var bob = new Customer { Id = 2, Name = "Bob", Nick = "B", Rank = 1, Joined = Day(2), Home = new(), SponsorId = 1, Sponsor = ann };
                var cid = new Customer { Id = 3, Name = "Cid", Nick = "Cy", Rank = 2, Score = 0, Level = Level.High, Joined = Day(3), SponsorId = 2, Sponsor = bob };
                var dee = new Customer { Id = 4, Name = "Dee", Nick = "D", Joined = Day(4), SponsorId = 2, Sponsor = bob };
                Order[] orders =
                [
                    new() { Id = 1, Name = "o1", Rank = 1, PayerId = 2, Payer = bob },
                    new() { Id = 2, Name = "o2", Coupon = "SAVE", Rank = 2, Level = Level.High, CustomerId = 3, Customer = cid, PayerId = 1, Payer = ann },
                    new() { Id = 3, Name = "o3", Coupon = "X", Rank = 5, CustomerId = 2, Customer = bob, PayerId = 2, Payer = bob },
                    new() { Id = 4, Name = "o4", Coupon = "Y", CustomerId = 1, Customer = ann, PayerId = 3, Payer = cid }
                ];
                return new(orders.AsQueryable(), new[] { ann, bob, cid, dee }.AsQueryable());
            }
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create(MongoQueryProvider.NativeOnly);
            var objects = Objects;
            db.AddRange(objects.Customers);
            db.AddRange(objects.Orders);
            await db.SaveChangesAsync();
        }

        public Db Create(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder<Db>().UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
