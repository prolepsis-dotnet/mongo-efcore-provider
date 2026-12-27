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
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>A captured count in the <c>Skip</c> or <c>Take</c> of a filtered Include is read on every execution.</summary>
public class NativeCapturedIncludePagingTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Owner
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = "";
        public List<Item> Items { get; set; } = [];
    }

    public class Item
    {
        public ObjectId Id { get; set; }
        public ObjectId OwnerId { get; set; }
        public int Rank { get; set; }
    }

    [Fact]
    public void Include_with_captured_Skip_and_Take_loads_what_the_counts_say_on_each_execution()
    {
        using var db = CreateContext();

        foreach (var (skip, take) in new[] { (0, 2), (1, 2), (0, 0), (3, 5), (0, 10), (1, 1) })
        {
            var loaded = db.Set<Owner>().AsNoTracking()
                .Include(o => o.Items.OrderBy(i => i.Rank).Skip(skip).Take(take))
                .OrderBy(o => o.Name)
                .ToList();

            Assert.Equal(
                new[] { Enumerable.Range(1, 4).Skip(skip).Take(take), Enumerable.Range(5, 2).Skip(skip).Take(take) },
                loaded.Select(o => o.Items.Select(i => i.Rank)));
        }
    }

    [Fact]
    public void Include_with_a_captured_negative_Take_throws_as_the_root_does()
    {
        using var db = CreateContext();
        var take = -1;

        Assert.Throws<ArgumentOutOfRangeException>(
            () => db.Set<Owner>().Include(o => o.Items.OrderBy(i => i.Rank).Take(take)).ToList());
    }

    private DbContext CreateContext()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var owners = database.MongoDatabase.GetCollection<BsonDocument>("owners" + suffix);
        var items = database.MongoDatabase.GetCollection<BsonDocument>("items" + suffix);

        var db = new PagingContext(
            new DbContextOptionsBuilder<PagingContext>()
                .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                    o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options,
            owners.CollectionNamespace.CollectionName, items.CollectionNamespace.CollectionName);

        var first = new Owner { Name = "a" };
        var second = new Owner { Name = "b" };
        db.AddRange(first, second);
        db.AddRange(new[] { 3, 1, 4, 2 }.Select(rank => new Item { OwnerId = first.Id, Rank = rank }));
        db.AddRange(new[] { 6, 5 }.Select(rank => new Item { OwnerId = second.Id, Rank = rank }));
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return db;
    }

    private sealed class PagingContext(DbContextOptions<PagingContext> options, string owners, string items) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Owner>().ToCollection(owners);
            modelBuilder.Entity<Item>().ToCollection(items);
        }
    }
}
