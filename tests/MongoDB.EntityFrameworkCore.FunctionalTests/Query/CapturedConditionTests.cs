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
/// A condition that is only known when the query runs (<c>tenant == null || x.Tenant == tenant</c>). Its value is never sent as
/// <c>$expr: false</c>: servers before 8.3 don't use an index beside that (#659). Each query runs with both values of the condition, in turn,
/// because the second run takes the query from the cache.
/// </summary>
[XUnitCollection("QueryTests")]
public class CapturedConditionTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Customer
    {
        public int Id { get; set; }
        public string Tenant { get; set; } = "";
        public List<Order> Orders { get; set; } = [];
    }

    public class Order
    {
        public int Id { get; set; }
        public string Tenant { get; set; } = "";
        public bool Open { get; set; }
        public int CustomerId { get; set; }
        public Customer Customer { get; set; } = null!;
    }

    private sealed class TenantContext(DbContextOptions options, string prefix, string? tenant) : DbContext(options)
    {
        public string? Tenant { get; } = tenant;
        public DbSet<Customer> Customers => Set<Customer>();
        public DbSet<Order> Orders => Set<Order>();

        // The model, and so the filter, is cached for each prefix: the contexts of a test share it.
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Customer>().ToCollection(prefix + "c").HasQueryFilter(c => Tenant == null || c.Tenant == Tenant);
            mb.Entity<Order>().ToCollection(prefix + "o").HasQueryFilter(o => Tenant == null || o.Tenant == Tenant);
        }

        public string Prefix => prefix;
    }

    private sealed class PrefixCacheKeyFactory : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (((TenantContext)context).Prefix, designTime);
    }

    private static string Ids(IEnumerable<int> ids) => string.Join(",", ids.Order());

    private static readonly Dictionary<string, (Func<TenantContext, string> Run, string All, string OfOne)> FilteredQueries = new()
    {
        ["entities"] = (db => Ids(db.Orders.ToList().Select(o => o.Id)), "1,2,3,4", "1,4"),
        ["count"] = (db => db.Orders.Count().ToString(), "4", "2"),
        ["with_another_filter"] = (db => Ids(db.Orders.Where(o => o.Open).Select(o => o.Id).ToList()), "1,2", "1"),
        ["joined"] = (db => Ids(db.Orders.Where(o => o.Customer.Id < 3).Select(o => o.Id).ToList()), "1,2,3", "1"),
        ["included_collection"] = (
            db => string.Join(" ", db.Customers.Include(c => c.Orders).AsEnumerable().OrderBy(c => c.Id).Select(c => $"{c.Id}:{Ids(c.Orders.Select(o => o.Id))}")),
            "1:1,3 2:2 3:4", "1:1 3:4"),
        ["counted_collection"] = (
            db => string.Join(" ", db.Customers.Select(c => new { c.Id, N = c.Orders.Count() }).AsEnumerable().OrderBy(c => c.Id).Select(c => $"{c.Id}:{c.N}")),
            "1:2 2:1 3:1", "1:1 3:1"),
        ["union"] = (db => Ids(db.Orders.Where(o => o.Id == 1).Union(db.Orders.Where(o => o.Id > 2)).ToList().Select(o => o.Id)), "1,3,4", "1,4"),
#if !EF8 // bulk operations need EF9
        ["update"] = (db => db.Orders.ExecuteUpdate(s => s.SetProperty(o => o.Open, o => o.Open)).ToString(), "4", "2")
#endif
    };

    public static TheoryData<string> FilteredQueryNames => [.. FilteredQueries.Keys];

    [Theory]
    [MemberData(nameof(FilteredQueryNames))]
    public void A_query_filter_that_can_be_switched_off(string query)
    {
        var (run, all, ofOne) = FilteredQueries[query];
        var prefix = Seed();

        AssertRows("T1", ofOne);
        AssertRows(null, all);
        AssertRows("T1", ofOne);

        void AssertRows(string? tenant, string expected)
        {
            List<string> logs = [];
            using var db = CreateContext(prefix, tenant, logs);
            Assert.Equal(expected, run(db));
            AssertNoFalseExpression(logs);
        }
    }

    // The parameters of a compiled query are never evaluated ahead, unlike a captured variable beside `||` or `&&`.
    private static readonly Dictionary<string, (Func<TenantContext, bool, string, IEnumerable<int>> Run, string IfTrue, string IfFalse)> Conditions = new()
    {
        ["alone"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => flag).Select(o => o.Id)), "1,2,3,4", ""),
        ["negated_alone"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => !flag).Select(o => o.Id)), "", "1,2,3,4"),
        ["or"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => flag || o.Tenant == t).Select(o => o.Id)), "1,2,3,4", "1,4"),
        ["negated_or"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => !flag || o.Tenant == t).Select(o => o.Id)), "1,4", "1,2,3,4"),
        ["and"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => flag && o.Tenant == t).Select(o => o.Id)), "1,4", ""),
        ["not_of_or"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => !(flag || o.Tenant == t)).Select(o => o.Id)), "", "2,3"),
        ["not_of_and"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => !(flag && o.Tenant == t)).Select(o => o.Id)), "2,3", "1,2,3,4"),
        ["and_in_or"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => flag && o.Open || o.Tenant == t).Select(o => o.Id)), "1,2,4", "1,4"),
        ["or_in_and"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => (flag || o.Open) && o.Tenant == t).Select(o => o.Id)), "1,4", "1"),
        ["choice"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => flag ? o.Open : o.Tenant == t).Select(o => o.Id)), "1,2", "1,4"),
        ["compared"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => flag == true || o.Tenant == t).Select(o => o.Id)), "1,2,3,4", "1,4"),
        ["beside_a_computed_value"] = (EF.CompileQuery((TenantContext db, bool flag, string t) => db.Orders.Where(o => flag || o.Id + 1 == o.CustomerId).Select(o => o.Id)), "1,2,3,4", "")
    };

    public static TheoryData<string> ConditionNames => [.. Conditions.Keys];

    [Theory]
    [MemberData(nameof(ConditionNames))]
    public void A_condition_that_is_a_parameter(string condition)
    {
        var (run, ifTrue, ifFalse) = Conditions[condition];
        var prefix = Seed();

        AssertRows(false, ifFalse);
        AssertRows(true, ifTrue);
        AssertRows(false, ifFalse);

        void AssertRows(bool flag, string expected)
        {
            List<string> logs = [];
            using var db = CreateContext(prefix, null, logs);
            Assert.Equal(expected, Ids(run(db, flag, "T1")));
            AssertNoFalseExpression(logs);
        }
    }

    // The form of the query filter above, in a compiled query: there the comparison with null is not a parameter of its own.
    private static readonly Dictionary<string, (Func<TenantContext, string?, IEnumerable<int>> Run, string IfNull, string IfNot, bool FalseIfNull)> NullChecks = new()
    {
        ["null_or"] = (EF.CompileQuery((TenantContext db, string? t) => db.Orders.Where(o => t == null || o.Tenant == t).Select(o => o.Id)), "1,2,3,4", "1,4", false),
        ["null_last"] = (EF.CompileQuery((TenantContext db, string? t) => db.Orders.Where(o => o.Tenant == t || null == t).Select(o => o.Id)), "1,2,3,4", "1,4", false),
        ["not_null_or"] = (EF.CompileQuery((TenantContext db, string? t) => db.Orders.Where(o => t != null || o.Open).Select(o => o.Id)), "1,2", "1,2,3,4", true),
        ["not_of_null_or"] = (EF.CompileQuery((TenantContext db, string? t) => db.Orders.Where(o => !(t == null) || o.Open).Select(o => o.Id)), "1,2", "1,2,3,4", true)
    };

    public static TheoryData<string> NullCheckNames => [.. NullChecks.Keys];

    [Theory]
    [MemberData(nameof(NullCheckNames))]
    public void A_parameter_that_is_compared_with_null(string nullCheck)
    {
        var (run, ifNull, ifNot, falseIfNull) = NullChecks[nullCheck];
        var prefix = Seed();

        AssertRows("T1", ifNot);
        AssertRows(null, ifNull);
        AssertRows("T1", ifNot);

        void AssertRows(string? tenant, string expected)
        {
            List<string> logs = [];
            using var db = CreateContext(prefix, null, logs);
            Assert.Equal(expected, Ids(run(db, tenant)));
            AssertNoFalseExpression(logs);

            const string matchesNothing = "{ \"_id\" : { \"$type\" : -1 } }";
            if (tenant is null == falseIfNull)
                Assert.Contains(matchesNothing, string.Join("\n", logs));
            else
                Assert.DoesNotContain(matchesNothing, string.Join("\n", logs));
        }
    }

    private static void AssertNoFalseExpression(List<string> logs)
    {
        var mql = string.Join("\n", logs);
        Assert.DoesNotContain("\"$expr\" : false", mql);
        Assert.DoesNotContain("\"$expr\" : { \"$not\" : [true] }", mql);
    }

    private string Seed()
    {
        var prefix = TemporaryDatabaseFixtureBase.CreateCollectionName("CapturedCondition") + Guid.NewGuid().ToString("N")[..8];
        database.MongoDatabase.GetCollection<BsonDocument>(prefix + "c").InsertMany(
        [
            new() { { "_id", 1 }, { "Tenant", "T1" } },
            new() { { "_id", 2 }, { "Tenant", "T2" } },
            new() { { "_id", 3 }, { "Tenant", "T1" } }
        ]);
        database.MongoDatabase.GetCollection<BsonDocument>(prefix + "o").InsertMany(
        [
            new() { { "_id", 1 }, { "Tenant", "T1" }, { "Open", true }, { "CustomerId", 1 } },
            new() { { "_id", 2 }, { "Tenant", "T2" }, { "Open", true }, { "CustomerId", 2 } },
            new() { { "_id", 3 }, { "Tenant", "T2" }, { "Open", false }, { "CustomerId", 1 } },
            new() { { "_id", 4 }, { "Tenant", "T1" }, { "Open", false }, { "CustomerId", 3 } }
        ]);
        return prefix;
    }

    private TenantContext CreateContext(string prefix, string? tenant, List<string> logs)
        => new(
            new DbContextOptionsBuilder<TenantContext>()
                .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, PrefixCacheKeyFactory>()
                .EnableSensitiveDataLogging()
                .LogTo(logs.Add)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options,
            prefix, tenant);
}
