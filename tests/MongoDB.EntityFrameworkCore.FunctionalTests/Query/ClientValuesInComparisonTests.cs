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
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Distinct</c> and the set operations over values that the client makes: a change of case (#668), a method of the application (#670) and a string that is
/// read as a list or an array of characters (#653). The server has something else, and would compare that.
/// </summary>
public class ClientValuesInComparisonTests(ClientValuesInComparisonTests.Fixture fixture)
    : IClassFixture<ClientValuesInComparisonTests.Fixture>
{
    private static readonly Row[] Rows =
    [
        new() { Id = 1, Name = "ann", City = "Oslo", Rank = 5 },
        new() { Id = 2, Name = "bob", City = "Rome", Rank = 1 },
        new() { Id = 3, Name = "ann", City = "Oslo", Rank = 7 }
    ];

    private static string CityOf(Row row) => row.City;

    private static readonly Dictionary<string, (string Operator, Func<IQueryable<Row>, object?> Query)> Refused = new()
    {
        // #668
        ["upper, Concat"] = ("Concat", q => q.Select(x => x.Name).Concat(q.Select(x => x.Name.ToUpper()).Distinct()).ToList()),
        ["upper, Union"] = ("Union", q => q.Select(x => x.Name).Union(q.Select(x => x.Name.ToUpper()).Distinct()).ToList()),
        ["upper, Intersect"] = ("Intersect", q => q.Select(x => x.Name).Intersect(q.Select(x => x.Name.ToUpper()).Distinct()).ToList()),
        ["upper, Except"] = ("Except", q => q.Select(x => x.Name).Except(q.Select(x => x.Name.ToUpper()).Distinct()).ToList()),
        ["lower, Union"] = ("Union", q => q.Select(x => x.City).Union(q.Select(x => x.City.ToLower()).Distinct()).ToList()),
        ["upper in an object, Concat"] = ("Concat",
            q => q.Select(x => new { V = x.Name }).Concat(q.Select(x => new { V = x.Name.ToUpper() }).Distinct()).ToList()),
        ["upper in an object, Except"] = ("Except",
            q => q.Select(x => new { V = x.Name }).Except(q.Select(x => new { V = x.Name.ToUpper() }).Distinct()).ToList()),
        ["upper in the first operand, Union"] = ("Union", q => q.Select(x => x.Name.ToUpper()).Distinct().Union(q.Select(x => x.Name)).ToList()),
        ["upper without Distinct, Intersect"] = ("Intersect", q => q.Select(x => x.Name).Intersect(q.Select(x => x.Name.ToUpper())).ToList()),

        // #670
        ["method"] = ("Distinct", q => q.Select(x => CityOf(x)).Distinct().ToList()),
        ["method, Count"] = ("Distinct", q => q.Select(x => CityOf(x)).Distinct().Count()),
        ["method, filtered and paged"] = ("Distinct", q => q.Where(x => x.Rank > 1).OrderBy(x => x.Id).Select(x => CityOf(x)).Take(2).Distinct().ToList()),
        ["method in a computation"] = ("Distinct", q => q.Select(x => "in " + CityOf(x)).Distinct().ToList()),
        ["method, then a member"] = ("Distinct", q => q.Select(x => CityOf(x)).Select(c => c.Length).Distinct().ToList()),
        ["method after Concat"] = ("Distinct", q => q.Concat(q).Select(x => CityOf(x)).Distinct().ToList()),
        ["object with Equals"] = ("Distinct", q => q.Select(x => new Place(x)).Distinct().ToList()),
        ["new objects"] = ("Distinct", q => q.Select(x => new Wrapper(x)).Distinct().ToList()),
        ["new objects, set member"] = ("Distinct", q => q.Select(x => new Wrapper(x) { Note = "n" }).Distinct().ToList()),
        ["new objects, Count"] = ("Distinct", q => q.Select(x => new Wrapper(x)).Distinct().Count()),
        ["new objects after Union"] = ("Distinct", q => q.Union(q).Select(x => new Wrapper(x)).Distinct().ToList()),
        ["new objects after Concat"] = ("Distinct", q => q.Concat(q).Select(x => new Wrapper(x)).Distinct().ToList()),
        ["new arrays"] = ("Distinct", q => q.Select(x => new object[] { x }).Distinct().ToList()),
        ["new lists"] = ("Distinct", q => q.Select(x => new List<Row> { x }).Distinct().ToList()),
        ["pairs with the entity, Count"] = ("Distinct", q => q.Select(x => new KeyValuePair<Row, string>(x, CityOf(x))).Distinct().Count()),
        ["tuples with the entity, Count"] = ("Distinct", q => q.Select(x => Tuple.Create(x, CityOf(x))).Distinct().Count()),
        ["converted to a type with Equals"] = ("Distinct", q => q.Select(x => (Place)new Wrapper(x)).Distinct().ToList()),
        // The members of the objects aren't those of the entity, which have the same names.
        ["new objects, then Select"] = ("Distinct", q => q.Select(x => new Swapped(x)).Distinct().Select(w => w.Name).ToList()),
        ["new objects, then Where"] = ("Distinct", q => q.Select(x => new Swapped(x)).Distinct().Where(w => w.City == "OSLO").ToList()),
        ["new objects, then Count"] = ("Distinct", q => q.Select(x => new Swapped(x)).Distinct().Count(w => w.City == "OSLO")),
        ["new objects, then Any"] = ("Distinct", q => q.Select(x => new Swapped(x)).Distinct().Any(w => w.City == "OSLO")),
        ["new objects, then Sum"] = ("Distinct", q => q.Select(x => new Swapped(x)).Distinct().Sum(w => w.Rank)),
        ["method, Union"] = ("Union", q => q.Select(x => x.City).Union(q.Select(x => CityOf(x))).ToList()),

        // #653
        ["list, Union"] = ("Union", q => q.Select(x => x.City.ToList()).Union(q.Select(x => x.City.ToList())).ToList()),
        ["array, Intersect"] = ("Intersect", q => q.Select(x => x.City.ToArray()).Intersect(q.Select(x => x.City.ToArray())).ToList()),
        ["list, Except"] = ("Except", q => q.Select(x => x.City.ToList()).Except(q.Select(x => x.City.ToList())).ToList()),
        ["array in an object, Union"] = ("Union",
            q => q.Select(x => new { V = x.City.ToArray() }).Union(q.Select(x => new { V = x.City.ToArray() })).ToList()),
        ["array in an object, Intersect"] = ("Intersect",
            q => q.Select(x => new { V = x.City.ToArray() }).Intersect(q.Select(x => new { V = x.City.ToArray() })).ToList()),
        ["array in an object, Except"] = ("Except",
            q => q.Select(x => new { V = x.City.ToArray() }).Except(q.Select(x => new { V = x.City.ToArray() })).ToList()),
        ["list in a nested object, Union"] = ("Union",
            q => q.Select(x => new { A = new { V = x.City.ToList() } }).Union(q.Select(x => new { A = new { V = x.City.ToList() } })).ToList()),
        ["list, Union after Concat"] = ("Union",
            q => q.Select(x => x.City.ToList()).Concat(q.Select(x => x.City.ToList())).Union(q.Select(x => x.City.ToList())).ToList()),
        ["list, Union with a Concat"] = ("Union",
            q => q.Select(x => x.City.ToList()).Union(q.Select(x => x.City.ToList()).Concat(q.Select(x => x.City.ToList()))).ToList()),
        ["list in the second operand of a Concat, Distinct"] = ("Distinct",
            q => q.Select(x => new Chars(x.City)).Concat(q.Select(x => new Chars(x.City.ToList()))).Distinct().ToList()),
        ["list in the second operand of a Concat, Union"] = ("Union",
            q => q.Select(x => new Chars(x.City)).Concat(q.Select(x => new Chars(x.City.ToList()))).Union(q.Select(x => new Chars(x.City))).ToList()),
        ["list, Distinct"] = ("Distinct", q => q.Select(x => x.City.ToList()).Distinct().ToList()),
        // The string itself, which the server could compare, but a GroupBy by it after the Distinct couldn't be read.
        ["characters, Distinct"] = ("Distinct", q => q.Select(x => x.City.AsEnumerable()).Distinct().ToList()),
        ["characters, Distinct, Count"] = ("Distinct", q => q.Select(x => x.City.AsEnumerable()).Distinct().Count()),
        ["characters in an object, Distinct"] = ("Distinct", q => q.Select(x => new { x.Name, V = x.City.AsEnumerable() }).Distinct().ToList()),
        ["characters in an object, Distinct, GroupBy"] = ("Distinct",
            q => q.Select(x => new { V = x.City.AsEnumerable() }).Distinct().GroupBy(v => v.V).Select(g => new { g.Key, N = g.Count() }).ToList()),
        ["characters, Distinct in an operand"] = ("Distinct",
            q => q.Select(x => x.City.AsEnumerable()).Concat(q.Select(x => x.City.AsEnumerable()).Distinct()).ToList()),
        ["characters, Distinct after Concat"] = ("Distinct",
            q => q.Select(x => x.City.AsEnumerable()).Concat(q.Select(x => x.City.AsEnumerable())).Distinct().ToList()),
        ["list, Distinct in an operand"] = ("Distinct",
            q => q.Select(x => x.City.ToList()).Concat(q.Select(x => x.City.ToList()).Distinct()).ToList()),
    };

    public static TheoryData<string> RefusedNames => [.. Refused.Keys];

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void Refused_with_the_reason(string name)
    {
        using var db = fixture.CreateContext();
        var (operatorName, query) = Refused[name];

        var message = Assert.Throws<NativeTranslationNotSupportedException>(() => query(db.Entities)).Message;

        Assert.Contains($"'{operatorName}' can't compare or combine values on the server that the client makes", message);
        Assert.Contains("after AsEnumerable()", message);
    }

    // Each row as a text, sorted.
    private static readonly Dictionary<string, (Func<IQueryable<Row>, IEnumerable<string>> Query, string[] Expected)> Answered = new()
    {
        ["stored text, Concat with a Distinct"] = (q => q.Select(x => x.Name).Concat(q.Select(x => x.Name).Distinct()), ["ann", "ann", "ann", "bob", "bob"]),
        ["stored text, Union with a Distinct"] = (q => q.Select(x => x.Name).Union(q.Select(x => x.City).Distinct()), ["Oslo", "Rome", "ann", "bob"]),
        ["stored text, Except a Distinct"] = (q => q.Select(x => x.Name).Except(q.Where(x => x.Id == 2).Select(x => x.Name).Distinct()), ["ann"]),
        ["upper, Distinct"] = (q => q.Select(x => x.Name.ToUpper()).Distinct(), ["ANN", "BOB"]),
        ["upper in an object, Distinct"] = (q => q.Select(x => new { V = x.Name.ToUpper() }).Distinct().AsEnumerable().Select(x => x.V), ["ANN", "BOB"]),
        ["upper, after AsEnumerable"] = (
            q => q.Select(x => x.Name).AsEnumerable().Concat(q.Select(x => x.Name.ToUpper()).Distinct()), ["ANN", "BOB", "ann", "ann", "bob"]),

        ["method"] = (q => q.Select(x => CityOf(x)), ["Oslo", "Oslo", "Rome"]),
        ["method, after AsEnumerable"] = (q => q.Select(x => CityOf(x)).AsEnumerable().Distinct(), ["Oslo", "Rome"]),
        ["method, Count"] = (q => [q.Select(x => CityOf(x)).Count().ToString()], ["3"]),
        ["method, Any"] = (q => [q.Select(x => CityOf(x)).Any().ToString()], ["True"]),
        ["method, paged"] = (q => q.OrderBy(x => x.Id).Select(x => CityOf(x)).Skip(1).Take(1), ["Rome"]),
        ["method after a Distinct of entities"] = (q => q.Distinct().Select(x => CityOf(x)), ["Oslo", "Oslo", "Rome"]),
        ["stored text, Distinct"] = (q => q.Select(x => x.City).Distinct(), ["Oslo", "Rome"]),

        ["list, Concat"] = (q => q.Select(x => x.City.ToList()).Concat(q.Select(x => x.City.ToList())).AsEnumerable().Select(Text),
            ["Oslo", "Oslo", "Oslo", "Oslo", "Rome", "Rome"]),
        ["array in an object, Concat"] = (
            q => q.Select(x => new { V = x.City.ToArray() }).Concat(q.Select(x => new { V = x.City.ToArray() })).AsEnumerable().Select(x => Text(x.V)),
            ["Oslo", "Oslo", "Oslo", "Oslo", "Rome", "Rome"]),
        ["list, Concat, Count"] = (q => [q.Select(x => x.City.ToList()).Concat(q.Select(x => x.City.ToList())).Count().ToString()], ["6"]),
        // AsEnumerable gives the string itself, and strings are equal by their text.
        ["characters, Union"] = (q => q.Select(x => x.City.AsEnumerable()).Union(q.Select(x => x.City.AsEnumerable())).AsEnumerable().Select(Text),
            ["Oslo", "Rome"]),
        ["characters, Intersect"] = (
            q => q.Select(x => x.City.AsEnumerable()).Intersect(q.Where(x => x.Id == 1).Select(x => x.City.AsEnumerable())).AsEnumerable().Select(Text),
            ["Oslo"]),
        ["characters, Except"] = (
            q => q.Select(x => x.City.AsEnumerable()).Except(q.Where(x => x.Id == 1).Select(x => x.City.AsEnumerable())).AsEnumerable().Select(Text),
            ["Rome"]),
        ["characters in an object, Union"] = (
            q => q.Select(x => new { V = x.City.AsEnumerable() }).Union(q.Select(x => new { V = x.City.AsEnumerable() })).AsEnumerable().Select(x => Text(x.V)),
            ["Oslo", "Rome"]),
    };

    public static TheoryData<string> AnsweredNames => [.. Answered.Keys];

    [Theory]
    [MemberData(nameof(AnsweredNames))]
    public void Answered_beside_it(string name)
    {
        using var db = fixture.CreateContext();
        var (query, expected) = Answered[name];

        Assert.Equal(expected, query(db.Entities).ToList().Order(StringComparer.Ordinal));
        Assert.Equal(expected, query(Rows.AsQueryable()).ToList().Order(StringComparer.Ordinal));
    }

    private static string Text(IEnumerable<char> characters) => new(characters.ToArray());

    public class Row
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string City { get; set; } = "";
        public int Rank { get; set; }
    }

    public class Wrapper(Row row)
    {
        public string City { get; } = row.City;
        public string? Note { get; set; }
    }

    // Each member has the name of another property of the entity, or another value.
    public class Swapped(Row row)
    {
        public string City { get; } = row.City.ToUpper();
        public string Name { get; } = row.City;
        public int Rank { get; } = -row.Rank;
    }

    public record Chars(IEnumerable<char> V);

    public class Place(string city)
    {
        private readonly string _city = city;

        public Place(Row row) : this(row.City)
        {
        }

        public static implicit operator Place(Wrapper wrapper) => new(wrapper.City);

        public override bool Equals(object? obj) => obj is Place place && place._city == _city;

        public override int GetHashCode() => _city.GetHashCode();
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        private TestCollection<Row>? _collection;

        internal SingleEntityDbContext<Row> CreateContext()
            => SingleEntityDbContext.Create(_collection!);

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            _collection = NewCollection<Row>();
            await using var db = CreateContext();
            db.AddRange(Rows);
            await db.SaveChangesAsync();
        }
    }
}
