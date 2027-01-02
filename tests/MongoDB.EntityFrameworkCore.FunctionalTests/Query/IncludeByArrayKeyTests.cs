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
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A key that is stored as an array (#779). <c>localField</c> and <c>foreignField</c> of a <c>$lookup</c> compare the elements of an array, so two keys that share one
/// element would match: here two times with the same offset. Without tracking, because the change tracker connects entities by their keys itself.
/// </summary>
public class IncludeByArrayKeyTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    [Fact]
    public void Collection_with_an_Include_of_its_own()
    {
        using var db = Create();

        var stations = db.Stations.AsNoTracking().Include(s => s.Trains).ThenInclude(t => t.Cars).OrderBy(s => s.Id).ToList();

        Assert.Equal(["1: 10", "2: 20"], stations.Select(s => s.Id + ": " + string.Join(",", s.Trains.Select(t => t.Id).Order())));
        Assert.Equal([100], stations[0].Trains.Single().Cars.Select(c => c.Id));
    }

    [Fact]
    public void Sorted_collection()
    {
        using var db = Create();

        var stations = db.Stations.AsNoTracking().Include(s => s.Trains.OrderBy(t => t.Id).Take(5)).OrderBy(s => s.Id).ToList();

        Assert.Equal(["1: 10", "2: 20"], stations.Select(s => s.Id + ": " + string.Join(",", s.Trains.Select(t => t.Id))));
    }

    [Fact]
    public void Plain_collection()
    {
        using var db = Create();

        var stations = db.Stations.AsNoTracking().Include(s => s.Trains).OrderBy(s => s.Id).ToList();

        Assert.Equal(["1: 10", "2: 20"], stations.Select(s => s.Id + ": " + string.Join(",", s.Trains.Select(t => t.Id).Order())));
    }

    [Fact]
    public void Join_by_the_key()
    {
        using var db = Create();

        Assert.Equal(
            ["1: 10", "2: 20"],
            db.Stations.Join(db.Trains, s => s.Opened, t => t.StationOpened, (s, t) => new { Station = s.Id, Train = t.Id }).ToList()
                .Select(r => r.Station + ": " + r.Train).Order());
        Assert.Equal(
            ["1: 10", "2: 20"],
            db.Stations.SelectMany(s => s.Trains, (s, t) => new { Station = s.Id, Train = t.Id }).ToList().Select(r => r.Station + ": " + r.Train).Order());
    }

    // No navigation leads from a train to a train.
    [Fact]
    public void Join_without_a_navigation()
    {
        using var db = Create();

        Assert.Equal(
            ["10: 10", "20: 20"],
            db.Trains.Join(db.Trains, t => t.StationOpened, u => u.StationOpened, (t, u) => new { First = t.Id, Second = u.Id }).ToList()
                .Select(r => r.First + ": " + r.Second).Order());
        Assert.Equal(
            ["10: 10 100", "20: 20 "],
            db.Trains.AsNoTracking().Join(db.Trains.Include(u => u.Cars), t => t.StationOpened, u => u.StationOpened, (t, u) => new { First = t.Id, Second = u }).ToList()
                .Select(r => r.First + ": " + r.Second.Id + " " + string.Join(",", r.Second.Cars.Select(c => c.Id))).Order());
    }

    // Null equals null here, and a field that isn't there is null.
    [Fact]
    public void Null_and_missing_keys_are_equal()
    {
        using var db = Create();
        var trains = database.MongoDatabase.GetCollection<BsonDocument>(db.Model.FindEntityType(typeof(Train))!.GetCollectionName());
        trains.InsertMany(
        [
            BsonDocument.Parse("{ _id: 30, StationOpened: [NumberLong(0), 0], Repaired: null }"),
            BsonDocument.Parse("{ _id: 40, StationOpened: [NumberLong(0), 0] }")
        ]);

        // Trains 10 and 20 were never repaired either.
        Assert.Equal(
            16,
            db.Trains.Join(db.Trains, t => new { t.Repaired }, u => new { u.Repaired }, (t, u) => new { First = t.Id, Second = u.Id }).ToList().Distinct().Count());
        Assert.Equal([4, 4, 4, 4], db.Trains.Select(t => new { t.Id, N = db.Trains.Where(u => u.Repaired == t.Repaired).Count() }).ToList().Select(r => r.N));
    }

    [Fact]
    public void Count_by_the_key()
    {
        using var db = Create();

        Assert.Equal([1, 1], db.Stations.OrderBy(s => s.Id).Select(s => s.Trains.Count).ToList());
    }

    private Context Create()
    {
        var name = Guid.NewGuid().ToString("N");
        var db = new Context(
            new DbContextOptionsBuilder<Context>()
                .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                .EnableServiceProviderCaching(false)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options, name);
        db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;

        var opened = new DateTimeOffset(2027, 1, 2, 8, 0, 0, TimeSpan.FromHours(2));
        db.AddRange(
            new Station { Id = 1, Opened = opened },
            new Station { Id = 2, Opened = opened.AddHours(1) },
            new Train { Id = 10, StationOpened = opened },
            new Train { Id = 20, StationOpened = opened.AddHours(1) },
            new Car { Id = 100, TrainId = 10 });
        db.SaveChanges();
        db.ChangeTracker.Clear();

        Assert.True(database.MongoDatabase.GetCollection<BsonDocument>("Stations" + name).AsQueryable().First()["Opened"].IsBsonArray);
        return db;
    }

    private class Context(DbContextOptions options, string name) : DbContext(options)
    {
        public DbSet<Station> Stations => Set<Station>();
        public DbSet<Train> Trains => Set<Train>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Station>(b =>
            {
                b.ToCollection("Stations" + name);
                b.Property(s => s.Opened).HasBsonRepresentation(BsonType.Array);
                b.HasMany(s => s.Trains).WithOne().HasForeignKey(t => t.StationOpened).HasPrincipalKey(s => s.Opened);
            });
            modelBuilder.Entity<Train>(b =>
            {
                b.ToCollection("Trains" + name);
                b.Property(t => t.StationOpened).HasBsonRepresentation(BsonType.Array);
                b.Property(t => t.Repaired).HasBsonRepresentation(BsonType.Array);
            });
            modelBuilder.Entity<Car>().ToCollection("Cars" + name);
        }
    }

    public class Station
    {
        public int Id { get; set; }
        public DateTimeOffset Opened { get; set; }
        public List<Train> Trains { get; set; } = [];
    }

    public class Train
    {
        public int Id { get; set; }
        public DateTimeOffset StationOpened { get; set; }
        public DateTimeOffset? Repaired { get; set; }
        public List<Car> Cars { get; set; } = [];
    }

    public class Car
    {
        public int Id { get; set; }
        public int TrainId { get; set; }
    }
}
