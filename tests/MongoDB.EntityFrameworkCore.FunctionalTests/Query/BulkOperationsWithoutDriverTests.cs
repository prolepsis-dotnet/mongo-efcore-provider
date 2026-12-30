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
/// ExecuteUpdate/ExecuteDelete are never handed to the driver's LINQ provider under Native and NativeOnly. The driver makes a string
/// concatenation with a null in it null, so it deleted documents that .NET keeps and stored null over values (#374).
/// </summary>
public class BulkOperationsWithoutDriverTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Item
    {
        public ObjectId _id { get; set; }
        public string Name { get; set; } = "";
        public string? Nickname { get; set; }
        public int? Rank { get; set; }
        public string? Label { get; set; }
    }

    public static TheoryData<MongoQueryProvider> NativeModes => new() { MongoQueryProvider.Native, MongoQueryProvider.NativeOnly };

    private SingleEntityDbContext<Item> Seed(MongoQueryProvider mode, out IMongoCollection<BsonDocument> raw)
    {
        var collection = database.NewCollection<Item>(values: [Guid.NewGuid().ToString("N")]);
        var db = SingleEntityDbContext.Create(collection, null, null, b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
        });
        db.Add(new Item { _id = ObjectId.GenerateNewId(), Name = "a b" });
        db.SaveChanges();
        raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        return db;
    }

    private static BsonDocument Stored(IMongoCollection<BsonDocument> raw)
        => raw.Find(FilterDefinition<BsonDocument>.Empty).Single();

    // Split with options has no native translation, so these used to be rendered by the driver as a whole.
    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_bulk_operation_without_a_native_translation_is_refused_and_writes_nothing(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);
        var items = db.Entities.Where(i => i.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0] == "a");
        var before = Stored(raw);

        // In .NET the null adds nothing, so this deletes nothing.
        Assert.ThrowsAny<InvalidOperationException>(() => items.Where(i => i.Name + i.Nickname != "a b").ExecuteDelete());
        Assert.ThrowsAny<InvalidOperationException>(
            () => items.ExecuteUpdate(s => s.SetProperty(i => i.Label, i => i.Name + i.Nickname)));
        Assert.ThrowsAny<InvalidOperationException>(
            () => items.ExecuteUpdate(s => s.SetProperty(i => i.Label, i => i.Name + i.Rank)));
        // Paged, so it takes the two-phase path.
        Assert.ThrowsAny<InvalidOperationException>(
            () => items.Where(i => i.Name + i.Nickname != "a b").OrderBy(i => i._id).Take(1).ExecuteDelete());

        Assert.Equal(before, Stored(raw));
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_null_in_a_concatenation_adds_nothing(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);

        db.Entities.ExecuteUpdate(s => s.SetProperty(i => i.Label, i => i.Name + i.Nickname));
        Assert.Equal("a b", Stored(raw)["Label"].AsString);

        db.Entities.ExecuteUpdate(s => s.SetProperty(i => i.Label, i => i.Name + i.Rank));
        Assert.Equal("a b", Stored(raw)["Label"].AsString);

        Assert.Equal(0, db.Entities.Where(i => i.Name + i.Nickname != "a b").ExecuteDelete());
        Assert.Equal(1, db.Entities.Where(i => i.Name + i.Nickname == "a b").ExecuteDelete());
    }
}

#endif
