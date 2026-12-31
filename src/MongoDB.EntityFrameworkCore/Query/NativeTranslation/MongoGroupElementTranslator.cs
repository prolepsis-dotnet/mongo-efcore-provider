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
/// Translates a GroupBy key part, accumulator operand, or element predicate for <see cref="NativeGroupByBinder"/>.
/// Over a plain collection this is the root-entity <see cref="MongoExpressionTranslator"/>; over a native join
/// scope (<see cref="MongoSelectDefinition.GroupByJoinScope"/>) each <c>TransparentIdentifier</c> hop chain resolves to one scope via
/// <see cref="NativeJoinScopeTranslator.TryTranslateSingleScope"/>. A body that this can't resolve, because it reads several documents of the row or an
/// object that a joined entity owns, and any body over the rows of a <c>SelectMany</c>, is resolved by <see cref="NativeJoinScopeTranslator.TryRewriteJoined"/>.
/// </summary>
/// <remarks>
/// In join mode a body may reference only the transparent-identifier element parameter; any other parameter declines
/// (the root translator resolves members by name, so an entity-typed parameter from a join that already projected
/// one side would silently read the wrong field). Parameter-free bodies use the root translator.
/// </remarks>
internal sealed class MongoGroupElementTranslator
{
    private readonly MongoExpressionTranslator _rootTranslator;
    private readonly MongoJoinScope? _joinScope;
    private readonly IReadOnlyList<MongoSelectDefinition>? _priorRows;

    // Whether the elements are the inner entities of the join scope (`Join(..).Select(x => x.Inner).Distinct()`), and not its rows.
    private readonly bool _elementIsInnerEntity;

    // The query, if the elements are the rows of a join or a SelectMany.
    private readonly MongoQueryExpression? _joinedRows;

    // The query, if the elements are documents of its root, whose related collections can be read (`g.Sum(c => c.Orders.Count())`).
    private readonly MongoQueryExpression? _referencedRows;

    internal MongoGroupElementTranslator(
        IEntityType rootEntityType, MongoJoinScope? joinScope, IReadOnlyList<MongoSelectDefinition> priorRows, bool elementIsInnerEntity = false,
        MongoQueryExpression? joinedRows = null, MongoQueryExpression? referencedRows = null)
    {
        _elementIsInnerEntity = elementIsInnerEntity;
        _joinedRows = joinScope is null || priorRows.Count > 0 || elementIsInnerEntity ? null : joinedRows;
        _rootTranslator = new MongoExpressionTranslator(rootEntityType);
        RootClrType = priorRows is [] or [{ GroupsToWholeDocument: true }] ? rootEntityType.ClrType : null;
        ElementEntityType = joinScope == null && priorRows.Count == 0 ? rootEntityType : null;
        _referencedRows = ElementEntityType is not null && referencedRows is { Select.PendingGroupLookups: not null } ? referencedRows : null;

        // A GroupBy over a prior finalized grouping reads the rows that stage gives, not the entity: the key parts of a projected Distinct, or the members of a
        // grouped Select or of a set operation, which can come from any operand (TryTranslateCore sets that scope for each lambda). A group of whole documents gives
        // entities. TranslateGroupBy never enables join mode then.
        if (priorRows is [{ IsDistinct: true, Grouping: var distinct }])
            _rootTranslator.DistinctAliasScope = distinct;
        else if (priorRows is [{ GroupsToWholeDocument: false }, ..])
            _priorRows = priorRows;

        _joinScope = priorRows.Count == 0 ? joinScope : null;
    }

    internal bool IsJoinScoped => _joinScope != null;

    /// <summary>The CLR type of the grouped root entity, if the elements are its documents: not the rows of a projection, also one that constructs the entity's class.</summary>
    internal Type? RootClrType { get; }

    /// <summary>The entity type of the grouped rows, if they are whole documents of the collection.</summary>
    internal IEntityType? ElementEntityType { get; }

