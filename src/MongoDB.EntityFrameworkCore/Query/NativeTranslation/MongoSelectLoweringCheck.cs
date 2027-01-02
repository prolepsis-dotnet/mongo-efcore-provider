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
using System.Diagnostics;
using System.Linq;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;
using Select = MongoDB.EntityFrameworkCore.Query.Expressions.MongoSelectDefinition;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Checks, in test runs only, that <see cref="MongoSelectLowerer"/> comes past every part of every select of a query exactly once. It writes a select on
/// several paths, and one that leaves a part out would give wrong rows without an error.
/// </summary>
/// <remarks>
/// The lowerer reports what it writes. For an operator, a lookup, a projection and a group the report says which stages, and counts only if there are any. For a part
/// that is a query of its own (an operand, the prior stage) it says only that its path was taken, and the parts of that query are checked. Whether a stage is right
/// isn't checked, nor the order, except that a lookup comes before its readers. A problem throws an <see cref="UnreachableException"/>, which isn't caught anywhere
/// and isn't a refusal.
/// Every field of <see cref="MongoSelectDefinition"/> is in <see cref="Parts"/>, <see cref="ClientFacts"/> or <see cref="NotParts"/>, or a unit test fails.
/// </remarks>
internal sealed class MongoSelectLoweringCheck(MongoQueryExpression query)
{
    /// <summary>Whether lowerings are checked. Only the test assemblies set it, before their first test.</summary>
    internal static bool IsEnabled { get; set; }

    /// <summary>
    /// What has to be written: the items of a list, or the select itself for a part that it has once.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, Func<Select, IEnumerable<object>>> Parts =
        new Dictionary<string, Func<Select, IEnumerable<object>>>
        {
            [nameof(Select.PipelineOps)] = s => s.PipelineOps,
            [nameof(Select.PostJoinOps)] = s => s.PostJoinOps,
            [nameof(Select.PostLookupPagingOps)] = s => s.PostLookupPagingOps,
            [nameof(Select.UnwindOps)] = s => s.UnwindOps,
            [nameof(Select.GroupOps)] = s => s.GroupOps,
            [nameof(Select.PostGroupOps)] = s => s.PostGroupOps,
            [nameof(Select.TrailingOps)] = s => s.TrailingOps,
            [nameof(Select.SetOperations)] = s => s.SetOperations,
            // Each source has its MongoUnwindOp in UnwindOps. What is left is the element that replaces the row.
            [nameof(Select.UnwindSources)] = s => s.WholeElementSource is { } element ? [element] : [],
            [nameof(Select.VectorSearch)] = s => Once(s, s.VectorSearch is not null),
            [nameof(Select.FirstOperand)] = s => Once(s, s.FirstOperand is not null),
            [nameof(Select.PriorStage)] = s => Once(s, s.PriorStage is not null),
            [nameof(Select.Grouping)] = s => Once(s, s.Grouping is not null),
            [nameof(Select.GroupFirstSort)] = s => Once(s, s.GroupFirstSort is not null),
            [nameof(Select.GroupsToWholeDocument)] = s => Once(s, s.GroupsToWholeDocument),
            [nameof(Select.Projection)] = s => Once(s, s.Projection.Count > 0),
            [nameof(Select.Cardinality)] = s => Once(s, s.Cardinality is not null),
            // Nothing writes these two: they have to be resolved into Grouping and GroupOps first.
            [nameof(Select.PendingGroupKey)] = s => Once(s, s.PendingGroupKey is not null && s.Grouping is null),
            [nameof(Select.PendingGroupOps)] = s => s.PendingGroupOps
        };

