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
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Converts the native IR on a <see cref="MongoQueryExpression"/> into typed <see cref="MongoPipelineStage"/>s:
/// <see cref="MongoSelectDefinition.PipelineOps"/> in arrival order, then <c>$lookup</c>/<c>$unwind</c> and any terminal stage.
/// </summary>
/// <remarks>
/// BSON-free; rendering belongs to the renderer/factory. Throws <see cref="NativeTranslationNotSupportedException"/>
/// for an unsupported lookup shape, which refuses the query.
/// </remarks>
internal sealed class MongoSelectLowerer
{
    // Only in test runs.
    private MongoSelectLoweringCheck? _check;

    /// <summary>Lowers the native IR of <paramref name="query"/> into an ordered list of pipeline stages.</summary>
    /// <exception cref="NativeTranslationNotSupportedException">The query contains an unsupported join or lookup shape.</exception>
    public IReadOnlyList<MongoPipelineStage> Lower(MongoQueryExpression query)
    {
        _check = MongoSelectLoweringCheck.IsEnabled ? new MongoSelectLoweringCheck(query) : null;
        var stages = LowerStages(query);
        _check?.EveryPartIsWrittenOnce();
        KeepClientFilteringOnlyWhereNothingDependsOnIt(stages);
        return stages;
    }

    // A required reference whose lookup found nothing is dropped by the cursor, after the whole pipeline ran. That is the same set of rows
    // as dropping it at the lookup only if every stage after it leaves the row count alone and does not read the lookup's output: nothing but
    // further lookups. Otherwise (a Skip/Take after the Include, a Count, a set operation, a projection) the server keeps filtering.
    private static void KeepClientFilteringOnlyWhereNothingDependsOnIt(IReadOnlyList<MongoPipelineStage> stages)
    {
        var filtered = stages.OfType<MongoUnwindStage>().Where(stage => stage.ClientFiltered).ToList();
        if (filtered.Count == 0)
        {
            return;
        }

        var first = stages.ToList().IndexOf(filtered[0]);
        for (var i = first + 1; i < stages.Count; i++)
        {
            if (stages[i] is MongoUnwindStage
                || stages[i] is MongoLookupStage next && !filtered.Any(stage => next.Lookup.ReadsOutputOf(stage.Lookup)))
            {
                continue;
            }

            foreach (var stage in filtered)
            {
                stage.ClientFiltered = false;
            }

            return;
        }
    }

    private IReadOnlyList<MongoPipelineStage> LowerStages(MongoQueryExpression query)
    {
        var select = query.Select;
        var stages = new List<MongoPipelineStage>();
        var sortFields = new SyntheticSortFieldAllocator(ReservedElementNames(query));

        AppendVectorSearchStages(select, stages);

        if (select.FirstOperand is { } firstOperand)
        {
            _check?.Wrote(select, nameof(select.FirstOperand));
            AppendEntityOperandStages(firstOperand, stages, sortFields);
        }

        AppendSelectOpStages(select.PipelineOps, stages, sortFields);

        // Lookups follow filter/sort/page ops and precede $project so a projected collection-nav Count's _lookup_<Nav> exists for $size.
        // Those of a query over a set operation have another place, in AppendSetOperationStages.
        if (select.SetOperation == null)
        {
            AppendLookupAndPostJoinStages(query, stages, sortFields);
        }

        if (select.SetOperation is { } setOp)
        {
            AppendSetOperationStages(query, setOp, stages, sortFields);
        }

        // Those of a set operation over projected operands are the first operand's, and have run ahead of the combine.
        if (select.UnwindSources.Count > 0 && select.SetOperation is not { OperandsProjected: true })
        {
            AppendUnwindStages(query, stages, sortFields);
        }

        // A grouping of groups: the earlier one runs first, with all that follows its $group. Of a set operation over projected operands it is
        // source1's own, already emitted ahead of the combine.
        if (select.PriorStage is { } priorStage && select.SetOperation is not { OperandsProjected: true })
        {
            _check?.Wrote(select, nameof(select.PriorStage));
            AppendGroupingStages(priorStage, stages, sortFields);
        }

        // Keyed $group terminal plus a flattening $project lifting _id sub-keys and accumulators to the aliases the shaper reads.
        // Pre-group PipelineOps are fine ahead of it (see MongoSelectDefinition.HasOrdering).
        // Skipped for source1's own grouping of a set operation over projected operands, which is already emitted. A GroupBy of the combined
        // rows is emitted here, after TrailingOps.
        if (select.Grouping != null && (select.SetOperation is not { OperandsProjected: true } || select.GroupsSetOperation))
        {
            AppendGroupingStages(select, stages, sortFields);
        }

        // Terminal $project, after ops and lookups. Not re-emitted when a projected-operand set op or the
        // Grouping block above already emitted it.
        if ((select.Grouping == null || select.GroupsToWholeDocument)
            && select.Projection.Count > 0 && !(select.SetOperation?.OperandsProjected ?? false))
        {
            var beforeProjection = stages.Count;
            stages.Add(new MongoProjectStage(select.Projection));
            _check?.Wrote(select, stages, beforeProjection, nameof(select.Projection));
        }

        AppendCardinalityStages(select, stages);

        return stages;
    }

    // $vectorSearch must be the first stage (server error Location40602 otherwise), so it has a dedicated
    // slot rather than living in PipelineOps. The score $addFields follows it.
    private void AppendVectorSearchStages(MongoSelectDefinition select, List<MongoPipelineStage> stages)
    {
        if (select.VectorSearch is { } vectorSearch)
        {
            var from = stages.Count;
            stages.Add(new MongoVectorSearchStage(vectorSearch));
            stages.Add(new MongoVectorSearchScoreStage());
            _check?.Wrote(select, stages, from, nameof(select.VectorSearch));
        }
    }

