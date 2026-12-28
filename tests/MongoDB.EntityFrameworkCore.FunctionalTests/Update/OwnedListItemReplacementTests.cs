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

    private static SingleEntityDbContext<Root> CreateContext(TestCollection<Root> collection)
        => SingleEntityDbContext.Create(collection, modelBuilder => modelBuilder.Entity<Root>(b =>
        {
            b.Property(r => r.Id).ValueGeneratedNever();
            b.OwnsMany(r => r.Lines, l =>
            {
                l.OwnsOne(x => x.Info, i => i.OwnsOne(x => x.Detail));
                l.OwnsMany(x => x.Parts, p => p.OwnsOne(x => x.Info, i => i.OwnsOne(x => x.Detail)));
            });
        }));
}
