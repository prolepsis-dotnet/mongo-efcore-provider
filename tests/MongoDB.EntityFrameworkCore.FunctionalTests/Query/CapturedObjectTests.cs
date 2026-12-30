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

using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// An object of the client that a <c>Select</c> puts in the row, and a later operator reads a member of (<c>Select(x => new { f = filter, x.Id }).Where(p => p.f.City == "q")</c>, #280).
/// The member is a value that is known before the query runs. LINQ to objects gives the expected rows.
/// </summary>
public class CapturedObjectTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    // Each runs with two objects: the second one meets the query that was compiled for the first.
    private static readonly Dictionary<string, Func<IQueryable<Order>, string, IEnumerable<object?>>> Queries = new()
    {
        ["owned, filter"] = (q, c) => { var f = new Address { City = c }; return q.Select(x => new { f, x.Id }).Where(p => p.f.City == "q").Select(p => (object)p.Id); },
        ["owned, compared with the row"] = (q, c) => { var f = new Address { City = c }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == p.f.City).Select(p => new { p.Id, p.f.City }); },
        ["owned, sort"] = (q, c) => { var f = new Address { City = c }; return q.Select(x => new { f, x.Id, x.Title }).OrderBy(p => p.f.City).ThenByDescending(p => p.Id).Select(p => new { p.Id }); },
        ["owned, whole rows"] = (q, c) => { var f = new Address { City = c }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title != p.f.City).AsEnumerable().Select(p => p.Id + p.f.City); },
        ["owned, count"] = (q, c) => { var f = new Address { City = c }; return [q.Select(x => new { f, x.Title }).Count(p => p.Title == p.f.City)]; },
        ["owned, any"] = (q, c) => { var f = new Address { City = c }; return [q.Select(x => new { f, x.Title }).Any(p => p.Title == p.f.City + "x")]; },
        ["owned, group"] = (q, c) => { var f = new Address { City = c }; return q.Select(x => new { f, x.Id, x.Title }).GroupBy(p => p.Title == p.f.City).Select(g => new { g.Key, N = g.Count() }); },
        ["owned, sum in a group"] = (q, c) => { var f = new Address { City = c, Zone = c.Length }; return q.Select(x => new { f, x.Id, x.Title }).GroupBy(p => p.Title).Select(g => new { g.Key, N = g.Sum(p => p.Id + p.f.Zone) }); },
        ["owned, nested object"] = (q, c) => { var f = new Address { Geo = new() { Lat = c.Length } }; return q.Select(x => new { f, x.Id }).Where(p => p.Id > p.f.Geo!.Lat).Select(p => new { p.Id }); },
        ["owned, null check"] = (q, c) => { var f = c == "q" ? null : new Address { City = c }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.f == null || p.Title == p.f.City).Select(p => new { p.Id }); },
        ["owned, guarded by another variable"] = (q, c) => { var n = c.Length; var f = n > 1 ? new Address { City = c } : null; return q.Select(x => new { f, n, x.Id, x.Title }).Where(p => p.n > 1 && p.Title == p.f!.City).Select(p => new { p.Id }); },
        ["owned, null check in a conditional"] = (q, c) => { var f = c == "q" ? null : new Address { City = c }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == (p.f != null ? p.f.City : "s")).Select(p => new { p.Id }); },
        // EF Core takes `x == null ? null : x.Member` for `x.Member`.
        ["owned, null or a member"] = (q, c) => { var f = c == "q" ? null : new Address { City = c }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == (p.f == null ? null : p.f.City)).Select(p => new { p.Id }); },
        ["owned, a member or null"] = (q, c) => { var f = c == "q" ? null : new Address { City = c }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title != (p.f != null ? p.f.City : null)).Select(p => new { p.Id }); },
        ["owned, null or a member, compared with null"] = (q, c) => { var f = c == "q" ? null : new Address { City = c }; return q.Select(x => new { f, x.Id }).Where(p => (p.f == null ? null : p.f.City) == null).Select(p => new { p.Id }); },
        ["owned, null or a member, in the result"] = (q, c) => { var f = c == "q" ? null : new Address { City = c }; return q.Select(x => new { f, x.Id }).Where(p => p.Id > 1).Select(p => new { p.Id, C = p.f == null ? null : p.f.City }); },
        ["owned, null or a number"] = (q, c) => { var f = c == "q" ? null : new Address { Zone = 2 }; return q.Select(x => new { f, x.Id }).Where(p => p.Id == (p.f == null ? (int?)null : p.f.Zone)).Select(p => new { p.Id }); },
        ["owned, null or a nested member"] = (q, c) => { var f = new Address { Geo = c == "q" ? null : new() { Lat = 2 } }; return q.Select(x => new { f, x.Id }).Where(p => p.Id == (p.f.Geo == null ? (int?)null : p.f.Geo.Lat)).Select(p => new { p.Id }); },
        ["owned, null or a member with the row"] = (q, c) => { var f = c == "q" ? null : new Address { City = "" }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => (p.f == null ? null : p.f.City + p.Title) == "rr").Select(p => new { p.Id }); },
        ["owned, null or a member of the row"] = (q, c) => { var f = new Address { City = c }; return q.Select(x => new { f, x.Id, x.Home }).Where(p => (p.Home == null ? null : p.Home.City) == p.f.City).Select(p => new { p.Id }); },
        ["owned, null check of a nested object"] = (q, c) => { var f = new Address { Geo = c == "q" ? null : new() { Lat = 1 } }; return q.Select(x => new { f, x.Id }).Where(p => p.f.Geo != null && p.Id > p.f.Geo.Lat).Select(p => new { p.Id }); },
        ["owned, list member"] = (q, c) => { var f = new Address { Names = [c, "s"] }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.f.Names.Contains(p.Title)).Select(p => new { p.Id }); },
        ["owned, after paging"] = (q, c) => { var f = new Address { City = c }; return q.OrderBy(x => x.Id).Take(2).Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == p.f.City).Select(p => new { p.Id }); },
        ["owned, page size"] = (q, c) => { var f = new Address { Zone = c.Length }; return q.Select(x => new { f, x.Id, x.Title }).OrderBy(p => p.Id + p.f.Zone).Take(f.Zone).Select(p => new { p.Id }); },
        ["owned, beside the entity"] = (q, c) => { var f = new Address { City = c }; return q.Select(x => new { f, x }).Where(p => p.x.Home.City == p.f.City).Select(p => new { p.x.Id }); },
        ["owned, two steps"] = (q, c) => { var f = new Address { City = c }; return q.Select(x => new { f, x }).Select(r => new { G = r.f, r.x.Title, r.x.Id }).Where(p => p.Title == p.G.City).Select(p => new { p.Id }); },
        ["owned, query syntax"] = (q, c) => { var f = new Address { City = c }; return from x in q let g = f where x.Title == g.City select new { x.Id }; },
        ["owned, method of the member"] = (q, c) => { var f = new Address { City = c }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == p.f.City.Trim().ToLowerInvariant()).Select(p => new { p.Id }); },
        ["complex, filter"] = (q, c) => { var f = new Spot { City = c }; return q.Select(x => new { f, x.Id }).Where(p => p.f.City == "q").Select(p => new { p.Id }); },
        ["complex, compared with the row"] = (q, c) => { var f = new Spot { City = c }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == p.f.City).Select(p => new { p.Id, p.f.City }); },
        ["unmapped, filter"] = (q, c) => { var f = new Filter { City = c }; return q.Select(x => new { f, x.Id }).Where(p => p.f.City == "q").Select(p => new { p.Id }); },
        ["unmapped, compared with the row"] = (q, c) => { var f = new Filter { City = c }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == p.f.City).Select(p => new { p.Id, p.f.City }); },
        ["unmapped, anonymous"] = (q, c) => { var f = new { City = c, In = new { N = 1 } }; return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == p.f.City || p.Id == p.f.In.N).Select(p => new { p.Id }); },
        ["unmapped, tuple"] = (q, c) => { var f = Tuple.Create(c, 2); return q.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == p.f.Item1 && p.Id < p.f.Item2).Select(p => new { p.Id }); },
        ["unmapped, date"] = (q, c) => { var f = new DateTime(2020, c.Length, 3, 0, 0, 0, DateTimeKind.Utc); return q.Select(x => new { f, x.Id }).Where(p => p.Id == p.f.Day).Select(p => new { p.Id }); }
    };

    public static TheoryData<string> Cases => new(Queries.Keys);

    [Theory, MemberData(nameof(Cases))]
    public void Reads_a_member_of_an_object_without_an_identity(string name)
    {
        using var db = Create();
        foreach (var city in new[] { "q", "rr" })
        {
            Assert.Equal(
                Queries[name](Orders().AsQueryable(), city).Select(r => r?.ToString()).Order(),
                Queries[name](db.Orders.AsNoTracking(), city).Select(r => r?.ToString()).Order());
        }
    }

    [Fact]
    public void Throws_for_a_member_of_an_object_that_is_null()
    {
        using var db = Create();
        Address? none = null;
        Assert.Throws<NullReferenceException>(() => db.Orders.Select(x => new { f = none, x.Id, x.Title }).Where(p => p.Title == p.f!.City).ToList());
    }

    [Fact]
    public void Reads_a_member_of_the_argument_of_a_compiled_query()
    {
        var query = EF.CompileQuery((Db db, Address f) => db.Orders.Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == p.f.City).Select(p => p.Id));
        using var db = Create();
        Assert.Equal([1], query(db, new Address { City = "q" }));
        Assert.Equal([2], query(db, new Address { City = "rr" }));
    }

    // One value is computed from the argument before the member is known to be one, and the other after that.
    [Fact]
    public void Keeps_the_values_of_a_compiled_query_apart()
    {
        var query = EF.CompileQuery(
            (Db db, Address f, Address other) => db.Orders.Where(x => x.Home.City == other.City).Select(x => new { f, x.Id, x.Title }).Where(p => p.Title == p.f.City).Select(p => p.Id));
        using var db = Create();
        Assert.Equal([1], query(db, new Address { City = "q" }, new Address { City = "rr" }));
        Assert.Equal([2], query(db, new Address { City = "rr" }, new Address { City = "q" }));
        Assert.Empty(query(db, new Address { City = "q" }, new Address { City = "q" }));
    }

    // Which object it is counts, not only what it contains: the user's decision in #280. The object itself can be used directly.
    [Fact]
    public void Refuses_a_member_of_an_object_with_an_identity()
    {
        using var db = Create();
        var orders = db.Orders.AsNoTracking();
        var shop = new Shop { Id = 7, City = "q", Place = new() { City = "q" } };
        var tag = new Tag { Code = "c", City = "q" };
        var holder = new { Shop = shop };

        Refuses(orders.Select(x => new { f = shop, x.Id }).Where(p => p.f.City == "q"));
        Refuses(orders.Select(x => new { f = shop, x.Id, x.Title }).Where(p => p.Title == p.f.City));
        Refuses(orders.Select(x => new { f = shop, x.Id, x.Title }).Where(p => p.Title == p.f.Place.City));
        Refuses(orders.Select(x => new { f = holder, x.Id, x.Title }).Where(p => p.Title == p.f.Shop.City));
        Refuses(orders.Select(x => new { f = tag, x.Id, x.Title }).Where(p => p.Title == p.f.City));

        // Whatever the variable is declared as, and also where a method reads it.
        ICity city = shop;
        ShopBase shopBase = shop;
        var special = new SpecialShop { City = "q" };
        Refuses(orders.Select(x => new { f = city, x.Id, x.Title }).Where(p => p.Title == p.f.City));
        Refuses(orders.Select(x => new { f = shopBase, x.Id, x.Title }).Where(p => p.Title == p.f.Label));
        Refuses(orders.Select(x => new { f = shop, x.Id, x.Title }).Where(p => p.Title == ((ShopBase)p.f).Label));
        Refuses(orders.Select(x => new { f = special, x.Id, x.Title }).Where(p => p.Title == p.f.City));
        Refuses(orders.Select(x => new { f = shop, x.Id }).Where(p => p.f.Read().Length == p.Id));
        Refuses(orders.Select(x => new { f = shop, x.Id }).Where(p => ReadCity(p.f).Length == p.Id));

        // Each side of a set operation has an object of its own, which the rows don't tell apart.
        Address first = new() { City = "q" }, second = new() { City = "rr" };
        Refuses(orders.Select(x => new { f = first, x.Id }).Concat(orders.Select(x => new { f = second, x.Id })).Where(p => p.f.City == "q"));

        Assert.Equal([1], orders.Where(x => x.Title == shop.City).Select(x => x.Id).ToList());
        Assert.Equal([1], orders.Where(x => x.Title == tag.City).Select(x => x.Id).ToList());

        static void Refuses<T>(IQueryable<T> query)
            => Assert.Throws<NativeTranslationNotSupportedException>(() => query.ToList());
    }

    private static string ReadCity(Shop shop) => shop.City;

    // An argument that is an object, and one that has an object in it, whose member is a value already when the row is built.
    [Fact]
    public void Reads_a_member_of_an_object_in_the_argument_of_a_compiled_query()
    {
        var query = EF.CompileQuery((Db db, Holder h) => db.Orders.Select(x => new { f = h.Address, x.Id, x.Title }).Where(p => p.Title == p.f.City).Select(p => p.Id));
        using var db = Create();
        Assert.Equal([1], query(db, new Holder { Address = new() { City = "q" } }));
        Assert.Equal([2], query(db, new Holder { Address = new() { City = "rr" } }));
    }

    private static List<Order> Orders()
        => [New(1, "q", "rr"), New(2, "rr", "q"), New(3, "s", "q")];

    private static Order New(int id, string title, string city)
        => new() { Id = id, Title = title, Home = new() { City = city }, Spot = new() { City = city }, Tag = new() { Code = "t" + id } };

    private Db Create([CallerMemberName] string name = "")
    {
        name += Guid.NewGuid().ToString("N");
        using (var db = new Db(database, name))
        {
            db.AddRange(Orders());
            db.SaveChanges();
        }

        return new Db(database, name);
    }

    public class Order
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public Address Home { get; set; } = null!;
        public Spot Spot { get; set; } = null!;
        public Tag Tag { get; set; } = null!;
    }

    public class Address
    {
        public string City { get; set; } = "";
        public int Zone { get; set; }
        public List<string> Names { get; set; } = [];
        public Geo? Geo { get; set; }
    }

    public class Geo
    {
        public int Lat { get; set; }
    }

    public class Spot
    {
        public string City { get; set; } = "";
    }

    public class Tag
    {
        public string Code { get; set; } = "";
        public string City { get; set; } = "";
    }

    public interface ICity
    {
        string City { get; }
    }

    public abstract class ShopBase
    {
        public string Label { get; set; } = "";
    }

    public class Shop : ShopBase, ICity
    {
        public int Id { get; set; }
        public string City { get; set; } = "";
        public Spot Place { get; set; } = null!;

        public string Read() => City;
    }

    // Not in the model
    public class SpecialShop : Shop;

    public class Holder
    {
        public Address Address { get; set; } = null!;
    }

    public class Filter
    {
        public string City { get; set; } = "";
    }

    private sealed class Db(TemporaryDatabaseFixture fixture, string collection) : DbContext
    {
        public DbSet<Order> Orders { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection(collection);
                b.Property(o => o.Id).ValueGeneratedNever();
                b.OwnsOne(o => o.Home, a => a.OwnsOne(x => x.Geo));
                b.ComplexProperty(o => o.Spot);
                b.OwnsOne(o => o.Tag, t => t.HasKey(x => x.Code));
            });
            modelBuilder.Entity<Shop>(b =>
            {
                b.ToCollection(collection + "s");
                b.ComplexProperty(s => s.Place);
            });
        }
    }
}
