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
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

// Lambdas over a group: what g.Key stands for, and expressions that combine keys and aggregates.
internal static partial class NativeGroupByBinder
{
    /// <summary>
    /// Resolves <c>g.Key</c> or a member of a constructed key (<c>g.Key.Country</c>, <c>g.Key.Place.City</c>) to its path in the <c>$group</c>'s output and
    /// to the part of the key selector it stands for, which is a construction for the whole key or a nested one.
    /// </summary>
    private static bool TryResolveKeyAccess(
        Expression expr, GroupBindingScope scope, [NotNullWhen(true)] out string? path, [NotNullWhen(true)] out Expression? source)
    {
        path = null;
        source = null;

        if (expr is not MemberExpression { Expression: { } owner } member)
            return false;

        if (ReferenceEquals(owner, scope.GroupingParameter))
        {
            if (member.Member.Name != nameof(IGrouping<int, int>.Key))
                return false;

            path = GroupIdFieldName;
            source = scope.KeySelector.Body;
            return true;
        }

        if (!TryResolveKeyAccess(owner, scope, out var ownerPath, out var ownerSource)
            || !TryGetConstructedMember(ownerSource, member.Member.Name, member.Type, out var partName, out source))
            return false;

        path = ownerPath + "." + partName;
        return true;
    }

