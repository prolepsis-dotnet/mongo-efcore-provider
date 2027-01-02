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
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure; // IsEFPropertyMethod()
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;           // QueryableMethods
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.EntityFrameworkCore.Extensions;        // GetDocumentPath(), IsEmbedded()
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Serializers;       // BsonSerializerFactory
using IBsonArraySerializer = MongoDB.Bson.Serialization.IBsonArraySerializer;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// <see cref="MongoExpressionTranslator"/> — method-call recognizers (quantifiers, element counts, <c>Contains</c>,
/// string methods) and the scope guard that keeps a correlated element predicate out of the element-scoped translator.
/// </summary>
internal sealed partial class MongoExpressionTranslator
{
    internal enum MongoQuantifierKind
    {
        Any,
        All
    }

    // EF produces the Queryable spelling; the Enumerable spelling is accepted so hand-built trees translate the same.
    private static bool TryMatchQuantifierMethod(
        MethodCallExpression call,
        out MongoQuantifierKind kind,
        [NotNullWhen(true)] out Expression? source,
        out LambdaExpression? elementLambda)
    {
        kind = MongoQuantifierKind.Any;
        source = null;
        elementLambda = null;

        if (call.Method.Name == nameof(Enumerable.Any))
            kind = MongoQuantifierKind.Any;
        else if (call.Method.Name == nameof(Enumerable.All))
            kind = MongoQuantifierKind.All;
        else
            return false;

        var declaringType = call.Method.DeclaringType;
        if (declaringType != typeof(Enumerable) && declaringType != typeof(Queryable))
            return false;

        switch (call.Arguments.Count)
        {
            case 1:
                if (kind is not MongoQuantifierKind.Any)
                    return false;
                source = UnwrapAsQueryable(call.Arguments[0]);
                return true;

            case 2:
            {
                // The Queryable spelling quotes its lambda; the Enumerable spelling does not.
                var argument = call.Arguments[1];
                if (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote)
                    argument = quote.Operand;

                if (argument is not LambdaExpression { Parameters.Count: 1 } lambda)
                    return false;

                source = UnwrapAsQueryable(call.Arguments[0]);
                elementLambda = lambda;
                return true;
            }

            default:
                return false;
        }
    }

    private static bool TryMatchElementAggregateMethod(
        MethodCallExpression call,
        [NotNullWhen(true)] out string? mqlOperator,
        [NotNullWhen(true)] out Expression? source,
        [NotNullWhen(true)] out LambdaExpression? selector)
    {
        source = null;
        selector = null;
        mqlOperator = call.Method.Name switch
        {
            nameof(Enumerable.Sum) => "$sum",
            nameof(Enumerable.Min) => "$min",
            nameof(Enumerable.Max) => "$max",
            nameof(Enumerable.Average) => "$avg",
            _ => null
        };

        if (mqlOperator is null
            || (call.Method.DeclaringType != typeof(Enumerable) && call.Method.DeclaringType != typeof(Queryable)))
        {
            return false;
        }

        // c.Orders.Select(o => o.Total).Sum()
        var selecting = call.Arguments.Count == 1
            && UnwrapAsQueryable(call.Arguments[0]) is MethodCallExpression { Method.Name: nameof(Enumerable.Select), Arguments.Count: 2 } select
            && (select.Method.DeclaringType == typeof(Enumerable) || select.Method.DeclaringType == typeof(Queryable))
                ? select
                : call;
        if (selecting.Arguments.Count != 2)
            return false;

        var argument = selecting.Arguments[1];
        if (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote)
            argument = quote.Operand;

        if (argument is not LambdaExpression { Parameters.Count: 1 } lambda)
            return false;

        source = UnwrapAsQueryable(selecting.Arguments[0]);
        selector = lambda;
        return true;
    }

    // `c.Orders.Max(o => o.PlacedAt)`: a Min or Max that returns a stored value of the referenced elements, which a constant beside it is
    // serialized like.
    private MongoExpression? TranslateReferencedElementReduction(Expression node)
        => ReferencedCollectionResolver is not null
           && UnwrapNullableValue(node) is MethodCallExpression { Method.Name: nameof(Enumerable.Min) or nameof(Enumerable.Max) } call
           && TryMatchElementAggregateMethod(call, out var mqlOperator, out var source, out var selector)
           && TranslateReferencedArrayAggregate(call, mqlOperator, source, selector) is MongoArrayReduceExpression { Element: not null } reduction
            ? reduction
            : null;

    /// <summary>
    /// <c>Sum</c>/<c>Min</c>/<c>Max</c>/<c>Average</c> of one element property over a referenced collection, as the
    /// array operator over the looked-up array path (<c>{ $sum: "$_lookup_Orders.Total" }</c>). An empty array gives
    /// <c>0</c> for <c>$sum</c> and <c>null</c> for the others (LINQ's answer for a nullable result; a non-nullable
    /// result reads that <c>null</c> strictly and throws, as LINQ does).
    /// </summary>
    /// <remarks>
    /// Only the referenced-collection resolver feeds this; owned collections stay declined. The selector must be one
    /// property stored as itself, so the server's reduction is the CLR one (<see cref="StoredOrdering"/>): a number, or for <c>Min</c> and
    /// <c>Max</c> anything else that has an order (a date, text, an enum), because the result is one of the stored values.
    /// </remarks>
    private MongoExpression? TranslateReferencedArrayAggregate(
        MethodCallExpression call, string mqlOperator, Expression source, LambdaExpression selector)
    {
        if (ReferencedCollectionResolver?.Invoke(Unwrap(source)) is not { } referenced)
            return null;

        // The aggregate reads the elements.
        referenced.RecordUse?.Invoke(ReferencedUse.Array);

        // A cast that can change the number (`(int)o.Total`) is computed for each element.
        var body = UnwrapValuePreservingCasts(selector.Body);
        if (!body.TryGetMemberOrEFProperty(out var receiver, out var name)
            || !ReferenceEquals(receiver.RemoveConvert(), selector.Parameters[0])
            || referenced.ElementType.FindProperty(name) is not { } property
            || property.IsShadowProperty())
        {
            return TranslateReferencedComputedAggregate(call, mqlOperator, referenced, selector);
        }

        var underlying = property.ClrType.UnwrapNullableType();
        var returnsElement = mqlOperator is "$min" or "$max"
            && StoredSerialization.HasDefaultKeySerialization(property) && call.Type.UnwrapNullableType() == underlying;
        if (underlying != typeof(int) && underlying != typeof(long) && underlying != typeof(double)
            && underlying != typeof(decimal) && underlying != typeof(float)
            // The server would compare the documents that DateTimeOffsets are stored as, not the instants (#324).
            && !(returnsElement && typeof(IComparable).IsAssignableFrom(underlying) && underlying != typeof(DateTimeOffset)))
        {
            return TranslateReferencedComputedAggregate(call, mqlOperator, referenced, selector);
        }

        var preserved = mqlOperator is "$sum" or "$avg"
            ? StoredOrdering.PreservesClrValueForNumericReduction(property)
            : StoredOrdering.PreservesClrOrderingForAggregateAndSort(property);
        if (!preserved || (property.GetValueConverter() is not null && !StoredSerialization.HasDefaultKeySerialization(property)))
            return TranslateReferencedComputedAggregate(call, mqlOperator, referenced, selector);

        var field = new MongoFieldExpression(property, LookupExpression.GetFieldPath(property));
        var reduced = ExactDecimal.EnsureReduced(mqlOperator, field, call.Type);
        return ReferenceEquals(reduced, field)
            ? new MongoArrayReduceExpression(
                mqlOperator, $"{referenced.ArrayPath}.{field.ElementName}", call.Type,
                returnsElement ? ForProperty(property, property.ClrType) : null)
            : new MongoMappedArrayReduceExpression(mqlOperator, referenced.ArrayPath, reduced, call.Type);
    }

