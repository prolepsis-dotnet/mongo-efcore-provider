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

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A <c>GroupBy</c> that reads members which only the derived type of the rows declares. A sibling type stores another member under the same element name.
/// </summary>
public class GroupByDerivedMemberTests(GroupByDerivedMemberTests.Fixture fixture) : IClassFixture<GroupByDerivedMemberTests.Fixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Dog>, IEnumerable<object?>>> Queries = new()
    {
        ["Key"] = q => q.GroupBy(d => d.Bark).Select(g => new { g.Key, N = g.Count() }),
        ["Key_computed"] = q => q.GroupBy(d => d.Bark % 2).Select(g => new { g.Key, N = g.Count() }),
        ["Key_composite"] = q => q.GroupBy(d => new { d.Bark, d.Name }).Select(g => new { g.Key.Bark, g.Key.Name, N = g.Count() }),
        ["Key_converted"] = q => q.GroupBy(d => d.Size).Select(g => new { g.Key, N = g.Count() }),
        ["Key_of_a_shared_element"] = q => q.GroupBy(d => d.Mood).Select(g => new { g.Key, N = g.Count() }),
        ["Key_of_an_owned_object"] = q => q.GroupBy(d => d.Collar.Width).Select(g => new { g.Key, N = g.Count() }),
        ["Sum"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, N = g.Sum(d => d.Bark) }),
        ["Max_of_an_owned_object"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, N = g.Max(d => d.Collar.Width) }),
        ["Count_of_some"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, N = g.Count(d => d.Bark > 1) }),
        ["Count_by_a_converted_value"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, N = g.Count(d => d.Size == Size.Large) }),
        ["Filtered_first"] = q => q.Where(d => d.Bark > 1).GroupBy(d => d.Bark).Select(g => new { g.Key, N = g.Count() }),
        ["Condition_on_elements"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, N = g.Sum(d => d.Toys.Count(t => t.Price > d.Bark)) })
    };

    public static TheoryData<string> Names => new(Queries.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Groups_the_rows_of_OfType(string name)
        => AssertSame(Queries[name], db => db.Set<Animal>().OfType<Dog>());

    [Theory]
    [MemberData(nameof(Names))]
    public void Groups_the_rows_of_the_set_of_the_derived_type(string name)
        => AssertSame(Queries[name], db => db.Set<Dog>());

    private void AssertSame(Func<IQueryable<Dog>, IEnumerable<object?>> query, Func<Db, IQueryable<Dog>> source)
    {
        using var db = fixture.Create();

        Assert.Equal(Text(query(Fixture.Animals.OfType<Dog>().AsQueryable())), Text(query(source(db))));
    }

    private static string Text(IEnumerable<object?> rows)
        => string.Join("\n", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));

    public enum Size { Small, Large }

    public class Animal
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public List<Toy> Toys { get; set; } = [];
    }

    public class Cat : Animal
    {
        public int CatMood { get; set; }
    }

    public class Dog : Animal
    {
        public int Bark { get; set; }
        public string Mood { get; set; } = "";
        public Size Size { get; set; }
        public Collar Collar { get; set; } = null!;
    }

    public class Collar
    {
        public int Width { get; set; }
    }

    public class Toy
    {
        public int Price { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Animal>(b =>
            {
                b.Property(a => a.Id).ValueGeneratedNever();
                b.OwnsMany(a => a.Toys);
            });
            modelBuilder.Entity<Cat>().Property(c => c.CatMood).HasElementName("m");
            modelBuilder.Entity<Dog>(b =>
            {
                b.Property(d => d.Mood).HasElementName("m");
                b.Property(d => d.Size).HasConversion<string>();
                b.OwnsOne(d => d.Collar);
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Animal> Animals =>
        [
            new Cat { Id = 1, Name = "a", CatMood = 3, Toys = [new() { Price = 9 }] },
            new Dog { Id = 2, Name = "a", Bark = 1, Mood = "x", Size = Size.Large, Collar = new() { Width = 3 }, Toys = [new() { Price = 1 }, new() { Price = 2 }] },
            new Dog { Id = 3, Name = "b", Bark = 3, Mood = "y", Collar = new() { Width = 5 }, Toys = [new() { Price = 4 }] },
            new Dog { Id = 4, Name = "a", Bark = 3, Mood = "x", Size = Size.Large, Collar = new() { Width = 3 } }
        ];

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create();
            db.AddRange(Animals);
            await db.SaveChangesAsync();
        }

        public Db Create()
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
