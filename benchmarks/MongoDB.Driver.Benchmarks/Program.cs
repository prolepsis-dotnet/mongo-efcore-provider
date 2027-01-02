using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Linq;
using MongoDB.EntityFrameworkCore.Benchmarks;

// The query shapes of QueryShapeBenchmarks, as an application writes them for the official driver: typed collections, LINQ, and the typed Lookup for
// a collection. They are not tuned to send what EF sends; a note says so where the server does clearly different work.
// ../compare-with-official-driver.py starts this program, after MongoDB.EntityFrameworkCore.Benchmarks has seeded the database: <uri> <database>.
//
// The EF query of a shape whose name ends with Tracked is tracked. All others are AsNoTracking, or return no entities. The driver never tracks.
//
// A shape has the name, the data and the order of its twin. If the application would get the data in another type, Add takes a function that puts it
// into the twin's type. It is used for the hash only, and not measured.
//
// Left out:
//   ThenInclude - a lookup inside a lookup. LINQ can't express it, and the typed fluent API needs a pipeline of BsonDocuments for the inner one.
var database = new MongoClient(args[0]).GetDatabase(args[1]);
var flat = database.GetCollection<FlatItem>("FlatItems");
var mediums = database.GetCollection<MediumEntity>("Mediums");
var reviews = database.GetCollection<Review>("Reviews");
var products = database.GetCollection<Product>("Products");
var orders = database.GetCollection<Order>("Orders");
var accounts = database.GetCollection<Account>("Accounts");
var categories = database.GetCollection<Category>("Categories");
var articles = database.GetCollection<Article>("Articles");
var authors = database.GetCollection<Author>("Authors");
var inList = Enumerable.Range(0, 200).Select(i => i * 50).ToArray();

var arms = new Dictionary<(string Shape, string Arm), Arm>();
var notes = new Dictionary<string, string>
{
    ["CollectionCountProject"] = "EF counts inside the lookup, so the server answers from the index and doesn't read the articles. The other two fetch every article to count it."
};

// ----- scalar -----
Add("CountAll", () => flat.AsQueryable().Count(), n => n);
Add("CountWhere", () => flat.AsQueryable().Count(f => f.Active && f.Count > 2500), n => n);
Add("AnyMatch", () => flat.AsQueryable().Any(f => f.Count == 9999), any => any ? 1 : 0);
Add("SumRate", () => flat.AsQueryable().Sum(f => f.Rate), v => (int)v);
Add("MaxCount", () => flat.AsQueryable().Max(f => f.Count), v => v);
Add("AverageWhere", () => flat.AsQueryable().Where(f => f.Active).Average(f => f.Rate), v => (int)v);

// ----- filter (whole entity) -----
Add("FilterEquals", () => flat.AsQueryable().Where(f => f.Count == 4242).ToList(), r => r.Count);
Add("FilterRange", () => flat.AsQueryable().Where(f => f.Count >= 2000 && f.Count < 3000 && f.Active).ToList(), r => r.Count);
Add("FilterPrefix", () => flat.AsQueryable().Where(f => f.Name.StartsWith("flat-12")).ToList(), r => r.Count);
Add("FilterContains", () => flat.AsQueryable().Where(f => f.Name.Contains("99")).ToList(), r => r.Count);
Add("FilterInList", () => flat.AsQueryable().Where(f => inList.Contains(f.Count)).ToList(), r => r.Count);

// ----- projection -----
Add("ProjectScalar", () => flat.AsQueryable().Select(f => f.Count).ToList(), r => r.Count);
Add("ProjectPair", () => flat.AsQueryable().Select(f => new { f.Id, f.Name }).ToList(), r => r.Count);
Add("ProjectComputed", () => flat.AsQueryable().Select(f => new { f.Id, Score = f.Count * 2L + f.Big, f.Name.Length }).ToList(), r => r.Count);
Add("ProjectDto", () => flat.AsQueryable().Select(f => new FlatDto { Id = f.Id, Name = f.Name, Rate = f.Rate }).ToList(), r => r.Count);
Add("MediumProjectFew", () => mediums.AsQueryable().Select(m => new { m.Id, m.Prop001, m.Prop005 }).ToList(), r => r.Count);
Add("MediumFilterProject",
    () => mediums.AsQueryable().Where(m => m.Prop001 > 5000 && m.Prop004).Select(m => new { m.Id, m.Prop003, m.Prop010 }).ToList(), r => r.Count);

