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
using System.Globalization;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A converted property of a reference or a joined row, selected under a cast that changes no value (<c>(decimal?)o.Customer.Fee</c>) or after a
/// <c>Distinct</c>: the value of the model, not the one that is stored, and null without the document that it is in (#618).
/// </summary>
public class ConvertedValueUnderCastTests(ConvertedValueUnderCastTests.Fixture fixture) : IClassFixture<ConvertedValueUnderCastTests.Fixture>
{
    public enum Level
    {
        Low,
        High
    }

    public abstract class Values
    {
        // Stored in cents.
        public decimal Fee { get; set; }
        public decimal? MaybeFee { get; set; }

        // Stored as Y and N.
        public bool Active { get; set; }

        // Stored as its name.
        public Level Level { get; set; }

        // Stored with a prefix.
        public string? Code { get; set; }

        // Stored as ticks.
        public DateTime Day { get; set; }

        // Stored as text, without a converter.
        public int Rank { get; set; }

        // Stored as they are.
        public decimal Plain { get; set; }
        public Level PlainLevel { get; set; }
    }

    public class Order : Values
    {
        public int Id { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public Box? Box { get; set; }
    }

    public class Customer : Values
    {
        public int Id { get; set; }
        public int? RegionId { get; set; }
        public Region? Region { get; set; }
        public Box? Home { get; set; }
        public List<Order> Orders { get; set; } = [];
    }

    public class Region : Values
    {
        public int Id { get; set; }
    }

    public class Box : Values;

    private record Row<T>(int Id, T Value);

    private static readonly DateTime Day1 = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Customer 1 has the fee 1.5 and order 1, whose fee is 11.5. Customer 2 has 2.5, no MaybeFee or Code, and orders 2 and 3. Order 4 has no customer,
    // and customer 3 no order.
    [Fact]
    public void A_cast_value_of_a_reference()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.OrderBy(o => o.Id);

        Assert.Equal([1.5m, 2.5m, 2.5m, null], orders.Select(o => (decimal?)o.Customer!.Fee));
        Assert.Equal([1.5m, 2.5m, 2.5m, null], orders.Select(o => new { Fee = (decimal?)o.Customer!.Fee }).ToList().Select(r => r.Fee));
        Assert.Equal([1.5m, 2.5m, 2.5m, null], orders.Select(o => new Row<decimal?>(o.Id, (decimal?)o.Customer!.Fee)).ToList().Select(r => r.Value));
        Assert.Equal([1.5m, null, null, null], orders.Select(o => (decimal?)o.Customer!.MaybeFee));
        Assert.Equal([true, false, false, null], orders.Select(o => (bool?)o.Customer!.Active));
        Assert.Equal([Level.High, Level.Low, Level.Low, null], orders.Select(o => (Level?)o.Customer!.Level));
        Assert.Equal([Day1, Day1.AddDays(1), Day1.AddDays(1), null], orders.Select(o => (DateTime?)o.Customer!.Day));
        Assert.Equal([1, 2, 2, null], orders.Select(o => (int?)o.Customer!.Rank));
        Assert.Equal([1.5m, 2.5m, 2.5m, null], orders.Select(o => (object)o.Customer!.Fee));
    }

    [Fact]
    public void A_cast_value_further_away()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.OrderBy(o => o.Id);

