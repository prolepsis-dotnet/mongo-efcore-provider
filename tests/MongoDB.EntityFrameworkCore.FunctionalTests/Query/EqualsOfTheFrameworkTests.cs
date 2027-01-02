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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A static <c>Equals</c> is <c>==</c> only if it is the framework's (#697), and an <c>Equals</c> can be a sort key or read the outer row, like <c>==</c> (#700).
/// </summary>
public class EqualsOfTheFrameworkTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static class ByName
    {
        public static bool Equals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        public static bool Equals(int a, int b) => a != b;
    }

    // Equal whatever the case, and stored as text.
    public readonly struct Word(string text) : IEquatable<Word>
    {
        public string Text => text;
        public bool Equals(Word other) => string.Equals(Text, other.Text, StringComparison.OrdinalIgnoreCase);
        public override bool Equals(object? other) => other is Word word && Equals(word);
        public override int GetHashCode() => 0;
    }

    public class Order
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Rank { get; set; }
        public int? Opt { get; set; }
        // Stored as twice the value.
        public int Twice { get; set; }
        public int? OptTwice { get; set; }
        public decimal Price { get; set; }
        public DateTime When { get; set; }
        public DateTimeOffset Sent { get; set; }
        public Decimal128 Weight { get; set; }
        public Guid Code { get; set; }
        public double? OptNumber { get; set; }
        public Word Word { get; set; } = new("");
        public List<string> Tags { get; set; } = [];
        public List<Item> Items { get; set; } = [];
    }

    public class Item
    {
        public int Price { get; set; }
        public int? Rank { get; set; }
    }

    private static readonly DateTime s_when = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly Guid s_code = new("3f2504e0-4f89-11d3-9a0c-0305e82c3301");

    private static Order[] Orders()
        =>
        [
            new() { Id = 1, Name = "Rex", Rank = 3, Opt = 1, Twice = 3, OptTwice = 1, Price = 1.5m, When = s_when, Sent = s_when, Weight = 2, Code = s_code, Tags = ["Rex"], Items = [new() { Price = 5, Rank = 3 }] },
            new() { Id = 2, Name = "rex", Rank = 4, Twice = 6, Price = 2, When = s_when.AddDays(1), Sent = s_when.AddDays(1), Weight = 3, Tags = ["rex", "b"], Items = [new() { Price = 5 }, new() { Price = 1, Rank = 4 }] },
            new() { Id = 3, Rank = 3, Opt = 7, Twice = 1, OptTwice = 7, Price = 3, When = s_when, Sent = s_when, Weight = 2, Items = [new() { Price = 0, Rank = 7 }] },
            new() { Id = 4, Name = "Tom", Rank = 9, Opt = 9, Twice = 3, Price = 1.5m, When = s_when, Sent = s_when, Weight = 2 }
        ];

    [Fact]
    public void A_static_Equals_of_the_users_is_refused()
    {
        using var db = CreateContext();
        var name = "rex";

        Refused(() => db.Orders.Where(o => ByName.Equals(o.Name, "rex")).ToList());
        Refused(() => db.Orders.Where(o => !ByName.Equals(o.Name, name)).ToList());
        Refused(() => db.Orders.Where(o => ByName.Equals(o.Rank, 3)).ToList());
        Refused(() => db.Orders.Count(o => ByName.Equals(o.Name, name)));
        Refused(() => db.Orders.OrderBy(o => ByName.Equals(o.Name, name)).ToList());
        Refused(() => db.Orders.Select(o => new { o.Name, o.Rank }).Distinct().Where(r => ByName.Equals(r.Name, name)).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Orders.Where(o => !ByName.Equals(o.Name, name)).ExecuteDelete());
        Assert.Equal(4, db.Orders.Count());
        // EF Core makes a Contains of these by the name of the method.
        string?[] names = ["REX"];
        Refused(() => db.Orders.Where(o => names.Any(n => ByName.Equals(n, o.Name))).ToList());
        Refused(() => db.Orders.Where(o => o.Tags.Any(t => ByName.Equals(t, "REX"))).ToList());
        Refused(() => db.Orders.Where(o => o.Tags.Any(t => ByName.Equals("REX", t))).ToList());
        Refused(() => db.Orders.Where(o => !o.Tags.Any(t => ByName.Equals(t, name))).ToList());
        Refused(() => db.Orders.Where(o => o.Tags.All(t => !ByName.Equals(t, name))).ToList());
        Refused(() => db.Orders.Where(o => o.Items.Any(i => names.Any(n => ByName.Equals(n, o.Name)))).ToList());
        Refused(() => db.Orders.Where(o => o.Items.Any(i => ByName.Equals(i.Price, 5))).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Orders.Where(o => o.Tags.Any(t => ByName.Equals(t, name))).ExecuteDelete());
        // The framework's still has an index-usable form.
        Assert.Equal([1], db.Orders.Where(o => o.Tags.Any(t => string.Equals(t, "Rex"))).Select(o => o.Id).ToList());
        Assert.Equal([1], db.Orders.Where(o => new[] { "Rex" }.Any(n => string.Equals(n, o.Name))).Select(o => o.Id).ToList());
        // The client runs it.
        Assert.Equal([true, true, false, false], db.Orders.OrderBy(o => o.Id).Select(o => new { Same = ByName.Equals(o.Name, name) }).ToList().Select(r => r.Same));
    }

    // Navigation expansion normalizes a filter by itself.
    [Fact]
    public void A_static_Equals_of_the_users_in_a_query_filter_is_refused()
    {
        string?[] names = ["REX"];
        foreach (var filter in (Expression<Func<Order, bool>>[])
                 [
                     o => ByName.Equals(o.Name, "REX"),
                     o => o.Tags.Any(t => ByName.Equals(t, "REX")),
                     o => o.Tags.All(t => !ByName.Equals(t, "REX")),
                     o => names.Any(n => ByName.Equals(n, o.Name)),
                     o => o.Items.Any(i => names.Any(n => ByName.Equals(n, o.Name)))
                 ])
        {
            using var db = CreateContext(filter);
            Refused(() => db.Orders.ToList());
            Refused(() => db.Orders.Count());
            Assert.Throws<InvalidOperationException>(() => db.Orders.ExecuteDelete());
            Assert.Equal(4, db.Orders.IgnoreQueryFilters().Count());
        }

        using var framework = CreateContext(o => o.Tags.Any(t => string.Equals(t, "Rex")));
        Assert.Equal([1], framework.Orders.Select(o => o.Id).ToList());
    }

    [Fact]
    public void A_static_Equals_of_the_framework()
    {
        var (name, price, when, weight) = ("Rex", 1.5m, s_when, new Decimal128(2));
        DateTimeOffset sent = s_when;
        int? opt = 1, none = null;

        Check(o => string.Equals(o.Name, "Rex"));
        Check(o => string.Equals(o.Name, name));
        Check(o => !string.Equals(o.Name, name));
        Check(o => string.Equals(name, o.Name));
        Check(o => decimal.Equals(o.Price, 1.5m));
        Check(o => decimal.Equals(o.Price, price));
        Check(o => DateTime.Equals(o.When, when));
        Check(o => DateTimeOffset.Equals(o.Sent, sent));
        Check(o => Decimal128.Equals(o.Weight, weight));
        Check(o => Nullable.Equals(o.Opt, opt));
        Check(o => Nullable.Equals(o.Opt, none));
        Check(o => Equals(o.Name, name));
        Check(o => Equals(o.Rank, 3));
        Check(o => Equals(o.Code, s_code));
    }

    [Fact]
    public void An_Equals_as_a_sort_key()
    {
        var (name, rank) = ("Rex", 3);

        CheckOrder(o => o.Rank.Equals(3));
        CheckOrder(o => o.Rank.Equals(rank));
        CheckOrder(o => !o.Rank.Equals(3));
        CheckOrder(o => o.Opt.Equals(1));
        CheckOrder(o => o.Opt.Equals(null));
        CheckOrder(o => o.Price.Equals(1.5m));
        CheckOrder(o => o.When.Equals(s_when));
        CheckOrder(o => o.Code.Equals(s_code));
        CheckOrder(o => Equals(o.Name, name));
        CheckOrder(o => string.Equals(o.Name, name));
        CheckOrder(o => o.Twice.Equals(3));
        CheckOrder(o => o.Twice.Equals(rank));

        // Their Equals isn't what the server would compare, and two nulls of different types are equal.
        using var db = CreateContext();
        Word word = new("REX");
        Refused(() => db.Orders.OrderBy(o => o.Word.Equals(word)).ToList());
        Refused(() => db.Orders.OrderBy(o => Equals(o.Word, word)).ToList());
        Refused(() => db.Orders.OrderBy(o => o.Opt.Equals(o.OptNumber)).ToList());
    }

    [Fact]
    public void The_outer_row_in_a_condition_on_the_elements()
    {
        List<int> ids = [3, 9];
        List<int?> nullableIds = [7, null];
        int[] none = [];

        Check(o => o.Items.Any(i => o.Opt.HasValue && i.Price > 1));
        Check(o => o.Items.Any(i => !o.Opt.HasValue && i.Price > 1));
        Check(o => o.Items.All(i => o.Opt.HasValue || i.Price > 1));
        Check(o => o.Items.Count(i => o.Opt.HasValue && i.Price > 1) == 1);
        Check(o => o.Items.Any(i => o.OptTwice.HasValue && i.Price > 1));

        Check(o => o.Items.Any(i => ids.Contains(o.Rank)));
        Check(o => o.Items.Any(i => ids.Contains(o.Rank) && i.Price > 1));
        Check(o => o.Items.Any(i => !ids.Contains(o.Rank) && i.Price > 1));
        Check(o => o.Items.All(i => ids.Contains(o.Rank)));
        Check(o => o.Items.Any(i => none.Contains(o.Rank)));
        Check(o => o.Items.Any(i => nullableIds.Contains(o.Opt)));
        Check(o => o.Items.Any(i => new[] { 3, 4 }.Contains(o.Rank) && i.Rank == o.Rank));
        Check(o => o.Items.Any(i => new[] { "Rex", null }.Contains(o.Name) && i.Price > 1));
        using var db = CreateContext();
        Refused(() => db.Orders.Where(o => o.Items.Any(i => ids.Contains(o.Twice))).ToList());
        Refused(() => db.Orders.Where(o => o.Items.Any(i => nullableIds.Contains(o.OptTwice))).ToList());
    }

    private void Check(Expression<Func<Order, bool>> condition)
    {
        using var db = CreateContext();
        var expected = Orders().Where(condition.Compile()).Select(o => o.Id);
        Assert.Equal(expected, db.Orders.Where(condition).Select(o => o.Id).ToList().Order());
        Assert.Equal(expected.Count(), db.Orders.Count(condition));
    }

    private void CheckOrder(Expression<Func<Order, bool>> key)
    {
        using var db = CreateContext();
        Assert.Equal(Orders().OrderBy(key.Compile()).ThenBy(o => o.Id).Select(o => o.Id), db.Orders.OrderBy(key).ThenBy(o => o.Id).Select(o => o.Id).ToList());
        Assert.Equal(
            Orders().OrderByDescending(key.Compile()).ThenBy(o => o.Id).Select(o => o.Id),
            db.Orders.OrderByDescending(key).ThenBy(o => o.Id).ToList().Select(o => o.Id));
    }

    private static void Refused(Action query)
        => Assert.Throws<NativeTranslationNotSupportedException>(query);

    private Context CreateContext(Expression<Func<Order, bool>>? filter = null)
    {
        var db = new Context(
            filter,
            new DbContextOptionsBuilder().ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        lock (database)
        {
            if (!db.Orders.IgnoreQueryFilters().Any())
            {
                db.AddRange(Orders());
                db.SaveChanges();
                db.ChangeTracker.Clear();
            }
        }

        return db;
    }

    private class Context(Expression<Func<Order, bool>>? filter, DbContextOptions options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection("orders");
                b.Property(o => o.Twice).HasConversion(v => v * 2, v => v / 2);
                b.Property(o => o.OptTwice).HasConversion(new ValueConverter<int, int>(v => v * 2, v => v / 2));
                b.Property(o => o.Word).HasConversion(w => w.Text, t => new Word(t));
                b.OwnsMany(o => o.Items);
                b.HasQueryFilter(filter);
            });
    }
}