    /// <summary>
    /// <c>Sum</c>/<c>Min</c>/<c>Max</c>/<c>Average</c> of a value computed from the element (<c>c.Orders.Sum(o =&gt; o.Paid ? o.Total : 0)</c>,
    /// <c>c.Orders.Max(o =&gt; o.PlacedAt.Month)</c>), as the reduction of a per-element <c>$map</c> over the looked-up array
    /// (<see cref="MongoMappedArrayReduceExpression"/>).
    /// </summary>
    /// <remarks>
    /// The reduction skips an element whose value is null, as EF Core's aggregates do, and <c>$min</c>, <c>$max</c> and <c>$avg</c> of nothing else are
    /// null, which a non-nullable result reads strictly. So a null may reach the reduction, but not be taken for something else on the way
    /// (<c>Math.Max(null, 1)</c>): that declines. <c>Min</c> and <c>Max</c> also take text, dates and bools.
    /// </remarks>
    private MongoExpression? TranslateReferencedComputedAggregate(
        MethodCallExpression call, string mqlOperator, ReferencedCollectionSource referenced, LambdaExpression selector)
    {
        var underlying = call.Type.UnwrapNullableType();
        if (!IsNumericClrType(underlying)
            && !(mqlOperator is "$min" or "$max" && (underlying == typeof(string) || underlying == typeof(DateTime) || underlying == typeof(bool) || underlying.IsEnum)))
        {
            return null;
        }

        if (!TryCreateElementPredicateTranslator(selector, referenced.ElementType, out var elementTranslator, out _, readsMissingAsNull: true)
            || !elementTranslator.TryTranslateValue(selector.Body, out var element)
            || !MongoAggregationExpressionRenderer.CanRender(element)
            || MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead(selector.ReturnType, element) == NonNullableValueRead.Decline)
        {
            return null;
        }

        return new MongoMappedArrayReduceExpression(
            mqlOperator, referenced.ArrayPath, ExactDecimal.EnsureReduced(mqlOperator, element, call.Type), call.Type);
    }

    /// <summary>
    /// <c>c.Orders.MinBy(o =&gt; key).Member</c> / <c>MaxBy</c> over a referenced collection, as nav-expansion lowers it:
    /// <c>Where(Orders, correlation).OrderBy(o =&gt; key).Select(o =&gt; o.Member).FirstOrDefault()</c>. The value is the member of the element
    /// with the smallest (largest) key, the first of them on a tie (<see cref="MongoMappedArrayReduceExpression.MinByOperator"/>); an empty
    /// group answers <see langword="null"/>, or the default of a type that isn't nullable.
    /// </summary>
    /// <remarks>
    /// The key is translated in the element's own scope and may read the collections its element is correlated with
    /// (<c>5 + o.OrderDetails.Max(d =&gt; d.ProductID)</c>, or another <c>MinBy</c>): those become keyed lookups inside the sub-pipeline of
    /// the element array (<see cref="LookupExpression.ElementNestedLookups"/>), so each element carries the arrays the key reads. Nothing
    /// is staged until every part has translated. The key must be a CLR-ordered value and neither lambda may read the enclosing entity
    /// (the subquery's correlation does, and is resolved by the binder's resolver).
    /// </remarks>
    private MongoExpression? TranslateReferencedOrderedFirst(MethodCallExpression call)
    {
        if (call.Method.DeclaringType != typeof(Queryable)
            || call.Arguments.Count != 1
            || ReferencedCollectionWithNestedResolver is not { } resolveWithNested
            || UnwrapAsQueryable(call.Arguments[0]) is not MethodCallExpression
            {
                Method: { Name: nameof(Queryable.Select), DeclaringType: var selectDeclaring },
                Arguments: [var ordered, var memberArgument]
            }
            || selectDeclaring != typeof(Queryable)
            || memberArgument.UnwrapLambdaFromQuote() is not { Parameters.Count: 1 } memberLambda
            || ordered is not MethodCallExpression
            {
                Method: { Name: nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending), DeclaringType: var orderDeclaring } orderMethod,
                Arguments: [var source, var keyArgument]
            }
            || orderDeclaring != typeof(Queryable)
            || keyArgument.UnwrapLambdaFromQuote() is not { Parameters.Count: 1 } keyLambda
            || !NativeCorrelationMatcher.TryMatchRootWhereChain(UnwrapAsQueryable(source), out var root, out _))
        {
            return null;
        }

        var elementType = root.EntityType;
        var keyParameter = keyLambda.Parameters[0];
        var memberParameter = memberLambda.Parameters[0];

        // Single-scope translation resolves a member by name, so a lambda reading anything but its own element must not be translated.
        if (ReferencesEnclosingScope(keyLambda.Body, keyParameter, out _) || ReferencesEnclosingScope(memberLambda.Body, memberParameter, out _))
            return null;

