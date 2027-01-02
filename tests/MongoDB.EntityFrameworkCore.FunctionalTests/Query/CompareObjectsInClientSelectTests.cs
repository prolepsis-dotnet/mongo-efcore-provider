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
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Comparisons in the part of a <c>Select</c> that the client evaluates (#613). The query makes new objects, so entities are compared by their keys, as on the
/// server. Owned objects and complex values are compared only on the server, and refused on the client.
/// </summary>
public class CompareObjectsInClientSelectTests(CompareObjectsInClientSelectTests.Fixture fixture) : IClassFixture<CompareObjectsInClientSelectTests.Fixture>
{
    public interface IAnimal;

    public class Pet : IAnimal
    {
        public int Id { get; set; }
        public int? LitterId { get; set; }
        public string? Name { get; set; }
        public bool Equals(string name) => Name == name;
        public static explicit operator string?(Pet? pet) => pet?.Name;
    }

    private class NameOf(string name)
    {
        public bool Equals(Pet? pet) => pet?.Name == name;
        public override bool Equals(object? other) => other is Pet pet && Equals(pet);
        public override int GetHashCode() => 0;
    }

    private class ByRank : IEqualityComparer<Mark?>
    {
        public bool Equals(Mark? x, Mark? y) => x?.Rank == y?.Rank;
        public int GetHashCode(Mark? mark) => 0;
    }

    private class PetSet() : HashSet<Pet?>(new ByType());

    private class Everyone : List<Pet?>, ICollection<Pet?>
    {
        public new bool Contains(Pet? pet) => true;
    }

    // Says no on purpose.
    private class Nobody : List<Pet?>, ICollection<Pet?>
    {
        public new bool Contains(Pet? pet) => false;
    }

    public interface ISearch
    {
        bool Contains(string name);
    }

    // Its other `Contains` has nothing to do with the query's.
    private class Searchable : List<Pet?>, ISearch
    {
        public bool Contains(string name) => false;
    }

    // Can be read only once.
    private class Once(params Pet?[] pets) : IEnumerable<Pet?>
    {
        private readonly Queue<Pet?> _pets = new(pets);

        public IEnumerator<Pet?> GetEnumerator()
        {
            while (_pets.Count > 0)
                yield return _pets.Dequeue();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private class EqualToNull
    {
        public override bool Equals(object? other) => other is null;
        public override int GetHashCode() => 0;
    }

    // Compared by the name, and neither `==` nor `!=` holds without one.
    public abstract class Named
    {
        public string? Name { get; set; }
        public static bool operator ==(Named? x, Named? y) => x?.Name is { } name && name == y?.Name;
        public static bool operator !=(Named? x, Named? y) => x?.Name is { } name && y?.Name is { } other && name != other;
        public override bool Equals(object? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => 0;
    }

    public class Toy : Named
    {
        public int Id { get; set; }
    }

    private class ToyName : Named;

    // Sets with the default comparer that don't use it.
    private class NamedRex : HashSet<Pet?>, ICollection<Pet?>
    {
        public new bool Contains(Pet? pet) => pet?.Name == "Rex";
    }

    private class ExplicitlyNamedRex : HashSet<Pet?>, ICollection<Pet?>
    {
        bool ICollection<Pet?>.Contains(Pet? pet) => pet?.Name == "Rex";
    }

    public class Litter
    {
        public int Id { get; set; }
        public ICollection<Pet> Pups { get; set; } = null!;
    }

    private class InEquals
    {
        public bool Equals(in int other) => other == 1;
    }

    public class Item
    {
        public int Id { get; set; }
    }

    public class Code : IEquatable<Code>
    {
        public string? Value { get; set; }
        public bool Equals(Code? other) => other?.Value == Value;
    }

    private class ByType : IEqualityComparer<Pet?>
    {
        public bool Equals(Pet? x, Pet? y) => x?.GetType() == y?.GetType();
        public int GetHashCode(Pet? pet) => 0;
    }

    // An entity, and a complex value of a visit.
    public class Spot
    {
        public int Id { get; set; }
        public string? City { get; set; }
    }

    // Every property can be null, so the server doesn't compare it with a captured one.
    public class Note
    {
        public string? Text { get; set; }
    }

    public class Mark
    {
        public string? Text { get; set; }
        public int Rank { get; set; }
    }

    public class Dog : Pet;

    public class Cat : Pet;

    public abstract class Numbered : IEquatable<Numbered>
    {
        public abstract int Number { get; }
        public bool Equals(Numbered? other) => other?.Number == Number;
    }

    private class Ticket(int number) : Numbered
    {
        public override int Number => number;
    }

    // The key is stored as text.
    public class Owner : Numbered
    {
        public int Id { get; set; }
        public override int Number => Id;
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
        public int? ToyId { get; set; }
        public Toy? Toy { get; set; }
        public int? RoomId { get; set; }
        public Room? Room { get; set; }
        public Address? Home { get; set; }
        public Address? Work { get; set; }
        public Place? Place { get; set; }
        public Label Label { get; set; } = null!;
        public Size Size { get; set; } = null!;
        public Size Limit { get; set; } = null!;
        public Spot At { get; set; } = null!;
        public Note? Note { get; set; }
        public Mark? Mark { get; set; }
        public Code? Code { get; set; }
        public int? SpotRefId { get; set; }
        public Spot? SpotRef { get; set; }
        public int? ItemAId { get; set; }
        public Item? ItemA { get; set; }
        public int? ItemBId { get; set; }
        public Item? ItemB { get; set; }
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
    public void Owned_objects_are_refused_on_the_client()
    {
        var same = Home("A", 1, 2);
        Place place = new() { City = "A" };
        List<Address?> homes = [same];
        Mark mark = new() { Text = "a", Rank = 1 };
        List<Mark?> marks = [mark];

        Refused(v => v.Home == same);
        Refused(v => v.Home != same);
        Refused(v => same == v.Home);
        Refused(v => Equals(v.Home, same));
        Refused(v => v.Home!.Equals(same));
        Refused(v => v.Home == new Address { City = "A" });
        Refused(v => v.Home == v.Work);
        Refused(v => v.Place == place);
        Refused(v => v.Mark == mark);
        Refused(v => homes.Contains(v.Home));
        Refused(v => marks.Contains(v.Mark));
        Refused(v => homes.Any(h => h == v.Home));

        // The server declines these, so they would be the client's.
        using var db = fixture.CreateContext();
        var visits = db.Visits.AsNoTracking();
        Note note = new() { Text = "a" };
        Refused(() => visits.Select(v => new { v.Id, Same = v.Note == note }).ToList());
        Refused(() => visits.Select(v => new { v.Id, Same = v.Home == v.Work }).ToList());
        Refused(() => visits.Select(v => new { v.Id, Same = Equals(v.Mark, mark) }).ToList());
        Refused(() => visits.Select(v => new { v.Id, Same = marks.Contains(v.Mark) }).ToList());
    }

    [Fact]
    public void What_the_refusal_of_an_owned_object_advises()
    {
        Note note = new() { Text = "a" };
        using var db = fixture.CreateContext();
        var visits = db.Visits.AsNoTracking();

        var message = Assert.Throws<NativeTranslationNotSupportedException>(() => visits.Select(v => new { v.Id, Same = v.Note == note }).ToList()).Message;
        Assert.Contains("Compare their members, or compare the objects after 'AsEnumerable()'.", message);

        Assert.Equal([1], visits.Select(v => new Row(v.Id, v.Note != null && v.Note.Text == note.Text)).ToList().Where(r => r.Value).Select(r => r.Id));
        Assert.Equal([1], visits.Select(v => new { v.Id, v.Note }).AsEnumerable().Where(r => r.Note is { } n && n.Text == note.Text).Select(r => r.Id));
    }

    // These never reach the client.
    [Fact]
    public void Owned_objects_that_the_server_compares_stay_answered()
    {
        Mark mark = new() { Text = "a", Rank = 1 };
        var (loggerFactory, spyLogger) = SpyLoggerProvider.Create();
        using var db = fixture.CreateContext(loggerFactory);
        var visits = db.Visits.AsNoTracking().OrderBy(v => v.Id);

        Assert.Equal([true, false, false, false], visits.Select(v => new { v.Id, Same = v.Mark == mark }).ToList().Select(r => r.Same));
        spyLogger.AssertExecutedMqlContains("Mark.Rank");
        Assert.Equal([false, true, true, true], visits.Select(v => new { v.Id, Other = v.Mark != mark }).ToList().Select(r => r.Other));
        Assert.Equal([true, false, false, false], visits.Select(v => v.Mark == mark).ToList());
        Assert.Equal(
            [true, false, false, false],
            visits.Select(v => new { v.Id, Same = v.Mark == new Mark { Text = "a", Rank = 1 } }).ToList().Select(r => r.Same));
        // The server knows the members of an object that is written in the query, also if every one can be null.
        Assert.Equal([true, false, false, false], visits.Select(v => new { v.Id, Same = v.Note == new Note { Text = "a" } }).ToList().Select(r => r.Same));
    }

    // The same comparison beside a value that only the client can compute, or a whole entity: right or refused, but never wrong.
    [Fact]
    public void Owned_objects_beside_a_value_of_the_client_are_never_wrong()
    {
        Mark mark = new() { Text = "a", Rank = 1 };
        using var db = fixture.CreateContext();
        var visits = db.Visits.AsNoTracking().OrderBy(v => v.Id);

        RightOrRefused(() => visits.Select(v => new { v.Id, Same = v.Mark == mark, Other = Keep(v.Id) }).ToList().Select(r => r.Same));
        RightOrRefused(() => visits.Select(v => new { v.Id, Same = v.Mark == mark, Pet = Keep(v.Pet) }).ToList().Select(r => r.Same));
        RightOrRefused(() => visits.Select(v => new { Visit = v, Same = v.Mark == mark }).ToList().Select(r => r.Same));
        RightOrRefused(() => visits.Select(v => new { v.Mark, Same = v.Mark == mark }).ToList().Select(r => r.Same));
        RightOrRefused(() => visits.Select(v => new { Visit = v, Same = v.Mark == new Mark { Text = "a", Rank = 1 }, Pet = Keep(v.Pet) }).ToList().Select(r => r.Same));

        static void RightOrRefused(Func<IEnumerable<bool>> query)
        {
            List<bool> result;
            try
            {
                result = query().ToList();
            }
            catch (NativeTranslationNotSupportedException)
            {
                return;
            }

            Assert.Equal([true, false, false, false], result);
        }
    }

    [Fact]
    public void Owned_objects_and_a_null()
    {
        Address? noHome = null;
        Place? noPlace = null;
        Note? noNote = null;

        Check([4], v => v.Home == null, owned: true);
        Check([1, 2, 3], v => v.Home != null, owned: true);
        Check([4], v => v.Home == noHome, owned: true);
        Check([1, 2, 3], v => v.Home != noHome, owned: true);
        Check([4], v => Equals(v.Home, noHome), owned: true);
        Check([2, 3, 4], v => v.Place == noPlace, owned: true);
        Check([2, 3, 4], v => v.Note == noNote, owned: true);

        // The same query with and without an object.
        var query = EF.CompileQuery((Context db, Address? home) => db.Visits.AsNoTracking().Select(v => new Row(v.Id, Keep(v.Home == home))));
        using var db = fixture.CreateContext();
        Assert.Equal([4], query(db, null).ToList().Where(r => r.Value).Select(r => r.Id));
        Refused(() => query(db, Home()).ToList());
        Assert.Equal([4], query(db, null).ToList().Where(r => r.Value).Select(r => r.Id));
    }

    [Fact]
    public void An_owned_type_with_its_own_Equals_keeps_it()
    {
        Label label = new() { Name = "ONE" };
        List<Label> labels = [label];

        Check([1], v => Equals(v.Label, label), owned: true);
        Check([1], v => v.Label.Equals(label), owned: true);
        Check([1], v => labels.Contains(v.Label), owned: true);
        // It has no `==`.
        Refused(v => v.Label == label);
    }

    [Fact]
    public void Complex_values_are_refused_on_the_client()
    {
        Size size = new() { Width = 1 };

        Refused(v => v.Size == size);
        Refused(v => v.Size != size);
        Refused(v => v.Size == v.Limit);
        Refused(v => Equals(v.Size, size));
    }

    // The class of a complex value can be that of an entity too, which doesn't make it one.
    [Fact]
    public void A_class_that_is_an_entity_and_a_complex_value_is_refused()
    {
        Spot spot = new() { Id = 1, City = "B" };
        List<Spot> spots = [spot];

        Refused(v => v.At == spot);
        Refused(v => spot == v.At);
        Refused(v => spots.Contains(v.At));
    }

    // Methods and conversions of the user's that take or give an entity don't compare two of them.
    [Fact]
    public void What_the_user_wrote_is_left_alone()
    {
        NameOf spec = new("Rex");
        Dictionary<string, object> dictionary = new() { ["a"] = 1 }, same = dictionary;

        Check([1], v => v.Pet != null && v.Pet.Equals("Rex"));
        Check([1], v => spec.Equals(v.Pet));
        Check([1], v => Equals(spec, v.Pet));
        Check([1], v => (string?)v.Pet == "Rex");
        Check([1], v => v.Id == 1 && Keep(dictionary) == same);
    }

    // Only when the query runs is it known that the object is no entity.
    [Fact]
    public void An_object_of_another_class_keeps_its_Equals()
    {
        object spec = new NameOf("Rex"), rex = NewRex();
        List<object?> specs = [spec], rexes = ["Rex", 1, rex];

        Check([1], v => Equals(spec, v.Pet));
        Check([1], v => spec.Equals(v.Pet));
        Check([1], v => Equals(rex, v.Pet));
        Check([1], v => rex == v.Pet);
        Refused(v => v.Home == spec);
        CheckOnClient([1], v => specs.Contains(v.Pet));
        CheckOnClient([1], v => rexes.Contains(v.Pet));
    }

    // Its `Equals` takes the base class, which isn't mapped.
    [Fact]
    public void An_object_of_another_class_keeps_its_typed_Equals()
    {
        Numbered ticket = new Ticket(1);
        List<Numbered?> tickets = [ticket];

        CheckOnClient([1], v => ticket.Equals(v.Owner));
        CheckOnClient([1], v => v.Owner != null && v.Owner.Equals(ticket));
        CheckOnClient([1], v => tickets.Contains(v.Owner));
        CheckOnClient([1], v => new List<Numbered?> { ticket, null }.Contains(v.Owner) && v.Owner != null);
    }

    [Fact]
    public void An_entity_beside_something_else_in_an_array()
    {
        object rex = NewRex();
        CheckOnClient([1], v => new object?[] { v.Pet, 5 }.Contains(rex));
        CheckOnClient([1, 2, 3, 4], v => new object?[] { "x", v.Pet }.Contains(v.Pet));
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    public void A_list_that_changes_while_the_rows_are_read(QueryTrackingBehavior tracking)
    {
        using var db = fixture.CreateContext();
        var visits = db.Visits.AsTracking(tracking).OrderBy(v => v.Id);
        List<Pet?> list = [];
        HashSet<Pet?> set = [];
        var found = new List<(bool, bool)>();
        // The other pet of visit 2 is the pet of visit 1.
        foreach (var row in visits.Select(v => new { v.Pet, InList = Keep(list.Contains(v.Other)), InSet = Keep(set.Contains(v.Other)) }))
        {
            found.Add((row.InList, row.InSet));
            list.Add(row.Pet);
            set.Add(row.Pet);
        }

        Assert.Equal([(false, false), (true, true), (false, false), (true, true)], found);

        // The same number of items, but others.
        list = [NewRex()];
        found.Clear();
        foreach (var row in visits.Select(v => new { v.Id, InList = Keep(list.Contains(v.Other)) }))
        {
            found.Add((row.InList, false));
            list[0] = new Cat { Id = 2 };
        }

        Assert.Equal([true, false, false, false], found.Select(f => f.Item1));
    }

    [Fact]
    public void A_collection_with_its_own_rule_keeps_it()
    {
        Dog other = new() { Id = 99 };
        HashSet<Pet?> byType = new([other], new ByType());
        IReadOnlyCollection<Pet?> readOnly = byType;
        ICollection<Pet?> derived = new PetSet { other };
        Everyone users = [];
        Dictionary<Pet, int> dictionary = new(new ByType()!) { [other] = 1 };
        var keys = dictionary.Keys;

        CheckOnClient([1], v => byType.Contains(v.Pet));
        CheckOnClient([1], v => readOnly.Contains(v.Pet));
        CheckOnClient([1], v => derived.Contains(v.Pet));
        CheckOnClient([1, 2, 3, 4], v => users.Contains(v.Pet));
        CheckOnClient([1], v => v.Pet != null && keys.Contains(v.Pet));
        IEnumerable<Pet?> named = new NamedRex { other }, explicitlyNamed = new ExplicitlyNamedRex { other };
        CheckOnClient([1], v => named.Contains(v.Pet));
        CheckOnClient([1], v => explicitlyNamed.Contains(v.Pet));

        // These can't be asked for a comparer, and don't find the dog with the same key.
        var plainKeys = new Dictionary<Pet, int> { [NewRex()] = 1 }.Keys;
        LinkedList<Pet?> linked = new([NewRex()]);
        System.Collections.ObjectModel.ObservableCollection<Pet?> observable = [NewRex()];
        Refused(v => v.Pet != null && plainKeys.Contains(v.Pet));
        Refused(v => linked.Contains(v.Pet));
        Refused(v => observable.Contains(v.Pet));
        // But there is nothing to refuse if no key is the same.
        LinkedList<Pet?> others = new([other, null]);
        CheckOnClient([3, 4], v => others.Contains(v.Pet));
    }

    // A false from the collection could be wrong, so what only the keys find is refused, also if the class says no on purpose.
    [Fact]
    public void A_collection_class_of_the_users_is_refused_if_only_the_keys_find_the_entity()
    {
        IEnumerable<Pet?> nobody = new Nobody { NewRex() }, searchable = new Searchable { NewRex() };

        Refused(v => nobody.Contains(v.Pet));
        Refused(v => searchable.Contains(v.Pet));
        Refused(v => ReadOnce(v.Id).Contains(v.Pet));
        IEnumerable<Pet?> others = new Nobody { new Pet { Id = 7 } };
        CheckOnClient([], v => others.Contains(v.Pet));
    }

    private static IEnumerable<Pet?> ReadOnce(int id) => new Once(new Pet { Id = id + 7 }, NewRex());

    // They search for a key, and not for an item.
    [Fact]
    public void A_lookup_and_a_dictionary_keep_their_own_search()
    {
        Dog other = new() { Id = 99 };
        var lookup = new[] { other }.ToLookup(p => (Pet)p, p => p.Id, new ByType()!);
        IDictionary dictionary = new Dictionary<Pet, int>(new ByType()!) { [other] = 1 };
        IList list = new List<Pet?> { NewRex() };

        CheckOnClient([1], v => v.Pet != null && lookup.Contains(v.Pet));
        CheckOnClient([1], v => v.Pet != null && dictionary.Contains(v.Pet));
        CheckOnClient([1], v => list.Contains(v.Pet));

        // The instance that the query gives.
        using var db = fixture.CreateContext();
        var tracked = db.Set<Pet>().Single(p => p.Id == 1);
        var trackedLookup = new[] { tracked }.ToLookup(p => p);
        IDictionary trackedDictionary = new Dictionary<Pet, int> { [tracked] = 1 };
        Assert.Equal([1], Ids(db.Visits.Select(v => new Row(v.Id, Keep(v.Pet != null && trackedLookup.Contains(v.Pet))))));
        Assert.Equal([1], Ids(db.Visits.Select(v => new Row(v.Id, Keep(v.Pet != null && trackedDictionary.Contains(v.Pet))))));
    }

    // Visit 4 has no toy, and the toy of visit 3 has no name.
    [Fact]
    public void An_operator_of_a_base_class_compares_an_object_of_another_class()
    {
        Named ball = new ToyName { Name = "ball" };

        CheckOnClient([1], v => v.Toy == ball);
        CheckOnClient([1], v => ball == v.Toy);
        CheckOnClient([2], v => v.Toy != ball);
        CheckOnClient([1, 3, 4], v => !(v.Toy != ball));
        // Two entities are still compared by key, and a missing one isn't equal to one that exists, as in a filter.
        CheckOnClient([3], v => v.Toy == new Toy { Id = 3, Name = "ball" });
        CheckOnClient([1, 2, 4], v => v.Toy != new Toy { Id = 3, Name = "ball" });
    }

    [Fact]
    public void An_Equals_that_is_true_for_null()
    {
        object spec = new EqualToNull();

        CheckOnClient([3, 4], v => spec.Equals(v.Pet));
        // The static method doesn't ask it.
        CheckOnClient([], v => Equals(spec, v.Pet));
    }

    [Fact]
    public void A_collection_without_a_rule_of_its_own()
    {
        var rex = NewRex();
        HashSet<Pet?> set = [rex], references = new([rex], ReferenceEqualityComparer.Instance);
        IEnumerable<Pet?> list = new List<Pet?> { rex }, array = new Pet?[] { rex };

        CheckOnClient([1], v => list.Contains(v.Pet));
        CheckOnClient([1], v => array.Contains(v.Pet));
        CheckOnClient([1], v => set.Contains(v.Pet));
        // As EF Core makes them for the collection navigations of an entity.
        CheckOnClient([1], v => references.Contains(v.Pet));

        // The collection of a loaded entity, as EF Core makes it.
        using var db = fixture.CreateContext();
        var loaded = db.Set<Litter>().Include(l => l.Pups).Single();
        CheckOnClient([1], v => v.Pet != null && loaded.Pups.Contains(v.Pet));
    }

    [Fact]
    public void A_list_is_evaluated_once_for_each_row()
    {
        using var db = fixture.CreateContext();
        s_calls = 0;
        var rows = db.Visits.AsNoTracking().OrderBy(v => v.Id).Select(v => new Row(v.Id, MakeList(v.Id).Contains(v.Pet))).ToList();

        Assert.Equal([true, true, false, false], rows.Select(r => r.Value));
        Assert.Equal(4, s_calls);
    }

    private static int s_calls;

    private static List<Pet?> MakeList(int id)
    {
        s_calls++;
        return [new Pet { Id = id }];
    }

    [Fact]
    public void An_owned_object_in_a_collection_with_its_own_rule()
    {
        HashSet<Mark?> byRank = new([new Mark { Text = "other", Rank = 1 }], new ByRank());
        List<Mark?> empty = [], withNull = [null], marks = [new Mark { Text = "a", Rank = 1 }];
        List<Code?> codes = [new Code { Value = "c1" }];
        Code code = new() { Value = "c1" };

        CheckOnClient([1], v => byRank.Contains(v.Mark), owned: true);
        CheckOnClient([], v => empty.Contains(v.Mark), owned: true);
        CheckOnClient([2, 3, 4], v => withNull.Contains(v.Mark), owned: true);
        Refused(v => marks.Contains(v.Mark));
        // IEquatable<T> alone is a rule too.
        CheckOnClient([1], v => codes.Contains(v.Code), owned: true);
        CheckOnClient([1], v => v.Code != null && v.Code.Equals(code), owned: true);
    }

    // The same class, and the same key, but not the same kind of object.
    [Fact]
    public void Objects_of_different_types_are_refused()
    {
        Refused(v => v.ItemA == v.ItemB);
        Refused(v => Equals(v.ItemA, v.ItemB));
        Refused(v => new[] { v.ItemA }.Contains(v.ItemB));
        Refused(v => v.SpotRef == v.At);
        Refused(v => v.At == v.SpotRef);
        CheckOnClient([1, 2, 3, 4], v => v.ItemA == v.ItemA);
    }

    [Fact]
    public void A_choice_that_is_typed_as_an_interface()
    {
        IAnimal rex = NewRex();

        CheckOnClient([1], v => (v.Pet != null ? (IAnimal)v.Pet : v.Other) == rex);
        CheckOnClient([1], v => (IAnimal?)v.Pet == rex);
    }

    [Fact]
    public void An_Equals_with_a_parameter_by_reference_is_left_alone()
    {
        InEquals one = new();
        CheckOnClient([1], v => one.Equals(v.Id));
    }

    [Fact]
    public void Inside_a_lambda_that_the_client_runs()
    {
        var rex = NewRex();
        List<Pet?> pets = [rex, new Cat { Id = 9 }];
        using var db = fixture.CreateContext();
        var visits = db.Visits.AsNoTracking().OrderBy(v => v.Id);

        Assert.Equal([1], visits.Select(v => new { v.Id, v.Pet, Any = pets.Any(p => p == v.Pet) }).ToList().Where(r => r.Any).Select(r => r.Id));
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

        // The list is read again when the same result is.
        List<Pet?> pets = [];
        var result = EF.CompileQuery((Context db, List<Pet?> list) => db.Visits.Select(v => new Row(v.Id, Keep(list.Contains(v.Pet)))))(db, pets);
        Assert.DoesNotContain(result.ToList(), r => r.Value);
        pets.Add(rex);
        Assert.Equal([1], result.ToList().Where(r => r.Value).Select(r => r.Id));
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
        Hidden? none = null;
        Assert.Equal([false, true], db.Hidden.OrderBy(h => h.Name).Select(h => new Box(Keep(h.Next == none))).ToList().Select(b => b.Value));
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

    // Where the server has a rule of its own for the same form, or none.
    private void CheckOnClient(int[] expected, Expression<Func<Visit, bool>> comparison, bool owned = false)
    {
        foreach (var tracking in (QueryTrackingBehavior[])(owned ? [QueryTrackingBehavior.NoTracking] : [QueryTrackingBehavior.TrackAll, QueryTrackingBehavior.NoTracking]))
        {
            using var db = fixture.CreateContext();
            Assert.Equal(expected, Ids(db.Visits.AsTracking(tracking).Select(With((id, value) => new Row(id, Keep(value)), comparison))));
        }
    }

    private void Refused(Expression<Func<Visit, bool>> comparison)
    {
        using var db = fixture.CreateContext();
        var visits = db.Visits.AsNoTracking();
        Refused(() => visits.Select(With((id, value) => new Row(id, Keep(value)), comparison)).ToList());
        Refused(() => visits.Select(With((_, value) => new Box(Keep(value)), comparison)).ToList());
    }

    private static void Refused(Action query)
        => Assert.Throws<NativeTranslationNotSupportedException>(query);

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
            modelBuilder.Entity<Litter>().ToCollection("litters").HasMany(l => l.Pups).WithOne().HasForeignKey(p => p.LitterId);
            modelBuilder.Entity<Dog>();
            modelBuilder.Entity<Cat>();
            modelBuilder.Entity<Owner>().ToCollection("owners").Property(o => o.Id).HasConversion(i => "o" + i, s => int.Parse(s.Substring(1)));
            modelBuilder.Entity<Spot>().ToCollection("spots");
            modelBuilder.SharedTypeEntity<Item>("ItemA").ToCollection("itemsA");
            modelBuilder.SharedTypeEntity<Item>("ItemB").ToCollection("itemsB");
            modelBuilder.Entity<Toy>().ToCollection("toys");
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
                b.HasOne(v => v.Toy).WithMany().HasForeignKey(v => v.ToyId);
                b.HasOne(v => v.Room).WithMany().HasForeignKey(v => v.RoomId);
                b.OwnsOne(v => v.Home);
                b.OwnsOne(v => v.Work);
                b.OwnsOne(v => v.Place, p => { p.OwnsOne(a => a.Point); p.OwnsMany(a => a.Tags); });
                b.OwnsOne(v => v.Label);
                b.ComplexProperty(v => v.Size);
                b.ComplexProperty(v => v.Limit);
                b.ComplexProperty(v => v.At);
                b.OwnsOne(v => v.Note);
                b.OwnsOne(v => v.Mark);
                b.OwnsOne(v => v.Code);
                b.HasOne(v => v.SpotRef).WithMany().HasForeignKey(v => v.SpotRefId);
                b.HasOne("ItemA", nameof(Visit.ItemA)).WithMany().HasForeignKey(nameof(Visit.ItemAId));
                b.HasOne("ItemB", nameof(Visit.ItemB)).WithMany().HasForeignKey(nameof(Visit.ItemBId));
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            const string home = "{ City: 'A', Floors: [1, 2] }";
            Insert("pets", "{ _id: 1, _t: 'Dog', Name: 'Rex', LitterId: 1 }", "{ _id: 2, _t: 'Cat', Name: 'Tom' }");
            Insert("litters", "{ _id: 1 }");
            Insert("spots", "{ _id: 1, City: 'A' }");
            Insert("itemsA", "{ _id: 1 }");
            Insert("itemsB", "{ _id: 1 }");
            Insert("owners", "{ _id: 'o1' }", "{ _id: 'o2' }");
            Insert("badges", "{ _id: 'b1' }", "{ _id: 'b2' }");
            Insert("toys", "{ _id: 1, Name: 'ball' }", "{ _id: 2, Name: 'rope' }", "{ _id: 3, Name: null }");
            Insert("seats", "{ _id: { Row: 1, Number: 2 } }", "{ _id: { Row: 2, Number: 2 } }");
            Insert("rooms", "{ _id: 1, Name: 'one' }", "{ _id: 2, Name: 'two' }");
            Insert("hidden", "{ _id: 1, Name: 'a', NextKey: 2 }", "{ _id: 2, Name: 'b', NextKey: null }");
            Insert("visits",
                $"{{ _id: 1, PetId: 1, OtherId: 1, ToyId: 1, OwnerId: 'o1', BadgeId: 'b1', RoomId: 1, Place: {{ City: 'A', Point: {{ X: 1 }}, Tags: [{{ Text: 'x' }}, {{ Text: 'y' }}] }}, Home: {home}, Work: {home}, Label: {{ Name: 'one' }}, Size: {{ Width: 1 }}, Limit: {{ Width: 1 }}, At: {{ Id: 0, City: 'A' }}, Note: {{ Text: 'a' }}, Mark: {{ Text: 'a', Rank: 1 }}, Code: {{ Value: 'c1' }}, SpotRefId: 1, ItemAId: 1, ItemBId: 1 }}",
                $"{{ _id: 2, PetId: 2, OtherId: 1, ToyId: 2, OwnerId: 'o2', BadgeId: 'b2', RoomId: 2, Home: {{ City: 'B', Floors: [] }}, Work: {home}, Label: {{ Name: 'two' }}, Size: {{ Width: 1 }}, Limit: {{ Width: 2 }}, At: {{ Id: 1, City: 'A' }} }}",
                $"{{ _id: 3, PetId: 9, OtherId: 8, ToyId: 3, Home: {{ City: null, Floors: [] }}, Label: {{ Name: 'three' }}, Size: {{ Width: 2 }}, Limit: {{ Width: 2 }}, At: {{ Id: 1, City: 'A' }} }}",
                "{ _id: 4, PetId: null, Label: { Name: 'four' }, Size: { Width: 3 }, Limit: { Width: 2 }, At: { Id: 2, City: 'A' } }");
        }

        private void Insert(string collection, params string[] documents)
            => MongoDatabase.GetCollection<BsonDocument>(collection).InsertMany(documents.Select(BsonDocument.Parse));

        public Context CreateContext(ILoggerFactory? loggerFactory = null)
            => new(new DbContextOptionsBuilder()
                .UseLoggerFactory(loggerFactory).EnableSensitiveDataLogging()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName).Options);
    }
}