    /// <summary>
    /// The value a construction gives its member <paramref name="name"/>, and the name of its key part. A constructor argument belongs to the property that is
    /// named and typed like its parameter, as in a record.
    /// </summary>
    private static bool TryGetConstructedMember(
        Expression construction, string name, Type type, [NotNullWhen(true)] out string? partName, [NotNullWhen(true)] out Expression? value)
    {
        partName = null;
        value = null;
        if (!IsKeyConstruction(construction, out var members))
            return false;

        if (construction is NewExpression { Members: null, Constructor: { } constructor })
        {
            var parameters = constructor.GetParameters();
            var index = Array.FindIndex(
                parameters, p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.ParameterType == type);
            if (index < 0)
                return false;

            (partName, value) = members[index];
            return true;
        }

        foreach (var (memberName, memberValue) in members)
        {
            if (memberName == name)
            {
                (partName, value) = (memberName, memberValue);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a key, or a part of one, is a construction that is grouped by its members: an anonymous type, a member initializer, or a constructor whose
    /// parameters all are properties of the type (a record). What another constructor makes of its arguments isn't known.
    /// </summary>
    private static bool IsKeyConstruction(Expression node, [NotNullWhen(true)] out IReadOnlyList<(string MemberName, Expression Value)>? members)
    {
        if (node.TryGetProjectionMembers(out members, allowPositionalConstructorArguments: true)
            && (node is not NewExpression { Members: null, Constructor: { } constructor } construction
                || construction.Type.Assembly != typeof(object).Assembly
                && construction.Type.Assembly != typeof(global::MongoDB.Bson.BsonValue).Assembly
                && constructor.GetParameters().All(
                    p => construction.Type.GetProperties().Any(
                        property => property.PropertyType == p.ParameterType
                                    && string.Equals(property.Name, p.Name, StringComparison.OrdinalIgnoreCase)))))
        {
            return true;
        }

        members = null;
        return false;
    }

    /// <summary>
    /// Reads a key or a key part, for <see cref="MongoGroupValueExpression"/>s and for a member of the result that is one. The value of a property carries the
    /// property: it is read back and compared as that is stored.
    /// </summary>
    private static MongoElementRefExpression ReadKeyPart(string path, Type type, GroupBindingScope scope, bool throwsOnNull = false)
    {
        var part = FindKeyPart(path, scope);
        return new MongoElementRefExpression(
            path, type, valueProperty: part is null ? null : ValuePropertyOf(part.FieldRef, type), throwsOnNull: throwsOnNull && part is { ThrowsOnNull: true });
    }

    private static MongoGroupingKeyPart? FindKeyPart(string path, GroupBindingScope scope)
        => scope.KeyParts.FirstOrDefault(p => path == (p.Name is null ? GroupIdFieldName : GroupIdFieldName + "." + p.Name));

    /// <summary>The property whose stored value <paramref name="value"/> passes on unchanged, if it reads as <paramref name="type"/>.</summary>
    private static Microsoft.EntityFrameworkCore.Metadata.IProperty? ValuePropertyOf(MongoExpression value, Type type)
    {
        var property = value switch
        {
            MongoFieldExpression field => field.Property,
            MongoOuterFieldExpression outer => outer.Property,
            MongoElementRefExpression element => element.ValueProperty,
            _ => null
        };

        return property?.ClrType.UnwrapNullableType() == type.UnwrapNullableType() ? property : null;
    }

    /// <summary>
    /// Replaces <c>g.Key</c> in a lambda over the group's elements by the key selector over that element, whose value is the same for every element of the group.
    /// </summary>
    private static LambdaExpression ReplaceKeyInElementLambda(LambdaExpression lambda, GroupBindingScope scope)
        => lambda.Parameters is [var element] && element.Type == scope.KeySelector.Parameters[0].Type
            ? Expression.Lambda(new ElementKeyReplacer(scope, element).Visit(lambda.Body), element)
            : lambda;

    private sealed class ElementKeyReplacer(GroupBindingScope scope, ParameterExpression element) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
            => TryResolveKeyAccess(node, scope, out _, out var source)
                ? ReplacingExpressionVisitor.Replace(scope.KeySelector.Parameters[0], element, source)
                : base.VisitMember(node);

        protected override Expression VisitBinary(BinaryExpression node)
            => TryFoldKeyNullCheck(node, scope) ?? base.VisitBinary(node);
    }

    // A constructed key is never null.
    private static ConstantExpression? TryFoldKeyNullCheck(BinaryExpression node, GroupBindingScope scope)
    {
        if (node.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual))
            return null;

        var other = IsNull(node.Left) ? node.Right : IsNull(node.Right) ? node.Left : null;
        return other is not null
               && TryResolveKeyAccess(MongoExpressionTranslator.Unwrap(other), scope, out _, out var source)
               && source is NewExpression or MemberInitExpression
            ? Expression.Constant(node.NodeType == ExpressionType.NotEqual)
            : null;

        static bool IsNull(Expression side) => MongoExpressionTranslator.Unwrap(side) is ConstantExpression { Value: null };
    }

    /// <summary>
    /// Replaces the keys and aggregates in an expression over a group by <see cref="MongoGroupValueExpression"/>s, adding an accumulator for each aggregate.
    /// </summary>
    private sealed class GroupValueRewriter(
        GroupBindingScope scope, List<MongoGroupAccumulator> accumulators, Func<string> nextOutputField, bool readsValue) : ExpressionVisitor
    {
        private bool _failed;

        /// <summary><see langword="false"/> if something else reads the group, or an aggregate that has to throw for a group is only compared or sorted by.</summary>
        internal bool TryRewrite(Expression body, [NotNullWhen(true)] out Expression? result)
        {
            result = Visit(body);
            if (!_failed && !result.ReferencesParameter(scope.GroupingParameter))
                return true;

            result = null;
            return false;
        }

        protected override Expression VisitMember(MemberExpression node)
            => TryResolveKeyAccess(node, scope, out var path, out var source) && !IsKeyConstruction(source, out _) && source is not NewExpression { Arguments.Count: 0 }
                // The rows with a null key are still read when the key is, which throws for them.
                ? new MongoGroupValueExpression(ReadKeyPart(path, node.Type, scope, throwsOnNull: readsValue), node.Type)
                : base.VisitMember(node);

        protected override Expression VisitBinary(BinaryExpression node)
            => TryFoldKeyNullCheck(node, scope) ?? base.VisitBinary(node);

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (!node.ReferencesParameter(scope.GroupingParameter))
                return node;

            if (TryBindQuantifier(node, out var quantifier))
                return quantifier;

            var outputField = nextOutputField();
            if (!TryBindAccumulator(node, outputField, scope, out var accumulator, out var read))
                return base.VisitMethodCall(node);

            // A comparison of its null would be false, and a sort would put it first, where reading it throws.
            if (!readsValue && MongoAggregationExpressionRenderer.ReadsNullAsDefault(node.Type, read))
                _failed = true;

            accumulators.Add(accumulator);
            return new MongoGroupValueExpression(read, node.Type);
        }

        // g.Any(p), g.Where(p).Any(), g.All(p): how many elements there are of the kind that decides it.
        private bool TryBindQuantifier(MethodCallExpression node, [NotNullWhen(true)] out Expression? result)
        {
            result = null;
            if ((node.Method.DeclaringType != typeof(Queryable) && node.Method.DeclaringType != typeof(Enumerable))
                || node.Method.Name is not (nameof(Queryable.Any) or nameof(Queryable.All)))
                return false;

            var source = node.Arguments[0];
            var predicate = node.Arguments.Count == 2 ? node.Arguments[1].UnwrapLambdaFromQuote() : null;
            if (predicate is null
                && MongoExpressionTranslator.Unwrap(source) is MethodCallExpression { Method.Name: nameof(Queryable.Where), Arguments.Count: 2 } where)
            {
                source = where.Arguments[0];
                predicate = where.Arguments[1].UnwrapLambdaFromQuote();
            }

            if (!IsGroupingSource(source, scope.GroupingParameter))
                return false;

            // A group has at least one element.
            if (predicate is null)
            {
                result = Expression.Constant(true);
                return true;
            }

            if (!TryTranslateAccumulatorCondition(predicate, scope, out var condition))
                return false;

            var isAny = node.Method.Name == nameof(Queryable.Any);
            var outputField = nextOutputField();
            accumulators.Add(CountWhereAccumulator(outputField, condition, countMatches: isAny));
            var count = new MongoGroupValueExpression(new MongoElementRefExpression(outputField, typeof(int)), typeof(int));
            result = isAny
                ? Expression.GreaterThan(count, Expression.Constant(0))
                : Expression.Equal(count, Expression.Constant(0));
            return true;
        }
    }

