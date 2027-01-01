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
using MongoDB.Bson.Serialization.Attributes;

namespace MongoDB.EntityFrameworkCore.UnitTests.Metadata.Conventions;

public static class PrimaryKeyDiscoveryConventionTests
{
    [Fact]
    public static void Id_fields_are_identified_as_primary_keys_when_strings()
    {
        using var db = new MyDbContext();

        var entityType = db.Model.FindEntityType(typeof(Vendor));
        Assert.NotNull(entityType);
        var keys = entityType.GetKeys().ToArray();
        var expectedProperty = Utilities.GetPropertyInfo((Vendor v) => v._id);

        Assert.Single(keys);
        Assert.Single(keys[0].Properties, p => Equals(p.PropertyInfo, expectedProperty));
    }

    [Fact]
    public static void Id_field_are_identified_as_primary_keys_when_objectids()
    {
        using var db = new MyDbContext();

        var entityType = db.Model.FindEntityType(typeof(Customer));
        Assert.NotNull(entityType);
        var keys = entityType.GetKeys().ToArray();
        var expectedProperty = Utilities.GetPropertyInfo((Customer c) => c._id);

        Assert.Single(keys);
        Assert.Single(keys[0].Properties, p => Equals(p.PropertyInfo, expectedProperty));
    }

    [Fact]
    public static void Many_to_many_join_entity_gets_composite_primary_key_without_extra_shadow_property()
    {
        using var db = new ManyToManyDbContext();

        var joinEntityType = db.Model.GetEntityTypes().Single(e => e.ClrType == typeof(Dictionary<string, object>));

        var primaryKey = joinEntityType.FindPrimaryKey();
        Assert.NotNull(primaryKey);
        Assert.Equal(["FruitsId", "JamsId"], primaryKey.Properties.Select(p => p.Name).OrderBy(n => n));

        Assert.Equal(["FruitsId", "JamsId"], joinEntityType.GetProperties().Select(p => p.Name).OrderBy(n => n));
    }

