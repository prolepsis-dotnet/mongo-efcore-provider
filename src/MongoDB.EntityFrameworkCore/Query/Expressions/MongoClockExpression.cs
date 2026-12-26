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

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// The current instant, read from the server's clock: <c>$$NOW</c>, which has one value for the whole operation.
/// </summary>
/// <remarks>
/// Aggregation dialect only. It must never be admitted by <c>MongoQueryLanguageRenderer.IsQueryDialectRenderable</c>: as a value in the query
/// dialect <c>"$$NOW"</c> is an ordinary string, which matches nothing without an error.
/// </remarks>
internal sealed class MongoClockExpression : MongoExpression
{
    /// <inheritdoc />
    public override Type Type
        => typeof(DateTime);

    /// <summary>Whether <paramref name="node"/>, or a value or condition in it, is computed from the clock.</summary>
    /// <remarks>
    /// Every node that holds an expression needs an arm: a comparison that isn't seen to read the clock loses its guard against documents
    /// without the field. <c>MongoClockExpressionTests.Clock_is_found_wherever_a_node_holds_it</c> fails for a node that is missing here.
    /// </remarks>
    internal static bool IsReadBy(MongoExpression? node)
        => node switch
        {
            MongoClockExpression or MongoClockOffsetExpression => true,
            MongoBinaryExpression binary => IsReadBy(binary.Left) || IsReadBy(binary.Right),
            MongoUnaryExpression unary => IsReadBy(unary.Operand),
            MongoConvertExpression convert => IsReadBy(convert.Operand),
            MongoCoalesceExpression coalesce => IsReadBy(coalesce.Left) || IsReadBy(coalesce.Right),
            MongoConditionalExpression conditional
                => IsReadBy(conditional.Test) || IsReadBy(conditional.IfTrue) || IsReadBy(conditional.IfFalse),
            MongoMathExpression math => IsReadByAny(math.Operands),
            MongoTimeZoneExpression timeZone => IsReadBy(timeZone.Operand),
            MongoDatePartExpression datePart => IsReadBy(datePart.Operand),
            MongoDateAddExpression dateAdd => IsReadBy(dateAdd.StartDate) || IsReadBy(dateAdd.Amount),
            MongoConcatExpression concat => IsReadByAny(concat.Operands),
            MongoReplaceExpression replace => IsReadBy(replace.Input) || IsReadBy(replace.Find) || IsReadBy(replace.Replacement),
            MongoRegexExpression regex => IsReadBy(regex.Field) || IsReadBy(regex.Term),
            MongoStringCompareExpression compare => IsReadBy(compare.Left) || IsReadBy(compare.Right),
            MongoStringFirstOrLastExpression firstOrLast => IsReadBy(firstOrLast.Source),
            MongoStringIndexOfExpression indexOf
                => IsReadBy(indexOf.Haystack) || IsReadBy(indexOf.Needle) || IsReadBy(indexOf.Start),
            MongoStringLengthExpression length => IsReadBy(length.Operand),
            MongoSubstringExpression substring
                => IsReadBy(substring.Source) || IsReadBy(substring.Start) || IsReadBy(substring.Length),
            MongoTrimExpression trim => IsReadBy(trim.Source) || IsReadBy(trim.Chars),
            MongoInExpression inValues => IsReadBy(inValues.Values),
            MongoComputedInExpression computedIn => IsReadBy(computedIn.Needle) || IsReadBy(computedIn.Values),
            MongoCompositeKeyInExpression compositeKeyIn => IsReadBy(compositeKeyIn.Values),
            MongoArrayContainsExpression contains => IsReadBy(contains.Value),
            MongoTupleExpression tuple => IsReadByAny(tuple.Elements),
            MongoValueListExpression list => IsReadByAny(list.Elements),
            MongoDocumentConstructionExpression construction => IsReadByAny(construction.Members.Select(m => m.Value)),
            MongoQuantifierExpression quantifier => IsReadBy(quantifier.ElementPredicate),
            MongoElemMatchExpression elemMatch => IsReadBy(elemMatch.ElementPredicate),
            MongoFilteredSizeExpression filteredSize => IsReadBy(filteredSize.ElementPredicate),
            MongoMappedArrayReduceExpression reduce => IsReadBy(reduce.ElementExpression) || IsReadBy(reduce.ResultExpression),
            MongoArrayExpression array
                => IsReadBy(array.Item) || IsReadBy(array.Source) || IsReadBy(array.Argument) || IsReadBy(array.Second)
                   || (array.Items != null && IsReadByAny(array.Items)),
            MongoArrayItemExpression item => IsReadBy(item.Array) || IsReadBy(item.Index),
            MongoArrayAnyExpression any => IsReadBy(any.Array) || IsReadBy(any.Item) || IsReadBy(any.Predicate),
            MongoArrayAggregateExpression aggregate => IsReadBy(aggregate.Array),
            _ => false
        };

    private static bool IsReadByAny(IEnumerable<MongoExpression> nodes)
        => nodes.Any(IsReadBy);

    /// <summary>Whether <paramref name="node"/> is computed from the clock and values that are known, so that it is never null.</summary>
    internal static bool IsOnlySourceOf(MongoExpression node)
        => node switch
        {
            MongoClockExpression => true,
            MongoTimeZoneExpression timeZone => IsOnlySourceOf(timeZone.Operand),
            MongoDatePartExpression datePart => IsOnlySourceOf(datePart.Operand),
            MongoDateAddExpression dateAdd => IsOnlySourceOf(dateAdd.StartDate) && IsKnown(dateAdd.Amount),
            MongoConvertExpression convert => IsOnlySourceOf(convert.Operand),
            MongoBinaryExpression { IsArithmetic: true } arithmetic => IsOnlySourceOf(arithmetic.Left) && IsKnown(arithmetic.Right),
            _ => false
        };

    private static bool IsKnown(MongoExpression node)
        => node switch
        {
            MongoConstantExpression or MongoParameterExpression => true,
            MongoBinaryExpression { IsArithmetic: true } arithmetic => IsKnown(arithmetic.Left) && IsKnown(arithmetic.Right),
            _ => IsOnlySourceOf(node)
        };
}
