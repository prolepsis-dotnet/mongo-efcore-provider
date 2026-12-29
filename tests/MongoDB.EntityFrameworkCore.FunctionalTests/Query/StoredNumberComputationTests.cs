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
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// #280: computing with a number that is stored as another type of number, and the least and greatest of a <c>TimeSpan</c> that is stored as its
/// ticks. <see cref="RepresentedPropertyPushdownTestsBase"/> has the queries over an <c>int</c>.
/// </summary>
[XUnitCollection(nameof(StoredNumberComputationTests))]
public class StoredNumberComputationTests(TemporaryDatabaseFixture database)
    : IClassFixture<TemporaryDatabaseFixture>
{
    public class Job
    {
        public ObjectId Id { get; set; }
        public int Seq { get; set; }
        public int Group { get; set; }
        public TimeSpan Length { get; set; }
        public TimeSpan? Pause { get; set; }
        public int Count { get; set; }
        public int Plain { get; set; }
        public long Total { get; set; }
        public long Units { get; set; }
        public decimal Price { get; set; }
        public double Weight { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public int Size { get; set; }
    }

    public enum SpanStorage
    {
        Int64Representation,
        ConvertedToLong
    }

    // As text the order would be another one: "11.00:00:00" < "2.00:00:00".
    private static readonly Job[] Jobs =
    [
        new() { Seq = 1, Group = 1, Length = TimeSpan.FromDays(2), Pause = TimeSpan.FromHours(-2), Count = 9, Plain = 4, Total = 5, Parts = [new() { Size = 3 }] },
        new() { Seq = 2, Group = 1, Length = TimeSpan.FromDays(11), Pause = null, Count = 10, Plain = 20, Total = 6, Parts = [new() { Size = 8 }] },
        new() { Seq = 3, Group = 2, Length = TimeSpan.FromHours(-1), Pause = TimeSpan.FromHours(-1), Count = 100, Plain = 100, Total = 7 }
    ];

    private static readonly Dictionary<string, Func<IQueryable<Job>, object?>> SpanQueries = new()
    {
        ["Max"] = q => q.Max(e => e.Length),
        ["Min"] = q => q.Min(e => e.Length),
        ["Max_nullable"] = q => q.Max(e => e.Pause),
        ["Min_nullable"] = q => q.Min(e => e.Pause),
        ["Max_selectorless"] = q => q.Select(e => e.Length).Max(),
        ["Min_selectorless_nullable"] = q => q.Select(e => e.Pause).Min(),
        ["Distinct_Max"] = q => q.Select(e => e.Length).Distinct().Max(),
        ["Group_Max"] = q => q.GroupBy(e => e.Group).Select(g => new { g.Key, V = g.Max(e => e.Length) }).OrderBy(a => a.Key).ToList(),
        ["Group_Min_nullable"] = q => q.GroupBy(e => e.Group).Select(g => new { g.Key, V = g.Min(e => e.Pause) }).OrderBy(a => a.Key).ToList(),
        ["Group_Max_bare"] = q => q.GroupBy(e => e.Group).Select(g => g.Max(e => e.Length)).ToList().OrderBy(v => v).ToList(),
        ["Group_filtered_Max"] = q => q.GroupBy(e => 1).Select(g => new { V = g.Where(e => e.Seq != 2).Max(e => e.Length) }).ToList(),
        ["Group_element_selector_Min"] = q => q.GroupBy(e => 1, e => e.Length).Select(g => g.Min()).ToList(),
        ["Where_greater"] = q => q.Where(e => e.Length > TimeSpan.FromDays(1)).OrderBy(e => e.Seq).Select(e => e.Seq).ToList(),
        ["OrderBy"] = q => q.OrderBy(e => e.Length).Select(e => e.Seq).ToList()
    };

    public static IEnumerable<object[]> SpanCases()
        => from query in SpanQueries.Keys
           from storage in Enum.GetValues<SpanStorage>()
           select new object[] { query, storage };

    [Theory]
    [MemberData(nameof(SpanCases))]
    public void A_TimeSpan_stored_as_ticks_is_reduced_and_ordered(string query, SpanStorage storage)
    {
        var collection = Seed(storage, query);
        using var db = CreateContext(collection, storage);

        Assert.Equal(SpanQueries[query](Jobs.AsQueryable()), SpanQueries[query](db.Entities.AsNoTracking()));
    }

    [Fact]
    public void The_sum_of_a_TimeSpans_ticks_is_still_refused()
    {
        var collection = Seed(SpanStorage.ConvertedToLong);
        using var db = CreateContext(collection, SpanStorage.ConvertedToLong);

        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Sum(e => e.Length.Ticks));
    }

    // An index on the stored value can serve these.
    [Fact]
    public void A_filter_and_a_sort_by_the_property_itself_use_the_stored_number()
    {
        var collection = Seed(SpanStorage.Int64Representation);
        var logs = new List<string>();
        using var db = CreateContext(collection, SpanStorage.Int64Representation, logs);

        Assert.Equal([3, 2], db.Entities.Where(e => e.Count > 9).OrderByDescending(e => e.Count).Select(e => e.Seq).ToList());

        var mql = Assert.Single(logs, l => l.Contains(".aggregate("));
        Assert.Contains("\"$match\" : { \"Count\" : { \"$gt\" : 9.0 } }", mql);
        Assert.Contains("\"$sort\" : { \"Count\" : -1 }", mql);
        Assert.DoesNotContain("$toInt", mql);
    }

    [Fact]
    public void An_owned_item_is_filtered_by_a_computed_number()
    {
        var collection = Seed(SpanStorage.Int64Representation);
        using var db = CreateContext(collection, SpanStorage.Int64Representation);

        Assert.Equal([1], db.Entities.Where(e => e.Parts.Any(p => p.Size / 2 == 1)).Select(e => e.Seq).ToList());
        Assert.Equal([2], db.Entities.Where(e => e.Parts.Any(p => p.Size > 5)).Select(e => e.Seq).ToList());
        Assert.Equal([2], db.Entities.Where(e => e.Parts.Sum(p => p.Size) > 5).Select(e => e.Seq).ToList());
    }

    [Fact]
    public void A_number_is_compared_with_a_plain_one()
    {
        var collection = Seed(SpanStorage.Int64Representation);
        using var db = CreateContext(collection, SpanStorage.Int64Representation);

        Assert.Equal([3], db.Entities.Where(e => e.Count == e.Plain).Select(e => e.Seq).ToList());
        Assert.Equal([2], db.Entities.Where(e => e.Count < e.Plain).Select(e => e.Seq).ToList());
        Assert.Equal([1], db.Entities.Where(e => e.Count > e.Plain).Select(e => e.Seq).ToList());
    }

    // A long stored as an Int32 or a Decimal128, and a decimal and a double whose representation is the default one.
    [Fact]
    public void Other_types_of_number_are_computed_with()
    {
        var collection = Seed(SpanStorage.Int64Representation);
        using var db = CreateContext(collection, SpanStorage.Int64Representation);

        Assert.Equal(21, db.Entities.Sum(e => e.Total + 1));
        Assert.Equal([1], db.Entities.Where(e => e.Total / 2 == 2).Select(e => e.Seq).ToList());
        Assert.Equal(9_000_000_000_000_006, db.Entities.Sum(e => e.Units));
        Assert.Equal([3_000_000_000_000_001, 3_000_000_000_000_002, 3_000_000_000_000_003],
            db.Entities.OrderBy(e => -e.Units).Select(e => e.Units).ToList().Order());
        Assert.Equal([2], db.Entities.Where(e => e.Units % 3_000_000_000_000_000 == 2).Select(e => e.Seq).ToList());
        Assert.Equal(0.6m, db.Entities.Sum(e => e.Price));
        Assert.Equal([2, 3], db.Entities.Where(e => e.Price * 2 > 0.2m).OrderBy(e => e.Seq).Select(e => e.Seq).ToList());
        Assert.Equal(7.5, db.Entities.GroupBy(e => 1).Select(g => g.Sum(e => e.Weight)).Single());
        Assert.Equal([3], db.Entities.Where(e => e.Weight / 2 > 1.5).Select(e => e.Seq).ToList());
    }

#if !EF8
    // The value is computed as an int, and then stored as the property is.
    [Fact]
    public void ExecuteUpdate_computes_the_value_and_keeps_the_stored_type()
    {
        var collection = Seed(SpanStorage.Int64Representation);
        using var db = CreateContext(collection, SpanStorage.Int64Representation);

        Assert.Equal(3, db.Entities.ExecuteUpdate(s => s
            .SetProperty(e => e.Count, e => e.Count / 2)));

        var stored = Raw(collection).Find(FilterDefinition<BsonDocument>.Empty).SortBy(d => d["Seq"]).ToList();
        Assert.Equal([new BsonDouble(4), new BsonDouble(5), new BsonDouble(50)], stored.Select(d => d["Count"]));
    }
#endif

    private static IMongoCollection<BsonDocument> Raw(TestCollection<Job> collection)
        => collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);

    private TestCollection<Job> Seed(SpanStorage storage, params object[] names)
    {
        var collection = database.OpenCollection<Job>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(StoredNumberComputationTests), [.. names, storage]) + Guid.NewGuid().ToString("N")[..8]);
        using var db = CreateContext(collection, storage);
        db.Entities.AddRange(Jobs.Select(j => new Job
        {
            Seq = j.Seq, Group = j.Group, Length = j.Length, Pause = j.Pause, Count = j.Count, Plain = j.Plain, Total = j.Total,
            Units = 3_000_000_000_000_000 + j.Seq, Price = j.Seq * 0.1m, Weight = j.Seq * 1.25,
            Parts = j.Parts.Select(p => new Part { Size = p.Size }).ToList()
        }));
        db.SaveChanges();

        var first = Raw(collection).Find(d => d["Seq"] == 1).Single();
        Assert.Equal(new BsonInt64(TimeSpan.FromDays(2).Ticks), first["Length"]);
        Assert.Equal(new BsonDouble(9), first["Count"]);
        Assert.Equal(new BsonInt32(5), first["Total"]);
        return collection;
    }

    private static SingleEntityDbContext<Job> CreateContext(TestCollection<Job> collection, SpanStorage storage, List<string>? logs = null)
        => SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb =>
            {
                var job = mb.Entity<Job>();
                if (storage == SpanStorage.Int64Representation)
                {
                    job.Property(e => e.Length).HasBsonRepresentation(BsonType.Int64);
                    job.Property(e => e.Pause).HasBsonRepresentation(BsonType.Int64);
                }
                else
                {
                    job.Property(e => e.Length).HasConversion<long>();
                    job.Property(e => e.Pause).HasConversion<long?>();
                }

                job.Property(e => e.Count).HasBsonRepresentation(BsonType.Double);
                job.Property(e => e.Total).HasConversion<int>();
                job.Property(e => e.Units).HasBsonRepresentation(BsonType.Decimal128);
                job.Property(e => e.Price).HasBsonRepresentation(BsonType.Decimal128);
                job.Property(e => e.Weight).HasBsonRepresentation(BsonType.Double);
                job.OwnsMany(e => e.Parts, p => p.Property(x => x.Size).HasBsonRepresentation(BsonType.Double));
            },
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                if (logs != null)
                    b.LogTo(logs.Add).EnableSensitiveDataLogging();
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });
}
