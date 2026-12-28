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
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Owned items whose key the user declared as the owner's key and properties of their own. The owner's key isn't stored, so one property of their
/// own is a plain element, and only several are stored together in <c>_id</c>.
/// </summary>
public class OwnedCompositeKeyTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Fact]
    public void Items_are_stored_with_an_id_only_if_their_key_has_several_properties_of_their_own()
    {
        using var db = Create(out var stored);

        Assert.Equal(BsonDocument.Parse("{ A: 'a', B: 'b' }"), stored["One"][0]);
        Assert.Equal(BsonDocument.Parse("{ _id: { TwoId: 1, A: 'a', B: 'b' } }"), stored["Two"][0]);
    }

    [Fact]
    public void Queries_read_the_key_property_where_it_is_stored()
    {
        using var db = Create(out _);

        Assert.Equal(1, db.Roots.Count(x => x.One.Any(p => p.A == "c")));
        Assert.Equal(0, db.Roots.Count(x => x.One.Any(p => p.A == "x")));
        Assert.Equal(1, db.Roots.Count(x => x.One.Count(p => p.A != "c") == 1));
        Assert.ThrowsAny<InvalidOperationException>(() => db.Roots.Select(x => x.One.Max(p => p.B)).Single());
        Assert.Equal(["c", "a"], db.Roots.SelectMany(x => x.One).OrderByDescending(p => p.A).Select(p => p.A).ToList());

        Assert.Equal(1, db.Roots.Count(x => x.Two.Any(p => p.B == "d")));
        Assert.Equal(0, db.Roots.Count(x => x.Two.Any(p => p.B == "x")));
    }

    [Fact]
    public void Set_operators_compare_the_key_property_and_do_not_combine_items_stored_differently()
    {
        using var db = Create(out _);

        Assert.Equal(2, db.Roots.Select(x => x.One.Distinct().Count()).Single());
        Assert.Equal(2, db.Roots.Select(x => x.Two.Distinct().Count()).Single());
        Assert.Equal(1, db.Roots.Select(x => x.Two.Take(1).Union(x.Two.Take(1)).Count()).Single());

        Assert.ThrowsAny<InvalidOperationException>(() => db.Roots.Select(x => x.One.Union(x.Two).Count()).Single());
        Assert.ThrowsAny<InvalidOperationException>(() => db.Roots.Count(x => x.One.Union(x.Two).Count() == 3));
    }

    private PairDb Create(out BsonDocument stored)
    {
        var name = "OwnedKey" + Guid.NewGuid().ToString("N");
        using (var db = new PairDb(database, name))
        {
            db.Add(
                new Root
                {
                    Id = 1,
                    One = [new() { A = "a", B = "b" }, new() { A = "c", B = "b" }],
                    Two = [new() { A = "a", B = "b" }, new() { A = "a", B = "d" }]
                });
            db.SaveChanges();
        }

        stored = database.MongoDatabase.GetCollection<BsonDocument>(name).Find(FilterDefinition<BsonDocument>.Empty).Single();
        return new PairDb(database, name);
    }

    public class Root
    {
        public int Id { get; set; }
        public List<Pair> One { get; set; } = [];
        public List<Pair> Two { get; set; } = [];
    }

    public class Pair
    {
        public string A { get; set; } = "";
        public string B { get; set; } = "";
    }

    private sealed class PairDb(TemporaryDatabaseFixture fixture, string collection) : DbContext
    {
        public DbSet<Root> Roots { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Root>(b =>
            {
                b.ToCollection(collection);
                b.OwnsMany(r => r.One, i => { i.WithOwner().HasForeignKey("OneId"); i.HasKey("OneId", "A"); });
                b.OwnsMany(r => r.Two, i => { i.WithOwner().HasForeignKey("TwoId"); i.HasKey("TwoId", "A", "B"); });
            });
    }
}
