using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Whippet;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

// A catalogue of query shapes from trivial to complex, each run two ways like the other benchmark classes:
//   HandWritten    - the same query as a pipeline of BsonDocuments, with objects built by hand from the result (no EF Core; see ByHand.cs).
//   EF_Native      - EF provider.   (EF contexts come from a context pool, as in AddDbContextPool.)
// A shape is a (hand-written, EF) pair of delegates that return the same type. Every shape is validated at setup: both configs must return
// the same data before any timing is taken. What is timed also takes a checksum of the result.
// Run with --shapes; narrow with --filter '*Native*shape: Group*'. Tiers, in order:
//   scalar      - Count/Any/Sum/Max/Average over FlatItems
//   filter      - Where on equality, range, prefix, substring and a 200-value IN list
//   projection  - one scalar, an anonymous pair, computed members, a DTO, a few members of a 40-property entity
//   shaping     - top-N, a deep page, Distinct, Concat
//   grouping    - GroupBy: few and many groups (up to one per row), composite and joined keys, many accumulators, a filter before and a
//                 having after, ordering and paging over the groups, and a list-valued group element
//   owned       - nested owned references and collections (Orders), filters, projections and counts over them
//   nonscalar   - projections of sub-documents, arrays, owned and joined entities, nested constructions and a whole entity in a construction
//   relations   - reference Include, navigation projection, explicit Join
//   tracking    - the same selective whole-entity query untracked and tracked
//   includes    - collection Include (untracked, tracked, filtered, ThenInclude), several reference Includes, Include under paging and
//                 a count over a collection navigation (Categories 100, Articles 10,000, Authors 500). Not here because the provider
//                 does not translate them: a filtered Include (Include(c => c.Articles.Where(..).Take(n))) and a projection that
//                 returns a navigation's elements (Select(c => c.Articles.Select(a => a.Title).ToList())).
// FlatItems, Reviews, Products, Orders, Accounts and Mediums are all 10,000 rows (100 products, 200 accounts).
[Config(typeof(BenchmarkConfig))]
public class QueryShapeBenchmarks
{
    private const int N = 10_000;

    private static readonly int[] InList = Enumerable.Range(0, 200).Select(i => i * 50).ToArray();

