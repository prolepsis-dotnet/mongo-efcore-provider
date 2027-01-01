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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A set operation compares rows as documents, where a value that is missing isn't a null. Every operand has to have a null for what an absent reference or
/// owned object doesn't have, also one with a <c>Distinct</c> or <c>GroupBy</c> of its own (#626).
/// </summary>
public class MissingValueInSetOperationTests(MissingValueInSetOperationTests.Fixture fixture) : IClassFixture<MissingValueInSetOperationTests.Fixture>
{
    public enum Level
    {
        Low,
        High
    }

    public abstract class Values
    {
        public bool Active { get; set; }

        // Stored as Y and N.
        public bool TextActive { get; set; }
        public int Rank { get; set; }
        public long Big { get; set; }
        public double Ratio { get; set; }
        public decimal Fee { get; set; }
        public DateTime Day { get; set; }
        public DateTimeOffset Moment { get; set; }
        public Guid Code { get; set; }
        public Level Level { get; set; }
        public int? Score { get; set; }
        public bool? Maybe { get; set; }
        public string Name { get; set; } = null!;
        public byte[] Bytes { get; set; } = null!;
    }

    public class Order : Values
    {
        public int Id { get; set; }
        public int Group { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public Box? Box { get; set; }
        public List<Item> Items { get; set; } = [];
    }

    public class Item
    {
        public int Number { get; set; }
        public string Name { get; set; } = null!;
        public Part? Part { get; set; }
    }

    public class Part
    {
        public int Number { get; set; }
        public string Name { get; set; } = null!;
    }

    public class Customer : Values
    {
        public int Id { get; set; }
        public int? RegionId { get; set; }
        public Region? Region { get; set; }
        public Home? Home { get; set; }
        public List<Order> Orders { get; set; } = [];
    }

    public class Region : Values
    {
        public int Id { get; set; }
    }

    public class Box : Values
    {
        public Inner? Inner { get; set; }
    }

    public class Inner : Values;

    public class Home : Values;

    private static readonly DateTime Day1 = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Of the orders in group 1, two have neither a customer nor a box. Customer 1 and the box of order 1 have the values of 1, customer 2 and the box of
    // order 2 those of 2. Customer 2 has no region or home, and box 2 no inner object.
    [Fact]
    public void A_value_of_a_reference()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders;

        AssertOneNull(orders.Select(o => new { o.Group, V = (bool?)o.Customer!.Active }), new { Group = 1, V = (bool?)true }, new { Group = 1, V = (bool?)false }, new { Group = 1, V = (bool?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (bool?)o.Customer!.TextActive }), new { Group = 1, V = (bool?)true }, new { Group = 1, V = (bool?)false }, new { Group = 1, V = (bool?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (int?)o.Customer!.Rank }), new { Group = 1, V = (int?)1 }, new { Group = 1, V = (int?)2 }, new { Group = 1, V = (int?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (bool?)o.Customer!.Region!.Active }), new { Group = 1, V = (bool?)true }, new { Group = 1, V = (bool?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (bool?)o.Customer!.Home!.Active }), new { Group = 1, V = (bool?)true }, new { Group = 1, V = (bool?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = o.Customer == null ? null : (bool?)o.Customer.Active }), new { Group = 1, V = (bool?)true }, new { Group = 1, V = (bool?)false }, new { Group = 1, V = (bool?)null });
    }

    [Fact]
    public void A_value_of_an_owned_object()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders;

