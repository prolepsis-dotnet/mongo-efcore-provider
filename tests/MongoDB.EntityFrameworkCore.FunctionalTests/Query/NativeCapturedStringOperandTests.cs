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

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A captured variable is accepted wherever a literal is, and answers the same: in <c>Like</c>, <c>ToLower()/ToUpper()</c> comparisons,
/// <c>Equals</c> ignoring case and <c>Trim</c>. The value is only known per execution, so each query is run with several values.
/// </summary>
public class NativeCapturedStringOperandTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public ObjectId Id { get; set; }
        public string Label { get; set; } = "";
        public string? S { get; set; }
    }

    private static readonly (string Label, string? S)[] Values =
    [
        ("title", "Seattle"), ("lower", "seattle"), ("upper", "SEATTLE"), ("other", "Portland"), ("padded", "  pad  "),
        ("x-padded", "xxpadxx"), ("dollar", "$pad$"), ("symbols", "a.b%c"), ("empty", ""), ("null", null)
    ];

    [Theory]
    [InlineData("Sea%")]
    [InlineData("%ttl_")]
    [InlineData("a.b%")]
    [InlineData("a\\%")]
    [InlineData("")]
    public void Like_with_a_captured_pattern_matches_as_the_literal_does(string pattern)
    {
        using var db = CreateContext(Seed(), MongoQueryProvider.NativeOnly);

        // Like has no client implementation, so the literal form, translated before this change, is the oracle.
        var parameter = Expression.Parameter(typeof(Row), "x");
        var literal = Expression.Lambda<Func<Row, bool>>(
            Expression.Call(
                typeof(DbFunctionsExtensions), nameof(DbFunctionsExtensions.Like), null,
                Expression.Constant(EF.Functions), Expression.Property(parameter, nameof(Row.S)), Expression.Constant(pattern)),
            parameter);
        var negatedLiteral = Expression.Lambda<Func<Row, bool>>(Expression.Not(literal.Body), parameter);

        Assert.Equal(Labels(db.Entities.Where(literal)), Labels(db.Entities.Where(x => EF.Functions.Like(x.S!, pattern))));
        Assert.Equal(Labels(db.Entities.Where(negatedLiteral)), Labels(db.Entities.Where(x => !EF.Functions.Like(x.S!, pattern))));
    }

    [Fact]
    public void Like_with_a_captured_null_pattern_matches_nothing_and_its_negation_everything()
    {
        using var db = CreateContext(Seed(), MongoQueryProvider.NativeOnly);

        List<string> Run(string? pattern) => Labels(db.Entities.Where(x => EF.Functions.Like(x.S!, pattern!)));

        Assert.Empty(Run(null));
        Assert.NotEmpty(Run("Sea%"));
        Assert.Empty(Run(null));

        string? none = null;
        Assert.Equal(Values.Length + 1, db.Entities.Count(x => !EF.Functions.Like(x.S!, none!)));
    }

    [Theory]
    [InlineData("seattle")]
    [InlineData("SEATTLE")]
    [InlineData("Seattle")]
    [InlineData("a.b%c")]
    [InlineData("")]
    [InlineData(null)]
    public void Case_mapped_comparison_with_a_captured_value_matches_objects(string? term)
    {
        var collection = Seed();

        // Over objects a null S throws here; the provider reads it as null, as it does for the literal.
        AssertMatchesObjects(collection, x => x.S!.ToLower() == term, x => x.S?.ToLowerInvariant() == term);
        AssertMatchesObjects(collection, x => x.S!.ToUpper() == term, x => x.S?.ToUpperInvariant() == term);
        AssertMatchesObjects(collection, x => x.S!.ToLower() != term, x => x.S?.ToLowerInvariant() != term);
        AssertMatchesObjects(collection, x => term == x.S!.ToUpperInvariant(), x => term == x.S?.ToUpperInvariant());
    }

    [Theory]
    [InlineData("seattle")]
    [InlineData("SeAtTlE")]
    [InlineData("A.B%C")]
    [InlineData("")]
    [InlineData(null)]
    public void Equals_ignoring_case_with_a_captured_value_matches_objects(string? term)
    {
        var collection = Seed();

        AssertMatchesObjects(
            collection,
            x => string.Equals(x.S, term, StringComparison.OrdinalIgnoreCase),
            x => string.Equals(x.S, term, StringComparison.OrdinalIgnoreCase));
        AssertMatchesObjects(
            collection,
            x => !string.Equals(term, x.S, StringComparison.OrdinalIgnoreCase),
            x => !string.Equals(term, x.S, StringComparison.OrdinalIgnoreCase));
        AssertMatchesObjects(
            collection,
            x => x.S!.Equals(term, StringComparison.OrdinalIgnoreCase),
            x => string.Equals(x.S, term, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Sea")]
    [InlineData("sea")]
    [InlineData("SEA")]
    [InlineData("")]
    [InlineData(null)]
    public void Anchored_match_on_a_case_mapped_string_with_a_captured_term_matches_as_the_literal_does(string? term)
    {
        var collection = Seed();

        bool Lower(string? s, string? t) => t != null && s != null && s.ToLowerInvariant().StartsWith(t, StringComparison.Ordinal);
        bool Upper(string? s, string? t) => t != null && s != null && s.ToUpperInvariant().Contains(t, StringComparison.Ordinal);

        AssertMatchesObjects(collection, x => x.S!.ToLower().StartsWith(term!), x => Lower(x.S, term));
        AssertMatchesObjects(collection, x => !x.S!.ToLower().StartsWith(term!), x => !Lower(x.S, term));
        AssertMatchesObjects(collection, x => x.S!.ToUpper().Contains(term!), x => Upper(x.S, term));
    }

    [Theory]
    [InlineData('x')]
    [InlineData(' ')]
    [InlineData('$')]
    public void Trim_with_a_captured_char_matches_objects(char trimmed)
    {
        var collection = Seed();

        AssertMatchesObjects(collection, x => x.S!.Trim(trimmed) == "pad", x => x.S?.Trim(trimmed) == "pad");
        AssertMatchesObjects(collection, x => x.S!.TrimStart(trimmed) == "pad" + trimmed + trimmed, x => x.S?.TrimStart(trimmed) == "pad" + trimmed + trimmed);
        AssertMatchesObjects(collection, x => x.S!.TrimEnd(trimmed) != "", x => x.S?.TrimEnd(trimmed) != "");
    }

    [Theory]
    [InlineData("x$")]
    [InlineData("$")]
    [InlineData(" ")]
    [InlineData("")]
    [InlineData(null)]
    public void Trim_with_captured_chars_matches_objects(string? trimmed)
    {
        var collection = Seed();
        var chars = trimmed?.ToCharArray();

        // Null or empty chars trim white space.
        AssertMatchesObjects(collection, x => x.S!.Trim(chars) == "pad", x => x.S?.Trim(chars) == "pad");
        AssertMatchesObjects(collection, x => x.S!.TrimStart(chars) == "pad  ", x => x.S?.TrimStart(chars) == "pad  ");
        AssertMatchesObjects(collection, x => x.S!.TrimEnd(chars) == "  pad", x => x.S?.TrimEnd(chars) == "  pad");
    }

    [Fact]
    public void Literal_null_answers_as_a_captured_null_does()
    {
        using var db = CreateContext(Seed(), MongoQueryProvider.NativeOnly);

        Assert.Empty(Labels(db.Entities.Where(x => EF.Functions.Like(x.S!, null!))));
        Assert.Equal(["missing", "null"], Labels(db.Entities.Where(x => string.Equals(x.S, null, StringComparison.OrdinalIgnoreCase))));
    }

    [Fact]
    public void One_compiled_query_reads_the_captured_value_on_each_execution_wherever_it_is_used()
    {
        using var db = CreateContext(Seed(), MongoQueryProvider.NativeOnly);

        foreach (var term in new[] { "seattle", null, "SEATTLE", "seattle" })
        {
            var all = db.Entities.AsNoTracking().ToList();
            var expected = all.Where(x => x.S?.ToLowerInvariant() == term).Select(x => x.Label)
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            var others = all.Where(x => !string.Equals(x.S, term, StringComparison.OrdinalIgnoreCase)).Select(x => x.Label)
                .OrderBy(x => x, StringComparer.Ordinal).ToList();

            Assert.Equal(expected, Labels(db.Entities.Where(x => x.S!.ToLower() == term)));

            // Beside a field-to-field comparison, and in a projection, the test is an expression rather than a query filter.
            Assert.Equal(expected, Labels(db.Entities.Where(x => x.S!.ToLower() == term || x.S == x.Label + "?")));
            Assert.Equal(others, Labels(db.Entities.Where(x => !string.Equals(x.S, term, StringComparison.OrdinalIgnoreCase) || x.S == x.Label + "?")));
            Assert.Equal(
                expected,
                db.Entities.AsNoTracking().Select(x => new { x.Label, Match = x.S!.ToLower() == term }).ToList()
                    .Where(x => x.Match).Select(x => x.Label).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal(expected.Count, db.Entities.Count(x => x.S!.ToLower() == term));
        }
    }

    private static List<string> Labels(IQueryable<Row> query)
        => query.AsNoTracking().Select(x => x.Label).ToList().OrderBy(x => x, StringComparer.Ordinal).ToList();

    private void AssertMatchesObjects(
        TestCollection<Row> collection, Expression<Func<Row, bool>> query, Func<Row, bool> overObjects)
    {
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var expected = db.Entities.AsNoTracking().ToList().Where(overObjects).Select(x => x.Label)
            .OrderBy(x => x, StringComparer.Ordinal).ToList();

        Assert.Equal(expected, Labels(db.Entities.Where(query)));
    }

    private TestCollection<Row> Seed([System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var collectionName = TemporaryDatabaseFixtureBase.CreateCollectionName(name, Guid.NewGuid().ToString("N")[..8]);
        var collection = database.OpenCollection<Row>(collectionName);
        collection.Seed(Values.Select(v => new Row { Label = v.Label, S = v.S }));
        database.MongoDatabase.GetCollection<BsonDocument>(collectionName)
            .InsertOne(new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "Label", "missing" } });
        return collection;
    }

    private static SingleEntityDbContext<Row> CreateContext(TestCollection<Row> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                    .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });
}
