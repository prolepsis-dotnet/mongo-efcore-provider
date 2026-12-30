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

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Where the server decides which <see cref="DateTimeOffset"/> values are equal, for a group, a distinct value, a set operation or a join, it goes by
/// the instant (#324). Each query is also run in memory. The results are compared by instant, and every date in them has to be a stored one, with
/// its offset.
/// </summary>
public class NativeDateTimeOffsetKeyTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new InstantConverter() } };

    private static DateTimeOffset At(int minutes, int offset, long ticks = 0)
        => new DateTimeOffset(2024, 3, 15, 18, 30, 0, TimeSpan.Zero).AddMinutes(minutes).AddTicks(ticks).ToOffset(TimeSpan.FromHours(offset));

    private static Visit CreateVisit(int id, DateTimeOffset? at)
    {
        var value = at ?? At(600, 1);
        return new Visit
        {
            Id = id, At = value, Text = value, Maybe = at, Group = id % 2, Place = new Place { Name = "p", Since = value, Until = at },
            Times = at is { } time ? [time, At(0, id), At(id % 2 * 60, 0)] : [], Others = [value.ToOffset(TimeSpan.FromHours(2)), At(0, 3), At(60, 1)]
        };
    }

    // 1 and 4 are one instant, and so are 2 and 8. 6 is a tick later than 1, and 3 two ticks. 5 and 7 have none.
    private static List<Visit> Visits()
        =>
        [
            CreateVisit(1, At(0, 5)), CreateVisit(2, At(60, 0)), CreateVisit(3, At(0, 0, ticks: 2)), CreateVisit(4, At(0, 0)),
            CreateVisit(5, null), CreateVisit(6, At(0, 5, ticks: 1)), CreateVisit(7, null), CreateVisit(8, At(60, 7))
        ];

    private static List<Plan> Plans()
        =>
        [
            new Plan { Id = 1, At = At(0, -3), Text = At(0, 5), Maybe = At(0, 1), Group = 1, Place = new Place { Name = "p", Since = At(0, -3), Until = At(0, 4) } },
            new Plan { Id = 2, At = At(60, 0), Text = At(60, 0), Maybe = null, Group = 0, Place = new Place { Name = "p", Since = At(60, 4) } },
            new Plan { Id = 3, At = At(5000, 0), Text = At(5000, 0), Maybe = At(60, 3), Group = 1, Place = new Place { Name = "q", Since = At(0, 0) } }
        ];

    [Fact]
    public void GroupBy()
    {
        var probe = At(0, 9);
        Check((v, _) => v.GroupBy(x => x.At).Select(g => new { g.Key, N = g.Count() }));
        Check((v, _) => v.GroupBy(x => x.Maybe).Select(g => new { g.Key, N = g.Count() }));
        Check((v, _) => v.GroupBy(x => new { x.At, x.Group }).Select(g => new { g.Key.At, g.Key.Group, N = g.Count() }));
        Check((v, _) => v.GroupBy(x => new { x.Maybe, x.At }).Select(g => new { g.Key, Sum = g.Sum(x => x.Id) }));
        Check((v, _) => v.GroupBy(x => x.Maybe ?? x.At).Select(g => new { g.Key, N = g.Count() }));
        Check((v, _) => v.GroupBy(x => x.Place.Since).Select(g => new { g.Key, N = g.Count() }));
        Check((v, _) => v.GroupBy(x => x.At).Where(g => g.Count() > 1).Select(g => g.Key));
        Check((v, _) => v.GroupBy(x => x.At).Where(g => g.Key == probe).Select(g => g.Count()));
        Check((v, _) => v.GroupBy(x => x.At).Select(g => new { g.Key, N = g.Count() }).Where(r => r.Key > probe));
        Check((v, _) => v.GroupBy(x => x.At).Select(g => new { g.Key, First = g.OrderBy(x => x.Id).First().Id }));
        Check((v, _) => v.GroupBy(x => x.Group == 0 ? "even" : "odd").Select(g => new { g.Key, N = g.Count() }));
        Check((v, _) => v.GroupBy(x => 1).Select(g => new { N = g.Select(x => x.At).Distinct().Count() }));
        Check((v, _) => v.GroupBy(x => 1).Select(g => new { N = g.Select(x => x.Maybe).Distinct().Count() }));
        Check((v, _) => v.GroupBy(x => x.Place).Select(g => new { g.Key.Name, g.Key.Since, N = g.Count() }));
    }

    [Fact]
    public void Distinct()
    {
        var probe = At(0, 9);
        Check((v, _) => v.Select(x => x.At).Distinct());
        Check((v, _) => v.Select(x => x.Maybe).Distinct());
        Check((v, _) => v.Select(x => new { x.At, x.Group }).Distinct());
        Check((v, _) => v.Select(x => new { x.Group, Inner = new { x.At } }).Distinct());
        Check((v, _) => v.Select(x => x.Maybe ?? x.At).Distinct());
        Check((v, _) => v.Select(x => x.At).Distinct().Where(d => d == probe));
        Check((v, _) => v.Select(x => new { x.Group, Inner = new { x.At } }).Distinct().Where(r => r.Inner.At == probe));
        Check((v, _) => v.Select(x => new { Inner = new { x.At, N = x.Group + 1 } }).Distinct().Where(r => r.Inner.At == probe));
        Check((v, _) => v.Select(x => new { Inner = new { x.Maybe, N = x.Group + 1 } }).Distinct().Where(r => r.Inner.Maybe == null));
        Check((v, _) => v.Select(x => new { Inner = new { x.At, N = x.Group + 1 } }).Distinct().GroupBy(r => r.Inner.At).Select(g => new { g.Key, N = g.Count() }));
        Check((v, _) => v.GroupBy(x => new { x.At, x.Group }).Select(g => g.Key).Where(k => k.At == probe));
        Check((v, _) => new[] { v.Select(x => x.At).Distinct().Count() });
        Check((v, _) => v.Select(x => x.Place).Distinct());
        Check((v, _) => new[] { v.Select(x => x.Place).Distinct().Count() });
    }

    [Fact]
    public void Set_operations()
    {
        Check((v, p) => v.Select(x => x.At).Union(p.Select(y => y.At)));
        Check((v, p) => v.Select(x => x.At).Intersect(p.Select(y => y.At)));
        Check((v, p) => v.Select(x => x.At).Except(p.Select(y => y.At)));
        Check((v, p) => v.Select(x => x.At).Concat(p.Select(y => y.At)).Distinct());
        Check((v, p) => v.Select(x => x.Maybe).Union(p.Select(y => y.Maybe)));
        Check((v, p) => v.Select(x => x.Maybe).Except(p.Select(y => y.Maybe)));
        Check((v, p) => v.Select(x => new { x.At, x.Group }).Union(p.Select(y => new { y.At, y.Group })));
        Check((v, p) => v.Select(x => new { x.At, x.Group }).Except(p.Select(y => new { y.At, y.Group })));
        Check((v, p) => v.Select(x => x.At).Except(p.Select(y => y.At)).Union(p.Select(y => y.At)));
        Check((v, p) => v.Select(x => x.At).Union(p.Select(y => y.At).Except(v.Where(x => x.Id == 1).Select(x => x.At))));
        Check((v, p) => v.GroupBy(x => x.At).Select(g => g.Key).Union(p.Select(y => y.At)));
        Check((v, _) => v.Where(x => x.Id < 4).Select(x => x.Place).Union(v.Where(x => x.Id > 2).Select(x => x.Place)));
    }

    [Fact]
    public void Joins()
    {
        Check((v, p) => v.Join(p, x => x.At, y => y.At, (x, y) => new { V = x.Id, P = y.Id }));
        Check((v, p) => v.Join(p, x => x.Maybe, y => y.Maybe, (x, y) => new { V = x.Id, P = y.Id }));
        Check((v, p) => v.Join(p, x => new { x.At, x.Group }, y => new { y.At, y.Group }, (x, y) => new { V = x.Id, P = y.Id }));
        Check((v, p) => v.Join(p.Where(y => y.Id < 3), x => x.At, y => y.At, (x, y) => new { V = x.Id, P = y.Id }));
        Check((v, p) => v.GroupJoin(p, x => x.At, y => y.At, (x, g) => new { x.Id, N = g.Count() }));
    }

    [Fact]
    public void Operators_over_an_array()
    {
        var list = new List<DateTimeOffset> { At(0, 9), At(60, 3) };
        var one = new List<DateTimeOffset> { At(0, 9) };
        Check((v, _) => v.Select(x => new { x.Id, N = x.Times.Distinct().Count() }));
        Check((v, _) => v.Select(x => new { x.Id, N = x.Times.Union(x.Others).Count() }));
        Check((v, _) => v.Select(x => new { x.Id, N = x.Times.Intersect(x.Others).Count() }));
        Check((v, _) => v.Select(x => new { x.Id, N = x.Times.Except(x.Others).Count() }));
        Check((v, _) => v.Where(x => x.Times.Intersect(list).Any()).Select(x => x.Id));
        Check((v, _) => v.Where(x => x.Times.Except(list).Any()).Select(x => x.Id));
        Check((v, _) => v.Where(x => x.Times.SequenceEqual(x.Others)).Select(x => x.Id));
        Check((v, _) => v.Where(x => x.Times.Take(1).SequenceEqual(one)).Select(x => x.Id));
    }

    [Fact]
    public void Names_of_members_do_not_matter()
    {
        // The operand of the outer operation has a member with another name than the first operand has.
        Check((v, p) => v.Select(x => x.At).Except(v.Where(x => x.Id != 2).Select(x => x.Place.Since).Union(p.Select(y => y.At))));
        Check((v, p) => v.Where(x => x.Id < 3).Select(x => x.At).Union(v.Select(x => x.Place.Since).Intersect(p.Select(y => y.At))));
        Check((v, p) => v.Select(x => x.At).Union(p.Select(y => y.Place.Since).Union(v.Select(x => x.Place.Since).Intersect(p.Select(y => y.At)))));
        Check((v, p) => v.Select(x => x.Maybe).Concat(p.Select(y => y.Maybe).Except(v.Select(x => x.Place.Until))));
        Check((v, _) => v.GroupBy(x => x.At).Select(g => new { g.Key, __key0 = g.Count(), ___key0 = g.Max(x => x.Id) }));
        Check((v, _) => v.GroupBy(x => new { __key0 = x.At, _first = x.Group }).Select(g => new { g.Key._first, N = g.Count() }));
    }

    // Older versions stored an array, and a converted property has another form too. Those are compared as they are stored, with the offset.
    [Fact]
    public void Values_that_are_not_stored_as_a_document()
    {
        using var db = CreateContext();
        Assert.Equal(8, db.Visits.Select(x => x.Text).Distinct().Union(db.Plans.Select(p => p.Text)).Count());
        Assert.Equal(7, db.Visits.GroupBy(x => x.Text).Count());

        var visits = database.MongoDatabase.GetCollection<BsonDocument>("oldvisits");
        visits.InsertMany([.. new[] { 1, 1, 2 }.Select((ticks, i) => new BsonDocument { { "_id", i }, { "At", new BsonArray { new BsonInt64(ticks), 60 } } })]);
        Assert.Equal([1, 2], db.OldVisits.GroupBy(x => x.At).Select(g => g.Count()).ToList().Order());
        Assert.Equal(2, db.OldVisits.Select(x => x.At).Distinct().Count());
        Assert.Equal(5, db.OldVisits.Join(db.OldVisits, x => x.At, y => y.At, (x, y) => new { X = x.Id, Y = y.Id }).ToList().Count);
    }

    [Fact]
    public void A_join_on_a_key_with_a_member_that_is_null_or_missing()
    {
        // Null equals null in such a key, and a missing value reads as null.
        Check((v, p) => v.Join(p, x => new { x.Maybe }, y => new { y.Maybe }, (x, y) => new { V = x.Id, P = y.Id }));
        using var db = CreateContext();
        var plans = database.MongoDatabase.GetCollection<BsonDocument>("plans");
        plans.UpdateOne("{ _id: 2 }", "{ $unset: { Maybe: 1 } }");
        Check((v, p) => v.Join(p, x => new { x.Maybe }, y => new { y.Maybe }, (x, y) => new { V = x.Id, P = y.Id }));
        Check((v, p) => v.Join(p, x => x.Maybe, y => y.Maybe, (x, y) => new { V = x.Id, P = y.Id }));
        plans.UpdateOne("{ _id: 2 }", "{ $set: { Maybe: null } }");
    }

    [Fact]
    public void Queries_over_a_navigation()
    {
        using var db = CreateContext();
        db.AddRange(new Principal { Id = At(0, 5), Name = "p" }, new Principal { Id = At(60, 0), Name = "q" });
        db.SaveChanges();
        database.MongoDatabase.GetCollection<BsonDocument>("dependents").InsertMany(
        [
            Dependent(1, At(0, 0)), Dependent(2, At(0, 5)), Dependent(3, At(60, 0))
        ]);
        db.ChangeTracker.Clear();

        Assert.Equal([1, 2, 3], db.Dependents.Join(db.Principals, d => d.PrincipalId, p => p.Id, (d, p) => d.Id).ToList().Order());
        Assert.Equal([2, 1], db.Principals.OrderBy(p => p.Name).Select(p => p.Dependents.Count()).ToList());
        // As EF Core connects them, which compares the offsets of the keys too.
        Assert.Equal([1, 1], db.Principals.Include(p => p.Dependents).OrderBy(p => p.Name).AsEnumerable().Select(p => p.Dependents.Count).ToList());

        static BsonDocument Dependent(int id, DateTimeOffset principal)
            => new()
            {
                { "_id", id },
                {
                    "PrincipalId",
                    new BsonDocument
                    {
                        { "DateTime", principal.UtcDateTime }, { "Ticks", principal.Ticks }, { "Offset", (int)principal.Offset.TotalMinutes }
                    }
                }
            };
    }

    [Fact]
    public void A_join_uses_the_index_on_the_key()
    {
        using var db = CreateContext();
        var plans = database.MongoDatabase.GetCollection<BsonDocument>("plans");
        plans.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("At"), new() { Name = "at" }));
        _ = db.Visits.Join(db.Plans, x => x.At, y => y.At, (x, y) => new { V = x.Id, P = y.Id }).ToList();

        var usage = plans.Aggregate<BsonDocument>(new[] { new BsonDocument("$indexStats", new BsonDocument()) }).ToList().Single(i => i["name"] == "at");
        Assert.True(usage["accesses"]["ops"].ToInt64() > 0);
    }

    [Fact]
    public void The_offset_stays_when_no_other_value_is_the_same_instant()
    {
        using var db = CreateContext();
        var offsets = db.Visits.Where(x => x.Id == 6).GroupBy(x => x.At).Select(g => g.Key).ToList().Select(d => d.Offset);
        Assert.Equal([TimeSpan.FromHours(5)], offsets);
        offsets = db.Visits.Where(x => x.Id == 6).Select(x => x.At).Union(db.Plans.Where(p => p.Id == 1).Select(p => p.At)).ToList()
            .Select(d => d.Offset).Order();
        Assert.Equal([TimeSpan.FromHours(-3), TimeSpan.FromHours(5)], offsets);
    }

    private void Check<T>(
        Func<IQueryable<Visit>, IQueryable<Plan>, IEnumerable<T>> query, [CallerArgumentExpression(nameof(query))] string? text = null)
    {
        var expected = Text(query(Visits().AsQueryable(), Plans().AsQueryable()));
        using var db = CreateContext();
        var results = query(db.Visits.AsNoTracking(), db.Plans.AsNoTracking()).ToList();

        var actual = Text(results);
        Assert.True(expected == actual, $"{text}: expected {expected}, got {actual}");

        var stored = Visits().SelectMany(v => new[] { v.At, v.Place.Since }).Concat(Plans().SelectMany(p => new[] { p.At, p.Maybe ?? p.At, p.Place.Since, p.Place.Until ?? p.At }))
            .Select(d => d.ToString("O")).ToHashSet();
        InstantConverter.Dates.Value = [];
        _ = Text(results);
        Assert.All(InstantConverter.Dates.Value!, date => Assert.Contains(date, stored));
        InstantConverter.Dates.Value = null;

        static string Text(IEnumerable<T> rows)
            => string.Join(" ", rows.ToList().Select(r => JsonSerializer.Serialize(r, Json)).Order(StringComparer.Ordinal));
    }

    private Db CreateContext()
    {
        var options = new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(MongoQueryProvider.NativeOnly);

        var db = new Db(options.Options);
        if (!db.Visits.Any())
        {
            db.AddRange(Visits());
            db.AddRange(Plans());
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        return db;
    }

    private sealed class InstantConverter : JsonConverter<DateTimeOffset>
    {
        public static readonly AsyncLocal<List<string>?> Dates = new();

        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        {
            Dates.Value?.Add(value.ToString("O"));
            writer.WriteStringValue(value.UtcDateTime.ToString("O"));
        }
    }

    public class Visit
    {
        public int Id { get; set; }
        public DateTimeOffset At { get; set; }
        public DateTimeOffset Text { get; set; }
        public DateTimeOffset? Maybe { get; set; }
        public int Group { get; set; }
        public Place Place { get; set; } = null!;
        public List<DateTimeOffset> Times { get; set; } = [];
        public List<DateTimeOffset> Others { get; set; } = [];
    }

    public class Plan
    {
        public int Id { get; set; }
        public DateTimeOffset At { get; set; }
        public DateTimeOffset Text { get; set; }
        public DateTimeOffset? Maybe { get; set; }
        public int Group { get; set; }
        public Place Place { get; set; } = null!;
    }

    public class OldVisit
    {
        public int Id { get; set; }
        public DateTimeOffset At { get; set; }
    }

    public class Principal
    {
        public DateTimeOffset Id { get; set; }
        public string Name { get; set; } = "";
        public List<Dependent> Dependents { get; set; } = [];
    }

    public class Dependent
    {
        public int Id { get; set; }
        public DateTimeOffset PrincipalId { get; set; }
    }

    // Equal by its contents, as an owned object is to the provider.
    public class Place : IEquatable<Place>
    {
        public string Name { get; set; } = "";
        public DateTimeOffset Since { get; set; }
        public DateTimeOffset? Until { get; set; }

        public bool Equals(Place? other)
            => other is not null && Name == other.Name && Since == other.Since && Until == other.Until;

        public override bool Equals(object? obj)
            => Equals(obj as Place);

        public override int GetHashCode()
            => HashCode.Combine(Name, Since, Until);
    }

    private sealed class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Visit> Visits { get; set; } = null!;
        public DbSet<Plan> Plans { get; set; } = null!;
        public DbSet<OldVisit> OldVisits { get; set; } = null!;
        public DbSet<Principal> Principals { get; set; } = null!;
        public DbSet<Dependent> Dependents { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Visit>(b =>
            {
                b.ToCollection("visits");
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Text).HasConversion<string>();
                b.OwnsOne(x => x.Place);
            });
            modelBuilder.Entity<OldVisit>().ToCollection("oldvisits");
            modelBuilder.Entity<Principal>().ToCollection("principals").HasMany(p => p.Dependents).WithOne().HasForeignKey(d => d.PrincipalId);
            modelBuilder.Entity<Dependent>().ToCollection("dependents");
            modelBuilder.Entity<Plan>(b =>
            {
                b.ToCollection("plans");
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Text).HasConversion<string>();
                b.OwnsOne(x => x.Place);
            });
        }
    }
}