    // Source1's pre-combine stages (projected operands only), the set-op chain, the ops composed after it, and the lookups for the combined entities.
    // Control falls through to the Projection/Grouping/Cardinality blocks of Lower.
    private void AppendSetOperationStages(
        MongoQueryExpression query,
        MongoSetOperation setOp,
        List<MongoPipelineStage> stages,
        SyntheticSortFieldAllocator sortFields)
    {
        var select = query.Select;

        // Projected operands: each operand's own $group (projected Distinct only) and $project run before the combine so
        // dedup/Intersect/Except compare projected values. A trailing projection over the combined result has OperandsProjected false.
        if (setOp.OperandsProjected)
        {
            // source1's pre-combine lookup must precede its $project and not apply to the other operand's rows, so it's emitted here.
            // What reads a joined document or a looked up collection, and paging deferred past a join, run here too;
            // dropping them would silently return source1's unfiltered rows.
            AppendLookupAndPostJoinStages(query, stages, sortFields);
            AppendUnwindStages(query, stages, sortFields);

            // source1's own $group/$project. Ops composed on source1's projected Distinct/GroupBy output
            // before the set op (Distinct().Where(..).Union(..)) belong to source1, ahead of the combine.
            // A GroupBy composed after this set op moved them to the prior stage: Grouping and Projection are then that GroupBy's and are
            // emitted by the Grouping block of Lower.
            _check?.Wrote(select, nameof(select.PriorStage));
            AppendProjectedOperandStages(select.PriorStage ?? select, stages, sortFields);
        }

        var rows = EqualityKeys.RowsOf(select.PriorStage ?? select);
        AppendSetOpChainStages(select, (select.PriorStage ?? select).Projection, stages, sortFields, rows);

        // Post-set-op ops act on the combined result.
        AppendSelectOpStages(select.TrailingOps, stages, sortFields, setOp.OperandsProjected ? rows : null);

        // The joins of this query are onto the combined entities, so they follow the combine, which compares whole documents. Lookups of an operand
        // are its own (AppendEntityOperandStages).
        if (!setOp.OperandsProjected)
        {
            AppendLookupAndPostJoinStages(query, stages, sortFields);
        }
    }

    // An operand of whole entities: everything that decides which documents it gives, and then those documents alone, since the combine compares whole
    // ones. What was joined to filter or sort them goes. A nested set operation is an operand like any other.
    private void AppendEntityOperandStages(
        MongoQueryExpression operand, List<MongoPipelineStage> stages, SyntheticSortFieldAllocator sortFields)
    {
        var select = operand.Select;
        if (select.FirstOperand is { } firstOperand)
        {
            _check?.Wrote(select, nameof(select.FirstOperand));
            AppendEntityOperandStages(firstOperand, stages, sortFields);
        }

        AppendSelectOpStages(select.PipelineOps, stages, sortFields);
        AppendSetOpChainStages(select, firstOperand: [], stages, sortFields);
        AppendSelectOpStages(select.TrailingOps, stages, sortFields);
        AppendLookupAndPostJoinStages(operand, stages, sortFields);

        // A lookup inside a joined document (`_lookup_Owner._lookup_Region`) goes with it.
        var joined = operand.Lookups.Select(lookup => lookup.As.Split('.')[0]).Distinct().ToList();
        if (joined.Count > 0)
        {
            stages.Add(new MongoUnsetStage(joined));
        }
    }

    // A SelectMany, if there is one: each unwind where it was written, among the operators over the unwound rows. The caller appends what shapes the
    // result. For the operand of a MongoConcatOp, `wholeElementPath` is the element that the result is, and `keptArrays` the arrays that are read after it:
    // its rows need the element's position and the copies too.
    private void AppendUnwindStages(
        MongoQueryExpression query, List<MongoPipelineStage> stages, SyntheticSortFieldAllocator sortFields, string? wholeElementPath = null,
        IEnumerable<string>? keptArrays = null)
    {
        wholeElementPath ??= query.Select.WholeElementSource?.InnerScopePath;
        var kept = query.Select.UnwindSources.Where(s => s.KeepsArray).Select(s => s.InnerScopePath).Concat(keptArrays ?? []).ToHashSet();
        var ops = new List<MongoSelectOp>();
        foreach (var op in query.Select.UnwindOps)
        {
            if (op is MongoConcatOp { Operand: var operand })
            {
                _check?.Wrote(op);
                AppendSelectOpStages(ops, stages, sortFields);
                ops.Clear();

                var operandStages = new List<MongoPipelineStage>();
                AppendSelectOpStages(operand.Select.PipelineOps, operandStages, sortFields);
                AppendUnwindStages(operand, operandStages, sortFields, wholeElementPath, kept);
                stages.Add(new MongoUnionWithStage(operandStages, operand.CollectionExpression.CollectionName, dedup: false));
                continue;
            }

            if (op is not MongoUnwindOp { Source: var source })
            {
                ops.Add(op);
                continue;
            }

            _check?.Wrote(op);
            AppendSelectOpStages(ops, stages, sortFields);
            ops.Clear();

            if (source.Kind == MongoUnwindSourceKind.Owned)
            {
                if (kept.Contains(source.InnerScopePath))
                {
                    stages.Add(new MongoAddFieldsStage(
                    [
                        new MongoProjection(
                            MongoUnwindSource.KeptArraysField + "." + source.InnerScopePath,
                            new MongoElementRefExpression(source.InnerScopePath, typeof(object)))
                    ]));
                }

                stages.Add(new MongoUnwindFieldStage(
                    source.InnerScopePath,
                    includeArrayIndex: source.InnerScopePath == wholeElementPath ? MongoReplaceRootStage.OrdinalField : null));
            }
            else
            {
                AppendLookupStages(query, stages, lookup => lookup.As == source.InnerScopePath);
            }

            // Inner-element filter (o.Refs.Where(pred)); the binder already scope-prefixed its paths.
            if (source.Filter is { } filter)
                stages.Add(new MongoMatchStage(filter));
        }

        AppendSelectOpStages(ops, stages, sortFields);

        if (query.Select.WholeElementSource is { } whole)
        {
            var from = stages.Count;
            // Promote the unwound element to root. Owned elements also merge the owner key and array ordinal as sentinel fields
            // so their shadow key materializes non-null.
            stages.Add(new MongoReplaceRootStage(
                whole.InnerScopePath,
                mergeOwnerKeySentinels: whole.Kind == MongoUnwindSourceKind.Owned));
            _check?.Wrote(whole, stages, from);
        }
    }

