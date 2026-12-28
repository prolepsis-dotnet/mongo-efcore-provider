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

using System.Collections.Generic;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;

/// <summary>
/// Data-less marker for <c>{ "$group": { "_id": "$$ROOT" } }</c>, the first half of whole-entity <c>Distinct()</c>;
/// a following <see cref="MongoReplaceRootStage"/> reads <c>"$_id"</c> back out.
/// </summary>
/// <param name="by">
/// Groups by these values instead, and keeps the first document of each group in <see cref="FirstField"/>
/// (<see cref="Expressions.MongoDistinctOp.By"/>).
/// </param>
internal sealed class MongoGroupByRootStage(IReadOnlyList<MongoProjection>? by = null) : MongoPipelineStage
{
    /// <summary>The field that holds the first document of a group when <see cref="By"/> is set.</summary>
    public const string FirstField = "_first";

    public IReadOnlyList<MongoProjection>? By { get; } = by;
}
