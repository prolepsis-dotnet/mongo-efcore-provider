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

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using static MongoDB.Driver.Linq.DateTimeExtensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Operators after a <c>SelectMany</c>, over an owned collection and over a referenced one (#284): they run over the unwound rows. Every query is
/// also run over the same objects in memory, and has to give the same rows.
/// </summary>
public class SelectManyOperatorTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly string[] Names = ["Widget", "Ann", "r1"];
    private static readonly decimal Limit = 5m;
    private static readonly Grade Captured = Grade.High;
    private static bool Flag { get; } = true;

    // Rows whose order the query doesn't say.
    private static readonly Dictionary<string, Func<Source, IEnumerable<object?>>> Unordered = new()
    {
        // Filters
        ["Where_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Price > 5),
        ["Where_owner"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Name == "Ann"),
        ["Where_both"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Name == "Ann" && r.Price > 5),
        ["Where_either"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Name == "Bob" || r.Price > 5),
        ["Where_same_name_in_both"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Owner = o.Name, Item = i.Name }).Where(r => r.Owner == r.Item),
        ["Where_compares_both"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Rank, i.Price }).Where(r => r.Price > r.Rank),
        ["Where_parameter"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Price < Limit),
        ["Where_captured_flag"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => Flag && r.Price > 5),
        ["Where_false"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => false),
        ["Distinct_whole_element_Count"] = s => [s.Owners.SelectMany(o => o.Items).Distinct().Count()],
        ["Distinct_whole_element_Any"] = s => [s.Owners.SelectMany(o => o.Items).Distinct().Any()],
        ["Distinct_whole_referenced_element_Count"] = s => [s.Owners.SelectMany(o => o.Refs).Distinct().Count()],
        ["Where_twice"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Price > 1).Where(r => r.Name != "Ann"),
        ["Where_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Note }).Where(r => r.Note == null),
        ["Where_not_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Note }).Where(r => r.Note != null),
        ["Where_nullable_less"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Score, i.Name }).Where(r => r.Score < 5),
        ["Where_not_nullable_less"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Score, i.Name }).Where(r => !(r.Score < 5)),
        ["Where_in_list"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, Item = i.Name }).Where(r => Names.Contains(r.Item)),
        ["Where_converted"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Grade }).Where(r => r.Grade == Grade.High),
        ["Where_converted_parameter"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Grade }).Where(r => r.Grade == Captured),
        ["Where_element_name_differs"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Quantity }).Where(r => r.Quantity > 1),
        ["Where_string_method"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, Item = i.Name }).Where(r => r.Item.StartsWith("G")),
        ["Where_concatenation"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Text = o.Name + i.Name }).Where(r => r.Text == "AnnWidget"),
        ["Where_computed"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Total = o.Rank * i.Price }).Where(r => r.Total > 10),
        ["Where_owned_reference"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Address.City, i.Name }).Where(r => r.City == "Oslo"),
        ["Where_element_owned_reference"] = s => s.Owners.SelectMany(o => o.Items).Where(i => i.Size.Width > 2).Select(i => new { i.Name, i.Size.Width }),
        ["Where_element_collection_any"] = s => s.Owners.SelectMany(o => o.Items).Where(i => i.Parts.Any(p => p.Weight > 2)).Select(i => new { i.Name }),
        ["Where_element_collection_count"] = s => s.Owners.SelectMany(o => o.Items).Where(i => i.Parts.Count > 1).Select(i => new { i.Name }),
        ["Where_owner_array"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Tags.Contains("a")).Select(r => new { r.o.Name, Item = r.i.Name }),
        ["Where_array_value_from_other"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Tags.Contains(r.i.Name)).Select(r => new { r.o.Name, Item = r.i.Name }),
        ["Where_query_syntax"] = s => from o in s.Owners from i in o.Items where i.Price > 5 && o.Rank > 1 select new { o.Name, i.Price },
        ["Where_before_and_after"] = s => s.Owners.Where(o => o.Rank > 1).SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Price > 5),
        ["Where_in_selector_and_after"] = s => s.Owners.SelectMany(o => o.Items.Where(i => i.Price > 1), (o, i) => new { o.Name, i.Price }).Where(r => r.Price < 20),
        ["Where_let"] = s => from o in s.Owners from i in o.Items let total = i.Price * i.Quantity where total > 10 select new { o.Name, total },
        ["Where_after_paging"] = s => s.Owners.OrderBy(o => o.Name).Take(2).SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Price > 5),
        ["Where_whole_element"] = s => s.Owners.SelectMany(o => o.Items).Where(i => i.Price > 5),

        // Values
        ["Select_member"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name),
        ["Select_nullable_member"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Note),
        ["Select_number"] = s => s.Owners.SelectMany(o => o.Items).Select(i => (object)i.Price),
        ["Select_renamed_member"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Quantity).ToList().Cast<object?>(),
        ["Select_converted_member"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Grade).ToList().Cast<object?>(),
        ["Select_date"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.When).ToList().Cast<object?>(),
        ["Select_owner_member"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => o.Name),
        ["Select_owner_key"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => o.Id).ToList().Cast<object?>(),
        ["Select_nested_member"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Size.Width).ToList().Cast<object?>(),
        ["Select_member_filtered"] = s => s.Owners.SelectMany(o => o.Items).Where(i => i.Price > 5).Select(i => i.Name),
        ["Select_concatenation"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Text = o.Name + i.Name }),
        ["Select_concatenation_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Text = o.Name + i.Note }),
        ["Select_bare_concatenation"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => o.Name + " " + i.Name),
        ["Select_comparison"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, Same = o.Name == i.Name }),
        ["Select_conditional"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Text = i.Price > 5 ? o.Name : i.Name }),
        ["Select_coalesce"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Text = i.Note ?? o.Name }),
        ["Select_length"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name.Length }),
        ["Select_nested_members"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Address.City, i.Size.Width }),

        ["Select_constant"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, One = 1 }),
        ["Select_parameter"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, Limit }),
        ["Select_only_constant"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { One = 1 }),
        ["Select_nested_construction"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, Inner = new { o.Rank, i.Price } }),
        ["Select_type"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new Pair { Left = o.Name + "!", Right = i.Name }),
        ["Select_type_or_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { P = i.Price > 5 ? new Pair { Left = o.Name, Right = i.Name } : null }),
        ["Select_bare_type_or_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => i.Price > 5 ? new Pair { Left = o.Name, Right = i.Name } : null),
        ["Select_array"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, o.Tags }),
        ["Select_array_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, o.Tags.Count }),
        ["Select_element_collection_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Parts.Count }),
        ["Select_date_part"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.When.Day }),
        ["Select_converted_beside_owner"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Grade, i.Quantity }),

        // Distinct
        ["Distinct_owner"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name }).Distinct(),
        ["Distinct_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Note }).Distinct(),
        ["Distinct_bare"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Distinct(),
        ["Distinct_then_Where"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Distinct().Where(r => r.Price > 5),
        ["Where_then_Distinct"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Price > 5).Distinct(),
        ["Distinct_whole_element"] = s => s.Owners.SelectMany(o => o.Items).Distinct(),


        // Scalars
        ["Count"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Count()],
        ["Count_inner_select"] = s => [s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).Count()],
        ["Count_bare"] = s => [s.Owners.SelectMany(o => o.Items).Count()],
        ["Count_predicate"] = s => [s.Owners.SelectMany(o => o.Items).Count(i => i.Price > 5)],
        ["Count_after_Where"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Name == "Ann").LongCount()],
        ["Count_after_Take"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Take(2).Count()],
        ["Count_after_Distinct"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name }).Distinct().Count()],
        ["Any"] = s => [s.Owners.SelectMany(o => o.Items).Any()],
        ["Any_predicate"] = s => [s.Owners.SelectMany(o => o.Items).Any(i => i.Price > 1000)],
        ["All"] = s => [s.Owners.SelectMany(o => o.Items).All(i => i.Price > 2)],
        ["All_true"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Rank, i.Price }).All(r => r.Price > 0 && r.Rank > 0)],
        ["All_across"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Rank, i.Price }).All(r => r.Price > r.Rank)],
        ["Sum"] = s => [s.Owners.SelectMany(o => o.Items).Sum(i => i.Price)],
        ["Sum_across"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Rank, i.Price }).Sum(r => r.Rank * r.Price)],
        ["Sum_selected"] = s => [s.Owners.SelectMany(o => o.Items).Select(i => i.Quantity).Sum()],
        ["Min"] = s => [s.Owners.SelectMany(o => o.Items).Min(i => i.Price)],
        ["Max"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Max(r => r.Price)],
        ["Average"] = s => [s.Owners.SelectMany(o => o.Items).Average(i => i.Price)],
        ["Max_empty_nullable"] = s => [s.Owners.SelectMany(o => o.Items).Where(i => i.Price > 1000).Max(i => (decimal?)i.Price)],
        ["Contains"] = s => [s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Contains("Widget")],
        ["Contains_not"] = s => [s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Contains("Ann")],
        ["First_filtered"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).First(r => r.Price == 9)],
        ["Single_filtered"] = s => [s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Single(n => n == "Bob")],
        ["FirstOrDefault_none"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).FirstOrDefault(r => r.Price > 1000)],
        ["FirstOrDefault_none_bare"] = s => [s.Owners.SelectMany(o => o.Items).Where(i => i.Price > 1000).Select(i => i.Name).FirstOrDefault()],

        // The same over a collection of entities, which are joined
        ["Ref_Where_element"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name, r.Value }).Where(r => r.Value > 5),
        ["Ref_Where_both"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { Owner = o.Name, r.Name, o.Rank, r.Value }).Where(r => r.Owner == r.Name || r.Value > r.Rank),
        ["Ref_Where_whole"] = s => s.Owners.SelectMany(o => o.Refs).Where(r => r.Value > 5).Select(r => new { r.Id, r.Name }),
        ["Ref_Where_key"] = s => s.Owners.SelectMany(o => o.Refs).Where(r => r.Id == 2).Select(r => new { r.Id, r.Name }),
        ["Ref_Select_member"] = s => s.Owners.SelectMany(o => o.Refs).Select(r => r.Name),
        ["Ref_Select_key"] = s => s.Owners.SelectMany(o => o.Refs).Select(r => r.Id).ToList().Cast<object?>(),
        ["Ref_Select_concatenation"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { Text = o.Name + r.Name }),
        ["Ref_Distinct"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name }).Distinct(),
        ["Ref_Distinct_whole"] = s => s.Owners.SelectMany(o => o.Refs).Distinct().ToList().Select(r => new { r.Id, r.Name }),
        ["Ref_Count"] = s => [s.Owners.SelectMany(o => o.Refs).Count()],
        ["Ref_Count_predicate"] = s => [s.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name, r.Value }).Count(r => r.Value > 5)],
        ["Ref_All"] = s => [s.Owners.SelectMany(o => o.Refs).All(r => r.Value > 5)],
        ["Ref_Sum"] = s => [s.Owners.SelectMany(o => o.Refs).Sum(r => r.Value)],
        ["Ref_Max"] = s => [s.Owners.SelectMany(o => o.Refs).Max(r => r.Value)],
        ["Ref_nested_Where_between"] = s => from o in s.Owners from r in o.Refs where r.Value > 5 from l in r.Leaves select new { o.Name, Ref = r.Name, Leaf = l.Name },
        ["Ref_nested_filter_in_first"] = s => from o in s.Owners from r in o.Refs.Where(r => r.Value > 5) from l in r.Leaves select new { Ref = r.Name, Leaf = l.Name },
        ["Ref_nested_Where_after"] = s => from o in s.Owners from r in o.Refs from l in r.Leaves where l.Name != r.Name && o.Rank > 1 select new { o.Name, Ref = r.Name, Leaf = l.Name },
        ["Ref_nested_Count"] = s => [(from o in s.Owners from r in o.Refs from l in r.Leaves select l).Count()],
        ["Ref_nested_Select_member"] = s => from o in s.Owners from r in o.Refs from l in r.Leaves select l.Name,

        // A document of the row that isn't the last one (the objects in memory have no foreign keys, so those are left out)
        ["Ref_nested_first_level"] = s => (from o in s.Owners from r in o.Refs from l in r.Leaves select r).AsEnumerable().Select(r => new { r.Id, r.Name, r.Value }),
        ["Join_then_element"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id where p.Name != "P2" select i,
        ["Join_then_referenced_element"] = s => (from o in s.Owners from r in o.Refs join p in s.Products on o.ProductId equals p.Id where p.Name != "P2" select r).AsEnumerable().Select(r => new { r.Id, r.Name, r.Value }),
        ["Join_twice_then_element"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id join q in s.Products on o.ProductId equals q.Id where q.Name != "P2" select i,
        ["Join_twice_then_first_joined"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id join q in s.Products on o.ProductId equals q.Id select p,
        ["Join_then_element_Count"] = s => [(from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select i).Count()],

        // Joins that start from the element
        ["Join_from_element"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select new { o.Name, Item = i.Name, Product = p.Name },
        ["Join_from_element_filtered"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id where p.Name != "P2" && i.Price > 1 select new { o.Name, Item = i.Name, Product = p.Name },
        ["Join_from_owner"] = s => from o in s.Owners from i in o.Items join p in s.Products on o.ProductId equals p.Id select new { o.Name, Item = i.Name, Product = p.Name },
        ["Join_on_owned_reference"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.Size.Width equals p.Id select new { Item = i.Name, Product = p.Name },
        ["Join_twice"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id join q in s.Products on o.ProductId equals q.Id select new { o.Name, Item = i.Name, P = p.Name, Q = q.Name },
        ["Join_chained"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id join q in s.Products on p.NextId equals q.Id select new { Item = i.Name, P = p.Name, Q = q.Name },
        ["Join_composite"] = s => from o in s.Owners from i in o.Items join p in s.Products on new { A = i.ProductId, B = o.Rank } equals new { A = p.Id, B = p.Rank } select new { o.Name, Item = i.Name, Product = p.Name },
        ["Join_filtered_inner"] = s => from o in s.Owners from i in o.Items join p in s.Products.Where(p => p.Name != "P2") on i.ProductId equals p.Id select new { Item = i.Name, Product = p.Name },
        ["Join_after_paging"] = s => from r in s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Take(3) join p in s.Products on r.ProductId equals p.Id select new { r.Name, Product = p.Name },
        ["Join_sum"] = s => [(from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select i.Price * p.Rank).Sum()],
        ["Join_distinct"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select new { p.Name }).Distinct(),
        ["Join_whole"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select p).ToList().Select(p => new { p.Id, p.Name }),
        ["Left_join"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into g from p in g.DefaultIfEmpty() select new { Item = i.Name, Product = p == null ? null : p.Name },
        ["Left_join_nullable_value"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into g from p in g.DefaultIfEmpty() select new { Item = i.Name, Rank = p == null ? (decimal?)null : p.Rank },
        ["Left_join_unmatched"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into g from p in g.DefaultIfEmpty() where p == null select new { Item = i.Name },
        ["Join_on_nullable_key"] = s => from o in s.Owners from r in o.Refs join p in s.Products on r.OtherId equals p.Id select new { Ref = r.Name, Product = p.Name },

        ["Boxed_enum"] = s => s.Owners.SelectMany(o => o.Items).Select(i => (object)i.Grade),
        ["Boxed_member"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { N = (object)i.Price, o.Name }),
        ["Constant_then_Distinct"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, One = 1 }).Distinct(),

        ["Join_count"] = s => [(from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select new { o.Name, p.Id }).Count()],
        ["Join_from_joined_element"] = s => from o in s.Owners from r in o.Refs join p in s.Products on r.ProductId equals p.Id select new { o.Name, Ref = r.Name, Product = p.Name },

        // Grouped rows
        ["Group_by_owner"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).GroupBy(r => r.Name).Select(g => new { g.Key, N = g.Count(), T = g.Sum(x => x.Price) }),
        ["Group_by_element"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Name).Select(g => new { g.Key, N = g.Count(), M = g.Max(x => x.Price) }),
        ["Group_query_syntax"] = s => from o in s.Owners from i in o.Items group i by o.Name into g select new { g.Key, N = g.Sum(x => x.Price), A = g.Average(x => x.Quantity) },
        ["Group_after_Where"] = s => from o in s.Owners from i in o.Items where i.Price > o.Rank group i by o.Name into g select new { g.Key, N = g.Count() },
        ["Group_after_inner_filter"] = s => s.Owners.SelectMany(o => o.Items.Where(i => i.Price > o.Rank)).GroupBy(i => i.Name).Select(g => new { g.Key, N = g.Sum(x => x.Quantity) }),
        ["Group_after_paging"] = s => s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Take(4).GroupBy(i => i.Name).Select(g => new { g.Key, N = g.Count() }),
        ["Group_after_Distinct"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, Item = i.Name }).Distinct().GroupBy(r => r.Name).Select(g => new { g.Key, N = g.Count() }),
        ["Group_composite_key"] = s => from o in s.Owners from i in o.Items group i by new { o.Name, Item = i.Name } into g select new { g.Key.Name, g.Key.Item, N = g.Count() },
        ["Group_computed_key_across"] = s => from o in s.Owners from i in o.Items group i by o.Name + i.Name into g select new { g.Key, N = g.Count() },
        ["Group_condition_key"] = s => from o in s.Owners from i in o.Items group i by i.Note == null into g select new { g.Key, N = g.Count() },
        ["Group_nullable_condition_key"] = s => from o in s.Owners from i in o.Items group i by o.Score < 5 into g select new { g.Key, N = g.Count() },
        ["Group_nullable_key"] = s => from o in s.Owners from i in o.Items group i by i.Note into g select new { g.Key, N = g.Min(x => x.Price) },
        ["Group_constant_key"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => 1).Select(g => new { N = g.Count(), T = g.Sum(x => x.Price) }),
        ["Group_converted_key"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Grade).Select(g => new { g.Key, N = g.Count() }),
        ["Group_renamed_key"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Quantity).Select(g => new { g.Key, N = g.Count() }),
        ["Group_date_part_key"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => i.When.Year).Select(g => new { g.Key, N = g.Count() }),
        ["Group_date_key"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => i.When.Date).Select(g => new { g.Key, N = g.Count() }),
        ["Group_time_of_day_key"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => i.When.TimeOfDay).Select(g => new { g.Key, N = g.Count() }),
        ["Group_nested_member_key"] = s => from o in s.Owners from i in o.Items group i by new { o.Address.City, i.Size.Width } into g select new { g.Key.City, g.Key.Width, N = g.Count() },
        ["Group_collection_count_key"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Parts.Count).Select(g => new { g.Key, N = g.Count() }),
        ["Group_owner_id_key"] = s => from o in s.Owners from i in o.Items group i by o.Id into g select new { g.Key, N = g.Count() },
        ["Group_of_owners"] = s => from o in s.Owners from i in o.Items group o by i.Name into g select new { g.Key, N = g.Sum(x => x.Rank) },
        ["Group_of_values"] = s => from o in s.Owners from i in o.Items group i.Price by o.Name into g select new { g.Key, N = g.Sum() },
        ["Group_sum_across"] = s => from o in s.Owners from i in o.Items group new { o, i } by o.Name into g select new { g.Key, N = g.Sum(x => x.i.Price * x.o.Rank) },
        ["Group_count_condition"] = s => from o in s.Owners from i in o.Items group new { o, i } by i.Name into g select new { g.Key, N = g.Count(x => x.o.Name == x.i.Name), M = g.Count(x => x.i.Price > 5) },
        ["Group_nested_count_condition"] = s => from o in s.Owners from i in o.Items group new { o, i } by o.Name into g select new { g.Key, N = g.Count(x => x.i.Parts.Any(p => p.Weight < x.o.ProductId)), M = g.Sum(x => x.o.Tags.Count(t => t != x.o.Name)) },
        ["Group_nullable_count_condition"] = s => from o in s.Owners from i in o.Items group new { o, i } by i.Name into g select new { g.Key, N = g.Count(x => x.o.Score < x.i.Price), M = g.Count(x => !(x.o.Score < 5)) },
        ["Group_nullable_aggregates"] = s => from o in s.Owners from i in o.Items group new { o, i } by i.Name into g select new { g.Key, N = g.Sum(x => x.o.Score), M = g.Max(x => x.o.Score) },
        ["Group_condition_on_key"] = s => from o in s.Owners from i in o.Items group i by o.Name into g select new { g.Key, N = g.Count(x => x.Name == g.Key) },
        ["Group_Any_All"] = s => from o in s.Owners from i in o.Items group i by o.Name into g select new { g.Key, A = g.Any(x => x.Price > 5), B = g.All(x => x.Price > 5) },
        ["Group_having"] = s => from o in s.Owners from i in o.Items group new { o, i } by o.Name into g where g.Max(x => x.i.Price - x.o.Rank) > 5 select new { g.Key, N = g.Count() },
        ["Group_distinct_values"] = s => from o in s.Owners from i in o.Items group i by o.Name into g select new { g.Key, N = g.Select(x => x.Name).Distinct().Count(), T = g.Select(x => x.Quantity).Distinct().Sum() },
        ["Group_list"] = s => (from o in s.Owners from i in o.Items group i by o.Name into g select new { g.Key, L = g.Select(x => x.Note).ToList() }).AsEnumerable().Select(x => new { x.Key, L = x.L.Order().ToList() }),
        ["Group_list_of_objects"] = s => (from o in s.Owners from i in o.Items group new { o, i } by o.Name into g select new { g.Key, L = g.Where(x => x.i.Price > 3).Select(x => new { x.i.Name, x.i.Grade, x.o.Rank }).ToList() }).AsEnumerable().Select(x => new { x.Key, L = x.L.OrderBy(y => y.Name).ToList() }),
        ["Group_ordered_first"] = s => from o in s.Owners from i in o.Items group i by i.Name into g select new { g.Key, F = g.OrderByDescending(x => x.Price).First().Price },
        ["Group_ordered_first_across"] = s => from o in s.Owners from i in o.Items group new { o, i } by i.Name into g select new { g.Key, F = g.OrderByDescending(x => x.i.Price).ThenBy(x => x.o.Id).Select(x => x.o.Name).First() },
        ["Group_ordered_first_by_owner"] = s => from o in s.Owners from i in o.Items group new { o, i } by i.Name into g select new { g.Key, F = g.OrderBy(x => x.o.Rank).ThenBy(x => x.i.Price).Select(x => x.o.Name).First(), G = g.OrderBy(x => x.o.Rank).Last().i.Price },
        ["Group_ordered_list"] = s => from o in s.Owners from i in o.Items group i by o.Name into g select new { g.Key, L = g.OrderBy(x => x.Price).Select(x => x.Name).ToList() },
        ["Group_top_two"] = s => from o in s.Owners from i in o.Items group new { o, i } by o.Name into g select new { g.Key, L = g.OrderByDescending(x => x.i.Price).Take(2).Select(x => new { x.i.Name, x.i.Grade, x.i.Size.Width, x.o.Rank }).ToList() },
        ["Group_filtered_top_two_count"] = s => from o in s.Owners from i in o.Items group i by o.Name into g select new { g.Key, N = g.Where(x => x.Price > 3).OrderBy(x => x.Price).Take(2).Count(), T = g.OrderBy(x => x.Price).Take(2).Sum(x => x.Price) },
        ["Group_ordered_by_first"] = s => from o in s.Owners from i in o.Items group i by i.Name into g where g.OrderBy(x => x.Price).Select(x => x.Price).First() > 2 select new { g.Key },
        ["Ref_Group_ordered_list"] = s => from o in s.Owners from r in o.Refs group new { o, r } by o.Name into g select new { g.Key, L = g.OrderBy(x => x.r.Value).Select(x => x.r.Name + x.o.Name).ToList() },
        ["Join_then_GroupBy_ordered_list"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id group new { i, p } by p.Id into g select new { g.Key, L = g.OrderBy(x => x.i.Price).Select(x => new { x.i.Name, P = x.p.Name }).ToList() },
        ["Plain_join_Group_ordered_list"] = s => from o in s.Owners join p in s.Products on o.ProductId equals p.Id group new { o, p } by p.Name into g select new { g.Key, L = g.OrderBy(x => x.o.Id).Select(x => new { x.o.Name, P = x.p.Name }).ToList(), F = g.OrderByDescending(x => x.o.Id).First().o.Name },
        ["Group_Count_of_groups"] = s => [s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Name).Count()],
        ["Group_LongCount_having"] = s => [s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Name).Where(g => g.Count() > 1).LongCount()],
        ["Group_then_Max"] = s => [s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Name).Select(g => g.Count()).Max()],
        ["Group_then_Where_Distinct"] = s => (from o in s.Owners from i in o.Items group i by o.Name into g select new { N = g.Count() }).Distinct().Where(x => x.N > 1),
        ["Group_twice"] = s => (from o in s.Owners from i in o.Items group i by o.Name into g select new { g.Key, N = g.Count() }).GroupBy(x => x.N).Select(g => new { g.Key, C = g.Count() }),
        ["Ref_Group"] = s => from o in s.Owners from r in o.Refs group new { o, r } by o.Name into g select new { g.Key, N = g.Count(), T = g.Sum(x => x.r.Value - x.o.Rank) },
        ["Ref_Group_key"] = s => from o in s.Owners from r in o.Refs group r by r.Id into g select new { g.Key, N = g.Count() },
        ["Ref_nested_Group"] = s => from o in s.Owners from r in o.Refs from l in r.Leaves group new { o, r, l } by o.Name into g select new { g.Key, N = g.Sum(x => x.r.Value + x.o.Rank), M = g.Max(x => x.l.Name) },
        ["Join_then_GroupBy"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id group p by o.Name into g select new { g.Key, N = g.Count() },
        ["Join_then_GroupBy_joined"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id group i by p.Name into g select new { g.Key, N = g.Sum(x => x.Price) },
        ["Join_then_GroupBy_across"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id group new { i, p } by new { o.Name, P = p.Name } into g select new { g.Key.Name, g.Key.P, N = g.Sum(x => x.i.Price * x.p.Rank) },
        ["Join_after_paging_GroupBy"] = s => from r in s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Take(4) join p in s.Products on r.ProductId equals p.Id group r by p.Name into g select new { g.Key, N = g.Count() },
        ["Left_join_then_GroupBy"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into j from p in j.DefaultIfEmpty() group new { i, p } by o.Name into g select new { g.Key, N = g.Count(), M = g.Max(x => x.p == null ? (decimal?)null : x.p.Rank) },

        // Grouped rows of a join without a SelectMany, reading both documents
        ["Plain_join_Group_sum_across"] = s => from o in s.Owners join p in s.Products on o.ProductId equals p.Id group new { o, p } by p.Name into g select new { g.Key, N = g.Sum(x => x.o.Rank * x.p.Rank), M = g.Count(x => x.o.Score < x.p.Rank) },
        ["Plain_join_Group_key_across"] = s => from o in s.Owners join p in s.Products on o.ProductId equals p.Id group o by o.Score < p.Rank into g select new { g.Key, N = g.Count() },
        ["Plain_join_Group_concatenated_key"] = s => from o in s.Owners join p in s.Products on o.ProductId equals p.Id group o by o.Name + p.Name into g select new { g.Key, N = g.Count() },
        ["Plain_join_Group_list_across"] = s => (from o in s.Owners join p in s.Products on o.ProductId equals p.Id group new { o, p } by p.Name into g select new { g.Key, L = g.Select(x => x.o.Name + x.p.Name).ToList() }).AsEnumerable().Select(x => new { x.Key, L = x.L.Order().ToList() }),

        // A Select inside the collection selector
        ["Inner_Select"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })),
        ["Inner_Select_Where"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).Where(r => r.Price > 5),
        ["Inner_Select_bare_Where"] = s => s.Owners.SelectMany(o => o.Items.Select(i => i.Name)).Where(n => n != "Bob"),
        ["Inner_Select_bare_Distinct"] = s => s.Owners.SelectMany(o => o.Items.Select(i => i.Name)).Distinct(),
        ["Inner_Select_Select"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).Select(r => new { r.Name }),
        ["Inner_Select_GroupBy"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).GroupBy(r => r.Name).Select(g => new { g.Key, N = g.Sum(x => x.Price) }),
        ["Inner_Select_computed"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { Total = o.Rank * i.Price })).Where(r => r.Total > 10),
        ["Inner_Select_type"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new Pair { Left = o.Name, Right = i.Name })).Where(p => p.Left != "Bob"),
        ["Inner_Select_whole_element"] = s => s.Owners.SelectMany(o => o.Items.Select(i => i)),
        ["Inner_Select_AsQueryable"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price }).AsQueryable()).Where(r => r.Price > 5),
        ["Inner_Select_filtered"] = s => s.Owners.SelectMany(o => o.Items.Where(i => i.Price > 3).Select(i => new { i.Name, i.Price }).Where(r => r.Price < 10)),
        ["Inner_Select_twice"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { i.Name, i.Price }).Select(x => new { x.Name, o.Rank })),
        ["Inner_Select_result_selector"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { i.Name, i.Price }).Where(r => r.Price > 5), (o, x) => new { o.Name, Item = x.Name, x.Price }),
        ["Inner_Select_query_syntax"] = s => from o in s.Owners from x in o.Items.Select(i => new { i.Name, T = i.Price * 2 }) where x.T > 5 select new { o.Name, Item = x.Name, x.T },
        ["Inner_Select_join"] = s => from x in s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.ProductId })) join p in s.Products on x.ProductId equals p.Id select new { x.Name, P = p.Name },
        ["Inner_Select_Sum"] = s => [s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).Sum(r => r.Price)],
        ["Inner_Select_bare_Sum"] = s => [s.Owners.SelectMany(o => o.Items.Select(i => i.Price)).Sum()],
        ["Inner_Select_Max_owner"] = s => [s.Owners.SelectMany(o => o.Items.Select(i => new { o.Rank, i.Price })).Max(r => r.Rank)],
        ["Inner_Select_Any"] = s => [s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).Any(r => r.Price > 5)],
        ["Inner_Select_All"] = s => [s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).All(r => r.Price > 5)],
        ["Inner_Select_Count"] = s => [s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).Count(r => r.Price > 5)],
        ["Inner_Select_Contains"] = s => [s.Owners.SelectMany(o => o.Items.Select(i => i.Name)).Contains("Bob")],
        ["Inner_Select_First"] = s => [s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).First(r => r.Price == 9)],
        ["Ref_Inner_Select"] = s => s.Owners.SelectMany(o => o.Refs.Select(r => new { o.Name, r.Value })).Where(r => r.Value > 5),

        // Values that the server can't compute
        ["Join_then_client_value"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select new { X = i.Grade.ToString(), p.Name },
        ["Client_enum_text"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, X = i.Grade.ToString() }),
        ["Client_enum_text_bare"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Grade.ToString()),
        ["Client_enum_text_member"] = s => s.Owners.SelectMany(o => o.Items).Select(i => new { i.Grade.ToString().Length, i.Name }),
        ["Client_enum_text_concatenated"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = o.Name + i.Grade }),
        ["Client_date_text"] = s => s.Owners.SelectMany(o => o.Items).Select(i => new { X = i.When.ToString() }),
        ["Client_date_format"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.When.ToString("yyyy-MM")),
        ["Client_method"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, X = Decorate(i.Name) }),
        ["Client_method_bare"] = s => s.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Name)),
        ["Client_method_null"] = s => s.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Note)),
        ["Client_method_of_both"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = Decorate(o.Name + i.Name), Y = Decorate(o.Address.City) + Decorate(i.Note) }),
        ["Client_method_of_method"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => Decorate(Decorate(i.Grade.ToString()))),
        ["Client_method_parameter"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = Decorate(i.Name + Limit), Y = Decorate(Captured.ToString()) }),
        ["Client_method_array"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, X = string.Join("+", o.Tags) }),
        ["Client_format"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = $"{o.Name}-{i.Quantity}-{i.Note}" }),
        ["Client_case"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = i.Name.ToUpper(), Y = o.Name.ToLower() }),
        ["Client_in_conditional"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = i.Price > 5 ? Decorate(i.Name) : o.Name }),
        ["Client_in_construction"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new Pair { Left = Decorate(o.Name), Right = i.Grade.ToString() }),
        ["Client_text_enum"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = Decorate(o.Name + i.Level), Y = Decorate(i.Level.ToString()) }),
        ["Client_text_bool"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = Decorate(o.Name + i.Flag), Y = Decorate(i.Flag.ToString()) }),
        ["Client_text_date"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = Decorate(o.Name + i.When), Y = Decorate(i.When.ToString()) }),
        ["Client_text_double"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = Decorate(o.Name + i.Weight), Y = Decorate(i.Weight.ToString()), Z = i.Weight.ToString() }),
        ["Client_text_Guid"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = Decorate(o.Name + i.Code), Y = Decorate(i.Code.ToString()), Z = i.Code.ToString() }),
        ["Client_text_decimal"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => Decorate(string.Concat(o.Name, i.Price))),
        ["Client_text_integers"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => Decorate(o.Name + i.Quantity + o.Score)),
        ["Client_text_in_construction"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { P = new Pair { Left = o.Name + i.Level, Right = i.Name + i.Flag } }),
        ["Client_format_many"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = $"{o.Name}-{i.Quantity}-{i.Note}-{i.Level}-{i.Flag}" }),
        ["Client_Join"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => string.Join(",", new[] { o.Name, i.Name, i.Note })),
        ["Client_condition"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = Decorate(i.Name) == "<Bob>" ? o.Name : i.Name }),
        ["Client_nullable"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = o.Score.HasValue ? Decorate(o.Score.Value.ToString("D3")) : "none" }),
        ["Client_after_Where"] = s => s.Owners.SelectMany(o => o.Items).Where(i => i.Price > 5).Select(i => new { X = Decorate(i.Name) }),
        ["Client_Count"] = s => [s.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Name)).Count()],
        ["Client_after_inner_Select"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { X = Decorate(i.Name) })),
        ["Ref_client_method"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { X = Decorate(o.Name + r.Name), Y = r.OtherId.ToString() }),
        ["Join_client_method"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select new { X = Decorate(p.Name + i.Grade), i.Name },
        ["Left_join_client_condition"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into j from p in j.DefaultIfEmpty() select new { X = p == null ? "none" : p.Rank.ToString("F1"), i.Name },
        ["Left_join_client_method"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into j from p in j.DefaultIfEmpty() select new { X = Decorate(p == null ? "none" : p.Name), i.Name },
    };

    // Rows in the order the query says.
    private static readonly Dictionary<string, Func<Source, IEnumerable<object?>>> Ordered = new()
    {
        ["Join_then_element_paged"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id orderby p.Name, i.Name, o.Name select i).Take(3),
        ["Join_then_element_First"] = s => [(from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id where p.Name == "P2" orderby i.Name, o.Name select i).FirstOrDefault()],
        ["OrderBy_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price),
        ["OrderByDescending"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderByDescending(r => r.Price),
        ["OrderBy_owner_ThenBy_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Name).ThenByDescending(r => r.Price),
        ["OrderBy_computed"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Total = o.Rank * i.Price, i.Price }).OrderBy(r => r.Total).ThenBy(r => r.Price),
        ["OrderBy_unselected"] = s => s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Select(i => i.Name),
        ["OrderBy_bare"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Price).OrderBy(p => p).ToList().Cast<object?>(),
        ["OrderBy_nullable"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Note, i.Price }).OrderBy(r => r.Note == null).ThenBy(r => r.Price),
        ["Skip_Take"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price).Skip(1).Take(2),
        ["Take_then_Where"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price).Take(3).Where(r => r.Name == "Ann"),
        ["Take_then_OrderBy"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price).Take(3).OrderByDescending(r => r.Price),
        ["Where_OrderBy_Take"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Price > 1).OrderBy(r => r.Price).Take(2),
        ["Reverse"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price).Reverse(),
        ["First"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price).First()],
        ["First_bare"] = s => [s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Select(i => i.Name).First()],
        ["Last"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price).Last()],
        ["Distinct_OrderBy"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name }).Distinct().OrderBy(r => r.Name),
        ["Take_whole_element"] = s => s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Take(2),
        ["First_whole_element"] = s => [s.Owners.SelectMany(o => o.Items).OrderByDescending(i => i.Price).First()],
        ["Sum_after_Take"] = s => [s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Take(2).Sum(i => i.Price)],
        ["Ref_OrderBy_Take"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name, r.Value }).OrderByDescending(r => r.Value).Take(2),
        ["Ref_nested_paged_between"] = s => (from r in s.Owners.SelectMany(o => o.Refs).OrderByDescending(r => r.Value).Take(1) from l in r.Leaves select new { Ref = r.Name, Leaf = l.Name }).OrderBy(r => r.Leaf),
        ["OrderBy_before_Last"] = s => [s.Owners.OrderBy(o => o.Id).SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Last()],
        ["Ref_First_whole"] = s => [.. s.Owners.SelectMany(o => o.Refs).OrderBy(r => r.Value).Take(1).ToList().Select(r => r.Name)],
        ["Join_from_element_ordered"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select new { p.Name, i.Price }).OrderBy(r => r.Name).ThenBy(r => r.Price).Take(3),
        ["Group_ordered"] = s => (from o in s.Owners from i in o.Items group i by i.Name into g orderby g.Sum(x => x.Price) descending select new { g.Key, T = g.Sum(x => x.Price) }).Take(2),
        ["Group_ordered_by_key"] = s => (from o in s.Owners from i in o.Items group i by o.Name into g select new { g.Key, N = g.Count() }).OrderByDescending(x => x.Key),
        ["Inner_Select_OrderBy"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).OrderBy(r => r.Price),
        ["Inner_Select_Take"] = s => s.Owners.OrderBy(o => o.Id).SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).Take(2),
        ["Client_after_OrderBy_Take"] = s => s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Take(3).Select(i => new { X = Decorate(i.Name), i.Price }),
        ["Client_then_Take"] = s => s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Select(i => i.Grade.ToString() + i.Name).Skip(1).Take(2),
        ["Client_then_First"] = s => [s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Select(i => i.Grade.ToString()).First()],
    };

    // A set operation with a SelectMany as an operand (#183): its $unwind runs in that operand's pipeline, ahead of the combine.
    private static readonly Dictionary<string, Func<Source, IEnumerable<object?>>> SetOperations = new()
    {
        // Bare values, on either side, over an owned collection, a referenced one and two levels.
        ["Union_values"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Union(s.Products.Select(p => p.Name)),
        ["Concat_values"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Concat(s.Products.Select(p => p.Name)),
        ["Union_values_second"] = s => s.Products.Select(p => p.Name).Union(s.Owners.SelectMany(o => o.Items).Select(i => i.Name)),
        ["Concat_values_second"] = s => s.Products.Select(p => p.Name).Concat(s.Owners.SelectMany(o => o.Items).Select(i => i.Name)),
        ["Intersect_values"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Intersect(s.Owners.Select(o => o.Name)),
        ["Intersect_values_second"] = s => s.Owners.Select(o => o.Name).Intersect(s.Owners.SelectMany(o => o.Items).Select(i => i.Name)),
        ["Except_values"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Except(s.Owners.Select(o => o.Name)),
        ["Except_values_second"] = s => s.Owners.Select(o => o.Name).Except(s.Owners.SelectMany(o => o.Items).Select(i => i.Name)),
        ["Concat_owned_and_referenced"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Concat(s.Owners.SelectMany(o => o.Refs).Select(r => r.Name)),
        ["Union_referenced_and_owned"] = s => s.Owners.SelectMany(o => o.Refs).Select(r => r.Name).Union(s.Owners.SelectMany(o => o.Items).Select(i => i.Name)),
        ["Intersect_two_levels"] = s => s.Owners.SelectMany(o => o.Refs).Select(r => r.Name).Intersect(s.Owners.SelectMany(o => o.Refs).SelectMany(r => r.Leaves).Select(l => l.Name)),
        ["Concat_two_levels"] = s => (from o in s.Owners from r in o.Refs from l in r.Leaves select new { o.Name, Inner = l.Name }).Concat(from o in s.Owners from i in o.Items select new { o.Name, Inner = i.Name }),
        ["Union_numbers"] = s => s.Owners.SelectMany(o => o.Refs).Select(r => r.Id).Union(s.Products.Select(p => p.Id)).ToList().Cast<object?>(),
        ["Union_converted"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Grade).Union(s.Owners.SelectMany(o => o.Items).Select(i => i.Grade)).ToList().Cast<object?>(),
        ["Union_dates"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.When).Union(s.Owners.SelectMany(o => o.Items).Select(i => i.When)).ToList().Cast<object?>(),
        ["Union_coalesce"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => i.Note ?? o.Name).Union(s.Products.Select(p => p.Name)),

        // Values of the owner and the element.
        ["Concat_both"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name, Price = r.Value })),
        ["Union_both"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Union(s.Products.Select(p => new { p.Name, Price = p.Rank })),
        ["Union_computed"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Total = o.Rank * i.Price }).Union(s.Products.Select(p => new { Total = p.Rank * 9 })),
        ["Union_text"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Text = o.Name + i.Name }).Union(s.Products.Select(p => new { Text = p.Name + "x" })),
        ["Concat_type"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new Pair { Left = o.Name, Right = i.Name }).Concat(s.Products.Select(p => new Pair { Left = p.Name, Right = p.Name })),
        ["Concat_inner_Select"] = s => s.Owners.SelectMany(o => o.Items.Select(i => new { o.Name, i.Price })).Concat(s.Owners.SelectMany(o => o.Refs.Select(r => new { o.Name, Price = r.Value }))),
        ["Union_nested_members"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Size.Width, o.Address.City }).Union(s.Products.Select(p => new { Width = p.Id, City = p.Name })),
        ["Union_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { N = i.Parts.Count }).Union(s.Products.Select(p => new { N = p.Id })),
        ["Concat_looked_up_count"] = s => s.Owners.Select(o => new { o.Name, N = o.Refs.Count }).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, N = i.Quantity })),
        ["Concat_array"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, o.Tags }).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, o.Tags })),

        // Nulls
        ["Union_null_member"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Note }).Union(s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Note })),
        ["Union_null_value"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Note).Union(s.Owners.SelectMany(o => o.Items).Select(i => (string?)i.Name)),
        ["Union_nullable_and_required"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { r.OtherId }).Union(s.Owners.SelectMany(o => o.Items, (o, i) => new { OtherId = (int?)i.ProductId })),
        ["Union_nullable_of_the_owner"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { r.OtherId }).Union(s.Owners.Select(o => new { OtherId = o.Score })),

        // Constants, which the shaper of a SelectMany has otherwise.
        ["Concat_constants"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, Kind = "item" }).Concat(s.Owners.SelectMany(o => o.Refs, (o, r) => new { r.Name, Kind = "ref" })),
        ["Concat_constant_second"] = s => s.Products.Select(p => new { p.Name, Kind = 2 }).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, Kind = 1 })),
        ["Union_parameter"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, X = Limit }).Union(s.Owners.SelectMany(o => o.Refs, (o, r) => new { r.Name, X = r.Value })),
        ["Concat_constant_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, X = (string?)null }).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, X = i.Note })),
        ["Concat_only_constants"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = 1 }).Concat(s.Owners.SelectMany(o => o.Refs, (o, r) => new { X = 2 })),
        ["Union_only_constants"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = 1 }).Union(s.Products.Select(p => new { X = p.Id })),

        // The server compares documents with the order of their fields.
        ["Union_constant_first"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Kind = "x", i.Name }).Union(s.Owners.Select(o => new { Kind = "x", o.Name })),
        ["Union_constant_first_second"] = s => s.Owners.Select(o => new { Kind = "x", o.Name }).Union(s.Owners.SelectMany(o => o.Items, (o, i) => new { Kind = "x", i.Name })),
        ["Intersect_constant_first"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Kind = "x", i.Name }).Intersect(s.Owners.Select(o => new { Kind = "x", o.Name })),
        ["Except_parameter_first"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { X = Limit, i.Name }).Except(s.Owners.Select(o => new { X = o.ProductId + 3m, o.Name })),
        ["Union_constant_first_joined"] = s => s.Owners.Join(s.Products, o => o.ProductId, p => p.Id, (o, p) => new { Kind = "x", p.Name }).Union(s.Products.Select(p => new { Kind = "x", p.Name })),
        ["Union_constant_first_nested"] = s => s.Products.Select(p => new { Kind = "x", p.Name }).Union(s.Owners.SelectMany(o => o.Items, (o, i) => new { Kind = "x", i.Name }).Union(s.Owners.Select(o => new { Kind = "x", o.Name }))),
        ["Union_constant_first_nested_paged"] = s => s.Owners.Select(o => new { Kind = "x", o.Name }).Union(s.Owners.SelectMany(o => o.Items, (o, i) => new { Kind = "x", i.Name }).Union(s.Products.Select(p => new { Kind = "x", p.Name })).OrderBy(r => r.Name).Take(3)),
        ["Union_constant_first_Distinct"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Kind = "x", i.Name }).Distinct().Union(s.Owners.Select(o => new { Kind = "x", o.Name }).Distinct()),
        ["Union_members_in_another_order"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new Row { Number = i.Price, Name = i.Name }).Union(s.Owners.SelectMany(o => o.Items, (o, i) => new Row { Name = i.Name, Number = i.Price })),
        ["Union_plain_members_in_another_order"] = s => s.Products.Select(p => new Row { Number = p.Rank, Name = p.Name }).Union(s.Products.Select(p => new Row { Name = p.Name, Number = p.Rank })),
        ["Union_inner_members_in_another_order"] = s => s.Products.Select(p => new { p.Id, R = new Row { Number = p.Rank, Name = p.Name } }).Union(s.Products.Select(p => new { p.Id, R = new Row { Name = p.Name, Number = p.Rank } })),
        ["Concat_inner_members_in_another_order"] = s => s.Products.Select(p => new { p.Id, R = new Row { Number = p.Rank, Name = p.Name } }).Concat(s.Products.Select(p => new { p.Id, R = new Row { Name = p.Name, Number = p.Rank } })),
        ["Union_grouped_key_in_the_same_order"] = s => s.Products.GroupBy(p => new Row { Name = p.Name, Number = p.Rank }).Select(g => new { g.Key }).Union(s.Products.Select(p => new { Key = new Row { Name = p.Name, Number = p.Rank } })),
        ["Union_anonymous_key"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => new { i.Name, i.Price }).Select(g => new { g.Key }).Union(s.Products.Select(p => new { Key = new { p.Name, Price = p.Rank } })),

        // Operators inside an operand
        ["Concat_filters_in_selector"] = s => s.Owners.SelectMany(o => o.Items.Where(i => i.Price > 5), (o, i) => new { o.Name, i.Price }).Concat(s.Owners.SelectMany(o => o.Items.Where(i => i.Price < 5), (o, i) => new { o.Name, i.Price })),
        ["Concat_filters_in_selector_referenced"] = s => s.Owners.SelectMany(o => o.Refs.Where(r => r.Value > 5), (o, r) => new { o.Name, r.Value }).Concat(s.Owners.SelectMany(o => o.Refs.Where(r => r.Value < 5), (o, r) => new { o.Name, r.Value })),
        ["Concat_filters_after"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Price > 5).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Where(r => r.Price < 5)),
        ["Concat_filters_before"] = s => s.Owners.Where(o => o.Rank > 1).SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Owners.Where(o => o.Rank < 2).SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price })),
        ["Concat_paging_after"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price).Take(2).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderByDescending(r => r.Price).Take(2)),
        ["Concat_paging_after_referenced"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name, r.Value }).OrderByDescending(r => r.Value).Take(2).Concat(s.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name, r.Value }).OrderBy(r => r.Value).Skip(1)),
        ["Concat_paging_before"] = s => s.Owners.OrderBy(o => o.Id).Take(1).SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Owners.OrderBy(o => o.Id).Skip(1).SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price })),
        ["Concat_computed_sorts"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price * 2).Take(2).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).OrderBy(r => r.Price * -1).Take(2)),
        ["Concat_Distinct"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Distinct().Concat(s.Products.Select(p => p.Name)),
        ["Concat_Distinct_second"] = s => s.Products.Select(p => p.Name).Concat(s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Distinct()),
        ["Concat_Distinct_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Note }).Distinct().Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Note }).Distinct()),
        ["Concat_Distinct_paged"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Distinct().OrderBy(r => r.Price).Take(2).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price })),
        ["Concat_GroupBy"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Name).Select(g => new { g.Key, N = g.Count() }).Concat(s.Owners.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Count() })),
        ["Union_GroupBy_second"] = s => s.Owners.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Sum(x => x.Rank) }).Union(s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Name).Select(g => new { g.Key, N = g.Sum(x => x.Price) })),
        ["Concat_GroupBy_both"] = s => (from o in s.Owners from i in o.Items group new { o, i } by o.Name into g select new { g.Key, N = g.Sum(x => x.o.Rank * x.i.Price) }).Where(x => x.N > 5).Concat(from o in s.Owners from r in o.Refs group r by o.Name into g select new { g.Key, N = g.Max(x => x.Value) }),

        // Joins from the element
        ["Join_then_Union"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select p.Name).Union(s.Products.Select(x => x.Name)),
        ["Join_second"] = s => s.Owners.Select(o => o.Name).Union(from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select p.Name),
        ["Join_in_both"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select new { i.Name, P = p.Name }).Concat(from o in s.Owners from r in o.Refs join p in s.Products on r.ProductId equals p.Id select new { r.Name, P = p.Name }),
        ["Join_paged"] = s => s.Products.Select(x => new { x.Name, Price = x.Rank }).Concat((from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id orderby p.Rank, i.Price select new { p.Name, i.Price }).Skip(1).Take(2)),
        ["Join_grouped"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id group new { i, p } by p.Name into g select new { g.Key, N = g.Sum(x => x.i.Price * x.p.Rank) }).Union(s.Products.Select(p => new { Key = p.Name, N = p.Rank })),
        ["Join_plain_and_SelectMany"] = s => (from o in s.Owners join p in s.Products on o.ProductId equals p.Id select new { o.Name, P = p.Name }).Concat(from o in s.Owners from i in o.Items select new { i.Name, P = o.Name }),
        ["LeftJoin_unmatched"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into j from p in j.DefaultIfEmpty() where p == null select i.Name).Concat(s.Products.Select(p => p.Name)),
        ["LeftJoin_conditional"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into j from p in j.DefaultIfEmpty() select new { i.Name, R = p == null ? 0 : p.Rank }).Concat(s.Products.Select(p => new { p.Name, R = p.Rank })),

        // Several set operations
        ["Three_operands"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Union(s.Products.Select(p => p.Name)).Union(s.Owners.SelectMany(o => o.Refs).Select(r => r.Name)),
        ["Nested_operand"] = s => s.Products.Select(p => p.Name).Concat(s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Union(s.Owners.SelectMany(o => o.Refs).Select(r => r.Name))),
        ["Nested_operand_paged"] = s => s.Products.Select(p => p.Name).Concat(s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Union(s.Owners.SelectMany(o => o.Refs).Select(r => r.Name)).OrderBy(x => x).Take(2)),
        ["Filter_between"] = s => s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Union(s.Products.Select(p => p.Name)).Where(x => x != "P1").Except(s.Owners.SelectMany(o => o.Refs).Select(r => r.Name)),

        // Operators over the combined rows
        ["Then_Where"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Products.Select(p => new { p.Name, Price = p.Rank })).Where(r => r.Price > 2),
        ["Then_Where_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Note }).Concat(s.Products.Select(p => new { p.Name, Note = (string?)p.Name })).Where(r => r.Note == null),
        ["Then_Where_converted"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Grade }).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Grade })).Where(r => r.Grade == Grade.High),
        ["Then_Where_bool"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Flag }).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, i.Flag })).Where(r => !r.Flag),
        ["Then_OrderBy_Take"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Products.Select(p => new { p.Name, Price = p.Rank })).OrderBy(r => r.Price).ThenBy(r => r.Name).Take(3),
        ["Then_Distinct"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Products.Select(p => new { p.Name, Price = p.Rank })).Distinct(),
        ["Then_GroupBy"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Products.Select(p => new { p.Name, Price = p.Rank })).GroupBy(r => r.Name).Select(g => new { g.Key, N = g.Sum(x => x.Price) }),
        ["Then_GroupBy_filtered"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name, Price = r.Value })).GroupBy(r => r.Name).Where(g => g.Count() > 1).Select(g => new { g.Key, N = g.Max(x => x.Price) }),
        ["Then_Count"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Union(s.Products.Select(p => new { p.Name, Price = p.Rank })).Count()],
        ["Then_Sum"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Products.Select(p => new { p.Name, Price = p.Rank })).Sum(r => r.Price)],
        ["Then_Average"] = s => [s.Owners.SelectMany(o => o.Refs, (o, r) => r.Value).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => i.Price)).Average()],
        ["Then_Max"] = s => [s.Owners.SelectMany(o => o.Items).Select(i => i.Price).Concat(s.Products.Select(p => p.Rank)).Max()],
        ["Then_Contains"] = s => [s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Union(s.Products.Select(p => p.Name)).Contains("Bob")],
        ["Then_First"] = s => [s.Owners.SelectMany(o => o.Items).Select(i => i.Name).Union(s.Products.Select(p => p.Name)).OrderBy(x => x).First()],
        ["Then_Last"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Price }).Concat(s.Products.Select(p => new { p.Name, Price = p.Rank })).OrderBy(r => r.Price).Last()],
    };

    public static TheoryData<string> UnorderedNames => new(Unordered.Keys);
    public static TheoryData<string> OrderedNames => new(Ordered.Keys);
    public static TheoryData<string> SetOperationNames => new(SetOperations.Keys);

    [Theory]
    [MemberData(nameof(UnorderedNames))]
    public void Gives_the_rows_of_LINQ_to_objects(string name)
        => AssertSameRows(Unordered[name], rows => rows.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(OrderedNames))]
    public void Gives_the_rows_of_LINQ_to_objects_in_order(string name)
        => AssertSameRows(Ordered[name], rows => rows);

    [Theory]
    [MemberData(nameof(SetOperationNames))]
    public void Set_operation_gives_the_rows_of_LINQ_to_objects(string name)
        => AssertSameRows(SetOperations[name], rows => rows.Order(StringComparer.Ordinal));

    // The array of the owner, read again after the $unwind has put one of its elements in its place.
    private static readonly Dictionary<string, Func<Source, IEnumerable<object?>>> UnwoundArrays = new()
    {
        ["Where_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i.Name),
        ["Where_count_method"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count() > 1).Select(r => r.i.Name),
        ["Where_count_and_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1 && r.i.Price > 5).Select(r => new { r.o.Name, Item = r.i.Name }),
        ["Where_count_or_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1 || r.i.Price > 5).Select(r => r.i.Name),
        ["Where_not_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => !(r.o.Items.Count > 1)).Select(r => r.i.Name),
        ["Where_any"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Price > 10)).Select(r => r.i.Name),
        ["Where_any_without_condition"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any()).Select(r => r.i.Name),
        ["Where_all"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.All(x => x.Price > 3)).Select(r => r.i.Name),
        ["Where_count_of_some"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count(x => x.Price > 3) == 1).Select(r => r.i.Name),
        ["Where_more_than_average"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.i.Price > r.o.Items.Average(x => x.Price)).Select(r => r.i.Name),
        ["Where_the_greatest"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.i.Price == r.o.Items.Max(x => x.Price)).Select(r => new { r.o.Name, Item = r.i.Name }),
        ["Where_any_compared_with_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Price < r.i.Price)).Select(r => r.i.Name),
        ["Where_any_compared_with_owner_and_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Price < r.i.Price && x.Price > r.o.Rank)).Select(r => r.i.Name),
        ["Where_count_compared_with_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count >= r.i.Quantity).Select(r => r.i.Name),
        ["Where_element_name_differs"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Sum(x => x.Quantity) > 3).Select(r => r.i.Name),
        ["Where_converted"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count(x => x.Grade == Grade.High) == 1).Select(r => r.i.Name),
        ["Where_nested_array"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Parts.Count > 1)).Select(r => r.i.Name),
        ["Where_nested_object"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Size.Width > 6)).Select(r => r.i.Name),
        ["Where_parameter"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Price < Limit)).Select(r => r.i.Name),
        ["Where_twice"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Where(r => r.o.Items.Any(x => x.Price > 10)).Select(r => r.i.Name),
        ["Where_whole_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i),
        ["Where_whole_element_Distinct"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i).Distinct(),
        ["Where_whole_element_Count"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i).Count()],
        ["Where_Distinct"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => new { r.i.Grade }).Distinct(),
        ["Where_query_syntax"] = s => from o in s.Owners from i in o.Items where o.Items.Count > 1 && i.Price > 3 select new { o.Name, i.Price },
        ["Where_after_a_filter_of_the_owner"] = s => s.Owners.Where(o => o.Rank < 3).SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i.Name),
        ["Where_after_paging_of_the_owner"] = s => s.Owners.OrderBy(o => o.Id).Skip(1).Take(4).SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count == 1).Select(r => r.i.Name),
        ["Where_joined"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id where o.Items.Count > 1 select new { i.Name, P = p.Name },
        ["Where_join_compared"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id where o.Items.Any(x => x.Price > p.Rank && x.Name != i.Name) select new { i.Name, P = p.Name },
        ["Selector_filter"] = s => s.Owners.SelectMany(o => o.Items.Where(i => o.Items.Count > 1), (o, i) => i.Name),
        ["Selector_filter_compared"] = s => s.Owners.SelectMany(o => o.Items.Where(i => i.Price < o.Items.Max(x => x.Price)), (o, i) => new { o.Name, Item = i.Name }),
        ["Selector_filter_of_three"] = s => s.Owners.SelectMany(o => o.Items.Where(i => i.Price > 1).Where(i => o.Items.Any(x => x.Price > i.Price && x.Price > o.Rank)), (o, i) => i.Name),
        ["Selector_filter_whole_element"] = s => s.Owners.SelectMany(o => o.Items.Where(i => o.Items.Count > 1)),
        ["Select_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, o.Items.Count }),
        ["Select_bare_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => o.Items.Count).Select(n => (object?)n),
        ["Select_computed"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { Total = o.Items.Count * i.Price }),
        ["Select_sum"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, N = o.Items.Sum(x => x.Price) }),
        ["Select_share"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, N = i.Quantity * 100 / o.Items.Sum(x => x.Quantity) }),
        ["Select_any"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, N = o.Items.Any(x => x.Price > i.Price) }),
        ["Select_conditional"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, N = o.Items.Count > 1 ? i.Name : "only" }),
        ["Select_text_of_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => Decorate(o.Items.Count.ToString())),
        ["Select_beside_a_filter"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => new { r.i.Name, r.o.Items.Count }),
        ["Select_joined"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select new { i.Name, P = p.Name, o.Items.Count },
        ["Max"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Max(r => r.o.Items.Count)],
        ["Sum"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Sum(r => r.o.Items.Count)],
        ["Any"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Any(r => r.o.Items.Count > 2)],
        ["All"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).All(r => r.o.Items.Count > 1)],
        ["Count"] = s => [s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Count(r => r.o.Items.Count > 1)],
        ["GroupBy_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).GroupBy(r => r.o.Items.Count).Select(g => new { g.Key, N = g.Count() }),
        ["GroupBy_aggregate"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).GroupBy(r => r.o.Name).Select(g => new { g.Key, N = g.Max(r => r.o.Items.Count), S = g.Sum(r => r.o.Items.Sum(x => x.Quantity)) }),
        ["GroupBy_list"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).GroupBy(r => r.o.Name).Select(g => new { g.Key, L = g.OrderBy(r => r.i.Price).Select(r => r.o.Items.Count).ToList() }),
        ["GroupBy_filtered"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).GroupBy(r => r.o.Name).Select(g => new { g.Key, N = g.Count() }),
        ["Concat_projected"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i.Name).Concat(s.Products.Select(p => p.Name)),
        ["Concat_second"] = s => s.Products.Select(p => p.Name).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i.Name)),
        ["Concat_elements"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.i.Price > 5).Select(r => r.i)),
        ["Concat_elements_second"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.i.Price > 5).Select(r => r.i).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i)),
        ["Union_elements"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1).Select(r => r.i.Name).Union(s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count == 1).Select(r => r.i.Name)),
        ["Array_Contains_a_value_of_the_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Where(x => x.Quantity > 1).Select(x => x.Name).Contains(r.i.Name)).Select(r => r.i.Name),
        ["Array_aggregate_of_some"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Where(x => x.Price < r.i.Price).Sum(x => x.Quantity) > 0).Select(r => r.i.Name),
        ["Array_first_by_order"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.OrderBy(x => x.Price).Select(x => x.Name).First() == r.i.Name).Select(r => new { r.o.Name, Item = r.i.Name }),
        ["Array_count_compared_with_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Select(r => new { r.i.Name, Rank = r.o.Items.Count(x => x.Price > r.i.Price) + 1 }),
        ["Array_all_compared_with_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.All(x => x.Price >= r.i.Price)).Select(r => new { r.o.Name, Item = r.i.Name }),
        ["Array_not_any_compared_with_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => !r.o.Items.Any(x => x.Price > r.i.Price)).Select(r => new { r.o.Name, Item = r.i.Name }),
        ["Array_nested_compared_with_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Parts.Any(p => p.Weight < r.i.Price && p.Weight > r.o.Rank))).Select(r => r.i.Name),
        ["Array_compared_with_owned_object_of_the_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Price > r.i.Size.Width)).Select(r => r.i.Name),
        ["Array_compared_with_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Note == r.i.Note && x.Price != r.i.Price)).Select(r => r.i.Name),
        ["Array_compared_with_nullable_of_the_owner"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Quantity > r.o.Score && x.Price != r.i.Price)).Select(r => r.i.Name),
        ["Array_compared_with_converted"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Any(x => x.Grade == r.i.Grade && x.Price != r.i.Price)).Select(r => r.i.Name),
        ["Other_array_compared_with_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Tags.Any(t => t == r.i.Name)).Select(r => r.i.Name),
        ["Array_beside_a_referenced_element"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new { o, r }).Where(x => x.o.Items.Any(i => i.Price > x.r.Value)).Select(x => x.r.Name),
        ["Array_beside_a_plain_join"] = s => from o in s.Owners join p in s.Products on o.ProductId equals p.Id where o.Items.Any(x => x.Price > p.Rank && x.Quantity < o.Rank) select new { o.Name, P = p.Name },
        ["Paging_between"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).OrderBy(r => r.i.Price).Skip(1).Take(3).Where(r => r.o.Items.Any(x => x.Price > r.i.Price)).Select(r => r.i.Name),
        ["Array_item"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items[0].Name == r.i.Name).Select(r => r.i.Name),
        ["Array_first"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.First().Name == r.i.Name).Select(r => r.i.Name),
        ["Concat_rows"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.i.Price > 5).Concat(s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.i.Price < 5)).Where(r => r.o.Items.Count > 1).Select(r => r.i.Name),
        ["Where_left_joined"] = s => (from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into ps from p in ps.DefaultIfEmpty() where o.Items.Count > 1 select new { i.Name, P = p == null ? null : p.Name }),
        ["GroupBy_list_of_any"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).GroupBy(r => r.o.Name).Select(g => new { g.Key, L = g.OrderBy(r => r.i.Price).Select(r => r.o.Items.Any(x => x.Price > 5)).ToList() }),
        ["GroupBy_aggregate_compared_with_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).GroupBy(r => r.o.Name).Select(g => new { g.Key, N = g.Sum(r => r.o.Items.Count(x => x.Price > r.i.Price)) }),
        ["GroupBy_composite_key_and_filter"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).GroupBy(r => new { r.o.Name, r.o.Items.Count }).Where(g => g.Max(r => r.o.Items.Count) > 1).Select(g => new { g.Key, N = g.Count() }),
        ["Union_computed"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Select(r => new { r.i.Name, N = r.o.Items.Count }).Union(s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Select(r => new { r.i.Name, N = r.o.Items.Sum(x => x.Quantity) })),
        ["Select_Distinct"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Select(r => new { N = r.o.Items.Count }).Distinct(),
        ["OrderBy_Take_whole_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).OrderBy(r => r.o.Items.Count).ThenBy(r => r.i.Price).Take(2).Select(r => r.i),
        ["Ahead_of_the_SelectMany"] = s => s.Owners.Where(o => o.Items.Count > 1).SelectMany(o => o.Items).Select(i => i.Name)
    };

    private static readonly Dictionary<string, Func<Source, IEnumerable<object?>>> SortedByUnwoundArrays = new()
    {
        ["OrderBy_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).OrderBy(r => r.o.Items.Count).ThenBy(r => r.i.Price).Select(r => r.i.Name),
        ["OrderByDescending_sum"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).OrderByDescending(r => r.o.Items.Sum(x => x.Price)).ThenByDescending(r => r.i.Price).Select(r => r.i.Name),
        ["ThenBy_count"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).OrderBy(r => r.o.Name).ThenBy(r => r.o.Items.Count).ThenBy(r => r.i.Price).Select(r => r.i.Name),
        ["OrderBy_share_and_Take"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).OrderBy(r => r.i.Price - r.o.Items.Max(x => x.Price)).ThenBy(r => r.i.Price).Take(3).Select(r => r.i.Name),
        ["OrderBy_count_whole_element"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).OrderBy(r => r.o.Items.Count).ThenBy(r => r.i.Price).Select(r => r.i),
        ["Take_then_Where"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).OrderBy(r => r.i.Price).Take(3).Where(r => r.o.Items.Count > 1).Select(r => r.i.Name)
    };

    public static TheoryData<string> UnwoundArrayNames => new(UnwoundArrays.Keys);
    public static TheoryData<string> SortedByUnwoundArrayNames => new(SortedByUnwoundArrays.Keys);

    [Theory]
    [MemberData(nameof(UnwoundArrayNames))]
    public void Reads_the_unwound_array_again(string name)
    {
        Assert.SkipUnless(
            database.TestServer.SupportsSortArray || name is not ("GroupBy_list" or "GroupBy_list_of_any" or "Array_first_by_order"),
            "Sorting the elements needs $sortArray (server 5.2+).");

        AssertSameRows(UnwoundArrays[name], rows => rows.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(SortedByUnwoundArrayNames))]
    public void Sorts_by_the_unwound_array(string name)
        => AssertSameRows(SortedByUnwoundArrays[name], rows => rows);

    [Fact]
    public void Refuses_what_the_rows_of_an_unwound_array_do_not_hold()
    {
        using var db = CreateContext();
        var rows = db.Owners.SelectMany(o => o.Items, (o, i) => new { o, i }).Where(r => r.o.Items.Count > 1);

        // The owner, in whose document is an element and not the array, and the array of whole objects.
        Assert.ThrowsAny<Exception>(() => rows.Select(r => r.o).ToList());
        Assert.ThrowsAny<Exception>(() => rows.Select(r => new { r.i.Name, r.o.Items }).ToList());

        // An array of another collection, and a document that a left join can leave out.
        Assert.ThrowsAny<Exception>(
            () => db.Owners.SelectMany(o => o.Refs, (o, r) => new { o, r }).Where(x => x.o.Refs.Count > 1).Select(x => x.r.Name).ToList());
        Assert.ThrowsAny<Exception>(
            () => (from o in db.Owners
                   from i in o.Items
                   join p in db.Products on i.ProductId equals p.Id into ps
                   from p in ps.DefaultIfEmpty()
                   where o.Items.Any(x => x.Price > p!.Rank)
                   select i.Name).ToList());
    }

    [Fact]
    public void Reads_the_arrays_of_a_hierarchy_beside_other_documents()
    {
        var prefix = Guid.NewGuid().ToString("N")[..8];
        var options = new DbContextOptionsBuilder<BoxDb>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(MongoQueryProvider.NativeOnly);
        Box[] boxes =
        [
            new Box { Id = 1, OtherId = 2, Things = [new() { Size = 1 }, new() { Size = 2 }] },
            new Crate { Id = 2, OtherId = 3, Weight = 1, Codes = [2, 4], Things = [new() { Size = 3 }, new() { Size = 4 }, new() { Size = 5 }], Labels = [new() { Size = 7 }, new() { Size = 9 }] },
            new Crate { Id = 3, OtherId = 2, Weight = 5, Codes = [3], Things = [new() { Size = 6 }], Labels = [new() { Size = 8 }] }
        ];
        using (var db = new BoxDb(options.Options, prefix))
        {
            db.AddRange(boxes);
            db.Add(new Odd { Id = 1, Note = "n", Things = [new() { Size = 1 }] });
            db.SaveChanges();
        }

        using (var db = new BoxDb(options.Options, prefix))
        {
            AssertSame(q => q.SelectMany(b => b.Things, (b, t) => new { b, t }).Where(r => r.b.Things.Any(x => x.Size > r.t.Size)).Select(r => r.t.Size));
            AssertSame(
                q => q.OfType<Crate>().SelectMany(b => b.Things, (b, t) => new { b, t }).Where(r => r.b.Things.Count > 1 && r.b.Labels.Count > 1)
                    .Select(r => r.t.Size));
            AssertSame(
                q => q.OfType<Crate>().SelectMany(b => b.Things, (b, t) => new { b, t }).Where(r => r.b.Labels.Any(x => x.Size > r.t.Size + r.b.Things.Count))
                    .Select(r => r.t.Size));

            // A member of the row that only its derived type has.
            AssertSame(q => q.OfType<Crate>().Where(b => b.Things.Any(x => x.Size > b.Weight)).Select(b => b.Id));
            AssertSame(q => q.OfType<Crate>().Where(b => !b.Things.Any(x => b.Codes.Contains(x.Size))).Select(b => b.Id));
            AssertSame(q => q.OfType<Crate>().GroupBy(b => b.OtherId).Select(g => g.Key * 100 + g.Sum(r => r.Things.Count(x => x.Size > r.Weight))));

            // A member of a joined document that is read through a cast, inside a condition on the elements.
            AssertSame(q => q.Join(q, b => b.OtherId, c => c.Id, (b, c) => new { b, c }).Where(r => r.b.Things.Any(x => x.Size > ((Crate)r.c).Weight)).Select(r => r.b.Id));
            AssertSame(q => q.Join(q, b => b.OtherId, c => c.Id, (b, c) => new { b, c }).Where(r => !r.b.Things.Any(x => x.Size > (r.c as Crate)!.Weight)).Select(r => r.b.Id));
            AssertSame(q => q.Join(q, b => b.OtherId, c => c.Id, (b, c) => new { b, c }).Where(r => r.b.Things.Count(x => x.Size > ((Crate)r.c).Weight) == 1).Select(r => r.b.Id));
            AssertSame(q => q.Join(q, b => b.OtherId, c => c.Id, (b, c) => new { b, c }).Where(r => r.b.Things.Where(x => x.Size > ((Crate)r.c).Weight).Sum(x => x.Size) > 2).Select(r => r.b.Id));
            AssertSame(q => q.Join(q, b => b.OtherId, c => c.Id, (b, c) => new { b, c }).Where(r => r.b.Things.Any(x => ((Crate)r.c).Codes.Contains(x.Size))).Select(r => r.b.Id));
            AssertSame(
                q => from b in q
                     from t in b.Things
                     join c in q on b.OtherId equals c.Id
                     where b.Things.Any(x => x.Size > ((Crate)c).Weight && x.Size != t.Size)
                     select t.Size);

            // The copies of the arrays have nothing that tells the type of the owner, and their field can't also be one of the model.
            Assert.Contains(
                "could not be translated",
                Assert.ThrowsAny<InvalidOperationException>(
                    () => db.Boxes.SelectMany(b => b.Things, (b, t) => new { b, t }).Where(r => ((Crate)r.b).Things.Count > 1).Select(r => r.t.Size).ToList()).Message);
            Assert.Contains(
                "could not be translated",
                Assert.ThrowsAny<InvalidOperationException>(
                    () => db.Odds.SelectMany(b => b.Things, (b, t) => new { b, t }).Where(r => r.b.Things.Count > 0).Select(r => r.b.Note).ToList()).Message);

            void AssertSame(Func<IQueryable<Box>, IQueryable<int>> query)
                => Assert.Equal(query(boxes.AsQueryable()).Order().ToList(), query(db.Boxes).ToList().Order().ToList());
        }
    }

    [Fact]
    public void Refuses_an_operator_over_a_value_that_the_server_does_not_have()
    {
        using var db = CreateContext();

        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Name)).Distinct().ToList());
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Name)).OrderBy(x => x).ToList());
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Name)).Where(x => x != "").ToList());
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Name)).Max());
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Name)).Contains("<Bob>"));
        Assert.ThrowsAny<Exception>(
            () => db.Owners.SelectMany(o => o.Items).Select(i => new { X = Decorate(i.Name) }).GroupBy(r => r.X).Select(g => g.Count()).ToList());
        Assert.ThrowsAny<Exception>(
            () => db.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Name)).Union(db.Owners.Select(o => o.Name)).ToList());

        // The clock is the server's, which can't call the method. A method of EF.Functions has no other implementation.
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Name + DateTime.UtcNow.ToString())).ToList());
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Items).Select(i => Decorate(EF.Property<string>(i, "Missing"))).ToList());
    }

    // Rows of one type, each made in another way.
    private static readonly Dictionary<string, Func<Source, IQueryable<Row>>> Operands = new()
    {
        ["Plain"] = s => s.Products.Select(p => new Row { Name = p.Name, Number = p.Rank }),
        ["Constant"] = s => s.Products.Select(p => new Row { Name = "P1", Number = p.Rank }),
        ["Owned"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new Row { Name = i.Name, Number = i.Price }),
        ["Owned_null"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new Row { Name = i.Note, Number = o.Rank }),
        ["Owned_constant"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new Row { Name = i.Name, Number = 2 }),
        ["Owned_filtered"] = s => s.Owners.Where(o => o.Rank < 3).SelectMany(o => o.Items.Where(i => i.Price > 2), (o, i) => new { o, i }).Where(x => x.i.Quantity > 2).Select(x => new Row { Name = x.i.Name, Number = x.o.Rank }),
        ["Owned_paged"] = s => s.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Skip(1).Take(3).Select(i => new Row { Name = i.Name, Number = i.Price }),
        ["Owned_distinct"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new Row { Name = i.Name, Number = i.Weight > 1 ? 9 : 2 }).Distinct(),
        ["Owned_grouped"] = s => s.Owners.SelectMany(o => o.Items).GroupBy(i => i.Name).Select(g => new Row { Name = g.Key, Number = g.Sum(i => i.Price) }),
        ["Owned_joined"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id select new Row { Name = p.Name, Number = p.Rank },
        ["Owned_left_joined"] = s => from o in s.Owners from i in o.Items join p in s.Products on i.ProductId equals p.Id into j from p in j.DefaultIfEmpty() select new Row { Name = p.Name, Number = i.Price },
        ["Referenced"] = s => s.Owners.SelectMany(o => o.Refs, (o, r) => new Row { Name = r.Name, Number = r.Value }),
        ["Referenced_paged"] = s => s.Owners.SelectMany(o => o.Refs).Where(r => r.Value > 1).OrderBy(r => r.Value).Take(1).Select(r => new Row { Name = r.Name, Number = r.Value }),
        ["Referenced_twice"] = s => from o in s.Owners from r in o.Refs from l in r.Leaves select new Row { Name = l.Name, Number = r.Value },
        ["Combined"] = s => s.Owners.SelectMany(o => o.Items, (o, i) => new Row { Name = i.Name, Number = i.Price }).Concat(s.Owners.SelectMany(o => o.Refs, (o, r) => new Row { Name = r.Name, Number = r.Value })),
    };

    public static TheoryData<string> OperandNames => new(Operands.Keys);

    [Theory]
    [MemberData(nameof(OperandNames))]
    public void Every_operand_combines_with_every_other(string name)
    {
        using var db = CreateContext();
        Source source = new(db.Owners.AsNoTracking(), db.Products.AsNoTracking());
        var alone = Operands.ToDictionary(o => o.Key, o => o.Value(source).ToList());
        var first = Operands[name](source);

        Assert.All(alone, rows => Assert.NotEmpty(rows.Value));

        foreach (var (otherName, other) in Operands)
        {
            Check("Concat", first.Concat(other(source)), alone[name].Concat(alone[otherName]));
            Check("Union", first.Union(other(source)), alone[name].Union(alone[otherName]));
            Check("Intersect", first.Intersect(other(source)), alone[name].Intersect(alone[otherName]));
            Check("Except", first.Except(other(source)), alone[name].Except(alone[otherName]));

            void Check(string operation, IQueryable<Row> actual, IEnumerable<Row> expected)
                => Assert.Equal(
                    expected.Select(r => $"{operation} {otherName}: {r.Name ?? "null"} {r.Number}").Order(StringComparer.Ordinal),
                    actual.ToList().Select(r => $"{operation} {otherName}: {r.Name ?? "null"} {r.Number}").Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Refuses_a_set_operation_over_whole_elements()
    {
        // The rows of an operand would have to be compared as entities, or as owned objects without the key of their owner.
        using var db = CreateContext();

        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Items).Concat(db.Owners.SelectMany(o => o.Items)).ToList());
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Refs).Union(db.Owners.SelectMany(o => o.Refs)).ToList());
        Assert.ThrowsAny<Exception>(
            () => db.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i }).Union(db.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i })).ToList());
        Assert.ThrowsAny<Exception>(
            () => db.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name, r }).Union(db.Owners.SelectMany(o => o.Refs, (o, r) => new { o.Name, r })).Count());
        Assert.ThrowsAny<Exception>(
            () => db.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, o.Address }).Union(db.Owners.SelectMany(o => o.Items, (o, i) => new { i.Name, o.Address })).ToList());
        Assert.ThrowsAny<Exception>(
            () => db.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Size }).Union(db.Owners.SelectMany(o => o.Items, (o, i) => new { o.Name, i.Size })).Count());
    }

    [Fact]
    public void Refuses_a_set_operation_over_keys_with_their_members_in_another_order()
    {
        // The server compares objects with the order of their members, and a key is written once for its group.
        using var db = CreateContext();
        var grouped = db.Products.GroupBy(p => new Row { Number = p.Rank, Name = p.Name }).Select(g => new { g.Key });
        var plain = db.Products.Select(p => new { Key = new Row { Name = p.Name, Number = p.Rank } });

        Assert.Equal(2, grouped.ToList().Count);
        Assert.Throws<NativeTranslationNotSupportedException>(() => grouped.Union(plain).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => plain.Union(grouped).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => plain.Union(plain.Concat(grouped)).ToList());
    }

    [Fact]
    public void Set_operation_reads_an_unmatched_document_like_the_query_without_it()
    {
        using var db = CreateContext();
        var joined =
            from o in db.Owners
            from i in o.Items
            join p in db.Products on i.ProductId equals p.Id into j
            from p in j.DefaultIfEmpty()
            select new { i, p };

        // The product of "Bob" isn't there: a null is a value, but a number that can't be null has none, whichever operand it comes from.
        Assert.Equal(
            ["Bob:", "Gadget:P2", "Gizmo:P2", "P1:P1", "P2:P2", "Widget:P1"],
            joined.Select(r => new { r.i.Name, X = (string?)r.p.Name }).Union(db.Products.Select(p => new { p.Name, X = (string?)p.Name }))
                .ToList().Select(r => r.Name + ":" + r.X).Order());
        Assert.Throws<InvalidOperationException>(
            () => joined.Select(r => new { r.i.Name, X = r.p.Rank }).Concat(db.Products.Select(p => new { p.Name, X = p.Rank })).ToList());
        Assert.Throws<InvalidOperationException>(
            () => db.Products.Select(p => new { p.Name, X = p.Rank }).Concat(joined.Select(r => new { r.i.Name, X = r.p.Rank })).ToList());
    }

    [Fact]
    public void Set_operation_reads_a_missing_element_like_the_query_without_it()
    {
        // Documents saved before the property was added: a required one reads as its default, unlike one that is stored as null.
        using var db = CreateContext();
        var items = db.Owners.SelectMany(o => o.Items, (o, i) => new { i.ProductId, i.Price });
        var refs = db.Owners.SelectMany(o => o.Refs, (o, r) => new { ProductId = r.Id, Price = r.Value });

        Change("Owners", Builders<BsonDocument>.Update.Unset("Items.0.Price"));
        Change("Refs", Builders<BsonDocument>.Update.Unset("Value"));

        decimal[] itemPrices = [0, 2, 4, 6, 19];
        decimal[] refPrices = [0, 1, 7];
        Assert.Equal(itemPrices, items.ToList().Select(r => r.Price).Order());
        Assert.Equal(itemPrices, items.Union(items).ToList().Select(r => r.Price).Order());
        Assert.Equal(itemPrices.Concat(itemPrices).Order(), items.Distinct().Concat(items).ToList().Select(r => r.Price).Order());
        Assert.Equal(refPrices, refs.ToList().Select(r => r.Price).Order());
        Assert.Equal(itemPrices.Concat(refPrices).Order(), items.Concat(refs).ToList().Select(r => r.Price).Order());

        Change("Owners", Builders<BsonDocument>.Update.Set("Items.0.Price", BsonNull.Value));

        Assert.Throws<InvalidOperationException>(() => items.ToList());
        Assert.Throws<InvalidOperationException>(() => items.Union(items).ToList());
        Assert.Throws<InvalidOperationException>(() => refs.Concat(items).ToList());

        void Change(string collection, UpdateDefinition<BsonDocument> update)
            => database.MongoDatabase.GetCollection<BsonDocument>(db.Prefix + collection).UpdateOne(Builders<BsonDocument>.Filter.Eq("_id", 1), update);
    }

    [Fact]
    public void Set_operation_reads_a_member_of_a_derived_element_as_null_where_it_is_not_there()
    {
        var options = new DbContextOptionsBuilder<HierarchyDb>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(MongoQueryProvider.NativeOnly);
        using var db = new HierarchyDb(options.Options, Guid.NewGuid().ToString("N")[..8]);
        db.AddRange(
            new Shelf { Id = 1, Score = null, Books = [new() { Id = 1 }, new Novel { Id = 2, Pages = 7 }] },
            new Shelf { Id = 2, Score = 7, Books = [new() { Id = 3 }] });
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var pages = db.Shelves.SelectMany(s => s.Books, (s, b) => new { N = (int?)((Novel)b).Pages });
        var scores = db.Shelves.Select(s => new { N = s.Score });

        Assert.Equal([null, null, 7], pages.ToList().Select(r => r.N).Order());
        Assert.Equal([null, 7], pages.Union(scores).ToList().Select(r => r.N).Order());
        Assert.Equal([null, 7], scores.Union(pages).ToList().Select(r => r.N).Order());
        Assert.Equal([null, 7], pages.Distinct().Union(pages).ToList().Select(r => r.N).Order());
        Assert.Empty(pages.Except(scores).ToList());
    }

    [Fact]
    public void Change_of_case_is_null_for_a_null()
    {
        using var db = CreateContext();

        Assert.Equal(
            ["Bob:N", "Gadget:N", "Gizmo:", "Widget:", "Widget:"],
            db.Owners.SelectMany(o => o.Items).Select(i => new { i.Name, X = i.Note!.ToUpper() }).ToList().Select(r => r.Name + ":" + r.X).Order());
        Assert.Equal(
            [null, null, null, "Nx", "Nx"],
            db.Owners.SelectMany(o => o.Items).Select(i => i.Note!.ToUpper().Trim() + "x").ToList().Order());
        Assert.Equal(
            ["<N>", "<N>", "<null>", "<null>", "<null>"],
            db.Owners.SelectMany(o => o.Items).Select(i => Decorate(i.Note!.ToUpper())).ToList().Order());
        Assert.Equal(
            [null, "P1", "P1", "P2", "P2"],
            (from o in db.Owners
             from i in o.Items
             join p in db.Products on i.ProductId equals p.Id into j
             from p in j.DefaultIfEmpty()
             select p.Name.ToUpper()).ToList().Order());
    }

    [Fact]
    public void Value_of_a_null_throws()
    {
        using var db = CreateContext();

        Assert.Throws<InvalidOperationException>(() => db.Owners.SelectMany(o => o.Items, (o, i) => new { X = o.Score!.Value }).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Owners.SelectMany(o => o.Items, (o, i) => new { X = (int)o.Score! }).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Owners.SelectMany(o => o.Items, (o, i) => new { X = Twice(o.Score!.Value) }).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Owners.SelectMany(o => o.Items, (o, i) => new { X = Twice((int)o.Score!) }).ToList());
        Assert.Throws<InvalidOperationException>(
            () => db.Owners.Join(db.Products, o => o.ProductId, p => p.Id, (o, p) => new { X = o.Score!.Value, p.Name }).ToList());
        Assert.Equal(
            [2, 2, 9],
            db.Owners.Where(o => o.Score != null).SelectMany(o => o.Items, (o, i) => new { X = o.Score!.Value }).ToList().Select(r => r.X).Order());

        // An aggregate skips the null, as it does over other values that the server reads.
        Assert.Equal(9, db.Owners.SelectMany(o => o.Items, (o, i) => o.Score!.Value).Max());
        Assert.Equal(
            13d / 3, db.Owners.Where(o => o.Score != null).SelectMany(o => o.Items, (o, i) => o.Score!.Value).Average(), precision: 10);
    }

    [Fact]
    public void Leaves_a_method_of_the_driver_to_the_driver()
    {
        using var db = CreateContext();
        using var withFallback = CreateContext(MongoQueryProvider.Native);

        Assert.Throws<NativeTranslationNotSupportedException>(
            () => db.Owners.SelectMany(o => o.Items).Select(i => i.When.Truncate(MongoDB.Driver.Linq.DateTimeUnit.Month)).ToList());
        Assert.All(
            withFallback.Owners.SelectMany(o => o.Items).Select(i => i.When.Truncate(MongoDB.Driver.Linq.DateTimeUnit.Month)).ToList(), d => Assert.Equal(new(2024, 1, 1), d));
    }

    [Fact]
    public void Refuses_a_group_that_would_read_a_missing_document_or_compare_a_whole_one()
    {
        using var db = CreateContext();
        var joined =
            from o in db.Owners
            from i in o.Items
            join p in db.Products on i.ProductId equals p.Id into g
            from p in g.DefaultIfEmpty()
            select new { o, i, p };

        // Without a product there is no value to group, compare or list, and a default one would look like a real one.
        Assert.ThrowsAny<Exception>(() => joined.GroupBy(r => r.p.Rank).Select(g => new { g.Key, N = g.Count() }).ToList());
        Assert.ThrowsAny<Exception>(() => joined.GroupBy(r => r.i.Price > r.p.Rank).Select(g => new { g.Key, N = g.Count() }).ToList());
        Assert.ThrowsAny<Exception>(() => joined.GroupBy(r => r.o.Name).Select(g => new { g.Key, N = g.Count(r => r.p.Rank < r.i.Price) }).ToList());
        Assert.ThrowsAny<Exception>(() => joined.GroupBy(r => r.o.Name).Select(g => new { g.Key, N = g.Max(r => r.p.Rank * r.i.Price) }).ToList());
        Assert.ThrowsAny<Exception>(
            () => joined.GroupBy(r => r.o.Name).Select(g => new { g.Key, L = g.OrderBy(r => r.i.Price).Select(r => r.p.Rank).ToList() }).ToList());

        Assert.ThrowsAny<Exception>(
            () => joined.GroupBy(r => r.o.Name).Select(g => new { g.Key, N = g.Select(r => r.p.Rank).Distinct().Count() }).ToList());

        // Whole owned objects are not compared (#280).
        Assert.ThrowsAny<Exception>(
            () => db.Owners.SelectMany(o => o.Items).GroupBy(i => i.Size).Select(g => new { g.Key.Width, N = g.Count() }).ToList());
    }

    // The rows of a group are an array by then. A value of the row would be read from the group, and not from its element of that array (#280).
    private static readonly Dictionary<string, Func<Source, IEnumerable<object?>>> NestedInGroupedRow = new()
    {
        ["Owned_collection"] = s => from o in s.Owners from i in o.Items group new { o, i } by o.Name into g select new { g.Key, L = g.OrderBy(x => x.i.Price).Select(x => x.i.Parts.Count(p => p.Weight < x.o.ProductId)).ToList() },
        ["Owned_collection_filter"] = s => from o in s.Owners from i in o.Items group new { o, i } by o.Name into g select new { g.Key, L = g.Where(x => x.i.Parts.Any(p => p.Weight != x.o.Id)).OrderBy(x => x.i.Price).Select(x => x.i.Name).ToList() },
        ["Array"] = s => from o in s.Owners from i in o.Items group new { o, i } by o.Name into g select new { g.Key, L = g.OrderBy(x => x.i.Price).Select(x => x.o.Tags.Count(t => t != x.o.Name)).ToList() },
        ["Key"] = s => from o in s.Owners from i in o.Items group new { o, i } by i.Quantity into g select new { g.Key, L = g.OrderBy(x => x.i.Price).Select(x => x.i.Parts.Count(p => p.Weight == x.o.Id)).ToList() },
        ["Plain_join"] = s => from o in s.Owners join p in s.Products on o.ProductId equals p.Id group new { o, p } by p.Name into g select new { g.Key, L = g.OrderBy(x => x.o.Id).Select(x => x.o.Items.Count(i => i.ProductId == x.o.ProductId)).ToList() },
        ["Plain_join_key"] = s => from o in s.Owners join p in s.Products on o.ProductId equals p.Id group new { o, p } by p.Id into g select new { g.Key, L = g.OrderBy(x => x.o.Id).Select(x => x.o.Items.Count(i => i.ProductId == x.o.Id)).ToList() },
        ["Joined_document"] = s => from o in s.Owners join p in s.Products on o.ProductId equals p.Id group new { o, p } by p.Name into g select new { g.Key, L = g.OrderBy(x => x.o.Id).Select(x => x.o.Items.Count(i => i.ProductId == x.p.Id)).ToList() },
    };

    public static TheoryData<string> NestedInGroupedRowNames => new(NestedInGroupedRow.Keys);

    [Theory]
    [MemberData(nameof(NestedInGroupedRowNames))]
    public void Refuses_to_read_the_row_from_a_lambda_inside_one_over_a_group(string name)
    {
        var exception = Assert.ThrowsAny<Exception>(() => AssertSameRows(NestedInGroupedRow[name], rows => rows));
        Assert.Contains("could not be translated", exception.Message);
    }

    [Fact]
    public async Task Reads_an_inner_select_as_a_base_type()
    {
        await using var db = CreateContext();
        var names = CreateData().Owners.SelectMany(o => o.Items).Select(i => (object)i.Name).Order().ToList();

        Assert.Equal(names, (await db.Owners.SelectMany<Owner, object>(o => o.Items.Select(i => i.Name)).ToListAsync()).Order());
        Assert.Equal(
            names,
            (await db.Owners.SelectMany<Owner, object, object>(o => o.Items.Select(i => i.Name), (o, n) => n).ToListAsync()).Order());
        Assert.NotNull(await db.Owners.SelectMany<Owner, object>(o => o.Items.Select(i => i.Name)).FirstAsync());
    }