// ----- shaping -----
Add("TopTen", () => flat.AsQueryable().OrderByDescending(f => f.Rate).Take(10).ToList(), r => r.Count, ordered: true);
Add("DeepPage", () => flat.AsQueryable().Where(f => f.Active).OrderBy(f => f.Count).Skip(1000).Take(20).ToList(), r => r.Count, ordered: true);
Add("Distinct", () => flat.AsQueryable().Select(f => f.Count % 100).Distinct().ToList(), r => r.Count);
Add("ConcatFilters",
    () => flat.AsQueryable().Where(f => f.Count < 100).Select(f => f.Name).Concat(flat.AsQueryable().Where(f => f.Count > 9900).Select(f => f.Name)).ToList(),
    r => r.Count);

// ----- grouping -----
Add("GroupByCount",
    () => flat.AsQueryable().GroupBy(f => f.Count % 10).Select(g => new { g.Key, N = g.Count(), Avg = g.Average(x => x.Rate) }).ToList(), r => r.Count);
Add("GroupByOwned",
    () => orders.AsQueryable().GroupBy(o => o.Shipping.Address.City).Select(g => new { City = g.Key, N = g.Count(), MaxZip = g.Max(o => o.Shipping.Address.Zip) }).ToList(),
    r => r.Count);
Add("GroupByTopThree",
    () => orders.AsQueryable().GroupBy(o => o.Shipping.Address.City).Select(g => new { City = g.Key, N = g.Count() })
        .OrderByDescending(x => x.N).ThenBy(x => x.City).Take(3).ToList(),
    r => r.Count, ordered: true);
Add("GroupByThousandKeys",
    () => flat.AsQueryable().GroupBy(f => f.Count % 1000).Select(g => new { g.Key, N = g.Count() }).ToList(), rows => rows.Sum(r => r.N));
Add("GroupByUniqueKey",
    () => flat.AsQueryable().GroupBy(f => f.Count).Select(g => new { g.Key, Total = g.Sum(x => x.Rate) }).ToList(), r => r.Count);
Add("GroupByCompositeKey",
    () => flat.AsQueryable().GroupBy(f => new { f.Active, B = f.Count % 100 })
        .Select(g => new { g.Key.Active, g.Key.B, N = g.Count(), Max = g.Max(x => x.Rate) }).ToList(),
    rows => rows.Sum(r => r.N));
Add("GroupByManyAccumulators",
    () => flat.AsQueryable().GroupBy(f => f.Count % 10)
        .Select(g => new { g.Key, N = g.Count(), Sum = g.Sum(x => x.Big), Min = g.Min(x => x.Count), Max = g.Max(x => x.Count), Avg = g.Average(x => x.Rate) })
        .ToList(),
    rows => rows.Sum(r => r.N));
Add("GroupByFiltered",
    () => flat.AsQueryable().Where(f => f.Active).GroupBy(f => f.Count % 100).Select(g => new { g.Key, N = g.Count() }).ToList(), rows => rows.Sum(r => r.N));
Add("GroupByHaving",
    () => flat.AsQueryable().GroupBy(f => f.Count % 1000).Where(g => g.Sum(x => x.Rate) > 25_000).Select(g => new { g.Key, Total = g.Sum(x => x.Rate) }).ToList(),
    r => r.Count);
Add("GroupByOwnedHighCardinality",
    () => orders.AsQueryable().GroupBy(o => o.Shipping.Address.Zip).Select(g => new { g.Key, N = g.Count() }).ToList(), rows => rows.Sum(r => r.N));
Add("GroupByJoinedKey",
    () => articles.AsQueryable().Join(categories.AsQueryable(), a => a.CategoryId, c => c.Id, (a, c) => new { a.Views, c.Name })
        .GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count(), Views = g.Sum(x => x.Views) }).ToList(),
    rows => rows.Sum(r => r.N));
