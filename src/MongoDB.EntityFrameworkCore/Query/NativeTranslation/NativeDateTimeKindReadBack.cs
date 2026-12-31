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
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Honours a property's configured <c>DateTimeKind</c> (<c>HasDateTimeKind</c>) when the native pipeline reads a <c>DateTime</c> back
/// through a generic CLR-type serializer rather than the property's own (<c>$group</c> key, <c>$min</c>/<c>$max</c>/<c>$first</c>/<c>$last</c>
/// accumulator, terminal <c>Min</c>/<c>Max</c>, nullable cast, join-scope or dotted owned-reference leaf).
/// </summary>
/// <remarks>
/// The generic serializer returns <c>Kind=Utc</c>; a <c>Local</c>-kind property's converts to local time. <c>Utc</c> and the default
/// (<c>Unspecified</c>, read back as <c>Utc</c>) agree with the generic read, so only <c>Local</c> is kind-sensitive.
/// A date constructed in the query (<see cref="MongoComputedTime.ConstructedDate"/>) is too: it is <c>Unspecified</c>, and comes back as that.
/// <para>
/// Two halves that must agree: <see cref="FindForProjectionAlias"/>/<see cref="FindForProjectionValue"/> give the kind of a value that a read-back
/// surfaces unchanged; <see cref="HasUnreproducibleReadBack"/> finds a read-back computed from a kind-sensitive property
/// (<c>AddDays</c>, <c>.Date</c>, a ternary mixing kinds), which has no property to read through and is computed by the server in UTC, so
/// the query declines. Element references are resolved through the stage that produces them (a <c>$group</c> output field to its key part
/// or accumulator operand; a nested GroupBy's input to <see cref="MongoSelectDefinition.PriorGroupingProjection"/>). Filters are
/// unaffected: the stored instant is the same whatever the kind.
/// </para>
/// </remarks>
internal static class NativeDateTimeKindReadBack
{
    // Where an element reference is evaluated: which document's field names it names.
    private enum Level
    {
        // A root (or $lookup-joined) document: refs are whole-document/sentinel paths, never a property value.
        Document,

        // A top-level output alias of the select's own $project (a terminal aggregate's operand).
        ProjectionOutput,

        // The select's $group output: "_id", "_id.<Name>" or an accumulator field.
        GroupOutput,

        // The select's $group input when it follows a prior stage: the aliases that stage projects.
        GroupInput,

        // The prior grouping's own $group output.
        PriorGroupOutput
    }

    /// <summary>Whether <paramref name="property"/>'s configured kind makes its values read back differently from the generic serializer.</summary>
    internal static bool IsKindSensitive(IReadOnlyProperty property)
        => property.ClrType.UnwrapNullableType() == typeof(DateTime)
           && property.GetDateTimeKind() is not (DateTimeKind.Unspecified or DateTimeKind.Utc);

    /// <summary>
    /// Whether <paramref name="value"/> is (or is computed from) a kind-sensitive <c>DateTime</c> property, so a server-side date part or
    /// calendar-unit add over it would be evaluated in UTC while the C# value is local.
    /// </summary>
    /// <remarks>
    /// Context-free: walks only nodes that carry a <c>DateTime</c> through. The pass-through node set mirrors the bridge's LINQ-tree walker
    /// <c>MongoEFToLinqTranslatingExpressionVisitor.FindLocalKindProperty</c>; change the two together.
    /// </remarks>
    internal static bool ReferencesKindSensitiveProperty(MongoExpression value)
        => value switch
        {
            MongoFieldExpression field => IsKindSensitive(field.Property),
            MongoOuterFieldExpression outerField => IsKindSensitive(outerField.Property),
            MongoDateAddExpression dateAdd => ReferencesKindSensitiveProperty(dateAdd.StartDate),
            MongoDatePartExpression { Part: MongoDatePart.Date } datePart => ReferencesKindSensitiveProperty(datePart.Operand),
            MongoConvertExpression convert => ReferencesKindSensitiveProperty(convert.Operand),
            MongoConditionalExpression conditional
                => ReferencesKindSensitiveProperty(conditional.IfTrue) || ReferencesKindSensitiveProperty(conditional.IfFalse),
            MongoCoalesceExpression coalesce
                => ReferencesKindSensitiveProperty(coalesce.Left) || ReferencesKindSensitiveProperty(coalesce.Right),
            MongoElementRefExpression { ValueProperty: { } valueProperty } => IsKindSensitive(valueProperty),
            MongoMappedArrayReduceExpression reduce => ReferencesKindSensitiveProperty(reduce.ResultExpression ?? reduce.ElementExpression),
            MongoArrayExpression or MongoArrayItemExpression or MongoArrayAggregateExpression or MongoCurrentElementExpression
                or MongoArrayReduceExpression { Element: not null }
                => ReadsKindSensitiveArrayElement(value),
            // A clock time, which the server computes with as .NET does.
            MongoConstructedDateExpression => false,
            // No property to ask: a value of the query's own, the server's clock, a DateTimeOffset (which has no kind), or an alias of a group.
            MongoConstantExpression or MongoParameterExpression or MongoClockExpression or MongoTimeZoneExpression
                or MongoDateTimeOffsetLocalExpression or MongoElementRefExpression or MongoArrayReduceExpression or MongoDictionaryEntryExpression => false,
            // Declines the query, where a wrong no would compute a date part in the wrong time zone.
            _ => IsDateTimeTyped(value)
        };

