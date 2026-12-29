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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// #280: computing with a small or an unsigned integer that is stored as another type of number. The server computes with it as C# does: with a
/// <c>byte</c>, <c>sbyte</c>, <c>short</c> or <c>ushort</c> as an <c>int</c>, and with a <c>uint</c> as a <c>long</c>.
/// </summary>
public class StoredSmallIntegerComputationTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public enum Level { Low, Medium, High }

    public enum Storage { Representation, Converter }

    public class Row
    {
        public int Id { get; set; }
        public int Other { get; set; }
        public int Group { get; set; }
        public short Short { get; set; }
        public short? MaybeShort { get; set; }
        public byte Byte { get; set; }
        public byte? MaybeByte { get; set; }
        public sbyte SByte { get; set; }
        public sbyte? MaybeSByte { get; set; }
        public ushort UShort { get; set; }
        public ushort? MaybeUShort { get; set; }
        public uint UInt { get; set; }
        public uint? MaybeUInt { get; set; }
        public ulong ULong { get; set; }
        public float Float { get; set; }
        public Level Level { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public short Short { get; set; }
        public byte Byte { get; set; }
        public sbyte SByte { get; set; }
        public ushort UShort { get; set; }
        public uint UInt { get; set; }
    }

    private static List<Row> Rows()
        =>
        [
            new()
            {
                Id = 1, Other = 3, Group = 0,
                Short = short.MaxValue, Byte = byte.MaxValue, SByte = sbyte.MaxValue, UShort = ushort.MaxValue, UInt = uint.MaxValue / 2,
                MaybeShort = null, MaybeByte = null, MaybeSByte = null, MaybeUShort = null, MaybeUInt = null,
                Parts = [new() { Short = 3, Byte = 3, SByte = 3, UShort = 3, UInt = 3 }]
            },
            new()
            {
                Id = 2, Other = 1, Group = 1,
                Short = -3, Byte = 3, SByte = -3, UShort = 3, UInt = 3,
                MaybeShort = 0, MaybeByte = 0, MaybeSByte = 0, MaybeUShort = 0, MaybeUInt = 0,
                Parts = [new() { Short = 8, Byte = 8, SByte = 8, UShort = 8, UInt = 8 }, new() { Short = 1, Byte = 1, SByte = 1, UShort = 1, UInt = 1 }]
            },
            new()
            {
                Id = 3, Other = 2, Group = 0,
                Short = 3, Byte = 3, SByte = 3, UShort = 3, UInt = 3,
                MaybeShort = 9, MaybeByte = 9, MaybeSByte = 9, MaybeUShort = 9, MaybeUInt = 9,
                Parts = []
            },
            new()
            {
                Id = 4, Other = 5, Group = 1,
                Short = 9, Byte = 9, SByte = 9, UShort = 9, UInt = 9,
                MaybeShort = 3, MaybeByte = 3, MaybeSByte = 3, MaybeUShort = 3, MaybeUInt = 3,
                Parts = [new() { Short = 5, Byte = 5, SByte = 5, UShort = 5, UInt = 5 }]
            }
        ];

    private static readonly Dictionary<string, Func<IQueryable<Row>, object?>> Queries = new()
    {
        ["Short_compare"] = q => q.Where(r => r.Short > 3).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_compare_computed"] = q => q.Where(r => r.Short + 1 > 4).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_compare_property"] = q => q.Where(r => r.Short > r.Other).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_divide"] = q => q.Where(r => r.Short / 2 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_sort_computed"] = q => q.OrderBy(r => r.Short % 3).ThenBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_group_computed"] = q => q.GroupBy(r => r.Short / 2).Select(g => new { g.Key, N = g.Count() }).OrderBy(g => g.Key).ToList(),
        ["Short_distinct_computed"] = q => q.Select(r => r.Short / 2).Distinct().OrderBy(v => v).ToList(),
        ["Short_Sum"] = q => q.Sum(r => (int)r.Short),
        ["Short_Average"] = q => q.Average(r => (int)r.Short),
        ["Short_Average_half"] = q => q.Average(r => (int)r.Short / 2),
        ["Short_Sum_nullable"] = q => q.Sum(r => (int?)r.MaybeShort),
        ["Short_Average_nullable"] = q => q.Average(r => (int?)r.MaybeShort),
        ["Short_Max"] = q => q.Max(r => r.Short),
        ["Short_Max_nullable"] = q => q.Max(r => r.MaybeShort),
        ["Short_Max_computed"] = q => q.Max(r => r.Short * 2),
        ["Short_Select_Sum"] = q => q.Select(r => (int)r.Short).Sum(),
        ["Short_Distinct_Sum"] = q => q.Select(r => (int)r.Short).Distinct().Sum(),
        ["Short_group_Sum"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Sum(r => (int)r.Short) }).OrderBy(g => g.Key).ToList(),
        ["Short_group_Average"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Average(r => (int)r.Short) }).OrderBy(g => g.Key).ToList(),
        ["Short_group_Max"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Max(r => r.Short) }).OrderBy(g => g.Key).ToList(),
        ["Short_group_having"] = q => q.GroupBy(r => r.Group).Where(g => g.Sum(r => (int)r.Short) > 10).Select(g => g.Key).OrderBy(k => k).ToList(),
        ["Short_group_list"] = q => q.GroupBy(r => 1).Select(g => g.OrderBy(r => r.Id).Select(r => (int)r.Short).ToList()).ToList().Single(),
        ["Short_compare_nullable"] = q => q.Where(r => r.MaybeShort / 2 < 2).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_coalesce"] = q => q.Where(r => (r.MaybeShort ?? 0) + 1 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_conditional"] = q => q.Sum(r => r.Group == 0 ? (int)r.Short : 0),
        ["Short_Math"] = q => q.Where(r => Math.Max((int)r.Short, 5) == 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_list_element"] = q => q.Where(r => r.Parts.Any(p => p.Short / 2 == 1)).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_list_Sum"] = q => q.Where(r => r.Parts.Sum(p => (int)p.Short) > 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Short_joined"] = q => q.Join(q, r => r.Id, o => o.Other, (r, o) => new { r, o }).Where(j => j.o.Short / 2 == 1).Select(j => j.o.Id).OrderBy(i => i).ToList(),
        ["Short_select"] = q => q.OrderBy(r => r.Id).Select(r => new { r.Id, V = r.Short / 2 + 1 }).ToList(),
        ["Byte_compare"] = q => q.Where(r => r.Byte > 3).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_compare_computed"] = q => q.Where(r => r.Byte + 1 > 4).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_compare_property"] = q => q.Where(r => r.Byte > r.Other).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_divide"] = q => q.Where(r => r.Byte / 2 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_sort_computed"] = q => q.OrderBy(r => r.Byte % 3).ThenBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_group_computed"] = q => q.GroupBy(r => r.Byte / 2).Select(g => new { g.Key, N = g.Count() }).OrderBy(g => g.Key).ToList(),
        ["Byte_distinct_computed"] = q => q.Select(r => r.Byte / 2).Distinct().OrderBy(v => v).ToList(),
        ["Byte_Sum"] = q => q.Sum(r => (int)r.Byte),
        ["Byte_Average"] = q => q.Average(r => (int)r.Byte),
        ["Byte_Average_half"] = q => q.Average(r => (int)r.Byte / 2),
        ["Byte_Sum_nullable"] = q => q.Sum(r => (int?)r.MaybeByte),
        ["Byte_Average_nullable"] = q => q.Average(r => (int?)r.MaybeByte),
        ["Byte_Max"] = q => q.Max(r => r.Byte),
        ["Byte_Max_nullable"] = q => q.Max(r => r.MaybeByte),
        ["Byte_Max_computed"] = q => q.Max(r => r.Byte * 2),
        ["Byte_Select_Sum"] = q => q.Select(r => (int)r.Byte).Sum(),
        ["Byte_Distinct_Sum"] = q => q.Select(r => (int)r.Byte).Distinct().Sum(),
        ["Byte_group_Sum"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Sum(r => (int)r.Byte) }).OrderBy(g => g.Key).ToList(),
        ["Byte_group_Average"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Average(r => (int)r.Byte) }).OrderBy(g => g.Key).ToList(),
        ["Byte_group_Max"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Max(r => r.Byte) }).OrderBy(g => g.Key).ToList(),
        ["Byte_group_having"] = q => q.GroupBy(r => r.Group).Where(g => g.Sum(r => (int)r.Byte) > 10).Select(g => g.Key).OrderBy(k => k).ToList(),
        ["Byte_group_list"] = q => q.GroupBy(r => 1).Select(g => g.OrderBy(r => r.Id).Select(r => (int)r.Byte).ToList()).ToList().Single(),
        ["Byte_compare_nullable"] = q => q.Where(r => r.MaybeByte / 2 < 2).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_coalesce"] = q => q.Where(r => (r.MaybeByte ?? 0) + 1 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_conditional"] = q => q.Sum(r => r.Group == 0 ? (int)r.Byte : 0),
        ["Byte_Math"] = q => q.Where(r => Math.Max((int)r.Byte, 5) == 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_list_element"] = q => q.Where(r => r.Parts.Any(p => p.Byte / 2 == 1)).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_list_Sum"] = q => q.Where(r => r.Parts.Sum(p => (int)p.Byte) > 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["Byte_joined"] = q => q.Join(q, r => r.Id, o => o.Other, (r, o) => new { r, o }).Where(j => j.o.Byte / 2 == 1).Select(j => j.o.Id).OrderBy(i => i).ToList(),
        ["Byte_select"] = q => q.OrderBy(r => r.Id).Select(r => new { r.Id, V = r.Byte / 2 + 1 }).ToList(),
        ["SByte_compare"] = q => q.Where(r => r.SByte > 3).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_compare_computed"] = q => q.Where(r => r.SByte + 1 > 4).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_compare_property"] = q => q.Where(r => r.SByte > r.Other).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_divide"] = q => q.Where(r => r.SByte / 2 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_sort_computed"] = q => q.OrderBy(r => r.SByte % 3).ThenBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_group_computed"] = q => q.GroupBy(r => r.SByte / 2).Select(g => new { g.Key, N = g.Count() }).OrderBy(g => g.Key).ToList(),
        ["SByte_distinct_computed"] = q => q.Select(r => r.SByte / 2).Distinct().OrderBy(v => v).ToList(),
        ["SByte_Sum"] = q => q.Sum(r => (int)r.SByte),
        ["SByte_Average"] = q => q.Average(r => (int)r.SByte),
        ["SByte_Average_half"] = q => q.Average(r => (int)r.SByte / 2),
        ["SByte_Sum_nullable"] = q => q.Sum(r => (int?)r.MaybeSByte),
        ["SByte_Average_nullable"] = q => q.Average(r => (int?)r.MaybeSByte),
        ["SByte_Max"] = q => q.Max(r => r.SByte),
        ["SByte_Max_nullable"] = q => q.Max(r => r.MaybeSByte),
        ["SByte_Max_computed"] = q => q.Max(r => r.SByte * 2),
        ["SByte_Select_Sum"] = q => q.Select(r => (int)r.SByte).Sum(),
        ["SByte_Distinct_Sum"] = q => q.Select(r => (int)r.SByte).Distinct().Sum(),
        ["SByte_group_Sum"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Sum(r => (int)r.SByte) }).OrderBy(g => g.Key).ToList(),
        ["SByte_group_Average"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Average(r => (int)r.SByte) }).OrderBy(g => g.Key).ToList(),
        ["SByte_group_Max"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Max(r => r.SByte) }).OrderBy(g => g.Key).ToList(),
        ["SByte_group_having"] = q => q.GroupBy(r => r.Group).Where(g => g.Sum(r => (int)r.SByte) > 10).Select(g => g.Key).OrderBy(k => k).ToList(),
        ["SByte_group_list"] = q => q.GroupBy(r => 1).Select(g => g.OrderBy(r => r.Id).Select(r => (int)r.SByte).ToList()).ToList().Single(),
        ["SByte_compare_nullable"] = q => q.Where(r => r.MaybeSByte / 2 < 2).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_coalesce"] = q => q.Where(r => (r.MaybeSByte ?? 0) + 1 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_conditional"] = q => q.Sum(r => r.Group == 0 ? (int)r.SByte : 0),
        ["SByte_Math"] = q => q.Where(r => Math.Max((int)r.SByte, 5) == 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_list_element"] = q => q.Where(r => r.Parts.Any(p => p.SByte / 2 == 1)).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_list_Sum"] = q => q.Where(r => r.Parts.Sum(p => (int)p.SByte) > 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["SByte_joined"] = q => q.Join(q, r => r.Id, o => o.Other, (r, o) => new { r, o }).Where(j => j.o.SByte / 2 == 1).Select(j => j.o.Id).OrderBy(i => i).ToList(),
        ["SByte_select"] = q => q.OrderBy(r => r.Id).Select(r => new { r.Id, V = r.SByte / 2 + 1 }).ToList(),
        ["UShort_compare"] = q => q.Where(r => r.UShort > 3).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_compare_computed"] = q => q.Where(r => r.UShort + 1 > 4).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_compare_property"] = q => q.Where(r => r.UShort > r.Other).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_divide"] = q => q.Where(r => r.UShort / 2 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_sort_computed"] = q => q.OrderBy(r => r.UShort % 3).ThenBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_group_computed"] = q => q.GroupBy(r => r.UShort / 2).Select(g => new { g.Key, N = g.Count() }).OrderBy(g => g.Key).ToList(),
        ["UShort_distinct_computed"] = q => q.Select(r => r.UShort / 2).Distinct().OrderBy(v => v).ToList(),
        ["UShort_Sum"] = q => q.Sum(r => (int)r.UShort),
        ["UShort_Average"] = q => q.Average(r => (int)r.UShort),
        ["UShort_Average_half"] = q => q.Average(r => (int)r.UShort / 2),
        ["UShort_Sum_nullable"] = q => q.Sum(r => (int?)r.MaybeUShort),
        ["UShort_Average_nullable"] = q => q.Average(r => (int?)r.MaybeUShort),
        ["UShort_Max"] = q => q.Max(r => r.UShort),
        ["UShort_Max_nullable"] = q => q.Max(r => r.MaybeUShort),
        ["UShort_Max_computed"] = q => q.Max(r => r.UShort * 2),
        ["UShort_Select_Sum"] = q => q.Select(r => (int)r.UShort).Sum(),
        ["UShort_Distinct_Sum"] = q => q.Select(r => (int)r.UShort).Distinct().Sum(),
        ["UShort_group_Sum"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Sum(r => (int)r.UShort) }).OrderBy(g => g.Key).ToList(),
        ["UShort_group_Average"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Average(r => (int)r.UShort) }).OrderBy(g => g.Key).ToList(),
        ["UShort_group_Max"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Max(r => r.UShort) }).OrderBy(g => g.Key).ToList(),
        ["UShort_group_having"] = q => q.GroupBy(r => r.Group).Where(g => g.Sum(r => (int)r.UShort) > 10).Select(g => g.Key).OrderBy(k => k).ToList(),
        ["UShort_group_list"] = q => q.GroupBy(r => 1).Select(g => g.OrderBy(r => r.Id).Select(r => (int)r.UShort).ToList()).ToList().Single(),
        ["UShort_compare_nullable"] = q => q.Where(r => r.MaybeUShort / 2 < 2).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_coalesce"] = q => q.Where(r => (r.MaybeUShort ?? 0) + 1 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_conditional"] = q => q.Sum(r => r.Group == 0 ? (int)r.UShort : 0),
        ["UShort_Math"] = q => q.Where(r => Math.Max((int)r.UShort, 5) == 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_list_element"] = q => q.Where(r => r.Parts.Any(p => p.UShort / 2 == 1)).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_list_Sum"] = q => q.Where(r => r.Parts.Sum(p => (int)p.UShort) > 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UShort_joined"] = q => q.Join(q, r => r.Id, o => o.Other, (r, o) => new { r, o }).Where(j => j.o.UShort / 2 == 1).Select(j => j.o.Id).OrderBy(i => i).ToList(),
        ["UShort_select"] = q => q.OrderBy(r => r.Id).Select(r => new { r.Id, V = r.UShort / 2 + 1 }).ToList(),
        ["UInt_compare"] = q => q.Where(r => r.UInt > 3).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_compare_computed"] = q => q.Where(r => r.UInt + 1 > 4).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_compare_property"] = q => q.Where(r => r.UInt > r.Other).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_divide"] = q => q.Where(r => r.UInt / 2 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_sort_computed"] = q => q.OrderBy(r => r.UInt % 3).ThenBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_group_computed"] = q => q.GroupBy(r => r.UInt / 2).Select(g => new { g.Key, N = g.Count() }).OrderBy(g => g.Key).ToList(),
        ["UInt_distinct_computed"] = q => q.Select(r => r.UInt / 2).Distinct().OrderBy(v => v).ToList(),
        ["UInt_Sum"] = q => q.Sum(r => (long)r.UInt),
        ["UInt_Average"] = q => q.Average(r => (long)r.UInt),
        ["UInt_Average_half"] = q => q.Average(r => (long)r.UInt / 2),
        ["UInt_Sum_nullable"] = q => q.Sum(r => (long?)r.MaybeUInt),
        ["UInt_Average_nullable"] = q => q.Average(r => (long?)r.MaybeUInt),
        ["UInt_Max"] = q => q.Max(r => r.UInt),
        ["UInt_Max_nullable"] = q => q.Max(r => r.MaybeUInt),
        ["UInt_Max_computed"] = q => q.Max(r => r.UInt * 2),
        ["UInt_Select_Sum"] = q => q.Select(r => (long)r.UInt).Sum(),
        ["UInt_Distinct_Sum"] = q => q.Select(r => (long)r.UInt).Distinct().Sum(),
        ["UInt_group_Sum"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Sum(r => (long)r.UInt) }).OrderBy(g => g.Key).ToList(),
        ["UInt_group_Average"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Average(r => (long)r.UInt) }).OrderBy(g => g.Key).ToList(),
        ["UInt_group_Max"] = q => q.GroupBy(r => r.Group).Select(g => new { g.Key, V = g.Max(r => r.UInt) }).OrderBy(g => g.Key).ToList(),
        ["UInt_group_having"] = q => q.GroupBy(r => r.Group).Where(g => g.Sum(r => (long)r.UInt) > 10).Select(g => g.Key).OrderBy(k => k).ToList(),
        ["UInt_group_list"] = q => q.GroupBy(r => 1).Select(g => g.OrderBy(r => r.Id).Select(r => (long)r.UInt).ToList()).ToList().Single(),
        ["UInt_compare_nullable"] = q => q.Where(r => r.MaybeUInt / 2 < 2).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_coalesce"] = q => q.Where(r => (r.MaybeUInt ?? 0) + 1 == 1).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_conditional"] = q => q.Sum(r => r.Group == 0 ? (long)r.UInt : 0),
        ["UInt_Math"] = q => q.Where(r => Math.Max((long)r.UInt, 5) == 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_list_element"] = q => q.Where(r => r.Parts.Any(p => p.UInt / 2 == 1)).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_list_Sum"] = q => q.Where(r => r.Parts.Sum(p => (long)p.UInt) > 5).OrderBy(r => r.Id).Select(r => r.Id).ToList(),
        ["UInt_joined"] = q => q.Join(q, r => r.Id, o => o.Other, (r, o) => new { r, o }).Where(j => j.o.UInt / 2 == 1).Select(j => j.o.Id).OrderBy(i => i).ToList(),
        ["UInt_select"] = q => q.OrderBy(r => r.Id).Select(r => new { r.Id, V = r.UInt / 2 + 1 }).ToList()
    };

    public static TheoryData<string, Storage> Cases()
    {
        var cases = new TheoryData<string, Storage>();
        foreach (var query in Queries.Keys)
        {
            cases.Add(query, Storage.Representation);
            cases.Add(query, Storage.Converter);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_server_computes_as_NET_does(string query, Storage storage)
    {
        using var db = CreateContext(Seed(storage), storage);

        Assert.Equal(Queries[query](Rows().AsQueryable()), Queries[query](db.Entities.AsNoTracking()));
    }

    // #482
    [Theory]
    [InlineData(Storage.Representation)]
    [InlineData(Storage.Converter)]
    public void Other_types_are_refused(Storage storage)
    {
        using var db = CreateContext(Seed(storage), storage);
        var rows = db.Entities;

        Assert.Throws<NativeTranslationNotSupportedException>(() => rows.Where(r => r.ULong + 1 > 3).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => rows.Where(r => r.Float + 1 > 3).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => rows.Where(r => (int)r.Level + 1 > 1).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => rows.OrderBy(r => (int)r.Level % 2).ToList());
    }

    private TestCollection<Row> Seed(Storage storage)
    {
        var collection = database.NewCollection<Row>(Guid.NewGuid().ToString("N")[..12]);
        using var db = CreateContext(collection, storage);
        db.AddRange(Rows());
        db.SaveChanges();

        var stored = collection.First();
        Assert.Equal(storage == Storage.Representation ? BsonType.Double : BsonType.Int64, stored["Short"].BsonType);
        return collection;
    }

    private static SingleEntityDbContext<Row> CreateContext(TestCollection<Row> collection, Storage storage)
        => SingleEntityDbContext.Create(
            collection,
            mb =>
            {
                var row = mb.Entity<Row>();
                row.Property(r => r.Id).ValueGeneratedNever();
                var parts = row.OwnsMany(r => r.Parts);
                if (storage == Storage.Representation)
                {
                    row.Property(r => r.Short).HasBsonRepresentation(BsonType.Double);
                    row.Property(r => r.MaybeShort).HasBsonRepresentation(BsonType.Double);
                    parts.Property(p => p.Short).HasBsonRepresentation(BsonType.Int64);
                    row.Property(r => r.Byte).HasBsonRepresentation(BsonType.Double);
                    row.Property(r => r.MaybeByte).HasBsonRepresentation(BsonType.Double);
                    parts.Property(p => p.Byte).HasBsonRepresentation(BsonType.Int64);
                    row.Property(r => r.SByte).HasBsonRepresentation(BsonType.Double);
                    row.Property(r => r.MaybeSByte).HasBsonRepresentation(BsonType.Double);
                    parts.Property(p => p.SByte).HasBsonRepresentation(BsonType.Int64);
                    row.Property(r => r.UShort).HasBsonRepresentation(BsonType.Double);
                    row.Property(r => r.MaybeUShort).HasBsonRepresentation(BsonType.Double);
                    parts.Property(p => p.UShort).HasBsonRepresentation(BsonType.Int64);
                    row.Property(r => r.UInt).HasBsonRepresentation(BsonType.Double);
                    row.Property(r => r.MaybeUInt).HasBsonRepresentation(BsonType.Double);
                    parts.Property(p => p.UInt).HasBsonRepresentation(BsonType.Int64);
                    row.Property(r => r.ULong).HasBsonRepresentation(BsonType.Decimal128);
                    row.Property(r => r.Float).HasBsonRepresentation(BsonType.Double);
                    row.Property(r => r.Level).HasBsonRepresentation(BsonType.Int64);
                }
                else
                {
                    row.Property(r => r.Short).HasConversion<long>();
                    row.Property(r => r.MaybeShort).HasConversion<long?>();
                    parts.Property(p => p.Short).HasConversion<double>();
                    row.Property(r => r.Byte).HasConversion<long>();
                    row.Property(r => r.MaybeByte).HasConversion<long?>();
                    parts.Property(p => p.Byte).HasConversion<double>();
                    row.Property(r => r.SByte).HasConversion<long>();
                    row.Property(r => r.MaybeSByte).HasConversion<long?>();
                    parts.Property(p => p.SByte).HasConversion<double>();
                    row.Property(r => r.UShort).HasConversion<long>();
                    row.Property(r => r.MaybeUShort).HasConversion<long?>();
                    parts.Property(p => p.UShort).HasConversion<double>();
                    row.Property(r => r.UInt).HasConversion<long>();
                    row.Property(r => r.MaybeUInt).HasConversion<long?>();
                    parts.Property(p => p.UInt).HasConversion<double>();
                    row.Property(r => r.ULong).HasConversion<decimal>();
                    row.Property(r => r.Float).HasConversion<double>();
                    row.Property(r => r.Level).HasConversion<long>();
                }
            },
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });
}
