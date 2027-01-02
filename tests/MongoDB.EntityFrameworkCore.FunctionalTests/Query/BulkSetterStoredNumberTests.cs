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
using MongoDB.EntityFrameworkCore.FunctionalTests.ComplexTypes;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A whole number that <c>ExecuteUpdate</c> writes into a <c>double</c> or <c>decimal</c> property is stored as SaveChanges stores it (#689).
/// </summary>
public class BulkSetterStoredNumberTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Inner
    {
        public double Ratio { get; set; }
        public decimal Price { get; set; }
        public int Count { get; set; }
    }

    private class Row
    {
        public int Id { get; set; }
        public double Ratio { get; set; }
        public double? MaybeRatio { get; set; }
        public decimal Price { get; set; }
        public decimal? MaybePrice { get; set; }
        public double ConvertedRatio { get; set; }
        public double RatioAsDecimal { get; set; }
        public double RatioAsDouble { get; set; }
        public long Big { get; set; }
        public int Count { get; set; }
        public int? MaybeCount { get; set; }
        public long? MaybeBig { get; set; }
        public short Small { get; set; }
        public byte Tiny { get; set; }
        public uint Unsigned { get; set; }
        public float Single { get; set; }
        public bool Flag { get; set; }
        public List<int> Counts { get; set; } = [];
        public Inner In { get; set; } = new();
    }

    private static void Configure(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Row>(b =>
        {
            b.Property(r => r.ConvertedRatio).HasConversion(v => v * 2, v => v / 2);
            b.Property(r => r.RatioAsDecimal).HasBsonRepresentation(BsonType.Decimal128);
            b.Property(r => r.RatioAsDouble).HasBsonRepresentation(BsonType.Double);
            b.ComplexProperty(r => r.In);
        });

    // A double can't hold the first number.
    private static Row[] Rows()
        =>
        [
            NewRow(1, 9007199254740993, 10, null),
            NewRow(2, 5, 10, 7),
            NewRow(3, 6, 11, 8)
        ];

    private static Row NewRow(int id, long big, int count, int? maybe)
        => new()
        {
            Id = id, Ratio = 0.5, MaybeRatio = 0.5, Price = 1.5m, MaybePrice = 1.5m, ConvertedRatio = 0.5, RatioAsDecimal = 0.5,
            RatioAsDouble = 0.5, Big = big, Count = count, MaybeCount = maybe, MaybeBig = maybe, Small = 3, Tiny = 4, Unsigned = 5,
            Single = 0.25f, Flag = id == 1, Counts = [id, 20], In = new Inner { Ratio = 0.5, Price = 1.5m, Count = count }
        };

    private SingleEntityDbContext<Row> Seed(out IMongoCollection<BsonDocument> raw, CommandCapture? capture = null)
    {
        var collection = database.NewCollection<Row>(values: [Guid.NewGuid().ToString("N")]);
        using (var seed = SingleEntityDbContext.Create(collection, Configure))
        {
            seed.AddRange(Rows());
            seed.SaveChanges();
        }

        raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        return SingleEntityDbContext.Create(capture?.Collection(collection) ?? collection, Configure);
    }

    private static List<BsonValue?> Stored(IMongoCollection<BsonDocument> raw, string path)
        => raw.Find(new BsonDocument()).ToList().OrderBy(d => d["_id"])
            .Select(d => path.Split('.').Aggregate<string, BsonValue?>(d, (value, name) => value?.AsBsonDocument.GetValue(name, null))).ToList();

    private static BsonValue ToBson(object? value)
        => value switch
        {
            null => BsonNull.Value,
            double d => new BsonDouble(d),
            decimal d => new BsonDecimal128(d),
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        };

    // The stored value and its type are those of the value that C# computes, and the provider reads that value.
    private void Check<T>(string path, Func<IQueryable<Row>, int> update, Func<Row, T> value, Func<Row, T> read)
    {
        using var db = Seed(out var raw);

        Assert.Equal(3, update(db.Entities));

        var expected = Rows().Select(value).ToList();
        Assert.Equal(expected.Select(v => ToBson(v)), Stored(raw, path));
        Assert.Equal(expected.Select(v => ToBson(v).BsonType), Stored(raw, path).Select(v => v!.BsonType));
        Assert.Equal(expected, db.Entities.AsNoTracking().OrderBy(r => r.Id).AsEnumerable().Select(read));
    }

    private void CheckRatio(Func<IQueryable<Row>, int> update, Func<Row, double> value)
        => Check("Ratio", update, value, r => r.Ratio);

    private void CheckPrice(Func<IQueryable<Row>, int> update, Func<Row, decimal> value)
        => Check("Price", update, value, r => r.Price);

    [Fact]
    public void A_whole_number_is_stored_as_a_double()
    {
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Big)), r => r.Big);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Count)), r => r.Count);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Big + 1)), r => r.Big + 1);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => -r.Count)), r => -r.Count);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Count / 4)), r => r.Count / 4);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Small)), r => r.Small);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Tiny)), r => r.Tiny);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Unsigned)), r => r.Unsigned);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Counts.Count)), r => r.Counts.Count);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Counts.Sum())), r => r.Counts.Sum());
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.In.Count)), r => r.In.Count);
        Check("RatioAsDouble", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.RatioAsDouble, r => r.Big)), r => (double)r.Big, r => r.RatioAsDouble);
    }

    // The type of the expression is double, but the server computes with the whole number that is stored.
    [Fact]
    public void A_function_of_a_whole_number_is_stored_as_a_double()
    {
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => Math.Max(r.Count, r.Ratio))), r => Math.Max(r.Count, r.Ratio));
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => Math.Abs((double)r.Count))), r => Math.Abs((double)r.Count));
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => Math.Pow(r.Count, 2))), r => Math.Pow(r.Count, 2));
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Count % 4.0)), r => r.Count % 4.0);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => Math.Sign(r.Ratio))), r => Math.Sign(r.Ratio));
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => Math.Sign(r.Price))), r => Math.Sign(r.Price));
    }

    [Fact]
    public void A_whole_number_is_stored_as_a_decimal()
    {
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => r.Big)), r => r.Big);
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => r.Count)), r => r.Count);
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => r.Big + r.Count)), r => r.Big + r.Count);
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => r.Small)), r => r.Small);
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => r.Price + r.Count)), r => r.Price + r.Count);
    }

    [Fact]
    public void A_whole_number_in_a_branch_is_stored_as_the_property_is()
    {
        var captured = 42;
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Flag ? r.Big : r.Ratio)), r => r.Flag ? r.Big : r.Ratio);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Flag ? r.Ratio : r.Count)), r => r.Flag ? r.Ratio : r.Count);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Flag ? r.Big : r.Count)), r => r.Flag ? r.Big : r.Count);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Flag ? captured : r.Ratio)), r => r.Flag ? captured : r.Ratio);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.Flag ? 1 : r.Count)), r => r.Flag ? 1 : r.Count);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.MaybeCount ?? r.Ratio)), r => r.MaybeCount ?? r.Ratio);
        CheckRatio(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.MaybeCount ?? 3)), r => r.MaybeCount ?? 3);
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => r.Flag ? r.Price : r.Count)), r => r.Flag ? r.Price : r.Count);
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => r.Flag ? captured : r.Price)), r => r.Flag ? captured : r.Price);
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => r.MaybeBig ?? r.Price)), r => r.MaybeBig ?? r.Price);
        CheckPrice(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Price, r => r.MaybeCount ?? r.Count)), r => r.MaybeCount ?? r.Count);
    }

    [Fact]
    public void A_whole_number_is_stored_as_a_nullable_or_complex_member_is()
    {
        Check<double?>("MaybeRatio", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybeRatio, r => r.Big)), r => r.Big, r => r.MaybeRatio);
        Check<double?>("MaybeRatio", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybeRatio, r => r.Flag ? null : r.Count)), r => r.Flag ? null : r.Count, r => r.MaybeRatio);
        Check<decimal?>("MaybePrice", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybePrice, r => r.Count)), r => r.Count, r => r.MaybePrice);
        Check("In.Ratio", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.In.Ratio, r => r.Big)), r => (double)r.Big, r => r.In.Ratio);
        Check("In.Price", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.In.Price, r => r.In.Count)), r => (decimal)r.In.Count, r => r.In.Price);
    }

    [Fact]
    public void Null_stays_null()
    {
        Check<double?>("MaybeRatio", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybeRatio, r => r.MaybeCount)), r => r.MaybeCount, r => r.MaybeRatio);
        Check<double?>("MaybeRatio", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybeRatio, r => r.MaybeBig + 1)), r => r.MaybeBig + 1, r => r.MaybeRatio);
        Check<decimal?>("MaybePrice", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybePrice, r => r.MaybeCount)), r => r.MaybeCount, r => r.MaybePrice);
        Check<decimal?>("MaybePrice", rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybePrice, r => r.Flag ? r.MaybePrice : r.MaybeBig)), r => r.Flag ? r.MaybePrice : r.MaybeBig, r => r.MaybePrice);
    }

    [Fact]
    public void A_copy_of_a_missing_number_is_null()
    {
        using var db = Seed(out var raw);
        raw.UpdateMany(BsonDocument.Parse("{ _id: 2 }"), BsonDocument.Parse("{ $unset: { MaybeCount: 1, MaybeBig: 1 } }"));

        db.Entities.ExecuteUpdate(s => s
            .SetProperty(r => r.MaybeRatio, r => r.MaybeCount)
            .SetProperty(r => r.MaybePrice, r => r.Flag ? r.MaybePrice : r.MaybeBig));

        Assert.Equal([BsonNull.Value, BsonNull.Value, new BsonDouble(8)], Stored(raw, "MaybeRatio"));
        Assert.Equal([new BsonDecimal128(1.5m), BsonNull.Value, new BsonDecimal128(8)], Stored(raw, "MaybePrice"));
        Assert.Equal([null, null, 8d], db.Entities.AsNoTracking().OrderBy(r => r.Id).AsEnumerable().Select(r => r.MaybeRatio));
        Assert.Equal([1.5m, null, 8m], db.Entities.AsNoTracking().OrderBy(r => r.Id).AsEnumerable().Select(r => r.MaybePrice));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Null_or_missing_fails_the_update_of_a_required_property(bool missing)
    {
        using var db = Seed(out var raw);
        if (missing)
        {
            raw.UpdateMany(BsonDocument.Parse("{ _id: 1 }"), BsonDocument.Parse("{ $unset: { MaybeCount: 1 } }"));
        }

        var exception = Assert.ThrowsAny<MongoException>(
            () => db.Entities.ExecuteUpdate(s => s.SetProperty(r => r.Ratio, r => r.MaybeCount!.Value)));

        Assert.Contains("null to the required property Row.Ratio", exception.Message);
        Assert.Equal(new BsonDouble(0.5), Stored(raw, "Ratio")[0]);
    }

    [Fact]
    public void An_average_of_updated_decimals_has_all_digits()
    {
        using var db = Seed(out _);

        db.Entities.ExecuteUpdate(s => s
            .SetProperty(r => r.Price, r => r.Count)
            .SetProperty(r => r.MaybePrice, r => r.Count));

        Assert.Equal(10.333333333333333333333333333m, db.Entities.Average(r => r.Price));
        Assert.Equal(10.333333333333333333333333333m, db.Entities.Average(r => r.MaybePrice));
    }

    [Fact]
    public void A_whole_number_into_a_property_in_another_form_is_refused()
    {
        using var db = Seed(out var raw);

        var converted = Assert.Throws<InvalidOperationException>(
            () => db.Entities.ExecuteUpdate(s => s.SetProperty(r => r.ConvertedRatio, r => r.Count)));
        var represented = Assert.Throws<InvalidOperationException>(
            () => db.Entities.ExecuteUpdate(s => s.SetProperty(r => r.RatioAsDecimal, r => r.Count)));

        Assert.Contains("'ConvertedRatio' is not supported because it uses a value converter", converted.ToString());
        Assert.Contains("'Row.RatioAsDecimal' is stored in another form than the value the server computes", represented.ToString());
        Assert.All(Stored(raw, "ConvertedRatio"), v => Assert.Equal(new BsonDouble(1), v));
        Assert.All(Stored(raw, "RatioAsDecimal"), v => Assert.Equal(new BsonDecimal128(0.5m), v));
    }

    [Fact]
    public void Only_a_whole_number_is_converted()
    {
        using var capture = new CommandCapture(database);
        using var db = Seed(out _, capture);

        db.Entities.ExecuteUpdate(s => s
            .SetProperty(r => r.Ratio, r => r.Ratio + 1)
            .SetProperty(r => r.MaybeRatio, r => r.Single)
            .SetProperty(r => r.Price, r => Math.Round(r.Price * r.Count, 2))
            .SetProperty(r => r.MaybePrice, r => (decimal)r.Ratio)
            .SetProperty(r => r.In.Ratio, r => r.Flag ? r.Count : r.Ratio)
            .SetProperty(r => r.In.Price, r => r.Count));

        var set = Assert.Single(capture.Named("update"))["updates"][0]["u"][0]["$set"].AsBsonDocument;
        Assert.Equal(
            BsonDocument.Parse(
                """
                {
                    "Ratio" : { "$add" : ["$Ratio", 1.0] },
                    "MaybeRatio" : "$Single",
                    "Price" : { "$round" : [{ "$multiply" : ["$Price", "$Count"] }, 2] },
                    "MaybePrice" : { "$toDecimal" : "$Ratio" },
                    "In.Ratio" : { "$cond" : { "if" : "$Flag", "then" : { "$toDouble" : "$Count" }, "else" : "$Ratio" } },
                    "In.Price" : { "$toDecimal" : "$Count" }
                }
                """),
            set);
    }
}

#endif
