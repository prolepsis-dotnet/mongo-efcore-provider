using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Whippet;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

// The code an application would write without EF Core: a pipeline of BsonDocuments, and an object built by hand from each document that comes
// back. It uses no LINQ, typed collections, class maps or builders of the driver. It does the work of the EF query beside it: the same rows,
// fields and objects. It does not track, so a tracked and an untracked EF query have the same hand-written twin.
internal static class ByHand
{
    // A pipeline without parameters is parsed once, as an application would keep it in a static field.
    public static BsonDocument[] Pipeline(params string[] stages) => stages.Select(s => BsonDocument.Parse(s)).ToArray();

    public static List<T> ToList<T>(this IMongoCollection<BsonDocument> collection, Func<BsonDocument, T> read, params BsonDocument[] pipeline)
    {
        var rows = new List<T>();
        using var cursor = collection.Aggregate<BsonDocument>(pipeline);
        while (cursor.MoveNext())
        {
            foreach (var document in cursor.Current)
            {
                rows.Add(read(document));
            }
        }

        return rows;
    }

    public static async Task<List<T>> ToListAsync<T>(this IMongoCollection<BsonDocument> collection, Func<BsonDocument, T> read, params BsonDocument[] pipeline)
    {
        var rows = new List<T>();
        using var cursor = await collection.AggregateAsync<BsonDocument>(pipeline).ConfigureAwait(false);
        while (await cursor.MoveNextAsync().ConfigureAwait(false))
        {
            foreach (var document in cursor.Current)
            {
                rows.Add(read(document));
            }
        }

        return rows;
    }

    // ----- pipelines shared by the benchmark classes and the profile harness -----
    public static readonly BsonDocument[] All = [];
    public static readonly BsonDocument[] Active = Pipeline("{ $match: { Active: true } }");
    public static readonly BsonDocument[] FirstActive = Pipeline("{ $match: { Active: true } }", "{ $limit: 1 }");
    public static readonly BsonDocument[] OrderByTake = Pipeline("{ $sort: { Count: 1 } }", "{ $limit: 100 }");
    public static readonly BsonDocument[] ReviewsWithProduct = Pipeline(
        "{ $lookup: { from: 'Products', localField: 'ProductId', foreignField: '_id', as: 'Product' } }", "{ $unwind: '$Product' }");

    // The account is looked up after the paging, so only the 1,500 orders of the page are joined, as in the EF query.
    public static readonly BsonDocument[] ComplexQuery = Pipeline(
        "{ $match: { 'Shipping.Address.Zip': { $gt: 10500 }, Code: { $ne: null } } }",
        "{ $sort: { 'Shipping.Address.City': -1, _id: 1 } }",
        "{ $skip: 50 }",
        "{ $limit: 1500 }",
        "{ $lookup: { from: 'Accounts', localField: 'AccountId', foreignField: '_id', as: 'Account' } }",
        "{ $unwind: '$Account' }");

    public static BsonDocument[] ById(ObjectId id, int limit)
        => [new BsonDocument("$match", new BsonDocument("_id", id)), new BsonDocument("$limit", limit)];

    public static ObjectId IdAt(IMongoCollection<BsonDocument> collection, int index)
        => collection.ToList(d => d["_id"].AsObjectId, new BsonDocument("$skip", index), new BsonDocument("$limit", 1)).FirstOrDefault();

    // ----- documents to objects -----
    public static FlatItem FlatItem(BsonDocument d) => new()
    {
        Id = d["_id"].AsObjectId,
        Count = d["Count"].AsInt32,
        Big = d["Big"].AsInt64,
        Name = d["Name"].AsString,
        Active = d["Active"].AsBoolean,
        Rate = d["Rate"].AsDouble
    };

    public static Product Product(BsonDocument d) => new() { Id = d["_id"].AsObjectId, Title = d["Title"].AsString };

    public static Review ReviewWithProduct(BsonDocument d) => new()
    {
        Id = d["_id"].AsObjectId,
        Stars = d["Stars"].AsInt32,
        ProductId = d["ProductId"].AsObjectId,
        Product = Product(d["Product"].AsBsonDocument)
    };

    public static Account Account(BsonDocument d) => new() { Id = d["_id"].AsObjectId, Name = d["Name"].AsString, Tier = d["Tier"].AsString };

    public static Order Order(BsonDocument d) => new()
    {
        Id = d["_id"].AsObjectId,
        Code = d["Code"].AsString,
        AccountId = d["AccountId"].AsObjectId,
        Shipping = Shipping(d["Shipping"].AsBsonDocument),
        Lines = List(d["Lines"], LineItem)
    };

    public static Order OrderWithAccount(BsonDocument d)
    {
        var order = Order(d);
        order.Account = Account(d["Account"].AsBsonDocument);
        return order;
    }

