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
using System.Linq;
using System.Linq.Expressions;
using MongoDB.Whippet;

namespace MongoDB.EntityFrameworkCore.UnitTests;

public class CheckTests
{
    [Fact]
    public void NotEmptyButCanBeNull_returns_null_for_null()
    {
        Assert.Null(Check.NotEmptyButCanBeNull(null));
    }

    [Fact]
    public void NotEmptyButCanBeNull_returns_value_for_non_empty()
    {
        Assert.Equal("hello", Check.NotEmptyButCanBeNull("hello"));
    }

    [Fact]
    public void NotEmptyButCanBeNull_throws_for_empty_string()
    {
        Assert.Throws<ArgumentException>(() => Check.NotEmptyButCanBeNull(""));
    }

    private class Item
    {
        public int Id { get; set; }
    }

    [Fact]
    public void IsEfQueryProvider_accepts_a_DbSet()
    {
        using var db = SingleEntityDbContext.Create<Item>();

        Check.IsEfQueryProvider(db.Entities.Where(i => i.Id > 1));
    }

    [Fact]
    public void IsEfQueryProvider_names_the_driver_for_a_queryable_of_the_driver()
    {
        var source = new MongoClient("mongodb://localhost:27017").GetDatabase("UnitTests").GetCollection<Item>("items").AsQueryable();

        var message = Assert.Throws<ArgumentException>(() => Check.IsEfQueryProvider(source)).Message;

        Assert.Contains("came directly from the MongoDB driver", message);
        Assert.Contains(nameof(IsEfQueryProvider_names_the_driver_for_a_queryable_of_the_driver), message);
    }

    [Fact]
    public void IsEfQueryProvider_says_that_another_queryable_is_not_of_MongoDB()
    {
        var message = Assert.Throws<ArgumentException>(() => Check.IsEfQueryProvider(Array.Empty<Item>().AsQueryable())).Message;

        Assert.Contains("came from a non-MongoDB LINQ implementation", message);
    }

    [Fact]
    public void IsEfQueryProvider_says_that_a_queryable_without_a_provider_is_not_of_MongoDB()
    {
        var message = Assert.Throws<ArgumentException>(() => Check.IsEfQueryProvider(new QueryableWithoutProvider())).Message;

        Assert.Contains("came from a non-MongoDB LINQ implementation", message);
    }

    // As a mocked DbSet can be.
    private class QueryableWithoutProvider : IQueryable
    {
        public Type ElementType => typeof(Item);
        public Expression Expression => Expression.Empty();
        public IQueryProvider Provider => null!;
        public IEnumerator GetEnumerator() => Array.Empty<Item>().GetEnumerator();
    }
}
