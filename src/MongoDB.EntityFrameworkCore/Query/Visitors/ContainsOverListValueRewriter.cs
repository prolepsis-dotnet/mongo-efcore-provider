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
using Microsoft.EntityFrameworkCore.Infrastructure; // IsEFPropertyMethod()
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites a query that ends with <c>Contains(value)</c> to <c>Where(x => x == value).Any()</c> if the values are computed from a list navigation:
/// <c>Select(c => c.Orders.Count + 1).Contains(2)</c>, or from the list of a <c>GroupJoin</c>. A <c>Distinct</c> right before it makes no difference and is
/// left out.
/// </summary>
/// <remarks>
/// Before navigation expansion, which puts the <c>Select</c> into the condition. It doesn't do that for a <c>Contains</c>, and the value is then a projection
/// that has to be read back from an earlier stage, which the translator refuses for most of what is computed from a list.
/// </remarks>
internal static class ContainsOverListValueRewriter
{
    public static Expression Rewrite(Expression query, IModel model)
    {
        if (!IsQueryable(query, QueryableMethods.Contains, out var contains) || !IsScalar(contains.Method.GetGenericArguments()[0]))
            return query;

        var source = contains.Arguments[0];
        while (IsQueryable(source, QueryableMethods.Distinct, out var distinct))
            source = distinct.Arguments[0];

        if (!IsComputedFromList(source, model))
            return query;

        var type = contains.Method.GetGenericArguments()[0];
        var element = Expression.Parameter(type, "x");
        var isItem = Expression.Lambda(Expression.Equal(element, contains.Arguments[1]), element);
        return Expression.Call(
            QueryableMethods.AnyWithoutPredicate.MakeGenericMethod(type),
            Expression.Call(QueryableMethods.Where.MakeGenericMethod(type), source, Expression.Quote(isItem)));
    }

    // Goes back through the operators that keep or project the rows, to what gives the value.
    private static bool IsComputedFromList(Expression source, IModel model)
    {
        while (source is MethodCallExpression { Method.IsGenericMethod: true } call && call.Method.DeclaringType == typeof(Queryable))
        {
            switch (call.Method.Name)
            {
                case nameof(Queryable.Select):
                    if (ListReadFinder.In(call.Arguments[1], model))
                        return true;

                    break;

                case nameof(Queryable.GroupJoin):
                    var row = call.Arguments[4].UnwrapLambdaFromQuote();
                    return ListReadFinder.In(row, model, row.Parameters[1]);

                case nameof(Queryable.Where) or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy)
                    or nameof(Queryable.ThenByDescending) or nameof(Queryable.Skip) or nameof(Queryable.Take):
                    break;

                default:
                    return false;
            }

            source = call.Arguments[0];
        }

        return false;
    }

    private static bool IsQueryable(Expression node, MethodInfo definition, out MethodCallExpression call)
    {
        call = (node as MethodCallExpression)!;
        return call is { Method.IsGenericMethod: true } && call.Method.GetGenericMethodDefinition() == definition;
    }

    // `==` means the same as Contains for these.
    private static bool IsScalar(Type type)
    {
        type = type.UnwrapNullableType();
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid)
               || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(DateOnly) || type == typeof(TimeOnly);
    }

    private sealed class ListReadFinder(IModel model, ParameterExpression? list) : ExpressionVisitor
    {
        private bool _found;

        public static bool In(Expression lambda, IModel model, ParameterExpression? list = null)
        {
            var finder = new ListReadFinder(model, list);
            finder.Visit(lambda is LambdaExpression { Body: var body } ? body : lambda.UnwrapLambdaFromQuote().Body);
            return finder._found;
        }

        public override Expression? Visit(Expression? node)
            => _found ? node : base.Visit(node);

        protected override Expression VisitParameter(ParameterExpression node)
        {
            _found |= node == list;
            return node;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            _found |= node.Expression is { } owner && IsList(owner.Type, node.Member.Name);
            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            _found |= node.Method.IsEFPropertyMethod() && node.Arguments is [var owner, ConstantExpression { Value: string name }]
                      && IsList(owner.RemoveConvert().Type, name);
            return base.VisitMethodCall(node);
        }

        private bool IsList(Type owner, string name)
            => model.FindEntityTypes(owner).Any(type => type.FindNavigation(name) is { IsCollection: true });
    }
}
