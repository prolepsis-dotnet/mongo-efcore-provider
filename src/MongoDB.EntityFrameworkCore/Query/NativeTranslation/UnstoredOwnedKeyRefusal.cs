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
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// The key of an owned entity that EF generates is not stored in the document (its element name is empty). The native translator declines to
/// read it, but the driver-LINQ fallback would compare or return a field that is never there: a filter matches nothing, and a projected key
/// is 0. EF Core itself filters by that key to reload an owned entity, and would take it for deleted. <c>OwnedKeyRewritingVisitor</c> replaces
/// the key where the owner's key and the position are known; any other such query is refused under <see cref="MongoQueryProvider.Native"/>; explicit <see cref="MongoQueryProvider.DriverLinq"/> opts out.
/// </summary>
/// <remarks>
/// Only what the server evaluates counts. A <c>Select</c> over an owned collection inside a projection
/// (<c>x.Addresses.Select(a => a.Id)</c>) is applied to the materialized elements, whose key EF has generated, so it is left alone.
/// </remarks>
internal static class UnstoredOwnedKeyRefusal
{
    internal static void ThrowIfDriverLinqReadsUnstoredKey(Expression? captured, IModel model, MongoQueryProvider mode)
    {
        if (mode == MongoQueryProvider.DriverLinq || captured is null)
            return;

        if (QueryLimitations.FindUnstoredOwnedKey(captured, model) is { } found)
        {
            throw new InvalidOperationException(
                "The query could not be translated: " + QueryLimitations.UnstoredOwnedKey(found.OwnedType, found.Property));
        }
    }
}
