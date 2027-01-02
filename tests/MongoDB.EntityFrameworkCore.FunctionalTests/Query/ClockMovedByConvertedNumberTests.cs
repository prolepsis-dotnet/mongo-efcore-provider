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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// The server would move a date by the number that is stored, which isn't the property's value if that has a converter. So these queries are refused.
/// </summary>
public class ClockMovedByConvertedNumberTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Level { Low, High }

    public class Parcel
    {
        public int Id { get; set; }
        // Stored as twice the value.
        public int Days { get; set; }
        public double Hours { get; set; }
        public int Plain { get; set; }
        public DateTimeOffset Sent { get; set; }
        public DateTime When { get; set; }
        public DateTimeOffset Due { get; set; }
        // Stored as text.
        public bool Fragile { get; set; }
        public Level Level { get; set; }
        public DateTimeOffset Seen { get; set; }
    }

    [Fact]
    public void A_filter()
    {
        using var db = CreateContext();
        var day = new DateTime(2020, 1, 2);

        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddDays(p.Days)).ToList());
        Refused(() => db.Parcels.Where(p => DateTimeOffset.UtcNow.AddDays(p.Days) > p.Sent).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddDays(p.Days + 1)).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddHours(p.Hours)).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddMinutes(p.Days)).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddSeconds(p.Days)).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddMilliseconds(p.Days)).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddMonths(p.Days)).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddYears(p.Days)).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.Now.AddDays(p.Days)).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent < DateTime.UtcNow.AddDays(p.Days)).ToList());
        Refused(() => db.Parcels.Where(p => p.When < DateTime.UtcNow.AddDays(p.Days)).ToList());
        Refused(() => db.Parcels.Where(p => p.When < DateTimeOffset.UtcNow.AddDays(p.Days).UtcDateTime).ToList());
        Refused(() => db.Parcels.Where(p => p.Sent.AddDays(p.Days) < DateTimeOffset.UtcNow).ToList());
        Refused(() => db.Parcels.Where(p => new DateTime(2020, 1, 1).AddDays(p.Days) == day).ToList());
        Refused(() => db.Parcels.Where(p => new DateTime(2000 + p.Days, 1, 1) > day).ToList());
        Refused(() => db.Parcels.Where(p => new DateTime(p.Plain, 1, 1).AddDays(p.Days) > day).ToList());
    }

    [Fact]
    public void A_deletion()
    {
        using var db = CreateContext();
        Assert.Throws<InvalidOperationException>(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddDays(p.Days)).ExecuteDelete());
        Assert.Equal(1, db.Parcels.Count());
    }

    [Fact]
    public void An_update()
    {
        using var db = CreateContext();
        Assert.Throws<InvalidOperationException>(() => db.Parcels.ExecuteUpdate(s => s.SetProperty(p => p.Due, p => DateTimeOffset.UtcNow.AddDays(p.Days))));
        Assert.Throws<InvalidOperationException>(() => db.Parcels.ExecuteUpdate(s => s.SetProperty(p => p.Due, p => DateTimeOffset.UtcNow.AddHours(p.Hours))));
        Assert.Throws<InvalidOperationException>(() => db.Parcels.ExecuteUpdate(s => s.SetProperty(p => p.Due, p => DateTimeOffset.UtcNow.AddMonths(p.Days))));
        Assert.Throws<InvalidOperationException>(() => db.Parcels.ExecuteUpdate(s => s.SetProperty(p => p.When, p => DateTime.UtcNow.AddDays(p.Days))));
        Assert.Throws<InvalidOperationException>(() => db.Parcels.ExecuteUpdate(s => s.SetProperty(p => p.When, p => p.When.AddDays(p.Days))));
        Assert.Throws<InvalidOperationException>(() => db.Parcels.ExecuteUpdate(s => s.SetProperty(p => p.Due, p => p.Sent.AddDays(p.Days))));
        Assert.Equal(s_sent, db.Parcels.Single().Due);
    }

    [Fact]
    public void A_number_that_is_stored_as_it_is()
    {
        using var db = CreateContext();
        Assert.Empty(db.Parcels.Where(p => p.Sent > DateTimeOffset.UtcNow.AddDays(p.Plain)));
        Assert.Single(db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddDays(p.Plain)));
#if !EF8 // no ExecuteUpdate there
        db.Parcels.ExecuteUpdate(s => s.SetProperty(p => p.Due, p => DateTimeOffset.UtcNow.AddDays(p.Plain)));
        Assert.Equal(3, (db.Parcels.AsNoTracking().Single().Due - DateTimeOffset.UtcNow).TotalDays, tolerance: 0.1);
