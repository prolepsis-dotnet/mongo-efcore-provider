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
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A <c>GroupBy</c> that reads a reference, over a page of entities. The page is taken as it was written, so the join of the reference doesn't change
/// which rows are in it. Each result is compared with the same query over objects.
/// </summary>
public class PagedGroupByReferenceTests(PagedGroupByReferenceTests.Fixture fixture) : IClassFixture<PagedGroupByReferenceTests.Fixture>
{
    // Post 2 has an author that isn't there, and post 3 no editor.
    private static readonly Dictionary<string, Func<IQueryable<Post>, IQueryable<Post>>> Sources = new()
    {
        ["sorted, Take"] = q => q.OrderBy(p => p.Id).Take(4),
        ["sorted down, Take"] = q => q.OrderByDescending(p => p.Id).Take(3),
        ["Skip and Take"] = q => q.OrderBy(p => p.Id).Skip(1).Take(3),
        ["filtered, paged, filtered"] = q => q.Where(p => p.Id > 1).OrderBy(p => p.Id).Take(4).Where(p => p.Rank < 9),
        ["paged twice"] = q => q.OrderBy(p => p.Id).Take(5).OrderByDescending(p => p.Rank).ThenBy(p => p.Id).Take(3),
        ["paged, filtered by the reference"] = q => q.OrderBy(p => p.Id).Take(4).Where(p => p.Author!.Name != "Bob"),
        ["paged, filtered by another reference"] = q => q.OrderBy(p => p.Id).Take(5).Where(p => p.Editor!.Name == "Ann"),
        ["filtered by the reference, paged"] = q => q.Where(p => p.Author!.Name == "Ann").OrderBy(p => p.Id).Take(2),
        ["set operation, paged"] = q => q.Where(p => p.Id > 3).Concat(q.Where(p => p.Id < 3)).OrderBy(p => p.Id).Take(4),
        ["set operation, one operand reads the reference, paged"]
            = q => q.Where(p => p.Author!.Name == "Ann").Concat(q.Where(p => p.Id == 3 || p.Id == 2)).OrderBy(p => p.Id).Take(3),
        ["set operation, both read the reference, paged"]
            = q => q.Where(p => p.Author!.Name == "Ann").Union(q.Where(p => p.Author!.Name == "Bob")).OrderByDescending(p => p.Id).Take(3),
        ["set operation, paged, filtered by the reference"]
            = q => q.Where(p => p.Id > 3).Union(q.Where(p => p.Id < 5)).OrderBy(p => p.Id).Take(4).Where(p => p.Author!.Name == "Ann")
    };

    private static readonly Dictionary<string, Func<IQueryable<Post>, IQueryable<object>>> Groupings = new()
    {
        ["count"] = q => q.GroupBy(p => p.Author!.Name).Select(g => new { g.Key, N = g.Count() }),
        ["sum"] = q => q.GroupBy(p => p.Author!.Name).Select(g => new { g.Key, N = g.Sum(p => p.Rank) }),
        ["optional reference"] = q => q.GroupBy(p => p.Editor!.Name).Select(g => new { g.Key, N = g.Count(), M = g.Max(p => p.Rank) }),
        ["both references"] = q => q.GroupBy(p => new { A = p.Author!.Name, E = p.Editor!.Name }).Select(g => new { g.Key.A, g.Key.E, N = g.Count() }),
        ["chain"] = q => q.GroupBy(p => p.Author!.Region!.Name).Select(g => new { g.Key, N = g.Count() }),
        ["groups filtered and paged"] = q => q.GroupBy(p => p.Author!.Name).Where(g => g.Count() > 0).OrderBy(g => g.Key).Take(1)
            .Select(g => new { g.Key, N = g.Count() })
    };

