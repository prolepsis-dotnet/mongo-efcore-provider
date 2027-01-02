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
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Serializers;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Whether two properties store equal CLR values as the same BSON, so the server can compare one property's stored
/// values with the other's and either property's serializer can read both back. DateTimeKind read-back is checked
/// separately (<see cref="NativeDateTimeKindReadBack"/>), and BinaryVector storage isn't covered.
/// </summary>
/// <remarks>
/// Shared by the anonymous-key join's per-member pairs (<c>TryResolveAnonymousKeyJoinFields</c>) and the projected set
/// op's per-alias operands (<c>OperandSerializationsMatch</c>); callers keep their own pre-checks. Mirrors what
/// <see cref="Serializers.BsonSerializerFactory"/> builds: the type mapping's converter, then <c>BsonRepresentation</c>. An
/// enum stored as a string on one side and an int on the other never matches in the database.
/// </remarks>
internal static class StoredSerialization
{
    // The key is read back from _id through a generic CLR-type serializer (no backing IProperty), which only reproduces default/identity serialization; a value
    // converter or non-default BsonRepresentation would throw or return the raw stored value, so such keys decline. Accumulator operands are held to the same
    // rule ($sum/$max reduce the stored form). Also used by TranslateOfType's discriminator guard and as the strict half of StoredOrdering.PreservesClrOrdering (EF-337).
    internal static bool HasDefaultKeySerialization(IProperty property)
        => property.GetValueConverter() == null
           && property.GetTypeMapping().Converter == null
           && (HasDefaultRepresentation(property) || IsRepresentationIgnored(property));

    /// <summary>
    /// Whether <paramref name="property"/> has no <c>BsonRepresentation</c>, or one that changes nothing because its type (or the type that its
    /// converter gives) is stored like that without it, as with <c>[BsonRepresentation(BsonType.String)]</c> on a <c>string</c> (#740).
    /// </summary>
    /// <remarks>
    /// Not if numbers can be truncated or overflow: then the client reads a stored <c>4.75</c> as <c>4</c>, which the server doesn't. Nor for a
    /// <c>Guid</c>: with a representation, the driver no longer knows which binary form it has. Nor for a type
    /// that does worse without a representation (<see cref="DoesWorseWithoutRepresentation"/>). What is stored for a <c>decimal</c> is the same,
    /// but with <c>[BsonRepresentation]</c> reading a number with more digits than a <c>decimal</c> has throws, where it is rounded without it.
    /// </remarks>
    internal static bool HasDefaultRepresentation(IReadOnlyProperty property)
    {
        if (property.GetBsonRepresentation() is not { } representation)
        {
            return true;
        }

        var converter = property.FindTypeMapping()?.Converter ?? property.GetValueConverter();
        var type = (converter?.ProviderClrType ?? property.ClrType).UnwrapNullableType();
        return type != typeof(Guid)
               && !DoesWorseWithoutRepresentation(type)
               && BsonSerializerFactory.CreateTypeSerializer(type) is IRepresentationConfigurable serializer
               && serializer.Representation == representation.BsonType
               && (serializer is not IRepresentationConverterConfigurable
                   || representation is { AllowOverflow: not true, AllowTruncation: not true });
    }

