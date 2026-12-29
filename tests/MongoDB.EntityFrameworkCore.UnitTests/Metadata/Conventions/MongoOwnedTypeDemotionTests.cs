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

using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.UnitTests.Metadata.Conventions;

/// <summary>
/// Tests for when a type that was reached through a navigation is embedded in its owner and when it is its own document (#65),
/// beyond the basics covered by <see cref="MongoRelationshipDiscoveryConventionTests"/>.
/// </summary>
public static class MongoOwnedTypeDemotionTests
{
    // ---- Properties that are not mapped are not part of the model, so they cannot make a type a root ----

    [Fact]
    public static void Unmapped_collection_of_a_base_class_of_the_owner_does_not_stop_the_type_being_embedded()
    {
        // Audit.Touched is [NotMapped], so Audit holds no collection of its owner's base class and is embedded in Order.
        using var db = new ModelDbContext(mb => mb.Entity<BaseOrder>());

        var audit = db.Model.FindEntityType(typeof(BaseAudit))!;
        Assert.NotNull(audit.FindOwnership());
        Assert.Equal(typeof(BaseOrder), audit.FindOwnership()!.PrincipalEntityType.ClrType);
    }

    [Fact]
    public static void Unmapped_collection_of_an_interface_of_the_owner_does_not_stop_the_type_being_embedded()
    {
        using var db = new ModelDbContext(mb => mb.Entity<InterfaceOrder>());

        Assert.NotNull(db.Model.FindEntityType(typeof(InterfaceHistory))!.FindOwnership());
    }

    [Fact]
    public static void Unmapped_collection_of_an_explicit_root_does_not_make_the_type_a_root()
    {
        // Doc.Things is [NotMapped]: nothing in Doc's document refers to a Thing, so Doc stays embedded in its holder.
        using var db = new ModelDbContext(mb =>
        {
            mb.Entity<UnmappedThing>();
            mb.Entity<UnmappedHolder>();
        });

        var doc = db.Model.FindEntityType(typeof(UnmappedDoc))!;
        Assert.NotNull(doc.FindOwnership());
        Assert.Empty(db.Model.FindEntityType(typeof(UnmappedHolder))!.GetForeignKeys());
    }

    class BaseEntity
    {
        public ObjectId _id { get; set; }
    }

    class BaseOrder : BaseEntity
    {
        public BaseAudit Audit { get; set; }
    }

    class BaseAudit
    {
        public string Who { get; set; }

        [NotMapped]
        public List<BaseEntity> Touched { get; set; }
    }

    interface IAggregate;

    class InterfaceOrder : IAggregate
    {
        public ObjectId _id { get; set; }
        public InterfaceHistory History { get; set; }
    }

    class InterfaceHistory
    {
        public string Who { get; set; }

        [NotMapped]
        public List<IAggregate> Related { get; set; }
    }

    class UnmappedHolder
    {
        public ObjectId _id { get; set; }
        public UnmappedDoc Doc { get; set; }
    }

    class UnmappedDoc
    {
        public string Name { get; set; }

        [NotMapped]
        public List<UnmappedThing> Things { get; set; }
    }

    class UnmappedThing
    {
        public ObjectId _id { get; set; }
    }

    // ---- A type that holds a collection of its would-be owner is a document of its own ----

    [Fact]
    public static void Type_that_holds_a_collection_of_its_would_be_owner_is_a_root()
    {
        // Doc.Recent is a mapped collection of Holder, which would own Doc. The collection makes Doc the principal of a
        // one-to-many relationship with Holder, so the two are related documents, not parent and embedded child.
        using var db = new ModelDbContext(mb => mb.Entity<RecentHolder>());

        var doc = db.Model.FindEntityType(typeof(RecentDoc))!;
        Assert.Null(doc.FindOwnership());
        Assert.True(doc.IsDocumentRoot());
        var holder = db.Model.FindEntityType(typeof(RecentHolder))!;
        Assert.Same(doc, Assert.Single(holder.GetForeignKeys()).PrincipalEntityType);
    }

    class RecentHolder
    {
        public ObjectId _id { get; set; }
        public RecentDoc Doc { get; set; }
    }

    class RecentDoc
    {
        public ObjectId _id { get; set; }
        public List<RecentHolder> Recent { get; set; }
    }