    public sealed class FlatDto
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = "";
        public double Rate { get; set; }
    }

    public sealed class FlatWrap(FlatItem item)
    {
        public FlatItem Item { get; } = item;
    }

    public sealed class Collections
    {
        public IMongoCollection<BsonDocument> Categories = null!;
        public IMongoCollection<BsonDocument> Articles = null!;
        public IMongoCollection<BsonDocument> Authors = null!;
        public IMongoCollection<BsonDocument> Flat = null!;
        public IMongoCollection<BsonDocument> Reviews = null!;
        public IMongoCollection<BsonDocument> Products = null!;
        public IMongoCollection<BsonDocument> Orders = null!;
        public IMongoCollection<BsonDocument> Accounts = null!;
        public IMongoCollection<BsonDocument> Mediums = null!;
    }

    public sealed class Shape
    {
        private readonly Func<Collections, BenchmarkDbContext, string?> _difference;

        private Shape(
            string tier, string name, Func<Collections, int> handWritten, Func<BenchmarkDbContext, int> ef, Func<Collections, BenchmarkDbContext, string?> difference,
            Func<Collections, string?> handWrittenHash, Func<BenchmarkDbContext, string?> efHash)
        {
            Tier = tier;
            Name = name;
            HandWritten = handWritten;
            Ef = ef;
            _difference = difference;
            HandWrittenHash = handWrittenHash;
            EfHash = efHash;
        }

        // One result type for both, so the compiler checks that they read the same fields.
        public static Shape Of<T>(
            string tier, string name, Func<Collections, T> handWritten, Func<BenchmarkDbContext, T> ef, Func<T, int> checksum, bool ordered = false)
            => new(
                tier, name, c => checksum(handWritten(c)), c => checksum(ef(c)),
                (collections, context) => SameData.Difference(handWritten(collections), ef(context), ordered),
                c => SameData.Hash(handWritten(c), ordered), c => SameData.Hash(ef(c), ordered));

        public string Tier { get; }
        public string Name { get; }
        public Func<Collections, int> HandWritten { get; }
        public Func<BenchmarkDbContext, int> Ef { get; }

        // SameData.Hash of each result, to compare it with that of another program.
        public Func<Collections, string?> HandWrittenHash { get; }
        public Func<BenchmarkDbContext, string?> EfHash { get; }

        // What is different between the two results, or null.
        public string? Difference(Collections collections, BenchmarkDbContext context) => _difference(collections, context);

        public override string ToString() => Name;
    }

    private const string LookupProduct = "{ $lookup: { from: 'Products', localField: 'ProductId', foreignField: '_id', as: 'Product' } }";
    private const string LookupAccount = "{ $lookup: { from: 'Accounts', localField: 'AccountId', foreignField: '_id', as: 'Account' } }";
    private const string LookupAuthor = "{ $lookup: { from: 'Authors', localField: 'AuthorId', foreignField: '_id', as: 'Author' } }";
    private const string LookupArticles = "{ $lookup: { from: 'Articles', localField: '_id', foreignField: 'CategoryId', as: 'Articles' } }";
    private const string CodeCityZip = "{ $project: { _id: 0, Code: 1, City: '$Shipping.Address.City', Zip: '$Shipping.Address.Zip' } }";
    private const string ItemAndLength = "{ $project: { _id: 0, Item: '$$ROOT', Length: { $strLenCP: '$Name' } } }";

    private static Func<Collections, List<T>> Rows<T>(Func<Collections, IMongoCollection<BsonDocument>> from, Func<BsonDocument, T> read, params string[] stages)
    {
        var pipeline = ByHand.Pipeline(stages);
        return c => from(c).ToList(read, pipeline);
    }

    private static Func<Collections, T> One<T>(Func<Collections, IMongoCollection<BsonDocument>> from, Func<BsonDocument, T> read, params string[] stages)
    {
        var rows = Rows(from, read, stages);
        return c => rows(c)[0];
    }

    private static Func<Collections, bool> Any(Func<Collections, IMongoCollection<BsonDocument>> from, params string[] stages)
    {
        var rows = Rows(from, d => d["_id"].AsObjectId, stages);
        return c => rows(c).Count > 0;
    }

    private static IQueryable<FlatItem> Flat(BenchmarkDbContext c) => c.FlatItems.AsNoTracking();
    private static IQueryable<Order> Orders(BenchmarkDbContext c) => c.Orders.AsNoTracking();

    public static readonly Shape[] AllShapes =
    {
        // ----- scalar -----
        Shape.Of("scalar", "CountAll", One(c => c.Flat, d => d["n"].AsInt32, "{ $count: 'n' }"),
            c => Flat(c).Count(), n => n),
        Shape.Of("scalar", "CountWhere", One(c => c.Flat, d => d["n"].AsInt32, "{ $match: { Active: true, Count: { $gt: 2500 } } }", "{ $count: 'n' }"),
            c => Flat(c).Count(f => f.Active && f.Count > 2500), n => n),
        Shape.Of("scalar", "AnyMatch", Any(c => c.Flat, "{ $match: { Count: 9999 } }", "{ $limit: 1 }", "{ $project: { _id: 1 } }"),
            c => Flat(c).Any(f => f.Count == 9999), any => any ? 1 : 0),
        Shape.Of("scalar", "SumRate", One(c => c.Flat, d => d["v"].AsDouble, "{ $group: { _id: null, v: { $sum: '$Rate' } } }"),
            c => Flat(c).Sum(f => f.Rate), v => (int)v),
        Shape.Of("scalar", "MaxCount", One(c => c.Flat, d => d["v"].AsInt32, "{ $group: { _id: null, v: { $max: '$Count' } } }"),
            c => Flat(c).Max(f => f.Count), v => v),
        Shape.Of("scalar", "AverageWhere", One(c => c.Flat, d => d["v"].AsDouble, "{ $match: { Active: true } }", "{ $group: { _id: null, v: { $avg: '$Rate' } } }"),
            c => Flat(c).Where(f => f.Active).Average(f => f.Rate), v => (int)v),

        // ----- filter (whole entity) -----
        Shape.Of("filter", "FilterEquals", Rows(c => c.Flat, ByHand.FlatItem, "{ $match: { Count: 4242 } }"),
            c => Flat(c).Where(f => f.Count == 4242).ToList(), r => r.Count),
        Shape.Of("filter", "FilterRange", Rows(c => c.Flat, ByHand.FlatItem, "{ $match: { Count: { $gte: 2000, $lt: 3000 }, Active: true } }"),
            c => Flat(c).Where(f => f.Count >= 2000 && f.Count < 3000 && f.Active).ToList(), r => r.Count),
        Shape.Of("filter", "FilterPrefix", Rows(c => c.Flat, ByHand.FlatItem, "{ $match: { Name: /^flat-12/ } }"),
            c => Flat(c).Where(f => f.Name.StartsWith("flat-12")).ToList(), r => r.Count),
        Shape.Of("filter", "FilterContains", Rows(c => c.Flat, ByHand.FlatItem, "{ $match: { Name: /99/ } }"),
            c => Flat(c).Where(f => f.Name.Contains("99")).ToList(), r => r.Count),
        Shape.Of("filter", "FilterInList", Rows(c => c.Flat, ByHand.FlatItem, "{ $match: { Count: { $in: [" + string.Join(", ", InList) + "] } } }"),
            c => Flat(c).Where(f => InList.Contains(f.Count)).ToList(), r => r.Count),

        // ----- projection -----
        Shape.Of("projection", "ProjectScalar", Rows(c => c.Flat, d => d["Count"].AsInt32, "{ $project: { _id: 0, Count: 1 } }"),
            c => Flat(c).Select(f => f.Count).ToList(), r => r.Count),
        Shape.Of("projection", "ProjectPair", Rows(c => c.Flat, d => new { Id = d["_id"].AsObjectId, Name = d["Name"].AsString }, "{ $project: { Name: 1 } }"),
            c => Flat(c).Select(f => new { f.Id, f.Name }).ToList(), r => r.Count),
        Shape.Of("projection", "ProjectComputed",
            Rows(c => c.Flat, d => new { Id = d["_id"].AsObjectId, Score = d["Score"].AsInt64, Length = d["Length"].AsInt32 },
                "{ $project: { Score: { $add: [ { $multiply: [ '$Count', NumberLong(2) ] }, '$Big' ] }, Length: { $strLenCP: '$Name' } } }"),
            c => Flat(c).Select(f => new { f.Id, Score = f.Count * 2L + f.Big, f.Name.Length }).ToList(), r => r.Count),
        Shape.Of("projection", "ProjectDto",
            Rows(c => c.Flat, d => new FlatDto { Id = d["_id"].AsObjectId, Name = d["Name"].AsString, Rate = d["Rate"].AsDouble }, "{ $project: { Name: 1, Rate: 1 } }"),
            c => Flat(c).Select(f => new FlatDto { Id = f.Id, Name = f.Name, Rate = f.Rate }).ToList(), r => r.Count),
        Shape.Of("projection", "MediumProjectFew",
            Rows(c => c.Mediums, d => new { Id = d["_id"].AsObjectId, Prop001 = d["Prop001"].AsInt32, Prop005 = d["Prop005"].AsString }, "{ $project: { Prop001: 1, Prop005: 1 } }"),
            c => c.Mediums.AsNoTracking().Select(m => new { m.Id, m.Prop001, m.Prop005 }).ToList(), r => r.Count),
        Shape.Of("projection", "MediumFilterProject",
            Rows(c => c.Mediums, d => new { Id = d["_id"].AsObjectId, Prop003 = d["Prop003"].AsDouble, Prop010 = d["Prop010"].AsString },
                "{ $match: { Prop001: { $gt: 5000 }, Prop004: true } }", "{ $project: { Prop003: 1, Prop010: 1 } }"),
            c => c.Mediums.AsNoTracking().Where(m => m.Prop001 > 5000 && m.Prop004).Select(m => new { m.Id, m.Prop003, m.Prop010 }).ToList(), r => r.Count),

        // ----- shaping -----
        Shape.Of("shaping", "TopTen", Rows(c => c.Flat, ByHand.FlatItem, "{ $sort: { Rate: -1 } }", "{ $limit: 10 }"),
            c => Flat(c).OrderByDescending(f => f.Rate).Take(10).ToList(), r => r.Count, ordered: true),
        Shape.Of("shaping", "DeepPage",
            Rows(c => c.Flat, ByHand.FlatItem, "{ $match: { Active: true } }", "{ $sort: { Count: 1 } }", "{ $skip: 1000 }", "{ $limit: 20 }"),
            c => Flat(c).Where(f => f.Active).OrderBy(f => f.Count).Skip(1000).Take(20).ToList(), r => r.Count, ordered: true),
        Shape.Of("shaping", "Distinct", Rows(c => c.Flat, d => d["_id"].AsInt32, "{ $group: { _id: { $mod: [ '$Count', 100 ] } } }"),
            c => Flat(c).Select(f => f.Count % 100).Distinct().ToList(), r => r.Count),
        Shape.Of("shaping", "ConcatFilters",
            Rows(c => c.Flat, d => d["Name"].AsString, "{ $match: { Count: { $lt: 100 } } }", "{ $project: { _id: 0, Name: 1 } }",
                "{ $unionWith: { coll: 'FlatItems', pipeline: [ { $match: { Count: { $gt: 9900 } } }, { $project: { _id: 0, Name: 1 } } ] } }"),
            c => Flat(c).Where(f => f.Count < 100).Select(f => f.Name).Concat(Flat(c).Where(f => f.Count > 9900).Select(f => f.Name)).ToList(), r => r.Count),

        // ----- grouping -----
        Shape.Of("grouping", "GroupByCount",
            Rows(c => c.Flat, d => new { Key = d["_id"].AsInt32, N = d["N"].AsInt32, Avg = d["Avg"].AsDouble },
                "{ $group: { _id: { $mod: [ '$Count', 10 ] }, N: { $sum: 1 }, Avg: { $avg: '$Rate' } } }"),
            c => Flat(c).GroupBy(f => f.Count % 10).Select(g => new { g.Key, N = g.Count(), Avg = g.Average(x => x.Rate) }).ToList(), r => r.Count),
        Shape.Of("grouping", "GroupByOwned",
            Rows(c => c.Orders, d => new { City = d["_id"].AsString, N = d["N"].AsInt32, MaxZip = d["MaxZip"].AsInt32 },
                "{ $group: { _id: '$Shipping.Address.City', N: { $sum: 1 }, MaxZip: { $max: '$Shipping.Address.Zip' } } }"),
            c => Orders(c).GroupBy(o => o.Shipping.Address.City).Select(g => new { City = g.Key, N = g.Count(), MaxZip = g.Max(o => o.Shipping.Address.Zip) }).ToList(), r => r.Count),
        Shape.Of("grouping", "GroupByTopThree",
            Rows(c => c.Orders, d => new { City = d["_id"].AsString, N = d["N"].AsInt32 },
                "{ $group: { _id: '$Shipping.Address.City', N: { $sum: 1 } } }", "{ $sort: { N: -1, _id: 1 } }", "{ $limit: 3 }"),
            c => Orders(c).GroupBy(o => o.Shipping.Address.City).Select(g => new { City = g.Key, N = g.Count() }).OrderByDescending(x => x.N).ThenBy(x => x.City).Take(3).ToList(),
            r => r.Count, ordered: true),

        // Result-row counts matter for a reader: the first three above return 3-50 rows, which cannot show a per-row cost, so these add
        // high-cardinality, composite-key, many-accumulator, filtered, having, joined-key and list-valued groupings.
        Shape.Of("grouping", "GroupByThousandKeys",
            Rows(c => c.Flat, d => new { Key = d["_id"].AsInt32, N = d["N"].AsInt32 }, "{ $group: { _id: { $mod: [ '$Count', 1000 ] }, N: { $sum: 1 } } }"),
            c => Flat(c).GroupBy(f => f.Count % 1000).Select(g => new { g.Key, N = g.Count() }).ToList(), rows => rows.Sum(r => r.N)),
        Shape.Of("grouping", "GroupByUniqueKey",
            Rows(c => c.Flat, d => new { Key = d["_id"].AsInt32, Total = d["Total"].AsDouble }, "{ $group: { _id: '$Count', Total: { $sum: '$Rate' } } }"),
            c => Flat(c).GroupBy(f => f.Count).Select(g => new { g.Key, Total = g.Sum(x => x.Rate) }).ToList(), r => r.Count),
        Shape.Of("grouping", "GroupByCompositeKey",
            Rows(c => c.Flat, d => new { Active = d["_id"]["Active"].AsBoolean, B = d["_id"]["B"].AsInt32, N = d["N"].AsInt32, Max = d["Max"].AsDouble },
                "{ $group: { _id: { Active: '$Active', B: { $mod: [ '$Count', 100 ] } }, N: { $sum: 1 }, Max: { $max: '$Rate' } } }"),
            c => Flat(c).GroupBy(f => new { f.Active, B = f.Count % 100 })
                .Select(g => new { g.Key.Active, g.Key.B, N = g.Count(), Max = g.Max(x => x.Rate) }).ToList(), rows => rows.Sum(r => r.N)),
        Shape.Of("grouping", "GroupByManyAccumulators",
            Rows(c => c.Flat,
                d => new { Key = d["_id"].AsInt32, N = d["N"].AsInt32, Sum = d["Sum"].AsInt64, Min = d["Min"].AsInt32, Max = d["Max"].AsInt32, Avg = d["Avg"].AsDouble },
                "{ $group: { _id: { $mod: [ '$Count', 10 ] }, N: { $sum: 1 }, Sum: { $sum: '$Big' }, Min: { $min: '$Count' }, Max: { $max: '$Count' }, Avg: { $avg: '$Rate' } } }"),
            c => Flat(c).GroupBy(f => f.Count % 10)
                .Select(g => new { g.Key, N = g.Count(), Sum = g.Sum(x => x.Big), Min = g.Min(x => x.Count), Max = g.Max(x => x.Count), Avg = g.Average(x => x.Rate) })
                .ToList(), rows => rows.Sum(r => r.N)),
        Shape.Of("grouping", "GroupByFiltered",
            Rows(c => c.Flat, d => new { Key = d["_id"].AsInt32, N = d["N"].AsInt32 },
                "{ $match: { Active: true } }", "{ $group: { _id: { $mod: [ '$Count', 100 ] }, N: { $sum: 1 } } }"),
            c => Flat(c).Where(f => f.Active).GroupBy(f => f.Count % 100).Select(g => new { g.Key, N = g.Count() }).ToList(), rows => rows.Sum(r => r.N)),
        Shape.Of("grouping", "GroupByHaving",
            Rows(c => c.Flat, d => new { Key = d["_id"].AsInt32, Total = d["Total"].AsDouble },
                "{ $group: { _id: { $mod: [ '$Count', 1000 ] }, Total: { $sum: '$Rate' } } }", "{ $match: { Total: { $gt: 25000 } } }"),
            c => Flat(c).GroupBy(f => f.Count % 1000).Where(g => g.Sum(x => x.Rate) > 25_000).Select(g => new { g.Key, Total = g.Sum(x => x.Rate) })
                .ToList(), r => r.Count),
        Shape.Of("grouping", "GroupByOwnedHighCardinality",
            Rows(c => c.Orders, d => new { Key = d["_id"].AsInt32, N = d["N"].AsInt32 }, "{ $group: { _id: '$Shipping.Address.Zip', N: { $sum: 1 } } }"),
            c => Orders(c).GroupBy(o => o.Shipping.Address.Zip).Select(g => new { g.Key, N = g.Count() }).ToList(), rows => rows.Sum(r => r.N)),
        Shape.Of("grouping", "GroupByJoinedKey",
            Rows(c => c.Articles, d => new { Key = d["_id"].AsString, N = d["N"].AsInt32, Views = d["Views"].AsInt32 },
                "{ $lookup: { from: 'Categories', localField: 'CategoryId', foreignField: '_id', as: 'Category' } }", "{ $unwind: '$Category' }",
                "{ $group: { _id: '$Category.Name', N: { $sum: 1 }, Views: { $sum: '$Views' } } }"),
            c => c.Articles.AsNoTracking().GroupBy(a => a.Category!.Name).Select(g => new { g.Key, N = g.Count(), Views = g.Sum(a => a.Views) })
                .ToList(), rows => rows.Sum(r => r.N)),
        Shape.Of("grouping", "GroupByThenOrderPage",
            Rows(c => c.Flat, d => new { Key = d["_id"].AsInt32, N = d["N"].AsInt32, Total = d["Total"].AsDouble },
                "{ $group: { _id: { $mod: [ '$Count', 1000 ] }, N: { $sum: 1 }, Total: { $sum: '$Rate' } } }", "{ $sort: { Total: -1, _id: 1 } }", "{ $skip: 100 }", "{ $limit: 100 }"),
            c => Flat(c).GroupBy(f => f.Count % 1000).Select(g => new { g.Key, N = g.Count(), Total = g.Sum(x => x.Rate) })
                .OrderByDescending(r => r.Total).ThenBy(r => r.Key).Skip(100).Take(100).ToList(), r => r.Count, ordered: true),
        Shape.Of("grouping", "GroupByWithElementList",
            Rows(c => c.Flat, d => new { Key = d["_id"].AsInt32, Names = ByHand.Strings(d["Names"]) },
                "{ $match: { Count: { $lt: 2000 } } }", "{ $group: { _id: { $mod: [ '$Count', 20 ] }, Names: { $push: '$Name' } } }"),
            c => Flat(c).Where(f => f.Count < 2000).GroupBy(f => f.Count % 20).Select(g => new { g.Key, Names = g.Select(x => x.Name).ToList() })
                .ToList(), rows => rows.Sum(r => r.Names.Count)),

        // ----- owned -----
        Shape.Of("owned", "OwnedFilter", Rows(c => c.Orders, ByHand.Order, "{ $match: { 'Shipping.Carrier': 'air', 'Shipping.Address.Zip': { $gt: 11000 } } }"),
            c => Orders(c).Where(o => o.Shipping.Carrier == "air" && o.Shipping.Address.Zip > 11000).ToList(), r => r.Count),
        Shape.Of("owned", "OwnedProject",
            Rows(c => c.Orders, d => new { Code = d["Code"].AsString, City = d["City"].AsString, Zip = d["Zip"].AsInt32 }, CodeCityZip),
            c => Orders(c).Select(o => new { o.Code, o.Shipping.Address.City, o.Shipping.Address.Zip }).ToList(), r => r.Count),
        Shape.Of("owned", "CollectionAny",
            Rows(c => c.Orders, ByHand.Order, "{ $match: { 'Lines.Qty': { $gte: 3 }, 'Shipping.Address.Zip': { $lt: 10200 } } }"),
            c => Orders(c).Where(o => o.Lines.Any(l => l.Qty >= 3) && o.Shipping.Address.Zip < 10200).ToList(), r => r.Count),
        Shape.Of("owned", "CollectionCount",
            Rows(c => c.Orders, d => new { Code = d["Code"].AsString, N = d["N"].AsInt32 }, "{ $project: { _id: 0, Code: 1, N: { $size: '$Lines' } } }"),
            c => Orders(c).Select(o => new { o.Code, N = o.Lines.Count }).ToList(), r => r.Count),
        Shape.Of("owned", "NestedCollectionAny",
            Rows(c => c.Orders, ByHand.Order, "{ $match: { Lines: { $elemMatch: { 'Discounts.1': { $exists: true } } }, 'Shipping.Address.Zip': { $lt: 10100 } } }"),
            c => Orders(c).Where(o => o.Lines.Any(l => l.Discounts.Count > 1) && o.Shipping.Address.Zip < 10100).ToList(), r => r.Count),
        Shape.Of("owned", "FilterSortPageProject",
            Rows(c => c.Orders, d => new { Code = d["Code"].AsString, City = d["City"].AsString },
                "{ $match: { 'Shipping.Address.Zip': { $gt: 10500 }, 'Shipping.Carrier': 'air', Code: /^order-/ } }",
                "{ $sort: { 'Shipping.Address.Zip': 1, _id: 1 } }", "{ $skip: 100 }", "{ $limit: 100 }", "{ $project: { _id: 0, Code: 1, City: '$Shipping.Address.City' } }"),
            c => Orders(c).Where(o => o.Shipping.Address.Zip > 10500 && o.Shipping.Carrier == "air" && o.Code.StartsWith("order-"))
                .OrderBy(o => o.Shipping.Address.Zip).ThenBy(o => o.Id).Skip(100).Take(100).Select(o => new { o.Code, o.Shipping.Address.City }).ToList(),
            r => r.Count, ordered: true),

        // ----- non-scalar projections: sub-documents, arrays, owned and joined entities, nested constructions, whole entity in a construction -----
        Shape.Of("nonscalar", "ProjectOwnedReference",
            Rows(c => c.Orders, d => new { Code = d["Code"].AsString, Shipping = ByHand.Shipping(d["Shipping"].AsBsonDocument) }, "{ $project: { _id: 0, Code: 1, Shipping: 1 } }"),
            c => Orders(c).Select(o => new { o.Code, o.Shipping }).ToList(), rows => rows.Sum(r => r.Shipping.Address.Zip > 0 ? 1 : 0)),
        Shape.Of("nonscalar", "ProjectOwnedCollection",
            Rows(c => c.Orders, d => new { Code = d["Code"].AsString, Lines = ByHand.List(d["Lines"], ByHand.LineItem) }, "{ $project: { _id: 0, Code: 1, Lines: 1 } }"),
            c => Orders(c).Select(o => new { o.Code, o.Lines }).ToList(), rows => rows.Sum(r => r.Lines.Count)),
        Shape.Of("nonscalar", "ProjectOwnedCollectionSelect",
            Rows(c => c.Orders, d => new { Code = d["Code"].AsString, Skus = ByHand.Strings(d["Skus"]) }, "{ $project: { _id: 0, Code: 1, Skus: '$Lines.Sku' } }"),
            c => Orders(c).Select(o => new { o.Code, Skus = o.Lines.Select(l => l.Sku).ToList() }).ToList(), rows => rows.Sum(r => r.Skus.Count)),
        Shape.Of("nonscalar", "ProjectNestedConstruction",
            Rows(c => c.Orders, d => new { Code = d["Code"].AsString, Where = new { City = d["City"].AsString, Zip = d["Zip"].AsInt32 } }, CodeCityZip),
            c => Orders(c).Select(o => new { o.Code, Where = new { o.Shipping.Address.City, o.Shipping.Address.Zip } }).ToList(), rows => rows.Sum(r => r.Where.Zip > 0 ? 1 : 0)),
        Shape.Of("nonscalar", "ProjectWholeEntityAndScalar",
            Rows(c => c.Flat, d => new { Item = ByHand.FlatItem(d["Item"].AsBsonDocument), Length = d["Length"].AsInt32 }, ItemAndLength),
            c => Flat(c).Select(f => new { Item = f, f.Name.Length }).ToList(), rows => rows.Sum(r => r.Length > 0 ? 1 : 0)),
        Shape.Of("nonscalar", "ProjectWholeEntityAndScalarTracked",
            Rows(c => c.Flat, d => new { Item = ByHand.FlatItem(d["Item"].AsBsonDocument), Length = d["Length"].AsInt32 }, ItemAndLength),
            c => c.FlatItems.Select(f => new { Item = f, f.Name.Length }).ToList(), rows => rows.Sum(r => r.Length > 0 ? 1 : 0)),
        Shape.Of("nonscalar", "ProjectJoinedEntityTracked",
            Rows(c => c.Reviews, d => new { Stars = d["Stars"].AsInt32, Product = (Product?)ByHand.Product(d["Product"].AsBsonDocument) },
                LookupProduct, "{ $unwind: '$Product' }", "{ $project: { _id: 0, Stars: 1, Product: 1 } }"),
            c => c.Reviews.Select(r => new { r.Stars, r.Product }).ToList(), rows => rows.Count(r => r.Product != null)),
        Shape.Of("nonscalar", "ProjectCtorWrappedEntity", Rows(c => c.Flat, d => new FlatWrap(ByHand.FlatItem(d))),
            c => Flat(c).Select(f => new FlatWrap(f)).ToList(), r => r.Count),
        Shape.Of("nonscalar", "ProjectCtorWrappedEntityTracked", Rows(c => c.Flat, d => new FlatWrap(ByHand.FlatItem(d))),
            c => c.FlatItems.Select(f => new FlatWrap(f)).ToList(), r => r.Count),
        Shape.Of("nonscalar", "ProjectJoinedEntity",
            Rows(c => c.Reviews, d => new { Stars = d["Stars"].AsInt32, Product = (Product?)ByHand.Product(d["Product"].AsBsonDocument) },
                LookupProduct, "{ $unwind: '$Product' }", "{ $project: { _id: 0, Stars: 1, Product: 1 } }"),
            c => c.Reviews.AsNoTracking().Select(r => new { r.Stars, r.Product }).ToList(), rows => rows.Count(r => r.Product != null)),
        Shape.Of("nonscalar", "ProjectCorrelatedMax",
            Rows(c => c.Categories, d => new { Name = d["Name"].AsString, N = d["N"].AsInt32 }, LookupArticles, "{ $project: { _id: 0, Name: 1, N: { $max: '$Articles.Views' } } }"),
            c => c.Categories.AsNoTracking().Select(x => new { x.Name, N = x.Articles.Max(a => a.Views) }).ToList(), rows => rows.Sum(r => r.N)),

        // ----- relations -----
        Shape.Of("relations", "IncludeFiltered",
            Rows(c => c.Orders, ByHand.OrderWithAccount, "{ $match: { 'Shipping.Address.Zip': { $lt: 10500 } } }", LookupAccount, "{ $unwind: '$Account' }"),
            c => Orders(c).Where(o => o.Shipping.Address.Zip < 10500).Include(o => o.Account).ToList(), rows => rows.Count(o => o.Account != null)),
        Shape.Of("relations", "NavigationProject",
            Rows(c => c.Reviews, d => new { Stars = d["Stars"].AsInt32, Title = d["Title"].AsString },
                LookupProduct, "{ $unwind: '$Product' }", "{ $project: { _id: 0, Stars: 1, Title: '$Product.Title' } }"),
            c => c.Reviews.AsNoTracking().Select(r => new { r.Stars, r.Product!.Title }).ToList(), r => r.Count),
        Shape.Of("relations", "ExplicitJoin",
            Rows(c => c.Orders, d => new { Code = d["Code"].AsString, Name = d["Name"].AsString },
                LookupAccount, "{ $unwind: '$Account' }", "{ $project: { _id: 0, Code: 1, Name: '$Account.Name' } }"),
            c => Orders(c).Join(c.Accounts.AsNoTracking(), o => o.AccountId, a => a.Id, (o, a) => new { o.Code, a.Name }).ToList(), r => r.Count),

        // ----- includes: collection, several references, a second level, paging, tracking -----
        Shape.Of("includes", "CollectionInclude", Rows(c => c.Categories, ByHand.CategoryWithArticles, LookupArticles),
            c => c.Categories.AsNoTracking().Include(x => x.Articles).ToList(), rows => rows.Sum(x => x.Articles.Count)),
        Shape.Of("includes", "CollectionIncludeTracked", Rows(c => c.Categories, ByHand.CategoryWithArticles, LookupArticles),
            c => c.Categories.Include(x => x.Articles).ToList(), rows => rows.Sum(x => x.Articles.Count)),
        Shape.Of("includes", "CollectionIncludeFiltered",
            Rows(c => c.Categories, ByHand.CategoryWithArticles, "{ $match: { Rank: { $lt: 50 } } }", LookupArticles),
            c => c.Categories.AsNoTracking().Where(x => x.Rank < 50).Include(x => x.Articles).ToList(), rows => rows.Sum(x => x.Articles.Count)),
        Shape.Of("includes", "ThenInclude",
            Rows(c => c.Categories, ByHand.CategoryWithArticlesAndAuthors,
                "{ $lookup: { from: 'Articles', localField: '_id', foreignField: 'CategoryId', as: 'Articles', pipeline: [ " + LookupAuthor + ", { $unwind: '$Author' } ] } }"),
            c => c.Categories.AsNoTracking().Include(x => x.Articles).ThenInclude(a => a.Author)
                .ToList(), rows => rows.Sum(x => x.Articles.Count(a => a.Author != null))),
        Shape.Of("includes", "MultipleReferenceIncludes",
            Rows(c => c.Articles, ByHand.ArticleWithCategoryAndAuthor,
                "{ $lookup: { from: 'Categories', localField: 'CategoryId', foreignField: '_id', as: 'Category' } }", "{ $unwind: '$Category' }", LookupAuthor, "{ $unwind: '$Author' }"),
            c => c.Articles.AsNoTracking().Include(a => a.Category).Include(a => a.Author)
                .ToList(), rows => rows.Count(a => a.Category != null && a.Author != null)),
        Shape.Of("includes", "ReferenceIncludeTracked", Rows(c => c.Articles, ByHand.ArticleWithAuthor, LookupAuthor, "{ $unwind: '$Author' }"),
            c => c.Articles.Include(a => a.Author).ToList(), rows => rows.Count(a => a.Author != null)),
        Shape.Of("includes", "IncludePaged",
            Rows(c => c.Articles, ByHand.ArticleWithAuthor, "{ $sort: { Views: 1, _id: 1 } }", "{ $skip: 1000 }", "{ $limit: 100 }", LookupAuthor, "{ $unwind: '$Author' }"),
            c => c.Articles.AsNoTracking().OrderBy(a => a.Views).ThenBy(a => a.Id).Skip(1000).Take(100).Include(a => a.Author)
                .ToList(), rows => rows.Count(a => a.Author != null), ordered: true),
        Shape.Of("includes", "CollectionCountProject",
            Rows(c => c.Categories, d => new { Name = d["Name"].AsString, N = d["N"].AsInt32 }, LookupArticles, "{ $project: { _id: 0, Name: 1, N: { $size: '$Articles' } } }"),
            c => c.Categories.AsNoTracking().Select(x => new { x.Name, N = x.Articles.Count }).ToList(), rows => rows.Sum(r => r.N)),

        // ----- tracking: the same selective query untracked and tracked (the hand-written code is the same for both) -----
        Shape.Of("tracking", "SelectiveUntracked", Rows(c => c.Flat, ByHand.FlatItem, "{ $match: { Count: { $lt: 1000 } } }"),
            c => Flat(c).Where(f => f.Count < 1000).ToList(), r => r.Count),
        Shape.Of("tracking", "SelectiveTracked", Rows(c => c.Flat, ByHand.FlatItem, "{ $match: { Count: { $lt: 1000 } } }"),
            c => c.FlatItems.Where(f => f.Count < 1000).ToList(), r => r.Count),
    };

    public IEnumerable<object> Shapes() => AllShapes;

    private DbContextOptions<BenchmarkDbContext> _efOptionsNative = null!;
    private IDbContextFactory<BenchmarkDbContext> _nativeFactory = null!;
    private Collections _collections = null!;
    private string _dbName = null!;

    public static void Seed(BenchmarkDbContext ctx)
    {
        BenchmarkSeeder.Seed(ctx, flatCount: N, productCount: 100, reviewCount: N);
        BenchmarkSeeder.SeedExtended(ctx, accountCount: 200, orderCount: N, wideCount: 0, mediumCount: N);
        BenchmarkSeeder.SeedIncludes(ctx, categoryCount: 100, authorCount: 500, articleCount: N);
    }

    public static Collections Open(IMongoDatabase db)
        => new()
        {
            Flat = db.GetCollection<BsonDocument>("FlatItems"),
            Reviews = db.GetCollection<BsonDocument>("Reviews"),
            Products = db.GetCollection<BsonDocument>("Products"),
            Orders = db.GetCollection<BsonDocument>("Orders"),
            Accounts = db.GetCollection<BsonDocument>("Accounts"),
            Mediums = db.GetCollection<BsonDocument>("Mediums"),
            Categories = db.GetCollection<BsonDocument>("Categories"),
            Articles = db.GetCollection<BsonDocument>("Articles"),
            Authors = db.GetCollection<BsonDocument>("Authors"),
        };

    [GlobalSetup]
    public void Setup()
    {
        var conn = Environment.GetEnvironmentVariable("MONGODB_URI") ?? "mongodb://localhost:27017";
        _dbName = "ef_bench_shapes_" + Guid.NewGuid().ToString("N");
        var client = new MongoClient(conn);

        _efOptionsNative = new DbContextOptionsBuilder<BenchmarkDbContext>()
            .UseMongoDB(client, _dbName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .EnableThreadSafetyChecks(false)
            .Options;

        _nativeFactory = BenchmarkContexts.Pool(_efOptionsNative);

        using (var ctx = new BenchmarkDbContext(_efOptionsNative))
        {
            Seed(ctx);
        }

        _collections = Open(client.GetDatabase(_dbName));

        Validate();
    }

    // Every shape must return the same data in both configs, and none may be empty (an empty result would make a shape measure nothing).
    private void Validate()
    {
        var problems = new List<string>();
        foreach (var shape in AllShapes)
        {
            try
            {
                using var ctx = _nativeFactory.CreateDbContext();
                if (shape.Difference(_collections, ctx) is { } difference)
                {
                    problems.Add($"{shape.Name}: {difference}");
                }
            }
            catch (Exception ex)
            {
                problems.Add($"{shape.Name}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException("Shape validation failed:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        using var ctx = new BenchmarkDbContext(_efOptionsNative);
        ctx.Database.EnsureDeleted();
    }

    [Benchmark]
    [ArgumentsSource(nameof(Shapes))]
    public int HandWritten(Shape shape)
        => shape.HandWritten(_collections);

    [Benchmark]
    [ArgumentsSource(nameof(Shapes))]
    public int EF_Native(Shape shape)
    {
        using var ctx = _nativeFactory.CreateDbContext();
        return shape.Ef(ctx);
    }
}
