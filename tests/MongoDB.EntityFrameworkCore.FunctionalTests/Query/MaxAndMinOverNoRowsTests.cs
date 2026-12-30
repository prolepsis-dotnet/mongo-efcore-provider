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
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Max</c> and <c>Min</c> without a value to choose from: null if the type can be null, also for text, and an exception otherwise, as in .NET.
/// Each result is compared with the same query over objects. The driver's own LINQ provider throws for every type.
/// </summary>
public class MaxAndMinOverNoRowsTests(MaxAndMinOverNoRowsTests.Fixture fixture) : IClassFixture<MaxAndMinOverNoRowsTests.Fixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Order>, object?>> Queries = new()
    {
        // No rows
        ["Text_Max"] = q => q.Where(o => o.Id > 100).Max(o => o.Name),
        ["Text_Min"] = q => q.Where(o => o.Id > 100).Min(o => o.Name),
        ["Text_Select"] = q => q.Where(o => o.Id > 100).Select(o => o.Name).Max(),
        ["Text_Select_Min"] = q => q.Where(o => o.Id > 100).Select(o => o.Name).Min(),
        ["Text_computed"] = q => q.Where(o => o.Id > 100).Max(o => o.Name + "x"),
        ["Text_Distinct"] = q => q.Where(o => o.Id > 100).Select(o => o.Name).Distinct().Max(),
        ["Text_Concat"] = q => q.Where(o => o.Id > 100).Select(o => o.Name).Concat(q.Where(o => o.Id > 200).Select(o => o.Name)).Max(),
        ["Text_Union"] = q => q.Where(o => o.Id > 100).Select(o => o.Name).Union(q.Where(o => o.Id > 200).Select(o => o.Name)).Min(),
        ["Text_groups"] = q => q.Where(o => o.Id > 100).GroupBy(o => o.Rank).Select(g => g.Max(o => o.Name)).Max(),
        ["Text_page"] = q => q.OrderBy(o => o.Id).Skip(100).Take(5).Max(o => o.Name),
        ["Text_owned"] = q => q.Where(o => o.Id > 100).Max(o => o.Home!.City),
        ["Text_of_the_elements"] = q => q.Where(o => o.Id > 100).SelectMany(o => o.Tags).Max(t => t.Text),
        ["Nullable_number"] = q => q.Where(o => o.Id > 100).Max(o => o.Score),
        ["Nullable_ObjectId"] = q => q.Where(o => o.Id > 100).Max(o => o.Token),
        ["Nullable_date"] = q => q.Where(o => o.Id > 100).Min(o => o.Paid),
        ["Nullable_average"] = q => q.Where(o => o.Id > 100).Average(o => o.Score),
        ["Number_as_nullable"] = q => q.Where(o => o.Id > 100).Max(o => (int?)o.Rank),

        // Rows without a value
        ["Text_of_nulls"] = q => q.Where(o => o.Id == 1).Max(o => o.Note),
        ["Text_of_nulls_Min"] = q => q.Where(o => o.Id == 1).Select(o => o.Note).Min(),
        ["Text_of_a_missing_object"] = q => q.Where(o => o.Id == 1).Max(o => o.Home!.City),

        // Rows with values
        ["Text_with_rows"] = q => q.Max(o => o.Name),
        ["Text_with_rows_Min"] = q => q.Select(o => o.Name).Min(),
        ["Text_with_a_null"] = q => q.Max(o => o.Note),
        ["Text_with_a_null_Min"] = q => q.Min(o => o.Note),
    };

    private static readonly Dictionary<string, Func<IQueryable<Order>, object?>> Refused = new()
    {
        ["Number"] = q => q.Where(o => o.Id > 100).Max(o => o.Rank),
        ["Number_Min"] = q => q.Where(o => o.Id > 100).Select(o => o.Rank).Min(),
        ["Number_Distinct"] = q => q.Where(o => o.Id > 100).Select(o => o.Rank).Distinct().Max(),
        ["Date"] = q => q.Where(o => o.Id > 100).Max(o => o.Made),
        ["Enum"] = q => q.Where(o => o.Id > 100).Min(o => o.Kind),
        ["Average"] = q => q.Where(o => o.Id > 100).Average(o => o.Rank),
    };

    public static TheoryData<string, MongoQueryProvider> Cases => All(Queries.Keys);
    public static TheoryData<string, MongoQueryProvider> RefusedCases => All(Refused.Keys);

    private static TheoryData<string, MongoQueryProvider> All(IEnumerable<string> names)
    {
        var cases = new TheoryData<string, MongoQueryProvider>();
        foreach (var name in names)
        {
            cases.Add(name, MongoQueryProvider.NativeOnly);
            cases.Add(name, MongoQueryProvider.Native);
        }

        return cases;
    }

    [Theory, MemberData(nameof(Cases))]
    public void Gives_what_LINQ_to_objects_gives(string name, MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        Assert.Equal(Queries[name](Fixture.Orders.Select(WithoutNullObject).AsQueryable()), Queries[name](db.Orders));

        // C# would throw for `o.Home.City` without a Home; in a query it is null.
        static Order WithoutNullObject(Order order)
        {
            order.Home ??= new Address { City = null! };
            return order;
        }
    }

    [Theory, MemberData(nameof(RefusedCases))]
    public void Throws_for_a_type_that_cannot_be_null(string name, MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        Assert.Throws<InvalidOperationException>(() => Refused[name](Fixture.Orders.AsQueryable()));
        Assert.Contains("no elements", Assert.Throws<InvalidOperationException>(() => Refused[name](db.Orders)).Message);
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public async Task Text_is_null_in_an_async_query_too(MongoQueryProvider mode)
    {
        await using var db = fixture.Create(mode);
        Assert.Null(await db.Orders.Where(o => o.Id > 100).MaxAsync(o => o.Name));
        Assert.Null(await db.Orders.Where(o => o.Id > 100).Select(o => o.Name).MinAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.Orders.Where(o => o.Id > 100).MaxAsync(o => o.Rank));
    }

    public enum Kind { Small, Large }

    public class Order
    {
        public int Id { get; set; }
        public int Rank { get; set; }
        public string Name { get; set; } = "";
        public string? Note { get; set; }
        public int? Score { get; set; }
        public ObjectId? Token { get; set; }
        public DateTime? Paid { get; set; }
        public DateTime Made { get; set; }
        public Kind Kind { get; set; }
        public Address? Home { get; set; }
        public List<Tag> Tags { get; set; } = [];
    }

    public class Address
    {
        public string City { get; set; } = "";
    }

    public class Tag
    {
        public string Text { get; set; } = "";
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Order>(b =>
            {
                b.OwnsOne(o => o.Home);
                b.OwnsMany(o => o.Tags);
            });
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Order> Orders =>
        [
            new() { Id = 1, Rank = 2, Name = "b", Made = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            new() { Id = 2, Rank = 1, Name = "a", Note = "n", Score = 3, Home = new() { City = "Oslo" }, Tags = [new() { Text = "t" }], Made = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc) },
            new() { Id = 3, Rank = 2, Name = "c", Note = "m", Kind = Kind.Large, Made = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc) }
        ];

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create(MongoQueryProvider.NativeOnly);
            db.AddRange(Orders);
            await db.SaveChangesAsync();
        }

        public Db Create(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
