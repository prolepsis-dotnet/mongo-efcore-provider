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
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// #280: queries that return whole entities of a shared-type entity type. The model can't find such a type by its class, because several entity
/// types have the same one.
/// </summary>
[XUnitCollection(nameof(SharedTypeEntityQueryTests))]
public class SharedTypeEntityQueryTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Bag
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Size { get; set; }
        public Place Where { get; set; } = new();
        public List<Item> Items { get; set; } = [];
        public int? OwnerId { get; set; }
        public Owner? Owner { get; set; }
    }

    public class Place
    {
        public string City { get; set; } = "";
    }

    public class Item
    {
        public string Label { get; set; } = "";
    }

    public class Owner
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    // "A" stores the size as text and under another name, so reading one with the mapping of the other would show.
    private sealed class Context(DbContextOptions options, string suffix) : DbContext(options)
    {
        public DbSet<Bag> A => Set<Bag>("A");
        public DbSet<Bag> B => Set<Bag>("B");
        public DbSet<Owner> Owners => Set<Owner>();
        public DbSet<Dictionary<string, object>> Rows => Set<Dictionary<string, object>>("Rows");

        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Owner>().ToCollection("Owners" + suffix);
            mb.SharedTypeEntity<Bag>("A", b =>
            {
                b.ToCollection("A" + suffix);
                b.Property(e => e.Id).ValueGeneratedNever();
                b.Property(e => e.Size).HasElementName("s").HasBsonRepresentation(BsonType.String);
                b.OwnsOne(e => e.Where);
                b.OwnsMany(e => e.Items);
                b.HasOne(e => e.Owner).WithMany().HasForeignKey(e => e.OwnerId);
            });
            mb.SharedTypeEntity<Bag>("B", b =>
            {
                b.ToCollection("B" + suffix);
                b.Property(e => e.Id).ValueGeneratedNever();
                b.OwnsOne(e => e.Where);
                b.OwnsMany(e => e.Items);
                b.HasOne(e => e.Owner).WithMany().HasForeignKey(e => e.OwnerId);
            });
            mb.SharedTypeEntity<Dictionary<string, object>>("Rows", b =>
            {
                b.ToCollection("Rows" + suffix);
                b.IndexerProperty<int>("Id").ValueGeneratedNever();
                b.IndexerProperty<string>("Text");
                b.HasKey("Id");
            });
        }
    }

    private static readonly Dictionary<string, Func<Context, object?>> Queries = new()
    {
        ["ToList"] = db => db.B.OrderBy(b => b.Id).ToList().Select(Show).ToList(),
        ["ToList_of_the_other"] = db => db.A.OrderBy(b => b.Id).ToList().Select(Show).ToList(),
        ["Where_owned"] = db => db.B.Where(b => b.Where.City == "Oslo").ToList().Select(Show).ToList(),
        ["No_tracking"] = db => db.B.AsNoTracking().OrderBy(b => b.Id).ToList().Select(Show).ToList(),
        ["Identity_resolution"] = db => db.B.AsNoTrackingWithIdentityResolution().OrderBy(b => b.Id).ToList().Select(Show).ToList(),
        ["First"] = db => Show(db.B.OrderByDescending(b => b.Size).First()),
        ["Single"] = db => Show(db.B.Single(b => b.Name == "b2")),
        ["SingleOrDefault_none"] = db => db.B.SingleOrDefault(b => b.Name == "none"),
        ["Last"] = db => Show(db.B.OrderBy(b => b.Id).Last()),
        ["Paging"] = db => db.B.OrderBy(b => b.Id).Skip(1).Take(1).ToList().Select(Show).ToList(),
        ["Find"] = db => Show(db.B.Find(2)!),
        ["Include"] = db => db.B.Include(b => b.Owner).OrderBy(b => b.Id).ToList().Select(b => Show(b) + b.Owner?.Name).ToList(),
        ["Include_no_tracking"] = db => db.A.AsNoTracking().Include(b => b.Owner).OrderBy(b => b.Id).ToList().Select(b => Show(b) + b.Owner?.Name).ToList(),
        ["Where_reference"] = db => db.B.Where(b => b.Owner!.Name == "Ann").ToList().Select(Show).ToList(),
        ["Distinct"] = db => db.B.Distinct().ToList().OrderBy(b => b.Id).Select(Show).ToList(),
        ["Beside_a_value"] = db => db.B.OrderBy(b => b.Id).Select(b => new { b, N = b.Size + 1 }).ToList().Select(x => Show(x.b) + x.N).ToList(),
        ["In_a_wrapper"] = db => db.B.OrderBy(b => b.Id).Select(b => new { b }).ToList().Select(x => Show(x.b)).ToList(),
        ["Union"] = db => db.B.Where(b => b.Id == 1).Union(db.B.Where(b => b.Size > 15)).ToList().OrderBy(b => b.Id).Select(Show).ToList(),
        ["Concat"] = db => db.B.Where(b => b.Id == 1).Concat(db.B.Where(b => b.Id == 1)).AsNoTracking().ToList().Select(Show).ToList(),
        ["Joined"] = db => db.Owners.Join(db.B, o => o.Id, b => b.OwnerId, (o, b) => b).OrderBy(b => b.Id).ToList().Select(Show).ToList(),
        ["Join_outer"] = db => db.B.Join(db.Owners, b => b.OwnerId, o => o.Id, (b, o) => b).OrderBy(b => b.Id).ToList().Select(Show).ToList(),
        ["Both_joined"] = db => db.A.Join(db.B, a => a.Id, b => b.Id, (a, b) => new { a, b }).ToList().OrderBy(x => x.a.Id)
            .Select(x => Show(x.a) + Show(x.b)).ToList(),
        ["Owned_items"] = db => db.B.AsNoTracking().OrderBy(b => b.Id).SelectMany(b => b.Items).ToList().Select(i => i.Label).ToList(),
        ["Count_and_Any"] = db => db.B.Count(b => b.Size > 15) + " " + db.A.Any(b => b.Size == 1),
        ["Client_method"] = db => db.B.OrderBy(b => b.Id).Select(b => Show(b)).ToList(),
        ["Dictionary"] = db => db.Rows.ToList().Select(r => r["Id"] + ":" + r["Text"]).Order().ToList(),
        ["Dictionary_filtered"] = db => db.Rows.Where(r => EF.Property<string>(r, "Text") == "two").ToList().Select(r => r["Id"] + ":" + r["Text"]).ToList()
    };

    private static readonly Dictionary<string, object?> Expected = new()
    {
        ["ToList"] = new[] { "1 b1 10 Rome [x,y]", "2 b2 20 Oslo []" },
        ["ToList_of_the_other"] = new[] { "1 a1 1 Paris [z]", "2 a2 2 Rome []" },
        ["Where_owned"] = new[] { "2 b2 20 Oslo []" },
        ["No_tracking"] = new[] { "1 b1 10 Rome [x,y]", "2 b2 20 Oslo []" },
        ["Identity_resolution"] = new[] { "1 b1 10 Rome [x,y]", "2 b2 20 Oslo []" },
        ["First"] = "2 b2 20 Oslo []",
        ["Single"] = "2 b2 20 Oslo []",
        ["SingleOrDefault_none"] = null,
        ["Last"] = "2 b2 20 Oslo []",
        ["Paging"] = new[] { "2 b2 20 Oslo []" },
        ["Find"] = "2 b2 20 Oslo []",
        ["Include"] = new[] { "1 b1 10 Rome [x,y]Ann", "2 b2 20 Oslo []" },
        ["Include_no_tracking"] = new[] { "1 a1 1 Paris [z]", "2 a2 2 Rome []Ann" },
        ["Where_reference"] = new[] { "1 b1 10 Rome [x,y]" },
        ["Distinct"] = new[] { "1 b1 10 Rome [x,y]", "2 b2 20 Oslo []" },
        ["Beside_a_value"] = new[] { "1 b1 10 Rome [x,y]11", "2 b2 20 Oslo []21" },
        ["In_a_wrapper"] = new[] { "1 b1 10 Rome [x,y]", "2 b2 20 Oslo []" },
        ["Union"] = new[] { "1 b1 10 Rome [x,y]", "2 b2 20 Oslo []" },
        ["Concat"] = new[] { "1 b1 10 Rome [x,y]", "1 b1 10 Rome [x,y]" },
        ["Joined"] = new[] { "1 b1 10 Rome [x,y]" },
        ["Join_outer"] = new[] { "1 b1 10 Rome [x,y]" },
        ["Both_joined"] = new[] { "1 a1 1 Paris [z]1 b1 10 Rome [x,y]", "2 a2 2 Rome []2 b2 20 Oslo []" },
        ["Owned_items"] = new[] { "x", "y" },
        ["Count_and_Any"] = "1 True",
        ["Client_method"] = new[] { "1 b1 10 Rome [x,y]", "2 b2 20 Oslo []" },
        ["Dictionary"] = new[] { "1:one", "2:two" },
        ["Dictionary_filtered"] = new[] { "2:two" }
    };

    public static IEnumerable<object[]> Cases()
        => Queries.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(Cases))]
    public void Whole_entities_are_returned(string query)
    {
        using var db = Create(Seed());

        Assert.Equal(Expected[query], Queries[query](db));
    }

    [Fact]
    public async Task Entities_are_tracked_as_their_own_type_and_saved()
    {
        var suffix = Seed();
        using (var db = Create(suffix))
        {
            var bag = await db.B.SingleAsync(b => b.Id == 1);
            Assert.Equal("B", db.Entry(bag).Metadata.Name);
            Assert.Same(bag, await db.B.FirstAsync(b => b.Id == 1));

            bag.Size = 11;
            bag.Where.City = "Bern";
            bag.Items.RemoveAt(0);
            await db.SaveChangesAsync();
        }

        using var read = Create(suffix);
        Assert.Equal("1 b1 11 Bern [y]", Show(read.B.Single(b => b.Id == 1)));
        Assert.Equal("1 a1 1 Paris [z]", Show(read.A.Single(b => b.Id == 1)));
    }

    private static string Show(Bag bag)
        => $"{bag.Id} {bag.Name} {bag.Size} {bag.Where.City} [{string.Join(",", bag.Items.Select(i => i.Label))}]";

    private string Seed()
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        using var db = Create(suffix);
        var ann = new Owner { Id = 7, Name = "Ann" };
        db.Add(ann);
        db.A.AddRange(
            new Bag { Id = 1, Name = "a1", Size = 1, Where = new() { City = "Paris" }, Items = [new() { Label = "z" }] },
            new Bag { Id = 2, Name = "a2", Size = 2, Where = new() { City = "Rome" }, OwnerId = 7 });
        db.B.AddRange(
            new Bag { Id = 1, Name = "b1", Size = 10, Where = new() { City = "Rome" }, Items = [new() { Label = "x" }, new() { Label = "y" }], OwnerId = 7 },
            new Bag { Id = 2, Name = "b2", Size = 20, Where = new() { City = "Oslo" } });
        db.Rows.AddRange(
            new Dictionary<string, object> { ["Id"] = 1, ["Text"] = "one" },
            new Dictionary<string, object> { ["Id"] = 2, ["Text"] = "two" });
        db.SaveChanges();
        return suffix;
    }

    private Context Create(string suffix)
    {
        var builder = new DbContextOptionsBuilder<Context>()
            .UseMongoDB(database.MongoDatabase.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(builder).UseQueryProvider(MongoQueryProvider.NativeOnly);
        return new Context(builder.Options, suffix);
    }
}