    private static void AddGroupStage(MongoGrouping grouping, List<MongoPipelineStage> stages)
    {
        stages.Add(new MongoGroupStage(grouping));
        if (grouping.Key.Any(part => EqualityKeys.IsComparedByKey(part)))
        {
            stages.Add(new MongoGroupKeyValuesStage(grouping));
        }
    }

    // The keyed $group, the operators on its groups, the flatten $project and the operators on the rows that gives.
    private void AppendGroupingStages(
        MongoSelectDefinition select,
        List<MongoPipelineStage> stages,
        SyntheticSortFieldAllocator sortFields)
    {
        // An ordered g.First(): $first takes the first document in arrival order, so the group's documents are sorted ahead of the $group.
        if (select.GroupFirstSort is { } groupFirstSort)
        {
            var beforeSort = stages.Count;
            AppendSortStages(groupFirstSort, stages, sortFields);
            _check?.Wrote(select, stages, beforeSort, nameof(select.GroupFirstSort));
        }

        var beforeGroup = stages.Count;
        AddGroupStage(select.Grouping!, stages);
        _check?.Wrote(select, stages, beforeGroup, nameof(select.Grouping));

        // Before the flatten $project, which may drop an aggregate that the Select doesn't project. $limit: 0 is normalized later
        // by MongoPipelineFactory.NormalizePagingStages.
        AppendSelectOpStages(select.GroupOps, stages, sortFields);

        if (select.GroupsToWholeDocument)
        {
            // GroupBy(key).Select(g => g.First()): the group's whole first document is the row, so the plain entity shaper reads it.
            var beforeDocument = stages.Count;
            stages.Add(new MongoReplaceRootStage(NativeProjectionBinder.SyntheticBareProjectionAlias, mergeOwnerKeySentinels: false));
            _check?.Wrote(select, stages, beforeDocument, nameof(select.GroupsToWholeDocument));
        }
        else if (select.Projection.Count > 0)
        {
            var beforeProjection = stages.Count;
            stages.Add(new MongoProjectStage(select.Projection));
            _check?.Wrote(select, stages, beforeProjection, nameof(select.Projection));
        }

        AppendSelectOpStages(select.PostGroupOps, stages, sortFields, select.Projection);
    }

    // The terminal scalar aggregate (Count/Sum/Min/Max/Average/Any/All) and the unordered Last()/LastOrDefault() collapse.
    private void AppendCardinalityStages(MongoSelectDefinition select, List<MongoPipelineStage> stages)
    {
        // Also for a reducer that needs no stage of its own.
        _check?.Wrote(select, nameof(select.Cardinality));
        var cardinality = select.Cardinality;
        if (cardinality?.Aggregate is { } aggregate)
        {
            stages.Add(aggregate switch
            {
                MongoAggregateOperator.Count or MongoAggregateOperator.LongCount
                    => new MongoCountStage(BsonValueSerializer.ScalarField),
                MongoAggregateOperator.Sum
                    => new MongoGroupAccumulatorStage(
                        "$sum", ExactDecimal.Ensure(cardinality.Selector!, cardinality.ResultType), BsonValueSerializer.ScalarField),
                MongoAggregateOperator.Min
                    => new MongoGroupAccumulatorStage("$min", NativeAggregateReadBack.ReductionOperand(select, cardinality),
                        BsonValueSerializer.ScalarField, NativeAggregateReadBack.ReducesWrappedValue(cardinality),
                        NativeAggregateReadBack.SkipsUnmatched(select, cardinality)),
                MongoAggregateOperator.Max
                    => new MongoGroupAccumulatorStage("$max", NativeAggregateReadBack.ReductionOperand(select, cardinality),
                        BsonValueSerializer.ScalarField, NativeAggregateReadBack.ReducesWrappedValue(cardinality),
                        NativeAggregateReadBack.SkipsUnmatched(select, cardinality)),
                MongoAggregateOperator.Average
                    => new MongoGroupAccumulatorStage(
                        "$avg", ExactDecimal.Ensure(cardinality.Selector!, cardinality.ResultType), BsonValueSerializer.ScalarField,
                        nullRowField: NativeAggregateReadBack.FlagsNullRow(cardinality) ? NativeAggregateReadBack.NullRowField : null),
                MongoAggregateOperator.Any or MongoAggregateOperator.All
                    => new MongoLimitStage(new MongoConstantExpression(1, forSerialization: null)),
                _ => throw new NativeTranslationNotSupportedException(
                    $"Unsupported aggregate operator '{aggregate}'.")
            });

            // Only whether a row survived is read, so a placeholder is sent back rather than the whole row.
            if (cardinality.PresenceOnly)
            {
                stages.Add(new MongoProjectStage(
                [
                    new MongoProjection(
                        NativeProjectionBinder.SyntheticBareProjectionAlias, new MongoConstantExpression(null, forSerialization: null))
                ]));
            }
        }

        // Last()/LastOrDefault() with no prior sort: a $group collapses the whole input to its last document,
        // so it must follow $lookup/$project for Included/projected fields to be captured.
        if (cardinality?.Reducer is not null && cardinality.UnorderedLastRow)
        {
            stages.Add(new MongoLastRowStage());
            stages.Add(new MongoReplaceRootStage("_last", mergeOwnerKeySentinels: false));
        }
    }

