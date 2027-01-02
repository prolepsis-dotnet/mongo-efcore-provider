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
using System.Diagnostics.CodeAnalysis;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Produces the exact logical complement of a translated predicate, or declines.
/// </summary>
/// <remarks>
/// <para>
/// Used for <c>All(pred)</c> (negated <c>$elemMatch</c> / top-level <c>$match</c> conjunct) and to De Morgan a
/// negated <c>&amp;&amp;</c>/<c>||</c>, which must not become an aggregation <c>$not</c>.
/// </para>
/// <para>
/// <b>Exact complement or decline, never an approximation</b> — an approximate complement returns wrong rows
/// rather than declining.
/// </para>
/// <para>
/// <b>Relational operators are <c>$not</c>-wrapped; <c>$eq</c>/<c>$ne</c> are inverted.</b> Relational operators
/// don't match a missing or null field, so <c>{f: {$gt: 5}}</c> and <c>{f: {$lte: 5}}</c> don't partition;
/// inverting would make <c>All(p =&gt; p.Rank &gt; 5)</c> true for an element with no <c>Rank</c>. An array-count
/// comparison is inverted too: it renders as <c>$exists</c>, which partitions. So are the string and modulo comparisons of
/// <see cref="MongoQueryLanguageRenderer.HasPartitioningOperatorForm"/>, whose operator forms cover null and missing.
/// </para>
/// <para>
/// <b>Output is query-dialect renderable</b> (<c>$expr</c> inside <c>$elemMatch</c> is a server error), including each
/// <c>AndAlso</c>/<c>OrElse</c> operand. The exceptions are <see cref="MongoQuantifierExpression"/> and a
/// field-to-field <see cref="MongoRegexExpression"/>, admitted on their own only because their callers place the
/// negation at a top-level <c>$match</c> conjunct or re-check renderability; a new caller must check placement,
/// not just result type.
/// </para>
/// </remarks>
internal static class MongoExpressionNegator
{
    /// <summary>
    /// Flips the <c>Negated</c> flag of a node whose rendered negated/un-negated pair are exact complements:
    /// <c>$in</c>/<c>$nin</c>, computed-needle <c>$in</c>, array-contains (<c>{f: v}</c> vs <c>{f: {$ne: v}}</c>),
    /// regex, <c>$elemMatch</c>, and a stored element's null check (<c>{p: null}</c> vs <c>{p: {$ne: null}}</c>).
    /// </summary>
    /// <remarks>
    /// Shared with <see cref="MongoExpressionTranslator"/>'s <c>Not</c> case, which can't call
    /// <see cref="TryNegate"/> because its query-dialect gate declines some of these nodes in positions the
    /// translator legitimately reaches.
    /// </remarks>
    internal static bool TryFlipNegatedFlag(MongoExpression node, [NotNullWhen(true)] out MongoExpression? flipped)
    {
        flipped = node switch
        {
            MongoInExpression e => new MongoInExpression(e.Field, e.Values, !e.Negated),
            MongoDictionaryContainsKeyExpression e => new MongoDictionaryContainsKeyExpression(e.Path, !e.Negated),
            MongoFieldPresenceExpression e => e.Negate(),
            MongoCompositeKeyInExpression e => new MongoCompositeKeyInExpression(e.KeyProperties, e.Values, !e.Negated),
            MongoComputedInExpression e => new MongoComputedInExpression(e.Needle, e.Values, !e.Negated),
            MongoArrayContainsExpression e => new MongoArrayContainsExpression(e.Field, e.Value, !e.Negated),
            MongoRegexExpression e => e.With(e.Field, e.Term, !e.Negated),
            MongoElemMatchExpression e => new MongoElemMatchExpression(e.ArrayPath, e.ElementPredicate, !e.Negated),
            MongoArrayAnyExpression e => e.Negate(),
            // Null-or-missing vs present partition every document, in both dialects.
            MongoElementNullCheckExpression e => e.Negate(),
            // As above, for the document a join puts at an alias.
            MongoLookupNullCheckExpression e => new MongoLookupNullCheckExpression(e.LookupAlias, !e.IsNotNull, e.HasKey),
            // Null vs present partition every element (aggregation element scopes only).
            MongoCurrentElementNullCheckExpression e => e.Negate(),
            _ => null
        };

        return flipped is not null;
    }

