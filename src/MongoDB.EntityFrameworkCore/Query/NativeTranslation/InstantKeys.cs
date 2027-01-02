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

    /// <summary>
    /// The projection that gives the rows of <paramref name="select"/>, to ask for <see cref="RowValues"/>. What it reads from the <c>_id</c> of a
    /// <c>$group</c> is the value that is the key there: an object read as a whole (<c>g.Key</c>) doesn't tell that it has a date in it.
    /// </summary>
    internal static IReadOnlyList<MongoProjection> RowsOf(MongoSelectDefinition select)
        => select.Grouping is { } grouping
            ? [.. select.EmittedProjection.Select(p => p with { Expression = KeyValue(p.Expression, grouping) ?? p.Expression })]
            : select.EmittedProjection;

    private static MongoExpression? KeyValue(MongoExpression value, MongoGrouping grouping)
        => value switch
        {
            MongoDocumentConstructionExpression construction => new MongoDocumentConstructionExpression(
                construction.OriginalExpression, [.. construction.Members.Select(m => (m.MemberName, KeyValue(m.Value, grouping) ?? m.Value))]),
            MongoElementRefExpression { ValueProperty: null, OwnedValue: null, ComplexValue: null, Path: "_id" } when !grouping.IsCompositeKey
                => grouping.Key[0].FieldRef,
            MongoElementRefExpression { ValueProperty: null, OwnedValue: null, ComplexValue: null, Path: "_id" }
                => KeyObject("", value.Type, grouping),
            MongoElementRefExpression { ValueProperty: null, OwnedValue: null, ComplexValue: null, Path: var path }
                when path.StartsWith("_id.", StringComparison.Ordinal)
                => KeyPart(path["_id.".Length..], value.Type, grouping),
            _ => null
        };

    // A part of the key, a member of an object that is one, or an object whose members are parts with dotted names (`P.At`).
    // One of several answers to "what is `_id.X`?". The plan is that the grouping gives it for all (MongoGrouping.Resolve).
    private static MongoExpression? KeyPart(string name, Type type, MongoGrouping grouping)
        => grouping.Key.FirstOrDefault(part => part.Name == name) is { } key ? key.FieldRef
            : name.LastIndexOf('.') is > 0 and var end
              && KeyPart(name[..end], typeof(object), grouping) is MongoDocumentConstructionExpression { Members: var members }
              && members.FirstOrDefault(m => m.MemberName == name[(end + 1)..]).Value is { } member ? member
            : KeyObject(name + ".", type, grouping);

    private static MongoDocumentConstructionExpression? KeyObject(string prefix, Type type, MongoGrouping grouping)
    {
        var members = grouping.Key.Where(part => part.Name?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(part => part.Name![prefix.Length..].Split('.')[0]).Distinct()
            .Select(member => (member, KeyPart(prefix + member, typeof(object), grouping)!)).ToList();
        return members.Count == 0 ? null : new MongoDocumentConstructionExpression(Expression.Default(type), members);
    }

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
