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
/// Values that are equal in .NET, but not in the form that they are stored in. Two <see cref="DateTimeOffset"/> values are equal if they are the same
/// instant, but the stored documents have the offset in them (#324). A <c>decimal</c> that is stored as text can have the text <c>10.0</c> or <c>10</c>
/// (#738). So where the server decides which values are equal, in a <c>$group</c>, it compares the instants or the numbers, and the first stored value
/// goes on.
/// </summary>
internal static class EqualityKeys
{
    /// <summary>
    /// Whether <paramref name="value"/> is a stored <see cref="DateTimeOffset"/> or the text of a number, or an object with one in it. Not for a constant,
    /// whatever its type: <c>x.Flag ? "high" : "low"</c> is only constants.
    /// </summary>
    internal static bool IsComparedByKey(MongoExpression value)
        => value switch
        {
            MongoConstantExpression or MongoParameterExpression => false,
            MongoElementRefExpression { OwnedValue: { } owned } => IsComparedByKey(owned.EntityType),
            MongoDocumentConstructionExpression construction => construction.Members.Any(m => IsComparedByKey(m.Value)),
            _ when TextOfNumber(value) is not null => true,
            MongoCoalesceExpression coalesce => (IsComparedByKey(coalesce.Left) || IsComparedByKey(coalesce.Right))
                                                && MongoExpressionTranslator.IsStoredDateTimeOffsetValue(value),
            MongoConditionalExpression conditional => (IsComparedByKey(conditional.IfTrue) || IsComparedByKey(conditional.IfFalse))
                                                      && MongoExpressionTranslator.IsStoredDateTimeOffsetValue(value),
            _ => MongoExpressionTranslator.IsStoredDateTimeOffsetValue(value)
        };

    /// <summary>As <see cref="IsComparedByKey(MongoExpression)"/>, for a part of a key, which knows the property of a value that isn't the field itself.</summary>
    internal static bool IsComparedByKey(MongoGroupingKeyPart part)
        => IsComparedByKey(part.FieldRef) || part.StoredProperty is { } property && StoredValueConversion.HasSeveralTexts(property);

    /// <summary>
    /// The property whose text <paramref name="value"/> is, if that is a number that can have several (<see cref="StoredValueConversion.HasSeveralTexts"/>).
    /// </summary>
    internal static IProperty? TextOfNumber(MongoExpression value)
        => value switch
        {
            // The flattened key of a Distinct, left out where it was missing (MongoGroupingKeyPart.MarksMissing).
            MongoConditionalExpression { IfTrue: MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath }, IfFalse: var key }
                => TextOfNumber(key),
            MongoFieldExpression { Property: null } => null,
            _ => NativeGroupByBinder.ValuePropertyOf(value, value.Type) is { } property && StoredValueConversion.HasSeveralTexts(property) ? property : null
        };

    /// <summary>Whether an object of <paramref name="type"/>, or one inside it, has a stored <see cref="DateTimeOffset"/> or the text of a number.</summary>
    internal static bool IsComparedByKey(ITypeBase type)
        => type.GetProperties().Any(p => MongoExpressionTranslator.IsStoredDateTimeOffset(p) || StoredValueConversion.HasSeveralTexts(p))
           || type.GetComplexProperties().Any(p => IsComparedByKey(p.ComplexType))
           || type is IEntityType entityType
           && (entityType.GetNavigations().Any(n => n.IsEmbedded() && IsComparedByKey(n.TargetEntityType))
               || entityType.GetDirectlyDerivedTypes().Any(IsComparedByKey));

    /// <summary>
    /// The values that make two rows equal, read from the rows that <paramref name="projections"/> give, or <see langword="null"/> if the
    /// whole rows can be compared.
    /// </summary>
    internal static IReadOnlyList<MongoProjection>? RowValues(IReadOnlyList<MongoProjection> projections)
        => projections.Any(p => IsComparedByKey(p.Expression))
            ? [.. projections.Where(p => !p.InsideProjectedDocument).Select(p => new MongoProjection(p.Alias, ValueAt(p.Expression, p.Alias)))]
            : null;

    private static MongoExpression ValueAt(MongoExpression value, string path)
        => value switch
        {
            _ when !IsComparedByKey(value) => new MongoElementRefExpression(path, typeof(object)),
            MongoElementRefExpression { OwnedValue: { } owned } => new MongoElementRefExpression(path, value.Type, ownedValue: owned),
            MongoDocumentConstructionExpression construction => new MongoDocumentConstructionExpression(
                construction.OriginalExpression,
                [.. construction.Members.Select(m => (m.MemberName, ValueAt(m.Value, path + "." + m.MemberName)))]),
            _ when TextOfNumber(value) is { } property => new MongoElementRefExpression(path, value.Type, valueProperty: property),
            _ => new MongoElementRefExpression(path, typeof(DateTimeOffset?))
        };
}
