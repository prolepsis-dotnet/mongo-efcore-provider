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

#if EF10 || EF11

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.ComplexTypes;

/// <summary>
/// Filters over an optional complex property: a member of a nullable struct's <c>Value</c>, and a comparison of a value that can't be
/// compared member by member with a variable that is null.
/// </summary>
[XUnitCollection("QueryTests")]
public class ComplexTypeOptionalFilterTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public struct Spot
    {
        public int Rank { get; set; }
        public int? Score { get; set; }
        public string? Label { get; set; }
        public Inner In { get; set; }
    }

    public struct Inner
    {
        public int Depth { get; set; }
    }

    // The same members as Spot, in a class: an optional struct must be filtered as an optional class is.
    public class Place
    {
        public int Rank { get; set; }
        public int? Score { get; set; }
        public string? Label { get; set; }
        public Inner In { get; set; }
    }

    public class Tag
    {
        public string Text { get; set; } = null!;
    }

    // Can't be compared with an instance, because of the collection.
    public class Box
    {
        public string City { get; set; } = null!;
        public List<Tag> Tags { get; set; } = [];
        public Spot? At { get; set; }
    }

    public class Item
    {
        public Spot? At { get; set; }
        public Place? Cl { get; set; }
    }

    public class Holder
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = null!;
        public Spot? Pin { get; set; }
        public Place? Class { get; set; }
        public Box? Box { get; set; }
        public int N { get; set; }
        public List<Item> Many { get; set; } = [];
    }

    private static void Configure(ModelBuilder mb)
    {
        mb.Entity<Holder>().ComplexProperty(h => h.Pin).ComplexProperty<Inner>("In");
        mb.Entity<Holder>().ComplexCollection(h => h.Many, m => { m.ComplexProperty(x => x.At).ComplexProperty<Inner>("In"); m.ComplexProperty(x => x.Cl, c => c.ComplexProperty(s => s.In)); });
        mb.Entity<Holder>().ComplexProperty(h => h.Class, p => p.ComplexProperty(s => s.In));
        mb.Entity<Holder>().ComplexProperty(h => h.Box, b =>
        {
            b.ComplexCollection(x => x.Tags);
            b.ComplexProperty(x => x.At).ComplexProperty<Inner>("In");
        });
    }

    private TestCollection<Holder> Seed(string name)
    {
        var collection = database.NewCollection<Holder>(TemporaryDatabaseFixtureBase.CreateCollectionName(name) + Guid.NewGuid().ToString("N")[..8]);
        collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName).InsertMany(
        [
            Row("a-missing", null),
            Row("b-null", BsonNull.Value),
            Row("c-one", Spot(1, 10, "x", 5)),
            Row("d-two", Spot(2, null, null, 6)),
            Row("e-three", Spot(3, 30, "y", 7))
        ]);
        return collection;

        static BsonDocument Spot(int rank, int? score, string? label, int depth) => new()
        {
            { "Rank", rank },
            { "Score", score is { } s ? s : BsonNull.Value },
            { "Label", label is null ? BsonNull.Value : label },
            { "In", new BsonDocument("Depth", depth) }
        };

        static BsonDocument Row(string name, BsonValue? spot)
        {
            var row = new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", name }, { "N", 0 } };
            if (spot != null)
            {
                row["Pin"] = spot;
                row["Class"] = spot;
                row["Many"] = new BsonArray { new BsonDocument { { "At", spot }, { "Cl", spot } }, BsonNull.Value };
                row["Box"] = spot.IsBsonNull
                    ? spot
                    : new BsonDocument { { "City", name }, { "Tags", new BsonArray { new BsonDocument("Text", "t") } }, { "At", spot } };
            }

            return row;
        }
    }

    private static SingleEntityDbContext<Holder> Context(TestCollection<Holder> collection)
        => SingleEntityDbContext.Create(collection, Configure, null, b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
        });

    private static string Names(IQueryable<Holder> query)
        => string.Join(",", query.AsNoTracking().Select(h => h.Name).ToList().Order(StringComparer.Ordinal).Select(n => n[..1]));

    private static string List<T>(IQueryable<T> query)
        => string.Join(",", query.ToList().Select(v => v?.ToString() ?? "null"));

    private static readonly int Two = 2;

    // Each shape over the struct, over `Box.At` (a struct below an optional class), and over the class.
    public static readonly Dictionary<string, (Func<IQueryable<Holder>, string> Pin, Func<IQueryable<Holder>, string> At,
        Func<IQueryable<Holder>, string> Class, string Expected)> Shapes = new()
    {
        ["equal"] = (q => Names(q.Where(h => h.Pin!.Value.Rank == 1)), q => Names(q.Where(h => h.Box!.At!.Value.Rank == 1)),
            q => Names(q.Where(h => h.Class!.Rank == 1)), "c"),
        ["guarded"] = (q => Names(q.Where(h => h.Pin != null && h.Pin.Value.Rank == 1)),
            q => Names(q.Where(h => h.Box!.At.HasValue && h.Box.At.Value.Rank == 1)),
            q => Names(q.Where(h => h.Class != null && h.Class.Rank == 1)), "c"),
        ["parameter"] = (q => { var two = Two; return Names(q.Where(h => h.Pin!.Value.Rank == two)); },
            q => { var two = Two; return Names(q.Where(h => h.Box!.At!.Value.Rank == two)); },
            q => { var two = Two; return Names(q.Where(h => h.Class!.Rank == two)); }, "d"),
        // An absent value has no rank, so it isn't less than 3, and it isn't 1.
        ["less"] = (q => Names(q.Where(h => h.Pin!.Value.Rank < 3)), q => Names(q.Where(h => h.Box!.At!.Value.Rank < 3)),
            q => Names(q.Where(h => h.Class!.Rank < 3)), "c,d"),
        ["computed_less"] = (q => Names(q.Where(h => h.Pin!.Value.Rank + 1 < 4)), q => Names(q.Where(h => h.Box!.At!.Value.Rank + 1 < 4)),
            q => Names(q.Where(h => h.Class!.Rank + 1 < 4)), "c,d"),
        ["not_equal"] = (q => Names(q.Where(h => h.Pin!.Value.Rank != 1)), q => Names(q.Where(h => h.Box!.At!.Value.Rank != 1)),
            q => Names(q.Where(h => h.Class!.Rank != 1)), "a,b,d,e"),
        ["not_less"] = (q => Names(q.Where(h => !(h.Pin!.Value.Rank < 3))), q => Names(q.Where(h => !(h.Box!.At!.Value.Rank < 3))),
            q => Names(q.Where(h => !(h.Class!.Rank < 3))), "a,b,e"),
        ["nullable_member"] = (q => Names(q.Where(h => h.Pin != null && h.Pin.Value.Score == null)),
            q => Names(q.Where(h => h.Box!.At != null && h.Box.At.Value.Score == null)),
            q => Names(q.Where(h => h.Class != null && h.Class.Score == null)), "d"),
        ["nullable_member_value"] = (q => Names(q.Where(h => h.Pin!.Value.Score!.Value > 10)),
            q => Names(q.Where(h => h.Box!.At!.Value.Score!.Value > 10)), q => Names(q.Where(h => h.Class!.Score!.Value > 10)), "e"),
        ["string_member"] = (q => Names(q.Where(h => h.Pin!.Value.Label!.StartsWith("x"))),
            q => Names(q.Where(h => h.Box!.At!.Value.Label!.StartsWith("x"))),
            q => Names(q.Where(h => h.Class!.Label!.StartsWith("x"))), "c"),
        ["nested_struct"] = (q => Names(q.Where(h => h.Pin!.Value.In.Depth > 5)), q => Names(q.Where(h => h.Box!.At!.Value.In.Depth > 5)),
            q => Names(q.Where(h => h.Class!.In.Depth > 5)), "d,e"),
        ["contains"] = (q => Names(q.Where(h => new[] { 1, 3 }.Contains(h.Pin!.Value.Rank))),
            q => Names(q.Where(h => new[] { 1, 3 }.Contains(h.Box!.At!.Value.Rank))),
            q => Names(q.Where(h => new[] { 1, 3 }.Contains(h.Class!.Rank))), "c,e"),
        // Where the value is absent both sides are null, and equal.
        ["two_members"] = (q => Names(q.Where(h => h.Pin!.Value.Rank * 10 == h.Pin.Value.Score)),
            q => Names(q.Where(h => h.Box!.At!.Value.Rank * 10 == h.Box.At.Value.Score)),
            q => Names(q.Where(h => h.Class!.Rank * 10 == h.Class.Score)), "a,b,c,e"),
        ["order"] = (q => List(q.OrderByDescending(h => h.Pin!.Value.Rank).ThenBy(h => h.Name).Select(h => h.Name)),
            q => List(q.OrderByDescending(h => h.Box!.At!.Value.Rank).ThenBy(h => h.Name).Select(h => h.Name)),
            q => List(q.OrderByDescending(h => h.Class!.Rank).ThenBy(h => h.Name).Select(h => h.Name)), "e-three,d-two,c-one,a-missing,b-null"),
        ["count"] = (q => q.Count(h => h.Pin!.Value.Rank > 1).ToString(), q => q.Count(h => h.Box!.At!.Value.Rank > 1).ToString(),
            q => q.Count(h => h.Class!.Rank > 1).ToString(), "2"),
        ["select_present"] = (q => List(q.Where(h => h.Pin != null).OrderBy(h => h.Name).Select(h => h.Pin!.Value.Rank)),
            q => List(q.Where(h => h.Box!.At != null).OrderBy(h => h.Name).Select(h => h.Box!.At!.Value.Rank)),
            q => List(q.Where(h => h.Class != null).OrderBy(h => h.Name).Select(h => h.Class!.Rank)), "1,2,3"),
        ["select_member"] = (q => List(q.Where(h => h.Pin != null).OrderBy(h => h.Name).Select(h => new { h.Name, R = h.Pin!.Value.Rank })),
            q => List(q.Where(h => h.Box!.At != null).OrderBy(h => h.Name).Select(h => new { h.Name, R = h.Box!.At!.Value.Rank })),
            q => List(q.Where(h => h.Class != null).OrderBy(h => h.Name).Select(h => new { h.Name, R = h.Class!.Rank })), "{ Name = c-one, R = 1 },{ Name = d-two, R = 2 },{ Name = e-three, R = 3 }"),
        ["select_nullable"] = (q => List(q.OrderBy(h => h.Name).Select(h => h.Pin!.Value.Score)),
            q => List(q.OrderBy(h => h.Name).Select(h => h.Box!.At!.Value.Score)),
            q => List(q.OrderBy(h => h.Name).Select(h => h.Class!.Score)), "null,null,10,null,30"),
        ["select_computed"] = (q => List(q.OrderBy(h => h.Name).Select(h => h.Pin!.Value.Rank > 1)),
            q => List(q.OrderBy(h => h.Name).Select(h => h.Box!.At!.Value.Rank > 1)),
            q => List(q.OrderBy(h => h.Name).Select(h => h.Class!.Rank > 1)), "False,False,False,True,True"),
        ["distinct"] = (q => List(q.Where(h => h.Pin != null).Select(h => h.Pin!.Value.Rank).Distinct().OrderBy(r => r)),
            q => List(q.Where(h => h.Box!.At != null).Select(h => h.Box!.At!.Value.Rank).Distinct().OrderBy(r => r)),
            q => List(q.Where(h => h.Class != null).Select(h => h.Class!.Rank).Distinct().OrderBy(r => r)), "1,2,3"),
        ["max"] = (q => q.Max(h => h.Pin!.Value.Rank).ToString(), q => q.Max(h => h.Box!.At!.Value.Rank).ToString(),
            q => q.Max(h => h.Class!.Rank).ToString(), "3"),
        ["sum"] = (q => q.Sum(h => h.Pin!.Value.Rank).ToString(), q => q.Sum(h => h.Box!.At!.Value.Rank).ToString(),
            q => q.Sum(h => h.Class!.Rank).ToString(), "6"),
    };

    public static TheoryData<string> ShapeNames => [.. Shapes.Keys];

    [Theory]
    [MemberData(nameof(ShapeNames))]
    public void Member_of_a_nullable_struct_Value_reads_as_a_member_of_an_optional_class(string shape)
    {
        var collection = Seed("StructValue" + shape);
        var (pin, at, @class, expected) = Shapes[shape];

        foreach (var run in new[] { pin, at, @class })
        {
            using var db = Context(collection);
            Assert.Equal(expected, run(db.Entities));
        }
    }

    [Fact]
    public void Projected_member_of_an_absent_struct_throws()
    {
        using var db = Context(Seed(nameof(Projected_member_of_an_absent_struct_throws)));

        Assert.Throws<InvalidOperationException>(() => db.Entities.Select(h => h.Pin!.Value.Rank).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Entities.Select(h => h.Box!.At!.Value.Rank).ToList());
    }

    [Fact]
    public void Client_method_over_a_member_of_an_absent_value_throws()
    {
        using var db = Context(Seed(nameof(Client_method_over_a_member_of_an_absent_value_throws)));

        Assert.Equal("2,4,6", List(db.Entities.Where(h => h.Class != null).OrderBy(h => h.Name).Select(h => Twice(h.Class!.Rank))));
        Assert.Equal("2,4,6", List(db.Entities.Where(h => h.Pin != null).OrderBy(h => h.Name).Select(h => Twice(h.Pin!.Value.Rank))));
        Assert.Throws<InvalidOperationException>(() => db.Entities.Select(h => Twice(h.Class!.Rank)).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Entities.Select(h => Twice(h.Pin!.Value.Rank)).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Entities.Select(h => Twice(h.Pin!.Value.In.Depth)).ToList());
    }

    [Fact]
    public void Member_of_a_nullable_struct_Value_in_a_condition_on_elements()
    {
        // Every row that has Many has a null element too.
        using var db = Context(Seed(nameof(Member_of_a_nullable_struct_Value_in_a_condition_on_elements)));

        Assert.Equal("c,d", Names(db.Entities.Where(h => h.Many.Any(m => m.At!.Value.Rank < 3))));
        Assert.Equal("b,c,d,e", Names(db.Entities.Where(h => h.Many.Any(m => m.At!.Value.Rank != 1))));
        Assert.Equal("a", Names(db.Entities.Where(h => h.Many.All(m => m.At!.Value.Rank < 3))));
    }

    [Fact]
    public void Bulk_operations_over_a_member_of_a_nullable_struct_Value()
    {
        using var db = Context(Seed(nameof(Bulk_operations_over_a_member_of_a_nullable_struct_Value)));

        // The value is missing where the struct is, and $set would remove the field.
        var refused = Assert.Throws<InvalidOperationException>(
            () => db.Entities.ExecuteUpdate(s => s.SetProperty(h => h.N, h => h.Pin!.Value.Rank)));
        Assert.Contains("optional complex property", refused.FullMessage());
        Assert.Throws<InvalidOperationException>(() => db.Entities.ExecuteUpdate(s => s.SetProperty(h => h.Pin!.Value.Rank, 7)));
        Assert.Equal("0,0,0,0,0", List(db.Entities.OrderBy(h => h.Name).Select(h => h.N)));

        Assert.Equal(5, db.Entities.ExecuteUpdate(s => s.SetProperty(h => h.N, h => (int?)h.Pin!.Value.Rank ?? -1)));
        Assert.Equal("-1,-1,1,2,3", List(db.Entities.OrderBy(h => h.Name).Select(h => h.N)));

        Assert.Equal(1, db.Entities.Where(h => h.Pin!.Value.Rank < 2).ExecuteDelete());
        Assert.Equal("a,b,d,e", Names(db.Entities));
    }

    [Fact]
    public void Value_with_a_collection_compared_with_a_null_variable()
    {
        using var db = Context(Seed(nameof(Value_with_a_collection_compared_with_a_null_variable)));
        Box? box = null;

        Assert.Equal("a,b", Names(db.Entities.Where(h => h.Box == box)));
        Assert.Equal("a,b", Names(db.Entities.Where(h => h.Box!.Equals(box))));
        Assert.Equal("c,d,e", Names(db.Entities.Where(h => h.Box != box)));
        Assert.Equal("c,d,e", Names(db.Entities.Where(h => !(h.Box == box))));
        Assert.Equal("a,b,c", Names(db.Entities.Where(h => h.Box == box || h.Name == "c-one")));
        Assert.Equal("d,e", Names(db.Entities.Where(h => !(h.Box == box || h.Name == "c-one"))));
        Assert.Equal("a,c,d,e", Names(db.Entities.Where(h => !(h.Box == box && h.Name != "a-missing"))));
        Assert.Equal("True,True,False,False,False", List(db.Entities.OrderBy(h => h.Name).Select(h => h.Box == box)));
        Assert.False(db.Entities.All(h => h.Box == box));
        Assert.Equal(2, db.Entities.Where(h => h.Box == box).ExecuteDelete());
        Assert.Equal("c,d,e", Names(db.Entities));
    }

    [Fact]
    public void Value_with_a_collection_compared_with_a_variable_is_refused_when_it_is_not_null()
    {
        using var db = Context(Seed(nameof(Value_with_a_collection_compared_with_a_variable_is_refused_when_it_is_not_null)));
        Box? box = null;
        string Equal() => Names(db.Entities.Where(h => h.Box == box));

        // One query, so that the second execution uses the cached plan.
        Assert.Equal("a,b", Equal());
        box = new Box { City = "c-one" };
        Assert.Contains("can't be compared with a value that isn't null", Assert.Throws<NativeTranslationNotSupportedException>(Equal).Message);
        Assert.Throws<NativeTranslationNotSupportedException>(() => Names(db.Entities.Where(h => h.Box != box)));
        Assert.Throws<InvalidOperationException>(() => db.Entities.Where(h => h.Box != box).ExecuteDelete());
        Assert.Equal("a,b,c,d,e", Names(db.Entities));
        box = null;
        Assert.Equal("a,b", Equal());
    }

    [Fact]
    public void HasValue_is_selected_and_a_whole_struct_value_or_join_key_is_refused()
    {
        var collection = Seed(nameof(HasValue_is_selected_and_a_whole_struct_value_or_join_key_is_refused));
        using var db = Context(collection);

        Assert.Equal([false, false, true, true, true], db.Entities.OrderBy(h => h.Name).Select(h => h.Pin!.HasValue).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Select(h => h.Pin!.Value).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Entities.Join(db.Entities, a => a.Pin!.Value.Rank, b => b.N, (a, b) => a.Name).ToList());
    }

    [Fact]
    public void Negated_condition_that_compares_a_value_with_a_variable()
    {
        using var db = Context(Seed(nameof(Negated_condition_that_compares_a_value_with_a_variable)));
        Place? place = null;
        string NotEqualNorNamed(string name) => Names(db.Entities.Where(h => !(h.Class == place || h.Name == name)));

        Assert.Equal("d,e", NotEqualNorNamed("c-one"));
        place = new Place { Rank = 1, Score = 10, Label = "x", In = new Inner { Depth = 5 } };
        Assert.Equal("a,b,e", NotEqualNorNamed("d-two"));
        Assert.Equal("b,d,e", NotEqualNorNamed("a-missing"));
        Assert.Equal("c", Names(db.Entities.Where(h => !(h.Class != place || h.Name == "d-two"))));
        Assert.Equal("a,b,d,e", Names(db.Entities.Where(h => !(h.Class == place && h.N == 0))));
    }

    // ── Members that aren't stored as their type's default ──────────────────────────────────────────────────────

    public struct Coded
    {
        public string? Label { get; set; }
        public int? Score { get; set; }
        public int Cents { get; set; }
        public int Num { get; set; }
        public int? NumN { get; set; }
        public string? Key { get; set; }
        public DateTime When { get; set; }
        public Sub Sub { get; set; }
        public List<Tag> Tags { get; set; }
    }

    public class CodedClass
    {
        public string? Label { get; set; }
        public int? Score { get; set; }
        public int Cents { get; set; }
        public int Num { get; set; }
        public int? NumN { get; set; }
        public string? Key { get; set; }
        public DateTime When { get; set; }
        public Sub Sub { get; set; } = null!;
        public List<Tag> Tags { get; set; } = [];
    }

    public class Sub
    {
        public string City { get; set; } = null!;
        public int Id { get; set; }
        public override string ToString() => $"{City}/{Id}";
    }

    public class CodedHolder
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = null!;
        public int Top { get; set; }
        public Coded? Pin { get; set; }
        public CodedClass? Class { get; set; }
    }

    private static readonly ValueConverter<int, int> Hundredths = new(v => v * 100, v => v / 100);

    private static void ConfigureCoded(ModelBuilder mb)
    {
        mb.Entity<CodedHolder>().Property(h => h.Top).HasConversion(Hundredths);
        Members(mb.Entity<CodedHolder>().ComplexProperty(h => h.Pin));
        Members(mb.Entity<CodedHolder>().ComplexProperty(h => h.Class));

        static void Members(ComplexPropertyBuilder b)
        {
            b.Property<string>("Label").HasConversion(new ValueConverter<string, string>(v => "p:" + v, v => v.Substring(2)));
            b.Property<int?>("Score").HasConversion(new ValueConverter<int, int>(v => v * 100, v => v / 100));
            b.Property<int>("Cents").HasConversion(Hundredths);
            b.Property<int>("Num").HasConversion<string>();
            b.Property<int?>("NumN").HasConversion<string>();
            b.Property<string?>("Key").Metadata.SetBsonRepresentation(BsonType.ObjectId, null, null);
            b.Property<DateTime>("When").Metadata.SetDateTimeKind(DateTimeKind.Local);
            var sub = b.ComplexProperty<Sub>("Sub");
            sub.Property<string>("City").HasConversion(new ValueConverter<string, string>(v => "p:" + v, v => v.Substring(2)));
            sub.Property<string>("City").Metadata.SetElementName("c");
            sub.Property<int>("Id").Metadata.SetElementName("number");
            b.ComplexCollection<List<Tag>, Tag>("Tags").Property<string>("Text").Metadata.SetElementName("t");
        }
    }

    private const string KeyText = "507f1f77bcf86cd799439011";

    public static readonly Dictionary<string, (Func<IQueryable<CodedHolder>, string> Pin, Func<IQueryable<CodedHolder>, string> Class, string Expected)>
        CodedShapes = new()
        {
            ["label"] = (q => List(q.Select(h => h.Pin!.Value.Label)), q => List(q.Select(h => h.Class!.Label)), "x"),
            ["label_member"] = (q => List(q.Select(h => new { h.Name, L = h.Pin!.Value.Label })), q => List(q.Select(h => new { h.Name, L = h.Class!.Label })),
                "{ Name = a, L = x }"),
            ["label_entity"] = (q => List(q.AsNoTracking().Select(h => new { h, L = h.Pin!.Value.Label }).ToList().Select(x => x.L).AsQueryable()),
                q => List(q.AsNoTracking().Select(h => new { h, L = h.Class!.Label }).ToList().Select(x => x.L).AsQueryable()), "x"),
            ["label_distinct"] = (q => List(q.Select(h => h.Pin!.Value.Label).Distinct()), q => List(q.Select(h => h.Class!.Label).Distinct()), "x"),
            ["label_first"] = (q => q.Select(h => h.Pin!.Value.Label).First()!, q => q.Select(h => h.Class!.Label).First()!, "x"),
            ["label_filter"] = (q => List(q.Where(h => h.Pin!.Value.Label == "x").Select(h => h.Name)),
                q => List(q.Where(h => h.Class!.Label == "x").Select(h => h.Name)), "a"),
            ["score"] = (q => List(q.Select(h => h.Pin!.Value.Score)), q => List(q.Select(h => h.Class!.Score)), "3"),
            ["score_value"] = (q => List(q.Select(h => h.Pin!.Value.Score!.Value)), q => List(q.Select(h => h.Class!.Score!.Value)), "3"),
            ["cents"] = (q => List(q.Select(h => h.Pin!.Value.Cents)), q => List(q.Select(h => h.Class!.Cents)), "4"),
            ["cents_member"] = (q => List(q.Select(h => new { h.Name, C = h.Pin!.Value.Cents })), q => List(q.Select(h => new { h.Name, C = h.Class!.Cents })),
                "{ Name = a, C = 4 }"),
            ["cents_entity"] = (q => List(q.AsNoTracking().Select(h => new { h, C = h.Pin!.Value.Cents }).ToList().Select(x => x.C).AsQueryable()),
                q => List(q.AsNoTracking().Select(h => new { h, C = h.Class!.Cents }).ToList().Select(x => x.C).AsQueryable()), "4"),
            ["cents_distinct"] = (q => List(q.Select(h => h.Pin!.Value.Cents).Distinct()), q => List(q.Select(h => h.Class!.Cents).Distinct()), "4"),
            ["num"] = (q => List(q.Select(h => h.Pin!.Value.Num)),
                q => List(q.Select(h => h.Class!.Num)), "5"),
            ["num_distinct"] = (q => List(q.Select(h => h.Pin!.Value.Num).Distinct()),
                q => List(q.Select(h => h.Class!.Num).Distinct()), "5"),
            ["num_long"] = (q => List(q.Select(h => (long)h.Pin!.Value.Num)),
                q => List(q.Select(h => (long)h.Class!.Num)), "5"),
            ["num_there_and_back"] = (q => List(q.Select(h => (int)(long)h.Pin!.Value.Num)),
                q => List(q.Select(h => (int)(long)h.Class!.Num)), "5"),
            ["num_there_and_back_distinct"] = (q => List(q.Select(h => (int)(long)h.Pin!.Value.Num).Distinct()),
                q => List(q.Select(h => (int)(long)h.Class!.Num).Distinct()), "5"),
            ["num_nullable"] = (q => List(q.Select(h => (int)h.Pin!.Value.NumN!)),
                q => List(q.Select(h => (int)h.Class!.NumN!)), "6"),
            ["num_nullable_distinct"] = (q => List(q.Select(h => (int)h.Pin!.Value.NumN!).Distinct()),
                q => List(q.Select(h => (int)h.Class!.NumN!).Distinct()), "6"),
            ["num_nullable_value_distinct"] = (q => List(q.Select(h => h.Pin!.Value.NumN!.Value).Distinct()),
                q => List(q.Select(h => h.Class!.NumN!.Value).Distinct()), "6"),
            ["num_nullable_member"] = (q => List(q.Select(h => new { V = (int)h.Pin!.Value.NumN! }).Distinct()),
                q => List(q.Select(h => new { V = (int)h.Class!.NumN! }).Distinct()), "{ V = 6 }"),
            ["cents_distinct_member"] = (q => List(q.Select(h => new { h.Name, C = h.Pin!.Value.Cents }).Distinct()),
                q => List(q.Select(h => new { h.Name, C = h.Class!.Cents }).Distinct()), "{ Name = a, C = 4 }"),
            ["cents_distinct_take"] = (q => List(q.Select(h => h.Pin!.Value.Cents).Distinct().Take(3)),
                q => List(q.Select(h => h.Class!.Cents).Distinct().Take(3)), "4"),
            ["cents_distinct_select"] = (q => List(q.Select(h => new { h.Name, C = h.Pin!.Value.Cents }).Distinct().Select(x => x.C)),
                q => List(q.Select(h => new { h.Name, C = h.Class!.Cents }).Distinct().Select(x => x.C)), "4"),
            ["cents_distinct_first"] = (q => q.Select(h => h.Pin!.Value.Cents).Distinct().First().ToString(),
                q => q.Select(h => h.Class!.Cents).Distinct().First().ToString(), "4"),
            ["cents_distinct_union"] = (q => List(q.Select(h => h.Pin!.Value.Cents).Distinct().Union(q.Select(h => h.Pin!.Value.Cents))),
                q => List(q.Select(h => h.Class!.Cents).Distinct().Union(q.Select(h => h.Class!.Cents))), "4"),
            ["union_cents_distinct"] = (q => List(q.Select(h => new { C = h.Top }).Union(q.Select(h => new { C = h.Pin!.Value.Cents }).Distinct())),
                q => List(q.Select(h => new { C = h.Top }).Union(q.Select(h => new { C = h.Class!.Cents }).Distinct())), "{ C = 4 }"),
            ["cents_nullable"] = (q => List(q.Select(h => (int?)h.Pin!.Value.Cents)), q => List(q.Select(h => (int?)h.Class!.Cents)), "4"),
            ["cents_object"] = (q => List(q.Select(h => (object)h.Pin!.Value.Cents)), q => List(q.Select(h => (object)h.Class!.Cents)), "4"),
            ["cents_union"] = (q => List(q.Select(h => h.Pin!.Value.Cents).Union(q.Select(h => h.Pin!.Value.Cents))),
                q => List(q.Select(h => h.Class!.Cents).Union(q.Select(h => h.Class!.Cents))), "4"),
            ["cents_group"] = (q => List(q.GroupBy(h => h.Pin!.Value.Cents).Select(g => g.Key)), q => List(q.GroupBy(h => h.Class!.Cents).Select(g => g.Key)), "4"),
            ["cents_join"] = (q => List(q.Join(q, a => a.Id, b => b.Id, (a, b) => b.Pin!.Value.Cents)),
                q => List(q.Join(q, a => a.Id, b => b.Id, (a, b) => b.Class!.Cents)), "4"),
            ["label_join"] = (q => List(q.Join(q, a => a.Id, b => b.Id, (a, b) => new { a.Name, b.Pin!.Value.Label })),
                q => List(q.Join(q, a => a.Id, b => b.Id, (a, b) => new { a.Name, b.Class!.Label })), "{ Name = a, Label = x }"),
            ["sub_join"] = (q => List(q.Join(q, a => a.Id, b => b.Id, (a, b) => new { a.Name, b.Pin!.Value.Sub })),
                q => List(q.Join(q, a => a.Id, b => b.Id, (a, b) => new { a.Name, b.Class!.Sub })), "{ Name = a, Sub = x/7 }"),
            ["key"] = (q => List(q.Select(h => h.Pin!.Value.Key)), q => List(q.Select(h => h.Class!.Key)), KeyText),
            ["when_kind"] = (q => List(q.Select(h => h.Pin!.Value.When).ToList().Select(w => w.Kind).AsQueryable()),
                q => List(q.Select(h => h.Class!.When).ToList().Select(w => w.Kind).AsQueryable()), "Local"),
            ["sub_member"] = (q => List(q.Select(h => h.Pin!.Value.Sub.City)), q => List(q.Select(h => h.Class!.Sub.City)), "x"),
            ["sub"] = (q => List(q.Select(h => h.Pin!.Value.Sub)), q => List(q.Select(h => h.Class!.Sub)), "x/7"),
            ["sub_in_member"] = (q => List(q.Select(h => new { h.Name, S = h.Pin!.Value.Sub })), q => List(q.Select(h => new { h.Name, S = h.Class!.Sub })),
                "{ Name = a, S = x/7 }"),
            ["sub_beside_entity"] = (q => List(q.AsNoTracking().Select(h => new { h, S = h.Pin!.Value.Sub }).ToList().Select(x => x.S).AsQueryable()),
                q => List(q.AsNoTracking().Select(h => new { h, S = h.Class!.Sub }).ToList().Select(x => x.S).AsQueryable()), "x/7"),
            ["tags"] = (q => string.Join(",", q.Select(h => h.Pin!.Value.Tags).ToList().Single().Select(t => t.Text)),
                q => string.Join(",", q.Select(h => h.Class!.Tags).ToList().Single().Select(t => t.Text)), "one,two"),
        };

    public static TheoryData<string> CodedShapeNames => [.. CodedShapes.Keys];

    [Fact]
    public void Converted_member_of_an_absent_value_throws()
    {
        var collection = database.NewCollection<CodedHolder>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(Converted_member_of_an_absent_value_throws)) + Guid.NewGuid().ToString("N")[..8]);
        collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName).InsertMany(
        [
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "a" } },
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "b" }, { "Pin", BsonNull.Value }, { "Class", BsonNull.Value } }
        ]);
        using var db = CodedContext(collection);

        foreach (var name in new[] { "a", "b" })
        {
            var rows = db.Entities.Where(h => h.Name == name);
            Assert.Throws<InvalidOperationException>(() => rows.Select(h => h.Pin!.Value.Cents).ToList());
            Assert.Throws<InvalidOperationException>(() => rows.Select(h => h.Class!.Cents).ToList());
            Assert.Throws<InvalidOperationException>(() => rows.Select(h => h.Pin!.Value.Cents).Distinct().ToList());
            Assert.Throws<InvalidOperationException>(() => rows.Select(h => h.Class!.Cents).Distinct().ToList());
            Assert.Throws<InvalidOperationException>(() => rows.GroupBy(h => h.Pin!.Value.Cents).Select(g => g.Key).ToList());
            Assert.Throws<InvalidOperationException>(() => rows.Select(h => Twice(h.Pin!.Value.Cents)).ToList());
            Assert.Throws<InvalidOperationException>(() => rows.Select(h => Twice(h.Class!.Cents)).ToList());
            Assert.Throws<InvalidOperationException>(() => rows.Select(h => new { h, C = h.Class!.Cents }).ToList());
            Assert.Equal(-1, rows.Select(h => h.Class != null ? Twice(h.Class.Cents) : -1).Single());
            Assert.Null(rows.Select(h => (int?)h.Class!.Cents).Single());
            Assert.Null(rows.Select(h => (int?)(h.Class!.Cents + 1)).Single());
            Assert.Null(rows.Select(h => (int?)(h.Pin!.Value.Cents + 1)).Single());
            Assert.Null(rows.Select(h => h.Pin!.Value.Label).Single());
            Assert.Null(rows.Select(h => (int?)h.Pin!.Value.Cents).Single());
            Assert.Null(rows.Select(h => h.Pin!.Value.Score).Single());
        }
    }

    private static int Twice(int value) => value * 2;

    // Over a stored form that the converter changes, the server would answer with the wrong rows.
    [Fact]
    public void Filter_or_order_over_the_stored_form_is_refused()
    {
        var collection = database.NewCollection<CodedHolder>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(Filter_or_order_over_the_stored_form_is_refused)));
        using var db = CodedContext(collection, MongoQueryProvider.NativeOnly);

        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Where(h => h.Class!.Label!.StartsWith("x")).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Where(h => h.Pin!.Value.Label!.StartsWith("x")).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.Where(h => h.Pin!.Value.Cents < 5).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Entities.OrderBy(h => h.Pin!.Value.Cents).ToList());
    }

    [Fact]
    public void Checked_cast_of_a_member_in_a_Select_the_client_computes_stays_checked()
    {
        var collection = database.NewCollection<Holder>(
            TemporaryDatabaseFixtureBase.CreateCollectionName(nameof(Checked_cast_of_a_member_in_a_Select_the_client_computes_stays_checked)));
        collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName).InsertOne(
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "Name", "a" }, { "N", 0 }, { "Many", new BsonArray() },
                { "Class", new BsonDocument { { "Rank", 300 }, { "In", new BsonDocument("Depth", 1) } } }
            });
        using var db = Context(collection);

        Assert.Equal((byte?)44, db.Entities.Select(h => new { T = Twice(h.N), B = unchecked((byte?)h.Class!.Rank) }).Single().B);
        Assert.Throws<OverflowException>(() => db.Entities.Select(h => new { T = Twice(h.N), B = checked((byte?)h.Class!.Rank) }).ToList());
    }


    private static SingleEntityDbContext<CodedHolder> CodedContext(
        TestCollection<CodedHolder> collection, MongoQueryProvider mode = MongoQueryProvider.NativeOnly)
        => SingleEntityDbContext.Create(collection, ConfigureCoded, null, b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
        });

    [Theory]
    [MemberData(nameof(CodedShapeNames))]
    public void Member_of_a_nullable_struct_Value_is_read_as_it_is_mapped(string shape)
    {
        var collection = database.NewCollection<CodedHolder>(
            TemporaryDatabaseFixtureBase.CreateCollectionName("Coded" + shape) + Guid.NewGuid().ToString("N")[..8]);
        BsonDocument Stored() => new()
        {
            { "Label", "p:x" }, { "Score", 300 }, { "Cents", 400 }, { "Num", "5" }, { "NumN", "6" }, { "Key", ObjectId.Parse(KeyText) }, { "When", DateTime.UnixEpoch },
            { "Sub", new BsonDocument { { "c", "p:x" }, { "number", 7 } } },
            { "Tags", new BsonArray { new BsonDocument("t", "one"), new BsonDocument("t", "two") } }
        };
        collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName).InsertOne(
            new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Name", "a" }, { "Top", 400 }, { "Pin", Stored() }, { "Class", Stored() } });
        var (pin, @class, expected) = CodedShapes[shape];

        foreach (var run in new[] { pin, @class })
        {
            using var db = CodedContext(collection);
            Assert.Equal(expected, run(db.Entities));
        }
    }
}

#endif
