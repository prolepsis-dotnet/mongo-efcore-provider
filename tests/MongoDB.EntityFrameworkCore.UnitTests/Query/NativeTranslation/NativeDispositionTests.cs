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
        bool hasUnboundVectorSearch = false)
        => MongoShapedQueryCompilingExpressionVisitor.ClassifyNativeDisposition(
            route, isHardDecline, hasUnboundVectorSearch);

    [Fact]
    public void WholeEntity_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.WholeEntity));

    [Fact]
    public void Projection_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.Projection));

    [Fact]
    public void GroupBy_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.GroupBy));

    // ScalarAggregate is native (built by BuildPipeline in VisitProjectedQuery's ScalarAggregate arm). The `|| Route == ScalarAggregate` term at the
    // BuildNativeFactory call site needs a full MongoQueryExpression, so it isn't pinnable here; it's covered
    // by the scalar-cardinality tests under NativeOnly. Don't remove that disjunct on the strength of this test.
    [Fact]
    public void ScalarAggregate_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.ScalarAggregate));

    [Fact]
    public void Fallback_route_is_refused()
        => Assert.Equal(NativeDisposition.Refused, Classify(NativeRoute.Fallback));

    // Silent-drop guard: an unbound VectorSearch must not classify Native, or the lowerer emits no $vectorSearch
    // stage and returns rows in insertion order without error.
    [Fact]
    public void Unbound_vector_search_is_refused_even_when_route_is_native()
        => Assert.Equal(NativeDisposition.Refused, Classify(NativeRoute.WholeEntity, hasUnboundVectorSearch: true));

    // Degenerate at this level (same as WholeEntity_is_native); the real check that bound vector search goes
    // native is NativeVectorSearchTests under MongoQueryProvider.NativeOnly.
    [Fact]
    public void Bound_vector_search_is_native()
        => Assert.Equal(NativeDisposition.Native, Classify(NativeRoute.WholeEntity, hasUnboundVectorSearch: false));

    [Fact]
    public void A_hard_decline_is_one()
        => Assert.Equal(
            NativeDisposition.HardDecline,
            Classify(NativeRoute.Fallback, isHardDecline: true));

    [Fact]
    public void Hard_decline_takes_precedence_over_unbound_vector_search()
        => Assert.Equal(
            NativeDisposition.HardDecline,
            Classify(NativeRoute.Fallback, isHardDecline: true, hasUnboundVectorSearch: true));
}
