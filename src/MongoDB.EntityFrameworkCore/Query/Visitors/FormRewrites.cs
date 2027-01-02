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
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// The rewrites that replace one spelling of a condition or a value by another, in the order in which they run. There is one list for the query and for the
/// query filters, so that a filter can't be forgotten (#764).
/// </summary>
/// <remarks>
/// All run on the query at the start. A query filter isn't in the query yet: navigation expansion adds it. So each of them runs again
/// in <see cref="MongoQueryTranslationPreprocessor.NormalizeQueryableMethod"/>, which EF Core calls for the query and for each query filter, or after navigation
/// expansion, or both. The query sees them more than once, and the second time has to change nothing.
/// </remarks>
internal sealed class FormRewrites(QueryCompilationContext context)
{
    /// <summary>Whether <see cref="CheckNothingIsLeft"/> looks. Only the test assemblies set it, before their first test.</summary>
    internal static bool IsChecked { get; set; }

    /// <param name="Name">The type of the rewrite.</param>
    /// <param name="Create">Makes it. The argument says whether captured values have become query parameters.</param>
    /// <param name="After">The rewrites that have to run before it, because it looks for what they make.</param>
    /// <param name="BeforeExpansion">Whether it runs in <see cref="MongoQueryTranslationPreprocessor.NormalizeQueryableMethod"/>.</param>
    /// <param name="AfterExpansion">
    /// Whether it runs after navigation expansion, which puts what a <c>Select</c> computes in the place where a later operator reads it, and can make the
    /// form only then: <c>Select(o => new { I = (ISoft)o }).Where(r => r.I.IsDeleted)</c>.
    /// </param>
    internal sealed record Entry(
        string Name, Func<QueryCompilationContext, bool, ExpressionVisitor> Create, string[] After, bool BeforeExpansion, bool AfterExpansion);

    internal static readonly IReadOnlyList<Entry> All =
    [
#if EF8 || EF9
        // First: a lambda parameter can be taken for a query parameter by everything that follows.
        new(nameof(LambdaParameterRenamer), (_, _) => new LambdaParameterRenamer(), [], BeforeExpansion: true, AfterExpansion: true),
#endif
        new(nameof(InterfaceMemberRewriter), (_, _) => new InterfaceMemberRewriter(), [], BeforeExpansion: true, AfterExpansion: true),
        new(nameof(EqualsNullRewriter), (_, _) => new EqualsNullRewriter(), [], BeforeExpansion: true, AfterExpansion: true),
        // Protects `o.Lines == null` from navigation expansion, and so has no use after it.
        new(nameof(EntityFrameworkDetourExpressionVisitor), (c, _) => new EntityFrameworkDetourExpressionVisitor(c.Model),
            [nameof(InterfaceMemberRewriter), nameof(EqualsNullRewriter)], BeforeExpansion: true, AfterExpansion: false),
        // Navigation expansion makes a `(bool)` of its own when it moves a member into a subquery, which is right as it is.
        new(nameof(NullableConversionRewriter), (_, _) => new NullableConversionRewriter(), [], BeforeExpansion: true, AfterExpansion: false),
        new(nameof(NamedPropertyTextRewriter), (c, _) => new NamedPropertyTextRewriter(c.Model), [], BeforeExpansion: true, AfterExpansion: true),
        // Navigation expansion makes `x.Bytes.Any()` of `x.Bytes.Length > 0`, so a run before it would be undone.
        new(nameof(ByteArrayLengthRewriter), (_, _) => new ByteArrayLengthRewriter(), [], BeforeExpansion: false, AfterExpansion: true),
        // Makes query parameters from the values of a query filter. They have to come after the filter's own, which EF Core adds during navigation expansion, and
        // from one visitor for the query and all filters, which gives each its own name.
        // Left for step 11 of the plan for #183, one matcher for comparisons: it can compare the downcast with the value itself. This entry goes away then, and
        // with it `BeforeExpansion: false` and `hasParameters`.
        new(nameof(DowncastEqualityRewriter), (c, hasParameters) => new DowncastEqualityRewriter(c, hasParameters), [],
            BeforeExpansion: false, AfterExpansion: true)
    ];

    /// <summary>Runs all of them on the query, before everything else. Captured values aren't query parameters yet.</summary>
    public Expression ApplyAtStart(Expression query)
        => Apply(query, All, hasParameters: false);

    /// <summary>Runs those on the query or on a query filter that navigation expansion has to see the result of.</summary>
    public Expression ApplyBeforeExpansion(Expression queryOrFilter)
        => Apply(queryOrFilter, All.Where(entry => entry.BeforeExpansion), hasParameters: true);

    /// <summary>Runs those on the query, with its query filters, whose form navigation expansion can have made, and those that need its parameters.</summary>
    public Expression ApplyAfterExpansion(Expression query)
        => Apply(query, All.Where(entry => entry.AfterExpansion), hasParameters: true);

    /// <summary>In test runs, checks that none of those that run after navigation expansion finds its form in the query that is translated.</summary>
    public void CheckNothingIsLeft(Expression query)
    {
        if (!IsChecked)
            return;

        foreach (var entry in All)
        {
            if (entry.AfterExpansion && entry.Create(context, true).Visit(query) != query)
                throw new QueryCheckFailedException($"A form that {entry.Name} replaces is left in the query after all rewrites: {query}");
        }
    }

    private Expression Apply(Expression tree, IEnumerable<Entry> entries, bool hasParameters)
    {
        foreach (var entry in entries)
            tree = entry.Create(context, hasParameters).Visit(tree);

        return tree;
    }
}
