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
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Extensions;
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

        if (!TryResolveKeyAccess(owner, scope, out var ownerPath, out var ownerSource))
            return false;

        if (TryGetKeyObject(ownerPath, scope) is { } keyObject)
        {
            if (GetElementNameOfMember(keyObject, member) is not { } elementName)
                return false;

            path = ownerPath + "." + elementName;
            source = Expression.MakeMemberAccess(ownerSource, member.Member);
            return true;
        }

        if (!TryGetConstructedMember(ownerSource, member.Member.Name, member.Type, out var partName, out source))
            return false;

        path = ownerPath + "." + partName;
        return true;
    }

    // A key part that is a whole owned object or complex value (`GroupBy(o => o.Address)`). It is grouped by its contents, in the form of
    // MongoAggregationExpressionRenderer.TryRenderOwnedContents: a document with an element for each mapped member, or null if there is no object.
    private static bool IsKeyObject(MongoGroupingKeyPart part, [NotNullWhen(true)] out ITypeBase? type)
        => (type = part.FieldRef is MongoElementRefExpression { OwnedValue: { IsCollection: false } value } ? value.EntityType : null) is not null;

    private static string PathOf(MongoGroupingKeyPart part)
        => part.Name is null ? GroupIdFieldName : GroupIdFieldName + "." + part.Name;

    // The type of the object of the key that is at `path`, which can be inside another one.
    private static ITypeBase? TryGetKeyObject(string path, GroupBindingScope scope)
    {
        foreach (var part in scope.KeyParts)
        {
            if (!IsKeyObject(part, out var type))
                continue;

            var partPath = PathOf(part);
            if (path == partPath)
                return type;

            if (!path.StartsWith(partPath + ".", StringComparison.Ordinal))
                continue;

            foreach (var name in path[(partPath.Length + 1)..].Split('.'))
            {
                type = type is null ? null : ObjectsOf(type).FirstOrDefault(o => o.ElementName == name).Type;
            }

            return type;
        }

        return null;
    }

    private static bool HoldsKeyObject(string path, GroupBindingScope scope)
        => TryGetKeyObject(path, scope) is not null
           || scope.KeyParts.Any(part => IsKeyObject(part, out _) && PathOf(part).StartsWith(path + ".", StringComparison.Ordinal));

    // The single objects that are stored inside an object.
    private static IEnumerable<(string Name, string? ElementName, ITypeBase Type)> ObjectsOf(ITypeBase type)
        => type.GetComplexProperties().Where(p => !p.IsCollection).Select(p => (p.Name, (string?)p.GetElementName(), (ITypeBase)p.ComplexType))
            .Concat(
                type is IEntityType entityType
                    ? entityType.GetNavigations().Where(n => n.IsEmbedded() && !n.IsCollection)
                        .Select(n => (n.Name, n.TargetEntityType.GetContainingElementName(), (ITypeBase)n.TargetEntityType))
                    : []);

    private static string? GetElementNameOfMember(ITypeBase type, MemberExpression member)
        => type.FindProperty(member.Member.Name) is { } property
            ? !property.IsPrimitiveCollection && !property.IsCompositeKeyPart() && property.ClrType == member.Type ? property.GetElementName() : null
            : ObjectsOf(type).FirstOrDefault(o => o.Name == member.Member.Name).ElementName;

    // Whether `path` reads a value that can't be null of an object of the key that may be missing: there is no value then, which isn't a 0.
    private static bool ReadsValueOfOptionalKeyObject(string path, Type type, GroupBindingScope scope)
    {
        if (!IsNonNullableValueType(type) || path.LastIndexOf('.') is not (> 0 and var end) || TryGetKeyObject(path[..end], scope) is null)
            return false;

        var part = scope.KeyParts.First(p => IsKeyObject(p, out _) && path.StartsWith(PathOf(p) + ".", StringComparison.Ordinal));
        for (var objectPath = path[..end]; ; objectPath = objectPath[..objectPath.LastIndexOf('.')])
        {
            // An object is there if one inside it is.
            if (scope.PresentObjects.Any(p => p == objectPath || p.StartsWith(objectPath + ".", StringComparison.Ordinal)))
                return false;

            var keyObject = TryGetKeyObject(objectPath, scope)!;
            if (objectPath == PathOf(part))
                return part.ThrowsOnNull || IsOptional(keyObject);

            if (IsOptionalInItsOwner(keyObject))
                return true;
        }
    }

    /// <summary>
    /// Whether some groups may have no value at <paramref name="path"/>, a required part of the key, because it is in an object that a document may not have
    /// (<c>o.Address.Number</c>). It reads as the default of its type then, as without a <c>GroupBy</c>. That of a joined entity has to throw.
    /// </summary>
    internal static bool MayLackKeyPart(MongoSelectDefinition select, string path)
        => select.Grouping?.Key.FirstOrDefault(p => path == (p.Name is null ? GroupIdFieldName : GroupIdFieldName + "." + p.Name))
               is { ThrowsOnNull: false, FieldRef: MongoFieldExpression { Property: { IsNullable: false } property } }
           && IsOptional(property.DeclaringType);

    /// <summary>
    /// The same for a value that is read from the elements of a group, which are of <paramref name="elementType"/>. That of a joined entity is stored at another path
    /// than its own, and an element of another type than the one that has the object was cast to it, which has to throw too.
    /// </summary>
    internal static bool MayElementLack(IEntityType elementType, MongoFieldExpression field)
    {
        if (field.Property.IsNullable || !IsOptional(field.Property.DeclaringType))
            return false;

        var path = new List<string> { field.Property.GetElementName() };
        var type = field.Property.DeclaringType;
        while (true)
        {
            switch (type)
            {
                // Reading a member of an optional complex value that isn't there throws.
                case IComplexType { ComplexProperty: { IsNullable: false } complexProperty }:
                    path.Insert(0, complexProperty.GetElementName());
                    type = complexProperty.DeclaringType;
                    break;
                case IEntityType entityType when entityType.FindOwnership() is { IsUnique: true } ownership:
                    path.Insert(0, entityType.GetContainingElementName()!);
                    type = ownership.PrincipalEntityType;
                    break;
                default:
                    return type is IEntityType root && root.IsAssignableFrom(elementType) && field.ElementName == string.Join('.', path);
            }
        }
    }

    // Whether an object, or one that it is stored in, may be missing.
    private static bool IsOptional(ITypeBase type)
        => IsOptionalInItsOwner(type)
           || type switch
           {
               IComplexType { ComplexProperty: var property } => IsOptional(property.DeclaringType),
               IEntityType entityType when entityType.FindOwnership() is { IsUnique: true } ownership => IsOptional(ownership.PrincipalEntityType),
               _ => false
           };

    private static bool IsOptionalInItsOwner(ITypeBase type)
        => type switch
        {
            IComplexType { ComplexProperty: var property } => property.IsNullable,
            IEntityType entityType => entityType.FindOwnership() is { IsUnique: true, IsRequiredDependent: false },
            _ => false
        };

    // The objects of the key that aren't null if `test` is `value`.
    private static IEnumerable<string> FindPresentObjects(Expression test, bool value, GroupBindingScope scope)
        => MongoExpressionTranslator.Unwrap(test) switch
        {
            UnaryExpression { NodeType: ExpressionType.Not } negation => FindPresentObjects(negation.Operand, !value, scope),
            BinaryExpression { NodeType: ExpressionType.AndAlso } both when value
                => FindPresentObjects(both.Left, true, scope).Concat(FindPresentObjects(both.Right, true, scope)),
            BinaryExpression { NodeType: ExpressionType.OrElse } either when !value
                => FindPresentObjects(either.Left, false, scope).Concat(FindPresentObjects(either.Right, false, scope)),
            BinaryExpression check when check.NodeType == (value ? ExpressionType.NotEqual : ExpressionType.Equal)
                                        && TryGetNullCheckOperand(check, out var operand)
                                        && TryResolveKeyAccess(MongoExpressionTranslator.Unwrap(operand), scope, out var path, out _)
                                        && TryGetKeyObject(path, scope) is not null
                => [path],
            _ => []
        };

    // The property of an object of the key whose value is at `path`.
    private static IProperty? TryGetKeyObjectProperty(string path, GroupBindingScope scope)
        => path.LastIndexOf('.') is > 0 and var end && TryGetKeyObject(path[..end], scope) is { } type
            ? type.GetProperties().FirstOrDefault(p => p.GetElementName() == path[(end + 1)..])
            : null;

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
            var index = FindParameter(constructor, name, type);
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
    /// The position of the parameter that gives the property <paramref name="name"/> its value, or -1. The names may differ by case, but one that is the
    /// same goes first: <c>record Row(int a, int A)</c>.
    /// </summary>
    internal static int FindParameter(System.Reflection.ConstructorInfo constructor, string name, Type? type = null)
    {
        var parameters = constructor.GetParameters();
        var index = Find(StringComparison.Ordinal);
        return index >= 0 ? index : Find(StringComparison.OrdinalIgnoreCase);

        int Find(StringComparison comparison)
            => Array.FindIndex(parameters, p => string.Equals(p.Name, name, comparison) && (type is null || p.ParameterType == type));
    }

    /// <summary>
    /// Whether a key, or a part of one, is a construction that is grouped by its members: an anonymous type, a member initializer, or a constructor whose
    /// parameters all are properties of the type (a record). What another constructor makes of its arguments isn't known.
    /// </summary>
    internal static bool IsKeyConstruction(Expression node, [NotNullWhen(true)] out IReadOnlyList<(string MemberName, Expression Value)>? members)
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
        // Missing if there is no object.
        if (TryGetKeyObjectProperty(path, scope) is { } property)
            return new MongoElementRefExpression(
                path, type, nullSafe: true, valueProperty: property, throwsOnNull: throwsOnNull && ReadsValueOfOptionalKeyObject(path, type, scope));

        var part = FindKeyPart(path, scope);
        return new MongoElementRefExpression(
            path, type, valueProperty: part is null ? null : ValuePropertyOf(part.FieldRef, type), throwsOnNull: throwsOnNull && part is { ThrowsOnNull: true },
            computedTime: part is null ? MongoComputedTime.None : MongoDatePartExpression.ComputedTimeOf(part.FieldRef))
            { CharForm = part is null ? MongoCharForm.Default : MongoExpressionTranslator.CharFormOf(part.FieldRef) };
    }

    // Not a Local date or one from the query, whose parts depend on the kind, which the server doesn't know.
    private static bool IsComputedUtcDate(string path, Type type, GroupBindingScope scope)
        => FindKeyPart(path, scope) is { FieldRef: var value } part
           && value.Type.UnwrapNullableType() == typeof(DateTime)
           && ValuePropertyOf(value, value.Type) is null
           && MongoExpressionTranslator.AllFieldsDefaultSerialized(value)
           && NativeDateTimeKindReadBack.IsUtcKeyPart(scope.Select, value, readsNull: part.ThrowsOnNull || type.IsNullableType());

    private static MongoGroupingKeyPart? FindKeyPart(string path, GroupBindingScope scope)
        => scope.KeyParts.FirstOrDefault(p => path == PathOf(p));

    /// <summary>The property whose stored value <paramref name="value"/> passes on unchanged, if it reads as <paramref name="type"/>.</summary>
    internal static Microsoft.EntityFrameworkCore.Metadata.IProperty? ValuePropertyOf(MongoExpression value, Type type)
    {
        var property = value switch
        {
            MongoFieldExpression field => field.Property,
            MongoOuterFieldExpression outer => outer.Property,
            MongoElementRefExpression element => element.ValueProperty,
            // The largest or smallest value of a related collection.
            MongoArrayReduceExpression reduction => reduction.Element?.Property,
            // `g.OrderBy(e => e.Date).First().City`
            MongoArrayItemExpression item => item.Value.Property,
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
        return TryGetNullCheckOperand(node, out var other)
               && TryResolveKeyAccess(MongoExpressionTranslator.Unwrap(other), scope, out _, out var source)
               && source is NewExpression or MemberInitExpression
            ? Expression.Constant(node.NodeType == ExpressionType.NotEqual)
            : null;
    }

    private static bool TryGetNullCheckOperand(BinaryExpression node, [NotNullWhen(true)] out Expression? operand)
    {
        operand = node.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual) ? null
            : IsNull(node.Left) ? node.Right
            : IsNull(node.Right) ? node.Left
            : null;
        return operand is not null;

        static bool IsNull(Expression side) => MongoExpressionTranslator.Unwrap(side) is ConstantExpression { Value: null };
    }

    // `g.Key.Value` is `(int)g.Key`: both read the value of a nullable key or aggregate, and throw if there is none. Lambdas over the elements are left as they are,
    // and so is `g.Key.Value.Year`: the translator knows a member of a date by its receiver.
    private sealed class GroupNullableValueRewriter : ExpressionVisitor
    {
        private static readonly GroupNullableValueRewriter Instance = new();

        internal static Expression Rewrite(Expression node)
            => Instance.Visit(node);

        protected override Expression VisitMember(MemberExpression node)
            => IsNullableValue(node) ? Expression.Convert(Visit(node.Expression!), node.Type)
                : node.Expression is MemberExpression receiver && IsNullableValue(receiver) ? node.Update(receiver.Update(Visit(receiver.Expression!)))
                : base.VisitMember(node);

        private static bool IsNullableValue(MemberExpression node)
            => node is { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullable } && Nullable.GetUnderlyingType(nullable.Type) is not null;

        protected override Expression VisitLambda<T>(Expression<T> node)
            => node;
    }

    // Whether a cast makes a whole number of one with a fraction: `(int)g.Average(o => o.Number)`.
    private static bool IsTruncated(Expression value)
    {
        while (value is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Operand: var operand })
        {
            if (IsWholeNumber(value.Type)
                && Type.GetTypeCode(operand.Type.UnwrapNullableType()) is TypeCode.Double or TypeCode.Single or TypeCode.Decimal)
                return true;

            value = operand;
        }

        return false;
    }

    // Whether a member of the result, or of an object in it, has a source and a value that satisfy the predicate.
    private static bool AnyMember(Expression source, MongoExpression value, Func<Expression, MongoExpression, bool> predicate)
        => value is MongoDocumentConstructionExpression made
            ? source.TryGetProjectionMembers(out var members, allowPositionalConstructorArguments: true)
              && members.Any(m => made.Members.FirstOrDefault(v => v.MemberName == m.MemberName).Value is { } member && AnyMember(m.Value, member, predicate))
            : predicate(source, value);

    // What the server can't truncate is a plain reference still.
    private static bool IsCastByReader(Expression source, MongoExpression value)
        => IsRoundedByReader(source) || value is MongoElementRefExpression && IsTruncated(source);

    /// <summary>
    /// Whether the reader casts the member <paramref name="names"/> of <paramref name="value"/>, an object with a value that it does (<see cref="MongoProjection.CastByReader"/>).
    /// </summary>
    internal static bool IsMemberCastByReader(MongoExpression value, IEnumerable<string> names)
    {
        Expression? source = null;
        foreach (var name in names)
        {
            if (value is not MongoDocumentConstructionExpression made
                || made.SourceOf(name) is not { } memberSource
                || made.Members.FirstOrDefault(m => m.MemberName == name).Value is not { } member)
                return true;

            source = memberSource;
            value = member;
        }

        return source is null
               || value is MongoDocumentConstructionExpression
               || IsRoundedByReader(source)
               || value is MongoElementRefExpression or MongoFieldExpression && IsTruncated(source);
    }

    // `(float)g.Key`: the server has no such type, so the reader casts, and two values can become one. So it does a decimal to a double. Not said of whole numbers, which are exact up to 2^24.
    private static bool IsRoundedByReader(Expression value)
    {
        while (value is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Operand: var operand })
        {
            var from = operand.Type.UnwrapNullableType();
            if (value.Type.UnwrapNullableType() is var to
                && (to == typeof(float) && (from == typeof(double) || from == typeof(decimal)) || to == typeof(double) && from == typeof(decimal)))
                return true;

            value = operand;
        }

        return false;
    }

    // Also an enum.
    private static bool IsWholeNumber(Type type)
        => Type.GetTypeCode(type.UnwrapNullableType()) is >= TypeCode.SByte and <= TypeCode.UInt64;

    // `(short)g.Key` and `(DayOfWeek)(int)g.Key` as the int or long that the server can make of the key. The member's own type is the reader's.
    private static Expression AsServerNumber(Expression value)
    {
        if (value is not UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Operand: var operand })
            return value;

        var type = value.Type.UnwrapNullableType();
        if (type == typeof(object))
            return AsServerNumber(operand);

        if (MongoConvertExpression.ToOperatorFor(type) is not null || !IsTruncated(value))
            return value;

        if (Type.GetTypeCode(operand.Type.UnwrapNullableType()) is TypeCode.Int32 or TypeCode.Int64)
            return type.IsEnum ? operand : value;

        var number = Type.GetTypeCode(type) is TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 ? typeof(long) : typeof(int);
        return Expression.Convert(operand, value.Type.IsNullableType() ? number.MakeNullable() : number);
    }

    /// <summary>
    /// Whether a member of the result is a value that is made from the value of a nullable key or aggregate (<c>(int)g.Key + 1</c>), or from a key or aggregate that
    /// is made from one (<c>GroupBy(o => o.Score.Value)</c>, <c>g.Max(o => o.Score.Value)</c>), and so can only be null for a group where that throws.
    /// </summary>
    private static bool ReadsValueOfNullable(Expression member, GroupBindingScope scope)
        => IsNonNullableValueType(NativeSlotPopulator.UnwrapBoxingToObjectType(member)) && NullableCastFinder.Finds(GroupNullableValueRewriter.Rewrite(member), scope);

    private sealed class NullableCastFinder(GroupBindingScope scope) : ExpressionVisitor
    {
        private bool _found;

        internal static bool Finds(Expression node, GroupBindingScope scope)
        {
            var finder = new NullableCastFinder(scope);
            finder.Visit(node);
            return finder._found;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (!IsNonNullableValueType(node.Type) || !TryResolveKeyAccess(node, scope, out _, out var source))
            {
                _found |= !node.ReferencesParameter(scope.GroupingParameter) && scope.Translator.IsStrictlyReadRowValue(node);
                return base.VisitMember(node);
            }

            Visit(GroupNullableValueRewriter.Rewrite(source));
            return node;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // `g.Max(o => ..)` and `g.Select(o => ..).Max()`. A sum of nothing is 0.
            if (IsNonNullableValueType(node.Type)
                && (node.Method.DeclaringType == typeof(Queryable) || node.Method.DeclaringType == typeof(Enumerable))
                && node.Method.Name is nameof(Queryable.Min) or nameof(Queryable.Max) or nameof(Queryable.Average))
            {
                var values = node.Arguments is [MethodCallExpression { Method.Name: nameof(Queryable.Distinct), Arguments: [var repeated] }]
                    ? repeated
                    : node.Arguments[0];
                var argument = node.Arguments.Count == 1 && values is MethodCallExpression { Method.Name: nameof(Queryable.Select), Arguments: [_, var projection] } ? projection
                    : node.Arguments is [_, var reduced] ? reduced
                    : null;
                if (argument?.UnwrapLambdaFromQuote() is { } selector)
                    Visit(GroupNullableValueRewriter.Rewrite(selector.Body));
            }

            return base.VisitMethodCall(node);
        }

        // The row of a Distinct over single values.
        protected override Expression VisitParameter(ParameterExpression node)
        {
            _found |= !ReferenceEquals(node, scope.GroupingParameter) && scope.Translator.IsStrictlyReadRowValue(node);
            return node;
        }

        protected override Expression VisitUnary(UnaryExpression node)
        {
            _found |= node.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked
                      && Nullable.GetUnderlyingType(node.Operand.Type) is not null
                      && IsNonNullableValueType(node.Type);
            return base.VisitUnary(node);
        }

        protected override Expression VisitLambda<T>(Expression<T> node)
            => node;
    }

    /// <summary>
    /// Replaces the keys and aggregates in an expression over a group by <see cref="MongoGroupValueExpression"/>s, adding an accumulator for each aggregate.
    /// </summary>
    private sealed class GroupValueRewriter(
        GroupBindingScope scope, List<MongoGroupAccumulator> accumulators, Func<string> nextOutputField, bool readsValue,
        bool readsWholeElements = false) : ExpressionVisitor
    {
        // Changes on the way into what a null check guards.
        private GroupBindingScope _scope = scope;
        private bool _failed;
        private GroupElementList? _elements;
        // The reads that have to throw for a group, where the value of the result is read.
        private readonly HashSet<Expression> _throwingReads = new(ReferenceEqualityComparer.Instance);

        /// <summary><see langword="false"/> if something else reads the group, or an aggregate that has to throw for a group is only compared or sorted by.</summary>
        internal bool TryRewrite(Expression body, [NotNullWhen(true)] out Expression? result)
        {
            result = Visit(GroupNullableValueRewriter.Rewrite(body));
            if (!_failed && !result.ReferencesParameter(_scope.GroupingParameter) && !SwallowsNullFinder.Finds(result, _throwingReads))
            {
                _elements?.Complete(accumulators);
                return true;
            }

            result = null;
            return false;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (!TryResolveKeyAccess(node, _scope, out var path, out var source) || IsKeyConstruction(source, out _) || source is NewExpression { Arguments.Count: 0 })
                return base.VisitMember(node);

            // Only a comparison with null reads a whole object (VisitBinary).
            _failed |= HoldsKeyObject(path, _scope);
            return ReadKey(path, node.Type);
        }

        // The rows with a null key are still read when the key is, which throws for them.
        private MongoGroupValueExpression ReadKey(string path, Type type)
        {
            var read = ReadKeyPart(path, type, _scope, throwsOnNull: readsValue);
            var value = new MongoGroupValueExpression(read, type) { IsComputedUtcDate = IsComputedUtcDate(path, type, _scope) };
            if (read.ThrowsOnNull)
                _throwingReads.Add(value);

            return value;
        }

        // The user's own nullable cast reads the null, as it does in a member of the result.
        protected override Expression VisitUnary(UnaryExpression node)
        {
            var operand = Visit(node.Operand);
            if (node.NodeType == ExpressionType.Convert && Nullable.GetUnderlyingType(node.Type) == node.Operand.Type)
                _throwingReads.Remove(operand);

            return node.Update(operand);
        }

        protected override Expression VisitBinary(BinaryExpression node)
            => TryFoldKeyNullCheck(node, _scope) ?? TryReadKeyObjectNullCheck(node)
                ?? (node.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse
                    ? node.Update(Visit(node.Left), node.Conversion, VisitGuarded(node.Right, node.Left, node.NodeType == ExpressionType.AndAlso))
                    : base.VisitBinary(node));

        protected override Expression VisitConditional(ConditionalExpression node)
            => node.Update(Visit(node.Test), VisitGuarded(node.IfTrue, node.Test, true), VisitGuarded(node.IfFalse, node.Test, false));

        // Visits what is only evaluated if `test` is `value`.
        private Expression VisitGuarded(Expression node, Expression test, bool value)
        {
            var outer = _scope;
            _scope = outer.WithPresentObjects(test, value, outer.GroupingParameter);
            var result = Visit(node);
            _scope = outer;
            return result;
        }

        // `g.Key == null`, or an object inside the key.
        private BinaryExpression? TryReadKeyObjectNullCheck(BinaryExpression node)
        {
            if (!TryGetNullCheckOperand(node, out var operand)
                || !TryResolveKeyAccess(MongoExpressionTranslator.Unwrap(operand), _scope, out var path, out _)
                || TryGetKeyObject(path, _scope) is null)
                return null;

            // Whether there is a value doesn't depend on its type, and the translator knows no value of this one.
            return Expression.MakeBinary(
                node.NodeType, new MongoGroupValueExpression(new MongoElementRefExpression(path, typeof(string), nullSafe: true), typeof(string)),
                Expression.Constant(null, typeof(string)));
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (!node.ReferencesParameter(_scope.GroupingParameter))
                return node;

            if (CountsNullOfNullableAsValue(node, _scope))
            {
                _failed = true;
                return node;
            }

            if (TryBindQuantifier(node, out var quantifier))
                return quantifier;

            var outputField = nextOutputField();
            if (!TryBindAccumulator(node, outputField, _scope, out var accumulator, out var read)
                // A whole document can only be read as the entity that it is; for anything else it is an item of the elements.
                || accumulator.Operand is MongoElementRefExpression { Path: MongoElementRefExpression.WholeRootDocumentPath })
            {
                if (!TryBindSelectedValues(node, _scope, outputField, out accumulator, out var values))
                    return VisitElementOperator(node);

                accumulators.Add(accumulator);
                return new MongoGroupValueExpression(values, node.Type);
            }

            var value = new MongoGroupValueExpression(read, node.Type);
            if (MongoAggregationExpressionRenderer.ReadsNullAsDefault(node.Type, read))
            {
                // A comparison of its null would be false, and a sort would put it first, where reading it throws.
                _failed |= !readsValue;
                _throwingReads.Add(value);
            }

            accumulators.Add(accumulator);
            return value;
        }

        internal bool HasThrowingReads => _throwingReads.Count > 0;

        // An operator over the elements themselves, which MongoExpressionTranslator translates as one over an array of documents.
        private Expression VisitElementOperator(MethodCallExpression node)
        {
            if (node.Arguments.Count == 0 || !ReadsElements(node.Arguments[0]))
                return base.VisitMethodCall(node);

            var source = Visit(node.Arguments[0]);
            if (_elements is null)
                return node;

            if (IsElementwise(node.Method.Name))
            {
                var arguments = new[] { source }.Concat(node.Arguments.Skip(1).Select(VisitElementArgument)).ToArray();
                return node.Update(node.Object, arguments);
            }

            // A row of several documents can't be read back.
            _failed |= _elements.HoldsRows;
            _elements.ReadWhole();
            return node.Update(node.Object, new[] { source }.Concat(node.Arguments.Skip(1).Select(Visit)!).ToArray()!);
        }

        // In a lambda over the elements g.Key is what the key selector reads of the element.
        private Expression VisitElementArgument(Expression argument)
        {
            if (argument is not (LambdaExpression or UnaryExpression { NodeType: ExpressionType.Quote }))
                return Visit(argument);

            var lambda = argument.UnwrapLambdaFromQuote();

            var replaced = ReplaceKeyInElementLambda(lambda, _scope);
            _failed |= replaced.ReferencesParameter(_scope.GroupingParameter) || !_elements!.TryRead(ref replaced);
            return argument is UnaryExpression { NodeType: ExpressionType.Quote } ? Expression.Quote(replaced) : replaced;
        }

        // Whether `source` is the group, possibly filtered, sorted or paged.
        private bool ReadsElements(Expression source)
        {
            while (!IsGroupingSource(source, _scope.GroupingParameter))
            {
                if (MongoExpressionTranslator.Unwrap(source) is not MethodCallExpression { Method: { Name: var name, IsStatic: true }, Arguments: [var inner, ..] }
                    || name is not (nameof(Queryable.Where) or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy)
                        or nameof(Queryable.ThenByDescending) or nameof(Queryable.Skip) or nameof(Queryable.Take) or nameof(Queryable.Reverse)
                        or nameof(Queryable.AsQueryable)))
                    return false;

                source = inner;
            }

            return true;
        }

        // The operators that read nothing of the elements but what their lambda does.
        private static bool IsElementwise(string methodName)
            => methodName is nameof(Queryable.Where) or nameof(Queryable.Select) or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)
                or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending) or nameof(Queryable.Skip) or nameof(Queryable.Take)
                or nameof(Queryable.Reverse) or nameof(Queryable.AsQueryable) or nameof(Queryable.Count) or nameof(Queryable.LongCount)
                or nameof(Queryable.Any) or nameof(Queryable.All) or nameof(Queryable.Sum) or nameof(Queryable.Average) or nameof(Queryable.Min)
                or nameof(Queryable.Max);

        // A lambda over anything else: what the group's keys and aggregates stand for would be taken for members of its parameter.
        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            _failed |= node.ReferencesParameter(_scope.GroupingParameter);
            return node;
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (!ReferenceEquals(node, _scope.GroupingParameter))
                return node;

            if (_elements is null)
            {
                if (!GroupElementList.TryCreate(_scope, accumulators, nextOutputField, out _elements))
                {
                    _failed = true;
                    return node;
                }

                // Elements that are read back as entities need all that is stored, whatever the lambdas read.
                if (readsWholeElements)
                    _elements.ReadWhole();
            }

            return new MongoGroupValueExpression(_elements.Array, node.Type);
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

            if (!IsGroupingSource(source, _scope.GroupingParameter))
                return false;

            // A group has at least one element.
            if (predicate is null)
            {
                result = Expression.Constant(true);
                return true;
            }

            if (!TryTranslateAccumulatorCondition(predicate, _scope, out var condition))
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

    // A construction is read as a whole, so it can't throw for one of its values: `new { F = g.OrderBy(..).Select(x => x.Rank).First() }`.
    private static bool HoldsAValueThatReadsNullAsDefault(MongoExpressionTranslator translator, Expression body)
    {
        var finder = new StrictlyReadValueFinder(translator);
        finder.Visit(body);
        return finder.Found;
    }

    private sealed class StrictlyReadValueFinder(MongoExpressionTranslator translator) : ExpressionVisitor
    {
        internal bool Found { get; private set; }

        protected override Expression VisitNew(NewExpression node)
        {
            Check(node.Arguments);
            return base.VisitNew(node);
        }

        protected override MemberAssignment VisitMemberAssignment(MemberAssignment node)
        {
            Check([node.Expression]);
            return base.VisitMemberAssignment(node);
        }

        protected override Expression VisitExtension(Expression node)
            => node;

        private void Check(IEnumerable<Expression> values)
            => Found |= values.Any(
                value => value.Type.IsValueType
                         && translator.TryTranslateValue(value, out var translated)
                         && MongoAggregationExpressionRenderer.ReadsNullAsDefault(value.Type, translated));
    }

    // Whether the null of one of `reads` can be lost on its way to the value: compared, tested, replaced, or held by an object or array.
    private sealed class SwallowsNullFinder(HashSet<Expression> reads) : ExpressionVisitor
    {
        private int _swallowing;
        private bool _found;

        internal static bool Finds(Expression value, HashSet<Expression> reads)
        {
            if (reads.Count == 0)
                return false;

            var finder = new SwallowsNullFinder(reads);
            finder.Visit(value);
            return finder._found;
        }

        public override Expression? Visit(Expression? node)
        {
            if (node is MongoGroupValueExpression)
            {
                _found |= _swallowing > 0 && reads.Contains(node);
                return node;
            }

            var swallows = node is BinaryExpression
            {
                NodeType: not (ExpressionType.Add or ExpressionType.AddChecked or ExpressionType.Subtract or ExpressionType.SubtractChecked
                    or ExpressionType.Multiply or ExpressionType.MultiplyChecked or ExpressionType.Divide or ExpressionType.Modulo)
            } or TypeBinaryExpression or NewExpression or MemberInitExpression or NewArrayExpression or ListInitExpression;

            if (swallows)
                _swallowing++;

            var result = base.Visit(node);
            if (swallows)
                _swallowing--;

            return result;
        }

        // A branch is the value when it is chosen; the test is not.
        protected override Expression VisitConditional(ConditionalExpression node)
        {
            _swallowing++;
            Visit(node.Test);
            _swallowing--;
            Visit(node.IfTrue);
            Visit(node.IfFalse);
            return node;
        }
    }

    /// <summary>
    /// The elements of a group as an array of documents, for the operators that no accumulator can do (<c>g.OrderBy(..).Take(2)</c>). They hold only the
    /// elements of the stored document that the lambdas read. A row of a join or a <c>SelectMany</c> holds the joined documents that they read.
    /// </summary>
    private sealed class GroupElementList
    {
        private readonly Microsoft.EntityFrameworkCore.Metadata.IEntityType _entityType;
        private readonly MongoGroupElementTranslator _translator;
        private readonly MongoExpressionTranslator.JoinedScope[]? _rowScopes;
        private readonly SortedSet<string> _elementNames = new(StringComparer.Ordinal) { GroupIdFieldName };
        private readonly string _outputField;
        private readonly int _accumulatorIndex;
        private bool _readsWhole;

        private GroupElementList(
            Microsoft.EntityFrameworkCore.Metadata.IEntityType entityType, MongoGroupElementTranslator translator,
            MongoExpressionTranslator.JoinedScope[]? rowScopes, Type rowType, string outputField, int accumulatorIndex)
        {
            _entityType = entityType;
            _translator = translator;
            _rowScopes = rowScopes;
            _outputField = outputField;
            _accumulatorIndex = accumulatorIndex;
            Array = MongoArrayExpression.ForPath(
                outputField, isOuter: false,
                rowScopes is null ? MongoExpressionTranslator.ForDocument(entityType) : MongoExpressionTranslator.ForRow(rowType, rowScopes));
        }

        internal bool HoldsRows => _rowScopes is not null;

        internal MongoArrayExpression Array { get; }

        internal static bool TryCreate(
            GroupBindingScope scope, List<MongoGroupAccumulator> accumulators, Func<string> nextOutputField, [NotNullWhen(true)] out GroupElementList? list)
        {
            list = null;
            var rowScopes = scope.Translator.TryGetRowScopes();
            var rowType = scope.KeySelector.Parameters[0].Type;
            var entityType = rowScopes is null ? scope.Translator.ElementEntityType : rowScopes[0].EntityType;
            if (entityType is null || rowScopes is null && rowType != entityType.ClrType)
                return false;

            list = new GroupElementList(entityType, scope.Translator, rowScopes, rowType, nextOutputField(), accumulators.Count);
            accumulators.Add(
                new MongoGroupAccumulator(
                    list._outputField, "$push", new MongoElementRefExpression(MongoElementRefExpression.WholeRootDocumentPath, entityType.ClrType)));
            return true;
        }

        internal void ReadWhole()
            => _readsWhole = true;

        // Notes what the lambda reads. One over a joined row is changed to read the documents of the row by the parameters of their scopes. A document
        // that may be missing from the row is refused, since what is computed from it can't be told from what is computed from a null.
        internal bool TryRead(ref LambdaExpression lambda)
        {
            var element = lambda.Parameters[0];
            var body = lambda.Body;
            if (_rowScopes is not null && body.ReferencesParameter(element))
            {
                if (!_translator.TryRewriteRow(body, out var row, _rowScopes) || row.MayReadMissing)
                    return false;

                _elementNames.UnionWith(row.Read.Select(s => s.Path).OfType<string>().Select(path => path.Split('.')[0]));
                element = _rowScopes[0].Parameter;
                body = row.Body;
                lambda = Expression.Lambda(body, lambda.Parameters);
            }

            var finder = new ReadElementFinder(_entityType, element);
            finder.Visit(body);
            _elementNames.UnionWith(finder.ElementNames);
            _readsWhole |= finder.ReadsWhole;
            return true;
        }

        internal void Complete(List<MongoGroupAccumulator> accumulators)
        {
            if (_readsWhole)
                return;

            accumulators[_accumulatorIndex] = new MongoGroupAccumulator(
                _outputField, "$push",
                new MongoDocumentConstructionExpression(
                    Expression.Default(_entityType.ClrType),
                    _elementNames.Select(name => (name, (MongoExpression)new MongoElementRefExpression(name, typeof(object)))).ToList()));
        }

        // Which elements of the stored document a lambda reads.
        private sealed class ReadElementFinder(
            Microsoft.EntityFrameworkCore.Metadata.IEntityType entityType, ParameterExpression element) : ExpressionVisitor
        {
            internal HashSet<string> ElementNames { get; } = [];

            internal bool ReadsWhole { get; private set; }

            public override Expression? Visit(Expression? node)
            {
                if (node is null || ReadsWhole)
                    return node;

                if (node.TryGetMemberOrEFProperty(out var owner, out var name) && ReferenceEquals(owner.RemoveConvert(), element))
                {
                    if (FindElementName(name) is { Length: > 0 } elementName)
                        ElementNames.Add(elementName);
                    else
                        ReadsWhole = true;

                    return node;
                }

                if (ReferenceEquals(node, element)
                    || node.NodeType == ExpressionType.Extension && !NativeQueryParameter.TryGetQueryParameterName(node, out _))
                {
                    ReadsWhole = true;
                    return node;
                }

                return base.Visit(node);
            }

            private string? FindElementName(string memberName)
                => entityType.FindProperty(memberName) is { } property
                    ? property.IsPrimaryKey() ? GroupIdFieldName : property.GetElementName()
                    : entityType.FindNavigation(memberName) is { } navigation && navigation.IsEmbedded()
                        ? navigation.TargetEntityType.GetContainingElementName()
                        : entityType.FindComplexProperty(memberName)?.GetElementName();
        }
    }

    /// <summary>
    /// <c>g.Select(e => e.City)</c> and <c>g.Where(p).Select(..)</c>, as the array of the values.
    /// </summary>
    private static bool TryBindSelectedValues(
        MethodCallExpression node, GroupBindingScope scope, string outputField,
        [NotNullWhen(true)] out MongoGroupAccumulator? accumulator, [NotNullWhen(true)] out MongoArrayExpression? values)
    {
        accumulator = null;
        values = null;
        if (!IsSequenceMethod(node, nameof(Queryable.Select)) || node.Arguments[1].UnwrapLambdaFromQuote() is not { Parameters.Count: 1 } selector)
            return false;

        MongoExpression? condition = null;
        var source = node.Arguments[0];
        while (!IsGroupingSource(source, scope.GroupingParameter))
        {
            if (MongoExpressionTranslator.Unwrap(source) is not MethodCallExpression where
                || !IsSequenceMethod(where, nameof(Queryable.Where))
                || where.Arguments[1].UnwrapLambdaFromQuote() is not { Parameters.Count: 1 } predicate
                || !TryTranslateAccumulatorCondition(predicate, scope, out var translated))
                return false;

            condition = condition is null ? translated : new MongoBinaryExpression(MongoBinaryOperator.AndAlso, translated, condition);
            source = where.Arguments[0];
        }

        if (!TryTranslateElementValue(selector, scope, out var operand, out var element))
            return false;

        if (condition is not null)
        {
            operand = new MongoConditionalExpression(
                condition, operand, new MongoElementRefExpression(MongoElementRefExpression.RemoveSentinelPath, operand.Type));
        }

        accumulator = new MongoGroupAccumulator(outputField, "$push", operand);
        values = MongoArrayExpression.ForPath(outputField, isOuter: false, element);
        return true;
    }

    private static bool IsSequenceMethod(MethodCallExpression call, string name)
        => call.Method.Name == name
           && call.Arguments.Count == 2
           && (call.Method.DeclaringType == typeof(Queryable) || call.Method.DeclaringType == typeof(Enumerable));

    /// <summary>
    /// What a selector over the elements gives for each: a value with the serializer that reads it back, or a document of the members of an object.
    /// </summary>
    private static bool TryTranslateElementValue(
        LambdaExpression selector, GroupBindingScope scope,
        [NotNullWhen(true)] out MongoExpression? value, [NotNullWhen(true)] out MongoArrayElementInfo? element)
    {
        selector = ReplaceKeyInElementLambda(selector, scope);
        value = null;
        element = null;
        return !selector.Body.ReferencesParameter(scope.GroupingParameter) && TryTranslateElementValue(selector.Body, scope, out value, out element);
    }

    private static bool TryTranslateElementValue(
        Expression body, GroupBindingScope scope,
        [NotNullWhen(true)] out MongoExpression? value, [NotNullWhen(true)] out MongoArrayElementInfo? element, bool isMember = false)
    {
        value = null;
        element = null;

        if (body.TryGetProjectionMembers(out var members, allowPositionalConstructorArguments: true))
        {
            var memberValues = new List<(string, MongoExpression)>();
            foreach (var (name, member) in members)
            {
                if (!TryTranslateElementValue(member, scope, out var memberValue, out _, isMember: true))
                    return false;

                memberValues.Add((name, memberValue));
            }

            var construction = new MongoDocumentConstructionExpression(body, memberValues);
            value = construction;
            element = MongoExpressionTranslator.ForConstruction(construction);
            return true;
        }

        if (!scope.Translator.TryTranslateValue(body, out value))
        {
            // A converted property.
            if (!scope.Translator.TryTranslateField(body, out var stored))
                return false;

            value = stored;
        }

        // The elements are not there for the client to compare.
        if (MongoExpressionTranslator.ComparesUnlikeClient(value))
            return false;

        if (ValuePropertyOf(value, body.Type) is { } property)
        {
            // An array is equal to no other in LINQ, which Distinct doesn't know.
            if (property.ClrType != typeof(string) && property.ClrType != typeof(byte[]) && property.ClrType.TryGetEnumerableElementType() is not null)
                return false;

            element = MongoExpressionTranslator.ForProperty(property, body.Type);
        }
        else if (MongoExpressionTranslator.IsComputedElement(value, body.Type))
        {
            element = MongoExpressionTranslator.ForComputed(body.Type, value);
        }
        else
        {
            return false;
        }

        // As for a pushed list (TryBindPushAccumulator): a value that is null where C# has none.
        var isNonNullable = IsNonNullableValueType(body.Type);
        // The null of a nullable property in an object reaches the reader, which throws for it, also through arithmetic: `new { V = x.Score.Value + 1 }`. A single value can be
        // counted without being read.
        var hidesNull = isMember && IsArithmeticOverFields(value) ? scope.Translator.ReadsRowValueUnguarded(body) : scope.Translator.ReadsRowValueStrictly(body);
        if ((isNonNullable || ConditionFinder.Contains(body)) && scope.Translator.MayReadAnUnmatchedJoinSide(body)
            || isNonNullable && (scope.Translator.ReadsThroughOptionalObject(body) || hidesNull)
            || MongoAggregationExpressionRenderer.ReadsNullAsDefault(body.Type, value)
            || scope.Translator.MayMiscomputeAnUnmatchedJoinSide(body, value))
            return false;

        if (!isNonNullable)
            value = ReadNullSafe(value);

        return true;
    }

    /// <summary>
    /// Whether <paramref name="call"/> counts distinct values of which one can be a null that C# throws for, <c>g.Select(o => o.Score.Value).Distinct().Count()</c>.
    /// Nothing reads the value, so nothing would throw, and the null would count as one more (#577). Not if a filter leaves the null out.
    /// </summary>
    private static bool CountsNullOfNullableAsValue(MethodCallExpression call, GroupBindingScope scope)
    {
        IReadOnlyList<MongoExpression>? nonNull = null;
        return call.Arguments.Count == 1
               && IsSequence(call)
               && call.Method.Name is nameof(Queryable.Count) or nameof(Queryable.LongCount)
               && MongoExpressionTranslator.Unwrap(call.Arguments[0]) is MethodCallExpression
               {
                   Method.Name: nameof(Queryable.Distinct), Arguments: [var source]
               } distinct
               && IsSequence(distinct)
               && MongoExpressionTranslator.Unwrap(source) is MethodCallExpression select
               && IsSequenceMethod(select, nameof(Queryable.Select))
               && select.Arguments[1].UnwrapLambdaFromQuote() is { Parameters.Count: 1 } selector
               && CanBeNull(ReplaceKeyInElementLambda(selector, scope).Body, select.Arguments[0]);

        static bool IsSequence(MethodCallExpression node)
            => node.Method.DeclaringType == typeof(Queryable) || node.Method.DeclaringType == typeof(Enumerable);

        bool CanBeNull(Expression body, Expression elements)
        {
            if (body.TryGetProjectionMembers(out var members, allowPositionalConstructorArguments: true))
                return members.Any(member => CanBeNull(member.Item2, elements));

            if (body.ReferencesParameter(scope.GroupingParameter))
                return false;

            // A value of the rows of a Distinct doesn't show that it was made from a nullable.
            if (IsNonNullableValueType(body.Type) && scope.Translator.ReadsRowValueStrictly(body))
                return true;

            if (!scope.Translator.TryTranslateValue(body, out var value))
            {
                // A converted property.
                if (!scope.Translator.TryTranslateField(body, out var stored))
                    return false;

                value = stored;
            }

            return ReadsNullOfNullableAsValue(body, value)
                   && MongoAggregationExpressionRenderer.MayBeNullUnlessChecked(value, nonNull ??= FindPresentValues(elements, scope));
        }
    }

    // The values that the filters on the elements leave no null of: those ahead of the GroupBy, and `g.Where(o => o.Score != null)`.
    private static List<MongoExpression> FindPresentValues(Expression elements, GroupBindingScope scope)
    {
        var present = scope.ElementConditions.SelectMany(FindPresent).ToList();
        while (MongoExpressionTranslator.Unwrap(elements) is MethodCallExpression where && IsSequenceMethod(where, nameof(Queryable.Where)))
        {
            if (where.Arguments[1].UnwrapLambdaFromQuote() is { Parameters.Count: 1 } predicate
                && TryTranslateAccumulatorCondition(predicate, scope, out var condition))
                present.AddRange(FindPresent(condition));

            elements = where.Arguments[0];
        }

        return present;

        // A comparison is false for a null, except one with null.
        static IEnumerable<MongoExpression> FindPresent(MongoExpression condition)
            => condition switch
            {
                MongoBinaryExpression { Operator: MongoBinaryOperator.AndAlso } both => FindPresent(both.Left).Concat(FindPresent(both.Right)),
                MongoIndexHintExpression hint => FindPresent(hint.Test),
                MongoBinaryExpression
                    {
                        Operator: MongoBinaryOperator.GreaterThan or MongoBinaryOperator.GreaterThanOrEqual
                            or MongoBinaryOperator.LessThan or MongoBinaryOperator.LessThanOrEqual
                    } comparison => [comparison.Left, comparison.Right],
                MongoBinaryExpression { Operator: MongoBinaryOperator.Equal, Left: var left, Right: MongoConstantExpression { Value: not null } } => [left],
                _ => MongoAggregationExpressionRenderer.ProvenNonNullWhen(condition, true)
            };
    }

    private static bool IsArithmeticOverFields(MongoExpression value)
        => value is MongoFieldExpression or MongoConstantExpression or MongoParameterExpression
           || value is MongoBinaryExpression { IsArithmetic: true } arithmetic && IsArithmeticOverFields(arithmetic.Left) && IsArithmeticOverFields(arithmetic.Right);

    // $push skips a missing value, which C# has as null.
    private static MongoExpression ReadNullSafe(MongoExpression value)
        => value switch
        {
            MongoConstantExpression or MongoParameterExpression or MongoFieldExpression { NullSafe: true } => value,
            MongoFieldExpression field => new MongoFieldExpression(field.Property, field.ElementName, nullSafe: true),
            _ => new MongoCoalesceExpression(value, new MongoConstantExpression(null, forSerialization: null))
        };

    /// <summary><c>g.Select(e => e.City).First()</c>, which <c>$first</c> can do because a group has at least one element.</summary>
    private static bool TryBindFirstValueAccumulator(
        MethodCallExpression call, string outputField, GroupBindingScope scope,
        [NotNullWhen(true)] out MongoGroupAccumulator? accumulator, [NotNullWhen(true)] out MongoExpression? flattenRead)
    {
        accumulator = null;
        flattenRead = null;
        if (call.Arguments.Count != 1
            || (call.Method.DeclaringType != typeof(Queryable) && call.Method.DeclaringType != typeof(Enumerable))
            || call.Method.Name is not (nameof(Queryable.First) or nameof(Queryable.FirstOrDefault))
            || MongoExpressionTranslator.Unwrap(call.Arguments[0]) is not MethodCallExpression select
            || !IsSequenceMethod(select, nameof(Queryable.Select))
            || !IsGroupingSource(select.Arguments[0], scope.GroupingParameter)
            || select.Arguments[1].UnwrapLambdaFromQuote() is not { Parameters.Count: 1 } selector
            || !TryTranslateElementValue(selector, scope, out var value, out var element)
            || element.Construction is not null)
            return false;

        accumulator = new MongoGroupAccumulator(outputField, "$first", value);
        flattenRead = new MongoElementRefExpression(
            outputField, call.Type, valueProperty: element.Property, computedTime: MongoDatePartExpression.ComputedTimeOf(value)) { CharForm = MongoExpressionTranslator.CharFormOf(value) };
        return true;
    }

    /// <summary>
    /// A list of values or objects made of the group's elements, as a member of the result. With <paramref name="allowEntities"/> also a list of the
    /// elements themselves, which the shaper reads back as entities.
    /// </summary>
    private static bool TryBindGroupList(
        MongoQueryExpression mongoQ, Expression value, GroupBindingScope scope, List<MongoGroupAccumulator> accumulators,
        Func<string> nextOutputField, bool allowEntities, [NotNullWhen(true)] out MongoArrayExpression? result)
    {
        result = null;
        if (value.Type.TryGetEnumerableElementType() is not { } elementType
            || value.Type == typeof(string)
            || !value.Type.IsArray
            && !value.Type.IsAssignableFrom(typeof(List<>).MakeGenericType(elementType))
            && value.Type != typeof(IQueryable<>).MakeGenericType(elementType))
            return false;

        // Only rows as the collection holds them: after a set operation or an unwind they can repeat, or not be the document.
        var entityType = allowEntities && mongoQ.Select.SetOperations.Count == 0 && mongoQ.Select.UnwindSources.Count == 0
                         && scope.Translator.ElementEntityType is { } root && elementType == root.ClrType
            ? root
            : null;
        if (entityType is not null)
            value = SimplifyEntityList(value, scope.GroupingParameter);

        var added = new List<MongoGroupAccumulator>();
        if (!new GroupValueRewriter(scope, added, nextOutputField, readsValue: true, readsWholeElements: entityType is not null)
                .TryRewrite(value, out var body)
            || !CreateGroupValueTranslator(mongoQ).TryTranslateGroupList(body, entityType, out result)
            || MongoExpressionTranslator.ComparesUnlikeClient(result))
            return false;

        accumulators.AddRange(added);
        return true;
    }

    // Takes out of a list of the group's elements the operators that change nothing about it: the Select by which EF includes owned types, which the
    // entities are read with anyway, and a Distinct, the documents that are read from the collection being all different.
    private static Expression SimplifyEntityList(Expression source, ParameterExpression grouping)
    {
        if (source is not MethodCallExpression { Method.IsStatic: true, Arguments: [var inner, ..] } call)
            return source;

        var name = call.Method.Name;
        if (name is not (nameof(Enumerable.ToList) or nameof(Enumerable.ToArray)) && !IsElementOperator(name))
            return source;

        var simplified = SimplifyEntityList(inner, grouping);
        if ((name == nameof(Queryable.Distinct) && call.Arguments.Count == 1
             || name == nameof(Queryable.Select) && call.Arguments.Count == 2 && IncludesOwnedOnly(call.Arguments[1].UnwrapLambdaFromQuote()))
            && ReadsOnlyElements(simplified, grouping))
            return simplified;

        return ReferenceEquals(simplified, inner) || !call.Method.GetParameters()[0].ParameterType.IsAssignableFrom(simplified.Type)
            ? source
            : call.Update(null, new[] { simplified }.Concat(call.Arguments.Skip(1)));

        static bool IsElementOperator(string operatorName)
            => operatorName is nameof(Queryable.AsQueryable) or nameof(Queryable.Select) or nameof(Queryable.Distinct) or nameof(Queryable.Where)
                or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy)
                or nameof(Queryable.ThenByDescending) or nameof(Queryable.Skip) or nameof(Queryable.Take) or nameof(Queryable.Reverse);

        // Whether every operator down to the group gives elements of the group, each at most once.
        static bool ReadsOnlyElements(Expression node, ParameterExpression grouping)
        {
            while (!IsGroupingSource(node, grouping))
            {
                if (node is not MethodCallExpression { Method: { IsStatic: true, Name: var operatorName }, Arguments: [var next, ..] }
                    || !IsElementOperator(operatorName)
                    || operatorName == nameof(Queryable.Select))
                    return false;

                node = next;
            }

            return true;
        }
    }

    // Whether a selector is only an Include of each owned object of the entity. With addedByEfOnly these are the ones that EF adds itself, owned lists
    // among them: an Include that the user wrote, of a navigation with AutoInclude off, doesn't count.
    private static bool IncludesOwnedOnly(LambdaExpression selector, bool addedByEfOnly = false)
    {
        var body = selector.Body;
        while (body is IncludeExpression { Navigation: INavigation navigation } include && navigation.IsEmbedded()
               && (!addedByEfOnly || navigation.IsEagerLoaded) && !OtherReadFinder.Finds(include.NavigationExpression, addedByEfOnly))
            body = include.EntityExpression;

        return body != selector.Body && body == selector.Parameters[0];
    }

    // `g.Select(e => Include(e, owned)).First()`: the group's documents have the owned objects in them.
    private static Expression WithoutOwnedIncludes(Expression source)
        => source is MethodCallExpression { Method.Name: nameof(Queryable.Select), Arguments: [var inner, var selector] } call
           && (call.Method.DeclaringType == typeof(Queryable) || call.Method.DeclaringType == typeof(Enumerable))
           && selector.UnwrapLambdaFromQuote() is { Parameters.Count: 1 } include && IncludesOwnedOnly(include, addedByEfOnly: true)
            ? inner
            : source;

    // Whether an included owned navigation is filtered or sorted, or includes something of another collection.
    private sealed class OtherReadFinder(bool addedByEfOnly) : ExpressionVisitor
    {
        private bool _found;

        internal static bool Finds(Expression navigationExpression, bool addedByEfOnly)
        {
            var finder = new OtherReadFinder(addedByEfOnly);
            finder.Visit(navigationExpression);
            return finder._found;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // EF reads an owned collection as `EF.Property<List<Line>>(e, "Lines").AsQueryable()`, which is no operator.
            _found |= (node.Method.DeclaringType == typeof(Queryable) || node.Method.DeclaringType == typeof(Enumerable))
                      && !(addedByEfOnly && node.Method.Name == nameof(Queryable.AsQueryable));
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
                case IncludeExpression include:
                    _found |= include.Navigation is not INavigation navigation || !navigation.IsEmbedded() || addedByEfOnly && !navigation.IsEagerLoaded;
                    Visit(include.EntityExpression);
                    Visit(include.NavigationExpression);
                    break;
                case MaterializeCollectionNavigationExpression materialize:
                    Visit(materialize.Subquery);
                    break;
            }

            return node;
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

                        // Only the first of two sorts by the same value counts, and a $sort can't have a field twice.
                        var ordering = new MongoOrdering(key, ascending, MongoOrdering.CastMergesValues(keySelector.Body));
                        if (!orderings.Any(ordering.IsDecidedBy))
                            orderings.Add(ordering);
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
        var rewriter = new GroupValueRewriter(scope, added, nextOutputField, readsValue: true);
        if (!rewriter.TryRewrite(value, out var body)
            || !TryTranslateValue(CreateGroupValueTranslator(mongoQ), body, out var translated)
            || HoldsAValueThatReadsNullAsDefault(CreateGroupValueTranslator(mongoQ), body)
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

        // Only the value itself is read strictly: a string, say, would be built from the null.
        if (rewriter.HasThrowingReads && !throwsOnNull)
            return false;

        accumulators.AddRange(added);
        result = translated;
        return true;

        // An item of the elements may be a converted property.
        static bool TryTranslateValue(MongoExpressionTranslator translator, Expression body, [NotNullWhen(true)] out MongoExpression? translated)
        {
            if (translator.TryTranslateValue(body, out translated))
                return true;

            translated = translator.TryTranslateStoredArrayItem(body, out var item) ? item : null;
            return translated is not null;
        }
    }
}
