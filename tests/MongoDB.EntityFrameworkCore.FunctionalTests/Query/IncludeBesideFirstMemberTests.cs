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

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// An included collection beside a member of its first element. The second has a <c>$lookup</c> that gives one document, which the collection can't be read from.
/// </summary>
public class IncludeBesideFirstMemberTests(IncludeBesideFirstMemberTests.Fixture fixture) : IClassFixture<IncludeBesideFirstMemberTests.Fixture>
{
    public class Customer
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public List<Sale> Sales { get; set; } = [];
        public List<Gift> Gifts { get; set; } = [];
    }

    public class Parcel
    {
        public int Id { get; set; }
        public int? CustomerId { get; set; }
        public int Total { get; set; }
    }

    public class Gift : Parcel
    {
        public string? Card { get; set; }
    }

    public class Sale
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
        public int Total { get; set; }
        public string? Tag { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public int Id { get; set; }
        public int SaleId { get; set; }
    }

    // Customer 1 has the sales 1 (nine) and 2 (five), customer 2 has sale 3, and customer 3 none.
    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public void Every_element_is_included(QueryTrackingBehavior tracking)
    {
        using var db = fixture.CreateContext();
        var customers = db.Customers.AsTracking(tracking).OrderBy(c => c.Id);

        Assert.Equal(
            ["1: 1 2, five", "2: 3, one", "3: , "],
            customers.Include(c => c.Sales).Select(c => new { c, First = c.Sales.OrderBy(s => s.Total).FirstOrDefault()!.Tag }).ToList()
                .Select(r => $"{Describe(r.c)}, {r.First}"));
        Assert.Equal(
            ["five, 1: 1 2", "one, 2: 3", ", 3: "],
            customers.Include(c => c.Sales).Select(c => new { First = c.Sales.OrderBy(s => s.Total).FirstOrDefault()!.Tag, c }).ToList()
                .Select(r => $"{r.First}, {Describe(r.c)}"));
        // Two members, and a condition on the element.
        Assert.Equal(
            ["1: 1 2, nine, ", "2: 3, one, one", "3: , , "],
            customers.Include(c => c.Sales).Select(c => new
                {
                    c,
                    Last = c.Sales.OrderByDescending(s => s.Total).FirstOrDefault()!.Tag,
                    Small = c.Sales.Where(s => s.Total < 3).OrderBy(s => s.Total).FirstOrDefault()!.Tag
                }).ToList()
                .Select(r => $"{Describe(r.c)}, {r.Last}, {r.Small}"));
        // A count reads the whole collection too.
        Assert.Equal(
            ["1: 1 2, five, 2", "2: 3, one, 1", "3: , , 0"],
            customers.Include(c => c.Sales).Select(c => new { c, First = c.Sales.OrderBy(s => s.Total).FirstOrDefault()!.Tag, c.Sales.Count }).ToList()
                .Select(r => $"{Describe(r.c)}, {r.First}, {r.Count}"));
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    public void An_include_with_more_in_it(QueryTrackingBehavior tracking)
    {
        using var db = fixture.CreateContext();
        var customers = db.Customers.AsTracking(tracking).OrderBy(c => c.Id);

        Assert.Equal(
            ["1: 1 2, five, 2", "2: 3, one, 0", "3: , , 0"],
            customers.Include(c => c.Sales).ThenInclude(s => s.Lines)
                .Select(c => new { c, First = c.Sales.OrderBy(s => s.Total).FirstOrDefault()!.Tag }).ToList()
                .Select(r => $"{Describe(r.c)}, {r.First}, {r.c.Sales.Sum(s => s.Lines.Count)}"));
        // A tracked sale would be in its customer's list.
        db.ChangeTracker.Clear();
        Assert.Equal(
            ["1: 1, five", "2: , one", "3: , "],
            customers.Include(c => c.Sales.Where(s => s.Total > 5))
                .Select(c => new { c, First = c.Sales.OrderBy(s => s.Total).FirstOrDefault()!.Tag }).ToList()
                .Select(r => $"{Describe(r.c)}, {r.First}"));
        db.ChangeTracker.Clear();
        Assert.Equal(
            ["1: 2, nine", "2: 3, one", "3: , "],
            customers.Include(c => c.Sales.OrderBy(s => s.Total).Take(1))
                .Select(c => new { c, Last = c.Sales.OrderByDescending(s => s.Total).FirstOrDefault()!.Tag }).ToList()
                .Select(r => $"{Describe(r.c)}, {r.Last}"));
    }

    // Two first elements and a plain read of the same collection, without an Include and with one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_first_members_and_the_whole_collection(bool include)
    {
        using var db = fixture.CreateContext();
        var customers = db.Customers.AsNoTracking();
        customers = (include ? customers.Include(c => c.Sales) : customers).OrderBy(c => c.Id);

        Assert.Equal(
            ["five, nine, 2", "one, one, 1", ", , 0"],
            customers.Select(c => new
                {
                    First = c.Sales.OrderBy(s => s.Total).FirstOrDefault()!.Tag,
                    Last = c.Sales.OrderByDescending(s => s.Total).FirstOrDefault()!.Tag,
                    Count = c.Sales.Count()
                }).ToList()
                .Select(r => $"{r.First}, {r.Last}, {r.Count}"));
        Assert.Equal(
            ["five, nine, 1 2", "one, one, 3", ", , "],
            customers.Select(c => new
                {
                    First = c.Sales.OrderBy(s => s.Total).FirstOrDefault()!.Tag,
                    Last = c.Sales.OrderByDescending(s => s.Total).FirstOrDefault()!.Tag,
                    All = c.Sales.ToList()
                }).ToList()
                .Select(r => $"{r.First}, {r.Last}, {string.Join(" ", r.All.Select(s => s.Id).Order())}"));
    }

    // Its lookup has a stage of its own, which narrows it to the type.
    [Fact]
    public void A_collection_of_a_derived_type()
    {
        using var db = fixture.CreateContext();

        Assert.Equal(
            ["1: 2, thanks", "2: , ", "3: , "],
            db.Customers.AsNoTracking().Include(c => c.Gifts).OrderBy(c => c.Id)
                .Select(c => new { c, First = c.Gifts.OrderBy(g => g.Total).FirstOrDefault()!.Card }).ToList()
                .Select(r => $"{r.c.Id}: {string.Join(" ", r.c.Gifts.Select(g => g.Id))}, {r.First}"));
    }

    private static string Describe(Customer customer)
        => $"{customer.Id}: {string.Join(" ", customer.Sales.Select(s => s.Id).Order())}";

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Customer> Customers => Set<Customer>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>().ToCollection("customers").HasMany(c => c.Sales).WithOne().HasForeignKey(s => s.CustomerId);
            modelBuilder.Entity<Sale>().ToCollection("sales").HasMany(s => s.Lines).WithOne().HasForeignKey(l => l.SaleId);
            modelBuilder.Entity<Line>().ToCollection("lines");
            modelBuilder.Entity<Parcel>().ToCollection("parcels");
            modelBuilder.Entity<Gift>();
            modelBuilder.Entity<Customer>().HasMany(c => c.Gifts).WithOne().HasForeignKey(g => g.CustomerId);
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            Insert("customers", "{ _id: 1, Name: 'a' }", "{ _id: 2, Name: 'b' }", "{ _id: 3, Name: 'c' }");
            Insert("sales",
                "{ _id: 1, CustomerId: 1, Total: 9, Tag: 'nine' }", "{ _id: 2, CustomerId: 1, Total: 5, Tag: 'five' }", "{ _id: 3, CustomerId: 2, Total: 1, Tag: 'one' }");
            Insert("parcels", "{ _id: 1, _t: 'Parcel', CustomerId: 1, Total: 1 }", "{ _id: 2, _t: 'Gift', CustomerId: 1, Total: 5, Card: 'thanks' }");
            Insert("lines", "{ _id: 1, SaleId: 1 }", "{ _id: 2, SaleId: 2 }");
        }

        private void Insert(string collection, params string[] documents)
            => MongoDatabase.GetCollection<BsonDocument>(collection).InsertMany(documents.Select(BsonDocument.Parse));

        public Context CreateContext()
            => new(new DbContextOptionsBuilder()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName).Options);
    }
}
