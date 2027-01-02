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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Populates <see cref="MongoSelectDefinition.Grouping"/> for a <c>GroupBy(key).Select(aggregate)</c> shape, emitting a native <c>$group</c>. The key is
/// parsed first (<see cref="TryBindGroupKey"/>, stashed on <see cref="MongoSelectDefinition.PendingGroupKey"/>), then the projection
/// (<see cref="TryBindGroupProjection"/>). Either returns <see langword="false"/> for a non-native shape.
/// </summary>
internal static partial class NativeGroupByBinder
{
    private const string GroupIdFieldName = "_id";

    // Join mode (GroupByJoinScope) and PriorRows are mutually exclusive: TranslateGroupBy sets the scope only when no operator before it gave rows of its own.
    private static MongoGroupElementTranslator CreateElementTranslator(MongoQueryExpression mongoQ)
        => new(
            mongoQ.Select.GroupedRootType ?? mongoQ.CollectionExpression.EntityType, mongoQ.Select.GroupByJoinScope, mongoQ.Select.PriorRows,
            elementIsInnerEntity: mongoQ.Select.HasPostJoinDistinct,
            joinedRows: mongoQ,
            referencedRows: mongoQ);

    // What a grouped lambda body binds against: its grouping parameter `g` (by identity), the parsed key parts that g.Key / g.Key.<Sub> read, the selector they
    // were parsed from, and the translator for per-element values. Built once per entry point; each operator on the groups rebinds only GroupingParameter.
    private readonly record struct GroupBindingScope(
        ParameterExpression GroupingParameter,
        IReadOnlyList<MongoGroupingKeyPart> KeyParts,
        LambdaExpression KeySelector,
        MongoGroupElementTranslator Translator)
    {
        // The paths of the objects in the key that are known not to be null where something is bound: after `Where(g => g.Key != null)`, or in a branch of `g.Key == null ? .. : ..`.
        public IReadOnlyList<string> PresentObjects { get; init; } = [];

        // What the filters ahead of the GroupBy say about each element.
        public IReadOnlyList<MongoExpression> ElementConditions { get; init; } = [];

        // The select that is grouped, for resolving what the key parts read of earlier stages.
        public required MongoSelectDefinition Select { get; init; }

        // A named (anonymous-type/DTO) key, even with one part; a scalar key has one unnamed part, a zero-part (new {}) key is neither. Not MongoGrouping.IsCompositeKey, which differs on zero parts.
        public bool IsComposite
            => KeyParts.Count != 0 && (KeyParts.Count > 1 || KeyParts[0].Name != null);

        // Adds the objects that aren't null if `test`, a condition on the group `groupingParameter`, is `value`.
        public GroupBindingScope WithPresentObjects(Expression test, bool value, ParameterExpression groupingParameter)
        {
            var present = FindPresentObjects(test, value, this with { GroupingParameter = groupingParameter }).ToList();
            return present.Count == 0 ? this : this with { PresentObjects = [..PresentObjects, ..present] };
        }
    }

    private static GroupBindingScope? TryCreateScope(MongoQueryExpression mongoQ, ParameterExpression groupingParameter)
        => mongoQ.Select is { PendingGroupKey: { } keyParts, PendingGroupKeySelector: { } keySelector }
            ? new GroupBindingScope(groupingParameter, keyParts, keySelector, CreateElementTranslator(mongoQ))
            {
                Select = mongoQ.Select,
                // Of a join, a set operation or an earlier stage, a field of the element can be another one than that of the filter.
                ElementConditions = mongoQ.Select is { GroupByJoinScope: null, UnwindSources.Count: 0, SetOperations.Count: 0, PriorRows.Count: 0 } select
                    ? select.PipelineOps.OfType<MongoMatchOp>().Select(match => match.Predicate).ToList()
                    : []
            }
            : null;

    // Registers the $lookups of the related collections that the grouping reads, and the grouped join chain's $lookup(s), once the grouping has fully bound: deferred to the commit point so a decline leaves the join an unconfirmed
    // candidate (Route stays NotTranslated). Skipped when an earlier operator already declined the query. The joins that start from the rows of a
    // SelectMany are among its sources, and are not confirmed.
    private static void ConfirmGroupByJoinScope(MongoQueryExpression mongoQ)
    {
        if (!mongoQ.Select.HasUnsupportedOperator)
            mongoQ.Select.PendingGroupLookups?.CommitTo(mongoQ);

        if (mongoQ.Select is { GroupByJoinScope: { } scope, HasUnsupportedOperator: false, UnwindSources.Count: 0 })
            NativeJoinScopeProjectionBinder.ConfirmEntireChain(mongoQ, scope);
    }

    /// <summary>Parses the <c>GroupBy</c> key selector into <see cref="MongoSelectDefinition.PendingGroupKey"/>: a scalar (unnamed) key, or a composite anonymous-type/DTO key whose parts carry member names. <see langword="false"/> (pending state unset) for an untranslatable key.</summary>
    internal static bool TryBindGroupKey(MongoQueryExpression mongoQ, LambdaExpression keySelector)
    {
        // `o.Id == 1 ? (object)o.Count : o.LongCount`: the server would put an equal int and long into one group.
        if (HasObjectStoredEqual(keySelector.Body))
            return false;

        var select = mongoQ.Select;
        // Not over the rows of a join.
        select.PendingGroupLookups = select.HasTerminalOperatorOverEntities || select.JoinScope is not null || mongoQ.Joins.Count > 0
            ? null
            : new PendingProjectionStaging();

        // A GroupBy over a prior finalized grouping resolves its key against that stage's flattened output alias, never the entity (DistinctAliasScope); the
        // handling of PriorRows lives in the MongoGroupElementTranslator constructor.
        var translator = CreateElementTranslator(mongoQ);

        var parts = new List<MongoGroupingKeyPart>();

        // A zero-argument new{} groups every row into one group. Match on Arguments.Count, not Members (null for every non-anonymous constructor too, which would
        // collapse a real constructor-based key `new OrderKey(o.Country, o.Year)` into one group).
        if (keySelector.Body is not NewExpression { Arguments.Count: 0 } && !TryBindKeyParts(keySelector.Body, name: null, translator, parts))
            return false;

        select.PendingGroupKey = parts;
        select.PendingGroupKeySelector = keySelector;
        // A refusal of the query names this.
        select.HasDistinctOfOwnedValues |= parts.Exists(part => IsKeyObject(part, out _));
        return true;
    }

    private static bool HasObjectStoredEqual(Expression key)
        => IsKeyConstruction(key, out var members)
            ? members.Any(m => HasObjectStoredEqual(m.Value))
            : key.Type == typeof(object) && StoredSerialization.CanBeStoredEqual(StoredSerialization.TypesOfObject(key));

    // A constructed key is grouped by its members, also those of a construction inside it, whose parts are named by their path (`Place.City`).
    private static bool TryBindKeyParts(Expression node, string? name, MongoGroupElementTranslator translator, List<MongoGroupingKeyPart> parts)
    {
        if (IsKeyConstruction(node, out var members))
            return members.All(m => TryBindKeyParts(m.Value, name is null ? m.MemberName : name + "." + m.MemberName, translator, parts));

        if (translator.TryTranslateObject(node, out var keyObject))
        {
            // A row of another type has no object, nor has one without the object, or the document, that it is in.
            parts.Add(
                new MongoGroupingKeyPart(
                    name, keyObject,
                    ThrowsOnNull: DowncastMemberFinder.Contains(node) || translator.ReadsThroughOptionalObject(node)
                                  || translator.MayReadAnUnmatchedJoinSide(node)));
            return true;
        }

        if (!TryBindKeyPartValue(node, translator, out var value, out var throwsOnNull))
            return false;

        var isValueOfNullable = IsNonNullableValueType(NativeSlotPopulator.UnwrapBoxingToObjectType(node))
                                && GroupNullableValueRewriter.Rewrite(node) is UnaryExpression { NodeType: ExpressionType.Convert, Operand.Type: var operandType }
                                && operandType.IsNullableValueType()
                                && MongoAggregationExpressionRenderer.MayBeNull(value);
        parts.Add(new MongoGroupingKeyPart(name, value, throwsOnNull, IsValueOfNullable: isValueOfNullable));
        return true;
    }

    /// <summary>
    /// Translates one GroupBy key (or composite key part) via <see cref="MongoGroupElementTranslator.TryTranslateValue"/> plus stricter checks. Rejects a
    /// <see cref="MongoDocumentConstructionExpression"/> (a single unnamed part the shaper can't read back into the DTO: <c>FormatException</c>) and probes
    /// <see cref="NativeSlotPopulator.TryProbeBareValueRenders"/>, since a translatable value can still throw at build time (a captured <see cref="Guid"/> parameter).
    /// </summary>
    private static bool TryBindKeyPartValue(
        Expression body, MongoGroupElementTranslator translator, [NotNullWhen(true)] out MongoExpression? result, out bool throwsOnNull)
    {
        result = null;
        throwsOnNull = false;

        if (!translator.TryTranslateKeyValue(body, out var translated)
            && !translator.TryTranslateTimeOfDay(body, out translated)
            && !translator.TryTranslateConstructedDate(body, out translated))
        {
            // A converted property groups by its stored values, and the key is read back through the property.
            if (!translator.TryTranslateField(body, out var stored) || ValuePropertyOf(stored, body.Type) is null)
                return false;

            translated = stored;
        }

        if (translated is MongoDocumentConstructionExpression)
            return false;

        if (!MongoAggregationExpressionRenderer.CanRender(translated))
            return false;

        // A non-nullable Length/IndexOf or date-part key over a possibly-null value groups its null rows under null, which a non-nullable read would take as 0 where EF
        // throws (EF-461). The key part is flagged so a direct key read throws on null (MongoProjection.ThrowsOnNull); where an operator may absorb the null, decline.
        var keyType = NativeSlotPopulator.UnwrapBoxingToObjectType(body);
        if (MongoAggregationExpressionRenderer.ReadsNullAsDefault(keyType, translated))
        {
            if (MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead(keyType, translated) != NonNullableValueRead.ThrowOnNull)
                return false;

            throwsOnNull = true;
        }

        // `GroupBy(o => Math.Max(o.Home.Number, 5))`: null for an order without a Home, which must not be read as a group of 0.
        throwsOnNull |= IsNonNullableValueType(keyType) && (translated is MongoUnaryExpression { Operator: MongoUnaryOperator.BitNot } || !IsPredicate(translated))
            && MongoAggregationExpressionRenderer.IsNullForMathOfOptionalObject(translated);

        if (MongoExpressionTranslator.MixesCharForms(translated)
            || !NativeSlotPopulator.TryProbeBareValueRenders(translated, NativeSlotPopulator.UnwrapBoxingToObjectType(body)))
            return false;

        // `GroupBy(a => ((Dog)a).Bark)`: a row that is not a Dog has no value, which must not be read as a second group of 0.
        if (IsNonNullableValueType(keyType) && DowncastMemberFinder.Contains(body))
        {
            if (translated is not MongoFieldExpression)
                return false;

            throwsOnNull = true;
        }

        // `GroupBy(o => o.Customer.Home.Zone)`: a customer without a Home has no value either. A bool is one: a comparison with null is false.
        var readsOptionalObject = translator.ReadsThroughOptionalObject(body);
        if (readsOptionalObject && IsNonNullableValueType(keyType) && !IsPredicate(translated))
        {
            if (AbsorbsNull(translated))
                return false;

            throwsOnNull = true;
        }

        // `Select(o => o.Customer.Rank).Distinct().GroupBy(x => x < 3)`: C# throws for an order without a customer. The key is read strictly (NullableCastFinder), but
        // here no null is left to throw for.
        if (IsPredicate(translated) ? translator.ReadsRowValueUnguarded(body) : AbsorbsNull(translated) && translator.ReadsRowValueStrictly(body))
            return false;

        // An unmatched outer row of a left join has no value for the inner side, so its _id part is missing/null, read back as default(T) for a non-nullable key
        // (an order-less owner silently becomes a 0 group, or merges with a real one). Decline; a nullable spelling ((decimal?)o.Total) groups it under null and stays
        // native. A key containing a condition over that side declines too: the value is missing but its CLR type non-nullable, so the renderer's null guard
        // (MayBeNull) can't see it and $expr's null ordering would decide the condition. Likewise a key computed by an operator that doesn't propagate the missing
        // value ((decimal?)Math.Max(o.Total, 7m): $max answers 7 where EF answers null).
        if ((IsNonNullableValueType(NativeSlotPopulator.UnwrapBoxingToObjectType(body)) || ConditionFinder.Contains(body))
            && translator.MayReadAnUnmatchedJoinSide(body))
            return false;

        if (translator.MayMiscomputeAnUnmatchedJoinSide(body, translated))
            return false;

        // A nullable key over that side ((decimal?)o.Total) keeps its CLR type only in the LINQ tree: the translated field is the non-nullable Total, which MayBeNull
        // can't see is missing for an unmatched row. Read it null-safe so the $group normalizes missing to null (MongoPipelineFactory.RenderCompositeKeyPart);
        // otherwise "_id.<Name>" is missing and `g.Key.T == null` is false.
        if (!MongoAggregationExpressionRenderer.MayBeNull(translated)
            && (translator.MayReadAnUnmatchedJoinSide(body) || readsOptionalObject && !IsNonNullableValueType(keyType)))
        {
            translated = translated is MongoFieldExpression field
                ? new MongoFieldExpression(field.Property, field.ElementName, nullSafe: true)
                : new MongoCoalesceExpression(translated, new MongoConstantExpression(null, forSerialization: null));
        }

        result = translated;
        return true;
    }