    // The lookups, then ops that must run after them: a reference-Include null check confirmed from a bare Where
    // (PostJoinOps), then paging deferred past a join whose $unwind may change row count (PostLookupPagingOps). Lookups that
    // those ops don't need follow the paging.
    private void AppendLookupAndPostJoinStages(
        MongoQueryExpression query,
        List<MongoPipelineStage> stages,
        SyntheticSortFieldAllocator sortFields)
    {
        var placed = query.Select.PostJoinOps.OfType<MongoJoinOp>().Select(op => op.Join.Lookup!.As).ToHashSet(StringComparer.Ordinal);
        // Emitted by AppendUnwindStages, each in its place.
        var unwound = query.Select.UnwindSources.Where(s => s.Lookup is not null).Select(s => s.InnerScopePath).ToHashSet(StringComparer.Ordinal);
        var deferred = LookupsToRunAfterPaging(query);
        deferred.UnionWith(query.Lookups.Where(lookup => WouldMakeDocumentThatIsRead(query, lookup)));
        if (placed.Count > 0)
        {
            // An Include of a placed join's entity reads the document that join adds.
            deferred.UnionWith(query.Lookups.Where(
                lookup => !placed.Contains(lookup.As) && placed.Any(alias => MayRead(lookup, alias))));
        }

        AppendLookupStages(query, stages, lookup => !deferred.Contains(lookup) && !placed.Contains(lookup.As) && !unwound.Contains(lookup.As));

        var ops = new List<MongoSelectOp>();
        foreach (var op in query.Select.PostJoinOps)
        {
            if (op is MongoJoinOp placedJoin)
            {
                _check?.Wrote(op);
                AppendSelectOpStages(ops, stages, sortFields);
                ops.Clear();
                AppendLookupStages(query, stages, lookup => lookup.As == placedJoin.Join.Lookup!.As);
            }
            else
            {
                ops.Add(op);
            }
        }

        AppendSelectOpStages(ops, stages, sortFields);
        AppendSelectOpStages(query.Select.PostLookupPagingOps, stages, sortFields);

        if (deferred.Count > 0)
        {
            AppendLookupStages(query, stages, deferred.Contains);
        }
    }

    // The array lookups (a collection Include) and the left-outer lookups by `_id` (an optional reference) that can wait until the ops held back
    // for some other join have paged the rows, so they run for the rows returned and not for every row paged over. Such a lookup leaves the row
    // count and every other field alone, so it commutes with $match/$sort/$skip/$limit that don't read its output. The server doesn't make this move itself. Not a Distinct:
    // it compares whole documents, array included. Without paging there is nothing to gain and the lookups keep their place.
    private static HashSet<LookupExpression> LookupsToRunAfterPaging(MongoQueryExpression query)
    {
        var deferred = new HashSet<LookupExpression>();
        List<MongoSelectOp> ops = [.. query.Select.PostJoinOps, .. query.Select.PostLookupPagingOps];
        if (!ops.Exists(op => op is MongoSkipOp or MongoLimitOp) || ops.Exists(op => op is MongoDistinctOp))
        {
            return deferred;
        }

        var lookups = query.Lookups;
        foreach (var lookup in lookups)
        {
            // An alias inside another lookup's document changes that document, which an op may null-check.
            if ((IsArrayLookup(lookup)
                    || lookup is { IsReference: true, HasPipeline: false, PreserveNullAndEmptyArrays: true, MatchesAtMostOneDocument: true })
                && !lookup.As.Contains('.')
                && !ops.Exists(op => MayRead(op, lookup.As))
                && !lookups.Any(other => other != lookup && MayRead(other, lookup.As)))
            {
                deferred.Add(lookup);
            }
        }

        return deferred;
    }

    // The collection of a joined entity goes in that entity's document (`_lookup_Home._lookup_Shops`), and `$lookup` makes the document in a row
    // that doesn't have it. A filter or sort that reads the document has to come first, or it finds an entity that isn't there.
    private static bool WouldMakeDocumentThatIsRead(MongoQueryExpression query, LookupExpression lookup)
    {
        if (!IsArrayLookup(lookup) || lookup.As.LastIndexOf('.') is not (> 0 and var end))
        {
            return false;
        }

        var document = lookup.As[..end];
        List<MongoSelectOp> ops = [.. query.Select.PostJoinOps, .. query.Select.PostLookupPagingOps];
        return !ops.Exists(op => op is MongoDistinctOp || MayRead(op, lookup.As))
               && ops.Exists(op => op is not MongoJoinOp && MayRead(op, document));
    }

    /// <summary>
    /// Whether a stage is certain to read the field that a lookup fills. <see langword="false"/> if it can't be told.
    /// </summary>
    internal static bool CertainlyReads(MongoPipelineStage stage, string alias)
        => stage switch
        {
            MongoMatchStage match => MayRead(match.Predicate, alias, ifUnknown: false),
            MongoSortStage sort => sort.Orderings.Any(ordering => MayRead(ordering.KeySelector, alias, ifUnknown: false)),
            MongoAddFieldsStage added => added.Fields.Any(field => MayRead(field.Expression, alias, ifUnknown: false)),
            MongoLookupStage other => MayRead(other.Lookup, alias),
            _ => false
        };

    private static bool MayRead(LookupExpression lookup, string alias)
        => IsAtOrUnder(lookup.As, alias)
           || IsAtOrUnder(lookup.LocalField, alias)
           || lookup.CompositeKey?.Any(key => IsAtOrUnder(key.LocalField, alias)) == true
           || lookup.OuterConditions.Any(condition => IsAtOrUnder(condition.LocalField, alias));

