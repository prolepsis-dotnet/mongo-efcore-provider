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

using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>A query refused because of the form a property is stored in names the property, under <c>NativeOnly</c> too.</summary>
public class NativeStoredFormRefusalTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private enum Status
    {
        Shipped,
        Cancelled
    }

    private class Item
    {
        public int Id { get; set; }
        public Status Status { get; set; }
        public Status Plain { get; set; }
        public string Name { get; set; } = "";
        public string Code { get; set; } = "";
        public bool Flag { get; set; }
    }

    private class ItemContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(e =>
            {
                e.ToCollection("StoredFormRefusalItems");
                e.Property(x => x.Status).HasConversion<string>();
                e.Property(x => x.Name).HasConversion(v => "pfx-" + v, v => v.Substring(4));
                e.Property(x => x.Flag).HasConversion<string>();
            });
    }

    private ItemContext CreateContext()
        => new(new DbContextOptionsBuilder<ItemContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                b => b.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private void AssertRefused(string expected, Func<IQueryable<Item>, object> query)
    {
        using var db = CreateContext();
        var exception = Assert.ThrowsAny<InvalidOperationException>(() => query(db.Items));

        Assert.Contains(expected, exception.Message);
    }

    [Fact]
    public void Relational_comparison()
        => AssertRefused("'comparison' over the property 'Item.Status' cannot be translated",
            q => q.Where(x => x.Status > Status.Shipped).ToList());

    [Fact]
    public void Sort_key()
        => AssertRefused("'OrderBy' over the property 'Item.Status' cannot be translated",
            q => q.OrderBy(x => x.Status).ToList());

    [Fact]
    public void Aggregate()
        => AssertRefused("'Max' over the property 'Item.Status' cannot be translated",
            q => q.Max(x => x.Status));

    [Fact]
    public void String_function()
        => AssertRefused("'Contains' over the property 'Item.Name' cannot be translated",
            q => q.Where(x => x.Name.Contains("x")).ToList());

    [Fact]
    public void Member()
        => AssertRefused("'Length' over the property 'Item.Name' cannot be translated",
            q => q.Where(x => x.Name.Length == 2).ToList());

    [Fact]
    public void Converted_bool_as_a_conditional_test_is_not_given_as_the_reason()
    {
        using var db = CreateContext();
        var exception = Assert.ThrowsAny<InvalidOperationException>(
            () => db.Items.Where(x => x.Flag ? x.Code.Normalize() == "a" : x.Id > 2).ToList());

        Assert.DoesNotContain("Item.Flag", exception.Message);
    }

    [Fact]
    public void Operands_stored_differently()
        => AssertRefused("compares the properties 'Item.Status' and 'Item.Plain', which are stored differently",
            q => q.Where(x => x.Status == x.Plain).ToList());

    [Fact]
    public void Equality_over_a_converted_property_is_not_given_as_the_reason()
    {
        using var db = CreateContext();
        var exception = Assert.ThrowsAny<InvalidOperationException>(
            () => db.Items.Where(x => x.Status == Status.Shipped && x.Code.Normalize() == "a").ToList());

        Assert.DoesNotContain("Item.Status", exception.Message);
    }

    [Fact]
    public void A_function_in_a_projection_the_client_runs_is_not_given_as_the_reason()
    {
        using var db = CreateContext();
        var exception = Assert.ThrowsAny<InvalidOperationException>(
            () => db.Items.Where(x => x.Code.Normalize() == "a").Select(x => x.Name.ToUpper()).ToList());

        Assert.DoesNotContain("Item.Name", exception.Message);
    }
}
