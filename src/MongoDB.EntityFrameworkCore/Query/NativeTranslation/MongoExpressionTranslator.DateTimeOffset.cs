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
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using Microsoft.EntityFrameworkCore;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Two <see cref="DateTimeOffset"/> values are equal, and ordered, by their instants. A stored one is <c>{ DateTime, Ticks, Offset }</c>: the
/// instant to the millisecond, the ticks of the local time, and the offset in minutes, so the whole documents compare differently. The exact
/// instant is <c>Ticks - Offset * TicksPerMinute</c>. BSON orders these documents by <c>DateTime</c> first, so a range over the whole field
/// narrows the rows, and can use an index on it, before the exact test.
/// </summary>
internal sealed partial class MongoExpressionTranslator
{
    // The exact test needs $expr, which $elemMatch can't hold, so a quantifier over elements takes the aggregation form.
    private bool _comparesStoredInstant;

    // Passes over (returns false) unless a side is a stored DateTimeOffset and the other is one too, or a value known before the query runs.
    private bool TryTranslateDateTimeOffsetComparison(
        Expression left, Expression right, ExpressionType nodeType, out MongoBinaryExpression? result)
    {
        result = null;
        if (left.Type.UnwrapNullableType() != typeof(DateTimeOffset)
            || right.Type.UnwrapNullableType() != typeof(DateTimeOffset)
            || MapComparisonOperator(nodeType) is not { } comparison)
        {
            return false;
        }

        left = UnwrapNullableRelabel(left);
        right = UnwrapNullableRelabel(right);
        var leftField = TryResolveStoredDateTimeOffset(left);
        var rightField = TryResolveStoredDateTimeOffset(right);

        if (leftField != null && rightField != null)
        {
            var exact = new MongoBinaryExpression(comparison, Instant(leftField), Instant(rightField));
            _comparesStoredInstant = true;
            result = exact;
            return true;
        }

        var field = leftField ?? rightField;
        var other = leftField != null ? right : left;
        // A null literal tests for presence, which the general arms do.
        if (field == null || other is ConstantExpression { Value: null } || !RuntimeClock.IsClosed(other))
            return false;

        if (leftField == null)
            comparison = MapComparisonOperator(Mirror(nodeType))!.Value;

        _comparesStoredInstant = true;

        var exactValue = new MongoBinaryExpression(comparison, Instant(field), DateTimeOffsetBound(other, DateTimeOffsetBoundKind.Instant));
        result = comparison == MongoBinaryOperator.NotEqual
            ? exactValue
            : And(
                And(
                    new MongoBinaryExpression(
                        MongoBinaryOperator.GreaterThanOrEqual, field, DateTimeOffsetBound(other, LowerBound(comparison))),
                    new MongoBinaryExpression(
                        MongoBinaryOperator.LessThanOrEqual, field, DateTimeOffsetBound(other, UpperBound(comparison)))),
                exactValue);
        return true;
    }

    // `x.Sent.DateTime`, `.Date` and `.TimeOfDay` of a stored DateTimeOffset are its clock time, which the stored Ticks hold exactly, so they compare
    // as ticks: no time zone applies to the value beside them, and nothing is lost below a millisecond. A DateTime's TimeOfDay compares as ticks too.
    // Passes over unless a side is one of these and the other is one too, or a value known before the query runs.
    private bool TryTranslateClockTimeComparison(
        Expression left, Expression right, ExpressionType nodeType, out MongoBinaryExpression? result)
    {
        result = null;
        left = UnwrapNullableRelabel(left);
        right = UnwrapNullableRelabel(right);
        var type = left.Type.UnwrapNullableType();
        if ((type != typeof(DateTime) && type != typeof(TimeSpan))
            || MapComparisonOperator(nodeType) is not { } comparison)
        {
            return false;
        }

        var leftTicks = TryTranslateClockTicks(left);
        var rightTicks = TryTranslateClockTicks(right);
        if (leftTicks == null && rightTicks == null)
            return false;

        if (leftTicks == null)
        {
            comparison = MapComparisonOperator(Mirror(nodeType))!.Value;
            (leftTicks, rightTicks, right) = (rightTicks, null, left);
        }

        if (rightTicks == null)
        {
            // A null literal tests for presence, which the general arms do.
            if (right is ConstantExpression { Value: null } || !RuntimeClock.IsClosed(right))
                return false;

            rightTicks = DateTimeOffsetBound(right, DateTimeOffsetBoundKind.ClockTicks);
        }

        _comparesStoredInstant = true;
        result = new MongoBinaryExpression(comparison, leftTicks!, rightTicks);
        return true;
    }

