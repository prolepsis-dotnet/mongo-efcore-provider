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
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.Visitors;
using Xunit;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

public class NativeDispositionTests
{
    private static NativeDisposition Classify(
        NativeRoute route,
        bool isHardDecline = false,
        bool hasUnboundVectorSearch = false,
        bool hasJoinWithoutLookup = false)
        => MongoShapedQueryCompilingExpressionVisitor.ClassifyNativeDisposition(
            route, isHardDecline, hasUnboundVectorSearch, hasJoinWithoutLookup);

    [Fact]
    public void WholeEntity_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.WholeEntity));

    [Fact]
    public void Projection_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.Projection));

    [Fact]
    public void GroupBy_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.GroupBy));

    // ScalarAggregate is native (built by BuildPipeline in VisitProjectedQuery's ScalarAggregate arm). The `|| Route == ScalarAggregate` term in
    // BuildNativeFactory needs a full MongoQueryExpression, so it isn't pinnable here. Don't remove that disjunct on the
    // strength of this test.
    [Fact]
    public void ScalarAggregate_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.ScalarAggregate));

    [Fact]
    public void NotTranslated_route_is_refused()
        => Assert.Equal(NativeDisposition.Refused, Classify(NativeRoute.NotTranslated));

    // Silent-drop guard: an unbound VectorSearch must not classify Native, or the lowerer emits no $vectorSearch
    // stage and returns rows in insertion order without error.
    [Fact]
    public void Unbound_vector_search_is_refused_even_when_route_is_native()
        => Assert.Equal(NativeDisposition.Refused, Classify(NativeRoute.WholeEntity, hasUnboundVectorSearch: true));

    // Degenerate at this level (same as WholeEntity_is_native); the real check that bound vector search goes
    // native is NativeVectorSearchTests.
    [Fact]
    public void Bound_vector_search_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.WholeEntity, hasUnboundVectorSearch: false));

    [Fact]
    public void A_hard_decline_is_one()
        => Assert.Equal(
            NativeDisposition.HardDecline,
            Classify(NativeRoute.NotTranslated, isHardDecline: true));

    [Fact]
    public void Hard_decline_takes_precedence_over_unbound_vector_search()
        => Assert.Equal(
            NativeDisposition.HardDecline,
            Classify(NativeRoute.NotTranslated, isHardDecline: true, hasUnboundVectorSearch: true));

    // Wrong-rows guard: the pipeline of a join that has no $lookup is that of the query without the join.
    [Theory]
    [InlineData(nameof(NativeRoute.WholeEntity))]
    [InlineData(nameof(NativeRoute.Projection))]
    [InlineData(nameof(NativeRoute.ScalarAggregate))]
    [InlineData(nameof(NativeRoute.GroupBy))]
    public void A_join_without_a_lookup_is_refused_even_when_route_is_native(string route)
        => Assert.Equal(NativeDisposition.Refused, Classify(Enum.Parse<NativeRoute>(route), hasJoinWithoutLookup: true));

    [Fact]
    public void A_query_with_an_inner_collection_is_native_only_once_its_lookup_is_registered()
    {
        using var db = new JoinContext();
        var order = db.Model.FindEntityType(typeof(Order))!;
        var query = new MongoQueryExpression(order) { CapturedExpression = Expression.Constant(0) };
        Assert.Equal(NativeDisposition.Native, MongoShapedQueryCompilingExpressionVisitor.ClassifyNativeDisposition(query));

        query.AddInnerCollection(db.Model.FindEntityType(typeof(Customer))!);
        Assert.Equal(NativeDisposition.Refused, MongoShapedQueryCompilingExpressionVisitor.ClassifyNativeDisposition(query));

        // The lookup of something else, such as a collection Include, is not the join's.
        query.AddLookup(new LookupExpression(order.FindNavigation(nameof(Order.Lines))!));
        Assert.Equal(NativeDisposition.Refused, MongoShapedQueryCompilingExpressionVisitor.ClassifyNativeDisposition(query));

        query.AddLookup(new LookupExpression(order.FindNavigation(nameof(Order.Customer))!, forceUnwind: true));
        Assert.Equal(NativeDisposition.Native, MongoShapedQueryCompilingExpressionVisitor.ClassifyNativeDisposition(query));
    }

    private class Customer
    {
        public int Id { get; set; }
    }

    private class Line
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
    }

    private class Order
    {
        public int Id { get; set; }
        public int CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    private class JoinContext : DbContext
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder.UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    }
}
