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

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

[XUnitCollection("QueryTests")]
public class NativeGroupByStoredValueTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Row
    {
        public int Id { get; set; }
        public string K { get; set; } = "";
        public string? City { get; set; }
    }

    // C# has a missing element as null, and counts it once with the explicit nulls.
    [Fact]
    public void Distinct_count_of_a_group_counts_a_missing_value_as_null()
    {
        using var db = Create(nameof(Distinct_count_of_a_group_counts_a_missing_value_as_null));

        Assert.Equal(
            ["a:2:1", "b:2:1", "c:1:0"],
            db.Entities.GroupBy(r => r.K)
                .Select(g => new
                {
                    g.Key,
                    All = g.Select(r => r.City).Distinct().Count(),
                    Some = g.Where(r => r.City != null).Select(r => r.City).Distinct().Count()
                })
                .AsEnumerable().Select(x => $"{x.Key}:{x.All}:{x.Some}").OrderBy(x => x).ToList());
    }

    // A list is equal only to itself in C#, so these keep every row, where the server would deduplicate by the values.
    [Fact]
    public void Deduplicating_set_operations_over_grouped_lists_are_refused()
    {
        using var db = Create(nameof(Deduplicating_set_operations_over_grouped_lists_are_refused));
        var grouped = db.Entities.GroupBy(r => r.K).Select(g => new { g.Key, L = g.Select(r => r.City).ToList() });

        Assert.Throws<NativeTranslationNotSupportedException>(() => grouped.Union(grouped).ToList());
        Assert.ThrowsAny<InvalidOperationException>(() => grouped.Intersect(grouped).ToList());
        Assert.ThrowsAny<InvalidOperationException>(() => grouped.Except(grouped).ToList());
        Assert.Equal(6, grouped.Concat(grouped).ToList().Count);
    }

    private SingleEntityDbContext<Row> Create(string name)
    {
        var raw = database.MongoDatabase.GetCollection<BsonDocument>(name);
        raw.InsertMany(
        [
            new BsonDocument { { "_id", 1 }, { "K", "a" }, { "City", "x" } },
            new BsonDocument { { "_id", 2 }, { "K", "a" } },
            new BsonDocument { { "_id", 3 }, { "K", "b" }, { "City", "y" } },
            new BsonDocument { { "_id", 4 }, { "K", "b" }, { "City", BsonNull.Value } },
            new BsonDocument { { "_id", 5 }, { "K", "b" } },
            new BsonDocument { { "_id", 6 }, { "K", "c" } }
        ]);

        return SingleEntityDbContext.Create(
            database.OpenCollection<Row>(name),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });
    }
}
