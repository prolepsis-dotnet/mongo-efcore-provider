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
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Finds an entity that a shaper makes without an owned navigation that EF Core always loads. Such an entity looks as if it had no owned data, and the
/// next save of it removes that data from the document.
/// </summary>
/// <remarks>
/// It looks at the shaper and the model only, so it holds for every operator. A navigation that is ignored isn't in the model, and one with AutoInclude off
/// isn't expected. An entity that the shaper makes only to read a property, or to test its type or for null (<see cref="FindEntityOfValueRead"/>), has no Includes
/// either, and is allowed: <see cref="UntrackValueReads"/> keeps it out of the change tracker. So is one that is only compared by its key, or
/// with a captured null (<see cref="ClientEntityComparer"/>). Any other comparison of two entities isn't such a read: it compares the references.
/// </remarks>
internal sealed class MissingOwnedDataFinder : System.Linq.Expressions.ExpressionVisitor
{
    // The navigations included around the entity that is visited next.
    private List<INavigationBase> _included = [];
    private INavigation? _missing;

    public static INavigation? Find(Expression shaper)
    {
        var finder = new MissingOwnedDataFinder();
        finder.Visit(shaper);
        return finder._missing;
    }

    /// <summary>The owned navigation that <paramref name="operand"/> of a comparison lacks, if it is an entity that is made without Includes.</summary>
    public static INavigation? FindInOperand(Expression operand)
        => FindEntityType(operand) is { } entityType ? OwnedNavigations(entityType).FirstOrDefault() : null;

    /// <summary>The owned type that <paramref name="shaper"/> reads as a plain value, without the mapping of its members.</summary>
    public static IEntityType? FindOwnedValue(Expression shaper, IModel model)
    {
        var finder = new OwnedValueFinder(model);
        finder.Visit(shaper);
        return finder.Found;
    }

    /// <summary>Makes the entities that <paramref name="shaper"/> only reads a value of without tracking them: they lack their owned data.</summary>
    public static Expression UntrackValueReads(Expression shaper)
        => new ValueReadUntracker().Visit(shaper)!;

    protected override Expression VisitExtension(Expression node)
    {
        var included = _included;
        _included = [];

        switch (node)
        {
            case IncludeExpression include:
                Visit(include.NavigationExpression);
                _included = [.. included, include.Navigation];
                Visit(include.EntityExpression);
                break;

            case StructuralTypeShaperExpression { StructuralType: IEntityType entityType }:
                _missing ??= OwnedNavigations(entityType).FirstOrDefault(navigation => !included.Contains(navigation));
                break;

            case CollectionShaperExpression collection:
                _included = included;
                Visit(collection.InnerShaper);
                break;

            case MaterializeCollectionNavigationExpression collection:
                _included = included;
                Visit(collection.Subquery);
                break;

            default:
                base.VisitExtension(node);
                break;
        }

        _included = [];
        return node;
    }

    protected override Expression VisitMember(MemberExpression node)
        => FindEntityOfValueRead(node) != null ? node : base.VisitMember(node);

    protected override Expression VisitBinary(BinaryExpression node)
        => FindEntityOfValueRead(node) != null ? node : base.VisitBinary(node);

    protected override Expression VisitTypeBinary(TypeBinaryExpression node)
        => FindEntityOfValueRead(node) != null ? node : base.VisitTypeBinary(node);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (FindEntityOfValueRead(node) != null)
        {
            return node;
        }

        if (ReadsOnlyKeyOrNull(node))
        {
            foreach (var argument in node.Arguments.Where(argument => FindEntityType(argument) is not { } entityType || ComputesKey(entityType)))
            {
                _included = [];
                Visit(argument);
            }

            _included = [];
            return node;
        }

        if (node.Method.DeclaringType == typeof(Enumerable))
        {
            switch (node)
            {
                case { Method.Name: nameof(Enumerable.Count) or nameof(Enumerable.LongCount) or nameof(Enumerable.Any), Arguments: [CollectionShaperExpression] }:
                    return node;

                case { Method.Name: nameof(Enumerable.Select), Arguments: [var source, LambdaExpression selector] }:
                    VisitSelect(source, selector);
                    return node;
            }
        }