    /// <summary>Whether the grouped join scope has any left-outer level (a row whose inner side may be unmatched).</summary>
    internal bool HasLeftOuterJoinLevel
    {
        get
        {
            if (_joinScope == null)
                return false;

            foreach (var level in _joinScope.Levels)
            {
                if (level.IsLeftOuter)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// In join mode, whether <paramref name="body"/> reads a join level whose row may be absent: a left-outer level, or
    /// (conservatively) any level chained after one. An unmatched row leaves the value missing, so an all-unmatched group reduces to <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// Not a standalone pre-check: it returns <see langword="false"/> for bodies with several free parameters or that can't be resolved,
    /// which is safe only because those also fail <see cref="TryTranslateValue"/>/<see cref="TryTranslate"/>. Call after a successful translation.
    /// </remarks>
    internal bool MayReadAnUnmatchedJoinSide(Expression body)
    {
        if (_joinScope == null)
            return false;

        if (ReadsUnwoundRows)
            return TryRewriteRow(body, out var row) && row.MayReadMissing;

        body = OverJoinedRow(body);
        var parameters = FreeParameters.Of(body);
        if (parameters.Count != 1)
            return false;

        if (!NativeJoinScopeTranslator.TryResolveSingleScopeIndex(_joinScope, parameters[0], body, out var scopeIndex))
            return TryRewriteRow(body, out var joined) && joined.MayReadMissing;

        for (var i = 0; i < scopeIndex; i++)
        {
            if (_joinScope.Levels[i].IsLeftOuter)
                return true;
        }

        return false;
    }

    /// <summary>
    /// In join mode, whether <paramref name="body"/> reads, anywhere in it, a member of an object that a joined entity may not have
    /// (<c>o.Customer.Home.Zone + 1</c>), or of a derived type of that entity. The value is null then, whatever its type.
    /// </summary>
    /// <remarks>
    /// Not of the root entity, nor in the rows of a <c>SelectMany</c>: a missing number there is read as its default, as without a join.
    /// </remarks>
    internal bool ReadsThroughOptionalObject(Expression body)
    {
        if (_joinScope is null || ReadsUnwoundRows || !TryRewriteRow(body, out var row))
            return false;

        var finder = new OptionalObjectFinder(row);
        finder.Visit(row.Body);
        return finder.Found;
    }

    /// <inheritdoc cref="MongoExpressionTranslator.IsStrictlyReadRowValue"/>
    internal bool IsStrictlyReadRowValue(Expression node)
        => _rootTranslator.IsStrictlyReadRowValue(node)
           // Of the rows of a grouped Select: `new { K = g.Key.Value }`.
           || _priorRows is [{ } groups]
           && node is ParameterExpression or MemberExpression
           && node.Type.IsValueType
           && !node.Type.IsNullableValueType()
           && FindRowParameter(node) is { } row
           && new MongoProjectedAliasScope(row, _priorRows) { IsGrouped = true }.TryGetProjection(node, out var projection)
           && projection.ReadsValueOfNullable
           && groups.SetOperation is null;

    /// <summary>Whether <paramref name="body"/> reads such a value anywhere in it.</summary>
    internal bool ReadsRowValueStrictly(Expression body)
        => (_rootTranslator.DistinctAliasScope is not null || _priorRows is not null) && ExpressionSearch.Contains(body, IsStrictlyReadRowValue);

    /// <summary>
    /// Whether one of them is read as if it always had a value, so that a comparison takes its null for less than every number. The null of a nullable property is known, and
    /// compares as false.
    /// </summary>
    internal bool ReadsRowValueUnguarded(Expression body)
        => ReadsRowValueStrictly(body)
           && ExpressionSearch.Contains(
               body, node => IsStrictlyReadRowValue(node)
                             && !(TryTranslateValue(node, out var value)
                                  && value is not MongoElementRefExpression { ThrowsOnNull: true }
                                  && MongoAggregationExpressionRenderer.MayBeNull(value)));

    /// <summary>
    /// Whether <paramref name="body"/> reads such a value that is the whole row, <c>Select(o =&gt; o.Customer.Rank).Distinct()</c>. <c>$max</c> and <c>$sum</c> leave its null out.
    /// </summary>
    internal bool ReadsBareRowStrictly(Expression body)
        => _rootTranslator.DistinctAliasScope is not null && ExpressionSearch.Contains(body, node => node is ParameterExpression && IsStrictlyReadRowValue(node));

    private sealed class OptionalObjectFinder(NativeJoinScopeTranslator.JoinedBody row) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (Found || node is null)
                return node;

            if (node.TryGetMemberOrEFProperty(out var receiver, out _))
            {
                while (receiver.RemoveConvert().TryGetMemberOrEFProperty(out var outer, out _))
                    receiver = outer;

                var root = receiver.RemoveConvert();
                Found = row.Read.Any(scope => scope.Path is not null && ReferenceEquals(scope.Parameter, root))
                        && row.Translator.CrossesOptionalHop(node, includeOwned: true);
            }

            return Found ? node : base.Visit(node);
        }
    }

    /// <summary>
    /// In join mode, whether <paramref name="translated"/> may read an unmatched join side (see <see cref="MayReadAnUnmatchedJoinSide"/>)
    /// through an operator that doesn't yield EF's null. EF null-propagates over the DefaultIfEmpty null, but on the server the
    /// side is missing: <c>$max</c> ignores it and <c>Math.Sign</c>'s <c>$switch</c> orders it below 0. Such a value must decline.
    /// </summary>
    /// <remarks>
    /// Same calling contract as <see cref="MayReadAnUnmatchedJoinSide"/>. The operator check is an allow-list
    /// (<see cref="PropagatesMissingAsNull"/>), so a node kind added later fails closed.
    /// </remarks>
    internal bool MayMiscomputeAnUnmatchedJoinSide(Expression body, MongoExpression translated)
        => !PropagatesMissingAsNull(translated) && MayReadAnUnmatchedJoinSide(body);

    /// <summary>
    /// Whether every operator in <paramref name="node"/> answers what EF answers when a read field is missing: null for propagating
    /// operators (arithmetic, <c>$toX</c>, math, date parts, <c>$trim</c>, <c>$replaceAll</c>, <c>$indexOfCP</c>, render-time null-guarded
    /// <c>$substrCP</c>/<c>$strLenCP</c>), the right operand for <c>$ifNull</c>, or <c>""</c> for the coalescing <c>$concat</c>.
    /// Anything not listed, including every condition (declined separately by <c>NativeGroupByBinder</c>'s <c>ConditionFinder</c>), is <see langword="false"/>.
    /// </summary>
    internal static bool PropagatesMissingAsNull(MongoExpression node)
        => node switch
        {
            MongoFieldExpression or MongoElementRefExpression or MongoOuterFieldExpression
                or MongoConstantExpression or MongoParameterExpression or MongoClockExpression => true,
            MongoBinaryExpression
            {
                Operator: MongoBinaryOperator.Add or MongoBinaryOperator.Subtract or MongoBinaryOperator.Multiply
                or MongoBinaryOperator.Divide or MongoBinaryOperator.IntegerDivide or MongoBinaryOperator.LongDivide
                or MongoBinaryOperator.Modulo
            } arithmetic => PropagatesMissingAsNull(arithmetic.Left) && PropagatesMissingAsNull(arithmetic.Right),
            MongoConvertExpression or MongoValueTextExpression => node.Children.All(PropagatesMissingAsNull),
            MongoMathExpression math => IsNullPropagatingMathFunction(math.Function) && math.Operands.All(PropagatesMissingAsNull),
            MongoDatePartExpression datePart => PropagatesMissingAsNull(datePart.Operand),
            // The check of a stored number fails for a missing one.
            MongoConstructedDateExpression constructed
                => constructed.Parts.All(part => PropagatesMissingAsNull(part) && !MongoConstructedDateExpression.IsStoredNumber(part)),
            MongoTimeZoneExpression timeZone => PropagatesMissingAsNull(timeZone.Operand),
            MongoCoalesceExpression coalesce => PropagatesMissingAsNull(coalesce.Left) && PropagatesMissingAsNull(coalesce.Right),
            MongoTrimExpression trim => PropagatesMissingAsNull(trim.Source) && (trim.Chars is null || PropagatesMissingAsNull(trim.Chars)),
            MongoReplaceExpression replace
                => PropagatesMissingAsNull(replace.Input) && PropagatesMissingAsNull(replace.Find)
                   && PropagatesMissingAsNull(replace.Replacement),
            MongoStringIndexOfExpression indexOf
                => PropagatesMissingAsNull(indexOf.Haystack) && PropagatesMissingAsNull(indexOf.Needle)
                   && (indexOf.Start is null || PropagatesMissingAsNull(indexOf.Start)),
            // $substrCP/$strLenCP are null-guarded at render (MongoAggregationExpressionRenderer.NullPropagating),
            // but only over the string: a missing start/length is still a server error, so those must be values.
            MongoSubstringExpression substring
                => PropagatesMissingAsNull(substring.Source) && IsValue(substring.Start)
                   && (substring.Length is null || IsValue(substring.Length)),
            MongoStringLengthExpression length => PropagatesMissingAsNull(length.Operand),
            // Each possibly-null operand is coalesced to "" at render, which is EF's concatenation of its null.
            MongoConcatExpression concat => concat.Operands.All(PropagatesMissingAsNull),
            _ => false
        };

    private static bool IsValue(MongoExpression node) => node is MongoConstantExpression or MongoParameterExpression;

    // Not Max/Min ($max/$min skip a missing operand) or Sign (its $switch orders a missing operand below 0). Also
    // MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead's test for an operator that absorbs a null behind a non-nullable type.
    internal static bool IsNullPropagatingMathFunction(MongoMathFunction function)
        => function is MongoMathFunction.Abs or MongoMathFunction.Ceiling or MongoMathFunction.Floor
            or MongoMathFunction.Exp or MongoMathFunction.Sqrt or MongoMathFunction.Truncate or MongoMathFunction.Round
            or MongoMathFunction.RoundDigits or MongoMathFunction.Ln or MongoMathFunction.Log10 or MongoMathFunction.Log2
            or MongoMathFunction.LogNewBase or MongoMathFunction.DegreesToRadians or MongoMathFunction.RadiansToDegrees
            or MongoMathFunction.Acos or MongoMathFunction.Acosh or MongoMathFunction.Asin or MongoMathFunction.Asinh
            or MongoMathFunction.Atan or MongoMathFunction.Atanh or MongoMathFunction.Cos or MongoMathFunction.Cosh
            or MongoMathFunction.Sin or MongoMathFunction.Sinh or MongoMathFunction.Tan or MongoMathFunction.Tanh
            or MongoMathFunction.Pow or MongoMathFunction.Atan2;

    /// <summary>
    /// Translates a value of a grouped row. Not one that is a <see cref="MongoComputedTime.ConstructedDate"/> of an earlier stage: the result of an
    /// accumulator over it isn't marked as one. A key is (<see cref="TryTranslateKeyValue"/>).
    /// </summary>
    internal bool TryTranslateValue(Expression body, [NotNullWhen(true)] out MongoExpression? result)
        => TryTranslateKeyValue(body, out result) && !MongoDatePartExpression.IsConstructedDate(result);

    internal bool TryTranslateKeyValue(Expression body, [NotNullWhen(true)] out MongoExpression? result)
        => TryTranslateCore(body, valueMode: true, out result);

    /// <summary>
    /// <c>new DateTime(x.When.Year, x.When.Month, 1)</c>, which only a group key may hold: a final <c>Select</c> constructs it on the client, and a
    /// <c>Distinct</c> compares its parts.
    /// </summary>
    internal bool TryTranslateConstructedDate(Expression body, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        if (body is UnaryExpression { NodeType: ExpressionType.Convert } relabel && relabel.Type == typeof(DateTime?))
            body = relabel.Operand;

        // Not the constructors that take a DateTimeKind, a calendar or ticks.
        if (body is not NewExpression { Constructor: { } constructor, Arguments: { Count: > 0 } arguments }
            || constructor.DeclaringType != typeof(DateTime)
            || arguments.Any(a => a.Type != typeof(int)))
            return false;

        var parts = new List<MongoExpression>();
        foreach (var argument in arguments)
        {
            if (!TryTranslateValue(argument, out var part))
                return false;

            parts.Add(part);
        }

        if (!MongoConstructedDateExpression.TryCreate(parts, out var constructed))
            return false;

        result = constructed;
        return true;
    }

    /// <summary>
    /// A whole owned object or complex value of a grouped row (<c>x.Address</c>, <c>l.Size</c>), which only a group key may hold: it is grouped by its contents.
    /// Not an owned type with a key of its own, which says which object it is.
    /// </summary>
    internal bool TryTranslateObject(Expression body, [NotNullWhen(true)] out MongoElementRefExpression? result)
    {
        result = null;
        while (body is IncludeExpression include)
            body = include.EntityExpression;

        if (ElementEntityType is null && _joinScope is null || !body.TryGetMemberOrEFProperty(out _, out _))
            return false;

        // A member that is stored as a field says where the object is, and what its type is.
        foreach (var member in body.Type.GetProperties().Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.GetMethod is { IsStatic: false }))
        {
            if (!TryTranslateField(Expression.Property(body, member), out var field)
                || field.ElementName.LastIndexOf('.') is not (> 0 and var end)
                || field.Property.DeclaringType is not { } type
                || type.ClrType != body.Type)
                continue;

            if (type is not IComplexType
                && !(type is IEntityType entityType && entityType.IsOwned() && !entityType.IsDocumentRoot()
                     && entityType.FindPrimaryKey()?.Properties.All(p => p.IsShadowProperty()) != false
                     && !HoldsKeyOfItsOwn(entityType)))
                return false;

            var value = new MongoOwnedValue(type, IsCollection: false);
            if (MongoAggregationExpressionRenderer.TryRenderOwnedContents(value, field.ElementName[..end]) is null)
                return false;

            result = new MongoElementRefExpression(field.ElementName[..end], body.Type, ownedValue: value);
            return true;
        }

        return false;
    }

