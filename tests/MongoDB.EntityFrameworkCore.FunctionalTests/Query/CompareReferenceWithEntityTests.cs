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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A reference compared with a captured entity whose type is another one of the hierarchy (<c>v.Pet == dog</c>), also through a cast, which
/// compares the type too: a cat with the dog's key isn't the dog.
/// </summary>
public class CompareReferenceWithEntityTests(CompareReferenceWithEntityTests.Fixture fixture) : IClassFixture<CompareReferenceWithEntityTests.Fixture>
{
    public class Pet
    {
        public int Id { get; set; }
        public int? FriendId { get; set; }
        public Pet? Friend { get; set; }
    }

    public class Dog : Pet;

    public class Puppy : Dog;

    public class Cat : Pet;

    public class Clinic
    {
        public int Id { get; set; }
        public int? MascotId { get; set; }
        public Pet? Mascot { get; set; }
        public List<Visit> Visits { get; set; } = [];
    }

    public class Visit
    {
        public int Id { get; set; }
        public int Rank { get; set; }
        public int? PetId { get; set; }
        public Pet? Pet { get; set; }
        public int? GuideId { get; set; }
        public Dog? Guide { get; set; }
        public int MustId { get; set; }
        public Pet Must { get; set; } = null!;
        public int? ClinicId { get; set; }
        public Clinic? Clinic { get; set; }
        public int? OtherId { get; set; }
        public Lodger? Other { get; set; }
        public int? OwnerId { get; set; }
        public Owner? Owner { get; set; }
        public string? BadgeId { get; set; }
        public Badge? Badge { get; set; }
    }

    // The key is stored as text.
    public class Owner
    {
        public int Id { get; set; }
    }

    public class LoudOwner : Owner;

    // The key is stored as an ObjectId.
    public class Badge
    {
        public string Id { get; set; } = null!;
    }

    // Lodger and Tenant share a collection, with each its own discriminator.
    public class Lodger
    {
        public int Id { get; set; }
        public string Kind { get; set; } = null!;
    }

    public class LoudLodger : Lodger;

    public class Tenant
    {
        public int Id { get; set; }
        public string Kind { get; set; } = null!;
    }

    private static readonly Dog Rex = new() { Id = 1 };
    private static readonly Cat Tom = new() { Id = 2 };
    private static readonly Puppy Pup = new() { Id = 3 };

