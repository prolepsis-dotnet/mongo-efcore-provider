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
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Update;

/// <summary>
/// Saving a list of owned items that move renumbers them, which changes the keys of what they own. Everything must be unchanged afterwards:
/// an entry that is left over is saved again by the next <c>SaveChanges</c>, over what others have written since (#361). The new numbers must be accepted too: an item that keeps a
/// provisional one can't be reloaded (#319), and an object assigned to it later can't be saved.
/// </summary>
public class OwnedListItemReplacementTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Root
    {
        public int Id { get; set; }
        public int Version { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public string Text { get; set; } = "";
        public Info? Info { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Info
    {
        public string Value { get; set; } = "";
        public Detail? Detail { get; set; }
    }

    public class Detail
    {
        public string Value { get; set; } = "";
    }

    public class Part
    {
        public string Name { get; set; } = "";
        public Info? Info { get; set; }
    }

    private static Line NewLine(string text)
        => new()
        {
            Text = text,
            Info = NewInfo(text),
            Parts = [new Part { Name = text + "1", Info = NewInfo(text + "1") }, new Part { Name = text + "2", Info = NewInfo(text + "2") }]
        };

    private static Info NewInfo(string value)
        => new() { Value = value, Detail = new Detail { Value = value } };

    private static void Move(List<Line> lines, string move)
    {
        switch (move)
        {
            case "none": break;
            case "remove first": lines.RemoveAt(0); break;
            case "insert first": lines.Insert(0, NewLine("new")); break;
            case "swap": lines.Reverse(); break;
            case "remove first and add": lines.RemoveAt(0); lines.Add(NewLine("new")); break;
            default: throw new ArgumentException(move);
        }
    }

    private static void Replace(Line line, string replacement)
    {
        switch (replacement)
        {
            case "nothing": break;
            case "object": line.Info = NewInfo("replaced"); break;
            case "nested object": line.Info!.Detail = new Detail { Value = "replaced" }; break;
            case "object set to null": line.Info = null; break;
            case "list": line.Parts = [new Part { Name = "replaced", Info = NewInfo("replaced") }]; break;
            case "list item": line.Parts[0] = new Part { Name = "replaced", Info = NewInfo("replaced") }; break;
            case "object in list item": line.Parts[1].Info = NewInfo("replaced"); break;
            case "first list item removed, object replaced": line.Parts.RemoveAt(0); line.Parts[0].Info = NewInfo("replaced"); break;
            default: throw new ArgumentException(replacement);
        }
    }

    public static TheoryData<string, string, bool> Changes()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var move in new[] { "none", "remove first", "insert first", "swap", "remove first and add" })
        {
            foreach (var replacement in new[]
                     {
                         "nothing", "object", "nested object", "object set to null", "list", "list item", "object in list item",
                         "first list item removed, object replaced"
                     })
            {
                // EF Core does not see a change in the order alone (#303), so there is nothing to save.
                if (replacement == "nothing" && (move is "none" or "swap"))
                {
                    continue;
                }

                data.Add(move, replacement, false);
                data.Add(move, replacement, true);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Nothing_is_left_to_save_after_an_item_moved_and_what_it_owns_was_replaced(string move, string replacement, bool async)
    {
        var collection = Seed("a", "b");
        using var db = CreateContext(collection);
        var root = db.Entities.Single();
        var last = root.Lines[1];
        Move(root.Lines, move);
        Replace(last, replacement);
        var expected = Describe(root);
        Assert.Equal(1, async ? await db.SaveChangesAsync() : db.SaveChanges());

        Assert.All(db.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Unchanged, e.State));
        Assert.Equal(expected, Describe(root));
        Assert.Equal(expected, Stored(collection));

        // Another writer changes the document. This context has nothing to save.
        collection.Raw.UpdateOne(new BsonDocument("_id", 1), new BsonDocument("$set", new BsonDocument("Lines.0.Text", "other")));
        Assert.Equal(0, async ? await db.SaveChangesAsync() : db.SaveChanges());
        Assert.StartsWith("other", Stored(collection));

        // The entities can still be changed and saved.
        Replace(last, "object");
        root.Lines[0].Text = "mine";
        expected = Describe(root);
        Assert.Equal(1, async ? await db.SaveChangesAsync() : db.SaveChanges());
        Assert.Equal(expected, Stored(collection));
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Changes_can_be_saved_after_a_save_that_failed(string move, string replacement, bool async)
    {
        var collection = Seed("a", "b");
        collection.Raw.InsertOne(new BsonDocument("_id", 2));
        using var db = CreateContext(collection);
        var root = db.Entities.Single(r => r.Id == 1);
        var last = root.Lines[1];
        var before = Describe(root);
        Move(root.Lines, move);
        Replace(last, replacement);
        var expected = Describe(root);

        // The key exists already.
        var duplicate = new Root { Id = 2 };
        db.Add(duplicate);
        db.ChangeTracker.DetectChanges();
        var tracked = Tracked(db);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsAnyAsync<Exception>(async () => _ = async ? await db.SaveChangesAsync() : db.SaveChanges());
            Assert.Equal(tracked, Tracked(db));
            Assert.Equal(expected, Describe(root));
            Assert.Equal(before, Stored(collection));
        }

        db.Entry(duplicate).State = EntityState.Detached;
        Assert.Equal(1, async ? await db.SaveChangesAsync() : db.SaveChanges());

        Assert.All(db.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Unchanged, e.State));
        Assert.Equal(expected, Describe(root));
        Assert.Equal(expected, Stored(collection));
        Assert.Equal(0, async ? await db.SaveChangesAsync() : db.SaveChanges());

        Replace(last, "object");
        root.Lines[0].Text = "mine";
        expected = Describe(root);
        Assert.Equal(1, async ? await db.SaveChangesAsync() : db.SaveChanges());
        Assert.Equal(expected, Stored(collection));
    }

    [Theory]
    [InlineData("remove first", false)]
    [InlineData("remove first", true)]
    [InlineData("insert first", false)]
    [InlineData("remove first and add", false)]
    public async Task Items_can_be_reloaded_after_items_moved(string move, bool async)
    {
        var collection = Seed("a", "b", "c");
        using var db = CreateContext(collection);
        var root = db.Entities.Single();
        Move(root.Lines, move);
        db.SaveChanges();

        foreach (var line in root.Lines.ToList())
        {
            if (async)
            {
                await db.Entry(line).ReloadAsync();
            }
            else
            {
                db.Entry(line).Reload();
            }

            Assert.Equal(EntityState.Unchanged, db.Entry(line).State);
        }

        Assert.Equal(Stored(collection), Describe(root));

        // Each gets the values of its own element.
        collection.Raw.UpdateOne(new BsonDocument("_id", 1), new BsonDocument("$set", new BsonDocument("Lines.1.Text", "other")));
        db.Entry(root.Lines[0]).Reload();
        db.Entry(root.Lines[1]).Reload();
        Assert.Equal("other", root.Lines[1].Text);
        Assert.NotEqual("other", root.Lines[0].Text);
    }

    [Theory]
    [InlineData("conflict", false)]
    [InlineData("conflict", true)]
    [InlineData("no transaction", false)]
    [InlineData("no transaction", true)]
    [InlineData("own transaction", false)]
    [InlineData("own transaction", true)]
    public async Task Changes_can_be_saved_after_other_failures(string failure, bool async)
    {
        var collection = Seed("a", "b");
        collection.Raw.InsertOne(new BsonDocument("_id", 2));
        using var db = CreateContext(collection, b => b.Property(r => r.Version).IsConcurrencyToken());
        var root = db.Entities.Single(r => r.Id == 1);
        root.Lines.RemoveAt(0);
        root.Lines[0].Parts.RemoveAt(0);
        root.Lines[0].Info = NewInfo("replaced");
        var expected = Describe(root);

        if (failure == "conflict")
        {
            collection.Raw.UpdateOne(BsonDocument.Parse("{ _id: 1 }"), BsonDocument.Parse("{ $set: { Version: 7 } }"));
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(async () => _ = async ? await db.SaveChangesAsync() : db.SaveChanges());
            db.Entry(root).Property(r => r.Version).OriginalValue = 7;
        }
        else
        {
            if (failure == "no transaction")
            {
                // The insert fails after the update of the other root was stored.
                db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
            }

            var transaction = failure == "own transaction" ? db.Database.BeginTransaction() : null;
            var duplicate = new Root { Id = 2 };
            db.Add(duplicate);
            await Assert.ThrowsAnyAsync<Exception>(async () => _ = async ? await db.SaveChangesAsync() : db.SaveChanges());
            transaction?.Dispose();
            db.Entry(duplicate).State = EntityState.Detached;
        }

        Assert.Equal(expected, Describe(root));
        using (var transaction = failure == "own transaction" ? db.Database.BeginTransaction() : null)
        {
            Assert.Equal(1, async ? await db.SaveChangesAsync() : db.SaveChanges());
            transaction?.Commit();
        }

        Assert.All(db.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Unchanged, e.State));
        Assert.Equal(expected, Describe(root));
        Assert.Equal(expected, Stored(collection));
        Assert.Equal(0, db.SaveChanges());
    }

    public class Shelf
    {
        public int Id { get; set; }
        public List<Box> Boxes { get; set; } = [];
    }

    public class Box
    {
        public string Name { get; set; } = "";
        public List<Item> Items { get; set; } = [];
    }

    public class Item
    {
        public string Code { get; set; } = "";
        public Tag? Tag { get; set; }
    }

    public class Tag
    {
        public string Name { get; set; } = "";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stored_copy_of_a_position_is_that_of_the_item_in_the_document(bool failFirst)
    {
        // An item with a key of its own stores the key of its box, which has the position of the box in it.
        var collection = database.NewCollection<Shelf>(Guid.NewGuid().ToString("N"));
        using var db = SingleEntityDbContext.Create(collection, mb => mb.Entity<Shelf>(b =>
        {
            b.Property(s => s.Id).ValueGeneratedNever();
            b.OwnsMany(s => s.Boxes, x => x.OwnsMany(y => y.Items, i =>
            {
                i.WithOwner().HasForeignKey("ShelfId", "BoxNumber");
                i.HasKey("Code");
                i.OwnsOne(z => z.Tag);
            }));
        }));
        var shelf = new Shelf { Id = 1, Boxes = [NewBox("a"), NewBox("b"), NewBox("c")] };
        db.Add(shelf);
        db.SaveChanges();
        Assert.Equal("a 1; b 2; c 3", Positions());

        shelf.Boxes.RemoveAt(0);
        shelf.Boxes.Add(NewBox("d"));
        shelf.Boxes[1].Items.Add(new Item { Code = "c2" });
        if (failFirst)
        {
            collection.Raw.InsertOne(new BsonDocument("_id", 2));
            var duplicate = new Shelf { Id = 2 };
            db.Add(duplicate);
            Assert.ThrowsAny<Exception>(() => db.SaveChanges());
            db.Entry(duplicate).State = EntityState.Detached;
        }

        db.SaveChanges();

        Assert.Equal("b 1; c 2,2; d 3", Positions());
        Assert.Equal(
            [1, 2, 2, 3], shelf.Boxes.SelectMany(b => b.Items).Select(i => (int)db.Entry(i).Property("BoxNumber").CurrentValue!));
        Assert.Equal(0, db.SaveChanges());

        static Box NewBox(string name) => new() { Name = name, Items = [new Item { Code = name, Tag = new Tag { Name = name } }] };

        string Positions()
            => string.Join("; ", collection.Raw.Find(BsonDocument.Parse("{ _id: 1 }")).Single()["Boxes"].AsBsonArray.Select(
                b => b["Name"] + " " + string.Join(",", b["Items"].AsBsonArray.Select(i => i["BoxNumber"]))));
    }

    private class ConflictInterceptor(Action<DbContext> onConflict) : SaveChangesInterceptor
    {
        public override InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result)
        {
            onConflict(eventData.Context!);
            return result;
        }
    }

    [Theory]
    [InlineData("remove item")]
    [InlineData("detach root")]
    [InlineData("clear")]
    [InlineData("clear and query")]
    public void Conflict_is_reported_when_an_interceptor_changes_what_is_tracked(string change)
    {
        var collection = Seed("a", "b", "c");
        using var db = CreateContext(collection, b => b.Property(r => r.Version).IsConcurrencyToken(), new ConflictInterceptor(context =>
        {
            var tracked = context.ChangeTracker.Entries<Root>().Single().Entity;
            switch (change)
            {
                case "remove item": tracked.Lines.RemoveAt(0); context.ChangeTracker.DetectChanges(); break;
                case "detach root": context.Entry(tracked).State = EntityState.Detached; break;
                case "clear": context.ChangeTracker.Clear(); break;
                case "clear and query": context.ChangeTracker.Clear(); _ = context.Set<Root>().Single(); break;
            }
        }));
        var root = db.Entities.Single();
        root.Lines.RemoveAt(0);
        collection.Raw.UpdateOne(BsonDocument.Parse("{ _id: 1 }"), BsonDocument.Parse("{ $set: { Version: 7 } }"));

        Assert.Throws<DbUpdateConcurrencyException>(() => db.SaveChanges());

        if (change == "remove item")
        {
            db.Entry(root).Property(r => r.Version).OriginalValue = 7;
            Assert.Equal(1, db.SaveChanges());
            Assert.Equal(["c"], root.Lines.Select(l => l.Text));
            Assert.Equal(Describe(root), Stored(collection));
            return;
        }

        // The context starts again. A change must be seen and stored.
        if (change == "detach root")
        {
            // EF Core keeps the entries of the item that was removed before.
            Assert.All(db.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Deleted, e.State));
            db.ChangeTracker.Clear();
        }

        db.ChangeTracker.DetectChanges();
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(change == "clear and query", db.ChangeTracker.Entries().Any());

        var fresh = db.Entities.Single();
        Assert.NotSame(root, fresh);
        fresh.Lines[2].Text = "changed";
        Assert.Equal(1, db.SaveChanges());
        Assert.Equal(Describe(fresh), Stored(collection));
        Assert.Equal(0, db.SaveChanges());
    }

    [Fact]
    public void Item_that_was_removed_from_the_context_only_does_not_break_the_others()
    {
        // The list still has the removed item, so renumbering stops there.
        var collection = Seed("a", "b", "c");
        using var db = CreateContext(collection);
        var root = db.Entities.Single();
        var removed = root.Lines[1];
        root.Lines.Insert(0, NewLine("new"));
        db.ChangeTracker.DetectChanges();
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        db.Entry(removed).State = EntityState.Deleted;
        if (!root.Lines.Contains(removed))
        {
            root.Lines.Insert(2, removed);
        }

        var tracked = Tracked(db);
        var exception = Record.Exception(() => db.SaveChanges());
        if (exception != null)
        {
            Assert.Equal(tracked, Tracked(db));
        }

        root.Lines.Remove(removed);
        db.ChangeTracker.AutoDetectChangesEnabled = true;
        db.SaveChanges();
        Assert.Equal(["new", "a", "c"], root.Lines.Select(l => l.Text));
        Assert.Equal(Describe(root), Stored(collection));
    }

    // The state and keys of every owned entity.
    private static List<string> Tracked(DbContext db)
    {
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        var tracked = db.ChangeTracker.Entries().Where(e => e.Metadata.IsOwned())
            .Select(e => $"{e.Metadata.DisplayName()} {e.State} " + string.Join(
                ", ", e.Properties.Select(p => $"{p.Metadata.Name}={p.CurrentValue} was {p.OriginalValue} {p.IsTemporary} {p.IsModified}")))
            .Order().ToList();
        db.ChangeTracker.AutoDetectChangesEnabled = true;
        return tracked;
    }

    [Fact]
    public void Items_whose_new_positions_give_them_the_same_key_are_not_saved()
    {
        // The key of an item is the number of its box and its code, which is not unique among shelves.
        var collection = database.NewCollection<Shelf>(Guid.NewGuid().ToString("N"));
        using var db = SingleEntityDbContext.Create(collection, mb => mb.Entity<Shelf>(b =>
        {
            b.Property(s => s.Id).ValueGeneratedNever();
            b.OwnsMany(s => s.Boxes, x => x.OwnsMany(y => y.Items, i =>
            {
                i.WithOwner().HasForeignKey("ShelfId", "BoxNumber");
                i.HasKey("BoxNumber", "Code");
                i.Ignore(z => z.Tag);
            }));
        }));
        db.Add(new Shelf { Id = 1, Boxes = [new Box { Items = [new Item { Code = "x" }] }] });
        db.Add(new Shelf { Id = 2, Boxes = [new Box { Items = [new Item { Code = "x" }] }] });

        Assert.Throws<InvalidOperationException>(() => db.SaveChanges());

        Assert.Equal(0, collection.Raw.CountDocuments(new BsonDocument()));
    }

    private TestCollection<Root> Seed(params string[] lines)
    {
        var collection = database.NewCollection<Root>(Guid.NewGuid().ToString("N"));
        using var db = CreateContext(collection);
        db.Add(new Root { Id = 1, Lines = lines.Select(NewLine).ToList() });
        db.SaveChanges();
        return collection;
    }

    private static string Stored(TestCollection<Root> collection)
    {
        using var db = CreateContext(collection);
        return Describe(db.Entities.Single(r => r.Id == 1));
    }

    private static string Describe(Root root)
        => string.Join("; ", root.Lines.Select(l => $"{l.Text} {Describe(l.Info)} [{string.Join(", ", l.Parts.Select(p => p.Name + " " + Describe(p.Info)))}]"));

    private static string Describe(Info? info)
        => info == null ? "-" : $"({info.Value} {info.Detail?.Value ?? "-"})";

    private static SingleEntityDbContext<Root> CreateContext(
        TestCollection<Root> collection, Action<EntityTypeBuilder<Root>>? configure = null, params IInterceptor[] interceptors)
        => SingleEntityDbContext.Create(collection, modelBuilder => modelBuilder.Entity<Root>(b =>
        {
            b.Property(r => r.Id).ValueGeneratedNever();
            b.OwnsMany(r => r.Lines, l =>
            {
                l.OwnsOne(x => x.Info, i => i.OwnsOne(x => x.Detail));
                l.OwnsMany(x => x.Parts, p => p.OwnsOne(x => x.Info, i => i.OwnsOne(x => x.Detail)));
            });
            configure?.Invoke(b);
        }), optionsBuilderAction: o => o.AddInterceptors(interceptors));
}
