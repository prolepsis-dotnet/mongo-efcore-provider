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

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// A literal nested sub-document built at projection time from a CLR construction
/// (<c>new Book { Id = e.Id, Title = e.Title }</c>) over root-relative fields; distinct from an owned
/// navigation's stored sub-document (<see cref="MongoElementRefExpression"/>).
/// </summary>
/// <remarks>
/// Renders as an inline document value (<c>{Book: {Id: "$Id", ...}}</c>) keyed by <see cref="Members"/>' names.
/// <see cref="OriginalExpression"/> is used only to rebuild the CLR object on read; it is never re-translated.
/// </remarks>
internal sealed class MongoDocumentConstructionExpression : MongoExpression
{
    public MongoDocumentConstructionExpression(
        Expression originalExpression,
        IReadOnlyList<(string MemberName, MongoExpression Value)> members,
        IReadOnlyCollection<string>? valuesOfNullable = null)
    {
        OriginalExpression = originalExpression;
        Members = members;
        ValuesOfNullable = valuesOfNullable ?? [];
    }

    /// <summary>The original construction, used to rebuild the CLR object once member values are read back.</summary>
    public Expression OriginalExpression { get; }

    /// <summary>Member names paired with their translated values, in declaration order.</summary>
    public IReadOnlyList<(string MemberName, MongoExpression Value)> Members { get; }

    /// <summary>
    /// The members that are read from the value of a nullable, as for <see cref="MongoProjection.ReadsValueOfNullable"/>: a null throws rather than being read as the
    /// default. Only the read side looks at them.
    /// </summary>
    public IReadOnlyCollection<string> ValuesOfNullable { get; }

    /// <summary>What the member <paramref name="memberName"/> was translated from, if that is known. Only to be looked at: nothing is bound by the name.</summary>
    public Expression? SourceOf(string memberName)
        => OriginalExpression.TryGetProjectionMembers(out var sources, allowPositionalConstructorArguments: true)
            ? sources.FirstOrDefault(m => m.MemberName == memberName).Value
            : null;

    /// <summary>
    /// The non-nullable members that are read from the document of an optional reference, <c>new { o.Customer!.Rank }</c>. They are missing where the reference is, and nothing
    /// says so to an operator that reads one, as <see cref="MongoProjection.ThrowsWhenUnmatched"/> does for a value outside an object.
    /// </summary>
    public IReadOnlyCollection<string> MembersOfOptionalReference { get; init; } = [];

    /// <summary>The type that C# reads a member as, which can be non-nullable where its value can be null (<c>x.Score.Value</c>).</summary>
    public Type TypeOfMember(string memberName)
        => OriginalExpression.TryGetProjectionMembers(out var members, allowPositionalConstructorArguments: true)
           && members.FirstOrDefault(m => m.MemberName == memberName).Value is { } member
            ? member.Type
            : Members.First(m => m.MemberName == memberName).Value.Type;

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => Members.Select(member => member.Value);

    /// <inheritdoc />
    public override Type Type
        => OriginalExpression.Type;
}