        // Customer 1 has a region and a home, customer 2 has neither.
        Assert.Equal([21.5m, null, null, null], orders.Select(o => (decimal?)o.Customer!.Region!.Fee));
        Assert.Equal([31.5m, null, null, null], orders.Select(o => (decimal?)o.Customer!.Home!.Fee));
        Assert.Equal([true, null, null, null], orders.Select(o => (bool?)o.Customer!.Home!.Active));
    }

    [Fact]
    public void A_cast_value_in_an_expression()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.OrderBy(o => o.Id);

        Assert.Equal([1.5m, 2.5m, 2.5m, null], orders.Select(o => o.Customer != null ? (decimal?)o.Customer.Fee : null));
        Assert.Equal([null, 2.5m, 2.5m, null], orders.Select(o => o.Id > 1 ? (decimal?)o.Customer!.Fee : null));
        Assert.Equal([1.5m, 2.5m, 2.5m, 9m], orders.Select(o => (decimal?)o.Customer!.Fee ?? 9m));
        Assert.Equal([2.5m, 3.5m, 3.5m, null], orders.Select(o => (decimal?)o.Customer!.Fee + 1));
        Assert.Equal([2, 3],
            orders.Select(o => new { o.Id, Fee = (decimal?)o.Customer!.Fee }).Where(r => r.Fee == 2.5m).ToList().Select(r => r.Id));
        Assert.Equal([1.5m, 2.5m], orders.Take(2).Select(o => (decimal?)o.Customer!.Fee));
    }

    [Fact]
    public void A_cast_value_beside_the_entity()
    {
        using var db = fixture.CreateContext();

        Assert.Equal(["1:1.5:True", "2:2.5:False", "3:2.5:False", "4::"],
            db.Orders.OrderBy(o => o.Id).Select(o => new { Order = o, Fee = (decimal?)o.Customer!.Fee, Active = (bool?)o.Customer!.Active }).ToList()
                .Select(r => $"{r.Order.Id}:{Text(r.Fee)}:{r.Active}"));
    }

    [Fact]
    public void A_cast_value_of_a_joined_row()
    {
        using var db = fixture.CreateContext();

        Assert.Equal(["1:11.5", "2:12.5", "2:13.5", "3:"],
            db.Customers.GroupJoin(db.Orders, c => c.Id, o => o.CustomerId, (c, os) => new { c, os })
                .SelectMany(t => t.os.DefaultIfEmpty(), (t, o) => new { t.c.Id, Fee = (decimal?)o!.Fee })
                .ToList().Select(r => $"{r.Id}:{Text(r.Fee)}").Order());
        Assert.Equal(["1:True", "2:False", "2:False", "3:"],
            db.Customers.GroupJoin(db.Orders, c => c.Id, o => o.CustomerId, (c, os) => new { c, os })
                .SelectMany(t => t.os.DefaultIfEmpty(), (t, o) => new { t.c.Id, Active = (bool?)o!.Active })
                .ToList().Select(r => $"{r.Id}:{r.Active}").Order());
        Assert.Equal([1.5m, 2.5m, 2.5m],
            db.Orders.Join(db.Customers, o => o.CustomerId, c => c.Id, (o, c) => (decimal?)c.Fee).ToList().Order());
    }

#if EF10 || EF11
    [Fact]
    public void A_cast_value_after_a_LeftJoin()
    {
        using var db = fixture.CreateContext();

        Assert.Equal(["1:11.5", "2:12.5", "2:13.5", "3:"],
            db.Customers.LeftJoin(db.Orders, c => c.Id, o => o.CustomerId, (c, o) => new { c.Id, Fee = (decimal?)o!.Fee })
                .ToList().Select(r => $"{r.Id}:{Text(r.Fee)}").Order());
    }
