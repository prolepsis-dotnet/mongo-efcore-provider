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
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Equals(x, null)</c> with a literal null gives the rows of <c>x == null</c> (#629). Where a reference is missing, LINQ to objects would throw, so the rows that are
/// expected are written with <c>?.</c>.
/// </summary>
public class EqualsNullTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, (Func<IQueryable<Order>, IQueryable<Order>> Query, Func<Order, bool> Expected)> Filters = new()
    {
        ["text"] = (q => q.Where(o => Equals(o.Name, null)), o => o.Name == null),
        ["text, null first"] = (q => q.Where(o => Equals(null, o.Name)), o => o.Name == null),
        ["text, negated"] = (q => q.Where(o => !Equals(o.Name, null)), o => o.Name != null),
        ["text, compared with false"] = (q => q.Where(o => Equals(o.Name, null) == false), o => o.Name != null),
        ["typed null"] = (q => q.Where(o => Equals(o.Name, (string?)null)), o => o.Name == null),
        ["int"] = (q => q.Where(o => Equals(o.Score, null)), o => o.Score == null),
        ["date"] = (q => q.Where(o => Equals(o.Sent, null)), o => o.Sent == null),
        ["enum stored as text"] = (q => q.Where(o => Equals(o.Level, null)), o => o.Level == null),
        ["list"] = (q => q.Where(o => Equals(o.Tags, null)), o => o.Tags == null),
        ["bytes"] = (q => q.Where(o => Equals(o.Bytes, null)), o => o.Bytes == null),
        ["a value that is never null"] = (q => q.Where(o => Equals(o.Rank, null)), _ => false),
        ["a value that is never null, negated"] = (q => q.Where(o => !Equals(o.Rank, null)), _ => true),
        ["computed"] = (q => q.Where(o => Equals(o.Score + 1, null)), o => o.Score == null),
        ["conditional"] = (q => q.Where(o => Equals(o.Rank > 1 ? o.Name : null, null)), o => o.Rank <= 1 || o.Name == null),
        ["owned object"] = (q => q.Where(o => Equals(o.Home, null)), o => o.Home == null),
        ["owned object, negated"] = (q => q.Where(o => !Equals(o.Home, null)), o => o.Home != null),
        ["member of an owned object"] = (q => q.Where(o => Equals(o.Home!.City, null)), o => o.Home?.City == null),
        ["number of an owned object"] = (q => q.Where(o => Equals(o.Home!.No, null)), o => o.Home == null),
        ["member of an element"] = (q => q.Where(o => o.Lines.Any(l => Equals(l.Sku, null))), o => o.Lines.Any(l => l.Sku == null)),
        ["member of every element"] = (q => q.Where(o => o.Lines.All(l => !Equals(l.Sku, null))), o => o.Lines.All(l => l.Sku != null)),
        ["reference"] = (q => q.Where(o => Equals(o.Customer, null)), o => o.Customer == null),
        ["reference, negated"] = (q => q.Where(o => !Equals(o.Customer, null)), o => o.Customer != null),
        ["member of a reference"] = (q => q.Where(o => Equals(o.Customer!.Name, null)), o => o.Customer?.Name == null),
        ["number of a reference"] = (q => q.Where(o => Equals(o.Customer!.Rank, null)), o => o.Customer == null),
        ["reference of a reference"] = (q => q.Where(o => Equals(o.Customer!.Sponsor, null)), o => o.Customer?.Sponsor == null),
        ["cast entity"] = (q => q.Where(o => Equals(o as BigOrder, null)), o => o is not BigOrder),
        ["entity"] = (q => q.Where(o => Equals(o, null)), _ => false),
        ["EF.Property"] = (q => q.Where(o => Equals(EF.Property<string>(o, "Name"), null)), o => o.Name == null),
        ["with another condition"] = (q => q.Where(o => o.Rank > 1 && !(Equals(o.Name, null) || Equals(o.Score, null))), o => o.Rank > 1 && o.Name != null && o.Score != null)
    };

    public static TheoryData<string> FilterNames => new(Filters.Keys);

    [Theory]
    [MemberData(nameof(FilterNames))]
    public void Filter(string name)
    {
        using var db = CreateContext();

        Assert.Equal(
            Orders().Where(Filters[name].Expected).Select(o => o.Id),
            Filters[name].Query(db.Orders.AsNoTracking()).OrderBy(o => o.Id).Select(o => o.Id).ToList());
    }

    [Fact]
    public void Other_operators()
    {
        using var db = CreateContext();
        var (orders, memory) = (db.Orders.AsNoTracking(), Orders());

        Assert.Equal(memory.Count(o => o.Name == null), orders.Count(o => Equals(o.Name, null)));
        Assert.False(orders.All(o => Equals(o.Name, null)));
        Assert.Equal(
            memory.OrderBy(o => o.Name == null).ThenBy(o => o.Id).Select(o => o.Id),
            orders.OrderBy(o => Equals(o.Name, null)).ThenBy(o => o.Id).Select(o => o.Id).ToList());
        Assert.Equal(
            memory.OrderBy(o => o.Id).Select(o => (o.Name == null, o.Customer == null)),
            orders.OrderBy(o => o.Id).Select(o => new { A = Equals(o.Name, null), B = Equals(o.Customer, null) }).ToList().Select(r => (r.A, r.B)));
        Assert.Equal(
            memory.Count(o => o.Name == null),
            orders.GroupBy(o => o.Name).Where(g => Equals(g.Key, null)).Select(g => g.Count()).Single());
        Assert.Equal(
            memory.Count(o => o.Name == null),
            orders.GroupBy(o => Equals(o.Name, null)).Where(g => g.Key).Select(g => g.Count()).Single());
        Assert.Equal(
            memory.Where(o => o.Name == null).Select(o => o.Id).Order(),
            orders.Select(o => new { o.Id, o.Name }).Distinct().Where(r => Equals(r.Name, null)).Select(r => r.Id).ToList().Order());
    }

    [Fact]
    public void In_a_related_collection()
    {
        using var db = CreateContext();
        var customers = Orders().Select(o => o.Customer).OfType<Customer>().Distinct().OrderBy(c => c.Id).ToList();

        Assert.Equal(
            customers.Where(c => c.Orders.Any(o => o.Name == null)).Select(c => c.Id),
            db.Customers.Where(c => c.Orders.Any(o => Equals(o.Name, null))).OrderBy(c => c.Id).Select(c => c.Id).ToList());
        Assert.Equal(
            customers.Select(c => c.Orders.Count(o => o.Name != null)),
            db.Customers.OrderBy(c => c.Id).Select(c => c.Orders.Count(o => !Equals(o.Name, null))).ToList());
    }

    [Fact]
    public void Of_captured_values()
    {
        using var db = CreateContext();
        string? none = null;
        var some = "a";

        Assert.Equal(Orders().Count, db.Orders.Count(o => Equals(none, null)));
        Assert.Equal(0, db.Orders.Count(o => Equals(some, null)));
        Assert.Equal(Orders().Count, db.Orders.Count(o => Equals(null, null)));
    }

    [Fact]
    public void In_a_query_filter()
    {
        using var db = CreateContext();

        Assert.Equal([1], db.Parts.Select(p => p.Id).ToList());
    }

#if !EF8
    [Fact]
    public void ExecuteUpdate_and_ExecuteDelete()
    {
        using var db = CreateContext("Bulk");

        Assert.Equal(Orders().Count(o => o.Name == null), db.Orders.Where(o => Equals(o.Name, null)).ExecuteUpdate(s => s.SetProperty(o => o.Rank, 99)));
        Assert.Equal(
            Orders().Where(o => o.Name == null).Select(o => o.Id),
            db.Orders.Where(o => o.Rank == 99).OrderBy(o => o.Id).Select(o => o.Id).ToList());
        Assert.Equal(Orders().Count(o => o.Score != null), db.Orders.Where(o => !Equals(o.Score, null)).ExecuteDelete());
        Assert.Equal(
            Orders().Where(o => o.Score == null).Select(o => o.Id),
            db.Orders.OrderBy(o => o.Id).Select(o => o.Id).ToList());
    }
#endif

    private static List<Order> Orders()
    {
        var boss = new Customer { Id = 1, Name = "boss", Rank = 1 };
        var ann = new Customer { Id = 2, Name = "ann", Rank = 2, Sponsor = boss, SponsorId = 1 };
        var unnamed = new Customer { Id = 3 };
        List<Order> orders =
        [
            new() { Id = 1, Name = "a", Rank = 1, Score = 1, Sent = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), Level = Level.High, Tags = ["x"], Bytes = [1], Home = new() { City = "c", No = 1 }, Lines = [new() { Sku = "s" }], Customer = ann },
            new() { Id = 2, Rank = 2, Customer = boss, Home = new() { No = 2 }, Lines = [new(), new() { Sku = "s" }] },
            new BigOrder { Id = 3, Name = "b", Rank = 3, Tags = [null], Bytes = [], Customer = unnamed },
            new BigOrder { Id = 4, Score = 4, Rank = 4, Tags = [] },
            new() { Id = 5, Name = "", Rank = 5, Score = 0, Level = Level.Low, Customer = ann }
        ];

        foreach (var order in orders)
        {
            order.CustomerId = order.Customer?.Id;
            order.Customer?.Orders.Add(order);
        }

        return orders;
    }

    private Context CreateContext(string collection = "")
    {
        var db = new Context(new DbContextOptionsBuilder<Context>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(x => x.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options, "equalsNull" + collection);
        if (!db.Orders.Any())
        {
            db.AddRange(Orders());
            db.AddRange(new Part { Id = 1 }, new Part { Id = 2, Deleted = "yes" });
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        return db;
    }

    public enum Level { Low, High }

    public class Order
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Rank { get; set; }
        public int? Score { get; set; }
        public DateTime? Sent { get; set; }
        public Level? Level { get; set; }
        public List<string?>? Tags { get; set; }
        public byte[]? Bytes { get; set; }
        public Home? Home { get; set; }
        public List<Line> Lines { get; set; } = [];
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
    }

    public class BigOrder : Order;

    public class Home
    {
        public string? City { get; set; }
        public int No { get; set; }
    }

    public class Line
    {
        public string? Sku { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Rank { get; set; }
        public int? SponsorId { get; set; }
        public Customer? Sponsor { get; set; }
        public List<Order> Orders { get; set; } = [];
    }

    public class Part
    {
        public int Id { get; set; }
        public string? Deleted { get; set; }
    }

    private class Context(DbContextOptions options, string collection) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();
        public DbSet<Customer> Customers => Set<Customer>();
        public DbSet<Part> Parts => Set<Part>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection(collection + "Orders");
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.Level).HasConversion<string>();
                b.OwnsOne(o => o.Home);
                b.OwnsMany(o => o.Lines);
                b.HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<BigOrder>();
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection(collection + "Customers");
                b.Property(c => c.Id).ValueGeneratedNever();
                b.HasOne(c => c.Sponsor).WithMany().HasForeignKey(c => c.SponsorId);
            });
            modelBuilder.Entity<Part>(b =>
            {
                b.ToCollection(collection + "Parts");
                b.Property(p => p.Id).ValueGeneratedNever();
                b.HasQueryFilter(p => Equals(p.Deleted, null));
            });
        }
    }
}