    /// <summary>The clock time that <paramref name="node"/> reads from a stored value, in ticks; or <see langword="null"/> if it is not one.</summary>
    internal MongoExpression? TryTranslateClockTicks(Expression node)
    {
        if (node is not MemberExpression { Expression: { } receiver, Member.Name: var member }
            || member is not (nameof(DateTimeOffset.DateTime) or nameof(DateTimeOffset.Date) or nameof(DateTimeOffset.TimeOfDay)))
        {
            return null;
        }

        var receiverType = receiver.Type.UnwrapNullableType();
        if (receiverType == typeof(DateTimeOffset))
        {
            if (TryResolveStoredDateTimeOffset(receiver) is not { } field)
                return null;

            var ticks = StoredElement(field, "Ticks", typeof(long));
            if (member == nameof(DateTimeOffset.DateTime))
                return ticks;

            var sinceMidnight = new MongoBinaryExpression(
                MongoBinaryOperator.Modulo, ticks, new MongoConstantExpression(TimeSpan.TicksPerDay, forSerialization: null));
            return member == nameof(DateTimeOffset.TimeOfDay)
                ? sinceMidnight
                : new MongoBinaryExpression(MongoBinaryOperator.Subtract, ticks, sinceMidnight);
        }

        // A Local-kind value reads back as local time, which the server does not have (EF-459).
        return receiverType == typeof(DateTime)
               && member == nameof(DateTime.TimeOfDay)
               && TryResolveInnerField(receiver, out var dateTime)
               && dateTime.Property.GetDateTimeKind() != DateTimeKind.Local
               && AllFieldsDefaultSerialized(dateTime)
            ? new MongoBinaryExpression(
                MongoBinaryOperator.Multiply,
                new MongoDatePartExpression(dateTime, MongoDatePart.TimeOfDay),
                new MongoConstantExpression(TimeSpan.TicksPerMillisecond, forSerialization: null))
            : null;
    }

    // `list.Contains(x.Sent)`: the $in of the instants, narrowed by the range that the list spans.
    private bool TryTranslateDateTimeOffsetContains(Expression collection, Expression item, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        if (RuntimeClock.IsClosed(collection) && TryTranslateClockTicks(UnwrapNullableRelabel(item)) is { } clockTicks)
        {
            _comparesStoredInstant = true;
            result = new MongoComputedInExpression(
                clockTicks,
                DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ClockTicksList, rawElementType: typeof(long?)),
                negated: false);
            return true;
        }

        if (item.Type.UnwrapNullableType() != typeof(DateTimeOffset)
            || TryResolveStoredDateTimeOffset(UnwrapNullableRelabel(item)) is not { } field
            || !RuntimeClock.IsClosed(collection))
        {
            return false;
        }

