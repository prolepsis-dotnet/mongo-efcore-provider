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
/// Compares a <see cref="MongoComputedTime.ClockTime"/> (<c>x.At.DateTime</c>) with another date. .NET compares what the two show, whatever their kinds, but a value is
/// sent to the server as an instant, converted from local time.
/// </summary>
/// <remarks>
/// A value is changed only inside the one comparison that needs it, and only if everything on both sides is known (<see cref="AsClockTime"/>). Otherwise the comparison is
/// left as it is. A changed value that gets anywhere else (a key, a tuple, a list, a setter) is compared there with one that isn't changed, and a bulk delete then
/// takes the wrong documents, only on a computer that isn't on UTC.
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

    /// <summary>Whether a clock time is a possible result of <paramref name="date"/>.</summary>
    internal static bool HoldsClockTime(MongoExpression date)
        => MongoDatePartExpression.IsClockTime(date)
           || date switch
           {
               MongoConditionalExpression conditional => HoldsClockTime(conditional.IfTrue) || HoldsClockTime(conditional.IfFalse),
               MongoCoalesceExpression coalesce => HoldsClockTime(coalesce.Left) || HoldsClockTime(coalesce.Right),
               MongoDateAddExpression moved => HoldsClockTime(moved.StartDate),
               MongoDatePartExpression { Part: MongoDatePart.Date } day => HoldsClockTime(day.Operand),
               _ => false
           };

    /// <summary>
    /// What a conditional or coalesce of <paramref name="left"/> and <paramref name="right"/> is. Not a clock time if one is a value, which is an instant until it is compared.
    /// </summary>
    /// <remarks>Each side is asked once: with more, the time doubles for each further <c>?:</c> in a chain.</remarks>
    internal static MongoComputedTime Combine(MongoExpression left, MongoExpression right)
    {
        var leftTime = MongoDatePartExpression.ComputedTimeOf(left);
        var rightTime = MongoDatePartExpression.ComputedTimeOf(right);

        // The renderer refuses it where only one of the values is a constructed date (MongoConstructedDateExpression.IsMisreadBy).
        if (leftTime == MongoComputedTime.ConstructedDate || rightTime == MongoComputedTime.ConstructedDate)
            return MongoComputedTime.ConstructedDate;

        if (!MongoDatePartExpression.IsClockTime(leftTime) && !MongoDatePartExpression.IsClockTime(rightTime) || !IsReadAlike(left) || !IsReadAlike(right))
            return MongoComputedTime.None;

        return (leftTime == MongoComputedTime.ClockTime || IsNull(left)) && (rightTime == MongoComputedTime.ClockTime || IsNull(right))
            ? MongoComputedTime.ClockTime
            : MongoComputedTime.ClockTimeOrStoredDate;
    }

    private static bool IsNull(MongoExpression date)
        => date is MongoConstantExpression { Value: null } or MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath };

    // Whether every result is a clock time, a stored date, or null.
    private static bool IsReadAlike(MongoExpression date)
        => date switch
        {
            _ when IsNull(date) => true,
            MongoConditionalExpression conditional => IsReadAlike(conditional.IfTrue) && IsReadAlike(conditional.IfFalse),
            MongoCoalesceExpression coalesce => IsReadAlike(coalesce.Left) && IsReadAlike(coalesce.Right),
            MongoDateAddExpression moved => IsReadAlike(moved.StartDate),
            MongoDatePartExpression { Part: MongoDatePart.Date } day => IsReadAlike(day.Operand),
            MongoConstantExpression or MongoParameterExpression or MongoClockExpression or MongoTimeZoneExpression => false,
            _ => AsClockTime(date) is not null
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
            MongoCurrentElementExpression { Element.ComputedTime: MongoComputedTime.Unknown } => true,
            MongoArrayReduceExpression { Element.ComputedTime: MongoComputedTime.Unknown } => true,
            _ => false
        };

    /// <summary>Whether <paramref name="value"/> is a date, or a list that holds one.</summary>
    internal static bool IsDates(object? value)
        => value is DateTime or BsonDateTime
           || value is IEnumerable list and not (string or BsonDocument) && list.Cast<object?>().Any(IsDates);

    /// <summary>Whether a value of <paramref name="type"/> can be a date or a list of dates. <c>object</c> says that the type isn't known.</summary>
    internal static bool MayBeDates(Type type)
        => type == typeof(object)
           || (type != typeof(string) && type.TryGetEnumerableElementType() is { } element ? element : type).UnwrapNullableType() == typeof(DateTime);

    private static bool IsSentAsDate(IProperty? property)
        => property is null
           || property.ClrType.UnwrapNullableType() == typeof(DateTime)
           && StoredSerialization.HasDefaultKeySerialization(property)
           && !NativeDateTimeKindReadBack.IsKindSensitive(property);
}
