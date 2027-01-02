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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// As <see cref="CharacterEqualsTests"/>, with the character of a string in an object or a tuple, or made by an earlier stage (#794).
/// Each query runs over the collection and over the same rows as objects.
/// </summary>
public class CharacterInObjectsAndDistinctTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public int Id { get; set; }
        public string S { get; set; } = "";
        public bool Flag { get; set; }
        public char Grade { get; set; }
    }

    private static List<Row> Rows()
        =>
        [
            new() { Id = 1, S = "abca", Flag = true, Grade = 'x' }, new() { Id = 2, S = "bab", Grade = 'a' }, new() { Id = 3, S = "axe", Grade = 'a' },
            new() { Id = 4, S = "a", Flag = true, Grade = 'a' }, new() { Id = 5, S = "9", Flag = true, Grade = '9' }, new() { Id = 6, S = "", Flag = true, Grade = 'c' }
        ];

    private static Dictionary<string, Expression<Func<Row, bool>>> Filters()
    {
        var c = 'a';
        char? optional = 'a';
        var wanted = new { A = 'a' };
        var pairs = new[] { new { A = 'a', F = true }, new { A = '9', F = false } }.ToList();
        var tuples = new List<Tuple<char, bool>> { new('a', true), new('9', false) };
        var values = new List<(char, bool)> { ('a', true), ('9', false) };
        var nested = new[] { new { I = new { A = 'a' }, F = true } }.ToList();
        var nestedTuples = new List<Tuple<int, Tuple<char>>> { new(1, new('a')) };
        var grades = new[] { new { A = 'a', F = true } }.ToList();
        return new()
        {
            ["object, captured"] = x => new { A = x.S.FirstOrDefault() }.Equals(new { A = c }),
            ["object, constant"] = x => new { A = x.S.FirstOrDefault() }.Equals(new { A = 'a' }),
            ["object, other order"] = x => new { A = c }.Equals(new { A = x.S.FirstOrDefault() }),
            ["object, whole captured"] = x => new { A = x.S.FirstOrDefault() }.Equals(wanted),
            ["object, captured char?"] = x => new { A = (char?)x.S.FirstOrDefault() }.Equals(new { A = optional }),
            ["object, two members"] = x => new { A = x.S.LastOrDefault(), x.Flag }.Equals(new { A = c, Flag = true }),
            ["object, two characters"] = x => new { A = x.S.FirstOrDefault() }.Equals(new { A = x.S.LastOrDefault() }),
            ["object, choice"] = x => new { A = x.Flag ? x.S.FirstOrDefault() : 'a' }.Equals(new { A = c }),
            ["object in an object"] = x => new { I = new { A = x.S.FirstOrDefault() } }.Equals(new { I = new { A = c } }),
            ["object, stored char"] = x => new { A = x.S.FirstOrDefault() }.Equals(new { A = x.Grade }),
            ["object, choice with a stored char"] = x => new { A = x.Flag ? x.S.FirstOrDefault() : x.Grade }.Equals(new { A = c }),
            ["object of stored chars"] = x => new { A = x.Grade }.Equals(new { A = c }),
            ["tuple"] = x => Tuple.Create(x.S.FirstOrDefault(), x.Flag).Equals(Tuple.Create(c, true)),
            ["new tuple"] = x => new Tuple<char>(x.S.FirstOrDefault()).Equals(new Tuple<char>('a')),
            ["value tuple"] = x => ValueTuple.Create(x.S.FirstOrDefault(), x.Flag).Equals(ValueTuple.Create(c, true)),
            ["list of objects"] = x => pairs.Contains(new { A = x.S.FirstOrDefault(), F = x.Flag }),
            ["list of tuples"] = x => tuples.Contains(new Tuple<char, bool>(x.S.FirstOrDefault(), x.Flag)),
            ["list of value tuples"] = x => values.Contains(new ValueTuple<char, bool>(x.S.FirstOrDefault(), x.Flag)),
            ["list of objects in objects"] = x => nested.Contains(new { I = new { A = x.S.FirstOrDefault() }, F = x.Flag }),
            ["list of tuples in tuples"] = x => nestedTuples.Contains(new Tuple<int, Tuple<char>>(x.Id, new Tuple<char>(x.S.FirstOrDefault()))),
            ["list of objects with stored chars"] = x => grades.Contains(new { A = x.Grade, F = x.Flag }),
            ["list of tuples with stored chars"] = x => tuples.Contains(new Tuple<char, bool>(x.Grade, x.Flag)),
            ["list, choice with a stored char"] = x => pairs.Contains(new { A = x.Flag ? x.S.FirstOrDefault() : x.Grade, F = x.Flag }),
        };
    }

    private static Dictionary<string, Func<IQueryable<Row>, object?>> Queries()
    {
        var (c, d) = ('a', '9');
        return new()
        {
            ["Equals"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => v.Equals(c)),
            ["not Equals"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => !v.Equals(c)),
            ["Equals, constant"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => v.Equals('a')),
            ["Equals, other order"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => c.Equals(v)),
            ["Equals, static"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => object.Equals(v, c)),
            ["=="] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => v == '9'),
            ["== captured"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => v == d),
            ["!="] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => v != '9'),
            [">"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => v > '0'),
            ["digits only, =="] = q => q.Where(x => x.Id == 5).Select(x => x.S.FirstOrDefault()).Distinct().Where(v => v == '9'),
            ["digits only, >"] = q => q.Where(x => x.Id == 5).Select(x => x.S.FirstOrDefault()).Distinct().Where(v => v > '0'),
            ["Count"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Count(v => v.Equals(c)),
            ["Any"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Any(v => v.Equals(c)),
            ["All"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().All(v => !v.Equals(c)),
            ["Contains"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Contains(c),
            ["Contains, constant"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Contains('9'),
            ["Contains without Distinct"] = q => q.Select(x => x.S.FirstOrDefault()).Contains(c),
            ["Select Equals"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Select(v => v.Equals(c)),
            ["char?"] = q => q.Select(x => (char?)x.S.FirstOrDefault()).Distinct().Where(v => v.Equals(c)),
            ["char? =="] = q => q.Select(x => (char?)x.S.FirstOrDefault()).Distinct().Where(v => v == '9'),
            ["member"] = q => q.Select(x => new { V = x.S.FirstOrDefault(), x.Flag }).Distinct().Where(v => v.V.Equals(c)),
            ["member, negated"] = q => q.Select(x => new { V = x.S.FirstOrDefault(), x.Flag }).Distinct().Where(v => !v.V.Equals(c)),
            ["member, =="] = q => q.Where(x => x.Id == 5).Select(x => new { V = x.S.FirstOrDefault(), x.Flag }).Distinct().Where(v => v.V == '9'),
            ["member, stored char"] = q => q.Select(x => new { V = x.S.FirstOrDefault(), x.Grade }).Distinct().Where(v => v.V.Equals(v.Grade)),
            ["stored char"] = q => q.Select(x => x.Grade).Distinct().Where(v => v.Equals(c)),
            ["stored char, =="] = q => q.Select(x => x.Grade).Distinct().Where(v => v == 'a'),
            ["whole row"] = q => q.Select(x => new { V = x.S.FirstOrDefault(), x.Flag }).Distinct().Where(v => v.Equals(new { V = c, Flag = true })),
            ["whole row, negated"] = q => q.Select(x => new { V = x.S.FirstOrDefault(), x.Flag }).Distinct().Where(v => !v.Equals(new { V = c, Flag = true })),
            ["group key"] = q => q.GroupBy(x => x.S.FirstOrDefault()).Where(g => g.Key.Equals(c)).Select(g => g.Count()),
            ["group key, then Distinct"] = q => q.GroupBy(x => new { A = x.S.FirstOrDefault() }).Select(g => g.Key.A).Distinct().Where(v => v.Equals(c)),
            ["group key, then a filter"] = q => q.GroupBy(x => x.S.FirstOrDefault()).Select(g => new { K = g.Key, N = g.Count() }).Where(v => !v.K.Equals(c)),
            ["Max of a group"] = q => q.GroupBy(x => x.Flag).Select(g => new { g.Key, M = g.Max(x => x.S.FirstOrDefault()) }).Where(v => v.M.Equals(c)),
            ["Union"] = q => q.Where(x => x.Id < 4).Select(x => x.S.FirstOrDefault()).Union(q.Where(x => x.Id > 2).Select(x => x.S.LastOrDefault())).Where(v => v.Equals(c)),
            ["Union, =="] = q => q.Where(x => x.Id == 5).Select(x => x.S.FirstOrDefault()).Union(q.Where(x => x.Id == 5).Select(x => x.S.LastOrDefault())).Where(v => v == '9'),
            ["Take"] = q => q.OrderBy(x => x.Id).Select(x => x.S.FirstOrDefault()).Take(4).Where(v => v.Equals(c)),
            ["ToString"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().Where(v => v.ToString() == "a"),
            ["OrderBy Equals"] = q => q.Select(x => x.S.FirstOrDefault()).Distinct().OrderBy(v => v.Equals(c)).ThenBy(v => v).ToList().Last(),
        };
    }

    // Loud, so safe. 10.1.0 refused all the queries of this class.
    private static readonly string[] Refused =
    [
        "!=",
        "== captured",
        "==",
        ">",
        "Contains without Distinct",
        "Max of a group",
        "ToString",
        "Union, ==",
        "Union",
        "char? ==",
        "digits only, ==",
        "digits only, >",
        "group key, then a filter",
        "group key",
        "list of tuples in tuples",
        "list, choice with a stored char",
        "member, ==",
        "member, stored char",
        "object, choice with a stored char",
        "object, stored char",
        "value tuple",
    ];

    public static IEnumerable<object[]> Names(bool filters, bool refused)
        => (filters ? Filters().Keys.ToList() : Queries().Keys.ToList()).Where(n => Refused.Contains(n) == refused).Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Names), true, false)]
    public void A_character_in_an_object_finds_the_rows_that_CSharp_finds(string name)
    {
        var (filter, not) = Filter(name);
        var expected = Ids(Rows().AsQueryable().Where(filter));

        Assert.Equal(expected, On(rows => Ids(rows.Where(filter))));
        Assert.Equal(Rows().Select(x => x.Id).Except(expected), On(rows => Ids(rows.Where(not))));
#if !EF8
        Assert.Equal(
            expected, On(rows =>
            {
                rows.Where(not).ExecuteDelete();
                return Ids(rows);
            }));
#endif
    }

    [Theory]
    [MemberData(nameof(Names), true, true)]
    public void A_character_in_an_object_is_refused_where_the_other_side_is_stored_otherwise(string name)
    {
        var (filter, not) = Filter(name);

        NativeQueryAssert.Refused(() => On(rows => Ids(rows.Where(filter))));
        NativeQueryAssert.Refused(() => On(rows => Ids(rows.Where(not))));
#if !EF8
        On(rows =>
        {
            Assert.Contains("translated", Assert.Throws<InvalidOperationException>(() => rows.Where(not).ExecuteDelete()).Message);
            Assert.Equal(Rows().Count, rows.Count());
            return 0;
        });
#endif
    }

    [Theory]
    [MemberData(nameof(Names), false, false)]
    public void A_character_that_an_earlier_stage_made_is_compared_as_CSharp_does(string name)
        => Assert.Equal(Result(Queries()[name](Rows().AsQueryable())), On(rows => Result(Queries()[name](rows))));

    [Theory]
    [MemberData(nameof(Names), false, true)]
    public void A_character_that_an_earlier_stage_made_is_refused_where_it_cannot_be_compared(string name)
        => Assert.Contains("translated", Assert.ThrowsAny<Exception>(() => On(rows => Result(Queries()[name](rows)))).Message);

    // The form of the character must not stay in a cached query with its value.
    [Fact]
    public void A_query_that_runs_again_uses_the_new_character()
        => Assert.Equal(
            [[1, 3, 4], [2], [5]],
            On(rows => "ab9".Select(c => Ids(rows.Where(x => new { A = x.S.FirstOrDefault() }.Equals(new { A = c })))).ToList()));

    private static (Expression<Func<Row, bool>>, Expression<Func<Row, bool>>) Filter(string name)
    {
        var filter = Filters()[name];
        return (filter, Expression.Lambda<Func<Row, bool>>(Expression.Not(filter.Body), filter.Parameters));
    }

    private static List<int> Ids(IQueryable<Row> rows)
        => rows.Select(x => x.Id).OrderBy(x => x).ToList();

    // The rows of a query have no order here.
    private static List<string> Result(object? result)
        => result is IEnumerable rows and not string ? [.. rows.Cast<object>().Select(r => r.ToString()!).Order(StringComparer.Ordinal)] : [$"{result}"];

    private T On<T>(Func<IQueryable<Row>, T> run)
    {
        var collection = database.OpenCollection<Row>(TemporaryDatabaseFixtureBase.CreateCollectionName("CharObj") + Guid.NewGuid().ToString("N")[..8]);
        collection.Seed(Rows());
        using var db = SingleEntityDbContext.Create(
            collection, optionsBuilderAction: b => b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
        return run(db.Entities.AsNoTracking());
    }
}
