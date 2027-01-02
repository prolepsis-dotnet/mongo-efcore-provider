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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A filter or an order by a collection navigation, and then a <c>SelectMany</c> over an owned collection (#682).
/// </summary>
public class CollectionFilterBeforeSelectManyTests(CollectionFilterBeforeSelectManyTests.Fixture fixture)
    : IClassFixture<CollectionFilterBeforeSelectManyTests.Fixture>
{
    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public List<Order> Orders { get; set; } = [];
        public List<Address> Addresses { get; set; } = [];
    }

    public class Order
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
        public int Rank { get; set; }
    }

    public class Address
    {
        public string City { get; set; } = "";
        public int Number { get; set; }
    }

    [Fact]
    public void A_filter()
    {
        Check(q => q.Where(c => c.Orders.Count > 1).SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
        Check(q => q.Where(c => c.Orders.Count == 0).SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
        Check(q => q.Where(c => c.Orders.Any(o => o.Rank == 5)).SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
        Check(q => q.Where(c => !c.Orders.Any()).SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
        Check(q => q.Where(c => c.Orders.Sum(o => o.Rank) > 5).SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
        Check(q => q.Where(c => c.Name != "b" && c.Orders.Count > 0).SelectMany(c => c.Addresses.Where(a => a.Number > 1), (c, a) => c.Name + " " + a.City));
        Check(q => q.Where(c => c.Orders.Count > 1).Where(c => c.Name == "a").SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
    }

    [Fact]
    public void Operators_after_it()
    {
        Check(q => q.Where(c => c.Orders.Count > 0).SelectMany(c => c.Addresses, (c, a) => new { c.Name, a.City, a.Number }).Where(r => r.Number > 1).Select(r => r.Name + " " + r.City));
        Check(q => q.Where(c => c.Orders.Count > 0).SelectMany(c => c.Addresses, (c, a) => new { c.Name, a.City, a.Number })
            .OrderByDescending(r => r.Number).ThenBy(r => r.City).Take(2).Select(r => r.Name + " " + r.City), isOrdered: true);
        Check(q => q.Where(c => c.Orders.Count > 0).SelectMany(c => c.Addresses, (c, a) => a.City).Distinct());

        using var db = fixture.CreateContext();
        Assert.Equal(3, db.Customers.Where(c => c.Orders.Count > 0).SelectMany(c => c.Addresses, (c, a) => a.Number).Count());
        Assert.Equal(
            ["Bonn 1", "Oslo 2"],
            db.Customers.Where(c => c.Orders.Count > 0).SelectMany(c => c.Addresses, (c, a) => new { a.City }).GroupBy(r => r.City)
                .Select(g => g.Key + " " + g.Count()).ToList().Order());
    }

    [Fact]
    public void An_order_and_a_page()
    {
        Check(q => q.OrderBy(c => c.Orders.Count).ThenBy(c => c.Id).SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
        Check(q => q.OrderByDescending(c => c.Orders.Count).Take(1).SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
        Check(q => q.Where(c => c.Orders.Count > 0).OrderBy(c => c.Id).Skip(1).Take(1).SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
        Check(q => q.OrderBy(c => c.Id).Take(2).Where(c => c.Orders.Count > 1).SelectMany(c => c.Addresses, (c, a) => c.Name + " " + a.City));
    }

    // They have a $lookup too.
    [Fact]
    public void A_collection_navigation_stays_refused()
    {
        using var db = fixture.CreateContext();
        var exception = Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Customers.Where(c => c.Orders.Count > 1).SelectMany(c => c.Orders, (c, o) => new { c.Name, o.Rank }).ToList());
        Assert.Contains("can't be combined with a SelectMany over a collection navigation", exception.Message);
        // The join would read its $lookup twice after the page.
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => (from c in db.Customers.OrderBy(c => c.Orders.Count).Take(2)
                   from a in c.Addresses
                   join o in db.Orders on a.Number equals o.Id into orders
                   from o in orders.DefaultIfEmpty()
                   select new { c.Name, a.City, Rank = (int?)o.Rank }).ToList());
    }

    private void Check(Func<IQueryable<Customer>, IQueryable<string>> query, bool isOrdered = false)
    {
        using var db = fixture.CreateContext();
        var expected = query(db.Customers.AsNoTracking().Include(c => c.Orders).ToList().AsQueryable()).ToList();
        var actual = query(db.Customers).ToList();
        if (!isOrdered)
        {
            expected.Sort(StringComparer.Ordinal);
            actual.Sort(StringComparer.Ordinal);
        }

        Assert.Equal(expected, actual);
    }

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Customer> Customers => Set<Customer>();
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection("customers").HasMany(c => c.Orders).WithOne().HasForeignKey(o => o.CustomerId);
                b.OwnsMany(c => c.Addresses);
            });
            modelBuilder.Entity<Order>().ToCollection("orders");
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            Insert("customers",
                "{ _id: 1, Name: 'a', Addresses: [{ City: 'Oslo', Number: 1 }, { City: 'Bonn', Number: 2 }] }",
                "{ _id: 2, Name: 'b', Addresses: [{ City: 'Oslo', Number: 3 }] }",
                "{ _id: 3, Name: 'c', Addresses: [{ City: 'Rome', Number: 4 }] }",
                "{ _id: 4, Name: 'd', Addresses: [] }");
            Insert("orders",
                "{ _id: 1, CustomerId: 1, Rank: 5 }", "{ _id: 2, CustomerId: 1, Rank: 1 }", "{ _id: 3, CustomerId: 2, Rank: 2 }",
                "{ _id: 4, CustomerId: 4, Rank: 5 }", "{ _id: 5, CustomerId: 4, Rank: 5 }");
        }

        private void Insert(string collection, params string[] documents)
            => MongoDatabase.GetCollection<BsonDocument>(collection).InsertMany(documents.Select(BsonDocument.Parse));

        public Context CreateContext()
            => new(new DbContextOptionsBuilder()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName).Options);
    }
}
