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
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

// Union, Concat, Intersect and Except translation and the operand-shape gates.
internal sealed partial class MongoQueryableMethodTranslatingExpressionVisitor
{
    // Native Union/Concat/Intersect/Except, over whole entities a query of its own, over projected values appended to source1's select. When
    // inadmissible, Union/Concat return source1, marked as not translated, and Intersect/Except return null (see below).
    private ShapedQueryExpression? TryTranslateSetOperation(
        ShapedQueryExpression source1, ShapedQueryExpression source2, MongoSetOperationKind kind)
    {
        if (RefusesChosenEntity(source1.ShaperExpression, kind.ToString()) || RefusesChosenEntity(source2.ShaperExpression, kind.ToString()))
            return null;

        var mongo1 = (MongoQueryExpression)source1.QueryExpression;
        var mongo2 = (MongoQueryExpression)source2.QueryExpression;

        if (kind == MongoSetOperationKind.Concat && HaveSameUnwoundRows(mongo1, mongo2))
        {
            mongo1.Select.AppendUnwoundConcat(mongo2);
            mongo1.Select.HasDistinctOfOwnedValues = true;
            return source1;
        }

        // Whole entities. The combined ones are the rows of a new query, on which operators and joins go as on those of a collection. An operand may be
        // such a query itself, so they nest on either side and to any depth.
        if (IsEntityOperand(source1, out var entityType1)
            && IsEntityOperand(source2, out var entityType2)
            && mongo1.CollectionExpression.EntityType == mongo2.CollectionExpression.EntityType)
        {
            // `dogs.Union<Animal>(cats)`: the rows are those of the type that both derive from.
            var entityType = entityType1;
            while (!entityType.IsAssignableFrom(entityType2))
                entityType = entityType.BaseType!;

            return CombineEntities(mongo1, mongo2, entityType, kind);
        }

        // Projected operands: each side may be a plain projected Select, a projected Distinct, or a GroupBy(key).Select(aggregate);
        // the combine compares flattened values by alias. ProjectionShapesMatch is a correctness guard (dedup/source-tagging
        // compare whole projected documents), and OperandSerializationsMatch requires each alias to be stored the same way on
        // both sides. Either side may also be such a set operation itself: source1's gets another link, source2's keeps its own
        // chain inside the operand's pipeline.
        //
        // The lowerer emits the lookups of each operand ahead of its $group or $project.
        //
        // source1's shaper is reused for every combined row, so a constant/parameter leaf baked into it would show source1's
        // value on source2's rows. The server projects the value anyway, so the shaper is made to read it from the document
        // (TryFindBakedInLeaves), after every check has passed.
        //
        // Bare scalar operands may differ in alias (a column by document path e.g. `_id`; a computed value, constant or grouped
        // aggregate by `_v`). CanAlignBareScalarAliases admits those; only then is mongo2's single value given mongo1's alias,
        // after every check has passed.
        var alignBareScalarAliases = false;
        ProjectJoinedConstants(source1.ShaperExpression, mongo1.Select);
        ProjectJoinedConstants(source2.ShaperExpression, mongo2.Select);
        var storedNumbers = IsProjectedOperandSelect(mongo1) && IsProjectedOperandSelect(mongo2) ? ReadNumbersAlike(mongo1.Select, mongo2.Select) : [];
        if (IsProjectedOperandSelect(mongo1)
            && TryFindBakedInLeaves(source1, mongo1, out var bakedInLeaves)
            && IsProjectedOperandSelect(mongo2)
            && (kind == MongoSetOperationKind.Concat
                || !HoldsAGroupedList(mongo1.Select) && !HoldsAGroupedList(mongo2.Select)
                // The server would compare the values before the reader casts them.
                && !MongoProjectedAliasScope.HoldsValueCastByReader(mongo1.Select) && !MongoProjectedAliasScope.HoldsValueCastByReader(mongo2.Select))
            // A row of the second operand that C# can't read, because the reference isn't there, would not be in the result, and so not throw.
            && (kind is not (MongoSetOperationKind.Intersect or MongoSetOperationKind.Except)
                || !mongo2.Select.Projection.Any(p => mongo2.Select.ThrowsWhenUnmatched(p.Alias)))
            && ((ProjectionShapesMatch(mongo1.Select.Projection, mongo2.Select.Projection)
                 && !OneIsAMemberOfItsRow(mongo1.Select, mongo2.Select)
                 && OperandSerializationsMatch(mongo1.Select, mongo2.Select)
                 && NewObjectsHaveOneMemberOrder(mongo1.Select, mongo2.Select))
                // Aligned bare scalars already require default serialization on both sides (ReadsOnlyDefaultSerializedFields).
                || (alignBareScalarAliases = CanAlignBareScalarAliases(source1, mongo1, source2, mongo2)))
            && TryReadObjectsAlike(kind, source1.ShaperExpression, mongo1, source2.ShaperExpression, mongo2)
            && TryStoreCharsAlike(mongo1.Select, mongo2.Select))
        {
            foreach (var operand in new[] { mongo1, mongo2 })
            {
                if (operand.Select.CombinesEntities)
                    operand.Select.MakeCombinedEntitiesTheSource(operand.CollectionExpression.EntityType);
            }

            if (bakedInLeaves.Count > 0)
            {
                source1 = source1.UpdateShaperExpression(ReadLeavesFromDocument(source1.ShaperExpression, mongo1, bakedInLeaves));
            }

            (string, string)? renamedFrom = null;
            if (alignBareScalarAliases)
            {
                // Admitted through CanAlignBareScalarAliases. Combined rows are read through source1's shaper (source1's alias); the
                // kind-shape check (NativeDateTimeKindReadBack.HasKindMismatch, at compile time) pairs operand leaves by alias, so it
                // now sees this pair too.
                var alias = mongo1.Select.Projection[0].Alias;
                var operandAlias = mongo2.Select.Projection[0].Alias;
                if (mongo2.Select.ReplaceSingleProjectionAlias(alias))
                    renamedFrom = (operandAlias, alias);
            }

            AppendSetOperationLink(mongo1, mongo2, kind, renamedFrom);
            return source1;
        }

        foreach (var (select, stored) in storedNumbers)
            select.RestoreProjection(stored);

        // Out of scope. Union/Concat are marked as not translated, with a reason; Intersect/Except return null, which refuses the query.
        if (kind is MongoSetOperationKind.Intersect or MongoSetOperationKind.Except)
        {
            return null;
        }

        // A refusal of the query names joined entities in an operand.
        mongo1.Select.HasUnreadableSetOperands |=
            mongo1.Select.HasBareJoinInnerEntityLeaf || mongo2.Select.HasBareJoinInnerEntityLeaf || mongo2.Select.HasUnreadableSetOperands;
        mongo1.Select.InheritDeclineReasonFrom(mongo2.Select);
        mongo1.Select.MarkNotNativelyRepresentable(
                    $"'{kind}' of these two queries can't be translated.");
        return source1;
    }

