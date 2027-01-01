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

using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// EF8 and EF9 know a query parameter only by its name, which starts with <c>__</c>. A parameter of a lambda can have such a name too (#356).
/// </summary>
public class LambdaParameterNameTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Fact]
    public void Name_can_start_like_that_of_a_query_parameter()
    {
        var least = 1;
        var numbers = new List<int> { 1, 3 };
        Check(MongoQueryProvider.NativeOnly, q => q.Where(__e => __e.A > 1).Select(e => e.Id));
        Check(MongoQueryProvider.NativeOnly, q => q.Where(__e => __e.A > least && numbers.Contains(__e.Id)).Select(__e => __e.Id));
        Check(MongoQueryProvider.NativeOnly, q => q.Where(__e => __e.A > __e.B).Select(__e => __e.Id));
        Check(MongoQueryProvider.NativeOnly, q => q.OrderBy(__e => __e.A).ThenByDescending(__e => __e.Id).Select(__e => __e.A));
        Check(MongoQueryProvider.NativeOnly, q => q.OrderBy(e => e.Id).Select(__e => new { __e.A, Sum = __e.A + __e.B, Next = Next(__e.A) }));
        Check(MongoQueryProvider.NativeOnly, q => q.OrderBy(e => e.Id).Select(__ => __.A));
        Check(MongoQueryProvider.NativeOnly, q => q.Where(__e => __e.Parts.Any(__p => __p.Size > __e.A)).Select(__e => __e.Id));
        Check(MongoQueryProvider.NativeOnly, q => q.OrderBy(__e => __e.Id).SelectMany(__e => __e.Parts, (__e, __p) => new { __e.Id, __p.Size }));
        Check(MongoQueryProvider.NativeOnly, q => q.GroupBy(__e => __e.B).Select(__g => new { __g.Key, Max = __g.Max(__e => __e.A) }).OrderBy(__r => __r.Key));
        Check(MongoQueryProvider.NativeOnly, q => q.GroupBy(__e => __e.B, __e => __e.A, (__k, __v) => new { __k, Sum = __v.Sum() }).OrderBy(__r => __r.__k));
        Check(MongoQueryProvider.NativeOnly, q => q.Join(q, __o => __o.Id, __i => __i.A, (__o, __i) => new { Outer = __o.Id, Inner = __i.Id }).OrderBy(__r => __r.Outer).ThenBy(__r => __r.Inner));
        Check(MongoQueryProvider.NativeOnly, q => q.Select(__e => __e.A).Distinct().OrderBy(__a => __a));
        Check(MongoQueryProvider.NativeOnly, q => new[] { q.Count(__e => __e.A > least) });
        Check(MongoQueryProvider.NativeOnly, q => new[] { q.Max(__e => __e.A) });
        Check(MongoQueryProvider.NativeOnly, q => new[] { q.OrderBy(__e => __e.Id).First(__e => __e.A > least).Id });
    }

    [Fact]
    public void In_a_compiled_query()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        var query = EF.CompileQuery((ItemContext __db, int __least) => __db.Items.Where(__e => __e.A > __least).OrderBy(__e => __e.Id).Select(__e => __e.Id));

        Assert.Equal(Items().Where(e => e.A > 1).Select(e => e.Id), query(db, 1));
        Assert.Equal(Items().Where(e => e.A > 2).Select(e => e.Id), query(db, 2));
    }

    [Fact]
    public void In_a_query_filter()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly, filtered: true);

        Assert.Equal([2, 3], db.Items.OrderBy(e => e.Id).Select(e => e.Id).ToList());
        Assert.Equal([3], db.Items.Where(__e => __e.A == 3).Select(__e => __e.Id).ToList());
    }

#if !EF8
    [Fact]
    public void In_a_bulk_operation()
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly, collection: "Bulk");

        Assert.Equal(1, db.Items.Where(__e => __e.A == 3).ExecuteUpdate(__s => __s.SetProperty(__e => __e.B, __e => __e.A + 10)));
        Assert.Equal(13, db.Items.AsNoTracking().Single(__e => __e.A == 3).B);
        Assert.Equal(2, db.Items.Where(__e => __e.A < 3).ExecuteDelete());
        Assert.Equal(1, db.Items.Count());
    }
#endif

    private static int Next(int value)
        => value + 1;

    private static List<Item> Items()
        =>
        [
            new() { Id = 1, A = 1, B = 5, Parts = [new Part { Size = 1 }] },
            new() { Id = 2, A = 2, B = 5, Parts = [new Part { Size = 3 }, new Part { Size = 2 }] },
            new() { Id = 3, A = 3, B = 1, Parts = [] }
        ];

    private void Check<T>(MongoQueryProvider mode, Func<IQueryable<Item>, IEnumerable<T>> query, [CallerArgumentExpression(nameof(query))] string text = "")
    {
        using var db = CreateContext(mode);
        var expected = query(Items().AsQueryable()).ToList();
        try
        {
            Assert.Equal(expected, query(db.Items).ToList());
        }
        catch (Exception e)
        {
            Assert.Fail($"{text}: {e.GetType().Name}: {e.Message}");
        }
    }

    private ItemContext CreateContext(MongoQueryProvider mode, bool filtered = false, string collection = "Items")
    {
        var options = new DbContextOptionsBuilder().UseMongoDB(
                database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        var context = new ItemContext(options, filtered, collection);
        if (!context.Items.IgnoreQueryFilters().Any())
        {
            context.AddRange(Items());
            context.SaveChanges();
        }

        return context;
    }

    public class ItemContext(DbContextOptions options, bool filtered, string collection) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(b =>
            {
                b.ToCollection(collection);
                b.OwnsMany(e => e.Parts);
                if (filtered)
                    b.HasQueryFilter(__e => __e.A > 1 && !__e.Parts.Any(__p => __p.Size > 5));
            });
    }

    public class Item
    {
        public int Id { get; set; }
        public int A { get; set; }
        public int B { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public int Size { get; set; }
    }
}
