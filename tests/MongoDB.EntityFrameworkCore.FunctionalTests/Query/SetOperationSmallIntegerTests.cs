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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// #280: set operations over small and unsigned integers and enums that the two sides store as different types of number, and what follows them. Every query is
/// compared with LINQ to objects.
/// </summary>
[XUnitCollection(nameof(SetOperationSmallIntegerTests))]
public class SetOperationSmallIntegerTests(SetOperationSmallIntegerTests.Fixture fixture)
    : IClassFixture<SetOperationSmallIntegerTests.Fixture>
{
    public enum Level { None, Low, Medium, High, Top }

    public enum ByteLevel : byte { None, Low, Medium, High, Top }

    public enum LongLevel : long { None, Low, Medium, High, Huge = 5_000_000_000 }

    public enum UIntLevel : uint { None, Low, Medium, High, Huge = 4_000_000_000 }

    public class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Plain { get; set; }
        public int IntAsLong { get; set; }
        public short Short { get; set; }
        public short ShortAsLong { get; set; }
        public short? MaybeShort { get; set; }
        public short? MaybeShortAsLong { get; set; }
        public byte Byte { get; set; }
        public byte ByteAsDouble { get; set; }
        public sbyte SByte { get; set; }
        public sbyte SByteAsLong { get; set; }
        public ushort UShort { get; set; }
        public ushort UShortAsDouble { get; set; }
        public uint UInt { get; set; }
        public uint UIntAsDouble { get; set; }
        public uint? MaybeUInt { get; set; }
        public uint? MaybeUIntAsLong { get; set; }
        public ulong ULong { get; set; }
        public ulong ULongAsDecimal { get; set; }
        public Level Level { get; set; }
        public Level LevelAsLong { get; set; }
        public Level LevelAsDouble { get; set; }
        public Level LevelAsText { get; set; }
        public Level? MaybeLevel { get; set; }
        public Level? MaybeLevelAsLong { get; set; }
        public ByteLevel ByteLevel { get; set; }
        public ByteLevel ByteLevelAsLong { get; set; }
        public LongLevel LongLevel { get; set; }
        public LongLevel LongLevelAsInt { get; set; }
        public UIntLevel UIntLevel { get; set; }
        public UIntLevel UIntLevelAsLong { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public short ShortAsLong { get; set; }
        public Level LevelAsLong { get; set; }
    }

    // Some values are in both sides and some in one, and some don't fit the type that the first side stores.
    private static List<Item> Items()
        => Enumerable.Range(1, 4).Select(i => new Item
        {
            Id = i, Name = "n" + i % 2, Plain = i, IntAsLong = i + 1,
            Short = (short)(i == 4 ? -3 : i), ShortAsLong = i == 1 ? short.MaxValue : (short)(i + 1),
            MaybeShort = i == 2 ? null : (short)i, MaybeShortAsLong = i == 3 ? null : (short)(i + 1),
            Byte = (byte)i, ByteAsDouble = i == 4 ? byte.MaxValue : (byte)(i + 1),
            SByte = (sbyte)i, SByteAsLong = i == 4 ? sbyte.MinValue : (sbyte)(i + 1),
            UShort = (ushort)i, UShortAsDouble = i == 4 ? ushort.MaxValue : (ushort)(i + 1),
            UInt = (uint)i, UIntAsDouble = i == 4 ? uint.MaxValue : (uint)(i + 1),
            MaybeUInt = i == 2 ? null : (uint)i, MaybeUIntAsLong = i == 3 ? null : i == 4 ? uint.MaxValue : (uint)(i + 1),
            ULong = (ulong)i, ULongAsDecimal = (ulong)i,
            Level = (Level)i, LevelAsLong = i == 4 ? (Level)7 : (Level)(i + 1), LevelAsDouble = (Level)(i % 3), LevelAsText = (Level)i,
            MaybeLevel = i == 2 ? null : (Level)i, MaybeLevelAsLong = i == 3 ? null : (Level)(i % 4),
            ByteLevel = (ByteLevel)i, ByteLevelAsLong = (ByteLevel)(i % 4),
            LongLevel = i == 4 ? LongLevel.Huge : (LongLevel)i, LongLevelAsInt = (LongLevel)(i % 4),
            UIntLevel = (UIntLevel)i, UIntLevelAsLong = i == 4 ? UIntLevel.Huge : (UIntLevel)i,
            Parts = [new Part { ShortAsLong = (short)i, LevelAsLong = (Level)i }, new Part { ShortAsLong = 7, LevelAsLong = Level.Top }]
        }).ToList();

    private static readonly Dictionary<string, Func<IQueryable<Item>, object?>> Queries = CreateQueries();

    private static Dictionary<string, Func<IQueryable<Item>, object?>> CreateQueries()
    {
        var queries = new Dictionary<string, Func<IQueryable<Item>, object?>>();

        AddType("short", x => x.Short, x => x.ShortAsLong, (short)3);
        AddType("byte", x => x.Byte, x => x.ByteAsDouble, (byte)3);
        AddType("sbyte", x => x.SByte, x => x.SByteAsLong, (sbyte)3);
        AddType("ushort", x => x.UShort, x => x.UShortAsDouble, (ushort)3);
        AddType("uint", x => x.UInt, x => x.UIntAsDouble, 3u);
        AddType("enum", x => x.Level, x => x.LevelAsLong, Level.High);
        AddType("enum, both stored otherwise", x => x.LevelAsDouble, x => x.LevelAsLong, Level.Low);
        AddType("byte enum", x => x.ByteLevel, x => x.ByteLevelAsLong, ByteLevel.High);
        AddType("long enum", x => x.LongLevel, x => x.LongLevelAsInt, LongLevel.High);
        AddType("nullable short", x => x.MaybeShort, x => x.MaybeShortAsLong, (short)3);
        AddType("nullable uint", x => x.MaybeUInt, x => x.MaybeUIntAsLong, 3u);
        AddType("nullable enum", x => x.MaybeLevel, x => x.MaybeLevelAsLong, Level.High);

        // A cast of the query. The first is to the enum's underlying type, which stays the bare field if it is stored as that.
        AddOperators("enum as int", x => (int)x.Level, x => (int)x.LevelAsLong);
        AddOperators("enum as int, an int", x => (int)x.LevelAsLong, x => x.Plain);
        AddOperators("enum as int, stored as it is", x => (int)x.Level, x => x.Plain);
        AddOperators("enum as int, an int stored otherwise", x => (int)x.Level, x => x.IntAsLong);
        AddOperators("short as int", x => (int)x.Short, x => (int)x.ShortAsLong);
        AddOperators("short as int, an int", x => (int)x.Short, x => x.Plain);
        AddOperators("a cast to nullable", x => (Level?)x.LevelAsLong, x => x.MaybeLevel);
        AddOperators("a cast to nullable of a short", x => (short?)x.ShortAsLong, x => x.MaybeShort);
        AddOperators("a ?: over enums", x => x.Id > 2 ? x.LevelAsLong : Level.Low, x => x.Level);
        AddOperators("a ?: over enums stored differently", x => x.Id > 2 ? x.LevelAsLong : x.Level, x => x.LevelAsDouble);
        AddOperators("a ?? over enums", x => x.MaybeLevelAsLong ?? Level.High, x => x.MaybeLevel ?? Level.High);

        Add("relational, short", q => q.Select(x => new { x.Id, V = x.Short }).Concat(q.Select(x => new { x.Id, V = x.ShortAsLong })).Where(x => x.V > 2).ToList());
        Add("arithmetic, short", q => q.Select(x => new { x.Id, V = x.Short }).Concat(q.Select(x => new { x.Id, V = x.ShortAsLong })).Where(x => x.V / 2 == 1).ToList());
        Add("arithmetic, uint", q => q.Select(x => new { x.Id, V = x.UInt }).Concat(q.Select(x => new { x.Id, V = x.UIntAsDouble })).Where(x => x.V / 2 > 0).ToList());
        Add("relational, enum", q => q.Select(x => new { x.Id, V = x.Level }).Concat(q.Select(x => new { x.Id, V = x.LevelAsLong })).Where(x => x.V >= Level.High).ToList());
        Add("arithmetic, enum", q => q.Select(x => x.Level).Concat(q.Select(x => x.LevelAsLong)).Where(v => (int)v % 2 == 1).ToList());
        Add("Sum, short", q => q.Select(x => new { V = x.Short }).Concat(q.Select(x => new { V = x.ShortAsLong })).Sum(x => (int)x.V));
        Add("Sum, uint", q => q.Select(x => new { V = x.UInt }).Concat(q.Select(x => new { V = x.UIntAsDouble })).Sum(x => (long)x.V));
        Add("Average, enum", q => q.Select(x => new { V = x.Level }).Concat(q.Select(x => new { V = x.LevelAsLong })).Average(x => (int)x.V));
        Add("a wrapped Max, byte", q => q.Select(x => new { V = x.Byte }).Concat(q.Select(x => new { V = x.ByteAsDouble })).Max(x => x.V));
        Add("a group's Sum and Max", q => q.Select(x => new { x.Name, V = x.Short }).Concat(q.Select(x => new { x.Name, V = x.ShortAsLong }))
            .GroupBy(x => x.Name).Select(g => new { g.Key, S = g.Sum(x => (int)x.V), M = g.Max(x => x.V) }).ToList());
        Add("a key of a group, sorted", q => q.Select(x => x.ShortAsLong).Concat(q.Select(x => x.Short)).GroupBy(v => v).Select(g => g.Key).OrderBy(v => v).Take(2).ToList());
        Add("a SelectMany, short", q => q.SelectMany(x => x.Parts, (x, p) => new { x.Name, V = p.ShortAsLong }).Union(q.Select(x => new { x.Name, V = x.Short })).ToList());
        Add("a SelectMany, enum", q => q.Select(x => x.Level).Concat(q.SelectMany(x => x.Parts).Select(p => p.LevelAsLong)).ToList());
        Add("a Join", q => q.Join(q, a => a.Id, b => b.Plain, (a, b) => new { a.Name, V = b.LevelAsLong }).Union(q.Select(x => new { x.Name, V = x.Level })).ToList());
        Add("a group key", q => q.GroupBy(x => x.LevelAsLong).Select(g => new { V = g.Key, N = g.Count() }).Concat(q.Select(x => new { V = x.Level, N = 0 })).ToList());
        Add("a Max of a group", q => q.Select(x => new { K = x.Name, V = x.Short }).Union(q.GroupBy(x => x.Name).Select(g => new { K = g.Key, V = g.Max(x => x.ShortAsLong) })).ToList());
        Add("two columns", q => q.Select(x => new { x.Id, A = x.Level, B = x.LevelAsLong }).Union(q.Select(x => new { x.Id, A = x.LevelAsLong, B = x.Level })).Where(x => x.A < x.B).ToList());

        // Both sides store it alike, but a later operator can't read a group's Max through a property.
        Add("a Max of a group, stored alike", q => GroupMax(q).OrderBy(x => x.V).ThenBy(x => x.K).Take(3).ToList());
        Add("a Max of a group, stored alike, Where", q => GroupMax(q).Where(x => x.V > 3).ToList());
        Add("a Max of a group, stored alike, GroupBy", q => GroupMax(q).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }).ToList());

        // Without a set operation: a cast to the underlying type, ?: and ?? of an enum that is stored as another type of number.
        Add("GroupBy a cast", q => q.GroupBy(x => (int)x.LevelAsLong).Select(g => new { g.Key, N = g.Count() }).ToList());
        Add("GroupBy a quotient", q => q.GroupBy(x => (int)x.LevelAsDouble / 2).Select(g => new { g.Key, N = g.Count() }).ToList());
        Add("Distinct of a cast", q => q.Select(x => (int)x.LevelAsLong).Distinct().Where(v => v > 2).ToList());
        Add("Sum of a cast", q => q.Sum(x => (int)x.LevelAsLong));
        Add("Max of a ??", q => q.Max(x => x.MaybeLevelAsLong ?? Level.High));
        Add("Where on a ??", q => q.Where(x => (x.MaybeLevelAsLong ?? Level.High) == Level.High).Select(x => x.Id).ToList());
        Add("Where on a quotient", q => q.Where(x => (int)x.LevelAsDouble / 2 == 1).Select(x => x.Id).ToList());
        // A null in the list of a group is not 0.
        Add("a cast to nullable in a group's list", q => GroupList(q, x => new { x.Id, W = (int?)x.MaybeLevelAsLong }));
        Add("a cast to nullable long in a group's list", q => GroupList(q, x => new { x.Id, W = (long?)x.MaybeLevel }));
        Add("a sum of a nullable in a group's list", q => GroupList(q, x => new { x.Id, W = (int?)x.MaybeLevelAsLong + 1 }));
        Add("a ?: with a null in a group's list", q => GroupList(q, x => new { x.Id, W = x.Id > 1 ? (int?)x.MaybeLevelAsLong : null }));
        Add("Distinct of a ?:", q => q.Select(x => x.Id > 1 ? x.LevelAsLong : Level.High).Distinct().ToList());
        return queries;

        static IQueryable<KeyAndMax> GroupMax(IQueryable<Item> q)
            => q.Select(x => new KeyAndMax { K = x.Name, V = x.IntAsLong })
                .Concat(q.GroupBy(x => x.Name).Select(g => new KeyAndMax { K = g.Key, V = g.Max(x => x.IntAsLong) }));

        static List<string> GroupList<T>(IQueryable<Item> q, Expression<Func<Item, T>> selector)
            => q.GroupBy(x => x.Name).Select(g => new { g.Key, L = g.AsQueryable().Select(selector).ToList() }).AsEnumerable()
                .SelectMany(g => g.L.Select(v => g.Key + v)).ToList();

        void Add(string name, Func<IQueryable<Item>, object?> query)
            => queries.Add(name, query);

        void AddType<T>(string name, Expression<Func<Item, T>> first, Expression<Func<Item, T>> second, T value)
        {
            AddOperators(name, first, second);
            var row = Row(first);
            var otherRow = Row(second);
            var nested = Nested(first);
            var otherNested = Nested(second);
            Add(name + ", in a row: Concat", q => q.Select(row).Concat(q.Select(otherRow)).ToList());
            Add(name + ", in a row: Except", q => q.Select(row).Except(q.Select(otherRow)).ToList());
            Add(name + ", nested: Union", q => q.Select(nested).Union(q.Select(otherNested)).ToList());
            Add(name + ", nested: Intersect", q => q.Select(nested).Intersect(q.Select(otherNested)).ToList());
            Add(name + ": Contains", q => q.Select(first).Concat(q.Select(second)).Contains(value));
            Add(name + ": three sides", q => q.Select(second).Concat(q.Select(first)).Union(q.Select(second)).ToList());
            Add(name + ": a Distinct", q => q.Select(second).Distinct().Union(q.Select(first)).ToList());
            Add(name + ": Where in a list", q =>
            {
                var values = new List<T> { value };
                return q.Select(row).Concat(q.Select(otherRow)).Where(x => values.Contains(x.V)).ToList();
            });
            Add(name + ": a constant", q => q.Select(second).Union(q.Select(x => value)).ToList());
        }

        void AddOperators<T>(string name, Expression<Func<Item, T>> first, Expression<Func<Item, T>> second)
        {
            Add(name + ": Concat", q => q.Select(first).Concat(q.Select(second)).ToList());
            Add(name + ": Union", q => q.Select(second).Union(q.Select(first)).ToList());
            Add(name + ": Intersect", q => q.Select(first).Intersect(q.Select(second)).ToList());
            Add(name + ": Except", q => q.Select(second).Except(q.Select(first)).ToList());
            Add(name + ": OrderBy", q => q.Select(first).Concat(q.Select(second)).OrderByDescending(v => v).Take(3).ToList());
            Add(name + ": Max", q => q.Select(second).Concat(q.Select(first)).Max());
            Add(name + ": Distinct", q => q.Select(first).Concat(q.Select(second)).Distinct().Count());
            Add(name + ": GroupBy", q => q.Select(first).Concat(q.Select(second)).GroupBy(v => v).Select(g => new { g.Key, N = g.Count() }).ToList());
        }
    }

    public class KeyAndMax
    {
        public string K { get; set; } = "";
        public int V { get; set; }

        public override string ToString() => $"{K} {V}";
    }

    // x => new { x.Name, V = value(x) }, as the C# compiler writes it.
    private static Expression<Func<Item, RowOf<T>>> Row<T>(Expression<Func<Item, T>> value)
        => Expression.Lambda<Func<Item, RowOf<T>>>(
            Expression.MemberInit(
                Expression.New(typeof(RowOf<T>)),
                Expression.Bind(typeof(RowOf<T>).GetProperty(nameof(RowOf<T>.Name))!, Expression.Property(value.Parameters[0], nameof(Item.Name))),
                Expression.Bind(typeof(RowOf<T>).GetProperty(nameof(RowOf<T>.V))!, value.Body)),
            value.Parameters);

    private static Expression<Func<Item, NestedOf<T>>> Nested<T>(Expression<Func<Item, T>> value)
        => Expression.Lambda<Func<Item, NestedOf<T>>>(
            Expression.MemberInit(
                Expression.New(typeof(NestedOf<T>)),
                Expression.Bind(typeof(NestedOf<T>).GetProperty(nameof(NestedOf<T>.N))!, Row(value).Body)),
            value.Parameters);

    // Records, because LINQ to objects compares the rows.
    public record RowOf<T>
    {
        public string Name { get; set; } = "";
        public T V { get; set; } = default!;
    }

    public record NestedOf<T>
    {
        public RowOf<T> N { get; set; } = null!;
    }

    public static IEnumerable<object[]> QueryNames()
        => Queries.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(QueryNames))]
    public void Gives_the_rows_of_LINQ_to_objects(string name)
    {
        using var db = fixture.CreateContext();

        Assert.Equal(Rows(Queries[name](Items().AsQueryable())), Rows(Queries[name](db.Entities.AsNoTracking())));
    }

    private static readonly Dictionary<string, Func<IQueryable<Item>, object?>> RefusedQueries = new()
    {
        ["an enum as text"] = q => q.Select(x => x.Level).Concat(q.Select(x => x.LevelAsText)).ToList(),
        // #482
        ["a ulong"] = q => q.Select(x => x.ULong).Union(q.Select(x => x.ULongAsDecimal)).ToList(),
        // 4,000,000,000 is stored as a negative Int32, and as itself as an Int64.
        ["an enum over a uint"] = q => q.Select(x => x.UIntLevel).Union(q.Select(x => x.UIntLevelAsLong)).ToList()
    };

    public static IEnumerable<object[]> RefusedQueryNames()
        => RefusedQueries.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(RefusedQueryNames))]
    public void Refuses_what_the_server_cannot_convert(string name)
    {
        using var db = fixture.CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(() => RefusedQueries[name](db.Entities.AsNoTracking()));
    }

    // The enum itself has a missing value here, and the number that is not converted, a short.
    private static readonly Dictionary<string, Func<IQueryable<Item>, object?>> QueriesOfAMissingNumber = new()
    {
        ["enum, first"] = q => q.Select(x => x.LevelAsLong).Concat(q.Select(x => x.Level)).ToList(),
        ["enum, second"] = q => q.Select(x => new { x.Id, V = x.Level }).Concat(q.Select(x => new { x.Id, V = x.LevelAsLong })).ToList(),
        ["enum, nested"] = q => q.Select(x => new { N = new { V = x.Level } }).Union(q.Select(x => new { N = new { V = x.LevelAsLong } })).ToList(),
        ["enum, a group key"] = q => q.GroupBy(x => x.LevelAsLong).Select(g => new { V = g.Key }).Concat(q.Select(x => new { V = x.Level })).ToList(),
        ["short, first"] = q => q.Select(x => x.Short).Union(q.Select(x => x.ShortAsLong)).ToList(),
        ["short, second"] = q => q.Select(x => new { x.Id, V = x.ShortAsLong }).Concat(q.Select(x => new { x.Id, V = x.Short })).ToList(),
        ["short, sorted"] = q => q.Select(x => new { x.Id, V = x.ShortAsLong }).Concat(q.Select(x => new { x.Id, V = x.Short })).OrderBy(x => x.V).First(),
        ["short, a Max of a group"] = q => q.GroupBy(x => x.Id).Select(g => new { g.Key, V = g.Max(x => x.Short) })
            .Concat(q.Select(x => new { Key = x.Id, V = x.ShortAsLong })).ToList()
    };

    public static IEnumerable<object[]> MissingNumberQueryNames()
        => QueriesOfAMissingNumber.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(MissingNumberQueryNames))]
    public void A_missing_required_number_throws(string name)
    {
        using var db = fixture.CreateContext(missing: true);

        var exception = Assert.ThrowsAny<InvalidOperationException>(() => QueriesOfAMissingNumber[name](db.Entities.AsNoTracking()));

        Assert.IsNotType<NativeTranslationNotSupportedException>(exception);
    }

    [Fact]
    public void A_missing_nullable_is_null_like_one_stored_as_null()
    {
        using var db = fixture.CreateContext(missing: true);

        Assert.Equal([null, Level.Low], db.Entities.Select(x => x.MaybeLevelAsLong).Union(db.Entities.Select(x => x.MaybeLevel)).ToList().Order());
        Assert.Empty(db.Entities.Select(x => new { V = x.MaybeLevel }).Except(db.Entities.Select(x => new { V = x.MaybeLevelAsLong })).ToList());
    }

    // A final Select reads a stored enum through its property, whatever the server could compute.
    [Fact]
    public void A_final_Select_leaves_the_enum_to_the_client()
    {
        List<string> logs = [];
        using var db = fixture.CreateContext(logs: logs);
        var items = db.Entities.OrderBy(x => x.Id);

        Assert.Equal([2, 3, 4, 7], items.Select(x => (int)x.LevelAsLong).ToList());
        Assert.Equal([Level.Low, Level.Medium, Level.High, Level.None], items.Select(x => x.MaybeLevelAsLong ?? Level.High).ToList());
        Assert.Equal([2, 3, 4, 7], items.Join(db.Entities, x => x.Id, y => y.Id, (x, y) => new { x.Id, V = (int)y.LevelAsLong }).AsEnumerable().OrderBy(x => x.Id).Select(x => x.V));
        Assert.Equal([2, 3, 4, 7], items.Join(db.Entities, x => x.Id, y => y.Id, (x, y) => (int)y.LevelAsLong).AsEnumerable().Order());

        var commands = logs.Where(l => l.Contains(".aggregate(")).ToList();
        Assert.Equal(4, commands.Count);
        Assert.All(commands, c => Assert.DoesNotContain("$toInt", c));
    }

    [Fact]
    public void Only_a_number_that_is_not_stored_as_itself_is_converted()
    {
        List<string> logs = [];
        using var db = fixture.CreateContext(logs: logs);

        _ = db.Entities.Select(x => new { V = x.Level, W = x.LongLevel, U = x.UInt })
            .Concat(db.Entities.Select(x => new { V = x.LevelAsLong, W = x.LongLevelAsInt, U = x.UIntAsDouble })).ToList();
        _ = db.Entities.Select(x => new { V = x.LevelAsLong }).Concat(db.Entities.Select(x => new { V = x.LevelAsLong })).ToList();

        var commands = logs.Where(l => l.Contains(".aggregate(")).ToList();
        Assert.Contains("\"V\" : \"$Level\"", commands[0]);
        Assert.Contains("\"V\" : { \"$toInt\" : \"$LevelAsLong\" }", commands[0]);
        Assert.Contains("\"W\" : { \"$toLong\" : \"$LongLevelAsInt\" }", commands[0]);
        Assert.Contains("\"U\" : { \"$toLong\" : \"$UIntAsDouble\" }", commands[0]);
        Assert.DoesNotContain("$to", commands[1]);
    }

    private static object? Rows(object? result)
        => result is IEnumerable rows ? rows.Cast<object?>().Select(r => r?.ToString() ?? "null").Order(StringComparer.Ordinal).ToList() : result;

    public class Fixture : TemporaryDatabaseFixture
    {
        private readonly Lazy<TestCollection<Item>> _items;
        private readonly Lazy<TestCollection<Item>> _incomplete;

        public Fixture()
        {
            _items = new(() =>
            {
                var collection = OpenCollection<Item>("items");
                using var db = CreateContext(collection, logs: null);
                db.Entities.AddRange(Items());
                db.SaveChanges();

                var first = Raw(collection).Find(d => d["_id"] == 1).Single();
                Assert.Equal(
                    [BsonType.Int32, BsonType.Int64, BsonType.Double, BsonType.Int32, BsonType.Int64, BsonType.Double, BsonType.Int64, BsonType.Int32],
                    new[] { "Short", "ShortAsLong", "ByteAsDouble", "Level", "LevelAsLong", "LevelAsDouble", "LongLevel", "LongLevelAsInt" }
                        .Select(n => first[n].BsonType));
                return collection;
            });
            _incomplete = new(() =>
            {
                var collection = OpenCollection<Item>("incomplete");
                Raw(collection).InsertMany(
                [
                    new BsonDocument { { "_id", 1 }, { "Level", 1 }, { "LevelAsLong", 1L }, { "Short", 1 }, { "ShortAsLong", 1L }, { "MaybeLevel", 1 }, { "MaybeLevelAsLong", 1L } },
                    new BsonDocument { { "_id", 2 }, { "Level", 2 }, { "ShortAsLong", 2L }, { "MaybeLevelAsLong", BsonNull.Value } }
                ]);
                return collection;
            });
        }

        internal SingleEntityDbContext<Item> CreateContext(List<string>? logs = null, bool missing = false)
            => CreateContext((missing ? _incomplete : _items).Value, logs);

        private static IMongoCollection<BsonDocument> Raw(TestCollection<Item> collection)
            => collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);

        private static SingleEntityDbContext<Item> CreateContext(TestCollection<Item> collection, List<string>? logs)
            => SingleEntityDbContext.Create(
                collection,
                modelBuilderAction: mb =>
                {
                    var item = mb.Entity<Item>();
                    item.Property(e => e.Id).ValueGeneratedNever();
                    item.Property(e => e.IntAsLong).HasConversion<long>();
                    item.Property(e => e.ShortAsLong).HasConversion<long>();
                    item.Property(e => e.MaybeShortAsLong).HasBsonRepresentation(BsonType.Int64);
                    item.Property(e => e.ByteAsDouble).HasConversion<double>();
                    item.Property(e => e.SByteAsLong).HasBsonRepresentation(BsonType.Int64);
                    item.Property(e => e.UShortAsDouble).HasBsonRepresentation(BsonType.Double);
                    item.Property(e => e.UIntAsDouble).HasBsonRepresentation(BsonType.Double);
                    item.Property(e => e.MaybeUIntAsLong).HasConversion<long?>();
                    item.Property(e => e.ULongAsDecimal).HasBsonRepresentation(BsonType.Decimal128);
                    item.Property(e => e.LevelAsLong).HasConversion<long>();
                    item.Property(e => e.LevelAsDouble).HasConversion<double>();
                    item.Property(e => e.LevelAsText).HasConversion<string>();
                    item.Property(e => e.MaybeLevelAsLong).HasBsonRepresentation(BsonType.Int64);
                    item.Property(e => e.ByteLevelAsLong).HasConversion<long>();
                    item.Property(e => e.LongLevelAsInt).HasConversion<int>();
                    item.Property(e => e.UIntLevelAsLong).HasConversion<long>();
                    item.OwnsMany(e => e.Parts, b =>
                    {
                        b.Property(p => p.ShortAsLong).HasConversion<long>();
                        b.Property(p => p.LevelAsLong).HasBsonRepresentation(BsonType.Int64);
                    });
                },
                optionsBuilderAction: b =>
                {
                    b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                    if (logs != null)
                        b.LogTo(logs.Add).EnableSensitiveDataLogging();
                    new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
                });
    }
}
