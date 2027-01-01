using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Whippet;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

// Queries that return one row: First/Single/FirstOrDefault (the native pipeline adds $limit 1 / $limit 2) and an enumerable query limited
// to one row. With one row the per-query fixed cost (context, compiled-query lookup, pipeline build, round trip) dominates, so these show
// what the per-row work of the one-pass materializer costs when there is nothing to amortize it over.
// Same configs as HeadlineBenchmarks; run with --single.
[Config(typeof(BenchmarkConfig))]
public class SingleResultBenchmarks
{
    private const int N = 10_000;

    private DbContextOptions<BenchmarkDbContext> _efOptionsNative = null!;
    // Pooled: a benchmark op takes a context from the pool and returns it on dispose, as an application using AddDbContextPool does.
    private IDbContextFactory<BenchmarkDbContext> _nativeFactory = null!;
    private IMongoCollection<BsonDocument> _flatColl = null!;
    private MongoClient _client = null!;
    private string _dbName = null!;
    private ObjectId _id;

    [GlobalSetup]
    public void Setup()
    {
        var conn = Environment.GetEnvironmentVariable("MONGODB_URI") ?? "mongodb://localhost:27017";
        _dbName = "ef_bench_single_" + Guid.NewGuid().ToString("N");
        _client = new MongoClient(conn);

        _efOptionsNative = new DbContextOptionsBuilder<BenchmarkDbContext>()
            .UseMongoDB(_client, _dbName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .EnableThreadSafetyChecks(false)
            .Options;

        _nativeFactory = BenchmarkContexts.Pool(_efOptionsNative);

        using (var ctx = new BenchmarkDbContext(_efOptionsNative))
        {
            BenchmarkSeeder.Seed(ctx, flatCount: N, productCount: 100, reviewCount: 100);
        }

        _flatColl = _client.GetDatabase(_dbName).GetCollection<BsonDocument>("FlatItems");
        _id = ByHand.IdAt(_flatColl, N / 2);

        Validate();
    }

    private void Validate()
    {
        using var ctx = new BenchmarkDbContext(_efOptionsNative);
        var query = ctx.FlatItems.AsNoTracking();

        SameData.Check("FirstById", First(_id, 1), query.First(f => f.Id == _id));
        SameData.Check("SingleById", First(_id, 2), query.Single(f => f.Id == _id));
        SameData.Check("FirstOrDefaultWhere", _flatColl.ToList(ByHand.FlatItem, ByHand.FirstActive)[0], query.Where(f => f.Active).FirstOrDefault()!);
        SameData.Check("Take1ToList", _flatColl.ToList(ByHand.FlatItem, ByHand.FirstActive), query.Where(f => f.Active).Take(1).ToList());
    }

    // The limit is 1 for First and 2 for Single, which has to see that there is no second row.
    private FlatItem First(ObjectId id, int limit) => _flatColl.ToList(ByHand.FlatItem, ByHand.ById(id, limit)).Single();

    [GlobalCleanup]
    public void Cleanup()
    {
        using var ctx = new BenchmarkDbContext(_efOptionsNative);
        ctx.Database.EnsureDeleted();
    }

    // ----- First(f => f.Id == id) -----
    [Benchmark] public string FirstById_HandWritten()
        => First(_id, 1).Name;

    [Benchmark] public string FirstById_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.FlatItems.AsNoTracking().First(f => f.Id == _id).Name; }

    [Benchmark] public string FirstById_EF_Native_Tracked()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.FlatItems.First(f => f.Id == _id).Name; }

    // ----- Single(f => f.Id == id) -----
    [Benchmark] public string SingleById_HandWritten()
        => First(_id, 2).Name;

    [Benchmark] public string SingleById_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.FlatItems.AsNoTracking().Single(f => f.Id == _id).Name; }

    // ----- Where(f => f.Active).FirstOrDefault() (a scan that stops at the first match) -----
    [Benchmark] public string FirstOrDefaultWhere_HandWritten()
        => _flatColl.ToList(ByHand.FlatItem, ByHand.FirstActive)[0].Name;

    [Benchmark] public string FirstOrDefaultWhere_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.FlatItems.AsNoTracking().Where(f => f.Active).FirstOrDefault()!.Name; }

    // ----- Where(f => f.Active).Take(1).ToList(): an enumerable query that can return at most one row -----
    [Benchmark] public int Take1ToList_HandWritten()
        => _flatColl.ToList(ByHand.FlatItem, ByHand.FirstActive).Count;

    [Benchmark] public int Take1ToList_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.FlatItems.AsNoTracking().Where(f => f.Active).Take(1).ToList().Count; }
}
