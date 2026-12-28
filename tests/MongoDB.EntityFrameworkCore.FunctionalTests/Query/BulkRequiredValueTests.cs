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

#if !EF8

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A value that ExecuteUpdate computes on the server must not store a null in a required property, or remove it (#357). .NET
/// throws for such a value, and a relational database for its NOT NULL constraint.
/// </summary>
public class BulkRequiredValueTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Part
    {
        public string Title { get; set; } = "";
        public int Count { get; set; }
    }

    private class Row
    {
        public int _id { get; set; }
        public int Int { get; set; }
        public int? MaybeInt { get; set; }
        public string Text { get; set; } = "";
        public string? MaybeText { get; set; }
        public DateTime When { get; set; }
        public DateTime? MaybeWhen { get; set; }
        public Part? Optional { get; set; }
        public Part Required { get; set; } = new();
    }

    public static TheoryData<MongoQueryProvider> NativeModes => new() { MongoQueryProvider.Native, MongoQueryProvider.NativeOnly };

    private SingleEntityDbContext<Row> Seed(MongoQueryProvider mode, Row row, out IMongoCollection<BsonDocument> raw)
    {
        var collection = database.NewCollection<Row>(values: [Guid.NewGuid().ToString("N")]);
        var db = SingleEntityDbContext.Create(collection, null, null, b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
        });
        db.Add(row);
        db.SaveChanges();
        raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        return db;
    }

    private static BsonDocument Stored(IMongoCollection<BsonDocument> raw)
        => raw.Find(FilterDefinition<BsonDocument>.Empty).Single();

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_missing_value_for_a_required_property_fails_the_update(MongoQueryProvider mode)
    {
        using var db = Seed(mode, new Row { _id = 1, Int = 5, Text = "a" }, out var raw);
        var before = Stored(raw);

        AssertFails(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Int, r => r.MaybeInt!.Value)));
        AssertFails(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Int, r => r.MaybeInt!.Value + 1)));
        AssertFails(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Int, r => r.Int > 0 ? r.MaybeInt!.Value : 0)));
        AssertFails(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Int, r => r.Optional!.Count)));
        AssertFails(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Text, r => r.MaybeText!)));
        AssertFails(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Text, r => r.MaybeText!.Substring(0, 1))));
        AssertFails(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Text, r => r.Optional!.Title)));
        AssertFails(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.When, r => r.MaybeWhen!.Value)));
        AssertFails(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.When, r => r.MaybeWhen!.Value.AddDays(1))));

        Assert.Equal(before, Stored(raw));

        void AssertFails(Func<IQueryable<Row>, int> update)
        {
            var exception = Assert.ThrowsAny<MongoException>(() => update(db.Entities));
            Assert.Contains("required property", exception.Message);
        }
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_value_that_is_there_is_written(MongoQueryProvider mode)
    {
        var when = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var row = new Row
        {
            _id = 1, MaybeInt = 7, MaybeText = "bc", MaybeWhen = when, Optional = new Part { Title = "t", Count = 3 }
        };
        using var db = Seed(mode, row, out var raw);

        db.Entities.ExecuteUpdate(s => s
            .SetProperty(r => r.Int, r => r.MaybeInt!.Value + r.Optional!.Count)
            .SetProperty(r => r.Text, r => r.MaybeText!)
            .SetProperty(r => r.When, r => r.MaybeWhen!.Value));

        var stored = Stored(raw);
        Assert.Equal(new BsonInt32(10), stored["Int"]);
        Assert.Equal("bc", stored["Text"].AsString);
        Assert.Equal(when, stored["When"].ToUniversalTime());
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_missing_value_for_an_optional_property_is_written(MongoQueryProvider mode)
    {
        using var db = Seed(mode, new Row { _id = 1, MaybeInt = 7 }, out _);

        db.Entities.ExecuteUpdate(s => s.SetProperty(r => r.MaybeInt, r => (int?)r.Optional!.Count));

        Assert.Null(db.Entities.AsNoTracking().Single().MaybeInt);
    }
}

#endif
