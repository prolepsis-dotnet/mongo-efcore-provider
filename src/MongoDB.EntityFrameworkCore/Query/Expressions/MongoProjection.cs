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

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// A single output field of a native <c>$project</c> stage: an output element name paired with the dialect-neutral
/// <see cref="MongoExpression"/> that produces its value.
/// </summary>
/// <param name="Alias">The output element name; must match the alias the DOM shaper reads by.</param>
/// <param name="Expression">The source expression.</param>
/// <param name="Source">
/// The LINQ selector subtree <paramref name="Expression"/> was translated from, rebased onto the source shaper
/// (see <see cref="MongoSelectDefinition.RebaseProjectionSources"/>), or <see langword="null"/> when not recorded;
/// lets the projection binding visitor recognize the exact node the server computed.
/// </param>
/// <param name="ThrowsOnNull">
/// The value is a null-propagated scalar read back as a non-nullable value type (<c>x.S.Length</c> over a nullable
/// <c>S</c>; see <c>MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead</c>). The read side reads it as
/// <c>T?</c> and throws EF's "Nullable object must have a value." on null rather than reading <c>default(T)</c>. Set
/// by the emit side from the same predicate call that admitted the leaf; never re-derived.
/// </param>
/// <param name="ReadsValueOfNullable">
/// Read-side only: a member of a grouped result that is made from the value of a nullable key or aggregate (<c>(int)g.Key</c>, <c>g.Key.Value + 1</c>). It reads as
/// with <paramref name="ThrowsOnNull"/>, but no later operator declines over it.
/// </param>
/// <param name="PrunedElementFields">
/// For a projected owned array whose consumer reads only some of each element's sub-documents and arrays (an element
/// <c>Select</c>, <c>NativeProjectionBinder.TryMatchOwnedArraySelectLeaf</c>): the element names each array element keeps, rendered as a
/// per-element <c>$map</c> by <c>MongoPipelineFactory</c>. Every stored scalar is kept, so a required property is never missing from
/// a document that had it; only owned navigations the consumer never touches are left out. <see langword="null"/> projects the array whole. The
/// one exception: a Select the cursor evaluates in place, which constructs no element, narrows this to the scalars it reads once the streaming
/// shaper is chosen (<c>MongoSelectDefinition.TryNarrowArrayProjection</c>).
/// </param>
/// <param name="ThrowsOnMalformedNull">
/// Read-side only: a reference to an upstream computed leaf classified <c>NonNullableValueRead.ThrowOnMalformedNull</c>
/// (a projected Distinct's flattened key over <c>x.Rank + 1</c>), read strictly. Unlike
/// <paramref name="ThrowsOnNull"/>, no emit-side consumer looks at it, so no later operator declines over it.
/// </param>
/// <param name="DefaultsOnMalformedMissing">
/// Read-side only: a projected Distinct's flattened key over a leaf classified
/// <c>NonNullableValueRead.DefaultOnMalformedMissing</c> (<c>x.Rank > 1 ? -1 : x.Rank</c>); its key part
/// <c>MongoGroupingKeyPart.MarksMissing</c> and the flatten restores MISSING from the marker. A missing value reads
/// as <c>default(T)</c>, a null throws.
/// </param>
/// <param name="RenderedAs">
/// What the server evaluates instead of <paramref name="Expression"/>, when they differ: the same leaf with each value read from an
/// optional joined document answering null when that document isn't there (<c>NativeJoinScopeProjectionBinder.CreateValueProjection</c>), so that it can be told from a
/// document that lacks the element. <paramref name="Expression"/> stays what the leaf is resolved and classified by.
/// </param>
/// <param name="ThrowsWhenUnmatched">
/// Read-side only: a null here means the joined document isn't there, so a non-nullable read throws EF's "Nullable object must have a
/// value." A missing value still reads as it did without this flag.
/// </param>
/// <param name="InsideProjectedDocument">
/// The value lies inside an owned document this projection also returns (<c>x.Address.City</c> beside <c>x.Address</c>), and
/// <paramref name="Alias"/> is its dotted path from the root. The leaf is read from that document and left out of the <c>$project</c>, which
/// rejects a path together with one inside it.
/// </param>
/// <param name="IsOwnerKey">
/// The key that the shaper of an owned object needs, and no value of the query's: two rows that differ only here are equal.
/// </param>
/// <param name="RowPath">
/// The member of the row that the value is for, <c>P.Name</c> for <c>new { P = new { x.Name, .. } }</c>, whose members are projected one by one under their own
/// names; <see langword="null"/> where only the alias is known.
/// </param>
/// <param name="ReadsOptionalReference">
/// The value is computed from a member of a joined document that may not be there (<c>o.Customer.Rank + 1</c>), and is null without it, though its type is not nullable.
/// </param>
/// <param name="ReadAsOtherType">Of a grouped result: the member has another type than the value, up to nullability (<c>(long)g.Key</c>).</param>
/// <param name="CastByReader">
/// Of a grouped result: the value is cast only when it is read, and two of them can become one (<c>(float)g.Key</c>), so the server can't compare it.
/// </param>
/// <param name="IsRow">
/// The value is the row itself, <c>Select(o => o.Date)</c> or <c>Select(g => g.Key)</c>, and <paramref name="Alias"/> no member of it. The value can have a member of that name,
/// <c>Date</c> of a <c>DateTime</c>, which is then another value.
/// </param>
internal readonly record struct MongoProjection(
    string Alias,
    MongoExpression Expression,
    System.Linq.Expressions.Expression? Source = null,
    bool ThrowsOnNull = false,
    bool ThrowsOnMalformedNull = false,
    bool DefaultsOnMalformedMissing = false,
    System.Collections.Generic.IReadOnlyList<string>? PrunedElementFields = null,
    MongoExpression? RenderedAs = null,
    bool ThrowsWhenUnmatched = false,
    bool InsideProjectedDocument = false,
    bool IsOwnerKey = false,
    bool ReadsValueOfNullable = false,
    string? RowPath = null,
    bool ReadsOptionalReference = false,
    bool ReadAsOtherType = false,
    bool CastByReader = false,
    bool IsRow = false)
{
    /// <summary>The path in the row of the member that the value is for. Two objects of a row can have one name, so a member is looked up by this, not by the alias.</summary>
    public string MemberPath
        => RowPath ?? Alias;

    /// <summary>The expression the server evaluates.</summary>
    public MongoExpression ServerExpression
        => RenderedAs ?? Expression;
}
