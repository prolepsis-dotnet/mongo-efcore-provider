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
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using MongoDB.EntityFrameworkCore.Storage;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Extends <see cref="MongoProjectionBindingRemovingExpressionVisitor"/> to handle mixed projections
/// (containing both entity references and scalar properties). In this path, the LINQ V3 query
/// returns full BsonDocuments (Select is stripped), and scalars are read from the document that
/// owns the mapped property using the property's actual serialization info.
/// </summary>
internal sealed class MongoMixedProjectionBindingRemovingExpressionVisitor
    : MongoProjectionBindingRemovingExpressionVisitor
{
    private readonly MongoQueryExpression _queryExpression;
    private readonly IEntityType _rootEntityType;
    private readonly ParameterExpression _docParameter;

    private readonly bool _ownerKeyMayBeAbsent;
    private readonly bool _pushedDownSelectRetained;
    private readonly bool _refusesUnresolvedLeaves;

    /// <param name="rootEntityType">The root entity type being materialized.</param>
    /// <param name="queryExpression">The query being materialized.</param>
    /// <param name="docParameter">The parameter holding the current document.</param>
    /// <param name="trackingBehavior">The query tracking behavior.</param>
    /// <param name="pushedDownSelectRetained">
    /// <see langword="true"/> when the projecting <c>Select</c> could not be stripped because an operator composes over its
    /// result (<c>Distinct</c>, <c>Union</c>, ...). The driver then returns projected documents keyed by member name, which
    /// carry an owned-reference leaf's sub-document but not its owner's key.
    /// </param>
    /// <param name="refusesUnresolvedLeaves">
    /// <see langword="true"/> to throw <see cref="NativeTranslationNotSupportedException"/> for a value that can't be found in a whole document. Otherwise it is
    /// read from an element with the name of the result member, which only projected documents have.
    /// </param>
    public MongoMixedProjectionBindingRemovingExpressionVisitor(
        IEntityType rootEntityType,
        MongoQueryExpression queryExpression,
        ParameterExpression docParameter,
        QueryTrackingBehavior trackingBehavior,
        bool pushedDownSelectRetained = false,
        bool refusesUnresolvedLeaves = false)
        : base(rootEntityType, queryExpression, docParameter, trackingBehavior)
    {
        _queryExpression = queryExpression;
        _rootEntityType = rootEntityType;
        _docParameter = docParameter;

        // The owned key only feeds identity: under NoTracking it's unobservable (TrackAll already rejects an owned
        // entity projected without its owner), but identity resolution would merge every row onto the placeholder.
        _ownerKeyMayBeAbsent = pushedDownSelectRetained && trackingBehavior == QueryTrackingBehavior.NoTracking;
        _pushedDownSelectRetained = pushedDownSelectRetained;
        _refusesUnresolvedLeaves = refusesUnresolvedLeaves;
    }

    /// <inheritdoc />
    protected override bool ReadsUnprojectedDocuments => true;

    /// <inheritdoc />
    protected override bool OwnerKeyMayBeAbsent => _ownerKeyMayBeAbsent;

    /// <inheritdoc />
    protected override string? ResolveProjectedOwnedReferenceAlias(INavigation navigation)
    {
        if (!_pushedDownSelectRetained || _queryExpression.Select.JoinScope is not null || _queryExpression.UsesDriverJoinFields
            || _queryExpression.CapturedExpression is not { } captured
            || !_rootEntityType.IsAssignableFrom(navigation.DeclaringEntityType))
        {
            return null;
        }

        var finder = new RetainedSelectMemberFinder(navigation.Name);
        finder.Visit(captured);
        return finder.Ambiguous ? null : finder.Alias;
    }

    // Whether the retained Select assigns `member` a case-mapping call (`V = x.S.ToUpper()`).
    private sealed class RetainedSelectCaseMappingFinder(string member) : System.Linq.Expressions.ExpressionVisitor
    {
        private bool _found;

        // Whether any Select in the chain assigns a member named `member`: the key the driver writes it under. A Select that was
        // stripped (the outer rename) leaves the documents keyed by the inner Select's names.
        public static bool AssignsMember(Expression captured, string member)
        {
            var finder = new RetainedSelectCaseMappingFinder(member) { _collectAny = true };
            finder.Visit(captured);
            return finder._found;
        }

        private bool _collectAny;

        public static bool Maps(Expression captured, string member)
        {
            var finder = new RetainedSelectCaseMappingFinder(member);
            finder.Visit(captured);
            return finder._found;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == nameof(Queryable.Select) && node.Arguments.Count == 2
                && node.Arguments[1].UnwrapLambdaFromQuote() is { Parameters.Count: 1 } selector)
            {
                switch (selector.Body)
                {
                    case NewExpression { Members: { } members } newExpression:
                        for (var i = 0; i < members.Count; i++)
                        {
                            Check(members[i].Name, newExpression.Arguments[i]);
                        }

                        break;

                    case MemberInitExpression memberInit:
                        foreach (var binding in memberInit.Bindings.OfType<MemberAssignment>())
                        {
                            Check(binding.Member.Name, binding.Expression);
                        }

                        break;
                }
            }

            return base.VisitMethodCall(node);
        }

        private void Check(string name, Expression value)
        {
            while (value is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
            {
                value = convert.Operand;
            }

            if (name == member && (_collectAny
                              || (value is MethodCallExpression call
                                  && (NativeCaseMapping.IsCaseMappingCall(call) || NativeCaseMapping.IsClientStringChainStep(call)))
                              || (value is BinaryExpression concat && NativeCaseMapping.TryMatchClientStringConcat(concat, out _, out _, out _))))
            {
                _found = true;
            }
        }
    }

    // The member the retained `Select(x => new { R = x.O, ... })` assigns the navigation `O` to: the key the driver's $project writes it under.
    private sealed class RetainedSelectMemberFinder(string navigationName) : System.Linq.Expressions.ExpressionVisitor
    {
        public string? Alias { get; private set; }

        public bool Ambiguous { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == nameof(Queryable.Select) && node.Arguments.Count == 2
                && node.Arguments[1].UnwrapLambdaFromQuote() is { Parameters.Count: 1 } selector)
            {
                switch (selector.Body)
                {
                    case NewExpression { Members: { } members } newExpression:
                        for (var i = 0; i < members.Count; i++)
                        {
                            Record(members[i].Name, newExpression.Arguments[i], selector.Parameters[0]);
                        }

                        break;

                    case MemberInitExpression memberInit:
                        foreach (var binding in memberInit.Bindings.OfType<MemberAssignment>())
                        {
                            Record(binding.Member.Name, binding.Expression, selector.Parameters[0]);
                        }

                        break;
                }
            }

            return base.VisitMethodCall(node);
        }

        private void Record(string member, Expression value, ParameterExpression parameter)
        {
            while (value is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
            {
                value = convert.Operand;
            }

            var matches = value switch
            {
                MemberExpression { Expression: var owner, Member.Name: var name } => owner == parameter && name == navigationName,
                MethodCallExpression { Method: var efProperty, Arguments: [{ } source, ConstantExpression { Value: string efName }, ..] }
                    => efProperty.IsEFPropertyMethod() && source == parameter && efName == navigationName,
                _ => false
            };

            if (matches)
            {
                // The same member in two Selects (a Union of identical projections) is one key; a different one is ambiguous.
                if (Alias is not null && Alias != member)
                {
                    Ambiguous = true;
                }

                Alias = member;
            }
        }
    }

    protected override Expression VisitExtension(Expression extensionExpression)
    {
        // Whole documents come back here (no $project), so the server-computed alias doesn't exist: evaluate the
        // client-side form over the document reads instead.
        if (extensionExpression is NativeComputedLeafExpression computedLeaf)
        {
            return Visit(computedLeaf.ClientExpression);
        }

        if (extensionExpression is ProjectionBindingExpression projectionBindingExpression)
        {
            if (projectionBindingExpression.ProjectionMember != null)
            {
                // A member-less construction whose arguments all registered under this one member would read each as the
                // last: decline loudly rather than return another argument's value.
                if (_queryExpression.AliasedConstructionMembers.TryGetValue(
                        projectionBindingExpression.ProjectionMember, out var aliasedConstructionType))
                {
                    throw new InvalidOperationException(
                        $"The projection constructs '{aliasedConstructionType.ShortDisplayName()}' from arguments that "
                        + "can't each be read from the document: its constructor's parameters don't each initialize a "
                        + "distinct property or field of the same name, or a member initializer also assigns one of them. "
                        + "Project into an anonymous type or a type with settable properties instead, or construct it "
                        + "client-side after 'AsEnumerable()'.");
                }

                var mappedExpression = _queryExpression.GetMappedProjection(
                    projectionBindingExpression.ProjectionMember);

                // After ApplyProjection the mapping is Constant(index): unwrap to the stored expression; otherwise use it directly.
                Expression? sourceExpression;
                string? alias;
                if (mappedExpression is ConstantExpression { Value: int })
                {
                    var projection = GetProjection(projectionBindingExpression);
                    alias = projection.Alias;
                    sourceExpression = projection.Expression;
                    if (alias is null)
                    {
                        // A null alias usually means the whole document/entity (`select new { o }`): hand back the
                        // BsonDocument for the entity shaper. A scalar root-property binding (`select p.name.ToArray()`) also
                        // has no alias: resolve it to a field read.
                        if (TryBindArithmeticLeaf(sourceExpression, projectionBindingExpression.Type, out var rootArithmeticRead))
                        {
                            return rootArithmeticRead;
                        }

                        // Bare-body string-to-char-sequence leaf; TryResolveFieldAccess can't resolve an Enumerable.* call and
                        // would return the whole document.
                        if (TryBindStringSequenceLeaf(sourceExpression, projectionBindingExpression.Type,
                                out var rootStringSequenceRead))
                        {
                            return rootStringSequenceRead;
                        }

                        // A computed string chain registered whole with no alias (`x.S.ToUpper().Substring(0, 1)` under an outer
                        // case mapping): re-evaluate it over its own property reads, not the whole document.
                        if (TryBindClientComputedLeaf(sourceExpression, projectionBindingExpression.Type, out var rootClientLeafRead))
                        {
                            return rootClientLeafRead;
                        }

                        var rootField = TryResolveFieldAccess(sourceExpression);
                        if (rootField.Property != null)
                            return CreateGetValueExpression(
                                rootField.DocumentExpression ?? _docParameter, rootField.Property,
                                projectionBindingExpression.Type);
                        if (rootField.FieldName != null)
                            return BsonBinding.CreateGetElementValue(
                                rootField.DocumentExpression ?? _docParameter, rootField.FieldName,
                                projectionBindingExpression.Type);
                        return _docParameter;
                    }
                }
                else
                {
                    alias = projectionBindingExpression.ProjectionMember.Last?.Name;
                    sourceExpression = mappedExpression;
                }

                // A scalar member on a singleton (reference) navigation (`select o.Customer.City`): the property belongs to
                // the navigation target, so read it from the joined sub-document (driver LeftJoin: "_inner").
                if (TryBindNavigationMemberAccess(sourceExpression, projectionBindingExpression.Type, out var navMemberRead))
                {
                    return navMemberRead;
                }

                // An unfiltered embedded-collection Count/LongCount (e.g. select new { b, N = b.Posts.Count })
                // mixed alongside a whole entity reference: the driver-LINQ Select was stripped, so count the
                // stored array client-side from the materialized document.
                if (TryBindEmbeddedCollectionCountLeaf(sourceExpression, projectionBindingExpression.Type, out var countRead))
                {
                    return countRead;
                }

                // A constructed sub-entity leaf (MongoDocumentConstructionExpression). The document is whole (no $project
                // alias), so each member is read at its natural root-relative path via ReadDocumentConstructionMember.
                if (sourceExpression is MongoDocumentConstructionExpression documentConstruction)
                {
                    return BuildDocumentConstructionExpression(documentConstruction, alias!);
                }

                // A computed scalar leaf (`p.Name.ToUpper()`, `p.Name.Trim().Length + 1`) registered whole by
                // MongoProjectionBindingExpressionVisitor (IsClientComputedLeaf). Re-evaluate it client-side over its own
                // property reads: a member path would read an element named after the member ("Length"), and operand by
                // operand every operand would read the same value. Before the arithmetic arm on purpose (it subsumes it).
                if (TryBindClientComputedLeaf(sourceExpression, projectionBindingExpression.Type, out var clientLeafRead))
                {
                    return clientLeafRead;
                }

                // A computed-arithmetic leaf beside a whole entity, registered as one raw binary leaf: resolve each operand
                // against the materialized document and rebuild the arithmetic client-side (the driver Select was stripped).
                if (TryBindArithmeticLeaf(sourceExpression, projectionBindingExpression.Type, out var arithmeticRead))
                {
                    return arithmeticRead;
                }

                // A string-to-char-sequence leaf mixed with an owned reference: the Select was stripped, so re-apply the
                // operator over a whole-document read; the alias read below would throw "Document element 'P' is missing".
                if (TryBindStringSequenceLeaf(sourceExpression, projectionBindingExpression.Type,
                        out var stringSequenceRead))
                {
                    return stringSequenceRead;
                }

                var fieldAccess = TryResolveFieldAccess(sourceExpression);
                if (_refusesUnresolvedLeaves && fieldAccess.Property == null)
                {
                    throw new NativeTranslationNotSupportedException(
                        $"The projected value '{(sourceExpression is null ? null : ExpressionShapePrinter.Print(sourceExpression))}' can't be read from a whole document.");
                }

                ThrowIfComputedMember(sourceExpression);

                // A case mapping the driver's retained Select evaluates server-side answers "" for a null source where C# (and EF's null
                // propagation) answers null; the projected document no longer holds the raw value to re-apply it to (EF-469). Fail loudly.
                if (_pushedDownSelectRetained
                    && alias is not null
                    && _queryExpression.Select.JoinScope is null
                    && !_queryExpression.UsesDriverJoinFields
                    && _queryExpression.CapturedExpression is { } retainedCaptured
                    && RetainedSelectCaseMappingFinder.Maps(retainedCaptured, alias))
                {
                    throw new InvalidOperationException(
                        $"The projected value '{alias}' applies ToLower/ToUpper to a string under a Select that an operator (Distinct, a set "
                        + "operation) composes over: the server answers an empty string for a null source where .NET answers null. Apply the case "
                        + "mapping after 'AsEnumerable()' instead.");
                }

                // Over a retained pushed-down Select the driver returns projected documents keyed by member name, so a plain root
                // property reads from its member's key through the property's own serializer (EF-469); its natural element name
                // (`S` for `V = x.S`) is absent. Only a bare field: a computed leaf declined above.
                if (_pushedDownSelectRetained
                    && alias is not null
                    && _queryExpression.Select.JoinScope is null
                    && !_queryExpression.UsesDriverJoinFields
                    && fieldAccess.Property != null
                    && _queryExpression.CapturedExpression is { } retainedMembers
                    && RetainedSelectCaseMappingFinder.AssignsMember(retainedMembers, alias)
                    && (fieldAccess.DocumentExpression is null || ReferenceEquals(fieldAccess.DocumentExpression, _docParameter)))
                {
                    return BsonBinding.CreateGetPropertyValueAtPath(
                            _docParameter, [alias], fieldAccess.Property, projectionBindingExpression.Type)
                        .ConvertIfRequired(projectionBindingExpression.Type);
                }

                if (fieldAccess.Property != null)
                {
                    if (fieldAccess.DocumentExpression is ParameterExpression parameterExpression
                        && fieldAccess.MemberInfo != null
                        && fieldAccess.MemberInfo.DeclaringType?.IsAssignableFrom(parameterExpression.Type) == true)
                    {
                        var memberAccess = Expression.MakeMemberAccess(parameterExpression, fieldAccess.MemberInfo);
                        return memberAccess.ConvertIfRequired(projectionBindingExpression.Type);
                    }

                    return CreateGetScalarExpression(
                        ResolveSourceDocument(fieldAccess.DocumentExpression),
                        fieldAccess.Property,
                        projectionBindingExpression.Type);
                }

                if (fieldAccess.FieldName != null)
                {
                    return BsonBinding.CreateGetElementValue(
                        fieldAccess.DocumentExpression ?? _docParameter,
                        fieldAccess.FieldName,
                        projectionBindingExpression.Type);
                }

                return CreateGetValueExpression(
                    _docParameter,
                    alias,
                    !projectionBindingExpression.Type.IsNullableType(),
                    projectionBindingExpression.Type);
            }

            if (TryBindNativeFieldLeafAsDocumentPath(projectionBindingExpression, out var pathRead))
            {
                return pathRead;
            }

            if (projectionBindingExpression.Index is { } index)
            {
                ThrowIfComputedMember(_queryExpression.Projection[index].Expression);
            }

            return base.VisitExtension(extensionExpression);
        }

        return base.VisitExtension(extensionExpression);
    }

    // Nor for a member of an object that the query makes (`new Row(o.Id).Year`). A whole document has no element for the Length of a string or a part of a date (`(int?)o.Customer.Name.Length`), and reading one that isn't there
    // as a nullable type gives null (#248). The documents of a driver Join are whole too.
    private void ThrowIfComputedMember(Expression? source)
    {
        if ((!_pushedDownSelectRetained || _queryExpression.Select.JoinScope is not null || _queryExpression.UsesDriverJoinFields)
            && source.RemoveConvert() is MemberExpression { Member.DeclaringType: { } declaringType } member
            && (declaringType.Namespace == nameof(System) && Nullable.GetUnderlyingType(declaringType) is null
                || !MongoProjectionBindingExpressionVisitor.IsMemberOfDocument(member)))
        {
            throw new InvalidOperationException(CoreStrings.TranslationFailed(source!.Print()));
        }
    }

    /// <summary>
    /// Resolves an index-bound scalar projection leaf against the whole document by its root-relative path rather than its
    /// projection alias.
    /// </summary>
    /// <remarks>
    /// Index-bound leaves (from a native <c>Join</c>'s <c>BindResultMember</c>) otherwise fall to the base visitor's alias
    /// read, wrong against a whole document when alias and path differ: <c>new { o, r.Total }</c> throws "Document element
    /// 'Total' is missing", <c>new { N = o.Name, r }</c> silently reads <see langword="null"/>. Only the last path segment
    /// is read through the leaf's <c>IProperty</c>; a missing intermediate yields <see langword="null"/> (an unmatched
    /// left-outer row reads as a null scalar). No-op when alias equals path or with <c>UsesDriverJoinFields</c>.
    /// </remarks>
    private bool TryBindNativeFieldLeafAsDocumentPath(
        ProjectionBindingExpression projectionBindingExpression, [NotNullWhen(true)] out Expression? result)
    {
        result = null;

        // Gated on the join, not just alias/path disagreement: BindProjectionByAlias and BindGroupMember also produce
        // index-bound leaves, where a path read would silently return a raw field instead of failing loudly.
        if (_queryExpression.Select.JoinScope is null || _queryExpression.UsesDriverJoinFields)
        {
            return false;
        }

        var projection = GetProjection(projectionBindingExpression);
        if (projection.Alias is not { } alias)
        {
            return false;
        }

        // MongoOuterFieldExpression (a join scope's outer-side scalar) is as root-relative as MongoFieldExpression.
        (IProperty Property, string ElementName)? field = null;
        foreach (var staged in _queryExpression.Select.Projection)
        {
            if (staged.Alias == alias)
            {
                field = staged.Expression switch
                {
                    MongoFieldExpression f => (f.Property, f.ElementName),
                    MongoOuterFieldExpression o => (o.Property, o.ElementName),
                    // A whole document has no such value, and a nullable read of it would silently be null.
                    _ when _queryExpression.Select.IsJoinedClientRead(alias) => throw new InvalidOperationException(
                        CoreStrings.TranslationFailed(staged.Expression.GetType().Name)),
                    _ => null
                };
                break;
            }
        }

        if (field is not { } fieldInfo || fieldInfo.ElementName == alias)
        {
            return false;
        }

        // Same invariant as the base alias read. Nullability may differ either way (a `Nullable<T>.Value` leaf stages the
        // nullable property), so compare unwrapped types; a genuine mismatch would deserialize through the wrong serializer.
        ThrowIfAliasedTypeMismatch(fieldInfo.Property, projectionBindingExpression.Type);

        // No BsonArray/BsonDocument arms (unlike CreateGetValueExpression): a bare field leaf is always a scalar IProperty.
        Expression valueExpression = BsonBinding.CreateGetPropertyValueAtPath(
            _docParameter, fieldInfo.ElementName.Split('.'), fieldInfo.Property, projectionBindingExpression.Type);

        // A document that only holds a looked up collection has no key, and is no entity.
        if (projectionBindingExpression.Type.IsNullableType()
            && _queryExpression.Select.JoinScope.Levels.FirstOrDefault(
                l => l.IsLeftOuter && fieldInfo.ElementName.StartsWith(l.InnerPrefix + ".", StringComparison.Ordinal)) is { } level
            && level.InnerEntityType.FindPrimaryKey() is { } key)
        {
            valueExpression = Expression.Condition(
                Expression.Equal(
                    BsonBinding.CreateReferenceDocumentOrNull(
                        BsonBinding.CreateGetValueExpression(_docParameter, level.InnerPrefix, false, typeof(BsonDocument), level.InnerEntityType),
                        key.Properties[0]),
                    Expression.Constant(null, typeof(BsonDocument))),
                Expression.Default(valueExpression.Type),
                valueExpression);
        }

        // Mandatory: a `.Value`-peeled leaf (`x.o.Rank.Value` over `int? Rank`) reads `int?` but the binding expects `int`
        // (shaper-compile type mismatch). Pinned by NativeJoinTests.Whole_entity_leaf_beside_a_renamed_or_dotted_scalar_leaf_reads_correctly.
        result = valueExpression.ConvertIfRequired(projectionBindingExpression.Type);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Ignores <paramref name="alias"/> and reads <paramref name="field"/> at its natural root-relative location (through
    /// "_outer" when <see cref="MongoQueryExpression.UsesDriverJoinFields"/>).
    /// </remarks>
    protected override Expression ReadDocumentConstructionMember(
        MongoDocumentConstructionExpression construction, string alias, string memberName, MongoFieldExpression field,
        Type memberType)
    {
        var docExpr = ResolveSourceDocument(null);

        // A join-scope member's ElementName is a dotted path relative to docExpr ("_lookup_Customer.CustomerID"): walk it with
        // the multi-segment helper (an absent intermediate, an unmatched left-outer row, reads null). Dispatching on the dot is
        // safe only because TryGetDocumentConstructionLeaf declines dotted root-relative members; if relaxed, carry provenance.
        if (field.ElementName.Contains('.'))
        {
            return BsonBinding.CreateGetPropertyValueAtPath(docExpr, field.ElementName.Split('.'), field.Property, memberType);
        }

        return CreateGetValueExpression(docExpr, field.Property, memberType);
    }

    /// <summary>
    /// Binds a scalar member access on a singleton (reference) navigation in a mixed projection
    /// (e.g. <c>select new { A = o.Customer, B = o.Customer.City }</c>). The mapped expression is a
    /// <see cref="MemberExpression"/> (EF Core's <c>PropertyExpression</c>) whose source is the navigation
    /// target's <see cref="StructuralTypeShaperExpression"/>. Because the accessed property belongs to the
    /// navigation target rather than the query root, it is read from the joined sub-document: the driver's
    /// native LeftJoin places the lone joined reference under <c>"_inner"</c>. Returns <see langword="false"/>
    /// for anything that is not such a navigation member access so the caller can fall back to its other
    /// resolution paths.
    /// </summary>
    private bool TryBindNavigationMemberAccess(Expression? mappedExpression, Type resultType, [NotNullWhen(true)] out Expression? result)
    {
        result = null;

        StructuralTypeShaperExpression shaper;
        IProperty? property;
        switch (mappedExpression)
        {
            case MemberExpression { Expression: StructuralTypeShaperExpression memberShaper } memberExpression:
                shaper = memberShaper;
                property = shaper.StructuralType is IEntityType memberEntityType
                    ? memberEntityType.FindProperty(memberExpression.Member)
                    : null;
                break;

            case MethodCallExpression methodCallExpression
                when methodCallExpression.Method.IsEFPropertyMethod()
                     && methodCallExpression.Arguments[0] is StructuralTypeShaperExpression efPropertyShaper
                     && methodCallExpression.Arguments[1] is ConstantExpression { Value: string propertyName }:
                shaper = efPropertyShaper;
                property = shaper.StructuralType is IEntityType efPropertyEntityType
                    ? efPropertyEntityType.FindProperty(propertyName)
                    : null;
                break;

            default:
                return false;
        }

        // Only a joined navigation target. A root-entity property (select new { o, o.CustomerID }) is read from
        // "_outer" by TryResolveFieldAccess; reading it from "_inner" would return the joined document's value.
        // Also the root's own shaper typed as a derived type after OfType<TDerived>() (structural, by binding: a joined
        // side of the root's own hierarchy may have the same type).
        if (property == null || shaper.StructuralType == _rootEntityType || IsRootProjectionShaper(shaper))
        {
            return false;
        }

        // Only the driver-native single-reference join shape (joined document under "_inner") is supported here.
        if (!_queryExpression.UsesDriverJoinFields)
        {
            return false;
        }

        var innerDoc = CreateGetJoinedDocument("_inner", (IEntityType)shaper.StructuralType);
        result = CreateGetScalarExpression(innerDoc, property, resultType);
        return true;
    }

    /// <summary>
    /// Binds an unfiltered embedded (owned) collection <c>Count</c>/<c>LongCount</c> projection leaf (e.g.
    /// <c>select new { b, N = b.Posts.Count }</c>). <see cref="MongoProjectionBindingExpressionVisitor"/> maps
    /// such a leaf as <c>source == null ? default : Count(AsQueryable(EF.Property(shaper, nav)))</c>, or as the bare
    /// <c>Count(AsQueryable(EF.Property(shaper, nav)))</c> when the navigation's array is never null; here the
    /// stored array is read from the materialized document and its length taken, treating a missing or null
    /// array as empty. Returns <see langword="false"/> for any other shape (including a filtered count).
    /// </summary>
    private bool TryBindEmbeddedCollectionCountLeaf(Expression? mappedExpression, Type resultType, [NotNullWhen(true)] out Expression? result)
    {
        result = null;

        var countCall = mappedExpression is ConditionalExpression { IfFalse: MethodCallExpression guarded }
            ? guarded
            : mappedExpression as MethodCallExpression;

        if (countCall is not
            {
                Method.Name: nameof(Queryable.Count) or nameof(Queryable.LongCount),
                Arguments: [MethodCallExpression { Method.Name: nameof(Queryable.AsQueryable), Arguments: [var source] }]
            }
            || source is not MethodCallExpression efPropertyCall
            || !efPropertyCall.Method.IsEFPropertyMethod()
            || efPropertyCall.Arguments[1] is not ConstantExpression { Value: string navigationName }
            || efPropertyCall.Arguments[0] is not StructuralTypeShaperExpression { StructuralType: IEntityType owner }
            || owner != _rootEntityType
            || owner.FindNavigation(navigationName) is not { } navigation
            || !navigation.IsEmbedded())
        {
            return false;
        }

        var array = BsonBinding.CreateGetBsonArray(_docParameter, navigation.TargetEntityType.GetContainingElementName()!);
        Expression count = Expression.Property(
            Expression.Coalesce(array, Expression.New(typeof(BsonArray))), nameof(BsonArray.Count));
        result = count.Type == resultType ? count : Expression.Convert(count, resultType);
        return true;
    }

    // Client-evaluated computed leaf: every scalar property access becomes a document read, so every operand reads its own value, and the rest (string/Math calls,
    // Length, arithmetic, comparisons, casts, conditionals, coalesces) runs client-side with the nulls of the server (NullPropagatingEvaluator). A null that is left for a
    // value that can't be null throws, as EF does. Declines if any entity reference is left, and over a retained pushed-down
    // Select (Distinct, set op): the driver then returns projected documents lacking the properties the leaf reads.
    private bool TryBindClientComputedLeaf(Expression? mappedExpression, Type resultType, [NotNullWhen(true)] out Expression? result)
    {
        result = null;

        // Stricter than TryBindArithmeticLeaf's guard (which admits a driver Join's whole { _outer, _inner } documents): any
        // retained Select declines here, leaving a Join's arithmetic leaf to TryBindArithmeticLeaf after this arm.
        if (_pushedDownSelectRetained
            || mappedExpression is null || !MongoProjectionBindingExpressionVisitor.IsClientComputedLeaf(mappedExpression, acceptsConsumedToString: true))
        {
            return false;
        }

        var evaluator = new NullPropagatingEvaluator(this);
        var value = evaluator.Evaluate(mappedExpression);
        if (evaluator.Unresolved)
        {
            return false;
        }

        result = (value.Type.IsNullableValueType() && resultType.IsValueType && !resultType.IsNullableValueType()
            ? Expression.Property(value, nameof(Nullable<int>.Value))
            : value).ConvertIfRequired(resultType);
        return true;
    }

    // Rewrites a computed leaf so that it answers what the server does where a value is null, or isn't there because the reference or the owned object that it belongs to is
    // missing, also if its type can't be null (`(int?)o.Customer.Since.Year`): every value is read as a nullable, and an operator, a member or a call of a null is null.
    // As on the server and with C#'s lifted operators, a comparison with a null is false (`!=` is true), a null test takes the other branch, a null text in a concatenation is
    // empty, and a call that answers a bool is false. What is returned can have the nullable form of the type of the node.
    private sealed class NullPropagatingEvaluator(MongoMixedProjectionBindingRemovingExpressionVisitor owner)
    {
        private static readonly MethodInfo ObjectEqualsMethodInfo
            = typeof(object).GetMethod(nameof(Equals), BindingFlags.Static | BindingFlags.Public, [typeof(object), typeof(object)])!;

        // Whether something still references an entity.
        internal bool Unresolved { get; private set; }

        internal Expression Evaluate(Expression node)
        {
            switch (node)
            {
                case ConstantExpression:
                    return node;

                case var _ when NativeQueryParameter.TryGetQueryParameterName(node, out _):
                    return NativeQueryParameter.ReplaceQueryParameters(node, QueryCompilationContext.QueryContextParameter);

                case BinaryExpression { NodeType: ExpressionType.And or ExpressionType.Or or ExpressionType.ExclusiveOr } condition when condition.Type == typeof(bool):
                    return Expression.MakeBinary(condition.NodeType, EvaluateTest(condition.Left), EvaluateTest(condition.Right));

                // `new DateTime(x.Since.Year, 1, 1)`
                case NewExpression { Constructor: not null } construction when MongoProjectionBindingExpressionVisitor.IsConstructedTime(construction):
                    return PropagateNull(
                        construction.Type, construction.Arguments.Select(Evaluate).ToList(),
                        construction.Constructor.GetParameters().Select(p => p.ParameterType.IsValueType && !p.ParameterType.IsNullableValueType()).ToList(),
                        values => construction.Update(values));

                // `((DateTime?)o.Home.Since).Value`, as after `Select(o => (DateTime?)o.Home.Since)`: the Value of a required value is the value itself (#592).
                case MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } lift } value
                    when lift.Type.IsNullableValueType() && lift.Operand.Type.IsValueType && !lift.Operand.Type.IsNullableValueType():
                    return Evaluate(lift.Operand.Type == value.Type ? lift.Operand : Expression.MakeUnary(lift.NodeType, lift.Operand, value.Type, lift.Method));

                case MemberExpression member:
                    return TryRead(member) ?? EvaluateMember(member);

                case MethodCallExpression call:
                    return call.TryGetEFPropertyArguments(out _, out _) ? TryRead(call) ?? MarkUnresolved(call) : EvaluateCall(call);

                case ConditionalExpression conditional:
                    var (ifTrue, ifFalse) = Align(Evaluate(conditional.IfTrue), Evaluate(conditional.IfFalse));
                    return Expression.Condition(EvaluateTest(conditional.Test), ifTrue, ifFalse);

                case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } condition:
                    return Expression.MakeBinary(condition.NodeType, EvaluateTest(condition.Left), EvaluateTest(condition.Right));

                case BinaryExpression { NodeType: not ExpressionType.Coalesce } binary
                    when binary.Left.Type.IsValueType && binary.Right.Type.IsValueType && binary.Left.Type.UnwrapNullableType() != binary.Right.Type.UnwrapNullableType():
                    // A date and a time span: an operator is lifted only if both sides are nullable.
                    var (one, other) = (Evaluate(binary.Left), Evaluate(binary.Right));
                    return one.Type.IsNullableValueType() || other.Type.IsNullableValueType()
                        ? Expression.MakeBinary(
                            binary.NodeType, one.ConvertIfRequired(one.Type.MakeNullable()), other.ConvertIfRequired(other.Type.MakeNullable()), liftToNull: false, binary.Method)
                        : Expression.MakeBinary(binary.NodeType, one, other, liftToNull: false, binary.Method);

                case BinaryExpression binary:
                    var (left, right) = Align(Evaluate(binary.Left), Evaluate(binary.Right));
                    return Expression.MakeBinary(binary.NodeType, left, right, liftToNull: false, binary.Method);

                // A bool of an owned object that isn't there counts as false. MissingBoolNegation has rewritten one of a missing reference.
                case UnaryExpression { NodeType: ExpressionType.Not } not when not.Operand.Type == typeof(bool):
                    return not.Update(owner.TryReadScalarProperty(not.Operand, typeof(bool), out var flag) ? flag : EvaluateTest(not.Operand));

                // `x.Score != null ? (int?)x.Score.Value : null` comes without its test: the value as a nullable is the nullable itself.
                case UnaryExpression cast when cast.Type.IsNullableValueType() && EvaluateCastOfValue(cast) is { } nullable:
                    return nullable;

                case UnaryExpression unary:
                    var operand = Evaluate(unary.Operand);
                    return Expression.MakeUnary(
                        unary.NodeType, operand, operand.Type.IsNullableType() && unary.Type.IsValueType ? unary.Type.MakeNullable() : unary.Type, unary.Method);

                default:
                    return MarkUnresolved(node);
            }
        }

        // `(long?)x.Score.Value`: only casts around the Value.
        private Expression? EvaluateCastOfValue(Expression node)
            => node switch
            {
                MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } source } when source.Type.IsNullableValueType() => Evaluate(source),
                UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } cast when cast.Type.IsValueType && EvaluateCastOfValue(cast.Operand) is { } value
                    => Expression.MakeUnary(cast.NodeType, value, cast.Type.MakeNullable(), cast.Method),
                _ => null
            };

        private Expression EvaluateTest(Expression node)
            => Evaluate(node) is var test && test.Type == typeof(bool?) ? Expression.Coalesce(test, Expression.Constant(false)) : test;

        private Expression EvaluateMember(MemberExpression node)
        {
            if (node.Expression is not { } source)
            {
                return node;
            }

            var receiver = Evaluate(source);
            return source.Type.IsNullableValueType()
                ? node.Update(receiver)
                : PropagateNull(node.Type, [receiver], [true], values => node.Update(values[0]));
        }

        private Expression EvaluateCall(MethodCallExpression node)
        {
            // They compare with a null: two nulls are equal, and a null text is less than any other.
            if (node is { Method.Name: nameof(Equals), Object: { } compared, Arguments: [var equalTo] })
            {
                return Expression.Call(
                    ObjectEqualsMethodInfo, Expression.Convert(Evaluate(compared), typeof(object)), Expression.Convert(Evaluate(equalTo), typeof(object)));
            }

            if (node.Object?.Type == typeof(string) && node.Method.Name is nameof(string.CompareTo) or nameof(string.Equals)
                && node.Arguments[0].Type == typeof(string)
                && typeof(string).GetMethod(
                    node.Method.Name == nameof(string.Equals) ? nameof(string.Equals) : nameof(string.Compare),
                    [typeof(string), .. node.Arguments.Select(a => a.Type)]) is { IsStatic: true } comparison)
            {
                return Expression.Call(comparison, [Evaluate(node.Object!), .. node.Arguments.Select(Evaluate)]);
            }

            var parameters = node.Method.GetParameters();
            var operands = node.Arguments.Select(Evaluate).ToList();

            // .NET throws for most null arguments of a string's methods. Replace removes the text if the new one is null.
            var isTextCall = node.Object?.Type == typeof(string);
            var propagates = parameters.Select(
                (p, i) => p.ParameterType.IsValueType
                    ? !p.ParameterType.IsNullableValueType()
                    : isTextCall && node.Arguments[i] is not ConstantExpression && !(i == 1 && node.Method.Name == nameof(string.Replace))).ToList();
            if (node.Object is { } instance)
            {
                operands.Insert(0, Evaluate(instance));
                propagates.Insert(0, !instance.Type.IsNullableValueType());
            }

            return PropagateNull(node.Type, operands, propagates, values => node.Object is null ? node.Update(null, values) : node.Update(values[0], values.Skip(1)));
        }

        // `operand == null ? null : create(operand)`, for each operand that can be null and that propagates it, evaluating each operand once, and none after a null.
        private static Expression PropagateNull(
            Type type, IReadOnlyList<Expression> operands, IReadOnlyList<bool> propagates, Func<IReadOnlyList<Expression>, Expression> create)
        {
            var variables = new List<ParameterExpression>();
            var values = new List<Expression>();
            Expression? anyNull = null;
            for (var i = 0; i < operands.Count; i++)
            {
                if (!propagates[i] || !operands[i].Type.IsNullableType() || operands[i] is ConstantExpression { Value: not null })
                {
                    values.Add(operands[i]);
                    continue;
                }

                var variable = Expression.Variable(operands[i].Type);
                var isNull = Expression.Equal(Expression.Assign(variable, operands[i]), Expression.Constant(null, variable.Type));
                variables.Add(variable);
                values.Add(variable.Type.IsNullableValueType() ? Expression.Property(variable, nameof(Nullable<int>.Value)) : variable);
                anyNull = anyNull is null ? isNull : Expression.OrElse(anyNull, isNull);
            }

            var result = create(values);
            if (anyNull is null)
            {
                return result;
            }

            var resultType = type == typeof(bool) ? type : type.MakeNullable();
            return Expression.Block(
                resultType,
                variables,
                Expression.Condition(
                    anyNull,
                    type == typeof(bool) ? Expression.Constant(false) : Expression.Constant(null, resultType),
                    result.ConvertIfRequired(resultType)));
        }

        // If one of two values of the same type can be null, both have the nullable type.
        private static (Expression, Expression) Align(Expression left, Expression right)
            => left.Type != right.Type && left.Type.UnwrapNullableType() == right.Type.UnwrapNullableType()
                ? (left.ConvertIfRequired(left.Type.MakeNullable()), right.ConvertIfRequired(right.Type.MakeNullable()))
                : (left, right);

        // `(int?)(x.Score.Value + 1)` throws for a null, as in C#.
        private Expression? TryRead(Expression node)
        {
            var isValueOfNullable = node is MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } source } && source.Type.IsNullableValueType();
            return owner.TryReadScalarProperty(node, isValueOfNullable ? node.Type : node.Type.MakeNullable(), out var read) ? read : null;
        }

        private Expression MarkUnresolved(Expression node)
        {
            Unresolved = true;
            return node;
        }
    }

    /// <inheritdoc />
    protected override Expression ResolveWholeDocumentSource(Expression documentExpression)
        => ResolveSourceDocument(documentExpression);

    // The document a resolved field access reads from: its own, else the root. Under the driver's native Join, root-entity
    // scalars live in "_outer" but the resolver returns the root doc parameter for them, so redirect it.
    private Expression ResolveSourceDocument(Expression? documentExpression)
    {
        var docExpr = documentExpression ?? _docParameter;
        return _queryExpression.UsesDriverJoinFields && ReferenceEquals(docExpr, _docParameter)
            ? CreateGetValueExpression(_docParameter, "_outer", true, typeof(BsonDocument))
            : docExpr;
    }

    // `(int?)c.Address.Rank`: a cast of the member itself is null where the optional value isn't there (see CreateGetScalarExpression).
    protected override Expression VisitUnary(UnaryExpression node)
    {
        var visited = base.VisitUnary(node);
        return node.Operand is ProjectionBindingExpression
               && visited is UnaryExpression
               {
                   NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked,
                   Operand: MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: ConditionalExpression value }
               }
               && visited.Type.IsNullableValueType()
            ? value.Type == visited.Type ? value : Expression.MakeUnary(node.NodeType, value, visited.Type)
            : visited;
    }

    // Reads a property as a value of its own. If the document isn't there (a join that matched nothing, an owned object), a value that can be null is null, also when the
    // property can't be. Any other value of a joined entity, or of something it owns, can't be read if the join matched nothing.
    private Expression CreateGetScalarExpression(Expression document, IProperty property, Type type)
    {
        // The same goes for a member of an optional complex value that isn't there.
        if (property.ClrType.IsValueType
            && !property.ClrType.IsNullableValueType()
            && MongoAggregationExpressionRenderer.OptionalComplexAncestorCount(property) > 0)
        {
            var nullableType = property.ClrType.MakeNullable();
            var value = Expression.Condition(
                Expression.Equal(document, Expression.Constant(null, document.Type)),
                Expression.Constant(null, nullableType),
                CreateGetValueExpression(document, property, property.ClrType).ConvertIfRequired(nullableType));
            return (type.IsNullableType() ? (Expression)value : Expression.Property(value, nameof(Nullable<int>.Value))).ConvertIfRequired(type);
        }

        if (type.IsNullableType() && !property.IsOwnedTypeKey() && document is MethodCallExpression)
        {
            return BsonBinding.CreateGetNullablePropertyValue(document, property).ConvertIfRequired(type);
        }

        var isStoredKey = property.IsStoredOwnedTypeKey();
        if ((property.IsOwnedTypeKey() && !isStoredKey) || !BsonBinding.TryRequireJoinedDocument(document, out var requiredDocument))
        {
            return isStoredKey
                ? CreateGetStoredValueExpression(document, property, type)
                : CreateGetValueExpression(document, property, type);
        }

        return type.IsNullableType()
            ? BsonBinding.CreateGetNullablePropertyValue(document, property).ConvertIfRequired(type)
            : CreateGetStoredValueExpression(requiredDocument, property, type);
    }

    // Reads a scalar property access (member or EF.Property, on the root entity or a joined navigation target) from the
    // materialized document.
    private bool TryReadScalarProperty(Expression node, Type type, [NotNullWhen(true)] out Expression? read)
    {
        if (TryBindNavigationMemberAccess(node, type, out read))
        {
            return true;
        }

        var fieldAccess = TryResolveFieldAccess(node);
        if (fieldAccess.Property is not { } property)
        {
            read = null;
            return false;
        }

        read = CreateGetScalarExpression(ResolveSourceDocument(fieldAccess.DocumentExpression), property, type);
        return true;
    }

    // Binds a string-to-char-sequence leaf (`select new { P = b.City.AsEnumerable(), b.Posts }`, also ToList/ToArray) against
    // the whole document: reads through the source IProperty (converters/BsonRepresentation apply) and rebuilds the call.
    private bool TryBindStringSequenceLeaf(Expression? mappedExpression, Type resultType, [NotNullWhen(true)] out Expression? result)
    {
        result = null;

        if (mappedExpression is not MethodCallExpression call
            || !NativeProjectionBinder.IsStringSequenceMaterializationCall(call))
        {
            return false;
        }

        var fieldAccess = TryResolveFieldAccess(call.Arguments[0]);
        if (fieldAccess.Property is not { } property)
        {
            return false;
        }

        // The emit side only admits string-typed sources: a non-string property means the two sides disagree.
        Debug.Assert(property.ClrType == typeof(string),
            $"String-sequence projection leaf resolved to non-string property '{property.Name}' of type '{property.ClrType}'.");

        result = Expression.Call(
            call.Method, CreateGetValueExpression(ResolveSourceDocument(fieldAccess.DocumentExpression), property, typeof(string)));
        result = result.ConvertIfRequired(resultType);

        return true;
    }

    /// <summary>
    /// Binds a computed-arithmetic projection leaf (e.g. <c>select new { c, Total = c.Age * c.Score }</c>).
    /// <see cref="MongoProjectionBindingExpressionVisitor"/> registers such a leaf as the raw
    /// <see cref="BinaryExpression"/> (not decomposed into independent operand bindings — see its arithmetic
    /// case), because the mapped projection is stored once per <c>ProjectionMember</c> and decomposing would
    /// have both operands clobber that single slot. In this mixed path the driver-LINQ Select was stripped
    /// (full <see cref="BsonDocument"/>s come back), so the arithmetic must be evaluated client-side: each
    /// operand is resolved to a document read (recursing for nested arithmetic) and the same operator is
    /// rebuilt over the resolved reads. Returns <see langword="false"/> for anything that is not such an
    /// arithmetic leaf so the caller can fall back to its other resolution paths.
    /// </summary>
    private bool TryBindArithmeticLeaf(Expression? mappedExpression, Type resultType, [NotNullWhen(true)] out Expression? result)
    {
        result = null;

        // Over a retained pushed-down Select the driver returns projected documents ({ R, V }) lacking the operands' source
        // elements: every operand would read as missing and the leaf answer a silently wrong value (EF-460). Decline so the
        // query fails loudly (the projected value can't be read by name: $concat answers null where C# treats null as empty).
        // The flag is also set for a driver Join, whose documents are whole ({ _outer, _inner }) and keep client re-evaluation.
        if (_pushedDownSelectRetained && _queryExpression.Select.JoinScope is null && !_queryExpression.UsesDriverJoinFields)
        {
            return false;
        }

        if (mappedExpression is not BinaryExpression binaryExpression
            || !NativeProjectionBinder.IsArithmeticLeafShape(binaryExpression))
        {
            return false;
        }

        var left = ResolveArithmeticOperand(binaryExpression.Left);
        var right = ResolveArithmeticOperand(binaryExpression.Right);

        result = Expression.MakeBinary(
            binaryExpression.NodeType, left, right, binaryExpression.IsLiftedToNull, binaryExpression.Method);
        result = result.ConvertIfRequired(resultType);

        return true;
    }

    /// <summary>
    /// Resolves one operand of a computed-arithmetic projection leaf (see <see cref="TryBindArithmeticLeaf"/>)
    /// to an expression that reads its value from the materialized document. Constants pass through unchanged;
    /// nested arithmetic recurses; a scalar property access (member or <c>EF.Property</c>, on the root entity
    /// or a joined navigation target) is resolved the same way a standalone scalar leaf would be.
    /// </summary>
    private Expression ResolveArithmeticOperand(Expression operand)
    {
        var unwrapped = operand.RemoveConvert();

        if (unwrapped is ConstantExpression)
        {
            return operand;
        }

        if (unwrapped is BinaryExpression nestedBinary && NativeProjectionBinder.IsArithmeticLeafShape(nestedBinary))
        {
            Expression nestedResult = Expression.MakeBinary(
                nestedBinary.NodeType,
                ResolveArithmeticOperand(nestedBinary.Left),
                ResolveArithmeticOperand(nestedBinary.Right),
                nestedBinary.IsLiftedToNull,
                nestedBinary.Method);

            return nestedResult.ConvertIfRequired(operand.Type);
        }

        if (TryReadScalarProperty(unwrapped, operand.Type, out var propertyRead))
        {
            return propertyRead;
        }

        var fieldAccess = TryResolveFieldAccess(unwrapped);
        if (fieldAccess.FieldName != null)
        {
            return BsonBinding.CreateGetElementValue(
                fieldAccess.DocumentExpression ?? _docParameter, fieldAccess.FieldName, operand.Type);
        }

        throw new InvalidOperationException(CoreStrings.TranslationFailed(operand.Print()));
    }
}
