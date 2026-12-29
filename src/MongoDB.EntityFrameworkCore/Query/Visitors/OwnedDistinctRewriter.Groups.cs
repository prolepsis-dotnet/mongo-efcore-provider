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
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

// GroupBy over the rows (#183): `Rows(s).GroupBy(k).Select(g => g.Max(r => r.City))` groups the documents, `GroupBy(k of s).Select(g => g.Max(o => s(o).City))`, the
// form that navigation expansion gives to a GroupBy after a Select. An element selector wouldn't do: navigation expansion removes them, so the translator reads none.
internal sealed partial class OwnedDistinctRewriter
{
    private static readonly HashSet<string> ElementOperators =
    [
        nameof(Queryable.Where), nameof(Queryable.OrderBy), nameof(Queryable.OrderByDescending), nameof(Queryable.ThenBy), nameof(Queryable.ThenByDescending)
    ];

    private static readonly HashSet<string> ElementTerminals =
    [
        nameof(Queryable.Count), nameof(Queryable.LongCount), nameof(Queryable.Any), nameof(Queryable.All), nameof(Queryable.Sum), nameof(Queryable.Average),
        nameof(Queryable.Min), nameof(Queryable.Max)
    ];

    // The groups that `node` is, as groups of documents and the selector that gives an element.
    private (Expression Groups, LambdaExpression Element)? TryRewriteGroups(Expression node)
    {
        if (node is not MethodCallExpression { Method.IsGenericMethod: true, Arguments: [var first, ..] } call || call.Method.DeclaringType != typeof(Queryable))
        {
            return null;
        }

        var definition = call.Method.GetGenericMethodDefinition();
        if (definition == QueryableMethods.GroupByWithKeySelector)
        {
            if (TryRewrite(first) is not var (rows, values))
            {
                return null;
            }

            var key = Compose(call.Arguments[1].UnwrapLambdaFromQuote(), values);
            return (Expression.Call(definition.MakeGenericMethod(values.Parameters[0].Type, key.ReturnType), rows, Expression.Quote(key)), values);
        }

        return (LambdaOperators.Contains(definition) || definition == QueryableMethods.Take || definition == QueryableMethods.Skip)
               && TryRewriteGroups(first) is var (groups, element)
               && TryApplyToGroups(call, groups, element) is { } applied
            ? (applied, element)
            : null;
    }

    // `call`, an operator over groups of rows, over the groups of the documents, or null if it reads or returns the groups themselves.
    private MethodCallExpression? TryApplyToGroups(MethodCallExpression call, Expression groups, LambdaExpression element)
    {
        if (!call.Method.IsGenericMethod || call.Method.DeclaringType != typeof(Queryable))
        {
            return null;
        }

        var arguments = new List<Expression> { groups };
        foreach (var argument in call.Arguments.Skip(1))
        {
            if (argument.NodeType != ExpressionType.Quote)
            {
                // The other sequence of a join or a set operation.
                if (typeof(IQueryable).IsAssignableFrom(argument.Type))
                {
                    return null;
                }

                arguments.Add(argument);
                continue;
            }

            var lambda = argument.UnwrapLambdaFromQuote();
            if (lambda.Parameters is not [var group])
            {
                return null;
            }

            var reader = new GroupReader(this, group, Expression.Parameter(groups.Type.GetGenericArguments()[0], group.Name), element);
            var body = reader.Visit(lambda.Body);
            if (reader.Failed)
            {
                return null;
            }

            arguments.Add(Expression.Quote(Expression.Lambda(body, reader.Group)));
        }

        var definition = call.Method.GetGenericMethodDefinition();
        var types = call.Method.GetGenericArguments();
        var keepsGroups = LambdaOperators.Contains(definition) || definition == QueryableMethods.Take || definition == QueryableMethods.Skip;

        // A method that returns the groups, or one of them, does so with the type of the documents, which only TryRewriteGroups expects.
        if (!keepsGroups && ReturnsGroups(call.Type, types[0]))
        {
            return null;
        }

        types[0] = groups.Type.GetGenericArguments()[0];
        return Expression.Call(definition.MakeGenericMethod(types), arguments);
    }

    private static bool ReturnsGroups(Type type, Type group)
        => type == group || type.IsGenericType && type.GetGenericArguments().Any(argument => ReturnsGroups(argument, group));

