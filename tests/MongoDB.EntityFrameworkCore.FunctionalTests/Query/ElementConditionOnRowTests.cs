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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A condition on the elements of an owned list that compares them with the row: through an object that the element owns, and in the aggregates of a group.
/// The members share names (<c>Rank</c>, <c>Name</c>) between the row, the element and its object, so a read from the wrong one gives other rows.
/// </summary>
public class ElementConditionOnRowTests(ElementConditionOnRowTests.Fixture fixture) : IClassFixture<ElementConditionOnRowTests.Fixture>
{
    // An object that is not there throws in LINQ to objects, so the second query, where there is one, says what EF Core's null propagation gives.
    private static readonly Dictionary<string, (Func<IQueryable<Owner>, IEnumerable<object?>> Query, Func<IQueryable<Owner>, IEnumerable<object?>>? Objects)> OwnedObjects = new()
    {
        ["Any"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Rank > o.Rank))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Rank > o.Rank)))),
        ["Any_less"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Rank < o.Rank))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Rank < o.Rank)))),
        ["Any_less_or_equal_mirrored"] = (q => Ids(q.Where(o => o.Items.Any(x => o.Rank >= x.Size!.Rank))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && o.Rank >= x.Size.Rank)))),
        ["Any_equal"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Rank == o.Rank))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Rank == o.Rank)))),
        ["Any_not_equal"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Rank != o.Rank))), q => Ids(q.Where(o => o.Items.Any(x => x.Size == null || x.Size.Rank != o.Rank)))),
        ["Any_equal_nullable"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Depth == o.Score))), q => Ids(q.Where(o => o.Items.Any(x => (x.Size == null ? null : x.Size.Depth) == o.Score)))),
        ["Any_not_equal_nullable"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Depth != o.Score))), q => Ids(q.Where(o => o.Items.Any(x => (x.Size == null ? null : x.Size.Depth) != o.Score)))),
        ["Any_less_nullable"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Depth < o.Score))), q => Ids(q.Where(o => o.Items.Any(x => (x.Size == null ? null : x.Size.Depth) < o.Score)))),
        ["Any_not_less"] = (q => Ids(q.Where(o => o.Items.Any(x => !(x.Size!.Rank < o.Rank)))), q => Ids(q.Where(o => o.Items.Any(x => !(x.Size != null && x.Size.Rank < o.Rank))))),
        ["Not_any"] = (q => Ids(q.Where(o => !o.Items.Any(x => x.Size!.Rank < o.Rank))), q => Ids(q.Where(o => !o.Items.Any(x => x.Size != null && x.Size.Rank < o.Rank)))),
        ["All"] = (q => Ids(q.Where(o => o.Items.All(x => x.Size!.Rank < o.Rank))), q => Ids(q.Where(o => o.Items.All(x => x.Size != null && x.Size.Rank < o.Rank)))),
        ["Count_where"] = (q => Ids(q.Where(o => o.Items.Count(x => x.Size!.Rank < o.Rank) == 1)), q => Ids(q.Where(o => o.Items.Count(x => x.Size != null && x.Size.Rank < o.Rank) == 1))),
        ["Where_Count"] = (q => Ids(q.Where(o => o.Items.Where(x => x.Size!.Rank < o.Rank).Count() == 1)), q => Ids(q.Where(o => o.Items.Where(x => x.Size != null && x.Size.Rank < o.Rank).Count() == 1))),
        ["Where_Sum"] = (q => Ids(q.Where(o => o.Items.Where(x => x.Size!.Rank < o.Rank).Sum(x => x.Price) > 2)), q => Ids(q.Where(o => o.Items.Where(x => x.Size != null && x.Size.Rank < o.Rank).Sum(x => x.Price) > 2))),
        ["Computed"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Rank + 1 < o.Rank))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Rank + 1 < o.Rank)))),
        ["Text"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Name == o.Name))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Name == o.Name)))),
        ["Text_not_equal"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Name != o.Name))), q => Ids(q.Where(o => o.Items.Any(x => x.Size == null || x.Size.Name != o.Name)))),
        ["Text_does_not_start_with"] = (q => Ids(q.Where(o => o.Items.All(x => !x.Size!.Name.StartsWith(o.Name)))), q => Ids(q.Where(o => o.Items.All(x => x.Size == null || !x.Size.Name.StartsWith(o.Name))))),
        ["Conditional"] = (q => Ids(q.Where(o => o.Items.Any(x => (x.Size!.Rank > 2 ? 1 : 5) < o.Rank))), q => Ids(q.Where(o => o.Items.Any(x => (x.Size != null && x.Size.Rank > 2 ? 1 : 5) < o.Rank)))),
        ["Converted"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Grade == o.Grade))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Grade == o.Grade)))),
        ["Nested_object"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Unit!.Rank < o.Rank))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Unit != null && x.Size.Unit.Rank < o.Rank)))),
        ["Both_owned"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Rank < o.Size!.Rank))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && o.Size != null && x.Size.Rank < o.Size.Rank)))),
        ["Both_owned_equal"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Depth == o.Size!.Depth))), q => Ids(q.Where(o => o.Items.Any(x => (x.Size == null ? null : x.Size.Depth) == (o.Size == null ? null : o.Size.Depth))))),
        ["Beside_own_member"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Price > o.Rank && x.Size!.Rank < 3))), q => Ids(q.Where(o => o.Items.Any(x => x.Price > o.Rank && x.Size != null && x.Size.Rank < 3)))),
        ["With_a_null_check"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size == null && x.Price > o.Rank))), null),
        ["With_a_not_null_check"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Rank > o.Rank))), null),
        ["Nested_list"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Parts.Any(p => p.Size!.Rank < o.Rank)))), q => Ids(q.Where(o => o.Items.Any(x => x.Parts.Any(p => p.Size != null && p.Size.Rank < o.Rank))))),
        ["List_of_the_object"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Size!.Codes.Contains(o.Rank)))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Codes.Contains(o.Rank))))),
        ["EF_Property"] = (q => Ids(q.Where(o => o.Items.Any(x => EF.Property<int>(x.Size!, "Rank") < o.Rank))), q => Ids(q.Where(o => o.Items.Any(x => x.Size != null && x.Size.Rank < o.Rank)))),
        ["Select_Count"] = (q => q.Select(o => new { o.Id, N = o.Items.Count(x => x.Size!.Rank < o.Rank) }), q => q.Select(o => new { o.Id, N = o.Items.Count(x => x.Size != null && x.Size.Rank < o.Rank) })),
        ["Values_Any"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Depth).Any(d => d < o.Rank))), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? null : x.Size.Depth).Any(d => d < o.Rank)))),
        ["Distinct_values_less"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank - o.Rank).Distinct().Any(d => d < -3))), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank - o.Rank).Distinct().Any(d => d < -3)))),
        ["Distinct_values_less_than_the_row"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank).Distinct().Any(r => r < o.Rank))), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank).Distinct().Any(r => r < o.Rank)))),
        ["Distinct_values_mirrored"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank).Distinct().Any(r => o.Rank >= r))), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank).Distinct().Any(r => o.Rank >= r)))),
        ["Distinct_values_constant"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank).Distinct().Any(r => r < 1))), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank).Distinct().Any(r => r < 1)))),
        ["Distinct_values_not_less"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank).Distinct().All(r => !(r < 1)))), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank).Distinct().All(r => !(r < 1))))),
        ["Distinct_values_not_equal"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank).Distinct().Any(r => r != o.Rank))), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank).Distinct().Any(r => r != o.Rank)))),
        ["Distinct_values_counted"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank).Distinct().Count(r => r < o.Rank) == 1)), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank).Distinct().Count(r => r < o.Rank) == 1))),
        ["Distinct_values_computed"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank).Distinct().Any(r => r + 1 < o.Rank))), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank).Distinct().Any(r => r + 1 < o.Rank)))),
        ["Distinct_values_filtered"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank).Distinct().Where(r => r < 1).Count() == 1)), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank).Distinct().Where(r => r < 1).Count() == 1))),
        ["Concat_values_less"] = (q => Ids(q.Where(o => o.Items.Select(x => x.Size!.Rank).Concat(o.Items.Select(x => x.Price)).Any(r => r < 1))), q => Ids(q.Where(o => o.Items.Select(x => x.Size == null ? (int?)null : x.Size.Rank).Concat(o.Items.Select(x => (int?)x.Price)).Any(r => r < 1)))),
        ["Object_of_the_row_only"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Price > o.Size!.Rank))), q => Ids(q.Where(o => o.Items.Any(x => o.Size != null && x.Price > o.Size.Rank)))),
        ["Object_of_the_row_computed"] = (q => Ids(q.Where(o => o.Items.Any(x => x.Price > o.Size!.Rank + 1))), q => Ids(q.Where(o => o.Items.Any(x => o.Size != null && x.Price > o.Size.Rank + 1)))),
        ["OrderBy_Count"] = (q => q.OrderBy(o => o.Items.Count(x => x.Size!.Rank < o.Rank)).ThenBy(o => o.Id).Take(2).Select(o => (object?)o.Id), q => q.OrderBy(o => o.Items.Count(x => x.Size != null && x.Size.Rank < o.Rank)).ThenBy(o => o.Id).Take(2).Select(o => (object?)o.Id)),
        ["After_SelectMany"] = (q => q.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Size!.Rank < r.i.Price && x.Size.Rank > r.o.Rank)).Select(r => new { r.o.Id, r.i.Price }), q => q.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Size != null && x.Size.Rank < r.i.Price && x.Size.Rank > r.o.Rank)).Select(r => new { r.o.Id, r.i.Price })),
        ["After_Join"] = (q => q.Join(q, o => o.OtherId, p => p.Id, (o, p) => new { o, p }).Where(r => r.o.Items.Any(x => x.Size!.Rank < r.p.Rank)).Select(r => (object?)r.o.Id), q => q.Join(q, o => o.OtherId, p => p.Id, (o, p) => new { o, p }).Where(r => r.o.Items.Any(x => x.Size != null && x.Size.Rank < r.p.Rank)).Select(r => (object?)r.o.Id)),
    };

    private static readonly Dictionary<string, (Func<IQueryable<Owner>, IEnumerable<object?>> Query, Func<IQueryable<Owner>, IEnumerable<object?>>? Objects)> Groups = new()
    {
        ["Sum"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Sum(r => r.Items.Count(x => x.Price > r.Rank)) }), null),
        ["Max"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Max(r => r.Items.Count(x => x.Price > r.Rank)) }), null),
        ["Min"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Min(r => r.Items.Count(x => x.Price > r.Rank)) }), null),
        ["Average"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Average(r => r.Items.Count(x => x.Price > r.Rank)) }), null),
        ["Count_of_Any"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Count(r => r.Items.Any(x => x.Price > r.Rank)) }), null),
        ["Count_of_All"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Count(r => r.Items.All(x => x.Price > r.Rank)) }), null),
        ["Where_Sum"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Where(r => r.Items.Any(x => x.Price > r.Rank)).Sum(r => r.Rank) }), null),
        ["Sum_beside_others"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, C = g.Count(), R = g.Max(r => r.Rank), N = g.Sum(r => r.Items.Count(x => x.Price > r.Rank) + r.Rank) }), null),
        ["Sum_of_filtered_Sum"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Sum(r => r.Items.Where(x => x.Price > r.Rank).Sum(x => x.Price)) }), null),
        ["Sum_nullable"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Sum(r => r.Items.Count(x => x.Price > r.Score)) }), null),
        ["Sum_nested_list"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Sum(r => r.Items.Count(x => x.Parts.Any(p => p.Rank > r.Rank))) }), null),
        ["Sum_of_owned_object"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Sum(r => r.Items.Count(x => x.Size!.Rank < r.Rank)) }), q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Sum(r => r.Items.Count(x => x.Size != null && x.Size.Rank < r.Rank)) })),
        ["Having"] = (q => q.GroupBy(o => o.Name).Where(g => g.Sum(r => r.Items.Count(x => x.Price > r.Rank)) > 1).Select(g => new { g.Key }), null),
        ["Having_and_the_same"] = (q => q.GroupBy(o => o.Name).Where(g => g.Sum(r => r.Items.Count(x => x.Price > r.Rank)) > 1).Select(g => new { g.Key, N = g.Sum(r => r.Items.Count(x => x.Price > r.Rank)) }), null),
        ["List"] = (q => q.GroupBy(o => o.Name).Select(g => new { g.Key, L = g.Select(r => r.Items.Count(x => x.Price > r.Rank)).ToList() }).AsEnumerable().Select(r => new { r.Key, L = r.L.Order() }), null),
        ["Compared_with_the_key"] = (q => q.GroupBy(o => o.Rank).Select(g => new { g.Key, N = g.Sum(r => r.Items.Count(x => x.Price > g.Key)) }), null),
        ["Key"] = (q => q.GroupBy(o => o.Items.Count(x => x.Price > o.Rank)).Select(g => new { g.Key, N = g.Count() }), null),
        ["Key_and_Sum"] = (q => q.GroupBy(o => new { o.Name, Any = o.Items.Any(x => x.Price > o.Rank) }).Select(g => new { g.Key, N = g.Sum(r => r.Items.Count(x => x.Price > r.Rank)) }), null),
        ["Filtered_first"] = (q => q.Where(o => o.Items.Any(x => x.Price > o.Rank)).GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Sum(r => r.Items.Count(x => x.Price > r.Rank)) }), null),
        ["Select_first_Sum"] = (q => q.Select(o => new { o.Id, o.Name, N = o.Items.Count(x => x.Price > o.Rank) }).GroupBy(r => r.Name).Select(g => new { g.Key, N = g.Sum(r => r.N) }), null),
        ["Select_first_Max"] = (q => q.Select(o => new { o.Id, o.Name, N = o.Items.Count(x => x.Price > o.Rank) }).GroupBy(r => r.Name).Select(g => new { g.Key, N = g.Max(r => r.N), C = g.Count(r => r.N > 0) }), null),
        ["Select_first_key"] = (q => q.Select(o => new { o.Id, N = o.Items.Count(x => x.Price > o.Rank) }).GroupBy(r => r.N).Select(g => new { g.Key, N = g.Count(), M = g.Max(r => r.Id) }), null),
        ["Select_first_filtered"] = (q => q.Select(o => new { o.Id, o.Name, N = o.Items.Count(x => x.Price > o.Rank) }).Where(r => r.N > 0).GroupBy(r => r.Name).Select(g => new { g.Key, N = g.Sum(r => r.N) }), null),
    };

    public static TheoryData<string> OwnedObjectNames => new(OwnedObjects.Keys);
    public static TheoryData<string> GroupNames => new(Groups.Keys);

    [Theory]
    [MemberData(nameof(OwnedObjectNames))]
    public void Compares_an_object_of_the_element_with_the_row(string name)
        => AssertSameRows(OwnedObjects[name]);

    [Theory]
    [MemberData(nameof(GroupNames))]
    public void Compares_an_element_with_the_grouped_row(string name)
        => AssertSameRows(Groups[name]);

    [Fact]
    public void Refuses_a_sorted_list_of_values_compared_with_the_grouped_row()
    {
        using var db = fixture.Create(MongoQueryProvider.NativeOnly);

        // The values are computed after the group is sorted, where the row is no longer the document (#470).
        Assert.Contains(
            "could not be translated",
            Assert.ThrowsAny<InvalidOperationException>(
                () => db.Owners.GroupBy(o => o.Name)
                    .Select(g => new { g.Key, L = g.OrderBy(r => r.Id).Select(r => r.Items.Count(x => x.Price > r.Rank)).ToList() }).ToList()).Message);
    }