    // Whether an owned type, or one inside it, has another key than the one it gets from its owner.
    private static bool HoldsKeyOfItsOwn(IEntityType entityType)
        => entityType.FindPrimaryKey()?.Properties.All(p => p.IsOwnedTypeKey()) == false
           || entityType.GetNavigations().Any(n => n.IsEmbedded() && HoldsKeyOfItsOwn(n.TargetEntityType));

    /// <summary>A <c>TimeOfDay</c> of a grouped row, which only a group key may hold (<see cref="MongoDatePartExpression.IsTimeOfDay"/>).</summary>
    internal bool TryTranslateTimeOfDay(Expression body, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        if (ReadsUnwoundRows && TryRewriteRow(body, out var row))
            return row.Translator.TryTranslateTimeOfDayLeaf(row.Body, out result);

        return (_joinScope == null || FreeParameters.Of(body).Count == 0)
               && TryEnterPriorRows(body)
               && _rootTranslator.TryTranslateTimeOfDayLeaf(body, out result);
    }

    internal bool TryTranslate(Expression body, [NotNullWhen(true)] out MongoExpression? result)
        => TryTranslateCore(body, valueMode: false, out result);

    internal bool TryTranslateField(Expression body, [NotNullWhen(true)] out MongoFieldExpression? result)
    {
        result = null;
        if (TryRewriteRow(body, out var row))
            return row.Translator.TryTranslateField(row.Body, out result);

        if (_joinScope != null && FreeParameters.Of(body).Count > 0 || !TryEnterPriorRows(body))
            return false;

        return _rootTranslator.TryTranslateField(body, out result);
    }

