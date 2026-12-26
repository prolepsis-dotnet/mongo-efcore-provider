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

using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>Nested <c>SelectMany</c> where both levels go through a navigation of the same name.</summary>
public class NativeSelectManyNavigationNameTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Person
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int? BossId { get; set; }
        public Person? Boss { get; set; }
        public List<Person> Reports { get; set; } = [];
    }

    private class PeopleContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Person> People { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Person>(b =>
            {
                b.Property(x => x.Id).ValueGeneratedNever();
                b.HasOne(x => x.Boss).WithMany(x => x.Reports).HasForeignKey(x => x.BossId);
            });
    }

    private static List<Person> Seed() =>
    [
        new() { Id = 1, Name = "Ann" },
        new() { Id = 2, Name = "Bob", BossId = 1 },
        new() { Id = 3, Name = "Cat", BossId = 1 },
        new() { Id = 4, Name = "Dan", BossId = 2 },
        new() { Id = 5, Name = "Eve", BossId = 2 },
        new() { Id = 6, Name = "Fay", BossId = 4 },
    ];

    private PeopleContext CreateContext()
    {
        var builder = new DbContextOptionsBuilder<PeopleContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(builder).UseQueryProvider(MongoQueryProvider.NativeOnly);
        var db = new PeopleContext(builder.Options);
        if (!db.People.Any())
        {
            db.AddRange(Seed());
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        return db;
    }

    [Fact]
    public void Two_levels_through_the_same_navigation_read_each_level()
    {
        using var db = CreateContext();

        var actual = (from a in db.People
                      from b in a.Reports
                      from c in b.Reports
                      select new { A = a.Name, B = b.Name, C = c.Name })
            .ToList()
            .Select(x => $"{x.A}/{x.B}/{x.C}")
            .OrderBy(x => x);

        Assert.Equal(["Ann/Bob/Dan", "Ann/Bob/Eve", "Bob/Dan/Fay"], actual);
    }
}
