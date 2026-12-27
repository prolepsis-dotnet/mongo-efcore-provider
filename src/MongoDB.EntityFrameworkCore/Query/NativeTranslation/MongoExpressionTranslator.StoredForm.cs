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
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

// A value that a bulk update writes into a property has to be in the form the property is stored in.
internal sealed partial class MongoExpressionTranslator
{
    /// <summary>
    /// The value of a bulk setter without computing anything on the server: each branch of a conditional or of <c>??</c> is a constant
    /// or a captured value, serialized as <paramref name="target"/> is, or a property whose stored value is already in that form.
    /// </summary>
    public bool TryTranslateInStoredForm(Expression value, IProperty target, [NotNullWhen(true)] out MongoExpression? result)
        => (result = TranslateInStoredForm(value, target)) is not null;

    /// <summary>
    /// <c>x.P.ToString()</c> written to a plain string property, where <c>P</c> is an enum that is stored as its name: the stored
    /// value is the text.
    /// </summary>
    public bool TryTranslateStoredEnumName(Expression value, IProperty target, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        if (value is not MethodCallExpression { Method.Name: nameof(ToString), Object: { } receiver, Arguments.Count: 0 }
            || target.ClrType != typeof(string)
            || !StoredSerialization.HasDefaultKeySerialization(target))
        {
            return false;
        }

        while (receiver is UnaryExpression { NodeType: ExpressionType.Convert } boxing
               && (boxing.Type == typeof(object) || boxing.Type == typeof(Enum)))
        {
            receiver = boxing.Operand;
        }

        if (!receiver.Type.IsEnum
            || !TryResolveMember(receiver, out var property, out var fieldPath, out var isOuter)
            || isOuter
            || !IsAlwaysStored(property)
            || !(StoredOrdering.IsStoredAsToString(property)
                 || (property.GetBsonRepresentation()?.BsonType == BsonType.String
                     && property.GetValueConverter() == null
                     && property.GetTypeMapping().Converter == null)))
        {
            return false;
        }

        result = ValueScopeField(property, fieldPath!, receiver);
        return true;
    }

    private MongoExpression? TranslateInStoredForm(Expression node, IProperty target, bool mayBeMissing = false)
    {
        switch (node)
        {
            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert:
                if (convert.Operand is ConstantExpression { Value: null } nothing)
                {
                    return TranslateValue(nothing, target);
                }

                // To a nullable type and back, which leaves the value as it is.
                return convert.Type.UnwrapNullableType() == convert.Operand.Type.UnwrapNullableType()
                    ? TranslateInStoredForm(convert.Operand, target, mayBeMissing)
                    : null;

            case MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullable }
                when Nullable.GetUnderlyingType(nullable.Type) != null:
                return TranslateInStoredForm(nullable, target, mayBeMissing);

            case ConditionalExpression conditional:
                return TryTranslate(conditional.Test, out var test)
                       && TranslateInStoredForm(conditional.IfTrue, target) is { } ifTrue
                       && TranslateInStoredForm(conditional.IfFalse, target) is { } ifFalse
                    ? new MongoConditionalExpression(test, ifTrue, ifFalse)
                    : null;

            case BinaryExpression { NodeType: ExpressionType.Coalesce, Conversion: null } coalesce:
                return TranslateInStoredForm(coalesce.Left, target, mayBeMissing: true) is { } left
                       && TranslateInStoredForm(coalesce.Right, target) is { } right
                    ? new MongoCoalesceExpression(left, right)
                    : null;
        }

        if (TryResolveMember(node, out var source, out var fieldPath, out var isOuter))
        {
            // A number stored as another type of number is still the number.
            return !isOuter
                   && (mayBeMissing || IsAlwaysStored(source))
                   && (StoredSerialization.StoredAsTargetIs(source, target)
                       || (StoredOrdering.StoresClrValue(source) && StoredOrdering.StoresClrValue(target)))
                ? ValueScopeField(source, fieldPath!, node)
                : null;
        }

        return TranslateValue(node, target);
    }

    // Whether every document has the property: it is reached only through required complex properties and required owned references.
    // A $set of the value of a missing field removes the target field.
    private static bool IsAlwaysStored(IProperty property)
    {
        var type = property.DeclaringType;
        while (type is IComplexType complexType)
        {
            if (complexType.ComplexProperty.IsNullable)
            {
                return false;
            }

            type = complexType.ComplexProperty.DeclaringType;
        }

        var entityType = (IEntityType)type;
        while (entityType.FindOwnership() is { } ownership)
        {
            if (!ownership.IsUnique || !ownership.IsRequiredDependent)
            {
                return false;
            }

            entityType = ownership.PrincipalEntityType;
        }

        return true;
    }
}
