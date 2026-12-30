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
using System.Collections;
using System.Linq;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using MongoDB.EntityFrameworkCore.Serializers;

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>
/// What may stand beside a <see cref="MongoComputedTime.ClockTime"/> (<c>x.At.DateTime</c>): .NET compares what two dates show, whatever their kinds, but the server
/// is sent a value as an instant, converted from local time.
/// </summary>
/// <remarks>
/// Only what <see cref="AsClockTime"/> knows is accepted, and the renderer refuses the rest (<see cref="IsMisreadBy"/>). If one value is moved and another is
/// missed, a bulk delete takes the wrong documents, and only on a computer that isn't on UTC. So a new kind of node must be refused until it is listed here.
/// </remarks>
internal static class MongoClockTimes
{
    /// <summary>
    /// <paramref name="date"/> with every value in it sent as what it shows; the same instance if there is nothing to change, and <see langword="null"/> if it may
    /// have a date that the server holds as something else than .NET shows.
    /// </summary>
    internal static MongoExpression? AsClockTime(MongoExpression date)
    {
        switch (date)
        {
            case MongoConditionalExpression conditional:
                return AsClockTime(conditional.IfTrue) is { } ifTrue && AsClockTime(conditional.IfFalse) is { } ifFalse
                    ? ReferenceEquals(ifTrue, conditional.IfTrue) && ReferenceEquals(ifFalse, conditional.IfFalse)
                        ? conditional
                        : new MongoConditionalExpression(conditional.Test, ifTrue, ifFalse)
                    : null;

            case MongoCoalesceExpression coalesce:
                return AsClockTime(coalesce.Left) is { } left && AsClockTime(coalesce.Right) is { } right
                    ? ReferenceEquals(left, coalesce.Left) && ReferenceEquals(right, coalesce.Right)
                        ? coalesce
                        : new MongoCoalesceExpression(left, right)
                    : null;

            case MongoDateAddExpression moved:
                return AsClockTime(moved.StartDate) is { } start
                    ? ReferenceEquals(start, moved.StartDate) ? moved : new MongoDateAddExpression(start, moved.Unit, moved.Amount)
                    : null;

            case MongoDatePartExpression { Part: MongoDatePart.Date } day:
                return AsClockTime(day.Operand) is { } time
                    ? ReferenceEquals(time, day.Operand) ? day : new MongoDatePartExpression(time, MongoDatePart.Date)
                    : null;

            case var _ when MongoDatePartExpression.IsClockTime(date):
            case MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath }:
            // A BSON value was written for what it is compared with.
            case MongoConstantExpression { Value: null or BsonValue or DateTime { Kind: DateTimeKind.Utc } }:
            case MongoParameterExpression { IsClockTime: true }:
            case MongoClockExpression { ShownIn: null }:
            case MongoTimeZoneExpression { IsLocalTime: false }:
                return date;

            case MongoConstantExpression { Value: DateTime value } constant when IsSentAsDate(constant.ForSerialization):
                return new MongoConstantExpression(DateTime.SpecifyKind(value, DateTimeKind.Utc), forSerialization: null);

            case MongoParameterExpression { ExplicitSerializer: null, ExtractFromEntityValue: false } parameter when IsSentAsDate(parameter.ForSerialization):
                return new MongoParameterExpression(
                    parameter.Name, forSerialization: null, arrayElementIndex: parameter.ArrayElementIndex, valueType: parameter.ValueType ?? typeof(DateTime?),
                    runtimeEvaluator: parameter.RuntimeEvaluator, explicitSerializer: ClockTimeSerializer.NullableInstance) { IsClockTime = true };

            // DateTime.Now
            case MongoClockExpression { ShownIn: { } timeZone }:
                return new MongoTimeZoneExpression(new MongoClockExpression(), MongoTimeZoneOperation.ToClockTime, timeZone);

            case MongoTimeZoneExpression { Operation: MongoTimeZoneOperation.ToInstant } local:
                return local.Operand;

            case MongoConstantExpression or MongoParameterExpression or MongoTimeZoneExpression:
                return null;

            // A stored date, or one computed from stored dates only: it shows the time in UTC.
            default:
                return date.AnyNode(MayHoldOtherDate) || NativeDateTimeKindReadBack.ReferencesKindSensitiveProperty(date) ? null : date;
        }
    }

    /// <summary>
    /// Whether <paramref name="node"/> compares or combines a clock time with a date that <see cref="AsClockTime"/> didn't make one of, or can't.
    /// </summary>
    internal static bool IsMisreadBy(MongoExpression node)
    {
        return node switch
        {
            MongoBinaryExpression { IsComparison: true } comparison => Differ(comparison.Left, comparison.Right),
            MongoConditionalExpression conditional => Differ(conditional.IfTrue, conditional.IfFalse),
            MongoCoalesceExpression coalesce => Differ(coalesce.Left, coalesce.Right),
            MongoComputedInExpression computedIn => MongoDatePartExpression.IsClockTime(computedIn.Needle)
                                                    && (!IsAlike(computedIn.Needle) || IsListOfOtherDates(computedIn.Values)),
            MongoArrayAnyExpression { Item: { } item } any => any.Array.Element.IsClockTime
                ? !IsAlike(item)
                : MongoDatePartExpression.IsClockTime(item) && any.Array.AnyNode(MayHoldOtherDate),
            MongoArrayExpression { Element.IsClockTime: true } array
                => array.Items?.Any(item => !IsAlike(item)) == true
                   || array.Second is { Element.IsClockTime: false } second && second.AnyNode(MayHoldOtherDate)
                   || array is { Operation: not MongoArrayOperation.Map, Source: { Element.IsClockTime: false } source } && source.AnyNode(MayHoldOtherDate),
            _ => false
        };

        static bool Differ(MongoExpression a, MongoExpression b)
            => (MongoDatePartExpression.IsClockTime(a) || MongoDatePartExpression.IsClockTime(b)) && !(IsAlike(a) && IsAlike(b));

        static bool IsAlike(MongoExpression date)
            => ReferenceEquals(AsClockTime(date), date);
    }

    /// <summary>
    /// Whether a value of the query, or of the clock, is a possible result of <paramref name="date"/>. Its form for a comparison with a clock time isn't the one it is stored in.
    /// </summary>
    internal static bool HoldsSentValue(MongoExpression date)
        => date switch
        {
            MongoConditionalExpression conditional => HoldsSentValue(conditional.IfTrue) || HoldsSentValue(conditional.IfFalse),
            MongoCoalesceExpression coalesce => HoldsSentValue(coalesce.Left) || HoldsSentValue(coalesce.Right),
            MongoDateAddExpression moved => HoldsSentValue(moved.StartDate),
            MongoDatePartExpression { Part: MongoDatePart.Date } day => HoldsSentValue(day.Operand),
            MongoConstantExpression { Value: null } => false,
            MongoConstantExpression or MongoParameterExpression or MongoClockExpression or MongoTimeZoneExpression => true,
            MongoArrayItemExpression or MongoArrayAggregateExpression or MongoArrayReduceExpression or MongoCurrentElementExpression
                => date.AnyNode(n => n is MongoConstantExpression { Value: DateTime or BsonDateTime } or MongoClockExpression or MongoTimeZoneExpression
                                         or MongoParameterExpression { IsClockTime: true } or MongoArrayExpression { Argument: MongoParameterExpression, Operation: MongoArrayOperation.Values }),
            _ => false
        };

    /// <summary>Whether a stored date is a possible result of <paramref name="date"/>, which is or stands beside a clock time.</summary>
    internal static bool MayBeStoredDate(MongoExpression date)
        => date switch
        {
            MongoConditionalExpression conditional => MayBeStoredDate(conditional.IfTrue) || MayBeStoredDate(conditional.IfFalse),
            MongoCoalesceExpression coalesce => MayBeStoredDate(coalesce.Left) || MayBeStoredDate(coalesce.Right),
            MongoDateAddExpression moved => MayBeStoredDate(moved.StartDate),
            MongoDatePartExpression { Part: MongoDatePart.Date } day => MayBeStoredDate(day.Operand),
            MongoConstantExpression or MongoParameterExpression or MongoClockExpression or MongoTimeZoneExpression
                or MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath } => false,
            _ => MongoDatePartExpression.ComputedTimeOf(date) is not (MongoComputedTime.ClockTime or MongoComputedTime.ConstructedDate)
        };

    /// <summary>
    /// Whether <paramref name="node"/> is, or an array has, a date that isn't a stored one: a value, the server's clock, or something of an earlier stage that isn't known.
    /// </summary>
    internal static bool MayHoldOtherDate(MongoExpression node)
        => node switch
        {
            MongoConstantExpression constant => IsDates(constant.Value),
            MongoParameterExpression { IsClockTime: false } parameter => parameter.Type == typeof(object)
                ? parameter.ValueType is not { } type || MayBeDates(type)
                : MayBeDates(parameter.Type),
            MongoClockExpression { ShownIn: not null } or MongoTimeZoneExpression { IsLocalTime: true } => true,
            MongoElementRefExpression { ValueProperty: null, ComputedTime: MongoComputedTime.None } reference => MayBeDates(reference.Type),
            MongoArrayReduceExpression { Element: null } reduce => MayBeDates(reduce.Type),
            MongoArrayExpression { Element.ComputedTime: MongoComputedTime.Unknown } => true,
            MongoArrayItemExpression { Value.ComputedTime: MongoComputedTime.Unknown } => true,
            MongoArrayReduceExpression { Element.ComputedTime: MongoComputedTime.Unknown } => true,
            _ => false
        };

    private static bool IsListOfOtherDates(MongoExpression values)
        => values is MongoParameterExpression { IsClockTime: false }
           || values is MongoConstantExpression { Value: IEnumerable list and not (string or BsonValue) } && list.OfType<DateTime>().Any(d => d.Kind != DateTimeKind.Utc)
           || values is MongoArrayExpression { Element.IsClockTime: false } array && array.AnyNode(MayHoldOtherDate);

    private static bool IsDates(object? value)
        => value is DateTime or BsonDateTime
           || value is IEnumerable list and not (string or BsonDocument) && list.Cast<object?>().Any(IsDates);

    private static bool MayBeDates(Type type)
        => type == typeof(object)
           || (type != typeof(string) && type.TryGetEnumerableElementType() is { } element ? element : type).UnwrapNullableType() == typeof(DateTime);

    private static bool IsSentAsDate(IProperty? property)
        => property is null
           || property.ClrType.UnwrapNullableType() == typeof(DateTime)
           && StoredSerialization.HasDefaultKeySerialization(property)
           && !NativeDateTimeKindReadBack.IsKindSensitive(property);
}
