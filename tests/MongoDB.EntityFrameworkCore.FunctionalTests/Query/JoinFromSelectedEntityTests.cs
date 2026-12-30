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

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// What follows an entity that was selected from a join: another join, an <c>Include</c>, <c>OfType</c> or <c>Distinct</c>. The animals are joined to
/// their mothers, so a query that reads the row's own document in place of the joined one finds an animal there too.
/// </summary>
public class JoinFromSelectedEntityTests(JoinFromSelectedEntityTests.Fixture fixture) : IClassFixture<JoinFromSelectedEntityTests.Fixture>
{
    public enum Outcome
    {
        /// <summary>Right in both modes.</summary>
        Translated,

        /// <summary>Right in <c>Native</c>, through the driver, and refused in <c>NativeOnly</c>.</summary>
        FallsBack,

        /// <summary>Refused in both modes.</summary>
        Refused
    }

    private const Outcome Translated = Outcome.Translated;
    private const Outcome FallsBack = Outcome.FallsBack;
    private const Outcome Refused = Outcome.Refused;

    private static readonly Dictionary<string, (Outcome Outcome, Func<Source, object?> Query)> Queries = new()
    {
        ["mothers paged OfType, own and ref"] = (Refused, s => Mothers(s).Take(9).OfType<Dog>().Select(d => new { d.Name, K = d.Kennel.Name }).ToList()),
        ["mothers paged OfType, ref"] = (Refused, s => Mothers(s).Take(9).OfType<Dog>().Select(d => d.Kennel.Name).ToList()),
        ["mothers paged OfType, own"] = (Refused, s => Mothers(s).Take(9).OfType<Dog>().Select(d => d.Name).ToList()),
        ["mothers paged OfType, rows"] = (Refused, s => Mothers(s).Take(9).OfType<Dog>().ToList().Select(d => d.Name)),
        ["mothers paged OfType, Count"] = (Refused, s => Mothers(s).Take(9).OfType<Dog>().Count()),
        ["mothers paged Distinct, own and ref"] = (FallsBack, s => Mothers(s).Take(9).Distinct().Select(d => new { d.Name, K = d.Home.Name }).ToList()),
        ["mothers paged Distinct, rows"] = (FallsBack, s => Mothers(s).Take(9).Distinct().ToList().Select(d => d.Name)),
        ["mothers paged, rows"] = (FallsBack, s => Mothers(s).Take(9).ToList().Select(d => d.Name)),
        ["mothers paged, own"] = (Translated, s => Mothers(s).Take(9).Select(d => d.Name).ToList()),
        ["mothers paged, own and ref"] = (Translated, s => Mothers(s).Take(9).Select(d => new { d.Name, K = d.Home.Name }).ToList()),
        ["mothers OfType"] = (Refused, s => Mothers(s).OfType<Dog>().Select(d => new { d.Name, K = d.Kennel.Name }).ToList()),
        ["mothers of one join, paged, OfType"] = (Refused, s => MothersOfOneJoin(s).Take(9).OfType<Dog>().Select(d => new { d.Name, K = d.Kennel.Name }).ToList()),
        ["mothers of one join, paged, Distinct"] = (FallsBack, s => MothersOfOneJoin(s).Take(9).Distinct().Select(d => new { d.Name, K = d.Home.Name }).ToList()),
        ["sorted Include"] = (Translated, s => Joined(s).OfType<Dog>().OrderBy(d => d.Name).Include(d => d.Kennel).ToList().Select(WithKennel)),
        ["filtered Include"] = (Translated, s => Joined(s).OfType<Dog>().Where(d => d.Id > 2).Include(d => d.Kennel).ToList().Select(WithKennel)),
        ["Include"] = (Translated, s => Joined(s).OfType<Dog>().Include(d => d.Kennel).ToList().Select(WithKennel)),
        ["Include, sorted"] = (Translated, s => Joined(s).OfType<Dog>().Include(d => d.Kennel).OrderBy(d => d.Name).ToList().Select(WithKennel)),
        ["Include, First"] = (Translated, s => new[] { Joined(s).OfType<Dog>().Include(d => d.Kennel).OrderByDescending(d => d.Id).First() }.Select(WithKennel)),
        ["Include, paged"] = (Translated, s => Joined(s).OfType<Dog>().Include(d => d.Kennel).OrderBy(d => d.Id).Take(2).ToList().Select(WithKennel)),
        ["distinct Include"] = (FallsBack, s => s.Animals.Where(a => a.Clinic.Name == "c5").Distinct().Include(a => a.Home).ToList().Select(WithHome)),
        ["distinct ref"] = (FallsBack, s => s.Animals.Where(a => a.Clinic.Name == "c5").Distinct().Select(a => a.Home.Name).ToList()),
        ["sorted ref"] = (Translated, s => Joined(s).OfType<Dog>().OrderBy(d => d.Name).Select(d => d.Kennel.Name).ToList()),
        ["sorted whole ref"] = (Translated, s => Joined(s).OfType<Dog>().OrderBy(d => d.Name).Select(d => d.Kennel).ToList().Select(k => k.Name)),
        ["sorted own and ref"] = (Translated, s => Joined(s).OfType<Dog>().OrderBy(d => d.Name).Select(d => new { d, d.Kennel }).ToList().Select(x => WithKennel(x.d))),
        // The OfType stays after a join whose source has a join of its own: between the two it would be refused.
        ["filter on a ref, Count"] = (Translated, s => ByHome(s).OfType<Dog>().Count()),
        ["filter on a ref, All"] = (Translated, s => ByHome(s).OfType<Dog>().All(d => d.Id > 2)),
        ["filter on a ref, Include"] = (Translated, s => ByHome(s).OfType<Dog>().Include(d => d.Kennel).ToList().Select(WithKennel)),
        ["filter on a ref by EF.Property, Count"] = (Translated, s => s.Animals.Where(a => (s.InMemory ? a.Home.Name : EF.Property<Kennel>(a, "Home").Name) != "k2")
            .Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().Count()),
        ["sort by a ref and paged, Count"] = (Translated, s => s.Animals.OrderBy(a => a.Home.Name).ThenBy(a => a.Id).Take(3)
            .Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().Count()),
        ["paged between joins, Count"] = (Translated, s => Joined(s).OrderBy(a => a.Id).Take(3)
            .Join(s.Animals, a => a.Id, b => b.MotherId, (a, b) => a).OfType<Dog>().Count()),
        ["pair of a join, Count"] = (Translated, s => (from a in s.Animals join c in s.Clinics on a.ClinicId equals c.Id where c.Name == "c5" select a)
            .Join(s.Animals, a => a.Id, b => b.MotherId, (a, b) => a).OfType<Dog>().Count()),
        ["filter on a ref after the join"] = (Translated, s => Joined(s).Where(a => a.Home.Name != "k2").OfType<Dog>().OrderBy(d => d.Name).ToList().Select(d => d.Name)),
        ["Union refs"] = (Translated, s => s.Clinics.Select(a => a.Name).Union(Joined(s).OfType<Dog>().Select(d => d.Kennel.Name)).ToList()),
    };

