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
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.UnitTests.Metadata;

public static class SearchIndexElementNameTests
{
    private static string Definition<T>(Action<ModelBuilder> configure)
    {
        using var db = new SearchIndexContext(configure);
        return db.GetDesignTimeEntityType(typeof(T)).GetSearchIndexDefinitions().Single().ToBson().ToString()!;
    }

    private static void ConfigureNames(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Movie>(movie =>
        {
            movie.Property(m => m.Title).HasElementName("t");

            // Takes the name that the other property had when the index was configured.
            movie.Property(m => m.Plot).HasElementName("Title");
            movie.OwnsOne(m => m.Studio, studio =>
            {
                studio.HasElementName("s");
                studio.Property(x => x.Name).HasElementName("n");
            });
            movie.OwnsMany(m => m.Roles, role =>
            {
                role.HasElementName("r");
                role.Property(x => x.Actor).HasElementName("a");
            });
        });
    }

    private static void ConfigureIndex(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Movie>(movie =>
        {
            movie.OwnsOne(m => m.Studio);
            movie.OwnsMany(m => m.Roles);
            movie.HasSearchIndex(index =>
            {
                index.IndexAsString(m => m.Title);
                index.IndexAsAutoComplete(m => m.Title);
                index.IndexAsString(m => m.Plot);
                index.StoreSourceFor(m => m.Title).StoreSourceFor(m => m.Plot);
                index.IndexAsEmbedded(m => m.Studio, studio =>
                {
                    studio.IndexAsString(x => x.Name);
                    studio.StoreSourceFor(x => x.Name);
                });
                index.IndexAsEmbeddedArray(m => m.Roles, role => role.IndexAsString(x => x.Actor));
            });
        });

    [Fact]
    public static void Search_index_uses_element_names_configured_after_it()
    {
        var expected = Definition<Movie>(modelBuilder =>
        {
            ConfigureNames(modelBuilder);
            ConfigureIndex(modelBuilder);
        });
        Assert.Contains("\"t\" : [{", expected);
        Assert.Contains("\"include\" : [\"t\", \"Title\", \"s.n\"]", expected);

        Assert.Equal(expected, Definition<Movie>(modelBuilder =>
        {
            ConfigureIndex(modelBuilder);
            ConfigureNames(modelBuilder);
        }));

        // The second time finds the definitions of the first.
        Assert.Equal(expected, Definition<Movie>(modelBuilder =>
        {
            ConfigureIndex(modelBuilder);
            ConfigureNames(modelBuilder);
            modelBuilder.Entity<Movie>().HasSearchIndex(index => index.IndexAsString(m => m.Title));
        }));
    }

    private static IReadOnlyEntityType GetDesignTimeEntityType(this DbContext context, Type type)
        => context.Model.FindEntityType(type)!;

    private class Movie
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public string Plot { get; set; } = "";
        public Studio Studio { get; set; } = null!;
        public List<Role> Roles { get; set; } = [];
    }

    private class Studio
    {
        public string Name { get; set; } = "";
    }

    private class Role
    {
        public string Actor { get; set; } = "";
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