    private bool TryTranslateCore(Expression body, bool valueMode, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;

        if (!TryEnterPriorRows(body))
            return false;

        if (_joinScope == null)
        {
            // `g.Sum(r => r.Items.Count(x => x.Price > r.Rank))`: the accumulators and the key are computed for each document, so the row is its root.
            _rootTranslator.RowParam = ElementEntityType is null ? null : FindRowParameter(body);
            return (valueMode
                       ? _rootTranslator.TryTranslateValue(body, out result)
                       : _rootTranslator.TryTranslate(body, out result))
                   || TryTranslateOverReferencedCollections(body, valueMode, out result);
        }

        body = OverJoinedRow(body);
        var parameters = FreeParameters.Of(body);
        if (parameters.Count == 0)
        {
            return valueMode
                ? _rootTranslator.TryTranslateValue(body, out result)
                : _rootTranslator.TryTranslate(body, out result);
        }

        if (parameters.Count != 1 || !parameters[0].Type.IsTransparentIdentifierType())
            return false;

        if (!ReadsUnwoundRows && NativeJoinScopeTranslator.TryTranslateSingleScope(_joinScope, parameters[0], body, valueMode, out result))
            return true;

        result = null;
        return TryRewriteRow(body, out var row)
               && (valueMode ? row.TryTranslateValue(out result) : row.Translator.TryTranslate(row.Body, out result));
    }

