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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>ToString()</c> of a number or a <see cref="Guid"/>, and <c>x.Name[0]</c> compared with a character, translated natively.
/// </summary>
public class NativeTextTranslationTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Item
    {
        public ObjectId _id { get; set; }
        public int Number { get; set; }
        public string? Name { get; set; }
        public string Out { get; set; } = "";
        public Guid Key { get; set; }
        public float Ratio { get; set; }
        public float? MaybeRatio { get; set; }
        public double Total { get; set; }
        public decimal Price { get; set; }
    }

    private class Box
    {
        public ObjectId _id { get; set; }
        public int Number { get; set; }
        public List<Tag> Tags { get; set; } = [];
    }

    private class Tag
    {
        public string Name { get; set; } = "";
    }

    private const string Key1 = "11111111-2222-3333-4444-555555555555";

    private SingleEntityDbContext<Item> Seed(out IMongoCollection<BsonDocument> raw, MongoQueryProvider mode = MongoQueryProvider.NativeOnly)
    {
        var collection = database.NewCollection<Item>(values: [Guid.NewGuid().ToString("N")]);
        var db = SingleEntityDbContext.Create(collection, null, null, b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
        });

        string?[] names = ["Apple", "apple", "Banana", "", null, ".hidden", "😀x"];
        for (var i = 0; i < names.Length; i++)
        {
            db.Add(new Item
            {
                _id = ObjectId.GenerateNewId(), Number = i + 1, Name = names[i],
                Key = i == 0 ? new Guid(Key1) : Guid.NewGuid(),
                Ratio = i == 0 ? 0.5f : 1.1f, MaybeRatio = i == 0 ? 0.5f : null,
                Total = i == 0 ? 2.5 : 1e20, Price = i == 0 ? 1.50m : 7m
            });
        }

        db.SaveChanges();
        raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        return db;
    }

    private static int[] Numbers(IQueryable<Item> query)
        => query.AsNoTracking().OrderBy(i => i.Number).Select(i => i.Number).ToArray();

    [Fact]
    public void Filter_on_the_text_of_a_number()
    {
        using var db = Seed(out _);

        Assert.Equal([1], Numbers(db.Entities.Where(i => i.Total.ToString() == "2.5")));
        Assert.Equal([1], Numbers(db.Entities.Where(i => i.Price.ToString() == "1.50")));
        Assert.Equal([1], Numbers(db.Entities.Where(i => i.Ratio.ToString() == "0.5")));
        // The server writes a float as the double it is stored as. Accepted: each database formats numbers its own way.
        Assert.Equal([2, 3, 4, 5, 6, 7], Numbers(db.Entities.Where(i => i.Ratio.ToString() == "1.100000023841858")));
        Assert.Equal([1], Numbers(db.Entities.Where(i => i.Name + i.Ratio == "Apple0.5")));
    }

    [Fact]
    public void Filter_on_the_text_of_a_Guid()
    {
        if (!database.TestServer.SupportsBinDataToStringConversion)
        {
            return;
        }

        using var db = Seed(out _);
        var captured = Key1;

        Assert.Equal([1], Numbers(db.Entities.Where(i => i.Key.ToString() == captured)));
        Assert.Equal([1], Numbers(db.Entities.Where(i => i.Key.ToString().StartsWith("11111111-"))));
    }

    [Fact]
    public void A_final_projection_still_gives_the_text_of_dotnet()
    {
        using var db = Seed(out _);

        var first = db.Entities.Where(i => i.Number == 2)
            .Select(i => new { Ratio = i.Ratio.ToString(), Total = i.Total.ToString() }).Single();

        Assert.Equal(1.1f.ToString(), first.Ratio);
        Assert.Equal(1e20.ToString(), first.Total);
    }

    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Filter_on_the_first_character(MongoQueryProvider mode)
    {
        using var db = Seed(out _, mode);

        Assert.Equal([1], Numbers(db.Entities.Where(i => i.Name![0] == 'A')));
        Assert.Equal([2], Numbers(db.Entities.Where(i => 'a' == i.Name![0])));
        Assert.Equal([6], Numbers(db.Entities.Where(i => i.Name![0] == '.')));

        var letter = 'B';
        Assert.Equal([3], Numbers(db.Entities.Where(i => i.Name![0] == letter)));
    }

    // Over objects an empty or null name throws, so it is in neither answer.
    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Filter_on_the_first_character_being_another(MongoQueryProvider mode)
    {
        using var db = Seed(out _, mode);
        var letter = 'A';

        Assert.Equal([2, 3, 6, 7], Numbers(db.Entities.Where(i => i.Name![0] != 'A')));
        Assert.Equal([2, 3, 6, 7], Numbers(db.Entities.Where(i => i.Name![0] != letter)));
        Assert.Equal([2, 3, 6, 7], Numbers(db.Entities.Where(i => !(i.Name![0] == 'A'))));
        Assert.Equal([1], Numbers(db.Entities.Where(i => !(i.Name![0] != letter))));
    }

    // The empty name (number 4) throws over objects unless the other side of the && has already answered for it.
    [Fact]
    public void Filter_on_the_first_character_under_a_compound_negation()
    {
        using var db = Seed(out _);

        Assert.Equal(
            [1, 3, 6, 7], Numbers(db.Entities.Where(i => i.Name != null && !(i.Number > 1 && i.Name[0] == 'a'))));
        Assert.Equal(
            [1, 2, 3, 4, 6, 7], Numbers(db.Entities.Where(i => i.Name != null && !(i.Number > 4 && i.Name[0] == 'a'))));
    }

    // The server would answer false for an empty name, which .NET throws on.
    [Fact]
    public void A_final_projection_tests_the_first_character_on_the_client()
    {
        using var db = Seed(out _);

        Assert.True(db.Entities.Where(i => i.Number == 1).Select(i => i.Name![0] == 'A').Single());
        Assert.True(db.Entities.Where(i => i.Number == 1).Select(i => new { A = i.Name![0] != 'B' }).Single().A);
        Assert.ThrowsAny<Exception>(() => db.Entities.Where(i => i.Number == 4).Select(i => i.Name![0] == 'A').Single());
        Assert.ThrowsAny<Exception>(() => db.Entities.Where(i => i.Number == 4).Select(i => new { A = i.Name![0] != 'A' }).Single());
    }

    // Inside an array of the document, as in a filter over its items.
    [Fact]
    public void Filter_on_the_first_character_of_an_item()
    {
        var collection = database.NewCollection<Box>(values: [Guid.NewGuid().ToString("N")]);
        using var db = SingleEntityDbContext.Create(collection, mb => mb.Entity<Box>().OwnsMany(b => b.Tags), null, b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
        });
        db.Add(new Box { _id = ObjectId.GenerateNewId(), Number = 1, Tags = [new Tag { Name = "apple" }] });
        db.Add(new Box { _id = ObjectId.GenerateNewId(), Number = 2, Tags = [new Tag { Name = "pear" }, new Tag { Name = "" }] });
        db.SaveChanges();

        int[] Numbers(IQueryable<Box> query)
            => query.AsNoTracking().OrderBy(b => b.Number).ToList().Select(b => b.Number).ToArray();

        Assert.Equal([1], Numbers(db.Entities.Where(b => b.Tags.Any(t => t.Name[0] == 'a'))));
        Assert.Equal([2], Numbers(db.Entities.Where(b => b.Tags.Any(t => t.Name[0] != 'a'))));
    }

    // In a final Select the client computes the text; anywhere the server has to, it is the server's.
    [Fact]
    public void Text_of_a_number_after_a_projection()
    {
        using var db = Seed(out _);

        Assert.Equal([1], db.Entities.Select(i => new { i.Number, Text = i.Ratio.ToString() })
            .Where(x => x.Text == "0.5").Select(x => x.Number).ToArray());
        // The Select was bound to run on the client, for a final Select, so nothing can be made of its text on the server.
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Select(i => i.Ratio.ToString()).Distinct().ToArray());
        Assert.Equal(["0.5", "1.100000023841858"],
            db.Entities.GroupBy(i => i.Ratio).Select(g => g.Key.ToString()).ToArray().Order().ToArray());
        Assert.Equal(1, db.Entities.OrderBy(i => i.Ratio.ToString()).ThenBy(i => i.Number).Select(i => i.Number).First());
    }

    // A half of a surrogate pair is not a character the server can be asked about.
    [Fact]
    public void Filter_refuses_a_surrogate_as_the_first_character()
    {
        using var db = Seed(out _);
        var high = '\ud83d';

        Assert.ThrowsAny<InvalidOperationException>(() => Numbers(db.Entities.Where(i => i.Name![0] == '\ud83d')));
        Assert.ThrowsAny<InvalidOperationException>(() => Numbers(db.Entities.Where(i => i.Name![0] == high)));
    }

