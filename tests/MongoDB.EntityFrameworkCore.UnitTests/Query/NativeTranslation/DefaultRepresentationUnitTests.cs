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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using MongoDB.EntityFrameworkCore.Serializers;
using Xunit;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

/// <summary>
/// <see cref="StoredSerialization.HasDefaultKeySerialization"/> has to say of a property with a <c>BsonRepresentation</c> what the serializer does:
/// whether the value is written as it would be without one.
/// </summary>
public class DefaultRepresentationUnitTests
{
    private enum IntEnum { A, B }

    private enum LongEnum : long { A, B }

    private enum ULongEnum : ulong { A, B }

    private enum UIntEnum : uint { A, B }

    private enum ByteEnum : byte { A, B }

    private static readonly object[] Values =
    [
        "507f1f77bcf86cd799439011", 1, 1L, (short)1, (ushort)1, (byte)1, (sbyte)1, 1u, 1ul, 1.5f, 1.5d, 1.5m, true, 'x',
        new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero), new DateOnly(2020, 1, 2),
        new TimeOnly(1, 2, 3), new TimeSpan(1, 2, 3), Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00"), new ObjectId("507f1f77bcf86cd799439011"),
        new Decimal128(1.5m), IntEnum.B, LongEnum.B, ULongEnum.B, UIntEnum.B, ByteEnum.B
    ];

    private static readonly BsonType[] Representations =
    [
        BsonType.String, BsonType.Int32, BsonType.Int64, BsonType.Double, BsonType.Decimal128, BsonType.Boolean, BsonType.DateTime,
        BsonType.Binary, BsonType.ObjectId, BsonType.Document, BsonType.Array
    ];

    public static IEnumerable<object[]> ValueTypes()
        => Enumerable.Range(0, Values.Length).Select(i => new object[] { i, Values[i].GetType().Name });

    [Theory]
    [MemberData(nameof(ValueTypes))]
    public void Is_default_if_it_is_written_as_without_a_representation(int index, string type)
    {
        var value = Values[index];
        var expected = Written(CreateProperty(value.GetType(), null), value);
        Assert.NotNull(expected);

        var defaults = new List<BsonType>();
        foreach (var representation in Representations)
        {
            foreach (var clrType in value.GetType().IsValueType ? [value.GetType(), typeof(Nullable<>).MakeGenericType(value.GetType())] : new[] { value.GetType() })
            {
                var property = CreateProperty(clrType, representation);
                var isSame = Written(property, value) is { } written && written.BsonType == expected.BsonType && written.ToJson() == expected.ToJson();

                // Without a representation queries over these are wrong or refused more often, so for them it does make a difference.
                var isDefault = isSame && value is not (UIntEnum or ULongEnum or DateTime or DateTimeOffset or DateOnly or TimeOnly or float);

                Assert.True(
                    isDefault == StoredSerialization.HasDefaultKeySerialization(property), $"{type} as {representation}: written alike is {isSame}");
                Assert.Equal(isDefault, StoredSerialization.StoredAlike(property, CreateProperty(clrType, null)));
                if (isSame)
                {
                    defaults.Add(representation);
                }
            }
        }

        // A Guid is only written at all if its representation is text.
        Assert.Equal(value is Guid ? 0 : 1, defaults.Distinct().Count());
    }

    [Fact]
    public void Is_not_default_if_numbers_are_truncated()
    {
        Assert.False(StoredSerialization.HasDefaultKeySerialization(CreateProperty(typeof(int), BsonType.Int32, allowTruncation: true)));
        Assert.False(StoredSerialization.HasDefaultKeySerialization(CreateProperty(typeof(int?), BsonType.Int32, allowOverflow: true)));
        // It is about numbers only.
        Assert.True(StoredSerialization.HasDefaultKeySerialization(CreateProperty(typeof(string), BsonType.String, allowTruncation: true)));
    }

    // What counts is the type that the converter gives.
    [Fact]
    public void Is_default_if_the_converted_value_is_written_as_without_a_representation()
    {
        var toInt = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<string, int>(v => int.Parse(v), v => v.ToString());
        var toText = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<int, string>(v => v.ToString(), v => int.Parse(v));

        Assert.False(IsAlike(typeof(string), BsonType.String, b => b.HasConversion(toInt)));
        Assert.True(IsAlike(typeof(string), BsonType.Int32, b => b.HasConversion(toInt)));
        Assert.True(IsAlike(typeof(int), BsonType.String, b => b.HasConversion(toText)));
        Assert.False(IsAlike(typeof(int), BsonType.Int32, b => b.HasConversion(toText)));
        // Here only the type mapping has the converter.
        Assert.True(IsAlike(typeof(int), BsonType.String, b => b.HasConversion(typeof(string))));

        static bool IsAlike(Type type, BsonType representation, Action<Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder> convert)
            => StoredSerialization.StoredAlike(
                CreateProperty(type, representation, configure: convert), CreateProperty(type, null, configure: convert));
    }

    private static IProperty CreateProperty(
        Type type, BsonType? representation, bool? allowOverflow = null, bool? allowTruncation = null,
        Action<Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder>? configure = null)
    {
        var options = new DbContextOptionsBuilder().UseMongoDB("mongodb://localhost:27017", "UnitTests")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, NoModelCache>()
            .Options;
        using var db = new ModelContext(options, mb =>
        {
            var entity = mb.Entity("Row");
            entity.Property<int>("Id");
            var property = entity.Property(type, "Value");
            configure?.Invoke(property);
            if (representation is not null)
            {
                property.HasBsonRepresentation(representation.Value, allowOverflow, allowTruncation);
            }
        });
        return db.Model.FindEntityType("Row")!.FindProperty("Value")!;
    }

    private static BsonValue? Written(IReadOnlyProperty property, object value)
    {
        try
        {
            var document = new BsonDocument();
            using var writer = new BsonDocumentWriter(document);
            writer.WriteStartDocument();
            writer.WriteName("v");
            BsonSerializerFactory.CreateTypeSerializer(property).Serialize(BsonSerializationContext.CreateRoot(writer), value);
            writer.WriteEndDocument();
            return document["v"];
        }
        catch (Exception)
        {
            // Not every type can have every representation.
            return null;
        }
    }

    private class ModelContext(DbContextOptions options, Action<ModelBuilder> configure) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);
    }

    private class NoModelCache : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => new();
    }
}
