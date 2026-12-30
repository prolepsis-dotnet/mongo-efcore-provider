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
/// The current instant, read from the server's clock: <c>$$NOW</c>, which has one value for the whole operation.
/// </summary>
/// <remarks>
/// Aggregation dialect only. It must never be admitted by <c>MongoQueryLanguageRenderer.IsQueryDialectRenderable</c>: as a value in the query
/// dialect <c>"$$NOW"</c> is an ordinary string, which matches nothing without an error.
/// </remarks>
internal sealed class MongoClockExpression : MongoExpression
{
    /// <summary>
    /// The time zone in which .NET shows this instant (<c>DateTime.Now</c>), or <see langword="null"/> for UTC. Beside a clock time that is what counts.
    /// </summary>
    public string? ShownIn { get; init; }

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => [];

    /// <inheritdoc />
    public override Type Type
        => typeof(DateTime);

    /// <summary>Whether <paramref name="node"/>, or a value or condition in it, is computed from the clock.</summary>
    /// <remarks>A comparison that isn't seen to read the clock loses its guard against documents without the field.</remarks>
    internal static bool IsReadBy(MongoExpression node)
        => node.AnyNode(n => n is MongoClockExpression or MongoClockOffsetExpression);

    /// <summary>Whether <paramref name="node"/> is computed from the clock and values that are known, so that it is never null.</summary>
    internal static bool IsOnlySourceOf(MongoExpression node)
        => node switch
        {
            MongoClockExpression => true,
            MongoTimeZoneExpression timeZone => IsOnlySourceOf(timeZone.Operand),
            MongoDatePartExpression datePart => IsOnlySourceOf(datePart.Operand),
            MongoDateAddExpression dateAdd => IsOnlySourceOf(dateAdd.StartDate) && IsKnown(dateAdd.Amount),
            MongoConvertExpression convert => IsOnlySourceOf(convert.Operand),
            MongoBinaryExpression { IsArithmetic: true } arithmetic => IsOnlySourceOf(arithmetic.Left) && IsKnown(arithmetic.Right),
            _ => false
        };

    private static bool IsKnown(MongoExpression node)
        => node switch
        {
            MongoConstantExpression or MongoParameterExpression => true,
            MongoBinaryExpression { IsArithmetic: true } arithmetic => IsKnown(arithmetic.Left) && IsKnown(arithmetic.Right),
            _ => IsOnlySourceOf(node)
        };
}