    /// <summary>Whether adding <paramref name="unit"/>s is time-zone-dependent calendar arithmetic (a day is 23 or 25 hours across DST); hours and smaller are exact.</summary>
    internal static bool IsCalendarUnit(MongoDateAddUnit unit)
        => unit is MongoDateAddUnit.Year or MongoDateAddUnit.Month or MongoDateAddUnit.Day;

    /// <summary>
    /// The kind of the kind-sensitive property, or constructed date, whose value the projection output <paramref name="alias"/> holds unchanged, or
    /// <see langword="null"/> (generic read is correct, or <see cref="HasUnreproducibleReadBack"/> declined the query).
    /// </summary>
    internal static DateTimeKind? FindForProjectionAlias(MongoSelectDefinition select, string alias)
        => TryFindProjection(select, alias, out var projection)
            ? FindForProjectionValue(select, projection.Expression)
            : null;

    /// <summary>As <see cref="FindForProjectionAlias"/>, for a value that is (or is a member of) one of the projection leaves.</summary>
    internal static DateTimeKind? FindForProjectionValue(MongoSelectDefinition select, MongoExpression value)
        => Find(value, select, ProjectionLevel(select)) is { } kind && !(kind == DateTimeKind.Unspecified && IsJoinedByStoredDates(select, value)) ? kind : null;

    // The rows of a Union or Concat with stored dates are all read as those are: which operand a row is from isn't known.
    private static bool IsJoinedByStoredDates(MongoSelectDefinition select, MongoExpression value)
        => select.SetOperations.Any(o => o.Kind is MongoSetOperationKind.Union or MongoSetOperationKind.Concat)
           && select.Projection.FirstOrDefault(p => Holds(p.Expression, value)) is { } projection
           && AddsStoredDates(select, projection.Alias);

    private static bool AddsStoredDates(MongoSelectDefinition select, string alias)
        => select.SetOperations.Any(o => o.Kind is MongoSetOperationKind.Union or MongoSetOperationKind.Concat
                                         && (TryFindProjection(o.OperandSelect, alias, out var operand)
                                             && KindShape(operand.Expression, o.OperandSelect, ProjectionLevel(o.OperandSelect)).Contains(StoredShape)
                                             || AddsStoredDates(o.OperandSelect, alias)));

    private static bool Holds(MongoExpression leaf, MongoExpression value)
        => ReferenceEquals(leaf, value) || leaf is MongoDocumentConstructionExpression construction && construction.Members.Any(m => Holds(m.Value, value));

    /// <summary>As <see cref="FindForProjectionAlias"/>, for a terminal scalar aggregate's operand (a source field or an output alias of the select's own <c>$project</c>).</summary>
    internal static DateTimeKind? FindForAggregateOperand(MongoSelectDefinition select, MongoExpression operand)
        => Find(operand, select, Level.ProjectionOutput);

    /// <summary>Whether any <c>DateTime</c> read back (projection leaf, terminal <c>Min</c>/<c>Max</c>, set-op operand leaf) is computed from a kind-sensitive property, so no serializer reproduces it.</summary>
    internal static bool HasUnreproducibleReadBack(MongoSelectDefinition select)
    {
        foreach (var projection in select.Projection)
        {
            if (IsUnreproducible(projection.Expression, select, ProjectionLevel(select)))
                return true;
        }

        if (select.Cardinality is { Aggregate: MongoAggregateOperator.Min or MongoAggregateOperator.Max, Selector: { } operand }
            && IsUnreproducible(operand, select, Level.ProjectionOutput))
            return true;

        foreach (var setOperation in select.SetOperations)
        {
            // A GroupBy after the set operation moved the first operand's projection.
            if (HasUnreproducibleReadBack(setOperation.OperandSelect)
                || HasKindMismatch(
                    select is { GroupsSetOperation: true, PriorStage: { } first } ? first : select, setOperation.OperandSelect, setOperation.Kind))
                return true;
        }

        return false;
    }

