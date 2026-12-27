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
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A missing member counts as null everywhere: a document without the element, or without the optional owned value
/// above it, answers as one that stores null. Each case is compared with LINQ over the same data.
/// </summary>
public class NativeMissingAsNullTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public int Id { get; set; }
        public int? N { get; set; }
        public int? Nb { get; set; }
        public int Max { get; set; }
        public string? Name { get; set; }
        public Home? Home { get; set; }
        public List<Item> Items { get; set; } = [];
    }

    public class Home
    {
        public int Zip { get; set; }
        public int? Floor { get; set; }
        public string? City { get; set; }
    }

    public class Item
    {
        public int? Rank { get; set; }
        public int? Other { get; set; }
        public Geo? Geo { get; set; }
    }

    public class Geo
    {
        public int Lat { get; set; }
    }

    // 1: everything present. 2: N missing, Nb null, no Home, no Name. 3: Home stored as null. 4: N null, Nb missing,
    // Home without Floor and City.
    private static readonly string[] Documents =
    [
        """
        { _id: 1, N: 5, Nb: 5, Max: 10, Name: "a", Home: { Zip: 1, Floor: 5, City: "a" },
          Items: [ { Rank: 1, Other: 2, Geo: { Lat: 1 } } ] }
        """,
        """
        { _id: 2, Nb: null, Max: 10, Items: [ { Rank: null, Other: null }, { Geo: null }, { Rank: 7 } ] }
        """,
        """
        { _id: 3, N: 1, Nb: 2, Max: 10, Name: null, Home: null, Items: [ { Rank: 3, Other: 3, Geo: { Lat: 9 } } ] }
        """,
        """
        { _id: 4, N: null, Max: 10, Name: "d", Home: { Zip: 20 }, Items: [] }
        """
    ];

    private static readonly Dictionary<string, (Func<IQueryable<Row>, IEnumerable<object?>> Query, Func<IEnumerable<Row>, IEnumerable<object?>> Linq)>
        Cases = new()
        {
            ["field == field"] = Ids(q => q.Where(x => x.N == x.Nb), r => r.Where(x => x.N == x.Nb)),
            ["field != field"] = Ids(q => q.Where(x => x.N != x.Nb), r => r.Where(x => x.N != x.Nb)),
            ["not (field == field)"] = Ids(q => q.Where(x => !(x.N == x.Nb)), r => r.Where(x => !(x.N == x.Nb))),
            ["(a ?? b) == null"] = Ids(q => q.Where(x => (x.N ?? x.Nb) == null), r => r.Where(x => (x.N ?? x.Nb) == null)),
            ["field < field"] = Ids(q => q.Where(x => x.N < x.Nb), r => r.Where(x => x.N < x.Nb)),
            ["field <= field"] = Ids(q => q.Where(x => x.N <= x.Nb), r => r.Where(x => x.N <= x.Nb)),
            ["field + 1 == field"] = Ids(q => q.Where(x => x.N + 1 == x.Nb), r => r.Where(x => x.N + 1 == x.Nb)),
            ["field + 1 == null"] = Ids(q => q.Where(x => x.N + 1 == null), r => r.Where(x => x.N + 1 == null)),
            ["Contains(field)"] = Ids(
                q => q.Where(x => new int?[] { null, 5 }.Contains(x.Nb)), r => r.Where(x => new int?[] { null, 5 }.Contains(x.Nb))),
            ["Select Contains(field)"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => new int?[] { null, 5 }.Contains(x.N)),
                r => r.OrderBy(x => x.Id).Select(x => new int?[] { null, 5 }.Contains(x.N))),
            ["Select not Contains(field)"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => !new int?[] { null, 5 }.Contains(x.N)),
                r => r.OrderBy(x => x.Id).Select(x => !new int?[] { null, 5 }.Contains(x.N))),
            ["Select field == null"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.N == null), r => r.OrderBy(x => x.Id).Select(x => x.N == null)),
            ["object.Equals(field, field)"] = Ids(
                q => q.Where(x => Equals(x.N, x.Nb)), r => r.Where(x => Equals(x.N, x.Nb))),
            ["string.Compare"] = Ids(
                q => q.Where(x => string.Compare(x.Name, x.Home!.City) == 0), r => r.Where(x => string.Compare(x.Name, x.Home?.City) == 0)),
            ["(flag ? a : b) == null"] = Ids(
                q => q.Where(x => (x.Max > 5 ? x.N : x.Nb) == null), r => r.Where(x => (x.Max > 5 ? x.N : x.Nb) == null)),
            ["conditional on field == field"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.N == x.Nb ? 1 : 2), r => r.OrderBy(x => x.Id).Select(x => x.N == x.Nb ? 1 : 2)),
            ["GroupBy one owned key"] = Values(
                q => q.GroupBy(x => x.Home!.City).Select(g => new { g.Key, C = g.Count() }).OrderBy(x => x.Key),
                r => r.GroupBy(x => x.Home?.City).Select(g => new { g.Key, C = g.Count() }).OrderBy(x => x.Key)),
            ["Distinct owned member"] = Values(
                q => q.Select(x => new { x.Home!.City }).Distinct().OrderBy(x => x.City),
                r => r.Select(x => new { City = x.Home?.City }).Distinct().OrderBy(x => x.City)),
            ["owned < constant"] = Ids(q => q.Where(x => x.Home!.Zip < 5), r => r.Where(x => x.Home?.Zip < 5)),
            ["owned < field"] = Ids(q => q.Where(x => x.Home!.Zip < x.Max), r => r.Where(x => x.Home?.Zip < x.Max)),
            ["field > owned"] = Ids(q => q.Where(x => x.Max > x.Home!.Zip), r => r.Where(x => x.Max > x.Home?.Zip)),
            ["not (owned < field)"] = Ids(q => q.Where(x => !(x.Home!.Zip < x.Max)), r => r.Where(x => !(x.Home?.Zip < x.Max))),
            ["owned + 1 < constant"] = Ids(q => q.Where(x => x.Home!.Zip + 1 < 5), r => r.Where(x => x.Home?.Zip + 1 < 5)),
            ["owned == field"] = Ids(q => q.Where(x => x.Home!.Zip == x.Nb), r => r.Where(x => x.Home?.Zip == x.Nb)),
            ["owned != field"] = Ids(q => q.Where(x => x.Home!.Zip != x.Nb), r => r.Where(x => x.Home?.Zip != x.Nb)),
            ["owned nullable == field"] = Ids(q => q.Where(x => x.Home!.Floor == x.N), r => r.Where(x => x.Home?.Floor == x.N)),
            ["owned string == string"] = Ids(q => q.Where(x => x.Home!.City == x.Name), r => r.Where(x => x.Home?.City == x.Name)),
            ["owned == null"] = Ids(q => q.Where(x => x.Home!.City == null), r => r.Where(x => x.Home?.City == null)),
            ["Select owned < constant"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.Home!.Zip < 5), r => r.OrderBy(x => x.Id).Select(x => x.Home?.Zip < 5)),
            ["Select field == field"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.N == x.Nb), r => r.OrderBy(x => x.Id).Select(x => x.N == x.Nb)),
            ["OrderBy field == field"] = Ids(
                q => q.OrderBy(x => x.N == x.Nb).ThenBy(x => x.Id), r => r.OrderBy(x => x.N == x.Nb).ThenBy(x => x.Id), ordered: true),
            ["Distinct one member"] = Values(
                q => q.Select(x => new { x.N }).Distinct().OrderBy(x => x.N), r => r.Select(x => new { x.N }).Distinct().OrderBy(x => x.N)),
            ["Distinct two members"] = Values(
                q => q.Select(x => new { x.N, x.Nb }).Distinct().OrderBy(x => x.N).ThenBy(x => x.Nb),
                r => r.Select(x => new { x.N, x.Nb }).Distinct().OrderBy(x => x.N).ThenBy(x => x.Nb)),
            ["GroupBy two keys"] = Values(
                q => q.GroupBy(x => new { x.N, x.Nb }).Select(g => new { g.Key.N, g.Key.Nb, C = g.Count() }).OrderBy(x => x.N).ThenBy(x => x.Nb),
                r => r.GroupBy(x => new { x.N, x.Nb }).Select(g => new { g.Key.N, g.Key.Nb, C = g.Count() }).OrderBy(x => x.N).ThenBy(x => x.Nb)),
            ["Union of members"] = Values(
                q => q.Select(x => new { V = x.N }).Union(q.Select(x => new { V = x.Nb })).OrderBy(x => x.V),
                r => r.Select(x => new { V = x.N }).Union(r.Select(x => new { V = x.Nb })).OrderBy(x => x.V)),
            ["Union of owned members"] = Values(
                q => q.Select(x => new { V = (int?)x.Home!.Zip }).Union(q.Select(x => new { V = x.Nb })).OrderBy(x => x.V),
                r => r.Select(x => new { V = x.Home?.Zip }).Union(r.Select(x => new { V = x.Nb })).OrderBy(x => x.V)),
            ["Union of bare members"] = Values(
                q => q.Select(x => x.N).Union(q.Select(x => x.Nb)).OrderBy(x => x), r => r.Select(x => x.N).Union(r.Select(x => x.Nb)).OrderBy(x => x)),
            ["Count(item == null)"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Rank == null)),
                r => r.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Rank == null))),
            ["Where(item == null).Count()"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.Items.Where(p => p.Rank == null).Count()),
                r => r.OrderBy(x => x.Id).Select(x => x.Items.Where(p => p.Rank == null).Count())),
            ["Count(item != null)"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Rank != null)),
                r => r.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Rank != null))),
            ["Count(item field == item field)"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Rank == p.Other)),
                r => r.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Rank == p.Other))),
            ["Count(item field != item field)"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Rank != p.Other)),
                r => r.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Rank != p.Other))),
            ["Any(item == null)"] = Ids(
                q => q.Where(x => x.Items.Any(p => p.Rank == null)), r => r.Where(x => x.Items.Any(p => p.Rank == null))),
            ["All(item == null)"] = Ids(
                q => q.Where(x => x.Items.All(p => p.Rank == null)), r => r.Where(x => x.Items.All(p => p.Rank == null))),
            ["Where count of item == item"] = Ids(
                q => q.Where(x => x.Items.Count(p => p.Rank == p.Other) > 0), r => r.Where(x => x.Items.Count(p => p.Rank == p.Other) > 0)),
            ["Count(item owned < constant)"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Geo!.Lat < 5)),
                r => r.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Geo?.Lat < 5))),
            ["Count(item owned == null)"] = Values(
                q => q.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Geo == null)),
                r => r.OrderBy(x => x.Id).Select(x => x.Items.Count(p => p.Geo == null))),
        };

    public static TheoryData<string> CaseNames => [.. Cases.Keys];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void A_missing_member_answers_as_null(string name)
    {
        var (query, linq) = Cases[name];
        var collection = database.NewCollection<Row>(values: [name.GetHashCode()]);
        collection.Insert(Documents.Select(BsonDocument.Parse).ToArray());

        using var db = SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb => mb.Entity<Row>(b =>
            {
                b.OwnsOne(x => x.Home);
                b.OwnsMany(x => x.Items, i => i.OwnsOne(p => p.Geo));
            }),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });

        var expected = linq(db.Entities.AsNoTracking().ToList()).ToList();
        var actual = query(db.Entities.AsNoTracking()).ToList();

        Assert.Equal(expected, actual);
    }

    private static (Func<IQueryable<Row>, IEnumerable<object?>>, Func<IEnumerable<Row>, IEnumerable<object?>>) Ids(
        Func<IQueryable<Row>, IQueryable<Row>> query, Func<IEnumerable<Row>, IEnumerable<Row>> linq, bool ordered = false)
        => (q => ordered
                ? query(q).ToList().Select(x => (object?)x.Id)
                : query(q).ToList().Select(x => x.Id).Order().Select(x => (object?)x),
            r => linq(r).Select(x => (object?)x.Id));

    private static (Func<IQueryable<Row>, IEnumerable<object?>>, Func<IEnumerable<Row>, IEnumerable<object?>>) Values<T>(
        Func<IQueryable<Row>, IQueryable<T>> query, Func<IEnumerable<Row>, IEnumerable<T>> linq)
        => (q => query(q).ToList().Select(x => (object?)x), r => linq(r).Select(x => (object?)x));
}
