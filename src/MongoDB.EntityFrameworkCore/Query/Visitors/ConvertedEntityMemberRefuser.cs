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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Refuses <c>((Guest)p).Id</c> where the conversion is an operator of the application's and <c>p</c> is an entity, an owned object or a complex value that has a
/// member of the same name (#795). The operator makes another object, but what looks a member up strips every cast, and would read the member of <c>p</c>.
/// </summary>
/// <remarks>A member that <c>p</c> doesn't have is found nowhere: the client reads it from the converted object, or the query is refused.</remarks>
internal sealed class ConvertedEntityMemberRefuser(IModel model, Expression? query) : System.Linq.Expressions.ExpressionVisitor
{
    /// <summary>Throws if <paramref name="expression"/>, a part of <paramref name="query"/>, reads such a member.</summary>
    public static void Check(Expression expression, IModel model, Expression? query)
        => new ConvertedEntityMemberRefuser(model, query).Visit(expression);

    protected override Expression VisitMember(MemberExpression node)
    {
        if (node.Expression is not null)
            Check(node.Expression, node.Member.Name);

        return base.VisitMember(node);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.TryGetEFPropertyArguments(out var source, out var name))
            Check(source, name);

        return base.VisitMethodCall(node);
    }

    private void Check(Expression source, string memberName)
    {
        var conversion = source;
        while (conversion is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs, Method: null } cast)
            conversion = cast.Operand;

        if (conversion is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: not null, Operand: var operand }
            && IsOfRow(operand)
            && TypesOf(MemberOwnerType.Of(operand)).Any(type => HasMember(type, memberName)))
        {
            throw QueryRefusal.Explicit(query, QueryLimitations.MemberOfConvertedEntity(operand.Type, conversion.Type, memberName));
        }
    }

    // Not a captured object, which is converted before the query runs.
    private static bool IsOfRow(Expression operand)
        => ExpressionSearch.Contains(
            operand, node => node is EntityQueryRootExpression || node is ParameterExpression && !NativeQueryParameter.TryGetQueryParameterName(node, out _));

    private IEnumerable<ITypeBase> TypesOf(Type clrType)
        => model.GetEntityTypes().SelectMany(WithComplexTypes).Where(type => type.ClrType.IsAssignableTo(clrType) || clrType.IsAssignableTo(type.ClrType));

    private static IEnumerable<ITypeBase> WithComplexTypes(ITypeBase type)
        => type.GetComplexProperties().SelectMany(property => WithComplexTypes(property.ComplexType)).Prepend(type);

    private static bool HasMember(ITypeBase type, string name)
        => type.FindMembersInHierarchy(name).Any();
}
