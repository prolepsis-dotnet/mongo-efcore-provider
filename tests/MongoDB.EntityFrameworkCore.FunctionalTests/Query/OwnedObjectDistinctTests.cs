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
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Distinct</c> over whole owned objects compares their contents (#252): the mapped members, whatever else the stored documents hold. The expected
/// rows are those of LINQ to objects over the text of each row, because objects with equal contents have equal text.
/// </summary>
public class OwnedObjectDistinctTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    // The addresses of 1 to 4 are equal, and so are those of 6 and 7, which are missing.
    private static readonly string[] Documents =
    [
        "{ _id: 1, Title: 'a', Address: { City: 'x', Zip: null, Geo: { Lat: 1 } }, Home: { City: 'h', Zip: '1', Geo: null }, Lines: [{ Sku: 's', Note: null }, { Sku: 't', Note: null }] }",
        // Elements that aren't mapped
        "{ _id: 2, Title: 'a', Address: { City: 'x', Zip: null, Geo: { Lat: 1, Old: 1 }, OrderId1: 0 }, Home: { City: 'h', Zip: '1', Geo: null }, Lines: [{ Sku: 's', Note: null, _id: 4 }, { Sku: 't', Note: null }] }",
        // A missing value instead of a null
        "{ _id: 3, Title: 'a', Address: { City: 'x', Geo: { Lat: 1 } }, Home: { City: 'h', Zip: '1' }, Lines: [{ Sku: 's' }, { Sku: 't' }] }",
        // Another order
        "{ _id: 4, Title: 'b', Address: { Geo: { Lat: 1 }, Zip: null, City: 'x' }, Home: { Zip: '1', City: 'h', Geo: null }, Lines: [{ Note: null, Sku: 's' }, { Note: null, Sku: 't' }] }",
        "{ _id: 5, Title: 'b', Address: { City: 'x', Zip: null, Geo: { Lat: 2 } }, Home: { City: 'x', Zip: null, Geo: { Lat: 1 } }, Lines: [{ Sku: 't', Note: null, Geo: { Lat: 3 } }, { Sku: 's', Note: null }] }",
        "{ _id: 6, Title: 'b', Address: null, Home: { City: 'h', Zip: '2', Geo: null }, Lines: [] }",
        "{ _id: 7, Title: 'b', Home: { City: 'h', Zip: '2', Geo: null } }"
    ];

    private static string Text(Geo? geo) => geo is null ? "-" : geo.Lat.ToString();

    private static string Text(Address? address) => address is null ? "-" : $"{address.City}/{address.Zip ?? "-"}/{Text(address.Geo)}";

    private static string Text(Line line) => $"{line.Sku}:{line.Note ?? "-"}{line.Geo?.Lat}";

    private static string Text(IEnumerable<Line> lines) => $"[{string.Join(",", lines.Select(Text))}]";

    public static TheoryData<string> Cases => [.. Shapes.Keys];

    // Each shape gives the text of its rows; `distinct` applies Distinct where the shape does, or returns the rows as they are.
    private static readonly Dictionary<string, Func<IQueryable<Order>, Operator, IEnumerable<string>>> Shapes = new()
    {
        ["owned"] = (q, d) => Rows(q.Select(o => o.Address), d, Text),
        ["owned, required"] = (q, d) => Rows(q.Select(o => o.Home), d, Text),
        ["owned after a filter and a sort"] = (q, d) => Rows(q.Where(o => o.Id != 5).OrderBy(o => o.Title).Select(o => o.Address), d, Text),
        ["owned after paging"] = (q, d) => Rows(q.OrderBy(o => o.Id).Take(4).Select(o => o.Address), d, Text),
        ["nested owned"] = (q, d) => Rows(q.Select(o => o.Address!.Geo), d, Text),
        ["member"] = (q, d) => Rows(q.Select(o => new { o.Address }), d, r => Text(r.Address)),
        ["nested member"] = (q, d) => Rows(q.Select(o => new { o.Address!.Geo }), d, r => Text(r.Geo)),
        ["beside a scalar"] = (q, d) => Rows(q.Select(o => new { o.Title, o.Address }), d, r => r.Title + Text(r.Address)),
        ["renamed beside a scalar"] = (q, d) => Rows(q.Select(o => new { T = o.Title, A = o.Address }), d, r => r.T + Text(r.A)),
        ["beside the key"] = (q, d) => Rows(q.Select(o => new { o.Id, o.Address }), d, r => r.Id + Text(r.Address)),
        ["two owned"] = (q, d) => Rows(q.Select(o => new { o.Home, o.Address }), d, r => Text(r.Home) + Text(r.Address)),
        ["owned and its member"] = (q, d) => Rows(q.Select(o => new { o.Home, o.Home.City }), d, r => Text(r.Home) + r.City),
        ["owned and its owned"] = (q, d) => Rows(q.Select(o => new { o.Home, o.Home.Geo }), d, r => Text(r.Home) + Text(r.Geo)),
        ["beside a computed value"] = (q, d) => Rows(q.Select(o => new { N = o.Id % 2, o.Home }), d, r => r.N + Text(r.Home)),
        ["list"] = (q, d) => Rows(q.Select(o => o.Lines), d, Text),
        ["list beside a scalar"] = (q, d) => Rows(q.Select(o => new { o.Title, o.Lines }), d, r => r.Title + Text(r.Lines)),
        ["list and owned"] = (q, d) => Rows(q.Select(o => new { o.Lines, o.Home }), d, r => Text(r.Lines) + Text(r.Home)),
        ["DTO"] = (q, d) => Rows(q.Select(o => new Row { Title = o.Title, Lines = o.Lines }), d, r => r.Title + Text(r.Lines!)),
        ["DTO with an owned object that has its own"] = (q, d) => Rows(q.Select(o => new Row { Title = o.Title, Home = o.Home }), d, r => r.Title + Text(r.Home)),
        ["DTO with a constructor"] = (q, d) => Rows(q.Select(o => new Pair(o.Address, o.Lines)), d, r => Text(r.Address) + Text(r.Lines)),
        ["DTO with one argument"] = (q, d) => Rows(q.Select(o => new Holder(o.Home)), d, r => Text(r.Address)),
        ["constructor in a member"] = (q, d) => Rows(q.Select(o => new { o.Title, P = new Pair(o.Address, o.Lines) }), d, r => r.Title + Text(r.P.Address) + Text(r.P.Lines)),
        ["DTO after a filter on a reference"] = (q, d) => Rows(q.Where(o => o.Customer.Name == "n").Select(o => new Row { Home = o.Home, Lines = o.Lines }), d, r => Text(r.Home) + Text(r.Lines!)),
        ["owned twice"] = (q, d) => Rows(q.Select(o => new { A = o.Home, B = o.Home }), d, r => Text(r.A) + Text(r.B)),
        ["beside a captured value"] = (q, d) => Rows(q.Select(o => new { S = Suffix, o.Home }), d, r => r.S + Text(r.Home)),
        ["whole entity and owned"] = (q, d) => Rows(q.Select(o => new { o, o.Home }), d, r => r.o.Id + Text(r.Home)),
        ["filter on a reference"] = (q, d) => Rows(q.Where(o => o.Customer.Name == "n").Select(o => o.Address), d, Text),
        ["filter on a reference, beside a scalar"] = (q, d) => Rows(q.Where(o => o.Customer.Name == "n").Select(o => new { o.Title, o.Home }), d, r => r.Title + Text(r.Home)),
        ["filter on a reference, list"] = (q, d) => Rows(q.Where(o => o.Customer.Name == "n").Select(o => new { o.Title, o.Lines }), d, r => r.Title + Text(r.Lines)),
        ["filter on a reference of a reference"] = (q, d) => Rows(q.Where(o => o.Customer.Region.Name == "r").Select(o => new { o.Title, o.Address }), d, r => r.Title + Text(r.Address)),
        ["filter on two references"] = (q, d) => Rows(q.Where(o => o.Customer.Name == "n" && o.Other!.Name == "m").Select(o => o.Home), d, Text),
        ["sort by an optional reference"] = (q, d) => Rows(q.OrderBy(o => o.Other!.Name).Select(o => new { o.Title, o.Address }), d, r => r.Title + Text(r.Address)),
        ["paging after a filter on a reference"] = (q, d) => Rows(q.Where(o => o.Customer.Name == "n").OrderBy(o => o.Id).Take(3).Select(o => o.Address), d, Text),
        ["elements"] = (q, d) => Rows(q.SelectMany(o => o.Lines), d, Text),
        ["elements, filtered"] = (q, d) => Rows(q.SelectMany(o => o.Lines.Where(l => l.Sku == "s")), d, Text),
        ["elements, filtered afterwards"] = (q, d) => Rows(q.SelectMany(o => o.Lines).Where(l => l.Sku == "s"), d, Text),
        ["elements in query syntax"] = (q, d) => Rows(from o in q from l in o.Lines where o.Id < 4 select l, d, Text),
    };

    private static string Suffix => "s";

    public enum Operator { None, Distinct, Concat, Union }

    private static IEnumerable<string> Rows<T>(IQueryable<T> rows, Operator applied, Func<T, string> text)
        => (applied switch
        {
            Operator.Distinct => rows.Distinct(),
            Operator.Concat => rows.Concat(rows),
            Operator.Union => rows.Union(rows),
            _ => rows
        }).AsEnumerable().Select(text).ToList();

    [Theory, MemberData(nameof(Cases))]
    public void Concat_gives_the_rows_of_both_sides(string shape)
    {
        using var db = Create();

        var all = Shapes[shape](db.Orders.AsNoTracking(), Operator.None).ToList();
        Assert.Equal(all.Concat(all).Order(), Shapes[shape](db.Orders.AsNoTracking(), Operator.Concat).Order());
    }

    [Theory, MemberData(nameof(Cases))]
    public void Union_gives_objects_with_equal_contents_once(string shape)
    {
        using var db = Create();

        var all = Shapes[shape](db.Orders.AsNoTracking(), Operator.None).ToList();
        Assert.Equal(all.Distinct().Order(), Shapes[shape](db.Orders.AsNoTracking(), Operator.Union).Order());
    }

    // A set operator, or for LINQ to objects one that compares the text of the rows.
    private sealed class Sets(bool inMemory)
    {
        public IQueryable<T> Distinct<T>(IQueryable<T> rows, Func<T, string> text)
            => inMemory ? rows.AsEnumerable().DistinctBy(text).AsQueryable() : rows.Distinct();

        public IQueryable<T> Union<T>(IQueryable<T> first, IQueryable<T> second, Func<T, string> text)
            => inMemory ? Distinct(first.Concat(second), text) : first.Union(second);
    }

    private static readonly Dictionary<string, Func<IQueryable<Order>, Sets, object>> Combinations = new()
    {
        ["concat, filters"] = (q, s) => q.Where(o => o.Id < 3).Select(o => o.Home).Concat(q.Where(o => o.Id > 4).Select(o => o.Home)).AsEnumerable().Select(Text),
        ["union, filters"] = (q, s) => s.Union(q.Where(o => o.Id < 3).Select(o => o.Home), q.Where(o => o.Id > 4).Select(o => o.Home), Text).AsEnumerable().Select(Text),
        ["union, list, filters"] = (q, s) => s.Union(q.Where(o => o.Id < 3).Select(o => o.Lines), q.Where(o => o.Id > 4).Select(o => o.Lines), Text).AsEnumerable().Select(Text),
        ["concat, parameter names"] = (q, s) => q.Select(o => new { o.Title, o.Lines }).Concat(q.Select(x => new { x.Title, x.Lines })).AsEnumerable().Select(r => r.Title + Text(r.Lines)),
        ["distinct of a constructor, where"] = (q, s) => s.Distinct(q.Select(o => new Pair(o.Address, o.Lines)), p => Text(p.Address) + Text(p.Lines)).Where(p => p.Address != null && p.Address.City == "x").AsEnumerable().Select(p => Text(p.Address) + Text(p.Lines)),
        ["distinct of a constructor, sort"] = (q, s) => string.Join(";", s.Distinct(q.Select(o => new Holder(o.Home)), p => Text(p.Address)).OrderBy(p => p.Address.City).ThenBy(p => p.Address.Zip).AsEnumerable().Select(p => Text(p.Address))),
        ["union of a constructor"] = (q, s) => s.Union(q.Select(o => new Holder(o.Home)), q.Select(o => new Holder(o.Home)), p => Text(p.Address)).AsEnumerable().Select(p => Text(p.Address)),
        ["concat of a constructor, where"] = (q, s) => q.Select(o => new Holder(o.Home)).Concat(q.Select(o => new Holder(o.Home))).Where(p => p.Address.City == "x").AsEnumerable().Select(p => Text(p.Address)),
        ["concat, one side paged"] = (q, s) => q.OrderBy(o => o.Id).Take(2).Select(o => o.Home).Concat(q.Select(o => o.Home)).AsEnumerable().Select(Text),
        ["concat, other side paged"] = (q, s) => q.Select(o => o.Home).Concat(q.OrderByDescending(o => o.Id).Take(2).Select(o => o.Home)).AsEnumerable().Select(Text),
        ["union, both paged"] = (q, s) => s.Union(q.OrderBy(o => o.Id).Take(2).Select(o => o.Home), q.OrderByDescending(o => o.Id).Take(3).Select(o => o.Home), Text).AsEnumerable().Select(Text),
        ["paged after the select"] = (q, s) => q.OrderBy(o => o.Id).Select(o => o.Home).Take(2).Concat(q.Select(o => o.Home)).AsEnumerable().Select(Text),
        ["filtered after the select"] = (q, s) => q.Select(o => o.Home).Where(h => h.Zip == "2").Concat(q.Select(o => o.Home)).AsEnumerable().Select(Text),
        ["three concats"] = (q, s) => q.Where(o => o.Id < 3).Select(o => o.Home).Concat(q.Where(o => o.Id == 5).Select(o => o.Home)).Concat(q.Where(o => o.Id == 6).Select(o => o.Home)).AsEnumerable().Select(Text),
        ["concat then union"] = (q, s) => s.Union(q.Where(o => o.Id < 3).Select(o => o.Home).Concat(q.Where(o => o.Id == 5).Select(o => o.Home)), q.Select(o => o.Home), Text).AsEnumerable().Select(Text),
        ["union then concat"] = (q, s) => s.Union(q.Where(o => o.Id < 3).Select(o => o.Home), q.Where(o => o.Id < 6).Select(o => o.Home), Text).Concat(q.Where(o => o.Id < 3).Select(o => o.Home)).AsEnumerable().Select(Text),
        ["concat of a union"] = (q, s) => q.Where(o => o.Id < 3).Select(o => o.Home).Concat(s.Union(q.Select(o => o.Home), q.Where(o => o.Id < 3).Select(o => o.Home), Text)).AsEnumerable().Select(Text),
        ["distinct side, concat"] = (q, s) => s.Distinct(q.Select(o => o.Home), Text).Concat(q.Where(o => o.Id < 3).Select(o => o.Home)).AsEnumerable().Select(Text),
        ["concat, distinct side"] = (q, s) => q.Where(o => o.Id < 3).Select(o => o.Home).Concat(s.Distinct(q.Select(o => o.Home), Text)).AsEnumerable().Select(Text),
        ["concat, distinct"] = (q, s) => s.Distinct(q.Select(o => o.Address).Concat(q.Select(o => o.Address)), Text).AsEnumerable().Select(Text),
        ["concat, count"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).Count(),
        ["union, count"] = (q, s) => s.Union(q.Select(o => o.Address), q.Select(o => o.Address), Text).Count(),
        ["union, count predicate"] = (q, s) => s.Union(q.Select(o => o.Home), q.Select(o => o.Home), Text).Count(h => h.City == "h"),
        ["union, any"] = (q, s) => s.Union(q.Select(o => o.Home), q.Select(o => o.Home), Text).Any(h => h.City == "q"),
        ["union, where"] = (q, s) => s.Union(q.Select(o => new { o.Title, o.Home }), q.Select(o => new { o.Title, o.Home }), r => r.Title + Text(r.Home)).Where(r => r.Home.City == "h" && r.Title == "b").AsEnumerable().Select(r => r.Title + Text(r.Home)),
        ["concat, sort, page"] = (q, s) => string.Join(";", q.Select(o => new { o.Id, o.Home }).Concat(q.Select(o => new { o.Id, o.Home })).OrderBy(r => r.Home.City).ThenByDescending(r => r.Id).Skip(1).Take(4).AsEnumerable().Select(r => r.Id + Text(r.Home))),
        ["concat, first"] = (q, s) => Text(q.Where(o => o.Id == 5).Select(o => o.Home).Concat(q.Where(o => o.Id == 5).Select(o => o.Home)).First()),
        ["union, single"] = (q, s) => Text(s.Union(q.Where(o => o.Id == 5).Select(o => o.Home), q.Where(o => o.Id == 5).Select(o => o.Home), Text).Single()),
        ["concat, member"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).Select(h => h.City),
        ["union, member"] = (q, s) => s.Union(q.Select(o => o.Home), q.Select(o => o.Home), Text).Select(h => h.City),
        ["concat, list count"] = (q, s) => q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }).Concat(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines })).Where(r => r.Lines.Count > 1).Select(r => r.Id),
        ["concat, max"] = (q, s) => q.Select(o => new { o.Id, o.Home }).Concat(q.Select(o => new { o.Id, o.Home })).Max(r => r.Home.City)!,
        ["union, sum"] = (q, s) => s.Union(q.Select(o => new { N = o.Id % 2, o.Home }), q.Select(o => new { N = o.Id % 2, o.Home }), r => r.N + Text(r.Home)).Sum(r => r.N),
        ["concat, shadowing name"] = (q, s) => q.Select(o => new { Title = o.Home.City, o.Home }).Concat(q.Select(o => new { Title = o.Home.City, o.Home })).Where(r => r.Title == "x").AsEnumerable().Select(r => r.Title + Text(r.Home)),
        ["contains count"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).All(h => h.City != "q"),
        ["captured, both"] = (q, s) => { var t = "z"; return q.Select(o => new { T = t, o.Home }).Concat(q.Select(o => new { T = t, o.Home })).AsEnumerable().Select(r => r.T + Text(r.Home)); },
        ["concat, sort, first"] = (q, s) => "" + q.Select(o => new { o.Id, o.Home }).Concat(q.Select(o => new { o.Id, o.Home })).OrderByDescending(r => r.Id).First().Id,
        ["concat, first predicate"] = (q, s) => "" + q.Select(o => new { o.Id, o.Home }).Concat(q.Select(o => new { o.Id, o.Home })).First(r => r.Id == 5).Id,
        ["concat, single or default"] = (q, s) => "" + (q.Select(o => new { o.Id, o.Home }).Concat(q.Select(o => new { o.Id, o.Home })).SingleOrDefault(r => r.Id == 55) == null),
        ["concat, list any"] = (q, s) => q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Home, o.Lines }).Concat(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Home, o.Lines })).Where(r => r.Lines.Any(l => l.Sku == "s")).Select(r => r.Id),
        ["concat, any in a list"] = (q, s) => q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Home, o.Lines }).Concat(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Home, o.Lines })).Where(r => r.Lines.Any()).Select(r => r.Id),
        ["concat, not null"] = (q, s) => q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Home, o.Lines }).Concat(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Home, o.Lines })).Where(r => r.Home != null).Select(r => r.Id),
        ["concat, list count selected"] = (q, s) => q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }).Concat(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines })).Select(r => new { r.Id, N = r.Lines.Count }).AsEnumerable().Select(r => r.Id + ":" + r.N),
        ["concat, list members"] = (q, s) => q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }).Concat(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines })).Select(r => new { r.Id, S = r.Lines.Select(l => l.Sku).ToList() }).AsEnumerable().Select(r => r.Id + string.Join(",", r.S)),
        ["distinct, list count"] = (q, s) => s.Distinct(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Where(r => r.Lines.Count > 1).Select(r => r.Id),
        ["distinct, list count selected"] = (q, s) => s.Distinct(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, N = r.Lines.Count }).AsEnumerable().Select(r => r.Id + ":" + r.N),
        ["distinct, list count method"] = (q, s) => s.Distinct(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, N = r.Lines.Count() }).AsEnumerable().Select(r => r.Id + ":" + r.N),
        ["distinct, list any"] = (q, s) => s.Distinct(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Where(r => r.Lines.Any(l => l.Sku == "t")).Select(r => r.Id),
        ["distinct, nested in a list"] = (q, s) => s.Distinct(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Where(r => r.Lines.Any(l => l.Geo != null && l.Geo.Lat == 3)).Select(r => r.Id),
        ["distinct, filtered list count"] = (q, s) => s.Distinct(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Where(r => r.Lines.Where(l => l.Sku == "s").Count() == 1).Select(r => r.Id),
        ["distinct, first of a list"] = (q, s) => s.Distinct(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Where(r => r.Lines.First().Sku == "t").Select(r => r.Id),
        ["distinct, sort by list count"] = (q, s) => string.Join(";", s.Distinct(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).OrderBy(r => r.Lines.Count).ThenBy(r => r.Id).Select(r => r.Id)),
        ["distinct, list members"] = (q, s) => s.Distinct(q.Where(o => o.Id < 7).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, S = r.Lines.Select(l => l.Sku).ToList() }).AsEnumerable().Select(r => r.Id + string.Join(",", r.S)),
        ["distinct of lists, count"] = (q, s) => s.Distinct(q.Where(o => o.Id < 7).Select(o => o.Lines), Text).Where(l => l.Count == 2).AsEnumerable().Select(Text),
        ["concat, member max"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).Select(h => h.City).Max()!,
        ["concat, member contains"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).Select(h => h.City).Contains("x"),
        ["concat, member first"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).OrderBy(h => h.City).ThenBy(h => h.Zip).Select(h => h.City + h.Zip).First(),
        ["concat, nested sum"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).Where(h => h.Geo != null).Select(h => h.Geo!.Lat).Sum(),
        ["concat, member last"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).OrderBy(h => h.City).ThenBy(h => h.Zip).Select(h => h.City).Last(),
        ["concat, member distinct count"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).Select(h => h.City).Distinct().Count(),
        ["union, member max"] = (q, s) => s.Union(q.Select(o => o.Home), q.Select(o => o.Home), Text).Select(h => h.City).Max()!,
        ["union, member contains"] = (q, s) => s.Union(q.Select(o => o.Home), q.Select(o => o.Home), Text).Select(h => h.City).Contains("x"),
        ["union, member first"] = (q, s) => s.Union(q.Select(o => o.Home), q.Select(o => o.Home), Text).OrderBy(h => h.City).ThenBy(h => h.Zip).Select(h => h.City + h.Zip).First(),
        ["union, nested sum"] = (q, s) => s.Union(q.Select(o => o.Home), q.Select(o => o.Home), Text).Where(h => h.Geo != null).Select(h => h.Geo!.Lat).Sum(),
        ["union, member last"] = (q, s) => s.Union(q.Select(o => o.Home), q.Select(o => o.Home), Text).OrderBy(h => h.City).ThenBy(h => h.Zip).Select(h => h.City).Last(),
        ["union, member distinct count"] = (q, s) => s.Union(q.Select(o => o.Home), q.Select(o => o.Home), Text).Select(h => h.City).Distinct().Count(),
        ["distinct, whole first item"] = (q, s) => s.Distinct(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, L = r.Lines.First() }).AsEnumerable().Select(r => r.Id + Text(r.L)),
        ["distinct, member of a sorted item"] = (q, s) => s.Distinct(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, S = r.Lines.OrderBy(l => l.Note).ThenBy(l => l.Sku).First().Sku }).AsEnumerable().Select(r => r.Id + r.S),
        ["distinct, member of an object of an item"] = (q, s) => s.Distinct(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, S = r.Lines.Where(l => l.Geo != null).Select(l => l.Geo!.Lat).ToList() }).AsEnumerable().Select(r => r.Id + string.Join(",", r.S)),
        ["union, whole first item"] = (q, s) => s.Union(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, L = r.Lines.First() }).AsEnumerable().Select(r => r.Id + Text(r.L)),
        ["union, member of a sorted item"] = (q, s) => s.Union(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, S = r.Lines.OrderBy(l => l.Note).ThenBy(l => l.Sku).First().Sku }).AsEnumerable().Select(r => r.Id + r.S),
        ["union, member of an object of an item"] = (q, s) => s.Union(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, S = r.Lines.Where(l => l.Geo != null).Select(l => l.Geo!.Lat).ToList() }).AsEnumerable().Select(r => r.Id + string.Join(",", r.S)),
        ["concat, whole first item"] = (q, s) => q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }).Concat(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines })).Select(r => new { r.Id, L = r.Lines.First() }).AsEnumerable().Select(r => r.Id + Text(r.L)),
        ["concat, member of a sorted item"] = (q, s) => q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }).Concat(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines })).Select(r => new { r.Id, S = r.Lines.OrderBy(l => l.Note).ThenBy(l => l.Sku).First().Sku }).AsEnumerable().Select(r => r.Id + r.S),
        ["concat, member of an object of an item"] = (q, s) => q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }).Concat(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines })).Select(r => new { r.Id, S = r.Lines.Where(l => l.Geo != null).Select(l => l.Geo!.Lat).ToList() }).AsEnumerable().Select(r => r.Id + string.Join(",", r.S)),
        ["distinct, whole last item"] = (q, s) => s.Distinct(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, L = r.Lines.Last() }).AsEnumerable().Select(r => r.Id + Text(r.L)),
        ["distinct, whole item by position"] = (q, s) => s.Distinct(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Lines }), r => r.Id + Text(r.Lines)).Select(r => new { r.Id, L = r.Lines.ElementAt(0) }).AsEnumerable().Select(r => r.Id + Text(r.L)),
        ["concat, whole first item or none"] = (q, s) => q.Select(o => new { o.Id, o.Lines }).Concat(q.Select(o => new { o.Id, o.Lines })).Select(r => new { r.Id, L = r.Lines.FirstOrDefault() }).AsEnumerable().Select(r => r.Id + (r.L == null ? "-" : Text(r.L))),
        ["concat of lists, first items"] = (q, s) => q.Where(o => o.Id < 6).Select(o => o.Lines).Concat(q.Where(o => o.Id < 6).Select(o => o.Lines)).Select(l => l.First()).AsEnumerable().Select(Text),
        ["distinct, methods of members"] = (q, s) => s.Distinct(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Title, o.Home, o.Lines }), r => r.Id + Text(r.Lines)).Where(r => r.Title.Trim().StartsWith("b") && r.Home.City.Substring(0, 1) == "h").Select(r => r.Id),
        ["distinct, method of an item's member"] = (q, s) => s.Distinct(q.Where(o => o.Id < 6).Select(o => new { o.Id, o.Title, o.Home, o.Lines }), r => r.Id + Text(r.Lines)).Where(r => r.Lines.First().Sku.Trim() == "s").Select(r => r.Id),
        ["elements, filters"] = (q, s) => q.Where(o => o.Id < 3).SelectMany(o => o.Lines).Concat(q.Where(o => o.Id > 4).SelectMany(o => o.Lines)).AsEnumerable().Select(Text),
        ["elements, filtered inside"] = (q, s) => q.SelectMany(o => o.Lines.Where(l => l.Sku == "s")).Concat(q.SelectMany(o => o.Lines.Where(l => l.Sku == "t"))).AsEnumerable().Select(Text),
        ["elements, one side filtered inside"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines.Where(l => l.Sku == "t"))).AsEnumerable().Select(Text),
        ["elements, union, filtered afterwards"] = (q, s) => s.Union(q.SelectMany(o => o.Lines).Where(l => l.Sku == "s"), q.SelectMany(o => o.Lines), Text).AsEnumerable().Select(Text),
        ["elements, paged side"] = (q, s) => q.Where(o => o.Id < 5).OrderBy(o => o.Id).Take(2).SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines).OrderBy(l => l.Sku).Take(3)).AsEnumerable().Select(l => l.Sku),
        ["elements, paged before, other side"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.OrderByDescending(o => o.Id).Take(3).SelectMany(o => o.Lines)).AsEnumerable().Select(Text),
        ["elements, three"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.Where(o => o.Id == 5).SelectMany(o => o.Lines)).Concat(q.Where(o => o.Id < 2).SelectMany(o => o.Lines)).AsEnumerable().Select(Text),
        ["elements, nested"] = (q, s) => q.Where(o => o.Id == 5).SelectMany(o => o.Lines).Concat(s.Union(q.SelectMany(o => o.Lines), q.Where(o => o.Id < 2).SelectMany(o => o.Lines), Text)).AsEnumerable().Select(Text),
        ["elements, union then concat"] = (q, s) => s.Union(q.SelectMany(o => o.Lines), q.SelectMany(o => o.Lines), Text).Concat(q.SelectMany(o => o.Lines)).AsEnumerable().Select(Text),
        ["elements, distinct side"] = (q, s) => s.Distinct(q.SelectMany(o => o.Lines), Text).Concat(q.SelectMany(o => o.Lines)).AsEnumerable().Select(Text),
        ["elements, count"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines)).Count(),
        ["elements, union, count"] = (q, s) => s.Union(q.SelectMany(o => o.Lines), q.SelectMany(o => o.Lines), Text).Count(),
        ["elements, where, sort, page"] = (q, s) => string.Join(";", s.Union(q.SelectMany(o => o.Lines), q.SelectMany(o => o.Lines), Text).Where(l => l.Sku != "q").OrderByDescending(l => l.Sku).ThenBy(l => l.Note).Skip(1).Take(2).AsEnumerable().Select(l => l.Sku)),
        ["elements, first"] = (q, s) => Text(q.Where(o => o.Id == 5).SelectMany(o => o.Lines).Concat(q.Where(o => o.Id == 5).SelectMany(o => o.Lines)).First(l => l.Sku == "s")),
        ["elements, member"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines)).Select(l => l.Sku),
        ["elements, member, max"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines)).Select(l => l.Sku).Max()!,
        ["elements, member, distinct"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines)).Select(l => l.Sku).Distinct(),
        ["elements, all"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines)).All(l => l.Sku != "q"),
        ["elements, captured filter"] = (q, s) => { var sku = Suffix; return q.SelectMany(o => o.Lines).Where(l => l.Sku == sku).Concat(q.SelectMany(o => o.Lines).Where(l => l.Sku != sku)).AsEnumerable().Select(Text); },
        ["elements, concat, grouped"] = (q, s) => q.SelectMany(o => o.Lines.Where(l => l.Sku == "s")).Concat(q.SelectMany(o => o.Lines)).GroupBy(l => l.Sku).Select(g => new { g.Key, N = g.Count() }),
        ["elements, union, grouped"] = (q, s) => s.Union(q.SelectMany(o => o.Lines), q.SelectMany(o => o.Lines), Text).GroupBy(l => l.Sku).Select(g => new { g.Key, N = g.Count(l => l.Note == null), A = g.All(l => l.Sku == "s") }),
        ["elements, distinct, grouped"] = (q, s) => s.Distinct(q.SelectMany(o => o.Lines), Text).GroupBy(l => l.Geo == null).Select(g => new { g.Key, N = g.Count(), M = g.Max(l => l.Sku) }),
        ["elements, paged, grouped"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines)).OrderBy(l => l.Sku).Take(5).GroupBy(l => l.Sku).Select(g => new { g.Key, N = g.Count() }),
        ["objects, distinct, grouped"] = (q, s) => s.Distinct(q.Select(o => o.Home), Text).GroupBy(h => h.City).Select(g => new { g.Key, N = g.Count(), M = g.Max(h => h.Zip) }),
        ["objects, concat, grouped"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).GroupBy(h => h.City).Select(g => new { g.Key, N = g.Count(h => h.Zip == "1") }),
        ["optional object, grouped"] = (q, s) => s.Distinct(q.Select(o => o.Address), Text).Where(a => a != null).GroupBy(a => a!.City).Select(g => new { g.Key, N = g.Sum(a => a!.Geo!.Lat) }),
        ["lists, grouped"] = (q, s) => q.Where(o => o.Id < 7).Select(o => o.Lines).Concat(q.Where(o => o.Id < 7).Select(o => o.Lines)).GroupBy(l => l.Count).Select(g => new { g.Key, N = g.Count() }),
        ["swapped names, grouped"] = (q, s) => q.Select(o => new { Title = o.Home.City, City = o.Title, o.Home }).Concat(q.Select(o => new { Title = o.Home.City, City = o.Title, o.Home })).GroupBy(r => r.City).Select(g => new { g.Key, M = g.Max(r => r.Title), C = g.Count(r => r.City == "a") }),
        ["nested construction, grouped"] = (q, s) => q.Select(o => new { T = new { X = o.Home.City }, o.Home }).Concat(q.Select(o => new { T = new { X = o.Home.City }, o.Home })).GroupBy(r => r.T.X).Select(g => new { g.Key, N = g.Count(r => r.T.X == "h") }),
        ["selected again, grouped"] = (q, s) => q.Select(o => new { o.Title, o.Home }).Concat(q.Select(o => new { o.Title, o.Home })).Select(r => new { Title = r.Home.City, r.Home.Zip }).GroupBy(r => r.Title).Select(g => new { g.Key, N = g.Count(r => r.Title == "h"), M = g.Max(r => r.Zip) }),
        ["grouped, then concat"] = (q, s) => q.Select(o => o.Home).Concat(q.Select(o => o.Home)).GroupBy(h => h.City).Select(g => new { g.Key, N = g.Count() }).Concat(q.GroupBy(o => o.Title).Select(g => new { g.Key, N = g.Count() })),
        ["entity beside, grouped"] = (q, s) => q.Select(o => new { o, o.Home }).Concat(q.Select(o => new { o, o.Home })).GroupBy(r => r.o.Title).Select(g => new { g.Key, N = g.Sum(r => r.o.Id) }),
        ["elements, contains whole"] = (q, s) => q.SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines)).Any(l => l.Note == null && l.Geo == null)
    };

    public static TheoryData<string, MongoQueryProvider> CombinationCases
    {
        get
        {
            var cases = new TheoryData<string, MongoQueryProvider>();
            foreach (var name in Combinations.Keys)
            {
                cases.Add(name, MongoQueryProvider.Native);
                cases.Add(name, MongoQueryProvider.NativeOnly);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(CombinationCases))]
    public void Set_operations_combine_with_other_operators(string name, MongoQueryProvider provider)
    {
        using var db = Create(provider);
        var query = Combinations[name];

        Assert.Equal(
            Show(query(db.Orders.AsNoTracking().ToList().AsQueryable(), new Sets(inMemory: true))),
            Show(query(db.Orders.AsNoTracking(), new Sets(inMemory: false))));
    }

    private static string Show(object result)
        => result is System.Collections.IEnumerable rows and not string
            ? string.Join(" ", rows.Cast<object>().Select(r => r.ToString()).Order())
            : result.ToString()!;

    private static string Text(Row row) => $"{row.Title}/{Text(row.Home)}/{(row.Lines is null ? "-" : Text(row.Lines))}";

    // Rows whose Title is a member of the owned object, and not the order's own Title: a read by name of the document below would give another value.
    private static readonly Dictionary<string, Func<IQueryable<Order>, Sets, IQueryable<Row>>> GroupedRows = new()
    {
        ["concat"] = (q, s) => q.Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines }).Concat(q.Where(o => o.Id > 3).Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines })),
        ["union"] = (q, s) => s.Union(q.Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines }), q.Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines }), Text),
        ["distinct"] = (q, s) => s.Distinct(q.Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines }), Text),
        ["concat, filtered"] = (q, s) => q.Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines }).Concat(q.Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines })).Where(r => r.Title == "h"),
        ["distinct, paged"] = (q, s) => s.Distinct(q.Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines }), Text).OrderBy(r => r.Title).ThenBy(r => r.Home!.Zip).Take(2),
        ["filter on a reference, distinct"] = (q, s) => s.Distinct(q.Where(o => o.Customer.Name == "n").Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines }), Text),
        // No set operation: the rewriter isn't involved.
        ["select"] = (q, s) => q.Select(o => new Row { Title = o.Home.City, Home = o.Home, Lines = o.Lines })
    };

    private static readonly Dictionary<string, Func<IQueryable<Row>, object>> Groupings = new()
    {
        ["count"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, N = g.Count() }),
        ["key"] = q => q.GroupBy(r => r.Title).Select(g => g.Key),
        ["member of the object"] = q => q.GroupBy(r => r.Home!.Zip).Select(g => new { g.Key, N = g.Count() }),
        ["composite key"] = q => q.GroupBy(r => new { r.Title, r.Home!.Zip }).Select(g => new { g.Key.Title, g.Key.Zip, N = g.Count() }),
        ["computed key"] = q => q.GroupBy(r => r.Title.Length + r.Lines!.Count).Select(g => new { g.Key, N = g.Count() }),
        ["constant key"] = q => q.GroupBy(r => 1).Select(g => new { g.Key, N = g.Count() }),
        ["aggregates"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, M = g.Max(r => r.Home!.Zip), L = g.Sum(r => r.Lines!.Count), C = g.Count(r => r.Home!.Zip == "1") }),
        ["distinct count"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, N = g.Select(r => r.Home!.Zip).Distinct().Count() }),
        ["condition"] = q => q.GroupBy(r => r.Title).Where(g => g.Count() > 1).Select(g => new { g.Key, N = g.Count() }),
        ["sort and page"] = q => string.Join(";", q.GroupBy(r => r.Title).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(1).Select(g => g.Key).AsEnumerable()),
        ["element"] = q => q.GroupBy(r => r.Title, r => r.Home!.Zip).Select(g => new { g.Key, M = g.Max() }),
        ["object as element"] = q => q.GroupBy(r => r.Title, r => r.Home).Select(g => new { g.Key, M = g.Max(h => h!.Zip) }),
        ["result selector"] = q => q.GroupBy(r => r.Title, (k, g) => new { k, N = g.Count() }),
        ["two groupings"] = q => q.GroupBy(r => new { r.Title, r.Home!.Zip }).Select(g => new { g.Key.Title, N = g.Count() }).GroupBy(r => r.Title).Select(g => new { g.Key, N = g.Sum(r => r.N) }),
        ["number of groups"] = q => q.GroupBy(r => r.Title).Count(),
        ["all"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, E = g.All(r => r.Title == "h") }),
        ["any by the name of another member"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, E = g.Any(r => r.Title == "h") }),
        ["count by the name of another member"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, E = g.Count(r => r.Title == "h") }),
        ["all, member of the object"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, E = g.All(r => r.Home!.Zip != "7") }),
        ["condition over all"] = q => q.GroupBy(r => r.Title).Where(g => g.All(r => r.Title == "h")).Select(g => g.Key),
        ["element, all"] = q => q.GroupBy(r => r.Title, r => new { Title = r.Home!.City }).Select(g => new { g.Key, E = g.All(r => r.Title == "h") }),
        ["list of a member"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, L = g.OrderBy(r => r.Home!.Zip).Select(r => r.Home!.Zip).ToList() }).AsEnumerable().Select(r => r.Key + string.Join(",", r.L)),
        ["list by the name of another member"] = q => q.GroupBy(r => r.Home!.Zip).Select(g => new { g.Key, L = g.OrderBy(r => r.Title).Select(r => r.Title).ToList() }).AsEnumerable().Select(r => r.Key + string.Join(",", r.L)),
        ["first of a member"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, F = g.OrderBy(r => r.Home!.Zip).Select(r => r.Home!.Zip).FirstOrDefault() }),
        ["member of the first row"] = q => q.GroupBy(r => r.Home!.Zip).Select(g => new { g.Key, F = g.OrderBy(r => r.Title).First().Title }),
        ["filtered elements"] = q => q.GroupBy(r => r.Home!.Zip).Select(g => new { g.Key, N = g.Where(r => r.Title == "h").Count(), M = g.Where(r => r.Title == "h").Max(r => r.Title) }),
        ["sort by an aggregate"] = q => string.Join(";", q.GroupBy(r => r.Title).OrderByDescending(g => g.Max(r => r.Home!.Zip)).Select(g => g.Key).AsEnumerable()),
        ["null check"] = q => q.GroupBy(r => r.Home!.Geo == null).Select(g => new { g.Key, N = g.Count(r => r.Home != null) }),
        ["key beside an element"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, N = g.Count(r => r.Title == g.Key) }),
        ["captured value"] = q => q.GroupBy(r => r.Title + Suffix).Select(g => new { g.Key, N = g.Count(r => r.Title != Suffix) }),
        ["projected elements"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, M = g.Select(r => new { T = r.Home!.Zip, r.Title }).Where(x => x.Title == "h").Max(x => x.T) }),
        ["all groups"] = q => q.GroupBy(r => r.Title).All(g => g.Count() > 1),
        ["any group"] = q => q.GroupBy(r => r.Title).Any(g => g.All(r => r.Title == "h")),
        ["any"] = q => q.GroupBy(r => r.Title).Select(g => new { g.Key, A = g.Any(r => r.Home!.Zip == "2"), E = g.All(r => r.Title == "h") })
    };

    public static TheoryData<string, string, MongoQueryProvider> GroupingCases
    {
        get
        {
            var cases = new TheoryData<string, string, MongoQueryProvider>();
            foreach (var rows in GroupedRows.Keys)
            {
                foreach (var grouping in Groupings.Keys)
                {
                    cases.Add(rows, grouping, MongoQueryProvider.NativeOnly);
                    // Without a Distinct, the driver could answer what isn't translated.
                    if (rows is "union" or "concat")
                    {
                        cases.Add(rows, grouping, MongoQueryProvider.Native);
                    }
                }
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(GroupingCases))]
    public void Rows_with_owned_objects_are_grouped(string rows, string grouping, MongoQueryProvider provider)
    {
        using var db = Create(provider);

        Assert.Equal(
            Show(Groupings[grouping](GroupedRows[rows](db.Orders.Include(o => o.Customer).AsNoTracking().ToList().AsQueryable(), new Sets(inMemory: true)))),
            Show(Groupings[grouping](GroupedRows[rows](db.Orders.AsNoTracking(), new Sets(inMemory: false)))));
    }

    // The driver would give rows whose objects are null, so these are refused, not left to it.
    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void An_object_of_the_owner_beside_the_elements_of_its_list_is_refused_in_a_set_operation(MongoQueryProvider provider)
    {
        using var db = Create(provider);
        var orders = db.Orders.AsNoTracking();

        Refused(orders.SelectMany(o => o.Lines, (o, l) => new { o.Address, l.Sku }).Concat(orders.SelectMany(o => o.Lines, (o, l) => new { o.Address, l.Sku })));
        Refused(orders.SelectMany(o => o.Lines, (o, l) => o.Address).Concat(orders.SelectMany(o => o.Lines, (o, l) => o.Address)));
        Refused(orders.Where(o => o.Id < 3).SelectMany(o => o.Lines, (o, l) => new { o.Home, l.Sku }).Concat(orders.SelectMany(o => o.Lines, (o, l) => new { o.Home, l.Sku })));

        // An operand's own Distinct has no fallback either.
        var elements = orders.SelectMany(o => o.Lines);
        Refused(elements.Concat(elements.Distinct()).Where(l => l.Sku.IsNormalized()));

        static void Refused<T>(IQueryable<T> query)
            => Assert.Throws<NativeTranslationNotSupportedException>(() => query.ToList());
    }

    [Theory, MemberData(nameof(Cases))]
    public void Objects_with_equal_contents_are_one_row(string shape)
    {
        using var db = Create();

        var all = Shapes[shape](db.Orders.AsNoTracking(), Operator.None).ToList();
        Assert.Equal(all.Distinct().Order(), Shapes[shape](db.Orders.AsNoTracking(), Operator.Distinct).Order());
        Assert.NotEmpty(all);
    }

    [Fact]
    public void Operators_after_the_Distinct_see_the_distinct_rows()
    {
        using var db = Create();
        var orders = db.Orders.AsNoTracking();

        Assert.Equal(3, orders.Select(o => o.Address).Distinct().Count());
        Assert.Equal(3L, orders.Select(o => o.Address!.Geo).Distinct().LongCount());
        Assert.True(orders.Select(o => o.Address).Distinct().Any());
        Assert.Equal(2, orders.Select(o => o.Address).Distinct().Take(2).ToList().Count);
        Assert.Single(orders.Select(o => o.Address).Distinct().Skip(2).ToList());
        Assert.Equal(1, orders.Select(o => o.Address).Distinct().Take(5).Skip(2).Count());
        Assert.Equal("x/-/1", Text(orders.Where(o => o.Id < 5).Select(o => o.Address).Distinct().Single()));
        Assert.Equal("x/-/1", Text(orders.Where(o => o.Id < 5).Select(o => o.Address).Distinct().First()));
        Assert.Equal(5, orders.Select(o => new { N = o.Id % 2, o.Address }).Distinct().Count());

        // Filters, sorts and selectors read the values of the row.
        var beside = orders.Select(o => new { o.Title, o.Home }).Distinct();
        Assert.Equal(["ah/1/-"], beside.Where(r => r.Title == "a").AsEnumerable().Select(r => r.Title + Text(r.Home)));
        Assert.Equal(3, beside.Count(r => r.Title == "b"));
        Assert.Equal(["bx", "bh", "bh", "ah"], beside.OrderByDescending(r => r.Title).ThenByDescending(r => r.Home.City).AsEnumerable().Select(r => r.Title + r.Home.City));
        Assert.Equal(["a", "b", "b", "b"], beside.Select(r => r.Title).AsEnumerable().Order());
        Assert.Equal(["h/1/-", "h/2/-"], orders.Select(o => o.Home).Distinct().Where(h => h.City == "h").AsEnumerable().Select(Text).Order());
        Assert.Equal(["h", "h", "x"], orders.Select(o => o.Home).Distinct().Select(h => h.City).AsEnumerable().Order());
        Assert.Equal(["h", "x"], orders.Select(o => o.Home).Distinct().Select(h => h.City).Distinct().AsEnumerable().Order());
        Assert.Equal(["h1", "h2", "x"], orders.Select(o => new { X = o.Home }).Distinct().Select(r => new { r.X.City, Z = r.X.Zip }).AsEnumerable().Select(r => r.City + r.Z).Order());
        Assert.Equal(1, orders.Select(o => o.Address).Distinct().Count(a => a == null));

        Assert.Equal(3, orders.SelectMany(o => o.Lines).Distinct().Count());
        Assert.Single(orders.SelectMany(o => o.Lines).Distinct().Skip(2).ToList());
        Assert.Equal(1, orders.SelectMany(o => o.Lines).Distinct().Count(l => l.Sku == "s"));
        Assert.Equal(["t", "t", "s"], orders.SelectMany(o => o.Lines).Distinct().OrderByDescending(l => l.Sku).AsEnumerable().Select(l => l.Sku));
        Assert.Equal(["s", "t", "t"], orders.SelectMany(o => o.Lines).Distinct().Select(l => l.Sku).AsEnumerable().Order());
    }

    [Fact]
    public void Operators_follow_a_Distinct_after_a_filter_on_a_reference()
    {
        using var db = Create();
        var orders = db.Orders.AsNoTracking().Where(o => o.Customer.Name == "n");

        // 1 to 4 and 6
        Assert.Equal(2, orders.Select(o => o.Address).Distinct().Count());
        Assert.Equal(1, orders.Select(o => o.Address).Distinct().Count(a => a == null));
        Assert.Single(orders.Select(o => o.Address).Distinct().Take(1).ToList());

        var beside = orders.Select(o => new { o.Title, o.Home }).Distinct();
        Assert.Equal(["ah/1/-", "bh/1/-", "bh/2/-"], beside.AsEnumerable().Select(r => r.Title + Text(r.Home)).Order());
        Assert.Equal(["h/1/-", "h/2/-"], beside.Where(r => r.Title == "b").AsEnumerable().Select(r => Text(r.Home)).Order());
        Assert.Equal(["2", "1", "1"], beside.OrderByDescending(r => r.Home.Zip).Select(r => r.Home.Zip).ToList());
        Assert.Equal("b", beside.Max(r => r.Title));

        // From the customers' side a join repeats the customer.
        var customers = db.Customers.AsNoTracking().Join(db.Orders, c => c.Id, o => o.CustomerId, (c, o) => c.Place);
        Assert.Equal(7, customers.Count());
        Assert.Equal(["p/-/-"], customers.Distinct().AsEnumerable().Select(Text));
    }

    [Fact]
    public void Lambdas_after_the_Distinct_are_about_its_rows()
    {
        using var db = Create();
        // The order has a Title of its own, and no T.
        var rows = db.Orders.AsNoTracking().Select(o => new { Title = o.Home.City, T = o.Id % 2, o.Home }).Distinct();

        Assert.Equal(["h", "h", "h", "h", "x"], rows.Select(r => r.Title).AsEnumerable().Order());
        Assert.True(rows.All(r => r.Title != "b"));
        Assert.False(rows.All(r => r.Title != "x"));
        Assert.Equal("x", rows.Max(r => r.Title));
        Assert.Equal("h", rows.Min(r => r.Title));
        Assert.Equal(3, rows.Sum(r => r.T));
        Assert.Equal(0.6, rows.Average(r => (double)r.T), 5);
        Assert.Equal("x", rows.Select(r => r.Title).Max());
        Assert.True(rows.Select(r => r.Title).Contains("x"));
        Assert.False(rows.Select(r => r.Title).Contains("b"));
        Assert.Equal("x", rows.OrderBy(r => r.Title).Last().Title);
        Assert.Equal("x", rows.OrderByDescending(r => r.Title).First().Title);
        Assert.Equal("h", db.Orders.SelectMany(o => o.Lines).Distinct().Select(l => l.Sku == "s" ? "h" : "a").Max());
        Assert.False(db.Orders.SelectMany(o => o.Lines).Distinct().All(l => l.Sku == "s"));
    }

    [Fact]
    public void An_owned_object_is_whole_wherever_it_is_in_the_result()
    {
        using var db = Create();
        var orders = db.Orders.AsNoTracking();
        var rows = orders.Select(o => new Row { Title = o.Title, Home = o.Home, Lines = o.Lines }).Distinct();

        Assert.Contains("x/-/1", rows.Select(r => r.Title == "b" ? r.Home : null).AsEnumerable().Select(Text));
        Assert.Contains("x/-/1", rows.Select(r => Same(r.Home)).AsEnumerable().Select(Text));
        Assert.Contains("[t:-3,s:-]", rows.Select(r => r.Lines!.ToList()).AsEnumerable().Select(Text));
        Assert.Contains("x/-/1", rows.Select(r => r.Home == null ? null : r.Home).AsEnumerable().Select(Text));
        Assert.Contains("x/-/1", rows.Select(r => new { X = r.Home ?? null }).AsEnumerable().Select(r => Text(r.X)));

        // The entity's own owned types too.
        var entities = orders.Select(o => new EntityRow { Order = o, Home = o.Home }).Distinct().ToList();
        Assert.Equal(7, entities.Count);
        Assert.All(entities, r => Assert.Equal(Text(r.Order!.Home), Text(r.Home)));
        Assert.Contains("x/-/2", entities.Select(r => Text(r.Order!.Address)));
        Assert.Contains("[t:-3,s:-]", entities.Select(r => Text(r.Order!.Lines)));
    }

    private static Address? Same(Address? address) => address;

    [Fact]
    public void Single_sees_every_distinct_row_after_a_left_join()
    {
        using var db = Create();
        var joined =
            from o in db.Orders.AsNoTracking().OrderBy(o => o.Id)
            join c in db.Customers on o.OtherId equals c.Id into g
            from c in g.DefaultIfEmpty()
            select new { o, c };

        // The first two rows are equal.
        Assert.Throws<InvalidOperationException>(() => joined.Select(x => x.o.Home).Distinct().Single());
        Assert.Equal(3, joined.Select(x => x.o.Home).Distinct().ToList().Count);
        Assert.Throws<InvalidOperationException>(() => joined.Select(x => x.c).Distinct().Single());
        Assert.Equal(2, joined.Select(x => x.c).Distinct().ToList().Count);
    }

    [Fact]
    public void A_Distinct_can_follow_another()
    {
        using var db = Create();
        var orders = db.Orders.AsNoTracking();
        var rows = orders.Select(o => new { o.Title, o.Home }).Distinct();
        var filtered = orders.Where(o => o.Customer.Name == "n").Select(o => new { o.Title, o.Home }).Distinct();

        Assert.Equal(["h/1/-", "h/2/-", "x/-/1"], rows.Select(r => r.Home).Distinct().AsEnumerable().Select(Text).Order());
        Assert.Equal(["h/1/-", "h/2/-", "x/-/1"], rows.Select(r => new { r.Home }).Distinct().AsEnumerable().Select(r => Text(r.Home)).Order());
        Assert.Equal(["h/1/-", "h/2/-"], filtered.Select(r => r.Home).Distinct().AsEnumerable().Select(Text).Order());
        Assert.Equal(3, rows.Select(r => new Row { Home = r.Home }).Distinct().AsEnumerable().Select(r => Text(r.Home)).Distinct().Count());
        Assert.Equal(1, rows.OrderBy(r => r.Title).ThenBy(r => r.Home.Zip == "2").ThenBy(r => r.Home.City).Take(2).Select(r => r.Home).Distinct().Count());
    }

    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void What_cannot_be_translated_is_refused(MongoQueryProvider provider)
    {
        using var db = Create(provider);
        var orders = db.Orders.AsNoTracking();

        Refuses(orders.Select(o => new { o.Home, Skus = o.Lines.Select(l => l.Sku).ToList() }).Distinct());

        // Values that are made in another way on each side. The driver returns nulls for the first.
        Refuses(orders.Select(o => new { K = "a", o.Home }).Union(orders.Select(o => new { K = "b", o.Home })));
        if (provider == MongoQueryProvider.NativeOnly)
        {
            Refuses(orders.Select(o => o.Address!.Geo).Union(orders.Select(o => o.Home.Geo)));
        }

        // The translator would look up the members of the rows in the order.
        var rows = orders.Select(o => new { Title = o.Home.City, CustomerId = o.OtherId, o.Home, o.Lines }).Distinct();
        Refuses(rows.Join(db.Customers, r => r.CustomerId, c => c.Id, (r, c) => c));

        // Groups that return whole rows, or that are read as a whole.
        Refuses(rows.GroupBy(r => r.Title).Select(g => g.OrderBy(r => r.Home.Zip).First()));
        Refuses(rows.GroupBy(r => r.Title).Select(g => new { g.Key, Rows = g.ToList() }));
        Refuses(rows.GroupBy(r => r.Title).Where(g => g.Count() > 1));
        Refuses(rows.GroupBy(r => r.Title));
        Refuses(rows.GroupBy(r => r.Home).Select(g => g.Count()));

        // An element is compared with the others of its group, or a list is a result of its own.
        var concat = orders.Select(o => new { Title = o.Home.City, o.Home, o.Lines }).Concat(orders.Select(o => new { Title = o.Home.City, o.Home, o.Lines }));
        Refuses(rows.GroupBy(r => r.Title).Select(g => new { g.Key, N = g.Count(r => r.Home.Zip == g.Max(x => x.Home.Zip)) }));
        Refuses(rows.GroupBy(r => r.Title).Select(g => g.Select(r => r.Lines.Select(l => l.Sku))));
        Refuses(concat.GroupBy(r => r.Title).Select(g => new { g.Key, N = g.Count(r => r.Home.Zip == g.Max(x => x.Home.Zip)) }));
        Refuses(concat.GroupBy(r => r.Title).Select(g => new { g.Key, N = g.Select(r => g.Count(x => x.Home.Zip == r.Home.Zip)).Max() }));
        Refuses(concat.GroupBy(r => r.Title).Select(g => new { g.Key, Zips = g.Where(r => g.Count(x => x.Home.Zip == r.Home.Zip) > 2).Select(r => r.Home.Zip).ToList() }));
        Refuses(concat.GroupBy(r => r.Title).Select(g => g.Select(r => r.Lines.Select(l => l.Sku))));

        Refuses(db.Customers.Join(rows, c => c.Id, r => r.CustomerId, (c, r) => c));
        Refuses(rows.Select(r => new { r.Title }).Union(orders.Select(o => new { o.Title })));
        Refuses(orders.Select(o => new { o.Title }).Concat(rows.Select(r => new { r.Title })));

        // Values of a joined entity, or a join of the distinct rows.
        Refuses(orders.Select(o => new { o.Customer.Name, o.Home }).Distinct());
        Refuses(orders.Select(o => o.Customer.Place).Distinct());
        Refuses(orders.SelectMany(o => o.Lines, (o, l) => o.Home).Distinct());
        Refuses(orders.Select(o => new { o.CustomerId, o.Home }).Distinct().Join(db.Customers, r => r.CustomerId, c => c.Id, (r, c) => new { r.Home.City, c.Name }));

        static void Refuses<T>(IQueryable<T> query)
            => Assert.Contains("could not be translated", Assert.ThrowsAny<InvalidOperationException>(() => query.ToList()).Message);
    }

    [Fact]
    public void A_tracking_query_returns_the_tracked_objects()
    {
        using var db = Create();

        var rows = db.Orders.Select(o => new { o, o.Home }).Distinct().ToList();

        Assert.Equal(7, rows.Count);
        Assert.All(rows, r => Assert.Same(r.o.Home, r.Home));
        Assert.Equal(2, rows.Count(r => r.o.Address?.Geo?.Lat == 2 || r.Home.Geo?.Lat == 1) + 1);

        rows.Single(r => r.o.Id == 5).Home.City = "changed";
        db.SaveChanges();
        db.ChangeTracker.Clear();
        Assert.Equal("changed/-/1", Text(db.Orders.Single(o => o.Id == 5).Home));

        // An owned object can't be tracked without its owner.
        Assert.Throws<InvalidOperationException>(() => db.Orders.Select(o => o.Home).Distinct().ToList());
    }

    private Db Create(MongoQueryProvider provider = MongoQueryProvider.NativeOnly, [CallerMemberName] string name = "")
    {
        name += Guid.NewGuid().ToString("N");
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
            Documents.Select(BsonDocument.Parse).Select(
                d => d["_id"] == 5 || d["_id"] == 7
                    ? d.Add("CustomerId", 2)
                    : d.Add("CustomerId", 1).Add("OtherId", d["_id"] == 3 ? BsonNull.Value : 2)));
        database.MongoDatabase.GetCollection<BsonDocument>(name + "c").InsertMany(
        [
            BsonDocument.Parse("{ _id: 1, Name: 'n', RegionId: 1, Place: { City: 'p' } }"),
            BsonDocument.Parse("{ _id: 2, Name: 'm', RegionId: 2, Place: { City: 'p', Zip: null } }")
        ]);
        database.MongoDatabase.GetCollection<BsonDocument>(name + "r").InsertMany(
            [BsonDocument.Parse("{ _id: 1, Name: 'r' }"), BsonDocument.Parse("{ _id: 2, Name: 'q' }")]);
        return new Db(database, name, provider);
    }

    public class Order
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public Address? Address { get; set; }
        public Address Home { get; set; } = null!;
        public List<Line> Lines { get; set; } = [];
        public int CustomerId { get; set; }
        public Customer Customer { get; set; } = null!;
        public int? OtherId { get; set; }
        public Customer? Other { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Address Place { get; set; } = null!;
        public int RegionId { get; set; }
        public Region Region { get; set; } = null!;
    }

    public class Region
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Address
    {
        public string City { get; set; } = "";
        public string? Zip { get; set; }
        public Geo? Geo { get; set; }
    }

    public class Geo
    {
        public int Lat { get; set; }
    }

    public class Line
    {
        public string Sku { get; set; } = "";
        public string? Note { get; set; }
        public Geo? Geo { get; set; }
    }

    public class Row
    {
        public string Title { get; set; } = "";
        public Address? Home { get; set; }
        public List<Line>? Lines { get; set; }
    }

    public record Pair(Address? Address, List<Line> Lines);

    public record Holder(Address Address);

    public class EntityRow
    {
        public Order? Order { get; set; }
        public Address? Home { get; set; }
    }

    private sealed class Db(TemporaryDatabaseFixture fixture, string collection, MongoQueryProvider provider) : DbContext
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;
        public DbSet<Region> Regions { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(provider))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection(collection);
                b.OwnsOne(o => o.Address, a => a.OwnsOne(x => x.Geo));
                b.OwnsOne(o => o.Home, a => a.OwnsOne(x => x.Geo));
                b.OwnsMany(o => o.Lines, l => l.OwnsOne(x => x.Geo));
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
                b.HasOne(o => o.Other).WithMany().HasForeignKey(o => o.OtherId);
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection(collection + "c");
                b.OwnsOne(o => o.Place, a => a.OwnsOne(x => x.Geo));
            });
            modelBuilder.Entity<Region>().ToCollection(collection + "r");
        }
    }
}
