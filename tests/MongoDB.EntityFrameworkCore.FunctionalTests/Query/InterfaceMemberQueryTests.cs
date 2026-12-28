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
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>Members read through an interface that the entity implements, as a helper that is generic over the interface writes them.</summary>
public class InterfaceMemberQueryTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public interface IRemovable
    {
        bool IsRemoved { get; }
    }

    public interface IRanked : IRemovable
    {
        int Rank { get; }
        int Position { get; }
    }

    public abstract class Base : IRemovable
    {
        public ObjectId Id { get; set; }
        public bool IsRemoved { get; set; }
    }

    public class Entry : Base, IRanked
    {
        public string Name { get; set; } = "";
        public int Rank { get; set; }
        public int Place { get; set; }

        // Implemented by a member of another name.
        int IRanked.Position => Place;

        public Place Home { get; set; } = new();
    }

    public interface ICity
    {
        string City { get; }
    }

    public class Place : ICity
    {
        public string City { get; set; } = "";
    }

    private static Expression<Func<T, bool>> NotRemoved<T>()
    {
        var parameter = Expression.Parameter(typeof(T), "e");
        return Expression.Lambda<Func<T, bool>>(
            Expression.Not(Expression.Property(Expression.Convert(parameter, typeof(IRemovable)), nameof(IRemovable.IsRemoved))), parameter);
    }

    private static IQueryable<T> RankedAbove<T>(IQueryable<T> source, int rank)
        where T : class, IRanked
        => source.Where(e => e.Rank > rank && !e.IsRemoved).OrderBy(e => e.Rank);

    [Fact]
    public void Members_read_through_an_interface()
    {
        using var db = Seed(nameof(Members_read_through_an_interface));
        var entries = db.Entities.AsNoTracking();

        Assert.Equal(["b", "c"], RankedAbove(entries, 0).Select(e => e.Name).ToList());
        Assert.Equal(["b", "c"], entries.Where(NotRemoved<Entry>()).OrderBy(e => e.Name).Select(e => e.Name).ToList());
        Assert.Equal([1, 2, 3], entries.OrderBy(e => ((IRanked)e).Rank).Select(e => ((IRanked)e).Rank).ToList());
        Assert.Equal(["b"], entries.Where(e => ((ICity)e.Home).City == "Oslo").Select(e => e.Name).ToList());
        Assert.Equal(2, entries.Count(e => (e as IRemovable).IsRemoved == false));
    }

    [Fact]
    public void Query_filter_written_against_an_interface()
    {
        using var db = Seed(nameof(Query_filter_written_against_an_interface), mb => mb.Entity<Entry>().HasQueryFilter(NotRemoved<Entry>()));

        Assert.Equal(["b", "c"], db.Entities.AsNoTracking().OrderBy(e => e.Name).Select(e => e.Name).ToList());
    }

    [Fact]
    public void Explicitly_implemented_member_is_refused()
    {
        using var db = Seed(nameof(Explicitly_implemented_member_is_refused));

        // What it returns isn't known to the query.
        Assert.ThrowsAny<InvalidOperationException>(() => db.Entities.Where(e => ((IRanked)e).Position == 1).ToList());
    }

    private SingleEntityDbContext<Entry> Seed(string name, Action<ModelBuilder>? model = null)
    {
        var collection = database.NewCollection<Entry>(name);
        SingleEntityDbContext<Entry> Create()
            => SingleEntityDbContext.Create(
                collection,
                modelBuilderAction: mb =>
                {
                    mb.Entity<Entry>().OwnsOne(e => e.Home);
                    model?.Invoke(mb);
                },
                optionsBuilderAction: b =>
                {
                    b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                    new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
                });

        using (var db = Create())
        {
            db.Entities.AddRange(
                new Entry { Name = "a", Rank = 1, Place = 1, IsRemoved = true, Home = new Place { City = "Rome" } },
                new Entry { Name = "b", Rank = 2, Place = 2, Home = new Place { City = "Oslo" } },
                new Entry { Name = "c", Rank = 3, Place = 3, Home = new Place { City = "Bonn" } });
            db.SaveChanges();
        }

        return Create();
    }
}