    /// <summary>
    /// Parses the <c>Select</c> result selector against the pending key, finalizing <see cref="MongoSelectDefinition.Grouping"/>. Each member (or the bare body)
    /// must be a key access (<c>g.Key</c> / <c>g.Key.&lt;Sub&gt;</c>), a supported aggregate over a translatable value, a list of the elements' values, or a
    /// construction or computation of these. <paramref name="bareLeafAlias"/> is <see cref="NativeProjectionBinder.SyntheticBareProjectionAlias"/> when the
    /// body was bare, else <see langword="null"/>.
    /// </summary>
    internal static bool TryBindGroupProjection(
        MongoQueryExpression mongoQ, LambdaExpression resultSelector, out string? bareLeafAlias)
    {
        bareLeafAlias = null;
        var select = mongoQ.Select;
        if (TryCreateScope(mongoQ, resultSelector.Parameters[0]) is not { } scope)
            return false;

        // A bare result selector has no member name, so it is projected under the reserved `_v` alias.
        // bareLeafAlias is set only once every guard below has admitted the body.
        var isBareBody = !resultSelector.Body.TryGetProjectionMembers(out var bindings, allowPositionalConstructorArguments: true);
        if (isBareBody)
        {
            bindings = [(NativeProjectionBinder.SyntheticBareProjectionAlias, resultSelector.Body)];
        }

        // The operators on the groups may read aggregates the Select doesn't project, which get accumulators of their own (also if the Select projects the same one).
        // An operator that isn't understood declines the query, but the Select still gets its shaper here
        // (without one the placeholder GroupByShaperExpression would reach the compiler).
        var groupOpsResolved = TryResolveGroupOps(mongoQ, scope, select.PendingGroupOps, out var groupOps, out var opAccumulators);
        if (!groupOpsResolved)
        {
            groupOps = [];
            opAccumulators = [];
            select.MarkNotNativelyRepresentable(
                    "An operator applied to the groups after the GroupBy projection can't be translated.");
        }

        // A filter applies to all that is read of the groups.
        foreach (var filter in select.PendingGroupOps.OfType<PendingGroupFilter>())
            scope = scope.WithPresentObjects(filter.Predicate.Body, true, filter.Predicate.Parameters[0]);

        // Each result member maps to a top-level output alias (key members read "_id" / "_id.<Name>", accumulators their own field), emitted as a trailing $project after $group so the shaper never reads a nested _id.
        var accumulators = new List<MongoGroupAccumulator>();
        var flatten = new List<MongoProjection>();
        var hasCaseMappedMember = false;
        var nestedAccumulatorCounter = 0;
        string NextOutputField() => $"_nestedAgg{nestedAccumulatorCounter++}";
        var clientMembers = new List<(string MemberName, Dictionary<Expression, string> Reads)>();
        var clientReadCounter = 0;
        string NextClientRead() => $"_cr{clientReadCounter++}";
        foreach (var (memberName, projectedValue) in bindings)
        {
            // A client case mapping (`g.Key.ToUpper()`) stages only its receiver; the shaper re-applies the call (BindGroupMember), since $toUpper/$toLower are ASCII-only.
            var valueExpr = NativeCaseMapping.PeelResultMemberCaseMapping(projectedValue);
            hasCaseMappedMember |= !ReferenceEquals(valueExpr, projectedValue);

            if (!TryBindGroupMemberValue(
                    mongoQ, valueExpr, memberName, scope, accumulators, NextOutputField, out var memberValue, out var throwsOnNull,
                    isResultMember: true))
            {
                if (!TryBindClientConditional(
                        mongoQ, valueExpr, memberName, scope, accumulators, NextOutputField, NextClientRead, flatten, out var reads))
                    return false;

                clientMembers.Add((memberName, reads));
                continue;
            }

            flatten.Add(
                new MongoProjection(
                    memberName, memberValue, ThrowsOnNull: throwsOnNull, ReadsValueOfNullable: ReadsValueOfNullable(valueExpr, scope),
                    ReadAsOtherType: AnyMember(
                        valueExpr, memberValue,
                        (source, value) => NativeSlotPopulator.UnwrapBoxingToObjectType(source).UnwrapNullableType() != value.Type.UnwrapNullableType()),
                    CastByReader: AnyMember(valueExpr, memberValue, IsCastByReader),
                    IsRow: isBareBody));
        }

        // An ordered First sorts the group's documents before the $group, which changes what every other order-sensitive accumulator sees: it is admitted only as
        // the grouping's sole accumulator, reading the group's first document as the whole row.
        var sortedFirst = accumulators.FirstOrDefault(a => a.SortBy != null);
        var groupsToWholeDocument = isBareBody
                                    && accumulators is [{ Operator: "$first", Operand: MongoElementRefExpression { Path: MongoElementRefExpression.WholeRootDocumentPath } }]
                                    && flatten is [{ Expression: MongoElementRefExpression { Path: not null } }];
        if (sortedFirst != null
            && (!groupsToWholeDocument || opAccumulators.Count > 0))
            return false;

        // A whole-document accumulator is read back as an entity only through the plain entity shaper (GroupsToWholeDocument). Beside other members
        // (`new { Entity = g.First(), N = g.Count() }`) it would be read through a generic alias serializer, ignoring element-name mappings and value converters.
        if (!groupsToWholeDocument
            && accumulators.Concat(opAccumulators).Any(
                a => a is { Operator: "$first", Operand: MongoElementRefExpression { Path: MongoElementRefExpression.WholeRootDocumentPath } }))
            return false;

        if (!groupOpsResolved && clientMembers.Count > 0)
            return false;

        select.Grouping = new MongoGrouping(scope.KeyParts, [..opAccumulators, ..accumulators]);
        select.GroupFirstSort = sortedFirst?.SortBy is { } sortBy ? new MongoSortOp(sortBy) : null;
        select.SetGroupOps(groupOps);
        // The Select's one value is the group's whole first document (`g.First()`, `$first: "$$ROOT"`): the lowerer replaces the root with it, so the
        // rows are plain entities and there is nothing to flatten.
        select.GroupsToWholeDocument = groupsToWholeDocument;
        mongoQ.DropsOwnedIncludes |= groupsToWholeDocument
            && MongoExpressionTranslator.Unwrap(resultSelector.Body) is MethodCallExpression { Arguments: [var firstSource, ..] }
            && !ReferenceEquals(WithoutOwnedIncludes(firstSource), firstSource);
        if (!groupsToWholeDocument)
        {
            foreach (var projection in flatten)
                select.AddProjection(projection);
        }

        foreach (var (memberName, reads) in clientMembers)
            select.AddJoinedClientMember(memberName, reads);

        if (hasCaseMappedMember)
            select.HasClientCaseMappingProjectionLeaf = true;
        if (isBareBody && !groupsToWholeDocument)
            bareLeafAlias = NativeProjectionBinder.SyntheticBareProjectionAlias;
        ConfirmGroupByJoinScope(mongoQ);
        return true;
    }

    // The flattening read of a key or a member of it. A whole constructed key is normally lifted as one sub-document and read through the key type's class map. That
    // ignores what is configured for the properties (a converter, a DateTimeKind), knows no type for an `object`, and names elements by its own rules (`Id` is `_id`),
    // so where it would make a difference, and for a constructor or a construction inside the key, it is rebuilt as a construction whose members are read one by one.
    private static MongoExpression ReadKeyMember(MongoSelectDefinition select, string path, Expression source, GroupBindingScope scope)
    {
        if (!IsKeyConstruction(source, out var members))
            return ReadKeyPart(path, source.Type, scope);

        if (source is not NewExpression { Members: null }
            && members.All(m => m.Value.Type != typeof(object)
                                && FindKeyPart(path + "." + m.MemberName, scope) is { } part
                                && !NativeDateTimeKindReadBack.IsKindSensitiveKeyPart(select, part.FieldRef)
                                && (ValuePropertyOf(part.FieldRef, part.FieldRef.Type) is not { } property
                                    || StoredSerialization.IsReadByType(property)))
            && Serializers.BsonSerializerFactory.ReadsMembersFromElementsOfTheirOwnNames(source.Type, members.Select(m => m.MemberName)))
            return new MongoElementRefExpression(path, source.Type);

        return new MongoDocumentConstructionExpression(
            source, members.Select(m => (m.MemberName, ReadKeyMember(select, path + "." + m.MemberName, m.Value, scope))).ToList(),
            members.Where(m => ReadsValueOfNullable(m.Value, scope)).Select(m => m.MemberName).ToList());
    }

    // A conditional over constructions that can't be read back whole (a class map reads `Id` from `_id`): the shaper evaluates it. Its test is projected
    // under the member's name, and each key or aggregate a branch reads under a `_cr<N>` name. Every row projects them, whichever branch it takes,
    // so a branch may read nothing that is computed on the server or that can throw.
    private static bool TryBindClientConditional(
        MongoQueryExpression mongoQ,
        Expression value,
        string memberName,
        GroupBindingScope scope,
        List<MongoGroupAccumulator> accumulators,
        Func<string> nextOutputField,
        Func<string> nextClientRead,
        List<MongoProjection> flatten,
        [NotNullWhen(true)] out Dictionary<Expression, string>? reads)
    {
        reads = null;
        if (MongoExpressionTranslator.Unwrap(value) is not ConditionalExpression conditional)
            return false;

        if (!TryBindGroupMemberValue(mongoQ, conditional.Test, memberName, scope, accumulators, nextOutputField, out var test, out var testThrows)
            || testThrows)
            return false;

        var staged = new Dictionary<Expression, string>(ReferenceEqualityComparer.Instance) { [conditional.Test] = memberName };
        var projections = new List<MongoProjection> { new(memberName, test) };
        if (!TryStage(conditional.IfTrue) || !TryStage(conditional.IfFalse))
            return false;

        flatten.AddRange(projections);
        reads = staged;
        return true;

        bool TryStage(Expression node)
        {
            if (!node.ReferencesParameter(scope.GroupingParameter))
                return true;

            switch (node)
            {
                case NewExpression { Members: not null } anonymous:
                    return anonymous.Arguments.All(TryStage);

                case MemberInitExpression { NewExpression: var construction, Bindings: var bindings }
                    when !construction.ReferencesParameter(scope.GroupingParameter):
                    return bindings.All(b => b is MemberAssignment assignment && TryStage(assignment.Expression));

                // The shaper casts, in the branch that is taken.
                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Operand: var number } when IsTruncated(node):
                    return TryStage(number);

                // `(object)g.Key`: read as what it is.
                case UnaryExpression { NodeType: ExpressionType.Convert, Operand: { Type.IsValueType: false } value } when node.Type.IsAssignableFrom(value.Type):
                    return TryStage(value);

                // It throws for a null, and only in that branch.
                case MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullable } when Nullable.GetUnderlyingType(nullable.Type) is not null:
                    return TryStage(nullable);
            }