    /// <summary>
    /// What no stage expresses, because the client or the gate reads it, and only from the outermost select. On any other select it would be lost.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, Func<Select, bool>> ClientFacts =
        new Dictionary<string, Func<Select, bool>>
        {
            [nameof(Select.ClientDistinct)] = s => s.ClientDistinct,
            [nameof(Select.ClientContains)] = s => s.ClientContains is not null,
            [nameof(Select.EvaluatesProjectionOnClient)] = s => s.EvaluatesProjectionOnClient,
            [nameof(Select.HasArrayProjectionLeaf)] = s => s.HasArrayProjectionLeaf,
            [nameof(Select.HasBareJoinInnerEntityLeaf)] = s => s.HasBareJoinInnerEntityLeaf,
            [nameof(Select.HasCharacterListProjectionLeaf)] = s => s.HasCharacterListProjectionLeaf,
            [nameof(Select.HasClientCaseMappingProjectionLeaf)] = s => s.HasClientCaseMappingProjectionLeaf,
            [nameof(Select.HasClientConditionalProjectionLeaf)] = s => s.HasClientConditionalProjectionLeaf,
            [nameof(Select.HasClientEvaluatedProjectionLeaf)] = s => s.HasClientEvaluatedProjectionLeaf,
            [nameof(Select.HasClientWrappedWholeEntityShaper)] = s => s.HasClientWrappedWholeEntityShaper,
            [nameof(Select.HasComplexValueProjectionLeaf)] = s => s.HasComplexValueProjectionLeaf,
            [nameof(Select.HasComplexValueShaperLeaf)] = s => s.HasComplexValueShaperLeaf,
            [nameof(Select.HasComputedLeafBesideDocument)] = s => s.HasComputedLeafBesideDocument,
            [nameof(Select.HasStringSequenceProjectionLeaf)] = s => s.HasStringSequenceProjectionLeaf,
            [nameof(Select.HasUnsupportedOperator)] = s => s.HasUnsupportedOperator
        };

    private const string SaysWhatAPartIs = "describes a part that is checked itself";
    private const string ForTranslation = "only the translation of a later operator or the shaper reads it";
    private const string ForPlacement = "only decides to which list an operator goes, or what may follow";
    private const string ForRefusal = "decides whether the query is refused or compiled in another form, or gives the message";

    /// <summary>The other fields, each with the reason why it isn't a part. A private one without a property has its own name.</summary>
    internal static readonly IReadOnlyDictionary<string, string> NotParts =
        new Dictionary<string, string>
        {
            [nameof(Select.EmittedAlias)] = SaysWhatAPartIs,
            [nameof(Select.GroupsSetOperation)] = SaysWhatAPartIs,
            [nameof(Select.IsDistinct)] = SaysWhatAPartIs,
            [nameof(Select.IsGroupBy)] = SaysWhatAPartIs,
            [nameof(Select.IsSetOp)] = SaysWhatAPartIs,
            [nameof(Select.PriorRows)] = "the same selects as PriorStage and the operands of SetOperations",
            ["_projectionAliasOverrides"] = "the names that Projection has already",
            ["_clientConditionalMembers"] = "in HasClientConditionalProjectionLeaf",
            ["_clientOperandMembers"] = "in HasClientConditionalProjectionLeaf",
            ["_joinedClientMembers"] = "in HasClientConditionalProjectionLeaf",
            ["_clientConditionalReadAliases"] = "the names of projections that the shaper reads",
            [nameof(Select.BareJoinEntityLeaf)] = ForTranslation,
            [nameof(Select.GroupByJoinScope)] = ForTranslation,
            [nameof(Select.GroupedRootType)] = ForTranslation,
            [nameof(Select.GroupKeyOverEarlierRows)] = ForTranslation,
            [nameof(Select.HasPositionalCtorProjectionShaper)] = ForTranslation,
            [nameof(Select.HasUnboundJoinInnerEntityLeaf)] = ForTranslation,
            [nameof(Select.JoinScope)] = ForTranslation,
            [nameof(Select.PendingGroupKeySelector)] = ForTranslation,
            [nameof(Select.PendingGroupLookups)] = ForTranslation,
            [nameof(Select.UnwoundRootType)] = ForTranslation,
            [nameof(Select.HasConfirmedJoinLookup)] = ForPlacement,
            [nameof(Select.HasPagingRecordedAfterAJoin)] = ForPlacement,
            [nameof(Select.HasPagingRecordedBeforeAnyJoin)] = ForPlacement,
            [nameof(Select.JoinInnerAccessConfirmed)] = ForPlacement,
            [nameof(Select.ReferenceCollectionCountPredicateConfirmed)] = ForPlacement,
            ["_minJoinCountAtPagingAfterAJoin"] = ForPlacement,
            ["_pagingBeforeJoinsEnd"] = ForPlacement,
            ["_sawNonBareJoinInner"] = ForPlacement,
            [nameof(Select.DeclineReason)] = ForRefusal,
            [nameof(Select.HasDistinctOfOwnedValues)] = ForRefusal,
            [nameof(Select.HasJoinAfterSelectedEntity)] = ForRefusal,
            [nameof(Select.HasUnreadableSetOperands)] = ForRefusal,
            [nameof(Select.IsGroupByWithJoin)] = ForRefusal,
            ["_candidateReferenceIncludeJoins"] = ForRefusal,
            ["_confirmedReferenceIncludes"] = ForRefusal
        };

