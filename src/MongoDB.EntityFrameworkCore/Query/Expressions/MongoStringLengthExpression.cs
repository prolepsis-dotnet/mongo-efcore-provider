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
/// The length of a string, rendered in the aggregation-expression dialect as <c>$strLenCP</c>, or of a <c>byte[]</c>, as <c>$binarySize</c>.
/// </summary>
/// <remarks>
/// Produces an integer value, not a predicate, so it has no query-dialect form and must never be admitted by
/// <c>MongoQueryLanguageRenderer.IsQueryDialectRenderable</c>. <paramref name="isBinary"/> comes from the type in the query, because the
/// type of <paramref name="operand"/> isn't always known: a parameter without a property is an <see cref="object"/>.
/// </remarks>
internal sealed class MongoStringLengthExpression(MongoExpression operand, bool isBinary = false) : MongoExpression
{
    public MongoExpression Operand { get; } = operand;

    /// <summary>Whether the operand is a <c>byte[]</c>.</summary>
    public bool IsBinary { get; } = isBinary;

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => [Operand];

    /// <inheritdoc />
    public override Type Type { get; } = typeof(int);
}
