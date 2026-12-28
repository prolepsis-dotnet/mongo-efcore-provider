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

/// <summary>
/// Conditions on the elements of an owned collection that <c>$elemMatch</c> can't express: two fields of the element,
/// a computed value, a cast. Every result is compared with LINQ to Objects over the same rows.
/// </summary>
public class NativeElementConditionTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Blog
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public int Value { get; set; }
        public int OtherValue { get; set; }
        public int? MaybeValue { get; set; }
        public List<Post> Posts { get; set; } = [];
    }

    public class Post
    {
        public int Rank { get; set; }
        public int Other { get; set; }
        public int? Maybe { get; set; }
        public int? Perhaps { get; set; }
        public double Weight { get; set; }
        public string Heading { get; set; } = "";
        public string Nick { get; set; } = "";
        public bool Flag { get; set; }
        public List<Comment> Comments { get; set; } = [];
    }

    public class Comment
    {
        public int Age { get; set; }
        public int Limit { get; set; }
    }

    private static readonly Action<ModelBuilder> Model = mb => mb.Entity<Blog>().OwnsMany(
        b => b.Posts, p =>
        {
            p.Property(x => x.Flag).HasConversion(v => v ? "Y" : "N", v => v == "Y");
            p.OwnsMany(x => x.Comments);
        });

    private enum Array
    {
        Stored,
        Null,
        Missing
    }

    // Stored: how the Posts array is written. OmitNulls: a null member is left out instead of written as null.
    private static readonly (Blog Blog, Array Posts, bool OmitNulls)[] Rows =
    [
        (Row("above", 9, 1, 3, P(9, 1, 5, 3, 9.9, "abc", "ab", true, (5, 3)), P(7, 2, 4, 4, 8.1, "xyz", "q", true)), Array.Stored, false),
        (Row("mixed", 1, 5, null, P(9, 1, 2, 3, 2.5, "ab", "ab", false, (1, 3), (9, 3)), P(1, 5, 3, null, 7.5, "b", "ab", true)), Array.Stored, false),
        (Row("equal", 4, 4, 4, P(4, 4, 4, 4, 4.9, "same", "same", false, (4, 4))), Array.Stored, false),
        (Row("nulls", 6, 2, null, P(6, 2, null, null, 6.0, "n", "m", false), P(6, 2, null, 3, 1.0, "n", "n", true)), Array.Stored, false),
        (Row("missing", 6, 2, null, P(6, 2, null, null, 6.0, "n", "m", false), P(6, 2, 3, null, 1.0, "n", "n", true)), Array.Stored, true),
        (Row("empty", 0, 0, null), Array.Stored, false),
        (Row("nullposts", 3, 9, null), Array.Null, false),
        (Row("noposts", 9, 3, null), Array.Missing, true)
    ];

    // Not readonly, so that EF sends it as a query parameter.
    private static int _limit = 1;

    private static readonly Dictionary<string, Expression<Func<Blog, bool>>> Predicates = new()
    {
        ["All field > field"] = b => b.Posts.All(p => p.Rank > p.Other),
        ["Any field > field"] = b => b.Posts.Any(p => p.Rank > p.Other),
        ["not All field > field"] = b => !b.Posts.All(p => p.Rank > p.Other),
        ["not Any field > field"] = b => !b.Posts.Any(p => p.Rank > p.Other),
        ["All field == field"] = b => b.Posts.All(p => p.Rank == p.Other),
        ["Any field != field"] = b => b.Posts.Any(p => p.Rank != p.Other),
        ["All computed"] = b => b.Posts.All(p => p.Rank + 1 > 5),
        ["Any computed"] = b => b.Posts.Any(p => p.Rank + 1 > 5),
        ["not All computed"] = b => !b.Posts.All(p => p.Rank + 1 > 5),
        ["Any computed from two fields"] = b => b.Posts.Any(p => p.Rank - p.Other > 3),
        ["Any cast"] = b => b.Posts.Any(p => (int)p.Weight > p.Rank),
        ["All cast"] = b => b.Posts.All(p => (int)p.Weight >= p.Rank),
        ["All nullable > nullable"] = b => b.Posts.All(p => p.Maybe > p.Perhaps),
        ["Any nullable > nullable"] = b => b.Posts.Any(p => p.Maybe > p.Perhaps),
        ["Any nullable < nullable"] = b => b.Posts.Any(p => p.Maybe < p.Perhaps),
        ["All not nullable > nullable"] = b => b.Posts.All(p => !(p.Maybe > p.Perhaps)),
        ["not Any nullable > nullable"] = b => !b.Posts.Any(p => p.Maybe > p.Perhaps),
        ["All nullable == nullable"] = b => b.Posts.All(p => p.Maybe == p.Perhaps),
        ["Any nullable != nullable"] = b => b.Posts.Any(p => p.Maybe != p.Perhaps),
        ["All nullable + 1 > 3"] = b => b.Posts.All(p => p.Maybe + 1 > 3),
        ["Any nullable < field"] = b => b.Posts.Any(p => p.Maybe < p.Rank),
        ["All nullable <= field"] = b => b.Posts.All(p => p.Maybe <= p.Rank),
        ["All constant and field > field"] = b => b.Posts.All(p => p.Rank > 3 && p.Rank > p.Other),
        ["Any null or field > field"] = b => b.Posts.Any(p => p.Maybe == null || p.Rank > p.Other),
        ["Any StartsWith a field"] = b => b.Posts.Any(p => p.Heading.StartsWith(p.Nick)),
        ["not count > parameter"] = b => !(b.Posts.Count > _limit),
        ["Any count > parameter"] = b => b.Posts.Any(p => p.Comments.Count > _limit),
        ["All not count > parameter"] = b => b.Posts.All(p => !(p.Comments.Count > _limit)),
        ["Any Any field > field"] = b => b.Posts.Any(p => p.Comments.Any(c => c.Age > c.Limit)),
        ["All All field > field"] = b => b.Posts.All(p => p.Comments.All(c => c.Age > c.Limit)),
        ["All not converted bool"] = b => b.Posts.All(p => !p.Flag),
        ["Count not converted bool"] = b => b.Posts.Count(p => !p.Flag) == 1,
        ["Count field > field"] = b => b.Posts.Count(p => p.Rank > p.Other) == 2,
        ["Count nullable > nullable"] = b => b.Posts.Count(p => p.Maybe > p.Perhaps) == 0,
        ["Any computed with parameter"] = b => b.Posts.Any(p => p.Rank + _limit > p.Other),
        ["All field > field or parameter"] = b => b.Posts.All(p => p.Rank > p.Other || _limit > 0),
        ["not Any field > field or parameter"] = b => !b.Posts.Any(p => p.Rank > p.Other || _limit < 0),
        ["Any not converted bool and computed"] = b => b.Posts.Any(p => !p.Flag && p.Rank + 1 > 5),
        ["All field == field strings"] = b => b.Posts.All(p => p.Heading == p.Nick),
        ["not Any string field == field"] = b => !b.Posts.Any(p => p.Heading == p.Nick),
        ["Any Contains a field"] = b => b.Posts.Any(p => p.Heading.Contains(p.Nick)),
        ["All not EndsWith a field"] = b => b.Posts.All(p => !p.Heading.EndsWith(p.Nick)),
        ["Any length"] = b => b.Posts.Any(p => p.Heading.Length + 1 > p.Rank),
        ["All modulo of two fields"] = b => b.Posts.All(p => p.Rank % (p.Other + 1) == 1),
        ["Any count plus field"] = b => b.Posts.Any(p => p.Comments.Count + p.Other > 3),
        ["Any element and owner"] = b => b.Posts.Any(p => p.Rank > p.Other && p.Rank > b.OtherValue)
    };

    public static TheoryData<string> Names => [.. Predicates.Keys];

    [Theory, MemberData(nameof(Names))]
    public void Filters_like_linq_to_objects(string name)
    {
        var predicate = Predicates[name];
        using var db = Seed(name);

        var expected = Rows.Select(r => r.Blog).Where(predicate.Compile()).Select(b => b.Title).OrderBy(t => t).ToList();
        var actual = db.Entities.AsNoTracking().Where(predicate).Select(b => b.Title).AsEnumerable().OrderBy(t => t).ToList();

        Assert.Equal(expected, actual);
    }

    private static readonly Dictionary<string, Expression<Func<Blog, bool>>> RootPredicates = new()
    {
        ["field > field"] = e => e.Value > e.OtherValue,
        ["field == field"] = e => e.Value == e.OtherValue,
        ["computed"] = e => e.Value + 1 > 5,
        ["nullable > field"] = e => e.MaybeValue > e.OtherValue,
        ["nullable <= field"] = e => e.MaybeValue <= e.Value,
        ["computed and field > field"] = e => e.Value + 1 > 5 && e.Value > e.OtherValue,
        ["element condition"] = e => e.Posts.Any(p => p.Rank > p.Other)
    };

    public static TheoryData<string> RootNames => [.. RootPredicates.Keys];

    [Theory, MemberData(nameof(RootNames))]
    public void All_over_the_query_answers_like_linq_to_objects(string name)
    {
        var predicate = RootPredicates[name];
        using var db = Seed("root " + name);

        // One row at a time, so that each row's answer is seen.
        foreach (var (blog, _, _) in Rows)
        {
            var expected = predicate.Compile()(blog);
            var actual = db.Entities.AsNoTracking().Where(e => e.Title == blog.Title).All(predicate);

            Assert.True(expected == actual, $"{blog.Title}: expected {expected}");
        }
    }

    private SingleEntityDbContext<Blog> Seed(string name)
    {
        var index = Predicates.Keys.Concat(RootPredicates.Keys.Select(k => "root " + k)).ToList().IndexOf(name);
        var collection = database.NewCollection<Blog>("ElementCondition" + index);
        collection.Insert(Rows.Select(r => Document(r.Blog, r.Posts, r.OmitNulls)).ToArray());

        return SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: Model,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(MongoQueryProvider.NativeOnly);
            });
    }

    private static Blog Row(string title, int value, int otherValue, int? maybeValue, params Post[] posts)
        => new()
        {
            Id = ObjectId.GenerateNewId(),
            Title = title,
            Value = value,
            OtherValue = otherValue,
            MaybeValue = maybeValue,
            Posts = posts.ToList()
        };

    private static Post P(
        int rank, int other, int? maybe, int? perhaps, double weight, string heading, string nick, bool flag,
        params (int Age, int Limit)[] comments)
        => new()
        {
            Rank = rank,
            Other = other,
            Maybe = maybe,
            Perhaps = perhaps,
            Weight = weight,
            Heading = heading,
            Nick = nick,
            Flag = flag,
            Comments = comments.Select(c => new Comment { Age = c.Age, Limit = c.Limit }).ToList()
        };

    private static BsonDocument Document(Blog blog, Array posts, bool omitNulls)
    {
        var document = new BsonDocument
        {
            { "_id", blog.Id }, { "Title", blog.Title }, { "Value", blog.Value }, { "OtherValue", blog.OtherValue }
        };
        AddNullable(document, "MaybeValue", blog.MaybeValue, omitNulls);
        if (posts == Array.Null)
            document.Add("Posts", BsonNull.Value);
        else if (posts == Array.Stored)
            document.Add("Posts", new BsonArray(blog.Posts.Select((p, i) => Element(p, i, omitNulls))));

        return document;
    }

    private static BsonDocument Element(Post post, int index, bool omitNulls)
    {
        var element = new BsonDocument
        {
            { "Rank", post.Rank },
            { "Other", post.Other },
            { "Weight", post.Weight },
            { "Heading", post.Heading },
            { "Nick", post.Nick },
            { "Flag", post.Flag ? "Y" : "N" },
            { "Comments", new BsonArray(post.Comments.Select(c => new BsonDocument { { "Age", c.Age }, { "Limit", c.Limit } })) }
        };
        AddNullable(element, "Maybe", post.Maybe, omitNulls);
        AddNullable(element, "Perhaps", post.Perhaps, omitNulls);
        return element;
    }

    private static void AddNullable(BsonDocument document, string name, int? value, bool omitNulls)
    {
        if (value != null)
            document.Add(name, value.Value);
        else if (!omitNulls)
            document.Add(name, BsonNull.Value);
    }
}
