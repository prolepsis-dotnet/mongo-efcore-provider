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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure; // IsEFPropertyMethod()
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites the comparison of a cast entity with a value of the client: <c>(a as Dog) == dog</c> becomes
/// <c>a is Dog &amp;&amp; a == dog || !(a is Dog) &amp;&amp; dog == null</c>. The cast gives null for an animal that is not a dog, and entities are compared by
/// their keys, which don't say so (#320). The same for <c>Equals</c>, and for <c>dogs.Contains(a as Dog)</c>.
/// </summary>
/// <param name="context">The query being compiled.</param>
/// <param name="hasParameters">
/// Whether captured values have become query parameters: after navigation expansion, for the query filters it adds and the casts it takes out of a <c>Select</c>.
/// Whether such a value is null is then a parameter of its own.
/// </param>
internal sealed class DowncastEqualityRewriter(QueryCompilationContext context, bool hasParameters) : ExpressionVisitor
{
    private static readonly MethodInfo EnumerableContains = typeof(Enumerable).GetMethods()
        .Single(m => m.Name == nameof(Enumerable.Contains) && m.GetParameters().Length == 2);

    private int _parameters;

    protected override Expression VisitBinary(BinaryExpression node)
        // An entity type can have an `==` of its own, as a record does. Entities are compared by their keys all the same.
        => node is { NodeType: ExpressionType.Equal or ExpressionType.NotEqual, Method: null or { Name: "op_Equality" or "op_Inequality" } }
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
        left = WithoutUpcast(left);
        right = WithoutUpcast(right);
        if (!TryGetCast(left, out var row, out var type))
        {
            if (!TryGetCast(right, out row, out type))
                return false;
            right = left;
        }

        // `(a as Dog) == null` is a type test of its own (TryTranslateDowncastNullCheck). Of two rows, either can be null.
        if (right is ConstantExpression { Value: null } || BulkTextFormRefusal.ReadsRow(right) || !CanBeCompared(row.Type, type, right.Type))
            return false;

        // A value that is not of the type (`Animal pet = cat`) is equal to no row. It is null here, and the test for null below reads the value itself.
        var isWider = !right.Type.IsAssignableTo(type) && !type.IsAssignableFrom(row.Type) && ReferenceEquals(WithoutMarker(right), right);
        var value = isWider ? AsParameter(Expression.Convert(Expression.TypeAs(right, type), row.Type)) : right;
        // Not with the `==` that the type may have.
        var isEqual = isNotEqual ? Expression.ReferenceNotEqual(row, value) : Expression.ReferenceEqual(row, value);
        if (type.IsAssignableFrom(row.Type))
        {
            result = isEqual;
            return true;
        }

        var isType = Expression.TypeIs(row, type);
        // A row that is equal to a dog is a dog, also if the cast is to a type that a dog derives from.
        var isValueType = right.Type != type && right.Type.IsAssignableTo(type) && context.Model.FindEntityType(right.Type) is not null
            ? Expression.TypeIs(row, right.Type)
            : isType;
        result = isNotEqual ? Expression.OrElse(Expression.Not(isValueType), isEqual) : Expression.AndAlso(isValueType, isEqual);
        if (right is not (ConstantExpression or MemberInitExpression or NewExpression))
        {
            var unmarked = WithoutMarker(right);
            var isNull = AsParameter(Expression.ReferenceEqual(unmarked, Expression.Constant(null, unmarked.Type)));
            result = isNotEqual
                ? Expression.AndAlso(result, Expression.OrElse(isType, Expression.Not(isNull)))
                : Expression.OrElse(result, Expression.AndAlso(Expression.Not(isType), isNull));
        }

