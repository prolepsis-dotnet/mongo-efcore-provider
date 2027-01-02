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

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A <c>BsonRepresentation</c> that is the one the type has without it changes nothing about what is stored, so every query is translated as if
/// it weren't there: to the same MQL, and with the same rows as LINQ to objects (#740).
/// </summary>
public class DefaultRepresentationTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Level
    {
        Low,
        Mid,
        High
    }

    public class Part
    {
        public string? Name { get; set; }
        public int Count { get; set; }
    }

    // Each property has a twin that never gets a representation.
    public class Item
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? OtherName { get; set; }
        public int Count { get; set; }
        public int OtherCount { get; set; }
        public int? MaybeCount { get; set; }
        public int? OtherMaybeCount { get; set; }
        public long Big { get; set; }
        public long OtherBig { get; set; }
        public double Ratio { get; set; }
        public double OtherRatio { get; set; }
        public float Single { get; set; }
        public bool Flag { get; set; }
        public bool OtherFlag { get; set; }
        public bool? MaybeFlag { get; set; }
        public DateTime When { get; set; }
        public DateTime OtherWhen { get; set; }
        public decimal Price { get; set; }
        public decimal OtherPrice { get; set; }
        public Guid Key { get; set; }
        public Guid OtherKey { get; set; }
        public Level Level { get; set; }
        public Level OtherLevel { get; set; }
        public char Letter { get; set; }
        public char OtherLetter { get; set; }
        public TimeSpan Span { get; set; }
        public TimeSpan OtherSpan { get; set; }
        public Part Main { get; set; } = null!;
        public List<Part> Parts { get; set; } = [];
    }

    public class AttributeItem
    {
        public int Id { get; set; }

        [BsonRepresentation(BsonType.String)]
        public string? Name { get; set; }

        public string? OtherName { get; set; }

        [BsonRepresentation(BsonType.Int32)]
        public int Count { get; set; }

        [BsonRepresentation(BsonType.Boolean)]
        public bool Flag { get; set; }
    }

    private static object Ids(IQueryable<Item> rows)
        => rows.OrderBy(x => x.Id).Select(x => x.Id).ToList();

    // The second query is for LINQ to objects, where a member of null throws.
    private static readonly Dictionary<string, (Func<IQueryable<Item>, object> Query, Func<IQueryable<Item>, object>? Oracle)> Queries = new()
    {
        ["string Length"] = (q => Ids(q.Where(x => x.Name!.Length > 3)), q => Ids(q.Where(x => x.Name != null && x.Name.Length > 3))),
        ["string Length of a known value"] = (q => Ids(q.Where(x => x.Name != null && x.Name.Length <= 3)), null),
        ["string Trim"] = (q => Ids(q.Where(x => x.Name!.Trim() == "M")), q => Ids(q.Where(x => x.Name != null && x.Name.Trim() == "M"))),
        ["string and another"] = (q => Ids(q.Where(x => x.Name == x.OtherName)), null),
        ["string and not another"] = (q => Ids(q.Where(x => x.OtherName != x.Name)), null),
        ["string Substring"] = (
            q => Ids(q.Where(x => x.Name != null && x.Name.Length > 1 && x.Name.Substring(1) == "ary")), null),
        ["string concatenation"] = (q => q.OrderBy(x => x.Id).Select(x => x.Name + "-" + x.OtherName).ToList(), null),
        ["string coalesce"] = (q => q.OrderBy(x => x.Id).Select(x => x.Name ?? x.OtherName ?? "none").ToList(), null),
        ["string CompareTo another"] = (
            q => Ids(q.Where(x => x.Name != null && x.OtherName != null && x.Name.CompareTo(x.OtherName) > 0)),
            q => Ids(q.Where(x => x.Name != null && x.OtherName != null && string.CompareOrdinal(x.Name, x.OtherName) > 0))),
        ["string group key"] = (
            q => q.GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(r => r.Key, StringComparer.Ordinal).ToList(), null),
        ["string Distinct"] = (q => q.Select(x => x.Name).Distinct().ToList().Order(StringComparer.Ordinal).ToList(), null),
        ["string Max"] = (q => q.Where(x => x.Name == "Mary" || x.Name == "Mar").Max(x => x.Name)!, null),
        ["string sort by Length"] = (q => q.Where(x => x.Name != null).OrderBy(x => x.Name!.Length).ThenBy(x => x.Id).Select(x => x.Id).ToList(), null),

        ["int and another"] = (q => Ids(q.Where(x => x.Count == x.OtherCount)), null),
        ["int over another"] = (q => Ids(q.Where(x => x.Count > x.OtherCount)), null),
        ["int arithmetic"] = (q => Ids(q.Where(x => x.Count / 2 + 1 > 3)), null),
        ["int bits"] = (q => Ids(q.Where(x => (x.Count & 1) == 1)), null),
        ["int Sum"] = (q => q.Sum(x => x.Count), null),
        ["int Average"] = (q => q.Average(x => x.Count), null),
        ["int group"] = (
            q => q.GroupBy(x => x.Count).Select(g => new { g.Key, S = g.Sum(x => x.Count), M = g.Max(x => x.Big) }).ToList().OrderBy(r => r.Key).ToList(),
            null),
        ["int ToString"] = (q => q.OrderBy(x => x.Id).Select(x => x.Count.ToString()).ToList(), null),
        ["nullable int and another"] = (q => Ids(q.Where(x => x.MaybeCount == x.OtherMaybeCount)), null),
        ["nullable int arithmetic"] = (q => Ids(q.Where(x => x.MaybeCount + 1 > 3)), null),
        ["nullable int coalesce"] = (q => Ids(q.Where(x => (x.MaybeCount ?? 7) == 7)), null),
        ["nullable int Sum"] = (q => q.Sum(x => x.MaybeCount)!, null),
        ["long and another"] = (q => Ids(q.Where(x => x.Big >= x.OtherBig)), null),
        ["long arithmetic"] = (q => q.OrderBy(x => x.Id).Select(x => x.Big * 2).ToList(), null),
        ["double and another"] = (q => Ids(q.Where(x => x.Ratio < x.OtherRatio)), null),
        ["double Math"] = (q => Ids(q.Where(x => Math.Floor(x.Ratio) == 1)), null),
        ["decimal and another"] = (q => Ids(q.Where(x => x.Price > x.OtherPrice)), null),
        ["decimal arithmetic"] = (q => q.OrderBy(x => x.Id).Select(x => x.Price * 2).ToList(), null),
        ["decimal Sum"] = (q => q.Sum(x => x.Price), null),

        ["bool"] = (q => Ids(q.Where(x => x.Flag)), null),
        ["bool not"] = (q => Ids(q.Where(x => !x.Flag && x.OtherFlag)), null),
        ["bool and another"] = (q => Ids(q.Where(x => x.Flag == x.OtherFlag)), null),
        ["bool sort"] = (q => q.OrderBy(x => !x.Flag).ThenBy(x => x.Id).Select(x => x.Id).ToList(), null),
        ["bool conditional"] = (q => q.OrderBy(x => x.Id).Select(x => x.Flag ? x.Count : x.OtherCount).ToList(), null),
        ["nullable bool"] = (q => Ids(q.Where(x => x.MaybeFlag == true)), null),
        ["nullable bool coalesce"] = (q => Ids(q.Where(x => x.MaybeFlag ?? true)), null),

        ["Guid and another"] = (q => Ids(q.Where(x => x.Key == x.OtherKey)), null),
        ["Guid group key"] = (q => q.GroupBy(x => x.Key).Select(g => g.Key).ToList().Order().ToList(), null),
        ["enum and another"] = (q => Ids(q.Where(x => x.Level == x.OtherLevel)), null),
        ["enum over another"] = (q => Ids(q.Where(x => x.Level > x.OtherLevel)), null),
        ["enum conditional"] = (q => Ids(q.Where(x => (x.Flag ? x.Level : Level.High) == Level.High)), null),
        ["enum as its number"] = (q => q.Select(x => (int)x.Level).Distinct().Count(), null),
        ["enum group key"] = (q => q.GroupBy(x => x.Level).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(r => r.Key).ToList(), null),
        ["char"] = (q => Ids(q.Where(x => x.Letter == 'b')), null),
        ["char and another"] = (q => Ids(q.Where(x => x.Letter == x.OtherLetter)), null),
        ["TimeSpan and another"] = (q => Ids(q.Where(x => x.Span == x.OtherSpan)), null),

        ["owned string Length"] = (
            q => Ids(q.Where(x => x.Main.Name!.Length > 3)), q => Ids(q.Where(x => x.Main.Name != null && x.Main.Name.Length > 3))),
        ["owned string and another"] = (q => Ids(q.Where(x => x.Main.Name == x.OtherName)), null),
        ["owned element string and another"] = (q => Ids(q.Where(x => x.Parts.Any(p => p.Name == x.OtherName))), null),
        ["owned element string Length"] = (
            q => Ids(q.Where(x => x.Parts.Any(p => p.Name!.Length == 3))), q => Ids(q.Where(x => x.Parts.Any(p => p.Name != null && p.Name.Length == 3)))),
        ["owned element int Sum"] = (q => Ids(q.Where(x => x.Parts.Sum(p => p.Count) > 3)), null),
        ["Concat of both"] = (q => q.Select(x => x.Name).Concat(q.Select(x => x.OtherName)).ToList().Order(StringComparer.Ordinal).ToList(), null),
        ["join of both"] = (
            q => q.Join(q, x => x.Name, y => y.OtherName, (x, y) => new { A = x.Id, B = y.Id }).ToList().OrderBy(r => r.A).ThenBy(r => r.B).ToList(), null)
    };

    public static IEnumerable<object[]> QueryNames() => Queries.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(QueryNames))]
    public void A_default_representation_changes_nothing(string name)
    {
        var (query, oracle) = Queries[name];
        var collection = Seed<Item>(nameof(A_default_representation_changes_nothing));

        var (plain, plainMql) = Run(collection, query, represented: false);
        var (represented, representedMql) = Run(collection, query, represented: true);

        using var db = Create(collection, represented: true, []);
        var expected = (oracle ?? query)(db.Entities.AsNoTracking().ToList().AsQueryable());
        Assert.Equal(expected, plain);
        Assert.Equal(expected, represented);
        Assert.NotEmpty(plainMql);
        Assert.Equal(plainMql, representedMql);
    }

    [Fact]
    public void A_default_representation_from_an_attribute_changes_nothing()
    {
        var collection = Seed<AttributeItem>(nameof(A_default_representation_from_an_attribute_changes_nothing));
        using var db = SingleEntityDbContext.Create(collection);
        var rows = db.Entities.AsNoTracking().ToList();

        Assert.Equal([1, 6], db.Entities.Where(x => x.Name!.Length > 3).Select(x => x.Id).ToList().Order());
        Assert.Equal([2], db.Entities.Where(x => x.Name!.Trim() == "M").Select(x => x.Id));
        Assert.Equal(
            rows.Where(x => x.Name == x.OtherName).Select(x => x.Id).Order(),
            db.Entities.Where(x => x.Name == x.OtherName).Select(x => x.Id).ToList().Order());
        Assert.Equal(
            rows.Where(x => x.Flag && x.Count % 2 == 1).Select(x => x.Id).Order(),
            db.Entities.Where(x => x.Flag && x.Count % 2 == 1).Select(x => x.Id).ToList().Order());
    }