    private readonly List<(object Owner, string? Part)> _written = [];
    private readonly List<string> _problems = [];

    /// <summary>
    /// Records that the stages of <paramref name="owner"/> are written: an item of a list, or with <paramref name="part"/> that part of a select.
    /// A part that the select doesn't have may be reported too.
    /// </summary>
    internal void Wrote(object owner, string? part = null)
        => _written.Add((owner, part));

    /// <summary>As the other <see cref="Wrote(object, string?)"/>, but only if <paramref name="stages"/> has more than <paramref name="from"/> now.</summary>
    internal void Wrote(object owner, IReadOnlyList<MongoPipelineStage> stages, int from, string? part = null)
    {
        if (stages.Count > from)
            Wrote(owner, part);
    }

    /// <summary>
    /// Checks that none of the stages <paramref name="before"/> a lookup reads what it adds. They would find nothing, and filter or sort by that.
    /// </summary>
    internal void NothingReadsYet(LookupExpression lookup, IReadOnlyList<MongoPipelineStage> before)
    {
        // The first operand of a set operation can have joined the same collection for itself, ahead of the combine.
        if (before.Any(stage => stage is MongoLookupStage earlier && earlier.Lookup.As == lookup.As))
        {
            return;
        }

        foreach (var reader in before.Where(stage => MongoSelectLowerer.CertainlyReads(stage, lookup.As)))
        {
            _problems.Add($"A {reader.GetType().Name} is written before the lookup '{lookup.As}' that it reads.");
        }
    }

    /// <summary>Throws if a part of the query was left out or written twice, or if <see cref="NothingReadsYet"/> found something.</summary>
    internal void EveryPartIsWrittenOnce()
    {
        CheckSelect("the outermost select", query.Select, query, isOutermost: true);

        if (_problems.Count > 0)
        {
            throw new UnreachableException(
                $"{nameof(MongoSelectLowerer)} didn't write every part of the query once and in order. {string.Join(" ", _problems)} "
                + $"Query: {query.CapturedExpression?.ToString() ?? query.CollectionExpression.EntityType.Name}");
        }
    }

    // combinedBy: for an operand of a set operation of projected values, the select whose shaper reads its rows.
    private void CheckSelect(
        string path, Select select, MongoQueryExpression? owner, bool isOutermost = false, Select? combinedBy = null)
    {
        foreach (var (name, items) in Parts)
        {
            foreach (var item in items(select))
            {
                CheckWritten(path, select, name, item);
            }
        }

        if (!isOutermost)
        {
            CheckClientFacts(path, select, owner, combinedBy);
        }

        foreach (var lookup in owner?.Lookups ?? [])
        {
            CheckWritten(path, select, $"lookup '{lookup.As}'", lookup);
        }

        foreach (var join in owner?.Joins ?? [])
        {
            CheckJoin(path, select, owner!, join);
        }

        if (select.FirstOperand is { } firstOperand)
        {
            CheckSelect($"the first operand of {path}", firstOperand.Select, firstOperand);
        }

        foreach (var link in select.SetOperations)
        {
            var operandPath = $"the {link.Kind} operand of {path}";
            foreach (var op in link.PrecedingOps)
            {
                CheckWritten(operandPath, select, nameof(link.PrecedingOps), op);
            }

            CheckSelect(operandPath, link.OperandSelect, link.OperandQuery, combinedBy: link.OperandsProjected ? select : null);
        }

        foreach (var concat in select.UnwindOps.OfType<MongoConcatOp>())
        {
            CheckSelect($"the unwound operand of {path}", concat.Operand.Select, concat.Operand);
        }

        if (select.PriorStage is { } priorStage)
        {
            CheckSelect($"the prior stage of {path}", priorStage, owner: null);
        }
    }