    public static IEnumerable<object[]> Cases
        => from query in Queries.Keys
           from mode in new[] { MongoQueryProvider.Native, MongoQueryProvider.NativeOnly }
           select new object[] { query, mode };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Gives_what_LINQ_to_objects_gives_or_is_refused(string name, MongoQueryProvider mode)
    {
        var (outcome, query) = Queries[name];
        using var db = fixture.Create(mode);
        Source source = new(db.Set<Animal>(), db.Set<Clinic>(), InMemory: false);
        if (outcome == Refused || outcome == FallsBack && mode == MongoQueryProvider.NativeOnly)
        {
            var message = Assert.ThrowsAny<InvalidOperationException>(() => Text(query(source))).Message;
            Assert.Contains("could not be translated", message);
        }
        else
        {
            Assert.Equal(Text(query(Fixture.Objects)), Text(query(source)));
        }
    }

    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Reads_the_type_after_a_join_from_an_entity_whose_filter_reads_a_reference(MongoQueryProvider mode)
    {
        using var db = fixture.Create<FilteredDb>(mode, options => new FilteredDb(options));

        Assert.Equal(2, db.Set<Animal>().Join(db.Set<Clinic>(), a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().Count());
    }

    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Compares_the_entity_beside_a_condition_on_a_reference(MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        Animal bo = new Dog { Id = 4 };

        var ids = db.Set<Animal>().Join(db.Set<Clinic>(), a => a.ClinicId, c => c.Id, (a, c) => a)
            .Where(a => a == bo || a.Home.Name == "k3").OfType<Dog>().ToList().Select(d => d.Id);

        Assert.Equal([4, 5], ids.Order());
    }

    // An owned type that is used twice has no single entity type for its CLR type.
    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Reads_the_type_after_a_join_from_a_filter_on_an_owned_type_that_is_used_twice(MongoQueryProvider mode)
    {
        using var db = fixture.Create<OwnedTwiceDb>(mode, options => new OwnedTwiceDb(options));

        Assert.Equal(0, db.Set<Kid>().Where(k => k.First.City == "x").Join(db.Set<Clinic>(), k => k.ClinicId, c => c.Id, (k, c) => k)
            .OfType<BigKid>().Count(k => k.Size > 1));
    }

    private static IQueryable<Animal> Joined(Source s)
        => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a);

