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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// An array that <c>ExecuteUpdate</c> writes is a binary vector or a plain array, as the property stores it (#690).
/// </summary>
public class BulkSetterBinaryVectorTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Inner
    {
        public float[] Embedding { get; set; } = [];
    }

    private class Row
    {
        public int Id { get; set; }
        public float[] Embedding { get; set; } = [];
        public float[] Other { get; set; } = [];
        public float[]? MaybeEmbedding { get; set; }
        public float[] Raw { get; set; } = [];
        public float[]? MaybeRaw { get; set; }
        public sbyte[] Bytes { get; set; } = [];
        public sbyte[] RawBytes { get; set; } = [];
        public bool Flag { get; set; }
        public Inner In { get; set; } = new();
    }

    private static void Configure(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Row>(b =>
        {
            b.Property(r => r.Embedding).HasBinaryVectorDataType(BinaryVectorDataType.Float32);
            b.Property(r => r.Other).HasBinaryVectorDataType(BinaryVectorDataType.Float32);
            b.Property(r => r.MaybeEmbedding).HasBinaryVectorDataType(BinaryVectorDataType.Float32);
            b.Property(r => r.Bytes).HasBinaryVectorDataType(BinaryVectorDataType.Int8);
            b.ComplexProperty(r => r.In, i => i.Property(x => x.Embedding).Metadata.SetBinaryVectorDataType(BinaryVectorDataType.Float32));
        });

    private SingleEntityDbContext<Row> Seed(out IMongoCollection<BsonDocument> raw)
    {
        var collection = database.NewCollection<Row>(values: [Guid.NewGuid().ToString("N")]);
        var db = SingleEntityDbContext.Create(collection, Configure);
        foreach (var id in new[] { 1, 2 })
        {
            db.Add(new Row
            {
                Id = id, Embedding = [3, 4], Other = [5, 6], Raw = [1, 2], Bytes = [1], RawBytes = [2], Flag = id == 1,
                In = new Inner { Embedding = [9] }
            });
        }

        db.SaveChanges();
        raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        // SaveChanges stores a null as an empty vector.
        raw.UpdateMany(new BsonDocument(), BsonDocument.Parse("{ $unset: { MaybeEmbedding: 1 } }"));
        return db;
    }

    private static List<BsonDocument> Stored(IMongoCollection<BsonDocument> raw)
        => raw.Find(new BsonDocument()).ToList().OrderBy(d => d["_id"]).ToList();

    private void Check(Func<IQueryable<Row>, int> update, string path, BsonType type, Func<Row, float[]?> read, params float[][] expected)
    {
        using var db = Seed(out var raw);

        Assert.Equal(2, update(db.Entities));

        var stored = Stored(raw).Select(d => path.Split('.').Aggregate((BsonValue)d, (value, name) => value[name]));
        Assert.Equal(expected.Select(_ => type), stored.Select(v => v.BsonType));
        Assert.Equal(expected, db.Entities.AsNoTracking().OrderBy(r => r.Id).AsEnumerable().Select(read));
    }

    [Fact]
    public void A_captured_array_in_a_branch_is_written_as_the_binary_vector_that_the_property_is()
    {
        var captured = new float[] { 7, 8 };
        float[]? nothing = null;

        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Embedding, r => r.Flag ? captured : r.Embedding)),
            "Embedding", BsonType.Binary, r => r.Embedding, [7, 8], [3, 4]);
        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Embedding, r => r.Flag ? r.Other : captured)),
            "Embedding", BsonType.Binary, r => r.Embedding, [5, 6], [7, 8]);
        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Embedding, r => r.MaybeEmbedding ?? captured)),
            "Embedding", BsonType.Binary, r => r.Embedding, [7, 8], [7, 8]);
        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybeEmbedding, r => r.Flag ? nothing : r.Other)),
            "MaybeEmbedding", BsonType.Binary, r => r.MaybeEmbedding, [], [5, 6]);
        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.In.Embedding, r => r.Flag ? captured : r.In.Embedding)),
            "In.Embedding", BsonType.Binary, r => r.In.Embedding, [7, 8], [9]);
    }

    [Fact]
    public void A_captured_array_in_a_branch_is_written_as_the_plain_array_that_the_property_is()
    {
        var captured = new float[] { 7, 8 };

        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Raw, r => r.Flag ? captured : r.Raw)),
            "Raw", BsonType.Array, r => r.Raw, [7, 8], [1, 2]);
        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Raw, r => r.MaybeRaw ?? captured)),
            "Raw", BsonType.Array, r => r.Raw, [7, 8], [7, 8]);
    }

    [Fact]
    public void A_copy_between_properties_stored_alike_is_written()
    {
        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Embedding, r => r.Other)),
            "Embedding", BsonType.Binary, r => r.Embedding, [5, 6], [5, 6]);
        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Embedding, r => r.In.Embedding)),
            "Embedding", BsonType.Binary, r => r.Embedding, [9], [9]);
        Check(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybeRaw, r => r.Raw)),
            "MaybeRaw", BsonType.Array, r => r.MaybeRaw, [1, 2], [1, 2]);
    }

    [Fact]
    public void A_copy_between_a_binary_vector_and_a_plain_array_is_refused_and_writes_nothing()
    {
        var captured = new float[] { 7, 8 };
        using var db = Seed(out var raw);
        var before = Stored(raw);

        const string plainIntoVector = "is stored as a binary vector, and the value is an array that is not one of the same type";
        const string vectorIntoPlain = "is stored as a plain array, and the value is a binary vector";
        AssertRefused("Row.Embedding", plainIntoVector, rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Embedding, r => r.Raw)));
        AssertRefused("Row.Embedding", plainIntoVector, rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Embedding, r => r.Flag ? r.Raw : r.Embedding)));
        AssertRefused("Row.Embedding", plainIntoVector, rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Embedding, r => r.Flag ? captured : r.Raw)));
        AssertRefused("Row.Embedding", plainIntoVector, rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Embedding, r => r.MaybeEmbedding ?? r.Raw)));
        AssertRefused("Row.Bytes", plainIntoVector, rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Bytes, r => r.RawBytes)));
        AssertRefused("Inner.Embedding", plainIntoVector, rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.In.Embedding, r => r.Raw)));
        AssertRefused("Row.Raw", vectorIntoPlain, rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Raw, r => r.Embedding)));
        AssertRefused("Row.Raw", vectorIntoPlain, rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Raw, r => r.Flag ? captured : r.Embedding)));
        AssertRefused("Row.Raw", vectorIntoPlain, rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Raw, r => r.MaybeRaw ?? r.In.Embedding)));

        Assert.Equal(before, Stored(raw));

        void AssertRefused(string property, string reason, Func<IQueryable<Row>, int> update)
        {
            var exception = Assert.Throws<InvalidOperationException>(() => update(db.Entities));
            Assert.Matches($"{property}' {reason}", exception.Message + exception.InnerException?.Message);
        }
    }
}

#endif
