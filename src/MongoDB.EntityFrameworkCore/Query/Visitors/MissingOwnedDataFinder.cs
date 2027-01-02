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

using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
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
/// isn't expected.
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
                _missing ??= entityType.GetNavigations().Concat(entityType.GetDerivedNavigations())
                    .FirstOrDefault(navigation => navigation.IsEmbedded() && navigation.IsEagerLoaded && !included.Contains(navigation));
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

    // The elements of an owned collection are `Select(<the collection>, e => Include(e, ..))`: the Includes are those of the elements of the collection.
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node is not { Method.Name: nameof(Enumerable.Select), Arguments: [var source, LambdaExpression { Body: IncludeExpression } selector] }
            || node.Method.DeclaringType != typeof(Enumerable))
        {
            _included = [];
            return base.VisitMethodCall(node);
        }

        List<INavigationBase> included = [];
        for (var element = selector.Body; element is IncludeExpression include; element = include.EntityExpression)
        {
            _included = [];
            Visit(include.NavigationExpression);
            included.Add(include.Navigation);
        }

        _included = included;
        Visit(source);
        _included = [];
        return node;
    }
}
