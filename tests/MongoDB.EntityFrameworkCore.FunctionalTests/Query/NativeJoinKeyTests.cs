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

using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// What an explicit join's keys match. The expected rows are what LINQ to Objects gives: a single <see langword="null"/> key matches
/// nothing, and an anonymous key with a <see langword="null"/> member matches another such key. Keys that are stored differently can't
/// be compared on the server, so those joins are refused.
/// </summary>
public class NativeJoinKeyTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private enum Status
    {
        Low = 1,
        High = 2
    }

    private class Left
    {
        public int Id { get; set; }
        public int? Key { get; set; }
        public string? Code { get; set; }
        public Status Status { get; set; }
        public List<Item> Items { get; set; } = [];
    }

    private class Item
    {
        public int? Key { get; set; }
    }

    private class Right
    {
        public int Id { get; set; }
        public int? Key { get; set; }
        public string? Code { get; set; }
        public Status Status { get; set; }
    }

    private class JoinContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Left> Lefts { get; set; } = null!;
        public DbSet<Right> Rights { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Left>(b =>
            {
                b.ToCollection("JoinKeyLefts");
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property(x => x.Status).HasConversion<string>();
                b.OwnsMany(x => x.Items);
            });
            modelBuilder.Entity<Right>(b =>
            {
                b.ToCollection("JoinKeyRights");
                b.Property(x => x.Id).ValueGeneratedNever();
            });
        }
    }

    private static List<Left> Lefts() =>
    [
        new() { Id = 1, Key = 7, Code = "a", Status = Status.Low, Items = [new() { Key = 7 }, new() { Key = null }] },
        new() { Id = 2, Key = null, Code = null, Status = Status.High },
    ];

    private static List<Right> Rights() =>
    [
        new() { Id = 10, Key = 7, Code = "a", Status = Status.Low },
        new() { Id = 20, Key = null, Code = null, Status = Status.High },
    ];

    private JoinContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<JoinContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                b => b.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        var db = new JoinContext(options);
        if (!db.Lefts.Any())
        {
            db.AddRange(Lefts());
            db.AddRange(Rights());
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        return db;
    }

    private static void AssertSameRows(IEnumerable<string> expected, IEnumerable<string> actual)
        => Assert.Equal(expected.Order(), actual.Order());

    [Fact]
    public void Join_on_a_null_key_matches_nothing()
    {
        using var db = CreateContext();

        AssertSameRows(
            Lefts().Join(Rights(), l => l.Key, r => r.Key, (l, r) => $"{l.Id}-{r.Id}"),
            db.Lefts.Join(db.Rights, l => l.Key, r => r.Key, (l, r) => new { L = l.Id, R = r.Id })
                .ToList().Select(x => $"{x.L}-{x.R}"));

        AssertSameRows(
            Lefts().Join(Rights(), l => l.Code, r => r.Code, (l, r) => $"{l.Id}-{r.Id}"),
            db.Lefts.Join(db.Rights, l => l.Code, r => r.Code, (l, r) => new { L = l.Id, R = r.Id })
                .ToList().Select(x => $"{x.L}-{x.R}"));
    }

    [Fact]
    public void Left_join_on_a_null_key_keeps_the_row_without_a_match()
    {
        using var db = CreateContext();

        AssertSameRows(
            from l in Lefts()
            join r in Rights() on l.Key equals r.Key into g
            from r in g.DefaultIfEmpty()
            select $"{l.Id}-{r?.Id}",
            (from l in db.Lefts
             join r in db.Rights on l.Key equals r.Key into g
             from r in g.DefaultIfEmpty()
             select new { L = l.Id, R = (int?)r!.Id })
            .ToList().Select(x => $"{x.L}-{x.R}"));
    }

    [Fact]
    public void Group_join_on_a_null_key_has_an_empty_group()
    {
        using var db = CreateContext();

        AssertSameRows(
            Lefts().GroupJoin(Rights(), l => l.Key, r => r.Key, (l, rs) => $"{l.Id}:{rs.Count()}"),
            db.Lefts.GroupJoin(db.Rights, l => l.Key, r => r.Key, (l, rs) => new { l.Id, N = rs.Count() })
                .ToList().Select(x => $"{x.Id}:{x.N}"));
    }

    [Fact]
    public void Join_from_the_elements_of_a_collection_on_a_null_key_matches_nothing()
    {
        using var db = CreateContext();

        AssertSameRows(
            from l in Lefts()
            from i in l.Items
            join r in Rights() on i.Key equals r.Key
            select $"{l.Id}-{r.Id}",
            (from l in db.Lefts
             from i in l.Items
             join r in db.Rights on i.Key equals r.Key
             select new { L = l.Id, R = r.Id })
            .ToList().Select(x => $"{x.L}-{x.R}"));
    }

    [Fact]
    public void Join_on_an_anonymous_key_matches_its_null_members()
    {
        using var db = CreateContext();

        AssertSameRows(
            Lefts().Join(Rights(), l => new { l.Key }, r => new { r.Key }, (l, r) => $"{l.Id}-{r.Id}"),
            db.Lefts.Join(db.Rights, l => new { l.Key }, r => new { r.Key }, (l, r) => new { L = l.Id, R = r.Id })
                .ToList().Select(x => $"{x.L}-{x.R}"));
    }

    [Fact]
    public void Join_on_keys_that_are_stored_differently_is_refused()
    {
        using var db = CreateContext();

        Assert.Throws<NativeTranslationNotSupportedException>(() =>
            db.Lefts.Join(db.Rights, l => l.Status, r => r.Status, (l, r) => new { L = l.Id, R = r.Id }).ToList());
    }
}
