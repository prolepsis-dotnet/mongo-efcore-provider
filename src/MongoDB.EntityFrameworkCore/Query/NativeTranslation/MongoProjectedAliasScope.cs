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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// The output schema of a keyed <c>GroupBy(key).Select(...)</c>'s flattening <c>$project</c>, or of a set operation over projected operands, as seen
/// by a later lambda (<c>Where</c>, sort key, terminal aggregate). See <see cref="MongoExpressionTranslator.ProjectedAliasScope"/>.
/// </summary>
/// <param name="Parameter">The lambda parameter naming a flattened row; matched by reference identity, never by name.</param>
/// <param name="Operands">
/// The selects whose rows have these aliases: the grouped select, or every operand of the set operation, first operand first.
/// </param>
internal sealed record MongoProjectedAliasScope(ParameterExpression? Parameter, IReadOnlyList<MongoSelectDefinition> Operands)
{
    public static MongoProjectedAliasScope For(ParameterExpression? parameter, MongoSelectDefinition select)
    {
        var operands = new List<MongoSelectDefinition>();
        AddOperands(select);
        return new(parameter, operands);

        void AddOperands(MongoSelectDefinition operand)
        {
            operands.Add(operand);

            // Otherwise the set operation came before a GroupBy, whose output is what the aliases name.
            if (operand.IsProjectedSetOpOutput)
            {
                foreach (var link in operand.SetOperations)
                    AddOperands(link.OperandSelect);
            }
        }
    }

    /// <summary>
    /// Whether the reader casts a value of the rows of <paramref name="select"/>, in any operand of a set operation, in a way that can make two of them one
    /// (<see cref="MongoProjection.CastByReader"/>). The server can't compare the rows then.
    /// </summary>
    public static bool HoldsValueCastByReader(MongoSelectDefinition select)
        => For(parameter: null, select).Operands.Any(operand => operand.Projection.Any(p => p.CastByReader));

    /// <summary>
    /// Whether a <c>GroupBy</c> reads the rows. Numbers of any type can then be a key or be aggregated, also where an operand stores a narrower one
    /// (<c>(long)x.Value</c>): the server groups equal numbers together.
    /// </summary>
    public bool IsGrouped { get; init; }

    /// <summary>Whether the rows come from more than one operand.</summary>
    public bool IsSetOperation
        => Operands.Count > 1;

    /// <summary>Whether the rows come from a set operation, also if they were grouped after it.</summary>
    public bool ReadsSetOperation
        => IsSetOperation || Operands.Any(operand => operand.PriorRows.Count > 1);

    /// <summary>
    /// Whether an aggregate without a selector can reduce the bare value under <paramref name="alias"/>: every operand stores it in its default form
    /// (or computes a <c>TimeOfDay</c>, when <paramref name="reducesTimeOfDay"/>), and none has a null that a non-nullable result would have to throw
    /// for. With <paramref name="orThrowsOnNull"/> a null is also allowed where the operand is flagged to throw for it, which the caller's reduction
    /// then does (<c>MongoCardinality.ThrowsOnAnyNull</c>).
    /// </summary>
    public static bool CanReduce(
        MongoSelectDefinition select, string alias, Type resultType, bool convertsStoredNumber, bool reducesTimeOfDay, bool orThrowsOnNull)
    {
        // A number stored as a string is converted, which every operand must need.
        var scope = For(parameter: null, select);
        return (convertsStoredNumber
                   ? scope.Values(alias).All(MongoExpressionTranslator.IsStoredNumberField)
                   // The operands of a set operation agree on which values are a TimeOfDay (OperandSerializationsMatch).
                   : reducesTimeOfDay || scope.HasDefaultStorage(alias))
               && scope.HasValueInEveryRow(alias, resultType, orThrowsOnNull);
    }

