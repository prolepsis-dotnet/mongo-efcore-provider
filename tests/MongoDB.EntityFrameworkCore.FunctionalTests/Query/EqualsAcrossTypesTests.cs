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
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Equals</c> of two values of different types, such as <c>long?</c> and <c>int?</c>, is true only if both are null (#684). The answers are those of
/// LINQ to Objects.
/// </summary>
public class EqualsAcrossTypesTests(EqualsAcrossTypesTests.Fixture database) : IClassFixture<EqualsAcrossTypesTests.Fixture>
{
    public class Fixture : TemporaryDatabaseFixture
    {
        private (TestCollection<Row>, List<Row>)? _shared;

        // For the tests that only read.
        public (TestCollection<Row>, List<Row>) Shared
            => _shared ??= Seed(this);
    }

    public class Row
    {
        public int Id { get; set; }
        public long? Long { get; set; }
        public int? Int { get; set; }
        public long Value { get; set; }
        public long? Converted { get; set; }
        public string? Text { get; set; }
        public DateTimeOffset? Offset { get; set; }
        public DateTime? Date { get; set; }
        public Part Part { get; set; } = new();
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public long? Long { get; set; }
        public int? Int { get; set; }
    }

    private static readonly int? NoInt = null;
    private static readonly int? SomeInt = 5;

    private static Dictionary<string, Expression<Func<Row, bool>>> Conditions()
    {
        int? none = null;
        int? five = 5;
        ulong other = 5;
        string? noText = null;
        return new()
        {
            ["two properties"] = r => r.Long.Equals(r.Int),
            ["two properties, static"] = r => Equals(r.Long, r.Int),
            ["a captured null"] = r => r.Long.Equals(none),
            ["a captured null, static"] = r => Equals(r.Long, none),
            ["a captured null first"] = r => Equals(none, r.Long),
            ["called on a captured null"] = r => none.Equals(r.Long),
            ["a static null"] = r => r.Long.Equals(NoInt),
            ["a captured value"] = r => r.Long.Equals(five),
            ["a captured value, static"] = r => Equals(five, r.Long),
            ["a static value"] = r => r.Long.Equals(SomeInt),
            ["a value that can't be null"] = r => r.Long.Equals(other),
            ["a property that can't be null"] = r => r.Int.Equals(r.Value),
            ["called on a property that can't be null"] = r => r.Value.Equals(r.Int),
            ["a property that can't be null, static"] = r => Equals(r.Value, r.Int),
            ["a string"] = r => r.Long.Equals(r.Text),
            ["a string, static"] = r => Equals(r.Text, r.Long),
            ["a captured string that is null"] = r => r.Long.Equals(noText),
            ["two dates"] = r => r.Offset.Equals(r.Date),
            ["two dates, static"] = r => Equals(r.Date, r.Offset),
            ["an owned value"] = r => r.Part.Long.Equals(r.Int),
            ["two owned values"] = r => Equals(r.Part.Long, r.Part.Int),
            ["beside another condition"] = r => r.Id > 1 && r.Long.Equals(r.Int),
            ["a property stored as text"] = r => r.Converted.Equals(r.Int),
            ["a property stored as text and a captured null"] = r => Equals(none, r.Converted),
            ["a computed value"] = r => (r.Long + 1).Equals(r.Int),
            ["in an element"] = r => r.Parts.Any(p => p.Long.Equals(p.Int)),
            ["negated in an element"] = r => r.Parts.Any(p => !p.Long.Equals(p.Int)),
            ["a captured null in an element"] = r => r.Parts.Any(p => p.Long.Equals(none)),
            ["a captured null negated in an element"] = r => r.Parts.Any(p => !p.Long.Equals(none)),
            ["a captured null in all elements"] = r => r.Parts.All(p => Equals(none, p.Long)),
            ["a captured value in an element"] = r => r.Parts.Any(p => p.Long.Equals(five)),
            ["a captured value negated in an element"] = r => r.Parts.Any(p => !p.Long.Equals(five)),
            ["in all elements"] = r => r.Parts.All(p => p.Long.Equals(p.Int)),
        };
    }

    public static TheoryData<string> Names
        => [..Conditions().Keys];

    // An Any or All over the elements of an owned collection is not translated in a Select or an OrderBy.
    public static TheoryData<string> NamesWithoutElements
        => [..Conditions().Keys.Where(n => !n.Contains("element"))];

    [Theory]
    [MemberData(nameof(Names))]
    public void Finds_what_LINQ_to_Objects_finds(string name)
    {
        var (collection, rows) = database.Shared;
        using var db = Create(collection);
        var condition = Conditions()[name];

        Assert.Equal(rows.Where(condition.Compile()).Select(r => r.Id), db.Entities.Where(condition).OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_negation_finds_what_LINQ_to_Objects_finds(string name)
    {
        var (collection, rows) = database.Shared;
        using var db = Create(collection);
        var condition = Negate(Conditions()[name]);

        Assert.Equal(rows.Where(condition.Compile()).Select(r => r.Id), db.Entities.Where(condition).OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }

    [Theory]
    [MemberData(nameof(NamesWithoutElements))]
    public void Selects_what_LINQ_to_Objects_selects(string name)
    {
        var (collection, rows) = database.Shared;
        using var db = Create(collection);
        var condition = Conditions()[name];

        Assert.Equal(rows.Select(condition.Compile()), db.Entities.OrderBy(r => r.Id).Select(condition).ToList());
    }

    [Theory]
    [MemberData(nameof(NamesWithoutElements))]
    public void Sorts_as_LINQ_to_Objects_sorts(string name)
    {
        var (collection, rows) = database.Shared;
        using var db = Create(collection);
        var condition = Conditions()[name];
        var key = Expression.Lambda<Func<Row, int>>(
            Expression.Condition(condition.Body, Expression.Constant(1), Expression.Constant(0)), condition.Parameters);

        Assert.Equal(
            rows.OrderBy(key.Compile()).ThenBy(r => r.Id).Select(r => r.Id),
            db.Entities.OrderBy(key).ThenBy(r => r.Id).Select(r => r.Id).ToList());
    }

#if !EF8
    [Theory]
    [MemberData(nameof(Names))]
    public void Deletes_only_what_LINQ_to_Objects_finds(string name)
    {
        var (collection, rows) = Seed(database);
        using var db = Create(collection);
        var condition = Negate(Conditions()[name]);

        db.Entities.Where(condition).ExecuteDelete();

        Assert.Equal(
            rows.Where(r => !condition.Compile()(r)).Select(r => r.Id),
            db.Entities.OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }
#endif

    [Fact]
    public void A_captured_value_is_read_for_each_execution()
    {
        var (collection, _) = database.Shared;
        using var db = Create(collection);

        Assert.Equal([1, 4, 5], Find(null));
        Assert.Empty(Find(5));
        Assert.Equal([1, 4, 5], Find(null));

        List<int> Find(int? value)
            => db.Entities.Where(r => r.Long.Equals(value)).OrderBy(r => r.Id).Select(r => r.Id).ToList();
    }

    private static Expression<Func<Row, bool>> Negate(Expression<Func<Row, bool>> condition)
        => Expression.Lambda<Func<Row, bool>>(Expression.Not(condition.Body), condition.Parameters);

    private static (TestCollection<Row>, List<Row>) Seed(Fixture database)
    {
        var date = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        List<Row> rows =
        [
            new() { Id = 1, Parts = [new()] },
            new()
            {
                Id = 2, Long = 5, Int = 5, Value = 5, Converted = 5, Text = "5", Offset = date, Date = date, Part = new() { Long = 5, Int = 5 },
                Parts = [new() { Long = 5, Int = 5 }]
            },
            new() { Id = 3, Long = 5, Value = 5, Offset = date, Part = new() { Long = 5 }, Parts = [new() { Long = 5 }, new()] },
            new() { Id = 4, Int = 5, Text = "5", Date = date, Part = new() { Int = 5 }, Parts = [new() { Int = 5 }] },
            new() { Id = 5, Parts = [new()] }
        ];

        var collection = database.NewCollection<Row>(Guid.NewGuid().ToString("N")[..12]);
        using (var db = Create(collection))
        {
            db.AddRange(rows);
            db.SaveChanges();
        }

        // The last one doesn't have the fields at all.
        collection.Raw.UpdateOne(
            new BsonDocument("_id", 5),
            new BsonDocument(
                "$unset",
                new BsonDocument
                {
                    { "Long", 1 }, { "Int", 1 }, { "Text", 1 }, { "Offset", 1 }, { "Date", 1 }, { "Converted", 1 },
                    { "Part.Long", 1 }, { "Part.Int", 1 }, { "Parts.0.Long", 1 }, { "Parts.0.Int", 1 }
                }));
        return (collection, rows);
    }

    private static SingleEntityDbContext<Row> Create(TestCollection<Row> collection)
        => SingleEntityDbContext.Create(
            collection,
            b =>
            {
                b.Entity<Row>().Property(r => r.Converted).HasConversion<string>();
                b.Entity<Row>().OwnsOne(r => r.Part);
                b.Entity<Row>().OwnsMany(r => r.Parts);
            });
}
