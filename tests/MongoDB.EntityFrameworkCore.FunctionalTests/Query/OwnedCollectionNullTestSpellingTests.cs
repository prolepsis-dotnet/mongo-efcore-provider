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
using MongoDB.Driver;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A test of an owned collection for null, in every spelling and wherever the collection is declared (#764). EF Core changes <c>o.Lines == null</c> to
/// <c>o == null</c> if it isn't kept from that, and <c>!=</c> is then true for every document.
/// </summary>
public class OwnedCollectionNullTestSpellingTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Fact]
    public void In_the_class_of_the_entity()
        => Check<Plain>(
            mb => mb.Entity<Plain>().OwnsMany(o => o.Lines),
            [o => o.Lines == null, o => null == o.Lines, o => Equals(o.Lines, null), o => Equals(null, o.Lines), o => !(o.Lines != null),
                o => ((IHasLines)o).Lines == null, o => EF.Property<List<Line>>(o, "Lines") == null, o => o.Lines == null && o.Id > 0],
            [o => o.Lines != null, o => null != o.Lines, o => !Equals(o.Lines, null), o => !(o.Lines == null), o => ((IHasLines)o).Lines != null,
                o => EF.Property<List<Line>>(o, "Lines") != null]);

    [Fact]
    public void In_a_base_class_that_is_not_in_the_model()
        => Check<Derived>(
            mb => mb.Entity<Derived>().OwnsMany(o => o.Lines),
            [o => o.Lines == null, o => Equals(o.Lines, null), o => ((Unmapped)o).Lines == null, o => ((IHasLines)o).Lines == null],
            [o => o.Lines != null, o => !Equals(o.Lines, null), o => ((Unmapped)o).Lines != null]);

    [Fact]
    public void Generic_over_an_interface()
    {
        using var db = Create<Plain>(Seed<Plain>(), mb => mb.Entity<Plain>().OwnsMany(o => o.Lines));

        Assert.Equal([1, 2], Ids(WithLines(db.Entities)));

        static IQueryable<T> WithLines<T>(IQueryable<T> source) where T : class, IHasLines
            => source.Where(o => o.Lines != null);
    }

    [Fact]
    public void In_a_query_filter()
    {
        var collection = Seed<Plain>();
        using (var db = Create(collection, mb => mb.Entity<Plain>(e =>
               {
                   e.OwnsMany(o => o.Lines);
                   e.HasQueryFilter(o => o.Lines != null);
               })))
        {
            Assert.Equal([1, 2], Ids(db.Entities));
            Assert.Equal([2], Ids(db.Entities.Where(o => o.Id > 1)));
            Assert.Equal([1, 2, 3, 4], Ids(db.Entities.IgnoreQueryFilters()));
#if !EF8
            db.Entities.ExecuteDelete();
            Assert.Equal([3, 4], Ids(db.Entities.IgnoreQueryFilters()));
#endif
        }

        using (var db = Create(Seed<Derived>(), mb => mb.Entity<Derived>(e =>
               {
                   e.OwnsMany(o => o.Lines);
                   e.HasQueryFilter(o => o.Lines == null);
               })))
        {
            Assert.Equal([3, 4], Ids(db.Entities));
        }
    }

    [Fact]
    public void In_a_class_that_is_owned_twice()
    {
        var collection = database.NewCollection<Person>(prefix: Guid.NewGuid().ToString("N"));
        collection.Raw.InsertMany(
        [
            BsonDocument.Parse("{ _id: 1, Home: { City: 'x', Notes: [{ N: 1 }] } }"), BsonDocument.Parse("{ _id: 2, Home: { City: 'x' } }"),
            BsonDocument.Parse("{ _id: 3, Home: { City: 'x', Notes: null } }"), BsonDocument.Parse("{ _id: 4, Work: { City: 'y', Notes: [] } }")
        ]);
        using var db = Create(collection, mb => mb.Entity<Person>(p =>
        {
            p.OwnsOne(x => x.Home, h => h.OwnsMany(a => a.Notes));
            p.OwnsOne(x => x.Work, h => h.OwnsMany(a => a.Notes));
        }));

        Assert.Equal([2, 3, 4], db.Entities.Where(p => p.Home!.Notes == null).Select(p => p.Id).ToList().Order());
        Assert.Equal([1], db.Entities.Where(p => p.Home!.Notes != null).Select(p => p.Id).ToList());
        Assert.Equal([4], db.Entities.Where(p => p.Work!.Notes != null).Select(p => p.Id).ToList());
    }

    private void Check<T>(Action<ModelBuilder> model, Expression<Func<T, bool>>[] isNull, Expression<Func<T, bool>>[] isNotNull)
        where T : class, IHasLines
    {
        foreach (var (filters, expected) in new[] { (isNull, new[] { 3, 4 }), (isNotNull, new[] { 1, 2 }) })
        {
            foreach (var filter in filters)
            {
                using var db = Create(Seed<T>(), model);
                Assert.True(expected.SequenceEqual(Ids(db.Entities.Where(filter))), filter.ToString());
#if !EF8
                db.Entities.Where(filter).ExecuteDelete();
                Assert.True(new[] { 1, 2, 3, 4 }.Except(expected).SequenceEqual(Ids(db.Entities)), "ExecuteDelete: " + filter);
#endif
            }
        }
    }

    private static List<int> Ids<T>(IQueryable<T> query) where T : class, IHasLines
        => query.AsNoTracking().AsEnumerable().Select(o => o.Id).Order().ToList();

    private TestCollection<T> Seed<T>() where T : class
    {
        var collection = database.NewCollection<T>(prefix: Guid.NewGuid().ToString("N"));
        collection.Raw.InsertMany(
        [
            BsonDocument.Parse("{ _id: 1, Lines: [{ N: 1 }] }"), BsonDocument.Parse("{ _id: 2, Lines: [] }"),
            BsonDocument.Parse("{ _id: 3, Lines: null }"), BsonDocument.Parse("{ _id: 4 }")
        ]);
        return collection;
    }

    // The models differ by what is configured, which the cache of models doesn't know.
    private static SingleEntityDbContext<T> Create<T>(TestCollection<T> collection, Action<ModelBuilder> model) where T : class
        => SingleEntityDbContext.Create(
            collection, model,
            optionsBuilderAction: b => b.EnableServiceProviderCaching(false).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    public interface IHasLines
    {
        int Id { get; }
        List<Line>? Lines { get; }
    }

    public class Line
    {
        public int N { get; set; }
    }

    public class Plain : IHasLines
    {
        public int Id { get; set; }
        public List<Line>? Lines { get; set; }
    }

    public abstract class Unmapped
    {
        public int Id { get; set; }
        public List<Line>? Lines { get; set; }
    }

    public class Derived : Unmapped, IHasLines;

    public class Person
    {
        public int Id { get; set; }
        public Address? Home { get; set; }
        public Address? Work { get; set; }
    }

    public class Address
    {
        public string? City { get; set; }
        public List<Line>? Notes { get; set; }
    }
}
