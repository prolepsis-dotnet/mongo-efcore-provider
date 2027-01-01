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

using System.Collections.Generic;

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// Dialect-neutral IR for a native <c>$group</c>: the grouping key and the accumulators produced over each group.
/// </summary>
internal sealed class MongoGrouping(
    IReadOnlyList<MongoGroupingKeyPart> key,
    IReadOnlyList<MongoGroupAccumulator> accumulators)
{
    /// <summary>Grouping key parts. A single part with <see cref="MongoGroupingKeyPart.Name"/> null is a scalar key
    /// rendered directly as <c>_id</c>; named parts render as a composite <c>_id</c> sub-document.</summary>
    public IReadOnlyList<MongoGroupingKeyPart> Key { get; } = key;

    /// <summary>Accumulators, one per aggregate output field.</summary>
    public IReadOnlyList<MongoGroupAccumulator> Accumulators { get; } = accumulators;

    public bool IsCompositeKey => Key.Count != 1 || Key[0].Name != null;

    /// <summary>
    /// Whether the rows of a <c>Distinct</c> are objects that a constructor makes from the key (<c>Select(o => new Row(o.Name)).Distinct()</c>). What the
    /// constructor does with its argument isn't known, so an operator can't read a member of the row, or the row itself, as the key: a member
    /// <c>Name</c> may hold something else than the field <c>Name</c> (#400). A tuple holds its arguments, so it doesn't count.
    /// </summary>
    public bool HasConstructedRows { get; init; }
}

/// <summary>One part of a grouping key. <paramref name="Name"/> is null for a scalar (single-part) key.</summary>
/// <param name="Name">The key part's name, or null for a scalar key.</param>
/// <param name="FieldRef">The keyed value.</param>
/// <param name="ThrowsOnNull">
/// Carried from the projection's <see cref="MongoProjection.ThrowsOnNull"/> for a projected Distinct's key part.
/// Operators resolving the flattened alias (through <c>MongoExpressionTranslator.DistinctAliasScope</c>, which sees only
/// this grouping) mark their element reference with it.
/// </param>
/// <param name="MarksMissing">
/// A named key part over a value that may be MISSING (<c>NonNullableValueRead.DefaultOnMalformedMissing</c>). The
/// <c>$group</c> <c>_id</c> also carries <c>&lt;Name&gt;</c><see cref="MissingMarkerSuffix"/>
/// (<c>{ $eq: [ { $type: value }, "missing" ] }</c>), since an <c>_id</c> whose only sub-key is MISSING answers
/// <c>{ Name: null }</c>. With the marker a missing and a null value form two groups, as in driver-LINQ, and the
/// flatten restores MISSING from it.
/// </param>
/// <param name="RowPath">Of a <c>Distinct</c>: <see cref="MongoProjection.RowPath"/> of the projection that the part comes from.</param>
/// <param name="ReadsNullStrictly">
/// Of a <c>Distinct</c>: the value has a non-nullable type, but is null where C# throws, because the document that it is in isn't there (<c>o.Customer.Rank</c>) or it is
/// the value of a nullable one (<c>o.Score.Value</c>). A <c>GroupBy</c> of the rows must not take the null for a value.
/// </param>
/// <param name="ConvertedProperty">
/// Of a <c>Distinct</c>: the property that the value has to be read through, where <paramref name="FieldRef"/> is not the property's field itself.
/// </param>
/// <param name="CastByReader">Of a <c>Distinct</c> of groups: <see cref="MongoProjection.CastByReader"/> of the projection that the part comes from.</param>
/// <param name="IsValueOfNullable">
/// The key is the <c>Value</c> of a nullable one that can be null, for which .NET throws. Unlike <paramref name="ThrowsOnNull"/>, a read of the key doesn't tell.
/// </param>
/// <param name="IsRow">Of a <c>Distinct</c>: <see cref="MongoProjection.IsRow"/> of the projection that the part comes from.</param>
/// <param name="IsStoredAsUtc">Of a <c>Distinct</c> of groups: the value is a date that the server has as the UTC time that it is read as (<c>MongoProjectedAliasScope.IsStoredAsUtc</c>).</param>
internal sealed record MongoGroupingKeyPart(
    string? Name, MongoExpression FieldRef, bool ThrowsOnNull = false, bool MarksMissing = false, string? RowPath = null,
    bool ReadsNullStrictly = false, Microsoft.EntityFrameworkCore.Metadata.IProperty? ConvertedProperty = null, bool CastByReader = false,
    bool IsRow = false, bool IsStoredAsUtc = false, bool IsValueOfNullable = false)
{
    /// <summary>The property that the value is stored as, if it is the value of one.</summary>
    public Microsoft.EntityFrameworkCore.Metadata.IProperty? StoredProperty
        => (FieldRef as MongoFieldExpression)?.Property ?? ConvertedProperty;

    /// <summary>Whether the rows of a <c>Distinct</c> are this value alone, <c>Select(o => o.Rank).Distinct()</c>, and there is one in each.</summary>
    public bool IsValueOfRow
        => IsRow && !ReadsNullStrictly && !CastByReader && (FieldRef.Type.IsValueType || FieldRef.Type == typeof(string));

    /// <summary>The path in the row of a <c>Distinct</c> of the member that the part is for.</summary>
    public string? MemberPath
        => RowPath ?? Name;

    /// <summary>Suffix of the <c>_id</c> sub-key holding a <see cref="MarksMissing"/> part's missing marker.</summary>
    internal const string MissingMarkerSuffix = "__isMissing";
}

/// <summary>One <c>$group</c> accumulator. <paramref name="Operand"/> is null for count (<c>$sum: 1</c>).</summary>
/// <param name="OutputField">The output field.</param>
/// <param name="Operator">The accumulator operator.</param>
/// <param name="Operand">The accumulated value, or null for count.</param>
/// <param name="SortBy">
/// For <c>$first</c> over an ordered group (<c>g.OrderBy(k).First()</c>): the ordering the group's documents must have been sorted into
/// before the <c>$group</c>. Only valid when this is the grouping's sole accumulator, since the sort changes what any other order-sensitive accumulator sees.
/// </param>
internal sealed record MongoGroupAccumulator(
    string OutputField, string Operator, MongoExpression? Operand, IReadOnlyList<MongoOrdering>? SortBy = null);