    // Appends mongo2 as the next set-op link of mongo1's select, which projects values, and marks mongo1 a set op.
    private static void AppendSetOperationLink(
        MongoQueryExpression mongo1, MongoQueryExpression mongo2, MongoSetOperationKind kind, (string, string)? renamedFrom)
    {
        mongo1.Select.HasUnreadableSetOperands |= mongo2.Select.HasUnreadableSetOperands;
        mongo1.Select.AppendSetOperation(new MongoSetOperation(kind, mongo2, operandsProjected: true) { RenamedFrom = renamedFrom });
        mongo1.Select.IsSetOp = true;
    }

    // Whether both are a SelectMany over one owned list whose rows nothing has shaped yet, as OwnedDistinctRewriter writes them. The rows are then alike:
    // documents with an element in the place of the list. AppendUnwindStages emits only the operand's own operators and unwinds, so anything else declines.
    private static bool HaveSameUnwoundRows(MongoQueryExpression mongo1, MongoQueryExpression mongo2)
        => IsPlainUnwoundSelect(mongo1)
           && IsPlainUnwoundSelect(mongo2)
           && mongo1.CollectionExpression.EntityType == mongo2.CollectionExpression.EntityType
           && mongo1.Select.UnwoundRootType == mongo2.Select.UnwoundRootType
           && mongo1.Select.UnwindSources.Select(s => (s.InnerScopePath, s.InnerEntityType))
               .SequenceEqual(mongo2.Select.UnwindSources.Select(s => (s.InnerScopePath, s.InnerEntityType)));

    private static bool IsPlainUnwoundSelect(MongoQueryExpression mongo)
        => mongo.Select is { IsUnwindTerminalOnly: true, HasUnsupportedOperator: false, Projection.Count: 0, Cardinality: null, SetOperation: null }
           && mongo.Select.UnwindSources.All(s => s is { Kind: MongoUnwindSourceKind.Owned, WholeElement: false })
           && mongo.Select.PostJoinOps.Count == 0
           && !mongo.IsJoinQuery
           && mongo.Lookups.Count == 0
           && !mongo.CapturedExpression.ContainsVectorSearch();

    private static bool IsProjectedOperandSelect(MongoQueryExpression mongo)
        => IsPlainProjectedSelect(mongo) || IsPlainDistinctSelect(mongo) || IsPlainGroupBySelect(mongo) || IsProjectedSetOpChainSelect(mongo);

    // Whether the select is already a set operation over projected operands, so it can take another link (on the left) or serve as an operand (on the
    // right). Its first operand passed the checks for a plain projected, Distinct or GroupBy select when that operation was added.
    private static bool IsProjectedSetOpChainSelect(MongoQueryExpression mongo)
        => mongo.Select.IsProjectedSetOpOutput
           && mongo.Select.Route is NativeRoute.Projection or NativeRoute.GroupBy;

    // An operand of whole entities, which the lowerer emits with all that decides which documents it gives (AppendEntityOperandStages): filters, sorting,
    // paging and Distinct, the joins and collections that those read, and set operations of its own.
    private static bool IsEntityOperand(ShapedQueryExpression source, [NotNullWhen(true)] out IEntityType? entityType)
    {
        var mongo = (MongoQueryExpression)source.QueryExpression;
        // Not the entity under a cast or beside others, and after OfType the type that it gives.
        entityType = (source.ShaperExpression as StructuralTypeShaperExpression)?.StructuralType as IEntityType;
        return entityType is not null
               && mongo.CollectionExpression.EntityType.IsAssignableFrom(entityType)
               && mongo.Select is
               {
                   Route: NativeRoute.WholeEntity, Grouping: null, Cardinality: null, Projection.Count: 0,
                   // The elements of a SelectMany, and a joined entity, aren't the documents of the rows.
                   UnwindSource: null, HasBareJoinInnerEntityLeaf: false,
                   HasClientWrappedWholeEntityShaper: false, EvaluatesProjectionOnClient: false
               }
               && HasOnlyPreCombineLookups(mongo)
               && !mongo.CapturedExpression.ContainsVectorSearch();
    }

    private static ShapedQueryExpression CombineEntities(
        MongoQueryExpression mongo1, MongoQueryExpression mongo2, IEntityType entityType, MongoSetOperationKind kind)
    {
        var select = new MongoSelectDefinition(mongo1)
        {
            IsSetOp = true,
            HasUnreadableSetOperands = HasLookups(mongo1) || HasLookups(mongo2)
        };
        select.AppendSetOperation(new MongoSetOperation(kind, mongo2, operandsProjected: false));
        select.InheritHardDeclineFrom(mongo1.Select);
        select.InheritHardDeclineFrom(mongo2.Select);

        var combined = new MongoQueryExpression(mongo1.CollectionExpression.EntityType, select);
        return new ShapedQueryExpression(
            combined,
            new StructuralTypeShaperExpression(
                entityType, new ProjectionBindingExpression(combined, new ProjectionMember(), typeof(ValueBuffer)), nullable: false));

        static bool HasLookups(MongoQueryExpression operand)
            => operand.Lookups.Count > 0 || operand.Select.HasUnreadableSetOperands;
    }

    // The projected analogue of IsEntityOperand: a terminal anonymous/DTO Select is the only thing done.
    //
    // HasArrayProjectionLeaf: an owned-collection array leaf (Select(b => new { b.Title, b.Posts })) makes NativeProjectionBinder
    // emit the owner key into the projected document. Projected-operand dedup ($group{_id:"$$ROOT"}) and source-tagging compare
    // the whole document, so that key would turn value dedup into identity dedup (pinned by
    // Projected_operand_union_dedups_over_projected_values_not_whole_entities), so it declines.
    // Bare projected operands are admitted (pinned by NativeBareProjectionTests).
    private static bool IsPlainProjectedSelect(MongoQueryExpression mongo)
        => mongo.Select.Route == NativeRoute.Projection
           && mongo.Select.Projection.Count > 0
           && !mongo.Select.HasArrayProjectionLeaf
           // A stored complex subdocument is not the CLR value the combine would dedup/compare.
           && !mongo.Select.HasComplexValueProjectionLeaf
           // The raw case-mapping receiver would be what the combine dedups/compares.
           && !mongo.Select.HasClientCaseMappingProjectionLeaf
           // A client-evaluated leaf is never projected: the combine would dedup without it, and source1's shaper
           // would show source1's value on source2's rows.
           && !mongo.Select.HasClientEvaluatedProjectionLeaf
           // Every combined row would be read through source1's property.
           && !mongo.Select.Projection.Any(p => p.Expression is MongoArrayItemExpression { IsReadThroughProperty: true })
           // The entities that a set operation combined are projected like those of a collection (MakeCombinedEntitiesTheSource).
           && (mongo.Select.SetOperation == null && !mongo.Select.IsSetOp || mongo.Select.CombinesEntities)
           && mongo.Select.Grouping == null
           && mongo.Select.Cardinality == null
           && HasOnlyPreCombineLookups(mongo)
           && !mongo.CapturedExpression.ContainsVectorSearch();

