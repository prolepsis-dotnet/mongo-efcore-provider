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

using System.Linq;
using System.Linq.Expressions;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// <see cref="MongoExpressionTranslator"/> — <c>string.Trim()</c>/<c>TrimStart()</c>/<c>TrimEnd()</c> and their
/// <c>char</c>/<c>char[]</c> overloads. Driver-LINQ only translates zero-arg <c>Trim</c> and <c>char[]</c>
/// <c>TrimStart</c>/<c>TrimEnd</c>, so the other overloads have no fallback.
/// </summary>
internal sealed partial class MongoExpressionTranslator
{
    private bool TryTranslateTrim(MethodCallExpression call, out MongoExpression? result)
    {
        result = null;

        if (call.Method.IsStatic || call.Object is null || call.Object.Type != typeof(string))
            return false;

        MongoTrimSide side;
        switch (call.Method.Name)
        {
            case nameof(string.Trim):
                side = MongoTrimSide.Both;
                break;
            case nameof(string.TrimStart):
                side = MongoTrimSide.Start;
                break;
            case nameof(string.TrimEnd):
                side = MongoTrimSide.End;
                break;
            default:
                return false;
        }

        if (!TryTranslateValue(call.Object, out var source))
            return false;

        MongoExpression? chars = null;
        if (call.Arguments.Count == 1)
        {
            switch (call.Arguments[0])
            {
                case ConstantExpression { Value: char ch }:
                    chars = new MongoConstantExpression(ch.ToString(), forSerialization: null);
                    break;
                case ConstantExpression { Value: char[] or null } constant:
                    chars = TrimChars((char[]?)constant.Value);
                    break;
                case NewArrayExpression { Expressions: var elements }
                    when elements.All(e => e is ConstantExpression { Value: char }):
                    chars = TrimChars(elements.Select(e => (char)((ConstantExpression)e).Value!).ToArray());
                    break;
                case var argument when NativeQueryParameter.TryGetQueryParameterName(argument, out var name):
                    chars = new MongoParameterExpression(
                        $"{name}__mongo_trim", forSerialization: null, valueType: typeof(string),
                        explicitSerializer: StringSerializer.Instance,
                        runtimeEvaluator: values => values[name] switch
                        {
                            char c => c.ToString(),
                            char[] { Length: > 0 } several => new string(several),
                            _ => MongoAggregationExpressionRenderer.DotNetWhitespaceChars
                        });
                    break;
                default:
                    return false;
            }
        }
        else if (call.Arguments.Count > 1)
        {
            return false;
        }

        result = new MongoTrimExpression(source, side, chars);
        return true;
    }

    // Null or no characters trim white space, as in .NET; a null node says that.
    private static MongoConstantExpression? TrimChars(char[]? chars)
        => chars is { Length: > 0 } ? new MongoConstantExpression(new string(chars), forSerialization: null) : null;
}
