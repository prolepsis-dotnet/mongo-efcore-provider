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
using System.Diagnostics.CodeAnalysis;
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
/// entities are compared by their keys, as on the server. Owned objects and complex values are compared by their contents only on the server: a comparison of
/// them that reaches the client is refused, except with null, or by an <c>Equals</c> or <c>==</c> of their own.
/// </summary>
/// <remarks>
/// It gets the whole shaper, before materializers are injected and after the server's part is settled, so it changes no pipeline. What it can't see stays as it
/// is: a comparison in a method of the user's, and <c>ReferenceEquals</c>, which asks for the instance.
/// </remarks>
internal sealed class ClientObjectComparisonRewriter(IModel model, Expression? query) : ExpressionVisitor
{
    private static readonly MethodInfo HaveSameKeyMethod = typeof(ClientObjectComparisonRewriter).GetMethod(nameof(HaveSameKey))!;
    private static readonly MethodInfo ContainsKeyMethod = typeof(ClientObjectComparisonRewriter).GetMethod(nameof(ContainsKey))!;
    private static readonly MethodInfo HasOwnComparerMethod = typeof(ClientObjectComparisonRewriter).GetMethod(nameof(HasOwnComparer))!;
    private static readonly MethodInfo IsNullLikeMethod = typeof(ClientObjectComparisonRewriter).GetMethod(nameof(IsNullLike))!;

