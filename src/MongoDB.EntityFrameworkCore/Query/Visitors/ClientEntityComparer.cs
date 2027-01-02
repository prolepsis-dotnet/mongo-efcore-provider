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
/// entity keeps its own <c>Equals</c>, and a collection its own rule.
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
    /// Whether the two are the same entity, or both null. The types of a hierarchy share one key. An entity without a key is equal to none. Anything else is
    /// compared by <paramref name="own"/>, as the query is written.
    /// </summary>
    public static bool AreEqual(object? left, object? right, Func<object?, object?, bool> own, QueryContext queryContext, string entityTypeName)
        => left is null || right is null
            ? left is null && right is null
            : ReferenceEquals(left, right) || new ClientEntityComparer(queryContext, entityTypeName).AreEqual(left, right, own);

    private bool AreEqual(object left, object right, Func<object?, object?, bool> own)
        => IsEntity(left) && IsEntity(right)
            ? KeyOf(left) is { } key && KeyOf(right) is { } other && HaveSameValues(key, other)
            : own(left, right);

    /// <summary>Whether <paramref name="list"/> has the entity <paramref name="item"/>, or a null if that is null. The call compares values of type
    /// <typeparamref name="T"/>.</summary>
    public static bool Contains<T>(
        object? list, object? item, Func<object?, object?, bool> own, bool isCaptured, QueryContext queryContext, string entityTypeName, string refusal)
    {
        var rule = list is null ? ListRule.AsWritten : RuleOf(list);
        if (rule == ListRule.AsWritten)
            return own(list, item);

        if (rule == ListRule.Unknown && own(list, item))
            return true;

        var items = (IEnumerable)list!;
        var found = isCaptured
            ? GetIndex(items, queryContext, entityTypeName).Contains(item, AreEqualByDefault)
            : items.Cast<object?>().Any(other => AreEqual(other, item, AreEqualByDefault, queryContext, entityTypeName));

        // It can have a comparer that nobody can see, and then the keys don't say what is equal.
        return found && rule == ListRule.Unknown && item is not null ? Refuse(refusal) : found;

        static bool AreEqualByDefault(object? left, object? right)
            => EqualityComparer<T>.Default.Equals((T)left!, (T)right!);
    }

    private static ListIndex GetIndex(IEnumerable list, QueryContext queryContext, string entityTypeName)
    {
        var indexes = Indexes.GetOrCreateValue(queryContext);
        var index = indexes.Find(i => i.IsFor(list, entityTypeName));
        // The list can change while the rows are read.
        if (index is not null && !index.IsCurrent())
        {
            indexes.Remove(index);
            index = null;
        }

        if (index is null)
            indexes.Add(index = new ListIndex(list, new ClientEntityComparer(queryContext, entityTypeName)));

        return index;
    }

    /// <summary>Whether <paramref name="list"/> has <paramref name="item"/>, by a comparer of its own. Refused if it would compare the instances.</summary>
    public static bool ContainsByOwnRule(object? list, object? item, Func<object?, object?, bool> own, string refusal)
        => list is null || RuleOf(list) == ListRule.AsWritten
            ? own(list, item)
            : ((IEnumerable)list).Cast<object?>().All(other => other is null)
                ? item is null && ((IEnumerable)list).Cast<object?>().Any()
                : own(list, item) || Refuse(refusal);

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
        Unknown
    }

    private static ListRule RuleOf(object list)
    {
        var type = list.GetType();
        if (type.IsArray || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            return ListRule.ByKey;

        // Before the comparer: a class that is derived from a set needn't use it.
        if (!IsOfFramework(type) && HasOwnContains(type))
            return ListRule.AsWritten;

        // EF Core gives a collection navigation a set that compares references, and its entities come from another query.
        return (type.GetProperty("Comparer") ?? type.GetProperty("KeyComparer"))?.GetValue(list) is not { } comparer ? ListRule.Unknown
            : comparer is ReferenceEqualityComparer || IsDefault(comparer) ? ListRule.ByKey
            : ListRule.AsWritten;

        // What a call through an interface runs, also an explicit implementation. The query's own call of a method of the user's isn't rewritten.
        static bool HasOwnContains(Type type)
            => type.GetInterfaces().Where(i => i.GetMethods().Any(m => m.Name == nameof(IList.Contains))).Select(type.GetInterfaceMap)
                .Any(map => map.InterfaceMethods.Zip(map.TargetMethods).Any(m => m.First.Name == nameof(IList.Contains) && !IsOfFramework(m.Second.DeclaringType!)));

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

        /// <summary>Whether the list still has the same items.</summary>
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
                : _comparer.IsEntity(item) && _comparer.KeyOf(item) is { } key && _keys.Contains(key)
                  || _instances.Contains(item)
                  || _others.Any(other => own(other, item));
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