    // The foreign key of an owned type is settled after its key was first made, in every one of these models.
    [Theory]
    [InlineData("composite key first", "SeatRow,SeatNumber")]
    [InlineData("composite key last", "SeatRow,SeatNumber")]
    [InlineData("composite key, owned by convention", "SeatRow,SeatNumber")]
    [InlineData("explicit shadow foreign key", "Owner")]
    [InlineData("foreign key property by convention", "OrderId")]
    [InlineData("explicit foreign key property", "Parent")]
    [InlineData("BsonId", "TicketCode")]
    public static void Key_of_owned_type_is_its_foreign_key(string configuration, string foreignKey)
    {
        using var db = new OwnedKeyDbContext(modelBuilder =>
        {
            switch (configuration)
            {
                case "composite key first":
                    modelBuilder.Entity<Seat>().HasKey(s => new { s.Row, s.Number });
                    modelBuilder.Entity<Seat>().OwnsOne(s => s.One);
                    modelBuilder.Entity<Seat>().OwnsMany(s => s.Many);
                    break;
                case "composite key last":
                    modelBuilder.Entity<Seat>().OwnsOne(s => s.One);
                    modelBuilder.Entity<Seat>().OwnsMany(s => s.Many);
                    modelBuilder.Entity<Seat>().HasKey(s => new { s.Row, s.Number });
                    break;
                case "composite key, owned by convention":
                    modelBuilder.Entity<Seat>().HasKey(s => new { s.Row, s.Number });
                    break;
                case "explicit shadow foreign key":
                    modelBuilder.Entity<Order>().OwnsOne(o => o.One, l => l.WithOwner().HasForeignKey("Owner"));
                    modelBuilder.Entity<Order>().OwnsMany(o => o.Many, l => l.WithOwner().HasForeignKey("Owner"));
                    break;
                case "foreign key property by convention":
                    modelBuilder.Entity<Order>();
                    break;
                case "explicit foreign key property":
                    modelBuilder.Entity<Order>().OwnsOne(o => o.One, l => l.WithOwner().HasForeignKey(x => x.Parent));
                    modelBuilder.Entity<Order>().OwnsMany(o => o.Many, l => l.WithOwner().HasForeignKey(x => x.Parent));
                    break;
                case "BsonId":
                    modelBuilder.Entity<Ticket>();
                    break;
            }
        });

        var owner = db.Model.GetEntityTypes().Single(e => !e.IsOwned());
        foreach (var (navigation, ordinal) in new[] { ("One", ""), ("Many", ",Id") })
        {
            var owned = owner.FindNavigation(navigation)!.TargetEntityType;
            Assert.Equal(foreignKey, string.Join(",", owned.FindOwnership()!.Properties.Select(p => p.Name)));

            var key = owned.FindPrimaryKey()!.Properties;
            Assert.Equal(foreignKey + ordinal, string.Join(",", key.Select(p => p.Name)));
            Assert.Equal(foreignKey, string.Join(",", key.Select(p => p.GetElementName()).Where(n => n != "")));
            Assert.Empty(owned.GetProperties().Where(p => p.IsShadowProperty()).Except(key));

            var nested = owned.FindNavigation(nameof(Line.Detail))!.TargetEntityType;
            Assert.Equal(nested.FindOwnership()!.Properties, nested.FindPrimaryKey()!.Properties);
            Assert.Equal(key, nested.FindOwnership()!.PrincipalKey.Properties);
            Assert.All(nested.FindPrimaryKey()!.Properties, p => Assert.Equal("", p.GetElementName()));

            // The names EF Core gives them, without a number, and nothing left of the ones it made on the way.
            Assert.Equal(
                key.Select(p => owned.ShortName() + p.Name).OrderBy(n => n, StringComparer.Ordinal),
                nested.GetProperties().Where(p => p.IsShadowProperty()).Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void Foreign_key_property_in_explicit_key_of_owned_type_is_not_stored(bool keyFirst)
    {
        using var db = new OwnedKeyDbContext(modelBuilder => modelBuilder.Entity<Order>(order =>
        {
            order.Ignore(o => o.Many);
            order.OwnsOne(o => o.One, line =>
            {
                if (keyFirst)
                {
                    line.HasKey(l => l.Parent);
                    line.WithOwner().HasForeignKey(l => l.Parent);
                }
                else
                {
                    line.WithOwner().HasForeignKey(l => l.Parent);
                    line.HasKey(l => l.Parent);
                }
            });
        }));

        var key = db.Model.FindEntityType(typeof(Order))!.FindNavigation("One")!.TargetEntityType.FindPrimaryKey()!;
        Assert.Equal("Parent", Assert.Single(key.Properties).Name);
        Assert.Equal("", key.Properties[0].GetElementName());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void Foreign_key_of_owned_type_is_only_indexed_when_configured(bool hasIndex)
    {
        using var db = new OwnedKeyDbContext(modelBuilder => modelBuilder.Entity<Order>().OwnsOne(o => o.One, line =>
        {
            if (hasIndex)
            {
                line.HasIndex(l => l.OrderId);
            }
        }));

        var owned = db.Model.FindEntityType(typeof(Order))!.FindNavigation("One")!.TargetEntityType;
        Assert.Equal(hasIndex ? ["OrderId"] : [], owned.GetIndexes().Select(i => Assert.Single(i.Properties).Name));
    }

    // A type that is owned until it is configured itself. Changing its key in that time used up the foreign key property.
    [Fact]
    public static void Relationship_to_type_that_is_owned_for_a_part_of_model_building_stays_required()
    {
        using var db = new OwnedKeyDbContext(modelBuilder =>
        {
            modelBuilder.Entity<Principal>(p => p.Property(x => x.Id).ValueGeneratedOnAdd());
            modelBuilder.Entity<Dependent>(d => d.Property(x => x.Id).ValueGeneratedOnAdd());
        });

        var dependent = db.Model.FindEntityType(typeof(Dependent))!;
        var foreignKey = Assert.Single(dependent.GetForeignKeys());
        Assert.False(dependent.IsOwned());
        Assert.True(foreignKey.IsRequired);
        Assert.Equal(DeleteBehavior.Cascade, foreignKey.DeleteBehavior);
        Assert.Equal("PrincipalId", Assert.Single(foreignKey.Properties).Name);
        Assert.Equal("Id", Assert.Single(dependent.FindPrimaryKey()!.Properties).Name);
    }

#nullable enable
    class Principal
    {
        public string Id { get; set; } = null!;
        public List<Dependent> Dependents { get; set; } = null!;
    }

    class Dependent
    {
        public string Id { get; set; } = null!;
        public string PrincipalId { get; set; } = null!;
        public Principal Principal { get; set; } = null!;
    }
#nullable restore

    class Seat
    {
        public int Row { get; set; }
        public int Number { get; set; }
        public Guest One { get; set; }
        public List<Guest> Many { get; set; }
    }

    class Ticket
    {
        [BsonId] public int Code { get; set; }
        public Guest One { get; set; }
        public List<Guest> Many { get; set; }
    }

    class Guest
    {
        public string Name { get; set; }
        public Detail Detail { get; set; }
    }

    class Order
    {
        public int Id { get; set; }
        public Line One { get; set; }
        public List<Line> Many { get; set; }
    }

    class Line
    {
        public int OrderId { get; set; }
        public int Parent { get; set; }
        public Detail Detail { get; set; }
    }

    class Detail
    {
        public string Text { get; set; }
    }

    // Has no DbSet: with one, the owner's key can be known before its owned types are found, which hides the problem.
    class OwnedKeyDbContext(Action<ModelBuilder> configure) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .EnableServiceProviderCaching(false)
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => configure(modelBuilder);
    }

    class Vendor
    {
        public string _id { get; set; }
        public string name { get; set; }
    }

    class Customer
    {
        public ObjectId _id { get; set; }
        public string name { get; set; }
    }

    class Fruit
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public List<Jam> Jams { get; } = new();
    }

    class Jam
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public List<Fruit> Fruits { get; } = new();
    }

    abstract class BaseDbContext : DbContext
    {
        public DbSet<Vendor> Vendors { get; set; }
        public DbSet<Customer> Customers { get; set; }
    }

    class MyDbContext : BaseDbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    }

    class ManyToManyDbContext : DbContext
    {
        public DbSet<Fruit> Fruits { get; set; }
        public DbSet<Jam> Jams { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Fruit>().HasMany(f => f.Jams).WithMany(j => j.Fruits);
    }
}
