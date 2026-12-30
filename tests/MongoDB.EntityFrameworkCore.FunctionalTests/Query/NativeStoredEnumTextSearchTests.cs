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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>x.Level.ToString().Contains("Med")</c> over an enum that EF's own converter stores as text searches the stored text. One that is stored as a number
/// is given its text first (<see cref="NativeValueTextTests"/>). One that is stored in another way is refused.
/// </summary>
public class NativeStoredEnumTextSearchTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Level { Low, Medium, High, MediumHigh }

    [Flags]
    public enum Marks { None = 0, Red = 1, Blue = 2 }

    public class Row
    {
        public int Id { get; set; }
        public Level Level { get; set; }
        public Marks Marks { get; set; }
        public string Text { get; set; } = "";
        public Level Number { get; set; }
        public Level Custom { get; set; }
        public Level Represented { get; set; }
        public Level? Optional { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public Level Level { get; set; }
    }

    private static List<Row> Rows()
        => new[] { Level.Low, Level.Medium, Level.High, Level.MediumHigh, (Level)17 }.Select((level, i) => new Row
        {
            Id = i + 1,
            Level = level,
            Marks = (Marks)(i % 4),
            Text = i % 2 == 0 ? "Hi" : "Med",
            Number = level,
            Custom = level,
            Represented = level,
            Optional = level,
            Parts = [.. Enumerable.Range(0, i).Select(p => new Part { Level = (Level)p })]
        }).ToList();

    [Fact]
    public void The_text_is_searched()
    {
        var collection = Seed();
        var term = "Med";
        var letter = 'g';

        AssertSameRows(collection, r => r.Level.ToString().Contains("Med"));
        AssertSameRows(collection, r => r.Level.ToString().Contains(term));
        AssertSameRows(collection, r => r.Level.ToString().Contains(letter));
        AssertSameRows(collection, r => !r.Level.ToString().Contains("Med"));
        AssertSameRows(collection, r => r.Level.ToString().StartsWith("M"));
        AssertSameRows(collection, r => r.Level.ToString().EndsWith("High"));
        AssertSameRows(collection, r => r.Level.ToString().Contains("med"));
        AssertSameRows(collection, r => r.Level.ToString().Contains("7"));
        AssertSameRows(collection, r => r.Level.ToString().Contains("med", StringComparison.OrdinalIgnoreCase));
        AssertSameRows(collection, r => r.Level.ToString().ToLower().Contains("med"));
        AssertSameRows(collection, r => r.Marks.ToString().Contains("Blue"));
        AssertSameRows(collection, r => r.Marks.ToString().Contains(", "));
        AssertSameRows(collection, r => r.Level.ToString().Contains("Med") || r.Id == 1);
    }

    [Fact]
    public void The_text_is_searched_for_another_property()
        => AssertSameRows(Seed(), r => r.Level.ToString().Contains(r.Text));

    [Fact]
    public void The_text_of_a_list_element_is_searched()
    {
        var collection = Seed();

        AssertSameRows(collection, r => r.Parts.Any(p => p.Level.ToString().Contains("Med")));
        AssertSameRows(collection, r => r.Parts.All(p => p.Level.ToString().Contains("o")));
        AssertSameRows(collection, r => r.Parts.Count(p => p.Level.ToString().StartsWith("M")) == 1);
        AssertSameRows(collection, r => r.Parts.Any(p => r.Level.ToString().Contains("Med")));
    }

    [Fact]
    public void The_result_of_a_search_can_be_sorted_grouped_and_projected()
    {
        var collection = Seed();

        AssertSame(collection, q => q.OrderBy(r => r.Level.ToString().Contains("Med")).ThenBy(r => r.Id).Select(r => r.Id).ToList());
        AssertSame(collection, q => q.GroupBy(r => r.Level.ToString().Contains("Med")).Select(g => new { g.Key, Count = g.Count() }).OrderBy(g => g.Key).ToList());
        AssertSame(collection, q => q.OrderBy(r => r.Id).Select(r => new { r.Id, Found = r.Level.ToString().Contains("Med") }).ToList());
        AssertSame(collection, q => q.Sum(r => r.Level.ToString().Contains("Med") ? r.Id : 0));
        AssertSame(collection, q => q.Select(r => r.Level.ToString().Contains("Med")).Distinct().Count());
    }

    [Fact]
    public void A_joined_entity_is_searched()
        => AssertSame(Seed(), q => q.Join(q, r => r.Id, o => o.Id, (r, o) => new { r, o })
            .Where(j => j.o.Level.ToString().Contains("Med")).Select(j => j.r.Id).OrderBy(id => id).ToList());

    [Fact]
    public void An_enum_that_is_stored_in_another_way_is_refused()
    {
        var collection = Seed();

        AssertSameRows(collection, r => r.Number.ToString().Contains("Med"));
        AssertRefused(collection, r => r.Custom.ToString().Contains("Med"));
        AssertRefused(collection, r => r.Represented.ToString().Contains("Med"));
        // The text of a missing value is "", and null is stored.
        AssertRefused(collection, r => r.Optional.ToString()!.Contains("Med"));
    }

    // The text of the number, or of another enum, isn't what is stored.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_cast_is_not_ignored(MongoQueryProvider provider)
    {
        var collection = Seed();

        AssertRefused(r => ((Marks)r.Level).ToString().Contains("Red"));
        AssertRefused(r => ((Marks)r.Level).ToString() == "Red");
        AssertRefused(r => ((int)r.Level).ToString() == "1");
        AssertRefused(r => ((int)r.Level).ToString() != "1");
        AssertRefused(r => ((int)r.Level).ToString().Contains("1"));

        void AssertRefused(Expression<Func<Row, bool>> predicate)
        {
            using var db = Create(collection, provider);
            Assert.ThrowsAny<Exception>(() => db.Entities.Where(predicate).Select(r => r.Id).ToList());
        }
    }

    // Neither of these changes the text.
    [Fact]
    public void A_cast_to_object_is_ignored()
    {
        var collection = Seed();

        AssertSameRows(collection, r => ((object)r.Level).ToString() == "Medium");
        AssertSameRows(collection, r => EF.Property<object>(r, "Level").ToString() == "Medium", r => r.Level == Level.Medium);
    }

    // A filter that needs more than the text as it is stored.
    [Fact]
    public void A_format_is_refused()
        => AssertRefused(Seed(), r => r.Level.ToString("D").Contains("1"));

    private static void AssertSameRows(TestCollection<Row> collection, Expression<Func<Row, bool>> predicate, Func<Row, bool>? expected = null)
    {
        using var db = Create(collection);
        Assert.Equal(
            Rows().Where(expected ?? predicate.Compile()).Select(r => r.Id).ToList(),
            db.Entities.Where(predicate).OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }

    private static void AssertRefused(TestCollection<Row> collection, Expression<Func<Row, bool>> predicate)
    {
        using var db = Create(collection);
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Where(predicate).Select(r => r.Id).ToList());
    }

    private static void AssertSame<T>(TestCollection<Row> collection, Func<IQueryable<Row>, T> query)
    {
        using var db = Create(collection);
        Assert.Equal(query(Rows().AsQueryable()), query(db.Entities.AsNoTracking()));
    }

    private static SingleEntityDbContext<Row> Create(TestCollection<Row> collection, MongoQueryProvider provider = MongoQueryProvider.NativeOnly)
        => SingleEntityDbContext.Create(
            collection,
            mb => mb.Entity<Row>(b =>
            {
                b.Property(r => r.Id).ValueGeneratedNever();
                b.Property(r => r.Level).HasConversion<string>();
                b.Property(r => r.Marks).HasConversion<string>();
                b.Property(r => r.Custom).HasConversion(v => "Med-" + v, v => Enum.Parse<Level>(v.Substring(4)));
                b.Property(r => r.Represented).HasBsonRepresentation(BsonType.String);
                b.Property(r => r.Optional).HasConversion<string>();
                b.OwnsMany(r => r.Parts, p => p.Property(x => x.Level).HasConversion<string>());
            }),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(provider);
            });

    private TestCollection<Row> Seed()
    {
        var collection = database.NewCollection<Row>(Guid.NewGuid().ToString("N")[..12]);
        using var db = Create(collection);
        db.AddRange(Rows());
        db.SaveChanges();
        return collection;
    }
}