#if !EF8 // ExecuteUpdate and ExecuteDelete exist from EF9

    [Fact]
    public void Update_computes_a_value_for_a_member_of_a_complex_property()
    {
        var collection = Seed<ComplexItem>(nameof(Update_computes_a_value_for_a_member_of_a_complex_property));
        using var db = SingleEntityDbContext.Create(collection, modelBuilderAction: ConfigureComplex(BsonType.Int32));

        db.Entities.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.Main.Count, x => x.Main.Count + 1));

        Assert.Equal(5, Stored(1));
        Assert.Equal(BsonType.Int32, Stored(1).BsonType);

        BsonValue Stored(int id)
            => database.MongoDatabase.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName)
                .Find(new BsonDocument("_id", id)).Single()["Main"]["Count"];
    }

    [Fact]
    public void Update_of_a_member_of_a_complex_property_in_another_form_is_still_refused()
    {
        var collection = Seed<ComplexItem>(nameof(Update_of_a_member_of_a_complex_property_in_another_form_is_still_refused));
        using var db = SingleEntityDbContext.Create(collection, modelBuilderAction: ConfigureComplex(BsonType.String));

        var exception = Assert.Throws<InvalidOperationException>(
            () => db.Entities.ExecuteUpdate(s => s.SetProperty(x => x.Main.Count, x => x.Id)));
        Assert.Contains("BsonRepresentation", exception.FullMessage());
    }

    public class ComplexItem
    {
        public int Id { get; set; }
        public Part Main { get; set; } = null!;
    }

    private static Action<ModelBuilder> ConfigureComplex(BsonType type)
        => mb => mb.Entity<ComplexItem>().ComplexProperty(
            x => x.Main, b => b.Property(p => p.Count).Metadata.SetBsonRepresentation(type, null, null));

