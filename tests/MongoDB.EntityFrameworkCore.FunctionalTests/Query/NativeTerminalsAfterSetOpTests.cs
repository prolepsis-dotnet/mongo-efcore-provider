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

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// The operators that end a query, on a <c>Select</c> after a set operation of whole entities: <c>a.Concat(b).Select(x => x.Rank).Sum()</c>. Every query
/// is compared with the same one over a list.
/// </summary>
public class NativeTerminalsAfterSetOpTests(NativeTerminalsAfterSetOpTests.Fixture fixture)
    : IClassFixture<NativeTerminalsAfterSetOpTests.Fixture>
{
    // 1 to 3, and 3 to 5
    private static readonly Dictionary<string, Func<IQueryable<Item>, IQueryable<Item>>> Sources = new()
    {
        ["Concat"] = q => q.Where(x => x.Id < 4).Concat(q.Where(x => x.Id > 2)),
        ["Union"] = q => q.Where(x => x.Id < 4).Union(q.Where(x => x.Id > 2)),
        ["Intersect"] = q => q.Where(x => x.Id < 4).Intersect(q.Where(x => x.Id > 1)),
        ["Except"] = q => q.Where(x => x.Id > 1).Except(q.Where(x => x.Id > 4)),
        ["Concat of three"] = q => q.Where(x => x.Id < 4).Concat(q.Where(x => x.Id > 2)).Concat(q.Where(x => x.Id == 1)),
        ["Concat, filtered and paged"] = q => q.Concat(q).Where(x => x.Id > 1).OrderBy(x => x.Id).Skip(1).Take(4)
    };

    private static readonly Dictionary<string, Func<IQueryable<Item>, object?>> Terminals = new()
    {
        ["First"] = q => q.OrderBy(x => x.Id).Select(x => x.Name).First(),
        ["First of a computed value"] = q => q.OrderByDescending(x => x.Id).Select(x => x.Id * 2 + x.Name).First(),
        ["First of an anonymous type"] = q => q.OrderByDescending(x => x.Id).Select(x => new { x.Name, x.Rank }).First(),
        ["First of a nested value"] = q => q.OrderByDescending(x => x.Id).Select(x => x.Place.City).First(),
        ["First of an owned object"] = q => q.AsNoTracking().OrderByDescending(x => x.Id).Select(x => x.Place).First().City,
        ["FirstOrDefault of nothing"] = q => q.Where(x => x.Id > 9).Select(x => x.Name).FirstOrDefault(),
        ["First of nothing"] = q => q.Where(x => x.Id > 9).Select(x => x.Name).First(),
        ["Single"] = q => q.Where(x => x.Id == 2).Select(x => x.Name).Take(1).Single(),
        ["Single of many"] = q => q.Select(x => x.Name).Single(),
        ["SingleOrDefault of nothing"] = q => q.Where(x => x.Id > 9).Select(x => x.Rank).SingleOrDefault(),
        ["Last"] = q => q.OrderBy(x => x.Name).ThenBy(x => x.Id).Select(x => x.Id).Last(),
        ["Last after paging"] = q => q.OrderBy(x => x.Id).Take(2).Select(x => x.Id).Last(),
        ["LastOrDefault of nothing"] = q => q.Where(x => x.Id > 9).Select(x => x.Name).LastOrDefault(),
        ["ElementAt"] = q => q.OrderBy(x => x.Id).Select(x => x.Name).ElementAt(1),
        ["Sum"] = q => q.Select(x => x.Rank).Sum(),
        ["Sum of a nullable"] = q => q.Select(x => x.Score).Sum(),
        ["Sum of a computed value"] = q => q.Select(x => x.Rank * 2 + 1).Sum(),
        ["Sum of a decimal"] = q => q.Select(x => x.Price).Sum(),
        ["Max"] = q => q.Select(x => x.Name).Max(),
        ["Max of a nullable"] = q => q.Select(x => x.Score).Max(),
        ["Max of a date"] = q => q.Select(x => x.When).Max(),
        ["Max of nothing"] = q => q.Where(x => x.Id > 9).Select(x => x.Rank).Max(),
        ["Max of nothing, nullable"] = q => q.Where(x => x.Id > 9).Select(x => x.Score).Max(),
        ["Min of a nested value"] = q => q.Select(x => x.Place.City).Min(),
        ["Average"] = q => q.Select(x => x.Rank).Average(),
        ["Average of a nullable"] = q => q.Select(x => x.Score).Average(),
        ["Aggregate after paging"] = q => q.OrderByDescending(x => x.Id).Take(2).Select(x => x.Id).Sum(),
        ["Contains"] = q => q.Select(x => x.Name).Contains("c"),
        ["Contains, not there"] = q => q.Select(x => x.Name).Contains("z"),
        ["Contains null"] = q => q.Select(x => x.Score).Contains(null),
        ["Contains a computed value"] = q => q.Select(x => x.Name + x.Id).Contains("c3"),
        ["Contains an enum stored as text"] = q => q.Select(x => x.Level).Contains(Level.High),
        ["Contains a date"] = q => q.Select(x => x.When).Contains(Date.AddDays(3)),
        ["Contains after paging"] = q => q.OrderBy(x => x.Id).Take(1).Select(x => x.Id).Contains(5),
        ["Count"] = q => q.Select(x => x.Name).Count(),
        ["Any"] = q => q.Select(x => x.Name).Any()
    };

    private static readonly DateTime Date = new(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    public static TheoryData<string, string> Cases
    {
        get
        {
            var cases = new TheoryData<string, string>();
            foreach (var source in Sources.Keys)
            {
                foreach (var terminal in Terminals.Keys)
                {
                    cases.Add(source, terminal);
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Gives_the_result_of_LINQ_to_objects(string source, string terminal)
    {
        using var db = fixture.CreateContext();

        Assert.Equal(Run(() => Terminals[terminal](Sources[source](Items.AsQueryable()))), Run(() => Terminals[terminal](Sources[source](db.Items))));
    }

    private static string Run(Func<object?> query)
    {
        try
        {
            return Convert.ToString(query(), CultureInfo.InvariantCulture) ?? "";
        }
        // "Sequence contains no elements" and the like. A refusal is of a derived type.
        catch (InvalidOperationException exception) when (exception.GetType() == typeof(InvalidOperationException))
        {
            return exception.Message;
        }
    }

    [Fact]
    public void Values_in_a_form_that_the_server_orders_or_adds_differently_are_refused()
    {
        using var db = fixture.CreateContext();
        var items = db.Items.Where(x => x.Id < 4).Concat(db.Items.Where(x => x.Id > 2));

        Refuses(() => items.Select(x => x.Level).Max());
        Refuses(() => items.Select(x => x.Tags).Contains(new List<string> { "t" }));

        static void Refuses<T>(Func<T> query)
            => Assert.Contains("could not be translated", Assert.ThrowsAny<InvalidOperationException>(() => query()).Message);
    }

    [Fact]
    public void The_limit_comes_after_the_combined_rows_and_the_group_after_the_projection()
    {
        List<string> logs = [];
        using var db = fixture.CreateContext(logs.Add);
        var items = db.Items.Where(x => x.Id < 4).Concat(db.Items.Where(x => x.Id > 2));

        items.OrderBy(x => x.Id).Select(x => x.Name).First();
        items.Select(x => x.Rank).Sum();

        Assert.Contains(logs, l => l.Contains("""{ "$sort" : { "_id" : 1 } }, { "$limit" : 1 }, { "$project" : """));
        Assert.Contains(logs, l => l.Contains("""{ "$project" : { "Rank" : "$Rank", "_id" : 0 } }, { "$group" : { "_id" : null, "v" : { "$sum" : "$Rank" } } }"""));
    }

    public enum Level { Low, Medium, High }

    public class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Rank { get; set; }
        public int? Score { get; set; }
        public decimal Price { get; set; }
        public DateTime When { get; set; }
        public Level Level { get; set; }
        public List<string> Tags { get; set; } = [];
        public Place Place { get; set; } = null!;
    }

    public class Place
    {
        public string City { get; set; } = "";
    }

    private static readonly List<Item> Items =
    [
        .. Enumerable.Range(1, 5).Select(i => new Item
        {
            Id = i, Name = "edcba"[i - 1].ToString(), Rank = i * 3 % 7, Score = i == 3 ? null : i * 10, Price = i * 1.1m, When = Date.AddDays(i),
            Level = (Level)(i % 3), Tags = ["t"], Place = new Place { City = "city" + i % 3 }
        })
    ];

    public sealed class Fixture : TemporaryDatabaseFixture
    {
        private readonly string _name = Guid.NewGuid().ToString("N");
        private bool _seeded;

        public Db CreateContext(Action<string>? log = null)
        {
            if (!_seeded)
            {
                using var seed = new Db(this, _name, null);
                seed.Items.AddRange(Items);
                seed.SaveChanges();
                _seeded = true;
            }

            return new Db(this, _name, log);
        }
    }

    public sealed class Db(TemporaryDatabaseFixture fixture, string collection, Action<string>? log) : DbContext
    {
        public DbSet<Item> Items { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .EnableSensitiveDataLogging()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            if (log is not null)
            {
                optionsBuilder.LogTo(log);
            }
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(b =>
            {
                b.ToCollection(collection).Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Level).HasConversion<string>();
                b.OwnsOne(x => x.Place);
            });
    }
}