        // The member: a plain, default-stored top-level field of the element (a nullable widening of it is peeled).
        var memberBody = memberLambda.Body;
        if (memberBody is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Operand: var widened } widening
            && Nullable.GetUnderlyingType(widening.Type) == widened.Type)
        {
            memberBody = widened;
        }

        if (!memberBody.TryGetMemberOrEFProperty(out var memberReceiver, out _)
            || !ReferenceEquals(memberReceiver, memberParameter)
            || !new MongoExpressionTranslator(elementType, memberParameter).TryTranslateField(memberBody, out var member)
            || !StoredSerialization.HasDefaultKeySerialization(member.Property))
        {
            return null;
        }

        var nestedLookups = new List<LookupExpression>();
        var keyTranslator = CreateElementScopeTranslator(elementType, keyParameter, nestedLookups);
        if (!keyTranslator.TryTranslateValue(keyLambda.Body, out var key)
            || !StoredOrdering.SortKeyPreservesClrOrdering(key)
            || !MongoAggregationExpressionRenderer.CanRender(key))
        {
            return null;
        }

        if (resolveWithNested(UnwrapAsQueryable(source), nestedLookups) is not { } referenced || referenced.ElementType != elementType)
            return null;

        // The selected element's key and member are read from the elements.
        referenced.RecordUse?.Invoke(ReferencedUse.Array);

        var selected = new MongoMappedArrayReduceExpression(
            orderMethod.Name == nameof(Queryable.OrderBy)
                ? MongoMappedArrayReduceExpression.MinByOperator
                : MongoMappedArrayReduceExpression.MaxByOperator,
            referenced.ArrayPath, key, call.Type, member);

        // `Select(o => o.Quantity).FirstOrDefault()` is 0 for no elements. EF makes the selector nullable for `MinBy(..).Quantity`.
        return call.Type.IsValueType && !call.Type.IsNullableValueType()
            ? new MongoCoalesceExpression(selected, new MongoConstantExpression(Activator.CreateInstance(call.Type), forSerialization: null))
            : selected;
    }

    // A translator for a lambda over an element of a referenced collection, which resolves the collections its element is correlated with
    // (`Where(OrderDetails, d => d.OrderID == o.OrderID)`) to keyed lookups collected into `collector`, to be run inside the element's
    // array. Only a plain correlation resolves: no extra filter, no condition on a side.
    private static MongoExpressionTranslator CreateElementScopeTranslator(
        IEntityType elementType, ParameterExpression parameter, List<LookupExpression> collector)
    {
        var translator = new MongoExpressionTranslator(elementType, parameter) { IsElementScope = true };
        translator.ReferencedCollectionWithNestedResolver
            = (source, subLookups) => ResolveElementScopeCollection(elementType, parameter, source, subLookups, collector);
        translator.ReferencedCollectionResolver = source => ResolveElementScopeCollection(elementType, parameter, source, [], collector);
        return translator;
    }

    private static ReferencedCollectionSource? ResolveElementScopeCollection(
        IEntityType elementType,
        ParameterExpression parameter,
        Expression source,
        IReadOnlyList<LookupExpression> subLookups,
        List<LookupExpression> collector)
    {
        if (!NativeCorrelationMatcher.TryMatchRootWhereChain(source, out var root, out var wheres)
            || wheres.Count != 1
            || !NativeCorrelationMatcher.TryMatchCorrelation(
                wheres[0].Body, elementType, parameter, root.EntityType, out var keyParts, out var conditions)
            || !conditions.IsEmpty)
        {
            return null;
        }

        var lookup = NativeCorrelationMatcher.BuildCorrelatedArrayLookup(root.EntityType, keyParts);
        if (subLookups.Count > 0)
        {
            // The alias says which arrays an element holds: the same sub-lookups share it, different ones get their own.
            var baseAlias = lookup.As + "_n";
            var existing = collector.FirstOrDefault(
                l => l.As.StartsWith(baseAlias, StringComparison.Ordinal) && LookupExpression.SameNestedLookups(l.ElementNestedLookups, subLookups));
            lookup = existing ?? NativeCorrelationMatcher.BuildCorrelatedArrayLookup(
                root.EntityType, keyParts, aliasSuffix: "_n" + (collector.Count(l => l.As.StartsWith(baseAlias, StringComparison.Ordinal)) + 1),
                nestedLookups: subLookups);
        }

        if (collector.All(l => l.As != lookup.As))
            collector.Add(lookup);

        return new ReferencedCollectionSource(lookup.As, root.EntityType);
    }

    // Leaves out the casts that keep the number: to a nullable or wider type, and between an enum and its number.
    private static Expression UnwrapValuePreservingCasts(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } cast)
        {
            var from = NumberType(cast.Operand.Type);
            var to = NumberType(cast.Type);
            if (from != to && !IsWideningNumericConvert(from, to))
                break;

            expression = cast.Operand;
        }

        return expression;

        static Type NumberType(Type type)
            => type.UnwrapNullableType() is { IsEnum: true } enumType ? Enum.GetUnderlyingType(enumType) : type.UnwrapNullableType();
    }

    private static bool IsNumericClrType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(double)
               || underlying == typeof(decimal) || underlying == typeof(float);
    }

    /// <summary>
    /// Matches an element count over a collection (<c>.Count</c>, <c>Count()</c>/<c>LongCount()</c>, with or without a
    /// predicate), yielding the source and the predicate lambda (<see langword="null"/> if none).
    /// </summary>
    /// <remarks>
    /// Must stay pure: <see cref="TranslateComparison"/> can call it twice per query. Name-based matching is safe
    /// against a mapped scalar named <c>Count</c> because every match is gated on
    /// <see cref="TryResolveEmbeddedCollectionPath(Expression, out string?, out ITypeBase?, out bool)"/>.
    /// </remarks>
    internal static bool TryMatchCountExpression(
        Expression node,
        [NotNullWhen(true)] out Expression? source,
        out LambdaExpression? predicate)
    {
        source = null;
        predicate = null;

        if (node.Type != typeof(int) && node.Type != typeof(long))
            return false;

        switch (node)
        {
            // b.Posts.Count: hand-built trees only; EF normalizes it into the call form.
            case MemberExpression { Member: PropertyInfo { Name: nameof(List<int>.Count) }, Expression: { } receiver }:
                source = UnwrapAsQueryable(receiver);
                return true;

            case UnaryExpression { NodeType: ExpressionType.ArrayLength, Operand: { } arrayOperand }:
                source = arrayOperand;
                return true;

            // Member form of an array's length. Arrays only: string.Length must not match.
            case MemberExpression { Member: PropertyInfo { Name: nameof(Array.Length) }, Expression: { Type.IsArray: true } arrayReceiver }:
                source = arrayReceiver;
                return true;

            case MethodCallExpression { Arguments.Count: 1 } call
                when call.Method.Name is nameof(Enumerable.Count) or nameof(Enumerable.LongCount)
                     && (call.Method.DeclaringType == typeof(Enumerable)
                         || call.Method.DeclaringType == typeof(Queryable)):
                source = UnwrapAsQueryable(call.Arguments[0]);
                return true;

            // Compared as generic method definitions (a constructed instantiation is never reference-equal to the open one).
            case MethodCallExpression { Arguments.Count: 2 } call when IsCanonicalCountWithPredicate(call.Method):
                source = UnwrapAsQueryable(call.Arguments[0]);
                predicate = call.Arguments[1].UnwrapLambdaFromQuote();
                return true;

            default:
                return false;
        }
    }

    // Both declaring types are admitted; UnwrapLambdaFromQuote handles the quoted and unquoted lambdas.
    internal static bool IsCanonicalCountWithPredicate(MethodInfo method)
    {
        if (!method.IsGenericMethod)
            return false;

        var definition = method.GetGenericMethodDefinition();
        return definition == QueryableMethods.CountWithPredicate
            || definition == QueryableMethods.LongCountWithPredicate
            || definition == EnumerableMethods.CountWithPredicate
            || definition == EnumerableMethods.LongCountWithPredicate;
    }

    /// <summary>
    /// Builds the translator for an embedded-collection element predicate over <paramref name="elementType"/> (an owned
    /// element's entity type or a complex collection's complex type): single-scope when uncorrelated, two-scope
    /// (<paramref name="isCorrelated"/>) when its free parameters are documents that <see cref="TryGetEnclosingScopes"/> knows. Any other
    /// correlation declines.
    /// </summary>
    /// <remarks>
    /// The identity guard is load-bearing: single-scope <see cref="TryResolveMember"/> resolves by name, so an enclosing
    /// member sharing a name with an element member would silently retarget to the element.
    /// </remarks>
    private bool TryCreateElementPredicateTranslator(
        LambdaExpression predicate, ITypeBase elementType,
        [NotNullWhen(true)] out MongoExpressionTranslator? translator, out bool isCorrelated, bool readsMissingAsNull = false)
    {
        translator = null;
        isCorrelated = ReferencesEnclosingScope(predicate.Body, predicate.Parameters[0], out var freeParams);
        if (!isCorrelated)
        {
            translator = new MongoExpressionTranslator(elementType) { ReadsMissingAsNull = readsMissingAsNull };
            return true;
        }

        if (!TryGetEnclosingScopes(freeParams, out var outerScopes))
            return false;

        translator = new MongoExpressionTranslator(elementType, outerScopes) { ReadsMissingAsNull = readsMissingAsNull };
        return true;
    }

    /// <summary>
    /// The documents that a lambda over the elements of an array may read besides its element, if <paramref name="read"/>, its free parameters, are
    /// among them. Each is read from the root of the row, at any depth (<see cref="MongoOuterFieldExpression"/>, EF-446).
    /// </summary>
    /// <remarks>
    /// Those are the documents of a joined row, or the one that <see cref="SelfParam"/> or <see cref="RowParam"/> stands for, or on a translator for an element the ones that it
    /// has itself; an element in between declines. The document must be an ENTITY: a correlation from inside a complex element scope has none to resolve
    /// against. One that a left join can leave out declines, because its members would be missing and not null.
    /// </remarks>
    private bool TryGetEnclosingScopes(IReadOnlyList<ParameterExpression> read, [NotNullWhen(true)] out IReadOnlyList<JoinedScope>? scopes)
    {
        scopes = IsElementScope ? null
            : (SelfParam ?? RowParam) is not { } row ? _outerScopes
            : _joinedScopes ?? (ResolveScopeEntityType(row) is IEntityType entityType ? [new JoinedScope(row, entityType, Path: null, MayBeMissing: false)] : null);
        return scopes is { } known && read.All(parameter => known.Any(s => !s.MayBeMissing && ReferenceEquals(s.Parameter, parameter)));
    }

    /// <summary>
    /// True when <paramref name="body"/> references a free parameter other than <paramref name="elementParameter"/>
    /// (is correlated with an enclosing scope); <paramref name="found"/> are the free parameters.
    /// </summary>
    /// <remarks>
    /// Scope is decided by identity, not name: an outer-rooted <c>o.Name</c> would otherwise silently bind to the
    /// element's <c>Name</c> and return wrong rows (cf. <c>NativeSelectManyBinder.ReferencesParameter</c>). Parameters
    /// bound by nested lambdas, and EF query parameters (<see cref="ParameterExpression"/>s on EF8/EF9, see
    /// <see cref="NativeQueryParameter.TryGetQueryParameterName"/>), are not free.
    /// </remarks>
    private static bool ReferencesEnclosingScope(
        Expression body, ParameterExpression elementParameter, out IReadOnlyList<ParameterExpression> found)
    {
        var visitor = new FreeParameterVisitor(elementParameter);
        visitor.Visit(body);
        found = visitor.FoundParameters;
        return visitor.FoundFreeParameter;
    }

    private sealed class FreeParameterVisitor(ParameterExpression elementParameter) : ExpressionVisitor
    {
        private readonly List<ParameterExpression> _bound = [elementParameter];

        // By reference identity, so one parameter referenced twice isn't counted as two.
        private readonly List<ParameterExpression> _distinctFree = [];

        public bool FoundFreeParameter { get; private set; }

        // A caller must know every one: the members of another would resolve by name against the element scope (wrong rows).
        public IReadOnlyList<ParameterExpression> FoundParameters => _distinctFree;

        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            var added = 0;
            foreach (var parameter in node.Parameters)
            {
                if (!ContainsByIdentity(parameter))
                {
                    _bound.Add(parameter);
                    added++;
                }
            }

            var result = base.VisitLambda(node);

            // Pop only what this lambda pushed, so an outer binding of the same instance survives.
            _bound.RemoveRange(_bound.Count - added, added);
            return result;
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (!ContainsByIdentity(node) && !NativeQueryParameter.TryGetQueryParameterName(node, out _))
            {
                FoundFreeParameter = true;
                if (!ContainsByIdentity(node, _distinctFree))
                    _distinctFree.Add(node);
            }

            return node;
        }

        private bool ContainsByIdentity(ParameterExpression parameter) => ContainsByIdentity(parameter, _bound);

        private static bool ContainsByIdentity(ParameterExpression parameter, List<ParameterExpression> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (ReferenceEquals(candidate, parameter))
                    return true;
            }

            return false;
        }
    }

    /// <summary>The source of an <c>AsQueryable()</c> call (<c>Queryable.AsQueryable</c> only), else <paramref name="source"/>.</summary>
    internal static Expression UnwrapAsQueryable(Expression source)
    {
        if (source is MethodCallExpression { Arguments: [var inner] } call
            && call.Method.Name == nameof(Queryable.AsQueryable)
            && call.Method.DeclaringType == typeof(Queryable))
        {
            return inner;
        }

        return source;
    }

    // `object.Equals(a, b)`, `decimal.Equals(a, b)`, `Decimal128.Equals(a, b)`. A method of the user's with that name can mean anything.
    internal static bool IsEqualsOfFramework(MethodInfo method)
        => IsOfFramework(method.DeclaringType!);

    private static bool IsOfFramework(Type type)
        => type.Assembly == typeof(object).Assembly || type.Assembly == typeof(BsonValue).Assembly;

    /// <summary>
    /// Whether <paramref name="call"/> compares two values of one type as <c>==</c> does. An <c>Equals</c> of a type of the user's can mean anything, and two nulls of
    /// different types are equal.
    /// </summary>
    internal static bool IsEqualsOfValues(MethodCallExpression call)
    {
        if (call.Method.Name != nameof(Equals) || !IsEqualsOfFramework(call.Method))
            return false;

        var types = (call.Object is null ? call.Arguments : call.Arguments.Prepend(call.Object)).Select(a => a.RemoveObjectConvert())
            .Where(a => a is not ConstantExpression { Value: null }).Select(a => a.Type.UnwrapNullableType()).Distinct().ToList();
        return types is [var type] && type != typeof(object) && (type.IsEnum || IsOfFramework(type));
    }

    internal static bool TryMatchContainsMethod(
        MethodCallExpression call,
        [NotNullWhen(true)] out Expression? collection,
        [NotNullWhen(true)] out Expression? item)
    {
        collection = null;
        item = null;

        if (call.Method.Name != nameof(Enumerable.Contains))
            return false;

        // Two-argument form only; the IEqualityComparer overload has no query-dialect equivalent.
        if (call.Method.IsStatic && call.Method.DeclaringType == typeof(Enumerable) && call.Arguments.Count == 2)
        {
            collection = call.Arguments[0];
            item = call.Arguments[1];
            return true;
        }

        // ISet<T> needs no entry: its Contains is inherited from ICollection<T>.
        if (!call.Method.IsStatic && call.Object is not null && call.Arguments.Count == 1)
        {
            var declaringType = call.Method.DeclaringType;
            if (declaringType is { IsGenericType: true })
            {
                var def = declaringType.GetGenericTypeDefinition();
                // Deliberately a whitelist: "any IEnumerable<T> with a Contains(T)" would capture string.Contains(char).
                if (def == typeof(List<>) || def == typeof(HashSet<>) || def == typeof(IList<>) || def == typeof(ICollection<>)
                    || def == typeof(IReadOnlySet<>) || def == typeof(IImmutableSet<>)
                    // EF8 hands these over un-normalized (EF9+ rewrites them to Enumerable.Contains).
                    || def == typeof(System.Collections.ObjectModel.ReadOnlyCollection<>) || def == typeof(ImmutableHashSet<>))
                {
                    collection = call.Object;
                    item = call.Arguments[0];
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Recognizes <c>string.StartsWith/EndsWith/Contains(string|char)</c> and the <see cref="StringComparison"/> overload
    /// for Ordinal[IgnoreCase] and CurrentCulture[IgnoreCase] (matched ordinally: accepted
    /// divergence). Invariant comparisons are left unmatched.
    /// </summary>
    private static bool TryMatchRegexMethod(
        MethodCallExpression call,
        out MongoRegexKind kind,
        [NotNullWhen(true)] out Expression? receiver,
        [NotNullWhen(true)] out Expression? term,
        out bool caseInsensitive)
    {
        kind = default;
        receiver = null;
        term = null;
        caseInsensitive = false;

        if (call.Method.IsStatic || call.Object is null || call.Object.Type != typeof(string))
            return false;

        switch (call.Method.Name)
        {
            case nameof(string.StartsWith):
                kind = MongoRegexKind.StartsWith;
                break;
            case nameof(string.EndsWith):
                kind = MongoRegexKind.EndsWith;
                break;
            case nameof(string.Contains):
                kind = MongoRegexKind.Contains;
                break;
            default:
                return false;
        }

        switch (call.Arguments.Count)
        {
            case 1 when call.Arguments[0].Type == typeof(string) || call.Arguments[0].Type == typeof(char):
                break;

            case 2 when call.Arguments[0].Type == typeof(string)
                        && call.Arguments[1] is ConstantExpression { Value: StringComparison comparison }:
                // D-CULTURE: CurrentCulture[IgnoreCase] is wrong for culture-special data.
                if (comparison is not (StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase
                    or StringComparison.CurrentCulture or StringComparison.CurrentCultureIgnoreCase))
                    return false;

                caseInsensitive = comparison is StringComparison.OrdinalIgnoreCase or StringComparison.CurrentCultureIgnoreCase;
                break;

            default:
                return false;
        }

        receiver = call.Object;
        term = call.Arguments[0];
        return true;
    }

    // BSON has no char type and the default char serialization is Int32, so string operators need the string form.
    private static MongoExpression? TranslateCharAsString(Expression node)
    {
        if (node is ConstantExpression { Value: char ch })
            return new MongoConstantExpression(ch.ToString(), forSerialization: null);

        if (node.Type == typeof(char) && NativeQueryParameter.TryGetQueryParameterName(node, out var name))
            return new MongoParameterExpression(name, forSerialization: null, valueType: node.Type, explicitSerializer: CharAsString);

        return null;
    }

    /// <summary>
    /// A character as a one-character string: a constant, a captured value, a character of a string, or a choice between those.
    /// <see langword="null"/> for anything else, such as a stored <see cref="char"/>.
    /// </summary>
    internal static MongoExpression? AsCharString(MongoExpression value)
        => value switch
        {
            MongoConstantExpression { ForSerialization: null, Value: char ch } => new MongoConstantExpression(ch.ToString(), forSerialization: null),
            MongoParameterExpression { ForSerialization: null, ExplicitSerializer: null, ValueType: { } type } parameter
                when type.UnwrapNullableType() == typeof(char)
                => new MongoParameterExpression(
                    parameter.Name, forSerialization: null, arrayElementIndex: parameter.ArrayElementIndex, valueType: type,
                    runtimeEvaluator: parameter.RuntimeEvaluator, explicitSerializer: CharAsString),
            MongoConstantExpression { Value: null or string } or MongoStringFirstOrLastExpression
                or MongoElementRefExpression { CharForm: MongoCharForm.Text } => value,
            MongoParameterExpression parameter when ReferenceEquals(parameter.ExplicitSerializer, CharAsString) => value,
            MongoConditionalExpression conditional
                when AsCharString(conditional.IfTrue) is { } ifTrue && AsCharString(conditional.IfFalse) is { } ifFalse
                => new MongoConditionalExpression(conditional.Test, ifTrue, ifFalse),
            MongoCoalesceExpression coalesce when AsCharString(coalesce.Left) is { } left && AsCharString(coalesce.Right) is { } right
                => new MongoCoalesceExpression(left, right),
            _ => null
        };

    /// <summary>
    /// If one of the two values that <c>?:</c> or <c>??</c> chooses from is a character of a string (<see cref="IsCharAsString"/>), sends a
    /// constant or captured character in the other one as text too. A stored <see cref="char"/> stays a number: the result can still be
    /// projected, but nothing on the server may compare it (<see cref="MixesCharForms"/>).
    /// </summary>
    internal static void StoreCharsAlike(ref MongoExpression first, ref MongoExpression second)
    {
        if (IsCharAsString(first))
            second = AsCharString(second) ?? second;
        else if (IsCharAsString(second))
            first = AsCharString(first) ?? first;
    }

    /// <summary>
    /// Whether a value is text in one row and a number in another (<c>x.Flag ? x.Name.FirstOrDefault() : x.Grade</c>), so that the server can't
    /// sort, group or compare it.
    /// </summary>
    internal static bool MixesCharForms(MongoExpression value)
    {
        return value switch
        {
            MongoConditionalExpression conditional => Mixes(conditional.IfTrue, conditional.IfFalse),
            MongoCoalesceExpression coalesce => Mixes(coalesce.Left, coalesce.Right),
            MongoElementRefExpression { CharForm: MongoCharForm.Mixed } => true,
            _ => false
        };

        static bool Mixes(MongoExpression first, MongoExpression second)
            => MixesCharForms(first) || MixesCharForms(second)
               || ((IsCharAsString(first) || IsCharAsString(second)) && !(IsText(first) && IsText(second)));

        static bool IsText(MongoExpression value)
            => value switch
            {
                MongoConditionalExpression conditional => IsText(conditional.IfTrue) && IsText(conditional.IfFalse),
                MongoCoalesceExpression coalesce => IsText(coalesce.Left) && IsText(coalesce.Right),
                MongoConstantExpression { Value: null or string } => true,
                MongoParameterExpression parameter => ReferenceEquals(parameter.ExplicitSerializer, CharAsString),
                _ => IsCharAsString(value)
            };
    }

    /// <summary>The form of <paramref name="value"/> in an element that a stage writes it to.</summary>
    internal static MongoCharForm CharFormOf(MongoExpression value)
        => MixesCharForms(value) ? MongoCharForm.Mixed
            : IsCharAsString(value) && value is not MongoConvertExpression ? MongoCharForm.Text
            : MongoCharForm.Default;

    /// <summary>
    /// Brings two chars that are compared to text if one of them is a character of a text. <c>Equals</c> has no cast to int in the tree, and a captured
    /// char would be sent as a number, which never equals a text. False if one is a stored char, which is a number too.
    /// </summary>
    private static bool TryCompareCharsAlike(Type leftType, Type rightType, ref MongoExpression left, ref MongoExpression right)
    {
        if (leftType.UnwrapNullableType() != typeof(char) && rightType.UnwrapNullableType() != typeof(char)
            || !IsCharAsString(left) && !IsCharAsString(right))
        {
            return true;
        }

        if (AsCharString(left) is not { } leftText || AsCharString(right) is not { } rightText)
            return false;

        (left, right) = (leftText, rightText);
        return true;
    }

    /// <summary>
    /// The text of a value of <paramref name="type"/>, the type that it has in the query, null for a null. <c>$toString</c> writes the stored form, which is another text than .NET's for a
    /// <see cref="bool"/>, an enum and a <see cref="char"/> (#298). The format of a number or a date is the server's own, which is accepted.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> if the server can't write the text: that of a stored <see cref="char"/>, or of an enum with flags. A final <c>Select</c>
    /// computes those on the client.
    /// </returns>
    private static MongoExpression? TextOf(MongoExpression value, Type type)
    {
        if (IsBoxType(type) && value is MongoConstantExpression { Value: { } boxed })
            type = boxed.GetType();

        type = type.UnwrapNullableType();
        if (type != typeof(bool) && type != typeof(char) && !type.IsEnum)
            return new MongoConvertExpression(value, typeof(string));

        switch (value)
        {
            case MongoConstantExpression { Value: null }:
                return value;
            // The client has these, so .NET writes them.
            case MongoConstantExpression { ForSerialization: null, Value: { } constant }:
                return new MongoConstantExpression((type.IsEnum ? Enum.ToObject(type, constant) : constant).ToString(), forSerialization: null);
            case MongoParameterExpression { ForSerialization: null, ExplicitSerializer: null } parameter:
                return new MongoParameterExpression(
                    parameter.Name, forSerialization: null, arrayElementIndex: parameter.ArrayElementIndex, valueType: parameter.ValueType,
                    runtimeEvaluator: parameter.RuntimeEvaluator, explicitSerializer: BoxedTextSerializer.Instance);
            // Each branch on its own: one may be a value that the client has.
            case MongoConditionalExpression conditional:
                return TextOf(conditional.IfTrue, type) is { } ifTrue && TextOf(conditional.IfFalse, type) is { } ifFalse
                    ? new MongoConditionalExpression(conditional.Test, ifTrue, ifFalse)
                    : null;
            case MongoCoalesceExpression coalesce:
                return TextOf(coalesce.Left, type) is { } left && TextOf(coalesce.Right, type) is { } right
                    ? new MongoCoalesceExpression(left, right)
                    : null;
        }

        if (type == typeof(char))
            return IsCharAsString(value) ? value : null;

        return MongoValueTextExpression.CanWrite(type) ? new MongoValueTextExpression(value, type) : null;
    }

    // Any type but that of a value or a text: object, IFormattable, Enum.
    internal static bool IsBoxType(Type type)
        => !type.IsValueType && type != typeof(string);

    /// <summary>
    /// A captured value in a concatenation, as .NET's text: the server would write the stored form of a <see cref="bool"/>, an enum or a <see cref="char"/>, and also
    /// of a date that is captured as an <see cref="object"/> or an interface. The server writes a number in its own format.
    /// </summary>
    private sealed class BoxedTextSerializer : SerializerBase<object?>
    {
        public static readonly BoxedTextSerializer Instance = new();

        public override void Serialize(
            Bson.Serialization.BsonSerializationContext context, Bson.Serialization.BsonSerializationArgs args, object? value)
            => Bson.Serialization.Serializers.BsonValueSerializer.Instance.Serialize(
                context, args, value is null || IsNumericType(value.GetType())
                    ? MongoValueRenderer.SerializeByType(value)
                    : new BsonString(value.ToString()));
    }

    // IndexOf(string|char[, int]) -> $indexOfCP (code points); StringComparison and count overloads fall through.
    private static bool TryMatchIndexOfMethod(
        Expression node,
        [NotNullWhen(true)] out Expression? receiver,
        [NotNullWhen(true)] out Expression? term,
        out Expression? start)
    {
        receiver = null;
        term = null;
        start = null;

        if (node is not MethodCallExpression call || call.Method.IsStatic || call.Object is null
            || call.Object.Type != typeof(string) || call.Method.Name != nameof(string.IndexOf))
            return false;

        if (call.Arguments.Count is < 1 or > 2
            || (call.Arguments[0].Type != typeof(string) && call.Arguments[0].Type != typeof(char))
            || (call.Arguments.Count == 2 && call.Arguments[1].Type != typeof(int)))
            return false;

        receiver = call.Object;
        term = call.Arguments[0];
        start = call.Arguments.Count == 2 ? call.Arguments[1] : null;
        return true;
    }

    private static bool TryMatchSubstring(
        Expression node, [NotNullWhen(true)] out Expression? receiver, [NotNullWhen(true)] out Expression? start,
        out Expression? length)
    {
        receiver = start = length = null;
        if (node is not MethodCallExpression { Method.Name: nameof(string.Substring), Object: { } obj } call
            || obj.Type != typeof(string) || call.Arguments.Count is < 1 or > 2)
            return false;

        receiver = obj;
        start = call.Arguments[0];
        length = call.Arguments.Count == 2 ? call.Arguments[1] : null;
        return true;
    }

    // The three-argument StringComparison/bool overloads fall through.
    private static bool TryMatchReplace(
        Expression node, [NotNullWhen(true)] out Expression? receiver, [NotNullWhen(true)] out Expression? find,
        [NotNullWhen(true)] out Expression? replacement)
    {
        receiver = find = replacement = null;
        if (node is not MethodCallExpression { Method.Name: nameof(string.Replace), Object: { } obj } call
            || obj.Type != typeof(string) || call.Arguments.Count != 2
            || call.Arguments[0].Type != call.Arguments[1].Type
            || (call.Arguments[0].Type != typeof(string) && call.Arguments[0].Type != typeof(char)))
            return false;

        receiver = obj;
        find = call.Arguments[0];
        replacement = call.Arguments[1];
        return true;
    }

    // $strLenCP counts Unicode code points, .NET counts UTF-16 units, so a surrogate pair is one shorter than in C#.
    // So do the other CP operators; pinned by NativeStringLengthTests.
    private static bool TryMatchStringLength(Expression node, [NotNullWhen(true)] out Expression? receiver)
    {
        receiver = null;

        if (node is not MemberExpression { Expression: { } inner } member
            || inner.Type != typeof(string) || member.Member.Name != nameof(string.Length))
            return false;

        receiver = inner;
        return true;
    }

    // The number of bytes of a byte[], which is stored as binary data and not as an array. The preprocessor has made `Count()` and `Any()` of it a `Length`.
    private static bool TryMatchByteLength(Expression node, [NotNullWhen(true)] out Expression? receiver)
    {
        receiver = node is UnaryExpression { NodeType: ExpressionType.ArrayLength, Operand: var array } && array.Type == typeof(byte[])
            ? array
            : null;
        return receiver is not null;
    }

    // string.FirstOrDefault()/LastOrDefault() bind to the static Enumerable.*<char>(string) overloads with no cast
    // wrapper. Predicated overloads and non-char sources fall through.
    private static bool TryMatchStringFirstOrLastMethod(
        MethodCallExpression call,
        out MongoStringFirstOrLastKind kind,
        [NotNullWhen(true)] out Expression? receiver)
    {
        kind = default;
        receiver = null;

        if (!call.Method.IsStatic || call.Method.DeclaringType != typeof(Enumerable) || call.Arguments.Count != 1)
            return false;

        if (call.Method.Name == nameof(Enumerable.FirstOrDefault))
            kind = MongoStringFirstOrLastKind.First;
        else if (call.Method.Name == nameof(Enumerable.LastOrDefault))
            kind = MongoStringFirstOrLastKind.Last;
        else
            return false;

        if (!call.Method.IsGenericMethod || call.Method.GetGenericArguments() is not [{ } elementType]
            || elementType != typeof(char) || call.Arguments[0].Type != typeof(string))
        {
            return false;
        }

        receiver = call.Arguments[0];
        return true;
    }

    /// <summary>
    /// <c>string.Join(separator, new[] { a, b, c })</c> expanded at translate time into a <see cref="MongoConcatExpression"/>
    /// with the separator interleaved (there is no native join operator).
    /// </summary>
    /// <remarks>
    /// <c>$concat</c> nulls the whole result on any null operand, whereas .NET treats null as empty, so each element is
    /// coalesced against <c>""</c>. Only a <see cref="NewArrayExpression"/> of strings is admitted (runtime collections
    /// have no translate-time arity; non-string elements would need an untested <c>$toString</c>).
    /// </remarks>
    private bool TryTranslateStringJoin(Expression node, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;

        if (node is not MethodCallExpression call
            || !call.Method.IsStatic
            || call.Method.DeclaringType != typeof(string)
            || call.Method.Name != nameof(string.Join)
            || call.Arguments.Count != 2)
        {
            return false;
        }

        if (!TryTranslateValue(call.Arguments[0], out var separator))
            return false;

        if (call.Arguments[0].Type == typeof(char))
        {
            separator = AsCharString(separator);
            if (separator is null)
                return false;
        }

        // Coalesce the separator too: a null one would null the whole $concat.
        separator = new MongoCoalesceExpression(separator, new MongoConstantExpression(string.Empty, forSerialization: null));

        var elementsArg = call.Arguments[1];
        if (elementsArg is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
            elementsArg = convert.Operand;

        if (elementsArg is not NewArrayExpression { NodeType: ExpressionType.NewArrayInit } newArray
            || newArray.Type.GetElementType() != typeof(string))
        {
            return false;
        }

        if (newArray.Expressions.Count == 0)
        {
            result = new MongoConstantExpression(string.Empty, forSerialization: null);
            return true;
        }

        var operands = new List<MongoExpression>();
        for (var i = 0; i < newArray.Expressions.Count; i++)
        {
            if (i > 0)
                operands.Add(separator);

            if (!TryTranslateValue(newArray.Expressions[i], out var element))
                return false;

            operands.Add(new MongoCoalesceExpression(element, new MongoConstantExpression(string.Empty, forSerialization: null)));
        }

        result = new MongoConcatExpression(operands);
        return true;
    }

    // Framework collection types have a parameterless constructor known to produce an empty collection; a user type's may not.
    private static bool IsFrameworkCollectionType(Type type)
        => type.Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) == true
           && type.Assembly.GetName().Name is { } assemblyName
           && (assemblyName.StartsWith("System.", StringComparison.Ordinal) || assemblyName == "mscorlib");

    /// <summary>
    /// Translates the collection side of a <c>Contains</c> call into a constant or query-parameter node, using
    /// <paramref name="property"/> as the element serialization context. <see langword="null"/> for any other shape or an
    /// element-type mismatch.
    /// </summary>
    private static MongoExpression? TranslateInValues(Expression collectionExpr, IProperty property)
    {
        var unwrapped = Unwrap(collectionExpr);

        var elementType = unwrapped.Type.TryGetEnumerableElementType();
        if (elementType is null)
            return null;

        var propertyType = property.ClrType.UnwrapNullableType();
        var underlyingElementType = elementType.UnwrapNullableType();

        // An EF-boxed `object[]`/`List<object>` has element type `object`; each element is coerced through the
        // property's serializer at render/build time, where a wrong-typed element still fails.
        if (underlyingElementType != propertyType && underlyingElementType != typeof(object))
            return null;

        if (unwrapped is ConstantExpression { Value: System.Collections.IEnumerable } constant)
            return new MongoConstantExpression(constant.Value, property);

        // `new List<string>()` inline (Contains_with_local_collection_empty_inline): EF leaves it as a bare
        // NewExpression. Only framework collections are treated as empty: a user collection's parameterless
        // constructor may pre-populate it, which would silently drop its elements from the match.
        if (unwrapped is NewExpression { Arguments.Count: 0 } emptyCollection
            && typeof(System.Collections.IEnumerable).IsAssignableFrom(emptyCollection.Type)
            && IsFrameworkCollectionType(emptyCollection.Type))
        {
            return new MongoConstantExpression(Array.CreateInstance(elementType, 0), property);
        }

        if (NativeQueryParameter.TryGetQueryParameterName(unwrapped, out var parameterName))
            return new MongoParameterExpression(parameterName, property);

        // EF8 passes an inline array literal as a NewArrayExpression (EF9+ pre-folds it to a constant).
        if (unwrapped is NewArrayExpression { NodeType: ExpressionType.NewArrayInit } newArray)
        {
            if (TryBuildConstantArray(newArray, elementType, out var values))
                return new MongoConstantExpression(values, property);

            // `new[] { prm1, prm2 }`: EF hoists each captured local as its own query parameter.
            var elements = new MongoExpression[newArray.Expressions.Count];
            for (var i = 0; i < newArray.Expressions.Count; i++)
            {
                var elementExpr = Unwrap(newArray.Expressions[i]);
                if (elementExpr is ConstantExpression elementConstant)
                {
                    elements[i] = new MongoConstantExpression(elementConstant.Value, property);
                }
                else if (NativeQueryParameter.TryGetQueryParameterName(elementExpr, out var elementParameterName))
                {
                    elements[i] = new MongoParameterExpression(elementParameterName, property);
                }
                else
                {
                    return null;
                }
            }

            return new MongoValueListExpression(elements);
        }

        return null;
    }

    /// <summary>
    /// Like <see cref="TranslateInValues"/>, but for a computed item (no backing <see cref="IProperty"/>), so values are
    /// serialized raw (<c>BsonValue.Create</c>).
    /// </summary>
    private static MongoExpression? TranslateInValuesRaw(Expression collectionExpr, Type elementClrType)
    {
        var unwrapped = Unwrap(collectionExpr);

        var elementType = unwrapped.Type.TryGetEnumerableElementType();
        if (elementType != elementClrType)
            return null;

        if (unwrapped is ConstantExpression { Value: System.Collections.IEnumerable } constant)
            return new MongoConstantExpression(constant.Value, forSerialization: null);

        // EF8's inline-array-literal shape (see TranslateInValues).
        if (unwrapped is NewArrayExpression { NodeType: ExpressionType.NewArrayInit } newArray)
        {
            return TryBuildConstantArray(newArray, elementClrType, out var values)
                ? new MongoConstantExpression(values, forSerialization: null)
                : null;
        }

        // RenderInValues' parameter arm falls back to an element serializer keyed on elementClrType.
        if (NativeQueryParameter.TryGetQueryParameterName(unwrapped, out var parameterName))
            return new MongoParameterExpression(parameterName, forSerialization: null, rawElementType: elementClrType);

        return null;
    }

    private static bool TryBuildConstantArray(
        NewArrayExpression newArray, Type elementType, [NotNullWhen(true)] out Array? values)
    {
        values = Array.CreateInstance(elementType, newArray.Expressions.Count);
        for (var i = 0; i < newArray.Expressions.Count; i++)
        {
            if (Unwrap(newArray.Expressions[i]) is not ConstantExpression elementConstant)
            {
                values = null;
                return false;
            }

            values.SetValue(elementConstant.Value, i);
        }

        return true;
    }

    /// <summary>
    /// Translates the item of <c>arrayField.Contains(constant)</c>, serialized through the array's element serializer
    /// (<see cref="IBsonArraySerializer.TryGetItemSerializationInfo"/>) so element-level representation is honored;
    /// <paramref name="arrayProperty"/> itself as context would coerce the scalar to the whole collection type.
    /// <see langword="null"/> when that can't be done correctly (e.g. a whole-collection converter's serializer).
    /// </summary>
    private static MongoExpression? TranslateArrayContainsItem(Expression itemExpr, IProperty arrayProperty, bool allowNull)
    {
        var elementType = arrayProperty.ClrType.TryGetEnumerableElementType();
        if (elementType is null)
            return null;

        // A query parameter, of exactly the element type, serialized through the array's ELEMENT serializer. Outside an
        // aggregation-only scope (allowNull false) the item must be unable to be null at run time: `{ field: null }` also matches a
        // missing field, which the query dialect's rendering doesn't reproduce.
        if (NativeQueryParameter.TryGetQueryParameterName(itemExpr, out var parameterName))
        {
            if (itemExpr.Type != elementType
                || (!allowNull && (!elementType.IsValueType || Nullable.GetUnderlyingType(elementType) is not null)))
            {
                return null;
            }

            var parameterArrayInfo = BsonSerializerFactory.GetPropertySerializationInfo(arrayProperty);
            return parameterArrayInfo.Serializer is IBsonArraySerializer parameterArraySerializer
                   && parameterArraySerializer.TryGetItemSerializationInfo(out var parameterItemInfo)
                   && parameterItemInfo.Serializer.ValueType == elementType
                ? new MongoParameterExpression(
                    parameterName, forSerialization: null, valueType: itemExpr.Type, explicitSerializer: parameterItemInfo.Serializer)
                : null;
        }

        if (itemExpr is not ConstantExpression constant)
            return null;

        var underlyingElementType = elementType.UnwrapNullableType();
        var underlyingItemType = itemExpr.Type.UnwrapNullableType();
        if (underlyingItemType != underlyingElementType)
            return null;

        // { field: null } also matches a missing element, which the query dialect doesn't reproduce; decline there. In an
        // aggregation-only scope `$in: [null, array]` is exactly `list.Contains(null)`.
        if (constant.Value is null)
            return allowNull ? new MongoConstantExpression(MongoDB.Bson.BsonNull.Value, forSerialization: null) : null;

        var arrayInfo = BsonSerializerFactory.GetPropertySerializationInfo(arrayProperty);
        if (arrayInfo.Serializer is not IBsonArraySerializer arraySerializer
            || !arraySerializer.TryGetItemSerializationInfo(out var itemInfo))
        {
            return null;
        }

        try
        {
            var coerced = BsonValueSerializer.Coerce(elementType, constant.Value);
            var rendered = BsonValueSerializer.SerializeNullAware(itemInfo.Serializer, coerced);
            return new MongoConstantExpression(rendered, forSerialization: null);
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException
                                       or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a final <c>Select</c> should compute this on the client, where the server would not answer as .NET does: <c>ToString()</c>
    /// of a number that isn't a whole one, or of a Guid (the server's own format; a Guid only from MongoDB 8.0), and a test of a string's
    /// first character (no match for an empty string, which .NET throws on). A filter, a sort or a bulk write has to use the server's.
    /// </summary>
    /// <param name="expression">The value.</param>
    /// <param name="orConcatenatesOtherText">
    /// Whether to include a concatenation of a value that isn't text, a character or a whole number. As a value of its own the server writes it.
    /// </param>
    internal static bool BelongsOnClientInSelect(Expression expression, bool orConcatenatesOtherText = false)
    {
        var finder = new ClientInSelectFinder(orConcatenatesOtherText);
        finder.Visit(expression);
        return finder.Found;
    }

    /// <summary>
    /// <see cref="BelongsOnClientInSelect(Expression, bool)"/> for a <c>Select</c> of <paramref name="query"/>. If no operator reads its rows, also for a
    /// text that is split: .NET throws for a part that isn't there and for a null text, where the server answers null.
    /// </summary>
    internal static bool BelongsOnClientInSelect(MongoQueryExpression query, Expression expression, bool orConcatenatesOtherText = false)
    {
        var finder = new ClientInSelectFinder(orConcatenatesOtherText, orSplits: query.AllowsComputedLeafBesideDocument);
        finder.Visit(expression);
        return finder.Found;
    }

    /// <summary>Whether <paramref name="expression"/> splits a text in a <c>Select</c> of <paramref name="query"/> whose rows no operator reads.</summary>
    internal static bool SplitsInFinalSelect(MongoQueryExpression query, Expression expression)
    {
        if (!query.AllowsComputedLeafBesideDocument)
            return false;

        var finder = new SplitFinder();
        finder.Visit(expression);
        return finder.Found;
    }

    private sealed class SplitFinder : System.Linq.Expressions.ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            Found |= IsSplit(node);
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitExtension(Expression node)
            => node;
    }

    private sealed class ClientInSelectFinder(bool orConcatenatesOtherText, bool orSplits = false) : System.Linq.Expressions.ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            Found |= TryMatchServerTextToString(node, out var receiver) && !IsIntegerType(receiver.Type) && !receiver.Type.UnwrapNullableType().IsEnum
                     && receiver.Type.UnwrapNullableType() != typeof(bool)
                     || orSplits && IsSplit(node)
                     || orConcatenatesOtherText
                     && node.Method.DeclaringType == typeof(string)
                     && node.Method.Name == nameof(string.Concat)
                     && node.Arguments.Any(HasOtherText);
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            Found |= node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                     && (TryMatchFirstCharacter(node.Left, out _) || TryMatchFirstCharacter(node.Right, out _))
                     || orConcatenatesOtherText
                     && node.NodeType == ExpressionType.Add
                     && node.Type == typeof(string)
                     && (HasOtherText(node.Left) || HasOtherText(node.Right));
            return base.VisitBinary(node);
        }

        private static bool HasOtherText(Expression operand)
        {
            var type = NativeProjectionBinder.UnwrapContainerElementBoxing(operand).Type.UnwrapNullableType();
            return type != typeof(string) && type != typeof(char) && (type.IsEnum || !IsIntegerType(type));
        }

        // EF's own nodes can't be walked into, and hold no call of the query's.
        protected override Expression VisitExtension(Expression node)
            => node;
    }

    // Numbers, Guids, bools and enums (see TextOf). A server's format for a number is its own (`1e+16`, and a float as the double it is stored
    // as), which is accepted, but not beside .NET's for the same type: a final Select has the client write it, and that takes no nullable one.
    // Not dates, whose text depends on the culture, nor a char, which has none on the server. A Guid needs MongoDB 8.0; an older server rejects it.
    private static bool TryMatchServerTextToString(Expression node, [NotNullWhen(true)] out Expression? receiver)
    {
        receiver = null;
        if (node is not MethodCallExpression { Method.Name: nameof(ToString), Object: { } obj, Arguments.Count: 0 })
            return false;

        // Unsigned types are admitted: their default serializers store them exactly (overflow is rejected at
        // SaveChanges, not wrapped), so $toString never sees a wrapped negative (NativeComputedReceiverRegexTests).
        // A non-default serialization declines at the call site (AllFieldsDefaultSerialized).
        var type = obj.Type.UnwrapNullableType();
        if (!(IsIntegerType(type) || type == typeof(bool) || type.IsEnum
              || !obj.Type.IsNullableValueType() && (IsNumericType(type) || type == typeof(Guid))))
            return false;

        receiver = obj;
        return true;
    }

    // string.Concat(string, string[, string[, string]]) has the semantics of `+` (TranslateConcatOperand); object/array/span overloads decline.
    private MongoExpression? TryTranslateStringConcatMethod(Expression node, bool allowNumericWidening)
    {
        if (node is not MethodCallExpression { Method.IsStatic: true } call
            || call.Method.DeclaringType != typeof(string)
            || call.Method.Name != nameof(string.Concat)
            || call.Arguments.Count is < 2 or > 4
            || call.Method.GetParameters().Any(p => p.ParameterType != typeof(string)))
            return null;

        return TranslateConcatParts(call.Arguments, allowNumericWidening);
    }
}
