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
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>A test for null of the row that a left join gives, where the inner side of the join is a projection (#552). Each query is also run in memory.</summary>
public class LeftJoinedRowNullCheckTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Tells_an_order_without_a_customer(MongoQueryProvider mode)
    {
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y == null orderby x.Id select x.Id);
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y != null orderby x.Id select new { x.Id, y.Name });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, None = y == null, C = y == null ? "none" : y.Name });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new Row { Id = c.Id, Name = c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, None = y == null });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new RecordRow(c.Id, c.Name)) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, None = y == null });
        Check(mode, (o, c) => from x in o join y in c.Where(c => c.Id < 3).Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y == null orderby x.Id select x.Id);
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }).Where(r => r.Id < 3) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y == null orderby x.Id select x.Id);
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }).Select(r => new { Number = r.Id }) on x.CustomerId equals y.Number into ys from y in ys.DefaultIfEmpty() where y == null orderby x.Id select x.Id);
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, Inner = new { c.Name } }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y == null orderby x.Id select x.Id);
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void In_other_operators(MongoQueryProvider mode)
    {
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby y == null, x.Id select x.Id);
        Check(mode, (o, c) => new[] { (from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() select new { x, y }).All(r => r.y != null) });
        Check(mode, (o, c) => new[] { (from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() select new { x, y }).Count(r => r.y == null) });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() join z in c on x.OtherId equals z.Id where y == null orderby x.Id select new { x.Id, z.Name });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty()
            join z in c.Select(c => new { c.Id, c.Name }) on x.OtherId equals z.Id into zs from z in zs.DefaultIfEmpty() orderby x.Id select new { x.Id, NoY = y == null, NoZ = z == null });
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Of_a_row_of_a_constructor(MongoQueryProvider mode)
    {
        Check(mode, (o, c) => from x in o join y in c.Select(c => new RecordRow(c.Id, c.Name)) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y == null orderby x.Id select x.Id);
        Check(mode, (o, c) => from x in o join y in c.Select(c => new RecordRow(c.Id, c.Name)) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y != null && y.Name != null orderby y.Name select new { x.Id, y.Name });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new RecordRow(c.Id, c.Name)).Where(r => r.Id > 1).Select(r => new RecordRow(r.Id, r.Name)) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y == null orderby x.Id select x.Id);
        Check(mode, (o, c) => from x in o join y in c.Select(c => Tuple.Create(c.Id, c.Name)) on x.CustomerId equals y.Item1 into ys from y in ys.DefaultIfEmpty() orderby y == null, x.Id select x.Id);
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void After_operators_on_the_projection(MongoQueryProvider mode)
    {
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }).Where(r => r.Id < 3).Select(r => new { r.Name, r.Id }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, None = y == null });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }).OrderBy(r => r.Name).Select(r => new { r.Name, Number = r.Id }).Where(r => r.Number > 1).Select(r => new Row { Id = r.Number, Name = r.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, None = y == null });
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Of_one_row_or_another(MongoQueryProvider mode)
    {
        Check(mode, (o, c) => from x in o join y in c.Select(c => new Row { Id = c.Id, Name = c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, None = (x.Id > 2 ? y : null) == null });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new Row { Id = c.Id, Name = c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, Any = (x.Id > 2 ? y : new Row { Id = 1 }) != null });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() join z in c.Where(c => c.Id == 1).Select(c => new { c.Id, c.Name }) on x.OtherId equals z.Id into zs from z in zs.DefaultIfEmpty() orderby x.Id select new { x.Id, None = (y ?? z) == null });
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void A_row_in_the_result_is_null_without_a_document(MongoQueryProvider mode)
    {
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select y);
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, y });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new RecordRow(c.Id, c.Name)) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, In = new { y } });
        Check(mode, (o, c) => from x in o join y in c.Select(c => new RecordStructRow(c.Id, c.Name)) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, y.Name });
        Check(mode, (o, c) => new[] { (from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select y).First() });
        // The members alone don't tell it: without a document they are null, and nothing threw.
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Name }) on x.Text equals y.Name into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, y });
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void A_struct_is_never_null(MongoQueryProvider mode)
        => Check(mode, (o, c) => from x in o join y in c.Select(c => new RecordStructRow(c.Id, c.Name)) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() orderby x.Id select new { x.Id, None = (object)y == null });

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void A_constructed_row_is_never_null_in_any_operator(MongoQueryProvider mode)
    {
        Check(mode, (o, c) => c.Select(c => new RecordRow(c.Id, c.Name)).Distinct().Where(r => r != null && r.Id > 1).OrderBy(r => r.Id).Select(r => r.Id));
        Check(mode, (o, c) => new[] { c.Select(c => new { c.Id, c.Name }).Count(r => r != null), c.Select(c => new RecordRow(c.Id, c.Name)).Count(r => r == null) });
        Check(mode, (o, c) => c.Select(c => new { c.Id, c.Name }).OrderBy(r => r == null).ThenBy(r => r.Id).Select(r => r.Id));
        Check(mode, (o, c) => c.Select(c => new RecordRow(c.Id, c.Name)).OrderBy(r => r.Id).Reverse().Select(r => new { r.Name, Ok = r != null }));
        Check(mode, (o, c) => new[] { c.Select(c => new { c.Id, c.Name }).Concat(c.Select(c => new { c.Id, c.Name })).Count(r => r != null) });
        Check(mode, (o, c) => new[] { c.Select(c => Tuple.Create(c.Id, c.Name)).Concat(c.Select(c => Tuple.Create(c.Id, c.Name))).Count(r => r == null) });
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Another_row_of_the_same_values_is_never_null(MongoQueryProvider mode)
    {
        Check(mode, (o, c) => (from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() select new { Number = x.Id, Name = y == null ? null : y.Name }).Where(r => r != null).OrderBy(r => r.Number));
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id orderby x.Id select new { x.Id, None = y == null });

        // In memory this throws. Of the same type and the same members as the row of the join.
        using var db = CreateContext(mode);
        Assert.Equal(5, (from x in db.Orders join y in db.Customers.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() select new { y.Id, y.Name }).Count(r => r != null));
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Is_refused_where_the_document_is_not_known(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode);

        Assert.Throws<NativeTranslationNotSupportedException>(
            () => (from x in db.Orders join y in db.Customers.Select(c => new { C = c }) on x.CustomerId equals y.C.Id into ys from y in ys.DefaultIfEmpty() where y == null select x.Id).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => (from x in db.Orders join y in db.Customers.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() select new { y }).Distinct().Count(r => r.y == null));
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void An_operator_of_the_type_is_refused(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode);

        // It can take a row for null that isn't.
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => (from x in db.Orders join y in db.Customers.Select(c => new ByName(c.Id, c.Name)) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y == null select x.Id).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => (from x in db.Orders join y in db.Customers.Select(c => new ByName(0, null) { Id = c.Id, Name = c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y != null select x.Id).ToList());
    }

#if !EF8
    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void An_operator_of_the_type_deletes_nothing(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode);

        // In memory the order without a text stays.
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Orders.Select(o => new { o, Z = new ByName(o.Id, o.Text) }).Where(r => r.Z != null).Select(r => r.o).ExecuteDelete());
        Assert.Equal(5, db.Orders.Count());
    }