    // On EF8 and EF9 a query parameter is a ParameterExpression too.
    private static ParameterExpression? FindRowParameter(Expression body)
        => FreeParameters.Of(body).Where(p => !NativeQueryParameter.TryGetQueryParameterName(p, out _)).ToList() is [var row] ? row : null;

    private bool TryTranslateOverReferencedCollections(Expression body, bool valueMode, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        return _referencedRows is { Select.PendingGroupLookups: { } lookups }
               && FindRowParameter(body) is { } element
               && element.Type == RootClrType
               && NativeReferencedCollectionBinder.TryTranslateGrouped(_referencedRows, element, body, valueMode, lookups, out result);
    }

    /// <summary>The documents of a grouped row of a join or a <c>SelectMany</c>, for <see cref="TryRewriteRow"/>.</summary>
    internal MongoExpressionTranslator.JoinedScope[]? TryGetRowScopes()
        => _joinedRows is null ? null : NativeJoinScopeTranslator.TryGetGroupedRowScopes(_joinedRows);

    private bool ReadsUnwoundRows => _joinedRows is { Select.UnwindSources.Count: > 0 };

    /// <summary>Rewrites an expression over a grouped row to read the documents of the row by the parameters of their scopes.</summary>
    internal bool TryRewriteRow(
        Expression body, [NotNullWhen(true)] out NativeJoinScopeTranslator.JoinedBody? row,
        MongoExpressionTranslator.JoinedScope[]? scopes = null)
    {
        row = null;
        return _joinedRows != null
               && FreeParameters.Of(body) is [var parameter]
               && NativeJoinScopeTranslator.TryRewriteJoined(_joinedRows, parameter, body, out row, rowScopes: scopes);
    }

