using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Whippet;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

// Heavier cases, two configs: HandWritten (BsonDocument pipelines and objects built by hand, see ByHand.cs) and EF_Native (the EF provider). One shared MongoClient (fairness).
//   Case A  ComplexQuery     - Where(nested-owned + own) + Include(Account) + OrderByDesc/ThenBy + Skip/Take
//   Case B  WideWholeEntity  - 400-property entity, whole-entity ToList
//   Case C  NestedWholeEntity- deep owned graph (owned-in-owned, collection-in-collection), whole-entity ToList
[Config(typeof(BenchmarkConfig))]
public class ExtendedBenchmarks
{
    private const int AccountN = 200;
    private const int OrderN = 10_000;
    private const int WideN = 5_000;
    private const int MediumN = 10_000;
    private const int ZipThreshold = 10_500;

    private DbContextOptions<BenchmarkDbContext> _efOptionsNative = null!;
    // Pooled: a benchmark op takes a context from the pool and returns it on dispose, as an application using AddDbContextPool does.
    private IDbContextFactory<BenchmarkDbContext> _nativeFactory = null!;
    private IMongoCollection<BsonDocument> _orderColl = null!;
    private IMongoCollection<BsonDocument> _wideColl = null!;
    private IMongoCollection<BsonDocument> _mediumColl = null!;
    private MongoClient _client = null!;
    private string _dbName = null!;

    [GlobalSetup]
    public void Setup()
    {
        var conn = Environment.GetEnvironmentVariable("MONGODB_URI") ?? "mongodb://localhost:27017";
        _dbName = "ef_bench_ext_" + Guid.NewGuid().ToString("N");
        _client = new MongoClient(conn);
        _efOptionsNative = new DbContextOptionsBuilder<BenchmarkDbContext>()
            .UseMongoDB(_client, _dbName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .EnableThreadSafetyChecks(false)
            .Options;

        _nativeFactory = BenchmarkContexts.Pool(_efOptionsNative);

        using (var ctx = new BenchmarkDbContext(_efOptionsNative))
            BenchmarkSeeder.SeedExtended(ctx, AccountN, OrderN, WideN, MediumN);

        var db = _client.GetDatabase(_dbName);
        _orderColl = db.GetCollection<BsonDocument>("Orders");
        _wideColl = db.GetCollection<BsonDocument>("Wides");
        _mediumColl = db.GetCollection<BsonDocument>("Mediums");

        Validate();
    }

    private void Validate()
    {
        using var ef = new BenchmarkDbContext(_efOptionsNative);
        var wides = _wideColl.ToList(WideEntity.Read, ByHand.All);
        var mediums = _mediumColl.ToList(MediumEntity.Read, ByHand.All);
        var orders = _orderColl.ToList(ByHand.Order, ByHand.All);

        SameData.Check("ComplexQuery", _orderColl.ToList(ByHand.OrderWithAccount, ByHand.ComplexQuery), EfComplexQuery(ef), ordered: true);
        SameData.Check("WideWholeEntity", wides, ef.Wides.AsNoTracking().ToList());
        SameData.Check("MediumWholeEntity", mediums, ef.Mediums.AsNoTracking().ToList());
        SameData.Check("NestedWholeEntity", orders, ef.Orders.AsNoTracking().ToList());

        var lines = orders.Sum(o => o.Lines.Count);
        var discounts = orders.Sum(o => o.Lines.Sum(l => l.Discounts.Count));
        if (wides.Count != WideN || mediums.Count != MediumN || orders.Count != OrderN || lines != OrderN * 3 || discounts != OrderN * 6)
            throw new InvalidOperationException(
                $"Unexpected counts: wides={wides.Count}, mediums={mediums.Count}, orders={orders.Count}, lines={lines}, discounts={discounts}.");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        using var ctx = new BenchmarkDbContext(_efOptionsNative);
        ctx.Database.EnsureDeleted();
    }

    // ----- Case A: complex combined query -----
    // EF: filter (nested owned scalar + own) + reference Include + multi-sort + paging.
    private static List<Order> EfComplexQuery(BenchmarkDbContext ctx)
        => ctx.Orders.AsNoTracking()
            .Where(o => o.Shipping.Address.Zip > ZipThreshold && o.Code != null)
            .Include(o => o.Account)
            .OrderByDescending(o => o.Shipping.Address.City)
            .ThenBy(o => o.Id)
            .Skip(50).Take(1500)
            .ToList();

    [Benchmark] public int ComplexQuery_HandWritten()
        => _orderColl.ToList(ByHand.OrderWithAccount, ByHand.ComplexQuery).Count;

    [Benchmark] public int ComplexQuery_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return EfComplexQuery(ctx).Count; }

    // ----- Case B: wide entity (400 props) whole-entity ToList -----
    [Benchmark] public int WideWholeEntity_HandWritten()
        => _wideColl.ToList(WideEntity.Read, ByHand.All).Count;

    [Benchmark] public int WideWholeEntity_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.Wides.AsNoTracking().ToList().Count; }

    // ----- Case C: deep owned graph whole-entity ToList -----
    [Benchmark] public int NestedWholeEntity_HandWritten()
        => _orderColl.ToList(ByHand.Order, ByHand.All).Count;

    [Benchmark] public int NestedWholeEntity_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.Orders.AsNoTracking().ToList().Count; }

    // ----- Case D (new): 40-property entity whole-entity ToList (a realistic width between FlatItem's 5 and WideEntity's 400) -----
    [Benchmark] public int MediumWholeEntity_HandWritten()
        => _mediumColl.ToList(MediumEntity.Read, ByHand.All).Count;

    [Benchmark] public int MediumWholeEntity_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.Mediums.AsNoTracking().ToList().Count; }
}
