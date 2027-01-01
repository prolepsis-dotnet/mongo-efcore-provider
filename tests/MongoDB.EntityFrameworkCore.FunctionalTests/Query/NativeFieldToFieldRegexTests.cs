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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Native field-to-field <c>StartsWith</c>/<c>Contains</c>/<c>EndsWith</c> (<c>c.A.StartsWith(c.B)</c>), the shape
/// behind Northwind's <c>All_top_level_column</c>. Renders via <c>$indexOfCP</c>/<c>$strLenCP</c>; negation renders
/// as <c>$expr:{$not:[...]}</c>.
/// </summary>
public class NativeFieldToFieldRegexTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public ObjectId Id { get; set; }
        public string A { get; set; } = "";
        public string B { get; set; } = "";
    }

    [Fact]
    public void StartsWith_with_matching_prefix_column()
        => AssertMatchesOracle(
            [new Row { A = "Hello world", B = "Hello" }, new Row { A = "Hello world", B = "world" }],
            r => r.A.StartsWith(r.B));

    [Fact]
    public void StartsWith_with_same_column_on_both_sides()
        => AssertMatchesOracle(
            [new Row { A = "Hello" }, new Row { A = "" }],
            r => r.A.StartsWith(r.A));

    [Fact]
    public void Contains_with_column_term()
        => AssertMatchesOracle(
            [new Row { A = "Hello world", B = "lo wo" }, new Row { A = "Hello world", B = "xyz" }],
            r => r.A.Contains(r.B));

    [Fact]
    public void EndsWith_with_column_term()
        => AssertMatchesOracle(
            [new Row { A = "Hello world", B = "world" }, new Row { A = "Hello world", B = "Hello" }],
            r => r.A.EndsWith(r.B));

    [Fact]
    public void Negated_starts_with_column_term()
        => AssertMatchesOracle(
            [new Row { A = "Hello world", B = "Hello" }, new Row { A = "Hello world", B = "xyz" }],
            r => !r.A.StartsWith(r.B));

    public class NullableRow
    {
        public string Id { get; set; } = null!;
        public string? A { get; set; }
        public string? B { get; set; }
    }

    // B is a prefix, a suffix and a substring of A in "match" and "empty term".
    private static readonly BsonDocument[] NullAndMissingRows =
    [
        new() { { "_id", "match" }, { "A", "aba" }, { "B", "a" } },
        new() { { "_id", "no match" }, { "A", "aba" }, { "B", "x" } },
        new() { { "_id", "empty term" }, { "A", "aba" }, { "B", "" } },
        new() { { "_id", "null term" }, { "A", "aba" }, { "B", BsonNull.Value } },
        new() { { "_id", "missing term" }, { "A", "aba" } },
        new() { { "_id", "null receiver" }, { "A", BsonNull.Value }, { "B", "a" } },
        new() { { "_id", "missing receiver" }, { "B", "a" } },
        new() { { "_id", "both null" }, { "A", BsonNull.Value }, { "B", BsonNull.Value } },
        new() { { "_id", "both missing" } }
    ];

    public static TheoryData<string> StringMethods => new() { "StartsWith", "Contains", "EndsWith" };

    // #408: a null or missing term used to fail the whole query with a server error. It matches nothing, like a null receiver.
    [Theory]
    [MemberData(nameof(StringMethods))]
    public void A_null_or_missing_column_on_either_side_does_not_match(string method)
    {
        using var db = CreateNullableContext(method);
        var rows = db.Entities.AsNoTracking();

        var matches = method switch
        {
            "StartsWith" => rows.Where(r => r.A!.StartsWith(r.B!)),
            "Contains" => rows.Where(r => r.A!.Contains(r.B!)),
            _ => rows.Where(r => r.A!.EndsWith(r.B!))
        };

        Assert.Equal(["empty term", "match"], matches.Select(r => r.Id).ToList().Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(StringMethods))]
    public void A_negated_match_includes_the_rows_with_a_null_or_missing_column(string method)
    {
        using var db = CreateNullableContext(method);
        var rows = db.Entities.AsNoTracking();

        var matches = method switch
        {
            "StartsWith" => rows.Where(r => !r.A!.StartsWith(r.B!)),
            "Contains" => rows.Where(r => !r.A!.Contains(r.B!)),
            _ => rows.Where(r => !r.A!.EndsWith(r.B!))
        };

        Assert.Equal(
            ["both missing", "both null", "missing receiver", "missing term", "no match", "null receiver", "null term"],
            matches.Select(r => r.Id).ToList().Order(StringComparer.Ordinal));
    }

    // Followed by a sort on the value, so that the match is computed on the server.
    [Theory]
    [MemberData(nameof(StringMethods))]
    public void A_match_with_a_null_or_missing_column_sorts_as_false(string method)
    {
        using var db = CreateNullableContext(method);
        var rows = db.Entities.AsNoTracking();

        var sorted = method switch
        {
            "StartsWith" => rows.OrderByDescending(r => r.A!.StartsWith(r.B!)),
            "Contains" => rows.OrderByDescending(r => r.A!.Contains(r.B!)),
            _ => rows.OrderByDescending(r => r.A!.EndsWith(r.B!))
        };

        Assert.Equal(["empty term", "match"], sorted.ThenBy(r => r.Id).Select(r => r.Id).ToList().Take(2));
        Assert.Equal("both missing", sorted.ThenBy(r => r.Id).Select(r => r.Id).ToList()[2]);
    }

    [Fact]
    public void A_null_column_compared_with_itself_does_not_match()
    {
        using var db = CreateNullableContext("Same");

        Assert.Equal(
            ["empty term", "match", "missing term", "no match", "null term"],
            db.Entities.AsNoTracking().Where(r => r.A!.StartsWith(r.A!)).Select(r => r.Id).ToList().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void All_is_false_when_a_column_is_null()
    {
        using var db = CreateNullableContext("All");
        var rows = db.Entities.AsNoTracking();

        Assert.True(rows.Where(r => r.Id == "match").All(r => r.A!.EndsWith(r.B!)));
        Assert.False(rows.Where(r => r.Id == "match" || r.Id == "null term").All(r => r.A!.EndsWith(r.B!)));
        Assert.False(rows.Where(r => r.Id == "match" || r.Id == "missing receiver").All(r => r.A!.StartsWith(r.B!)));
        Assert.True(rows.Where(r => r.Id == "both missing").All(r => !r.A!.Contains(r.B!)));
    }

    public class Order
    {
        public int Id { get; set; }
        public string? Label { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Customer
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    public class Part
    {
        public string? A { get; set; }
        public string? B { get; set; }
    }

    private class OrderContext(DbContextOptions options, string suffix) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection("orders" + suffix);
                b.Property(o => o.Id).ValueGeneratedNever();
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
                b.OwnsMany(o => o.Parts);
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection("customers" + suffix);
                b.Property(c => c.Id).ValueGeneratedNever();
            });
        }
    }

    private OrderContext CreateOrderContext()
    {
        var builder = new DbContextOptionsBuilder<OrderContext>()
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                o => o.UseQueryProvider(MongoQueryProvider.NativeOnly));
        var db = new OrderContext(builder.Options, Guid.NewGuid().ToString("N")[..8]);
        db.AddRange(new Customer { Id = 1, Name = "a" }, new Customer { Id = 2, Name = null });
        db.AddRange(
            new Order { Id = 1, Label = "aba", CustomerId = 1, Parts = [new Part { A = "aba", B = "a" }, new Part { A = "aba", B = null }] },
            new Order { Id = 2, Label = "xyz", CustomerId = 1, Parts = [new Part { A = null, B = "a" }] },
            new Order { Id = 3, Label = "aba", CustomerId = 2, Parts = [new Part { A = "aba", B = "a" }] },
            new Order { Id = 4, Label = "aba" });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return db;
    }

    [Theory]
    [MemberData(nameof(StringMethods))]
    public void A_null_or_unmatched_reference_does_not_match(string method)
    {
        using var db = CreateOrderContext();
        var orders = db.Set<Order>();

        var (matches, others) = method switch
        {
            "StartsWith" => (orders.Where(o => o.Label!.StartsWith(o.Customer!.Name!)), orders.Where(o => !o.Label!.StartsWith(o.Customer!.Name!))),
            "Contains" => (orders.Where(o => o.Label!.Contains(o.Customer!.Name!)), orders.Where(o => !o.Label!.Contains(o.Customer!.Name!))),
            _ => (orders.Where(o => o.Label!.EndsWith(o.Customer!.Name!)), orders.Where(o => !o.Label!.EndsWith(o.Customer!.Name!)))
        };

        Assert.Equal([1], matches.Select(o => o.Id).ToList());
        Assert.Equal([2, 3, 4], others.Select(o => o.Id).ToList().Order());
    }

    [Theory]
    [MemberData(nameof(StringMethods))]
    public void An_owned_element_with_a_null_column_does_not_match(string method)
    {
        using var db = CreateOrderContext();
        var orders = db.Set<Order>();

        var (any, all, anyNot) = method switch
        {
            "StartsWith" => (orders.Where(o => o.Parts.Any(p => p.A!.StartsWith(p.B!))), orders.Where(o => o.Parts.All(p => p.A!.StartsWith(p.B!))),
                orders.Where(o => o.Parts.Any(p => !p.A!.StartsWith(p.B!)))),
            "Contains" => (orders.Where(o => o.Parts.Any(p => p.A!.Contains(p.B!))), orders.Where(o => o.Parts.All(p => p.A!.Contains(p.B!))),
                orders.Where(o => o.Parts.Any(p => !p.A!.Contains(p.B!)))),
            _ => (orders.Where(o => o.Parts.Any(p => p.A!.EndsWith(p.B!))), orders.Where(o => o.Parts.All(p => p.A!.EndsWith(p.B!))),
                orders.Where(o => o.Parts.Any(p => !p.A!.EndsWith(p.B!))))
        };

        Assert.Equal([1, 3], any.Select(o => o.Id).ToList().Order());
        Assert.Equal([3, 4], all.Select(o => o.Id).ToList().Order());
        Assert.Equal([1, 2], anyNot.Select(o => o.Id).ToList().Order());
    }

    private SingleEntityDbContext<NullableRow> CreateNullableContext(string name)
    {
        var collection = database.OpenCollection<NullableRow>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(name + Guid.NewGuid().ToString("N")[..8]));
        collection.Insert(NullAndMissingRows.Select(d => (BsonDocument)d.DeepClone()).ToArray());

        return SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });
    }

    // All(pred): the consumer of MongoExpressionNegator.TryNegate's field-to-field-regex exemption. Lowers to a
    // negated top-level complement, so it's asserted separately from the Where helper.
    [Fact]
    public void All_with_field_to_field_starts_with()
    {
        Row[] rows =
        [
            new Row { A = "Hello world", B = "Hello" },
            new Row { A = "Goodbye", B = "Hello" }
        ];
        var collection = Seed(rows);
        Expression<Func<Row, bool>> predicate = r => r.A.StartsWith(r.B);

        var oracle = rows.AsQueryable().All(predicate);

        using var nativeOnly = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var nativeOnlyResult = nativeOnly.Entities.AsNoTracking().All(predicate);
        Assert.Equal(oracle, nativeOnlyResult);
    }

    // `predicate` must be an Expression, not a Func, or it binds to Enumerable.Where and never runs natively.
    private void AssertMatchesOracle(Row[] rows, Expression<Func<Row, bool>> predicate)
    {
        var collection = Seed(rows);

        using var oracleDb = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var oracle = oracleDb.Entities.AsNoTracking().ToList().AsQueryable().Where(predicate).Select(r => r.Id).ToList();

        using var nativeOnly = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var nativeOnlyResult = nativeOnly.Entities.AsNoTracking().Where(predicate).Select(r => r.Id).ToList();
        Assert.Equal(oracle.OrderBy(x => x), nativeOnlyResult.OrderBy(x => x));
    }

    private TestCollection<Row> Seed(Row[] rows)
    {
        var collection = database.OpenCollection<Row>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(Guid.NewGuid().ToString("N")[..8]));
        collection.Seed(rows);
        return collection;
    }

    private static SingleEntityDbContext<Row> CreateContext(TestCollection<Row> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });
}