    // The lookups that the lowerer emits ahead of an operand's $group or $project, with what follows them (PostJoinOps, PostLookupPagingOps):
    // those of its joins and of its SelectMany (UnwindOps), and the ones that a collection's Count, Any or aggregate reads (InjectAfterRoot).
    // HasConfirmedJoinLookup is set on a projected or grouped select only behind NativeJoinScopeGate, so this reuses that decision rather than
    // re-running it (it may defer PipelineOps). It is defence in depth: an unconfirmed candidate already makes Route NotTranslated.
    private static bool HasOnlyPreCombineLookups(MongoQueryExpression mongo)
        => (!mongo.IsJoinQuery || mongo.Select is { HasConfirmedJoinLookup: true, JoinScope: { } scope } && scope.Levels.Count == mongo.Joins.Count)
           && mongo.Lookups.All(
               l => l.InjectAfterRoot
                    || mongo.Joins.Any(j => ReferenceEquals(j.Lookup, l))
                    || mongo.Select.UnwindSources.Any(s => ReferenceEquals(s.Lookup, l)))
           && !((mongo.Lookups.Count > 0 || mongo.Select.UnwindSources.Count > 0) && HoldsAnEntity(mongo));

    // Whether an operand projects an entity beside other values. The root has the joined documents in it, which would be compared too, and a joined
    // entity is projected under its join's alias, not its member's, so another operand's entity there may belong to another member.
    private static bool HoldsAnEntity(MongoQueryExpression mongo)
        => mongo.Select.Projection.Any(
            p => KeyValue(mongo.Select, p.Expression).AnyNode(
                node => MongoElementRefExpression.IsWholeRootDocument(node)
                        || node is MongoElementRefExpression { Path: var path }
                        && (mongo.Lookups.Any(l => l.As == path) || mongo.Select.UnwindSources.Any(s => s.InnerScopePath == path))));

    // A projected Distinct (Select(new {...}).Distinct(), Route == GroupBy) as a set-op operand; its $group + flattening
    // $project become its pre-combine pipeline. IsDistinct and IsGroupBy are mutually exclusive (a real GroupBy is
    // IsPlainGroupBySelect); PriorStage excludes a GroupBy nested on the Distinct.
    private static bool IsPlainDistinctSelect(MongoQueryExpression mongo)
        => IsPlainGroupedOperandSelect(mongo)
           && mongo.Select.IsDistinct
           && !mongo.Select.IsGroupBy
           // Same reason as IsPlainProjectedSelect: the Distinct keeps the flag of the Select it deduplicates.
           && !mongo.Select.HasClientEvaluatedProjectionLeaf;

    // A real GroupBy(key).Select(aggregate) as a set-op operand.
    private static bool IsPlainGroupBySelect(MongoQueryExpression mongo)
        => IsPlainGroupedOperandSelect(mongo)
           && mongo.Select.IsGroupBy
           // Every combined row is read through source1's shaper, which evaluates its own conditional or case mapping over source2's rows.
           && !mongo.Select.HasClientEvaluatedProjectionLeaf
           && !mongo.Select.HasClientCaseMappingProjectionLeaf;

    // The conjuncts IsPlainDistinctSelect and IsPlainGroupBySelect share: a Grouping-bearing GroupBy-route select with no
    // prior grouping, scalar cardinality or VectorSearch, and no lookups that the lowerer would leave out.
    private static bool IsPlainGroupedOperandSelect(MongoQueryExpression mongo)
        => mongo.Select.Route == NativeRoute.GroupBy
           && mongo.Select.Grouping != null
           && mongo.Select.PriorStage == null
           && mongo.Select.Cardinality == null
           && HasOnlyPreCombineLookups(mongo)
           && !mongo.CapturedExpression.ContainsVectorSearch();

    // A Select over joined or unwound rows leaves its constants and captured values to the shaper. The rows of the other operands need them in the
    // documents.
    private static void ProjectJoinedConstants(Expression shaper, MongoSelectDefinition select)
    {
        if (!select.HasConfirmedJoinLookup && select.UnwindSources.Count == 0 || !shaper.TryGetProjectionMembers(out var members))
            return;

        foreach (var (name, value) in members)
        {
            // Aliases that differ only in case would be renamed on the read side (MongoQueryExpression.AddToProjection).
            if (select.TryGetJoinedClientMember(name, out var reads) && reads.Count == 0
                && !members.Any(m => m.MemberName != name && string.Equals(m.MemberName, name, StringComparison.OrdinalIgnoreCase))
                && Translate(value) is { } constant)
                select.ProjectJoinedConstant(name, constant);
        }

        static MongoExpression? Translate(Expression value)
            => value is ConstantExpression constant
                ? new MongoConstantExpression(constant.Value, forSerialization: null)
                : MongoProjectionBindingExpressionVisitor.GetBoundQueryParameterName(value) is { } name
                    ? new MongoParameterExpression(name, forSerialization: null, valueType: value.Type)
                    : null;
    }

    // Finds the constant/parameter leaves that source1's shaper holds as values instead of reading them from the document, by alias (the
    // GroupBy route, and an earlier link of the set operation, already read them). False if one can't be read back as the same C# value.
    // A projected Distinct moves the projected values into its key parts but leaves the shaper as built, so its key parts are checked too.
    // Internal for NativeSetOperationConstantLeafRebindTests.
    internal static bool TryFindBakedInLeaves(
        ShapedQueryExpression source1, MongoQueryExpression mongo1, out IReadOnlyCollection<string> aliases)
    {
        var found = new HashSet<string>();
        aliases = found;

        foreach (var projection in mongo1.Select.Projection)
        {
            var value = mongo1.Select is { IsDistinct: true, Grouping: { } grouping }
                ? grouping.Key.FirstOrDefault(k => k.Name == projection.Alias)?.FieldRef ?? projection.Expression
                : projection.Expression;
            if (value is not (MongoConstantExpression or MongoParameterExpression))
                continue;

            Expression leaf;
            if (IsBareScalarOperand(source1, mongo1))
            {
                leaf = source1.ShaperExpression;
            }
            else if (TryGetShaperMembers(source1.ShaperExpression, mongo1, out var members)
                     && members.FirstOrDefault(m => m.MemberName == projection.Alias).Value is { } member)
            {
                leaf = member;
            }
            else
            {
                return false;
            }

            if (!IsReadBackUnchanged(leaf.Type) || !NativeSlotPopulator.TryProbeBareValueRenders(value, leaf.Type))
                return false;

            if (leaf.RemoveConvert() is not ProjectionBindingExpression)
                found.Add(projection.Alias);
        }

        return true;
    }

