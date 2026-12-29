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

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Leaves out a <c>Distinct</c> that makes no difference, because a <c>Distinct</c>, <c>Max</c> or <c>Min</c> follows it, with nothing but <c>Select</c> and
/// <c>Where</c> in between: <c>Select(x => x.Country).Distinct().Select(c => c.Length).Distinct()</c>. Those give the same result however often a row occurs.
/// The translator can't read values that are computed after a <c>Distinct</c> in a further operator (#475).
/// </summary>
/// <remarks>
/// Not across paging, which counts the rows, and not if a lambda can give different values for rows that are equal (<see cref="EqualRowsDiffer"/>).
/// Before navigation expansion, which then makes one projection of the <c>Select</c>s.
/// </remarks>
internal sealed class RedundantDistinctRemover : ExpressionVisitor
{
    public static Expression Remove(Expression query)
        => new RedundantDistinctRemover().Visit(query);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = (MethodCallExpression)base.VisitMethodCall(node);
        if (!visited.Method.IsGenericMethod || visited.Method.DeclaringType != typeof(Queryable))
            return visited;

        var definition = visited.Method.GetGenericMethodDefinition();
        Expression? source = null;
        if (definition == QueryableMethods.Distinct)
        {
            source = WithoutDistinct(visited.Arguments[0], isRefusedWithIt: true);
        }
        else if (definition == QueryableMethods.MaxWithoutSelector || definition == QueryableMethods.MinWithoutSelector)
        {
            source = WithoutDistinct(visited.Arguments[0], isRefusedWithIt: false);
        }
        else if ((definition == QueryableMethods.MaxWithSelector || definition == QueryableMethods.MinWithSelector)
                 && !EqualRowsDiffer.In(visited.Arguments[1]))
        {
            source = WithoutDistinct(visited.Arguments[0], IsScalar(visited.Arguments[1].UnwrapLambdaFromQuote().Parameters[0].Type));
        }

        return source is null ? visited : visited.Update(null, [source, .. visited.Arguments.Skip(1)]);
    }

    // A selector over the members of a row is translated after a Distinct, but not one over a row that is a single value.
    private static bool IsScalar(Type row)
        => row == typeof(string) || row.IsValueType && !typeof(ITuple).IsAssignableFrom(row);

    // `source` without the last Distinct in it, or null if there is none that can go. It goes only if the query is refused with it, because some of
    // what follows is translated over the rows of a Distinct and not over a projection (the members of a tuple, a row compared with another).
    private static Expression? WithoutDistinct(Expression source, bool isRefusedWithIt)
    {
        if (source is not MethodCallExpression { Method.IsGenericMethod: true } call || call.Method.DeclaringType != typeof(Queryable))
            return null;

        var definition = call.Method.GetGenericMethodDefinition();
        if (definition == QueryableMethods.Distinct)
            return isRefusedWithIt ? call.Arguments[0] : null;

        return (definition == QueryableMethods.Select || definition == QueryableMethods.Where)
               && !EqualRowsDiffer.In(call.Arguments[1])
               && WithoutDistinct(call.Arguments[0], isRefusedWithIt || definition == QueryableMethods.Select) is { } inner
            ? call.Update(null, [inner, call.Arguments[1]])
            : null;
    }

    /// <summary>
    /// Finds what can give different values for two rows that are equal: what tells <c>1.0m</c> from <c>1.00m</c>, <c>0.0</c> from <c>-0.0</c>, or one
    /// instant from the same instant with another offset. The first <c>Distinct</c> keeps one of such rows.
    /// </summary>
    /// <remarks>A call that gives another value each time is refused in every mode (<see cref="NonDeterministicCalls"/>).</remarks>
    private sealed class EqualRowsDiffer : ExpressionVisitor
    {
        private bool _found;

        public static bool In(Expression lambda)
        {
            var finder = new EqualRowsDiffer();
            finder.Visit(lambda);
            return finder._found;
        }

        public override Expression? Visit(Expression? node)
            => _found ? node : base.Visit(node);

        protected override Expression VisitMember(MemberExpression node)
        {
            _found |= node.Member.DeclaringType == typeof(DateTimeOffset) && node.Expression != null
                      && node.Member.Name is not (nameof(DateTimeOffset.UtcDateTime) or nameof(DateTimeOffset.UtcTicks));
            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            _found |= node.Method.Name == nameof(Math.Atan2)
                      || node.Method.Name is not (nameof(Equals) or nameof(IComparable.CompareTo))
                      && (node.Object is { } instance && (IsOffset(instance.Type) || HasSeveralForms(instance.Type) && node.Type == typeof(string))
                          || node.Type == typeof(string) && node.Arguments.Any(a => HasSeveralForms(a.Type)));
            return base.VisitMethodCall(node);
        }

        // To object is how a number gets into a string: `"p" + x.Price`. From a DateTimeOffset there is only a conversion to its own nullable type.
        protected override Expression VisitUnary(UnaryExpression node)
        {
            _found |= node.NodeType == ExpressionType.Convert && node.Type == typeof(object) && HasSeveralForms(node.Operand.Type);
            return base.VisitUnary(node);
        }

        private static bool IsOffset(Type type)
            => (Nullable.GetUnderlyingType(type) ?? type) == typeof(DateTimeOffset);

        private static bool HasSeveralForms(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            return type == typeof(decimal) || type == typeof(double) || type == typeof(float) || type == typeof(DateTimeOffset);
        }
    }
}
