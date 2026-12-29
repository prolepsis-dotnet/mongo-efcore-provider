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
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary><c>GroupBy</c> over the rows of a derived type reads the members that the type itself declares (#511). LINQ to objects gives the expected rows.</summary>
public class GroupByDerivedMembersTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Dog>, object>> Queries = new()
    {
        ["key"] = q => q.GroupBy(a => a.Bark).Select(g => new { g.Key, N = g.Count() }),
        ["key, enum text"] = q => q.GroupBy(a => a.Breed).Select(g => new { g.Key, N = g.Count() }),
        ["key, nullable"] = q => q.GroupBy(a => a.Weight).Select(g => new { g.Key, N = g.Count() }),
        ["sum"] = q => q.GroupBy(a => a.Name).Select(g => new { g.Key, N = g.Sum(x => x.Bark) }),
        ["max nullable"] = q => q.GroupBy(a => a.Name).Select(g => new { g.Key, N = g.Max(x => x.Weight), A = g.Average(x => x.Bark) }),
        ["filtered count"] = q => q.GroupBy(a => a.Name).Select(g => new { g.Key, N = g.Count(x => x.Bark > 1) }),
        ["list"] = q => q.GroupBy(a => a.Name).Select(g => new { g.Key, N = g.OrderBy(x => x.Id).Select(x => x.Bark).ToList() }).AsEnumerable().Select(r => r.Key + string.Join(",", r.N)),
        ["composite"] = q => q.GroupBy(a => new { a.Bark, a.Name }).Select(g => new { g.Key.Bark, g.Key.Name, N = g.Count() }),
        ["computed"] = q => q.GroupBy(a => a.Bark % 2 == 0).Select(g => new { g.Key, N = g.Count() }),
        ["owned member"] = q => q.GroupBy(a => a.Collar.W).Select(g => new { g.Key, N = g.Count() }),
        ["owned object"] = q => q.GroupBy(a => a.Collar).Select(g => new { g.Key.W, N = g.Count() }),
        ["owned member, max"] = q => q.GroupBy(a => a.Name).Select(g => new { g.Key, N = g.Max(x => x.Collar.W) }),
        ["array count"] = q => q.GroupBy(a => a.Tags.Count).Select(g => new { g.Key, N = g.Count() }),
        ["owned list, sum of counts"] = q => q.GroupBy(a => a.Name).Select(g => new { g.Key, N = g.Sum(x => x.Toys.Count(t => t.Price > 1)) }),
        ["reference key"] = q => q.GroupBy(a => a.Kennel.Name).Select(g => new { g.Key, N = g.Sum(x => x.Bark) }),
        ["foreign key"] = q => q.GroupBy(a => a.KennelId).Select(g => new { g.Key, N = g.Count() }),
        ["select first"] = q => q.Select(a => new { a.Bark, a.Id }).GroupBy(r => r.Bark).Select(g => new { g.Key, N = g.Sum(r => r.Id) }),
        ["where first"] = q => q.Where(a => a.Bark > 0).GroupBy(a => a.Bark).Select(g => new { g.Key, N = g.Count() }),
        ["page first"] = q => q.OrderBy(a => a.Bark).ThenBy(a => a.Id).Take(2).GroupBy(a => a.Bark).Select(g => new { g.Key, N = g.Count() }),
        ["having"] = q => q.GroupBy(a => a.Name).Where(g => g.Sum(x => x.Bark) > 1).OrderBy(g => g.Max(x => x.Bark)).Select(g => g.Key),
        ["first member"] = q => q.GroupBy(a => a.Name).Select(g => g.OrderBy(x => x.Bark).Select(x => x.Bark).First()),
        ["element selector"] = q => q.GroupBy(a => a.Name, a => a.Bark).Select(g => new { g.Key, N = g.Sum() }),
        ["result selector"] = q => q.GroupBy(a => a.Bark, (b, g) => new { b, N = g.Count() }),
        ["groups any"] = q => q.GroupBy(a => a.Bark).Any(g => g.Count() > 1),
        ["groups count"] = q => q.GroupBy(a => a.Bark).Count(),
        ["then OfType puppy"] = q => q.OfType<Puppy>().GroupBy(a => a.Age).Select(g => new { g.Key, N = g.Sum(x => x.Bark) }),
        ["group after distinct"] = q => q.Select(a => new { a.Bark, a.Name }).Distinct().GroupBy(r => r.Bark).Select(g => new { g.Key, N = g.Count() }),
        ["concat entity, group"] = q => q.Concat(q).GroupBy(a => a.Bark).Select(g => new { g.Key, N = g.Count() })
    };

    public static TheoryData<string, bool> Cases
    {
        get
        {
            var cases = new TheoryData<string, bool>();
            foreach (var name in Queries.Keys)
            {
                cases.Add(name, true);
                cases.Add(name, false);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Reads_the_members_of_the_derived_type(string name, bool ofType)
    {
        using var db = Create();
        var dogs = db.Set<Dog>().Include(d => d.Kennel).AsNoTracking().ToList();
        Assert.Equal(3, dogs.Count);

        Assert.Equal(Show(Queries[name](dogs.AsQueryable())), Show(Queries[name]((ofType ? db.Animals.OfType<Dog>() : db.Set<Dog>()).AsNoTracking())));
    }

    private static string Show(object result)
        => result is System.Collections.IEnumerable rows and not string
            ? string.Join(" ", rows.Cast<object>().Select(r => r.ToString()).Order())
            : result.ToString()!;

    private Db Create([CallerMemberName] string name = "")
    {
        name += Guid.NewGuid().ToString("N");
        using (var db = new Db(database, name))
        {
            Kennel first = new() { Id = 1, Name = "k1" }, second = new() { Id = 2, Name = "k2" };
            db.AddRange(
                new Dog { Id = 1, Name = "a", Bark = 1, Collar = new() { W = 3 }, Kennel = first, Tags = ["x", "y"], Toys = [new() { Price = 1 }, new() { Price = 2 }] },
                new Dog { Id = 2, Name = "b", Bark = 1, Collar = new() { W = 3 }, Kennel = first, Weight = 4, Tags = ["x"], Toys = [new() { Price = 3 }] },
                new Puppy { Id = 3, Name = "b", Bark = 2, Collar = new() { W = 4 }, Kennel = second, Breed = Breed.Lab, Weight = 5, Age = 7 },
                new Cat { Id = 4, Name = "b", Bark = 9, Collar = new() { W = 9 } });
            db.SaveChanges();
        }

        return new Db(database, name);
    }

    public enum Breed { Pug, Lab }

    public abstract class Animal
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    // The members of the same names are stored in other elements.
    public class Cat : Animal
    {
        public int Bark { get; set; }
        public Collar Collar { get; set; } = null!;
    }

    public class Dog : Animal
    {
        public int Bark { get; set; }
        public int? Weight { get; set; }
        public Breed Breed { get; set; }
        public Collar Collar { get; set; } = null!;
        public List<string> Tags { get; set; } = [];
        public List<Toy> Toys { get; set; } = [];
        public int KennelId { get; set; }
        public Kennel Kennel { get; set; } = null!;
    }

    public class Puppy : Dog
    {
        public int Age { get; set; }
    }

    public class Kennel
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Collar
    {
        public int W { get; set; }

        public override bool Equals(object? obj) => obj is Collar other && other.W == W;
        public override int GetHashCode() => W;
    }

    public class Toy
    {
        public int Price { get; set; }
    }

    private sealed class Db(TemporaryDatabaseFixture fixture, string collection) : DbContext
    {
        public DbSet<Animal> Animals { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Animal>(b =>
            {
                b.ToCollection(collection);
                b.Property(a => a.Id).ValueGeneratedNever();
            });
            modelBuilder.Entity<Cat>(b =>
            {
                b.Property(c => c.Bark).HasElementName("catBark");
                b.OwnsOne(c => c.Collar, c => c.HasElementName("catCollar"));
            });
            modelBuilder.Entity<Dog>(b =>
            {
                b.Property(d => d.Bark).HasElementName("dogBark");
                b.Property(d => d.Breed).HasConversion<string>();
                b.OwnsOne(d => d.Collar, c => c.HasElementName("dogCollar"));
                b.OwnsMany(d => d.Toys);
            });
            modelBuilder.Entity<Puppy>();
            modelBuilder.Entity<Kennel>(b =>
            {
                b.ToCollection(collection + "k");
                b.Property(k => k.Id).ValueGeneratedNever();
            });
        }
    }
}
