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
/// <c>list.Contains(v.Pet)</c> where the foreign key points to no document of the reference's type: the document was deleted, or is of another type.
/// The reference is null then, as in <c>v.Pet == pet</c>, whatever the key is (#614).
/// </summary>
public class ListContainsMissingReferenceTests(ListContainsMissingReferenceTests.Fixture fixture) : IClassFixture<ListContainsMissingReferenceTests.Fixture>
{
    public interface IHasId
    {
        int Id { get; }
    }

    // Not mapped.
    public abstract class Being : IHasId
    {
        public int Id { get; set; }
    }

    public class Pet : Being;

    private class Stranger : Being;

    // The principal of this one-to-one is the visit.
    public class Chip
    {
        public int Id { get; set; }
        public int? VisitId { get; set; }
    }

    public interface IBarks;

    public class Dog : Pet, IBarks;

    public class Cat : Pet;

    // The key is stored as text.
    public class Owner
    {
        public int Id { get; set; }
        public int? PetId { get; set; }
        public Pet? Pet { get; set; }
    }

    public class Visit
    {
        public int Id { get; set; }
        public int? PetId { get; set; }
        public Pet? Pet { get; set; }
        public int? GuideId { get; set; }
        public Dog? Guide { get; set; }
        public int? OwnerId { get; set; }
        public Owner? Owner { get; set; }
        public int MustId { get; set; }
        public Pet Must { get; set; } = null!;
        public int? HiddenId { get; set; }
        public Hidden? Hidden { get; set; }
        public Chip? Chip { get; set; }
        public int? PlantId { get; set; }
        public Plant? Plant { get; set; }
        public int? BagId { get; set; }
        public Dictionary<string, object>? Bag { get; set; }
    }

    public class Plant
    {
        public int Id { get; set; }
    }

    // Mapped as an entity of its own, not as a plant.
    public class Tree : Plant;

    // Has a query filter.
    public class Hidden
    {
        public int Id { get; set; }
        public bool Gone { get; set; }
    }

    // Dog 1, cat 2 and dog 3 are there, 9 was deleted. Owner 1 is there, 9 isn't.
    private static readonly Pet[] StoredPets = [new Dog { Id = 1 }, new Cat { Id = 2 }, new Dog { Id = 3 }];

    private static readonly Visit[] Stored =
    [
        new() { Id = 1, PetId = 1, GuideId = 1, OwnerId = 1, MustId = 1, HiddenId = 1 },
        new() { Id = 2, PetId = 2, GuideId = 2, OwnerId = 2, MustId = 2, HiddenId = 2 }, // the guide is a cat
        new() { Id = 3, PetId = 9, GuideId = 9, OwnerId = 9, MustId = 9, HiddenId = 9 }, // all deleted
        new() { Id = 4, PetId = null, GuideId = null, OwnerId = null, MustId = 1 },
        new() { Id = 5, PetId = 3, GuideId = 3, OwnerId = 1, MustId = 2 }
    ];

    // What a list can hold: also the entity of a document that was deleted since, and a dog in .NET with the key of a cat.
    private static readonly Dictionary<string, int?[]> Keys = new()
    {
        ["one"] = [1],
        ["deleted"] = [9],
        ["another type"] = [2],
        ["several"] = [1, 2, 9],
        ["null"] = [null],
        ["one and null"] = [1, null],
        ["deleted and null"] = [9, null],
        ["empty"] = []
    };

    public static TheoryData<string> Lists => new(Keys.Keys);

    [Theory, MemberData(nameof(Lists))]
    public void A_reference(string list)
    {
        var pets = Keys[list].Select(k => k is { } id ? new Pet { Id = id } : null).ToList();

        Check(v => pets.Contains(v.Pet), v => Contains(list, PetOf(v.PetId)));
        Check(v => !pets.Contains(v.Pet), v => !Contains(list, PetOf(v.PetId)));
        Check(v => v.Id > 1 && pets.Contains(v.Pet), v => v.Id > 1 && Contains(list, PetOf(v.PetId)));
        Check(v => v.Id == 1 || pets.Contains(v.Pet), v => v.Id == 1 || Contains(list, PetOf(v.PetId)));
    }

