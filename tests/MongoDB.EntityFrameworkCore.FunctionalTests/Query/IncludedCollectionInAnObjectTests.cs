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
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Included collections of an entity that is a part of the row: a member of an object, an argument, or an entity of a join. Its arrays are in its own document
/// and not at the top of the row, where they were looked for, and not found, if a reference of a reference was included too (#792).
/// </summary>
public class IncludedCollectionInAnObjectTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Country { public int Id { get; set; } public string Name { get; set; } = ""; public Region? Region { get; set; } public int? RegionId { get; set; } }
    public class Region { public int Id { get; set; } public string Name { get; set; } = ""; }
    public class Author { public int Id { get; set; } public string Name { get; set; } = ""; public int? CountryId { get; set; } public Country? Country { get; set; } public List<Prize> Prizes { get; set; } = []; }
    public class Prize { public int Id { get; set; } public int AuthorId { get; set; } }
    public class Editor { public int Id { get; set; } public int? CountryId { get; set; } public Country? Country { get; set; } }
    public class Review { public int Id { get; set; } public int BookId { get; set; } public int Stars { get; set; } public List<Reply> Replies { get; set; } = []; }
    public class Reply { public int Id { get; set; } public int ReviewId { get; set; } }
    public class Note { public int Id { get; set; } public int BookId { get; set; } }
    public class Chapter { public string Title { get; set; } = ""; }
    public class Shelf { public int Id { get; set; } public int BookId { get; set; } }

    public class Book
    {
        public int Id { get; set; }
        public int AuthorId { get; set; }
        public Author Author { get; set; } = null!;
        public int? EditorId { get; set; }
        public Editor? Editor { get; set; }
        public List<Review> Reviews { get; set; } = [];
        public List<Note> Notes { get; set; } = [];
        public List<Chapter> Chapters { get; set; } = [];
    }

    public class Holder(Book book) { public Book Book { get; } = book; }

    private sealed class Library(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Book> Books => Set<Book>();
        public DbSet<Shelf> Shelves => Set<Shelf>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Region>();
            modelBuilder.Entity<Country>();
            modelBuilder.Entity<Author>();
            modelBuilder.Entity<Editor>();
            modelBuilder.Entity<Prize>();
            modelBuilder.Entity<Review>();
            modelBuilder.Entity<Reply>();
            modelBuilder.Entity<Note>();
            modelBuilder.Entity<Shelf>();
            modelBuilder.Entity<Book>().OwnsMany(b => b.Chapters);
        }
    }

    private static IQueryable<Book> Nested(IQueryable<Book> books)
        => books.Include(b => b.Author.Country).Include(b => b.Reviews);

    private static readonly Dictionary<string, (Func<Library, IEnumerable<Book>> Query, string Expected)> Queries = new()
    {
        ["the entity alone"] = (db => Nested(db.Books), Nest),
        ["an object"] = (db => Nested(db.Books).Select(x => new { X = x }).AsEnumerable().Select(r => r.X), Nest),
        ["an object with a value"] = (db => Nested(db.Books).Select(x => new { X = x, x.Id }).AsEnumerable().Select(r => r.X), Nest),
        ["the collection first"] = (db => db.Books.Include(b => b.Reviews).Include(b => b.Author.Country).Select(x => new { X = x }).AsEnumerable().Select(r => r.X), Nest),
        ["twice, the first"] = (db => Nested(db.Books).Select(x => new { A = x, B = x }).AsEnumerable().Select(r => r.A), Nest),
        ["twice, the second"] = (db => Nested(db.Books).Select(x => new { A = x, B = x }).AsEnumerable().Select(r => r.B), Nest),
        ["a tuple"] = (db => Nested(db.Books).Select(x => new Tuple<Book, int>(x, x.Id)).AsEnumerable().Select(r => r.Item1), Nest),
        ["a constructor"] = (db => Nested(db.Books).Select(x => new Holder(x)).AsEnumerable().Select(r => r.Book), Nest),
        ["an array"] = (db => Nested(db.Books).Select(x => new object[] { x, x.Id }).AsEnumerable().Select(r => (Book)r[0]), Nest),
        ["a nested object"] = (db => Nested(db.Books).Select(x => new { I = new { X = x } }).AsEnumerable().Select(r => r.I.X), Nest),
        ["beside a member of the reference"] = (db => Nested(db.Books).Select(x => new { X = x, x.Author.Name }).AsEnumerable().Select(r => r.X), Nest),
        ["beside the reference"] = (db => Nested(db.Books).Select(x => new { X = x, x.Author }).AsEnumerable().Select(r => r.X), Nest),
        ["after Take"] = (db => Nested(db.Books).OrderBy(x => x.Id).Take(5).Select(x => new { X = x }).AsEnumerable().Select(r => r.X), Nest),
        ["after Distinct"] = (db => Nested(db.Books).Distinct().Select(x => new { X = x }).AsEnumerable().Select(r => r.X), Nest),
        ["filtered"] = (db => db.Books.Include(b => b.Author.Country).Include(b => b.Reviews.Where(r => r.Stars > 2)).Select(x => new { X = x }).AsEnumerable().Select(r => r.X),
            "1 Zoe/Norway reviews 1 chapters 2|2 Adam/- reviews chapters 0"),
        ["two collections"] = (db => Nested(db.Books).Include(b => b.Notes).Select(x => new { X = x }).AsEnumerable().Select(r => r.X),
            "1 Zoe/Norway reviews 1,2 notes 1 chapters 2|2 Adam/- reviews 3 chapters 0"),
        ["ThenInclude on the collection"] = (db => db.Books.Include(b => b.Author.Country).Include(b => b.Reviews).ThenInclude(r => r.Replies).Select(x => new { X = x }).AsEnumerable().Select(r => r.X),
            "1 Zoe/Norway reviews 1(1,2),2 chapters 2|2 Adam/- reviews 3(3) chapters 0"),
        ["three levels"] = (db => db.Books.Include(b => b.Author.Country!.Region).Include(b => b.Reviews).Select(x => new { X = x }).AsEnumerable().Select(r => r.X),
            "1 Zoe/Norway/North reviews 1,2 chapters 2|2 Adam/- reviews 3 chapters 0"),
        ["two nested references"] = (db => Nested(db.Books).Include(b => b.Editor!.Country).Select(x => new { X = x }).AsEnumerable().Select(r => r.X),
            "1 Zoe/Norway edited Italy reviews 1,2 chapters 2|2 Adam/- reviews 3 chapters 0"),
        ["a collection of the reference"] = (db => Nested(db.Books).Include(b => b.Author.Prizes).Select(x => new { X = x }).AsEnumerable().Select(r => r.X),
            "1 Zoe/Norway prizes 1 reviews 1,2 chapters 2|2 Adam/- reviews 3 chapters 0"),
        ["inner side of a Join"] = (db => db.Shelves.Join(Nested(db.Books), s => s.BookId, b => b.Id, (s, b) => new { S = s, B = b }).AsEnumerable().Select(r => r.B), Nest),
        ["inner side of a Join, alone"] = (db => db.Shelves.Join(Nested(db.Books), s => s.BookId, b => b.Id, (s, b) => b), Nest),
        ["outer side of a Join"] = (db => Nested(db.Books).Join(db.Shelves, b => b.Id, s => s.BookId, (b, s) => new { B = b, S = s }).AsEnumerable().Select(r => r.B), Nest),
        ["outer side of a Join, alone"] = (db => Nested(db.Books).Join(db.Shelves, b => b.Id, s => s.BookId, (b, s) => b), Nest),
    };

    private const string Nest = "1 Zoe/Norway reviews 1,2 chapters 2|2 Adam/- reviews 3 chapters 0";

    public static IEnumerable<object[]> Names => Queries.Keys.SelectMany(n => new[] { new object[] { n, false }, [n, true] });

    [Theory]
    [MemberData(nameof(Names))]
    public void Included_collections_are_read_where_the_entity_is(string name, bool tracked)
    {
        var (query, expected) = Queries[name];
        using var db = Open();
        db.ChangeTracker.QueryTrackingBehavior = tracked ? QueryTrackingBehavior.TrackAll : QueryTrackingBehavior.NoTracking;

        Assert.Equal(expected, string.Join("|", query(db).ToList().Where(b => b.Id < 3).OrderBy(b => b.Id).Select(Show)));
    }

    // An owned list that wasn't read would be removed by the save.
    [Fact]
    public void A_save_keeps_the_owned_data_and_the_collections()
    {
        using (var db = Open())
        {
            var book = Nested(db.Books).Where(b => b.Id == 3).Select(x => new { X = x }).Single().X;
            book.EditorId = 2;
            book.Chapters.Add(new() { Title = "c" });
            db.SaveChanges();
        }

        using var again = Open();
        Assert.Equal("3 Eve/- edited Spain reviews 4 chapters 2", Show(Nested(again.Books).Include(b => b.Editor!.Country).Single(b => b.Id == 3)));
    }

    private Library Open()
    {
        var options = new DbContextOptionsBuilder()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        lock (Queries)
        {
            using var db = new Library(options);
            if (!db.Books.Any())
                Seed(db);
        }

        return new Library(options);
    }

    private static void Seed(Library db)
    {
        var norway = new Country { Id = 1, Name = "Norway", Region = new() { Id = 1, Name = "North" } };
        db.AddRange(
            new Book
            {
                Id = 1, Author = new() { Id = 1, Name = "Zoe", Country = norway, Prizes = [new() { Id = 1 }] }, Editor = new() { Id = 1, Country = new() { Id = 2, Name = "Italy" } },
                Reviews = [new() { Id = 1, Stars = 5, Replies = [new() { Id = 1 }, new() { Id = 2 }] }, new() { Id = 2, Stars = 1 }], Notes = [new() { Id = 1 }],
                Chapters = [new() { Title = "a" }, new() { Title = "b" }]
            },
            new Book { Id = 2, Author = new() { Id = 2, Name = "Adam" }, Reviews = [new() { Id = 3, Stars = 2, Replies = [new() { Id = 3 }] }] },
            new Book { Id = 3, Author = new() { Id = 3, Name = "Eve" }, Reviews = [new() { Id = 4 }], Chapters = [new() { Title = "b" }] },
            new Editor { Id = 2, Country = new() { Id = 3, Name = "Spain" } },
            new Shelf { Id = 1, BookId = 1 }, new Shelf { Id = 2, BookId = 2 });
        db.SaveChanges();
    }

    private static string Show(Book b)
        => $"{b.Id} {b.Author?.Name ?? "-"}/{b.Author?.Country?.Name ?? "-"}{(b.Author?.Country?.Region is { } region ? "/" + region.Name : "")}"
           + (b.Author?.Prizes.Count > 0 ? " prizes " + string.Join(",", b.Author.Prizes.Select(p => p.Id)) : "")
           + (b.Editor?.Country is { } country ? " edited " + country.Name : "")
           + " reviews" + (b.Reviews.Count == 0 ? "" : " ") + string.Join(",", b.Reviews.OrderBy(r => r.Id).Select(r => r.Id + (r.Replies.Count == 0 ? "" : $"({string.Join(",", r.Replies.Select(x => x.Id).Order())})")))
           + (b.Notes.Count == 0 ? "" : " notes " + string.Join(",", b.Notes.Select(n => n.Id)))
           + " chapters " + b.Chapters.Count;
}
