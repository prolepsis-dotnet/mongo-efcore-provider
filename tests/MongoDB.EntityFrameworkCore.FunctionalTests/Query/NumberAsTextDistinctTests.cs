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

using System.Collections;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A <c>decimal</c> or <c>double</c> that is stored as text can have several texts: <c>10.0</c> and <c>10</c>, <c>0</c> and <c>-0</c>. They are one value for
/// <c>Distinct</c> and the set operations, and for the operators after them (#738).
/// </summary>
public class NumberAsTextDistinctTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Storage { Converter, Representation }

    public class Place
    {
        public decimal Fee { get; set; }
        public string City { get; set; } = "";
    }

    // Equal by its members, as the server compares it.
    public record Size
    {
        public decimal Width { get; set; }
        public string Unit { get; set; } = "";
    }

    public class Customer
    {
        public int Id { get; set; }
        public decimal Credit { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public string Team { get; set; } = "";
        public decimal Price { get; set; }
        public decimal Cost { get; set; }
        public decimal? Discount { get; set; }
        public double Score { get; set; }
        public double? Bonus { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public Place Home { get; set; } = new();
        public Size Size { get; set; } = new();
        public List<Place> Places { get; set; } = [];
    }

    private static readonly decimal Ten = 10m;
    private static readonly decimal? OneAndAHalf = 1.5m;
    private static readonly List<decimal> TenAndSeven = [10m, 7m];

    private static readonly Dictionary<string, Func<IQueryable<Order>, object?>> Queries = new()
    {
        ["Distinct"] = q => q.Select(o => o.Price).Distinct(),
        ["Distinct nullable"] = q => q.Select(o => o.Discount).Distinct(),
        ["Distinct double"] = q => q.Select(o => o.Score).Distinct(),
        ["Distinct nullable double"] = q => q.Select(o => o.Bonus).Distinct(),
        ["Distinct Value"] = q => q.Where(o => o.Discount != null).Select(o => o.Discount!.Value).Distinct(),
        ["Distinct owned"] = q => q.Select(o => o.Home.Fee).Distinct(),
        ["Distinct of SelectMany"] = q => q.SelectMany(o => o.Places).Select(p => p.Fee).Distinct(),
        ["Distinct of SelectMany with the order"] = q => q.SelectMany(o => o.Places, (o, p) => new { o.Team, p.Fee }).Distinct(),
        ["Distinct of a reference"] = q => q.Select(o => (decimal?)o.Customer!.Credit).Distinct(),
        ["Distinct of a reference in an object"] = q => q.Select(o => new { Credit = (decimal?)o.Customer!.Credit, o.Team }).Distinct(),
        ["Distinct of a present reference"] = q => q.Where(o => o.Customer != null).Select(o => o.Customer!.Credit).Distinct(),
        ["Distinct of a present reference in an object"] = q => q.Where(o => o.Customer != null).Select(o => new { o.Customer!.Credit, o.Team }).Distinct(),
        ["Union of a present reference"] = q => q.Where(o => o.Customer != null).Select(o => new { o.Customer!.Credit })
            .Union(q.Where(o => o.Customer != null).Select(o => new { o.Customer!.Credit })),
        ["Union of Distinct of a present reference"] = q => q.Where(o => o.CustomerId == 1).Select(o => new { o.Customer!.Credit, o.Team }).Distinct()
            .Union(q.Where(o => o.CustomerId == 2).Select(o => new { o.Customer!.Credit, o.Team }).Distinct()),
        ["Distinct of a page"] = q => q.OrderBy(o => o.Id).Select(o => o.Price).Take(2).Distinct(),
        ["Distinct of an object"] = q => q.Select(o => new { o.Price }).Distinct(),
        ["Distinct with others"] = q => q.Select(o => new { o.Price, o.Team, D = o.Discount, o.Score }).Distinct(),
        ["Distinct inside an object"] = q => q.Select(o => new { P = new { o.Price, o.Team } }).Distinct(),
        ["Distinct of a tuple"] = q => q.Select(o => Tuple.Create(o.Price, o.Team)).Distinct(),
        ["Distinct twice"] = q => q.Select(o => new { o.Price, o.Team }).Distinct().Select(x => x.Price).Distinct(),
        ["Distinct Count"] = q => q.Select(o => o.Price).Distinct().Count(),
        ["Distinct Count nullable"] = q => q.Select(o => o.Discount).Distinct().Count(),
        ["Distinct Count double"] = q => q.Select(o => o.Score).Distinct().Count(),
        ["Distinct Count object"] = q => q.Select(o => new { o.Price, o.Team }).Distinct().Count(),
        ["Distinct Count predicate"] = q => q.Select(o => o.Price).Distinct().Count(p => p > 8),
        ["Distinct Sum"] = q => q.Select(o => o.Price).Distinct().Sum(),
        ["Distinct Sum nullable"] = q => q.Select(o => o.Discount).Distinct().Sum(),
        ["Distinct Sum member"] = q => q.Select(o => new { o.Price, o.Team }).Distinct().Sum(x => x.Price),
        ["Distinct Average"] = q => q.Select(o => o.Price).Distinct().Average(),
        ["Distinct Average double"] = q => q.Select(o => o.Score).Distinct().Average(),
        ["Distinct Max"] = q => q.Select(o => o.Price).Distinct().Max(),
        ["Distinct Min"] = q => q.Select(o => o.Price).Distinct().Min(),
        ["Distinct OrderBy"] = q => q.Select(o => o.Price).Distinct().OrderBy(p => p).Skip(1).Take(1),
        ["Distinct Select"] = q => q.Select(o => o.Price).Distinct().Select(p => p + 1),
        ["Distinct Where"] = q => q.Select(o => o.Price).Distinct().Where(p => p > 8),
        ["Distinct Where =="] = q => q.Select(o => o.Price).Distinct().Where(p => p == 10.000m),
        ["Distinct Where == variable"] = q => q.Select(o => o.Price).Distinct().Where(p => Ten == p),
        ["Distinct Where !="] = q => q.Select(o => o.Price).Distinct().Where(p => p != Ten),
        ["Distinct Where list"] = q => q.Select(o => o.Price).Distinct().Where(p => TenAndSeven.Contains(p)),
        ["Distinct Where not in list"] = q => q.Select(o => o.Price).Distinct().Where(p => !TenAndSeven.Contains(p)),
        ["Distinct Where nullable"] = q => q.Select(o => o.Discount).Distinct().Where(p => p == OneAndAHalf),
        ["Distinct Where nullable !="] = q => q.Select(o => o.Discount).Distinct().Where(p => p != OneAndAHalf),
        ["Distinct Where null"] = q => q.Select(o => o.Discount).Distinct().Where(p => p == null),
        ["Distinct Where zero"] = q => q.Select(o => o.Score).Distinct().Where(s => s == 0.0),
        ["Distinct Where member"] = q => q.Select(o => new { o.Price, o.Team }).Distinct().Where(x => x.Price == Ten),
        ["Distinct Where members"] = q => q.Select(o => new { o.Price, o.Cost }).Distinct().Where(x => x.Price == x.Cost),
        ["Distinct Where Equals"] = q => q.Select(o => new { o.Price, o.Team }).Distinct().Where(x => x.Equals(new { Price = 10.000m, Team = "a" })),
        ["Distinct Contains"] = q => q.Select(o => o.Price).Distinct().Contains(10.000m),
        ["Distinct Contains object"] = q => q.Select(o => new { o.Price, o.Team }).Distinct().Contains(new { Price = 10.000m, Team = "a" }),
        ["Distinct GroupBy"] = q => q.Select(o => new { o.Price, o.Team }).Distinct().GroupBy(x => x.Price).Select(g => new { g.Key, N = g.Count() }),
        ["Distinct GroupBy condition"] = q => q.Select(o => new { o.Price, o.Team }).Distinct().GroupBy(x => x.Team)
            .Select(g => new { g.Key, N = g.Count(x => x.Price == Ten) }),
        ["Union"] = q => q.Select(o => o.Price).Union(q.Select(o => o.Price)),
        ["Union of two properties"] = q => q.Select(o => new { V = o.Price }).Union(q.Select(o => new { V = o.Cost })),
        ["Union nullable"] = q => q.Select(o => o.Discount).Union(q.Select(o => o.Discount)),
        ["Union double"] = q => q.Select(o => o.Score).Union(q.Select(o => o.Score)),
        ["Union of objects"] = q => q.Select(o => new { o.Discount, o.Team }).Union(q.Select(o => new { o.Discount, o.Team })),
        ["Union of Distinct"] = q => q.Select(o => o.Price).Distinct().Union(q.Where(o => o.Id > 1).Select(o => o.Price).Distinct()),
        ["Union of Distinct objects"] = q => q.Select(o => new { o.Price, o.Team }).Distinct().Union(q.Select(o => new { Price = o.Cost, o.Team }).Distinct()),
        ["Union twice"] = q => q.Select(o => o.Price).Union(q.Where(o => o.Id > 1).Select(o => o.Price)).Union(q.Select(o => o.Price)),
        ["Union in the operand"] = q => q.Select(o => o.Price).Union(q.Where(o => o.Id > 1).Select(o => o.Price).Union(q.Select(o => o.Price))),
        ["Union Count"] = q => q.Select(o => o.Price).Union(q.Where(o => o.Id > 1).Select(o => o.Price)).Count(),
        ["Union Sum"] = q => q.Select(o => o.Price).Union(q.Where(o => o.Id > 1).Select(o => o.Price)).Sum(),
        ["Union Max"] = q => q.Select(o => o.Price).Union(q.Where(o => o.Id > 1).Select(o => o.Price)).Max(),
        ["Union Where"] = q => q.Select(o => o.Price).Union(q.Where(o => o.Id > 1).Select(o => o.Price)).Where(p => p == Ten),
        ["Union Where member"] = q => q.Select(o => new { o.Price, o.Team }).Union(q.Select(o => new { o.Price, o.Team })).Where(x => TenAndSeven.Contains(x.Price)),
        ["Union Contains"] = q => q.Select(o => o.Price).Union(q.Where(o => o.Id > 1).Select(o => o.Price)).Contains(10.000m),
        ["Union GroupBy condition"] = q => q.Select(o => new { o.Price, o.Team }).Union(q.Select(o => new { o.Price, o.Team })).GroupBy(x => x.Team)
            .Select(g => new { g.Key, N = g.Count(x => x.Price == Ten) }),
        ["Union of entities Distinct"] = q => q.Union(q).Select(o => o.Price).Distinct(),
        ["Concat Distinct"] = q => q.Select(o => o.Price).Concat(q.Where(o => o.Id > 1).Select(o => o.Price)).Distinct(),
        ["Concat Where"] = q => q.Select(o => o.Price).Concat(q.Where(o => o.Id > 1).Select(o => o.Price)).Where(p => p == Ten),
        ["Intersect"] = q => q.Where(o => o.Id == 1).Select(o => o.Price).Intersect(q.Where(o => o.Id == 2).Select(o => o.Price)),
        ["Intersect double"] = q => q.Where(o => o.Id == 1).Select(o => o.Score).Intersect(q.Where(o => o.Id == 2).Select(o => o.Score)),
        ["Intersect nullable"] = q => q.Select(o => o.Discount).Intersect(q.Where(o => o.Id == 2 || o.Id == 4).Select(o => o.Discount)),
        ["Intersect objects"] = q => q.Where(o => o.Id == 1).Select(o => new { o.Price, o.Team }).Intersect(q.Where(o => o.Id != 1).Select(o => new { o.Price, o.Team })),
        ["Intersect Count"] = q => q.Select(o => o.Price).Intersect(q.Where(o => o.Id == 2).Select(o => o.Price)).Count(),
        ["Except"] = q => q.Select(o => o.Price).Except(q.Where(o => o.Id == 2).Select(o => o.Price)),
        ["Except double"] = q => q.Select(o => o.Score).Except(q.Where(o => o.Id == 2).Select(o => o.Score)),
        ["Except nullable"] = q => q.Select(o => o.Discount).Except(q.Where(o => o.Id == 2 || o.Id == 3).Select(o => o.Discount)),
        ["Except objects"] = q => q.Select(o => new { o.Price, o.Team }).Except(q.Where(o => o.Id == 2).Select(o => new { o.Price, o.Team })),
        ["Except Sum"] = q => q.Select(o => o.Price).Except(q.Where(o => o.Id == 2).Select(o => o.Price)).Sum(),
        ["Group Distinct Count"] = q => q.GroupBy(o => o.Team).Select(g => new { g.Key, N = g.Select(o => o.Price).Distinct().Count() }),
        ["Group Distinct Count nullable"] = q => q.GroupBy(o => o.Team).Select(g => new { g.Key, N = g.Select(o => o.Discount).Distinct().Count() }),
        ["Group Distinct Count double"] = q => q.GroupBy(o => o.Team).Select(g => new { g.Key, N = g.Select(o => o.Score).Distinct().Count() }),
        ["Group Distinct Count filtered"] = q => q.GroupBy(o => o.Team).Select(g => new { g.Key, N = g.Where(o => o.Id < 3).Select(o => o.Price).Distinct().Count() }),
        ["Group Distinct Sum"] = q => q.GroupBy(o => o.Team).Select(g => new { g.Key, N = g.Select(o => o.Price).Distinct().Sum() }),
        ["GroupBy a complex value"] = q => q.GroupBy(o => o.Size).Select(g => g.Count()),
        ["Distinct of a complex member"] = q => q.Select(o => new { o.Size.Width, o.Size.Unit }).Distinct(),
        ["Union of a constant"] = q => q.Select(o => new { o.Price, K = 1.50m }).Union(q.Select(o => new { o.Price, K = 1.50m })),
        ["GroupBy"] = q => q.GroupBy(o => o.Price).Select(g => new { g.Key, N = g.Count() }),
    };

    public static TheoryData<string> Names => new(Queries.Keys);

    private static List<Order> CreateOrders()
    {
        var first = new Customer { Id = 1, Credit = 3.0m };
        var second = new Customer { Id = 2, Credit = 3m };
        return
        [
            Create(1, "a", 10.0m, 7.0m, 1.50m, 0.0, first),
            Create(2, "a", 10m, 10.00m, 1.5m, -0.0, second),
            Create(3, "b", 9.5m, 9.50m, null, 1e300, null),
            Create(4, "b", 10.00m, 2m, null, 2.5, first),
            Create(5, "a", 9.50m, 2.0m, 2m, 2.5, null),
            Create(6, "b", 7m, 7.00m, 2.0m, -1.25, second)
        ];

        static Order Create(int id, string team, decimal price, decimal cost, decimal? discount, double score, Customer? customer)
            => new()
            {
                Id = id, Team = team, Price = price, Cost = cost, Discount = discount, Score = score, Bonus = id == 3 ? null : score, Customer = customer,
                CustomerId = customer?.Id, Home = new Place { Fee = price, City = team }, Size = new Size { Width = price, Unit = "m" },
                Places = [new Place { Fee = price, City = team }, new Place { Fee = cost, City = team }]
            };
    }

    [Theory, MemberData(nameof(Names))]
    public void Number_with_a_converter(string name)
        => Check(name, Storage.Converter);

    [Theory, MemberData(nameof(Names))]
    public void Number_with_a_representation(string name)
        => Check(name, Storage.Representation);

    private void Check(string name, Storage storage)
    {
        using var db = Seed(storage, out _);
        var query = Queries[name];

        // LINQ to objects can't read a member of a customer that isn't there, which is a null in a query.
        object? expected = name switch
        {
            "Distinct of a reference" => CreateOrders().Select(o => o.Customer?.Credit).Distinct(),
            "Distinct of a reference in an object" => CreateOrders().Select(o => new { o.Customer?.Credit, o.Team }).Distinct(),
            _ => query(CreateOrders().AsQueryable())
        };
        Assert.Equal(Values(expected, WithoutZeros), Values(query(db.Orders), WithoutZeros));
    }

    [Theory, InlineData(Storage.Converter), InlineData(Storage.Representation)]
    public void First_of_the_equal_values_is_returned(Storage storage)
    {
        using var db = Seed(storage, out _);

        Assert.Equal("10.0 7 9.5", Texts(db.Orders.Select(o => o.Price).Distinct()));
        Assert.Equal("1.50 2 null", Texts(db.Orders.Select(o => o.Discount).Distinct()));
        Assert.Equal("10.0 7 9.5", Texts(db.Orders.Select(o => o.Price).Union(db.Orders.Where(o => o.Id > 1).Select(o => o.Price))));
        Assert.Equal("10 7 9.50", Texts(db.Orders.Where(o => o.Id == 2 || o.Id == 5).Select(o => o.Price).Union(db.Orders.Select(o => o.Price))));
        Assert.Equal("10.0", Texts(db.Orders.Select(o => o.Price).Intersect(db.Orders.Where(o => o.Id == 2).Select(o => o.Price))));
        Assert.Equal("7 9.5", Texts(db.Orders.Select(o => o.Price).Except(db.Orders.Where(o => o.Id == 2).Select(o => o.Price))));

        static string Texts(object rows)
            => string.Join(" ", Values(rows, d => d));
    }

    [Fact]
    public void Owned_objects_with_equal_numbers_are_equal()
    {
        using var db = Seed(Storage.Converter, out _);

        // The cities differ for 10 and 9.5, and there is one 7.
        Assert.Equal(5, db.Orders.Select(o => new { o.Home }).Distinct().Count());
        Assert.Equal(5, db.Orders.Select(o => new { o.Home }).Union(db.Orders.Select(o => new { o.Home })).Count());
        // 10 and 10.00, 9.5 and 9.50, 7 and 7.00
        Assert.Equal([2, 3, 6], db.Orders.Where(o => o.Places.Distinct().Count() == 1).Select(o => o.Id).OrderBy(id => id));
    }

    [Theory]
    [InlineData("missing", 4)]
    [InlineData("null", 4)]
    public void Missing_value_is_null(string value, int count)
    {
        using var db = Seed(Storage.Converter, out var raw);
        raw.UpdateOne("{ _id: 3 }", value == "missing" ? "{ $unset: { Discount: 1 } }" : "{ $set: { Discount: null } }");
        raw.UpdateOne("{ _id: 6 }", "{ $set: { Discount: '0' } }");

        Assert.Equal(count, db.Orders.Select(o => o.Discount).Distinct().Count());
        Assert.Equal(["0", "1.50", "2", "null"], Values(db.Orders.Select(o => o.Discount).Distinct(), d => d));
        Assert.Equal(["0", "1.50", "2", "null"], Values(db.Orders.Select(o => o.Discount).Union(db.Orders.Select(o => o.Discount)), d => d));
        Assert.Equal(["0", "2"], Values(db.Orders.Select(o => o.Discount).Except(db.Orders.Where(o => o.Id < 5).Select(o => o.Discount)), d => d));
    }

    [Fact]
    public void Text_that_is_no_number_is_an_error_as_in_GroupBy()
    {
        using var db = Seed(Storage.Converter, out var raw);
        raw.UpdateOne("{ _id: 3 }", "{ $set: { Price: 'abc' } }");

        foreach (var query in new Func<object>[]
                 {
                     () => db.Orders.Select(o => o.Price).Distinct().Count(),
                     () => db.Orders.Select(o => o.Price).Distinct().ToList(),
                     () => db.Orders.Select(o => o.Price).Union(db.Orders.Select(o => o.Price)).Count(),
                     () => db.Orders.GroupBy(o => o.Price).Select(g => g.Count()).ToList()
                 })
        {
            Assert.Contains("'abc'", Assert.Throws<MongoCommandException>(query).Message);
        }
    }

    private OrderContext Seed(Storage storage, out IMongoCollection<BsonDocument> raw)
    {
        var id = Guid.NewGuid().ToString("N");
        var db = new OrderContext(
            new DbContextOptionsBuilder<OrderContext>()
                .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                .ReplaceService<IModelCacheKeyFactory, StorageCacheKeyFactory>()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options, storage, id);
        db.AddRange(CreateOrders());
        db.SaveChanges();
        db.ChangeTracker.Clear();
        raw = database.MongoDatabase.GetCollection<BsonDocument>("Orders" + id);
        // Insertion order is the order of the identifiers.
        Assert.Equal(["10.0", "10", "9.5", "10.00", "9.50", "7"], raw.Find("{}").ToList().Select(d => d["Price"].AsString));
        return db;
    }

    private static decimal WithoutZeros(decimal value)
        => value / 1.0000000000000000000000000000m;

    private static List<string> Values(object? result, Func<decimal, decimal> change)
    {
        return (result is IEnumerable rows and not string ? rows.Cast<object?>() : [result]).Select(Text).Order(StringComparer.Ordinal).ToList();

        string Text(object? value)
            => value switch
            {
                null => "null",
                string text => text,
                decimal number => change(number).ToString(CultureInfo.InvariantCulture),
                double number => (number + 0.0).ToString("R", CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                bool flag => flag.ToString(),
                _ => "{" + string.Join(", ", value.GetType().GetProperties().Select(p => p.Name + "=" + Text(p.GetValue(value)))) + "}"
            };
    }

    private class OrderContext(DbContextOptions options, Storage storage, string id) : DbContext(options)
    {
        public string Id { get; } = id;
        public DbSet<Order> Orders { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection("Customers" + Id);
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.Credit).HasConversion<string>();
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection("Orders" + Id);
                b.Property(o => o.Id).ValueGeneratedNever();
                b.ComplexProperty(o => o.Size, c => c.Property(x => x.Width).HasConversion<string>());
                b.OwnsOne(o => o.Home, h => h.Property(p => p.Fee).HasConversion<string>());
                b.OwnsMany(o => o.Places, h => h.Property(p => p.Fee).HasConversion<string>());
                if (storage == Storage.Converter)
                {
                    b.Property(o => o.Price).HasConversion<string>();
                    b.Property(o => o.Cost).HasConversion<string>();
                    b.Property(o => o.Discount).HasConversion<string>();
                    b.Property(o => o.Score).HasConversion<string>();
                    b.Property(o => o.Bonus).HasConversion<string>();
                }
                else
                {
                    b.Property(o => o.Price).HasBsonRepresentation(BsonType.String);
                    b.Property(o => o.Cost).HasBsonRepresentation(BsonType.String);
                    b.Property(o => o.Discount).HasBsonRepresentation(BsonType.String);
                    b.Property(o => o.Score).HasBsonRepresentation(BsonType.String);
                    b.Property(o => o.Bonus).HasBsonRepresentation(BsonType.String);
                }
            });
        }
    }

    private sealed class StorageCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime)
            => (((OrderContext)context).Id, designTime);
    }
}