    // The combined rows are all read back through the outer select's leaf, so an operand whose same-alias DateTime leaf reads back with a
    // different kind (a Local-kind property on one side only) can't be reproduced.
    private static bool HasKindMismatch(MongoSelectDefinition outer, MongoSelectDefinition operand, MongoSetOperationKind kind)
    {
        foreach (var operandProjection in operand.Projection)
        {
            if (TryFindProjection(outer, operandProjection.Alias, out var outerProjection)
                && HasKindMismatch(outer, outerProjection.Expression, operand, operandProjection.Expression, kind))
                return true;
        }

        return false;
    }

    // Compared by the leaves' kind shapes (KindShape), not node by node, so differing node kinds can't slip through: a composite key rebuilt
    // as a construction (kind-sensitive side) vs the same key read whole by class map (default-kind side) differs and declines. Only a
    // difference involving a kind-sensitive position counts.
    private static bool HasKindMismatch(
        MongoSelectDefinition outer, MongoExpression outerValue, MongoSelectDefinition operand, MongoExpression operandValue,
        MongoSetOperationKind kind)
    {
        var outerShape = KindShape(outerValue, outer, ProjectionLevel(outer));
        var operandShape = KindShape(operandValue, operand, ProjectionLevel(operand));
        // A clock time and a constructed date have the same kind.
        if (outerShape.Replace(ClockTimeShape, ConstructedShape) == operandShape.Replace(ClockTimeShape, ConstructedShape))
            return false;

        // Beside a stored date, a clock time is read as one (IsJoinedByStoredDates).
        (outerShape, operandShape) = (outerShape.Replace(ClockTimeShape, StoredShape), operandShape.Replace(ClockTimeShape, StoredShape));
        // The result has rows of the first operand only, and the server compares what the dates show, as .NET does.
        if (kind is MongoSetOperationKind.Except or MongoSetOperationKind.Intersect)
            (outerShape, operandShape) = (outerShape.Replace(ConstructedShape, StoredShape), operandShape.Replace(ConstructedShape, StoredShape));

        return outerShape != operandShape && (IsSensitive(outerShape) || IsSensitive(operandShape));

        static bool IsSensitive(string shape)
            => shape.Contains(SensitiveShape) || shape.Contains(ConstructedShape);
    }

    private const string SensitiveShape = "#L";

    private const string ConstructedShape = "#C";

    private const string ClockTimeShape = "#T";

    private const string StoredShape = "#U";

    // How a leaf's DateTime positions read back: "#L" kind-sensitive source, "#C" constructed date, "#T" clock time, "#U" any other DateTime, "#-" any other leaf (incl. a whole value
    // read by class map), "{Name:shape,...}" (name order) for a construction. A composite key with a kind-sensitive part is always a
    // construction (NativeGroupByBinder rebuilds it or HasUnreproducibleReadBack declines), so pairing it with a class-map read declines.
    private static string KindShape(MongoExpression value, MongoSelectDefinition select, Level level)
    {
        switch (value)
        {
            case MongoDocumentConstructionExpression construction:
                return "{" + string.Join(",", construction.Members
                    .OrderBy(m => m.MemberName, StringComparer.Ordinal)
                    .Select(m => m.MemberName + ":" + KindShape(m.Value, select, level))) + "}";

            case var _ when IsDateTimeTyped(value):
                return Find(value, select, level) switch
                {
                    DateTimeKind.Unspecified => MongoDatePartExpression.ComputedTimeOf(value) == MongoComputedTime.ClockTime ? ClockTimeShape : ConstructedShape,
                    null when !ReferencesKindSensitiveDate(value, select, level) => StoredShape,
                    _ => SensitiveShape
                };

            default:
                return "#-";
        }
    }

    /// <summary>Whether a date that <paramref name="select"/> projects comes from a kind-sensitive property, also through an earlier grouping, or was constructed.</summary>
    internal static bool IsKindSensitiveProjection(MongoSelectDefinition select, MongoExpression value)
        => ReferencesKindSensitiveDate(value, select, ProjectionLevel(select));

