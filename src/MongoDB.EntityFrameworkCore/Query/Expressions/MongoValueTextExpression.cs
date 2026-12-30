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
using MongoDB.Bson;

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// What .NET's <c>ToString()</c> gives for a <see cref="bool"/> or an enum that is stored as a number: <c>True</c>, or the name of the value.
/// <c>$toString</c> would write the stored form (<c>true</c>, <c>1</c>). A null or missing value stays null.
/// </summary>
/// <remarks>
/// A value of the enum without a name is written as its number, as in .NET. <c>$expr</c>-only, like <see cref="MongoConcatExpression"/>.
/// </remarks>
internal sealed class MongoValueTextExpression : MongoExpression
{
    public MongoValueTextExpression(MongoExpression operand, Type valueType)
    {
        ValueType = Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (!CanWrite(ValueType))
        {
            throw new ArgumentException($"The server can't write the text of a '{valueType.Name}'.", nameof(valueType));
        }

        Operand = operand;
    }

    public MongoExpression Operand { get; }

    /// <summary>The <see cref="bool"/> or enum type, never a nullable one.</summary>
    public Type ValueType { get; }

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => [Operand];

    /// <inheritdoc />
    public override Type Type { get; } = typeof(string);

    /// <summary>The stored values that have a text of their own.</summary>
    public IEnumerable<(BsonValue Stored, string Text)> Texts
        => ValueType == typeof(bool)
            ? [(BsonBoolean.True, bool.TrueString), (BsonBoolean.False, bool.FalseString)]
            : Enum.GetValues(ValueType).Cast<object>().Distinct().Select(value => (ToStored(value), value.ToString()!));

    private static BsonValue ToStored(object value)
        => System.Convert.ToInt64(value) is var number && number is >= int.MinValue and <= int.MaxValue ? new BsonInt32((int)number) : new BsonInt64(number);

    /// <summary>
    /// Whether the server can write the text of a value of this type. Not that of a combination of flags, nor of an enum over an unsigned type that
    /// is stored as a signed one.
    /// </summary>
    public static bool CanWrite(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(bool)
               || type.IsEnum
               && !type.IsDefined(typeof(FlagsAttribute), inherit: false)
               && Enum.GetUnderlyingType(type) is var stored && stored != typeof(uint) && stored != typeof(ulong);
    }
}
