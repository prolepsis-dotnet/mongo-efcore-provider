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

using System.Collections.Generic;
using System.Linq.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Finds a variable that is used outside the lambda or block that declares it, which <see cref="LambdaExpression.Compile()"/> rejects with
/// a message about the shaper instead of the query.
/// </summary>
internal sealed class UnboundVariableFinder : ExpressionVisitor
{
    private readonly Dictionary<ParameterExpression, int> _declared = new();
    private bool _found;

    public static bool HasUnboundVariable(Expression body, params ParameterExpression[] parameters)
    {
        var finder = new UnboundVariableFinder();
        finder.Declare(parameters);
        finder.Visit(body);
        return finder._found;
    }

    protected override Expression VisitParameter(ParameterExpression node)
    {
        _found |= !_declared.ContainsKey(node);
        return node;
    }

    protected override Expression VisitLambda<T>(Expression<T> node)
    {
        Declare(node.Parameters);
        Visit(node.Body);
        Remove(node.Parameters);
        return node;
    }

    protected override Expression VisitBlock(BlockExpression node)
    {
        Declare(node.Variables);
        Visit(node.Expressions);
        Remove(node.Variables);
        return node;
    }

    protected override CatchBlock VisitCatchBlock(CatchBlock node)
    {
        ParameterExpression[] variables = node.Variable is { } variable ? [variable] : [];
        Declare(variables);
        Visit(node.Filter);
        Visit(node.Body);
        Remove(variables);
        return node;
    }

    // Counted, because a nested scope can declare the same variable again.
    private void Declare(IEnumerable<ParameterExpression> variables)
    {
        foreach (var variable in variables)
        {
            _declared[variable] = _declared.GetValueOrDefault(variable) + 1;
        }
    }

    private void Remove(IEnumerable<ParameterExpression> variables)
    {
        foreach (var variable in variables)
        {
            if (--_declared[variable] == 0)
            {
                _declared.Remove(variable);
            }
        }
    }
}
