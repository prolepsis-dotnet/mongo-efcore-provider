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

using System.Collections;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A group key constructed from stored numbers, <c>new DateTime(p.Year, p.Month, 1)</c>. The server checks that the date exists, and reads the numbers as .NET does,
/// or the query is refused.
/// </summary>
public class NativeGroupByDateFromStoredNumbersTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static Period[] Periods()
        => [NewPeriod(1, 2024, 1, 31), NewPeriod(2, 2024, 1, 31), NewPeriod(3, 2024, 2, 29), NewPeriod(4, 2023, 12, 1)];

    public static TheoryData<string, bool, Func<IQueryable<Period>, IEnumerable>> Queries()
    {
        var from = new DateTime(2024, 1, 1);
        var year = 2020;
        return new TheoryData<string, bool, Func<IQueryable<Period>, IEnumerable>>
        {
            { "year and month", true, q => q.GroupBy(p => new DateTime(p.Year, p.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "all three", true, q => q.GroupBy(p => new DateTime(p.Year, p.Month, p.Day)).Select(g => new { g.Key, N = g.Count() }) },
            { "bare key", true, q => q.GroupBy(p => new DateTime(p.Year, p.Month, 1)).Select(g => g.Key) },
            { "filtered and sorted", true, q => q.GroupBy(p => new DateTime(p.Year, p.Month, 1)).Where(g => g.Key >= from).OrderBy(g => g.Key).Select(g => new { g.Key, N = g.Count() }) },
            { "beside a variable", true, q => q.GroupBy(p => new DateTime(year, p.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "beside a stored date", true, q => q.GroupBy(p => new DateTime(p.At.Year, p.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "small numbers", true, q => q.GroupBy(p => new DateTime(p.Year, p.ShortMonth, p.ByteDay)).Select(g => new { g.Key, N = g.Count() }) },
            { "stored as another number", false, q => q.GroupBy(p => new DateTime(p.Year, p.LongMonth, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "optional", true, q => q.Where(p => p.Optional != null).GroupBy(p => new DateTime(p.Year, p.Optional!.Value, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "optional, cast", true, q => q.Where(p => p.Optional != null).GroupBy(p => new DateTime(p.Year, (int)p.Optional!, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "in a composite key", true, q => q.GroupBy(p => new { Month = new DateTime(p.Year, p.Month, 1), p.Day }).Select(g => new { g.Key, N = g.Count() }) },
            { "after a Select", true, q => q.Select(p => new { Y = p.Year, M = p.Month, p.Day }).GroupBy(p => new DateTime(p.Y, p.M, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "joined", true, q => q.Join(q, o => o.Id, i => i.Id, (o, i) => new { o, i }).GroupBy(p => new DateTime(p.i.Year, p.i.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "joined, of both", true, q => q.Join(q, o => o.Id, i => i.Id, (o, i) => new { o, i }).GroupBy(p => new DateTime(p.o.Year, p.i.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "owned", true, q => q.GroupBy(p => new DateTime(p.Part.Year, p.Part.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "stored as text", false, q => q.GroupBy(p => new DateTime(p.Year, p.TextMonth, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "converted", false, q => q.GroupBy(p => new DateTime(p.Year, p.ConvertedMonth, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "large type", false, q => q.GroupBy(p => new DateTime(p.Year, (int)p.Large, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "enum", false, q => q.GroupBy(p => new DateTime(p.Year, (int)p.EnumMonth, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "computed", false, q => q.GroupBy(p => new DateTime(p.Year, p.Month + 1, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "double", false, q => q.GroupBy(p => new DateTime(p.Year, (int)p.Double, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "left joined", false, q => q.GroupJoin(q.Where(i => i.Id > 2), o => o.Id, i => i.Id, (o, l) => new { o, l }).SelectMany(x => x.l.DefaultIfEmpty(), (x, i) => new { x.o, i }).GroupBy(p => new DateTime(p.i!.Year, p.i.Month, 1)).Select(g => new { g.Key, N = g.Count() }) },
            { "left joined, nullable", false, q => q.GroupJoin(q.Where(i => i.Id > 2), o => o.Id, i => i.Id, (o, l) => new { o, l }).SelectMany(x => x.l.DefaultIfEmpty(), (x, i) => new { x.o, i }).GroupBy(p => (DateTime?)new DateTime(p.i!.Year, p.i.Month, 1)).Select(g => new { g.Key, N = g.Count() }) }
        };
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void Is_right_or_refused(string name, bool translated, Func<IQueryable<Period>, IEnumerable> query)
    {
        var collection = NewCollection(name, Periods());

        foreach (var mode in translated ? new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native } : [MongoQueryProvider.NativeOnly])
        {
            using var db = CreateContext(collection, mode);
            if (translated)
                Assert.Equal(Rows(query(Periods().AsQueryable())), Rows(query(db.Entities)));
            else
                Assert.Contains("could not be translated", Assert.ThrowsAny<InvalidOperationException>(() => Rows(query(db.Entities))).Message);
        }
    }

    public static TheoryData<string, Func<IQueryable<Period>, IEnumerable>, Action<Period>> Mistakes()
        => new()
        {
            { "month 13", q => q.GroupBy(p => new DateTime(p.Year, p.Month, 1)).Select(g => new { g.Key, N = g.Count() }), p => p.Month = 13 },
            { "day 31 in April", q => q.GroupBy(p => new DateTime(p.Year, p.Month, p.Day)).Select(g => new { g.Key, N = g.Count() }), p => (p.Month, p.Day) = (4, 31) },
            { "year 0", q => q.GroupBy(p => new DateTime(p.Year, 1, 1)).Select(g => new { g.Key, N = g.Count() }), p => p.Year = 0 },
            { "negative month", q => q.GroupBy(p => new DateTime(p.Year, p.Month, 1)).Select(g => new { g.Key, N = g.Count() }), p => p.Month = -1 },
            { "too large for the server", q => q.GroupBy(p => new DateTime(p.Year, p.Month, 1)).Select(g => new { g.Key, N = g.Count() }), p => p.Month = int.MaxValue },
            { "null", q => q.GroupBy(p => new DateTime(p.Year, p.Optional!.Value, 1)).Select(g => new { g.Key, N = g.Count() }), p => p.Optional = null },
            { "null month and day", q => q.GroupBy(p => new DateTime(p.Year, p.Optional!.Value, p.OptionalDay!.Value)).Select(g => new { g.Key, N = g.Count() }), p => p.Optional = p.OptionalDay = null },
            { "null month and day, counted", q => q.GroupBy(p => new DateTime(p.Year, p.Optional!.Value, p.OptionalDay!.Value)).Select(g => g.Count()), p => p.Optional = p.OptionalDay = null },
            { "all null", q => q.GroupBy(p => new DateTime(p.OptionalYear!.Value, p.Optional!.Value, p.OptionalDay!.Value)).Select(g => g.Key), p => p.OptionalYear = p.Optional = p.OptionalDay = null },
            { "null with a time", q => q.GroupBy(p => new DateTime(p.Year, p.Optional!.Value, p.OptionalDay!.Value, p.Optional!.Value, p.Optional!.Value, p.Optional!.Value)).Select(g => g.Key), p => p.Optional = p.OptionalDay = null }
        };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Fails_for_a_row_that_makes_no_date(string name, Func<IQueryable<Period>, IEnumerable> query, Action<Period> change)
    {
        var periods = Periods();
        (periods[3].Optional, periods[3].OptionalDay) = (12, 1);
        change(periods[2]);
        var collection = NewCollection(name, periods);
        Assert.ThrowsAny<Exception>(() => Rows(query(periods.AsQueryable())));

        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(collection, mode);
            Assert.Throws<MongoCommandException>(() => Rows(query(db.Entities)));
            Assert.Equal(Rows(query(periods.Where(p => p.Id != 3).AsQueryable())), Rows(query(db.Entities.Where(p => p.Id != 3))));
        }
    }

    [Theory]
    [InlineData("Month")]
    [InlineData("Year")]
    public void Fails_for_a_number_that_is_missing(string element)
    {
        var collection = NewCollection("missing " + element, Periods());
        collection.Raw.UpdateOne(new BsonDocument("_id", 3), new BsonDocument("$unset", new BsonDocument(element, "")));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        Assert.Contains(
            "There is no such date: ",
            Assert.Throws<MongoCommandException>(() => db.Entities.GroupBy(p => new DateTime(p.Year, p.Month, 1)).Select(g => g.Count()).ToList()).Message);
    }

    private static List<string> Rows(IEnumerable rows)
        => rows.Cast<object>().Select(row => row switch { DateTime key => $"{key:O} {key.Kind}", int count => count.ToString(), _ => Describe(row) }).OrderBy(row => row, StringComparer.Ordinal).ToList();

    private static string Describe(object row)
        => string.Join(", ", row.GetType().GetProperties().Select(
            p => p.GetValue(row) switch
            {
                DateTime date => $"{date:O} {date.Kind}",
                int number => number.ToString(),
                var key => "{" + Describe(key!) + "}"
            }));

    private TestCollection<Period> NewCollection(string name, Period[] periods)
    {
        var collection = database.NewCollection<Period>(prefix: name.Replace(' ', '_').Replace(",", ""));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        db.AddRange(periods);
        db.SaveChanges();
        return collection;
    }

    private static SingleEntityDbContext<Period> CreateContext(TestCollection<Period> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            b => b.Entity<Period>(
                e =>
                {
                    e.Property(p => p.ConvertedMonth).HasConversion(month => month * 100, stored => stored / 100);
                    e.OwnsOne(p => p.Part);
                }),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

    private static Period NewPeriod(int id, int year, int month, int day)
        => new()
        {
            Id = id, Year = year, Month = month, Day = day, At = new DateTime(year, month, day, 12, 0, 0, DateTimeKind.Utc), ShortMonth = (short)month, ByteDay = (byte)day,
            LongMonth = month, Optional = id == 4 ? null : month, OptionalYear = year, OptionalDay = id == 4 ? null : day, TextMonth = month, ConvertedMonth = month, Large = month, EnumMonth = (MonthName)month, Double = month,
            Part = new YearMonth { Year = year, Month = month }
        };

    public class Period
    {
        public int Id { get; set; }
        public int Year { get; set; }
        public int Month { get; set; }
        public int Day { get; set; }
        public DateTime At { get; set; }
        public short ShortMonth { get; set; }
        public byte ByteDay { get; set; }

        [BsonRepresentation(BsonType.Int64)]
        public int LongMonth { get; set; }

        public int? OptionalYear { get; set; }
        public int? Optional { get; set; }
        public int? OptionalDay { get; set; }

        [BsonRepresentation(BsonType.String)]
        public int TextMonth { get; set; }

        public int ConvertedMonth { get; set; }
        public long Large { get; set; }
        public MonthName EnumMonth { get; set; }
        public double Double { get; set; }
        public YearMonth Part { get; set; } = null!;
    }

    public class YearMonth
    {
        public int Year { get; set; }
        public int Month { get; set; }
    }

    public enum MonthName
    {
        January = 1,
        February = 2,
        December = 12
    }
}