#endif

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Distinct_rows_are_not_answered_without_the_missing_one(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode);
        var rows = from x in db.Orders join y in db.Customers.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() select new { x.Id, x.CustomerId, y };

        Assert.Equal(5, rows.Distinct().Count());
        Assert.Equal(["Ann", null, "Cy"], rows.Where(r => r.CustomerId > 0 && r.CustomerId < 4).Distinct().AsEnumerable().OrderBy(r => r.Id).Select(r => r.y.Name));
        Assert.ThrowsAny<InvalidOperationException>(() => rows.Distinct().ToList());
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Of_a_row_with_a_tuple(MongoQueryProvider mode)
    {
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, T = new ValueTuple<int, string?>(c.Id, c.Name) }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where x.CustomerId > 0 && x.CustomerId < 4 && y.T.Item1 > 1 orderby y.T.Item1 select x.Id);
        Check(mode, (o, c) => from x in o join y in c.Select(c => new { c.Id, T = new ValueTuple<int, string?>(c.Id, c.Name) }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where y == null orderby x.Id select x.Id);
    }

    // The driver translates the filter here, in Native mode. It takes a missing field for a value, but not a missing document.
    [Fact]
    public void In_a_query_for_the_driver()
    {
        Check(MongoQueryProvider.Native, (o, c) => from x in o join y in c.Select(c => new RecordRow(c.Id, c.Name)) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where new KeyValuePair<int, int>(x.Id, 1).Key > 0 orderby x.Id select new { x.Id, None = y == null });
        Check(MongoQueryProvider.Native, (o, c) => from x in o join y in c.Select(c => new { c.Id, c.Name }) on x.CustomerId equals y.Id into ys from y in ys.DefaultIfEmpty() where new KeyValuePair<int, int>(x.Id, 1).Key > 0 orderby x.Id select new { x.Id, N = y != null ? y.Name : "none" });
    }

