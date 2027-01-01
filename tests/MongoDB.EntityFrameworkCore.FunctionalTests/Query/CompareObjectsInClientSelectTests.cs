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
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Comparisons in the part of a <c>Select</c> that the client evaluates (#613). The query makes new objects, so entities are compared by their keys, and owned
/// objects and complex values by their contents, as on the server.
/// </summary>
public class CompareObjectsInClientSelectTests(CompareObjectsInClientSelectTests.Fixture fixture) : IClassFixture<CompareObjectsInClientSelectTests.Fixture>
{
    public class Pet
    {
        public int Id { get; set; }
    }

    public class Dog : Pet;

    public class Cat : Pet;

    // The key is stored as text.
    public class Owner
    {
        public int Id { get; set; }
    }

    // The key is null in one that isn't saved.
    public class Badge
    {
        public string Id { get; set; } = null!;
    }

    public class Seat
    {
        public int Row { get; set; }
        public int Number { get; set; }
    }

    // Has an `==` and an `Equals` that compare every member.
    public record Room(int Id, string? Name);

    public class Tag
    {
        public string? Text { get; set; }
    }

    public class Point
    {
        public int X { get; set; }
    }

    public class Address
    {
        public string? City { get; set; }
        public int[] Floors { get; set; } = [];
    }

    // Has other owned objects in it.
    public class Place
    {
        public string? City { get; set; }
        public Point? Point { get; set; }
        public List<Tag> Tags { get; set; } = [];
    }

    // Equal if the name is, whatever the case.
    public class Label
    {
        public string Name { get; set; } = "";
        public override bool Equals(object? obj) => obj is Label label && string.Equals(label.Name, Name, StringComparison.OrdinalIgnoreCase);
        public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Name);
    }

    public class Size
    {
        public int Width { get; set; }
    }

    public class Visit
    {
        public int Id { get; set; }
        public int? PetId { get; set; }
        public Pet? Pet { get; set; }
        public int? OtherId { get; set; }
        public Pet? Other { get; set; }
        public int? OwnerId { get; set; }
        public Owner? Owner { get; set; }
        public string? BadgeId { get; set; }
        public Badge? Badge { get; set; }
        public int? RoomId { get; set; }
        public Room? Room { get; set; }
        public Address? Home { get; set; }
        public Address? Work { get; set; }
        public Place? Place { get; set; }
        public Label Label { get; set; } = null!;
        public Size Size { get; set; } = null!;
        public Size Limit { get; set; } = null!;
    }

    public class Hidden
    {
        public string? Name { get; set; }
        public Hidden? Next { get; set; }
    }

    public record Row(int Id, bool Value);

    public class Box(bool value)
    {
        public bool Value { get; } = value;
    }

    private static T Keep<T>(T value) => value;

    // Visit 1: pet 1, the same twice. 2: a cat and a dog. 3: a pet that isn't there. 4: nothing.
    private static Dog NewRex() => new() { Id = 1 };

    private static Address Home(string? city = "A", params int[] floors)
        => new() { City = city, Floors = floors };

    [Fact]
    public void A_reference_and_a_captured_entity()
    {
        var rex = NewRex();
        Pet? none = null;
        Pet pet = new() { Id = 1 };
        Dog catsKey = new() { Id = 2 };

        Check([1], v => v.Pet == rex);
        Check([2, 3, 4], v => v.Pet != rex);
        Check([1], v => rex == v.Pet);
        Check([1], v => v.Pet == pet);
        Check([1], v => Equals(v.Pet, rex));
        Check([1], v => Equals(rex, v.Pet));
        Check([1], v => rex.Equals(v.Pet));
        Check([2, 3, 4], v => !(v.Pet == rex));
        Check([3, 4], v => v.Pet == none);
        Check([1, 2], v => v.Pet != none);
        Check([3, 4], v => v.Pet == null);
        Check([2], v => v.Pet == catsKey);
        Check([3, 4], v => (v.Pet as Cat) == (v.Other as Cat) && v.Pet == none);
        Check([1], v => v.Pet == new Pet { Id = 1 });
        // An entity that isn't saved yet.
        Check([], v => v.Pet == new Pet());
        Check([1, 3], v => v.Pet == rex || v.Id == 3);
    }

    [Fact]
    public void Two_references()
    {
        Check([1, 3, 4], v => v.Pet == v.Other);
        Check([2], v => v.Pet != v.Other);
        Check([1, 3, 4], v => Equals(v.Pet, v.Other));
    }

    [Fact]
    public void A_list_and_a_reference()
    {
        var rex = NewRex();
        List<Pet?> pets = [rex, new Cat { Id = 9 }];
        List<Pet?> withNull = [null, new Pet { Id = 2 }];
        Pet?[] array = [rex];
        HashSet<Pet?> set = [rex];
        ICollection<Pet?> collection = pets;

        Check([1], v => pets.Contains(v.Pet));
        Check([2, 3, 4], v => !pets.Contains(v.Pet));
        Check([2, 3, 4], v => withNull.Contains(v.Pet));
        Check([1], v => array.Contains(v.Pet));
        Check([1], v => set.Contains(v.Pet));
        Check([1], v => collection.Contains(v.Pet));
        Check([], v => new List<Pet?>().Contains(v.Pet));
    }

    [Fact]
    public void Keys_of_other_kinds()
    {
        Owner owner = new() { Id = 1 };
        Badge badge = new() { Id = "b1" }, unsaved = new();
        List<Badge?> badges = [badge, unsaved], onlyUnsaved = [unsaved];

        Check([1], v => v.Owner == owner);
        Check([1], v => v.Badge == badge);
        Check([], v => v.Badge == unsaved);
        Check([1, 2, 3, 4], v => v.Badge != unsaved);
        Check([1], v => badges.Contains(v.Badge));
        Check([], v => onlyUnsaved.Contains(v.Badge));
    }

    [Fact]
    public void A_composite_key()
    {
        Seat seat = new() { Row = 1, Number = 2 }, otherSeat = new() { Row = 1, Number = 3 };
        List<Seat> seats = [otherSeat, seat];
        using var db = fixture.CreateContext();

        var rows = db.Set<Seat>().OrderBy(s => s.Row)
            .Select(s => new { Seat = Keep(s), Same = s == seat, Other = s == otherSeat, InList = seats.Contains(s) }).ToList();

        Assert.Equal([true, false], rows.Select(r => r.Same));
        Assert.Equal([false, false], rows.Select(r => r.Other));
        Assert.Equal([true, false], rows.Select(r => r.InList));
    }

    // As in a filter: also an entity type with an `==` of its own is compared by the key.
    [Fact]
    public void An_entity_type_that_is_a_record()
    {
        Room room = new(1, "another name");
        List<Room?> rooms = [room];

        Check([1], v => v.Room == room);
        Check([2, 3, 4], v => v.Room != room);
        Check([1], v => Equals(v.Room, room));
        Check([1], v => rooms.Contains(v.Room));
    }

    [Fact]
    public void Owned_objects()
    {
        Address? none = null;
        var same = Home("A", 1, 2);
        List<Address?> homes = [Home("B"), same];
        List<Address?> withNull = [null];

        Check([1], v => v.Home == same, owned: true);
        Check([2, 3, 4], v => v.Home != same, owned: true);
        Check([1], v => Equals(v.Home, same), owned: true);
        Check([1], v => v.Home == new Address { City = "A", Floors = new[] { 1, 2 } }, owned: true);
        Check([1, 4], v => v.Home == v.Work, owned: true);
        Check([2, 3], v => v.Home != v.Work, owned: true);
        Check([4], v => v.Home == none, owned: true);
        Check([1, 2], v => homes.Contains(v.Home), owned: true);
        Check([4], v => withNull.Contains(v.Home), owned: true);
    }

    // Each differs from the home of visit 1 in one thing.
    [Fact]
    public void Owned_objects_with_different_contents()
    {
        foreach (var other in (Address[])[Home("a", 1, 2), Home(null, 1, 2), Home("A", 1, 3), Home("A", 2, 1), Home("A", 1), Home("A")])
        {
            Check([], v => v.Home == other && v.Id == 1, owned: true);
            Check([1], v => v.Home != other && v.Id == 1, owned: true);
        }
    }

    // EF Core loads an object that is only compared without the owned objects in it, so equal ones would be different.
    [Fact]
    public void Owned_objects_that_have_others_in_them_are_refused()
    {
        Place place = new() { City = "A" };
        using var db = fixture.CreateContext();
        var visits = db.Visits.AsNoTracking();

        Assert.Throws<NativeTranslationNotSupportedException>(() => visits.Select(v => new Box(Keep(v.Place == place))).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => visits.Select(v => new Box(Keep(Equals(v.Place, place)))).ToList());
        Assert.Equal(3, visits.Select(v => new Box(Keep(v.Place == null))).ToList().Count(b => b.Value));

        // What the message advises.
        int? x = 1;
        Assert.Equal(1, visits.Select(v => new Box(Keep(v.Place!.City == place.City && (int?)v.Place.Point!.X == x))).ToList().Count(b => b.Value));
        Assert.Equal(
            [1],
            visits.Select(v => new { v.Id, v.Place }).AsEnumerable()
                .Where(r => r.Place is { City: "A", Point.X: 1 } && r.Place.Tags.Select(t => t.Text).SequenceEqual(["x", "y"])).Select(r => r.Id));
    }

    [Fact]
    public void An_owned_type_with_its_own_Equals_keeps_it()
    {
        Label label = new() { Name = "ONE" }, exact = new() { Name = "one" };
        List<Label> labels = [label];

        Check([1], v => Equals(v.Label, label), owned: true);
        Check([1], v => labels.Contains(v.Label), owned: true);
        // It has no `==`, so that compares the contents, as in a filter.
        Check([1], v => v.Label == exact, owned: true);
        Check([], v => v.Label == label, owned: true);
    }

    [Fact]
    public void Complex_values()
    {
        Size size = new() { Width = 1 };

        Check([1, 2], v => v.Size == size);
        Check([3, 4], v => v.Size != size);
        Check([1, 3], v => v.Size == v.Limit);
        Check([1, 2], v => Equals(v.Size, size));
    }

    [Fact]
    public void Inside_a_lambda_that_the_client_runs()
    {
        var rex = NewRex();
        List<Pet?> pets = [rex, new Cat { Id = 9 }];
        List<Address> homes = [Home("B"), Home("A", 1, 2)];
        using var db = fixture.CreateContext();
        var visits = db.Visits.AsNoTracking().OrderBy(v => v.Id);

        Assert.Equal([1], visits.Select(v => new { v.Id, v.Pet, Any = pets.Any(p => p == v.Pet) }).ToList().Where(r => r.Any).Select(r => r.Id));
        Assert.Equal([1, 2], visits.Select(v => new { v.Id, v.Home, Any = homes.Any(h => h == v.Home) }).ToList().Where(r => r.Any).Select(r => r.Id));
    }

    [Fact]
    public void A_choice_between_entities()
    {
        var rex = NewRex();
        using var db = fixture.CreateContext();
        Assert.Equal(
            [1, 1, null, null],
            db.Visits.OrderBy(v => v.Id).Select(v => v.Pet == rex ? v.Pet : v.Other).ToList().Select(p => p?.Id));
    }

    [Fact]
    public void In_a_compiled_query_the_parameter_counts()
    {
        var rex = NewRex();
        var query = EF.CompileQuery((Context db, Pet? pet) => db.Visits.Select(v => new Row(v.Id, v.Pet == pet)));
        using var db = fixture.CreateContext();

        Assert.Equal([1], query(db, rex).ToList().Where(r => r.Value).Select(r => r.Id));
        Assert.Equal([2], query(db, new Cat { Id = 2 }).ToList().Where(r => r.Value).Select(r => r.Id));
        Assert.Equal([3, 4], query(db, null).ToList().Where(r => r.Value).Select(r => r.Id).Order());
    }

    [Fact]
    public void ReferenceEquals_asks_for_the_instance()
    {
        var rex = NewRex();
        using var db = fixture.CreateContext();
        Assert.All(db.Visits.AsNoTracking().Select(v => new { v.Pet, Same = ReferenceEquals(v.Pet, rex) }).ToList(), r => Assert.False(r.Same));
    }

    [Fact]
    public void An_entity_without_a_property_for_its_key_is_refused()
    {
        Hidden hidden = new();
        using var db = fixture.CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Hidden.Select(h => new Box(h.Next == hidden)).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Hidden.Select(h => new Box(h.Next != h)).ToList());
        Assert.Equal([false, true], db.Hidden.OrderBy(h => h.Name).Select(h => new Box(h.Next == null)).ToList().Select(b => b.Value));

        // What the message advises.
        var key = 2;
        Assert.Equal([true, false], db.Hidden.OrderBy(h => h.Name).Select(h => new Box(EF.Property<int?>(h, "NextKey") == key)).ToList().Select(b => b.Value));
        Assert.Equal(
            [false, true],
            db.Hidden.Include(h => h.Next).OrderBy(h => h.Name).AsEnumerable().Select(h => h.Next == null || h.Next == h));
    }

    // In each kind of row, tracked and not, and with the entities beside it, so that both the server and the client evaluate the comparison.
    private void Check(int[] expected, Expression<Func<Visit, bool>> comparison, bool owned = false)
    {
        // EF Core doesn't track an owned object without its owner.
        foreach (var tracking in (QueryTrackingBehavior[])(owned
                     ? [QueryTrackingBehavior.NoTracking]
                     : [QueryTrackingBehavior.TrackAll, QueryTrackingBehavior.NoTracking, QueryTrackingBehavior.NoTrackingWithIdentityResolution]))
        {
            using var db = fixture.CreateContext();
            var visits = db.Visits.AsTracking(tracking);

            Assert.Equal(expected, Ids(visits.Select(With((id, value) => new Row(id, value), comparison))));
            Assert.Equal(expected, Ids(visits.Select(With((id, value) => new Row(id, Keep(value)), comparison))));
            Assert.Equal(expected, Ids(visits.Select(With((id, value) => new Row(id, value ? true : false), comparison))));
            Assert.Equal(expected, Ids(visits.Select(With((id, value) => new Row(id, (value ? "y" : "n") == "y"), comparison))));
            Assert.Equal(expected.Length, visits.Select(With((_, value) => new Box(value), comparison)).ToList().Count(b => b.Value));
        }
    }

    private static IEnumerable<int> Ids(IQueryable<Row> rows)
        => rows.ToList().Where(r => r.Value).Select(r => r.Id).Order();

    private static Expression<Func<Visit, T>> With<T>(Expression<Func<int, bool, T>> row, Expression<Func<Visit, bool>> comparison)
    {
        var visit = comparison.Parameters[0];
        return Expression.Lambda<Func<Visit, T>>(
            new Replacer(new() { [row.Parameters[0]] = Expression.Property(visit, nameof(Visit.Id)), [row.Parameters[1]] = comparison.Body }).Visit(row.Body), visit);
    }

    private sealed class Replacer(Dictionary<ParameterExpression, Expression> values) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => values.GetValueOrDefault(node, node);
    }

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Visit> Visits => Set<Visit>();
        public DbSet<Hidden> Hidden => Set<Hidden>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Pet>().ToCollection("pets");
            modelBuilder.Entity<Dog>();
            modelBuilder.Entity<Cat>();
            modelBuilder.Entity<Owner>().ToCollection("owners").Property(o => o.Id).HasConversion(i => "o" + i, s => int.Parse(s.Substring(1)));
            modelBuilder.Entity<Badge>().ToCollection("badges");
            modelBuilder.Entity<Seat>().ToCollection("seats").HasKey(s => new { s.Row, s.Number });
            modelBuilder.Entity<Room>().ToCollection("rooms");
            modelBuilder.Entity<Hidden>(b =>
            {
                b.ToCollection("hidden").Property<int>("Key").HasElementName("_id");
                b.HasKey("Key");
                b.HasOne(h => h.Next).WithMany().HasForeignKey("NextKey");
            });
            modelBuilder.Entity<Visit>(b =>
            {
                b.ToCollection("visits");
                b.HasOne(v => v.Pet).WithMany().HasForeignKey(v => v.PetId);
                b.HasOne(v => v.Other).WithMany().HasForeignKey(v => v.OtherId);
                b.HasOne(v => v.Owner).WithMany().HasForeignKey(v => v.OwnerId);
                b.Property(v => v.OwnerId).HasConversion(new ValueConverter<int, string>(i => "o" + i, s => int.Parse(s.Substring(1))));
                b.HasOne(v => v.Badge).WithMany().HasForeignKey(v => v.BadgeId);
                b.HasOne(v => v.Room).WithMany().HasForeignKey(v => v.RoomId);
                b.OwnsOne(v => v.Home);
                b.OwnsOne(v => v.Work);
                b.OwnsOne(v => v.Place, p => { p.OwnsOne(a => a.Point); p.OwnsMany(a => a.Tags); });
                b.OwnsOne(v => v.Label);
                b.ComplexProperty(v => v.Size);
                b.ComplexProperty(v => v.Limit);
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            const string home = "{ City: 'A', Floors: [1, 2] }";
            Insert("pets", "{ _id: 1, _t: 'Dog' }", "{ _id: 2, _t: 'Cat' }");
            Insert("owners", "{ _id: 'o1' }", "{ _id: 'o2' }");
            Insert("badges", "{ _id: 'b1' }", "{ _id: 'b2' }");
            Insert("seats", "{ _id: { Row: 1, Number: 2 } }", "{ _id: { Row: 2, Number: 2 } }");
            Insert("rooms", "{ _id: 1, Name: 'one' }", "{ _id: 2, Name: 'two' }");
            Insert("hidden", "{ _id: 1, Name: 'a', NextKey: 2 }", "{ _id: 2, Name: 'b', NextKey: null }");
            Insert("visits",
                $"{{ _id: 1, PetId: 1, OtherId: 1, OwnerId: 'o1', BadgeId: 'b1', RoomId: 1, Place: {{ City: 'A', Point: {{ X: 1 }}, Tags: [{{ Text: 'x' }}, {{ Text: 'y' }}] }}, Home: {home}, Work: {home}, Label: {{ Name: 'one' }}, Size: {{ Width: 1 }}, Limit: {{ Width: 1 }} }}",
                $"{{ _id: 2, PetId: 2, OtherId: 1, OwnerId: 'o2', BadgeId: 'b2', RoomId: 2, Home: {{ City: 'B', Floors: [] }}, Work: {home}, Label: {{ Name: 'two' }}, Size: {{ Width: 1 }}, Limit: {{ Width: 2 }} }}",
                $"{{ _id: 3, PetId: 9, OtherId: 8, Home: {{ City: null, Floors: [] }}, Label: {{ Name: 'three' }}, Size: {{ Width: 2 }}, Limit: {{ Width: 2 }} }}",
                "{ _id: 4, PetId: null, Label: { Name: 'four' }, Size: { Width: 3 }, Limit: { Width: 2 } }");
        }

        private void Insert(string collection, params string[] documents)
            => MongoDatabase.GetCollection<BsonDocument>(collection).InsertMany(documents.Select(BsonDocument.Parse));

        public Context CreateContext()
            => new(new DbContextOptionsBuilder()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName).Options);
    }
}
