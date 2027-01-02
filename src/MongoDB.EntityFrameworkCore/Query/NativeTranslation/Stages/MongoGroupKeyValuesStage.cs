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

using System.Linq;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;

/// <summary>
/// Follows a <see cref="MongoGroupStage"/> whose key has a <see cref="System.DateTimeOffset"/> or the text of a number in it, and puts the first stored value of the group in the
/// place of the instant or the number that it was grouped by (<see cref="EqualityKeys"/>), so that whatever reads the key finds what it would without this.
/// </summary>
internal sealed class MongoGroupKeyValuesStage(MongoGrouping grouping) : MongoPipelineStage
{
    public MongoGrouping Grouping { get; } = grouping;

    /// <summary>The field of the <c>$group</c> that holds the value of a part of the key. An aggregate can have any name that a member can.</summary>
    public static string FieldName(MongoGrouping grouping, int part)
    {
        var name = "__key" + part;
        while (grouping.Accumulators.Any(accumulator => accumulator.OutputField == name))
        {
            name = "_" + name;
        }

        return name;
    }
}
