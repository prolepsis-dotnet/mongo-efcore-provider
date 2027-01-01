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
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// <see cref="MongoExpressionTranslator"/> — the documents of a join. Once every <c>$lookup</c> has run, a row is the root document with each
/// joined document at its alias, so one translator resolves the members of all of them, each scope by its own parameter.
/// </summary>
/// <remarks>
/// A left-outer join leaves no document where it matched nothing. Everything read from it is then missing, which has to read as null:
/// <see cref="MayBeMissingInJoin"/> marks the field <see cref="MongoFieldExpression.NullSafe"/>, because the aggregation dialect equates missing
/// with nothing and orders it below every value.
/// </remarks>
internal sealed partial class MongoExpressionTranslator
{
    /// <summary>One document of a joined row.</summary>
    /// <param name="Parameter">Stands for the document in the translated expression.</param>
    /// <param name="EntityType">The type its members resolve against.</param>
    /// <param name="Path">The alias it is at, or <see langword="null"/> for the root document.</param>
    /// <param name="MayBeMissing">Whether a row can lack it, because its join is left-outer.</param>
    internal readonly record struct JoinedScope(
        ParameterExpression Parameter, IEntityType EntityType, string? Path, bool MayBeMissing)
    {
        public string Prefix(string path)
            => Path is null ? path : $"{Path}.{path}";
    }

    private readonly IReadOnlyList<JoinedScope>? _joinedScopes;

    /// <summary>Creates a translator over the documents of a join, the root document first.</summary>
    public MongoExpressionTranslator(IReadOnlyList<JoinedScope> joinedScopes)
        : this(joinedScopes[0].EntityType, joinedScopes[0].Parameter)
    {
        _joinedScopes = joinedScopes;
    }

    private JoinedScope? FindJoinedScope(Expression node)
    {
        foreach (var scope in _joinedScopes ?? [])
        {
            if (ReferenceEquals(scope.Parameter, node))
                return scope;
        }

        return null;
    }

    private static string JoinPath(string? scopePath, IEnumerable<string> segments)
        => scopePath is null ? string.Join(".", segments) : $"{scopePath}.{string.Join(".", segments)}";

    /// <summary>
    /// Whether a field of a joined row can be missing: it is nullable, in a document or an owned type that is not there, or read through a cast from
    /// a document of another type.
    /// </summary>
    private bool MayBeMissingInJoin(IProperty property, string path)
    {
        if (_joinedScopes is null)
            return false;

        if (property.IsNullable)
            return true;

        foreach (var scope in _joinedScopes)
        {
            if (scope.Path is not null && path.StartsWith(scope.Path + ".", StringComparison.Ordinal))
                return scope.MayBeMissing || IsMissingFrom(scope);
        }

        return IsMissingFrom(_joinedScopes[0]);

        bool IsMissingFrom(JoinedScope scope)
            => path != scope.Prefix(GetPropertyFieldPath(property))
               || property.DeclaringType is IEntityType declaringType
               && declaringType != scope.EntityType
               && scope.EntityType.IsAssignableFrom(declaringType);
    }

    /// <summary>
    /// A joined document compared as a whole: with null (whether the join matched), with another document of the row, or with a constant,
    /// a parameter or a construction of a type of its hierarchy, by key. Two documents that are both missing are equal, like two nulls. For
    /// <c>(Dog)v.Animal == dog</c> the type is compared too: .NET throws for a cat, which is equal to no dog here. <c>v.Animal as Dog</c> was rewritten
    /// before (<see cref="Visitors.DowncastEqualityRewriter"/>), and <see cref="TryTranslateDowncastNullCheck"/> tests either cast for null.
    /// </summary>
    private bool TryTranslateJoinedEntityComparison(Expression node, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;

        Expression left, right;
        var isNotEqual = false;
        switch (node)
        {
            case BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual } binary:
                (left, right, isNotEqual) = (binary.Left, binary.Right, binary.NodeType == ExpressionType.NotEqual);
                break;
            case MethodCallExpression { Method.Name: nameof(Equals), Object: { } receiver, Arguments: [var argument] }:
                (left, right) = (receiver, argument);
                break;
            case MethodCallExpression { Method.Name: nameof(Equals), Object: null, Arguments: [var first, var second] } equals
                when equals.Method.DeclaringType == typeof(object):
                (left, right) = (first, second);
                break;
            case MethodCallExpression call when TryMatchContainsMethod(call, out var collection, out var item):
                return TryTranslateJoinedEntityContains(collection, item, out result);
            default:
                return false;
        }

        MongoExpression? castTest = null;
        if ((IsCastDocument(left) || IsCastDocument(right))
            && (Unwrap(left) is ConstantExpression { Value: null } || Unwrap(right) is ConstantExpression { Value: null }
                || IsCastDocument(left) && IsCastDocument(right)
                || !TryTranslateDocumentCast(IsCastDocument(left) ? left : right, isNotEqual, out castTest)))
        {
            return false;
        }

        left = Unwrap(left);
        right = Unwrap(right);
        if (FindJoinedScope(left) is not { } scope)
        {
            if (FindJoinedScope(right) is not { } rightScope)
                return false;

            (scope, right) = (rightScope, left);
        }