    // The members of a construction, also of one by a constructor whose arguments are its properties (a record), which is bound by index.
    private static bool TryGetShaperMembers(
        Expression shaper, MongoQueryExpression mongo, out IReadOnlyList<(string MemberName, Expression Value)> members)
        => shaper.TryGetProjectionMembers(out members)
           || mongo.Projection.Count > 0 && NativeGroupByBinder.IsKeyConstruction(shaper, out members!);

    // A DateTime reads back with another Kind, and a type without a default stored form can't be read by its type alone. A constant ulong, or enum of
    // uint or ulong, isn't sent as a property of the type is stored, or can't be read back.
    private static bool IsReadBackUnchanged(Type type)
    {
        type = type.UnwrapNullableType();
        return type.IsEnum
            ? Enum.GetUnderlyingType(type) is var underlying && underlying != typeof(uint) && underlying != typeof(ulong)
            : type.IsPrimitive && type != typeof(ulong)
               || type == typeof(decimal)
               || type == typeof(string);
    }

    // Replaces the leaves that TryFindBakedInLeaves found by reads of their alias. A shaper that is bound by member gets members, because
    // MongoQueryExpression.ApplyProjection flattens those only while nothing is bound by index.
    private static Expression ReadLeavesFromDocument(Expression shaper, MongoQueryExpression mongo1, IReadOnlyCollection<string> aliases)
    {
        if (!TryGetShaperMembers(shaper, mongo1, out var members))
            return Read(shaper.Type, new ProjectionMember(), aliases.Single());

        IReadOnlyList<MemberInfo>? infos = shaper is NewExpression construction
            ? construction.Members
            : ((MemberInitExpression)shaper).Bindings.Select(b => b.Member).ToList();
        return shaper.RebuildProjectionMembers(
            members.Select((m, i) => aliases.Contains(m.MemberName)
                    ? Read(m.Value.Type, infos is null ? null : new ProjectionMember().Append(infos[i]), m.MemberName)
                    : m.Value)
                .ToList());

        // The registered expression only stands for the value: one of its own for each leaf, because equal ones share an alias.
        Expression Read(Type type, ProjectionMember? member, string alias)
        {
            if (member is null || mongo1.Projection.Count > 0)
                return BindProjectionByAlias(mongo1, alias, Expression.Default(type));

            mongo1.AddProjectionMapping(member, Expression.Default(type));
            return new ProjectionBindingExpression(mongo1, member, type);
        }
    }

    // A bare scalar operand (Select(x => x.Id), GroupBy(..).Select(g => g.Count())): a single projected value whose shaper
    // isn't a construction. Detected by shape; IsBareProjection isn't set for a grouped g => g.Count().
    private static bool IsBareScalarOperand(ShapedQueryExpression source, MongoQueryExpression mongo)
        => mongo.Select.Projection is [{ Expression: not MongoDocumentConstructionExpression }]
           && source.ShaperExpression.RemoveConvert() is not (NewExpression or MemberInitExpression);

    // Whether two bare scalar operands with different aliases can be combined by re-aliasing source2's single projection to
    // source1's. The gate and the rewrite in TryTranslateSetOperation both use this (internal for
    // NativeSetOperationAliasAlignmentTests).
    // - Only a bare scalar: a construction's members are read by name, so its aliases must match (ProjectionShapesMatch).
    // - Default serialization on both sides: every combined row is read through source1's shaper, so a converted or
    //   non-default-representation column on either side would be read with the other side's serializer.
    internal static bool CanAlignBareScalarAliases(
        ShapedQueryExpression source1, MongoQueryExpression mongo1, ShapedQueryExpression source2, MongoQueryExpression mongo2)
        => IsBareScalarOperand(source1, mongo1)
           && IsBareScalarOperand(source2, mongo2)
           && ReadsOnlyDefaultSerializedFields(mongo1.Select)
           && ReadsOnlyDefaultSerializedFields(mongo2.Select);

    // A grouped operand's flattening projection reads the $group output, so its key parts and accumulator operands are what
    // reach the stored fields. The key-part conjunct is defence in depth (StoredSerialization.HasDefaultKeySerialization).
    private static bool ReadsOnlyDefaultSerializedFields(MongoSelectDefinition select)
        => select.Projection.All(p => MongoExpressionTranslator.AllFieldsDefaultSerialized(p.Expression))
           && (select.Grouping is not { } grouping
               // Converted to its own type as it is read from there (ReadNumbersAlike).
               || select.Projection.All(p => p.Expression is MongoConvertExpression)
               || (grouping.Key.All(k => MongoExpressionTranslator.AllFieldsDefaultSerialized(k.FieldRef))
                   && grouping.Accumulators.All(
                       a => a.Operand is null || MongoExpressionTranslator.AllFieldsDefaultSerialized(a.Operand))));

    // Operands must have the same top-level alias set: dedup and source-tagging compare whole projected documents. Field
    // refs may differ. EF already requires a common anonymous type, but one operand can have the members of a nested object under their own names where the other
    // has the object, so an alias must also be for the same member of the row.
    private static bool ProjectionShapesMatch(
        IReadOnlyList<MongoProjection> p1, IReadOnlyList<MongoProjection> p2)
    {
        if (p1.Count != p2.Count)
        {
            return false;
        }

        var aliases = new HashSet<(string, string)>(p1.Count);
        foreach (var projection in p1)
        {
            aliases.Add((projection.Alias, projection.MemberPath));
        }

        foreach (var projection in p2)
        {
            if (!aliases.Contains((projection.Alias, projection.MemberPath)))
            {
                return false;
            }
        }

        return true;
    }

    // Whether one operand's rows are single values, `Select(g => g.Key)`, and the other's have a value under the same alias as a member, `Select(g => new { _v = g.Key })`.
    private static bool OneIsAMemberOfItsRow(MongoSelectDefinition select1, MongoSelectDefinition select2)
    {
        return Clash(select1, select2) || Clash(select2, select1);

        static bool Clash(MongoSelectDefinition rows, MongoSelectDefinition other)
            => rows.Projection is [{ IsRow: true } row]
               && other.Projection is [{ IsRow: false }]
               && row.Expression.Type.GetMember(row.Alias, BindingFlags.Public | BindingFlags.Instance).Length > 0;
    }

