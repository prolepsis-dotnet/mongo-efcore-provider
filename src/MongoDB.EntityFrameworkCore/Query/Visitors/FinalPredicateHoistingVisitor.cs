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
using Microsoft.EntityFrameworkCore.Query;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Moves the predicate of a final operator (<c>Count(predicate)</c>) to a <c>Where</c> ahead of it, so that there is one
/// form to translate.
/// </summary>
internal class FinalPredicateHoistingVisitor : ExpressionVisitor
{
    private static readonly FinalPredicateHoistingVisitor Instance = new();

    private FinalPredicateHoistingVisitor()
    {
    }

    /// <summary>
    /// Hoists a predicate from a final query-executing method call up one level, to a <c>Where</c>.
    /// </summary>
    /// <param name="expression">The full LINQ query expression.</param>
    /// <returns>A hoisted version of the LINQ query expression if required, otherwise the original expression.</returns>
    public static Expression Hoist(Expression expression)
    {
        return Instance.Visit(expression);
    }

    protected override Expression VisitMethodCall(MethodCallExpression methodCallExpression)
    {
        var method = methodCallExpression.Method;
        if (method.DeclaringType == typeof(Queryable) && method.IsGenericMethod)
        {
            var genericMethod = method.GetGenericMethodDefinition();
            var genericType = method.GetGenericArguments()[0];

            switch (method.Name)
            {
                case nameof(Queryable.Count) when genericMethod == QueryableMethods.CountWithPredicate:
                    return Expression.Call(null,
                        QueryableMethods.CountWithoutPredicate.MakeGenericMethod(genericType),
                        Expression.Call(null,
                            QueryableMethods.Where.MakeGenericMethod(genericType),
                            methodCallExpression.Arguments));

                case nameof(Queryable.LongCount) when genericMethod == QueryableMethods.LongCountWithPredicate:
                    return Expression.Call(null,
                        QueryableMethods.LongCountWithoutPredicate.MakeGenericMethod(genericType),
                        Expression.Call(null,
                            QueryableMethods.Where.MakeGenericMethod(genericType),
                            methodCallExpression.Arguments));

                case nameof(Queryable.Any) when genericMethod == QueryableMethods.AnyWithPredicate:
                    return Expression.Call(null,
                        QueryableMethods.AnyWithoutPredicate.MakeGenericMethod(genericType),
                        Expression.Call(null,
                            QueryableMethods.Where.MakeGenericMethod(genericType),
                            methodCallExpression.Arguments));
            }
        }

        return methodCallExpression;
    }
}
