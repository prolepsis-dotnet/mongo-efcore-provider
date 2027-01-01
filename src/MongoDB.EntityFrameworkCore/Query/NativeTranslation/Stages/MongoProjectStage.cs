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
/// A <c>$project</c> stage.
/// </summary>
internal sealed class MongoProjectStage : MongoPipelineStage
{
    public MongoProjectStage(
        IReadOnlyList<MongoProjection> projections, bool missingAsNull = false, IReadOnlyList<string>? presentDocuments = null)
    {
        Projections = projections;
        MissingAsNull = missingAsNull;
        PresentDocuments = presentDocuments ?? [];
    }

    /// <summary>
    /// Whether a member the document lacks is written as <see langword="null"/>. Set for a set-operation operand, whose documents
    /// are compared whole: without it a missing member and a null one make two rows.
    /// </summary>
    public bool MissingAsNull { get; }

    /// <summary>
    /// The paths of the documents that every row has besides the root (<see cref="MongoSelectDefinition.PresentUnwoundDocuments"/>). With
    /// <see cref="MissingAsNull"/> their members are treated like the root's.
    /// </summary>
    public IReadOnlyList<string> PresentDocuments { get; }

    /// <summary>
    /// The ordered output fields of the projection.
    /// </summary>
    public IReadOnlyList<MongoProjection> Projections { get; }
}
