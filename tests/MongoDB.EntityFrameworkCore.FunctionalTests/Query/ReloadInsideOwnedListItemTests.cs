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
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Reload</c> and <c>GetDatabaseValues</c> of an owned entity inside an item of an owned list. EF Core finds it by a key that is not stored: the
/// key of the root and the position in each list on the way (#446). <see cref="ReloadOwnedEntityTests"/> has the ones directly below the root.
/// </summary>
public class ReloadInsideOwnedListItemTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Order<TKey>
    {
        public TKey Id { get; set; } = default!;
        public List<Line> Lines { get; set; } = [];
        public Shipping? Shipping { get; set; }
    }

    private class Shipping
    {
        public string Name { get; set; } = null!;
        public List<Line> Lines { get; set; } = [];
    }

    private class Line
    {
        public string Name { get; set; } = null!;
        public Product? Product { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    private class Product
    {
        public string Name { get; set; } = null!;
        public Maker? Maker { get; set; }
        public List<Part> Extras { get; set; } = [];
    }

    private class Part
    {
        public string Name { get; set; } = null!;
        public Maker? Maker { get; set; }
        public List<Maker> Makers { get; set; } = [];
    }

    private class Maker
    {
        public string Name { get; set; } = null!;
    }

    private static readonly (string Name, Func<List<Line>, object> Get)[] Places =
    [
        ("item", l => l[1]),
        ("reference", l => l[1].Product!),
        ("reference of a reference", l => l[1].Product!.Maker!),
        ("list item", l => l[1].Parts[1]),
        ("list item of a reference", l => l[1].Product!.Extras[1]),
        ("reference of a list item", l => l[1].Parts[1].Maker!),
        ("list item of a list item", l => l[1].Parts[1].Makers[1]),
        ("list item of a list item of a reference", l => l[1].Product!.Extras[1].Makers[1])
    ];

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly, false)]
    [InlineData(MongoQueryProvider.NativeOnly, true)]
    [InlineData(MongoQueryProvider.Native, false)]
    [InlineData(MongoQueryProvider.Native, true)]
    public Task Owner_with_int_key(MongoQueryProvider mode, bool async) => ReloadsEverywhere(1, 2, mode, async);

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public Task Owner_with_string_key(MongoQueryProvider mode) => ReloadsEverywhere("one", "two", mode, async: false);

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public Task Owner_with_guid_key(MongoQueryProvider mode) => ReloadsEverywhere(Guid.NewGuid(), Guid.NewGuid(), mode, async: false);

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public Task Owner_with_ObjectId_key(MongoQueryProvider mode)
        => ReloadsEverywhere(ObjectId.GenerateNewId(), ObjectId.GenerateNewId(), mode, async: false);

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public Task Owner_with_converted_key(MongoQueryProvider mode)
        => ReloadsEverywhere("one", "two", mode, async: false, b => b.Property(o => o.Id).HasConversion(s => "x" + s, s => s.Substring(1)));

    private async Task ReloadsEverywhere<TKey>(
        TKey key, TKey otherKey, MongoQueryProvider mode, bool async, Action<EntityTypeBuilder<Order<TKey>>>? configure = null)
        where TKey : notnull
    {
        var collection = database.NewCollection<Order<TKey>>("ReloadInside" + Guid.NewGuid().ToString("N"));
        using (var db = Create(collection, mode, configure))
        {
            db.Add(NewOrder(otherKey, "other"));
            db.Add(NewOrder(key, "this"));
            db.SaveChanges();
        }

        var failures = new List<string>();
        using (var db = Create(collection, mode, configure))
        {
            var order = db.Entities.AsEnumerable().Single(o => o.Id.Equals(key));
            foreach (var (below, lines) in new[] { ("root", order.Lines), ("reference of the root", order.Shipping!.Lines) })
            {
                foreach (var (name, get) in Places)
                {
                    try
                    {
                        var entry = db.Entry(get(lines));
                        var stored = entry.CurrentValues["Name"];
                        entry.Property("Name").CurrentValue = "changed";

                        var values = async ? await entry.GetDatabaseValuesAsync() : entry.GetDatabaseValues();
                        Assert.NotNull(values);
                        Assert.All(values.Properties, p => Assert.Equal(p.Name == "Name" ? stored : entry.CurrentValues[p.Name], values[p.Name]));

                        await Reload(entry, async);
                        Assert.Equal(EntityState.Unchanged, entry.State);
                        Assert.Equal(stored, entry.CurrentValues["Name"]);
                    }
                    catch (Exception e)
                    {
                        failures.Add($"{name}, below the {below}: {e.GetType().Name} {string.Join(" ", e.Message.Split('\n')).Trim()}");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public async Task What_was_reloaded_is_not_erased_by_the_next_save(MongoQueryProvider mode)
    {
        var collection = Seed(nameof(What_was_reloaded_is_not_erased_by_the_next_save) + mode, mode);
        using (var db = Create<int>(collection, mode))
        {
            var line = db.Entities.Single(o => o.Id == 1).Lines[1];
            await Reload(db.Entry(line.Product!.Maker!), async: false);
            line.Name = "renamed";
            db.SaveChanges();
        }

        using (var db = Create<int>(collection, mode))
        {
            var line = db.Entities.Single(o => o.Id == 1).Lines[1];
            Assert.Equal("renamed", line.Name);
            Assert.Equal("this.2.product.maker", line.Product!.Maker!.Name);
        }
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public async Task What_is_gone_has_no_database_values(MongoQueryProvider mode)
    {
        await IsGone("reference", l => l[1].Product!, l => l[1].Product = null);
        await IsGone("reference of a reference", l => l[1].Product!.Maker!, l => l[1].Product!.Maker = null);
        await IsGone("reference of a reference that is gone", l => l[1].Product!.Maker!, l => l[1].Product = null);
        await IsGone("list item", l => l[1].Parts[1], l => l[1].Parts.RemoveAt(1));
        await IsGone("list item of an item that is gone", l => l[1].Parts[1], l => l.RemoveAt(1));
        await IsGone("list item of a reference that is gone", l => l[1].Product!.Extras[1], l => l[1].Product = null);
        await IsGone("reference of an item that is gone", l => l[1].Product!, l => l.RemoveAt(1));
        await IsGone("reference of a list item", l => l[1].Parts[1].Maker!, l => l[1].Parts[1].Maker = null);

        async Task IsGone(string name, Func<List<Line>, object> get, Action<List<Line>> remove)
        {
            var collection = Seed("Gone" + Guid.NewGuid().ToString("N"), mode);
            using var db = Create<int>(collection, mode);
            var entry = db.Entry(get(db.Entities.Single(o => o.Id == 1).Lines));
            using (var other = Create<int>(collection, mode))
            {
                remove(other.Entities.Single(o => o.Id == 1).Lines);
                other.SaveChanges();
            }

            Assert.True(entry.GetDatabaseValues() is null, name);
            await Reload(entry, async: false);
            Assert.True(entry.State == EntityState.Detached, name);
        }
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Entity_is_found_after_earlier_items_were_removed(MongoQueryProvider mode)
    {
        using var db = Create<int>(Seed(nameof(Entity_is_found_after_earlier_items_were_removed) + mode, mode), mode);
        var lines = db.Entities.Single(o => o.Id == 1).Lines;
        lines.RemoveAt(0);
        lines[0].Parts.RemoveAt(0);
        db.SaveChanges();

        Assert.Equal("this.2.product", db.Entry(lines[0].Product!).GetDatabaseValues()!["Name"]);
        Assert.Equal("this.2.part2", db.Entry(lines[0].Parts[0]).GetDatabaseValues()!["Name"]);
        Assert.Equal("this.2.part2.maker", db.Entry(lines[0].Parts[0].Maker!).GetDatabaseValues()!["Name"]);
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Entity_that_is_not_stored_yet_has_no_database_values(MongoQueryProvider mode)
    {
        using var db = Create<int>(Seed(nameof(Entity_that_is_not_stored_yet_has_no_database_values) + mode, mode), mode);
        var lines = db.Entities.Single(o => o.Id == 1).Lines;
        lines.Add(new Line { Name = "new", Product = new Product { Name = "new" }, Parts = [new Part { Name = "new" }] });
        lines[1].Parts.Add(new Part { Name = "new", Maker = new Maker { Name = "new" } });
        db.ChangeTracker.DetectChanges();

        Assert.Null(db.Entry(lines[2].Product!).GetDatabaseValues());
        Assert.Null(db.Entry(lines[2].Parts[0]).GetDatabaseValues());
        Assert.Null(db.Entry(lines[1].Parts[2]).GetDatabaseValues());
        Assert.Null(db.Entry(lines[1].Parts[2].Maker!).GetDatabaseValues());
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Key_without_a_position_is_refused(MongoQueryProvider mode)
    {
        // The key of a maker has another name for each of its owners, and none of them is stored. The fallback to driver LINQ found nothing.
        using var db = Create<int>(Seed(nameof(Key_without_a_position_is_refused) + mode, mode), mode);
        var lines = db.Entities.SelectMany(o => o.Lines);

        Assert.ThrowsAny<InvalidOperationException>(
            () => lines.Where(l => EF.Property<int>(l.Product!.Maker!, "ProductLineOrderId") == 1).Select(l => l.Name).ToList());
        Assert.ThrowsAny<InvalidOperationException>(
            () => lines.SelectMany(l => l.Parts).Where(p => EF.Property<int>(p, "Id") == 2).Select(p => p.Name).ToList());
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Key_below_an_item_in_other_conditions(MongoQueryProvider mode)
    {
        // The second line of order 2 has no product, so that product has no key.
        var collection = Seed(nameof(Key_below_an_item_in_other_conditions) + mode, mode);
        using var db = Create<int>(collection, mode);
        db.Entities.Single(o => o.Id == 2).Lines[1].Product = null;
        db.SaveChanges();
        var lines = db.Entities.OrderBy(o => o.Id).SelectMany(o => o.Lines);

        Assert.Equal(["this.2"], lines.Where(l => EF.Property<int>(l.Product!, "LineId") == 2).Select(l => l.Name).ToList());
        Assert.Equal(
            ["other.1"],
            lines.Where(l => EF.Property<int>(l.Product!, "LineId") == 1 && EF.Property<int>(l.Product!, "LineOrderId") != 1)
                .Select(l => l.Name).ToList());
        Assert.Equal(["other.2"], lines.Where(l => EF.Property<int>(l, "Id") == 2 && EF.Property<int>(l.Product!, "LineOrderId") != 1).Select(l => l.Name).ToList());
        Assert.Empty(lines.Where(l => EF.Property<int>(l, "Id") == 2 && EF.Property<int>(l.Product!, "LineOrderId") == 2).Select(l => l.Name).ToList());
        Assert.Equal(["other.2"], lines.Where(l => EF.Property<int>(l, "Id") == 2 && EF.Property<int?>(l.Product!, "LineId") == null).Select(l => l.Name).ToList());
        Assert.Equal(["this.2"], lines.Where(l => EF.Property<int>(l, "Id") == 2 && EF.Property<int?>(l.Product!, "LineId") != null).Select(l => l.Name).ToList());
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Member_of_a_key_below_an_item(MongoQueryProvider mode)
    {
        // The second line has no product, so that product has no key. The fallback to driver LINQ would read a field that is never there.
        using var db = Create<int>(Seed(nameof(Member_of_a_key_below_an_item) + mode, mode), mode);
        db.Entities.Single(o => o.Id == 1).Lines[1].Product = null;
        db.SaveChanges();

        Assert.Equal([false], ReadOrRefuse(Line(2).Select(l => EF.Property<int?>(l.Product!, "LineId").HasValue)) ?? [false]);
        Assert.Equal([true], ReadOrRefuse(Line(1).Select(l => EF.Property<int?>(l.Product!, "LineId").HasValue)) ?? [true]);
        Assert.Equal([1], ReadOrRefuse(Line(1).Select(l => EF.Property<int?>(l.Product!, "LineId")!.Value)) ?? [1]);
        Assert.Equal([2], ReadOrRefuse(Line(2).Select(l => EF.Property<int?>(l, "Id")!.Value)) ?? [2]);
        Assert.Equal(
            [2],
            ReadOrRefuse(
                db.Entities.SelectMany(o => o.Lines).SelectMany(l => l.Parts)
                    .Where(p => EF.Property<int>(p, "LineOrderId") == 1 && EF.Property<int>(p, "LineId") == 1 && EF.Property<int>(p, "Id") == 2)
                    .Select(p => EF.Property<int?>(p.Maker!, "PartId")!.Value)) ?? [2]);

        IQueryable<Line> Line(int position)
            => db.Entities.SelectMany(o => o.Lines).Where(l => EF.Property<int>(l, "OrderId") == 1 && EF.Property<int>(l, "Id") == position);

        // A refused query is fine, a wrong value isn't.
        static List<T>? ReadOrRefuse<T>(IQueryable<T> query)
        {
            try
            {
                return query.ToList();
            }
            catch (InvalidOperationException e) when (e.Message.Contains("could not be translated"))
            {
                return null;
            }
        }
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Reference_without_an_element_in_the_document_has_no_database_values(MongoQueryProvider mode)
    {
        // The provider stores null for a missing reference, but another writer may leave it out.
        var collection = Seed(nameof(Reference_without_an_element_in_the_document_has_no_database_values) + mode, mode);
        using var db = Create<int>(collection, mode);
        var line = db.Entities.Single(o => o.Id == 1).Lines[1];
        Assert.Equal(1, collection.Raw.UpdateOne("{ _id: 1 }", "{ $unset: { 'Lines.1.Product': 1 } }").ModifiedCount);

        Assert.Null(db.Entry(line.Product!).GetDatabaseValues());
        Assert.Null(db.Entry(line.Product!.Maker!).GetDatabaseValues());
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Keys_of_two_references_that_may_be_missing_are_not_compared(MongoQueryProvider mode)
    {
        // Two missing keys are equal, which the condition that both are there would get wrong.
        using var db = Create<int>(Seed(nameof(Keys_of_two_references_that_may_be_missing_are_not_compared) + mode, mode), mode);
        var lines = db.Entities.SelectMany(o => o.Lines);

        Assert.ThrowsAny<InvalidOperationException>(
            () => lines.Where(
                    l => EF.Property<int>(l, "Id") == 2
                         && EF.Property<int>(l.Product!, "LineOrderId") == EF.Property<int>(l.Product!.Maker!, "ProductLineOrderId"))
                .Select(l => l.Name).ToList());
        Assert.ThrowsAny<InvalidOperationException>(
            () => lines.Where(
                    l => EF.Property<int>(l, "Id") == 2
                         && EF.Property<int>(l.Product!, "LineOrderId") != EF.Property<int>(l.Product!.Maker!, "ProductLineOrderId"))
                .Select(l => l.Name).ToList());
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Positions_in_the_same_list_twice(MongoQueryProvider mode)
    {
        using var db = Create<int>(Seed(nameof(Positions_in_the_same_list_twice) + mode, mode), mode);

        var names = db.Entities
            .SelectMany(o => o.Lines, (o, a) => new { o, a })
            .SelectMany(x => x.o.Lines, (x, b) => new { x.a, b })
            .Where(x => EF.Property<int>(x.b, "OrderId") == 1 && EF.Property<int>(x.b, "Id") == 2 && EF.Property<int>(x.a, "Id") == 1)
            .Select(x => new object[] { x.a.Name, x.b.Name })
            .ToList();

        Assert.Equal([["this.1", "this.2"]], names);
    }

    private class Shelf
    {
        public int Id { get; set; }
        public List<Box> Boxes { get; set; } = [];
    }

    private class Box
    {
        public string Code { get; set; } = null!;
        public Maker? Maker { get; set; }
        public List<Maker> Makers { get; set; } = [];
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public async Task Entity_inside_an_item_with_its_own_key(MongoQueryProvider mode)
    {
        // A reference stores a copy of such a key. For a list item the position of the box isn't known, and it must not be taken for one that is gone.
        using var db = SingleEntityDbContext.Create(
            database.NewCollection<Shelf>(nameof(Entity_inside_an_item_with_its_own_key) + mode),
            mb => mb.Entity<Shelf>().OwnsMany(s => s.Boxes, b =>
            {
                b.WithOwner().HasForeignKey("ShelfId");
                b.HasKey("ShelfId", "Code");
                b.OwnsOne(x => x.Maker);
                b.OwnsMany(x => x.Makers);
            }),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });
        var shelf = new Shelf { Id = 1, Boxes = [new Box { Code = "a", Maker = new Maker { Name = "m" }, Makers = [new Maker { Name = "n" }] }] };
        db.Add(shelf);
        db.SaveChanges();

        shelf.Boxes[0].Maker!.Name = "changed";
        await Reload(db.Entry(shelf.Boxes[0].Maker!), async: false);
        Assert.Equal("m", shelf.Boxes[0].Maker!.Name);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Reload(db.Entry(shelf.Boxes[0].Makers[0]), async: false));
    }

    private static async Task Reload(EntityEntry entry, bool async)
    {
        if (async)
            await entry.ReloadAsync();
        else
            entry.Reload();
    }

    private TestCollection<Order<int>> Seed(string name, MongoQueryProvider mode)
    {
        var collection = database.NewCollection<Order<int>>(TemporaryDatabaseFixtureBase.CreateCollectionName(name));
        using var db = Create<int>(collection, mode);
        db.Add(NewOrder(2, "other"));
        db.Add(NewOrder(1, "this"));
        db.SaveChanges();
        return collection;
    }

    private static Order<TKey> NewOrder<TKey>(TKey id, string name)
    {
        return new Order<TKey>
        {
            Id = id,
            Lines = [NewLine(name + ".1"), NewLine(name + ".2")],
            Shipping = new Shipping { Name = name + ".shipping", Lines = [NewLine(name + ".shipping.1"), NewLine(name + ".shipping.2")] }
        };

        static Line NewLine(string name) => new()
        {
            Name = name,
            Product = new Product
            {
                Name = name + ".product",
                Maker = new Maker { Name = name + ".product.maker" },
                Extras = [NewPart(name + ".extra1"), NewPart(name + ".extra2")]
            },
            Parts = [NewPart(name + ".part1"), NewPart(name + ".part2")]
        };

        static Part NewPart(string name) => new()
        {
            Name = name,
            Maker = new Maker { Name = name + ".maker" },
            Makers = [new Maker { Name = name + ".maker1" }, new Maker { Name = name + ".maker2" }]
        };
    }

    private static SingleEntityDbContext<Order<TKey>> Create<TKey>(
        TestCollection<Order<TKey>> collection, MongoQueryProvider mode, Action<EntityTypeBuilder<Order<TKey>>>? configure = null)
    {
        return SingleEntityDbContext.Create(
            collection,
            mb => mb.Entity<Order<TKey>>(b =>
            {
                b.OwnsMany(o => o.Lines, OwnLine);
                b.OwnsOne(o => o.Shipping, s => s.OwnsMany(x => x.Lines, OwnLine));
                configure?.Invoke(b);
            }),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

        static void OwnLine<TOwner>(OwnedNavigationBuilder<TOwner, Line> line)
            where TOwner : class
        {
            line.OwnsOne(l => l.Product, p =>
            {
                p.OwnsOne(x => x.Maker);
                p.OwnsMany(x => x.Extras, OwnPart);
            });
            line.OwnsMany(l => l.Parts, OwnPart);
        }

        static void OwnPart<TOwner>(OwnedNavigationBuilder<TOwner, Part> part)
            where TOwner : class
        {
            part.OwnsOne(p => p.Maker);
            part.OwnsMany(p => p.Makers);
        }
    }
}