        return true;
    }

    private bool TryRewriteContains(Expression list, Expression item, [NotNullWhen(true)] out Expression? result)
    {
        result = null;
        if (!TryGetCast(WithoutUpcast(item), out var row, out var type) || BulkTextFormRefusal.ReadsRow(list))
            return false;

        // `new[] { dog, other }.Contains(a as Dog)`: its items are values of their own.
        if (WithoutUpcast(list) is NewArrayExpression { NodeType: ExpressionType.NewArrayInit, Expressions: { Count: > 0 } items })
        {
            foreach (var value in items)
            {
                Expression? isItem;
                if (WithoutUpcast(value) is ConstantExpression { Value: null })
                    isItem = type.IsAssignableFrom(row.Type) ? Expression.Constant(false) : Expression.Not(Expression.TypeIs(row, type));
                else if (!TryRewriteEquality(item, value, isNotEqual: false, out isItem))
                    return false;

                result = result is null ? isItem : Expression.OrElse(result, isItem);
            }

            return result is not null;
        }

        // A list of dogs is an IEnumerable<Animal>, so the row needs no cast. A list of animals may be asked for a row that is typed as a dog.
        var itemType = IsListOf(row.Type) ? row.Type : row.Type.IsAssignableTo(type) && IsListOf(type) ? type : null;
        if (itemType is null)
            return false;

        // An animal in the list that is not a dog is equal to no row.
        var values = type.IsAssignableFrom(row.Type) || typeof(IEnumerable<>).MakeGenericType(type).IsAssignableFrom(list.Type)
            ? list
            : AsParameter(Expression.Call(typeof(Enumerable), nameof(Enumerable.ToList), [type], Expression.Call(typeof(Enumerable), nameof(Enumerable.OfType), [type], list)));
        var contains = Expression.Call(
            EnumerableContains.MakeGenericMethod(itemType), values, itemType == row.Type ? row : Expression.Convert(row, itemType));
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
                AsParameter(Expression.Call(EnumerableContains.MakeGenericMethod(itemType), list, Expression.Constant(null, itemType)))));
        return true;

        bool IsListOf(Type item)
            => typeof(IEnumerable<>).MakeGenericType(item).IsAssignableFrom(list.Type);
    }

    // `a as Dog`, of a row or of a reference of it, which can be read more than once. A cast of a cast has the narrower type.
    private bool TryGetCast(Expression node, [NotNullWhen(true)] out Expression? row, [NotNullWhen(true)] out Type? type)
    {
        (row, type) = (null, null);
        if (node is not UnaryExpression { NodeType: ExpressionType.TypeAs } cast)
            return false;

        var (operand, castType) = (cast.Operand, cast.Type);
        while (operand is UnaryExpression { NodeType: ExpressionType.TypeAs } inner)
        {
            if (inner.Type.IsAssignableTo(castType))
                castType = inner.Type;
            else if (!castType.IsAssignableTo(inner.Type))
                return false;

            operand = inner.Operand;
        }

        operand = WithoutUpcast(operand);

        if (context.Model.FindEntityType(castType) is not { } entityType || entityType.IsOwned()
            || context.Model.FindEntityType(operand.Type) is not { } rowType || rowType.GetRootType() != entityType.GetRootType()
            || !IsReference(operand))
            return false;

        (row, type) = (operand, castType);
        return true;
    }

    private Expression AsParameter(Expression value)
        => hasParameters
            ? context.RegisterRuntimeParameter(
                NativeQueryParameter.CreateSyntheticName("downcast", _parameters++),
                Expression.Lambda(
                    NativeQueryParameter.ReplaceQueryParameters(value, QueryCompilationContext.QueryContextParameter), QueryCompilationContext.QueryContextParameter))
            : value;

    // An interface that the cast type implements can hold the value too. A value of a sibling type is never equal, and C# has no comparison for it.
    private static bool CanBeCompared(Type rowType, Type castType, Type valueType)
        => valueType.IsAssignableFrom(rowType) || rowType.IsAssignableFrom(valueType) || valueType.IsInterface && valueType.IsAssignableFrom(castType);

    private static bool IsReference(Expression node)
        => node switch
        {
            ParameterExpression => true,
            MemberExpression { Expression: { } instance } => IsReference(instance),
            MethodCallExpression call when call.Method.IsEFPropertyMethod() => IsReference(call.Arguments[0]),
            UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Method: null } cast => IsReference(cast.Operand),
            _ => false
        };

    // A cast that can't fail and changes nothing: `(Animal)(a as Dog)`, or the box of an argument of object.Equals. `a as Animal` is left, for TryGetCast to find.
    private static Expression WithoutUpcast(Expression node)
    {
        while (node is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Method: null } cast && !cast.Operand.Type.IsValueType
               && cast.Type.IsAssignableFrom(cast.Operand.Type) && (cast.NodeType == ExpressionType.Convert || cast.Operand is UnaryExpression))
            node = cast.Operand;

        return node;
    }

    // EF.Constant(dog) and EF.Parameter(dog) say how the entity is sent, which is nothing to a test for null.
    private static Expression WithoutMarker(Expression value)
        => value is MethodCallExpression { Method.Name: "Constant" or "Parameter", Arguments: [var marked] } call && call.Method.DeclaringType == typeof(EF)
            ? marked
            : value;
}
