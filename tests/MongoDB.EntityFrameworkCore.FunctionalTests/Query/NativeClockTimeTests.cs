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

using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// The <c>DateTime</c> and <c>Date</c> of a <see cref="DateTimeOffset"/> are what a clock showed, so a value is compared with them as what it shows, whatever its kind and
/// wherever the computer is (#321). Each query is also run in memory.
/// </summary>
[XUnitCollection(LocalTimeZone.Collection)]
public class NativeClockTimeTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public static TheoryData<int, DateTimeKind> Cases()
    {
        var cases = new TheoryData<int, DateTimeKind>();
        foreach (var zone in new[] { 1, -5, 0 })
        {
            foreach (var kind in Enum.GetValues<DateTimeKind>())
                cases.Add(zone, kind);
        }

        return cases;
    }

    [Theory, MemberData(nameof(Cases))]
    public void After_distinct(int zone, DateTimeKind kind)
    {
        using var _ = new LocalTimeZone(zone);
        var (time, day) = (Time(10, kind), Time(0, kind));
        DateTime[] list = [time, day];
        Check(v => v.Select(x => x.At.DateTime).Distinct().Where(d => d == time));
        Check(v => v.Select(x => x.At.DateTime).Distinct().Where(d => d != time));
        Check(v => v.Select(x => x.At.DateTime).Distinct().Where(d => time <= d));
        Check(v => v.Select(x => x.At.DateTime).Distinct().Where(d => list.Contains(d)));
        Check(v => v.Select(x => x.At.DateTime).Distinct().Where(d => !list.Contains(d)));
        Check(v => v.Select(x => x.At.DateTime).Distinct().Where(d => d.Date == day && d.Hour == 10));
        Check(v => v.Select(x => x.At.DateTime).Distinct().Where(d => d.AddHours(1) > time));
        Check(v => v.Select(x => x.At.Date).Distinct().Where(d => d == day));
        Check(v => v.Select(x => new { x.At.DateTime, x.Group }).Distinct().Where(d => d.DateTime == time).Select(d => d.Group));
        Check(v => new[] { v.Select(x => x.At.DateTime).Distinct().Contains(time) });
        Check(v => new[] { v.Select(x => x.At.DateTime).Distinct().Any(d => d == time) });
        Check(v => new[] { v.Select(x => x.At.DateTime).Distinct().Count(d => d == time) });
    }

    [Theory, MemberData(nameof(Cases))]
    public void In_a_group(int zone, DateTimeKind kind)
    {
        using var _ = new LocalTimeZone(zone);
        var (time, day) = (Time(10, kind), Time(0, kind));
        DateTime[] list = [time, day];
        Check(v => v.GroupBy(x => x.At.DateTime).Where(g => g.Key == time).Select(g => g.Count()));
        Check(v => v.GroupBy(x => x.At.DateTime).Where(g => list.Contains(g.Key)).Select(g => g.Count()));
        Check(v => v.GroupBy(x => x.At.DateTime).Select(g => new { g.Key, N = g.Count() }).Where(g => g.Key == time).Select(g => g.N));
        Check(v => v.GroupBy(x => new { x.At.Date, x.Group }).Where(g => g.Key.Date == day).Select(g => g.Count()));
        Check(v => v.GroupBy(x => x.Group).Where(g => g.Max(x => x.At.DateTime) > time).Select(g => g.Key));
        Check(v => v.GroupBy(x => x.Group).Select(g => new { g.Key, Min = g.Min(x => x.At.DateTime) }).Where(g => g.Min == time).Select(g => g.Key));
        Check(v => v.GroupBy(x => x.Group).Where(g => g.Select(x => x.At.DateTime).Contains(time)).Select(g => g.Key));
        Check(v => v.GroupBy(x => x.Group).Where(g => g.Select(x => x.At.DateTime).Any(d => list.Contains(d))).Select(g => g.Key));
        Check(v => v.GroupBy(x => x.Group).Select(g => new { g.Key, N = g.Select(x => x.At.DateTime).Count(d => d > time) }));
        Check(v => v.GroupBy(x => x.Group).Where(g => g.OrderBy(x => x.Id).Select(x => x.At.DateTime).First() == time).Select(g => g.Key));
        Check(v => v.GroupBy(x => x.Group).Where(g => g.OrderBy(x => x.Id).First().At.DateTime == time).Select(g => g.Key));
        Check(v => v.GroupBy(x => x.Group)
            .Where(g => g.Where(x => x.Id > 90).OrderBy(x => x.Id).Select(x => x.At.DateTime).FirstOrDefault() == default(DateTime)).Select(g => g.Key));
    }

    [Theory, MemberData(nameof(Cases))]
    public void In_a_condition(int zone, DateTimeKind kind)
    {
        using var _ = new LocalTimeZone(zone);
        var (time, day) = (Time(10, kind), Time(0, kind));
        Check(v => v.Where(x => x.At.DateTime == time).Select(x => x.Id));
        Check(v => v.Where(x => x.At.DateTime.Date == day).Select(x => x.Id));
        Check(v => v.Where(x => x.At.DateTime.AddDays(1) > time).Select(x => x.Id));
        Check(v => v.Where(x => (x.Group == 1 ? x.At.DateTime : x.At.Date) == time).Select(x => x.Id));
        Check(v => v.Where(x => (x.Group == 1 ? x.At.DateTime : time) == time).Select(x => x.Id));
        Check(v => v.Where(x => (x.Maybe == null ? time : x.Maybe.Value.DateTime) == time).Select(x => x.Id));
        Check(v => v.GroupBy(x => x.At.DateTime > time ? x.At.DateTime : time).Select(g => g.Count()));
        Check(v => v.Where(x => x.Stops.Select(s => s.When.DateTime).Contains(time)).Select(x => x.Id));
        Check(v => v.Where(x => x.Stops.Any(s => s.When.DateTime.Date == day)).Select(x => x.Id));
        Check(v => v.Where(x => x.Stops.Select(s => s.When.DateTime).FirstOrDefault() == time).Select(x => x.Id));
    }

    [Theory, InlineData(1), InlineData(-5)]
    public void The_result_has_no_kind(int zone)
    {
        using var _ = new LocalTimeZone(zone);
        Check(v => v.Select(x => x.At.DateTime).Distinct());
        Check(v => v.GroupBy(x => x.At.DateTime).Select(g => g.Key));
        Check(v => v.GroupBy(x => x.Group).Select(g => g.Max(x => x.At.DateTime)));
        Check(v => v.GroupBy(x => x.Group).Select(g => g.OrderBy(x => x.Id).Select(x => x.At.DateTime).First()));
        Check(v => v.GroupBy(x => x.Group).Select(g => g.Where(x => x.Id > 90).OrderBy(x => x.Id).Select(x => x.At.DateTime).FirstOrDefault()));
    }

    [Theory, MemberData(nameof(Cases))]
    public void Beside_values_in_a_condition(int zone, DateTimeKind kind)
    {
        using var _ = new LocalTimeZone(zone);
        var (time, day) = (Time(10, kind), Time(0, kind));
        Check(v => v.Where(x => (x.Group == 1 ? x.Id == 1 ? time : day : x.At.DateTime) == time).Select(x => x.Id));
        Check(v => v.Where(x => (x.Group == 1 ? x.At.DateTime : x.Group == 2 ? time : day) != time).Select(x => x.Id));
        Check(v => v.Where(x => (x.Group == 1 ? time.AddDays(x.Group) : x.At.DateTime) == time.AddDays(1)).Select(x => x.Id));
        Check(v => v.Where(x => (x.Group == 1 ? x.MaybeBooked ?? time : x.At.DateTime) == time).Select(x => x.Id));
        Check(v => v.Where(x => new[] { x.Group == 1 ? x.At.DateTime : time }.Contains(time)).Select(x => x.Id));
        Check(v => v.Where(x => new[] { x.At.DateTime, day }.Any(d => d == time)).Select(x => x.Id));
        Check(v => v.Select(x => new { x.Id, At = x.At.DateTime }).Distinct().Where(x => x.At == (x.Id == 1 ? time : day)).Select(x => x.Id));
        Check(v => v.GroupBy(x => x.Group == 1 ? x.Id == 1 ? time : day : x.At.DateTime).Where(g => g.Key == time).Select(g => g.Count()));
        Check(v => v.GroupBy(x => x.Group).Where(g => g.Max(x => x.Group == 1 ? x.Id == 1 ? time : day : x.At.DateTime) == time).Select(g => g.Key));
    }

