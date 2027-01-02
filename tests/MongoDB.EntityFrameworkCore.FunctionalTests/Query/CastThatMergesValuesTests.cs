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
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A cast of a <see cref="long"/> to <see cref="double"/> makes different numbers above 2^53 the same (#554), so the server has to do it where equal values
/// count. Each result is compared with the same query over objects.
/// </summary>
public class CastThatMergesValuesTests(CastThatMergesValuesTests.Fixture fixture) : IClassFixture<CastThatMergesValuesTests.Fixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Queries = new()
    {
        ["Select"] = q => q.OrderBy(x => x.Id).Select(x => (double)x.Big).AsEnumerable().Cast<object?>(),
        ["Select_back_to_long"] = q => q.OrderBy(x => x.Id).Select(x => (long)(double)x.Big).AsEnumerable().Cast<object?>(),
        ["Select_back_to_long_in_an_object"] = q => q.OrderBy(x => x.Id).Select(x => new { V = (long)(double)x.Big, x.Id }),
        ["Select_nullable_back_to_long"] = q => q.OrderBy(x => x.Id).Select(x => (long?)(double?)x.Maybe).AsEnumerable().Cast<object?>(),
        ["Select_nullable"] = q => q.OrderBy(x => x.Id).Select(x => (double?)x.Maybe).AsEnumerable().Cast<object?>(),
        ["Distinct"] = q => q.Select(x => (double)x.Big).Distinct().OrderBy(v => v).AsEnumerable().Cast<object?>(),
        ["Distinct_count"] = q => [q.Select(x => (double)x.Big).Distinct().Count()],
        ["Distinct_nullable"] = q => [q.Select(x => (double?)x.Maybe).Distinct().Count()],
        ["Distinct_in_an_object"] = q => q.Select(x => new { V = (double)x.Big }).Distinct().OrderBy(r => r.V),
        ["Distinct_of_text"] = q => [q.Select(x => (double)x.AsText).Distinct().Count()],
        ["Distinct_of_decimal"] = q => [q.Select(x => (double)x.AsDecimal).Distinct().Count()],
        ["Union"] = q => [q.Select(x => (double)x.Big).Union(q.Select(x => (double)x.Big)).Count()],
        ["Intersect"] = q => [q.Where(x => x.Id == 1).Select(x => (double)x.Big).Intersect(q.Where(x => x.Id == 2).Select(x => (double)x.Big)).Count()],
        ["Except"] = q => [q.Where(x => x.Id == 1).Select(x => (double)x.Big).Except(q.Where(x => x.Id == 2).Select(x => (double)x.Big)).Count()],
        ["GroupBy"] = q => q.GroupBy(x => (double)x.Big).Select(g => new { g.Key, N = g.Count() }).OrderBy(r => r.Key),
        ["GroupBy_in_an_object"] = q => q.GroupBy(x => new { V = (double)x.Big }).Select(g => new { g.Key.V, N = g.Count() }).OrderBy(r => r.V),
        ["Distinct_in_a_group"] = q => q.GroupBy(x => x.G).Select(g => g.Select(x => (double)x.Big).Distinct().Count()).AsEnumerable().Cast<object?>(),
        ["List_of_a_group"] = q => q.GroupBy(x => x.G).Select(g => g.OrderBy(x => x.Id).Select(x => (double)x.Big).ToList()).AsEnumerable().SelectMany(l => l).Cast<object?>(),
        ["List_of_a_group_without_order"] = q => q.GroupBy(x => x.G).Select(g => g.Select(x => (double)x.Big).ToList()).AsEnumerable().SelectMany(l => l.Order()).Cast<object?>(),
        ["List_of_a_group_nullable"] = q => q.GroupBy(x => x.Id).Select(g => g.Select(x => (double?)x.Maybe).ToList()).AsEnumerable().SelectMany(l => l).OrderBy(v => v).Cast<object?>(),
        ["OrderBy_then_ascending"] = q => q.OrderBy(x => (double)x.Big).ThenBy(x => x.Id).Select(x => x.Id).AsEnumerable().Cast<object?>(),
        ["OrderBy_then_descending"] = q => q.OrderBy(x => (double)x.Big).ThenByDescending(x => x.Id).Select(x => x.Id).AsEnumerable().Cast<object?>(),
        ["OrderBy_descending_then_the_same_without_the_cast"] = q => q.OrderByDescending(x => (double)x.Big).ThenBy(x => x.Big).Select(x => x.Id).AsEnumerable().Cast<object?>(),
        ["OrderBy_nullable_then_ascending"] = q => q.OrderBy(x => (double?)x.Maybe).ThenBy(x => x.Id).Select(x => x.Id).AsEnumerable().Cast<object?>(),
        ["Three_keys"] = q => q.OrderBy(x => x.G).ThenBy(x => (double)x.Big).ThenBy(x => x.Id).Select(x => x.Id).AsEnumerable().Cast<object?>(),
        ["Entity_sorted_by_two_keys"] = q => q.OrderBy(x => (double)x.Big).ThenBy(x => x.Id).AsEnumerable().Select(x => (object?)(x.Id, x.Big)),
        ["After_SelectMany"] = q => q.SelectMany(x => x.Kids, (x, k) => new { x.Id, k.Large }).OrderBy(r => (double)r.Large).ThenByDescending(r => r.Id).Select(r => r.Id)
            .AsEnumerable().Cast<object?>(),
        ["Member_of_a_reference"] = q => q.OrderBy(x => (double)x.Parent!.Large).ThenByDescending(x => x.Id).Select(x => x.Id).AsEnumerable().Cast<object?>(),
        ["Concat_of_a_ulong_stored_as_text"] = q => q.Where(x => x.Id == 1).Select(x => (double)x.UnsignedText).Concat(q.Where(x => x.Id == 1).Select(x => (double)x.UnsignedText))
            .AsEnumerable().Cast<object?>(),
        ["Max_and_Min"] = q => [q.Max(x => (double)x.Big), q.Min(x => (double)x.Big)],
        ["Subtraction"] = q => q.OrderBy(x => x.Id).Select(x => (double)x.Big - (x.Big - 1)).AsEnumerable().Cast<object?>(),
    };

    public static TheoryData<string> Cases
    {
        get
        {
            var cases = new TheoryData<string>();
            foreach (var name in Queries.Keys)
            {
                cases.Add(name);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Gives_what_LINQ_to_objects_gives(string name)
    {
        using var db = fixture.Create();
        Assert.Equal(Queries[name](Fixture.Rows.AsQueryable()).ToList(), Queries[name](db.Rows).ToList());
    }

    [Fact]
    public void The_last_sort_key_leaves_the_cast_out_so_that_an_index_can_serve_it()
    {
        List<string> logs = [];
        using var db = fixture.Create(logs);
        _ = db.Rows.OrderBy(x => (double)x.Big).ToList();
        Assert.Contains(logs, l => l.Contains("{ \"$sort\" : { \"Big\" : 1 } }"));
        Assert.DoesNotContain(logs, l => l.Contains("$toDouble"));
    }

    // A value that isn't there is left out of the list, as without the cast.
    [Fact]
    public void A_list_of_a_group_leaves_out_what_is_missing()
    {
        using var db = fixture.Create();
        fixture.MongoDatabase.GetCollection<BsonDocument>("Partials").InsertMany(
        [
            new() { { "_id", 1 }, { "G", "a" }, { "Own", new BsonDocument("Large", 9007199254740993) } },
            new() { { "_id", 2 }, { "G", "a" } },
            new() { { "_id", 3 }, { "G", "a" }, { "Own", new BsonDocument() } }
        ]);

        Assert.Equal([9007199254740992.0], db.Partials.GroupBy(x => x.G).Select(g => g.Select(x => (double)x.Own!.Large).ToList()).Single());
        Assert.Empty(db.Partials.Where(x => x.Id == 2).GroupBy(x => x.G).Select(g => g.Select(x => (double)x.Own!.Large).ToList()).Single());
        Assert.Empty(db.Partials.Where(x => x.Id == 3).GroupBy(x => x.G).Select(g => g.Select(x => (double)x.Own!.Large).ToList()).Single());
    }

    [Fact]
    public void Contains_leaves_the_cast_out_as_a_filter_does()
    {
        List<string> logs = [];
        using var db = fixture.Create(logs);
        Assert.True(db.Rows.Select(x => (double)x.Big).Contains(16777216.0));
        Assert.Contains(logs, l => l.Contains("{ \"$match\" : { \"Big\" : { \"$eq\" : 16777216.0 } } }"));
    }

#if !EF8
    [Fact]
    public void ExecuteUpdate_stores_the_rounded_number()
    {
        using var db = fixture.Create();
        using var transaction = db.Database.BeginTransaction();
        db.Rows.ExecuteUpdate(s => s.SetProperty(x => x.Big, x => (long)(double)x.Big).SetProperty(x => x.Ratio, x => (double)x.Big));
        var rows = db.Rows.AsNoTracking().OrderBy(x => x.Id).ToList();
        Assert.Equal(Fixture.Rows.Select(x => (long)(double)x.Big), rows.Select(x => x.Big));
        Assert.Equal(Fixture.Rows.Select(x => (double)x.Big), rows.Select(x => x.Ratio));
        transaction.Rollback();
    }
#endif

    public class Row
    {
        public int Id { get; set; }
        public string G { get; set; } = "g";
        public long Big { get; set; }
        public long? Maybe { get; set; }
        public long AsText { get; set; }
        public long AsDecimal { get; set; }
        public ulong UnsignedText { get; set; }
        public double Ratio { get; set; }
        public List<Kid> Kids { get; set; } = [];
        public int ParentId { get; set; }
        public Parent? Parent { get; set; }
    }

    public class Kid
    {
        public long Large { get; set; }
    }

    public class Partial
    {
        public int Id { get; set; }
        public string G { get; set; } = "";
        public Kid? Own { get; set; }
    }

    public class Parent
    {
        public int Id { get; set; }
        public long Large { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Row> Rows { get; set; } = null!;
        public DbSet<Partial> Partials { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Partial>().OwnsOne(x => x.Own);
            modelBuilder.Entity<Row>(b =>
            {
                b.Property(x => x.AsText).HasConversion<string>();
                b.Property(x => x.UnsignedText).HasBsonRepresentation(BsonType.String);
                b.OwnsMany(x => x.Kids);
                b.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId);
                b.Property(x => x.AsDecimal).HasBsonRepresentation(BsonType.Decimal128);
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        // As a double, the first two are equal.
        public static List<Row> Rows =>
        [
            New(1, 9007199254740993), New(2, 9007199254740992), New(3, 16777217), New(4, 16777216), New(5, -9007199254740992), New(6, -9007199254740993, hasValue: false)
        ];

        private static Row New(int id, long value, bool hasValue = true)
            => new()
            {
                Id = id, Big = value, Maybe = hasValue ? value : null, AsText = value, AsDecimal = value, UnsignedText = (ulong)Math.Abs(value), Kids = [new() { Large = value }],
                ParentId = id, Parent = new() { Id = id, Large = value }
            };

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create();
            db.AddRange(Rows);
            await db.SaveChangesAsync();
        }

        public Db Create(List<string>? logs = null)
        {
            var options = new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            if (logs != null)
                options.EnableSensitiveDataLogging().LogTo(logs.Add, LogLevel.Information);

            return new(options.Options);
        }
    }
}
