using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Whippet;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

// Steady-state loop for attaching dotnet-trace / dotnet-counters, and for fixed-cost and scaling runs.
//   --profile <shape> <config> [--seconds N] [--rows N] [--warmup N] [--minops N] [--nopool] [--connstr] [--print-commands]
//                              [--threadsafety] [--alloc-types] [--alloc-top N]
// shape: any QueryShapeBenchmarks.AllShapes name, or one of the extended shapes below. config: handwritten | native.
// EF's thread-safety checks are off unless --threadsafety is given. Prints one machine-readable PROFILE line.
// rows applies to FlatItems and Reviews (products fixed at 100). Extended shapes use the headline-sized data
// (orders 10,000, wides 5,000, accounts 200) unless --rows is given, in which case orders and wides = rows.
internal static class ProfileHarness
{
    public static readonly string[] Shapes =
    {
        "WhereToList", "WhereNone", "WholeEntityToList", "WholeEntityTracked", "Take1", "OrderByTake",
        "ReferenceInclude", "ComplexQuery", "WideWholeEntity", "MediumWholeEntity", "NestedWholeEntity",
        "WhereToListAsync", "WholeEntityToListAsync", "ReferenceIncludeAsync",
        "FirstById", "SingleById", "FirstOrDefaultWhere", "FirstByIdTracked", "ContextOnly",
        "ProjectScalar", "ProjectPair", "ProjectDto", "ProjectComputed", "NavigationProject", "IncludeFiltered",
    };

