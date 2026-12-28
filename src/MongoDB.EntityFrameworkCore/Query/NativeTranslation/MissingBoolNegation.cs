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
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Rewrites a condition that negates a <c>bool</c> of an optional reference, <c>!o.Customer.Active</c>, as
/// <c>o.Customer != null &amp;&amp; !o.Customer.Active</c> (#404).
/// </summary>
/// <remarks>
/// For a row without the reference the value is null, and so is its negation, so the row doesn't satisfy either of them. On the server the field is
/// missing, and <c>{ $ne: true }</c> matches that. Only a bare <c>bool</c> needs it: a comparison with null is false in C#, so its negation is true.
/// <para>
/// A negation around <c>&amp;&amp;</c> or <c>||</c> is moved in to the operands. A condition is then true exactly when C#'s lifted operators make it true.
/// That is only valid where false and null mean the same: in a filter, and in the test of a conditional. Where the negation is itself the value,
/// it becomes null (<see cref="RewriteValue"/>).
/// </para>
/// </remarks>
internal static class MissingBoolNegation
{
    /// <summary>The condition to translate instead of <paramref name="condition"/>, which is returned as it is if it has no such negation.</summary>
    public static Expression Rewrite(MongoQueryExpression mongoQ, ParameterExpression row, Expression condition)
        => mongoQ.Select.JoinScope is { } scope && row.Type.IsTransparentIdentifierType()
            ? new Rewriter(scope, row).WhenTrue(condition)
            : condition;

    /// <summary>
    /// The value to translate instead of <paramref name="value"/>: the tests of its conditionals are rewritten, and a negation that is read as a
    /// <c>bool?</c> is null without the reference. A key to sort by (<paramref name="isSortKey"/>) is always read as one.
    /// </summary>
    public static Expression RewriteValue(MongoQueryExpression mongoQ, ParameterExpression row, Expression value, bool isSortKey = false)
    {
        if (mongoQ.Select.JoinScope is not { } scope || !row.Type.IsTransparentIdentifierType())
        {
            return value;
        }

        var rewriter = new Rewriter(scope, row);
        return isSortKey && rewriter.TryGetNullableNegation(value) is { } key ? key : rewriter.Visit(value);
    }

    private sealed class Rewriter(MongoJoinScope scope, ParameterExpression row) : ExpressionVisitor
    {
        protected override Expression VisitConditional(ConditionalExpression node)
            => node.Update(WhenTrue(Visit(node.Test)), Visit(node.IfTrue), Visit(node.IfFalse));

        protected override Expression VisitUnary(UnaryExpression node)
            => node.NodeType == ExpressionType.Convert && node.Type == typeof(bool?) && TryGetNullableNegation(node.Operand) is { } negation
                ? negation
                : base.VisitUnary(node);

        // Queries and shapers inside the value have rows of their own.
        protected override Expression VisitExtension(Expression node)
            => node;

        /// <summary><c>ti.Inner == null ? null : !ti.Inner.Active</c> for <c>!ti.Inner.Active</c>.</summary>
        public Expression? TryGetNullableNegation(Expression node)
            => node is UnaryExpression { NodeType: ExpressionType.Not } not && TryGetOptionalReference(not.Operand) is { } reference
                ? Expression.Condition(
                    Expression.Equal(reference, Expression.Constant(null, reference.Type)),
                    Expression.Constant(null, typeof(bool?)),
                    Expression.Convert(node, typeof(bool?)))
                : null;

        public Expression WhenTrue(Expression node)
            => node switch
            {
                BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse, Method: null } junction
                    => junction.Update(WhenTrue(junction.Left), junction.Conversion, WhenTrue(junction.Right)),
                UnaryExpression { NodeType: ExpressionType.Not } not when not.Type == typeof(bool) && NegatesMissingBool(not.Operand)
                    => WhenFalse(not.Operand),
                _ => node
            };

        private Expression WhenFalse(Expression node)
            => node switch
            {
                BinaryExpression { NodeType: ExpressionType.AndAlso, Method: null } and
                    => Expression.OrElse(WhenFalse(and.Left), WhenFalse(and.Right)),
                BinaryExpression { NodeType: ExpressionType.OrElse, Method: null } or
                    => Expression.AndAlso(WhenFalse(or.Left), WhenFalse(or.Right)),
                UnaryExpression { NodeType: ExpressionType.Not } not when not.Type == typeof(bool) => WhenTrue(not.Operand),
                _ when TryGetOptionalReference(node) is { } reference
                    => Expression.AndAlso(
                        Expression.NotEqual(reference, Expression.Constant(null, reference.Type)), Expression.Not(node)),
                _ => Expression.Not(node)
            };

        // Whether a bool of an optional reference is among the operands that a negation of the node reaches.
        private bool NegatesMissingBool(Expression node)
            => node switch
            {
                BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse, Method: null } junction
                    => NegatesMissingBool(junction.Left) || NegatesMissingBool(junction.Right),
                UnaryExpression { NodeType: ExpressionType.Not } not when not.Type == typeof(bool) => NegatesMissingBool(not.Operand),
                _ => TryGetOptionalReference(node) is not null
            };

        // `ti.Inner` for `ti.Inner.Active`, if that join can leave it null.
        private Expression? TryGetOptionalReference(Expression node)
            => node.Type == typeof(bool)
               && node.TryGetMemberOrEFProperty(out var receiver, out _)
               && MongoTransparentScopeResolver.TryResolveScopeDepth(
                   receiver, row, MongoTransparentScopeResolver.TransparentIdentifierHops, scope.Levels.Count, out var index)
               && index > 0
               && scope.Levels[index - 1].IsLeftOuter
                ? receiver
                : null;
    }
}