    private static IQueryable<Animal> ByHome(Source s)
        => s.Animals.Where(a => a.Home.Name != "k2").Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a);

    private static IQueryable<Animal> Mothers(Source s)
        => Joined(s).Join(s.Animals, a => a.MotherId, m => m.Id, (a, m) => m);

    private static IQueryable<Animal> MothersOfOneJoin(Source s)
        => s.Animals.Join(s.Animals, a => a.MotherId, m => m.Id, (a, m) => m);

    private static string WithKennel(Dog dog)
        => dog.Id + dog.Name + dog.Kennel.Name;

    private static string WithHome(Animal animal)
        => animal.Id + animal.Name + animal.Home.Name;

    private static string Text(object? value)
        => value is IEnumerable rows and not string
            ? string.Join(",", rows.Cast<object?>().Select(x => x?.ToString() ?? "null").Order())
            : value?.ToString() ?? "null";

    public record Source(IQueryable<Animal> Animals, IQueryable<Clinic> Clinics, bool InMemory = true);

    public class Clinic
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Kennel
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public abstract class Animal
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int ClinicId { get; set; }
        public Clinic Clinic { get; set; } = null!;
        public int MotherId { get; set; }
        public int HomeId { get; set; }
        public Kennel Home { get; set; } = null!;
    }

    public class Dog : Animal
    {
        public int KennelId { get; set; }
        public Kennel Kennel { get; set; } = null!;
    }

    public class Cat : Animal;

    public class Db(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Clinic>().Property(e => e.Id).ValueGeneratedNever();
            b.Entity<Kennel>().Property(e => e.Id).ValueGeneratedNever();
            b.Entity<Animal>().Property(e => e.Id).ValueGeneratedNever();
            b.Entity<Animal>().HasDiscriminator<string>("_t").HasValue<Dog>("Dog").HasValue<Cat>("Cat");
            b.Entity<Animal>().HasOne(a => a.Clinic).WithMany().HasForeignKey(a => a.ClinicId).IsRequired();
            b.Entity<Animal>().HasOne(a => a.Home).WithMany().HasForeignKey(a => a.HomeId).IsRequired();
            b.Entity<Dog>().HasOne(a => a.Kennel).WithMany().HasForeignKey(a => a.KennelId).IsRequired();
        }
    }

    public class Place
    {
        public string City { get; set; } = "";
    }

    public class Kid
    {
        public int Id { get; set; }
        public int ClinicId { get; set; }
        public Place First { get; set; } = null!;
        public Place Second { get; set; } = null!;
    }

    public class BigKid : Kid
    {
        public int Size { get; set; }
    }

    public class OwnedTwiceDb(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Clinic>();
            b.Entity<Kid>().OwnsOne(k => k.First);
            b.Entity<Kid>().OwnsOne(k => k.Second);
            b.Entity<BigKid>();
        }
    }

    public class FilteredDb(DbContextOptions options) : Db(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            base.OnModelCreating(b);
#if EF10 || EF11
            b.Entity<Animal>().HasQueryFilter("home", a => a.Home.Name != "k2");
#else
            b.Entity<Animal>().HasQueryFilter(a => a.Home.Name != "k2");
#endif
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static Source Objects
        {
            get
            {
                Clinic[] c = [new() { Id = 5, Name = "c5" }, new() { Id = 6, Name = "c6" }];
                Kennel[] k = [new() { Id = 1, Name = "k1" }, new() { Id = 2, Name = "k2" }, new() { Id = 3, Name = "k3" }];
                Animal[] a =
                [
                    new Cat { Id = 1, Name = "Tom", ClinicId = 5, MotherId = 4, HomeId = 1 },
                    new Dog { Id = 2, Name = "Rex", ClinicId = 5, MotherId = 5, HomeId = 2, KennelId = 1 },
                    new Cat { Id = 3, Name = "Kit", ClinicId = 6, MotherId = 4, HomeId = 3 },
                    new Dog { Id = 4, Name = "Bo", ClinicId = 6, MotherId = 1, HomeId = 1, KennelId = 2 },
                    new Dog { Id = 5, Name = "Ada", ClinicId = 5, MotherId = 4, HomeId = 3, KennelId = 3 }
                ];
                foreach (var x in a)
                {
                    x.Clinic = c.Single(y => y.Id == x.ClinicId);
                    x.Home = k.Single(y => y.Id == x.HomeId);
                    if (x is Dog d)
                    {
                        d.Kennel = k.Single(y => y.Id == d.KennelId);
                    }
                }
                return new(a.AsQueryable(), c.AsQueryable());
            }
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create(MongoQueryProvider.NativeOnly);
            db.AddRange(Objects.Animals.ToList());
            await db.SaveChangesAsync();
        }

        public Db Create(MongoQueryProvider mode)
            => Create<Db>(mode, options => new Db(options));

        public TContext Create<TContext>(MongoQueryProvider mode, Func<DbContextOptions<TContext>, TContext> create) where TContext : DbContext
            => create(new DbContextOptionsBuilder<TContext>().UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