#endif

    [Fact]
    public void A_cast_value_after_a_SelectMany()
    {
        using var db = fixture.CreateContext();
        var orders = db.Customers.SelectMany(c => c.Orders);

        Assert.Equal([11.5m, 12.5m, 13.5m], orders.Select(o => (decimal?)o.Fee).ToList().Order());
        Assert.Equal([12.5m, 13.5m, 14.5m], orders.Select(o => (decimal?)o.Fee + 1).ToList().Order());
        Assert.Equal([11.5m, 12.5m, 13.5m], orders.Select(o => (object)o.Fee).ToList().Cast<decimal>().Order());
        Assert.Equal([2], orders.Select(o => new { o.Id, Same = (decimal?)o.Fee == 12.5m }).ToList().Where(r => r.Same).Select(r => r.Id));
        Assert.Equal(["1:21.5", "2:", "3:"],
            orders.Select(o => new { o.Id, Fee = (decimal?)o.Customer!.Region!.Fee }).ToList().Select(r => $"{r.Id}:{Text(r.Fee)}").Order());
    }

    // All of these went wrong without a cast too.
    [Fact]
    public void A_value_after_a_Distinct()
    {
        using var db = fixture.CreateContext();

        Assert.Equal([null, 1.5m, 2.5m], db.Orders.Select(o => (decimal?)o.Customer!.Fee).Distinct().ToList().Order());
        Assert.Equal([null, 1.5m], db.Orders.Select(o => o.Customer!.MaybeFee).Distinct().ToList().Order());
        Assert.Equal([null, 1.5m], db.Orders.Select(o => new { o.Customer!.MaybeFee }).Distinct().ToList().Select(r => r.MaybeFee).Order());
        Assert.Equal([null, "c1"], db.Orders.Select(o => o.Customer!.Code).Distinct().ToList().Order());
        Assert.Equal([null, false, true], db.Orders.Select(o => (bool?)o.Customer!.Active).Distinct().ToList().Order());
        Assert.Equal([11.5m, 12.5m, 13.5m], db.Customers.SelectMany(c => c.Orders).Select(o => (decimal?)o.Fee).Distinct().ToList().Order());
        Assert.Equal([2, 3],
            db.Orders.Select(o => new { o.Id, Fee = (decimal?)o.Customer!.Fee }).Distinct().Where(r => r.Fee == 2.5m).ToList().Select(r => r.Id).Order());
    }

    [Fact]
    public void A_required_value_after_a_Distinct()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.CustomerId != null);

        Assert.Equal([1.5m, 2.5m], orders.Select(o => o.Customer!.Fee).Distinct().ToList().Order());
        Assert.Equal([1.5m, 2.5m], orders.Select(o => new { o.Customer!.Fee }).Distinct().ToList().Select(r => r.Fee).Order());
        Assert.Equal([1.5m, 2.5m], db.Customers.SelectMany(c => c.Orders).Select(o => o.Customer!.Fee).Distinct().ToList().Order());
        Assert.Equal([2.5m, 2.5m],
            orders.Select(o => new { o.Id, o.Customer!.Fee }).Distinct().Where(r => r.Fee == 2.5m).ToList().Select(r => r.Fee));
        Assert.Equal([1.5m, 2.5m, 2.5m],
            orders.Select(o => new { o.Id, o.Customer!.Fee }).Distinct().Select(r => new { Renamed = r.Fee }).ToList().Select(r => r.Renamed).Order());
        Assert.Equal([false, true], orders.Select(o => o.Customer!.Active).Distinct().ToList().Order());
        Assert.Equal([false], orders.Select(o => o.Customer!.Active).Distinct().Where(a => !a).ToList());
        Assert.Equal([Level.Low, Level.High], orders.Select(o => o.Customer!.Level).Distinct().ToList().Order());
        Assert.Equal([Day1, Day1.AddDays(1)], orders.Select(o => o.Customer!.Day).Distinct().ToList().Order());
        Assert.Equal(2, orders.Select(o => o.Customer!.Rank).Distinct().Max());

        // Order 4 has no customer.
        Assert.Throws<InvalidOperationException>(() => db.Orders.Select(o => o.Customer!.Fee).Distinct().ToList());
        Assert.Throws<InvalidOperationException>(() => db.Orders.Select(o => o.Customer!.Active).Distinct().ToList());
    }

    // The server doesn't know the order of what a converter of the user's stores.
    [Fact]
    public void The_largest_converted_value_after_a_Distinct_is_refused()
    {
        using var db = fixture.CreateContext();
        var fees = db.Orders.Where(o => o.CustomerId != null).Select(o => o.Customer!.Fee);

        Assert.Throws<NativeTranslationNotSupportedException>(() => fees.Distinct().Max());
        Assert.Throws<NativeTranslationNotSupportedException>(() => fees.Distinct().Sum());
    }

    [Fact]
    public void A_cast_value_in_a_set_operation()
    {
        using var db = fixture.CreateContext();
        var fees = db.Orders.Select(o => (decimal?)o.Customer!.Fee);

        Assert.Equal([null, 1.5m, 2.5m], fees.Union(db.Orders.Select(o => (decimal?)o.Customer!.Fee)).ToList().Order());
        Assert.Equal([null, null, 1.5m, 1.5m, 2.5m, 2.5m, 2.5m, 2.5m], fees.Concat(db.Orders.Select(o => (decimal?)o.Customer!.Fee)).ToList().Order());
    }

    // The reader takes the rows of every operand through one property, so they have to be stored alike.
    [Fact]
    public void A_set_operation_of_values_stored_differently_is_refused()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.CustomerId != null);
        var fees = orders.Select(o => o.Customer!.Fee);
        var plain = orders.Select(o => o.Customer!.Plain);
        var levels = orders.Select(o => o.Customer!.Level);

        Assert.Throws<NativeTranslationNotSupportedException>(() => plain.Concat(fees.Distinct()).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => fees.Distinct().Concat(plain).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => plain.Distinct().Union(fees.Distinct()).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => levels.Distinct().Concat(orders.Select(o => o.Customer!.PlainLevel)).ToList());

        Assert.Equal([1.5m, 1.5m, 2.5m, 2.5m, 2.5m], fees.Distinct().Concat(orders.Select(o => o.Customer!.Fee)).ToList().Order());
        Assert.Equal([1.5m, 2.5m], fees.Distinct().Union(orders.Select(o => o.Customer!.Fee).Distinct()).ToList().Order());
    }

    // An int that is stored as text, and orders 2 to 4 without a box: null, not 0.
    [Fact]
    public void A_cast_number_stored_as_text_of_a_missing_owned_object()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.OrderBy(o => o.Id);

        Assert.Equal([41, null, null, null], orders.Select(o => (int?)o.Box!.Rank));
        Assert.Equal([41L, null, null, null], orders.Select(o => o.Box != null ? (long?)o.Box.Rank : null));
        Assert.Equal([null, 41], db.Orders.Select(o => (int?)o.Box!.Rank).Distinct().ToList().Order());
        Assert.Equal([11, 12, 13, 14], orders.Select(o => (int?)o.Rank));
    }

    private static string Text(decimal? value)
        => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();
        public DbSet<Customer> Customers => Set<Customer>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Region>(b =>
            {
                b.Property(r => r.Id).ValueGeneratedNever();
                Convert(b.Property);
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.Property(c => c.Id).ValueGeneratedNever();
                Convert(b.Property);
                b.HasOne(c => c.Region).WithMany().HasForeignKey(c => c.RegionId);
                b.OwnsOne(c => c.Home, h => Convert(h.Property));
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                Convert(b.Property);
                b.HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId);
                b.OwnsOne(o => o.Box, h => Convert(h.Property));
            });
        }

        private static void Convert(Func<string, PropertyBuilder> property)
        {
            var cents = new ValueConverter<decimal, long>(v => (long)(v * 100), v => v / 100m);
            property(nameof(Values.Fee)).HasConversion(cents);
            property(nameof(Values.MaybeFee)).HasConversion(cents);
            property(nameof(Values.Active)).HasConversion(new BoolToStringConverter("N", "Y"));
            property(nameof(Values.Level)).HasConversion<string>();
            property(nameof(Values.Code)).HasConversion(new ValueConverter<string, string>(v => "x" + v, v => v.Substring(1)));
            property(nameof(Values.Day)).HasConversion(new ValueConverter<DateTime, long>(v => v.Ticks, v => new DateTime(v, DateTimeKind.Utc)));
            property(nameof(Values.Rank)).HasBsonRepresentation(BsonType.String);
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async System.Threading.Tasks.ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            await using var db = CreateContext();
            db.Add(Fill(new Region { Id = 1 }, 21));
            db.AddRange(
                Fill(new Customer { Id = 1, RegionId = 1, Home = Fill(new Box(), 31) }, 1),
                Fill(new Customer { Id = 2 }, 2),
                Fill(new Customer { Id = 3 }, 3));
            db.AddRange(
                Fill(new Order { Id = 1, CustomerId = 1, Box = Fill(new Box(), 41) }, 11),
                Fill(new Order { Id = 2, CustomerId = 2 }, 12),
                Fill(new Order { Id = 3, CustomerId = 2 }, 13),
                Fill(new Order { Id = 4 }, 14));
            await db.SaveChangesAsync();
        }

        private static T Fill<T>(T values, int number)
            where T : Values
        {
            var isFirst = number % 10 == 1;
            values.Fee = number + 0.5m;
            values.MaybeFee = isFirst ? number + 0.5m : null;
            values.Active = isFirst;
            values.Level = isFirst ? Level.High : Level.Low;
            values.Code = isFirst ? "c" + number : null;
            values.Day = Day1.AddDays(number - 1);
            values.Rank = number;
            values.Plain = values.Fee;
            values.PlainLevel = values.Level;
            return values;
        }

        public Context CreateContext()
            => new(new DbContextOptionsBuilder()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly)).Options);
    }
}
