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
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// One item of a group (<c>g.OrderBy(x => x.Id).First().Score</c>) whose property has a converter, and casts of a cast of a converted property (#581).
/// The expected values are written out: the stored ones differ from all of them.
/// </summary>
[XUnitCollection("QueryTests")]
public class GroupItemStoredValueTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Level { None, Low, Mid, High, Top }

    public class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Plain { get; set; }

        /// <summary>Stored as ten times the value.</summary>
        public int Score { get; set; }

        /// <summary>Stored as ten times the value.</summary>
        public int? MaybeScore { get; set; }

        /// <summary>Stored as 0 for true and 1 for false.</summary>
        public bool Flag { get; set; }

        /// <summary>Stored with an exclamation mark.</summary>
        public string Code { get; set; } = "";

        /// <summary>Stored as a Decimal128.</summary>
        public Level Level { get; set; }

        /// <summary>Stored as a Decimal128.</summary>
        public Level? MaybeLevel { get; set; }

        /// <summary>Stored as text.</summary>
        public Level TextLevel { get; set; }

        /// <summary>Stored as an Int32.</summary>
        public Level PlainLevel { get; set; }

        /// <summary>Stored as a binary vector, as many values as the id.</summary>
        [BinaryVector(BinaryVectorDataType.Int8)]
        public byte[] Vector { get; set; } = [];
    }

    // Groups: "a" has the items 1 and 3, "b" has 2 and 4. Item 2 has no optional values.
    private static List<Item> Items()
        => Enumerable.Range(1, 4).Select(i => new Item
        {
            Id = i,
            Name = i % 2 == 1 ? "a" : "b",
            Plain = i,
            Score = i,
            MaybeScore = i == 2 ? null : i,
            Flag = i > 2,
            Code = "c" + i,
            Level = (Level)i,
            MaybeLevel = i == 2 ? null : (Level)i,
            TextLevel = (Level)i,
            PlainLevel = (Level)i,
            Vector = Enumerable.Repeat((byte)7, i).ToArray()
        }).ToList();

    [Fact]
    public void First_and_Last_are_read_through_the_converter()
    {
        using var db = Create();
        var groups = db.Entities.GroupBy(x => x.Name);

        Assert.Equal(
            [("a", 1, 3, false, "c1", Level.Low), ("b", 2, 4, false, "c2", Level.Mid)],
            groups.Select(g => new
                {
                    g.Key,
                    First = g.OrderBy(x => x.Id).First().Score,
                    Last = g.OrderBy(x => x.Id).Last().Score,
                    g.OrderBy(x => x.Id).First().Flag,
                    g.OrderBy(x => x.Id).First().Code,
                    g.OrderBy(x => x.Id).First().Level
                })
                .AsEnumerable().Select(x => (x.Key, x.First, x.Last, x.Flag, x.Code, x.Level)).Order());
        Assert.Equal([1, 2], groups.Select(g => g.OrderBy(x => x.Id).First().Score).AsEnumerable().Order());
        Assert.Equal([3, 4], groups.Select(g => g.OrderBy(x => x.Id).Select(x => x.Score).ElementAt(1)).AsEnumerable().Order());
        Assert.Equal([Level.Low, Level.Mid], groups.Select(g => g.OrderBy(x => x.Id).First().Level).AsEnumerable().Order());
    }

    [Fact]
    public void Distinct_keeps_the_converter()
    {
        using var db = Create();
        var groups = db.Entities.GroupBy(x => x.Name);
        var rows = groups.Select(g => new { g.OrderBy(x => x.Id).First().Score }).Distinct();

        Assert.Equal([1, 2], rows.AsEnumerable().Select(x => x.Score).Order());
        Assert.Equal([2], rows.Where(x => x.Score == 2).AsEnumerable().Select(x => x.Score));
        Assert.Equal([2, 3], rows.Select(x => new { Next = x.Score + 1 }).AsEnumerable().Select(x => x.Next).Order());
        Assert.Equal(
            [null, 1],
            groups.Select(g => new { g.OrderBy(x => x.Id).First().MaybeScore }).Distinct().AsEnumerable().Select(x => x.MaybeScore).Order());
        Assert.Equal(
            ["c1", "c2"], groups.Select(g => new { g.OrderBy(x => x.Id).First().Code }).Distinct().AsEnumerable().Select(x => x.Code).Order());
        Assert.Equal(
            [null, Level.Low],
            groups.Select(g => new { g.OrderBy(x => x.Id).First().MaybeLevel }).Distinct().AsEnumerable().Select(x => x.MaybeLevel).Order());
    }

    [Fact]
    public void Operators_after_the_Select_compare_with_the_stored_form()
    {
        using var db = Create();
        var groups = db.Entities.GroupBy(x => x.Name);
        var rows = groups.Select(g => new { g.Key, g.OrderBy(x => x.Id).First().Code, g.OrderBy(x => x.Id).First().MaybeScore });

        Assert.Equal("b", Assert.Single(rows.Where(x => x.Code == "c2").ToList()).Key);
        Assert.Equal("a", Assert.Single(rows.Where(x => x.MaybeScore == 1).ToList()).Key);
        Assert.Equal(1, rows.Count(x => x.Code != "c2"));
        Assert.Equal(
            [(null, 1), (1, 1)],
            rows.GroupBy(x => x.MaybeScore).Select(g => new { g.Key, Count = g.Count() }).AsEnumerable().Select(x => (x.Key, x.Count)).Order());
        Assert.True(groups.Select(g => g.OrderBy(x => x.Id).First().Code).Contains("c2"));
    }

    // The converter doesn't say that it keeps the order.
    [Fact]
    public void Sorts_and_aggregates_of_a_custom_form_are_refused()
    {
        using var db = Create();
        var groups = db.Entities.GroupBy(x => x.Name);
        var rows = groups.Select(g => new { g.OrderBy(x => x.Id).First().MaybeScore });

        Assert.Throws<NativeTranslationNotSupportedException>(() => rows.Max(x => x.MaybeScore));
        Assert.Throws<NativeTranslationNotSupportedException>(() => rows.Sum(x => x.MaybeScore));
        Assert.Throws<NativeTranslationNotSupportedException>(() => rows.OrderBy(x => x.MaybeScore).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => rows.Where(x => x.MaybeScore > 0).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => groups.Select(g => g.OrderBy(x => x.Id).First().Score).Max());
        Assert.Equal(Level.Low, groups.Select(g => new { g.OrderBy(x => x.Id).First().MaybeLevel }).Max(x => x.MaybeLevel));
    }

    [Fact]
    public void A_group_without_such_an_item_has_null_also_for_a_required_property()
    {
        using var db = Create();

        Assert.Equal(
            [("a", null, null, null), ("b", 4, "c4", Level.Top)],
            db.Entities.GroupBy(x => x.Name)
                .Select(g => new
                {
                    g.Key,
                    Score = g.Where(x => x.Id > 3).OrderBy(x => x.Id).Select(x => (int?)x.Score).FirstOrDefault(),
                    Code = g.Where(x => x.Id > 3).OrderBy(x => x.Id).Select(x => x.Code).FirstOrDefault(),
                    Level = g.Where(x => x.Id > 3).OrderBy(x => x.Id).Select(x => (Level?)x.Level).FirstOrDefault()
                })
                .AsEnumerable().Select(x => (x.Key, x.Score, x.Code, x.Level)).Order());
    }

    // .NET throws for First() without an element.
    [Fact]
    public void First_of_no_items_throws()
    {
        using var db = Create();
        var groups = db.Entities.GroupBy(x => x.Name);

        Assert.Throws<InvalidOperationException>(
            () => groups.Select(g => new { g.Where(x => x.Id > 3).OrderBy(x => x.Id).First().Code }).ToList());
        Assert.Throws<InvalidOperationException>(
            () => groups.Select(g => new { g.Where(x => x.Id > 3).OrderBy(x => x.Id).First().Score }).ToList());
    }

    // The property is required, but the value of a group without such an item is null.
    [Fact]
    public void Filters_after_a_Distinct_of_a_single_value_see_the_null_of_a_missing_item()
    {
        using var db = Create();
        var groups = db.Entities.GroupBy(x => x.Name);
        var plain = groups.Select(g => g.Where(x => x.Id > 3).OrderBy(x => x.Id).Select(x => (int?)x.Plain).FirstOrDefault()).Distinct();
        var scores = groups.Select(g => g.Where(x => x.Id > 3).OrderBy(x => x.Id).Select(x => (int?)x.Score).FirstOrDefault()).Distinct();

        foreach (var values in new[] { plain, scores })
        {
            Assert.Equal([null, 4], values.AsEnumerable().Order());
            Assert.Equal([null], values.Where(x => x == null).ToList());
            Assert.Equal([4], values.Where(x => x != null).ToList());
            Assert.Equal([4], values.Where(x => x == 4).ToList());
            Assert.Equal([null], values.Where(x => x != 4).ToList());
            Assert.Equal(1, values.Count(x => x.HasValue));
            Assert.True(values.Contains(4));
            Assert.False(values.Contains(40));
        }

        Assert.Equal([4], plain.Where(x => x > 1).ToList());
        Assert.Empty(plain.Where(x => x < 4).ToList());
    }

    [Fact]
    public void A_binary_vector_is_read_as_its_values()
    {
        using var db = Create();
        var groups = db.Entities.GroupBy(x => x.Name);

        Assert.Equal(
            [(1, 1), (2, 2)],
            groups.Select(g => new { g.OrderBy(x => x.Id).First().Vector, g.OrderBy(x => x.Id).First().Id })
                .AsEnumerable().Select(x => (x.Id, x.Vector.Length)).Order());
        // The server would count the bytes of the header too.
        Assert.Throws<NativeTranslationNotSupportedException>(() => groups.Select(g => new { g.OrderBy(x => x.Id).First().Vector.Length }).ToList());
    }

    [Fact]
    public void A_value_in_a_nested_object_is_read_through_the_converter()
    {
        using var db = Create();

        Assert.Equal(
            [("c1", 1), ("c2", null)],
            db.Entities.GroupBy(x => x.Name)
                .Select(g => new { Inner = new { g.OrderBy(x => x.Id).First().Code, g.OrderBy(x => x.Id).First().MaybeScore } })
                .AsEnumerable().Select(x => (x.Inner.Code, x.Inner.MaybeScore)).Order());
    }

    // All rows are read as the first side stores them.
    [Fact]
    public void Set_operations_need_values_that_are_stored_alike()
    {
        using var db = Create();
        var firsts = db.Entities.GroupBy(x => x.Name).Select(g => new { Value = g.OrderBy(x => x.Id).First().Score });

        Assert.Equal(
            [1, 1, 2, 2, 3, 4], firsts.Concat(db.Entities.Select(x => new { Value = x.Score })).AsEnumerable().Select(x => x.Value).Order());
        Assert.Equal([1, 2, 3, 4], db.Entities.Select(x => new { Value = x.Score }).Union(firsts).AsEnumerable().Select(x => x.Value).Order());
        Assert.Throws<NativeTranslationNotSupportedException>(() => firsts.Concat(db.Entities.Select(x => new { Value = x.Plain })).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Select(x => new { Value = x.Plain }).Union(firsts).ToList());
        // A constant is stored as its type is by default. The same goes for a converted property that isn't in a group.
        Assert.Throws<NativeTranslationNotSupportedException>(() => firsts.Concat(db.Entities.Select(x => new { Value = 5 })).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Entities.Select(x => new { Value = x.Score }).Concat(db.Entities.Select(x => new { Value = 5 })).ToList());
        var levels = db.Entities.GroupBy(x => x.Name).Select(g => new { Value = g.OrderBy(x => x.Id).First().TextLevel });
        Assert.Throws<NativeTranslationNotSupportedException>(() => levels.Concat(db.Entities.Select(x => new { Value = Level.High })).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Entities.Select(x => new { Value = x.TextLevel }).Concat(db.Entities.Select(x => new { Value = Level.High })).ToList());
    }

    [Fact]
    public void A_cast_of_a_cast_is_not_that_of_the_property()
    {
        using var db = Create();
        var items = db.Entities;

        Assert.Equal([1m, 2m, 3m, 4m], items.OrderBy(x => x.Id).Select(x => (decimal?)(int?)x.Level).ToList());
        Assert.Equal([1m, null, 3m, 4m], items.OrderBy(x => x.Id).Select(x => (decimal?)(int?)x.MaybeLevel).ToList());
        Assert.Equal([null, 1m, 3m, 4m], items.Select(x => (decimal?)(int?)x.MaybeLevel).Distinct().AsEnumerable().Order());
        Assert.Equal(
            [null, 1m, 3m, 4m],
            items.Select(x => new { Value = (decimal?)(long?)x.MaybeLevel }).Distinct().AsEnumerable().Select(x => x.Value).Order());
        Assert.Equal(
            [1m, 1m, 2m, 2m, 3m, 3m, 4m, 4m],
            items.Select(x => (decimal?)(int?)x.Level).Concat(items.Select(x => (decimal?)(int?)x.Level)).AsEnumerable().Order());

        // Also without a converter.
        Assert.Equal([1m, 2m, 3m, 4m], items.OrderBy(x => x.Id).Select(x => (decimal)(decimal)x.Plain).ToList());
        Assert.Equal([1m, 2m, 3m, 4m], items.OrderBy(x => x.Id).Select(x => (decimal)(decimal?)x.Plain).ToList());
        Assert.Equal([1m, 2m, 3m, 4m], items.OrderBy(x => x.Id).Select(x => (decimal)(decimal)x.PlainLevel).ToList());
    }

    private SingleEntityDbContext<Item> Create([System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var db = SingleEntityDbContext.Create(
            database.OpenCollection<Item>(name),
            modelBuilderAction: mb =>
            {
                var item = mb.Entity<Item>();
                item.Property(x => x.Id).ValueGeneratedNever();
                item.Property(x => x.Score).HasConversion(v => v * 10, v => v / 10);
                item.Property(x => x.MaybeScore).HasConversion(new ValueConverter<int, int>(v => v * 10, v => v / 10));
                item.Property(x => x.Flag).HasConversion(v => v ? 0 : 1, v => v == 0);
                item.Property(x => x.Code).HasConversion(v => v + "!", v => v.TrimEnd('!'));
                item.Property(x => x.Level).HasConversion<decimal>();
                item.Property(x => x.MaybeLevel).HasConversion<decimal?>();
                item.Property(x => x.TextLevel).HasConversion<string>();
            },
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });
        db.Entities.AddRange(Items());
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return db;
    }
}
