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
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A filter on an included collection that reads a navigation of the element (#228): a nested <c>$lookup</c> and <c>$unwind</c> in the
/// collection's own <c>$lookup</c>, with the referenced type's query filter, and then the <c>$match</c>. Null is treated as by a <c>Where</c> on the query root (#183).
/// </summary>
[XUnitCollection("QueryTests")]
public class CollectionIncludeNavigationFilterTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Owner
    {
        public int Id { get; set; }
        public List<Kid> Kids { get; set; } = [];
    }

    public class Kid
    {
        public int Id { get; set; }
        public int Age { get; set; }
        public string? Name { get; set; }
        public int? OwnerId { get; set; }
        public int? RegionId { get; set; }
        public Region? Region { get; set; }
        public int? MentorId { get; set; }
        public Kid? Mentor { get; set; }
        public Locker? Locker { get; set; }
        public Badge? Badge { get; set; }
        public List<Toy> Toys { get; set; } = [];
    }

    public class Badge
    {
        public int Level { get; set; }
        public int? IssuerId { get; set; }
        public Region? Issuer { get; set; }
    }

    public class Locker
    {
        public int Id { get; set; }
        public int Size { get; set; }
        public int? KidId { get; set; }
    }

    public class Toy
    {
        public int Id { get; set; }
        public int? KidId { get; set; }
        public int? MakerId { get; set; }
        public Region? Maker { get; set; }
    }

    public class Region
    {
        public int Id { get; set; }
        public int Zone { get; set; }
        public bool Active { get; set; }
        public string? Name { get; set; }
        public int? Rank { get; set; }
        public int? CountryId { get; set; }
        public Country? Country { get; set; }
    }

    public class Country
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Size { get; set; }
    }

    [Flags]
    public enum Filters
    {
        Plain = 0,
        KidZone = 1,
        RegionActive = 2,
        RegionCountry = 4,
        RequiredRegion = 8,
        NamedFilters = 16
    }

    public class NavDbContext(TemporaryDatabaseFixture database, string suffix, MongoQueryProvider mode, Filters model = Filters.Plain)
        : DbContext(new DbContextOptionsBuilder<NavDbContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, b => b.UseQueryProvider(mode))
            .ReplaceService<IModelCacheKeyFactory, KeyFactory>()
            .ConfigureWarnings(x => x
                .Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)
                .Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning))
            .Options)
    {
        // Contexts that agree on these share a model and the cached query, so only a parameter can tell their filters apart.
        public (string, Filters) Key => (suffix, model);

        public int MinZone { get; init; }
        public bool Active { get; init; } = true;

        public DbSet<Owner> Owners { get; set; } = null!;

        // The conventions take a type with no set for an owned one.
        public DbSet<Kid> Kids { get; set; } = null!;
        public DbSet<Locker> Lockers { get; set; } = null!;
        public DbSet<Toy> Toys { get; set; } = null!;
        public DbSet<Region> Regions { get; set; } = null!;
        public DbSet<Country> Countries { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Owner>(o =>
            {
                o.ToCollection("owners" + suffix);
                o.HasMany(x => x.Kids).WithOne().HasForeignKey(x => x.OwnerId);
            });
            mb.Entity<Kid>(k =>
            {
                k.ToCollection("kids" + suffix);
                k.HasOne(x => x.Region).WithMany().HasForeignKey(x => x.RegionId).IsRequired(model.HasFlag(Filters.RequiredRegion));
                k.HasOne(x => x.Mentor).WithMany().HasForeignKey(x => x.MentorId);
                k.HasMany(x => x.Toys).WithOne().HasForeignKey(x => x.KidId);
                k.OwnsOne(x => x.Badge, b => b.HasOne(x => x.Issuer).WithMany().HasForeignKey(x => x.IssuerId));
                if (model.HasFlag(Filters.KidZone))
                {
                    k.HasQueryFilter(x => x.Region!.Zone >= MinZone);
                }

#if EF10 || EF11
                if (model.HasFlag(Filters.NamedFilters))
                {
                    k.HasQueryFilter("zone", x => x.Region!.Zone >= MinZone);
                    k.HasQueryFilter("active", x => x.Region!.Active);
                }
#endif
            });
            mb.Entity<Locker>(l =>
            {
                l.ToCollection("lockers" + suffix);
                l.HasOne<Kid>().WithOne(x => x.Locker).HasForeignKey<Locker>(x => x.KidId);
            });
            mb.Entity<Toy>(t =>
            {
                t.ToCollection("toys" + suffix);
                t.HasOne(x => x.Maker).WithMany().HasForeignKey(x => x.MakerId);
            });
            mb.Entity<Region>(r =>
            {
                r.ToCollection("regions" + suffix);
                r.HasOne(x => x.Country).WithMany().HasForeignKey(x => x.CountryId);
                if (model.HasFlag(Filters.RegionActive))
                {
                    r.HasQueryFilter(x => x.Active == Active);
                }

                if (model.HasFlag(Filters.RegionCountry))
                {
                    r.HasQueryFilter(x => x.Country!.Name == "land");
                }
            });
            mb.Entity<Country>().ToCollection("countries" + suffix);
        }

        private sealed class KeyFactory : IModelCacheKeyFactory
        {
            public object Create(DbContext context, bool designTime)
                => (typeof(NavDbContext), ((NavDbContext)context).Key, designTime);
        }
    }

    public static readonly TheoryData<bool> Modes = new()
    {
        true, false
    };

    // Most tests only read, so they share one set of collections. The tests of a class run one at a time.
    private static string? _sharedData;

    private string SharedData() => _sharedData ??= Seed();

    // Kid 1 is in region 1, 2 in region 2, 3 in region 3, 4 in none, and 5 in one that does not exist.
    private string Seed()
    {
        var suffix = "_" + Guid.NewGuid().ToString("N")[..8];
        BsonValue OrNull(object? value) => value is null ? BsonNull.Value : BsonValue.Create(value);

        void Insert(string collection, params BsonDocument[] documents)
            => database.MongoDatabase.GetCollection<BsonDocument>(collection + suffix).InsertMany(documents);

        BsonDocument Kid(int id, int age, string? name, int? region, int? mentor, BsonValue badge) => new()
        {
            { "_id", id }, { "Age", age }, { "Name", OrNull(name) }, { "OwnerId", 1 }, { "RegionId", OrNull(region) },
            { "MentorId", OrNull(mentor) }, { "Badge", badge }
        };

        BsonDocument Badge(int level, int? issuer) => new() { { "Level", level }, { "IssuerId", OrNull(issuer) } };

        BsonDocument Region(int id, int zone, bool active, string? name, int? rank, int? country) => new()
        {
            { "_id", id }, { "Zone", zone }, { "Active", active }, { "Name", OrNull(name) }, { "Rank", OrNull(rank) },
            { "CountryId", OrNull(country) }
        };

        BsonDocument Toy(int id, int kid, int? maker) => new() { { "_id", id }, { "KidId", kid }, { "MakerId", OrNull(maker) } };
        BsonDocument Locker(int id, int size, int? kid) => new() { { "_id", id }, { "Size", size }, { "KidId", OrNull(kid) } };

        Insert("owners", new BsonDocument("_id", 1));
        Insert("kids",
            Kid(1, 5, "north", 1, 2, Badge(1, 1)), Kid(2, 9, null, 2, 1, Badge(2, 2)), Kid(3, 7, "x", 3, 1, BsonNull.Value),
            Kid(4, 3, null, null, null, Badge(4, null)), Kid(5, 1, "y", 99, null, Badge(5, 99)));
        Insert("regions",
            Region(1, 1, true, "north", 3, 1), Region(2, 2, false, null, null, null), Region(3, 9, true, "south", 1, 1));
        Insert("countries", new BsonDocument { { "_id", 1 }, { "Name", "land" }, { "Size", 5 } });
        Insert("toys", Toy(1, 1, 1), Toy(2, 1, 2), Toy(3, 2, 1), Toy(4, 2, null));
        Insert("lockers", Locker(1, 3, 1), Locker(2, 5, null), Locker(3, 1, 2));
        return suffix;
    }

    private static List<Kid> Kids(IQueryable<Owner> query, bool tracked)
        => (tracked ? query : query.AsNoTracking()).ToList().Single().Kids;

    // With the region that ThenInclude loaded, if there is one.
    private static string Describe(IEnumerable<Kid> kids)
        => string.Join(" ", kids.Select(k => k.Id + (k.Region == null ? "" : ":" + (k.Region.Name ?? "?"))));

    private void AssertKids(
        string expected, MongoQueryProvider mode, bool tracked, Filters model, Func<NavDbContext, IQueryable<Owner>> query, int minZone = 0)
    {
        using var db = new NavDbContext(database, SharedData(), mode, model) { MinZone = minZone };
        Assert.Equal(expected, Describe(Kids(query(db), tracked)));
    }

    private static IQueryable<Owner> IncludeWhere(NavDbContext db, Expression<Func<Kid, bool>> filter)
    {
        Expression<Func<Owner, IEnumerable<Kid>>> kids = o => o.Kids;
        var where = Expression.Call(typeof(Enumerable), nameof(Enumerable.Where), [typeof(Kid)], kids.Body, filter);
        return db.Owners.Include(Expression.Lambda<Func<Owner, IEnumerable<Kid>>>(where, kids.Parameters));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Null_handling_of_a_navigation_is_that_of_the_root(bool tracked)
    {
        var one = 1;
        var two = 2;
        string? noName = null;
        int? noRank = null;

        (string Expected, Expression<Func<Kid, bool>> Filter)[] cases =
        [
            ("1", k => k.Region!.Zone == 1),
            ("2 3 4 5", k => k.Region!.Zone != 1),
            ("2 3 4 5", k => !(k.Region!.Zone == 1)),
            ("1", k => !(k.Region!.Zone != 1)),
            ("1", k => k.Region!.Zone == one),
            ("2 3 4 5", k => k.Region!.Zone != one),
            ("1 2", k => k.Region!.Zone < 5),
            ("3 4 5", k => !(k.Region!.Zone < 5)),
            ("1 2", k => k.Region!.Zone < k.Age),
            ("3 4 5", k => !(k.Region!.Zone < k.Age)),
            ("1 2 3 4 5", k => k.Region!.Zone != k.Age),
            ("1 3", k => k.Region!.Active),
            ("2", k => !k.Region!.Active),
            ("2", k => k.Region!.Active == false),
            ("2", k => !k.Region!.Active == true),
            ("2", k => !k.Region!.Active & k.Age > 0),
            ("2", k => k.Age > 0 ? !k.Region!.Active : k.Region!.Active),
            ("1 3", k => k.Region!.Active ^ k.Age < 0),
            ("2 4 5", k => k.Region!.Active != true),
            ("2 4 5", k => k.Region!.Name == null),
            ("1 3", k => k.Region!.Name != null),
            ("1", k => k.Region!.Name == "north"),
            ("2 3 4 5", k => k.Region!.Name != "north"),
            ("2 4 5", k => k.Region!.Name == noName),
            ("1 2 4", k => k.Region!.Name == k.Name),
            ("3 5", k => k.Region!.Name != k.Name),
            ("1", k => k.Region!.Name!.StartsWith("n")),
            ("2 3 4 5", k => !k.Region!.Name!.StartsWith("n")),
            ("1 3", k => k.Region!.Name!.Length > 4),
            ("2 4 5", k => k.Region!.Rank == null),
            ("2 4 5", k => k.Region!.Rank == noRank),
            ("3", k => k.Region!.Rank < 2),
            ("3", k => k.Region!.Rank < two),
            ("1 2 4 5", k => !(k.Region!.Rank < 2)),
            ("1 3", k => k.Region!.Rank.HasValue),
            ("2 4 5", k => !k.Region!.Rank.HasValue),
            ("2 4 5", k => k.Region!.Rank.HasValue == false),
            ("4 5", k => k.Region == null),
            ("1 2 3", k => k.Region != null),
            ("2 3", k => k.Region != null && k.Region.Zone != 1),
            ("1 4 5", k => k.Region == null || k.Region.Zone == 1),
            ("1 3 4 5", k => k.Region == null || k.Region.Active),
            ("2 4 5", k => !(k.Region != null && k.Region.Active)),
            ("1 2 4 5", k => !(k.Region!.Active && k.Age > 6)),
            ("", k => !(k.Region!.Active || k.Age > 6)),
            ("1 2 3", k => k.Region!.Active || k.Age == 9),
            ("1 2 3", k => k.Age > 4 || k.Region!.Zone == 1),
            ("1 4 5", k => k.Region!.Zone == 1 ? k.Age > 4 : k.Age < 4),
            ("1 2", k => k.Region!.Zone + 1 < 5),
            ("1", k => k.Region!.Zone + k.Age < 9),
            ("2 3 4 5", k => !k.Region!.Zone.ToString().StartsWith("1")),
            ("1", k => k.Region!.Id == 1),
            ("1", k => EF.Property<int>(k.Region!, "Zone") == 1),
            ("1 3", k => k.Region!.Country!.Name == "land"),
            ("2 4 5", k => k.Region!.Country!.Name != "land"),
            ("2 4 5", k => k.Region!.Country == null),
            ("1 3", k => k.Region!.Country!.Size < 9),
            ("3", k => k.Region!.Country!.Size < 9 && k.Region.Zone == 9),

            // Two references, and a reference with an owned type.
            ("4 5", k => k.Region!.Zone == k.Mentor!.Age),
            ("1 2", k => k.Badge!.Level <= k.Region!.Zone),
            ("", k => k.Badge!.Level + 1 < k.Region!.Zone)
        ];

        var mismatches = new List<string>();
        foreach (var (expected, filter) in cases)
        {
            string actual;
            try
            {
                using var db = new NavDbContext(database, SharedData(), MongoQueryProvider.NativeOnly);
                actual = string.Join(" ", Kids(IncludeWhere(db, filter), tracked).Select(k => k.Id).Order());
            }
            catch (Exception e)
            {
                actual = e.GetType().Name + ": " + e.Message.Split('\n')[0];
            }

            string root;
            try
            {
                using var db = new NavDbContext(database, SharedData(), MongoQueryProvider.NativeOnly);
                root = string.Join(" ", db.Kids.AsNoTracking().Where(k => k.OwnerId == 1).Where(filter).ToList().Select(k => k.Id).Order());
            }
            catch (Exception e)
            {
                root = e.GetType().Name + ": " + e.Message.Split('\n')[0];
            }

            if (actual != root) mismatches.Add($"{filter.Body}: the Include got [{actual}] but the root got [{root}]");

            if (actual != expected)
            {
                mismatches.Add($"{filter.Body}: expected [{expected}] but got [{actual}]");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Query_filter_that_reads_a_navigation_is_read_per_context(bool tracked)
    {
        AssertKids("1 2 3", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone, db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Id)), minZone: 1);
        AssertKids("2 3", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone, db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Id)), minZone: 2);
        AssertKids("3", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone, db => db.Owners.Include(o => o.Kids), minZone: 3);
        AssertKids("1 2 3 4 5", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone,
            db => db.Owners.IgnoreQueryFilters().Include(o => o.Kids.OrderBy(k => k.Id)), minZone: 3);
    }