    // A dog in .NET with the key of a cat.
    private static readonly Dog NotADog = new() { Id = 2 };

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_reference_equals_an_entity_of_a_derived_type(MongoQueryProvider mode)
    {
        Dog dog = Rex;
        Dog? none = null;

        Assert.Equal("1,6", Run(v => v.Pet == dog, mode));
        Assert.Equal("2,3,4,5,7", Run(v => v.Pet != dog, mode));
        Assert.Equal("1,6", Run(v => dog == v.Pet, mode));
        Assert.Equal("1,6", Run(v => Equals(v.Pet, dog), mode));
        Assert.Equal("2,3,4,5,7", Run(v => !(v.Pet == dog), mode));
        Assert.Equal("2", Run(v => v.Pet == Tom, mode));
        Assert.Equal("3", Run(v => v.Pet == Pup, mode));
        Assert.Equal("4", Run(v => v.Pet == none, mode));
        Assert.Equal("1,2,3,5,6,7", Run(v => v.Pet != none, mode));
        Assert.Equal("1", Run(v => v.Must == dog, mode));
        Assert.Equal("1,6", Run(v => v.Pet is Dog && v.Pet == dog, mode));
        Assert.Equal("2,4,5", Run(v => !(v.Pet is Dog) && v.Pet != dog, mode));
        Assert.Equal("1,6", Run(v => v.Pet == dog && v.Pet!.Id > 0, mode));
        Assert.Equal("1,2,6", Run(v => v.Pet == dog || v.Rank == 2 && v.Id == 2, mode));
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_cast_reference_compares_the_type(MongoQueryProvider mode)
    {
        Dog? none = null;

        Assert.Equal("1,6", Run(v => (v.Pet as Dog) == Rex, mode));
        Assert.Equal("2,3,4,5,7", Run(v => (v.Pet as Dog) != Rex, mode));
        Assert.Equal("", Run(v => (v.Pet as Dog) == NotADog, mode));
        Assert.Equal("1,2,3,4,5,6,7", Run(v => (v.Pet as Dog) != NotADog, mode));
        Assert.Equal("2,4,5", Run(v => (v.Pet as Dog) == none, mode));
        Assert.Equal("1,3,6,7", Run(v => (v.Pet as Dog) != none, mode));

        Assert.Equal("1,6", Run(v => v.Pet is Dog && (Dog)v.Pet == Rex, mode));
        Assert.Equal("3,7", Run(v => v.Pet is Dog && (Dog)v.Pet != Rex, mode));
        Assert.Equal("3", Run(v => (Puppy)v.Pet! == Pup, mode));
        Assert.Equal("", Run(v => (Dog)v.Pet! == NotADog, mode));
        Assert.Equal("4,6", Run(v => (v.Id == 4 || v.Id == 6) && (Dog)v.Pet! != Pup, mode));
        Assert.Equal("4", Run(v => (v.Id == 4 || v.Id == 6) && (Dog)v.Pet! == none, mode));
    }

    // `v.Pet as Puppy` is null for a pet of another type, and null is of no type.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_type_test_of_a_cast_reference_tests_both_types(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);

        Assert.Equal("3", Run(v => (v.Pet as Puppy) is Dog, mode));
        Assert.Equal("1,2,4,5,6,7", Run(v => !((v.Pet as Puppy) is Dog), mode));
        Assert.Equal("3", Run(v => (v.Pet as Dog) is Puppy, mode));
        Assert.Equal("", Run(v => (Pet)(v.Pet as Cat)! is Dog, mode));
        Assert.Equal("1,3,6,7", Run(v => (v.Pet as Dog) is Pet, mode));
        Assert.Equal([3], db.Set<Pet>().Where(p => (p as Dog) is Puppy).Select(p => p.Id));
        Assert.Equal([3], db.Set<Pet>().Where(p => (p as Puppy) is Dog).Select(p => p.Id));
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_list_of_a_derived_type_can_contain_a_reference(MongoQueryProvider mode)
    {
        List<Dog> dogs = [Rex, NotADog];
        List<Pet> pets = [Rex, Tom];
        List<Dog?> withNull = [Rex, null];

        Assert.Equal("1,6", Run(v => dogs.Contains((v.Pet as Dog)!), mode));
        Assert.Equal("1,6", Run(v => v.Pet is Dog && dogs.Contains((Dog)v.Pet), mode));
        Assert.Equal("1,2,6", Run(v => pets.Contains(v.Pet!), mode));
        Assert.Equal("3,4,5,7", Run(v => !pets.Contains(v.Pet!), mode));
        // .NET throws for the cat of visit 2, which is equal to no dog here.
        Assert.Equal("1,6", Run(v => dogs.Contains((Dog)v.Pet!), mode));
        Assert.Equal("1,2,4,5,6", Run(v => withNull.Contains(v.Pet as Dog), mode));
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_reference_further_away_equals_an_entity(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);
        Dog dog = Rex;

        Assert.Equal("1,2,7", Run(v => v.Clinic!.Mascot == dog, mode));
        Assert.Equal("3,4,5,6", Run(v => v.Clinic!.Mascot != dog, mode));
        Assert.Equal("2", Run(v => v.Pet!.Friend == dog, mode));
        Assert.Equal([1, 6], db.Clinics.SelectMany(c => c.Visits).Where(v => v.Pet == dog).Select(v => v.Id).ToList().Order());
        Assert.Equal([1, 2, 7],
            db.Clinics.SelectMany(c => c.Visits, (c, v) => new { c, v }).Where(t => t.c.Mascot == dog).Select(t => t.v.Id).ToList().Order());
        Assert.Equal(["0:1", "1:1"],
            db.Visits.Where(v => v.Pet == dog).GroupBy(v => v.Rank).Select(g => new { g.Key, N = g.Count() }).ToList().Select(g => $"{g.Key}:{g.N}").Order());
        Assert.False(db.Visits.All(v => v.Pet != dog));
        Assert.True(db.Visits.Any(v => v.Pet == dog));
    }

    // The client compared the instances here, so nothing was equal.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_final_Select_compares_the_key(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);
        Dog dog = Rex;
        List<Dog> dogs = [Rex, NotADog];
        var visits = db.Visits.OrderBy(v => v.Id);

        Assert.Equal([true, false, false, false, false, true, false], visits.Select(v => v.Pet == dog));
        Assert.Equal([false, true, true, true, true, false, true], visits.Select(v => v.Pet != dog));
        Assert.Equal([1, 6], visits.Select(v => new { v.Id, Same = v.Pet == dog }).ToList().Where(r => r.Same).Select(r => r.Id));
        Assert.Equal(["y", "n", "n", "n", "n", "y", "n"], visits.Select(v => v.Pet == dog ? "y" : "n"));
        Assert.Equal([true, false, false, false, false, true, false], visits.Select(v => (v.Pet as Dog) == dog));
        Assert.Equal([false, false, false, false, false, false, false], visits.Select(v => (v.Pet as Dog) == NotADog));
        Assert.Equal([true, false, false, false, false, true, false], visits.Select(v => v.Pet is Dog && (Dog)v.Pet == dog));
        Assert.Equal([true, false, false, false, false, true, false], visits.Select(v => dogs.Contains((v.Pet as Dog)!)));
    }