        AssertOneNull(orders.Select(o => new { o.Group, V = (bool?)o.Box!.Active }), new { Group = 1, V = (bool?)true }, new { Group = 1, V = (bool?)false }, new { Group = 1, V = (bool?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (int?)o.Box!.Rank }), new { Group = 1, V = (int?)1 }, new { Group = 1, V = (int?)2 }, new { Group = 1, V = (int?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (long?)o.Box!.Rank }), new { Group = 1, V = (long?)1 }, new { Group = 1, V = (long?)2 }, new { Group = 1, V = (long?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (long?)o.Box!.Big }), new { Group = 1, V = (long?)1 }, new { Group = 1, V = (long?)2 }, new { Group = 1, V = (long?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (double?)o.Box!.Ratio }), new { Group = 1, V = (double?)1.5 }, new { Group = 1, V = (double?)2.5 }, new { Group = 1, V = (double?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (decimal?)o.Box!.Fee }), new { Group = 1, V = (decimal?)1.5m }, new { Group = 1, V = (decimal?)2.5m }, new { Group = 1, V = (decimal?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (DateTime?)o.Box!.Day }), new { Group = 1, V = (DateTime?)Day1 }, new { Group = 1, V = (DateTime?)Day1.AddDays(1) }, new { Group = 1, V = (DateTime?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (DateTimeOffset?)o.Box!.Moment }), new { Group = 1, V = (DateTimeOffset?)Day1 }, new { Group = 1, V = (DateTimeOffset?)Day1.AddDays(1) }, new { Group = 1, V = (DateTimeOffset?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (Guid?)o.Box!.Code }), new { Group = 1, V = (Guid?)Code(1) }, new { Group = 1, V = (Guid?)Code(2) }, new { Group = 1, V = (Guid?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (Level?)o.Box!.Level }), new { Group = 1, V = (Level?)Level.High }, new { Group = 1, V = (Level?)Level.Low }, new { Group = 1, V = (Level?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (int?)o.Box!.Level }), new { Group = 1, V = (int?)1 }, new { Group = 1, V = (int?)0 }, new { Group = 1, V = (int?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = (bool?)o.Box!.Inner!.Active }), new { Group = 1, V = (bool?)true }, new { Group = 1, V = (bool?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = o.Box == null ? null : (int?)o.Box.Rank }), new { Group = 1, V = (int?)1 }, new { Group = 1, V = (int?)2 }, new { Group = 1, V = (int?)null });
    }

    // They aren't nullable in the model, but need no cast to be null without the object that they are in.
    [Fact]
    public void A_required_text_or_array()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders;

        AssertOneNull(orders.Select(o => new { o.Group, V = o.Box!.Name }), new { Group = 1, V = "1" }, new { Group = 1, V = "2" }, new { Group = 1, V = (string)null! });
        AssertOneNull(orders.Select(o => new { o.Group, V = o.Customer!.Name }), new { Group = 1, V = "1" }, new { Group = 1, V = "2" }, new { Group = 1, V = (string)null! });
        AssertOneNull(orders.Select(o => new { o.Group, V = o.Box!.Inner!.Name }), new { Group = 1, V = "1" }, new { Group = 1, V = (string)null! });
        AssertOneNull(orders.Select(o => o.Box!.Name).Where(n => n != "1"), "2", null!);

        var bytes = orders.Select(o => new { o.Group, V = o.Box!.Bytes });
        Assert.Equal(["", "1", "2"], bytes.Union(bytes.Distinct()).ToList().Select(r => r.V == null ? "" : r.V[0].ToString()).Order());
        Assert.Empty(bytes.Except(bytes.Distinct()));
    }

    [Fact]
    public void A_value_of_an_element()
    {
        using var db = fixture.CreateContext();
        var items = db.Orders.SelectMany(o => o.Items);

        // Every row has the item, but not every item has a part.
        AssertOneNull(items.Select(i => new { V = (int?)i.Number, i.Name }), new { V = (int?)1, Name = "a" }, new { V = (int?)2, Name = "b" });
        AssertOneNull(items.Select(i => new { i.Name, V = (int?)i.Part!.Number }), new { Name = "a", V = (int?)1 }, new { Name = "b", V = (int?)null });
        AssertOneNull(items.Select(i => new { i.Name, V = i.Part!.Name }), new { Name = "a", V = "p" }, new { Name = "b", V = (string)null! });
    }

    [Fact]
    public void A_nested_object_in_a_group_key()
    {
        using var db = fixture.CreateContext();
        var rows = db.Orders.Select(o => new { o.Group, X = new { V = (int?)o.Customer!.Rank } });
        var grouped = db.Orders.GroupBy(o => new { o.Group, X = new { V = (int?)o.Customer!.Rank } }).Select(g => new { g.Key.Group, g.Key.X });

        Assert.Equal(["1:", "1:1", "1:2"], rows.Union(grouped).ToList().Select(r => $"{r.Group}:{r.X.V}").Order());
        Assert.Equal(["1:", "1:1", "1:2"], rows.Distinct().Union(grouped).ToList().Select(r => $"{r.Group}:{r.X.V}").Order());
        Assert.Empty(grouped.Except(rows));
    }

    // The null of the condition, and the one of the missing object.
    [Fact]
    public void A_value_behind_a_condition()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders;

        AssertOneNull(orders.Select(o => new { o.Group, V = o.Id > 1 ? (int?)o.Box!.Rank : null }), new { Group = 1, V = (int?)2 }, new { Group = 1, V = (int?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = o.Id > 1 ? (bool?)o.Customer!.Active : null }), new { Group = 1, V = (bool?)false }, new { Group = 1, V = (bool?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = o.Box!.Maybe ?? (bool?)o.Box.Active }), new { Group = 1, V = (bool?)true }, new { Group = 1, V = (bool?)false }, new { Group = 1, V = (bool?)null });
        AssertOneNull(orders.Select(o => new { o.Group, V = o.Box!.Score ?? (int?)o.Customer!.Rank }), new { Group = 1, V = (int?)1 }, new { Group = 1, V = (int?)2 }, new { Group = 1, V = (int?)null });
    }

    [Fact]
    public void A_value_in_a_nested_object()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders;

        AssertOneNull(orders.Select(o => new { o.Group, X = new { V = (int?)o.Customer!.Rank } }), new { Group = 1, X = new { V = (int?)1 } }, new { Group = 1, X = new { V = (int?)2 } }, new { Group = 1, X = new { V = (int?)null } });
        AssertOneNull(orders.Select(o => new { o.Group, X = new { V = (bool?)o.Customer!.Active } }), new { Group = 1, X = new { V = (bool?)true } }, new { Group = 1, X = new { V = (bool?)false } }, new { Group = 1, X = new { V = (bool?)null } });
        AssertOneNull(orders.Select(o => new { o.Group, X = new { V = (int?)o.Box!.Rank } }), new { Group = 1, X = new { V = (int?)1 } }, new { Group = 1, X = new { V = (int?)2 } }, new { Group = 1, X = new { V = (int?)null } });
    }

    [Fact]
    public void A_value_of_a_joined_row()
    {
        using var db = fixture.CreateContext();

        AssertOneNull(
            db.Orders.GroupJoin(db.Customers, o => o.CustomerId, c => (int?)c.Id, (o, cs) => new { o, cs })
                .SelectMany(t => t.cs.DefaultIfEmpty(), (t, c) => new { t.o.Group, V = (bool?)c!.Active }),
            new { Group = 1, V = (bool?)true }, new { Group = 1, V = (bool?)false }, new { Group = 1, V = (bool?)null });
        // Customer 1 has one order with a box, and customer 2 one of each.
        AssertOneNull(
            db.Customers.SelectMany(c => c.Orders).Select(o => new { o.Group, V = (int?)o.Box!.Rank }),
            new { Group = 1, V = (int?)1 }, new { Group = 1, V = (int?)2 }, new { Group = 1, V = (int?)null });
    }

    [Fact]
    public void A_stored_or_constant_null_on_the_other_side()
    {
        using var db = fixture.CreateContext();
        var stored = db.Orders.Where(o => o.Id == 3).Select(o => new { o.Group, V = o.Score });
        var constant = db.Orders.Where(o => o.Id == 3).Select(o => new { o.Group, V = (int?)null });
        var rows = db.Orders.Select(o => new { o.Group, V = (int?)o.Box!.Rank });
        var grouped = db.Orders.GroupBy(o => new { o.Group, V = (int?)o.Box!.Rank }).Select(g => new { g.Key.Group, g.Key.V });

        foreach (var nulls in new[] { stored, constant })
        {
            Assert.Equal(["1:", "1:1", "1:2"], nulls.Union(rows).ToList().Select(r => $"{r.Group}:{r.V}").Order());
            Assert.Equal(["1:", "1:1", "1:2"], nulls.Union(rows.Distinct()).ToList().Select(r => $"{r.Group}:{r.V}").Order());
            Assert.Equal(["1:", "1:1", "1:2"], rows.Distinct().Union(nulls).ToList().Select(r => $"{r.Group}:{r.V}").Order());
            Assert.Equal(["1:", "1:1", "1:2"], nulls.Union(grouped).ToList().Select(r => $"{r.Group}:{r.V}").Order());
            Assert.Equal(["1:"], nulls.Intersect(rows.Distinct()).ToList().Select(r => $"{r.Group}:{r.V}"));
            Assert.Equal(["1:1", "1:2"], rows.Distinct().Except(nulls).ToList().Select(r => $"{r.Group}:{r.V}").Order());
        }
    }

    [Fact]
    public void A_group_key_behind_a_condition()
    {
        using var db = fixture.CreateContext();
        var rows = db.Orders.Select(o => new { o.Group, V = o.Box!.Maybe ?? (bool?)o.Box.Active });
        var grouped = db.Orders.GroupBy(o => new { o.Group, V = o.Box!.Maybe ?? (bool?)o.Box.Active }).Select(g => new { g.Key.Group, g.Key.V });

        Assert.Equal(["1:", "1:False", "1:True"], rows.Union(grouped).ToList().Select(r => $"{r.Group}:{r.V}").Order());
        Assert.Empty(grouped.Except(rows));
    }

    [Fact]
    public void Operators_on_the_operand_and_on_the_result()
    {
        using var db = fixture.CreateContext();
        var rows = db.Orders.Select(o => new { o.Group, V = (bool?)o.Customer!.Active });

        Assert.Equal(["1:", "1:False", "1:True"],
            rows.Union(rows.Distinct().OrderBy(r => r.V).Take(2)).ToList().Select(r => $"{r.Group}:{r.V}").Order());
        Assert.Equal(["1:"], rows.Union(rows.Distinct().Where(r => r.V == null)).Where(r => r.V == null).ToList().Select(r => $"{r.Group}:{r.V}"));
        Assert.Equal(["1:", "1:False", "1:True"], rows.Union(rows).Union(rows.Distinct()).ToList().Select(r => $"{r.Group}:{r.V}").Order());
        Assert.Equal(["False:3", "True:2", ":3"],
            rows.Concat(rows.Distinct()).GroupBy(r => r.V).Select(g => new { g.Key, N = g.Count() }).ToList().Select(r => $"{r.Key}:{r.N}").OrderDescending().OrderBy(r => r[0] == ':'  ? 1 : 0).ThenBy(r => r));
    }

    // A value without a cast has to be there.
    [Fact]
    public void A_missing_value_of_a_non_nullable_type_throws()
    {
        using var db = fixture.CreateContext();
        var active = db.Orders.Select(o => new { o.Group, V = o.Customer!.Active });
        var rank = db.Orders.Select(o => new { o.Group, V = o.Box!.Rank });
        var condition = db.Orders.Select(o => new { o.Group, V = o.Id > 1 ? o.Box!.Rank : 0 });

        Assert.Throws<InvalidOperationException>(() => active.Union(active.Distinct()).ToList());
        Assert.Throws<InvalidOperationException>(() => rank.Union(rank.Distinct()).ToList());
        Assert.Throws<InvalidOperationException>(() => condition.Union(condition.Distinct()).ToList());
    }

    // A null must be the same value to every operand.
    private static void AssertOneNull<T>(IQueryable<T> rows, params T[] expected)
    {
        var distinct = rows.Distinct();

        AssertRows(expected, distinct);
        AssertRows(expected, rows.Union(rows));
        AssertRows(expected, rows.Union(distinct));
        AssertRows(expected, distinct.Union(rows));
        AssertRows(expected, distinct.Union(distinct));
        AssertRows(expected, rows.Concat(distinct).Distinct());
        AssertRows(expected, rows.Union(rows.Union(distinct)));
        AssertRows(expected, rows.Intersect(distinct));
        AssertRows(expected, distinct.Intersect(rows));
        AssertRows([], rows.Except(distinct));
        AssertRows([], distinct.Except(rows));
        Assert.Equal(expected.Length, rows.Union(distinct).Count());
    }

    private static void AssertRows<T>(IEnumerable<T> expected, IQueryable<T> query)
        => Assert.Equal(expected.Select(r => r?.ToString()).Order(), query.ToList().Select(r => r?.ToString()).Order());

    private static Guid Code(int number)
        => new(number, 0, 0, new byte[8]);

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();
        public DbSet<Customer> Customers => Set<Customer>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var yesOrNo = new BoolToStringConverter("N", "Y");
            modelBuilder.Entity<Region>(b =>
            {
                b.Property(r => r.Id).ValueGeneratedNever();
                b.Property(r => r.TextActive).HasConversion(yesOrNo);
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.TextActive).HasConversion(yesOrNo);
                b.HasOne(c => c.Region).WithMany().HasForeignKey(c => c.RegionId);
                b.OwnsOne(c => c.Home);
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId);
                b.OwnsOne(o => o.Box, x => x.OwnsOne(y => y.Inner));
                b.OwnsMany(o => o.Items, i => i.OwnsOne(x => x.Part));
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async System.Threading.Tasks.ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            await using var db = CreateContext();
            db.Add(Fill(new Region { Id = 1 }, 1));
            db.AddRange(
                Fill(new Customer { Id = 1, RegionId = 1, Home = Fill(new Home(), 1) }, 1),
                Fill(new Customer { Id = 2 }, 2));
            db.AddRange(
                Fill(new Order { Id = 1, Group = 1, CustomerId = 1, Box = Fill(new Box { Inner = Fill(new Inner(), 1) }, 1) }, 1),
                Fill(new Order { Id = 2, Group = 1, CustomerId = 2, Box = Fill(new Box(), 2) }, 2),
                Fill(new Order { Id = 3, Group = 1, Items = [new Item { Number = 1, Name = "a", Part = new Part { Number = 1, Name = "p" } }, new Item { Number = 2, Name = "b" }] }, 3),
                Fill(new Order { Id = 4, Group = 1 }, 4),
                Fill(new Order { Id = 5, Group = 1, CustomerId = 2 }, 5));
            await db.SaveChangesAsync();
        }

        private static T Fill<T>(T values, int number)
            where T : Values
        {
            values.Active = values.TextActive = number == 1;
            values.Rank = number;
            values.Big = number;
            values.Ratio = number + 0.5;
            values.Fee = number + 0.5m;
            values.Day = Day1.AddDays(number - 1);
            values.Moment = Day1.AddDays(number - 1);
            values.Code = Code(number);
            values.Level = number == 1 ? Level.High : Level.Low;
            values.Name = number.ToString();
            values.Bytes = [(byte)number];
            return values;
        }

        public Context CreateContext()
            => new(new DbContextOptionsBuilder()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly)).Options);
    }
}
