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

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>A single ordering key: selector plus direction.</summary>
internal readonly record struct MongoOrdering(MongoExpression KeySelector, bool Ascending)
{
    /// <summary>
    /// Whether both keys are the same element of the row, so that the second one never changes the order and can't be in the <c>$sort</c> too. The type can
    /// differ, by a cast that the <c>$sort</c> doesn't see. Computed keys are never the same.
    /// </summary>
    public bool HasSameElementAs(MongoOrdering other)
        => (KeySelector, other.KeySelector) switch
        {
            (MongoFieldExpression a, MongoFieldExpression b) => a.ElementName == b.ElementName,
            (MongoElementRefExpression a, MongoElementRefExpression b) => a.Path == b.Path
                && a.NullSafe == b.NullSafe
                && a.ThrowsOnNull == b.ThrowsOnNull
                && a.ComputedTime == b.ComputedTime
                && a.ValueProperty == b.ValueProperty
                && a.ComplexValue == b.ComplexValue
                && a.OwnedValue == b.OwnedValue,
            _ => false
        };
}
