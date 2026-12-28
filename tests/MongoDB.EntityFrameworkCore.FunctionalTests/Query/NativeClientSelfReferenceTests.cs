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
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Client code that is given an entity of the root's own type, reached through a self-reference: it is another document than the row's
/// own, and there may be none.
/// </summary>
public class NativeClientSelfReferenceTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Person
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int? BossId { get; set; }
        public Person? Boss { get; set; }
    }

    private class Dto(Person? person)
    {
        public string Who { get; } = NameOf(person);
    }

    private class PeopleContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Person> People { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Person>(b =>
            {
                b.ToCollection("SelfReferencePeople");
                b.Property(p => p.Id).ValueGeneratedNever();
                b.HasOne(p => p.Boss).WithMany().HasForeignKey(p => p.BossId);
            });
    }

    private static string NameOf(Person? person) => person == null ? "none" : person.Name;

    private static readonly string[] Bosses = ["none", "Ann", "Ann", "Bob"];

    private PeopleContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<PeopleContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                b => b.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        var db = new PeopleContext(options);
        if (!db.People.Any())
        {
            db.AddRange(
                new Person { Id = 1, Name = "Ann" },
                new Person { Id = 2, Name = "Bob", BossId = 1 },
                new Person { Id = 3, Name = "Cat", BossId = 1 },
                new Person { Id = 4, Name = "Dan", BossId = 2 });
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        return db;
    }

    private static IQueryable<Person> People(PeopleContext db, bool tracking)
        => (tracking ? db.People : db.People.AsNoTracking()).OrderBy(p => p.Id);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Client_method_is_given_the_referenced_entity(bool tracking)
    {
        using var db = CreateContext();

        Assert.Equal(Bosses, People(db, tracking).Select(p => NameOf(p.Boss)).ToList());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Constructor_is_given_the_referenced_entity(bool tracking)
    {
        using var db = CreateContext();

        Assert.Equal(Bosses, People(db, tracking).Select(p => new Dto(p.Boss)).ToList().Select(d => d.Who));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Null_check_over_the_referenced_entity(bool tracking)
    {
        using var db = CreateContext();

        Assert.Equal(Bosses, People(db, tracking).Select(p => p.Boss != null ? NameOf(p.Boss) : "none").ToList());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Client_method_is_given_the_inner_entity_of_a_self_join(bool tracking)
    {
        using var db = CreateContext();

        var names = People(db, tracking)
            .Join(db.People, p => p.BossId, b => b.Id, (p, b) => NameOf(b))
            .ToList();

        Assert.Equal(Bosses.Skip(1), names);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Client_method_is_given_the_entity_and_its_referenced_entity(bool tracking)
    {
        using var db = CreateContext();

        Assert.Equal(["Ann:none", "Bob:Ann", "Cat:Ann", "Dan:Bob"],
            People(db, tracking).Select(p => NameOf(p) + ":" + NameOf(p.Boss)).ToList());
    }

    // The bosses have the type of the rows they were read from, so a member of theirs is easily read from the row.
    [Theory]
    [InlineData("Sum")]
    [InlineData("Max")]
    [InlineData("All")]
    [InlineData("Count")]
    [InlineData("Where")]
    [InlineData("OrderBy")]
    [InlineData("Select")]
    [InlineData("SelectConstruction")]
    [InlineData("SelectWithEntity")]
    [InlineData("GroupBy")]
    [InlineData("SelectSum")]
    [InlineData("SelectDistinct")]
    public void Operators_after_a_Distinct_of_the_referenced_entity_read_that_entity(string shape)
    {
        using var db = CreateContext();
        var ann = new Person { Id = 1, Name = "Ann" };
        var bob = new Person { Id = 2, Name = "Bob", BossId = 1, Boss = ann };
        List<Person> people =
        [
            ann, bob, new() { Id = 3, Name = "Cat", BossId = 1, Boss = ann }, new() { Id = 4, Name = "Dan", BossId = 2, Boss = bob }
        ];

        Assert.Equal(RunOverBosses(people.AsQueryable(), shape), RunOverBosses(db.People, shape));
    }

    private static List<string> RunOverBosses(IQueryable<Person> people, string shape)
    {
        var bosses = people.Where(p => p.Boss != null).Select(p => p.Boss!).Distinct();
        return shape switch
        {
            "Sum" => [bosses.Sum(b => b.Id).ToString()],
            "Max" => [bosses.Max(b => b.Id).ToString(), bosses.Max(b => b.Name)!],
            "All" => [bosses.All(b => b.Id < 3).ToString(), bosses.All(b => b.Id > 1).ToString()],
            "Count" => [bosses.Count(b => b.Id < 3).ToString()],
            "Where" => Sorted(bosses.Where(b => b.Id < 3).AsEnumerable().Select(b => b.Name)),
            "OrderBy" => bosses.OrderByDescending(b => b.Name).AsEnumerable().Select(b => b.Name).ToList(),
            "Select" => Sorted(bosses.Select(b => b.Name)),
            "SelectConstruction" => Sorted(bosses.Select(b => new { b.Id, b.Name }).AsEnumerable().Select(b => b.ToString()!)),
            "SelectWithEntity" => Sorted(bosses.Select(b => new { b, b.Name }).AsEnumerable().Select(x => x.b.Id + x.Name)),
            "GroupBy" => Sorted(
                bosses.GroupBy(b => b.Name).Select(g => new { g.Key, N = g.Sum(b => b.Id) }).AsEnumerable().Select(g => g.ToString()!)),
            "SelectSum" => [bosses.Select(b => b.Id).Sum().ToString()],
            "SelectDistinct" => Sorted(bosses.Select(b => b.Name).Distinct()),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        static List<string> Sorted(IEnumerable<string> values) => values.AsEnumerable().OrderBy(v => v, StringComparer.Ordinal).ToList();
    }
}