#if EF10 || EF11
    [Theory]
    [MemberData(nameof(Modes))]
    public void Named_query_filters_are_applied_unless_ignored(bool tracked)
    {
        AssertKids("3", MongoQueryProvider.NativeOnly, tracked, Filters.NamedFilters, db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Id)), minZone: 2);
        AssertKids("1 3", MongoQueryProvider.NativeOnly, tracked, Filters.NamedFilters,
            db => db.Owners.IgnoreQueryFilters(["zone"]).Include(o => o.Kids.OrderBy(k => k.Id)), minZone: 2);
        AssertKids("2:? 3:south", MongoQueryProvider.NativeOnly, tracked, Filters.NamedFilters,
            db => db.Owners.IgnoreQueryFilters(["active"]).Include(o => o.Kids.OrderBy(k => k.Id)).ThenInclude(k => k.Region), minZone: 2);
        AssertKids("1 2 3 4 5", MongoQueryProvider.NativeOnly, tracked, Filters.NamedFilters,
            db => db.Owners.IgnoreQueryFilters(["zone", "active"]).Include(o => o.Kids.OrderBy(k => k.Id)), minZone: 2);
    }
#endif

    [Theory]
    [MemberData(nameof(Modes))]
    public void Captured_value_is_read_on_every_execution(bool tracked)
    {
        using var db = new NavDbContext(database, SharedData(), MongoQueryProvider.NativeOnly);
        foreach (var (zone, expected) in new[] { (1, "1"), (2, "2"), (9, "3"), (7, "") })
        {
            db.ChangeTracker.Clear();
            Assert.Equal(expected, Describe(Kids(db.Owners.Include(o => o.Kids.Where(k => k.Region!.Zone == zone)), tracked)));
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Query_filter_of_the_referenced_type_is_applied(bool tracked)
    {
        // Region 2 is hidden, so kid 2 has none.
        AssertKids("2 3 4 5", MongoQueryProvider.NativeOnly, tracked, Filters.RegionActive,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Name != "north").OrderBy(k => k.Id)));
        AssertKids("2 4 5", MongoQueryProvider.NativeOnly, tracked, Filters.RegionActive,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region == null).OrderBy(k => k.Id)));
        AssertKids("3", MongoQueryProvider.NativeOnly, tracked, Filters.RegionActive | Filters.KidZone, db => db.Owners.Include(o => o.Kids), minZone: 2);
        AssertKids("1 3", MongoQueryProvider.NativeOnly, tracked, Filters.RegionCountry,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region != null).OrderBy(k => k.Id)));

        using var db = new NavDbContext(database, SharedData(), MongoQueryProvider.NativeOnly, Filters.RegionActive) { Active = false };
        Assert.Equal("2", Describe(Kids(db.Owners.Include(o => o.Kids.Where(k => k.Region != null)), tracked)));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ThenInclude_of_a_reference_with_a_query_filter_loads_only_what_it_lets_through(bool tracked)
    {
        AssertKids("1:north 2 3:south 4 5", MongoQueryProvider.NativeOnly, tracked, Filters.RegionActive,
            db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Id)).ThenInclude(k => k.Region));
        AssertKids("1:north 2 3:south 4 5", MongoQueryProvider.NativeOnly, tracked, Filters.RegionCountry,
            db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Id)).ThenInclude(k => k.Region));

        // An entity whose required reference is hidden is hidden too.
        AssertKids("1:north 3:south", MongoQueryProvider.NativeOnly, tracked, Filters.RegionActive | Filters.RequiredRegion,
            db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Id)).ThenInclude(k => k.Region));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ThenInclude_after_a_filter_that_reads_the_same_navigation(bool tracked)
    {
        AssertKids("2:? 3:south 4 5", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Zone != 1).OrderBy(k => k.Id)).ThenInclude(k => k.Region));
        AssertKids("2:? 3:south", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone,
            db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Id)).ThenInclude(k => k.Region), minZone: 2);
        AssertKids("3:south", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone | Filters.RegionActive,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Name != "north")).ThenInclude(k => k.Region), minZone: 1);

        // The filter's own join isn't an Include.
        AssertKids("2 3", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone, db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Id)), minZone: 2);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Filter_through_a_required_navigation_drops_what_has_none(bool tracked)
        => AssertKids("2 3", MongoQueryProvider.NativeOnly, tracked, Filters.RequiredRegion,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Zone != 1).OrderBy(k => k.Id)));

    [Theory]
    [MemberData(nameof(Modes))]
    public void Filter_runs_where_it_is_written_relative_to_ordering_and_paging(bool tracked)
    {
        // By age: 5 (1), 4 (3), 1 (5), 3 (7), 2 (9). The regions of 1 and 3 are active.
        AssertKids("1", MongoQueryProvider.NativeOnly, tracked, Filters.Plain, db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Active).OrderBy(k => k.Age).Take(1)));
        AssertKids("3 1", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.OrderByDescending(k => k.Age).Where(k => k.Region!.Active).Take(2)));
        AssertKids("4 3", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Zone != 1).OrderBy(k => k.Age).Skip(1).Take(2)));

        AssertKids("3", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.OrderByDescending(k => k.Age).Take(2).Where(k => k.Region!.Active)));
        AssertKids("1 3", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Age).Skip(1).Take(3).Where(k => k.Region!.Active)));

        AssertKids("2 3", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone, db => db.Owners.Include(o => o.Kids.OrderByDescending(k => k.Age).Take(2)), minZone: 1);
        AssertKids("3", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone, db => db.Owners.Include(o => o.Kids.OrderByDescending(k => k.Age).Take(2)), minZone: 3);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Filter_through_other_kinds_of_reference(bool tracked)
    {
        // A self-reference.
        AssertKids("1", MongoQueryProvider.NativeOnly, tracked, Filters.Plain, db => db.Owners.Include(o => o.Kids.Where(k => k.Mentor!.Age > 6)));
        AssertKids("4 5", MongoQueryProvider.NativeOnly, tracked, Filters.Plain, db => db.Owners.Include(o => o.Kids.Where(k => k.Mentor == null).OrderBy(k => k.Id)));

        // One whose foreign key is on the other side. Locker 2 is nobody's, not the locker of a kid with no mentor.
        AssertKids("1", MongoQueryProvider.NativeOnly, tracked, Filters.Plain, db => db.Owners.Include(o => o.Kids.Where(k => k.Locker!.Size > 1)));
        AssertKids("3 4 5", MongoQueryProvider.NativeOnly, tracked, Filters.Plain, db => db.Owners.Include(o => o.Kids.Where(k => k.Locker == null).OrderBy(k => k.Id)));
        AssertKids("2 3", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Mentor!.Locker!.Size > 1).OrderBy(k => k.Id)));

        // One of an owned type.
        AssertKids("1", MongoQueryProvider.NativeOnly, tracked, Filters.Plain, db => db.Owners.Include(o => o.Kids.Where(k => k.Badge!.Issuer!.Zone == 1)));

        // Through a self-reference to another type, with and without that type's query filter: region 2 is hidden, so mentor 2 has none.
        AssertKids("2 3", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Mentor!.Region!.Zone == 1).OrderBy(k => k.Id)));
        AssertKids("1 4 5", MongoQueryProvider.NativeOnly, tracked, Filters.RegionActive,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Mentor!.Region == null).OrderBy(k => k.Id)));

        // Two in one filter.
        AssertKids("1 2 3", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Active || k.Mentor!.Age == 5).OrderBy(k => k.Id)));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Several_filters_that_read_one_navigation_are_all_applied(bool tracked)
    {
        AssertKids("1", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Active).Where(k => k.Region!.Zone < 5)));
        AssertKids("3", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Active).OrderByDescending(k => k.Age).Take(1).Where(k => k.Region!.Zone > 5)));
        AssertKids("", MongoQueryProvider.NativeOnly, tracked, Filters.Plain,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Active).OrderBy(k => k.Age).Take(1).Where(k => k.Region!.Zone > 5)));
        AssertKids("2", MongoQueryProvider.NativeOnly, tracked, Filters.KidZone,
            db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Zone < 9)), minZone: 2);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ThenInclude_of_a_self_reference_applies_the_query_filter_to_it_too(bool tracked)
    {
        string Mentors(int minZone)
        {
            using var db = new NavDbContext(database, SharedData(), MongoQueryProvider.NativeOnly, Filters.KidZone) { MinZone = minZone };
            var kids = Kids(db.Owners.Include(o => o.Kids.OrderBy(k => k.Id)).ThenInclude(k => k.Mentor), tracked);
            return string.Join(" ", kids.Select(k => $"{k.Id}:{k.Mentor?.Id}"));
        }

        Assert.Equal("1:2 2:1 3:1", Mentors(minZone: 1));

        // Kid 1 mentors kids 2 and 3, and is hidden.
        Assert.Equal("2: 3:", Mentors(minZone: 2));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Filter_on_a_nested_collection_reads_a_navigation(bool tracked)
    {
        using var db = new NavDbContext(database, SharedData(), MongoQueryProvider.NativeOnly, Filters.RegionActive);
        var zone = 1;

        var kids = Kids(db.Owners.Include(o => o.Kids.Where(k => k.Age > 4).OrderBy(k => k.Id)).ThenInclude(k => k.Toys.Where(t => t.Maker!.Zone == zone)), tracked);
        Assert.Equal(["1:1", "2:3", "3:"], kids.Select(k => $"{k.Id}:{string.Join(" ", k.Toys.Select(t => t.Id))}"));

        db.ChangeTracker.Clear();
        kids = Kids(db.Owners.Include(o => o.Kids.Where(k => k.Age > 4).OrderBy(k => k.Id))
            .ThenInclude(k => k.Toys.Where(t => t.Maker!.Zone != zone).OrderBy(t => t.Id)).ThenInclude(t => t.Maker), tracked);
        Assert.Equal(["1:2-", "2:4-", "3:"],
            kids.Select(k => $"{k.Id}:{string.Join(" ", k.Toys.Select(t => t.Id + (t.Maker == null ? "-" : "+")))}"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Included_entities_keep_their_owned_types(bool tracked)
    {
        var suffix = Seed();
        using (var db = new NavDbContext(database, suffix, MongoQueryProvider.NativeOnly))
        {
            var kid = Kids(db.Owners.Include(o => o.Kids.Where(k => k.Region!.Zone == 2)), tracked).Single();
            Assert.Equal(2, kid.Badge!.Level);

            if (!tracked)
            {
                return;
            }

            kid.Age = 10;
            db.SaveChanges();
        }

        var stored = database.MongoDatabase.GetCollection<BsonDocument>("kids" + suffix).Find(new BsonDocument("_id", 2)).Single();
        Assert.Equal(10, stored["Age"].AsInt32);
        Assert.Equal(2, stored["Badge"]["Level"].AsInt32);
        Assert.Equal(2, stored["RegionId"].AsInt32);
        Assert.DoesNotContain(stored.Names, n => n.StartsWith("_lookup_", StringComparison.Ordinal));
    }

    [Fact]
    public void Filter_that_cannot_be_translated_is_refused()
    {
        void AssertRefused(Filters model, Func<NavDbContext, IQueryable<Owner>> query)
        {
            using var db = new NavDbContext(database, SharedData(), MongoQueryProvider.NativeOnly, model);
            string? returned = null;
            var exception = Record.Exception(() => returned = Describe(Kids(query(db), tracked: false)));
            Assert.True(exception is InvalidOperationException, $"Expected a refusal, but got {exception?.ToString() ?? returned}");
            Assert.Contains("could not be translated", exception!.Message);
        }

        AssertRefused(Filters.Plain, db => db.Owners.Include(o => o.Kids.Where(k => IsWanted(k.Region!.Zone))));
        AssertRefused(Filters.Plain, db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Active && IsWanted(k.Age))));
        AssertRefused(Filters.Plain, db => db.Owners.Include(o => o.Kids.OrderBy(k => k.Region!.Zone)));

        AssertRefused(Filters.Plain, db => db.Owners.Include(o => o.Kids.Where(k => k.Toys.Any(t => t.Maker!.Zone == 1))));

        // A ThenInclude that isn't translated: it must not get past the filter of what it loads.
        AssertRefused(Filters.RegionActive, db => db.Owners.Include(o => o.Kids).ThenInclude(k => k.Badge!.Issuer));
        AssertRefused(Filters.RegionActive, db => db.Owners.Include(o => o.Kids).ThenInclude(k => k.Region).ThenInclude(r => r!.Country));

        // The region's own query filter joined the country, inside the region's $lookup.
        AssertRefused(Filters.RegionCountry, db => db.Owners.Include(o => o.Kids.Where(k => k.Region!.Country!.Size == 5)));

    }

    private static bool IsWanted(int value) => value > 1;
}
