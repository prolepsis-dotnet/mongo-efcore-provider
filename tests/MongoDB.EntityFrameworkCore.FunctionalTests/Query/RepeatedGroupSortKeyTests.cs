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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Groups that are sorted by one value twice, also under two names. Only the first key counts, and a <c>$sort</c> can't have a field twice.
/// Each result is compared with the same query over objects.
/// </summary>
public class RepeatedGroupSortKeyTests(RepeatedGroupSortKeyTests.Fixture fixture) : IClassFixture<RepeatedGroupSortKeyTests.Fixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Order>, IEnumerable<object?>>> Queries = new()
    {
        ["Key"] = q => q.GroupBy(o => o.Rank).OrderBy(g => g.Key).ThenBy(g => g.Key).Select(g => new { g.Key, N = g.Count() }),
        ["Key_ascending_then_descending"] = q => q.GroupBy(o => o.Rank).OrderBy(g => g.Key).ThenByDescending(g => g.Key).Select(g => new { g.Key, N = g.Count() }),
        ["Key_descending_then_ascending"] = q => q.GroupBy(o => o.Rank).OrderByDescending(g => g.Key).ThenBy(g => g.Key).Select(g => new { g.Key, N = g.Count() }),
        ["Not_adjacent"] = q => q.GroupBy(o => new { o.Rank, o.Name }).OrderBy(g => g.Key.Rank).ThenByDescending(g => g.Key.Name).ThenByDescending(g => g.Key.Rank)
            .Select(g => new { g.Key.Rank, g.Key.Name }),
        ["Two_members_of_the_key"] = q => q.GroupBy(o => new { o.Rank, o.Name }).OrderBy(g => g.Key.Name).ThenBy(g => g.Key.Rank).Select(g => new { g.Key.Rank, g.Key.Name }),
        ["Aggregate"] = q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, N = g.Count() }).OrderByDescending(r => r.N).ThenBy(r => r.N).ThenBy(r => r.Key),
        ["Two_names"] = q => q.GroupBy(o => o.Rank).Select(g => new { P = g.Key, N = g.Count() }).Select(r => new { L = r.P, M = r.P, r.N }).OrderByDescending(r => r.L).ThenBy(r => r.M),
        ["Two_names_one_of_them_nested"] = q => q.GroupBy(o => o.Rank).Select(g => new { P = g.Key, N = g.Count() })
            .Select(r => new { L = r.P, V = new { A = r.P, r.N } }).OrderByDescending(r => r.L).ThenBy(r => r.V.A),
        ["Nested_with_a_page"] = q => q.GroupBy(o => o.Rank).Select(g => new { P = g.Key, N = g.Count() })
            .Select(r => new { L = r.P, V = new { A = r.P, r.N } }).OrderByDescending(r => r.V.N).ThenBy(r => r.L).ThenBy(r => r.V.A).Take(2),
        ["Behind_a_cast"] = q => q.GroupBy(o => o.Rank).Select(g => new { P = g.Key, N = g.Count() }).Select(r => new { L = r.P, M = (int?)r.P, r.N }).OrderByDescending(r => r.M).ThenBy(r => r.L),

        // This cast changes the value, so both keys count.
        ["Behind_a_cast_to_a_whole_number"] = q => q.GroupBy(o => o.Price).OrderBy(g => (int)g.Key).ThenByDescending(g => g.Key).Select(g => g.Key).AsEnumerable().Cast<object?>(),
        ["Behind_a_cast_to_a_whole_number_after_the_Select"] = q => q.GroupBy(o => o.Price).Select(g => new { P = g.Key }).OrderByDescending(r => (int)r.P).ThenBy(r => r.P),
    };

    public static TheoryData<string, MongoQueryProvider> Cases
    {
        get
        {
            var cases = new TheoryData<string, MongoQueryProvider>();
            foreach (var name in Queries.Keys)
            {
                cases.Add(name, MongoQueryProvider.NativeOnly);
                cases.Add(name, MongoQueryProvider.Native);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Gives_what_LINQ_to_objects_gives(string name, MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        Assert.Equal(Queries[name](Fixture.Orders.AsQueryable()).ToList(), Queries[name](db.Orders).ToList());
    }

    // Three pairs of these values are the same double, and the second key decides their order. The $sort can't have both keys, so the query has to fail.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_cast_that_loses_digits_does_not_drop_the_second_key(MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        Assert.Throws<InvalidOperationException>(
            () => db.Orders.GroupBy(o => o.Id + (1L << 53)).OrderBy(g => (double)g.Key).ThenByDescending(g => g.Key).Select(g => g.Key).ToList());
        Assert.Throws<InvalidOperationException>(
            () => db.Orders.GroupBy(o => o.Id + (1L << 53)).Select(g => new { g.Key }).OrderBy(r => (double)r.Key).ThenByDescending(r => r.Key).ToList());
        Assert.Throws<InvalidOperationException>(
            () => db.Orders.GroupBy(o => o.Id + (1L << 53)).Select(g => new { P = g.Key }).Select(r => new { L = (double)r.P, M = r.P })
                .OrderBy(r => r.L).ThenByDescending(r => r.M).ToList());

        // The other way round, the first key leaves nothing to decide.
        Assert.Equal(
            Fixture.Orders.Select(o => o.Id + (1L << 53)).OrderDescending(),
            db.Orders.GroupBy(o => o.Id + (1L << 53)).OrderByDescending(g => g.Key).ThenBy(g => (double)g.Key).Select(g => g.Key).ToList());
    }

    public class Order
    {
        public int Id { get; set; }
        public int Rank { get; set; }
        public string Name { get; set; } = "";
        public double Price { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; } = null!;
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Order> Orders =>
        [
            new() { Id = 1, Rank = 2, Name = "a", Price = 1.7 }, new() { Id = 2, Rank = 1, Name = "b", Price = 2.5 }, new() { Id = 3, Rank = 2, Name = "b", Price = 1.2 },
            new() { Id = 4, Rank = 3, Name = "a", Price = 2.1 }, new() { Id = 5, Rank = 2, Name = "a", Price = 1.4 }, new() { Id = 6, Rank = 1, Name = "a", Price = 1.7 }
        ];

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create(MongoQueryProvider.NativeOnly);
            db.AddRange(Orders);
            await db.SaveChangesAsync();
        }

        public Db Create(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
