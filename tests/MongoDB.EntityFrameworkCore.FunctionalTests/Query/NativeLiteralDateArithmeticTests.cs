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
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A date written in the query means the same as a captured one in date arithmetic. A date that isn't UTC is taken as a local time, so
/// the two only differ, and this only fails, on a computer that isn't on UTC at the date used (a summer date, for Europe).
/// </summary>
public class NativeLiteralDateArithmeticTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Item
    {
        public int Id { get; set; }
        public int Minutes { get; set; }
        public DateTime When { get; set; }
    }

    private class ItemContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(b =>
            {
                b.ToCollection("LiteralDateItems");
                b.Property(x => x.Id).ValueGeneratedNever();
            });
    }

    private ItemContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ItemContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                b => b.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        var db = new ItemContext(options);
        if (!db.Items.Any())
        {
            db.Add(new Item { Id = 1, Minutes = 1, When = new DateTime(2020, 7, 1, 0, 1, 0, DateTimeKind.Local) });
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        return db;
    }

    [Fact]
    public void Arithmetic_on_a_literal_date_matches_as_on_a_captured_date()
    {
        using var db = CreateContext();
        var captured = new DateTime(2020, 7, 1);

        Assert.Equal([1], db.Items.Where(x => x.When == captured.AddMinutes(x.Minutes)).Select(x => x.Id).ToList());
        Assert.Equal([1], db.Items.Where(x => x.When == new DateTime(2020, 7, 1).AddMinutes(x.Minutes)).Select(x => x.Id).ToList());
    }
}