    // Each alias's values must be stored the same way on both operands: dedup and Intersect/Except compare stored BSON, and
    // source1's shaper reads every combined row through source1's property serializer. Without this, Converted.Select(o =>
    // o.Status) (stored "Shipped") against Other.Select(o => o.Status) (stored 1) dedups nothing, intersects to empty, or throws
    // reading 1 as a string. Covers bare, wrapped and projected-Distinct operands (key part read back from "_id.<alias>"); a
    // real GroupBy key is already default-serialized. DateTimeKind is checked separately (NativeDateTimeKindReadBack).
    private static bool OperandSerializationsMatch(MongoSelectDefinition select1, MongoSelectDefinition select2)
    {
        foreach (var projection1 in select1.Projection)
        {
            // MongoProjection is a struct: an absent alias is default, with a null Expression.
            if (!Match(projection1.Expression, select2.Projection.FirstOrDefault(p => p.Alias == projection1.Alias).Expression))
                return false;
        }

        return true;

        bool Match(MongoExpression value1, MongoExpression? value2)
        {
            // The members of an object that an operand makes are stored one by one. Another operand's whole key has them in their default form
            // (NativeGroupByBinder.ReadKeyMember).
            var (object1, object2) = (KeyValue(select1, value1) as MongoDocumentConstructionExpression,
                value2 is null ? null : KeyValue(select2, value2) as MongoDocumentConstructionExpression);
            if ((object1 ?? object2) is { } made)
            {
                return made.Members.All(m =>
                {
                    var (member1, member2) = (Member(object1, m.MemberName), Member(object2, m.MemberName));
                    return (member1 is null ? Match(member2!, null) : Match(member1, member2))
                           // The first operand's shaper would read the other's null as the default of a non-nullable type.
                           && !(member2 is not null && !made.TypeOfMember(m.MemberName).IsNullableType()
                                && (Nullable.GetUnderlyingType(member2.Type) is not null
                                    || MongoAggregationExpressionRenderer.ReadsNullAsDefault(made.TypeOfMember(m.MemberName), member2)));
                });
            }

            // A TimeOfDay is a number of ticks, unlike any other TimeSpan (default string form): the combine would never find
            // them equal. Both sides TimeOfDay store it the same way.
            // Nor a character of a string and any other char, which TryStoreCharsAlike makes alike outside of an object.
            if (value2 is not null && !select1.Projection.Any(p => ReferenceEquals(p.Expression, value1))
                && MongoExpressionTranslator.IsCharAsString(value1) != MongoExpressionTranslator.IsCharAsString(value2))
                return false;

            return MongoDatePartExpression.IsTimeOfDay(value1) == (value2 is not null && MongoDatePartExpression.IsTimeOfDay(value2))
                   && StoredSerializationsMatch(StoredField(select1, value1), value2 is not null ? StoredField(select2, value2) : null);
        }

        static MongoExpression? Member(MongoDocumentConstructionExpression? made, string name)
            => made?.Members.FirstOrDefault(m => m.MemberName == name).Value;
    }

    // The server compares objects with the order of their members, which two constructions of a class can write differently. The lowerer gives those
    // that an operand projects the first operand's order (InOrderOf); an object in the key of a Distinct or GroupBy keeps its own.
    private static bool NewObjectsHaveOneMemberOrder(MongoSelectDefinition select1, MongoSelectDefinition select2)
    {
        return select1.Projection.All(
            p1 => MongoProjectedAliasScope.For(parameter: null, select2).Operands.All(
                operand => operand.Projection.FirstOrDefault(p => p.Alias == p1.Alias).Expression is not { } value
                           || HaveOneOrder(p1.Expression, value, operand)));

        bool HaveOneOrder(MongoExpression value1, MongoExpression value2, MongoSelectDefinition operand)
            => (value1, value2) is (MongoDocumentConstructionExpression made1, MongoDocumentConstructionExpression made2)
                ? made1.Members.All(
                    m1 => made2.Members.FirstOrDefault(m2 => m2.MemberName == m1.MemberName).Value is not { } member
                          || HaveOneOrder(m1.Value, member, operand))
                : MemberPaths(select1, value1).SequenceEqual(MemberPaths(operand, value2));

        static IEnumerable<string> MemberPaths(MongoSelectDefinition select, MongoExpression value)
            => KeyValue(select, value) switch
            {
                MongoDocumentConstructionExpression made
                    => made.Members.SelectMany(m => MemberPaths(select, m.Value).Select(path => (m.MemberName + "." + path).TrimEnd('.'))),
                // A constructed key, whose members are the parts of the `_id`.
                MongoElementRefExpression { Path: var path } when select.Grouping is { } grouping
                                                                 && (path == "_id" || path.StartsWith("_id.", StringComparison.Ordinal))
                    => grouping.Key.Where(k => path == "_id" ? k.Name != null : k.Name?.StartsWith(path["_id.".Length..] + ".", StringComparison.Ordinal) == true)
                        .Select(k => path == "_id" ? k.Name! : k.Name![(path.Length - "_id.".Length + 1)..]).DefaultIfEmpty(""),
                _ => [""]
            };
    }

    // A list of a group's values is equal only to itself in C#, but the server would deduplicate, intersect or subtract lists by their values.
    private static bool HoldsAGroupedList(MongoSelectDefinition select)
    {
        return select.Grouping != null && select.Projection.Any(p => Holds(p.Expression));

        static bool Holds(MongoExpression expression)
            => expression is MongoDocumentConstructionExpression construction
                ? construction.Members.Any(m => Holds(m.Value))
                : expression.Type != typeof(string)
                  && expression.Type != typeof(byte[])
                  && typeof(System.Collections.IEnumerable).IsAssignableFrom(expression.Type);
    }

