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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A value that is selected as <see cref="object"/> has the type of the property, not that of what is stored: a <c>decimal</c> is not a
/// <c>Decimal128</c>, and an enum is not an <c>int</c> (#624).
/// </summary>
public class ValueAsObjectTests(ValueAsObjectTests.Fixture fixture) : IClassFixture<ValueAsObjectTests.Fixture>
{
    public enum Level
    {
        Low,
        High
    }

    public class Values
    {
        public decimal Decimal { get; set; }
        public float Float { get; set; }
        public short Short { get; set; }
        public byte Byte { get; set; }
        public uint UInt { get; set; }
        public char Char { get; set; }
        public Level Level { get; set; }
        public DateOnly DateOnly { get; set; }
        public TimeOnly TimeOnly { get; set; }
        public TimeSpan TimeSpan { get; set; }
        public DateTimeOffset Offset { get; set; }
        public int Int { get; set; }
        public long Long { get; set; } = 17;
        public double Double { get; set; } = 1.25;
        public bool Bool { get; set; } = true;
        public DateTime DateTime { get; set; }
        public DateTime Local { get; set; }
        public Guid Guid { get; set; }
        public string Text { get; set; } = "";

        public decimal? MaybeDecimal { get; set; }
        public float? MaybeFloat { get; set; }
        public short? MaybeShort { get; set; }
        public Level? MaybeLevel { get; set; }
        public DateOnly? MaybeDateOnly { get; set; }
        public TimeSpan? MaybeTimeSpan { get; set; }
        public DateTimeOffset? MaybeOffset { get; set; }
    }

    public class Order : Values
    {
        public int Id { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public Values? Box { get; set; }

        // Stored in cents, and as its name.
        public decimal Cents { get; set; } = 7.5m;
        public Level Named { get; set; } = Level.High;
        public Code Code { get; set; } = new() { Value = "code" };
        public int TextQty { get; set; } = 12;
        public byte[] Bytes { get; set; } = [1, 2];
        public int One { get; set; } = 1;
        public int Sixteen { get; set; } = 16;
        public long LongSixteen { get; set; } = 16;
        public decimal DecimalSixteen { get; set; } = 16;
        public ObjectId ObjectId { get; set; } = new("0102030405060708090a0b0c");
        public Decimal128 Decimal128 { get; set; } = new(3.5m);
    }

    public class Customer : Values
    {
        public int Id { get; set; }
        public List<Order> Orders { get; set; } = [];
    }

    public struct Code
    {
        public string Value;

        public static implicit operator string(Code code)
            => code.Value;
    }

    public class Cell
    {
        public int Id { get; set; }
        public object? Value { get; set; }
    }

    public record Pair(int Id, object? Value);

    public record KeyRecord(long Number, int Id);

    public static TheoryData<string> Properties
        => new(typeof(Values).GetProperties().Select(p => p.Name));

    // Order 1 has every value, a box and a customer. Order 2 has neither, and none of the optional values.
    [Theory]
    [MemberData(nameof(Properties))]
    public void A_property(string name)
        => AssertValues(o => o, name, hasOwner: true);

    [Theory]
    [MemberData(nameof(Properties))]
    public void A_property_of_an_owned_object(string name)
        => AssertValues(o => o.Box!, name, hasOwner: false);

    [Theory]
    [MemberData(nameof(Properties))]
    public void A_property_of_a_reference(string name)
        => AssertValues(o => o.Customer!, name, hasOwner: false);

    [Fact]
    public void A_cast_or_computed_value()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.OrderBy(o => o.Id);

        Assert.Equal([1, 1], orders.Select(o => (object)(int)o.Level));
        Assert.Equal([1, null], orders.Select(o => (object?)(int?)o.MaybeLevel));
        Assert.Equal([16L, 6L], orders.Select(o => (object)(long)o.Int));
        Assert.Equal([12.5m, 2.5m], orders.Select(o => (object)(o.Decimal + 1)));
        Assert.Equal([2.5m, null], orders.Select(o => (object?)(o.MaybeDecimal + 1)));
        Assert.Equal([11.5m, null], orders.Select(o => o.Box == null ? null : (object)o.Box.Decimal));
        Assert.Equal([11.5m, 0m], orders.Select(o => o.Id == 1 ? (object)o.Decimal : 0m));
        Assert.Equal([1.5m, 2m], orders.Select(o => (object)(o.MaybeDecimal ?? 2m)));
        Assert.Equal([1.5m, 2m], orders.Select(o => (object?)o.MaybeDecimal ?? 2m));
        Assert.Equal([1.5m, 1.5m], orders.Select(o => (object?)o.MaybeDecimal ?? o.Decimal));
        Assert.Equal([13m], db.Orders.GroupBy(o => o.Level).Select(g => (object)g.Sum(o => o.Decimal)));
        Assert.Equal([11.5m], db.Orders.GroupBy(o => o.Level).Select(g => new { V = (object)g.Max(o => o.Decimal) }).ToList().Select(r => r.V));
    }

