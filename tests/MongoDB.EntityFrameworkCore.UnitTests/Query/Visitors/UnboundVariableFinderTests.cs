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
using MongoDB.EntityFrameworkCore.Query.Visitors;
using Xunit;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.Visitors;

public class UnboundVariableFinderTests
{
    private static readonly ParameterExpression X = Expression.Parameter(typeof(int), "x");

    [Fact]
    public void A_variable_is_bound_by_the_parameters_a_lambda_a_block_or_a_catch()
    {
        Assert.False(UnboundVariableFinder.HasUnboundVariable(X, X));
        Assert.False(UnboundVariableFinder.HasUnboundVariable(Expression.Lambda(X, X)));
        Assert.False(UnboundVariableFinder.HasUnboundVariable(Expression.Block([X], X)));

        var exception = Expression.Parameter(typeof(Exception), "e");
        Assert.False(UnboundVariableFinder.HasUnboundVariable(
            Expression.TryCatch(Expression.Constant(""), Expression.Catch(exception, Expression.Property(exception, "Message")))));
    }

    [Fact]
    public void A_variable_is_unbound_outside_the_scope_that_declares_it()
    {
        Assert.True(UnboundVariableFinder.HasUnboundVariable(X));
        Assert.True(UnboundVariableFinder.HasUnboundVariable(Expression.Block(Expression.Block([X], X), X)));
        Assert.True(UnboundVariableFinder.HasUnboundVariable(Expression.Add(Expression.Invoke(Expression.Lambda(X, X), Expression.Constant(1)), X)));
    }

    [Fact]
    public void A_variable_stays_bound_after_a_nested_scope_declares_it_again()
        => Assert.False(UnboundVariableFinder.HasUnboundVariable(Expression.Block([X], Expression.Block([X], X), X)));
}
