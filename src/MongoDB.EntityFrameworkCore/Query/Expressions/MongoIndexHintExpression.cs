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

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// A test that lets the query dialect use an index, beside an exact test that implies it: one end of the range over a stored
/// <see cref="DateTimeOffset"/> document, next to the comparison of its instant, or an <c>$elemMatch</c> with such ranges, next to the exact quantifier.
/// </summary>
/// <remarks>
/// It never decides whether a document matches, so the aggregation dialect leaves it out (it renders <see langword="true"/>). Only the code that
/// builds the exact test beside it may create one. A comparison that merely looks like such a range is a <see cref="MongoBinaryExpression"/>, and is
/// always rendered.
/// </remarks>
internal sealed class MongoIndexHintExpression(MongoExpression test) : MongoExpression
{
    public MongoExpression Test { get; } = test;

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => [Test];

    /// <inheritdoc />
    public override Type Type => typeof(bool);
}
