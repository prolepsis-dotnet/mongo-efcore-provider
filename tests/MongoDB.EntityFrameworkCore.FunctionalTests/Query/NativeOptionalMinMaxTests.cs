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

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

// A non-nullable Min/Max over a value computed from an optional property answers as LINQ to Objects does: the value when
// every row has one, and a throw when any row is null.
public class NativeOptionalMinMaxTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public ObjectId Id { get; set; }
        public DateTime? When { get; set; }
        public DateTimeOffset? Offset { get; set; }
        public int? N { get; set; }
    }

    private static Row Present(int day, int n) => new()
    {
        When = new DateTime(2024, 3, day, 5, 30, 0, DateTimeKind.Utc),
        Offset = new DateTimeOffset(2024, 3, day, 23, 30, 0, TimeSpan.FromHours(2)),
        N = n
    };

    private static readonly Dictionary<string, Row[]> Data = new()
    {
        ["AllPresent"] = [Present(10, 1), Present(12, -3), Present(11, 7)],
        ["SomeNull"] = [Present(10, 1), new Row(), Present(11, 7)],
        ["AllNull"] = [new Row(), new Row()],
        ["Empty"] = []
    };

    private static readonly Dictionary<string, Func<IQueryable<Row>, object>> Shapes = new()
    {
        ["MaxDate"] = q => q.Max(x => x.When!.Value.Date),
        ["MinDate"] = q => q.Min(x => x.When!.Value.Date),
        ["MaxYear"] = q => q.Max(x => x.When!.Value.Year),
        ["MinDayOfMonth"] = q => q.Min(x => x.When!.Value.Day),
        ["MaxAddDays"] = q => q.Max(x => x.When!.Value.AddDays(1)),
        ["MaxOffsetDate"] = q => q.Max(x => x.Offset!.Value.Date),
        ["MinOffsetDateTime"] = q => q.Min(x => x.Offset!.Value.DateTime),
        ["SelectThenMax"] = q => q.Select(x => x.When!.Value.Date).Max(),
        ["SelectThenMin"] = q => q.Select(x => x.When!.Value.Date).Min(),
        ["SelectMemberThenMax"] = q => q.Select(x => new { D = x.When!.Value.Date }).Max(a => a.D),
        ["DistinctThenMax"] = q => q.Select(x => x.When!.Value.Date).Distinct().Max(),
        ["DistinctThenMin"] = q => q.Select(x => x.When!.Value.Date).Distinct().Min(),
        ["DistinctMemberThenMax"] = q => q.Select(x => new { D = x.When!.Value.Date }).Distinct().Max(a => a.D),
        ["DistinctMemberThenMin"] = q => q.Select(x => new { D = x.When!.Value.Date }).Distinct().Min(a => a.D),
        ["GroupKeyThenMax"] = q => q.GroupBy(x => x.When!.Value.Date).Select(g => g.Key).Max(),
        ["UnionThenMax"] = q => q.Select(x => x.When!.Value.Date).Union(q.Select(x => x.When!.Value.Date)).Max(),
        ["ConcatThenMin"] = q => q.Select(x => x.When!.Value.Date).Concat(q.Select(x => x.When!.Value.Date)).Min(),
        ["MaxDateAsync"] = q => q.MaxAsync(x => x.When!.Value.Date).GetAwaiter().GetResult()
    };

    public static TheoryData<string, string> Cases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var shape in Shapes.Keys)
        foreach (var data in Data.Keys)
        {
            cases.Add(shape, data);
        }

        return cases;
    }

    [Theory, MemberData(nameof(Cases))]
    public void Answers_as_over_objects(string shape, string data)
    {
        // The async shape has no in-memory form; its sync twin is the same question.
        var overObjects = Outcome(() => Shapes[shape == "MaxDateAsync" ? "MaxDate" : shape](Data[data].AsQueryable()));

        using var db = CreateContext(shape + data, Data[data]);
        var native = Outcome(() => Shapes[shape](db.Entities.AsNoTracking()));

        Assert.Equal(overObjects, native);
    }

    // $max/$min inside the operand skip a null and Sign orders it below 0, so these can't be answered by the reduction.
    [Theory]
    [InlineData("MathMax")]
    [InlineData("Sign")]
    public void An_operator_that_absorbs_the_null_declines(string shape)
    {
        using var db = CreateContext(shape, Data["SomeNull"]);

        Assert.Throws<NativeTranslationNotSupportedException>(
            () => shape == "MathMax"
                ? db.Entities.Max(x => Math.Max(x.N!.Value, 2))
                : db.Entities.Max(x => Math.Sign(x.N!.Value)));
    }

    // A member read after a set operation needs a value in every row of every operand.
    [Fact]
    public void A_member_of_a_set_operation_declines()
    {
        using var db = CreateContext("SetMember", Data["SomeNull"]);
        var dates = db.Entities.Select(x => new { D = x.When!.Value.Date });

        Assert.Throws<NativeTranslationNotSupportedException>(() => dates.Union(dates).Max(a => a.D));
    }

    private static string Outcome(Func<object> run)
    {
        try
        {
            return run() switch
            {
                DateTime date => date.ToString("O")[..19],
                var other => other.ToString()!
            };
        }
        catch (InvalidOperationException e)
        {
            return e.Message.Contains("no elements") ? "no elements" : "threw on null";
        }
    }

    private SingleEntityDbContext<Row> CreateContext(string name, Row[] rows)
    {
        var collection = database.NewCollection<Row>(name);
        if (rows.Length > 0)
        {
            collection.Seed(rows.Select(r => new Row { When = r.When, Offset = r.Offset, N = r.N }));
        }

        return SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });
    }
}
