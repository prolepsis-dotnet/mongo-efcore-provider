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
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Rewrites a condition that negates a <c>bool</c> of an optional reference, <c>!o.Customer.Active</c>, as
/// <c>o.Customer != null &amp;&amp; !o.Customer.Active</c> (#404).
/// </summary>
/// <remarks>
/// For a row without the reference the value is null, and so is its negation, so the row doesn't satisfy either of them. On the server the field is
/// missing: it counts as false, and its negation as true. Only a <c>bool</c> needs it: a comparison with null is false in C#, so its negation is true.
/// <c>o.Customer.Score.HasValue</c> is such a comparison (#561).
/// <para>
/// C#'s lifted operators say what a larger condition is, so one that can be null is asked two questions: when it is true, and when it is false.
/// A filter and the test of a conditional need only the first. Where the condition is itself the value, it is null if neither holds
/// (<see cref="RewriteValue"/>).
/// </para>
/// <para>
/// Only a missing reference counts. For a customer without the optional owned <c>Address</c>, <c>!o.Customer.Address.Verified</c> is what
/// <c>!c.Address.Verified</c> is for that customer.
/// </para>
/// </remarks>
internal static class MissingBoolNegation
{
    /// <summary>The condition to translate instead of <paramref name="condition"/>, which is returned as it is if the server would read it correctly.</summary>
    public static Expression Rewrite(MongoQueryExpression mongoQ, ParameterExpression row, Expression condition)
        => TryGetOptionalReferences(mongoQ, row, out var isOptionalReference)
            ? new Rewriter(isOptionalReference).WhenTrue(condition)
            : condition;

    /// <summary>
    /// The same for a filter whose references each have a parameter, of which <paramref name="optionalReferences"/> can be missing: a filter on an
    /// included collection.
    /// </summary>
    public static Expression Rewrite(IReadOnlyCollection<ParameterExpression> optionalReferences, Expression condition)
        => optionalReferences.Count > 0
            ? new Rewriter(receiver => receiver is ParameterExpression reference && optionalReferences.Contains(reference)).WhenTrue(condition)
            : condition;

    /// <summary>
    /// The value to translate instead of <paramref name="value"/>: the tests of its conditionals are rewritten, and a condition that is read as a
    /// <c>bool?</c> is null where a missing reference makes it so. A key to sort by (<paramref name="isSortKey"/>) is always read as one.
    /// </summary>
    public static Expression RewriteValue(MongoQueryExpression mongoQ, ParameterExpression row, Expression value, bool isSortKey = false)
    {
        if (!TryGetOptionalReferences(mongoQ, row, out var isOptionalReference))
        {
            return value;
        }

        var rewriter = new Rewriter(isOptionalReference);
        return isSortKey && rewriter.TryGetNullableValue(value) is { } key ? key : rewriter.Visit(value);
    }

    /// <summary>
    /// Whether <paramref name="value"/> is what <see cref="RewriteValue"/> makes of a condition that can be null but is read as a <c>bool</c>: there is
    /// no value to return for null.
    /// </summary>
    public static bool IsNullableValueReadAsBool(Expression value)
        => value is UnaryExpression { NodeType: ExpressionType.Convert, Operand: ConditionalExpression conditional }
           && value.Type == typeof(bool)
           && conditional.Type == typeof(bool?);

    // Which expressions are a document that a row can lack: `ti.Inner` of a left join, or the row itself after a Distinct over that document.
    private static bool TryGetOptionalReferences(
        MongoQueryExpression mongoQ, ParameterExpression row, [NotNullWhen(true)] out Func<Expression, bool>? isOptionalReference)
    {
        isOptionalReference = null;
        var scope = mongoQ.Select.UnwindSources.Count > 0 ? NativeJoinScopeTranslator.TryGetRowScope(mongoQ) : mongoQ.Select.JoinScope;
        if (scope is null || !scope.Levels.Any(l => l.IsLeftOuter))
        {
            return false;
        }

        if (row.Type.IsTransparentIdentifierType())
        {
            isOptionalReference = receiver
                => MongoTransparentScopeResolver.TryResolveScopeDepth(
                       receiver, row, MongoTransparentScopeResolver.TransparentIdentifierHops, scope.Levels.Count, out var index)
                   && index > 0
                   && scope.Levels[index - 1].IsLeftOuter;
            return true;
        }

        if (mongoQ.Select is { HasPostJoinDistinct: true, BareJoinEntityLeaf: (var lookup, true) }
            && scope.Levels.Any(l => l.IsLeftOuter && l.InnerPrefix == lookup.As))
        {
            isOptionalReference = receiver => receiver == row;
            return true;
        }

        return false;
    }