#if !EF8
    [Fact]
    public void Deletes_by_an_object_of_the_element_compared_with_the_row()
    {
        using var db = fixture.Create(MongoQueryProvider.NativeOnly);
        using var transaction = db.Database.BeginTransaction();

        // Not the owner of an element without the object: a missing value is not less than another.
        Assert.Equal(3, db.Owners.Where(o => o.Items.Any(x => x.Size!.Rank < o.Rank)).ExecuteDelete());
        Assert.Equal([2, 4, 5], db.Owners.Select(o => o.Id).ToList().Order());

        transaction.Rollback();
    }
#endif

    private void AssertSameRows((Func<IQueryable<Owner>, IEnumerable<object?>> Query, Func<IQueryable<Owner>, IEnumerable<object?>>? Objects) query)
    {
        using var db = fixture.Create(MongoQueryProvider.NativeOnly);

        var expected = Text((query.Objects ?? query.Query)(Fixture.Owners.AsQueryable()));

        Assert.Equal(expected, Text(query.Query(db.Owners)));
    }

    private static IEnumerable<object?> Ids(IQueryable<Owner> owners)
        => owners.Select(o => (object?)o.Id);

    private static string Text(IEnumerable<object?> rows)
        => string.Join("\n", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));

    public enum Grade { Low, High }

    public class Owner
    {
        public int Id { get; set; }
        public int OtherId { get; set; }
        public string Name { get; set; } = "";
        public int Rank { get; set; }
        public int? Score { get; set; }
        public Grade Grade { get; set; }
        public OwnerSize? Size { get; set; }
        public List<Item> Items { get; set; } = [];
    }

    public class Item
    {
        public int Price { get; set; }
        public Size? Size { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Size
    {
        public string Name { get; set; } = "";
        public int Rank { get; set; }
        public int? Depth { get; set; }
        public Grade Grade { get; set; }
        public List<int> Codes { get; set; } = [];
        public Unit? Unit { get; set; }
    }

    public class Unit
    {
        public int Rank { get; set; }
    }

    public class Part
    {
        public int Rank { get; set; }
        public PartSize? Size { get; set; }
    }

    public class OwnerSize
    {
        public int Rank { get; set; }
        public int? Depth { get; set; }
    }

    public class PartSize
    {
        public int Rank { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Owner> Owners { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Owner>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.Rank).HasElementName("rk");
                b.Property(o => o.Grade).HasConversion<string>();
                b.OwnsOne(o => o.Size);
                b.OwnsMany(o => o.Items, i =>
                {
                    i.HasElementName("is");
                    i.OwnsOne(x => x.Size, s =>
                    {
                        s.HasElementName("sz");
                        s.Property(x => x.Rank).HasElementName("r");
                        s.Property(x => x.Grade).HasConversion<string>();
                        s.OwnsOne(x => x.Unit);
                    });
                    i.OwnsMany(x => x.Parts, p => p.OwnsOne(x => x.Size));
                });
            });
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Owner> Owners =>
        [
            new()
            {
                Id = 1, OtherId = 2, Name = "a", Rank = 2, Score = 1, Grade = Grade.High, Size = new() { Rank = 5 },
                Items =
                [
                    new() { Price = 1, Size = new() { Name = "a", Rank = 1, Depth = 1, Grade = Grade.High, Codes = [2, 7] }, Parts = [new() { Rank = 1, Size = new() { Rank = 9 } }, new() { Rank = 3 }] },
                    new() { Price = 5, Size = new() { Name = "t", Rank = 4, Unit = new() { Rank = 1 } } }
                ]
            },
            new()
            {
                Id = 2, OtherId = 3, Name = "b", Rank = 3,
                Items = [new() { Price = 3, Size = new() { Name = "u", Rank = 3, Codes = [4] }, Parts = [new() { Rank = 4, Size = new() { Rank = 2 } }] }]
            },
            // An element without the object, and one whose object has no value of its own.
            new() { Id = 3, OtherId = 1, Name = "a", Rank = 1, Score = 4, Size = new() { Rank = 1, Depth = 3 }, Items = [new() { Price = 7 }, new() { Price = 1, Size = new() { Name = "v", Rank = 0, Depth = 3, Unit = new() { Rank = 0 } } }] },
            new() { Id = 4, OtherId = 4, Name = "c", Rank = 0, Size = new() { Rank = 2, Depth = 2 } },
            new() { Id = 5, OtherId = 4, Name = "d", Rank = 6, Score = 2, Items = [new() { Price = 2 }] },
            new() { Id = 6, OtherId = 5, Name = "b", Rank = 4, Score = 3, Items = [new() { Price = 9, Size = new() { Name = "b", Rank = 6, Depth = 5 } }, new() { Price = 8, Size = new() { Name = "w", Rank = 2, Depth = 1 } }] }
        ];

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create(MongoQueryProvider.NativeOnly);
            db.AddRange(Owners);
            await db.SaveChangesAsync();
        }

        public Db Create(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder<Db>().UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