Add("GroupByThenOrderPage",
    () => flat.AsQueryable().GroupBy(f => f.Count % 1000).Select(g => new { g.Key, N = g.Count(), Total = g.Sum(x => x.Rate) })
        .OrderByDescending(r => r.Total).ThenBy(r => r.Key).Skip(100).Take(100).ToList(),
    r => r.Count, ordered: true);
Add("GroupByWithElementList",
    () => flat.AsQueryable().Where(f => f.Count < 2000).GroupBy(f => f.Count % 20).Select(g => new { g.Key, Names = g.Select(x => x.Name).ToList() }).ToList(),
    rows => rows.Sum(r => r.Names.Count));

// ----- owned -----
Add("OwnedFilter", () => orders.AsQueryable().Where(o => o.Shipping.Carrier == "air" && o.Shipping.Address.Zip > 11000).ToList(), r => r.Count);
Add("OwnedProject", () => orders.AsQueryable().Select(o => new { o.Code, o.Shipping.Address.City, o.Shipping.Address.Zip }).ToList(), r => r.Count);
Add("CollectionAny", () => orders.AsQueryable().Where(o => o.Lines.Any(l => l.Qty >= 3) && o.Shipping.Address.Zip < 10200).ToList(), r => r.Count);
Add("CollectionCount", () => orders.AsQueryable().Select(o => new { o.Code, N = o.Lines.Count }).ToList(), r => r.Count);
Add("NestedCollectionAny",
    () => orders.AsQueryable().Where(o => o.Lines.Any(l => l.Discounts.Count > 1) && o.Shipping.Address.Zip < 10100).ToList(), r => r.Count);
Add("FilterSortPageProject",
    () => orders.AsQueryable().Where(o => o.Shipping.Address.Zip > 10500 && o.Shipping.Carrier == "air" && o.Code.StartsWith("order-"))
        .OrderBy(o => o.Shipping.Address.Zip).ThenBy(o => o.Id).Skip(100).Take(100).Select(o => new { o.Code, o.Shipping.Address.City }).ToList(),
    r => r.Count, ordered: true);

// ----- non-scalar projections -----
Add("ProjectOwnedReference", () => orders.AsQueryable().Select(o => new { o.Code, o.Shipping }).ToList(), rows => rows.Sum(r => r.Shipping.Address.Zip > 0 ? 1 : 0));
Add("ProjectOwnedCollection", () => orders.AsQueryable().Select(o => new { o.Code, o.Lines }).ToList(), rows => rows.Sum(r => r.Lines.Count));
Add("ProjectOwnedCollectionSelect",
    () => orders.AsQueryable().Select(o => new { o.Code, Skus = o.Lines.Select(l => l.Sku).ToList() }).ToList(), rows => rows.Sum(r => r.Skus.Count));
Add("ProjectNestedConstruction",
    () => orders.AsQueryable().Select(o => new { o.Code, Where = new { o.Shipping.Address.City, o.Shipping.Address.Zip } }).ToList(),
    rows => rows.Sum(r => r.Where.Zip > 0 ? 1 : 0));
foreach (var shape in new[] { "ProjectWholeEntityAndScalar", "ProjectWholeEntityAndScalarTracked" })
    Add(shape, () => flat.AsQueryable().Select(f => new { Item = f, f.Name.Length }).ToList(), rows => rows.Sum(r => r.Length > 0 ? 1 : 0));
foreach (var shape in new[] { "ProjectJoinedEntity", "ProjectJoinedEntityTracked" })
    Add(shape, () => reviews.AsQueryable().Join(products.AsQueryable(), r => r.ProductId, p => p.Id, (r, p) => new { r.Stars, Product = p }).ToList(), r => r.Count);
foreach (var shape in new[] { "ProjectCtorWrappedEntity", "ProjectCtorWrappedEntityTracked" })
    Add(shape, () => flat.AsQueryable().AsEnumerable().Select(f => new FlatWrap(f)).ToList(), r => r.Count);
Add("ProjectCorrelatedMax",
    () => categories.AsQueryable().GroupJoin(articles.AsQueryable(), c => c.Id, a => a.CategoryId, (c, a) => new { c.Name, N = a.Max(x => x.Views) }).ToList(),
    rows => rows.Sum(r => r.N));