    private void CheckWritten(string path, Select select, string name, object item)
    {
        var part = ReferenceEquals(item, select) ? name : null;
        var count = _written.Count(written => ReferenceEquals(written.Owner, item) && written.Part == part);
        if (count != 1)
        {
            AddProblem(path, select, part is null ? $"{name} ({item.GetType().Name})" : name, count == 0 ? "is left out" : $"is written {count} times");
        }
    }

    private void CheckClientFacts(string path, Select select, MongoQueryExpression? owner, Select? combinedBy)
    {
        foreach (var (name, isSet) in ClientFacts)
        {
            // Exception: the characters of a string, as a sequence or a list. The client makes them from the string with the shaper of the first operand, so
            // nothing is lost if that one has such a value too. If it hasn't, it reads the string as a stored list and crashes (#761).
            if (name is nameof(Select.HasStringSequenceProjectionLeaf) or nameof(Select.HasCharacterListProjectionLeaf)
                && combinedBy is { HasStringSequenceProjectionLeaf: true })
            {
                continue;
            }

            if (isSet(select))
            {
                AddProblem(path, select, name, "is only read from the outermost select");
            }
        }

        if (owner is { FiltersReferenceLookupsOnClient: true })
        {
            AddProblem(path, select, nameof(owner.FiltersReferenceLookupsOnClient), "is only read from the outermost select");
        }
    }

    // The inner side of a join is a select too, of which the $lookup can carry only a filter.
    private void CheckJoin(string path, Select select, MongoQueryExpression owner, JoinInfo join)
    {
        if (join.Lookup is null || !owner.Lookups.Any(lookup => lookup.As == join.Lookup.As))
        {
            AddProblem(path, select, $"join '{join.Alias}'", "has no lookup");
        }

        if (join.InnerQuery is not { } inner)
        {
            return;
        }

        foreach (var op in inner.Select.PipelineOps)
        {
            if (op is MongoMatchOp { Predicate: var predicate } && IsCarriedBy(join.Lookup, predicate)
                // Exception: an order without paging, in a select that has nothing else but filters. It doesn't change which documents match, and as in the
                // relational providers it isn't the order of the joined rows (IsOrderOnlyCollectionScan).
                || op is MongoSortOp && inner.Select is { IsOrderOnlyCollectionScan: true } or { IsFilterOnlyCollectionScan: true })
            {
                Wrote(op);
            }
        }

        CheckSelect($"the inner side of join '{join.Alias}' of {path}", inner.Select, inner);
    }

    // The lookup has the filters of the inner side, joined by `&&`, or it is a reference to a derived type and has the test for that type.
    private static bool IsCarriedBy(LookupExpression? lookup, MongoExpression filter)
        => lookup is { IsNarrowedReference: true } && MongoDiscriminatorPredicate.IsOfTypeTest(lookup.TargetEntityType, filter)
           || lookup?.InnerPredicate is { } carried && IsPartOf(carried, filter);

    private static bool IsPartOf(MongoExpression condition, MongoExpression filter)
        => ReferenceEquals(condition, filter)
           || condition is MongoBinaryExpression { Operator: MongoBinaryOperator.AndAlso } and
           && (IsPartOf(and.Left, filter) || IsPartOf(and.Right, filter))
           || filter is MongoBinaryExpression { Operator: MongoBinaryOperator.AndAlso } filters
           && IsPartOf(condition, filters.Left) && IsPartOf(condition, filters.Right);

    private void AddProblem(string path, Select select, string part, string problem)
        => _problems.Add(
            $"In {path}, {part} {problem}. That select has: "
            + string.Join(", ", Parts.Where(p => p.Value(select).Any()).Select(p => p.Key).Concat(ClientFacts.Where(f => f.Value(select)).Select(f => f.Key)))
            + ".");

    private static IEnumerable<object> Once(Select select, bool isSet)
        => isSet ? [select] : [];
}
