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
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Metadata.Conventions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Update;

/// <summary>
/// Owned entities whose foreign key to the owner is only settled after their own key was made: the owner has a composite key or one
/// that is not found by its name, or the owned class has a property for the foreign key (<c>Line.OrderId</c>). The key of an owned
/// entity has to be the owner's, or EF Core takes the owned entity of the second document for a duplicate of the first, leaves it
/// out, and the next save writes that over the stored one (#342).
/// </summary>
public class OwnedEntityKeyTests(TemporaryDatabaseFixture database)
    : IClassFixture<TemporaryDatabaseFixture>
{
    public abstract class Seat
    {
        public int Row { get; set; }
        public int Visits { get; set; }
        public Guest? Guest { get; set; }
        public List<Guest> Waiting { get; set; } = [];
    }

    public class NumberedSeat : Seat
    {
        public int Number { get; set; }
    }

    public class ElementKeySeat : Seat
    {
        public int Code { get; set; }
    }

    public class Guest
    {
        public string Name { get; set; } = null!;
        public Address? Address { get; set; }
        public List<Address> Previous { get; set; } = [];
    }

    public class Address
    {
        public string City { get; set; } = null!;
    }

    public class Order
    {
        public int Id { get; set; }
        public int Visits { get; set; }
        public Line? First { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public int OrderId { get; set; }
        public string Name { get; set; } = null!;
        public Address? Address { get; set; }
    }

    private static readonly Action<ModelBuilder> OrderModel = modelBuilder => modelBuilder.Entity<Order>(order =>
    {
        order.OwnsOne(o => o.First, line => line.OwnsOne(l => l.Address));
        order.OwnsMany(o => o.Lines, line => line.OwnsOne(l => l.Address));
    });

    private static void ConfigureOwned<TSeat>(ModelBuilder modelBuilder)
        where TSeat : Seat
        => modelBuilder.Entity<TSeat>(seat =>
        {
            seat.OwnsOne(s => s.Guest, ConfigureGuest);
            seat.OwnsMany(s => s.Waiting, ConfigureGuest);
        });

    private static void ConfigureGuest<TSeat>(OwnedNavigationBuilder<TSeat, Guest> guest)
        where TSeat : Seat
    {
        guest.OwnsOne(g => g.Address);
        guest.OwnsMany(g => g.Previous);
    }

    private static readonly Action<ModelBuilder> CompositeKeyFirst = modelBuilder =>
    {
        modelBuilder.Entity<NumberedSeat>().HasKey(s => new { s.Row, s.Number });
        ConfigureOwned<NumberedSeat>(modelBuilder);
    };

    private static readonly Action<ModelBuilder> CompositeKeyLast = modelBuilder =>
    {
        ConfigureOwned<NumberedSeat>(modelBuilder);
        modelBuilder.Entity<NumberedSeat>().HasKey(s => new { s.Row, s.Number });
    };

    private static readonly Action<ModelBuilder> ElementKey = modelBuilder =>
    {
        ConfigureOwned<ElementKeySeat>(modelBuilder);
        modelBuilder.Entity<ElementKeySeat>(seat =>
        {
            seat.HasKey(s => s.Code);
            seat.Property(s => s.Code).HasElementName("_id");
        });
    };

    private static NumberedSeat CreateNumbered(int number) => new() { Row = 1, Number = number };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Saving_another_property_keeps_owned_entities_with_composite_key(bool keyFirst)
        => SavingAnotherPropertyKeepsOwnedEntities(CreateNumbered, keyFirst ? CompositeKeyFirst : CompositeKeyLast, NumberedKey, keyFirst);

    [Fact]
    public void Saving_another_property_keeps_owned_entities_with_key_mapped_to_id_element()
        => SavingAnotherPropertyKeepsOwnedEntities(
            number => new ElementKeySeat { Code = number }, ElementKey, number => new BsonDocument("ElementKeySeatCode", number));

    private void SavingAnotherPropertyKeepsOwnedEntities<TSeat>(
        Func<int, TSeat> create, Action<ModelBuilder> model, Func<int, BsonDocument> ownerKey, bool keyFirst = false)
        where TSeat : Seat
    {
        var collection = database.NewCollection<TSeat>(values: [typeof(TSeat).Name, keyFirst]);
        foreach (var number in new[] { 1, 2 })
        {
            using var db = SingleEntityDbContext.Create<TSeat>(collection, model);
            db.Add(Fill(create(number), number));
            db.SaveChanges();
        }

        var before = Stored(collection);
        Assert.Equal(ExpectedGuest(1, ownerKey(1)), before[0]["Guest"]);
        Assert.Equal(ExpectedGuest(2, ownerKey(2)), before[1]["Guest"]);
        Assert.Equal(new BsonArray { ExpectedGuest(21, ownerKey(2)), ExpectedGuest(22, ownerKey(2)) }, before[1]["Waiting"]);

        using (var db = SingleEntityDbContext.Create<TSeat>(collection, model))
        {
            var seats = db.Entities.ToList();
            Assert.Equal(["guest 1", "guest 2"], seats.Select(s => s.Guest?.Name).Order());
            Assert.All(seats, s => Assert.Equal(2, s.Waiting.Count));
            seats.ForEach(s => s.Visits++);
            db.SaveChanges();
        }

        foreach (var document in before)
        {
            document["Visits"] = 1;
        }

        Assert.Equal(before, Stored(collection));
    }

    [Fact]
    public void Can_add_and_change_owned_entities_of_several_owners_in_one_save()
    {
        var collection = database.NewCollection<NumberedSeat>();
        using (var db = SingleEntityDbContext.Create<NumberedSeat>(collection, CompositeKeyFirst))
        {
            db.AddRange(Fill(CreateNumbered(1), 1), Fill(CreateNumbered(2), 2));
            db.SaveChanges();
        }

        using (var db = SingleEntityDbContext.Create<NumberedSeat>(collection, CompositeKeyFirst))
        {
            var second = db.Entities.OrderBy(s => s.Number).ToList()[1];
            second.Guest!.Address!.City = "changed";
            second.Waiting.RemoveAt(0);
            second.Waiting.Add(CreateGuest(3));
            db.SaveChanges();
        }

        var stored = Stored(collection);
        Assert.Equal(ExpectedGuest(1, NumberedKey(1)), stored[0]["Guest"]);
        Assert.Equal(new BsonArray { ExpectedGuest(11, NumberedKey(1)), ExpectedGuest(12, NumberedKey(1)) }, stored[0]["Waiting"]);
        Assert.Equal("changed", stored[1]["Guest"]["Address"]["City"]);
        Assert.Equal(new BsonArray { ExpectedGuest(22, NumberedKey(2)), ExpectedGuest(3, NumberedKey(2)) }, stored[1]["Waiting"]);
    }

    // Versions with the bug also stored the wrong key inside the owned entity.
    [Fact]
    public void Reads_and_saves_documents_that_hold_the_old_internal_values()
    {
        var collection = database.NewCollection<NumberedSeat>();
        collection.Insert(
            new[] { 1, 2 }.Select(number => new BsonDocument
            {
                { "_id", new BsonDocument { { "Row", 1 }, { "Number", number } } },
                { "Visits", 0 },
                {
                    "Guest", new BsonDocument
                    {
                        { "NumberedSeatTempId", 0 },
                        { "Name", "guest " + number },
                        { "NumberedSeatNumber", number },
                        { "NumberedSeatRow", 1 },
                        { "Address", BsonNull.Value },
                        { "Previous", new BsonArray() }
                    }
                },
                { "Waiting", new BsonArray() }
            }).ToArray());

        using (var db = SingleEntityDbContext.Create<NumberedSeat>(collection, CompositeKeyFirst))
        {
            var seats = db.Entities.OrderBy(s => s.Number).ToList();
            Assert.Equal(["guest 1", "guest 2"], seats.Select(s => s.Guest?.Name));
            seats[1].Visits++;
            db.SaveChanges();
        }

        var stored = Stored(collection);
        Assert.Equal(1, stored[1]["Visits"]);
        Assert.Equal("guest 2", stored[1]["Guest"]["Name"]);
        Assert.False(stored[1]["Guest"].AsBsonDocument.Contains("NumberedSeatTempId"));
        Assert.Equal(NumberedKey(2).Elements, stored[1]["Guest"].AsBsonDocument.Elements.Where(e => e.Name.StartsWith("NumberedSeat")));
    }

    // EnsureCreated of versions with the bug made this index. Without values in the owned entities a second owner would be a duplicate.
    [Fact]
    public void Can_add_owners_when_an_earlier_version_indexed_the_foreign_key_and_query_by_it()
    {
        var collection = database.NewCollection<NumberedSeat>();
        database.MongoDatabase.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName).Indexes.CreateOne(
            new CreateIndexModel<BsonDocument>(
                "{ 'Guest.NumberedSeatRow' : 1, 'Guest.NumberedSeatNumber' : 1 }", new CreateIndexOptions { Unique = true }));

        using var db = SingleEntityDbContext.Create<NumberedSeat>(collection, CompositeKeyFirst);
        db.AddRange(Fill(CreateNumbered(1), 1), Fill(CreateNumbered(2), 2));
        db.SaveChanges();

        Assert.Equal([2], db.Entities.Where(s => EF.Property<int>(s.Guest!, "NumberedSeatNumber") == 2).Select(s => s.Number));
        Assert.Equal([2], db.Entities.Where(s => s.Waiting.Any(g => EF.Property<int>(g, "NumberedSeatNumber") == 2)).Select(s => s.Number));
    }

    public class Parcel
    {
        public int Id { get; set; }
        public Box Box { get; set; } = null!;
    }

    public class Box
    {
        public int ParcelId { get; set; }
        public List<Item> Items { get; set; } = [];
    }

    // BoxParcelId is the name that EF Core looks for once ParcelId is the key of Box.
    public class Item
    {
        public int BoxParcelId { get; set; }
        public string Name { get; set; } = null!;
    }

    [Fact]
    public void Property_of_a_nested_owned_entity_is_not_taken_for_a_foreign_key()
    {
        var collection = database.NewCollection<Parcel>();
        collection.Insert(
            BsonDocument.Parse(
                "{ _id : 1, Box : { ParcelId1 : 0, ParcelId : 1, Items : [{ BoxParcelId : 101, Name : 'a' }, { BoxParcelId : 102, Name : 'b' }] } }"));

        using (var db = SingleEntityDbContext.Create<Parcel>(
            collection, modelBuilder => modelBuilder.Entity<Parcel>().OwnsOne(p => p.Box, box => box.OwnsMany(b => b.Items))))
        {
            db.Entities.Single().Box.Items[0].Name = "changed";
            db.SaveChanges();
        }

        Assert.Equal(
            BsonDocument.Parse(
                "{ ParcelId : 1, Items : [{ BoxParcelId : 101, Name : 'changed' }, { BoxParcelId : 102, Name : 'b' }] }"),
            Stored(collection).Single()["Box"]);
    }

    [Fact]
    public void Can_save_nested_owned_collections_with_composite_key_and_camel_case_names()
    {
        var collection = database.NewCollection<NumberedSeat>();
        SingleEntityDbContext<NumberedSeat> CreateContext()
            => SingleEntityDbContext.Create<NumberedSeat>(
                collection, CompositeKeyFirst, conventions => conventions.Conventions.Add(_ => new CamelCaseElementNameConvention()));

        using (var db = CreateContext())
        {
            db.AddRange(Fill(CreateNumbered(1), 1), Fill(CreateNumbered(2), 2));
            db.SaveChanges();
        }

        var guest = Stored(collection)[1]["waiting"][1].AsBsonDocument;
        Assert.Equal(["numberedSeatRow", "numberedSeatNumber", "name", "address", "previous"], guest.Names);
        Assert.Equal(new BsonDocument("city", "second 22"), guest["previous"][1]);

        using (var db = CreateContext())
        {
            Assert.Equal([2], db.Entities.Where(s => EF.Property<int>(s.Guest!, "NumberedSeatNumber") == 2).Select(s => s.Number));
            var second = db.Entities.OrderBy(s => s.Number).ToList()[1];
            Assert.Equal(["second 21", "second 22"], second.Waiting.Select(g => g.Previous[1].City));
        }
    }

    // Line.OrderId is the foreign key by convention, and stays stored although it is now part of the key of Line.
    [Fact]
    public void Saving_another_property_keeps_owned_entities_that_have_a_foreign_key_property()
    {
        var collection = database.NewCollection<Order>();
        using (var db = SingleEntityDbContext.Create<Order>(collection, OrderModel))
        {
            db.AddRange(CreateOrder(1), CreateOrder(2));
            db.SaveChanges();
        }

        var before = Stored(collection);
        Assert.Equal([ExpectedOrder(1), ExpectedOrder(2)], before);

        using (var db = SingleEntityDbContext.Create<Order>(collection, OrderModel))
        {
            var orders = db.Entities.ToList();
            Assert.All(orders, o => Assert.Equal([o.Id, o.Id, o.Id], o.Lines.Append(o.First!).Select(l => l.OrderId)));
            orders.ForEach(o => o.Visits++);
            db.SaveChanges();
        }

        before.ForEach(document => document["Visits"] = 1);
        Assert.Equal(before, Stored(collection));
    }

    [Fact]
    public void Can_query_a_foreign_key_property_of_an_owned_entity()
    {
        var collection = database.NewCollection<Order>();
        collection.Insert(ExpectedOrder(1), ExpectedOrder(2), ExpectedOrder(3));

        using var db = SingleEntityDbContext.Create<Order>(collection, OrderModel);

        Assert.Equal([2], db.Entities.Where(o => o.First!.OrderId == 2).Select(o => o.Id));
        Assert.Equal([2], db.Entities.Where(o => o.Lines.Any(l => l.OrderId == 2)).Select(o => o.Id));
        Assert.Equal([2, 3], db.Entities.Where(o => o.First!.OrderId > 1).OrderBy(o => o.First!.OrderId).Select(o => o.First!.OrderId));
        Assert.Equal([1, 1, 2, 2, 3, 3], db.Entities.SelectMany(o => o.Lines).Select(l => l.OrderId).ToList().Order());
        Assert.Equal(
            ["line 21/2", "line 22/2"],
            db.Entities.AsNoTracking().Single(o => o.Id == 2).Lines.Select(l => l.Name + "/" + l.OrderId));
    }

    [Fact]
    public void Can_query_a_foreign_key_property_of_an_owned_entity_with_camel_case_names()
    {
        var collection = database.NewCollection<Order>();
        SingleEntityDbContext<Order> CreateContext()
            => SingleEntityDbContext.Create<Order>(
                collection, OrderModel, conventions => conventions.Conventions.Add(_ => new CamelCaseElementNameConvention()));

        using (var db = CreateContext())
        {
            db.AddRange(CreateOrder(1), CreateOrder(2));
            db.SaveChanges();
        }

        Assert.Equal(["orderId", "name", "address"], Stored(collection)[1]["first"].AsBsonDocument.Names);
        using (var db = CreateContext())
        {
            Assert.Equal([2], db.Entities.Where(o => o.Lines.Any(l => l.OrderId == 2)).Select(o => o.Id));
        }
    }

    private static T Echo<T>(T value) => value;

    private static Action<DbContextOptionsBuilder> UseProvider(MongoQueryProvider queryProvider)
        => options =>
        {
            options.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(options).UseQueryProvider(queryProvider);
        };

    // An entity takes the value from its owner. A query that reads only the property has no owner at hand.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void Can_project_a_foreign_key_property_of_an_owned_entity(MongoQueryProvider queryProvider)
    {
        var collection = database.NewCollection<Order>(values: queryProvider);
        collection.Insert(ExpectedOrder(1), ExpectedOrder(2));

        using var db = SingleEntityDbContext.Create<Order>(collection, OrderModel, optionsBuilderAction: UseProvider(queryProvider));
        var orders = db.Entities.OrderBy(o => o.Id);

        Assert.Equal([1, 2], orders.Select(o => new { o, X = o.First!.OrderId }).ToList().Select(r => r.X));
        Assert.Equal([1, 2], orders.AsNoTracking().Select(o => new { o.First, X = o.First!.OrderId }).ToList().Select(r => r.X));
        Assert.Equal([[1, 1], [2, 2]], orders.AsNoTracking().Select(o => o.Lines.Select(l => l.OrderId).ToList()).ToList());
        if (queryProvider != MongoQueryProvider.DriverLinq)
        {
            Assert.Equal([1, 2], orders.Select(o => Echo(o.First!.OrderId)).ToList());
            Assert.Equal([1, 2], orders.Select(o => Echo(EF.Property<int>(o.First!, "OrderId"))).ToList());
        }
    }

    public class Trip
    {
        public string Id { get; set; } = null!;
        public Stop? First { get; set; }
    }

    public class Stop
    {
        public string TripId { get; set; } = null!;
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.DriverLinq)]
    public void Distinct_foreign_key_property_is_null_for_an_owner_without_the_owned_entity(MongoQueryProvider queryProvider)
    {
        var collection = database.NewCollection<Trip>(values: queryProvider);
        using var db = SingleEntityDbContext.Create<Trip>(
            collection, modelBuilder => modelBuilder.Entity<Trip>().OwnsOne(t => t.First), optionsBuilderAction: UseProvider(queryProvider));
        db.AddRange(new Trip { Id = "a", First = new Stop() }, new Trip { Id = "b" });
        db.SaveChanges();

        Assert.Equal([null, "a"], db.Entities.Select(t => t.First!.TripId).Distinct().ToList().Order());
    }

    public class Table
    {
        public int Row { get; set; }
        public int Number { get; set; }
        public List<Tag> Tags { get; set; } = [];
        public List<Note> Notes { get; set; } = [];
    }

    public class Tag
    {
        public int TableRow { get; set; }
        public int TableNumber { get; set; }
        public string Text { get; set; } = null!;
    }

    public class Note
    {
        public string Text { get; set; } = null!;
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    public void Can_query_the_items_of_an_owned_collection_of_an_owner_with_composite_key(QueryTrackingBehavior tracking)
    {
        var collection = database.NewCollection<Table>(values: tracking);
        using var db = SingleEntityDbContext.Create<Table>(collection, modelBuilder => modelBuilder.Entity<Table>(table =>
        {
            table.HasKey(t => new { t.Row, t.Number });
            table.OwnsMany(t => t.Tags);
            table.OwnsMany(t => t.Notes);
        }));
        db.AddRange(
            new[] { 1, 2 }.Select(number => new Table
            {
                Row = 7,
                Number = number,
                Tags = [new Tag { Text = "first " + number }, new Tag { Text = "second " + number }],
                Notes = [new Note { Text = "note " + number }]
            }));
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var tables = db.Entities.AsTracking(tracking).OrderBy(t => t.Number);
        if (tracking == QueryTrackingBehavior.NoTracking)
        {
            Assert.Equal(
                ["7/1/first 1", "7/1/second 1", "7/2/first 2", "7/2/second 2"],
                tables.SelectMany(t => t.Tags).ToList().Select(t => $"{t.TableRow}/{t.TableNumber}/{t.Text}"));
            Assert.Equal(["note 1", "note 2"], tables.SelectMany(t => t.Notes).ToList().Select(n => n.Text));
        }

        Assert.Equal([1, 1, 2, 2], tables.SelectMany(t => t.Tags).Select(t => t.TableNumber).ToList());
        Assert.Equal([1, 2], tables.SelectMany(t => t.Notes).Select(n => EF.Property<int>(n, "TableNumber")).ToList());
        Assert.Equal([[1], [2]], tables.Select(t => t.Notes.Select(n => EF.Property<int>(n, "TableNumber")).ToList()).ToList());
        Assert.Equal([2], tables.Where(t => t.Notes.Any(n => EF.Property<int>(n, "TableNumber") == 2)).Select(t => t.Number).ToList());
    }

    // The first is what versions with the bug stored. Any other program can leave the property out, or at its default.
    [Theory]
    [InlineData("{ OrderId1 : 0, Name : 'x', OrderId : 2, Address : null }")]
    [InlineData("{ Name : 'x', OrderId : 0, Address : null }")]
    [InlineData("{ Name : 'x', Address : null }")]
    public void Owned_entity_belongs_to_the_owner_it_is_stored_in(string line)
    {
        var collection = database.NewCollection<Order>(values: line.Length);
        var stored = BsonDocument.Parse(line);
        collection.Insert(
            ExpectedOrder(1),
            new BsonDocument { { "_id", 2 }, { "Visits", 0 }, { "First", stored }, { "Lines", new BsonArray { stored, stored } } });

        using (var db = SingleEntityDbContext.Create<Order>(collection, OrderModel))
        {
            var second = db.Entities.OrderBy(o => o.Id).ToList()[1];
            Assert.Equal(["x/2", "x/2", "x/2"], second.Lines.Append(second.First!).Select(l => l.Name + "/" + l.OrderId));
            second.Visits++;
            db.SaveChanges();
        }

        var expected = new BsonDocument { { "OrderId", 2 }, { "Name", "x" }, { "Address", BsonNull.Value } };
        var saved = Stored(collection)[1];
        Assert.Equal(1, saved["Visits"]);
        Assert.Equal(expected, saved["First"]);
        Assert.Equal(new BsonArray { expected, expected }, saved["Lines"]);
    }

    private static Order CreateOrder(int id)
        => new() { Id = id, First = CreateLine(id), Lines = [CreateLine(id * 10 + 1), CreateLine(id * 10 + 2)] };

    private static Line CreateLine(int number)
        => new() { Name = "line " + number, Address = new Address { City = "city " + number } };

    private static BsonDocument ExpectedOrder(int id)
        => new()
        {
            { "_id", id },
            { "Visits", 0 },
            { "First", ExpectedLine(id, id) },
            { "Lines", new BsonArray { ExpectedLine(id, id * 10 + 1), ExpectedLine(id, id * 10 + 2) } }
        };

    private static BsonDocument ExpectedLine(int orderId, int number)
        => new()
        {
            { "OrderId", orderId },
            { "Name", "line " + number },
            { "Address", new BsonDocument("City", "city " + number) }
        };

    private static TSeat Fill<TSeat>(TSeat seat, int number)
        where TSeat : Seat
    {
        seat.Guest = CreateGuest(number);
        seat.Waiting = [CreateGuest(number * 10 + 1), CreateGuest(number * 10 + 2)];
        return seat;
    }

    private static Guest CreateGuest(int number)
        => new()
        {
            Name = "guest " + number,
            Address = new Address { City = "city " + number },
            Previous = [new Address { City = "first " + number }, new Address { City = "second " + number }]
        };

    // The owner's key is stored in the owned entity too. It always has been, when it was not the key of the owned entity.
    private static BsonDocument NumberedKey(int number)
        => new() { { "NumberedSeatRow", 1 }, { "NumberedSeatNumber", number } };

    private static BsonDocument ExpectedGuest(int number, BsonDocument ownerKey)
        => new(ownerKey)
        {
            { "Name", "guest " + number },
            { "Address", new BsonDocument("City", "city " + number) },
            { "Previous", new BsonArray { new BsonDocument("City", "first " + number), new BsonDocument("City", "second " + number) } }
        };

    private static List<BsonDocument> Stored(TestCollection collection)
        => collection.FindAll().OrderBy(d => d["_id"]).ToList();
}