            var alias = nextClientRead();
            if (!TryBindGroupMemberValue(mongoQ, node, alias, scope, accumulators, nextOutputField, out var read, out var throws)
                || throws
                // A key that is made of its members is read member by member.
                || read is not (MongoElementRefExpression or MongoDocumentConstructionExpression)
                || read is MongoDocumentConstructionExpression && !TryResolveKeyAccess(MongoExpressionTranslator.Unwrap(node), scope, out _, out _))
                return false;

            projections.Add(new MongoProjection(alias, read, ReadsValueOfNullable: ReadsValueOfNullable(node, scope)));
            staged.TryAdd(node, alias);
            return true;
        }
    }

    // One grouped result member's value, tried in order as: a key read ("_id" / "_id.<Name>"); an accumulator (field `accumulatorOutputField`, added to `accumulators`);
    // a nested construction; a computation over keys and aggregates. A null `accumulatorOutputField` takes the next synthetic name. A ternary/coalesce over
    // constructions is read back whole by alias (NativeProjectionBinder.IsMisreadWholeValueLeaf).
    private static bool TryBindGroupMemberValue(
        MongoQueryExpression mongoQ,
        Expression value,
        string? accumulatorOutputField,
        GroupBindingScope scope,
        List<MongoGroupAccumulator> accumulators,
        Func<string> nextOutputField,
        [NotNullWhen(true)] out MongoExpression? result,
        out bool throwsOnNull,
        bool isResultMember = false)
    {
        result = null;
        throwsOnNull = false;
        value = GroupNullableValueRewriter.Rewrite(value);

        // The reader would be asked for an int where a double is. It can still make one of a whole or converted number that the server can't convert,
        // but doesn't know of a cast before the last: `(double)(int)g.Key`.
        if (IsTruncated(value))
        {
            var type = NativeSlotPopulator.UnwrapBoxingToObjectType(value);
            // Boxed, it would be read as the number that the server makes.
            if (value.Type == typeof(object) && MongoConvertExpression.ToOperatorFor(type) is null)
                return false;

            if (TryTranslateGroupComputation(mongoQ, AsServerNumber(value), scope, accumulators, nextOutputField, out result, out throwsOnNull))
            {
                // A construction reads its member as this type before it casts, and so sees the null.
                if (result is MongoConvertExpression number && type.IsNullableType())
                    result = new MongoConvertExpression(number.Operand, number.Type.MakeNullable());

                return true;
            }

            if (!IsWholeNumber(type))
                return false;
        }

        if (TryResolveKeyAccess(MongoExpressionTranslator.Unwrap(value), scope, out var keyPath, out var keySource))
        {
            // An object of the key has the form in which it is compared, from which none is made.
            if (HoldsKeyObject(keyPath, scope))
                return false;

            // Only a read of the throwing part itself can throw; a construction's members can't.
            if (IsKeyConstruction(keySource, out _))
            {
                if (scope.KeyParts.Any(p => p.ThrowsOnNull))
                    return false;
            }
            else
            {
                throwsOnNull = FindKeyPart(keyPath, scope) is { ThrowsOnNull: true } || ReadsValueOfOptionalKeyObject(keyPath, keySource.Type, scope);
            }

            result = ReadKeyMember(mongoQ.Select, keyPath, keySource, scope);
            return true;
        }

        // "_id" already holds the key, so an aggregate that is projected as `_id` is accumulated under another name.
        var outputField = accumulatorOutputField is null or GroupIdFieldName ? nextOutputField() : accumulatorOutputField;
        if (TryBindAccumulator(value, outputField, scope, out var acc, out var flattenRead)
            || TryBindPushAccumulator(value, outputField, scope, out acc, out flattenRead))
        {
            accumulators.Add(acc);
            result = flattenRead;
            // An accumulator whose all-null group must throw rather than read 0 is flagged like a throwing key read.
            throwsOnNull = MongoAggregationExpressionRenderer.ReadsNullAsDefault(NativeSlotPopulator.UnwrapBoxingToObjectType(value), flattenRead);
            return true;
        }

        if (TryBindGroupList(mongoQ, value, scope, accumulators, nextOutputField, allowEntities: isResultMember, out var list))
        {
            result = list;
            return true;
        }

        if (TryBindNestedGroupProjectionConstruction(mongoQ, value, scope, accumulators, nextOutputField, out var construction))
        {
            result = construction;
            return true;
        }

        return TryTranslateGroupComputation(mongoQ, value, scope, accumulators, nextOutputField, out result, out throwsOnNull);
    }

    // A nested construction as a member value: each member goes through the same key/accumulator/computed dispatch (TryBindGroupMemberValue), recursing for deeper
    // nesting. Accumulators can only run in $group, so each gets its own top-level field in the shared `accumulators` list, under a synthetic name (a user member
    // literally named `_nestedAgg1` fails loudly with a duplicate-element error). A decline declines the whole query.
    private static bool TryBindNestedGroupProjectionConstruction(
        MongoQueryExpression mongoQ,
        Expression expr,
        GroupBindingScope scope,
        List<MongoGroupAccumulator> accumulators,
        Func<string> nextOutputField,
        [NotNullWhen(true)] out MongoDocumentConstructionExpression? result)
    {
        result = null;
        expr = MongoExpressionTranslator.Unwrap(expr);

        if (!expr.TryGetProjectionMembers(out var nestedMembers))
            return false;

        var translatedMembers = new List<(string, MongoExpression)>();
        var valuesOfNullable = new List<string>();
        foreach (var (nestedMemberName, nestedValue) in nestedMembers)
        {
            // A nested member is read by the construction's class map, which cannot make a null group throw.
            if (!TryBindGroupMemberValue(
                    mongoQ, nestedValue, accumulatorOutputField: null, scope, accumulators, nextOutputField, out var translated, out var throwsOnNull)
                || throwsOnNull)
                return false;

            if (ReadsValueOfNullable(nestedValue, scope))
                valuesOfNullable.Add(nestedMemberName);

            translatedMembers.Add((nestedMemberName, translated));
        }

        result = new MongoDocumentConstructionExpression(expr, translatedMembers, valuesOfNullable);
        return true;
    }

    // Peels OrderBy/OrderByDescending/ThenBy/ThenByDescending calls off `source` until the grouping parameter, translating each key over the group's documents.
    // A later OrderBy replaces earlier orderings, so the walk (outermost first) stops at the first OrderBy. Keys must translate to default-serialized values
    // that sort in CLR order, since the sort runs on stored values.
    private static bool TryBindOrderedGroupSource(
        Expression source, GroupBindingScope scope, [NotNullWhen(true)] out IReadOnlyList<MongoOrdering>? orderings)
    {
        orderings = null;
        var collected = new List<MongoOrdering>();
        var current = MongoExpressionTranslator.Unwrap(source);
        while (true)
        {
            if (current is not MethodCallExpression { Arguments.Count: 2 } orderCall
                || orderCall.Method.DeclaringType != typeof(Queryable)
                || orderCall.Method.Name is not (nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)
                    or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending))
                || orderCall.Arguments[1].UnwrapLambdaFromQuote() is not { } keySelector
                || keySelector.Body.ReferencesParameter(scope.GroupingParameter)
                || !scope.Translator.TryTranslateValue(keySelector.Body, out var key)
                || key is not MongoFieldExpression)
            {
                return false;
            }

            collected.Insert(0, new MongoOrdering(
                key, orderCall.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.ThenBy)));

            var isLeadingOrdering = orderCall.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending);
            if (!IsGroupingSource(orderCall.Arguments[0], scope.GroupingParameter))
            {
                if (isLeadingOrdering)
                    return false;

                current = MongoExpressionTranslator.Unwrap(orderCall.Arguments[0]);
                continue;
            }

            if (!isLeadingOrdering)
                return false;

            // A repeated field (`OrderBy(a).ThenByDescending(a)`) keeps its first direction: $sort's document form cannot hold a name twice (cf. MongoSelectDefinition.AppendThenBy).
            var distinct = new List<MongoOrdering>(collected.Count);
            foreach (var ordering in collected)
            {
                if (!distinct.Any(o => ((MongoFieldExpression)o.KeySelector).ElementName == ((MongoFieldExpression)ordering.KeySelector).ElementName))
                    distinct.Add(ordering);
            }

            orderings = distinct;
            return true;
        }
    }

    // g.Count()/g.LongCount() -> $sum: 1; g.Sum/Average/Min/Max(x => ...) -> the operator over the translated operand. The aggregate's source must be the grouping
    // parameter itself: binding a correlated subquery (`Customers.Where(c => c.CustomerID == g.Key).Count()`) as an accumulator would silently return the group's row count.
    private static bool TryBindAccumulator(
        Expression expr,
        string outputField,
        GroupBindingScope scope,
        [NotNullWhen(true)] out MongoGroupAccumulator? accumulator,
        [NotNullWhen(true)] out MongoExpression? flattenRead)
    {
        accumulator = null;
        flattenRead = null;

        // "_id" already holds the key, so an accumulator output named "_id" would duplicate it and throw at build; decline (a key member aliased "_id" doesn't reach here).
        if (outputField == GroupIdFieldName)
            return false;

        if (MongoExpressionTranslator.Unwrap(expr) is not MethodCallExpression call)
            return false;

        if (CountsNullOfNullableAsValue(call, scope))
            return false;

        // g.Select(e => e.Field).Distinct().<Op>(): its source isn't g, so try it before the IsGroupingSource guard.
        if (TryBindDistinctAccumulator(call, outputField, scope, out accumulator, out flattenRead))
            return true;

        // A selector-less aggregate over a key+elementSelector GroupBy arrives as `g.Select(elementSelector).Sum()`: an ordinary accumulator over the selected field.
        if (TryBindElementSelectedAccumulator(call, outputField, scope, out accumulator, out flattenRead))
            return true;

        if (TryBindFilteredAccumulator(call, outputField, scope, out accumulator, out flattenRead))
            return true;

        if (TryBindFirstValueAccumulator(call, outputField, scope, out accumulator, out flattenRead))
            return true;

        // g.OrderBy(k)[.ThenBy(..)].First() / .FirstOrDefault() over the grouped root entity: the documents are sorted before the $group, so $first: "$$ROOT" is
        // the group's first in that order. (EF11 rewrites MinBy/MaxBy to OrderBy(k)/OrderByDescending(k).First().) The sort is carried on the accumulator.
        if (call.Arguments.Count == 1
            && (call.Method.DeclaringType == typeof(Queryable) || call.Method.DeclaringType == typeof(Enumerable))
            && call.Method.Name is nameof(Queryable.First) or nameof(Queryable.FirstOrDefault)
            && !scope.Translator.IsJoinScoped
            && call.Method.ReturnType == scope.Translator.RootClrType
            && TryBindOrderedGroupSource(WithoutOwnedIncludes(call.Arguments[0]), scope, out var sortBy))
        {
            accumulator = new MongoGroupAccumulator(
                outputField, "$first",
                new MongoElementRefExpression(MongoElementRefExpression.WholeRootDocumentPath, call.Method.ReturnType),
                sortBy);
            flattenRead = new MongoElementRefExpression(outputField, call.Method.ReturnType);
            return true;
        }

        if (call.Arguments.Count == 0 || !IsGroupingSource(WithoutOwnedIncludes(call.Arguments[0]), scope.GroupingParameter))
            return false;

        // g.Count()/g.LongCount() -> $sum: 1 (EF lowers to the Queryable form over g.AsQueryable(); the Enumerable form is accepted too).
        if (IsCountWithoutPredicate(call.Method) && call.Arguments.Count == 1)
        {
            accumulator = new MongoGroupAccumulator(outputField, "$sum", null);
            flattenRead = new MongoElementRefExpression(outputField, call.Method.ReturnType);
            return true;
        }

        if (call.Arguments.Count == 2 && MongoExpressionTranslator.IsCanonicalCountWithPredicate(call.Method)
            && call.Arguments[1].UnwrapLambdaFromQuote() is { } countPred
            && TryTranslateAccumulatorCondition(countPred, scope, out var countCond))
        {
            accumulator = CountWhereAccumulator(outputField, countCond);
            flattenRead = new MongoElementRefExpression(outputField, call.Method.ReturnType);
            return true;
        }

        // g.First() / g.FirstOrDefault() over the grouped root entity: the group's first whole document ($first: "$$ROOT"), read back as an entity.
        if (call.Arguments.Count == 1
            && (call.Method.DeclaringType == typeof(Queryable) || call.Method.DeclaringType == typeof(Enumerable))
            && call.Method.Name is nameof(Queryable.First) or nameof(Queryable.FirstOrDefault)
            && !scope.Translator.IsJoinScoped
            && call.Method.ReturnType == scope.Translator.RootClrType)
        {
            accumulator = new MongoGroupAccumulator(
                outputField, "$first",
                new MongoElementRefExpression(MongoElementRefExpression.WholeRootDocumentPath, call.Method.ReturnType));
            flattenRead = new MongoElementRefExpression(outputField, call.Method.ReturnType);
            return true;
        }

        var op = MapSelectorAccumulatorOperator(call.Method);
        if (op is null || call.Arguments.Count != 2)
            return false;


        // Any translatable selector value; TryTranslateValue requires default serialization, so a value-converted member declines rather than aggregating the raw stored value.
        // EF inlines a GroupBy(key, elementSelector)'s element selector into this lambda.
        if (call.Arguments[1].UnwrapLambdaFromQuote() is not { } selector)
            return false;

        if (!TryTranslateAccumulatorOperand(op, ref selector, scope, out var operand))
            return false; // untranslatable selector shape (e.g. a correlated method call)

        if (ReducesPossiblyUnmatchedJoinSideToDefault(op, call.Method.ReturnType, selector.Body, operand, scope.Translator, out var readsStrictly)
            || op is "$min" or "$max" && StoredOrdering.IsTimeSpanText(operand))
            return false;

        accumulator = new MongoGroupAccumulator(outputField, op, ExactDecimal.EnsureReduced(op, operand, call.Method.ReturnType));
        // $min/$max pass a stored value on, so what reads it, a later Max included, needs the property's serializer (an enum).
        flattenRead = new MongoElementRefExpression(
            outputField, call.Method.ReturnType,
            valueProperty: op is "$min" or "$max" ? ValuePropertyOf(operand, call.Method.ReturnType) : null,
            throwsOnNull: readsStrictly, computedTime: MongoDatePartExpression.ComputedTimeOf(operand)) { CharForm = MongoExpressionTranslator.CharFormOf(operand) };
        return true;
    }

    // What an accumulator reads of an element. The key in it (`g.Max(e => g.Key)`, `g.Sum(e => g.Key == "US" ? e.Amount : 0)`) is the key selector's value for that
    // element, never "_id": the accumulators run in the same $group that produces it.
    private static bool TryTranslateAccumulatorOperand(
        string op, ref LambdaExpression selector, GroupBindingScope scope, [NotNullWhen(true)] out MongoExpression? operand)
    {
        selector = ReplaceKeyInElementLambda(selector, scope);
        operand = null;
        if (selector.Body.ReferencesParameter(scope.GroupingParameter))
            return false;

        if (scope.Translator.TryTranslateValue(selector.Body, out operand))
            return true;

        // A property that isn't stored as its CLR value.
        if (!scope.Translator.TryTranslateField(selector.Body, out var stored))
            return false;

        // $min and $max pass on a stored value, which is read back through the property (`g.Max(e => e.Duration)` over ticks).
        if (op is "$min" or "$max"
            && StoredOrdering.PreservesClrOrderingForAggregateAndSort(stored.Property)
            && ValuePropertyOf(stored, selector.Body.Type) is not null)
        {
            operand = stored;
            return true;
        }

        // A sum has the type of what it adds up.
        if (MongoExpressionTranslator.IsStoredNumberField(stored) && stored.Type.UnwrapNullableType() == selector.Body.Type.UnwrapNullableType())
        {
            operand = new MongoConvertExpression(stored, stored.Type);
            return true;
        }

        return false;
    }

    /// <summary>
    /// A list projection member, <c>g.Select(e =&gt; e.X).ToList()</c> / <c>.ToArray()</c> (EF: <c>Enumerable.ToList(Queryable.Select(g.AsQueryable(), selector))</c>), bound
    /// as a <c>$push</c> accumulator read back as <c>List&lt;T&gt;</c>/<c>T[]</c>. Projection members only: a list isn't a sort key or HAVING operand.
    /// </summary>
    /// <remarks>
    /// Element order is the <c>$group</c>'s input order, unspecified without a prior sort. Declines:
    /// <list type="bullet">
    /// <item>A non-scalar element type (whole entity, owned or anonymous type). Lists of whole entities and of objects made from the elements are bound by
    /// <c>TryBindGroupList</c> instead.</item>
    /// <item>An untranslatable selector, including a value-converted or non-default-represented property (the list's generic CLR readback needs default serialization).</item>
    /// <item>A <c>DateTime</c> element that isn't a plain field with no configured <c>DateTimeKind</c> (see the inline comment).</item>
    /// <item>A non-nullable element (or one containing a condition) that may read an unmatched left-outer join side: its value is missing, so there is no correct element to push.</item>
    /// </list>
    /// A bare <c>$push</c> skips an element whose value is missing (measured: <c>{$push: "$F"}</c> over F = 1, null, missing is <c>[1, null]</c>), while C# yields
    /// <c>null</c> for both, so a nullable or reference-typed element is read null-safe (<c>$ifNull: [operand, null]</c>), decided from the LINQ element type: over a left
    /// join, <c>(decimal?)x.Total</c> translates to the non-nullable <c>Total</c> field, missing for an unmatched row.
    /// </remarks>
    private static bool TryBindPushAccumulator(
        Expression expr,
        string outputField,
        GroupBindingScope scope,
        [NotNullWhen(true)] out MongoGroupAccumulator? accumulator,
        [NotNullWhen(true)] out MongoExpression? flattenRead)
    {
        accumulator = null;
        flattenRead = null;

        if (outputField == GroupIdFieldName)
            return false;

        if (MongoExpressionTranslator.Unwrap(expr) is not MethodCallExpression { Method.IsGenericMethod: true, Arguments.Count: 1 } call)
            return false;

        var definition = call.Method.GetGenericMethodDefinition();
        if (definition != EnumerableMethods.ToList && definition != EnumerableMethods.ToArray)
            return false;

        if (MongoExpressionTranslator.Unwrap(call.Arguments[0]) is not MethodCallExpression { Method.IsGenericMethod: true, Arguments.Count: 2 } selectCall
            || (selectCall.Method.GetGenericMethodDefinition() != QueryableMethods.Select
                && selectCall.Method.GetGenericMethodDefinition() != EnumerableMethods.Select)
            || !IsGroupingSource(selectCall.Arguments[0], scope.GroupingParameter)
            || selectCall.Arguments[1].UnwrapLambdaFromQuote() is not { } selector)
            return false;

        var elementType = selector.ReturnType;
        if (!IsPushableScalarElementType(elementType))
            return false;

        // The elements are not there for the client to compare.
        if (!TryTranslateAccumulatorOperand("$push", ref selector, scope, out var operand)
            || MongoExpressionTranslator.ComparesUnlikeClient(operand))
            return false;

        // The list's generic DateTime readback is the serializer of a property with no configured DateTimeKind; a HasDateTimeKind property reads back differently (Local
        // silently became Utc) and a computed date has no property to ask, so a DateTime element must be a plain default-kind field.
        if ((Nullable.GetUnderlyingType(elementType) ?? elementType) == typeof(DateTime)
            && !(operand is MongoFieldExpression dateField && dateField.Property.GetDateTimeKind() == DateTimeKind.Unspecified))
            return false;

        if ((IsNonNullableValueType(elementType) || ConditionFinder.Contains(selector.Body))
            && scope.Translator.MayReadAnUnmatchedJoinSide(selector.Body)
            || IsNonNullableValueType(elementType) && scope.Translator.ReadsThroughOptionalObject(selector.Body))
            return false;

        // A non-nullable Length/IndexOf element over a possibly-null string would push its null, read back as 0.
        if (MongoAggregationExpressionRenderer.ReadsNullAsDefault(elementType, operand))
            return false;

        if (scope.Translator.MayMiscomputeAnUnmatchedJoinSide(selector.Body, operand))
            return false;

        // A non-nullable element keeps the bare operand, so a missing value (malformed document) is skipped.
        if (!IsNonNullableValueType(elementType))
            operand = ReadNullSafe(operand);
        // `(double)x.Big`: the cast would make a null of it.
        else if (operand is MongoConvertExpression { Operand: MongoFieldExpression uncast } && MongoExpressionTranslator.IsLongToDouble(uncast.Type.UnwrapNullableType(), operand.Type))
            operand = new MongoConditionalExpression(
                new MongoFieldPresenceExpression(uncast.ElementName, MongoFieldPresence.Exists, pathMayBeArray: false), operand,
                new MongoElementRefExpression(MongoElementRefExpression.RemoveSentinelPath, operand.Type));

        accumulator = new MongoGroupAccumulator(outputField, "$push", operand);
        flattenRead = new MongoElementRefExpression(outputField, call.Method.ReturnType);
        return true;
    }

    // Scalar element types whose generic CLR serializer (BsonSerializerFactory.CreateTypeSerializer, used to read the pushed list back) reproduces a default-serialized
    // property's stored form; anything else (entity, other class/struct) declines.
    internal static bool IsPushableScalarElementType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(string) || type == typeof(bool) || type == typeof(byte) || type == typeof(short)
               || type == typeof(int) || type == typeof(long) || type == typeof(float) || type == typeof(double)
               || type == typeof(decimal) || type == typeof(DateTime) || type == typeof(global::MongoDB.Bson.ObjectId)
               || type.IsEnum;
    }

    // Over a left join, an unmatched outer row has no value for the inner side. Declines an accumulator operand reading that side when:
    // - it's $min/$max/$avg with a non-nullable result: an all-unmatched group reduces to null, read back as default(T) (a plausible, wrong 0) while LINQ throws
    //   (as TryBindFilteredAccumulator does for an all-removed group); $sum's 0 matches EF;
    // - it contains a condition (g.Sum(x => x.Total < 15 ? 1 : 0)): $expr orders null below every value, so `null < 15` is true where EF's null semantics make it
    //   false. Structural, not per operator;
    // - it's computed by an operator that doesn't propagate the missing value ((decimal?)Math.Max(x.Total, 7m): $max answers 7, EF null). See
    //   MongoGroupElementTranslator.MayMiscomputeAnUnmatchedJoinSide.
    //
    // readsStrictly: the accumulator is not declined although its all-null group reduces to null, because the operand is a bare leaf under an optional complex property
    // and the group output is flagged to throw on null (MongoElementRefExpression.ThrowsOnNull), as the terminal Min/Max/Average over it already do (#73).
    private static bool ReducesPossiblyUnmatchedJoinSideToDefault(
        string op, Type resultType, Expression operandBody, MongoExpression operand, MongoGroupElementTranslator translator, out bool readsStrictly)
    {
        readsStrictly = false;
        if ((((op is "$min" or "$max" or "$avg" && IsNonNullableValueType(resultType))
                 || ConditionFinder.Contains(operandBody))
                && translator.MayReadAnUnmatchedJoinSide(operandBody))
            || translator.MayMiscomputeAnUnmatchedJoinSide(operandBody, operand))
        {
            return true;
        }

        // Of the rows of a Distinct. The null itself is read strictly (NullableCastFinder).
        if (translator.ReadsBareRowStrictly(operandBody)
            || AbsorbsNull(operand) && translator.ReadsRowValueStrictly(operandBody)
            || ConditionFinder.Contains(operandBody) && translator.ReadsRowValueUnguarded(operandBody))
            return true;

        // `g.Max(a => ((Dog)a).Bark)`: a group without a Dog has no value, which must not be read as 0. Only a bare member is known to pass the null on.
        if (op is "$min" or "$max" or "$avg" && IsNonNullableValueType(resultType) && DowncastMemberFinder.Contains(operandBody))
        {
            readsStrictly = MemberOwnerType.StripCasts(operandBody).TryGetMemberOrEFProperty(out _, out _)
                            && operand is MongoFieldExpression or MongoConditionalExpression;
            return !readsStrictly;
        }

        // `g.Max(x => x.Customer.Home.Zone)`, where no customer of the group has a Home.
        if (op is "$min" or "$max" or "$avg" && IsNonNullableValueType(resultType) && translator.ReadsThroughOptionalObject(operandBody))
        {
            readsStrictly = !AbsorbsNull(operand);
            return !readsStrictly;
        }

        // Not only over a join: a non-nullable $min/$max/$avg of a Length/IndexOf over a possibly-null string reduces an all-null group to null, read back as 0
        // (MayBeNullBehindNonNullableType). $sum skips a null as EF does.
        if (op is not ("$min" or "$max" or "$avg") || !MongoAggregationExpressionRenderer.ReadsNullAsDefault(resultType, operand))
            return false;

        // A bare field is possibly null here only through an optional complex parent (a missing parent leaves it MISSING), which nothing absorbs: the null group is read strictly.
        // So is one that has no row with a related document (`g.Max(c => c.Orders.Max(o => o.Total))`).
        readsStrictly = operand is MongoFieldExpression && MongoAggregationExpressionRenderer.ReadsThroughOptionalComplexParent(operand)
                        || operand.AnyNode(node => node is MongoArrayReduceExpression or MongoMappedArrayReduceExpression)
                        && MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead(resultType, operand) == NonNullableValueRead.ThrowOnNull;
        return !readsStrictly;
    }

    // Whether a non-nullable value can be missing because its document or the object it is in is not there.
    private static bool MayReadAMissingValue(Expression body, MongoGroupElementTranslator translator)
        => translator.MayReadAnUnmatchedJoinSide(body) || translator.ReadsThroughOptionalObject(body);

    private static bool IsPredicate(MongoExpression value)
        => value is MongoBinaryExpression { IsArithmetic: false } or MongoUnaryExpression or MongoInExpression or MongoRegexExpression;

    // Whether a value can come from something else where a part of it is null: `Math.Max(null, 1)`.
    private static bool AbsorbsNull(MongoExpression value)
        => value switch
        {
            MongoConditionalExpression conditional => AbsorbsNull(conditional.IfTrue) || AbsorbsNull(conditional.IfFalse),
            _ => !MongoGroupElementTranslator.PropagatesMissingAsNull(value)
        };

    // Finds a row cast to a derived type (`((Dog)a).Bark`) anywhere in a key.
    private sealed class DowncastMemberFinder : ExpressionVisitor
    {
        private bool _found;

        internal static bool Contains(Expression body)
        {
            var finder = new DowncastMemberFinder();
            finder.Visit(body);
            return finder._found;
        }

        protected override Expression VisitUnary(UnaryExpression node)
        {
            _found |= !node.Type.IsValueType
                      && MemberOwnerType.IsDowncast(node, out var operand, out _)
                      && operand is ParameterExpression or MemberExpression;
            return base.VisitUnary(node);
        }
    }

    // Finds a condition (ternary, comparison, logical operator or negation) anywhere in an operand.
    private sealed class ConditionFinder : ExpressionVisitor
    {
        private bool _found;

        internal static bool Contains(Expression body)
        {
            var finder = new ConditionFinder();
            finder.Visit(body);
            return finder._found;
        }

        public override Expression? Visit(Expression? node)
        {
            if (_found || node is null)
                return node;

            if (node.NodeType is ExpressionType.Conditional or ExpressionType.Equal or ExpressionType.NotEqual
                or ExpressionType.LessThan or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan
                or ExpressionType.GreaterThanOrEqual or ExpressionType.AndAlso or ExpressionType.OrElse
                or ExpressionType.Not)
            {
                _found = true;
                return node;
            }

            return base.Visit(node);
        }
    }

    // A null read back for a non-nullable value type must not be silently defaulted.
    private static bool IsNonNullableValueType(Type type) => type.IsValueType && Nullable.GetUnderlyingType(type) is null;

    /// <summary>
    /// Translates a per-element accumulator condition (<c>g.Count(pred)</c>, <c>g.Where(pred).Op(...)</c>), which may read the key as well as the element.
    /// </summary>
    private static bool TryTranslateAccumulatorCondition(
        LambdaExpression predicate,
        GroupBindingScope scope,
        [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        predicate = ReplaceKeyInElementLambda(predicate, scope);

        // What is left of `g` (`o => o.Amount > g.Count()`) declines: the ordinary translator resolves members by name against the entity.
        if (predicate.Body.ReferencesParameter(scope.GroupingParameter)
            || !scope.Translator.TryTranslate(predicate.Body, out var translated)
            || !MongoAggregationExpressionRenderer.CanRender(translated)
            // A condition that may read an unmatched left-outer join side: EF's null semantics make `x.Total < 15` false for an unmatched row, but $expr orders null
            // below every value, so the $cond counts it. Declined structurally for every condition over that side.
            || scope.Translator.MayReadAnUnmatchedJoinSide(predicate.Body)
            // Nor one that C# throws for, in a row of a Distinct.
            || scope.Translator.ReadsRowValueUnguarded(predicate.Body))
            return false;

        result = translated;
        return true;
    }

    // Resolves the optional hop before g.Select(selector).Distinct().<Op>(): none, g.Distinct() (no-op, no condition), or g.Where(pred) (a translated condition); Queryable and Enumerable forms.
    private static bool TryResolveOptionalAccumulatorSourceCondition(
        Expression source,
        GroupBindingScope scope,
        out MongoExpression? condition)
    {
        condition = null;
        source = MongoExpressionTranslator.Unwrap(source);

        if (IsGroupingSource(source, scope.GroupingParameter))
            return true; // bare g — no condition

        if (source is not MethodCallExpression { Method: { Name: var methodName, DeclaringType: var declaringType } } call
            || (declaringType != typeof(Queryable) && declaringType != typeof(Enumerable)))
            return false;

        if (methodName == nameof(Queryable.Distinct)
            && call.Arguments.Count == 1
            && IsGroupingSource(call.Arguments[0], scope.GroupingParameter))
        {
            return true; // g.Distinct() before Select(...).Distinct() — no condition needed
        }

        if (methodName == nameof(Queryable.Where)
            && call.Arguments.Count == 2
            && IsGroupingSource(call.Arguments[0], scope.GroupingParameter)
            && call.Arguments[1].UnwrapLambdaFromQuote() is { } pred)
        {
            return TryTranslateAccumulatorCondition(pred, scope, out condition);
        }

        return false;
    }

    /// <summary><c>g.Select(e =&gt; e.Field).Distinct().&lt;Op&gt;()</c>: binds a <c>$addToSet</c> accumulator reduced in the flattening <c>$project</c> via <see cref="MongoSizeExpression"/> (Count/LongCount) or <see cref="MongoArrayReduceExpression"/>. Accepts an optional leading <c>Where</c>/<c>Distinct</c> hop.</summary>
    private static bool TryBindDistinctAccumulator(
        MethodCallExpression call,
        string outputField,
        GroupBindingScope scope,
        [NotNullWhen(true)] out MongoGroupAccumulator? accumulator,
        [NotNullWhen(true)] out MongoExpression? flattenRead)
    {
        accumulator = null;
        flattenRead = null;

        if (call.Arguments.Count != 1)
            return false;

        // Average/Sum's selector-less overloads aren't generic, so match by name + declaring type (Arguments.Count == 1 excludes the selector overloads). Queryable is EF's
        // normalized form; Enumerable comes from hand-written lambdas.
        var declaringOk = call.Method.DeclaringType == typeof(Queryable) || call.Method.DeclaringType == typeof(Enumerable);
        var isSize = declaringOk && call.Method.Name is nameof(Queryable.Count) or nameof(Queryable.LongCount);
        var reduceOp = !declaringOk || isSize ? null
            : call.Method.Name switch
            {
                nameof(Queryable.Average) => "$avg",
                nameof(Queryable.Min) => "$min",
                nameof(Queryable.Max) => "$max",
                nameof(Queryable.Sum) => "$sum",
                _ => null
            };

        if (!isSize && reduceOp is null)
            return false;

        if (MongoExpressionTranslator.Unwrap(call.Arguments[0]) is not MethodCallExpression
            {
                Method: { Name: nameof(Queryable.Distinct), DeclaringType: var distinctDeclaring },
                Arguments.Count: 1
            } distinctCall
            || (distinctDeclaring != typeof(Queryable) && distinctDeclaring != typeof(Enumerable)))
            return false;

        if (MongoExpressionTranslator.Unwrap(distinctCall.Arguments[0]) is not MethodCallExpression
            {
                Method: { Name: nameof(Queryable.Select), DeclaringType: var selectDeclaring },
                Arguments.Count: 2
            } selectCall
            || (selectDeclaring != typeof(Queryable) && selectDeclaring != typeof(Enumerable))
            || !TryResolveOptionalAccumulatorSourceCondition(
                selectCall.Arguments[0], scope,
                out var elementCondition))
            return false;

        // Plain member access only; a computed selector declines. A reducer runs on the stored form, so its operand must be default-serialized (EF-337); a distinct
        // count needs only values that are equal where the stored ones are, or a key for them (EqualityKeys).
        if (selectCall.Arguments[1].UnwrapLambdaFromQuote() is not { Body: MemberExpression } selector
            || !scope.Translator.TryTranslateField(selector.Body, out var selectorField)
            || (!isSize && !StoredSerialization.HasDefaultKeySerialization(selectorField.Property)
                && !MongoExpressionTranslator.IsStoredNumberField(selectorField))
            || (!isSize && StoredOrdering.IsTimeSpanText(selectorField))
            // An unmatched row, or a missing owned object, would count as a value.
            || IsNonNullableValueType(selector.ReturnType)
            && (MayReadAMissingValue(selector.Body, scope.Translator) || isSize && scope.Translator.ReadsRowValueStrictly(selector.Body)))
            return false;

        MongoExpression operand = !isSize && MongoExpressionTranslator.IsStoredNumberField(selectorField)
            ? new MongoConvertExpression(selectorField, selectorField.Type)
            : selectorField;

        // C# counts a null value once, but $addToSet skips a missing one.
        if (isSize && MongoExpressionTranslator.IsStoredDateTimeOffset(selectorField.Property))
            operand = new MongoInstantExpression(selectorField, isKey: true);
        else if (isSize && EqualityKeys.TextOfNumber(selectorField) is not null)
            operand = new MongoConvertExpression(selectorField, selectorField.Type);
        else if (isSize && (selectorField.Property.IsNullable || MongoAggregationExpressionRenderer.MayBeNull(selectorField)))
            operand = ReadNullSafe(operand);

        // A Where hop wraps the operand in $cond with "$$REMOVE" as else, so non-matching elements add nothing to the set.
        if (elementCondition is not null)
        {
            operand = new MongoConditionalExpression(
                elementCondition, operand, new MongoElementRefExpression(MongoElementRefExpression.RemoveSentinelPath, operand.Type));
        }

        accumulator = new MongoGroupAccumulator(outputField, "$addToSet", operand);
        flattenRead = isSize
            ? new MongoSizeExpression(outputField, call.Method.ReturnType)
            : new MongoArrayReduceExpression(reduceOp!, outputField, call.Method.ReturnType);
        return true;
    }

    /// <summary>A selector-less <c>Sum()</c>/<c>Average()</c>/<c>Min()</c>/<c>Max()</c> over <c>GroupBy(key, elementSelector)</c>: with no lambda to inline into, EF re-expresses it as <c>g.AsQueryable().Select(elementSelector).Sum()</c>; bound as an ordinary accumulator over the selected value.</summary>
    private static bool TryBindElementSelectedAccumulator(
        MethodCallExpression call,
        string outputField,
        GroupBindingScope scope,
        [NotNullWhen(true)] out MongoGroupAccumulator? accumulator,
        [NotNullWhen(true)] out MongoExpression? flattenRead)
    {
        accumulator = null;
        flattenRead = null;

        if (call.Arguments.Count != 1)
            return false;

        // Count/LongCount are excluded: EF doesn't wrap them in a Select.
        var reduceOp = QueryableMethods.IsAverageWithoutSelector(call.Method) ? "$avg"
            : call.Method.IsGenericMethod && call.Method.GetGenericMethodDefinition() == QueryableMethods.MinWithoutSelector ? "$min"
            : call.Method.IsGenericMethod && call.Method.GetGenericMethodDefinition() == QueryableMethods.MaxWithoutSelector ? "$max"
            : QueryableMethods.IsSumWithoutSelector(call.Method) ? "$sum"
            : null;

        if (reduceOp is null)
            return false;

        LambdaExpression? selector;
        if (IsGroupingSource(call.Arguments[0], scope.GroupingParameter))
        {
            // g.Sum() over bare values.
            var element = Expression.Parameter(scope.GroupingParameter.Type.GetGenericArguments()[1], "e");
            if (!IsPushableScalarElementType(element.Type))
                return false;

            selector = Expression.Lambda(element, element);
        }
        else if (MongoExpressionTranslator.Unwrap(call.Arguments[0]) is MethodCallExpression { Method.IsGenericMethod: true, Arguments.Count: 2 } selectCall
                 && selectCall.Method.GetGenericMethodDefinition() == QueryableMethods.Select
                 && IsGroupingSource(selectCall.Arguments[0], scope.GroupingParameter))
        {
            selector = selectCall.Arguments[1].UnwrapLambdaFromQuote();
        }
        else
        {
            return false;
        }

        if (selector is null
            || !TryTranslateAccumulatorOperand(reduceOp, ref selector, scope, out var operand)
            // Reading that value throws, which a $sum would hide.
            || operand is MongoElementRefExpression { ThrowsOnNull: true })
            return false;

        if (ReducesPossiblyUnmatchedJoinSideToDefault(reduceOp, call.Method.ReturnType, selector.Body, operand, scope.Translator, out var readsStrictly)
            || reduceOp is "$min" or "$max" && StoredOrdering.IsTimeSpanText(operand))
            return false;

        accumulator = new MongoGroupAccumulator(outputField, reduceOp, ExactDecimal.EnsureReduced(reduceOp, operand, call.Method.ReturnType));
        flattenRead = new MongoElementRefExpression(
            outputField, call.Method.ReturnType,
            valueProperty: reduceOp is "$min" or "$max" ? ValuePropertyOf(operand, call.Method.ReturnType) : null,
            throwsOnNull: readsStrictly, computedTime: MongoDatePartExpression.ComputedTimeOf(operand)) { CharForm = MongoExpressionTranslator.CharFormOf(operand) };
        return true;
    }

    /// <summary><c>g.Where(pred).Sum/Min/Max/Average(selector)</c>, reducing to <c>{"$&lt;op&gt;": {"$cond": [pred, operand, "$$REMOVE"]}}</c> so non-matching elements contribute nothing.</summary>
    private static bool TryBindFilteredAccumulator(
        MethodCallExpression call,
        string outputField,
        GroupBindingScope scope,
        [NotNullWhen(true)] out MongoGroupAccumulator? accumulator,
        [NotNullWhen(true)] out MongoExpression? flattenRead)
    {
        accumulator = null;
        flattenRead = null;

        // g.Where(pred).Count()/LongCount() (one argument, so checked before the Arguments.Count != 2 gate) -> $sum: {$cond: [pred, 1, 0]}, same as g.Count(pred).
        if (call.Arguments.Count == 1
            && IsCountWithoutPredicate(call.Method)
            && MongoExpressionTranslator.Unwrap(call.Arguments[0]) is MethodCallExpression
                {
                    Method: { Name: nameof(Queryable.Where), DeclaringType: var whereDeclaring0 },
                    Arguments.Count: 2
                } whereCall0
            && (whereDeclaring0 == typeof(Queryable) || whereDeclaring0 == typeof(Enumerable))
            && IsGroupingSource(whereCall0.Arguments[0], scope.GroupingParameter)
            && whereCall0.Arguments[1].UnwrapLambdaFromQuote() is { } wherePred0
            && TryTranslateAccumulatorCondition(
                wherePred0, scope, out var countCond0))
        {
            accumulator = CountWhereAccumulator(outputField, countCond0);
            flattenRead = new MongoElementRefExpression(outputField, call.Method.ReturnType);
            return true;
        }

        if (call.Arguments.Count != 2)
            return false;

        var op = MapSelectorAccumulatorOperator(call.Method);
        if (op is null)
            return false;

        if (MongoExpressionTranslator.Unwrap(call.Arguments[0]) is not MethodCallExpression
            {
                Method: { Name: nameof(Queryable.Where), DeclaringType: var whereDeclaring },
                Arguments.Count: 2
            } whereCall
            || (whereDeclaring != typeof(Queryable) && whereDeclaring != typeof(Enumerable))
            || !IsGroupingSource(whereCall.Arguments[0], scope.GroupingParameter))
            return false;

        if (whereCall.Arguments[1].UnwrapLambdaFromQuote() is not { } wherePred
            || !TryTranslateAccumulatorCondition(
                wherePred, scope, out var condition))
            return false;

        if (call.Arguments[1].UnwrapLambdaFromQuote() is not { } selector
            || !TryTranslateAccumulatorOperand(op, ref selector, scope, out var operand))
            return false;

        if (ReducesPossiblyUnmatchedJoinSideToDefault(op, call.Method.ReturnType, selector.Body, operand, scope.Translator, out var readsStrictly)
            || op is "$min" or "$max" && StoredOrdering.IsTimeSpanText(operand))
            return false;

        accumulator = new MongoGroupAccumulator(outputField, op,
            new MongoConditionalExpression(condition, ExactDecimal.EnsureReduced(op, operand, call.Method.ReturnType),
                new MongoElementRefExpression(MongoElementRefExpression.RemoveSentinelPath, operand.Type)));

        // A group without a matching element has no $min/$max/$avg, for which LINQ throws; $sum's 0 is correct.
        readsStrictly |= op is "$min" or "$max" or "$avg" && IsNonNullableValueType(call.Method.ReturnType);
        flattenRead = new MongoElementRefExpression(
            outputField, call.Method.ReturnType,
            valueProperty: op is "$min" or "$max" ? ValuePropertyOf(operand, call.Method.ReturnType) : null,
            throwsOnNull: readsStrictly, computedTime: MongoDatePartExpression.ComputedTimeOf(operand)) { CharForm = MongoExpressionTranslator.CharFormOf(operand) };
        return true;
    }

    private static bool IsCountWithoutPredicate(System.Reflection.MethodInfo method)
    {
        var definition = method.IsGenericMethod ? method.GetGenericMethodDefinition() : null;
        return definition == EnumerableMethods.CountWithoutPredicate
               || definition == EnumerableMethods.LongCountWithoutPredicate
               || definition == QueryableMethods.CountWithoutPredicate
               || definition == QueryableMethods.LongCountWithoutPredicate;
    }

    // The $group operator of a Sum/Average/Min/Max-with-selector call; null for any other method.
    private static string? MapSelectorAccumulatorOperator(System.Reflection.MethodInfo method)
    {
        var definition = method.IsGenericMethod ? method.GetGenericMethodDefinition() : null;
        return EnumerableMethods.IsSumWithSelector(method) || QueryableMethods.IsSumWithSelector(method) ? "$sum"
            : EnumerableMethods.IsAverageWithSelector(method) || QueryableMethods.IsAverageWithSelector(method) ? "$avg"
            : EnumerableMethods.IsMinWithSelector(method) || definition == QueryableMethods.MinWithSelector ? "$min"
            : EnumerableMethods.IsMaxWithSelector(method) || definition == QueryableMethods.MaxWithSelector ? "$max"
            : null;
    }

    private static MongoGroupAccumulator CountWhereAccumulator(string outputField, MongoExpression condition, bool countMatches = true)
        => new(outputField, "$sum",
            new MongoConditionalExpression(
                condition, new MongoConstantExpression(countMatches ? 1 : 0, null), new MongoConstantExpression(countMatches ? 0 : 1, null)));

    // True when `source` is the grouping parameter `g`, after unwrapping converts and one AsQueryable/AsEnumerable.
    private static bool IsGroupingSource(Expression source, ParameterExpression groupingParameter)
    {
        source = MongoExpressionTranslator.Unwrap(source);

        if (source is MethodCallExpression { Method: { IsGenericMethod: true } method } call
            && call.Arguments.Count == 1
            && (method.GetGenericMethodDefinition() == QueryableMethods.AsQueryable
                || method.Name == nameof(Enumerable.AsEnumerable)))
            source = MongoExpressionTranslator.Unwrap(call.Arguments[0]);

        return source == groupingParameter;
    }

    /// <summary>
    /// Binds <c>Count</c>/<c>LongCount</c>/<c>Any</c>/<c>All</c> applied directly to a bare <c>GroupBy(key)</c> (<c>GroupBy(o =&gt; o.CustomerID).Count()</c>, <c>.Any(g =&gt; g.Count() &gt; 1)</c>),
    /// finalizing grouping and cardinality atomically (<see cref="MongoSelectDefinition.SetGroupedTerminalAggregate"/>). Called from
    /// <see cref="NativeCardinalityBinder.TryBindAggregate"/> before its post-terminal guard, which would otherwise always decline.
    /// </summary>
    internal static bool TryBindGroupTerminalAggregate(
        MongoQueryExpression mongoQ, MongoAggregateOperator op, LambdaExpression? predicate, Type resultType)
    {
        var select = mongoQ.Select;
        if (select.Grouping != null
            || op is not (MongoAggregateOperator.Count or MongoAggregateOperator.LongCount or MongoAggregateOperator.Any or MongoAggregateOperator.All)
            || op is MongoAggregateOperator.All && predicate is null
            || TryCreateScope(mongoQ, Expression.Parameter(typeof(object))) is not { } scope)
            return false;

        // The order of the groups matters only to paging.
        var pending = select.PendingGroupOps.Exists(o => o is PendingGroupPaging)
            ? select.PendingGroupOps
            : select.PendingGroupOps.FindAll(o => o is not PendingGroupSort);

        // All(pred): no group fails pred. Count(pred)/Any(pred) are usually rewritten to Where(pred).Count()/.Any(), but not always.
        if (predicate != null && op is not MongoAggregateOperator.All)
            pending = [..pending, new PendingGroupFilter(predicate)];

        if (!TryResolveGroupOps(mongoQ, scope, pending, out var ops, out var accumulators))
            return false;

        if (op is MongoAggregateOperator.All)
        {
            var allCount = 0;
            if (!TryTranslateGroupPredicate(mongoQ, predicate!, scope, accumulators, () => $"__allAgg{allCount++}", negate: true, out var negated))
                return false;

            ops.Add(new MongoMatchOp(negated));
        }

        select.SetGroupOps(ops);
        select.SetGroupedTerminalAggregate(
            new MongoGrouping(scope.KeyParts, accumulators), NativeCardinalityBinder.CreateAggregateCardinality(op, operand: null, resultType));
        ConfirmGroupByJoinScope(mongoQ);
        return true;
    }

    // Negates a group comparison (from TryTranslateGroupPredicate or NativeCardinalityBinder.TryBindAggregate's post-GroupBy All(pred)). These are $expr-only, so
    // MongoExpressionNegator.TryNegate (gated on IsQueryDialectRenderable) can't be used; apply its rule: invert $eq/$ne, $not-wrap relational operators.
    internal static bool TryNegateGroupComparison(MongoExpression node, [NotNullWhen(true)] out MongoExpression? negated)
    {
        negated = null;
        return node is MongoBinaryExpression comparison
               && MongoExpressionNegator.TryNegateComparison(comparison, out negated);
    }

    /// <summary>
    /// <c>Distinct(projection)</c>: converts the terminal <c>Select</c>'s projection into a key-only grouping plus a flatten reading each value back from <c>_id</c>.
    /// <see langword="false"/> without a native projection.
    /// </summary>
    internal static bool TryBindDistinctFromProjection(MongoQueryExpression mongoQ, Expression shaper)
    {
        var select = mongoQ.Select;
        // The rows of a group of whole documents are entities: what is projected from them is grouped like a projection of the collection.
        var projectsGroupedDocuments = select is { GroupsToWholeDocument: true, PriorStage: null };
        if (select is { IsFlattenedKeyedGroupOutput: true, Cardinality: null })
            return TryBindDistinctOfGroups(select);

        // An owned-array or owned-reference entity leaf forces the owner _id into the projected document (NativeProjectionBinder), so a $group would dedup by owner identity;
        // same reason IsPlainProjectedSelect declines it as a set-op operand.
        if (select.HasArrayProjectionLeaf)
            return false;

        // Declines:
        // - A projected-operand set op (OperandsProjected): Projection is operand-1's own, emitted before the set-op stage, so converting it would corrupt that operand. Keep
        //   narrow: a whole-entity set op's trailing projection (Union(A,B).Select(p).Distinct()) converts safely.
        // A bare projection is admitted (ApplyProjection's alias override also fires when IsDistinct is set). Source-side paging/ordering in PipelineOps is emitted before the $group.
        if (select.Projection.Count == 0 || select.Grouping != null && !projectsGroupedDocuments || select.Cardinality != null
            || select.SetOperation is { OperandsProjected: true })
            return false;

        var keyParts = new List<MongoGroupingKeyPart>();
        var flatten = new List<MongoProjection>();
        foreach (var projection in select.Projection)
        {
            // A converted or represented field is fine: the $group compares the stored values, and the shaper and the operators after the Distinct read the
            // key part through its property. Those that can't honor the converter decline (AllFieldsDefaultSerialized, StoredOrdering).

            // The flatten reads "_id.<alias>" without the property that the value has to be read through.
            if (projection.Expression is MongoArrayItemExpression { IsReadThroughProperty: true }
                || MongoExpressionTranslator.MixesCharForms(projection.Expression))
                return false;

            // A computed key over a non-nullable field (`x.Rank + 1`) is null when a document omits the field; the flatten is read strictly like the leaf itself (read side only:
            // ThrowsOnMalformedNull flags nothing downstream). One that selects the field itself (`x.Rank > 1 ? -1 : x.Rank`, DefaultOnMalformedMissing) is MISSING there instead:
            // the key part carries a missing marker (MarksMissing; a lone `$group` `_id` sub-key would answer null for MISSING) and the flatten restores MISSING from it, so missing
            // and null are two groups and read 0 and throw, as in the released versions. A bare stored field (`x.Rank`, `(int)x.Score`) classifies the same way against the type it is read
            // back as (the selector's, recorded as Source), else its key would merge MISSING and null into one null group read as 0.
            var malformedRead = projection.ThrowsOnMalformedNull
                ? NonNullableValueRead.ThrowOnMalformedNull
                : projection.Expression is MongoFieldExpression or MongoOuterFieldExpression
                    ? MongoAggregationExpressionRenderer.ClassifyMalformedFieldRead(
                        projection.Source?.Type ?? projection.Expression.Type, projection.Expression)
                    : MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead(projection.Expression.Type, projection.Expression);
            var marksMissing = malformedRead == NonNullableValueRead.DefaultOnMalformedMissing || projection.DefaultsOnMalformedMissing
                               || IsRequiredReferenceTypedFieldKey(projection.Expression);

            // ThrowsOnNull carries over: the deduped value is the same possibly-null value, read back from "_id.<alias>" by the flatten and by operators over the Distinct (DistinctAliasScope).
            keyParts.Add(new MongoGroupingKeyPart(projection.Alias, projection.ServerExpression, projection.ThrowsOnNull, marksMissing, projection.RowPath,
                ReadsNullStrictly: projection.ThrowsWhenUnmatched || projection.ReadsOptionalReference || projection.Source is { } source && ReadsNullOfNullableAsValue(source, projection.Expression)
                                   || (projection.ThrowsOnNull || malformedRead == NonNullableValueRead.ThrowOnMalformedNull)
                                   && MongoAggregationExpressionRenderer.IsNullForAbsentValue(projection.Expression),
                ConvertedProperty: projection.RenderedAs is not null
                                   && MongoExpressionTranslator.TryGetBareFieldProperty(projection.Expression, out var readThrough)
                                   && (!StoredSerialization.HasDefaultKeySerialization(readThrough) || StoredOrdering.IsStoredAsTimeSpanText(readThrough))
                    ? readThrough
                    : null,
                IsRow: projection.IsRow));
            var isTimeOfDay = MongoDatePartExpression.IsTimeOfDay(projection.Expression);
            // The marker's $cond would lose that the value is a TimeOfDay.
            if (isTimeOfDay && marksMissing)
                return false;

            // With the property of the text of a number: a set operation of the rows compares the numbers.
            var keyRef = new MongoElementRefExpression(
                "_id." + projection.Alias, projection.Expression.Type, valueProperty: EqualityKeys.TextOfNumber(projection.Expression),
                computedTime: MongoDatePartExpression.ComputedTimeOf(projection.Expression)) { CharForm = MongoExpressionTranslator.CharFormOf(projection.Expression) };
            flatten.Add(new MongoProjection(projection.Alias,
                marksMissing
                    ? new MongoConditionalExpression(
                        new MongoElementRefExpression(
                            "_id." + projection.Alias + MongoGroupingKeyPart.MissingMarkerSuffix, typeof(bool)),
                        new MongoElementRefExpression(MongoElementRefExpression.RemoveSentinelPath, projection.Expression.Type),
                        keyRef)
                    : keyRef,
                ThrowsOnNull: projection.ThrowsOnNull,
                ReadsValueOfNullable: projection.ReadsValueOfNullable,
                ThrowsOnMalformedNull: !marksMissing && malformedRead == NonNullableValueRead.ThrowOnMalformedNull,
                DefaultsOnMalformedMissing: marksMissing,
                ThrowsWhenUnmatched: projection.ThrowsWhenUnmatched,
                RowPath: projection.RowPath,
                IsRow: projection.IsRow));
        }

        select.ClearProjections();
        // After the projections are cleared: the key reads the documents, so the earlier stage has nothing to project.
        if (projectsGroupedDocuments)
            select.MoveRowsToPriorStage();
        select.Grouping = new MongoGrouping(keyParts, [])
        {
            HasConstructedRows = shaper.RemoveConvert() is NewExpression { Members: null, Arguments.Count: > 0 } construction
                                 && !typeof(System.Runtime.CompilerServices.ITuple).IsAssignableFrom(construction.Type)
        };
        // Of a set operation of whole entities it is the combined rows that are projected and grouped.
        select.GroupsSetOperation = select.SetOperation != null;
        // IsDistinct (not IsGroupBy) so the post-group guards keyed on IsGroupBy || IsDistinct apply, while Distinct+Join is an ordinary refusal (GroupBy+Join is a
        // hard decline). See MongoSelectDefinition.IsDistinct and TranslateJoinCore.
        select.IsDistinct = true;
        foreach (var f in flatten)
            select.AddProjection(f);
        return true;
    }

    /// <summary>Whether <paramref name="value"/>, translated from <paramref name="source"/>, is null where C# throws: <c>o.Score.Value + 1</c>.</summary>
    internal static bool ReadsNullOfNullableAsValue(Expression source, MongoExpression value)
        => IsNonNullableValueType(source.Type)
           && MongoAggregationExpressionRenderer.MayBeNullUnlessChecked(value)
           && ExpressionSearch.Contains(source, NativeJoinScopeProjectionBinder.ReadsValueOfNullable);

    // GroupBy(..).Select(g => new { N = g.Count() }).Distinct(): the groups' rows are grouped again, by all of their values.
    private static bool TryBindDistinctOfGroups(MongoSelectDefinition select)
    {
        if (select is { SetOperation: not null, GroupsSetOperation: false }
            || select.HasClientCaseMappingProjectionLeaf
            || select.Projection.Count == 0)
            return false;

        // A list, or an object that isn't made of single values, would have to be read back from inside the key.
        var canGroupAgain = select.PriorStage == null && select.Projection.All(p => HasOnlyValues(p.Expression));

        // With the whole key in them, the rows are distinct as they are. The operators after them can't compare every type of value by its alias, though, as they can the
        // values of a second grouping.
        var hasWholeKey = HoldsUncast(GroupIdFieldName) || select.Grouping!.Key.All(part => part.Name is not null && HoldsUncast(GroupIdFieldName + "." + part.Name));
        if (hasWholeKey && (!canGroupAgain || select.Projection.All(p => !p.ReadAsOtherType && IsComparableByAlias(p.Expression))))
            return true;

        // Values that the reader casts would be compared before that.
        if (!canGroupAgain || !hasWholeKey && select.Projection.Any(p => p.CastByReader))
            return false;

        var projections = select.Projection.ToList();
        // Known only from what the groups were made from.
        var groups = MongoProjectedAliasScope.For(parameter: null, select);
        var utcDates = projections
            .Where(p => p.Expression.Type.UnwrapNullableType() == typeof(DateTime) && groups.IsStoredAsUtc(p.Alias, p.Expression.Type))
            .Select(p => p.Alias).ToHashSet();
        select.MoveRowsToPriorStage();

        var keyParts = new List<MongoGroupingKeyPart>();
        foreach (var projection in projections)
        {
            keyParts.Add(
                new MongoGroupingKeyPart(
                    projection.Alias, ReadInRow(projection.Expression, projection.Alias, projection.ThrowsOnNull), projection.ThrowsOnNull,
                    CastByReader: projection.CastByReader, IsRow: projection.IsRow, IsStoredAsUtc: utcDates.Contains(projection.Alias)));
            select.AddProjection(
                new MongoProjection(
                    projection.Alias,
                    ReadInKey(projection.Expression, "_id." + projection.Alias),
                    ThrowsOnNull: projection.ThrowsOnNull,
                    ReadsValueOfNullable: projection.ReadsValueOfNullable,
                    IsRow: projection.IsRow));
        }

        select.Grouping = new MongoGrouping(keyParts, []);
        select.IsDistinct = true;
        return true;

        bool HoldsUncast(string path)
            => select.Projection.Any(p => (!p.CastByReader || p.Expression is MongoDocumentConstructionExpression) && Reads(p.Expression, path));

        static bool Reads(MongoExpression value, string path)
            => value is MongoDocumentConstructionExpression made
                ? made.Members.Any(
                    m => Reads(m.Value, path)
                         && (m.Value is MongoDocumentConstructionExpression
                             || made.SourceOf(m.MemberName) is not { } source
                             || !IsCastByReader(source, m.Value)))
                : value is MongoElementRefExpression reference && reference.Path == path;

        static bool IsComparableByAlias(MongoExpression value)
            => value is MongoDocumentConstructionExpression made
                ? made.Members.All(m => IsComparableByAlias(m.Value))
                : MongoExpressionTranslator.IsRawComparableAliasType(value.Type.UnwrapNullableType());

        static bool HasOnlyValues(MongoExpression value)
            => value is MongoDocumentConstructionExpression made
                ? made.Members.All(m => HasOnlyValues(m.Value))
                : value.Type == typeof(string) || value.Type.IsValueType;

        static MongoExpression ReadInRow(MongoExpression value, string path, bool throwsOnNull)
            => value is MongoDocumentConstructionExpression made
                ? new MongoDocumentConstructionExpression(
                    made.OriginalExpression, made.Members.Select(m => (m.MemberName, ReadInRow(m.Value, path + "." + m.MemberName, throwsOnNull: false))).ToList(),
                    made.ValuesOfNullable)
                : ValuePropertyOf(value, value.Type) is { } property
                  // `(int?)x.Rank` of an item that may be missing: a required property would say that it has a value. A converted one is needed all the same.
                  && !(value is MongoArrayItemExpression { IsReadThroughProperty: false } && Nullable.GetUnderlyingType(value.Type) is not null && !property.IsNullable)
                    ? new MongoFieldExpression(property, path)
                    : new MongoElementRefExpression(
                        path, value.Type, throwsOnNull: throwsOnNull, computedTime: MongoDatePartExpression.ComputedTimeOf(value)) { CharForm = MongoExpressionTranslator.CharFormOf(value) };

        // An object is made again from its members.
        static MongoExpression ReadInKey(MongoExpression value, string path)
            => value is MongoDocumentConstructionExpression made
                ? new MongoDocumentConstructionExpression(
                    made.OriginalExpression, made.Members.Select(m => (m.MemberName, ReadInKey(m.Value, path + "." + m.MemberName))).ToList(), made.ValuesOfNullable)
                : new MongoElementRefExpression(
                    path, value.Type, valueProperty: ValuePropertyOf(value, value.Type), computedTime: MongoDatePartExpression.ComputedTimeOf(value)) { CharForm = MongoExpressionTranslator.CharFormOf(value) };
    }

    /// <summary>
    /// Whether a projected <c>Distinct()</c> key is a bare stored field of a required (non-nullable) reference-typed
    /// scalar property (<c>string</c>, <c>byte[]</c>, a primitive collection such as <c>List&lt;string&gt;</c>). Its key
    /// part is marked, so a MISSING value stays MISSING through the flatten instead of becoming the lone <c>$group</c>
    /// sub-key's null.
    /// </summary>
    /// <remarks>
    /// The flatten is read through the property (D-F10): a MISSING element reads <see langword="null"/>, as for a bare
    /// projection and as in the released versions, while an explicit BSON null still throws.
    /// Without the marker a MISSING value reads back as an explicit null and throws. A field under an optional complex
    /// property is MISSING whenever the property is null or absent, which is ordinary data, not a malformed document.
    /// Value types get the marker through <see cref="MongoAggregationExpressionRenderer.ClassifyMalformedFieldRead"/>;
    /// nullable properties read null either way and stay unmarked (missing and null merge, see
    /// <c>NativeMalformedAggregateAndDistinctTests</c>). A root primary key is never missing. Pinned per CLR shape:
    /// <c>Distinct_over_a_missing_required_string_reads_null</c> and
    /// <c>Distinct_over_a_required_byte_array_or_string_list</c>.
    /// </remarks>
    private static bool IsRequiredReferenceTypedFieldKey(MongoExpression keyExpression)
        => keyExpression is MongoFieldExpression { Property: { IsNullable: false } property }
           && !property.ClrType.IsValueType
           && (!property.IsPrimaryKey() || property.IsStoredOwnedTypeKey());

    /// <summary>
    /// Resolves an <c>OrderBy</c>/<c>ThenBy</c> key after a projected <c>Distinct()</c> against the Distinct's key part aliases, not the entity:
    /// <c>Select(o => new { Country = o.City }).Distinct()</c> names a member "Country" sourced from <c>City</c>, so resolving by entity property name would sort by the wrong
    /// field. Accepts only the identity selector or a single-hop member on the selector's own parameter naming a key part (field-backed as a field, computed as a
    /// <see cref="MongoElementRefExpression"/> on its alias); anything else declines so <c>PopulateSortSlot</c> falls through to the <see cref="MongoExpressionTranslator.DistinctAliasScope"/>-scoped translator.
    /// </summary>
    internal static bool TryResolveDistinctOrderingKey(
        MongoGrouping grouping, ParameterExpression selfParam, Expression keySelectorBody,
        [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        if (grouping.HasConstructedRows)
            return false;

        // A bare-scalar Distinct's OrderBy selector is the identity (OrderBy(c => c)), matching its sole key part.
        if (ReferenceEquals(keySelectorBody, selfParam) && grouping.Key is [var soleKeyPart])
        {
            result = ReadKeyPartAlias(soleKeyPart);
            return true;
        }

        if (MongoExpressionTranslator.FindDistinctKeyPart(grouping, keySelectorBody, selfParam) is not { FieldRef: not MongoDocumentConstructionExpression } part)
            return false;

        result = ReadKeyPartAlias(part);
        return true;

        // A field-backed key part reads as its field under the part's alias; a computed one as an element reference.
        static MongoExpression ReadKeyPartAlias(MongoGroupingKeyPart part)
            => part.StoredProperty is { } property
                ? new MongoFieldExpression(property, part.Name!)
                : new MongoElementRefExpression(
                    part.Name!, part.FieldRef.Type, computedTime: MongoDatePartExpression.ComputedTimeOf(part.FieldRef)) { CharForm = MongoExpressionTranslator.CharFormOf(part.FieldRef) };
    }

    /// <summary>
    /// A selector-less Sum/Min/Max/Average directly on a bare-scalar projected <c>Distinct()</c> (<c>Select(o => o.OrderID).Distinct().Max()</c>); the operand is the degenerate
    /// group's sole key part's flattened alias. <c>Count()</c>/<c>LongCount()</c> are excluded: they're also reachable over multi-member projected Distincts.
    /// </summary>
    internal static bool TryBindDistinctTerminalAggregate(
        MongoQueryExpression mongoQ, MongoAggregateOperator op, LambdaExpression? selector, Type resultType)
    {
        var select = mongoQ.Select;
        if (select.Grouping is not { Accumulators.Count: 0, Key.Count: 1, HasConstructedRows: false } grouping || select.Cardinality != null)
            return false;

        if (op is not (MongoAggregateOperator.Sum or MongoAggregateOperator.Min or MongoAggregateOperator.Max
                or MongoAggregateOperator.Average))
            return false;

        var keyPart = grouping.Key[0];
        if (keyPart.Name == null)
            return false; // no flattened alias to read back (not reachable via TryBindDistinctFromProjection today)

        // `Select(o => o.Score).Distinct().Sum(x => x.Value)` reduces the same values (#566).
        if (selector != null
            && !(selector.Body is MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: ParameterExpression row } && row.Type.IsNullableValueType()))
            return false;

        // A value-converted key would reduce the stored values and read the result back through a generic CLR serializer: Max over an
        // enum stored as a string throws, Average over an int stored as a string answers 0. The ungrouped Select(o => o.X).Max() declines the same operand.
        // A number stored as a string or as another type of number is converted, and Min/Max of values that are stored in their order need no conversion.
        var keyProperty = keyPart.StoredProperty;
        var convertsStoredNumber = keyProperty is not null
            ? MongoExpressionTranslator.IsStoredNumber(keyProperty)
            : MongoExpressionTranslator.IsStoredNumberField(keyPart.FieldRef);
        if (keyProperty is not null && !convertsStoredNumber && !StoredSerialization.HasDefaultKeySerialization(keyProperty)
            && !(op is MongoAggregateOperator.Min or MongoAggregateOperator.Max
                 && StoredOrdering.PreservesClrOrderingForAggregateAndSort(keyProperty)
                 && keyProperty.ClrType.UnwrapNullableType() == resultType.UnwrapNullableType()))
            return false;

        if (op is MongoAggregateOperator.Min or MongoAggregateOperator.Max && StoredOrdering.IsTimeSpanText(keyPart.FieldRef))
            return false;

        // Min/Max answer one of the key's stored values, read back through its property's serializer (an enum is stored as a number).
        MongoExpression operand = new MongoElementRefExpression(
            keyPart.Name, keyPart.FieldRef.Type, valueProperty: keyPart.ConvertedProperty ?? ValuePropertyOf(keyPart.FieldRef, keyPart.FieldRef.Type),
            throwsOnNull: keyPart.ThrowsOnNull, computedTime: MongoDatePartExpression.ComputedTimeOf(keyPart.FieldRef)) { CharForm = MongoExpressionTranslator.CharFormOf(keyPart.FieldRef) };
        if (convertsStoredNumber)
            operand = new MongoConvertExpression(operand, keyPart.FieldRef.Type);

        // A non-nullable Min/Max/Average over a null-propagated key reduces an all-null input to null, read back as 0 where EF throws (as in TryBindAggregate); Sum skips a null.
        var throwsOnAnyNull = false;
        if (op is not MongoAggregateOperator.Sum && MongoAggregationExpressionRenderer.ReadsNullAsDefault(resultType, operand))
        {
            if (op is MongoAggregateOperator.Average && NativeAggregateReadBack.MayHaveSkippedNull(select, operand)
                || !NativeAggregateReadBack.CanThrowOnAnyNull(select, operand, resultType))
                return false;

            throwsOnAnyNull = true;
        }

        var cardinality = NativeCardinalityBinder.CreateAggregateCardinality(
            op, operand, resultType, throwsOnAnyNull: throwsOnAnyNull);
        select.SetGroupedTerminalAggregate(grouping, cardinality);
        return true;
    }
}