// ----- relations -----
Add("IncludeFiltered",
    () => orders.AsQueryable().Where(o => o.Shipping.Address.Zip < 10500)
        .Join(accounts.AsQueryable(), o => o.AccountId, a => a.Id, (o, a) => new { Order = o, Account = a }).ToList(),
    r => r.Count,
    rows => rows.Select(r => { r.Order.Account = r.Account; return r.Order; }).ToList());
Add("NavigationProject",
    () => reviews.AsQueryable().Join(products.AsQueryable(), r => r.ProductId, p => p.Id, (r, p) => new { r.Stars, p.Title }).ToList(), r => r.Count);
Add("ExplicitJoin",
    () => orders.AsQueryable().Join(accounts.AsQueryable(), o => o.AccountId, a => a.Id, (o, a) => new { o.Code, a.Name }).ToList(), r => r.Count);

// ----- includes -----
foreach (var shape in new[] { "CollectionInclude", "CollectionIncludeTracked" })
    AddWithArticles(shape, () => categories.Aggregate()
        .Lookup<Category, Article, Category>(articles, c => c.Id, a => a.CategoryId, c => c.Articles).ToList());
AddWithArticles("CollectionIncludeFiltered", () => categories.Aggregate().Match(c => c.Rank < 50)
    .Lookup<Category, Article, Category>(articles, c => c.Id, a => a.CategoryId, c => c.Articles).ToList());
Add("MultipleReferenceIncludes",
    () => articles.AsQueryable()
        .Join(categories.AsQueryable(), a => a.CategoryId, c => c.Id, (a, c) => new { Article = a, Category = c })
        .Join(authors.AsQueryable(), x => x.Article.AuthorId, au => au.Id, (x, au) => new { x.Article, x.Category, Author = au }).ToList(),
    r => r.Count,
    rows => rows.Select(r =>
    {
        (r.Article.Category, r.Article.Author) = (r.Category, r.Author);
        r.Category.Articles.Add(r.Article);
        return r.Article;
    }).ToList());
Add("ReferenceIncludeTracked",
    () => articles.AsQueryable().Join(authors.AsQueryable(), a => a.AuthorId, au => au.Id, (a, au) => new { Article = a, Author = au }).ToList(),
    r => r.Count,
    rows => rows.Select(r => { r.Article.Author = r.Author; return r.Article; }).ToList());
Add("IncludePaged",
    () => articles.AsQueryable().OrderBy(a => a.Views).ThenBy(a => a.Id).Skip(1000).Take(100)
        .Join(authors.AsQueryable(), a => a.AuthorId, au => au.Id, (a, au) => new { Article = a, Author = au }).ToList(),
    r => r.Count,
    rows => rows.Select(r => { r.Article.Author = r.Author; return r.Article; }).ToList(), ordered: true);
Add("CollectionCountProject",
    () => categories.AsQueryable().GroupJoin(articles.AsQueryable(), c => c.Id, a => a.CategoryId, (c, a) => new { c.Name, N = a.Count() }).ToList(),
    rows => rows.Sum(r => r.N));

// ----- tracking -----
foreach (var shape in new[] { "SelectiveUntracked", "SelectiveTracked" })
    Add(shape, () => flat.AsQueryable().Where(f => f.Count < 1000).ToList(), r => r.Count);

return ArmServer.Run(arms, typeof(MongoClient).Assembly, notes);

void Add<T>(string shape, Func<T> query, Func<T, int> checksum, Func<T, object>? twin = null, bool ordered = false)
    => arms.Add((shape, "Official"), new Arm(
        () => checksum(query()), () => twin is null ? SameData.Hash(query(), ordered) : SameData.Hash(twin(query()), ordered)));

// The lookup fills Category.Articles. Include also sets Article.Category, which an application would do itself if it needed it.
void AddWithArticles(string shape, Func<List<Category>> query)
    => Add(shape, query, rows => rows.Sum(c => c.Articles.Count), rows =>
    {
        foreach (var category in rows)
            foreach (var article in category.Articles)
                article.Category = category;
        return rows;
    });

internal sealed class FlatDto
{
    public ObjectId Id { get; set; }
    public string Name { get; set; } = "";
    public double Rate { get; set; }
}

internal sealed class FlatWrap(FlatItem item)
{
    public FlatItem Item { get; } = item;
}