#if !EF8
    // The value is sent as what it shows for a comparison, and is stored as an instant.
    [Fact]
    public void Update_with_a_value_beside_it_is_refused()
    {
        var time = Time(10, DateTimeKind.Unspecified);
        using var db = CreateContext(MongoQueryProvider.NativeOnly, "Updated");

        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Set<Visit>().ExecuteUpdate(s => s.SetProperty(x => x.Booked, x => x.Group == 1 ? x.At.DateTime : time)));
    }

    [Theory, MemberData(nameof(Cases))]
    public void Deletes_the_right_documents(int zone, DateTimeKind kind)
    {
        using var _ = new LocalTimeZone(zone);
        var (time, day) = (Time(10, kind), Time(0, kind));
        using var db = CreateContext(MongoQueryProvider.NativeOnly, "Deleted" + zone + kind);

        db.Set<Visit>().Where(x => (x.Group == 1 ? x.Id == 1 ? time : day : x.At.DateTime) != time).ExecuteDelete();

        Assert.Equal([1, 5], db.Set<Visit>().Select(x => x.Id).OrderBy(id => id).ToList());
    }
#endif

    [Theory, InlineData(1), InlineData(-5), InlineData(0)]
    public void Beside_stored_dates(int zone)
    {
        using var _ = new LocalTimeZone(zone);
        var time = Time(10, DateTimeKind.Unspecified);
        Check(v => v.Select(x => x.Booked).Except(v.Select(x => x.At.DateTime)));
        Check(v => v.Select(x => x.Booked).Intersect(v.Select(x => x.At.DateTime)));
        Check(v => v.Select(x => x.At.DateTime).Except(v.Select(x => x.Booked)));
        Check(v => new[] { v.Select(x => x.At.DateTime).Union(v.Select(x => x.Booked)).Count() });
        Check(v => v.Where(x => (x.MaybeBooked ?? x.At.DateTime) == time).Select(x => x.Id));
        Check(v => v.GroupBy(x => x.Group).Where(g => g.Select(x => x.At.DateTime).Concat(g.Select(x => x.Booked)).Contains(time)).Select(g => g.Key));

        // The kind of the first is Unspecified, and that of the second is Utc: which a row has isn't known, so all have that of a stored date.
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        Assert.All(db.Set<Visit>().Select(x => x.At.DateTime).Concat(db.Set<Visit>().Select(x => x.Booked)).ToList(), d => Assert.Equal(DateTimeKind.Utc, d.Kind));
        Assert.All(db.Set<Visit>().Select(x => x.MaybeBooked ?? x.At.DateTime).Distinct().ToList(), d => Assert.Equal(DateTimeKind.Utc, d.Kind));
    }

    [Theory, InlineData(1), InlineData(0)]
    public void Is_refused_beside_a_stored_local_time(int zone)
    {
        using var _ = new LocalTimeZone(zone);
        var time = Time(10, DateTimeKind.Unspecified);
        using var db = CreateContext(MongoQueryProvider.NativeOnly);

        // The server has the instant, not what .NET shows.
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Set<Visit>().Select(x => x.Group == 1 ? x.At.DateTime : x.LocalBooked).Distinct().ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Set<Visit>().Where(x => (x.Group == 1 ? x.At.DateTime : x.LocalBooked) == time).ToList());
    }

    // Moving the value on one side only would find, or delete, the wrong documents.
    [Theory, InlineData(1), InlineData(0)]
    public void Is_refused_beside_a_value_that_cannot_be_sent_alike(int zone)
    {
        using var _ = new LocalTimeZone(zone);
        var (time, day) = (Time(10, DateTimeKind.Unspecified), Time(0, DateTimeKind.Unspecified));
        var list = new List<DateTime> { time, day };
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        Refuses(v => v.Where(x => (x.Group == 1 ? x.At.DateTime : list[x.Group - 2]) == time));
        Refuses(v => v.Where(x => !new[] { x.At.DateTime, list[x.Group == 1 ? 1 : 0] }.Contains(time)));
        Refuses(v => v.Where(x => (x.Group == 1 ? x.At.DateTime : new[] { time, x.Booked }.Max()) != time));
        Refuses(v => v.Where(x => list.Append(x.At.DateTime).Contains(time)));
        Refuses(v => v.Select(x => new { x.Group, At = x.At.DateTime, Value = x.MaybeBooked ?? time }).Distinct().Where(x => (x.Group == 1 ? x.At : x.Value) == time));
        Refuses(v => v.GroupBy(x => x.Group)
            .Where(g => g.Select(x => x.At.DateTime).Concat(g.Select(x => x.Group == 2 ? time : day)).Contains(time)).Select(g => g.Key));

        void Refuses<T>(Func<IQueryable<Visit>, IQueryable<T>> query)
            => Assert.Throws<NativeTranslationNotSupportedException>(() => query(db.Set<Visit>()).ToList());
    }

    [Theory, InlineData(1), InlineData(-5), InlineData(0)]
    public void Beside_the_clock_of_the_server(int zone)
    {
        using var _ = new LocalTimeZone(zone);
        // An hour or five from what the clock shows, so the time zone tells.
        var now = new DateTimeOffset(DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified), TimeSpan.FromHours(3));
        using var db = CreateContext(MongoQueryProvider.NativeOnly, "Clock" + zone, [new() { Id = 1, At = now.AddMinutes(30) }, new() { Id = 2, At = now.AddMinutes(-30) }]);

        Assert.Equal(1, Assert.Single(db.Set<Visit>().Select(x => new { x.Id, At = x.At.DateTime }).Distinct().Where(x => x.At > DateTime.Now).ToList()).Id);
        Assert.Equal([1], db.Set<Visit>().GroupBy(x => x.Id).Where(g => g.Max(x => x.At.DateTime) > DateTime.Now).Select(g => g.Key).ToList());
        Assert.Equal([1], db.Set<Visit>().Where(x => (x.Id > 5 ? DateTime.Now : x.At.DateTime) > DateTime.Now).Select(x => x.Id).ToList());

        // It shows the time in UTC, and the visits show the local time.
        Assert.Equal(
            zone == -5 ? [] : zone == 1 ? [1, 2] : [1],
            db.Set<Visit>().Where(x => (x.Id > 5 ? x.At.DateTime.Date : x.At.DateTime) > DateTime.Now.ToUniversalTime()).Select(x => x.Id).OrderBy(id => id).ToList());
        Assert.Empty(db.Set<Visit>().Where(x => (x.Id > 5 ? x.At.DateTime : DateTime.Now.ToUniversalTime()) > DateTime.UtcNow.AddMinutes(5)).ToList());
    }

    private static DateTime Time(int hour, DateTimeKind kind)
        => new(2024, 7, 1, hour, 0, 0, kind);

    private static DateTimeOffset At(int hour, int offset)
        => new(Time(hour, DateTimeKind.Unspecified), TimeSpan.FromHours(offset));

    // An hour or five from 10:00 and 0:00 there is a visit, so a value that is moved by the time zone finds another one.
    private static List<Visit> Visits()
        =>
        [
            new() { Id = 1, Booked = Time(9, DateTimeKind.Utc), LocalBooked = Time(9, DateTimeKind.Utc), Group = 1, At = At(10, 3), Maybe = At(10, 3), Stops = [new Stop { When = At(10, 3) }] },
            new() { Id = 2, Booked = Time(10, DateTimeKind.Utc), MaybeBooked = Time(10, DateTimeKind.Utc), LocalBooked = Time(10, DateTimeKind.Utc), Group = 1, At = At(9, 0), Stops = [new Stop { When = At(9, 0) }, new Stop { When = At(10, -5) }] },
            new() { Id = 3, Booked = Time(0, DateTimeKind.Utc), MaybeBooked = Time(0, DateTimeKind.Utc), LocalBooked = Time(0, DateTimeKind.Utc), Group = 2, At = At(15, 3), Maybe = At(0, 5) },
            new() { Id = 4, Booked = Time(10, DateTimeKind.Utc), LocalBooked = Time(10, DateTimeKind.Utc), Group = 2, At = At(0, 0), Maybe = At(9, -5), Stops = [new Stop { When = At(0, 0) }] },
            new() { Id = 5, Booked = Time(15, DateTimeKind.Utc), LocalBooked = Time(15, DateTimeKind.Utc), Group = 3, At = At(10, -4) },
            new() { Id = 6, Booked = Time(0, DateTimeKind.Utc), LocalBooked = Time(0, DateTimeKind.Utc), Group = 3, At = At(5, 1), Maybe = At(15, 0), Stops = [new Stop { When = At(15, 2) }] }
        ];

    private void Check<T>(Func<IQueryable<Visit>, IEnumerable<T>> query, [CallerArgumentExpression(nameof(query))] string text = "")
    {
        var expected = Show(query(Visits().AsQueryable()));
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode);
            var actual = Show(query(db.Set<Visit>()));
            Assert.True(expected == actual, $"{mode}: {text}\nExpected: {expected}\nActual:   {actual}");
        }
    }

    private static string Show<T>(IEnumerable<T> results)
        => string.Join(", ", results.ToList().Select(r => r is DateTime time ? $"{time:O} {time.Kind}" : r?.ToString()).Order(StringComparer.Ordinal));

    private DbContext CreateContext(MongoQueryProvider mode, string collection = "Visits", List<Visit>? visits = null)
    {
        var options = new DbContextOptionsBuilder().UseMongoDB(
                database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        var context = new VisitContext(options, collection);
        if (!context.Set<Visit>().Any())
        {
            context.AddRange(visits ?? Visits());
            context.SaveChanges();
        }

        return context;
    }

    private class VisitContext(DbContextOptions options, string collection) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Visit>(b =>
            {
                b.ToCollection(collection);
                b.OwnsMany(v => v.Stops);
                b.Property(v => v.LocalBooked).HasDateTimeKind(DateTimeKind.Local);
            });
    }

    private class Visit
    {
        public int Id { get; set; }
        public int Group { get; set; }
        public DateTimeOffset At { get; set; }
        public DateTimeOffset? Maybe { get; set; }
        public DateTime Booked { get; set; }
        public DateTime? MaybeBooked { get; set; }
        public DateTime LocalBooked { get; set; }
        public List<Stop> Stops { get; set; } = [];
    }

    private class Stop
    {
        public DateTimeOffset When { get; set; }
    }
}