    [Theory, MemberData(nameof(Lists))]
    public void A_reference_to_a_derived_type(string list)
    {
        var dogs = Keys[list].Select(k => k is { } id ? new Dog { Id = id } : null).ToList();

        Check(v => dogs.Contains(v.Guide), v => Contains(list, DogOf(v.GuideId)));
        Check(v => !dogs.Contains(v.Guide), v => !Contains(list, DogOf(v.GuideId)));
    }

    [Theory, MemberData(nameof(Lists))]
    public void A_reference_with_a_converted_key(string list)
    {
        var owners = Keys[list].Select(k => k is { } id ? new Owner { Id = id } : null).ToList();

        Check(v => owners.Contains(v.Owner), v => Contains(list, v.OwnerId == 1 ? 1 : null));
        Check(v => !owners.Contains(v.Owner), v => !Contains(list, v.OwnerId == 1 ? 1 : null));
    }

    [Theory, MemberData(nameof(Lists))]
    public void A_required_reference(string list)
    {
        var pets = Keys[list].Select(k => k is { } id ? new Pet { Id = id } : null).ToList();

        // EF Core joins a required reference with an inner join, so a visit without the document is in neither result.
        Check(v => pets.Contains(v.Must), v => v.MustId != 9 && Contains(list, v.MustId));
        Check(v => !pets.Contains(v.Must), v => v.MustId != 9 && !Contains(list, v.MustId));
    }

    [Theory, MemberData(nameof(Lists))]
    public void A_reference_of_a_reference(string list)
    {
        var pets = Keys[list].Select(k => k is { } id ? new Pet { Id = id } : null).ToList();

        // Owner 1 has a pet that was deleted.
        Check(v => pets.Contains(v.Owner!.Pet), _ => Contains(list, null));
    }

    [Theory, MemberData(nameof(Lists))]
    public void Followed_by_other_operators(string list)
    {
        var pets = Keys[list].Select(k => k is { } id ? new Pet { Id = id } : null).ToList();
        var expected = Stored.Where(v => Contains(list, PetOf(v.PetId))).ToList();
        using var db = fixture.CreateContext();

        Assert.Equal(expected.Count, db.Visits.Count(v => pets.Contains(v.Pet)));
        Assert.Equal(expected.Count != 0, db.Visits.Any(v => pets.Contains(v.Pet)));
        Assert.Equal(expected.Count == 5, db.Visits.All(v => pets.Contains(v.Pet)));
        Assert.Equal(expected.Select(v => v.Id).Take(2), db.Visits.Where(v => pets.Contains(v.Pet)).OrderBy(v => v.Id).Take(2).Select(v => v.Id));
        Assert.Equal(
            Stored.OrderBy(v => v.Id).Take(3).Where(expected.Contains).Select(v => v.Id),
            db.Visits.OrderBy(v => v.Id).Take(3).Where(v => pets.Contains(v.Pet)).Select(v => v.Id).ToList().Order());
        Assert.Equal(
            expected.Select(v => (v.Id, PetOf(v.PetId))),
            db.Visits.Include(v => v.Pet).Where(v => pets.Contains(v.Pet)).OrderBy(v => v.Id).ToList().Select(v => (v.Id, v.Pet?.Id)));
        Assert.Equal(
            expected.Where(v => DogOf(v.GuideId) == 1).Select(v => v.Id),
            db.Visits.Where(v => pets.Contains(v.Pet)).Where(v => v.Guide!.Id == 1).Select(v => v.Id).ToList().Order());
    }

