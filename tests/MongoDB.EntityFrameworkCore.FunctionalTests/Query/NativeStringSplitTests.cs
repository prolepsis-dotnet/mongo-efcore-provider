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
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>x.Text.Split(' ')</c> as <c>$split</c>, wherever the server needs the parts. A part that isn't there is null, where .NET throws, and so is the
/// number of parts of a missing text. A final <c>Select</c> is evaluated on the client, as .NET does it.
/// </summary>
public class NativeStringSplitTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Row
    {
        public int Id { get; set; }
        public string Text { get; set; } = "";
        public string? Maybe { get; set; }
        public string Word { get; set; } = "";
        public string Prefixed { get; set; } = "";
        public int Position { get; set; }
        public List<Part> Parts { get; set; } = [];
    }

    public class Part
    {
        public string Text { get; set; } = "";
    }

    private static readonly string[] Texts = ["North East 1", "North", "", " South  West ", "a$b.c 100%", "Ünï 😀 x", "$Text x"];

    private static List<Row> Rows()
        => Texts.Select((text, i) => new Row
        {
            Id = i + 1,
            Text = text,
            Maybe = i % 3 == 1 ? null : text,
            Word = i % 2 == 0 ? "North" : "x",
            Prefixed = text,
            Position = i % 2,
            Parts = Texts.Take(i).Select(t => new Part { Text = t }).ToList()
        }).ToList();

    [Fact]
    public void A_part_is_read_in_a_filter()
    {
        var collection = Seed();
        var space = ' ';
        var text = "  ";
        var name = "North";
        var position = 0;

        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None)[0] == "North");
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None)[0] != "North");
        AssertSameRows(collection, r => r.Text.Split(space, StringSplitOptions.None)[position] == name);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).First() == r.Word);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).Last() == "x");
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None)[0] == "");
        AssertSameRows(collection, r => r.Text.Split("  ", StringSplitOptions.None)[0] == " South");
        AssertSameRows(collection, r => r.Text.Split(text, StringSplitOptions.None)[0] == " South");
        AssertSameRows(collection, r => r.Text.Split('$', StringSplitOptions.None)[0] == "a");
        AssertSameRows(collection, r => r.Text.Split('.', StringSplitOptions.None).Last() == "c 100%");
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None)[0].StartsWith("N"));
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None)[0].Length > 3);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None)[0] + "!" == "North!");
        AssertSameRows(collection, r => (r.Text + " z").Split(' ', StringSplitOptions.None)[1] == "z");
        AssertSameRows(collection, r => string.Compare(r.Text.Split(' ', StringSplitOptions.None)[0], "North") == 0);
        AssertSameRows(collection, r => new[] { "North", "$Text" }.Contains(r.Text.Split(' ', StringSplitOptions.None)[0]));
    }

    [Fact]
    public void An_array_of_one_separator_is_that_separator()
    {
        var collection = Seed();
        var space = ' ';
        char[] spaces = [' '];
        string[] texts = ["  "];

        AssertSameRows(collection, r => r.Text.Split(new[] { ' ' })[0] == "North");
        AssertSameRows(collection, r => r.Text.Split(new[] { ' ' }, StringSplitOptions.None)[0] == "North");
        AssertSameRows(collection, r => r.Text.Split(new[] { "  " }, StringSplitOptions.None)[0] == " South");
        AssertSameRows(collection, r => r.Text.Split(spaces)[0] == "North");
        AssertSameRows(collection, r => r.Text.Split(spaces, StringSplitOptions.None)[0] != "North");
        AssertSameRows(collection, r => r.Text.Split(texts, StringSplitOptions.None)[0] == " South");
        AssertSameRows(collection, r => r.Text.Split(new[] { space })[0] == "North");
        AssertSameRows(collection, r => r.Text.Split(new[] { '$' }).Last() == "Text x");
        AssertSameRows(collection, r => r.Text.Split(new[] { ' ' }).Length == 3);
        AssertSameRows(collection, r => r.Text.Split(spaces).Contains("x"));
        AssertSameRows(collection, r => r.Parts.Any(p => p.Text.Split(spaces)[0] == ""));

        AssertSame(collection, q => q.OrderBy(r => r.Text.Split(spaces).Length).ThenBy(r => r.Id).Select(r => r.Id).ToList());
        AssertSame(
            collection, q => q.GroupBy(r => r.Text.Split(new[] { ' ' })[0]).Select(g => new { g.Key, Count = g.Count() }).AsEnumerable()
                .OrderBy(g => g.Key, StringComparer.Ordinal).ToList());
        AssertSame(
            collection, q => q.Select(r => r.Text.Split(new[] { ' ' })[0]).Distinct().AsEnumerable().OrderBy(p => p, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void Empty_parts_are_left_out()
    {
        var collection = Seed();
        var space = ' ';
        var text = " ";
        char[] spaces = [' '];

        // " South  West " has empty parts at both ends and in the middle.
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 2);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 0);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count() < 2);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("West"));
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(""));
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any());
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(p => p.Length > 1));
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == "South");
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == null);
        AssertSameRows(collection, r => r.Text.Split(space, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() == "West");
        AssertSameRows(collection, r => r.Text.Split(text, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() == "West");
        AssertSameRows(collection, r => r.Text.Split("  ", StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == " South");
        AssertSameRows(collection, r => r.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == "South");
        AssertSameRows(collection, r => r.Text.Split(spaces, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == "South");
        AssertSameRows(collection, r => r.Text.Split(new[] { "$" }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == "Text x");
        AssertSameRows(collection, r => r.Parts.Any(p => p.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 2));

        AssertSame(
            collection, q => q.OrderBy(r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length).ThenBy(r => r.Id).Select(r => r.Id).ToList());
        AssertSame(
            collection, q => q.Where(r => r.Id != 3).GroupBy(r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0])
                .Select(g => new { g.Key, Count = g.Count() }).AsEnumerable().OrderBy(g => g.Key, StringComparer.Ordinal).ToList());
        AssertSame(
            collection, q => q.Where(r => r.Id != 3).Select(r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]).Distinct().AsEnumerable()
                .OrderBy(p => p, StringComparer.Ordinal).ToList());
        AssertSame(collection, q => q.OrderBy(r => r.Id).Select(r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList());
    }

    // .NET throws for a part that isn't there, and for a missing text.
    [Fact]
    public void A_text_of_separators_only_has_no_parts_when_empty_ones_are_left_out()
    {
        var collection = Seed();

        Assert.Equal([3], Ids(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0] == null));
        Assert.Equal([3], Ids(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Last() == null));
        Assert.Equal([3, 4, 5, 6, 7], Ids(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0] != "North"));
        Assert.Equal([2, 5], Ids(collection, r => r.Text.Split('N', StringSplitOptions.RemoveEmptyEntries)[0] == (r.Id == 2 ? "orth" : "a$b.c 100%")));
        Assert.Equal([2, 3, 5], Ids(collection, r => r.Maybe!.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0] == null));
        Assert.Equal([3], Ids(collection, r => r.Maybe!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 0));
    }

    // The same query is compiled once: the array is read each time that it runs.
    [Fact]
    public void A_captured_array_is_read_when_the_query_runs()
    {
        using var db = Create(Seed());

        Assert.Equal([1, 2], Find([' ']));
        Assert.Equal([2], Find(['E']));
        Assert.Throws<InvalidOperationException>(() => Find([' ', 'E']));
        Assert.Throws<InvalidOperationException>(() => Find([]));
        Assert.Throws<InvalidOperationException>(() => Find(null));
        Assert.Equal([1, 2], Find([' ']));

        Assert.Equal([1, 2], FindByText([" "]));
        Assert.Throws<InvalidOperationException>(() => FindByText([" ", "E"]));
        Assert.Throws<InvalidOperationException>(() => FindByText([]));
        Assert.Throws<InvalidOperationException>(() => FindByText(null));
        Assert.Throws<InvalidOperationException>(() => FindByText([""]));
        Assert.Throws<InvalidOperationException>(() => FindByText([null!]));

        List<int> Find(char[]? separators)
            => db.Entities.Where(r => r.Text.Split(separators)[0] == "North").OrderBy(r => r.Id).Select(r => r.Id).ToList();

        List<int> FindByText(string[]? separators)
            => db.Entities.Where(r => r.Text.Split(separators, StringSplitOptions.None)[0] == "North").OrderBy(r => r.Id).Select(r => r.Id).ToList();
    }

    [Fact]
    public void A_compiled_query_splits_at_its_argument()
    {
        using var db = Create(Seed());
        var bySeparator = EF.CompileQuery(
            (SingleEntityDbContext<Row> c, char separator) => c.Entities.Count(r => r.Text.Split(new[] { separator })[0] == "North"));
        var byArray = EF.CompileQuery(
            (SingleEntityDbContext<Row> c, char[] separators) => c.Entities.Count(r => r.Text.Split(separators)[0] == "North"));

        Assert.Equal(2, bySeparator(db, ' '));
        Assert.Equal(1, bySeparator(db, 'E'));
        Assert.Equal(2, byArray(db, [' ']));
        Assert.Throws<InvalidOperationException>(() => byArray(db, [' ', 'E']));
    }

    [Fact]
    public void The_parts_are_counted_and_searched()
    {
        var collection = Seed();
        var part = "x";

        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).Length == 3);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).Length < 3);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).Count() > r.Position + 1);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).Count(p => p.Length > 2) == 2);
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).Contains("x"));
        AssertSameRows(collection, r => !r.Text.Split(' ', StringSplitOptions.None).Contains(part));
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).Contains(r.Word));
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).Any(p => p == ""));
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).All(p => p != ""));
        AssertSameRows(collection, r => r.Text.Split(' ', StringSplitOptions.None).Skip(1).Any());
    }

    [Fact]
    public void A_part_that_is_not_there_is_null()
    {
        var collection = Seed();

        Assert.Equal([1], Ids(collection, r => r.Text.Split(' ', StringSplitOptions.None)[1] == "East"));
        Assert.Equal([2, 3], Ids(collection, r => r.Text.Split(' ', StringSplitOptions.None)[1] == null));
        Assert.Equal([2, 3, 4, 5, 6, 7], Ids(collection, r => r.Text.Split(' ', StringSplitOptions.None)[1] != "East"));
        Assert.Equal([], Ids(collection, r => r.Text.Split(' ', StringSplitOptions.None)[9].Length < 5));
        Assert.Equal([], Ids(collection, r => r.Text.Split(' ', StringSplitOptions.None)[9].StartsWith("")));
    }

    // The server computes the results of a GroupBy.
    [Fact]
    public void A_part_that_is_not_there_is_null_in_a_grouped_result()
    {
        using var db = Create(Seed());

        Assert.Equal(
            new[] { null, null, "100%", "East", "South", "x", "😀" },
            db.Entities.GroupBy(r => r.Text).Select(g => new { Second = g.Key.Split(' ', StringSplitOptions.None)[1], Count = g.Count() }).AsEnumerable()
                .Select(p => p.Second).OrderBy(p => p, StringComparer.Ordinal).ToArray());
    }

    // .NET throws for each of these rows. A length is null, as r.Maybe.Length is, so that it isn't less than a number.
    [Fact]
    public void A_missing_text_has_no_parts()
    {
        var collection = Seed();

        Assert.Equal([1, 7], Ids(collection, r => r.Maybe!.Split(' ', StringSplitOptions.None)[0] == (r.Id == 1 ? "North" : "$Text")));
        Assert.Equal([2, 5], Ids(collection, r => r.Maybe!.Split(' ', StringSplitOptions.None)[0] == null));
        Assert.Equal([3], Ids(collection, r => r.Maybe!.Split(' ', StringSplitOptions.None).Length < 2));
        Assert.Equal([], Ids(collection, r => r.Maybe!.Split(' ', StringSplitOptions.None).Length == 0));
        Assert.Equal([], Ids(collection, r => r.Maybe!.Split(' ', StringSplitOptions.None).Count() == 0));
        Assert.Equal([6, 7], Ids(collection, r => r.Maybe!.Split(' ', StringSplitOptions.None).Contains("x")));
    }

    [Fact]
    public void A_part_is_sorted_and_grouped_by()
    {
        var collection = Seed();

        AssertSame(collection, q => q.OrderBy(r => r.Text.Split(' ', StringSplitOptions.None).Length).ThenBy(r => r.Id).Select(r => r.Id).ToList());
        AssertSame(
            collection, q => q.Where(r => r.Id < 5).OrderBy(r => r.Text.Split(' ', StringSplitOptions.None)[0]).ThenBy(r => r.Id).Select(r => r.Id).ToList());
        AssertSame(
            collection, q => q.GroupBy(r => r.Text.Split(' ', StringSplitOptions.None)[0]).Select(g => new { g.Key, Count = g.Count() }).AsEnumerable()
                .OrderBy(g => g.Key, StringComparer.Ordinal).ToList());
        AssertSame(
            collection, q => q.GroupBy(r => r.Position).Select(g => new { g.Key, Most = g.Max(r => r.Text.Split(' ', StringSplitOptions.None).Length) })
                .OrderBy(g => g.Key).ToList());
        AssertSame(collection, q => q.Sum(r => r.Text.Split(' ', StringSplitOptions.None).Length));
        AssertSame(collection, q => q.Max(r => r.Text.Split(' ', StringSplitOptions.None).Length));
    }

    [Fact]
    public void Parts_are_made_distinct()
    {
        var collection = Seed();

        AssertSame(
            collection, q => q.Select(r => r.Text.Split(' ', StringSplitOptions.None)[0]).Distinct().AsEnumerable().OrderBy(p => p, StringComparer.Ordinal).ToList());
        AssertSame(
            collection, q => q.Select(r => new { First = r.Text.Split(' ', StringSplitOptions.None)[0], r.Position }).Distinct().AsEnumerable()
                .OrderBy(p => p.First, StringComparer.Ordinal).ThenBy(p => p.Position).ToList());
        AssertSame(collection, q => q.Select(r => r.Text.Split(' ', StringSplitOptions.None).Length).Distinct().OrderBy(n => n).ToList());
        AssertSame(
            collection, q => q.Select(r => r.Text.Split(' ', StringSplitOptions.None)[0]).Union(q.Select(r => r.Word)).AsEnumerable()
                .OrderBy(p => p, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void The_number_of_parts_of_a_missing_text_is_not_read_as_zero()
    {
        var collection = Seed();
        using var db = Create(collection);

        Assert.ThrowsAny<Exception>(() => db.Entities.Select(r => r.Maybe!.Split(' ', StringSplitOptions.None).Length).Distinct().ToList());
        Assert.ThrowsAny<Exception>(() => db.Entities.Select(r => r.Maybe!.Split(' ', StringSplitOptions.None).Length).ToList());
    }

    [Fact]
    public void A_list_element_is_split()
    {
        var collection = Seed();

        AssertSameRows(collection, r => r.Parts.Any(p => p.Text.Split(' ', StringSplitOptions.None)[0] == ""));
        AssertSameRows(collection, r => r.Parts.Count(p => p.Text.Split(' ', StringSplitOptions.None).Length > 2) == 1);
        AssertSameRows(collection, r => r.Parts.Any(p => r.Text.Split(' ', StringSplitOptions.None).Contains(p.Text)));
    }

    [Fact]
    public void A_joined_entity_is_split()
    {
        var collection = Seed();

        AssertSame(collection, q => q.Join(q, r => r.Id, o => o.Id, (r, o) => new { r, o })
            .Where(j => j.o.Text.Split(' ', StringSplitOptions.None)[0] == "North").Select(j => j.r.Id).OrderBy(id => id).ToList());
        AssertSame(collection, q => q.Join(q, r => r.Id, o => o.Id, (r, o) => new { r, o })
            .Where(j => j.o.Text.Split(' ', StringSplitOptions.None).Length > 1).OrderBy(j => j.r.Id)
            .Select(j => new { j.r.Id, First = j.o.Text.Split(' ', StringSplitOptions.None)[0] }).ToList());
        AssertSame(collection, q => q.SelectMany(r => r.Parts, (r, p) => new { r.Id, p.Text })
            .Where(p => p.Text.Split(' ', StringSplitOptions.None).Length == 3).OrderBy(p => p.Id).ThenBy(p => p.Text).Select(p => p.Id).ToList());
    }

    [Fact]
    public void A_final_Select_is_evaluated_as_in_NET()
    {
        var collection = Seed();
        using var db = Create(collection);

        AssertSame(collection, q => q.OrderBy(r => r.Id).Select(r => r.Text.Split(' ', StringSplitOptions.None)).ToList());
        AssertSame(collection, q => q.OrderBy(r => r.Id).Select(r => r.Text.Split(' ', StringSplitOptions.None)[0]).ToList());
        AssertSame(collection, q => q.OrderBy(r => r.Id).Select(r => new { r.Id, Parts = r.Text.Split(' ', StringSplitOptions.None).Length }).ToList());
        AssertSame(
            collection, q => q.OrderBy(r => r.Id).Select(r => new { r, First = r.Text.Split(' ', StringSplitOptions.None)[0] }).AsEnumerable()
                .Select(p => p.r.Id + p.First).ToList());
        AssertSame(collection, q => q.OrderBy(r => r.Id).Select(r => r.Id == 1 ? r.Text.Split(' ', StringSplitOptions.None)[1] : r.Word).ToList());
        AssertSame(
            collection, q => q.SelectMany(r => r.Parts, (r, p) => new { r.Id, First = p.Text.Split(' ', StringSplitOptions.None)[0] }).AsEnumerable()
                .OrderBy(p => p.Id).ThenBy(p => p.First, StringComparer.Ordinal).ToList());
        AssertSame(
            collection, q => q.GroupBy(r => r.Text).Select(g => new { First = g.Key.Split(' ', StringSplitOptions.None)[0], Count = g.Count() }).AsEnumerable()
                .OrderBy(p => p.First, StringComparer.Ordinal).ToList());
        Assert.ThrowsAny<Exception>(
            () => db.Entities.SelectMany(r => r.Parts, (r, p) => new { r.Id, P = p.Text.Split(' ', StringSplitOptions.None)[1] }).ToList());
        Assert.ThrowsAny<Exception>(
            () => db.Entities.Join(db.Entities, r => r.Id, o => o.Id, (r, o) => new { r.Id, P = o.Text.Split(' ', StringSplitOptions.None)[1] }).ToList());
        Assert.Throws<ArgumentOutOfRangeException>(() => db.Entities.Select(r => r.Text.Split(' ', StringSplitOptions.None)[1]).ToList());
        Assert.Throws<ArgumentOutOfRangeException>(() => db.Entities.Select(r => new { r.Id, P = r.Text.Split(' ', StringSplitOptions.None)[1] }).ToList());
    }

    // The client splits as .NET does, so any array will do, and a part that isn't there throws.
    [Fact]
    public void A_final_Select_over_joined_rows_is_evaluated_as_in_NET()
    {
        var collection = Seed();
        char[] spaces = [' '];
        char[] two = [' ', '.'];
        char[]? none = null;
        using var db = Create(collection);

        AssertSame(collection, q => q.Join(q, r => r.Id, o => o.Id, (r, o) => new { r.Id, P = o.Text.Split(two).Length > 1 ? "many" : "one" })
            .AsEnumerable().OrderBy(p => p.Id).ToList());
        AssertSame(collection, q => q.Join(q, r => r.Id, o => o.Id, (r, o) => new { r.Id, P = o.Text.Split(none).Length > 1 ? "many" : "one" })
            .AsEnumerable().OrderBy(p => p.Id).ToList());
        AssertSame(collection, q => q.Join(q, r => r.Id, o => o.Id, (r, o) => new { r.Id, P = r.Text.Split(two).Contains("x") ? o.Text : "none" })
            .AsEnumerable().OrderBy(p => p.Id).ToList());
        AssertSame(collection, q => q.Join(q, r => r.Id, o => o.Id, (r, o) => new { r.Id, P = r.Position == 0 ? r.Text.Split(two).First() : o.Word })
            .AsEnumerable().OrderBy(p => p.Id).ToList());
        AssertSame(collection, q => q.SelectMany(r => r.Parts, (r, p) => new { r.Id, P = p.Text.Split(two).Length + r.Position })
            .AsEnumerable().OrderBy(p => p.Id).ThenBy(p => p.P).ToList());
        AssertSame(collection, q => q.SelectMany(r => r.Parts, (r, p) => new { r.Id, P = r.Text.Split(two)[0] + r.Word })
            .AsEnumerable().OrderBy(p => p.Id).ToList());

        Assert.ThrowsAny<ArgumentException>(
            () => db.Entities.Join(db.Entities, r => r.Id, o => o.Id, (r, o) => new { r.Id, P = o.Text.Split(spaces)[1] == "x" ? "a" : "b" }).ToList());
        Assert.ThrowsAny<ArgumentException>(
            () => db.Entities.Join(db.Entities, r => r.Id, o => o.Id, (r, o) => new { r.Id, P = o.Text.Split(' ', StringSplitOptions.None)[1] == "x" ? "a" : "b" })
                .ToList());
        Assert.Throws<NullReferenceException>(
            () => db.Entities.Join(db.Entities, r => r.Id, o => o.Id, (r, o) => new { r.Id, P = o.Maybe!.Split(spaces).Length > 1 ? 1 : 0 }).ToList());
    }

    [Fact]
    public void What_the_server_would_split_in_another_way_is_refused()
    {
        var collection = Seed();
        string? none = null;
        var empty = "";

        AssertRefused(collection, r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new[] { ' ', '.' }, StringSplitOptions.RemoveEmptyEntries)[0] == "North");
        AssertRefused(collection, r => r.Text.Split("", StringSplitOptions.RemoveEmptyEntries)[0] == "North");
        AssertRefused(collection, r => r.Text.Split((string?)null, StringSplitOptions.RemoveEmptyEntries)[0] == "North");
        AssertRefused(collection, r => r.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(r.Word, StringSplitOptions.RemoveEmptyEntries)[0] == "");
        AssertRefused(collection, r => r.Prefixed.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(' ', StringSplitOptions.TrimEntries)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(' ', 2, StringSplitOptions.None)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new[] { ' ', '.' }, StringSplitOptions.None)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new[] { " ", "." }, StringSplitOptions.None)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new[] { ' ', '.' })[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new char[0])[0] == "North");
        AssertRefused(collection, r => r.Text.Split((char[]?)null)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new string[0], StringSplitOptions.None)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new[] { "" }, StringSplitOptions.None)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new string?[] { null }!, StringSplitOptions.None)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new[] { r.Word }, StringSplitOptions.None)[0] == "");
        AssertRefused(collection, r => r.Text.Split(new[] { ' ' }, 2)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(new[] { ' ' }, StringSplitOptions.TrimEntries)[0] == "North");
        AssertRefused(collection, r => r.Text.Split("", StringSplitOptions.None)[0] == "North");
        AssertRefused(collection, r => r.Text.Split((string?)null, StringSplitOptions.None)[0] == "North");
        AssertRefused(collection, r => r.Text.Split(r.Word, StringSplitOptions.None)[0] == "");
        AssertRefused(collection, r => r.Prefixed.Split(' ', StringSplitOptions.None)[0] == "North");

        // .NET doesn't split at an empty separator. Only known when the query runs.
        using var db = Create(collection);
        Assert.Throws<InvalidOperationException>(() => db.Entities.Where(r => r.Text.Split(none, StringSplitOptions.None)[0] == "North").ToList());
        Assert.Throws<InvalidOperationException>(() => db.Entities.Where(r => r.Text.Split(empty, StringSplitOptions.None)[0] == "North").ToList());
        Assert.Throws<InvalidOperationException>(() => db.Entities.Where(r => r.Text.Split(none, StringSplitOptions.RemoveEmptyEntries)[0] == "North").ToList());
        Assert.Throws<InvalidOperationException>(() => db.Entities.Where(r => r.Text.Split(empty, StringSplitOptions.RemoveEmptyEntries)[0] == "North").ToList());
    }

