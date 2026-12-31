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
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Dates that each side of a set operation computes (<c>Select(x => x.When.Date).Union(..)</c>), compared and sorted after it (#183). Each query is also run in
/// memory, and the kinds of the dates are compared too, in a time zone that isn't UTC.
/// </summary>
[XUnitCollection(LocalTimeZone.Collection)]
public class ComputedDaysAfterSetOperationTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTime Start = new(2024, 1, 31, 23, 30, 0, DateTimeKind.Utc);

    // 1 and 2 have one date, and 2 has no optional values.
    private static List<Visit> Visits(bool linked)
    {
        Place place = new() { Id = 1, Opened = Start.AddDays(-3) };
        return
        [
            Create(1, Start, place), Create(2, Start, null), Create(3, new DateTime(2024, 2, 29, 1, 2, 3, 4, DateTimeKind.Utc), place),
            Create(4, new DateTime(2024, 12, 31, 12, 0, 0, DateTimeKind.Utc), place)
        ];

        Visit Create(int id, DateTime when, Place? at)
            => new()
            {
                Id = id, When = when, Other = when.AddDays(id - 2).AddHours(3), Maybe = at is null ? null : when, Local = when.ToLocalTime(), Sent = new DateTimeOffset(when).ToOffset(TimeSpan.FromHours(3)), Days = id,
                HasPlace = at is not null, PlaceId = at?.Id, Place = linked ? at : null
            };
    }

    private static readonly DateTime Day = Start.Date;

    private static IQueryable<DateTime> Days(IQueryable<Visit> v)
        => v.Select(x => x.When.Date).Union(v.Select(x => x.Other.Date));

    private static IQueryable<DateTime> Moved(IQueryable<Visit> v)
        => v.Select(x => x.When.AddDays(1)).Union(v.Select(x => x.Other.AddDays(-1)));

    [Fact]
    public void Compared()
    {
        List<DateTime> days = [Day, Day.AddDays(1)];
        Check(v => Days(v).Where(d => d >= Day));
        Check(v => Days(v).Where(d => d < Day));
        Check(v => Days(v).Where(d => d == Day));
        Check(v => Days(v).Where(d => d != Day));
        Check(v => Days(v).Where(d => !(d > Day)));
        Check(v => Days(v).Where(d => days.Contains(d)));
        Check(v => Days(v).Where(d => d.AddDays(1) > Day));
        Check(v => Days(v).Where(d => d < DateTime.UtcNow));
        Check(v => new[] { Days(v).Count(d => d >= Day), Days(v).Count(d => d < Day) });
        Check(v => new[] { Days(v).Any(d => d == Day), Days(v).All(d => d >= Day) });
        Check(v => Moved(v).Where(d => d > Day.AddDays(2)));
        Check(v => new[] { Days(v).Contains(Day), Days(v).Contains(Day.AddDays(300)) });
        Check(v => Days(v).Distinct().Where(d => d >= Day));
        Check(v => v.Select(x => x.When.Date).Distinct().Union(v.Select(x => x.Other.Date).Distinct()).Where(d => d >= Day));
        Check(v => v.Select(x => x.When.Date).Intersect(v.Select(x => x.Other.Date)).Where(d => d >= Day));
        Check(v => v.Select(x => x.When.Date).Except(v.Select(x => x.Other.Date)).Where(d => d >= Day));
        Check(v => Days(v).Union(v.Select(x => x.When.AddDays(3).Date)).Where(d => d > Day));
        Check(v => v.Select(x => x.When.Date).Concat(v.Select(x => x.Other)).Where(d => d >= Day));

        // Compared as an instant, as with a stored date: .NET compares what the two show.
        DateTime local;
        using (new LocalTimeZone(-5))
            local = Day.ToLocalTime();

        Assert.Equal(Query(v => Days(v).Where(d => d == Day)), Query(v => Days(v).Where(d => d == local)));
    }

    [Fact]
    public void Sorted()
    {
        CheckOrdered(v => Days(v).OrderBy(d => d));
        CheckOrdered(v => Days(v).OrderByDescending(d => d).Take(2));
        CheckOrdered(v => Moved(v).OrderBy(d => d));
        CheckOrdered(v => v.Select(x => x.When.Date).Concat(v.Select(x => x.Other.AddDays(1))).OrderByDescending(d => d).Skip(1).Take(3));
        CheckOrdered(v => new[] { Days(v).OrderBy(d => d).First(), Days(v).OrderBy(d => d).Last() });
    }

    [Fact]
    public void In_an_object()
    {
        Check(v => v.Select(x => new { D = x.When.Date }).Union(v.Select(x => new { D = x.Other.Date })).Where(x => x.D >= Day));
        CheckOrdered(v => v.Select(x => new { D = x.When.Date }).Union(v.Select(x => new { D = x.Other.Date })).OrderBy(x => x.D));
        Check(v => new[] { v.Select(x => new { D = x.When.Date }).Union(v.Select(x => new { D = x.Other.Date })).Max(x => x.D) });
        CheckOrdered(v => v.Select(x => new { D = x.When.Date }).Union(v.Select(x => new { D = x.Other.Date })).OrderByDescending(x => x.D).Take(2));
        Check(v => v.Select(x => new { I = new { D = x.When.Date } }).Concat(v.Select(x => new { I = new { D = x.Other.AddDays(1) } })).Where(x => x.I.D > Day));
        Check(v => v.Select(x => new { A = x.When.Date, B = x.Other }).Concat(v.Select(x => new { A = x.Other.Date, B = x.When })).Where(x => x.A < x.B));
    }

    [Fact]
    public void Of_groups()
    {
        Check(v => v.GroupBy(x => new { Y = x.When.Date, x.HasPlace }).Select(g => new { g.Key.Y, N = g.Count() })
            .Concat(v.GroupBy(x => new { Y = x.Other.Date, x.HasPlace }).Select(g => new { g.Key.Y, N = g.Count() })).Where(x => x.Y == Day));
        CheckOrdered(v => v.GroupBy(x => x.When.Date).Select(g => g.Key).Union(v.GroupBy(x => x.Other.Date).Select(g => g.Key)).OrderBy(d => d));
        Check(v => v.GroupBy(x => x.HasPlace).Select(g => new { M = g.Max(x => x.When.Date) })
            .Concat(v.GroupBy(x => x.HasPlace).Select(g => new { M = g.Min(x => x.Other.Date) })).Where(x => x.M >= Day));
        Check(v => Days(v).GroupBy(d => d).Select(g => new { g.Key, N = g.Count() }));
    }

    [Fact]
    public void Values_that_can_be_missing()
    {
        Check(v => v.Select(x => (x.Maybe ?? x.Other).Date).Union(v.Select(x => x.When.Date)).Where(d => d >= Day));
        Check(v => v.Select(x => x.Maybe == null ? (DateTime?)null : x.Maybe.Value.Date).Concat(v.Select(x => (DateTime?)x.When.Date)).Where(d => d < Day.AddDays(1)));
        CheckOrdered(v => v.Select(x => x.Maybe == null ? (DateTime?)null : x.Maybe.Value.Date).Union(v.Select(x => (DateTime?)x.When.Date)).OrderBy(d => d));

        // .NET throws for the null, which a filter would leave out.
        CheckRefused(v => v.Select(x => x.Maybe!.Value.Date).Union(v.Select(x => x.When.Date)).Where(d => d >= Day));
        CheckRefused(v => v.Select(x => x.When.Date).Union(v.Select(x => x.Maybe!.Value.Date)).OrderBy(d => d));
        CheckRefused(v => v.Select(x => x.Place!.Opened.Date).Union(v.Select(x => x.When.Date)).Where(d => d >= Day));
    }

    // The server has a date format of its own (#608). A final Select is computed by the client.
    [Fact]
    public void Text_of_a_date()
    {
        CheckRefused(v => Days(v).Where(d => ("on " + d).Contains("2024")));
        CheckRefused(v => Days(v).OrderBy(d => "on " + d.AddDays(1)));
        CheckRefused(v => Days(v).GroupBy(d => d).Select(g => "on " + g.Key));
        CheckRefused(v => Days(v).GroupBy(d => d.Year).Select(g => "on " + g.Max()));
        CheckRefused(v => Days(v).GroupBy(d => d).Where(g => ("on " + g.Key).Contains("2024")).Select(g => g.Count()));
        CheckRefused(v => Days(v).GroupBy(d => d).Select(g => new { g.Key, N = g.Count() }).Where(x => ("on " + x.Key).Contains("2024")));
        Check(v => Days(v).GroupBy(d => d.Year).Select(g => "in " + g.Key));
        Check(v => Days(v).Where(d => d >= Day).Select(d => "on " + d));
    }

    // On either side: which one a row is from isn't known.
    [Fact]
    public void Refused_if_a_date_can_be_of_another_kind()
    {
        DateTime local = Start.ToLocalTime(), utc = Start;
        CheckRefused(v => v.Select(x => x.When.Date).Union(v.Select(x => x.Local.Date)).Where(d => d >= Day));
        CheckRefused(v => v.Select(x => x.Local.Date).Union(v.Select(x => x.Local.Date)).OrderBy(d => d));
        CheckRefused(v => v.Select(x => x.Local.AddDays(1)).Union(v.Select(x => x.When.Date)).OrderBy(d => d));
        CheckRefused(v => v.Select(x => x.When.Date).Concat(v.Select(x => x.Local)).Where(d => d >= Day));
        CheckRefused(v => v.Select(x => x.When.Date).Concat(v.Select(x => local)).Where(d => d >= Day));
        CheckRefused(v => v.Select(x => utc).Concat(v.Select(x => x.When.Date)).OrderBy(d => d));
        CheckRefused(v => v.Select(x => x.HasPlace ? x.When.Date : local).Concat(v.Select(x => x.When.Date)).OrderBy(d => d));
        CheckRefused(v => v.Select(x => x.When.Date).Concat(v.Select(x => DateTime.UtcNow)).Where(d => d >= Day));
        CheckRefused(v => v.Select(x => x.When.Date).Concat(v.Select(x => DateTime.Today)).OrderBy(d => d));
        CheckRefused(v => v.Select(x => x.When.Date).Concat(v.Select(x => x.Sent.Date)).Where(d => d >= Day));
        CheckRefused(v => Days(v).Union(v.Select(x => x.Local.Date)).Where(d => d >= Day));
        CheckRefused(v => v.GroupBy(x => x.HasPlace).Select(g => g.Max(x => x.HasPlace ? x.When : local)).Concat(v.Select(x => x.When.Date)).Where(d => d >= Day));

        // The second side has rows of its own set operation, of which only the first operand would be followed.
        CheckRefused(v => v.Select(x => x.When.Date)
            .Concat(v.Select(x => x.When.Date).Union(v.Select(x => x.Local)).GroupBy(d => d).Select(g => g.Key)).Where(d => d >= Day));
    }

    private void Check<T>(Func<IQueryable<Visit>, IEnumerable<T>> query, [CallerArgumentExpression(nameof(query))] string text = "")
        => Check(query, isOrdered: false, text);

    private void CheckOrdered<T>(Func<IQueryable<Visit>, IEnumerable<T>> query, [CallerArgumentExpression(nameof(query))] string text = "")
        => Check(query, isOrdered: true, text);

    private void Check<T>(Func<IQueryable<Visit>, IEnumerable<T>> query, bool isOrdered, string text)
    {
        using var zone = new LocalTimeZone(-5);
        var expected = Show(query(Visits(linked: true).AsQueryable()), isOrdered);
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode);
            var actual = Show(query(db.Visits), isOrdered);
            Assert.True(expected == actual, $"{text} ({mode})\nexpected {expected}\nactual   {actual}");
        }
    }

    private string Query<T>(Func<IQueryable<Visit>, IEnumerable<T>> query)
    {
        using var zone = new LocalTimeZone(-5);
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        return Show(query(db.Visits));
    }

    private void CheckRefused<T>(Func<IQueryable<Visit>, IEnumerable<T>> query, [CallerArgumentExpression(nameof(query))] string text = "")
    {
        using var zone = new LocalTimeZone(-5);
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        var exception = Record.Exception(() => Show(query(db.Visits)));
        Assert.True(exception is NativeTranslationNotSupportedException, $"{text}: {exception}");
    }

    // JSON shows the kind, also of a date in an object.
    private static string Show<T>(IEnumerable<T> rows, bool isOrdered = false)
    {
        var texts = rows.Select(r => JsonSerializer.Serialize(r));
        return string.Join(", ", isOrdered ? texts : texts.Order(StringComparer.Ordinal));
    }

    private VisitContext CreateContext(MongoQueryProvider mode)
    {
        var db = new VisitContext(new DbContextOptionsBuilder<VisitContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        if (!db.Visits.Any())
        {
            db.Add(new Place { Id = 1, Opened = Start.AddDays(-3) });
            db.AddRange(Visits(linked: false));
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        return db;
    }

    public class Visit
    {
        public int Id { get; set; }
        public DateTime When { get; set; }
        public DateTime Other { get; set; }
        public DateTime? Maybe { get; set; }
        public DateTime Local { get; set; }
        public DateTimeOffset Sent { get; set; }
        public int Days { get; set; }
        public bool HasPlace { get; set; }
        public int? PlaceId { get; set; }
        public Place? Place { get; set; }
    }

    public class Place
    {
        public int Id { get; set; }
        public DateTime Opened { get; set; }
    }

    private class VisitContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Visit> Visits => Set<Visit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Visit>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.Entity<Visit>().Property(x => x.Local).HasDateTimeKind(DateTimeKind.Local);
            modelBuilder.Entity<Place>().Property(x => x.Id).ValueGeneratedNever();
        }
    }
}
