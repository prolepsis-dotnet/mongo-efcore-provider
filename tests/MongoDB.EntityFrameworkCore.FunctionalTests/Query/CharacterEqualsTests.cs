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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A character of a string is text on the server, and a <see cref="char"/> that is stored or captured is a number, which never equals it (#788).
/// <c>==</c> has a cast to int in the tree and <c>Equals</c> doesn't, so they take different ways.
/// Each filter runs by itself, negated, and negated in an ExecuteDelete, which must leave the matching rows.
/// </summary>
public class CharacterEqualsTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public int Id { get; set; }
        public string S { get; set; } = "";
        public bool Flag { get; set; }
        public char Grade { get; set; }
        public char? Other { get; set; }
    }

    private static List<Row> Rows()
        =>
        [
            new() { Id = 1, S = "abca", Flag = true, Grade = 'x', Other = 'a' },
            new() { Id = 2, S = "bab", Flag = false, Grade = 'a', Other = 'b' },
            new() { Id = 3, S = "axe", Flag = false, Grade = 'e' },
            new() { Id = 4, S = "a", Flag = true, Grade = 'a', Other = 'a' },
            new() { Id = 5, S = "9", Flag = true, Grade = '9' }
        ];

    private static Dictionary<string, Expression<Func<Row, bool>>> Filters()
    {
        var c = 'a';
        char? optional = 'a';
        char? none = null;
        object boxed = 'a';
        var list = new List<char> { 'a', '9' };
        return new()
        {
            ["first, captured"] = x => x.S.FirstOrDefault().Equals(c),
            ["first, constant"] = x => x.S.FirstOrDefault().Equals('a'),
            ["first, other order"] = x => c.Equals(x.S.FirstOrDefault()),
            ["first, constant, other order"] = x => 'a'.Equals(x.S.FirstOrDefault()),
            ["first, static"] = x => object.Equals(x.S.FirstOrDefault(), c),
            ["first, static, other order"] = x => object.Equals(c, x.S.FirstOrDefault()),
            ["first, static, constant"] = x => object.Equals(x.S.FirstOrDefault(), 'a'),
            ["last, captured"] = x => x.S.LastOrDefault().Equals(c),
            ["First()"] = x => x.S.First().Equals(c),
            ["Last()"] = x => x.S.Last().Equals(c),
            ["digit"] = x => x.S.FirstOrDefault().Equals('9'),
            ["two characters"] = x => x.S.FirstOrDefault().Equals(x.S.LastOrDefault()),
            ["choice of characters"] = x => (x.Flag ? x.S.FirstOrDefault() : x.S.LastOrDefault()).Equals(c),
            ["choice with a captured one"] = x => (x.Flag ? x.S.FirstOrDefault() : c).Equals('a'),
            ["captured char?"] = x => x.S.FirstOrDefault().Equals(optional),
            ["captured char?, static"] = x => object.Equals(x.S.FirstOrDefault(), optional),
            ["captured null"] = x => object.Equals(x.S.FirstOrDefault(), none),
            ["boxed"] = x => x.S.FirstOrDefault().Equals(boxed),
            ["CompareTo"] = x => x.S.FirstOrDefault().CompareTo(c) == 0,
            ["stored char"] = x => x.S.FirstOrDefault().Equals(x.Grade),
            ["stored char, other order"] = x => x.Grade.Equals(x.S.FirstOrDefault()),
            ["stored char?"] = x => x.Other.Equals(x.S.FirstOrDefault()),
            ["choice with a stored char"] = x => (x.Flag ? x.S.FirstOrDefault() : x.Grade).Equals(c),
            ["choice with a stored char, constant"] = x => (x.Flag ? x.S.FirstOrDefault() : x.Grade).Equals('a'),
            ["cast to long"] = x => (long)x.S.FirstOrDefault() == 97L,
            ["indexer"] = x => x.S[1].Equals(c),
            ["indexer 0"] = x => x.S[0].Equals(c),
            ["ElementAt"] = x => x.S.ElementAt(0).Equals(c),
            ["ElementAtOrDefault"] = x => x.S.ElementAtOrDefault(1).Equals(c),
            ["list"] = x => list.Contains(x.S.FirstOrDefault()),
            ["list of stored chars"] = x => list.Contains(x.Grade),
            ["Contains"] = x => x.S.Contains(c),
            ["stored and captured"] = x => x.Grade.Equals(c),
            ["text of the character"] = x => x.S.FirstOrDefault().ToString() == "a",
            ["text of the character, Equals"] = x => x.S.FirstOrDefault().ToString().Equals("a"),
        };
    }

    // Loud, so safe. Those with a stored char can't be answered: the other side is text.
    private static readonly string[] Refused =
    [
        "CompareTo",
        "First()",
        "Last()",
        "boxed",
        "cast to long",
        "choice with a stored char",
        "choice with a stored char, constant",
        "indexer",
        "indexer 0",
        "ElementAt",
        "ElementAtOrDefault",
        "list",
        "stored char",
        "stored char, other order",
        "stored char?",
        "text of the character",
        "text of the character, Equals",
    ];

    public static IEnumerable<object[]> Answered => Filters().Keys.Except(Refused).Select(n => new object[] { n });
    public static IEnumerable<object[]> NotAnswered => Refused.Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Answered))]
    public void A_character_compared_with_Equals_finds_the_rows_that_CSharp_finds(string name)
    {
        var (filter, not) = Filter(name);
        var expected = Rows().Where(filter.Compile()).Select(x => x.Id).ToList();

        Assert.Equal(expected, Ids(filter));
        Assert.Equal(Rows().Select(x => x.Id).Except(expected), Ids(not));
#if !EF8
        Assert.Equal(expected, Ids(x => true, rows => rows.Where(not).ExecuteDelete()));
#endif
    }

    [Theory]
    [MemberData(nameof(NotAnswered))]
    public void A_character_compared_with_a_value_that_is_stored_otherwise_is_refused(string name)
    {
        var (filter, not) = Filter(name);

        NativeQueryAssert.Refused(() => Ids(filter));
        NativeQueryAssert.Refused(() => Ids(not));
#if !EF8
        Assert.Equal(
            Rows().Select(x => x.Id),
            Ids(x => true, rows => Assert.Contains("translated", Assert.Throws<InvalidOperationException>(() => rows.Where(not).ExecuteDelete()).Message)));
#endif
    }

    // FirstOrDefault of a null string is null here, where .NET throws. It equals no character, '\0' neither.
    [Fact]
    public void The_character_of_a_null_string_equals_no_character()
    {
        var zero = '\0';
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName("NullChars") + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
        [
            new() { { "_id", 1 }, { "S", "" }, { "Flag", true }, { "Grade", 97 } },
            new() { { "_id", 2 }, { "S", BsonNull.Value }, { "Flag", true }, { "Grade", 97 } },
            new() { { "_id", 3 }, { "S", "a" }, { "Flag", true }, { "Grade", 97 } }
        ]);
        using var db = Context(database.OpenCollection<Row>(name));

        Assert.Equal([1], db.Entities.Where(x => x.S.FirstOrDefault().Equals(zero)).Select(x => x.Id).ToList());
        Assert.Equal([2, 3], db.Entities.Where(x => !x.S.FirstOrDefault().Equals(zero)).Select(x => x.Id).OrderBy(x => x).ToList());
    }

    private static (Expression<Func<Row, bool>>, Expression<Func<Row, bool>>) Filter(string name)
    {
        var filter = Filters()[name];
        return (filter, Expression.Lambda<Func<Row, bool>>(Expression.Not(filter.Body), filter.Parameters));
    }

    private List<int> Ids(Expression<Func<Row, bool>> filter, Action<IQueryable<Row>>? before = null)
    {
        var collection = database.OpenCollection<Row>(TemporaryDatabaseFixtureBase.CreateCollectionName("Chars") + Guid.NewGuid().ToString("N")[..8]);
        collection.Seed(Rows());
        using var db = Context(collection);
        before?.Invoke(db.Entities);
        return db.Entities.Where(filter).Select(x => x.Id).OrderBy(x => x).ToList();
    }

    private static SingleEntityDbContext<Row> Context(TestCollection<Row> collection)
        => SingleEntityDbContext.Create(
            collection, optionsBuilderAction: b => b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
}
