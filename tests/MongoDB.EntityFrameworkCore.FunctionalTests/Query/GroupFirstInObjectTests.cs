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
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// The first row of each group put into an object (#718). If the entity has owned types, the query is refused with the reason, and nothing is saved
/// from an entity that came back without them. The objects can be counted.
/// </summary>
[XUnitCollection("QueryTests")]
public class GroupFirstInObjectTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Home
    {
        public string? City { get; set; }
    }

    public class Pet
    {
        public string? Name { get; set; }
    }

    public class Person
    {
        public int Id { get; set; }
        public string? Team { get; set; }
        public Home? Home { get; set; }
        public List<Pet> Pets { get; set; } = [];
    }

    public class Plain
    {
        public int Id { get; set; }
        public string? Team { get; set; }
    }

    public class Box
    {
        public Person P { get; set; } = null!;
    }

    private static readonly Dictionary<string, Func<IQueryable<Person>, object?>> Queries = new()
    {
        ["rows"] = q => First(q).Select(p => new { P = p }).ToList(),
        ["rows of an unordered First"] = q => q.GroupBy(p => p.Team).Select(g => g.First()).Select(p => new { P = p }).ToList(),
        ["rows of FirstOrDefault"] = q => q.GroupBy(p => p.Team).Select(g => g.OrderBy(p => p.Id).FirstOrDefault()).Select(p => new { P = p }).ToList(),
        ["rows of a named type"] = q => First(q).Select(p => new Box { P = p }).ToList(),
        ["rows with a member"] = q => First(q).Select(p => new { P = p, p.Id }).ToList(),
        ["rows with a list"] = q => First(q).Select(p => new { P = new[] { p } }).ToList(),
        ["first row"] = q => First(q).Select(p => new { P = p }).First(),
        ["Distinct rows"] = q => First(q).Select(p => new { P = p }).Distinct().ToList()
    };

    // No entity is made for these.
    private static readonly Dictionary<string, Func<IQueryable<Person>, object?>> Counts = new()
    {
        ["Distinct Count"] = q => First(q).Select(p => new { P = p }).Distinct().Count(),
        ["Distinct LongCount"] = q => First(q).Select(p => new { P = p }).Distinct().LongCount(),
        ["Distinct Any"] = q => First(q).Select(p => new { P = p }).Distinct().Any(),
        ["Count"] = q => First(q).Select(p => new { P = p }).Count()
    };

    public static IEnumerable<object[]> CountNames()
        => from name in Counts.Keys from tracking in new[] { true, false } select new object[] { name, tracking };

    public static IEnumerable<object[]> QueryNames()
        => from name in Queries.Keys from tracking in new[] { true, false } select new object[] { name, tracking };

    [Theory]
    [MemberData(nameof(QueryNames))]
    public void Is_refused_with_the_reason_if_the_entity_has_owned_types(string name, bool tracking)
    {
        var collection = Seed<Person>();
        using var db = SingleEntityDbContext.Create(collection);

        var exception = Assert.Throws<NativeTranslationNotSupportedException>(
            () => Queries[name](tracking ? db.Entities : db.Entities.AsNoTracking()));

        Assert.Contains("could not be translated", exception.Message);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Theory]
    [MemberData(nameof(CountNames))]
    public void Is_counted_if_the_entity_has_owned_types(string name, bool tracking)
    {
        using var db = SingleEntityDbContext.Create(Seed<Person>());

        Assert.Equal(
            Counts[name](db.Entities.AsNoTracking().ToList().AsQueryable()),
            Counts[name](tracking ? db.Entities : db.Entities.AsNoTracking()));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void Is_answered_if_the_entity_has_no_owned_types()
    {
        using var db = SingleEntityDbContext.Create(Seed<Plain>());
        var rows = db.Entities.AsNoTracking().ToList();

        Assert.Equal(
            rows.GroupBy(p => p.Team).Select(g => g.OrderBy(p => p.Id).First()).Select(p => new { P = p }).Select(r => r.P.Id).Order(),
            db.Entities.GroupBy(p => p.Team).Select(g => g.OrderBy(p => p.Id).First()).Select(p => new { P = p }).ToList().Select(r => r.P.Id).Order());
        Assert.Equal(
            rows.GroupBy(p => p.Team).Select(g => g.OrderBy(p => p.Id).First()).Select(p => new { P = p }).Distinct().Count(),
            db.Entities.GroupBy(p => p.Team).Select(g => g.OrderBy(p => p.Id).First()).Select(p => new { P = p }).Distinct().Count());
    }

    private static IQueryable<Person> First(IQueryable<Person> source)
        => source.GroupBy(p => p.Team).Select(g => g.OrderBy(p => p.Id).First());

    private TestCollection<T> Seed<T>() where T : class
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(GroupFirstInObjectTests)) + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
        [
            new BsonDocument { { "_id", 1 }, { "Team", "A" }, { "Home", new BsonDocument("City", "Oslo") }, { "Pets", new BsonArray { new BsonDocument("Name", "Rex") } } },
            new BsonDocument { { "_id", 2 }, { "Team", "A" }, { "Home", BsonNull.Value }, { "Pets", new BsonArray() } },
            new BsonDocument { { "_id", 3 }, { "Team", BsonNull.Value }, { "Home", new BsonDocument("City", BsonNull.Value) } },
            new BsonDocument { { "_id", 4 } }
        ]);
        return database.OpenCollection<T>(name);
    }
}
