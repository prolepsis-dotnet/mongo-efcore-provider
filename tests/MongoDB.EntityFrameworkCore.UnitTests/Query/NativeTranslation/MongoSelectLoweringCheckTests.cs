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

using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

/// <summary>
/// The controls of <see cref="MongoSelectLoweringCheck"/>: selects with a part that one of the lowerer's paths doesn't write. The gates of the translation
/// keep such a select from the lowerer, so only a select that is built by hand has one.
/// </summary>
public class MongoSelectLoweringCheckTests
{
    private class Parent
    {
        public ObjectId Id { get; set; }
        public int A { get; set; }
        public List<Child> Children { get; set; } = [];
    }

    private class Child
    {
        public ObjectId Id { get; set; }
        public ObjectId ParentId { get; set; }
    }

    [Fact]
    public void Is_on_in_test_runs()
        => Assert.True(MongoSelectLoweringCheck.IsEnabled);

    [Fact]
    public void Every_field_of_a_select_is_a_part_or_is_named_as_not_being_one()
    {
        string[] known =
        [
            .. MongoSelectLoweringCheck.Parts.Keys, .. MongoSelectLoweringCheck.ClientFacts.Keys, .. MongoSelectLoweringCheck.NotParts.Keys
        ];
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var fields = typeof(MongoSelectDefinition).GetFields(instance).Select(f => f.Name).ToList();
        var properties = typeof(MongoSelectDefinition).GetProperties(instance).Select(p => p.Name);

        var unknown = fields.Where(field => !NamesOf(field).Any(known.Contains)).ToList();
        Assert.True(
            unknown.Count == 0,
            $"{nameof(MongoSelectLoweringCheck)} doesn't know {string.Join(", ", unknown)}. Add what the lowerer has to write to Parts and report it there "
            + "with Wrote, what only the client reads to ClientFacts, and anything else to NotParts with the reason.");

        Assert.Empty(known.GroupBy(name => name).Where(names => names.Count() > 1).Select(names => names.Key));
        Assert.Empty(known.Except(fields).Except(properties));
    }

    // The property that a field is behind, and the name of the field itself.
    private static string[] NamesOf(string field)
        => field switch
        {
            "_projections" => [nameof(MongoSelectDefinition.Projection)],
            ['<', .. var rest] => [rest[..rest.IndexOf('>')]],
            ['_', var first, .. var rest] => [field, char.ToUpperInvariant(first) + rest],
            _ => [field]
        };

    [Fact]
    public void Accepts_a_complete_select()
    {
        var (query, navigation) = CreateQuery();
        query.Select.AddPredicateConjunct(Condition());
        query.Select.AppendLimit(new MongoConstantExpression(2, null));
        query.AddLookup(new LookupExpression(navigation));
        query.Select.AddProjection(Projection());

        Assert.NotEmpty(new MongoSelectLowerer().Lower(query));
    }

    [Fact]
    public void Accepts_complete_operands()
    {
        var query = CreateQuery().Query;
        query.Select.AddProjection(Projection());
        var operand = CreateQuery().Query;
        operand.Select.AddPredicateConjunct(Condition());
        operand.Select.AddProjection(Projection());
        query.Select.AppendSetOperation(new MongoSetOperation(MongoSetOperationKind.Union, operand, operandsProjected: true));
        query.Select.AppendLimit(new MongoConstantExpression(2, null));

        Assert.NotEmpty(new MongoSelectLowerer().Lower(query));
    }

    [Fact]
    public void Finds_a_projection_that_an_operand_of_entities_loses()
    {
        var operand = CreateQuery().Query;
        operand.Select.AddProjection(Projection());

        AssertFound(
            QueryOver(MongoSetOperationKind.Concat, operand, operandsProjected: false),
            "In the Concat operand of the outermost select, Projection is left out. That select has: Projection.");
    }

