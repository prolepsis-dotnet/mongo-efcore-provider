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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A count compared with a value that can be null (#371, #365). C# answers false, and true under <c>!</c>. The driver's LINQ provider
/// orders null below every number, so each of these has to be answered natively.
/// </summary>
public class NativeCountComparedWithNullTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Doc
    {
        public int Id { get; set; }
        public int? Limit { get; set; }
        public List<int> Nums { get; set; } = [];
        public List<Item> Items { get; set; } = [];
    }

    public class Item
    {
        public int V { get; set; }
        public List<Sub> Subs { get; set; } = [];
    }

    public class Sub
    {
        public int V { get; set; }
    }

    private static readonly int? NoLimit = null;
    private static readonly int? One = 1;

    private static readonly Dictionary<string, Expression<Func<Doc, bool>>> Predicates = new()
    {
        ["Count > null"] = d => d.Items.Count > NoLimit,
        ["!(Count > null)"] = d => !(d.Items.Count > NoLimit),
        ["!(Count <= null)"] = d => !(d.Items.Count <= NoLimit),
        ["!(Count > one)"] = d => !(d.Items.Count > One),
        ["!(LongCount > null)"] = d => !(d.Items.LongCount() > NoLimit),
        ["!(Count > Limit)"] = d => !(d.Items.Count > d.Limit),
        ["!(Count >= Limit)"] = d => !(d.Items.Count >= d.Limit),
        ["!(Count < Limit)"] = d => !(d.Items.Count < d.Limit),
        ["!(Limit < Count)"] = d => !(d.Limit < d.Items.Count),
        ["!(Count > Limit && Count > 0)"] = d => !(d.Items.Count > d.Limit && d.Items.Count > 0),
        ["!(Count + 1 > Limit)"] = d => !(d.Items.Count + 1 > d.Limit),
        ["!(Count(pred) > null)"] = d => !(d.Items.Count(i => i.V >= 0) > NoLimit),
        ["!(Nums.Count > Limit)"] = d => !(d.Nums.Count > d.Limit),
        ["Any(Count > Limit)"] = d => d.Items.Any(i => i.Subs.Count > d.Limit),
        ["!Any(Count > Limit)"] = d => !d.Items.Any(i => i.Subs.Count > d.Limit),
        ["!Any(Count >= Limit)"] = d => !d.Items.Any(i => i.Subs.Count >= d.Limit),
        ["!Any(Count < Limit)"] = d => !d.Items.Any(i => i.Subs.Count < d.Limit),
        ["!Any(Count <= Limit)"] = d => !d.Items.Any(i => i.Subs.Count <= d.Limit),
        ["All(!(Count > Limit))"] = d => d.Items.All(i => !(i.Subs.Count > d.Limit)),
        ["!All(Count > Limit)"] = d => !d.Items.All(i => i.Subs.Count > d.Limit),
        ["!Any(Count > Limit && V >= 0)"] = d => !d.Items.Any(i => i.Subs.Count > d.Limit && i.V >= 0),
        ["Any(Count > null)"] = d => d.Items.Any(i => i.Subs.Count > NoLimit),
        ["!Any(Count > null)"] = d => !d.Items.Any(i => i.Subs.Count > NoLimit),
        ["Any(Count > one)"] = d => d.Items.Any(i => i.Subs.Count > One),
        ["!Any(Count > one)"] = d => !d.Items.Any(i => i.Subs.Count > One),
        ["All(Count > null)"] = d => d.Items.All(i => i.Subs.Count > NoLimit),
        ["All(Count <= null)"] = d => d.Items.All(i => i.Subs.Count <= NoLimit),
        ["!All(Count > null)"] = d => !d.Items.All(i => i.Subs.Count > NoLimit),
        ["Any(Count == null)"] = d => d.Items.Any(i => i.Subs.Count == NoLimit),
        ["Any(Count > null && V >= 0)"] = d => d.Items.Any(i => i.Subs.Count > NoLimit && i.V >= 0),
        ["Any(Count > null || V > 0)"] = d => d.Items.Any(i => i.Subs.Count > NoLimit || i.V > 0),
        ["Any(Count + 1 > null)"] = d => d.Items.Any(i => i.Subs.Count + 1 > NoLimit),
        ["!Any(Count + 1 > null)"] = d => !d.Items.Any(i => i.Subs.Count + 1 > NoLimit),
        ["Any(Count(pred) > null)"] = d => d.Items.Any(i => i.Subs.Count(s => s.V >= 0) > NoLimit),
        ["!Any(Count(pred) > null)"] = d => !d.Items.Any(i => i.Subs.Count(s => s.V >= 0) > NoLimit),
        ["Count(Count > null) > 0"] = d => d.Items.Count(i => i.Subs.Count > NoLimit) > 0,
        ["(Count > null) == false"] = d => (d.Items.Count > NoLimit) == false,
    };

    public static TheoryData<string> PredicateNames() => new(Predicates.Keys);

    [Theory]
    [MemberData(nameof(PredicateNames))]
    public void Result_equals_the_in_memory_result(string name)
    {
        var predicate = Predicates[name];
        var (collection, data) = Seed(name);
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);

        var actual = db.Entities.AsNoTracking().Where(predicate).Select(d => d.Id).ToList();

        Assert.Equal(data.Where(predicate.Compile()).Select(d => d.Id).Order(), actual.Order());
    }

    [Fact]
    public void All_over_the_query_with_a_count_compared_with_null()
    {
        var (collection, _) = Seed(nameof(All_over_the_query_with_a_count_compared_with_null));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);

        Assert.False(db.Entities.All(d => d.Items.Count > NoLimit));
        Assert.True(db.Entities.All(d => !(d.Items.Count > NoLimit)));
        Assert.False(db.Entities.All(d => d.Items.Count + 1 > NoLimit));
        Assert.True(db.Entities.All(d => !(d.Items.Count + 1 > NoLimit)));
        Assert.True(db.Entities.All(d => !(d.Items.Count(i => i.V >= 0) > NoLimit)));
        Assert.True(db.Entities.All(d => !(d.Items.Count > NoLimit) && d.Id > 0));
    }