    /// <summary>
    /// Builds the exact logical complement of <paramref name="node"/>; <see langword="false"/> means the caller must decline.
    /// </summary>
    public static bool TryNegate(MongoExpression node, [NotNullWhen(true)] out MongoExpression? negated)
    {
        negated = null;

        // Quantifiers are aggregation-only, but the one caller (NativeCardinalityBinder's root-level All arm) places
        // the result as a top-level $match conjunct, where $expr is legal. Only on its own: De Morgan'ing just the
        // query-dialect half of a mixed AndAlso/OrElse would drop the quantifier.
        if (node is MongoQuantifierExpression)
            return TryNegateCore(node, out negated, inAggregationContext: false);

        // A field-to-field regex has no query-dialect form ($regex needs a literal). Callers are safe because the
        // root-level All arm uses a top-level $match conjunct and the $elemMatch All arm re-checks
        // IsQueryDialectRenderable on the result.
        if (node is MongoRegexExpression { Term: MongoFieldExpression })
            return TryNegateCore(node, out negated, inAggregationContext: false);

        // No query-dialect rendering means no query-dialect complement.
        if (!IsNegatable(node))
            return false;

        return TryNegateCore(node, out negated, inAggregationContext: false);
    }

    /// <summary>
    /// <see cref="TryNegate"/> for a predicate that stands in a <c>$match</c>, where <c>$expr</c> is legal. A side with no
    /// query-dialect form (two fields, a computed value) selects its documents in <c>$expr</c>, so <c>$not</c> over it selects
    /// exactly the others. Never for the inside of an <c>$elemMatch</c>.
    /// </summary>
    public static bool TryNegateInMatch(MongoExpression node, [NotNullWhen(true)] out MongoExpression? negated)
    {
        if (TryNegate(node, out negated))
            return true;

        if (node is MongoBinaryExpression { Operator: MongoBinaryOperator.AndAlso or MongoBinaryOperator.OrElse } junction)
        {
            if (!TryNegateInMatch(junction.Left, out var left) || !TryNegateInMatch(junction.Right, out var right))
                return false;

            var dual = junction.Operator is MongoBinaryOperator.AndAlso ? MongoBinaryOperator.OrElse : MongoBinaryOperator.AndAlso;
            negated = new MongoBinaryExpression(dual, left, right);
            return true;
        }

        if (MongoQueryLanguageRenderer.IsQueryDialectRenderable(node)
            || !MongoAggregationExpressionRenderer.CanRender(node)
            || MongoExpressionTranslator.IsUnsafeTruthinessRoot(node, out _))
            return false;

        negated = new MongoUnaryExpression(MongoUnaryOperator.Not, node);
        return true;
    }

    // A comparison that reads a count renders in one dialect or the other whatever it compares with, so its negation (and that of its
    // $not, which a root All meets) is decided here rather than by IsQueryDialectRenderable. For a $lookup that answer can change after
    // the comparison is translated.
    private static bool IsNegatable(MongoExpression node)
        => node switch
        {
            MongoBinaryExpression { Operator: MongoBinaryOperator.AndAlso or MongoBinaryOperator.OrElse } junction
                => IsNegatable(junction.Left) && IsNegatable(junction.Right),
            MongoBinaryExpression { IsComparison: true } or MongoUnaryExpression when ReadsCount(node)
                => MongoAggregationExpressionRenderer.CanRender(node),
            // Only the aggregation dialect reads the clock. Its comparisons answer true or false, so a $not is their complement.
            MongoBinaryExpression { IsComparison: true } or MongoQuantifierExpression when MongoClockExpression.IsReadBy(node)
                => MongoAggregationExpressionRenderer.CanRender(node),
            MongoArrayAnyExpression any => MongoAggregationExpressionRenderer.CanRender(any),
            _ when IsRuntimeCondition(node) => true,
            _ when MongoExpressionTranslator.ComparesStoredInstant(node) => MongoAggregationExpressionRenderer.CanRender(node),
            _ => MongoQueryLanguageRenderer.IsQueryDialectRenderable(node)
        };

    // A condition on the parameters alone, such as whether a captured complex value is null: true or false, never null.
    private static bool IsRuntimeCondition(MongoExpression node)
        => node is MongoParameterExpression { RuntimeEvaluator: not null, ForSerialization: null, ValueType: { } type } && type == typeof(bool);

    /// <summary>Whether <paramref name="node"/>, or a value in it, is the number of elements of an array.</summary>
    internal static bool ReadsCount(MongoExpression node)
        => node.AnyNode(n => n is MongoSizeExpression or MongoFilteredSizeExpression);