    /// <summary>
    /// Whether a date can be the server's clock or a value that was captured. It is sent as an instant, and the time that it shows depends on its kind, which the
    /// rows of a later stage don't tell.
    /// </summary>
    internal static bool HoldsClockOrCapturedDate(MongoExpression value)
        => value switch
        {
            MongoConstantExpression { Value: null } => false,
            MongoConstantExpression or MongoParameterExpression or MongoClockExpression or MongoTimeZoneExpression => true,
            MongoConditionalExpression conditional => HoldsClockOrCapturedDate(conditional.IfTrue) || HoldsClockOrCapturedDate(conditional.IfFalse),
            MongoCoalesceExpression coalesce => HoldsClockOrCapturedDate(coalesce.Left) || HoldsClockOrCapturedDate(coalesce.Right),
            MongoDatePartExpression datePart => HoldsClockOrCapturedDate(datePart.Operand),
            MongoDateAddExpression dateAdd => HoldsClockOrCapturedDate(dateAdd.StartDate),
            _ => false
        };

    /// <summary>As <see cref="HoldsClockOrCapturedDate(MongoExpression)"/>, for a date that <paramref name="select"/> projects, also through earlier groupings.</summary>
    internal static bool HoldsClockOrCapturedDate(MongoSelectDefinition select, MongoExpression value)
        => HoldsClockOrCapturedDate(value, select, ProjectionLevel(select));

