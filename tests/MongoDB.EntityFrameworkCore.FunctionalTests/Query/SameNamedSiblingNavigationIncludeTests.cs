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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Includes of navigations with one name that sibling types declare (#405). They need a <c>$lookup</c> array each: under one name, the
/// collection of one type came back empty.
/// </summary>
public class SameNamedSiblingNavigationIncludeTests(SameNamedSiblingNavigationIncludeTests.Fixture fixture)
    : IClassFixture<SameNamedSiblingNavigationIncludeTests.Fixture>
{
    public class Shelf
    {
        public string Id { get; set; } = "";
        public List<Box> Boxes { get; set; } = [];
    }

    public class Label
    {
        public string Id { get; set; } = "";
        public string? BoxId { get; set; }
        public Box? Box { get; set; }
    }

    public abstract class Box
    {
        public string Id { get; set; } = "";
        public string? ShelfId { get; set; }
        public string? OwnerId { get; set; }
        public Owner? Owner { get; set; }
    }

    public class Owner
    {
        public string Id { get; set; } = "";
    }

    public class Red : Box
    {
        public List<Item> Items { get; set; } = [];
        public List<Item> Extras { get; set; } = [];
        public string? MainId { get; set; }
        public Item? Main { get; set; }
    }

    public class DarkRed : Red;

    public class Blue : Box
    {
        public List<Item> Items { get; set; } = [];
        public List<Note> Extras { get; set; } = [];
        public string? MainId { get; set; }
        public Item? Main { get; set; }
    }

    public class Green : Box
    {
        public List<Item> Items { get; set; } = [];
    }

    public class Item
    {
        public string Id { get; set; } = "";
        public int Rank { get; set; }
        public string? RedId { get; set; }
        public string? RedExtraId { get; set; }
        public string? BlueId { get; set; }
        public string? GreenId { get; set; }
    }

    public class Note
    {
        public string Id { get; set; } = "";
        public string? BlueId { get; set; }
    }

    private sealed class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder mb)
        {
            // The targets first: otherwise they are discovered as owned types.
            mb.Entity<Item>().ToCollection("ssnItems");
            mb.Entity<Note>().ToCollection("ssnNotes");
            mb.Entity<Owner>().ToCollection("ssnOwners");
            mb.Entity<Box>().ToCollection("ssnBoxes").HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId);
            mb.Entity<Shelf>(b =>
            {
                b.ToCollection("ssnShelves");
                b.HasMany(s => s.Boxes).WithOne().HasForeignKey(x => x.ShelfId);
            });
            mb.Entity<Label>(b =>
            {
                b.ToCollection("ssnLabels");
                b.HasOne(l => l.Box).WithMany().HasForeignKey(l => l.BoxId);
            });
            mb.Entity<Red>(b =>
            {
                b.HasMany(r => r.Items).WithOne().HasForeignKey(i => i.RedId);
                b.HasMany(r => r.Extras).WithOne().HasForeignKey(i => i.RedExtraId);
                b.HasOne(r => r.Main).WithMany().HasForeignKey(r => r.MainId);
            });
            mb.Entity<DarkRed>();
            mb.Entity<Blue>(b =>
            {
                b.HasMany(r => r.Items).WithOne().HasForeignKey(i => i.BlueId);
                b.HasMany(r => r.Extras).WithOne().HasForeignKey(n => n.BlueId);
                b.HasOne(r => r.Main).WithMany().HasForeignKey(r => r.MainId);
            });
            mb.Entity<Green>().HasMany(g => g.Items).WithOne().HasForeignKey(i => i.GreenId);
        }
    }

    // B1 red (i1; extra i2; main i4), B2 dark red (i3), B3 blue (i4, i5; note n1; main i1), B4 green (i6), B5 blue with nothing.
    // Shelf S1 has B1, B3 and B4, and S2 has B2 and B5. B1 has owner O1.
    public class Fixture : TemporaryDatabaseFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = CreateContext(MongoQueryProvider.NativeOnly);
            db.AddRange(
                new Shelf { Id = "S1" }, new Shelf { Id = "S2" }, new Owner { Id = "O1" },
                new Red { Id = "B1", ShelfId = "S1", MainId = "i4", OwnerId = "O1" }, new DarkRed { Id = "B2", ShelfId = "S2" },
                new Blue { Id = "B3", ShelfId = "S1", MainId = "i1" }, new Green { Id = "B4", ShelfId = "S1" },
                new Blue { Id = "B5", ShelfId = "S2" },
                new Item { Id = "i1", Rank = 1, RedId = "B1" }, new Item { Id = "i2", Rank = 2, RedExtraId = "B1" },
                new Item { Id = "i3", Rank = 3, RedId = "B2" }, new Item { Id = "i4", Rank = 4, BlueId = "B3" },
                new Item { Id = "i5", Rank = 5, BlueId = "B3" }, new Item { Id = "i6", Rank = 6, GreenId = "B4" },
                new Note { Id = "n1", BlueId = "B3" },
                new Label { Id = "L1", BoxId = "B1" }, new Label { Id = "L2", BoxId = "B2" }, new Label { Id = "L3", BoxId = "B3" },
                new Label { Id = "L4", BoxId = "B4" }, new Label { Id = "L5" });
            await db.SaveChangesAsync();
        }

        internal DbContext CreateContext(MongoQueryProvider mode)
            => new Ctx(new DbContextOptionsBuilder<Ctx>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
    }

    private void AssertRows(bool tracking, Func<DbContext, IEnumerable<string>> query, params string[] expected)
        => NativeModeAssert.NativeAndExpected(
            mode =>
            {
                using var db = fixture.CreateContext(mode);
                db.ChangeTracker.QueryTrackingBehavior = tracking ? QueryTrackingBehavior.TrackAll : QueryTrackingBehavior.NoTracking;
                return query(db).ToList();
            },
            expected.ToList());

    private static string Items(Box? box)
        => box switch
        {
            Red red => Ids(red.Items.Select(i => i.Id)),
            Blue blue => Ids(blue.Items.Select(i => i.Id)),
            Green green => Ids(green.Items.Select(i => i.Id)),
            _ => "none"
        };

    private static string Extras(Box box)
        => box switch
        {
            Red red => Ids(red.Extras.Select(i => i.Id)),
            Blue blue => Ids(blue.Extras.Select(n => n.Id)),
            _ => ""
        };

    private static string? MainOf(Box box) => box is Red red ? red.Main?.Id : (box as Blue)?.Main?.Id;

    private static string Ids(IEnumerable<string> ids) => string.Join(",", ids.Order());

    private static IEnumerable<string> Rows(IQueryable<Box> boxes, Func<Box, string?> read)
        => boxes.AsEnumerable().OrderBy(b => b.Id).Select(b => $"{b.Id}:{read(b)}");

    private static IEnumerable<string> ShelfRows(IQueryable<Shelf> shelves, Func<Box, string?> read)
        => shelves.AsEnumerable().OrderBy(s => s.Id)
            .Select(s => $"{s.Id}:" + string.Join(" ", s.Boxes.OrderBy(b => b.Id).Select(b => $"{b.Id}={read(b)}")));

    [Theory, InlineData(false), InlineData(true)]
    public void Include_by_name(bool tracking)
        => AssertRows(tracking, db => Rows(db.Set<Box>().Include("Items"), Items), "B1:i1", "B2:i3", "B3:i4,i5", "B4:i6", "B5:");

    [Theory, InlineData(false), InlineData(true)]
    public void Include_through_casts(bool tracking)
        => AssertRows(
            tracking,
            db => Rows(
                db.Set<Box>().Include(b => ((Red)b).Items).Include(b => ((Blue)b).Items).Include(b => ((Green)b).Items), Items),
            "B1:i1", "B2:i3", "B3:i4,i5", "B4:i6", "B5:");

    [Theory, InlineData(false), InlineData(true)]
    public void Include_of_one_type_only(bool tracking)
        => AssertRows(
            tracking, db => Rows(db.Set<Box>().Include(b => ((Blue)b).Items), Items).ToList(), "B1:", "B2:", "B3:i4,i5", "B4:", "B5:");

    [Theory, InlineData(false), InlineData(true)]
    public void Include_on_a_set_of_one_type(bool tracking)
        => AssertRows(tracking, db => Rows(db.Set<Red>().Include(b => b.Items), Items), "B1:i1", "B2:i3");

    [Theory, InlineData(false), InlineData(true)]
    public void Include_by_name_of_navigations_with_different_targets(bool tracking)
        => AssertRows(tracking, db => Rows(db.Set<Box>().Include("Extras"), Extras), "B1:i2", "B2:", "B3:n1", "B4:", "B5:");

    [Theory, InlineData(false), InlineData(true)]
    public void Filtered_and_paged_includes(bool tracking)
        => AssertRows(
            tracking,
            db => Rows(
                db.Set<Box>().Include(b => ((Red)b).Items.Where(i => i.Rank > 1))
                    .Include(b => ((Blue)b).Items.OrderByDescending(i => i.Rank).Take(1)), Items).ToList(),
            "B1:", "B2:i3", "B3:i5", "B4:", "B5:");

    [Theory, InlineData(false), InlineData(true)]
    public void Include_with_a_filter_and_paging_of_the_root(bool tracking)
        => AssertRows(
            tracking,
            db => Rows(db.Set<Box>().Include("Items").Where(b => b.ShelfId == "S1").OrderByDescending(b => b.Id).Take(2), Items),
            "B3:i4,i5", "B4:i6");

    [Theory, InlineData(false), InlineData(true)]
    public void Include_of_references_by_name(bool tracking)
        => AssertRows(tracking, db => Rows(db.Set<Box>().Include("Main"), MainOf), "B1:i4", "B2:", "B3:i1", "B4:", "B5:");

    [Theory, InlineData(false), InlineData(true)]
    public void ThenInclude_below_a_collection_by_name(bool tracking)
        => AssertRows(
            tracking, db => ShelfRows(db.Set<Shelf>().Include("Boxes.Items"), Items), "S1:B1=i1 B3=i4,i5 B4=i6", "S2:B2=i3 B5=");

    [Theory, InlineData(false), InlineData(true)]
    public void ThenInclude_below_a_collection_through_casts(bool tracking)
        => AssertRows(
            tracking,
            db => ShelfRows(
                db.Set<Shelf>().Include(s => s.Boxes).ThenInclude(b => ((Red)b).Items).Include(s => s.Boxes)
                    .ThenInclude(b => ((Blue)b).Items), b => b is Green ? "" : Items(b)),
            "S1:B1=i1 B3=i4,i5 B4=", "S2:B2=i3 B5=");

    [Theory, InlineData(false), InlineData(true)]
    public void ThenInclude_of_references_below_a_collection(bool tracking)
        => AssertRows(tracking, db => ShelfRows(db.Set<Shelf>().Include("Boxes.Main"), MainOf), "S1:B1=i4 B3=i1 B4=", "S2:B2= B5=");

    [Theory, InlineData(false), InlineData(true)]
    public void ThenInclude_below_a_reference(bool tracking)
        => AssertRows(
            tracking,
            db => db.Set<Label>().Include("Box.Items").AsEnumerable().OrderBy(l => l.Id).Select(l => $"{l.Id}:{Items(l.Box)}"),
            "L1:i1", "L2:i3", "L3:i4,i5", "L4:i6", "L5:none");

    [Theory, InlineData(false), InlineData(true)]
    public void Include_with_a_filter_on_counts(bool tracking)
        => AssertRows(
            tracking,
            db => Rows(
                db.Set<Box>().Include("Items").Where(b => ((Red)b).Items.Count == 1 || ((Blue)b).Items.Count == 2), Items),
            "B1:i1", "B2:i3", "B3:i4,i5");

    [Theory, InlineData(false), InlineData(true)]
    public void Include_beside_a_reference(bool tracking)
        => AssertRows(
            tracking,
            db => Rows(db.Set<Box>().Include(b => b.Owner).Include("Items").Include("Main"), b => $"{b!.Owner?.Id}:{Items(b)}"),
            "B1:O1:i1", "B2::i3", "B3::i4,i5", "B4::i6", "B5::");
}
