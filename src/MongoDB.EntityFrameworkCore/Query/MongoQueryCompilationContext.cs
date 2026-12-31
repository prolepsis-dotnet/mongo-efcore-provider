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
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query;

/// <inheritdoc />
public class MongoQueryCompilationContext(QueryCompilationContextDependencies dependencies, bool async, MongoQueryProvider queryProvider)
    : QueryCompilationContext(dependencies, async)
{
    /// <summary>
    /// Creates a <see cref="MongoQueryCompilationContext"/> using the default <see cref="MongoQueryProvider.Native"/> query provider.
    /// </summary>
    /// <param name="dependencies">The <see cref="QueryCompilationContextDependencies"/> this context depends upon.</param>
    /// <param name="async">Whether the query is asynchronous.</param>
    public MongoQueryCompilationContext(QueryCompilationContextDependencies dependencies, bool async)
        : this(dependencies, async, MongoQueryProvider.Native)
    {
    }

    /// <summary>
    /// The original expression that was passed to the query translator.
    /// </summary>
    public Expression? OriginalExpression { get; internal set; }

    /// <summary>
    /// The <see cref="MongoQueryProvider"/> that controls how LINQ queries are translated for this compilation. This is the
    /// context-wide mode unless the query specified its own with <c>WithQueryProvider</c>.
    /// </summary>
    public MongoQueryProvider QueryProvider { get; internal set; } = queryProvider;

    /// <summary>
    /// Whether the query ends with an <c>ElementAtOrDefault</c>, which the preprocessor rewrote to <c>Skip(index).FirstOrDefault()</c>. A negative count of
    /// that <c>Skip</c> selects nothing.
    /// </summary>
    internal bool EndsWithElementAtOrDefault { get; set; }

    /// <summary>
    /// Whether <see cref="Visitors.ContainsOverComputedValueRewriter"/> and <see cref="Visitors.ConstructedRowMembers"/> leave the query alone, because the
    /// native translator refused what they wrote.
    /// </summary>
    internal bool LeavesContainsToDriver { get; private init; }

    // The mode in which the original query is compiled again.
    private MongoQueryProvider? _retryProvider;

    /// <summary>
    /// Refuses what the native translator can't translate, and then compiles the original query again, with the driver-LINQ fallback. For a rewritten query
    /// of which the driver can translate only the original.
    /// </summary>
    internal void TryNativeFirst()
    {
        if (QueryProvider == MongoQueryProvider.Native)
        {
            TryRewrittenFirst();
        }
    }

    /// <summary>
    /// As <see cref="TryNativeFirst"/>, but also if there is no fallback: the refusal of the original query says what can't be translated.
    /// </summary>
    internal void TryRewrittenFirst()
    {
        _retryProvider = QueryProvider;
        QueryProvider = MongoQueryProvider.NativeOnly;
    }

    /// <inheritdoc/>
    public override Func<QueryContext, TResult> CreateQueryExecutor<TResult>(Expression query)
    {
        // A WithQueryProvider marker is consumed here, before the query is captured, so that neither translation nor the
        // driver-LINQ fallback (which executes the captured chain) ever sees it.
        query = WithQueryProviderExtractor.Extract(query, out var mode);
        if (mode != null)
        {
            QueryProvider = mode.Value;
        }

        OriginalExpression = query;
        try
        {
            return base.CreateQueryExecutor<TResult>(query);
        }
        catch (Exception) when (_retryProvider is not null)
        {
            return new MongoQueryCompilationContext(Dependencies, IsAsync, _retryProvider.Value) { LeavesContainsToDriver = true }
                .CreateQueryExecutor<TResult>(query);
        }
        catch (NativeTranslationNotSupportedException exception) when (!exception.IsRefusal)
        {
            // Thrown while translating, where only the reason is known.
            throw QueryRefusal.Create(OriginalExpression, exception.Message, QueryProvider, exception);
        }
    }
}