    private static readonly MethodInfo RefuseMethod = typeof(ClientObjectComparisonRewriter).GetMethod(nameof(Refuse))!;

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
        => node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
           && TryRewrite(node.Left, node.Right, hasOwnComparison: _ => node.Method is not null, out var equal)
            ? node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal)
            : base.VisitBinary(node);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        switch (node)
        {
            case { Method.Name: nameof(Equals), Object: { } receiver, Arguments: [var argument] }
                when IsEqualsOfObjects(node.Method) && TryRewrite(receiver, argument, HasOwnEquals, out var equal):
                return equal;
            // Not a static method of the user's that has this name.
            case { Method.Name: nameof(Equals), Object: null, Arguments: [var first, var second] }
                when node.Method.DeclaringType == typeof(object) && TryRewrite(first, second, HasOwnEquals, out var equal):
                return equal;
            case { Method.Name: nameof(Enumerable.Contains), Object: null, Arguments: [var list, var item] }
                when node.Method.DeclaringType == typeof(Enumerable) && TryRewriteContains(node, list, item, out var contains):
                return contains;
            case { Method.Name: nameof(Enumerable.Contains), Object: { } list, Arguments: [var item] }
                when list.Type.Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) == true
                     && TryRewriteContains(node, list, item, out var contains):
                return contains;
            default:
                return base.VisitMethodCall(node);
        }
    }

    private bool TryRewrite(Expression left, Expression right, Func<Type, bool> hasOwnComparison, [NotNullWhen(true)] out Expression? result)
    {
        result = null;
        // A test for null doesn't depend on how objects are compared.
        if (IsNull(left) || IsNull(right) || FindTypes(left, right) is not { } types || !CanBe(left, types) || !CanBe(right, types))
            return false;

        if (GetEntityType(types) is { } entityType && HasReadableKey(entityType))
        {
            result = Expression.Call(
                HaveSameKeyMethod, AsObject(left), AsObject(right), QueryCompilationContext.QueryContextParameter, Expression.Constant(entityType.Name));
            return true;
        }

        if (!types.Any(ComparesByKey) && hasOwnComparison(types[0].ClrType))
            return false;

        // Whether a captured value is null is only known when the query runs.
        var refusal = Refusal(types);
        if (!IsParameter(right))
            (left, right) = (right, left);
        result = IsParameter(right)
            ? Expression.Call(IsNullLikeMethod, AsObject(left), AsObject(right), Expression.Constant(refusal.Message))
            : RefuseOrDefer(refusal);
        return true;
    }

    private bool TryRewriteContains(MethodCallExpression call, Expression list, Expression item, [NotNullWhen(true)] out Expression? result)
    {
        result = null;
        if (FindTypes(item, null) is not { } types)
            return false;

        var entityType = GetEntityType(types) is { } found && HasReadableKey(found) ? found : null;
        if (entityType is null)
        {
            if (!types.Any(ComparesByKey) && HasOwnEquals(types[0].ClrType))
                return false;

            result = RefuseOrDefer(Refusal(types));
            return true;
        }

        // A set with a comparer of its own says itself what is equal.
        result = Expression.Condition(
            Expression.Call(HasOwnComparerMethod, Expression.Convert(Visit(list), typeof(object))),
            base.VisitMethodCall(call),
            Expression.Call(
                ContainsKeyMethod, Expression.Convert(Visit(list), typeof(IEnumerable)), AsObject(item), QueryCompilationContext.QueryContextParameter,
                Expression.Constant(entityType.Name)));
        return true;
    }

    private MethodCallExpression RefuseOrDefer(NativeTranslationNotSupportedException refusal)
        => _isComputedByServer ? Expression.Call(RefuseMethod, Expression.Constant(refusal.Message)) : throw refusal;

    private Expression AsObject(Expression node)
        => Expression.Convert(Visit(node), typeof(object));

    private NativeTranslationNotSupportedException Refusal(IReadOnlyList<ITypeBase> types)
        => QueryRefusal.Explicit(
            query,
            types.All(ComparesByKey) && GetEntityType(types) is { } entityType
                ? $"Entities of type '{entityType.DisplayName()}' can't be compared in this part of a 'Select', because the class has no property for the key. "
                  + "Select the key with 'EF.Property', or compare the entities after 'AsEnumerable()'."
                : $"Objects of type '{types[0].ClrType.ShortDisplayName()}' can't be compared in this part of a 'Select', which doesn't run on the server. "
                  + "Compare their members, or compare the objects after 'AsEnumerable()'.");

    // The types that the operands can be of. More than one if a class is mapped in several places, and the expression doesn't say which one it is.
    private IReadOnlyList<ITypeBase>? FindTypes(Expression left, Expression? right)
    {
        var (first, second) = (StripCasts(left), right is null ? null : StripCasts(right));
        if ((first as StructuralTypeShaperExpression ?? second as StructuralTypeShaperExpression) is { } shaper)
            return [shaper.StructuralType];

        var types = OfClass(first.Type);
        if (types.Count == 0 && second is not null)
            types = OfClass(second.Type);

        return types.Count == 0 ? null : types;

        // A dictionary isn't an entity because the model has one that is.
        List<ITypeBase> OfClass(Type type)
            => type.IsValueType || type == typeof(string) || type == typeof(object)
                ? []
                : model.GetEntityTypes().SelectMany(WithComplexTypes).Where(t => t.ClrType == type && !t.IsPropertyBag).ToList();

        static IEnumerable<ITypeBase> WithComplexTypes(ITypeBase type)
            => type.GetComplexProperties().SelectMany(p => WithComplexTypes(p.ComplexType)).Prepend(type);
    }

    private static IEntityType? GetEntityType(IReadOnlyList<ITypeBase> types)
        => types.All(ComparesByKey) && types.Cast<IEntityType>().Select(t => t.GetRootType()).Distinct().Count() == 1 ? (IEntityType)types[0] : null;

    private static bool ComparesByKey(ITypeBase type)
        => type is IEntityType entityType && !entityType.IsOwned();

    private static bool HasReadableKey(IEntityType entityType)
        => entityType.FindPrimaryKey()?.Properties.All(p => !p.IsShadowProperty()) == true;

    // Not for an object of another class, whose `Equals` takes such an entity.
    private static bool CanBe(Expression node, IReadOnlyList<ITypeBase> types)
    {
        var (type, mapped) = (StripCasts(node).Type, types[0].ClrType);
        return type.IsAssignableFrom(mapped) || mapped.IsAssignableFrom(type)
               || types[0] is IEntityType entityType && entityType.GetRootType().ClrType.IsAssignableFrom(type);
    }

    // `object.Equals` and what overrides it, and the `Equals` of `IEquatable<T>`, but no other method with the name.
    private static bool IsEqualsOfObjects(MethodInfo method)
        => method.ReturnType == typeof(bool)
           && (method.GetBaseDefinition().DeclaringType == typeof(object)
               || method.GetParameters()[0].ParameterType is var type
               && typeof(IEquatable<>).MakeGenericType(type).IsAssignableFrom(method.DeclaringType));

    private static bool HasOwnEquals(Type type)
        => type.GetMethod(nameof(Equals), [typeof(object)])!.DeclaringType != typeof(object);

    private static bool IsParameter(Expression node)
        => StripCasts(node) is var value
           && (NativeQueryParameter.TryGetQueryParameterName(value, out _) || MongoProjectionBindingExpressionVisitor.GetBoundQueryParameterName(value) is not null);

    // A conversion of the user's makes another object.
    private static Expression StripCasts(Expression node)
    {
        while (node is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Method: null } cast)
        {
            node = cast.Operand;
        }

        return node;
    }

    private static bool IsNull(Expression node)
        => StripCasts(node) is ConstantExpression { Value: null } or DefaultExpression;

    /// <summary>Whether <paramref name="value"/> is null like <paramref name="captured"/>, which is refused if it isn't null.</summary>
    public static bool IsNullLike(object? value, object? captured, string refusal)
        => captured is null ? value is null : Refuse(refusal);

    /// <summary>Throws <paramref name="refusal"/> when a row is read.</summary>
    public static bool Refuse(string refusal)
        => throw new NativeTranslationNotSupportedException(refusal, innerException: null, isRefusal: true);

    /// <summary>Whether <paramref name="list"/> is a set that was given a comparer, or sorts its items.</summary>
    public static bool HasOwnComparer(object? list)
    {
        if (list?.GetType() is not { IsGenericType: true } type
            || (type.GetProperty("Comparer") ?? type.GetProperty("KeyComparer"))?.GetValue(list) is not { } comparer)
        {
            return false;
        }

        return !comparer.Equals(typeof(EqualityComparer<>).MakeGenericType(type.GetGenericArguments()[0]).GetProperty("Default")!.GetValue(null));
    }

    /// <summary>Whether <paramref name="list"/> has the entity <paramref name="item"/>, or a null if that is null.</summary>
    public static bool ContainsKey(IEnumerable list, object? item, QueryContext queryContext, string entityTypeName)
    {
        foreach (var other in list)
        {
            if (HaveSameKey(other, item, queryContext, entityTypeName))
                return true;
        }

        return false;
    }

    /// <summary>Whether the two are the same entity, or both null. The types of a hierarchy share one key. An entity without a key is equal to none.</summary>
    public static bool HaveSameKey(object? left, object? right, QueryContext queryContext, string entityTypeName)
    {
        if (left is null || right is null)
            return left is null && right is null;

        if (ReferenceEquals(left, right))
            return true;

        // The model is looked up when a row is read: a shaper must not hold on to it.
        var root = queryContext.Context.Model.FindEntityType(entityTypeName)!.GetRootType();
        return IsOfRoot(left, root)
               && IsOfRoot(right, root)
               && root.FindPrimaryKey()!.Properties.All(p =>
                   p.GetGetter().GetClrValue(left) is { } key && p.GetKeyValueComparer().Equals(key, p.GetGetter().GetClrValue(right)));
    }

    // A derived class can be mapped as an entity of its own, and a dictionary without the key would give a default.
    private static bool IsOfRoot(object value, IEntityType root)
        => root.ClrType.IsInstanceOfType(value)
           && (root.IsPropertyBag
               ? value is IDictionary<string, object> bag && root.FindPrimaryKey()!.Properties.All(p => bag.ContainsKey(p.Name))
               : root.HasSharedClrType || root.Model.FindRuntimeEntityType(value.GetType())?.GetRootType() is not { } other || other == root);
}
