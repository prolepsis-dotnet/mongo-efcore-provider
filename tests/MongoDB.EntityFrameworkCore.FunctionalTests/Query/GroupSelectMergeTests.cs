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
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Two <c>Select</c>s after a <c>GroupBy</c>, of which the second picks members of the rows for an operator that compares them (#600).
/// </summary>
[XUnitCollection("QueryTests")]
public class GroupSelectMergeTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Number { get; set; }
        public int? Maybe { get; set; }
        public DateTime When { get; set; }
        public byte[] Bytes { get; set; } = [];
    }

    // Groups: n0 (4, 8), n1 (1, 5), n2 (2, 6), n3 (3, 7). Those with an even number have no value for Maybe.
    private static List<Item> Items()
        => Enumerable.Range(1, 8).Select(i => new Item
        {
            Id = i,
            Name = "n" + i % 4,
            Number = i % 2,
            Maybe = i % 2 == 0 ? null : 5,
            When = new DateTime(2020 + i % 2, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }).ToList();

    [Fact]
    public void Distinct_over_one_member_of_the_rows_of_groups()
    {
        AssertSame(q => q.GroupBy(x => x.Number).Select(g => new { F = g.Key }).Select(r => r.F).Distinct());
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Number), N = g.Count() }).Select(r => r.F).Distinct());
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Maybe) }).Select(r => r.F).Distinct());
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.OrderBy(x => x.Id).First().Number }).Select(r => r.F).Distinct());
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.OrderBy(x => x.Id).Last().When }).Select(r => r.F).Distinct());
        AssertSame(q => q.GroupBy(x => x.Name, (k, g) => new { F = g.Count(), k }).Select(r => r.F).Distinct());
    }

    [Fact]
    public void Distinct_over_other_values_made_of_the_rows()
    {
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Number), N = g.Count() }).Select(r => new { r.F, D = r.N * 2 }).Distinct());
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Number) }).Select(r => new { A = r.F, B = r.F }).Distinct());
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Key }).Select(r => r.F.Length).Distinct());
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Maybe) }).Select(r => r.F ?? 7).Distinct());
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Number) }).Select(r => new { A = new { r.F } }).Distinct());
    }

    [Fact]
    public void Distinct_after_three_selects()
        => AssertSame(
            q => q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Number), N = g.Count() }).Select(r => new { G = r.F, r.N }).Select(r => r.G).Distinct());

    [Fact]
    public void Operators_after_the_Distinct()
    {
        AssertSame(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Number) }).Select(r => r.F).Distinct().Where(f => f > 0));
        AssertSame(q => new[] { q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Number) }).Select(r => r.F).Distinct().Count() }.AsQueryable());
    }

    [Fact]
    public void Set_operations_over_one_member_of_the_rows()
    {
        AssertSame(q => Numbers(q).Union(Numbers(q.Where(x => x.Id > 2))));
        AssertSame(q => Numbers(q).Concat(Numbers(q.Where(x => x.Id > 2))));
        AssertSame(q => Numbers(q).Intersect(Numbers(q.Where(x => x.Id % 2 == 0))));
        AssertSame(q => Numbers(q).Except(Numbers(q.Where(x => x.Id % 2 == 0))));

        static IQueryable<int> Numbers(IQueryable<Item> q)
            => q.GroupBy(x => x.Name).Select(g => new { F = g.Max(x => x.Number), N = g.Count() }).Select(r => r.F);
    }

    // .NET compares lists and other objects by reference, and boxed values by their type too.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void What_a_query_would_compare_differently_is_refused(MongoQueryProvider provider)
    {
        AssertRefused(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Select(x => x.Number).ToList() }).Select(r => r.F).Distinct());
        AssertRefused(q => q.GroupBy(x => x.Name).Select(g => new { F = (object)g.Select(x => x.Number).ToList() }).Select(r => r.F).Distinct());
        AssertRefused(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Count() }).Select(r => new Row { Count = r.F }).Distinct());
        AssertRefused(q => q.GroupBy(x => x.Name).Select(g => new { F = g.Count() }).Select(r => new { A = new Row { Count = r.F } }).Distinct());
        AssertRefused(q => q.GroupBy(x => x.Number).Select(g => new { F = g.Key == 1 ? (object)1 : 1.0 }).Select(r => r.F).Distinct());
        // The driver answers this one, by the contents of the arrays.
        if (provider == MongoQueryProvider.NativeOnly)
            AssertRefused(q => q.GroupBy(x => x.Name).Select(g => new { F = g.OrderBy(x => x.Id).First() }).Select(r => r.F.Bytes).Union(q.Select(x => x.Bytes)));

        void AssertRefused<T>(Func<IQueryable<Item>, IQueryable<T>> query)
        {
            using var db = CreateContext(provider);

            Assert.ThrowsAny<InvalidOperationException>(() => query(db.Entities).ToList());
        }
    }

    public class Row
    {
        public int Count { get; set; }
    }

    private void AssertSame<T>(Func<IQueryable<Item>, IQueryable<T>> query)
    {
        using var db = CreateContext(MongoQueryProvider.NativeOnly);

        Assert.Equal(query(Items().AsQueryable()).ToList().OrderBy(x => x?.ToString()), query(db.Entities).ToList().OrderBy(x => x?.ToString()));
    }

    private SingleEntityDbContext<Item> CreateContext(MongoQueryProvider provider)
    {
        var db = SingleEntityDbContext.Create(
            database.OpenCollection<Item>("groupSelectMerge"),
            modelBuilderAction: mb => mb.Entity<Item>().Property(x => x.Id).ValueGeneratedNever(),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(provider);
            });
        if (!db.Entities.Any())
        {
            db.Entities.AddRange(Items());
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        return db;
    }
}
