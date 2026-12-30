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

/// <summary>The date-part components translated natively.</summary>
/// <remarks>
/// <see cref="TimeOfDay"/> and <see cref="TimeOfDayTicks"/> are a number of ticks since midnight. A <c>TimeSpan</c> is stored as text
/// by default, so neither is produced by the general value translator (see <see cref="MongoDatePartExpression.IsTimeOfDay"/>).
/// <see cref="TimeOfDayTicks"/> is a <see cref="DateTimeOffset"/>'s, computed from the stored <c>Ticks</c> field: the stored
/// <c>DateTime</c> is a BSON date, which keeps whole milliseconds only (and rounds a pre-1970 value the wrong way).
/// </remarks>
internal enum MongoDatePart
{
    Year,
    Month,
    Day,
    Hour,
    Minute,
    Second,
    Millisecond,
    DayOfWeek,
    DayOfYear,
    Date,
    TimeOfDay,
    TimeOfDayTicks,

    /// <summary>The date as a <see cref="DateOnly"/>. Only of the clock.</summary>
    CalendarDate
}

/// <summary>A time that the server computed and that a later stage must not take for a stored one of its type.</summary>
internal enum MongoComputedTime
{
    None,

    /// <summary>A <see cref="TimeSpan"/> that is a number of ticks (<see cref="MongoDatePartExpression.IsTimeOfDay"/>), not text.</summary>
    TimeOfDay,

    /// <summary>
    /// A date constructed from its parts (<see cref="MongoConstructedDateExpression"/>), or computed from one. It has no time zone, so it is read back
    /// with <see cref="DateTimeKind.Unspecified"/>, and a value is compared with it as the clock time that it shows, whatever its kind.
    /// </summary>
    ConstructedDate,

    /// <summary>
    /// The <c>DateTime</c> or <c>Date</c> of a stored <see cref="DateTimeOffset"/> (<see cref="MongoDateTimeOffsetLocalExpression"/>), or a date computed from
    /// one. A value is compared with it as a <see cref="ConstructedDate"/> is, but it can be used wherever another date can.
    /// </summary>
    ClockTime,

    /// <summary>
    /// A <see cref="ClockTime"/> in some documents and a stored <see cref="DateTime"/> in others (<c>x.When ?? x.At.DateTime</c>). A value is compared with it as with a
    /// <see cref="ClockTime"/>, because a stored date shows the time in UTC. It is read back as a stored date is: which of the two it was isn't known.
    /// </summary>
    ClockTimeOrStoredDate,

    /// <summary>
    /// The elements of an array that may be values sent as instants (<c>x.Paid ? time : x.When</c>). They are read as stored dates are, but can't stand beside a
    /// <see cref="ClockTime"/>.
    /// </summary>
    Unknown
}

/// <summary>
/// Extracts one <see cref="MongoDatePart"/> from a datetime-valued <see cref="Operand"/> (which may wrap a
/// <see cref="MongoDateTimeOffsetLocalExpression"/>) via the matching MQL date operator. Aggregation dialect only;
/// must never be admitted by <c>MongoQueryLanguageRenderer.IsQueryDialectRenderable</c>.
/// </summary>
internal sealed class MongoDatePartExpression(MongoExpression operand, MongoDatePart part) : MongoExpression
{
    public MongoExpression Operand { get; } = operand;

    public MongoDatePart Part { get; } = part;

    /// <summary>
    /// Whether <paramref name="node"/> is a <c>TimeOfDay</c>: computed here, or read from an earlier stage's output. It is
    /// a number of ticks, so it can't be compared or combined with a <see cref="TimeSpan"/> stored in its default form.
    /// </summary>
    internal static bool IsTimeOfDay(MongoExpression node)
        => node is MongoDatePartExpression { Part: MongoDatePart.TimeOfDay or MongoDatePart.TimeOfDayTicks }
            or MongoElementRefExpression { IsTimeOfDay: true };

