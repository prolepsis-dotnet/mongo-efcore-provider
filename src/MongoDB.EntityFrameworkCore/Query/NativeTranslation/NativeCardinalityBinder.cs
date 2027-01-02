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
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Populates <see cref="MongoSelectDefinition.Cardinality"/> for reducer and scalar-aggregate terminal operators; a
/// <see langword="false"/> return from <see cref="NativeSlotPopulator.PopulateNativeSlots"/>'s call marks the query non-native.
/// </summary>
internal static class NativeCardinalityBinder
{
    /// <summary>Synthesizes a native <c>$limit</c> (1 for First*, 2 for Single* so "more than one" stays detectable); EF's base cardinality reduction applies the First/Single throws.</summary>
    internal static bool TryBindReducer(MongoQueryExpression mongoQ, MongoReducerKind kind, Type resultType)
    {
        var select = mongoQ.Select;

        // The $limit goes after the grouping, set operation or unwinding that gives the rows (MongoSelectDefinition.ActiveOps).
        var isPostGroupReducer = select.IsProjectedDistinctOutput || select.IsFinalizedKeyedGroupOutput;

        var isPostSetOpReducer = select.IsProjectedSetOpOutput;

        // The $limit follows joins that can drop or repeat a row (isAfterJoins below).
        var isPostSetOpProjectionReducer = select.IsProjectionOfSetOpOutput;

        if (select.HasTerminalOperator && !select.IsSetOpTerminalOnly && !isPostGroupReducer && !isPostSetOpReducer
            && !isPostSetOpProjectionReducer && !select.IsUnwindTerminalOnly)
            return false;

        // The $limit of a reducer after a join goes after the join: one in PipelineOps would be ahead of the $lookup/$unwind, so First() would limit to
        // the first outer row and drop it if it has no match. That holds for the query's own joins and for the join of an Include alike: EF puts both
        // ahead of the reducer. It makes no difference if every join keeps the row count (a left-outer reference-navigation $lookup), whose $unwind
        // neither drops nor multiplies rows. An operator that read the joined side has already moved what follows it past the join
        // (MongoSelectDefinition.PostJoinOps).
        var isAfterJoins = (select.HasConfirmedJoinLookup || select.ConfirmedReferenceIncludeCount > 0)
                           && !select.RecordsPastLookups
                           && (select.SetOperation is null || select.CombinesEntities) && !isPostGroupReducer
                           && !mongoQ.AreAllJoinsRowCountPreserving();

        // Whether Last can flip the sort ahead of the joins of the Includes: only if none of them can repeat a row. A lookup by `_id` can't; one by an
        // alternate key can, since the server doesn't enforce that the key is unique.
        var isSortUsable = !isAfterJoins
                           || !select.HasConfirmedJoinLookup
                           && mongoQ.Joins.All(join => join.IsRowCountPreserving || join.Lookup is { MatchesAtMostOneDocument: true });

        // No HasLimit guard: consecutive $limits narrow monotonically (Take(3).First() emits [$limit 3, $limit 1]).

        // Last/LastOrDefault: with a prior sort, flip it and reuse the First path. Without one, or if the sort is ahead of joins that can repeat a row, mark MongoCardinality.UnorderedLastRow, rendered as
        // $group{_id:null,_last:{$last:"$$ROOT"}} + $replaceRoot. That collapses the whole input so must run after any $lookup.
        var isUnorderedLast = kind is MongoReducerKind.Last or MongoReducerKind.LastOrDefault
            && !(isSortUsable && select.TryFlipTrailingSortDirection());

        if (isUnorderedLast && select.Grouping != null && !select.IsFinalizedKeyedGroupOutput)
            return false;

        var cardinality = MongoCardinality.ForReducer(kind, resultType, isUnorderedLast);

        if (!isUnorderedLast)
        {
            var limit = kind is MongoReducerKind.Single or MongoReducerKind.SingleOrDefault ? 2 : 1;
            var count = new MongoConstantExpression(limit, forSerialization: null);
            if (isAfterJoins)
                select.AppendLimitAfterJoins(count);
            else
                select.AppendLimit(count);
        }

        // Cardinality and Grouping are normally exclusive; the exceptions are a reducer over the grouped rows (see TryBindAggregate) and a grouped source1 of
        // a set operation, whose $group precedes the combine.
        if (select.Grouping is { } grouping)
            select.SetGroupedTerminalAggregate(grouping, cardinality);
        else
            select.Cardinality = cardinality;
        return true;
    }

    /// <summary>Whether the operators recorded so far run before a <c>$lookup</c> and <c>$unwind</c> that can drop or multiply rows.</summary>
    internal static bool IsSortAheadOfRowChangingJoins(MongoQueryExpression mongoQ)
        => !mongoQ.Select.RecordsPastLookups && !mongoQ.AreAllJoinsRowCountPreserving();

