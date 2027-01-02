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
using MongoDB.Bson;
using MongoDB.Whippet;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A hierarchy where one type owns an object or a list under an element name that a sibling uses for a value (#366). A document holds the
/// element of one concrete type only, so both can be read.
/// </summary>
public class SiblingElementNameTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Kennel
    {
        public int Id { get; set; }
        public List<Animal> Animals { get; set; } = [];
    }

    public class Animal
    {
        public int Id { get; set; }
        public int KennelId { get; set; }
        public string Name { get; set; } = "";
    }

    public class Dog : Animal
    {
        public Details? One { get; set; }
        public List<Details> Many { get; set; } = [];
    }

    public class Details
    {
        public string X { get; set; } = "";
    }

    public class TextBird : Animal
    {
        public string? One { get; set; }
        public string? Many { get; set; }
    }

    public class NumberBird : Animal
    {
        public int One { get; set; }
        public int Many { get; set; }
    }

    public class ListBird : Animal
    {
        public List<string> One { get; set; } = [];
        public List<string> Many { get; set; } = [];
    }

    public class DictionaryBird : Animal
    {
        public Dictionary<string, string> One { get; set; } = [];
        public Dictionary<string, string> Many { get; set; } = [];
    }

    // Stored as a document like Dog.One, so reading it as the owned object does not throw.
    public class DocumentBird : Animal
    {
        public Dictionary<string, string>? One { get; set; }
    }

    public class ComplexBird : Animal
    {
        public Details One { get; set; } = new();
    }

    private static readonly Dictionary<string, (Type Type, Func<Animal> Create, Func<Animal, string> Describe)> Birds = new()
    {
        ["text"] = (typeof(TextBird), () => new TextBird { One = "a", Many = "b" },
            a => ((TextBird)a).One + "/" + ((TextBird)a).Many),
        ["number"] = (typeof(NumberBird), () => new NumberBird { One = 1, Many = 2 },
            a => ((NumberBird)a).One + "/" + ((NumberBird)a).Many),
        ["list"] = (typeof(ListBird), () => new ListBird { One = ["a", "b"], Many = ["c"] },
            a => string.Join(",", ((ListBird)a).One) + "/" + string.Join(",", ((ListBird)a).Many)),
        ["dictionary"] = (typeof(DictionaryBird), () => new DictionaryBird { One = new() { ["X"] = "a" }, Many = new() { ["k"] = "b" } },
            a => string.Join(",", ((DictionaryBird)a).One) + "/" + string.Join(",", ((DictionaryBird)a).Many)),
        ["document"] = (typeof(DocumentBird), () => new DocumentBird { One = new() { ["X"] = "a" } },
            a => ((DocumentBird)a).One is { } one ? string.Join(",", one) : "null"),
        ["complex"] = (typeof(ComplexBird), () => new ComplexBird { One = new Details { X = "a" } }, a => ((ComplexBird)a).One.X)
    };

    private DbContext CreateContext(string bird, string name)
        => SingleEntityDbContext.Create<Kennel>(
            database,
            modelBuilder =>
            {
                modelBuilder.Entity<Kennel>().HasMany(k => k.Animals).WithOne().HasForeignKey(a => a.KennelId);
                modelBuilder.Entity<Animal>().ToCollection("Animals" + name);
                modelBuilder.Entity<Dog>().OwnsOne(d => d.One);
                modelBuilder.Entity<Dog>().OwnsMany(d => d.Many);
                var other = modelBuilder.Entity(Birds[bird].Type);
                if (bird == "complex")
                {
                    other.ComplexProperty(typeof(Details), nameof(ComplexBird.One));
                }
            },
            collectionName: "Kennels" + name);

    private string Seed(string bird)
    {
        var name = Guid.NewGuid().ToString("N");
        using var db = CreateContext(bird, name);
        db.Add(new Kennel { Id = 1 });
        db.Add(new Dog { Id = 1, KennelId = 1, One = new Details { X = "x" }, Many = [new Details { X = "y" }, new Details { X = "z" }] });
        var other = Birds[bird].Create();
        (other.Id, other.KennelId) = (2, 1);
        db.Add(other);
        db.Add(new Dog { Id = 3, KennelId = 1 });
        db.SaveChanges();
        return name;
    }

    private static string Describe(string bird, Animal animal)
        => animal is Dog dog
            ? dog.One?.X + "/" + string.Join(",", dog.Many.Select(d => d.X))
            : Birds[bird].Describe(animal);

    public static TheoryData<string, string> Reads()
    {
        var data = new TheoryData<string, string>();
        foreach (var bird in new[] { "text", "number", "list", "dictionary", "document", "complex" })
        {
            foreach (var read in new[] { "set", "no tracking", "filter", "projection", "join", "include" })
            {
                data.Add(bird, read);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Reads))]
    public void Types_with_an_owned_navigation_and_a_value_under_one_name_are_read(string bird, string read)
    {
        using var db = CreateContext(bird, Seed(bird));
        var animals = db.Set<Animal>();

        var actual = read switch
        {
            "set" => animals.OrderBy(a => a.Id).ToList(),
            "no tracking" => animals.AsNoTracking().OrderBy(a => a.Id).ToList(),
            "filter" => animals.Where(a => a.Id > 0).OrderBy(a => a.Id).ToList(),
            "projection" => animals.OrderBy(a => a.Id).Select(a => new { a, a.Name }).ToList().Select(x => x.a).ToList(),
            "join" => animals.Join(db.Set<Kennel>(), a => a.KennelId, k => k.Id, (a, k) => new { a, k })
                .OrderBy(x => x.a.Id).ToList().Select(x => x.a).ToList(),
            _ => db.Set<Kennel>().Include(k => k.Animals).Single().Animals.OrderBy(a => a.Id).ToList()
        };

        Assert.Equal(["x/y,z", Describe(bird, Birds[bird].Create()), "/"], actual.Select(a => Describe(bird, a)));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("number")]
    [InlineData("list")]
    [InlineData("dictionary")]
    [InlineData("document")]
    [InlineData("complex")]
    public void Changing_another_property_keeps_the_shared_elements(string bird)
    {
        var name = Seed(bird);
        var before = Stored(name);

        using (var db = CreateContext(bird, name))
        {
            foreach (var animal in db.Set<Animal>().ToList())
            {
                animal.Name = "changed";
            }

            db.SaveChanges();
        }

        Assert.Equal(before.Select(d => d.Set("Name", "changed")), Stored(name));
    }

    private List<BsonDocument> Stored(string name)
        => database.MongoDatabase.GetCollection<BsonDocument>("Animals" + name).Find(FilterDefinition<BsonDocument>.Empty)
            .Sort(new BsonDocument("_id", 1)).ToList();
}