    // Inverting a relational operator is the exact complement only when neither side can be null: a count never is, so this asks the threshold.
    // With a null one C# says Count > null is false, so its negation keeps the row, and the inverted Count <= null is false in MQL too. $eq/$ne
    // partition every value, so they invert exactly whatever the right side is. A comparison that can't be inverted is $not-wrapped.
    private static bool IsInvertibleSizeComparison(MongoBinaryExpression comparison)
        => comparison.Operator is MongoBinaryOperator.Equal or MongoBinaryOperator.NotEqual
           || comparison.Right switch
           {
               MongoConstantExpression { Value: not null } => true,
               MongoParameterExpression { ValueType: { } valueType } => valueType.IsValueType && Nullable.GetUnderlyingType(valueType) is null,
               _ => false
           };

    /// <summary>
    /// <c>$eq</c>/<c>$ne</c> are inverted, relational operators <c>$not</c>-wrapped, anything else declines. Applies no
    /// dialect gate; callers decide where the result may be placed. Also used by
    /// <c>NativeGroupByBinder.TryNegateGroupComparison</c>.
    /// </summary>
    internal static bool TryNegateComparison(
        MongoBinaryExpression comparison, [NotNullWhen(true)] out MongoExpression? negated)
    {
        switch (comparison.Operator)
        {
            // $eq and $ne partition every BSON value (including missing/null), so inversion is exact.
            case MongoBinaryOperator.Equal:
                negated = new MongoBinaryExpression(MongoBinaryOperator.NotEqual, comparison.Left, comparison.Right)
                    { ComparesEntityKey = comparison.ComparesEntityKey };
                return true;

            case MongoBinaryOperator.NotEqual:
                negated = new MongoBinaryExpression(MongoBinaryOperator.Equal, comparison.Left, comparison.Right)
                    { ComparesEntityKey = comparison.ComparesEntityKey };
                return true;

            // Relational operators do NOT partition: wrap, never invert.
            case MongoBinaryOperator.LessThan:
            case MongoBinaryOperator.LessThanOrEqual:
            case MongoBinaryOperator.GreaterThan:
            case MongoBinaryOperator.GreaterThanOrEqual:
                negated = new MongoUnaryExpression(MongoUnaryOperator.Not, comparison);
                return true;

            default:
                negated = null;
                return false;
        }
    }

    /// <summary>
    /// <paramref name="comparison"/> with the opposite operator, or <see langword="null"/> if it is not a comparison. The exact
    /// complement only for a comparison that partitions every document; otherwise see <see cref="TryNegateComparison"/>.
    /// </summary>
    internal static MongoBinaryExpression? Invert(MongoBinaryExpression comparison)
    {
        MongoBinaryOperator? inverted = comparison.Operator switch
        {
            MongoBinaryOperator.GreaterThan => MongoBinaryOperator.LessThanOrEqual,
            MongoBinaryOperator.GreaterThanOrEqual => MongoBinaryOperator.LessThan,
            MongoBinaryOperator.LessThan => MongoBinaryOperator.GreaterThanOrEqual,
            MongoBinaryOperator.LessThanOrEqual => MongoBinaryOperator.GreaterThan,
            MongoBinaryOperator.Equal => MongoBinaryOperator.NotEqual,
            MongoBinaryOperator.NotEqual => MongoBinaryOperator.Equal,
            _ => null
        };

        return inverted is null ? null : new MongoBinaryExpression(inverted.Value, comparison.Left, comparison.Right)
            { ComparesEntityKey = comparison.ComparesEntityKey };
    }

