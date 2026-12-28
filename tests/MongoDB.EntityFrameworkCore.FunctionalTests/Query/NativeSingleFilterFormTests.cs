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
/// Unrelated single forms of a filter or a projected value (#283). Every result is compared with LINQ to Objects over the same rows.
/// </summary>
public class NativeSingleFilterFormTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Item
    {
        public ObjectId Id { get; set; }
        public string Label { get; set; } = "";
        public int Rank { get; set; }
        public int Level { get; set; }
        public string Text { get; set; } = "";
        public string? MaybeText { get; set; }
        public bool Flag { get; set; }
        public bool Other { get; set; }
        public bool? Maybe { get; set; }
        public bool? Perhaps { get; set; }
        public Guid Code { get; set; }
        public DateTimeOffset Sent { get; set; }
        public List<int> Nums { get; set; } = [];
        public List<int> AsText { get; set; } = [];
        public byte[] Bytes { get; set; } = [];
        public Size Plain { get; set; }
        public Size AsLong { get; set; }
        public Size? MaybeAsLong { get; set; }
        public Size AsName { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public enum Size : long
    {
        None,
        Small = 1,
        Large = 5
    }

    public class Part
    {
        public int Rank { get; set; }
        public int Other { get; set; }
        public bool Flag { get; set; }
        public string City { get; set; } = "";
        public string Nick { get; set; } = "";
    }

    private static readonly Action<ModelBuilder> Model = mb => mb.Entity<Item>(b =>
    {
        b.Property(x => x.AsLong).HasConversion<long>();
        b.Property(x => x.MaybeAsLong).HasConversion<long>();
        b.Property(x => x.AsName).HasConversion<string>();
        b.Property(x => x.AsText).HasBsonRepresentation(BsonType.String);
        b.OwnsMany(x => x.Parts, p => p.Property(x => x.Flag).HasConversion(v => v ? "Y" : "N", v => v == "Y"));
    });

    private static readonly Guid G1 = new("11111111-1111-1111-1111-111111111111");
    // In summer, so that local time is not UTC on more machines.
    private static readonly DateTime Instant = new(2026, 7, 4, 10, 30, 0, DateTimeKind.Utc);

    private static readonly Item[] Rows =
    [
        Row("a", 1, 5, "a", null, true, false, null, null, [1, 2, 3], [8, 9, 8], Q(3, 1, true, "Paris", "Pa"), Q(1, 3, false, "Rome", "me")),
        Row("b", 2, 2, "b", "bc", false, false, null, true, [], [], Q(1, 3, true, "Oslo", "sl")),
        Row("c", 0, 9, "abc", "abc", false, true, true, false, [0], [8]),
        Row("d", -1, 1, "zz", "", true, true, false, false, [3, 1, 2], [9], Q(5, 5, false, "Bonn", "Bonn"), Q(0, 0, false, "", "")),
        Row("e", 3, 0, "", " ", false, false, false, null, [1, 1, 5, 1], [0, 8], Q(9, 1, true, "x", ""), Q(8, 1, true, "y", "z")),
        Row("f", 4, 4, "bc", "q", false, true, null, false, [-1, 0], [1, 2, 3])
    ];

    // Not readonly, so that EF sends them as query parameters.
    private static List<int> _ints = [1, 2, 3];
    private static bool _yes = true;
    private static bool _no = false;
    private static string _captured = "abc";
    private static object _boxed = (byte)8;
    private static Guid _guid = G1;
    private static int _two = 2;
    private static int _five = 5;
    private static DateTime _unspecified = new(2026, 7, 4, 10, 30, 0);
    private static DateTime? _maybeUnspecified = new(2026, 7, 4, 10, 30, 0);

    private static readonly Dictionary<string, Expression<Func<Item, bool>>> Predicates = new()
    {
        ["(bool? | bool) == true"] = x => (x.Maybe | x.Flag) == true,
        ["(bool? | bool) == false"] = x => (x.Maybe | x.Flag) == false,
        ["(bool? | bool) != true"] = x => (x.Maybe | x.Flag) != true,
        ["(bool? | bool) == null"] = x => (x.Maybe | x.Flag) == null,
        ["not (bool? | bool) == true"] = x => !((x.Maybe | x.Flag) == true),
        ["(bool? & bool) == true"] = x => (x.Maybe & x.Other) == true,
        ["(bool? & bool) == false"] = x => (x.Maybe & x.Other) == false,
        ["(bool? & bool?) == null"] = x => (x.Maybe & x.Perhaps) == null,
        ["(bool? | bool?) == true"] = x => (x.Maybe | x.Perhaps) == true,
        ["(bool | (bool?)bool) == true"] = x => (x.Flag | (bool?)x.Other) == true,
        ["(bool? | bool) == parameter"] = x => (x.Maybe | x.Flag) == _yes,
        ["(bool? | bool) ?? false"] = x => (x.Maybe | x.Flag) ?? false,
        ["(bool? ^ bool) == true"] = x => (x.Maybe ^ x.Flag) == true,

        ["not (count of parameter && field)"] = x => !(_ints.Count(i => i > x.Rank) == 2 && x.Text == "a"),
        ["not (count of parameter || field)"] = x => !(_ints.Count(i => i > x.Rank) == 2 || x.Text == "b"),
        ["not (computed && field)"] = x => !(x.Rank + 1 > 2 && x.Text != "bc"),
        ["not (field > field || field)"] = x => !(x.Rank > x.Level || x.Text == "a"),
        ["not (parameter || field)"] = x => !(_no || x.Rank > 0),
        ["not (true parameter && field)"] = x => !(_yes && x.Rank > 0),
        ["not (parameter && (field || computed))"] = x => !(_yes && (x.Rank > 2 || x.Rank + x.Level == 6)),
        ["not (nullable text && computed)"] = x => !(x.MaybeText == "bc" && x.Rank * 2 == 4),
        ["not parameter"] = x => !_no,

        ["Any StartsWith a field"] = x => x.Parts.Any(p => p.City.StartsWith(p.Nick)),
        ["Any EndsWith a field"] = x => x.Parts.Any(p => p.City.EndsWith(p.Nick)),
        ["All Contains a field"] = x => x.Parts.All(p => p.City.Contains(p.Nick)),

        ["parameter Contains field"] = x => _captured.Contains(x.Text),
        ["parameter StartsWith field"] = x => _captured.StartsWith(x.Text),
        ["parameter EndsWith field"] = x => _captured.EndsWith(x.Text),
        ["not parameter Contains field"] = x => !_captured.Contains(x.Text),
        ["constant Contains field"] = x => "abc".Contains(x.Text),
        ["parameter Contains guarded nullable field"] = x => x.MaybeText != null && _captured.Contains(x.MaybeText),

        ["TakeWhile Count"] = x => x.Nums.TakeWhile(n => n < 2).Count() == 1,
        ["TakeWhile Contains"] = x => x.Nums.TakeWhile(n => n < 3).Contains(2),
        ["TakeWhile parameter"] = x => x.Nums.TakeWhile(n => n < _two).Any(),
        ["SkipWhile Count"] = x => x.Nums.SkipWhile(n => n < 2).Count() == 2,
        ["SkipWhile Any"] = x => x.Nums.SkipWhile(n => n != 1).Any(n => n > 2),
        ["not SkipWhile Any"] = x => !x.Nums.SkipWhile(n => n == 1).Any(),
        ["SkipWhile TakeWhile"] = x => x.Nums.SkipWhile(n => n > 1).TakeWhile(n => n < 3).Count() == 2,
        ["DefaultIfEmpty Max"] = x => x.Nums.DefaultIfEmpty().Max() == 0,
        ["DefaultIfEmpty value Min"] = x => x.Nums.DefaultIfEmpty(7).Min() == 7,
        ["DefaultIfEmpty Count"] = x => x.Nums.DefaultIfEmpty().Count() == 1,
        ["DefaultIfEmpty Contains"] = x => x.Nums.DefaultIfEmpty(_two).Contains(2),

        ["representation Skip Contains"] = x => x.AsText.Skip(1).Contains(8),
        ["representation Count predicate"] = x => x.AsText.Count(n => n > 1) == 2,
        ["representation Contains"] = x => x.AsText.Contains(9),
        ["representation Max"] = x => x.AsText.Count > 0 && x.AsText.Max() == 9,
        ["representation Any predicate"] = x => x.AsText.Any(n => n > 8),

        ["ints Count Equals object"] = x => x.Nums.Count(n => n.Equals((object)_two)) == 1,

        ["UtcDateTime == utc constant"] = x => x.Sent.UtcDateTime == new DateTime(2026, 7, 4, 10, 30, 0, DateTimeKind.Utc),
        ["UtcDateTime == unspecified constant"] = x => x.Sent.UtcDateTime == new DateTime(2026, 7, 4, 10, 30, 0),
        ["UtcDateTime > unspecified constant"] = x => x.Sent.UtcDateTime > new DateTime(2026, 7, 4, 10, 30, 0),

        ["UtcDateTime == unspecified parameter"] = x => x.Sent.UtcDateTime == _unspecified,
        ["unspecified nullable parameter < UtcDateTime"] = x => _maybeUnspecified < x.Sent.UtcDateTime,

        ["tuple with a computed member"] = x => new Tuple<Guid, int>(_guid, x.Rank + 0) == new Tuple<Guid, int>(_guid, 1) || x.Label == "a",
        ["Any converted bool and computed"] = x => x.Parts.Any(p => p.Flag && p.Rank > p.Other),
        ["not All not converted bool and computed"] = x => !x.Parts.All(p => !p.Flag && p.Rank > p.Other),
        ["All converted bool or computed"] = x => x.Parts.All(p => p.Flag || p.Rank + 1 > p.Other),
        ["Count converted bool"] = x => x.Parts.Count(p => p.Flag) == 1,

        ["cast of a long enum"] = x => (int)x.Plain == _five,
        ["cast of a long enum stored by a converter"] = x => (int)x.AsLong == _five,
        ["cast of a long enum stored by a converter, relational"] = x => (int)x.AsLong > 1,
        ["cast of a long enum stored by a converter, two fields"] = x => (int)x.AsLong == x.Level,
        ["cast of a nullable long enum stored by a converter"] = x => (int?)x.MaybeAsLong < 5,
        ["not cast of a nullable long enum stored by a converter"] = x => !((int?)x.MaybeAsLong == 5),
        ["(bool?)bool ?? constant"] = x => (bool?)x.Flag ?? true,

        ["not IsNullOrWhiteSpace"] = x => !string.IsNullOrWhiteSpace(x.MaybeText),
        ["not IsNullOrEmpty"] = x => !string.IsNullOrEmpty(x.MaybeText),
        ["bool? ?? false"] = x => x.Maybe ?? false,
        ["not (bool? ?? true)"] = x => !(x.Maybe ?? true),
        ["checked cast of a computed value"] = x => checked((byte)(x.Level + 1)) == 6,
        ["checked cast against a field"] = x => checked((byte)x.Level) > x.Rank,
        ["bool ^ bool"] = x => x.Flag ^ x.Other,
        ["converted ?: "] = x => x.Parts.Any(p => p.Rank > 4 ? p.Flag : p.Other > 2),
        ["checked cast"] = x => checked((byte)x.Level) >= 5,
        ["Equals object null"] = x => x.Maybe.Equals(null)
    };

    public static TheoryData<string> Names => [.. Predicates.Keys];

    [Theory, MemberData(nameof(Names))]
    public void Filters_like_linq_to_objects(string name)
    {
        var predicate = Predicates[name];
        using var db = Seed(Predicates.Keys.ToList().IndexOf(name));

        // A tuple == is by reference in memory, and by value in a query.
        var expected = name.StartsWith("tuple")
            ? ["a"]
            : Rows.Where(predicate.Compile()).Select(x => x.Label).ToList();
        Assert.Equal(expected, Labels());

        RemoveNulls(db);
        Assert.Equal(expected, Labels());

        List<string> Labels()
            => db.Entities.AsNoTracking().Where(predicate).Select(x => x.Label).AsEnumerable().OrderBy(l => l).ToList();
    }

    [Fact]
    public void Items_of_a_byte_array_are_refused_with_the_reason()
    {
        using var db = Seed(2000);
        Expression<Func<Item, bool>>[] predicates =
        [
            x => x.Bytes.Contains((byte)9),
            x => x.Bytes.Any(b => b == 9),
            x => x.Bytes.Count(b => b.Equals(_boxed)) == 2
        ];
        foreach (var predicate in predicates)
        {
            var exception = Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Where(predicate).ToList());
            Assert.Contains("The items of a byte[] can't be read by a MongoDB query", exception.Message);
        }
    }

    [Fact]
    public void Cast_of_an_enum_stored_as_its_name_is_refused()
    {
        using var db = Seed(2003);
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Where(x => (int)x.AsName == _five).ToList());
    }

    // The clock time and the UTC time of a DateTimeOffset have no time zone, and a value sent for them would be taken as local time. That
    // gives the right answer on a machine whose local time is UTC, so the refusal is what can be tested.
    [Fact]
    public void Contains_over_a_date_of_a_DateTimeOffset_is_refused()
    {
        using var db = Seed(2004);
        var value = new DateTime(2026, 7, 4, 12, 30, 0);
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Select(x => x.Sent.DateTime).Contains(value));
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Select(x => x.Sent.Date).Contains(value));
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Select(x => x.Sent.UtcDateTime).Contains(value));
    }