    private sealed class Rewriter(Func<Expression, bool> isOptionalReference) : ExpressionVisitor
    {
        // What is visited is a value. A condition goes to WhenTrue.
        protected override Expression VisitConditional(ConditionalExpression node)
            => node.Update(WhenTrue(node.Test), Visit(node.IfTrue), Visit(node.IfFalse));

        protected override Expression VisitLambda<T>(Expression<T> node)
            => node.ReturnType == typeof(bool) ? node.Update(WhenTrue(node.Body), node.Parameters) : base.VisitLambda(node);

        protected override Expression VisitUnary(UnaryExpression node)
        {
            // Boxed for a text, `"r" + !ti.Inner.Active`, it can be null too (#589).
            if (node.NodeType == ExpressionType.Convert
                && (node.Type == typeof(bool?) || node.Type == typeof(object))
                && TryGetNullableValue(node.Operand) is { } nullable)
            {
                return node.Type == typeof(bool?) ? nullable : Expression.Convert(nullable, node.Type);
            }

            // NativeJoinScopeProjectionBinder makes a value of `!ti.Inner.Active` null without the reference.
            return TryGetNegated(node, out var operand)
                ? TryGetOptionalReference(operand) is null ? VisitBoolValue(node) : node
                : base.VisitUnary(node);
        }

        protected override Expression VisitBinary(BinaryExpression node)
            => IsAnd(node) || IsOr(node) || IsExclusiveOr(node) || IsBoolEquality(node) ? VisitBoolValue(node) : base.VisitBinary(node);

        // Queries and shapers inside the value have rows of their own.
        protected override Expression VisitExtension(Expression node)
            => node;

        private Expression VisitBoolValue(Expression node)
            => TryGetNullableValue(node) is { } nullable ? Expression.Convert(nullable, typeof(bool)) : WhenTrue(node);

        /// <summary>
        /// The <c>bool?</c> value of a condition that is null for some rows without a reference: <c>ti.Inner == null ? null : !ti.Inner.Active</c>.
        /// <see langword="null"/> for any other, and for a <c>bool</c> of the reference itself, which is read as null already.
        /// </summary>
        public Expression? TryGetNullableValue(Expression node)
        {
            if (!CanBeNull(node) || TryGetOptionalReference(node) is not null)
            {
                return null;
            }

            var unknown = Expression.Constant(null, typeof(bool?));
            return TryGetNegated(node, out var operand) && TryGetOptionalReference(operand) is { } reference
                ? Expression.Condition(IsMissing(reference), unknown, Expression.Convert(node, typeof(bool?)))
                : Expression.Condition(
                    WhenTrue(node),
                    Expression.Constant(true, typeof(bool?)),
                    Expression.Condition(WhenFalse(node), Expression.Constant(false, typeof(bool?)), unknown));
        }

        /// <summary>When a condition is true: neither false nor null.</summary>
        public Expression WhenTrue(Expression node)
        {
            switch (node)
            {
                case BinaryExpression junction when IsAnd(junction) || IsOr(junction):
                    return junction.Update(WhenTrue(junction.Left), junction.Conversion, WhenTrue(junction.Right));

                case BinaryExpression exclusiveOr when IsExclusiveOr(exclusiveOr) && (CanBeNull(exclusiveOr) || IsMisread(exclusiveOr)):
                    return Expression.OrElse(
                        Expression.AndAlso(WhenTrue(exclusiveOr.Left), WhenFalse(exclusiveOr.Right)),
                        Expression.AndAlso(WhenFalse(exclusiveOr.Left), WhenTrue(exclusiveOr.Right)));

                case BinaryExpression equality when IsBoolEquality(equality) && IsMisread(equality):
                    return WhenEqual(equality.Left, equality.Right, equality.NodeType == ExpressionType.Equal);

                case ConditionalExpression conditional:
                    return conditional.Update(WhenTrue(conditional.Test), WhenTrue(conditional.IfTrue), WhenTrue(conditional.IfFalse));

                case var _ when TryGetNegated(node, out var operand) && (CanBeNull(operand) || IsMisread(operand)):
                    return WhenFalse(operand);

                case var _ when TryGetNegated(node, out var operand):
                    return ((UnaryExpression)node).Update(WhenTrue(operand));

                case var _ when TryDistributeMember(node, out var distributed):
                    return WhenTrue(distributed);

                default:
                    return VisitOperands(node);
            }
        }

