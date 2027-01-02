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

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Set operations and <c>Distinct</c> compare a <see cref="DateTimeOffset"/> by its instant also in an object that a row has, or in a whole group key (#746).
/// </summary>
public class SetOperationInstantInObjectTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly DateTimeOffset At = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Whole_group_keys()
    {
        using var db = CreateContext();
        var first = db.Entities.Where(o => o.Set == 1).GroupBy(o => new { o.At, o.N }).Select(g => new { K = g.Key });
        var second = db.Entities.Where(o => o.Set == 2).GroupBy(o => new { o.At, o.N }).Select(g => new { K = g.Key });

        Assert.Equal([1, 2, 3], first.Union(second).AsEnumerable().Select(r => r.K.N).Order());
        Assert.Equal([1], first.Intersect(second).AsEnumerable().Select(r => r.K.N));
        Assert.Equal([2], first.Except(second).AsEnumerable().Select(r => r.K.N));
        Assert.Equal([1, 1, 2, 3], first.Concat(second).AsEnumerable().Select(r => r.K.N).Order());
        Assert.Equal([1, 2, 3], first.Concat(second).Distinct().AsEnumerable().Select(r => r.K.N).Order());
        Assert.Equal([1, 2, 3], first.Union(second).Union(first).AsEnumerable().Select(r => r.K.N).Order());
        Assert.All(first.Union(second).AsEnumerable(), r => Assert.Equal(At, r.K.At));
    }

    [Fact]
    public void A_key_that_is_one_date_or_has_one_part()
    {
        using var db = CreateContext();
        var first = db.Entities.Where(o => o.Set == 1);
        var second = db.Entities.Where(o => o.Set == 2);

        Assert.Single(first.GroupBy(o => o.At).Select(g => new { K = g.Key }).Union(second.GroupBy(o => o.At).Select(g => new { K = g.Key })).ToList());
        Assert.Single(first.GroupBy(o => new { o.At }).Select(g => new { K = g.Key }).Union(second.GroupBy(o => new { o.At }).Select(g => new { K = g.Key })).ToList());
        Assert.Single(first.GroupBy(o => new { o.At, o.N }).Select(g => new { g.Key.At }).Distinct().ToList());
    }

    [Fact]
    public void Groups_that_have_the_same_key_after_a_Select()
    {
        using var db = CreateContext();

        // Two groups, of N 1 and 2, whose dates are the same instant.
        var rows = db.Entities.Where(o => o.Set == 1).GroupBy(o => new { P = new { o.At }, o.N }).Select(g => new { g.Key.P });

        Assert.Single(db.Entities.Where(o => o.Set == 2).Select(o => new { P = new { o.At } }).Union(rows).ToList());
        Assert.Single(rows.Union(db.Entities.Where(o => o.Set == 2).Select(o => new { P = new { o.At } })).ToList());
    }

    [Fact]
    public void Objects_in_a_row()
    {
        using var db = CreateContext();
        var first = db.Entities.Where(o => o.Set == 1).Select(o => new { P = new { o.At, o.N } });
        var second = db.Entities.Where(o => o.Set == 2).Select(o => new { P = new { o.At, o.N } });

        Assert.Equal([1, 2, 3], first.Distinct().Union(second).AsEnumerable().Select(r => r.P.N).Order());
        Assert.Equal([1, 2, 3], first.Union(second.Distinct()).AsEnumerable().Select(r => r.P.N).Order());
        Assert.Equal([1], first.Distinct().Intersect(second.Distinct()).AsEnumerable().Select(r => r.P.N));
        Assert.Equal([2], first.Distinct().Except(second).AsEnumerable().Select(r => r.P.N));
    }

    [Fact]
    public void Another_instant_stays_another_row()
    {
        using var db = CreateContext();
        var first = db.Entities.Where(o => o.Set == 1).GroupBy(o => new { o.At, o.N }).Select(g => new { K = g.Key });
        var later = db.Entities.Where(o => o.Set == 3).GroupBy(o => new { o.At, o.N }).Select(g => new { K = g.Key });

        Assert.Equal(3, first.Union(later).ToList().Count);
        Assert.Empty(first.Intersect(later).ToList());
    }

    private SingleEntityDbContext<Row> CreateContext()
    {
        var collection = database.NewCollection<Row>(prefix: Guid.NewGuid().ToString("N"));
        using (var db = Create(collection))
        {
            var other = At.ToOffset(TimeSpan.FromHours(2));
            db.AddRange(
                new Row { Id = 1, Set = 1, At = At, N = 1 }, new Row { Id = 2, Set = 1, At = other, N = 2 },
                new Row { Id = 3, Set = 2, At = other, N = 1 }, new Row { Id = 4, Set = 2, At = At, N = 3 },
                new Row { Id = 5, Set = 3, At = At.AddTicks(1), N = 1 });
            db.SaveChanges();
        }

        return Create(collection);

        static SingleEntityDbContext<Row> Create(TestCollection<Row> collection)
            => SingleEntityDbContext.Create(
                collection, optionsBuilderAction: b => b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    }

    public class Row
    {
        public int Id { get; set; }
        public int Set { get; set; }
        public DateTimeOffset At { get; set; }
        public int N { get; set; }
    }
}
