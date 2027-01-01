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

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// <see cref="MongoExpressionTranslator"/> — <c>x.Name[0] == 'a'</c> and <c>!=</c> against a constant or captured character, as an
/// anchored regex over the field. Over objects an empty or null string throws here, so it is in neither answer.
/// </summary>
internal sealed partial class MongoExpressionTranslator
{
    private bool TryTranslateFirstCharacterComparison(BinaryExpression comparison, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;

        if (comparison.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual))
            return false;

        var other = comparison.Right;
        if (!TryMatchFirstCharacter(comparison.Left, out var text))
        {
            other = comparison.Left;
            if (!TryMatchFirstCharacter(comparison.Right, out text))
                return false;
        }

        if (!TryResolveInnerStringField(text, out var field) || TranslateCharacterCode(other) is not { } character)
            return false;

        result = new MongoRegexExpression(
            field, MongoRegexKind.FirstCharacter, character, negated: comparison.NodeType == ExpressionType.NotEqual);
        return true;
    }

    // `s[0]`, as the int that C# compares characters as.
    private static bool TryMatchFirstCharacter(Expression node, [NotNullWhen(true)] out Expression? text)
    {
        text = node is UnaryExpression
        {
            NodeType: ExpressionType.Convert,
            Operand: MethodCallExpression
            {
                Method.Name: "get_Chars",
                Object: { } receiver,
                Arguments: [ConstantExpression { Value: 0 }]
            }
        } && node.Type == typeof(int) && receiver.Type == typeof(string)
            ? receiver
            : null;

        return text is not null;
    }

    // The other side: a literal arrives as its code, a captured char still cast to int.
    private static MongoExpression? TranslateCharacterCode(Expression node)
        => node switch
        {
            ConstantExpression { Value: int code } when code is >= char.MinValue and <= char.MaxValue && !char.IsSurrogate((char)code)
                => new MongoConstantExpression(((char)code).ToString(), forSerialization: null),
            UnaryExpression { NodeType: ExpressionType.Convert, Operand: { } character }
                when node.Type == typeof(int) && character.Type == typeof(char)
                                             && NativeQueryParameter.TryGetQueryParameterName(character, out _)
                => TranslateCharAsString(character),
            _ => null
        };
}
