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
/// <summary>
/// Set operations whose operands have one value under two names. Every row is read as one of the first operand, but in a row of another operand the
/// two names can have different values. Each result is compared with the same query over objects.
/// </summary>
public class OneValueUnderTwoNamesTests(OneValueUnderTwoNamesTests.Fixture fixture) : IClassFixture<OneValueUnderTwoNamesTests.Fixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Order>, IQueryable<Customer>, IEnumerable<object?>>> Queries = new()
    {
        // Groups
        ["Concat_of_groups"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })),
        ["Union_of_groups"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })
            .Union(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })),
        ["Intersect_of_groups"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })
            .Intersect(o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Count() })),
        ["Except_of_groups"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })
            .Except(o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Count() })),
        ["Second_operand"] = (o, _) => o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })
            .Concat(o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })),
        ["Second_operand_of_Intersect"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Count() })
            .Intersect(o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })),
        ["Second_operand_of_Except"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Count() })
            .Except(o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })),
        ["Third_operand"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Key }))
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })),
        ["Text_key"] = (o, _) => o.GroupBy(x => x.Name).Select(g => new { K = g.Key, N = g.Key })
            .Concat(o.GroupBy(x => x.Name).Select(g => new { K = g.Key, N = g.Max(x => x.Code)! })),
        ["Three_names"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key, M = g.Key })
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10, M = g.Count() })),
        ["Member_of_the_key"] = (o, _) => o.GroupBy(x => new { x.Rank, x.Name }).Select(g => new { K = g.Key.Rank, N = g.Key.Rank })
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })),
        ["Computed_key"] = (o, _) => o.GroupBy(x => x.Rank * 2).Select(g => new { K = g.Key, N = g.Key })
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })),
        ["Groups_in_a_record"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new Row(g.Key, g.Key))
            .Concat(o.GroupBy(x => x.Id).Select(g => new Row(g.Key, g.Sum(x => x.Rank) * 10))),
        ["Groups_in_a_class"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new Pair { K = g.Key, N = g.Key })
            .Concat(o.GroupBy(x => x.Id).Select(g => new Pair { K = g.Key, N = g.Sum(x => x.Rank) * 10 })).AsEnumerable().Select(p => new { p.K, p.N }),
        ["Aggregate_under_two_names"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { g.Key, S = g.Sum(x => x.Id) }).Select(r => new { K = r.S, N = r.S })
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })),
        ["Result_selector"] = (o, _) => o.GroupBy(x => x.Rank, (k, xs) => new { K = k, N = k })
            .Concat(o.GroupBy(x => x.Id, (k, xs) => new { K = k, N = xs.Sum(x => x.Rank) * 10 })),
        ["Filter_after_the_Concat"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })).Where(r => r.N > 2),
        ["Select_after_the_Concat"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })).Select(r => new { L = r.N, r.K }),
        ["Distinct_after_the_Concat"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key })
            .Concat(o.GroupBy(x => x.Id).Select(g => new { K = g.Key, N = g.Sum(x => x.Rank) * 10 })).Distinct(),
        ["Groups_then_rows"] = (o, _) => o.GroupBy(x => x.Rank).Select(g => new { K = g.Key, N = g.Key }).Concat(o.Select(x => new { K = x.Id, N = x.Rank })),

        // Rows
        ["Property"] = (o, _) => o.Select(x => new { K = x.Rank, N = x.Rank }).Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["Two_Selects"] = (o, _) => o.Select(x => new { R = x.Rank }).Select(r => new { K = r.R, N = r.R }).Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["Two_Selects_of_a_computed_value"] = (o, _) => o.Select(x => new { R = x.Rank + 1 }).Select(r => new { K = r.R, N = r.R })
            .Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["Two_Selects_Union"] = (o, _) => o.Select(x => new { R = x.Rank + 1 }).Select(r => new { K = r.R, N = r.R })
            .Union(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["Let"] = (o, _) => (from x in o let r = x.Rank + 1 select new { K = r, N = r }).Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["Let_with_a_method"] = (o, _) => (from x in o let r = x.Name.Substring(0, 1) select new { K = r, N = r }).Concat(o.Select(x => new { K = x.Name, N = x.Code })),
        ["Let_in_a_record"] = (o, _) => (from x in o let r = x.Rank + 1 select new Row(r, r)).Concat(o.Select(x => new Row(x.Id, x.Rank))),
        ["Constant"] = (o, _) => o.Select(x => new { R = 7 }).Select(r => new { K = r.R, N = r.R }).Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["Nested"] = (o, _) => o.Select(x => new { R = x.Rank + 1 }).Select(r => new { K = r.R, V = new { N = r.R } })
            .Concat(o.Select(x => new { K = x.Id, V = new { N = x.Rank } })),
        ["Two_nested_objects"] = (o, _) => o.Select(x => new { R = new { A = x.Rank, B = x.Id } }).Select(r => new { K = r.R, N = r.R })
            .Concat(o.Select(x => new { K = new { A = x.Id, B = x.Rank }, N = new { A = x.Rank, B = x.Rank } })),

        // Distinct
        ["Distinct"] = (o, _) => o.Select(x => new { R = x.Rank + 1 }).Select(r => new { K = r.R, N = r.R }).Distinct()
            .Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["Select_after_Distinct"] = (o, _) => o.Select(x => new { R = x.Rank, x.Name }).Distinct().Select(r => new { K = r.R, N = r.R })
            .Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["Bare_Distinct"] = (o, _) => o.Select(x => x.Rank).Distinct().Select(r => new { K = r, N = r }).Concat(o.Select(x => new { K = x.Id, N = x.Rank })),

        // Joins
        ["Join"] = (o, c) => o.Join(c, x => x.Rank, y => y.Id, (x, y) => new { x, y }).Select(t => new { K = t.y.Id, N = t.y.Id })
            .Concat(o.Join(c, x => x.Rank, y => y.Id, (x, y) => new { K = x.Id, N = y.Id })),
        ["Join_with_let"] = (o, c) => (from x in o join y in c on x.Rank equals y.Id let r = x.Rank + y.Id select new { K = r, N = r })
            .Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["Join_with_two_Selects"] = (o, c) => o.Join(c, x => x.Rank, y => y.Id, (x, y) => new { R = y.Title }).Select(r => new { K = r.R, N = r.R })
            .Concat(o.Select(x => new { K = x.Name, N = x.Code })),
        ["Join_with_two_Selects_in_a_record"] = (o, c) => o.Join(c, x => x.Rank, y => y.Id, (x, y) => new { R = x.Id + y.Id }).Select(r => new Row(r.R, r.R))
            .Concat(o.Select(x => new Row(x.Id, x.Rank))),
        ["Groups_of_a_join"] = (o, c) => o.Join(c, x => x.Rank, y => y.Id, (x, y) => new { x.Id, y.Title }).GroupBy(r => r.Title).Select(g => new { K = g.Key, N = g.Key })
            .Concat(o.Select(x => new { K = x.Name, N = x.Code })),
        ["SelectMany"] = (o, c) => (from x in o from t in x.Tags let r = t.Size + 1 select new { K = r, N = r }).Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
        ["SelectMany_with_two_Selects"] = (o, c) => o.SelectMany(x => x.Tags, (x, t) => new { R = t.Size }).Select(r => new { K = r.R, N = r.R })
            .Concat(o.Select(x => new { K = x.Id, N = x.Rank })),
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
        Assert.Equal(
            Sorted(Queries[name](Fixture.Orders.AsQueryable(), Fixture.Customers.AsQueryable())),
            Sorted(Queries[name](db.Orders, db.Customers)));
    }

    private static List<string> Sorted(IEnumerable<object?> rows)
        => rows.Select(r => r?.ToString() ?? "null").Order(StringComparer.Ordinal).ToList();

    public record Row(int K, int N);

    public class Pair
    {
        public int K { get; set; }
        public int N { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public int Rank { get; set; }
        public string Name { get; set; } = "";
        public string Code { get; set; } = "";
        public List<Tag> Tags { get; set; } = [];
    }

    public class Tag
    {
        public int Size { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Order>().OwnsMany(o => o.Tags);
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        // The rank 2 has two orders and the rank 1 has one, so that K and N of some groups are equal in the operands of Intersect and Except.
        public static List<Order> Orders =>
        [
            new() { Id = 1, Rank = 2, Name = "ann", Code = "x", Tags = [new() { Size = 4 }, new() { Size = 9 }] }, new() { Id = 2, Rank = 1, Name = "bob", Code = "y" },
            new() { Id = 3, Rank = 2, Name = "cid", Code = "z", Tags = [new() { Size = 5 }] }, new() { Id = 4, Rank = 3, Name = "bob", Code = "w" }
        ];

        public static List<Customer> Customers => [new() { Id = 1, Title = "one" }, new() { Id = 2, Title = "two" }, new() { Id = 3, Title = "three" }];

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create(MongoQueryProvider.NativeOnly);
            db.AddRange(Orders);
            db.AddRange(Customers);
            await db.SaveChangesAsync();
        }

        public Db Create(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