    // `(object)o.Price` is read as the type that source1 boxes (CreateAliasRead), on source2's rows too. Where source2 boxes another type, only what is
    // stored can tell which one a row has, so the values of all operands must be stored as the type that they have in C#. And all but Concat compare the
    // values, so those of two types may not be stored alike. `alias` is that of the projection that has the value, which for a member of a nested object is
    // the member's too; null for a bare one.
    private static bool TryReadObjectsAlike(
        MongoSetOperationKind kind, Expression shaper1, MongoQueryExpression mongo1, Expression shaper2, MongoQueryExpression mongo2, string? alias = null)
    {
        if (TryGetObjectMembers(shaper1, mongo1, out var members1) && TryGetObjectMembers(shaper2, mongo2, out var members2))
        {
            return members1.All(
                m1 => members2.FirstOrDefault(m2 => m2.MemberName == m1.MemberName).Value is not { } value2
                      || TryReadObjectsAlike(kind, m1.Value, mongo1, value2, mongo2, m1.MemberName));
        }

        // Only one is an `object` in `new object[] { o.Id }` and `new object[] { o.Name }`: a string isn't cast.
        if (shaper1.Type != typeof(object) && shaper2.Type != typeof(object))
            return true;

        var (value1, value2) = (mongo1.GetProjected(shaper1), mongo2.GetProjected(shaper2));
        var (types1, types2) = (TypesOf(value1, mongo1), TypesOf(value2, mongo2));
        var types = types1.Union(types2).ToHashSet();
        if (kind != MongoSetOperationKind.Concat && StoredSerialization.CanBeStoredEqual(types))
            return false;

        // The rows of Intersect and Except are all source1's.
        if (kind is MongoSetOperationKind.Intersect or MongoSetOperationKind.Except || types2.Count == 0)
            return true;

        var isStoredAsItsType = !mongo1.ObjectsStoredAsOtherType.Contains(value1) && IsStoredAsItsType(value1, mongo1.Select, alias)
                                && !mongo2.ObjectsStoredAsOtherType.Contains(value2) && IsStoredAsItsType(value2, mongo2.Select, alias);
        if (types.Count == 1)
        {
            // For the next operand.
            if (!isStoredAsItsType)
                mongo1.ObjectsStoredAsOtherType.Add(value1);
            // Only a null in the first one, which doesn't tell the type.
            return isStoredAsItsType || types1.Count > 0;
        }

        // A binding of the value's own type isn't read through `object`.
        if (shaper1.RemoveConvert() is not ProjectionBindingExpression binding || binding.Type != typeof(object))
            return false;

        mongo1.ObjectsOfManyTypes[value1] = types;
        if (!isStoredAsItsType || mongo2.UnreadableObjects.Contains(value2))
            mongo1.UnreadableObjects.Add(value1);
        return true;
    }

    // Whether the rows have an object whose values of two types the server would take for equal, as in `numbers.Concat(longs).Distinct()`.
    private static bool HasObjectsStoredEqual(Expression shaper, MongoQueryExpression mongo)
        => TryGetObjectMembers(shaper, mongo, out var members)
            ? members.Any(m => HasObjectsStoredEqual(m.Value, mongo))
            : shaper.Type == typeof(object) && StoredSerialization.CanBeStoredEqual(TypesOf(mongo.GetProjected(shaper), mongo));

    // A nested object of a grouped result is projected as one.
    private static bool TryGetObjectMembers(
        Expression shaper, MongoQueryExpression mongo, out IReadOnlyList<(string MemberName, Expression Value)> members)
        => (mongo.GetProjected(shaper) is MongoDocumentConstructionExpression construction ? construction.OriginalExpression : shaper.RemoveConvert())
            .TryGetProjectionMembers(out members, allowPositionalConstructorArguments: true, allowContainerElements: true);

    private static IReadOnlySet<Type> TypesOf(Expression value, MongoQueryExpression mongo)
        => mongo.ObjectsOfManyTypes.GetValueOrDefault(value) ?? TypesOfObject(value, mongo.Select);

    /// <summary>
    /// The types that <paramref name="value"/> of <paramref name="select"/>, an <see cref="object"/>, can have. <c>g.Key</c> of <c>GroupBy(o => (object)o.Price)</c>
    /// has the one that the key selector casts.
    /// </summary>
    internal static IReadOnlySet<Type> TypesOfObject(Expression value, MongoSelectDefinition select)
        => StoredSerialization.TypesOfObject(
            select is { GroupKeyOverEarlierRows: { } overEarlierRows, PendingGroupKeySelector: { } keySelector }
            && FindCounterpart(keySelector.Body, overEarlierRows.Body, value) is { } written
                ? written
                : ReplaceGroupKey(value, select, out _, select.GroupKeyOverEarlierRows));

    // `(object)o.Level` for the `x.P` of a whole key `new { x.P, x.Rank }`, which is read member by member.
    private static Expression? FindCounterpart(Expression key, Expression written, Expression value)
        => ExpressionEqualityComparer.Instance.Equals(key, value) ? written
            : key.TryGetProjectionMembers(out var members) && written.TryGetProjectionMembers(out var writtenMembers)
                ? members.Zip(writtenMembers, (m, w) => FindCounterpart(m.Value, w.Value, value)).FirstOrDefault(found => found is not null)
                : null;

    /// <summary>
    /// The key of a grouping of rows that an earlier <c>Select</c> made, with what it made in the place of their members: <c>(object)o.Level</c> for <c>x.P</c>.
    /// </summary>
    private static Expression WriteOutKeyOfRows(ShapedQueryExpression source, LambdaExpression keySelector)
    {
        var mongo = (MongoQueryExpression)source.QueryExpression;
        var key = ReplacingExpressionVisitor.Replace(keySelector.Parameters[0], source.ShaperExpression, keySelector.Body);
        return ReplaceGroupKey(new ProjectedValueInliner(mongo).Visit(key), mongo.Select, out _);
    }