    /// <summary>The projection that <paramref name="node"/> reads: the row itself when it is a bare value, or a member of the row.</summary>
    public bool TryGetProjection(Expression node, out MongoProjection projection)
    {
        projection = default;

        string alias;
        if (ReferenceEquals(node, Parameter))
        {
            // A bare Select(g => g.Sum(...)) projects under the reserved bare alias, and a bare column under its own path. A wrapped
            // projection has no single target for the bare parameter.
            if (Operands[0].Projection is not [{ } only]
                || only.Alias != NativeProjectionBinder.SyntheticBareProjectionAlias
                && (!IsSetOperation
                    || only.Expression.Type.UnwrapNullableType() != node.Type.UnwrapNullableType() && !HoldsWholeNumber(only.Expression.Type, node.Type)))
            {
                return false;
            }

            alias = only.Alias;
        }
        else if (node is MemberExpression { Expression: ParameterExpression memberParam } member && ReferenceEquals(memberParam, Parameter))
        {
            alias = member.Member.Name;

            // x.Country, where the rows are the whole keys: `Select(g => g.Key)`. A member can have the name of the row's alias, so that isn't looked at.
            if (Operands[0].Projection is [{ IsRow: true } row])
                return TryGetMemberOf(row, alias, node.Type, out projection);
        }
        else
        {
            return TryGetNestedProjection(node, out projection);
        }

        foreach (var candidate in Operands[0].Projection)
        {
            if (candidate.MemberPath == alias || candidate.RowPath is null && candidate.Alias == alias)
            {
                projection = candidate;
                return true;
            }
        }

        return false;
    }

    // x.I.N, where the Select made `I = new { N = g.Count() }`, which it can have projected as `N` alone, or x.Key.Country, where it kept a whole constructed key.
    private bool TryGetNestedProjection(Expression node, out MongoProjection projection)
    {
        projection = default;
        if (MongoExpressionTranslator.MemberNamesFrom(node, Parameter) is { } names)
        {
            var path = string.Join('.', names);
            projection = Operands[0].Projection.FirstOrDefault(p => p.RowPath == path);
            if (projection.Expression is not null)
                return true;
        }

        return node is MemberExpression { Expression: MemberExpression owner, Member.Name: var name }
               && TryGetProjection(owner, out var ownerProjection)
               && TryGetMemberOf(ownerProjection, name, node.Type, out projection);
    }

    private bool TryGetMemberOf(MongoProjection ownerProjection, string name, Type type, out MongoProjection projection)
    {
        projection = default;
        MongoExpression? value = ownerProjection.Expression switch
        {
            MongoDocumentConstructionExpression { OriginalExpression: not NewExpression { Members: null } } construction
                => construction.Members.FirstOrDefault(m => m.MemberName == name).Value,
            MongoElementRefExpression reference => ReadKeyMember(Operands[0], reference, name, type),
            _ => null
        };

        if (value is null)
            return false;

        projection = new MongoProjection(ownerProjection.Alias + "." + name, value);
        return true;
    }

    // A member of a key, or of a part of one, that `owner` reads whole.
    private static MongoElementRefExpression? ReadKeyMember(MongoSelectDefinition operand, MongoElementRefExpression owner, string name, Type? type)
    {
        var partName = owner.Path == "_id" ? name
            : owner.Path.StartsWith("_id.", StringComparison.Ordinal) ? owner.Path["_id.".Length..] + "." + name
            : null;
        return partName is not null && operand.Grouping?.Key.FirstOrDefault(part => part.Name == partName) is { } key
            ? new MongoElementRefExpression(
                "_id." + partName, type ?? key.FieldRef.Type, valueProperty: NativeGroupByBinder.ValuePropertyOf(key.FieldRef, type ?? key.FieldRef.Type),
                throwsOnNull: key.ThrowsOnNull, computedTime: MongoDatePartExpression.ComputedTimeOf(key.FieldRef)) { CharForm = MongoExpressionTranslator.CharFormOf(key.FieldRef) }
            : null;
    }

