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

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.Visitors;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.Visitors;

/// <summary>
/// No known query makes a shaper that includes an owned object without the owned data inside it, so these shapers are built by hand (#717).
/// </summary>
public class MissingOwnedDataFinderTests
{
    private static readonly IEntityType PersonType = CreateModel().FindEntityType(typeof(Person))!;
    private static readonly INavigation HomeOfPerson = PersonType.FindNavigation("Home")!;
    private static readonly INavigation GeoOfHome = HomeOfPerson.TargetEntityType.FindNavigation("Geo")!;
    private static readonly INavigation TagsOfPerson = PersonType.FindNavigation("Tags")!;
    private static readonly INavigation AtOfTag = TagsOfPerson.TargetEntityType.FindNavigation("At")!;

    [Fact]
    public void Shaper_with_all_owned_data_is_complete()
        => Assert.Null(MissingOwnedDataFinder.Find(PersonWith(HomeWith(geo: true), TagsWith(at: true))));

    [Fact]
    public void Owned_object_inside_an_owned_object_is_missed()
        => Assert.Same(GeoOfHome, MissingOwnedDataFinder.Find(PersonWith(HomeWith(geo: false), TagsWith(at: true))));

    [Fact]
    public void Owned_object_inside_an_element_is_missed()
        => Assert.Same(AtOfTag, MissingOwnedDataFinder.Find(PersonWith(HomeWith(geo: true), TagsWith(at: false))));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Owned_object_inside_an_element_of_a_select_is_checked(bool complete)
    {
        var tag = Expression.Parameter(typeof(Tag), "t");
        var tags = Expression.Call(
            typeof(Enumerable), nameof(Enumerable.Select), [typeof(Tag), typeof(Tag)],
            new CollectionShaperExpression(Expression.Constant(null), Shaper(TagsOfPerson.TargetEntityType), TagsOfPerson, typeof(Tag)),
            Expression.Lambda(complete ? new IncludeExpression(tag, Shaper(AtOfTag.TargetEntityType), AtOfTag) : tag, tag));

        Assert.Same(complete ? null : AtOfTag, MissingOwnedDataFinder.Find(PersonWith(HomeWith(geo: true), tags)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Include_of_one_entity_does_not_count_for_the_next(bool inMethodCall)
    {
        var complete = PersonWith(HomeWith(geo: true), TagsWith(at: true));
        Expression incomplete = Shaper(PersonType);
        Expression row = inMethodCall
            ? Expression.Call(typeof(Tuple), nameof(Tuple.Create), [typeof(Person), typeof(Person)], complete, incomplete)
            : Expression.NewArrayInit(typeof(Person), complete, incomplete);

        Assert.Same(HomeOfPerson, MissingOwnedDataFinder.Find(row));
    }

    [Fact]
    public void Read_of_a_member_that_is_not_a_property_needs_the_owned_data()
    {
        Assert.Null(MissingOwnedDataFinder.Find(Expression.Property(Shaper(PersonType), nameof(Person.Name))));
        Assert.Same(HomeOfPerson, MissingOwnedDataFinder.Find(Expression.Property(Shaper(PersonType), nameof(Person.City))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Null_test_needs_no_owned_data_but_a_comparison_does(bool nullOnTheLeft)
    {
        Expression person = Expression.Convert(Shaper(PersonType), typeof(object));
        var nothing = Expression.Constant(null);

        Assert.Null(MissingOwnedDataFinder.Find(nullOnTheLeft ? Expression.Equal(nothing, person) : Expression.Equal(person, nothing)));
        Assert.Same(HomeOfPerson, MissingOwnedDataFinder.Find(Expression.Equal(person, person)));
    }

    private static StructuralTypeShaperExpression Shaper(IEntityType entityType)
        => new(entityType, Expression.Constant(ValueBuffer.Empty), nullable: false);

    private static Expression PersonWith(Expression home, Expression tags)
        => new IncludeExpression(new IncludeExpression(Shaper(PersonType), home, HomeOfPerson), tags, TagsOfPerson);

    private static Expression HomeWith(bool geo)
        => geo ? new IncludeExpression(Shaper(HomeOfPerson.TargetEntityType), Shaper(GeoOfHome.TargetEntityType), GeoOfHome) : Shaper(HomeOfPerson.TargetEntityType);

    private static Expression TagsWith(bool at)
        => new CollectionShaperExpression(
            Expression.Constant(null),
            at ? new IncludeExpression(Shaper(TagsOfPerson.TargetEntityType), Shaper(AtOfTag.TargetEntityType), AtOfTag) : Shaper(TagsOfPerson.TargetEntityType),
            TagsOfPerson,
            typeof(Tag));

    private static IModel CreateModel()
    {
        using var db = new PersonContext();
        return db.Model;
    }

    private class PersonContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB("mongodb://localhost:1", "unused")
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Person>(b =>
            {
                b.Ignore(p => p.City);
                b.OwnsOne(p => p.Home, h => h.OwnsOne(x => x.Geo));
                b.OwnsMany(p => p.Tags, t => t.OwnsOne(x => x.At));
            });
    }

    public class Person
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string? City => Home?.City;
        public Home? Home { get; set; }
        public List<Tag> Tags { get; set; } = [];
    }

    public class Home
    {
        public string City { get; set; } = "";
        public Geo? Geo { get; set; }
    }

    public class Tag
    {
        public string Name { get; set; } = "";
        public Geo? At { get; set; }
    }

    public class Geo
    {
        public int Lat { get; set; }
    }
}
