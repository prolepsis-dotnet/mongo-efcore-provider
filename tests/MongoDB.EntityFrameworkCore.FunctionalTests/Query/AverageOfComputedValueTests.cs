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
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Average</c> over a computed value that can be null, such as the length of a text. The server's <c>$avg</c> skips a null, where .NET throws.
/// </summary>
public class AverageOfComputedValueTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    // Item 4 has no values, and its owner has no name.
    private const int WithoutValues = 4;

    // Each throws for a row without values, and for no rows.
    private static readonly Dictionary<string, Func<IQueryable<Item>, object>> Translated = new()
    {
        ["length"] = q => q.Average(i => i.Name!.Length),
        ["length selected"] = q => q.Select(i => i.Name!.Length).Average(),
        ["length after Where"] = q => q.Where(i => i.Rank > 0).Average(i => i.Name!.Length),
        ["length as long"] = q => q.Average(i => (long)i.Name!.Length),
        ["length as float"] = q => q.Average(i => (float)i.Name!.Length),
        ["length as decimal"] = q => q.Average(i => (decimal)i.Name!.Length),
        ["length in arithmetic"] = q => q.Average(i => i.Name!.Length * i.Price),
        ["length and a variable"] = q => { var more = 3; return q.Average(i => i.Name!.Length + more); },
        ["IndexOf a variable"] = q => { var text = "$Name"; return q.Average(i => i.Name!.IndexOf(text)); },
        ["length in one branch"] = q => q.Average(i => i.Rank > 1 ? i.Name!.Length : -1),
        ["part of a date"] = q => q.Average(i => i.Sent!.Value.Year),
        ["length of a selected text"] = q => q.Select(i => i.Name).Average(n => n!.Length),
        ["length in a selected object"] = q => q.Select(i => new { i.Rank, L = i.Name!.Length }).Average(x => x.L + x.Rank),
        ["distinct lengths"] = q => q.Select(i => i.Name!.Length).Distinct().Average(),
        ["distinct objects"] = q => q.Select(i => new { L = i.Name!.Length }).Distinct().Average(x => x.L),
        ["length of a distinct text"] = q => q.Select(i => i.Name).Distinct().Average(n => n!.Length),
        ["length as a group key"] = q => q.GroupBy(i => i.Name!.Length).Select(g => g.Key).Average(),
        ["length of a group key"] = q => q.GroupBy(i => i.Name).Select(g => new { g.Key, N = g.Max(i => i.Rank) }).Average(x => x.Key!.Length),
        ["entities of a Concat"] = q => q.Where(i => i.Rank < 3).Concat(q.Where(i => i.Rank > 1)).Average(i => i.Name!.Length),
        ["length through a reference"] = q => q.Average(i => i.Owner!.Name!.Length),
        ["length through a reference selected"] = q => q.Select(i => i.Owner!.Name!.Length).Average(),
        ["length of an owned text"] = q => q.Average(i => i.Part!.Text!.Length),
        ["length in a join"] = q => q.Join(q, a => a.Id, b => b.Id, (a, b) => new { a, b }).Average(x => x.b.Name!.Length),
        ["length and a Sum of an owned collection"] = q => q.Average(i => i.Name!.Length + i.Parts.Sum(p => p.Size)),
        ["length and a Sum of a group"] = q => q.GroupBy(i => i.Name).Select(g => new { g.Key, S = g.Sum(i => i.Rank) }).Average(x => x.Key!.Length + x.S),
        ["length in a SelectMany"] = q => q.SelectMany(i => i.Parts).Average(p => p.Text!.Length)
    };

    // Driver LINQ answers these.
    private static readonly Dictionary<string, Func<IQueryable<Item>, object>> Refused = new()
    {
        // The Max or the Average of the group has skipped the null.
        ["Max of a group"] = q => q.GroupBy(i => i.Kind).Select(g => g.Max(i => i.Name!.Length)).Average(),
        ["Average of a group"] = q => q.GroupBy(i => i.Kind).Select(g => g.Average(i => i.Name!.Length)).Average(),
        ["distinct Max of a group"] = q => q.GroupBy(i => i.Kind).Select(g => g.Max(i => i.Name!.Length)).Distinct().Average(),
        ["distinct objects with the Max of a group"] = q => q.GroupBy(i => i.Kind).Select(g => new { M = g.Max(i => i.Name!.Length) }).Distinct().Average(x => x.M),

        ["length of a key and Sum of a group"] = q => q.GroupBy(i => i.Kind).Select(g => new { g.Key, S = g.Sum(i => i.Name!.Length) }).Average(x => x.Key.Length + x.S),
        ["Max of an owned collection"] = q => q.Average(i => i.Parts.Max(p => p.Text!.Length)),
        ["length and a Sum of owned lengths"] = q => q.Average(i => i.Name!.Length + i.Parts.Sum(p => p.Text!.Length)),
        ["Max of a list"] = q => q.Average(i => i.Tags.Max(t => t.Length)),

        ["texts of a Union"] = q => q.Select(i => i.Name).Union(q.Select(i => i.Kind)).Average(n => n!.Length),
        ["lengths of a Union"] = q => q.Select(i => i.Name!.Length).Union(q.Select(i => i.Rank)).Average(),
        ["objects of a Concat"] = q => q.Select(i => new { L = i.Name!.Length }).Concat(q.Select(i => new { L = i.Rank })).Average(x => x.L)
    };

    public static TheoryData<string> TranslatedNames => new(Translated.Keys);
    public static TheoryData<string> RefusedNames => new(Refused.Keys);

    [Theory]
    [MemberData(nameof(TranslatedNames))]
    public void Average_is_that_of_the_objects(string name)
    {
        var query = Translated[name];
        using var db = CreateContext(Seed());
        Assert.Equal(query(Items().Where(i => i.Id != WithoutValues).AsQueryable()), query(db.Items.Where(i => i.Id != WithoutValues)));
    }

    [Theory]
    [MemberData(nameof(TranslatedNames))]
    public void Average_throws_if_any_row_is_null(string name)
    {
        var query = Translated[name];
        using var db = CreateContext(Seed());
        NullableValueMessage.AssertIs(Assert.Throws<InvalidOperationException>(() => query(db.Items)).Message);
        NullableValueMessage.AssertIs(
            Assert.Throws<InvalidOperationException>(() => query(db.Items.Where(i => i.Id == WithoutValues))).Message);
    }

    [Theory]
    [MemberData(nameof(TranslatedNames))]
    public void Average_of_no_rows_throws(string name)
    {
        var query = Translated[name];
        using var db = CreateContext(Seed());
        Assert.Contains("no elements", Assert.Throws<InvalidOperationException>(() => query(db.Items.Where(i => i.Id < 0))).Message);
    }

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void Average_that_could_miss_a_null_is_refused(string name)
    {
        using var db = CreateContext(Seed());
        Assert.Throws<NativeTranslationNotSupportedException>(() => Refused[name](db.Items));
    }

    [Fact]
    public void Average_of_a_reduced_collection_throws_if_one_is_empty()
    {
        using var db = CreateContext(Seed());
        Assert.Equal(1.25, db.Items.Average(i => i.Parts.Max(p => p.Size) + 1.25));
        Assert.Equal(1.75, db.Items.Average(i => i.Parts.Where(p => p.Text != null).Sum(p => p.Text!.Length)));

        db.Add(new Item { Id = 9, OwnerId = 1 });
        db.SaveChanges();
        NullableValueMessage.AssertIs(
            Assert.Throws<InvalidOperationException>(() => db.Items.Average(i => i.Parts.Max(p => p.Size) + 1.25)).Message);
        NullableValueMessage.AssertIs(
            Assert.Throws<InvalidOperationException>(() => db.Items.Average(i => i.Parts.Where(p => p.Text != null).Max(p => p.Text!.Length))).Message);
    }

    [Fact]
    public async Task AverageAsync_throws_if_any_row_is_null()
    {
        await using var db = CreateContext(Seed());
        Assert.Equal(2, await db.Items.Where(i => i.Id != WithoutValues).AverageAsync(i => i.Name!.Length));
        NullableValueMessage.AssertIs(
            (await Assert.ThrowsAsync<InvalidOperationException>(() => db.Items.AverageAsync(i => i.Name!.Length))).Message);
    }

    [Fact]
    public void Average_throws_for_a_reference_that_is_not_there()
    {
        using var db = CreateContext(Seed());
        db.Add(new Item { Id = 9, Name = "x", Rank = 2 });
        db.SaveChanges();
        var items = db.Items.Where(i => i.Id != WithoutValues);
        NullableValueMessage.AssertIs(Assert.Throws<InvalidOperationException>(() => items.Average(i => i.Owner!.Name!.Length)).Message);
    }

    [Fact]
    public void Average_of_the_nullable_length_skips_a_null()
    {
        using var db = CreateContext(Seed());
        Assert.Equal(2, db.Items.Average(i => (int?)i.Name!.Length));
    }

    private static Item[] Items()
    {
        var owners = new[] { new Owner { Id = 1, Name = "Ann" }, new Owner { Id = 2, Name = "Robin" }, new Owner { Id = 3 } };
        Item[] items =
        [
            new() { Id = 1, Name = "a", Kind = "x", Rank = 1, Price = 1.10m, Sent = new(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc), OwnerId = 1, Part = new() { Text = "pp" }, Parts = [new() { Text = "abc" }] },
            new() { Id = 2, Name = "bcd", Kind = "y", Rank = 2, Price = 2.25m, Sent = new(2021, 1, 2, 0, 0, 0, DateTimeKind.Utc), OwnerId = 2, Part = new() { Text = "" }, Parts = [new() { Text = "d" }, new() { Text = "ef" }] },
            new() { Id = 3, Name = "ef", Kind = "x", Rank = 5, Price = 3.35m, Sent = new(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc), OwnerId = 1, Part = new() { Text = "q" }, Parts = [new() { Text = "g" }] },
            new() { Id = WithoutValues, Kind = "y", Rank = 9, Price = 4m, OwnerId = 3, Part = new(), Parts = [new()] }
        ];
        foreach (var item in items)
            item.Owner = owners.Single(o => o.Id == item.OwnerId);
        return items;
    }

    private string Seed()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var db = CreateContext(suffix);
        db.AddRange(Items());
        db.SaveChanges();
        return suffix;
    }

    private Context CreateContext(string suffix)
    {
        var builder = new DbContextOptionsBuilder<Context>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(builder).UseQueryProvider(MongoQueryProvider.NativeOnly);
        return new Context(builder.Options, suffix);
    }

    private sealed class Context(DbContextOptions options, string suffix) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Owner>().ToCollection("owners" + suffix).Property(o => o.Id).ValueGeneratedNever();
            modelBuilder.Entity<Item>(b =>
            {
                b.ToCollection("items" + suffix);
                b.Property(i => i.Id).ValueGeneratedNever();
                b.OwnsOne(i => i.Part);
                b.OwnsMany(i => i.Parts);
            });
        }
    }

    public class Item
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string Kind { get; set; } = "";
        public int Rank { get; set; }
        public decimal Price { get; set; }
        public DateTime? Sent { get; set; }
        public int? OwnerId { get; set; }
        public Owner? Owner { get; set; }
        public Part? Part { get; set; }
        public List<Part> Parts { get; set; } = [];
        public List<string> Tags { get; set; } = [];
    }

    public class Owner
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    public class Part
    {
        public string? Text { get; set; }
        public int Size { get; set; }
    }
}
