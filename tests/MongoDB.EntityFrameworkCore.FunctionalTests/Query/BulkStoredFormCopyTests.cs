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
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

// A bulk update that computes a value from the document writes it as the server holds it. Where the target property is stored in another
// form (a number or an enum stored as text), it must be written in that form or not at all.
public class BulkStoredFormCopyTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Kind
    {
        First,
        Second
    }

    private class Item
    {
        public ObjectId Id { get; set; }
        public int Rank { get; set; }
        public long Wide { get; set; }
        public int AsText { get; set; }
        public int OtherAsText { get; set; }
        public int Converted { get; set; }
        public int Scaled { get; set; }
        public Kind Kind { get; set; }
        public Kind KindName { get; set; }
        public DateTime When { get; set; }
        public DateTime WhenText { get; set; }
    }

    private static readonly BsonDateTime When = new(new DateTime(2024, 3, 15, 13, 45, 30, DateTimeKind.Utc));

    private static void Configure(ModelBuilder modelBuilder)
    {
        var item = modelBuilder.Entity<Item>();
        item.Property(i => i.AsText).HasBsonRepresentation(BsonType.String);
        item.Property(i => i.OtherAsText).HasBsonRepresentation(BsonType.String);
        item.Property(i => i.Converted).HasConversion<string>();
        item.Property(i => i.Scaled).HasConversion(v => v * 100, v => v / 100);
        item.Property(i => i.KindName).HasBsonRepresentation(BsonType.String);
        item.Property(i => i.WhenText).HasBsonRepresentation(BsonType.String);
        item.Property(i => i.Wide).HasBsonRepresentation(BsonType.Int32);
    }

    private (SingleEntityDbContext<Item>, IMongoCollection<BsonDocument>) Seed(MongoQueryProvider mode)
    {
        var collection = database.NewCollection<Item>($"Copy{ObjectId.GenerateNewId()}");
        var db = SingleEntityDbContext.Create(
            collection, Configure, optionsBuilderAction: b => new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode));
        db.Add(new Item
        {
            Id = ObjectId.GenerateNewId(), Rank = 7, Wide = 3, AsText = 1, OtherAsText = 5, Converted = 9, Scaled = 4, Kind = Kind.Second,
            KindName = Kind.First, When = When.ToUniversalTime(), WhenText = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        });
        db.SaveChanges();
        return (db, collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName));
    }

    private static BsonDocument Stored(IMongoCollection<BsonDocument> raw)
        => raw.Find(FilterDefinition<BsonDocument>.Empty).Single();

    private static int Update(IQueryable<Item> items, string setter)
        => setter switch
        {
            "AsText=Rank" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Rank)),
            "AsText=Rank+1" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Rank + 1)),
            "AsText=OtherAsText+1" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.OtherAsText + 1)),
            "KindName=Kind" => items.ExecuteUpdate(s => s.SetProperty(i => i.KindName, i => i.Kind)),
            "WhenText=When" => items.ExecuteUpdate(s => s.SetProperty(i => i.WhenText, i => i.When)),
            "AsText=OtherAsText" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.OtherAsText)),
            "AsText=EF.Property" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => EF.Property<int>(i, "OtherAsText"))),
            "Rank=AsText" => items.ExecuteUpdate(s => s.SetProperty(i => i.Rank, i => i.AsText)),
            "Rank=Converted" => items.ExecuteUpdate(s => s.SetProperty(i => i.Rank, i => i.Converted)),
            "Kind=KindName" => items.ExecuteUpdate(s => s.SetProperty(i => i.Kind, i => i.KindName)),
            "When=WhenText" => items.ExecuteUpdate(s => s.SetProperty(i => i.When, i => i.WhenText)),
            "Wide=Rank" => items.ExecuteUpdate(s => s.SetProperty(i => i.Wide, i => i.Rank)),
            "Kind=?KindName" => items.ExecuteUpdate(s => s.SetProperty(i => i.Kind, i => i.Rank > 0 ? i.KindName : i.Kind)),
            "AsText=?OtherAsText" => items.ExecuteUpdate(
                s => s.SetProperty(i => i.AsText, i => i.Rank > 0 ? i.OtherAsText : i.AsText)),
            "AsText=?Rank" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Rank > 0 ? i.Rank : i.AsText)),
            "Rank=Scaled" => items.ExecuteUpdate(s => s.SetProperty(i => i.Rank, i => i.Scaled)),
            "Rank=?Scaled" => items.ExecuteUpdate(s => s.SetProperty(i => i.Rank, i => i.Rank > 0 ? i.Scaled : i.Rank)),
            "AsText=Scaled" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Scaled)),
            _ => throw new ArgumentOutOfRangeException(nameof(setter))
        };

    // Each value is one that the server computes in another form than the target stores.
    [Theory]
    [InlineData(MongoQueryProvider.Native, "AsText=Rank", "AsText")]
    [InlineData(MongoQueryProvider.Native, "AsText=Rank+1", "AsText")]
    [InlineData(MongoQueryProvider.Native, "AsText=OtherAsText+1", "AsText")]
    [InlineData(MongoQueryProvider.Native, "KindName=Kind", "KindName")]
    [InlineData(MongoQueryProvider.Native, "WhenText=When", "WhenText")]
    [InlineData(MongoQueryProvider.Native, "AsText=?Rank", "AsText")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=Rank", "AsText")]
    [InlineData(MongoQueryProvider.NativeOnly, "KindName=Kind", "KindName")]
    [InlineData(MongoQueryProvider.Native, "Kind=KindName", "Kind")]
    [InlineData(MongoQueryProvider.NativeOnly, "Kind=KindName", "Kind")]
    [InlineData(MongoQueryProvider.Native, "Kind=?KindName", "Kind")]
    [InlineData(MongoQueryProvider.NativeOnly, "Kind=?KindName", "Kind")]
    [InlineData(MongoQueryProvider.Native, "When=WhenText", "When")]
    [InlineData(MongoQueryProvider.NativeOnly, "When=WhenText", "When")]
    [InlineData(MongoQueryProvider.Native, "Rank=Scaled", "Rank")]
    [InlineData(MongoQueryProvider.NativeOnly, "Rank=Scaled", "Rank")]
    [InlineData(MongoQueryProvider.Native, "Rank=?Scaled", "Rank")]
    [InlineData(MongoQueryProvider.NativeOnly, "Rank=?Scaled", "Rank")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=Scaled", "AsText")]
    public void A_value_in_another_form_is_refused_and_nothing_is_written(MongoQueryProvider mode, string setter, string target)
    {
        var (db, raw) = Seed(mode);
        using (db)
        {
            var before = Stored(raw);

            var exception = Assert.ThrowsAny<InvalidOperationException>(() => Update(db.Entities, setter));

            Assert.Matches($"'(Item\\.)?{target}'", exception.Message + exception.InnerException?.Message);
            Assert.Equal(before, Stored(raw));
        }
    }

    // A plain copy between two properties stored alike keeps the form, as does a number written into a number.
    [Theory]
    [InlineData(MongoQueryProvider.Native, "AsText=OtherAsText", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=OtherAsText", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=EF.Property", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=EF.Property", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=?OtherAsText", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.Native, "Wide=Rank", "Wide", "7")]
    public void A_value_in_the_targets_form_is_written(MongoQueryProvider mode, string setter, string target, string expected)
    {
        var (db, raw) = Seed(mode);
        using (db)
        {
            Assert.Equal(1, Update(db.Entities, setter));

            Assert.Equal(expected, Stored(raw)[target].ToJson());
        }
    }

    // The other way round: a number stored as text is converted on the server.
    [Theory]
    [InlineData(MongoQueryProvider.Native, "Rank=AsText", "1")]
    [InlineData(MongoQueryProvider.NativeOnly, "Rank=AsText", "1")]
    [InlineData(MongoQueryProvider.Native, "Rank=Converted", "9")]
    [InlineData(MongoQueryProvider.NativeOnly, "Rank=Converted", "9")]
    public void A_number_stored_as_text_is_written_as_a_number(MongoQueryProvider mode, string setter, string expected)
    {
        var (db, raw) = Seed(mode);
        using (db)
        {
            Assert.Equal(1, Update(db.Entities, setter));

            Assert.Equal(expected, Stored(raw)["Rank"].ToJson());
        }
    }
}

#endif