    /// <summary>
    /// What a reference to <paramref name="node"/> from a later stage has to be marked as. Everything that creates one has to call this.
    /// </summary>
    internal static MongoComputedTime ComputedTimeOf(MongoExpression node)
        => node switch
        {
            _ when IsTimeOfDay(node) => MongoComputedTime.TimeOfDay,
            MongoConstructedDateExpression => MongoComputedTime.ConstructedDate,
            MongoDateTimeOffsetLocalExpression => MongoComputedTime.ClockTime,
            MongoCurrentElementExpression current => current.Element.ComputedTime,
            MongoArrayItemExpression item => item.Value.ComputedTime,
            MongoArrayAggregateExpression { ReturnsElement: true } aggregate => aggregate.Array.Element.ComputedTime,
            MongoArrayReduceExpression { Element: { } reduced } => reduced.ComputedTime,
            MongoMappedArrayReduceExpression reduce => ComputedTimeOf(reduce.ResultExpression ?? reduce.ElementExpression),
            MongoElementRefExpression element => element.ComputedTime,
            MongoDateAddExpression moved when IsClockTime(moved.StartDate) => ComputedTimeOf(moved.StartDate),
            MongoDatePartExpression { Part: MongoDatePart.Date } date when IsClockTime(date.Operand) => ComputedTimeOf(date.Operand),
            // The renderer refuses it where only one of the values is a constructed date (MongoConstructedDateExpression.IsMisreadBy).
            MongoConditionalExpression conditional
                when ComputedTimeOf(conditional.IfTrue) == MongoComputedTime.ConstructedDate
                     || ComputedTimeOf(conditional.IfFalse) == MongoComputedTime.ConstructedDate => MongoComputedTime.ConstructedDate,
            MongoCoalesceExpression coalesce
                when ComputedTimeOf(coalesce.Left) == MongoComputedTime.ConstructedDate
                     || ComputedTimeOf(coalesce.Right) == MongoComputedTime.ConstructedDate => MongoComputedTime.ConstructedDate,
            MongoConditionalExpression conditional => ClockTimeOf(conditional.IfTrue, conditional.IfFalse),
            MongoCoalesceExpression coalesce => ClockTimeOf(coalesce.Left, coalesce.Right),
            _ => MongoComputedTime.None
        };

    /// <summary>Whether <paramref name="node"/> is a <see cref="MongoComputedTime.ConstructedDate"/>.</summary>
    internal static bool IsConstructedDate(MongoExpression node)
        => ComputedTimeOf(node) == MongoComputedTime.ConstructedDate;

    /// <summary>
    /// Whether <paramref name="node"/> is a date without a time zone, a <see cref="MongoComputedTime.ConstructedDate"/> included. A value beside it has to be sent as
    /// the clock time that it shows (<see cref="MongoParameterExpression.IsClockTime"/>), not as an instant.
    /// </summary>
    internal static bool IsClockTime(MongoExpression node)
        => ComputedTimeOf(node) is MongoComputedTime.ConstructedDate or MongoComputedTime.ClockTime or MongoComputedTime.ClockTimeOrStoredDate;

    private static MongoComputedTime ClockTimeOf(MongoExpression left, MongoExpression right)
        => !IsClockTime(left) && !IsClockTime(right) ? MongoComputedTime.None
            : MongoClockTimes.MayBeStoredDate(left) || MongoClockTimes.MayBeStoredDate(right) ? MongoComputedTime.ClockTimeOrStoredDate
            : MongoComputedTime.ClockTime;

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => [Operand];

    /// <inheritdoc />
    public override Type Type { get; } = part switch
    {
        MongoDatePart.Date => typeof(DateTime),
        MongoDatePart.CalendarDate => typeof(DateOnly),
        MongoDatePart.DayOfWeek => typeof(DayOfWeek),
        MongoDatePart.TimeOfDay or MongoDatePart.TimeOfDayTicks => typeof(TimeSpan),
        _ => typeof(int)
    };
}
