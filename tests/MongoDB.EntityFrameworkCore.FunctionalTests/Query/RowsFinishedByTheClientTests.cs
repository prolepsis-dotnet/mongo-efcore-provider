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
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Rows that the client finishes: what a condition guards isn't computed for every row (#753), objects that the query makes are compared by their members
/// (#752), and an entity that the selector doesn't take isn't tracked (#751).
/// </summary>
public class RowsFinishedByTheClientTests(RowsFinishedByTheClientTests.Fixture fixture) : IClassFixture<RowsFinishedByTheClientTests.Fixture>
{
    // Each of these is compared with the same query over objects. Some quantities are 0, and one is negative.
    private static readonly Dictionary<string, Func<IQueryable<Order>, IEnumerable<object?>>> Guarded = new()
    {
        ["Conditional_between_objects"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 / o.Qty } }),
        ["Conditional_the_other_way_round"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty != 0 ? new Dto { Id = 10 / o.Qty } : new Dto { Id = 0 } }),
        ["Conditional_between_numbers"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? 0 : 10 / o.Qty }),
        ["Conditional_in_a_conditional"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : o.Id == 1 ? new Dto { Id = 10 / o.Qty } : new Dto { Id = 20 / o.Qty } }),
        ["Test_that_divides_in_a_guarded_branch"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : 10 / o.Qty > 2 ? new Dto { Id = 1 } : new Dto { Id = 2 } }),
        ["Modulo"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 % o.Qty } }),
        ["Division_of_doubles"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { V = 0 } : new Dto { V = 10.0 / o.Qty } }),
        ["Square_root"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty < 0 ? new Dto { V = -1 } : new Dto { V = Math.Sqrt(o.Qty) } }),
        ["Logarithm"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty <= 0 ? new Dto { V = -1 } : new Dto { V = Math.Log10(o.Qty) } }),
        ["Division_by_a_joined_member"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Customer.Rank == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 / o.Customer.Rank } }),
        ["Division_by_a_constant"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = o.Qty / 2 } }),
        ["Own_method_after_and"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty != 0 && IsLarge(10 / o.Qty) }),
        ["Own_method_after_or"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 || IsLarge(10 / o.Qty) }),
        ["Own_method_in_a_conditional"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? 0 : Increment(10 / o.Qty) }),
        ["Own_method_after_coalesce"] = q => q.OrderBy(o => o.Id).Select(o => new { o.Customer!.Name, R = o.Given ?? Increment(10 / o.Qty) }),
        ["SelectMany_own_method_after_and"] = q => q.OrderBy(o => o.Id).SelectMany(o => o.Lines).Select(l => l.V != 0 && IsLarge(10 / l.V)).AsEnumerable().Cast<object?>(),
        ["SelectMany_own_method_in_a_conditional"] = q => q.OrderBy(o => o.Id).SelectMany(o => o.Lines).Select(l => l.V != 0 ? Increment(10 / l.V) : 0)
            .AsEnumerable().Cast<object?>(),
        ["SelectMany_objects"] = q => q.OrderBy(o => o.Id).SelectMany(o => o.Lines, (o, l) => new { o.Id, R = l.V == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 / l.V } }),
        ["Without_a_join"] = q => q.OrderBy(o => o.Id).Select(o => new { R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = 10 / o.Qty } }),
        ["Group"] = q => q.GroupBy(o => o.Qty).Select(g => new { g.Key, R = g.Key == 0 ? new Dto { Id = 0 } : new Dto { Id = g.Sum(o => o.Id) } })
            .AsEnumerable().OrderBy(r => r.Key),
        ["Count_of_a_list_in_a_branch"] = q => q.OrderBy(o => o.Id)
            .Select(o => new { o.Customer!.Name, R = o.Qty == 0 ? new Dto { Id = 0 } : new Dto { Id = o.Lines.Count } })
    };

    public static TheoryData<string> GuardedCases => [.. Guarded.Keys];

    [Theory, MemberData(nameof(GuardedCases))]
    public void What_a_condition_guards_gives_what_LINQ_to_objects_gives(string name)
    {
        using var db = fixture.Create();
        Assert.Equal(Guarded[name](Fixture.Orders.AsQueryable()).Select(r => r?.ToString()).ToList(), Guarded[name](db.Orders).Select(r => r?.ToString()).ToList());
    }

    [Fact]
    public void A_division_that_nothing_guards_still_fails()
    {
        using var db = fixture.Create();
        Assert.ThrowsAny<Exception>(() => db.Orders.Select(o => new { o.Customer!.Name, R = new Dto { Id = 10 / o.Qty } }).ToList());
    }

    // The names are "a", "A", "b" and null, and each customer has the same text.
    private static readonly Dictionary<string, (int Count, Func<IQueryable<Customer>, IEnumerable<object?>> Query)> Distincts = new()
    {
        ["ToUpper"] = (3, q => q.Select(c => new Dto { N = c.Name!.ToUpper() }).Distinct()),
        ["ToLower"] = (3, q => q.Select(c => new Dto { N = c.Name!.ToLower() }).Distinct()),
        ["Without_a_change_of_case"] = (4, q => q.Select(c => new Dto { N = c.Name }).Distinct()),
        ["Two_members"] = (4, q => q.Select(c => new Dto { N = c.Name!.ToUpper(), Id = c.Rank }).Distinct()),
        ["Inside_an_anonymous_object"] = (3, q => q.Select(c => new { D = new Dto { N = c.Name!.ToUpper() } }).Distinct()),
        ["Inside_an_object"] = (3, q => q.Select(c => new Outer { D = new Dto { N = c.Name!.ToUpper() } }).Distinct()),
        ["Anonymous"] = (3, q => q.Select(c => new { N = c.Name!.ToUpper() }).Distinct()),
        ["Own_Equals_is_not_asked"] = (3, q => q.Select(c => new AlwaysEqual { N = c.Name!.ToUpper() }).Distinct()),
        ["Own_Equals_is_not_asked_by_the_server_either"] = (4, q => q.Select(c => new AlwaysEqual { N = c.Name }).Distinct()),
        ["Field"] = (3, q => q.Select(c => new WithField { N = c.Name!.ToUpper() }).Distinct())
    };

    public static TheoryData<string> DistinctCases => [.. Distincts.Keys];

    [Theory, MemberData(nameof(DistinctCases))]
    public async Task Distinct_compares_the_members_of_made_objects(string name)
    {
        await using var db = fixture.Create();
        var (count, query) = Distincts[name];
        var rows = query(db.Customers);
        Assert.Equal(count, rows.ToList().Count);
        Assert.Equal(count, (await ((IQueryable<object?>)rows).ToListAsync(TestContext.Current.CancellationToken)).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_entity_that_coalesce_leaves_out_is_not_tracked(bool inObject)
    {
        using var db = fixture.Create();
        var query = db.Employees.OrderBy(e => e.Id);
        var result = inObject ? query.Select(e => new { E = e.Manager ?? e }).ToList().Select(r => r.E).ToList() : query.Select(e => e.Manager ?? e).ToList();

        Assert.Equal([1, 1], result.Select(e => e.Id));
        Assert.Same(result[0], result[1]);
        Assert.Equal(["Employee 1"], Tracked(db));
        Assert.Empty(result[0].Reports);
    }

    [Fact]
    public void An_entity_in_a_branch_that_is_not_taken_is_not_tracked()
    {
        using (var db = fixture.Create())
        {
            Assert.Equal([1, 1], db.Employees.OrderBy(e => e.Id).Select(e => e.Id == 2 ? e.Manager! : e).ToList().Select(e => e.Id));
            Assert.Equal(["Employee 1"], Tracked(db));
        }

        using (var db = fixture.Create())
        {
            _ = db.Orders.OrderBy(o => o.Id).Select(o => new { o.Id, C = o.Id > 3 ? o.Customer : null }).ToList();
            Assert.Equal(["Customer 4"], Tracked(db));
        }
    }

    [Fact]
    public void An_entity_that_is_also_taken_without_a_condition_is_tracked()
    {
        using var db = fixture.Create();
        var result = db.Employees.OrderBy(e => e.Id).Select(e => new { e, M = e.Manager ?? e }).ToList();
        Assert.Equal([1, 1], result.Select(r => r.M.Id));
        Assert.Equal(["Employee 1", "Employee 2"], Tracked(db));
        Assert.Same(result[0].e, result[1].M);
    }

    [Fact]
    public void Entities_that_are_always_taken_are_still_read_off_the_cursor()
    {
        using var db = fixture.Create();
        Assert.Multiple(
            () => AssertStreams(true, db.Orders.Select(o => new { o, o.Qty })),
            () => AssertStreams(true, db.Orders.Select(o => new { o, o.Customer })),
            () => AssertStreams(true, db.Orders.Select(o => new { o, Name = o.Customer == null ? null : o.Customer.Name })),
            () => AssertStreams(true, db.Orders.Select(o => new { o, R = o.Qty == 0 ? 0 : 1 })),
            () => AssertStreams(true, db.Employees.AsNoTracking().Select(e => e.Manager ?? e)),
            () => AssertStreams(false, db.Employees.Select(e => e.Manager ?? e)));
    }

    private static void AssertStreams<T>(bool expected, IQueryable<T> query)
    {
        using var enumerator = query.GetEnumerator();
        var rowType = enumerator.GetType().GetGenericArguments()[0];
        Assert.True(MongoProjectedRowState.IsRowType(rowType) == expected, $"{query.Expression}: {rowType}");
    }

    private static IEnumerable<string> Tracked(DbContext db)
        => db.ChangeTracker.Entries().Select(e => e.Metadata.ClrType.Name + " " + e.Property("Id").CurrentValue).Order();

    private static bool IsLarge(int value)
        => value > 3;

    private static int Increment(int value)
        => value + 1;

    public class Dto
    {
        public int Id { get; set; }
        public double V { get; set; }
        public string? N { get; set; }

        public override string ToString()
            => FormattableString.Invariant($"{Id} {V:R} {N}");
    }

    public class Outer
    {
        public Dto? D { get; set; }
    }

    public class WithField
    {
        public string? N;
    }

    public class AlwaysEqual
    {
        public string? N { get; set; }

        public override bool Equals(object? obj)
            => obj is AlwaysEqual;

        public override int GetHashCode()
            => 1;
    }

    public class Customer
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Rank { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public int Qty { get; set; }
        public int? Given { get; set; }
        public int CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public class Line
    {
        public int V { get; set; }
    }

    public class Employee
    {
        public int Id { get; set; }
        public int? ManagerId { get; set; }
        public Employee? Manager { get; set; }
        public List<Employee> Reports { get; set; } = [];
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;
        public DbSet<Employee> Employees { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.OwnsMany(o => o.Lines);
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<Employee>().HasOne(e => e.Manager).WithMany(e => e.Reports).HasForeignKey(e => e.ManagerId);
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Order> Orders =>
        [
            New(1, 5, "a", 1, null, 2, 0), New(2, 0, "A", 0, 7), New(3, -4, "b", 2, null, 5), New(4, 3, null, 3, 8, 0)
        ];

        private static Order New(int id, int qty, string? name, int rank, int? given, params int[] lines)
            => new()
            {
                Id = id, Qty = qty, Given = given, CustomerId = id, Customer = new() { Id = id, Name = name, Rank = rank }, Lines = lines.Select(v => new Line { V = v }).ToList()
            };

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create();
            db.AddRange(Orders);
            db.AddRange(new Employee { Id = 1 }, new Employee { Id = 2, ManagerId = 1 });
            await db.SaveChangesAsync();
        }

        public Db Create()
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
    }
}
