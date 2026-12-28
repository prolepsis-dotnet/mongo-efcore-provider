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
using System.Collections.Generic;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

/// <summary>
/// Shared assertions for a query that must be translated natively, or refused.
/// </summary>
/// <remarks>
/// Each test class supplies a <c>run</c> delegate that creates its own context for a <see cref="MongoQueryProvider"/> and
/// reduces the query to a comparable list.
/// </remarks>
internal static class NativeModeAssert
{
    /// <summary>
    /// Asserts the query is translated natively (doesn't throw under <see cref="MongoQueryProvider.NativeOnly"/>) and returns its
    /// rows. This says nothing about whether the rows are right: the caller must compare all of them with a hand-written answer,
    /// or use <see cref="NativeAndExpected{T}"/>.
    /// </summary>
    /// <param name="run">Creates a context for the mode and reduces the query to a comparable list.</param>
    /// <param name="allowEmpty">
    /// By default an empty result fails the assertion, because a filter that wrongly matches nothing looks the same. Set only when
    /// the query legitimately returns no rows.
    /// </param>
    internal static List<T> NativeRows<T>(Func<MongoQueryProvider, List<T>> run, bool allowEmpty = false)
    {
        var rows = run(MongoQueryProvider.NativeOnly);
        if (!allowEmpty)
        {
            Assert.True(rows.Count > 0,
                "The query returned no rows, which proves little. Seed data the query returns, "
                + "or pass allowEmpty: true if it legitimately returns no rows.");
        }

        return rows;
    }

    /// <summary>
    /// Asserts the query has no native translation and is refused: <see cref="NativeTranslationNotSupportedException"/> under
    /// <see cref="MongoQueryProvider.NativeOnly"/>.
    /// </summary>
    internal static void Refused<T>(Func<MongoQueryProvider, List<T>> run)
        => Assert.Throws<NativeTranslationNotSupportedException>(() => run(MongoQueryProvider.NativeOnly));

    /// <summary>
    /// Asserts the query is translated natively and that <see cref="MongoQueryProvider.NativeOnly"/> and
    /// <see cref="MongoQueryProvider.Native"/> both return the hand-written <paramref name="expected"/> rows. Returns the rows.
    /// </summary>
    /// <param name="run">Creates a context for the mode and reduces the query to a comparable list.</param>
    /// <param name="expected">The correct answer, written by hand (an independent oracle).</param>
    internal static List<T> NativeAndExpected<T>(Func<MongoQueryProvider, List<T>> run, List<T> expected)
    {
        var nativeOnly = run(MongoQueryProvider.NativeOnly);
        var native = run(MongoQueryProvider.Native);

        AssertLabeled("NativeOnly", () => Assert.Equal(expected, nativeOnly));
        AssertLabeled("Native", () => Assert.Equal(expected, native));

        return nativeOnly;
    }

    /// <summary>
    /// Runs the same query twice with different parameter values and asserts each result, catching a parameter value
    /// baked into a cached query plan. Covers one mode per call: call it once per mode, each with its own context.
    /// </summary>
    /// <param name="runWithParam">
    /// Builds the context (the caller chooses the mode) and runs the query with the given value.
    /// </param>
    /// <remarks>
    /// <paramref name="runWithParam"/> must use ONE query shape: a single lambda capturing the parameter, not a
    /// different lambda or an inlined constant per call. Only then does the second run hit EF's compiled-query
    /// cache, which is the point: a plan that captured the first value would return the first run's rows again.
    /// Both runs must also use the same <see cref="Microsoft.EntityFrameworkCore.DbContext"/> instance (or contexts
    /// sharing one model): the cache key includes the model, and with <c>SingleEntityDbContext</c> /
    /// <c>IgnoreCacheKeyFactory</c> every instance gets its own model, so separate instances never share compiled
    /// queries.
    /// </remarks>
    internal static void TwiceWithDifferentValues<T>(
        Func<object?, List<T>> runWithParam,
        object? first,
        List<T> expectedFirst,
        object? second,
        List<T> expectedSecond)
    {
        var firstResult = runWithParam(first);
        AssertLabeled("first run", () => Assert.Equal(expectedFirst, firstResult));

        var secondResult = runWithParam(second);
        AssertLabeled("second run", () => Assert.Equal(expectedSecond, secondResult));
    }

    private static void AssertLabeled(string label, Action assert)
    {
        try
        {
            assert();
        }
        catch (Xunit.Sdk.XunitException e)
        {
            throw new Xunit.Sdk.XunitException($"{label}: {e.Message}", e);
        }
    }
}
