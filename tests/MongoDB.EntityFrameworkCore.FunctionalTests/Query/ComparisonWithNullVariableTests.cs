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

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A property compared, with an ordering operator, with a variable that is null (#299). C# answers false, and true under <c>!</c>, where
/// <c>{ $lte: null }</c> matches the documents that have null or don't have the element. Compared with LINQ to objects over the same data.
/// </summary>
public class ComparisonWithNullVariableTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Level { Low, High }

    // Each query runs with null, with a value, and with null again, so that the cached plan is used for both.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void Filters(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "nullVariableItems");
        var failures = new List<string>();
        foreach (var isNull in new[] { true, false, true })
        {
            int? n = isNull ? null : 2;
            int? high = 3;
            decimal? price = isNull ? null : 2.5m;
            DateTime? day = isNull ? null : Day(2);
            DateTimeOffset? sent = isNull ? null : new DateTimeOffset(Day(2));
            Level? level = isNull ? null : Level.Low;

            Check("<", q => q.Where(x => x.N < n));
            Check("<=", q => q.Where(x => x.N <= n));
            Check(">", q => q.Where(x => x.N > n));
            Check(">=", q => q.Where(x => x.N >= n));
            Check("variable first", q => q.Where(x => n >= x.N));
            Check("not <=", q => q.Where(x => !(x.N <= n)));
            Check("not >=", q => q.Where(x => !(x.N >= n)));
            Check("range", q => q.Where(x => x.N >= n && x.N <= high));
            Check("range the other way", q => q.Where(x => x.N <= n && x.N >= 1));
            Check("both ends", q => q.Where(x => x.N >= n && x.N <= n));
            Check("inclusive and exclusive", q => q.Where(x => x.N < high && x.N <= n));
            Check("exclusive and inclusive", q => q.Where(x => x.N <= n && x.N < high));
            Check("or", q => q.Where(x => x.N <= n || x.Id == 4));
            Check("not or", q => q.Where(x => !(x.N <= n || x.Id == 4)));
            Check("a property that is never null", q => q.Where(x => x.Id <= n));
            Check("not a property that is never null", q => q.Where(x => !(x.Id <= n)));
            Check("computed", q => q.Where(x => x.N + 0 <= n));
            Check("decimal", q => q.Where(x => x.Price <= price));
            Check("date", q => q.Where(x => x.Day >= day));
            Check("not date", q => q.Where(x => !(x.Day <= day)));
            Check("date with offset", q => q.Where(x => x.Sent <= sent));
            // An equality is a range, which null is to be in.
            Check("equal date with offset", q => q.Where(x => x.Sent == sent));
            Check("not equal date with offset", q => q.Where(x => !(x.Sent == sent)));
            Check("clock time", q => q.Where(x => x.At.DateTime >= day));
            Check("not clock time", q => q.Where(x => !(x.At.DateTime <= day)));
            Check("sort key", q => q.OrderBy(x => x.N >= n).ThenBy(x => x.Id).Take(3));
            Assert.Equal(isNull ? 1 : 2, db.Items.GroupBy(x => new { A = x.N >= n }).Select(g => new { g.Key.A }).ToList().Count);
            Check("enum", q => q.Where(x => x.Level <= level));
            Check("owned", q => q.Where(x => x.Part!.N <= n));
            Check("element", q => q.Where(x => x.Parts.Any(p => p.N <= n)));
            Check("element range", q => q.Where(x => x.Parts.Any(p => p.N >= n && p.N <= high)));
            Check("no element", q => q.Where(x => !x.Parts.Any(p => p.N <= n)));
            Check("all elements", q => q.Where(x => x.Parts.All(p => p.N >= n)));

            Check("after a projection", q => q.Select(x => new { x, x.N }).Where(r => r.N <= n).Select(r => r.x));
            Check("two filters", q => q.Where(x => x.N <= n).Where(x => x.Id < 4));
            Check("union", q => q.Where(x => x.N <= n).Union(q.Where(x => x.N >= n)));
            Check("in a subquery of values", q => q.Where(x => x.Parts.Count(p => p.N <= n) > 0));
            Check("text", q => q.Where(x => x.Code <= n));
            Check("element of a dictionary", q => q.Where(x => x.Limits["a"] <= n));
            Check("first of a list", q => q.Where(x => x.Numbers[0] <= n));
            Check("any of a list", q => q.Where(x => x.Numbers.Any(v => v <= n)));
            // The driver has no form for this one that is right: it fails.
            if (mode != MongoQueryProvider.DriverLinq)
            {
                Check("all of a list", q => q.Where(x => x.Numbers.All(v => v >= n)));
                Check("not all of a list", q => q.Where(x => !x.Numbers.All(v => v > n)));
            }

            // The compiler warns about a null literal, but an expression that is built in code can have one.
            Check("null itself", q => q.Where(Compare(ExpressionType.LessThanOrEqual, isNull ? null : 2)));
            Check("not null itself", q => q.Where(Compare(ExpressionType.GreaterThanOrEqual, isNull ? null : 2, negate: true)));

            void Check(string name, Func<IQueryable<Item>, IQueryable<Item>> query)
            {
                var expected = string.Join(" ", query(Data().AsQueryable()).Select(x => x.Id).Order());
                string actual;
                try
                {
                    actual = string.Join(" ", query(db.Items).Select(x => x.Id).ToList().Order());
                }
                catch (Exception e)
                {
                    actual = $"{e.GetType().Name}: {e.Message}";
                }

                // The driver compares a null field as less than every value in an aggregation expression.
                if (mode == MongoQueryProvider.DriverLinq && !isNull && name is ("computed" or "element" or "no element" or "in a subquery of values" or "text"))
                {
                    return;
                }

                if (actual != expected)
                {
                    failures.Add($"{name}, {(isNull ? "null" : "value")}: expected {expected} actual {actual}");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static Expression<Func<Item, bool>> Compare(ExpressionType comparison, int? value, bool negate = false)
    {
        var item = Expression.Parameter(typeof(Item), "x");
        Expression body = Expression.MakeBinary(comparison, Expression.Property(item, nameof(Item.N)), Expression.Constant(value, typeof(int?)));
        return Expression.Lambda<Func<Item, bool>>(negate ? Expression.Not(body) : body, item);
    }

    [Fact]
    public void A_value_that_is_stored_as_null_is_not_null()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly, "nullVariableItems");
        var zero = 0;
        Assert.Equal([1], db.Items.Where(x => x.ZeroIsNull <= zero).Select(x => x.Id).ToList());
    }

#if !EF8
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void ExecuteDelete_deletes_nothing(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "nullVariableBulk" + mode);
        int? n = null;
        Assert.Equal(0, db.Items.Where(x => x.N <= n).ExecuteDelete());
        Assert.Equal(0, db.Items.Where(x => x.N >= n).ExecuteDelete());
        Assert.Equal(0, db.Items.Where(Compare(ExpressionType.LessThanOrEqual, null)).ExecuteDelete());
        DateTime? day = null;
        Assert.Equal(0, db.Items.Where(x => x.At.DateTime >= day).ExecuteDelete());
        Assert.Equal(4, db.Items.Count());
        DateTimeOffset? sent = null;
        Assert.Equal(2, db.Items.Where(x => x.Id != 1 && x.Sent == sent).ExecuteDelete());
        n = 1;
        Assert.Equal(1, db.Items.Where(x => x.N <= n).ExecuteDelete());
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void A_constant(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode, "nullVariableItems");
        int? n = null;
        Assert.Empty(db.Items.Where(x => x.N <= EF.Constant(n)).ToList());
        Assert.Empty(db.Items.Where(x => x.N >= EF.Constant(n) && x.Id > 0).ToList());
        Assert.Equal(4, db.Items.Count(x => !(x.N <= EF.Constant(n))));
        Assert.Empty(db.Items.Where(x => x.Parts.Any(p => p.N <= EF.Constant(n))).ToList());
    }
#endif

    private static DateTime Day(int day)
        => new(2024, 1, day, 0, 0, 0, DateTimeKind.Utc);

    // Document 3 has null, and 4 doesn't have the elements.
    private static List<Item> Data()
        => [Create(1, 1), Create(2, 2), Create(3, null), Create(4, null)];

    private static Item Create(int id, int? n)
        => new()
        {
            Id = id, N = n, Code = n, Limits = new() { ["a"] = n }, Numbers = [n], At = new DateTimeOffset(Day(id)), ZeroIsNull = id - 1, Price = n, Day = n is { } day ? Day(day) : null, Sent = n is { } sent ? new DateTimeOffset(Day(sent)) : null,
            Level = n is { } level ? (Level)(level - 1) : null, Part = new Part { N = n }, Parts = [new Part { N = n }, new Part { N = id + 5 }]
        };

    private Db CreateContext(MongoQueryProvider mode, string collection)
    {
        var options = new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            // The model depends on the name of the collection.
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(mode);

        var db = new Db(options.Options, collection);
        if (!db.Items.Any())
        {
            db.AddRange(Data());
            db.SaveChanges();
            db.ChangeTracker.Clear();
            database.MongoDatabase.GetCollection<BsonDocument>(collection).UpdateOne(
                "{ _id: 4 }", "{ $unset: { N: 1, Price: 1, Day: 1, Sent: 1, Level: 1, 'Part.N': 1, 'Parts.0.N': 1 } }");
        }

        return db;
    }

    public class Item
    {
        public int Id { get; set; }
        public int? N { get; set; }
        public int? Code { get; set; }
        public int ZeroIsNull { get; set; }
        public DateTimeOffset At { get; set; }
        public Dictionary<string, int?> Limits { get; set; } = new();
        public List<int?> Numbers { get; set; } = [];
        public decimal? Price { get; set; }
        public DateTime? Day { get; set; }
        public DateTimeOffset? Sent { get; set; }
        public Level? Level { get; set; }
        public Part? Part { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public int? N { get; set; }
    }

    private sealed class Db(DbContextOptions<Db> options, string collection) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(b =>
            {
                b.ToCollection(collection);
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Code).HasConversion<string>();
                b.Property(x => x.ZeroIsNull).HasConversion(new ValueConverter<int, int?>(v => v == 0 ? null : v, v => v ?? 0)).HasOrderPreservingStorage();
                b.OwnsOne(x => x.Part);
                b.OwnsMany(x => x.Parts);
            });
    }
}
