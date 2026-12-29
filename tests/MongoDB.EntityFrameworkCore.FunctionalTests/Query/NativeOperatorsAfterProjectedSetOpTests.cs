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
/// Operators composed on a set operation whose operands are projections (<c>A.Select(...).Concat(B.Select(...)).Where(...)</c>). They run over the
/// combined rows, whose fields are the projection's aliases. Every query is compared with the same query over in-memory lists.
/// </summary>
public class NativeOperatorsAfterProjectedSetOpTests(NativeOperatorsAfterProjectedSetOpTests.Fixture fixture)
    : IClassFixture<NativeOperatorsAfterProjectedSetOpTests.Fixture>
{
    private static readonly DateTime Date = new(2024, 1, 1, 5, 0, 0, DateTimeKind.Local);
    private static readonly Guid Guid1 = Guid.Parse("5a0a4b0e-0f5b-4a56-8d0e-6b1c1f3a2d11");

    [Theory]
    [MemberData(nameof(TranslatedNames))]
    public void Runs_over_the_combined_rows(string name)
    {
        var query = Translated[name];
        using var db = fixture.CreateContext();

        Assert.Equal(query(fixture.InMemory), query(db));
    }

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void Is_refused(string name)
    {
        using var db = fixture.CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(() => Refused[name](db));
    }

    // The value inside an object is not there, or is null, where C# reads a non-nullable type.
    [Fact]
    public void Reading_a_null_inside_an_object_throws()
    {
        using var db = fixture.CreateContext();

        Assert.Throws<InvalidOperationException>(() => Joined(db));
        Assert.Throws<InvalidOperationException>(() => Nullable(db));

        static string Joined(ISource s)
            => S(s.Rows.Select(x => new { x.Id, N = new { x.Ref!.Num } }).Concat(s.Others.Select(x => new { x.Id, N = new { Num = x.Value } })));

        static string Nullable(ISource s)
            => S(s.Others.Select(x => new { x.Id, N = new { V = x.Opt!.Value } }).Concat(s.Rows.Select(x => new { x.Id, N = new { V = x.Value } })));
    }

    // A test that reads a member of a missing reference reads null, after a set operation as without one. In memory it throws, so the reference is tested there.
    [Fact]
    public void A_condition_reads_null_from_a_missing_reference()
    {
        using var db = fixture.CreateContext();
        var others = db.Others.Select(x => new { x.Id, V = x.Value });
        var expected = fixture.InMemory.Others.Select(x => new { x.Id, V = x.Value });
        var rows = fixture.InMemory.Rows;

        Assert.Equal(
            S(rows.Select(x => new { x.Id, V = 0 }).Concat(expected).Where(x => x.V < 6)),
            S(db.Rows.Select(x => new { x.Id, V = x.Ref!.Parent == null ? 0 : x.Ref.Parent.Num }).Concat(others).Where(x => x.V < 6)));
        Assert.Equal(
            S(rows.Select(x => new { x.Id, V = x.Ref != null && x.Ref.Opt != null ? x.Ref.Opt.Value : 0 }).Concat(expected).Where(x => x.V < 6)),
            S(db.Rows.Select(x => new { x.Id, V = x.Ref!.Opt != null ? x.Ref.Opt.Value : 0 }).Concat(others).Where(x => x.V < 6)));
        Assert.Equal(
            S(rows.Select(x => new { x.Id, V = x.Ref != null && !x.Ref.Active ? x.Ref.Num : 0 }).Concat(expected).Where(x => x.V < 6)),
            S(db.Rows.Select(x => new { x.Id, V = !x.Ref!.Active ? x.Ref.Num : 0 }).Concat(others).Where(x => x.V < 6)));
        Assert.Equal(
            S(rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Label!.Length }).Concat(expected).Where(x => x.V < 6)),
            S(db.Rows.Select(x => new { x.Id, V = (x.Ref!.Label ?? "").Length }).Concat(others).Where(x => x.V < 6)));
    }

    [Fact]
    public void A_filter_is_applied_after_the_combine_and_reads_the_alias()
    {
        var logs = new List<string>();
        using var db = fixture.CreateContext(logs);

        _ = db.Rows.Select(x => new { Value = x.Id, Id = x.Value })
            .Concat(db.Others.Select(x => new { Value = x.Id, Id = x.Value }))
            .Where(x => x.Value == 3).Count();

        Assert.Contains(
            """
            rows.aggregate([{ "$project" : { "Value" : "$_id", "Id" : "$Value", "_id" : 0 } }, { "$unionWith" : { "coll" : "others", "pipeline" : [{ "$project" : { "Value" : "$_id", "Id" : "$Value", "_id" : 0 } }] } }, { "$match" : { "Value" : { "$eq" : 3 } } }, { "$count" : "v" }])
            """,
            string.Join("\n", logs.Where(l => l.Contains("aggregate("))));
    }

    public static TheoryData<string> TranslatedNames => new(Translated.Keys);
    public static TheoryData<string> RefusedNames => new(Refused.Keys);

    private static readonly int Three = 3;
    private static readonly string? Null = null;

    private static readonly Dictionary<string, Func<ISource, string>> Translated = new()
    {
        ["owned object, filtered"] = s => S(s.Rows.AsNoTracking().Where(x => x.Own != null).Select(x => new { x.Id, N = x.Own })
            .Concat(s.Rows.Where(x => x.Own != null).Select(x => new { x.Id, N = x.Own })).Where(x => x.N!.Num == 4).AsEnumerable().Select(x => x.Id)),
        ["whole union grouped, then concat"] = s => S(s.Rows.Union(s.Rows).GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.Select(x => new { Key = x.Value, N = x.Id }))),
        ["concat a grouped whole union"] = s => S(s.Others.Select(x => new { Key = x.Value, N = x.Id })
            .Concat(s.Rows.Union(s.Rows).GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() }))),
        ["whole union distinct, then concat"] = s => S(s.Rows.Union(s.Rows).Select(x => new { x.Value }).Distinct()
            .Concat(s.Others.Select(x => new { x.Value }))),
        ["concat a distinct whole union"] = s => S(s.Others.Select(x => new { x.Value })
            .Concat(s.Rows.Union(s.Rows).Select(x => new { x.Value }).Distinct())),
        ["constant tags"] = s => S(s.Rows.Select(x => new { x.Id, K = "a" }).Concat(s.Others.Select(x => new { x.Id, K = "b" }))),
        ["constant tags union"] = s => S(s.Rows.Select(x => new { x.Name, K = 1 }).Union(s.Others.Select(x => new { x.Name, K = 1 }))),
        ["captured tag"] = s => { var (a, b) = ("$Name", "b"); return S(s.Rows.Select(x => new { x.Id, K = a }).Concat(s.Others.Select(x => new { x.Id, K = b }))); },
        ["captured null tag"] = s => { string? a = null; return S(s.Rows.Select(x => new { x.Id, K = a }).Union(s.Others.Select(x => new { x.Id, K = x.Name }))); },
        ["constant tag in a class"] = s => S(s.Rows.Select(x => new Shape { V = x.Value, W = "a" }).Concat(s.Others.Select(x => new Shape { V = 7, W = x.Name }))),
        ["constant null of a value type"] = s => S(s.Rows.Select(x => new { x.Id, O = (int?)null }).Concat(s.Others.Select(x => new { x.Id, O = x.Opt }))),
        ["two equal constants"] = s => S(s.Rows.Select(x => new { A = Three, B = Three }).Concat(s.Others.Select(x => new { A = x.Id, B = x.Value }))),
        ["only constants"] = s => S(s.Rows.Select(x => new { A = 8 }).Union(s.Others.Select(x => new { A = x.Value }))),
        ["constant enum"] = s => S(s.Rows.Select(x => new { x.Id, K = Kind.High }).Concat(s.Rows.Select(x => new { x.Id, K = x.Kind }))),
        ["constant enums"] = s => S(s.Rows.Select(x => Kind.High).Union(s.Others.Select(x => Kind.Low))),
        ["captured enum"] = s => { var k = Kind.High; return S(s.Rows.Select(x => new { x.Id, K = k }).Concat(s.Others.Select(x => new { x.Id, K = Kind.Low }))); },
        ["constant enum filtered"] = s => S(s.Rows.Select(x => new { x.Id, K = Kind.High }).Concat(s.Others.Select(x => new { x.Id, K = Kind.Low })).Where(x => x.K == Kind.High)),
        ["constant decimal"] = s => S(s.Rows.Select(x => new { P = 2.50m }).Union(s.Rows.Select(x => new { P = x.Price }))),
        ["captured decimal"] = s => { var p = 1.10m; return S(s.Rows.Select(x => new { x.Id, P = p }).Concat(s.Rows.Select(x => new { x.Id, P = x.Price }))); },
        ["constant bool long double"] = s => S(s.Rows.Select(x => new { x.Id, B = true, L = 5L, D = 0.5 }).Concat(s.Others.Select(x => new { x.Id, B = x.Value > 5, L = 6L, D = 1.5 }))),
        ["constant small types"] = s => { byte b = 200; short h = -3; float f = 1.1f; uint u = 3000000000; return S(s.Rows.Select(x => new { x.Id, B = b, H = h, F = f, U = u }).Concat(s.Others.Select(x => new { x.Id, B = (byte)1, H = (short)2, F = 2.5f, U = 7u }))); },
        ["constant char"] = s => { var c = 'x'; return S(s.Rows.Select(x => new { x.Id, C = c }).Concat(s.Others.Select(x => new { x.Id, C = 'y' }))); },
        ["constant distinct"] = s => S(s.Rows.Select(x => 8).Distinct().Union(s.Others.Select(x => x.Value))),
        ["constant distinct concat"] = s => S(s.Rows.Select(x => 8).Distinct().Concat(s.Others.Select(x => x.Value))),
        ["captured distinct"] = s => { var p = 8; return S(s.Rows.Select(x => p).Distinct().Union(s.Others.Select(x => x.Value))); },
        ["constant member distinct"] = s => S(s.Rows.Select(x => new { A = 8, x.Value }).Distinct().Union(s.Others.Select(x => new { A = x.Id, Value = 7 }))),
        ["constant tag distinct where"] = s => S(s.Rows.Select(x => new { K = "a", x.Value }).Distinct().Concat(s.Others.Select(x => new { K = "b", x.Value })).Where(x => x.K == "b" || x.Value == 1)),
        ["grouped constant"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => 8).Union(s.Others.Select(x => x.Value))),
        ["grouped constant concat"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => 8).Concat(s.Others.Select(x => x.Value))),
        ["grouped constant member"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => new { A = 8, C = g.Count() }).Union(s.Others.Select(x => new { A = x.Id, C = x.Value }))),
        ["grouped captured member"] = s => { var t = "t"; return S(s.Rows.GroupBy(x => x.Value).Select(g => new { T = t, C = g.Count() }).Concat(s.Others.Select(x => new { T = x.Name!, C = x.Value }))); },
        ["three tags"] = s => S(s.Rows.Select(x => new { x.Id, K = "a" }).Concat(s.Others.Select(x => new { x.Id, K = "b" })).Union(s.Rows.Select(x => new { x.Id, K = "c" })).OrderByDescending(x => x.K).ThenBy(x => x.Id), false),
        ["tags in a chain on the right"] = s => S(s.Rows.Select(x => new { x.Id, K = "a" }).Concat(s.Others.Select(x => new { x.Id, K = "b" }).Union(s.Rows.Select(x => new { x.Id, K = "c" })))),
        ["tags intersect"] = s => S(s.Rows.Select(x => new { x.Id, K = "a" }).Intersect(s.Others.Select(x => new { x.Id, K = "a" }))),
        ["tags except"] = s => S(s.Rows.Select(x => new { x.Value, K = "a" }).Except(s.Others.Select(x => new { x.Value, K = "a" }))),
        ["tags count"] = s => "" + s.Rows.Select(x => new { x.Id, K = 1 }).Concat(s.Others.Select(x => new { x.Id, K = 2 })).Count(x => x.K == 2),
        ["tags sum"] = s => "" + s.Rows.Select(x => new { x.Id, K = 1 }).Concat(s.Others.Select(x => new { x.Id, K = 2 })).Sum(x => x.K),
        ["tags first"] = s => "" + s.Rows.Select(x => new { x.Id, K = 1 }).Concat(s.Others.Select(x => new { x.Id, K = 2 })).OrderByDescending(x => x.K).ThenBy(x => x.Id).First(),
        ["tags distinct"] = s => S(s.Rows.Select(x => new { x.Value, K = 1 }).Concat(s.Others.Select(x => new { x.Value, K = 2 })).Distinct()),
        ["tag with a joined member"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, L = x.Ref!.Label, K = "r" }).Concat(s.Others.Select(x => new { x.Id, L = x.Name, K = "o" }))),
        ["captured tag with a joined member"] = s => { var t = "t"; return S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, T = t }).Union(s.Others.Select(x => new { Num = x.Value, T = "o" })).Where(x => x.T == t)); },
        ["captured tag filtered and sorted"] = s => { string? a = null; var b = "b"; return S(s.Rows.Select(x => new { x.Id, K = a }).Concat(s.Others.Select(x => new { x.Id, K = b })!).Where(x => x.K == null || x.Id > 2).OrderBy(x => x.K).ThenByDescending(x => x.Id), false); },
        ["constant null filtered"] = s => S(s.Rows.Select(x => new { x.Id, O = (int?)null }).Concat(s.Others.Select(x => new { x.Id, O = x.Opt })).Where(x => x.O != 2)),
        ["constant null less than"] = s => S(s.Rows.Select(x => new { x.Id, O = (int?)null }).Concat(s.Others.Select(x => new { x.Id, O = x.Opt })).Where(x => x.O < 3)),
        ["captured enum filtered"] = s => { var k = Kind.High; return S(s.Rows.Select(x => new { x.Id, K = k }).Concat(s.Others.Select(x => new { x.Id, K = Kind.Low })).Where(x => x.K == Kind.High)); },
        ["captured nullable summed"] = s => { int? k = null; return "" + s.Rows.Select(x => new { x.Id, K = k }).Concat(s.Others.Select(x => new { x.Id, K = x.Opt })).Sum(x => x.K); },
        // A document without the element, and one that stores null (#262).
        ["missing and null union"] = s => S(s.Others.Select(x => new { x.Name }).Union(s.Rows.Select(x => new { x.Name }))),
        ["missing and null union count"] = s => "" + s.Others.Select(x => x.Name).Union(s.Rows.Select(x => x.Name)).Count(),
        ["missing and null union itself"] = s => S(s.Others.Where(x => x.Id > 2).Select(x => new { x.Name, K = 1 }).Union(s.Others.Where(x => x.Id > 2).Select(x => new { x.Name, K = 1 }))),
        ["missing and null intersect"] = s => S(s.Others.Where(x => x.Id == 4).Select(x => new { x.Name }).Intersect(s.Rows.Select(x => new { x.Name }))),
        ["missing and null except"] = s => S(s.Rows.Select(x => new { x.Name }).Except(s.Others.Where(x => x.Id == 4).Select(x => new { x.Name }))),
        ["chain bare right computed"] = s => S(s.Rows.Select(x => x.Value)
            .Concat(s.Others.Select(x => x.Value * 2)
            .Union(s.Rows.Select(x => x.Id * 3)))),
        ["record plain"] = s => S(s.Rows.Select(x => new Rec(x.Id, x.Name!)).Concat(s.Others.Select(x => new Rec(x.Id, x.Name!)))),
        ["record union"] = s => S(s.Rows.Select(x => new Rec(x.Value, "a")).Union(s.Others.Select(x => new Rec(x.Value, "a")))),
        ["record distinct"] = s => S(s.Rows.Select(x => new Rec(x.Value, "a")).Distinct().Union(s.Others.Select(x => new Rec(x.Value, "b")))),
        ["record constants"] = s => S(s.Rows.Select(x => new Rec(1, "a")).Concat(s.Others.Select(x => new Rec(x.Value, "b")))),
        ["constant sbyte"] = s => { sbyte v = -5; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = v }))); },
        ["constant ushort"] = s => { ushort v = 65535; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = v }))); },
        ["constant byte enum"] = s => { var v = BE.B; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = BE.A }))); },
        ["constant long enum"] = s => { var v = LE.Big; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = LE.One }))); },
        ["constant nan"] = s => { var v = double.NaN; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = v }))); },
        ["constant int beside long"] = s => { var v = 3L; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = (long)x.Value }))); },
        ["constant int const beside long col"] = s => {  return S(s.Rows.Select(x => new { x.Id, V = 1L }).Union(s.Others.Select(x => new { x.Id, V = (long)x.Id }))); },
        ["constant nullable int const"] = s => { int? v = 3; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = x.Opt }))); },
        ["constant nullable enum"] = s => { Kind? v = Kind.High; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = (Kind?)null }))); },
        ["constant dollar"] = s => { var v = "$$ROOT"; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = x.Name! }))); },
        ["constant float beside"] = s => { var v = 0.1f; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = v }))); },
        ["constant decimal scale"] = s => { var v = 1.50m; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = 1.5m }))); },
        ["constant enum beside prop"] = s => { var v = Kind.Low; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = v }))); },
        ["constant char beside char"] = s => { var v = (char)0; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = 'y' }))); },
        ["constant record"] = s => S(s.Rows.Select(x => new Rec(x.Id, "a")).Concat(s.Others.Select(x => new Rec(x.Id, "b")))),
        ["constant row independent"] = s => { var t = "ab"; return S(s.Rows.Select(x => new { x.Id, L = t.Length, U = t.ToUpper() }).Concat(s.Others.Select(x => new { x.Id, L = x.Value, U = x.Name! }))); },
        ["joined where const"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, K = 1 }).Where(x => x.K == 1)),
        ["joined where const false"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, K = 1 }).Where(x => x.K == 2)),
        ["joined order const"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, x.Ref!.Num, K = 1 }).OrderBy(x => x.K).ThenBy(x => x.Id), false),
        ["joined group const"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, K = 1 }).GroupBy(x => x.K).Select(g => new { g.Key, C = g.Count() })),
        ["joined sum const"] = s => "" + s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, K = 3 }).Sum(x => x.K),
        ["joined select const"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, K = 3 }).Select(x => new { x.K, x.Num })),
        ["joined any const"] = s => "" + s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, K = 3 }).Any(x => x.K == 4),
        ["joined distinct count"] = s => "" + s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, K = 3 }).Distinct().Count(),
        ["joined tag distinct"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, K = "r", D = Date }).Distinct()),
        ["joined tag ordered"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, x.Ref!.Label, K = "r" }).OrderByDescending(x => x.Id).Take(1), false),
        ["joined member after a tag"] = s => S(s.Rows.Where(x => x.Ref != null && x.Ref.Num == 10).Select(x => new { K = 1, M = 2, x.Ref!.Num }).Except(s.Others.Select(x => new { K = 1, M = 2, Num = x.Value }))),
        ["chain const"] = s => S(s.Rows.Select(x => 1)
            .Concat(s.Others.Select(x => x.Value))
            .Concat(s.Rows.Select(x => x.Id))),
        ["orderby two concat page"] = s => S(s.Rows.Select(x => new { x.Id, T = 1 })
            .Concat(s.Others.Select(x => new { x.Id, T = 2 })).OrderBy(x => x.T).ThenBy(x => x.Id).Skip(2).Take(3), false),
        ["constant leaf"] = s => S(s.Rows.Select(x => new { x.Id, K = "a" })
            .Concat(s.Others.Select(x => new { x.Id, K = "b" })).Where(x => x.K == "b")),
        ["where int"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Union(s.Others.Select(x => new { x.Name, x.Value })).Where(x => x.Value > 2)),
        ["where concat"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).Where(x => x.Value < Three && x.Name == "a")),
        ["where null"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).Where(x => x.Name == null)),
        ["where not null"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).Where(x => x.Name != null)),
        ["where captured null"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).Where(x => x.Name == Null)),
        ["where opt lt"] = s => S(s.Rows.Select(x => new { x.Id, x.Opt })
            .Concat(s.Others.Select(x => new { x.Id, x.Opt })).Where(x => x.Opt < 5)),
        ["where opt not lt"] = s => S(s.Rows.Select(x => new { x.Id, x.Opt })
            .Concat(s.Others.Select(x => new { x.Id, x.Opt })).Where(x => !(x.Opt < 5))),
        ["renamed collides"] = s => S(s.Rows.Select(x => new { Value = x.Id, Id = x.Value })
            .Concat(s.Others.Select(x => new { Value = x.Id, Id = x.Value })).Where(x => x.Value == 3).OrderBy(x => x.Id), false),
        ["order"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).OrderBy(x => x.Name).ThenByDescending(x => x.Value), false),
        ["order page"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Union(s.Others.Select(x => new { x.Name, x.Value })).OrderBy(x => x.Value).Skip(1).Take(2), false),
        ["page then where"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Union(s.Others.Select(x => new { x.Name, x.Value })).OrderBy(x => x.Value).Take(3).Where(x => x.Value > 1), false),
        ["computed where"] = s => S(s.Rows.Select(x => new { V = x.Value * 2 })
            .Concat(s.Others.Select(x => new { V = x.Value + 1 })).Where(x => x.V > 4)),
        ["computed mixed"] = s => S(s.Rows.Select(x => new { V = x.Value * 2 })
            .Concat(s.Others.Select(x => new { V = x.Value })).Where(x => x.V > 4).OrderByDescending(x => x.V), false),
        ["mixed string null"] = s => S(s.Rows.Select(x => new { N = x.Name + "!" })
            .Concat(s.Others.Select(x => new { N = x.Name! })).Where(x => x.N == null)),
        ["mixed string not null"] = s => S(s.Rows.Select(x => new { N = x.Name + "!" })
            .Concat(s.Others.Select(x => new { N = x.Name! })).Where(x => x.N != null).OrderBy(x => x.N), false),
        ["mixed opt"] = s => S(s.Rows.Select(x => new { N = x.Opt + 1 })
            .Concat(s.Others.Select(x => new { N = x.Opt })).Where(x => x.N < 5)),
        ["mixed opt not"] = s => S(s.Rows.Select(x => new { N = x.Opt + 1 })
            .Concat(s.Others.Select(x => new { N = x.Opt })).Where(x => x.N != 2)),
        ["enum"] = s => S(s.Rows.Select(x => new { x.Id, x.Kind })
            .Concat(s.Rows.Select(x => new { x.Id, x.Kind })).Where(x => x.Kind == Kind.High)),
        ["enum string"] = s => S(s.Rows.Select(x => new { x.Id, x.Text })
            .Concat(s.Others.Select(x => new { x.Id, x.Text })).Where(x => x.Text == Kind.High)),
        ["guid"] = s => S(s.Rows.Select(x => new { x.Id, x.G })
            .Concat(s.Rows.Select(x => new { x.Id, x.G })).Where(x => x.G == Guid1)),
        ["datetime"] = s => S(s.Rows.Select(x => new { x.Id, x.When })
            .Concat(s.Rows.Select(x => new { x.Id, x.When })).Where(x => x.When == Date)),
        ["decimal"] = s => S(s.Rows.Select(x => new { x.Id, x.Price })
            .Concat(s.Rows.Select(x => new { x.Id, x.Price })).Where(x => x.Price > 1m)),
        ["string fn"] = s => S(s.Rows.Select(x => new { x.Id, x.Code })
            .Concat(s.Rows.Select(x => new { x.Id, x.Code })).Where(x => x.Code.StartsWith("a") || x.Code.Length == 1)),
        ["contains"] = s => S(s.Rows.Select(x => new { x.Id, x.Value })
            .Concat(s.Others.Select(x => new { x.Id, x.Value })).Where(x => new[] { 1, 9 }.Contains(x.Value))),
        ["member vs member"] = s => S(s.Rows.Select(x => new { x.Id, x.Value })
            .Concat(s.Others.Select(x => new { x.Id, x.Value })).Where(x => x.Id == x.Value)),
        ["bare where"] = s => S(s.Rows.Select(x => x.Value)
            .Union(s.Others.Select(x => x.Value)).Where(x => x > 2)),
        ["bare mixed"] = s => S(s.Rows.Select(x => x.Value * 2)
            .Concat(s.Others.Select(x => x.Value)).Where(x => x > 4).OrderBy(x => x), false),
        ["bare null"] = s => S(s.Rows.Select(x => x.Name)
            .Concat(s.Others.Select(x => x.Name)).Where(x => x == null)),
        ["count concat"] = s => "" + s.Rows.Select(x => x.Name)
            .Concat(s.Others.Select(x => x.Name)).Count(),
        ["count pred"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).Count(x => x.Value > 2),
        ["any"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).Any(x => x.Value == 9) + s.Rows.Select(x => x.Value)
            .Concat(s.Others.Select(x => x.Value)).Any(x => x == 99),
        ["all"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).All(x => x.Value > 0) + s.Rows.Select(x => new { x.Value })
            .Concat(s.Others.Select(x => new { x.Value })).All(x => x.Value < 9),
        ["sum"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value })
            .Union(s.Others.Select(x => new { x.Name, x.Value })).Sum(x => x.Value),
        ["max opt"] = s => "" + s.Rows.Select(x => new { x.Opt, x.Value })
            .Union(s.Others.Select(x => new { x.Opt, x.Value })).Max(x => x.Opt),
        ["avg"] = s => "" + s.Rows.Select(x => new { x.Value })
            .Concat(s.Others.Select(x => new { x.Value })).Average(x => x.Value),
        ["bare sum"] = s => "" + s.Rows.Select(x => x.Value)
            .Union(s.Others.Select(x => x.Value)).Sum(),
        ["bare min"] = s => "" + s.Rows.Select(x => x.Value)
            .Concat(s.Others.Select(x => x.Value)).Min(),
        ["first"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value })
            .Union(s.Others.Select(x => new { x.Name, x.Value })).OrderBy(x => x.Value).First(),
        ["last"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value })
            .Union(s.Others.Select(x => new { x.Name, x.Value })).OrderBy(x => x.Value).Last(),
        ["single"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value })
            .Union(s.Others.Select(x => new { x.Name, x.Value })).Single(x => x.Value == 9),
        ["firstordefault none"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value })
            .Union(s.Others.Select(x => new { x.Name, x.Value })).FirstOrDefault(x => x.Value == 99),
        ["distinct"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).Distinct()),
        ["distinct bare count"] = s => "" + s.Rows.Select(x => x.Value)
            .Concat(s.Others.Select(x => x.Value)).Distinct().Count(),
        ["distinct where"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Concat(s.Others.Select(x => new { x.Name, x.Value })).Distinct().Where(x => x.Value < 6).OrderBy(x => x.Value), false),
        ["chain left"] = s => S(s.Rows.Select(x => new { x.Value })
            .Union(s.Others.Select(x => new { x.Value }))
            .Concat(s.Rows.Select(x => new { Value = x.Id }))),
        ["chain ops between"] = s => S(s.Rows.Select(x => new { x.Value })
            .Concat(s.Others.Select(x => new { x.Value })).Where(x => x.Value > 2)
            .Union(s.Rows.Select(x => new { Value = x.Id })).Where(x => x.Value != 3)),
        ["chain right"] = s => S(s.Rows.Select(x => new { x.Value })
            .Concat(s.Others.Select(x => new { x.Value })
            .Union(s.Rows.Select(x => new { Value = x.Id })))),
        ["chain right ops"] = s => S(s.Rows.Select(x => new { x.Value })
            .Concat(s.Others.Select(x => new { x.Value })
            .Union(s.Rows.Select(x => new { Value = x.Id })).OrderBy(x => x.Value).Take(2)).Where(x => x.Value < 3)),
        ["chain bare"] = s => S(s.Rows.Select(x => x.Value)
            .Union(s.Others.Select(x => x.Value))
            .Concat(s.Rows.Select(x => x.Id))),
        ["intersect where"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Intersect(s.Others.Select(x => new { x.Name, x.Value })).Where(x => x.Value == 1)),
        ["except order"] = s => S(s.Rows.Select(x => new { x.Name, x.Value })
            .Except(s.Others.Select(x => new { x.Name, x.Value })).OrderByDescending(x => x.Value), false),
        ["except count"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value })
            .Except(s.Others.Select(x => new { x.Name, x.Value })).Count(),
        ["intersect then union"] = s => S(s.Rows.Select(x => new { x.Value })
            .Intersect(s.Others.Select(x => new { x.Value }))
            .Union(s.Rows.Select(x => new { Value = x.Id }))),
        ["distinct src where"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Distinct()
            .Union(s.Others.Select(x => new { x.Name, x.Value })).Where(x => x.Value > 1 && x.Name == null)),
        ["distinct src count"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value }).Distinct()
            .Union(s.Others.Select(x => new { x.Name, x.Value })).Count(),
        ["distinct src first"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value }).Distinct()
            .Union(s.Others.Select(x => new { x.Name, x.Value })).OrderBy(x => x.Value).First(),
        ["group src where"] = s => S(s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).Where(x => x.N > 1)),
        ["group src order"] = s => S(s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).OrderByDescending(x => x.Key).Take(2), false),
        ["group src count"] = s => "" + s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).Count(x => x.N == 1),
        ["group src first"] = s => "" + s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).OrderByDescending(x => x.Key).First(),
        ["group src max"] = s => "" + s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).Max(x => x.Key),
        ["join src where"] = s => S(s.Rows.Select(x => new { x.Id, L = x.Ref == null ? null : x.Ref.Label })
            .Concat(s.Rows.Select(x => new { x.Id, L = x.Name })).Where(x => x.L == null)),
        ["tested reference, filtered"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested reference, filtered on its value"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V == 10)),
        ["tested reference, not null"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null ? x.Ref.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested reference, negated"] = s => S(s.Rows.Select(x => new { x.Id, V = !(x.Ref == null) ? x.Ref!.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested reference, its key"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Id }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested reference, computed"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? x.Value : x.Ref.Num * 2 + x.Value }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V > 1)),
        ["tested reference and another condition"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null && x.Id > 1 ? x.Ref.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested reference and another condition, in the second operand"] = s => S(s.Others.Select(x => new { x.Id, V = x.Value }).Concat(s.Rows.Select(x => new { x.Id, V = x.Ref != null && x.Id > 1 ? x.Ref.Num : 0 })).Where(x => x.V < 6)),
        ["tested reference and another condition, sorted"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null && x.Id > 1 ? x.Ref.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).OrderBy(x => x.V).ThenBy(x => x.Id), false),
        ["tested reference and another condition, grouped"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null && x.Id > 1 ? x.Ref.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() })),
        ["tested reference and another condition, summed"] = s => "" + s.Rows.Select(x => new { x.Id, V = x.Ref != null && x.Id > 1 ? x.Ref.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Sum(x => x.V),
        ["tested reference and another condition, largest"] = s => "" + s.Rows.Select(x => new { x.Id, V = x.Ref != null && x.Id > 1 ? x.Ref.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Max(x => x.V),
        ["tested reference and its member"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null && x.Ref.Num > 1 ? x.Ref.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested reference, computed, grouped"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? x.Value : x.Ref.Num * 2 + x.Value }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count(), M = g.Max(x => x.V) })),
        ["tested reference, computed, summed"] = s => "" + s.Rows.Select(x => new { x.Id, V = x.Ref == null ? x.Value : x.Ref.Num * 2 + x.Value }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Sum(x => x.V),
        ["tested reference, its negated flag on a branch"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? true : !x.Ref.Active }).Concat(s.Others.Select(x => new { x.Id, V = x.Value > 5 })).Where(x => x.V)),
        ["negated own flag"] = s => S(s.Rows.Select(x => new { x.Id, V = !x.Flag }).Concat(s.Others.Select(x => new { x.Id, V = x.Value > 5 })).Where(x => x.V)),
        ["test of a reference"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null }).Concat(s.Others.Select(x => new { x.Id, V = x.Value > 5 })).Where(x => x.V)),
        ["test of a reference, grouped"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null }).Concat(s.Others.Select(x => new { x.Id, V = x.Value > 5 })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() })),
        ["tested reference and its flag"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null && x.Ref.Active ? x.Ref.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested reference, computed with"] = s => S(s.Rows.Select(x => new { x.Id, V = (x.Ref == null ? 0 : x.Ref.Num) + 1 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested reference, in the second operand"] = s => S(s.Others.Select(x => new { x.Id, V = x.Value }).Concat(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num })).Where(x => x.V < 6)),
        ["tested reference, in both operands"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num }).Concat(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num })).Where(x => x.V < 6)),
        ["tested reference, union"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num }).Union(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested reference, sorted"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).OrderBy(x => x.V).ThenBy(x => x.Id), false),
        ["tested reference, sorted and paged"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).OrderByDescending(x => x.V).ThenBy(x => x.Id).Take(3), false),
        ["tested reference, grouped"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() })),
        ["tested reference, summed"] = s => "" + s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Sum(x => x.V),
        ["tested reference, smallest"] = s => "" + s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Min(x => x.V),
        ["tested reference, left join"] = s => S(s.Rows.GroupJoin(s.Refs, x => x.RefId, r => r.Id, (x, g) => new { x, g })
            .SelectMany(t => t.g.DefaultIfEmpty(), (t, r) => new { t.x.Id, V = r == null ? 0 : r.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["tested references, each its own"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Num, W = x.Second == null ? 0 : x.Second.Num })
            .Concat(s.Others.Select(x => new { x.Id, V = x.Value, W = x.Id })).Where(x => x.V + x.W < 6)),
        ["join src order"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, L = x.Ref!.Label })
            .Concat(s.Others.Select(x => new { x.Id, L = x.Name })).OrderBy(x => x.L).ThenBy(x => x.Id).Take(4), false),
        ["join src count"] = s => "" + s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, L = x.Ref!.Label })
            .Concat(s.Others.Select(x => new { x.Id, L = x.Name })).Count(),
        ["join src first"] = s => "" + s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, L = x.Ref!.Label })
            .Concat(s.Others.Select(x => new { x.Id, L = x.Name })).OrderBy(x => x.L).ThenBy(x => x.Id).First(),
        ["entity count"] = s => "" + s.Rows.Select(x => new { E = x, x.Name })
            .Concat(s.Rows.Select(x => new { E = x, x.Name })).Count(),
        ["contains bare"] = s => "" + s.Rows.Select(x => x.Value)
            .Union(s.Others.Select(x => x.Value)).Contains(9) + s.Rows.Select(x => x.Value)
            .Union(s.Others.Select(x => x.Value)).Contains(77),
        ["contains bare null"] = s => "" + s.Rows.Select(x => x.Name)
            .Union(s.Others.Select(x => x.Name)).Contains(Null) + s.Rows.Select(x => x.Id)
            .Union(s.Others.Select(x => x.Id)).Contains(Three),
        ["contains bare mixed"] = s => "" + s.Rows.Select(x => x.Value * 2)
            .Concat(s.Others.Select(x => x.Value)).Contains(9) + s.Rows.Select(x => x.Id)
            .Concat(s.Others.Select(x => x.Value * 2)).Contains(18),
        ["contains enum"] = s => "" + s.Rows.Select(x => x.Text)
            .Concat(s.Others.Select(x => x.Text)).Contains(Kind.High),
        ["mixed bare sum"] = s => "" + s.Rows.Select(x => x.Value * 2)
            .Concat(s.Others.Select(x => x.Value)).Sum() + "," + s.Rows.Select(x => x.Id)
            .Concat(s.Others.Select(x => x.Value * 2)).Max(),
        ["max date"] = s => "" + s.Rows.Select(x => new { D = x.When })
            .Concat(s.Rows.Select(x => new { D = x.When })).Max(x => x.D).ToString("O"),
        ["min date bare"] = s => "" + s.Rows.Select(x => x.When)
            .Concat(s.Rows.Select(x => x.When)).Min().ToString("O"),
        ["first date"] = s => "" + s.Rows.Select(x => new { x.When })
            .Concat(s.Rows.Select(x => new { x.When })).OrderBy(x => x.When).First().When.ToString("O"),
        ["all opt"] = s => "" + s.Rows.Select(x => new { x.Opt })
            .Concat(s.Others.Select(x => new { x.Opt })).All(x => x.Opt < 50) + s.Rows.Where(x => x.Opt != null).Select(x => new { x.Opt })
            .Concat(s.Others.Where(x => x.Opt != null).Select(x => new { x.Opt })).All(x => x.Opt < 50),
        ["all computed"] = s => "" + s.Rows.Select(x => new { V = x.Value * 2 })
            .Concat(s.Others.Select(x => new { V = x.Value })).All(x => x.V < 50) + s.Rows.Select(x => new { V = x.Value * 2 })
            .Concat(s.Others.Select(x => new { V = x.Value })).All(x => x.V < 9),
        ["all computed opt"] = s => "" + s.Rows.Select(x => new { V = x.Opt * 2 })
            .Concat(s.Others.Select(x => new { V = x.Opt })).All(x => x.V < 50),
        ["all group"] = s => "" + s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).All(x => x.N < 3),
        ["group src last"] = s => "" + s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).OrderBy(x => x.Key).Last(),
        ["group src distinct"] = s => S(s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).Distinct()),
        ["group src chain"] = s => S(s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() }))
            .Union(s.Rows.Select(x => new { Key = x.Value, N = x.Id }))),
        ["group src sum"] = s => "" + s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).Where(x => x.Key > 1).Sum(x => x.N),
        ["group bare min"] = s => "" + s.Rows.GroupBy(x => x.Value).Select(z => z.Count())
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => z.Count())).Max(),
        ["group bare where"] = s => S(s.Rows.GroupBy(x => x.Value).Select(z => z.Count())
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => z.Count())).Where(x => x > 1)),
        ["distinct src chain"] = s => S(s.Rows.Select(x => new { x.Value }).Distinct()
            .Concat(s.Others.Select(x => new { x.Value }))
            .Concat(s.Rows.Select(x => new { Value = x.Id })).Where(x => x.Value > 2)),
        ["distinct src distinct"] = s => S(s.Rows.Select(x => new { x.Value }).Distinct()
            .Concat(s.Others.Select(x => new { x.Value })).Distinct()),
        ["distinct src optional"] = s => S(s.Rows.Select(x => new { x.Value }).Distinct()
            .Concat(s.Others.Select(x => new { Value = x.Value * 2 })).Where(x => x.Value > 9)),
        ["chain except right"] = s => S(s.Rows.Select(x => new { x.Value })
            .Except(s.Others.Select(x => new { x.Value })
            .Union(s.Rows.Where(x => x.Id == 3).Select(x => new { x.Value })))),
        ["chain intersect last"] = s => S(s.Rows.Select(x => new { x.Value })
            .Concat(s.Others.Select(x => new { x.Value }))
            .Intersect(s.Rows.Select(x => new { Value = x.Id }))),
        ["chain right intersect"] = s => S(s.Rows.Select(x => new { x.Value })
            .Concat(s.Others.Select(x => new { x.Value })
            .Intersect(s.Rows.Select(x => new { x.Value })))),
        ["chain right except in"] = s => S(s.Rows.Select(x => new { x.Value })
            .Intersect(s.Others.Select(x => new { x.Value })
            .Except(s.Rows.Where(x => x.Id == 1).Select(x => new { x.Value })))),
        ["chain const later"] = s => S(s.Rows.Select(x => new { x.Value })
            .Concat(s.Others.Select(x => new { x.Value }))
            .Concat(s.Rows.Select(x => new { Value = 5 })).Where(x => x.Value == 5)),
        ["chain ids"] = s => S(s.Rows.Select(x => x.Id)
            .Concat(s.Others.Select(x => x.Value))
            .Concat(s.Rows.Select(x => x.Value * 3)).OrderBy(x => x), false),
        ["last unordered"] = s => "" + s.Rows.Select(x => new { x.Value })
            .Concat(s.Others.Select(x => new { x.Value })).Last(),
        ["join chain"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, L = x.Ref!.Label })
            .Concat(s.Others.Select(x => new { x.Id, L = x.Name }))
            .Concat(s.Rows.Select(x => new { x.Id, L = x.Name })).Where(x => x.L == "a")),
        ["take before"] = s => S(s.Rows.OrderBy(x => x.Id).Take(2).Select(x => new { x.Value })
            .Concat(s.Others.OrderBy(x => x.Id).Take(1).Select(x => new { x.Value })).Where(x => x.Value < 2)),
        ["param where in both"] = s => S(s.Rows.Select(x => new { V = x.Value + Three })
            .Concat(s.Others.Select(x => new { V = x.Value })).Where(x => x.V == Three + 1)),
        ["distinct chain groupby"] = s => S(s.Rows.Select(x => new { x.Value }).Distinct()
            .Concat(s.Others.Select(x => new { x.Value }))
            .Concat(s.Rows.Select(x => new { Value = x.Id })).GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })),
        ["distinct where groupby"] = s => S(s.Rows.Select(x => new { x.Value }).Distinct()
            .Concat(s.Others.Select(x => new { x.Value })).Where(x => x.Value > 1).GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })),
        ["distinct distinct groupby"] = s => S(s.Rows.Select(x => new { x.Value }).Distinct()
            .Concat(s.Others.Select(x => new { x.Value })).Distinct().GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })),
        ["group where groupby"] = s => S(s.Rows.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })
            .Concat(s.Others.GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })).Where(x => x.Key < 6).GroupBy(x => x.N).Select(z => new { z.Key, N = z.Count() })),
        ["computed distinct 2nd nullable"] = s => S(s.Rows.Select(x => new { V = x.Opt }).Distinct()
            .Concat(s.Others.Select(x => new { V = x.Opt * 2 })).Where(x => x.V < 5)),
        ["decimal max"] = s => "" + s.Rows.Select(x => new { x.Price })
            .Concat(s.Rows.Select(x => new { x.Price })).Max(x => x.Price) + s.Rows.Select(x => x.Price)
            .Concat(s.Rows.Select(x => x.Price)).Average(),
        ["member vs member computed"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Value * 2 })
            .Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.Id * 2 == x.V)),
        ["nullable member vs member"] = s => S(s.Rows.Select(x => new { x.Value, x.Opt })
            .Concat(s.Others.Select(x => new { x.Value, x.Opt })).Where(x => x.Opt != x.Value)),
        ["nullable mixed vs member"] = s => S(s.Rows.Select(x => new { x.Value, O = x.Opt * 1 })
            .Concat(s.Others.Select(x => new { x.Value, O = x.Opt })).Where(x => x.O == null || x.O == x.Value)),
        ["constant leaf 2"] = s => S(s.Rows.Select(x => new { x.Id, K = x.Name })
            .Concat(s.Others.Select(x => new { x.Id, K = (string?)"b" })).Where(x => x.K == "b")),
        ["coalesced null"] = s => S(s.Rows.Select(x => new { V = x.Opt ?? 0 })
            .Concat(s.Others.Select(x => new { V = x.Value })).Where(x => x.V < 5)),
        ["conditional null test"] = s => S(s.Rows.Select(x => new { V = x.Opt == null ? -1 : x.Opt.Value })
            .Concat(s.Others.Select(x => new { V = x.Value })).Where(x => x.V < 5)),
        ["nullable read of a missing owned object"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Own == null ? null : (int?)x.Own.Num })
            .Concat(s.Others.Select(x => new { x.Id, V = x.Opt })).Where(x => x.V == null)),
        ["bare sum of nullable values"] = s => "" + s.Rows.Select(x => x.Opt)
            .Concat(s.Others.Select(x => x.Opt)).Sum(),
        ["distinct then bare sum"] = s => "" + s.Rows.Select(x => x.Value).Distinct()
            .Concat(s.Others.Select(x => x.Value)).Sum(),
        ["distinct then bare contains"] = s => "" + s.Rows.Select(x => x.Value).Distinct()
            .Concat(s.Others.Select(x => x.Value)).Contains(9),
        ["distinct then bare where"] = s => S(s.Rows.Select(x => x.Value).Distinct()
            .Concat(s.Others.Select(x => x.Value)).Where(x => x > 2)),
        ["computed distinct then where"] = s => S(s.Rows.Select(x => new { V = x.Value * 2 }).Distinct()
            .Concat(s.Others.Select(x => new { V = x.Value })).Where(x => x.V > 4)),
        ["distinct then enum stored as a string"] = s => S(s.Rows.Select(x => x.Text).Distinct()
            .Concat(s.Others.Select(x => x.Text)).Where(x => x == Kind.High)),
        ["distinct then local date"] = s => S(s.Rows.Select(x => new { x.When }).Distinct()
            .Concat(s.Rows.Select(x => new { x.When })).Where(x => x.When == Date)),
        ["distinct then computed sort"] = s => S(s.Rows.Select(x => new { x.Value }).Distinct()
            .Concat(s.Others.Select(x => new { x.Value })).OrderBy(x => -x.Value), false),
        ["computed sort"] = s => S(s.Rows.Select(x => new { x.Id, x.Value })
            .Concat(s.Others.Select(x => new { x.Id, x.Value })).OrderBy(x => x.Value * 10 + x.Id), false),
        ["group count then bare max"] = s => "" + s.Rows.GroupBy(x => x.Value).Select(g => g.Count())
            .Concat(s.Others.Select(x => x.Value)).Max(),
        ["nullable read of a missing owned object, negated"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Own == null ? null : (int?)x.Own.Num })
            .Concat(s.Others.Select(x => new { x.Id, V = x.Opt })).Where(x => !(x.V < 3))),
        ["nullable reads of a missing owned object"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Own == null ? null : (int?)x.Own.Num })
            .Concat(s.Rows.Select(x => new { x.Id, V = x.Own == null ? null : (int?)x.Own.Num })).Where(x => !(x.V > 3) || x.V == 4)),
        ["nullable read of a missing reference"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? null : (int?)x.Ref.Num })
            .Concat(s.Others.Select(x => new { x.Id, V = x.Opt })).Where(x => !(x.V < 3))),
        ["group maximum"] = s => S(s.Rows.GroupBy(x => x.Name).Select(g => new { g.Key, V = g.Max(x => x.Value) })
            .Concat(s.Others.Select(x => new { Key = x.Name, V = x.Value })).Where(x => x.V > 2)),
        ["whole entity union, group, sum"] = s => "" + s.Rows
            .Union(s.Rows).GroupBy(x => x.Value).Select(g => new { g.Key, N = g.Count() }).Sum(x => x.N),
        ["dto"] = s => S(s.Rows.Select(x => new Shape { V = x.Value, W = x.Name })
            .Concat(s.Others.Select(x => new Shape { V = x.Value, W = x.Name })).Where(x => x.V > 2 && x.W != null)),

        // A GroupBy of the combined rows, and members of an object that both operands make.
        ["grouped after: plain key"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Value).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: result selector"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name, (k, g) => new { k, N = g.Count() })),
        ["grouped after: null and missing key"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count(), T = g.Sum(x => x.Value) })),
        ["grouped after: composite key"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => new { x.Name, V = x.Value % 2 }).Select(g => new { g.Key.Name, g.Key.V, N = g.Count() })),
        ["grouped after: bare"] = s => S(s.Rows.Select(x => x.Value).Concat(s.Others.Select(x => x.Value)).GroupBy(x => x).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: bare names"] = s => S(s.Rows.Select(x => x.Name).Concat(s.Others.Select(x => x.Name)).GroupBy(x => x).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: bare computed"] = s => S(s.Rows.Select(x => x.Value * 2).Concat(s.Others.Select(x => x.Value)).GroupBy(x => x).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: bare self sum"] = s => S(s.Rows.Select(x => x.Value).Concat(s.Others.Select(x => x.Value)).GroupBy(x => x % 2).Select(g => new { g.Key, N = g.Sum() })),
        ["grouped after: union"] = s => S(s.Rows.Select(x => new { x.Name }).Union(s.Others.Select(x => new { x.Name })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: intersect"] = s => S(s.Rows.Select(x => new { x.Name }).Intersect(s.Others.Select(x => new { x.Name })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: except"] = s => S(s.Rows.Select(x => new { x.Name }).Except(s.Others.Select(x => new { x.Name })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: where before"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).Where(x => x.Value > 1).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: take before"] = s => S(s.Rows.Select(x => new { x.Value }).Concat(s.Others.Select(x => new { x.Value })).OrderBy(x => x.Value).Take(3).GroupBy(x => x.Value).Select(z => new { z.Key, N = z.Count() })),
        ["grouped after: distinct before"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).Distinct().GroupBy(x => x.Name).Select(z => new { z.Key, N = z.Count() })),
        ["grouped after: tag key"] = s => S(s.Rows.Select(x => new { x.Value, K = "a" }).Concat(s.Others.Select(x => new { x.Value, K = "b" })).GroupBy(x => x.K).Select(g => new { g.Key, N = g.Count(), T = g.Sum(x => x.Value), A = g.Average(x => x.Value), M = g.Max(x => x.Value), I = g.Min(x => x.Value) })),
        ["grouped after: captured tag key"] = s => { var (a, b) = (1, 2); return S(s.Rows.Select(x => new { x.Value, K = a }).Concat(s.Others.Select(x => new { x.Value, K = b })).GroupBy(x => x.K).Select(g => new { g.Key, N = g.Count() })); },
        ["grouped after: having and order"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Value).Where(g => g.Count() > 1).OrderByDescending(g => g.Key).Select(g => new { g.Key, N = g.Count() }), false),
        ["grouped after: order take after"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Value).Select(g => new { g.Key, N = g.Count() }).OrderByDescending(x => x.N).ThenBy(x => x.Key).Take(2), false),
        ["grouped after: where after"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Value).Select(g => new { g.Key, N = g.Count() }).Where(x => x.N > 1)),
        ["grouped after: count with predicate"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count(x => x.Value > 2), W = g.Where(x => x.Value > 2).Sum(x => x.Value), Any = g.Any(x => x.Value > 5) })),
        ["grouped after: nullable aggregates"] = s => S(s.Rows.Select(x => new { x.Name, x.Opt }).Concat(s.Others.Select(x => new { x.Name, x.Opt })).GroupBy(x => x.Name).Select(g => new { g.Key, T = g.Sum(x => x.Opt), M = g.Max(x => x.Opt), I = g.Min(x => x.Opt), A = g.Average(x => x.Opt) })),
        ["grouped after: nullable key"] = s => S(s.Rows.Select(x => new { x.Name, x.Opt }).Concat(s.Others.Select(x => new { x.Name, x.Opt })).GroupBy(x => x.Opt).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: distinct count in group"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Select(x => x.Value).Distinct().Count() })),
        ["grouped after: computed aggregates"] = s => S(s.Rows.Select(x => new { x.Id, x.Value }).Concat(s.Others.Select(x => new { x.Id, x.Value })).GroupBy(x => x.Id % 2).Select(g => new { g.Key, N = g.Sum(x => x.Value * x.Id) })),
        ["grouped after: constant key"] = s => S(s.Rows.Select(x => new { x.Id, x.Value }).Concat(s.Others.Select(x => new { x.Id, x.Value })).GroupBy(x => 1).Select(g => new { N = g.Sum(x => x.Value) })),
        ["grouped after: empty key"] = s => S(s.Rows.Select(x => new { x.Id, x.Value }).Concat(s.Others.Select(x => new { x.Id, x.Value })).GroupBy(x => new { }).Select(g => new { N = g.Sum(x => x.Value) })),
        ["grouped after: three operands"] = s => S(s.Rows.Select(x => new { x.Name }).Concat(s.Others.Select(x => new { x.Name })).Union(s.Rows.Select(x => new { x.Name })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() })),
        ["right nested"] = s => S(s.Rows.Select(x => new { x.Name }).Concat(s.Others.Select(x => new { x.Name }).Union(s.Rows.Select(x => new { x.Name }))).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: joined member"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, L = x.Ref!.Label }).Concat(s.Others.Select(x => new { x.Id, L = x.Name })).GroupBy(x => x.L).Select(g => new { g.Key, N = g.Count(), T = g.Sum(x => x.Id) })),
        ["grouped after: joined tag"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { L = x.Ref!.Label, K = 1 }).Concat(s.Others.Select(x => new { L = x.Name, K = 2 })).GroupBy(x => x.K).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: optional joined number"] = s => S(s.Rows.Select(x => new { x.Id, L = x.Ref == null ? null : (int?)x.Ref.Num }).Concat(s.Others.Select(x => new { x.Id, L = x.Opt })).GroupBy(x => x.L).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: enum key"] = s => S(s.Rows.Select(x => new { x.Kind }).Concat(s.Rows.Select(x => new { x.Kind })).GroupBy(x => x.Kind).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: constant enum key"] = s => S(s.Rows.Select(x => new { K = Kind.High }).Concat(s.Rows.Select(x => new { K = x.Kind })).GroupBy(x => x.K).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: text enum key"] = s => S(s.Rows.Select(x => new { x.Text }).Concat(s.Others.Select(x => new { x.Text })).GroupBy(x => x.Text).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: text enum count"] = s => S(s.Rows.Select(x => new { x.Text }).Concat(s.Others.Select(x => new { x.Text })).GroupBy(x => x.Text).Select(g => g.Count())),
        ["grouped after: guid key"] = s => S(s.Rows.Select(x => new { x.G }).Concat(s.Rows.Select(x => new { x.G })).GroupBy(x => x.G).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: uint enum key"] = s => S(s.Rows.Select(x => new { x.U }).Concat(s.Rows.Select(x => new { x.U })).GroupBy(x => x.U).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: decimal key and sum"] = s => S(s.Rows.Select(x => new { x.Price }).Concat(s.Rows.Select(x => new { x.Price })).GroupBy(x => x.Price).Select(g => new { g.Key, N = g.Sum(x => x.Price) })),
        ["grouped after: date max"] = s => S(s.Rows.Select(x => new { x.Name, x.When }).Concat(s.Rows.Select(x => new { x.Name, x.When })).GroupBy(x => x.Name).Select(g => new { g.Key, M = g.Max(x => x.When) })),
        ["grouped after: values list"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Select(x => x.Value).ToList() }).AsEnumerable().Select(x => x.Key + ":" + S(x.L))),
        ["grouped after: groups counted"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Count(),
        ["grouped after: group rows counted"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() }).Count(x => x.N > 1),
        ["grouped after: group rows summed"] = s => "" + s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() }).Sum(x => x.N),
        ["grouped after: element selector"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name, x => x.Value).Select(g => new { g.Key, N = g.Sum() })),
        ["grouped after: select after"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() }).Select(x => new { M = x.N * 2 })),
        ["grouped after: dto"] = s => S(s.Rows.Select(x => new Shape { V = x.Value, W = x.Name }).Concat(s.Others.Select(x => new Shape { V = x.Value, W = x.Name })).GroupBy(x => x.W).Select(g => new { g.Key, N = g.Sum(x => x.V) })),
        ["nested member"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Value } })).GroupBy(x => x.N.Value).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: length key"] = s => S(s.Rows.Where(x => x.Name != null).Select(x => new { x.Name }).Concat(s.Others.Where(x => x.Name != null).Select(x => new { x.Name })).GroupBy(x => x.Name!.Length).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: coalesced key"] = s => S(s.Rows.Select(x => new { x.Name }).Concat(s.Others.Select(x => new { x.Name })).GroupBy(x => x.Name ?? "none").Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: conditional key"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Value > 2 ? "high" : "low").Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: bool key"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name == null).Select(g => new { g.Key, N = g.Count() })),
        ["nested where"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Value } })).Where(x => x.N.Value > 2)),
        ["nested order"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Value } })).OrderBy(x => x.N.Value).ThenByDescending(x => x.Id), false),
        ["nested name where null"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Name } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Name } })).Where(x => x.N.Name == null)),
        ["nested name where not a"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Name } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Name } })).Where(x => x.N.Name != "a")),
        ["nested sum"] = s => "" + s.Rows.Select(x => new { x.Id, N = new { x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Value } })).Sum(x => x.N.Value),
        ["nested optional"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Opt } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Opt } })).Where(x => !(x.N.Opt < 3))),
        ["nested text enum where"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Text } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Text } })).Where(x => x.N.Text == Kind.High)),
        ["nested guid where"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.G } }).Concat(s.Rows.Select(x => new { x.Id, N = new { x.G } })).Where(x => x.N.G == Guid.Empty)),
        ["nested char and a constant"] = s => S(s.Rows.Select(x => new { x.Id, N = new { C = x.Code.FirstOrDefault() } }).Concat(s.Rows.Select(x => new { x.Id, N = new { C = 'y' } }))),
        ["nested groups"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => new { g.Key, N = new { C = g.Count() } }).Concat(s.Others.Select(x => new { Key = x.Id, N = new { C = x.Value } })).Where(x => x.N.C > 1)),
        ["nested groups, null"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => new { g.Key, N = new { C = g.Max(x => x.Name) } }).Concat(s.Others.Select(x => new { Key = x.Id, N = new { C = x.Name } })).Where(x => x.N.C == null)),
        ["nested in a chain"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Value } })).Concat(s.Rows.Select(x => new { x.Id, N = new { Value = x.Id } })).Where(x => x.N.Value > 2)),
        ["nested sum in group"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Value } })).GroupBy(x => x.Id).Select(g => new { g.Key, N = g.Sum(x => x.N.Value) })),
        ["grouped after: bare ids"] = s => S(s.Rows.Select(x => x.Id).Concat(s.Others.Select(x => x.Id)).GroupBy(x => x).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: bare nullable self aggregates"] = s => S(s.Rows.Select(x => x.Opt).Concat(s.Others.Select(x => x.Opt)).GroupBy(x => x == null).Select(g => new { g.Key, S = g.Sum(), M = g.Max(), I = g.Min(), A = g.Average(), N = g.Count() })),
        ["grouped after: bare enum max"] = s => S(s.Rows.Select(x => x.Kind).Concat(s.Rows.Select(x => x.Kind)).GroupBy(x => 1).Select(g => g.Max())),
        ["grouped after: bare name max"] = s => S(s.Rows.Select(x => x.Name).Concat(s.Others.Select(x => x.Name)).GroupBy(x => x == null).Select(g => new { g.Key, M = g.Max() })),
        ["grouped after: id alias key"] = s => S(s.Rows.Select(x => new { _id = x.Value }).Concat(s.Others.Select(x => new { _id = x.Value })).GroupBy(x => x._id).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: union then group count"] = s => S(s.Rows.Select(x => new { x.Value }).Union(s.Others.Select(x => new { x.Value })).GroupBy(x => x.Value % 2).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: distinct where concat group"] = s => S(s.Rows.Select(x => new { x.Value }).Distinct().Where(x => x.Value > 1).Concat(s.Others.Select(x => new { x.Value })).GroupBy(x => x.Value).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: dates day"] = s => S(s.Rows.Select(x => new { x.When, x.Id }).Concat(s.Rows.Select(x => new { x.When, x.Id })).GroupBy(x => x.When).Select(g => new { D = g.Key, N = g.Count() })),
        ["grouped after: contains key"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).Where(x => new[] { 1, 9 }.Contains(x.Value)).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() })),
        ["nested same text, union"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Text } }).Union(s.Others.Select(x => new { x.Id, N = new { x.Text } }))),
        ["nested null and missing union"] = s => S(s.Others.Select(x => new { N = new { x.Name } }).Union(s.Rows.Select(x => new { N = new { x.Name } }))),
        ["nested null and missing distinct"] = s => S(s.Others.Select(x => new { N = new { x.Name } }).Distinct()),
        ["nested null and missing distinct, tail"] = s => S(s.Others.Where(x => x.Id > 2).Select(x => new { N = new { x.Name } }).Distinct()),
        ["nested null and missing, itself"] = s => S(s.Others.Where(x => x.Id > 2).Select(x => new { N = new { x.Name } }).Union(s.Others.Where(x => x.Id > 2).Select(x => new { N = new { x.Name } }))),
        ["nested null and missing, twice"] = s => S(s.Others.Where(x => x.Id > 2).Select(x => new { N = new { M = new { x.Name } } }).Union(s.Others.Where(x => x.Id > 2).Select(x => new { N = new { M = new { x.Name } } }))),
        ["nested null and missing intersect"] = s => S(s.Others.Where(x => x.Id == 4).Select(x => new { N = new { x.Name } }).Intersect(s.Rows.Select(x => new { N = new { x.Name } }))),
        ["nested null and missing except"] = s => S(s.Rows.Select(x => new { N = new { x.Name } }).Except(s.Others.Where(x => x.Id == 4).Select(x => new { N = new { x.Name } }))),
        ["nested distinct union"] = s => S(s.Others.Where(x => x.Id > 2).Select(x => new { N = new { x.Name } }).Distinct().Union(s.Rows.Select(x => new { N = new { x.Name } }))),
        ["nested concat distinct"] = s => S(s.Others.Where(x => x.Id > 2).Select(x => new { N = new { x.Name } }).Concat(s.Rows.Select(x => new { N = new { x.Name } })).Distinct()),
        ["grouped after: distinct, computed second"] = s => S(s.Rows.Select(x => new { V = x.Opt }).Distinct().Concat(s.Others.Select(x => new { V = x.Opt * 2 })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: distinct, enums"] = s => S(s.Rows.Select(x => new { x.Text }).Distinct().Concat(s.Others.Select(x => new { x.Text })).GroupBy(x => x.Text).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: distinct, guids"] = s => S(s.Rows.Select(x => new { x.G }).Distinct().Concat(s.Rows.Select(x => new { x.G })).GroupBy(x => x.G).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: distinct union names"] = s => S(s.Rows.Select(x => new { x.Name }).Distinct().Union(s.Others.Select(x => new { x.Name })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: grouped max union names"] = s => S(s.Rows.GroupBy(x => x.Id).Select(g => new { V = g.Max(x => x.Name) }).Union(s.Others.Select(x => new { V = x.Name })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: grouped, tag"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => new { K = "a", N = g.Count() }).Concat(s.Others.Select(x => new { K = "b", N = x.Value })).GroupBy(x => x.K).Select(g => new { g.Key, N = g.Sum(x => x.N) })),
        ["grouped after: distinct, tag"] = s => S(s.Rows.Select(x => new { K = "a", x.Value }).Distinct().Concat(s.Others.Select(x => new { K = "b", x.Value })).GroupBy(x => x.K).Select(g => new { g.Key, N = g.Sum(x => x.Value) })),
        ["joined nested there"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, N = new { x.Ref!.Num } }).Concat(s.Others.Select(x => new { x.Id, N = new { Num = x.Value } }))),
        ["whole key beside constructed"] = s => S(s.Rows.GroupBy(x => new { x.Value, K = x.Kind }).Select(g => new { g.Key, N = g.Count() }).Union(s.Rows.Select(x => new { Key = new { x.Value, K = x.Kind }, N = 1 }))),
        ["constructed beside whole key"] = s => S(s.Rows.Select(x => new { Key = new { x.Value, K = x.Kind }, N = 1 }).Union(s.Rows.GroupBy(x => new { x.Value, K = x.Kind }).Select(g => new { g.Key, N = g.Count() }))),
        ["whole key with nulls beside constructed"] = s => S(s.Others.GroupBy(x => new { x.Name, x.Opt }).Select(g => new { g.Key, N = 1 }).Union(s.Others.Select(x => new { Key = new { x.Name, x.Opt }, N = 1 }))),
        ["distinct own date"] = s => S(s.Rows.Select(x => new { D = x.When }).Distinct().Concat(s.Rows.Select(x => new { D = x.When })).GroupBy(x => x.D).Select(g => new { D = g.Key, N = g.Count() })),
        ["member of whole key"] = s => S(s.Rows.GroupBy(x => new { x.Value, x.Name }).Select(g => new { g.Key, N = g.Count() }).Concat(s.Others.GroupBy(x => new { x.Value, x.Name }).Select(g => new { g.Key, N = g.Count() })).GroupBy(x => x.Key.Value).Select(g => new { g.Key, N = g.Count() })),
        ["distinct float"] = s => S(s.Rows.Select(x => new { D = (float)x.Value }).Distinct().Concat(s.Rows.Select(x => new { D = (float)x.Id })).GroupBy(x => x.D).Select(g => new { g.Key, N = g.Count() })),
        ["distinct long convert"] = s => S(s.Rows.Select(x => new { D = (long)x.Value }).Distinct().Concat(s.Rows.Select(x => new { D = (long)x.Id })).GroupBy(x => x.D).Select(g => new { g.Key, N = g.Count() })),
        ["distinct long computed"] = s => S(s.Rows.Select(x => new { D = (long)x.Value * 2 }).Distinct().Concat(s.Rows.Select(x => new { D = (long)x.Id })).GroupBy(x => x.D).Select(g => new { g.Key, N = g.Count() })),
        ["grouped average"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => new { D = g.Average(x => x.Id) }).Concat(s.Rows.Select(x => new { D = (double)x.Id })).GroupBy(x => x.D).Select(g => new { g.Key, N = g.Count() })),
        ["grouped sum of sums"] = s => S(s.Rows.GroupBy(x => x.Name).Select(g => new { g.Key, D = g.Sum(x => x.Price) }).Concat(s.Rows.GroupBy(x => x.Name).Select(g => new { g.Key, D = g.Sum(x => x.Price) })).GroupBy(x => x.Key).Select(g => new { g.Key, N = g.Sum(x => x.D) })),
        ["where on a key member"] = s => S(s.Rows.GroupBy(x => new { x.Value, x.Name }).Select(g => new { g.Key, N = g.Count() }).Concat(s.Others.GroupBy(x => new { x.Value, x.Name }).Select(g => new { g.Key, N = g.Count() })).Where(x => x.Key.Name == null)),
        ["key member beside constructed"] = s => S(s.Rows.GroupBy(x => new { x.Value, x.Name }).Select(g => new { g.Key, N = g.Count() }).Concat(s.Others.Select(x => new { Key = new { x.Value, x.Name }, N = 1 })).Where(x => x.Key.Value > 2)),
        ["mixed widths summed"] = s => S(s.Rows.Select(x => new { x.Name, V = (long)x.Value }).Concat(s.Others.Select(x => new { x.Name, V = (long)x.Id * 3 })).GroupBy(x => x.Name).Select(g => new { g.Key, S = g.Sum(x => x.V), A = g.Average(x => x.V), M = g.Max(x => x.V), N = g.Count(x => x.V > 2), H = g.Sum(x => x.V / 2) })),
        ["doubles"] = s => S(s.Rows.Select(x => new { x.Name, V = (double)x.Value }).Concat(s.Others.Select(x => new { x.Name, V = x.Id * 0.5 })).GroupBy(x => x.Name).Select(g => new { g.Key, S = g.Sum(x => x.V), H = g.Sum(x => x.V / 2) })),
        ["decimals"] = s => S(s.Rows.Select(x => new { x.Name, V = x.Price }).Concat(s.Others.Select(x => new { x.Name, V = (decimal)x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, S = g.Sum(x => x.V), H = g.Sum(x => x.V / 2), A = g.Average(x => x.V) })),
        ["decimal key"] = s => S(s.Rows.Select(x => new { V = (decimal)x.Value }).Concat(s.Others.Select(x => new { V = (decimal)x.Id })).GroupBy(x => x.V / 2).Select(g => new { g.Key, N = g.Count() })),
        ["nullable widths"] = s => S(s.Rows.Select(x => new { V = (long?)x.Opt }).Concat(s.Others.Select(x => new { V = (long?)x.Value })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() })),
        ["nested same chars"] = s => S(s.Rows.GroupBy(x => x.Code).Select(g => new { N = new { C = g.Key.FirstOrDefault(), T = 1 } }).Union(s.Rows.GroupBy(x => x.Code).Select(g => new { N = new { C = g.Key.FirstOrDefault(), T = 1 } }))),
        ["grouped after: mixed int types"] = s => S(s.Rows.Select(x => new { V = (long)x.Value }).Concat(s.Others.Select(x => new { V = (long)x.Id })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() }))
    };

    // These have no translation yet.
    private static readonly Dictionary<string, Func<ISource, string>> Refused = new()
    {
        ["only constants of a join, counted"] = s => "" + s.Rows.Where(x => x.Ref != null && x.Ref.Num == 10).Select(x => new { K = 1 }).Distinct().Count(),
        ["only constants of a join, distinct"] = s => S(s.Rows.Where(x => x.Ref != null && x.Ref.Num == 10).Select(x => new { K = 1 }).Distinct().Concat(s.Others.Select(x => new { K = x.Value }))),
        ["only constants of a join"] = s => S(s.Rows.Where(x => x.Ref != null && x.Ref.Num == 10).Select(x => new { K = 1 }).Concat(s.Others.Select(x => new { K = x.Value }))),
        ["characters after constant characters"] = s => S(s.Rows.Select(x => 'x').Concat(s.Others.Select(x => 'a')).Union(s.Rows.Select(x => x.Code.FirstOrDefault()))),
        ["characters before constant characters"] = s => S(s.Rows.Select(x => x.Code.FirstOrDefault()).Union(s.Rows.Select(x => 'x').Concat(s.Others.Select(x => 'a')))),
        ["joined constant named like another member but for case"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { k = "r", K = x.Ref!.Label }).Concat(s.Others.GroupBy(x => x.Name).Select(g => new { k = "o", K = g.Key }))),
        ["grouped constant date"] = s => { var d = Date; return S(s.Rows.GroupBy(x => x.Value).Select(g => new { D = d, C = g.Count() }).Concat(s.Others.Select(x => new { D = d, C = x.Value })).AsEnumerable().Select(x => x.D.Kind + ":" + x.C)); },
        ["joined array of each row, distinct"] = s => "" + s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, A = new[] { 1 } }).Distinct().Count(),
        ["constant enum of uint beside a column"] = s => S(s.Rows.Select(x => new { K = UE.Big }).Union(s.Rows.Select(x => new { K = x.U }))),
        ["filter on a member of a record"] = s => S(s.Rows.Select(x => new Rec(x.Value, "a")).Concat(s.Others.Select(x => new Rec(x.Value, "b"))).Where(x => x.B == "b")),
        ["constant ulong"] = s => { ulong v = ulong.MaxValue; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = v }))); },
        ["constant enum of uint"] = s => { var v = UE.Big; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = UE.One }))); },
        ["constant object"] = s => { object v = 5; return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = (object)x.Value }))); },
        ["constant date only"] = s => { var v = new DateOnly(2024, 1, 2); return S(s.Rows.Select(x => new { x.Id, V = v }).Union(s.Others.Select(x => new { x.Id, V = v }))); },
        ["nested constant"] = s => S(s.Rows.Select(x => new { x.Id, N = new { K = 1 } }).Concat(s.Others.Select(x => new { x.Id, N = new { K = x.Value } }))),
        ["joined constant filtered after a distinct"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Ref!.Num, K = 3 }).Distinct().Where(x => x.K == 4)),
        // EF makes one parameter of a construction that reads nothing of the row.
        ["captured object"] = s => { var k = 1; return S(s.Rows.Select(x => new { K = k }).Concat(s.Others.Select(x => new { K = x.Value }))); },
        // A constant or captured value that the document gives back differently, or not by its type alone.
        ["constant guid"] = s => { var g = Guid1; return S(s.Rows.Select(x => new { x.Id, G = g }).Concat(s.Rows.Select(x => new { x.Id, x.G }))); },
        ["enum as text beside a constant"] = s => S(s.Rows.Select(x => new { x.Id, T = Kind.High }).Concat(s.Others.Select(x => new { x.Id, T = x.Text }))),
        ["constant char and a character"] = s => { var c = 'x'; return S(s.Rows.Select(x => new { x.Id, C = c }).Concat(s.Rows.Where(x => x.Code != "").Select(x => new { x.Id, C = x.Code[0] }))); },
        ["constant timespan"] = s => { var t = TimeSpan.FromHours(1); return S(s.Rows.Select(x => new { x.Id, T = t }).Concat(s.Others.Select(x => new { x.Id, T = t }))); },
        ["constant date"] = s => { var d = Date; return S(s.Rows.Select(x => new { x.Id, D = d }).Concat(s.Others.Select(x => new { x.Id, D = d }))); },
        // Reading a null as a non-nullable value throws. These don't read it, so an answer would hide it.
        ["filter on the value of a null"] = s => S(s.Rows.Select(x => new { V = x.Opt!.Value })
            .Concat(s.Others.Select(x => new { V = x.Value })).Where(x => x.V > 0)),
        ["count by the value of a null in the second operand"] = s => "" + s.Rows.Select(x => new { V = x.Value })
            .Concat(s.Others.Select(x => new { V = x.Opt!.Value })).Count(x => x.V < 5),
        ["sum of the value of a null"] = s => "" + s.Rows.Select(x => new { V = x.Opt!.Value })
            .Concat(s.Others.Select(x => new { V = x.Value })).Sum(x => x.V),
        ["first by the value of a null"] = s => "" + s.Rows.Select(x => new { V = (int)x.Opt! })
            .Concat(s.Others.Select(x => new { V = x.Value })).OrderByDescending(x => x.V).First(),
        ["bare sum of the value of a null"] = s => "" + s.Rows.Select(x => x.Value)
            .Concat(s.Others.Select(x => x.Opt!.Value)).Sum(),
        ["bare average with a missing owned object"] = s => "" + s.Rows.Select(x => x.Value)
            .Concat(s.Rows.Select(x => x.Own!.Num)).Average(),
        ["bare maximum with a missing owned object"] = s => "" + s.Rows.Select(x => x.Value)
            .Concat(s.Rows.Select(x => x.Own!.Num)).Max(),
        ["reference read on the branch where it is missing"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null ? 0 : x.Ref!.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["reference that only one side of an or tests"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null || x.Id > 1 ? x.Ref!.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        // The key can name a document that is not there.
        ["reference whose key is tested"] = s => S(s.Rows.Select(x => new { x.Id, V = x.RefId == null ? 0 : x.Ref!.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["reference read where another one is tested"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Second!.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["negated flag of a missing reference"] = s => S(s.Rows.Select(x => new { x.Id, V = !x.Ref!.Active }).Concat(s.Others.Select(x => new { x.Id, V = x.Value > 5 })).Where(x => x.V)),
        ["negated flag of a missing reference, in the second operand"] = s => S(s.Others.Select(x => new { x.Id, V = x.Value > 5 }).Concat(s.Rows.Select(x => new { x.Id, V = !x.Ref!.Active })).Where(x => x.V)),
        ["negated flag of a missing reference, counted"] = s => "" + s.Rows.Select(x => new { x.Id, V = !x.Ref!.Active }).Concat(s.Others.Select(x => new { x.Id, V = x.Value > 5 })).Count(x => x.V),
        ["negated flag of a missing reference, grouped"] = s => S(s.Rows.Select(x => new { x.Id, V = !x.Ref!.Active }).Concat(s.Others.Select(x => new { x.Id, V = x.Value > 5 })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() })),
        ["negated flag of a missing reference, on one branch"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Id > 1 ? !x.Ref!.Active : false }).Concat(s.Others.Select(x => new { x.Id, V = x.Value > 5 })).Where(x => x.V)),
#pragma warning disable CS0472 // Always true, which is the point.
        ["reference whose test is compared with null"] = s => S(s.Rows.Select(x => new { x.Id, V = ((bool?)(x.Ref == null)) != null ? x.Ref!.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
#pragma warning restore CS0472
        // Its value has a branch for null (MissingBoolNegation), which is not known never to be taken. `x.Ref == null ? false : !x.Ref.Active` is translated.
        ["tested reference and its negated flag"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref != null && !x.Ref.Active }).Concat(s.Others.Select(x => new { x.Id, V = x.Value > 5 })).Where(x => !x.V)),
        ["reference whose flag is tested"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref!.Active ? x.Ref.Num : 0 }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["reference of a tested reference"] = s => S(s.Rows.Select(x => new { x.Id, V = x.Ref == null ? 0 : x.Ref.Parent!.Num }).Concat(s.Others.Select(x => new { x.Id, V = x.Value })).Where(x => x.V < 6)),
        ["computed value of a missing reference"] = s => S(s.Rows.Select(x => new { V = x.Ref!.Num * 2 })
            .Concat(s.Others.Select(x => new { V = x.Value })).Where(x => x.V > 5)),
        ["computed value of a missing owned object"] = s => "" + s.Rows.Select(x => new { V = x.Own!.Num * 2 })
            .Concat(s.Others.Select(x => new { V = x.Value })).Count(x => x.V < 100),
        ["group by the value of a null"] = s => "" + s.Rows.Select(x => new { V = x.Value })
            .Concat(s.Rows.GroupBy(x => x.Opt!.Value).Select(g => new { V = g.Key })).Count(x => x.V < 100),
        ["group maximum of the value of a null"] = s => "" + s.Rows.Select(x => new { V = x.Value })
            .Concat(s.Rows.GroupBy(x => x.Id).Select(g => new { V = g.Max(y => y.Opt!.Value) })).Count(x => x.V < 100),
        ["distinct value of a null"] = s => "" + s.Rows.Select(x => new { V = x.Value })
            .Concat(s.Rows.Select(x => new { V = x.Opt!.Value }).Distinct()).Count(x => x.V < 100),
        ["distinct first, then the value of a null"] = s => S(s.Rows.Select(x => new { V = x.Value }).Distinct()
            .Concat(s.Others.Select(x => new { V = x.Opt!.Value })).Where(x => x.V < 3)),

        ["length of a possibly null string"] = s => S(s.Rows.Where(x => x.Name != null).Select(x => new { N = x.Name!.Length })
            .Concat(s.Others.Select(x => new { N = x.Value })).Where(x => x.N < 5)),
        ["enum string order"] = s => S(s.Rows.Select(x => new { x.Id, x.Text })
            .Concat(s.Others.Select(x => new { x.Id, x.Text })).OrderBy(x => x.Text).ThenBy(x => x.Id), false),
        ["max text"] = s => "" + s.Rows.Select(x => new { x.Id, x.Text })
            .Concat(s.Others.Select(x => new { x.Id, x.Text })).Max(x => x.Text),
        ["join src num lt"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, N = x.Ref!.Num })
            .Concat(s.Others.Select(x => new { x.Id, N = x.Value })).Where(x => x.N < 11)),
        ["client leaf"] = s => S(s.Rows.Select(x => new { Value = AddHundred(x.Value) })
            .Concat(s.Others.Select(x => new { Value = AddHundred(x.Value) })).Where(x => x.Value > 104)),
        ["client leaf count"] = s => "" + s.Rows.Select(x => new { Value = AddHundred(x.Value) })
            .Concat(s.Others.Select(x => new { Value = AddHundred(x.Value) })).Count(),
        ["upper leaf"] = s => S(s.Rows.Select(x => new { N = x.Name!.ToUpper() })
            .Concat(s.Others.Select(x => new { N = x.Name!.ToUpper() })).Where(x => x.N == "A")),
        ["member computed by the type"] = s => S(s.Rows.Select(x => new Shape { V = x.Value, W = x.Name })
            .Concat(s.Others.Select(x => new Shape { V = x.Value, W = x.Name })).Where(x => x.Twice > 8)),

        // A GroupBy of the combined rows, and members of an object that both operands make.
        ["grouped after: joined number"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new { x.Id, L = x.Ref!.Num }).Concat(s.Others.Select(x => new { x.Id, L = x.Value })).GroupBy(x => x.L).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: joined number missing"] = s => S(s.Rows.Select(x => new { x.Id, L = x.Ref!.Num }).Concat(s.Others.Select(x => new { x.Id, L = x.Value })).GroupBy(x => x.L).Select(g => g.Count())),
        ["grouped after: text enum max"] = s => S(s.Rows.Select(x => new { x.Id, x.Text }).Concat(s.Others.Select(x => new { x.Id, x.Text })).GroupBy(x => x.Id).Select(g => new { g.Key, M = g.Max(x => x.Text) })),
        ["grouped after: date key"] = s => S(s.Rows.Select(x => new { x.When }).Concat(s.Rows.Select(x => new { x.When })).GroupBy(x => x.When).Select(g => new { g.Key, g.Key.Kind, N = g.Count() })),
        ["grouped after: date year"] = s => S(s.Rows.Select(x => new { x.When }).Concat(s.Rows.Select(x => new { x.When })).GroupBy(x => x.When.Year).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: to list"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, L = g.ToList() }).AsEnumerable().Select(x => x.Key + ":" + S(x.L))),
        ["grouped after: first by value"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, F = g.OrderByDescending(x => x.Value).First().Value })),
        ["grouped after: first row"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => g.OrderByDescending(x => x.Value).First())),
        ["grouped after: distinct after"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { N = g.Count() }).Distinct()),
        ["grouped after: group again"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x.Name).Select(g => new { g.Key, N = g.Count() }).GroupBy(x => x.N).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: concat after"] = s => S(s.Rows.Select(x => new { x.Value }).Concat(s.Others.Select(x => new { x.Value })).GroupBy(x => x.Value).Select(g => new { g.Key, N = g.Count() }).Concat(s.Others.Select(x => new { Key = x.Id, N = x.Value }))),
        ["grouped after: as second operand"] = s => S(s.Others.Select(x => new { Key = x.Id, N = x.Value }).Concat(s.Rows.Select(x => new { x.Value }).Concat(s.Others.Select(x => new { x.Value })).GroupBy(x => x.Value).Select(g => new { g.Key, N = g.Count() }))),
        ["grouped after: dto computed member"] = s => S(s.Rows.Select(x => new Shape { V = x.Value, W = x.Name }).Concat(s.Others.Select(x => new Shape { V = x.Value, W = x.Name })).GroupBy(x => x.Twice).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: record"] = s => S(s.Rows.Select(x => new Rec(x.Value, "a")).Concat(s.Others.Select(x => new Rec(x.Value, "b"))).GroupBy(x => x.B).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: client leaf"] = s => S(s.Rows.Select(x => new { V = AddHundred(x.Value) }).Concat(s.Others.Select(x => new { V = AddHundred(x.Value) })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: client leaf, second"] = s => S(s.Rows.Select(x => new { V = x.Value, W = 1 }).Concat(s.Others.Select(x => new { V = AddHundred(x.Value), W = 2 })).GroupBy(x => x.W).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: upper leaf"] = s => S(s.Rows.Select(x => new { V = x.Name!.ToUpper() }).Concat(s.Others.Select(x => new { V = x.Name!.ToUpper() })).GroupBy(x => x.V).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: upper key"] = s => S(s.Rows.Where(x => x.Name != null).Select(x => new { x.Name }).Concat(s.Others.Where(x => x.Name != null).Select(x => new { x.Name })).GroupBy(x => x.Name!.ToUpper()).Select(g => new { g.Key, N = g.Count() })),
        ["nested twice"] = s => S(s.Rows.Select(x => new { x.Id, N = new { M = new { x.Value } } }).Concat(s.Others.Select(x => new { x.Id, N = new { M = new { x.Value } } })).Where(x => x.N.M.Value > 2)),
        ["nested mixed enums"] = s => S(s.Rows.Select(x => new { x.Id, N = new { K = x.Text } }).Concat(s.Rows.Select(x => new { x.Id, N = new { K = x.Kind } }))),
        ["nested mixed enums, union"] = s => S(s.Rows.Select(x => new { x.Id, N = new { K = x.Kind } }).Union(s.Rows.Select(x => new { x.Id, N = new { K = x.Text } }))),
        ["nested mixed enums, where"] = s => S(s.Rows.Select(x => new { x.Id, N = new { K = x.Kind } }).Concat(s.Rows.Select(x => new { x.Id, N = new { K = x.Text } })).Where(x => x.N.K == Kind.High)),
        ["nested char, where"] = s => S(s.Rows.Select(x => new { x.Id, N = new { C = x.Code.FirstOrDefault() } }).Concat(s.Rows.Select(x => new { x.Id, N = new { C = x.Code.FirstOrDefault() } })).Where(x => x.N.C == 'b')),
        ["nested second constant"] = s => S(s.Rows.Select(x => new { x.Id, N = new { K = x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { K = 7 } })).Where(x => x.N.K == 7)),
        ["nested distinct"] = s => S(s.Rows.Select(x => new { N = new { x.Value } }).Distinct().Concat(s.Others.Select(x => new { N = new { x.Value } })).Where(x => x.N.Value > 2)),
        ["nested second distinct"] = s => S(s.Others.Select(x => new { N = new { x.Value } }).Concat(s.Rows.Select(x => new { N = new { x.Value } }).Distinct()).Where(x => x.N.Value > 2)),
        ["nested value of a null, then grouped"] = s => S(s.Rows.Select(x => new { x.Id, N = new { V = x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { V = x.Opt!.Value } })).Where(x => x.N.V < 5)),
        ["nested value of a null grouped, then grouped"] = s => S(s.Rows.Select(x => new { x.Id, N = new { V = x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { V = x.Opt!.Value } })).GroupBy(x => x.N.V).Select(g => g.Count())),
        ["nested whole key"] = s => S(s.Rows.Select(x => new { x.Id, N = new { x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { x.Value } })).GroupBy(x => x.N).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: whole row key"] = s => S(s.Rows.Select(x => new { x.Name, x.Value }).Concat(s.Others.Select(x => new { x.Name, x.Value })).GroupBy(x => x).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: entity projection, first"] = s => S(s.Rows.Select(x => new Other { Id = x.Value, Name = x.Name }).Concat(s.Others.Select(x => new Other { Id = x.Id, Name = x.Name })).GroupBy(x => x.Name).Select(g => g.First()).AsEnumerable().Select(x => x.Name)),
        ["grouped after: bare self aggregates"] = s => S(s.Rows.Select(x => x.Value).Concat(s.Others.Select(x => x.Value)).GroupBy(x => x % 2).Select(g => new { g.Key, S = g.Sum(), M = g.Max(), I = g.Min(), A = g.Average(), N = g.Count(), D = g.Distinct().Count() })),
        ["grouped after: bare text enum max"] = s => S(s.Rows.Select(x => x.Text).Concat(s.Others.Select(x => x.Text)).GroupBy(x => 1).Select(g => g.Max())),
        ["grouped after: char key"] = s => S(s.Rows.Select(x => new { C = x.Code.FirstOrDefault() }).Concat(s.Rows.Select(x => new { C = x.Code.FirstOrDefault() })).GroupBy(x => x.C).Select(g => new { g.Key, N = g.Count() })),
        ["grouped after: dates mixed constant"] = s => S(s.Rows.Select(x => new { D = x.When, x.Id }).Concat(s.Rows.Select(x => new { D = new DateTime(2024, 1, 1, 5, 0, 0, DateTimeKind.Local), x.Id })).GroupBy(x => x.D).Select(g => new { D = g.Key, N = g.Count() })),
        ["nested mixed enums, distinct"] = s => S(s.Rows.Select(x => new { N = new { K = x.Kind } }).Distinct().Union(s.Rows.Select(x => new { N = new { K = x.Text } }).Distinct())),
        ["nested mixed enums, grouped"] = s => S(s.Rows.GroupBy(x => new { x.Id, x.Kind }).Select(g => new { g.Key.Id, N = new { K = g.Key.Kind } }).Union(s.Rows.GroupBy(x => new { x.Id, x.Text }).Select(g => new { g.Key.Id, N = new { K = g.Key.Text } }))),
        ["nested char and a character, union"] = s => S(s.Rows.Select(x => new { x.Id, N = new { C = x.Code.FirstOrDefault() } }).Union(s.Rows.Select(x => new { x.Id, N = new { C = x.Code == "" ? '\0' : x.Code[0] } }))),
        ["nested char column and constant"] = s => S(s.Rows.Select(x => new { x.Id, N = new { C = x.Code.FirstOrDefault(), x.Id } }).Union(s.Rows.Select(x => new { x.Id, N = new { C = 'b', x.Id } }))),
        ["owned beside constructed"] = s => S(s.Rows.Select(x => new { x.Id, N = x.Own }).Union(s.Rows.Select(x => new { x.Id, N = (Owned?)new Owned { Num = x.Value } })).AsEnumerable().Select(x => x.Id + ":" + x.N?.Num)),
        ["constructed beside owned"] = s => S(s.Rows.Select(x => new { x.Id, N = (Owned?)new Owned { Num = x.Value } }).Concat(s.Rows.Select(x => new { x.Id, N = x.Own })).AsEnumerable().Select(x => x.Id + ":" + x.N?.Num)),
        ["record where"] = s => S(s.Rows.Select(x => new Rec(x.Value, x.Name!)).Concat(s.Others.Select(x => new Rec(x.Value, x.Name!))).Where(x => x.A > 2)),
        ["value of a null key, then grouped"] = s => S(s.Rows.Select(x => new { V = x.Value }).Concat(s.Others.Select(x => new { V = x.Opt!.Value })).GroupBy(x => x.V).Select(g => g.Count())),
        ["value of a null summed, then grouped"] = s => S(s.Rows.Select(x => new { V = x.Value, x.Id }).Concat(s.Others.Select(x => new { V = x.Opt!.Value, x.Id })).GroupBy(x => x.Id).Select(g => g.Sum(x => x.V))),
        ["length of a null, then grouped"] = s => S(s.Rows.Select(x => new { V = x.Name!.Length }).Concat(s.Others.Select(x => new { V = x.Value })).GroupBy(x => x.V).Select(g => g.Count())),
        ["distinct, value of a null key, then grouped"] = s => S(s.Rows.Select(x => new { V = x.Value }).Distinct().Concat(s.Others.Select(x => new { V = x.Opt!.Value })).GroupBy(x => x.V).Select(g => g.Count())),
        ["distinct, value of a null summed, then grouped"] = s => S(s.Rows.Select(x => new { V = x.Value, x.Id }).Distinct().Concat(s.Others.Select(x => new { V = x.Opt!.Value, x.Id })).GroupBy(x => x.Id).Select(g => g.Sum(x => x.V))),
        ["grouped, value of a null key, then grouped"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => new { V = g.Key }).Concat(s.Others.Select(x => new { V = x.Opt!.Value })).GroupBy(x => x.V).Select(g => g.Count())),
        ["grouped, value of a null summed, then grouped"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => new { V = g.Key, I = g.Count() }).Concat(s.Others.Select(x => new { V = x.Opt!.Value, I = x.Id })).GroupBy(x => x.I).Select(g => g.Sum(x => x.V))),
        ["grouped after: distinct, dates"] = s => S(s.Rows.Select(x => new { x.When }).Distinct().Concat(s.Rows.Select(x => new { x.When })).GroupBy(x => x.When).Select(g => new { g.Key, g.Key.Kind, N = g.Count() })),
        ["nested value of a null, second"] = s => S(s.Rows.Select(x => new { x.Id, N = new { V = x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { V = x.Opt!.Value } }))),
        ["nested owned second"] = s => S(s.Others.Select(x => new { x.Id, N = new { V = x.Value } }).Concat(s.Rows.Select(x => new { x.Id, N = new { V = x.Own!.Num } }))),
        ["nested length second"] = s => S(s.Rows.Select(x => new { x.Id, N = new { V = x.Value } }).Concat(s.Others.Select(x => new { x.Id, N = new { V = x.Name!.Length } }))),
        ["first row where id"] = s => S(s.Others.Select(x => new Other { Id = x.Id, Name = x.Name }).Concat(s.Others.Select(x => new Other { Id = x.Id, Name = x.Name })).GroupBy(x => x.Name).Select(g => g.First()).Where(x => x.Id == 2).AsEnumerable().Select(x => x.Id)),
        ["first row id"] = s => S(s.Others.Select(x => new Other { Id = x.Id, Name = x.Name }).Concat(s.Others.Select(x => new Other { Id = x.Id, Name = x.Name })).GroupBy(x => x.Id).Select(g => g.First()).AsEnumerable().Select(x => x.Id + ":" + x.Name)),
        ["distinct first row where id"] = s => S(s.Others.Select(x => new Other { Id = x.Id, Name = x.Name }).Distinct().GroupBy(x => x.Id).Select(g => g.First()).Where(x => x.Id == 2).AsEnumerable().Select(x => x.Id)),
        ["first row, length of a null"] = s => S(s.Others.Select(x => new Other { Id = x.Id, Value = x.Name!.Length }).Concat(s.Others.Select(x => new Other { Id = x.Id + 10, Value = x.Value })).GroupBy(x => x.Id).Select(g => g.First()).AsEnumerable().Select(x => x.Id + ":" + x.Value)),
        ["first row of joined"] = s => S(s.Rows.Where(x => x.Ref != null).Select(x => new Row { Id = x.Id, Name = x.Ref!.Label }).Concat(s.Rows.Select(x => new Row { Id = x.Id, Name = x.Name })).GroupBy(x => x.Name).Select(g => g.First()).AsEnumerable().Select(x => x.Name)),
        ["whole key beside constructed, text"] = s => S(s.Rows.GroupBy(x => new { x.Value, K = x.Kind }).Select(g => new { g.Key, N = g.Count() }).Union(s.Rows.Select(x => new { Key = new { x.Value, K = x.Text }, N = 1 }))),
        ["constructed text beside whole key"] = s => S(s.Rows.Select(x => new { Key = new { x.Value, K = x.Text }, N = 1 }).Union(s.Rows.GroupBy(x => new { x.Value, K = x.Kind }).Select(g => new { g.Key, N = g.Count() }))),
        ["distinct length, sum"] = s => S(s.Rows.Select(x => x.Name!.Length).Distinct().GroupBy(x => x % 2).Select(g => g.Sum())),
        ["distinct computed date"] = s => S(s.Rows.Select(x => new { D = x.When.AddHours(1) }).Distinct().Concat(s.Rows.Select(x => new { D = x.When.AddHours(1) })).GroupBy(x => x.D).Select(g => new { g.Key, N = g.Count() })),
        ["grouped max date"] = s => S(s.Rows.GroupBy(x => x.Value).Select(g => new { D = g.Max(x => x.When) }).Concat(s.Rows.Select(x => new { D = x.When })).GroupBy(x => x.D).Select(g => new { g.Key, N = g.Count() })),
        ["time of day"] = s => S(s.Rows.Select(x => new { D = x.When.TimeOfDay }).Distinct().Concat(s.Rows.Select(x => new { D = x.When.TimeOfDay })).GroupBy(x => x.D).Select(g => new { g.Key, N = g.Count() })),
        ["count of a list"] = s => S(s.Rows.GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Select(x => x.Value).ToList() }).Concat(s.Others.GroupBy(x => x.Name).Select(g => new { g.Key, L = g.Select(x => x.Value).ToList() })).GroupBy(x => x.L.Count).Select(g => new { g.Key, N = g.Count() })),
        ["key member behind a null"] = s => S(s.Rows.GroupBy(x => new { V = x.Value }).Select(g => new { g.Key, N = g.Count() }).Concat(s.Others.GroupBy(x => new { V = x.Opt!.Value }).Select(g => new { g.Key, N = g.Count() })).GroupBy(x => x.Key.V).Select(g => g.Count())),
        ["distinct short"] = s => S(s.Rows.Select(x => new { D = (short)x.Value }).Distinct().Concat(s.Rows.Select(x => new { D = (short)x.Id })).GroupBy(x => x.D).Select(g => new { g.Key, N = g.Count() })),
        ["nested char, grouped"] = s => S(s.Rows.GroupBy(x => x.Code).Select(g => new { N = new { C = g.Key.FirstOrDefault(), T = 1 } }).Union(s.Rows.GroupBy(x => x.Id).Select(g => new { N = new { C = 'b', T = 1 } }))),
        ["nested char, grouped concat"] = s => S(s.Rows.GroupBy(x => x.Code).Select(g => new { N = new { C = g.Key.FirstOrDefault(), T = g.Count() } }).Concat(s.Rows.GroupBy(x => x.Id).Select(g => new { N = new { C = 'b', T = g.Count() } }))),
        ["grouped after: entity projection from others, distinct, first"] = s => S(s.Others.Select(x => new Other { Value = x.Id, Name = x.Name }).Distinct().GroupBy(x => x.Name).Select(g => g.OrderBy(x => x.Value).First()).AsEnumerable().Select(x => x.Name + ":" + x.Value)),
        ["grouped after: entity projection from others, first"] = s => S(s.Others.Select(x => new Other { Value = x.Id, Name = x.Name }).Concat(s.Rows.Select(x => new Other { Value = x.Id, Name = x.Name })).GroupBy(x => x.Name).Select(g => g.OrderBy(x => x.Value).First()).AsEnumerable().Select(x => x.Name + ":" + x.Value))
    };

    // The rows as text, sorted unless the query orders them.
    private static string S<T>(IEnumerable<T> query, bool sort = true)
    {
        var rows = query.ToList().Select(x => x is null ? "null" : x.ToString()!);
        return string.Join(" ", sort ? rows.OrderBy(x => x, StringComparer.Ordinal) : rows);
    }

    private static int AddHundred(int i) => i + 100;

    public enum Kind { Low, High }
    public enum UE : uint { One = 1, Big = 4000000000 }
    public enum BE : byte { A, B = 200 }
    public enum LE : long { One = 1, Big = 9000000000 }
    public record Rec(int A, string B);

    public class Ref
    {
        public int Id { get; set; }
        public int Num { get; set; }
        public string? Label { get; set; }
        public bool Active { get; set; }
        public int? Opt { get; set; }
        public Ref? Parent { get; set; }
    }

    public class Owned
    {
        public int Num { get; set; }
    }

    public class Row
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Value { get; set; }
        public int? Opt { get; set; }
        public Kind Kind { get; set; }
        public Kind Text { get; set; }
        public Guid G { get; set; }
        public DateTime When { get; set; }
        public decimal Price { get; set; }
        public int? RefId { get; set; }
        public Ref? Ref { get; set; }
        public int? SecondId { get; set; }
        public Ref? Second { get; set; }
        public Owned? Own { get; set; }
        public string Code { get; set; } = "";
        public bool Flag { get; set; }
        public bool? OptFlag { get; set; }
        public UE U { get; set; } = UE.Big;
    }

    public class Other
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Value { get; set; }
        public int? Opt { get; set; }
        public Kind Text { get; set; }
    }

    private class Shape
    {
        public int V { get; set; }
        public string? W { get; set; }
        public int Twice => V * 2;
        public override string ToString() => V + ":" + W;
    }

    public interface ISource
    {
        IQueryable<Row> Rows { get; }
        IQueryable<Other> Others { get; }
        IQueryable<Ref> Refs { get; }
    }

    private class InMemorySource(List<Row> rows, List<Other> others, List<Ref> refs) : ISource
    {
        public IQueryable<Row> Rows => rows.AsQueryable();
        public IQueryable<Other> Others => others.AsQueryable();
        public IQueryable<Ref> Refs => refs.AsQueryable();
    }

    public class Context(DbContextOptions options) : DbContext(options), ISource
    {
        public IQueryable<Row> Rows => Set<Row>();
        public IQueryable<Other> Others => Set<Other>();
        public IQueryable<Ref> Refs => Set<Ref>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Row>(b =>
            {
                b.ToCollection("rows");
                b.Property(x => x.Text).HasConversion<string>();
                b.Property(x => x.When).HasDateTimeKind(DateTimeKind.Local);
                b.OwnsOne(x => x.Own);
                b.HasOne(x => x.Ref).WithMany().HasForeignKey(x => x.RefId);
                b.HasOne(x => x.Second).WithMany().HasForeignKey(x => x.SecondId);
            });
            modelBuilder.Entity<Other>(b =>
            {
                b.ToCollection("others");
                b.Property(x => x.Text).HasConversion<string>();
            });
            modelBuilder.Entity<Ref>().ToCollection("refs");
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public ISource InMemory { get; private set; } = null!;

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            var reference = new Ref { Id = 1, Num = 10, Label = "x", Active = true, Opt = 4 };
            var second = new Ref { Id = 2, Num = 3, Label = "y" };
            List<Row> rows =
            [
                new() { Id = 1, Name = "a", Value = 1, Opt = 1, Text = Kind.High, Kind = Kind.High, G = Guid1, When = Date, Price = 1.5m, Ref = reference, Second = second, Code = "abc", Flag = true, OptFlag = true },
                new() { Id = 2, Value = 2, When = Date.AddDays(1), Price = 2.5m, Own = new() { Num = 4 }, Second = second, Code = "b" },
                new() { Id = 3, Name = "c", Value = 3, Opt = 7, When = Date, Price = 0.5m, Ref = reference },
                new() { Id = 4, Name = "a", Value = 1, Opt = 1, When = Date }
            ];
            List<Other> others =
            [
                new() { Id = 1, Name = "a", Value = 1, Opt = 1, Text = Kind.High },
                new() { Id = 2, Name = "z", Value = 9 },
                new() { Id = 3, Value = 5, Opt = 3 }
            ];

            await using (var db = CreateContext())
            {
                db.AddRange(rows);
                db.AddRange(others);
                await db.SaveChangesAsync();
            }

            // A document without the Name element, which reads as null.
            OpenCollection("others").Insert(new BsonDocument { { "_id", 4 }, { "Value", 6 }, { "Opt", 2 }, { "Text", "Low" } });
            others.Add(new() { Id = 4, Value = 6, Opt = 2 });

            InMemory = new InMemorySource(rows, others, [reference, second]);
        }

        public Context CreateContext(List<string>? logs = null)
            => new(new DbContextOptionsBuilder()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .EnableSensitiveDataLogging()
                .LogTo(message => logs?.Add(message))
                .Options);
    }
}
