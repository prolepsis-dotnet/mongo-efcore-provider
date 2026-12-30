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

using System.Collections;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Results with members whose names differ only by case. The names of elements are case-sensitive, so each member has an element of its own.
/// Each result is compared with the same query over objects.
/// </summary>
public class MemberNamesByCaseTests(MemberNamesByCaseTests.Fixture fixture) : IClassFixture<MemberNamesByCaseTests.Fixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Order>, IEnumerable<object?>>> Queries = new()
    {
        ["Key_and_count"] = q => q.GroupBy(o => o.Rank).Select(g => new { a = g.Key, A = g.Count() }),
        ["Aggregates"] = q => q.GroupBy(o => o.Rank).Select(g => new { max = g.Max(o => o.Id), Max = g.Max(o => o.Score), MAX = g.Sum(o => o.Id) }),
        ["One_group"] = q => q.GroupBy(o => 1).Select(g => new { min = g.Min(o => o.Id), Min = g.Max(o => o.Id) }),
        ["Members_of_the_key"] = q => q.GroupBy(o => new { o.Name, o.Score }).Select(g => new { a = g.Key.Name, A = g.Key.Score }),
        ["Names_in_the_key"] = q => q.GroupBy(o => new { a = o.Name, A = o.Score }).Select(g => new { X = g.Key.a, Y = g.Key.A, N = g.Count() }),
        ["Whole_key"] = q => q.GroupBy(o => new { a = o.Name, A = o.Score }).Select(g => new { g.Key, key = g.Count() }),
        ["Whole_row_as_the_key"] = q => q.Select(o => new { P = o.Name, N = o.Score }).GroupBy(r => r).Select(g => new { n = g.Key.P, g.Key.N }),
        ["Text"] = q => q.GroupBy(o => o.Rank).Select(g => new { a = g.Key, A = g.Max(o => o.Name) }),
        ["List"] = q => q.GroupBy(o => o.Rank).Select(g => new { a = g.Key, A = g.OrderBy(o => o.Id).Select(o => o.Id).ToList() }),
        ["Class"] = q => q.GroupBy(o => o.Rank).Select(g => new Totals { total = g.Key, Total = g.Count() }),
        ["Result_selector"] = q => q.GroupBy(o => o.Rank, (k, g) => new { a = k, A = g.Count() }),
        ["In_an_object"] = q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, V = new { a = g.Key, A = g.Count() } }),
        ["Sorted"] = q => q.GroupBy(o => o.Rank).Select(g => new { a = g.Key, A = g.Count() }).OrderByDescending(r => r.A).ThenBy(r => r.a),
        ["Filtered"] = q => q.GroupBy(o => o.Rank).Select(g => new { a = g.Key, A = g.Count() }).Where(r => r.A > 1),
        ["Paged"] = q => q.GroupBy(o => o.Rank).Select(g => new { a = g.Key, A = g.Count() }).OrderBy(r => r.a).Take(2),
        ["Distinct"] = q => q.GroupBy(o => o.Rank).Select(g => new { a = g.Key, A = g.Count() }).Distinct(),
        ["GroupBy_after"] = q => q.GroupBy(o => o.Rank).Select(g => new { a = g.Key, A = g.Count() }).GroupBy(r => r.A).Select(g => new { n = g.Key, N = g.Sum(r => r.a) }),

        // A second name used to be read from the next free one, which here belongs to another member.
        ["Beside_a_numbered_name"] = q => q.GroupBy(o => o.Rank).Select(g => new { a = g.Key, A = g.Count(), A0 = g.Sum(o => o.Id) }),
        ["Beside_a_numbered_name_ahead"] = q => q.GroupBy(o => o.Rank).Select(g => new { A0 = g.Sum(o => o.Id), a = g.Key, A = g.Count() }),

        // Constructors, whose parameters may differ from the properties by case
        ["Record_key"] = q => q.GroupBy(o => new Pair(o.Rank, o.Id % 2)).Select(g => new { X = g.Key.a, Y = g.Key.A, N = g.Count() }),
        ["Record_key_swapped"] = q => q.GroupBy(o => new Swapped(o.Rank, o.Id % 2)).Select(g => new { X = g.Key.a, Y = g.Key.A, N = g.Count() }),
        ["Record_key_whole"] = q => q.GroupBy(o => new Pair(o.Rank, o.Id % 2)).Select(g => g.Key),
        ["Record_key_filtered"] = q => q.GroupBy(o => new Pair(o.Rank, o.Id % 2)).Where(g => g.Key.A == 0).Select(g => new { g.Key.a, N = g.Count() }),
        ["Record_key_sorted"] = q => q.GroupBy(o => new Pair(o.Rank, o.Id % 2)).OrderByDescending(g => g.Key.A).ThenBy(g => g.Key.a).Select(g => new { X = g.Key.a, Y = g.Key.A }),
        ["Record_rows_sorted"] = q => q.Select(o => new Pair(o.Rank, -o.Id)).OrderBy(r => r.A),
        ["Class_key_with_other_parameter_names"] = q => q.GroupBy(o => new Named(o.Rank, o.Id % 2)).Select(g => new { g.Key.First, g.Key.Second }),

        // Without a GroupBy
        ["Members"] = q => q.Select(o => new { a = o.Name, A = o.Score }),
        ["Computed_values"] = q => q.Select(o => new { a = o.Rank + 1, A = o.Rank + 2 }),
        ["Reference"] = q => q.Where(o => o.Other != null).Select(o => new { a = o.Name, A = o.Other!.Name }),
        ["Join"] = q => q.Join(q, x => x.Id, y => y.Id, (x, y) => new { a = x.Name, A = y.Score }),
        ["The_same_owned_object"] = q => q.Select(o => new { a = o.Home, A = o.Home, o.Id }),
        ["Two_entities"] = q => q.Select(o => new { a = o, A = o.Other }).AsEnumerable().Select(r => new { r.a.Id, Other = r.A?.Id }),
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
        Assert.SkipUnless(name != "List" || fixture.TestServer.SupportsSortArray, "Sorting the elements needs $sortArray (server 5.2+).");

        using var db = fixture.Create(mode);
        Assert.Equal(Rows(Fixture.Orders.AsQueryable()), Rows(db.Orders.AsNoTracking()));

        List<string> Rows(IQueryable<Order> orders)
        {
            var rows = Queries[name](orders).Select(Text);
            return name.EndsWith("orted", StringComparison.Ordinal) || name == "Paged" ? rows.ToList() : rows.Order(StringComparer.Ordinal).ToList();
        }
    }

    private static string Text(object? value)
        => value switch
        {
            null => "null",
            string or int => value.ToString()!,
            IEnumerable list => "[" + string.Join(", ", list.Cast<object?>().Select(Text)) + "]",
            _ => "{ " + string.Join(", ", value.GetType().GetProperties().Select(p => p.Name + " = " + Text(p.GetValue(value)))) + " }"
        };

    public record Pair(int a, int A);

    public record Swapped(int A, int a);

    public class Named(int first, int second)
    {
        public int First { get; } = first;
        public int Second { get; } = second;
        public override bool Equals(object? other) => other is Named n && (n.First, n.Second) == (First, Second);
        public override int GetHashCode() => (First, Second).GetHashCode();
    }

    public class Totals
    {
        public int total { get; set; }
        public int Total { get; set; }
    }

    public class Home
    {
        public string? City { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public int Rank { get; set; }
        public int? Score { get; set; }
        public string? Name { get; set; }
        public Home? Home { get; set; }
        public int? OtherId { get; set; }
        public Order? Other { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.OwnsOne(o => o.Home);
                b.HasOne(o => o.Other).WithMany().HasForeignKey(o => o.OtherId);
            });
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Order> Orders
        {
            get
            {
                var first = new Order { Id = 1, Rank = 1, Score = 7, Name = "a", Home = new() { City = "x" } };
                return
                [
                    first,
                    new() { Id = 2, Rank = 1, Score = 7, Name = "a", OtherId = 1, Other = first },
                    new() { Id = 3, Rank = 2, Name = "b", Home = new(), OtherId = 1, Other = first },
                    new() { Id = 4, Rank = 2, Score = 9 },
                    new() { Id = 5, Rank = 2, Score = 9, Name = "b" },
                    new() { Id = 6, Rank = 3, Score = 0, Name = "c" }
                ];
            }
        }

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
