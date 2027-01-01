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

using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Turns the result selector of a <c>GroupBy</c> into a <c>Select</c>: <c>GroupBy(key, (k, g) =&gt; new { k, N = g.Count() })</c> becomes
/// <c>GroupBy(key).Select(g =&gt; new { k = g.Key, N = g.Count() })</c>, with or without an element selector. The two mean the same, and only the second form
/// is translated.
/// </summary>
/// <remarks>Runs before navigation expansion, which keeps the result selector inside the <c>GroupBy</c>.</remarks>
internal sealed class GroupByResultSelectorRewriter : ExpressionVisitor
{
    private static readonly GroupByResultSelectorRewriter Instance = new();

    private GroupByResultSelectorRewriter()
    {
    }

    public static Expression Rewrite(Expression query)
        => Instance.Visit(query);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = base.VisitMethodCall(node);
        if (visited is not MethodCallExpression { Method: { IsGenericMethod: true } method } call
            || method.DeclaringType != typeof(Queryable))
        {
            return visited;
        }

        var definition = method.GetGenericMethodDefinition();
        var hasElementSelector = definition == QueryableMethods.GroupByWithKeyElementResultSelector;
        if (!hasElementSelector && definition != QueryableMethods.GroupByWithKeyResultSelector)
        {
            return visited;
        }

        // The type arguments are the source, the key, the element if there is a selector for it, and the result.
        var types = method.GetGenericArguments();
        var groupBy = hasElementSelector
            ? Expression.Call(
                QueryableMethods.GroupByWithKeyElementSelector.MakeGenericMethod(types[..3]), call.Arguments[0], call.Arguments[1], call.Arguments[2])
            : Expression.Call(QueryableMethods.GroupByWithKeySelector.MakeGenericMethod(types[..2]), call.Arguments[0], call.Arguments[1]);

        var resultSelector = call.Arguments[^1].UnwrapLambdaFromQuote();
        var groupType = typeof(IGrouping<,>).MakeGenericType(types[1], hasElementSelector ? types[2] : types[0]);
        var group = Expression.Parameter(groupType, resultSelector.Parameters[1].Name);
        var body = new GroupSubstituter(resultSelector.Parameters[0], resultSelector.Parameters[1], group).Visit(resultSelector.Body);

        return Expression.Call(
            QueryableMethods.Select.MakeGenericMethod(groupType, types[^1]), groupBy, Expression.Quote(Expression.Lambda(body, group)));
    }

    private sealed class GroupSubstituter(ParameterExpression key, ParameterExpression elements, ParameterExpression group) : ExpressionVisitor
    {
        private readonly MemberExpression _groupKey = Expression.Property(group, nameof(IGrouping<object, object>.Key));

        // An operator over the elements takes the group as it is. Anywhere else the type of the expression must stay the same.
        protected override Expression VisitMethodCall(MethodCallExpression node)
            => node.Arguments.Count > 0 && node.Arguments[0] == elements && node.Object == null
                ? node.Update(null, [group, .. Visit(new List<Expression>(node.Arguments.Skip(1)).AsReadOnly())])
                : base.VisitMethodCall(node);

        protected override Expression VisitParameter(ParameterExpression node)
            => node == key ? _groupKey
                : node == elements ? Expression.Convert(group, elements.Type)
                : node;
    }
}
