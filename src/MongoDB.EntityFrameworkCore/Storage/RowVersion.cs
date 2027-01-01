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
using System.Buffers.Binary;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

namespace MongoDB.EntityFrameworkCore.Storage;

internal static class RowVersion
{
    /// <summary>
    /// The length of a <c>byte[]</c> row version: an unsigned 64-bit counter, big-endian, so the bytes sort in counter order.
    /// </summary>
    internal const int ByteArrayLength = sizeof(ulong);

    /// <summary>
    /// A description of the property types the provider generates row versions for, for use in messages.
    /// </summary>
    internal const string SupportedTypeDescription =
        "a non-nullable int, uint, long or ulong (a counter), or a byte[] (an 8-byte big-endian counter)";

    internal static object GetRowVersion(this IUpdateEntry entry, IProperty property)
        => property.ClrType == typeof(byte[])
            ? GetByteArrayRowVersion(entry, property)
            : GetRowVersionInternalMethodInfo.MakeGenericMethod(property.ClrType).Invoke(null, [entry, property])!;

    /// <summary>
    /// A row version that no document has: the first one stored is 1, and they only go up. A tracked entity gets it when the version it holds
    /// was generated but, as far as is known, not stored. The next writer stores that same number, so the entity's next save would otherwise
    /// match it and overwrite a change this context has never seen. With this value the save is a conflict.
    /// </summary>
    internal static object GetUnknownRowVersion(IProperty property)
        => property.ClrType == typeof(byte[]) ? Array.Empty<byte>() : Activator.CreateInstance(property.ClrType)!;

    internal static bool IsRowVersion(this IReadOnlyProperty property)
        => property is {IsConcurrencyToken: true, ValueGenerated: ValueGenerated.OnAddOrUpdate}
           && (property.ClrType == typeof(byte[]) || (!property.IsNullable && SupportedNumericRowVersionTypes.Contains(property.ClrType)));

    /// <summary>
    /// True for a property that EF treats as a row version (a concurrency token with <see cref="ValueGenerated.OnAddOrUpdate"/>,
    /// which is what <c>IsRowVersion()</c> and <c>[Timestamp]</c> configure) but that the provider cannot generate a value for, so
    /// its value would never change and the concurrency check would never fail.
    /// </summary>
    internal static bool IsUnsupportedRowVersion(this IReadOnlyProperty property)
        => property is {IsConcurrencyToken: true, ValueGenerated: ValueGenerated.OnAddOrUpdate} && !property.IsRowVersion();

    internal static string DefaultElementName => "_version";

    private static readonly Type[] SupportedNumericRowVersionTypes = [typeof(int), typeof(uint), typeof(long), typeof(ulong)];

    private static T GetRowVersionInternal<T>(IUpdateEntry entry, IProperty property) where T : INumber<T>
        => (HoldsStoredVersion(entry) ? entry.GetOriginalValue<T>(property) : entry.GetCurrentValue<T>(property)) + T.One;

    // The version in the database is the original value: that is what the write is filtered on. The current value can be older, when a
    // conflict was resolved by setting the original values only, and counting from it would store a version that is already in use.
    // A new entity has no original value; one that replaces a document gets the version to continue from as its current value.
    private static bool HoldsStoredVersion(IUpdateEntry entry)
        => entry.EntityState != EntityState.Added;

    // A byte[] row version is the same counter as a ulong, held as 8 big-endian bytes: null or empty (a new entity) counts as zero,
    // so the first write stores 1. Any other length was not written by the provider, so it is refused rather than guessed at.
    private static byte[] GetByteArrayRowVersion(IUpdateEntry entry, IProperty property)
    {
        var counter = ReadCounter(entry.GetCurrentValue<byte[]?>(property), entry, property);
        if (HoldsStoredVersion(entry))
        {
            counter = ReadCounter(entry.GetOriginalValue<byte[]?>(property), entry, property);
        }

        var next = new byte[ByteArrayLength];
        BinaryPrimitives.WriteUInt64BigEndian(next, checked(counter + 1));
        return next;
    }

    private static ulong ReadCounter(byte[]? version, IUpdateEntry entry, IProperty property)
        => version switch
        {
            null or { Length: 0 } => 0,
            { Length: ByteArrayLength } => BinaryPrimitives.ReadUInt64BigEndian(version),
            _ => throw new InvalidOperationException(
                $"The row version property '{property.Name}' on entity type '{entry.EntityType.DisplayName()}' has a value of " +
                $"{version.Length} bytes. A byte[] row version is generated by the provider and must be empty (a new entity) " +
                $"or exactly {ByteArrayLength} bytes; do not assign it.")
        };

    private static readonly MethodInfo GetRowVersionInternalMethodInfo =
        typeof(RowVersion).GetMethod(nameof(GetRowVersionInternal), BindingFlags.Static | BindingFlags.NonPublic)!;
}