    // Nothing in a rewritten lambda reads the entity, so an aliasless scope keeps a member that is left over from resolving against it by name.
    private static MongoExpressionTranslator CreateGroupValueTranslator(MongoQueryExpression mongoQ)
        => new(mongoQ.CollectionExpression.EntityType) { ProjectedAliasScope = new MongoProjectedAliasScope(Parameter: null, [mongoQ.Select]) };

    /// <summary>
    /// Resolves the operators on the groups (<see cref="MongoSelectDefinition.PendingGroupOps"/>) in the order written, with the accumulators for the aggregates in
    /// their lambdas. A filter that directly follows a sort goes ahead of it, which gives the same groups in the same order.
    /// </summary>
    private static bool TryResolveGroupOps(
        MongoQueryExpression mongoQ, GroupBindingScope scope, IReadOnlyList<PendingGroupOp> pending,
        out List<MongoSelectOp> ops, out List<MongoGroupAccumulator> accumulators)
    {
        ops = [];
        var filterAccumulators = new List<MongoGroupAccumulator>();
        accumulators = [];
        var filterCount = 0;
        var orderCount = 0;

        foreach (var op in pending)
        {
            switch (op)
            {
                case PendingGroupPaging { Op: var paging }:
                    ops.Add(paging);
                    break;

                case PendingGroupFilter { Predicate: var predicate }:
                    if (!TryTranslateGroupPredicate(
                            mongoQ, predicate, scope, filterAccumulators, () => $"__agg{filterCount++}", negate: false, out var condition))
                        return false;

                    var position = ops.Count > 0 && ops[^1] is MongoSortOp ? ops.Count - 1 : ops.Count;
                    if (position > 0 && ops[position - 1] is MongoMatchOp { Predicate: var earlier })
                        ops[position - 1] = new MongoMatchOp(new MongoBinaryExpression(MongoBinaryOperator.AndAlso, earlier, condition));
                    else
                        ops.Insert(position, new MongoMatchOp(condition));
                    break;

                // A key without parts makes one group.
                case PendingGroupSort when scope.KeyParts.Count == 0:
                    break;

                case PendingGroupSort { Keys: var keys }:
                    var orderings = new List<MongoOrdering>();
                    foreach (var (ascending, keySelector) in keys)
                    {
                        if (!TryTranslateGroupSortKey(mongoQ, keySelector, scope, accumulators, () => $"_orderAgg{orderCount++}", out var key))
                            return false;

                        orderings.Add(new MongoOrdering(key, ascending));
                    }

                    // The last of adjacent sorts decides.
                    if (ops.Count > 0 && ops[^1] is MongoSortOp)
                        ops.RemoveAt(ops.Count - 1);
                    ops.Add(new MongoSortOp(orderings));
                    break;
            }
        }

        accumulators.AddRange(filterAccumulators);
        return true;
    }

