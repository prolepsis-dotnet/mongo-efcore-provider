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

using MongoDB.Bson.Serialization;

namespace MongoDB.EntityFrameworkCore.Serializers;

/// <summary>A serializer that may read a BSON null as a value of a type that can't be <see langword="null"/>.</summary>
internal interface INullReadingSerializer
{
    /// <summary>
    /// Whether a stored null is a value: the property can't be <see langword="null"/>, and its converter, one of the user's own, makes a value of a null
    /// (<c>new ValueConverter&lt;int, int?&gt;(v => v == -1 ? null : v, v => v ?? -1)</c>).
    /// </summary>
    bool ReadsNull { get; }
}

internal static class NullReadingSerializerExtensions
{
    /// <summary>Whether <paramref name="serializer"/> reads a BSON null as a value (<see cref="INullReadingSerializer.ReadsNull"/>).</summary>
    internal static bool ReadsNull(this IBsonSerializer serializer)
        => serializer is INullReadingSerializer { ReadsNull: true };
}