    public static int Run(string[] args)
    {
        var i = Array.IndexOf(args, "--profile");
        var shape = args[i + 1];
        var config = args[i + 2];
        if (config is not ("handwritten" or "native"))
            throw new ArgumentException($"unknown config {config}; use handwritten or native");
        var seconds = Int(args, "--seconds", 30);
        var rows = Int(args, "--rows", 10_000);
        var warmup = Int(args, "--warmup", 200);
        var minOps = Int(args, "--minops", 1);
        var catalogShape = Shapes.Contains(shape) ? null : QueryShapeBenchmarks.AllShapes.FirstOrDefault(x => x.Name == shape);
        var extended = shape is "ComplexQuery" or "WideWholeEntity" or "MediumWholeEntity" or "NestedWholeEntity" or "IncludeFiltered";
        var extRows = args.Contains("--rows") ? rows : -1;

        var conn = Environment.GetEnvironmentVariable("MONGODB_URI") ?? "mongodb://localhost:27017";
        var dbName = "ef_bench_profile_" + Guid.NewGuid().ToString("N");
        var settings = MongoClientSettings.FromConnectionString(conn);
        if (args.Contains("--print-commands"))
        {
            var seen = new HashSet<string>();
            settings.ClusterConfigurator = b => b.Subscribe<MongoDB.Whippet.Core.Events.CommandStartedEvent>(e =>
            {
                if (e.CommandName is "aggregate" or "find" && seen.Add(e.Command.ToJson()))
                    Console.WriteLine("COMMAND " + e.Command.ToJson());
            });
        }
        var client = new MongoClient(settings);
        var useConnectionString = args.Contains("--connstr");
        DbContextOptions<BenchmarkDbContext> Options() => (useConnectionString
                ? new DbContextOptionsBuilder<BenchmarkDbContext>().UseMongoDB(conn, dbName)
                : new DbContextOptionsBuilder<BenchmarkDbContext>().UseMongoDB(client, dbName))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .EnableThreadSafetyChecks(args.Contains("--threadsafety")).Options;
        var opts = Options();

        try
        {
            using (var ctx = new BenchmarkDbContext(opts))
            {
                if (catalogShape != null)
                {
                    // A catalogue shape may read any of the catalogue's collections: seed them all, as QueryShapeBenchmarks does.
                    BenchmarkSeeder.Seed(ctx, rows, 100, rows);
                    BenchmarkSeeder.SeedExtended(ctx, accountCount: 200, orderCount: 10_000, wideCount: 0, mediumCount: 10_000);
                    BenchmarkSeeder.SeedIncludes(ctx, categoryCount: 100, authorCount: 500, articleCount: 10_000);
                }
                else if (extended)
                    BenchmarkSeeder.SeedExtended(ctx, 200, extRows < 0 ? 10_000 : extRows, extRows < 0 ? 5_000 : extRows, extRows < 0 ? 10_000 : extRows);
                else
                    BenchmarkSeeder.Seed(ctx, rows, 100, rows);
            }

            var db = client.GetDatabase(dbName);
            var flat = db.GetCollection<BsonDocument>("FlatItems");
            var reviews = db.GetCollection<BsonDocument>("Reviews");
            var products = db.GetCollection<BsonDocument>("Products");
            var orders = db.GetCollection<BsonDocument>("Orders");
            var accounts = db.GetCollection<BsonDocument>("Accounts");
            var wides = db.GetCollection<BsonDocument>("Wides");
            var mediums = db.GetCollection<BsonDocument>("Mediums");
            var catalogCollections = new QueryShapeBenchmarks.Collections
            {
                Flat = flat, Reviews = reviews, Products = products, Orders = orders, Accounts = accounts, Mediums = mediums,
                Categories = db.GetCollection<BsonDocument>("Categories"),
                Articles = db.GetCollection<BsonDocument>("Articles"),
                Authors = db.GetCollection<BsonDocument>("Authors"),
            };

            var firstId = ByHand.IdAt(flat, rows / 2);
            // Pooled like AddDbContextPool unless --nopool; disposing a pooled context returns it to the pool.
            var pool = args.Contains("--nopool") ? null : BenchmarkContexts.Pool(opts);
            BenchmarkDbContext NewContext() => pool?.CreateDbContext() ?? new BenchmarkDbContext(opts);
            Func<int>? sync = null;
            Func<Task<int>>? async = null;
            var none = ByHand.Pipeline("{ $match: { Count: { $lt: 0 } } }");
            switch (config, shape)
            {
                case ("handwritten", "WhereToList"): sync = () => flat.ToList(ByHand.FlatItem, ByHand.Active).Count; break;
                case ("handwritten", "WhereNone"): sync = () => flat.ToList(ByHand.FlatItem, none).Count; break;
                case ("handwritten", "WholeEntityToList"):
                case ("handwritten", "WholeEntityTracked"): sync = () => flat.ToList(ByHand.FlatItem, ByHand.All).Count; break;
                case ("handwritten", "Take1"): sync = () => flat.ToList(ByHand.FlatItem, new BsonDocument("$limit", 1)).Count; break;
                case ("handwritten", "OrderByTake"): sync = () => flat.ToList(ByHand.FlatItem, ByHand.OrderByTake).Count; break;
                case ("handwritten", "ReferenceInclude"): sync = () => reviews.ToList(ByHand.ReviewWithProduct, ByHand.ReviewsWithProduct).Count; break;
                case ("handwritten", "ComplexQuery"): sync = () => orders.ToList(ByHand.OrderWithAccount, ByHand.ComplexQuery).Count; break;
                case ("handwritten", "WideWholeEntity"): sync = () => wides.ToList(WideEntity.Read, ByHand.All).Count; break;
                case ("handwritten", "MediumWholeEntity"): sync = () => mediums.ToList(MediumEntity.Read, ByHand.All).Count; break;
                case ("handwritten", "NestedWholeEntity"): sync = () => orders.ToList(ByHand.Order, ByHand.All).Count; break;
                case ("handwritten", "FirstById"): sync = () => flat.ToList(ByHand.FlatItem, ByHand.ById(firstId, 1)).Single().Count; break;
                case ("handwritten", "SingleById"): sync = () => flat.ToList(ByHand.FlatItem, ByHand.ById(firstId, 2)).Single().Count; break;
                case ("handwritten", "FirstOrDefaultWhere"): sync = () => flat.ToList(ByHand.FlatItem, ByHand.FirstActive)[0].Count; break;
                case ("handwritten", "WhereToListAsync"): async = async () => (await flat.ToListAsync(ByHand.FlatItem, ByHand.Active)).Count; break;
                case ("handwritten", "WholeEntityToListAsync"): async = async () => (await flat.ToListAsync(ByHand.FlatItem, ByHand.All)).Count; break;
                case ("handwritten", "ReferenceIncludeAsync"): async = async () => (await reviews.ToListAsync(ByHand.ReviewWithProduct, ByHand.ReviewsWithProduct)).Count; break;
                // The projections and IncludeFiltered are catalogue shapes too, with the same query.
                case ("handwritten", _) when QueryShapeBenchmarks.AllShapes.FirstOrDefault(x => x.Name == shape) is { } catalogued:
                    sync = () => catalogued.HandWritten(catalogCollections); break;

                case (_, "FirstById"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().First(f => f.Id == firstId).Count; }; break;
                case (_, "FirstByIdTracked"): sync = () => { using var c = NewContext(); return c.FlatItems.First(f => f.Id == firstId).Count; }; break;
                case (_, "SingleById"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().Single(f => f.Id == firstId).Count; }; break;
                case (_, "FirstOrDefaultWhere"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().Where(f => f.Active).FirstOrDefault()!.Count; }; break;
                case (_, "ContextOnly"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking() != null ? 1 : 0; }; break;
                case (_, "ProjectScalar"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().Select(f => f.Count).ToList().Count; }; break;
                case (_, "ProjectPair"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().Select(f => new { f.Id, f.Name }).ToList().Count; }; break;
                case (_, "ProjectDto"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().Select(f => new QueryShapeBenchmarks.FlatDto { Id = f.Id, Name = f.Name, Rate = f.Rate }).ToList().Count; }; break;
                case (_, "ProjectComputed"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().Select(f => new { f.Id, Score = f.Count * 2L + f.Big, f.Name.Length }).ToList().Count; }; break;
                case (_, "NavigationProject"): sync = () => { using var c = NewContext(); return c.Reviews.AsNoTracking().Select(r => new { r.Stars, r.Product!.Title }).ToList().Count; }; break;
                case (_, "IncludeFiltered"): sync = () => { using var c = NewContext(); return c.Orders.AsNoTracking().Where(o => o.Shipping.Address.Zip < 10500).Include(o => o.Account).ToList().Count(o => o.Account != null); }; break;
                case (_, "WhereToList"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().Where(f => f.Active).ToList().Count; }; break;
                case (_, "WhereNone"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().Where(f => f.Count < 0).ToList().Count; }; break;
                case (_, "WholeEntityToList"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().ToList().Count; }; break;
                case (_, "WholeEntityTracked"): sync = () => { using var c = NewContext(); return c.FlatItems.ToList().Count; }; break;
                case (_, "Take1"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().Take(1).ToList().Count; }; break;
                case (_, "OrderByTake"): sync = () => { using var c = NewContext(); return c.FlatItems.AsNoTracking().OrderBy(f => f.Count).Take(100).ToList().Count; }; break;
                case (_, "ReferenceInclude"): sync = () => { using var c = NewContext(); return c.Reviews.AsNoTracking().Include(r => r.Product).ToList().Count; }; break;
                case (_, "ComplexQuery"): sync = () => { using var c = NewContext(); return c.Orders.AsNoTracking().Where(o => o.Shipping.Address.Zip > 10_500 && o.Code != null).Include(o => o.Account).OrderByDescending(o => o.Shipping.Address.City).ThenBy(o => o.Id).Skip(50).Take(1500).ToList().Count; }; break;
                case (_, "WideWholeEntity"): sync = () => { using var c = NewContext(); return c.Wides.AsNoTracking().ToList().Count; }; break;
                case (_, "MediumWholeEntity"): sync = () => { using var c = NewContext(); return c.Mediums.AsNoTracking().ToList().Count; }; break;
                case (_, "NestedWholeEntity"): sync = () => { using var c = NewContext(); return c.Orders.AsNoTracking().ToList().Count; }; break;
                case (_, "WhereToListAsync"): async = async () => { using var c = NewContext(); return (await EntityFrameworkQueryableExtensions.ToListAsync(c.FlatItems.AsNoTracking().Where(f => f.Active))).Count; }; break;
                case (_, "WholeEntityToListAsync"): async = async () => { using var c = NewContext(); return (await EntityFrameworkQueryableExtensions.ToListAsync(c.FlatItems.AsNoTracking())).Count; }; break;
                case (_, "ReferenceIncludeAsync"): async = async () => { using var c = NewContext(); return (await EntityFrameworkQueryableExtensions.ToListAsync(c.Reviews.AsNoTracking().Include(r => r.Product))).Count; }; break;
                case (_, _) when catalogShape != null: sync = () => { using var c = NewContext(); return catalogShape.Ef(c); }; break;
                default: throw new ArgumentException($"unknown shape/config {shape}/{config}; shapes: {string.Join(", ", Shapes)}, or any name in QueryShapeBenchmarks.AllShapes");
            }

            int Once() => sync != null ? sync() : async!().GetAwaiter().GetResult();

            var result = 0;
            for (var w = 0; w < warmup; w++) result = Once();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();

            using var sampler = args.Contains("--alloc-types") ? new AllocationSampler() : null;
            var g0 = GC.CollectionCount(0); var g1 = GC.CollectionCount(1); var g2 = GC.CollectionCount(2);
            var bytes0 = GC.GetTotalAllocatedBytes(true);
            var sw = Stopwatch.StartNew();
            var ops = 0;
            var limit = TimeSpan.FromSeconds(seconds);
            var perOp = new List<double>();
            while (sw.Elapsed < limit || ops < minOps)
            {
                var t = Stopwatch.GetTimestamp();
                result = Once();
                perOp.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                ops++;
            }
            sw.Stop();
            var bytes = GC.GetTotalAllocatedBytes(true) - bytes0;
            perOp.Sort();
            var line =
                $"PROFILE shape={shape} config={config} rows={(extended ? extRows : rows)} result={result} ops={ops} " +
                $"ms_mean={sw.Elapsed.TotalMilliseconds / ops:F3} ms_median={perOp[perOp.Count / 2]:F3} ms_min={perOp[0]:F3} " +
                $"kb_op={bytes / 1024.0 / ops:F1} gen0={(GC.CollectionCount(0) - g0) / (double)ops:F3} " +
                $"gen1={(GC.CollectionCount(1) - g1) / (double)ops:F3} gen2={(GC.CollectionCount(2) - g2) / (double)ops:F3}";
            Console.WriteLine(line);
            sampler?.Report(Int(args, "--alloc-top", 25));
            if (Environment.GetEnvironmentVariable("PROFILE_OUT") is { Length: > 0 } outFile)
                File.AppendAllText(outFile, line + Environment.NewLine);
            return 0;
        }
        finally
        {
            using var ctx = new BenchmarkDbContext(opts);
            ctx.Database.EnsureDeleted();
        }
    }

