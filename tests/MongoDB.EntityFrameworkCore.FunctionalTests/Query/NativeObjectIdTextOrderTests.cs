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
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>CompareTo</c> and <c>string.Compare</c> over a <c>string</c> that is stored as an <c>ObjectId</c>, the usual way to page by key. The value is
/// sent as an <c>ObjectId</c>, which sorts as its text does, and the filter can use an index.
/// </summary>
public class NativeObjectIdTextOrderTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private const string Low = "0a0000000000000000000000";
    private const string Middle = "64b00000000000000000000a";
    private const string High = "f00000000000000000000000";

    public class Row
    {
        public string Id { get; set; } = "";
        public string? Ref { get; set; }
        public string? Other { get; set; }
        public string Text { get; set; } = "";
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public string Ref { get; set; } = "";
    }

    private static List<Row> Rows()
        =>
        [
            new() { Id = Low, Ref = High, Other = Low, Text = "a", Parts = [new() { Ref = Low }] },
            new() { Id = Middle, Ref = Middle, Other = Middle, Text = "b", Parts = [new() { Ref = Middle }, new() { Ref = High }] },
            new() { Id = "64b000000000000000000010", Ref = null, Other = Low, Text = "c" },
            new() { Id = High, Ref = Low, Other = null, Text = "d", Parts = [new() { Ref = High }] }
        ];

    public static TheoryData<string> Values => new(Low, Middle, High);

    [Theory]
    [MemberData(nameof(Values))]
    public void A_key_is_compared_with_a_value(string value)
    {
        var collection = Seed(value);

        AssertSameRows(collection, r => r.Id.CompareTo(value) > 0);
        AssertSameRows(collection, r => r.Id.CompareTo(value) >= 0);
        AssertSameRows(collection, r => r.Id.CompareTo(value) < 0);
        AssertSameRows(collection, r => r.Id.CompareTo(value) <= 0);
        AssertSameRows(collection, r => r.Id.CompareTo(value) == 0);
        AssertSameRows(collection, r => r.Id.CompareTo(value) != 0);
        AssertSameRows(collection, r => string.Compare(r.Id, value) > 0);
        AssertSameRows(collection, r => string.Compare(value, r.Id) > 0);
        AssertSameRows(collection, r => value.CompareTo(r.Id) <= 0);
        AssertSameRows(collection, r => !(r.Id.CompareTo(value) > 0));
        AssertSameRows(collection, r => r.Id.CompareTo(value) == 1);
        AssertSameRows(collection, r => r.Id.CompareTo(value) == -1);
    }

    [Fact]
    public void A_key_is_compared_with_a_constant()
    {
        var collection = Seed();

        AssertSameRows(collection, r => r.Id.CompareTo(Middle) > 0);
        AssertSameRows(collection, r => r.Id.CompareTo(Middle) <= 0);
        AssertSameRows(collection, r => string.Compare(Middle, r.Id) >= 0);
    }

    // .NET sorts null before every text.
    [Theory]
    [InlineData(Middle)]
    [InlineData(null)]
    public void A_nullable_property_is_compared_with_a_value(string? value)
    {
        var collection = Seed(value);

        AssertSameRows(collection, r => string.Compare(r.Ref, value) > 0);
        AssertSameRows(collection, r => string.Compare(r.Ref, value) >= 0);
        AssertSameRows(collection, r => string.Compare(r.Ref, value) < 0);
        AssertSameRows(collection, r => string.Compare(r.Ref, value) <= 0);
        AssertSameRows(collection, r => string.Compare(r.Ref, value) == 0);
        AssertSameRows(collection, r => string.Compare(value, r.Ref) > 0);
        AssertSameRows(collection, r => !(string.Compare(r.Ref, value) < 0));
    }

    [Fact]
    public void Two_properties_stored_alike_are_compared()
    {
        var collection = Seed();

        AssertSameRows(collection, r => string.Compare(r.Ref, r.Other) > 0, usesOperators: false);
        AssertSameRows(collection, r => string.Compare(r.Ref, r.Other) <= 0, usesOperators: false);
        AssertSameRows(collection, r => r.Id.CompareTo(r.Ref) > 0, usesOperators: false);
    }

    [Fact]
    public void An_element_of_a_list_is_compared()
    {
        var collection = Seed();
        var value = Middle;

        AssertSameRows(collection, r => r.Parts.Any(p => p.Ref.CompareTo(value) > 0));
        AssertSameRows(collection, r => r.Parts.All(p => p.Ref.CompareTo(value) <= 0));
        AssertSameRows(collection, r => r.Parts.Count(p => p.Ref.CompareTo(value) >= 0) == 2, usesOperators: false);
        AssertSameRows(collection, r => r.Parts.Any(p => p.Ref.CompareTo(r.Id) > 0), usesOperators: false);
    }

    [Fact]
    public void Pages_by_key()
    {
        var collection = Seed();
        using var db = Create(collection);
        List<string> ids = [];
        var last = "000000000000000000000000";

        while (db.Entities.AsNoTracking().Where(r => r.Id.CompareTo(last) > 0).OrderBy(r => r.Id).Take(3).Select(r => r.Id).ToList() is { Count: > 0 } page)
        {
            ids.AddRange(page);
            last = page[^1];
        }

        Assert.Equal(Rows().Select(r => r.Id), ids);
    }

    [Fact]
    public void The_result_of_a_comparison_can_be_sorted_grouped_and_projected()
    {
        var collection = Seed();
        var value = Middle;

        AssertSame(collection, q => q.OrderBy(r => r.Id.CompareTo(value) > 0).ThenBy(r => r.Text).Select(r => r.Text).ToList());
        AssertSame(collection, q => q.GroupBy(r => r.Id.CompareTo(value) > 0).Select(g => new { g.Key, Count = g.Count() }).OrderBy(g => g.Key).ToList());
        AssertSame(collection, q => q.OrderBy(r => r.Text).Select(r => new { r.Text, Later = string.Compare(r.Ref, value) > 0 }).ToList());
        AssertSame(collection, q => q.OrderBy(r => r.Text).Select(r => string.Compare(r.Ref, value) > 0 ? r.Text : "no").ToList());
        AssertSame(collection, q => q.Select(r => string.Compare(r.Ref, value) > 0).Distinct().Count());
        AssertSame(collection, q => q.Count(r => string.Compare(r.Ref, value) < 0));
    }

    [Fact]
    public void A_joined_entity_is_compared()
    {
        var collection = Seed();
        var value = Low;

        AssertSame(collection, q => q.Join(q, r => r.Id, o => o.Ref, (r, o) => new { r, o })
            .Where(j => j.o.Id.CompareTo(value) > 0).Select(j => new { A = j.r.Text, B = j.o.Text }).OrderBy(j => j.A).ToList());
    }

    [Fact]
    public void An_id_that_is_not_an_ObjectId_throws_when_the_query_runs()
    {
        var collection = Seed();
        using var db = Create(collection);
        var value = "abc";

        var withVariable = db.Entities.Where(r => r.Id.CompareTo(value) > 0);
        Assert.Throws<FormatException>(() => withVariable.ToList());
        var withConstant = db.Entities.Where(r => r.Id.CompareTo("") > 0);
        Assert.Throws<NativeTranslationNotSupportedException>(() => withConstant.ToList()); // As for ==.

        // The plan is still good for another value.
        value = Middle;
        Assert.Equal(["c", "d"], db.Entities.Where(r => r.Id.CompareTo(value) > 0).OrderBy(r => r.Text).Select(r => r.Text).ToList());
    }

    [Fact]
    public void A_text_that_is_stored_as_text_cannot_be_compared_with_it()
    {
        using var db = Create(Seed());

        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Where(r => r.Id.CompareTo(r.Text) > 0).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Where(r => string.Compare(r.Text, r.Ref) > 0).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Where(r => r.Id.CompareTo(r.Text + "a") > 0).ToList());
    }

    [Fact]
    public void An_index_is_used()
    {
        var collection = Seed();
        collection.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(new BsonDocument("Ref", 1)));
        var value = Middle;

        AssertUsesIndex(r => r.Id.CompareTo(value) > 0);
        AssertUsesIndex(r => string.Compare(r.Ref, value) > 0);
        AssertUsesIndex(r => string.Compare(r.Ref, value) <= 0);

        void AssertUsesIndex(Expression<Func<Row, bool>> predicate)
        {
            var plan = collection.Database.RunCommand<BsonDocument>(new BsonDocument(
                "explain", new BsonDocument { { "find", collection.Name }, { "filter", AssertSameRows(collection, predicate) } }));
            Assert.Contains("IXSCAN", plan["queryPlanner"]["winningPlan"].ToJson());
        }
    }

