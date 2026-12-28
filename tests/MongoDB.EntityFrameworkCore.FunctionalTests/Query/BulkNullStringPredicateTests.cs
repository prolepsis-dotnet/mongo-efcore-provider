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

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// ExecuteUpdate/ExecuteDelete change the documents that the same Where returns. The driver-LINQ bulk filter once rewrote a call on a
/// null string as a projection does, so it deleted documents that the query didn't return (#367).
/// </summary>
public class BulkNullStringPredicateTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class User
    {
        public int _id { get; set; }
        public string? Nick { get; set; }
        public bool Marked { get; set; }
    }

    private static readonly Dictionary<string, Expression<Func<User, bool>>> Predicates = new()
    {
        ["upper"] = u => u.Nick!.ToUpper() + "!" != "!",
        ["lower"] = u => u.Nick!.ToLower() + "!" != "!",
        ["coalesce"] = u => (u.Nick!.ToUpper() ?? "?") == "?",
        ["substring"] = u => u.Nick!.Substring(0, 0) != ""
    };

    private SingleEntityDbContext<User> Seed(MongoQueryProvider mode, out IMongoCollection<BsonDocument> raw)
    {
        var collection = database.NewCollection<User>(values: [Guid.NewGuid().ToString("N")]);
        var db = SingleEntityDbContext.Create(collection, null, null, b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
        });
        db.AddRange(new User { _id = 1, Nick = "ann" }, new User { _id = 2, Nick = "" }, new User { _id = 3, Nick = null });
        db.SaveChanges();
        raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        return db;
    }

    private static int[] Ids(IMongoCollection<BsonDocument> raw, bool? marked = null)
        => raw.Find(marked is { } m ? new BsonDocument("Marked", m) : new BsonDocument())
            .ToList().Select(d => d["_id"].AsInt32).Order().ToArray();

    // Only the driver can run "upper", "lower" and "coalesce" in bulk. "substring" also has a native translation, which reads a null
    // string as null, so null != "" matches.
    [Theory]
    [InlineData("upper", MongoQueryProvider.DriverLinq, new[] { 1 })]
    [InlineData("lower", MongoQueryProvider.DriverLinq, new[] { 1 })]
    [InlineData("coalesce", MongoQueryProvider.DriverLinq, new int[0])]
    [InlineData("substring", MongoQueryProvider.DriverLinq, new int[0])]
    [InlineData("substring", MongoQueryProvider.Native, new[] { 3 })]
    [InlineData("substring", MongoQueryProvider.NativeOnly, new[] { 3 })]
    public void A_bulk_operation_changes_the_documents_that_Where_returns(string name, MongoQueryProvider mode, int[] expected)
    {
        var predicate = Predicates[name];

        using (var db = Seed(mode, out var raw))
        {
            Assert.Equal(expected, db.Entities.Where(predicate).AsNoTracking().ToList().Select(u => u._id).Order());
            Assert.Equal(expected.Length, db.Entities.Where(predicate).ExecuteUpdate(s => s.SetProperty(u => u.Marked, true)));
            Assert.Equal(expected, Ids(raw, marked: true));
        }

        using (var db = Seed(mode, out var raw))
        {
            Assert.Equal(expected.Length, db.Entities.Where(predicate).ExecuteDelete());
            Assert.Equal(new[] { 1, 2, 3 }.Except(expected), Ids(raw));
        }
    }

    [Theory]
    [InlineData("upper", MongoQueryProvider.Native)]
    [InlineData("lower", MongoQueryProvider.Native)]
    [InlineData("coalesce", MongoQueryProvider.Native)]
    [InlineData("upper", MongoQueryProvider.NativeOnly)]
    [InlineData("lower", MongoQueryProvider.NativeOnly)]
    [InlineData("coalesce", MongoQueryProvider.NativeOnly)]
    public void A_bulk_operation_without_a_native_translation_writes_nothing(string name, MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);
        var users = db.Entities.Where(Predicates[name]);

        Assert.ThrowsAny<InvalidOperationException>(() => users.ExecuteUpdate(s => s.SetProperty(u => u.Marked, true)));
        Assert.ThrowsAny<InvalidOperationException>(() => users.ExecuteDelete());

        Assert.Empty(Ids(raw, marked: true));
        Assert.Equal(new[] { 1, 2, 3 }, Ids(raw));
    }
}

#endif
