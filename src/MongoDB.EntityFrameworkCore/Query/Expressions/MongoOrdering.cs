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
using System.Linq.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>A single ordering key: selector plus direction.</summary>
/// <param name="KeySelector">The key.</param>
/// <param name="Ascending">The direction.</param>
/// <param name="MergesValues">
/// Whether the query casts the key so that different values can become the same (<see cref="CastMergesValues"/>). The key itself doesn't have the cast until another key follows (<see cref="BeforeAnotherKey"/>).
/// </param>
internal readonly record struct MongoOrdering(MongoExpression KeySelector, bool Ascending, bool MergesValues = false)
{
    /// <summary>
    /// Whether <paramref name="key"/> casts a number to a floating-point type that can't hold all of its digits: two values of a <see cref="long"/> can be
    /// the same <see cref="double"/>.
    /// </summary>
    public static bool CastMergesValues(Expression key)
    {
        for (; key is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } cast; key = cast.Operand)
        {
            var from = Type.GetTypeCode(cast.Operand.Type.UnwrapNullableType());
            var merges = Type.GetTypeCode(cast.Type.UnwrapNullableType()) switch
            {
                TypeCode.Double => from is TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Decimal,
                TypeCode.Single => from is TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Decimal or TypeCode.Double,
                _ => false
            };
            if (merges)
                return true;
        }

        return false;
    }

    /// <summary>
    /// This key with its cast to a <see cref="double"/>, if that makes different values the same, so that the next key decides their order. The last key
    /// leaves the cast out, because an index can then serve the <c>$sort</c>.
    /// </summary>
    public MongoOrdering BeforeAnotherKey()
        => MergesValues && MongoExpressionTranslator.IsLongToDouble(KeySelector.Type.UnwrapNullableType(), typeof(double))
            ? new MongoOrdering(new MongoConvertExpression(KeySelector, typeof(double)), Ascending)
            : this;

    /// <summary>
    /// Whether <paramref name="earlier"/> is the same element of the row, so that this key never changes the order and can't be in the <c>$sort</c> too.
    /// Computed keys are never the same, and neither is one after a cast that merges values, which this key puts in order.
    /// </summary>
    public bool IsDecidedBy(MongoOrdering earlier)
        => !earlier.MergesValues && (KeySelector, earlier.KeySelector) switch
        {
            (MongoFieldExpression a, MongoFieldExpression b) => a.ElementName == b.ElementName,
            (MongoElementRefExpression a, MongoElementRefExpression b) => a.Path == b.Path
                && a.NullSafe == b.NullSafe
                && a.ThrowsOnNull == b.ThrowsOnNull
                && a.ComputedTime == b.ComputedTime
                && a.ValueProperty == b.ValueProperty
                && a.ComplexValue == b.ComplexValue
                && a.OwnedValue == b.OwnedValue,
            _ => false
        };
}
