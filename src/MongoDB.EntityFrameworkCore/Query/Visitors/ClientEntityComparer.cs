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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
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
    private static readonly ConditionalWeakTable<QueryContext, ConcurrentDictionary<(object List, string EntityType), ListIndex>> Indexes = new();

    private readonly IEntityType _root;
    private readonly IReadOnlyList<IProperty> _key;

    // The model is looked up when a row is read: a shaper must not hold on to it.
    private ClientEntityComparer(QueryContext queryContext, string entityTypeName)
    {
        _root = queryContext.Context.Model.FindEntityType(entityTypeName)!.GetRootType();
        _key = _root.FindPrimaryKey()!.Properties;
    }

    /// <summary>Whether the two are the same entity, or both null. The types of a hierarchy share one key. An entity without a key is equal to none.</summary>
    public static bool AreEqual(object? left, object? right, bool callsEquals, QueryContext queryContext, string entityTypeName)
        => left is null || right is null
            ? left is null && right is null
            : ReferenceEquals(left, right) || new ClientEntityComparer(queryContext, entityTypeName).AreEqual(left, right, callsEquals);

    private bool AreEqual(object left, object right, bool callsEquals)
        => IsEntity(left) && IsEntity(right)
            ? KeyOf(left) is { } key && KeyOf(right) is { } other && HaveSameValues(key, other)
            : callsEquals && left.Equals(right);

    /// <summary>Whether <paramref name="list"/> has the entity <paramref name="item"/>, or a null if that is null.</summary>
    public static bool Contains(
        object? list, object? item, Func<object?, object?, bool> own, bool isCaptured, QueryContext queryContext, string entityTypeName, string refusal)
    {
        var rule = list is null ? ListRule.Own : RuleOf(list);
        if (rule == ListRule.Own)
            return own(list, item);

        if (rule == ListRule.Unknown && own(list, item))
            return true;

        var index = isCaptured
            ? Indexes.GetOrCreateValue(queryContext).GetOrAdd(
                (new ByReference(list!), entityTypeName), _ => new ListIndex((IEnumerable)list!, new ClientEntityComparer(queryContext, entityTypeName)))
            : null;
        var found = index?.Contains(item)
                    ?? ((IEnumerable)list!).Cast<object?>().Any(other => AreEqual(other, item, callsEquals: true, queryContext, entityTypeName));

        // It can have a comparer that nobody can see, and then the keys don't say what is equal.
        return found && rule == ListRule.Unknown && item is not null ? Refuse(refusal) : found;
    }

    /// <summary>Whether <paramref name="list"/> has <paramref name="item"/>, by a comparer of its own. Refused if it would compare the instances.</summary>
    public static bool ContainsByOwnRule(object? list, object? item, Func<object?, object?, bool> own, string refusal)
        => list is null || RuleOf(list) == ListRule.Own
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
        Default,
        Own,
        Unknown
    }

    private static ListRule RuleOf(object list)
    {
        var type = list.GetType();
        // EF Core gives a collection navigation a set that compares references, and its entities come from another query.
        if ((type.GetProperty("Comparer") ?? type.GetProperty("KeyComparer"))?.GetValue(list) is { } comparer && !IsDictionary(type))
            return comparer is ReferenceEqualityComparer || IsDefault(comparer) ? ListRule.Default : ListRule.Own;

        if (type.IsArray)
            return ListRule.Default;

        var collection = type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>));
        // `Enumerable.Contains` compares the items of a sequence by the default comparer.
        if (collection is null)
            return ListRule.Default;

        var map = type.GetInterfaceMap(collection);
        var method = map.TargetMethods[Array.FindIndex(map.InterfaceMethods, m => m.Name == nameof(ICollection<object>.Contains))];
        var declaring = method.DeclaringType!;
        // These ask the list that they wrap.
        if (declaring.IsGenericType && declaring.GetGenericTypeDefinition() is var wrapper
            && (wrapper == typeof(Collection<>) || wrapper == typeof(ReadOnlyCollection<>))
            && declaring.GetProperty("Items", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(list) is { } wrapped)
        {
            return RuleOf(wrapped);
        }

        return !IsOfFramework(declaring) ? ListRule.Own
            : declaring.IsGenericType && PlainLists.Contains(declaring.GetGenericTypeDefinition()) ? ListRule.Default
            : ListRule.Unknown;

        static bool IsDictionary(Type type)
            => type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));

        static bool IsDefault(object comparer)
            => comparer.GetType() is var type
               && (type.BaseType is { IsGenericType: true } parent && parent.GetGenericTypeDefinition() == typeof(EqualityComparer<>)
                   && comparer.Equals(parent.GetProperty(nameof(EqualityComparer<object>.Default))!.GetValue(null)));
    }

    private static readonly HashSet<Type> PlainLists = [typeof(List<>), typeof(LinkedList<>), typeof(ImmutableList<>), typeof(ImmutableArray<>)];

    // Equal for the same instance only.
    private sealed class ByReference(object value)
    {
        private readonly object _value = value;

        public override bool Equals(object? obj) => obj is ByReference other && ReferenceEquals(other._value, _value);

        public override int GetHashCode() => RuntimeHelpers.GetHashCode(_value);
    }

    private sealed class ListIndex
    {
        private readonly ClientEntityComparer _comparer;
        private readonly HashSet<object?[]> _keys;
        private readonly List<object> _others = [];
        private readonly HashSet<object> _instances = new(ReferenceEqualityComparer.Instance);
        private readonly bool _hasNull;

        public ListIndex(IEnumerable list, ClientEntityComparer comparer)
        {
            _comparer = comparer;
            _keys = new HashSet<object?[]>(new KeyComparer(comparer));
            foreach (var item in list)
            {
                if (item is null)
                    _hasNull = true;
                else if (!comparer.IsEntity(item))
                    _others.Add(item);
                else if (comparer.KeyOf(item) is { } key)
                    _keys.Add(key);
                else
                    _instances.Add(item);
            }
        }

        public bool Contains(object? item)
            => item is null ? _hasNull
                : _comparer.IsEntity(item) && _comparer.KeyOf(item) is { } key && _keys.Contains(key)
                  || _instances.Contains(item)
                  || _others.Any(other => other.Equals(item));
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
