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
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using MongoDB.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

/// <summary>
/// <see cref="NativeProjectionBinder.TryPopulateNativeProjection"/>'s bare-selector-body arm. Asserts the derived
/// alias and its tier, not just the admit/decline boolean — a boolean-only check stays green with a wrong alias.
/// </summary>
public class NativeProjectionBinderBareBodyTests
{
    private class Order
    {
        public ObjectId Id { get; set; }
        public string Country { get; set; } = "";
        public int Amount { get; set; }
        public double Weight { get; set; }
        public int Age { get; set; }
        public double Score { get; set; }
        public int? Rank { get; set; }
        public List<string> Tags { get; set; } = null!;
        public Address Address { get; set; } = null!;
        public List<Line> Lines { get; set; } = null!;
    }

    private class Address
    {
        public string City { get; set; } = "";

        // The only dotted array path in this fixture ("Address.Notes"), which IsBareSizeLeafOfKnownArray declines.
        public List<Note> Notes { get; set; } = null!;
    }

    private class Note
    {
        public string Text { get; set; } = "";
    }

    private class Line
    {
        public int Quantity { get; set; }
    }

    /// <summary>
    /// Like <see cref="Order"/>, but the owned collection is an <see cref="ISet{T}"/>, which <c>List&lt;Line&gt;</c>
    /// is not assignable to, so <c>TryCreateEmptyCollection</c> declines it. The only fixture that exercises that
    /// decline side.
    /// </summary>
    private class SetOrder
    {
        public ObjectId Id { get; set; }
        public string Country { get; set; } = "";
        public ISet<Line> Lines { get; set; } = new HashSet<Line>();
    }

    private static readonly Action<ModelBuilder> Model = mb =>
    {
        mb.Entity<Order>().OwnsOne(o => o.Address, a => a.OwnsMany(x => x.Notes));
        mb.Entity<Order>().OwnsMany(o => o.Lines);
    };

    private static readonly Action<ModelBuilder> SetModel = mb => mb.Entity<SetOrder>().OwnsMany(o => o.Lines);

    private static MongoQueryExpression TestQuery()
    {
        using var db = SingleEntityDbContext.Create<Order>(Model);
        return new MongoQueryExpression(db.Model.FindEntityType(typeof(Order))!);
    }

    private static MongoQueryExpression TestSetQuery()
    {
        using var db = SingleEntityDbContext.Create<SetOrder>(SetModel);
        return new MongoQueryExpression(db.Model.FindEntityType(typeof(SetOrder))!);
    }

    [Fact]
    public void Bare_top_level_scalar_is_admitted_with_the_element_name_as_the_alias()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, string>> selector = o => o.Country;

        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("Country", projection.Alias);
        Assert.Equal("Country", Assert.IsType<MongoFieldExpression>(projection.Expression).ElementName);

