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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Two <see cref="DateTimeOffset"/> values are equal if they are the same instant, but the stored documents have the offset in them (#324). So where
/// the server decides which values are equal, in a <c>$group</c>, it compares the instants, and the first stored value goes on.
/// </summary>
internal static class InstantKeys
{
    /// <summary>
    /// Whether <paramref name="value"/> is a stored <see cref="DateTimeOffset"/>, or an object with one in it. Not for a constant, whatever its type:
    /// <c>x.Flag ? "high" : "low"</c> is only constants.
    /// </summary>
    internal static bool HasInstant(MongoExpression value)
        => value switch
        {
            MongoConstantExpression or MongoParameterExpression => false,
            MongoElementRefExpression { OwnedValue: { } owned } => HasInstant(owned.EntityType),
            MongoDocumentConstructionExpression construction => construction.Members.Any(m => HasInstant(m.Value)),
            MongoCoalesceExpression coalesce => (HasInstant(coalesce.Left) || HasInstant(coalesce.Right))
                                                && MongoExpressionTranslator.IsStoredDateTimeOffsetValue(value),
            MongoConditionalExpression conditional => (HasInstant(conditional.IfTrue) || HasInstant(conditional.IfFalse))
                                                      && MongoExpressionTranslator.IsStoredDateTimeOffsetValue(value),
            _ => MongoExpressionTranslator.IsStoredDateTimeOffsetValue(value)
        };

    /// <summary>Whether an object of <paramref name="type"/>, or one inside it, has a stored <see cref="DateTimeOffset"/>.</summary>
    internal static bool HasInstant(ITypeBase type)
        => type.GetProperties().Any(MongoExpressionTranslator.IsStoredDateTimeOffset)
           || type.GetComplexProperties().Any(p => HasInstant(p.ComplexType))
           || type is IEntityType entityType
           && (entityType.GetNavigations().Any(n => n.IsEmbedded() && HasInstant(n.TargetEntityType))
               || entityType.GetDirectlyDerivedTypes().Any(HasInstant));

    /// <summary>
    /// The values that make two rows equal, read from the rows that <paramref name="projections"/> give, or <see langword="null"/> if the
    /// whole rows can be compared.
    /// </summary>
    internal static IReadOnlyList<MongoProjection>? RowValues(IReadOnlyList<MongoProjection> projections)
        => projections.Any(p => HasInstant(p.Expression))
            ? [.. projections.Where(p => !p.InsideProjectedDocument).Select(p => new MongoProjection(p.Alias, ValueAt(p.Expression, p.Alias)))]
            : null;

    private static MongoExpression ValueAt(MongoExpression value, string path)
        => value switch
        {
            _ when !HasInstant(value) => new MongoElementRefExpression(path, typeof(object)),
            MongoElementRefExpression { OwnedValue: { } owned } => new MongoElementRefExpression(path, value.Type, ownedValue: owned),
            MongoDocumentConstructionExpression construction => new MongoDocumentConstructionExpression(
                construction.OriginalExpression,
                [.. construction.Members.Select(m => (m.MemberName, ValueAt(m.Value, path + "." + m.MemberName)))]),
            _ => new MongoElementRefExpression(path, typeof(DateTimeOffset?))
        };
}
