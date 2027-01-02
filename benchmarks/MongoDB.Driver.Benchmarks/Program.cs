using MongoDB.Driver;
using MongoDB.Driver.Linq;
using MongoDB.EntityFrameworkCore.Benchmarks;

// The same query shapes as QueryShapeBenchmarks, as an application writes them for the official driver: typed collections and LINQ.
// ../compare-with-official-driver.py starts it, after MongoDB.EntityFrameworkCore.Benchmarks has seeded the database: <uri> <database>.
// A shape has the name, the result type and the order of its twin there. A mistake shows, because then the hashes of the data differ.
var database = new MongoClient(args[0]).GetDatabase(args[1]);
var flat = database.GetCollection<FlatItem>("FlatItems");
var arms = new Dictionary<(string Shape, string Arm), Arm>();

Add("FilterRange",
    () => flat.AsQueryable().Where(f => f.Count >= 2000 && f.Count < 3000 && f.Active).ToList(), r => r.Count);
Add("GroupByCount",
    () => flat.AsQueryable().GroupBy(f => f.Count % 10).Select(g => new { g.Key, N = g.Count(), Avg = g.Average(x => x.Rate) }).ToList(), r => r.Count);

return ArmServer.Run(arms, typeof(MongoClient).Assembly);

void Add<T>(string shape, Func<T> query, Func<T, int> checksum, bool ordered = false)
    => arms.Add((shape, "Official"), new Arm(() => checksum(query()), () => SameData.Hash(query(), ordered)));
