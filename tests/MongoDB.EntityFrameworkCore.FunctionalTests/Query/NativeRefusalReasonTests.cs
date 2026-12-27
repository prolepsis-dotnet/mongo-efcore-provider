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

using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// What a refused query says: an <see cref="InvalidOperationException"/> with the query's shape and the reason, and none of the
/// values the query holds.
/// </summary>
public class NativeRefusalReasonTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Item
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
    }

    private class ItemContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>().ToCollection("RefusalReasonItems");
    }

    private ItemContext CreateContext()
        => new(new DbContextOptionsBuilder<ItemContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                b => b.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private string Refusal(Action<ItemContext> query)
    {
        using var db = CreateContext();
        var exception = Assert.ThrowsAny<InvalidOperationException>(() => query(db));

        Assert.Contains("could not be translated", exception.Message);
        Assert.Contains("not natively representable", exception.Message);
        return exception.Message;
    }

    [Fact]
    public void Predicate_refusal_names_the_operator_and_the_shape_without_its_values()
    {
        var captured = "captured-value";
        var message = Refusal(db => _ = db.Items.Where(x => x.Code.Normalize() == "literal-value" + captured).ToList());

        Assert.Contains("The predicate of 'Where'", message);
        Assert.Contains("Normalize()", message);
        Assert.DoesNotContain("literal-value", message);
        Assert.DoesNotContain("captured-value", message);
    }

    [Fact]
    public void Sort_key_refusal_names_the_operator_and_the_key()
    {
        var message = Refusal(db => _ = db.Items.OrderBy(x => x.Code.Normalize()).ToList());

        Assert.Contains("The key of 'OrderBy'", message);
        Assert.Contains("Normalize()", message);
    }

    [Fact]
    public void Reverse_of_an_unordered_query_says_that_it_needs_an_order()
        => Assert.Contains("'Reverse' needs an explicit order", Refusal(db => _ = db.Items.Reverse().ToList()));

    [Fact]
    public void Aggregate_refusal_names_the_aggregate()
        => Assert.Contains("'Sum'", Refusal(db => _ = db.Items.Sum(x => x.Code.Normalize().Length)));
}
