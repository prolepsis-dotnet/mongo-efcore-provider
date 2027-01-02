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
using MongoDB.Whippet;
using MongoDB.Whippet.Linq;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query;

/// <summary>The driver has query operators of its own. None is translated, and the refusal names the operator.</summary>
public class DriverQueryOperatorTests
{
    private class Item
    {
        public int Id { get; set; }
        public double Ratio { get; set; }
    }

    public static readonly TheoryData<string> Operators = new(Queries.Keys);

    private static Dictionary<string, Func<IQueryable<Item>, object?>> Queries => new()
    {
        ["Sample"] = q => q.Sample(10).ToList(),
        ["Sample, then an operator of LINQ"] = q => q.Sample(10).Where(i => i.Id > 1).Count(),
        ["AppendStage"] = q => q.AppendStage(PipelineStageDefinitionBuilder.Limit<Item>(1)).ToList(),
        ["Skip"] = q => q.Skip(1L).ToList(),
        ["Take"] = q => q.Take(1L).ToList(),
        ["StandardDeviationPopulation"] = q => q.Select(i => i.Ratio).StandardDeviationPopulation(),
        ["StandardDeviationSample"] = q => q.StandardDeviationSample(i => i.Ratio),
    };

    [Theory]
    [MemberData(nameof(Operators))]
    public void An_operator_of_the_driver_is_refused_by_name(string query)
    {
        using var db = SingleEntityDbContext.Create<Item>();

        var message = Assert.Throws<NativeTranslationNotSupportedException>(() => Queries[query](db.Entities)).Message;

        Assert.Contains($"'{query.Split(',')[0]}' has no native translation.", message);
    }
}
