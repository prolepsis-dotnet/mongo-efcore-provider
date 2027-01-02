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

using System.Collections;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A binary vector as the key of a <c>GroupBy</c> or a value of a <c>Distinct</c> is read back as it is stored (#739). The server compares the contents, so the
/// expected rows are those of LINQ to objects over the contents.
/// </summary>
public class BinaryVectorKeyTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Row
    {
        public int Id { get; set; }
        public float[] Floats { get; set; } = [];
        public float[]? MaybeFloats { get; set; }
        public Memory<float> FloatMemory { get; set; }
        public ReadOnlyMemory<float> ReadOnlyFloatMemory { get; set; }
        public sbyte[] Bytes { get; set; } = [];
        public Memory<sbyte> ByteMemory { get; set; }
        public ReadOnlyMemory<sbyte> ReadOnlyByteMemory { get; set; }
        public byte[] Bits { get; set; } = [];
        public Memory<byte> BitMemory { get; set; }
        public ReadOnlyMemory<byte> ReadOnlyBitMemory { get; set; }
        public float[] OtherFloats { get; set; } = [];
        public sbyte[] OtherBytes { get; set; } = [];
        public sbyte[]? MaybeBytes { get; set; }
        public string Name { get; set; } = "";
        public float[] Plain { get; set; } = [];
        public Memory<float> PlainMemory { get; set; }
    }

    private static Row Create(int id, int value)
    {
        float[] floats = [value, 2.5f];
        sbyte[] bytes = [(sbyte)-value, 2];
        byte[] bits = [(byte)value, 200];
        return new()
        {
            Id = id, Floats = floats, MaybeFloats = floats, FloatMemory = floats, ReadOnlyFloatMemory = floats, Bytes = bytes, ByteMemory = bytes,
            ReadOnlyByteMemory = bytes, Bits = bits, BitMemory = bits, ReadOnlyBitMemory = bits, Plain = floats, PlainMemory = floats,
            OtherFloats = [value + 1, 2.5f], OtherBytes = [(sbyte)(-value - 1), 2], MaybeBytes = bytes, Name = "n" + value
        };
    }

    private static readonly List<Row> Rows = [Create(1, 1), Create(2, 1), Create(3, 3)];

    private static void Configure(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Row>(b =>
        {
            b.Property(r => r.Id).ValueGeneratedNever();
            b.Property(r => r.Floats).HasBinaryVectorDataType(BinaryVectorDataType.Float32);
            b.Property(r => r.MaybeFloats).HasBinaryVectorDataType(BinaryVectorDataType.Float32);
            b.Property(r => r.FloatMemory).HasBinaryVectorDataType(BinaryVectorDataType.Float32);
            b.Property(r => r.ReadOnlyFloatMemory).HasBinaryVectorDataType(BinaryVectorDataType.Float32);
            b.Property(r => r.OtherFloats).HasBinaryVectorDataType(BinaryVectorDataType.Float32);
            b.Property(r => r.OtherBytes).HasBinaryVectorDataType(BinaryVectorDataType.Int8);
            b.Property(r => r.MaybeBytes).HasBinaryVectorDataType(BinaryVectorDataType.Int8);
            b.Property(r => r.Bytes).HasBinaryVectorDataType(BinaryVectorDataType.Int8);
            b.Property(r => r.ByteMemory).HasBinaryVectorDataType(BinaryVectorDataType.Int8);
            b.Property(r => r.ReadOnlyByteMemory).HasBinaryVectorDataType(BinaryVectorDataType.Int8);
            b.Property(r => r.Bits).HasBinaryVectorDataType(BinaryVectorDataType.PackedBit);
            b.Property(r => r.BitMemory).HasBinaryVectorDataType(BinaryVectorDataType.PackedBit);
            b.Property(r => r.ReadOnlyBitMemory).HasBinaryVectorDataType(BinaryVectorDataType.PackedBit);
        });

    private SingleEntityDbContext<Row> Seed()
        => Seed(Rows, out _);

    // Row 4 has null vectors and row 5 empty ones, and both the values of row 2's other vectors. SaveChanges stores a null as an empty vector: a comparison
    // takes both for null, and both are read as empty.
    private SingleEntityDbContext<Row> SeedWithNulls(out List<Row> compared, out List<Row> read)
    {
        compared = CreateRows(null, null);
        read = CreateRows([], []);
        return Seed([.. Rows, CreateRow(4, null, null), CreateRow(5, [], [])], out _);

        static List<Row> CreateRows(float[]? floats, sbyte[]? bytes)
            => [.. Rows, CreateRow(4, floats, bytes), CreateRow(5, floats, bytes)];

        static Row CreateRow(int id, float[]? floats, sbyte[]? bytes)
        {
            var row = Create(id, 2);
            row.MaybeFloats = floats;
            row.MaybeBytes = bytes;
            return row;
        }
    }

    private SingleEntityDbContext<Row> Seed(List<Row> rows, out IMongoCollection<BsonDocument> raw)
    {
        var collection = database.NewCollection<Row>(values: [Guid.NewGuid().ToString("N")]);
        var db = SingleEntityDbContext.Create(collection, Configure);
        db.AddRange(rows);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        var stored = raw.Find("{ _id: 1 }").Single();
        Assert.Equal(BsonBinarySubType.Vector, stored[nameof(Row.Floats)].AsBsonBinaryData.SubType);
        Assert.Equal(BsonType.Array, stored[nameof(Row.Plain)].BsonType);
        return db;
    }

    [Fact] public void Float_array() => Check(r => r.Floats);
    [Fact] public void Nullable_float_array() => Check(r => r.MaybeFloats);
    [Fact] public void Float_memory() => Check(r => r.FloatMemory);
    [Fact] public void Read_only_float_memory() => Check(r => r.ReadOnlyFloatMemory);
    [Fact] public void Byte_array() => Check(r => r.Bytes);
    [Fact] public void Byte_memory() => Check(r => r.ByteMemory);
    [Fact] public void Read_only_byte_memory() => Check(r => r.ReadOnlyByteMemory);
    [Fact] public void Bit_array() => Check(r => r.Bits);
    [Fact] public void Bit_memory() => Check(r => r.BitMemory);
    [Fact] public void Read_only_bit_memory() => Check(r => r.ReadOnlyBitMemory);
    [Fact] public void Plain_array() => Check(r => r.Plain);
    [Fact] public void Plain_memory() => Check(r => r.PlainMemory);

    [Fact]
    public void Distinct_of_a_vector_under_a_cast()
    {
        using var db = Seed();

        Assert.Equal(
            [1f, 3f],
            db.Entities.Select(r => (Memory<float>?)r.FloatMemory).Distinct().AsEnumerable().Select(m => m!.Value.Span[0]).Order());
        Assert.Equal(
            [1f, 3f],
            db.Entities.Select(r => (object)r.Floats).Distinct().AsEnumerable().Select(v => Assert.IsType<float[]>(v)[0]).Order());
    }

    private void Check<T>(Expression<Func<Row, T>> selector)
    {
        using var db = Seed();
        var groups = Rows.GroupBy(r => Text(selector.Compile()(r))).ToList();
        var keys = groups.Select(g => g.Key).Order().ToList();

        Assert.Equal(keys, db.Entities.Select(selector).Distinct().AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(keys.Count, db.Entities.Select(selector).Distinct().Count());
        Assert.Equal(keys, db.Entities.Select(selector).Union(db.Entities.Select(selector)).AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(
            groups.Select(g => (g.Key, N: g.Count(), Last: g.Max(r => r.Id))).Order(),
            db.Entities.GroupBy(selector).Select(g => new { g.Key, N = g.Count(), Last = g.Max(r => r.Id) }).AsEnumerable().Select(g => (Text(g.Key), g.N, g.Last)).Order());
        Assert.Equal(keys, db.Entities.GroupBy(selector).Select(g => g.Key).AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(groups.Select(g => g.Count()).Order(), db.Entities.GroupBy(selector).Select(g => g.Count()).AsEnumerable().Order());
    }

    [Fact]
    public void Members_of_an_object()
    {
        using var db = Seed();
        var expected = Rows.GroupBy(r => (Text(r.Floats), Text(r.ReadOnlyByteMemory), Text(r.Bits))).Select(g => (g.Key, N: g.Count())).Order().ToList();

        Assert.Equal(
            expected.Select(g => g.Key),
            db.Entities.Select(r => new { r.Floats, r.ReadOnlyByteMemory, r.Bits }).Distinct().AsEnumerable()
                .Select(r => (Text(r.Floats), Text(r.ReadOnlyByteMemory), Text(r.Bits))).Order());
        Assert.Equal(
            expected,
            db.Entities.GroupBy(r => new { r.Floats, r.ReadOnlyByteMemory, r.Bits }).Select(g => new { g.Key, N = g.Count() }).AsEnumerable()
                .Select(g => ((Text(g.Key.Floats), Text(g.Key.ReadOnlyByteMemory), Text(g.Key.Bits)), g.N)).Order());
        Assert.Equal(
            expected,
            db.Entities.GroupBy(r => new { r.Floats, r.ReadOnlyByteMemory, r.Bits })
                .Select(g => new { g.Key.Floats, g.Key.ReadOnlyByteMemory, g.Key.Bits, N = g.Count() }).AsEnumerable()
                .Select(g => ((Text(g.Floats), Text(g.ReadOnlyByteMemory), Text(g.Bits)), g.N)).Order());
    }

    // Queries that compare or pass on a vector without reading it as a key: they were right, and the server still does all of it.
    [Fact]
    public void Comparison_with_null()
    {
        using var db = SeedWithNulls(out var rows, out _);

        CheckSame(rows, db, q => q.OrderBy(r => r.Id).Select(r => new { r.Id, H = r.MaybeFloats != null }));
        CheckSame(rows, db, q => q.OrderBy(r => r.Id).Select(r => r.MaybeFloats == null ? "no" : r.Name));
        CheckSame(rows, db, q => q.Select(r => r.MaybeFloats != null).Distinct().OrderBy(h => h));
        CheckSame(rows, db, q => q.Select(r => r.MaybeFloats != null).Union(q.Select(r => r.MaybeBytes != null)).OrderBy(h => h));
        CheckSame(rows, db, q => new[] { q.Select(r => r.MaybeFloats != null ? 1 : 0).Sum() }.AsQueryable());
        CheckSame(rows, db, q => q.Where(r => r.MaybeFloats == null).Select(r => r.Id));

        Assert.Equal([false, true, true], db.Entities.GroupBy(r => r.MaybeFloats).Select(g => new { H = g.Key != null }).AsEnumerable().Select(g => g.H).Order());
    }

    [Fact]
    public void Comparison_with_a_captured_vector()
    {
        using var db = SeedWithNulls(out var rows, out _);
        float[] captured = [1, 2.5f];

        Assert.Equal(
            rows.Select(r => r.Floats.SequenceEqual(captured)), db.Entities.OrderBy(r => r.Id).Select(r => r.Floats == captured).ToList());
        Assert.Equal(
            rows.Where(r => r.Floats.SequenceEqual(captured)).Select(r => r.Id), db.Entities.Where(r => r.Floats == captured).OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }

    [Fact]
    public void Set_operation_of_two_vector_properties()
    {
        using var db = SeedWithNulls(out var rows, out _);

        Assert.Equal(
            rows.Select(r => Text(r.Floats)).Concat(rows.Select(r => Text(r.OtherFloats))).Order(),
            db.Entities.Select(r => r.Floats).Concat(db.Entities.Select(r => r.OtherFloats)).AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(
            rows.Select(r => Text(r.Floats)).Union(rows.Select(r => Text(r.OtherFloats))).Order(),
            db.Entities.Select(r => r.Floats).Union(db.Entities.Select(r => r.OtherFloats)).AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(
            rows.Select(r => Text(r.Floats)).Intersect(rows.Select(r => Text(r.OtherFloats))).Order(),
            db.Entities.Select(r => r.Floats).Intersect(db.Entities.Select(r => r.OtherFloats)).AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(
            rows.Select(r => Text(r.Bytes)).Concat(rows.Select(r => Text(r.OtherBytes))).Order(),
            db.Entities.Select(r => r.Bytes).Concat(db.Entities.Select(r => r.OtherBytes)).AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(
            rows.Select(r => Text(r.Bytes)).Union(rows.Select(r => Text(r.OtherBytes))).Order(),
            db.Entities.Select(r => r.Bytes).Union(db.Entities.Select(r => r.OtherBytes)).AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(
            rows.Select(r => Text(r.Bytes)).Intersect(rows.Select(r => Text(r.OtherBytes))).Order(),
            db.Entities.Select(r => r.Bytes).Intersect(db.Entities.Select(r => r.OtherBytes)).AsEnumerable().Select(v => Text(v)).Order());
    }

    // .NET has no order of two arrays, but a query by one was answered: by the length of the stored bytes, and then by these.
    [Fact]
    public void Sorted_by_a_vector()
    {
        using var db = SeedWithNulls(out _, out _);

        Assert.Equal([1, 2, 4, 5, 3], db.Entities.OrderBy(r => r.Bits).ThenBy(r => r.Id).Select(r => r.Id));
        Assert.Equal(5, db.Entities.OrderBy(r => r.MaybeFloats ?? r.Floats).Select(r => r.Id).ToList().Distinct().Count());
        Assert.Equal([2, 2, 1], db.Entities.GroupBy(r => r.Bits).OrderBy(g => g.Key).Select(g => g.Count()));
    }

    [Fact]
    public void Bulk_update_with_a_vector()
    {
        using var db = SeedWithNulls(out var rows, out _);

        Assert.Equal(5, db.Entities.ExecuteUpdate(s => s.SetProperty(r => r.Name, r => r.MaybeFloats == null ? "none" : r.Name + "!")));
        Assert.Equal(rows.Select(r => r.MaybeFloats == null ? "none" : r.Name + "!"), db.Entities.OrderBy(r => r.Id).Select(r => r.Name));

        Assert.Equal(3, db.Entities.Where(r => r.MaybeFloats != null).ExecuteUpdate(s => s.SetProperty(r => r.Floats, r => r.MaybeFloats)));
        Assert.Equal(
            rows.Select(r => Text(r.MaybeFloats ?? r.Floats)), db.Entities.OrderBy(r => r.Id).Select(r => r.Floats).AsEnumerable().Select(v => Text(v)));
    }

    [Fact]
    public void Operators_after_the_key()
    {
        using var db = SeedWithNulls(out _, out var rows);
        var groups = rows.GroupBy(r => Text(r.MaybeFloats)).ToList();

        Assert.Equal(groups.Select(g => g.Key).Order(), db.Entities.GroupBy(r => r.MaybeFloats).Select(g => g.Key).AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(groups.Select(g => g.Key).Order(), db.Entities.Select(r => r.MaybeFloats).Distinct().AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(
            groups.Where(g => g.Count() > 1).Select(g => (g.Key, N: g.Count())).Order(),
            db.Entities.GroupBy(r => r.MaybeFloats).Select(g => new { g.Key, N = g.Count() }).Where(r => r.N > 1).AsEnumerable().Select(r => (Text(r.Key), r.N)).Order());
        Assert.Equal(
            groups.Where(g => g.Key != "").Select(g => g.Key).Order(),
            db.Entities.GroupBy(r => r.MaybeFloats).Where(g => g.Key != null).Select(g => g.Key).AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(groups.Count, db.Entities.GroupBy(r => r.MaybeFloats).Select(g => g.Key).Distinct().Count());
        Assert.Equal(
            rows.GroupBy(r => (Text(r.Floats), r.Name)).Count(), db.Entities.GroupBy(r => new { r.Floats, r.Name }).Select(g => g.Key).Count());
        Assert.Equal(
            rows.GroupBy(r => (Text(r.FloatMemory), r.Name)).Select(g => g.Key).Order(),
            db.Entities.Select(r => new { r.FloatMemory, r.Name }).Distinct().GroupBy(r => new { r.FloatMemory, r.Name }).Select(g => g.Key).AsEnumerable()
                .Select(k => (Text(k.FloatMemory), k.Name)).Order());
    }

    [Fact]
    public void Missing_vector_is_read_as_null()
    {
        using var db = Seed([.. Rows], out var raw);
        raw.UpdateOne("{ _id: 3 }", "{ $unset: { MaybeFloats: 1 } }");

        Assert.Equal(["1 2.5", "null"], db.Entities.Select(r => r.MaybeFloats).Distinct().AsEnumerable().Select(v => Text(v)).Order());
        Assert.Equal(
            [("1 2.5", 2), ("null", 1)],
            db.Entities.GroupBy(r => r.MaybeFloats).Select(g => new { g.Key, N = g.Count() }).AsEnumerable().Select(g => (Text(g.Key), g.N)).Order());
        Assert.Equal(
            [("1 2.5", 2), ("null", 1)],
            db.Entities.GroupBy(r => new { r.MaybeFloats }).Select(g => new { g.Key, N = g.Count() }).AsEnumerable().Select(g => (Text(g.Key.MaybeFloats), g.N)).Order());
    }

    private static void CheckSame<T>(List<Row> rows, SingleEntityDbContext<Row> db, Func<IQueryable<Row>, IQueryable<T>> query)
        => Assert.Equal(query(rows.AsQueryable()).ToList(), query(db.Entities).ToList());

    private static string Text<T>(T vector)
        => vector switch
        {
            null => "null",
            IEnumerable items => string.Join(" ", items.Cast<object>()),
            Memory<float> memory => Text(memory.ToArray()),
            ReadOnlyMemory<float> memory => Text(memory.ToArray()),
            Memory<sbyte> memory => Text(memory.ToArray()),
            ReadOnlyMemory<sbyte> memory => Text(memory.ToArray()),
            Memory<byte> memory => Text(memory.ToArray()),
            ReadOnlyMemory<byte> memory => Text(memory.ToArray()),
            _ => throw new InvalidOperationException(vector.GetType().Name)
        };
}

#endif
