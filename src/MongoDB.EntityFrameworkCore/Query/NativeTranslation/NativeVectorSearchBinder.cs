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

using System.Linq.Expressions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Binds a <c>VectorSearch</c> call into <see cref="MongoSelectDefinition.VectorSearch"/>. The gate treats a bound slot as both
/// "native" and "has a <c>$vectorSearch</c> to emit", and refuses a search without one, so a pipeline without the stage (rows in
/// insertion order) is unreachable. Declines leave the query unmutated.
/// </summary>
internal static class NativeVectorSearchBinder
{
    /// <summary>Records <paramref name="call"/> as the native <c>VectorSearch</c> anchor of <paramref name="mongoQ"/> (mutated only on success).</summary>
    internal static bool TryBind(MongoQueryExpression mongoQ, MethodCallExpression call)
    {
        // Fail closed on a second VectorSearch (unreachable via the public API); rebinding would drop the first.
        if (mongoQ.Select.VectorSearch is not null)
        {
            return false;
        }

        var entityType = mongoQ.CollectionExpression.EntityType;
        var propertyLambda = call.Arguments[1].UnwrapLambdaFromQuote();

        // Arguments[2] is a quoted pre-filter lambda, or Constant(null) when none was supplied.
        MongoExpression? preFilter = null;
        if (call.Arguments[2] is UnaryExpression)
        {
            var preFilterLambda = call.Arguments[2].UnwrapLambdaFromQuote();
            if (!new MongoExpressionTranslator(entityType, preFilterLambda.Parameters[0]) { IsVectorSearchFilter = true }.TryTranslate(preFilterLambda.Body, out preFilter))
            {
                return false;
            }

            preFilter = WithoutConstantConditions(preFilter);
            if (preFilter is MongoConstantExpression { Value: true })
            {
                preFilter = null;
            }
            else if (!IsConditionWithoutDocument(preFilter)
                // The filter language has neither $elemMatch, which a value read from an array needs, nor $expr, which a computed value needs.
                && (NativeProjectionBinder.ReadsArrayValue(preFilter)
                    || !MongoQueryLanguageRenderer.IsQueryDialectRenderable(preFilter)))
            {
                // Not a filter that $vectorSearch takes.
                return false;
            }
        }

        // Vector, limit and options are resolved at Build time; decline shapes MongoPipelineFactory.ResolveVectorSearchArgument can't resolve.
        if (!IsResolvableArgument(call.Arguments[3])
            || !IsResolvableArgument(call.Arguments[4])
            || !IsResolvableArgument(call.Arguments[5]))
        {
            return false;
        }

        mongoQ.Select.VectorSearch = new MongoVectorSearch(
            entityType,
            propertyLambda,
            preFilter,
            call.Arguments[3],
            call.Arguments[4],
            call.Arguments[5]);

        return true;
    }

    // $vectorSearch has no operator for a condition that is the same for every document. EF has replaced a captured bool beside && or || with
    // its value, so such a condition is a constant here.
    private static MongoExpression WithoutConstantConditions(MongoExpression filter)
    {
        // EF8 leaves `!false` as it is.
        if (filter is MongoUnaryExpression { Operator: MongoUnaryOperator.Not, Operand: MongoConstantExpression { Value: bool negated } })
        {
            return new MongoConstantExpression(!negated, forSerialization: null);
        }

        if (filter is not MongoBinaryExpression { Operator: MongoBinaryOperator.AndAlso or MongoBinaryOperator.OrElse } binary)
        {
            return filter;
        }

        var left = WithoutConstantConditions(binary.Left);
        var right = WithoutConstantConditions(binary.Right);
        var deciding = binary.Operator is MongoBinaryOperator.OrElse; // true decides an ||, and false an &&

        return left is MongoConstantExpression { Value: bool leftValue } ? leftValue == deciding ? left : right
            : right is MongoConstantExpression { Value: bool rightValue } ? rightValue == deciding ? right : left
            : new MongoBinaryExpression(binary.Operator, left, right);
    }

    /// <summary>Whether the whole filter is one value, which <see cref="MongoPipelineFactory"/> reads per execution instead of rendering it.</summary>
    internal static bool IsConditionWithoutDocument(MongoExpression filter)
        => filter is MongoConstantExpression { Value: bool }
            or MongoParameterExpression { ForSerialization: null, RuntimeEvaluator: null };

    // An EF query parameter or a constant. Keep in lockstep with MongoPipelineFactory.ResolveVectorSearchArgument,
    // whose "anything else" arm is unreachable because of this check.
    private static bool IsResolvableArgument(Expression argument)
        => argument is ConstantExpression || NativeQueryParameter.TryGetQueryParameterName(argument, out _);
}
