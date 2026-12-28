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
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.UnitTests.Metadata;

public static class SearchIndexNameClashTests
{
    private static string Definition<T>(Action<ModelBuilder> configure)
    {
        using var db = new SearchIndexContext(configure);
        return db.GetDesignTimeEntityType(typeof(T)).GetSearchIndexDefinitions().Single().ToBson().ToString()!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("animals")]
    public static void Different_search_indexes_with_one_name_in_a_collection_are_rejected(string? name)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Definition<Dog>(modelBuilder =>
        {
            modelBuilder.Entity<Animal>().HasSearchIndex(name).IndexAsString(a => a.Name);
            modelBuilder.Entity<Dog>().HasSearchIndex(name).IndexAsString(d => d.Breed);
        }));

        Assert.Contains($"different search indexes with the name '{name ?? "default"}'", exception.Message);
        Assert.Contains(nameof(Animal), exception.Message);
        Assert.Contains(nameof(Dog), exception.Message);
    }

    [Fact]
    public static void Search_indexes_that_do_not_clash_are_accepted()
    {
        // Another name.
        Assert.Contains("Breed", Definition<Dog>(modelBuilder =>
        {
            modelBuilder.Entity<Animal>().HasSearchIndex().IndexAsString(a => a.Name);
            modelBuilder.Entity<Dog>().HasSearchIndex("dogs").IndexAsString(d => d.Breed);
        }));

        // The same index: one does for both.
        Assert.Contains("Name", Definition<Dog>(modelBuilder =>
        {
            modelBuilder.Entity<Animal>().HasSearchIndex().IndexAsString(a => a.Name);
            modelBuilder.Entity<Dog>().HasSearchIndex().IndexAsString(d => d.Name);
        }));

        // Another collection.
        Assert.Contains("Name", Definition<Dog>(modelBuilder =>
        {
            modelBuilder.Entity<Movie>().HasSearchIndex().IndexAsString(m => m.Title);
            modelBuilder.Entity<Dog>().HasSearchIndex().IndexAsString(d => d.Name);
        }));
    }

    private static IReadOnlyEntityType GetDesignTimeEntityType(this DbContext context, Type type)
        => context.Model.FindEntityType(type)!;

    private class Movie
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
    }

    private class Animal
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    private class Dog : Animal
    {
        public string Breed { get; set; } = "";
    }

    private class SearchIndexContext(Action<ModelBuilder> configure) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .EnableServiceProviderCaching(false)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => configure(modelBuilder);
    }
}
