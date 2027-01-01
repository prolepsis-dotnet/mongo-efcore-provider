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
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Replaces the key of an owned entity, which its document doesn't store. For an owned reference it is the key of the owner:
/// <c>o.Address.OrderId</c> becomes <c>o.Id</c>. For an element of an owned collection it is that and the element's position, so a query for
/// one element, <c>orders.SelectMany(o => o.Lines).Where(l => l.OrderId == 1 &amp;&amp; l.Id == 2)</c>, reads the second element of the array.
/// The collection can also be below an owned reference, <c>o.Shipping.Lines</c>, or inside an element, and the key of an entity below an element
/// is a copy of the element's, so <c>l.Product.LineId</c> is a position too.
/// </summary>
/// <remarks>
/// EF Core reads an owned entity by that key in <c>Reload</c> and <c>GetDatabaseValues</c>. An owned entity that isn't there has no key, so
/// a comparison also tests that it is there. Otherwise an owner without an address would match, and EF Core would take the address for
/// one whose values are all null. A key compared with a parameter that is null throws when the query runs. Runs after navigation expansion, which
/// has moved everything onto the root entity. What is not rewritten here, such as an element without its position, is still refused
/// (<c>UnstoredOwnedKeyRefusal</c>).
/// </remarks>
internal sealed class OwnedKeyRewritingVisitor : ExpressionVisitor
{
    // The entity type of each lambda parameter that is a row of the query's own collection.
    private readonly Dictionary<ParameterExpression, IEntityType> _rows = [];

    // The owned references that a filter of the source has found to be there, by the lambda parameter that is its row.
    private readonly Dictionary<ParameterExpression, HashSet<string>> _present = [];

    private readonly QueryCompilationContext _queryCompilationContext;
    private int _parameters;

    private OwnedKeyRewritingVisitor(QueryCompilationContext queryCompilationContext)
        => _queryCompilationContext = queryCompilationContext;

    public static Expression Rewrite(Expression query, QueryCompilationContext queryCompilationContext)
        => new OwnedKeyRewritingVisitor(queryCompilationContext).Visit(query);

    /// <inheritdoc />
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (TryRewriteElementQuery(node) is { } elementQuery)
            return VisitMethodCall(elementQuery);

        if (node.Method.DeclaringType == typeof(Queryable) && node.Arguments.Count > 1)
        {
            var arguments = new Expression[node.Arguments.Count];
            for (var i = 0; i < arguments.Length; i++)
            {
                // The rows of the inner key selector of a join are those of its second source.
                var source = i == 3 && node.Arguments.Count >= 5 ? 1 : 0;
                if (node.Arguments[i] is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression { Parameters: [var row, ..] } }
                    && FindRowType(node.Arguments[source]) is { } rowType
                    && row.Type.IsAssignableFrom(rowType.ClrType))
                {
                    _rows[row] = rowType;
                    _present[row] = FindPresentReferences(arguments[source]);
                }

                arguments[i] = Visit(node.Arguments[i]);
            }