    // `r => r.Region` over the inner entities becomes `ti => ti.Inner.Region`.
    private Expression OverJoinedRow(Expression body)
        => _elementIsInnerEntity && _joinScope is not null
           && FreeParameters.Of(body) is [var element] && element.Type == _joinScope.Levels[0].InnerEntityType.ClrType
            ? ReplacingExpressionVisitor.Replace(element, NativeJoinScopeTranslator.CreateInnerAccess(_joinScope), body)
            : body;

    // The rows of a grouped Select, or of a set operation, are known by the lambda's parameter.
    private bool TryEnterPriorRows(Expression body)
    {
        // The row of a Distinct over single values is the value: `Select(o => o.Rank).Distinct().GroupBy(x => x)`.
        if (_rootTranslator.DistinctAliasScope is not null)
            _rootTranslator.SelfParam = FindRowParameter(body);

        if (_priorRows == null)
            return true;

        var parameters = FreeParameters.Of(body);
        _rootTranslator.ProjectedAliasScope = new MongoProjectedAliasScope(parameters.Count == 1 ? parameters[0] : null, _priorRows) { IsGrouped = true };
        return parameters.Count <= 1;
    }

    // Parameters referenced by `body` but not declared by a lambda inside it.
    private sealed class FreeParameters : ExpressionVisitor
    {
        private readonly List<ParameterExpression> _found = [];
        private readonly HashSet<ParameterExpression> _declared = [];

        internal static IReadOnlyList<ParameterExpression> Of(Expression body)
        {
            var visitor = new FreeParameters();
            visitor.Visit(body);
            return visitor._found;
        }

        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            foreach (var p in node.Parameters)
                _declared.Add(p);
            return base.VisitLambda(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (!_declared.Contains(node) && !_found.Contains(node))
                _found.Add(node);
            return node;
        }
    }
}
