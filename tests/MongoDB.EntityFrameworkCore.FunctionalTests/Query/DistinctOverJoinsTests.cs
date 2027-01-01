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
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using Context = MongoDB.EntityFrameworkCore.FunctionalTests.Query.NativeSetOperationOperandTests.Context;
using Order = MongoDB.EntityFrameworkCore.FunctionalTests.Query.NativeSetOperationOperandTests.Order;
using Owner = MongoDB.EntityFrameworkCore.FunctionalTests.Query.NativeSetOperationOperandTests.Owner;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A <c>Distinct</c> over the entity that the query started with, after joins that give it in several rows. The rows on the server hold the joined
/// documents too, which must not make two rows of one entity differ. Each result is compared with the same query over objects.
/// </summary>
public class DistinctOverJoinsTests(NativeSetOperationOperandTests.Fixture fixture) : IClassFixture<NativeSetOperationOperandTests.Fixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Owner>, IQueryable<Order>, IQueryable<Owner>>> Shapes = new()
    {
        ["one join"] = (w, o) => w.Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Distinct(),
        ["reference and join"] = (w, o) => w.Where(x => x.Region!.Name == "West").Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Distinct(),
        ["join, then reference"] = (w, o) => w.Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Where(x => x.Region!.Name == "West").Distinct(),
        ["two joins"] = (w, o) => w.Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Join(o, x => x.Id, y => y.ReviewerId, (x, y) => x).Distinct(),
        ["two joins that nothing reads"] = (w, o)
            => w.Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Distinct(),
        ["reference and join, filtered by the joined"] = (w, o)
            => w.Where(x => x.Region!.Name == "West").Join(o, x => x.Id, y => y.OwnerId, (x, y) => new { x, y }).Where(z => z.y.Total < 10)
                .Select(z => z.x).Distinct(),
        ["sorted before, paged after"] = (w, o)
            => w.Where(x => x.Region!.Name == "West").Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Distinct().OrderBy(x => x.Id).Take(2),
        ["filtered after"] = (w, o)
            => w.Where(x => x.Region!.Name == "West").Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Distinct().Where(x => x.Id > 1),
        ["Concat"] = (w, o)
            => w.Where(x => x.Region!.Name == "West").Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Distinct().Concat(w.Where(x => x.Id == 2)),
        ["paged before"] = (w, o)
            => w.OrderBy(x => x.Id).Take(3).Where(x => x.Region!.Name == "West").Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Distinct(),
        ["collection and two references"] = (w, o)
            => w.Where(x => x.Orders.Any()).Where(x => x.Region!.Name == "West").Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Distinct(),
        ["twice"] = (w, o)
            => w.Where(x => x.Region!.Name == "West").Join(o, x => x.Id, y => y.OwnerId, (x, y) => x).Distinct().OrderBy(x => x.Id).Take(1).Distinct()
    };

    private static readonly Dictionary<string, Func<IQueryable<Order>, IQueryable<Owner>, object?>> AfterShapes = new()
    {
        ["rows"] = (q, w) => q.ToList().Select(o => o.Id).Order(),
        ["Where"] = (q, w) => q.Where(o => o.Total > 2).ToList().Select(o => o.Id).Order(),
        ["Include, optional"] = (q, w) => q.Include(o => o.Reviewer).ToList().OrderBy(o => o.Id).Select(o => o.Id + o.Reviewer!.Name),
        ["projected"] = (q, w) => q.Select(o => new { o.Id, o.Total }).ToList().OrderBy(o => o.Id),
        ["sorted, First"] = (q, w) => q.OrderByDescending(o => o.Id).First().Id,
        ["sorted, Last"] = (q, w) => q.OrderByDescending(o => o.Id).Last().Id,
        ["Count"] = (q, w) => q.Count(o => o.Total > 2),
        ["Sum"] = (q, w) => q.Sum(o => o.Total),
        ["grouped"] = (q, w) => q.GroupBy(o => o.OwnerId).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(g => g.Key),
        ["Contains"] = (q, w) => q.Contains(q.First(o => o.Id == 3))
    };

    public static IEnumerable<object[]> ShapeNames
        => Shapes.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(ShapeNames))]
    public void An_entity_is_there_once(string name)
    {
        var (owners, orders) = Load();
        var expected = Shapes[name](owners.AsQueryable(), orders.AsQueryable()).AsEnumerable().Select(w => w.Id).ToList();
        using var db = fixture.CreateContext();

        Assert.Equal(expected.Order(), Shapes[name](db.Owners, db.Orders).ToList().Select(w => w.Id).Order());
        Assert.Equal(expected.Order(), Shapes[name](db.Owners, db.Orders).Select(w => w.Id).ToList().Order());
        Assert.Equal(expected.Count, Shapes[name](db.Owners, db.Orders).Count());
    }

    public static IEnumerable<object[]> AfterShapeNames
        => AfterShapes.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(AfterShapeNames))]
    public void What_follows_reads_the_entity(string name)
    {
        var (owners, orders) = Load();
        foreach (var order in orders)
        {
            order.Owner = owners.Single(w => w.Id == order.OwnerId);
            order.Reviewer = owners.SingleOrDefault(w => w.Id == order.ReviewerId) ?? new() { Name = "" };
        }

        using var db = fixture.CreateContext();

        Assert.Equal(Text(Run(orders.AsQueryable(), owners.AsQueryable())), Text(Run(db.Orders, db.Owners)));

        object? Run(IQueryable<Order> rows, IQueryable<Owner> w)
            => AfterShapes[name](rows.Where(o => o.Owner!.Name != "Zed" && o.Reviewer!.Id > 0).Distinct(), w);

        static string Text(object? value)
            => value is System.Collections.IEnumerable rows ? string.Join(" ", rows.Cast<object>()) : value!.ToString()!;
    }

    // The array that Any reads is of the entity itself, like its fields.
    [Fact]
    public void After_a_collection_and_two_references()
    {
        using var db = fixture.CreateContext();
        var owners = db.Owners.Where(w => w.Orders.Any());

        Assert.Equal(
            [1, 4],
            owners.Where(w => w.Region!.Name == "West").Join(db.Regions, w => w.RegionId, r => r.Id, (w, r) => w).Distinct().ToList()
                .Select(w => w.Id).Order());
    }

    [Fact]
    public void After_a_join_that_has_no_lookup_it_is_refused()
    {
        using var db = fixture.CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Orders.Where(o => o.Owner!.Name == "Alice").Distinct().Join(db.Orders, o => o.Id + 1, x => x.Id, (o, x) => o).Distinct().ToList());
    }

    [Fact]
    public void A_join_that_can_drop_rows_is_refused_after_it()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Owner!.Name == "Alice" && o.Reviewer!.Name == "Bob").Distinct();

        Assert.Throws<NativeTranslationNotSupportedException>(() => orders.Include(o => o.Owner).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => orders.Where(o => o.Owner!.Name == "Alice").ToList());
    }

    // The null-conditional reads of an object that isn't there are the server's nulls, so the entities get an empty region instead.
    private (List<Owner>, List<Order>) Load()
    {
        using var db = fixture.CreateContext();
        var owners = db.Owners.Include(w => w.Region).AsNoTracking().ToList();
        foreach (var owner in owners)
        {
            owner.Region ??= new() { Name = "" };
        }

        var orders = db.Orders.AsNoTracking().ToList();
        owners.ForEach(owner => owner.Orders = orders.Where(o => o.OwnerId == owner.Id).ToList());
        return (owners, orders);
    }
}