#if !EF8
    [Fact]
    public void Rows_are_deleted_by_a_comparison()
    {
        var collection = Seed();
        using var db = Create(collection);
        var value = Middle;

        Assert.Equal(2, db.Entities.Where(r => r.Id.CompareTo(value) > 0).ExecuteDelete());
        Assert.Equal(["a", "b"], db.Entities.OrderBy(r => r.Text).Select(r => r.Text).ToList());
    }
#endif

    // Returns the filter.
    private BsonDocument AssertSameRows(TestCollection<Row> collection, Expression<Func<Row, bool>> predicate, bool usesOperators = true)
    {
        AssertSame(collection, q => q.Where(predicate).OrderBy(r => r.Text).Select(r => r.Text).ToList());

        var mql = Assert.Single(_logs, l => l.Contains("Executed MQL query"));
        Assert.Equal(usesOperators, !mql.Contains("$expr"));
        const string call = ".aggregate(";
        var start = mql.IndexOf(call, StringComparison.Ordinal) + call.Length;
        return BsonSerializer.Deserialize<BsonArray>(mql[start..mql.LastIndexOf(')')])[0]["$match"].AsBsonDocument;
    }

    private void AssertSame<T>(TestCollection<Row> collection, Func<IQueryable<Row>, T> query)
    {
        using var db = Create(collection);
        _logs.Clear();
        Assert.Equal(query(Rows().AsQueryable()), query(db.Entities.AsNoTracking()));
    }

    private readonly List<string> _logs = [];

    private SingleEntityDbContext<Row> Create(TestCollection<Row> collection)
        => SingleEntityDbContext.Create(
            collection,
            mb => mb.Entity<Row>(b =>
            {
                b.Property(r => r.Id).HasBsonRepresentation(BsonType.ObjectId);
                b.Property(r => r.Ref).HasBsonRepresentation(BsonType.ObjectId);
                b.Property(r => r.Other).HasBsonRepresentation(BsonType.ObjectId);
                b.OwnsMany(r => r.Parts, p => p.Property(x => x.Ref).HasBsonRepresentation(BsonType.ObjectId));
            }),
            optionsBuilderAction: b =>
            {
                b.LogTo(_logs.Add).EnableSensitiveDataLogging()
                    .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });

    private TestCollection<Row> Seed(params object?[] values)
    {
        var collection = database.NewCollection<Row>(Guid.NewGuid().ToString("N")[..12], values);
        using var db = Create(collection);
        db.AddRange(Rows());
        db.SaveChanges();
        return collection;
    }
}