    /// <summary>
    /// After a set operation, the property whose stored values <paramref name="node"/> reads, when every operand projects a plain property there.
    /// The operands store it alike (<c>OperandSerializationsMatch</c>), so any of them can serialize a value to compare with; a nullable one is
    /// preferred, because the combined rows can hold its nulls.
    /// </summary>
    public bool TryGetProperty(Expression node, [NotNullWhen(true)] out IProperty? property, [NotNullWhen(true)] out string? alias)
    {
        property = null;
        alias = null;

        if (!IsSetOperation)
        {
            if (!TryGetProjection(node, out var grouped))
                return false;

            // `g.OrderBy(e => e.Date).First().City` of a converted property
            if (grouped is { ThrowsOnNull: false, Expression: MongoArrayItemExpression { IsReadThroughProperty: true } item })
            {
                property = NativeGroupByBinder.ValuePropertyOf(item, node.Type);
                alias = grouped.Alias;
                return property is not null;
            }

            // A key or aggregate of a group that only its property can compare.
            if (grouped.Expression is not MongoElementRefExpression { ThrowsOnNull: false } value
                || !MongoExpressionTranslator.NeedsValueProperty(value)
                || value.Type.UnwrapNullableType() != node.Type.UnwrapNullableType())
                return false;

            property = value.ValueProperty!;
            alias = grouped.Alias;
            return true;
        }

        if (!TryGetProjection(node, out var projection) || !HasValueInEveryRow(projection.Alias, node.Type))
            return false;

        foreach (var operand in Operands)
        {
            // A required property of a document that may not be there would be compared as if it always had a value.
            if (ValueOf(operand, ProjectionOf(operand, projection.Alias).Expression)
                    is not MongoFieldExpression { Property: var candidate, ElementName: var path }
                || candidate.ClrType.UnwrapNullableType() != node.Type.UnwrapNullableType()
                || !candidate.IsNullable && !IsFieldOfEveryRow(operand, candidate, path))
            {
                return false;
            }

            if (property is null || candidate.IsNullable && !property.IsNullable)
                property = candidate;
        }

        alias = projection.Alias;
        return property is not null;
    }

    /// <summary>
    /// Whether no operand can store null under <paramref name="alias"/> where C# reads the non-nullable type <paramref name="readType"/>: a nullable
    /// property read through <c>Value</c>, a value of a joined or owned document that is not there, a property of a derived type, the length of a null
    /// string. Reading such a row throws, but a filter, a sort or an aggregate would give an answer.
    /// </summary>
    public bool HasValueInEveryRow(string alias, Type readType, bool orThrowsOnNull = false)
        => Operands.All(operand =>
        {
            var projection = ProjectionOf(operand, alias);
            // The flags say that a null would throw, not that there can be one: they don't look at what a condition proves, as this does.
            return projection.Expression is { } expression
                   && (AlwaysHasValue(ValueOf(operand, expression), operand, [])
                       || (projection.ThrowsOnNull ? orThrowsOnNull : !projection.ThrowsWhenUnmatched && readType.IsNullableType()));
        });

    /// <summary>
    /// Whether <paramref name="select"/> is a set operation over projections and one of its operands can give null under <paramref name="alias"/>. All rows
    /// are read as the first operand projects them, so a required property there says nothing about the rows of the others.
    /// </summary>
    public static bool AnOperandCanGiveNull(MongoSelectDefinition select, string alias)
    {
        return select is { SetOperation.OperandsProjected: true, GroupsSetOperation: false } && CanGiveNull(select);

        bool CanGiveNull(MongoSelectDefinition operand)
            => ProjectionOf(operand, alias).Expression is not { } expression
               || !AlwaysHasValue(ValueOf(operand, expression), operand, [])
               || operand.SetOperations.Any(link => link.OperandsProjected && CanGiveNull(link.OperandSelect));
    }

