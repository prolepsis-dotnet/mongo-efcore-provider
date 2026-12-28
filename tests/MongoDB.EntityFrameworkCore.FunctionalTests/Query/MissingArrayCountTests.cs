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
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A missing or <see langword="null"/> array counts as an empty one, in a query and in <c>ExecuteDelete</c> (#272). In 10.1.0, <c>Count == 0</c>
/// over a collection of simple values left such documents out, although <c>Count &lt; 1</c> and <c>!Any()</c> matched them.
/// </summary>
public class MissingArrayCountTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public int Id { get; set; }
        public List<int> Nums { get; set; } = [];
        public string[] Names { get; set; } = [];
        public List<Line> Lines { get; set; } = [];
        public Inner Inner { get; set; } = new();
    }

    public class Line
    {
        public int Quantity { get; set; }
    }

    public class Inner
    {
        public List<int> Tags { get; set; } = [];
    }

    private sealed class RowContext(DbContextOptions<RowContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Row>(b =>
            {
                b.ToCollection(CollectionName);
                b.OwnsMany(r => r.Lines);
                b.OwnsOne(r => r.Inner);
            });
    }

    private const string CollectionName = "missingArrayCounts";

    // One element, an empty array, no array, and null.
    private static readonly string[] Documents =
    [
        "{ _id: 1, Nums: [1], Names: ['a'], Lines: [{ Quantity: 1 }], Inner: { Tags: [1] } }",
        "{ _id: 2, Nums: [], Names: [], Lines: [], Inner: { Tags: [] } }",
        "{ _id: 3, Inner: { } }",
        "{ _id: 4, Nums: null, Names: null, Lines: null, Inner: { Tags: null } }"
    ];

    private static readonly int[] All = [1, 2, 3, 4];
    private static readonly int[] Empty = [2, 3, 4];
    private static readonly int[] NotEmpty = [1];

    private static readonly Dictionary<string, (Expression<Func<Row, bool>> Filter, int[] Expected)> Filters = new()
    {
        ["Nums.Count == 0"] = (x => x.Nums.Count == 0, Empty),
        ["0 == Nums.Count"] = (x => 0 == x.Nums.Count, Empty),
        ["Nums.Count() == 0"] = (x => x.Nums.Count() == 0, Empty),
        ["Names.Length == 0"] = (x => x.Names.Length == 0, Empty),
        ["Inner.Tags.Count == 0"] = (x => x.Inner.Tags.Count == 0, Empty),
        ["Lines.Count == 0"] = (x => x.Lines.Count == 0, Empty),
        ["!Nums.Any()"] = (x => !x.Nums.Any(), Empty),
        ["!Lines.Any()"] = (x => !x.Lines.Any(), Empty),
        ["Nums.Count < 1"] = (x => x.Nums.Count < 1, Empty),
        ["Nums.Count <= 0"] = (x => x.Nums.Count <= 0, Empty),
        ["Nums.Count != 1"] = (x => x.Nums.Count != 1, Empty),
        ["!(Nums.Count > 0)"] = (x => !(x.Nums.Count > 0), Empty),
        ["Nums.Count >= 0"] = (x => x.Nums.Count >= 0, All),
        ["Lines.Count >= 0"] = (x => x.Lines.Count >= 0, All),
        ["Nums.Count != 0"] = (x => x.Nums.Count != 0, NotEmpty),
        ["Nums.Count > 0"] = (x => x.Nums.Count > 0, NotEmpty),
        ["Nums.Count == 1"] = (x => x.Nums.Count == 1, NotEmpty),
        ["!(Nums.Count == 0)"] = (x => !(x.Nums.Count == 0), NotEmpty),
        ["Nums.Any()"] = (x => x.Nums.Any(), NotEmpty),

        // What BREAKING-CHANGES.md says to write to leave out documents without the array.
        ["Nums != null && Nums.Count == 0"] = (x => x.Nums != null && x.Nums.Count == 0, [2])
    };

    public static TheoryData<string, MongoQueryProvider> Cases
    {
        get
        {
            var data = new TheoryData<string, MongoQueryProvider>();
            foreach (var name in Filters.Keys)
            {
                data.Add(name, MongoQueryProvider.NativeOnly);
                data.Add(name, MongoQueryProvider.Native);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Query_and_ExecuteDelete_select_the_same_documents(string name, MongoQueryProvider mode)
    {
        var (filter, expected) = Filters[name];
        var collection = Seed();
        Assert.Equal(All.Length, collection.CountDocuments(FilterDefinition<BsonDocument>.Empty));

        using var db = CreateContext(mode);
        Assert.Equal(expected, db.Set<Row>().Where(filter).OrderBy(x => x.Id).Select(x => x.Id).ToList());

#if !EF8 // No bulk operations on EF8.
        Assert.Equal(expected.Length, db.Set<Row>().Where(filter).ExecuteDelete());
        Assert.Equal(All.Except(expected), collection.Find(FilterDefinition<BsonDocument>.Empty).ToList().Select(d => d["_id"].AsInt32).Order());
#endif
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_projected_or_sorted_count_is_zero(MongoQueryProvider mode)
    {
        Seed();

        using var db = CreateContext(mode);
        Assert.Equal([1, 0, 0, 0], db.Set<Row>().OrderBy(x => x.Id).Select(x => x.Nums.Count).ToList());
        Assert.Equal([1, 0, 0, 0], db.Set<Row>().OrderBy(x => x.Id).Select(x => x.Lines.Count).ToList());
        Assert.Equal([2, 3, 4, 1], db.Set<Row>().OrderBy(x => x.Nums.Count).ThenBy(x => x.Id).Select(x => x.Id).ToList());
    }

    private IMongoCollection<BsonDocument> Seed()
    {
        var collection = database.MongoDatabase.GetCollection<BsonDocument>(CollectionName);
        collection.DeleteMany(FilterDefinition<BsonDocument>.Empty);
        collection.InsertMany(Documents.Select(BsonDocument.Parse));
        return collection;
    }

    private RowContext CreateContext(MongoQueryProvider mode)
        => new(new DbContextOptionsBuilder<RowContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
}
