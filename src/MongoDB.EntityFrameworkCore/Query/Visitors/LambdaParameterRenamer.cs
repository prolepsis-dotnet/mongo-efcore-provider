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

#if EF8 || EF9

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Renames the parameters of lambdas whose names start with <see cref="QueryCompilationContext.QueryParameterPrefix"/> (<c>__e => __e.A</c>). On EF8 and EF9 a query
/// parameter is a <see cref="ParameterExpression"/> that is known by that prefix only, and no lambda binds it. EF10 has a node of its own for one.
/// </summary>
internal sealed class LambdaParameterRenamer : ExpressionVisitor
{
    private readonly Dictionary<ParameterExpression, ParameterExpression> _renamed = [];

    public static Expression Rename(Expression query)
        => new LambdaParameterRenamer().Visit(query);

    protected override Expression VisitLambda<T>(Expression<T> node)
    {
        foreach (var parameter in node.Parameters)
        {
            if (parameter.Name?.StartsWith(QueryCompilationContext.QueryParameterPrefix, StringComparison.Ordinal) == true)
                _renamed.TryAdd(parameter, Expression.Parameter(parameter.Type, "p" + parameter.Name));
        }

        return base.VisitLambda(node);
    }

    protected override Expression VisitParameter(ParameterExpression node)
        => _renamed.GetValueOrDefault(node, node);
}

#endif
