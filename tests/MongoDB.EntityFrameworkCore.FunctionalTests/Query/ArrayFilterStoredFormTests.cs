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

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Filters about a whole array whose stored form looks like something else: elements with a field that is named like a position (#744), and a property that a
/// converter stores as a list with a null in it (#745).
/// </summary>
public class ArrayFilterStoredFormTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public static TheoryData<string, int[]> Counts => new()
    {
        { "any", [1, 2, 4] }, { "none", [3, 5] }, { "> 0", [1, 2, 4] }, { "> 1", [2, 4] }, { ">= 2", [2, 4] }, { "< 2", [1, 3, 5] }, { "<= 1", [1, 3, 5] },
        { "== 1", [1] }, { "!= 1", [2, 3, 4, 5] }, { "== 0", [3, 5] }, { "not > 1", [1, 3, 5] }, { "> 2", [4] }
    };

    private static Expression<Func<Owner, bool>> Filter(string name)
        => name switch
        {
            "any" => x => x.Items.Any(),
            "none" => x => !x.Items.Any(),
            "> 0" => x => x.Items.Count > 0,
            "> 1" => x => x.Items.Count > 1,
            ">= 2" => x => x.Items.Count() >= 2,
            "< 2" => x => x.Items.Count < 2,
            "<= 1" => x => x.Items.Count <= 1,
            "== 1" => x => x.Items.Count == 1,
            "!= 1" => x => x.Items.Count != 1,
            "== 0" => x => x.Items.Count == 0,
            "not > 1" => x => !(x.Items.Count > 1),
            _ => x => x.Items.Count > 2
        };

    [Theory]
    [MemberData(nameof(Counts))]
    public void A_count_where_the_elements_have_numbered_fields(string filter, int[] expected)
    {
        foreach (var field in new[] { "0", "1", "2", "Value" })
        {
            using var db = CreateContext(SeedOwners(field), field);
            Assert.Equal(expected, Ids(db.Entities.Where(Filter(filter))));
            Assert.Equal(expected, Ids(db.Entities.Where(x => x.Id > 0).Where(Filter(filter))));
#if !EF8
            db.Entities.Where(Filter(filter)).ExecuteDelete();
            Assert.Equal(new[] { 1, 2, 3, 4, 5 }.Except(expected), Ids(db.Entities));
#endif
        }
    }

    [Fact]
    public void Other_elements_keep_the_form_that_can_use_an_index()
    {
        var messages = new List<string>();
        using var db = CreateContext(SeedOwners("Value"), "Value", messages.Add);

        _ = db.Entities.Where(x => x.Items.Count > 1).ToList();

        Assert.Contains("\"Items.1\" : { \"$exists\" : true }", messages.Single(m => m.Contains("aggregate([")));
    }

    [Fact]
    public void IsNullOrMissing_of_a_property_that_is_stored_as_a_list()
    {
        var collection = database.NewCollection<Tagged>(prefix: Guid.NewGuid().ToString("N"));
        collection.Raw.InsertMany(
        [
            BsonDocument.Parse("{ _id: 1, Tags: ['a', null] }"), BsonDocument.Parse("{ _id: 2, Tags: ['a'] }"), BsonDocument.Parse("{ _id: 3, Tags: null }"),
            BsonDocument.Parse("{ _id: 4 }"), BsonDocument.Parse("{ _id: 5, Tags: [] }")
        ]);
        using var db = SingleEntityDbContext.Create(
            collection, mb => mb.Entity<Tagged>().Property(x => x.Tags).HasConversion(v => v!.Items, v => new TagList(v)));

        Assert.Equal([3, 4], Ids(db.Entities.Where(x => Mql.IsNullOrMissing(x.Tags))));
        Assert.Equal([1, 2, 5], Ids(db.Entities.Where(x => !Mql.IsNullOrMissing(x.Tags))));
        Assert.Equal([3, 4], Ids(db.Entities.Where(x => x.Tags == null)));
        Assert.Equal([4], Ids(db.Entities.Where(x => Mql.IsMissing(x.Tags))));
#if !EF8
        db.Entities.Where(x => Mql.IsNullOrMissing(x.Tags)).ExecuteDelete();
        Assert.Equal([1, 2, 5], Ids(db.Entities));
#endif

        static List<int> Ids(IQueryable<Tagged> query)
            => query.Select(x => x.Id).AsEnumerable().Order().ToList();
    }

    private static List<int> Ids(IQueryable<Owner> query)
        => query.Select(x => x.Id).AsEnumerable().Order().ToList();

    // 5 has no array at all.
    private TestCollection<Owner> SeedOwners(string field)
    {
        var collection = database.NewCollection<Owner>(prefix: Guid.NewGuid().ToString("N"));
        collection.Raw.InsertMany(Enumerable.Range(1, 5).Select(id =>
        {
            var document = new BsonDocument("_id", id);
            if (id != 5)
                document["Items"] = new BsonArray(Enumerable.Range(0, id switch { 1 => 1, 2 => 2, 3 => 0, _ => 3 }).Select(i => new BsonDocument(field, i)));
            return document;
        }));
        return collection;
    }

    private static SingleEntityDbContext<Owner> CreateContext(TestCollection<Owner> collection, string field, Action<string>? log = null)
        => SingleEntityDbContext.Create(
            collection, mb => mb.Entity<Owner>().OwnsMany(x => x.Items, i => i.Property(x => x.Value).HasElementName(field)),
            optionsBuilderAction: b =>
            {
                if (log != null)
                    b.LogTo(log, [DbLoggerCategory.Database.Command.Name]).EnableSensitiveDataLogging();

                // The model differs by the name of the field, which the cache of models doesn't know.
                b.EnableServiceProviderCaching(false).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            });

    public class Owner
    {
        public int Id { get; set; }
        public List<Item> Items { get; set; } = [];
    }

    public class Item
    {
        public int Value { get; set; }
    }

    public class Tagged
    {
        public int Id { get; set; }
        public TagList? Tags { get; set; }
    }

    public class TagList(List<string?> items)
    {
        public List<string?> Items { get; } = items;
    }
}
