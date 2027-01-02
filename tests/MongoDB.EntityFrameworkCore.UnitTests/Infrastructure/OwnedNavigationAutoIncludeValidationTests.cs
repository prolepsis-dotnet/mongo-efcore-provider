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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using MongoDB.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.UnitTests.Infrastructure;

/// <summary>
/// An entity that is loaded without an owned navigation, changed and saved erases what is stored for it, so the model validation
/// raises <see cref="MongoEventId.OwnedNavigationNotAutoIncluded"/> for <c>AutoInclude(false)</c> on one, as an error by default (#759).
/// </summary>
public static class OwnedNavigationAutoIncludeValidationTests
{
    private const string ConnectionString = "mongodb://localhost:27017";

    public static TheoryData<string, string> Places => new()
    {
        { "root reference", "Customer.Spot" },
        { "root collection", "Customer.Notes" },
        { "nested reference", "Home.Spot" },
        { "nested collection", "Home.Notes" },
        { "element reference", "Visit.Spot" },
        { "element collection", "Visit.Notes" },
        { "derived reference", "VipCustomer.Lounge" },
        { "derived collection", "VipCustomer.Perks" },
    };

    private static void SwitchOff(ModelBuilder mb, string place)
    {
        mb.Entity<Customer>(b =>
        {
            switch (place)
            {
                case "root reference": b.Navigation(c => c.Spot).AutoInclude(false); break;
                case "root collection": b.Navigation(c => c.Notes).AutoInclude(false); break;
                case "nested reference": b.OwnsOne(c => c.Home, h => h.Navigation(x => x.Spot).AutoInclude(false)); break;
                case "nested collection": b.OwnsOne(c => c.Home, h => h.Navigation(x => x.Notes).AutoInclude(false)); break;
                case "element reference": b.OwnsMany(c => c.Visits, v => v.Navigation(x => x.Spot).AutoInclude(false)); break;
                case "element collection": b.OwnsMany(c => c.Visits, v => v.Navigation(x => x.Notes).AutoInclude(false)); break;
                case "derived reference": mb.Entity<VipCustomer>().Navigation(c => c.Lounge).AutoInclude(false); break;
                case "derived collection": mb.Entity<VipCustomer>().Navigation(c => c.Perks).AutoInclude(false); break;
                default: throw new ArgumentOutOfRangeException(nameof(place));
            }
        });
    }

    [Theory]
    [MemberData(nameof(Places))]
    public static void Throws_by_default_and_names_the_navigation(string place, string navigation)
    {
        using var db = new ModelContext(mb => SwitchOff(mb, place));

        var message = Assert.Throws<InvalidOperationException>(() => db.Model).Message;

        Assert.Contains($"'{navigation}'", message);
        Assert.Contains("erases", message);
        Assert.Contains("replaces the stored items", message);
        Assert.Contains("MongoEventId.OwnedNavigationNotAutoIncluded", message);
        Assert.Equal(2, message.Split("ConfigureWarnings").Length); // only in the text that EF Core adds
        Assert.DoesNotContain("IgnoreAutoIncludes", message);
        Assert.DoesNotContain("Load()", message);
    }

    [Theory]
    [MemberData(nameof(Places))]
    public static void Is_logged_once_for_each_navigation_when_it_does_not_throw(string place, string navigation)
    {
        List<EventData> events = [];
        using var db = new ModelContext(
            mb => SwitchOff(mb, place),
            o => o.ConfigureWarnings(w => w.Log(MongoEventId.OwnedNavigationNotAutoIncluded)),
            events: events);

        _ = db.Model;

        var data = Assert.IsType<NavigationEventData>(Assert.Single(events));
        Assert.Equal(LogLevel.Warning, data.LogLevel);
        Assert.Equal(navigation, $"{data.Navigation.DeclaringEntityType.DisplayName()}.{data.Navigation.Name}");
        Assert.Contains($"'{navigation}'", data.ToString());
    }