    /// <summary>
    /// Whether queries over a property of <paramref name="type"/> without a <c>BsonRepresentation</c> are wrong or refused where those over one with the
    /// default representation are right, because a final Select then computes on the client. Until that is mended, the representation counts as another form.
    /// </summary>
    /// <remarks>
    /// The server makes another text of a date or a <c>float</c> than .NET (#608), and computes with a <c>float</c> as a <c>double</c>. Dates of two
    /// kinds can't be mixed. An enum of <c>uint</c> or <c>ulong</c> isn't computed with, because its larger values are stored as negative numbers.
    /// </remarks>
    private static bool DoesWorseWithoutRepresentation(Type type)
        => type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly)
           || type == typeof(float) || type == typeof(byte[])
           || type.IsEnum && Enum.GetUnderlyingType(type) is var underlying && (underlying == typeof(uint) || underlying == typeof(ulong));

    /// <summary>
    /// Whether a value of <paramref name="property"/> that a <c>$group</c> passes on can be read by its C# type alone. Not so for a binary vector, which the
    /// serializer of an array or a memory can't read (#739). For what the server does with the value, ask <see cref="HasDefaultKeySerialization"/>.
    /// </summary>
    internal static bool IsReadByType(IProperty property)
        => HasDefaultKeySerialization(property) && property.GetBinaryVectorDataType() is null;

    // A representation is one of a scalar: the serializer of a collection doesn't take it, so its items are stored as if there were none.
    private static bool IsRepresentationIgnored(IProperty property)
        => property.ClrType != typeof(string)
           && property.ClrType.TryGetEnumerableElementType() is not null
           && BsonSerializerFactory.GetPropertySerializationInfo(property).Serializer is IBsonArraySerializer and not IRepresentationConfigurable;

    /// <summary>
    /// Equal <see cref="MongoPropertyExtensions.GetBsonRepresentation"/>, or none that changes anything, and equivalent effective converters. The configured
    /// provider-type annotation isn't compared: the serializer reads only the effective converter, representation and CLR type.
    /// </summary>
    internal static bool StoredAlike(IProperty property1, IProperty property2)
        => (property1.GetBsonRepresentation() == property2.GetBsonRepresentation()
            || HasDefaultRepresentation(property1) && HasDefaultRepresentation(property2))
           && ConvertersEquivalent(EffectiveConverter(property1), EffectiveConverter(property2));

    /// <summary>Whether <paramref name="source"/>'s stored value is also <paramref name="target"/>'s stored form of it.</summary>
    internal static bool StoredAsTargetIs(IProperty source, IProperty target)
        => source.ClrType.UnwrapNullableType() == target.ClrType.UnwrapNullableType() && StoredAlike(source, target);

    /// <summary>
    /// Whether two values of <paramref name="property"/> are equal exactly if what is stored for them is, and every value can be stored. Not so for a
    /// number as text (<c>1.0m == 1m</c>), text as an <c>ObjectId</c> (which other text can't be) or a converter of the user's, which can also read what
    /// is stored as null.
    /// </summary>
    internal static bool PreservesClrEquality(IProperty property)
    {
        var type = property.ClrType.UnwrapNullableType();
        return HasDefaultKeySerialization(property)
               || (type.IsEnum || type == typeof(Guid) || type == typeof(bool))
               && (EffectiveConverter(property)?.GetType() is not { } converter
                   || converter == typeof(GuidToStringConverter)
                   || converter == typeof(BoolToStringConverter)
                   || converter.IsGenericType
                   && converter.GetGenericTypeDefinition() is var definition
                   && (definition == typeof(EnumToStringConverter<>)
                       || definition == typeof(EnumToNumberConverter<,>)
                       || definition == typeof(BoolToZeroOneConverter<>)));
    }

    /// <summary>
    /// The converter <see cref="Serializers.BsonSerializerFactory"/> wraps: the type mapping's, which also covers one derived
    /// from the provider type alone (<c>HasConversion&lt;string&gt;()</c>) that <c>GetValueConverter()</c> doesn't report.
    /// </summary>
    private static ValueConverter? EffectiveConverter(IProperty property)
        => property.FindTypeMapping()?.Converter ?? property.GetValueConverter();

    /// <summary>The types that <paramref name="value"/>, which a query selects as an <see cref="object"/>, can have, without that of a null.</summary>
    internal static IReadOnlySet<Type> TypesOfObject(Expression value)
        => ValuesOfObject(value).Select(v => v.Type.UnwrapNullableType()).ToHashSet();

    /// <summary>The values that <paramref name="value"/> can have, through the branches of <c>?:</c> and <c>??</c> and without the cast to <see cref="object"/>.</summary>
    internal static IEnumerable<Expression> ValuesOfObject(Expression value)
        => value switch
        {
            ConstantExpression { Value: null } => [],
            { Type.IsValueType: true } => [value],
            // Not a cast of the user's own, `(string)x.Code`.
            UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null } convert => ValuesOfObject(convert.Operand),
            ConditionalExpression conditional => ValuesOfObject(conditional.IfTrue).Concat(ValuesOfObject(conditional.IfFalse)),
            BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce => ValuesOfObject(coalesce.Left).Concat(ValuesOfObject(coalesce.Right)),
            _ => [value]
        };

    /// <summary>
    /// Whether the server can take values of two of <paramref name="types"/> for equal, which as objects never are: <c>16</c>, <c>16L</c> and <c>16m</c>,
    /// or an enum and its number.
    /// </summary>
    internal static bool CanBeStoredEqual(IReadOnlySet<Type> types)
    {
        var list = types.ToList();
        return list.Where((first, i) => list.Skip(i + 1).Any(second => Form(first) is var form1 && Form(second) is var form2
                                                                      && form1 != BsonType.Undefined && form2 != BsonType.Undefined
                                                                      && (form1 == form2 || form1 == BsonType.Null || form2 == BsonType.Null))).Any();

        // Undefined for a type that has a form of its own, and Null for one whose form isn't known here.
        static BsonType Form(Type type)
            => type.IsEnum || type == typeof(Decimal128) || type == typeof(decimal) || type.IsPrimitive && type != typeof(bool) && type != typeof(char) ? BsonType.Double
                : type == typeof(string) ? BsonType.String
                : type == typeof(DateTime) ? BsonType.DateTime
                : type == typeof(bool) || type == typeof(Guid) || type == typeof(ObjectId) || type == typeof(byte[]) ? BsonType.Undefined
                : BsonType.Null;
    }

    /// <summary>
    /// Whether the server gives <paramref name="value"/>, which a query selects as an <see cref="object"/>, as the type that it has in C#, so that it can be
    /// read without that. Not so for a <c>decimal</c> or an enum, nor for a number that the server computes as another type: a cast to a wider
    /// type leaves an <c>int</c> as it is, a count is an <c>int</c>, and the quotient of two whole numbers is a <c>long</c>. A <c>Guid</c> can't be read
    /// without its type either, unless the application has registered a serializer for it (the functional tests do).
    /// </summary>
    /// <remarks>A date's kind and how a property is stored (<see cref="HasDefaultKeySerialization"/>) aren't looked at.</remarks>
    internal static bool IsReadAsItsTypeWithoutSerializer(Expression value)
    {
        switch (value)
        {
            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert
                when !convert.Type.IsValueType && convert.Method is null || convert.Type.UnwrapNullableType() == convert.Operand.Type.UnwrapNullableType():
                return IsReadAsItsTypeWithoutSerializer(convert.Operand);
            case ConstantExpression { Value: null }:
                return true;
            case ConditionalExpression conditional:
                return IsReadAsItsTypeWithoutSerializer(conditional.IfTrue) && IsReadAsItsTypeWithoutSerializer(conditional.IfFalse);
            case BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce:
                return IsReadAsItsTypeWithoutSerializer(coalesce.Left) && IsReadAsItsTypeWithoutSerializer(coalesce.Right);
        }

        var type = value.Type.UnwrapNullableType();
        return type == typeof(int) || type == typeof(long) || type == typeof(double)
            ? IsComputedAsItsType(value)
            : type == typeof(bool) || type == typeof(string) || type == typeof(DateTime) || type == typeof(ObjectId)
              || type == typeof(Decimal128);

        static bool IsComputedAsItsType(Expression value)
        {
            var type = value.Type.UnwrapNullableType();
            switch (value)
            {
                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert:
                    var from = convert.Operand.Type.UnwrapNullableType();
                    return from == type
                        ? IsComputedAsItsType(convert.Operand)
                        : type == typeof(int) || from == typeof(float) || from == typeof(double) || from == typeof(decimal);
                case UnaryExpression { NodeType: ExpressionType.Negate or ExpressionType.NegateChecked } negate:
                    return IsComputedAsItsType(negate.Operand);
                case BinaryExpression { NodeType: ExpressionType.Divide } when type != typeof(double):
                    return type == typeof(long);
                // The wider type of the operands. An int beside a long that is an int as well is one.
                case BinaryExpression binary when type == typeof(int):
                    return IsComputedAsItsType(binary.Left) && IsComputedAsItsType(binary.Right);
                case BinaryExpression binary:
                    return IsComputedAsItsType(binary.Left) || IsComputedAsItsType(binary.Right);
                case ConditionalExpression conditional:
                    return IsComputedAsItsType(conditional.IfTrue) && IsComputedAsItsType(conditional.IfFalse);
                // `((long?)o.Count).Value`
                case MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullable } when nullable.Type.UnwrapNullableType() == type:
                    return IsComputedAsItsType(nullable);
                case MethodCallExpression { Method.Name: nameof(Nullable<int>.GetValueOrDefault), Object: { } nullable } when nullable.Type.UnwrapNullableType() == type:
                    return IsComputedAsItsType(nullable);
                case MethodCallExpression { Method.Name: nameof(Enumerable.LongCount) }:
                    return false;
                case MethodCallExpression { Method.Name: nameof(Enumerable.Sum) or nameof(Enumerable.Min) or nameof(Enumerable.Max) } aggregate
                    when aggregate.Arguments.Count == 2 && aggregate.Arguments[1].UnwrapLambdaFromQuote() is { } selector:
                    return IsComputedAsItsType(selector.Body);
                case MethodCallExpression { Method.Name: nameof(Enumerable.Average) or nameof(Enumerable.Count) }:
                    return true;
                case MethodCallExpression { Method.DeclaringType: var declaring } math when declaring == typeof(Math):
                    return math.Arguments.All(a => a.Type != type || IsComputedAsItsType(a));
                // `g.Select(o => (long)o.Count).Distinct().Sum()`, `g.Select(o => (long)o.Count).First()`
                case MethodCallExpression { Method.DeclaringType: var declaringType } call
                    when declaringType == typeof(Enumerable) || declaringType == typeof(Queryable):
                    for (var source = call.Arguments[0]; source is MethodCallExpression { Arguments.Count: > 0 } inner; source = inner.Arguments[0])
                    {
                        if (inner is { Method.Name: nameof(Enumerable.Select), Arguments: [_, var selected] })
                            return IsComputedAsItsType(selected.UnwrapLambdaFromQuote().Body);
                    }

                    return true;
                default:
                    return true;
            }
        }
    }

    /// <summary>
    /// Whether two converters encode every value identically: both absent, the same instance, or the same converter
    /// type with the same provider type and structurally equal to- and from-provider expressions.
    /// </summary>
    /// <remarks>
    /// EF value converters have no equality; their encoding is their expressions, whose constants or captured closures choose
    /// it (<c>BoolToStringConverter("N", "Y")</c> vs <c>("F", "T")</c>). Closures compare by reference, so separately created
    /// closures decline even when they would encode alike. Assumes behaviour is fully described by the expressions: a subclass
    /// overriding <c>ConvertToProviderTyped</c> with outside state, or a captured constant with a lax <c>Equals</c>, defeats it.
    /// </remarks>
    internal static bool ConvertersEquivalent(ValueConverter? converter1, ValueConverter? converter2)
        => (converter1, converter2) switch
        {
            (null, null) => true,
            ({ } c1, { } c2) when ReferenceEquals(c1, c2) => true,
            ({ } c1, { } c2) => c1.GetType() == c2.GetType()
                                && c1.ProviderClrType == c2.ProviderClrType
                                && ExpressionEqualityComparer.Instance.Equals(
                                    c1.ConvertToProviderExpression, c2.ConvertToProviderExpression)
                                && ExpressionEqualityComparer.Instance.Equals(
                                    c1.ConvertFromProviderExpression, c2.ConvertFromProviderExpression),
            _ => false
        };
}