#if !EF8
    [Fact]
    public void Rows_are_deleted_by_a_part()
    {
        var collection = Seed();
        using var db = Create(collection);

        Assert.Equal(2, db.Entities.Where(r => r.Text.Split(' ', StringSplitOptions.None)[0] == "North").ExecuteDelete());
        Assert.Equal([3, 4, 5, 6, 7], db.Entities.OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }

    [Fact]
    public void Rows_are_deleted_and_updated_by_a_part_after_an_array_of_one_separator()
    {
        var collection = Seed();
        char[] separators = [' '];
        using var db = Create(collection);

        Assert.Equal(1, db.Entities.Where(r => r.Text.Split(separators).Last() == "1").ExecuteUpdate(s => s.SetProperty(r => r.Word, "one")));
        Assert.Equal([1], db.Entities.Where(r => r.Word == "one").Select(r => r.Id).ToList());
        Assert.Equal(2, db.Entities.Where(r => r.Text.Split(new[] { ' ' })[0] == "North").ExecuteDelete());

        Assert.Equal(1, db.Entities.Where(r => r.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0] == "South").ExecuteDelete());

        separators = [' ', '.'];
        Assert.Throws<InvalidOperationException>(() => db.Entities.Where(r => r.Text.Split(separators)[0] != "North").ExecuteDelete());
        Assert.Equal([3, 5, 6, 7], db.Entities.OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }
#endif

    private static void AssertSameRows(TestCollection<Row> collection, Expression<Func<Row, bool>> predicate)
        => AssertSame(collection, q => q.Where(predicate).OrderBy(r => r.Id).Select(r => r.Id).ToList());

    private static List<int> Ids(TestCollection<Row> collection, Expression<Func<Row, bool>> predicate)
    {
        using var db = Create(collection);
        return db.Entities.Where(predicate).OrderBy(r => r.Id).Select(r => r.Id).ToList();
    }

    private static void AssertRefused(TestCollection<Row> collection, Expression<Func<Row, bool>> predicate)
        => Assert.Throws<NativeTranslationNotSupportedException>(() => Ids(collection, predicate));

    private static void AssertSame<T>(TestCollection<Row> collection, Func<IQueryable<Row>, T> query)
    {
        using var db = Create(collection);
        Assert.Equal(query(Rows().AsQueryable()), query(db.Entities.AsNoTracking()));
    }

    private static SingleEntityDbContext<Row> Create(TestCollection<Row> collection)
        => SingleEntityDbContext.Create(
            collection,
            mb => mb.Entity<Row>(b =>
            {
                b.Property(r => r.Id).ValueGeneratedNever();
                b.Property(r => r.Prefixed).HasConversion(v => "p " + v, v => v.Substring(2));
                b.OwnsMany(r => r.Parts);
            }),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });

    private TestCollection<Row> Seed()
    {
        var collection = database.NewCollection<Row>(Guid.NewGuid().ToString("N")[..12]);
        using var db = Create(collection);
        db.AddRange(Rows());
        db.SaveChanges();
        return collection;
    }
}
