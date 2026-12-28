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
/// A <c>Distinct</c> over whole entities after an operator that read a required reference (#439). The pipeline has removed the joined document by then, so
/// the shaper must not take a row without it for one whose reference isn't there. Each result is compared with the same query over objects.
/// </summary>
public class DistinctAfterRequiredReferenceTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Order>, IQueryable<Customer>, IQueryable<Order>>> Shapes = new()
    {
        ["filter"] = (o, _) => o.Where(x => x.Customer.Name == "a").Distinct(),
        ["sort"] = (o, _) => o.OrderBy(x => x.Customer.Name).Distinct(),
        ["filter and paging"] = (o, _) => o.Where(x => x.Customer.Name == "a").OrderBy(x => x.Id).Take(2).Distinct(),
        ["join"] = (o, c) => o.Join(c, x => x.CustomerId, x => x.Id, (x, y) => new { x, y }).Select(x => x.x).Distinct(),
        ["paging afterwards"] = (o, _) => o.Where(x => x.Customer.Name == "a").Distinct().OrderBy(x => x.Id).Skip(1).Take(1),
        ["filter afterwards"] = (o, _) => o.Where(x => x.Customer.Name == "a").Distinct().Where(x => x.Total > 1),
        ["two references"] = (o, _) => o.Where(x => x.Customer.Name == "a" && x.Store.Name == "s").Distinct(),
        ["reference of a reference"] = (o, _) => o.Where(x => x.Customer.Region.Name == "r").Distinct(),
        ["Include"] = (o, _) => o.Include(x => x.Customer).Distinct(),
        ["no Distinct"] = (o, _) => o.Where(x => x.Customer.Name == "a"),
    };

    public static TheoryData<string, bool, MongoQueryProvider> Cases
    {
        get
        {
            var cases = new TheoryData<string, bool, MongoQueryProvider>();
            foreach (var shape in Shapes.Keys)
            {
                cases.Add(shape, false, MongoQueryProvider.NativeOnly);
                cases.Add(shape, true, MongoQueryProvider.NativeOnly);
                cases.Add(shape, false, MongoQueryProvider.Native);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void The_rows_are_those_of_the_query_over_objects(string shape, bool tracked, MongoQueryProvider provider)
    {
        var name = Guid.NewGuid().ToString("N");
        Region region = new() { Id = 1, Name = "r" };
        Customer a = new() { Id = 1, Name = "a", Region = region }, b = new() { Id = 2, Name = "b", Region = region };
        Store store = new() { Id = 1, Name = "s" };
        List<Order> orders =
        [
            new() { Id = 1, Total = 1, Customer = a, CustomerId = 1, Store = store }, new() { Id = 2, Total = 2, Customer = a, CustomerId = 1, Store = store },
            new() { Id = 3, Total = 3, Customer = b, CustomerId = 2, Store = store }, new() { Id = 4, Total = 1, Customer = a, CustomerId = 1, Store = store }
        ];
        using (var seed = new Db(database, name, provider))
        {
            seed.AddRange(orders);
            seed.SaveChanges();
        }

        using var db = new Db(database, name, provider);
        db.ChangeTracker.QueryTrackingBehavior = tracked ? QueryTrackingBehavior.TrackAll : QueryTrackingBehavior.NoTracking;

        var actual = Shapes[shape](db.Orders, db.Customers).ToList();

        var expected = Shapes[shape](orders.AsQueryable(), new[] { a, b }.AsQueryable()).AsEnumerable().Select(o => (o.Id, o.Total)).ToList();
        Assert.NotEmpty(expected);
        Assert.Equal(expected.Order(), actual.Select(o => (o.Id, o.Total)).Order());
        Assert.Equal(tracked, db.ChangeTracker.Entries<Order>().Any());
        if (shape == "Include")
        {
            Assert.All(actual, o => Assert.NotNull(o.Customer));
        }
    }

    public class Order
    {
        public int Id { get; set; }
        public int Total { get; set; }
        public int CustomerId { get; set; }
        public Customer Customer { get; set; } = null!;
        public int StoreId { get; set; }
        public Store Store { get; set; } = null!;
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int RegionId { get; set; }
        public Region Region { get; set; } = null!;
    }

    public class Region
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Store
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class Db(TemporaryDatabaseFixture fixture, string name, MongoQueryProvider provider) : DbContext
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;
        public DbSet<Region> Regions { get; set; } = null!;
        public DbSet<Store> Stores { get; set; } = null!;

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
            modelBuilder.Entity<Region>().ToCollection(name + "r").Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<Store>().ToCollection(name + "s").Property(x => x.Id).ValueGeneratedNever();
        }
    }
}