    private static bool HoldsClockOrCapturedDate(MongoExpression value, MongoSelectDefinition select, Level level)
    {
        switch (value)
        {
            case MongoElementRefExpression { ValueProperty: not null } or MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath }:
                return false;

            // The rows of a set operation are from any operand.
            case MongoElementRefExpression row when level == Level.GroupInput:
                return !select.PriorRows.All(
                    prior => TryFindProjection(prior, row.Path, out var projection)
                             && !HoldsClockOrCapturedDate(projection.Expression, prior, ProjectionLevel(prior)));

            // Refused if it isn't known what the value is.
            case MongoElementRefExpression reference:
                return !TryResolve(reference, select, level, valuePreservingOnly: false, out var target, out var targetLevel)
                       || HoldsClockOrCapturedDate(target, select, targetLevel);

            case MongoArrayReduceExpression reduce when TryResolveArrayReduce(reduce, select, level, out var element, out var elementLevel):
                return HoldsClockOrCapturedDate(element, select, elementLevel);

            case MongoConditionalExpression conditional:
                return HoldsClockOrCapturedDate(conditional.IfTrue, select, level) || HoldsClockOrCapturedDate(conditional.IfFalse, select, level);

            case MongoCoalesceExpression coalesce:
                return HoldsClockOrCapturedDate(coalesce.Left, select, level) || HoldsClockOrCapturedDate(coalesce.Right, select, level);

            case MongoDatePartExpression datePart:
                return HoldsClockOrCapturedDate(datePart.Operand, select, level);

            case MongoDateAddExpression dateAdd:
                return HoldsClockOrCapturedDate(dateAdd.StartDate, select, level);

            default:
                return HoldsClockOrCapturedDate(value);
        }
    }

    /// <summary>Whether a <c>$group</c> key part carries or derives from a kind-sensitive DateTime; used at bind time to read a composite key member by member rather than through its class map.</summary>
    internal static bool IsKindSensitiveKeyPart(MongoSelectDefinition select, MongoExpression fieldRef)
        => CarriesKindSensitiveDate(fieldRef, select, GroupInputLevel(select));

    /// <summary>
    /// Whether the date that a <c>$group</c> key part holds is known to show the time in UTC: it is computed from stored dates alone, none of them kind-sensitive.
    /// </summary>
    /// <param name="select">The select that is grouped.</param>
    /// <param name="fieldRef">The key part.</param>
    /// <param name="readsNull">Whether a null key is read as one, or throws. If not, no value of an earlier stage can be null.</param>
    internal static bool IsUtcKeyPart(MongoSelectDefinition select, MongoExpression fieldRef, bool readsNull)
        // What a reference resolves to is that of the first operand of a set operation.
        => select.PriorRows.Count <= 1
           && MongoDatePartExpression.ComputedTimeOf(fieldRef) == MongoComputedTime.None
           && !IsKindSensitiveKeyPart(select, fieldRef)
           && IsFromStoredDates(fieldRef, select, GroupInputLevel(select), readsNull);

    /// <summary>As <see cref="IsUtcKeyPart"/>, for a date that <paramref name="select"/> projects. A null isn't looked at.</summary>
    internal static bool IsUtcProjection(MongoSelectDefinition select, MongoExpression value)
        // As there, only the first operand of an earlier set operation would be followed.
        => select.PriorRows.Count <= 1
           && MongoDatePartExpression.ComputedTimeOf(value) == MongoComputedTime.None
           && !IsKindSensitiveProjection(select, value)
           && IsFromStoredDates(value, select, ProjectionLevel(select));

    // Lists what is known to be stored, whatever its kind, or constructed from numbers, so an expression of any other kind is not: it can hold a captured date.
    private static bool IsFromStoredDates(MongoExpression value, MongoSelectDefinition select, Level level, bool readsNull = true)
    {
        return value switch
        {
            MongoConstantExpression { Value: null } or MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath } => true,
            MongoFieldExpression or MongoOuterFieldExpression or MongoDateTimeOffsetLocalExpression or MongoConstructedDateExpression => true,
            MongoDatePartExpression { Part: MongoDatePart.Date } datePart => Recurse(datePart.Operand),
            MongoDateAddExpression dateAdd => Recurse(dateAdd.StartDate),
            MongoConditionalExpression conditional => Recurse(conditional.IfTrue) && Recurse(conditional.IfFalse),
            MongoCoalesceExpression coalesce => Recurse(coalesce.Left) && Recurse(coalesce.Right),
            MongoArrayReduceExpression { Element.Property: not null } => true,
            MongoArrayItemExpression item => HoldsStoredDates(item.Array),
            MongoArrayAggregateExpression { ReturnsElement: true } aggregate => HoldsStoredDates(aggregate.Array),
            // An element has no earlier stage.
            MongoMappedArrayReduceExpression reduce => IsFromStoredDates(reduce.ResultExpression ?? reduce.ElementExpression, select, Level.Document),
            MongoCurrentElementExpression => true,
            MongoArrayReduceExpression reduce when TryResolveArrayReduce(reduce, select, level, out var element, out var elementLevel)
                => IsFromStoredDates(element, select, elementLevel, readsNull),
            MongoElementRefExpression { ValueProperty: not null } when readsNull || level == Level.Document => true,
            MongoElementRefExpression reference when TryResolve(reference, select, level, valuePreservingOnly: false, out var target, out var targetLevel)
                => (readsNull || !reference.ThrowsOnNull && !MongoAggregationExpressionRenderer.MayBeNull(target) 
                       && !IsKeyThatThrowsForNull(GroupingAt(select, level).Grouping, reference.Path))
                   && IsFromStoredDates(target, select, targetLevel, readsNull),
            _ => false
        };

        bool Recurse(MongoExpression operand)
            => IsFromStoredDates(operand, select, level, readsNull);

        // The property of the elements doesn't tell: it is that of the first array of a Concat, and a Select of a computed date has none.
        bool HoldsStoredDates(MongoArrayExpression array)
            => array.Operation switch
            {
                MongoArrayOperation.Path or MongoArrayOperation.ItemMember => true,
                MongoArrayOperation.Values or MongoArrayOperation.Split => false,
                MongoArrayOperation.Map => array is { Source: { } source, Argument: { } argument }
                                           && HoldsStoredDates(source)
                                           && !ReferencesKindSensitiveProperty(argument)
                                           && IsFromStoredDates(argument, select, Level.Document),
                _ => array.Source is { } source && HoldsStoredDates(source) && (array.Second is null || HoldsStoredDates(array.Second))
            };
    }

    private static bool IsKeyThatThrowsForNull(MongoGrouping? grouping, string path)
        => grouping?.Key.Any(
            key => (key.ThrowsOnNull || key.IsValueOfNullable) && path == (key.Name is null ? GroupIdPath : GroupIdPath + "." + key.Name)) == true;

    // Whether `value` passes a kind-sensitive property's value through unchanged (Find), or is a DateTime derived from one.
    private static bool CarriesKindSensitiveDate(MongoExpression value, MongoSelectDefinition select, Level level)
        => Find(value, select, level) != null
           || (IsDateTimeTyped(value) && ReferencesKindSensitiveDate(value, select, level));

    // The level a $group's input is evaluated at: the prior stage's output when one exists, else the document.
    private static Level GroupInputLevel(MongoSelectDefinition select)
        => select.PriorStage != null ? Level.GroupInput : Level.Document;

    private static Level ProjectionLevel(MongoSelectDefinition select)
        => select.Grouping != null ? Level.GroupOutput : Level.Document;

    private static bool IsUnreproducible(MongoExpression value, MongoSelectDefinition select, Level level)
    {
        if (value is MongoDocumentConstructionExpression construction)
        {
            foreach (var (_, member) in construction.Members)
            {
                if (IsUnreproducible(member, select, level))
                    return true;
            }

            return false;
        }

        if (IsDateTimeTyped(value))
            return Find(value, select, level) == null && ReferencesKindSensitiveDate(value, select, level);

        // A non-DateTime leaf read whole through a class map (a composite g.Key's "_id") reads its DateTime members with the default serializer;
        // NativeGroupByBinder rebuilds such a key as a construction, and anything it couldn't rebuild declines here.
        return HoldsKindSensitiveDateInClassMapRead(value, select, level);
    }

    // Whether `value`, read back whole by class map, contains a DateTime from a kind-sensitive source (a composite $group "_id" part, possibly via branches or an upstream alias).
    private static bool HoldsKindSensitiveDateInClassMapRead(MongoExpression value, MongoSelectDefinition select, Level level)
    {
        switch (value)
        {
            case MongoElementRefExpression { Path: GroupIdPath }
                when GroupingAt(select, level) is ({ IsCompositeKey: true } grouping, var inputLevel):
                foreach (var part in grouping.Key)
                {
                    if (CarriesKindSensitiveDate(part.FieldRef, select, inputLevel)
                        || HoldsKindSensitiveDateInClassMapRead(part.FieldRef, select, inputLevel))
                        return true;
                }

                return false;

            case MongoElementRefExpression elementRef:
                return TryResolve(elementRef, select, level, valuePreservingOnly: false, out var target, out var targetLevel)
                       && HoldsKindSensitiveDateInClassMapRead(target, select, targetLevel);

            case MongoConditionalExpression conditional:
                return HoldsKindSensitiveDateInClassMapRead(conditional.IfTrue, select, level)
                       || HoldsKindSensitiveDateInClassMapRead(conditional.IfFalse, select, level);

            case MongoCoalesceExpression coalesce:
                return HoldsKindSensitiveDateInClassMapRead(coalesce.Left, select, level)
                       || HoldsKindSensitiveDateInClassMapRead(coalesce.Right, select, level);

            default:
                return false;
        }
    }

    private const string GroupIdPath = "_id";

    // The grouping whose output `level` is, and the level its input is evaluated at; none for a non-group-output level.
    private static (MongoGrouping? Grouping, Level InputLevel) GroupingAt(MongoSelectDefinition select, Level level)
        => level switch
        {
            Level.GroupOutput => (select.Grouping, GroupInputLevel(select)),
            Level.PriorGroupOutput => (select.PriorGrouping, Level.Document),
            _ => (null, Level.Document)
        };

    // The kind of the kind-sensitive property or clock time (`x.At.DateTime`, or a constructed date) whose value `value` passes through unchanged; a ternary or coalesce
    // when every branch is such a value, of one kind, or a null constant.
    private static DateTimeKind? Find(MongoExpression value, MongoSelectDefinition select, Level level)
    {
        switch (value)
        {
            // Also one that was moved, which keeps the kind.
            case var _ when MongoDatePartExpression.ComputedTimeOf(value) == MongoComputedTime.ClockTime
                            || MongoDatePartExpression.IsConstructedDate(value) && value is not (MongoConditionalExpression or MongoCoalesceExpression):
                return DateTimeKind.Unspecified;

            case MongoFieldExpression field:
                return KindOf(field.Property);

            // A root-side leaf of a manual Join (`(ow, o) => new { ow.LocalDate, ... }`).
            case MongoOuterFieldExpression outerField:
                return KindOf(outerField.Property);

            case MongoConditionalExpression conditional:
                return FindCommon(conditional.IfTrue, conditional.IfFalse, select, level);

            case MongoCoalesceExpression coalesce:
                return FindCommon(coalesce.Left, coalesce.Right, select, level);

            case MongoElementRefExpression { ValueProperty: { } valueProperty }:
                return KindOf(valueProperty);

            case MongoElementRefExpression elementRef:
                return TryResolve(elementRef, select, level, valuePreservingOnly: true, out var target, out var targetLevel)
                    ? Find(target, select, targetLevel)
                    : null;

            // g.OrderBy(k).Select(x => x.D).First(), read through its property.
            case MongoArrayItemExpression { IsReadThroughProperty: true } item:
                return item.Value.Property is { } itemProperty ? KindOf(itemProperty) : null;

            // c.Orders.Max(o => o.D)
            case MongoArrayReduceExpression { Element: not null } reduce:
                return reduce.Element.Property is { } reducedProperty ? KindOf(reducedProperty) : null;

            // g.Select(x => x.D).Distinct().Max(): $max/$min over an $addToSet array returns one of the set's elements.
            case MongoArrayReduceExpression { OperatorName: "$min" or "$max" } reduce:
                return TryResolveArrayReduce(reduce, select, level, out var setOperand, out var setLevel)
                    ? Find(setOperand, select, setLevel)
                    : null;

            default:
                return null;
        }
    }

    private static DateTimeKind? KindOf(IReadOnlyProperty property)
        => IsKindSensitive(property) ? property.GetDateTimeKind() : null;

    private static DateTimeKind? FindCommon(MongoExpression left, MongoExpression right, MongoSelectDefinition select, Level level)
    {
        var leftKind = IsNeutral(left) ? null : Find(left, select, level);
        var rightKind = IsNeutral(right) ? null : Find(right, select, level);

        if (leftKind == null && !IsNeutral(left))
            return null;
        if (rightKind == null && !IsNeutral(right))
            return null;

        return leftKind is { } one && rightKind is { } other && one != other ? null : leftKind ?? rightKind;
    }

    // Whether a DateTime-valued position of `value` derives from a kind-sensitive property. Walks only nodes that carry a DateTime through;
    // an operand of another type (a date part in a ternary's test) doesn't matter. Fails closed: an unknown DateTime-typed node counts as
    // kind-sensitive, so an unrecognized read-back declines rather than silently reading Kind=Utc.
    private static bool ReferencesKindSensitiveDate(MongoExpression value, MongoSelectDefinition select, Level level)
        => value switch
        {
            MongoFieldExpression field => IsKindSensitive(field.Property),
            // Only reached for an outer field inside a computed date (Find resolves a bare one).
            MongoOuterFieldExpression outerField => IsKindSensitive(outerField.Property),
            MongoDateAddExpression dateAdd => ReferencesKindSensitiveDate(dateAdd.StartDate, select, level),
            MongoDatePartExpression { Part: MongoDatePart.Date } datePart
                => ReferencesKindSensitiveDate(datePart.Operand, select, level),
            MongoConvertExpression convert => ReferencesKindSensitiveDate(convert.Operand, select, level),
            MongoTimeZoneExpression timeZone => ReferencesKindSensitiveDate(timeZone.Operand, select, level),
            MongoConditionalExpression conditional
                => ReferencesKindSensitiveDate(conditional.IfTrue, select, level)
                   || ReferencesKindSensitiveDate(conditional.IfFalse, select, level),
            MongoCoalesceExpression coalesce
                => ReferencesKindSensitiveDate(coalesce.Left, select, level)
                   || ReferencesKindSensitiveDate(coalesce.Right, select, level),
            MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath } => false,
            MongoConstructedDateExpression or MongoElementRefExpression { ComputedTime: MongoComputedTime.ConstructedDate } => true,
            MongoElementRefExpression { ValueProperty: { } valueProperty } => IsKindSensitive(valueProperty),
            MongoElementRefExpression elementRef
                => TryResolve(elementRef, select, level, valuePreservingOnly: false, out var target, out var targetLevel)
                    ? ReferencesKindSensitiveDate(target, select, targetLevel)
                    : IsDateTimeTyped(elementRef),
            MongoArrayReduceExpression { Element: null } reduce
                => TryResolveArrayReduce(reduce, select, level, out var setOperand, out var setLevel)
                    ? ReferencesKindSensitiveDate(setOperand, select, setLevel)
                    : IsDateTimeTyped(reduce),
            // c.Orders.Max(o => o.Paid ? o.D : null): the fields are those of the element, which has no aliases to resolve.
            MongoMappedArrayReduceExpression reduce => ReferencesKindSensitiveProperty(reduce),
            MongoConstantExpression or MongoParameterExpression or MongoClockExpression => false,
            // DateTimeOffset.DateTime/LocalDateTime over a DateTimeOffset field: HasDateTimeKind applies only to DateTime
            // properties, so no configured kind is involved.
            MongoDateTimeOffsetLocalExpression => false,
            MongoArrayItemExpression or MongoArrayAggregateExpression or MongoCurrentElementExpression or MongoArrayReduceExpression
                => ReadsKindSensitiveArrayElement(value),
            _ => IsDateTimeTyped(value)
        };

    // An element of a List<DateTime> has no configured kind; one selected from documents has its property's.
    private static bool ReadsKindSensitiveArrayElement(MongoExpression value)
        => value switch
        {
            MongoArrayExpression array => array.Element.Property is { } property && IsKindSensitive(property),
            MongoArrayItemExpression item => item.Value.Property is { } property && IsKindSensitive(property),
            MongoArrayAggregateExpression { ReturnsElement: true } aggregate
                => aggregate.Array.Element.Property is { } property && IsKindSensitive(property),
            MongoCurrentElementExpression current => current.Element.Property is { } property && IsKindSensitive(property),
            MongoArrayReduceExpression reduce => reduce.Element?.Property is { } property && IsKindSensitive(property),
            _ => false
        };

    // A captured value has no type of its own (`x.When ?? from`), so what it is an alternative to tells.
    private static bool IsDateTimeTyped(MongoExpression value)
        => value switch
        {
            MongoConditionalExpression conditional => IsDateTimeTyped(conditional.IfTrue) || IsDateTimeTyped(conditional.IfFalse),
            MongoCoalesceExpression coalesce => IsDateTimeTyped(coalesce.Left) || IsDateTimeTyped(coalesce.Right),
            _ => value.Type.UnwrapNullableType() == typeof(DateTime)
        };

    // Resolves a flattening $min/$max/$size/... over an $addToSet accumulator array to that accumulator's element operand.
    private static bool TryResolveArrayReduce(
        MongoArrayReduceExpression reduce, MongoSelectDefinition select, Level level,
        [NotNullWhen(true)] out MongoExpression? operand, out Level operandLevel)
    {
        operand = null;
        operandLevel = default;

        var (grouping, inputLevel) = GroupingAt(select, level);

        if (grouping is null)
            return false;

        foreach (var accumulator in grouping.Accumulators)
        {
            if (accumulator.OutputField == reduce.FieldName && accumulator.Operator == "$addToSet"
                && accumulator.Operand is { } setOperand)
            {
                operand = setOperand;
                operandLevel = inputLevel;
                return true;
            }
        }

        return false;
    }

    // Resolves an element reference to the expression that produced it and its level. With valuePreservingOnly, only accumulators returning
    // one of their inputs ($min/$max/$first/$last) resolve; $sum/$avg have no single source value.
    private static bool TryResolve(
        MongoElementRefExpression elementRef,
        MongoSelectDefinition select,
        Level level,
        bool valuePreservingOnly,
        [NotNullWhen(true)] out MongoExpression? target,
        out Level targetLevel)
    {
        target = null;
        targetLevel = default;

        switch (level)
        {
            case Level.ProjectionOutput:
                if (!TryFindProjection(select, elementRef.Path, out var projection))
                    return false;
                target = projection.Expression;
                targetLevel = ProjectionLevel(select);
                return true;

            case Level.GroupOutput when select.Grouping is { } grouping:
                if (!TryResolveGroupOutput(grouping, elementRef.Path, valuePreservingOnly, out target))
                    return false;
                targetLevel = GroupInputLevel(select);
                return true;

            case Level.GroupInput:
                if (select.PriorStage is not { } priorStage || !TryFindProjection(priorStage, elementRef.Path, out var priorProjection))
                    return false;
                target = priorProjection.Expression;
                targetLevel = select.PriorGrouping != null ? Level.PriorGroupOutput : Level.Document;
                return true;

            case Level.PriorGroupOutput when select.PriorGrouping is { } priorGrouping:
                if (!TryResolveGroupOutput(priorGrouping, elementRef.Path, valuePreservingOnly, out target))
                    return false;
                targetLevel = Level.Document;
                return true;

            default:
                return false;
        }
    }

    private static bool TryResolveGroupOutput(
        MongoGrouping grouping, string path, bool valuePreservingOnly, [NotNullWhen(true)] out MongoExpression? target)
    {
        target = null;

        if (path == "_id")
        {
            if (grouping.IsCompositeKey)
                return false;
            target = grouping.Key[0].FieldRef;
            return true;
        }

        if (path.StartsWith("_id.", StringComparison.Ordinal))
        {
            var name = path["_id.".Length..];
            foreach (var part in grouping.Key)
            {
                if (part.Name == name)
                {
                    target = part.FieldRef;
                    return true;
                }
            }

            return false;
        }

        foreach (var accumulator in grouping.Accumulators)
        {
            if (accumulator.OutputField == path && accumulator.Operand is { } operand
                && (!valuePreservingOnly || accumulator.Operator is "$min" or "$max" or "$first" or "$last"))
            {
                target = operand;
                return true;
            }
        }

        return false;
    }

    // Also by the path of a member of an object that is projected (`Key.Date`), but not if it can be a captured date, whose kind would be lost,
    // or a null that .NET throws for.
    private static bool TryFindProjection(MongoSelectDefinition select, string alias, out MongoProjection projection)
    {
        projection = MongoProjectedAliasScope.ProjectionOf(select, alias);
        return projection.Expression is not null
               && (projection.Alias == alias && select.Projection.Any(p => p.Alias == alias)
                   || !(projection.Expression is MongoElementRefExpression reference && IsKeyThatThrowsForNull(select.Grouping, reference.Path))
                   && IsFromStoredDates(projection.Expression, select, ProjectionLevel(select)));
    }

    // A branch contributing no value: a null constant, or the $$REMOVE a filtered accumulator uses to skip an element.
    private static bool IsNeutral(MongoExpression value)
        => value is MongoConstantExpression { Value: null }
            or MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath };
}