#if !EF8
    [Fact]
    public void Refuses_a_bulk_operation_over_the_unwound_rows()
    {
        // The rows' keys are not those of the owners, so a delete that ran would remove the wrong documents.
        using var db = CreateContext();
        var owners = db.Owners.Count();

        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Refs).ExecuteDelete());
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Refs).Where(r => r.Value > 5).ExecuteDelete());
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Refs).OrderBy(r => r.Value).Take(2).ExecuteDelete());
        Assert.ThrowsAny<Exception>(() => db.Owners.SelectMany(o => o.Items).OrderBy(i => i.Price).Take(2).ExecuteDelete());

        Assert.NotEqual(0, owners);
        Assert.Equal(owners, db.Owners.Count());
    }
#endif

    private static int Twice(int number) => number * 2;

    private static string Decorate(string? text) => "<" + (text ?? "null") + ">";

    private void AssertSameRows(
        Func<Source, IEnumerable<object?>> query, Func<IEnumerable<string>, IEnumerable<string>> order)
    {
        var (owners, products) = CreateData();
        var expected = order(Rows(query(new(owners.AsQueryable(), products.AsQueryable())))).ToList();

        using var db = CreateContext();
        var actual = order(Rows(query(new(db.Owners.AsNoTracking(), db.Products.AsNoTracking())))).ToList();

        Assert.Equal(expected, actual);
    }

    private static IEnumerable<string> Rows(IEnumerable<object?> rows)
        => rows.Select(row => JsonSerializer.Serialize(row)).ToList();

    private Db CreateContext(MongoQueryProvider provider = MongoQueryProvider.NativeOnly)
    {
        var prefix = Guid.NewGuid().ToString("N")[..8];
        var options = new DbContextOptionsBuilder<Db>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        new MongoDbContextOptionsBuilder(options).UseQueryProvider(provider);

        var db = new Db(options.Options, prefix);
        var (owners, products) = CreateData();
        db.AddRange(owners);
        db.AddRange(products);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        // An owner whose document doesn't have the array at all.
        database.MongoDatabase.GetCollection<BsonDocument>(prefix + "Owners").UpdateOne(
            Builders<BsonDocument>.Filter.Eq("_id", 4), Builders<BsonDocument>.Update.Unset("Items"));
        return db;
    }

    private static (List<Owner> Owners, List<Product> Products) CreateData()
    {
        List<Owner> owners =
        [
            new()
            {
                Id = 1, Name = "Ann", Rank = 3, Score = null, ProductId = 2, Address = new() { City = "Oslo" }, Tags = ["a", "Widget"],
                Items =
                [
                    new()
                    {
                        Name = "Widget", Price = 9, Quantity = 2, Grade = Grade.High, ProductId = 1, When = Date(1), Level = Grade.High, Flag = true, Weight = 1e16, Code = new("6f1b3c52-9d57-4d3e-8b54-0f7f2a1c9e10"), Size = new() { Width = 3 },
                        Parts = [new() { Weight = 1 }, new() { Weight = 5 }]
                    },
                    new() { Name = "Gadget", Note = "n", Price = 19, Quantity = 1, ProductId = 2, When = Date(2), Size = new() { Width = 1 } }
                ],
                Refs =
                [
                    new() { Id = 1, Name = "r1", Value = 9, ProductId = 1, Leaves = [new() { Id = 1, Name = "r1" }, new() { Id = 2, Name = "l2" }] },
                    new() { Id = 2, Name = "Ann", Value = 1, ProductId = 9, Leaves = [new() { Id = 3, Name = "l3" }] }
                ]
            },
            new()
            {
                Id = 2, Name = "Bob", Rank = 1, Score = 2, ProductId = 9, Address = new() { City = "Rome" }, Tags = [],
                Items =
                [
                    new() { Name = "Bob", Note = "n", Price = 4, Quantity = 5, ProductId = 9, When = Date(3), Size = new() { Width = 7 }, Parts = [new() { Weight = 1 }] },
                    new() { Name = "Widget", Price = 2, Quantity = 1, Grade = Grade.High, ProductId = 1, When = Date(4), Size = new() { Width = 2 } }
                ],
                Refs = [new() { Id = 3, Name = "r3", Value = 7, ProductId = 2, OtherId = 1 }]
            },
            new() { Id = 3, Name = "Cid", Rank = 5, Score = 9, ProductId = 1, Address = new() { City = "Oslo" }, Tags = ["b"] },
            new() { Id = 4, Name = "Dee", Rank = 5, Score = 3, ProductId = 1, Address = new() { City = "Bern" }, Tags = ["a"] },
            new()
            {
                Id = 5, Name = "Ann", Rank = 2, Score = 9, ProductId = 1, Address = new() { City = "Bern" }, Tags = ["Gizmo"],
                Items = [new() { Name = "Gizmo", Price = 6, Quantity = 3, ProductId = 2, When = Date(5), Size = new() { Width = 2 } }]
            }
        ];

        return (owners, [new() { Id = 1, Name = "P1", Rank = 3, NextId = 2 }, new() { Id = 2, Name = "P2", Rank = 2, NextId = 9 }]);

        static DateTime Date(int day)
            => new(2024, 1, day, 0, 0, 0, DateTimeKind.Utc);
    }

    public enum Grade
    {
        Low,
        High
    }

    public class Owner
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public decimal Rank { get; set; }
        public int? Score { get; set; }
        public int ProductId { get; set; }
        public Address Address { get; set; } = new();
        public List<string> Tags { get; set; } = [];
        public List<Item> Items { get; set; } = [];
        public List<Ref> Refs { get; set; } = [];
    }

    public class Row : IEquatable<Row>
    {
        public string? Name { get; set; }
        public decimal Number { get; set; }

        public bool Equals(Row? other) => other is not null && Name == other.Name && Number == other.Number;
        public override bool Equals(object? obj) => Equals(obj as Row);
        public override int GetHashCode() => HashCode.Combine(Name, Number);
    }

    public class Pair
    {
        public string? Left { get; set; }
        public string? Right { get; set; }
    }

    public class Address
    {
        public string City { get; set; } = "";
    }

    public class Item
    {
        public string Name { get; set; } = "";
        public string? Note { get; set; }
        public decimal Price { get; set; }
        public int Quantity { get; set; }
        public Grade Grade { get; set; }
        public DateTime When { get; set; }
        public Grade Level { get; set; }
        public bool Flag { get; set; }
        public double Weight { get; set; }
        public Guid Code { get; set; }
        public int ProductId { get; set; }
        public Size Size { get; set; } = new();
        public List<Part> Parts { get; set; } = [];
    }

    public class Size
    {
        public int Width { get; set; }
    }

    public class Part
    {
        public int Weight { get; set; }
    }

    public class Ref
    {
        public int Id { get; set; }
        public int OwnerId { get; set; }
        public string Name { get; set; } = "";
        public decimal Value { get; set; }
        public int ProductId { get; set; }
        public int? OtherId { get; set; }
        public List<Leaf> Leaves { get; set; } = [];
    }

    public class Leaf
    {
        public int Id { get; set; }
        public int RefId { get; set; }
        public string Name { get; set; } = "";
    }

    public class Product
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public decimal Rank { get; set; }
        public int NextId { get; set; }
    }

    private sealed record Source(IQueryable<Owner> Owners, IQueryable<Product> Products);

    private sealed class Db(DbContextOptions<Db> options, string prefix) : DbContext(options)
    {
        public string Prefix { get; } = prefix;
        public DbSet<Owner> Owners { get; set; } = null!;
        public DbSet<Product> Products { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Owner>(b =>
            {
                b.ToCollection(Prefix + "Owners");
                b.Property(o => o.Id).ValueGeneratedNever();
                b.OwnsOne(o => o.Address);
                b.OwnsMany(o => o.Items, i =>
                {
                    i.Property(x => x.Quantity).HasElementName("qty");
                    i.Property(x => x.Grade).HasConversion<string>();
                    i.OwnsOne(x => x.Size);
                    i.OwnsMany(x => x.Parts);
                });
                b.HasMany(o => o.Refs).WithOne().HasForeignKey(r => r.OwnerId);
            });
            modelBuilder.Entity<Ref>(b =>
            {
                b.ToCollection(Prefix + "Refs");
                b.Property(r => r.Id).ValueGeneratedNever();
                b.HasMany(r => r.Leaves).WithOne().HasForeignKey(l => l.RefId);
            });
            modelBuilder.Entity<Leaf>(b =>
            {
                b.ToCollection(Prefix + "Leaves");
                b.Property(l => l.Id).ValueGeneratedNever();
            });
            modelBuilder.Entity<Product>(b =>
            {
                b.ToCollection(Prefix + "Products");
                b.Property(p => p.Id).ValueGeneratedNever();
            });
        }
    }

    public class Shelf
    {
        public int Id { get; set; }
        public int? Score { get; set; }
        public List<Book> Books { get; set; } = [];
    }

    public class Book
    {
        public int Id { get; set; }
        public int ShelfId { get; set; }
    }

    public class Novel : Book
    {
        public int Pages { get; set; }
    }

    private sealed class HierarchyDb(DbContextOptions<HierarchyDb> options, string prefix) : DbContext(options)
    {
        public DbSet<Shelf> Shelves { get; set; } = null!;
        public DbSet<Book> Books { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Shelf>(b =>
            {
                b.ToCollection(prefix + "Shelves");
                b.Property(s => s.Id).ValueGeneratedNever();
                b.HasMany(s => s.Books).WithOne().HasForeignKey(x => x.ShelfId);
            });
            modelBuilder.Entity<Book>(b =>
            {
                b.ToCollection(prefix + "Books");
                b.Property(x => x.Id).ValueGeneratedNever();
            });
            modelBuilder.Entity<Novel>();
        }
    }

    public class Box
    {
        public int Id { get; set; }
        public int OtherId { get; set; }
        public List<Thing> Things { get; set; } = [];
    }

    public class Crate : Box
    {
        public int Weight { get; set; }
        public List<int> Codes { get; set; } = [];
        public List<Thing> Labels { get; set; } = [];
    }

    public class Odd
    {
        public int Id { get; set; }
        public string Note { get; set; } = "";
        public List<Thing> Things { get; set; } = [];
    }

    public class Thing
    {
        public int Size { get; set; }
    }

    // The arrays, and what is in them, are stored under other names.
    private sealed class BoxDb(DbContextOptions<BoxDb> options, string prefix) : DbContext(options)
    {
        public DbSet<Box> Boxes { get; set; } = null!;
        public DbSet<Odd> Odds { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Box>(b =>
            {
                b.ToCollection(prefix + "Boxes");
                b.Property(x => x.Id).ValueGeneratedNever();
                b.OwnsMany(x => x.Things, t =>
                {
                    t.HasElementName("ts");
                    t.Property(x => x.Size).HasElementName("sz");
                });
            });
            modelBuilder.Entity<Odd>(b =>
            {
                b.ToCollection(prefix + "Odds");
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Note).HasElementName("__mongoef_unwound");
                b.OwnsMany(x => x.Things, t =>
                {
                    t.HasElementName("ts");
                    t.Property(x => x.Size).HasElementName("sz");
                });
            });
            modelBuilder.Entity<Crate>().OwnsMany(x => x.Labels, t =>
            {
                t.HasElementName("ls");
                t.Property(x => x.Size).HasElementName("sz");
            });
        }
    }

    private sealed class IgnoreCacheKeyFactory : IModelCacheKeyFactory
    {
        private static int _count;

        public object Create(DbContext context, bool designTime) => Interlocked.Increment(ref _count);
    }
}
