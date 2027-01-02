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
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Compares entities by their keys while the rows of a query are read, for <see cref="ClientObjectComparisonRewriter"/>. An object that turns out to be no such
/// entity is compared as the query is written.
/// </summary>
internal sealed class ClientEntityComparer
{
    public static readonly MethodInfo AreEqualMethod = typeof(ClientEntityComparer).GetMethod(nameof(AreEqual))!;
    public static readonly MethodInfo ContainsMethod = typeof(ClientEntityComparer).GetMethod(nameof(Contains))!;
    public static readonly MethodInfo ContainsByOwnRuleMethod = typeof(ClientEntityComparer).GetMethod(nameof(ContainsByOwnRule))!;
    public static readonly MethodInfo IsNullLikeMethod = typeof(ClientEntityComparer).GetMethod(nameof(IsNullLike))!;
    public static readonly MethodInfo RefuseMethod = typeof(ClientEntityComparer).GetMethod(nameof(Refuse))!;

    // One execution of a query reads a captured list for every row.
    private static readonly ConditionalWeakTable<QueryContext, List<ListIndex>> Indexes = new();

    private readonly string _entityTypeName;
    private readonly IEntityType _root;
    private readonly IReadOnlyList<IProperty> _key;

    // The model is looked up when a row is read: a shaper must not hold on to it.
    private ClientEntityComparer(QueryContext queryContext, string entityTypeName)
    {
        _entityTypeName = entityTypeName;
        _root = queryContext.Context.Model.FindEntityType(entityTypeName)!.GetRootType();
        _key = _root.FindPrimaryKey()!.Properties;
    }

    /// <summary>
    /// Whether the two are the same entity, or both null. The types of a hierarchy share one key, and an entity without a key is equal only to itself. Any other object
    /// is compared by <paramref name="own"/>, also with null.
    /// </summary>
    public static bool AreEqual(object? left, object? right, Func<object?, object?, bool> own, QueryContext queryContext, string entityTypeName)
    {
        var comparer = new ClientEntityComparer(queryContext, entityTypeName);
        if (left is not null && !comparer.IsEntity(left) || right is not null && !comparer.IsEntity(right))
            return own(left, right);

        return ReferenceEquals(left, right)
               || left is not null && right is not null && comparer.KeyOf(left) is { } key && comparer.KeyOf(right) is { } other && comparer.HaveSameValues(key, other);
    }

    /// <summary>Whether <paramref name="list"/> has <paramref name="item"/>. The call compares values of type <typeparamref name="T"/>.</summary>
    public static bool Contains<T>(
        object? list, object? item, Func<object?, object?, bool> own, bool isCaptured, QueryContext queryContext, string entityTypeName, string refusal)
    {
        var rule = RuleOf(list);
        if (rule == ListRule.AsWritten)
            return own(list, item);

        // Before the collection's own search: some can be read only once.
        var found = (isCaptured ? GetIndex((IEnumerable)list!, queryContext, entityTypeName) : new ListIndex((IEnumerable)list!, new(queryContext, entityTypeName)))
            .Contains(item, static (left, right) => EqualityComparer<T>.Default.Equals((T)left!, (T)right!));

        return rule == ListRule.ByKey ? found : own(list, item) || found && Refuse(refusal);
    }

    private static ListIndex GetIndex(IEnumerable list, QueryContext queryContext, string entityTypeName)
    {
        var indexes = Indexes.GetOrCreateValue(queryContext);
        // The list can change while the rows are read.
        indexes.RemoveAll(i => i.IsFor(list, entityTypeName) && !i.IsCurrent());
        if (indexes.Find(i => i.IsFor(list, entityTypeName)) is not { } index)
            indexes.Add(index = new ListIndex(list, new(queryContext, entityTypeName)));

        return index;
    }

    /// <summary>Whether <paramref name="list"/> has <paramref name="item"/>, by a rule of its own. Refused if it would compare the instances.</summary>
    public static bool ContainsByOwnRule(object? list, object? item, Func<object?, object?, bool> own, string refusal)
    {
        if (RuleOf(list) == ListRule.AsWritten)
            return own(list, item);

        var items = ((IEnumerable)list!).Cast<object?>().ToList();
        return own(list, item) || (items.TrueForAll(i => i is null) ? item is null && items.Count > 0 : Refuse(refusal));
    }

    /// <summary>Whether <paramref name="value"/> is null like <paramref name="captured"/>, which is refused if it isn't null.</summary>
    public static bool IsNullLike(object? value, object? captured, string refusal)
        => captured is null ? value is null : Refuse(refusal);

