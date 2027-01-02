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
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Serializers;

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

        if (leftField is { } leftStored && rightField is { } rightStored)
        {
            var exact = new MongoBinaryExpression(comparison, Instant(leftStored), Instant(rightStored));
            _comparesStoredInstant = true;
            result = exact;
            return true;
        }

        var leftItem = leftField == null ? TryTranslateItemInstant(left) : null;
        var rightItem = rightField == null ? TryTranslateItemInstant(right) : null;
        if (leftItem != null || rightItem != null)
            return TryTranslateItemInstantComparison(left, right, comparison, nodeType, leftField, leftItem, rightField, rightItem, out result);

        var other = leftField != null ? right : left;
        // A null literal tests for presence, which the general arms do.
        if ((leftField ?? rightField) is not { } field || other is ConstantExpression { Value: null } || !RuntimeClock.IsClosed(other))
            return false;

        if (leftField == null)
            comparison = MapComparisonOperator(Mirror(nodeType))!.Value;

        _comparesStoredInstant = true;
        result = CompareInstant(field, comparison, other);
        return true;
    }

    /// <summary>
    /// Whether the <see cref="DateTimeOffset"/> stored in <paramref name="field"/> is the same instant as <paramref name="value"/>, or
    /// <see langword="null"/> if it is stored in another way, or the value is a null literal or not known before the query runs.
    /// </summary>
    internal static MongoBinaryExpression? EqualsStoredInstant(MongoFieldExpression field, Expression value)
        => field.Property.ClrType.UnwrapNullableType() == typeof(DateTimeOffset)
           && StoredSerialization.HasDefaultKeySerialization(field.Property)
           && UnwrapNullableRelabel(value) is not ConstantExpression { Value: null } and var other
           && RuntimeClock.IsClosed(other)
            ? CompareInstant(StoredOffset.Of(field), MongoBinaryOperator.Equal, other)
            : null;

    private static MongoBinaryExpression CompareInstant(StoredOffset field, MongoBinaryOperator comparison, Expression other)
        => CompareInstant(field, Instant(field), comparison, kind => DateTimeOffsetBound(other, kind));

    // `read` gives the value for each execution: a DateTimeOffset, null, or BsonMaxKey, which equals nothing. A value that is stored in another form
    // than the document has no instant, and must not equal null for that.
    private static MongoBinaryExpression CompareInstant(
        StoredOffset field, MongoBinaryOperator comparison, Func<IReadOnlyDictionary<string, object?>, object?> read)
        => CompareInstant(field, InstantOrStored(field), comparison, kind => DateTimeOffsetBound(
            values => BoundValue(read(values), kind), kind, valueType: kind == DateTimeOffsetBoundKind.Instant ? typeof(long?) : null));

    private static MongoBinaryExpression CompareInstant(
        StoredOffset field, MongoExpression instant, MongoBinaryOperator comparison, Func<DateTimeOffsetBoundKind, MongoParameterExpression> bound)
    {
        var exactValue = new MongoBinaryExpression(comparison, instant, bound(DateTimeOffsetBoundKind.Instant));
        // The owner's value read beside an element has no range: a range is a query-dialect test of the document it is in.
        return comparison == MongoBinaryOperator.NotEqual || field.Range is not { } stored
            ? exactValue
            : And(InstantRange(stored, bound(LowerBound(comparison)), bound(UpperBound(comparison))), exactValue);
    }

    // At least one side is an element or item of an array, or a value computed from stored ones.
    private bool TryTranslateItemInstantComparison(
        Expression left, Expression right, MongoBinaryOperator comparison, ExpressionType nodeType, StoredOffset? leftField, MongoInstantExpression? leftItem,
        StoredOffset? rightField, MongoInstantExpression? rightItem, out MongoBinaryExpression? result)
    {
        result = null;
        var leftInstant = leftItem ?? (leftField == null ? null : InstantKey(leftField));
        var rightInstant = rightItem ?? (rightField == null ? null : InstantKey(rightField));
        if (leftInstant != null && rightInstant != null)
        {
            _comparesStoredInstant = true;
            result = new MongoBinaryExpression(comparison, AsKey(leftInstant), AsKey(rightInstant));
            return true;
        }

        var other = leftInstant != null ? right : left;
        // A null literal tests for presence, which the general arms do.
        if (other is ConstantExpression { Value: null } || !RuntimeClock.IsClosed(other))
            return false;

        if (leftInstant == null)
            comparison = MapComparisonOperator(Mirror(nodeType))!.Value;

        _comparesStoredInstant = true;
        var instant = (leftInstant ?? rightInstant)!;
        var exact = new MongoBinaryExpression(comparison, instant, DateTimeOffsetBound(other, DateTimeOffsetBoundKind.Instant));
        result = comparison == MongoBinaryOperator.NotEqual || instant is not MongoInstantExpression { Operand: MongoCurrentElementExpression element }
            ? exact
            : And(
                InstantRange(
                    element, DateTimeOffsetBound(other, LowerBound(comparison)), DateTimeOffsetBound(other, UpperBound(comparison))),
                exact);
        return true;
    }

    /// <summary>
    /// The instant of a <see cref="DateTimeOffset"/> that <paramref name="node"/> reads from an array, or computes in the form that it is stored
    /// in (<c>x.Sent ?? x.Received</c>), or <see langword="null"/> if it isn't one.
    /// </summary>
    private MongoInstantExpression? TryTranslateItemInstant(Expression node)
    {
        if (node.Type.UnwrapNullableType() != typeof(DateTimeOffset) || RuntimeClock.IsClosed(node))
            return null;

        // An entry of a dictionary is a field to the query dialect only, so it is read by its path.
        var value = TryResolveDictionaryEntry(Unwrap(node), out var entry)
            ? new MongoElementRefExpression(entry.Path, typeof(DateTimeOffset?))
            : TranslateArrayValue(node) ?? TranslateReferencedElementReduction(node) ?? TranslateOperand(node);
        return value is not null
               && IsStoredDateTimeOffsetValue(value)
               && MongoAggregationExpressionRenderer.CanRender(value)
            ? new MongoInstantExpression(value)
            : null;
    }

    // Whether the value is a stored document in the default form on the server. A date computed from one, such as `x.Sent.AddDays(1)`, isn't.
    internal static bool IsStoredDateTimeOffsetValue(MongoExpression value)
        => value switch
        {
            MongoCoalesceExpression coalesce => IsStoredDateTimeOffsetValue(coalesce.Left) && IsStoredDateTimeOffsetValue(coalesce.Right),
            MongoConditionalExpression conditional
                => IsStoredDateTimeOffsetValue(conditional.IfTrue) && IsStoredDateTimeOffsetValue(conditional.IfFalse),
            MongoConstantExpression or MongoParameterExpression => true,
            MongoFieldExpression { Property: { } property } => IsStoredDateTimeOffset(property),
            MongoOuterFieldExpression { Property: { } property } => IsStoredDateTimeOffset(property),
            // The member of the first or last element by a key.
            MongoMappedArrayReduceExpression { IsElementSelection: true, ResultExpression: { } member } => IsStoredDateTimeOffsetValue(member),
            // A value of an earlier stage.
            MongoElementRefExpression { ValueProperty: var property }
                => value.Type.UnwrapNullableType() == typeof(DateTimeOffset) && (property is null || IsStoredDateTimeOffset(property)),
            _ => StoredElement(value) is { } element && IsStoredDateTimeOffset(element)
        };

    internal static bool IsStoredDateTimeOffset(IProperty property)
        => property.ClrType.UnwrapNullableType() == typeof(DateTimeOffset) && StoredSerialization.HasDefaultKeySerialization(property);

    internal static bool IsStoredDateTimeOffset(MongoArrayElementInfo element)
        => element is { StructuralType: null, IsDefaultSerialized: true } && element.ClrType.UnwrapNullableType() == typeof(DateTimeOffset);

    // `x.Times.Contains(value)`. The array is mapped to its instants, unless it is a stored one and the value is known before the query runs: then a
    // range over the elements goes first. Null, to decline, for a value that is neither known nor stored.
    private MongoExpression? TranslateDateTimeOffsetArrayContains(MongoArrayExpression array, Expression item)
    {
        var element = new MongoCurrentElementExpression(array.Element);
        if (RuntimeClock.IsClosed(item))
        {
            return NarrowByInstantRange(
                array,
                And(
                    InstantRange(
                        element, DateTimeOffsetBound(item, DateTimeOffsetBoundKind.Lowest),
                        DateTimeOffsetBound(item, DateTimeOffsetBoundKind.Highest)),
                    new MongoBinaryExpression(
                        MongoBinaryOperator.Equal, new MongoInstantExpression(element),
                        DateTimeOffsetBound(item, DateTimeOffsetBoundKind.Instant))));
        }

        var instant = TryResolveStoredDateTimeOffset(item) is { } field ? InstantKey(field) : TryTranslateItemInstant(item);
        if (instant == null)
            return null;

        _comparesStoredInstant = true;
        return MongoArrayAnyExpression.Contains(ToInstants(array, isKey: true), AsKey(instant));
    }

    /// <summary>
    /// <c>array.Any(predicate)</c>. Each range of instants in the conjunction of <paramref name="predicate"/> is also tested on its own, in an
    /// <c>$elemMatch</c>, which can use an index: the exact test of an instant can't.
    /// </summary>
    private MongoExpression NarrowByInstantRange(MongoArrayExpression array, MongoExpression predicate)
    {
        MongoExpression result = MongoArrayAnyExpression.Any(array, predicate);
        if (predicate.AnyNode(n => n is MongoInstantExpression))
            _comparesStoredInstant = true;

        if (array is not { Operation: MongoArrayOperation.Path, IsOuter: false })
            return result;

        foreach (var range in InstantRanges(predicate))
            result = And(MongoArrayAnyExpression.Any(array, range), result);

        return result;

        static IEnumerable<MongoExpression> InstantRanges(MongoExpression node)
            => node is not MongoBinaryExpression { Operator: MongoBinaryOperator.AndAlso } and ? []
                : and is { Left: MongoIndexHintExpression, Right: MongoIndexHintExpression } ? [and]
                : [.. InstantRanges(and.Left), .. InstantRanges(and.Right)];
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

    // A date that an earlier stage constructed from its parts (`g.Key >= from`) is a clock time. .NET compares two dates without looking at their kinds,
    // so a value is sent as the clock time that it shows, where it would otherwise be converted from local time. Passes over unless a side is such a
    // date; the result is then final, and null if the other side is neither one too nor a value known before the query runs.
    private bool TryTranslateConstructedDateComparison(
        Expression left, Expression right, ExpressionType nodeType, out MongoBinaryExpression? result)
    {
        result = null;
        left = UnwrapNullableRelabel(left);
        right = UnwrapNullableRelabel(right);
        if (left.Type.UnwrapNullableType() != typeof(DateTime)
            || right.Type.UnwrapNullableType() != typeof(DateTime)
            || MapComparisonOperator(nodeType) is not { } comparison)
        {
            return false;
        }

        var leftDate = TryTranslateConstructedDate(left);
        var rightDate = TryTranslateConstructedDate(right);
        if (leftDate == null && rightDate == null)
            return false;

        if (leftDate == null)
        {
            comparison = MapComparisonOperator(Mirror(nodeType))!.Value;
            (leftDate, rightDate, right) = (rightDate, null, left);
        }

        if (rightDate == null)
        {
            // A null literal tests for presence, which the general arms do.
            if (right is ConstantExpression { Value: null })
                return false;

            if (!RuntimeClock.IsClosed(right))
                return true;

            rightDate = DateTimeOffsetBound(right, DateTimeOffsetBoundKind.ClockTime);
        }

        result = new MongoBinaryExpression(comparison, leftDate!, rightDate);
        return true;
    }

    // Beside a clock time (`x.At.DateTime`), every value known before the query runs is sent as the clock time that it shows, not as an instant. Both sides or neither.
    private static void CompareAsClockTimes(Expression left, ref MongoExpression leftOperand, Expression right, ref MongoExpression rightOperand)
    {
        if ((MongoClockTimes.HoldsClockTime(leftOperand) || MongoClockTimes.HoldsClockTime(rightOperand))
            && AsClockTime(left, leftOperand) is { } leftTime
            && AsClockTime(right, rightOperand) is { } rightTime)
        {
            (leftOperand, rightOperand) = (leftTime, rightTime);
        }
    }

    private static MongoExpression? AsClockTime(Expression value, MongoExpression translated)
        => translated is not MongoConstantExpression { Value: null }
           && value.Type.UnwrapNullableType() == typeof(DateTime)
           && RuntimeClock.IsClosed(value)
            ? DateTimeOffsetBound(value, DateTimeOffsetBoundKind.ClockTime)
            : MongoClockTimes.AsClockTime(translated);

    // A MongoComputedTime.ConstructedDate of an earlier stage, or one computed from it: `g.Key.AddMonths(1)`, `g.Key.Date`.
    private MongoExpression? TryTranslateConstructedDate(Expression node)
    {
        if (TryResolveFlattenedAlias(node, out var element))
            return MongoDatePartExpression.IsConstructedDate(element) ? element : null;

        var receiver = node switch
        {
            MethodCallExpression { Object: { } moved } => moved,
            MemberExpression { Member.Name: nameof(DateTime.Date), Expression: { } date } => date,
            _ => null
        };

        return receiver?.Type.UnwrapNullableType() == typeof(DateTime)
               && TryTranslateConstructedDate(receiver) is not null
               && TranslateOperand(node) is { } computed
               && MongoDatePartExpression.IsConstructedDate(computed)
            ? computed
            : null;
    }

    private MongoExpression? TryResolveComputedTimeOfDay(Expression node)
    {
        if (node is MongoGroupValueExpression groupValue)
        {
            return MongoDatePartExpression.IsTimeOfDay(groupValue.Value) ? groupValue.Value : null;
        }

        if (ProjectedAliasScope is { } projectedScope)
        {
            return !projectedScope.IsSetOperation
                   && projectedScope.TryGetProjection(node, out var projection)
                   && !projection.ThrowsOnNull
                   && MongoDatePartExpression.IsTimeOfDay(projection.Expression)
                ? new MongoElementRefExpression(projection.Alias, node.Type, computedTime: MongoComputedTime.TimeOfDay)
                : null;
        }

        return DistinctAliasScope is not null && TryResolveFlattenedAlias(node, out var distinctValue)
               && MongoDatePartExpression.IsTimeOfDay(distinctValue)
            ? distinctValue
            : null;
    }

    /// <summary>The clock time that <paramref name="node"/> reads from a stored value, in ticks; or <see langword="null"/> if it is not one.</summary>
    internal MongoExpression? TryTranslateClockTicks(Expression node)
    {
        // A TimeOfDay computed by an earlier stage: a key of a group, or a value of a Distinct or a grouped Select.
        if (TryResolveComputedTimeOfDay(node) is { } computed)
        {
            return computed;
        }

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
            {
                // A missing element is not null to $in or $eq; a subtraction over it is.
                return IsNullable(ticks.Type)
                    ? new MongoBinaryExpression(
                        MongoBinaryOperator.Subtract, ticks, new MongoConstantExpression(0L, forSerialization: null))
                    : ticks;
            }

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
            ? new MongoDatePartExpression(
                MayBeAbsent(dateTime.Property, dateTime.ElementName, dateTime.NullSafe)
                    ? new MongoElementRefExpression(dateTime.ElementName, typeof(DateTime?), nullSafe: dateTime.NullSafe)
                    : dateTime,
                MongoDatePart.TimeOfDay)
            : null;
    }

    // `list.Contains(x.Sent)`: the $in of the instants, narrowed by the range that the list spans.
    private bool TryTranslateDateTimeOffsetContains(Expression collection, Expression item, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        if (RuntimeClock.IsClosed(collection) && TryTranslateConstructedDate(UnwrapNullableRelabel(item)) is { } constructedDate)
        {
            result = new MongoComputedInExpression(
                constructedDate,
                DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ClockTimeList, rawElementType: typeof(DateTime?)),
                negated: false);
            return true;
        }

        if (RuntimeClock.IsClosed(collection) && TryTranslateClockTicks(UnwrapNullableRelabel(item)) is { } clockTicks)
        {
            _comparesStoredInstant = true;
            result = new MongoComputedInExpression(
                clockTicks,
                DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ClockTicksList, rawElementType: typeof(long?)),
                negated: false);
            return true;
        }

        if (item.Type.UnwrapNullableType() == typeof(DateTime)
            && RuntimeClock.IsClosed(collection)
            && TranslateOperand(UnwrapNullableRelabel(item)) is { } needle
            && AllFieldsDefaultSerialized(needle)
            && MongoClockTimes.HoldsClockTime(needle)
            && MongoClockTimes.AsClockTime(needle) is { } clockTime)
        {
            result = new MongoComputedInExpression(
                clockTime,
                DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ClockTimeList, rawElementType: typeof(DateTime?)),
                negated: false);
            return true;
        }

        if (item.Type.UnwrapNullableType() != typeof(DateTimeOffset) || !RuntimeClock.IsClosed(collection))
            return false;

        if (TryResolveStoredDateTimeOffset(UnwrapNullableRelabel(item)) is not { } field)
        {
            if (TryTranslateItemInstant(UnwrapNullableRelabel(item)) is not { } itemInstant)
                return false;

            _comparesStoredInstant = true;
            var listedInstant = new MongoComputedInExpression(
                itemInstant,
                DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ListInstants, rawElementType: typeof(long?)),
                negated: false);
            result = itemInstant.Operand is not MongoCurrentElementExpression element
                ? listedInstant
                : And(
                    InstantRange(
                        element, DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ListLower),
                        DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ListUpper)),
                    listedInstant);
            return true;
        }

        _comparesStoredInstant = true;
        var listed = new MongoComputedInExpression(
            Instant(field),
            DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ListInstants, rawElementType: typeof(long?)),
            negated: false);
        result = field.Range is not { } stored
            ? listed
            : And(
                InstantRange(
                    stored, DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ListLower),
                    DateTimeOffsetBound(collection, DateTimeOffsetBoundKind.ListUpper)),
                listed);
        return true;
    }

    /// <summary>A stored <see cref="DateTimeOffset"/>: a field of the row or element in scope, or of the owner beside an element.</summary>
    private sealed record StoredOffset(IProperty Property, string Path, bool NullSafe, MongoFieldExpression? Range)
    {
        public bool IsOuter => Range is null;

        public static StoredOffset Of(MongoFieldExpression field)
            => new(field.Property, field.ElementName, field.NullSafe, field);
    }

    private StoredOffset? TryResolveStoredDateTimeOffset(Expression node)
    {
        if (!TryResolveMember(node, out var property, out var path, out var isOuter)
            || property.ClrType.UnwrapNullableType() != typeof(DateTimeOffset)
            || !StoredSerialization.HasDefaultKeySerialization(property))
        {
            return null;
        }

        if (isOuter)
            return new StoredOffset(property, path!, OuterField(property, path!, node).NullSafe, Range: null);

        var field = ValueScopeField(property, path!, node);
        return StoredOffset.Of(field);
    }

    // A dotted path runs through a reference that may be missing, and then so is the value, whatever its type.
    private static bool MayBeAbsent(IProperty property, string path, bool nullSafe)
        => nullSafe || property.IsNullable || path.Contains('.');

    private static bool IsNullable(Type type)
        => Nullable.GetUnderlyingType(type) != null;

    private static MongoBinaryExpression And(MongoExpression left, MongoExpression right)
        => new(MongoBinaryOperator.AndAlso, left, right);

    // The range over the stored documents. The caller puts the exact test of the instant beside it.
    private static MongoBinaryExpression InstantRange(MongoExpression stored, MongoParameterExpression lower, MongoParameterExpression upper)
        => And(
            new MongoIndexHintExpression(new MongoBinaryExpression(MongoBinaryOperator.GreaterThanOrEqual, stored, lower)),
            new MongoIndexHintExpression(new MongoBinaryExpression(MongoBinaryOperator.LessThanOrEqual, stored, upper)));

    private static MongoExpression StoredElement(StoredOffset stored, string name, Type type)
    {
        var elementType = MayBeAbsent(stored.Property, stored.Path, stored.NullSafe) ? typeof(Nullable<>).MakeGenericType(type) : type;
        return stored.IsOuter
            ? new MongoOuterFieldExpression(stored.Property, stored.Path + "." + name, stored.NullSafe, elementType)
            : new MongoElementRefExpression(stored.Path + "." + name, elementType, nullSafe: stored.NullSafe);
    }

    // A stored value as it is compared with an item of an array, where either can be in an older form (MongoInstantExpression).
    private static MongoInstantExpression InstantKey(StoredOffset field)
        => new(
            field.IsOuter
                ? new MongoOuterFieldExpression(field.Property, field.Path, field.NullSafe, typeof(DateTimeOffset?))
                : new MongoElementRefExpression(field.Path, typeof(DateTimeOffset?), nullSafe: field.NullSafe),
            isKey: true);

    private static MongoInstantExpression InstantOrStored(StoredOffset field)
        => new(new MongoElementRefExpression(field.Path, typeof(DateTimeOffset?)), isKey: true);

    private static MongoInstantExpression AsKey(MongoInstantExpression instant)
        => instant.IsKey ? instant : new MongoInstantExpression(instant.Operand, isKey: true);

    private static MongoBinaryExpression Instant(StoredOffset field)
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

    // The instant, or a clock time in ticks, as built here: from the stored Ticks, or a DateTime's time of day.
    private static bool IsStoredInstant(MongoExpression node)
        => node switch
        {
            MongoElementRefExpression { Path: var path, IsTimeOfDay: var isTimeOfDay } => isTimeOfDay || path.EndsWith(".Ticks", StringComparison.Ordinal),
            MongoOuterFieldExpression { ElementName: var path } => path.EndsWith(".Ticks", StringComparison.Ordinal),
            MongoBinaryExpression { Operator: MongoBinaryOperator.Subtract or MongoBinaryOperator.Modulo, Left: var left } => IsStoredInstant(left),
            MongoDatePartExpression { Part: MongoDatePart.TimeOfDay } => true,
            MongoInstantExpression => true,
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
        SequenceInstants,
        ListLower,
        ListUpper,
        ClockTicks,
        ClockTicksList,
        ClockTime,
        ClockTimeList,

        // Of a date whose day is compared with others, which are sent as instants.
        ClockTimeOfInstant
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
            : kind is DateTimeOffsetBoundKind.ClockTime or DateTimeOffsetBoundKind.ClockTimeOfInstant ? value.Type : null;
        return DateTimeOffsetBound(RuntimeClock.CompileEvaluator(bound), kind, valueType, rawElementType);
    }

    private static MongoParameterExpression DateTimeOffsetBound(
        Func<IReadOnlyDictionary<string, object?>, object?> evaluator, DateTimeOffsetBoundKind kind, Type? valueType, Type? rawElementType = null)
        => new(
            NativeQueryParameter.CreateSyntheticName("runtime", Interlocked.Increment(ref _runtimeParameterSeed)),
            forSerialization: null, rawElementType: rawElementType, valueType: valueType, runtimeEvaluator: evaluator)
        {
            IsClockTime = kind is DateTimeOffsetBoundKind.ClockTime or DateTimeOffsetBoundKind.ClockTimeList
        };

    // Computed for each execution from the value, or the list of values, that is compared with the field. A null value is in the range of null
    // and missing fields for equality, and in no range for an ordering. It is a BsonNull and not null, which no range matches (MongoPipelineFactory.IsNullParameter).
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

            // A list that is compared as a whole, and that no array equals if it is null.
            case DateTimeOffsetBoundKind.SequenceInstants when value is null:
                return BsonNull.Value;

            case DateTimeOffsetBoundKind.ClockTimeOfInstant when value is DateTime { Kind: not DateTimeKind.Utc } local && TimeZoneInfo.Local.GetUtcOffset(local) != TimeSpan.Zero:
                throw new InvalidOperationException(
                    "The 'Date' of a value that is a stored date or a captured one can't be computed if the captured one doesn't have DateTimeKind.Utc. Use DateTime.SpecifyKind or ToUniversalTime.");

            case DateTimeOffsetBoundKind.ClockTimeOfInstant:
            case DateTimeOffsetBoundKind.ClockTime:
                return (object?)ClockTimeOf(value) ?? BsonNull.Value;

            case DateTimeOffsetBoundKind.ClockTimeList:
                var clockDates = new List<DateTime?>();
                foreach (var element in (IEnumerable?)value ?? Array.Empty<object>())
                    clockDates.Add(ClockTimeOf(element));
                return clockDates;

            case DateTimeOffsetBoundKind.Instant:
                return value is DateTimeOffset instant ? new BsonInt64(instant.UtcTicks) : NoMatch(value);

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

                // In the order of the list, for a sequence.
                if (kind == DateTimeOffsetBoundKind.SequenceInstants)
                {
                    var sequence = new List<long?>();
                    foreach (var element in (IEnumerable)value!)
                        sequence.Add(element is DateTimeOffset at ? at.UtcTicks : null);
                    return sequence;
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

        static DateTime? ClockTimeOf(object? compared)
            => compared is DateTime dateTime ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc) : null;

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
