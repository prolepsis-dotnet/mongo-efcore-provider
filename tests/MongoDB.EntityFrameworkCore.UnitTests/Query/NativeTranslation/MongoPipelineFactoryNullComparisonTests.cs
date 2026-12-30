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
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

/// <summary>An ordering operator with a parameter that is null in this execution matches nothing (#299).</summary>
public class MongoPipelineFactoryNullComparisonTests
{
    [Theory]
    [InlineData("{ $lte: 0 }", null, null, "{ $lt: null }")]
    [InlineData("{ $gte: 0 }", null, null, "{ $gt: null }")]
    [InlineData("{ $lt: 0 }", null, null, "{ $lt: null }")]
    [InlineData("{ $eq: 0 }", null, null, "{ $eq: null }")]
    [InlineData("{ $not: { $lte: 0 } }", null, null, "{ $not: { $lt: null } }")]
    [InlineData("{ $gte: 0, $lte: 1 }", null, 3, "{ $lte: 3, $gt: null }")]
    [InlineData("{ $gte: 0, $lte: 1 }", 1, null, "{ $gte: 1, $lt: null }")]
    [InlineData("{ $gte: 0, $lte: 1 }", null, null, "{ $gt: null, $lt: null }")]
    [InlineData("{ $gte: 0, $lte: 1 }", 1, 3, "{ $gte: 1, $lte: 3 }")]
    // The operator is there already: the condition still matches nothing.
    [InlineData("{ $lt: 0, $lte: 1 }", 1, null, "{ $lt: null }")]
    [InlineData("{ $lte: 0, $lt: 1 }", null, 3, "{ $lt: null }")]
    public void The_operator_depends_on_the_value(string template, int? first, int? second, string expected)
    {
        var placeholders = new PlaceholderTable();
        var sentinels = new[] { placeholders.CreatePlaceholder("p0", null), placeholders.CreatePlaceholder("p1", null) };
        var factory = new MongoPipelineFactory(
            [MongoPipelineFactory.StageSlot.Rendered(new BsonDocument("$match", new BsonDocument("N", Replace(BsonDocument.Parse(template)))))],
            placeholders);

        // The template is used again.
        Build(1, 1);
        Assert.Equal(BsonDocument.Parse(expected), Build(first, second));
        Build(1, 1);

        BsonDocument Build(int? p0, int? p1)
            => factory.Build(new Dictionary<string, object?> { ["p0"] = p0, ["p1"] = p1 })[0]["$match"]["N"].AsBsonDocument;

        BsonDocument Replace(BsonDocument document)
        {
            for (var i = 0; i < document.ElementCount; i++)
            {
                document[i] = document[i] is BsonDocument nested ? Replace(nested) : sentinels[document[i].AsInt32];
            }

            return document;
        }
    }
}
