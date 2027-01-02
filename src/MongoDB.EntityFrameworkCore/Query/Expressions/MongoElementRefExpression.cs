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
using Microsoft.EntityFrameworkCore.Metadata;

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// A raw reference to a document element by its (possibly dotted) path, with no associated
/// <see cref="Microsoft.EntityFrameworkCore.Metadata.IProperty"/>. Renders as <c>"$" + Path</c>; used e.g. to lift
/// <c>$group</c> output (<c>_id</c>, <c>_id.&lt;Name&gt;</c>, accumulator fields) into top-level aliases.
/// </summary>
internal sealed class MongoElementRefExpression(
    string path, Type clrType, bool nullSafe = false, IProperty? valueProperty = null, bool throwsOnNull = false,
    IComplexProperty? complexValue = null, MongoComputedTime computedTime = MongoComputedTime.None, MongoOwnedValue? ownedValue = null)
    : MongoExpression
{
    /// <summary>
    /// <see cref="Path"/> meaning the whole current document (<c>$$ROOT</c>).
    /// </summary>
    /// <remarks>
    /// Shared by <c>NativeProjectionBinder.TryTranslateLeaf</c> (emit) and
    /// <c>MongoProjectionBindingRemovingExpressionVisitor.IsWholeRootEntityAlias</c> (read).
    /// </remarks>
    internal const string WholeRootDocumentPath = "$ROOT";

    /// <summary>
    /// Whether <paramref name="expression"/> is the whole current document (<see cref="WholeRootDocumentPath"/>), a whole-root-entity
    /// projection leaf. The one predicate for the emit side (<c>NativeProjectionBinder</c>'s sibling-readability check) and the read side
    /// (<c>MongoProjectionBindingRemovingExpressionVisitor.IsWholeRootEntityAlias</c>, which reads such a leaf as the document itself where
    /// the documents are not projected).
    /// </summary>
    internal static bool IsWholeRootDocument(MongoExpression? expression)
        => expression is MongoElementRefExpression { Path: WholeRootDocumentPath };

    /// <summary>
    /// <see cref="Path"/> meaning <c>$$REMOVE</c>. Inside a <c>$group</c> accumulator input,
    /// <c>{"$cond": [pred, value, "$$REMOVE"]}</c> makes Min/Max/Sum/Average/$push/$addToSet skip the element;
    /// a null sentinel would instead corrupt Min (null sorts below every number/date).
    /// </summary>
    internal const string RemoveSentinelPath = "$REMOVE";

    /// <summary>The (possibly dotted) element path, e.g. <c>_id</c>, <c>_id.Country</c>, or <c>Total</c>.</summary>
    public string Path { get; } = path;

    /// <summary>
    /// When <see langword="true"/>, the renderer wraps the reference in <c>$ifNull: [..., null]</c> so a missing
    /// element compares equal to <c>null</c> (<c>$expr</c>'s <c>$eq</c> otherwise treats them differently).
    /// </summary>
    public bool NullSafe { get; } = nullSafe;

    /// <summary>
    /// The property backing the element's value, when the producer knows it (a correlated reducer's reduced member, or
    /// the <c>DateTimeOffset</c> property behind a <c>UtcDateTime</c> read). Lets the read side decide whether a
    /// configured <c>DateTimeKind</c> applies (<see cref="NativeTranslation.NativeDateTimeKindReadBack"/>).
    /// </summary>
    public IProperty? ValueProperty { get; } = valueProperty;

    /// <summary>
    /// The element is an upstream alias flagged <see cref="MongoProjection.ThrowsOnNull"/>: a null-propagated value
    /// behind a non-nullable type. Carried from that flag, never re-derived, so reducing/keying operators see it
    /// (<c>MongoAggregationExpressionRenderer.MayBeNullBehindNonNullableType</c>).
    /// </summary>
    public bool ThrowsOnNull { get; } = throwsOnNull;

    /// <summary>
    /// Set when the element is a whole complex value projected as its stored subdocument/array (<c>c.Address</c>,
    /// <c>c.Address.Location</c>, a complex collection; <c>NativeProjectionBinder</c>), which the shaper materializes with
    /// <c>ComplexTypeMaterializationBuilder</c>. Its stored form is not the CLR value, so the projection is flagged
    /// <see cref="MongoSelectDefinition.HasComplexValueProjectionLeaf"/>.
    /// </summary>
    public IComplexProperty? ComplexValue { get; } = complexValue;

    /// <summary>
    /// Set when the element is a whole owned object, or a whole list of them. Operators that compare it go by its mapped members, not by the stored
    /// document (<c>MongoAggregationExpressionRenderer.TryRenderOwnedContents</c>).
    /// </summary>
    public MongoOwnedValue? OwnedValue { get; } = ownedValue;

    /// <summary>
    /// What the element holds if it is a time computed by an earlier stage (<see cref="MongoDatePartExpression.ComputedTimeOf"/>).
    /// </summary>
    public MongoComputedTime ComputedTime { get; } = computedTime;

    /// <summary>
    /// The element holds a <c>TimeOfDay</c> computed by an earlier stage, so it is a number of ticks, unlike a stored
    /// <see cref="TimeSpan"/> (<see cref="MongoDatePartExpression.IsTimeOfDay"/>).
    /// </summary>
    public bool IsTimeOfDay
        => ComputedTime == MongoComputedTime.TimeOfDay;

    /// <summary>How the element holds a <see cref="char"/> that an earlier stage made. A stored one is a number, and a character of a text is text (#794).</summary>
    public MongoCharForm CharForm { get; init; }

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => [];

    /// <inheritdoc />
    public override Type Type { get; } = clrType;
}

/// <summary>The form of a <see cref="char"/> on the server.</summary>
internal enum MongoCharForm
{
    /// <summary>A number, or not a <see cref="char"/>.</summary>
    Default,

    /// <summary>A text of one character.</summary>
    Text,

    /// <summary>Text in some rows and a number in others, so nothing can be compared with it.</summary>
    Mixed
}

/// <summary>What a <see cref="MongoElementRefExpression"/> to a whole owned object, or a list of them, holds. A group key can be a complex value too.</summary>
/// <param name="EntityType">The owned type, of the items if it is a list, or the complex type.</param>
/// <param name="IsCollection">Whether it is a list.</param>
internal sealed record MongoOwnedValue(ITypeBase EntityType, bool IsCollection);