    [Fact]
    public void Finds_a_part_that_a_first_operand_loses()
    {
        var firstOperand = CreateQuery().Query;
        firstOperand.Select.Cardinality = MongoCardinality.ForReducer(MongoReducerKind.First, typeof(Parent));
        var query = new MongoQueryExpression(
            firstOperand.CollectionExpression.EntityType, new MongoSelectDefinition(firstOperand));

        AssertFound(query, "In the first operand of the outermost select, Cardinality is left out.");
    }

    [Fact]
    public void Finds_a_g_First_that_an_operand_of_values_loses()
    {
        var operand = CreateQuery().Query;
        operand.Select.Grouping = new MongoGrouping([new MongoGroupingKeyPart(null, new MongoElementRefExpression("A", typeof(int)))], []);
        operand.Select.GroupsToWholeDocument = true;
        operand.Select.AddProjection(Projection());

        AssertFound(
            QueryOver(MongoSetOperationKind.Union, operand, operandsProjected: true),
            "In the Union operand of the outermost select, GroupsToWholeDocument is left out.");
    }

    [Fact]
    public void Finds_an_operator_that_an_unwound_operand_loses()
    {
        var query = CreateQuery().Query;
        query.Select.AddUnwindSource(MongoUnwindSource.Owned("Items", innerEntityType: null!));
        var operand = CreateQuery().Query;
        operand.Select.AppendPostJoinDistinct(new MongoDistinctOp());
        operand.Select.AddUnwindSource(MongoUnwindSource.Owned("Items", innerEntityType: null!));
        query.Select.AppendUnwoundConcat(operand);

        AssertFound(query, "In the unwound operand of the outermost select, PostJoinOps (MongoDistinctOp) is left out.");
    }

    [Fact]
    public void Finds_a_group_key_that_was_never_resolved()
    {
        var query = CreateQuery().Query;
        query.Select.PendingGroupKey = [new MongoGroupingKeyPart(null, new MongoElementRefExpression("A", typeof(int)))];

        AssertFound(query, "In the outermost select, PendingGroupKey is left out.");
    }

    [Fact]
    public void Finds_a_part_that_is_written_twice()
    {
        var query = CreateQuery().Query;
        var link = new MongoSetOperation(MongoSetOperationKind.Concat, CreateQuery().Query, operandsProjected: false);
        query.Select.AppendSetOperation(link);
        query.Select.AppendSetOperation(link);

        AssertFound(query, "In the outermost select, SetOperations (MongoSetOperation) is written 2 times.");
    }

    [Fact]
    public void Finds_paging_that_the_lookup_of_a_join_loses_but_ignores_an_order()
    {
        var (query, navigation) = CreateQuery();
        var inner = CreateQuery().Query;
        var join = query.AddJoin(navigation.TargetEntityType, isLeftOuter: false);
        join.Alias = "_lookup_Children";
        join.Lookup = new LookupExpression(navigation);
        join.InnerQuery = inner;
        query.AddLookup(join.Lookup);
        inner.Select.StartOrReplaceSort(new MongoOrdering(new MongoElementRefExpression("A", typeof(int)), true));

        Assert.NotEmpty(new MongoSelectLowerer().Lower(query));

        inner.Select.AppendLimit(new MongoConstantExpression(2, null));

        var message = AssertFound(
            query, "In the inner side of join '_lookup_Children' of the outermost select, PipelineOps (MongoLimitOp) is left out.");
        // With paging, the order decides which documents there are.
        Assert.Contains("PipelineOps (MongoSortOp) is left out", message);
    }

    [Fact]
    public void Finds_one_of_two_filters_that_the_lookup_of_a_join_loses()
    {
        var (query, navigation) = CreateQuery();
        var inner = CreateQuery().Query;
        var join = query.AddJoin(navigation.TargetEntityType, isLeftOuter: false);
        join.Alias = "_lookup_Children";
        join.Lookup = new LookupExpression(navigation) { PipelineKind = LookupPipelineKind.FilteredJoinInner };
        join.InnerQuery = inner;
        query.AddLookup(join.Lookup);
        var (first, second) = (Condition(), Condition());
        inner.Select.AddPredicateConjunct(first);
        inner.Select.AddPredicateConjunct(second);

        join.Lookup.InnerPredicate = new MongoBinaryExpression(MongoBinaryOperator.AndAlso, first, second);
        Assert.NotEmpty(new MongoSelectLowerer().Lower(query));

        join.Lookup.InnerPredicate = second;
        AssertFound(query, "In the inner side of join '_lookup_Children' of the outermost select, PipelineOps (MongoMatchOp) is left out.");
    }

