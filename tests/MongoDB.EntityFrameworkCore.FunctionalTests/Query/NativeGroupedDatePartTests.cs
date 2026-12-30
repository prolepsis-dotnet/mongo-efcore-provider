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

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>Operators that read a part of a date, <c>x.Last.Year</c>, which is a key or an aggregate of a group (#558).</summary>
public class NativeGroupedDatePartTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTime Day = new(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Queries = new()
    {
        ["max, Where"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Where(x => x.Last.Year == 2020),
        ["max, Where Date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Where(x => x.Last.Date == Day),
        ["max, OrderBy"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).OrderByDescending(x => x.Last.Date).ThenBy(x => x.Key).Take(2),
        ["max, GroupBy"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).GroupBy(x => x.Last.Year).Select(g => new { g.Key, N = g.Count() }),
        ["max, Count"] = q => new object?[] { q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Count(x => x.Last.Year == 2020) },
        ["max, All"] = q => new object?[] { q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).All(x => x.Last.Year == 2020) },
        ["max, Max"] = q => new object?[] { q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Max(x => x.Last.Hour) },
        ["max, Take, Where"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).OrderBy(x => x.Key).Take(2).Where(x => x.Last.Hour > 5),
        ["max, part of a second group"] = q => q.GroupBy(d => new { d.Name, d.Number }).Select(g => new { g.Key.Name, Last = g.Max(d => d.Date) }).GroupBy(x => x.Name).Select(g => new { g.Key, M = g.Max(x => x.Last.Hour), S = g.Sum(x => x.Last.Year) }),
        ["max alone, Where"] = q => q.GroupBy(d => d.Name).Select(g => g.Max(d => d.Date)).Where(x => x.Year == 2020).Select(x => new { x }),
        ["max of a computed date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date.AddDays(1)) }).Where(x => x.Last.Day == 3),
        ["max of an owned date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Box.Date) }).Where(x => x.Last.Year == 2020),
        ["max of an element's date"] = q => q.SelectMany(d => d.Parts, (d, p) => new { d.Name, p.Date }).GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.Date) }).Where(x => x.Last.Year == 2020),
        ["max of a nullable date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Sent) }).Where(x => x.Last != null && x.Last.Value.Year == 2020),
        ["max and min"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, First = g.Min(d => d.Date), Last = g.Max(d => d.Date) }).Where(x => x.Last.Hour - x.First.Hour > 1),
        ["max with a time added"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Date) }).Where(x => x.Last.AddDays(1).Day == 4),
        ["max after a Distinct"] = q => q.Select(d => new { d.Name, d.Date }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.Date) }).Where(x => x.Last.Year == 2020),
        ["max of distinct dates"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Select(d => d.Sent).Distinct().Max() }).Where(x => x.Last != null && x.Last.Value.Year == 2020),
        ["key, Where"] = q => q.GroupBy(d => d.Date).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Year == 2020),
        ["key alone, Where"] = q => q.GroupBy(d => d.When).Select(g => g.Key).Where(x => x.Date == Day).Select(x => new { x }),
        ["key, nullable"] = q => q.GroupBy(d => d.Sent).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key != null && x.Key.Value.Year == 2020),
        ["key, computed"] = q => q.GroupBy(d => d.Date.Date).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Year == 2020),
        ["whole key"] = q => q.GroupBy(d => new { d.Date, d.Name }).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Date.Year == 2020),
        ["whole key alone"] = q => q.GroupBy(d => new { d.Date, d.Name }).Select(g => g.Key).Where(x => x.Date.Date == Day)
    };

    // The server would take the part from the stored time, which isn't the local one, or can't take it from a text.
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Refusals = new()
    {
        ["max of a local date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Local) }).Where(x => x.Last.Hour == 5),
        ["max of a local date, OrderBy"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Local) }).OrderBy(x => x.Last.Hour),
        ["max of a changed local date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Local.AddHours(1)) }).Where(x => x.Last.Hour == 5),
        ["local key"] = q => q.GroupBy(d => d.Local).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Hour == 5),
        ["whole key with a local date"] = q => q.GroupBy(d => new { d.Local, d.Name }).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Local.Hour == 5),
        ["max of distinct local dates"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Select(d => d.MaybeLocal).Distinct().Max() }).Where(x => x.Last!.Value.Hour == 5),
        ["max of a local date after a Distinct"] = q => q.Select(d => new { d.Name, d.Local }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.Local) }).Where(x => x.Last.Hour == 5),
        ["local key after a Distinct"] = q => q.Select(d => new { d.Name, d.Local }).Distinct().GroupBy(x => x.Local).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Hour == 5),
        ["max of a conditional local date, second group"] = q => q.GroupBy(d => new { d.Name, d.Number }).Select(g => new { g.Key.Name, L = g.Max(d => d.Number == 1 ? d.Local : (DateTime?)null) }).GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.L) }).Where(x => x.Last!.Value.Hour == 5),
        // A part of a missing value would be read as 0, where C# throws.
        ["key that is the value of a nullable"] = q => q.GroupBy(d => d.Sent!.Value).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key.Year).Select(g => new { g.Key, N = g.Count() }),
        ["whole key with the value of a nullable"] = q => q.GroupBy(d => new { S = d.Sent!.Value, d.Name }).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.Key.S.Year).Select(g => new { g.Key, N = g.Count() }),
        ["max of the value of a nullable"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Sent!.Value) }).GroupBy(x => x.Last.Year).Select(g => new { g.Key, N = g.Count() }),
        ["max of a changed date after a Distinct"] = q => q.Select(d => new { d.Name, d.Shifted }).Distinct().GroupBy(x => x.Name).Select(g => new { g.Key, Last = g.Max(x => x.Shifted) }).Where(x => x.Last.Day == 2),
        ["max of a changed date"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Shifted) }).Where(x => x.Last.Day == 2),
        ["max of a text"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, Last = g.Max(d => d.Text) }).Where(x => x.Last.Year == 2020),
        ["text key"] = q => q.GroupBy(d => d.Text).Select(g => new { g.Key, N = g.Count() }).Where(x => x.Key.Year == 2020)
    };

    public static TheoryData<string> Names => new(Queries.Keys);
    public static TheoryData<string> RefusedNames => new(Refusals.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Answers_as_over_objects(string name)
    {
        using var db = CreateContext();

        Assert.Equal(Text(Queries[name](Rows.AsQueryable())), Text(Queries[name](db.Rows.AsNoTracking())));
    }

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void Is_refused(string name)
    {
        using var db = CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(() => Refusals[name](db.Rows.AsNoTracking()).ToList());
    }

    private Db CreateContext()
    {
        var db = new Db(new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        if (!db.Rows.Any())
        {
            db.AddRange(Rows);
            db.SaveChanges();
        }

        return db;
    }

    private static string Text(IEnumerable<object?> rows)
        => string.Join("\n", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));

    private static List<Row> Rows
        => [NewRow(1, "a", Day), NewRow(2, "a", Day.AddHours(5)), NewRow(3, "b", Day.AddHours(5)), NewRow(4, "b", Day.AddHours(31)), NewRow(5, "c", Day.AddYears(1).AddHours(1))];

    private static Row NewRow(int id, string name, DateTime date)
        => new()
        {
            Id = id, Name = name, Number = id % 2, Date = date, When = date, Sent = id == 5 ? null : date, Local = date.ToLocalTime(), MaybeLocal = date.ToLocalTime(), Shifted = date, Text = date,
            Box = new() { Date = date.AddDays(1) }, Parts = [new() { Date = date }, new() { Date = date.AddHours(1) }]
        };

    public class Row
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Number { get; set; }
        public DateTime Date { get; set; }
        public DateTime When { get; set; }
        public DateTime? Sent { get; set; }
        public DateTime Local { get; set; }
        public DateTime? MaybeLocal { get; set; }
        public DateTime Shifted { get; set; }
        public DateTime Text { get; set; }
        public Dated Box { get; set; } = null!;
        public List<Dated> Parts { get; set; } = [];
    }

    public class Dated
    {
        public DateTime Date { get; set; }
    }

    private class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Row> Rows { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Row>(b =>
            {
                b.Property(r => r.Id).ValueGeneratedNever();
                b.Property(r => r.When).HasElementName("w");
                b.Property(r => r.Local).HasDateTimeKind(DateTimeKind.Local);
                b.Property(r => r.MaybeLocal).HasDateTimeKind(DateTimeKind.Local);
                b.Property(r => r.Shifted).HasConversion(d => d.AddDays(1), d => d.AddDays(-1));
                b.Property(r => r.Text).HasConversion<string>();
                b.OwnsOne(r => r.Box);
                b.OwnsMany(r => r.Parts);
            });
    }
}