    // Reads a group of documents where a lambda reads a group of rows.
    private sealed class GroupReader(OwnedDistinctRewriter rewriter, ParameterExpression rows, ParameterExpression group, LambdaExpression element)
        : ExpressionVisitor
    {
        private bool _inElementLambda;

        public ParameterExpression Group => group;

        // The group is read as a whole, or for each of its elements (`g.Where(r => g.Count(x => x.City == r.City) > 1)`): both lambdas would get the one
        // parameter of the selector.
        public bool Failed { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Failed |= node == rows;
            return node;
        }

        protected override Expression VisitMember(MemberExpression node)
            => node.Expression == rows && node.Member.Name == nameof(IGrouping<object, object>.Key)
                ? Expression.Property(group, node.Member.Name)
                : base.VisitMember(node);

        protected override Expression VisitExtension(Expression node)
            => node is ShapedQueryExpression ? node : base.VisitExtension(node);

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (TryReadElements(node) is var (elements, selector))
            {
                return Select(elements, rewriter.AddIncludes(selector));
            }

            if (!IsSequenceMethod(node) || TryReadElements(node.Arguments[0]) is not var (source, values))
            {
                return base.VisitMethodCall(node);
            }

            if (ElementTerminals.Contains(node.Method.Name))
            {
                if (node.Arguments.Count == 2)
                {
                    return Apply(node, source, values);
                }

                // How many there are doesn't depend on what is selected.
                if (node.Method.Name is nameof(Queryable.Count) or nameof(Queryable.LongCount) or nameof(Queryable.Any))
                {
                    return Expression.Call(node.Method.GetGenericMethodDefinition().MakeGenericMethod(values.Parameters[0].Type), source);
                }
            }

            return node.Update(null, node.Arguments.Skip(1).Select(argument => Visit(argument)).Prepend(Select(source, rewriter.AddIncludes(values))));
        }

        private static bool IsSequenceMethod(MethodCallExpression node)
            => node.Arguments.Count > 0
               && node.Method.IsGenericMethod
               && (node.Method.DeclaringType == typeof(Queryable) || node.Method.DeclaringType == typeof(Enumerable));

        // Elements of the group, as documents and the selector that gives the values of each.
        private (Expression Source, LambdaExpression Selector)? TryReadElements(Expression node)
        {
            if (node == rows)
            {
                Failed |= _inElementLambda;
                return (group, element);
            }

            if (node is not MethodCallExpression call || !IsSequenceMethod(call) || TryReadElements(call.Arguments[0]) is not var (source, selector))
            {
                return null;
            }

            var name = call.Method.Name;
            if (name == nameof(Queryable.Select) && Lambda(call) is { Parameters.Count: 1 } select)
            {
                return (source, ComposeElement(select, selector));
            }

            if (ElementOperators.Contains(name) && call.Arguments.Count == 2 && Lambda(call) is { Parameters.Count: 1 })
            {
                return (Apply(call, source, selector), selector);
            }

            return name is nameof(Queryable.AsQueryable) or nameof(Queryable.Take) or nameof(Queryable.Skip) or nameof(Queryable.Reverse)
                   && call.Method.GetGenericArguments().Length == 1
                ? (Expression.Call(
                    call.Method.GetGenericMethodDefinition().MakeGenericMethod(selector.Parameters[0].Type),
                    call.Arguments.Skip(1).Select(argument => Visit(argument)).Prepend(source)), selector)
                : null;
        }

        private static LambdaExpression? Lambda(MethodCallExpression call)
            => call.Arguments.Count == 2 ? call.Arguments[1] as LambdaExpression ?? (call.Arguments[1] as UnaryExpression)?.Operand as LambdaExpression : null;

        private MethodCallExpression Apply(MethodCallExpression call, Expression source, LambdaExpression selector)
        {
            var types = call.Method.GetGenericArguments();
            types[0] = selector.Parameters[0].Type;
            var lambda = ComposeElement(Lambda(call)!, selector);
            return Expression.Call(call.Method.GetGenericMethodDefinition().MakeGenericMethod(types), source, Quoted(call, lambda));
        }

        private LambdaExpression ComposeElement(LambdaExpression lambda, LambdaExpression selector)
        {
            var outer = _inElementLambda;
            _inElementLambda = true;
            var visited = (LambdaExpression)Visit(lambda);
            _inElementLambda = outer;
            if (Failed)
            {
                // What is made of it is dropped.
                return Expression.Lambda(Expression.Default(lambda.ReturnType), selector.Parameters);
            }

            var composed = Compose(visited, selector);

            // A list that is the whole result becomes a query over the stored one, which the types of the operators around it don't allow.
            Failed |= composed.ReturnType != lambda.ReturnType;
            return composed;
        }

        private static Expression Quoted(MethodCallExpression call, LambdaExpression lambda)
            => call.Method.DeclaringType == typeof(Queryable) ? Expression.Quote(lambda) : lambda;

        private static Expression Select(Expression source, LambdaExpression selector)
            => selector.Body == selector.Parameters[0]
                ? source
                : typeof(IQueryable).IsAssignableFrom(source.Type)
                    ? CreateSelect(source, selector)
                    : Expression.Call(EnumerableMethods.Select.MakeGenericMethod(selector.Parameters[0].Type, selector.ReturnType), source, selector);
    }
}
