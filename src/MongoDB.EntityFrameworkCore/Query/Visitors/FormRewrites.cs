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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// The rewrites that replace one spelling of a condition or a value by another, in the order in which they run. There is one list for the query and for the
/// query filters, so that a filter can't be forgotten (#764).
/// </summary>
/// <remarks>
/// They run at the start, and again in <see cref="MongoQueryTranslationPreprocessor.NormalizeQueryableMethod"/>, which EF Core calls for the query and for each
/// query filter that navigation expansion adds. So the query sees them twice, and the second time has to change nothing.
/// </remarks>
internal sealed class FormRewrites(QueryCompilationContext context)
{
    /// <summary>Whether <see cref="CheckNothingIsLeft"/> looks. Only the test assemblies set it, before their first test.</summary>
    internal static bool IsChecked { get; set; }

    /// <param name="Name">The type of the rewrite.</param>
    /// <param name="Create">Makes it. The argument says whether captured values have become query parameters.</param>
    /// <param name="After">The rewrites that have to run before it, because it looks for what they make.</param>
    /// <param name="AfterExpansion">
    /// Whether it runs once more after navigation expansion, which puts what a <c>Select</c> computes in the place where a later operator reads it, and can make the
    /// form only then: <c>Select(o => new { I = (ISoft)o }).Where(r => r.I.IsDeleted)</c>.
    /// </param>
    internal sealed record Entry(
        string Name, Func<QueryCompilationContext, bool, ExpressionVisitor> Create, string[] After, bool AfterExpansion);

    internal static readonly IReadOnlyList<Entry> All =
    [
#if EF8 || EF9
        // First: a lambda parameter can be taken for a query parameter by everything that follows.
        new(nameof(LambdaParameterRenamer), (_, _) => new LambdaParameterRenamer(), [], AfterExpansion: true),
#endif
        new(nameof(InterfaceMemberRewriter), (_, _) => new InterfaceMemberRewriter(), [], AfterExpansion: true),
        new(nameof(EqualsNullRewriter), (_, _) => new EqualsNullRewriter(), [], AfterExpansion: true),
        // Protects `o.Lines == null` from navigation expansion, and so has no use after it.
        new(nameof(EntityFrameworkDetourExpressionVisitor), (c, _) => new EntityFrameworkDetourExpressionVisitor(c.Model),
            [nameof(InterfaceMemberRewriter), nameof(EqualsNullRewriter)], AfterExpansion: false),
        new(nameof(NullableConversionRewriter), (_, _) => new NullableConversionRewriter(), [], AfterExpansion: false),
        new(nameof(NamedPropertyTextRewriter), (c, _) => new NamedPropertyTextRewriter(c.Model), [], AfterExpansion: true),
        new(nameof(DowncastEqualityRewriter), (c, hasParameters) => new DowncastEqualityRewriter(c, hasParameters), [], AfterExpansion: true)
    ];

    /// <summary>Runs all of them, before navigation expansion.</summary>
    /// <param name="tree">The query, or the lambda of a query filter.</param>
    /// <param name="hasParameters">Whether captured values have become query parameters, as they have in a filter.</param>
    public Expression Apply(Expression tree, bool hasParameters)
    {
        foreach (var entry in All)
            tree = entry.Create(context, hasParameters).Visit(tree);

        return tree;
    }

    /// <summary>Runs those again whose form navigation expansion can have made.</summary>
    public Expression ApplyAfterExpansion(Expression query)
    {
        foreach (var entry in All)
        {
            if (entry.AfterExpansion)
                query = entry.Create(context, true).Visit(query);
        }

        return query;
    }

    /// <summary>In test runs, checks that none of them finds its form in the query that is translated.</summary>
    public void CheckNothingIsLeft(Expression query)
    {
        if (!IsChecked)
            return;

        foreach (var entry in All)
        {
            if (entry.Create(context, true).Visit(query) != query)
                throw new QueryCheckFailedException($"A form that {entry.Name} replaces is left in the query after all rewrites: {query}");
        }
    }
}
