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
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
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

    private class Address
    {
        public int Zip { get; set; }
        public int Scaled { get; set; }
        public char Initial { get; set; }
    }

    private class Kid
    {
        public int Scaled { get; set; }
    }

    private interface IRanked
    {
        int Scaled { get; }
    }

    private class Item : IRanked
    {
        public Address Shipping { get; set; } = null!;
        public Address Billing { get; set; } = null!;
        public List<Kid> Kids { get; set; } = [];
        public Kind? MaybeKindName { get; set; }
        public int? MaybeScaled { get; set; }
        public int? MaybeAsText { get; set; }
        public string Name { get; set; } = "";
        public string Title { get; set; } = "";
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
        item.Property(i => i.MaybeKindName).HasBsonRepresentation(BsonType.String);
        item.Property(i => i.MaybeAsText).HasBsonRepresentation(BsonType.String);
        item.Property(i => i.MaybeScaled).HasConversion(new ValueConverter<int, int>(v => v * 100, v => v / 100));
        // One CLR type, two mappings: only Shipping's Zip is text.
        item.ComplexProperty(i => i.Shipping, a =>
        {
            a.Property(x => x.Zip).Metadata.SetBsonRepresentation(BsonType.String, null, null);
            a.Property(x => x.Scaled).HasConversion(v => v * 100, v => v / 100);
        });
        item.ComplexProperty(i => i.Billing, a => a.Property(x => x.Scaled).HasConversion(v => v * 100, v => v / 100));
        item.OwnsMany(i => i.Kids, k => k.Property(x => x.Scaled).HasConversion(v => v * 100, v => v / 100));
    }

    private (SingleEntityDbContext<Item>, IMongoCollection<BsonDocument>) Seed(MongoQueryProvider mode)
    {
        var collection = database.NewCollection<Item>($"Copy{ObjectId.GenerateNewId()}");
        var db = SingleEntityDbContext.Create(
            collection, Configure, optionsBuilderAction: b => new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode));
        db.Add(new Item
        {
            Id = ObjectId.GenerateNewId(), Rank = 7, Wide = 3, AsText = 1, OtherAsText = 5, Converted = 9, Scaled = 4, Kind = Kind.Second,
            KindName = Kind.First, When = When.ToUniversalTime(), WhenText = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Shipping = new Address { Zip = 11, Scaled = 2, Initial = 'S' }, Billing = new Address { Zip = 12, Scaled = 3, Initial = 'B' },
            Kids = [new Kid { Scaled = 6 }], MaybeKindName = Kind.Second, MaybeScaled = 8, MaybeAsText = 13, Name = "n"
        });
        db.SaveChanges();
        return (db, collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName));
    }

    private static BsonDocument Stored(IMongoCollection<BsonDocument> raw)
        => raw.Find(FilterDefinition<BsonDocument>.Empty).Single();

    private static int Captured => 3;

    private static int CopyThroughInterface<T>(IQueryable<T> items) where T : class, IRanked
        => items.ExecuteUpdate(s => s.SetProperty(i => EF.Property<int>(i, "Rank"), i => i.Scaled));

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
            "Rank=Billing.Scaled" => items.ExecuteUpdate(s => s.SetProperty(i => i.Rank, i => i.Billing.Scaled)),
            "Rank=Kids.First" => items.ExecuteUpdate(s => s.SetProperty(i => i.Rank, i => i.Kids.Select(k => k.Scaled).First())),
            "Rank=Kids.ElementAt" => items.ExecuteUpdate(
                s => s.SetProperty(i => i.Rank, i => i.Kids.Select(k => k.Scaled).ElementAt(0))),
            "Rank=IRanked.Scaled" => CopyThroughInterface(items),
            "Title=Name+Initial" => items.ExecuteUpdate(s => s.SetProperty(i => i.Title, i => i.Name + i.Billing.Initial)),
            "AsText=?captured" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Rank > 0 ? Captured : i.AsText)),
            "AsText=?3:Other" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Rank > 0 ? 3 : i.OtherAsText)),
            "AsText=?Other:3" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Rank < 0 ? i.OtherAsText : 3)),
            "AsText=?3:4" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Rank > 0 ? 3 : 4)),
            "KindName=?Second" => items.ExecuteUpdate(
                s => s.SetProperty(i => i.KindName, i => i.Rank > 0 ? Kind.Second : i.KindName)),
            "MaybeAsText=?null" => items.ExecuteUpdate(
                s => s.SetProperty(i => i.MaybeAsText, i => i.Rank > 0 ? null : i.MaybeAsText)),
            "AsText=MaybeAsText??0" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.MaybeAsText ?? 0)),
            "AsText=Shipping.Zip" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Shipping.Zip)),
            "Rank=Billing.Zip" => items.ExecuteUpdate(s => s.SetProperty(i => i.Rank, i => i.Billing.Zip)),
            "AsText=?(?3:4):AsText" => items.ExecuteUpdate(
                s => s.SetProperty(i => i.AsText, i => i.Rank > 0 ? (i.Rank > 1 ? 3 : 4) : i.AsText)),
            "AsText=?AsText:(?3:4)" => items.ExecuteUpdate(
                s => s.SetProperty(i => i.AsText, i => i.Rank < 0 ? i.AsText : (i.Rank > 1 ? 3 : 4))),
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
    [InlineData(MongoQueryProvider.Native, "Rank=Billing.Scaled", "Rank")]
    [InlineData(MongoQueryProvider.Native, "Rank=Kids.First", "Rank")]
    [InlineData(MongoQueryProvider.Native, "Rank=Kids.ElementAt", "Rank")]
    [InlineData(MongoQueryProvider.Native, "Rank=IRanked.Scaled", "Rank")]
    [InlineData(MongoQueryProvider.Native, "Title=Name+Initial", "Title")]
    public void A_value_in_another_form_is_refused_and_nothing_is_written(MongoQueryProvider mode, string setter, string target)
    {
        var (db, raw) = Seed(mode);
        using (db)
        {
            var before = Stored(raw);

            var exception = Assert.ThrowsAny<InvalidOperationException>(() => Update(db.Entities, setter));

            // The refusal of text in another form speaks of the conversion, not of the target.
            var expected = target == "Title" ? "String concatenation with a Char value" : $"'(Item\\.)?{target}'";
            Assert.Matches(expected, exception.Message + exception.InnerException?.Message);
            Assert.Equal(before, Stored(raw));
        }
    }

    // A plain copy between two properties stored alike keeps the form, as does a number written into a number. A constant or a captured
    // value in a branch is written in the target's form.
    [Theory]
    [InlineData(MongoQueryProvider.Native, "AsText=?3:4", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=?3:4", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=OtherAsText", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=OtherAsText", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=EF.Property", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=EF.Property", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=?OtherAsText", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=?OtherAsText", "AsText", "\"5\"")]
    [InlineData(MongoQueryProvider.Native, "Wide=Rank", "Wide", "7")]
    [InlineData(MongoQueryProvider.NativeOnly, "Wide=Rank", "Wide", "7")]
    [InlineData(MongoQueryProvider.Native, "AsText=?captured", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=?captured", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=?(?3:4):AsText", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=?(?3:4):AsText", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=?AsText:(?3:4)", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=?AsText:(?3:4)", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=?3:Other", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=?3:Other", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=?Other:3", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=?Other:3", "AsText", "\"3\"")]
    [InlineData(MongoQueryProvider.Native, "KindName=?Second", "KindName", "\"Second\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "KindName=?Second", "KindName", "\"Second\"")]
    [InlineData(MongoQueryProvider.Native, "MaybeAsText=?null", "MaybeAsText", "null")]
    [InlineData(MongoQueryProvider.NativeOnly, "MaybeAsText=?null", "MaybeAsText", "null")]
    [InlineData(MongoQueryProvider.Native, "AsText=MaybeAsText??0", "AsText", "\"13\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=MaybeAsText??0", "AsText", "\"13\"")]
    [InlineData(MongoQueryProvider.Native, "AsText=Shipping.Zip", "AsText", "\"11\"")]
    [InlineData(MongoQueryProvider.NativeOnly, "AsText=Shipping.Zip", "AsText", "\"11\"")]
    [InlineData(MongoQueryProvider.Native, "Rank=Billing.Zip", "Rank", "12")]
    [InlineData(MongoQueryProvider.NativeOnly, "Rank=Billing.Zip", "Rank", "12")]
    public void A_value_in_the_targets_form_is_written(MongoQueryProvider mode, string setter, string target, string expected)
    {
        var (db, raw) = Seed(mode);
        using (db)
        {
            Assert.Equal(1, Update(db.Entities, setter));

            Assert.Equal(expected, Stored(raw)[target].ToJson());
        }
    }

    // The condition must be answered as over objects ("9" sorts after "10", and "5" after "10"), or the update refused.
    [Theory]
    [InlineData("OtherAsText>10", "\"1\"")]
    [InlineData("Converted>10", "\"1\"")]
    [InlineData("Scaled>100", "\"1\"")]
    [InlineData("OtherScaled==Scaled", "\"3\"")]
    [InlineData("KindName==First", "\"3\"")]
    [InlineData("MaybeAsText>2", "\"3\"")]
    public void A_condition_over_a_converted_property_is_right_or_refused(string condition, string expected)
    {
        var (db, raw) = Seed(MongoQueryProvider.Native);
        using (db)
        {
            var before = Stored(raw);
            var items = db.Entities;
            Exception? refusal = Record.Exception(() => _ = condition switch
            {
                "OtherAsText>10" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.OtherAsText > 10 ? 3 : i.AsText)),
                "Converted>10" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Converted > 10 ? 3 : i.AsText)),
                "Scaled>100" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.Scaled > 100 ? 3 : i.AsText)),
                "OtherScaled==Scaled" => items.ExecuteUpdate(
                    s => s.SetProperty(i => i.AsText, i => i.MaybeScaled == i.Scaled * 2 ? i.AsText : 3)),
                "KindName==First" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.KindName == Kind.First ? 3 : i.AsText)),
                "MaybeAsText>2" => items.ExecuteUpdate(s => s.SetProperty(i => i.AsText, i => i.MaybeAsText > 2 ? 3 : i.AsText)),
                _ => throw new ArgumentOutOfRangeException(nameof(condition))
            });

            if (refusal is null)
            {
                Assert.Equal(expected, Stored(raw)["AsText"].ToJson());
            }
            else
            {
                Assert.IsAssignableFrom<InvalidOperationException>(refusal);
                Assert.Equal(before, Stored(raw));
            }
        }
    }

    private class Owned
    {
        public int Zip { get; set; }
        public Kind Kind { get; set; }
    }

    private class Holder
    {
        public ObjectId Id { get; set; }
        public double Ratio { get; set; }
        public double RatioAsDecimal { get; set; }
        public decimal Price { get; set; }
        public decimal PriceAsDouble { get; set; }
        public int Zip { get; set; }
        public string Text { get; set; } = "";
        public Owned? Maybe { get; set; }
    }

    private static void ConfigureHolder(ModelBuilder modelBuilder)
    {
        var holder = modelBuilder.Entity<Holder>();
        holder.Property(h => h.RatioAsDecimal).HasBsonRepresentation(BsonType.Decimal128);
        holder.Property(h => h.PriceAsDouble).HasBsonRepresentation(BsonType.Double);
        holder.Property(h => h.Zip).HasBsonRepresentation(BsonType.String);
        holder.OwnsOne(h => h.Maybe, o =>
        {
            o.Property(x => x.Zip).HasBsonRepresentation(BsonType.String);
            o.Property(x => x.Kind).HasBsonRepresentation(BsonType.String);
        });
    }

    private static int UpdateHolder(IQueryable<Holder> holders, string setter)
        => setter switch
        {
            // The server computes a double, or a decimal, which is another number than the target's form of it.
            "RatioAsDecimal=Ratio" => holders.ExecuteUpdate(s => s.SetProperty(h => h.RatioAsDecimal, h => h.Ratio)),
            "RatioAsDecimal=Ratio*3" => holders.ExecuteUpdate(s => s.SetProperty(h => h.RatioAsDecimal, h => h.Ratio * 3)),
            "PriceAsDouble=Price" => holders.ExecuteUpdate(s => s.SetProperty(h => h.PriceAsDouble, h => h.Price)),
            // A document without the owned object would lose the target field.
            "Zip=Maybe.Zip" => holders.ExecuteUpdate(s => s.SetProperty(h => h.Zip, h => h.Maybe!.Zip)),
            "Text=Maybe.Kind.ToString" => holders.ExecuteUpdate(s => s.SetProperty(h => h.Text, h => h.Maybe!.Kind.ToString())),
            _ => throw new ArgumentOutOfRangeException(nameof(setter))
        };

    [Theory]
    [InlineData(MongoQueryProvider.Native, "RatioAsDecimal=Ratio")]
    [InlineData(MongoQueryProvider.NativeOnly, "RatioAsDecimal=Ratio")]
    [InlineData(MongoQueryProvider.NativeOnly, "RatioAsDecimal=Ratio*3")]
    [InlineData(MongoQueryProvider.NativeOnly, "PriceAsDouble=Price")]
    [InlineData(MongoQueryProvider.Native, "Zip=Maybe.Zip")]
    [InlineData(MongoQueryProvider.NativeOnly, "Zip=Maybe.Zip")]
    [InlineData(MongoQueryProvider.Native, "Text=Maybe.Kind.ToString")]
    [InlineData(MongoQueryProvider.NativeOnly, "Text=Maybe.Kind.ToString")]
    public void A_value_that_would_be_stored_wrongly_is_refused(MongoQueryProvider mode, string setter)
    {
        var collection = database.NewCollection<Holder>($"Holder{ObjectId.GenerateNewId()}");
        using var db = SingleEntityDbContext.Create(
            collection, ConfigureHolder,
            optionsBuilderAction: b => new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode));
        db.Add(new Holder { Ratio = 0.1, Price = 0.1m, Text = "t" });
        db.SaveChanges();
        var raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        var before = raw.Find(FilterDefinition<BsonDocument>.Empty).Single();

        Assert.ThrowsAny<InvalidOperationException>(() => UpdateHolder(db.Entities, setter));

        Assert.Equal(before, raw.Find(FilterDefinition<BsonDocument>.Empty).Single());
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