    private static bool TryTranslateGroupPredicate(
        MongoQueryExpression mongoQ, LambdaExpression predicate, GroupBindingScope scope, List<MongoGroupAccumulator> accumulators,
        Func<string> nextOutputField, bool negate, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        var predicateScope = scope with { GroupingParameter = predicate.Parameters[0] };
        if (!new GroupValueRewriter(predicateScope, accumulators, nextOutputField, readsValue: false).TryRewrite(predicate.Body, out var body)
            || !CreateGroupValueTranslator(mongoQ).TryTranslate(body, out var translated))
            return false;

        if (negate)
        {
            if (!MongoExpressionNegator.TryNegate(translated, out var negated)
                && !TryNegateGroupComparison(translated, out negated)
                && !CreateGroupValueTranslator(mongoQ).TryTranslate(Expression.Not(body), out negated))
                return false;

            translated = negated;
        }

        if (!MongoQueryLanguageRenderer.IsQueryDialectRenderable(translated) && !MongoAggregationExpressionRenderer.CanRender(translated))
            return false;

        result = translated;
        return true;
    }

    // Not a whole constructed key: it isn't comparable in LINQ, and a $sort on its sub-document would compare field by field.
    private static bool TryTranslateGroupSortKey(
        MongoQueryExpression mongoQ, LambdaExpression keySelector, GroupBindingScope scope, List<MongoGroupAccumulator> accumulators,
        Func<string> nextOutputField, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        var sortScope = scope with { GroupingParameter = keySelector.Parameters[0] };
        return new GroupValueRewriter(sortScope, accumulators, nextOutputField, readsValue: false).TryRewrite(keySelector.Body, out var body)
               && NativeSlotPopulator.TryTranslateAliasSortKey(CreateGroupValueTranslator(mongoQ), body, out result);
    }

    /// <summary>Translates a member of the result that computes with keys and aggregates (<c>g.Sum(..) / g.Count()</c>, <c>g.Key + "!"</c>).</summary>
    private static bool TryTranslateGroupComputation(
        MongoQueryExpression mongoQ, Expression value, GroupBindingScope scope, List<MongoGroupAccumulator> accumulators,
        Func<string> nextOutputField, [NotNullWhen(true)] out MongoExpression? result, out bool throwsOnNull)
    {
        result = null;
        throwsOnNull = false;

        // An accumulator of a value that is declined after all must not stay behind.
        var added = new List<MongoGroupAccumulator>();
        if (!new GroupValueRewriter(scope, added, nextOutputField, readsValue: true).TryRewrite(value, out var body)
            || !CreateGroupValueTranslator(mongoQ).TryTranslateValue(body, out var translated)
            || NativeProjectionBinder.IsMisreadWholeValueLeaf(translated)
            || !MongoAggregationExpressionRenderer.CanRender(translated)
            || MongoExpressionTranslator.MixesCharForms(translated))
            return false;

        var type = NativeSlotPopulator.UnwrapBoxingToObjectType(value);
        if (!NativeSlotPopulator.TryProbeBareValueRenders(translated, type))
            return false;

        if (MongoAggregationExpressionRenderer.ReadsNullAsDefault(type, translated))
        {
            if (MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead(type, translated) != NonNullableValueRead.ThrowOnNull)
                return false;

            throwsOnNull = true;
        }

        accumulators.AddRange(added);
        result = translated;
        return true;
    }
}
