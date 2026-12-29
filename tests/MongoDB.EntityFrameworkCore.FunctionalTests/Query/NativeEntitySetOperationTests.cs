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
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using Context = MongoDB.EntityFrameworkCore.FunctionalTests.Query.NativeSetOperationOperandTests.Context;
using Order = MongoDB.EntityFrameworkCore.FunctionalTests.Query.NativeSetOperationOperandTests.Order;
using Owner = MongoDB.EntityFrameworkCore.FunctionalTests.Query.NativeSetOperationOperandTests.Owner;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Set operations over whole entities: operands that read a reference or a collection of the entity, set operations as operands, and joins, Includes and
/// collections read from the combined entities.
/// </summary>
public class NativeEntitySetOperationTests(NativeSetOperationOperandTests.Fixture fixture)
    : IClassFixture<NativeSetOperationOperandTests.Fixture>
{
    private static readonly Dictionary<string, Func<Context, IQueryable<Order>>> OrderOperands = new()
    {
        ["plain"] = s => s.Orders.Where(o => o.Id < 3),
        ["required reference"] = s => s.Orders.Where(o => o.Owner!.Name == "Alice"),
        ["optional reference"] = s => s.Orders.Where(o => o.Reviewer!.Name != "Bob"),
        ["no reference"] = s => s.Orders.Where(o => o.Reviewer == null),
        ["two references"] = s => s.Orders.Where(o => o.Owner!.Name == "Alice" || o.Reviewer!.Name == "Alice"),
        ["chain"] = s => s.Orders.Where(o => o.Owner!.Region!.Name == "East"),
        ["sorted by reference, paged"] = s => s.Orders.OrderBy(o => o.Reviewer!.Name).ThenBy(o => o.Id).Skip(1).Take(3),
        ["paged, then reference"] = s => s.Orders.OrderByDescending(o => o.Id).Take(4).Where(o => o.Owner!.Name == "Bob"),
        ["reference, distinct"] = s => s.Orders.Where(o => o.Owner!.Name == "Alice").Distinct(),
        ["joined"] = s => s.Orders.Join(s.Owners, o => o.OwnerId, w => w.Id, (o, w) => o),
        ["computed sort by reference"] = s => s.Orders.OrderBy(o => o.Owner!.Name.Length).ThenBy(o => o.Id).Take(3),
        ["Concat, then reference, paged"] = s => s.Orders.Where(o => o.Id > 1).Concat(s.Orders.Where(o => o.Id < 3))
            .Where(o => o.Owner!.Name == "Alice").OrderBy(o => o.Id).Take(2)
    };

    private static readonly Dictionary<string, Func<Context, IQueryable<Owner>>> OwnerOperands = new()
    {
        ["plain"] = s => s.Owners.Where(o => o.Id < 3),
        ["count"] = s => s.Owners.Where(o => o.Orders.Count > 1),
        ["count, then reference"] = s => s.Owners.Where(o => o.Orders.Count > 0).Where(o => o.Region!.Name == "West"),
        ["sorted by count, paged"] = s => s.Owners.OrderByDescending(o => o.Orders.Count).ThenBy(o => o.Id).Take(2),
        ["any"] = s => s.Owners.Where(o => o.Orders.Any(x => x.Total > 5)),
        ["sum"] = s => s.Owners.Where(o => o.Orders.Sum(x => x.Total) > 10),
        // Each owner once for every order.
        ["joined to many"] = s => s.Owners.OrderBy(w => w.Id).Take(3).Join(s.Orders, w => w.Id, o => o.OwnerId, (w, o) => w)
    };

    public static IEnumerable<object[]> OrderOperandNames
        => OrderOperands.Keys.Select(name => new object[] { name });

    public static IEnumerable<object[]> OwnerOperandNames
        => OwnerOperands.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(OrderOperandNames))]
    public void Combines_orders(string name)
        => CombinesWithEvery(OrderOperands, name, o => o.Id);

    [Theory]
    [MemberData(nameof(OwnerOperandNames))]
    public void Combines_owners(string name)
        => CombinesWithEvery(OwnerOperands, name, o => o.Id);

    [Fact]
    public void Combines_set_operations()
    {
        Three(OrderOperands["required reference"], OrderOperands["optional reference"], OrderOperands["chain"], o => o.Id);
        Three(OrderOperands["plain"], OrderOperands["sorted by reference, paged"], OrderOperands["plain"], o => o.Id);
        Three(OwnerOperands["count"], OwnerOperands["plain"], OwnerOperands["joined to many"], o => o.Id);

        void Three<T>(Func<Context, IQueryable<T>> a, Func<Context, IQueryable<T>> b, Func<Context, IQueryable<T>> c, Func<T, int> id)
        {
            foreach (var (name1, first) in Operators<T>())
            {
                foreach (var (name2, second) in Operators<T>())
                {
                    var (ids1, ids2) = (Operator<int>(name1), Operator<int>(name2));
                    AssertIds(
                        $"(a {name1} b) {name2} c", s => second(first(a(s), b(s)), c(s)), ids2(ids1(Ids(a, id), Ids(b, id)), Ids(c, id)), id);
                    AssertIds(
                        $"a {name1} (b {name2} c)", s => first(a(s), second(b(s), c(s))), ids1(Ids(a, id), ids2(Ids(b, id), Ids(c, id))), id);
                }
            }
        }
    }

    private static readonly Dictionary<string, Func<IQueryable<Order>, Context, object?>> AfterOrders = new()
    {
        ["reference"] = (q, s) => q.Where(o => o.Owner!.Name == "Alice").OrderBy(o => o.Id).ToList(),
        ["optional reference"] = (q, s) => q.Where(o => o.Reviewer!.Name != "Bob").OrderBy(o => o.Id).ToList(),
        ["no reference"] = (q, s) => q.Where(o => o.Reviewer == null).OrderBy(o => o.Id).ToList(),
        ["negated bool"] = (q, s) => q.Where(o => !o.Reviewer!.Flag).OrderBy(o => o.Id).ToList(),
        ["chain"] = (q, s) => q.Where(o => o.Owner!.Region!.Name == "West").OrderBy(o => o.Id).ToList(),
        ["two references"] = (q, s) => q.Where(o => o.Owner!.Name == "Alice" || o.Reviewer!.Name == "Alice").OrderBy(o => o.Id).ToList(),
        ["sorted by reference"] = (q, s) => q.OrderBy(o => o.Total).ThenBy(o => o.Reviewer!.Name).ThenByDescending(o => o.Id).ToList(),
        ["sorted by reference, paged"] = (q, s) => q.OrderBy(o => o.Owner!.Name).ThenBy(o => o.Id).Skip(1).Take(2).ToList(),
        ["sorted by reference, reversed"] = (q, s) => q.OrderBy(o => o.Owner!.Name).ThenBy(o => o.Id).Reverse().ToList(),
        ["paged, then reference"] = (q, s) => q.OrderBy(o => o.Id).Take(3).Where(o => o.Owner!.Name == "Alice").ToList(),
        ["paged, reference, paged"] = (q, s)
            => q.OrderBy(o => o.Id).Take(4).Where(o => o.Owner!.Name == "Alice").OrderByDescending(o => o.Id).Take(1).ToList(),
        ["reference, distinct, filter"] = (q, s)
            => q.Where(o => o.Owner!.Name == "Alice").Distinct().Where(o => o.Id > 1).OrderBy(o => o.Id).ToList(),

        ["Include"] = (q, s) => q.Include(o => o.Owner).OrderBy(o => o.Id).ToList(),
        ["Include, optional"] = (q, s) => q.Include(o => o.Reviewer).OrderBy(o => o.Id).ToList(),
        ["Include, two chains"] = (q, s) => q.Include(o => o.Owner!.Region).Include(o => o.Reviewer!.Region).OrderBy(o => o.Id).ToList(),
        ["Include, collection of the reference"] = (q, s) => q.AsTracking().Include(o => o.Owner!.Orders).OrderBy(o => o.Id).ToList(),
        ["Include, paged"] = (q, s) => q.Include(o => o.Owner).OrderByDescending(o => o.Id).Skip(1).Take(2).ToList(),
        ["Include, sorted by it, paged"] = (q, s) => q.Include(o => o.Owner).OrderBy(o => o.Owner!.Name).ThenBy(o => o.Id).Take(3).ToList(),
        ["Include, other reference"] = (q, s) => q.Include(o => o.Owner).Where(o => o.Reviewer!.Name == "Bob").OrderBy(o => o.Id).ToList(),
        ["Include, First"] = (q, s) => q.Include(o => o.Owner).OrderBy(o => o.Id).FirstOrDefault(),
        ["Include, Last"] = (q, s) => q.Include(o => o.Owner).OrderBy(o => o.Id).LastOrDefault(),
        ["Single of a reference"] = (q, s) => q.SingleOrDefault(o => o.Owner!.Name == "Carol"),

        ["Count"] = (q, s) => q.Count(o => o.Owner!.Name == "Alice"),
        ["Any"] = (q, s) => q.Any(o => o.Reviewer!.Name == "Alice"),
        ["Max"] = (q, s) => q.Max(o => (int?)o.Owner!.Id),
        ["Average"] = (q, s) => q.Average(o => (int?)o.Reviewer!.Id),
        ["Contains"] = (q, s) => q.Select(o => o.Owner).Contains(s.Owners.First(w => w.Id == 1)),

        ["projected reference"] = (q, s) => q.OrderBy(o => o.Id).Select(o => new { o.Id, o.Owner!.Name, Other = o.Reviewer!.Name }).ToList(),
        ["projected chain"] = (q, s) => q.OrderBy(o => o.Id).Select(o => o.Reviewer!.Region!.Name).ToList(),
        ["projected by the client"] = (q, s) => q.OrderBy(o => o.Id).Select(o => new { o.Id, T = Quote(o.Owner!.Name) }).ToList(),
        ["projected entities"] = (q, s) => q.OrderBy(o => o.Id).Select(o => new { o, o.Owner }).ToList().Select(x => Text(x.o) + Text(x.Owner)),
        ["reference itself"] = (q, s) => q.OrderBy(o => o.Id).Select(o => o.Owner).ToList(),
        ["reference itself, distinct"] = (q, s)
            => q.Select(o => o.Owner).Distinct().Where(o => o!.Id > 1).OrderBy(o => o!.Id).ToList(),
        ["reference itself, distinct, projected"] = (q, s) => q.Select(o => o.Owner).Distinct().Select(o => o!.Name).ToList().Order(),
        ["reference itself, distinct, Max"] = (q, s) => q.Select(o => o.Owner).Distinct().Max(o => (int?)o!.Id),
        ["projected reference, First"] = (q, s) => q.OrderByDescending(o => o.Id).Select(o => o.Owner!.Name).FirstOrDefault(),
        ["projected reference, Single"] = (q, s) => q.Where(o => o.Id == 2).Select(o => o.Owner!.Name).SingleOrDefault(),
        ["projected reference, Last"] = (q, s) => q.OrderByDescending(o => o.Id).Select(o => o.Reviewer!.Name).LastOrDefault(),
        ["projected references, First"] = (q, s) => q.OrderBy(o => o.Id).Select(o => new { o.Id, o.Owner!.Name }).FirstOrDefault(),
        ["projected reference, Max"] = (q, s) => q.Select(o => (int?)o.Owner!.Id).Max(),
        ["projected reference, Sum"] = (q, s) => q.Select(o => o.Owner!.Id).Sum(),
        ["projected reference, distinct, Count"] = (q, s) => q.Select(o => o.Owner!.Name).Distinct().Count(),
        ["projected, distinct, Count"] = (q, s) => q.Select(o => o.Tag).Distinct().Count(),
        ["projected, distinct, sorted"] = (q, s) => q.Select(o => o.Owner!.Name).Distinct().OrderByDescending(n => n).Take(2).ToList(),

        ["grouped by reference"] = (q, s)
            => q.GroupBy(o => o.Owner!.Name).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(x => x.Key),
        ["reference, grouped"] = (q, s)
            => q.Where(o => o.Owner!.Name == "Alice").GroupBy(o => o.Tag).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(x => x.Key),
        ["paged, grouped"] = (q, s)
            => q.OrderBy(o => o.Id).Take(3).GroupBy(o => o.Tag).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(x => x.Key),

        ["joined to many"] = (q, s)
            => q.Join(s.Orders, o => o.OwnerId, x => x.OwnerId, (o, x) => new { A = o.Id, B = x.Id }).OrderBy(x => x.A).ThenBy(x => x.B).ToList(),
        ["paged, joined to many, paged"] = (q, s)
            => q.OrderBy(o => o.Id).Take(2).Join(s.Orders, o => o.OwnerId, x => x.OwnerId, (o, x) => new { A = o.Id, B = x.Id })
                .OrderBy(x => x.A).ThenBy(x => x.B).Skip(1).Take(2).ToList(),
        ["joined to its owner"] = (q, s)
            => q.Join(s.Owners, o => o.OwnerId, w => w.Id, (o, w) => new { o.Id, w.Name }).OrderBy(x => x.Id).ToList()
    };

    private static readonly Dictionary<string, Func<IQueryable<Owner>, Context, object?>> AfterOwners = new()
    {
        ["count"] = (q, s) => q.Where(o => o.Orders.Count > 1).OrderBy(o => o.Id).ToList(),
        ["any"] = (q, s) => q.Where(o => o.Orders.Any(x => x.Total > 5)).OrderBy(o => o.Id).ToList(),
        ["none"] = (q, s) => q.Where(o => !o.Orders.Any()).OrderBy(o => o.Id).ToList(),
        ["sorted by count, paged"] = (q, s) => q.OrderByDescending(o => o.Orders.Count).ThenBy(o => o.Id).Skip(1).Take(1).ToList(),
        ["sorted, then by count"] = (q, s) => q.OrderBy(o => o.Flag).ThenByDescending(o => o.Orders.Count).ThenBy(o => o.Id).ToList(),
        ["paged, then count"] = (q, s) => q.OrderBy(o => o.Id).Take(2).Where(o => o.Orders.Count > 1).ToList(),
        ["count, then reference"] = (q, s)
            => q.Where(o => o.Orders.Count > 0).Where(o => o.Region!.Name == "West").OrderBy(o => o.Id).ToList(),
        ["count, Include"] = (q, s) => q.Where(o => o.Orders.Count > 1).Include(o => o.Orders).OrderBy(o => o.Id).ToList(),
        ["Include, filtered"] = (q, s) => q.Include(o => o.Orders.Where(x => x.Total > 3)).OrderBy(o => o.Id).ToList(),
        ["Include, with a reference"] = (q, s) => q.Include(o => o.Orders).Include(o => o.Region).OrderBy(o => o.Id).ToList(),
        ["Include, reference of the items"] = (q, s) => q.Include(o => o.Orders).ThenInclude(x => x.Reviewer).OrderBy(o => o.Id).ToList(),
        ["count, projected count"] = (q, s)
            => q.Where(o => o.Orders.Count > 1).OrderBy(o => o.Id).Select(o => new { o.Id, N = o.Orders.Count }).ToList(),
        ["count, grouped"] = (q, s)
            => q.Where(o => o.Orders.Count > 0).GroupBy(o => o.RegionId).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(x => x.Key),
        ["Count"] = (q, s) => q.Count(o => o.Orders.Count > 1),
        ["Max"] = (q, s) => q.Max(o => (int?)o.Orders.Count),
        ["Sum"] = (q, s) => q.Sum(o => o.Orders.Sum(x => x.Total)),
        ["joined, First"] = (q, s) => q.OrderByDescending(w => w.Id).Join(s.Orders, w => w.Id, o => o.OwnerId, (w, o) => w).FirstOrDefault()
    };

    public static IEnumerable<object[]> AfterOrdersNames
        => AfterOrders.Keys.Select(name => new object[] { name });

    public static IEnumerable<object[]> AfterOwnersNames
        => AfterOwners.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(AfterOrdersNames))]
    public void Reads_combined_orders(string name)
        => ReadsCombined(
            [
                (s => s.Orders.Where(o => o.Id > 1), s => s.Orders.Where(o => o.Id < 5)),
                (s => s.Orders.Where(o => o.Id > 3), s => s.Orders.Where(o => o.Id < 3)),
                (s => s.Orders.Where(o => o.Owner!.Name == "Alice"), s => s.Orders.Where(o => o.Owner!.Name != "Alice" && o.Reviewer != null))
            ],
            o => o.Id, (s, ids) => s.Orders.Where(o => ids.Contains(o.Id)), AfterOrders[name]);

    [Theory]
    [MemberData(nameof(AfterOwnersNames))]
    public void Reads_combined_owners(string name)
        => ReadsCombined(
            [
                (s => s.Owners.Where(o => o.Id > 1), s => s.Owners.Where(o => o.Id < 4)),
                (s => s.Owners.Where(o => o.Id > 2), s => s.Owners.Where(o => o.Id < 3)),
                (s => s.Owners.Where(o => o.Orders.Count > 1), s => s.Owners.Where(o => o.Orders.Count == 1))
            ],
            o => o.Id, (s, ids) => s.Owners.Where(o => ids.Contains(o.Id)), AfterOwners[name]);

    [Fact]
    public void Duplicates_of_Concat_have_their_references()
    {
        using var db = fixture.CreateContext();

        var orders = db.Orders.Where(o => o.Id < 3).Include(o => o.Owner).Include(o => o.Reviewer)
            .Concat(db.Orders.Where(o => o.Id == 1).Include(o => o.Owner).Include(o => o.Reviewer))
            .OrderBy(o => o.Id).AsNoTracking().ToList();

        Assert.Equal([(1, "Alice", "Bob"), (1, "Alice", "Bob"), (2, "Alice", null)], orders.Select(o => (o.Id, o.Owner!.Name, o.Reviewer?.Name)));
    }

    // The documents of the operands are compared without what was joined to filter them.
    [Fact]
    public void An_entity_is_the_same_whatever_was_joined_to_find_it()
    {
        using var db = fixture.CreateContext();

        var byOwner = db.Orders.Where(o => o.Owner!.Name == "Alice");
        var byReviewer = db.Orders.Where(o => o.Reviewer!.Name == "Bob");

        Assert.Equal([1, 2, 4, 5], byOwner.Union(byReviewer).Select(o => o.Id).ToList().Order());
        Assert.Equal([1], byOwner.Intersect(byReviewer).Select(o => o.Id).ToList());
        Assert.Equal([2, 5], byOwner.Except(byReviewer).Select(o => o.Id).ToList().Order());
    }

    [Fact]
    public void Captured_values_are_read_for_each_execution()
    {
        using var db = fixture.CreateContext();

        Assert.Equal([1, 2, 5], Run("Alice", "Bob", "West"));
        Assert.Equal([3, 6], Run("Alice", "Bob", "East"));
        Assert.Equal([7], Run("Carol", "Zed", "West"));

        List<int> Run(string owner, string other, string region)
            => db.Orders.Where(o => o.Owner!.Name == owner)
                .Union(db.Orders.Where(o => o.Owner!.Name == other))
                .Where(o => o.Owner!.Region!.Name == region)
                .OrderBy(o => o.Id).Select(o => o.Id).ToList();
    }

    [Fact]
    public void An_operand_of_a_derived_type_gives_the_base_type()
    {
        var animals = fixture.NewCollection();
        animals.Insert(
            new BsonDocument { { "_id", 1 }, { "_t", "Dog" }, { "KennelId", 1 }, { "Bark", "wuff" } },
            new BsonDocument { { "_id", 2 }, { "_t", "Cat" }, { "KennelId", 1 }, { "Lives", 9 } },
            new BsonDocument { { "_id", 3 }, { "_t", "Dog" }, { "KennelId", 2 }, { "Bark", "wau" } });
        var kennels = fixture.NewCollection("Kennels" + nameof(An_operand_of_a_derived_type_gives_the_base_type));
        kennels.Insert(new BsonDocument { { "_id", 1 }, { "Name", "North" } }, new BsonDocument { { "_id", 2 }, { "Name", "South" } });
        using var db = new AnimalContext(fixture, animals.Name, kennels.Name);

        IQueryable<Animal> dogs = db.Animals.OfType<Dog>().Where(d => d.Kennel!.Name == "North");
        var cats = db.Animals.Where(a => a is Cat);

        Assert.Equal(
            ["1 wuff North", "2 9 North"],
            cats.Concat(dogs).Include(a => a.Kennel).OrderBy(a => a.Id).ToList()
                .Select(a => $"{a.Id} {(a is Dog dog ? dog.Bark : ((Cat)a).Lives)} {a.Kennel!.Name}"));
        Assert.Equal(
            [3, 1],
            db.Animals.OfType<Dog>().Where(d => d.Kennel!.Name == "North").Union(db.Animals.OfType<Dog>())
                .OrderBy(d => d.Bark.Length).Select(d => d.Id).ToList());
        Assert.Equal([2], cats.Union(dogs).Where(a => a.Kennel!.Name == "North" && a.Id > 1).Select(a => a.Id).ToList());
    }

    // The page is taken first. A join defers it, and OfType must not run ahead of it then.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void OfType_after_a_join(MongoQueryProvider mode)
    {
        var animals = fixture.NewCollection(values: [mode]);
        animals.Insert(
            new BsonDocument { { "_id", 1 }, { "_t", "Cat" }, { "KennelId", 1 }, { "Lives", 9 } },
            new BsonDocument { { "_id", 2 }, { "_t", "Dog" }, { "KennelId", 1 }, { "Bark", "wuff" } },
            new BsonDocument { { "_id", 3 }, { "_t", "Dog" }, { "KennelId", 1 }, { "Bark", "wau" } });
        var kennels = fixture.NewCollection("Kennels" + nameof(OfType_after_a_join) + mode);
        kennels.Insert(new BsonDocument { { "_id", 1 }, { "Name", "North" } });
        using var db = new AnimalContext(fixture, animals.Name, kennels.Name, mode);

        var page = db.Animals.Join(db.Set<Kennel>(), a => a.KennelId, k => k.Id, (a, k) => a).OrderBy(a => a.Id).Take(2);

        AssertPage([2], page.OfType<Dog>());
        AssertPage([2, 3], page.OfType<Dog>().Concat(db.Animals.OfType<Dog>().Where(d => d.Id == 3)));
        AssertPage([2], db.Animals.Where(a => a.Kennel!.Name == "North").OrderBy(a => a.Id).Take(2).OfType<Dog>());

        static void AssertPage(int[] expected, IQueryable<Dog> dogs)
            => Assert.Equal(expected, dogs.ToList().Select(d => d.Id).Order());
    }

    // As without the set operation: the join of a required reference drops an order whose owner isn't there, and that of an optional one doesn't.
    [Fact]
    public void A_required_reference_to_nothing_drops_the_row()
    {
        var animals = fixture.NewCollection();
        animals.Insert(
            new BsonDocument { { "_id", 1 }, { "_t", "Dog" }, { "KennelId", 1 }, { "Bark", "wuff" } },
            new BsonDocument { { "_id", 2 }, { "_t", "Dog" }, { "KennelId", 77 }, { "Bark", "wau" } });
        var kennels = fixture.NewCollection("Kennels" + nameof(A_required_reference_to_nothing_drops_the_row));
        kennels.Insert(new BsonDocument { { "_id", 1 }, { "Name", "North" } });
        using var db = new AnimalContext(fixture, animals.Name, kennels.Name);

        var combined = db.Animals.Where(a => a.Id == 1).Union(db.Animals.Where(a => a.Id == 2));

        Assert.Equal([1, 2], combined.OrderBy(a => a.Id).ToList().Select(a => a.Id));
        Assert.Equal([1], combined.Include(a => a.Kennel).ToList().Select(a => a.Id));
        Assert.Equal(1, combined.Include(a => a.Kennel).OrderByDescending(a => a.Id).First().Id);
        Assert.Equal([1], db.Animals.Where(a => a.Kennel!.Name != "x").Union(db.Animals.Where(a => a.Id == 1)).ToList().Select(a => a.Id));
    }

    [Fact]
    public void A_reference_as_an_operand_is_refused()
    {
        foreach (var mode in new[] { MongoQueryProvider.Native, MongoQueryProvider.NativeOnly })
        {
            using var db = CreateContext(mode);

            // The driver's rows would be read as nulls.
            AssertNotTranslated(() => db.Orders.Select(o => o.Owner!).Concat(db.Owners).ToList());
            AssertNotTranslated(() => db.Owners.Union(db.Orders.Select(o => o.Owner!)).ToList());
            AssertNotTranslated(() => db.Orders.Select(o => o.Owner!).Except(db.Owners).ToList());
        }
    }

    private static readonly Dictionary<string, Func<IQueryable<Order>, IQueryable<Row>>> Projections = new()
    {
        ["members"] = q => q.Select(o => new Row { Name = o.Tag, Number = o.Total }),
        ["of a reference"] = q => q.Select(o => new Row { Name = o.Owner!.Name, Number = o.Total }),
        ["of an optional reference"] = q => q.Select(o => new Row { Name = o.Reviewer!.Name, Number = o.Id }),
        ["with a constant"] = q => q.Select(o => new Row { Name = "x", Number = o.Total }),
        ["distinct"] = q => q.Select(o => new Row { Name = o.Tag, Number = o.Total }).Distinct(),
        ["distinct, of a reference"] = q => q.Select(o => new Row { Name = o.Owner!.Name, Number = o.OwnerId }).Distinct(),
        ["filtered by a reference"] = q => q.Where(o => o.Owner!.Name == "Alice").Select(o => new Row { Name = o.Tag, Number = o.Total }),
        ["sorted, paged"] = q => q.OrderBy(o => o.Id).Skip(1).Take(2).Select(o => new Row { Name = o.Tag, Number = o.Total }),
        ["sorted by a reference, paged"]
            = q => q.OrderBy(o => o.Owner!.Name).ThenBy(o => o.Id).Take(2).Select(o => new Row { Name = o.Owner!.Name, Number = o.Total }),
        ["paged after"] = q => q.Select(o => new Row { Name = o.Owner!.Name, Number = o.Total }).OrderBy(r => r.Number).ThenBy(r => r.Name).Take(3),
        ["distinct, paged after"] = q => q.Select(o => new Row { Name = o.Owner!.Name, Number = o.Total }).Distinct()
            .Where(r => r.Number > 2).OrderBy(r => r.Number).ThenBy(r => r.Name).Skip(1).Take(2),
        ["grouped"] = q => q.GroupBy(o => o.Tag).Select(g => new Row { Name = g.Key, Number = g.Count() }),
        ["grouped by a reference"] = q => q.GroupBy(o => o.Owner!.Name).Select(g => new Row { Name = g.Key, Number = g.Sum(o => o.Total) })
    };

    public static IEnumerable<object[]> ProjectionNames
        => Projections.Keys.Select(name => new object[] { name });

    // `a.Concat(b).Select(..).Union(c.Select(..))`: the projection of a set operation, as an operand of another on either side or on both.
    [Theory]
    [MemberData(nameof(ProjectionNames))]
    public void Combines_projections_of_set_operations(string name)
    {
        foreach (var (inner, combineOrders) in Operators<Order>())
        {
            Func<Context, IQueryable<Row>> combined = s => Projections[name](
                combineOrders(s.Orders.Where(o => o.Owner!.Name != "Bob"), s.Orders.Where(o => o.Id > 2)));
            // The operators inside and outside don't depend on each other: the others are combined with one projection only.
            foreach (var (other, project) in Projections.Where(p => inner == "Concat" || p.Key == "members"))
            {
                Func<Context, IQueryable<Row>> plain = s => project(s.Orders.Where(o => o.Id < 6));
                foreach (var (outer, combine) in Operators<Row>())
                {
                    Check($"{inner}, {name}, {outer} {other}", s => combine(combined(s), plain(s)), combine(Alone(combined), Alone(plain)));
                    Check($"{other} {outer} ({inner}, {name})", s => combine(plain(s), combined(s)), combine(Alone(plain), Alone(combined)));
                }
            }

            Check($"{inner}, {name}, twice", s => combined(s).Union(combined(s)), Alone(combined).Union(Alone(combined)));
            Check(
                $"{inner}, {name}, three", s => combined(s).Concat(combined(s)).Except(Projections["members"](s.Orders)),
                Alone(combined).Concat(Alone(combined)).Except(Alone(s => Projections["members"](s.Orders))));
            Check(
                $"{inner}, {name}, followed", s => combined(s).Union(Projections["members"](s.Orders)).Where(r => r.Number > 2)
                    .GroupBy(r => r.Name).Select(g => new Row { Name = g.Key, Number = g.Count() }),
                Alone(combined).Union(Alone(s => Projections["members"](s.Orders))).Where(r => r.Number > 2)
                    .GroupBy(r => r.Name).Select(g => new Row { Name = g.Key, Number = g.Count() }));
        }

        IQueryable<Row> Alone(Func<Context, IQueryable<Row>> operand)
        {
            using var db = fixture.CreateContext();
            return operand(db).ToList().AsQueryable();
        }

        void Check(string text, Func<Context, IQueryable<Row>> query, IQueryable<Row> expected)
        {
            using var db = fixture.CreateContext();
            Assert.Equal($"{text}: {Text(expected.ToList().Order())}", $"{text}: {Text(query(db).ToList().Order())}");
        }
    }

    [Fact]
    public void Combines_values_of_set_operations()
    {
        using var db = fixture.CreateContext();
        var combined = db.Orders.Where(o => o.Id < 3).Concat(db.Orders.Where(o => o.Id == 3));

        Assert.Equal(["Alice", "Bob", "Carol", "Zed"], combined.Select(o => o.Owner!.Name).Union(db.Owners.Select(w => w.Name)).ToList().Order());
        Assert.Equal(["Carol", "Zed"], db.Owners.Select(w => w.Name).Except(combined.Select(o => o.Owner!.Name)).ToList().Order());
        Assert.Equal([1, 2, 3, 3, 10], combined.Select(o => o.Total).Distinct().Concat(combined.Select(o => o.Id)).ToList().Order());
        Assert.Equal(6, combined.Select(o => o.Tag).Concat(combined.Select(o => o.Tag)).Count());
    }

    // The $limit of First follows a join that can drop the row it would have found.
    [Fact]
    public void First_of_a_projected_reference_skips_a_row_without_it()
    {
        var animals = fixture.NewCollection();
        animals.Insert(
            new BsonDocument { { "_id", 1 }, { "_t", "Dog" }, { "KennelId", 77 }, { "Bark", "wuff" } },
            new BsonDocument { { "_id", 2 }, { "_t", "Dog" }, { "KennelId", 1 }, { "Bark", "wau" } });
        var kennels = fixture.NewCollection("Kennels" + nameof(First_of_a_projected_reference_skips_a_row_without_it));
        kennels.Insert(new BsonDocument { { "_id", 1 }, { "Name", "North" } });
        using var db = new AnimalContext(fixture, animals.Name, kennels.Name);

        var combined = db.Animals.Where(a => a.Id == 1).Concat(db.Animals.Where(a => a.Id == 2)).OrderBy(a => a.Id);

        Assert.Equal("North", combined.Select(a => a.Kennel!.Name).First());
        Assert.Equal("North", combined.Select(a => a.Kennel!.Name).Single());
        Assert.Equal(1, combined.Select(a => a.Id).First());
    }

    // The driver translates the whole query as it was written.
    [Fact]
    public void DriverLinq_reads_references_and_collections_of_combined_entities()
    {
        using var db = CreateContext(MongoQueryProvider.DriverLinq);
        var orders = db.Orders.Where(o => o.Id > 2).Concat(db.Orders.Where(o => o.Id < 3));

        Assert.Equal(3, orders.Count(o => o.Owner!.Name == "Alice"));
        Assert.Equal(4, orders.Max(o => o.Owner!.Id));
        Assert.Equal(
            ["Alice", "Alice", "Bob", "Carol", "Alice", "Bob", "Zed"], orders.OrderBy(o => o.Id).Select(o => new { o.Id, o.Owner!.Name }).ToList().Select(x => x.Name));
        Assert.Equal(
            [("Alice", 3), ("Bob", 2), ("Carol", 1), ("Zed", 1)],
            orders.GroupBy(o => o.Owner!.Name).Select(g => new { g.Key, N = g.Count() }).ToList().Select(x => (x.Key, x.N)).Order());
        Assert.Equal(3, db.Orders.Where(o => o.Owner!.Name == "Alice").Concat(db.Orders.Where(o => o.Id == 3)).Count(o => o.Owner!.Name == "Alice"));
    }

    // What can't be translated after the set operation has no fallback either, because the driver doesn't know the joins of the operands.
    [Fact]
    public void Operands_with_joins_have_no_fallback()
    {
        foreach (var mode in new[] { MongoQueryProvider.Native, MongoQueryProvider.NativeOnly })
        {
            using var db = CreateContext(mode);

            var message = AssertNotTranslated(
                () => db.Orders.Where(o => o.Owner!.Name == "Alice").Concat(db.Orders.Where(o => o.Id == 3))
                    .OrderBy(o => o.Id).Take(3).GroupBy(o => o.Owner!.Name).Select(g => new { g.Key, N = g.Count() }).ToList());

            Assert.Contains("an operand that joins another collection", message);
            Assert.DoesNotContain("owned objects", message);
        }
    }

    // Compared by value, as the server does.
    private record Row : IComparable<Row>
    {
        public string? Name { get; init; }
        public int Number { get; init; }

        public int CompareTo(Row? other)
            => (Name, Number).CompareTo((other!.Name, other.Number));
    }

    private Context CreateContext(MongoQueryProvider mode)
        => new(new DbContextOptionsBuilder()
            .UseMongoDB(fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    // Intersect and Except are refused by EF Core's own exception.
    private static string AssertNotTranslated(Action query)
    {
        var message = Assert.ThrowsAny<InvalidOperationException>(query).Message;
        Assert.Contains("could not be translated", message);
        return message;
    }

    private static string Quote(string value)
        => "<" + value + ">";

    // Entities are compared by their documents, which are equal when their ids are.
    private void CombinesWithEvery<T>(Dictionary<string, Func<Context, IQueryable<T>>> operands, string name, Func<T, int> id)
    {
        var a = operands[name];
        foreach (var (other, b) in operands)
        {
            foreach (var (operatorName, combine) in Operators<T>())
            {
                AssertIds($"{name} {operatorName} {other}", s => combine(a(s), b(s)), Operator<int>(operatorName)(Ids(a, id), Ids(b, id)), id);
            }
        }
    }

    // The same operators over the same entities, found by their ids.
    private void ReadsCombined<T>(
        (Func<Context, IQueryable<T>> A, Func<Context, IQueryable<T>> B)[] operands, Func<T, int> id, Func<Context, int[], IQueryable<T>> byIds,
        Func<IQueryable<T>, Context, object?> read)
        where T : class
    {
        foreach (var (a, b) in operands)
        {
            foreach (var (name, combine) in Operators<T>())
            {
                var ids = Operator<int>(name)(Ids(a, id), Ids(b, id)).ToArray();
                if (ids.Distinct().Count() < ids.Length)
                {
                    continue;
                }

                foreach (var tracking in new[] { QueryTrackingBehavior.TrackAll, QueryTrackingBehavior.NoTracking })
                {
                    Assert.Equal($"{name} {tracking}: " + Read(s => byIds(s, ids)), $"{name} {tracking}: " + Read(s => combine(a(s), b(s))));

                    string Read(Func<Context, IQueryable<T>> rows)
                    {
                        using var db = fixture.CreateContext();
                        return Text(read(rows(db).AsTracking(tracking), db));
                    }
                }
            }
        }
    }

    private static string Text(object? value)
        => value switch
        {
            null => "null",
            string text => text,
            Order order => $"O{order.Id}[{Text(order.Owner, order)}/{Text(order.Reviewer, order)}]",
            Owner owner => Text(owner, null),
            IEnumerable rows => string.Join(" ", rows.Cast<object?>().Select(Text)),
            _ => value.ToString()!
        };

    private static string Text(Owner? owner, Order? from)
        => owner is null
            ? ""
            : $"W{owner.Id}({owner.Region?.Name}:{string.Join("+", owner.Orders.Where(o => o != from).Select(o => o.Id + o.Reviewer?.Name).Order())})";

    private IQueryable<int> Ids<T>(Func<Context, IQueryable<T>> operand, Func<T, int> id)
    {
        using var db = fixture.CreateContext();
        return operand(db).ToList().Select(id).ToList().AsQueryable();
    }

    private void AssertIds<T>(string name, Func<Context, IQueryable<T>> query, IQueryable<int> expected, Func<T, int> id)
        => Assert.Equal($"{name}: {string.Join(" ", expected.ToList().Order())}", $"{name}: {string.Join(" ", Ids(query, id).Order())}");

    private static (string Name, Func<IQueryable<T>, IQueryable<T>, IQueryable<T>> Combine)[] Operators<T>()
        => [.. new[] { "Concat", "Union", "Intersect", "Except" }.Select(name => (name, Operator<T>(name)))];

    private static Func<IQueryable<T>, IQueryable<T>, IQueryable<T>> Operator<T>(string name)
        => name switch
        {
            "Concat" => (x, y) => x.Concat(y),
            "Union" => (x, y) => x.Union(y),
            "Intersect" => (x, y) => x.Intersect(y),
            _ => (x, y) => x.Except(y)
        };

    private class Kennel
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    private abstract class Animal
    {
        public int Id { get; set; }
        public int KennelId { get; set; }
        public Kennel? Kennel { get; set; }
    }

    private class Dog : Animal
    {
        public string Bark { get; set; } = "";
    }

    private class Cat : Animal
    {
        public int Lives { get; set; }
    }

    private class AnimalContext(NativeSetOperationOperandTests.Fixture fixture, string animals, string kennels,
        MongoQueryProvider mode = MongoQueryProvider.NativeOnly) : DbContext(
        new DbContextOptionsBuilder()
            .UseMongoDB(
                fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options)
    {
        public DbSet<Animal> Animals => Set<Animal>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Kennel>().ToCollection(kennels);
            modelBuilder.Entity<Animal>(b =>
            {
                b.ToCollection(animals);
                b.HasDiscriminator<string>("_t").HasValue<Dog>("Dog").HasValue<Cat>("Cat");
                b.HasOne(a => a.Kennel).WithMany().HasForeignKey(a => a.KennelId).IsRequired();
            });
        }
    }

    private class IgnoreCacheKeyFactory : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        private static int _count;

        public object Create(DbContext context, bool designTime)
            => System.Threading.Interlocked.Increment(ref _count);
    }
}