    [Fact]
    public void A_property_of_a_type_of_the_driver_or_an_array()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);

        Assert.Equal([new ObjectId("0102030405060708090a0b0c")], orders.Select(o => (object)o.ObjectId));
        Assert.Equal([new Decimal128(3.5m)], orders.Select(o => (object)o.Decimal128));
        Assert.Equal([new byte[] { 1, 2 }], orders.Select(o => (object)o.Bytes));
        Assert.Equal([new byte[] { 1, 2 }], orders.Select(o => new { V = (object)o.Bytes }).ToList().Select(r => r.V));
    }

    [Fact]
    public void A_converted_property()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.OrderBy(o => o.Id);

        Assert.Equal([7.5m, 7.5m], orders.Select(o => (object)o.Cents));
        Assert.Equal([Level.High, Level.High], orders.Select(o => new { V = (object)o.Named }).ToList().Select(r => r.V));
        Assert.Equal([7.5m], db.Orders.GroupBy(o => o.Cents).Select(g => (object)g.Key));

        // A cast of the user's own gives the text, not the struct.
        Assert.Equal(["code", "code"], orders.Select(o => (object)(string)o.Code));
        Assert.Equal(["code", 16], db.Orders.Where(o => o.Id == 1).Select(o => new { V = (object)(string)o.Code })
            .Concat(db.Orders.Where(o => o.Id == 1).Select(o => new { V = (object)o.Int })).ToList().Select(r => r.V));
    }

    public static TheoryData<string, string> PropertiesOfDifferentTypes
    {
        get
        {
            string[] names = ["Int", "Text", "DateTime", "Guid", "Long", "Double", "Bool", "Local", "Decimal", "Float", "Short", "UInt", "Level", "TimeSpan", "MaybeDecimal", "MaybeLevel"];
            var data = new TheoryData<string, string>();
            foreach (var first in names)
            {
                foreach (var second in names.Where(n => n != first))
                {
                    data.Add(first, second);
                }
            }

            return data;
        }
    }

    // All rows of a set operation are read alike.
    [Theory]
    [MemberData(nameof(PropertiesOfDifferentTypes))]
    public void Values_of_different_types_in_a_set_operation(string first, string second)
    {
        using var db = fixture.CreateContext();
        var full = Fixture.Full(new Values());
        string[] expected = [Describe(typeof(Values).GetProperty(first)!.GetValue(full)), Describe(typeof(Values).GetProperty(second)!.GetValue(full))];
        var orders = db.Orders.Where(o => o.Id == 1);
        var failures = new List<string>();

        Check("Concat of values", () => orders.Select(Value(first)).Concat(orders.Select(Value(second))).ToList());
        Check("Concat of rows", () => orders.Select(Row(first)).Concat(orders.Select(Row(second))).ToList().Select(r => r.Value));
        // The server would take two equal numbers of different types for one.
        if (first != second && first is "Int" or "Long" or "Double" && second is "Int" or "Long" or "Double")
        {
            Assert.True(IsRefusal(Record.Exception(() => orders.Select(Row(first)).Union(orders.Select(Row(second))).ToList())!));
        }
        else if (expected[0] != expected[1])
        {
            Check("Union of rows", () => orders.Select(Row(first)).Union(orders.Select(Row(second))).ToList().Select(r => r.Value));
        }

        Check("Concat of Distinct", () => orders.Select(Row(first)).Distinct().Concat(orders.Select(Row(second)).Distinct()).ToList().Select(r => r.Value));
        Check("third operand", () => orders.Select(Row(first)).Concat(orders.Select(Row(first))).Concat(orders.Select(Row(second))).ToList()
            .Select(r => r.Value).Skip(1));
        Check("nested operand", () => orders.Select(Row(first)).Concat(orders.Select(Row(first)).Concat(orders.Select(Row(second)))).ToList()
            .Select(r => r.Value).Skip(1));
        Check("Select after", () => orders.Select(Row(first)).Concat(orders.Select(Row(second))).Select(r => new { W = r.Value }).ToList().Select(r => r.W));

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

        static Expression<Func<Order, object?>> Value(string name)
        {
            var order = Expression.Parameter(typeof(Order), "o");
            return Expression.Lambda<Func<Order, object?>>(Expression.Convert(Expression.Property(order, name), typeof(object)), order);
        }

        static Expression<Func<Order, Cell>> Row(string name)
        {
            var value = Value(name);
            return Expression.Lambda<Func<Order, Cell>>(
                Expression.MemberInit(
                    Expression.New(typeof(Cell)), Expression.Bind(typeof(Cell).GetProperty(nameof(Cell.Value))!, value.Body)), value.Parameters);
        }

        static bool IsStoredAsItself(string name)
            => name is "Int" or "Text" or "DateTime" or "Long" or "Double" or "Bool";

        static string Describe(object? value)
            => $"{value?.GetType().Name} {(value is DateTime d ? d.ToString("O") : value)}";

        void Check(string shape, Func<IEnumerable<object?>> query)
        {
            string actual;
            try
            {
                actual = string.Join(" | ", query().Select(Describe).Order(StringComparer.Ordinal));
            }
            catch (Exception e)
            {
                // Only what is stored tells the type of a row, so each type must be stored as itself.
                if (IsRefusal(e) && !(IsStoredAsItself(first) && IsStoredAsItself(second))
                    && (first == "Local" || second == "Local" || expected[0].Split(' ')[0] != expected[1].Split(' ')[0]))
                {
                    return;
                }

                actual = e.GetType().Name + ": " + e.Message.Split('\n')[0];
            }

            var wanted = string.Join(" | ", expected.Order(StringComparer.Ordinal));
            if (actual != wanted)
            {
                failures.Add($"{first},{second} {shape}: {wanted} expected, but {actual}");
            }
        }
    }

    [Fact]
    public void Other_values_in_a_set_operation()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);

        Assert.Equal([16, "none"], orders.Select(o => new { V = (object)o.Int }).Concat(orders.Select(o => new { V = (object)"none" })).ToList().Select(r => r.V));
        Assert.Equal([11.5m, null], orders.Select(o => new { V = (object?)o.Decimal }).Concat(orders.Select(o => new { V = (object?)null })).ToList().Select(r => r.V));
        Assert.Equal([1, 16], orders.Select(o => new { V = (object)(int)o.Level }).Concat(orders.Select(o => new { V = (object)o.Int })).ToList().Select(r => r.V));
        Assert.Equal([11.5m, 1.5m], orders.Select(o => new object[] { o.Decimal }).Concat(db.Orders.Where(o => o.Id == 2).Select(o => new object[] { o.Decimal }))
            .ToList().Select(r => r[0]));
        Assert.Equal([16, "text"], orders.Select(o => new Pair(o.Id, o.Int)).Concat(orders.Select(o => new Pair(o.Id, o.Text))).ToList().Select(r => r.Value));
        Assert.Equal([16, "text"], orders.Select(o => new { X = new { V = (object)o.Int } }).Concat(orders.Select(o => new { X = new { V = (object)o.Text } }))
            .ToList().Select(r => r.X.V));

        Assert.Equal([new ObjectId("0102030405060708090a0b0c"), "text"],
            orders.Select(o => new { V = (object)o.ObjectId }).Concat(orders.Select(o => new { V = (object)o.Text })).ToList().Select(r => r.V));
        Assert.Equal([new Decimal128(3.5m), "text"],
            orders.Select(o => new { V = (object)o.Decimal128 }).Concat(orders.Select(o => new { V = (object)o.Text })).ToList().Select(r => r.V));

        // One value of the rows has two types, and the other one.
        var rows = orders.Select(o => new { V = (object)o.Int, W = (object)o.Decimal }).Concat(orders.Select(o => new { V = (object)o.Text, W = (object)o.Decimal })).ToList();
        Assert.Equal([16, 11.5m, "text", 11.5m], rows.SelectMany(r => new[] { r.V, r.W }));

        AssertRefused(() => orders.Select(o => new { V = (object)o.Level }).Concat(orders.Select(o => new { V = (object)"none" })).ToList());
        AssertRefused(() => orders.Select(o => new { V = (object)(long)o.Int }).Concat(orders.Select(o => new { V = (object)o.Text })).ToList());
        AssertRefused(() => orders.Select(o => new { V = (object)o.Text }).Concat(orders.Select(o => new { V = (object)(long)o.Int })).ToList());
        AssertRefused(() => orders.Select(o => new { X = new { V = (object)o.Offset.DateTime } })
            .Concat(orders.Select(o => new { X = new { V = (object)o.Text } })).ToList());
        AssertRefused(() => orders.Select(o => new { X = new { V = (object)o.Text } })
            .Concat(orders.Select(o => new { X = new { V = (object)o.Local } })).ToList());
        AssertRefused(() => orders.GroupBy(o => o.Id).Select(g => new { V = (object)g.Select(o => (long)o.Int).Sum() })
            .Concat(orders.Select(o => new { V = (object)o.Text })).ToList());

        AssertRefused(() => orders.Select(o => new { V = (object)o.Text }).Concat(orders.Select(o => new { V = (object)o.Bytes })).ToList());

        // These tests register a serializer for Guid, without which reading one as an object throws.
        AssertRefused(() => orders.Select(o => new { V = (object)o.Guid }).Concat(orders.Select(o => new { V = (object)o.Text })).ToList());
        AssertRefused(() => orders.Select(o => new { V = (object)o.Text }).Concat(orders.Select(o => new { V = (object)o.Guid })).ToList());

        // The values of an array are read as the first operand's types.
        AssertRefused(() => orders.Select(o => new object[] { o.Int }).Concat(orders.Select(o => new object[] { o.Text })).ToList());
        AssertRefused(() => orders.Select(o => new object[] { o.Text }).Concat(orders.Select(o => new object[] { o.Int })).ToList());
        AssertRefused(() => orders.Select(o => new object[] { o.Level }).Concat(orders.Select(o => new object[] { o.Int })).ToList());
        AssertRefused(() => orders.Select(o => new Pair(o.Id, o.Level)).Concat(orders.Select(o => new Pair(o.Id, o.Int))).ToList());

        static void AssertRefused(Action query)
        {
            var exception = Record.Exception(query);
            Assert.True(exception is not null && IsRefusal(exception), exception?.ToString() ?? "no exception");
        }
    }

    // A number has the type that it has in C#, or the query is refused, in whatever order the operands are.
    [Theory]
    [InlineData("long property", true)]
    [InlineData("EF.Property", true)]
    [InlineData("long constant", true)]
    [InlineData("double constant", true)]
    [InlineData("int from long", true)]
    [InlineData("int from double", true)]
    [InlineData("int from enum", true)]
    [InlineData("double from float", true)]
    [InlineData("conditional", true)]
    [InlineData("group sum", true)]
    [InlineData("group average", true)]
    [InlineData("group count", true)]
    [InlineData("UTC date", true)]
    [InlineData("key long", true)]
    [InlineData("key int", true)]
    [InlineData("key int from enum", true)]
    [InlineData("member of key long", true)]
    [InlineData("key year", true)]
    [InlineData("key long sum", true)]
    [InlineData("year of key", true)]
    [InlineData("member of key record", true)]
    // A set operation takes no object that is calculated or captured.
    [InlineData("long sum", false)]
    [InlineData("double product", false)]
    [InlineData("captured long", false)]
    [InlineData("int sum", false)]
    [InlineData("long and int", false)]
    [InlineData("quotient", false)]
    [InlineData("quotient and int", false)]
    [InlineData("long from int and int", false)]
    // The server would give another type of number, or an instant.
    [InlineData("long from int", false)]
    [InlineData("double from int", false)]
    [InlineData("double from long", false)]
    [InlineData("conditional cast", false)]
    [InlineData("group long count", false)]
    [InlineData("group sum of casts", false)]
    [InlineData("key long from int", false)]
    [InlineData("key quotient", false)]
    [InlineData("member of key record from int", false)]
    [InlineData("value of nullable key from int", false)]
    [InlineData("paged long from int", false)]
    // A null of these throws, so they aren't read as what is stored.
    [InlineData("length", false)]
    [InlineData("key length", false)]
    [InlineData("group max length", false)]
    [InlineData("member of key long from int", false)]
    [InlineData("group first of casts", false)]
    [InlineData("group sum of distinct casts", false)]
    [InlineData("clock time", false)]
    [InlineData("local date", false)]
    public void A_computed_value_beside_another_type(string name, bool isAnswered)
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);
        var full = Fixture.Full(new Order { Id = 1 });
        var captured = 5L;
        var groups = orders.GroupBy(o => o.Id);
        (IQueryable<Cell> Query, object Expected) value = name switch
        {
            "long property" => (orders.Select(o => new Cell { Value = o.Long }), full.Long),
            "EF.Property" => (orders.Select(o => new Cell { Value = EF.Property<long>(o, "Long") }), full.Long),
            "long sum" => (orders.Select(o => new Cell { Value = (o.Long + 1) }), full.Long + 1),
            "double product" => (orders.Select(o => new Cell { Value = (o.Double * 2) }), full.Double * 2),
            "long constant" => (orders.Select(o => new Cell { Value = 3L }), 3L),
            "double constant" => (orders.Select(o => new Cell { Value = 1.5 }), 1.5),
            "captured long" => (orders.Select(o => new Cell { Value = captured }), captured),
            "int from long" => (orders.Select(o => new Cell { Value = (int)o.Long }), (int)full.Long),
            "int from double" => (orders.Select(o => new Cell { Value = (int)o.Double }), (int)full.Double),
            "int from enum" => (orders.Select(o => new Cell { Value = (int)o.Level }), (int)full.Level),
            "int sum" => (orders.Select(o => new Cell { Value = (o.Int + 1) }), full.Int + 1),
            "long and int" => (orders.Select(o => new Cell { Value = (o.Long + o.Int) }), full.Long + full.Int),
            "double from float" => (orders.Select(o => new Cell { Value = (double)o.Float }), (double)full.Float),
            "conditional" => (orders.Select(o => new Cell { Value = (o.Bool ? o.Long : 0L) }), full.Long),
            "group sum" => (groups.Select(g => new Cell { Value = g.Sum(o => o.Long) }), full.Long),
            "group average" => (groups.Select(g => new Cell { Value = g.Average(o => o.Int) }), (double)full.Int),
            "group count" => (groups.Select(g => new Cell { Value = g.Count() }), 1),
            "UTC date" => (orders.Select(o => new Cell { Value = o.DateTime }), full.DateTime),
            "long from int" => (orders.Select(o => new Cell { Value = (long)o.Int }), (long)full.Int),
            "double from int" => (orders.Select(o => new Cell { Value = (double)o.Int }), (double)full.Int),
            "double from long" => (orders.Select(o => new Cell { Value = (double)o.Long }), (double)full.Long),
            "quotient" => (orders.Select(o => new Cell { Value = (o.Int / 2) }), full.Int / 2),
            "quotient and int" => (orders.Select(o => new Cell { Value = (o.Int / 2 + 1) }), full.Int / 2 + 1),
            "long from int and int" => (orders.Select(o => new Cell { Value = ((long)o.Int + o.Short) }), (long)full.Int + full.Short),
            "conditional cast" => (orders.Select(o => new Cell { Value = (o.Bool ? (long)o.Int : 0L) }), (long)full.Int),
            "group long count" => (groups.Select(g => new Cell { Value = g.LongCount() }), 1L),
            "group sum of casts" => (groups.Select(g => new Cell { Value = g.Sum(o => (long)o.Int) }), (long)full.Int),
            "clock time" => (orders.Select(o => new Cell { Value = o.Offset.DateTime }), full.Offset.DateTime),
            "local date" => (orders.Select(o => new Cell { Value = o.Local }), full.Local),
            "key long" => (orders.GroupBy(o => o.Long).Select(g => new Cell { Value = g.Key }), full.Long),
            "key int" => (orders.GroupBy(o => o.Int).Select(g => new Cell { Value = g.Key }), full.Int),
            "key int from enum" => (orders.GroupBy(o => (int)o.Level).Select(g => new Cell { Value = g.Key }), (int)full.Level),
            "member of key long" => (orders.GroupBy(o => new { o.Long, o.Id }).Select(g => new Cell { Value = g.Key.Long }), full.Long),
            "key long from int" => (orders.GroupBy(o => (long)o.Int).Select(g => new Cell { Value = g.Key }), (long)full.Int),
            "key year" => (orders.GroupBy(o => o.DateTime.Year).Select(g => new Cell { Value = g.Key }), full.DateTime.Year),
            "key long sum" => (orders.GroupBy(o => o.Long + 1).Select(g => new Cell { Value = g.Key }), full.Long + 1),
            "year of key" => (orders.GroupBy(o => o.DateTime).Select(g => new Cell { Value = g.Key.Year }), full.DateTime.Year),
            "member of key record" => (orders.GroupBy(o => new KeyRecord(o.Long, o.Id)).Select(g => new Cell { Value = g.Key.Number }), full.Long),
            "member of key record from int" => (orders.GroupBy(o => new KeyRecord(o.Int, o.Id)).Select(g => new Cell { Value = g.Key.Number }), (long)full.Int),
            "value of nullable key from int" => (orders.GroupBy(o => (long?)o.Int).Select(g => new Cell { Value = g.Key!.Value }), (long)full.Int),
            "paged long from int" => (orders.Select(o => (long)o.Int).Take(1).Select(v => new Cell { Value = v }), (long)full.Int),
            "length" => (orders.Select(o => new Cell { Value = o.Text.Length }), full.Text.Length),
            "key length" => (orders.GroupBy(o => o.Text.Length).Select(g => new Cell { Value = g.Key }), full.Text.Length),
            "group max length" => (groups.Select(g => new Cell { Value = g.Max(o => o.Text.Length) }), full.Text.Length),
            "key quotient" => (orders.GroupBy(o => o.Int / 2).Select(g => new Cell { Value = g.Key }), full.Int / 2),
            "member of key long from int" => (orders.GroupBy(o => new { A = (long)o.Int, o.Id }).Select(g => new Cell { Value = g.Key.A }), (long)full.Int),
            "group first of casts" => (groups.Select(g => new Cell { Value = g.Select(o => (long)o.Int).First() }), (long)full.Int),
            "group sum of distinct casts" => (groups.Select(g => new Cell { Value = g.Select(o => (long)o.Int).Distinct().Sum() }), (long)full.Int),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        var text = orders.Select(o => new Cell { Value = (object)o.Text });

        Assert.Equal(value.Expected, Assert.Single(value.Query.ToList()).Value);
        AssertRows(text.Concat(value.Query));

        // The first operand's shaper has a value that isn't the row's, which isn't read back as an object.
        if (!name.Contains("constant") && !name.Contains("captured"))
        {
            AssertRows(value.Query.Concat(text));
            AssertRows(value.Query.Concat(value.Query).Concat(text));
            AssertRows(text.Concat(value.Query.Concat(value.Query)));
        }

        void AssertRows(IQueryable<Cell> query)
        {
            if (isAnswered)
            {
                Assert.Equal(new[] { value.Expected, "text" }.ToHashSet(), query.ToList().Select(r => r.Value!).ToHashSet());
            }
            else
            {
                var exception = Record.Exception(() => query.ToList());
                Assert.True(exception is not null && IsRefusal(exception), exception?.ToString() ?? "no exception");
            }
        }
    }

    [Fact]
    public void A_third_operand_of_another_type_than_two_that_are_stored_differently()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);
        var (stored, cast, text) = (orders.Select(o => new Cell { Value = o.Long }), orders.Select(o => new Cell { Value = (long)o.Int }), orders.Select(o => new Cell { Value = (object)o.Text }));

        Assert.Equal([17L, 16L], stored.Concat(cast).ToList().Select(r => r.Value));
        Assert.Equal([17L, 17L, "text"], stored.Concat(stored).Concat(text).ToList().Select(r => r.Value));
        Assert.True(IsRefusal(Record.Exception(() => stored.Concat(cast).Concat(text).ToList())!));
        Assert.True(IsRefusal(Record.Exception(() => text.Concat(stored.Concat(cast)).ToList())!));
    }

    // As objects, 16 and 16L aren't equal, nor are an enum and its number, but what is stored is. So what compares the rows is refused, also if no two are equal.
    [Fact]
    public void Values_of_two_types_that_are_stored_equal_are_not_compared()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);
        var (ints, longs, texts) = (orders.Select(o => new Cell { Value = o.Sixteen }), orders.Select(o => new Cell { Value = o.LongSixteen }),
            orders.Select(o => new Cell { Value = (object)o.Text }));
        var (decimals, levels, ones) = (orders.Select(o => new Cell { Value = o.DecimalSixteen }), orders.Select(o => new Cell { Value = o.Level }),
            orders.Select(o => new Cell { Value = o.One }));

        AssertValues([16, 16L], ints.Concat(longs));
        Assert.Equal(2, ints.Concat(longs).Count());
        AssertValues([16, "text"], ints.Concat(texts).Distinct());
        AssertValues([16, "text"], ints.Union(texts));
        AssertValues([16], ints.Except(texts));
        AssertValues([], ints.Intersect(texts));
        AssertValues([16], ints.Union(ints));
        AssertValues([16], ints.Intersect(ints));
        AssertValues([], decimals.Except(decimals));

        AssertRefused(ints.Union(longs));
        AssertRefused(ints.Concat(longs).Distinct());
        AssertRefused(ints.Concat(texts).Union(longs));
        AssertRefused(texts.Union(ints.Concat(longs)));
        AssertRefused(ints.Concat(longs).Union(texts));
        AssertRefused(ints.Concat(longs).Except(texts));
        AssertRefused(ints.Except(longs));
        AssertRefused(ints.Intersect(decimals));
        AssertRefused(decimals.Except(ints));
        AssertRefused(levels.Except(ones));
        AssertRefused(ones.Intersect(levels));
        AssertRefused(orders.Select(o => new { X = new { V = (object)o.Sixteen } }).Union(orders.Select(o => new { X = new { V = (object)o.LongSixteen } })));
        AssertRefused(orders.Select(o => (object)o.Sixteen).Union(orders.Select(o => (object)o.LongSixteen)));
        AssertRefused(db.Orders.Select(o => new Cell { Value = o.Id == 1 ? (object)o.Sixteen : o.LongSixteen }).Distinct());
        AssertRefused(db.Orders.GroupBy(o => o.Id == 1 ? (object)o.Sixteen : o.LongSixteen).Select(g => g.Count()));
        Assert.Equal([1, 1], db.Orders.GroupBy(o => o.Id == 1 ? (object)o.Sixteen : o.Text).Select(g => g.Count()));

        // A nested object of a group's result.
        var nested = orders.GroupBy(o => o.Sixteen).Select(g => new { X = new { V = (object)g.Key } });
        Assert.Equal([16, 1], nested.Concat(orders.GroupBy(o => o.One).Select(g => new { X = new { V = (object)g.Key } })).ToList().Select(r => r.X.V));
        AssertRefused(nested.Concat(orders.GroupBy(o => o.LongSixteen).Select(g => new { X = new { V = (object)g.Key } })));
        AssertRefused(nested.Union(orders.GroupBy(o => o.LongSixteen).Select(g => new { X = new { V = (object)g.Key } })));
        AssertRefused(orders.GroupBy(o => o.Id).Select(g => new { X = new { V = g.Count() > 1 ? (object)g.Count() : g.Sum(o => o.Long) } }).Distinct());

        // A null doesn't tell the type of the other operand's value.
        AssertRefused(orders.GroupBy(o => o.Id).Select(g => new { X = new { V = (object?)null } })
            .Concat(orders.GroupBy(o => o.Level).Select(g => new { X = new { V = (object?)g.Key } })));

        // Beside a text these would throw, but not beside a number.
        AssertRefused(orders.Select(o => new Cell { Value = o.Text.Length }).Concat(longs));
        AssertRefused(levels.Concat(orders.GroupBy(o => o.Text.Length).Select(g => new Cell { Value = g.Key })));

        // Nothing reads or compares the values.
        Assert.Equal(2, levels.Concat(ints).Count());
        Assert.True(levels.Concat(ints).Any());
        Assert.Equal(2, decimals.Concat(texts).Count());
        AssertRefused(levels.Concat(ints));

        static void AssertValues(object[] expected, IQueryable<Cell> query)
        {
            var values = query.ToList().Select(r => r.Value!).ToList();
            Assert.Equal(expected.Length, values.Count);
            Assert.Equal(expected.ToHashSet(), values.ToHashSet());
        }

        static void AssertRefused<T>(IQueryable<T> query)
        {
            var exception = Record.Exception(() => query.ToList());
            Assert.True(exception is not null && IsRefusal(exception), exception?.ToString() ?? "no exception");
        }
    }

    [Fact]
    public void A_conditional_value_of_two_types()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.OrderBy(o => o.Id);

        Assert.Equal([16, "second"], orders.Select(o => o.Id == 1 ? (object)o.Int : "second"));
        Assert.Equal(["text", 6], orders.Select(o => o.Id == 1 ? (object)o.Text : o.Int));
        Assert.Equal([16L, 6], orders.Select(o => o.Id == 1 ? (object)o.LongSixteen : o.Int));
        Assert.Equal([Level.High, null], orders.Select(o => o.Id == 1 ? (object?)o.Level : null));
        Assert.Equal([11.5m, 0m], orders.Select(o => new { V = o.Id == 1 ? (object)o.Decimal : 0m }).ToList().Select(r => r.V));

        AssertRefused(orders.Select(o => o.Id == 1 ? (object)o.Level : o.Text));
        AssertRefused(orders.Select(o => o.Id == 1 ? (object)o.Text : o.Decimal));
        AssertRefused(orders.Select(o => new { V = o.Id == 1 ? (object)o.Decimal : o.Text }));
        AssertRefused(orders.Select(o => o.Id == 1 ? (object)o.Guid : o.Text));
        AssertRefused(orders.Select(o => o.Id == 1 ? (object)o.Local : o.Text));
        AssertRefused(orders.Select(o => o.Id == 1 ? (object)(long)o.Int : o.Text));
        AssertRefused(orders.Select(o => o.Id == 1 ? (object)Math.Abs((long)o.Int) : o.Text));

        // The type of a captured object isn't known.
        object captured = 2.5m;
        AssertRefused(orders.Select(o => o.Id == 1 ? (object)o.Int : captured));

        // Of a group.
        Assert.Equal(["small", 16], db.Orders.GroupBy(o => o.Int).OrderBy(g => g.Key).Select(g => new { V = g.Key > 10 ? (object)g.Key : "small" }).ToList().Select(r => r.V));
        AssertRefused(db.Orders.GroupBy(o => (long)o.Int).Select(g => new { V = g.Key > 10 ? (object)g.Key : "small" }));
        Assert.Equal([17L], db.Orders.Where(o => o.Id == 1).GroupBy(o => o.Id)
            .Select(g => new { X = new { V = g.Count() > 1 ? (object)g.Count() : g.Sum(o => o.Long) } }).ToList().Select(r => r.X.V));
        Assert.Equal(["one"], db.Orders.Where(o => o.Id == 1).GroupBy(o => o.Id)
            .Select(g => new { X = new { V = g.Count() > 1 ? (object)g.Count() : "one" } }).ToList().Select(r => r.X.V));
        AssertRefused(db.Orders.GroupBy(o => o.Id).Select(g => new { X = new { V = g.Count() > 1 ? (object)g.Count() : g.Sum(o => o.Decimal) } }));
        AssertRefused(orders.Select(o => (object?)o.MaybeDecimal ?? o.Text));
        AssertRefused(orders.Select(o => (object?)o.MaybeLevel ?? o.Int));
        AssertRefused(orders.Select(o => new { V = o.Id == 1 ? (object)o.Level : o.Text }).Concat(orders.Select(o => new { V = o.Id == 1 ? (object)o.Level : o.Text })));

        // Instead:
        Assert.Equal([Level.High, "second"], orders.Select(o => new { A = o.Id == 1 ? (Level?)o.Level : null, B = o.Id == 1 ? null : "second" })
            .ToList().Select(r => (object?)r.A ?? r.B));

        static void AssertRefused<T>(IQueryable<T> query)
        {
            var exception = Record.Exception(() => query.ToList());
            Assert.True(exception is not null && IsRefusal(exception), exception?.ToString() ?? "no exception");
        }
    }

    // `g.Key` is what the key selector casts to object (#643).
    [Fact]
    public void A_key_that_is_an_object()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);

        Assert.Equal([12.5m], orders.GroupBy(o => (object)(o.Decimal + 1)).Select(g => g.Key));
        Assert.Equal([16L], orders.GroupBy(o => (object)(long)o.Int).Select(g => g.Key));
        Assert.Equal([(short)3], orders.GroupBy(o => (object?)(o.MaybeShort ?? o.Short)).Select(g => g.Key));
        Assert.Equal([11.5m], orders.GroupBy(o => (object)o.Decimal, (key, g) => new { key, N = g.Count() }).ToList().Select(r => r.key));
        Assert.Equal([11.5m], orders.GroupBy(o => (object)o.Decimal).Select(g => new { g.Key, N = g.Count() }).Where(r => r.N == 1).ToList().Select(r => r.Key));
        Assert.Equal([11.5m], orders.GroupBy(o => (object)o.Decimal).Select(g => new { g.Key }).Distinct().ToList().Select(r => r.Key));
        Assert.Equal([11.5m], orders.GroupBy(o => new { A = (object)o.Decimal, o.Id }).Select(g => new { g.Key, N = g.Count() }).ToList().Select(r => r.Key.A));
        Assert.Equal([11.5m], orders.GroupBy(o => new { A = (object)o.Decimal, o.Id }).Select(g => g.Key).ToList().Select(k => k.A));
        var decimals = orders.GroupBy(o => (object)o.Decimal).Select(g => new { g.Key });
        Assert.Equal([11.5m, 11.5m], decimals.Concat(orders.GroupBy(o => (object)o.Decimal).Select(g => new { g.Key })).ToList().Select(r => r.Key));
        Assert.Equal([16, "text"], orders.GroupBy(o => (object)o.Int).Select(g => new { g.Key })
            .Concat(orders.GroupBy(o => (object)o.Text).Select(g => new { g.Key })).ToList().Select(r => r.Key));
        AssertRefused(decimals.Concat(orders.GroupBy(o => (object)o.Level).Select(g => new { g.Key })));
        AssertRefused(orders.GroupBy(o => (object)o.Sixteen).Select(g => new { g.Key }).Union(orders.GroupBy(o => (object)o.LongSixteen).Select(g => new { g.Key })));
        Assert.Equal([16L], orders.GroupBy(o => o.Int).Select(g => new { X = new { V = (object)(long)g.Key } }).ToList().Select(r => r.X.V));
        Assert.Equal([1], orders.GroupBy(o => o.Level).Select(g => new { X = new { V = (object)(int)g.Key } }).ToList().Select(r => r.X.V));
        Assert.Equal(["text", 16], db.Orders.GroupBy(o => o.Id == 1 ? (object)o.Int : o.Text).Select(g => g.Key).ToList().OrderBy(v => v is int));
        AssertRefused(db.Orders.GroupBy(o => (object)o.Cents).Select(g => g.Key));
        AssertRefused(db.Orders.GroupBy(o => (object)o.Named).Select(g => g.Key));
        AssertRefused(db.Orders.GroupBy(o => o.Id == 1 ? (object)o.Level : o.Text).Select(g => g.Key));
        AssertRefused(db.Orders.GroupBy(o => o.Id == 1 ? (object)o.Level : o.Text).Select(g => new { g.Key, N = g.Count() }));

        static void AssertRefused<T>(IQueryable<T> query)
        {
            var exception = Record.Exception(() => query.ToList());
            Assert.True(exception is not null && IsRefusal(exception), exception?.ToString() ?? "no exception");
        }
    }

    // The rows of the Distinct don't tell what was cast to object (#679).
    [Fact]
    public void A_key_that_is_an_object_of_distinct_rows()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);

        Assert.Equal([Level.High], orders.Select(o => new { V = (object)o.Level }).Distinct().GroupBy(r => r.V).Select(g => new { g.Key, N = g.Count() }).ToList().Select(r => r.Key));
        Assert.Equal([11.5m], orders.Select(o => new { V = (object)o.Decimal }).Distinct().GroupBy(r => r.V).Select(g => g.Key));
        Assert.Equal([16L], orders.Select(o => new { V = (object)(long)o.Int }).Distinct().GroupBy(r => r.V).Select(g => g.Key));
        Assert.Equal([Level.High], orders.Select(o => new { o.Level }).Distinct().GroupBy(r => (object)r.Level).Select(g => g.Key));
        Assert.Equal(["text"], orders.Select(o => new { V = (object)o.Text }).Distinct().GroupBy(r => r.V).Select(g => g.Key));
        var rows = orders.Select(o => new { V = (object)o.Level, o.Id }).Distinct().GroupBy(r => new { r.V, r.Id });
        Assert.Equal([Level.High], rows.Select(g => new { g.Key.V, N = g.Count() }).ToList().Select(r => r.V));
        Assert.Equal([Level.High], rows.Select(g => new { g.Key, N = g.Count() }).ToList().Select(r => r.Key.V));
        Assert.Equal([Level.High], rows.Select(g => g.Key).ToList().Select(k => k.V));
    }

    // To unbox a null throws, and gave 0 (#680).
    [Fact]
    public void A_key_that_is_an_object_is_cast_back()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);

        Assert.Equal([16], orders.GroupBy(o => (object)o.Int).Select(g => new { V = (int)g.Key }).ToList().Select(r => r.V));
        Assert.Equal([Level.High], orders.GroupBy(o => (object)o.Level).Select(g => (Level)g.Key));
        Assert.Equal([11.5m], orders.GroupBy(o => (object)o.Decimal).Select(g => new { V = (decimal)g.Key }).ToList().Select(r => r.V));

        var nulls = orders.GroupBy(o => o.Id == 1 ? null : (object?)o.Int);
        Assert.Equal([null], nulls.Select(g => new { V = (int?)g.Key }).ToList().Select(r => r.V));
        Assert.Throws<InvalidOperationException>(() => nulls.Select(g => new { V = (int)g.Key! }).ToList());
        Assert.Throws<InvalidOperationException>(() => nulls.Select(g => (int)g.Key!).ToList());
        Assert.Throws<InvalidOperationException>(() => nulls.Select(g => new { P = new { V = (int)g.Key! } }).ToList());
    }

    // Never what is stored: 750 cents, the name of the enum, or "12".
    [Fact]
    public void A_key_that_is_an_object_and_stored_in_another_form_is_cast_back_or_refused()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);

        var texts = orders.GroupBy(o => (object)o.TextQty);
        Assert.Equal([12], texts.Select(g => new { V = (int)g.Key }).ToList().Select(r => r.V));
        Assert.Equal([12], texts.Select(g => (int)g.Key));
        Assert.Equal([12], texts.Select(g => new { P = new { V = (int)g.Key } }).ToList().Select(r => r.P.V));

        var cents = orders.GroupBy(o => (object)o.Cents);
        AssertRefused(() => cents.Select(g => new { V = (decimal)g.Key }).ToList());
        AssertRefused(() => cents.Select(g => (decimal)g.Key).ToList());
        AssertRefused(() => cents.Select(g => new { P = new { V = (decimal)g.Key } }).ToList());
        AssertRefused(() => cents.Select(g => new { V = (int)g.Key }).ToList());
        AssertRefused(() => cents.Select(g => new { P = new { V = (int)g.Key } }).ToList());
        AssertRefused(() => cents.Select(g => new { V = (long)g.Key }).ToList());

        var names = orders.GroupBy(o => (object)o.Named);
        AssertRefused(() => names.Select(g => new { V = (Level)g.Key }).ToList());
        AssertRefused(() => names.Select(g => (Level)g.Key).ToList());
        AssertRefused(() => names.Select(g => new { P = new { V = (Level)g.Key } }).ToList());

        AssertRefused(() => orders.Select(o => new { A = (object)o.Cents }).Distinct().GroupBy(r => r.A).Select(g => new { V = (long)g.Key }).ToList());
        AssertRefused(() => orders.GroupBy(o => new { A = (object)o.Cents, o.Id }).Select(g => new { V = (long)g.Key.A }).ToList());

        static void AssertRefused(Action query)
        {
            var exception = Record.Exception(query);
            Assert.True(exception is not null && IsRefusal(exception), exception?.ToString() ?? "no exception");
        }
    }

    [Fact]
    public void A_cast_member_of_a_joined_document_in_a_nested_object()
    {
        using var db = fixture.CreateContext();

        var row = db.Orders.Where(o => o.Id == 1)
            .Select(o => new { P = new { A = (long)o.Customer!.Int, B = (object)(long)o.Customer.Int, C = (object)(int)o.Customer.Level, D = (object)o.Customer.Level } })
            .Single();

        Assert.Equal([16L, 16L, 1, Level.High], new[] { row.P.A, row.P.B, row.P.C, row.P.D });
    }

    // What to write instead of the set operations that are refused.
    [Fact]
    public void A_nullable_member_for_each_type_in_a_set_operation()
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.Where(o => o.Id == 1);

        AssertBoth(
            orders.Select(o => new { A = (Level?)o.Level, B = (int?)null }), orders.Select(o => new { A = (Level?)null, B = (int?)o.Int }),
            r => (object?)r.A ?? r.B, Level.High, 16);
        AssertBoth(
            orders.Select(o => new { A = (decimal?)o.Decimal, B = (string?)null }), orders.Select(o => new { A = (decimal?)null, B = (string?)o.Text }),
            r => (object?)r.A ?? r.B, 11.5m, "text");
        AssertBoth(
            orders.Select(o => new { A = (long?)o.Int, B = (string?)null }), orders.Select(o => new { A = (long?)null, B = (string?)o.Text }),
            r => (object?)r.A ?? r.B, 16L, "text");
        AssertBoth(
            orders.Select(o => new { A = (int?)o.Sixteen, B = (long?)null }), orders.Select(o => new { A = (int?)null, B = (long?)o.LongSixteen }),
            r => (object?)r.A ?? r.B, 16, 16L);
        Assert.Equal([16L], orders.Select(o => (long)o.Sixteen).Union(orders.Select(o => o.LongSixteen)));
        Assert.Equal([Level.High], orders.Select(o => new { A = (Level?)o.Level, B = (int?)null }).Except(orders.Select(o => new { A = (Level?)null, B = (int?)o.One }))
            .ToList().Select(r => r.A));

        static void AssertBoth<T>(IQueryable<T> first, IQueryable<T> second, Func<T, object?> value, object value1, object value2)
        {
            Assert.Equal([value1, value2], first.Concat(second).ToList().Select(value));
            Assert.Equal([value2, value1], second.Concat(first).ToList().Select(value));
            Assert.Equal(new[] { value1, value2 }.ToHashSet(), first.Union(second).ToList().Select(r => value(r)!).ToHashSet());
            Assert.Equal(new[] { value1, value2 }.ToHashSet(), second.Union(first).ToList().Select(r => value(r)!).ToHashSet());
        }
    }

    private static bool IsRefusal(Exception exception)
        => exception is InvalidOperationException && exception.Message.Contains("could not be translated");

    private void AssertValues(Expression<Func<Order, Values>> owner, string name, bool hasOwner)
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders.OrderBy(o => o.Id);
        var property = typeof(Values).GetProperty(name)!;
        var value = Expression.Lambda<Func<Order, object?>>(
            Expression.Convert(Expression.Property(owner.Body, property), typeof(object)), owner.Parameters);
        object? first = property.GetValue(Fixture.Full(new Values()));
        object? second = hasOwner ? property.GetValue(Fixture.Required(new Values())) : null;
        object?[] expected = [first, second];
        var failures = new List<string>();

        Check("value", () => orders.Select(value).ToList());
        Check("class", () => orders.Select(Row((id, v) => new Cell { Id = id, Value = v })).ToList().Select(r => r.Value));
        Check("record", () => orders.Select(Row((id, v) => new Pair(id, v))).ToList().Select(r => r.Value));
        Check("anonymous type", () => orders.Select(Row((id, v) => new { Id = id, V = v })).ToList().Select(r => r.V));
        Check("nested", () => orders.Select(Row((id, v) => new { Id = id, X = new { V = v } })).ToList().Select(r => r.X.V));
        if (hasOwner)
        {
            Check("array", () => orders.Select(Row((id, v) => new object?[] { id, v })).ToList().Select(r => r[1]));
        }

        Check("beside the entity", () => orders.Select(Beside((o, v) => new { o, V = v })).ToList().Select(r => r.V));
        Check("Take", () => orders.Take(2).Select(Row((id, v) => new { Id = id, V = v })).ToList().Select(r => r.V));
        Check("Take after", () => orders.Select(Row((id, v) => new { Id = id, V = v })).Take(2).ToList().Select(r => r.V));
        Check("Where after", () => orders.Select(Row((id, v) => new { Id = id, V = v })).Where(r => r.Id > 0).ToList().Select(r => r.V));
        Check("Select after", () => orders.Select(Row((id, v) => new { Id = id, V = v })).Select(r => new { W = r.V }).ToList().Select(r => r.W));
        Check("Distinct", () => db.Orders.Select(Row((id, v) => new { Id = id, V = v })).Distinct().ToList().OrderBy(r => r.Id).Select(r => r.V));
        Check("Distinct value", () => db.Orders.Select(value).Distinct().ToList(), distinct: true);
        Check("Concat", () => db.Orders.Where(o => o.Id == 1).Select(Row((id, v) => new { Id = id, V = v }))
            .Concat(db.Orders.Where(o => o.Id == 2).Select(Row((id, v) => new { Id = id, V = v }))).ToList().OrderBy(r => r.Id).Select(r => r.V));
        Check("First", () => [orders.Select(value).First(), orders.Where(o => o.Id == 2).Select(value).Single()]);
        CheckKey();

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

        Expression<Func<Order, T>> Row<T>(Expression<Func<int, object?, T>> result)
            => Expression.Lambda<Func<Order, T>>(
                new Replacer(new()
                {
                    [result.Parameters[0]] = Expression.Property(owner.Parameters[0], nameof(Order.Id)),
                    [result.Parameters[1]] = value.Body
                }).Visit(result.Body)!, owner.Parameters);

        Expression<Func<Order, T>> Beside<T>(Expression<Func<Order, object?, T>> result)
            => Expression.Lambda<Func<Order, T>>(
                new Replacer(new() { [result.Parameters[0]] = owner.Parameters[0], [result.Parameters[1]] = value.Body })
                    .Visit(result.Body)!, owner.Parameters);

        void CheckKey()
            => typeof(ValueAsObjectTests).GetMethod(nameof(KeysAsObject), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                .MakeGenericMethod(Nullable(property.PropertyType))
                .Invoke(null, [db, Expression.Convert(Expression.Property(owner.Body, property), Nullable(property.PropertyType)), owner.Parameters[0],
                    (Action<string, Func<IEnumerable<object?>>>)((shape, query) => Check(shape, query, distinct: true))]);

        void Check(string shape, Func<IEnumerable<object?>> query, bool distinct = false)
        {
            string actual;
            try
            {
                actual = Describe(query());
            }
            catch (Exception e)
            {
                actual = e.GetType().Name + ": " + e.Message.Split('\n')[0];
            }

            if (actual != Describe(expected))
            {
                failures.Add($"{shape}: {Describe(expected)} expected, but {actual}");
            }

            string Describe(IEnumerable<object?> values)
            {
                var texts = values.Select(v => v is null ? "null" : $"{v.GetType().Name} {(v is DateTime d ? d.ToString("O") : v)}");
                return string.Join(" | ", distinct ? texts.Distinct().Order(StringComparer.Ordinal) : texts);
            }
        }
    }

    private static Type Nullable(Type type)
        => type.IsValueType && System.Nullable.GetUnderlyingType(type) is null ? typeof(Nullable<>).MakeGenericType(type) : type;

    private static void KeysAsObject<T>(Context db, Expression key, ParameterExpression order, Action<string, Func<IEnumerable<object?>>> check)
    {
        var groups = db.Orders.GroupBy(Expression.Lambda<Func<Order, T>>(key, order));
        check("g.Key", () => groups.Select(g => (object?)g.Key).ToList());
        check("g.Key member", () => groups.Select(g => new { V = (object?)g.Key, N = g.Count() }).ToList().Select(r => r.V));

        // The cast is in the key, which `g.Key` doesn't tell (#643).
        var boxed = Expression.Convert(key, typeof(object));
        var boxedGroups = db.Orders.GroupBy(Expression.Lambda<Func<Order, object?>>(boxed, order));
        check("object as key", () => boxedGroups.Select(g => g.Key).ToList());
        check("object as key, member", () => boxedGroups.Select(g => new { V = g.Key, N = g.Count() }).ToList().Select(r => r.V));
        check("object as key, nested", () => boxedGroups.Select(g => new { X = new { V = g.Key } }).ToList().Select(r => r.X.V));
        var cells = db.Orders.GroupBy(Expression.Lambda<Func<Order, Cell>>(
            Expression.MemberInit(
                Expression.New(typeof(Cell)), Expression.Bind(typeof(Cell).GetProperty(nameof(Cell.Id))!, Expression.Property(order, nameof(Order.Id))),
                Expression.Bind(typeof(Cell).GetProperty(nameof(Cell.Value))!, boxed)), order));
        check("object in the key", () => cells.Select(g => new { V = g.Key.Value, N = g.Count() }).ToList().Select(r => r.V));
        check("object in the key, bare", () => cells.Select(g => g.Key.Value).ToList());
        check("whole key with an object", () => cells.Select(g => new { g.Key, N = g.Count() }).ToList().Select(r => r.Key.Value));
        check("cast after Distinct", () => db.Orders.Select(Expression.Lambda<Func<Order, T>>(key, order)).Distinct().Select(v => (object?)v).ToList());
    }

    private class Replacer(Dictionary<Expression, Expression> replacements) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
            => node is not null && replacements.TryGetValue(node, out var replacement) ? replacement : base.Visit(node);
    }

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(b =>
            {
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.Local).HasDateTimeKind(DateTimeKind.Local);
            });
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.Property(o => o.Local).HasDateTimeKind(DateTimeKind.Local);
                b.Property(o => o.Cents).HasConversion(v => (long)(v * 100), v => v / 100m);
                b.Property(o => o.Named).HasConversion<string>();
                b.Property(o => o.TextQty).HasConversion<string>();
                b.Property(o => o.Code).HasConversion(c => c.Value, v => new Code { Value = v });
                b.HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId);
                b.OwnsOne(o => o.Box, x => x.Property(v => v.Local).HasDateTimeKind(DateTimeKind.Local));
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async System.Threading.Tasks.ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            await using var db = CreateContext();
            db.Add(Full(new Customer { Id = 1 }));
            db.Add(Full(new Order { Id = 1, CustomerId = 1, Box = Full(new Values()) }));
            db.Add(Required(new Order { Id = 2 }));
            await db.SaveChangesAsync();
        }

        internal static T Required<T>(T values)
            where T : Values
        {
            values.Decimal = 1.5m;
            values.Float = 2.5f;
            values.Short = 3;
            values.Byte = 4;
            values.UInt = 5;
            values.Char = 'c';
            values.Level = Level.High;
            values.DateOnly = new DateOnly(2020, 1, 2);
            values.TimeOnly = new TimeOnly(3, 4, 5);
            values.TimeSpan = new TimeSpan(6, 7, 8);
            values.Offset = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(2));
            values.Int = 6;
            values.DateTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            values.Local = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).ToLocalTime();
            values.Guid = new Guid("01020304-0506-0708-090a-0b0c0d0e0f10");
            values.Text = "text";
            return values;
        }

        internal static T Full<T>(T values)
            where T : Values
        {
            Required(values);
            values.Decimal = 11.5m;
            values.Int = 16;
            values.MaybeDecimal = 1.5m;
            values.MaybeFloat = 2.5f;
            values.MaybeShort = 3;
            values.MaybeLevel = Level.High;
            values.MaybeDateOnly = new DateOnly(2020, 1, 2);
            values.MaybeTimeSpan = new TimeSpan(6, 7, 8);
            values.MaybeOffset = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(2));
            return values;
        }

        public Context CreateContext()
            => new(new DbContextOptionsBuilder()
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName).Options);
    }
}
