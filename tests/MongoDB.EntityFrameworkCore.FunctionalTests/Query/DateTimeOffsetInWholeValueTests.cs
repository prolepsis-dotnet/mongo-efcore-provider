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

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A <see cref="DateTimeOffset"/> is compared by its instant also as a member of an owned object, a tuple or a row that is compared as a whole (#675).
/// For a complex object, see <see cref="DateTimeOffsetInConditionTests"/>.
/// </summary>
public class DateTimeOffsetInWholeValueTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTimeOffset At = new(2020, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SameInstant = At.ToOffset(TimeSpan.FromHours(5));
    private static readonly DateTimeOffset Later = At.AddTicks(1);

    private static Trip[] Rows()
        =>
        [
            new() { Id = 1, Flag = true, Sent = At, Seen = SameInstant, Home = MakeSpot(At, At), Stops = [MakeSpot(At, At), MakeSpot(Later, null)] },
            new() { Id = 2, Flag = true, Sent = Later, Seen = At, Home = MakeSpot(Later, At), Stops = [MakeSpot(Later, At)] },
            new() { Id = 3, Flag = false, Sent = SameInstant, Seen = At, Home = MakeSpot(SameInstant, SameInstant), Stops = [MakeSpot(SameInstant, SameInstant)] },
            new() { Id = 4, Flag = false, Sent = At, Seen = null, Home = MakeSpot(At, null), Stops = [MakeSpot(SameInstant, null)] },
            new() { Id = 5, Flag = true, Sent = At, Seen = Later, Home = null, Stops = [] },
            new() { Id = 6, Flag = false, Sent = At, Seen = At, Home = MakeSpot(At, At, "Rome"), Stops = [MakeSpot(At, At, "Rome")] }
        ];

    public static TheoryData<bool> Offsets => [true, false];

    [Theory]
    [MemberData(nameof(Offsets))]
    public void An_owned_object(bool sameOffset)
    {
        var at = sameOffset ? At : SameInstant;
        var spot = MakeSpot(at, at);
        var withNull = MakeSpot(at, null);
        Spot? none = null;

        Assert.Multiple(
            () => Check([1, 3], t => t.Home == spot),
            () => Check([2, 4, 5, 6], t => t.Home != spot),
            () => Check([2, 4, 5, 6], t => !(t.Home == spot)),
            () => Check([1, 3], t => !(t.Home != spot)),
            () => Check([1], t => t.Flag ? t.Home == spot : false),
            () => Check([2, 5], t => t.Flag ? t.Home != spot : false),
            () => Check([1, 3, 5], t => t.Home == spot || t.Id == 5),
            () => Check([4], t => t.Home == withNull),
            () => Check([1, 2, 3, 5, 6], t => t.Home != withNull),
            () => Check([5], t => t.Home == none),
            () => Check([1, 2, 3, 4, 6], t => t.Home != none),
            () => Check([1, 3], t => t.Home == new Spot { At = at, Maybe = at, City = "Oslo" }),
            () => Check([4], t => t.Home == new Spot { At = at, Maybe = null, City = "Oslo" }),
            () => Check([2, 4, 5, 6], t => t.Home != new Spot { At = at, Maybe = at, City = "Oslo" }));
    }

    [Theory]
    [MemberData(nameof(Offsets))]
    public void An_element_of_an_owned_collection(bool sameOffset)
    {
        var at = sameOffset ? At : SameInstant;
        var spot = MakeSpot(at, at);
        var withNull = MakeSpot(at, null);

        Assert.Multiple(
            () => Check([1, 3], t => t.Stops.Contains(spot)),
            () => Check([2, 4, 5, 6], t => !t.Stops.Contains(spot)),
            () => Check([4], t => t.Stops.Contains(withNull)),
            () => Check([1, 3], t => t.Stops.Any(s => s == spot)),
            () => Check([2, 4, 5, 6], t => t.Stops.All(s => s != spot)),
            () => Check([3, 5], t => t.Stops.All(s => s == spot)),
            () => Check([1, 2, 4, 6], t => t.Stops.Any(s => s != spot)),
            () => Check([1, 2, 4, 6], t => !t.Stops.All(s => s == spot)),
            () => Check([3, 5], t => !t.Stops.Any(s => s != spot)),
            () => Check([1, 2, 3], t => t.Stops.Any(s => s == spot || s.At == Later)),
            () => Check([1, 3, 6], t => t.Stops.Contains(spot) || t.Id == 6),
            () => Check([1], t => t.Stops.Contains(spot) && t.Flag),
            () => Check([1, 3], t => t.Stops.Contains(new Spot { At = at, Maybe = at, City = "Oslo" })),
            () => Check([1, 3], t => t.Stops.Where(s => s.City == "Oslo").Contains(spot)),
            () => Check([2, 4, 5, 6], t => !t.Stops.Where(s => s.City == "Oslo").Contains(spot)));
    }

    [Theory]
    [MemberData(nameof(Offsets))]
    public void A_tuple(bool sameOffset)
    {
        var at = sameOffset ? At : SameInstant;
        DateTimeOffset? maybe = at;
        DateTimeOffset? none = null;

        Assert.Multiple(
            () => Check([1, 3, 4, 5, 6], t => new Tuple<DateTimeOffset>(t.Sent) == new Tuple<DateTimeOffset>(at)),
            () => Check([2], t => new Tuple<DateTimeOffset>(t.Sent) != new Tuple<DateTimeOffset>(at)),
            () => Check([1, 3, 4, 5, 6], t => new Tuple<DateTimeOffset>(at) == new Tuple<DateTimeOffset>(t.Sent)),
            () => Check([1, 5], t => new Tuple<DateTimeOffset, bool>(t.Sent, t.Flag) == new Tuple<DateTimeOffset, bool>(at, true)),
            () => Check([1, 2, 3, 6], t => new Tuple<DateTimeOffset?>(t.Seen) == new Tuple<DateTimeOffset?>(maybe)),
            () => Check([4], t => new Tuple<DateTimeOffset?>(t.Seen) == new Tuple<DateTimeOffset?>(none)),
            () => Check([1, 2, 3, 5, 6], t => new Tuple<DateTimeOffset?>(t.Seen) != new Tuple<DateTimeOffset?>(null)),
            () => Check([1, 3, 6], t => new Tuple<DateTimeOffset?>(t.Sent) == new Tuple<DateTimeOffset?>(t.Seen)),
            () => Check([2, 4, 5], t => new Tuple<DateTimeOffset?>(t.Sent) != new Tuple<DateTimeOffset?>(t.Seen)),
            () => Check([1, 3, 4, 5, 6], t => Tuple.Create(t.Sent) == Tuple.Create(at)),
            () => Check([1, 5], t => t.Flag ? new Tuple<DateTimeOffset>(t.Sent) == new Tuple<DateTimeOffset>(at) : false),
            () => Check([1, 3, 4, 6], t => new Tuple<DateTimeOffset?>(t.Home!.At) == new Tuple<DateTimeOffset?>(maybe)),
            () => Check([1, 2, 3, 4, 6], t => new Tuple<DateTimeOffset?>(t.Seen ?? t.Sent) == new Tuple<DateTimeOffset?>(maybe)));
    }

    [Fact]
    public void Two_objects_that_the_query_makes()
        => Assert.Multiple(
            () => Check([1, 3, 6], t => new { At = (DateTimeOffset?)t.Sent, t.Flag } == new { At = t.Seen, t.Flag }),
            () => Check([2, 4, 5], t => !(new { At = (DateTimeOffset?)t.Sent, t.Flag } == new { At = t.Seen, t.Flag })),
            () => Check([1, 3, 6], t => new { X = new { At = (DateTimeOffset?)t.Sent }, t.Id } == new { X = new { At = t.Seen }, t.Id }),
            () => Check([4], t => new { t.Seen } == new { Seen = (DateTimeOffset?)null }));

    [Fact]
    public void A_missing_field_equals_null_in_an_object_or_a_tuple()
    {
        string? none = null;
        var names = new[] { new { City = (string?)null }, new { City = (string?)"Paris" } };

        Assert.Multiple(
            () => Check([5], t => new { City = (string?)t.Home!.City } == new { City = (string?)null }),
            () => Check([6], t => new { City = (string?)t.Home!.City } == new { City = (string?)"Rome" }),
            () => Check([5], t => new Tuple<string?>(t.Home!.City) == new Tuple<string?>(none)),
            () => Check([5], t => names.Contains(new { City = (string?)t.Home!.City })),
            () => Check([1, 2, 3, 4, 6], t => !names.Contains(new { City = (string?)t.Home!.City })));
    }

    [Theory]
    [MemberData(nameof(Offsets))]
    public void A_tuple_or_an_anonymous_object_in_a_list(bool sameOffset)
    {
        var at = sameOffset ? At : SameInstant;
        var tuples = new List<Tuple<DateTimeOffset, bool>> { new(at, true), new(Later.AddDays(1), false) };
        var objects = new[] { new { Sent = at, Flag = true }, new { Sent = Later.AddDays(1), Flag = false } };

        Assert.Multiple(
            () => Check([1, 5], t => tuples.Contains(new Tuple<DateTimeOffset, bool>(t.Sent, t.Flag))),
            () => Check([2, 3, 4, 6], t => !tuples.Contains(new Tuple<DateTimeOffset, bool>(t.Sent, t.Flag))),
            () => Check([1, 5], t => objects.Contains(new { t.Sent, t.Flag })),
            () => Check([2, 3, 4, 6], t => !objects.Contains(new { t.Sent, t.Flag })));
    }

    [Theory]
    [MemberData(nameof(Offsets))]
    public void A_row_of_an_earlier_stage(bool sameOffset)
    {
        var at = sameOffset ? At : SameInstant;
        var row = new { Seen = (DateTimeOffset?)at, Flag = false };
        var nullRow = new { Seen = (DateTimeOffset?)null, Flag = false };
        var tuple = new Tuple<DateTimeOffset?, bool>(at, false);
        var noRow = true ? null : row;

        using var db = CreateContext(_shared ??= Seed());
        var rows = db.Entities.Select(t => new { t.Seen, t.Flag });

        Assert.Multiple(
            () => Assert.Equal(1, rows.Distinct().Count(r => r.Equals(row))),
            () => Assert.Equal(1, rows.Distinct().Count(r => r.Equals(new { Seen = (DateTimeOffset?)at, Flag = false }))),
            () => Assert.Equal(2, rows.Distinct().Count(r => !r.Equals(row) && !r.Equals(nullRow))),
            () => Assert.Equal(1, rows.Distinct().Count(r => r.Equals(nullRow))),
            () => Assert.Equal(0, rows.Distinct().Count(r => r.Equals(noRow))),
            () => Assert.Equal(1, db.Entities.Select(t => new Tuple<DateTimeOffset?, bool>(t.Seen, t.Flag)).Distinct().Count(r => r.Equals(tuple))));
    }

    [Fact]
    public void A_range_for_an_index_stays_beside_the_exact_comparison()
    {
        var spot = MakeSpot(SameInstant, null);

        var owned = Mql(t => t.Home == spot);
        Assert.Contains("\"Home.At\" : { \"$gte\" : { \"DateTime\"", owned);
        Assert.Contains("\"Home.City\" : { \"$eq\" : \"Oslo\" }", owned);

        var contains = Mql(t => t.Stops.Contains(spot));
        Assert.Contains("\"Stops\" : { \"$elemMatch\" : {", contains);
        Assert.Contains("\"At\" : { \"$gte\" : { \"DateTime\"", contains);
        Assert.Contains("\"City\" : { \"$eq\" : \"Oslo\" }", contains);
    }

#if !EF8
    [Fact]
    public void ExecuteDelete_and_ExecuteUpdate_write_only_what_the_comparison_matches()
    {
        var spot = MakeSpot(SameInstant, SameInstant);
        Expression<Func<Trip, bool>>[] conditions =
        [
            t => t.Home != spot, t => !t.Stops.Contains(spot), t => t.Stops.All(s => s != spot),
            t => !(new Tuple<DateTimeOffset?, string>(t.Home!.Maybe, t.Home.City) == new Tuple<DateTimeOffset?, string>(SameInstant, "Oslo")) || t.Id == 2
        ];

        foreach (var condition in conditions)
        {
            using var db = CreateContext(Seed());
            db.Entities.Where(condition).ExecuteUpdate(s => s.SetProperty(t => t.Mark, 1));
            Assert.Equal([2, 4, 5, 6], Ids(db.Entities.Where(t => t.Mark == 1)));
            db.Entities.Where(condition).ExecuteDelete();
            Assert.Equal([1, 3], Ids(db.Entities));
        }
    }
#endif

    private string Mql(Expression<Func<Trip, bool>> predicate)
    {
        var messages = new List<string>();
        using var db = CreateContext(_shared ??= Seed(), messages.Add);
        _ = db.Entities.Where(predicate).ToList();
        return messages.Single(m => m.Contains("aggregate(["));
    }

    private static Spot MakeSpot(DateTimeOffset at, DateTimeOffset? maybe, string city = "Oslo")
        => new() { At = at, Maybe = maybe, City = city };

    private static List<int> Ids(IQueryable<Trip> query)
        => query.Select(t => t.Id).AsEnumerable().Order().ToList();

    private void Check(int[] expected, Expression<Func<Trip, bool>> predicate, [CallerArgumentExpression(nameof(predicate))] string? text = null)
    {
        using var db = CreateContext(_shared ??= Seed());
        List<int> actual;
        try
        {
            actual = Ids(db.Entities.Where(predicate));
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"{text}: {e.Message}", e);
        }

        Assert.True(expected.SequenceEqual(actual), $"{text}: expected {string.Join(',', expected)}, got {string.Join(',', actual)}");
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
            e.OwnsOne(t => t.Home);
            e.OwnsMany(t => t.Stops);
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
        public DateTimeOffset? Seen { get; set; }
        public Spot? Home { get; set; }
        public List<Spot> Stops { get; set; } = [];
    }

    public class Spot
    {
        public DateTimeOffset At { get; set; }
        public DateTimeOffset? Maybe { get; set; }
        public string City { get; set; } = null!;
    }
}