#if !EF8
    // .NET throws for a value that doesn't fit, where a bulk operation would delete or overwrite its document.
    [Fact]
    public void Checked_narrowing_cast_is_refused_in_a_bulk_operation()
    {
        using var db = Seed(2005);
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Where(x => checked((byte)x.Level) > 5).ExecuteDelete());
        Assert.ThrowsAny<InvalidOperationException>(
            () => db.Entities.ExecuteUpdate(s => s.SetProperty(x => x.Rank, x => checked((byte)x.Level))));
        Assert.Equal(Rows.Length, db.Entities.Count());
    }
#endif

    [Fact]
    public void Unchecked_narrowing_cast_is_refused()
    {
        using var db = Seed(2001);
        // It wraps in .NET, and the server has no conversion that does.
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Where(x => unchecked((byte)x.Level) >= 5).ToList());
    }

    private static readonly Dictionary<string, Func<IQueryable<Item>, object?>> Queries = new()
    {
        ["array in anonymous type"] = q => q.Select(x => new { x.Label, Both = new[] { x.Rank, x.Level } }).AsEnumerable()
            .Select(x => x.Label + string.Join(",", x.Both)).ToList(),
        ["array of a constant and a field in anonymous type"] = q => q.Select(x => new { x.Label, Both = new[] { 7, x.Level } }).AsEnumerable()
            .Select(x => x.Label + string.Join(",", x.Both)).ToList(),
        ["array of computed values in anonymous type"] = q => q.Select(x => new { x.Label, Both = new[] { x.Rank + 1, x.Level * 2 } }).AsEnumerable()
            .Select(x => x.Label + string.Join(",", x.Both)).ToList(),
        ["array of strings in anonymous type"] = q => q.Select(x => new { x.Label, Both = new[] { x.Text, x.MaybeText } }).AsEnumerable()
            .Select(x => x.Label + string.Join(",", x.Both)).ToList(),
        ["list in anonymous type"] = q => q.Select(x => new { x.Label, Both = new List<int> { x.Rank, x.Level } }).AsEnumerable()
            .Select(x => x.Label + string.Join(",", x.Both)).ToList(),
        ["bare array"] = q => q.Select(x => new[] { x.Rank, x.Level }).AsEnumerable().Select(x => string.Join(",", x)).ToList(),
        ["Contains over concatenation"] = q => q.Select(x => x.Text + "!").Contains("bc!"),
        ["Contains over concatenation, no match"] = q => q.Select(x => x.Text + "!").Contains("bc"),
        ["Contains over concatenation, null"] = q => q.Select(x => x.Text + "!").Contains(null),
        ["Contains over arithmetic"] = q => q.Select(x => x.Rank + x.Level).Contains(6),
        ["Contains over arithmetic, no match"] = q => q.Select(x => x.Rank + x.Level).Contains(60),
        ["Contains over arithmetic, parameter"] = q => q.Where(x => x.Rank > 0).Select(x => x.Rank * 2).Contains(_two),
        ["Contains over arithmetic after Take"] = q => q.Select(x => x.Rank + x.Level).Take(1).Contains(4),
        ["Contains over arithmetic in Take"] = q => q.Select(x => x.Rank + x.Level).Take(2).Contains(4),
        ["Contains over arithmetic after Skip"] = q => q.Select(x => x.Rank + x.Level).Skip(1).Contains(6),
        ["Count of a converted bool"] = q => q.Select(x => x.Parts.Count(p => p.Flag)).ToList(),
        ["Count of a negated converted bool"] = q => q.Select(x => x.Parts.Count(p => !p.Flag)).ToList(),
        ["TakeWhile"] = q => q.Select(x => x.Nums.TakeWhile(n => n < 3).ToList()).AsEnumerable().Select(x => string.Join(",", x)).ToList(),
        ["SkipWhile"] = q => q.Select(x => x.Nums.SkipWhile(n => n < 3).ToList()).AsEnumerable().Select(x => string.Join(",", x)).ToList(),
        ["Sum over DefaultIfEmpty"] = q => q.Select(x => x.Nums.DefaultIfEmpty(5).Sum()).ToList()
    };

    public static TheoryData<string> QueryNames => [.. Queries.Keys];

    [Theory, MemberData(nameof(QueryNames))]
    public void Answers_like_linq_to_objects(string name)
    {
        var query = Queries[name];
        using var db = Seed(1000 + Queries.Keys.ToList().IndexOf(name));

        Assert.Equal(query(Rows.AsQueryable()), query(db.Entities.AsNoTracking().OrderBy(x => x.Label)));

        RemoveNulls(db);
        Assert.Equal(query(Rows.AsQueryable()), query(db.Entities.AsNoTracking().OrderBy(x => x.Label)));
    }

    [Fact]
    public void Representation_of_a_list_does_not_change_how_its_items_are_stored()
    {
        using var db = Seed(2002);
        var stored = Documents(db).Find(new BsonDocument("Label", "a")).Single();

        Assert.All(stored["AsText"].AsBsonArray, item => Assert.Equal(BsonType.Int32, item.BsonType));
    }

    private IMongoCollection<BsonDocument> Documents(SingleEntityDbContext<Item> db)
        => database.MongoDatabase.GetCollection<BsonDocument>(db.Model.FindEntityType(typeof(Item))!.GetCollectionName());

    // A null member may also be missing, which must not change an answer.
    private void RemoveNulls(SingleEntityDbContext<Item> db)
    {
        foreach (var member in new[] { nameof(Item.MaybeText), nameof(Item.Maybe), nameof(Item.Perhaps), nameof(Item.MaybeAsLong) })
            Documents(db).UpdateMany(new BsonDocument(member, BsonNull.Value), new BsonDocument("$unset", new BsonDocument(member, 1)));
    }

    private SingleEntityDbContext<Item> Seed(int index)
    {
        var collection = database.NewCollection<Item>("SingleFilterForm" + index);
        SingleEntityDbContext<Item> Create()
            => SingleEntityDbContext.Create(
                collection,
                modelBuilderAction: Model,
                optionsBuilderAction: b =>
                {
                    b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                    new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
                });

        using (var db = Create())
        {
            db.Entities.AddRange(Rows);
            db.SaveChanges();
        }

        return Create();
    }

    private static Item Row(
        string label, int rank, int level, string text, string? maybeText, bool flag, bool other, bool? maybe, bool? perhaps,
        List<int> nums, byte[] bytes, params Part[] parts)
        => new()
        {
            Id = ObjectId.GenerateNewId(),
            Label = label,
            Rank = rank,
            Level = level,
            Text = text,
            MaybeText = maybeText,
            Flag = flag,
            Other = other,
            Maybe = maybe,
            Perhaps = perhaps,
            Code = rank == 1 ? G1 : Guid.Empty,
            Sent = new DateTimeOffset(Instant).AddHours(rank - 1).ToOffset(TimeSpan.FromHours(2)),
            Nums = nums,
            AsText = bytes.Select(b => (int)b).ToList(),
            Bytes = bytes,
            Plain = (Size)level,
            AsLong = (Size)level,
            MaybeAsLong = maybe is null ? null : (Size)level,
            AsName = (Size)level,
            Parts = parts.ToList()
        };

    private static Part Q(int rank, int other, bool flag, string city, string nick)
        => new() { Rank = rank, Other = other, Flag = flag, City = city, Nick = nick };
}