    private sealed class ProjectedValueInliner(MongoQueryExpression mongo) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => node is ProjectionBindingExpression && mongo.GetProjected(node) is var value && value.Type == node.Type ? value : node;
    }

    /// <summary>
    /// Whether <paramref name="value"/>, which <paramref name="select"/> projects as an <see cref="object"/> under <paramref name="alias"/> (null for a bare one),
    /// is read as the type that it has in C# from what the server gives, whichever of its types a row has.
    /// </summary>
    internal static bool IsStoredAsItsType(Expression value, MongoSelectDefinition select, string? alias)
    {
        return StoredSerialization.IsReadAsItsTypeWithoutSerializer(ReplaceGroupKey(value, select, out var hasUnknownKey))
               && !hasUnknownKey
               // All of them if the nested object is projected as one.
               && select.Projection.Where(p => p.Alias == alias || !select.Projection.Any(other => other.Alias == alias)).All(
                   p => (StoredField(select, p.Expression) is not { } field || StoredSerialization.HasDefaultKeySerialization(field.Property))
                        // A DateTime of another kind than UTC is stored like any other.
                        && (!TypesOfObject(value, select).Contains(typeof(DateTime))
                            || NativeDateTimeKindReadBack.FindForProjectionAlias(select, p.Alias) is null
                            && !NativeDateTimeKindReadBack.IsKindSensitiveProjection(select, p.Expression)));
    }

    /// <summary>
    /// <paramref name="value"/> with what the rows are grouped by in the place of <c>g.Key</c>, which doesn't tell what its key selector casts.
    /// </summary>
    private static Expression ReplaceGroupKey(
        Expression value, MongoSelectDefinition select, out bool hasUnknownKey, LambdaExpression? keyOverEarlierRows = null)
    {
        // The key of a grouping of other rows than documents is made of what an earlier stage gives.
        var keys = new GroupKeyReplacer(
            select.PriorStage is null && select.PriorRows.Count == 0 ? select.PendingGroupKeySelector : keyOverEarlierRows);
        var replaced = keys.Visit(value);
        hasUnknownKey = keys.HasUnknownKey;
        return replaced;
    }

    // Puts what a group is grouped by in the place of `g.Key`, which doesn't tell that the key is `(long)o.Count`, which is an int, or a quotient, a long.
    private sealed class GroupKeyReplacer(LambdaExpression? keySelector) : ExpressionVisitor
    {
        public bool HasUnknownKey { get; private set; }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Member is { Name: nameof(IGrouping<int, int>.Key), DeclaringType: { IsGenericType: true } type }
                && type.GetGenericTypeDefinition() == typeof(IGrouping<,>))
            {
                HasUnknownKey |= keySelector is null;
                return keySelector?.Body is { } key && key.Type == node.Type ? key : node;
            }

            var target = node.Expression is null ? null : Visit(node.Expression);
            if (target is null || target == node.Expression)
                return node;

            // `g.Key.Count` of a constructed key.
            if (FindMember(target, node.Member.Name) is { } value && value.Type == node.Type)
                return value;

            // `g.Key.Year`, `g.Key.Length`, `g.Key.Value`
            HasUnknownKey |= target.Type != typeof(string) && !target.Type.IsValueType || target is NewExpression { Arguments.Count: > 0 } or MemberInitExpression;
            return node.Update(target);
        }

        private static Expression? FindMember(Expression construction, string name)
            => construction.TryGetProjectionMembers(out var members)
                ? members.FirstOrDefault(m => m.MemberName == name).Value
                // A record: each argument is the property of its name.
                : construction is NewExpression { Members: null, Constructor: { } constructor } made
                  && Array.FindIndex(constructor.GetParameters(), p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) is >= 0 and var index
                    ? made.Arguments[index]
                    : null;

        // The shapers of entities aren't looked into.
        protected override Expression VisitExtension(Expression node)
            => node;
    }

    // A character of a string is text, and any other char a number, so the combine would never find them equal. A constant or captured character
    // beside one is sent as text too; a stored char can't be, so that declines. Changes the operands only when it returns true.
    private static bool TryStoreCharsAlike(MongoSelectDefinition select1, MongoSelectDefinition select2)
    {
        List<(MongoSelectDefinition Select, int Index, MongoExpression Expression)>? replacements = null;
        for (var index1 = 0; index1 < select1.Projection.Count; index1++)
        {
            // Bare scalars are paired whatever their aliases are.
            var index2 = select2.Projection.Count == 1 && select1.Projection.Count == 1
                ? 0
                : select2.Projection.ToList().FindIndex(p => p.Alias == select1.Projection[index1].Alias);
            if (index2 < 0)
                continue;

            var value1 = KeyValue(select1, select1.Projection[index1].Expression);
            var value2 = KeyValue(select2, select2.Projection[index2].Expression);
            if (MongoExpressionTranslator.MixesCharForms(value1) || MongoExpressionTranslator.MixesCharForms(value2))
                return false;

            var isText1 = MongoExpressionTranslator.IsCharAsString(value1);
            if (isText1 == MongoExpressionTranslator.IsCharAsString(value2))
                continue;

            var (select, index, other) = isText1 ? (select2, index2, value2) : (select1, index1, value1);
            // The other operands of a set operation there would keep their numbers.
            if (select.SetOperation is not null
                || !ReferenceEquals(other, select.Projection[index].Expression) || MongoExpressionTranslator.AsCharString(other) is not { } text)
                return false;

            (replacements ??= []).Add((select, index, text));
        }

        foreach (var (select, index, text) in replacements ?? [])
            select.ReplaceProjectionExpression(index, text);

        return true;
    }

    // Whole numbers that the operands store as different types of number (one as it is, another as a Double) are converted to their own type, wherever one
    // isn't stored as that. What follows then sees computed numbers. Returns what it replaced, for a query that is declined after all.
    private static IReadOnlyList<(MongoSelectDefinition Select, MongoProjection Stored)> ReadNumbersAlike(
        MongoSelectDefinition select1, MongoSelectDefinition select2)
    {
        var (operands1, operands2) = (MongoProjectedAliasScope.For(parameter: null, select1).Operands, MongoProjectedAliasScope.For(parameter: null, select2).Operands);
        List<(MongoSelectDefinition Select, MongoProjection Stored)> replaced = [];
        for (var index1 = 0; index1 < select1.Projection.Count; index1++)
        {
            // Bare scalars are paired whatever their aliases are.
            var isBare = select1.Projection.Count == 1 && select2.Projection.Count == 1;
            var (alias1, alias2) = (select1.Projection[index1].Alias, isBare ? select2.Projection[0].Alias : select1.Projection[index1].Alias);
            var values = operands1.Select(o => (Select: o, Index: IndexOf(o, alias1)))
                .Concat(operands2.Select(o => (Select: o, Index: IndexOf(o, alias2)))).ToList();
            if (values.Any(v => v.Index < 0))
                continue;

            var projections = values.Select(v => v.Select.Projection[v.Index]).ToList();
            if (projections.Any(p => p is { Expression: MongoDocumentConstructionExpression, RenderedAs: not null })
                || ReadAlike(values.Select((v, i) => (v.Select, projections[i].Expression)).ToList(), mustBeDefault: alias1 != alias2) is not { } alike)
                continue;

            for (var i = 0; i < values.Count; i++)
            {
                var (select, index) = values[i];
                if (ReferenceEquals(alike[i], projections[i].Expression))
                    continue;

                replaced.Add((select, projections[i]));
                select.ReplaceProjectionExpression(
                    index, alike[i], projections[i].RenderedAs is { } rendered ? new MongoConvertExpression(rendered, alike[i].Type) : null);
            }
        }

        return replaced;

        static int IndexOf(MongoSelectDefinition select, string alias)
            => select.Projection.ToList().FindIndex(p => p.Alias == alias);

        // The values as they are to be read, or null if there is nothing to convert or one can't be.
        static IReadOnlyList<MongoExpression>? ReadAlike(IReadOnlyList<(MongoSelectDefinition Select, MongoExpression Value)> values, bool mustBeDefault)
        {
            if (values.All(v => v.Value is MongoDocumentConstructionExpression))
                return ReadMembersAlike(values);

            var fields = values.Select(v => StoredField(v.Select, v.Value)).ToList();
            if (fields.All(IsStoredAsItself)
                || !mustBeDefault && fields.All(f => StoredSerializationsMatch(fields[0], f)) && !values.Any(v => IsAggregate(v.Select, v.Value)))
                return null;

            var converted = values.Select((v, i) => IsStoredAsItself(fields[i]) ? v.Value : AsOwnType(v.Value, fields[i]!.Property)).ToList();
            return converted.Contains(null) ? null : converted.OfType<MongoExpression>().ToList();
        }

        static IReadOnlyList<MongoExpression>? ReadMembersAlike(IReadOnlyList<(MongoSelectDefinition Select, MongoExpression Value)> values)
        {
            var made = values.Select(v => (MongoDocumentConstructionExpression)v.Value).ToList();
            var members = made.Select(m => m.Members.ToList()).ToList();
            var isChanged = false;
            foreach (var name in made[0].Members.Select(m => m.MemberName))
            {
                var indexes = members.Select(m => m.FindIndex(member => member.MemberName == name)).ToList();
                if (indexes.Any(i => i < 0)
                    || ReadAlike(values.Select((v, i) => (v.Select, members[i][indexes[i]].Value)).ToList(), mustBeDefault: false) is not { } alike)
                    continue;

                isChanged = true;
                for (var i = 0; i < members.Count; i++)
                    members[i][indexes[i]] = (name, alike[i]);
            }

            return isChanged ? made.Select((m, i) => new MongoDocumentConstructionExpression(m.OriginalExpression, members[i])).ToList() : null;
        }

        // A later operator can't compare it by a property, as it does the others that are stored alike.
        static bool IsAggregate(MongoSelectDefinition select, MongoExpression value)
            => value is MongoElementRefExpression { Path: var path } && select.Grouping?.Accumulators.Any(a => a.OutputField == path) == true;

        static bool IsStoredAsItself(MongoFieldExpression? field)
            => field is null || StoredSerialization.HasDefaultKeySerialization(field.Property);

        static MongoExpression? AsOwnType(MongoExpression value, IProperty property)
            => property.ClrType.UnwrapNullableType() is var type
               && (StoredOrdering.ComputationTypeOf(type) ?? MongoConvertExpression.NumberTypeOfEnum(type)) is { } number
               && (number == typeof(int) || number == typeof(long))
               && value.Type.UnwrapNullableType() == type
               && StoredOrdering.StoresClrValue(property)
                ? new MongoConvertExpression(WithoutProperty(value), value.Type) { ReadsOperandsAlike = true }
                : null;

        // A key or an accumulated value names its property for those that read it as it is stored.
        static MongoExpression WithoutProperty(MongoExpression value)
            => value switch
            {
                MongoElementRefExpression element => new MongoElementRefExpression(element.Path, element.Type, element.NullSafe, throwsOnNull: element.ThrowsOnNull),
                MongoConditionalExpression conditional => new MongoConditionalExpression(
                    conditional.Test, WithoutProperty(conditional.IfTrue), WithoutProperty(conditional.IfFalse)),
                _ => value
            };
    }

    // The value that a projected Distinct or GroupBy operand reads back from its key.
    private static MongoExpression KeyValue(MongoSelectDefinition select, MongoExpression value)
        => value is MongoElementRefExpression { Path: var path } && select.Grouping is { } grouping
           && (path == "_id" && grouping.Key.Count == 1
               ? grouping.Key[0]
               : grouping.Key.FirstOrDefault(k => k.Name != null && path == "_id." + k.Name)) is { FieldRef: { } key }
            ? key
            : value;

    // Both sides default-serialized (a computed value, null here, has no property and so no converter); or the same property;
    // or two properties stored identically (StoredSerialization.StoredAlike, shared with the anonymous-key join), e.g. two
    // HasConversion<string>() enums. A converter or representation against none, or two different ones, declines.
    private static bool StoredSerializationsMatch(MongoFieldExpression? field1, MongoFieldExpression? field2)
    {
        var default1 = field1 == null || StoredSerialization.HasDefaultKeySerialization(field1.Property);
        var default2 = field2 == null || StoredSerialization.HasDefaultKeySerialization(field2.Property);
        if (default1 && default2)
        {
            return true;
        }

        if (field1 == null || field2 == null)
        {
            return false;
        }

        return field1.Property == field2.Property
               || StoredSerialization.StoredAlike(field1.Property, field2.Property);
    }

    // The entity field whose stored value a projected operand's alias carries: the projected field itself, or, for a
    // projected Distinct/GroupBy operand, the key part its flattened "_id.<alias>" (or single-key "_id") reads.
    internal static MongoFieldExpression? StoredField(MongoSelectDefinition select, MongoExpression value)
        => value switch
        {
            MongoFieldExpression field => field,
            // `g.OrderBy(e => e.Date).First().City`
            MongoArrayItemExpression { Value.Property: { } property } item => new MongoFieldExpression(property, item.MemberPath ?? property.GetElementName()),
            // A marked Distinct key's flatten restores MISSING from the marker: $cond [marker, $$REMOVE, "_id.<alias>"]. Without
            // this a marked value-converted key (ClassifyMalformedFieldRead) would look default-serialized and match an operand
            // stored differently.
            MongoConditionalExpression { IfFalse: MongoElementRefExpression keyRef } when select is { IsDistinct: true, Grouping: not null }
                => StoredField(select, keyRef),
            MongoElementRefExpression { Path: var path } element when select.Grouping is { } grouping
                => (path == "_id" && grouping.Key.Count == 1
                        ? grouping.Key[0]
                        : grouping.Key.FirstOrDefault(k => k.Name != null && path == "_id." + k.Name)) switch
                    {
                        // `o.Customer.Fee` of an optional reference: the key isn't the field itself.
                        { ConvertedProperty: { } converted } => new MongoFieldExpression(converted, path),
                        var key => (key?.FieldRef ?? AccumulatedValue(grouping, path) ?? MemberOfKeyObject(element)) as MongoFieldExpression
                    },
            _ => null
        };

    // A member of a whole object in the key (`g.Key.Kind`) is stored there as in the object.
    private static MongoFieldExpression? MemberOfKeyObject(MongoElementRefExpression element)
        => element.ValueProperty is { } property && element.Path.StartsWith("_id.", StringComparison.Ordinal)
            ? new MongoFieldExpression(property, element.Path)
            : null;

    // What an accumulator collects or picks of each element (`$push`, `$first`), past the condition that leaves some out.
    private static MongoExpression? AccumulatedValue(MongoGrouping grouping, string outputField)
    {
        var operand = grouping.Accumulators.FirstOrDefault(a => a.OutputField == outputField)?.Operand;
        return operand is MongoConditionalExpression { IfFalse: MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath } } condition
            ? condition.IfTrue
            : operand;
    }
}
