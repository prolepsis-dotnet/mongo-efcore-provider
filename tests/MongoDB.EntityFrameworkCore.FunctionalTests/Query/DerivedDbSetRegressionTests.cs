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
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Queries on a derived <c>DbSet</c> of a TPH hierarchy that stopped working, or answered wrongly, when the set became
/// <c>Set&lt;Animal&gt;().OfType&lt;Dog&gt;()</c>: #359, #368, #369 and #370.
/// </summary>
[XUnitCollection("QueryTests")]
public class DerivedDbSetRegressionTests(TemporaryDatabaseFixture database)
    : IClassFixture<TemporaryDatabaseFixture>
{
    public class Animal
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Dog : Animal
    {
        public int KennelId { get; set; }
        public int? OwnerId { get; set; }
        public Owner? Owner { get; set; }
        public int? VetId { get; set; }
        public Owner? Vet { get; set; }
        public List<Toy> Toys { get; set; } = [];
        public List<Mark> Marks { get; set; } = [];
        public Mark? Tag { get; set; }
    }

    public class Puppy : Dog;

    // Stores KennelId under the same element name as Dog, so a query that loses the discriminator counts cats too.
    public class Cat : Animal
    {
        public int KennelId { get; set; }
    }

    public class Mark
    {
        public int V { get; set; }
    }

    public class Home
    {
        public int Id { get; set; }
    }

    public class Owner
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int? HomeId { get; set; }
        public Home? Home { get; set; }
    }

    public class Kennel
    {
        public int Id { get; set; }
        public List<Dog> Dogs { get; set; } = [];
    }

    public class Toy
    {
        public int Id { get; set; }
        public int DogId { get; set; }
    }

    private class AnimalContext(DbContextOptions options, string prefix) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Animal>().ToCollection(prefix + "animals");
            modelBuilder.Entity<Dog>().OwnsMany(d => d.Marks);
            modelBuilder.Entity<Dog>().OwnsOne(d => d.Tag);
            modelBuilder.Entity<Puppy>();
            modelBuilder.Entity<Cat>();
            modelBuilder.Entity<Owner>().ToCollection(prefix + "owners");
            modelBuilder.Entity<Home>().ToCollection(prefix + "homes");
            modelBuilder.Entity<Kennel>().ToCollection(prefix + "kennels");
            modelBuilder.Entity<Toy>().ToCollection(prefix + "toys");
        }
    }

    // Two dogs, one of them a puppy, and a cat in kennel 1; only a cat in kennel 2.
    private Func<AnimalContext> Seed(MongoQueryProvider? queryProvider = null)
    {
        var prefix = "d" + Guid.NewGuid().ToString("N")[..8] + "_";
        var builder = new DbContextOptionsBuilder<AnimalContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        if (queryProvider is { } provider)
        {
            new MongoDbContextOptionsBuilder(builder).UseQueryProvider(provider);
        }

        var options = builder.Options;
        using (var db = new AnimalContext(options, prefix))
        {
            db.AddRange(
                new Home { Id = 5 },
                new Owner { Id = 1, Name = "OWNER", HomeId = 5 },
                new Owner { Id = 3, Name = "VET" },
                new Kennel { Id = 1 },
                new Kennel { Id = 2 },
                new Dog { Id = 2, Name = "rex", KennelId = 1, OwnerId = 1, VetId = 3, Marks = [new() { V = 1 }], Tag = new() { V = 2 } },
                new Puppy { Id = 4, Name = "pip", KennelId = 1, OwnerId = 3 },
                new Cat { Id = 1, Name = "tom", KennelId = 1 },
                new Cat { Id = 3, Name = "sox", KennelId = 2 },
                new Toy { Id = 10, DogId = 2 },
                new Toy { Id = 11, DogId = 2 });
            db.SaveChanges();
        }

        return () => new AnimalContext(options, prefix);
    }

    // #359. Pinned to a provider with a fallback: the navigation these become, k.Dogs, is not translated natively yet.
    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void Count_of_a_correlated_derived_set_is_translated(MongoQueryProvider queryProvider)
    {
        using var db = Seed(queryProvider)();

        var counts = db.Set<Kennel>()
            .OrderBy(k => k.Id)
            .Select(k => new { k.Id, Dogs = db.Set<Dog>().Where(d => d.KennelId == k.Id).Count() })
            .ToList();

        Assert.Equal([2, 0], counts.Select(c => c.Dogs));
    }

    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void GroupJoin_count_over_a_derived_set_is_translated(MongoQueryProvider queryProvider)
    {
        using var db = Seed(queryProvider)();

        var counts = db.Set<Kennel>()
            .GroupJoin(db.Set<Dog>(), k => k.Id, d => d.KennelId, (k, dogs) => new { k.Id, Dogs = dogs.Count() })
            .ToList();

        Assert.Equal([2, 0], counts.OrderBy(c => c.Id).Select(c => c.Dogs));
    }

    // Not under DriverLinq, which can't run a SelectMany over a correlated set, derived or not.
    [Fact]
    public void SelectMany_over_a_correlated_derived_set_is_translated()
    {
        using var db = Seed()();

        var pairs = db.Set<Kennel>()
            .SelectMany(k => db.Set<Dog>().Where(d => d.KennelId == k.Id), (k, d) => new { Kennel = k.Id, Dog = d.Id })
            .ToList();

        Assert.Equal([(1, 2), (1, 4)], pairs.Select(p => (p.Kennel, p.Dog)).Order());
    }

    // #368: the joined entity's Id and Name were returned as the dog's own.
    [Fact]
    public void Projection_beside_a_reference_reads_the_dog_own_values()
    {
        using var db = Seed()();

        var rows = db.Set<Dog>().Select(d => new { d.Id, d.Name, d.Owner }).ToList();

        Assert.Equal(
            [(2, "rex", "OWNER"), (4, "pip", "VET")],
            rows.OrderBy(r => r.Id).Select(r => (r.Id, r.Name, r.Owner!.Name)));
    }

    // #369: the reference Include emptied the collection one.
    [Fact]
    public void Reference_and_collection_includes_both_load()
    {
        using var db = Seed()();

        var dog = db.Set<Dog>().Include(d => d.Owner).Include(d => d.Toys).Single(d => d.Id == 2);

        Assert.Equal("OWNER", dog.Owner!.Name);
        Assert.Equal([10, 11], dog.Toys.Select(t => t.Id).Order());
    }

    [Fact]
    public void Two_reference_includes_both_load()
    {
        using var db = Seed()();

        var dog = db.Set<Dog>().Include(d => d.Owner).Include(d => d.Vet).Single(d => d.Id == 2);

        Assert.Equal(("OWNER", "VET"), (dog.Owner!.Name, dog.Vet!.Name));
    }

    [Fact]
    public void ThenInclude_off_a_reference_loads()
    {
        using var db = Seed()();

        var dog = db.Set<Dog>().Include(d => d.Owner).ThenInclude(o => o!.Home).Single(d => d.Id == 2);

        Assert.Equal(5, dog.Owner!.Home!.Id);
    }

    // #370: a tracking query could not count an owned collection declared on the derived type.
    [Fact]
    public void Count_of_an_owned_collection_of_the_derived_type()
    {
        using var db = Seed()();

        Assert.Equal([0, 1], db.Set<Dog>().Select(d => d.Marks.Count).ToList().Order());
    }

    [Fact]
    public void Any_of_an_owned_collection_of_the_derived_type()
    {
        var createContext = Seed();

        using var db = createContext();
        Assert.Equal([false, true], db.Set<Dog>().AsNoTracking().Select(d => d.Marks.Any()).ToList().Order());
        Assert.Equal(
            [(2, true), (4, false)],
            db.Set<Animal>().OfType<Dog>().AsNoTracking()
                .Select(d => new { d.Id, Any = d.Marks.Any() })
                .ToList().OrderBy(r => r.Id).Select(r => (r.Id, r.Any)));
        Assert.Equal([false], db.Set<Puppy>().AsNoTracking().Select(d => d.Marks.Any()).ToList());
    }

    // #269, the same cause as the Any above: a value computed on the server from what only the derived type owns.
    [Fact]
    public void Null_test_of_an_owned_reference_of_the_derived_type()
    {
        using var db = Seed()();

        Assert.Equal(
            [false, true],
            db.Set<Animal>().AsNoTracking().OfType<Dog>().OrderBy(d => d.Id).Select(d => d.Tag == null).ToList());
        Assert.Equal([false, true], db.Set<Dog>().AsNoTracking().OrderBy(d => d.Id).Select(d => d.Tag == null).ToList());
    }
}
