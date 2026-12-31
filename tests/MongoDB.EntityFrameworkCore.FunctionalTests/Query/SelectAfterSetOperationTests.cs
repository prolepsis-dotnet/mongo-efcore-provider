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
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// #558: a final <c>Select</c> after a set operation over projections, <c>A.Select(..).Union(B.Select(..)).Select(x =&gt; x.Date)</c>. The server returns
/// the combined rows, and the client evaluates the selector over each of them. Every query is compared with the same query over a list.
/// </summary>
public class SelectAfterSetOperationTests(SelectAfterSetOperationTests.Fixture fixture) : IClassFixture<SelectAfterSetOperationTests.Fixture>
{
    public record Pair(string Name, int Value);

    public class Address
    {
        public string City { get; set; } = "";
        public DateTime Since { get; set; }
    }

    public class Row
    {
        public int Id { get; set; }
        public DateTime Date { get; set; }
        public DateTime Other { get; set; }
        public DateTime Local { get; set; }
        public string Name { get; set; } = "";
        public string Text { get; set; } = "";
        public int Number { get; set; }
        public int Second { get; set; }
        public int? Maybe { get; set; }
        public Address Address { get; set; } = new();
        public Address? MaybeAddress { get; set; }
    }

    private static readonly DateTime Day = new(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly int Captured = 7;

    private static IQueryable<DateTime> Dates(IQueryable<Row> q)
        => q.Select(o => o.Date).Union(q.Select(o => o.Other));

    private static IQueryable<string> Texts(IQueryable<Row> q)
        => q.Select(o => o.Name).Concat(q.Select(o => o.Text));

    private static IQueryable<int> Numbers(IQueryable<Row> q)
        => q.Select(o => o.Number).Concat(q.Select(o => o.Second));

    private static readonly Dictionary<string, Func<IQueryable<Row>, object?>> Translated = new()
    {
        // A bare value
        ["Date"] = q => Dates(q).Select(x => x.Date).ToList(),
        ["Date_part_computed"] = q => Dates(q).Select(x => x.Year + 1).ToList(),
        ["Date_member"] = q => Dates(q).Select(x => new { V = x.Date }).ToList(),
        ["Date_parts"] = q => Dates(q).Select(x => new { x.Year, x.Month, x }).ToList(),
        ["Date_added"] = q => Dates(q).Select(x => x.AddDays(1)).ToList(),
        ["Date_compared"] = q => Dates(q).Select(x => x > Day).ToList(),
        ["Local_date"] = q => q.Select(o => o.Local).Concat(q.Select(o => o.Local)).Select(x => new { x.Date, x.Hour, x.Kind }).ToList(),
        ["Computed_date"] = q => q.Select(o => o.Date.Date).Union(q.Select(o => o.Other)).Select(x => x.Year).ToList(),
        ["Text_length"] = q => Texts(q).Select(x => x.Length).ToList(),
        ["Text_upper"] = q => Texts(q).Select(x => x.ToUpper() + "!").ToList(),
        ["Number_added"] = q => Numbers(q).Select(x => x + 1).ToList(),
        ["Number_divided"] = q => Numbers(q).Select(x => x / 2).ToList(),
        ["Number_cast"] = q => Numbers(q).Select(x => (double)x / 2).ToList(),
        ["Number_conditional"] = q => Numbers(q).Select(x => x > 2 ? "big" : "small").ToList(),
        ["Number_members"] = q => Numbers(q).Select(x => new { x, Half = x / 2, One = 1, Captured }).ToList(),
        ["Constant"] = q => Numbers(q).Select(x => 5).ToList(),
        ["Nullable_coalesced"] = q => q.Select(o => o.Maybe).Concat(q.Select(o => (int?)o.Number)).Select(x => x ?? -1).ToList(),
        ["Nullable_has_value"] = q => q.Select(o => o.Maybe).Union(q.Select(o => (int?)o.Number)).Select(x => x.HasValue).ToList(),
        ["Owned_date"] = q => q.Select(o => o.Address.Since).Concat(q.Select(o => o.Date)).Select(x => x.Date).ToList(),

        // A row
        ["Row_member"] = q => Rows(q).Select(x => x.Number).ToList(),
        ["Row_members"] = q => Rows(q).Select(x => new { x.Name, x.Number }).ToList(),
        ["Row_renamed"] = q => Rows(q).Select(x => new { Renamed = x.Number }).ToList(),
        ["Row_date_part"] = q => Rows(q).Select(x => new { x.Date.Year, x.Name }).ToList(),
        ["Row_computed"] = q => Rows(q).Select(x => new { x.Name, P = x.Number + x.Name.Length }).ToList(),
        ["Row_whole"] = q => Rows(q).Select(x => new { Row = x, P = x.Number + 1 }).ToList(),
        ["Row_nested"] = q => Rows(q).Select(x => new { I = new { x.Number }, x.Name }).ToList(),
        ["Row_record"] = q => Rows(q).Select(x => new Pair(x.Name, x.Number * 2)).ToList(),
        ["Row_client_method"] = q => Rows(q).Select(x => Describe(x.Name, x.Number)).ToList(),
        ["Row_twice"] = q => Rows(q).Select(x => new { x.Name, P = x.Number + 1 }).Select(x => new { x.Name.Length, Q = x.P * 2 }).ToList(),
        ["Of_records"] = q => q.Select(o => new Pair(o.Name, o.Number)).Union(q.Select(o => new Pair(o.Text, o.Second)))
            .Select(x => new { x.Name, P = x.Value + 1 }).ToList(),
        ["Of_nested_objects"] = q => q.Select(o => new { o.Name, I = new { o.Number, o.Date } })
            .Concat(q.Select(o => new { Name = o.Text, I = new { Number = o.Second, Date = o.Other } }))
            .Select(x => new { P = x.I.Number + 1, x.I.Date.Year }).ToList(),
        ["Of_groups"] = q => q.GroupBy(o => o.Name).Select(g => new { g.Key, N = g.Count() })
            .Concat(q.GroupBy(o => o.Text).Select(g => new { g.Key, N = g.Sum(o => o.Number) })).Select(x => new { x.Key, Half = x.N / 2 }).ToList(),
        ["Of_distinct"] = q => q.Select(o => o.Number).Distinct().Union(q.Select(o => o.Second)).Select(x => x + 1).ToList(),
        ["Intersect"] = q => q.Select(o => new { o.Name, o.Number }).Intersect(q.Where(o => o.Number > 2).Select(o => new { o.Name, o.Number }))
            .Select(x => new { x.Name, P = x.Number + 1 }).ToList(),
        ["Except"] = q => q.Select(o => o.Number).Except(q.Select(o => o.Second)).Select(x => x + 1).ToList(),
        ["Three_operands"] = q => Numbers(q).Union(q.Select(o => o.Number * 2)).Select(x => x + 1).ToList(),

        // Operators around the Select
        ["After_a_filter"] = q => Rows(q).Where(x => x.Number > 1).Select(x => new { x.Date.Year, x.Number }).ToList(),
        ["After_paging"] = q => Rows(q).OrderBy(x => x.Number).ThenBy(x => x.Date).Take(3).Select(x => new { x.Name, P = x.Number + 1 }).ToList(),
        ["After_distinct"] = q => Rows(q).Distinct().Select(x => new { x.Name, P = x.Number + 1 }).ToList(),
        ["Before_paging"] = q => Rows(q).OrderBy(x => x.Number).ThenBy(x => x.Date).Select(x => new { P = x.Number + 1 }).Skip(1).Take(2).ToList(),
        ["Before_first"] = q => Rows(q).OrderBy(x => x.Number).Select(x => new { P = x.Number + 1 }).First(),
        ["Before_last"] = q => Rows(q).OrderBy(x => x.Number).Select(x => x.Number + 1).Last(),
        ["Before_single"] = q => Rows(q).Where(x => x.Number == -5).Select(x => new { P = x.Number + 1 }).Single(),
        ["Before_first_or_default"] = q => Numbers(q).Where(x => x > 1000).Select(x => x + 1).FirstOrDefault(),
        ["Before_count"] = q => Rows(q).Select(x => new { P = x.Number + 1 }).Count(),
        ["Before_a_filter"] = q => Rows(q).Select(x => new { x.Name, P = x.Number + 1 }).Where(x => x.P > 3).ToList(),
        ["Before_a_sort"] = q => Rows(q).Select(x => new { x.Name, P = x.Number + 1 }).OrderBy(x => x.P).ToList(),

        // What to write instead of the queries in Refused
        ["Instead_of_Max"] = q => Dates(q).Max(x => x.Date),
        ["Instead_of_Min"] = q => Dates(q).Min(x => x.Date),
        ["Instead_of_Sum"] = q => Texts(q).Sum(x => x.Length),
        ["Instead_of_Average"] = q => (double)Texts(q).Sum(x => x.Length) / Texts(q).Count(),
        ["Instead_of_Contains"] = q => Dates(q).Any(x => x.Date == Day),
        ["Instead_of_Distinct"] = q => q.Select(o => o.Date.Date).Union(q.Select(o => o.Other.Date)).ToList(),
        ["Instead_of_Union"] = q => q.Select(o => o.Date.Date).Union(q.Select(o => o.Other.Date)).Union(q.Select(o => o.Date)).ToList(),
        ["Instead_of_Concat"] = q => q.Select(o => o.Name.Length).Concat(q.Select(o => o.Text.Length)).Concat(q.Select(o => o.Number)).ToList(),
    };

    // An operator that reads the values that the client computes.
    private static readonly Dictionary<string, Func<IQueryable<Row>, object?>> Refused = new()
    {
        ["Max"] = q => Dates(q).Select(x => x.Date).Max(),
        ["Min"] = q => Dates(q).Select(x => x.Date).Min(),
        ["Sum"] = q => Texts(q).Select(x => x.Length).Sum(),
        ["Average"] = q => Texts(q).Select(x => x.Length).Average(),
        ["Contains"] = q => Dates(q).Select(x => x.Date).Contains(Day),
        ["Distinct"] = q => Dates(q).Select(x => x.Date).Distinct().ToList(),
        ["Union"] = q => Dates(q).Select(x => x.Date).Union(q.Select(o => o.Date)).ToList(),
        ["Concat"] = q => Texts(q).Select(x => x.Length).Concat(q.Select(o => o.Number)).ToList(),
    };

    // An anonymous type can't be the type of a member, so the rows go through a method.
    private static IQueryable<Combined> Rows(IQueryable<Row> q)
        => q.Select(o => new Combined { Date = o.Date, Name = o.Name, Number = o.Number })
            .Concat(q.Select(o => new Combined { Date = o.Other, Name = o.Text, Number = o.Second }));

    public record Combined
    {
        public DateTime Date { get; set; }
        public string Name { get; set; } = "";
        public int Number { get; set; }
    }

    private static string Describe(string name, int number)
        => name + ":" + number;

    public static TheoryData<string> TranslatedNames => [.. Translated.Keys];

    public static TheoryData<string> RefusedNames => [.. Refused.Keys];

    [Theory]
    [MemberData(nameof(TranslatedNames))]
    public void Answers_as_over_a_list(string name)
    {
        using var db = fixture.CreateContext();

        Assert.Equal(Text(Translated[name](Fixture.Rows().AsQueryable())), Text(Translated[name](db.Entities.AsNoTracking())));
    }

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void An_operator_that_reads_the_computed_values_is_refused(string name)
    {
        using var db = fixture.CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(() => Refused[name](db.Entities));
    }

    // In memory this would throw: a missing object reads as null, as it does without a set operation.
    [Fact]
    public void A_value_of_a_missing_object_is_null()
    {
        using var db = fixture.CreateContext();

        var lengths = db.Entities.Select(o => o.MaybeAddress!.City).Concat(db.Entities.Select(o => o.Name)).Select(x => x == null ? -1 : x.Length).ToList();

        Assert.Equal([-1, -1, 2, 2, 3, 4], lengths.Order());
    }

    [Fact]
    public void Only_the_combined_rows_are_computed_by_the_server()
    {
        var logs = new List<string>();
        using var db = fixture.CreateContext(logs);

        db.Entities.Select(o => o.Date).Concat(db.Entities.Select(o => o.Other)).Select(x => x.Year).ToList();

        var command = Assert.Single(logs, l => l.Contains(".aggregate("));
        Assert.Contains("$unionWith", command);
        Assert.DoesNotContain("$year", command);
    }

    // The set operations have no order, and nor have the queries that don't sort.
    private static string Text(object? result)
        => result is IEnumerable rows and not string
            ? string.Join("\n", rows.Cast<object?>().Select(r => r?.ToString() ?? "null").Order(StringComparer.Ordinal))
            : result?.ToString() ?? "null";

    public class Fixture : TemporaryDatabaseFixture
    {
        private TestCollection<Row>? _collection;

        public static List<Row> Rows()
            =>
            [
                new()
                {
                    Id = 1, Name = "ab", Text = "xyz", Number = 3, Second = 1, Maybe = null,
                    Date = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), Other = new(2021, 5, 6, 0, 0, 0, DateTimeKind.Utc),
                    Local = new(2020, 1, 2, 3, 0, 0, DateTimeKind.Local), Address = new() { City = "C", Since = new(2018, 3, 4, 5, 0, 0, DateTimeKind.Utc) },
                    MaybeAddress = new() { City = "City" }
                },
                new()
                {
                    Id = 2, Name = "abc", Text = "ab", Number = 2, Second = 3, Maybe = 4,
                    Date = new(2020, 1, 2, 9, 0, 0, DateTimeKind.Utc), Other = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                    Local = new(2020, 7, 2, 23, 0, 0, DateTimeKind.Local), Address = new() { City = "D", Since = new(2019, 3, 4, 5, 0, 0, DateTimeKind.Utc) }
                },
                new()
                {
                    Id = 3, Name = "ab", Text = "q", Number = -5, Second = 2, Maybe = 1,
                    Date = new(2019, 12, 31, 23, 0, 0, DateTimeKind.Utc), Other = new(2020, 1, 2, 9, 0, 0, DateTimeKind.Utc),
                    Local = new(2019, 12, 31, 0, 0, 0, DateTimeKind.Local), Address = new() { City = "E", Since = new(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc) }
                }
            ];

        internal SingleEntityDbContext<Row> CreateContext(List<string>? logs = null)
        {
            lock (this)
            {
                if (_collection == null)
                {
                    var collection = NewCollection<Row>("rows");
                    using var db = Create(collection, null);
                    db.AddRange(Rows());
                    db.SaveChanges();
                    _collection = collection;
                }
            }

            return Create(_collection, logs);
        }

        private static SingleEntityDbContext<Row> Create(TestCollection<Row> collection, List<string>? logs)
            => SingleEntityDbContext.Create(
                collection,
                mb =>
                {
                    var row = mb.Entity<Row>();
                    row.Property(r => r.Id).ValueGeneratedNever();
                    row.Property(r => r.Local).HasDateTimeKind(DateTimeKind.Local);
                    row.OwnsOne(r => r.Address);
                    row.OwnsOne(r => r.MaybeAddress);
                },
                optionsBuilderAction: b =>
                {
                    b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                    if (logs != null)
                        b.LogTo(logs.Add).EnableSensitiveDataLogging();
                    new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
                });
    }
}
