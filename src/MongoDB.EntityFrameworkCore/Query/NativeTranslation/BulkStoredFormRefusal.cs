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
            s => s is { IsSelfReferencing: true, Property: IProperty target } && !IsWritten(s.ValueExpression, target, model))?.Property;

    // The driver writes a value that doesn't read the document in the target's form where another branch reads a property that has it
    // (`x ? 3 : i.AsText` stores "3"), and as it is otherwise (`x ? 3 : 4` stores 3).
    private static bool IsWritten(Expression value, IProperty target, IReadOnlyModel model)
    {
        var reads = Values(value).Where(BulkTextFormRefusal.ReadsRow).ToList();

        return reads.All(read => IsWrittenInTheFormOf(read, target, model)) && (reads.Count > 0 || HoldsClrValue(target));
    }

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
            case MethodCallExpression call when TryGetElementValue(call, out var element):
                return Values(element);
            default:
                return [expression];
        }
    }

    // First, Single, Last and ElementAt over a projected collection give one of the projected values as it is.
    private static bool TryGetElementValue(MethodCallExpression call, [NotNullWhen(true)] out Expression? value)
    {
        value = null;
        if (!IsOperator(call)
            || call.Method.Name is not (nameof(Enumerable.First) or nameof(Enumerable.FirstOrDefault) or nameof(Enumerable.Single)
                or nameof(Enumerable.SingleOrDefault) or nameof(Enumerable.Last) or nameof(Enumerable.LastOrDefault)
                or nameof(Enumerable.ElementAt) or nameof(Enumerable.ElementAtOrDefault)))
        {
            return false;
        }

        // Filtering, ordering and paging in between don't change the values.
        for (var source = call.Arguments[0];
             source is MethodCallExpression inner && IsOperator(inner);
             source = inner.Arguments[0])
        {
            if (inner.Method.Name == nameof(Enumerable.Select))
            {
                value = inner.Arguments[1].UnwrapLambdaFromQuote().Body;
                return true;
            }
        }

        return false;
    }

    private static bool IsOperator(MethodCallExpression call)
        => call.Arguments.Count > 0
           && (call.Method.DeclaringType == typeof(Enumerable) || call.Method.DeclaringType == typeof(Queryable));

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

    /// <summary>
    /// The properties that <paramref name="value"/> may be a read of; none if it isn't a member or <c>EF.Property</c> read. One, where
    /// the path to it can be followed from an entity type; otherwise every mapping of a type with that CLR type.
    /// </summary>
    private static IEnumerable<IProperty> FindProperties(IReadOnlyModel model, Expression value)
    {
        if (!TryGetMember(value, out var instance, out var name))
        {
            return [];
        }

        if (FindType(model, instance)?.FindProperty(name) is IProperty property)
        {
            return [property];
        }

        return AllTypes(model)
            .Where(t => t.ClrType == instance.Type)
            .Select(t => t.FindProperty(name))
            .OfType<IProperty>();
    }

    // The type that an expression's value is mapped as, following navigations and complex properties from the entity it starts at.
    private static IReadOnlyTypeBase? FindType(IReadOnlyModel model, Expression expression)
    {
        if (expression is ParameterExpression)
        {
            return model.FindEntityType(expression.Type);
        }

        if (!TryGetMember(expression, out var instance, out var name) || FindType(model, instance) is not { } parent)
        {
            return null;
        }

        return (parent as IReadOnlyEntityType)?.FindNavigation(name)?.TargetEntityType
               ?? (IReadOnlyTypeBase?)parent.FindComplexProperty(name)?.ComplexType;
    }

    /// <summary>Whether <paramref name="value"/> is a member or <c>EF.Property</c> read, and of what.</summary>
    public static bool TryGetMember(Expression value, [NotNullWhen(true)] out Expression? instance, out string name)
    {
        switch (value)
        {
            case MemberExpression { Expression: { } target } member:
                (instance, name) = (target, member.Member.Name);
                return true;
            case MethodCallExpression call when call.Method.IsEFPropertyMethod()
                                                && call.Arguments[1] is ConstantExpression { Value: string propertyName }:
                var boxed = call.Arguments[0];
                while (boxed is UnaryExpression { NodeType: ExpressionType.Convert } boxing && boxing.Type == typeof(object))
                {
                    boxed = boxing.Operand;
                }

                (instance, name) = (boxed, propertyName);
                return true;
            default:
                (instance, name) = (null, "");
                return false;
        }
    }

    private static IEnumerable<IReadOnlyTypeBase> AllTypes(IReadOnlyModel model)
    {
        var pending = new Stack<IReadOnlyTypeBase>(model.GetEntityTypes());
        while (pending.TryPop(out var type))
        {
            yield return type;
            foreach (var complexProperty in type.GetComplexProperties())
            {
                pending.Push(complexProperty.ComplexType);
            }
        }
    }
}