        _included = [];
        return base.VisitMethodCall(node);
    }

    private void VisitSelect(Expression source, LambdaExpression selector)
    {
        // The elements of an owned collection are `Select(<the collection>, e => Include(e, ..))`: the Includes are those of the collection's elements.
        List<INavigationBase> included = [];
        var element = selector.Body;
        for (; element is IncludeExpression include; element = include.EntityExpression)
        {
            _included = [];
            Visit(include.NavigationExpression);
            included.Add(include.Navigation);
        }

        _included = included;
        if (included.Count == 0)
        {
            Visit(selector.Body);
            _included = [];

            // A selector that reads only values of the element (`t => t.Name`) doesn't mention it, except in a null test: they are bindings by now.
            if (source is CollectionShaperExpression && !ElementUse.IsIn(selector))
            {
                return;
            }
        }

        Visit(source);
        _included = [];
    }

    private static IEnumerable<INavigation> OwnedNavigations(IEntityType entityType)
        => entityType.GetNavigations().Concat(entityType.GetDerivedNavigations())
            .Where(navigation => navigation.IsEmbedded() && navigation.IsEagerLoaded);

    // The type of the entity that the node only reads a property of, or tests for null or for its type. EF Core adds no Includes to an entity in these places
    // (IncludeExpandingExpressionVisitor), because other providers read a column there.
    private static IEntityType? FindEntityOfValueRead(Expression node)
        => node switch
        {
            MemberExpression { Expression: { } entity } member
                => FindEntityType(entity) is { } entityType && HasProperty(entityType, member.Member.Name) ? entityType : null,
            MethodCallExpression { Method.Name: "get_Item", Object: { } entity, Arguments: [ConstantExpression { Value: string name }] }
                => FindEntityType(entity) is { } entityType && HasProperty(entityType, name) ? entityType : null,
            BinaryExpression test when FindNullTested(test) is { } entity => FindEntityType(entity),
            TypeBinaryExpression { NodeType: ExpressionType.TypeIs } test => FindEntityType(test.Expression),
            _ => null
        };

    // A comparison by key, or with a captured object that has to be null. EF Core adds the Includes to an entity that is searched for in a collection.
    private static bool ReadsOnlyKeyOrNull(MethodCallExpression node)
        => node.Method == ClientEntityComparer.AreEqualMethod || node.Method == ClientEntityComparer.IsNullLikeMethod;

    // Whether EF Core calls a getter or an indexer of the application's for the key, because it knows no field. Such a getter can read the owned data.
    private static bool ComputesKey(IEntityType entityType)
        => entityType.FindPrimaryKey()?.Properties.Any(
            property => !property.IsShadowProperty()
                        // The indexer of a dictionary. A class of the application's that is one can have its own.
                        && !(property.IsIndexerProperty() && property.PropertyInfo!.DeclaringType == typeof(Dictionary<string, object>))
                        && property.GetMemberInfo(forMaterialization: false, forSet: false) is not FieldInfo) == true;

    private static bool HasProperty(IEntityType entityType, string name)
        => entityType.GetDerivedTypesInclusive().Any(type => type.FindProperty(name) != null || type.FindComplexProperty(name) != null);

    private static Expression? FindNullTested(BinaryExpression node)
        => node.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual) ? null
            : IsNull(node.Right) ? node.Left
            : IsNull(node.Left) ? node.Right
            : null;

    private static bool IsNull(Expression node)
        => node.RemoveConvert() is ConstantExpression { Value: null } or DefaultExpression;

    // Not through a conversion of the application's, which can read the owned data.
    private static IEntityType? FindEntityType(Expression node)
    {
        while (node is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs, Method: null } cast)
        {
            node = cast.Operand;
        }

        return (node as StructuralTypeShaperExpression)?.StructuralType as IEntityType;
    }

    private sealed class OwnedValueFinder(IModel model) : System.Linq.Expressions.ExpressionVisitor
    {
        public IEntityType? Found { get; private set; }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is ProjectionBindingExpression)
            {
                Found ??= FindIn(node.Type);
                return node;
            }

            return node is StructuralTypeShaperExpression ? node : base.VisitExtension(node);
        }

        // The type itself, or an item of a list, a tuple or an anonymous object.
        private IEntityType? FindIn(Type type)
            => model.FindEntityTypes(type).FirstOrDefault(entityType => entityType.IsOwned())
               ?? (type.IsArray ? FindIn(type.GetElementType()!) : type.GetGenericArguments().Select(FindIn).FirstOrDefault(found => found != null));
    }

    /// <summary>Looks for a use of a selector's element other than a null test.</summary>
    private sealed class ElementUse(ParameterExpression element) : System.Linq.Expressions.ExpressionVisitor
    {
        private bool _found;

        public static bool IsIn(LambdaExpression selector)
        {
            var use = new ElementUse(selector.Parameters[0]);
            use.Visit(selector.Body);
            return use._found;
        }

        protected override Expression VisitBinary(BinaryExpression node)
            => FindNullTested(node)?.RemoveConvert() == element ? node : base.VisitBinary(node);

        protected override Expression VisitParameter(ParameterExpression node)
        {
            _found |= node == element;
            return node;
        }
    }

    private sealed class ValueReadUntracker : System.Linq.Expressions.ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
            => node != null && FindEntityOfValueRead(node) is { } entityType && OwnedNavigations(entityType).Any()
                ? MongoQueryContext.RunUntracked(node)
                : base.Visit(node);

        protected override Expression VisitMethodCall(MethodCallExpression node)
            => ReadsOnlyKeyOrNull(node)
                ? node.Update(
                    null,
                    node.Arguments.Select(
                        argument => FindEntityType(argument) is { } entityType && OwnedNavigations(entityType).Any()
                            ? MongoQueryContext.RunUntracked(argument)
                            : Visit(argument)!))
                : base.VisitMethodCall(node);
    }
}