        if (right is ConstantExpression { Value: null })
        {
            result = scope is { MayBeMissing: true, Path: { } path }
                ? new MongoLookupNullCheckExpression(path, isNotEqual, scope.EntityType.FindPrimaryKey() is not null)
                : new MongoConstantExpression(isNotEqual, forSerialization: null);
            return true;
        }

        if (scope.EntityType.FindPrimaryKey()?.Properties is not { } key)
            return false;

        MongoExpression Key(JoinedScope of, IProperty property)
            => ScopeField(property, of.Prefix(GetPropertyFieldPath(property)));

        var comparison = isNotEqual ? MongoBinaryOperator.NotEqual : MongoBinaryOperator.Equal;
        if (FindJoinedScope(right) is { } other)
        {
            if (castTest is not null)
                return false;

            // Within a hierarchy the key is the root's, so it is stored the same way on both sides.
            if (scope.EntityType.GetRootType() != other.EntityType.GetRootType())
                return false;

            result = scope == other
                ? new MongoConstantExpression(!isNotEqual, forSerialization: null)
                : CombineKeyComparisons(
                    key, property => new MongoBinaryExpression(comparison, Key(scope, property), Key(other, property)) { ComparesEntityKey = true },
                    !isNotEqual);
            return result is not null;
        }

        // A captured instance has no value to read for a shadow key.
        if (!IsOfHierarchy(right.Type, scope.EntityType) || key.Any(p => p.IsShadowProperty()))
            return false;

        result = CombineKeyComparisons(
            key,
            property => TryExtractEntityKeyValue(right, property, out var value)
                // An entity without a key is equal to no document, also to a missing one.
                ? value is MongoConstantExpression { Value: null }
                    ? new MongoConstantExpression(isNotEqual, forSerialization: null)
                    : new MongoBinaryExpression(comparison, Key(scope, property), value) { ComparesEntityKey = true }
                : null,
            !isNotEqual);
        if (result is not null && castTest is not null)
            result = new MongoBinaryExpression(isNotEqual ? MongoBinaryOperator.OrElse : MongoBinaryOperator.AndAlso, castTest, result);

        return result is not null;
    }

    // Whether the cast in `(Dog)v.Animal` gives the document or, for a missing one, null; the opposite for a `!=`.
    private bool TryTranslateDocumentCast(Expression cast, bool negated, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        var document = MemberOwnerType.StripCasts(cast);
        if (HasTypeAs(cast)
            || FindJoinedScope(document) is not { } scope
            || !TryGetDowncastRow(cast, out var type, out _)
            || !TryGetHierarchyRow(document, out _, out var pathPrefix)
            || !MongoDiscriminatorPredicate.TryBuild(type, includeDerived: true, negated, out var typeTest, pathPrefix))
        {
            return false;
        }

        result = scope is { MayBeMissing: true, Path: { } path }
            ? new MongoBinaryExpression(
                negated ? MongoBinaryOperator.AndAlso : MongoBinaryOperator.OrElse, typeTest,
                new MongoLookupNullCheckExpression(path, negated, scope.EntityType.FindPrimaryKey() is not null))
            : typeTest;
        return true;

        static bool HasTypeAs(Expression node)
            => node is UnaryExpression unary && (unary.NodeType == ExpressionType.TypeAs || HasTypeAs(unary.Operand));
    }

    private bool IsCastDocument(Expression node)
        => MemberOwnerType.IsDowncast(node, out var document, out _) && FindJoinedScope(document) is not null;

    // Whether a list of object, an interface or an unmapped base class can be searched for the entity. The CLR type of an item has to say whether it is one:
    // a dictionary doesn't, nor does a class that is mapped as another entity. A cast to an interface that not every row has isn't translated.
    private static bool CanHoldEntities(Type elementType, Expression item, IEntityType entityType)
    {
        var root = entityType.GetRootType();
        return elementType.IsAssignableFrom(entityType.ClrType)
               && !MemberOwnerType.CastsToAnotherType(item)
               && !root.HasSharedClrType
               && !entityType.Model.GetEntityTypes().Any(e => e.GetRootType() != root && root.ClrType.IsAssignableFrom(e.ClrType));
    }

    // `customers.Contains(o.Customer)`: a null in the list matches a document that is not there, as in C#. The list can also be one of object, an
    // interface or an unmapped base class: its other items are equal to no document.
    private bool TryTranslateJoinedEntityContains(Expression collection, Expression item, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;
        MongoExpression? castTest = null;
        if (IsCastDocument(item) && !TryTranslateDocumentCast(item, negated: false, out castTest)
            || FindJoinedScope(Unwrap(item)) is not { Path: not null } scope
            || Unwrap(collection).Type.TryGetEnumerableElementType() is not { } elementType
            || !IsOfHierarchy(elementType, scope.EntityType) && !CanHoldEntities(elementType, item, scope.EntityType)
            || scope.EntityType.FindPrimaryKey()?.Properties is not [var key]
            || key.IsShadowProperty()
            || TranslateEntityKeyInValues(collection, key) is not { } values)
        {
            return false;
        }

        result = new MongoInExpression(ScopeField(key, scope.Prefix(GetPropertyFieldPath(key))), values, negated: false);
        if (castTest is not null)
            result = new MongoBinaryExpression(MongoBinaryOperator.AndAlso, castTest, result);

        return true;
    }
}