        // When a condition is false: neither true nor null.
        private Expression WhenFalse(Expression node)
        {
            switch (node)
            {
                case BinaryExpression conjunction when IsAnd(conjunction):
                    return Expression.OrElse(WhenFalse(conjunction.Left), WhenFalse(conjunction.Right));

                case BinaryExpression disjunction when IsOr(disjunction):
                    return Expression.AndAlso(WhenFalse(disjunction.Left), WhenFalse(disjunction.Right));

                case BinaryExpression exclusiveOr when IsExclusiveOr(exclusiveOr) && (CanBeNull(exclusiveOr) || IsMisread(exclusiveOr)):
                    return Expression.OrElse(
                        Expression.AndAlso(WhenTrue(exclusiveOr.Left), WhenTrue(exclusiveOr.Right)),
                        Expression.AndAlso(WhenFalse(exclusiveOr.Left), WhenFalse(exclusiveOr.Right)));

                case BinaryExpression equality when IsBoolEquality(equality) && IsMisread(equality):
                    return WhenEqual(equality.Left, equality.Right, equality.NodeType != ExpressionType.Equal);

                case ConditionalExpression conditional:
                    return conditional.Update(WhenTrue(conditional.Test), WhenFalse(conditional.IfTrue), WhenFalse(conditional.IfFalse));

                case var _ when TryGetNegated(node, out var operand):
                    return WhenTrue(operand);

                case var _ when TryDistributeMember(node, out var distributed):
                    return WhenFalse(distributed);

                case var _ when TryGetOptionalReference(node) is { } reference:
                    return Expression.AndAlso(Expression.Not(IsMissing(reference)), Expression.Not(node));

                default:
                    return Expression.Not(VisitOperands(node));
            }
        }

        // `left == right`, or `!=`, where null equals only null. A bool of the reference itself is compared correctly as it is.
        private Expression WhenEqual(Expression left, Expression right, bool isEqual)
        {
            // `!x == !y` is `x == y`, and `!x == y` is `x == !y`, null included.
            if (TryGetNegated(left, out var negatedLeft) && TryGetNegated(right, out var negatedRight))
            {
                return WhenEqual(negatedLeft, negatedRight, isEqual);
            }

            if (IsReadCorrectly(left) && IsReadCorrectly(right))
            {
                return isEqual ? Expression.Equal(left, right) : Expression.NotEqual(left, right);
            }

            var bothTrue = Expression.AndAlso(WhenTrue(left), WhenTrue(right));
            var bothFalse = Expression.AndAlso(WhenFalse(left), WhenFalse(right));
            Expression equal = Expression.OrElse(bothTrue, bothFalse);
            if (CanBeNull(left) && CanBeNull(right))
            {
                equal = Expression.OrElse(equal, Expression.AndAlso(WhenNull(left), WhenNull(right)));
            }

            return isEqual ? equal : Expression.Not(equal);
        }

        private Expression WhenNull(Expression node)
            => TryGetOptionalReference(TryGetNegated(node, out var operand) ? operand : node) is { } reference
                ? IsMissing(reference)
                : Expression.Not(Expression.OrElse(WhenTrue(node), WhenFalse(node)));

        private bool IsReadCorrectly(Expression operand)
            => TryGetOptionalReference(operand) is not null || !CanBeNull(operand) && !IsMisread(operand);

        // Whether a missing reference can make a condition null.
        private bool CanBeNull(Expression node)
            => node switch
            {
                BinaryExpression binary when IsAnd(binary) || IsOr(binary) || IsExclusiveOr(binary)
                    => CanBeNull(binary.Left) || CanBeNull(binary.Right),
                ConditionalExpression conditional when conditional.Type == typeof(bool)
                    => CanBeNull(conditional.IfTrue) || CanBeNull(conditional.IfFalse),
                _ when TryGetNegated(node, out var operand) => CanBeNull(operand),
                _ when TryDistributeMember(node, out var distributed) => CanBeNull(distributed),
                _ => TryGetOptionalReference(node) is not null
            };

