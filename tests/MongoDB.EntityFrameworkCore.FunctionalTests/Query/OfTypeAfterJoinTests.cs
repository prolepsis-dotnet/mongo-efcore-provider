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
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>OfType</c> over the rows of a join, and what follows it. For the entity that the query started with, it is moved ahead of the join, unless the rows are
/// paged in between, and each query gives what it gives over objects, or is refused. For the joined entity it is always refused.
/// </summary>
public class OfTypeAfterJoinTests(OfTypeAfterJoinTests.Fixture fixture) : IClassFixture<OfTypeAfterJoinTests.Fixture>
{
    private static readonly Dictionary<string, Func<Source, IQueryable<Animal>>> Rows = new()
    {
        ["not joined, paged"] = s => s.Animals.OrderBy(a => a.Id).Take(3),
        ["outer"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a),
        ["outer, paged"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OrderBy(a => a.Id).Take(3),
        ["outer of two, paged"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a)
            .Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OrderBy(a => a.Id).Take(3),
        ["outer of two"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a)
            .Join(s.Visits, a => a.Id, v => v.AnimalId, (a, v) => a),
        ["outer, repeated"] = s => s.Animals.Join(s.Visits, a => a.Id, v => v.AnimalId, (a, v) => a),
        ["outer, filtered"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).Where(a => a.Id != 4),
        ["outer, sorted"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OrderBy(a => a.Name).ThenByDescending(a => a.Id),
        ["paged, outer"] = s => s.Animals.OrderBy(a => a.Id).Take(4).Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a)
    };

    private static readonly Dictionary<string, Func<Source, object?>> Shapes = new()
    {
        ["paged ahead of the join, All"] = s => s.Animals.OrderBy(a => a.Id).Take(3).Join(s.Visits, a => a.Id, v => v.AnimalId, (a, v) => a).All(a => a.Id < 3),
        ["paged after the join, All"] = s => s.Animals.Join(s.Visits, a => a.Id, v => v.AnimalId, (a, v) => a).OrderBy(a => a.Id).Take(3).All(a => a.Id < 3),
        ["paged ahead of the join and after it, All"] = s => s.Animals.OrderBy(a => a.Id).Take(3).Join(s.Visits, a => a.Id, v => v.AnimalId, (a, v) => a)
            .OrderBy(a => a.Id).Take(3).All(a => a.Id < 3),
        ["composite key"] = s => s.Animals.Join(s.Clinics, a => new { Id = a.ClinicId, a.Name }, c => new { c.Id, c.Name }, (a, c) => a)
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["filter tests the type"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).Where(a => a is Puppy)
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["filter casts"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).Where(a => a is Dog && ((Dog)a).Bark == "wau")
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["filter casts to another type"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).Where(a => !(a is Cat) || ((Cat)a).Lives > 3)
            .OfType<Dog>().ToList().Select(d => d.Id).Order(),
        ["filter casts to another type with as"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a)
            .Where(a => (a as Cat) == null || (a as Cat)!.Lives > 3).OfType<Dog>().ToList().Select(d => d.Id).Order(),
        ["filter casts to another type through object"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a)
            .Where(a => !(a is Cat) || ((Cat)(object)a).Lives > 3).OfType<Dog>().ToList().Select(d => d.Id).Order(),
        ["sort casts to another type"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OrderBy(a => a is Cat ? ((Cat)a).Lives : a.Id)
            .OfType<Dog>().ToList().Select(d => d.Id).Order(),
        ["filter compares with null"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).Where(a => a != null)
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["derived type"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Puppy>().Where(d => d.Weeks > 0).ToList().Select(d => d.Id),
        ["same type"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Animal>().Where(d => d.Id > 2).ToList().Select(d => d.Id).Order(),
        ["two types"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().OfType<Puppy>().Where(d => d.Id > 2).ToList().Select(d => d.Id),
        ["type between joins"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>()
            .Join(s.Visits, d => d.Id, v => v.AnimalId, (d, v) => d).Where(d => d.Bark == "wuff").ToList().Select(d => d.Id).Order(),
        ["type between joins, joined entity"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>()
            .Join(s.Visits, d => d.Id, v => v.AnimalId, (d, v) => v).Select(v => v.Id).ToList().Order(),
        ["type after two joins and a filter"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).Where(a => a.Name != "Tom")
            .Join(s.Visits, a => a.Id, v => v.AnimalId, (a, v) => a).OfType<Dog>().Where(d => d.Bark == "wuff").ToList().Select(d => d.Id).Order(),
        ["filtered inner"] = s => s.Animals.Join(s.Clinics.Where(c => c.Name == "Rex"), a => a.ClinicId, c => c.Id, (a, c) => a)
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["typed inner"] = s => s.Animals.Join(s.Animals.OfType<Cat>(), a => a.ClinicId, c => c.ClinicId, (a, c) => a)
            .OfType<Dog>().Where(d => d.Id > 2).ToList().Select(d => d.Id).Order(),
        ["not tracked"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).AsNoTracking()
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["tagged"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).TagWith("t")
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["query syntax"] = s => (from a in s.Animals join c in s.Clinics on a.ClinicId equals c.Id select a)
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["query syntax, filtered"] = s => (from a in s.Animals join c in s.Clinics on a.ClinicId equals c.Id where a.Id != 4 select a)
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["query syntax, filtered by the joined"] = s => (from a in s.Animals join c in s.Clinics on a.ClinicId equals c.Id where c.Name == "Rex" select a)
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["both of a set operation"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().Where(d => d.Id > 4)
            .Union(s.Animals.Join(s.Visits, a => a.Id, v => v.AnimalId, (a, v) => a).OfType<Dog>().Where(d => d.Id < 5)).ToList().Select(d => d.Id).Order(),
        ["over a set operation"] = s => s.Animals.Where(a => a.Id < 3).Concat(s.Animals.Where(a => a.Id > 3))
            .Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().Select(d => d.Id).ToList().Order(),
        ["over a set operation, filtered"] = s => s.Animals.Where(a => a.Id < 3).Concat(s.Animals.Where(a => a.Id > 3))
            .Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().Where(d => d.Bark == "wuff").ToList().Select(d => d.Id).Order(),
        ["over a Distinct"] = s => s.Animals.Distinct().Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().ToList().Select(d => d.Id).Order(),
        ["group join"] = s => s.Animals.GroupJoin(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
        ["left join in query syntax"] = s => (from a in s.Animals join c in s.Clinics on a.ClinicId equals c.Id into cs from c in cs.DefaultIfEmpty() select a)
            .OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
#if EF10 || EF11
        ["left join"] = s => s.Animals.LeftJoin(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().Where(d => d.Id > 0).ToList().Select(d => d.Id).Order(),
#endif
    };

    private static readonly Dictionary<string, Func<Source, IQueryable<Animal>>> JoinedRows = new()
    {
        ["inner"] = s => s.Clinics.Join(s.Animals, c => c.Id, a => a.ClinicId, (c, a) => a),
        ["inner, paged"] = s => s.Clinics.Join(s.Animals, c => c.Id, a => a.ClinicId, (c, a) => a).OrderBy(a => a.Id).Take(3),
        ["inner of two, paged"] = s => s.Animals.Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a)
            .Join(s.Animals, a => a.ClinicId, b => b.ClinicId, (a, b) => b).OrderBy(b => b.Id).Take(3),
        ["inner, distinct"] = s => s.Clinics.Join(s.Animals, c => c.Id, a => a.ClinicId, (c, a) => a).Distinct(),
        ["reference"] = s => s.Visits.Select(v => v.Animal!),
        ["reference, joined"] = s => s.Visits.Select(v => v.Animal!).Join(s.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a),
        ["reference, paged"] = s => s.Visits.OrderBy(v => v.Id).Take(3).Select(v => v.Animal!),
        ["reference, paged by it"] = s => s.Visits.OrderBy(v => v.Animal!.Id).ThenBy(v => v.Id).Take(3).Select(v => v.Animal!)
    };

    private static readonly Dictionary<string, Func<IQueryable<Dog>, object?>> Tails = new()
    {
        ["rows"] = q => q.ToList().Select(d => d.Id).Order(),
        ["Count"] = q => q.Count(),
        ["Any"] = q => q.Any(),
        ["Max"] = q => q.Max(d => d.Id),
        ["Max of its own"] = q => q.Max(d => d.Bark.Length),
        ["Sum"] = q => q.Sum(d => d.Id),
        ["All"] = q => q.All(d => d.Id > 1),
        ["All of its own"] = q => q.All(d => d.Bark != "wau"),
        ["Count, filtered"] = q => q.Count(d => d.Name != "Rex"),
        ["Where"] = q => q.Where(d => d.Id > 2).ToList().Select(d => d.Id).Order(),
        ["Select"] = q => q.Select(d => d.Id).ToList().Order(),
        ["Select names"] = q => q.Select(d => new { d.Id, d.Name, d.Bark }).ToList().OrderBy(d => d.Id),
        ["Select itself"] = q => q.Select(d => new { d, d.Name }).ToList().Select(x => x.d.Id + x.Name).Order(),
        ["GroupBy"] = q => q.GroupBy(d => d.Name).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(g => g.Key),
        ["sorted"] = q => q.OrderByDescending(d => d.Name).ThenBy(d => d.Id).ToList().Select(d => d.Id),
        ["sorted, First"] = q => q.OrderByDescending(d => d.Id).First().Id,
        ["First"] = q => q.FirstOrDefault() is not null,
        ["Single"] = q => Try(() => q.SingleOrDefault()?.Id),
        ["paged"] = q => q.Take(1).ToList().Count,
        ["Distinct"] = q => q.Distinct().ToList().Select(d => d.Id).Order(),
        ["Include"] = q => q.Include(d => d.Kennel).ToList().Select(d => d.Id + d.Kennel!.Name).Order(),
        ["Include, sorted"] = q => q.OrderByDescending(d => d.Id).Include(d => d.Kennel).ToList().Select(d => d.Id + d.Kennel!.Name),
        ["Include, filtered"] = q => q.Where(d => d.Id > 2).Include(d => d.Kennel).ToList().Select(d => d.Id + d.Kennel!.Name).Order(),
        ["reference"] = q => q.Where(d => d.Kennel!.Name == "North").ToList().Select(d => d.Id).Order(),
        ["reference projected"] = q => q.Select(d => d.Kennel!.Name).ToList().Order(),
        ["reference and its own"] = q => q.Select(d => new { d.Id, d.Bark, d.Kennel!.Name }).ToList().OrderBy(d => d.Id),
        ["reference and itself"] = q => q.Select(d => new { d, d.Kennel }).ToList().Select(x => x.d.Bark + x.d.Id + x.Kennel!.Name).Order(),
        ["reference and itself twice"] = q => q.Select(d => new { A = d, d.Kennel, B = d }).ToList().Select(x => x.A.Bark + x.B.Id + x.Kennel!.Name).Order(),
        ["whole reference"] = q => q.Select(d => d.Kennel).ToList().Select(k => k!.Name).Order(),
        ["optional reference"] = q => q.Select(d => d.Summer == null ? null : d.Summer.Name).ToList().Order(),
        ["whole optional reference"] = q => q.Select(d => d.Summer).ToList().Select(k => k?.Name).Order(),
        ["two references"] = q => q.Select(d => new { d.Id, d.Kennel!.Name, Summer = d.Summer == null ? null : d.Summer.Name }).ToList().OrderBy(d => d.Id),
        ["two references together"] = q => q.Select(d => d.Kennel!.Name + d.Id + (d.Summer == null ? "-" : d.Summer.Name)).ToList().Order(),
        ["references, distinct"] = q => q.Select(d => d.Kennel!.Name).Distinct().ToList().Order(),
        ["references, paged"] = q => q.OrderBy(d => d.Id).Select(d => d.Kennel!.Name).Take(2).ToList(),
        ["references, Count"] = q => q.Select(d => d.Kennel!.Name).Count(),
        ["references, First"] = q => q.OrderByDescending(d => d.Id).Select(d => d.Kennel!.Name).First(),
        ["reference sorted"] = q => q.OrderBy(d => d.Kennel!.Name).ThenBy(d => d.Id).ToList().Select(d => d.Id),
        ["reference grouped"] = q => q.GroupBy(d => d.Kennel!.Name).Select(g => new { g.Key, N = g.Count() }).ToList().OrderBy(g => g.Key),
        ["reference Max"] = q => q.Max(d => d.Kennel!.Name),
        ["reference Count"] = q => q.Count(d => d.Kennel!.Name == "South"),
        ["reference joined"] = q => q.Where(d => d.Summer != null && d.Summer.Name == "South").Select(d => new { d.Id, d.Kennel!.Name }).ToList().OrderBy(d => d.Id),
        ["names, distinct"] = q => q.Select(d => d.Name).Distinct().ToList().Order(),
        ["names, distinct in an object"] = q => q.Select(d => new { d.Name, d.Bark }).Distinct().ToList().OrderBy(d => d.Name).ThenBy(d => d.Bark),
        ["names, distinct and sorted"] = q => q.Select(d => d.Name).Distinct().OrderByDescending(n => n).ToList(),
        ["names, distinct Count"] = q => q.Select(d => d.Name).Distinct().Count(),
        ["computed, distinct"] = q => q.Select(d => d.Id % 2).Distinct().ToList().Order(),
        ["optional, distinct"] = q => q.Select(d => d.SummerId).Distinct().ToList().Order(),
        ["Contains"] = q => q.Select(d => d.Name).Contains("Rex")
    };

    // After paging, a reference of the dog is a join after the OfType: read by a Select it is translated, and by another operator it is refused in both modes, because
    // the driver would find no rows.
    private static readonly string[] ReadsReferenceInOperator =
    [
        "reference", "references, paged", "references, First", "reference sorted", "reference grouped", "reference Max", "reference Count",
        "reference joined"
    ];

    private static IEnumerable<string> Refused(string rows, MongoQueryProvider mode)
        => (rows, mode) switch
        {
            ("not joined, paged", _) => [],
            // The value that Contains looks for can't be compared after a join, with or without an OfType.
            (not ("outer, paged" or "outer of two, paged"), MongoQueryProvider.NativeOnly) => ["Contains"],
            (not ("outer, paged" or "outer of two, paged"), _) => [],
            // Paging after two joins is not translated.
            ("outer of two, paged", MongoQueryProvider.Native) =>
            [
                .. ReadsReferenceInOperator, "Include", "Include, sorted", "Include, filtered", "reference projected", "reference and its own",
                "reference and itself", "reference and itself twice", "whole reference", "optional reference", "whole optional reference",
                "two references", "two references together", "references, distinct"
            ],
            ("outer of two, paged", _) => Tails.Keys,
            (_, MongoQueryProvider.Native) => ReadsReferenceInOperator,
            _ =>
            [
                .. ReadsReferenceInOperator, "Count, filtered", "Where", "Select itself", "sorted", "sorted, First", "paged", "Include, sorted",
                "Include, filtered", "Contains", "Distinct"
            ]
        };

    public static IEnumerable<object[]> Cases
        => from rows in Rows.Keys
           from mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native }
           select new object[] { rows, mode };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Gives_the_rows_of_the_type(string rows, MongoQueryProvider mode)
    {
        List<string> wrong = [], refused = [];
        foreach (var (name, tail) in Tails)
        {
            using var db = fixture.CreateContext(mode);
            var expected = Text(tail(Rows[rows](Fixture.Objects).OfType<Dog>()));
            try
            {
                var actual = Text(tail(Rows[rows](new(db.Animals, db.Clinics, db.Visits)).OfType<Dog>()));
                if (actual != expected)
                {
                    wrong.Add($"{name}: expected {expected}, got {actual}");
                }
            }
            catch (InvalidOperationException e) when (e.Message.Contains("could not be translated"))
            {
                refused.Add(name);
            }
            catch (Exception e)
            {
                wrong.Add($"{name}: {e.GetType().Name} {e.Message.Split('\n')[0]}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong) + "\nrefused: " + string.Join(", ", refused));
        // Whether a page that isn't joined can be grouped by a reference is for the tests of GroupBy.
        if (rows == "not joined, paged")
        {
            refused.Remove("reference grouped");
        }

        Assert.Equal(string.Join(", ", Refused(rows, mode).Order()), string.Join(", ", refused.Order()));
    }

    public static IEnumerable<object[]> ShapeCases
        => from shape in Shapes.Keys
           from filters in new[] { false, true }
           from mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native }
           where !(filters && shape == "composite key") // Not translated for an entity with a query filter, with or without an OfType.
           select new object[] { shape, filters, mode };

    [Theory]
    [MemberData(nameof(ShapeCases))]
    public void Gives_the_rows_of_each_shape(string shape, bool filters, MongoQueryProvider mode)
    {
        using var db = filters ? fixture.CreateContext<FilteredDb>(mode, o => new FilteredDb(o)) : fixture.CreateContext(mode);
        var objects = Fixture.Objects;
        if (filters)
        {
            objects = new(objects.Animals.Where(a => a.Id != 5), objects.Clinics.Where(c => c.Name == "Rex"), objects.Visits.Where(v => v.Id != 12));
        }

        Source source = new(db.Animals, db.Clinics, db.Visits);
        // The entity is selected from the pair of a filter ahead of the Select, not by the join.
        if (shape is "query syntax, filtered" or "query syntax, filtered by the joined" or "left join in query syntax"
            && (filters || mode == MongoQueryProvider.NativeOnly))
        {
            var message = Assert.ThrowsAny<InvalidOperationException>(() => Text(Shapes[shape](source))).Message;
            Assert.Contains(filters && mode == MongoQueryProvider.Native ? "filters its inner side" : "could not be translated", message);
            return;
        }

        Assert.Equal(Text(Shapes[shape](objects)), Text(Shapes[shape](source)));
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Compares_the_row_with_an_entity_before_OfType(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);
        Animal dog = new Dog { Id = 4 }, cat = new Cat { Id = 1 };
        List<Animal> some = [dog, cat, new Dog { Id = 2 }];
        var animals = db.Animals.Join(db.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a);

        Assert.Equal([4], Ids(animals.Where(a => a == dog)));
        Assert.Equal([2, 5, 7], Ids(animals.Where(a => a != dog)));
        Assert.Equal([2, 4, 5, 7], Ids(animals.Where(a => a != cat)));
        Assert.Equal([4], Ids(animals.Where(a => a.Equals(dog))));
        Assert.Equal([4], Ids(animals.Where(a => object.Equals(a, dog))));
        Assert.Equal([2, 4], Ids(animals.Where(a => some.Contains(a))));
        Assert.Equal([5, 7], Ids(animals.Where(a => !some.Contains(a))));

        // As for a query that starts with the derived type.
        Assert.Equal([2, 5, 6, 7], db.Set<Dog>().Where(d => d != dog).Select(d => d.Id).ToList().Order());
        Assert.Equal([2, 4], db.Set<Dog>().Where(d => some.Contains(d)).Select(d => d.Id).ToList().Order());

        static IEnumerable<int> Ids(IQueryable<Animal> rows)
            => rows.OfType<Dog>().ToList().Select(d => d.Id).Order();
    }

    // Under Native these are left to the driver, which does compare the keys.
    [Fact]
    public void Does_not_take_another_comparison_for_one_by_key()
    {
        using var db = fixture.CreateContext(MongoQueryProvider.NativeOnly);
        Animal animal = new Dog { Id = 4, Name = "Rex" };
        Dog dog = new() { Id = 4 };
        var animals = db.Animals.Join(db.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a);

        // A method of the user that has the name Equals.
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Animals.Where(a => ByName.Equals(a, animal)).ToList());
        Assert.Throws<NativeTranslationNotSupportedException>(() => animals.Where(a => ByName.Equals(a, animal)).OfType<Dog>().ToList());
        // The cast fails for a cat.
        Assert.Throws<NativeTranslationNotSupportedException>(() => db.Animals.Where(a => (Dog)a != dog).ToList());
    }

    private static class ByName
    {
        public static bool Equals(Animal left, Animal right)
            => left.Name == right.Name;
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Reads_a_key_and_a_filter_by_EF_Property(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);

        var ids = db.Animals.Join(db.Clinics, a => EF.Property<int>(a, "ClinicId"), c => c.Id, (a, c) => a)
            .Where(a => EF.Property<string>(a, "Name") == "Rex").OfType<Dog>().Where(d => d.Bark == "wuff").Select(d => d.Id).ToList();

        Assert.Equal([2, 5], ids.Order());
    }

#if !EF8
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Bulk_operations_are_refused(MongoQueryProvider mode)
    {
        using var db = fixture.CreateContext(mode);
        var dogs = db.Animals.Join(db.Clinics, a => a.ClinicId, c => c.Id, (a, c) => a).OfType<Dog>().Where(d => d.Id < 0);

        Assert.Throws<InvalidOperationException>(() => dogs.ExecuteDelete());
        Assert.Throws<InvalidOperationException>(() => dogs.ExecuteUpdate(u => u.SetProperty(d => d.Bark, "")));
    }
#endif

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Is_refused_on_the_joined_entity(MongoQueryProvider mode)
    {
        foreach (var rows in JoinedRows.Values)
        {
            foreach (var (name, tail) in Tails)
            {
                using var db = fixture.CreateContext(mode);
                var message = Assert.Throws<InvalidOperationException>(
                    () => Text(tail(rows(new(db.Animals, db.Clinics, db.Visits)).OfType<Dog>()))).Message;
                Assert.True(message.Contains("'OfType<Dog>' can't be applied to an entity that is reached through a join"), name + ": " + message);
            }
        }
    }

    private static object? Try(Func<object?> query)
    {
        try
        {
            return query();
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("Sequence contains", StringComparison.Ordinal))
        {
            return "several";
        }
    }

    private static string Text(object? value)
        => value is IEnumerable rows and not string ? string.Join(" ", rows.Cast<object>()) : value?.ToString() ?? "null";

    public record Source(IQueryable<Animal> Animals, IQueryable<Clinic> Clinics, IQueryable<Visit> Visits);

    public class Clinic
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Kennel
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public abstract class Animal
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int ClinicId { get; set; }
    }

    public class Dog : Animal
    {
        public string Bark { get; set; } = "";
        public int KennelId { get; set; }
        public Kennel? Kennel { get; set; }
        public int? SummerId { get; set; }
        public Kennel? Summer { get; set; }
    }

    public class Puppy : Dog
    {
        public int Weeks { get; set; }
    }

    public class Cat : Animal
    {
        public int Lives { get; set; }
    }

    public class Visit
    {
        public int Id { get; set; }
        public int AnimalId { get; set; }
        public Animal? Animal { get; set; }
    }

    public class Db(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Animal> Animals => Set<Animal>();
        public DbSet<Clinic> Clinics => Set<Clinic>();
        public DbSet<Visit> Visits => Set<Visit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Animal>().HasDiscriminator<string>("_t").HasValue<Dog>("Dog").HasValue<Puppy>("Puppy").HasValue<Cat>("Cat");
            modelBuilder.Entity<Dog>().HasOne(d => d.Kennel).WithMany().HasForeignKey(d => d.KennelId).IsRequired();
            modelBuilder.Entity<Dog>().HasOne(d => d.Summer).WithMany().HasForeignKey(d => d.SummerId);
            modelBuilder.Entity<Visit>().HasOne(v => v.Animal).WithMany().HasForeignKey(v => v.AnimalId).IsRequired();
            foreach (var entity in modelBuilder.Model.GetEntityTypes().Where(e => e.BaseType is null).ToList())
            {
                modelBuilder.Entity(entity.ClrType).Property("Id").ValueGeneratedNever();
            }
        }
    }

    public class FilteredDb(DbContextOptions options) : Db(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Animal>().HasQueryFilter(a => a.Id != 5);
            modelBuilder.Entity<Clinic>().HasQueryFilter(c => c.Name == "Rex");
            modelBuilder.Entity<Visit>().HasQueryFilter(v => v.Id != 12);
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        // The first animal is a cat, so a page that is filtered too early holds other rows. The clinic of the first puppy doesn't exist.
        internal static Source Objects
        {
            get
            {
                Kennel north = new() { Id = 1, Name = "North" }, south = new() { Id = 2, Name = "South" };
                Animal[] animals =
                [
                    new Cat { Id = 1, Name = "Tom", ClinicId = 5 },
                    new Dog { Id = 2, Name = "Rex", ClinicId = 5, Bark = "wuff", KennelId = 1, Kennel = north, SummerId = 2, Summer = south },
                    new Cat { Id = 3, Name = "Rex", ClinicId = 6 },
                    new Dog { Id = 4, Name = "Bo", ClinicId = 6, Bark = "wau", KennelId = 2, Kennel = south },
                    new Dog { Id = 5, Name = "Rex", ClinicId = 5, Bark = "wuff", KennelId = 2, Kennel = south, SummerId = 1, Summer = north },
                    new Puppy { Id = 6, Name = "Rex", ClinicId = 7, Bark = "wuff", KennelId = 1, Kennel = north, Weeks = 6 },
                    new Puppy { Id = 7, Name = "Bo", ClinicId = 6, Bark = "wuff", KennelId = 1, Kennel = north, SummerId = 1, Summer = north, Weeks = 7 }
                ];
                return new(
                    animals.AsQueryable(),
                    new Clinic[] { new() { Id = 5, Name = "Rex" }, new() { Id = 6, Name = "Other" } }.AsQueryable(),
                    new[] { 1, 2, 2, 4, 3, 5, 6, 7, 7 }
                        .Select((animal, i) => new Visit { Id = i + 11, AnimalId = animal, Animal = animals[animal - 1] }).ToArray().AsQueryable());
            }
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = CreateContext(MongoQueryProvider.NativeOnly);
            var (animals, clinics, visits) = Objects;
            // The visits have the animals of one call.
            db.AddRange(clinics);
            db.AddRange(animals);
            db.AddRange(visits.ToList().Select(v => new Visit { Id = v.Id, AnimalId = v.AnimalId }));
            await db.SaveChangesAsync();
        }

        public Db CreateContext(MongoQueryProvider mode)
            => CreateContext<Db>(mode, o => new Db(o));

        internal TContext CreateContext<TContext>(MongoQueryProvider mode, Func<DbContextOptions<TContext>, TContext> create) where TContext : DbContext
            => create(new DbContextOptionsBuilder<TContext>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
    }
}
