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

using System.Collections;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// An entity that a query returns in an object has its owned data, or the query is refused (#717). Without the data, saving the tracked entity removes it from
/// the document.
/// </summary>
[XUnitCollection("QueryTests")]
public class OwnedDataOfEntityInObjectTests : IClassFixture<TemporaryDatabaseFixture>
{
    public class Person
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string Team { get; set; } = "";
        public Home? Home { get; set; }
        public List<Tag> Tags { get; set; } = [];
        public int? ManagerId { get; set; }
        public Person? Manager { get; set; }
        public List<Order> Orders { get; set; } = [];

        // For the indexer property "Nick".
        private object? _nick;

        public object? this[string name]
        {
            get => _nick;
            set => _nick = value;
        }
    }

    public class Home
    {
        public string City { get; set; } = "";
        public Geo? Geo { get; set; }
    }

    public class Tag
    {
        public string Name { get; set; } = "";
        public Geo? At { get; set; }
    }

    public class Geo
    {
        public int Lat { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int CustomerId { get; set; }
        public Person Customer { get; set; } = null!;
    }

    public class Vehicle
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    // Only this derived type has owned data.
    public class Truck : Vehicle
    {
        public string? Brand { get; set; }
        public Home? Cargo { get; set; }
    }

    public class Bike : Vehicle;

    public class Parcel
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Size Size { get; set; } = new();
    }

    // Owned data and a complex property.
    public class Carton
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Size Size { get; set; } = new();
        public Home? Home { get; set; }
    }

    public class Size
    {
        public int Width { get; set; }
    }

    // An owned navigation that isn't in the model, and one that the application loads itself.
    public class Ignoring
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Home? Home { get; set; }
    }

    public class NotIncluding
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Home? Home { get; set; }
    }

    public class Box<T>
    {
        public int N { get; set; }
        public T P { get; set; } = default!;
    }

    public class Outer<T>
    {
        public Box<T> In { get; set; } = null!;
    }

    public class CtorBox<T>(T p)
    {
        public T P { get; } = p;
    }

    // Its arguments aren't members of the result for EF Core, so that the client calls the constructor.
    public class Labeled(object? label, Person p)
    {
        public object? Label { get; } = label;
        public Person P { get; } = p;
    }

    public record RecordBox<T>(int N, T P);

    public class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        public DbSet<Person> People { get; set; } = null!;
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Vehicle> Vehicles { get; set; } = null!;
        public DbSet<Parcel> Parcels { get; set; } = null!;
        public DbSet<Carton> Cartons { get; set; } = null!;
        public DbSet<Ignoring> Ignoring { get; set; } = null!;
        public DbSet<NotIncluding> NotIncluding { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Person>(b =>
            {
                b.ToCollection(Collections[0]);
                b.IndexerProperty<string?>("Nick");
                b.OwnsOne(p => p.Home, h => h.OwnsOne(x => x.Geo));
                b.OwnsMany(p => p.Tags, t => t.OwnsOne(x => x.At));
                b.HasOne(p => p.Manager).WithMany().HasForeignKey(p => p.ManagerId);
                b.HasMany(p => p.Orders).WithOne(o => o.Customer).HasForeignKey(o => o.CustomerId);
            });
            mb.Entity<Order>().ToCollection(Collections[1]);
            mb.Entity<Vehicle>().ToCollection(Collections[2]);
            mb.Entity<Truck>().OwnsOne(t => t.Cargo, c => c.OwnsOne(x => x.Geo));
            mb.Entity<Bike>();
            mb.Entity<Parcel>(b =>
            {
                b.ToCollection(Collections[3]);
                b.ComplexProperty(p => p.Size);
            });
            mb.Entity<Ignoring>(b =>
            {
                b.ToCollection(Collections[4]);
                b.Ignore(x => x.Home);
            });
            mb.Entity<NotIncluding>(b =>
            {
                b.ToCollection(Collections[5]);
                b.OwnsOne(x => x.Home, h => h.Ignore(x => x.Geo));
                b.Navigation(x => x.Home).AutoInclude(false);
            });
            mb.Entity<Carton>(b =>
            {
                b.ToCollection(Collections[6]);
                b.ComplexProperty(x => x.Size);
                b.OwnsOne(x => x.Home, h => h.OwnsOne(x => x.Geo));
            });
        }
    }

    private static readonly string[] Collections =
        ["ownedInObjectPeople", "ownedInObjectOrders", "ownedInObjectVehicles", "ownedInObjectParcels", "ownedInObjectIgnoring", "ownedInObjectNotIncluding",
            "ownedInObjectCartons"];

    private static readonly string[][] Documents =
    [
        [
            """
            { _id: 1, Name: 'ann', Nick: 'annie', Team: 'x', ManagerId: null, Home: { City: 'Oslo', Geo: { Lat: 59 } },
              Tags: [{ Name: 't1', At: null }, { Name: 't2', At: { Lat: 2 } }] }
            """,
            "{ _id: 2, Name: 'bob', Nick: null, Team: 'x', ManagerId: 1, Home: { City: 'Rome', Geo: { Lat: 41 } }, Tags: [{ Name: 't3', At: { Lat: 3 } }] }",
            "{ _id: 3, Name: 'cat', Nick: null, Team: 'y', ManagerId: 1, Home: { City: 'Bonn', Geo: { Lat: 50 } }, Tags: [{ Name: 't4', At: { Lat: 4 } }] }"
        ],
        ["{ _id: 1, Name: 'o1', CustomerId: 1 }", "{ _id: 2, Name: 'o2', CustomerId: 1 }", "{ _id: 3, Name: 'o3', CustomerId: 2 }"],
        ["{ _id: 1, _t: 'Truck', Name: 'v1', Brand: 'b1', Cargo: { City: 'Kiel', Geo: { Lat: 54 } } }", "{ _id: 2, _t: 'Bike', Name: 'v2' }"],
        ["{ _id: 1, Name: 'p1', Size: { Width: 7 } }", "{ _id: 2, Name: 'p2', Size: { Width: 8 } }"],
        ["{ _id: 1, Name: 'i1' }", "{ _id: 2, Name: 'i2' }"],
        ["{ _id: 1, Name: 'n1', Home: { City: 'Oslo' } }", "{ _id: 2, Name: 'n2', Home: { City: 'Rome' } }"],
        ["{ _id: 1, Name: 'c1', Size: { Width: 7 }, Home: { City: 'Graz', Geo: { Lat: 47 } } }"]
    ];

    private static readonly Dictionary<object, string> Complete = new()
    {
        [(typeof(Person), 1)] = "Oslo/59 t1,t2/2",
        [(typeof(Person), 2)] = "Rome/41 t3/3",
        [(typeof(Person), 3)] = "Bonn/50 t4/4",
        [(typeof(Truck), 1)] = "Kiel/54",
        [(typeof(Carton), 1)] = "Graz/47",
        [(typeof(Parcel), 1)] = "7",
        [(typeof(Parcel), 2)] = "8"
    };

    private readonly TemporaryDatabaseFixture _database;

    public OwnedDataOfEntityInObjectTests(TemporaryDatabaseFixture database)
    {
        _database = database;
        foreach (var (name, documents) in Collections.Zip(Documents))
        {
            var collection = database.MongoDatabase.GetCollection<BsonDocument>(name);
            collection.DeleteMany(FilterDefinition<BsonDocument>.Empty);
            collection.InsertMany(documents.Select(BsonDocument.Parse));
        }
    }

    private Ctx CreateContext()
        => new(new DbContextOptionsBuilder<Ctx>()
            .UseMongoDB(_database.Client, _database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ConfigureWarnings(w => w.Ignore(
                CoreEventId.ManyServiceProvidersCreatedWarning,
                CoreEventId.RowLimitingOperationWithoutOrderByWarning,
                CoreEventId.FirstWithoutOrderByAndFilterWarning,
                // NotIncluding has one, and is only read.
                MongoEventId.OwnedNavigationNotAutoIncluded))
            .Options);

    private static IQueryable<Box<Person>> Boxes(Ctx db)
        => db.People.Select(p => new Box<Person> { N = p.Id, P = p });

    private static string NameOf(Person person)
        => person.Name;

    private static List<Person> SomePeople => [new() { Id = 1 }, new() { Id = 3 }];

    private static Func<Ctx, IEnumerable<object?>> Query<T>(Func<Ctx, IQueryable<T>> query)
        => db => query(db).AsEnumerable().Select(row => (object?)row);

    private static readonly Dictionary<string, Func<Ctx, IEnumerable<object?>>> Refused = new()
    {
        ["Distinct"] = Query(db => Boxes(db).Distinct()),
        ["Concat"] = Query(db => Boxes(db).Concat(Boxes(db))),
        ["Union"] = Query(db => Boxes(db).Union(Boxes(db))),
        ["Intersect"] = Query(db => Boxes(db).Intersect(Boxes(db))),
        ["Except"] = Query(db => Boxes(db).Except(Boxes(db).Where(b => b.N > 2))),
        ["Union, then Concat"] = Query(db => Boxes(db).Union(Boxes(db)).Concat(Boxes(db))),
        ["Concat, then a page"] = Query(db => Boxes(db).Concat(Boxes(db)).Skip(1).Take(2)),
        ["a page, then Distinct"] = Query(db => Boxes(db).Take(2).Distinct()),
        ["Distinct, then a sort"] = Query(db => Boxes(db).Distinct().OrderBy(b => b.N)),
        ["Distinct, then First"] = db => [Boxes(db).Distinct().First()],
        ["Distinct, then Single"] = db => [Boxes(db).Where(b => b.N == 1).Distinct().Single()],
        ["whole entities, then an object"] = Query(db => db.People.Distinct().Select(p => new Box<Person> { P = p }).Distinct()),
        ["Include"] = Query(db => db.People.Include(p => p.Orders).Select(p => new Box<Person> { P = p }).Distinct()),

        ["as object in an object"] = Query(db => db.People.Select(p => new Box<object> { P = p }).Concat(db.People.Select(p => new Box<object> { P = p }))),
        ["nested object"] = Query(db => db.People.Select(p => new Outer<Person> { In = new Box<Person> { P = p } }).Distinct()),
        ["constructor argument in an object"] = Query(db => db.People.Select(p => new Box<CtorBox<Person>> { P = new CtorBox<Person>(p) })
            .Union(db.People.Select(p => new Box<CtorBox<Person>> { P = new CtorBox<Person>(p) }))),

        ["reference"] = Query(db => db.Orders.Select(o => new Box<Person> { P = o.Customer }).Distinct()),
        ["reference in a nested object"] = Query(db => db.Orders.Select(o => new Outer<Person> { In = new Box<Person> { P = o.Customer } }).Distinct()),
        ["reference to the same type"] = Query(db => db.People.Select(p => new Box<Person?> { P = p.Manager }).Distinct()),
        ["outer side of a join"] = Query(db => db.People.Join(db.Orders, p => p.Id, o => o.CustomerId, (p, o) => new Box<Person> { P = p }).Distinct()),
        ["inner side of a join"] = Query(db => db.Orders.Join(db.People, o => o.CustomerId, p => p.Id, (o, p) => new Box<Person> { P = p }).Distinct()),

        ["derived type with owned data"] = Query(db => db.Vehicles.Select(v => new Box<Vehicle> { P = v }).Distinct()),
        ["set operation over a derived type with owned data"] =
            Query(db => db.Vehicles.Select(v => new Box<Vehicle> { P = v }).Concat(db.Vehicles.Select(v => new Box<Vehicle> { P = v })))
    };

    // Refused for another reason. If one of them is answered, it must have the owned data.
    private static readonly Dictionary<string, Func<Ctx, IEnumerable<object?>>> RefusedEarlier = new()
    {
        // The client makes these values (#670).
        ["constructor argument"] = Query(db => db.People.Select(p => new CtorBox<Person>(p)).Distinct()),
        ["record"] = Query(db => db.People.Select(p => new RecordBox<Person>(1, p)).Distinct()),
        ["tuple"] = Query(db => db.People.Select(p => Tuple.Create(1, p)).Distinct()),
        ["value tuple"] = Query(db => db.People.Select(p => new ValueTuple<int, Person>(1, p)).Distinct()),
        ["array"] = Query(db => db.People.Select(p => new object[] { p }).Distinct()),
        ["list"] = Query(db => db.People.Select(p => new List<Person> { p }).Distinct()),
        ["method of the application"] = Query(db => db.People.Select(p => NameOf(p)).Distinct()),

        ["anonymous object, Distinct"] = Query(db => db.People.Select(p => new { P = p }).Distinct()),
        ["anonymous object, Concat"] = Query(db => db.People.Select(p => new { P = p }).Concat(db.People.Select(p => new { P = p }))),
        ["Distinct, then the entity"] = Query(db => Boxes(db).Distinct().Select(b => b.P)),
        ["Concat, then the entity"] = Query(db => Boxes(db).Concat(Boxes(db)).Select(b => b.P)),
        ["Distinct, then a group"] = Query(db => Boxes(db).Distinct().GroupBy(b => b.N).Select(g => g.First())),
        ["Concat of a join"] = Query(db => db.Orders.Join(db.People, o => o.CustomerId, p => p.Id, (o, p) => new Box<Person> { P = p }).Concat(Boxes(db))),
        ["Union of a reference"] = Query(db => db.Orders.Select(o => new Box<Person> { P = o.Customer }).Union(Boxes(db))),
        ["first row of a group"] = Query(db => db.People.GroupBy(p => p.Team).Select(g => g.OrderBy(p => p.Id).First())),
        ["first row of a group in an object"] = Query(db => db.People.GroupBy(p => p.Team).Select(g => new Box<Person> { P = g.First() })),
        ["first row of a group in an object, Distinct"] = Query(db => db.People.GroupBy(p => p.Team).Select(g => new Box<Person> { P = g.First() }).Distinct()),

        // #254
        ["reference, Union"] = Query(db => db.Orders.Select(o => o.Customer).Union(db.People)),
        ["reference, Union the other way around"] = Query(db => db.People.Union(db.Orders.Select(o => o.Customer))),
        ["reference as object, Distinct"] = Query(db => db.Orders.Select(o => (object)o.Customer).Distinct()),
        ["joined entity as object, Distinct"] = Query(db => db.People.Join(db.Orders, p => p.Id, o => o.CustomerId, (p, o) => (object)p).Distinct()),
        ["reference as object, Concat"] = Query(db => db.Orders.Select(o => (object)o.Customer).Concat(db.Orders.Select(o => (object)o.Customer))),
        ["reference as object, Union"] = Query(db => db.Orders.Select(o => (object)o.Customer).Union(db.People.Select(p => (object)p)))
    };

    private static readonly Dictionary<string, (int Entities, Func<Ctx, IEnumerable<object?>> Query)> Answered = new()
    {
        ["entity"] = (3, Query(db => db.People)),
        ["entity, Distinct"] = (3, Query(db => db.People.Distinct())),
        ["entity, Concat"] = (6, Query(db => db.People.Concat(db.People))),
        ["object"] = (3, Query(Boxes)),
        ["page of objects"] = (2, Query(db => Boxes(db).Skip(1).Take(2))),
        ["first object"] = (1, db => [Boxes(db).OrderBy(b => b.N).First()]),
        ["anonymous object"] = (3, Query(db => db.People.Select(p => new { P = p }))),
        ["constructor argument"] = (3, Query(db => db.People.Select(p => new CtorBox<Person>(p)))),
        ["nested object"] = (3, Query(db => db.People.Select(p => new Outer<Person> { In = new Box<Person> { P = p } }))),
        ["array"] = (3, Query(db => db.People.Select(p => new object[] { p }))),
        ["entity and its members"] = (3, Query(db => db.People.Select(p => new { p.Name, p.Home!.City, P = p }))),
        ["entity and its collection"] = (6, Query(db => db.People.Select(p => new { P = p, Orders = p.Orders.ToList() }))),
        ["argument after a property"] = (3, Query(db => db.People.Select(p => new Labeled(p.Name, p)))),
        ["argument after a null test"] = (3, Query(db => db.People.Select(p => new Labeled(p == null, p!)))),
        ["argument after a property of a reference"] = (3, Query(db => db.Orders.Select(o => new Labeled(o.Customer.Name, o.Customer)))),
        // The query reads the name from an entity that it doesn't return.
        ["argument after a property of another entity"] = (2, Query(db => db.People.Select(p => new Labeled(p.Name, p.Manager!)))),
        ["argument after a count of owned objects"] = (3, Query(db => db.People.Select(p => new Labeled(p.Tags.Count, p)))),
        ["argument after values of owned objects"] = (3, Query(db => db.People.Select(p => new Labeled(string.Join(",", p.Tags.Select(t => t.Name)), p)))),
        ["argument after a null test of an owned object"] = (3, Query(db => db.People.Select(p => new Labeled(p.Home == null, p)))),
        ["argument after a null test of owned objects"] = (3, Query(db => db.People.Select(p => new Labeled(p.Tags.Select(t => t == null).ToList(), p)))),
        ["argument after a null test and a value of owned objects"] =
            (3, Query(db => db.People.Select(p => new Labeled(p.Tags.Select(t => t == null ? "" : t.Name).ToList(), p)))),
        // Compared by key (#613): the client makes the entities without their owned data for that, and doesn't track them.
        ["argument after a comparison of entities"] = (3, Query(db => db.People.Select(p => new Labeled(p == p.Manager, p)))),
        ["argument after Equals of entities"] = (3, Query(db => db.Orders.Select(o => new Labeled(o.Customer.Equals(o.Customer.Manager), o.Customer)))),
        ["argument after a search for the entity"] = (3, Query(db => db.People.Select(p => new Labeled(SomePeople.Contains(p), p)))),
        ["argument after a search for another entity"] = (3, Query(db => db.People.Select(p => new Labeled(SomePeople.Contains(p.Manager!), p)))),
        ["argument after a type test of an owned object"] = (3, Query(db => db.People.Select(p => new Labeled(p.Home is Home, p)))),
        ["argument after a type test"] = (2, Query(db => db.Vehicles.Select(v => new Tuple<bool, Vehicle>(v is Truck, v)))),
        ["argument after a property of a derived type"] = (2, Query(db => db.Vehicles.Select(v => new Tuple<string?, Vehicle>((v as Truck)!.Brand, v)))),
        ["argument after a complex property"] = (1, Query(db => db.Cartons.Select(c => new Tuple<Size, Carton>(c.Size, c)))),
        ["argument after a member of a complex property"] = (1, Query(db => db.Cartons.Select(c => new Tuple<int, Carton>(c.Size.Width, c)))),
        ["Include"] = (3, Query(db => db.People.Include(p => p.Orders).Select(p => new Box<Person> { P = p }))),
        ["Include of a reference"] = (3, Query(db => db.Orders.Include(o => o.Customer).Select(o => new Box<Order> { P = o }))),
        ["reference"] = (3, Query(db => db.Orders.Select(o => new Box<Person> { P = o.Customer }))),
        ["reference, Distinct"] = (2, Query(db => db.Orders.Select(o => o.Customer).Distinct())),
        ["both sides of a join"] = (6, Query(db => db.Orders.Join(db.People, o => o.CustomerId, p => p.Id, (o, p) => new { o, p }))),
        ["derived type with owned data"] = (2, Query(db => db.Vehicles.Select(v => new Box<Vehicle> { P = v }))),
        ["without owned data, Distinct"] = (3, Query(db => db.Orders.Select(o => new Box<Order> { P = o }).Distinct())),
        ["derived type without owned data, Distinct"] = (1, Query(db => db.Vehicles.OfType<Bike>().Distinct())),
        ["complex property, Distinct"] = (2, Query(db => db.Parcels.Select(p => new Box<Parcel> { P = p }).Distinct())),
        ["complex property, Concat"] = (4, Query(db => db.Parcels.Select(p => new Box<Parcel> { P = p }).Concat(db.Parcels.Select(p => new Box<Parcel> { P = p })))),
        ["ignored navigation, Distinct"] = (2, Query(db => db.Ignoring.Select(p => new Box<Ignoring> { P = p }).Distinct()))
    };

    public static TheoryData<string, QueryTrackingBehavior> RefusedQueries => Names(Refused.Keys);

    public static TheoryData<string, QueryTrackingBehavior> QueriesRefusedEarlier => Names(RefusedEarlier.Keys);

    public static TheoryData<string, QueryTrackingBehavior> AnsweredQueries => Names(Answered.Keys);

    private static TheoryData<string, QueryTrackingBehavior> Names(IEnumerable<string> names)
    {
        var data = new TheoryData<string, QueryTrackingBehavior>();
        foreach (var name in names)
        {
            data.Add(name, QueryTrackingBehavior.TrackAll);
            data.Add(name, QueryTrackingBehavior.NoTracking);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedQueries))]
    public void Query_that_cannot_read_the_owned_data_is_refused(string name, QueryTrackingBehavior tracking)
    {
        using var db = CreateContext();
        db.ChangeTracker.QueryTrackingBehavior = tracking;

        var message = Assert.Throws<NativeTranslationNotSupportedException>(() => Refused[name](db).ToList()).Message;

        Assert.Contains("without its owned data in '", message);
        Assert.Contains("Select the entity itself, or apply the operator after 'AsEnumerable()'", message);
    }

    [Theory]
    [MemberData(nameof(QueriesRefusedEarlier))]
    public void Query_with_another_limitation_is_refused(string name, QueryTrackingBehavior tracking)
    {
        using var db = CreateContext();
        db.ChangeTracker.QueryTrackingBehavior = tracking;

        Assert.Contains("could not be translated", Assert.ThrowsAny<InvalidOperationException>(() => RefusedEarlier[name](db).ToList()).Message);
    }

    [Theory]
    [MemberData(nameof(AnsweredQueries))]
    public void Entity_has_its_owned_data_and_keeps_it_when_it_is_saved(string name, QueryTrackingBehavior tracking)
    {
        var expected = Stored();
        using (var db = CreateContext())
        {
            db.ChangeTracker.QueryTrackingBehavior = tracking;
            var (count, query) = Answered[name];
            var entities = query(db).SelectMany(EntitiesIn).ToList();

            Assert.Equal(count, entities.Count);
            Assert.All(entities, AssertComplete);

            var tracked = db.ChangeTracker.Entries().Where(e => !e.Metadata.IsOwned()).ToList();
            Assert.Equal(tracking == QueryTrackingBehavior.TrackAll, tracked.Count > 0);
            foreach (var entry in tracked)
            {
                AssertComplete(entry.Entity);
                entry.Property("Name").CurrentValue = "new";
                expected[(entry.Metadata.GetRootType().GetCollectionName(), (int)entry.Property("Id").CurrentValue!)]["Name"] = "new";
            }

            db.SaveChanges();
        }

        Assert.Equal(expected.Select(d => d.Value.ToJson()), Stored().Select(d => d.Value.ToJson()));
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public void Value_beside_an_entity_is_read(QueryTrackingBehavior tracking)
    {
        using var db = CreateContext();
        db.ChangeTracker.QueryTrackingBehavior = tracking;

        Assert.Equal(["ann ", "bob ann", "cat ann"],
            db.People.OrderBy(p => p.Id).Select(p => new Labeled(p.Name, p.Manager!)).ToList().Select(l => $"{l.Label} {l.P?.Name}"));
        Assert.Equal(["False ann", "False bob", "False cat"],
            db.People.OrderBy(p => p.Id).Select(p => new Labeled(p == null, p!)).ToList().Select(l => $"{l.Label} {l.P.Name}"));
        Assert.Equal(["t1,t2", "t3", "t4"],
            db.People.OrderBy(p => p.Id).Select(p => new Labeled(string.Join(",", p.Tags.Select(t => t.Name)), p)).ToList().Select(l => l.Label));
    }

    // By key, although the two are different objects (#613).
    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public void Entity_beside_a_comparison_by_key_is_right(QueryTrackingBehavior tracking)
    {
        using var db = CreateContext();
        db.ChangeTracker.QueryTrackingBehavior = tracking;
        var people = db.People.OrderBy(p => p.Id);
        var ann = new Person { Id = 1 };

        Assert.Equal([false, false, false], people.Select(p => new Labeled(p == p.Manager, p)).ToList().Select(l => l.Label));
        Assert.Equal([true, false, false], people.Select(p => new Labeled(p == ann, p)).ToList().Select(l => l.Label));
        Assert.Equal([false, true, true], people.Select(p => new Labeled(p.Manager == ann, p)).ToList().Select(l => l.Label));
        Assert.Equal([true, false, false], people.Select(p => new Labeled(p.Manager != ann, p)).ToList().Select(l => l.Label));
        Assert.Equal([true, false, true], people.Select(p => new Labeled(SomePeople.Contains(p), p)).ToList().Select(l => l.Label));
        Assert.Equal([false, true, true], people.Select(p => new Labeled(SomePeople.Contains(p.Manager!), p)).ToList().Select(l => l.Label));
        Assert.Equal([true, true, true],
            db.Orders.Join(db.People, o => o.CustomerId, p => p.Id, (o, p) => new { o, p }).Select(x => new Labeled(x.o.Customer == x.p, x.p)).ToList()
                .Select(l => l.Label));
    }

    [Fact]
    public void Entity_that_is_only_compared_by_key_is_not_tracked()
    {
        using var db = CreateContext();
        db.People.Where(p => p.Id == 2).Select(p => new Labeled(p.Manager == p, p)).ToList();

        Assert.Equal(2, Assert.Single(db.ChangeTracker.Entries<Person>()).Entity.Id);
    }

    private sealed class CityComparer : IEqualityComparer<Person>
    {
        public bool Equals(Person? x, Person? y) => x?.Home?.City == y?.Home?.City;

        public int GetHashCode(Person person) => 0;
    }

    // The comparer of the set gets the person with the home.
    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    public void Search_in_a_set_whose_comparer_reads_owned_data_is_right(QueryTrackingBehavior tracking)
    {
        HashSet<Person> people = new([new() { Id = 9, Home = new() { City = "Oslo" } }], new CityComparer());
        using var db = CreateContext();
        db.ChangeTracker.QueryTrackingBehavior = tracking;
        var rows = db.People.OrderBy(p => p.Id);

        Assert.Equal([true, false, false], rows.Select(p => new Labeled(people.Contains(p), p)).ToList().Select(l => l.Label));
        Assert.Equal([false, true, true], rows.Select(p => new Labeled(people.Contains(p.Manager!), p)).ToList().Select(l => l.Label));
    }

    // Which of two entities is compared is known only for the row, so they are read like any other: without their owned data.
    [Fact]
    public void Comparison_of_a_chosen_entity_is_refused()
    {
        using var db = CreateContext();

        Assert.Contains("without its owned data in '",
            Assert.Throws<NativeTranslationNotSupportedException>(
                () => db.People.Select(p => new Labeled((p.Id > 1 ? p.Manager : p) == p, p)).ToList()).Message);
    }

    // A member or method of a struct can't be called on an expression that contains a try block.
    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public void Member_of_a_value_beside_an_entity_is_read(QueryTrackingBehavior tracking)
    {
        using var db = CreateContext();
        db.ChangeTracker.QueryTrackingBehavior = tracking;
        var people = db.People.Where(p => p.ManagerId != null).OrderBy(p => p.Id);

        Assert.Equal([2, 2], people.Select(p => new Tuple<Person, int?>(p, (int?)(p.ManagerId!.Value + 1))).ToList().Select(t => t.Item2));
        Assert.Equal([1, 1], people.Select(p => new Tuple<Person, int>(p, p.ManagerId.GetValueOrDefault())).ToList().Select(t => t.Item2));
        Assert.Equal(["True", "True"], people.Select(p => new Tuple<Person, string>(p, p.ManagerId.HasValue.ToString())).ToList().Select(t => t.Item2));
        Assert.Equal([2, 3], people.Select(p => new Tuple<Person, int>(p, p.Id.GetHashCode())).ToList().Select(t => t.Item2));
    }

    [Fact]
    public void Entity_that_only_a_value_is_read_from_is_not_tracked()
    {
        using var db = CreateContext();
        db.People.Where(p => p.Id == 2).Select(p => new Labeled(p.Name, p.Manager!)).ToList();

        Assert.Equal(1, Assert.Single(db.ChangeTracker.Entries<Person>()).Entity.Id);

        db.ChangeTracker.Clear();
        Assert.All(db.Orders.Select(o => new Tuple<bool, string>(o.Customer is Person, o.Name)).ToList(), row => Assert.True(row.Item1));
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Equal(["annie", "", ""], db.People.OrderBy(p => p.Id).Select(p => p["Nick"]).ToList().Select(n => $"{n}"));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void Entity_after_a_row_that_cannot_be_read_is_tracked()
    {
        var people = _database.MongoDatabase.GetCollection<BsonDocument>(Collections[0]);
        people.UpdateOne(new BsonDocument("_id", 1), new BsonDocument("$set", new BsonDocument("ManagerId", "text")));

        using var db = CreateContext();
        using var rows = db.People.OrderBy(p => p.Id).Select(p => new Labeled(p.ManagerId, p)).AsEnumerable().GetEnumerator();

        Assert.ThrowsAny<Exception>(() => rows.MoveNext());
        Assert.True(rows.MoveNext());
        Assert.Same(rows.Current.P, Assert.Single(db.ChangeTracker.Entries<Person>()).Entity);
    }

    // It returns no entity, but a tracking query keeps every row that it compares.
    [Fact]
    public void Contains_that_would_track_entities_without_owned_data_is_refused()
    {
        using var db = CreateContext();
        var item = new { P = db.People.First(p => p.Id == 2) };

        Assert.Contains("without its owned data in '",
            Assert.Throws<NativeTranslationNotSupportedException>(() => db.People.Select(p => new { P = p }).Contains(item)).Message);
        Assert.False(db.People.AsNoTracking().Select(p => new { P = p }).Contains(item));
    }

    // The application has chosen to load the owned data itself.
    [Fact]
    public void Owned_navigation_without_automatic_include_is_not_expected()
    {
        using var db = CreateContext();
        Assert.Equal(2, db.NotIncluding.AsNoTracking().Select(p => new Box<NotIncluding> { P = p }).Distinct().ToList().Count);
    }

    [Fact]
    public void What_the_message_says_to_write_instead_works()
    {
        var expected = Stored();
        foreach (var person in expected.Where(d => d.Key.Collection == Collections[0]))
            person.Value["Name"] = "new";

        using (var db = CreateContext())
        {
            var boxes = Boxes(db).AsEnumerable().DistinctBy(b => b.P.Id).ToList();
            Assert.Equal(3, boxes.Count);
            Assert.Equal(3, db.People.Distinct().ToList().Count);
            Assert.Equal([false, false, false], db.People.Select(p => new Labeled(p.Id == p.ManagerId, p)).ToList().Select(l => l.Label));
            foreach (var box in boxes)
                box.P.Name = "new";

            db.SaveChanges();
        }

        Assert.Equal(expected.Select(d => d.Value.ToJson()), Stored().Select(d => d.Value.ToJson()));
    }

    private SortedDictionary<(string Collection, int Id), BsonDocument> Stored()
    {
        var stored = new SortedDictionary<(string, int), BsonDocument>();
        foreach (var name in Collections)
        {
            foreach (var document in _database.MongoDatabase.GetCollection<BsonDocument>(name).Find(FilterDefinition<BsonDocument>.Empty).ToList())
                stored.Add((name, document["_id"].AsInt32), document);
        }

        return stored;
    }

    private static void AssertComplete(object entity)
    {
        var (id, text) = entity switch
        {
            Person p => (p.Id, $"{Describe(p.Home)} {string.Join(",", p.Tags.Select(t => t.At is null ? t.Name : $"{t.Name}/{t.At.Lat}"))}"),
            Truck t => (t.Id, Describe(t.Cargo)),
            Parcel p => (p.Id, p.Size.Width.ToString()),
            Carton c => (c.Id, Describe(c.Home)),
            _ => (0, "")
        };

        if (id != 0)
            Assert.Equal(Complete[(entity.GetType(), id)], text);

        static string Describe(Home? home)
            => $"{home?.City}/{home?.Geo?.Lat}";
    }

    private static IEnumerable<object> EntitiesIn(object? value)
        => value switch
        {
            null or string or int => [],
            Person or Order or Vehicle or Parcel or Carton or Ignoring or NotIncluding => [value],
            ITuple tuple => Enumerable.Range(0, tuple.Length).SelectMany(i => EntitiesIn(tuple[i])),
            IEnumerable items => items.Cast<object?>().SelectMany(EntitiesIn),
            _ => value.GetType().GetProperties().SelectMany(p => EntitiesIn(p.GetValue(value)))
        };
}