#if !EF8
    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Update_writes_the_text_of_a_number(MongoQueryProvider mode)
    {
        using var db = Seed(out var raw, mode);

        string Out()
            => raw.Find(Builders<BsonDocument>.Filter.Eq("Number", 1)).Single()["Out"].AsString;

        var first = db.Entities.Where(i => i.Number == 1);

        first.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Total.ToString()));
        Assert.Equal("2.5", Out());
        first.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Price.ToString()));
        Assert.Equal("1.50", Out());
        first.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Ratio.ToString()));
        Assert.Equal("0.5", Out());
        first.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Name + i.Ratio));
        Assert.Equal("Apple0.5", Out());

        // A null number adds nothing, as in .NET.
        db.Entities.Where(i => i.Number == 2).ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Name + i.MaybeRatio));
        Assert.Equal("apple", raw.Find(Builders<BsonDocument>.Filter.Eq("Number", 2)).Single()["Out"].AsString);
    }

    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Update_writes_the_text_of_a_Guid(MongoQueryProvider mode)
    {
        if (!database.TestServer.SupportsBinDataToStringConversion)
        {
            return;
        }

        using var db = Seed(out var raw, mode);

        db.Entities.Where(i => i.Number == 1).ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Key.ToString()));

        Assert.Equal(Key1, raw.Find(Builders<BsonDocument>.Filter.Eq("Number", 1)).Single()["Out"].AsString);
    }

    [Fact]
    public void Delete_matches_the_text_of_a_float()
    {
        using var db = Seed(out _);

        Assert.Equal(1, db.Entities.Where(i => i.Ratio.ToString() == "0.5").ExecuteDelete());
    }

    // The server has no .NET format strings, and a nullable null would be written where .NET gives an empty string.
    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Update_refuses_a_format_and_a_nullable(MongoQueryProvider mode)
    {
        using var db = Seed(out var raw, mode);

        Expression<Func<IQueryable<Item>, int>>[] updates =
        [
            q => q.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Ratio.ToString("F2"))),
            q => q.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Total.ToString("F2"))),
            q => q.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Price.ToString("F2"))),
            q => q.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Number.ToString("D5"))),
            q => q.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Key.ToString("N"))),
            q => q.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.MaybeRatio.ToString()))
        ];

        foreach (var update in updates)
        {
            Assert.ThrowsAny<InvalidOperationException>(() => update.Compile()(db.Entities));
        }

        Assert.All(raw.Find(FilterDefinition<BsonDocument>.Empty).ToList(), d => Assert.Equal("", d["Out"].AsString));
    }

    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Delete_matches_the_first_character(MongoQueryProvider mode)
    {
        using var db = Seed(out _, mode);

        Assert.Equal(1, db.Entities.Where(i => i.Name![0] == 'A').ExecuteDelete());
        Assert.Equal(4, db.Entities.Where(i => i.Name![0] != 'A').ExecuteDelete());
        Assert.Equal([4, 5], Numbers(db.Entities));
    }
#endif
}
