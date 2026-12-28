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
using System.Linq;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Makes the server calculate a <see cref="decimal"/> as one (#271). A widening cast is dropped when an operand is translated, so
/// <c>(decimal)x.K</c> reaches the server as the whole number that is stored. The server divides and averages whole numbers as doubles, and turns
/// a sum or product that doesn't fit in a long into one, which leaves about 15 digits.
/// </summary>
/// <remarks>
/// Only for a value that is calculated with. A cast that is projected, compared or sorted by is the same number without a conversion, and a
/// conversion would read a missing field as null and keep an index from being used.
/// </remarks>
internal static class ExactDecimal
{
    /// <summary>
    /// <paramref name="value"/>, converted to a Decimal128 if <paramref name="resultType"/> is <see cref="decimal"/> and it might not be one. One such
    /// operand makes the server do the whole calculation in decimal.
    /// </summary>
    internal static MongoExpression Ensure(MongoExpression value, Type resultType)
        => resultType.UnwrapNullableType() == typeof(decimal) && !IsDecimal128(value)
            ? new MongoConvertExpression(value, typeof(decimal))
            : value;

    /// <summary><see cref="Ensure(MongoExpression, Type)"/> for the left operand of decimal arithmetic, unless the right one is a Decimal128.</summary>
    /// <remarks>The remainder of whole numbers is a whole number, so <c>%</c> is exact as it is, and <c>$mod</c> can stay in the query dialect.</remarks>
    internal static MongoExpression EnsureLeft(
        MongoBinaryOperator arithmetic, MongoExpression left, MongoExpression right, Type resultType)
        => arithmetic == MongoBinaryOperator.Modulo || IsDecimal128(right) ? left : Ensure(left, resultType);

    /// <summary>The operand of a <c>$sum</c> or <c>$avg</c> with a result of <paramref name="resultType"/>. Others don't calculate.</summary>
    internal static MongoExpression EnsureReduced(string operatorName, MongoExpression operand, Type resultType)
        => operatorName is "$sum" or "$avg" ? Ensure(operand, resultType) : operand;

    /// <summary>The array that a <c>Sum</c> or <c>Average</c> with a result of <paramref name="resultType"/> reduces.</summary>
    internal static MongoArrayExpression EnsureElements(MongoArrayExpression array, Type resultType)
    {
        if (resultType.UnwrapNullableType() != typeof(decimal) || !MayHoldOtherNumbers(array))
            return array;

        return array is { Operation: MongoArrayOperation.Map, Source: { } source, Argument: { } selector }
            ? source.Map(Ensure(selector, resultType), array.Element)
            : array.Map(new MongoConvertExpression(new MongoCurrentElementExpression(array.Element), typeof(decimal)), array.Element);
    }

    // A stored array of decimals holds Decimal128 values. Only a selector or a list written in the query can cast a whole number to one.
    private static bool MayHoldOtherNumbers(MongoArrayExpression array)
        => array.Operation == MongoArrayOperation.Map
            ? array.Argument is not { } selector || !IsDecimal128(selector)
            : (array.Source is { } source && MayHoldOtherNumbers(source))
              || (array.Second is { } second && MayHoldOtherNumbers(second))
              || array.Items?.Any(item => !IsDecimal128(item)) == true;

    // Whether the value is certainly a Decimal128 (or null, or missing). "No" only costs a conversion that does nothing.
    private static bool IsDecimal128(MongoExpression value)
        => value switch
        {
            MongoFieldExpression field => field.Property.ClrType.UnwrapNullableType() == typeof(decimal)
                                          && StoredSerialization.HasDefaultKeySerialization(field.Property),
            MongoOuterFieldExpression field => field.Property.ClrType.UnwrapNullableType() == typeof(decimal)
                                               && StoredSerialization.HasDefaultKeySerialization(field.Property),
            MongoConstantExpression { ForSerialization: null } constant => constant.Value is null or decimal,
            MongoConvertExpression convert => convert.Type.UnwrapNullableType() == typeof(decimal),
            MongoBinaryExpression { IsArithmetic: true } arithmetic => IsDecimal128(arithmetic.Left) || IsDecimal128(arithmetic.Right),
            MongoConditionalExpression conditional => IsDecimal128(conditional.IfTrue) && IsDecimal128(conditional.IfFalse),
            MongoCoalesceExpression coalesce => IsDecimal128(coalesce.Left) && IsDecimal128(coalesce.Right),
            _ => false
        };
}
