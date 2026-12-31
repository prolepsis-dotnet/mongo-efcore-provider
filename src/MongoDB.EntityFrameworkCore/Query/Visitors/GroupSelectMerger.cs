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
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Makes one <c>Select</c> of two that follow a <c>GroupBy</c>, where an operator compares the values that the second one gives:
/// <c>GroupBy(key).Select(g =&gt; new { F = g.Key }).Select(r =&gt; r.F).Distinct()</c> becomes <c>GroupBy(key).Select(g =&gt; g.Key).Distinct()</c>.
/// The two mean the same, and only the second form is translated (#600).
/// </summary>
/// <remarks>
/// Only for rows of an anonymous type, whose members are what they were given, of which nothing but single values is read, and only to give values or anonymous
/// objects made of them. .NET compares lists and other objects by reference, and a boxed value by its type too, where a query would compare what is stored.
/// A last <c>Select</c> stays as it is: it is evaluated over the rows. Runs before navigation expansion, which merges other <c>Select</c>s but not the one
/// over the groups.
/// </remarks>
internal sealed class GroupSelectMerger : ExpressionVisitor
{
    // Not `GroupBy`, which reads the rows of an earlier one by their members, and translates fewer forms without them.
    private static readonly HashSet<string> ComparingOperators =
    [
        nameof(Queryable.Distinct), nameof(Queryable.Union), nameof(Queryable.Concat), nameof(Queryable.Intersect), nameof(Queryable.Except)
    ];

    private static readonly GroupSelectMerger Instance = new();

    private GroupSelectMerger()
    {
    }

    public static Expression Merge(Expression query)
        => Instance.Visit(query);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = base.VisitMethodCall(node);
        return visited is MethodCallExpression call
               && call.Method.DeclaringType == typeof(Queryable)
               && ComparingOperators.Contains(call.Method.Name)
            ? call.Update(null, call.Arguments.Select(MergeSelects))
            : visited;
    }

    private static Expression MergeSelects(Expression source)
    {
        if (!TryGetSelect(source, out var inner, out var second))
        {
            return source;
        }

        // Of three, the first two become one first.
        inner = MergeSelects(inner);
        if (!TryGetSelect(inner, out var groups, out var first)
            || first.Parameters[0].Type is not { IsGenericType: true } groupType
            || groupType.GetGenericTypeDefinition() != typeof(IGrouping<,>)
            || first.Body is not NewExpression row
            || !IsAnonymousObject(row)
            || !IsMadeOfValues(second.Body)
            // It may be read more than once.
            || NonDeterministicCalls.ContainsNonDeterministicCall(row)
            || !RowReadFinder.ReadsOnlyValues(second))
        {
            return source;
        }

        var body = ReplacingExpressionVisitor.Replace(second.Parameters[0], row, second.Body);
        return Expression.Call(
            QueryableMethods.Select.MakeGenericMethod(groupType, second.ReturnType),
            groups, Expression.Quote(Expression.Lambda(body, first.Parameters)));
    }

    private static bool IsAnonymousObject(NewExpression construction)
        => construction.Members is not null && construction.Type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    private static bool IsMadeOfValues(Expression result)
        => result is NewExpression construction && IsAnonymousObject(construction)
            ? construction.Arguments.All(IsMadeOfValues)
            : IsSingleValue(result.Type);

    private static bool IsSingleValue(Type type)
        => type == typeof(string)
           || type.IsValueType && !typeof(IEnumerable).IsAssignableFrom(type) && !typeof(ITuple).IsAssignableFrom(type);

    private static bool TryGetSelect(Expression expression, out Expression source, out LambdaExpression selector)
    {
        if (expression is MethodCallExpression { Method.IsGenericMethod: true } call
            && call.Method.GetGenericMethodDefinition() == QueryableMethods.Select)
        {
            source = call.Arguments[0];
            selector = call.Arguments[1].UnwrapLambdaFromQuote();
            return true;
        }

        source = expression;
        selector = null!;
        return false;
    }

    private sealed class RowReadFinder(ParameterExpression row) : ExpressionVisitor
    {
        private bool _readsOther;

        public static bool ReadsOnlyValues(LambdaExpression selector)
        {
            var finder = new RowReadFinder(selector.Parameters[0]);
            finder.Visit(selector.Body);
            return !finder._readsOther;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression != row)
            {
                return base.VisitMember(node);
            }

            _readsOther |= !IsSingleValue(node.Type);
            return node;
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            _readsOther |= node == row;
            return node;
        }
    }
}
