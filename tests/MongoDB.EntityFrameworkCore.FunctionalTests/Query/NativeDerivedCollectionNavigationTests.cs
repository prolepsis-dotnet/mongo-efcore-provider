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
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Queries that read a collection navigation to a derived type (#378). The cats have the same foreign key as the dogs, and extreme weights, so a
/// lookup that isn't narrowed to dogs, or is narrowed after a sort or a limit, gives a different answer.
/// </summary>
public class NativeDerivedCollectionNavigationTests(NativeDerivedCollectionNavigationTests.Fixture fixture)
    : IClassFixture<NativeDerivedCollectionNavigationTests.Fixture>
{
    public class Region
    {
        public string Id { get; set; } = "";
        public List<Kennel> Kennels { get; set; } = [];
    }

    public class Kennel
    {
        public string Id { get; set; } = "";
        public string? RegionId { get; set; }
        public int Limit { get; set; }
        public List<Dog> Dogs { get; set; } = [];
        public List<Cat> Cats { get; set; } = [];
    }

    public class Animal
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Weight { get; set; }
        public string? KennelId { get; set; }
    }

    public class Dog : Animal
    {
        public int Barks { get; set; }
        public List<Toy> Toys { get; set; } = [];
    }

    public class Puppy : Dog;

    public class Cat : Animal;

    public class Toy
    {
        public int Id { get; set; }
        public int DogId { get; set; }
        public string Label { get; set; } = "";
    }

    private sealed class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Region>(b =>
            {
                b.ToCollection("dcnRegions");
                b.HasMany(r => r.Kennels).WithOne().HasForeignKey(k => k.RegionId);
            });
            mb.Entity<Kennel>(b =>
            {
                b.ToCollection("dcnKennels");
                b.HasMany(k => k.Dogs).WithOne().HasForeignKey(d => d.KennelId);
                b.HasMany(k => k.Cats).WithOne().HasForeignKey(c => c.KennelId);
            });
            mb.Entity<Animal>().ToCollection("dcnAnimals");
            mb.Entity<Dog>().HasMany(d => d.Toys).WithOne().HasForeignKey(t => t.DogId);
            mb.Entity<Puppy>();
            mb.Entity<Cat>();
            mb.Entity<Toy>().ToCollection("dcnToys");
        }
    }

    // K1: the dogs Rex 10 and Zed 30, the puppy Pip 5, the cats Tom 100 and Kit 1. K2: the dog Fido 20. K3: only the cat Sly. K4: nothing.
    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = CreateContext(MongoQueryProvider.NativeOnly);
            db.AddRange(
                new Region { Id = "North" }, new Region { Id = "South" },
                new Kennel { Id = "K1", Limit = 2, RegionId = "South" }, new Kennel { Id = "K2", Limit = 1, RegionId = "North" },
                new Kennel { Id = "K3", Limit = 0, RegionId = "South" }, new Kennel { Id = "K4", Limit = 3 },
                new Dog { Id = 1, Name = "Rex", Weight = 10, KennelId = "K1", Barks = 7 },
                new Dog { Id = 2, Name = "Zed", Weight = 30, KennelId = "K1", Barks = 3 },
                new Puppy { Id = 3, Name = "Pip", Weight = 5, KennelId = "K1", Barks = 9 },
                new Cat { Id = 4, Name = "Tom", Weight = 100, KennelId = "K1" },
                new Cat { Id = 5, Name = "Kit", Weight = 1, KennelId = "K1" },
                new Dog { Id = 6, Name = "Fido", Weight = 20, KennelId = "K2", Barks = 1 },
                new Cat { Id = 7, Name = "Sly", Weight = 50, KennelId = "K3" },
                new Toy { Id = 1, DogId = 1, Label = "ball" }, new Toy { Id = 2, DogId = 1, Label = "rope" },
                new Toy { Id = 3, DogId = 6, Label = "bone" });
            await db.SaveChangesAsync();
        }

        internal DbContext CreateContext(MongoQueryProvider mode)
            => new Ctx(new DbContextOptionsBuilder<Ctx>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
    }

    private void AssertRows(Func<DbContext, IEnumerable<string>> query, params string[] expected)
        => NativeModeAssert.NativeAndExpected(
            mode =>
            {
                using var db = fixture.CreateContext(mode);
                return query(db).ToList();
            },
            expected.ToList());

    private static IQueryable<Kennel> Kennels(DbContext db) => db.Set<Kennel>().OrderBy(k => k.Id);

    private static string Join(IEnumerable<string> values) => string.Join(",", values);

    private static string Names(IEnumerable<Animal> animals) => Join(animals.OrderBy(a => a.Id).Select(a => a.Name + "/" + a.GetType().Name));

    [Fact]
    public void Projected_Count()
        => AssertRows(
            db => Kennels(db).Select(k => new { k.Id, N = k.Dogs.Count }).AsEnumerable().Select(r => $"{r.Id}:{r.N}"),
            "K1:3", "K2:1", "K3:0", "K4:0");

    [Fact]
    public void Projected_bare_Count()
        => AssertRows(db => Kennels(db).Select(k => k.Dogs.Count).AsEnumerable().Select(n => n.ToString()), "3", "1", "0", "0");

    [Fact]
    public void Projected_Count_of_two_sibling_types()
        => AssertRows(
            db => Kennels(db).Select(k => new { k.Id, D = k.Dogs.Count, C = k.Cats.Count }).AsEnumerable().Select(r => $"{r.Id}:{r.D}:{r.C}"),
            "K1:3:2", "K2:1:0", "K3:0:1", "K4:0:0");

    [Fact]
    public void Projected_filtered_Count()
        => AssertRows(
            db => Kennels(db).Select(k => new { k.Id, N = k.Dogs.Count(d => d.Weight > 5) }).AsEnumerable().Select(r => $"{r.Id}:{r.N}"),
            "K1:2", "K2:1", "K3:0", "K4:0");

    [Fact]
    public void Projected_Any()
        => AssertRows(
            db => Kennels(db).Select(k => new { k.Id, N = k.Dogs.Any() }).AsEnumerable().Select(r => $"{r.Id}:{r.N}"),
            "K1:True", "K2:True", "K3:False", "K4:False");

    [Fact]
    public void Projected_Sum_Min_and_Max()
        => AssertRows(
            db => Kennels(db)
                .Select(k => new
                {
                    k.Id,
                    S = k.Dogs.Sum(d => d.Weight),
                    Lo = k.Dogs.Min(d => (int?)d.Weight),
                    Hi = k.Dogs.Max(d => (int?)d.Weight),
                    B = k.Dogs.Sum(d => d.Barks)
                })
                .AsEnumerable().Select(r => $"{r.Id}:{r.S}:{r.Lo}:{r.Hi}:{r.B}"),
            "K1:45:5:30:19", "K2:20:20:20:1", "K3:0:::0", "K4:0:::0");

    [Fact]
    public void Projected_list_of_a_member()
        => AssertRows(
            db => Kennels(db).Select(k => new { k.Id, L = k.Dogs.Select(d => d.Id).ToList() }).AsEnumerable()
                .Select(r => $"{r.Id}:{Join(r.L.Order().Select(i => i.ToString()))}"),
            "K1:1,2,3", "K2:6", "K3:", "K4:");

    [Fact]
    public void Projected_ordered_and_limited_list_of_a_member()
        => AssertRows(
            db => Kennels(db)
                .Select(k => new { k.Id, L = k.Dogs.OrderByDescending(d => d.Weight).Take(2).Select(d => d.Name).ToList() })
                .AsEnumerable().Select(r => $"{r.Id}:{Join(r.L)}"),
            "K1:Zed,Rex", "K2:Fido", "K3:", "K4:");

    [Fact]
    public void Projected_filtered_and_ordered_list_of_a_member()
        => AssertRows(
            db => Kennels(db)
                .Select(k => new { k.Id, L = k.Dogs.Where(d => d.Weight < 30).OrderBy(d => d.Weight).Select(d => d.Name).ToList() })
                .AsEnumerable().Select(r => $"{r.Id}:{Join(r.L)}"),
            "K1:Pip,Rex", "K2:Fido", "K3:", "K4:");

    [Fact]
    public void Projected_list_of_entities()
        => AssertRows(
            db => Kennels(db).Select(k => new { k.Id, L = k.Dogs.ToList() }).AsEnumerable().Select(r => $"{r.Id}:{Names(r.L)}"),
            "K1:Rex/Dog,Zed/Dog,Pip/Puppy", "K2:Fido/Dog", "K3:", "K4:");

    [Fact]
    public void Projected_first_member()
        => AssertRows(
            db => Kennels(db)
                .Select(k => new
                {
                    k.Id,
                    Heavy = k.Dogs.OrderByDescending(d => d.Weight).Select(d => d.Name).FirstOrDefault(),
                    Light = k.Cats.OrderBy(d => d.Weight).FirstOrDefault()!.Name
                })
                .AsEnumerable().Select(r => $"{r.Id}:{r.Heavy}:{r.Light}"),
            "K1:Zed:Kit", "K2:Fido:", "K3::Sly", "K4::");

    [Fact]
    public void Projected_first_member_of_a_value_type()
        => AssertRows(
            db => Kennels(db).Select(k => new { k.Id, W = k.Dogs.OrderBy(d => d.Weight).FirstOrDefault(d => d.Weight > 5)!.Weight }).AsEnumerable()
                .Select(r => $"{r.Id}:{r.W}"),
            "K1:10", "K2:20", "K3:0", "K4:0");

    [Fact]
    public void Where_first_member_by_a_computed_key()
        => AssertRows(
            db => Kennels(db).Where(k => k.Dogs.OrderBy(d => 0 - d.Weight).Select(d => d.Name).FirstOrDefault() == "Zed").AsEnumerable()
                .Select(k => k.Id),
            "K1");

    [Fact]
    public void OrderBy_first_member_by_a_key_that_reads_a_nested_collection()
        // The key of a kennel is the sum of the weights of its dogs: K1 45, K2 20 and K3 0, where all its animals would be 146, 20 and 50.
        => AssertRows(
            db => db.Set<Region>()
                .OrderBy(r => r.Kennels.OrderBy(k => k.Dogs.Sum(d => d.Weight)).Select(k => (int?)k.Limit).FirstOrDefault())
                .ThenBy(r => r.Id).AsEnumerable().Select(r => r.Id),
            "South", "North");

    [Fact]
    public void Where_Count()
    {
        AssertRows(db => Kennels(db).Where(k => k.Dogs.Count > 1).AsEnumerable().Select(k => k.Id), "K1");
        AssertRows(db => Kennels(db).Where(k => k.Dogs.Count == 0).AsEnumerable().Select(k => k.Id), "K3", "K4");
        AssertRows(db => Kennels(db).Where(k => k.Dogs.Count >= k.Limit).AsEnumerable().Select(k => k.Id), "K1", "K2", "K3");
    }

    [Fact]
    public void Where_Any()
    {
        AssertRows(db => Kennels(db).Where(k => k.Dogs.Any()).AsEnumerable().Select(k => k.Id), "K1", "K2");
        AssertRows(db => Kennels(db).Where(k => !k.Dogs.Any()).AsEnumerable().Select(k => k.Id), "K3", "K4");
        AssertRows(db => Kennels(db).Where(k => k.Dogs.Any(d => d.Weight >= 30)).AsEnumerable().Select(k => k.Id), "K1");
        AssertRows(db => Kennels(db).Where(k => k.Dogs.Any(d => d.Weight >= 50)).Select(k => k.Id).AsEnumerable().Append("end"), "end");
    }

    [Fact]
    public void Where_All()
        => AssertRows(db => Kennels(db).Where(k => k.Dogs.All(d => d.Weight < 25)).AsEnumerable().Select(k => k.Id), "K2", "K3", "K4");

    [Fact]
    public void Where_Max()
        => AssertRows(db => Kennels(db).Where(k => k.Dogs.Max(d => (int?)d.Weight) == 30).AsEnumerable().Select(k => k.Id), "K1");

    [Fact]
    public void Where_Sum_reads_a_parameter_per_execution()
    {
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = fixture.CreateContext(mode);
            NativeModeAssert.TwiceWithDifferentValues(
                v =>
                {
                    var least = (int)v!;
                    return Kennels(db).Where(k => k.Dogs.Where(d => d.Weight > least).Sum(d => d.Weight) > 10).AsEnumerable().Select(k => k.Id).ToList();
                },
                0, ["K1", "K2"], 20, ["K1"]);
        }
    }

    [Fact]
    public void OrderBy_Count()
        => AssertRows(
            db => db.Set<Kennel>().OrderByDescending(k => k.Dogs.Count).ThenByDescending(k => k.Id).AsEnumerable().Select(k => k.Id),
            "K1", "K2", "K4", "K3");

    [Fact]
    public void Explicit_subquery_over_the_derived_set()
        => AssertRows(
            db => Kennels(db)
                .Select(k => new
                {
                    k.Id,
                    N = db.Set<Dog>().Where(d => d.KennelId == k.Id).Count(),
                    S = db.Set<Dog>().Where(d => d.KennelId == k.Id).Sum(d => d.Weight),
                    F = db.Set<Dog>().Where(d => d.KennelId == k.Id).Where(d => d.Weight > 5).Count()
                })
                .AsEnumerable().Select(r => $"{r.Id}:{r.N}:{r.S}:{r.F}"),
            "K1:3:45:2", "K2:1:20:1", "K3:0:0:0", "K4:0:0:0");

    [Fact]
    public void Include_with_a_Count()
        => AssertRows(
            db => Kennels(db).Include(k => k.Dogs).Where(k => k.Dogs.Count > 1).AsNoTracking().AsEnumerable().Select(k => $"{k.Id}:{Names(k.Dogs)}"),
            "K1:Rex/Dog,Zed/Dog,Pip/Puppy");

    [Fact]
    public void Paged_Include_with_a_Count_that_must_not_read_the_page()
    {
        AssertRows(
            db => Kennels(db).Include(k => k.Dogs.OrderByDescending(d => d.Weight).Take(1)).Where(k => k.Dogs.Count == 3).AsNoTracking().AsEnumerable()
                .Select(k => $"{k.Id}:{Names(k.Dogs)}"),
            "K1:Zed/Dog");
        AssertRows(
            db => Kennels(db).Include(k => k.Dogs.OrderByDescending(d => d.Weight).Take(1)).OrderByDescending(k => k.Dogs.Count).Take(1).AsNoTracking()
                .Select(k => new { k, N = k.Dogs.Count }).AsEnumerable()
                .Select(r => $"{r.k.Id}:{r.N}:{Names(r.k.Dogs)}"),
            "K1:3:Zed/Dog");
    }

    [Fact]
    public void Filtered_Include_with_an_Any()
        => AssertRows(
            db => Kennels(db).Include(k => k.Dogs.Where(d => d.Weight > 10)).Where(k => k.Dogs.Any(d => d.Weight == 5)).AsNoTracking().AsEnumerable()
                .Select(k => $"{k.Id}:{Names(k.Dogs)}"),
            "K1:Zed/Dog");

    [Fact]
    public void Nested_Include_with_a_Count()
        => AssertRows(
            db => Kennels(db).Include(k => k.Dogs).ThenInclude(d => d.Toys).Where(k => k.Dogs.Count > 0).AsNoTracking().AsEnumerable()
                .Select(k => $"{k.Id}:{Join(k.Dogs.OrderBy(d => d.Id).Select(d => $"{d.Name}({Join(d.Toys.OrderBy(t => t.Id).Select(t => t.Label))})"))}"),
            "K1:Rex(ball,rope),Zed(),Pip()", "K2:Fido(bone)");

    [Fact]
    public void Projected_list_of_entities_with_an_Include()
        => AssertRows(
            db => Kennels(db).Select(k => new { k.Id, Dogs = k.Dogs.AsQueryable().Include(d => d.Toys).ToList() }).AsNoTracking().AsEnumerable()
                .Select(r => $"{r.Id}:{Join(r.Dogs.OrderBy(d => d.Id).Select(d => $"{d.Name}({Join(d.Toys.OrderBy(t => t.Id).Select(t => t.Label))})"))}"),
            "K1:Rex(ball,rope),Zed(),Pip()", "K2:Fido(bone)", "K3:", "K4:");

    [Fact]
    public void Paged_Include_beside_the_whole_collection()
        => AssertRows(
            db => Kennels(db).Include(k => k.Dogs.OrderByDescending(d => d.Weight).Take(1)).Where(k => k.Id == "K1")
                .Select(k => new { L = k.Dogs.AsQueryable().Include(d => d.Toys).ToList(), S = k.Dogs.Sum(d => d.Weight), k }).AsNoTracking().AsEnumerable()
                .Select(r => $"{Names(r.L)}:{r.L.Sum(d => d.Toys.Count)}:{r.S}:{Names(r.k.Dogs)}"),
            "Rex/Dog,Zed/Dog,Pip/Puppy:2:45:Zed/Dog");

    [Fact]
    public void Include_with_a_join_onto_the_same_type()
        => AssertRows(
            db => db.Set<Kennel>().Include(k => k.Dogs).Join(db.Set<Dog>(), k => k.Id, d => d.KennelId, (k, d) => new { k, d }).AsNoTracking()
                .AsEnumerable().OrderBy(r => r.d.Id).Select(r => $"{r.d.Name}:{Names(r.k.Dogs)}"),
            "Rex:Rex/Dog,Zed/Dog,Pip/Puppy", "Zed:Rex/Dog,Zed/Dog,Pip/Puppy", "Pip:Rex/Dog,Zed/Dog,Pip/Puppy", "Fido:Fido/Dog");

    [Fact]
    public void Projected_list_of_entities_with_an_Include_over_a_join()
        => AssertRows(
            db => db.Set<Kennel>().Join(db.Set<Region>(), k => k.RegionId, r => r.Id, (k, r) => new { k, r })
                .Select(x => new { Region = x.r.Id, x.k.Id, L = x.k.Dogs.AsQueryable().Include(d => d.Toys).ToList() }).AsNoTracking()
                .AsEnumerable().OrderBy(r => r.Id).Select(r => $"{r.Region}:{r.Id}:{Names(r.L)}:{r.L.Sum(d => d.Toys.Count)}"),
            "South:K1:Rex/Dog,Zed/Dog,Pip/Puppy:2", "North:K2:Fido/Dog:1", "South:K3::0");

    public class Home
    {
        public string Id { get; set; } = "";
    }

    public class DogHome : Home
    {
        public List<Dog> Pets { get; set; } = [];
    }

    public class CatHome : Home
    {
        public List<Cat> Pets { get; set; } = [];
    }

    private sealed class HomeCtx(DbContextOptions<HomeCtx> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Home>().ToCollection("dcnHomes");
            mb.Entity<DogHome>().HasMany(h => h.Pets).WithOne().HasForeignKey(d => d.KennelId);
            mb.Entity<CatHome>().HasMany(h => h.Pets).WithOne().HasForeignKey(c => c.KennelId);
            mb.Entity<Animal>().ToCollection("dcnHomeAnimals");
            mb.Entity<Dog>().Ignore(d => d.Toys);
            mb.Entity<Cat>();
        }
    }

    [Fact]
    public void Counts_of_same_named_navigations_of_two_types_do_not_share_an_array()
    {
        HomeCtx Create(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder<HomeCtx>()
                .UseMongoDB(fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        using (var db = Create(MongoQueryProvider.NativeOnly))
        {
            db.AddRange(
                new DogHome { Id = "H1" }, new CatHome { Id = "H2" },
                new Dog { Id = 1, KennelId = "H1" }, new Dog { Id = 2, KennelId = "H1" }, new Cat { Id = 3, KennelId = "H2" });
            db.SaveChanges();
        }

        NativeModeAssert.NativeAndExpected(
            mode =>
            {
                using var db = Create(mode);
                return db.Set<Home>().OrderBy(h => h.Id)
                    .Select(h => new { h.Id, D = ((DogHome)h).Pets.Count, C = ((CatHome)h).Pets.Count })
                    .AsEnumerable().Select(r => $"{r.Id}:{r.D}:{r.C}").ToList();
            },
            ["H1:2:0", "H2:0:1"]);
    }
}
