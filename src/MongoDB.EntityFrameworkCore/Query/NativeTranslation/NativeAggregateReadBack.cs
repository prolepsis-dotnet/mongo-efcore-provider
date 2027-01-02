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
using Microsoft.EntityFrameworkCore;
using System.Linq;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// How a terminal <c>Min</c>/<c>Max</c>/<c>Average</c> reads its server value back, and which operands the server can reduce faithfully.
/// </summary>
internal static class NativeAggregateReadBack
{
    /// <summary>
    /// The property whose stored value a terminal aggregate's <paramref name="operand"/> holds unchanged (a bare field, or a
    /// reference to a bare-field leaf of <paramref name="select"/>'s projection); <see langword="null"/> for anything computed.
    /// </summary>
    internal static IReadOnlyProperty? FindOperandProperty(MongoSelectDefinition select, MongoExpression operand)
    {
        switch (operand)
        {
            case MongoFieldExpression field:
                return field.Property;

            // Not the DateTimeOffset of a `UtcDateTime`, which is a part of it (#736).
            case MongoElementRefExpression { ValueProperty: { } valueProperty }:
                return valueProperty.ClrType.UnwrapNullableType() == operand.Type.UnwrapNullableType() ? valueProperty : null;

            case MongoElementRefExpression elementRef:
                foreach (var projection in select.Projection)
                {
                    if (projection.Alias == elementRef.Path)
                        return projection.Expression is MongoFieldExpression leaf ? leaf.Property : null;
                }

                return null;

            default:
                return null;
        }
    }

    /// <summary>The element a <see cref="ReducesWrappedValue"/> aggregate wraps each operand value in.</summary>
    internal const string WrappedValueField = "_v";

    /// <summary>
    /// Whether a terminal <c>Min</c>/<c>Max</c> with a non-nullable value-type result reduces <c>{_v: operand}</c> documents.
    /// A bare <c>$min</c>/<c>$max</c> skips MISSING/null operands, so over a malformed document it would answer
    /// another row's value (or <c>0</c>); document comparison orders <c>{}</c> below <c>{_v: null}</c> below any value, so a MISSING
    /// winner reads <c>default</c> and a null winner throws (<see cref="ReadWrappedValue"/>). A nullable result keeps the bare
    /// reduction, since LINQ's nullable <c>Min</c>/<c>Max</c> skip nulls.
    /// </summary>
    internal static bool ReducesWrappedValue(MongoCardinality cardinality)
        => cardinality is { Aggregate: MongoAggregateOperator.Min or MongoAggregateOperator.Max }
           && cardinality.ResultType.IsValueType
           && Nullable.GetUnderlyingType(cardinality.ResultType) is null
           && !IsBareLeafUnderOptionalComplexParent(cardinality.Selector);

    /// <summary>
    /// Whether <paramref name="operand"/> is a stored field under an optional complex property. A null or missing parent is ordinary data
    /// there, and the reduction must skip it as SQL's <c>MIN</c>/<c>MAX</c> do rather than let a MISSING <c>{_v: ...}</c> document win as
    /// the smallest value (read as <c>default</c>). The bare <c>$min</c>/<c>$max</c> skips it, and a result with no non-null operand
    /// reads as null, which a non-nullable result throws on like LINQ's <c>Min</c> over an empty sequence.
    /// </summary>
    internal static bool IsBareLeafUnderOptionalComplexParent(MongoExpression? operand)
        => operand is MongoFieldExpression && MongoAggregationExpressionRenderer.ReadsThroughOptionalComplexParent(operand);

    /// <summary>
    /// Whether <paramref name="cardinality"/> reduces a value of an optional reference, projected
    /// (<see cref="MongoProjection.ThrowsWhenUnmatched"/>) or selected by the aggregate itself. A reference that isn't there is ordinary data: the reduction skips it, as SQL's
    /// <c>MIN</c>/<c>MAX</c> do, and throws when it leaves no value (<see cref="ReadWrappedValue"/>). Not a value that throws for any null
    /// (<see cref="MongoProjection.ThrowsOnNull"/>): the null can be that of a <c>.Value</c>.
    /// </summary>
    internal static bool SkipsUnmatched(MongoSelectDefinition select, MongoCardinality cardinality)
        => cardinality.SkipsUnmatched
           || cardinality.Selector is MongoElementRefExpression { Path: var alias }
           && select.Projection.Any(p => p.Alias == alias && p is { ThrowsWhenUnmatched: true, ThrowsOnNull: false });

