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
using System.Linq.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites <c>Equals(x.Name, null)</c>, the static method with a literal null, to <c>x.Name == null</c> (#629), so that everything that is known about a
/// comparison with null applies to it. The literal is an <see cref="object"/>, which doesn't tell what it is compared with. And hides a static <c>Equals</c> of the
/// user's from EF Core, which goes by the name and makes a <c>Contains</c> of <c>list.Any(e => ByName.Equals(e, x))</c> (#697).
/// </summary>
internal sealed class EqualsNullRewriter : ExpressionVisitor
{
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node is not { Method.Name: nameof(Equals), Object: null, Arguments: [var first, var second] }
            || node.Method.DeclaringType != typeof(object))
        {
            var visited = base.VisitMethodCall(node);
            return IsEqualsOfUser(node) ? Expression.Convert(visited, typeof(bool)) : visited;
        }

        var value = IsNull(second) ? first : IsNull(first) ? second : null;
        if (value is null)
            return base.VisitMethodCall(node);

        value = Visit(value.RemoveObjectConvert());
        // A value that can't be null is null all the same if it belongs to a reference that isn't there.
        var type = value.Type.MakeNullable();
        return Expression.Equal(value.Type == type ? value : Expression.Convert(value, type), Expression.Constant(null, type));
    }

    // Has its cast already, if this runs a second time.
    protected override Expression VisitUnary(UnaryExpression node)
        => node is { NodeType: ExpressionType.Convert, Operand: MethodCallExpression call } && node.Type == typeof(bool) && IsEqualsOfUser(call)
            ? node.Update(base.VisitMethodCall(call))
            : base.VisitUnary(node);

    private static bool IsEqualsOfUser(MethodCallExpression node)
        => node is { Method.Name: nameof(Equals), Object: null, Arguments.Count: 2 } && node.Type == typeof(bool)
           && !MongoExpressionTranslator.IsEqualsOfFramework(node.Method);

    private static bool IsNull(Expression expression)
        => expression.RemoveObjectConvert() is ConstantExpression { Value: null };
}
