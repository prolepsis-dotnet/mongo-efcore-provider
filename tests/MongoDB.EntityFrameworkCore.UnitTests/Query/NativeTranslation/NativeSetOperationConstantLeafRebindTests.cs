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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.Visitors;
using MongoDB.EntityFrameworkCore.UnitTests.TestUtilities;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

/// <summary>
/// <c>MongoQueryableMethodTranslatingExpressionVisitor.TryFindBakedInLeaves</c>: which leaves of the first operand of a set operation are held by
/// its shaper as values, and have to be read from the document instead. Checked on each operand's real translation. (Parameter leaves need EF's
/// funcletizer, which this harness skips; they are covered by the functional tests.)
/// </summary>
public class NativeSetOperationConstantLeafRebindTests
{
    private class Entity
    {
        public int Id { get; set; }
        public int N { get; set; }
    }

    private static (ShapedQueryExpression Shaped, MongoQueryExpression Mongo) Translate(
        Func<IQueryable<Entity>, IQueryable> buildQuery)
    {
        using var db = SingleEntityDbContext.Create<Entity>();
        var query = buildQuery(db.Set<Entity>());

        var compilationContext = db.GetService<IQueryCompilationContextFactory>().Create(async: false);
        var preprocessed = db.GetService<IQueryTranslationPreprocessorFactory>().Create(compilationContext)
            .Process(query.Expression);
        var result = db.GetService<IQueryableMethodTranslatingExpressionVisitorFactory>().Create(compilationContext)
            .Visit(preprocessed);

        var shaped = Assert.IsAssignableFrom<ShapedQueryExpression>(result);
        return (shaped, Assert.IsType<MongoQueryExpression>(shaped.QueryExpression));
    }

    // The aliases to read from the document, or null if one can't be.
    private static string? BakedIn(Func<IQueryable<Entity>, IQueryable> operand)
    {
        var (shaped, mongo) = Translate(operand);
        return MongoQueryableMethodTranslatingExpressionVisitor.TryFindBakedInLeaves(shaped, mongo, out var aliases)
            ? string.Join(",", aliases)
            : null;
    }

    private static MongoExpression SingleLeaf(Func<IQueryable<Entity>, IQueryable> operand)
        => Assert.Single(Translate(operand).Mongo.Select.Projection).Expression;

    [Fact]
    public void Bare_constants()
    {
        Assert.IsType<MongoConstantExpression>(SingleLeaf(q => q.Select(x => 8)));

        Assert.Equal("_v", BakedIn(q => q.Select(x => 8)));
        Assert.Equal("_v", BakedIn(q => q.Select(x => 8L)));
        Assert.Equal("_v", BakedIn(q => q.Select(x => 0.5)));
        Assert.Equal("_v", BakedIn(q => q.Select(x => true)));
        Assert.Equal("_v", BakedIn(q => q.Select(x => "A")));
        Assert.Equal("_v", BakedIn(q => q.Select(x => (string?)null)));
        Assert.Equal("_v", BakedIn(q => SelectConstant(q, 1.5m)));
        Assert.Equal("_v", BakedIn(q => q.Select(x => 8).Distinct()));
    }

    // The shaper of a group's result reads a constant from the document.
    [Fact]
    public void Grouped_constant_result()
    {
        Assert.IsType<MongoConstantExpression>(SingleLeaf(q => q.GroupBy(x => x.N).Select(g => 8)));

        Assert.Equal("", BakedIn(q => q.GroupBy(x => x.N).Select(g => 8)));
        Assert.Equal("", BakedIn(q => q.GroupBy(x => x.N).Select(g => new { A = 8, C = g.Count() })));
    }

    [Fact]
    public void Leaves_that_read_the_row()
    {
        Assert.Equal("", BakedIn(q => q.Select(x => x.N + 1)));
        Assert.Equal("", BakedIn(q => q.Select(x => x.Id)));
    }

    // This harness skips EF's funcletizer, so a constant of a non-literal type is built as a ConstantExpression here.
    private static IQueryable SelectConstant<T>(IQueryable<Entity> q, T value)
    {
        var x = Expression.Parameter(typeof(Entity), "x");
        return q.Select(Expression.Lambda<Func<Entity, T>>(Expression.Constant(value, typeof(T)), x));
    }

    // The leaf renders (it is a server-side `$literal`), but the value read back would differ from the C# constant.
    [Fact]
    public void Bare_DateTime_constant_is_refused()
    {
        Assert.IsType<MongoConstantExpression>(SingleLeaf(q => SelectConstant(q, new DateTime(2020, 1, 1))));
        Assert.Null(BakedIn(q => SelectConstant(q, new DateTime(2020, 1, 1))));
    }

    [Fact]
    public void Constants_inside_a_construction()
    {
        Assert.Equal("A", BakedIn(q => q.Select(x => new { A = 8 })));
        Assert.Equal("A", BakedIn(q => q.Select(x => new { A = 8, x.N })));
        Assert.Equal("A,B", BakedIn(q => q.Select(x => new { A = 8, x.N, B = "b" }).Distinct()));
    }

    // Two operands that make equal strings from different arguments would not be equal as documents.
    [Fact]
    public void String_constructor_with_a_constant_first_argument_is_refused()
    {
        var projection = Translate(q => q.Select(x => new string('a', x.N))).Mongo.Select.Projection;
        Assert.Equal(2, projection.Count);
        Assert.IsType<MongoConstantExpression>(projection[0].Expression);

        Assert.Null(BakedIn(q => q.Select(x => new string('a', x.N))));
    }
}