    /// <summary>
    /// Whether <paramref name="select"/> is a set operation over projections and one of its operands converts the whole number under <paramref name="alias"/>
    /// to its own type. Every operand then gives a number of that type, or a null, however the first one stores it.
    /// </summary>
    public static bool AnOperandConvertsNumber(MongoSelectDefinition select, string alias)
    {
        return select is { SetOperation.OperandsProjected: true, GroupsSetOperation: false } && Converts(select);

        bool Converts(MongoSelectDefinition operand)
            => ProjectionOf(operand, alias).Expression is MongoConvertExpression { ReadsOperandsAlike: true }
               || operand.SetOperations.Any(link => link.OperandsProjected && Converts(link.OperandSelect));
    }

    /// <summary>Whether every operand stores the value under <paramref name="alias"/> in its type's default form.</summary>
    public bool HasDefaultStorage(string alias)
        => Operands.All(operand => ProjectionOf(operand, alias).Expression is { } expression
                                   && MongoExpressionTranslator.AllFieldsDefaultSerialized(ValueOf(operand, expression))
                                   && (AccumulatorOf(operand, expression)?.Operand is not { } accumulated
                                       || MongoExpressionTranslator.AllFieldsDefaultSerialized(accumulated)));

    /// <summary>
    /// Whether the <c>DateTime</c> that <paramref name="node"/> reads is stored as a date and read back as the UTC time that the server computes with. The
    /// row holds a value of the group, which doesn't tell its property, so this looks at what the key or the aggregate was made from. Not for a value of a
    /// nullable, <c>g.Max(o => o.Sent!.Value)</c>: a part of its null would be read as 0.
    /// </summary>
    public bool IsStoredAsUtc(Expression node)
        => TryGetProjection(node, out var projection) && IsStoredAsUtc(projection.Alias, node.Type);

    /// <summary>As <see cref="IsStoredAsUtc(Expression)"/>, for the value under <paramref name="alias"/>, which is read as <paramref name="readType"/>.</summary>
    public bool IsStoredAsUtc(string alias, Type readType)
        => HasDefaultStorage(alias)
           && Operands.All(operand => ProjectionOf(operand, alias).Expression is var value
                                      && !NativeDateTimeKindReadBack.IsKindSensitiveProjection(operand, value)
                                      && !NativeDateTimeKindReadBack.HoldsClockOrCapturedDate(operand, value)
                                      && (readType.IsNullableType() || !(AccumulatorOf(operand, value)?.Operand ?? ValueOf(operand, value)).Type.IsNullableType()));

    /// <summary>
    /// Whether every operand gives a <c>DateTime</c> under <paramref name="alias"/> that is known to be an instant which is read back as UTC: it is made from stored
    /// dates alone. It can then be compared and sorted without its property.
    /// </summary>
    public bool HoldsStoredUtcDates(string alias)
        => Operands.All(operand => ProjectionOf(operand, alias).Expression is { } value && NativeDateTimeKindReadBack.IsUtcProjection(operand, value));

    /// <summary>The types of the values under <paramref name="alias"/>, which is read as <paramref name="readType"/>, one for each operand.</summary>
    public IEnumerable<Type> Types(string alias, Type readType)
        => Operands.Select(operand => TypeOf(ProjectionOf(operand, alias).Expression, readType));

    /// <summary>The type of a projected value. A captured value knows it apart from its serialization, and a constant null has none of its own.</summary>
    public static Type TypeOf(MongoExpression value, Type readType)
        => value switch
        {
            MongoParameterExpression { ForSerialization: null, ValueType: { } type } => type,
            MongoConstantExpression { Value: null } when readType.IsNullableType() => readType,
            _ => value.Type
        };

