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
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// EF Core calls the two sides of a joined row <c>Outer</c> and <c>Inner</c>. An object of the row's entity that has such a name isn't one of them.
/// </summary>
public class JoinedMemberNamedLikeOwnedObjectTests(JoinedMemberNamedLikeOwnedObjectTests.Fixture fixture)
    : IClassFixture<JoinedMemberNamedLikeOwnedObjectTests.Fixture>
{
    public class Fabric
    {
        public string? Name { get; set; }
        public int Weight { get; set; }
        public Care? Care { get; set; }
    }

    public class Care
    {
        public string? Label { get; set; }
    }

    public class Maker
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Weight { get; set; }
        public Care? Care { get; set; }
    }

    public class Garment
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public Fabric? Inner { get; set; }
        public Fabric? Outer { get; set; }
        public int? MakerId { get; set; }
        public Maker? Maker { get; set; }
        public int? ParentId { get; set; }
        public Garment? Parent { get; set; }
    }

    public class Box
    {
        public int Id { get; set; }
        public int Inner { get; set; }
        public int? MakerId { get; set; }
        public Maker? Maker { get; set; }
    }

    // The same with complex values.
    public class Coat
    {
        public int Id { get; set; }
        public Fabric Inner { get; set; } = null!;
        public Fabric Outer { get; set; } = null!;
        public int? MakerId { get; set; }
        public Maker? Maker { get; set; }
    }

    // Garment 1: made by Acme. 2: made by Zeta, of fabrics that are called like Acme. 3: no maker.
    [Fact]
    public void A_filter_reads_the_joined_entity()
    {
        Check([1], q => q.Where(g => g.Maker!.Name == "Acme"));
        Check([2], q => q.Where(g => g.Maker!.Name != "Acme" && g.Maker != null));
        Check([1], q => q.Where(g => EF.Property<string>(g.Maker!, "Name") == "Acme"));
        Check([1], q => q.Where(g => g.Maker!.Name!.StartsWith("A")));
        Check([1], q => q.Where(g => g.Maker!.Weight < 5 && g.Maker != null));
        Check([1], q => q.Where(g => g.Maker!.Care!.Label == "cold"));
        // Both in one filter.
        Check([2], q => q.Where(g => g.Maker!.Name == "Zeta" && g.Inner!.Name == "Acme"));
        Check([2], q => q.Where(g => g.Outer!.Name == "Acme" && g.Maker != null));
        Check([3], q => q.Where(g => g.Maker == null));
    }

    [Fact]
    public void An_order_and_an_aggregate_read_the_joined_entity()
    {
        using var db = fixture.CreateContext();
        var garments = db.Garments.Where(g => g.MakerId != null);

        Assert.Equal([1, 2], garments.OrderBy(g => g.Maker!.Name).Select(g => g.Id).ToList());
        Assert.Equal([2, 1], garments.OrderByDescending(g => g.Maker!.Weight).Select(g => g.Id).ToList());
        Assert.Equal("Zeta", garments.Max(g => g.Maker!.Name));
        Assert.Equal(12, garments.Sum(g => g.Maker!.Weight));
        Assert.Equal(1, garments.Count(g => g.Maker!.Name == "Acme"));
        Assert.True(garments.Any(g => g.Maker!.Name == "Zeta"));
        Assert.Equal(1, garments.First(g => g.Maker!.Name == "Acme").Id);
        Assert.Equal(["Acme", "Zeta"], garments.OrderBy(g => g.Id).Select(g => g.Maker!.Name).ToList());
        Assert.Equal(["Acme 1", "Zeta 1"], garments.GroupBy(g => g.Maker!.Name).Select(g => g.Key + " " + g.Count()).ToList().Order());
    }

    [Fact]
    public void An_explicit_join_reads_the_side_that_the_query_names()
    {
        using var db = fixture.CreateContext();
        var rows = db.Garments.Join(db.Makers, g => g.MakerId, m => m.Id, (g, m) => new { Inner = m, Outer = g });
        var pairs = db.Garments.Join(db.Makers, g => g.MakerId, m => m.Id, (g, m) => new { g, m });

        Assert.Equal([1], rows.Where(r => r.Inner.Name == "Acme").Select(r => r.Outer.Id).ToList());
        Assert.Equal([1], rows.Where(r => r.Outer.Name == "shirt").Select(r => r.Outer.Id).ToList());
        Assert.Equal([1], rows.Where(r => r.Outer.Inner!.Name == "silk").Select(r => r.Outer.Id).ToList());
        Assert.Equal([1, 2], rows.OrderBy(r => r.Inner.Name).Select(r => r.Outer.Id).ToList());
        Assert.Equal([1], pairs.Where(r => r.m.Name == "Acme").Select(r => r.g.Id).ToList());
        Assert.Equal([2], pairs.Where(r => r.g.Inner!.Name == "Acme").Select(r => r.g.Id).ToList());
    }

    [Fact]
    public void A_complex_value_with_such_a_name()
    {
        using var db = fixture.CreateContext();
        var coats = db.Coats.AsNoTracking();

        Assert.Equal([1], coats.Where(c => c.Maker!.Name == "Acme").Select(c => c.Id).ToList());
        Assert.Equal([3, 1, 2], coats.OrderBy(c => c.Maker!.Name).Select(c => c.Id).ToList());
        Assert.Equal([2], coats.Where(c => c.Inner.Name == "Acme" && c.Maker != null).Select(c => c.Id).ToList());
    }

    // EF Core puts the selector into the filter, so only the second one reads a joined row.
    [Fact]
    public void A_projected_row_with_such_a_name()
    {
        using var db = fixture.CreateContext();
        var garments = db.Garments.AsNoTracking().OrderBy(g => g.Id);

        Assert.Equal([1], garments.Select(g => new { g.Id, Inner = g.Outer }).Where(r => r.Inner!.Name == "wool").Select(r => r.Id).ToList());
        Assert.Equal([1], garments.Select(g => new { g.Id, Inner = g.Maker }).Where(r => r.Inner!.Name == "Acme").Select(r => r.Id).ToList());
    }

    [Fact]
    public void A_query_filter_reads_the_joined_entity()
    {
        using var db = fixture.CreateContext(onlyAcme: true);

        Assert.Equal([1], db.Garments.Select(g => g.Id).ToList());
        Assert.Equal([1], db.Garments.ToList().Select(g => g.Id));
        Assert.Equal(1, db.Garments.Count());
        Assert.Equal(3, db.Garments.IgnoreQueryFilters().Count());
    }

    // A number, which isn't an object with members.
    [Fact]
    public void A_reference_is_compared_if_a_number_has_such_a_name()
    {
        using var db = fixture.CreateContext();
        var acme = db.Makers.Single(m => m.Id == 1);

        Assert.Equal([2], db.Boxes.Where(b => b.Maker == null).Select(b => b.Id).ToList());
        Assert.Equal([1], db.Boxes.Where(b => b.Maker != null).Select(b => b.Id).ToList());
        Assert.Equal([1], db.Boxes.Where(b => b.Maker == acme).Select(b => b.Id).ToList());
        Assert.Equal([1], db.Boxes.Where(b => b.Maker!.Name == "Acme").Select(b => b.Id).ToList());
    }

    // The same class on both sides.
    [Fact]
    public void A_reference_to_an_entity_of_the_same_type()
    {
        using var db = fixture.CreateContext();

        Assert.Equal([2], db.Garments.Where(g => g.Parent!.Name == "shirt").Select(g => g.Id).ToList());
        Assert.Equal([2], db.Garments.Where(g => g.Parent!.Inner!.Name == "silk").Select(g => g.Id).ToList());
        Assert.Equal([1, 3], db.Garments.Where(g => g.Parent == null).OrderBy(g => g.Id).Select(g => g.Id).ToList());
    }

    private void Check(int[] expected, Func<IQueryable<Garment>, IQueryable<Garment>> query)
    {
        using var db = fixture.CreateContext();
        Assert.Equal(expected, query(db.Garments).Select(g => g.Id).ToList().Order());
        Assert.Equal(expected, query(db.Garments.Include(g => g.Maker)).ToList().Select(g => g.Id).Order());
        Assert.Equal(expected.Length, query(db.Garments).Count());
    }

    private class FilteredContext(DbContextOptions options) : Context(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Garment>().HasQueryFilter(g => g.Maker!.Name == "Acme");
        }
    }

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Box> Boxes => Set<Box>();
        public DbSet<Garment> Garments => Set<Garment>();
        public DbSet<Coat> Coats => Set<Coat>();
        public DbSet<Maker> Makers => Set<Maker>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Maker>().ToCollection("makers").OwnsOne(m => m.Care);
            modelBuilder.Entity<Box>().ToCollection("boxes").HasOne(b => b.Maker).WithMany().HasForeignKey(b => b.MakerId);
            modelBuilder.Entity<Garment>(b =>
            {
                b.HasOne(g => g.Parent).WithMany().HasForeignKey(g => g.ParentId);
                b.ToCollection("garments");
                b.OwnsOne(g => g.Inner, f => f.OwnsOne(i => i.Care));
                b.OwnsOne(g => g.Outer, f => f.OwnsOne(o => o.Care));
                b.HasOne(g => g.Maker).WithMany().HasForeignKey(g => g.MakerId);
            });
            modelBuilder.Entity<Coat>(b =>
            {
                b.ToCollection("coats");
                b.ComplexProperty(c => c.Inner, f => f.Ignore(i => i.Care));
                b.ComplexProperty(c => c.Outer, f => f.Ignore(o => o.Care));
                b.HasOne(c => c.Maker).WithMany().HasForeignKey(c => c.MakerId);
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            Insert("makers", "{ _id: 1, Name: 'Acme', Weight: 4, Care: { Label: 'cold' } }", "{ _id: 2, Name: 'Zeta', Weight: 8, Care: { Label: 'warm' } }");
            string[] garments =
            [
                "{ _id: 1, Name: 'shirt', MakerId: 1, Inner: { Name: 'silk', Weight: 9, Care: { Label: 'dry' } }, Outer: { Name: 'wool', Weight: 9, Care: { Label: 'dry' } } }",
                "{ _id: 2, Name: 'skirt', MakerId: 2, ParentId: 1, Inner: { Name: 'Acme', Weight: 1, Care: { Label: 'cold' } }, Outer: { Name: 'Acme', Weight: 1, Care: { Label: 'cold' } } }",
                "{ _id: 3, Name: 'scarf', MakerId: null, Inner: { Name: 'Acme', Weight: 1 }, Outer: { Name: 'shirt', Weight: 1 } }"
            ];
            Insert("garments", garments);
            Insert("coats", garments);
            Insert("boxes", "{ _id: 1, Inner: 5, MakerId: 1 }", "{ _id: 2, Inner: 6, MakerId: null }");
        }

        private void Insert(string collection, params string[] documents)
            => MongoDatabase.GetCollection<BsonDocument>(collection).InsertMany(documents.Select(BsonDocument.Parse));

        public Context CreateContext(bool onlyAcme = false)
        {
            var options = new DbContextOptionsBuilder()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName).Options;
            return onlyAcme ? new FilteredContext(options) : new Context(options);
        }
    }
}