        // Whether the server can take a condition for true when it isn't, or the other way around: a missing value counts as false there.
        private bool IsMisread(Expression node)
            => node switch
            {
                BinaryExpression binary when IsAnd(binary) || IsOr(binary) => IsMisread(binary.Left) || IsMisread(binary.Right),
                BinaryExpression binary when IsExclusiveOr(binary)
                    => CanBeNull(binary) || IsMisread(binary.Left) || IsMisread(binary.Right),
                BinaryExpression binary when IsBoolEquality(binary) => !IsReadCorrectly(binary.Left) || !IsReadCorrectly(binary.Right),
                ConditionalExpression conditional when conditional.Type == typeof(bool)
                    => IsMisread(conditional.Test) || IsMisread(conditional.IfTrue) || IsMisread(conditional.IfFalse),
                _ when TryGetNegated(node, out var operand) => CanBeNull(operand) || IsMisread(operand),
                _ => false
            };

        // The conditionals inside a comparison or a call have tests of their own.
        private Expression VisitOperands(Expression node)
            => node switch
            {
                BinaryExpression binary => base.VisitBinary(binary),
                UnaryExpression unary => base.VisitUnary(unary),
                _ => Visit(node)
            };

        /// <summary>The document that a <c>bool</c> is read from, directly, through a cast or in an embedded object, if a row can lack it.</summary>
        private Expression? TryGetOptionalReference(Expression node)
        {
            if (node.Type != typeof(bool) || IsHasValue(node))
            {
                return null;
            }

            var current = node;
            while (current.TryGetMemberOrEFProperty(out var receiver, out _) && receiver is not null)
            {
                // EF8 and EF9 read a value of a joined entity through the Includes of its owned types.
                current = NativeJoinScopeProjectionBinder.RemoveEmbeddedIncludes(MemberOwnerType.StripCasts(receiver)!);
                if (isOptionalReference(current))
                {
                    return current;
                }
            }

            return null;
        }

        // False without the reference, not null: it is `x.Score != null`.
        private static bool IsHasValue(Expression node)
            => node is MemberExpression { Member.Name: nameof(Nullable<int>.HasValue), Expression: { } nullable }
               && Nullable.GetUnderlyingType(nullable.Type) is not null;

        // `(a ? b : c).Active` as `a ? b.Active : c.Active`.
        private static bool TryDistributeMember(Expression node, [NotNullWhen(true)] out ConditionalExpression? distributed)
        {
            distributed = node is MemberExpression { Expression: { } receiver } member
                && node.Type == typeof(bool)
                && MemberOwnerType.StripCasts(receiver) is ConditionalExpression { Type.IsValueType: false } conditional
                    ? Expression.Condition(
                        conditional.Test,
                        Expression.MakeMemberAccess(ConvertTo(conditional.IfTrue, receiver.Type), member.Member),
                        Expression.MakeMemberAccess(ConvertTo(conditional.IfFalse, receiver.Type), member.Member))
                    : null;
            return distributed is not null;

            static Expression ConvertTo(Expression expression, Type type)
                => expression.Type == type ? expression : Expression.Convert(expression, type);
        }

        private static BinaryExpression IsMissing(Expression reference)
            => Expression.Equal(reference, Expression.Constant(null, reference.Type));

        private static bool TryGetNegated(Expression node, [NotNullWhen(true)] out Expression? operand)
        {
            operand = node is UnaryExpression { NodeType: ExpressionType.Not, Method: null } not && not.Type == typeof(bool) ? not.Operand : null;
            return operand is not null;
        }

        private static bool IsAnd(BinaryExpression node)
            => node.NodeType is ExpressionType.AndAlso or ExpressionType.And && HasBoolOperands(node);

        private static bool IsOr(BinaryExpression node)
            => node.NodeType is ExpressionType.OrElse or ExpressionType.Or && HasBoolOperands(node);

        private static bool IsExclusiveOr(BinaryExpression node)
            => node.NodeType == ExpressionType.ExclusiveOr && HasBoolOperands(node);

        private static bool IsBoolEquality(BinaryExpression node)
            => node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && HasBoolOperands(node);

        private static bool HasBoolOperands(BinaryExpression node)
            => node.Method is null && node.Left.Type == typeof(bool) && node.Right.Type == typeof(bool);
    }
}
