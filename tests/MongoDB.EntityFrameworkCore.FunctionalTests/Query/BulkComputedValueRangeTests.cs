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
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A value that ExecuteUpdate computes on the server must not leave a document that the entity can't be read from (#357). The server's
/// arithmetic widens an int that overflows to a long, a long to a double, and computes a float as a double.
/// </summary>
public class BulkComputedValueRangeTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Flags]
    private enum Flags : byte
    {
        None = 0,
        A = 1,
        B = 2
    }

    private class Row
    {
        public int _id { get; set; }
        public int Int { get; set; }
        public int? MaybeInt { get; set; }
        public long Long { get; set; }
        public int IntAsLong { get; set; }
        public float Float { get; set; }
        public float OtherFloat { get; set; }
        public uint Unsigned { get; set; }
        public uint OtherUnsigned { get; set; }
        public Flags Flags { get; set; }
        public bool Off { get; set; }
        public bool On { get; set; }
    }

    public static TheoryData<MongoQueryProvider> NativeModes => new() { MongoQueryProvider.Native, MongoQueryProvider.NativeOnly };

    private SingleEntityDbContext<Row> Seed(MongoQueryProvider mode, Row row, out IMongoCollection<BsonDocument> raw)
    {
        var collection = database.NewCollection<Row>(values: [Guid.NewGuid().ToString("N")]);
        var db = SingleEntityDbContext.Create(collection, mb => mb.Entity<Row>(e =>
        {
            e.Property(r => r.IntAsLong).HasBsonRepresentation(BsonType.Int64);
            e.Property(r => r.Off).HasConversion(v => v ? "Y" : "N", s => s == "Y");
        }), null, b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
        });
        db.Add(row);
        db.SaveChanges();
        raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        return db;
    }

    private static BsonDocument Stored(IMongoCollection<BsonDocument> raw)
        => raw.Find(FilterDefinition<BsonDocument>.Empty).Single();

    private static Row AtTheLimit()
        => new()
        {
            _id = 1,
            Int = int.MaxValue,
            MaybeInt = int.MaxValue,
            Long = long.MaxValue,
            IntAsLong = int.MaxValue
        };

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_computed_integer_that_does_not_fit_fails_the_update(MongoQueryProvider mode)
    {
        using var db = Seed(mode, AtTheLimit(), out var raw);
        var before = Stored(raw);

        AssertOverflow(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Int, r => r.Int + 1)));
        AssertOverflow(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Int, r => r.Int * r.Int)));
        AssertOverflow(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Int, r => -r.Int - 2)));
        AssertOverflow(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Int, r => r.Int > 0 ? r.Int + 1 : 0)));
        AssertOverflow(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.MaybeInt, r => r.MaybeInt + 1)));
        AssertOverflow(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Long, r => r.Long + 1)));
        AssertOverflow(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Long, r => r.Long * 2)));
        AssertOverflow(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.IntAsLong, r => r.Int + 1)));

        Assert.Equal(before, Stored(raw));

        void AssertOverflow(Func<IQueryable<Row>, int> update)
            => Assert.ThrowsAny<MongoException>(() => update(db.Entities));
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_computed_integer_is_stored_as_the_property_stores_it(MongoQueryProvider mode)
    {
        using var db = Seed(mode, new Row { _id = 1, Int = 3, Long = 3, IntAsLong = 3 }, out var raw);

        db.Entities.ExecuteUpdate(s => s
            .SetProperty(r => r.Int, r => r.Int * r.Int / 2)
            .SetProperty(r => r.MaybeInt, r => r.MaybeInt + 1)
            .SetProperty(r => r.Long, r => r.Long + 1)
            .SetProperty(r => r.IntAsLong, r => r.Int + 1));

        var stored = Stored(raw);
        Assert.Equal(new BsonInt32(4), stored["Int"]);
        Assert.Equal(BsonNull.Value, stored["MaybeInt"]);
        Assert.Equal(new BsonInt64(4), stored["Long"]);
        Assert.Equal(new BsonInt64(4), stored["IntAsLong"]);
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_computed_float_or_unsigned_value_is_refused_and_writes_nothing(MongoQueryProvider mode)
    {
        using var db = Seed(mode, new Row { _id = 1, Int = 100000, Float = 1.1f, Unsigned = 5 }, out var raw);
        var before = Stored(raw);

        AssertRefused(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Float, r => r.Float + 1)));
        AssertRefused(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Float, r => r.Float * r.Float)));
        AssertRefused(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Float, r => r.Int / r.Float)));
        AssertRefused(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Float, r => r.Float > 0 ? r.Float + 1 : 0)));
        AssertRefused(rows => rows.ExecuteUpdate(s => s.SetProperty(r => r.Unsigned, r => r.Unsigned - 10)));

        Assert.Equal(before, Stored(raw));

        void AssertRefused(Func<IQueryable<Row>, int> update)
            => Assert.Throws<InvalidOperationException>(() => update(db.Entities));
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_value_that_is_already_in_range_is_written(MongoQueryProvider mode)
    {
        var row = new Row { _id = 1, OtherFloat = 1.1f, OtherUnsigned = 7, Flags = Flags.A };
        using var db = Seed(mode, row, out _);
        var constant = 2.5f;

        db.Entities.ExecuteUpdate(s => s
            .SetProperty(r => r.Float, r => r.OtherFloat > 1 ? r.OtherFloat : constant)
            .SetProperty(r => r.Unsigned, r => r.OtherUnsigned)
            .SetProperty(r => r.Flags, r => r.Flags | Flags.B));

        var saved = db.Entities.AsNoTracking().Single();
        Assert.Equal(1.1f, saved.Float);
        Assert.Equal(7u, saved.Unsigned);
        Assert.Equal(Flags.A | Flags.B, saved.Flags);
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_computed_value_from_a_converted_bool_is_refused_and_writes_nothing(MongoQueryProvider mode)
    {
        using var db = Seed(mode, new Row { _id = 1 }, out var raw);
        var before = Stored(raw);

        Assert.Throws<InvalidOperationException>(() => db.Entities.ExecuteUpdate(s => s.SetProperty(r => r.On, r => !r.Off)));
        Assert.Throws<InvalidOperationException>(() => db.Entities.ExecuteUpdate(s => s.SetProperty(r => r.On, r => r.Off)));

        Assert.Equal(before, Stored(raw));
    }
}

#endif