    private static bool MayRead(MongoSelectOp op, string alias)
        => op switch
        {
            MongoMatchOp match => MayRead(match.Predicate, alias),
            MongoSortOp sort => sort.Orderings.Any(ordering => MayRead(ordering.KeySelector, alias)),
            MongoSkipOp or MongoLimitOp => false,
            _ => true
        };

    // Whether an expression may read the root field a lookup fills. Any node without an arm counts as reading it: that only
    // keeps the lookup where it was, while a wrong "no" would sort or filter on an array that isn't there yet.
    private static bool MayRead(MongoExpression expression, string alias, bool ifUnknown = true)
        => expression switch
        {
            MongoConstantExpression or MongoParameterExpression => false,
            MongoFieldExpression field => IsAtOrUnder(field.ElementName, alias),
            MongoOuterFieldExpression field => IsAtOrUnder(field.ElementName, alias),
            MongoElementRefExpression element => element.Path.StartsWith('$') ? ifUnknown : IsAtOrUnder(element.Path, alias),
            MongoElementNullCheckExpression check => IsAtOrUnder(check.Path, alias),
            MongoLookupNullCheckExpression check => IsAtOrUnder(check.LookupAlias, alias),
            MongoSizeExpression size => IsAtOrUnder(size.FieldName, alias),
            // These read nothing but what their operands do.
            MongoUnaryExpression or MongoConvertExpression or MongoValueTextExpression or MongoBinaryExpression or MongoIndexHintExpression or MongoCoalesceExpression or MongoConditionalExpression
                or MongoInExpression or MongoValueListExpression or MongoRegexExpression or MongoStringCompareExpression
                => expression.Children.Any(child => MayRead(child, alias, ifUnknown)),
            _ => ifUnknown
        };

    private static bool IsAtOrUnder(string path, string alias)
        => path == alias || path.StartsWith(alias + ".", StringComparison.Ordinal);

    // A projected set-op operand's pre-combine stages (source1 or a link's operand), which follow its joins: its own $group with the ops on
    // the groups, its $project, then the ops composed on that output.
    // Fields are written in the order of firstOperand, the projection that the combined rows are read by: the server compares documents with the order
    // of their fields.
    private void AppendProjectedOperandStages(
        MongoSelectDefinition operand,
        List<MongoPipelineStage> stages,
        SyntheticSortFieldAllocator sortFields,
        IReadOnlyList<MongoProjection>? firstOperand = null)
    {
        IReadOnlyList<string> presentDocuments = [.. operand.PresentUnwoundDocuments];
        if (operand.Grouping is { } grouping)
        {
            var beforeGroup = stages.Count;
            AddGroupStage(WithNullsInKeyObjects(grouping, presentDocuments), stages);
            _check?.Wrote(operand, stages, beforeGroup, nameof(operand.Grouping));
            AppendSelectOpStages(operand.GroupOps, stages, sortFields);
        }

        var beforeProjection = stages.Count;
        stages.Add(new MongoProjectStage(
            [.. InOrderOf(firstOperand, operand.EmittedProjection).Select(p => WithNullUnderMissingParent(operand, p, presentDocuments))],
            missingAsNull: true, presentDocuments));
        _check?.Wrote(operand, stages, beforeProjection, nameof(operand.Projection));
        AppendSelectOpStages(operand.PostGroupOps, stages, sortFields, operand.EmittedProjection);
    }

    private static IEnumerable<MongoProjection> InOrderOf(IReadOnlyList<MongoProjection>? firstOperand, IReadOnlyList<MongoProjection> projections)
    {
        return firstOperand is null
            ? projections
            : projections
                .Select(p => (Projection: p, Index: firstOperand.ToList().FindIndex(first => first.Alias == p.Alias)))
                .OrderBy(p => p.Index)
                .Select(p => p.Index < 0
                    ? p.Projection
                    : p.Projection with { Expression = MembersInOrderOf(firstOperand[p.Index].Expression, p.Projection.Expression) });

        // Only a construction can have its members in another order than one of the same type (NewObjectsHaveOneMemberOrder).
        static MongoExpression MembersInOrderOf(MongoExpression first, MongoExpression value)
            => first is MongoDocumentConstructionExpression { Members: var firstMembers }
               && value is MongoDocumentConstructionExpression { Members: var members } made
                ? new MongoDocumentConstructionExpression(
                    made.OriginalExpression,
                    [
                        .. members
                            .Select(m => (Member: m, Index: firstMembers.ToList().FindIndex(f => f.MemberName == m.MemberName)))
                            .OrderBy(m => m.Index)
                            .Select(m => m.Index < 0 ? m.Member : (m.Member.MemberName, MembersInOrderOf(firstMembers[m.Index].Value, m.Member.Value)))
                    ],
                    made.ValuesOfNullable)
                : value;
    }

    // The `$group` of a Distinct leaves out a part of the key that is missing, and tells a missing required member from a null one
    // (MongoGroupingKeyPart.MarksMissing). Under a parent it is missing whenever the parent isn't there, a joined document or an owned object, and other
    // operands have null for that (ComparedMissingAsNull). The read from `_id` doesn't show what the part was, so its type is made nullable, which says the same.
    private static MongoProjection WithNullUnderMissingParent(
        MongoSelectDefinition operand, MongoProjection projection, IReadOnlyList<string> presentDocuments)
        => operand is { IsDistinct: true, Grouping: { } grouping }
           && projection.Expression switch
               {
                   // One of a nullable type is read as null already.
                   MongoElementRefExpression element when !element.Type.IsNullableType() => element,
                   // With the marker, a required string or array is left out as well.
                   MongoConditionalExpression { IfFalse: MongoElementRefExpression element } => element,
                   _ => null
               } is { } key
           && grouping.Key.FirstOrDefault(k => k.Name != null && key.Path == "_id." + k.Name) is { FieldRef: var value }
           && MongoAggregationExpressionRenderer.IsUnderParent(value, presentDocuments)
            ? projection with { Expression = new MongoElementRefExpression(key.Path, key.Type.MakeNullable()), RenderedAs = null }
            : projection;

