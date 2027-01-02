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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace MongoDB.EntityFrameworkCore.Query;

/// <summary>
/// Compares rows by value: an object of <paramref name="madeTypes"/>, which the query makes, by its public members, an array by its items, and anything else by
/// its own <see cref="object.Equals(object)"/>. An <c>Equals</c> of such an object's class isn't asked, as the server doesn't know it.
/// </summary>
internal sealed class MadeObjectComparer<T>(IReadOnlySet<Type> madeTypes) : IEqualityComparer<T>
{
    private readonly ConcurrentDictionary<Type, Func<object, object?>[]> _members = new();

    public bool Equals(T? x, T? y)
        => AreEqual(x, y);

    public int GetHashCode(T obj)
        => HashOf(obj);

    private bool AreEqual(object? x, object? y)
    {
        if (ReferenceEquals(x, y))
            return true;
        if (x is null || y is null)
            return false;
        if (x is Array array1 && y is Array array2)
            return array1.Length == array2.Length && array1.Cast<object?>().Zip(array2.Cast<object?>()).All(items => AreEqual(items.First, items.Second));

        return x.GetType() is var type && madeTypes.Contains(type)
            ? y.GetType() == type && MembersOf(type).All(member => AreEqual(member(x), member(y)))
            : x.Equals(y);
    }

    private int HashOf(object? value)
    {
        var parts = value switch
        {
            null => null,
            Array array => array.Cast<object?>(),
            _ when madeTypes.Contains(value.GetType()) => MembersOf(value.GetType()).Select(member => member(value)),
            _ => null
        };
        if (parts is null)
            return value?.GetHashCode() ?? 0;

        var hash = new HashCode();
        foreach (var part in parts)
            hash.Add(HashOf(part));
        return hash.ToHashCode();
    }

    private Func<object, object?>[] MembersOf(Type type)
        => _members.GetOrAdd(
            type, static t => t.GetMembers(BindingFlags.Public | BindingFlags.Instance)
                .Select(m => m switch
                {
                    PropertyInfo { GetMethod.IsPublic: true } property when property.GetIndexParameters().Length == 0 => property.GetValue,
                    FieldInfo field => field.GetValue,
                    _ => (Func<object, object?>?)null
                })
                .OfType<Func<object, object?>>()
                .ToArray());
}
