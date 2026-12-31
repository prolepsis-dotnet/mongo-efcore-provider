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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Operators that read rows which a constructor makes, such as records. A member that matches a constructor parameter by name is taken to hold the argument.
/// </summary>
public class ConstructedRowTests(ConstructedRowTests.Fixture fixture) : IClassFixture<ConstructedRowTests.Fixture>
{
    public class Order
    {
        public int Id { get; set; }
        public string Country { get; set; } = "";
        public string City { get; set; } = "";
        public int Year { get; set; }
        public int? Rank { get; set; }
        public Owner? Owner { get; set; }
        public int? OwnerId { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Owner
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Line
    {
        public string Sku { get; set; } = "";
        public int Count { get; set; }
    }

    public sealed record NameRow(string Name);

    public sealed record PlaceRow(string Country, int Year);

    public readonly record struct PlaceStruct(string Country, int Year);

    public sealed record CountRow(string Key, int N);

    public sealed record RankRow(int Id, int? Rank);

    public sealed record EntityRow(int Id, Owner Owner);

    // The rule is a convention, and this type doesn't keep to it.
    public sealed class Backwards(string name)
    {
        public string Name { get; } = new(name.Reverse().ToArray());
    }

    public sealed class PlaceClass(string country, int year) : IEquatable<PlaceClass>
    {
        public string Country { get; } = country;
        public readonly int Year = year;
        public int Age => 2030 - Year;

        public bool Equals(PlaceClass? other) => other is not null && (Country, Year) == (other.Country, other.Year);
        public override bool Equals(object? other) => Equals(other as PlaceClass);
        public override int GetHashCode() => (Country, Year).GetHashCode();
        public override string ToString() => Country + Year;
    }

    // No member has the name of the parameter.
    public sealed class Renamed(string text) : IEquatable<Renamed>
    {
        public string Name { get; } = text;

        public bool Equals(Renamed? other) => other is not null && Name == other.Name;
        public override bool Equals(object? other) => Equals(other as Renamed);
        public override int GetHashCode() => Name.GetHashCode();
        public override string ToString() => Name;
    }

    // Sorted by its length, which the server doesn't know.
    public sealed record Sortable(string Name) : IComparable<Sortable>
    {
        public int CompareTo(Sortable? other) => Name.Length.CompareTo(other?.Name.Length);
    }

    public sealed record OuterSortable(Sortable Inner) : IComparable<OuterSortable>
    {
        public int CompareTo(OuterSortable? other) => Inner.CompareTo(other?.Inner);
    }

    public sealed record SortablePlace(string Country, string City) : IComparable<SortablePlace>
    {
        public int CompareTo(SortablePlace? other) => City.Length.CompareTo(other?.City.Length);
    }

    // The member has the name of a stored one, and another value.
    public sealed record AgeRow(int Born)
    {
        public int Year => 2 * Born;
    }

    public sealed record SwappedRow(int Year, int Id);

    public interface IAged
    {
        int Year { get; }
    }

    public sealed record AgedRow(int Born) : IAged
    {
        public int Year => 2 * Born;
        public AgedRow Next() => new(Born + 1);
        public static AgedRow Make(int born) => new(born);
    }

    // The member has the name of the parameter, and another type.
    public sealed class Len(string name)
    {
        public int Name => name.Length;
        public override string ToString() => Name.ToString();
    }

    public sealed class Optional
    {
        public Optional() { }
        public Optional(string name) => Name = name;
        public string? Name { get; }
    }

    public sealed record OuterRow(PlaceRow Place, int Id);

    public sealed record OuterBox
    {
        public PlaceRow Place { get; set; } = null!;
    }

    // Two of them are never equal.
    public sealed class ByReference(string name)
    {
        public string Name { get; } = name;
        public override string ToString() => Name;
    }

    public readonly record struct Rated(int? Rank)
    {
        public static explicit operator int?(Rated rated) => rated.Rank;
    }

    public interface ICounted
    {
        int Count { get; }
    }

    // The member of the interface has the name of the record's own, and another value.
    public sealed record Doubled(string Name, int Count) : ICounted
    {
        int ICounted.Count => 2 * Count;
    }

    // The member has the name of a tuple's, and another value.
    public sealed record Labeled(string Name, int Year)
    {
        public string Item1 => "x" + Name;
    }

    public interface IHasName
    {
        string Name { get; }
    }

    public sealed record Masked(string Name) : IHasName, IComparable<Masked>
    {
        string IHasName.Name => "x";
        public int CompareTo(Masked? other) => string.CompareOrdinal(Name, other?.Name);
    }

    // The compiler reads the member of the interface without a cast.
    private static IQueryable<string> InterfaceNames<T>(IQueryable<T> rows)
        where T : class, IHasName
        => rows.OrderBy(r => r).Select(r => r.Name);

    public class Named(string name)
    {
        public string Name { get; } = name;
        public override string ToString() => Name;
    }

    public sealed class InheritsName(string name) : Named(name);

    private static IQueryable<PlaceRow> Places(IQueryable<Order> q)
        => q.Select(o => new PlaceRow(o.Country, o.Year)).Concat(q.Select(o => new PlaceRow(o.City, o.Id)));

    private static readonly Dictionary<string, Func<IQueryable<Order>, object?>> Translated = new()
    {
        // A `Select` after a set operation, and an operator before or after it that reads the rows.
        ["Concat, Where, member"] = q => Places(q).Where(r => r.Year > 3).Select(r => r.Country).ToList(),
        ["Concat, OrderBy, Take, member"] = q => Places(q).OrderBy(r => r.Year).ThenBy(r => r.Country).Take(3).Select(r => r.Year * 2).ToList(),
        ["Concat, member, Where"] = q => Places(q).Select(r => r.Country).Where(c => c != "US").ToList(),
        ["Concat, member, OrderBy, First"] = q => Places(q).Select(r => r.Country).OrderBy(c => c).First(),
        ["Concat, member, GroupBy"] = q => Places(q).Select(r => r.Country).GroupBy(c => c).Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["Concat, member, Any"] = q => Places(q).Select(r => r.Country).Any(c => c == "London"),
        ["Concat, member, Max of a computed value"] = q => Places(q).Select(r => r.Year).Max(y => y + 1),
        ["Concat, members, Where"] = q => Places(q).Select(r => new { r.Country, Y = r.Year }).Where(r => r.Y > 3).ToList(),
        ["Concat, another row, Where"] = q => Places(q).Select(r => new CountRow(r.Country, r.Year)).Where(r => r.N > 3).ToList(),
        ["Union, member, Where"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Union(q.Select(o => new PlaceRow(o.City, o.Year))).Select(r => r.Year).Where(y => y > 2020).ToList(),
        ["Except, member, Where"] = q => q.Select(o => new PlaceRow(o.City, o.Year)).Except(q.Select(o => new PlaceRow(o.Country, o.Year))).Select(r => r.Country).Where(c => c != "x").ToList(),
        ["Concat of tuples, member, Where"] = q => q.Select(o => Tuple.Create(o.Country, o.Year)).Concat(q.Select(o => Tuple.Create(o.City, o.Id))).Select(t => t.Item2).Where(y => y > 3).ToList(),
        ["Concat of ValueTuples, Where, member"] = q => q.Select(o => new ValueTuple<string, int>(o.Country, o.Year)).Concat(q.Select(o => new ValueTuple<string, int>(o.City, o.Id))).Where(t => t.Item2 > 3).Select(t => t.Item1).ToList(),
        ["row in another, Concat, member"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Concat(q.Select(o => new { R = new PlaceRow(o.City, o.Id) })).Select(x => x.R.Country).ToList(),
        ["row in another, Union, computed"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Union(q.Select(o => new { R = new PlaceRow(o.City, o.Id) })).Select(x => x.R.Year + 1).ToList(),

        // The other way to write what only the driver translates, below.
        ["Concat, Max of a member"] = q => Places(q).Max(r => r.Year),
        ["Concat, Sum of a member"] = q => Places(q).Sum(r => r.Year),
        ["Concat, Any with a member"] = q => Places(q).Any(r => r.Country == "UK"),
        ["Concat of members, Distinct"] = q => q.Select(o => o.Country).Concat(q.Select(o => o.City)).Distinct().ToList(),

        ["Concat, member"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Concat(q.Select(o => new PlaceRow(o.City, o.Year))).Select(r => r.Country).ToList(),
        ["member after a tag"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Concat(q.Select(o => new PlaceRow(o.City, o.Year))).TagWith("x").Select(r => r.Country).ToList(),
        ["Concat"] = q => q.Select(o => new NameRow(o.Country)).Concat(q.Select(o => new NameRow(o.City))).ToList(),
        ["Union"] = q => q.Select(o => new NameRow(o.Country)).Union(q.Select(o => new NameRow(o.City))).ToList(),
        ["Intersect"] = q => q.Select(o => new NameRow(o.Country)).Intersect(q.Select(o => new NameRow(o.City))).ToList(),
        ["Except"] = q => q.Select(o => new NameRow(o.Country)).Except(q.Select(o => new NameRow(o.City))).ToList(),
        ["Union, two arguments"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Union(q.Select(o => new PlaceRow(o.City, o.Year))).ToList(),
        ["Union of structs"] = q => q.Select(o => new PlaceStruct(o.Country, o.Year)).Union(q.Select(o => new PlaceStruct(o.City, o.Year))).ToList(),
        ["Union of a class"] = q => q.Select(o => new PlaceClass(o.Country, o.Year)).Union(q.Select(o => new PlaceClass(o.City, o.Year))).ToList(),
        ["Union, constant"] = q => q.Select(o => new PlaceRow(o.Country, 1)).Union(q.Select(o => new PlaceRow(o.City, 2))).ToList(),
        ["Union, null"] = q => q.Select(o => new RankRow(o.Id, o.Rank)).Union(q.Select(o => new RankRow(o.Id, null))).ToList(),
        ["Union, Count"] = q => q.Select(o => new NameRow(o.Country)).Union(q.Select(o => new NameRow(o.City))).Count(),
        ["Union, Where"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Union(q.Select(o => new PlaceRow(o.City, o.Year))).Where(r => r.Year > 2020).ToList(),
        ["Union, OrderBy, Take"] = q => q.Select(o => new NameRow(o.Country)).Union(q.Select(o => new NameRow(o.City))).OrderBy(r => r.Name).Take(2).ToList(),
        ["Concat of members"] = q => q.Select(o => o.Country).Concat(q.Select(o => o.City)).ToList(),
        ["Union of Distincts"] = q => q.Select(o => new NameRow(o.Country)).Distinct().Union(q.Select(o => new NameRow(o.City)).Distinct()).ToList(),
        ["Concat of groups"] = q => q.GroupBy(o => o.Country).Select(g => new CountRow(g.Key, g.Count())).Concat(q.GroupBy(o => o.City).Select(g => new CountRow(g.Key, g.Count()))).ToList(),

        ["Distinct, Where"] = q => q.Select(o => new NameRow(o.Country)).Distinct().Where(r => r.Name != "US").ToList(),
        ["Distinct, Where, two arguments"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().Where(r => r.Country != "US" && r.Year > 2020).ToList(),
        ["Distinct, Where, struct"] = q => q.Select(o => new PlaceStruct(o.Country, o.Year)).Distinct().Where(r => r.Year > 2020).ToList(),
        ["Distinct, Where, class"] = q => q.Select(o => new PlaceClass(o.Country, o.Year)).Distinct().Where(r => r.Year > 2020 && r.Country != "UK").ToList(),
        ["Distinct, Where, computed argument"] = q => q.Select(o => new NameRow(o.Country + "!")).Distinct().Where(r => r.Name == "US!").ToList(),
        ["Distinct, Where, null"] = q => q.Select(o => new RankRow(o.Id, o.Rank)).Distinct().Where(r => r.Rank == null).ToList(),
        ["Distinct, OrderBy"] = q => q.Select(o => new NameRow(o.Country)).Distinct().OrderBy(r => r.Name).Take(2).ToList(),
        ["Distinct, OrderBy, member"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().OrderBy(r => r.Year).ThenBy(r => r.Country).Select(r => r.Country).First(),
        ["Distinct, Max"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().Max(r => r.Year),
        ["Distinct, Any"] = q => q.Select(o => new NameRow(o.Country)).Distinct().Any(r => r.Name == "US"),
        ["Distinct, All"] = q => q.Select(o => new NameRow(o.Country)).Distinct().All(r => r.Name != "US"),
        ["Distinct, Count of some"] = q => q.Select(o => new NameRow(o.Country)).Distinct().Count(r => r.Name != "US"),
        ["Distinct, First of some"] = q => q.Select(o => new NameRow(o.Country)).Distinct().First(r => r.Name == "UK"),
        ["Distinct, GroupBy"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().GroupBy(r => r.Country).Select(g => new { g.Key, N = g.Count() }).ToList(),

        ["Where"] = q => q.Select(o => new NameRow(o.Country)).Where(r => r.Name != "US").ToList(),
        ["Where, two arguments"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Where(r => r.Year > 2020).ToList(),
        ["OrderBy, Take, Where"] = q => q.OrderBy(o => o.Id).Select(o => new PlaceRow(o.Country, o.Year)).Take(3).Where(r => r.Year > 2020).ToList(),
        ["OrderBy"] = q => q.Select(o => new NameRow(o.City)).OrderBy(r => r.Name).Take(2).ToList(),
        ["Max"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Max(r => r.Year),
        ["Sum"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Sum(r => r.Year),
        ["groups, Where"] = q => q.GroupBy(o => o.Country).Select(g => new CountRow(g.Key, g.Count())).Where(r => r.N > 1).ToList(),
        ["groups, OrderBy"] = q => q.GroupBy(o => o.Country).Select(g => new CountRow(g.Key, g.Count())).OrderByDescending(r => r.N).ThenBy(r => r.Key).Take(2).ToList(),
        ["reference, Where"] = q => q.Select(o => new NameRow(o.Owner!.Name)).Distinct().Where(r => r.Name != "Ann").ToList(),
        ["reference, Union"] = q => q.Select(o => new NameRow(o.Owner!.Name)).Union(q.Select(o => new NameRow(o.City))).ToList(),
        ["elements, Where"] = q => q.SelectMany(o => o.Lines, (o, l) => new CountRow(l.Sku, l.Count)).Where(r => r.N > 1).ToList(),

        // The other way to write what is refused below.
        ["compared by members"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().Where(r => r.Country == "UK" && r.Year == 2021).ToList(),
        ["row in another, filtered before"] = q => q.Where(o => o.Country == "UK").Select(o => new { R = new NameRow(o.Country), o.Id }).ToList(),
        ["one argument or another"] = q => q.Select(o => new NameRow(o.Year > 2020 ? o.Country : o.City)).Distinct().Where(r => r.Name == "UK").ToList(),

        // Three operands, a computed value, and an entity in the row.
        ["three Unions"] = q => q.Select(o => new NameRow(o.Country)).Union(q.Select(o => new NameRow(o.City))).Union(q.Select(o => new NameRow("x"))).ToList(),
        ["length"] = q => q.Select(o => new NameRow(o.Country)).Distinct().Where(r => r.Name.Length > 2).ToList(),
        ["entity, Where"] = q => q.Select(o => new EntityRow(o.Id, o.Owner!)).Where(r => r.Id > 3).ToList().Select(r => r.Id + r.Owner.Name),
        ["Where, whole row"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Where(r => r.Year > 2020).Select(r => r.ToString()).ToList(),

        ["a member of a row in another"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Where(r => r.Year > 2020).Select(r => new { R = r }).Where(x => x.R.Country == "UK").ToList(),
        ["row in another at the end"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().Where(r => r.Year > 2020).Select(r => new { r, r.Country }).ToList(),
        ["Distinct twice, Where"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().Distinct().Where(r => r.Year > 2020).ToList(),
        ["Distinct, Where, member, Distinct"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().Where(r => r.Year > 2020).Select(r => r.Country.Length).Distinct().ToList(),
        ["Distinct, Where, member, Max"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().Where(r => r.Year > 2020).Select(r => r.Country.Length).Max(),
        ["filtered groups"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).GroupBy(r => r.Country).Where(g => g.Count() > 1).Select(g => new { g.Key, Y = g.Max(r => r.Year) }).ToList(),
        ["distinct rows of a group"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).GroupBy(r => r.Country).Select(g => new { g.Key, C = g.Distinct().Count() }).ToList(),
        ["greatest member of a group"] = q => q.Select(o => new SortablePlace(o.Country, o.City)).GroupBy(r => r.Country).Select(g => new { g.Key, M = g.Max(r => r.City) }).ToList(),

        ["Select of a member"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Select(r => r.Country).ToList(),
        ["Select of a number"] = q => q.Select(o => new RankRow(o.Id, o.Rank)).Select(r => r.Rank).ToList(),
        ["Select of members"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Select(r => new { r.Year, r.Country }).ToList(),
        ["Select, computed"] = q => q.Select(o => new RankRow(o.Id, o.Rank)).Select(r => r.Rank + 1).ToList(),
        ["Select, computed, other name"] = q => q.Select(o => new SwappedRow(o.Id, o.Year)).Select(r => new { A = r.Year + 100, B = r.Id }).ToList(),
        ["Select, computed text"] = q => q.Select(o => new CountRow(o.City, o.Year)).Select(r => r.Key + "z").ToList(),
        ["Select, ??"] = q => q.Select(o => new RankRow(o.Id, o.Rank)).Select(r => r.Rank ?? 5).ToList(),
        ["Select, null check"] = q => q.Select(o => new RankRow(o.Id, o.Rank)).Select(r => r.Rank == null).ToList(),
        ["Select of a member, Where"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Select(r => r.Country).Where(c => c != "US").ToList(),
        ["Select of a member, Distinct, Count"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Select(r => r.Country).Distinct().Count(),
        ["Select of another row"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Select(r => new CountRow(r.Country, r.Year + 1)).Select(r => new { r.Key, N = r.N + 1 }).ToList(),
        ["Select of a member of a reference"] = q => q.Select(o => new CountRow(o.Owner!.Name, o.Owner!.Id)).Select(r => r.N + 1).ToList(),
        ["Select of a member of an element"] = q => q.SelectMany(o => o.Lines).Select(l => new CountRow(l.Sku, l.Count)).Select(r => r.N + 1).ToList(),
        ["Join on a member"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Join(q, r => r.Country, o => o.City, (r, o) => new { r.Year, o.Id }).ToList(),

        ["tuple, member"] = q => q.Select(o => new Tuple<string, int?>(o.Country, o.Rank)).Select(t => t.Item2).ToList(),
        ["tuple, computed"] = q => q.Select(o => new Tuple<string, int?>(o.Country, o.Rank)).Select(t => t.Item2 + 1).ToList(),
        ["tuple, Where"] = q => q.Select(o => new Tuple<string, int?>(o.Country, o.Rank)).Where(t => t.Item2 == null).Select(t => t.Item1).ToList(),
        ["Tuple.Create"] = q => q.Select(o => Tuple.Create(o.Country, o.Year)).Where(t => t.Item2 > 2020).Select(t => t.Item2 + 1).ToList(),
        ["ValueTuple, member"] = q => q.Select(o => new ValueTuple<string, int>(o.Country, o.Year)).Select(t => t.Item2).ToList(),
        ["ValueTuple, computed"] = q => q.Select(o => new ValueTuple<string, int>(o.Country, o.Year)).Select(t => t.Item2 + 1).ToList(),
        ["ValueTuple.Create"] = q => q.Select(o => ValueTuple.Create(o.Country, o.Year)).Where(t => t.Item2 > 2020).Select(t => t.Item2 + 1).ToList(),
        ["tuple in another"] = q => q.Select(o => new { T = new Tuple<string, int?>(o.Country, o.Rank) }).Distinct().Where(r => r.T.Item2 == null).ToList(),

        // The constructor doesn't tell what the member is, so it runs before the member is read.
        ["computed by the row, interface"] = q => q.Select(o => new AgedRow(o.Id)).Select(r => ((IAged)r).Year + 1).ToList(),
        ["constructed without arguments too"] = q => q.Select(o => new { A = new Optional(o.Country), B = new Optional() }).ToList().Select(x => x.A.Name + x.B.Name),
        ["constructed without arguments too, Select"] = q => q.Select(o => new { A = new Optional(o.Country), B = new Optional() }).Select(x => new { A = x.A.Name, B = x.B.Name }).ToList(),
        ["Distinct, Select, First of some"] = q => q.Select(o => new PlaceRow(o.City, o.Year)).Distinct().Select(r => r.Country).First(c => c == "London"),
        ["member of a row as an interface"] = q => q.Select(o => new AgedRow(o.Id)).Select(r => new { A = (r as IAged).Year + 1 }).ToList(),
        ["rows compared in a Select"] = q => q.Select(o => new { A = new ByReference(o.City), B = new ByReference(o.Country) }).Select(x => new { x.A.Name, Same = x.A == x.B }).ToList(),
        ["rows compared with Equals in a Select"] = q => q.Select(o => new { A = new ByReference(o.City), B = new ByReference(o.Country) }).Select(x => new { x.A.Name, Same = x.A.Equals(x.B) }).ToList(),
        ["no such parameter, member"] = q => q.Select(o => new Renamed(o.Country)).Select(r => r.Name).ToList(),
        ["no such parameter, computed"] = q => q.Select(o => new Renamed(o.City)).Select(r => new { A = r.Name + "z", B = r.Name.Length }).ToList(),
        ["computed by the row"] = q => q.Select(o => new AgeRow(o.Id)).Select(r => r.Year).ToList(),
        ["computed by the row, computed"] = q => q.Select(o => new AgeRow(o.Id)).Select(r => new { A = r.Year + 1, B = r.Born + 1 }).ToList(),

        ["row in another"] = q => q.Select(o => new { R = new NameRow(o.Country), o.Id }).ToList(),
        ["row in another, Where"] = q => q.Select(o => new { R = new NameRow(o.Country), o.Id }).Where(x => x.R.Name == "UK").ToList(),
        ["row in another, null"] = q => q.Select(o => new { R = new RankRow(o.Id, o.Rank) }).Where(x => x.R.Rank == null).ToList(),
        ["row in another, computed"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year + 1) }).Where(x => x.R.Year > 2021).ToList(),
        ["row in another, GroupBy"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).GroupBy(x => x.R.Country).Select(g => new { g.Key, N = g.Count() }).ToList(),
        ["row in another, Select"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Select(x => new { x.R.Country }).ToList(),
        ["row in another, Max"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Max(x => x.R.Year),
        ["row in another, Count"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Count(x => x.R.Year > 2020),
        ["row in another, OrderBy, Take"] = q => q.Select(o => new { R = new PlaceRow(o.City, o.Id) }).OrderBy(x => x.R.Year).Take(2).ToList(),
        ["row in another, Distinct"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Distinct().ToList(),
        ["row in another, Distinct, Where"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year + 1) }).Distinct().Where(x => x.R.Country == "US").ToList(),
        ["row in another, Distinct, Max"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Distinct().Max(x => x.R.Year),
        ["row in another, Concat, Where"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Concat(q.Select(o => new { R = new PlaceRow(o.City, o.Id) })).Where(x => x.R.Year > 3).ToList(),
        ["row in another, Union"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Union(q.Select(o => new { R = new PlaceRow(o.City, o.Year) })).ToList(),
        ["row in a named class"] = q => q.Select(o => new OuterBox { Place = new PlaceRow(o.Country, o.Year) }).Distinct().Where(x => x.Place.Year > 2020).ToList(),
        ["row in a row"] = q => q.Select(o => new OuterRow(new PlaceRow(o.Country, o.Year), 1)).Distinct().ToList(),
        ["row in a row, alone"] = q => q.Select(o => new OuterSortable(new Sortable(o.City))).Distinct().ToList(),
        ["row in a row, alone, Select"] = q => q.Select(o => new OuterSortable(new Sortable(o.City))).Distinct().Select(x => new { x.Inner.Name }).ToList(),
        ["row in a row in another"] = q => q.Select(o => new { R = new OuterRow(new PlaceRow(o.City, o.Id), o.Year) }).Distinct().Where(x => x.R.Place.Year > 2).ToList(),
        ["row in a row, Where"] = q => q.Select(o => new OuterRow(new PlaceRow(o.City, o.Id), o.Year)).Where(x => x.Place.Year > 2 && x.Id > 2020).ToList(),
        ["row in a row, Select"] = q => q.Select(o => new OuterRow(new PlaceRow(o.City, o.Id), o.Year)).Select(x => new { N = x.Place.Year + 1, x.Place.Country }).ToList(),
        ["groups, row in another"] = q => q.GroupBy(o => o.Country).Select(g => new { R = new CountRow(g.Key, g.Count()) }).ToList(),
        ["groups, row in another, Where"] = q => q.GroupBy(o => new { o.Country, o.Year }).Select(g => new { R = new CountRow(g.Key.Country, g.Count()) }).Where(x => x.R.N > 1).ToList(),
        ["groups, row in another, OrderBy"] = q => q.GroupBy(o => o.Country).Select(g => new { R = new CountRow(g.Key, g.Count()) }).OrderBy(x => x.R.Key).Take(2).ToList(),
        ["groups, row in another, Distinct, Max"] = q => q.GroupBy(o => o.Country).Select(g => new { R = new CountRow(g.Key, g.Count()) }).Distinct().Max(x => x.R.N),

        ["rows compared as objects in a Select"] = q => q.Select(o => new { A = new ByReference(o.City), B = new ByReference(o.Country) }).Select(x => new { x.A.Name, Same = (object)x.A == (object)x.B }).ToList(),
        ["records compared as objects in a Select"] = q => q.Select(o => new { A = new NameRow(o.City), B = new NameRow(o.Country) }).Select(x => new { x.A.Name, Same = (object)x.A == (object)x.B }).ToList(),
        ["Distinct, member, Contains"] = q => q.Select(o => new NameRow(o.Country)).Distinct().Select(r => r.Name).Contains("UK"),
        ["Distinct, member of a tuple, Contains"] = q => q.Select(o => new Tuple<string, int>(o.Country, o.Year)).Distinct().Select(r => r.Item2).Contains(2021),
        ["Distinct, member beside a count, Contains"] = q => q.Select(o => new PlaceRow(o.Country, o.Lines.Count)).Distinct().Select(r => r.Country).Contains("UK"),
        ["sorted by an inherited member"] = q => q.Select(o => new InheritsName(o.City)).OrderBy(r => r.Name).Take(2).ToList(),

        // An object that the query constructs is never null.
        ["row compared with null, after a Distinct"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().Where(r => r.Year > 2020).Select(r => new { r.Country, Ok = r != null }).ToList(),
        ["row compared with null"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Select(r => new { r.Country, Ok = r != null && r.Year > 2020, Y = r == null ? 0 : r.Year }).ToList(),
        ["row without such a parameter compared with null"] = q => q.Select(o => new Renamed(o.Country)).Select(r => new { r.Name, Ok = r != null }).ToList(),
        ["row in another compared with null"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Select(x => new { x.R.Country, Ok = null == x.R }).ToList(),
        ["anonymous object compared with null"] = q => q.Select(o => new { o.Country, o.Year }).Select(r => new { r.Country, Ok = r != null }).ToList(),
        ["anonymous object compared with null, Union"] = q => q.Select(o => new { o.Country }).Select(r => new { r.Country, Ok = r != null }).Union(q.Select(o => new { Country = o.City, Ok = o.Year > 2021 })).ToList(),
        ["row compared with null, Distinct"] = q => q.Select(o => new { o.Country }).Select(r => new { r.Country, Ok = r != null }).Distinct().ToList(),
        ["converted row compared with null"] = q => q.Select(o => new Rated(o.Rank)).Select(r => new { None = (int?)r == null }).ToList(),
        ["member of a row with a count, after a Where"] = q => q.Select(o => new PlaceRow(o.Country, o.Lines.Count + 1)).Where(r => r.Country != "UK").Select(r => r.Year).Contains(3),
        ["member of a cast object, Contains"] = q => q.Select(o => new Line { Sku = o.Country, Count = o.Lines.Count + 1 }).Select(r => ((Line)(object)r).Count).Contains(3),
        ["row of a join compared with null"] = q => q.Join(q, o => o.Id, p => p.Id, (o, p) => new { o.Country, p.Year }).Select(r => new { r.Country, Ok = r != null }).ToList(),
        ["row of a left join, made after it, compared with null"] = q => (from o in q join p in q.Where(x => x.Year == 2021) on o.Id equals p.Id into ps from p in ps.DefaultIfEmpty() select new { o.Id, City = p == null ? null : p.City }).Select(r => new { r.City, None = r == null }).ToList(),
        ["row of a join, Distinct, member, Contains"] = q => q.Join(q, o => o.Id, p => p.Id, (o, p) => new NameRow(p.City)).Distinct().Select(r => r.Name).Contains("NYC"),
        ["initialized object compared with null"] = q => q.Select(o => new OuterBox { Place = new PlaceRow(o.Country, o.Year) }).Select(r => new { r.Place.Country, Ok = r != null }).ToList(),

        // These worked without the rule.
        ["rows"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).ToList(),
        ["Distinct"] = q => q.Select(o => new Renamed(o.Country)).Distinct().ToList(),
        ["Distinct, Count"] = q => q.Select(o => new Renamed(o.Country)).Distinct().Count(),
        ["Distinct, member"] = q => q.Select(o => new Renamed(o.Country)).Distinct().Select(r => r.Name).ToList()
    };

    private static readonly Dictionary<string, Func<IQueryable<Order>, object?>> Refused = new()
    {
        ["no such parameter, Where"] = q => q.Select(o => new Renamed(o.Country)).Distinct().Where(r => r.Name == "US").ToList(),
        ["no such parameter, Union"] = q => q.Select(o => new Renamed(o.Country)).Union(q.Select(o => new Renamed(o.City))).ToList(),
        ["computed member"] = q => q.Select(o => new PlaceClass(o.Country, o.Year)).Distinct().Where(r => r.Age > 9).ToList(),
        ["sorted by the row"] = q => q.Select(o => new Sortable(o.City)).Distinct().OrderBy(r => r).ToList(),
        ["sorted by the row and a member"] = q => q.Select(o => new Sortable(o.City)).Distinct().Where(r => r.Name != "NYC").OrderBy(r => r).ToList(),
        ["greatest row"] = q => q.Select(o => new Sortable(o.City)).Distinct().Where(r => r.Name != "NYC").Max(),
        ["greatest row after a Union"] = q => q.Select(o => new Sortable(o.City)).Union(q.Select(o => new Sortable(o.Country))).Max(),
        ["compared by reference"] = q => q.Select(o => new ByReference(o.City)).Distinct().Where(r => r.Name != "" && r == new ByReference("NYC")).ToList(),
        ["compared with a row"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).Distinct().Where(r => r == new PlaceRow("UK", 2021)).ToList(),
        ["grouped by a row in another"] = q => q.Select(o => new ByReference(o.City)).Where(r => r.Name != "").Select(r => new { R = r }).GroupBy(x => x.R).Select(g => g.Count()).ToList(),
        ["grouped by another with a row"] = q => q.Select(o => new ByReference(o.City)).Where(r => r.Name != "").Select(r => new { R = r }).GroupBy(x => x).Select(g => g.Count()).ToList(),
        ["sorted by a row in another"] = q => q.Select(o => new Sortable(o.City)).Where(r => r.Name != "").Select(r => new { R = r }).OrderBy(x => x.R).ToList(),
        ["greatest row in another"] = q => q.Select(o => new Sortable(o.City)).Where(r => r.Name != "").Select(r => new { R = r }).Max(x => x.R),
        ["greatest row of a group"] = q => q.Select(o => new SortablePlace(o.Country, o.City)).GroupBy(r => r.Country).Select(g => new { g.Key, M = g.Max() }).ToList(),
        ["row in a group"] = q => q.Select(o => new PlaceRow(o.Country, o.Year)).GroupBy(r => r.Country).Select(g => new { g.Key, C = g.Contains(new PlaceRow("UK", 2021)) }).ToList(),
        ["sorted rows of a group"] = q => q.Select(o => new SortablePlace(o.Country, o.City)).GroupBy(r => r.Country).Select(g => g.OrderBy(r => r).First()).ToList(),
        ["sorted by a row in a row"] = q => q.Select(o => new { R = new OuterSortable(new Sortable(o.City)) }).Where(x => x.R.Inner.Name != "").OrderBy(x => x.R).ToList(),
        // A stored element has the name of the member, and is another value.
        ["member of one row or another"] = q => q.Select(o => o.Year > 2020 ? new AgeRow(o.Id) : new AgeRow(0)).Select(r => new { A = r.Year + 1 }).ToList(),
        ["member of the result of a method"] = q => q.Select(o => new { A = AgedRow.Make(o.Id).Year + 1 }).ToList(),
        ["member of the result of its method"] = q => q.Select(o => new AgedRow(o.Id)).Select(r => new { A = r.Next().Year + 1 }).ToList(),
        ["member of a row in an array"] = q => q.Select(o => new { A = new[] { new AgeRow(o.Id) }[0].Year + 1 }).ToList(),
        ["sorted by a member of another type"] = q => q.Select(o => new Len(o.City)).OrderBy(r => r.Name).Take(2).ToList(),
        ["joined by a row"] = q => q.Select(o => new ByReference(o.City)).Join(q.Select(o => new ByReference(o.City)), r => r, s => s, (r, s) => new { r.Name, B = s.Name }).ToList(),
        ["row in another, compared"] = q => q.Select(o => new { R = new PlaceRow(o.Country, o.Year) }).Where(x => x.R == new PlaceRow("UK", 2021)).ToList(),
        ["row in another, no such parameter"] = q => q.Select(o => new { R = new Renamed(o.Country) }).Where(x => x.R.Name == "UK").ToList(),
        ["member of an interface, Contains"] = q => q.Select(o => new Doubled(o.Country, o.Lines.Count)).Select(r => r.Name + ((ICounted)r).Count).Contains("US4"),
        ["member of an interface through a type parameter, Contains"] = q => InterfaceNames(q.Select(o => new Masked(o.Country))).Contains("US"),
        ["member called as one of a tuple, Contains"] = q => q.Select(o => new Labeled(o.Country, o.Year)).Select(r => r.Item1).Contains("US"),
        // The row is missing where the join matched nothing.
        ["row of a left join compared with null"] = q => (from o in q join p in q.Where(x => x.Year == 2021).Select(x => new PlaceRow(x.City, x.Id)) on o.Id equals p.Year into ps from p in ps.DefaultIfEmpty() select new { o.Id, None = p == null }).ToList(),
        ["one row or another"] = q => q.Select(o => o.Year > 2020 ? new NameRow(o.Country) : new NameRow(o.City)).Distinct().Where(r => r.Name == "UK").ToList()
    };

    // The driver can translate these only if the rows have no members, so they are compiled again as they were written.
    private static readonly Dictionary<string, Func<IQueryable<Order>, object?>> TranslatedByDriver = new()
    {
        ["Max"] = q => Places(q).Select(r => r.Year).Max(),
        ["Min"] = q => Places(q).Select(r => r.Year).Min(),
        ["Sum"] = q => Places(q).Select(r => r.Year).Sum(),
        ["Average"] = q => Places(q).Select(r => r.Year).Average(),
        ["Contains"] = q => Places(q).Select(r => r.Country).Contains("UK"),
        ["Distinct"] = q => Places(q).Select(r => r.Country).Distinct().ToList(),
        ["Concat"] = q => Places(q).Select(r => r.Country).Concat(q.Select(o => o.City)).ToList(),
        ["second operand"] = q => q.Select(o => o.City).Concat(Places(q).Select(r => r.Country)).ToList(),
        ["Where, Distinct"] = q => Places(q).Select(r => r.Country).Where(c => c != "US").Distinct().ToList(),
        ["OrderBy, Take, Sum"] = q => Places(q).Select(r => r.Year).OrderBy(y => y).Take(2).Sum(),
        ["Select, Max"] = q => Places(q).Select(r => r.Year).Select(y => y * 2).Max(),
        ["refused filter"] = q => q.Select(o => new PlaceRow(o.Country.ToUpper(), o.Year)).Concat(q.Select(o => new PlaceRow(o.City, o.Id))).Where(r => r.Year > 3).Select(r => r.Country).ToList(),
        ["refused operand"] = q => q.Select(o => new PlaceRow(o.City.ToUpper(), o.Year)).Concat(q.Select(o => new PlaceRow(o.Country, o.Id))).Select(r => r.Year).ToList(),
        ["reference, member"] = q => q.Select(o => new { R = new PlaceRow(o.Owner!.Name, o.Year) }).Union(q.Select(o => new { R = new PlaceRow(o.City, o.Id) })).Select(x => x.R.Year).ToList(),
        ["current time"] = q => Places(q).Select(r => new { r.Country, Past = r.Year < DateTime.UtcNow.Year + 1000 }).ToList(),
        ["Join"] = q => Places(q).Join(q, r => r.Year, o => o.Id, (r, o) => new { r.Country, o.Id }).ToList(),
        ["member, Join"] = q => Places(q).Select(r => r.Year).Join(q, y => y, o => o.Id, (y, o) => new { y, o.City }).ToList()
    };

    public static TheoryData<string> TranslatedByDriverNames => new(TranslatedByDriver.Keys);

    [Theory]
    [MemberData(nameof(TranslatedByDriverNames))]
    public void What_the_driver_translates_only_without_the_members_works_by_default(string name)
    {
        using (var native = fixture.CreateContext())
        {
            Assert.Throws<NativeTranslationNotSupportedException>(() => TranslatedByDriver[name](native.Orders.AsNoTracking()));
        }

        using var db = fixture.CreateContext(MongoQueryProvider.Native);
        Assert.Equal(Text(TranslatedByDriver[name](Fixture.Orders().AsQueryable())), Text(TranslatedByDriver[name](db.Orders.AsNoTracking())));
    }

    public static TheoryData<string> TranslatedNames => new(Translated.Keys);
    public static TheoryData<string> RefusedNames => new(Refused.Keys);

    private static string Text(object? result)
        => result is System.Collections.IEnumerable rows and not string
            ? string.Join("; ", rows.Cast<object?>().Select(r => r?.ToString() ?? "null").Order(StringComparer.Ordinal))
            : result?.ToString() ?? "null";

    [Theory]
    [MemberData(nameof(TranslatedNames))]
    public void Rows_of_a_constructor_are_read_by_the_names_of_its_parameters(string name)
    {
        var expected = Text(Translated[name](Fixture.Orders().AsQueryable()));
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = fixture.CreateContext(mode);
            Assert.Equal(expected, Text(Translated[name](db.Orders.AsNoTracking())));
        }
    }

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void What_the_constructor_does_not_tell_is_refused(string name)
    {
        using var db = fixture.CreateContext();
        var exception = Assert.ThrowsAny<Exception>(() => Refused[name](db.Orders.AsNoTracking()));
        Assert.True(exception is NativeTranslationNotSupportedException || exception.Message.Contains("could not be translated"), exception.ToString());
    }

    [Fact]
    public void A_member_with_the_name_of_a_parameter_is_the_argument_also_if_the_constructor_changes_it()
    {
        using var db = fixture.CreateContext();

        Assert.Equal("KU", Assert.Single(db.Orders.Select(o => new Backwards(o.Country)).Distinct().Where(b => b.Name == "UK").ToList()).Name);
        // Without an operator that reads the rows, the constructor decides.
        Assert.Equal(["KU", "SU", "ocanoM"], db.Orders.Select(o => new Backwards(o.Country)).Distinct().Select(b => b.Name).ToList().Order(StringComparer.Ordinal));
        Assert.Equal(
            ["KU", "SU", "ocanoM"],
            db.Orders.Where(o => o.Id < 5).Select(o => new Backwards(o.Country)).Union(db.Orders.Where(o => o.Id == 5).Select(o => new Backwards(o.Country)))
                .Select(b => b.Name).ToList().Distinct().Order(StringComparer.Ordinal));
    }

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>().ToCollection("orders");
            modelBuilder.Entity<Order>().Property(o => o.Id).ValueGeneratedNever();
            modelBuilder.Entity<Order>().OwnsMany(o => o.Lines);
            modelBuilder.Entity<Order>().HasOne(o => o.Owner).WithMany().HasForeignKey(o => o.OwnerId);
            modelBuilder.Entity<Owner>().ToCollection("owners");
            modelBuilder.Entity<Owner>().Property(o => o.Id).ValueGeneratedNever();
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Order> Orders()
        {
            Owner ann = new() { Id = 1, Name = "Ann" }, bo = new() { Id = 2, Name = "Bo" };
            return
            [
                new() { Id = 1, Country = "US", City = "NYC", Year = 2020, Rank = 7, Owner = ann, Lines = [new() { Sku = "a", Count = 1 }, new() { Sku = "b", Count = 3 }] },
                new() { Id = 2, Country = "US", City = "NYC", Year = 2020, Owner = bo, Lines = [new() { Sku = "a", Count = 2 }] },
                new() { Id = 3, Country = "US", City = "US", Year = 2021, Owner = bo },
                new() { Id = 4, Country = "UK", City = "London", Year = 2021, Rank = 2, Owner = ann, Lines = [new() { Sku = "c", Count = 1 }] },
                new() { Id = 5, Country = "Monaco", City = "Monaco", Year = 2022, Owner = bo }
            ];
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = CreateContext();
            db.AddRange(Orders());
            await db.SaveChangesAsync();
        }

        public Context CreateContext(MongoQueryProvider mode = MongoQueryProvider.NativeOnly)
            => new(
                new DbContextOptionsBuilder()
                    .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                    .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                    .Options);
    }
}
