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

namespace MongoDB.EntityFrameworkCore.Query;

/// <summary>
/// Compares rows by value: an object that the query makes by the members that the query sets (<paramref name="madeTypes"/>), an array or a list by its items,
/// and anything else by its own <see cref="object.Equals(object)"/>. An <c>Equals</c> of a made object's class isn't asked, as the server doesn't know it, and no
/// other member is read: it can be computed, and equal only to itself.
/// </summary>
internal sealed class MadeObjectComparer<T>(IReadOnlyDictionary<Type, IReadOnlyList<MemberInfo>> madeTypes) : IEqualityComparer<T>
{
    public bool Equals(T? x, T? y)
        => AreEqual(x, y);

    public int GetHashCode(T obj)
        => HashOf(obj);

    private bool AreEqual(object? x, object? y)
    {
        if (ReferenceEquals(x, y))
            return true;
        if (x is null || y is null || x.GetType() != y.GetType())
            return false;

        return PartsOf(x) is { } parts ? HaveEqualParts(parts, PartsOf(y)!) : x.Equals(y);
    }

    private int HashOf(object? value)
    {
        if (value is null)
            return 0;
        if (PartsOf(value) is not { } parts)
            return value.GetHashCode();

        var hash = new HashCode();
        foreach (var part in parts)
            hash.Add(HashOf(part));
        return hash.ToHashCode();
    }

    private bool HaveEqualParts(IEnumerable<object?> xs, IEnumerable<object?> ys)
    {
        using var x = xs.GetEnumerator();
        using var y = ys.GetEnumerator();
        while (x.MoveNext())
        {
            if (!y.MoveNext() || !AreEqual(x.Current, y.Current))
                return false;
        }

        return !y.MoveNext();
    }

    private IEnumerable<object?>? PartsOf(object value)
        => value is Array || value.GetType() is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(List<>)
            ? ((IEnumerable)value).Cast<object?>()
            : madeTypes.GetValueOrDefault(value.GetType())?.Select(m => m is PropertyInfo property ? property.GetValue(value) : ((FieldInfo)m).GetValue(value));
}
