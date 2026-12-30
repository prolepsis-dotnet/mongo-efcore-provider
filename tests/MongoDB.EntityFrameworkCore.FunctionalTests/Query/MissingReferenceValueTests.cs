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
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A value of a reference that is not there, cast to a nullable type, is null: also as an argument of a constructor, which the client computes, and as a
/// converted value in a whole composite key. Each result is compared with the same query over objects, written with <c>?.</c>.
/// </summary>
public class MissingReferenceValueTests(MissingReferenceValueTests.Fixture fixture) : IClassFixture<MissingReferenceValueTests.Fixture>
{
    private static readonly Dictionary<string, (Func<Db, IEnumerable<object?>> Query, Func<List<Order>, IEnumerable<object?>> Expected)> Queries = new()
    {
        // Arguments of a constructor
        ["Record"] = Select(q => q.Select(o => new Row<int?>(o.Name, (int?)o.Customer!.Rank)), o => new Row<int?>(o.Name, o.Customer?.Rank)),
        ["Tuple"] = Select(q => q.Select(o => new Tuple<string?, int?>(o.Name, o.Customer!.Rank)), o => new Tuple<string?, int?>(o.Name, o.Customer?.Rank)),
        ["Struct"] = Select(q => q.Select(o => (object)new KeyValuePair<string?, int?>(o.Name, o.Customer!.Rank)), o => new KeyValuePair<string?, int?>(o.Name, o.Customer?.Rank)),
        ["Key_of_the_reference"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Customer!.Id)), o => new Row<int?>(o.Name, o.Customer?.Id)),
        ["Converted_enum"] = Select(q => q.Select(o => new Row<Level?>(o.Name, o.Customer!.Level)), o => new Row<Level?>(o.Name, o.Customer?.Level)),
        ["Bool"] = Select(q => q.Select(o => new Row<bool?>(o.Name, o.Customer!.Active)), o => new Row<bool?>(o.Name, o.Customer?.Active)),
        ["Date"] = Select(q => q.Select(o => new Row<DateTime?>(o.Name, o.Customer!.Since)), o => new Row<DateTime?>(o.Name, o.Customer?.Since)),
        ["Local_date"] = Select(q => q.Select(o => new Row<DateTime?>(o.Name, o.Customer!.Local)), o => new Row<DateTime?>(o.Name, o.Customer?.Local)),
        ["Decimal"] = Select(q => q.Select(o => new Row<decimal?>(o.Name, o.Customer!.Price)), o => new Row<decimal?>(o.Name, o.Customer?.Price)),
        ["As_another_number"] = Select(q => q.Select(o => new Row<long?>(o.Name, (long?)o.Customer!.Rank)), o => new Row<long?>(o.Name, o.Customer?.Rank)),
        ["Computed"] = Select(q => q.Select(o => new Row<int?>(o.Name, (int?)o.Customer!.Rank + 1)), o => new Row<int?>(o.Name, o.Customer?.Rank + 1)),
        ["Computed_ahead_of_the_cast"] = Select(q => q.Select(o => new Row<int?>(o.Name, (int?)(o.Customer!.Rank + 1))), o => new Row<int?>(o.Name, o.Customer?.Rank + 1)),
        ["Coalesced"] = Select(q => q.Select(o => new Row<int>(o.Name, (int?)o.Customer!.Rank ?? -1)), o => new Row<int>(o.Name, o.Customer?.Rank ?? -1)),
        ["After_a_null_check"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Customer == null ? null : (int?)o.Customer.Rank)), o => new Row<int?>(o.Name, o.Customer?.Rank)),
        ["Two_references"] = Select(q => q.Select(o => new Row<int?>(o.Customer!.Name, o.Other!.Rank)), o => new Row<int?>(o.Customer?.Name, o.Other?.Rank)),
        ["Owned_by_the_reference"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Customer!.Home!.Number)), o => new Row<int?>(o.Name, o.Customer?.Home?.Number)),
        ["Owned"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Home!.Number)), o => new Row<int?>(o.Name, o.Home?.Number)),
        ["Reference_of_a_reference"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Customer!.Parent!.Rank)), o => new Row<int?>(o.Name, o.Customer?.Parent?.Rank)),
        ["Beside_the_entity"] = Select(
            q => q.Select(o => new Tuple<Order, int?>(o, o.Customer!.Rank)).AsEnumerable().Select(r => (object?)(r.Item1.Id, r.Item2)), o => (o.Id, o.Customer?.Rank)),
        ["Left_join"] = (
            db => from o in db.Orders
                  join c in db.Customers on o.CustomerId equals c.Id into customers
                  from c in customers.DefaultIfEmpty()
                  orderby o.Id
                  select new Row<int?>(o.Name, c.Rank),
            x => x.Select(o => new Row<int?>(o.Name, o.Customer?.Rank))),
        ["Filtered"] = (
            db => db.Orders.Where(o => o.Customer != null).OrderBy(o => o.Id).Select(o => new Row<int>(o.Name, o.Customer!.Rank)),
            x => x.Where(o => o.Customer != null).Select(o => new Row<int>(o.Name, o.Customer!.Rank))),

        // Whole composite keys
        ["Key"] = Group(q => q.GroupBy(o => new { L = (Level?)o.Customer!.Level }).Select(g => g.Key), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => g.Key)),
        ["Key_with_two_members"] = Group(q => q.GroupBy(o => new { o.Name, L = (Level?)o.Customer!.Level }).Select(g => g.Key), x => x.GroupBy(o => new { o.Name, L = o.Customer?.Level }).Select(g => g.Key)),
        ["Key_in_an_object"] = Group(q => q.GroupBy(o => new { L = (Level?)o.Customer!.Level }).Select(g => new { g.Key, N = g.Count() }), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => new { g.Key, N = g.Count() })),
        ["Key_and_its_member"] = Group(q => q.GroupBy(o => new { L = (Level?)o.Customer!.Level }).Select(g => new { g.Key, g.Key.L }), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => new { g.Key, g.Key.L })),
        ["Key_after_a_null_check"] = Group(q => q.GroupBy(o => new { L = o.Customer == null ? null : (Level?)o.Customer.Level }).Select(g => g.Key), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => g.Key)),
        ["Key_with_converted_text"] = Group(q => q.GroupBy(o => new { o.Customer!.Code }).Select(g => g.Key), x => x.GroupBy(o => new { Code = o.Customer?.Code }).Select(g => g.Key)),
        ["Key_with_a_number"] = Group(q => q.GroupBy(o => new { R = (int?)o.Customer!.Rank }).Select(g => g.Key), x => x.GroupBy(o => new { R = o.Customer?.Rank }).Select(g => g.Key)),
        ["Row_as_the_key"] = Group(q => q.Select(o => new { L = (Level?)o.Customer!.Level }).GroupBy(r => r).Select(g => g.Key), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => g.Key)),
    };

    public static TheoryData<string, MongoQueryProvider> Cases
    {
        get
        {
            var cases = new TheoryData<string, MongoQueryProvider>();
            foreach (var name in Queries.Keys)
            {
                cases.Add(name, MongoQueryProvider.NativeOnly);
                cases.Add(name, MongoQueryProvider.Native);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Matches_the_query_over_objects(string name, MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        var (query, expected) = Queries[name];
        Assert.Equal(expected(Fixture.Orders), query(db));
    }

    [Fact]
    public void A_value_that_cannot_be_null_throws()
    {
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = fixture.Create(mode);
            Throws(() => db.Orders.Select(o => new Row<int>(o.Name, o.Customer!.Rank)).ToList());
            Throws(() => db.Orders.Select(o => new Row<int>(o.Name, o.Customer!.Rank + 1)).ToList());
            Throws(() => db.Orders.Select(o => new Row<Level>(o.Name, o.Customer!.Level)).ToList());
            Throws(() => db.Orders.Select(o => new Row<int>(o.Name, o.Customer!.Home!.Number)).ToList());
        }

        static void Throws(Func<object> query)
            => Assert.IsNotType<NativeTranslationNotSupportedException>(Assert.Throws<InvalidOperationException>(query));
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_required_value_that_a_document_lacks_is_null_in_a_nullable_member_of_the_key(MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        Assert.Null(Assert.Single(db.Incomplete.GroupBy(o => new { L = (Level?)o.Level }).Select(g => g.Key).ToList()).L);
        Assert.Null(Assert.Single(db.Incomplete.GroupBy(o => new { o.Code }).Select(g => g.Key).ToList()).Code);
        Assert.Null(Assert.Single(db.Incomplete.GroupBy(o => new { o.Code }).Select(g => g.Key.Code).ToList()));
    }

    private static (Func<Db, IEnumerable<object?>>, Func<List<Order>, IEnumerable<object?>>) Select(
        Func<IQueryable<Order>, IEnumerable<object?>> query, Func<Order, object?> expected)
        => (db => query(db.Orders.OrderBy(o => o.Id)), x => x.Select(expected));

    private static (Func<Db, IEnumerable<object?>>, Func<List<Order>, IEnumerable<object?>>) Group(
        Func<IQueryable<Order>, IEnumerable<object?>> query, Func<List<Order>, IEnumerable<object?>> expected)
        => (db => query(db.Orders).AsEnumerable().OrderBy(r => r!.ToString(), StringComparer.Ordinal), x => expected(x).OrderBy(r => r!.ToString(), StringComparer.Ordinal));

    public record Row<T>(string? Name, T Value);

    public enum Level { Low, High }

    public class Home
    {
        public int Number { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Rank { get; set; }
        public Level Level { get; set; }
        public bool Active { get; set; }
        public DateTime Since { get; set; }
        public DateTime Local { get; set; }
        public decimal Price { get; set; }
        public string Code { get; set; } = "";
        public Home? Home { get; set; }
        public int? ParentId { get; set; }
        public Customer? Parent { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public Home? Home { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public int? OtherId { get; set; }
        public Customer? Other { get; set; }
    }

    public class Incomplete
    {
        public int Id { get; set; }
        public Level Level { get; set; }
        public string Code { get; set; } = "";
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;
        public DbSet<Incomplete> Incomplete { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.OwnsOne(o => o.Home);
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
                b.HasOne(o => o.Other).WithMany().HasForeignKey(o => o.OtherId);
            });
            modelBuilder.Entity<Incomplete>(b =>
            {
                b.Property(o => o.Level).HasConversion<string>();
                b.Property(o => o.Code).HasConversion(v => "#" + v, v => v.Substring(1));
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.Level).HasConversion<string>();
                b.Property(c => c.Code).HasConversion(v => "#" + v, v => v.Substring(1));
                b.Property(c => c.Local).HasDateTimeKind(DateTimeKind.Local);
                b.OwnsOne(c => c.Home);
                b.HasOne(c => c.Parent).WithMany().HasForeignKey(c => c.ParentId);
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Order> Orders
        {
            get
            {
                var first = Create(1, null, new() { Number = 5 });
                var second = Create(2, first, null);
                return
                [
                    new() { Id = 1, Name = "a", Customer = first, CustomerId = 1, Other = second, OtherId = 2, Home = new() { Number = 3 } },
                    new() { Id = 2, Name = "b", Customer = second, CustomerId = 2 },
                    new() { Id = 3, Name = "c", Other = first, OtherId = 1 },
                    new() { Id = 4 },
                    new() { Id = 5, Name = "a", Customer = first, CustomerId = 1, Home = new() }
                ];

                static Customer Create(int n, Customer? parent, Home? home)
                    => new()
                    {
                        Id = n, Name = "c" + n, Rank = n, Level = n == 1 ? Level.High : Level.Low, Active = n == 1, Price = n + 0.5m, Code = "x" + n, Home = home,
                        Since = new DateTime(2020, 1, n, 0, 0, 0, DateTimeKind.Utc), Local = new DateTime(2020, 1, n, 0, 0, 0, DateTimeKind.Local), Parent = parent, ParentId = parent?.Id
                    };
            }
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create(MongoQueryProvider.NativeOnly);
            db.AddRange(Orders);
            await db.SaveChangesAsync();
            await MongoDatabase.GetCollection<BsonDocument>("Incomplete").InsertOneAsync(new() { ["_id"] = 1 });
        }

        public Db Create(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
