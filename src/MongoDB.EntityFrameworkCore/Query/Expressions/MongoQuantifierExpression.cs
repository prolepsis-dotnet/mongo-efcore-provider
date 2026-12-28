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
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// A quantifier over an array in the aggregation dialect — <c>b.Posts.Any(p =&gt; p.X == b.Y)</c> or <c>All</c>. Renders as
/// <c>$anyElementTrue</c>/<c>$allElementsTrue</c> over a <c>$map</c>.
/// </summary>
/// <remarks>
/// For what <c>$elemMatch</c> can't express: a predicate that reads the enclosing document or two fields of the element, or
/// computes a value (a <c>$map</c>'s <c>in</c> can do all of these), and every quantifier over a complex collection. Other
/// quantifiers use the index-friendlier <see cref="MongoElemMatchExpression"/>.
/// <see cref="ElementPredicate"/> is translated directly for both kinds; <see cref="NativeTranslation.MongoExpressionNegator"/>
/// negates by De Morgan (flip <see cref="Kind"/>, negate the predicate).
/// </remarks>
internal sealed class MongoQuantifierExpression : MongoExpression
{
    /// <param name="arrayPath">Always outer-relative, unlike <see cref="MongoElemMatchExpression.ArrayPath"/>.</param>
    /// <param name="elementPredicate">
    /// Element-relative paths (rendered against the <c>$map</c> variable) plus <see cref="MongoOuterFieldExpression"/>
    /// paths for the enclosing entity.
    /// </param>
    /// <param name="kind">Whether the quantifier is <c>Any</c> or <c>All</c>.</param>
    public MongoQuantifierExpression(MongoElementRefExpression arrayPath, MongoExpression elementPredicate, MongoExpressionTranslator.MongoQuantifierKind kind)
    {
        ArrayPath = arrayPath;
        ElementPredicate = elementPredicate;
        Kind = kind;
    }

    /// <summary>The embedded array's path, relative to the outer document root.</summary>
    public MongoElementRefExpression ArrayPath { get; }

    public MongoExpression ElementPredicate { get; }

    public MongoExpressionTranslator.MongoQuantifierKind Kind { get; }

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => [ArrayPath, ElementPredicate];

    /// <inheritdoc />
    public override Type Type => typeof(bool);
}