        _comparesStoredInstant = true;
        result = And(
            And(
                new MongoBinaryExpression(
                    MongoBinaryOperator.GreaterThanOrEqual, field, DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ListLower)),
                new MongoBinaryExpression(
                    MongoBinaryOperator.LessThanOrEqual, field, DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ListUpper))),
            new MongoComputedInExpression(
                Instant(field),
                DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ListInstants, rawElementType: typeof(long?)),
                negated: false));
        return true;
    }

    private MongoFieldExpression? TryResolveStoredDateTimeOffset(Expression node)
        => TryResolveMember(node, out var property, out var path, out var isOuter)
           && !isOuter
           && property.ClrType.UnwrapNullableType() == typeof(DateTimeOffset)
           && StoredSerialization.HasDefaultKeySerialization(property)
            ? ValueScopeField(property, path!, node)
            : null;

    private static MongoBinaryExpression And(MongoExpression left, MongoExpression right)
        => new(MongoBinaryOperator.AndAlso, left, right);

    private static MongoElementRefExpression StoredElement(MongoFieldExpression field, string name, Type type)
    {
        var nullable = field.NullSafe || field.Property.IsNullable;
        return new MongoElementRefExpression(
            field.ElementName + "." + name, nullable ? typeof(Nullable<>).MakeGenericType(type) : type, nullSafe: field.NullSafe);
    }

    private static MongoBinaryExpression Instant(MongoFieldExpression field)
        => new(
            MongoBinaryOperator.Subtract,
            StoredElement(field, "Ticks", typeof(long)),
            new MongoBinaryExpression(
                MongoBinaryOperator.Multiply,
                StoredElement(field, "Offset", typeof(int)),
                new MongoConstantExpression(TimeSpan.TicksPerMinute, forSerialization: null)));

    /// <summary>
    /// Whether <paramref name="node"/> compares a stored <see cref="DateTimeOffset"/>'s instant, or looks it up in a list. Its answer is true
    /// or false, so a <c>$not</c> is its complement.
    /// </summary>
    internal static bool ComparesStoredInstant(MongoExpression node)
        => node is MongoBinaryExpression { IsComparison: true, Left: var left } && IsStoredInstant(left)
           || node is MongoComputedInExpression { Needle: var needle } && IsStoredInstant(needle);

    /// <summary>Whether <paramref name="node"/> is one end of the range over a stored <see cref="DateTimeOffset"/> document.</summary>
    internal static bool IsStoredInstantRange(MongoExpression node)
        => node is MongoBinaryExpression
        {
            IsComparison: true,
            Left: MongoFieldExpression field,
            Right: MongoParameterExpression { RuntimeEvaluator: not null }
        }
           && field.Property.ClrType.UnwrapNullableType() == typeof(DateTimeOffset);

    // The instant, or a clock time in ticks, as built here: from the stored Ticks, or a DateTime's time of day.
    private static bool IsStoredInstant(MongoExpression node)
        => node switch
        {
            MongoElementRefExpression { Path: var path } => path.EndsWith(".Ticks", StringComparison.Ordinal),
            MongoBinaryExpression { Operator: MongoBinaryOperator.Subtract or MongoBinaryOperator.Modulo, Left: var left } => IsStoredInstant(left),
            MongoBinaryExpression
            {
                Operator: MongoBinaryOperator.Multiply,
                Left: MongoDatePartExpression { Part: MongoDatePart.TimeOfDay },
                Right: MongoConstantExpression { Value: TimeSpan.TicksPerMillisecond }
            } => true,
            _ => false
        };

    private enum DateTimeOffsetBoundKind
    {
        Instant,
        Minimum,
        Maximum,
        Lowest,
        Highest,
        ListInstants,
        ListLower,
        ListUpper,
        ClockTicks,
        ClockTicksList
    }

    private static DateTimeOffsetBoundKind LowerBound(MongoBinaryOperator comparison)
        => comparison is MongoBinaryOperator.LessThan or MongoBinaryOperator.LessThanOrEqual
            ? DateTimeOffsetBoundKind.Minimum
            : DateTimeOffsetBoundKind.Lowest;

    private static DateTimeOffsetBoundKind UpperBound(MongoBinaryOperator comparison)
        => comparison is MongoBinaryOperator.GreaterThan or MongoBinaryOperator.GreaterThanOrEqual
            ? DateTimeOffsetBoundKind.Maximum
            : DateTimeOffsetBoundKind.Highest;

    private static readonly MethodInfo BoundValueMethod =
        typeof(MongoExpressionTranslator).GetMethod(nameof(BoundValue), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static MongoParameterExpression DateTimeOffsetBound(
        Expression value, DateTimeOffsetBoundKind kind, Type? rawElementType = null)
    {
        var bound = Expression.Call(BoundValueMethod, Expression.Convert(value, typeof(object)), Expression.Constant(kind));
        // Ticks are null only for a null value, which the renderer guards an ordering against.
        var valueType = kind is DateTimeOffsetBoundKind.Instant or DateTimeOffsetBoundKind.ClockTicks
            ? value.Type.IsValueType && Nullable.GetUnderlyingType(value.Type) is null ? typeof(long) : typeof(long?)
            : null;
        return new MongoParameterExpression(
            NativeQueryParameter.CreateSyntheticName("runtime", Interlocked.Increment(ref _runtimeParameterSeed)),
            forSerialization: null, rawElementType: rawElementType, valueType: valueType,
            runtimeEvaluator: RuntimeClock.CompileEvaluator(bound));
    }

    // Computed for each execution from the value, or the list of values, that is compared with the field. A null value is in the range of null
    // and missing fields for equality, and in no range for an ordering.
    private static object BoundValue(object? value, DateTimeOffsetBoundKind kind)
    {
        switch (kind)
        {
            case DateTimeOffsetBoundKind.ClockTicks:
                return (object?)ClockTicksOf(value) ?? BsonNull.Value;

            case DateTimeOffsetBoundKind.ClockTicksList:
                var clockTimes = new List<long?>();
                foreach (var element in (IEnumerable?)value ?? Array.Empty<object>())
                    clockTimes.Add(ClockTicksOf(element));
                return clockTimes;

            case DateTimeOffsetBoundKind.Instant:
                return value is DateTimeOffset instant ? new BsonInt64(instant.UtcTicks) : BsonNull.Value;

            case DateTimeOffsetBoundKind.Lowest:
                return value is DateTimeOffset lowest ? Range(lowest, upper: false) : NoMatch(value);

            case DateTimeOffsetBoundKind.Highest:
                return value is DateTimeOffset highest ? Range(highest, upper: true) : NoMatch(value);

            case DateTimeOffsetBoundKind.Minimum:
                return value is null ? BsonMaxKey.Value : Range(DateTimeOffset.MinValue, upper: false);

            case DateTimeOffsetBoundKind.Maximum:
                return value is null ? BsonMaxKey.Value : Range(DateTimeOffset.MaxValue, upper: true);

            default:
                var values = new List<DateTimeOffset>();
                var hasNull = false;
                foreach (var element in (IEnumerable?)value ?? Array.Empty<object>())
                {
                    if (element is DateTimeOffset item)
                        values.Add(item);
                    else
                        hasNull = true;
                }

                if (kind == DateTimeOffsetBoundKind.ListInstants)
                {
                    var instants = values.ConvertAll(v => (long?)v.UtcTicks);
                    if (hasNull)
                        instants.Add(null);
                    return instants;
                }

                var lower = kind == DateTimeOffsetBoundKind.ListLower;
                if (hasNull)
                    return lower ? BsonMinKey.Value : BsonMaxKey.Value;
                if (values.Count == 0)
                    return BsonMaxKey.Value;

                var extreme = values[0];
                foreach (var candidate in values)
                {
                    if (lower ? candidate < extreme : candidate > extreme)
                        extreme = candidate;
                }

                return Range(extreme, upper: !lower);
        }

        static long? ClockTicksOf(object? compared)
            => compared switch
            {
                DateTime dateTime => dateTime.Ticks,
                TimeSpan timeSpan => timeSpan.Ticks,
                _ => null
            };

        static BsonValue NoMatch(object? compared)
            => compared is null ? BsonNull.Value : BsonMaxKey.Value;

        // The documents whose DateTime is this millisecond sort between these two.
        static BsonValue Range(DateTimeOffset at, bool upper)
        {
            var bound = new BsonDocument("DateTime", new BsonDateTime(at.UtcDateTime));
            if (upper)
                bound.Add("Ticks", BsonMaxKey.Value);
            return bound;
        }
    }
}
