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

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Thrown by the native translator for an unsupported query shape; the compile-time gate falls back to driver-LINQ under
/// <see cref="MongoDB.EntityFrameworkCore.Infrastructure.MongoQueryProvider.Native"/>, and it propagates under <c>NativeOnly</c>,
/// with the query and the reason (<see cref="QueryRefusal"/>).
/// </summary>
/// <remarks>
/// An <see cref="InvalidOperationException"/>, as EF Core's own "could not be translated" is, so that a caller can catch it. The type
/// itself is internal: the exception type for an unsupported shape isn't public contract.
/// </remarks>
internal sealed class NativeTranslationNotSupportedException : InvalidOperationException
{
    public NativeTranslationNotSupportedException(string message) : base(message)
    {
    }

    public NativeTranslationNotSupportedException(string message, Exception? innerException, bool isRefusal)
        : base(message, innerException)
        => IsRefusal = isRefusal;

    /// <summary>Whether the message already has the query and the reason, as <see cref="QueryRefusal"/> writes it.</summary>
    public bool IsRefusal { get; }
}