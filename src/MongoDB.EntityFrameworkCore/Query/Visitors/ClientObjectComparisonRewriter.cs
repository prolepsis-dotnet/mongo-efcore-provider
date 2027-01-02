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
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Comparisons of objects in the part of a final <c>Select</c> that the client evaluates (#613). C# compares the instances, and the query makes new ones, so
/// entities are compared by their keys (<see cref="ClientEntityComparer"/>), as on the server. Owned objects and complex values are compared by their contents
/// only on the server: a comparison of them that reaches the client is refused, except with null, or by an <c>Equals</c> or <c>==</c> of their own.
/// </summary>
/// <remarks>
/// It gets the whole shaper, before materializers are injected and after the server's part is settled, so it changes no pipeline. It sees <c>==</c>, <c>!=</c>,
/// <c>Equals</c> and <c>Contains</c>. Any other method compares as it is written (<c>IndexOf</c>, <c>Intersect</c>, <c>EqualityComparer</c>, one of the
/// user's), and so does <c>ReferenceEquals</c>, which asks for the instance.
/// </remarks>
internal sealed class ClientObjectComparisonRewriter(IModel model, Expression? query) : ExpressionVisitor
{
    // Inside a value that the server computes too. Only the reader of whole documents evaluates it, so a refusal has to wait for that.
    private bool _isComputedByServer;

    protected override Expression VisitExtension(Expression node)
    {
        if (node is ShapedQueryExpression or StructuralTypeShaperExpression or ProjectionBindingExpression)
            return node;

        var outer = _isComputedByServer;
        _isComputedByServer |= node is NativeComputedLeafExpression;
        try
        {
            return base.VisitExtension(node);
        }
        finally
        {
            _isComputedByServer = outer;
        }
    }

    protected override Expression VisitBinary(BinaryExpression node)
    {
        return node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
               && RewriteEquality(node.Left, node.Right, AsWritten, _ => node.Method is not null) is { } equal
            ? node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal)
            : base.VisitBinary(node);

        // With the operator that the query uses, which can be one of a base class. A `!=` of the user's needn't be the opposite of the `==`.
        Expression AsWritten(Expression left, Expression right)
            => node.NodeType == ExpressionType.Equal ? node.Update(left, node.Conversion, right) : Expression.Not(node.Update(left, node.Conversion, right));
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
        => node switch
        {
            { Method.Name: nameof(Equals), Object: { } receiver, Arguments: [var argument] } when IsEqualsOfObjects(node.Method)
                => RewriteEquality(
                    receiver, argument,
                    (left, right) => Expression.AndAlso(Expression.ReferenceNotEqual(left, Expression.Constant(null)), node.Update(left, [right])),
                    type => node.Method.DeclaringType != typeof(object) || OverridesEquals(type)),
            // Not a static method of the user's that has this name.
            { Method.Name: nameof(Equals), Object: null, Arguments: [var first, var second] } when node.Method.DeclaringType == typeof(object)
                => RewriteEquality(first, second, (left, right) => node.Update(null, [left, right]), OverridesEquals),
            { Method.Name: nameof(Enumerable.Contains), Object: null, Arguments: [var list, var item] } when node.Method.DeclaringType == typeof(Enumerable)
                => RewriteContains(node, list, item),
            { Method.Name: nameof(Enumerable.Contains), Object: { } list, Arguments: [var item] }
                when ClientEntityComparer.IsOfFramework(node.Method.DeclaringType!) && IsSearchOfItems(list.Type, node.Method)
                => RewriteContains(node, list, item),
            _ => null
        } ?? base.VisitMethodCall(node);

    // Null if the comparison can stay as it is.
    private Expression? RewriteEquality(
        Expression left, Expression right, Func<Expression, Expression, Expression> own, Func<Type, bool> hasOwnComparison)
    {
        // A test for null doesn't depend on how objects are compared.
        if (IsNull(left) || IsNull(right) || FindTypes(left, right) is not { } types)
            return null;

        // A comparison of the user's can read the owned data, which EF Core doesn't load for an operand of `==`.
        var missing = MissingOwnedDataFinder.FindInOperand(left) ?? MissingOwnedDataFinder.FindInOperand(right);
        if (GetComparableEntityType(types) is { } entityType)
        {
            return Expression.Call(
                ClientEntityComparer.AreEqualMethod, AsObject(left), AsObject(right), AsFunction(left, right, missing is null ? own : RefuseAsWritten),
                QueryCompilationContext.QueryContextParameter, Expression.Constant(entityType.Name));
        }

        if (!types.Any(ComparesByKey) && hasOwnComparison(types[0].ClrType))
            return null;

        // Whether a captured value is null is only known when the query runs.
        var refusal = Refusal(types);
        if (!IsParameter(right))
            (left, right) = (right, left);

        return IsParameter(right)
            ? Expression.Call(ClientEntityComparer.IsNullLikeMethod, AsObject(left), AsObject(right), Expression.Constant(refusal.Message))
            : _isComputedByServer
                ? Expression.Call(ClientEntityComparer.RefuseMethod, Expression.Constant(refusal.Message))
                : throw refusal;

        Expression RefuseAsWritten(Expression first, Expression second)
            => Expression.Call(
                ClientEntityComparer.RefuseMethod,
                Expression.Constant(QueryRefusal.Create(query, QueryLimitations.EntityWithoutOwnedData(missing!)).Message));
    }

    private Expression? RewriteContains(MethodCallExpression call, Expression list, Expression item)
    {
        // `new[] { v.Pet }.Contains(..)` says of each item what it is.
        IReadOnlyList<Expression> items = StripCasts(list) switch
        {
            NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array => array.Expressions,
            ListInitExpression init => init.Initializers.SelectMany(i => i.Arguments).ToList(),
            _ => []
        };
        // A number beside the entity is no entity, and is compared as it is written.
        if (FindTypes([item, .. items.Where(i => TypesOf(i).Any())]) is not { } types)
            return null;

        var entityType = GetComparableEntityType(types);
        if (entityType is null && !types.Any(ComparesByKey) && (OverridesEquals(types[0].ClrType) || IsEquatable(types[0].ClrType)))
            return null;

        // The list is evaluated once, and can have a rule of its own, which only the list knows.
        var own = AsFunction(list, item, (l, i) => call.Object is null ? call.Update(null, [l, i]) : call.Update(l, [i]));

        return entityType is null
            ? Expression.Call(
                ClientEntityComparer.ContainsByOwnRuleMethod, AsObject(list), AsObject(item), own, Expression.Constant(Refusal(types).Message))
            : Expression.Call(
                ClientEntityComparer.ContainsMethod.MakeGenericMethod(call.Method.GetParameters()[^1].ParameterType),
                AsObject(list), AsObject(item), own, Expression.Constant(IsParameter(list)),
                QueryCompilationContext.QueryContextParameter, Expression.Constant(entityType.Name), Expression.Constant(ContainsRefusal(entityType).Message));
    }

    // The comparison as it is written, for what turns out not to be an entity.
    private static Expression<Func<object?, object?, bool>> AsFunction(Expression left, Expression right, Func<Expression, Expression, Expression> compare)
    {
        var (first, second) = (Expression.Parameter(typeof(object), "first"), Expression.Parameter(typeof(object), "second"));
        return Expression.Lambda<Func<object?, object?, bool>>(
            compare(Expression.Convert(first, left.Type), Expression.Convert(second, right.Type)), first, second);
    }

    private Expression AsObject(Expression node)
        => Expression.Convert(Visit(node), typeof(object));

    private NativeTranslationNotSupportedException Refusal(IReadOnlyList<ITypeBase> types)
        => QueryRefusal.Explicit(
            query,
            GetEntityType(types) is { } entityType
                ? $"Entities of type '{entityType.DisplayName()}' can't be compared in this part of a 'Select', because the class has no property for the key. "
                  + "Select the key with 'EF.Property', or compare the entities after 'AsEnumerable()'."
                : $"Objects of type '{types[0].ClrType.ShortDisplayName()}' can't be compared in this part of a 'Select', which doesn't run on the server. "
                  + "Compare their members, or compare the objects after 'AsEnumerable()'.");

    private NativeTranslationNotSupportedException ContainsRefusal(IEntityType entityType)
        => QueryRefusal.Explicit(
            query,
            $"The collection doesn't say how it compares entities of type '{entityType.DisplayName()}', and has one with the same key that it doesn't find. "
            + "Use a list of the entities, or a list of their keys.");

    // What the operands are, or null if they aren't objects of the model. Several types if a class is mapped in several places, and an expression doesn't say
    // which one it is, or if the operands are different.
    private IReadOnlyList<ITypeBase>? FindTypes(params Expression[] operands)
    {
        var found = operands.Select(o => (Operand: StripCasts(o), Types: TypesOf(StripCasts(o)).Distinct().ToList())).Where(o => o.Types.Count > 0).ToList();
        // A captured object has only its class, so the other operand says what it is compared as.
        var rows = found.Where(o => !IsCaptured(o.Operand)).ToList();
        var types = (rows.Count > 0 ? rows : found).SelectMany(o => o.Types).Distinct().ToList();
        return types.Count > 0 && operands.All(o => CanBe(StripCasts(o).Type, types)) ? types : null;
    }

    private IEnumerable<ITypeBase> TypesOf(Expression node)
        => StripCasts(node) switch
        {
            StructuralTypeShaperExpression shaper => [shaper.StructuralType],
            ConditionalExpression choice => TypesOf(choice.IfTrue).Concat(TypesOf(choice.IfFalse)),
            BinaryExpression { NodeType: ExpressionType.Coalesce } choice => TypesOf(choice.Left).Concat(TypesOf(choice.Right)),
            // A dictionary isn't an entity because the model has one that is.
            { Type: var type } => type.IsValueType || type == typeof(string) || type == typeof(object)
                ? []
                : model.GetEntityTypes().SelectMany(WithComplexTypes).Where(t => t.ClrType == type && !t.IsPropertyBag)
        };

    private static IEnumerable<ITypeBase> WithComplexTypes(ITypeBase type)
        => type.GetComplexProperties().SelectMany(p => WithComplexTypes(p.ComplexType)).Prepend(type);

    private static bool IsCaptured(Expression node)
        => node is ParameterExpression or ConstantExpression or NewExpression or MemberInitExpression || IsParameter(node);

    // Not for an object of another class, whose `Equals` takes such an entity.
    private static bool CanBe(Type type, IReadOnlyList<ITypeBase> types)
        => types.Any(t => type.IsAssignableFrom(t.ClrType) || (t is IEntityType e ? e.GetRootType() : t).ClrType.IsAssignableFrom(type));

    private static IEntityType? GetEntityType(IReadOnlyList<ITypeBase> types)
        => types.All(ComparesByKey) && types.Cast<IEntityType>().Select(t => t.GetRootType()).Distinct().Count() == 1 ? (IEntityType)types[0] : null;

    private static IEntityType? GetComparableEntityType(IReadOnlyList<ITypeBase> types)
        => GetEntityType(types) is { } type && type.FindPrimaryKey()?.Properties.All(p => !p.IsShadowProperty()) == true ? type : null;

    private static bool ComparesByKey(ITypeBase type)
        => type is IEntityType entityType && !entityType.IsOwned();

    // `object.Equals` and what overrides it, and the `Equals` of `IEquatable<T>`, but no other method with the name.
    private static bool IsEqualsOfObjects(MethodInfo method)
        => method.ReturnType == typeof(bool)
           && method.GetParameters()[0].ParameterType is { IsByRef: false, IsPointer: false } type
           && (method.GetBaseDefinition().DeclaringType == typeof(object)
               || !type.IsByRefLike && typeof(IEquatable<>).MakeGenericType(type).IsAssignableFrom(method.DeclaringType));

    // Not the search of a lookup or a dictionary for a key.
    private static bool IsSearchOfItems(Type list, MethodInfo contains)
        => list.IsAssignableTo(typeof(IList)) || list.IsAssignableTo(typeof(IEnumerable<>).MakeGenericType(contains.GetParameters()[0].ParameterType));

    private static bool OverridesEquals(Type type)
        => type.GetMethod(nameof(Equals), [typeof(object)])!.DeclaringType != typeof(object);

    private static bool IsEquatable(Type type)
        => typeof(IEquatable<>).MakeGenericType(type).IsAssignableFrom(type);

    private static bool IsParameter(Expression node)
        => StripCasts(node) is var value
           && (NativeQueryParameter.TryGetQueryParameterName(value, out _) || MongoProjectionBindingExpressionVisitor.GetBoundQueryParameterName(value) is not null);

    // A conversion of the user's makes another object.
    private static Expression StripCasts(Expression node)
    {
        while (true)
        {
            switch (node)
            {
                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Method: null } cast:
                    node = cast.Operand;
                    break;
                case IncludeExpression include:
                    node = include.EntityExpression;
                    break;
                default:
                    return node;
            }
        }
    }

    private static bool IsNull(Expression node)
        => StripCasts(node) is ConstantExpression { Value: null } or DefaultExpression;
}
