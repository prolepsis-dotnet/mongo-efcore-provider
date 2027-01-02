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

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Whippet;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A required text or array of a reference that is not there, in a nested object of a <c>Distinct</c>, is null (#632): the key of the <c>Distinct</c> has null for it.
/// Each result is compared with the same query over objects, written with <c>?.</c>.
/// </summary>
public class NestedRequiredValueAfterDistinctTests(NestedRequiredValueAfterDistinctTests.Fixture fixture) : IClassFixture<NestedRequiredValueAfterDistinctTests.Fixture>
{
    private static readonly Dictionary<string, (Func<Db, IEnumerable<object?>> Query, Func<IEnumerable<Order>, IEnumerable<object?>> Expected)> Queries = new()
    {
        ["Text"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer!.Name } }).Distinct(),
            x => x.Select(o => new { o.Grp, X = new { V = o.Customer?.Name } }).Distinct()),
        ["Bytes"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer!.Bytes } }).Distinct(),
            x => x.DistinctBy(o => (o.Grp, o.CustomerId)).Select(o => new { o.Grp, X = new { V = o.Customer?.Bytes } })),
        ["List"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer!.Tags } }).Distinct(),
            x => x.DistinctBy(o => (o.Grp, o.CustomerId)).Select(o => new { o.Grp, X = new { V = o.Customer?.Tags } })),
        ["Several_values"] = (
            db => db.Orders.Select(o => new { X = new { o.Customer!.Name, o.Customer.Nick, o.Customer.Bytes, Rank = (int?)o.Customer.Rank } }).Distinct(),
            x => x.DistinctBy(o => o.CustomerId).Select(o => new { X = new { o.Customer?.Name, o.Customer?.Nick, o.Customer?.Bytes, o.Customer?.Rank } })),
        ["Only_the_object"] = (
            db => db.Orders.Select(o => new { X = new { V = o.Customer!.Name } }).Distinct(),
            x => x.Select(o => new { X = new { V = o.Customer?.Name } }).Distinct()),
        ["As_object"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = (object)o.Customer!.Name } }).Distinct(),
            x => x.Select(o => new { o.Grp, X = new { V = (object?)o.Customer?.Name } }).Distinct()),
        ["Record"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new Text(o.Customer!.Name) }).Distinct(),
            x => x.Select(o => new { o.Grp, X = new Text(o.Customer?.Name) }).Distinct()),
        ["Record_in_a_record"] = (
            db => db.Orders.Select(o => new Nested(o.Grp, new Text(o.Customer!.Name))).Distinct(),
            x => x.Select(o => new Nested(o.Grp, new Text(o.Customer?.Name))).Distinct()),
        ["Null_check"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer == null ? null : o.Customer.Name } }).Distinct(),
            x => x.Select(o => new { o.Grp, X = new { V = o.Customer?.Name } }).Distinct()),
        ["Left_join"] = (
            db => (from o in db.Orders
                   join c in db.Customers on o.CustomerId equals c.Id into customers
                   from c in customers.DefaultIfEmpty()
                   select new { o.Grp, X = new { V = c.Name } }).Distinct(),
            x => x.Select(o => new { o.Grp, X = new { V = o.Customer?.Name } }).Distinct()),
        ["Where"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer!.Name } }).Distinct().Where(r => r.Grp > 0),
            x => x.Select(o => new { o.Grp, X = new { V = o.Customer?.Name } }).Distinct()),
        ["Where_null"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer!.Name } }).Distinct().Where(r => r.X.V == null),
            x => x.Select(o => new { o.Grp, X = new { V = o.Customer?.Name } }).Distinct().Where(r => r.X.V == null)),
        ["OrderBy_Take"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer!.Name } }).Distinct().OrderBy(r => r.X.V).Take(2),
            x => x.Select(o => new { o.Grp, X = new { V = o.Customer?.Name } }).Distinct().OrderBy(r => r.X.V).Take(2)),
        ["Select_the_value"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer!.Name } }).Distinct().Select(r => r.X.V),
            x => x.Select(o => o.Customer?.Name).Distinct()),
        ["Select_another_object"] = (
            db => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer!.Name } }).Distinct().Select(r => new { r.Grp, Y = new { r.X.V } }),
            x => x.Select(o => new { o.Grp, Y = new { V = o.Customer?.Name } }).Distinct()),
        ["Nested_after_a_first_Distinct"] = (
            db => db.Orders.Select(o => new { o.Grp, V = o.Customer!.Name }).Distinct().Select(r => new { X = new { r.V } }).Distinct(),
            x => x.Select(o => new { X = new { V = o.Customer?.Name } }).Distinct()),
        ["Concat_of_entities"] = (
            db => db.Orders.Where(o => o.Grp == 1).Concat(db.Orders.Where(o => o.Grp == 2)).Select(o => new { o.Grp, X = new { V = o.Customer!.Name } }).Distinct(),
            x => x.Select(o => new { o.Grp, X = new { V = o.Customer?.Name } }).Distinct()),
        ["Derived_type"] = (
            db => db.Orders.Select(o => new { X = new { V = ((RushOrder)o).Courier } }).Distinct(),
            x => x.Select(o => new { X = new { V = (o as RushOrder)?.Courier } }).Distinct())
    };

    public static TheoryData<string> Cases => new(Queries.Keys);

    [Theory, MemberData(nameof(Cases))]
    public void Matches_the_query_over_objects(string name)
    {
        using var db = fixture.Create();
        var (query, expected) = Queries[name];
        Assert.Equal(Show(expected(Fixture.Orders)), Show(query(db)));
    }

    [Fact]
    public async Task Async_and_First_match_the_query_over_objects()
    {
        await using var db = fixture.Create();
        var rows = db.Orders.Where(o => o.Customer == null).Select(o => new { o.Grp, X = new { V = o.Customer!.Name } }).Distinct();
        Assert.Null(Assert.Single(await rows.ToListAsync()).X.V);
        Assert.Null(rows.First().X.V);
    }

    // The released versions read null for both documents too, but as two rows: here the key of the Distinct has null for both.
    [Fact]
    public void A_required_text_that_is_missing_or_null_in_a_document_is_null()
    {
        using var db = fixture.Create();
        Assert.Equal([null], db.Incomplete.Select(i => new { X = new { V = i.Name } }).Distinct().AsEnumerable().Select(r => r.X.V));
        Assert.Throws<InvalidOperationException>(() => db.Incomplete.Select(i => new { X = new { V = i.Name } }).ToList());
    }

    [Fact]
    public void A_value_that_cannot_be_null_throws()
    {
        using var db = fixture.Create();
        Assert.Throws<InvalidOperationException>(() => db.Orders.Select(o => new { o.Grp, X = new { V = o.Customer!.Rank } }).Distinct().ToList());
    }

    // Arrays are compared by their elements.
    private static List<string> Show(IEnumerable<object?> rows)
        => rows.Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal).ToList();

    public record Text(string? V);

    public record Nested(int Grp, Text X);

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string? Nick { get; set; }
        public byte[] Bytes { get; set; } = [];
        public List<string> Tags { get; set; } = [];
        public int Rank { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public int Grp { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
    }

    public class RushOrder : Order
    {
        public string Courier { get; set; } = "";
    }

    public class Incomplete
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        private static readonly Customer[] Customers =
        [
            new() { Id = 1, Name = "ann", Nick = "a", Bytes = [1, 2], Tags = ["x"], Rank = 1 },
            new() { Id = 2, Name = "bob", Bytes = [3], Tags = ["y", "z"], Rank = 2 }
        ];

        // Two rows without a customer are one row of the Distinct.
        public static readonly Order[] Orders =
        [
            new() { Id = 1, Grp = 1, CustomerId = 1, Customer = Customers[0] },
            new() { Id = 2, Grp = 1, CustomerId = 1, Customer = Customers[0] },
            new() { Id = 3, Grp = 1 },
            new() { Id = 4, Grp = 1 },
            new RushOrder { Id = 5, Grp = 2, CustomerId = 2, Customer = Customers[1], Courier = "dan" }
        ];

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await MongoDatabase.GetCollection<BsonDocument>("Customers").InsertManyAsync(Customers.Select(c => new BsonDocument
            {
                { "_id", c.Id }, { "Name", c.Name }, { "Nick", (BsonValue?)c.Nick ?? BsonNull.Value }, { "Bytes", c.Bytes }, { "Tags", new BsonArray(c.Tags) }, { "Rank", c.Rank }
            }));
            await MongoDatabase.GetCollection<BsonDocument>("Orders").InsertManyAsync(Orders.Select(o => new BsonDocument
            {
                { "_id", o.Id }, { "_t", o.GetType().Name }, { "Grp", o.Grp }, { "CustomerId", (BsonValue?)o.CustomerId ?? BsonNull.Value },
                { "Courier", (o as RushOrder)?.Courier, o is RushOrder }
            }));
            await MongoDatabase.GetCollection<BsonDocument>("Incomplete").InsertManyAsync(
                [new BsonDocument("_id", 1), new BsonDocument { { "_id", 2 }, { "Name", BsonNull.Value } }]);
        }

        public Db Create()
            => new(new DbContextOptionsBuilder<Db>().UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Customer> Customers { get; set; } = null!;
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<RushOrder> RushOrders { get; set; } = null!;
        public DbSet<Incomplete> Incomplete { get; set; } = null!;
    }
}
