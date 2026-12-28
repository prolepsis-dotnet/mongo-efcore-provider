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
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using Xunit;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.Expressions;

/// <summary>
/// The <c>$lookup</c> alias of navigations that sibling types declare under one name (#405).
/// </summary>
public class SameNamedNavigationLookupTests
{
    [Fact]
    public void The_alias_has_the_declaring_type_only_if_a_sibling_declares_the_name_too()
    {
        using var db = new Context();

        Assert.Equal("_lookup_Red_Items", Alias<Red>(db, "Items"));
        Assert.Equal("_lookup_Red_Items", Alias<DarkRed>(db, "Items"));
        Assert.Equal("_lookup_Blue_Items", Alias<Blue>(db, "Items"));
        Assert.Equal("_lookup_Extras", Alias<Red>(db, "Extras"));
        Assert.Equal("_lookup_Common", Alias<Red>(db, "Common"));
    }

    [Fact]
    public void Siblings_with_one_class_name_get_different_aliases()
    {
        using var db = new Context();

        var one = Alias<First.Green>(db, "Items");
        var two = Alias<Second.Green>(db, "Items");

        Assert.NotEqual(one, two);
        Assert.All([one, two], alias => Assert.DoesNotContain(alias, c => c is '.' or '$'));
    }

    [Fact]
    public void Two_navigations_under_one_alias_are_refused()
    {
        using var db = new Context();
        var query = new MongoQueryExpression(db.Model.FindEntityType(typeof(Box))!);
        var red = Navigation<Red>(db, "Items");
        query.AddLookup(new LookupExpression(red));

        query.AddLookup(new LookupExpression(red));
        Assert.Single(query.GetPendingLookups());

        var blue = new LookupExpression(Navigation<Blue>(db, "Items")) { As = "_lookup_Red_Items" };
        Assert.Contains("Blue.Items", Assert.Throws<System.InvalidOperationException>(() => query.AddLookup(blue)).Message);
    }

    private static INavigation Navigation<T>(DbContext db, string name)
        => db.Model.FindEntityType(typeof(T))!.GetNavigations().Single(n => n.Name == name);

    private static string Alias<T>(DbContext db, string name)
        => LookupExpression.GetLookupAlias(Navigation<T>(db, name));

    private class Item
    {
        public int Id { get; set; }
    }

    private abstract class Box
    {
        public int Id { get; set; }
        public List<Item> Common { get; set; } = [];
    }

    private class Red : Box
    {
        public List<Item> Items { get; set; } = [];
        public List<Item> Extras { get; set; } = [];
    }

    private class DarkRed : Red;

    private class Blue : Box
    {
        public List<Item> Items { get; set; } = [];
    }

    private static class First
    {
        public class Green : Box
        {
            public List<Item> Items { get; set; } = [];
        }
    }

    private static class Second
    {
        public class Green : Box
        {
            public List<Item> Items { get; set; } = [];
        }
    }

    private class Context : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>();
            modelBuilder.Entity<Box>(b =>
            {
                b.HasMany(x => x.Common).WithOne().HasForeignKey("CommonId");
                b.HasDiscriminator<string>("Kind")
                    .HasValue<Red>("Red").HasValue<DarkRed>("DarkRed").HasValue<Blue>("Blue")
                    .HasValue<First.Green>("Green1").HasValue<Second.Green>("Green2");
            });
            modelBuilder.Entity<Red>(b =>
            {
                b.HasMany(x => x.Items).WithOne().HasForeignKey("RedId");
                b.HasMany(x => x.Extras).WithOne().HasForeignKey("ExtraId");
            });
            modelBuilder.Entity<Blue>().HasMany(x => x.Items).WithOne().HasForeignKey("BlueId");
            modelBuilder.Entity<First.Green>().HasMany(x => x.Items).WithOne().HasForeignKey("Green1Id");
            modelBuilder.Entity<Second.Green>().HasMany(x => x.Items).WithOne().HasForeignKey("Green2Id");
        }
    }
}