#if !EF9 // complex collections exist from EF10

    public class ComplexRow
    {
        public int Id { get; set; }
        public List<Option?> Options { get; set; } = [];
    }

    public class Option
    {
        public bool IsOn { get; set; }
    }

    [Fact]
    public void Delete_by_a_bool_of_a_complex_element_deletes_what_the_query_returns()
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(ComplexRow)) + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
        [
            new BsonDocument { { "_id", 1 }, { "Options", new BsonArray { BsonNull.Value, new BsonDocument("IsOn", true) } } },
            new BsonDocument { { "_id", 2 }, { "Options", new BsonArray { BsonNull.Value, new BsonDocument("IsOn", false) } } },
            new BsonDocument { { "_id", 3 }, { "Options", new BsonArray { BsonNull.Value } } },
            new BsonDocument { { "_id", 4 }, { "Options", new BsonArray() } }
        ]);
        using var db = SingleEntityDbContext.Create(
            database.OpenCollection<ComplexRow>(name),
            modelBuilderAction: mb => mb.Entity<ComplexRow>().ComplexCollection(
                x => x.Options, b => b.Property(o => o!.IsOn).Metadata.SetBsonRepresentation(BsonType.Boolean, null, null)));

        Assert.Equal([1], db.Entities.Where(x => x.Options.Any(o => o!.IsOn)).Select(x => x.Id));
        Assert.Equal(1, db.Entities.Where(x => x.Options.Any(o => o!.IsOn)).ExecuteDelete());
        Assert.Equal([2, 3, 4], db.Entities.Select(x => x.Id).ToList().Order());
    }

    [Fact]
    public void Delete_by_a_bool_of_a_complex_element_in_another_form_is_still_refused()
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(ComplexRow)) + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertOne(
            new BsonDocument { { "_id", 1 }, { "Options", new BsonArray { new BsonDocument("IsOn", "true") } } });
        using var db = SingleEntityDbContext.Create(
            database.OpenCollection<ComplexRow>(name),
            modelBuilderAction: mb => mb.Entity<ComplexRow>().ComplexCollection(
                x => x.Options, b => b.Property(o => o!.IsOn).Metadata.SetBsonRepresentation(BsonType.String, null, null)));

        var exception = Assert.ThrowsAny<Exception>(() => db.Entities.Where(x => x.Options.Any(o => o!.IsOn)).ExecuteDelete());
        Assert.Contains("element", exception.FullMessage());
        Assert.Equal(1, db.Entities.Count());
    }