    /// <summary>
    /// Whether a non-nullable <c>Min</c>/<c>Max</c>/<c>Average</c> over the computed, possibly null <paramref name="operand"/> can be answered by throwing
    /// when any row is null. Not when an operator may absorb the null into a value, and not for a reference that isn't there, which the
    /// reduction skips. Not for a <see cref="bool"/> either, whose null is read as <see langword="false"/> (<see cref="ReadWrappedValue"/>).
    /// </summary>
    internal static bool CanThrowOnAnyNull(MongoSelectDefinition select, MongoExpression operand, Type resultType)
    {
        if (resultType == typeof(bool))
            return false;

        if (operand is MongoElementRefExpression { Path: var alias } reference
            && select.Projection.FirstOrDefault(p => p.Alias == alias) is { } projection)
        {
            if (projection is { ThrowsWhenUnmatched: true, ThrowsOnNull: false })
                return false;

            // A reference flagged ThrowsOnNull already says that the null propagates to it; its projection may only be the flattening of a key.
            if (!reference.ThrowsOnNull)
                operand = projection.Expression;
        }

        return MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead(resultType, operand) == NonNullableValueRead.ThrowOnNull;
    }

    /// <summary>
    /// Whether <paramref name="operand"/>, or a value of the rows that it reads, may be what a group or an array was reduced to
    /// (<c>g.Max(o => o.Name.Length)</c>, <c>o.Lines.Sum(l => l.Text.Length)</c>) without a null that .NET throws for: the server's reductions skip one,
    /// so nothing that reads the result can tell that there was one.
    /// </summary>
    internal static bool MayHaveSkippedNull(MongoSelectDefinition select, MongoExpression operand)
    {
        if (ReducesArrayWithNull(operand))
            return true;

        for (var stage = select; stage is not null; stage = stage.PriorStage)
        {
            if (stage.Projection.Any(projection => ReducesArrayWithNull(projection.Expression))
                || stage.Grouping is { } grouping
                && (grouping.Key.Any(part => ReducesArrayWithNull(part.FieldRef))
                    || grouping.Accumulators.Any(
                        accumulator => accumulator.Operand is { } reduced && (IsNullForValueType(reduced, []) || ReducesArrayWithNull(reduced)))))
                return true;
        }

        return false;
    }

    private static bool ReducesArrayWithNull(MongoExpression node)
        => node switch
           {
               MongoMappedArrayReduceExpression reduction => IsNullForValueType(reduction.ElementExpression, []),
               MongoArrayAggregateExpression { OperatorName: not MongoArrayAggregateExpression.SizeOperator } reduction
                   => SelectsNull(reduction.Array),
               _ => false
           }
           || node.Children.Any(ReducesArrayWithNull);

    // Whether a selector in the array gives a null, other than for the elements that a `Where` before it left out.
    private static bool SelectsNull(MongoArrayExpression array)
    {
        if (array is { Operation: MongoArrayOperation.Map, Argument: { } selector })
        {
            List<MongoExpression> present = [];
            for (var source = array.Source; source is not null && source.Operation != MongoArrayOperation.Map; source = source.Source)
            {
                if (source is { Operation: MongoArrayOperation.Filter, Argument: { } condition })
                    present.AddRange(MongoAggregationExpressionRenderer.ProvenNonNullWhen(condition, true));
            }

            if (IsNullForValueType(selector, present))
                return true;
        }

        return array.Source is { } inner && SelectsNull(inner) || array.Second is { } second && SelectsNull(second);
    }

    // The reductions of .NET skip a null text or other reference too.
    private static bool IsNullForValueType(MongoExpression value, IReadOnlyList<MongoExpression> present)
        => value.Type.IsValueType && MongoAggregationExpressionRenderer.MayBeNullUnlessChecked(value, present);

    /// <summary>The element that says whether a <see cref="FlagsNullRow"/> aggregate had a row without a value.</summary>
    internal const string NullRowField = "n";