    // inAggregationContext is true only inside a MongoQuantifierExpression.ElementPredicate (rendered in the
    // quantifier's $map). It structurally confines the non-query-native comparison case to that recursion, even if
    // the query-dialect classifier is later widened.
    private static bool TryNegateCore(
        MongoExpression node, [NotNullWhen(true)] out MongoExpression? negated, bool inAggregationContext)
    {
        negated = null;

        switch (node)
        {
            // De Morgan; a declining child declines the whole tree. Must not be Not(conjunction): the server
            // rejects { $not: { $or: [...] } }.
            case MongoBinaryExpression { Operator: MongoBinaryOperator.AndAlso } and:
            {
                if (!TryNegateCore(and.Left, out var left, inAggregationContext)
                    || !TryNegateCore(and.Right, out var right, inAggregationContext))
                    return false;
                negated = new MongoBinaryExpression(MongoBinaryOperator.OrElse, left, right);
                return true;
            }

            case MongoBinaryExpression { Operator: MongoBinaryOperator.OrElse } or:
            {
                if (!TryNegateCore(or.Left, out var left, inAggregationContext)
                    || !TryNegateCore(or.Right, out var right, inAggregationContext))
                    return false;
                negated = new MongoBinaryExpression(MongoBinaryOperator.AndAlso, left, right);
                return true;
            }

            // The IsQueryNativeComparison guard is redundant given TryNegate's gate, but kept because getting this
            // case wrong is silent wrong data.
            case MongoBinaryExpression comparison
                when MongoQueryLanguageRenderer.IsQueryNativeComparison(comparison)
                     || MongoQueryLanguageRenderer.IsArrayFieldComparison(comparison):
                return TryNegateComparison(comparison, out negated);

            case MongoBinaryExpression { IsComparison: true } clockComparison when MongoClockExpression.IsReadBy(clockComparison):
                return TryNegateComparison(clockComparison, out negated);

            case MongoBinaryExpression instantComparison when MongoExpressionTranslator.ComparesStoredInstant(instantComparison):
                return TryNegateComparison(instantComparison, out negated);

            // Array-count comparison: inverted where that is exact, so that a constant threshold keeps its $exists form
            // (MongoQueryLanguageRenderer.TryRenderSizeComparison); otherwise wrapped.
            case MongoBinaryExpression { Left: MongoSizeExpression } sizeComparison:
                if (!IsInvertibleSizeComparison(sizeComparison))
                    return TryNegateComparison(sizeComparison, out negated);
                negated = Invert(sizeComparison);
                return negated is not null;

            // A count further inside the comparison (`Count + 1 > x`): no query-dialect form, so it is wrapped.
            case MongoBinaryExpression { IsComparison: true } countComparison when ReadsCount(countComparison):
                return TryNegateComparison(countComparison, out negated);

            // A string or modulo comparison: its operator form partitions too.
            case MongoBinaryExpression partitioning
                when !inAggregationContext && MongoQueryLanguageRenderer.HasPartitioningOperatorForm(partitioning):
                negated = Invert(partitioning);
                return negated is not null;

            // A non-query-native comparison (e.g. against a MongoOuterFieldExpression in a correlated quantifier's
            // ElementPredicate); same rules as above, rendered by MongoAggregationExpressionRenderer.RenderUnary.
            case MongoBinaryExpression comparison3 when inAggregationContext:
                return TryNegateComparison(comparison3, out negated);

            // Beside the complement of the exact test that implies it, the complement of a hint decides nothing either.
            case MongoIndexHintExpression hint:
                negated = new MongoUnaryExpression(MongoUnaryOperator.Not, hint);
                return true;

            // Self-negating node kinds; see TryFlipNegatedFlag.
            case var selfNegating when TryFlipNegatedFlag(selfNegating, out var flipped):
                negated = flipped;
                return true;

            // !Any(pred) = All(!pred) and vice versa: flip Kind and negate ElementPredicate (the only recursion
            // passing inAggregationContext: true).
            case MongoQuantifierExpression quantifier:
            {
                if (!TryNegateCore(quantifier.ElementPredicate, out var negatedElementPredicate, inAggregationContext: true))
                    return false;

                var negatedKind = quantifier.Kind == MongoExpressionTranslator.MongoQuantifierKind.Any
                    ? MongoExpressionTranslator.MongoQuantifierKind.All
                    : MongoExpressionTranslator.MongoQuantifierKind.Any;

                negated = new MongoQuantifierExpression(quantifier.ArrayPath, negatedElementPredicate, negatedKind);
                return true;
            }

            case MongoUnaryExpression { Operator: MongoUnaryOperator.Not } not:
                // Double negation; the operand is renderable by TryNegate's gate (a Not is admitted only over a bare
                // field or a query-native comparison).
                negated = not.Operand;
                return true;

            case MongoFieldExpression field
                when field.Property.ClrType == typeof(bool) && !field.Property.IsNullable:
                // { f: true } -> { f: { $ne: true } }; non-nullable only, mirroring the translator's bare-bool set.
                negated = new MongoUnaryExpression(MongoUnaryOperator.Not, field);
                return true;

            case MongoConstantExpression { Value: bool literalBool }:
                negated = new MongoConstantExpression(!literalBool, forSerialization: null);
                return true;

            case var condition when IsRuntimeCondition(condition):
                negated = new MongoUnaryExpression(MongoUnaryOperator.Not, condition);
                return true;

            default:
                return false;
        }
    }
}
