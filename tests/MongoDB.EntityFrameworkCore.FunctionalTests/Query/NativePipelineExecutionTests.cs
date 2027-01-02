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

using System.Collections.Generic;
using System.Collections.ObjectModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.Bson;
using MongoDB.Whippet;
using MongoDB.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Storage;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

public class NativePipelineExecutionTests(TemporaryDatabaseFixture database)
    : IClassFixture<TemporaryDatabaseFixture>
{
    private class Customer
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = "";
        public int Score { get; set; }
    }

    [Fact]
    public void NativePipeline_match_stage_returns_correct_BsonDocuments()
    {
        var collection = database.NewCollection<Customer>();
        collection.Seed([
            new Customer { Id = ObjectId.GenerateNewId(), Name = "Alice", Score = 10 },
            new Customer { Id = ObjectId.GenerateNewId(), Name = "Bob",   Score = 20 },
            new Customer { Id = ObjectId.GenerateNewId(), Name = "Carol", Score = 30 },
        ]);

        using var db = SingleEntityDbContext.Create(collection);

        var clientWrapper = db.GetService<IMongoClientWrapper>();
        var collectionNamespace = collection.CollectionNamespace;

        var nativePipeline = new[] { BsonDocument.Parse("{ $match: { Score: { $gt: 15 } } }") };

        var executableQuery = new MongoExecutableQuery(
            ResultCardinality.Enumerable,
            collectionNamespace,
            new ReadOnlyDictionary<string, object>(new Dictionary<string, object>()))
        {
            NativePipeline = nativePipeline,
            Streaming = false,
        };

        var results = clientWrapper.Execute<BsonDocument>(executableQuery, out _).ToList();

        Assert.Equal(2, results.Count);
        Assert.All(results, doc => Assert.True(doc["Score"].AsInt32 > 15));
        Assert.Contains(results, doc => doc["Name"].AsString == "Bob");
        Assert.Contains(results, doc => doc["Name"].AsString == "Carol");
    }
}