        // Registered under the bare sentinel key, which every alias-reading site consults: a bare body's
        // ProjectionMember has no last member to derive a name from.
        Assert.True(mongoQ.Select.IsBareProjection);
        Assert.True(mongoQ.Select.TryGetProjectionAlias(null, out var alias));
        Assert.Equal("Country", alias);
        Assert.Equal(NativeRoute.Projection, mongoQ.Select.Route);
    }

    [Fact]
    public void Bare_single_property_primary_key_is_admitted_with_the_underscore_id_alias()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, ObjectId>> selector = o => o.Id;

        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        // A root PK is stored at "_id", and tier 1's alias is the path, so the alias is "_id" — which lets
        // RenderProject suppress its default `_id : 0` exclusion instead of emitting a malformed mix.
        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_id", projection.Alias);
        Assert.True(mongoQ.Select.TryGetProjectionAlias(null, out var alias));
        Assert.Equal("_id", alias);
    }

    [Fact]
    public void Bare_primitive_collection_property_is_admitted_with_the_element_name_as_the_alias()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, List<string>>> selector = o => o.Tags;

        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        // A primitive collection is a mapped property, so it resolves to a MongoFieldExpression, not the
        // owned-array branch.
        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("Tags", projection.Alias);
        Assert.IsType<MongoFieldExpression>(projection.Expression);
    }

    [Fact]
    public void Bare_owned_hop_scalar_is_admitted_under_the_reserved_alias_and_the_synthetic_tier()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, string>> selector = o => o.Address.City;

        // The leaf resolves to the dotted path "Address.City". A dotted alias is read back as a literal key while
        // `$project: {"Address.City": …}` renders nested output, so tier 1 declines it; tier 2 stages it under the
        // driver's own bare alias `_v` (gate 1f), which the un-stripped fallback push-down also writes.
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.Equal("Address.City", Assert.IsType<MongoFieldExpression>(projection.Expression).ElementName);
        Assert.True(mongoQ.Select.IsBareProjection);
        Assert.Equal("_v", mongoQ.Select.ResolveProjectionAlias(null));
    }

    // Tier 2: a computed bare leaf under the reserved `_v` alias. The tier is asserted, not just the alias: the
    // late-fallback strip is tier-conditional (it must not fire for Synthetic, whose `_v` is what the driver's bare
    // push-down writes), so a DocumentPath regression would silently read a missing element.

    [Fact]
    public void Bare_arithmetic_leaf_is_admitted_under_the_reserved_alias_and_the_synthetic_tier()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, int>> selector = o => o.Amount * 2;

        // Not a relaxation of tier 1: `_v` is still not whole-document readable, which is why the strip must not
        // fire for it.
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.Equal(
            MongoBinaryOperator.Multiply,
            Assert.IsType<MongoBinaryExpression>(projection.Expression).Operator);

        Assert.True(mongoQ.Select.IsBareProjection);
        Assert.True(mongoQ.Select.TryGetProjectionAlias(null, out var alias));
        Assert.Equal("_v", alias);
        Assert.Equal("_v", mongoQ.Select.ResolveProjectionAlias(null));
        Assert.Equal(NativeRoute.Projection, mongoQ.Select.Route);
    }

    [Fact]
    public void Bare_cast_leaf_is_admitted_under_the_reserved_alias_and_the_synthetic_tier()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, int>> selector = o => (int)o.Weight;

        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.IsType<MongoConvertExpression>(projection.Expression);
        Assert.Equal("_v", mongoQ.Select.ResolveProjectionAlias(null));
    }

    [Fact]
    public void Bare_widening_cast_leaf_is_admitted_as_a_document_path_leaf()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, long>> selector = o => (long)o.Amount;

        // TranslateOperand unwraps a widening conversion, so the leaf is a plain MongoFieldExpression and gets
        // DocumentPath tier with the field's own alias ("Amount"), not "_v". The BSON readers widen the stored
        // value to long. End-to-end: NativeCastTests.Widening_cast_bare_projection_leaf_goes_native.
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("Amount", projection.Alias);
        Assert.IsType<MongoFieldExpression>(projection.Expression);
    }

    [Fact]
    public void Bare_constant_leaf_is_admitted_under_the_reserved_synthetic_alias()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, int>> selector = _ => 0;

        // The constant/parameter arm admits unconditionally. A bare falsy constant in $project would read as an
        // exclusion flag, so RenderProject $literal-wraps it. End-to-end:
        // NativeComputedBareProjectionTests.Bare_constant_leaf_now_goes_native_via_the_project_literal_wrap.
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.IsType<MongoConstantExpression>(projection.Expression);
        Assert.Equal("_v", mongoQ.Select.ResolveProjectionAlias(null));
    }

    [Fact]
    public void Bare_comparison_leaf_is_admitted_under_the_reserved_synthetic_alias()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, bool>> selector = o => o.Amount > 2;

        // Renders as an operator document ({ $gt: [...] }), never a bare flag value.
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.Equal(
            MongoBinaryOperator.GreaterThan,
            Assert.IsType<MongoBinaryExpression>(projection.Expression).Operator);
        Assert.Equal("_v", mongoQ.Select.ResolveProjectionAlias(null));
        Assert.Equal(NativeRoute.Projection, mongoQ.Select.Route);
    }

    [Fact]
    public void Bare_lifted_relational_comparison_leaf_is_declined()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, bool>> selector = o => o.Rank < 2;

        // .NET answers false for null < 2; aggregation $lt orders null/missing below every number and answers true.
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        Assert.Empty(mongoQ.Select.Projection);
        Assert.False(mongoQ.Select.IsBareProjection);
    }

    [Fact]
    public void Bare_string_predicate_leaf_is_admitted_under_the_reserved_synthetic_alias()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, bool>> selector = o => o.Country.StartsWith("a");

        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.Equal(MongoRegexKind.StartsWith, Assert.IsType<MongoRegexExpression>(projection.Expression).Kind);
        Assert.True(mongoQ.Select.TryGetProjectionAlias(null, out var alias));
        Assert.Equal("_v", alias);
        Assert.Equal("_v", mongoQ.Select.ResolveProjectionAlias(null));
        Assert.Equal(NativeRoute.Projection, mongoQ.Select.Route);
    }

    [Fact]
    public void Bare_negated_string_predicate_leaf_is_admitted_as_a_self_negated_regex()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, bool>> selector = o => !o.Country.Contains("a");

        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.True(Assert.IsType<MongoRegexExpression>(projection.Expression).Negated);
    }

    [Fact]
    public void Bare_string_Length_leaf_is_admitted_under_the_reserved_synthetic_alias()
    {
        var mongoQ = TestQuery();
        // Nullable: reads a null string's length as null, so no throw-on-null flag (contrast the next test).
        Expression<Func<Order, int?>> selector = o => o.Country.Length;

        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.IsType<MongoStringLengthExpression>(projection.Expression);
        Assert.False(projection.ThrowsOnNull);
        Assert.True(mongoQ.Select.TryGetProjectionAlias(null, out var alias));
        Assert.Equal("_v", alias);
        Assert.Equal("_v", mongoQ.Select.ResolveProjectionAlias(null));
        Assert.Equal(NativeRoute.Projection, mongoQ.Select.Route);
    }

    // A non-nullable Length over a possibly-null string is admitted flagged ThrowsOnNull: the read side reads it as
    // int? and throws EF's "Nullable object must have a value." on null, rather than reading 0 (pinned end-to-end by
    // NativeMaterializerNullabilityTests).
    [Fact]
    public void Bare_non_nullable_string_Length_leaf_over_a_possibly_null_string_is_flagged_throws_on_null()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, int>> selector = o => o.Country.Length;

        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.IsType<MongoStringLengthExpression>(projection.Expression);
        Assert.True(projection.ThrowsOnNull);
        Assert.Equal(projection, mongoQ.Select.FindThrowOnNullProjection("_v", out _));
    }

    // One walker classifies both "may be null" and "may absorb the null": a Math.Max nested under arithmetic still
    // declines (its $max answers the other operand for a null Length, where EF throws), while the same arithmetic over
    // a bare Length is flagged ThrowsOnNull.
    [Fact]
    public void Null_absorbing_math_nested_under_arithmetic_declines_while_plain_arithmetic_is_flagged()
    {
        Expression<Func<Order, int>> absorbing = o => Math.Max(o.Country.Length, 1) + 1;
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(TestQuery(), absorbing));

        Expression<Func<Order, int>> absorbingInBranch = o => o.Country == "x" ? 0 : Math.Min(o.Country.Length, 3);
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(TestQuery(), absorbingInBranch));

        var mongoQ = TestQuery();
        Expression<Func<Order, int>> propagating = o => Math.Abs(o.Country.Length) + 1;
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, propagating));
        Assert.True(Assert.Single(mongoQ.Select.Projection).ThrowsOnNull);
    }

    [Fact]
    public void Bare_collection_count_leaf_is_admitted_under_the_reserved_alias_and_the_synthetic_tier()
    {
        var mongoQ = TestQuery();

        // The lowered spelling EF's nav-expansion produces (Queryable.Count over AsQueryable over EF.Property):
        // arm 1a asks the null-coalescing rewrite's own matcher, which only recognizes this form. A source-spelled
        // `o => o.Lines.Count` still translates to MongoSizeExpression but never reaches the rewrite at runtime.
        Expression<Func<Order, int>> selector = o => EF.Property<List<Line>>(o, "Lines").AsQueryable().Count();

        // A bare `$size` over a missing/null array aborts the aggregate on a late fallback under Native. It is
        // admitted only because NullCoalesceSyntheticBareCountBody rewrites the pushed-down body to its `$ifNull`
        // form, so the driver's push-down renders the same MQL as native (pinned end-to-end by
        // NativeComputedBareProjectionTests). Gate 1a skips the subtree check because the rewrite reaches exactly
        // a body that is the count; a count nested under arithmetic or a cast stays declined (tests below).
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.IsType<MongoSizeExpression>(projection.Expression);

        Assert.True(mongoQ.Select.IsBareProjection);
        Assert.Equal("_v", mongoQ.Select.ResolveProjectionAlias(null));
    }

    [Fact]
    public void Bare_FILTERED_collection_count_leaf_is_admitted_too()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, int>> selector = o => o.Lines.Count(l => l.Quantity > 0);

        // MongoFilteredSizeExpression is a separate node kind, so gate 1a must name it. No rewrite needed: the
        // driver renders a filtered count as `{$sum: {$map: …}}`, and $map over a missing/null array yields
        // missing instead of aborting. Pinned by
        // NativeComputedBareProjectionTests.Bare_filtered_count_leaf_goes_native_for_every_array_state.
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("_v", projection.Alias);
        Assert.IsType<MongoFilteredSizeExpression>(projection.Expression);
        Assert.Equal("_v", mongoQ.Select.ResolveProjectionAlias(null));
    }

    [Fact]
    public void Bare_collection_count_leaf_through_an_owned_reference_HOP_is_admitted_only_if_it_runs_natively()
    {
        var mongoQ = TestQuery();
        mongoQ.AllowsComputedLeafBesideDocument = false;

        // Lowered spelling so the hop is declined by the rewrite matcher's IsNavigationOnParameter check (receiver
        // is `o.Address`) rather than at its first test.
        Expression<Func<Order, int>> selector =
            o => EF.Property<List<Note>>(o.Address, "Notes").AsQueryable().Count();

        // Gate 1a's node-kind test admits this MongoSizeExpression; IsBareSizeLeafOfKnownArray declines it via the
        // rewrite's matcher, which accepts only a navigation on the selector parameter. Admitting it would commit
        // a projection the rewrite can't coalesce, and the driver's un-stripped push-down would abort on a
        // missing/null array. End-to-end:
        // NativeComputedBareProjectionTests.Bare_count_leaf_through_an_owned_reference_HOP_reads_a_missing_array_as_empty.
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        Assert.Empty(mongoQ.Select.Projection);
        Assert.False(mongoQ.Select.IsBareProjection);

        // The native pipeline reads a missing array as an empty one.
        var native = TestQuery();
        native.AllowsComputedLeafBesideDocument = true;
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(native, selector));
        Assert.Single(native.Select.Projection);
        Assert.True(native.Select.IsBareProjection);
        Assert.False(mongoQ.Select.IsBareProjection);
    }

    [Fact]
    public void Bare_FILTERED_collection_count_leaf_through_an_owned_reference_HOP_is_admitted_only_if_it_runs_natively()
    {
        var mongoQ = TestQuery();
        mongoQ.AllowsComputedLeafBesideDocument = false;
        Expression<Func<Order, int>> selector = o => o.Address.Notes.Count(n => n.Text == "x");

        // Held to the same dotted-path rule for uniformity, although $map would tolerate a missing array: one rule
        // over both size kinds is easier to verify. Pinned so widening it is deliberate.
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        Assert.Empty(mongoQ.Select.Projection);
        Assert.False(mongoQ.Select.IsBareProjection);

        // The native pipeline reads a missing array as an empty one.
        var native = TestQuery();
        native.AllowsComputedLeafBesideDocument = true;
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(native, selector));
        Assert.Single(native.Select.Projection);
        Assert.True(native.Select.IsBareProjection);
    }

    [Fact]
    public void Bare_collection_count_leaf_over_a_navigation_type_the_rewrite_cannot_build_an_empty_for_is_admitted_only_if_it_runs_natively()
    {
        // A non-dotted path ("Lines"), but List<Line> is not assignable to ISet<Line>, so the rewrite can't build
        // the `??` substitute and the driver's push-down would render a bare {"$size": "$Lines"} that aborts on a
        // missing/null array. IsBareSizeLeafOfKnownArray calls the rewrite's own matcher, so the gate knows every
        // dimension the rewrite does. End-to-end:
        // NativeComputedBareProjectionTests.Set_typed_collection_navigation_bare_count_reads_a_missing_array_as_empty.
        var mongoQ = TestSetQuery();
        mongoQ.AllowsComputedLeafBesideDocument = false;
        Expression<Func<SetOrder, int>> selector =
            o => EF.Property<ISet<Line>>(o, "Lines").AsQueryable().Count();

        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        Assert.Empty(mongoQ.Select.Projection);
        Assert.False(mongoQ.Select.IsBareProjection);

        // The native pipeline reads a missing array as an empty one.
        var native = TestSetQuery();
        native.AllowsComputedLeafBesideDocument = true;
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(native, selector));
        Assert.Single(native.Select.Projection);
        Assert.True(native.Select.IsBareProjection);
        Assert.False(mongoQ.Select.IsBareProjection);

        // Control on the same model: a plain bare leaf still binds, so the decline isn't a broken fixture.
        var control = TestSetQuery();
        Expression<Func<SetOrder, string>> plain = o => o.Country;
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(control, plain));
        Assert.Equal("Country", Assert.Single(control.Select.Projection).Alias);
    }

    [Fact]
    public void Bare_arithmetic_OVER_a_collection_count_is_admitted_only_if_it_runs_natively()
    {
        var mongoQ = TestQuery();
        mongoQ.AllowsComputedLeafBesideDocument = false;
        Expression<Func<Order, int>> selector = o => o.Lines.Count * 2;

        // The top node is arithmetic, so gate 1 admits it, but its operand is a MongoSizeExpression: the driver's
        // push-down renders a bare `$size` that aborts on a missing/null array (late decline under Native, or
        // DriverLinq). End-to-end:
        // NativeComputedBareProjectionTests.Bare_arithmetic_over_a_collection_count_reads_a_missing_array_as_empty.
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        Assert.Empty(mongoQ.Select.Projection);
        Assert.False(mongoQ.Select.IsBareProjection);

        // The native pipeline reads a missing array as an empty one.
        var native = TestQuery();
        native.AllowsComputedLeafBesideDocument = true;
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(native, selector));
        Assert.Single(native.Select.Projection);
        Assert.True(native.Select.IsBareProjection);
    }

    [Fact]
    public void Bare_cast_OVER_a_collection_count_is_admitted_only_if_it_runs_natively()
    {
        var mongoQ = TestQuery();
        mongoQ.AllowsComputedLeafBesideDocument = false;
        Expression<Func<Order, long>> selector = o => (long)(o.Lines.Count / 2.0);

        // Same hole through the cast arm; gate 1 has two admitting shapes and both need the subtree check. The
        // `/ 2.0` forces a narrowing MongoConvertExpression (a widening cast is unwrapped to a plain field).
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        Assert.Empty(mongoQ.Select.Projection);
        Assert.False(mongoQ.Select.IsBareProjection);

        // The native pipeline reads a missing array as an empty one.
        var native = TestQuery();
        native.AllowsComputedLeafBesideDocument = true;
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(native, selector));
        Assert.Single(native.Select.Projection);
        Assert.True(native.Select.IsBareProjection);
    }

    [Fact]
    public void Bare_arithmetic_over_a_FILTERED_collection_count_is_admitted_only_if_it_runs_natively()
    {
        var mongoQ = TestQuery();
        mongoQ.AllowsComputedLeafBesideDocument = false;
        Expression<Func<Order, int>> selector = o => o.Lines.Count(l => l.Quantity > 0) * 2;

        // IsArrayFreeComputedSubtree is an allow-list containing neither size kind; this proves the filtered kind
        // is excluded by the catch-all, not by an enumeration someone must keep complete.
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        Assert.Empty(mongoQ.Select.Projection);
        Assert.False(mongoQ.Select.IsBareProjection);

        // The native pipeline reads a missing array as an empty one.
        var native = TestQuery();
        native.AllowsComputedLeafBesideDocument = true;
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(native, selector));
        Assert.Single(native.Select.Projection);
        Assert.True(native.Select.IsBareProjection);
    }

    [Fact]
    public void Bare_whole_entity_parameter_is_declined_by_the_arm()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, Order>> selector = o => o;

        // TranslateSelect returns `x => x` unchanged before the binder runs, but the arm must still never match a
        // bare ParameterExpression, or whole-entity queries would emit a $project keyed by nothing.
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        Assert.Empty(mongoQ.Select.Projection);
        Assert.False(mongoQ.Select.IsBareProjection);
    }

    // Wrapped whole-entity leaf recognition: a whole-entity leaf inside a wrapped projection is emitted as `$$ROOT`.
    // A bare-body parameter must not be admitted by this arm.

    [Fact]
    public void Wrapped_whole_entity_leaf_is_admitted_as_ROOT()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, object>> selector = o => new { o, Total = o.Age * o.Score };

        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        var projections = mongoQ.Select.Projection;
        Assert.Equal(2, projections.Count);

        var firstProjection = projections[0];
        Assert.Equal("o", firstProjection.Alias);
        var rootRef = Assert.IsType<MongoElementRefExpression>(firstProjection.Expression);
        Assert.Equal("$ROOT", rootRef.Path);
        Assert.Equal(typeof(Order), rootRef.Type);

        var secondProjection = projections[1];
        Assert.Equal("Total", secondProjection.Alias);
        Assert.IsType<MongoBinaryExpression>(secondProjection.Expression);

        Assert.False(mongoQ.Select.IsBareProjection);
        Assert.False(mongoQ.Select.TryGetProjectionAlias(null, out _));
    }

    [Fact]
    public void Bare_whole_entity_parameter_is_still_declined_by_the_new_arm()
    {
        // A bare `o => o` must not be admitted by the wrapped-entity arm, or it would break the WholeEntity route.
        var mongoQ = TestQuery();
        Expression<Func<Order, Order>> selector = o => o;

        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));
        Assert.Empty(mongoQ.Select.Projection);
        Assert.False(mongoQ.Select.IsBareProjection);
    }

    [Fact]
    public void A_bare_body_on_an_already_populated_projection_is_declined()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, string>> first = o => o.Country;
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, first));

        Expression<Func<Order, int>> second = o => o.Amount;

        // The guard makes the alias carrier write-once, which is what lets AddProjectionAliasOverride use
        // Dictionary.Add.
        Assert.False(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, second));

        // Declines cleanly: the first projection and override are untouched.
        var projection = Assert.Single(mongoQ.Select.Projection);
        Assert.Equal("Country", projection.Alias);
        Assert.True(mongoQ.Select.TryGetProjectionAlias(null, out var alias));
        Assert.Equal("Country", alias);
    }

    [Fact]
    public void A_wrapped_body_still_registers_no_alias_override()
    {
        var mongoQ = TestQuery();
        Expression<Func<Order, object>> selector = o => new {o.Country, o.Amount};

        // A wrapped projection's aliases come from member names, so it must register no override; otherwise
        // IsBareProjection would answer for a non-bare projection.
        Assert.True(NativeProjectionBinder.TryPopulateNativeProjection(mongoQ, selector));

        Assert.Equal(2, mongoQ.Select.Projection.Count);
        Assert.False(mongoQ.Select.IsBareProjection);
        Assert.False(mongoQ.Select.TryGetProjectionAlias(null, out _));
    }
}
