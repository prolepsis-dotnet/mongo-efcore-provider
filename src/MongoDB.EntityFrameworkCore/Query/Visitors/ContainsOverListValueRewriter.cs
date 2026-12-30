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
using System.Runtime.CompilerServices;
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
/// that has to be read back from an earlier stage, which the translator refuses for most of what is computed from a list. Where a condition can do less than
/// a <c>Contains</c>, the query is left as it is (<see cref="CanBeCondition"/>, <see cref="NarrowsJoin"/>).
/// </remarks>
internal static class ContainsOverListValueRewriter
{
    public static Expression Rewrite(Expression query, IModel model)
    {
        if (query is not MethodCallExpression { Method.IsGenericMethod: true } contains
            || contains.Method.GetGenericMethodDefinition() != QueryableMethods.Contains
            || contains.Method.GetGenericArguments() is not [var type]
            || !IsComparedByValue(type))
        {
            return query;
        }

        var source = contains.Arguments[0];
        while (source is MethodCallExpression { Method.IsGenericMethod: true } distinct
               && distinct.Method.GetGenericMethodDefinition() == QueryableMethods.Distinct)
        {
            source = distinct.Arguments[0];
        }

        if (!IsComputedFromList(source, type, model) || NarrowsJoin.In(source, model))
            return query;

        var element = Expression.Parameter(type, "x");
        var isItem = Expression.Lambda(Expression.Equal(element, contains.Arguments[1]), element);
        return Expression.Call(
            QueryableMethods.AnyWithoutPredicate.MakeGenericMethod(type),
            Expression.Call(QueryableMethods.Where.MakeGenericMethod(type), source, Expression.Quote(isItem)));
    }

    // Follows the value back through the operators that keep or project the rows. What is beside it in a row doesn't matter.
    private static bool IsComputedFromList(Expression source, Type type, IModel model)
    {
        var row = Expression.Parameter(type, "x");
        Expression value = row;
        ParameterExpression? groupJoinList = null;
        while (source is MethodCallExpression { Method.IsGenericMethod: true } call && call.Method.DeclaringType == typeof(Queryable))
        {
            switch (call.Method.Name)
            {
                case nameof(Queryable.Select) when call.Arguments[1].UnwrapLambdaFromQuote() is { Parameters: [var selected] } selector:
                    value = ReadThrough(value, row, selector.Body);
                    row = selected;
                    break;

                case nameof(Queryable.GroupJoin) when groupJoinList is null && call.Arguments.Count == 5:
                    var result = call.Arguments[4].UnwrapLambdaFromQuote();
                    value = ReadThrough(value, row, result.Body);
                    row = result.Parameters[0];
                    groupJoinList = result.Parameters[1];
                    break;

                case nameof(Queryable.Where) or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy)
                    or nameof(Queryable.ThenByDescending) or nameof(Queryable.Skip) or nameof(Queryable.Take):
                    break;

                // A list can't be looked up after a join, in a condition or in a projection.
                case nameof(Queryable.Join) or "LeftJoin" or "RightJoin":
                    return false;

                default:
                    return IsFromList();
            }

            source = call.Arguments[0];
        }

        return IsFromList();

        bool IsFromList()
            => ListReadFinder.In(value, model, groupJoinList) && CanBeCondition.Check(value);
    }

    private static Expression ReadThrough(Expression value, ParameterExpression row, Expression selected)
        => new ConstructedMemberReader().Visit(ReplacingExpressionVisitor.Replace(row, selected, value));

    // `==` means the same as Contains for these. Not for a DateTimeOffset: a computed one is compared as the document that it is stored as, where the same
    // instant can have another offset.
    private static bool IsComparedByValue(Type type)
    {
        type = type.UnwrapNullableType();
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid)
               || type == typeof(DateTime) || type == typeof(TimeSpan) || type == typeof(DateOnly) || type == typeof(TimeOnly);
    }

    // `new { c.Name, N = c.Orders.Count }.N` is `c.Orders.Count`.
    private sealed class ConstructedMemberReader : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            var instance = Visit(node.Expression);
            var construction = instance is MemberInitExpression init ? init.NewExpression : instance as NewExpression;
            if (instance is MemberInitExpression { Bindings: var bindings }
                && bindings.OfType<MemberAssignment>().FirstOrDefault(b => b.Member.Name == node.Member.Name) is { } assignment)
            {
                return assignment.Expression;
            }

            for (var i = 0; i < construction?.Members?.Count; i++)
            {
                if (construction.Members[i].Name == node.Member.Name)
                    return construction.Arguments[i];
            }

            return node.Update(instance);
        }
    }

    private sealed class ListReadFinder(IModel model, ParameterExpression? list) : ExpressionVisitor
    {
        private bool _found;

        public static bool In(Expression value, IModel model, ParameterExpression? list = null)
        {
            var finder = new ListReadFinder(model, list);
            finder.Visit(value);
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

    /// <summary>
    /// Whether a value can be computed in a condition as well as in a projection. Not one that is read back from a constructed object, whose argument for the
    /// member isn't known (<c>new Tuple&lt;string, int&gt;(c.Name, c.Orders.Count).Item2</c>), and not a division by something computed: the server can evaluate the
    /// condition for a row that an earlier one leaves out because it would divide by zero.
    /// </summary>
    private sealed class CanBeCondition : ExpressionVisitor
    {
        private bool _can = true;

        public static bool Check(Expression value)
        {
            var visitor = new CanBeCondition();
            visitor.Visit(value);
            return visitor._can;
        }

        public override Expression? Visit(Expression? node)
        {
            _can &= node is not (NewExpression or MemberInitExpression) || IsComparedByValue(node.Type) || node.Type == typeof(DateTimeOffset);
            _can &= node is null || !typeof(ITuple).IsAssignableFrom(node.Type);
            return _can ? base.Visit(node) : node;
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            _can &= node.NodeType is not (ExpressionType.Divide or ExpressionType.Modulo) || node.Right.RemoveConvert() is ConstantExpression;
            return base.VisitBinary(node);
        }
    }

    /// <summary>
    /// Whether an <c>OfType</c> or a <c>Distinct</c> runs over the rows of a join, also of one for a reference. No condition can follow it.
    /// </summary>
    private sealed class NarrowsJoin(IModel model) : ExpressionVisitor
    {
        private bool _found;

        public static bool In(Expression source, IModel model)
        {
            var finder = new NarrowsJoin(model);
            finder.Visit(source);
            return finder._found;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            _found |= node.Method.DeclaringType == typeof(Queryable)
                      && (node.Method.Name is nameof(Queryable.OfType) or nameof(Queryable.Distinct))
                      && OfTypeBeforeJoinRewriter.JoinFinder.HasJoin(node.Arguments[0], model);
            return _found ? node : base.VisitMethodCall(node);
        }
    }
}
