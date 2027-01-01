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
/// The exact instant, in UTC ticks, of a <see cref="DateTimeOffset"/> document that isn't a field: an element or item of an array.
/// Null for a null or missing one. A field is read by its elements (<c>MongoExpressionTranslator.Instant</c>).
/// </summary>
/// <remarks>
/// It has no query-dialect form. A value can be stored in another form than the document, by an older version (<c>[ticks, offset]</c>) or a
/// converter that isn't known any more after an earlier stage. That has no instant: it is null, or with <see cref="IsKey"/> the stored value.
/// </remarks>
internal sealed class MongoInstantExpression(MongoExpression operand, bool isKey = false) : MongoExpression
{
    public MongoExpression Operand { get; } = operand;

    /// <summary>Whether it is only compared with other values like it, as the key of a group is.</summary>
    public bool IsKey { get; } = isKey;

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => [Operand];

    /// <inheritdoc />
    public override Type Type
        => typeof(long?);
}