    // Other values stored in another form are compared on the client, which would compare instances here.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_final_Select_compares_a_converted_key(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);
        LoudOwner loud = new() { Id = 1 };
        Owner owner = new() { Id = 2 };
        Badge badge = new() { Id = "aaaaaaaaaaaaaaaaaaaaaaaa" };
        var visits = db.Visits.Where(v => v.Id <= 3).OrderBy(v => v.Id);

        Assert.Equal([true, false, false], visits.Select(v => v.Owner == loud));
        Assert.Equal([false, true, true], visits.Select(v => v.Owner != loud));
        Assert.Equal([false, true, false], visits.Select(v => v.Owner == owner));
        Assert.Equal(["y", "n", "n"], visits.Select(v => (v.Owner as LoudOwner) == loud ? "y" : "n"));
        Assert.Equal([false, true, false], visits.Select(v => v.Badge == badge));
        Assert.Equal([2], visits.Select(v => new { v.Id, Same = v.Badge == badge }).ToList().Where(r => r.Same).Select(r => r.Id));
        Assert.Equal([1], db.Set<Owner>().Select(o => new { o.Id, Same = o == loud }).ToList().Where(r => r.Same).Select(r => r.Id));
        Assert.Equal("1", Run(v => v.Owner == loud, mode));
        Assert.Equal("2", Run(v => v.Badge == badge, mode));
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_type_test_of_a_cast_two_references_away_tests_both_types(MongoQueryProvider mode)
    {
        // The mascots of clinics 1, 2 and 3 are a dog, a cat and none; the friends of pets 2, 3 and 5 are a dog, a cat and a puppy.
        Assert.Equal("", Run(v => (v.Clinic!.Mascot as Puppy) is Dog, mode));
        Assert.Equal("1,2,3,4,5,6,7", Run(v => !((v.Clinic!.Mascot as Puppy) is Dog), mode));
        Assert.Equal("1,2,7", Run(v => (v.Clinic!.Mascot as Dog) is Pet, mode));
        Assert.Equal("3,6", Run(v => (v.Clinic!.Mascot as Cat) is Pet, mode));
        Assert.Equal("7", Run(v => (v.Pet!.Friend as Puppy) is Dog, mode));
        Assert.Equal("7", Run(v => (v.Pet!.Friend as Dog) is Puppy, mode));
        Assert.Equal("2,7", Run(v => (v.Pet!.Friend as Dog) != null, mode));

        // Another reference beside the one that is cast. The pets that must be there are cats in visits 2 and 4.
        using var db = fixture.CreateContext(mode);
        Assert.Equal([1, 5, 6, 7],
            db.Visits.Distinct().Where(v => !((v.Pet as Puppy) is Pet) && !(v.Must is Cat)).Select(v => v.Id).ToList().Order());
    }

