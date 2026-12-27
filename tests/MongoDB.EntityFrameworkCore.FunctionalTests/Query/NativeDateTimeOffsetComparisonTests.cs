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

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Two <see cref="DateTimeOffset"/> values are equal, and ordered, by their instants, whatever their offsets. Each query here is run by the server
/// and compared with the same predicate in memory.
/// </summary>
public class NativeDateTimeOffsetComparisonTests(TemporaryDatabaseFixture database)
    : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTimeOffset Base = new(2024, 3, 15, 18, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Old = new(1931, 3, 15, 18, 30, 0, 200, TimeSpan.Zero);

    private static readonly Entity[] Rows =
    [
        Row(1, Base.ToOffset(TimeSpan.FromHours(5))),
        Row(2, Base.AddTicks(1).ToOffset(TimeSpan.FromHours(-3)), Base),
        Row(3, Base.AddTicks(-1).ToOffset(TimeSpan.FromHours(14)), Base.AddTicks(-1)),
        Row(4, Base, Base.ToOffset(TimeSpan.FromHours(2))),
        Row(5, Base.AddDays(-1), Base.AddDays(1)),
        Row(6, Base.AddDays(1).ToOffset(TimeSpan.FromHours(-11)), Base.AddDays(-1)),
        // Before 1970 the stored date rounds toward the epoch, so these differ from each other only in their ticks.
        Row(7, Old.AddTicks(4).ToOffset(TimeSpan.FromHours(1))),
        Row(8, Old.AddTicks(6), Old.AddTicks(4))
    ];

    private static Entity Row(int id, DateTimeOffset value, DateTimeOffset? optional = null)
        // Whole milliseconds and UTC, as a DateTime is stored.
    {
        var when = new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond - id % 3 * TimeSpan.TicksPerHour, DateTimeKind.Utc);
        return new Entity { Id = id, Value = value, Optional = optional, When = when, OptionalWhen = id % 2 == 0 ? when : null };
    }

    public static TheoryData<string> Probes
        => [Base.ToString("O"), Base.ToOffset(TimeSpan.FromHours(5)).ToString("O"), Old.AddTicks(4).ToString("O")];

    [Theory]
    [MemberData(nameof(Probes))]
    public void Comparisons_with_a_parameter_use_the_instant(string probeText)
    {
        var probe = DateTimeOffset.Parse(probeText, null, System.Globalization.DateTimeStyles.RoundtripKind);
        var other = probe.ToUniversalTime();

        Check(e => e.Value == probe);
        Check(e => e.Value != probe);
        Check(e => e.Value < probe);
        Check(e => e.Value <= probe);
        Check(e => e.Value > probe);
        Check(e => e.Value >= probe);
        Check(e => probe < e.Value);
        Check(e => e.Value.Equals(probe));
        Check(e => !(e.Value < other));
        Check(e => e.Value == probe || e.Id == 6);

        Check(e => e.Optional == probe);
        Check(e => e.Optional != probe);
        Check(e => e.Optional < probe);
        Check(e => e.Optional >= probe);
        Check(e => !(e.Optional > probe));
    }

    [Fact]
    public void Comparisons_with_a_null_parameter_match_dotnet()
    {
        DateTimeOffset? none = null;

        Check(e => e.Optional == none);
        Check(e => e.Optional != none);
        Check(e => e.Optional < none);
        Check(e => e.Optional >= none);
        Check(e => e.Optional == null);
    }

    [Fact]
    public void Comparisons_between_two_fields_use_the_instant()
    {
        Check(e => e.Value == e.Optional);
        Check(e => e.Value != e.Optional);
        Check(e => e.Value < e.Optional);
        Check(e => e.Value >= e.Optional);
        Check(e => !(e.Value > e.Optional));
    }

    [Fact]
    public void Contains_uses_the_instant()
    {
        var list = new List<DateTimeOffset> { Base.ToOffset(TimeSpan.FromHours(-7)), Old.AddTicks(4) };
        var withNull = new List<DateTimeOffset?> { Base.ToOffset(TimeSpan.FromHours(-7)), null };
        var empty = new List<DateTimeOffset>();

        Check(e => list.Contains(e.Value));
        Check(e => !list.Contains(e.Value));
        Check(e => empty.Contains(e.Value));
        Check(e => withNull.Contains(e.Optional));
        Check(e => !withNull.Contains(e.Optional));
    }

    [Fact]
    public void TimeOfDay_is_the_clock_time_after_Distinct_and_in_Max_and_Min()
    {
        var times = Rows.Select(r => r.Value.TimeOfDay).ToList();
        using var db = CreateContext(Seed());

        Assert.Equal(times.Distinct().Order(), db.Entities.Select(e => e.Value.TimeOfDay).Distinct().AsEnumerable().Order());
        Assert.Equal(
            times.Distinct().Where(t => t > TimeSpan.FromHours(12)).Order(),
            db.Entities.Select(e => new { T = e.Value.TimeOfDay }).Distinct().Where(a => a.T > TimeSpan.FromHours(12))
                .AsEnumerable().Select(a => a.T).Order());
        Assert.Equal(times.Max(), db.Entities.Select(e => e.Value.TimeOfDay).Max());
        Assert.Equal(times.Min(), db.Entities.Select(e => e.Value.TimeOfDay).Distinct().Min());
    }

    [Fact]
    public void Comparisons_in_a_projection_use_the_instant()
    {
        var probe = Base.ToOffset(TimeSpan.FromHours(9));
        using var db = CreateContext(Seed());

        var actual = db.Entities.OrderBy(e => e.Id)
            .Select(e => new
            {
                e.Id,
                Equal = e.Value == probe,
                Less = e.Optional < probe,
                NotEqual = e.Optional != probe,
                NotLess = !(e.Optional < probe),
                Fields = e.Value < e.Optional
            }).ToList();

        Assert.Equal(
            Rows.Select(e => new
            {
                e.Id,
                Equal = e.Value == probe,
                Less = e.Optional < probe,
                NotEqual = e.Optional != probe,
                NotLess = !(e.Optional < probe),
                Fields = e.Value < e.Optional
            }), actual);
    }

    [Fact]
    public void Clock_members_compare_the_clock_time_of_the_offset()
    {
        // Unspecified, as a literal is: it is a clock time, and no time zone applies to it.
        var clock = new DateTime(2024, 3, 15, 23, 30, 0);
        var date = new DateTime(2024, 3, 16);
        var time = new TimeSpan(18, 30, 0);
        var oneTickLater = time.Add(TimeSpan.FromTicks(1));
        var dates = new List<DateTime> { new(2024, 3, 15), new(1931, 3, 15) };

        Check(e => e.Value.DateTime == clock);
        Check(e => e.Value.DateTime != clock);
        Check(e => e.Value.DateTime < clock);
        Check(e => clock <= e.Value.DateTime);
        Check(e => e.Value.Date == date);
        Check(e => e.Value.Date > new DateTime(2024, 3, 15));
        Check(e => !(e.Value.Date >= date));
        Check(e => e.Value.TimeOfDay == time);
        Check(e => e.Value.TimeOfDay == oneTickLater);
        Check(e => e.Value.TimeOfDay > time);
        Check(e => !(e.Value.TimeOfDay <= time));
        Check(e => e.Value.Date == e.Value.DateTime);
        Check(e => dates.Contains(e.Value.Date));

        Check(e => e.Optional != null && e.Optional.Value.Date == date);
        Check(e => e.Optional == null || e.Optional.Value.TimeOfDay < time);
        Check(e => !(e.Optional != null && e.Optional.Value.DateTime > clock));
    }

    [Fact]
    public void TimeOfDay_of_a_DateTime_compares_in_a_filter()
    {
        var time = new TimeSpan(18, 30, 0);
        Check(e => e.When.TimeOfDay == time);
        Check(e => e.When.TimeOfDay > TimeSpan.Zero);
        Check(e => e.When.TimeOfDay < time.Add(TimeSpan.FromTicks(1)));
        Check(e => !(e.When.TimeOfDay >= time));
        Check(e => e.OptionalWhen != null && e.OptionalWhen.Value.TimeOfDay < time);
        Check(e => !(e.OptionalWhen != null && e.OptionalWhen.Value.TimeOfDay < time));
        Check(e => e.OptionalWhen.HasValue && e.OptionalWhen.Value.TimeOfDay == time);
    }

    [Fact]
    public void Ordering_by_TimeOfDay_is_by_the_clock()
    {
        using var db = CreateContext(Seed());

        Assert.Equal(
            Rows.OrderBy(e => e.When.TimeOfDay).ThenBy(e => e.Id).Select(e => e.Id),
            db.Entities.OrderBy(e => e.When.TimeOfDay).ThenBy(e => e.Id).Select(e => e.Id).ToList());
        Assert.Equal(
            Rows.OrderByDescending(e => e.Value.TimeOfDay).ThenBy(e => e.Id).Select(e => e.Id),
            db.Entities.OrderByDescending(e => e.Value.TimeOfDay).ThenBy(e => e.Id).Select(e => e.Id).ToList());
    }

    [Fact]
    public void Comparisons_of_embedded_values_use_the_instant()
    {
        var other = Base.ToOffset(TimeSpan.FromHours(7));
        var later = Base.AddHours(1);
        var collection = database.NewCollection<Order>(prefix: Guid.NewGuid().ToString("N"));
        collection.Seed(
        [
            new Order { Id = 1, Header = new Line { At = Base }, Lines = [new Line { At = later }, new Line { At = Base }] },
            new Order { Id = 2, Header = new Line { At = later }, Lines = [new Line { At = later }] },
            new Order { Id = 3, Header = new Line { At = Base.AddTicks(1) }, Lines = [] }
        ]);

        using var db = SingleEntityDbContext.Create(collection, optionsBuilderAction: b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
        }, modelBuilderAction: mb =>
        {
            mb.Entity<Order>().OwnsOne(o => o.Header);
            mb.Entity<Order>().OwnsMany(o => o.Lines);
        });

        Assert.Equal([1], Ids(db.Entities.Where(o => o.Header.At == other)));
        Assert.Equal([2, 3], Ids(db.Entities.Where(o => o.Header.At > other)));
        Assert.Equal([1], Ids(db.Entities.Where(o => o.Lines.Any(l => l.At == other))));
        Assert.Equal([2, 3], Ids(db.Entities.Where(o => !o.Lines.Any(l => l.At == other))));
        Assert.Equal([1, 2], Ids(db.Entities.Where(o => o.Lines.Any(l => l.At > other))));
        Assert.Equal([2, 3], Ids(db.Entities.Where(o => o.Lines.All(l => l.At > other))));
        Assert.Equal([1], Ids(db.Entities.Where(o => o.Lines.Count(l => l.At <= other) == 1)));

        Assert.Equal([1, 2], Ids(db.Entities.Where(o => o.Lines.Any(l => l.At == o.Header.At))));
        Assert.Equal([1], db.Entities.AsNoTracking().SelectMany(o => o.Lines.Where(l => l.At == other), (o, l) => o.Id).ToList());

        static List<int> Ids(IQueryable<Order> query, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(query))] string? text = null)
        {
            try { return query.Select(o => o.Id).AsEnumerable().Order().ToList(); }
            catch (Exception ex) { throw new Exception("expected: " + text + ex.Message); }
        }
    }

    [Fact]
    public void Null_values_beside_a_stored_value_match_in_a_projection()
    {
        DateTimeOffset? none = null;
        var withNull = new List<DateTimeOffset?> { Base.ToOffset(TimeSpan.FromHours(-7)), null };
        var clocks = new List<DateTime?> { Base.DateTime, null };
        using var db = CreateContext(Seed());

        var actual = db.Entities.OrderBy(e => e.Id)
            .Select(e => new
            {
                e.Id,
                Equal = e.Optional == none,
                NotEqual = e.Optional != none,
                Ordered = e.Optional >= none,
                Listed = withNull.Contains(e.Optional),
                Required = withNull.Contains(e.Value)
            }).ToList();

        Assert.Equal(
            Rows.Select(e => new
            {
                e.Id,
                Equal = e.Optional == none,
                NotEqual = e.Optional != none,
                Ordered = e.Optional >= none,
                Listed = withNull.Contains(e.Optional),
                Required = withNull.Contains(e.Value)
            }), actual);

        Check(e => clocks.Contains(e.Optional!.Value.DateTime) || e.Id < 0, e => clocks.Contains(e.Optional?.DateTime));
    }

    [Fact]
    public void Values_in_elements_owners_and_optional_parents_compare_by_instant()
    {
        var other = Base.ToOffset(TimeSpan.FromHours(7));
        var later = Base.AddHours(1);
        DateTimeOffset? none = null;
        var withNull = new List<DateTimeOffset?> { other, null };
        var collection = database.NewCollection<Order>(prefix: Guid.NewGuid().ToString("N"));
        collection.Seed(
        [
            new Order
            {
                Id = 1, Header = new Line { At = other }, Extra = new Line { At = Base },
                Lines = [new Line { At = Base, Maybe = null }]
            },
            new Order { Id = 2, Header = new Line { At = Base }, Extra = null, Lines = [new Line { At = later, Maybe = later }] },
            new Order { Id = 3, Header = new Line { At = later }, Extra = new Line { At = later }, Lines = [new Line { At = Base.ToOffset(TimeSpan.FromHours(-3)), Maybe = Base }] }
        ]);

        using var db = SingleEntityDbContext.Create(collection, optionsBuilderAction: b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
        }, modelBuilderAction: mb =>
        {
            mb.Entity<Order>().OwnsOne(o => o.Header);
            mb.Entity<Order>().OwnsOne(o => o.Extra);
            mb.Entity<Order>().OwnsMany(o => o.Lines);
        });

        // Null beside an element.
        Assert.Equal([1], Ids(db.Entities.Where(o => o.Lines.Any(l => l.Maybe == none))));
        Assert.Equal([1, 3], Ids(db.Entities.Where(o => o.Lines.Any(l => withNull.Contains(l.Maybe)))));
        Assert.Equal([1, 3], Ids(db.Entities.Where(o => o.Lines.Any(l => withNull.Contains(l.At)))));
        Assert.Equal([2], Ids(db.Entities.Where(o => !o.Lines.Any(l => withNull.Contains(l.At)))));

        // A value of the owner beside an element.
        Assert.Equal([1], Ids(db.Entities.Where(o => o.Lines.Any(l => l.At == o.Header.At && l.Maybe == null))));
        Assert.Equal([2], Ids(db.Entities.Where(o => o.Lines.Any(l => l.At > o.Header.At))));
        Assert.Equal([3], Ids(db.Entities.Where(o => o.Lines.Any(l => l.At < o.Header.At))));
        Assert.Equal([1], Ids(db.Entities.Where(o => o.Lines.Any(l => withNull.Contains(o.Header.At) && l.Maybe == null))));

        // Under an owned reference that may be missing.
        var noon = TimeSpan.FromHours(23);
        var day = new DateTime(2024, 3, 16);
        Assert.Equal([1, 3], Ids(db.Entities.Where(o => o.Extra!.At.TimeOfDay < noon)));
        Assert.Equal([1, 3], Ids(db.Entities.Where(o => o.Extra!.At.DateTime < day)));
        Assert.Equal([1, 3], Ids(db.Entities.Where(o => o.Extra!.At.Date <= day)));
        Assert.Equal([1, 3], Ids(db.Entities.Where(o => o.Extra!.At == o.Header.At)));
        Assert.Equal([], Ids(db.Entities.Where(o => o.Extra!.At < o.Header.At)));
        Assert.Equal([1, 3], Ids(db.Entities.Where(o => o.Extra!.At <= o.Header.At && o.Header.At <= o.Extra!.At)));

        static List<int> Ids(IQueryable<Order> query, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(query))] string? text = null)
        {
            try { return query.Select(o => o.Id).AsEnumerable().Order().ToList(); }
            catch (Exception ex) { throw new Exception("query: " + text + ": " + ex.Message); }
        }
    }

    [Fact]
    public void An_index_on_the_property_is_used()
    {
        var collection = Seed();
        collection.Indexes.CreateOne(
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("Value")));
        var probe = Base.ToOffset(TimeSpan.FromHours(9));
        var messages = new List<string>();
        using var db = CreateContext(collection, messages.Add);

        _ = db.Entities.Where(e => e.Value == probe).ToList();

        var mql = messages.Single(m => m.Contains("aggregate(["));
        var pipeline = BsonSerializer.Deserialize<BsonArray>(mql[(mql.IndexOf("aggregate([", StringComparison.Ordinal) + 10)..(mql.LastIndexOf(']') + 1)]);
        var plan = collection.Database.RunCommand<BsonDocument>(new BsonDocument("explain", new BsonDocument
        {
            { "aggregate", collection.CollectionNamespace.CollectionName },
            { "pipeline", pipeline },
            { "cursor", new BsonDocument() }
        }));
        Assert.Contains("IXSCAN", plan.ToJson());
    }

    private void Check(Expression<Func<Entity, bool>> predicate, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(predicate))] string? text = null)
    {
        using var db = CreateContext(Seed());
        var expected = Rows.Where(predicate.Compile()).Select(e => e.Id).ToList();
        var actual = db.Entities.Where(predicate).Select(e => e.Id).AsEnumerable().Order().ToList();

        Assert.True(expected.SequenceEqual(actual), $"{text}: expected {string.Join(',', expected)}, got {string.Join(',', actual)}");
    }

    // For a predicate that .NET can't run in memory as written (a member of a null), with the one it means.
    private void Check(Expression<Func<Entity, bool>> predicate, Func<Entity, bool> meaning)
    {
        using var db = CreateContext(Seed());
        Assert.Equal(
            Rows.Where(meaning).Select(e => e.Id),
            db.Entities.Where(predicate).Select(e => e.Id).AsEnumerable().Order().ToList());
    }

    private TestCollection<Entity>? _collection;

    private TestCollection<Entity> Seed()
    {
        if (_collection == null)
        {
            _collection = database.NewCollection<Entity>(prefix: Guid.NewGuid().ToString("N"));
            _collection.Seed(Rows);
        }

        return _collection;
    }

    private static SingleEntityDbContext<Entity> CreateContext(TestCollection<Entity> collection, Action<string>? log = null)
        => SingleEntityDbContext.Create(collection, optionsBuilderAction: b =>
        {
            if (log != null)
                b.LogTo(log, [DbLoggerCategory.Database.Command.Name]).EnableSensitiveDataLogging();

            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
        });

    public class Order
    {
        public int Id { get; set; }
        public Line Header { get; set; } = null!;
        public Line? Extra { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public DateTimeOffset At { get; set; }
        public DateTimeOffset? Maybe { get; set; }
    }

    public class Entity
    {
        public int Id { get; set; }
        public DateTimeOffset Value { get; set; }
        public DateTimeOffset? Optional { get; set; }
        public DateTime When { get; set; }
        public DateTime? OptionalWhen { get; set; }
    }
}
