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
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Infrastructure; // IsEFPropertyMethod()
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites the comparison of a cast entity with a value of the client: <c>(a as Dog) == dog</c> becomes
/// <c>a is Dog &amp;&amp; a == dog || !(a is Dog) &amp;&amp; dog == null</c>. The cast gives null for an animal that is not a dog, and entities are compared by
/// their keys, which don't say so (#320). The same for <c>Equals</c>, and for <c>dogs.Contains(a as Dog)</c>.
/// </summary>
internal sealed class DowncastEqualityRewriter(IReadOnlyModel model) : ExpressionVisitor
{
    private static readonly MethodInfo EnumerableContains = typeof(Enumerable).GetMethods()
        .Single(m => m.Name == nameof(Enumerable.Contains) && m.GetParameters().Length == 2);

    protected override Expression VisitBinary(BinaryExpression node)
        => node is { NodeType: ExpressionType.Equal or ExpressionType.NotEqual, Method: null }
           && TryRewriteEquality(node.Left, node.Right, node.NodeType == ExpressionType.NotEqual, out var result)
            ? result
            : base.VisitBinary(node);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        switch (node)
        {
            case { Method.Name: nameof(Equals), Object: { } receiver, Arguments: [var argument] }
                when TryRewriteEquality(receiver, argument, isNotEqual: false, out var result):
                return result;
            case { Method.Name: nameof(Equals), Object: null, Arguments: [var first, var second] }
                when node.Method.DeclaringType == typeof(object) && TryRewriteEquality(first, second, isNotEqual: false, out var result):
                return result;
            case { Method.Name: nameof(Enumerable.Contains), Object: null, Arguments: [var list, var item] }
                when node.Method.DeclaringType == typeof(Enumerable) && TryRewriteContains(list, item, out var result):
                return result;
            case { Method.Name: nameof(Enumerable.Contains), Object: { } list, Arguments: [var item] } when TryRewriteContains(list, item, out var result):
                return result;
            default:
                return base.VisitMethodCall(node);
        }
    }

    private bool TryRewriteEquality(Expression left, Expression right, bool isNotEqual, [NotNullWhen(true)] out Expression? result)
    {
        result = null;
        left = WithoutBox(left);
        right = WithoutBox(right);
        if (!TryGetCast(left, out var row, out var type))
        {
            if (!TryGetCast(right, out row, out type))
                return false;
            right = left;
        }

        // `(a as Dog) == null` is a type test of its own (TryTranslateDowncastNullCheck). Of two rows, either can be null.
        if (right is ConstantExpression { Value: null } || BulkTextFormRefusal.ReadsRow(right)
            || !right.Type.IsAssignableFrom(row.Type) && !row.Type.IsAssignableFrom(right.Type))
            return false;

        var isEqual = Expression.Equal(row, right);
        if (type.IsAssignableFrom(row.Type))
        {
            result = isNotEqual ? Expression.NotEqual(row, right) : isEqual;
            return true;
        }

        var isType = Expression.TypeIs(row, type);
        var isNull = right is ConstantExpression or MemberInitExpression or NewExpression ? null : Expression.Equal(right, Expression.Constant(null, right.Type));
        result = isNotEqual
            ? Expression.OrElse(Expression.Not(isType), Expression.NotEqual(row, right))
            : Expression.AndAlso(isType, isEqual);
        if (isNull is not null)
        {
            result = isNotEqual
                ? Expression.AndAlso(result, Expression.OrElse(isType, Expression.NotEqual(isNull.Left, isNull.Right)))
                : Expression.OrElse(result, Expression.AndAlso(Expression.Not(isType), isNull));
        }

        return true;
    }

    private bool TryRewriteContains(Expression list, Expression item, [NotNullWhen(true)] out Expression? result)
    {
        result = null;
        if (!TryGetCast(WithoutBox(item), out var row, out var type) || BulkTextFormRefusal.ReadsRow(list)
            || !typeof(IEnumerable<>).MakeGenericType(row.Type).IsAssignableFrom(list.Type) && !typeof(IEnumerable<>).MakeGenericType(type).IsAssignableFrom(list.Type))
            return false;

        // A list of dogs is an IEnumerable<Animal>, so the row needs no cast.
        var contains = Expression.Call(EnumerableContains.MakeGenericMethod(row.Type), list, row);
        if (type.IsAssignableFrom(row.Type))
        {
            result = contains;
            return true;
        }

        var isType = Expression.TypeIs(row, type);
        result = Expression.OrElse(
            Expression.AndAlso(isType, contains),
            Expression.AndAlso(
                Expression.Not(isType),
                Expression.Call(EnumerableContains.MakeGenericMethod(row.Type), list, Expression.Constant(null, row.Type))));
        return true;
    }

    // `a as Dog`, of a row or of a reference of it, which can be read more than once.
    private bool TryGetCast(Expression node, [NotNullWhen(true)] out Expression? row, [NotNullWhen(true)] out Type? type)
    {
        (row, type) = (null, null);
        if (node is not UnaryExpression { NodeType: ExpressionType.TypeAs } cast
            || model.FindEntityType(cast.Type) is not { } entityType || entityType.IsOwned()
            || model.FindEntityType(cast.Operand.Type) is not { } rowType || rowType.GetRootType() != entityType.GetRootType()
            || !IsReference(cast.Operand))
            return false;

        (row, type) = (cast.Operand, cast.Type);
        return true;
    }

    private static bool IsReference(Expression node)
        => node switch
        {
            ParameterExpression => true,
            MemberExpression { Expression: { } instance } => IsReference(instance),
            MethodCallExpression call when call.Method.IsEFPropertyMethod() => IsReference(call.Arguments[0]),
            _ => false
        };

    private static Expression WithoutBox(Expression node)
        => node is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } cast && cast.Type == typeof(object) ? cast.Operand : node;
}
