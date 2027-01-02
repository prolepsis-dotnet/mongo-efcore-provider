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
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Max</c> and <c>Min</c> of a value that is no stored property and that the driver maps to another .NET type (#736). Each result is compared with the same
/// query over objects.
/// </summary>
public class AggregateOfDateValueTests(AggregateOfDateValueTests.Fixture fixture) : IClassFixture<AggregateOfDateValueTests.Fixture>
{
    private static readonly DateOnly Day = new(2027, 1, 2);
    private static readonly TimeOnly Time = new(6, 30);

    private static readonly Dictionary<string, Func<IQueryable<Row>, object?>> Queries = new()
    {
        ["Max_UtcDateTime"] = q => q.Max(x => x.Sent.UtcDateTime),
        ["Min_UtcDateTime"] = q => q.Min(x => x.Sent.UtcDateTime),
        ["Max_nullable_UtcDateTime"] = q => q.Max(x => (DateTime?)x.Sent.UtcDateTime),
        ["Max_UtcDateTime_of_a_nullable"] = q => q.Max(x => x.Read == null ? (DateTime?)null : x.Read.Value.UtcDateTime),
        ["Max_DateTimeOffset"] = q => q.Max(x => x.Sent),
        ["Select_DateOnly_Max"] = q => q.Select(x => x.Day ?? Day).Max(),
        ["Select_DateOnly_Min"] = q => q.Select(x => x.Day ?? Day).Min(),
        ["Max_DateOnly"] = q => q.Max(x => x.Day ?? Day),
        ["Max_DateOnly_of_a_choice"] = q => q.Max(x => x.Id > 1 ? x.Day : Day),
        ["Max_nullable_DateOnly"] = q => q.Max(x => x.Day),
        ["Select_TimeOnly_Max"] = q => q.Select(x => x.Time ?? Time).Max(),
        ["Min_TimeOnly"] = q => q.Min(x => x.Time ?? Time),
        ["Max_TimeOnly_of_a_choice"] = q => q.Max(x => x.Id > 1 ? x.Time : Time),
        ["Max_nullable_DateOnly_of_no_rows"] = q => q.Where(x => x.Id > 9).Max(x => x.Id > 1 ? x.Day : Day),
    };

    public static TheoryData<string> Cases
    {
        get
        {
            var cases = new TheoryData<string>();
            foreach (var name in Queries.Keys)
            {
                cases.Add(name);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Gives_what_LINQ_to_objects_gives(string name)
    {
        using var db = fixture.Create();
        var expected = Queries[name](Fixture.Rows.AsQueryable());
        var actual = Queries[name](db.Rows);
        Assert.Equal(expected, actual);
        if (expected is DateTime { Kind: var kind })
            Assert.Equal(kind, Assert.IsType<DateTime>(actual).Kind);
    }

    public class Row
    {
        public int Id { get; set; }
        public DateTimeOffset Sent { get; set; }
        public DateTimeOffset? Read { get; set; }
        public DateOnly? Day { get; set; }
        public TimeOnly? Time { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Row> Rows { get; set; } = null!;
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Row> Rows =>
        [
            new() { Id = 1, Sent = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero), Day = new(2027, 1, 5), Time = new(5, 0) },
            new() { Id = 2, Sent = new(2027, 1, 1, 13, 0, 0, TimeSpan.FromHours(5)), Read = new(2027, 1, 3, 0, 0, 0, TimeSpan.FromHours(2)), Time = new(7, 15) },
            new() { Id = 3, Sent = new(2027, 1, 1, 11, 0, 0, TimeSpan.FromHours(-3)), Day = new(2026, 12, 31) }
        ];

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create();
            db.AddRange(Rows);
            await db.SaveChangesAsync();
        }

        public Db Create()
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
