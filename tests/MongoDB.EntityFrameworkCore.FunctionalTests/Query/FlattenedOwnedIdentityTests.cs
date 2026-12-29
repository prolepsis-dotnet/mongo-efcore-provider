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
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>AsNoTrackingWithIdentityResolution</c> over the flattened items of an owned list, <c>Posts.SelectMany(p => p.Notes)</c>. EF Core looks up each
/// row by the key of its item, which is the key of the owner and the position. With one key for all rows, they were all the first item (#410).
/// </summary>
public class FlattenedOwnedIdentityTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Post<TKey>
    {
        public TKey Id { get; set; } = default!;
        public int Number { get; set; }
        public List<Note> Notes { get; set; } = [];
        public List<Mark> Marks { get; set; } = [];
    }

    private class Note
    {
        public string Text { get; set; } = null!;
        public Tag? Tag { get; set; }
        public List<Tag> Tags { get; set; } = [];

        public override string ToString() => $"{Text}({Tag?.Name}:{string.Join(",", Tags.Select(t => t.Name))})";
    }

    private class Tag
    {
        public string Name { get; set; } = null!;
    }

    private class Mark
    {
        public int Value { get; set; }
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Owner_with_int_key(MongoQueryProvider mode) => FlattenedItemsAreTheirOwn(1, 2, mode);

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Owner_with_string_key(MongoQueryProvider mode) => FlattenedItemsAreTheirOwn("one", "two", mode);

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Owner_with_guid_key(MongoQueryProvider mode) => FlattenedItemsAreTheirOwn(Guid.NewGuid(), Guid.NewGuid(), mode);

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Owner_with_ObjectId_key(MongoQueryProvider mode)
        => FlattenedItemsAreTheirOwn(ObjectId.GenerateNewId(), ObjectId.GenerateNewId(), mode);

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Owner_with_composite_key(MongoQueryProvider mode)
        => FlattenedItemsAreTheirOwn(1, 1, mode, b => b.HasKey(p => new { p.Id, p.Number }));

    private void FlattenedItemsAreTheirOwn<TKey>(
        TKey first, TKey second, MongoQueryProvider mode, Action<EntityTypeBuilder<Post<TKey>>>? configure = null)
    {
        using var db = Seed(first, second, mode, configure);
        var posts = db.Entities.AsNoTrackingWithIdentityResolution().OrderBy(p => p.Number);

        Assert.Equal(
            ["a(a:a1,a2)", "b(b:b1,b2)", "c(c:c1,c2)", "d(d:d1,d2)"], posts.SelectMany(p => p.Notes).AsEnumerable().Select(n => n.ToString()));
        Assert.Equal([1, 2, 3, 3], posts.SelectMany(p => p.Marks).AsEnumerable().Select(m => m.Value));
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public async Task Operators_over_the_items(MongoQueryProvider mode)
    {
        using var db = Seed(1, 2, mode);
        var notes = db.Entities.AsNoTrackingWithIdentityResolution().SelectMany(p => p.Notes);

        Assert.Equal(["b", "c", "d"], (await notes.Where(n => n.Text != "a").OrderBy(n => n.Text).ToListAsync()).Select(n => n.Text));
        Assert.Equal(["d", "c", "b", "a"], notes.OrderByDescending(n => n.Text).AsEnumerable().Select(n => n.Text));
        Assert.Equal(["b", "c"], notes.OrderBy(n => n.Text).Skip(1).Take(2).AsEnumerable().Select(n => n.Text));
        Assert.Equal(["a", "b", "c", "d"], notes.Distinct().AsEnumerable().Select(n => n.Text).Order());
        Assert.Equal("d", notes.OrderByDescending(n => n.Text).First().Text);
        Assert.Equal(
            ["b", "c", "d"],
            db.Entities.AsNoTrackingWithIdentityResolution().SelectMany(p => p.Notes.Where(n => n.Text != "a"))
                .AsEnumerable().Select(n => n.Text).Order());
    }

    private SingleEntityDbContext<Post<TKey>> Seed<TKey>(
        TKey first, TKey second, MongoQueryProvider mode, Action<EntityTypeBuilder<Post<TKey>>>? configure = null)
    {
        var collection = database.NewCollection<Post<TKey>>("FlattenedOwnedIdentity" + Guid.NewGuid().ToString("N"));
        using (var db = Create())
        {
            db.Add(new Post<TKey> { Id = first, Number = 1, Notes = [NewNote("a"), NewNote("b")], Marks = [new Mark { Value = 1 }, new Mark { Value = 2 }] });
            db.Add(new Post<TKey> { Id = second, Number = 2, Notes = [NewNote("c"), NewNote("d")], Marks = [new Mark { Value = 3 }, new Mark { Value = 3 }] });
            db.SaveChanges();
        }

        return Create();

        SingleEntityDbContext<Post<TKey>> Create() => SingleEntityDbContext.Create(
            collection,
            mb => mb.Entity<Post<TKey>>(b =>
            {
                b.OwnsMany(p => p.Notes, n =>
                {
                    n.OwnsOne(x => x.Tag);
                    n.OwnsMany(x => x.Tags);
                });
                b.OwnsMany(p => p.Marks);
                configure?.Invoke(b);
            }),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

        static Note NewNote(string text)
            => new() { Text = text, Tag = new Tag { Name = text }, Tags = [new Tag { Name = text + "1" }, new Tag { Name = text + "2" }] };
    }
}
