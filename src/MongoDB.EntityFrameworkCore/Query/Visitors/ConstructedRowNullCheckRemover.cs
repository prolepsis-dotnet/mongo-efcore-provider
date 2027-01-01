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
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using static MongoDB.EntityFrameworkCore.Query.Visitors.ContainsOverComputedValueRewriter.ConstructedMemberReader;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites a test for null of a row that the query constructs to a constant: in <c>Select(o => new { o.Name }).Select(r => new { r.Name, Ok = r != null })</c>
/// the row is never null.
/// </summary>
/// <remarks>
/// Before navigation expansion, where it is still known which <c>Select</c> gives the row. After it, the inner row of a left join that matched nothing is a
/// construction too. A row that comes out of a <c>DefaultIfEmpty</c>, or that a join gives to its result selector, is left alone.
/// </remarks>
internal sealed class ConstructedRowNullCheckRemover : ExpressionVisitor
{
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = (MethodCallExpression)base.VisitMethodCall(node);
        return visited.Method.DeclaringType == typeof(Queryable)
               && visited.Arguments.Count >= 2
               && visited.Arguments[1].NodeType == ExpressionType.Quote
               && visited.Arguments[1].UnwrapLambdaFromQuote() is { Parameters: [var row] } selector
               && FindRow(visited.Arguments[0], out var knowsMembers) is { } construction
               && new Remover(row, construction, knowsMembers).Visit(selector.Body) is var body && body != selector.Body
            ? visited.Update(
                null, [visited.Arguments[0], Expression.Quote(Expression.Lambda(selector.Type, body, selector.Parameters)), ..visited.Arguments.Skip(2)])
            : visited;
    }

    // What the Select or the join constructs that the rows come from. The rows of a set operation are of either construction, so their members aren't known.
    private static Expression? FindRow(Expression source, out bool knowsMembers)
    {
        knowsMembers = true;
        while (source is MethodCallExpression { Arguments: [var previous, ..] } call)
        {
            if (call.Method.DeclaringType == typeof(Queryable))
            {
                switch (call.Method.Name)
                {
                    // The last lambda of a SelectMany without a result selector gives a collection.
                    case nameof(Queryable.SelectMany) when call.Arguments.Count == 2:
                        return null;
                    case nameof(Queryable.Select) or nameof(Queryable.Join) or nameof(Queryable.GroupJoin) or nameof(Queryable.SelectMany) or "LeftJoin" or "RightJoin"
                        when call.Arguments[^1].NodeType == ExpressionType.Quote:
                        return call.Arguments[^1].UnwrapLambdaFromQuote().Body is var body
                               && (ConstructedRowMembers.TryGetTupleConstruction(body) ?? body) is var made && IsConstruction(made)
                            ? made
                            : null;
                    case nameof(Queryable.Where) or nameof(Queryable.Distinct) or nameof(Queryable.Skip) or nameof(Queryable.Take) or nameof(Queryable.OrderBy)
                        or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending) or nameof(Queryable.Reverse):
                        break;
                    case nameof(Queryable.Concat) or nameof(Queryable.Union):
                        var row = FindRow(call.Arguments[1], out _) is null ? null : FindRow(previous, out _);
                        knowsMembers = false;
                        return row;
                    default:
                        return null;
                }
            }
            else if (!OfTypeBeforeJoinRewriter.IsQueryOption(call.Method))
            {
                return null;
            }

            source = previous;
        }

        return null;
    }

    // Not `new int?()`, which is null.
    private static bool IsConstruction(Expression expression)
        => expression is NewExpression or MemberInitExpression && Nullable.GetUnderlyingType(expression.Type) is null;

    private sealed class Remover(ParameterExpression row, Expression construction, bool knowsMembers) : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
            => node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
               && FindNullTested(node) is { } tested
               && Resolve(tested) is { } resolved && IsConstruction(resolved)
                ? Expression.Constant(node.NodeType == ExpressionType.NotEqual)
                : base.VisitBinary(node);

        // The row, or what it was constructed with for a member. Null if that isn't known.
        private Expression? Resolve(Expression expression)
            => expression switch
            {
                UnaryExpression { NodeType: ExpressionType.Convert, Method: null } cast => Resolve(cast.Operand),
                ParameterExpression parameter when parameter == row => construction,
                MemberExpression { Expression: { } owner } member when knowsMembers => Resolve(owner) switch
                {
                    NewExpression { Members: { } members } anonymous when members.ToList().FindIndex(m => IsSameMember(m, member.Member)) is >= 0 and var i
                        => anonymous.Arguments[i],
                    MemberInitExpression initialized
                        => initialized.Bindings.OfType<MemberAssignment>().FirstOrDefault(b => IsSameMember(b.Member, member.Member))?.Expression,
                    _ => null
                },
                _ => null
            };
    }

    /// <summary>
    /// What the comparison compares with null, without its casts. Null if neither side is the constant, and for an operator that is written in code, which can
    /// tell a missing row from null: only the one of a record can't.
    /// </summary>
    internal static Expression? FindNullTested(BinaryExpression comparison)
    {
        return comparison.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && !HasOwnOperator(comparison)
            ? IsNull(comparison.Right) ? RemoveCasts(comparison.Left) : IsNull(comparison.Left) ? RemoveCasts(comparison.Right) : null
            : null;

        static bool IsNull(Expression side)
            => RemoveCasts(side) is ConstantExpression { Value: null };
    }

    internal static bool HasOwnOperator(BinaryExpression comparison)
        => comparison.Method is { } method && !method.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    internal static Expression RemoveCasts(Expression value)
        => value is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } cast ? RemoveCasts(cast.Operand) : value;
}