    // A key with a converter, compared under a negation.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_final_Select_negates_the_comparison_of_a_converted_key(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);
        LoudOwner loud = new() { Id = 1 };
        var visits = db.Visits.Where(v => v.Id <= 3).OrderBy(v => v.Id);

        Assert.Equal([false, true, true], visits.Select(v => !(v.Owner == loud)));
        Assert.Equal([false, true, true], visits.Select(v => !((v.Owner as LoudOwner) == loud)));
        Assert.Equal([false, true, true], visits.Select(v => !(v.Owner is LoudOwner && (LoudOwner)v.Owner == loud)));
        Assert.Equal([false, true, false], visits.Select(v => !(v.Owner == loud || v.Id == 3)));
        Assert.Equal([false, true, true], visits.Select(v => !(loud == v.Owner && (int?)v.Pet!.Id < 2)));
        Assert.Equal([false, true, true], visits.Select(v => v.Pet != null && !((v.Owner as LoudOwner) == loud)));
    }

    // An entity without a key isn't a missing one. Visits 1 and 2 have a badge.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void An_entity_without_a_key_equals_nothing(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);
        Badge unsaved = new();
        Badge? none = null;
        string? noId = null;
        List<Badge> list = [unsaved, new() { Id = "aaaaaaaaaaaaaaaaaaaaaaaa" }];
        List<Badge?> withNull = [unsaved, null];

        Assert.Equal("", Run(v => v.Badge == unsaved, mode));
        Assert.Equal("1,2,3,4,5,6,7", Run(v => v.Badge != unsaved, mode));
        Assert.Equal("", Run(v => v.Badge == new Badge(), mode));
        Assert.Equal("", Run(v => v.Badge == new Badge { Id = noId! }, mode));
        Assert.Equal("3,4,5,6,7", Run(v => v.Badge == none, mode));
        Assert.Equal("2", Run(v => list.Contains(v.Badge!), mode));
        Assert.Equal("1,3,4,5,6,7", Run(v => !list.Contains(v.Badge!), mode));
        Assert.Equal("3,4,5,6,7", Run(v => withNull.Contains(v.Badge), mode));
        Assert.Equal("2", Run(v => v.Id > 0 && list.Contains(v.Badge!), mode));
        Assert.All(db.Visits.Select(v => v.Badge == unsaved).ToList(), Assert.False);
        Assert.All(db.Visits.Select(v => v.Badge != unsaved).ToList(), Assert.True);
        Assert.Empty(db.Set<Badge>().Where(b => b == unsaved));
        Assert.Equal(2, db.Set<Badge>().Count(b => b != unsaved));

        var byKey = EF.CompileQuery((Context c, string? id) => c.Visits.Where(v => v.Badge == new Badge { Id = id! }).Select(v => v.Id));
        Assert.Empty(byKey(db, null));
        Assert.Equal([2], byKey(db, "aaaaaaaaaaaaaaaaaaaaaaaa"));
    }

    // Refused natively: a cat is no dog, and none of the types says what both casts do.
    [Fact]
    public void A_cast_to_a_sibling_type_is_refused()
    {
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => Run(v => v.Pet is Dog && (Pet)((Pet)(Dog)v.Pet as Cat)! is Pet, MongoQueryProvider.NativeOnly));
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => Run(v => v.Pet is Dog && ((Pet)(Dog)v.Pet as Cat) == null, MongoQueryProvider.NativeOnly));
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => Run(v => v.Clinic!.Mascot is Dog && ((Pet)(Dog)v.Clinic.Mascot as Cat) == null, MongoQueryProvider.NativeOnly));
    }

    // The guide of visit 7 is a cat's id: no dog has it, so there is no guide.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_reference_to_a_derived_type_has_no_entity_of_another_type(MongoQueryProvider mode)
    {
        Pet cat = Tom, dog = Rex;

        Assert.Equal("", Run(v => (Pet)v.Guide! == cat, mode));
        Assert.Equal("1,2,3,4,5,6,7", Run(v => (Pet)v.Guide! != cat, mode));
        Assert.Equal("1,5", Run(v => (Pet)v.Guide! == dog, mode));
        Assert.Equal("3,6,7", Run(v => v.Guide == null, mode));
    }

    // The same after a SelectMany, where the reference is a join of its own. Visit 4 has no clinic.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void After_a_SelectMany_a_reference_to_a_derived_type_has_no_entity_of_another_type(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);
        Pet cat = Tom, dog = Rex;
        Pet? none = null;
        List<Pet> pets = [Tom, Rex];
        var visits = db.Clinics.SelectMany(c => c.Visits);

        Assert.Equal("", Ids(visits.Where(v => (Pet)v.Guide! == cat)));
        Assert.Equal("1,5", Ids(visits.Where(v => (Pet)v.Guide! == dog)));
        Assert.Equal("3,6,7", Ids(visits.Where(v => (Pet)v.Guide! == none)));
        Assert.Equal("1,2,5", Ids(visits.Where(v => (Pet)v.Guide! != none)));
        Assert.Equal("1,5", Ids(visits.Where(v => pets.Contains((Pet)v.Guide!))));
        Assert.Equal("", Ids(visits.Where(v => v.Guide == NotADog)));
        Assert.Equal("3,6,7", Ids(visits.Where(v => v.Guide == null)));
        Assert.Equal("", Ids(visits.Where(v => (int?)v.Guide!.Id == 2)));
        Assert.Equal(["1:1", "2:3", "3:", "5:1", "6:", "7:"],
            visits.Select(v => new { v.Id, Guide = (int?)v.Guide!.Id }).ToList().OrderBy(r => r.Id).Select(r => r.Id + ":" + r.Guide));
        Assert.Equal([3, 6, 7],
            db.Clinics.SelectMany(c => c.Visits, (c, v) => new { c, v }).Where(t => (Pet)t.v.Guide! == none).Select(t => t.v.Id).ToList().Order());

        static string Ids(IQueryable<Visit> query)
            => string.Join(",", query.Select(v => v.Id).ToList().Order());
    }

    // Lodger 1 is loud and 2 is not.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_reference_to_a_type_that_shares_its_collection(MongoQueryProvider mode)
    {
        LoudLodger one = new() { Id = 1 }, two = new() { Id = 2 };

        Assert.Equal("1", Run(v => v.Other == one, mode));
        Assert.Equal("2,3,4,5,6,7", Run(v => v.Other != one, mode));
        Assert.Equal("", Run(v => (v.Other as LoudLodger) == two, mode));
    }