    [Fact]
    public static void Every_navigation_is_logged_when_there_are_several()
    {
        List<EventData> events = [];
        using var db = new ModelContext(
            mb =>
            {
                foreach (var row in Places)
                {
                    SwitchOff(mb, row.Data.Item1);
                }
            },
            o => o.ConfigureWarnings(w => w.Log(MongoEventId.OwnedNavigationNotAutoIncluded)),
            events: events);

        _ = db.Model;

        Assert.Equal(
            Places.Select(row => row.Data.Item2).Order(StringComparer.Ordinal),
            events.Cast<NavigationEventData>()
                .Select(e => $"{e.Navigation.DeclaringEntityType.DisplayName()}.{e.Navigation.Name}").Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void Can_be_turned_off_before_or_after_UseMongoDB(bool before)
    {
        List<EventData> events = [];
        using var db = new ModelContext(
            mb => SwitchOff(mb, "root reference"),
            o => o.ConfigureWarnings(w => w.Ignore(MongoEventId.OwnedNavigationNotAutoIncluded)),
            before, events);

        _ = db.Model;

        Assert.Empty(events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void Can_be_logged_before_or_after_UseMongoDB(bool before)
    {
        List<EventData> events = [];
        using var db = new ModelContext(
            mb => SwitchOff(mb, "root reference"),
            o => o.ConfigureWarnings(w => w.Log(MongoEventId.OwnedNavigationNotAutoIncluded)),
            before, events);

        _ = db.Model;

        Assert.Single(events);
    }

    // For EF Core, Default is for events with no behavior of their own. An event that throws by default has one, here as in EF Core.
    [Theory]
    [InlineData(true, WarningBehavior.Ignore)]
    [InlineData(false, WarningBehavior.Ignore)]
    [InlineData(true, WarningBehavior.Log)]
    [InlineData(false, WarningBehavior.Log)]
    [InlineData(true, WarningBehavior.Throw)]
    [InlineData(false, WarningBehavior.Throw)]
    public static void The_default_for_all_warnings_does_not_turn_it_off_but_its_own_setting_does(
        bool before, WarningBehavior defaultBehavior)
    {
        using (var db = new ModelContext(
                   mb => SwitchOff(mb, "root reference"),
                   o => o.ConfigureWarnings(w => w.Default(defaultBehavior)),
                   before))
        {
            Assert.Throws<InvalidOperationException>(() => db.Model);
        }

        using (var db = new ModelContext(
                   mb => SwitchOff(mb, "root reference"),
                   o => o.ConfigureWarnings(w => w.Default(defaultBehavior)
                       .Ignore(MongoEventId.OwnedNavigationNotAutoIncluded, CoreEventId.SensitiveDataLoggingEnabledWarning)),
                   before))
        {
            _ = db.Model;
        }
    }

    [Fact]
    public static void Is_not_raised_for_owned_navigations_that_are_loaded()
    {
        List<EventData> events = [];
        using var db = new ModelContext(mb => mb.Entity<Customer>().Navigation(c => c.Spot).AutoInclude(), events: events);

        _ = db.Model;

        Assert.Empty(events);
    }

    [Fact]
    public static void Is_not_raised_for_navigations_embedded_by_convention()
    {
        List<EventData> events = [];
        using var db = new ModelContext(_ => { }, events: events, configureOwned: false);

        Assert.True(db.Model.FindEntityType(typeof(Customer))!.FindNavigation(nameof(Customer.Home))!.TargetEntityType.IsOwned());
        Assert.Empty(events);
    }

    [Fact]
    public static void Is_not_raised_for_navigations_to_other_collections_or_back_to_the_owner()
    {
        List<EventData> events = [];
        using var db = new ModelContext(
            mb =>
            {
                mb.Entity<Customer>().Navigation(c => c.Region).AutoInclude(false);
                mb.Entity<Region>().Navigation(r => r.Customers).AutoInclude(false);
            },
            events: events);

        var customer = db.Model.FindEntityType(typeof(Customer))!;
        Assert.False(customer.FindNavigation(nameof(Customer.Region))!.IsEagerLoaded);
        Assert.False(customer.FindNavigation(nameof(Customer.Home))!.TargetEntityType.FindNavigation(nameof(Home.Customer))!.IsEagerLoaded);
        Assert.Empty(events);
    }

    [Fact]
    public static void Is_not_raised_for_an_ignored_navigation()
    {
        List<EventData> events = [];
        using var db = new ModelContext(
            mb =>
            {
                SwitchOff(mb, "root reference");
                mb.Entity<Customer>().Ignore(c => c.Spot);
            },
            events: events);

        _ = db.Model;

        Assert.Empty(events);
    }

    private class Customer
    {
        public int Id { get; set; }
        public Spot Spot { get; set; }
        public List<Note> Notes { get; set; }
        public Home Home { get; set; }
        public List<Visit> Visits { get; set; }
        public int? RegionId { get; set; }
        public Region Region { get; set; }
    }

    private class VipCustomer : Customer
    {
        public Spot Lounge { get; set; }
        public List<Note> Perks { get; set; }
    }

    private class Region
    {
        public int Id { get; set; }
        public List<Customer> Customers { get; set; }
    }

    private class Home
    {
        public string City { get; set; }
        public Spot Spot { get; set; }
        public List<Note> Notes { get; set; }
        public Customer Customer { get; set; }
    }

    private class Visit
    {
        public string Title { get; set; }
        public Spot Spot { get; set; }
        public List<Note> Notes { get; set; }
    }

    private class Spot
    {
        public int X { get; set; }
    }

    private class Note
    {
        public string Text { get; set; }
    }

    private sealed class ModelContext(
        Action<ModelBuilder> configure,
        Action<DbContextOptionsBuilder>? configureOptions = null,
        bool optionsBeforeProvider = false,
        List<EventData>? events = null,
        bool configureOwned = true) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (optionsBeforeProvider)
            {
                configureOptions?.Invoke(optionsBuilder);
            }

            optionsBuilder
                .UseMongoDB(ConnectionString, "UnitTests")
                .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

            if (!optionsBeforeProvider)
            {
                configureOptions?.Invoke(optionsBuilder);
            }

            if (events != null)
            {
                optionsBuilder.LogTo((id, _) => id == MongoEventId.OwnedNavigationNotAutoIncluded, events.Add);
            }
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Region>();
            modelBuilder.Entity<Customer>(b =>
            {
                if (configureOwned)
                {
                    b.OwnsOne(c => c.Spot);
                    b.OwnsMany(c => c.Notes);
                    b.OwnsOne(c => c.Home, h =>
                    {
                        h.WithOwner(x => x.Customer);
                        h.OwnsOne(x => x.Spot);
                        h.OwnsMany(x => x.Notes);
                    });
                    b.OwnsMany(c => c.Visits, v =>
                    {
                        v.OwnsOne(x => x.Spot);
                        v.OwnsMany(x => x.Notes);
                    });
                }
            });
            modelBuilder.Entity<VipCustomer>(b =>
            {
                if (configureOwned)
                {
                    b.OwnsOne(c => c.Lounge);
                    b.OwnsMany(c => c.Perks);
                }
            });
            configure(modelBuilder);
        }
    }

    private sealed class IgnoreCacheKeyFactory : IModelCacheKeyFactory
    {
        private static int __count;

        public object Create(DbContext context, bool designTime)
            => Interlocked.Increment(ref __count);
    }
}
