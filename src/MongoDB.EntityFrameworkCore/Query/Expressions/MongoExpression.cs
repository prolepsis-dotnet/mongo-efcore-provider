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
/// Abstract base class for all dialect-agnostic MongoDB query expression nodes, used by the native translator,
/// lowerer, and renderers.
/// </summary>
/// <remarks>
/// <see cref="VisitChildren"/> is a no-op identity. A consumer that asks something of a whole tree walks <see cref="Children"/>, with
/// <see cref="AnyNode"/> or with arms only for the nodes that need a rule of their own; one that treats every node differently (a renderer,
/// a rewriter) is a hand-written <c>switch</c>.
/// </remarks>
internal abstract class MongoExpression : Expression
{
    /// <inheritdoc />
    public override ExpressionType NodeType
        => ExpressionType.Extension;

    /// <summary>
    /// Every expression this node holds, whatever its role. That includes one evaluated for each element of an array (a predicate, a selector),
    /// where a path is relative to the element, not to the document.
    /// </summary>
    /// <remarks><c>MongoExpressionNodeCoverageTests.Children_are_all_the_nodes_that_a_node_holds</c> fails for one that is left out.</remarks>
    public abstract IEnumerable<MongoExpression> Children { get; }

    /// <summary>Whether <paramref name="predicate"/> holds for this node or any node below it.</summary>
    public bool AnyNode(Func<MongoExpression, bool> predicate)
        => predicate(this) || Children.Any(child => child.AnyNode(predicate));

    /// <inheritdoc />
    protected override Expression VisitChildren(ExpressionVisitor visitor)
        => this;
}

/// <summary>
/// Binary comparison and logical operators for <see cref="MongoBinaryExpression"/>.
/// </summary>
internal enum MongoBinaryOperator
{
    Equal,
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
    AndAlso,
    OrElse,
    Add,
    Subtract,
    Multiply,
    Divide,

    /// <summary>
    /// C# division of integers of at most 32 bits: <c>$divide</c> wrapped in <c>$toLong</c>, which truncates. MongoDB's <c>$divide</c> always yields
    /// a <c>double</c>, which would compare wrongly, fail to deserialize into an integral member, and turn the <c>long</c> arithmetic it is
    /// part of into that of doubles.
    /// </summary>
    /// <remarks>
    /// Chosen at translate time from the node's CLR type: by render time widening <c>Convert</c>s
    /// (<c>(double)a / b</c>) are unwrapped, so the operands would look integral.
    /// </remarks>
    IntegerDivide,

    /// <summary>
    /// C# division with a <c>long</c> or <c>ulong</c> result: <see cref="IntegerDivide"/>, calculated as Decimal128, because a <c>double</c> is
    /// exact only up to 2^53 (#278). The 34 digits of a Decimal128 are enough for the quotient of any two longs to truncate correctly.
    /// </summary>
    LongDivide,

    Modulo,

    /// <summary>Integer <c>&amp;</c> (<c>$bitAnd</c>).</summary>
    BitAnd,

    /// <summary>Integer <c>|</c> (<c>$bitOr</c>).</summary>
    BitOr,

    /// <summary>Integer <c>^</c> (<c>$bitXor</c>).</summary>
    BitXor
}

/// <summary>
/// Unary operators for <see cref="MongoUnaryExpression"/>.
/// </summary>
internal enum MongoUnaryOperator
{
    Not,

    /// <summary>Integer bitwise complement (<c>~x</c>, <c>$bitNot</c>); typed as the operand's integer type.</summary>
    BitNot
}