#if !EF8
    [Fact]
    public void A_bulk_operation_with_the_comparison_changes_the_right_documents_or_none()
    {
        Dog dog = Rex;
        using var db = fixture.CreateContext(MongoQueryProvider.NativeOnly);

        Assert.ThrowsAny<InvalidOperationException>(() => db.Visits.Where(v => v.Pet == dog).ExecuteDelete());
        Assert.ThrowsAny<InvalidOperationException>(() => db.Visits.Where(v => (v.Pet as Dog) != dog).ExecuteUpdate(s => s.SetProperty(v => v.Rank, 9)));
        Assert.Equal(7, db.Visits.Count());
        Assert.False(db.Visits.Any(v => v.Rank == 9));
    }
#endif

    private string Run(System.Linq.Expressions.Expression<Func<Visit, bool>> filter, MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);
        return string.Join(",", db.Visits.Where(filter).Select(v => v.Id).ToList().Order());
    }

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Visit> Visits => Set<Visit>();
        public DbSet<Clinic> Clinics => Set<Clinic>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Pet>().ToCollection("pets").HasOne(p => p.Friend).WithMany().HasForeignKey(p => p.FriendId);
            modelBuilder.Entity<Dog>();
            modelBuilder.Entity<Puppy>();
            modelBuilder.Entity<Cat>();
            modelBuilder.Entity<Lodger>().ToCollection("rooms").HasDiscriminator(l => l.Kind).HasValue<Lodger>("lodger").HasValue<LoudLodger>("loud");
            modelBuilder.Entity<Tenant>().ToCollection("rooms").HasDiscriminator(t => t.Kind).HasValue("tenant");
            modelBuilder.Entity<Owner>().ToCollection("owners").Property(o => o.Id).HasConversion(i => "o" + i, s => int.Parse(s.Substring(1)));
            modelBuilder.Entity<LoudOwner>();
            modelBuilder.Entity<Badge>().ToCollection("badges").Property(b => b.Id).HasBsonRepresentation(BsonType.ObjectId);
            modelBuilder.Entity<Clinic>().ToCollection("clinics").HasOne(c => c.Mascot).WithMany().HasForeignKey(c => c.MascotId);
            modelBuilder.Entity<Visit>(b =>
            {
                b.ToCollection("visits");
                b.HasOne(v => v.Pet).WithMany().HasForeignKey(v => v.PetId);
                b.HasOne(v => v.Guide).WithMany().HasForeignKey(v => v.GuideId);
                b.HasOne(v => v.Must).WithMany().HasForeignKey(v => v.MustId).IsRequired();
                b.HasOne(v => v.Clinic).WithMany(c => c.Visits).HasForeignKey(v => v.ClinicId);
                b.HasOne(v => v.Other).WithMany().HasForeignKey(v => v.OtherId);
                b.HasOne(v => v.Owner).WithMany().HasForeignKey(v => v.OwnerId);
                b.Property(v => v.OwnerId).HasConversion(i => "o" + i, s => int.Parse(s.Substring(1)));
                b.HasOne(v => v.Badge).WithMany().HasForeignKey(v => v.BadgeId);
                b.Property(v => v.BadgeId).HasBsonRepresentation(BsonType.ObjectId);
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async System.Threading.Tasks.ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            Insert("pets",
                "{ _id: 1, _t: 'Dog' }",
                "{ _id: 2, _t: 'Cat', FriendId: 1 }",
                "{ _id: 3, _t: 'Puppy', FriendId: 2 }",
                "{ _id: 4, _t: 'Pet' }",
                "{ _id: 5, _t: 'Dog', FriendId: 3 }");
            Insert("rooms", "{ _id: 1, Kind: 'loud' }", "{ _id: 2, Kind: 'lodger' }", "{ _id: 3, Kind: 'tenant' }");
            Insert("owners", "{ _id: 'o1', _t: 'LoudOwner' }", "{ _id: 'o2', _t: 'Owner' }");
            Insert("badges", "{ _id: ObjectId('aaaaaaaaaaaaaaaaaaaaaaaa') }", "{ _id: ObjectId('bbbbbbbbbbbbbbbbbbbbbbbb') }");
            Insert("clinics", "{ _id: 1, MascotId: 1 }", "{ _id: 2, MascotId: 2 }", "{ _id: 3, MascotId: null }");
            Insert("visits",
                "{ _id: 1, Rank: 1, PetId: 1, GuideId: 1, MustId: 1, ClinicId: 1, OtherId: 1, OwnerId: 'o1', BadgeId: ObjectId('bbbbbbbbbbbbbbbbbbbbbbbb') }",
                "{ _id: 2, Rank: 2, PetId: 2, GuideId: 3, MustId: 2, ClinicId: 1, OtherId: 2, OwnerId: 'o2', BadgeId: ObjectId('aaaaaaaaaaaaaaaaaaaaaaaa') }",
                "{ _id: 3, Rank: 0, PetId: 3, GuideId: null, MustId: 3, ClinicId: 2, OtherId: 3 }",
                "{ _id: 4, Rank: 1, PetId: null, GuideId: 5, MustId: 2, ClinicId: null }",
                "{ _id: 5, Rank: 2, PetId: 4, GuideId: 1, MustId: 5, ClinicId: 3 }",
                "{ _id: 6, Rank: 0, PetId: 1, MustId: 4, ClinicId: 2 }",
                "{ _id: 7, Rank: 1, PetId: 5, GuideId: 2, MustId: 3, ClinicId: 1 }");
        }

        private void Insert(string collection, params string[] documents)
            => MongoDatabase.GetCollection<BsonDocument>(collection).InsertMany(documents.Select(BsonDocument.Parse));

        public Context CreateContext(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode)).Options);
    }
}
