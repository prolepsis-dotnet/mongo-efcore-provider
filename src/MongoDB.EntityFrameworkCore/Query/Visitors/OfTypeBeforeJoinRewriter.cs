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
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Moves an <c>OfType</c> ahead of a join that returns the row it started from: <c>animals.Join(clinics, .., (a, c) =&gt; a).OfType&lt;Dog&gt;()</c> becomes
/// <c>animals.OfType&lt;Dog&gt;().Join(clinics, .., (d, c) =&gt; d)</c>, also past a filter or a sort between them. The two mean the same, and what follows the
/// second form reads rows of the derived type that no <c>Select</c> has closed yet.
/// </summary>
/// <remarks>
/// Runs before navigation expansion, which turns the result selector into a <c>Select</c> ahead of the <c>OfType</c>. An <c>OfType</c> after paging stays
/// where it is, because it filters the page.
/// </remarks>
internal sealed class OfTypeBeforeJoinRewriter : ExpressionVisitor
{
    private static readonly OfTypeBeforeJoinRewriter Instance = new();

    private OfTypeBeforeJoinRewriter()
    {
    }

    public static Expression Rewrite(Expression query)
        => Instance.Visit(query);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = base.VisitMethodCall(node);
        return visited is MethodCallExpression { Method: { IsGenericMethod: true } method } call
               && method.GetGenericMethodDefinition() == QueryableMethods.OfType
               && TryNarrow(call.Arguments[0], method.GetGenericArguments()[0]) is { } narrowed
            ? narrowed
            : visited;
    }

    // The source with only its rows of the type, or null if it isn't a join that returns its outer row.
    private static Expression? TryNarrow(Expression source, Type type)
    {
        if (source is not MethodCallExpression { Method: { IsGenericMethod: true } method } call)
        {
            return null;
        }

        var definition = method.GetGenericMethodDefinition();
        var types = method.GetGenericArguments();
        if (IsJoin(definition))
        {
            var result = call.Arguments[4].UnwrapLambdaFromQuote();
            var outer = result.Parameters[0];
            if (result.Body != outer || !outer.Type.IsAssignableFrom(type))
            {
                return null;
            }

            // The key of an outer join, and its row, are there without an inner row too, so this holds for a left join as well.
            var narrowed = TryNarrow(call.Arguments[0], type)
                           ?? Expression.Call(QueryableMethods.OfType.MakeGenericMethod(type), call.Arguments[0]);
            var row = Expression.Parameter(type, outer.Name);
            return Expression.Call(
                definition.MakeGenericMethod(type, types[1], types[2], type), narrowed, call.Arguments[1],
                Narrow(call.Arguments[2], type), call.Arguments[3], Expression.Quote(Expression.Lambda(row, row, result.Parameters[1])));
        }

        if (IsFilterOrSort(definition))
        {
            return types[0].IsAssignableFrom(type) && TryNarrow(call.Arguments[0], type) is { } narrowed
                ? Expression.Call(
                    definition.MakeGenericMethod([type, .. types[1..]]), narrowed, Narrow(call.Arguments[1], type))
                : null;
        }

        return IsQueryOption(method) && TryNarrow(call.Arguments[0], type) is { } rows
            ? Expression.Call(definition.MakeGenericMethod(type), [rows, .. call.Arguments.Skip(1)])
            : null;
    }

    private static bool IsJoin(MethodInfo definition)
        => definition == QueryableMethods.Join
#if EF10 || EF11
           || definition == QueryableMethods.LeftJoin
#endif
        ;

    private static bool IsFilterOrSort(MethodInfo definition)
        => definition == QueryableMethods.Where
           || definition == QueryableMethods.OrderBy || definition == QueryableMethods.OrderByDescending
           || definition == QueryableMethods.ThenBy || definition == QueryableMethods.ThenByDescending;

    // These apply to the whole query, wherever they are in it.
    private static bool IsQueryOption(MethodInfo method)
        => method.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
           && method.Name is nameof(EntityFrameworkQueryableExtensions.AsNoTracking)
               or nameof(EntityFrameworkQueryableExtensions.AsNoTrackingWithIdentityResolution)
               or nameof(EntityFrameworkQueryableExtensions.AsTracking)
               or nameof(EntityFrameworkQueryableExtensions.IgnoreAutoIncludes)
               or nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters)
               or nameof(EntityFrameworkQueryableExtensions.TagWith)
               or nameof(EntityFrameworkQueryableExtensions.TagWithCallSite);

    private static Expression Narrow(Expression argument, Type type)
    {
        var lambda = argument.UnwrapLambdaFromQuote();
        var row = Expression.Parameter(type, lambda.Parameters[0].Name);
        return Expression.Quote(
            Expression.Lambda(
                typeof(Func<,>).MakeGenericType(type, lambda.ReturnType), new RowNarrower(lambda.Parameters[0], row).Visit(lambda.Body), row));
    }

    // A member is read from the narrowed row directly, and a cast is applied to it. Anywhere else the type of the expression must stay the same.
    private sealed class RowNarrower(ParameterExpression row, ParameterExpression narrowed) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
            => node.Expression == row ? node.Update(narrowed) : base.VisitMember(node);

        protected override Expression VisitUnary(UnaryExpression node)
            => node.Operand == row && node is { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Method: null }
                ? node.Type == narrowed.Type ? narrowed : node.Update(narrowed)
                : base.VisitUnary(node);

        protected override Expression VisitParameter(ParameterExpression node)
            => node == row ? Expression.Convert(narrowed, row.Type) : node;
    }
}
