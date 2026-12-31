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
using System.Linq.Expressions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// A part of a group's key or an aggregate over its elements, in a lambda over an <c>IGrouping</c> (<c>g.Key</c>, <c>g.Sum(o => o.Amount)</c>), replaced by
/// what the <c>$group</c> outputs for it. The rest of the lambda is then an ordinary expression, which <see cref="MongoExpressionTranslator"/> translates.
/// </summary>
internal sealed class MongoGroupValueExpression(MongoExpression value, Type type) : Expression
{
    /// <summary>What reads the value from the <c>$group</c>'s output.</summary>
    public MongoExpression Value { get; } = value;

    /// <summary>
    /// Whether it is a computed key whose date parts are those that the server takes from it (<c>x.Date.Date</c>). A key that is a property tells by that.
    /// </summary>
    public bool IsComputedUtcDate { get; init; }

    /// <inheritdoc />
    public override Type Type { get; } = type;

    /// <inheritdoc />
    public override ExpressionType NodeType => ExpressionType.Extension;

    /// <inheritdoc />
    protected override Expression VisitChildren(ExpressionVisitor visitor) => this;
}
