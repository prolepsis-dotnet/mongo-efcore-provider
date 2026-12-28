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
using System.Collections.Immutable;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Queries that failed with an unrelated error while they were compiled (#409). A shape that has no translation is refused, with the query and
/// the reason in the message, and nothing is sent to the server.
/// </summary>
public class RefusedInsteadOfCrashingTests(RefusedInsteadOfCrashingTests.Fixture fixture)
    : IClassFixture<RefusedInsteadOfCrashingTests.Fixture>
{
    public class Order
    {
        public int Id { get; set; }
        public Address Address { get; set; } = null!;
        public List<Line> Lines { get; set; } = [];
    }

    public class Address
    {
        public int Number { get; set; }
        public Street Street { get; set; } = null!;
    }

    public class Street
    {
        public string Name { get; set; } = "";
    }

    public class Line
    {
        public string Name { get; set; } = "";
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public string Name { get; set; } = "";
    }

    private sealed class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder mb)
            => mb.Entity<Order>(b =>
            {
                b.ToCollection("ricOrders");
                b.OwnsOne(o => o.Address, a => a.OwnsOne(x => x.Street));
                b.OwnsMany(o => o.Lines, l => l.OwnsMany(x => x.Parts));
            });
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = CreateContext(MongoQueryProvider.NativeOnly);
            db.AddRange(
                NewOrder(1, 2), NewOrder(2, 1), NewOrder(3, 9));
            await db.SaveChangesAsync();

            static Order NewOrder(int id, int number)
                => new()
                {
                    Id = id,
                    Address = new Address { Number = number, Street = new Street { Name = "S" + number } },
                    Lines = [new Line { Name = "L" + id, Parts = [new Part { Name = "P" + id }] }]
                };
        }

        internal DbContext CreateContext(MongoQueryProvider mode)
            => new Ctx(new DbContextOptionsBuilder<Ctx>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
    }

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Entity_of_a_join_with_a_join(MongoQueryProvider mode)
        => AssertRefused(
            mode,
            orders => orders.Join(
                orders.Join(orders, o => o.Id, p => p.Address.Number, (o, p) => p), o => o.Id, p => p.Id, (o, p) => new { o.Id, p }),
            "'Order' read from a joined query");

    // The specification tests that crashed join embedded documents, but one such join has a translation. Order 1 matches the address of
    // order 2, and the other way around.
    [Fact]
    public void Embedded_document_of_a_join()
        => NativeModeAssert.NativeAndExpected(
            mode =>
            {
                using var db = fixture.CreateContext(mode);
                var orders = db.Set<Order>().AsNoTracking();
                return orders
                    .Join(orders.Select(o => o.Address).Where(a => a != null), o => o.Id, a => a.Number, (o, a) => new { o.Id, o.Address, a })
                    .ToList().OrderBy(r => r.Id)
                    .Select(r => $"{r.Id}:{r.Address.Number}:{r.Address.Street.Name}:{r.a.Number}:{r.a.Street.Name}").ToList();
            },
            ["1:2:S2:1:S1", "2:1:S1:2:S2"]);

    // Refused after #409, and translated since #252.
    [Fact]
    public void Embedded_object_of_distinct_embedded_objects()
        => NativeModeAssert.NativeAndExpected(
            mode =>
            {
                using var db = fixture.CreateContext(mode);
                return db.Set<Order>().AsNoTracking().OrderBy(o => o.Id).Select(o => o.Address).Take(10).Distinct().Select(a => a.Street)
                    .ToList().Select(s => s.Name).Order().ToList();
            },
            ["S1", "S2", "S9"]);

    [Theory, InlineData(MongoQueryProvider.NativeOnly), InlineData(MongoQueryProvider.Native)]
    public void Collection_nested_in_a_projected_collection(MongoQueryProvider mode)
        => AssertRefused(
            mode,
            orders => orders.OrderBy(o => o.Id).Select(o => o.Lines.Select(l => l.Parts.Select(p => new { p.Name }).ToList())),
            "nested in the elements of another collection");

    [Fact]
    public void Contains_on_an_immutable_array()
    {
        var ids = ImmutableArray.Create(1, 3);

#if EF8
        NativeModeAssert.Refused(mode => Ids(mode, orders => orders.Where(o => ids.Contains(o.Id))));
#else
        NativeModeAssert.NativeAndExpected(mode => Ids(mode, orders => orders.Where(o => ids.Contains(o.Id))), [1, 3]);
        NativeModeAssert.NativeAndExpected(mode => Ids(mode, orders => orders.Where(o => !ids.Contains(o.Id))), [2]);
#endif

        List<int> Ids(MongoQueryProvider mode, Func<IQueryable<Order>, IQueryable<Order>> filter)
        {
            using var db = fixture.CreateContext(mode);
            return filter(db.Set<Order>()).OrderBy(o => o.Id).Select(o => o.Id).ToList();
        }
    }

    private void AssertRefused<T>(MongoQueryProvider mode, Func<IQueryable<Order>, IQueryable<T>> query, string reason)
    {
        using var db = fixture.CreateContext(mode);
        var message = Assert.ThrowsAny<InvalidOperationException>(() => query(db.Set<Order>().AsNoTracking()).ToList()).Message;

        Assert.Contains("DbSet<Order>()", message);
        Assert.Contains("could not be translated", message);
        Assert.Contains(reason, message);
    }
}
