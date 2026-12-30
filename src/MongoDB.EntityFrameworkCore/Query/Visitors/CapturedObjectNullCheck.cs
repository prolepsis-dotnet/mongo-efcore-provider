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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query.Internal;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Keeps the check in <c>p.f == null ? null : p.f.City</c> while EF Core preprocesses the query, where <c>f</c> is an object of the client that a <c>Select</c> put in
/// the row. EF Core takes the conditional for <c>p.f.City</c>, which is the same on the server. Here the member is read on the client, and throws for a null object.
/// </summary>
/// <remarks>EF Core recognizes the conditional by its null constant, so a <see cref="DefaultExpression"/> stands in for that.</remarks>
internal static class CapturedObjectNullCheck
{
    /// <summary>Hides the checks from EF Core. <paramref name="query"/> itself is returned if there are none.</summary>
    public static Expression Hide(Expression query)
    {
        var finder = new CapturedTypeFinder();
        finder.Visit(query);
        return finder.Types.Count == 0 ? query : new Hider(finder.Types).Visit(query);
    }

    /// <summary>Restores the checks that are still there after the members were evaluated, and lets EF Core remove them: these are checks of the row.</summary>
    public static Expression Restore(Expression query)
        => new NullCheckRemovingExpressionVisitor().Visit(new Restorer().Visit(query));

    private sealed class CapturedTypeFinder : ExpressionVisitor
    {
        public HashSet<Type> Types { get; } = [];

        public override Expression? Visit(Expression? node)
        {
            if (node is null || !NativeQueryParameter.TryGetQueryParameterName(node, out _))
                return base.Visit(node);

            if (!node.Type.IsValueType && node.Type != typeof(string))
                Types.Add(node.Type);

            return node;
        }
    }

    private sealed class Hider(HashSet<Type> capturedTypes) : ExpressionVisitor
    {
        protected override Expression VisitConditional(ConditionalExpression node)
        {
            var visited = (ConditionalExpression)base.VisitConditional(node);
            if (visited.Test is not BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual } test
                || (IsNull(test.Right) ? test.Left : IsNull(test.Left) ? test.Right : null) is not { } checkedObject
                || !IsReadFromCapturedObject(checkedObject))
                return visited;

            return test.NodeType == ExpressionType.Equal && IsNull(visited.IfTrue)
                ? visited.Update(visited.Test, Expression.Default(visited.IfTrue.Type), visited.IfFalse)
                : test.NodeType == ExpressionType.NotEqual && IsNull(visited.IfFalse)
                    ? visited.Update(visited.Test, visited.IfTrue, Expression.Default(visited.IfFalse.Type))
                    : visited;
        }

        // `p.f`, or something in it. By its type, since the row tells nothing else yet.
        private bool IsReadFromCapturedObject(Expression node)
        {
            for (var current = node; current is not null; current = (current as MemberExpression)?.Expression)
            {
                if (capturedTypes.Contains(current.Type))
                    return true;
            }

            return false;
        }
    }

    private sealed class Restorer : ExpressionVisitor
    {
        protected override Expression VisitConditional(ConditionalExpression node)
        {
            var visited = (ConditionalExpression)base.VisitConditional(node);
            return visited.Update(visited.Test, Restore(visited.IfTrue), Restore(visited.IfFalse));

            static Expression Restore(Expression branch)
                => branch is DefaultExpression && (!branch.Type.IsValueType || Nullable.GetUnderlyingType(branch.Type) is not null)
                    ? Expression.Constant(null, branch.Type)
                    : branch;
        }
    }

    private static bool IsNull(Expression node)
        => node is ConstantExpression { Value: null };
}
