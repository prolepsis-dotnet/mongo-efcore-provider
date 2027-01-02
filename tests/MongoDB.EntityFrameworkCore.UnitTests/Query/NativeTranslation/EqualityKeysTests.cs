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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using Xunit;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

/// <summary>Which values and types the server compares by a key of their own (<see cref="EqualityKeys"/>).</summary>
public class EqualityKeysTests
{
    private class Plain
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public decimal Price { get; set; }
        public int Count { get; set; }
    }

    private class Part
    {
        public decimal Width { get; set; }
        public DateTimeOffset At { get; set; }
        public string Name { get; set; } = "";
    }

    private class Holder
    {
        public int Id { get; set; }
        public Part Part { get; set; } = new();
    }

    private class Animal
    {
        public int Id { get; set; }
    }

    private class Dog : Animal
    {
        public decimal Weight { get; set; }
    }

    private class Puppy : Dog
    {
        public DateTimeOffset Born { get; set; }
    }

    private sealed class Context(Action<ModelBuilder> configure) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder.UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .ReplaceService<IModelCacheKeyFactory, PerInstanceCacheKeyFactory>()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => configure(modelBuilder);
    }

    private sealed class PerInstanceCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime)
            => (context, designTime);
    }

    private static IEntityType EntityType<T>(Action<ModelBuilder> configure)
    {
        using var db = new Context(configure);
        return db.Model.FindEntityType(typeof(T))!;
    }

    [Theory]
    [InlineData(nameof(Plain.Price), true, true)]
    [InlineData(nameof(Plain.Price), false, false)]
    [InlineData(nameof(Plain.Count), true, false)]
    public void Text_of_a_number_is_compared_by_key_if_a_number_has_several(string property, bool isText, bool expected)
    {
        var type = EntityType<Plain>(m => m.Entity<Plain>(b =>
        {
            if (isText)
                b.Property(property).HasBsonRepresentation(BsonType.String);
        }));

        Assert.Equal(expected, EqualityKeys.IsComparedByKey(type));
        Assert.Equal(expected, EqualityKeys.IsComparedByKey(new MongoFieldExpression(type.FindProperty(property)!, property)));
    }

    [Fact]
    public void Constant_and_parameter_are_not_compared_by_key()
    {
        var price = EntityType<Plain>(m => m.Entity<Plain>().Property(p => p.Price).HasConversion<string>()).FindProperty(nameof(Plain.Price))!;

        Assert.False(EqualityKeys.IsComparedByKey(new MongoConstantExpression(DateTimeOffset.UnixEpoch, forSerialization: null)));
        Assert.False(EqualityKeys.IsComparedByKey(new MongoConstantExpression(10.0m, price)));
        Assert.False(EqualityKeys.IsComparedByKey(new MongoParameterExpression("p", forSerialization: null, valueType: typeof(DateTimeOffset))));
        Assert.False(EqualityKeys.IsComparedByKey(new MongoParameterExpression("p", price, valueType: typeof(decimal))));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void Member_of_a_complex_property_counts(bool isText, bool hasDate, bool expected)
        => Assert.Equal(
            expected,
            EqualityKeys.IsComparedByKey(
                EntityType<Holder>(m => m.Entity<Holder>().ComplexProperty(h => h.Part, p =>
                {
                    if (isText)
                        p.Property(x => x.Width).HasConversion<string>();
                    if (!hasDate)
                        p.Ignore(x => x.At);
                }))));

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void Member_of_a_derived_type_counts(bool isText, bool hasDate, bool expected)
        => Assert.Equal(
            expected,
            EqualityKeys.IsComparedByKey(
                EntityType<Animal>(m =>
                {
                    m.Entity<Animal>();
                    m.Entity<Dog>(b =>
                    {
                        if (isText)
                            b.Property(d => d.Weight).HasConversion<string>();
                    });
                    m.Entity<Puppy>(b =>
                    {
                        if (!hasDate)
                            b.Ignore(p => p.Born);
                    });
                })));
}
