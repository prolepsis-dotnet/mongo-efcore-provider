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
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A converter of the user's that stores a value of a non-nullable property as null (#737): the null is read through it, also where a whole entity is loaded.
/// Each result is compared with the same query over objects.
/// </summary>
public class ValueStoredAsNullTests(ValueStoredAsNullTests.Fixture fixture) : IClassFixture<ValueStoredAsNullTests.Fixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Row>, IEnumerable<object?>>> Queries = new()
    {
        ["Entity"] = q => q.OrderBy(x => x.Id).AsEnumerable().Select(x => (object?)(x.Number, x.Text, x.Place.Number)),
        ["Entity_without_tracking"] = q => q.AsNoTracking().OrderBy(x => x.Id).AsEnumerable().Select(x => (object?)(x.Number, x.Text, x.Place.Number)),
        ["Entity_in_an_object"] = q => q.OrderBy(x => x.Id).Select(x => new { x, x.Id }).AsEnumerable().Select(r => (object?)(r.x.Number, r.x.Text)),
        ["Entity_of_a_reference"] = q => q.Include(x => x.Parent).OrderBy(x => x.Id).AsEnumerable().Select(x => (object?)x.Parent?.Number),
        ["Single"] = q => q.OrderBy(x => x.Id).Select(x => x.Number).AsEnumerable().Cast<object?>(),
        ["Single_stored_as_text"] = q => q.OrderBy(x => x.Id).Select(x => x.Text).AsEnumerable().Cast<object?>(),
        ["Member"] = q => q.OrderBy(x => x.Id).Select(x => new { x.Id, x.Number, x.Text }),
        ["Member_of_an_owned_object"] = q => q.OrderBy(x => x.Id).Select(x => new { x.Id, x.Place.Number }),
        ["Nested"] = q => q.OrderBy(x => x.Id).Select(x => new { N = new { x.Number, x.Text } }),
        ["Argument_of_a_client_method"] = q => q.OrderBy(x => x.Id).Select(x => Describe(x.Number)),
        ["Distinct"] = q => q.Select(x => x.Number).Distinct().AsEnumerable().Order().Cast<object?>(),
        ["Filter"] = q => q.Where(x => x.Number == -1).OrderBy(x => x.Id).Select(x => x.Id).AsEnumerable().Cast<object?>(),
        ["Nullable_cast_of_a_reference"] = q => q.OrderBy(x => x.Id).Select(x => x.Parent == null ? null : (int?)x.Parent.Id).AsEnumerable().Cast<object?>(),
    };

    private static string Describe(int number) => $"<{number}>";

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
    public void Is_stored_as_null()
    {
        var document = fixture.MongoDatabase.GetCollection<BsonDocument>("Rows").Find(new BsonDocument("_id", 1)).Single();
        Assert.Equal(BsonNull.Value, document["Number"]);
        Assert.Equal(BsonNull.Value, document["Text"]);
    }

    // The converter can't read the null, so the document doesn't fit the model.
    [Fact]
    public void A_null_that_the_converter_cannot_read_still_throws_in_a_projection()
    {
        using var db = fixture.Create();
        fixture.MongoDatabase.GetCollection<BsonDocument>("Others").InsertOne(new BsonDocument { { "_id", 1 }, { "Parsed", BsonNull.Value }, { "Level", BsonNull.Value } });
        Assert.Contains("is null for required", Assert.Throws<InvalidOperationException>(() => db.Others.Select(x => x.Parsed).ToList()).Message);
        Assert.Contains("is null for required", Assert.Throws<InvalidOperationException>(() => db.Others.Select(x => x.Level).ToList()).Message);
        Assert.Equal(0, db.Others.Single().Parsed);
    }

    public enum Level { None, High }

    public class Row
    {
        public int Id { get; set; }
        public string G { get; set; } = "g";
        public int Number { get; set; }
        public int Text { get; set; }
        public Place Place { get; set; } = new();
        public int? ParentId { get; set; }
        public Parent? Parent { get; set; }
    }

    public class Place
    {
        public int Number { get; set; }
    }

    public class Parent
    {
        public int Id { get; set; }
        public int Number { get; set; }
    }

    public class Other
    {
        public int Id { get; set; }
        public int Parsed { get; set; }
        public Level Level { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Row> Rows { get; set; } = null!;
        public DbSet<Other> Others { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var converter = new ValueConverter<int, int?>(v => v == -1 ? null : v, v => v ?? -1);
            modelBuilder.Entity<Row>(b =>
            {
                b.Property(x => x.Number).HasConversion(converter);
                b.Property(x => x.Text).HasConversion(new ValueConverter<int, string?>(v => v == -1 ? null : v.ToString(), v => v == null ? -1 : int.Parse(v)));
                b.OwnsOne(x => x.Place).Property(x => x.Number).HasConversion(converter);
                b.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId);
            });
            modelBuilder.Entity<Parent>().Property(x => x.Number).HasConversion(converter);
            modelBuilder.Entity<Other>(b =>
            {
                b.Property(x => x.Parsed).HasConversion(v => v.ToString(), v => int.Parse(v));
                b.Property(x => x.Level).HasConversion<string>();
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Row> Rows
        {
            get
            {
                var parent = new Parent { Id = 1, Number = -1 };
                return [New(1, -1, parent), New(2, 0, null), New(3, 7, parent)];
            }
        }

        private static Row New(int id, int number, Parent? parent)
            => new() { Id = id, Number = number, Text = number, Place = new() { Number = number }, Parent = parent, ParentId = parent?.Id };

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create();
            db.AddRange(Rows);
            await db.SaveChangesAsync();
        }

        public Db Create()
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