    [Theory, MemberData(nameof(Lists))]
    public void A_list_of_a_type_outside_the_model(string list)
    {
        // The stranger and the text are equal to no pet, whatever their keys are.
        var beings = Keys[list].Select(k => k is { } id ? new Pet { Id = id } : null).Append<Being?>(new Stranger { Id = 3 }).ToList();
        var withIds = beings.ToList<IHasId?>();
        var objects = beings.Append<object?>("3").Append(3).ToList();
        IEnumerable<object?> sequence = objects;
        var array = objects.ToArray();

        foreach (var filter in new Expression<Func<Visit, bool>>[]
                 {
                     v => beings.Contains(v.Pet), v => withIds.Contains(v.Pet), v => objects.Contains(v.Pet), v => sequence.Contains(v.Pet),
                     v => array.Contains(v.Pet)
                 })
        {
            Check(filter, v => Contains(list, PetOf(v.PetId)));
            Check(Expression.Lambda<Func<Visit, bool>>(Expression.Not(filter.Body), filter.Parameters), v => !Contains(list, PetOf(v.PetId)));
        }

        Check(v => objects.Contains(v.Guide), v => Contains(list, DogOf(v.GuideId)));
    }

    [Fact]
    public void A_constant_list_of_a_type_outside_the_model()
    {
        // EF.Constant makes the list a constant of the query.
        var objects = new List<object?> { new Pet { Id = 1 }, new Stranger { Id = 3 }, "3", new Pet { Id = 9 } };
        Check(v => EF.Constant(objects).Contains(v.Pet), v => PetOf(v.PetId) == 1);

        // Another list, because EF Core 8 takes the same one for the same query.
        List<object?> withNull = [.. objects, null];
        Check(v => EF.Constant(withNull).Contains(v.Pet), v => PetOf(v.PetId) is 1 or null);
    }

    // The type of an item doesn't say whether it is such an entity, or the cast fails for some rows.
    [Fact]
    public void A_list_of_object_is_refused_if_its_items_can_be_mistaken()
    {
        var objects = new List<object?> { new Tree { Id = 1 }, new Dictionary<string, object> { ["Other"] = 1 }, new Dog { Id = 1 } };

        Refused(v => objects.Contains(v.Plant));
        Refused(v => objects.Contains(v.Bag));
        Refused(v => objects.Contains((IBarks?)v.Pet));
        Refused(v => EF.Constant(objects).Contains(v.Plant));

        void Refused(Expression<Func<Visit, bool>> filter)
        {
            using var db = fixture.CreateContext();
            Assert.Throws<NativeTranslationNotSupportedException>(() => db.Visits.Where(filter).Select(v => v.Id).ToList());
        }
    }

    [Theory, MemberData(nameof(Lists))]
    public void A_reference_to_a_type_with_a_query_filter(string list)
    {
        var hidden = Keys[list].Select(k => k is { } id ? new Hidden { Id = id } : null).ToList();

        // 2 is filtered out, 9 was deleted.
        Check(v => hidden.Contains(v.Hidden), v => Contains(list, v.HiddenId == 1 ? 1 : null));
        Check(v => !hidden.Contains(v.Hidden), v => !Contains(list, v.HiddenId == 1 ? 1 : null));
    }

    [Theory, MemberData(nameof(Lists))]
    public void A_one_to_one_from_the_principal(string list)
    {
        var chips = Keys[list].Select(k => k is { } id ? new Chip { Id = id } : null).ToList();

        // Chip 1 belongs to visit 2, and chip 2 to visit 1.
        Check(v => chips.Contains(v.Chip), v => Contains(list, ChipOf(v.Id)));
        Check(v => !chips.Contains(v.Chip), v => !Contains(list, ChipOf(v.Id)));
    }

    private static int? ChipOf(int visit) => visit switch { 1 => 2, 2 => 1, _ => null };

    private static int? PetOf(int? key) => StoredPets.FirstOrDefault(p => p.Id == key)?.Id;

