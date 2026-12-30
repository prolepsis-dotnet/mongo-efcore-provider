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

using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;

/// <summary>
/// Follows a <see cref="MongoGroupStage"/> whose key has a <see cref="System.DateTimeOffset"/> in it, and puts the first stored value of the group in the
/// place of the instant that it was grouped by (<see cref="InstantKeys"/>), so that whatever reads the key finds what it would without this.
/// </summary>
internal sealed class MongoGroupKeyValuesStage(MongoGrouping grouping) : MongoPipelineStage
{
    /// <summary>With the position of the key part, the field of the <c>$group</c> that holds the value.</summary>
    public const string FieldPrefix = "__key";

    public MongoGrouping Grouping { get; } = grouping;
}