    // The same for the members of an object that the key holds. They are compared inside of it, so they have to be null there already. One that C# reads as a
    // non-nullable type stays missing, as in ComparedMissingAsNull. Only fields get here: an object with a computed member is refused before.
    private static MongoGrouping WithNullsInKeyObjects(MongoGrouping grouping, IReadOnlyList<string> presentDocuments)
    {
        return grouping.Key.Any(part => part.FieldRef is MongoDocumentConstructionExpression)
            ? new MongoGrouping([.. grouping.Key.Select(part => part with { FieldRef = WithNulls(part.FieldRef) })], grouping.Accumulators)
            {
                HasConstructedRows = grouping.HasConstructedRows
            }
            : grouping;

        MongoExpression WithNulls(MongoExpression value)
            => value is MongoDocumentConstructionExpression made
                ? new MongoDocumentConstructionExpression(
                    made.OriginalExpression, [.. made.Members.Select(m => (m.MemberName, Member(made, m.MemberName, m.Value)))], made.ValuesOfNullable)
                {
                    MembersOfOptionalReference = made.MembersOfOptionalReference
                }
                : value;

        MongoExpression Member(MongoDocumentConstructionExpression made, string name, MongoExpression value)
            => value switch
            {
                MongoDocumentConstructionExpression => WithNulls(value),
                MongoFieldExpression { NullSafe: false } field
                    when made.TypeOfMember(name).IsNullableType() && MongoAggregationExpressionRenderer.IsUnderParent(field, presentDocuments)
                    => new MongoFieldExpression(field.Property, field.ElementName, nullSafe: true),
                _ => value
            };
    }

    // One stage per set-op link, in LINQ source order (a left-nested chain has several). Each Union dedups
    // right after its own $unionWith: Concat(Union(A,B),C) must dedup A,B before C joins, and hoisting the
    // dedup to the end would silently drop rows. Mutually recursive with AppendSetOpOperandStages, which
    // nests a right-nested operand's $unionWith inside the outer one's pipeline.
    private void AppendSetOpChainStages(
        MongoSelectDefinition select,
        IReadOnlyList<MongoProjection> firstOperand,
        List<MongoPipelineStage> stages,
        SyntheticSortFieldAllocator sortFields,
        IReadOnlyList<MongoProjection>? combinedRows = null)
    {
        foreach (var link in select.SetOperations)
        {
            _check?.Wrote(link);
            var rows = link.OperandsProjected ? combinedRows ?? firstOperand : null;
            var rowValues = rows is null ? null : EqualityKeys.RowValues(rows);

            // Ops recorded between the previous link and this one act on the result combined so far.
            AppendSelectOpStages(link.PrecedingOps, stages, sortFields, rows);

            var operandStages = AppendSetOpOperandStages(link, firstOperand, combinedRows ?? firstOperand, sortFields);

            if (link.Kind is MongoSetOperationKind.Intersect or MongoSetOperationKind.Except)
            {
                stages.Add(new MongoSetDifferenceStage(link.Kind, operandStages, link.OperandCollectionName, rowValues));
            }
            else
            {
                stages.Add(new MongoUnionWithStage(
                    operandStages, link.OperandCollectionName, dedup: link.Kind == MongoSetOperationKind.Union, rowValues));
            }
        }
    }

    // The operand's sub-pipeline: its ops, its joins or its SelectMany, and its pre-combine $group/$project (projected operand), then its own set-op chain
    // (right-nested operand, A.Concat(B.Union(C))) and what follows that.
    private List<MongoPipelineStage> AppendSetOpOperandStages(
        MongoSetOperation link,
        IReadOnlyList<MongoProjection> firstOperand,
        IReadOnlyList<MongoProjection> combinedRows,
        SyntheticSortFieldAllocator sortFields)
    {
        var operandStages = new List<MongoPipelineStage>();
        if (link is { OperandsProjected: false, OperandQuery: { } entities })
        {
            AppendEntityOperandStages(entities, operandStages, sortFields);
            return operandStages;
        }

        // A projection of the entities that another set operation combined.
        if (link.OperandSelect.FirstOperand is { } combined)
        {
            _check?.Wrote(link.OperandSelect, nameof(link.OperandSelect.FirstOperand));
            AppendEntityOperandStages(combined, operandStages, sortFields);
        }

        AppendSelectOpStages(link.OperandSelect.PipelineOps, operandStages, sortFields);

        if (link.OperandsProjected)
        {
            if (link.OperandQuery is { } operandQuery)
            {
                AppendLookupAndPostJoinStages(operandQuery, operandStages, sortFields);
                AppendUnwindStages(operandQuery, operandStages, sortFields);
            }

            AppendProjectedOperandStages(link.OperandSelect, operandStages, sortFields, firstOperand);
        }

        // A single member has the name that this operand gives it until the end.
        var rows = !link.OperandsProjected ? null
            : link.RenamedFrom is var (own, first) ? [.. combinedRows.Where(p => p.Alias == first).Select(p => p with { Alias = own })]
            : combinedRows;
        AppendSetOpChainStages(link.OperandSelect, firstOperand, operandStages, sortFields, rows);
        AppendSelectOpStages(link.OperandSelect.TrailingOps, operandStages, sortFields, rows);

        if (link.RenamedFrom is var (from, to))
        {
            operandStages.Add(new MongoProjectStage([new MongoProjection(to, new MongoElementRefExpression(from, typeof(object)))]));
        }

        return operandStages;
    }