#endif
    }

    // The parcel was sent on 2 January 2020, and Days is 1.
    [Fact]
    public void A_date_that_is_made_from_the_key_of_a_group()
    {
        using var db = CreateContext();
        var day = new DateTime(2020, 1, 2);
        var groups = db.Parcels.GroupBy(p => new { Month = new DateTime(p.Sent.Year, p.Sent.Month, 1), p.Days, p.Plain });

        Assert.Single(groups.Where(g => g.Key.Month.AddDays(g.Key.Plain) > day).Select(g => g.Count()).ToList());
        Refused(() => groups.Where(g => g.Key.Month.AddDays(g.Key.Days) > day).Select(g => g.Count()).ToList());
        Refused(() => groups.Where(g => g.Key.Month.AddDays(g.Key.Days) == day).Select(g => g.Count()).ToList());
        List<DateTime> days = [day];
        Refused(() => groups.Where(g => days.Contains(g.Key.Month.AddDays(g.Key.Days))).Select(g => g.Count()).ToList());
    }

    // It only says which of two numbers counts, and is compared with what is stored. The parcel isn't fragile, which is stored as a text that isn't false.
    [Fact]
    public void A_converted_property_in_the_test_of_a_choice()
    {
        using var db = CreateContext();
        var times = new List<DateTime> { s_sent.DateTime };

        Assert.Single(db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddYears(p.Fragile ? -100 : 1)));
        Assert.Empty(db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddYears(!p.Fragile ? -100 : 1)));
        Assert.Single(db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddYears(p.Fragile || p.Plain > 5 ? -100 : 1)));
        Assert.Single(db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddYears(p.Level == Level.High ? 1 : -100)));
        Assert.Single(db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddYears(p.Level.ToString() == "High" ? 1 : -100)));
        Assert.Single(db.Parcels.Where(p => p.When < DateTime.UtcNow.AddYears(p.Fragile ? -100 : 1)));
        Assert.Empty(db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddDays((p.Fragile ? 1 : -2) * 40_000)));
        Assert.Single(db.Parcels.Where(p => times.Contains(p.Fragile ? p.Due.DateTime.AddDays(1) : p.Sent.DateTime)));
        // The number is still the stored one.
        Refused(() => db.Parcels.Where(p => p.Sent < DateTimeOffset.UtcNow.AddDays(p.Fragile ? 1 : p.Days)).ToList());

#if !EF8 // no ExecuteUpdate there
        db.Parcels.ExecuteUpdate(s => s.SetProperty(p => p.Due, p => DateTimeOffset.UtcNow.AddDays(p.Fragile ? 1 : 4)));
        Assert.Equal(4, (db.Parcels.AsNoTracking().Single().Due - DateTimeOffset.UtcNow).TotalDays, tolerance: 0.1);
#endif
    }

    [Fact]
    public void A_list_and_the_clock_time_of_a_converted_date()
    {
        using var db = CreateContext();
        List<DateTime> times = [s_sent.DateTime];
        List<DateTime?> nullableTimes = [s_sent.DateTime, null];

        Assert.Single(db.Parcels.Where(p => times.Contains(p.Sent.DateTime)));
        Refused(() => db.Parcels.Where(p => times.Contains(p.Seen.DateTime)).ToList());
        Refused(() => db.Parcels.Where(p => nullableTimes.Contains(p.Seen.DateTime)).ToList());
        Refused(() => db.Parcels.Where(p => times.Contains(p.Seen.Date)).ToList());
        Refused(() => db.Parcels.Where(p => times.Contains(p.Seen.UtcDateTime)).ToList());
        Refused(() => db.Parcels.Where(p => p.Seen.DateTime == times[0]).ToList());
    }

    private static readonly DateTimeOffset s_sent = new(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static void Refused(Action query)
        => Assert.Throws<NativeTranslationNotSupportedException>(query);

    private ParcelContext CreateContext([System.Runtime.CompilerServices.CallerMemberName] string collection = "")
    {
        var db = new ParcelContext(
            new DbContextOptionsBuilder().UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options,
            TemporaryDatabaseFixtureBase.CreateCollectionName(collection));
        db.Add(new Parcel { Id = 1, Days = 1, Hours = 1.5, Plain = 3, Level = Level.High, Sent = s_sent, Due = s_sent, Seen = s_sent, When = s_sent.UtcDateTime });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return db;
    }

    private class ParcelContext(DbContextOptions options, string collection) : DbContext(options)
    {
        public DbSet<Parcel> Parcels => Set<Parcel>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Parcel>(b =>
            {
                b.ToCollection(collection);
                b.Property(p => p.Days).HasConversion(v => v * 2, v => v / 2);
                b.Property(p => p.Hours).HasConversion(v => v * 2, v => v / 2);
                b.Property(p => p.Fragile).HasConversion<string>();
                b.Property(p => p.Level).HasConversion<string>();
                b.Property(p => p.Seen).HasConversion<string>();
            });
    }
}
