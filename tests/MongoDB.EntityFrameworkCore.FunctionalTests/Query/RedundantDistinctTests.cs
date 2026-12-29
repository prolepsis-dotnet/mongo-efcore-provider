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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A <c>Distinct</c> that makes no difference to the result, because a later <c>Distinct</c>, <c>Max</c> or <c>Min</c> gives the same without it, is left out.
/// </summary>
public class RedundantDistinctTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Item
    {
        public int Id { get; set; }
        public string Country { get; set; } = "";
        public string? Label { get; set; }
        public int Year { get; set; }
        public int? Rank { get; set; }
        public char Grade { get; set; }
        public decimal Price { get; set; }
        public double Weight { get; set; }
        public DateTimeOffset Sent { get; set; }
        public Owner? Owner { get; set; }
        public int? OwnerId { get; set; }
    }

    private class Owner
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed record Row(string Country);

    // 1.0m equals 1.00m, 0.0 equals -0.0, and the first two items are sent at the same instant.
    private static readonly DateTimeOffset Noon = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly Owner[] Owners = [new() { Id = 1, Name = "Ann" }, new() { Id = 2, Name = "Bo" }, new() { Id = 3, Name = "Bo" }];

    private static Item[] Items() =>
    [
        new() { Id = 1, Grade = 'b', Country = "US", Label = "a", Year = 2020, Rank = 7, Price = 1.0m, Weight = 0.0, Sent = Noon, OwnerId = 1 },
        new() { Id = 2, Grade = 'z', Country = "US", Label = "a", Year = 2020, Price = 1.00m, Weight = -0.0, Sent = Noon.ToOffset(TimeSpan.FromHours(2)), OwnerId = 2 },
        new() { Id = 3, Grade = 'c', Country = "France", Label = "bcd", Year = 2021, Rank = 3, Price = 2.5m, Weight = 1.5, Sent = Noon.AddDays(1), OwnerId = 3 },
        new() { Id = 4, Grade = 'y', Country = "Norway", Year = 2022, Rank = 7, Price = 2.5m, Weight = 2.5, Sent = Noon.AddDays(1), OwnerId = 3 },
        new() { Id = 5, Grade = 'a', Country = "UK", Label = "a", Year = 2021, Price = 4m, Weight = 2.5, Sent = Noon.AddDays(2), OwnerId = 1 }
    ];

    private class Context(DbContextOptions options, string suffix) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().ToCollection("items" + suffix);
            modelBuilder.Entity<Item>().Property(i => i.Id).ValueGeneratedNever();
            modelBuilder.Entity<Item>().HasOne(i => i.Owner).WithMany().HasForeignKey(i => i.OwnerId);
            modelBuilder.Entity<Owner>().ToCollection("owners" + suffix);
            modelBuilder.Entity<Owner>().Property(o => o.Id).ValueGeneratedNever();
        }
    }

    private Context CreateContext(MongoQueryProvider mode, string suffix)
        => new(
            new DbContextOptionsBuilder()
                .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, NoModelCache>()
                .Options, suffix);

    private sealed class NoModelCache : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => new();
    }

    private static readonly Dictionary<string, Func<IQueryable<Item>, object?>> Translated = new()
    {
        ["Select, Distinct"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Distinct().ToList(),
        ["Select, Max"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Max(),
        ["Select, Min"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Min(),
        ["Select, Max with a selector"] = q => q.Select(i => i.Country).Distinct().Select(c => new { L = c.Length }).Max(x => x.L),
        ["Max with a selector"] = q => q.Select(i => i.Country).Distinct().Max(c => c.Length),
        ["Distinct twice"] = q => q.Select(i => i.Country).Distinct().Distinct().ToList(),
        ["Distinct twice, Count"] = q => q.Select(i => i.Country).Distinct().Distinct().Count(),
        ["Distinct three times"] = q => q.Select(i => i.Country).Distinct().Distinct().Distinct().ToList(),
        ["Distinct twice, Where"] = q => q.Select(i => i.Country).Distinct().Distinct().Where(c => c.Length > 2).ToList(),
        ["two members, one computed"] = q => q.Select(i => new { i.Country, i.Year }).Distinct().Select(x => x.Year % 2).Distinct().ToList(),
        ["two members, one of them"] = q => q.Select(i => new { i.Country, i.Year }).Distinct().Select(x => x.Year).Distinct().ToList(),
        ["two members, Max of one"] = q => q.Select(i => new { i.Country, i.Year }).Distinct().Select(x => x.Year).Max(),
        ["two Selects"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Select(l => l % 2).Distinct().ToList(),
        ["two Selects, each with Distinct"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Distinct().Select(l => l % 2).Distinct().ToList(),
        ["Where between"] = q => q.Select(i => i.Country).Distinct().Where(c => c != "UK").Select(c => c.Length).Distinct().ToList(),
        ["Where after the Select"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Where(l => l > 2).Distinct().ToList(),
        ["paging before"] = q => q.OrderBy(i => i.Id).Take(3).Select(i => i.Country).Distinct().Select(c => c.Length).Distinct().ToList(),
        ["paging after"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Distinct().OrderBy(l => l).Take(1).ToList(),
        ["Count after"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Distinct().Count(),
        ["nullable, Max"] = q => q.Select(i => i.Rank).Distinct().Select(r => r + 1).Max(),
        ["nullable, Distinct"] = q => q.Select(i => i.Rank).Distinct().Select(r => r + 1).Distinct().ToList(),
        ["nothing, Max"] = q => q.Where(i => i.Id > 99).Select(i => i.Rank).Distinct().Select(r => r + 1).Max(),
        ["decimal arithmetic"] = q => q.Select(i => i.Price).Distinct().Select(p => p * 2 > 3).Distinct().ToList(),
        ["decimal arithmetic, Max"] = q => q.Select(i => i.Price).Distinct().Select(p => p * 2).Max(),
        ["reference member"] = q => q.Select(i => i.Owner!.Name).Distinct().Select(n => n.Length).Distinct().ToList(),
        ["entities"] = q => q.Distinct().Select(i => i.Country.Length).Distinct().ToList(),
        ["scalar Max itself"] = q => q.Select(i => i.Year).Distinct().Max(v => v),
        ["tuple Max member"] = q => q.Select(i => new ValueTuple<string, int>(i.Country, i.Year)).Distinct().Max(v => v.Item2),
        ["tuple Max computed"] = q => q.Select(i => new ValueTuple<string, int>(i.Country, i.Year)).Distinct().Max(v => v.Item2 + 1),
        ["Tuple Max computed"] = q => q.Select(i => new Tuple<string, int>(i.Country, i.Year)).Distinct().Max(v => v.Item2 + 1),
        ["tuple Where Max member"] = q => q.Select(i => new ValueTuple<string, int>(i.Country, i.Year)).Distinct().Where(v => v.Item1 == "US").Max(v => v.Item2),
        ["tuple Distinct twice"] = q => q.Select(i => new ValueTuple<string, int>(i.Country, i.Year)).Distinct().Distinct().Max(v => v.Item2),
        ["row equality Max member"] = q => q.Select(i => new { i.Country }).Distinct().Where(v => v.Equals(new { Country = "US" })).Max(v => v.Country),
        ["row equality Max computed"] = q => q.Select(i => new { i.Country }).Distinct().Where(v => v.Equals(new { Country = "US" })).Max(v => v.Country.Length),
        ["row equality Distinct"] = q => q.Select(i => new { i.Country }).Distinct().Where(v => v.Equals(new { Country = "US" })).Distinct().ToList(),
        ["row equality Select Distinct"] = q => q.Select(i => new { i.Country }).Distinct().Where(v => v.Equals(new { Country = "US" })).Select(v => v.Country.Length).Distinct().ToList(),
        ["anonymous Max member"] = q => q.Select(i => new { i.Country, i.Year }).Distinct().Max(v => v.Year),
        ["anonymous Max computed"] = q => q.Select(i => new { i.Country, i.Year }).Distinct().Max(v => v.Year + 1),
        ["Where, Max member"] = q => q.Select(i => new { i.Country, i.Year }).Distinct().Where(v => v.Country != "UK").Max(v => v.Year),
        ["Where, Distinct"] = q => q.Select(i => new { i.Country, i.Year }).Distinct().Where(v => v.Country != "UK").Distinct().ToList(),
        ["entity Max computed"] = q => q.Distinct().Max(i => i.Year + 1),
        ["reference Distinct Select Distinct"] = q => q.Select(i => i.Owner).Distinct().Select(o => o!.Name).Distinct().ToList(),
        ["group Distinct Distinct"] = q => q.GroupBy(i => i.Country).Select(g => g.Count()).Distinct().Distinct().ToList(),
        ["group Distinct Max computed"] = q => q.GroupBy(i => i.Country).Select(g => new { g.Key, N = g.Count() }).Distinct().Max(x => x.N + 1)
    };

    // Without the first Distinct these could give another answer.
    private static readonly Dictionary<string, Func<IQueryable<Item>, object?>> Refused = new()
    {
        ["Sum"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Sum(),
        ["Average"] = q => q.Select(i => i.Country).Distinct().Select(c => c.Length).Average(),
        ["paging between, Distinct"] = q => q.Select(i => i.Country).Distinct().OrderBy(c => c).Take(2).Select(c => c.Length).Distinct().ToList(),
        ["paging after the Select, Distinct"] = q => q.Select(i => i.Country).Distinct().OrderBy(c => c).Select(c => c.Length).Take(2).Distinct().ToList(),
        ["paging between, Max"] = q => q.Select(i => i.Country).Distinct().OrderBy(c => c).Skip(1).Select(c => c.Length).Max(),
        ["decimal as text"] = q => q.Select(i => i.Price).Distinct().Select(p => p.ToString()).Distinct().ToList(),
        ["decimal in a string"] = q => q.Select(i => i.Price).Distinct().Select(p => "p" + p).Distinct().ToList(),
        ["decimal member as text"] = q => q.Select(i => new { i.Price }).Distinct().Select(x => x.Price.ToString()).Distinct().ToList(),
        ["double as text"] = q => q.Select(i => i.Weight).Distinct().Select(w => w.ToString()).Distinct().ToList(),
        ["angle of a zero with a sign"] = q => q.Select(i => i.Weight).Distinct().Select(w => Math.Atan2(w, -1)).Distinct().ToList(),
        ["offset"] = q => q.Select(i => i.Sent).Distinct().Select(s => s.Offset).Distinct().ToList(),
        ["hour with an offset"] = q => q.Select(i => i.Sent).Distinct().Select(s => s.Hour).Distinct().ToList(),
        ["hour with an offset, Max"] = q => q.Select(i => i.Sent).Distinct().Select(s => s.Hour).Max(),
        ["new Guid"] = q => q.Select(i => i.Country).Distinct().Select(c => new { c, G = Guid.NewGuid() }).Distinct().ToList(),

        // Here the Distinct can go, but a Distinct can't read values that are computed after a GroupBy or a Concat either.
        ["group counts"] = q => q.GroupBy(i => i.Country).Select(g => g.Count()).Distinct().Select(n => n % 2).Distinct().ToList(),
        ["after a Concat"] = q => q.Select(i => i.Country).Concat(q.Select(i => i.Country)).Distinct().Select(c => c.Length).Distinct().ToList(),

        // Text in one row and a number in another, which the server can't compare.
        ["chars Max"] = q => q.Select(i => i.Year > 2020 ? i.Country.FirstOrDefault() : i.Grade).Max(),
        ["chars Max selector"] = q => q.Max(i => i.Year > 2020 ? i.Country.FirstOrDefault() : i.Grade),
        ["chars Distinct Max"] = q => q.Select(i => i.Year > 2020 ? i.Country.FirstOrDefault() : i.Grade).Distinct().Max(),
        ["chars Distinct Select Max"] = q => q.Select(i => i.Year > 2020 ? i.Country.FirstOrDefault() : i.Grade).Distinct().Select(c => c).Max()
    };

    public static TheoryData<string> TranslatedNames => new(Translated.Keys);
    public static TheoryData<string> RefusedNames => new(Refused.Keys);

    private static string Text(object? result)
        => result is System.Collections.IEnumerable rows and not string
            ? string.Join("; ", rows.Cast<object?>().Select(r => r?.ToString() ?? "null").Order())
            : result?.ToString() ?? "null";

    private static Item[] ItemsWithOwners()
    {
        var items = Items();
        foreach (var item in items)
            item.Owner = Owners.Single(o => o.Id == item.OwnerId);
        return items;
    }

    private string Seed()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var db = CreateContext(MongoQueryProvider.NativeOnly, suffix);
        db.AddRange(Owners.Select(o => new Owner { Id = o.Id, Name = o.Name }));
        db.AddRange(Items());
        db.SaveChanges();
        return suffix;
    }

    [Theory]
    [MemberData(nameof(TranslatedNames))]
    public void A_Distinct_that_makes_no_difference_is_left_out(string name)
    {
        var expected = Text(Translated[name](ItemsWithOwners().AsQueryable()));
        var suffix = Seed();

        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode, suffix);
            Assert.Equal(expected, Text(Translated[name](db.Items.AsNoTracking())));
        }
    }

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void A_Distinct_that_can_make_a_difference_stays(string name)
    {
        var suffix = Seed();
        using var db = CreateContext(MongoQueryProvider.NativeOnly, suffix);

        var exception = Assert.ThrowsAny<Exception>(() => Refused[name](db.Items.AsNoTracking()));
        Assert.True(
            exception is NativeTranslationNotSupportedException || exception.Message.Contains("could not be translated")
                                                             || exception.Message.Contains("cannot be evaluated once per row"), exception.ToString());
    }
}
