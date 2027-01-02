using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Whippet;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

// Two-config headline benchmarks:
//   HandWritten     - BsonDocument pipelines, with objects built by hand from the result, no EF Core (see ByHand.cs).
//   EF_Native       - EF provider. Called Native because results from before the driver's LINQ provider was removed use that name.
// All configs read the same documents seeded once in [GlobalSetup], via one shared MongoClient
// (a per-context client would charge connection-pool + topology startup to the EF numbers).
[Config(typeof(BenchmarkConfig))]
public class HeadlineBenchmarks
{
    private const int N = 10_000;

    private DbContextOptions<BenchmarkDbContext> _efOptionsNative = null!;
    // Pooled: a benchmark op takes a context from the pool and returns it on dispose, as an application using AddDbContextPool does.
    private IDbContextFactory<BenchmarkDbContext> _nativeFactory = null!;
    private IMongoCollection<BsonDocument> _flatColl = null!;
    private IMongoCollection<BsonDocument> _reviewColl = null!;
    private MongoClient _client = null!;
    private string _dbName = null!;

    [GlobalSetup]
    public void Setup()
    {
        var conn = Environment.GetEnvironmentVariable("MONGODB_URI") ?? "mongodb://localhost:27017";
        _dbName = "ef_bench_headline_" + Guid.NewGuid().ToString("N");
        _client = new MongoClient(conn);

        _efOptionsNative = new DbContextOptionsBuilder<BenchmarkDbContext>()
            .UseMongoDB(_client, _dbName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .EnableThreadSafetyChecks(false)
            .Options;

        _nativeFactory = BenchmarkContexts.Pool(_efOptionsNative);

        using (var ctx = new BenchmarkDbContext(_efOptionsNative))
        {
            BenchmarkSeeder.Seed(ctx, flatCount: N, productCount: 100, reviewCount: N);
        }

        var db = _client.GetDatabase(_dbName);
        _flatColl = db.GetCollection<BsonDocument>("FlatItems");
        _reviewColl = db.GetCollection<BsonDocument>("Reviews");

        Validate();
    }

    private void Validate()
    {
        // Correctness gate: both must return the same data.
        using var ef = new BenchmarkDbContext(_efOptionsNative);
        var all = _flatColl.ToList(ByHand.FlatItem, ByHand.All);
        var reviews = _reviewColl.ToList(ByHand.ReviewWithProduct, ByHand.ReviewsWithProduct);

        SameData.Check("WholeEntityToList", all, ef.FlatItems.AsNoTracking().ToList());
        SameData.Check("WhereToList", _flatColl.ToList(ByHand.FlatItem, ByHand.Active), ef.FlatItems.AsNoTracking().Where(f => f.Active).ToList());
        SameData.Check("OrderByTake", _flatColl.ToList(ByHand.FlatItem, ByHand.OrderByTake), ef.FlatItems.AsNoTracking().OrderBy(f => f.Count).Take(100).ToList(), ordered: true);
        SameData.Check("ReferenceInclude", reviews, ef.Reviews.AsNoTracking().Include(r => r.Product).ToList());

        if (all.Count != N || reviews.Count != N)
            throw new InvalidOperationException($"Expected {N} rows: FlatItems has {all.Count}, Reviews with a product has {reviews.Count}.");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        using var ctx = new BenchmarkDbContext(_efOptionsNative);
        ctx.Database.EnsureDeleted();
    }

    // ----- Where(x => x.Active).ToList() -----
    [Benchmark] public int WhereToList_HandWritten()
        => _flatColl.ToList(ByHand.FlatItem, ByHand.Active).Count;

    [Benchmark] public int WhereToList_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.FlatItems.AsNoTracking().Where(f => f.Active).ToList().Count; }

    // ----- whole-entity ToList() -----
    [Benchmark] public int WholeEntityToList_HandWritten()
        => _flatColl.ToList(ByHand.FlatItem, ByHand.All).Count;

    [Benchmark] public int WholeEntityToList_EF_Native_NoTracking()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.FlatItems.AsNoTracking().ToList().Count; }

    [Benchmark] public int WholeEntityToList_EF_Native_Tracked()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.FlatItems.ToList().Count; }

    // ----- OrderBy(x => x.Count).Take(100).ToList() -----
    [Benchmark] public int OrderByTake_HandWritten()
        => _flatColl.ToList(ByHand.FlatItem, ByHand.OrderByTake).Count;

    [Benchmark] public int OrderByTake_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.FlatItems.AsNoTracking().OrderBy(f => f.Count).Take(100).ToList().Count; }

    // ----- Reviews.Include(r => r.Product).ToList() -----
    [Benchmark] public int ReferenceInclude_HandWritten()
        => _reviewColl.ToList(ByHand.ReviewWithProduct, ByHand.ReviewsWithProduct).Count;

    [Benchmark] public int ReferenceInclude_EF_Native()
    { using var ctx = _nativeFactory.CreateDbContext(); return ctx.Reviews.AsNoTracking().Include(r => r.Product).ToList().Count; }

    // ----- Async twins (new): most applications call ToListAsync -----
    [Benchmark] public async Task<int> WhereToList_HandWritten_Async()
        => (await _flatColl.ToListAsync(ByHand.FlatItem, ByHand.Active)).Count;

    [Benchmark] public async Task<int> WhereToList_EF_Native_Async()
    { using var ctx = _nativeFactory.CreateDbContext(); return (await EntityFrameworkQueryableExtensions.ToListAsync(ctx.FlatItems.AsNoTracking().Where(f => f.Active))).Count; }

    [Benchmark] public async Task<int> WholeEntityToList_HandWritten_Async()
        => (await _flatColl.ToListAsync(ByHand.FlatItem, ByHand.All)).Count;

    [Benchmark] public async Task<int> WholeEntityToList_EF_Native_NoTracking_Async()
    { using var ctx = _nativeFactory.CreateDbContext(); return (await EntityFrameworkQueryableExtensions.ToListAsync(ctx.FlatItems.AsNoTracking())).Count; }

    [Benchmark] public async Task<int> ReferenceInclude_EF_Native_Async()
    { using var ctx = _nativeFactory.CreateDbContext(); return (await EntityFrameworkQueryableExtensions.ToListAsync(ctx.Reviews.AsNoTracking().Include(r => r.Product))).Count; }
}