    /// <summary>
    /// Whether a value of the type <paramref name="type"/> is stored as the <c>int</c> or <c>long</c> that a cast to <paramref name="readType"/> makes of it:
    /// <c>(int)x.Level</c> and <c>(long)x.Short</c> project the bare field.
    /// </summary>
    public static bool HoldsWholeNumber(Type type, Type readType)
    {
        var (from, to) = (type.UnwrapNullableType(), readType.UnwrapNullableType());
        if (MongoConvertExpression.NumberTypeOfEnum(from) is not null)
            from = Enum.GetUnderlyingType(from);

        return (to == typeof(int) || to == typeof(long))
               && StoredOrdering.ComputationTypeOf(from) is { } number && (number == typeof(int) || number == typeof(long))
               && (from == to || MongoExpressionTranslator.IsWideningNumericConvert(from, to));
    }

    private IEnumerable<MongoExpression> Values(string alias)
        => Operands.Select(operand => ValueOf(operand, ProjectionOf(operand, alias).Expression));

    // What an operand projects under an alias, or under the path of a member of an object that it constructs there or of its key (`N.Value`); default
    // if it doesn't.
    internal static MongoProjection ProjectionOf(MongoSelectDefinition operand, string alias)
    {
        // A bare column of an owned object has its whole path as its alias.
        var projection = operand.Projection.FirstOrDefault(p => p.Alias == alias);
        if (projection.Expression is not null)
            return projection;

        var names = alias.Split('.');
        projection = operand.Projection.FirstOrDefault(p => p.Alias == names[0]);
        foreach (var name in names.Skip(1))
        {
            projection = new MongoProjection(
                alias,
                projection.Expression switch
                {
                    MongoDocumentConstructionExpression construction => construction.Members.FirstOrDefault(m => m.MemberName == name).Value,
                    MongoElementRefExpression reference => ReadKeyMember(operand, reference, name, type: null)!,
                    _ => null!
                },
                ThrowsOnNull: projection.ThrowsOnNull,
                ThrowsWhenUnmatched: projection.ThrowsWhenUnmatched);
        }

        return projection;
    }

    // What a leaf stores: a projected Distinct's and a GroupBy's leaves read the $group output, so a key is followed to the value it groups by.
    private static MongoExpression ValueOf(MongoSelectDefinition operand, MongoExpression expression)
    {
        if (operand.Grouping is not { } grouping)
            return expression;

        // A Distinct's leaf restores a missing key from its marker (MongoGroupingKeyPart.MarksMissing); the key itself is what was projected.
        var reference = operand.IsDistinct && expression is MongoConditionalExpression { IfFalse: MongoElementRefExpression marked }
            ? marked
            : expression as MongoElementRefExpression;

        return reference is null
            ? expression
            : grouping.Key.FirstOrDefault(key => reference.Path == (key.Name is null ? "_id" : "_id." + key.Name))?.FieldRef ?? expression;
    }

    private static MongoGroupAccumulator? AccumulatorOf(MongoSelectDefinition operand, MongoExpression expression)
        => expression is MongoElementRefExpression reference
            ? operand.Grouping?.Accumulators.FirstOrDefault(accumulator => accumulator.OutputField == reference.Path)
            : null;

