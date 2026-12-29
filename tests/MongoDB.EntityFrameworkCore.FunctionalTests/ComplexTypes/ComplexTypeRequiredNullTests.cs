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

using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.ComplexTypes;

/// <summary>
/// A null for a required complex property or collection is never stored, because the document could not be read back. From EF10 on, EF Core only refuses it itself if
/// the complex type has a required member (#279).
/// </summary>
[XUnitCollection("UpdateTests")]
public class ComplexTypeRequiredNullTests(TemporaryDatabaseFixture database)
    : IClassFixture<TemporaryDatabaseFixture>
{
    private static void Configure(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Person>(
            b =>
            {
                b.ComplexProperty(p => p.Home).IsRequired().ComplexProperty(a => a.Place).IsRequired();
                b.OwnsOne(p => p.Work);
                b.OwnsMany(p => p.Jobs);
#if !EF8 && !EF9
                b.ComplexCollection(p => p.Past).IsRequired().ComplexProperty(a => a.Place).IsRequired();
                b.ComplexProperty(p => p.Second).IsRequired(false).ComplexProperty(a => a!.Place).IsRequired();
#else
                b.Ignore(p => p.Past);
                b.Ignore(p => p.Second);
#endif
            });

    public static TheoryData<string, Action<Person>> Nulls
        => new()
        {
            { "Person.Home", p => p.Home = null! },
            { "Place", p => p.Home.Place = null! },
            { "Tag", p => p.Work!.Tag = null! },
            { "Tag", p => p.Jobs[1].Tag = null! },
#if !EF8 && !EF9
            { "Person.Past", p => p.Past = null! },
            { "Place", p => p.Past[1].Place = null! },
            { "Place", p => p.Second!.Place = null! }
#endif
        };

    [Theory]
    [MemberData(nameof(Nulls))]
    public async Task Insert_refuses_null(string property, Action<Person> setNull)
    {
        foreach (var async in new[] { false, true })
        {
            var collection = NewCollection("insert");
            await using var db = SingleEntityDbContext.Create(collection, Configure);
            db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
            var person = NewPerson(2);
            setNull(person);
            db.AddRange(NewPerson(1), person);

            await AssertRefused(db, property, async);

            Assert.Equal(0, collection.Raw.CountDocuments(FilterDefinition<BsonDocument>.Empty));
        }
    }

    [Theory]
    [MemberData(nameof(Nulls))]
    public async Task Update_refuses_null_and_can_be_corrected(string property, Action<Person> setNull)
    {
        foreach (var async in new[] { false, true })
        {
            var collection = NewCollection("update");
            await using (var db = SingleEntityDbContext.Create(collection, Configure))
            {
                db.Add(NewPerson(1));
                await db.SaveChangesAsync();
            }

            await using (var db = SingleEntityDbContext.Create(collection, Configure))
            {
                var person = db.Entities.Single();
                setNull(person);

                await AssertRefused(db, property, async);
                AssertStored(collection, "Oslo");

                person.Home = new Address { City = "Bergen", Place = new Place { Name = "b" } };
                person.Work = new Job { Tag = new Tag() };
                person.Jobs = [];
                person.Past = [];
                person.Second = null;
                Assert.Equal(1, await db.SaveChangesAsync());
            }

            AssertStored(collection, "Bergen");
        }

        static void AssertStored(TestCollection<Person> collection, string city)
        {
            using var db = SingleEntityDbContext.Create(collection, Configure);
            Assert.Equal(city, db.Entities.AsNoTracking().Single().Home.City);
        }
    }

#if !EF8 && !EF9
    [Fact]
    public void Null_is_stored_where_it_is_allowed()
    {
        var collection = NewCollection("allowed");
        using (var db = SingleEntityDbContext.Create(collection, Configure))
        {
            var person = NewPerson(1);
            person.Second = null;
            person.Past = [null!];
            person.Home.City = null;
            db.Add(person);
            db.SaveChanges();
        }

        using (var db = SingleEntityDbContext.Create(collection, Configure))
        {
            var person = db.Entities.Single();
            Assert.Null(person.Second);
            Assert.Null(Assert.Single(person.Past));
            Assert.Null(person.Home.City);
        }
    }
#endif

    private static async Task AssertRefused(DbContext db, string property, bool async)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = async ? await db.SaveChangesAsync() : db.SaveChanges());
        Assert.Contains(property + "' is configured as required (non-nullable) but has a null value", exception.Message);
    }

    private TestCollection<Person> NewCollection(string name)
        => database.NewCollection<Person>(prefix: $"{name}_{Guid.NewGuid():N}");

    private static Person NewPerson(int id)
        => new()
        {
            Id = id,
            Home = NewAddress(),
            Second = NewAddress(),
            Work = new Job { Tag = new Tag { Name = "w" } },
            Jobs = [new Job { Tag = new Tag { Name = "j1" } }, new Job { Tag = new Tag { Name = "j2" } }],
            Past = [NewAddress(), NewAddress()]
        };

    private static Address NewAddress()
        => new() { City = "Oslo", Place = new Place { Name = "o" } };

    public class Person
    {
        public int Id { get; set; }
        public Address Home { get; set; } = null!;
        public Address? Second { get; set; }
        public Job? Work { get; set; }
        public List<Job> Jobs { get; set; } = [];
        public List<Address> Past { get; set; } = [];
    }

    // No required member of their own in any of these.
    public class Address
    {
        public string? City { get; set; }
        public Place Place { get; set; } = null!;
    }

    public class Place
    {
        public string? Name { get; set; }
    }

    public class Job
    {
        public Tag Tag { get; set; } = null!;
    }

    [ComplexType]
    public class Tag
    {
        public string? Name { get; set; }
    }
}
