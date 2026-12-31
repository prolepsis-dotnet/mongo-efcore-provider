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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A moved date that is selected on its own (<c>Select(x => x.When.AddDays(1))</c>), with an operator that reads it (#183). The server computes it then; in a final
/// <c>Select</c> the client does. Each query is also run in memory, and the kinds of the dates are compared too, in a time zone that isn't UTC.
/// </summary>
[XUnitCollection(LocalTimeZone.Collection)]
public class DateArithmeticThenOperatorTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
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
                Id = id, When = when, Maybe = at is null ? null : when, Local = when.ToLocalTime(), Sent = new DateTimeOffset(when).ToOffset(TimeSpan.FromHours(3)), Days = id,
                HasPlace = at is not null, PlaceId = at?.Id, Place = linked ? at : null
            };
    }

    [Fact]
    public void Operators_that_read_the_date()
    {
        var day = Start.AddDays(1);
        Check(v => v.Select(x => x.When.AddDays(1)).Distinct());
        Check(v => v.Where(x => x.Id > 1).Select(x => x.When.AddDays(1)).Distinct());
        Check(v => new[] { v.Select(x => x.When.AddDays(1)).Distinct().Count() });
        Check(v => new[] { v.Select(x => x.When.AddDays(1)).Max(), v.Select(x => x.When.AddDays(1)).Min() });
        Check(v => new[] { v.Select(x => x.When.AddDays(1)).Contains(day), v.Select(x => x.When.AddDays(2)).Contains(day) });
        Check(v => v.Select(x => x.When.AddDays(1)).Union(v.Select(x => x.When.AddDays(2))));
        Check(v => v.Select(x => x.When.AddDays(1)).Concat(v.Select(x => x.When.AddDays(2))));
        Check(v => v.Select(x => x.When.AddDays(1)).Concat(v.Select(x => x.When)));
        Check(v => v.Select(x => x.When).Union(v.Select(x => x.When.AddDays(0))));
        Check(v => v.Select(x => x.When.AddDays(1)).Except(v.Where(x => x.Id == 3).Select(x => x.When.AddDays(1))));
        Check(v => v.Select(x => x.When.AddDays(1)).Intersect(v.Where(x => x.Id == 3).Select(x => x.When.AddDays(1))));
        Check(v => v.Select(x => x.When.AddDays(1)).Distinct().Where(d => d > day));
        Check(v => v.Select(x => x.When.AddDays(1)).Distinct().OrderBy(d => d).Skip(1).Take(1));
        Check(v => v.Select(x => x.When.AddDays(1)).Distinct().Select(d => d.Day));
        Check(v => v.OrderBy(x => x.Id).Select(x => x.When.AddDays(1)).Take(2).Distinct());
        Check(v => v.Select(x => x.When.AddDays(1).Date).Distinct());
        Check(v => v.Select(x => "in " + x.When.AddDays(1).Year).Distinct());
        Check(v => v.Where(x => x.Place != null).Select(x => x.Place!.Opened.AddDays(x.Days)).Distinct());
    }

    [Fact]
    public void Units_and_amounts()
    {
        var two = 2;
        Check(v => v.Select(x => x.When.AddYears(1)).Distinct());
        Check(v => v.Select(x => x.When.AddMonths(1)).Distinct());
        Check(v => v.Select(x => x.When.AddHours(1)).Distinct());
        Check(v => v.Select(x => x.When.AddMinutes(1)).Distinct());
        Check(v => v.Select(x => x.When.AddSeconds(1)).Distinct());
        Check(v => v.Select(x => x.When.AddMilliseconds(1)).Distinct());
        Check(v => v.Select(x => x.When.AddDays(two)).Distinct());
        Check(v => v.Select(x => x.When.AddDays(x.Days)).Distinct());
        Check(v => v.Select(x => x.When.AddDays((x.Days * 2) - 7)).Distinct());
        Check(v => v.Select(x => x.When.Date.AddDays(1)).Distinct());
        Check(v => v.Select(x => x.When.AddDays(1).AddHours(-2)).Distinct());
    }

    [Fact]
    public void Values_that_can_be_missing()
    {
        Check(v => v.Where(x => x.Maybe != null).Select(x => x.Maybe!.Value.AddDays(1)).Distinct());
        Check(v => v.Select(x => (x.Maybe ?? x.When).AddDays(1)).Distinct());
        Check(v => v.Select(x => x.Maybe == null ? (DateTime?)null : x.Maybe.Value.AddDays(1)).Distinct());

        // A null that .NET throws for.
        CheckThrows(v => v.Select(x => x.Maybe!.Value.AddDays(1)).Distinct());
        CheckThrows(v => v.Select(x => x.Place!.Opened.AddDays(1)).Distinct());
        CheckThrows(v => v.Select(x => x.Maybe!.Value.AddDays(1)).Concat(v.Select(x => x.When)));
        CheckThrows(v => new[] { v.Where(x => x.Id == 2).Select(x => x.Maybe!.Value.AddDays(1)).Max() });
    }

    // The date of a DateTimeOffset is a clock time: it is Unspecified, also after it was moved.
    [Fact]
    public void Dates_of_a_DateTimeOffset()
    {
        Check(v => v.Select(x => x.Sent.DateTime.AddDays(1)).Distinct());
        Check(v => v.Select(x => x.Sent.Date.AddDays(1)).Distinct());
        Check(v => v.Select(x => x.Sent.UtcDateTime.AddDays(1)).Distinct());
        Check(v => new[] { v.Select(x => x.Sent.DateTime.AddDays(1)).Max() });
        Check(v => v.Select(x => x.Sent.DateTime.AddDays(1)).Union(v.Select(x => x.Sent.DateTime.AddDays(2))));
    }

    // The server can't give the kind back: it is known only when the query runs, or the date is moved in another time zone. It can't add a day and a half either.
    [Fact]
    public void Refused_with_an_operator()
    {
        DateTime utc = Start, local = Start.ToLocalTime(), unspecified = DateTime.SpecifyKind(Start, DateTimeKind.Unspecified);
        List<DateTime> locals = [local, local.AddDays(1)];
        CheckRefused(v => v.Select(x => utc.AddDays(x.Days)).Distinct());
        CheckRefused(v => v.Select(x => local.AddDays(x.Days)).Distinct());
        CheckRefused(v => v.Select(x => unspecified.AddDays(x.Days)).Distinct());
        CheckRefused(v => v.Select(x => new DateTime(2020, 1, 1).AddDays(x.Days)).Distinct());
        CheckRefused(v => v.Select(x => DateTime.Today.AddDays(x.Days)).Distinct());
        CheckRefused(v => v.Select(x => (x.Maybe ?? local).AddDays(1)).Distinct());
        CheckRefused(v => v.Select(x => (x.HasPlace ? x.When : local).AddDays(1)).Distinct());
        CheckRefused(v => v.Select(x => x.HasPlace ? x.When.AddDays(1) : local).Distinct());
        CheckRefused(v => v.Select(x => x.HasPlace ? x.When.AddDays(1) : new DateTime(2020, 1, 1)).Distinct());
        CheckRefused(v => v.Select(x => x.Maybe == null ? local : x.Maybe.Value.AddDays(1)).Distinct());
        CheckRefused(v => new[] { v.Select(x => x.HasPlace ? x.When.AddDays(1) : unspecified).Max() });
        CheckRefused(v => v.Select(x => (x.HasPlace ? x.When.AddDays(1) : local).AddDays(1)).Distinct());
        CheckRefused(v => v.Select(x => (x.HasPlace ? x.When.AddDays(1) : local).Date).Distinct());
        CheckRefused(v => v.Select(x => x.HasPlace ? x.When.AddDays(1) : locals[0]).Distinct());
        CheckRefused(v => v.Select(x => x.HasPlace ? x.When.AddDays(1) : locals.Max()).Distinct());
        CheckRefused(v => v.Select(x => (DateTime?)x.When.AddDays(1) ?? local).Distinct());
        CheckRefused(v => v.Select(x => x.When.AddDays(1.5)).Distinct());

        // The server writes a date in a format of its own.
        CheckRefused(v => v.Select(x => "on " + x.When.AddDays(1)).Distinct());
        CheckRefused(v => v.Select(x => "on " + (x.HasPlace ? local : x.When.AddDays(1))).Distinct());
        CheckRefused(v => v.Select(x => x.Local.AddDays(1)).Distinct());
        CheckRefused(v => v.Select(x => x.Local.AddHours(1)).Distinct());
        CheckRefused(v => v.Select(x => (x.HasPlace ? x.When : x.Local).AddHours(1)).Distinct());
        CheckRefused(v => v.Select(x => x.When.AddDays(1)).Concat(v.Select(x => x.Local)));
        CheckRefused(v => v.Select(x => x.Local).Concat(v.Select(x => x.When.AddDays(1))));
        CheckRefused(v => v.Select(x => x.Sent.AddDays(1)).Distinct());
    }

    // Also what the server can't compute: a part of a millisecond, or a day and a half.
    [Fact]
    public void The_client_computes_a_final_Select()
    {
        DateTime local = Start.ToLocalTime(), unspecified = DateTime.SpecifyKind(Start, DateTimeKind.Unspecified);
        var third = 1.0 / 3;
        Check(v => v.Select(x => x.When.AddDays(1)));
        Check(v => v.OrderBy(x => x.When.AddDays(1)).Select(x => x.When.AddDays(1)));
        Check(v => v.Select(x => x.When.AddDays(1.5)));
        Check(v => v.Select(x => x.When.AddDays(third)));
        Check(v => v.Select(x => local.AddDays(x.Days)));
        Check(v => v.Select(x => unspecified.AddDays(x.Days)));
        Check(v => v.Select(x => (x.HasPlace ? x.When : local).AddDays(1)));
        Check(v => v.Select(x => x.Local.AddDays(1)));
        Check(v => v.Select(x => x.Local.AddHours(1)));
        Check(v => v.Select(x => x.Sent.AddDays(1)));
    }

    private void Check<T>(Func<IQueryable<Visit>, IEnumerable<T>> query, [CallerArgumentExpression(nameof(query))] string text = "")
    {
        using var zone = new LocalTimeZone(-5);
        var expected = Show(query(Visits(linked: true).AsQueryable()));
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(mode);
            var actual = Show(query(db.Visits));
            Assert.True(expected == actual, $"{text} ({mode})\nexpected {expected}\nactual   {actual}");
        }
    }

    private void CheckThrows<T>(Func<IQueryable<Visit>, IEnumerable<T>> query)
    {
        using var zone = new LocalTimeZone(-5);
        Assert.ThrowsAny<Exception>(() => Show(query(Visits(linked: true).AsQueryable())));
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        var exception = Assert.Throws<InvalidOperationException>(() => Show(query(db.Visits)));
        // The text is that of the runtime.
        Assert.Equal(Assert.Throws<InvalidOperationException>(() => _ = ((DateTime?)null)!.Value).Message, exception.Message);
    }

    private void CheckRefused<T>(Func<IQueryable<Visit>, IEnumerable<T>> query, [CallerArgumentExpression(nameof(query))] string text = "")
    {
        using var zone = new LocalTimeZone(-5);
        using var db = CreateContext(MongoQueryProvider.NativeOnly);
        var exception = Record.Exception(() => Show(query(db.Visits)));
        Assert.True(exception is NativeTranslationNotSupportedException, $"{text}: {exception}");
    }

    // "o" shows the kind.
    private static string Show<T>(IEnumerable<T> rows)
        => string.Join(", ", rows.Select(r => r switch
        {
            DateTime date => date.ToString("o"),
            DateTimeOffset date => date.ToString("o"),
            null => "null",
            _ => r.ToString()
        }).Order(StringComparer.Ordinal));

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