    // Lists what is known to have a value, so an expression of any other kind does not. nonNull: what the enclosing conditional tests prove.
    private static bool AlwaysHasValue(MongoExpression node, MongoSelectDefinition operand, IReadOnlyList<MongoExpression> nonNull)
    {
        return node switch
        {
            MongoConstantExpression constant => constant.Value is not null,
            MongoParameterExpression => !MongoAggregationExpressionRenderer.MayBeNullOperand(node),
            _ when IsStoredField(node, out var property, out var path)
                => !property.IsNullable && (IsFieldOfEveryRow(operand, property, path) || IsFieldOfProvenDocument(property, path, nonNull))
                   || nonNull.Any(proven => MongoAggregationExpressionRenderer.IsSameStoredValue(proven, node)),
            MongoElementRefExpression when ValueOf(operand, node) is var key && !ReferenceEquals(key, node) => Recurse(key),
            // A group is never empty, and $sum skips a null.
            MongoElementRefExpression when AccumulatorOf(operand, node) is { } accumulator
                => accumulator.Operand is null || accumulator.Operator == "$sum" || Recurse(accumulator.Operand),
            MongoBinaryExpression { IsArithmetic: true } arithmetic => Recurse(arithmetic.Left) && Recurse(arithmetic.Right),
            MongoConvertExpression convert => Recurse(convert.Operand),
            MongoValueTextExpression text => Recurse(text.Operand),
            MongoMathExpression math => math.Operands.All(Recurse),
            MongoStringLengthExpression length => Recurse(length.Operand),
            MongoClockExpression or MongoClockOffsetExpression => true,
            MongoTimeZoneExpression timeZone => Recurse(timeZone.Operand),
            MongoDatePartExpression datePart => Recurse(datePart.Operand),
            MongoDateAddExpression dateAdd => Recurse(dateAdd.StartDate) && Recurse(dateAdd.Amount),
            MongoConstructedDateExpression constructed => constructed.Parts.All(Recurse),
            MongoDateTimeOffsetLocalExpression local => Recurse(local.Operand),
            MongoCoalesceExpression coalesce => Recurse(coalesce.Left) || Recurse(coalesce.Right),
            MongoConditionalExpression conditional
                => AlwaysHasValue(
                       conditional.IfTrue, operand,
                       [.. nonNull, .. MongoAggregationExpressionRenderer.ProvenNonNullWhen(conditional.Test, true)])
                   && AlwaysHasValue(
                       conditional.IfFalse, operand,
                       [.. nonNull, .. MongoAggregationExpressionRenderer.ProvenNonNullWhen(conditional.Test, false)]),
            MongoSizeExpression or MongoFilteredSizeExpression => true,
            // `!x.Ref!.Active` is no test: it has the flag's value, if there is one.
            MongoUnaryExpression
                {
                    Operator: MongoUnaryOperator.Not,
                    Operand: MongoFieldExpression or MongoOuterFieldExpression or MongoElementRefExpression
                } negatedValue => Recurse(negatedValue.Operand),
            // A test answers true or false.
            MongoLookupNullCheckExpression or MongoBinaryExpression or MongoIndexHintExpression or MongoUnaryExpression { Operator: MongoUnaryOperator.Not } or MongoRegexExpression or MongoInExpression
                or MongoQuantifierExpression or MongoFieldPresenceExpression => true,
            _ => false
        };

        bool Recurse(MongoExpression inner)
            => AlwaysHasValue(inner, operand, nonNull);
    }

    // A property of a joined document that an enclosing test has found.
    private static bool IsFieldOfProvenDocument(IProperty property, string path, IReadOnlyList<MongoExpression> nonNull)
        => property.DeclaringType is IEntityType { BaseType: null } entityType
           && entityType.IsDocumentRoot()
           && nonNull.OfType<MongoLookupNullCheckExpression>()
               .Any(check => path == check.LookupAlias + "." + MongoExpressionTranslator.GetPropertyFieldPath(property));

    // Over a join, the operand's own fields are outer ones.
    private static bool IsStoredField(
        MongoExpression node, [NotNullWhen(true)] out IProperty? property, [NotNullWhen(true)] out string? path)
    {
        (property, path) = node switch
        {
            MongoFieldExpression field => (field.Property, field.ElementName),
            MongoOuterFieldExpression outer => (outer.Property, outer.ElementName),
            _ => default((IProperty?, string?))
        };

        return property is not null && path is not null;
    }

    // A property of the operand's own documents or of those that its SelectMany unwinds, which every row has: not of a joined or an owned document,
    // nor of a derived type.
    private static bool IsFieldOfEveryRow(MongoSelectDefinition operand, IProperty property, string path)
        => property.DeclaringType is IEntityType { BaseType: null } entityType
           && entityType.IsDocumentRoot()
           && path == MongoExpressionTranslator.GetPropertyFieldPath(property)
           || operand.IsPropertyOfUnwoundDocument(property, path);
}