    public static ShippingInfo Shipping(BsonDocument d)
    {
        var address = d["Address"].AsBsonDocument;
        return new ShippingInfo
        {
            Carrier = d["Carrier"].AsString,
            Address = new OrderAddress { Street = address["Street"].AsString, City = address["City"].AsString, Zip = address["Zip"].AsInt32 }
        };
    }

    public static LineItem LineItem(BsonDocument d)
    {
        var meta = d["Meta"].AsBsonDocument;
        return new LineItem
        {
            Sku = d["Sku"].AsString,
            Qty = d["Qty"].AsInt32,
            Meta = new ItemMeta { Category = meta["Category"].AsString, Weight = meta["Weight"].AsDouble },
            Discounts = List(d["Discounts"], x => new Discount { Kind = x["Kind"].AsString, Amount = x["Amount"].AsDecimal })
        };
    }

    public static Author Author(BsonDocument d) => new() { Id = d["_id"].AsObjectId, Name = d["Name"].AsString };

    public static Category Category(BsonDocument d) => new() { Id = d["_id"].AsObjectId, Rank = d["Rank"].AsInt32, Name = d["Name"].AsString };

    public static Article Article(BsonDocument d) => new()
    {
        Id = d["_id"].AsObjectId,
        Title = d["Title"].AsString,
        Views = d["Views"].AsInt32,
        CategoryId = d["CategoryId"].AsObjectId,
        AuthorId = d["AuthorId"].AsObjectId
    };

    public static Article ArticleWithAuthor(BsonDocument d)
    {
        var article = Article(d);
        article.Author = Author(d["Author"].AsBsonDocument);
        return article;
    }

    // Both ends of the relationship are set, as Include does.
    public static Article ArticleWithCategoryAndAuthor(BsonDocument d)
    {
        var article = ArticleWithAuthor(d);
        article.Category = Category(d["Category"].AsBsonDocument);
        article.Category.Articles.Add(article);
        return article;
    }

    public static Category CategoryWithArticles(BsonDocument d) => CategoryWithArticles(d, Article);

    public static Category CategoryWithArticlesAndAuthors(BsonDocument d) => CategoryWithArticles(d, ArticleWithAuthor);

    private static Category CategoryWithArticles(BsonDocument d, Func<BsonDocument, Article> read)
    {
        var category = Category(d);
        category.Articles = List(d["Articles"], read);
        foreach (var article in category.Articles)
        {
            article.Category = category;
        }

        return category;
    }

    public static List<T> List<T>(BsonValue array, Func<BsonDocument, T> read)
    {
        var items = array.AsBsonArray;
        var list = new List<T>(items.Count);
        foreach (var item in items)
        {
            list.Add(read(item.AsBsonDocument));
        }

        return list;
    }

    public static List<string> Strings(BsonValue array)
    {
        var items = array.AsBsonArray;
        var list = new List<string>(items.Count);
        foreach (var item in items)
        {
            list.Add(item.AsString);
        }

        return list;
    }
}

// Checks, before anything is timed, that the hand-written code and the EF query return the same data, and not only as many rows.
internal static class SameData
{
    private static readonly JsonSerializerOptions Options = new()
    {
        // Writes a reference where an object is reached again, so that a navigation that only one of the two sets is a difference.
        ReferenceHandler = ReferenceHandler.Preserve,
        Converters = { new ObjectIdConverter() }
    };

    // Returns what is different, or null. The order of the rows counts only where the query sets one.
    public static string? Difference<T>(T handWritten, T ef, bool ordered)
    {
        var (left, right) = (Rows(handWritten), Rows(ef));
        if (left.Count != right.Count)
        {
            return $"hand-written has {left.Count} rows, EF has {right.Count}";
        }

        if (left.Count == 0)
        {
            return "both return no rows, so there is nothing to measure";
        }

        if (!ordered)
        {
            left.Sort(StringComparer.Ordinal);
            right.Sort(StringComparer.Ordinal);
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
            {
                return $"row {i} is {Short(left[i])} hand-written and {Short(right[i])} with EF";
            }
        }

        return null;
    }

    public static void Check<T>(string name, T handWritten, T ef, bool ordered = false)
    {
        if (Difference(handWritten, ef, ordered) is { } difference)
        {
            throw new InvalidOperationException($"{name}: {difference}.");
        }
    }

    private static List<string> Rows<T>(T result)
        => result is System.Collections.IEnumerable rows and not string
            ? rows.Cast<object?>().Select(r => JsonSerializer.Serialize(r, Options)).ToList()
            : [JsonSerializer.Serialize(result, Options)];

    private static string Short(string row) => row.Length <= 300 ? row : row[..300] + "...";

    private sealed class ObjectIdConverter : JsonConverter<ObjectId>
    {
        public override ObjectId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => ObjectId.Parse(reader.GetString());

        public override void Write(Utf8JsonWriter writer, ObjectId value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }
}
