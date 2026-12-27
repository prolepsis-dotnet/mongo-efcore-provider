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
/// <see cref="MongoExpressionTranslator"/>: <c>x.S.ToLower()/ToUpper() == constant</c> (either side, <c>==</c> or
/// <c>!=</c>, including <c>Invariant</c> forms). <c>$toLower</c>/<c>$toUpper</c> are ASCII-only, so a constant not
/// already in the target case folds to false/true; otherwise an anchored case-insensitive regex. The invariant,
/// culture-free mapping means Turkish-I and .NET vs server regex case-folding differences are accepted.
/// </summary>
internal sealed partial class MongoExpressionTranslator
{
    private bool TryTranslateCaseMappingComparison(BinaryExpression comparison, out MongoExpression? result)
    {
        result = null;
        if (comparison.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual))
            return false;

        var (callSide, constantSide) = IsCaseMappingCall(comparison.Left, out _, out _)
            ? (comparison.Left, comparison.Right)
            : (comparison.Right, comparison.Left);

        if (!IsCaseMappingCall(callSide, out var receiver, out var toUpper))
            return false;

        var valueSide = Unwrap(constantSide);
        var constant = (valueSide as ConstantExpression)?.Value as string;
        var captured = NativeQueryParameter.TryGetQueryParameterName(valueSide, out var parameterName);
        if ((constant is null && !captured) || !TryResolveInnerStringField(Unwrap(receiver), out var field))
            return false;

        var negated = comparison.NodeType == ExpressionType.NotEqual;
        if (constant is null)
        {
            result = new MongoRegexExpression(
                field, MongoRegexKind.Exact, CaseMappedTerm(parameterName!, toUpper), negated, caseInsensitive: true,
                nullOperand: new MongoParameterExpression(parameterName!, forSerialization: null, valueType: typeof(string)));
            return true;
        }

        var mapped = toUpper ? constant.ToUpperInvariant() : constant.ToLowerInvariant();
        if (mapped != constant)
        {
            result = new MongoConstantExpression(negated, forSerialization: null);
            return true;
        }

        result = new MongoRegexExpression(
            field, MongoRegexKind.Exact, new MongoConstantExpression(constant, field.Property), negated,
            caseInsensitive: true);
        return true;
    }

    // A captured term for a test of a case-mapped string: one that isn't already in that case matches nothing.
    private static MongoParameterExpression CaseMappedTerm(string parameterName, bool toUpper)
        => new(
            $"{parameterName}__mongo_{(toUpper ? "upper" : "lower")}", forSerialization: null, valueType: typeof(string),
            runtimeEvaluator: values => values[parameterName] is string term
                                        && term != (toUpper ? term.ToUpperInvariant() : term.ToLowerInvariant())
                ? MongoRegexPatternBuilder.NoTerm
                : values[parameterName]);

    private static bool IsCaseMappingCall(Expression node, [NotNullWhen(true)] out Expression? receiver, out bool toUpper)
    {
        receiver = null;
        toUpper = false;
        if (Unwrap(node) is not MethodCallExpression call || !NativeCaseMapping.IsCaseMappingCall(call))
            return false;

        toUpper = call.Method.Name is nameof(string.ToUpper) or nameof(string.ToUpperInvariant);
        receiver = call.Object!;
        return true;
    }
}