#if !EF8
    [Theory]
    [InlineData("Count > null")]
    [InlineData("!(Count >= Limit)")]
    [InlineData("!Any(Count > Limit)")]
    [InlineData("Any(Count > null)")]
    [InlineData("!All(Count > null)")]
    public void ExecuteDelete_deletes_what_the_filter_matches(string name)
    {
        var predicate = Predicates[name];
        var (collection, data) = Seed(name);

        using (var db = CreateContext(collection, MongoQueryProvider.NativeOnly))
        {
            db.Entities.Where(predicate).ExecuteDelete();
        }

        using (var db = CreateContext(collection, MongoQueryProvider.NativeOnly))
        {
            var remaining = db.Entities.AsNoTracking().Select(d => d.Id).ToList();
            var matches = predicate.Compile();
            Assert.Equal(data.Where(d => !matches(d)).Select(d => d.Id).Order(), remaining.Order());
        }
    }
#endif

    private (TestCollection<Doc> Collection, List<Doc> Data) Seed(string name)
    {
        var collection = database.NewCollection<Doc>("count", name, Guid.NewGuid().ToString("N")[..8]);
        var data = new List<Doc>();
        var id = 0;
        foreach (var limit in new int?[] { null, 0, 1, 5 })
        foreach (var n in new[] { 0, 1, 2 })
            data.Add(new Doc
            {
                Id = ++id,
                Limit = limit,
                Nums = Enumerable.Range(0, n).ToList(),
                Items = Enumerable.Range(0, n)
                    .Select(k => new Item { V = k, Subs = Enumerable.Range(0, n).Select(j => new Sub { V = j }).ToList() })
                    .ToList()
            });

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        db.Entities.AddRange(data);
        db.SaveChanges();
        return (collection, data);
    }

    private static SingleEntityDbContext<Doc> CreateContext(TestCollection<Doc> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: b => b.Entity<Doc>().OwnsMany(x => x.Items, i => i.OwnsMany(x => x.Subs)),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });
}