    /// <summary>
    /// The single server-computed value a preceding bare scalar <c>Select</c> projected (<c>Select(o =&gt; o.OrderID * 2)</c>) when
    /// <paramref name="sourceShaper"/> reads exactly that value back with no client-side computation on top; otherwise <see langword="null"/>.
    /// A selector-less terminal (<c>Sum()</c>/<c>Min()</c>/<c>Contains(item)</c>) reduces this value.
    /// </summary>
    /// <remarks>
    /// The shaper check rejects client evaluation (it leaves a non-<see cref="ProjectionBindingExpression"/> node). The string-sequence leaf
    /// ERASES its call from the shaper (registered as one projection member, <see cref="MongoSelectDefinition.HasStringSequenceProjectionLeaf"/>),
    /// so it is excluded by flag. The alias is deliberately NOT checked: a bare member keeps its document-path alias, only a computed leaf takes
    /// <see cref="NativeProjectionBinder.SyntheticBareProjectionAlias"/>. A one-member DTO projection has a single projection too, but a construction shaper.
    /// </remarks>
    internal static MongoProjection? TryGetBareServerValueProjection(MongoQueryExpression mongoQ, Expression sourceShaper)
    {
        var select = mongoQ.Select;
        if ((select.Grouping != null || select.HasTerminalOperator) && !select.IsProjectedSetOpOutput && !select.IsProjectionOfSetOpOutput
            && !select.IsUnwindTerminalOnly && !select.GroupsToWholeDocument
            || select.HasStringSequenceProjectionLeaf
            || select.Projection is not [var projection])
        {
            return null;
        }

        // `GroupBy(..).Select(g => g.First()).Select(o => 3)`: the shaper holds the value itself, and the $project gives the same one.
        if (select.GroupsToWholeDocument
            && !projection.Expression.AnyNode(n => n is not (MongoConstantExpression or MongoParameterExpression or MongoConvertExpression)))
            return projection;

        while (sourceShaper is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
            sourceShaper = convert.Operand;

        // `Select(o => o.Score ?? 0)`: the server computes the whole value, which the shaper reads by its alias. Not one that can be null where C# throws: the operator would
        // leave it out, or take it for less than every number. (The null of a function of a text, ThrowsOnNull, is left out as EF does.)
        return sourceShaper is ProjectionBindingExpression
               || sourceShaper is NativeComputedLeafExpression
               && projection is { ThrowsWhenUnmatched: false, ReadsOptionalReference: false }
               && !(projection.Source is { } source && NativeGroupByBinder.ReadsNullOfNullableAsValue(source, projection.Expression))
            ? projection
            : null;
    }

    /// <summary>
    /// Binds a terminal <c>source.Contains(item)</c> as <c>source.Any(x =&gt; x == item)</c>: over a bare scalar <c>Select</c> as an equality
    /// <c>$match</c> on that field or computed value, or over a whole-entity source via ordinary entity-equality translation. <see langword="false"/> for any
    /// other shape (joined projection, client-wrapped shaper).
    /// </summary>
    internal static bool TryBindContains(MongoQueryExpression mongoQ, Expression sourceShaper, Expression item)
    {
        var select = mongoQ.Select;

        // `Select(o => o.Status).Distinct().Contains(item)`, also over the values of groups (`GroupBy(..).Select(g => g.Count()).Distinct()`)
        if (select is { IsProjectedDistinctOutput: true, Cardinality: null }
            && (select.IsBareProjection || select.Projection is [{ Alias: NativeProjectionBinder.SyntheticBareProjectionAlias }]))
            return TryBindContainsAsAny(mongoQ, sourceShaper, item);

        // `GroupBy(o => o.Country).Select(g => g.Count()).Contains(item)`
        if (select is { IsFinalizedKeyedGroupOutput: true, IsFlattenedKeyedGroupOutput: true }
            && select.Projection is [{ Alias: NativeProjectionBinder.SyntheticBareProjectionAlias }])
            return TryBindContainsAsAny(mongoQ, sourceShaper, item);

        if (TryGetBareServerValueProjection(mongoQ, sourceShaper) is { } bareSource)
        {
            // The combined rows are matched by alias, after the combine.
            if (select.IsProjectedSetOpOutput)
                return TryBindContainsAsAny(mongoQ, sourceShaper, item);

            // An ARRAY-typed field is excluded: a {field: value} match also matches element-wise (`Select(r => r.Tags).Contains(null)` would match a Tags
            // array CONTAINING a null), whereas LINQ compares whole arrays.
            if (IsArrayTyped(sourceShaper.Type))
                return false;

            // A value of the first entity of a join is an ordinary field: its scope's root is the document itself.
            var source = bareSource.Expression is MongoOuterFieldExpression root && root.Type == root.Property.ClrType
                ? new MongoFieldExpression(root.Property, root.ElementName)
                : bareSource.Expression;
            // `Select(o => (double)o.Big).Contains(value)`: as in a filter, the field is compared without the cast, so that an index can serve it.
            if (source is MongoConvertExpression { Operand: MongoFieldExpression uncast } cast && MongoExpressionTranslator.IsLongToDouble(uncast.Type.UnwrapNullableType(), cast.Type))
                source = uncast;

            MongoExpression? itemNode;
            // `Select(o => (long)o.Rank).Contains(value)`: the value may not fit the member's type, so it is compared as the wider one.
            if (source is MongoFieldExpression field
                && !(StoredSerialization.HasDefaultKeySerialization(field.Property)
                     && MongoExpressionTranslator.IsWideningNumericConvert(
                         field.Property.ClrType.UnwrapNullableType(), sourceShaper.Type.UnwrapNullableType())))
            {
                if (IsArrayTyped(field.Property.ClrType) || !TryTranslateContainsItem(item, field.Property, out itemNode))
                    return false;
            }
            // `Select(r => r.Name + "!").Contains("b!")`: the value is computed again in the $match, ahead of the $project.
            else if (!MongoExpressionTranslator.IsComputedElement(source, sourceShaper.Type)
                     || ReadsDateTimeOffset(source)
                     || MongoExpressionTranslator.TranslateComputedItem(item, sourceShaper.Type) is not { } computedItem)
            {
                return false;
            }
            else
            {
                itemNode = computedItem;
            }

            if (!TryBindAggregate(mongoQ, MongoAggregateOperator.Any, selector: null, predicate: null, typeof(bool)))
                return false;

            // Committed only after TryBindAggregate succeeded (no mutate-then-decline); appends at the TAIL, so an earlier Take/Skip still runs first.
            var isItem = (source is MongoFieldExpression date ? MongoExpressionTranslator.EqualsStoredInstant(date, item) : null)
                         ?? new MongoBinaryExpression(MongoBinaryOperator.Equal, source, itemNode);
            if (mongoQ.Joins.Count == 0 && mongoQ.GetPendingLookups().Count == 0)
            {
                select.AddPredicateConjunct(isItem);
                return true;
            }

            // After every join, also for a value of the root: a join can leave out the row that has it. And after paging that was moved behind the joins.
            // Without a join there is a $lookup if the value is computed from a related collection (`Select(c => c.Orders.Count)`).
            select.MarkJoinInnerAccessConfirmed();
            select.AddPredicateAfterDeferredPaging(isItem);
            return true;
        }

        if (select.BareJoinEntityLeaf is var (lookup, isInner))
        {
            return TryBindContainsOverJoinedEntity(mongoQ, lookup, isInner, item);
        }

        // Joins.Count == 0 / !HasConfirmedJoinLookup: a whole-entity source reached THROUGH a navigation or join (`Select(e => e.Manager).Contains(emp)`)
        // keeps Route == WholeEntity and the root CLR type (self-referencing navigation) but its elements are the JOINED entities; translating
        // `e == item` against the root would answer "is item any root row?".
        var elementType = sourceShaper.Type;
        if (select.Route != NativeRoute.WholeEntity
            || select.UnwindSources.Count > 0
            || mongoQ.Joins.Count != 0
            || select.HasConfirmedJoinLookup
            || select.HasClientWrappedWholeEntityShaper
            || select.EvaluatesProjectionOnClient
            || !mongoQ.CollectionExpression.EntityType.ClrType.IsAssignableFrom(elementType)
            || !elementType.IsAssignableFrom(item.Type))
        {
            return false;
        }

        var element = Expression.Parameter(elementType, "e");
        var comparand = item.Type == elementType ? item : Expression.Convert(item, elementType);
        var predicate = Expression.Lambda(Expression.Equal(element, comparand), element);
        return TryBindAggregate(mongoQ, MongoAggregateOperator.Any, selector: null, predicate, typeof(bool));
    }

    /// <summary>Binds <c>Contains(item)</c> over rows that are bare values as <c>Any(x =&gt; x == item)</c>.</summary>
    private static bool TryBindContainsAsAny(MongoQueryExpression mongoQ, Expression sourceShaper, Expression item)
    {
        if (IsArrayTyped(sourceShaper.Type) || !sourceShaper.Type.IsAssignableFrom(item.Type))
            return false;

        var row = Expression.Parameter(sourceShaper.Type, "e");
        var value = item.Type == row.Type ? item : Expression.Convert(item, row.Type);
        return TryBindAggregate(
            mongoQ, MongoAggregateOperator.Any, selector: null, Expression.Lambda(Expression.Equal(row, value), row), typeof(bool));
    }

    /// <summary>Binds <c>Select(o =&gt; o.Customer).Contains(item)</c>: whether a row's joined document is <paramref name="item"/>, after the <c>$lookup</c>s.</summary>
    private static bool TryBindContainsOverJoinedEntity(MongoQueryExpression mongoQ, LookupExpression lookup, bool isInner, Expression item)
    {
        var select = mongoQ.Select;
        // Deferred paging is lowered after every PostJoinOps entry, so the match would run ahead of it.
        if (select.PostLookupPagingOps.Count > 0
            || select.Grouping != null
            || select.HasTerminalOperatorOverEntities
            || NativeJoinScopeTranslator.TryGetJoinedScopes(mongoQ) is not { } scopes)
        {
            return false;
        }

        var element = scopes.Single(s => s.Path == (isInner ? lookup.As : null)).Parameter;
        if (!element.Type.IsAssignableFrom(item.Type)
            || !new MongoExpressionTranslator(scopes).TryTranslate(
                Expression.Equal(element, item.Type == element.Type ? item : Expression.Convert(item, element.Type)), out var isItem)
            || !TryBindAggregate(mongoQ, MongoAggregateOperator.Any, selector: null, predicate: null, typeof(bool)))
        {
            return false;
        }

        select.MarkJoinInnerAccessConfirmed();
        select.AddPredicateConjunct(isItem);
        return true;
    }

    // `Select(x => x.Sent.UtcDateTime).Contains(value)`: no time zone applies to the date, and the value would be sent as local time.
    private static bool ReadsDateTimeOffset(MongoExpression source)
        => source.AnyNode(n => n switch
        {
            MongoFieldExpression field => field.Property.ClrType.UnwrapNullableType() == typeof(DateTimeOffset),
            MongoElementRefExpression { ValueProperty: { } property } => property.ClrType.UnwrapNullableType() == typeof(DateTimeOffset),
            MongoDateTimeOffsetLocalExpression => true,
            _ => false
        });

    private static bool IsArrayTyped(Type type)
        => type != typeof(string) && type != typeof(byte[]) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type);