    // ---- A navigation that is not mapped is not a reference ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void Unmapped_navigation_to_an_embedded_type_is_not_an_outside_reference(bool ownerFirst)
    {
        // Referrer.Link is [NotMapped], so nothing outside Owner's document refers to Link even though Link refers to Referrer.
        using var db = new ModelDbContext(mb =>
        {
            if (ownerFirst)
            {
                mb.Entity<HiddenOwner>();
                mb.Entity<HiddenReferrer>();
            }
            else
            {
                mb.Entity<HiddenReferrer>();
                mb.Entity<HiddenOwner>();
            }
        });

        Assert.NotNull(db.Model.FindEntityType(typeof(HiddenLink))!.FindOwnership());
    }

    class HiddenOwner
    {
        public ObjectId _id { get; set; }
        public HiddenLink Link { get; set; }
    }

    class HiddenLink
    {
        public string Name { get; set; }
        public HiddenReferrer Back { get; set; }
    }

    class HiddenReferrer
    {
        public ObjectId _id { get; set; }

        [NotMapped]
        public HiddenLink Link { get; set; }
    }

    // ---- Explicit configuration is never undone ----

    [Fact]
    public static void Explicit_OwnsOne_is_not_undone_by_an_outside_reference()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            using var db = new ModelDbContext(mb =>
            {
                mb.Entity<ExplicitHolder>().OwnsOne(h => h.Game);
                mb.Entity<ExplicitLevel>();
            });
            _ = db.Model;
        });

        Assert.Contains("Unable to determine the relationship", exception.Message);
    }

    [Fact]
    public static void Owned_attribute_is_not_undone_by_an_outside_reference()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            using var db = new ModelDbContext(mb =>
            {
                mb.Entity<AttributeHolder>();
                mb.Entity<AttributeLevel>();
            });
            _ = db.Model;
        });

        Assert.Contains("Unable to determine the relationship", exception.Message);
    }

    [Fact]
    public static void Owned_type_configured_with_Owned_of_T_is_not_undone_by_an_outside_reference()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            using var db = new ModelDbContext(mb =>
            {
                mb.Owned<ConfiguredGame>();
                mb.Entity<ConfiguredHolder>();
                mb.Entity<ConfiguredLevel>();
            });
            _ = db.Model;
        });

        Assert.Contains("Unable to determine the relationship", exception.Message);
    }

    class ExplicitHolder
    {
        public ObjectId _id { get; set; }
        public ExplicitGame Game { get; set; }
    }

    class ExplicitGame
    {
        public ObjectId _id { get; set; }
        public List<ExplicitLevel> Levels { get; set; }
    }

    class ExplicitLevel
    {
        public ObjectId _id { get; set; }
        public ExplicitGame Game { get; set; }
    }

    class AttributeHolder
    {
        public ObjectId _id { get; set; }
        public AttributeGame Game { get; set; }
    }

    [Microsoft.EntityFrameworkCore.Owned]
    class AttributeGame
    {
        public ObjectId _id { get; set; }
        public List<AttributeLevel> Levels { get; set; }
    }

    class AttributeLevel
    {
        public ObjectId _id { get; set; }
        public AttributeGame Game { get; set; }
    }

    class ConfiguredHolder
    {
        public ObjectId _id { get; set; }
        public ConfiguredGame Game { get; set; }
    }

    class ConfiguredGame
    {
        public ObjectId _id { get; set; }
        public List<ConfiguredLevel> Levels { get; set; }
    }

    class ConfiguredLevel
    {
        public ObjectId _id { get; set; }
        public ConfiguredGame Game { get; set; }
    }

    // ---- Types that derive from a type that stops being embedded follow it ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void Derived_type_of_a_type_that_stops_being_embedded_joins_its_hierarchy(bool separateHolders)
    {
        using var db = new ModelDbContext(mb =>
        {
            if (separateHolders)
            {
                mb.Entity<SpecialHolder>();
                mb.Entity<GameHolder>();
            }
            else
            {
                mb.Entity<BothHolder>();
            }

            mb.Entity<GameLevel>();
        });

        var game = db.Model.FindEntityType(typeof(PlayedGame))!;
        var special = db.Model.FindEntityType(typeof(SpecialGame))!;
        Assert.Null(game.FindOwnership());
        Assert.Null(special.FindOwnership());
        Assert.Same(game, special.BaseType);
    }

    class BothHolder
    {
        public ObjectId _id { get; set; }
        public PlayedGame Game { get; set; }
        public SpecialGame Special { get; set; }
    }

    class GameHolder
    {
        public ObjectId _id { get; set; }
        public PlayedGame Game { get; set; }
    }

    class SpecialHolder
    {
        public ObjectId _id { get; set; }
        public SpecialGame Special { get; set; }
    }

    class PlayedGame
    {
        public ObjectId _id { get; set; }
        public List<GameLevel> Levels { get; set; }
    }

    class SpecialGame : PlayedGame
    {
        public string Extra { get; set; }
    }

    class GameLevel
    {
        public ObjectId _id { get; set; }
        public PlayedGame Game { get; set; }
    }

    // ---- A type that stops being embedded must not keep the key it was given as an embedded type ----

    [Fact]
    public static void Type_that_stops_being_embedded_uses_its_own_key_property()
    {
        using var db = new ModelDbContext(mb =>
        {
            mb.Entity<KeyedHolder>();
            mb.Entity<KeyedLevel>();
        });

        var game = db.Model.FindEntityType(typeof(KeyedGame))!;
        Assert.Null(game.FindOwnership());
        var key = Assert.Single(game.GetKeys());
        var property = Assert.Single(key.Properties);
        Assert.Equal(nameof(KeyedGame.Id), property.Name);
        Assert.False(property.IsShadowProperty());
    }

    [Fact]
    public static void Type_that_stops_being_embedded_and_has_no_key_is_rejected_with_a_missing_key_error()
    {
        // Game was embedded in a collection, which gave it a shadow key made of its owner's key and an ordinal. That key means
        // nothing for a document of its own, so the model must be rejected instead of silently keeping it.
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            using var db = new ModelDbContext(mb =>
            {
                mb.Entity<KeylessHolder>();
                mb.Entity<KeylessLevel>();
            });
            _ = db.Model;
        });

        Assert.Contains("primary key", exception.Message);
        Assert.Contains(nameof(KeylessGame), exception.Message);
    }

    class KeyedHolder
    {
        public ObjectId _id { get; set; }
        public List<KeyedGame> Games { get; set; }
    }

    class KeyedGame
    {
        public int Id { get; set; }
        public List<KeyedLevel> Levels { get; set; }
    }

    class KeyedLevel
    {
        public ObjectId _id { get; set; }
        public KeyedGame Game { get; set; }
    }

    class KeylessHolder
    {
        public ObjectId _id { get; set; }
        public List<KeylessGame> Games { get; set; }
    }

    class KeylessGame
    {
        public string Name { get; set; }
        public List<KeylessLevel> Levels { get; set; }
    }

    class KeylessLevel
    {
        public ObjectId _id { get; set; }
        public KeylessGame Game { get; set; }
    }

    // ---- The result does not depend on the order in which types are registered ----

    [Fact]
    public static void Derived_type_joins_the_hierarchy_when_its_root_is_registered_after_the_holder()
    {
        using var db = new ModelDbContext(mb =>
        {
            mb.Entity<OrderHolder>();
            mb.Entity<OrderBlog>();
        });

        var featured = db.Model.FindEntityType(typeof(OrderFeaturedBlog))!;
        Assert.Null(featured.FindOwnership());
        Assert.Same(db.Model.FindEntityType(typeof(OrderBlog)), featured.BaseType);
    }

    [Fact]
    public static void Derived_type_joins_the_hierarchy_when_its_root_is_registered_before_the_holder()
    {
        using var db = new ModelDbContext(mb =>
        {
            mb.Entity<OrderBlog>();
            mb.Entity<OrderHolder>();
        });

        var featured = db.Model.FindEntityType(typeof(OrderFeaturedBlog))!;
        Assert.Null(featured.FindOwnership());
        Assert.Same(db.Model.FindEntityType(typeof(OrderBlog)), featured.BaseType);
    }

    class OrderBlog
    {
        public ObjectId _id { get; set; }
        public string Title { get; set; }
    }

    class OrderFeaturedBlog : OrderBlog
    {
        public string Extra { get; set; }
    }

    class OrderHolder
    {
        public ObjectId _id { get; set; }
        public OrderFeaturedBlog Featured { get; set; }
    }

    // ---- A relationship to a type that was already embedded in more than one place (#427) ----

    public static TheoryData<string, string> Relationships_to_a_type_embedded_twice => new()
    {
        { "HasOne", "TwiceHolder.Main" },
        { "HasOne, then another entity type", "TwiceHolder.Main" },
        { "HasOne after another entity type", "TwiceHolder.Main" },
        { "HasOne with a one-to-one foreign key", "TwiceHolder.Main" },
        { "HasOne and OwnsMany", "TwiceHolder.Main" },
        { "HasOne for one of two references", "TwoReferences.First" },
        { "HasOne to a type embedded in another entity type", "OneReference.Main" },
        { "HasMany with WithMany", "TwiceHolder.Items" },
        { "ForeignKey attribute", "AttributeReference.Main" }
    };

    [Theory]
    [MemberData(nameof(Relationships_to_a_type_embedded_twice))]
    public static void Relationship_to_a_type_embedded_twice_says_to_register_the_type_first(string shape, string navigation)
    {
        // EF Core names a type that is embedded twice after its owner and navigation (TwiceHolder.Main#TwiceItem), and HasOne finds that
        // named type instead of making TwiceItem an entity type.
        using var db = new ModelDbContext(mb =>
        {
            switch (shape)
            {
                case "HasOne":
                    mb.Entity<TwiceHolder>().HasOne(h => h.Main).WithMany();
                    break;
                case "HasOne, then another entity type":
                    // This was a NullReferenceException.
                    mb.Entity<TwiceHolder>().HasOne(h => h.Main).WithMany();
                    mb.Entity<TwiceNote>();
                    break;
                case "HasOne after another entity type":
                    mb.Entity<TwiceNote>();
                    mb.Entity<TwiceHolder>().HasOne(h => h.Main).WithMany();
                    break;
                case "HasOne with a one-to-one foreign key":
                    mb.Entity<TwiceHolder>().HasOne(h => h.Main).WithOne().HasForeignKey<TwiceHolder>("MainKey");
                    break;
                case "HasOne and OwnsMany":
                    mb.Entity<TwiceHolder>().OwnsMany(h => h.Items);
                    mb.Entity<TwiceHolder>().HasOne(h => h.Main).WithMany();
                    break;
                case "HasOne for one of two references":
                    mb.Entity<TwoReferences>().HasOne(h => h.First).WithMany();
                    break;
                case "HasOne to a type embedded in another entity type":
                    mb.Entity<TwiceHolder>();
                    mb.Entity<OneReference>().HasOne(h => h.Main).WithMany();
                    break;
                case "HasMany with WithMany":
                    mb.Entity<TwiceHolder>().HasMany(h => h.Items).WithMany();
                    break;
                case "ForeignKey attribute":
                    mb.Entity<AttributeReference>();
                    mb.Entity<TwiceNote>();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(shape));
            }
        });

        var message = Assert.Throws<InvalidOperationException>(() => db.Model).Message;
        Assert.Contains($"'{navigation}'", message);
        Assert.Contains("call 'modelBuilder.Entity<TwiceItem>()' before", message);
    }

    [Fact]
    public static void Type_embedded_twice_can_still_be_registered_after_the_relationship_and_another_entity_type()
    {
        using var db = new ModelDbContext(mb =>
        {
            mb.Entity<TwiceHolder>().HasOne(h => h.Main).WithMany();
            mb.Entity<TwiceNote>();
            mb.Entity<TwiceItem>();
        });

        var item = db.Model.FindEntityType(typeof(TwiceItem))!;
        Assert.True(item.IsDocumentRoot());
        var holder = db.Model.FindEntityType(typeof(TwiceHolder))!;
        Assert.Same(item, holder.FindNavigation(nameof(TwiceHolder.Main))!.TargetEntityType);
        Assert.Same(item, holder.FindNavigation(nameof(TwiceHolder.Items))!.TargetEntityType);
        Assert.True(db.Model.FindEntityType(typeof(TwiceNote))!.IsDocumentRoot());
    }

    [Fact]
    public static void Type_registered_before_the_relationship_keeps_the_configuration_of_the_relationship()
    {
        // What the message of the refusal says to do.
        using var db = new ModelDbContext(mb =>
        {
            mb.Entity<TwiceItem>();
            mb.Entity<TwiceHolder>().HasOne(h => h.Main).WithMany().HasForeignKey("MainKey").OnDelete(DeleteBehavior.Restrict);
            mb.Entity<TwiceNote>();
        });

        var foreignKey = db.Model.FindEntityType(typeof(TwiceHolder))!.FindNavigation(nameof(TwiceHolder.Main))!.ForeignKey;
        Assert.True(foreignKey.PrincipalEntityType.IsDocumentRoot());
        Assert.Equal("MainKey", Assert.Single(foreignKey.Properties).Name);
        Assert.Equal(DeleteBehavior.Restrict, foreignKey.DeleteBehavior);
    }

    [Fact]
    public static void Type_with_a_DbSet_keeps_the_configuration_of_the_relationship()
    {
        using var db = new TwiceSetsDbContext();

        var foreignKey = db.Model.FindEntityType(typeof(TwiceHolder))!.FindNavigation(nameof(TwiceHolder.Main))!.ForeignKey;
        Assert.True(foreignKey.PrincipalEntityType.IsDocumentRoot());
        Assert.Equal("MainKey", Assert.Single(foreignKey.Properties).Name);
    }

    class TwiceSetsDbContext : DbContext
    {
        public DbSet<TwiceHolder> Holders { get; set; }
        public DbSet<TwiceItem> Items { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<TwiceHolder>().HasOne(h => h.Main).WithMany().HasForeignKey("MainKey");
    }

    class AttributeReference
    {
        public string Id { get; set; }
        public string MainId { get; set; }

        [ForeignKey(nameof(MainId))]
        public TwiceItem Main { get; set; }

        public List<TwiceItem> Items { get; set; }
        public List<TwiceNote> Notes { get; set; }
    }

    class TwiceHolder
    {
        public string Id { get; set; }
        public List<TwiceItem> Items { get; set; }
        public List<TwiceNote> Notes { get; set; }
        public TwiceItem Main { get; set; }
    }

    class TwiceItem
    {
        public string Id { get; set; }
    }

    class TwiceNote
    {
        public string Id { get; set; }
    }

    class TwoReferences
    {
        public string Id { get; set; }
        public TwiceItem First { get; set; }
        public TwiceItem Second { get; set; }
    }

    class OneReference
    {
        public string Id { get; set; }
        public TwiceItem Main { get; set; }
    }

    // ---- A relationship to a type that is embedded and stays embedded (#461) ----

    public static TheoryData<string, string> Relationships_that_stay_embedded => new()
    {
        { "HasMany", "TwiceHolder.Items" },
        { "HasMany with WithOne", "TwiceHolder.Items" },
        { "HasMany with WithOne and a foreign key", "TwiceHolder.Items" },
        { "HasOne", "TwiceHolder.Main" },
        { "HasOne with WithOne", "TwiceHolder.Main" },
        { "HasOne with WithOne and a foreign key on the target", "TwiceHolder.Main" },
        { "HasOne inside an embedded type", "OneReference.Main" },
        { "HasMany with an inverse", "TwiceParent.Children" },
        { "HasMany after Owned", "TwiceHolder.Items" }
    };

    [Theory]
    [MemberData(nameof(Relationships_that_stay_embedded))]
    public static void Relationship_that_leaves_its_target_embedded_logs_a_warning(string shape, string navigation)
    {
        // These models were built without a word before there was a warning, so there can be embedded data: they are not refused.
        List<EventData> warnings = [];
        using var db = new ModelDbContext(mb =>
        {
            switch (shape)
            {
                case "HasMany":
                    mb.Entity<TwiceHolder>().HasMany(h => h.Items);
                    break;
                case "HasMany with WithOne":
                    mb.Entity<TwiceHolder>().HasMany(h => h.Items).WithOne();
                    break;
                case "HasMany with WithOne and a foreign key":
                    mb.Entity<TwiceHolder>().HasMany(h => h.Items).WithOne().HasForeignKey("OwnerKey");
                    break;
                case "HasOne":
                    mb.Entity<TwiceHolder>().HasOne(h => h.Main);
                    break;
                case "HasOne with WithOne":
                    mb.Entity<TwiceHolder>().HasOne(h => h.Main).WithOne();
                    break;
                case "HasOne with WithOne and a foreign key on the target":
                    mb.Entity<TwiceHolder>().HasOne(h => h.Main).WithOne().HasForeignKey<TwiceItem>("OwnerKey");
                    break;
                case "HasOne inside an embedded type":
                    mb.Entity<TwiceHolder>();
                    mb.Entity<ReferenceHolder>().OwnsOne(h => h.Reference, b => b.HasOne(r => r.Main).WithOne());
                    break;
                case "HasMany with an inverse":
                    mb.Entity<TwiceParent>().HasMany(p => p.Children).WithOne(c => c.Parent);
                    break;
                case "HasMany after Owned":
                    mb.Owned<TwiceItem>();
                    mb.Entity<TwiceHolder>().HasMany(h => h.Items).WithOne();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(shape));
            }
        }, CaptureIgnoredRelationships(warnings));

        _ = db.Model;

        var warning = Assert.IsType<NavigationEventData>(Assert.Single(warnings));
        var embedded = (INavigation)warning.Navigation;
        Assert.Equal(navigation, $"{embedded.DeclaringEntityType.ClrType.Name}.{embedded.Name}");
        Assert.True(embedded.ForeignKey.IsOwnership);
        Assert.Contains($"'{navigation}'", warning.ToString());
    }

    public static TheoryData<string> Embedded_types_that_were_not_configured_as_relationships =>
    [
        "By convention",
        "OwnsMany and OwnsOne",
        "OwnsMany with a foreign key",
        "HasMany, then OwnsMany",
        "Owned",
        "Navigation",
        "Inverse by convention",
        "Inverse with a ForeignKey attribute",
        "Join type of a many-to-many relationship",
        "Join type of a many-to-many relationship with its relationships configured"
    ];

    [Theory]
    [MemberData(nameof(Embedded_types_that_were_not_configured_as_relationships))]
    public static void Embedded_type_that_was_not_configured_as_a_relationship_logs_no_warning(string shape)
    {
        List<EventData> warnings = [];
        using var db = new ModelDbContext(mb =>
        {
            switch (shape)
            {
                case "By convention":
                    mb.Entity<TwiceHolder>();
                    break;
                case "OwnsMany and OwnsOne":
                    mb.Entity<TwiceHolder>().OwnsMany(h => h.Items);
                    mb.Entity<TwiceHolder>().OwnsOne(h => h.Main);
                    break;
                case "OwnsMany with a foreign key":
                    mb.Entity<TwiceHolder>().OwnsMany(h => h.Items).WithOwner().HasForeignKey("OwnerKey");
                    break;
                case "HasMany, then OwnsMany":
                    // What the warning says to do if the type should be embedded.
                    mb.Entity<TwiceHolder>().HasMany(h => h.Items).WithOne();
                    mb.Entity<TwiceHolder>().OwnsMany(h => h.Items);
                    break;
                case "Owned":
                    mb.Owned<TwiceItem>();
                    mb.Entity<TwiceHolder>();
                    break;
                case "Navigation":
                    mb.Entity<TwiceHolder>().Navigation(h => h.Main).IsRequired();
                    break;
                case "Inverse by convention":
                    mb.Entity<TwiceParent>();
                    break;
                case "Inverse with a ForeignKey attribute":
                    mb.Entity<AttributeParent>();
                    break;
                case "Join type of a many-to-many relationship":
                    // The links are saved and loaded as part of the category's document.
                    mb.Entity<LinkedProduct>().HasMany(p => p.Categories).WithMany(c => c.Products).UsingEntity<CategoryLink>();
                    break;
                case "Join type of a many-to-many relationship with its relationships configured":
                    mb.Entity<LinkedCategory>().HasMany(c => c.Products).WithMany(p => p.Categories).UsingEntity<CategoryLink>(
                        l => l.HasOne(x => x.Product).WithMany(),
                        l => l.HasOne(x => x.Category).WithMany(c => c.Links));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(shape));
            }
        }, CaptureIgnoredRelationships(warnings));

        Assert.Contains(db.Model.GetEntityTypes(), e => e.IsOwned());
        Assert.Empty(warnings);
    }

    [Fact]
    public static void Relationship_to_a_type_that_was_registered_first_is_made_without_a_warning()
    {
        // What the warning says to do if the type should have a collection of its own.
        List<EventData> warnings = [];
        using var db = new ModelDbContext(mb =>
        {
            mb.Entity<TwiceItem>();
            mb.Entity<TwiceHolder>().HasMany(h => h.Items).WithOne().HasForeignKey("OwnerKey");
        }, CaptureIgnoredRelationships(warnings));

        var foreignKey = db.Model.FindEntityType(typeof(TwiceHolder))!.FindNavigation(nameof(TwiceHolder.Items))!.ForeignKey;
        Assert.False(foreignKey.IsOwnership);
        Assert.Equal("OwnerKey", Assert.Single(foreignKey.Properties).Name);
        Assert.Empty(warnings);
    }

    [Fact]
    public static void Relationship_with_a_delete_behavior_that_leaves_its_target_embedded_logs_a_warning()
    {
        // EF11 refuses the delete behavior, with a message about ownership that the user didn't ask for. The warning comes first.
        List<EventData> warnings = [];
        using var db = new ModelDbContext(
            mb => mb.Entity<TwiceHolder>().HasMany(h => h.Items).WithOne().OnDelete(DeleteBehavior.Restrict),
            CaptureIgnoredRelationships(warnings));

#if EF11
        Assert.Throws<InvalidOperationException>(() => db.Model);
#else
        _ = db.Model;
#endif

        Assert.Single(warnings);
    }

    [Fact]
    public static void Warning_for_a_relationship_that_leaves_its_target_embedded_can_be_made_an_error()
    {
        using var db = new ModelDbContext(
            mb => mb.Entity<TwiceHolder>().HasMany(h => h.Items).WithOne(),
            o => o.ConfigureWarnings(w => w.Throw(MongoEventId.RelationshipToEmbeddedTypeIgnored)));

        var message = Assert.Throws<InvalidOperationException>(() => db.Model).Message;
        Assert.Contains("MongoEventId.RelationshipToEmbeddedTypeIgnored", message);
    }

    static Action<DbContextOptionsBuilder> CaptureIgnoredRelationships(List<EventData> warnings)
        => o => o.LogTo(
            (id, level) => id == MongoEventId.RelationshipToEmbeddedTypeIgnored && level == LogLevel.Warning,
            warnings.Add);

    class ReferenceHolder
    {
        public string Id { get; set; }
        public OneReference Reference { get; set; }
    }

    class TwiceParent
    {
        public string Id { get; set; }
        public List<TwiceChild> Children { get; set; }
        public TwiceChild Favorite { get; set; }
    }

    class TwiceChild
    {
        public string Id { get; set; }
        public TwiceParent Parent { get; set; }
    }

    class LinkedCategory
    {
        public int Id { get; set; }
        public List<CategoryLink> Links { get; set; }
        public List<LinkedProduct> Products { get; set; }
    }

    class LinkedProduct
    {
        public int Id { get; set; }
        public List<LinkedCategory> Categories { get; set; }
    }

    class CategoryLink
    {
        public int? ProductId { get; set; }
        public int? CategoryId { get; set; }
        public LinkedProduct Product { get; set; }
        public LinkedCategory Category { get; set; }
    }

    class AttributeParent
    {
        public string Id { get; set; }
        public List<AttributeChild> Children { get; set; }
        public AttributeChild Favorite { get; set; }
    }

    class AttributeChild
    {
        public string Id { get; set; }
        public string OwnerId { get; set; }

        [ForeignKey(nameof(OwnerId))]
        public AttributeParent Parent { get; set; }
    }

    sealed class ModelDbContext(Action<ModelBuilder> configure, Action<DbContextOptionsBuilder>? configureOptions = null) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder
                .UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, NoModelCache>();
            configureOptions?.Invoke(optionsBuilder);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => configure(modelBuilder);
    }

    sealed class NoModelCache : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => new object();
    }
}