    [Fact]
    public void A_part_without_a_stage_is_not_written()
    {
        var query = CreateQuery().Query;
        query.Select.AddProjection(Projection());
        var check = new MongoSelectLoweringCheck(query);
        var stages = new List<MongoPipelineStage>();

        check.Wrote(query.Select, stages, stages.Count, nameof(query.Select.Projection));

        var message = Assert.Throws<UnreachableException>(check.EveryPartIsWrittenOnce).Message;
        Assert.Contains("Projection is left out", message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Finds_characters_of_a_string_that_the_first_operand_does_not_have(bool firstHasThemToo)
    {
        var operand = CreateQuery().Query;
        operand.Select.AddProjection(Projection());
        operand.Select.HasStringSequenceProjectionLeaf = true;
        operand.Select.HasCharacterListProjectionLeaf = true;
        var query = QueryOver(MongoSetOperationKind.Concat, operand, operandsProjected: true);
        query.Select.HasStringSequenceProjectionLeaf = firstHasThemToo;

        if (firstHasThemToo)
        {
            Assert.NotEmpty(new MongoSelectLowerer().Lower(query));
        }
        else
        {
            AssertFound(query, "HasStringSequenceProjectionLeaf is only read from the outermost select.");
        }
    }

    [Fact]
    public void Finds_a_fact_for_the_client_on_an_operand()
    {
        var operand = CreateQuery().Query;
        operand.Select.ClientDistinct = true;

        AssertFound(
            QueryOver(MongoSetOperationKind.Concat, operand, operandsProjected: false), "ClientDistinct is only read from the outermost select.");
    }

    [Fact]
    public void Finds_a_filter_that_reads_a_lookup_written_after_it()
    {
        var (query, navigation) = CreateQuery();
        var lookup = new LookupExpression(navigation);
        query.AddLookup(lookup);
        query.Select.AddPredicateConjunct(
            new MongoBinaryExpression(
                MongoBinaryOperator.Equal, new MongoElementRefExpression(lookup.As + ".A", typeof(int)), new MongoConstantExpression(1, null)));

        AssertFound(query, $"A MongoMatchStage is written before the lookup '{lookup.As}' that it reads.");
    }

    private static string AssertFound(MongoQueryExpression query, string problem)
    {
        var message = Assert.Throws<UnreachableException>(() => new MongoSelectLowerer().Lower(query)).Message;
        Assert.Contains(problem, message);
        return message;
    }

    private static MongoQueryExpression QueryOver(MongoSetOperationKind kind, MongoQueryExpression operand, bool operandsProjected)
    {
        var query = CreateQuery().Query;
        if (operandsProjected)
        {
            query.Select.AddProjection(Projection());
        }

        query.Select.AppendSetOperation(new MongoSetOperation(kind, operand, operandsProjected));
        return query;
    }

    private static MongoProjection Projection()
        => new("A", new MongoElementRefExpression("A", typeof(int)));

    private static MongoConstantExpression Condition()
        => new(true, null);

    private static (MongoQueryExpression Query, INavigation Navigation) CreateQuery()
    {
        using var db = SingleEntityDbContext.Create<Parent>(mb =>
        {
            mb.Entity<Child>();
            mb.Entity<Parent>().HasMany(p => p.Children).WithOne().HasForeignKey(c => c.ParentId);
        });
        var entityType = db.Model.FindEntityType(typeof(Parent))!;
        return (new MongoQueryExpression(entityType), entityType.FindNavigation(nameof(Parent.Children))!);
    }
}
