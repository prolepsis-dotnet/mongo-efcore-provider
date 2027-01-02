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
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

/// <summary>
/// A join that is declined registers no <c>$lookup</c>, and the collections included on its two sides are still bound. When both have the same
/// name, the refusal has to name its own cause, not that the two would be loaded into one field. A refusal needs no server.
/// </summary>
public class IncludeBesideUnregisteredJoinTests
{
    [Fact]
    public void Same_named_collections_of_the_root_and_of_a_filtered_reference()
        => AssertRefused(db => db.Orders.Include(o => o.Customer).ThenInclude(c => c!.Notes).Include(o => o.Notes));

    [Fact]
    public void Same_named_collections_of_the_root_and_of_a_filtered_reference_in_the_other_order()
        => AssertRefused(db => db.Orders.Include(o => o.Notes).Include(o => o.Customer).ThenInclude(c => c!.Notes));

    [Fact]
    public void Same_named_collections_of_both_sides_of_a_join_on_a_computed_key()
        => AssertRefused(db => db.Shops.Include(s => s.Notes)
            .Join(db.Orders.Include(o => o.Notes), s => s.Name.ToLower(), o => o.Code, (s, o) => new { s, o }));

    private static void AssertRefused<T>(Func<NotesContext, IQueryable<T>> query)
    {
        using var db = new NotesContext();
        var exception = Assert.Throws<NativeTranslationNotSupportedException>(() => query(db).ToList());
        Assert.DoesNotContain("into one field", exception.Message);
    }

    public class Note
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
    }

    public class CustomerNote
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
    }

    public class ShopNote
    {
        public int Id { get; set; }
        public int ShopId { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Tenant { get; set; } = "";
        public List<CustomerNote> Notes { get; set; } = [];
    }

    public class Shop
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public List<ShopNote> Notes { get; set; } = [];
    }

    public class Order
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public List<Note> Notes { get; set; } = [];
    }

    public class NotesContext : DbContext
    {
        public DbSet<Order> Orders => Set<Order>();
        public DbSet<Shop> Shops => Set<Shop>();

        // Without a set of its own a type is owned, and its collection has no $lookup.
        public DbSet<Customer> Customers => Set<Customer>();
        public DbSet<Note> OrderNotes => Set<Note>();
        public DbSet<CustomerNote> CustomerNotes => Set<CustomerNote>();
        public DbSet<ShopNote> ShopNotes => Set<ShopNote>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder.UseMongoDB("mongodb://localhost:1/?serverSelectionTimeoutMS=200", "UnitTests")
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Customer>().HasQueryFilter(c => c.Tenant == "low");
    }
}