    private static int? DogOf(int? key) => StoredPets.OfType<Dog>().FirstOrDefault(p => p.Id == key)?.Id;

    private static bool Contains(string list, int? key) => Keys[list].Contains(key);

    private void Check(Expression<Func<Visit, bool>> filter, Func<Visit, bool> expected)
    {
        using var db = fixture.CreateContext();
        Assert.Equal(Stored.Where(expected).Select(v => v.Id), db.Visits.Where(filter).Select(v => v.Id).ToList().Order());
    }

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Visit> Visits => Set<Visit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Pet>().ToCollection("pets");
            modelBuilder.Entity<Dog>();
            modelBuilder.Entity<Cat>();
            modelBuilder.Entity<Hidden>().ToCollection("hidden").HasQueryFilter(h => !h.Gone);
            modelBuilder.Entity<Chip>().ToCollection("chips");
            modelBuilder.Entity<Plant>().ToCollection("plants");
            modelBuilder.Entity<Tree>().HasBaseType((Type?)null).ToCollection("trees");
            modelBuilder.SharedTypeEntity<Dictionary<string, object>>("Bag", b =>
            {
                b.ToCollection("bags").IndexerProperty<int>("Id").HasElementName("_id");
                b.HasKey("Id");
            });
            modelBuilder.Entity<Owner>(b =>
            {
                b.ToCollection("owners").Property(o => o.Id).HasConversion(i => "o" + i, s => int.Parse(s.Substring(1)));
                b.HasOne(o => o.Pet).WithMany().HasForeignKey(o => o.PetId);
            });
            modelBuilder.Entity<Visit>(b =>
            {
                b.ToCollection("visits");
                b.HasOne(v => v.Pet).WithMany().HasForeignKey(v => v.PetId);
                b.HasOne(v => v.Hidden).WithMany().HasForeignKey(v => v.HiddenId);
                b.HasOne(v => v.Plant).WithMany().HasForeignKey(v => v.PlantId);
                b.HasOne("Bag", "Bag").WithMany().HasForeignKey("BagId");
                b.HasOne(v => v.Chip).WithOne().HasForeignKey<Chip>(c => c.VisitId);
                b.HasOne(v => v.Guide).WithMany().HasForeignKey(v => v.GuideId);
                b.HasOne(v => v.Must).WithMany().HasForeignKey(v => v.MustId).IsRequired();
                b.HasOne(v => v.Owner).WithMany().HasForeignKey(v => v.OwnerId);
                b.Property(v => v.OwnerId).HasConversion(new ValueConverter<int, string>(i => "o" + i, s => int.Parse(s.Substring(1))));
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            string Key(int? key, string prefix = "") => key is null ? "null" : prefix == "" ? $"{key}" : $"'{prefix}{key}'";
            Insert("pets", StoredPets.Select(p => $"{{ _id: {p.Id}, _t: '{p.GetType().Name}' }}"));
            Insert("hidden", ["{ _id: 1, Gone: false }", "{ _id: 2, Gone: true }"]);
            Insert("chips", ["{ _id: 1, VisitId: 2 }", "{ _id: 2, VisitId: 1 }"]);
            Insert("owners", ["{ _id: 'o1', PetId: 9 }"]);
            Insert("visits", Stored.Select(v =>
                $"{{ _id: {v.Id}, PetId: {Key(v.PetId)}, GuideId: {Key(v.GuideId)}, OwnerId: {Key(v.OwnerId, "o")}, MustId: {v.MustId}, HiddenId: {Key(v.HiddenId)} }}"));
        }

        private void Insert(string collection, IEnumerable<string> documents)
            => MongoDatabase.GetCollection<BsonDocument>(collection).InsertMany(documents.Select(BsonDocument.Parse));

        public Context CreateContext()
            => new(new DbContextOptionsBuilder()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName).Options);
    }
}