    // rows: the projection that gave the rows, if one did.
    private void AppendSelectOpStages(
        IReadOnlyList<MongoSelectOp> ops,
        List<MongoPipelineStage> stages,
        SyntheticSortFieldAllocator sortFields,
        IReadOnlyList<MongoProjection>? rows = null)
    {
        foreach (var op in ops)
        {
            var from = stages.Count;
            AppendSelectOpStages(op, stages, sortFields, rows);
            _check?.Wrote(op, stages, from);
        }
    }

    private static void AppendSelectOpStages(
        MongoSelectOp op,
        List<MongoPipelineStage> stages,
        SyntheticSortFieldAllocator sortFields,
        IReadOnlyList<MongoProjection>? rows)
    {
        if (op is MongoSortOp sortOp)
        {
            AppendSortStages(sortOp, stages, sortFields);
            return;
        }

        // Whole-entity Distinct: $group{_id:"$$ROOT"} dedup, then $replaceRoot from "$_id". Over a bare join leaf,
        // first narrow the flattened join document to the selected entity (see MongoDistinctOp). A left join's
        // unmatched inner rows all narrow to {} and so dedup to a single null entity.
        if (op is MongoDistinctOp distinctOp)
        {
            if (distinctOp.KeepOnlyField is { } keepOnly)
            {
                stages.Add(new MongoProjectStage(
                    [new MongoProjection(keepOnly, new MongoElementRefExpression(keepOnly, typeof(object)))]));
            }

            if (distinctOp.ExcludeFields is { } exclude)
            {
                stages.Add(new MongoUnsetStage(exclude));
            }

            var by = distinctOp.By ?? (rows is null ? null : EqualityKeys.RowValues(rows));
            stages.Add(new MongoGroupByRootStage(by));
            stages.Add(
                new MongoReplaceRootStage(by is null ? "_id" : MongoGroupByRootStage.FirstField, mergeOwnerKeySentinels: false));
            return;
        }

        stages.Add(op switch
        {
            MongoMatchOp m => new MongoMatchStage(m.Predicate),
            MongoSkipOp k => new MongoSkipStage(k.Count, k.NegativeIsEmpty),
            MongoLimitOp l => new MongoLimitStage(l.Count),
            _ => throw new NativeTranslationNotSupportedException(
                $"Unknown select op '{op.GetType().Name}'.")
        });
    }

    /// <summary>
    /// Emits one <see cref="MongoSortOp"/>. Field-path keys are emitted as-is; computed keys go into synthetic fields via a
    /// preceding <c>$set</c> and a following <c>$unset</c>, since <c>$sort</c> accepts field paths only.
    /// </summary>
    /// <remarks>
    /// The no-computed-key path must emit no <c>$set</c>: a <c>$set</c> ahead of an indexed sort turns an
    /// <c>IXSCAN</c> into a <c>COLLSCAN</c>. A mixed sort accepts that cost.
    /// </remarks>
    private static void AppendSortStages(
        MongoSortOp sortOp, List<MongoPipelineStage> stages, SyntheticSortFieldAllocator sortFields)
    {
        List<MongoProjection>? computed = null;
        var orderings = new List<MongoOrdering>(sortOp.Orderings.Count);

        foreach (var ordering in sortOp.Orderings)
        {
            if (ordering.KeySelector is MongoFieldExpression or MongoElementRefExpression)
            {
                orderings.Add(ordering);
                continue;
            }

            var name = sortFields.Allocate();
            (computed ??= []).Add(new MongoProjection(name, ordering.KeySelector));
            orderings.Add(new MongoOrdering(
                new MongoElementRefExpression(name, ordering.KeySelector.Type), ordering.Ascending));
        }

        if (computed is null)
        {
            stages.Add(new MongoSortStage(sortOp.Orderings));
            return;
        }

        stages.Add(new MongoAddFieldsStage(computed));
        stages.Add(new MongoSortStage(orderings));
        stages.Add(new MongoUnsetStage(computed.Select(f => f.Alias).ToList()));
    }

    // Whether a lookup that isn't a plain reference is emitted as a bare $lookup whose joined documents stay an array (no $unwind).
    private static bool IsArrayLookup(LookupExpression lookup)
        => !(lookup.IsReference && (!lookup.HasPipeline || lookup.IsNarrowedReference))
           && (lookup.IsNativeCollectionLookup
               || (lookup.RenamedToAvoidJoinCollision && !lookup.ForceUnwind
                   && lookup.PipelineKind is LookupPipelineKind.None or LookupPipelineKind.NestedInclude or LookupPipelineKind.FilteredInclude
                       or LookupPipelineKind.DiscriminatorNarrowed)
               || (lookup.Navigation is { IsCollection: true } pipelinedNav
                   && lookup.PipelineKind is LookupPipelineKind.NestedInclude or LookupPipelineKind.FilteredInclude
                       or LookupPipelineKind.DiscriminatorNarrowed
                   && !lookup.ForceUnwind
                   && lookup.As == LookupExpression.GetLookupAlias(pipelinedNav))
               // At an alias of its own when a join or a paged Include has the navigation's.
               || (lookup is { IsProjectedCollection: true, ForceUnwind: false }
                   && lookup.PipelineKind is LookupPipelineKind.None or LookupPipelineKind.NestedInclude or LookupPipelineKind.DiscriminatorNarrowed)
               || lookup.IsTransitiveCollectionLookup);

