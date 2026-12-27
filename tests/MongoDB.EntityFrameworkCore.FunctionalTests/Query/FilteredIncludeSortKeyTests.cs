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
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A filtered Include is sorted by the server, so a key whose stored form sorts otherwise than its value is refused, as it is in any
/// other ordering. Sorted as text, "10" comes before "9", and <c>Take</c> would load the wrong entity.
/// </summary>
public class FilteredIncludeSortKeyTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Owner
    {
        public int Id { get; set; }
        public List<Child> Children { get; set; } = [];
    }

    private class Child
    {
        public int Id { get; set; }
        public int OwnerId { get; set; }
        public int Text { get; set; }
        public int Ordered { get; set; }
    }

    private class SortContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Owner> Owners { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Owner>(b =>
            {
                b.ToCollection("SortKeyOwners");
                b.Property(x => x.Id).ValueGeneratedNever();
                b.HasMany(x => x.Children).WithOne().HasForeignKey(x => x.OwnerId);
            });
            modelBuilder.Entity<Child>(b =>
            {
                b.ToCollection("SortKeyChildren");
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Text).HasConversion<string>();
            });
        }
    }

    private SortContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<SortContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                b => b.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        var db = new SortContext(options);
        if (!db.Owners.Any())
        {
            db.Add(new Owner
            {
                Id = 1, Children = [new() { Id = 1, Text = 9, Ordered = 9 }, new() { Id = 2, Text = 10, Ordered = 10 }]
            });
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        return db;
    }

    [Fact]
    public void Ordering_by_a_number_stored_as_a_string_is_refused()
    {
        using var db = CreateContext();

        Assert.Throws<InvalidOperationException>(
            () => db.Owners.Include(o => o.Children.OrderBy(c => c.Text).Take(1)).AsNoTracking().ToList());
        Assert.Throws<InvalidOperationException>(
            () => db.Owners.Include(o => o.Children.OrderBy(c => c.Ordered).ThenByDescending(c => c.Text)).AsNoTracking().ToList());
    }

    [Fact]
    public void Ordering_by_a_number_stored_as_a_number_loads_the_first_entity()
    {
        using var db = CreateContext();

        var owner = db.Owners.Include(o => o.Children.OrderBy(c => c.Ordered).Take(1)).AsNoTracking().Single();

        Assert.Equal(9, owner.Children.Single().Ordered);
    }
}
