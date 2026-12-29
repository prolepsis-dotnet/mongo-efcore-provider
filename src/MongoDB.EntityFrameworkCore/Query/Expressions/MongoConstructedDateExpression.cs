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
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// <c>new DateTime(x.When.Year, x.When.Month, 1)</c>, rendered as <c>$dateFromParts</c>. A clock time: its kind is <see cref="DateTimeKind.Unspecified"/>,
/// and the server holds it as if it were UTC.
/// </summary>
/// <remarks>
/// Only a group key holds one (<see cref="MongoGroupElementTranslator.TryTranslateConstructedDate"/>). What reads it at a later stage is marked
/// <see cref="MongoComputedTime.ConstructedDate"/>. Aggregation dialect only.
/// </remarks>
internal sealed class MongoConstructedDateExpression : MongoExpression
{
    private MongoConstructedDateExpression(IReadOnlyList<MongoExpression> parts)
        => Parts = parts;

    /// <summary>The year, month and day; then none, or the hour, minute and second; then none, or the millisecond.</summary>
    public IReadOnlyList<MongoExpression> Parts { get; }

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => Parts;

    /// <inheritdoc />
    public override Type Type
        => typeof(DateTime);

    /// <summary>
    /// Whether a part is a value that is only known when the query runs, so that the date may not exist. The server then has to check it for each row, and fail if it doesn't.
    /// </summary>
    public bool MayNotExist
        => Parts.Any(IsVariable);

    /// <summary>
    /// Creates the expression if <paramref name="parts"/> always are those of a date that exists, or if one of them is a variable (<see cref="MayNotExist"/>).
    /// For a date that doesn't exist .NET throws, where <c>$dateFromParts</c> carries over into the next month or year.
    /// </summary>
    internal static bool TryCreate(IReadOnlyList<MongoExpression> parts, [NotNullWhen(true)] out MongoConstructedDateExpression? result)
    {
        result = parts.Count is 3 or 6 or 7
                 && IsWithin(parts[0], 1, 9999)
                 && IsWithin(parts[1], 1, 12)
                 && (parts.Any(IsVariable) ? IsWithin(parts[2], 1, 31) && parts.Any(ReadsRow) : IsDayOfMonth(parts[2], parts[0], parts[1]))
                 && (parts.Count == 3 || IsWithin(parts[3], 0, 23) && IsWithin(parts[4], 0, 59) && IsWithin(parts[5], 0, 59))
                 && (parts.Count < 7 || IsWithin(parts[6], 0, 999))
            ? new MongoConstructedDateExpression(parts)
            : null;
        return result is not null;
    }

    /// <summary>Applies <paramref name="rewrite"/>, which must not change a value, to every part.</summary>
    internal MongoConstructedDateExpression With(Func<MongoExpression, MongoExpression> rewrite)
        => new(Parts.Select(rewrite).ToList());

    /// <summary>
    /// Whether <paramref name="node"/> does something with a <see cref="MongoComputedTime.ConstructedDate"/> that isn't known to give what .NET does. The date is
    /// a clock time, but any other date beside it is an instant that is read back with another kind, and a value is sent as one unless
    /// <see cref="MongoParameterExpression.IsClockTime"/>. So this lists what is right, and the renderer, which every node passes, refuses the rest.
    /// </summary>
    internal static bool IsMisreadBy(MongoExpression node)
    {
        return node switch
        {
            // An object holds one, but the server would compare or combine it as a whole.
            MongoDocumentConstructionExpression => false,
            _ when !node.Children.Any(Holds) => false,
            MongoDateAddExpression or MongoDatePartExpression => false,
            MongoConditionalExpression conditional => !IsOneOrNull(conditional.IfTrue) || !IsOneOrNull(conditional.IfFalse),
            MongoCoalesceExpression coalesce => !IsOneOrNull(coalesce.Left) || !IsOneOrNull(coalesce.Right),
            MongoBinaryExpression { IsComparison: true } comparison => !IsComparable(comparison.Left) || !IsComparable(comparison.Right),
            MongoComputedInExpression computedIn => !IsComparable(computedIn.Needle) || !IsComparable(computedIn.Values),
            _ => true
        };

        static bool Holds(MongoExpression child)
            => child is MongoDocumentConstructionExpression or MongoArrayExpression
                ? child.Children.Any(Holds)
                : MongoDatePartExpression.IsConstructedDate(child);

        // Also $$REMOVE, which gives no value.
        static bool IsOneOrNull(MongoExpression value)
            => MongoDatePartExpression.IsConstructedDate(value)
               || value is MongoConstantExpression { Value: null } or MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath };

