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

using System;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
#if EF9
using Microsoft.EntityFrameworkCore.Query;
#endif
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// ExecuteUpdate/ExecuteDelete refuse to turn a value into text where the server's text is not .NET's (#298): the write would store wrong
/// data, or the filter would pick the wrong documents, with no error. A number's format is not one of those differences.
/// </summary>
public class BulkTextFormRefusalTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private enum Kind { A, B }

    [Flags]
    private enum Marks { None = 0, Red = 1, Blue = 2 }

    private class Part
    {
        public string Name { get; set; } = "";
    }

    private class Detail
    {
        public int Number { get; set; }
        public Kind Kind { get; set; }
        public DateTime When { get; set; }
    }

    private class Item
    {
        public ObjectId _id { get; set; }
        public string Name { get; set; } = "";
        public string Out { get; set; } = "";
        public bool Flag { get; set; }
        public Kind Kind { get; set; }
        public Kind? MaybeKind { get; set; }
        public Kind? NoKind { get; set; }
        public Marks Marks { get; set; }
        public Kind NamedKind { get; set; }
        public Kind RepresentedKind { get; set; }
        public char Letter { get; set; }
        public float Ratio { get; set; }
        public DateTime When { get; set; }
        public DateTime? MaybeWhen { get; set; }
        public DateTimeOffset Moment { get; set; }
        public DateOnly Day { get; set; }
        public TimeOnly Time { get; set; }
        public int Number { get; set; }
        public int? MaybeNumber { get; set; }
        public ulong Total { get; set; }
        public Guid Key { get; set; }
        public List<Part> Parts { get; set; } = [];
        public Part First { get; set; } = new();
        public Part Second { get; set; } = new();
        public Detail Detail { get; set; } = new();
    }

    private static readonly Action<ModelBuilder> ConfigureModel = mb =>
    {
        mb.Entity<Item>().Property(e => e.NamedKind).HasConversion<string>();
        mb.Entity<Item>().Property(e => e.RepresentedKind).HasBsonRepresentation(BsonType.String);
        mb.Entity<Item>().OwnsMany(e => e.Parts);
        mb.Entity<Item>().ComplexProperty(e => e.Detail);
        // One CLR type, and a property of that name with another type in each.
        mb.Entity<Item>().OwnsOne(e => e.First, b => b.Property<string?>("Extra"));
        mb.Entity<Item>().OwnsOne(e => e.Second, b => b.Property<DateOnly>("Extra"));
    };

    public static TheoryData<MongoQueryProvider> NativeModes => new() { MongoQueryProvider.Native, MongoQueryProvider.NativeOnly };

    private static readonly string[] Cases =
    [
        "flags", "char", "date", "date format", "DateOnly", "TimeOnly", "concat flags", "concat char", "concat date", "concat captured date",
        "chosen date", "chosen other date", "coalesced date", "nested date", "chosen DateOnly", "chosen TimeOnly", "chosen DateTimeOffset", "chosen flags",
        "chosen constant date", "string.Concat chosen date", "ToString of chosen date", "date as IFormattable", "date as an object as IComparable", "DateTimeOffset as IFormattable", "date by name", "chosen date by name", "date by name as IFormattable", "DateOnly by name", "TimeOnly by name",
        "DateTimeOffset by name",
        "char by name", "flags by name", "ambiguous date by name", "complex date by name", "ToString of date by name", "ToUpper", "ToLower", "ToUpperInvariant", "ToLower concat"
    ];

    private static Expression<Func<Item, string>> ValueFor(string name)
    {
        var captured = new DateTime(2024, 3, 15, 0, 0, 0, DateTimeKind.Utc);
        return name switch
        {
            "flags" => i => i.Marks.ToString(),
            "char" => i => i.Letter.ToString(),
            "date" => i => i.When.ToString(),
            "date format" => i => i.When.ToString("yyyy-MM-dd"),
            "DateOnly" => i => i.Day.ToString(),
            "TimeOnly" => i => i.Time.ToString(),
            "concat flags" => i => i.Name + i.Marks,
            "concat char" => i => i.Name + i.Letter,
            "concat date" => i => i.Name + i.When,
            "concat captured date" => i => i.Name + captured,
            "chosen date" => i => i.Name + (i.Flag ? (object)i.When : i.Name),
            "chosen other date" => i => i.Name + (i.Flag ? i.Name : (object)i.When),
            "coalesced date" => i => i.Name + ((object?)i.MaybeWhen ?? "none"),
            "nested date" => i => i.Name + (i.Flag ? (object?)i.MaybeWhen ?? "none" : i.Name),
            "chosen DateOnly" => i => i.Name + (i.Flag ? (object)i.Day : i.Name),
            "chosen TimeOnly" => i => i.Name + (i.Flag ? (object)i.Time : i.Name),
            "chosen DateTimeOffset" => i => i.Name + (i.Flag ? (object)i.Moment : i.Name),
            "chosen flags" => i => i.Name + (i.Flag ? (object)i.Marks : i.Name),
            "chosen constant date" => i => i.Name + (i.Flag ? (object)captured : i.Name),
            "string.Concat chosen date" => i => string.Concat(i.Name, "-", i.Flag ? (object)i.When : i.Name),
            "ToString of chosen date" => i => (i.Flag ? (object)i.When : i.Name).ToString()!,
            "date as IFormattable" => i => i.Name + (IFormattable)i.When,
            "date as an object as IComparable" => i => i.Name + (i.Flag ? (IComparable)(object)i.When : i.Name),
            "DateTimeOffset as IFormattable" => i => i.Name + (IFormattable)i.Moment,
            "date by name" => i => i.Name + EF.Property<object>(i, "When"),
            "chosen date by name" => i => i.Name + (i.Flag ? EF.Property<object>(i, "MaybeWhen") : i.Name),
            "date by name as IFormattable" => i => i.Name + EF.Property<IFormattable>(i, "When"),
            "DateOnly by name" => i => i.Name + EF.Property<object>(i, "Day"),
            "TimeOnly by name" => i => i.Name + EF.Property<object>(i, "Time"),
            "DateTimeOffset by name" => i => i.Name + EF.Property<object>(i, "Moment"),
            "char by name" => i => i.Name + EF.Property<object>(i, "Letter"),
            "flags by name" => i => i.Name + EF.Property<object>(i, "Marks"),
            "ambiguous date by name" => i => i.Name + EF.Property<object>(i.Second, "Extra"),
            "complex date by name" => i => i.Name + EF.Property<object>(i.Detail, "When"),
            "ToString of date by name" => i => EF.Property<object>(i, "When").ToString()!,
            "ToUpper" => i => i.Name.ToUpper(),
            "ToLower" => i => i.Name.ToLower(),
            "ToUpperInvariant" => i => i.Name.ToUpperInvariant(),
            "ToLower concat" => i => i.Name.ToLower() + "!",
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    public static TheoryData<string, MongoQueryProvider> RefusedValues
    {
        get
        {
            var data = new TheoryData<string, MongoQueryProvider>();
            foreach (var name in Cases)
            {
                data.Add(name, MongoQueryProvider.Native);
                data.Add(name, MongoQueryProvider.NativeOnly);
            }

            return data;
        }
    }

    private SingleEntityDbContext<Item> Seed(MongoQueryProvider mode, out IMongoCollection<BsonDocument> raw)
    {
        var collection = database.NewCollection<Item>(values: [Guid.NewGuid().ToString("N")]);
        var db = SingleEntityDbContext.Create(collection, ConfigureModel, null, b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
        });
        db.Add(new Item
        {
            _id = ObjectId.GenerateNewId(), Name = "n", Flag = true, Kind = Kind.B, MaybeKind = Kind.B, Marks = Marks.Red | Marks.Blue, NamedKind = Kind.B, RepresentedKind = Kind.A,
            Letter = 'a', Ratio = 1.1f, When = new DateTime(2024, 3, 15, 13, 45, 0, DateTimeKind.Utc),
            MaybeWhen = new DateTime(2024, 3, 15, 13, 45, 0, DateTimeKind.Utc), Moment = new DateTimeOffset(2024, 3, 15, 13, 45, 0, TimeSpan.Zero), Day = new DateOnly(2024, 3, 15),
            Time = new TimeOnly(13, 45), Number = 7, Total = 7, Key = new Guid("11111111-2222-3333-4444-555555555555"),
            Parts = [new Part { Name = "p" }], Detail = new Detail { Number = 3, Kind = Kind.B }
        });
        db.SaveChanges();
        raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        return db;
    }

    // EF9's SetProperty takes the value as a delegate, so a value built as an expression has to be put into the tree by hand.
    private static int SetOut(IQueryable<Item> query, Expression<Func<Item, string>> value)
    {
#if EF9
        var calls = Expression.Parameter(typeof(SetPropertyCalls<Item>));
        Expression<Func<Item, string>> target = i => i.Out;
        var setProperty = typeof(SetPropertyCalls<Item>).GetMethods()
            .Single(m => m.Name == nameof(SetPropertyCalls<Item>.SetProperty) && m.GetParameters()[1].ParameterType.IsGenericType)
            .MakeGenericMethod(typeof(string));
        return query.ExecuteUpdate(
            Expression.Lambda<Func<SetPropertyCalls<Item>, SetPropertyCalls<Item>>>(
                Expression.Call(calls, setProperty, target, value), calls));
#else
        return query.ExecuteUpdate(s => s.SetProperty(i => i.Out, value));
#endif
    }

    [Theory]
    [MemberData(nameof(RefusedValues))]
    public void Update_refuses_a_value_whose_server_text_differs(string name, MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);

        var exception = Assert.ThrowsAny<InvalidOperationException>(
            () => SetOut(db.Entities, ValueFor(name)));

        // A refusal, not a driver failure. NativeOnly may refuse first, for having no native translation. EF11 puts the reason in the
        // inner exception.
        Assert.True(
            exception.ToString().Contains("different text") || exception.ToString().Contains("only ASCII") || exception.ToString().Contains("don't fall back"), exception.ToString());
        Assert.Equal("", raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void Delete_refuses_a_filter_whose_server_text_differs(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);

        // In .NET this matches nothing; on the server the text is "97", so it would delete the row.
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Where(i => i.Letter.ToString() != "a").ExecuteDelete());
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Where(i => i.Name + i.Marks != "nRed, Blue").ExecuteDelete());
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Entities.Where(i => i.Name + i.Letter != "na").OrderBy(i => i.Number).Take(1).ExecuteDelete());

        Assert.Equal(1, raw.CountDocuments(FilterDefinition<BsonDocument>.Empty));
    }

    // #535: in .NET none of these matches the row. On the server the text of the date is another, so each would delete it.
    [Theory]
    [MemberData(nameof(NativeModes))]
    public void Delete_refuses_a_filter_with_a_date_as_an_object(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);
        var text = "n" + db.Entities.AsNoTracking().Single().When;

        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Entities.Where(i => i.Name + (i.Flag ? (object)i.When : i.Name) != text).ExecuteDelete());
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Entities.Where(i => i.Name + ((object?)i.MaybeWhen ?? "none") != text).ExecuteDelete());
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Entities.Where(i => i.Name + EF.Property<object>(i, "When") != text).ExecuteDelete());

        Assert.Equal(1, raw.CountDocuments(FilterDefinition<BsonDocument>.Empty));
    }

    // #535: .NET writes the text of a captured value before the query runs.
    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_captured_object_has_its_NET_text(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);
        var when = new DateTime(2024, 3, 15, 13, 45, 0, DateTimeKind.Utc);

        object[] values =
        [
            when, DateOnly.FromDateTime(when), TimeOnly.FromDateTime(when), new DateTimeOffset(when), new TimeSpan(1, 2, 3), Guid.Empty,
            true, 'x', Marks.Red | Marks.Blue, "text", 7, 1.5
        ];
        foreach (var value in values)
        {
            var expected = "n" + value;
            Assert.Equal(1, SetOut(db.Entities, i => i.Name + value));
            Assert.Equal(expected, raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
            Assert.Equal(expected, db.Entities.Select(i => i.Name + value).Single());
            Assert.Equal(0, db.Entities.Where(i => i.Name + value != expected).ExecuteDelete());
        }

        IFormattable formattable = when;
        Assert.Equal(1, SetOut(db.Entities, i => i.Name + formattable));
        Assert.Equal("n" + formattable, raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
        Assert.Equal(0, db.Entities.Where(i => i.Name + formattable != "n" + formattable).ExecuteDelete());
        IComparable comparable = 'x';
        Assert.Equal(0, db.Entities.Where(i => i.Name + (i.Flag ? comparable : i.Name) != "nx").ExecuteDelete());
        ValueType valueType = when;
        Assert.Equal(0, db.Entities.Where(i => i.Name + valueType != "n" + valueType).ExecuteDelete());
        Enum marks = Marks.Red | Marks.Blue;
        Assert.Equal(0, db.Entities.Where(i => i.Name + marks != "nRed, Blue").ExecuteDelete());
        IFormattable number = 7;
        Assert.Equal(0, db.Entities.Where(i => i.Name + number != "n7").ExecuteDelete());

        object? none = null;
        Assert.Equal(1, SetOut(db.Entities, i => i.Name + none));
        Assert.Equal("n", raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
    }

    // #535: the type of the property counts, not the one that EF.Property is asked for.
    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_property_read_by_name_as_an_object_has_the_text_of_its_type(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);

        Assert.Equal(1, SetOut(db.Entities, i => i.Name + EF.Property<object>(i, "Kind")));
        Assert.Equal("nB", raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
        Assert.Equal("nTrue", db.Entities.Select(i => i.Name + EF.Property<object>(i, "Flag")).Single());
        Assert.Equal(0, db.Entities.Where(i => i.Name + EF.Property<object>(i, "Flag") != "nTrue").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.Name + EF.Property<object>(i, "Number") != "n7").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.Name + EF.Property<object>(i, "Name") != "nn").ExecuteDelete());
        Assert.Equal(1, db.Entities.Count(i => i.Name + EF.Property<object>(i, "MaybeKind") == "nB"));
        // A nullable one as an interface, or as an Enum.
        Assert.Equal("nB", db.Entities.Select(i => i.Name + EF.Property<Enum>(i, "MaybeKind")).Single());
        Assert.Equal(0, db.Entities.Where(i => i.Name + EF.Property<Enum>(i, "MaybeKind") != "nB").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.Name + EF.Property<IComparable>(i, "MaybeNumber") != "n").ExecuteDelete());
        // Of a complex property.
        Assert.Equal(0, db.Entities.Where(i => i.Name + EF.Property<object>(i.Detail, "Number") != "n3").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.Name + EF.Property<object>(i.Detail, "Kind") != "nB").ExecuteDelete());
        // Of the outer row.
        Assert.Equal(0, db.Entities.Where(i => !i.Parts.Any(p => p.Name + EF.Property<object>(i, "Kind") == "pB")).ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => !i.Parts.Any(p => p.Name + EF.Property<object>(i, "Flag") == "pTrue")).ExecuteDelete());
        // The server can't write these, and the driver would write the number.
        Assert.Equal("na", db.Entities.Select(i => i.Name + EF.Property<object>(i, "Letter")).Single());
        Assert.ThrowsAny<Exception>(() => db.Entities.Count(i => i.Name + EF.Property<object>(i, "Letter") == "na"));
        Assert.ThrowsAny<Exception>(() => db.Entities.Count(i => i.Name + EF.Property<object>(i, "Marks") == "nRed, Blue"));
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_value_cast_more_than_once_keeps_the_type_below_the_casts(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);
        var when = db.Entities.AsNoTracking().Single().When;

        Assert.Equal(0, db.Entities.Where(i => i.Name + (object)(object)(int)i.Kind != "n1").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.Name + (i.Flag ? (object)(object)(int)i.Kind : i.Name) != "n1").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.Name + (object)(object)(i.Number == 7) != "nTrue").ExecuteDelete());
        Assert.Equal(1, SetOut(db.Entities, i => i.Name + (object)(object)(int)i.Kind));
        Assert.Equal("n1", raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
        // The client computes it.
        Assert.Equal("n" + when, db.Entities.Select(i => i.Name + (IComparable)i.When).Single());
    }

    [Fact]
    public void An_interface_in_a_choice_is_still_computed_with_driver_LINQ()
    {
        using var db = Seed(MongoQueryProvider.DriverLinq, out _);

        Assert.Equal("n1", db.Entities.AsNoTracking().Select(i => new { i.Number, Text = i.Name + ((IComparable?)i.Parts.Count ?? i.Name) }).Single().Text);
    }

    // #543: the driver's BsonValue has no unsigned number, and made it -1.
    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_captured_whole_number_keeps_its_value(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);

        ulong large = ulong.MaxValue, next = long.MaxValue + 1UL, small = 5;
        foreach (var number in new ulong[] { large, next, long.MaxValue, small })
        {
            object boxed = number;
            Assert.Equal(0, db.Entities.Where(i => i.Name + number != "n" + number).ExecuteDelete());
            Assert.Equal(0, db.Entities.Where(i => i.Name + boxed != "n" + number).ExecuteDelete());
            Assert.Equal(0, db.Entities.Where(i => i.Name + (i.Flag ? boxed : i.Name) != "n" + number).ExecuteDelete());
            Assert.Equal(1, SetOut(db.Entities, i => i.Name + number));
            Assert.Equal("n" + number, raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
            Assert.Equal("n" + number, db.Entities.Select(i => i.Name + number).Single());
        }

        Assert.Equal(0, db.Entities.Where(i => i.Name + ulong.MaxValue != "n18446744073709551615").ExecuteDelete());
        var unsigned = uint.MaxValue;
        Assert.Equal(0, db.Entities.Where(i => i.Name + unsigned != "n4294967295").ExecuteDelete());

    }

    // #543
    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_captured_ulong_is_not_negative_in_a_computation(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out _);

        ulong large = ulong.MaxValue, next = long.MaxValue + 1UL, small = 5;
        Assert.Equal(0, db.Entities.Where(i => i.Total + 1 > large).ExecuteDelete());
        Assert.Equal(1, db.Entities.Count(i => i.Total % ulong.MaxValue == 7));
        Assert.Equal(1, db.Entities.Count(i => i.Total % large == 7));
        Assert.Equal(large, db.Entities.Select(i => i.Flag ? large : small).Single());
        Assert.Equal(next + 7, db.Entities.Select(i => next + i.Total).Single());
    }

    // The name of the enum instead of its number would delete the row, and a number that isn't turned into text fails the update.
    [Theory]
    [MemberData(nameof(NativeModes))]
    public void A_choice_between_values_of_different_types_keeps_the_type_of_each(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);
        var number = 5;

        Assert.Equal(0, db.Entities.Where(i => i.Name + (i.Flag ? (object)(int)i.Kind : i.Name) != "n1").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.Name + ((object?)(int?)i.MaybeKind ?? "none") != "n1").ExecuteDelete());
        Assert.Equal(1, SetOut(db.Entities, i => i.Name + (i.Flag ? (object)(int)i.Kind : i.Name)));
        Assert.Equal("n1", raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
        Assert.Equal(1, SetOut(db.Entities, i => i.Name + (i.Flag ? (object)number : "-")));
        Assert.Equal("n5", raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void Delete_matches_the_text_of_a_bool_and_an_enum(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out _);

        Assert.Equal(0, db.Entities.Where(i => i.Flag.ToString() != "True").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.Name + i.Kind != "nB").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.NoKind.ToString() != "").ExecuteDelete());
        Assert.Equal(0, db.Entities.Where(i => i.Name + i.Flag != "nTrue").OrderBy(i => i.Number).Take(1).ExecuteDelete());
        Assert.Equal(1, db.Entities.Where(i => i.Flag.ToString() == "True" && i.Kind.ToString().StartsWith("B")).ExecuteDelete());
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void Update_still_writes_text_that_the_server_gets_right(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);

        void Check(Expression<Func<Item, string>> value, string expected)
        {
            Assert.Equal(1, SetOut(db.Entities, value));
            Assert.Equal(expected, raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
        }

        var flag = true;
        Check(i => i.Name + i.Number, "n7");
        Check(i => i.Number.ToString(), "7");
        // The server writes a float as the double it is stored as.
        Check(i => i.Ratio.ToString(), "1.100000023841858");
        Check(i => i.Name + i.Ratio, "n1.100000023841858");
        Check(i => i.Name + 'z', "nz");
        Check(i => i.Name + flag.ToString(), "nTrue");
        Check(i => i.Flag.ToString(), "True");
        Check(i => i.Kind.ToString(), "B");
        Check(i => i.MaybeKind.ToString()!, "B");
        Check(i => i.NoKind.ToString()!, "");
        Check(i => i.MaybeNumber.ToString()!, "");
        Check(i => i.Name + i.Flag, "nTrue");
        Check(i => i.Name + i.Kind, "nB");
        Check(i => i.Name + i.NoKind, "n");
        Check(i => i.Name + true, "nTrue");
        Check(i => i.Name + flag, "nTrue");
        Check(i => string.Concat(i.Name, "-", i.Flag.ToString()), "n-True");
        Check(i => (i.Number > 0).ToString(), "True");
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void Delete_refuses_a_case_change_that_only_the_server_would_make(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);
        db.Entities.ExecuteUpdate(s => s.SetProperty(i => i.Name, "émile").SetProperty(i => i.Out, "ÉMILE"));

        // Each matches in .NET and not on the server, or the other way round.
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Where(i => i.Name.ToUpper() != i.Out).ExecuteDelete());
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Where(i => i.Name.ToUpper() == i.Out.ToUpper()).ExecuteDelete());

        Assert.Equal(1, raw.CountDocuments(FilterDefinition<BsonDocument>.Empty));
    }

    [Theory]
    [MemberData(nameof(NativeModes))]
    public void Delete_still_matches_a_case_change_against_a_known_value(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out _);
        db.Entities.ExecuteUpdate(s => s.SetProperty(i => i.Name, "émile"));
        var captured = "ÉMILE";

        Assert.Equal(0, db.Entities.Where(i => i.Name.ToUpper() != captured).ExecuteDelete());
        Assert.Equal(1, db.Entities.Where(i => i.Name.ToUpper() == captured && i.Name.ToUpper().StartsWith("É")).ExecuteDelete());
    }

    // The text of an enum that is stored as a string is what is stored. The Guid needs MongoDB 8.0.
    [Theory]
    [MemberData(nameof(NativeModes))]
    public void Update_still_writes_the_name_of_an_enum_stored_as_a_string_and_a_Guid(MongoQueryProvider mode)
    {
        using var db = Seed(mode, out var raw);

        db.Entities.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.NamedKind.ToString()));
        Assert.Equal("B", raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);

        db.Entities.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.RepresentedKind.ToString()));
        Assert.Equal("A", raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);

        db.Entities.ExecuteUpdate(s => s.SetProperty(i => i.Out, i => i.Key.ToString()));
        Assert.Equal("11111111-2222-3333-4444-555555555555", raw.Find(FilterDefinition<BsonDocument>.Empty).Single()["Out"].AsString);
    }
}

#endif
