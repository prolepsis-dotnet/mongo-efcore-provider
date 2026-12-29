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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Moves an <c>OfType</c> ahead of a join that returns the row it started from: <c>animals.Join(clinics, .., (a, c) =&gt; a).OfType&lt;Dog&gt;()</c> becomes
/// <c>animals.OfType&lt;Dog&gt;().Join(clinics, .., (d, c) =&gt; d)</c>, also past a filter or a sort between them. The two mean the same, and what follows the
/// second form reads rows of the derived type that no <c>Select</c> has closed yet.
/// </summary>
/// <remarks>
/// Runs before navigation expansion, which turns the result selector into a <c>Select</c> ahead of the <c>OfType</c>. An <c>OfType</c> stays where it is
/// after paging, because it filters the page, and if the source of the join has a join of its own: between two joins hardly anything after it could be
/// translated.
/// </remarks>
internal sealed class OfTypeBeforeJoinRewriter : ExpressionVisitor
{
    private readonly IReadOnlyModel _model;

    private OfTypeBeforeJoinRewriter(IReadOnlyModel model)
        => _model = model;

    public static Expression Rewrite(Expression query, IReadOnlyModel model)
        => new OfTypeBeforeJoinRewriter(model).Visit(query);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = base.VisitMethodCall(node);
        return visited is MethodCallExpression { Method: { IsGenericMethod: true } method } call
               && method.GetGenericMethodDefinition() == QueryableMethods.OfType
               && TryNarrow(call.Arguments[0], method.GetGenericArguments()[0]) is { } narrowed
            ? narrowed
            : visited;
    }

    // The source with only its rows of the type, or null if it isn't a join that returns its outer row, or can't be rewritten.
    private Expression? TryNarrow(Expression source, Type type)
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
                           ?? (JoinFinder.HasJoin(call.Arguments[0], _model)
                               ? null
                               : Expression.Call(QueryableMethods.OfType.MakeGenericMethod(type), call.Arguments[0]));
            if (narrowed is null || TryNarrowLambda(call.Arguments[2], type) is not { } key)
            {
                return null;
            }

            var row = Expression.Parameter(type, outer.Name);
            return Expression.Call(
                definition.MakeGenericMethod(type, types[1], types[2], type), narrowed, call.Arguments[1],
                key, call.Arguments[3], Expression.Quote(Expression.Lambda(row, row, result.Parameters[1])));
        }

        if (IsFilterOrSort(definition))
        {
            return types[0].IsAssignableFrom(type) && TryNarrow(call.Arguments[0], type) is { } narrowed
                   && TryNarrowLambda(call.Arguments[1], type) is { } lambda
                ? Expression.Call(definition.MakeGenericMethod([type, .. types[1..]]), narrowed, lambda)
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

    private static Expression? TryNarrowLambda(Expression argument, Type type)
    {
        var lambda = argument.UnwrapLambdaFromQuote();
        var row = Expression.Parameter(type, lambda.Parameters[0].Name);
        var narrower = new RowNarrower(lambda.Parameters[0], row);
        var body = narrower.Visit(lambda.Body);
        return narrower.CastsToOtherType
            ? null
            : Expression.Quote(Expression.Lambda(typeof(Func<,>).MakeGenericType(type, lambda.ReturnType), body, row));
    }

    // A member is read from the narrowed row directly, and a cast is applied to it. Anywhere else the type of the expression must stay the same.
    private sealed class RowNarrower(ParameterExpression row, ParameterExpression narrowed) : ExpressionVisitor
    {
        /// <summary>Whether the row is cast to a type that no row of the narrowed type has, as in <c>!(a is Cat) || ((Cat)a).Lives &gt; 3</c>.</summary>
        public bool CastsToOtherType { get; private set; }

        protected override Expression VisitMember(MemberExpression node)
            => node.Expression == row ? node.Update(narrowed) : base.VisitMember(node);

        protected override Expression VisitUnary(UnaryExpression node)
        {
            if (!IsCastOfRow(node))
            {
                return base.VisitUnary(node);
            }

            if (!node.Type.IsInterface && !node.Type.IsAssignableFrom(narrowed.Type) && !narrowed.Type.IsAssignableFrom(node.Type))
            {
                CastsToOtherType = true;
                return node;
            }

            return node.Operand != row ? base.VisitUnary(node)
                : node.Type == narrowed.Type ? narrowed
                : node.Update(narrowed);
        }

        private bool IsCastOfRow(Expression node)
            => node is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Method: null } cast
               && (cast.Operand == row || IsCastOfRow(cast.Operand));

        protected override Expression VisitParameter(ParameterExpression node)
            => node == row ? Expression.Convert(narrowed, row.Type) : node;
    }

    /// <summary>
    /// Finds a join in the source of another: one that is written there, or one that navigation expansion will add for a reference that an operator or the
    /// query filter of the entity reads. An <c>Include</c> adds its joins at the end of the query, so it doesn't count.
    /// </summary>
    private sealed class JoinFinder(IReadOnlyModel model) : ExpressionVisitor
    {
        private bool _found;

        public static bool HasJoin(Expression source, IReadOnlyModel model)
        {
            var finder = new JoinFinder(model);
            finder.Visit(source);
            return finder._found;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
                && node.Method.Name is nameof(EntityFrameworkQueryableExtensions.Include) or nameof(EntityFrameworkQueryableExtensions.ThenInclude))
            {
                Visit(node.Arguments[0]);
                return node;
            }

            // By name, because LeftJoin and RightJoin don't exist in every version.
            _found |= node.Method.DeclaringType == typeof(Queryable)
                      && node.Method.Name is nameof(Queryable.Join) or nameof(Queryable.GroupJoin) or nameof(Queryable.SelectMany) or "LeftJoin" or "RightJoin"
                      || node.Method.IsEFPropertyMethod() && IsReference(node.Type);
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            _found |= node.Expression is not null && IsReference(node.Type);
            return base.VisitMember(node);
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is EntityQueryRootExpression { EntityType: var entityType })
            {
                foreach (var filter in GetQueryFilters(entityType.GetRootType()))
                {
                    Visit(filter.Body);
                }

                return node;
            }

            return base.VisitExtension(node);
        }

        private bool IsReference(Type type)
            => model.FindEntityType(type) is { } entityType && !entityType.IsOwned();

        private static IEnumerable<LambdaExpression> GetQueryFilters(IReadOnlyEntityType entityType)
#if EF10 || EF11
            => entityType.GetDeclaredQueryFilters().Select(f => f.Expression).OfType<LambdaExpression>();
#else
            => entityType.GetQueryFilter() is { } filter ? [filter] : [];
#endif
    }
}
