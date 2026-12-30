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
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>GroupBy</c> with a whole owned object or complex value as the key, or as a member of it: grouped by the contents, for reading members of the key (#280).
/// The classes compare by contents, so LINQ to objects gives the expected rows.
/// </summary>
public class GroupByWholeObjectTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    // The order's own W, Kind and Lat differ from those of its objects: a read of the wrong one by name gives another value.
    private static readonly string[] Documents =
    [
        "{ _id: 1, W: 91, Kind: 'z', Own: { W: 1, height: null, Kind: 'Big', Tags: ['a'], At: ISODate('2020-01-01'), Geo: { Lat: 1 } }, Opt: { W: 1, height: 5, Kind: 'Big', At: ISODate('2020-01-01') }, Cmp: { W: 1, H: null, Spot: { Lat: 1 } } }",
        // Another order, a missing value instead of a null, and an element that isn't mapped
        "{ _id: 2, W: 92, Kind: 'z', Own: { Geo: { Lat: 1, Old: 2 }, At: ISODate('2020-01-01'), Tags: ['a'], Kind: 'Big', W: 1, Old: 1 }, Opt: { Old: 1, At: ISODate('2020-01-01'), Kind: 'Big', height: 5, W: 1 }, Cmp: { Old: 1, Spot: { Lat: 1 }, W: 1 } }",
        "{ _id: 3, W: 93, Kind: 'y', Own: { W: 1, height: 2, Kind: 'Big', Tags: ['a'], At: ISODate('2020-01-01'), Geo: { Lat: 1 } }, Opt: null, Cmp: { W: 1, H: 2, Spot: { Lat: 1 } } }",
        "{ _id: 4, W: 94, Kind: 'y', Own: { W: 2, height: null, Kind: 'Small', Tags: ['a'], At: ISODate('2021-01-01'), Geo: null }, Cmp: { W: 1, H: null, Spot: { Lat: 2 } } }",
        "{ _id: 5, W: 95, Kind: 'x', Own: { W: 2, height: null, Kind: 'Small', Tags: ['b'], At: ISODate('2021-01-01') }, Opt: { W: 2, height: null, Kind: 'Small', At: ISODate('2021-01-01'), Geo: { Lat: 3 } }, Cmp: { W: 3, H: 4, Spot: { Lat: 1 } } }"
    ];

    private static readonly Dictionary<string, Func<IQueryable<Order>, object>> Queries = new()
    {
        ["count"] = q => q.GroupBy(o => o.Own).Select(g => g.Count()),
        ["member"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, N = g.Count() }),
        ["bare member"] = q => q.GroupBy(o => o.Own).Select(g => g.Key.W),
        ["renamed element"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.H, N = g.Count() }),
        ["converted member"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.Kind, N = g.Count() }),
        ["date member"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.At, g.Key.At.Year, N = g.Count() }).AsEnumerable().Select(r => $"{r.At:s} {r.At.Kind} {r.Year} {r.N}"),
        ["computed from a member"] = q => q.GroupBy(o => o.Own).Select(g => new { X = g.Key.W * 10 + g.Count(), Y = g.Key.H ?? -1 }),
        ["nested member"] = q => q.Where(o => o.Own.Geo != null).GroupBy(o => o.Own).Select(g => new { g.Key.W, g.Key.Geo!.Lat, N = g.Count() }),
        ["nested object"] = q => q.GroupBy(o => o.Own.Geo).Select(g => new { None = g.Key == null, N = g.Count() }),
        ["nested null check"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, None = g.Key.Geo == null, N = g.Count() }),
        ["optional"] = q => q.GroupBy(o => o.Opt).Select(g => new { None = g.Key == null, N = g.Count() }),
        ["optional, member"] = q => q.GroupBy(o => o.Opt).Where(g => g.Key != null).Select(g => new { g.Key!.W, g.Key.H, N = g.Count() }),
        ["optional, conditional"] = q => q.GroupBy(o => o.Opt).Select(g => new { W = g.Key == null ? -1 : g.Key.W, N = g.Count() }),
        ["optional, nullable member"] = q => q.GroupBy(o => o.Opt).Select(g => new { W = g.Key == null ? (int?)null : g.Key.W, N = g.Count() }),
        ["filter by a member"] = q => q.GroupBy(o => o.Own).Where(g => g.Key.W == 1 && g.Key.H == null).Select(g => g.Count()),
        ["filter by a converted member"] = q => q.GroupBy(o => o.Own).Where(g => g.Key.Kind == Kind.Small).Select(g => g.Count()),
        ["filter by a missing object"] = q => q.GroupBy(o => o.Opt).Where(g => g.Key == null).Select(g => g.Count()),
        ["sort and page"] = q => Ordered(q.GroupBy(o => o.Own).OrderByDescending(g => g.Key.W).ThenBy(g => g.Count()).ThenBy(g => g.Key.H).Skip(1).Take(2).Select(g => new { g.Key.W, g.Key.H, N = g.Count() })),
        ["list member"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, g.Key.Tags, N = g.Count() }).AsEnumerable().Select(r => r.W + ":" + string.Join(",", r.Tags!) + r.N),
        ["count of a list member"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, T = g.Key.Tags!.Count, C = g.Key.Tags.Contains("a") }),
        ["computed from an optional object"] = q => q.GroupBy(o => o.Opt).Select(g => new { X = g.Key == null ? -1 : g.Key.W * 10 + g.Count() }),
        ["string from an optional object"] = q => q.GroupBy(o => o.Opt).Select(g => new { S = g.Key == null ? "-" : "w" + g.Key.W, N = g.Count() }),
        ["string from an optional object, tested the other way"] = q => q.GroupBy(o => o.Opt).Select(g => new { S = g.Key != null ? g.Key.W.ToString() : "-" }),
        ["string from an optional object, two tests"] = q => q.GroupBy(o => o.Opt).Select(g => new { S = g.Key != null && g.Key.W > 1 ? "w" + g.Key.W : "-" }),
        ["string from an optional object, either test"] = q => q.GroupBy(o => o.Opt).Select(g => new { S = g.Key == null || g.Key.W > 1 ? "-" : "w" + g.Key.W }),
        ["string from an optional object, negated test"] = q => q.GroupBy(o => o.Opt).Select(g => new { S = !(g.Key == null) ? "w" + g.Key.W : "-" }),
        ["string from an optional object, filtered"] = q => q.GroupBy(o => o.Opt).Where(g => g.Key != null && g.Count() > 0).Select(g => new { S = "w" + g.Key!.W }),
        ["string from an optional object in the key"] = q => q.GroupBy(o => new { o.Opt, o.Kind }).Select(g => new { S = g.Key.Opt == null ? "-" : "w" + g.Key.Opt.W, g.Key.Kind }),
        ["string from a nested optional object"] = q => q.GroupBy(o => o.Opt).Select(g => new { S = g.Key == null ? "-" : g.Key.Geo == null ? "." : "l" + g.Key.Geo.Lat + g.Key.W }),
        ["string from a nested optional object, one test"] = q => q.GroupBy(o => o.Own).Select(g => new { S = g.Key.Geo != null ? "l" + g.Key.Geo.Lat + g.Key.W : "-" }),
        ["comparison with a member of an optional object"] = q => q.GroupBy(o => o.Opt).Select(g => new { S = g.Key == null ? 0 : g.Key.W > 1 ? 1 : 2 }),
        ["aggregates"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, M = g.Max(o => o.W), S = g.Sum(o => o.Own.W), L = g.Min(o => o.Id) }),
        ["key in an element"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, N = g.Count(o => o.Id > g.Key.W), S = g.Sum(o => o.W + g.Key.W) }),
        ["list of the group"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, L = g.OrderBy(o => o.Id).Select(o => o.W).ToList() }).AsEnumerable().Select(r => r.W + ":" + string.Join(",", r.L)),
        ["composite"] = q => q.GroupBy(o => new { o.Own, o.Kind }).Select(g => new { g.Key.Own.W, g.Key.Own.H, g.Key.Kind, N = g.Count() }),
        ["composite, two objects"] = q => q.GroupBy(o => new { o.Own, o.Opt }).Select(g => new { g.Key.Own.W, None = g.Key.Opt == null, N = g.Count() }),
        ["composite, same names"] = q => q.GroupBy(o => new { o.Own, o.W }).Select(g => new { A = g.Key.Own.W, B = g.Key.W }),
        ["composite, nested construction"] = q => q.GroupBy(o => new { P = new { o.Own.Geo, o.Kind } }).Select(g => new { g.Key.P.Kind, None = g.Key.P.Geo == null, N = g.Count() }),
        ["complex"] = q => q.GroupBy(o => o.Cmp).Select(g => new { g.Key.W, g.Key.H, N = g.Count() }),
        ["complex, count"] = q => q.GroupBy(o => o.Cmp).Select(g => g.Count()),
        ["complex, nested member"] = q => q.GroupBy(o => o.Cmp).Select(g => new { g.Key.Spot.Lat, N = g.Count() }),
        ["complex, nested"] = q => q.GroupBy(o => o.Cmp.Spot).Select(g => new { g.Key.Lat, N = g.Count() }),
        ["complex, composite"] = q => q.GroupBy(o => new { o.Cmp, o.Kind }).Select(g => new { g.Key.Cmp.W, g.Key.Kind, N = g.Count() }),
        ["query syntax"] = q => from o in q group o by o.Own into g where g.Count() > 1 orderby g.Key.W select new { g.Key.W, N = g.Count() },
        ["result selector"] = q => q.GroupBy(o => o.Own, (k, g) => new { k.W, N = g.Count() }),
        ["element selector"] = q => q.GroupBy(o => o.Own, o => o.W).Select(g => new { g.Key.W, M = g.Max() }),
        ["selected first"] = q => q.Select(o => new { o.Own, o.Id }).GroupBy(r => r.Own).Select(g => new { g.Key.W, N = g.Sum(r => r.Id) }),
        ["object selected first"] = q => q.Select(o => o.Own).GroupBy(s => s).Select(g => new { g.Key.W, N = g.Count() }),
        ["filter and paging before"] = q => q.Where(o => o.Id > 1).OrderBy(o => o.Id).Take(3).GroupBy(o => o.Own).Select(g => new { g.Key.W, N = g.Count() }),
        ["grouped again"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, N = g.Count() }).GroupBy(r => r.W).Select(g => new { g.Key, N = g.Sum(r => r.N) }),
        ["filtered afterwards"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, g.Key.Kind, N = g.Count() }).Where(r => r.Kind == Kind.Big && r.N > 1),
        ["distinct afterwards"] = q => q.GroupBy(o => o.Own).Select(g => g.Key.W).Distinct(),
        ["concat of groups"] = q => q.GroupBy(o => o.Own).Select(g => new { g.Key.W, N = g.Count() }).Concat(q.GroupBy(o => o.Cmp).Select(g => new { g.Key.W, N = g.Count() })),
        ["number of groups"] = q => q.GroupBy(o => o.Own).Count(),
        ["any"] = q => q.GroupBy(o => o.Own).Any(g => g.Key.W == 2),
        ["object of a reference"] = q => q.GroupBy(o => o.Customer.Place).Select(g => new { g.Key.W, N = g.Count() }),
        ["object of an optional reference"] = q => q.GroupBy(o => o.Other!.Place).Select(g => new { None = g.Key == null, N = g.Count() }),
        ["object of a reference, composite"] = q => q.GroupBy(o => new { o.Customer.Place, o.Own.W }).Select(g => new { A = g.Key.Place.W, B = g.Key.W, N = g.Count() }),
        ["elements"] = q => q.SelectMany(o => o.Lines).GroupBy(l => l.Size).Select(g => new { g.Key.W, g.Key.H, N = g.Count() }),
        ["elements, optional"] = q => q.SelectMany(o => o.Lines).GroupBy(l => l.Lid).Select(g => new { None = g.Key == null, N = g.Count() }),
        ["after a distinct"] = q => q.Select(o => new { o.Own, o.Kind }).Distinct().GroupBy(r => r.Own).Select(g => new { g.Key.W, g.Key.H, N = g.Count() }),
        ["after a concat"] = q => q.Select(o => o.Own).Concat(q.Where(o => o.Id > 2).Select(o => o.Own)).GroupBy(s => s).Select(g => new { g.Key.W, g.Key.Kind, N = g.Count() }),
        ["after a union, optional"] = q => q.Select(o => new { X = o.Opt, o.Id }).Union(q.Select(o => new { X = o.Opt, o.Id })).GroupBy(r => r.X).Select(g => new { None = g.Key == null, N = g.Count() }),
        ["after a concat of elements"] = q => q.SelectMany(o => o.Lines).Concat(q.SelectMany(o => o.Lines)).GroupBy(l => l.Size).Select(g => new { g.Key.W, g.Key.H, N = g.Count() }),
        ["elements beside the owner"] = q => q.SelectMany(o => o.Lines, (o, l) => new { o, l }).GroupBy(r => new { r.l.Size, r.o.Own }).Select(g => new { A = g.Key.Size.W, B = g.Key.Own.W, N = g.Count() })
    };

    public static TheoryData<string, MongoQueryProvider> Cases
    {
        get
        {
            var cases = new TheoryData<string, MongoQueryProvider>();
            foreach (var name in Queries.Keys)
            {
                cases.Add(name, MongoQueryProvider.Native);
                cases.Add(name, MongoQueryProvider.NativeOnly);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Whole_objects_are_grouped_by_their_contents(string name, MongoQueryProvider provider)
    {
        using var db = Create(provider);

        var expected = Queries[name](db.Orders.Include(o => o.Customer).Include(o => o.Other).AsNoTracking().ToList().Select(WithOther).AsQueryable());
        Assert.Equal(Show(expected), Show(Queries[name](db.Orders.AsNoTracking())));

        // LINQ to objects can't read the Place of a customer that isn't there.
        static Order WithOther(Order order)
        {
            order.Other ??= new Customer { Place = null! };
            return order;
        }
    }

    // The objects of the key are in the form in which they are compared, and what identifies an object by a key of its own isn't its contents. The driver would
    // compare what is stored, so nothing is left to it.
    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void What_cannot_be_translated_is_refused(MongoQueryProvider provider)
    {
        using var db = Create(provider);
        var orders = db.Orders.AsNoTracking();

        Refuses(orders.GroupBy(o => o.Own).Select(g => new { g.Key, N = g.Count() }));
        Refuses(orders.GroupBy(o => o.Own).Select(g => g.Key));
        Refuses(orders.GroupBy(o => o.Own).Select(g => g.Key.Geo));
        Refuses(orders.GroupBy(o => new { o.Own, o.W }).Select(g => g.Key));
        Refuses(orders.GroupBy(o => new { o.Own, o.W }).Select(g => new { g.Key, N = g.Count() }));
        Refuses(orders.GroupBy(o => o.Cmp).Select(g => new { g.Key, N = g.Count() }));

        // A string would be made from the value that a missing object doesn't have. A test of another object, or the wrong way around, doesn't help.
        Refuses(orders.GroupBy(o => o.Opt).Select(g => new { S = "w" + g.Key!.W }));
        Refuses(orders.GroupBy(o => o.Opt).Select(g => new { S = g.Key == null ? "w" + g.Key!.W : "-" }));
        Refuses(orders.GroupBy(o => o.Opt).Select(g => new { S = g.Key != null || g.Count() > 1 ? "w" + g.Key!.W : "-" }));
        Refuses(orders.GroupBy(o => o.Opt).Select(g => new { S = g.Key != null ? "l" + g.Key.Geo!.Lat : "-" }));
        Refuses(orders.GroupBy(o => new { o.Own, o.Opt }).Select(g => new { S = g.Key.Own != null ? "w" + g.Key.Opt!.W : "-" }));
        Refuses(orders.GroupBy(o => o.Opt).Where(g => g.Key != null || g.Count() > 1).Select(g => new { S = "w" + g.Key!.W }));
        Refuses(orders.GroupBy(o => o.Cmp).Select(g => new { g.Key.Spot, N = g.Count() }));

        static void Refuses<T>(IQueryable<T> query)
            => Assert.ThrowsAny<InvalidOperationException>(() => query.ToList());
    }

    // Not a group with a 0.
    [Theory]
    [InlineData(MongoQueryProvider.Native)]
    [InlineData(MongoQueryProvider.NativeOnly)]
    public void Reading_a_member_of_a_missing_object_throws(MongoQueryProvider provider)
    {
        using var db = Create(provider);
        var orders = db.Orders.AsNoTracking();

        Throws(orders.GroupBy(o => o.Opt).Select(g => new { g.Key!.W, N = g.Count() }));
        Throws(orders.GroupBy(o => o.Opt).Select(g => g.Key!.W));
        Throws(orders.GroupBy(o => o.Opt).Select(g => new { X = g.Key!.W + 1 }));

        static void Throws<T>(IQueryable<T> query)
            => Assert.DoesNotContain("translated", Assert.Throws<InvalidOperationException>(() => query.ToList()).Message);
    }

    private static string Ordered<T>(IQueryable<T> rows) => string.Join(" ", rows.AsEnumerable());

    private static string Show(object result)
        => result is System.Collections.IEnumerable rows and not string
            ? string.Join(" ", rows.Cast<object>().Select(r => r.ToString()).Order())
            : result.ToString()!;

    private Db Create(MongoQueryProvider provider, [CallerMemberName] string name = "")
    {
        name += Guid.NewGuid().ToString("N");
        string[] sizes = ["{ W: 1, height: null }", "{ W: 1 }", "{ height: 3, W: 1 }", "{ W: 7, height: null }", "{ W: 7, height: null }"];
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
            Documents.Select(BsonDocument.Parse).Select(
                (d, i) => d.Add("CustomerId", i < 3 ? i + 1 : 1).Add("OtherId", i == 2 ? BsonNull.Value : 1).Add(
                    "Lines", new BsonArray(
                        sizes.Take(i + 1).Select(s => new BsonDocument { { "Sku", "s" }, { "Size", BsonDocument.Parse(s) }, { "Lid", i > 3 ? BsonNull.Value : BsonDocument.Parse("{ W: 1 }") } })))));
        database.MongoDatabase.GetCollection<BsonDocument>(name + "c").InsertMany(
        [
            BsonDocument.Parse("{ _id: 1, Name: 'n', Place: { W: 1, height: null } }"), BsonDocument.Parse("{ _id: 2, Name: 'm', Place: { W: 1 } }"),
            BsonDocument.Parse("{ _id: 3, Name: 'm', Place: { W: 4 } }")
        ]);
        return new Db(database, name, provider);
    }

    public enum Kind { Big, Small }

    public class Order
    {
        public int Id { get; set; }
        public int W { get; set; }
        public string Kind { get; set; } = "";
        public Size Own { get; set; } = null!;
        public Size? Opt { get; set; }
        public Shape Cmp { get; set; } = null!;
        public List<Line> Lines { get; set; } = [];
        public int CustomerId { get; set; }
        public Customer Customer { get; set; } = null!;
        public int? OtherId { get; set; }
        public Customer? Other { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Box Place { get; set; } = null!;
    }

    public class Size
    {
        public int W { get; set; }
        public int? H { get; set; }
        public Kind Kind { get; set; }
        public DateTime At { get; set; }
        public List<string>? Tags { get; set; }
        public Geo? Geo { get; set; }

        private string Contents => $"{W} {H} {Kind} {At:s} {(Tags is null ? "-" : string.Join(",", Tags))} {Geo?.Lat}";
        public override bool Equals(object? obj) => obj is Size other && other.Contents == Contents;
        public override int GetHashCode() => Contents.GetHashCode();
    }

    public class Geo
    {
        public int Lat { get; set; }

        public override bool Equals(object? obj) => obj is Geo other && other.Lat == Lat;
        public override int GetHashCode() => Lat;
    }

    public class Box
    {
        public int W { get; set; }
        public int? H { get; set; }

        public override bool Equals(object? obj) => obj is Box other && (other.W, other.H) == (W, H);
        public override int GetHashCode() => (W, H).GetHashCode();
    }

    public class Shape
    {
        public int W { get; set; }
        public int? H { get; set; }
        public Spot Spot { get; set; } = null!;

        public override bool Equals(object? obj) => obj is Shape other && (other.W, other.H, other.Spot.Lat) == (W, H, Spot.Lat);
        public override int GetHashCode() => (W, H, Spot.Lat).GetHashCode();
    }

    public class Spot
    {
        public int Lat { get; set; }

        public override bool Equals(object? obj) => obj is Spot other && other.Lat == Lat;
        public override int GetHashCode() => Lat;
    }

    public class Line
    {
        public string Sku { get; set; } = "";
        public Box Size { get; set; } = null!;
        public Box? Lid { get; set; }
    }

    private sealed class Db(TemporaryDatabaseFixture fixture, string collection, MongoQueryProvider provider) : DbContext
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(provider))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection(collection);
                b.Property(o => o.Id).ValueGeneratedNever();
                b.OwnsOne(o => o.Own, SizeOf);
                b.OwnsOne(o => o.Opt, SizeOf);
                b.ComplexProperty(o => o.Cmp, c => c.ComplexProperty(s => s.Spot));
                b.OwnsMany(o => o.Lines, l =>
                {
                    l.OwnsOne(x => x.Size, s => s.Property(x => x.H).HasElementName("height"));
                    l.OwnsOne(x => x.Lid, s => s.Property(x => x.H).HasElementName("height"));
                });
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
                b.HasOne(o => o.Other).WithMany().HasForeignKey(o => o.OtherId);
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection(collection + "c");
                b.OwnsOne(c => c.Place, s => s.Property(x => x.H).HasElementName("height"));
            });

            static void SizeOf(Microsoft.EntityFrameworkCore.Metadata.Builders.OwnedNavigationBuilder<Order, Size> size)
            {
                size.Property(s => s.H).HasElementName("height");
                size.Property(s => s.Kind).HasConversion<string>();
                size.OwnsOne(s => s.Geo);
            }
        }
    }
}
