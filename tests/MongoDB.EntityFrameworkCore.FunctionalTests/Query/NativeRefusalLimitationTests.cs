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
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>A refusal for a limitation that is known says what it is and what to do, under <c>NativeOnly</c> too.</summary>
public class NativeRefusalLimitationTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public DateTimeOffset When { get; set; }
        public DateTimeOffset Converted { get; set; }
        public DateTime Local { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    private class Other
    {
        public int Id { get; set; }
    }

    private class Line
    {
        public int N { get; set; }
    }

    private class ItemContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;
        public DbSet<Other> Others { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(e =>
            {
                e.ToCollection("RefusalLimitationItems");
                e.OwnsMany(x => x.Lines);
                e.Property(x => x.Local).HasDateTimeKind(DateTimeKind.Local);
                e.Property(x => x.Converted).HasConversion(v => v.UtcDateTime, v => new DateTimeOffset(v));
            });
    }

    private ItemContext CreateContext()
        => new(new DbContextOptionsBuilder<ItemContext>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                b => b.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private void AssertRefused(string expected, Func<IQueryable<Item>, object> query)
    {
        using var db = CreateContext();
        var exception = Assert.ThrowsAny<InvalidOperationException>(() => query(db.Items));

        Assert.Contains(expected, exception.Message);
    }

    [Fact]
    public void Unstored_owned_key()
        => AssertRefused("it reads the key property 'Id' of the owned type 'Line'",
            q => q.Where(x => x.Lines.Any(l => EF.Property<int>(l, "Id") == 1)).ToList());

    [Fact]
    public void DateTimeOffset_LocalDateTime()
        => AssertRefused("DateTimeOffset.LocalDateTime cannot be translated",
            q => q.Where(x => x.When.LocalDateTime.Year == 1).ToList());

    [Fact]
    public void DateTimeOffset_ToString()
        => AssertRefused("DateTimeOffset.ToString() cannot be translated",
            q => q.Where(x => x.When.ToString() == "a").ToList());

    [Fact]
    public void DateTimeOffset_concatenation()
        => AssertRefused("Concatenating a DateTimeOffset into a string cannot be translated",
            q => q.Where(x => "" + x.When == "a").ToList());

    [Fact]
    public void Member_of_a_converted_DateTimeOffset()
        => AssertRefused("a member of 'Item.Converted' is not supported because the property has a value converter",
            q => q.Where(x => x.Converted.Year == 1).ToList());

    [Fact]
    public void Date_part_of_a_local_kind_property()
        => AssertRefused("'Hour' over the Local-kind DateTime property 'Item.Local'",
            q => q.Where(x => x.Local.Hour == 1).ToList());

    [Fact]
    public void Calendar_arithmetic_on_a_local_kind_property()
        => AssertRefused("'AddDays' over the Local-kind DateTime property 'Item.Local'",
            q => q.OrderBy(x => x.Local.AddDays(1)).ToList());

#if !EF8
    [Fact]
    public void Non_deterministic_call_in_a_bulk_filter()
        => AssertRefused("contains a call to 'Guid.NewGuid'",
            q => q.Where(x => x.Name == Guid.NewGuid().ToString()).ExecuteDelete());
#endif

    [Fact]
    public void Another_DbSet_read_inside_a_lambda()
    {
        using var db = CreateContext();
        var exception = Assert.ThrowsAny<InvalidOperationException>(
            () => db.Items.Where(x => db.Others.Any(o => o.Id == x.Id)).ToList());

        Assert.Contains("reads 'DbSet<Other>' inside a lambda", exception.Message);
    }

    [Fact]
    public void A_limitation_in_a_projection_the_client_runs_is_not_given_as_the_reason()
    {
        using var db = CreateContext();
        var exception = Assert.ThrowsAny<InvalidOperationException>(
            () => db.Items.Where(x => x.Name.Normalize() == "a").Select(x => x.When.ToString()).ToList());

        Assert.DoesNotContain("DateTimeOffset.ToString()", exception.Message);
    }
}