    private static bool TryTranslateContainsItem(
        Expression item, IProperty property, [NotNullWhen(true)] out MongoExpression? node)
    {
        node = NativeQueryParameter.TranslateConstantOrParameter(MongoExpressionTranslator.Unwrap(item), property);
        return node != null;
    }

    /// <summary>
    /// Binds a scalar aggregate terminal (Count/LongCount/Any/All/Sum/Min/Max/Average) to <see cref="MongoSelectDefinition.Cardinality"/>;
    /// <see langword="false"/> for a shape outside the native acceptance set (e.g. a computed selector).
    /// </summary>
    internal static bool TryBindAggregate(
        MongoQueryExpression mongoQ,
        MongoAggregateOperator op,
        LambdaExpression? selector,
        LambdaExpression? predicate,
        Type resultType,
        MongoProjection? bareSourceProjection = null)
    {
        var select = mongoQ.Select;

        // Aggregate directly on a bare GroupBy(key). Checked before the HasTerminalOperator guard, which would always decline it (TranslateGroupBy
        // sets IsGroupBy eagerly); a false return falls through to that guard.
        if (select.PendingGroupKey != null && select.Grouping == null
            && NativeGroupByBinder.TryBindGroupTerminalAggregate(mongoQ, op, predicate, resultType))
        {
            return true;
        }

        // Aggregate directly on a projected Distinct(), checked before the guard for the same reason (TranslateDistinct finalizes eagerly).
        if (select.IsProjectedDistinctOutput && select.Cardinality == null
            && NativeGroupByBinder.TryBindDistinctTerminalAggregate(mongoQ, op, selector, resultType))
        {
            return true;
        }

        // An aggregate after a finalized GroupBy(key).Select(anon) must otherwise decline: Cardinality would flip Route to ScalarAggregate while
        // the lowerer still emits [$group, $project] with no terminal stage (scalar shaper throws KeyNotFoundException). Set-op-only terminal exempt.
        // Carve-out: after a projected Distinct the lowerer emits PostGroupOps then the terminal stage, so Count/LongCount/Any/All are safe, as is a
        // selector-bearing Sum/Min/Max/Average (resolved via DistinctAliasScope). The selector-less form is TryBindDistinctTerminalAggregate's case;
        // requiring a selector keeps the two exclusive.
        var isPostDistinctAggregate = select.IsProjectedDistinctOutput && select.Cardinality == null
            && IsPostGroupAggregateShape(op, selector);

        // Same carve-out after GroupBy(key).Select(aggregate). A GroupBy nested on a projected Distinct is excluded (MongoSelectLowerer handles it via PriorGrouping).
        var isPostGroupBySelectAggregate = select is { IsKeyedGroupOutput: true, IsProjectedSetOpOutput: false } && select.Cardinality == null
            && IsPostGroupAggregateShape(op, selector);

        // `GroupBy(..).Select(g => g.First()).Sum(o => o.Rank)`: the rows are the group's documents, so a selector or predicate reads the entity.
        var isOverGroupedDocuments = isPostGroupBySelectAggregate && select is { GroupsToWholeDocument: true, Projection.Count: 0 };

        // A selector-less aggregate over the single scalar a preceding GroupBy(key).Select(aggregate) projected. The Distinct variant is
        // TryBindDistinctTerminalAggregate.
        var isPostGroupBySelectlessAggregate = select is { IsFlattenedKeyedGroupOutput: true, IsProjectedSetOpOutput: false }
            && select.Cardinality == null && selector == null
            && op is MongoAggregateOperator.Sum or MongoAggregateOperator.Min or MongoAggregateOperator.Max or MongoAggregateOperator.Average
            && select.Projection.Count == 1;

        var isPostGroupTerminalAggregate =
            isPostDistinctAggregate || isPostGroupBySelectAggregate || isPostGroupBySelectlessAggregate;

        // After a set operation over projected operands, the predicate lands in TrailingOps and the terminal stage follows them.
        var isPostSetOpAggregate = select.IsProjectedSetOpOutput;

        // The rows of a SelectMany. A predicate or selector reads their documents (TryRewriteJoined), never the root's as the rows of the query.
        var isUnwoundRowsAggregate = select.IsUnwindTerminalOnly && select.Cardinality == null
            && (predicate ?? selector)?.Parameters[0].Type.IsTransparentIdentifierType() != false;

        // `a.Concat(b).Select(o => o.Rank).Sum()`: the terminal stage reduces what the final $project gives, as it does without a set operation.
        var isPostSetOpProjectionAggregate = select.IsProjectionOfSetOpOutput && predicate == null && selector == null;

        // `GroupBy(..).Select(g => g.First()).Select(o => o.Rank).Sum()`: the same, over the group's documents.
        var isGroupedDocumentProjectionAggregate = select is { GroupsToWholeDocument: true, Cardinality: null } && selector == null
            && op is MongoAggregateOperator.Sum or MongoAggregateOperator.Min or MongoAggregateOperator.Max or MongoAggregateOperator.Average;

        if (select.HasTerminalOperator && !select.IsSetOpTerminalOnly && !isPostGroupTerminalAggregate && !isPostSetOpAggregate
            && !isUnwoundRowsAggregate && !isPostSetOpProjectionAggregate && !isGroupedDocumentProjectionAggregate)
            return false;

        // A predicate after a keyed GroupBy.Select records into ActiveOps, which lower after this grouping's flatten only when
        // IsFinalizedKeyedGroupOutput holds; over a set op it would run on other rows. Predicate-free and selector-only forms are unaffected: the
        // terminal stage follows every op.
        if (isPostGroupBySelectAggregate && (op is MongoAggregateOperator.All || predicate != null)
            && !select.IsFinalizedKeyedGroupOutput && !isOverGroupedDocuments)
            return false;

        // A lambda inside a selector may read the row too: Sum(x => ints.Count(i => i > x.Rank)). After a grouping or set operation the parameter is
        // not the entity.
        var rowParameter = predicate?.Parameters[0]
                           ?? (isOverGroupedDocuments
                               || isPostDistinctAggregate && select.Grouping is { Key: [{ IsValueOfRow: true }] }
                               || !isPostGroupTerminalAggregate && !isPostSetOpAggregate
                                   ? selector?.Parameters[0]
                                   : null);
        var translator = new MongoExpressionTranslator(mongoQ.CollectionExpression.EntityType, rowParameter);

        // Post-group aggregates resolve against the preceding stage's flattened output, never the entity. After a projected Distinct the aliases are its
        // key-part names (DistinctAliasScope); after a keyed GroupBy.Select they are the Select's member names, which may shadow a key-part name with
        // a different value, so only the projection is consulted (ProjectedAliasScope). With neither predicate nor selector the translator is unused.
        if (isPostDistinctAggregate)
            translator.DistinctAliasScope = select.Grouping;
        else if ((isPostGroupBySelectAggregate && !isOverGroupedDocuments || isPostSetOpAggregate) && (predicate ?? selector)?.Parameters[0] is { } aliasParameter)
            translator.ProjectedAliasScope = MongoProjectedAliasScope.For(aliasParameter, select);

        // The rows of a Distinct over the inner entity of a join: the translator above would take their members for the root's.
        NativeJoinScopeTranslator.JoinedBody? joinedEntityRow = null;
        if (NativeJoinScopeGate.IsDistinctOverInnerEntity(mongoQ)
            && (selector ?? predicate) is { } rowLambda
            && !NativeJoinScopeTranslator.TryRewriteDistinctJoinedEntity(mongoQ, rowLambda, out joinedEntityRow))
            return false;

        MongoExpression? operand = null;
        var readsJoinedValue = false;
        var throwsOnAnyNull = false;
        List<LookupExpression> referencedLookups = [];
        List<LookupExpression> referencedStamps = [];
        List<(LookupExpression Lookup, MongoExpressionTranslator.ReferencedUse Use)> referencedUses = [];
        if (op is MongoAggregateOperator.Sum or MongoAggregateOperator.Min
               or MongoAggregateOperator.Max or MongoAggregateOperator.Average)
        {
            if (isPostGroupBySelectlessAggregate)
            {
                var flattened = select.Projection[0];
                var flattenedProperty = flattened.Expression switch
                {
                    MongoElementRefExpression element => element.ValueProperty,
                    MongoArrayItemExpression item => item.Value.Property,
                    _ => null
                };
                var convertsFlattened = false;
                if (flattenedProperty is not null && !StoredSerialization.HasDefaultKeySerialization(flattenedProperty)
                    && !(op is MongoAggregateOperator.Min or MongoAggregateOperator.Max
                         && StoredOrdering.PreservesClrOrderingForAggregateAndSort(flattenedProperty)))
                {
                    if (!StoredOrdering.IsStoredAsOtherNumber(flattenedProperty))
                        return false;

                    convertsFlattened = true;
                }

                operand = new MongoElementRefExpression(
                    flattened.Alias, flattened.Expression.Type, valueProperty: flattenedProperty, throwsOnNull: flattened.ThrowsOnNull,
                    computedTime: MongoDatePartExpression.ComputedTimeOf(flattened.Expression)) { CharForm = MongoExpressionTranslator.CharFormOf(flattened.Expression) };
                if (convertsFlattened)
                    operand = new MongoConvertExpression(operand, flattened.Expression.Type);
            }
            else if (selector is null && bareSourceProjection is { } bareSource)
            {
                // The $group reduces the STORED value, so a value-converted/non-default-represented leaf must decline ($sum ignores a string-stored int, $max
                // compares it lexicographically), as TryTranslateValue does for a selector.
                // A number stored as a string or as another type of number is converted.
                var convertsStoredNumber = MongoExpressionTranslator.IsStoredNumberField(bareSource.Expression);
                // The least and greatest of values that are stored in their order are stored values, read back through the property.
                var reducesStoredValue = !convertsStoredNumber && !isPostSetOpAggregate
                    && op is MongoAggregateOperator.Min or MongoAggregateOperator.Max
                    && bareSource.Expression is MongoFieldExpression { Property: var bareProperty }
                    && StoredOrdering.PreservesClrOrderingForAggregateAndSort(bareProperty)
                    && NativeGroupByBinder.ValuePropertyOf(bareSource.Expression, resultType) is not null;
                // A TimeOfDay is a number of ticks: its least and greatest are those of the values.
                var reducesTimeOfDay = op is MongoAggregateOperator.Min or MongoAggregateOperator.Max
                    && MongoDatePartExpression.IsTimeOfDay(bareSource.Expression);
                if (!convertsStoredNumber && !reducesTimeOfDay && !reducesStoredValue
                    && !MongoExpressionTranslator.AllFieldsDefaultSerialized(bareSource.Expression))
                    return false;

                // The rows of every operand are reduced, so each has to have a value that this aggregate can read.
                if (isPostSetOpAggregate && !MongoProjectedAliasScope.CanReduce(
                        select, bareSource.Alias, resultType, convertsStoredNumber, reducesTimeOfDay,
                        orThrowsOnNull: op is MongoAggregateOperator.Min or MongoAggregateOperator.Max))
                    return false;

                // Selector-less Sum()/Min()/Max()/Average() over a bare scalar Select: reduce its $project output field. Marked from the same lookup the
                // read side uses (incl. projected set-op operands), so the null-behind-non-nullable guard below sees the flag through the reference.
                operand = new MongoElementRefExpression(
                    bareSource.Alias, bareSource.Expression.Type,
                    throwsOnNull: select.FindThrowOnNullProjection(bareSource.Alias, out _) is { ThrowsOnNull: true },
                    computedTime: MongoDatePartExpression.ComputedTimeOf(bareSource.Expression)) { CharForm = MongoExpressionTranslator.CharFormOf(bareSource.Expression) };
                if (convertsStoredNumber)
                    operand = new MongoConvertExpression(operand, bareSource.Expression.Type);
            }
            // TryTranslateValue accepts member access, widening/nullable Converts and numeric arithmetic and rejects anything not value-preserving.
            else if (selector is null)
                return false;
            else if (joinedEntityRow is not null)
            {
                if (!TryTranslateJoinedOperand(joinedEntityRow, op, out operand))
                    return false;

                readsJoinedValue = true;
            }
            // `Max(r => r.Key)` over a TimeOfDay computed by an earlier stage.
            else if (op is MongoAggregateOperator.Min or MongoAggregateOperator.Max
                     && translator.TryTranslateClockTicks(selector.Body) is MongoElementRefExpression { IsTimeOfDay: true } timeOfDay)
            {
                operand = timeOfDay;
            }
            else if (!translator.TryTranslateValue(selector.Body, out operand))
            {
                // A value-converted / represented field TryTranslateValue declines still reduces correctly when its stored value preserves the CLR answer.
                if (translator.TryTranslateStoredAggregateField(selector.Body, op, out var storedField))
                {
                    operand = storedField;
                }
                // `Sum(o => o.Customer.Rank)`. The $group is after every $lookup, so the operand needs no deferring.
                else if (!isPostGroupTerminalAggregate
                         && !isPostSetOpAggregate
                         && !select.HasConfirmedJoinLookup
                         && NativeJoinScopeTranslator.TryRewriteJoined(mongoQ, selector.Parameters[0], selector.Body, out var joinedOperand))
                {
                    readsJoinedValue = joinedOperand.ReadsJoined;
                    if (!TryTranslateJoinedOperand(joinedOperand, op, out operand))
                    {
                        return false;
                    }
                }
                else if (isPostGroupTerminalAggregate || isPostSetOpAggregate
                         || !NativeReferencedCollectionBinder.TryTranslateAggregateOperand(
                             mongoQ, selector.Parameters[0], selector.Body, out operand, out referencedLookups, out referencedStamps, out referencedUses))
                {
                    // Neither a stored field nor an aggregate over a cross-document collection (`c.Orders.Sum(o => o.Id)`): a correlated
                    // method call or another shape the translator has no arm for.
                    return false;
                }
            }

            // The server sorts every text after every number.
            if (op is MongoAggregateOperator.Min or MongoAggregateOperator.Max
                && (selector is null && bareSourceProjection is { } bare ? bare.Expression : operand) is { } reduced
                && (MongoExpressionTranslator.MixesCharForms(reduced)
                    // Nor is the order of the texts that a TimeSpan is stored as that of the values.
                    || StoredOrdering.IsTimeSpanText(reduced)))
                return false;

            // Min/Max reduce the stored value, so an operand whose server ordering differs from the CLR one (a string-stored TimeSpan) declines (NativeAggregateReadBack).
            if (op is MongoAggregateOperator.Min or MongoAggregateOperator.Max
                && NativeAggregateReadBack.FindOperandProperty(select, operand) is { } orderedProperty
                && !NativeAggregateReadBack.HasFaithfulServerOrdering(orderedProperty))
                return false;

            // A non-nullable Min/Max/Average of a Length/IndexOf over a possibly-null string reduces all-null rows to null, read back as 0 where EF throws,
            // as for grouped accumulators; Sum skips null like EF's SUM. An operand reading a flagged upstream alias carries the flag on its element
            // reference (MongoElementRefExpression.ThrowsOnNull), so this one check covers it.
            // A bare leaf under an optional complex property is exempt: the reduction skips the rows whose parent is null or missing, as SQL's
            // aggregates do, and an all-null input reads strictly (NativeAggregateReadBack.ReducesWrappedValue leaves it unwrapped).
            if (op is not MongoAggregateOperator.Sum
                && MongoAggregationExpressionRenderer.ReadsNullAsDefault(resultType, operand)
                && !NativeAggregateReadBack.IsBareLeafUnderOptionalComplexParent(operand))
            {
                // An Average after a set operation over projected values stays refused: Sum divided by Count is there for it (#280).
                // One of a value that a group or an array was reduced to would miss a null that the reduction skipped.
                // A null of a joined value always throws for it: unlike Min and Max it doesn't skip a reference that isn't there.
                if (op is MongoAggregateOperator.Average
                        ? isPostSetOpAggregate || NativeAggregateReadBack.MayHaveSkippedNull(select, operand)
                        : readsJoinedValue
                    || !NativeAggregateReadBack.CanThrowOnAnyNull(select, operand, resultType))
                    return false;

                throwsOnAnyNull = true;
            }
        }

        // Injecting a predicate $match is safe after Take/Skip: it appends to the tail, so Take(n).All(pred) evaluates pred over the first n rows only.
        if (op is MongoAggregateOperator.All)
        {
            // All(pred) = no row fails pred: $match the complement. Built by MongoExpressionNegator over the translated tree (Expression.Not over the
            // LINQ body would yield an unrenderable MongoUnaryExpression), which also lets De Morgan handle and/or.
            if (predicate is null)
                return false;

            // `All(o => o.Customer.Rank > 0)`: the translator negates it, because the negator below takes only what the query dialect can render.
            if (joinedEntityRow is not null)
            {
                if (!joinedEntityRow.Translator.TryTranslate(Expression.Not(joinedEntityRow.Body), out var negatedRow))
                    return false;

                select.MarkJoinInnerAccessConfirmed();
                select.AddPredicateConjunct(negatedRow);
            }
            else if (!select.HasConfirmedJoinLookup
                && !isPostSetOpAggregate
                && NativeJoinScopeTranslator.TryRewriteJoined(mongoQ, predicate.Parameters[0], predicate.Body, out var joinedPredicate))
            {
                // A condition on the root alone is recorded behind the paging, and stays behind it wherever that goes.
                if (joinedPredicate.ReadsJoined && select.HasPaging && !mongoQ.AreAllJoinsRowCountPreserving()
                    || !joinedPredicate.Translator.TryTranslate(Expression.Not(joinedPredicate.Body), out var negatedJoined))
                {
                    return false;
                }

                if (joinedPredicate.ReadsJoined && !isUnwoundRowsAggregate)
                {
                    select.MarkJoinInnerAccessConfirmed();
                }

                select.AddPredicateConjunct(negatedJoined);
            }
            else
            {
                if (!translator.TryTranslate(predicate.Body, out var predicateNode))
                    return false;

                // The query-dialect negator declines a bare-accumulator-alias comparison, so post-group aggregates go to
                // NativeGroupByBinder.TryNegateGroupComparison first. The complement is a $match conjunct, so $expr is legal.
                if (!MongoExpressionNegator.TryNegate(predicateNode, out var negatedNode)
                    && !((isPostGroupTerminalAggregate || isPostSetOpAggregate)
                         && NativeGroupByBinder.TryNegateGroupComparison(predicateNode, out negatedNode))
                    && !MongoExpressionNegator.TryNegateInMatch(predicateNode, out negatedNode))
                    return false; // no exact complement

                select.AddPredicateAfterDeferredPaging(negatedNode);
            }
        }
        else if (predicate != null)
        {
            // Count(pred)/Any(pred) are normally rewritten to Where(pred) + op; handled defensively.
            if (joinedEntityRow is not null || !translator.TryTranslate(predicate.Body, out var predNode))
                return false;

            select.AddPredicateConjunct(predNode);
        }

        // A presence-only aggregate after a join chain has no Select between the joins and the aggregate (nav-expansion adds one only when row shape
        // is needed), so TranslateSelect's confirming arms never run; confirm here. Placed just before success so a later decline can't leave
        // HasConfirmedJoinLookup set on a query that is refused.
        if (!select.HasConfirmedJoinLookup
            && NativeJoinScopeGate.TryAdmitSingleEligibleNativeJoinScope(mongoQ, out _))
        {
            NativeJoinScopeProjectionBinder.ConfirmEntireChain(mongoQ, select.JoinScope!);
        }

        // Staged by the operand's translation and committed only here, past every decline above.
        NativeReferencedCollectionBinder.CommitStaged(mongoQ, referencedLookups, referencedStamps, referencedUses);

        // `Min(o => o.Customer.Rank)` skips an order without a customer, as `Select(o => o.Customer.Rank).Min()` does.
        var skipsUnmatched = false;
        if (readsJoinedValue && op is (MongoAggregateOperator.Min or MongoAggregateOperator.Max))
        {
            var value = NativeJoinScopeProjectionBinder.CreateValueProjection(
                NativeJoinScopeTranslator.TryGetRowScope(mongoQ)!, NativeProjectionBinder.SyntheticBareProjectionAlias, selector!.Body, operand!);
            operand = value.ServerExpression;
            skipsUnmatched = value.ThrowsWhenUnmatched;
        }

        var cardinality = CreateAggregateCardinality(op, operand, resultType, skipsUnmatched, throwsOnAnyNull);

        // Cardinality and Grouping are normally exclusive; post-group aggregates are the exception. Any predicate built above went into PostGroupOps via
        // AddPredicateConjunct.
        if (select.Grouping is { } grouping)
            select.SetGroupedTerminalAggregate(grouping, cardinality);
        else
            select.Cardinality = cardinality;
        return true;
    }

