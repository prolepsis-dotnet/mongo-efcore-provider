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
using System.Diagnostics;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query;

/// <inheritdoc />
public class MongoQueryCompilationContext(QueryCompilationContextDependencies dependencies, bool async)
    : QueryCompilationContext(dependencies, async)
{
    /// <summary>
    /// The original expression that was passed to the query translator.
    /// </summary>
    public Expression? OriginalExpression { get; internal set; }

    /// <summary>
    /// Whether the query ends with an <c>ElementAtOrDefault</c>, which the preprocessor rewrote to <c>Skip(index).FirstOrDefault()</c>. A negative count of
    /// that <c>Skip</c> selects nothing.
    /// </summary>
    internal bool EndsWithElementAtOrDefault { get; set; }

    /// <summary>
    /// Whether <see cref="Visitors.ContainsOverComputedValueRewriter"/> and <see cref="Visitors.ConstructedRowMembers"/> leave the query alone, because the
    /// translator refused what they wrote.
    /// </summary>
    internal bool CompilesAsWritten { get; private init; }

    private bool _rewrittenFirst;

    /// <summary>
    /// Compiles the original query again if what it was rewritten to is refused: the refusal of the original query says what can't be translated.
    /// </summary>
    internal void TryRewrittenFirst()
    {
        _rewrittenFirst = true;
    }

    /// <inheritdoc/>
    public override Func<QueryContext, TResult> CreateQueryExecutor<TResult>(Expression query)
    {
        OriginalExpression = query;
        try
        {
            return base.CreateQueryExecutor<TResult>(query);
        }
        // Not what MongoSelectLoweringCheck finds in a test run: the query as written could hide it.
        catch (Exception exception) when (_rewrittenFirst && exception is not UnreachableException)
        {
            return new MongoQueryCompilationContext(Dependencies, IsAsync) { CompilesAsWritten = true }
                .CreateQueryExecutor<TResult>(query);
        }
        catch (NativeTranslationNotSupportedException exception) when (!exception.IsRefusal)
        {
            // Thrown while translating, where only the reason is known.
            throw QueryRefusal.Create(OriginalExpression, exception.Message, exception);
        }
    }
}