    public static IEnumerable<object[]> SourceNames
        => Sources.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(SourceNames))]
    public void Groups_the_page(string source)
    {
        foreach (var (name, group) in Groupings)
        {
            using var db = fixture.CreateContext();
            // A join drops a post without its required author, after the page is taken.
            var readsAuthor = name != "optional reference" || source == "paged, filtered by the reference";
            var expected = group(Sources[source](Posts.AsQueryable()).Where(p => !readsAuthor || p.AuthorId != 77)).AsEnumerable();

            Assert.Equal($"{name}: {Text(expected)}", $"{name}: {Text(group(Sources[source](db.Posts)).AsEnumerable())}");
        }

        static string Text(IEnumerable<object> rows)
            => string.Join(" ", rows.Select(r => r.ToString()).Order(StringComparer.Ordinal));
    }

    // The page is one of the joined rows.
    [Fact]
    public void Paging_after_a_join_that_can_change_the_rows_is_refused()
    {
        using var db = fixture.CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Posts.Join(db.Authors, p => p.AuthorId, a => a.Id, (p, a) => new { p, a }).OrderBy(x => x.p.Id).Take(3).GroupBy(x => x.a.Name)
                .Select(g => new { g.Key, N = g.Count() }).ToList());
    }

    public class Region
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Author
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int RegionId { get; set; }
        public Region? Region { get; set; }
    }

    public class Post
    {
        public int Id { get; set; }
        public string Tag { get; set; } = "";
        public int Rank { get; set; }
        public int AuthorId { get; set; }
        public Author? Author { get; set; }
        public int? EditorId { get; set; }
        public Author? Editor { get; set; }
    }

    private static List<Post> Posts
    {
        get
        {
            Region west = new() { Id = 1, Name = "West" }, east = new() { Id = 2, Name = "East" };
            Author ann = new() { Id = 1, Name = "Ann", RegionId = 1, Region = west }, bob = new() { Id = 2, Name = "Bob", RegionId = 2, Region = east };
            // What isn't there has a null name over objects too, instead of throwing.
            Author nobody = new() { Name = null!, Region = new() { Name = null! } };
            return
            [
                new() { Id = 1, Tag = "x", Rank = 5, AuthorId = 1, Author = ann, EditorId = 2, Editor = bob },
                new() { Id = 2, Tag = "x", Rank = 3, AuthorId = 77, Author = nobody, EditorId = 1, Editor = ann },
                new() { Id = 3, Tag = "y", Rank = 9, AuthorId = 2, Author = bob, Editor = nobody },
                new() { Id = 4, Tag = "y", Rank = 2, AuthorId = 1, Author = ann, EditorId = 1, Editor = ann },
                new() { Id = 5, Tag = "x", Rank = 7, AuthorId = 1, Author = ann, EditorId = 1, Editor = ann },
                new() { Id = 6, Tag = "z", Rank = 1, AuthorId = 2, Author = bob, EditorId = 2, Editor = bob }
            ];
        }
    }

    public class Db(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Post> Posts => Set<Post>();
        public DbSet<Author> Authors => Set<Author>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Region>().Property(r => r.Id).ValueGeneratedNever();
            modelBuilder.Entity<Author>().Property(a => a.Id).ValueGeneratedNever();
            modelBuilder.Entity<Post>().Property(p => p.Id).ValueGeneratedNever();
            modelBuilder.Entity<Post>().HasOne(p => p.Author).WithMany().HasForeignKey(p => p.AuthorId).IsRequired();
            modelBuilder.Entity<Post>().HasOne(p => p.Editor).WithMany().HasForeignKey(p => p.EditorId);
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = CreateContext();
            db.AddRange(new Region { Id = 1, Name = "West" }, new Region { Id = 2, Name = "East" });
            db.AddRange(new Author { Id = 1, Name = "Ann", RegionId = 1 }, new Author { Id = 2, Name = "Bob", RegionId = 2 });
            db.AddRange(Posts.Select(p => new Post { Id = p.Id, Tag = p.Tag, Rank = p.Rank, AuthorId = p.AuthorId, EditorId = p.EditorId }));
            await db.SaveChangesAsync();
        }

        public Db CreateContext()
            => new(new DbContextOptionsBuilder()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
    }
}