    /// <summary>Throws <paramref name="refusal"/> when a row is read.</summary>
    public static bool Refuse(string refusal)
        => throw new NativeTranslationNotSupportedException(refusal, innerException: null, isRefusal: true);

    /// <summary>Whether <paramref name="type"/> isn't one of the user's.</summary>
    public static bool IsOfFramework(Type type)
        => type.Assembly.GetName().Name is { } name
           && (name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal));

    // A derived class can be mapped as an entity of its own, and a dictionary without the key would give a default.
    private bool IsEntity(object value)
        => _root.ClrType.IsInstanceOfType(value)
           && (_root.IsPropertyBag
               ? value is IDictionary<string, object> bag && _key.All(p => bag.ContainsKey(p.Name))
               : _root.HasSharedClrType || _root.Model.FindRuntimeEntityType(value.GetType())?.GetRootType() is not { } other || other == _root);

    private object?[]? KeyOf(object entity)
    {
        var values = new object?[_key.Count];
        for (var i = 0; i < values.Length; i++)
        {
            if ((values[i] = _key[i].GetGetter().GetClrValue(entity)) is null)
                return null;
        }

        return values;
    }

    private bool HaveSameValues(object?[] left, object?[] right)
    {
        for (var i = 0; i < left.Length; i++)
        {
            if (!_key[i].GetKeyValueComparer().Equals(left[i], right[i]))
                return false;
        }

        return true;
    }

    private enum ListRule
    {
        // By the default comparer, which for entities is the one that the query replaces.
        ByKey,
        AsWritten,
        // A class of the user's, or one that doesn't show its comparer. What only the keys find is refused: a false could be wrong.
        Unknown
    }

    private static ListRule RuleOf(object? list)
    {
        if (list?.GetType() is not { } type)
            return ListRule.AsWritten;

        if (type.IsArray || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            return ListRule.ByKey;

        // EF Core gives a collection navigation a set that compares references, and its entities come from another query.
        return !IsOfFramework(type) || (type.GetProperty("Comparer") ?? type.GetProperty("KeyComparer"))?.GetValue(list) is not { } comparer ? ListRule.Unknown
            : comparer is ReferenceEqualityComparer || IsDefault(comparer) ? ListRule.ByKey
            : ListRule.AsWritten;

        static bool IsDefault(object comparer)
            => comparer.GetType().BaseType is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(EqualityComparer<>)
               && comparer.Equals(type.GetProperty(nameof(EqualityComparer<object>.Default))!.GetValue(null));
    }

    // A captured list is indexed by key: a linear search for every row made a query many times slower.
    private sealed class ListIndex
    {
        private readonly IEnumerable _list;
        private readonly object?[] _items;
        private readonly ClientEntityComparer _comparer;
        private readonly HashSet<object?[]> _keys;
        private readonly List<object> _others = [];
        private readonly HashSet<object> _instances = new(ReferenceEqualityComparer.Instance);

        public ListIndex(IEnumerable list, ClientEntityComparer comparer)
        {
            _list = list;
            _comparer = comparer;
            _keys = new HashSet<object?[]>(new KeyComparer(comparer));
            _items = list.Cast<object?>().ToArray();
            foreach (var item in _items.OfType<object>())
            {
                if (!comparer.IsEntity(item))
                    _others.Add(item);
                else if (comparer.KeyOf(item) is { } key)
                    _keys.Add(key);
                else
                    _instances.Add(item);
            }
        }

        public bool IsFor(IEnumerable list, string entityTypeName)
            => ReferenceEquals(list, _list) && _comparer._entityTypeName == entityTypeName;

        /// <summary>Whether the list still has the same items. A key that is changed in one of them isn't noticed.</summary>
        public bool IsCurrent()
        {
            var count = 0;
            foreach (var item in _list)
            {
                if (count == _items.Length || !ReferenceEquals(item, _items[count++]))
                    return false;
            }

            return count == _items.Length;
        }

        public bool Contains(object? item, Func<object?, object?, bool> own)
            => item is null ? _items.Contains(null)
                : !_comparer.IsEntity(item) ? _items.Any(other => own(other, item))
                : _comparer.KeyOf(item) is { } key && _keys.Contains(key) || _instances.Contains(item) || _others.Exists(other => own(other, item));
    }

    private sealed class KeyComparer(ClientEntityComparer comparer) : IEqualityComparer<object?[]>
    {
        public bool Equals(object?[]? x, object?[]? y) => comparer.HaveSameValues(x!, y!);

        public int GetHashCode(object?[] key)
        {
            var hash = new HashCode();
            for (var i = 0; i < key.Length; i++)
                hash.Add(comparer._key[i].GetKeyValueComparer().GetHashCode(key[i]!));

            return hash.ToHashCode();
        }
    }
}
