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

using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Keeps EF Core from changing <c>o.Lines == null</c> over a collection navigation to <c>o == null</c>, which is never true, by a cast that it doesn't
/// look through. <c>!=</c> would be true for every document, also in <c>ExecuteDelete</c> (#764).
/// </summary>
internal sealed class EntityFrameworkDetourExpressionVisitor(IModel model) : ExpressionVisitor
{
    protected override Expression VisitBinary(BinaryExpression node)
    {
        var visited = base.VisitBinary(node);
        return visited is BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual } comparison
            ? IsNull(comparison.Right) && IsCollectionNavigation(comparison.Left) ? CompareWithNull(comparison.Left, comparison.NodeType)
                : IsNull(comparison.Left) && IsCollectionNavigation(comparison.Right) ? CompareWithNull(comparison.Right, comparison.NodeType)
                : visited
            : visited;
    }

    // The member can be declared in a base class or an interface that isn't in the model, and its class can be owned in several places. So the navigation
    // is looked for by its name in every type that the object can have.
    private bool IsCollectionNavigation(Expression node)
    {
        var (owner, name) = node switch
        {
            MemberExpression { Expression: { } instance, Member.Name: var member } => (instance, member),
            MethodCallExpression call when call.TryGetEFPropertyArguments(out var instance, out var property) => (instance, property),
            _ => (null, null)
        };

        if (owner is null)
            return false;

        // A collection that isn't owned is null only if its object is missing. So EF Core is right about one behind a reference: `o.Customer.Orders == null` is
        // `o.Customer == null`. One of the row itself is never null, and ExecuteDelete refuses the test only if it is kept.
        var isOfRow = owner.RemoveConvert() is ParameterExpression;
        return model.GetEntityTypes().Any(
            type => (owner.Type.IsAssignableFrom(type.ClrType) || type.ClrType.IsAssignableFrom(owner.Type))
                    && (type.FindNavigation(name!) is { IsCollection: true } navigation && (isOfRow || navigation.TargetEntityType.IsOwned())
                        || isOfRow && type.FindSkipNavigation(name!) is not null));
    }

    private static bool IsNull(Expression node)
        => node is ConstantExpression { Value: null };

    private static BinaryExpression CompareWithNull(Expression collection, ExpressionType comparison)
    {
        // `((Base)o).Lines` is `o.Lines`. The translator doesn't know a class that isn't in the model.
        if (collection is MemberExpression { Expression: UnaryExpression { NodeType: ExpressionType.Convert, Type: { IsInterface: false } type, Operand: var operand }, Member: var member }
            && type.IsAssignableFrom(operand.Type))
        {
            collection = Expression.MakeMemberAccess(operand, member);
        }

        return Expression.MakeBinary(comparison, Expression.Convert(collection, collection.Type), Expression.Constant(null));
    }
}