    private static bool TryTranslateJoinedOperand(
        NativeJoinScopeTranslator.JoinedBody joined, MongoAggregateOperator op, [NotNullWhen(true)] out MongoExpression? operand)
    {
        if (joined.TryTranslateValue(out operand))
            return true;

        if (joined.Translator.TryTranslateStoredAggregateField(joined.Body, op, out var field))
        {
            operand = field;
            return true;
        }

        return false;
    }

    // Operators a post-group terminal can run over the grouped output: Count/LongCount/Any/All, or Sum/Min/Max/Average with a selector.
    private static bool IsPostGroupAggregateShape(MongoAggregateOperator op, LambdaExpression? selector)
        => op is MongoAggregateOperator.Count or MongoAggregateOperator.LongCount
               or MongoAggregateOperator.Any or MongoAggregateOperator.All
           || (op is MongoAggregateOperator.Sum or MongoAggregateOperator.Min
               or MongoAggregateOperator.Max or MongoAggregateOperator.Average && selector != null);

    /// <summary>The <see cref="MongoCardinality"/> of a scalar aggregate: empty-input behaviour (<see cref="BuildEmptyBehavior"/>) and, for <c>Any</c>/<c>All</c>, presence-only reading.</summary>
    internal static MongoCardinality CreateAggregateCardinality(
        MongoAggregateOperator op, MongoExpression? operand, Type resultType, bool skipsUnmatched = false, bool throwsOnAnyNull = false)
    {
        BuildEmptyBehavior(op, resultType, out var emptyValue, out var emptyBehavior);

        var presenceOnly = op is MongoAggregateOperator.Any or MongoAggregateOperator.All;
        object? presentValue = op switch
        {
            MongoAggregateOperator.Any => true,
            MongoAggregateOperator.All => false,
            _ => null
        };

        return MongoCardinality.ForAggregate(op, operand, emptyBehavior, emptyValue, resultType, presenceOnly, presentValue, skipsUnmatched,
            throwsOnAnyNull);
    }