        static bool IsComparable(MongoExpression value)
            => IsOneOrNull(value) || value is MongoParameterExpression { IsClockTime: true };
    }

    private static bool IsDayOfMonth(MongoExpression day, MongoExpression year, MongoExpression month)
        => IsWithin(day, 1, 28)
           // The day of the date that the year and the month are of.
           || day is MongoDatePartExpression { Part: MongoDatePart.Day, Operand: var dayOf }
           && year is MongoDatePartExpression { Part: MongoDatePart.Year, Operand: var yearOf }
           && month is MongoDatePartExpression { Part: MongoDatePart.Month, Operand: var monthOf }
           && IsSameDate(dayOf, yearOf) && IsSameDate(dayOf, monthOf)
           // `new DateTime(x.When.Year, 12, 31)`; not 29 February, which most years don't have.
           || month is MongoConstantExpression { Value: int number }
           && IsWithin(day, 1, DateTime.DaysInMonth(2023, number));

    private static bool IsSameDate(MongoExpression a, MongoExpression b)
        => ReferenceEquals(a, b)
           || (a, b) switch
           {
               (MongoDatePartExpression { Part: MongoDatePart.Date } date1, MongoDatePartExpression { Part: MongoDatePart.Date } date2)
                   => IsSameDate(date1.Operand, date2.Operand),
               (MongoDateTimeOffsetLocalExpression local1, MongoDateTimeOffsetLocalExpression local2) => IsSameDate(local1.Operand, local2.Operand),
               _ => MongoAggregationExpressionRenderer.IsSameStoredValue(a, b)
           };

    // Not a computation with one, which can overflow, and not one that may be null: the server would answer null, where .NET throws.
    private static bool IsVariable(MongoExpression part)
        => part is MongoParameterExpression { ValueType: { IsValueType: true } type } && Nullable.GetUnderlyingType(type) is null;

    // The server evaluates an expression that doesn't, also one of the clock, before it reads a row, and so would fail whether the date exists or not.
    private static bool ReadsRow(MongoExpression part)
        => part is MongoFieldExpression or MongoOuterFieldExpression or MongoElementRefExpression || part.Children.Any(ReadsRow);

    private static bool IsWithin(MongoExpression part, long least, long greatest)
        => IsVariable(part) || RangeOf(part) is var (min, max) && min >= least && max <= greatest;

    // The values that an integer can have, if that is known: `(x.When.Month - 1) / 3 * 3 + 1` is 1 to 10. Not if it can overflow, which .NET answers with
    // another number.
    private static (long Min, long Max)? RangeOf(MongoExpression node)
        => ComputeRange(node) is var (min, max) && min >= int.MinValue && max <= int.MaxValue ? (min, max) : null;

    private static (long Min, long Max)? ComputeRange(MongoExpression node)
    {
        switch (node)
        {
            case MongoConstantExpression { Value: int value }:
                return (value, value);

            case MongoDatePartExpression datePart:
                return datePart.Part switch
                {
                    MongoDatePart.Year => (1, 9999),
                    MongoDatePart.Month => (1, 12),
                    MongoDatePart.Day => (1, 31),
                    MongoDatePart.Hour => (0, 23),
                    MongoDatePart.Minute or MongoDatePart.Second => (0, 59),
                    MongoDatePart.Millisecond => (0, 999),
                    _ => null
                };

            case MongoBinaryExpression { IsArithmetic: true } arithmetic
                when RangeOf(arithmetic.Left) is var (leftMin, leftMax) && RangeOf(arithmetic.Right) is var (rightMin, rightMax):
                return arithmetic.Operator switch
                {
                    MongoBinaryOperator.Add => (leftMin + rightMin, leftMax + rightMax),
                    MongoBinaryOperator.Subtract => (leftMin - rightMax, leftMax - rightMin),
                    MongoBinaryOperator.Multiply when leftMin >= 0 && rightMin >= 0 => (leftMin * rightMin, leftMax * rightMax),
                    MongoBinaryOperator.IntegerDivide when leftMin >= 0 && rightMin > 0 => (leftMin / rightMax, leftMax / rightMin),
                    MongoBinaryOperator.Modulo when leftMin >= 0 && rightMin > 0 => (0, rightMax - 1),
                    _ => null
                };

            default:
                return null;
        }
    }
}