    private void AppendLookupStages(
        MongoQueryExpression query, List<MongoPipelineStage> stages, Func<LookupExpression, bool>? include = null)
    {
        var lookups = query.Lookups;

        // Fewer lookups than inner collections would silently drop a join and return wrong rows.
        if (query.IsJoinQuery && lookups.Count < query.InnerCollections.Count)
        {
            throw new NativeTranslationNotSupportedException(
                "Native pipeline does not support this join shape (only single-level reference includes).");
        }

        foreach (var lookup in lookups)
        {
            if (include?.Invoke(lookup) == false)
            {
                continue;
            }

            _check?.NothingReadsYet(lookup, stages);
            var from = stages.Count;

            if (lookup.IsReference && (!lookup.HasPipeline || lookup.IsNarrowedReference))
            {
                // $unwind follows the navigation's requiredness via PreserveNullAndEmptyArrays (inner for required, left-outer for
                // optional); a fixed default would get one wrong. Broader than IsStreamableReference: also admits transitive hops
                // (localField prefixed by a prior lookup's alias), which IsStreamableReference excludes to keep them off the streaming materializer.
                stages.Add(new MongoLookupStage(lookup));
                stages.Add(new MongoUnwindStage(lookup, lookup.PreserveNullAndEmptyArrays, lookup.MatchesAtMostOneDocument)
                {
                    ClientFiltered = query.FiltersReferenceLookupsOnClient && lookup.CanBeFilteredOnClient
                });
            }
            else if (IsArrayLookup(lookup))
            {
                // Collection Include: joined documents stay an array under _lookup_<Nav> (no $unwind), read by the DOM collection materializer.
                // The pipelined disjunct admits nested ThenInclude, filtered Include and TPH discriminator-narrowed sub-pipelines; it's keyed on
                // PipelineKind, not HasPipeline, so a CorrelatedReducer lookup (also a collection nav) reaches its own branch below.
                // IsTransitiveCollectionLookup: a collection ThenInclude off a reference Include (Orders.Include(o => o.Customer.Orders)).
                stages.Add(new MongoLookupStage(lookup));
            }
            else if (lookup.Navigation is { IsCollection: true } && lookup.ForceUnwind)
            {
                // Collection-nav Join/LeftJoin/GroupJoin or reference SelectMany flatten. PreserveNullAndEmptyArrays
                // is false for Join/SelectMany (inner) and true for LeftJoin/GroupJoin (left-outer).
                stages.Add(new MongoLookupStage(lookup));
                stages.Add(new MongoUnwindStage(lookup, lookup.PreserveNullAndEmptyArrays));
            }
            else if (lookup.PipelineKind == LookupPipelineKind.CorrelatedReducer)
            {
                // Collection-nav First/FirstOrDefault projection leaf: the sub-pipeline yields 0 or 1 documents.
                // Always left-outer; First's throw-on-empty is handled on read (MongoCorrelatedReducerLeaf).
                stages.Add(new MongoLookupStage(lookup));
                stages.Add(new MongoUnwindStage(lookup, preserveNullAndEmptyArrays: true));
            }
            else
            {
                // Navigation is null for a navigation-less Join hop; name the target entity type instead.
                throw new NativeTranslationNotSupportedException(
                    "Native pipeline does not support lookup for "
                    + (lookup.Navigation is { } nav
                        ? $"navigation '{nav.Name}' "
                        : $"navigation-less join onto '{lookup.TargetEntityType.DisplayName()}' ")
                    + "(only single-level reference and single-level collection includes).");
            }

            _check?.Wrote(lookup, stages, from);
        }
    }

    // Double-underscore prefix, matching the other sentinel fields (__score, __ownerKey, __ord).
    private const string SyntheticSortFieldPrefix = "__sort";

    /// <summary>
    /// Allocates synthetic sort-field names for one <see cref="Lower"/> invocation, skipping reserved names.
    /// </summary>
    /// <remarks>
    /// Per-invocation so emitted names (and <c>AssertMql</c> baselines) don't depend on execution order. Reserved names matter because
    /// <c>$set</c> silently overwrites a same-named field a model may map via <c>HasElementName</c>; see <see cref="ReservedElementNames"/>.
    /// </remarks>
    private sealed class SyntheticSortFieldAllocator(IReadOnlyCollection<string> reservedElementNames)
    {
        private int _next;

        public string Allocate()
        {
            while (true)
            {
                var name = SyntheticSortFieldPrefix + _next++;
                if (!reservedElementNames.Contains(name))
                    return name;
            }
        }
    }

    // Every top-level element name a synthetic $set could collide with in this pipeline: the root entity
    // type's, plus every set-op operand's, since operands may be of a different entity type and their ops use
    // the same allocator.
    private static IReadOnlyCollection<string> ReservedElementNames(MongoQueryExpression query)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        AddTopLevelElementNames(query.CollectionExpression.EntityType, names);

        // The first operand of a set operation of whole entities, and every other one, is of the same entity type.
        AddSetOpOperandElementNames(query.Select, names);

        return names;
    }

    // Recursive: a right-nested operand carries its own chain, lowered through the same allocator.
    private static void AddSetOpOperandElementNames(MongoSelectDefinition select, HashSet<string> names)
    {
        foreach (var link in select.SetOperations)
        {
            AddTopLevelElementNames(link.OperandEntityType, names);
            AddSetOpOperandElementNames(link.OperandSelect, names);
        }
    }

    // Top-level element names of an entity type: mapped properties, owned-navigation containing elements, and
    // complex properties (which GetProperties() doesn't return).
    //
    // Walks GetDerivedTypesInclusive(): TPH derived types share the top-level namespace, but a base type's
    // Get*() methods omit derived members, so a derived element could be clobbered by $set and removed by $unset.
    internal static void AddTopLevelElementNames(IEntityType entityType, HashSet<string> names)
    {
        foreach (var type in entityType.GetDerivedTypesInclusive())
        {
            foreach (var property in type.GetProperties())
                names.Add(property.GetElementName());

            foreach (var navigation in type.GetNavigations())
            {
                if (navigation.IsEmbedded() && navigation.TargetEntityType.GetContainingElementName() is { } elementName)
                    names.Add(elementName);
            }

            foreach (var complexProperty in type.GetComplexProperties())
                names.Add(complexProperty.GetElementName());
        }
    }
}
