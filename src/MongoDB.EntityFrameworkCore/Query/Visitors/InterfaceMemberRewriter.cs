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
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Reads a member through the type that has it instead of through an interface: <c>((ISoftDelete)e).IsDeleted</c>, which is what a helper
/// that is generic over the interface writes, becomes <c>e.IsDeleted</c>, the member that is mapped.
/// </summary>
internal sealed class InterfaceMemberRewriter : ExpressionVisitor
{
    protected override Expression VisitMember(MemberExpression node)
    {
        var visited = base.VisitMember(node);
        return visited is MemberExpression { Member: PropertyInfo { DeclaringType.IsInterface: true } property, Expression: { } receiver }
               && MemberOwnerType.StripCasts(receiver) is var operand
               && FindImplementation(property, operand.Type) is { } implementation
            ? Expression.Property(operand, implementation)
            : visited;
    }

    // The public property whose getter implements the interface's. A member that is implemented explicitly, or by the interface itself, has none.
    private static PropertyInfo? FindImplementation(PropertyInfo property, Type type)
    {
        // The interfaces of a collection are those of any sequence, and have translations of their own.
        if (type.IsInterface || type.IsArray || typeof(IEnumerable).IsAssignableFrom(type)
            || property.GetIndexParameters().Length > 0
            || property.GetMethod is not { } getter
            || !property.DeclaringType!.IsAssignableFrom(type))
        {
            return null;
        }

        var map = type.GetInterfaceMap(property.DeclaringType);
        var target = map.TargetMethods[Array.IndexOf(map.InterfaceMethods, getter)];

        for (var declaring = type; declaring != null; declaring = declaring.BaseType)
        {
            var implementation = declaring
                .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .FirstOrDefault(p => p.PropertyType == property.PropertyType && p.GetMethod is { } get
                    && get.MethodHandle == target.MethodHandle);
            if (implementation != null)
                return implementation;
        }

        return null;
    }
}
