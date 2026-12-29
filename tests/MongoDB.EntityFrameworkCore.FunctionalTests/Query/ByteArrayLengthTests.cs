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

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver.Linq;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// The length of a <c>byte[]</c>, which is stored as binary data (#297). Compared with LINQ to objects over the same data.
/// </summary>
public class ByteArrayLengthTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Fact]
    public void Filters()
        => Run(check =>
        {
            var two = 2;
            check("equal", q => q.Where(x => x.Bytes.Length == 2).Select(x => new { x.Id }));
            check("captured", q => q.Where(x => x.Bytes.Length == two).Select(x => new { x.Id }));
            check("not equal", q => q.Where(x => x.Bytes.Length != 2).Select(x => new { x.Id }));
            check("less", q => q.Where(x => x.Bytes.Length < 2).Select(x => new { x.Id }));
            check("not less", q => q.Where(x => !(x.Bytes.Length < 2)).Select(x => new { x.Id }));
            check("empty", q => q.Where(x => x.Bytes.Length == 0).Select(x => new { x.Id }));
            // EF Core turns these into Any().
            check("more than zero", q => q.Where(x => x.Bytes.Length > 0).Select(x => new { x.Id }));
            check("at least one", q => q.Where(x => 1 <= x.Bytes.Length).Select(x => new { x.Id }));
            check("not zero", q => q.Where(x => x.Bytes.Length != 0).Select(x => new { x.Id }));
            check("Any()", q => q.Where(x => x.Bytes.Any()).Select(x => new { x.Id }));
            check("not Any()", q => q.Where(x => !x.Bytes.Any()).Select(x => new { x.Id }));
            check("more than zero, with a condition", q => q.Where(x => x.Bytes.Length > 0 && x.Optional != null).Select(x => new { x.Id }));
            check("element with more than zero", q => q.Where(x => x.Parts.Any(p => p.Data.Length > 0)).Select(x => new { x.Id }));
            check("All", q => new object[] { q.All(x => x.Bytes.Length > 0), q.Any(x => x.Bytes.Length > 0) }.AsQueryable());
            check("null checked", q => q.Where(x => x.Optional != null && x.Optional.Length <= 2).Select(x => new { x.Id }));
            check("Count()", q => q.Where(x => x.Bytes.Count() == 2).Select(x => new { x.Id }));
            check("LongCount()", q => q.Where(x => x.Bytes.LongCount() == 2L).Select(x => new { x.Id }));
            check("two fields", q => q.Where(x => x.Bytes.Length == x.Id).Select(x => new { x.Id }));
            check("computed", q => q.Where(x => x.Bytes.Length * 2 > 2).Select(x => new { x.Id }));
            check("a list of values", q => q.Where(x => new[] { 0, 3 }.Contains(x.Bytes.Length)).Select(x => new { x.Id }));
            check("owned", q => q.Where(x => x.Part.Data.Length == 2).Select(x => new { x.Id }));
            check("element", q => q.Where(x => x.Parts.Any(p => p.Data.Length == 2)).Select(x => new { x.Id }));
            check("all elements", q => q.Where(x => x.Parts.All(p => p.Data.Length > 1)).Select(x => new { x.Id }));
        });

    [Fact]
    public void Values()
        => Run(check =>
        {
            check("value", q => q.Select(x => new { x.Id, V = x.Bytes.Length }));
            check("Count()", q => q.Select(x => new { x.Id, V = x.Bytes.Count() }));
            check("Any()", q => q.Select(x => new { x.Id, V = x.Bytes.Any(), W = x.Bytes.Length > 0 }));
            check("key with more than zero", q => q.GroupBy(x => x.Bytes.Length > 0).Select(g => new { g.Key, N = g.Count(x => x.Bytes.Length > 0) }));
            check("beside the bytes", q => q.Select(x => new { x.Id, x.Bytes, V = x.Bytes.Length, W = x.Bytes.Length + 1 }));
            check("owned", q => q.Select(x => new { x.Id, V = x.Part.Data.Length }));
            check("beside the entity", q => q.Select(x => new { x, V = x.Bytes.Length }).AsEnumerable().Select(r => new { r.x.Id, r.V }).AsQueryable());
            check("bare", q => q.OrderBy(x => x.Id).Select(x => (object)x.Bytes.Length));
            check("conditional", q => q.Select(x => new { x.Id, V = x.Optional == null ? -1 : x.Optional.Length }));
            check("sort", q => q.OrderByDescending(x => x.Bytes.Length).ThenBy(x => x.Id).Take(2).Select(x => new { x.Id }));
            check("key", q => q.GroupBy(x => x.Bytes.Length).Select(g => new { g.Key, N = g.Count() }));
            check("aggregates", q => q.GroupBy(x => x.Id > 2).Select(g => new { g.Key, S = g.Sum(x => x.Bytes.Length), M = g.Max(x => x.Bytes.Length) }));
            check("sum", q => new object[] { q.Sum(x => x.Bytes.Length), q.Max(x => x.Bytes.Length) }.AsQueryable());
            check("distinct", q => q.Select(x => new { V = x.Bytes.Length }).Distinct());
        });

    [Fact]
    public void The_length_of_another_array()
        => Run(check =>
        {
            check("value", q => q.Select(x => new { x.Id, V = x.Numbers.Length }));
            check("bare", q => q.Select(x => (object)x.Numbers.Length));
            check("beside the array", q => q.Select(x => new { x.Id, x.Numbers, V = x.Numbers.Length, W = x.Numbers.Length + 1 }));
            check("beside the entity", q => q.Select(x => new { x, V = x.Numbers.Length }).AsEnumerable().Select(r => new { r.x.Id, r.V }).AsQueryable());
            check("bytes", q => q.Select(x => new { x.Id, V = x.Chunks.Length }));
            check("filtered later", q => q.Select(x => new { x.Id, V = x.Numbers.Length }).Where(r => r.V > 1));
        });

    [Fact]
    public void The_length_of_null_is_null()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        int? none = null;
        // Document 2 has null, and 4 doesn't have the field. LINQ to objects throws.
        Assert.Equal([1], db.Items.Where(x => x.Optional!.Length < 3).Select(x => x.Id).ToList());
        Assert.Equal([1, 3], db.Items.Where(x => x.Optional!.Length != none).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Equal([1, 3], db.Items.Where(x => x.Optional!.Length > 0).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Empty(db.Items.Where(x => x.Optional!.Length == 0).ToList());
#if EF8
        int[] notZero = [1, 2, 3, 4];
#else
        // EF Core makes this Any(), so null isn't included, as it is for another number.
        int[] notZero = [1, 3];
#endif
        Assert.Equal(notZero, db.Items.Where(x => x.Optional!.Length != 0).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Equal([1, 2, 3, 4], db.Items.Where(x => x.Optional!.Length != 1).OrderBy(x => x.Id).Select(x => x.Id).ToList());
        Assert.Equal([2, null, 3, null], db.Items.OrderBy(x => x.Id).Select(x => (int?)x.Optional!.Length).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Items.OrderBy(x => x.Optional!.Length).Select(x => new { V = x.Optional!.Length + 1 }).ToList());
    }

    [Fact]
    public void The_length_of_a_captured_value()
        => Run(check =>
        {
            byte[] captured = [1, 2, 3, 4];
            check("coalesce", q => q.Select(x => new { x.Id, V = (x.Optional ?? captured).Length }));
            check("coalesce in a filter", q => q.Where(x => (x.Optional ?? captured).Length == 4).Select(x => new { x.Id }));
            check("conditional", q => q.Select(x => new { x.Id, V = (x.Id > 2 ? captured : x.Bytes).Length, W = (x.Id > 2 ? x.Bytes : captured).Length }));
            check("sum", q => new object[] { q.Sum(x => (x.Optional ?? captured).Length) }.AsQueryable());
        });

    // The stored value begins with a header.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void The_length_of_a_binary_vector_is_only_read_on_the_client(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode);
        Assert.Equal([2, 1, 3, 0], db.Items.OrderBy(x => x.Id).Select(x => x.Vector.Length).ToList());
        Assert.Equal([2, 1, 3, 0], db.Items.OrderBy(x => x.Id).Select(x => new { x.Id, V = x.Vector.Count() }).ToList().Select(r => r.V).ToList());
        Refused(() => db.Items.Where(x => x.Vector.Length == 2).ToList());
        Refused(() => db.Items.Where(x => x.Vector.Length > 0).ToList());
        Refused(() => db.Items.Sum(x => x.Vector.Length));
        Refused(() => db.Items.GroupBy(x => x.Vector.Length).Select(g => new { g.Key }).ToList());
    }

    // The driver's $size matches no binary value, and its negation matches every one. Only the driver translates Truncate.
    [Fact]
    public void The_length_is_refused_in_a_query_that_only_the_driver_translates()
    {
        using var db = CreateContext(MongoQueryProvider.Native);
        var hour = new DateTime(2024, 1, 1, 5, 0, 0, DateTimeKind.Utc);
        var rows = db.Items.Where(x => x.When.Truncate(DateTimeUnit.Hour) == hour);
        Assert.Equal(4, rows.Count());
        Check(() => rows.Where(x => x.Bytes.Length == 2).ToList());
        Check(() => rows.Where(x => x.Bytes.Length != 2).ToList());
        Check(() => rows.Where(x => x.Bytes.Length > 0).ToList());
        Check(() => rows.Where(x => !x.Bytes.Any()).ToList());
        Check(() => rows.Where(x => x.Bytes.Count() == 2).ToList());
        Check(() => db.Items.Where(x => x.Bytes.Length == 2).OrderBy(x => x.When.Truncate(DateTimeUnit.Hour)).ToList());
        Assert.Equal([0, 1, 2, 3], rows.Select(x => new { x, V = x.Bytes.Length }).ToList().Select(r => r.V).Order());

        static void Check(Action query)
            => Assert.Contains("The length of a byte[] can't be used in this query", Refused(query));
    }

#if !EF8
    [Fact]
    public void Bulk_operations()
    {
        const int First = 100;
        using var db = CreateContext(MongoQueryProvider.NativeOnly, "bulkByteItems");
        using var driver = CreateContext(MongoQueryProvider.DriverLinq, "bulkByteItems");
        foreach (var item in Data())
        {
            item.Id += First;
            db.Add(item);
        }

        db.SaveChanges();
        db.ChangeTracker.Clear();

        // With `$size`, or as an array with a first element, the filter would match every document.
        Refused(() => driver.Items.Where(x => !x.Bytes.Any()).ExecuteDelete());
        Refused(() => driver.Items.Where(x => x.Bytes.Length != 2).ExecuteDelete());
        Refused(() => db.Items.ExecuteUpdate(s => s.SetProperty(x => x.Size, x => x.Vector.Length)));
        Refused(() => db.Items.ExecuteUpdate(s => s.SetProperty(x => x.Size, x => x.Text.Length)));
        Assert.Equal(8, db.Items.Count());

        Assert.Equal(4, db.Items.Where(x => x.Id > First).ExecuteUpdate(s => s.SetProperty(x => x.Size, x => x.Bytes.Length)));
        Assert.Equal([2, 1, 3, 0], db.Items.Where(x => x.Id > First).OrderBy(x => x.Id).Select(x => x.Size).ToList());
        Assert.Equal(1, db.Items.Where(x => x.Id > First && !x.Bytes.Any()).ExecuteDelete());
        Assert.Equal(2, db.Items.Where(x => x.Id > First && x.Bytes.Length > 1).ExecuteDelete());
        Assert.Equal([First + 2], db.Items.Where(x => x.Id > First).Select(x => x.Id).ToList());
    }
#endif

    // The driver would answer a filter with no rows, or with all of them.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void The_length_of_a_value_that_is_stored_as_text_is_refused(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode);
        Assert.Contains("over the property 'Item.Text'", Refused(() => db.Items.Where(x => x.Text.Length == 2).ToList()));
        Assert.Contains("over the property 'Item.Text'", Refused(() => db.Items.Where(x => x.Text.Length > 0).ToList()));
        Assert.Contains("over the property 'Item.Text'", Refused(() => db.Items.Where(x => x.Text.Count() == 2).ToList()));
        Refused(() => db.Items.OrderBy(x => x.Text.Length).ToList());
        Refused(() => db.Items.GroupBy(x => x.Text.Length).Select(g => new { g.Key }).ToList());
        Assert.Equal([2, 1, 3, 0], db.Items.OrderBy(x => x.Id).Select(x => x.Text.Length).ToList());
    }

    private static string Refused(Action query)
    {
        var exception = Record.Exception(query);
        Assert.True(exception is InvalidOperationException or NotSupportedException, $"{exception}");
        return exception.Message;
    }

    private void Run(Action<Action<string, Func<IQueryable<Item>, IQueryable<object>>>> checks)
    {
        var failures = new List<string>();
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode);
            checks((name, query) =>
            {
                var expected = Text(query(Data().AsQueryable()));
                string actual;
                try
                {
                    actual = Text(query(db.Items));
                }
                catch (Exception e)
                {
                    actual = $"{e.GetType().Name}: {e.Message}";
                }

                if (actual != expected)
                {
                    failures.Add($"{mode} {name}\n  expected {expected}\n  actual   {actual}");
                }
            });
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));

        static string Text(IQueryable<object> rows)
            => string.Join(" ", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));
    }

    private Db CreateContext(MongoQueryProvider mode, string collection = "byteItems")
    {
        var options = new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            // The model depends on the name of the collection.
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(mode);

        var db = new Db(options.Options, collection);
        lock (SeedLock)
        {
            if (!db.Items.Any())
            {
                db.AddRange(Data());
                db.SaveChanges();
                db.ChangeTracker.Clear();
                database.MongoDatabase.GetCollection<BsonDocument>(collection).UpdateOne("{ _id: 4 }", "{ $unset: { Optional: 1 } }");
            }
        }

        return db;
    }

    private static readonly object SeedLock = new();

    private static List<Item> Data()
        =>
        [
            Create(1, [1, 2], [3, 4]), Create(2, [7], null), Create(3, [1, 2, 3], [1, 2, 3]), Create(4, [], null)
        ];

    private static Item Create(int id, byte[] bytes, byte[]? optional)
        => new()
        {
            Id = id, Bytes = bytes, Optional = optional, Text = bytes, Numbers = bytes.Select(b => (int)b).ToArray(), Chunks = [bytes, [1]], Vector = bytes,
            When = new DateTime(2024, 1, 1, 5, id, 0, DateTimeKind.Utc), Part = new Part { Data = bytes },
            Parts = bytes.Select(b => new Part { Data = new byte[b] }).ToList()
        };

    public class Item
    {
        public int Id { get; set; }
        public byte[] Bytes { get; set; } = [];
        public byte[]? Optional { get; set; }
        public byte[] Text { get; set; } = [];
        public int[] Numbers { get; set; } = [];
        public byte[][] Chunks { get; set; } = [];
        public byte[] Vector { get; set; } = [];
        public DateTime When { get; set; }
        public int Size { get; set; }
        public Part Part { get; set; } = new();
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public byte[] Data { get; set; } = [];
    }

    private sealed class Db(DbContextOptions<Db> options, string collection) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(b =>
            {
                b.ToCollection(collection);
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Text).HasConversion<string>();
                b.Property(x => x.Vector).HasBinaryVectorDataType(BinaryVectorDataType.PackedBit);
                b.OwnsOne(x => x.Part);
                b.OwnsMany(x => x.Parts);
            });
    }
}
