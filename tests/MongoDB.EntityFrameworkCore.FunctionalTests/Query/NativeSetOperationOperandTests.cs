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
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// The operands of a set operation over projections: joined, grouped with a filter, a sort or paging, or a set operation again. Each pair is
/// combined by all four operators in both orders, and compared with what LINQ to objects makes of the results that each operand gives alone.
/// </summary>
public class NativeSetOperationOperandTests(NativeSetOperationOperandTests.Fixture fixture)
    : IClassFixture<NativeSetOperationOperandTests.Fixture>
{
    private static readonly Dictionary<string, Action<NativeSetOperationOperandTests>> Cases = new()
    {
        // Grouped operands with a filter, sort or paging.
        ["grouped having"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Tag).Where(g => g.Count() >= 2).Select(g => new { K = g.Key, N = g.Count() }),
            s => s.Orders.Select(o => new { K = o.Tag, N = o.Total })),
        ["grouped sorted"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Tag).OrderBy(g => g.Key).Select(g => new { K = g.Key, N = g.Count() }),
            s => s.Orders.Select(o => new { K = o.Tag, N = o.Total })),
        ["grouped skip take"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Total).OrderBy(g => g.Key).Skip(1).Take(2).Select(g => new { K = g.Key, N = g.Count() }),
            s => s.Orders.Select(o => new { K = o.Total, N = o.Id })),
        ["grouped having, sum not projected"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Tag).Where(g => g.Sum(o => o.Total) > 12).Select(g => new { K = g.Key }),
            s => s.Orders.Select(o => new { K = o.Tag })),
        ["both grouped having"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Tag).Where(g => g.Count() >= 2).Select(g => new { K = g.Key, N = g.Count() }),
            s => s.Orders.GroupBy(o => o.Tag).Where(g => g.Count() < 2).Select(g => new { K = g.Key, N = g.Count() })),
        ["grouped having bare"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Total).Where(g => g.Count() >= 2).Select(g => g.Key),
            s => s.Orders.Select(o => o.Id)),
        ["grouped having bare count"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Total).Where(g => g.Key > 5).Select(g => g.Count()),
            s => s.Orders.Select(o => o.Id)),
        ["grouped having, where after select"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Tag).Where(g => g.Count() >= 1).Select(g => new { K = g.Key, N = g.Count() }).Where(x => x.N > 1),
            s => s.Orders.Select(o => new { K = o.Tag, N = o.Total })),
        ["grouped having, tail"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Tag).Where(g => g.Count() >= 2).Select(g => new { K = g.Key, N = g.Count() }),
            s => s.Orders.Select(o => new { K = o.Tag, N = o.Total }),
            q => q.Where(x => x.N > 1).OrderBy(x => x.N).ThenBy(x => x.K).Skip(1).Take(2).ToList()),
        ["grouped having, grouped after"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Tag).Where(g => g.Count() >= 2).Select(g => new { K = g.Key, N = g.Count() }),
            s => s.Orders.Select(o => new { K = o.Tag, N = o.Total }),
            q => q.GroupBy(x => x.K).Select(g => new { g.Key, S = g.Sum(x => x.N) }).ToList()),
        ["grouped paged by count"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Tag).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(1).Select(g => new { K = g.Key, N = g.Count() }),
            s => s.Orders.Select(o => new { K = o.Tag, N = o.Total })),
        ["distinct filtered, other alias"] = t => t.Pair(
            s => s.Orders.Select(o => o.Total).Distinct().Where(v => v > 5),
            s => s.Orders.Select(o => o.Id)),
        ["distinct paged, other alias"] = t => t.Pair(
            s => s.Orders.Select(o => o.Total).Distinct().OrderBy(v => v).Take(2),
            s => s.Orders.Select(o => o.Id)),
        ["required and nullable"] = t => t.Pair(
            s => s.Owners.Select(o => new { N = o.Name }),
            s => s.Orders.Select(o => new { N = o.Tag })),
        ["required and nullable bare"] = t => t.Pair(
            s => s.Owners.Select(o => o.Name),
            s => s.Orders.Select(o => o.Tag)),
        ["required and nullable, distinct"] = t => t.Pair(
            s => s.Owners.Select(o => new { N = o.Name }).Distinct(),
            s => s.Orders.Select(o => new { N = o.Tag })),
        ["required and nullable, grouped"] = t => t.Pair(
            s => s.Owners.GroupBy(o => o.Name).Select(g => new { N = g.Key }),
            s => s.Orders.Select(o => new { N = o.Tag })),
        ["required and nullable number"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = (int?)o.OwnerId }),
            s => s.Orders.Select(o => new { N = o.ReviewerId })),
        ["required and joined number"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = (int?)o.OwnerId }),
            s => s.Orders.Select(o => new { N = (int?)o.Reviewer!.Id })),
        ["nested required and nullable"] = t => t.Pair(
            s => s.Owners.Select(o => new { M = new { N = o.Name } }),
            s => s.Orders.Select(o => new { M = new { N = o.Tag } })),
        ["nested required and joined"] = t => t.Pair(
            s => s.Owners.Select(o => new { M = new { N = o.Name } }),
            s => s.Orders.Select(o => new { M = new { N = o.Reviewer!.Name } })),
        ["joined optional int, nullable"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = (int?)o.Total }),
            s => s.Orders.Select(o => new { N = (int?)o.Reviewer!.Id })),
        ["joined required int"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Total }),
            s => s.Orders.Select(o => new { N = o.Owner!.Id })),
        ["joined length"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Total }),
            s => s.Orders.Select(o => new { N = o.Owner!.Name.Length })),
        ["joined nullable foreign key"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.ReviewerId }),
            s => s.Orders.Select(o => new { N = o.Owner!.RegionId })),
        ["joined, first"] = t => t.Pair(
            s => s.Owners.Select(o => new { N = o.Name }),
            s => s.Orders.Select(o => new { N = o.Reviewer!.Name }),
            q => new object?[] { q.OrderBy(x => x.N).First() }),
        ["joined, filtered null"] = t => t.Pair(
            s => s.Owners.Select(o => new { N = o.Name }),
            s => s.Orders.Select(o => new { N = o.Reviewer!.Name }),
            q => q.Where(x => x.N == null).ToList()),
        ["joined, sorted"] = t => t.Pair(
            s => s.Owners.Select(o => new { N = o.Name }),
            s => s.Orders.Select(o => new { N = o.Reviewer!.Name }),
            q => q.OrderBy(x => x.N).ToList(), sort: false),
        ["joined, distinct after"] = t => t.Pair(
            s => s.Owners.Select(o => new { N = o.Name }),
            s => s.Orders.Select(o => new { N = o.Reviewer!.Name }),
            q => q.Distinct().ToList()),
        ["joined, grouped after"] = t => t.Pair(
            s => s.Owners.Select(o => new { N = o.Name }),
            s => s.Orders.Select(o => new { N = o.Reviewer!.Name }),
            q => q.GroupBy(x => x.N).Select(g => new { g.Key, C = g.Count() }).ToList()),
        ["joined, count after"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Total }),
            s => s.Orders.Select(o => new { N = o.Owner!.Id }),
            q => new object?[] { q.Count() }),
        ["distinct sorted, other alias, tail"] = t => t.Pair(
            s => s.Orders.Select(o => o.Total).Distinct().OrderBy(v => v).Skip(1),
            s => s.Orders.Select(o => o.Id),
            q => q.Where(v => v > 2).OrderBy(v => v).Take(3).ToList().Select(v => (object?)v), sort: false),
        ["distinct filtered, id and number"] = t => t.Pair(
            s => s.Orders.Select(o => o.Id).Distinct().Where(v => v > 2),
            s => s.Orders.Select(o => o.Total)),
        ["distinct filtered twice"] = t => t.Pair(
            s => s.Orders.Select(o => o.Id).Distinct().Where(v => v > 2),
            s => s.Orders.Select(o => o.Total).Distinct().Where(v => v < 5)),
        ["grouped filtered, other alias"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Tag).Select(g => g.Count()).Where(v => v > 1),
            s => s.Orders.Select(o => o.Id)),
        ["nested filtered aliases"] = t => t.Three(
            s => s.Orders.Select(o => o.Total),
            s => s.Orders.Select(o => o.Id).Distinct().Where(v => v > 2),
            s => s.Orders.Select(o => o.OwnerId).Distinct().OrderBy(v => v).Take(2)),
        ["nested joined aliases"] = t => t.Three(
            s => s.Orders.Select(o => o.Tag),
            s => s.Orders.Select(o => o.Owner!.Name),
            s => s.Orders.Select(o => o.Reviewer!.Region!.Name).Distinct()),
        ["owned required text"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Box!.Label }),
            s => s.Orders.Select(o => new { N = o.Tag })),
        ["owned required text, distinct"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Box!.Label }).Distinct(),
            s => s.Orders.Select(o => new { N = o.Tag })),
        ["owned nullable number, distinct"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = (int?)o.Box!.Size }).Distinct(),
            s => s.Orders.Select(o => new { N = o.ReviewerId })),
        ["joined nullable number, distinct"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = (int?)o.Reviewer!.Id }).Distinct(),
            s => s.Orders.Select(o => new { N = o.ReviewerId })),
        ["joined conditional, distinct"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Reviewer!.Id > 1 ? o.Reviewer.Name : "none" }).Distinct(),
            s => s.Orders.Select(o => new { N = o.Tag })),
        ["joined text distinct both"] = t => t.Pair(
            s => s.Orders.Select(o => o.Reviewer!.Name).Distinct(),
            s => s.Orders.Select(o => o.Reviewer!.Region!.Name).Distinct()),
        ["joined text distinct, filtered"] = t => t.Pair(
            s => s.Orders.Select(o => o.Reviewer!.Name).Distinct().Where(n => n != "Bob"),
            s => s.Orders.Select(o => o.Tag)),
        ["joined text distinct, sorted"] = t => t.Pair(
            s => s.Orders.Select(o => o.Reviewer!.Name).Distinct().OrderBy(n => n).Take(2),
            s => s.Orders.Select(o => o.Tag)),
        // Joins: one level, two levels, either side.
        ["join 1"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Name }),
            s => s.Owners.Select(o => new { N = o.Name })),
        ["join 1 optional"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Reviewer!.Name }),
            s => s.Owners.Select(o => new { N = o.Name })),
        ["join 1 filtered"] = t => t.Pair(
            s => s.Orders.Where(o => o.Owner!.Name == "Alice").Select(o => new { N = o.Total }),
            s => s.Orders.Select(o => new { N = o.Id })),
        ["join 1 filtered optional"] = t => t.Pair(
            s => s.Orders.Where(o => o.Reviewer!.Name == "Bob").Select(o => new { N = o.Total }),
            s => s.Orders.Select(o => new { N = o.Id })),
        ["join 1 is null"] = t => t.Pair(
            s => s.Orders.Where(o => o.Reviewer == null).Select(o => new { N = o.Total }),
            s => s.Orders.Select(o => new { N = o.Id })),
        ["join 2 siblings"] = t => t.Pair(
            s => s.Orders.Where(o => o.Owner!.Name == "Alice" && o.Reviewer!.Name == "Bob").Select(o => new { N = o.Total }),
            s => s.Orders.Select(o => new { N = o.Id })),
        ["join 2 siblings projected"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Name, M = o.Reviewer!.Name }),
            s => s.Owners.Select(o => new { N = o.Name, M = o.Name })),
        ["join 2 chain projected"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Region!.Name }),
            s => s.Regions.Select(r => new { N = r.Name })),
        ["join 2 chain filtered"] = t => t.Pair(
            s => s.Orders.Where(o => o.Owner!.Region!.Name == "West").Select(o => new { N = o.Total }),
            s => s.Orders.Select(o => new { N = o.Id })),
        ["join 2 chain sorted paged"] = t => t.Pair(
            s => s.Orders.OrderBy(o => o.Owner!.Region!.Name).ThenBy(o => o.Id).Skip(1).Take(3).Select(o => new { N = o.Id, M = o.Owner!.Region!.Name }),
            s => s.Orders.Select(o => new { N = o.Total, M = o.Tag })),
        ["join both sides"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Name }),
            s => s.Orders.Select(o => new { N = o.Reviewer!.Name })),
        ["join both sides 2"] = t => t.Pair(
            s => s.Orders.Where(o => o.Owner!.Name == "Alice").Select(o => new { N = o.Owner!.Region!.Name }),
            s => s.Orders.Where(o => o.Reviewer!.Name == "Bob").Select(o => new { N = o.Reviewer!.Region!.Name })),
        ["join bare"] = t => t.Pair(
            s => s.Orders.Select(o => o.Owner!.Name),
            s => s.Owners.Select(o => o.Name)),
        ["join bare 2"] = t => t.Pair(
            s => s.Orders.Select(o => o.Owner!.Region!.Name),
            s => s.Regions.Select(o => o.Name)),
        ["join tag"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Name, K = "a" }),
            s => s.Orders.Select(o => new { N = o.Tag, K = "b" })),
        ["join 2 tag"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Region!.Name, K = "a" }),
            s => s.Orders.Select(o => new { N = o.Tag, K = "b" })),
        ["explicit join"] = t => t.Pair(
            s => s.Orders.Join(s.Owners, o => o.OwnerId, w => w.Id, (o, w) => new { o.Total, w.Name }),
            s => s.Orders.Select(o => new { o.Total, Name = o.Tag })),
        ["explicit join 2"] = t => t.Pair(
            s => s.Orders.Join(s.Owners, o => o.OwnerId, w => w.Id, (o, w) => new { o, w }).Join(s.Regions, x => x.w.RegionId, r => r.Id, (x, r) => new { x.o.Total, r.Name }),
            s => s.Orders.Select(o => new { o.Total, Name = o.Tag })),
        ["join distinct"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Name }).Distinct(),
            s => s.Owners.Select(o => new { N = o.Name })),
        ["join distinct bare"] = t => t.Pair(
            s => s.Orders.Select(o => o.Owner!.Name).Distinct(),
            s => s.Owners.Select(o => o.Name)),
        ["join 2 distinct"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Region!.Name }).Distinct(),
            s => s.Owners.Select(o => new { N = o.Name })),
        ["join filtered distinct"] = t => t.Pair(
            s => s.Orders.Where(o => o.Owner!.Name == "Alice").Select(o => new { N = o.Total }).Distinct(),
            s => s.Orders.Select(o => new { N = o.Id })),
        ["join distinct filtered"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Name }).Distinct().Where(x => x.N != "Bob"),
            s => s.Owners.Select(o => new { N = o.Name })),
        ["join grouped"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Owner!.Name).Select(g => new { g.Key, N = g.Count() }),
            s => s.Orders.Select(o => new { Key = o.Tag, N = o.Total })),
        ["join grouped having"] = t => t.Pair(
            s => s.Orders.GroupBy(o => o.Owner!.Name).Where(g => g.Count() > 1).Select(g => new { g.Key, N = g.Count() }),
            s => s.Orders.Select(o => new { Key = o.Tag, N = o.Total })),
        ["join tail"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Name, o.Total }),
            s => s.Orders.Select(o => new { N = o.Tag, Total = o.Id }),
            q => q.Where(x => x.Total > 1).OrderBy(x => x.N).ThenBy(x => x.Total).Take(3).ToList()),
        ["join 2 tail"] = t => t.Pair(
            s => s.Orders.Select(o => new { N = o.Owner!.Region!.Name, o.Total }),
            s => s.Orders.Select(o => new { N = o.Tag, Total = o.Id }),
            q => q.GroupBy(x => x.N).Select(g => new { g.Key, S = g.Sum(x => x.Total) }).ToList()),
        // What a collection navigation's lookup gives.
        ["projected count filter"] = t => t.Pair(
            s => s.Owners.Where(o => o.Orders.Count > 1).Select(o => new { o.Name }),
            s => s.Owners.Where(o => o.Name == "Zed").Select(o => new { o.Name })),
        ["projected count sort"] = t => t.Pair(
            s => s.Owners.OrderByDescending(o => o.Orders.Count).ThenBy(o => o.Id).Take(2).Select(o => new { o.Name }),
            s => s.Owners.Select(o => new { o.Name })),
        ["projected count"] = t => t.Pair(
            s => s.Owners.Select(o => new { o.Name, N = o.Orders.Count }),
            s => s.Owners.Select(o => new { o.Name, N = o.Id })),
        ["projected any"] = t => t.Pair(
            s => s.Owners.Where(o => o.Orders.Any(x => x.Total > 5)).Select(o => new { o.Name }),
            s => s.Owners.Select(o => new { o.Name })),
        ["projected sum"] = t => t.Pair(
            s => s.Owners.Select(o => new { o.Name, N = o.Orders.Sum(x => x.Total) }),
            s => s.Owners.Select(o => new { o.Name, N = o.Id })),
        // Nested set operations.
        ["right-nested bare computed"] = t => t.Three(
            s => s.Orders.Select(o => o.Total),
            s => s.Orders.Select(o => o.Id * 2),
            s => s.Orders.Select(o => o.Total + 1)),
        ["right-nested bare computed, columns"] = t => t.Three(
            s => s.Orders.Select(o => o.Total * 2),
            s => s.Orders.Select(o => o.Id),
            s => s.Orders.Select(o => o.OwnerId)),
        ["right-nested bare, other alias"] = t => t.Three(
            s => s.Orders.Select(o => o.Total),
            s => s.Orders.Select(o => o.Id),
            s => s.Orders.Select(o => o.OwnerId)),
        ["right-nested bare, grouped"] = t => t.Three(
            s => s.Orders.Select(o => o.Total),
            s => s.Orders.GroupBy(o => o.Tag).Select(g => g.Count()),
            s => s.Orders.Select(o => o.OwnerId).Distinct()),
        ["right-nested bare, tail"] = t => t.Three(
            s => s.Orders.Select(o => o.Total),
            s => s.Orders.Select(o => o.Id * 2),
            s => s.Orders.Select(o => o.Total + 1),
            q => q.Where(v => v > 3).OrderBy(v => v).Take(4).ToList().Select(v => (object?)v)),
        ["nested grouped having"] = t => t.Three(
            s => s.Orders.GroupBy(o => o.Tag).Where(g => g.Count() >= 2).Select(g => new { K = g.Key, N = g.Count() }),
            s => s.Orders.Select(o => new { K = o.Tag, N = o.Total }),
            s => s.Orders.GroupBy(o => o.Tag).OrderBy(g => g.Key).Take(1).Select(g => new { K = g.Key, N = g.Count() })),
        ["nested joins"] = t => t.Three(
            s => s.Orders.Select(o => new { N = o.Owner!.Name }),
            s => s.Orders.Select(o => new { N = o.Reviewer!.Name }),
            s => s.Orders.Select(o => new { N = o.Owner!.Region!.Name })),
    };

    public static IEnumerable<object[]> CaseNames
        => Cases.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Combines_the_rows_of_the_operands(string name)
        => Cases[name](this);

    // Over objects each of these throws, because two orders have no reviewer. A row of either operand is read as the first one's are.
    [Fact]
    public void A_null_behind_a_non_nullable_type_throws()
    {
        Throws(s => s.Orders.Select(o => new { N = o.Total }), s => s.Orders.Select(o => new { N = o.Reviewer!.Id }));
        Throws(s => s.Orders.Select(o => new { N = 5 }), s => s.Orders.Select(o => new { N = o.Reviewer!.Id }));
        Throws(s => s.Orders.Select(o => 5), s => s.Orders.Select(o => o.Reviewer!.Id));
        Throws(s => s.Orders.Select(o => new { N = o.Total * 2 }), s => s.Orders.Select(o => new { N = o.Reviewer!.Id }).Distinct());
        Throws(s => s.Orders.GroupBy(o => o.Tag).Select(g => new { N = g.Count() }), s => s.Orders.Select(o => new { N = o.Reviewer!.Id }));
        Throws(s => s.Orders.Select(o => new { N = o.Flag }), s => s.Orders.Select(o => new { N = o.Reviewer!.Flag }));

        void Throws<T>(Func<Context, IQueryable<T>> a, Func<Context, IQueryable<T>> b)
        {
            using var db = fixture.CreateContext();
            Assert.IsNotType<NativeTranslationNotSupportedException>(Assert.Throws<InvalidOperationException>(() => a(db).Concat(b(db)).ToList()));
            Assert.IsNotType<NativeTranslationNotSupportedException>(Assert.Throws<InvalidOperationException>(() => b(db).Union(a(db)).ToList()));

            // The result would not have the row that can't be read.
            AssertNotTranslated(() => a(db).Intersect(b(db)).ToList());
            AssertNotTranslated(() => a(db).Except(b(db)).ToList());
        }
    }

    // The root has the joined documents in it, and a joined entity is known by its join, so the server would compare something else.
    [Fact]
    public void An_entity_in_the_rows_of_a_joined_operand_is_refused()
    {
        using var db = fixture.CreateContext();

        Refused(
            db.Orders.Select(o => new { W = o.Owner, V = o.Reviewer }), db.Orders.Select(o => new { W = o.Reviewer, V = o.Owner }));
        Refused(
            db.Orders.Where(o => o.Owner!.Name == "Alice").Select(o => new { E = o, N = o.Id }), db.Orders.Select(o => new { E = o, N = o.Id }));
        Refused(
            db.Orders.Where(o => o.Owner!.Name == "Alice").Select(o => new { E = o, N = o.Id }).Distinct(),
            db.Orders.Select(o => new { E = o, N = o.Id }));
        Refused(
            db.Owners.Where(o => o.Orders.Count > 1).Select(o => new { E = o, o.Name }), db.Owners.Select(o => new { E = o, o.Name }));

        static void Refused<T>(IQueryable<T> a, IQueryable<T> b)
        {
            AssertNotTranslated(() => a.Union(b).Count());
            AssertNotTranslated(() => b.Union(a).Count());
            AssertNotTranslated(() => a.Except(b).Count());
            AssertNotTranslated(() => b.Intersect(a).Count());
        }
    }

    // Intersect and Except are refused by EF Core's own exception.
    private static void AssertNotTranslated(Action query)
        => Assert.Contains("could not be translated", Assert.ThrowsAny<InvalidOperationException>(query).Message);

    // A required value that is null in the document stays an error where no operand can give null.
    [Fact]
    public void A_null_for_a_required_property_throws_unless_an_operand_can_give_one()
    {
        fixture.OpenCollection("Broken").Insert(new BsonDocument { { "_id", 1 }, { "Name", BsonNull.Value } });
        using var db = fixture.CreateContext();

        Assert.Throws<InvalidOperationException>(
            () => db.Broken.Select(o => new { N = o.Name }).Concat(db.Owners.Select(o => new { N = o.Name })).ToList());
    }

    // Ticks beside text.
    [Fact]
    public void A_time_of_day_beside_a_time_span_is_refused()
    {
        using var db = fixture.CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Orders.Select(o => o.Span).Concat(db.Orders.Select(o => o.When.TimeOfDay)).ToList());
    }

    private void Pair<T>(
        Func<Context, IQueryable<T>> a, Func<Context, IQueryable<T>> b, Func<IQueryable<T>, IEnumerable<object?>>? tail = null, bool sort = true)
    {
        foreach (var (name, combine) in Operators<T>())
        {
            Check(name, s => combine(a(s), b(s)), () => combine(Alone(a), Alone(b)), tail, sort);
            Check(name + ", swapped", s => combine(b(s), a(s)), () => combine(Alone(b), Alone(a)), tail, sort);
        }
    }

    // Nested to the left and to the right.
    private void Three<T>(
        Func<Context, IQueryable<T>> a, Func<Context, IQueryable<T>> b, Func<Context, IQueryable<T>> c,
        Func<IQueryable<T>, IEnumerable<object?>>? tail = null)
    {
        foreach (var (name1, first) in Operators<T>())
        {
            foreach (var (name2, second) in Operators<T>())
            {
                Check($"(a {name1} b) {name2} c", s => second(first(a(s), b(s)), c(s)), () => second(first(Alone(a), Alone(b)), Alone(c)), tail);
                Check($"a {name1} (b {name2} c)", s => first(a(s), second(b(s), c(s))), () => first(Alone(a), second(Alone(b), Alone(c))), tail);
            }
        }
    }

    private static (string Name, Func<IQueryable<T>, IQueryable<T>, IQueryable<T>> Combine)[] Operators<T>()
        =>
        [
            ("Concat", (x, y) => x.Concat(y)), ("Union", (x, y) => x.Union(y)),
            ("Intersect", (x, y) => x.Intersect(y)), ("Except", (x, y) => x.Except(y))
        ];

    private IQueryable<T> Alone<T>(Func<Context, IQueryable<T>> operand)
    {
        using var db = fixture.CreateContext();
        return operand(db).ToList().AsQueryable();
    }

    private void Check<T>(
        string name, Func<Context, IQueryable<T>> query, Func<IQueryable<T>> expected, Func<IQueryable<T>, IEnumerable<object?>>? tail,
        bool sort = true)
    {
        using var db = fixture.CreateContext();
        Assert.Equal(name + ": " + Text(expected()), name + ": " + Text(query(db)));

        string Text(IQueryable<T> rows)
        {
            var texts = (tail is null ? rows.ToList().Cast<object?>() : tail(rows)).ToList().Select(row => row?.ToString() ?? "null");
            return string.Join(" ", sort ? texts.OrderBy(text => text, StringComparer.Ordinal) : texts);
        }
    }

    public class Region
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Owner
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int? RegionId { get; set; }
        public Region? Region { get; set; }
        public List<Order> Orders { get; set; } = [];
        public bool Flag { get; set; }
    }

    public class Box
    {
        public string Label { get; set; } = "";
        public int Size { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public int OwnerId { get; set; }
        public Owner? Owner { get; set; }
        public int? ReviewerId { get; set; }
        public Owner? Reviewer { get; set; }
        public int Total { get; set; }
        public bool Flag { get; set; }

        // Can be null (see OnModelCreating). Declared so that the projections of two operands have one type.
        public string Tag { get; set; } = null!;

        public Box? Box { get; set; }
        public TimeSpan Span { get; set; }
        public DateTime When { get; set; }
    }

    public class Broken
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Region> Regions => Set<Region>();
        public DbSet<Owner> Owners => Set<Owner>();
        public DbSet<Order> Orders => Set<Order>();
        public DbSet<Broken> Broken => Set<Broken>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>().Property(o => o.Tag).IsRequired(false);
            modelBuilder.Entity<Order>().OwnsOne(o => o.Box);
            modelBuilder.Entity<Order>().HasOne(o => o.Owner).WithMany(o => o.Orders).HasForeignKey(o => o.OwnerId).IsRequired();
            modelBuilder.Entity<Order>().HasOne(o => o.Reviewer).WithMany().HasForeignKey(o => o.ReviewerId);
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            await using (var db = CreateContext())
            {
                db.AddRange(new Region { Id = 1, Name = "West" }, new Region { Id = 2, Name = "East" });
                db.AddRange(
                    new Owner { Id = 1, Name = "Alice", RegionId = 1 }, new Owner { Id = 2, Name = "Bob", RegionId = 2 },
                    new Owner { Id = 3, Name = "Carol" }, new Owner { Id = 4, Name = "Zed", RegionId = 1 });
                db.AddRange(
                    new Order { Id = 1, OwnerId = 1, ReviewerId = 2, Total = 10, Tag = "x", Box = new() { Label = "x", Size = 2 } },
                    new Order { Id = 2, OwnerId = 1, Total = 3, Tag = "x" },
                    new Order { Id = 3, OwnerId = 2, ReviewerId = 1, Total = 10, Tag = "y" },
                    new Order { Id = 4, OwnerId = 3, ReviewerId = 2, Total = 4, Box = new() { Label = "b", Size = 7 } },
                    new Order { Id = 5, OwnerId = 1, ReviewerId = 3, Total = 2, Tag = "Bob" },
                    // No such reviewer.
                    new Order { Id = 6, OwnerId = 2, ReviewerId = 77, Total = 3 });
                await db.SaveChangesAsync();
            }

            // Without the elements that can be null.
            OpenCollection("Orders").Insert(new BsonDocument
            {
                { "_id", 7 }, { "OwnerId", 4 }, { "Total", 4 }, { "Flag", true }, { "Span", "00:00:00" }, { "When", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) }
            });
        }

        public Context CreateContext()
            => new(new DbContextOptionsBuilder()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
    }
}
