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

using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A comparison of a stored <see cref="DateTimeOffset"/> is made wherever it stands. The range beside an exact comparison, which is for an index only,
/// is left out of an aggregation expression; a comparison that looks like one isn't (#678).
/// </summary>
public class DateTimeOffsetInConditionTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTimeOffset At = new(2020, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SameInstant = At.ToOffset(TimeSpan.FromHours(5));
    private static readonly DateTimeOffset Later = At.AddTicks(1);

    private static Trip[] Rows()
        =>
        [
            new() { Id = 1, Flag = true, Sent = At, Place = new() { At = At, City = "Oslo", Maybe = At }, Other = new() { At = SameInstant, City = "Oslo", Maybe = SameInstant } },
            new() { Id = 2, Flag = true, Sent = Later, Place = new() { At = Later, City = "Oslo", Maybe = At }, Other = new() { At = At, City = "Oslo", Maybe = At } },
            new() { Id = 3, Flag = false, Sent = SameInstant, Place = new() { At = SameInstant, City = "Oslo", Maybe = SameInstant }, Other = new() { At = At, City = "Rome" } },
            new() { Id = 4, Flag = false, Sent = Later, Place = new() { At = At, City = "Oslo" }, Other = new() { At = At, City = "Oslo" } },
            new() { Id = 5, Flag = true, Sent = At, Place = new() { At = At, City = "Rome", Maybe = At }, Other = new() { At = Later, City = "Rome", Maybe = At } }
        ];

    public static TheoryData<bool> Offsets => [true, false];

    [Theory]
    [MemberData(nameof(Offsets))]
    public void Equals_with_a_boxed_value_is_compared_in_every_position(bool sameOffset)
    {
        object boxed = sameOffset ? At : SameInstant;

        Check(t => t.Sent.Equals(boxed));
        Check(t => !t.Sent.Equals(boxed));
        Check(t => t.Flag ? t.Sent.Equals(boxed) : false);
        Check(t => t.Flag ? false : t.Sent.Equals(boxed));
        Check(t => !(t.Flag ? t.Sent.Equals(boxed) : false));
        Check(t => t.Flag ? !t.Sent.Equals(boxed) : t.Sent.Equals(boxed));
        Check(t => t.Sent.Equals(boxed) || t.Id == 4);
    }

    [Fact]
    public void Equals_with_a_boxed_value_of_another_type_or_null_is_false()
    {
        foreach (var boxed in new object?[] { At.UtcDateTime, "text", null })
        {
            Check(t => t.Sent.Equals(boxed));
            Check(t => !t.Sent.Equals(boxed));
            Check(t => t.Flag ? t.Sent.Equals(boxed) : false);
            Check(t => t.Flag ? !t.Sent.Equals(boxed) : false);
        }
    }

    [Fact]
    public void Equals_with_a_boxed_value_is_selected()
    {
        object boxed = SameInstant;
        using var db = CreateContext(Seed());

        Assert.Equal(
            [true, false, true, false, true],
            db.Entities.OrderBy(t => t.Id).Select(t => new { Same = t.Sent.Equals(boxed) }).AsEnumerable().Select(t => t.Same));
    }

    [Theory]
    [MemberData(nameof(Offsets))]
    public void A_complex_value_with_a_captured_one(bool sameOffset)
    {
        var at = sameOffset ? At : SameInstant;
        var place = new Place { At = at, City = "Oslo", Maybe = at };
        var withNull = new Place { At = at, City = "Oslo" };

        Check(t => t.Place == place, t => Same(t.Place, place));
        Check(t => t.Place != place, t => !Same(t.Place, place));
        Check(t => !(t.Place == place), t => !Same(t.Place, place));
        Check(t => t.Place.Equals(place), t => Same(t.Place, place));
        Check(t => t.Flag ? t.Place == place : false, t => t.Flag && Same(t.Place, place));
        Check(t => t.Flag ? false : t.Place == place, t => !t.Flag && Same(t.Place, place));
        Check(t => t.Flag ? t.Place != place : false, t => t.Flag && !Same(t.Place, place));
        Check(t => !(t.Flag ? t.Place == place : false), t => !(t.Flag && Same(t.Place, place)));
        Check(t => t.Flag == (t.Place == place), t => t.Flag == Same(t.Place, place));

        Check(t => t.Place == withNull, t => Same(t.Place, withNull));
        Check(t => t.Place != withNull, t => !Same(t.Place, withNull));
        Check(t => t.Flag ? false : t.Place == withNull, t => !t.Flag && Same(t.Place, withNull));
    }

    [Fact]
    public void A_complex_value_is_compared_in_a_projection()
    {
        var place = new Place { At = SameInstant, City = "Oslo", Maybe = SameInstant };
        using var db = CreateContext(Seed());
        var trips = db.Entities.OrderBy(t => t.Id);

        Assert.Equal([true, false, true, false, false], trips.Select(t => t.Place == place).ToList());
        Assert.Equal([1, 2, 1, 2, 2], trips.Select(t => t.Place == place ? 1 : 2).ToList());
        Assert.Equal([1, 2, 2, 1, 2], trips.Select(t => t.Id == 4 || t.Place == t.Other ? 1 : 2).ToList());
    }

    [Fact]
    public void A_complex_value_with_one_that_the_query_makes()
    {
        var at = SameInstant;

        Check(t => t.Place == new Place { At = at, City = "Oslo", Maybe = at }, t => t.Id is 1 or 3);
        Check(t => t.Flag ? t.Place == new Place { At = at, City = "Oslo", Maybe = at } : false, t => t.Id == 1);
        Check(t => t.Place == new Place { At = at, City = "Oslo", Maybe = null }, t => t.Id == 4);
    }

    [Fact]
    public void Two_stored_complex_values()
    {
        Check(t => t.Place == t.Other, t => Same(t.Place, t.Other));
        Check(t => t.Place != t.Other, t => !Same(t.Place, t.Other));
        Check(t => t.Flag ? t.Place == t.Other : false, t => t.Flag && Same(t.Place, t.Other));
        Check(t => !(t.Flag ? t.Place == t.Other : false), t => !(t.Flag && Same(t.Place, t.Other)));
    }

    [Fact]
    public void A_missing_member_equals_null()
    {
        var collection = Seed();
        collection.Raw.UpdateOne(new BsonDocument("_id", 4), new BsonDocument("$unset", new BsonDocument("Place.Maybe", 1)));
        var withNull = new Place { At = At, City = "Oslo" };
        using var db = CreateContext(collection);

        Assert.Equal([4], Ids(db.Entities.Where(t => t.Place == withNull)));
        Assert.Equal([1, 2, 3, 5], Ids(db.Entities.Where(t => t.Place != withNull)));
        Assert.Equal([4], Ids(db.Entities.Where(t => t.Flag ? false : t.Place == withNull)));
        Assert.Equal([1, 2, 3, 5], Ids(db.Entities.Where(t => !(t.Flag ? false : t.Place == withNull))));
    }

    [Fact]
    public void Equals_with_a_boxed_value_never_matches_a_document_without_the_property()
    {
        var collection = Seed();
        collection.Raw.UpdateOne(new BsonDocument("_id", 1), new BsonDocument("$unset", new BsonDocument { { "Sent", 1 }, { "Mark", 1 } }));
        using var db = CreateContext(collection);

        foreach (var boxed in new object?[] { "text", null })
        {
            Assert.Equal([], Ids(db.Entities.Where(t => t.Sent.Equals(boxed))));
            Assert.Equal([], Ids(db.Entities.Where(t => t.Flag ? t.Sent.Equals(boxed) : false)));
            Assert.Equal([1, 2, 3, 4, 5], Ids(db.Entities.Where(t => !t.Sent.Equals(boxed))));
            Assert.Equal([], Ids(db.Entities.Where(t => t.Mark.Equals(boxed))));
            Assert.Equal([], Ids(db.Entities.Where(t => t.Flag ? t.Mark.Equals(boxed) : false)));
            Assert.Equal([1, 2, 3, 4, 5], Ids(db.Entities.Where(t => !t.Mark.Equals(boxed))));
        }
    }

    [Fact]
    public void A_date_that_is_stored_in_another_form_equals_neither_null_nor_another_date()
    {
        var collection = Seed();
        foreach (var (id, maybe) in new (int, BsonValue)[] { (1, new BsonDateTime(At.UtcDateTime)), (4, new BsonArray { At.Ticks, 0 }) })
        {
            collection.Raw.UpdateOne(
                new BsonDocument("_id", id),
                new BsonDocument("$set", new BsonDocument
                {
                    { "Place.Maybe", maybe },
                    { "Other.Maybe", new BsonDateTime(Later.UtcDateTime.AddDays(1)) }
                }));
        }

        var withNull = new Place { At = At, City = "Oslo" };
        using var db = CreateContext(collection);

        Assert.Equal([], Ids(db.Entities.Where(t => t.Place == withNull)));
        Assert.Equal([], Ids(db.Entities.Where(t => t.Id > 0 ? t.Place == withNull : false)));
        Assert.Equal([1, 2, 3, 4, 5], Ids(db.Entities.Where(t => t.Id > 0 ? t.Place != withNull : false)));
        Assert.Equal([], Ids(db.Entities.Where(t => t.Place == t.Other)));
        Assert.Equal([1, 2, 3, 4, 5], Ids(db.Entities.Where(t => t.Place != t.Other)));
    }

    [Fact]
    public void An_element_of_an_owned_collection()
    {
        var collection = database.NewCollection<Tour>(prefix: Guid.NewGuid().ToString("N"));
        using var db = SingleEntityDbContext.Create(collection, mb => mb.Entity<Tour>().OwnsMany(t => t.Stops));
        var place = new Place { At = SameInstant, City = "Oslo", Maybe = SameInstant };
        db.Entities.AddRange(
            new Tour { Id = 1, Stops = [Stop(At), Stop(Later)] },
            new Tour { Id = 2, Stops = [Stop(Later)] },
            new Tour { Id = 3, Stops = [] });
        db.SaveChanges();

        Assert.Equal([1], Ids(db.Entities.Where(t => t.Stops.Any(s => s.At == place.At))));
        Assert.Equal([2, 3], Ids(db.Entities.Where(t => !t.Stops.Any(s => s.At == place.At))));
        Assert.Equal([2, 3], Ids(db.Entities.Where(t => t.Stops.All(s => s.At != place.At))));
        Assert.Equal([1], Ids(db.Entities.Where(t => t.Stops.Count > 0 ? t.Stops.Any(s => s.At == place.At) : false)));

        Assert.Equal([1], Ids(db.Entities.Where(t => t.Stops.Any(s => s.Place == place))));
        Assert.Equal([2, 3], Ids(db.Entities.Where(t => !t.Stops.Any(s => s.Place == place))));
        Assert.Equal([2, 3], Ids(db.Entities.Where(t => t.Stops.All(s => s.Place != place))));
        Assert.Equal([3], Ids(db.Entities.Where(t => t.Stops.All(s => s.Place == place))));
        Assert.Equal([1], Ids(db.Entities.Where(t => t.Stops.Count(s => s.Place == place) == 1)));

        static Stop Stop(DateTimeOffset at)
            => new() { At = at, Place = new() { At = at, City = "Oslo", Maybe = at } };

        static List<int> Ids(IQueryable<Tour> query)
            => query.Select(t => t.Id).AsEnumerable().Order().ToList();
    }

    [Fact]
    public void A_range_for_an_index_stays_beside_the_exact_comparison()
    {
        object boxed = At;
        var place = new Place { At = At, City = "Oslo", Maybe = At };
        var queries = new Dictionary<string, Expression<Func<Trip, bool>>>
        {
            ["Sent"] = t => t.Sent == SameInstant,
            ["Sent "] = t => t.Sent.Equals(boxed),
            ["Place.At"] = t => t.Place == place
        };

        foreach (var (path, predicate) in queries)
        {
            var mql = Mql(q => q.Where(predicate));
            Assert.Contains($"\"{path.Trim()}\" : {{ \"$gte\" : {{ \"DateTime\"", mql);
            Assert.Contains("\"$lte\" : { \"DateTime\"", mql);
            Assert.Contains($"${path.Trim()}.Ticks", mql);
        }
    }

#if !EF8
    [Fact]
    public void ExecuteDelete_deletes_only_what_the_comparison_matches()
    {
        object boxed = SameInstant;
        var place = new Place { At = SameInstant, City = "Oslo", Maybe = SameInstant };

        Deletes([1, 5], t => t.Flag ? t.Sent.Equals(boxed) : false);
        Deletes([3], t => t.Flag ? false : t.Sent.Equals(boxed));
        Deletes([2, 3, 4], t => !(t.Flag ? t.Sent.Equals(boxed) : false));
        Deletes([1, 3, 5], t => t.Sent.Equals(boxed));
        Deletes([1], t => t.Flag ? t.Place == place : false);
        Deletes([2, 5], t => t.Flag ? t.Place != place : false);
        Deletes([1, 3], t => t.Place == place);

        void Deletes(int[] ids, Expression<Func<Trip, bool>> predicate, [CallerArgumentExpression(nameof(predicate))] string? text = null)
        {
            using var db = CreateContext(Seed());
            db.Entities.Where(predicate).ExecuteDelete();
            var left = Ids(db.Entities);
            Assert.True(Rows().Select(t => t.Id).Except(ids).SequenceEqual(left), $"{text}: left {string.Join(',', left)}");
        }
    }

    [Fact]
    public void ExecuteUpdate_updates_only_what_the_comparison_matches()
    {
        object boxed = SameInstant;
        var place = new Place { At = SameInstant, City = "Oslo", Maybe = SameInstant };
        using var db = CreateContext(Seed());

        db.Entities.Where(t => t.Flag ? t.Sent.Equals(boxed) : false).ExecuteUpdate(s => s.SetProperty(t => t.Mark, 1));
        Assert.Equal([1, 5], Ids(db.Entities.Where(t => t.Mark == 1)));

        db.Entities.Where(t => t.Flag ? false : t.Place == place).ExecuteUpdate(s => s.SetProperty(t => t.Mark, 2));
        Assert.Equal([3], Ids(db.Entities.Where(t => t.Mark == 2)));

        db.Entities.ExecuteUpdate(s => s.SetProperty(t => t.Mark, t => t.Sent.Equals(boxed) ? 3 : 4));
        Assert.Equal([1, 3, 5], Ids(db.Entities.Where(t => t.Mark == 3)));
        Assert.Equal([2, 4], Ids(db.Entities.Where(t => t.Mark == 4)));
    }
#endif

#if !EF8 && !EF9
    [Theory]
    [MemberData(nameof(Offsets))]
    public void An_element_of_a_complex_collection(bool sameOffset)
    {
        var at = sameOffset ? At : SameInstant;
        var place = new Place { At = at, City = "Oslo", Maybe = at };
        var collection = database.NewCollection<Tour>(prefix: Guid.NewGuid().ToString("N"));
        using var db = SingleEntityDbContext.Create(
            collection, mb => mb.Entity<Tour>().ComplexCollection(t => t.Stops, s => s.ComplexProperty(x => x.Place)));
        db.Entities.AddRange(
            new Tour { Id = 1, Stops = [new() { At = At, Place = new() { At = At, City = "Oslo", Maybe = At } }] },
            new Tour { Id = 2, Stops = [new() { At = Later, Place = new() { At = Later, City = "Oslo", Maybe = At } }] },
            new Tour { Id = 3, Stops = [new() { At = At, Place = new() { At = At, City = "Rome", Maybe = At } }] },
            new Tour { Id = 4, Stops = [] });
        db.SaveChanges();
        collection.Raw.UpdateOne(new BsonDocument("_id", 3), new BsonDocument("$push", new BsonDocument("Stops", BsonNull.Value)));
        var stop = new Stop { At = at, Place = place };

        Assert.Equal([1], Ids(db.Entities.Where(t => t.Stops.Contains(stop))));
        Assert.Equal([2, 3, 4], Ids(db.Entities.Where(t => !t.Stops.Contains(stop))));
        Assert.Equal([1], Ids(db.Entities.Where(t => t.Stops.Any(s => s == stop))));
        Assert.Equal([2, 3, 4], Ids(db.Entities.Where(t => t.Stops.All(s => s != stop))));
        Assert.Equal([1], Ids(db.Entities.Where(t => t.Stops.Any(s => s.Place == place))));
        Assert.Equal([2, 3, 4], Ids(db.Entities.Where(t => !t.Stops.Any(s => s.Place == place))));
        Assert.Equal([1], Ids(db.Entities.Where(t => t.Id < 3 ? t.Stops.Contains(stop) : false)));

        static List<int> Ids(IQueryable<Tour> query)
            => query.Select(t => t.Id).AsEnumerable().Order().ToList();
    }
#endif

    private static bool Same(Place left, Place right)
        => left.At == right.At && left.City == right.City && left.Maybe == right.Maybe;

    private static List<int> Ids(IQueryable<Trip> query)
        => query.Select(t => t.Id).AsEnumerable().Order().ToList();

    private void Check(Expression<Func<Trip, bool>> predicate, [CallerArgumentExpression(nameof(predicate))] string? text = null)
        => Check(predicate, predicate.Compile(), text);

    private void Check(
        Expression<Func<Trip, bool>> predicate, Func<Trip, bool> meaning, [CallerArgumentExpression(nameof(predicate))] string? text = null)
    {
        using var db = CreateContext(_shared ??= Seed());
        var expected = Rows().Where(meaning).Select(t => t.Id).ToList();
        var actual = Ids(db.Entities.Where(predicate));
        Assert.True(expected.SequenceEqual(actual), $"{text}: expected {string.Join(',', expected)}, got {string.Join(',', actual)}");
    }

    private string Mql(Func<IQueryable<Trip>, IQueryable<Trip>> query)
    {
        var messages = new List<string>();
        using var db = CreateContext(_shared ??= Seed(), messages.Add);
        _ = query(db.Entities).ToList();
        return messages.Single(m => m.Contains("aggregate(["));
    }

    private TestCollection<Trip>? _shared;

    private TestCollection<Trip> Seed()
    {
        var collection = database.NewCollection<Trip>(prefix: Guid.NewGuid().ToString("N"));
        using var db = CreateContext(collection);
        db.Entities.AddRange(Rows());
        db.SaveChanges();
        return collection;
    }

    private static SingleEntityDbContext<Trip> CreateContext(TestCollection<Trip> collection, Action<string>? log = null)
        => SingleEntityDbContext.Create(collection, mb => mb.Entity<Trip>(e =>
        {
            e.ComplexProperty(t => t.Place);
            e.ComplexProperty(t => t.Other);
        }), optionsBuilderAction: b =>
        {
            if (log != null)
                b.LogTo(log, [DbLoggerCategory.Database.Command.Name]).EnableSensitiveDataLogging();

            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        });

    public class Trip
    {
        public int Id { get; set; }
        public bool Flag { get; set; }
        public int Mark { get; set; }
        public DateTimeOffset Sent { get; set; }
        public Place Place { get; set; } = null!;
        public Place Other { get; set; } = null!;
    }

    // The attribute is how a property of an owned type is made a complex one.
    [ComplexType]
    public class Place
    {
        public DateTimeOffset At { get; set; }
        public string City { get; set; } = null!;
        public DateTimeOffset? Maybe { get; set; }
    }

    public class Tour
    {
        public int Id { get; set; }
        public List<Stop> Stops { get; set; } = [];
    }

    public class Stop
    {
        public DateTimeOffset At { get; set; }
        public Place Place { get; set; } = null!;
    }
}
