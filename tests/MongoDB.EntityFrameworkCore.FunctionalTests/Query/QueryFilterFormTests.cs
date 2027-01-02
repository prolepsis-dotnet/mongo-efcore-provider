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
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A condition means the same in a query filter as in a <c>Where</c>, in each of the spellings that are rewritten (<c>FormRewrites</c>).
/// </summary>
public class QueryFilterFormTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dog Rex = new() { Id = 1 };

    public static TheoryData<string, int[]> Filters
        => new()
        {
            { "cast to bool", [1, 3] },
            { "not, cast to bool", [2] },
            { "as int?", [2, 3] },
            { "interface", [1, 3] },
            { "Equals null", [2, 4] },
            { "not Equals null", [1, 3] },
            { "Equals null through an interface", [2, 4] },
            { "owned collection, Equals null through an interface", [3, 4] },
            { "text of a property by name", [2] },
            { "parameter named like a query parameter", [1, 3] }
        };

    private static Expression<Func<Animal, bool>> Filter(string name)
        => name switch
        {
            "cast to bool" => a => a.Tame != null && (bool)a.Tame,
            "not, cast to bool" => a => a.Tame != null && !(bool)a.Tame!,
            "as int?" => a => (a.Rank as int?) > 1,
            "interface" => a => ((IAnimal)a).Name != null,
            "Equals null" => a => Equals(a.Name, null),
            "not Equals null" => a => !Equals(a.Name, null),
            "Equals null through an interface" => a => Equals(((IAnimal)a).Name, null),
            "owned collection, Equals null through an interface" => a => Equals(((IAnimal)a).Toys, null),
            "text of a property by name" => a => "r" + EF.Property<object>(a, "Rank") == "r2",
            "parameter named like a query parameter" => __a => __a.Name != null,
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };

    [Theory]
    [MemberData(nameof(Filters))]
    public void Same_as_in_a_Where(string name, int[] expected)
    {
        var filter = Filter(name);

        using (var db = Create(_ => { }))
            Assert.Equal(expected, Ids(db.Entities.Where(filter)));

        using (var db = Create(mb => mb.Entity<Animal>().HasQueryFilter(filter)))
        {
            Assert.Equal(expected, Ids(db.Entities));
            Assert.Equal(expected.Where(id => id > 1), Ids(db.Entities.Where(a => a.Id > 1)));
            Assert.Equal(expected.Length, db.Entities.Count());
        }
    }

    [Fact]
    public void Same_as_in_a_Where_for_a_downcast_compared_with_a_variable()
    {
        var rex = Rex;
        using (var db = Create(_ => { }))
            Assert.Equal([1], Ids(db.Entities.Where(a => a as Dog == rex)));

        using (var db = Create(mb => mb.Entity<Animal>().HasQueryFilter(a => a as Dog == Rex)))
            Assert.Equal([1], Ids(db.Entities));
    }

    // The value is a query parameter that EF Core adds for the filter.
    [Fact]
    public void A_downcast_compared_with_a_member_of_the_context()
    {
        using var db = CreateFiltered(new Dog { Id = 1 });
        Dog? none = null;

        Assert.Equal([1], db.Animals.Select(a => a.Id).ToList());
        Assert.Equal([1], db.Animals.Where(a => a.Id > 0).Select(a => a.Id).ToList());
        // A comparison of the same kind in the query has a parameter of its own.
        Assert.Empty(db.Animals.Select(a => new { a.Id, Dog = a as Dog }).Where(r => r.Dog == none).ToList());
        Assert.Equal([1], db.Animals.Select(a => new { a.Id, Dog = a as Dog }).Where(r => r.Dog == db.Favorite).Select(r => r.Id).ToList());

        db.Favorite = null;
        Assert.Equal([2, 4], db.Animals.Select(a => a.Id).ToList().Order());
    }

    // Navigation expansion casts the member itself when it moves it into the subquery.
    [Fact]
    public void A_cast_to_bool_around_a_subquery()
    {
        using var db = Create(_ => { });

        Assert.Equal(
            [false, true, true],
            db.Entities.Where(a => a.Tame != null).GroupBy(a => a.Id).Select(g => (bool)g.Select(a => a.Tame).FirstOrDefault()!).ToList().Order());
    }

    private FilteredContext CreateFiltered(Dog favorite)
    {
        var collection = Seed();
        return new FilteredContext(
            new DbContextOptionsBuilder<FilteredContext>()
                .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                .EnableServiceProviderCaching(false)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options, collection.CollectionNamespace.CollectionName) { Favorite = favorite };
    }

    private class FilteredContext(DbContextOptions options, string collection) : DbContext(options)
    {
        public Dog? Favorite { get; set; }
        public DbSet<Animal> Animals => Set<Animal>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Animal>().ToCollection(collection).OwnsMany(a => a.Toys);
            modelBuilder.Entity<Dog>();
            modelBuilder.Entity<Animal>().HasQueryFilter(a => a as Dog == Favorite);
        }
    }

    private static List<int> Ids(IQueryable<Animal> query)
        => query.Select(a => a.Id).ToList().Order().ToList();

    private TestCollection<Animal> Seed()
    {
        var collection = database.NewCollection<Animal>(prefix: Guid.NewGuid().ToString("N"));
        collection.Raw.InsertMany(
        [
            BsonDocument.Parse("{ _id: 1, _t: 'Dog', Name: 'Rex', Tame: true, Rank: 1, Toys: [{ N: 1 }] }"),
            BsonDocument.Parse("{ _id: 2, _t: 'Animal', Name: null, Tame: false, Rank: 2, Toys: [] }"),
            BsonDocument.Parse("{ _id: 3, _t: 'Dog', Name: 'Ada', Tame: true, Rank: 3, Toys: null }"),
            BsonDocument.Parse("{ _id: 4, _t: 'Animal', Rank: 0 }")
        ]);
        return collection;
    }

    private SingleEntityDbContext<Animal> Create(Action<ModelBuilder> model)
    {
        // The models differ by the filter, which the cache of models doesn't know.
        return SingleEntityDbContext.Create(
            Seed(), mb =>
            {
                mb.Entity<Animal>().OwnsMany(a => a.Toys);
                mb.Entity<Dog>();
                model(mb);
            },
            optionsBuilderAction: b => b.EnableServiceProviderCaching(false).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    }

    public interface IAnimal
    {
        string? Name { get; }
        List<Toy>? Toys { get; }
    }

    public class Animal : IAnimal
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public bool? Tame { get; set; }
        public int Rank { get; set; }
        public List<Toy>? Toys { get; set; }
    }

    public class Dog : Animal;

    public class Toy
    {
        public int N { get; set; }
    }
}