    /// <summary>
    /// Whether the aggregate's <c>$group</c> also says if any row was null (<see cref="NullRowField"/>). <c>$avg</c> skips a null, and unlike
    /// the winner of a <c>$min</c>/<c>$max</c> its result can't show that there was one.
    /// </summary>
    internal static bool FlagsNullRow(MongoCardinality cardinality)
        => cardinality is { Aggregate: MongoAggregateOperator.Average, ThrowsOnAnyNull: true };

    /// <summary>Throws EF's "Nullable object must have a value." if a <see cref="FlagsNullRow"/> aggregate had a row without a value.</summary>
    internal static void ThrowIfNullRow(MongoCardinality cardinality, BsonDocument result)
    {
        if (FlagsNullRow(cardinality) && result[NullRowField].AsBoolean)
            throw new InvalidOperationException(RuntimeNullableValueMessage.Text);
    }

    /// <summary>
    /// The operand a terminal aggregate's <c>$group</c> accumulator reduces. For a <see cref="ReducesWrappedValue"/> aggregate whose
    /// operand may be MISSING where the released versions answer null (a widening the translator dropped;
    /// see <see cref="MongoAggregationExpressionRenderer.MayAnswerUnfaithfulMissing"/>), MISSING is mapped to null
    /// so the reduction throws instead of reading <c>default</c>.
    /// </summary>
    internal static MongoExpression ReductionOperand(MongoSelectDefinition select, MongoCardinality cardinality)
    {
        var operand = cardinality.Selector!;
        if (!ReducesWrappedValue(cardinality))
            return operand;

        // A null orders below every value, so it wins a $min as it is. For a $max it stands in as MaxKey, which orders above every value.
        // Coalescing also turns a MISSING operand into the null that throws.
        if (cardinality.ThrowsOnAnyNull)
        {
            object? nullRow = cardinality.Aggregate == MongoAggregateOperator.Max ? BsonMaxKey.Value : null;
            return new MongoCoalesceExpression(operand, new MongoConstantExpression(nullRow, forSerialization: null));
        }

        var leaf = operand;
        if (operand is MongoElementRefExpression elementRef)
        {
            foreach (var projection in select.Projection)
            {
                if (projection.Alias == elementRef.Path)
                    leaf = projection.Expression;
            }
        }

        return MongoAggregationExpressionRenderer.MayAnswerUnfaithfulMissing(cardinality.ResultType, leaf)
            ? new MongoCoalesceExpression(operand, new MongoConstantExpression(null, forSerialization: null))
            : operand;
    }

    /// <summary>
    /// The value a <see cref="ReducesWrappedValue"/> aggregate's winner holds: <see langword="null"/> when MISSING (read as
    /// <c>default</c>); for an explicit null, throws EF's "Nullable object must have a value.",
    /// or <see langword="null"/> for a type whose driver deserializer reads null as default
    /// (<see cref="MongoAggregationExpressionRenderer.DriverReadsNullAsDefault"/>: <c>bool</c>).
    /// </summary>
    internal static BsonValue? ReadWrappedValue(BsonValue wrapped, Type resultType)
    {
        // Every operand was skipped (SkipsUnmatched).
        if (wrapped.IsBsonNull)
            throw new InvalidOperationException(RuntimeNullableValueMessage.Text);

        if (wrapped is not BsonDocument document || !document.TryGetValue(WrappedValueField, out var value))
            return null;

        if (!value.IsBsonNull && !value.IsBsonMaxKey)
            return value;

        return MongoAggregationExpressionRenderer.DriverReadsNullAsDefault(resultType)
            ? null
            : throw new InvalidOperationException(RuntimeNullableValueMessage.Text);
    }

    /// <summary>
    /// Whether the server's <c>$min</c>/<c>$max</c> over <paramref name="property"/> orders like the CLR value. A default
    /// <c>TimeSpan</c> is stored as an invariant string the server orders lexicographically; one stored as its ticks is fine.
    /// </summary>
    internal static bool HasFaithfulServerOrdering(IReadOnlyProperty property)
    {
        if (property.ClrType.UnwrapNullableType() != typeof(TimeSpan))
            return true;

        return property is IProperty stored && StoredOrdering.PreservesClrOrderingForAggregateAndSort(stored);
    }
}