#endif
#endif

    // Truncation isn't a matter of the form, but of what the server and the client make of a value that another program wrote.
    [Fact]
    public void A_truncated_number_is_still_computed_as_the_client_reads_it()
    {
        var collection = Seed<Item>(nameof(A_truncated_number_is_still_computed_as_the_client_reads_it));
        database.MongoDatabase.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName)
            .UpdateOne(new BsonDocument("_id", 1), new BsonDocument("$set", new BsonDocument("Count", 4.75)));
        using var db = SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb => Configure(mb, represented: false)
                .Property(x => x.Count).HasBsonRepresentation(BsonType.Int32, allowTruncation: true));

        Assert.Equal(4, db.Entities.AsNoTracking().Single(x => x.Id == 1).Count);
        Assert.Empty(db.Entities.Where(x => x.Id == 1 && x.Count * 2 > 8).Select(x => x.Id));
    }

    // The text of a TimeSpan doesn't sort as the values do, with the representation or without it (#300, #776).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_text_of_a_TimeSpan_is_not_sorted_or_compared(bool represented)
    {
        var collection = Seed<Item>(nameof(The_text_of_a_TimeSpan_is_not_sorted_or_compared));
        using var db = Create(collection, represented, []);
        var bound = TimeSpan.FromHours(2);

        AssertTimeSpanRefused(() => db.Entities.OrderBy(x => x.Span).Select(x => x.Id).ToList());
        AssertTimeSpanRefused(() => db.Entities.OrderByDescending(x => x.Span).ToList());
        AssertTimeSpanRefused(() => db.Entities.Select(x => x.Span).Distinct().OrderBy(s => s).ToList());
        AssertTimeSpanRefused(() => db.Entities.GroupBy(x => x.Span).OrderBy(g => g.Key).Select(g => g.Key).ToList());
        AssertTimeSpanRefused(() => db.Entities.Max(x => x.Span));
        AssertTimeSpanRefused(() => db.Entities.Where(x => x.Span > bound).ToList());
        AssertTimeSpanRefused(() => db.Entities.Where(x => x.Span <= x.OtherSpan).ToList());
        Assert.Equal([2], db.Entities.Where(x => x.Span == bound).Select(x => x.Id));

        static void AssertTimeSpanRefused(Action query)
            => Assert.Throws<NativeTranslationNotSupportedException>(query);
    }

    public enum UIntLevel : uint
    {
        Low,
        Mid,
        Top = uint.MaxValue
    }

    public enum ULongLevel : ulong
    {
        Low,
        Mid,
        Top = ulong.MaxValue
    }

    public class UnsignedPart
    {
        public UIntLevel UInt { get; set; }
        public ULongLevel ULong { get; set; }
    }

    public class UnsignedItem
    {
        public int Id { get; set; }
        public UIntLevel UInt { get; set; }
        public ULongLevel ULong { get; set; }
        public List<UnsignedPart> Parts { get; set; } = [];
    }

    // Without the representation these are refused, because the larger values are stored as negative numbers. Equality is right all the same.
    [Fact]
    public void An_enum_of_an_unsigned_type_is_compared_for_equality()
    {
        List<UnsignedItem> rows =
        [
            new() { Id = 1, UInt = UIntLevel.Top, ULong = ULongLevel.Mid, Parts = [new() { UInt = UIntLevel.Top, ULong = ULongLevel.Low }] },
            new() { Id = 2, UInt = UIntLevel.Mid, ULong = ULongLevel.Mid, Parts = [new() { UInt = UIntLevel.Low, ULong = ULongLevel.Mid }] },
            new() { Id = 3, UInt = UIntLevel.Top, ULong = ULongLevel.Low, Parts = [] }
        ];
        var collection = database.OpenCollection<UnsignedItem>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(UnsignedItem)) + Guid.NewGuid().ToString("N")[..8]);
        using (var seed = Create())
        {
            seed.AddRange(rows);
            seed.SaveChanges();
        }

        using var db = Create();
        var (uintTop, ulongMid) = (UIntLevel.Top, ULongLevel.Mid);
        AssertRows(q => q.Where(x => x.Parts.Any(p => p.UInt == x.UInt)).Select(x => x.Id), 1);
        AssertRows(q => q.Where(x => !x.Parts.Any(p => p.UInt == x.UInt)).Select(x => x.Id), 2, 3);
        AssertRows(q => q.Where(x => x.Parts.Any(p => p.ULong == x.ULong)).Select(x => x.Id), 2);
        AssertRows(q => q.GroupBy(x => x.UInt).Where(g => g.Key == uintTop).Select(g => g.Count()), 2);
        AssertRows(q => q.GroupBy(x => x.ULong).Where(g => g.Key == ulongMid).Select(g => g.Count()), 2);

        void AssertRows(Func<IQueryable<UnsignedItem>, IQueryable<int>> query, params int[] expected)
        {
            Assert.Equal(expected, query(rows.AsQueryable()).ToList().Order());
            Assert.Equal(expected, query(db.Entities).ToList().Order());
        }

        SingleEntityDbContext<UnsignedItem> Create()
            => SingleEntityDbContext.Create(
                collection,
                modelBuilderAction: mb =>
                {
                    var item = mb.Entity<UnsignedItem>();
                    item.Property(x => x.UInt).HasBsonRepresentation(BsonType.Int32);
                    item.Property(x => x.ULong).HasBsonRepresentation(BsonType.Int64);
                    item.OwnsMany(x => x.Parts, b =>
                    {
                        b.Property(p => p.UInt).HasBsonRepresentation(BsonType.Int32);
                        b.Property(p => p.ULong).HasBsonRepresentation(BsonType.Int64);
                    });
                });
    }

    public class DatedItem
    {
        public int Id { get; set; }
        public bool Flag { get; set; }
        public DateTime When { get; set; }
        public DateTime Local { get; set; }
        public DateTimeOffset Offset { get; set; }
        public DateTime? MaybeWhen { get; set; }
        public DateTime? MaybeLocal { get; set; }
        public DateOnly Day { get; set; }
        public TimeOnly Time { get; set; }
        public float Single { get; set; }
        public Part Main { get; set; } = null!;
    }

    // Without the representation these are wrong (#608, and the server computes with a float as a double) or refused (dates of two kinds).
    [Fact]
    public void A_date_or_float_is_still_computed_by_the_client()
    {
        using var db = CreateDated(out var rows);

        AssertSame(q => q.OrderBy(x => x.Id).Select(x => "a" + x.When));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => "a" + x.Day));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => "a" + x.Time));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => "a" + x.Offset.UtcDateTime));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => x.Single + "a"));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => "a" + x.When.AddDays(1)));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => new { x.Id, T = x.Flag ? "a" + x.Day : "none" }));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => (decimal)x.Single));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => (int)(x.Single * 10)));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => x.Flag ? x.When : x.Local));
        AssertSame(q => q.OrderBy(x => x.Id).Select(x => new { x.Id, D = x.Flag ? x.Local : x.When }));
        var captured = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Local);
        AssertSameKind(q => q.OrderBy(x => x.Id).Select(x => x.Flag ? x.When : x.Local));
        AssertSameKind(q => q.OrderBy(x => x.Id).Select(x => x.Flag ? x.Offset.DateTime : x.Offset.UtcDateTime));
        AssertSameKind(q => q.OrderBy(x => x.Id).Select(x => x.MaybeLocal ?? x.When));
        AssertSameKind(q => q.OrderBy(x => x.Id).Select(x => x.MaybeWhen ?? captured));
        AssertSameKind(q => q.OrderBy(x => x.Id).Select(x => x.MaybeLocal ?? captured));
        AssertSameKind(q => q.OrderBy(x => x.Id).Select(x => x.Flag ? captured : x.Local));

        var text = "a" + rows[0].Day;
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Where(x => "a" + x.Day == text).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.GroupBy(x => "a" + x.When).Select(g => g.Key).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Where(x => (decimal)x.Single == 1.1m).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Sum(x => (decimal)x.Single));
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Entities.GroupBy(x => x.Flag).Select(g => "a" + g.OrderBy(x => x.Id).First().Day).ToList());

        void AssertSameKind(Func<IQueryable<DatedItem>, IQueryable<DateTime>> query)
            => Assert.Equal(
                query(rows.AsQueryable()).ToList().Select(d => (d, d.Kind)), query(db.Entities).ToList().Select(d => (d, d.Kind)));

        void AssertSame<T>(Func<IQueryable<DatedItem>, IQueryable<T>> query)
            => Assert.Equal(query(rows.AsQueryable()).ToList(), query(db.Entities).ToList());
    }

    [Fact]
    public void Average_of_a_member_of_a_complex_property_filters_groups()
    {
        using var db = CreateDated(out var rows);

        Assert.Equal(
            rows.GroupBy(x => x.Flag).Where(g => g.Average(x => x.Main.Count) > 3).Select(g => g.Key),
            db.Entities.GroupBy(x => x.Flag).Where(g => g.Average(x => x.Main.Count) > 3).Select(g => g.Key).ToList());
        Assert.Equal(
            rows.GroupBy(x => x.Flag).OrderBy(g => g.Average(x => x.Main.Count)).Select(g => g.Key),
            db.Entities.GroupBy(x => x.Flag).OrderBy(g => g.Average(x => x.Main.Count)).Select(g => g.Key).ToList());
    }

    private SingleEntityDbContext<DatedItem> CreateDated(out List<DatedItem> rows)
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(DatedItem)) + Guid.NewGuid().ToString("N")[..8];
        var db = SingleEntityDbContext.Create(
            database.OpenCollection<DatedItem>(name),
            modelBuilderAction: mb =>
            {
                var item = mb.Entity<DatedItem>();
                item.Property(x => x.When).HasBsonRepresentation(BsonType.DateTime);
                item.Property(x => x.Local).HasDateTimeKind(DateTimeKind.Local).HasBsonRepresentation(BsonType.DateTime);
                item.Property(x => x.Offset).HasBsonRepresentation(BsonType.Document);
                item.Property(x => x.MaybeWhen).HasBsonRepresentation(BsonType.DateTime);
                item.Property(x => x.MaybeLocal).HasDateTimeKind(DateTimeKind.Local).HasBsonRepresentation(BsonType.DateTime);
                item.Property(x => x.Day).HasBsonRepresentation(BsonType.DateTime);
                item.Property(x => x.Time).HasBsonRepresentation(BsonType.Int64);
                item.Property(x => x.Single).HasBsonRepresentation(BsonType.Double);
                item.ComplexProperty(x => x.Main, b => b.Property(p => p.Count).Metadata.SetBsonRepresentation(BsonType.Int32, null, null));
            });
        db.AddRange(Enumerable.Range(1, 4).Select(i => new DatedItem
        {
            Id = i,
            Flag = i % 2 == 0,
            When = new DateTime(2021, 6, i, 13, 30, 5, DateTimeKind.Utc),
            Local = new DateTime(2021, 7, i, 13, 30, 5, DateTimeKind.Local),
            Offset = new DateTimeOffset(2021, 6, i, 13, 30, 5, TimeSpan.FromHours(i)),
            MaybeWhen = i == 2 ? null : new DateTime(2021, 8, i, 1, 0, 0, DateTimeKind.Utc),
            MaybeLocal = i == 3 ? null : new DateTime(2021, 9, i, 1, 0, 0, DateTimeKind.Local),
            Day = new DateOnly(2021, 6, i),
            Time = new TimeOnly(13, i),
            Single = i + 0.1f,
            Main = new Part { Name = "m", Count = i * 2 - i % 2 }
        }));
        db.SaveChanges();
        db.ChangeTracker.Clear();
        rows = db.Entities.AsNoTracking().OrderBy(x => x.Id).ToList();
        return db;
    }

    [Fact]
    public void Another_form_is_still_refused()
    {
        var collection = Seed<Item>(nameof(Another_form_is_still_refused));
        using var db = SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb =>
            {
                var item = Configure(mb, represented: false);
                item.Property(x => x.When).HasBsonRepresentation(BsonType.String);
                item.Property(x => x.Key).HasBsonRepresentation(BsonType.String);
                item.Property(x => x.Level).HasBsonRepresentation(BsonType.String);
                item.Property(x => x.Letter).HasBsonRepresentation(BsonType.String);
                item.Property(x => x.Price).HasBsonRepresentation(BsonType.Double);
                item.Property(x => x.Span).HasBsonRepresentation(BsonType.Int64);
            });

        AssertRefused(() => db.Entities.Where(x => x.When == x.OtherWhen).Select(x => x.Id).ToList());
        AssertRefused(() => db.Entities.Where(x => x.Key == x.OtherKey).Select(x => x.Id).ToList());
        AssertRefused(() => db.Entities.Where(x => x.Level == x.OtherLevel).Select(x => x.Id).ToList());
        AssertRefused(() => db.Entities.Where(x => x.Letter == x.OtherLetter).Select(x => x.Id).ToList());
        AssertRefused(() => db.Entities.Where(x => x.Span == x.OtherSpan).Select(x => x.Id).ToList());
        AssertRefused(() => db.Entities.Where(x => x.Price == x.OtherPrice).Select(x => x.Id).ToList());

        static void AssertRefused(Action query)
            => Assert.Throws<NativeTranslationNotSupportedException>(query);
    }

    private static (object Result, List<string> Mql) Run(TestCollection<Item> collection, Func<IQueryable<Item>, object> query, bool represented)
    {
        var mql = new List<string>();
        using var db = Create(collection, represented, mql);
        return (query(db.Entities.AsNoTracking()), mql);
    }

    private static SingleEntityDbContext<Item> Create(TestCollection<Item> collection, bool represented, List<string> mql)
        => SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb => Configure(mb, represented),
            optionsBuilderAction: b => b
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .EnableSensitiveDataLogging()
                .LogTo(
                    message => mql.Add(message[message.IndexOf(collection.CollectionNamespace.CollectionName, StringComparison.Ordinal)..]),
                    (id, _) => id.Name?.EndsWith("ExecutedMqlQuery", StringComparison.Ordinal) == true));

    private static Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Item> Configure(ModelBuilder mb, bool represented)
    {
        var item = mb.Entity<Item>();
        item.OwnsOne(x => x.Main, b => b.Property(p => p.Count));
        item.OwnsMany(x => x.Parts, b => b.Property(p => p.Count));
        if (represented)
        {
            item.Property(x => x.Name).HasBsonRepresentation(BsonType.String);
            item.Property(x => x.Count).HasBsonRepresentation(BsonType.Int32);
            item.Property(x => x.MaybeCount).HasBsonRepresentation(BsonType.Int32);
            item.Property(x => x.Big).HasBsonRepresentation(BsonType.Int64);
            item.Property(x => x.Ratio).HasBsonRepresentation(BsonType.Double);
            item.Property(x => x.Flag).HasBsonRepresentation(BsonType.Boolean);
            item.Property(x => x.MaybeFlag).HasBsonRepresentation(BsonType.Boolean);
            item.Property(x => x.Price).HasBsonRepresentation(BsonType.Decimal128);
            item.Property(x => x.Level).HasBsonRepresentation(BsonType.Int32);
            item.Property(x => x.Letter).HasBsonRepresentation(BsonType.Int32);
            item.Property(x => x.Span).HasBsonRepresentation(BsonType.String);
            item.OwnsOne(x => x.Main, b =>
            {
                b.Property(p => p.Name).HasBsonRepresentation(BsonType.String);
                b.Property(p => p.Count).HasBsonRepresentation(BsonType.Int32);
            });
            item.OwnsMany(x => x.Parts, b =>
            {
                b.Property(p => p.Name).HasBsonRepresentation(BsonType.String);
                b.Property(p => p.Count).HasBsonRepresentation(BsonType.Int32);
            });
        }

        return item;
    }

    private TestCollection<T> Seed<T>(string test) where T : class
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(test) + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
        [
            Row(1, "Mary", "Mary", 4, 4, 3, 3, "Mary", "Mar"),
            Row(2, " M ", "M", 5, 3, 2, 4, "M", "Mary"),
            Row(3, "Mar", "Zed", 9, 10, BsonNull.Value, BsonNull.Value, null),
            Row(4, BsonNull.Value, BsonNull.Value, 0, 0, null, null, BsonNull.Value, BsonNull.Value, "Ann"),
            Row(5, null, BsonNull.Value, -3, 2, null, 7, "Long name"),
            Row(6, "Zelda", null, 7, 7, 7, 7, "", "Zelda")
        ]);
        return database.OpenCollection<T>(name);
    }

    // A null of C# is a missing element.
    private static BsonDocument Row(
        int id, BsonValue? name, BsonValue? otherName, int count, int otherCount, BsonValue? maybe, BsonValue? otherMaybe, BsonValue? mainName,
        params BsonValue?[] partNames)
    {
        var day = new DateTime(2020, 12, 30, 0, 0, 0, DateTimeKind.Utc);
        var row = new BsonDocument
        {
            { "_id", id }, { "Count", count }, { "OtherCount", otherCount },
            { "Big", count * 10_000_000_000L }, { "OtherBig", otherCount * 10_000_000_000L },
            { "Ratio", count / 4.0 }, { "OtherRatio", otherCount / 3.0 },
            { "Single", count / 4.0 },
            { "Flag", id % 2 == 0 }, { "OtherFlag", id % 3 == 0 },
            { "When", day.AddDays(id) }, { "OtherWhen", day.AddDays(id % 3) },
            { "Price", new BsonDecimal128(count + 0.10m) }, { "OtherPrice", new BsonDecimal128(otherCount + 0.1m) },
            { "Key", Key(id % 4) }, { "OtherKey", Key(id % 2) },
            { "Level", id % 3 }, { "OtherLevel", id % 2 },
            { "Letter", 'a' + id % 3 }, { "OtherLetter", 'a' + id % 2 },
            { "Span", TimeSpan.FromHours(id).ToString() }, { "OtherSpan", TimeSpan.FromHours(id % 4).ToString() },
            { "Main", Part(mainName, count) },
            { "Parts", new BsonArray(partNames.Select((n, i) => Part(n, i + 2))) }
        };
        Add(row, "Name", name);
        Add(row, "OtherName", otherName);
        Add(row, "MaybeCount", maybe);
        Add(row, "OtherMaybeCount", otherMaybe);
        Add(row, "MaybeFlag", id == 4 ? BsonNull.Value : id == 5 ? null : id % 2 == 0);
        return row;

        static BsonBinaryData Key(int n) => new(new Guid(n, 0, 0, new byte[8]), GuidRepresentation.Standard);

        static BsonDocument Part(BsonValue? name, int count)
        {
            var part = new BsonDocument("Count", count);
            Add(part, "Name", name);
            return part;
        }

        static void Add(BsonDocument document, string name, BsonValue? value)
        {
            if (value is not null)
            {
                document.Add(name, value);
            }
        }
    }
}
