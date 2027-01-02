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
using MongoDB.Whippet;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Metadata;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Storage;

/// <summary>
/// A server without Atlas Search fails when it is only asked for its search indexes. An application that switched off the indexes its model has
/// must be able to use one (#364).
/// </summary>
public class SearchIndexOptOutTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Movie
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public float[] Plot { get; set; } = [];
    }

    private sealed class MovieContext(IMongoClient client, string databaseName, bool vectorIndex) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(client, databaseName)
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(w => w.Ignore(
                    Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Movie>(movie =>
            {
                if (vectorIndex)
                {
                    movie.HasIndex(m => m.Plot).IsVectorIndex(VectorSimilarity.Cosine, 2);
                }
                else
                {
                    movie.HasSearchIndex().IndexAsString("Title");
                }
            });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task EnsureCreated_does_not_ask_for_search_indexes_when_the_kind_in_the_model_is_switched_off(bool vectorIndex, bool async)
    {
        var settings = MongoClientSettings.FromConnectionString(database.TestServer.ConnectionString);
        var commands = CommandCaptureSpy.AttachTo(settings);
        using var client = new MongoClient(settings);
        var databaseName = TestDatabaseNamer.GetUniqueDatabaseName(nameof(SearchIndexOptOutTests));
        using var db = new MovieContext(client, databaseName, vectorIndex);
        var options = vectorIndex
            ? new MongoDatabaseCreationOptions(CreateMissingVectorIndexes: false, WaitForVectorIndexes: false)
            : new MongoDatabaseCreationOptions(CreateMissingSearchIndexes: false, WaitForSearchIndexes: false);
        try
        {
            Assert.True(async ? await db.Database.EnsureCreatedAsync(options) : db.Database.EnsureCreated(options));

            Assert.Contains("create", commands.CommandNames);
            Assert.DoesNotContain("aggregate", commands.CommandNames); // $listSearchIndexes
            Assert.DoesNotContain("createSearchIndexes", commands.CommandNames);
        }
        finally
        {
            client.DropDatabase(databaseName);
        }
    }
}
