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

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;
using MongoDB.EntityFrameworkCore.Serializers;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

/// <summary>
/// Tests for the native <c>$vectorSearch</c> IR: the <see cref="MongoSelectDefinition.VectorSearch"/> slot, the
/// lowerer emitting it first, and the <see cref="MongoPipelineFactory"/> rendering (a deferred slot for the
/// search, a constant score <c>$addFields</c>).
/// </summary>
/// <remarks>
/// Selects are hand-built to test emission and rendering independently of the gate. Rendered bodies must equal
/// the baselines in the specification suite byte-for-byte.
/// </remarks>
public class NativeVectorSearchStageTests
{
    // Cut-down spec-suite Book: a "Floats" vector property, a "FloatsIndex" index, and the is_published
    // element rename the pre-filter baseline depends on.
    private class Book
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public bool IsPublished { get; set; }
        public float[] Floats { get; set; } = [];
    }

    private static SingleEntityDbContext<Book> CreateContext()
        => SingleEntityDbContext.Create<Book>(mb =>
        {
            mb.Entity<Book>(b =>
            {
                b.Property(x => x.IsPublished).HasElementName("is_published");
                b.HasIndex(x => x.Floats, "FloatsIndex").IsVectorIndex(VectorSimilarity.Cosine, 2);
            });
        });

    // The exact input vector the specification suite's VectorSearch_floats uses.
    private static readonly QueryVector InputVector = new[] { 0.33f, -0.52f };

    // Copied verbatim from SpecificationTests/Query/VectorSearchMongoTest.cs.
    private const string FloatsBaseline =
        """{ "$vectorSearch" : { "path" : "Floats", "limit" : 4, "numCandidates" : 40, "index" : "FloatsIndex", "queryVector" : [0.33000001311302185, -0.51999998092651367] } }""";

    private const string BoolPreFilterBaseline =
        """{ "$vectorSearch" : { "path" : "Floats", "limit" : 4, "numCandidates" : 40, "index" : "FloatsIndex", "filter" : { "is_published" : { "$eq" : true } }, "queryVector" : [0.33000001311302185, -0.51999998092651367] } }""";

    private const string ScoreBaseline =
        """{ "$addFields" : { "__score" : { "$meta" : "vectorSearchScore" } } }""";

    private static MongoVectorSearch VectorSearch(
        IEntityType entityType,
        MongoExpression? preFilter = null,
        Expression? queryVectorArgument = null,
        Expression? limitArgument = null,
        Expression? optionsArgument = null)
        => new(
            entityType,
            (Expression<Func<Book, float[]>>)(b => b.Floats),
            preFilter,
            queryVectorArgument ?? Expression.Constant(InputVector),
            limitArgument ?? Expression.Constant(4),
            optionsArgument ?? Expression.Constant(
                new VectorQueryOptions("FloatsIndex"), typeof(VectorQueryOptions?)));

    private static MongoNativeBuildContext BuildContext(
        IReadOnlyDictionary<string, object?>? parameterValues = null,
        IDictionary<string, object>? additionalState = null)
        => new(
            parameterValues ?? new Dictionary<string, object?>(),
            new BsonSerializerFactory(),
            // Only touched when the requested index is absent from the model, which no test here arranges.
            QueryLogger: null!,
            additionalState ?? new Dictionary<string, object>());

    private static MongoExpression TitleEquals(IEntityType entityType, string title)
        => new MongoBinaryExpression(
            MongoBinaryOperator.Equal,
            new MongoFieldExpression(entityType.FindProperty(nameof(Book.Title))!, "Title"),
            new MongoConstantExpression(title, entityType.FindProperty(nameof(Book.Title))!));

    [Fact]
    public void Vector_search_lowers_first_then_its_score_companion_then_the_where()
    {
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;

        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(entityType);
        query.Select.AddPredicateConjunct(TitleEquals(entityType, "Action"));

        var stages = new MongoSelectLowerer().Lower(query);

        Assert.Equal(3, stages.Count);
        Assert.IsType<MongoVectorSearchStage>(stages[0]);
        Assert.IsType<MongoVectorSearchScoreStage>(stages[1]);
        Assert.IsType<MongoMatchStage>(stages[2]);
    }

    [Fact]
    public void Vector_search_slot_is_an_anchor_not_a_terminal_operator()
    {
        // A .Where after a vector search must keep recording into PipelineOps, so the slot must not count
        // toward HasTerminalOperator. Route is unaffected too.
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;

        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(entityType);
        query.Select.AddPredicateConjunct(TitleEquals(entityType, "Action"));

        Assert.False(query.Select.HasTerminalOperator);
        Assert.Equal(NativeRoute.WholeEntity, query.Select.Route);
        Assert.Single(query.Select.PipelineOps);
        Assert.Empty(query.Select.TrailingOps);
    }

    [Fact]
    public void Rendered_body_is_byte_equal_to_the_committed_VectorSearch_floats_baseline()
    {
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;

        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(entityType);
        query.Select.AddPredicateConjunct(TitleEquals(entityType, "Action"));

        var pipeline = MongoPipelineFactory
            .Create(new MongoSelectLowerer().Lower(query), new MongoQueryLanguageRenderer())
            .Build(BuildContext());

        Assert.Equal(3, pipeline.Length);
        Assert.Equal(FloatsBaseline, pipeline[0].ToString());
        Assert.Equal(ScoreBaseline, pipeline[1].ToString());
        Assert.Equal(BsonDocument.Parse("""{ "$match" : { "Title" : { "$eq" : "Action" } } }"""), pipeline[2]);
    }

    [Fact]
    public void Absent_options_resolve_the_single_vector_index_declared_in_the_model()
    {
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;

        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(
            entityType, optionsArgument: Expression.Constant(null, typeof(VectorQueryOptions?)));

        var pipeline = MongoPipelineFactory
            .Create(new MongoSelectLowerer().Lower(query), new MongoQueryLanguageRenderer())
            .Build(BuildContext());

        // Same body: the index name is resolved from the model when the query does not name one.
        Assert.Equal(FloatsBaseline, pipeline[0].ToString());
    }

    [Fact]
    public void Pre_filter_is_rendered_at_compile_time_and_embedded_in_the_body()
    {
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;

        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(
            entityType,
            preFilter: new MongoFieldExpression(entityType.FindProperty(nameof(Book.IsPublished))!, "is_published"));

        var pipeline = MongoPipelineFactory
            .Create(new MongoSelectLowerer().Lower(query), new MongoQueryLanguageRenderer())
            .Build(BuildContext());

        Assert.Equal(BoolPreFilterBaseline, pipeline[0].ToString());
    }

    [Fact]
    public void Parameterized_pre_filter_substitutes_per_execution_without_consuming_the_template()
    {
        // The pre-filter is rendered once and Build substitutes sentinels in place, so the deferred builder
        // must embed a clone or the second execution sees a spent template.
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;
        var isPublished = entityType.FindProperty(nameof(Book.IsPublished))!;

        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(
            entityType,
            preFilter: new MongoBinaryExpression(
                MongoBinaryOperator.Equal,
                new MongoFieldExpression(isPublished, "is_published"),
                new MongoParameterExpression("p0", isPublished)));

        var factory = MongoPipelineFactory.Create(
            new MongoSelectLowerer().Lower(query), new MongoQueryLanguageRenderer());

        var first = factory.Build(BuildContext(new Dictionary<string, object?> { ["p0"] = true }));
        var second = factory.Build(BuildContext(new Dictionary<string, object?> { ["p0"] = false }));

        Assert.Equal(BoolPreFilterBaseline, first[0].ToString());
        Assert.Equal(
            BoolPreFilterBaseline.Replace(""""is_published" : { "$eq" : true }"""", """"is_published" : { "$eq" : false }""""),
            second[0].ToString());
    }

    private const string Action = """{ "Title" : { "$eq" : "Action" } }""";
    private const string NotAction = """{ "Title" : { "$ne" : "Action" } }""";
    private const string Published = """{ "is_published" : { "$eq" : true } }""";

    // EF replaces a captured bool beside && or || with its value before translation.
    private static readonly bool No = false;
    private static readonly bool Yes = true;

    private static readonly Dictionary<string, (Expression<Func<Book, bool>> Filter, string? Rendered)> PreFiltersWithConstants = new()
    {
        ["false_in_or"] = (b => No || b.Title == "Action", Action),
        ["false_last_in_or"] = (b => b.Title == "Action" || No, Action),
        ["false_in_a_longer_or"] = (b => b.IsPublished || No || b.Title == "Action", $$"""{ "$or" : [{{Published}}, {{Action}}] }"""),
        ["true_in_or"] = (b => Yes || b.Title == "Action", null),
        ["true_in_and"] = (b => Yes && b.Title == "Action", Action),
        ["true_last_in_and"] = (b => b.Title == "Action" && Yes, Action),
        ["negated_true_in_or"] = (b => !Yes || b.Title == "Action", Action),
        ["false_in_negated_or"] = (b => !(No || b.Title == "Action"), NotAction),
        ["true_in_negated_and"] = (b => !(Yes && b.Title == "Action"), NotAction),
        ["false_in_negated_and"] = (b => !(No && b.Title == "Action"), null),
        ["false_in_or_in_and"] = (b => b.IsPublished && (No || b.Title == "Action"), """{ "is_published" : { "$eq" : true }, "Title" : { "$eq" : "Action" } }"""),
        ["true_in_or_in_and"] = (b => b.IsPublished && (Yes || b.Title == "Action"), Published),
        ["false_in_and_in_or"] = (b => b.IsPublished || (No && b.Title == "Action"), Published),
        ["true"] = (b => Yes, null)
    };

    public static TheoryData<string> PreFilterWithConstantNames => [.. PreFiltersWithConstants.Keys];

    [Theory]
    [MemberData(nameof(PreFilterWithConstantNames))]
    public void Pre_filter_is_sent_without_its_constant_conditions(string name)
    {
        var (filter, rendered) = PreFiltersWithConstants[name];

        var (stage, state) = BuildWithPreFilter(filter);

        Assert.Equal(rendered, stage.TryGetValue("filter", out var sent) ? sent.ToString() : null);
        Assert.DoesNotContain("MatchesNothing", state.Keys);
    }

    private static readonly Dictionary<string, Expression<Func<Book, bool>>> FalsePreFilters = new()
    {
        ["false"] = b => No,
        ["in_and"] = b => No && b.Title == "Action",
        ["in_and_in_and"] = b => b.IsPublished && (b.Title == "Action" && No),
        ["true_in_negated_or"] = b => !(Yes || b.Title == "Action"),
        ["both_sides_of_or"] = b => No || (b.IsPublished && No)
    };

    public static TheoryData<string> FalsePreFilterNames => [.. FalsePreFilters.Keys];

    [Theory]
    [MemberData(nameof(FalsePreFilterNames))]
    public void Pre_filter_that_is_always_false_marks_the_query(string name)
    {
        var (stage, state) = BuildWithPreFilter(FalsePreFilters[name]);

        Assert.False(stage.Contains("filter"));
        Assert.Contains("MatchesNothing", state.Keys);
    }

    [Fact]
    public void Pre_filter_that_is_only_a_parameter_is_read_per_execution()
    {
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;
        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(entityType, new MongoParameterExpression("p0", forSerialization: null));
        var factory = MongoPipelineFactory.Create(new MongoSelectLowerer().Lower(query), new MongoQueryLanguageRenderer());

        foreach (var value in new[] { true, false, true })
        {
            var state = new Dictionary<string, object>();
            var pipeline = factory.Build(BuildContext(new Dictionary<string, object?> { ["p0"] = value }, state));

            Assert.Equal(FloatsBaseline, pipeline[0].ToString());
            Assert.Equal(!value, state.ContainsKey("MatchesNothing"));
        }
    }

    private static (BsonDocument Stage, Dictionary<string, object> State) BuildWithPreFilter(Expression<Func<Book, bool>> filter)
    {
        using var db = CreateContext();
        var query = new MongoQueryExpression(db.Model.FindEntityType(typeof(Book))!);
        filter = (Expression<Func<Book, bool>>)new ConditionEvaluator().Visit(filter);
        var call = (MethodCallExpression)db.Set<Book>()
            .VectorSearch(b => b.Floats, filter, InputVector, 4, new VectorQueryOptions("FloatsIndex")).Expression;
        Assert.True(NativeVectorSearchBinder.TryBind(query, call));

        var state = new Dictionary<string, object>();
        var pipeline = MongoPipelineFactory
            .Create(new MongoSelectLowerer().Lower(query), new MongoQueryLanguageRenderer())
            .Build(BuildContext(additionalState: state));
        return (pipeline[0]["$vectorSearch"].AsBsonDocument, state);
    }

    private sealed class ConditionEvaluator : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
            => node.Member.Name switch
            {
                nameof(Yes) => Expression.Constant(true),
                nameof(No) => Expression.Constant(false),
                _ => base.VisitMember(node)
            };

        protected override Expression VisitUnary(UnaryExpression node)
            => base.VisitUnary(node) is var visited && visited is UnaryExpression { NodeType: ExpressionType.Not, Operand: ConstantExpression { Value: bool value } }
                ? Expression.Constant(!value)
                : visited;
    }

    [Fact]
    public void Runtime_arguments_are_resolved_from_this_executions_query_parameters()
    {
        // Exercises the query-parameter arm (via NativeQueryParameter) rather than the constant one; the
        // node's shape differs by EF version, hence the #if.
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;

#if EF8 || EF9
        const string vectorName = QueryCompilationContext.QueryParameterPrefix + "vector_0";
        const string limitName = QueryCompilationContext.QueryParameterPrefix + "limit_0";
        const string optionsName = QueryCompilationContext.QueryParameterPrefix + "options_0";
        Expression vectorArgument = Expression.Parameter(typeof(QueryVector), vectorName);
        Expression limitArgument = Expression.Parameter(typeof(int), limitName);
        Expression optionsArgument = Expression.Parameter(typeof(VectorQueryOptions?), optionsName);
#else
        const string vectorName = "__vector_0";
        const string limitName = "__limit_0";
        const string optionsName = "__options_0";
        Expression vectorArgument = new QueryParameterExpression(vectorName, typeof(QueryVector));
        Expression limitArgument = new QueryParameterExpression(limitName, typeof(int));
        Expression optionsArgument = new QueryParameterExpression(optionsName, typeof(VectorQueryOptions?));
#endif

        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(
            entityType,
            queryVectorArgument: vectorArgument,
            limitArgument: limitArgument,
            optionsArgument: optionsArgument);

        var factory = MongoPipelineFactory.Create(
            new MongoSelectLowerer().Lower(query), new MongoQueryLanguageRenderer());

        var pipeline = factory.Build(BuildContext(new Dictionary<string, object?>
        {
            [vectorName] = InputVector,
            [limitName] = 4,
            [optionsName] = new VectorQueryOptions("FloatsIndex")
        }));

        Assert.Equal(FloatsBaseline, pipeline[0].ToString());

        // The limit is genuinely read per execution — and numCandidates is derived from it.
        var second = factory.Build(BuildContext(new Dictionary<string, object?>
        {
            [vectorName] = InputVector,
            [limitName] = 3,
            [optionsName] = new VectorQueryOptions("FloatsIndex")
        }));

        Assert.Equal(
            FloatsBaseline.Replace(""""limit" : 4, "numCandidates" : 40"""", """"limit" : 3, "numCandidates" : 30""""),
            second[0].ToString());
    }

    [Fact]
    public void Build_records_the_zero_results_diagnostic_state()
    {
        // QueryingEnumerable's zero-results warning reads these entries from AdditionalState; without them an
        // empty native vector query would throw KeyNotFoundException.
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;

        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(entityType);

        var additionalState = new Dictionary<string, object>();
        MongoPipelineFactory
            .Create(new MongoSelectLowerer().Lower(query), new MongoQueryLanguageRenderer())
            .Build(BuildContext(additionalState: additionalState));

        Assert.Same(
            entityType.FindProperty(nameof(Book.Floats)),
            additionalState["VectorQueryProperty"]);
        Assert.Equal("FloatsIndex", additionalState["VectorQueryIndexName"]);
    }

    [Fact]
    public void The_parameter_values_only_Build_overload_refuses_a_vector_search_template()
    {
        // A vector-search template always has a deferred slot, so the parameter-values overload must throw
        // rather than emit a pipeline with a hole.
        using var db = CreateContext();
        var entityType = db.Model.FindEntityType(typeof(Book))!;

        var query = new MongoQueryExpression(entityType);
        query.Select.VectorSearch = VectorSearch(entityType);

        var factory = MongoPipelineFactory.Create(
            new MongoSelectLowerer().Lower(query), new MongoQueryLanguageRenderer());

        var exception = Assert.Throws<InvalidOperationException>(
            () => factory.Build(new Dictionary<string, object?>()));

        Assert.Contains("deferred", exception.Message);
    }
}
