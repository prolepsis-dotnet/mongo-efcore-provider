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
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Diagnostics;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Mapping;

/// <summary>
/// <c>AutoInclude(false)</c> on an owned navigation throws by default (#759). With the event turned off, such a model can still be used
/// to read.
/// </summary>
public class OwnedNavigationNotAutoIncludedTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Home? Home { get; set; }
        public List<Note> Notes { get; set; } = [];
    }

    private class Home
    {
        public string City { get; set; } = "";
        public Spot? Spot { get; set; }
    }

    private class Spot
    {
        public int X { get; set; }
    }

    private class Note
    {
        public string Text { get; set; } = "";
    }

    private static readonly BsonDocument Stored = BsonDocument.Parse(
        "{ _id: 1, Name: 'a', Home: { City: 'c', Spot: { X: 2 } }, Notes: [{ Text: 'n' }] }");

    private static void Configure(ModelBuilder mb)
        => mb.Entity<Customer>(b =>
        {
            b.OwnsOne(c => c.Home, h =>
            {
                h.OwnsOne(x => x.Spot);
                h.Navigation(x => x.Spot).AutoInclude(false);
            });
            b.OwnsMany(c => c.Notes);
            b.Navigation(c => c.Notes).AutoInclude(false);
        });

    private TestCollection<BsonDocument> Seed(string name)
    {
        var collection = database.NewCollection<BsonDocument>(name);
        collection.Insert(Stored.DeepClone().AsBsonDocument);
        return collection;
    }

    [Fact]
    public void Throws_by_default_and_the_document_is_unchanged()
    {
        var collection = Seed(nameof(Throws_by_default_and_the_document_is_unchanged));
        using var db = SingleEntityDbContext.Create<BsonDocument, Customer>(collection, Configure);

        var message = Assert.Throws<InvalidOperationException>(() => db.Entities.First()).Message;

        Assert.Contains("OwnedNavigationNotAutoIncluded", message);
        Assert.Equal(Stored, collection.Single());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Can_still_be_read_with_the_event_turned_off(bool tracked)
    {
        var collection = Seed(nameof(Can_still_be_read_with_the_event_turned_off) + tracked);
        using var db = SingleEntityDbContext.Create<BsonDocument, Customer>(
            collection, Configure,
            optionsBuilderAction: o => o.ConfigureWarnings(w => w.Ignore(MongoEventId.OwnedNavigationNotAutoIncluded)));
        var customers = tracked ? db.Entities.AsTracking() : db.Entities.AsNoTracking();

        var without = customers.Single();
        Assert.Equal("c", without.Home!.City);
        Assert.Null(without.Home.Spot);
        Assert.Empty(without.Notes);

        Assert.Equal(2, db.Entities.Select(c => c.Home!.Spot!.X).Single());

        db.ChangeTracker.Clear();
        var with = customers.Include(c => c.Home!.Spot).Include(c => c.Notes).Single();
        Assert.Equal(2, with.Home!.Spot!.X);
        Assert.Equal("n", Assert.Single(with.Notes).Text);
        Assert.Equal(Stored, collection.Single());
    }
}