            return node.Update(null, arguments);
        }

        return TryRewriteComparison(node, negate: false) ?? TryRewriteKey(node) ?? base.VisitMethodCall(node);
    }

    /// <inheritdoc />
    protected override Expression VisitMember(MemberExpression node)
        => TryRewriteKey(node) ?? base.VisitMember(node);

    /// <inheritdoc />
    protected override Expression VisitBinary(BinaryExpression node)
        => TryRewriteComparison(node, negate: false) ?? base.VisitBinary(node);

    /// <inheritdoc />
    protected override Expression VisitUnary(UnaryExpression node)
        => (node.NodeType == ExpressionType.Not ? TryRewriteComparison(node.Operand, negate: true) : null) ?? base.VisitUnary(node);

    // `o.Address.OrderId == 1` becomes `o.Id == 1 && o.Address != null`, which can use the index on the key. The opposite is written out,
    // because the translator can't negate that.
    private Expression? TryRewriteComparison(Expression node, bool negate)
    {
        Expression? owned = null;
        if (TryMatchKeyComparison(node, FindKey) is not { } comparison)
            return null;

        var missing = Expression.Equal(owned!, Expression.Constant(null, owned!.Type));
        var equal = comparison.IsEqual != negate;

        // A key is never null, so only an owned entity that isn't there has a null one.
        if (comparison.Value is null)
            return equal ? missing : IsThere(owned);

        var value = Visit(comparison.Value);
        var valueIsNull = CanBeNull(value) ? Expression.Equal(value, Expression.Constant(null, value.Type)) : null;
        if (equal)
        {
            var same = Expression.AndAlso(AreEqual(comparison.Key, value), IsThere(owned));
            return valueIsNull is null ? same : Expression.OrElse(same, Expression.AndAlso(missing, valueIsNull));
        }

        var different = Expression.Not(AreEqual(comparison.Key, value));
        return valueIsNull is null
            ? Expression.OrElse(different, missing)
            : Expression.OrElse(
                Expression.AndAlso(different, IsThere(owned)),
                Expression.AndAlso(missing, Expression.NotEqual(value, Expression.Constant(null, value.Type))));

        Expression? FindKey(Expression side)
            => TryFindOwnerKey(side, out var key, out owned) ? key : null;
    }

    /// <summary>A comparison of a stored key with a value, which is <see langword="null"/> for the constant null.</summary>
    private sealed record KeyComparison(Expression Key, Expression? Value, bool IsEqual);

    /// <summary>
    /// Matches <c>==</c>, <c>!=</c> and <c>Equals</c> when <paramref name="findKey"/> has the stored key for one side. EF Core compares a key of
    /// a type such as <see cref="Guid"/> as <c>object.Equals(EF.Property&lt;object&gt;(e, "Id"), value)</c>; here that gets the key's own type.
    /// </summary>
    private KeyComparison? TryMatchKeyComparison(Expression node, Func<Expression, Expression?> findKey)
    {
        var isEqual = node is not BinaryExpression { NodeType: ExpressionType.NotEqual };
        var comparison = node is BinaryExpression { NodeType: ExpressionType.NotEqual } notEqual
            ? Expression.MakeBinary(ExpressionType.Equal, notEqual.Left, notEqual.Right)
            : node;
        if (comparison is UnaryExpression || !NativeCorrelationMatcher.TryExtractEqualitySides(comparison, out var side, out var value))
            return null;

        if (findKey(side.RemoveConvert()) is not { } key)
        {
            (side, value) = (value, side);
            if (findKey(side.RemoveConvert()) is not { } otherKey)
                return null;

            key = otherKey;
        }

        if (value.RemoveConvert() is ConstantExpression { Value: null })
            return new KeyComparison(key, null, isEqual);

        value = value.RemoveObjectConvert();
        if ((value.Type == typeof(object) || value.Type.UnwrapNullableType() == key.Type)
            && NativeQueryParameter.TryGetQueryParameterName(value, out _))
        {
            return new KeyComparison(key, value.Type.IsNullableType() ? RegisterKeyParameter(value, key.Type) : value, isEqual);
        }

        // `(long)o.Address.OrderId == 1L` keeps its conversion.
        var read = side.RemoveConvert();
        key = ReplacingExpressionVisitor.Replace(read, key.ConvertIfRequired(read.Type), side).RemoveObjectConvert();
        return new KeyComparison(key, value, isEqual);
    }

    private static Expression AreEqual(Expression key, Expression value)
    {
        if (key.Type != value.Type && key.Type.UnwrapNullableType() == value.Type.UnwrapNullableType())
        {
            key = key.ConvertIfRequired(key.Type.MakeNullable());
            value = value.ConvertIfRequired(key.Type);
        }

        var type = key.Type.UnwrapNullableType();
        return key.Type == value.Type && (!type.IsValueType || type.IsPrimitive || type.IsEnum || type.GetMethod("op_Equality", [type, type]) is not null)
            ? Expression.Equal(key, value)
            : Expression.Call(
                typeof(object).GetMethod(nameof(object.Equals), [typeof(object), typeof(object)])!,
                key.ConvertIfRequired(typeof(object)), value.ConvertIfRequired(typeof(object)));
    }

    // A registered parameter is never null.
    private static bool CanBeNull(Expression value)
        => value.Type.IsNullableType()
           && value.RemoveConvert() is not (ConstantExpression or NewExpression or MemberInitExpression)
           && !NativeQueryParameter.TryGetQueryParameterName(value, out _);

    // Comparing with null would need a second condition, `o.Address == null`, on which the server can't use the index on the key.
    private Expression RegisterKeyParameter(Expression parameter, Type keyType)
    {
        var error = Expression.New(
            typeof(InvalidOperationException).GetConstructor([typeof(string)])!,
            Expression.Constant(
                "The key of an owned entity was compared with a parameter that is null. An owned entity always has a key, so compare the owned "
                + "entity itself with null to find out whether it is there."));

        return RegisterParameter(
            "key", Expression.Convert(Expression.Coalesce(parameter, Expression.Throw(error, parameter.Type)), keyType));
    }

    private Expression? TryRewriteKey(Expression node)
    {
        if (!TryFindOwnerKey(node, out var ownerKey, out var owned))
            return null;

        if (TryGetPath(owned, out var row, out var names) && _present.TryGetValue(row, out var present) && present.Contains(string.Join(".", names)))
            return ownerKey.ConvertIfRequired(node.Type);

        return KeyOrNull(ownerKey, IsThere(owned), node.Type);
    }

    private static Expression KeyOrNull(Expression ownerKey, Expression isThere, Type type)
    {
        var nullableType = type.IsValueType ? type.MakeNullable() : type;
        var key = Expression.Condition(
            isThere, ownerKey.ConvertIfRequired(nullableType), Expression.Constant(null, nullableType));

        return key.ConvertIfRequired(type);
    }

    private static BinaryExpression IsThere(Expression owned)
        => Expression.NotEqual(owned, Expression.Constant(null, owned.Type));

    /// <summary>
    /// Whether <paramref name="node"/> reads the key of an owned reference (<paramref name="owned"/>) of a row, and the owner's stored key.
    /// </summary>
    private bool TryFindOwnerKey(
        Expression node, [NotNullWhen(true)] out Expression? ownerKey, [NotNullWhen(true)] out Expression? owned)
    {
        ownerKey = null;
        owned = null;
        if (FindStoredKey(node) is not { } storedKey || !node.TryGetMemberOrEFProperty(out var receiver, out _))
            return false;

        owned = receiver.RemoveConvert();
        if (!TryGetPath(owned, out var row, out _))
            return false;

        ownerKey = ReadKey(row, storedKey);
        return true;
    }

    // The owner's stored key that the key read by the node is a copy of.
    private IProperty? FindStoredKey(Expression node)
        => node.TryGetMemberOrEFProperty(out var receiver, out var keyName)
           && TryGetPath(receiver, out var row, out var names)
           && _rows.TryGetValue(row, out var rowType)
           && FindOwnedType(rowType, names) is { } ownedType
           && ownedType.FindProperty(keyName) is { } key
           && FindStoredKey(key) is { } storedKey
           && CanReadAs(storedKey, node.Type)
            ? storedKey
            : null;

    private static IProperty? FindStoredKey(IProperty key)
    {
        if (!key.IsOwnedTypeKey() || key.GetElementName().Length > 0)
            return null;

        while (key.IsOwnedTypeKey())
        {
            if (key.FindFirstPrincipal() is not { } principal || principal == key)
                return null;

            key = principal;
        }

        return key;
    }

    private static bool CanReadAs(IProperty key, Type type)
        => type == typeof(object) || type.UnwrapNullableType() == key.ClrType;

    private static MethodCallExpression ReadKey(ParameterExpression row, IProperty key)
        => Expression.Call(typeof(EF), nameof(EF.Property), [key.ClrType], row, Expression.Constant(key.Name));

    // The members read from a lambda parameter, from the root down.
    private static bool TryGetPath(Expression expression, [NotNullWhen(true)] out ParameterExpression? row, out List<string> names)
    {
        names = [];
        expression = expression.RemoveConvert();
        while (expression.TryGetMemberOrEFProperty(out var receiver, out var name))
        {
            names.Insert(0, name);
            expression = receiver.RemoveConvert();
        }

        row = expression as ParameterExpression;
        return row is not null && names.Count > 0;
    }

    private static IEntityType? FindOwnedType(IEntityType entityType, IEnumerable<string> references)
    {
        foreach (var reference in references)
        {
            if (entityType.FindNavigation(reference) is not { IsCollection: false } navigation || !navigation.IsEmbedded())
                return null;

            entityType = navigation.TargetEntityType;
        }

        return entityType;
    }

    // The owned references that every row of the source has, because a filter tested them.
    private static HashSet<string> FindPresentReferences(Expression source)
    {
        var present = new HashSet<string>();
        while (source is MethodCallExpression { Arguments: [var inner, ..] } call
               && call.Method.DeclaringType == typeof(Queryable)
               && call.Method.Name is nameof(Queryable.Where) or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)
                   or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending) or nameof(Queryable.Skip) or nameof(Queryable.Take))
        {
            if (call.Method.Name == nameof(Queryable.Where))
            {
                var predicate = call.Arguments[1].UnwrapLambdaFromQuote();
                foreach (var conjunct in predicate.Body.FlattenAndAlso())
                {
                    if (conjunct is BinaryExpression { NodeType: ExpressionType.NotEqual, Right: ConstantExpression { Value: null } } test
                        && TryGetPath(test.Left, out var row, out var names)
                        && row == predicate.Parameters[0])
                    {
                        present.Add(string.Join(".", names));
                    }
                }
            }

            source = inner;
        }

        return present;
    }

    /// <summary>
    /// Rewrites <c>owners.SelectMany(o => o.Lines, ..).Where(ti => [key of ti.Inner]).Select(ti => [values of ti.Inner])</c> to
    /// <c>owners.Where(o => o.Id == .. &amp;&amp; o.Lines.Count() >= position).Select(o => [values of o.Lines.ElementAt(position - 1)])</c>.
    /// What is read can also be below the element, <c>ti.Inner.Product</c>, and there can be a list in a list, each with its position.
    /// </summary>
    private MethodCallExpression? TryRewriteElementQuery(MethodCallExpression node)
    {
        if (!IsQueryable(node, nameof(Queryable.Select))
            || node.Arguments[0] is not MethodCallExpression where || !IsQueryable(where, nameof(Queryable.Where))
            || UnwoundLists.Find(where.Arguments[0]) is not { } lists)
        {
            return null;
        }

        // Every list has one position, or there would be more than one row.
        var predicate = where.Arguments[1].UnwrapLambdaFromQuote();
        var positions = new Expression?[lists.Count];
        var conditions = new List<Expression>();
        var positioned = new List<Expression>();
        foreach (var conjunct in predicate.Body.FlattenAndAlso())
        {
            if (FindPosition(conjunct, predicate.Parameters[0], lists) is not { } found)
            {
                conditions.Add(conjunct);
                continue;
            }

            if (positions[found.List] is not null)
                return null;

            positions[found.List] = found.Value;
            positioned.Add(found.Owned);
        }

        if (positions.Contains(null))
            return null;

        var elements = new Expression[lists.Count];
        var onlyElements = new Expression[lists.Count];
        var exist = new List<Expression>();
        for (var i = 0; i < lists.Count; i++)
        {
            var exists = RegisterParameter("position", Expression.GreaterThan(positions[i]!, Expression.Constant(0)));
            var index = RegisterParameter("position", Expression.Subtract(positions[i]!, Expression.Constant(1)));
            var array = lists.ReadArray(i, elements);
            var elementType = lists.GetElementType(i).ClrType;
            elements[i] = Expression.Call(typeof(Enumerable), nameof(Enumerable.ElementAt), [elementType], array, index);
            onlyElements[i] = Expression.Call(
                typeof(Enumerable), nameof(Enumerable.Take), [elementType],
                Expression.Call(typeof(Enumerable), nameof(Enumerable.Skip), [elementType], array, index), Expression.Constant(1));
            exist.Add(exists);
            exist.Add(Expression.GreaterThan(Expression.Call(typeof(Enumerable), nameof(Enumerable.Count), [elementType], array), index));
        }

        var elementReader = new ElementReader(this, lists, elements, onlyElements, positions!);
        var condition = elementReader.ReadConditions(conditions, positioned, exist, predicate.Parameters[0]);
        var selector = node.Arguments[1].UnwrapLambdaFromQuote();
        var body = elementReader.Read(selector.Body, selector.Parameters[0]);
        if (elementReader.Failed)
            return null;

        return Expression.Call(
            QueryableMethods.Select.MakeGenericMethod(lists.Owner.Type, body.Type),
            Expression.Call(
                QueryableMethods.Where.MakeGenericMethod(lists.Owner.Type),
                lists.Source,
                Expression.Quote(Expression.Lambda(condition, lists.Owner))),
            Expression.Quote(Expression.Lambda(body, lists.Owner)));
    }

    private static bool IsQueryable(MethodCallExpression call, string name)
        => call.Method.DeclaringType == typeof(Queryable) && call.Method.Name == name;

    // The value that a condition compares the position in one of the lists with, and the entity whose key that position is part of.
    private static (int List, Expression Value, Expression Owned)? FindPosition(Expression condition, ParameterExpression row, UnwoundLists lists)
    {
        if (condition is not BinaryExpression { NodeType: ExpressionType.Equal } equal)
            return null;

        return Find(equal.Left, equal.Right) ?? Find(equal.Right, equal.Left);

        (int, Expression, Expression)? Find(Expression side, Expression value)
            => side.Type == typeof(int)
               && (value is ConstantExpression || NativeQueryParameter.TryGetQueryParameterName(value, out _))
               && lists.FindKey(side, row, lists.Count) is { List: { } list } key
                ? (list, value, key.Owned)
                : null;
    }

    private Expression RegisterParameter(string kind, Expression value)
        => _queryCompilationContext.RegisterRuntimeParameter(
            NativeQueryParameter.CreateSyntheticName(kind, _parameters++),
            Expression.Lambda(
                NativeQueryParameter.ReplaceQueryParameters(value, QueryCompilationContext.QueryContextParameter),
                QueryCompilationContext.QueryContextParameter));

    /// <summary>
    /// The owned lists that a chain of <c>SelectMany</c> calls over the root collection unwinds, in the order of the calls.
    /// </summary>
    private sealed class UnwoundLists
    {
        // Stands for the owner where the index of a list is expected.
        private const int OwnerIndex = -1;

        private readonly IEntityType _ownerType;
        private readonly List<UnwoundList> _lists = [];

        private UnwoundLists(Expression source, IEntityType ownerType, ParameterExpression owner)
        {
            Source = source;
            _ownerType = ownerType;
            Owner = owner;
        }

        /// <summary>The query for the owners.</summary>
        public Expression Source { get; }

        public ParameterExpression Owner { get; }

        public int Count => _lists.Count;

        public IEntityType GetElementType(int list) => _lists[list].ElementType;

        public static UnwoundLists? Find(Expression source)
        {
            var selectors = new List<LambdaExpression>();
            while (source is MethodCallExpression { Arguments.Count: 3 } selectMany && IsQueryable(selectMany, nameof(Queryable.SelectMany)))
            {
                selectors.Insert(0, selectMany.Arguments[1].UnwrapLambdaFromQuote());
                source = selectMany.Arguments[0];
            }

            if (selectors.Count == 0 || FindRowType(source) is not { } ownerType)
                return null;

            var lists = new UnwoundLists(source, ownerType, selectors[0].Parameters[0]);
            foreach (var selector in selectors)
            {
                var array = selector.Body;
                while (array is MethodCallExpression { Method.Name: nameof(Queryable.AsQueryable), Arguments: [var inner] })
                    array = inner;

                // o.Lines, o.Shipping.Lines, or ti.Inner.Parts
                if (lists.Locate(array, selector.Parameters[0], lists.Count) is not { Names.Count: > 0 } place
                    || FindOwnedType(lists.GetTypeAt(place.List), place.Names.SkipLast(1))?.FindNavigation(place.Names[^1])
                        is not { IsCollection: true } navigation
                    || !navigation.IsEmbedded())
                {
                    return null;
                }

                lists._lists.Add(new UnwoundList(navigation.TargetEntityType, array, place));
            }

            return lists;
        }

        /// <summary>The list as it is read from the owner, given the elements of the lists before it.</summary>
        public Expression ReadArray(int list, Expression[] elements)
            => ReadFromOwner(_lists[list].Array, _lists[list].Place, elements);

        public Expression ReadFromOwner(Expression expression, Place place, Expression[] elements)
            => ReplacingExpressionVisitor.Replace(place.Start, place.List == OwnerIndex ? Owner : elements[place.List], expression);

        /// <summary>
        /// Which part of the row <paramref name="expression"/> reads, and the members read from it. The row of a lambda after
        /// <paramref name="unwound"/> calls of <c>SelectMany</c> has the element of the last one as <c>Inner</c> and the row before it as <c>Outer</c>.
        /// </summary>
        public Place? Locate(Expression expression, ParameterExpression row, int unwound)
        {
            var names = new List<string>();
            expression = expression.RemoveConvert();
            while (expression != row && !IsTransparentIdentifierAccess(expression))
            {
                if (!expression.TryGetMemberOrEFProperty(out var receiver, out var name))
                    return null;

                names.Insert(0, name);
                expression = receiver.RemoveConvert();
            }

            var hops = new Stack<string>();
            var current = expression;
            while (current is MemberExpression { Expression: { } instance } member && IsTransparentIdentifierAccess(member))
            {
                hops.Push(member.Member.Name);
                current = instance;
            }

            if (current != row)
                return null;

            while (hops.TryPop(out var hop))
            {
                unwound--;
                if (hop == "Inner")
                    return hops.Count == 0 && unwound >= 0 ? new Place(unwound, names, expression) : null;
            }

            return unwound == 0 ? new Place(OwnerIndex, names, expression) : null;
        }

        /// <summary>
        /// What the unstored key read by <paramref name="node"/> is: the position in one of the lists, or the stored key of the owner.
        /// </summary>
        public Key? FindKey(Expression node, ParameterExpression row, int unwound)
        {
            // An owned entity of the owner itself has no position. OwnedKeyRewritingVisitor replaces its key after this.
            if (!node.TryGetMemberOrEFProperty(out var receiver, out var name)
                || Locate(receiver, row, unwound) is not { List: not OwnerIndex } place
                || FindOwnedType(GetTypeAt(place.List), place.Names)?.FindProperty(name) is not { } key)
            {
                return null;
            }

            // The key of an owned entity is a copy of the key of the entity above it, and for an element also has its position.
            while (key.IsOwnedTypeKey() && key.GetElementName().Length == 0)
            {
                if (key.IsOwnedTypeOrdinalKey())
                {
                    var list = place.List;
                    while (list != OwnerIndex && _lists[list].ElementType != key.DeclaringType)
                        list = _lists[list].Place.List;

                    return list == OwnerIndex ? null : new Key(list, null, receiver.RemoveConvert(), place);
                }

                if (key.FindFirstPrincipal() is not { } principal || principal == key)
                    return null;

                key = principal;
                if (key.DeclaringType is IEntityType declaringType && declaringType.IsDocumentRoot())
                    return CanReadAs(key, node.Type) ? new Key(null, key, receiver.RemoveConvert(), place) : null;
            }

            return null;
        }

        private IEntityType GetTypeAt(int list)
            => list == OwnerIndex ? _ownerType : _lists[list].ElementType;

        private static bool IsTransparentIdentifierAccess(Expression expression)
            => expression is MemberExpression member && member.IsTransparentIdentifierOuterOrInnerAccess();

        private sealed record UnwoundList(IEntityType ElementType, Expression Array, Place Place);
    }

    /// <summary>
    /// A part of a row: <paramref name="Start"/> is the element of a list, or the owner, and <paramref name="Names"/> are the members read from it.
    /// </summary>
    private sealed record Place(int List, List<string> Names, Expression Start);

    /// <summary>
    /// The unstored key of <paramref name="Owned"/>: the position in <paramref name="List"/>, or <paramref name="OwnerKey"/>.
    /// </summary>
    private sealed record Key(int? List, IProperty? OwnerKey, Expression Owned, Place Place);

    /// <summary>
    /// Replaces what is read from the elements of the unwound lists with a read from the arrays of the owner.
    /// </summary>
    private sealed class ElementReader(
        OwnedKeyRewritingVisitor visitor, UnwoundLists lists, Expression[] elements, Expression[] onlyElements, Expression[] positions)
        : ExpressionVisitor
    {
        // The owned references below an element that the conditions have found to be there. The element itself is there, so it has a key.
        private readonly Dictionary<string, Expression> _present = [];
        private ParameterExpression _row = null!;

        /// <summary>Whether something is read that can't be replaced.</summary>
        public bool Failed { get; private set; }

        /// <summary>
        /// The conditions of the query, that the elements exist, and that the references whose key was compared are there.
        /// </summary>
        public Expression ReadConditions(
            IEnumerable<Expression> conditions, IEnumerable<Expression> positioned, IEnumerable<Expression> exist, ParameterExpression row)
        {
            _row = row;
            var read = conditions.Select(ReadCondition).ToList();
            foreach (var owned in positioned)
                AddPresent(owned);

            return read.Concat(exist).Concat(_present.Values).Aggregate(Expression.AndAlso);
        }

        public Expression Read(Expression expression, ParameterExpression row)
        {
            _row = row;
            return Visit(expression);
        }

        private Expression ReadCondition(Expression condition)
        {
            Key? key = null;
            if (visitor.TryMatchKeyComparison(condition, side => ReadKey(side, out key)) is not { IsEqual: true, Value: { } value } comparison
                || MayHaveNoValue(value))
            {
                return Visit(condition);
            }

            AddPresent(key!.Owned);
            return AreEqual(comparison.Key, Visit(value));
        }

        private void AddPresent(Expression owned)
        {
            var place = lists.Locate(owned, _row, lists.Count)!;
            if (place.Names.Count > 0)
                _present.TryAdd(GetPath(place), IsThere(owned, place));
        }

        // The translator can't compare o.Lines.ElementAt(index).Product with null, so: o.Lines.Skip(index).Take(1).Any(e => e.Product != null)
        private MethodCallExpression IsThere(Expression owned, Place place)
        {
            var element = Expression.Parameter(lists.GetElementType(place.List).ClrType, "e");
            return Expression.Call(
                typeof(Enumerable), nameof(Enumerable.Any), [element.Type], onlyElements[place.List],
                Expression.Lambda(
                    OwnedKeyRewritingVisitor.IsThere(ReplacingExpressionVisitor.Replace(place.Start, element, owned)), element));
        }

        private bool IsAlwaysThere(Place place)
            => place.Names.Count == 0 || _present.ContainsKey(GetPath(place));

        private static string GetPath(Place place)
            => place.List + "." + string.Join(".", place.Names);

        [return: NotNullIfNotNull(nameof(node))]
        public override Expression? Visit(Expression? node)
        {
            if (node is null)
                return node;

            Key? key = null;
            if (visitor.TryMatchKeyComparison(node, side => ReadKey(side, out key)) is { } comparison)
            {
                var there = IsAlwaysThere(key!.Place) ? null : IsThere(key.Owned, key.Place);
                if (comparison.Value is null)
                    return there is null ? Expression.Constant(!comparison.IsEqual) : comparison.IsEqual ? Expression.Not(there) : there;

                // A missing entity has no key, which would equal a value that is null.
                Failed |= there is not null && MayHaveNoValue(comparison.Value);
                var equal = AreEqual(comparison.Key, Visit(comparison.Value));
                if (there is not null)
                    equal = Expression.AndAlso(equal, there);

                return comparison.IsEqual ? equal : Expression.Not(equal);
            }

            if (ReadKey(node, out key) is { } read)
            {
                return IsAlwaysThere(key!.Place)
                    ? read.ConvertIfRequired(node.Type)
                    : KeyOrNull(read, IsThere(key.Owned, key.Place), node.Type);
            }

            // A member of a key, l.Product.LineId.HasValue, is read from what replaces the key.
            if (!node.TryGetMemberOrEFProperty(out var receiver, out _)
                || ReadsUnstoredKeyInside(receiver)
                || lists.Locate(node, _row, lists.Count) is not { } place)
            {
                return base.Visit(node);
            }

            // o.Lines.ElementAt(index).Product.Name; an element as a whole can't be read.
            Failed |= place is { List: >= 0, Names.Count: 0 } || ReadsUnstoredKey(node);
            return lists.ReadFromOwner(node, place, elements);
        }

        // The key of another entity that may be missing is null too.
        private bool MayHaveNoValue(Expression value)
            => CanBeNull(value) || lists.FindKey(value.RemoveConvert(), _row, lists.Count) is { Place.Names.Count: > 0 };

        private bool ReadsUnstoredKeyInside(Expression? node)
        {
            while (node is not null)
            {
                node = node.RemoveConvert();
                if (ReadsUnstoredKey(node))
                    return true;

                node = node.TryGetMemberOrEFProperty(out var receiver, out _) ? receiver : null;
            }

            return false;
        }

        // Whether the key of an element, or of an entity below it, is read.
        private bool ReadsUnstoredKey(Expression node)
            => node.TryGetMemberOrEFProperty(out var receiver, out var name)
               && lists.Locate(receiver, _row, lists.Count) is { List: >= 0 } place
               && FindOwnedType(lists.GetElementType(place.List), place.Names)?.FindProperty(name) is { } property
               && property.IsOwnedTypeKey()
               && property.GetElementName().Length == 0;

        private Expression? ReadKey(Expression node, out Key? key)
        {
            key = lists.FindKey(node, _row, lists.Count);
            return key switch
            {
                { List: { } list } => positions[list],
                { OwnerKey: { } ownerKey } => OwnedKeyRewritingVisitor.ReadKey(lists.Owner, ownerKey),
                _ => null
            };
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            // The row as a whole.
            Failed |= node == _row;
            return node;
        }
    }

    // The type of the rows of a source that is the collection itself, or a derived type of it, filtered, sorted or paged.
    private static IEntityType? FindRowType(Expression source)
    {
        if (source is EntityQueryRootExpression root)
            return root.EntityType;

        if (source is not MethodCallExpression { Arguments: [var inner, ..] } call
            || call.Method.DeclaringType != typeof(Queryable)
            || FindRowType(inner) is not { } innerType)
        {
            return null;
        }

        if (call.Method.Name == nameof(Queryable.OfType))
            return innerType.GetDerivedTypesInclusive().FirstOrDefault(t => t.ClrType == call.Method.GetGenericArguments()[0]);

        return call.Type.TryGetItemType() == inner.Type.TryGetItemType() ? innerType : null;
    }
}
