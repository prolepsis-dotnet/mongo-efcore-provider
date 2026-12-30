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
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace MongoDB.EntityFrameworkCore.Serializers;

/// <summary>
/// Writes a <see cref="DateTime"/> as what it shows, whatever its kind: the form of a clock time that the server computed, such as the <c>DateTime</c> of a
/// <see cref="DateTimeOffset"/>. It is read back with <see cref="DateTimeKind.Unspecified"/>, or with <see cref="DateTimeKind.Utc"/> if it may be a stored date.
/// </summary>
internal sealed class ClockTimeSerializer : StructSerializerBase<DateTime>
{
    private readonly DateTimeKind _kind;

    private static readonly ClockTimeSerializer Unspecified = new(DateTimeKind.Unspecified);

    private static readonly ClockTimeSerializer Utc = new(DateTimeKind.Utc);

    internal static readonly IBsonSerializer NullableInstance = new NullableSerializer<DateTime>(Unspecified);

    private static readonly IBsonSerializer NullableUtc = new NullableSerializer<DateTime>(Utc);

    private ClockTimeSerializer(DateTimeKind kind)
        => _kind = kind;

    internal static IBsonSerializer For(Type type, DateTimeKind kind)
        => (type == typeof(DateTime), kind) switch
        {
            (true, DateTimeKind.Utc) => Utc,
            (true, _) => Unspecified,
            (false, DateTimeKind.Utc) => NullableUtc,
            _ => NullableInstance
        };

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, DateTime value)
        => context.Writer.WriteDateTime(BsonUtils.ToMillisecondsSinceEpoch(DateTime.SpecifyKind(value, DateTimeKind.Utc)));

    public override DateTime Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
        => DateTime.SpecifyKind(DateTimeSerializer.UtcInstance.Deserialize(context, args), _kind);
}
