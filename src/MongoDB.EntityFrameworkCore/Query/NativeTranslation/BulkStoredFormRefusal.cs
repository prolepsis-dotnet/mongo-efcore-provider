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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Finds where an <c>ExecuteUpdate</c> that the driver renders would write a value that reads the document in another form than the
/// target property is stored in: a number into a property stored as text, or stored text into a number, an enum or a date. The driver
/// takes such a value as the server holds it, so the document would no longer match filters on the property, or could not be read.
/// </summary>
internal static class BulkStoredFormRefusal
{
    /// <summary>The first target of such a setter, or <see langword="null"/>.</summary>
    public static IPropertyBase? Find(IEnumerable<MongoNonQueryExpression.Setter> setters, IReadOnlyModel model)
        => setters.FirstOrDefault(
            s => s is { IsSelfReferencing: true, Property: IProperty target }
                 && !Values(s.ValueExpression).All(value => IsWrittenInTheFormOf(value, target, model)))?.Property;

    public static string Message(IPropertyBase target)
        => $"The value for '{target.DeclaringType.DisplayName()}.{target.Name}' would be written in another form than the one the "
           + "property is stored in. Pass a constant or a captured value, or load the entities and use SaveChanges.";

    /// <summary>Whether <paramref name="source"/>'s stored value is also <paramref name="target"/>'s stored form of it.</summary>
    public static bool IsStoredAsTargetIs(IProperty source, IProperty target)
        => source.ClrType.UnwrapNullableType() == target.ClrType.UnwrapNullableType()
           && StoredSerialization.StoredAlike(source, target);

    // The values that can be written as they are: each branch of a conditional or of ??, under any conversion.
    private static IEnumerable<Expression> Values(Expression expression)
    {
        switch (expression)
        {
            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert:
                return Values(convert.Operand);
            case ConditionalExpression conditional:
                return Values(conditional.IfTrue).Concat(Values(conditional.IfFalse));
            case BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce:
                return Values(coalesce.Left).Concat(Values(coalesce.Right));
            case MemberExpression { Member.Name: "Value", Expression: { } nullable }
                when Nullable.GetUnderlyingType(nullable.Type) != null:
                return Values(nullable);
            default:
                return [expression];
        }
    }

    private static bool IsWrittenInTheFormOf(Expression value, IProperty target, IReadOnlyModel model)
    {
        var sources = FindProperties(model, value).ToList();

        // Anything but a property read back is computed: the server's value is the CLR value.
        return sources.Count == 0
            ? HoldsClrValue(target)
            : sources.All(source => IsStoredAsTargetIs(source, target) || (HoldsClrValue(source) && HoldsClrValue(target)));
    }

    // A number stored as another type of number is still the number.
    private static bool HoldsClrValue(IProperty property)
        => StoredOrdering.PreservesClrValueForComputation(property)
           || (property.GetBsonRepresentation()?.BsonType is BsonType.Int32 or BsonType.Int64 or BsonType.Double or BsonType.Decimal128
               && property.GetValueConverter() == null
               && property.GetTypeMapping().Converter == null
               && property.ClrType.UnwrapNullableType() is var type
               && (type.IsPrimitive && type != typeof(bool) && type != typeof(char) || type == typeof(decimal) || type.IsEnum));

    /// <summary>The properties that <paramref name="value"/> may be a read of; none if it isn't a member or <c>EF.Property</c> read.</summary>
    public static IEnumerable<IProperty> FindProperties(IReadOnlyModel model, Expression value)
    {
        if (!TryGetMember(value, out var declaringType, out var name))
        {
            return [];
        }

        return AllTypes(model)
            .Where(t => t.ClrType == declaringType)
            .Select(t => t.FindProperty(name))
            .OfType<IProperty>();
    }

    private static bool TryGetMember(Expression value, out Type declaringType, out string name)
    {
        switch (value)
        {
            case MemberExpression { Expression: { } instance } member:
                (declaringType, name) = (instance.Type, member.Member.Name);
                return true;
            case MethodCallExpression call when call.Method.IsEFPropertyMethod()
                                                && call.Arguments[1] is ConstantExpression { Value: string propertyName }:
                var target = call.Arguments[0];
                while (target is UnaryExpression { NodeType: ExpressionType.Convert } boxing && boxing.Type == typeof(object))
                {
                    target = boxing.Operand;
                }

                (declaringType, name) = (target.Type, propertyName);
                return true;
            default:
                (declaringType, name) = (typeof(object), "");
                return false;
        }
    }

    private static IEnumerable<IReadOnlyTypeBase> AllTypes(IReadOnlyModel model)
    {
        var pending = new Stack<IReadOnlyTypeBase>(model.GetEntityTypes());
        while (pending.TryPop(out var type))
        {
            yield return type;
#if !EF8 && !EF9
            foreach (var complexProperty in type.GetComplexProperties())
            {
                pending.Push(complexProperty.ComplexType);
            }
#endif
        }
    }
}