    private static int Int(string[] args, string name, int dflt)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 ? int.Parse(args[i + 1]) : dflt;
    }
}

// In-process allocation attribution: the runtime raises GCAllocationTick roughly every 100 KB allocated, naming the type that crossed the
// threshold, so summing the tick size by type over many operations approximates where the bytes go.
internal sealed class AllocationSampler : System.Diagnostics.Tracing.EventListener
{
    private readonly Dictionary<string, long> _bytes = new();
    private long _total;

    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
    }

    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        if (!e.EventName!.StartsWith("GCAllocationTick") || e.Payload is null)
            return;
        var names = e.PayloadNames!;
        var type = (string)e.Payload[names.IndexOf("TypeName")]!;
        var amount = Convert.ToInt64(e.Payload[names.IndexOf("AllocationAmount64")]);
        lock (_bytes)
        {
            _bytes[type] = _bytes.GetValueOrDefault(type) + amount;
            _total += amount;
        }
    }

    public void Report(int top)
    {
        lock (_bytes)
        {
            Console.WriteLine($"ALLOC sampled total={_total / 1024} KB");
            foreach (var (type, bytes) in _bytes.OrderByDescending(kv => kv.Value).Take(top))
                Console.WriteLine($"ALLOC {bytes * 100.0 / _total,5:F1}% {type}");
        }
    }
}
