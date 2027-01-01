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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>ToString()</c> and string concatenation give .NET's text for a <see cref="bool"/> or an enum, not the stored form (#298). The server can't write
/// the text of a stored <see cref="char"/> or of an enum with flags: a final <c>Select</c> computes it on the client, and anything else is refused.
/// </summary>
public class NativeValueTextTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Level { Low, Medium, High }

    public enum Big : long { Small = 0, Huge = 5_000_000_000, SameAsHuge = Huge }

    public enum Tiny : short { Below = -1, Zero = 0 }

    public enum Unsigned : uint { Zero, One }

    public enum Nameless;

    [Flags]
    public enum Marks { None = 0, Red = 1, Blue = 2 }

    public class Row
    {
        public int Id { get; set; }
        public string S { get; set; } = "";
        public bool Flag { get; set; }
        public bool? MaybeFlag { get; set; }
        public Level Level { get; set; }
        public Level? MaybeLevel { get; set; }
        public Big Big { get; set; }
        public Tiny Tiny { get; set; }
        public Unsigned Unsigned { get; set; }
        public Nameless Nameless { get; set; }
        public Marks Marks { get; set; }
        public char Letter { get; set; }
        public int? MaybeNumber { get; set; }
        public Level Converted { get; set; }
        public bool ConvertedFlag { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public string S { get; set; } = "";
        public Level Level { get; set; }
    }

    // 17 is no value of any of the enums.
    private static List<Row> Rows()
        => new int?[] { 1, 0, null, 2, 17 }.Select((n, i) => new Row
        {
            Id = i + 1,
            S = i == 3 ? "b" : "a",
            Flag = n == 1,
            MaybeFlag = n is null ? null : n == 1,
            Level = (Level)(n ?? 1),
            MaybeLevel = (Level?)n,
            Big = n == 1 ? Big.Huge : (Big)(n ?? 0),
            Tiny = (Tiny)(-(n ?? 0)),
            Unsigned = (Unsigned)(n ?? 0),
            Nameless = (Nameless)(n ?? 0),
            Marks = (Marks)(i % 4),
            Letter = "x\u00e9qZ1"[i],
            MaybeNumber = n,
            Converted = (Level)(i % 3),
            ConvertedFlag = i % 2 == 0,
            Parts = [.. Enumerable.Range(0, i % 3).Select(p => new Part { S = "p", Level = (Level)(p + 1) })]
        }).ToList();

    [Fact]
    public void ToString_in_a_filter()
    {
        var collection = Seed();

        Where(r => r.Flag.ToString() == "True");
        Where(r => r.Flag.ToString() != "True");
        Where(r => r.Flag.ToString() == "true");
        Where(r => (r.Id > 2).ToString() == "True");
        Where(r => r.Level.ToString() == "Medium");
        Where(r => r.Level.ToString() != "Medium");
        Where(r => r.Level.ToString().Contains("i"));
        Where(r => r.Level.ToString().StartsWith("H"));
        Where(r => r.Level.ToString() == "17");
        Where(r => r.Level.ToString().Length == 3);
        Where(r => r.Big.ToString() == "Huge");
        Where(r => r.Tiny.ToString() == "Below");
        Where(r => r.Nameless.ToString() == "17");
        Where(r => r.Parts.Any(p => p.Level.ToString() == r.Level.ToString()));

        void Where(Expression<Func<Row, bool>> predicate) => AssertSameRows(collection, MongoQueryProvider.NativeOnly, predicate);
    }

    // The text of a nullable without a value is "", not null.
    [Fact]
    public void ToString_of_a_nullable()
    {
        var collection = Seed();

        AssertSameRows(collection, MongoQueryProvider.NativeOnly, r => r.MaybeFlag.ToString() == "");
        AssertSameRows(collection, MongoQueryProvider.NativeOnly, r => r.MaybeFlag.ToString() != "True");
        AssertSameRows(collection, MongoQueryProvider.NativeOnly, r => r.MaybeLevel.ToString() == "");
        AssertSameRows(collection, MongoQueryProvider.NativeOnly, r => r.MaybeLevel.ToString() == null);
        AssertSameRows(collection, MongoQueryProvider.NativeOnly, r => r.MaybeLevel.ToString() == "Medium");
        AssertSameRows(collection, MongoQueryProvider.NativeOnly, r => r.MaybeNumber.ToString() == "");
        AssertSameRows(collection, MongoQueryProvider.NativeOnly, r => r.MaybeNumber.ToString() == "17");
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).Select(r => new { F = r.MaybeFlag.ToString(), L = r.MaybeLevel.ToString() }).ToList());
    }

    [Fact]
    public void Concatenation_in_a_filter()
    {
        var collection = Seed();
        var flag = true;
        var level = Level.High;
        var marks = Marks.Red | Marks.Blue;
        object boxed = Level.High;

        Where(r => r.S + r.Flag == "aTrue");
        Where(r => r.Flag + "|" + r.S == "True|a");
        Where(r => r.S + r.MaybeFlag == "a");
        Where(r => r.S + r.Level == "aMedium");
        Where(r => string.Concat(r.S, r.Level.ToString()) == "aMedium");
        Where(r => (r.S + r.Level).EndsWith("m"));
        Where(r => r.S + r.MaybeLevel == "a");
        Where(r => r.S + r.Level == "a17");
        Where(r => r.S + (int)r.Level == "a1");
        Where(r => r.S + (r.MaybeLevel ?? Level.High) == "aHigh");
        Where(r => r.S + (r.Flag ? r.Level : Level.High) == "aHigh");
        Where(r => r.S + (r.Flag ? (object)r.Level : r.Flag) == "aMedium");
        Where(r => r.S + (r.Flag ? (object)r.Level : r.Flag) == "aFalse");
        Where(r => r.S + (r.MaybeLevel == null) == "aTrue");
        Where(r => r.Parts.Any(p => p.S + p.Level == "pHigh"));
        Where(r => r.S + flag == "aTrue");
        Where(r => r.S + level == "aHigh");
        Where(r => r.S + marks == "aRed, Blue");
        Where(r => r.S + boxed == "aHigh");
        Where(r => r.S + Level.High == "aHigh");

        void Where(Expression<Func<Row, bool>> predicate) => AssertSameRows(collection, MongoQueryProvider.NativeOnly, predicate);
    }

    // Each branch has a type of its own: a cast to a number gives the number, although the server reads the same field for both.
    [Fact]
    public void A_choice_between_values_of_different_types()
    {
        var collection = Seed();
        var number = 5;
        var date = new DateTime(2024, 3, 15, 0, 0, 0, DateTimeKind.Utc);
        var values = new object[] { Level.High, 7 };

        Where(r => r.S + (r.Flag ? (object)(int)r.Level : r.S) == "a1");
        Where(r => r.S + (r.Flag ? (object)((int)r.Level + 1) : r.S) == "a2");
        Where(r => r.S + (r.Flag ? (object)(r.Id > 2 ? 9 : (int)r.Level) : r.S) == "a1");
        Where(r => r.S + ((object?)(int?)r.MaybeLevel ?? "none") == "a1");
        Where(r => r.S + ((object?)(int?)r.MaybeLevel ?? "none") == "anone");
        Where(r => r.S + (r.Flag ? (object)r.Level : (int)r.Level) == "a0");
        Where(r => r.S + (r.Flag ? (object)number : r.Level) == "a5");
        Where(r => r.S + ((object?)r.MaybeNumber ?? number) == "a5");
        Where(r => r.S + (r.Flag ? (object)5 : 'c') == "ac");
        Where(r => r.S + (r.Flag ? values[0] : values[1]) == "aHigh");
        Where(r => r.S + (r.Flag ? values[0] : values[1]) == "a7");
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).Select(r => r.S + (r.Flag ? (object)(int)r.Level : r.Level)).ToList());

        // A date is written in the server's format.
        using var db = Create(collection, MongoQueryProvider.NativeOnly);
        Assert.Equal([1], db.Entities.Where(r => r.S + (r.Flag ? (object)date : r.S) == "a2024-03-15T00:00:00.000Z").Select(r => r.Id).ToList());

        void Where(Expression<Func<Row, bool>> predicate) => AssertSameRows(collection, MongoQueryProvider.NativeOnly, predicate);
    }

    [Fact]
    public void Sorting_grouping_and_set_operations()
    {
        var collection = Seed();

        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Level.ToString()).ThenBy(r => r.Id).Select(r => r.Id).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.S + r.Level).ThenBy(r => r.Id).Select(r => r.Id).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.GroupBy(r => r.S + r.Level).Select(g => new { g.Key, N = g.Count() }).OrderBy(g => g.Key).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.GroupBy(r => r.Level).Select(g => new { K = "k" + g.Key, T = g.Key.ToString() }).OrderBy(g => g.K).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.Select(r => r.Level.ToString()).Distinct().OrderBy(t => t).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.Select(r => r.S + r.Flag).Union(q.Select(r => r.S + r.Level)).OrderBy(t => t).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.Join(q, r => r.Id, o => o.Id, (r, o) => new { r, o }).Where(j => j.r.S + j.o.Level == "aMedium")
            .Select(j => j.r.Id).OrderBy(id => id).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.Select(r => new { r.Id, T = r.S + r.Level }).Where(r => r.T == "aMedium").Select(r => r.Id).OrderBy(id => id).ToList());
    }

    // The client computes what the server can't.
    [Fact]
    public void The_final_Select()
    {
        var collection = Seed();

        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).Select(r => r.Level.ToString()).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).Select(r => r.S + r.Flag + r.Level + r.MaybeLevel).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).Select(r => new { r.Id, A = r.S + r.Big, B = r.S + r.Tiny, C = r.S + r.Nameless }).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).Select(r => r.S + r.Letter).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).Select(r => r.Letter.ToString()).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).Select(r => new { r.Id, A = r.S + r.Marks, B = r.Marks.ToString(), C = r.S + r.Unsigned }).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).Select(r => new { A = r.S + r.Converted, B = r.S + r.ConvertedFlag }).ToList());
        AssertSame(collection, MongoQueryProvider.NativeOnly, q => q.OrderBy(r => r.Id).SelectMany(r => r.Parts, (r, p) => p.S + r.Letter + p.Level).ToList());
    }

    // The fallback to the driver would compare with the stored form, so it refuses these too.
    [Fact]
    public void What_the_server_cannot_write_is_refused()
    {
        var collection = Seed();
        using var db = Create(collection, MongoQueryProvider.NativeOnly);

        Refused(r => r.S + r.Letter == "ax");
        Refused(r => r.Letter.ToString() == "x");
        Refused(r => r.S + r.Marks == "aRed");
        Refused(r => r.Marks.ToString().Contains("Red"));
        Refused(r => r.S + r.Unsigned == "aOne");
        // The driver would write the number of either character.
        Refused(r => r.S + (r.Flag ? r.Letter : 'q') == "aq");
        Refused(r => (r.Flag ? r.Letter : 'q').ToString() != "q");
        Assert.ThrowsAny<Exception>(() => db.Entities.GroupBy(r => r.Letter).Select(g => new { K = "k" + g.Key, N = g.Count() }).ToList());
        Refused(r => r.S + r.Converted == "aLow");
        Refused(r => r.S + r.ConvertedFlag == "aTrue");

        Assert.Contains("is not the same on the server", Refused(r => r.S + r.Letter == "ax").Message);

        Exception Refused(Expression<Func<Row, bool>> predicate) => Assert.ThrowsAny<Exception>(() => db.Entities.Where(predicate).Select(r => r.Id).ToList());
    }

    // Text that the client computes, over the documents of another collection.
    [Fact]
    public void ToString_in_a_Select_over_a_referenced_collection()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var options = new DbContextOptionsBuilder()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, b => b.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .Options;
        using var db = new BoxContext(options, suffix);
        db.Add(new Box { Id = 1, Things = [new Thing { Id = 1, Letter = 'x', Marks = Marks.Red | Marks.Blue, Level = Level.High, Size = 1.5 }] });
        db.SaveChanges();
        db.ChangeTracker.Clear();

        Assert.Equal(["x"], db.Boxes.Select(b => new { b.Id, V = b.Things.Select(t => t.Letter.ToString()).ToList() }).Single().V);
        Assert.Equal(["Red, Blue"], db.Boxes.Select(b => new { b.Id, V = b.Things.Select(t => t.Marks.ToString()).ToList() }).Single().V);
        Assert.Equal(["High"], db.Boxes.Select(b => new { b.Id, V = b.Things.Select(t => t.Level.ToString()).ToList() }).Single().V);
        Assert.Equal(["1.5"], db.Boxes.Select(b => new { b.Id, V = b.Things.Select(t => t.Size.ToString()).ToList() }).Single().V);
    }

    private class Box
    {
        public int Id { get; set; }
        public List<Thing> Things { get; set; } = [];
    }

    private class Thing
    {
        public int Id { get; set; }
        public int BoxId { get; set; }
        public char Letter { get; set; }
        public Marks Marks { get; set; }
        public Level Level { get; set; }
        public double? Size { get; set; }
    }

    private class BoxContext(DbContextOptions options, string suffix) : DbContext(options)
    {
        public DbSet<Box> Boxes { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Box>(b =>
            {
                b.ToCollection("Boxes" + suffix);
                b.Property(x => x.Id).ValueGeneratedNever();
                b.HasMany(x => x.Things).WithOne().HasForeignKey(t => t.BoxId);
            });
            modelBuilder.Entity<Thing>(t =>
            {
                t.ToCollection("Things" + suffix);
                t.Property(x => x.Id).ValueGeneratedNever();
            });
        }
    }

    private static void AssertSameRows(TestCollection<Row> collection, MongoQueryProvider mode, Expression<Func<Row, bool>> predicate)
    {
        using var db = Create(collection, mode);
        Assert.Equal(
            Rows().Where(predicate.Compile()).Select(r => r.Id).ToList(),
            db.Entities.Where(predicate).OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }

    private static void AssertSame<T>(TestCollection<Row> collection, MongoQueryProvider mode, Func<IQueryable<Row>, List<T>> query)
    {
        using var db = Create(collection, mode);
        Assert.Equal(query(Rows().AsQueryable()), query(db.Entities.AsNoTracking()));
    }

    private static SingleEntityDbContext<Row> Create(TestCollection<Row> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            mb => mb.Entity<Row>(b =>
            {
                b.Property(r => r.Id).ValueGeneratedNever();
                b.Property(r => r.Converted).HasConversion(v => "c" + v, v => Enum.Parse<Level>(v.Substring(1)));
                b.Property(r => r.ConvertedFlag).HasConversion<string>();
                b.OwnsMany(r => r.Parts);
            }),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

    private TestCollection<Row> Seed()
    {
        var collection = database.NewCollection<Row>(Guid.NewGuid().ToString("N")[..12]);
        using var db = Create(collection, MongoQueryProvider.NativeOnly);
        db.AddRange(Rows());
        db.SaveChanges();
        return collection;
    }
}
