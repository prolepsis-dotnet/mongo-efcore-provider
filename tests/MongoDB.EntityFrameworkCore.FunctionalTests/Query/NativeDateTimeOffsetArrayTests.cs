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
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// The <see cref="DateTimeOffset"/> values in an array are compared by their instants (#324), as a property is
/// (<see cref="NativeDateTimeOffsetComparisonTests"/>). Each predicate is run by the server and in memory.
/// </summary>
public class NativeDateTimeOffsetArrayTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTimeOffset Base = new(2024, 3, 15, 18, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Old = new(1931, 3, 15, 18, 30, 0, 200, TimeSpan.Zero);
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    // 1 and 2 hold one instant. 3 and 4 are a tick away from it, in the same millisecond, and 3 has the later local time.
    private static readonly Entity[] Rows =
    [
        Row(1, Base, Base.AddDays(1)),
        Row(2, Base.ToOffset(TimeSpan.FromHours(5)), Base.AddDays(-1)),
        Row(3, Base.AddTicks(-1).ToOffset(TimeSpan.FromHours(14))),
        Row(4, Base.AddTicks(1).ToOffset(TimeSpan.FromHours(-3)), Base.AddDays(2)),
        Row(5),
        // Before 1970 the stored date rounds toward the epoch, so these differ from each other only in their ticks.
        Row(6, Old.AddTicks(4).ToOffset(TimeSpan.FromHours(1)), Epoch.AddTicks(-5000)),
        Row(7, Old.AddTicks(6), Epoch.AddTicks(5000).ToOffset(TimeSpan.FromHours(2)))
    ];

    private static Entity Row(int id, params DateTimeOffset[] times)
        => new()
        {
            Id = id,
            At = Base.ToOffset(TimeSpan.FromHours(-7)),
            Maybe = id % 3 == 0 ? null : Base.AddTicks(id - 1).ToOffset(TimeSpan.FromHours(id)),
            Times = [.. times],
            Optional = [.. times.Select(t => (DateTimeOffset?)t), .. id % 2 == 0 ? new DateTimeOffset?[] { null } : []],
            Parts = [new Part { Times = [.. times] }, new Part { Times = [Base.AddDays(9)] }]
        };

    public static TheoryData<string> Probes
        => [Base.ToString("O"), Base.ToOffset(TimeSpan.FromHours(9)).ToString("O"), Old.AddTicks(4).ToString("O"), Epoch.AddTicks(5000).ToString("O")];

    [Theory]
    [MemberData(nameof(Probes))]
    public void Items_compare_by_instant(string probeText)
    {
        var probe = DateTimeOffset.Parse(probeText, null, System.Globalization.DateTimeStyles.RoundtripKind);
        var later = probe.AddDays(1).ToOffset(TimeSpan.FromHours(3));

        Check(e => e.Times.Contains(probe));
        Check(e => !e.Times.Contains(probe));
        Check(e => e.Times.Any(t => t == probe));
        Check(e => e.Times.Any(t => t != probe));
        Check(e => !e.Times.Any(t => t == probe));
        Check(e => e.Times.All(t => t != probe));
        Check(e => e.Times.Any(t => t > probe));
        Check(e => e.Times.Any(t => probe >= t));
        Check(e => e.Times.All(t => t < probe));
        Check(e => !e.Times.Any(t => t < probe));
        Check(e => e.Times.Any(t => t > probe && t <= later));
        Check(e => e.Times.Any(t => t == probe || t == later));
        Check(e => e.Times.Any(t => t.Equals(probe)));
        Check(e => e.Times.Count(t => t >= probe) == 1);
        Check(e => e.Times.Contains(probe) && e.Id != 1);
        Check(e => !(e.Times.Contains(probe) || e.Id == 5));
        Check(e => e.Times.Contains(probe) ? e.Id > 1 : e.Id == 5);
        Check(e => e.Times.Count > 0 && e.Times[0] == probe);
        Check(e => e.Times.Count > 0 && e.Times[0] < probe);
        Check(e => e.Times.Skip(1).Contains(probe));
        Check(e => e.Parts.Any(p => p.Times.Contains(probe)));
        Check(e => !e.Parts.Any(p => p.Times.Any(t => t == probe)));
        Check(e => new[] { e.At, later }.Contains(probe));
    }

    [Fact]
    public void Null_items_and_null_values_match_dotnet()
    {
        DateTimeOffset? none = null;
        DateTimeOffset? some = Base.ToOffset(TimeSpan.FromHours(9));

        foreach (var value in new[] { none, some })
        {
            Check(e => e.Optional.Contains(value));
            Check(e => !e.Optional.Contains(value));
            Check(e => e.Optional.Any(t => t == value));
            Check(e => e.Optional.Any(t => t != value));
            Check(e => e.Optional.All(t => t != value));
            Check(e => e.Optional.Any(t => t >= value));
            Check(e => !e.Optional.Any(t => t <= value));
            Check(e => e.Optional.All(t => !(t > value)));
        }

        Check(e => e.Optional.Contains(null));
        Check(e => e.Optional.Any(t => t == null));
        Check(e => e.Optional.All(t => t != null));
    }

    [Fact]
    public void Lists_of_values_contain_an_item_by_its_instant()
    {
        var list = new List<DateTimeOffset> { Base.ToOffset(TimeSpan.FromHours(-7)), Old.AddTicks(4) };
        var withNull = new List<DateTimeOffset?> { Base.ToOffset(TimeSpan.FromHours(-7)), null };
        var empty = new List<DateTimeOffset>();

        Check(e => e.Times.Any(t => list.Contains(t)));
        Check(e => !e.Times.Any(t => list.Contains(t)));
        Check(e => e.Times.Any(t => !list.Contains(t)));
        Check(e => e.Times.All(t => list.Contains(t)));
        Check(e => e.Times.Any(t => empty.Contains(t)));
        Check(e => e.Optional.Any(t => withNull.Contains(t)));
        Check(e => e.Optional.All(t => withNull.Contains(t)));
    }

    [Fact]
    public void Items_compare_with_values_of_the_document_by_instant()
    {
        Check(e => e.Times.Contains(e.At));
        Check(e => !e.Times.Contains(e.At));
        Check(e => e.Times.Any(t => t == e.At));
        Check(e => e.Times.All(t => t >= e.At));
        Check(e => e.Times.Count > 0 && e.Times[0] == e.At);
        Check(e => e.Parts.Any(p => p.Times.Contains(e.At)));
    }

    // `x.Sent ?? x.Received` and the like are stored documents still. A date computed from one isn't.
    [Fact]
    public void Computed_values_compare_by_instant()
    {
        var probe = Base.ToOffset(TimeSpan.FromHours(9));
        var list = new List<DateTimeOffset> { probe, Base.AddDays(1) };

        Check(e => list.Contains(e.Maybe ?? e.At));
        Check(e => !list.Contains(e.Maybe ?? e.At));
        Check(e => e.Times.Contains(e.Maybe ?? e.At));
        Check(e => e.Times.Any(t => t == (e.Maybe ?? e.At)));
        Check(e => e.Times.Any(t => t != (e.Maybe ?? e.At)));
        Check(e => (e.Maybe ?? e.At) == probe);
        Check(e => (e.Maybe ?? e.At) > probe);
        Check(e => (e.Id > 2 ? e.At : e.Maybe) == probe);
        Check(e => (e.Times.Count > 0 ? e.Times[0] : probe) == probe);
        Check(e => e.Times.FirstOrDefault() == (e.Maybe ?? e.At));

        using var db = CreateContext(Seed());
        Assert.Equal(
            Rows.Select(e => new { e.Id, First = e.Times.FirstOrDefault() }).Distinct().Where(r => list.Contains(r.First)).Select(r => r.Id),
            db.Entities.Select(e => new { e.Id, First = e.Times.FirstOrDefault() }).Distinct().Where(r => list.Contains(r.First))
                .AsEnumerable().Select(r => r.Id).Order());
    }

#if EF10 || EF11
    [Fact]
    public void Values_of_a_dictionary_compare_by_instant()
    {
        var probe = Base.ToOffset(TimeSpan.FromHours(9));
        var list = new List<DateTimeOffset> { probe };
        var collection = database.NewCollection<Keyed>(prefix: Guid.NewGuid().ToString("N"));
        collection.Seed(
        [
            new Keyed { Id = 1, Dates = new() { ["k"] = Base } }, new Keyed { Id = 2, Dates = new() { ["k"] = Base.AddTicks(1).ToOffset(TimeSpan.FromHours(-2)) } }
        ]);
        using var db = SingleEntityDbContext.Create(collection, optionsBuilderAction: b =>
        {
            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
        });

        Assert.Equal([1], db.Entities.Where(e => e.Dates["k"] == probe).Select(e => e.Id).ToList());
        Assert.Equal([2], db.Entities.Where(e => e.Dates["k"] != probe).Select(e => e.Id).ToList());
        Assert.Equal([2], db.Entities.Where(e => e.Dates["k"] > probe).Select(e => e.Id).ToList());
        Assert.Equal([1], db.Entities.Where(e => list.Contains(e.Dates["k"])).Select(e => e.Id).ToList());
    }

    public class Keyed
    {
        public int Id { get; set; }
        public Dictionary<string, DateTimeOffset> Dates { get; set; } = [];
    }
#endif

    [Fact]
    public void Items_compare_by_instant_in_a_projection()
    {
        var probe = Base.ToOffset(TimeSpan.FromHours(9));
        Expression<Func<Entity, Result>> selector = e => new Result(
            e.Id, e.Times.Contains(probe), !e.Times.Contains(probe), e.Optional.Any(t => t > probe), e.Times.Count(t => t == probe));
        using var db = CreateContext(Seed());

        Assert.Equal(Rows.Select(selector.Compile()), db.Entities.OrderBy(e => e.Id).Select(selector).ToList());
    }

#if !EF8
    [Fact]
    public void ExecuteDelete_finds_items_by_instant()
    {
        var probe = Base.ToOffset(TimeSpan.FromHours(9));
        var collection = database.NewCollection<Entity>(prefix: Guid.NewGuid().ToString("N"));
        collection.Seed(Rows);
        using var db = CreateContext(collection);

        Assert.Equal(2, db.Entities.Where(e => e.Times.Contains(probe)).ExecuteDelete());
        Assert.Equal(4, db.Entities.Where(e => !e.Times.Any(t => t > probe)).ExecuteDelete());
        Assert.Equal([4], db.Entities.Select(e => e.Id).ToList());
        Assert.Equal(1, db.Entities.Where(e => !e.Times.Contains(e.Maybe ?? e.At)).ExecuteDelete());
    }
#endif

    [Fact]
    public void An_index_on_the_array_is_used()
    {
        var collection = Seed();
        collection.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("Times")));
        var probe = Base.ToOffset(TimeSpan.FromHours(9));
        var list = new List<DateTimeOffset> { probe };

        AssertUsesIndex(e => e.Times.Contains(probe));
        AssertUsesIndex(e => e.Times.Any(t => t == probe));
        AssertUsesIndex(e => e.Times.Any(t => list.Contains(t)));

        void AssertUsesIndex(Expression<Func<Entity, bool>> predicate)
        {
            var messages = new List<string>();
            using var db = CreateContext(collection, messages.Add);
            _ = db.Entities.Where(predicate).ToList();

            var mql = messages.Single(m => m.Contains("aggregate(["));
            var pipeline = BsonSerializer.Deserialize<BsonArray>(
                mql[(mql.IndexOf("aggregate([", StringComparison.Ordinal) + 10)..(mql.LastIndexOf(']') + 1)]);
            var plan = collection.Database.RunCommand<BsonDocument>(new BsonDocument("explain", new BsonDocument
            {
                { "aggregate", collection.CollectionNamespace.CollectionName }, { "pipeline", pipeline }, { "cursor", new BsonDocument() }
            }));
            Assert.Contains("IXSCAN", plan.ToJson());
        }
    }

    // Not by the instant: an exact order would have to be computed, and couldn't use an index. Instants in one millisecond sort by their local time.
    [Fact]
    public void Sorting_is_by_the_millisecond_and_then_the_local_time()
    {
        var collection = database.NewCollection<Entity>(prefix: Guid.NewGuid().ToString("N"));
        collection.Seed(
        [
            new Entity { Id = 1, At = Base.AddTicks(1).ToOffset(TimeSpan.FromHours(5)) },
            new Entity { Id = 2, At = Base.AddTicks(2) },
            new Entity { Id = 3, At = Base.AddMilliseconds(1).ToOffset(TimeSpan.FromHours(-5)) },
            new Entity { Id = 4, At = Base.AddMilliseconds(-1).ToOffset(TimeSpan.FromHours(14)) }
        ]);
        using var db = CreateContext(collection);

        Assert.Equal([4, 2, 1, 3], db.Entities.OrderBy(e => e.At).Select(e => e.Id).ToList());
        Assert.Equal(3, db.Entities.OrderByDescending(e => e.At).First().Id);
    }

    private void Check(Expression<Func<Entity, bool>> predicate, [CallerArgumentExpression(nameof(predicate))] string? text = null)
    {
        using var db = CreateContext(Seed());
        var expected = Rows.Where(predicate.Compile()).Select(e => e.Id).ToList();
        var actual = db.Entities.Where(predicate).Select(e => e.Id).AsEnumerable().Order().ToList();

        Assert.True(expected.SequenceEqual(actual), $"{text}: expected {string.Join(',', expected)}, got {string.Join(',', actual)}");
    }

    private TestCollection<Entity>? _collection;

    private TestCollection<Entity> Seed()
    {
        if (_collection == null)
        {
            _collection = database.NewCollection<Entity>(prefix: Guid.NewGuid().ToString("N"));
            _collection.Seed(Rows);
        }

        return _collection;
    }

    private static SingleEntityDbContext<Entity> CreateContext(TestCollection<Entity> collection, Action<string>? log = null)
        => SingleEntityDbContext.Create(collection, optionsBuilderAction: b =>
        {
            if (log != null)
            {
                b.LogTo(log, [DbLoggerCategory.Database.Command.Name]).EnableSensitiveDataLogging();
            }

            b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
        }, modelBuilderAction: mb => mb.Entity<Entity>().OwnsMany(e => e.Parts));

    public record Result(int Id, bool Found, bool NotFound, bool Later, int Count);

    public class Entity
    {
        public int Id { get; set; }
        public DateTimeOffset At { get; set; }
        public DateTimeOffset? Maybe { get; set; }
        public List<DateTimeOffset> Times { get; set; } = [];
        public List<DateTimeOffset?> Optional { get; set; } = [];
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public List<DateTimeOffset> Times { get; set; } = [];
    }
}
