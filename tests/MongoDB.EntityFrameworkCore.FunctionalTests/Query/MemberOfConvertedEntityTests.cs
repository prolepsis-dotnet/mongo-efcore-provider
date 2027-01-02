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
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A conversion operator of the application makes another object, so a member of the result isn't the member of the operand with the same name (#795).
/// Such a query is right or refused.
/// </summary>
[XUnitCollection("QueryTests")]
public class MemberOfConvertedEntityTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Person
    {
        public int Id { get; set; }
        public string Town { get; set; } = "";
        public int? BossId { get; set; }
        public Person? Boss { get; set; }
        public Home? Home { get; set; }
        public Size Size { get; set; } = new();
        public List<Home> Homes { get; set; } = [];

        public static explicit operator Guest(Person person)
            => new() { Id = person.Id + 1000, Town = "g" + person.Town, Home = new() { Town = "guest" } };

        public static implicit operator Visitor(Person person)
            => new() { Id = person.Id + 2000, Town = "v" + person.Town };
    }

    public class Manager : Person
    {
        public int Level { get; set; }
    }

    public class Guest
    {
        public int Id { get; set; }
        public string Town { get; set; } = "";
        public Home? Home { get; set; }

        // The entity has none.
        public string Badge
            => $"{Id}/{Town}";
    }

    public class Visitor
    {
        public int Id { get; set; }
        public string Town { get; set; } = "";
    }

    public class Home
    {
        public string Town { get; set; } = "";

        public static explicit operator Guest(Home home)
            => new() { Id = 3000, Town = "h" + home.Town };
    }

    public class Size
    {
        public int Id { get; set; }

        public static explicit operator Guest(Size size)
            => new() { Id = size.Id + 4000 };
    }

    public class Row(object? value, Person? person)
    {
        public object? Value { get; } = value;
        public Person? Person { get; } = person;
    }

    public class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        public DbSet<Person> People { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Person>(b =>
            {
                b.ToCollection("convertedPeople");
                b.HasOne(p => p.Boss).WithMany().HasForeignKey(p => p.BossId);
                b.OwnsOne(p => p.Home);
                b.OwnsMany(p => p.Homes);
                b.ComplexProperty(p => p.Size);
            });
            mb.Entity<Manager>();
        }
    }

    private static int IdOf(Visitor visitor)
        => visitor.Id;

    private static Func<IQueryable<Person>, IEnumerable<object?>> Query<T>(Func<IQueryable<Person>, IQueryable<T>> query)
        => people => query(people).AsEnumerable().Select(row => (object?)row);

    private static readonly Dictionary<string, Func<IQueryable<Person>, IEnumerable<object?>>> Queries = new()
    {
        ["key"] = Query(q => q.Select(p => ((Guest)p).Id)),
        ["text"] = Query(q => q.Select(p => ((Guest)p).Town)),
        ["implicit"] = Query(q => q.Select(p => ((Visitor)p).Town)),
        ["argument of a method"] = Query(q => q.Select(p => IdOf(p))),
        ["in an object"] = Query(q => q.Select(p => new { ((Guest)p).Id, p.Town })),
        ["two conversions in an object"] = Query(q => q.Select(p => new { A = ((Guest)p).Town, B = ((Visitor)p).Town })),
        ["beside the entity's own member"] = Query(q => q.Select(p => new { A = ((Guest)p).Id, B = p.Id })),
        ["in a constructor"] = Query(q => q.Select(p => new Row(((Guest)p).Id, null)).Select(r => r.Value)),
        ["computed"] = Query(q => q.Select(p => ((Guest)p).Id + 1)),
        ["text computed"] = Query(q => q.Select(p => ((Guest)p).Town.ToUpper())),
        ["member of a member"] = Query(q => q.Select(p => ((Guest)p).Home!.Town)),
        ["member of an owned object"] = Query(q => q.Select(p => ((Guest)p.Home!).Town)),
        ["member of a complex value"] = Query(q => q.Select(p => ((Guest)p.Size).Id)),
        ["elements of an owned list"] = Query(q => q.Select(p => string.Join(",", p.Homes.Select(h => ((Guest)h).Town)))),
        ["reference"] = Query(q => q.Where(p => p.BossId != null).Select(p => ((Guest)p.Boss!).Id)),
        ["reference in an object"] = Query(q => q.Where(p => p.BossId != null).Select(p => new { ((Guest)p.Boss!).Town })),
        ["after an upcast"] = Query(q => q.OfType<Manager>().Select(m => ((Guest)(Person)m).Id)),
        ["member that the entity doesn't have"] = Query(q => q.Select(p => ((Guest)p).Badge)),
        ["member that the entity doesn't have, in an object"] = Query(q => q.Select(p => new { ((Guest)p).Badge })),
        ["member that an owned object doesn't have"] = Query(q => q.Select(p => ((Guest)p.Home!).Badge)),
        ["member that the entity doesn't have, in a constructor"] = Query(q => q.Select(p => new Row(((Guest)p).Badge, null)).Select(r => r.Value)),
        ["member that the entity doesn't have, beside the entity"] = Query(q => q.Select(p => new { p.Id, P = p, ((Guest)p).Badge }).Select(x => x.Badge)),
        ["method of the converted object"] = Query(q => q.Select(p => ((Guest)p).ToString())),
        ["filter"] = Query(q => q.Where(p => ((Guest)p).Id == 1).Select(p => p.Id)),
        ["sort"] = Query(q => q.OrderByDescending(p => ((Guest)p).Town).Select(p => p.Id)),
        ["group key"] = Query(q => q.GroupBy(p => ((Guest)p).Town).Select(g => g.Key)),
        ["sum"] = q => [q.Sum(p => ((Guest)p).Id)],
        ["max"] = q => [q.Max(p => ((Guest)p).Id)],
        ["any"] = q => [q.Any(p => ((Guest)p).Id == 1)],
        ["Distinct"] = Query(q => q.Select(p => ((Guest)p).Id).Distinct()),
        ["first of a group"] = Query(q => q.GroupBy(p => p.Town).Select(g => g.OrderBy(p => p.Id).First()).Select(p => ((Guest)p).Id)),
        ["aggregate of a group"] = Query(q => q.GroupBy(p => p.Town).Select(g => g.Max(p => ((Guest)p).Id))),
        ["join key"] = Query(q => q.Join(q, a => ((Guest)a).Id, b => b.Id, (a, b) => a.Id)),
        ["join result"] = Query(q => q.Join(q, a => a.BossId, b => b.Id, (a, b) => ((Guest)b).Id)),
        ["the next Select"] = Query(q => q.Select(p => (Guest)p).Select(g => g.Id)),
        ["the next Select, in an object"] = Query(q => q.Select(p => new { G = (Guest)p, p.Id }).Select(x => new { x.G.Town, x.Id })),
        ["a filter on the next Select"] = Query(q => q.Select(p => new { G = (Guest)p, p.Id }).Where(x => x.G.Id == 1).Select(x => x.Id)),
        ["a sort after the Select"] = Query(q => q.Select(p => new { G = (Guest)p, p.Id }).OrderBy(x => x.G.Town).Select(x => x.Id)),
        ["the next Select after a page"] = Query(q => q.OrderBy(p => p.Id).Select(p => (Guest)p).Take(2).Select(g => g.Id)),
        ["let"] = Query(q => from p in q let g = (Guest)p select g.Town)
    };

    public static TheoryData<string, bool> Cases
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var name in Queries.Keys)
            {
                data.Add(name, true);
                data.Add(name, false);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Member_is_read_from_the_converted_object_or_refused(string name, bool tracking)
    {
        using var db = CreateContext(tracking);
        var query = Queries[name];
        // The same query over the loaded entities.
        var expected = query(db.People.AsNoTracking().Include(p => p.Boss).ToList().AsQueryable()).ToList();
        List<object?> rows;
        try
        {
            rows = query(db.People).ToList();
        }
        catch (InvalidOperationException exception) when (exception is NativeTranslationNotSupportedException || exception.Message.Contains("could not be translated"))
        {
            return;
        }

        if (name != "sort")
        {
            expected = expected.OrderBy(r => $"{r}", StringComparer.Ordinal).ToList();
            rows = rows.OrderBy(r => $"{r}", StringComparer.Ordinal).ToList();
        }

        Assert.Equal(expected, rows);
    }

    // A cast without an operator is still looked through.
    [Fact]
    public void Member_after_a_plain_cast_is_answered()
    {
        using var db = CreateContext(tracking: false);

        Assert.Equal([1, 2, 3], db.People.Select(p => ((Person)(object)p).Id).ToList().Order());
        Assert.Equal([3], db.People.OfType<Manager>().Select(m => ((Person)m).Id).ToList());
        Assert.Equal([7], db.People.Where(p => p is Manager).Select(p => ((Manager)p).Level).ToList());
        Assert.Equal([1L, 2L, 3L], db.People.Select(p => (long)p.Id).ToList().Order());
    }

    [Fact]
    public void Captured_object_is_converted_before_the_query_runs()
    {
        using var db = CreateContext(tracking: false);
        Person ann = new() { Id = -999, Town = "a" };

        Assert.Equal([1], db.People.Where(p => p.Id == ((Guest)ann).Id).Select(p => p.Id).ToList());
        Assert.Equal([1, 1, 1], db.People.Select(p => ((Guest)ann).Id).ToList());
        var compiled = EF.CompileQuery((Ctx context, Person person) => context.People.Where(p => p.Id == ((Guest)person).Id).Select(p => p.Id));
        Assert.Equal([1], compiled(db, ann).ToList());
    }

    [Fact]
    public void Refusal_says_what_to_do()
    {
        using var db = CreateContext(tracking: false);

        var message = Assert.Throws<NativeTranslationNotSupportedException>(() => db.People.Select(p => ((Guest)p).Id).ToList()).Message;

        Assert.Contains("reads 'Id' of a 'Person' that an operator of the application converts to 'Guest'", message);
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.People.Select(p => EF.Property<int>((Guest)p, "Id")).ToList());
        Assert.Equal([1001, 1002, 1003], db.People.AsEnumerable().Select(p => ((Guest)p).Id).Order());
    }

    private Ctx CreateContext(bool tracking)
    {
        var people = database.MongoDatabase.GetCollection<BsonDocument>("convertedPeople");
        people.DeleteMany(FilterDefinition<BsonDocument>.Empty);
        people.InsertMany(
            new[]
            {
                "{ _id: 1, _t: 'Person', Town: 'a', BossId: 2, Home: { Town: 'x' }, Size: { _id: 5, Id: 5 }, Homes: [{ Town: 'p' }] }",
                "{ _id: 2, _t: 'Person', Town: 'b', BossId: 1, Home: { Town: 'y' }, Size: { _id: 6, Id: 6 }, Homes: [] }",
                "{ _id: 3, _t: 'Manager', Town: 'c', BossId: null, Home: { Town: 'z' }, Size: { _id: 7, Id: 7 }, Homes: [{ Town: 'q' }, { Town: 'r' }], Level: 7 }"
            }.Select(BsonDocument.Parse));

        return new(new DbContextOptionsBuilder<Ctx>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .UseQueryTrackingBehavior(tracking ? QueryTrackingBehavior.TrackAll : QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
    }
}
