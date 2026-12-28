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
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A list of a group's whole elements (<c>g.ToList()</c>, <c>g.OrderBy(..).Skip(1).Take(2)</c>) is collected with <c>$push: "$$ROOT"</c> and each
/// document is read back as an entity, as an entity query reads it.
/// </summary>
public class NativeGroupByElementListTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Item
    {
        public int Id { get; set; }
        public string Category { get; set; } = "";
        public int Amount { get; set; }
        public DateTime When { get; set; }
        public Detail Detail { get; set; } = new();
    }

    private class Detail
    {
        public string Note { get; set; } = "";
    }

    private static Item[] Seed() =>
    [
        Create(1, "A", 10),
        Create(2, "A", 40),
        Create(3, "A", 25),
        Create(4, "A", 30),
        Create(5, "B", 7),
        Create(6, "B", 90),
        Create(7, "C", 55),
    ];

    private static Item Create(int id, string category, int amount)
        => new()
        {
            Id = id,
            Category = category,
            Amount = amount,
            When = new DateTime(2020, 1, id, 12, 0, 0, DateTimeKind.Utc),
            Detail = new Detail { Note = "note" + id }
        };

    private SingleEntityDbContext<Item> CreateContext(string name)
    {
        var collectionName = TemporaryDatabaseFixtureBase.CreateCollectionName(name) + Guid.NewGuid().ToString("N")[..8];
        var collection = database.OpenCollection<Item>(collectionName);
        Action<ModelBuilder> model = mb => mb.Entity<Item>(b =>
        {
            b.Property(e => e.Amount).HasElementName("qty");
            b.OwnsOne(e => e.Detail);
        });

        using (var seed = SingleEntityDbContext.Create(collection, model))
        {
            seed.Entities.AddRange(Seed());
            seed.SaveChanges();
        }

        return SingleEntityDbContext.Create(
            collection,
            model,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });
    }

    private static List<string> Describe(IEnumerable<Item> items)
        => items.Select(i => $"{i.Id} {i.Category} {i.Amount} {i.When:O} {i.Detail.Note}").ToList();

    [Fact]
    public void Paged_elements_are_read_as_entities()
    {
        Assert.SkipUnless(database.TestServer.SupportsSortArray, "Sorting the elements needs $sortArray (server 5.2+).");

        using var db = CreateContext(nameof(Paged_elements_are_read_as_entities));

        var result = db.Entities
            .GroupBy(e => e.Category)
            .OrderBy(g => g.Key)
            .Select(g => new { g.Key, Items = g.OrderBy(e => e.Amount).Skip(1).Take(2) })
            .ToList();

        var expected = Seed()
            .GroupBy(e => e.Category)
            .OrderBy(g => g.Key)
            .Select(g => new { g.Key, Items = g.OrderBy(e => e.Amount).Skip(1).Take(2) })
            .ToList();

        Assert.Equal(expected.Select(g => g.Key), result.Select(g => g.Key));
        Assert.Equal(expected.Select(g => Describe(g.Items)), result.Select(g => Describe(g.Items)));
    }

    [Fact]
    public void All_elements_are_read_as_entities()
    {
        using var db = CreateContext(nameof(All_elements_are_read_as_entities));

        var result = db.Entities
            .GroupBy(e => e.Category)
            .OrderBy(g => g.Key)
            .Select(g => new { g.Key, Items = g.ToList() })
            .ToList();

        Assert.Equal(
            Seed().GroupBy(e => e.Category).Select(g => Describe(g)),
            result.Select(g => Describe(g.Items.OrderBy(i => i.Id))));
    }

    [Fact]
    public void A_bare_list_and_an_array_of_elements_are_read_as_entities()
    {
        Assert.SkipUnless(database.TestServer.SupportsSortArray, "Sorting the elements needs $sortArray (server 5.2+).");

        using var db = CreateContext(nameof(A_bare_list_and_an_array_of_elements_are_read_as_entities));

        var lists = db.Entities.GroupBy(e => e.Category).OrderBy(g => g.Key).Select(g => g.OrderBy(e => e.Id).ToList()).ToList();
        var arrays = db.Entities.GroupBy(e => e.Category).OrderBy(g => g.Key)
            .Select(g => new { Items = g.OrderBy(e => e.Id).Take(2).ToArray() }).ToList();

        Assert.Equal(new[] { "1,2,3,4", "5,6", "7" }, lists.Select(l => string.Join(",", l.Select(i => i.Id))));
        Assert.Equal(new[] { "1,2", "5,6", "7" }, arrays.Select(a => string.Join(",", a.Items.Select(i => i.Id))));
    }

    [Fact]
    public void Distinct_elements_keep_their_order()
    {
        Assert.SkipUnless(database.TestServer.SupportsSortArray, "Sorting the elements needs $sortArray (server 5.2+).");

        using var db = CreateContext(nameof(Distinct_elements_keep_their_order));

        var result = db.Entities
            .GroupBy(e => e.Category)
            .OrderBy(g => g.Key)
            .Select(g => new { g.Key, Items = g.OrderByDescending(e => e.Amount).Skip(1).Take(5).Distinct().ToList() })
            .ToList();

        Assert.Equal(
            new[] { "4,3,1", "5", "" },
            result.Select(g => string.Join(",", g.Items.Select(i => i.Id))));
    }

    [Fact]
    public void Elements_are_tracked_and_resolve_to_the_tracked_instance()
    {
        Assert.SkipUnless(database.TestServer.SupportsSortArray, "Sorting the elements needs $sortArray (server 5.2+).");

        using var db = CreateContext(nameof(Elements_are_tracked_and_resolve_to_the_tracked_instance));
        var tracked = db.Entities.Single(e => e.Id == 2);

        var result = db.Entities
            .GroupBy(e => e.Category)
            .OrderBy(g => g.Key)
            .Select(g => new { g.Key, Items = g.OrderByDescending(e => e.Amount).Take(1).ToList() })
            .ToList();

        Assert.Same(tracked, result[0].Items[0]);
        Assert.Equal(EntityState.Unchanged, db.Entry(result[1].Items[0]).State);
        Assert.Equal(3, db.ChangeTracker.Entries<Item>().Count());
    }

    [Fact]
    public void Elements_of_a_no_tracking_query_are_not_tracked()
    {
        Assert.SkipUnless(database.TestServer.SupportsSortArray, "Sorting the elements needs $sortArray (server 5.2+).");

        using var db = CreateContext(nameof(Elements_of_a_no_tracking_query_are_not_tracked));

        var result = db.Entities.AsNoTracking()
            .GroupBy(e => e.Category)
            .Select(g => new { g.Key, Items = g.OrderBy(e => e.Amount).Take(1).ToList() })
            .ToList();

        Assert.Equal(3, result.Count);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void Elements_of_derived_types_are_read_as_those_types()
    {
        Assert.SkipUnless(database.TestServer.SupportsSortArray, "Sorting the elements needs $sortArray (server 5.2+).");

        var collectionName = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(Elements_of_derived_types_are_read_as_those_types))
                             + Guid.NewGuid().ToString("N")[..8];
        var collection = database.OpenCollection<Animal>(collectionName);
        Action<ModelBuilder> model = mb => mb.Entity<Dog>().HasBaseType<Animal>();
        using var db = SingleEntityDbContext.Create(
            collection, model, optionsBuilderAction: b => new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly));
        db.AddRange(
            new Animal { Id = 1, Home = "A" },
            new Dog { Id = 2, Home = "A", Tricks = 3 });
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var result = db.Entities.GroupBy(e => e.Home).Select(g => new { g.Key, Items = g.OrderBy(e => e.Id).ToList() }).ToList();

        var items = Assert.Single(result).Items;
        Assert.Equal(typeof(Animal), items[0].GetType());
        Assert.Equal(3, Assert.IsType<Dog>(items[1]).Tricks);
    }

    // Elements of another collection would need a $lookup for each, which is not done: refused, not returned without them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Elements_that_include_another_collection_are_not_answered_natively(bool autoInclude)
    {
        var collectionName = TemporaryDatabaseFixtureBase.CreateCollectionName(
            nameof(Elements_that_include_another_collection_are_not_answered_natively)) + Guid.NewGuid().ToString("N")[..8];
        var collection = database.OpenCollection<Parent>(collectionName);
        Action<ModelBuilder> model = mb =>
        {
            mb.Entity<Child>().ToCollection(collectionName + "_children");
            if (autoInclude)
                mb.Entity<Parent>().Navigation(e => e.Children).AutoInclude();
        };
        using var db = SingleEntityDbContext.Create(
            collection, model, optionsBuilderAction: b => new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly));
        db.Add(new Parent { Id = 1, Home = "A", Children = [new Child { Id = 1 }] });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        IQueryable<Parent> source = autoInclude ? db.Entities : db.Entities.Include(e => e.Children);

        Assert.Throws<NativeTranslationNotSupportedException>(
            () => source.GroupBy(e => e.Home).Select(g => new { g.Key, Items = g.ToList() }).ToList());
    }

    [Fact]
    public void A_list_of_elements_inside_a_nested_object_is_not_answered_natively()
    {
        using var db = CreateContext(nameof(A_list_of_elements_inside_a_nested_object_is_not_answered_natively));

        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Entities.GroupBy(e => e.Category).Select(g => new { g.Key, Inner = new { Items = g.ToList() } }).ToList());
    }

    // The rows can repeat after a Concat, so a Distinct over them could not be left out.
    [Fact]
    public void Elements_after_a_concat_are_not_answered_natively()
    {
        using var db = CreateContext(nameof(Elements_after_a_concat_are_not_answered_natively));

        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Entities.Where(e => e.Id < 3).Concat(db.Entities.Where(e => e.Id < 3))
                .GroupBy(e => e.Category)
                .Select(g => new { g.Key, Items = g.Distinct().ToList() })
                .ToList());
    }

    private class Animal
    {
        public int Id { get; set; }
        public string Home { get; set; } = "";
    }

    private class Dog : Animal
    {
        public int Tricks { get; set; }
    }

    private class Parent
    {
        public int Id { get; set; }
        public string Home { get; set; } = "";
        public List<Child> Children { get; set; } = [];
    }

    private class Child
    {
        public int Id { get; set; }
        public int ParentId { get; set; }
    }
}
