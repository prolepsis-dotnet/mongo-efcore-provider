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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>~</c> and <c>HasFlag</c> over a value that is null or whose object isn't there: no match, as for the other operators, and an exception where it is read (#674).
/// The server answers null for both, which is less than any number and equal to another null.
/// </summary>
public class AbsentBitwiseOperandTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Flags]
    private enum Marks { None = 0, A = 1, B = 2 }

    private class Ship
    {
        public int Bits { get; set; }
        public Marks Marks { get; set; }
        public int[] Numbers { get; set; } = [];
        public string Name { get; set; } = "";
    }

    private class Voyage
    {
        public int Id { get; set; }
        public int? Score { get; set; }
        public Marks Marks { get; set; }
        public Ship? Ship { get; set; }
        public int? OtherId { get; set; }
        public Voyage? Other { get; set; }
    }

    private class LongVoyage : Voyage
    {
        public int Days { get; set; }
        public Marks DayMarks { get; set; }
    }

    private class Db(DbContextOptions options, string collection) : DbContext(options)
    {
        public DbSet<Voyage> Voyages { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Voyage>(b =>
            {
                b.ToCollection(collection);
                b.Property(v => v.Id).ValueGeneratedNever();
                b.OwnsOne(v => v.Ship);
                b.HasOne(v => v.Other).WithMany().HasForeignKey(v => v.OtherId);
            });
            modelBuilder.Entity<LongVoyage>();
        }
    }

    // Voyage 1 has no ship, score or other voyage and isn't a long one. Voyage 2 has all of them.
    private Db? Create([System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        // $bitNot and $bitAnd need MongoDB 6.3.
        if (!database.TestServer.SupportsBitwiseOperators)
            return null;

        var db = new Db(
            new DbContextOptionsBuilder()
                .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning)).Options,
            name);
        db.AddRange(
            new Voyage { Id = 1, Marks = Marks.A },
            new LongVoyage
            {
                Id = 2, Score = 3, Marks = Marks.A, OtherId = 1, Days = 3, DayMarks = Marks.A,
                Ship = new Ship { Bits = 3, Marks = Marks.A, Numbers = [3], Name = "abc" }
            });
        db.SaveChanges();
        return db;
    }

    [Fact]
    public void A_complement_does_not_match()
    {
        using var db = Create();
        if (db is null)
            return;

        AssertOnlySecond(v => ~v.Ship!.Bits < 5);
        AssertOnlySecond(v => ~v.Ship!.Bits <= -4);
        AssertOnlySecond(v => 5 > ~v.Ship!.Bits);
        AssertOnlySecond(v => ~~v.Ship!.Bits < 5);
        AssertOnlySecond(v => ~(v.Ship!.Bits + 1) < 5);
        AssertOnlySecond(v => ~v.Ship!.Bits + 1 < 5);
        AssertOnlySecond(v => (long)~v.Ship!.Bits < 5);
        AssertOnlySecond(v => Math.Abs(~v.Ship!.Bits) < 5);
        AssertOnlySecond(v => (v.Id > 0 ? ~v.Ship!.Bits : 1) < 5);
        AssertOnlySecond(v => ~v.Ship!.Numbers[0] < 5);
        AssertOnlySecond(v => ~v.Ship!.Name.Length < 5);
        AssertOnlySecond(v => ~v.Score < 5);
        AssertOnlySecond(v => ~v.Score!.Value < 5);
        AssertOnlySecond(v => ~((LongVoyage)v).Days < 5);
        AssertOnlySecond(v => ~v.Other!.Id < 5);

        void AssertOnlySecond(System.Linq.Expressions.Expression<Func<Voyage, bool>> predicate)
            => Assert.Equal([2], db.Voyages.Where(predicate).Select(v => v.Id));
    }

    [Fact]
    public void A_flag_does_not_match()
    {
        using var db = Create();
        if (db is null)
            return;

        Assert.Equal([2], db.Voyages.Where(v => v.Marks.HasFlag(v.Ship!.Marks)).Select(v => v.Id));
        Assert.Equal([2], db.Voyages.Where(v => v.Marks.HasFlag(((LongVoyage)v).DayMarks)).Select(v => v.Id));
        Assert.Equal([2], db.Voyages.Where(v => v.Ship!.Marks.HasFlag(v.Ship.Marks)).Select(v => v.Id));
        Assert.Equal([2], db.Voyages.Where(v => v.Other!.Marks.HasFlag(v.Other.Marks)).Select(v => v.Id));
        Assert.Equal([2], db.Voyages.Where(v => v.Marks.HasFlag(v.Other!.Marks)).Select(v => v.Id));
        Assert.Equal(
            [2],
            db.Voyages.Select(v => new { v.Id, v.Marks, Flag = (Marks?)v.Ship!.Marks }).Distinct().Where(r => r.Marks.HasFlag(r.Flag!)).Select(r => r.Id));
        Assert.Equal([2], db.Voyages.Select(v => new { v.Id, v.Marks, Flag = v.Ship!.Marks }).Distinct().Where(r => r.Marks.HasFlag(r.Flag)).Select(r => r.Id));
        // As `!(v.Ship.Bits < 5)`: what doesn't match matches when it is negated.
        Assert.Equal([1], db.Voyages.Where(v => !v.Marks.HasFlag(v.Ship!.Marks)).Select(v => v.Id));
        Assert.Equal([1], db.Voyages.Where(v => !(v.Ship!.Bits < 5)).Select(v => v.Id));
        Assert.Equal([1], db.Voyages.Where(v => !(~v.Ship!.Bits < 5)).Select(v => v.Id));
        Assert.Equal([1, 2], db.Voyages.Where(v => v.Marks.HasFlag(v.Marks)).OrderBy(v => v.Id).Select(v => v.Id));
    }

    [Fact]
    public void A_complement_that_is_read_throws()
    {
        using var db = Create();
        if (db is null)
            return;

        var first = db.Voyages.Where(v => v.Id == 1);
        AssertThrows(first.Select(v => ~v.Score!.Value));
        AssertThrows(first.Select(v => new { V = ~(v.Score!.Value + 1) }));
        AssertThrows(first.Select(v => new { V = ~v.Ship!.Bits }));
        AssertThrows(first.Select(v => new { V = ~v.Other!.Id }));
        AssertThrows(first.Select(v => new { P = new { V = ~v.Other!.Id } }));
        Assert.Null(first.Select(v => new { V = ~v.Score }).Single().V);

        Assert.Equal(-4, db.Voyages.Where(v => v.Id == 2).Select(v => ~v.Score!.Value).Single());
        Assert.Equal(-2, db.Voyages.Where(v => v.Id == 2).Select(v => new { P = new { V = ~v.Other!.Id } }).Single().P.V);

        static void AssertThrows<T>(IQueryable<T> query)
            // Not a refusal, which is a type of its own.
            => Assert.Throws<InvalidOperationException>(() => query.ToList());
    }

#if !EF8
    [Fact]
    public void ExecuteDelete_keeps_the_documents_without_the_value()
    {
        using var db = Create();
        if (db is null)
            return;

        Assert.Equal(0, db.Voyages.Where(v => v.Id == 1 && ~v.Ship!.Bits < 5).ExecuteDelete());
        Assert.Equal(0, db.Voyages.Where(v => v.Id == 1 && v.Marks.HasFlag(v.Ship!.Marks)).ExecuteDelete());
        Assert.Equal(1, db.Voyages.Where(v => ~v.Ship!.Bits < 5).ExecuteDelete());
        Assert.Equal([1], db.Voyages.Select(v => v.Id));
    }

    // Negated, a flag that isn't there matches, as `!(v.Ship.Bits < 5)` does, so the document is deleted.
    [Fact]
    public void ExecuteDelete_with_a_negated_flag_deletes_the_documents_without_the_value()
    {
        using var db = Create();
        if (db is null)
            return;

        Assert.Equal(1, db.Voyages.Where(v => !v.Marks.HasFlag(v.Ship!.Marks)).ExecuteDelete());
        Assert.Equal([2], db.Voyages.Select(v => v.Id));
    }
#endif
}