#if EF10 || EF11
    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Of_the_join_operators(MongoQueryProvider mode)
        => Check(mode, (o, c) => o.LeftJoin(c.Select(c => new { c.Id, c.Name }), x => x.CustomerId, y => y.Id, (x, y) => new { x.Id, None = y == null }).OrderBy(r => r.Id));
#else
    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void A_refusal_shows_the_query_as_it_was_written(MongoQueryProvider mode)
    {
        using var db = CreateContext(mode);

        // Navigation expansion refuses the operator, with the query in its message.
        var refusal = Assert.ThrowsAny<InvalidOperationException>(
            () => db.Orders.LeftJoin(db.Customers.Select(c => new { c.Id, c.Name }), x => x.CustomerId, y => y.Id, (x, y) => new { x.Id, None = y == null }).ToList());
        Assert.Contains("LeftJoin", refusal.Message);
        Assert.DoesNotContain("Mark", refusal.Message);
    }
#endif

    private static List<Customer> Customers()
        => [new() { Id = 1, Name = "Ann" }, new() { Id = 2, Name = null }, new() { Id = 3, Name = "Cy" }];

    private static List<Order> Orders()
        => [new() { Id = 1, CustomerId = 9, OtherId = 1, Text = "Ann" }, new() { Id = 2, CustomerId = 1, OtherId = 9 }, new() { Id = 3, CustomerId = 2, OtherId = 3 }, new() { Id = 4, CustomerId = 3, OtherId = 9 }, new() { Id = 5, OtherId = 2, Text = "Cy" }];

    private void Check<T>(MongoQueryProvider mode, Func<IQueryable<Order>, IQueryable<Customer>, IEnumerable<T>> query, [CallerArgumentExpression(nameof(query))] string text = "")
    {
        using var db = CreateContext(mode);
        var expected = query(Orders().AsQueryable(), Customers().AsQueryable()).ToList();
        string? failure = null;
        try
        {
            var actual = query(db.Orders, db.Customers).ToList();
            if (!expected.SequenceEqual(actual))
                failure = $"expected {string.Join("; ", expected)}, got {string.Join("; ", actual)}";
        }
        catch (Exception e)
        {
            failure = $"{e.GetType().Name}: {e.Message}";
        }

        Assert.True(failure is null, $"{text}\n{failure}");
    }

    private ShopContext CreateContext(MongoQueryProvider mode)
    {
        var context = new ShopContext(
            new DbContextOptionsBuilder().UseMongoDB(
                    database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        if (!context.Orders.Any())
        {
            context.AddRange(Orders());
            context.AddRange(Customers());
            context.SaveChanges();
        }

        return context;
    }

    private class ShopContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; }
        public DbSet<Customer> Customers { get; set; }
    }

    private class Order
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
        public int OtherId { get; set; }
        public string? Text { get; set; }
    }

    private class Customer
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    private class Row
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    private record RecordRow(int Id, string? Name);

    private record struct RecordStructRow(int Id, string? Name);

    private class ByName(int id, string? name)
    {
        public int Id { get; set; } = id;
        public string? Name { get; set; } = name;

        public static bool operator ==(ByName? a, ByName? b) => a?.Name == b?.Name;
        public static bool operator !=(ByName? a, ByName? b) => !(a == b);
        public override bool Equals(object? obj) => obj is ByName other && this == other;
        public override int GetHashCode() => Name?.GetHashCode() ?? 0;
    }
}
