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

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// An object that the query makes, a tuple or an anonymous object, is compared by its members wherever the comparison is written (#730), also with a
/// captured object (#731). Where the server can't do it, the query is refused: the client would compare the references.
/// </summary>
public class ConstructedObjectComparisonTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTimeOffset At = new(2020, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SameInstant = At.ToOffset(TimeSpan.FromHours(5));
    private static readonly Guid Key = new("11111111-2222-3333-4444-555555555555");

    // Id 1 and 3 have the name "a"; 3 has another number. 4 has a null name, and 5 no name at all.
    private static Item[] Rows()
        =>
        [
            new() { Id = 1, Name = "a", Number = 1, Sent = At, Key = Key, Kind = Kind.Big, Price = 1.5m, Text = 1, Moved = 1, Day = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            new() { Id = 2, Name = "b", Number = 1, Sent = At.AddTicks(1) },
            new() { Id = 3, Name = "a", Number = 2, Sent = SameInstant },
            new() { Id = 4, Name = null, Number = 1, Sent = At },
            new() { Id = 5, Name = null, Number = 2, Sent = At }
        ];

    [Fact]
    public void In_a_filter()
    {
        var name = "a";
        var number = 1;
        var row = new { Name = (string?)"a", Number = 1 };
        var tuple = new Tuple<string?, int>("a", 1);
        var noName = new { Name = (string?)null };

        Assert.Multiple(
            () => Filter([1], q => q.Where(x => new { x.Name, x.Number } == new { Name = (string?)"a", Number = 1 })),
            () => Filter([1], q => q.Where(x => new { x.Name, x.Number } == new { Name = (string?)name, Number = number })),
            () => Filter([1], q => q.Where(x => new { x.Name, x.Number } == row)),
            () => Filter([1], q => q.Where(x => row == new { x.Name, x.Number })),
            () => Filter([1], q => q.Where(x => new { x.Name, x.Number }.Equals(row))),
            () => Filter([1], q => q.Where(x => row.Equals(new { x.Name, x.Number }))),
            () => Filter([1], q => q.Where(x => Equals(new { x.Name, x.Number }, row))),
            () => Filter([2, 3, 4, 5], q => q.Where(x => !new { x.Name, x.Number }.Equals(row))),
            () => Filter([2, 3, 4, 5], q => q.Where(x => new { x.Name, x.Number } != row)),
            () => Filter([2, 3, 4, 5], q => q.Where(x => new { x.Name, x.Number } != new { Name = (string?)"a", Number = 1 })),
            () => Filter([2, 3, 4, 5], q => q.Where(x => !(new { x.Name, x.Number } == row))),
            () => Filter([4, 5], q => q.Where(x => new { x.Name } == noName)),
            () => Filter([1, 2, 3], q => q.Where(x => new { x.Name } != noName)),
            () => Filter([1], q => q.Where(x => new Tuple<string?, int>(x.Name, x.Number) == tuple)),
            () => Filter([1], q => q.Where(x => new Tuple<string?, int>(x.Name, x.Number).Equals(tuple))),
            () => Filter([2, 3, 4, 5], q => q.Where(x => new Tuple<string?, int>(x.Name, x.Number) != tuple)),
            () => Filter([1], q => q.Where(x => new ValueTuple<string?, int>(x.Name, x.Number).Equals(new ValueTuple<string?, int>(name, number)))),
            () => Filter([1, 4], q => q.Where(x => new { x.Id, A = (long)x.Number } == new { x.Id, A = 1L } && x.Id != 2)));
    }

    [Fact]
    public void With_a_captured_object_that_is_null()
    {
        var row = Null(new { Name = (string?)null });
        var tuple = Null(new Tuple<string?>(null));
        var nested = new { X = Null(new { Name = (string?)null }), Number = 1 };

        Assert.Multiple(
            () => Filter([], q => q.Where(x => new { x.Name } == row)),
            () => Filter([1, 2, 3, 4, 5], q => q.Where(x => new { x.Name } != row)),
            () => Filter([], q => q.Where(x => new { x.Name }.Equals(row))),
            () => Filter([1, 2, 3, 4, 5], q => q.Where(x => !(new { x.Name } == row))),
            () => Filter([], q => q.Where(x => new Tuple<string?>(x.Name) == tuple)),
            () => Filter([1, 2, 3, 4, 5], q => q.Where(x => new Tuple<string?>(x.Name) != tuple)),
            () => Filter([], q => q.Where(x => new { X = new { x.Name }, x.Number } == nested!)),
            () => Filter([1, 2, 3, 4, 5], q => q.Where(x => new { X = new { x.Name }, x.Number } != nested!)),
            () => Assert.Equal([false, false, false, false, false], Run(q => q.Select(x => new { x.Name } == row))));

        static T? Null<T>(T _) where T : class => null;
    }

    [Fact]
    public void Members_of_other_types_and_nested_objects()
    {
        var types = new { Key = Key, Kind = Kind.Big, Price = 1.5m, Day = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), Initial = 'i' };
        var typesTuple = Tuple.Create(Key, Kind.Big, 1.5m);
        var sent = new { Sent = SameInstant, Number = 1 };
        var nested = new { X = new { Name = (string?)"a", Y = new Tuple<DateTimeOffset>(SameInstant) }, Number = 1 };
        var eight = Tuple.Create(1, 2, 3, 4, 5, 6, 7, "a");

        Assert.Multiple(
            () => Filter([1], q => q.Where(x => new { x.Key, x.Kind, x.Price, x.Day, x.Initial } == types)),
            () => Filter([1], q => q.Where(x => Tuple.Create(x.Key, x.Kind, x.Price) == typesTuple)),
            () => Filter([1, 4], q => q.Where(x => new { x.Sent, x.Number } == sent)),
            () => Filter([1], q => q.Where(x => new { x.Id, x.Key } == new { x.Id, Key = new Guid("11111111-2222-3333-4444-555555555555") })),
            () => Filter([2, 3, 4, 5], q => q.Where(x => new { x.Id, x.Day } == new { x.Id, Day = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc) })),
            () => Filter([1, 4], q => q.Where(x => new { x.Id, x.Sent } == new { x.Id, Sent = new DateTimeOffset(2020, 1, 1, 17, 0, 0, TimeSpan.FromHours(5)) } && x.Number == 1)),
            () => Filter([1], q => q.Where(x => new { X = new { x.Name, Y = new Tuple<DateTimeOffset>(x.Sent) }, x.Number } == nested)),
            () => Filter([2, 3, 4, 5], q => q.Where(x => new { X = new { x.Name, Y = new Tuple<DateTimeOffset>(x.Sent) }, x.Number } != nested)),
            () => Filter([1, 3], q => q.Where(x => Tuple.Create(1, 2, 3, 4, 5, 6, 7, x.Name) == eight)));
    }

    [Fact]
    public void In_a_Select()
    {
        var row = new { Name = (string?)"a", Number = 1 };
        var tuple = new Tuple<string?, int>("a", 1);
        bool[] same = [true, false, false, false, false];
        bool[] different = [false, true, true, true, true];

        Assert.Multiple(
            () => Assert.Equal(same, Run(q => q.Select(x => new { x.Name, x.Number } == new { Name = (string?)"a", Number = 1 }))),
            () => Assert.Equal(same, Run(q => q.Select(x => new { x.Name, x.Number } == row))),
            () => Assert.Equal(different, Run(q => q.Select(x => new { x.Name, x.Number } != row))),
            () => Assert.Equal(different, Run(q => q.Select(x => !(new { x.Name, x.Number } == row)))),
            () => Assert.Equal(same, Run(q => q.Select(x => new { x.Name, x.Number }.Equals(row)))),
            () => Assert.Equal(same, Run(q => q.Select(x => Equals(new { x.Name, x.Number }, row)))),
            () => Assert.Equal(same, Run(q => q.Select(x => new Tuple<string?, int>(x.Name, x.Number) == tuple))),
            () => Assert.Equal(same, Run(q => q.Select(x => new Tuple<string?, int>(x.Name, x.Number).Equals(tuple)))),
            () => Assert.Equal(different, Run(q => q.Select(x => new Tuple<string?, int>(x.Name, x.Number) != tuple))),
            () => Assert.Equal(same, Run(q => q.Select(x => new { X = new { x.Name }, x.Number } == new { X = new { Name = (string?)"a" }, Number = 1 }))),
            () => Assert.Equal([false, false, false, true, true], Run(q => q.Select(x => new { x.Name } == new { Name = (string?)null }))),
            () => Assert.Equal([true, false, true, true, true], Run(q => q.Select(x => new { x.Sent } == new { Sent = SameInstant }))),
            () => Assert.Equal([true, false, true, true, true], Run(q => q.Select(x => new { x.Sent }.Equals(new { Sent = SameInstant })))),
            () => Assert.Equal(same, Run(q => q.Select(x => x.Number == 1 && new { x.Name } == new { Name = (string?)"a" }))));
    }

    [Fact]
    public void In_an_object_a_choice_or_a_sort_key()
    {
        var row = new { Name = (string?)"a", Number = 1 };

        Assert.Multiple(
            () => Assert.Equal([1, 2, 2, 2, 2], Run(q => q.Select(x => new { x.Name, x.Number } == row ? 1 : 2))),
            () => Assert.Equal(["a", "-", "-", "-", "-"], Run(q => q.Select(x => new { x.Name, x.Number } == row ? x.Name : "-"))),
            () => Assert.Equal([(1, true), (2, false), (3, false), (4, false), (5, false)],
                Run(q => q.Select(x => new { x.Id, Same = new { x.Name, x.Number } == row })).Select(x => (x.Id, x.Same))),
            () => Assert.Equal([(1, true), (2, false), (3, false), (4, false), (5, false)],
                Run(q => q.Select(x => new { x.Id, In = new { Same = new { x.Name, x.Number } == row } })).Select(x => (x.Id, x.In.Same))),
            () => Assert.Equal([1, -2, -3, -4, -5], Run(q => q.Select(x => new { x.Id, Same = new { x.Name, x.Number } == row }).Select(x => x.Same ? x.Id : -x.Id))),
            () => Assert.Equal([2, 3, 4, 5, 1], Run(q => q.OrderBy(x => new { x.Name, x.Number } == row).ThenBy(x => x.Id).Select(x => x.Id))),
            () => Assert.Equal([1, 2, 3, 4, 5], Run(q => q.OrderBy(x => new { x.Name, x.Number } != row).ThenBy(x => x.Id).Select(x => x.Id))),
            () => Assert.Equal([false, true], Run(q => q.Select(x => new { x.Name, x.Number } == row).Distinct()).Order()),
            () => Assert.Equal(1, Run(q => q.Select(x => new { x.Name, x.Number } == row)).Count(same => same)));
    }

    [Fact]
    public void Beside_the_whole_entity()
    {
        var row = new { Name = (string?)"a", Number = 1 };

        Assert.Equal(
            [(1, true), (2, false), (3, false), (4, false), (5, false)],
            Run(q => q.Select(x => new { Item = x, Same = new { x.Name, x.Number } == row })).Select(x => (x.Item.Id, x.Same)));
        Assert.Equal([1, 2, 2, 2, 2], Run(q => q.Select(x => new { Item = x, Same = new { x.Name, x.Number } == row ? 1 : 2 })).Select(x => x.Same));
        Assert.Equal([true, false, false, false, false], Run(q => q.Select(x => new { Item = x, In = new { Same = new { x.Name, x.Number } == row } })).Select(x => x.In.Same));
    }

    // The client computes one member of the result, and must not compare the objects there.
    [Fact]
    public void Beside_a_value_that_only_the_client_has_it_is_refused()
    {
        var row = new { Name = (string?)"a", Number = 1 };

        Assert.Multiple(
            () => Refused(q => q.Select(x => new { A = Local(x.Name), Same = new { x.Name, x.Number } == row })),
            () => Refused(q => q.Select(x => new { A = Local(x.Name), Same = !(new { x.Name, x.Number } != row) })),
            () => Refused(q => q.Select(x => new { A = Local(x.Name), In = new { Same = new { x.Name, x.Number } == row } })),
            () => Refused(q => q.Select(x => new { A = Local(x.Name), Same = new { x.Name, x.Number } == row ? 1 : 2 })),
            () => Refused(q => q.Select(x => new { A = Local(x.Name), Same = new Tuple<string?>(x.Name) == new Tuple<string?>("a") })),
            () => Refused(q => q.Select(x => new { A = Local(x.Name), Item = x, Same = new { x.Name, x.Number } == row })),
            () => Refused(q => q.Select(x => Local(new { x.Name, x.Number } == row ? "1" : "0"))));
    }

    private static string? Local(string? value)
        => value;

    // A class can have an operator of its own, which the server doesn't know.
    [Fact]
    public void An_operator_of_the_class_is_not_replaced_by_a_comparison_of_the_members()
    {
        Assert.Multiple(
            () => Refused(q => q.Where(x => new Tag { Name = x.Name } == new Tag { Name = "A" })),
            () => Refused(q => q.Where(x => new Tag { Name = x.Name } != new Tag { Name = "A" })),
            () => Refused(q => q.Where(x => new Tag(x.Name) == new Tag("A"))),
            () => Refused(q => q.Where(x => new OwnEquals { Name = x.Name } == new OwnEquals { Name = "A" })),
            () => Filter([1, 3], q => q.Where(x => new Plain { Name = x.Name } == new Plain { Name = "a" })),
            () => Filter([2, 4, 5], q => q.Where(x => new Plain { Name = x.Name } != new Plain { Name = "a" })),
            () => Assert.Equal([true, false, true, false, false], Run(q => q.Select(x => new Plain { Name = x.Name } == new Plain { Name = "a" }))),
            () => Assert.Equal([true, false, true, false, false], Run(q => q.Select(x => new OwnEquals { Name = x.Name } == new OwnEquals { Name = "A" }))),
            () => Assert.Equal([true, false, true, false, false], Run(q => q.Select(x => new Tag { Name = x.Name } == new Tag { Name = "A" }))));
    }

    public class Tag
    {
        public Tag()
        {
        }

        public Tag(string? name)
            => Name = name;

        public string? Name { get; set; }
        public static bool operator ==(Tag? left, Tag? right) => string.Equals(left?.Name, right?.Name, StringComparison.OrdinalIgnoreCase);
        public static bool operator !=(Tag? left, Tag? right) => !(left == right);
        public override bool Equals(object? obj) => obj is Tag other && this == other;
        public override int GetHashCode() => 0;
    }

    public record Plain
    {
        public string? Name { get; set; }
    }

    public record OwnEquals
    {
        public string? Name { get; set; }
        public virtual bool Equals(OwnEquals? other) => string.Equals(Name, other?.Name, StringComparison.OrdinalIgnoreCase);
        public override int GetHashCode() => 0;
    }

    // The rows come from the server, and the client would compare the references.
    [Fact]
    public void After_a_Distinct_it_is_refused_and_Equals_works()
    {
        var row = new { Name = (string?)"a", Number = 1 };
        bool[] same = [false, false, false, false, true];

        Assert.Multiple(
            () => Refused(q => q.Select(x => new { x.Name, x.Number }).Distinct().Select(x => new { x.Name, x.Number } == row)),
            () => Refused(q => q.Select(x => new { x.Name, x.Number }).Distinct().Select(x => x == row)),
            () => Refused(q => q.Select(x => new { x.Name, x.Number }).Distinct().Select(x => x != row)),
            () => Assert.Equal(same, Run(q => q.Select(x => new { x.Name, x.Number }).Distinct().Select(x => x.Equals(row))).Order()),
            // C# compares these members as the server does: a date by its instant, and a missing field as null.
            () => Assert.Equal([(1, true), (2, false), (3, true), (4, true), (5, true)],
                Run(q => q.Select(x => new { x.Id, x.Sent }).Distinct().Select(x => new { x.Id, Same = x.Equals(new { x.Id, Sent = SameInstant }) })).Select(x => (x.Id, x.Same)).Order()),
            () => Assert.Equal([(1, false), (2, false), (3, false), (4, true), (5, true)],
                Run(q => q.Select(x => new { x.Id, x.Name }).Distinct().Select(x => new { x.Id, Same = x.Equals(new { x.Id, Name = (string?)null }) })).Select(x => (x.Id, x.Same)).Order()),
            () => Assert.Equal([true, true, true, true, true],
                Run(q => q.Select(x => new { x.Id, x.Name, x.Sent }).Distinct().Select(x => new { x.Name, x.Sent }.Equals(new { x.Name, Sent = x.Sent.ToOffset(TimeSpan.FromHours(3)) })))));
    }

    [Fact]
    public void A_member_that_the_server_cannot_read_is_refused()
    {
        Assert.Multiple(
            () => Refused(q => q.Select(x => new { x.Moved } == new { Moved = 1 })),
            () => Refused(q => q.Select(x => new { x.Moved } != new { Moved = 1 })),
            () => Refused(q => q.Select(x => new { x.Id, Same = new { x.Moved } == new { Moved = 1 } })),
            () => Refused(q => q.Select(x => new { x.Moved } == new { Moved = 1 } ? 1 : 2)),
            () => Assert.Equal([true, false, false, false, false], Run(q => q.Select(x => new { x.Text } == new { Text = 1 }))),
            () => Filter([1], q => q.Where(x => new { x.Text } == new { Text = 1 })),
            () => Refused(q => q.Where(x => new { x.Moved } == new { Moved = 1 })),
            () => Refused(q => q.Select(x => new { A = x.Sent.AddDays(1) } == new { A = SameInstant })),
            () => Assert.Equal([true, false, false, false, false], Run(q => q.Select(x => new { x.Moved }.Equals(new { Moved = 1 })))));
    }

    [Fact]
    public void A_compiled_query_reads_the_captured_object_each_time()
    {
        using var db = CreateContext();
        var query = EF.CompileQuery((SingleEntityDbContext<Item> c, Tuple<string?, int>? t)
            => c.Entities.Where(x => new Tuple<string?, int>(x.Name, x.Number) == t).Select(x => x.Id));

        Assert.Equal([1], query(db, new("a", 1)));
        Assert.Equal([], query(db, null));
        Assert.Equal([4], query(db, new(null, 1)));
        Assert.Equal([3], query(db, new("a", 2)));
    }

    private void Filter(int[] expected, Func<IQueryable<Item>, IQueryable<Item>> query)
        => Assert.Equal(expected, Run(q => query(q).Select(x => x.Id)));

    private List<T> Run<T>(Func<IQueryable<Item>, IQueryable<T>> query)
    {
        using var db = CreateContext();
        return query(db.Entities.OrderBy(x => x.Id)).ToList();
    }

    private void Refused<T>(Func<IQueryable<Item>, IQueryable<T>> query)
    {
        var exception = Assert.ThrowsAny<InvalidOperationException>(() => Run(query));
        Assert.Contains("could not be translated", exception.Message);
    }

    private TestCollection<Item>? _collection;

    private SingleEntityDbContext<Item> CreateContext()
    {
        if (_collection is null)
        {
            _collection = database.NewCollection<Item>(prefix: Guid.NewGuid().ToString("N"));
            using var db = Create(_collection);
            db.Entities.AddRange(Rows());
            db.SaveChanges();
            _collection.Raw.UpdateOne(Builders<BsonDocument>.Filter.Eq("_id", 5), Builders<BsonDocument>.Update.Unset("Name"));
        }

        return Create(_collection);

        static SingleEntityDbContext<Item> Create(TestCollection<Item> collection)
            => SingleEntityDbContext.Create(
                collection, mb =>
                {
                    mb.Entity<Item>().Property(x => x.Text).HasConversion<string>();
                    mb.Entity<Item>().Property(x => x.Moved).HasConversion(v => v + 100, v => v - 100);
                },
                optionsBuilderAction: b => b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    }

    public enum Kind { Small, Big }

    public class Item
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Number { get; set; }
        public int Text { get; set; }
        public int Moved { get; set; }
        public char Initial { get; set; } = 'i';
        public DateTimeOffset Sent { get; set; }
        public Guid Key { get; set; }
        public Kind Kind { get; set; }
        public decimal Price { get; set; }
        public DateTime Day { get; set; } = new(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    }
}