/// <summary>
/// Native <c>StartsWith</c>/<c>EndsWith</c>/<c>Contains</c> over a <i>computed</i> string receiver
/// (<c>(x.A + "").Contains("1")</c>, <c>(x.S ?? "z").StartsWith("a")</c>, <c>x.U.ToString().Contains("7")</c>).
/// A computed receiver has no query-dialect form, so it must always render via <c>$expr</c>/<c>$regexMatch</c>;
/// the query-dialect <c>{ path: /re/ }</c> form would match nothing. Also covers the unsigned/sbyte integral
/// <c>ToString()</c> receivers.
/// </summary>
public class NativeComputedReceiverRegexTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public ObjectId Id { get; set; }
        public int A { get; set; }
        public string? S { get; set; }
        public string? S2 { get; set; }
        public uint U { get; set; }
        public ushort US { get; set; }
        public sbyte SB { get; set; }
        public ulong UL { get; set; }
    }

    private static Row[] Rows() =>
    [
        new() { A = 1, S = "abc", S2 = null, U = 7, US = 17, SB = -7, UL = 70 },
        new() { A = 21, S = null, S2 = "ab", U = 12, US = 12, SB = 12, UL = 12 },
        new() { A = 3, S = "x1", S2 = "q", U = 2000000007, US = 65507, SB = -128, UL = 17 },
        new() { A = 40, S = null, S2 = null, U = int.MaxValue, US = ushort.MaxValue, SB = sbyte.MaxValue, UL = 0 },
    ];

    [Fact]
    public void Contains_over_int_concat_receiver()
        => AssertWhere(x => (x.A + "").Contains("1"));

    [Fact]
    public void StartsWith_over_coalesce_receiver()
        => AssertWhere(x => (x.S ?? "z").StartsWith("a"));

    // `x.S + "q"` over a null S: C# gives "q", and so does native ($concat coalesces each operand to ""), so these
    // compare NativeOnly with the CLR oracle.
    [Fact]
    public void Negated_EndsWith_over_concat_receiver()
        => AssertWhereAgainstClrOracle(x => !(x.S + "q").EndsWith("q1"));

    [Fact]
    public void Negated_EndsWith_over_concat_receiver_that_discriminates()
        => AssertWhereAgainstClrOracle(x => !(x.S + "q").EndsWith("1q"));

    [Fact]
    public void EndsWith_over_concat_receiver()
        => AssertWhereAgainstClrOracle(x => (x.S + "q").EndsWith("1q"));

    [Fact]
    public void Contains_over_uint_ToString_receiver()
        => AssertWhere(x => x.U.ToString().Contains("7"));

    [Fact]
    public void Contains_over_ushort_ToString_receiver()
        => AssertWhere(x => x.US.ToString().Contains("7"));

    [Fact]
    public void StartsWith_over_sbyte_ToString_receiver()
        => AssertWhere(x => x.SB.ToString().StartsWith("-"));

    [Fact]
    public void Contains_over_ulong_ToString_receiver()
        => AssertWhere(x => x.UL.ToString().Contains("7"));

    // The spec shape behind Northwind's Ternary_* tests: a predicate over a projected computed string.
    [Fact]
    public void FirstOrDefault_Contains_over_projected_conditional_concat()
    {
        var collection = Seed(Rows());
        var result = NativeModeAssert.NativeRows<string?>(mode =>
        {
            using var db = CreateContext(collection, mode);
            return
            [
                db.Entities.AsNoTracking().OrderBy(x => x.Id)
                    .Select(x => x != null ? x.A + "" : null).FirstOrDefault(s => s!.Contains("1"))
            ];
        });
        Assert.Equal("1", Assert.Single(result));
    }

    // Null receiver: `x.S + x.S2` with both null is "" in C# and in native ($concat coalesces each operand to ""),
    // so it never matches, like the existing field receiver over a null field (x.S.StartsWith("a"), below).
    // NativeOnly is compared with the CLR oracle.
    [Fact]
    public void StartsWith_over_concat_of_null_fields()
    {
        var rows = Rows();
        var collection = Seed(rows);

        var computed = Query(collection, MongoQueryProvider.NativeOnly, x => (x.S + x.S2).StartsWith("a"));
        Assert.Equal(Oracle(rows, x => (x.S + x.S2).StartsWith("a")), computed);
        Assert.Equal([rows[0].Id, rows[1].Id], computed); // "abc" and null + "ab"; both-null rows are excluded

        // The existing field-receiver behavior for a null field: no match, same as the computed receiver.
        var field = NativeModeAssert.NativeRows(mode => Query(collection, mode, x => x.S!.StartsWith("a")));
        Assert.Equal([rows[0].Id], field);
    }

    // A receiver that really is null (`x.S ?? x.S2`, both null; C# would throw). $regexMatch over a null input is
    // false, as the query-dialect regex is over a null field, and the negated form is true, as
    // { S: { $not: /^a/ } } is for a null S. Pinned against the field receiver.
    [Fact]
    public void Null_valued_computed_receiver_matches_field_receiver_over_a_null_field()
    {
        var rows = Rows();
        var collection = Seed(rows);

        var computed = NativeModeAssert.NativeRows(mode => Query(collection, mode, x => (x.S ?? x.S2)!.StartsWith("a")));
        var field = NativeModeAssert.NativeRows(mode => Query(collection, mode, x => x.S!.StartsWith("a")));
        Assert.Equal([rows[0].Id, rows[1].Id], computed);
        Assert.Equal([rows[0].Id], field);

        var negatedComputed = NativeModeAssert.NativeRows(
            mode => Query(collection, mode, x => !(x.S ?? x.S2)!.StartsWith("a")));
        var negatedField = NativeModeAssert.NativeRows(mode => Query(collection, mode, x => !x.S!.StartsWith("a")));
        Assert.Equal([rows[2].Id, rows[3].Id], negatedComputed);
        Assert.Equal([rows[1].Id, rows[2].Id, rows[3].Id], negatedField);
    }

    // ulong above long.MaxValue: EF's default UInt64Serializer (Int64 representation, no overflow allowed) refuses
    // to store it, so every stored ulong is exactly representable and $toString over it matches .NET.
    [Fact]
    public void Ulong_above_long_MaxValue_is_not_storable_so_ToString_is_exact()
    {
        var collection = database.OpenCollection<Row>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(Guid.NewGuid().ToString("N")[..8]));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        db.Entities.Add(new Row { UL = (ulong)long.MaxValue + 7 });
        var ex = Record.Exception(() => db.SaveChanges());
        Assert.IsType<OverflowException>(ex);
        Assert.Empty(database.MongoDatabase.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName)
            .Find(FilterDefinition<BsonDocument>.Empty).ToList());
    }

    // Likewise uint above int.MaxValue (UInt32Serializer: Int32 representation, no overflow allowed).
    [Fact]
    public void Uint_above_int_MaxValue_is_not_storable_so_ToString_is_exact()
    {
        var collection = database.OpenCollection<Row>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(Guid.NewGuid().ToString("N")[..8]));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        db.Entities.Add(new Row { U = (uint)int.MaxValue + 7 });
        var ex = Record.Exception(() => db.SaveChanges());
        Assert.IsType<OverflowException>(ex);
        Assert.Empty(database.MongoDatabase.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName)
            .Find(FilterDefinition<BsonDocument>.Empty).ToList());
    }

    // The largest storable unsigned values: $toString renders them exactly.
    [Fact]
    public void Unsigned_ToString_at_the_storable_maximum()
    {
        var collection = Seed([new Row { U = int.MaxValue, UL = long.MaxValue }, new Row { U = 5, UL = 5 }]);
        var result = NativeModeAssert.NativeRows(mode =>
        {
            using var db = CreateContext(collection, mode);
            return db.Entities.AsNoTracking()
                .Where(x => x.U.ToString().EndsWith("647") && x.UL.ToString().EndsWith("807"))
                .Select(x => x.U).ToList();
        });
        Assert.Equal([(uint)int.MaxValue], result);
    }

    private void AssertWhere(Expression<Func<Row, bool>> predicate)
    {
        var rows = Rows();
        var collection = Seed(rows);
        var result = NativeModeAssert.NativeRows(mode => Query(collection, mode, predicate));
        Assert.Equal(Oracle(rows, predicate), result);
    }

    private void AssertWhereAgainstClrOracle(Expression<Func<Row, bool>> predicate)
    {
        var rows = Rows();
        var collection = Seed(rows);
        Assert.Equal(Oracle(rows, predicate), Query(collection, MongoQueryProvider.NativeOnly, predicate));
    }

    private static List<ObjectId> Oracle(Row[] rows, Expression<Func<Row, bool>> predicate)
        => rows.AsQueryable().Where(predicate).Select(r => r.Id).OrderBy(x => x).ToList();

    private static List<ObjectId> Query(TestCollection<Row> collection, MongoQueryProvider mode, Expression<Func<Row, bool>> predicate)
    {
        using var db = CreateContext(collection, mode);
        return db.Entities.AsNoTracking().Where(predicate).Select(r => r.Id).ToList().OrderBy(x => x).ToList();
    }

    // Seeded through EF so the provider's own serializers (not the driver's class map) decide the stored shape.
    private TestCollection<Row> Seed(Row[] rows)
    {
        var collection = database.OpenCollection<Row>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(Guid.NewGuid().ToString("N")[..8]));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        db.Entities.AddRange(rows);
        db.SaveChanges();
        return collection;
    }

    private static SingleEntityDbContext<Row> CreateContext(TestCollection<Row> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });
}
