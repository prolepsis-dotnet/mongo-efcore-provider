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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Makes what the client evaluates in a final <c>Select</c> compare as the server does (#613): entities by their keys, owned objects and complex values by their
/// contents, in <c>==</c>, <c>!=</c>, <c>Equals</c> and <c>list.Contains</c>. C# compares the instances, and the query makes new ones.
/// </summary>
/// <remarks>
/// It gets the whole shaper, before materializers are injected and after the server's part is settled, so it changes no pipeline. What it can't see stays as it
/// is: a comparison in a method of the user's, and <c>ReferenceEquals</c>, which asks for the instance.
/// </remarks>
internal sealed class ClientObjectComparisonRewriter(IModel model, Expression? query) : ExpressionVisitor
{
    private static readonly MethodInfo AreEqualMethod = typeof(ClientObjectComparisonRewriter).GetMethod(nameof(AreEqual))!;
    private static readonly MethodInfo ContainsMethod = typeof(ClientObjectComparisonRewriter).GetMethod(nameof(Contains))!;

    // The model is looked up by name when a row is read: a shaper must not hold on to it.
    private static readonly ConditionalWeakTable<IModel, ConcurrentDictionary<string, ITypeBase>> Types = new();

    protected override Expression VisitExtension(Expression node)
        => node is ShapedQueryExpression or StructuralTypeShaperExpression or ProjectionBindingExpression ? node : base.VisitExtension(node);

    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
            && TryRewrite(node.Left, node.Right, type => node.Method is null || ComparesByKey(type), out var equal))
        {
            return node.NodeType == ExpressionType.Equal ? equal : Expression.Not(equal);
        }

        return base.VisitBinary(node);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        switch (node)
        {
            case { Method.Name: nameof(Equals), Object: { } receiver, Arguments: [var argument] }
                when node.Type == typeof(bool)
                     && TryRewrite(receiver, argument, type => ComparesByKey(type) || !HasOwnEquals(type), out var equal):
                return equal;
            // Not a static method of the user's that has this name.
            case { Method.Name: nameof(Equals), Object: null, Arguments: [var first, var second] }
                when node.Method.DeclaringType == typeof(object)
                     && TryRewrite(first, second, type => ComparesByKey(type) || !HasOwnEquals(type), out var equal):
                return equal;
            case { Method.Name: nameof(Enumerable.Contains), Object: null, Arguments: [var list, var item] }
                when node.Method.DeclaringType == typeof(Enumerable) && FindType(item) is { } type && (ComparesByKey(type) || !HasOwnEquals(type)):
                return Call(ContainsMethod, list, item, type);
            case { Method.Name: nameof(Enumerable.Contains), Object: { } list, Arguments: [var item] }
                when list.Type.Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) == true
                     && FindType(item) is { } type && (ComparesByKey(type) || !HasOwnEquals(type)):
                return Call(ContainsMethod, list, item, type);
            default:
                return base.VisitMethodCall(node);
        }
    }

    private bool TryRewrite(Expression left, Expression right, Func<ITypeBase, bool> applies, [NotNullWhen(true)] out Expression? result)
    {
        result = null;
        // A test for null doesn't depend on how objects are compared.
        if (IsNull(left) || IsNull(right) || (FindType(left) ?? FindType(right)) is not { } type || !applies(type))
            return false;

        result = Call(AreEqualMethod, left, right, type);
        return true;
    }

    private MethodCallExpression Call(MethodInfo method, Expression left, Expression right, ITypeBase type)
    {
        if (ComparesByKey(type) && ((IEntityType)type).FindPrimaryKey()?.Properties.All(p => !p.IsShadowProperty()) != true)
        {
            throw QueryRefusal.Explicit(
                query,
                $"Entities of type '{type.DisplayName()}' can't be compared in a 'Select', because the class has no property for the key. "
                + "Select the key with 'EF.Property', or compare the entities after 'AsEnumerable()'.");
        }

        // EF Core loads an object that is only compared without the owned objects in it.
        if (!ComparesByKey(type) && type is IEntityType owner && owner.GetDerivedTypesInclusive().Any(t => t.GetNavigations().Any(IsOwnedMember)))
        {
            throw QueryRefusal.Explicit(
                query,
                $"Owned objects of type '{type.DisplayName()}' can't be compared in a 'Select', because they have other owned objects in them. "
                + "Compare their members, or compare them after 'AsEnumerable()'.");
        }

        return Expression.Call(
            method,
            Expression.Convert(Visit(left), method.GetParameters()[0].ParameterType),
            Expression.Convert(Visit(right), typeof(object)),
            QueryCompilationContext.QueryContextParameter,
            Expression.Constant(type.Name));
    }

    private ITypeBase? FindType(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } cast)
        {
            expression = cast.Operand;
        }

        return expression is StructuralTypeShaperExpression shaper ? shaper.StructuralType
            : expression.Type.IsValueType || expression.Type == typeof(string) || expression.Type == typeof(object) ? null
            : AllTypes(model).FirstOrDefault(t => t.ClrType == expression.Type);
    }

    private static bool IsNull(Expression expression)
        => expression switch
        {
            UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } cast => IsNull(cast.Operand),
            ConstantExpression { Value: null } or DefaultExpression => true,
            _ => false
        };

    private static bool ComparesByKey(ITypeBase type)
        => type is IEntityType entityType && !entityType.IsOwned();

    private static bool IsOwnedMember(INavigation navigation)
        => !navigation.IsOnDependent && navigation.TargetEntityType.IsOwned();

    private static bool HasOwnEquals(ITypeBase type)
        => type.ClrType.GetMethod(nameof(Equals), [typeof(object)])!.DeclaringType != typeof(object);

    private static IEnumerable<ITypeBase> AllTypes(IModel model)
    {
        return model.GetEntityTypes().SelectMany(WithComplexTypes);

        static IEnumerable<ITypeBase> WithComplexTypes(ITypeBase type)
            => type.GetComplexProperties().SelectMany(p => WithComplexTypes(p.ComplexType)).Prepend(type);
    }

    /// <summary>Whether <paramref name="list"/> has an item that is equal to <paramref name="item"/>.</summary>
    public static bool Contains(IEnumerable list, object? item, QueryContext queryContext, string typeName)
    {
        foreach (var other in list)
        {
            if (AreEqual(other, item, queryContext, typeName))
                return true;
        }

        return false;
    }

    /// <summary>Whether the two are the same entity, or owned objects or complex values with the same contents, or both null.</summary>
    public static bool AreEqual(object? left, object? right, QueryContext queryContext, string typeName)
    {
        if (left is null || right is null)
            return left is null && right is null;

        var model = queryContext.Context.Model;
        var type = Types.GetOrCreateValue(model).GetOrAdd(typeName, name => AllTypes(model).First(t => t.Name == name));
        return ReferenceEquals(left, right) || (ComparesByKey(type) ? HaveSameKey(left, right, (IEntityType)type) : HaveSameContents(left, right, type));
    }

    // The types of a hierarchy share one key, so a dog can be compared with an animal. An entity without a key is equal to none.
    private static bool HaveSameKey(object left, object right, IEntityType entityType)
    {
        var root = entityType.GetRootType();
        return root.ClrType.IsInstanceOfType(left)
               && root.ClrType.IsInstanceOfType(right)
               && root.FindPrimaryKey()!.Properties.All(p =>
                   p.GetGetter().GetClrValue(left) is { } key && p.GetKeyValueComparer().Equals(key, p.GetGetter().GetClrValue(right)));
    }

    private static bool HaveSameContents(object? left, object? right, ITypeBase type)
    {
        if (left is null || right is null)
            return left is null && right is null;

        // An owned type can have derived ones, with members of their own.
        type = FindOwnType(left, type);
        return FindOwnType(right, type) == type
               && type.ClrType.IsInstanceOfType(right)
               && type.GetProperties().Where(p => !p.IsShadowProperty())
                   .All(p => p.GetValueComparer().Equals(p.GetGetter().GetClrValue(left), p.GetGetter().GetClrValue(right)))
               && type.GetComplexProperties().Where(p => !p.IsShadowProperty()).All(HaveSameValue);

        bool HaveSameValue(IComplexProperty property)
        {
            var (first, second) = (property.GetGetter().GetClrValue(left), property.GetGetter().GetClrValue(right));
            if (!property.IsCollection || first is null || second is null)
                return HaveSameContents(first, second, property.ComplexType);

            var (firstItems, secondItems) = (((IEnumerable)first).Cast<object?>().ToList(), ((IEnumerable)second).Cast<object?>().ToList());
            return firstItems.Count == secondItems.Count
                   && firstItems.Zip(secondItems).All(pair => HaveSameContents(pair.First, pair.Second, property.ComplexType));
        }

        static ITypeBase FindOwnType(object value, ITypeBase type)
            => type is IEntityType entityType
                ? entityType.GetDerivedTypesInclusive().LastOrDefault(t => t.ClrType.IsInstanceOfType(value)) ?? type
                : type;
    }
}