    /// <summary>Maps each aggregate's empty-input semantics to the BCL LINQ contract.</summary>
    internal static void BuildEmptyBehavior(
        MongoAggregateOperator op, Type resultType, out object? emptyValue, out MongoEmptyAggregateBehavior behavior)
    {
        emptyValue = null;
        switch (op)
        {
            case MongoAggregateOperator.Count:
                emptyValue = 0;
                behavior = MongoEmptyAggregateBehavior.DefaultValue;
                break;
            case MongoAggregateOperator.LongCount:
                emptyValue = 0L;
                behavior = MongoEmptyAggregateBehavior.DefaultValue;
                break;
            case MongoAggregateOperator.Any:
                emptyValue = false;
                behavior = MongoEmptyAggregateBehavior.DefaultValue;
                break;
            case MongoAggregateOperator.All:
                emptyValue = true;
                behavior = MongoEmptyAggregateBehavior.DefaultValue;
                break;
            case MongoAggregateOperator.Sum:
                // Sum over empty is a typed 0, even for nullable numeric result types.
                emptyValue = TypedZero(resultType);
                behavior = MongoEmptyAggregateBehavior.DefaultValue;
                break;
            case MongoAggregateOperator.Min:
            case MongoAggregateOperator.Max:
            case MongoAggregateOperator.Average:
                // Text can be null too: `Max(o => o.Name)` over no rows is null, as in .NET.
                behavior = resultType.IsNullableType()
                    ? MongoEmptyAggregateBehavior.ReturnNull
                    : MongoEmptyAggregateBehavior.Throw;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(op));
        }
    }

    private static object TypedZero(Type resultType)
    {
        var t = Nullable.GetUnderlyingType(resultType) ?? resultType;
        return Convert.ChangeType(0, t);
    }
}
