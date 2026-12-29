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
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// <c>Nullable&lt;T&gt;.Value</c> (peeled to the underlying field) and <c>Nullable&lt;T&gt;.HasValue</c> (same as
/// <c>!= null</c>) in predicate, sort-key and projection position. Routing is proven by
/// <see cref="MongoQueryProvider.NativeOnly"/>, not MQL shape.
/// </summary>
/// <remarks>
/// Expected rows are written by hand rather than taken from in-memory LINQ, which throws for <c>x.Score.Value</c> on a
/// null <c>Score</c> where a server-side <c>$match</c>/<c>$sort</c> doesn't (see <c>Query/AGENTS.md</c>). Every nullable
/// property has three states (value, BSON null, missing); <c>!HasValue</c> must select both absent ones.
/// </remarks>
public class NativeNullableMemberTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Item
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public int Rank { get; set; }
        public int? Score { get; set; }
        public bool? Flag { get; set; }
    }

    /// <summary>
    /// Separate from <see cref="Item"/> so its value-transforming converter doesn't change the model the other
    /// tests use.
    /// </summary>
    public class ConvertedItem
    {
        public ObjectId Id { get; set; }
        public string Title { get; set; } = "";
        public int? Converted { get; set; }
    }

    [Fact]
    public void Value_in_a_predicate_goes_native()
    {
        var collection = SeedRagged(nameof(Value_in_a_predicate_goes_native));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);

        Assert.Equal(
            ["r1_ten"],
            db.Entities.AsNoTracking().Where(x => x.Score!.Value > 5).OrderBy(x => x.Title)
                .Select(x => x.Title).ToList());

        // Also bracketed, so { $gt: 5 } and { $lte: 5 } don't partition; hence MongoExpressionNegator wraps a
        // relational comparison in $not instead of inverting it.
        Assert.Equal(
            ["r4_three"],
            db.Entities.AsNoTracking().Where(x => x.Score!.Value < 5).OrderBy(x => x.Title)
                .Select(x => x.Title).ToList());

        Assert.Equal(
            ["r2_null", "r3_missing", "r4_three"],
            db.Entities.AsNoTracking().Where(x => !(x.Score!.Value > 5)).OrderBy(x => x.Title)
                .Select(x => x.Title).ToList());

        Assert.Equal(
            ["r1_ten"],
            db.Entities.AsNoTracking().Where(x => x.Score!.Value == 10).OrderBy(x => x.Title)
                .Select(x => x.Title).ToList());

        Assert.Equal(
            ["r1_ten"],
            db.Entities.AsNoTracking().Where(x => x.Score.HasValue && x.Score.Value > 5).OrderBy(x => x.Title)
                .Select(x => x.Title).ToList());

        Assert.Equal(
            ["r1_ten", "r2_null", "r3_missing"],
            db.Entities.AsNoTracking().Where(x => !x.Score.HasValue || x.Score!.Value > 5).OrderBy(x => x.Title)
                .Select(x => x.Title).ToList());

        Assert.Equal(
            ["r1_ten"],
            db.Entities.AsNoTracking().Where(x => x.Score!.Value > 5).OrderBy(x => x.Title)
                .ToList().Select(x => x.Title).ToList());
    }

    [Fact]
    public void Value_in_a_sort_key_goes_native()
    {
        var collection = SeedRagged(nameof(Value_in_a_sort_key_goes_native));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);

        Assert.Equal(
            ["r2_null", "r3_missing", "r4_three", "r1_ten"],
            db.Entities.AsNoTracking().OrderBy(x => x.Score!.Value).ThenBy(x => x.Title)
                .Select(x => x.Title).ToList());
    }

    [Fact]
    public void Value_in_a_projection_goes_native()
    {
        var collection = SeedRagged(nameof(Value_in_a_projection_goes_native));

        using (var db = CreateContext(collection, MongoQueryProvider.NativeOnly))
        {
            Assert.Equal(
                ["r1_ten=10", "r4_three=3"],
                db.Entities.AsNoTracking().Where(x => x.Rank <= 2).OrderBy(x => x.Title)
                    .Select(x => new {x.Title, V = x.Score!.Value})
                    .ToList().Select(a => $"{a.Title}={a.V}").ToList());

            Assert.Equal(
                [3, 10],
                db.Entities.AsNoTracking().Where(x => x.Rank <= 2).OrderBy(x => x.Score!.Value)
                    .Select(x => x.Score!.Value).ToList());
        }

        // Over the ragged rows a non-nullable target can't hold null, so the query must throw rather than
        // silently return 0: the read goes through the `Score` property's binding and a narrowing Convert (.NET's
        // "Nullable object must have a value").
        foreach (var mode in new[] {MongoQueryProvider.Native, MongoQueryProvider.NativeOnly})
        {
            using var db = CreateContext(collection, mode);
            var ex = Assert.Throws<InvalidOperationException>(() =>
                db.Entities.AsNoTracking().OrderBy(x => x.Title)
                    .Select(x => new {x.Title, V = x.Score!.Value}).ToList());
            NullableValueMessage.AssertIs(ex.Message);
        }
    }

    [Fact]
    public void HasValue_and_negated_HasValue_go_native()
    {
        var collection = SeedRagged(nameof(HasValue_and_negated_HasValue_go_native));

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);

        var withValue = db.Entities.AsNoTracking().Where(x => x.Score.HasValue)
            .OrderBy(x => x.Title).Select(x => x.Title).ToList();
        var withoutValue = db.Entities.AsNoTracking().Where(x => !x.Score.HasValue)
            .OrderBy(x => x.Title).Select(x => x.Title).ToList();

        Assert.Equal(["r1_ten", "r4_three"], withValue);

        Assert.Equal(["r2_null", "r3_missing"], withoutValue);

        var all = db.Entities.AsNoTracking().OrderBy(x => x.Title).Select(x => x.Title).ToList();
        Assert.Equal(4, all.Count);
        Assert.Empty(withValue.Intersect(withoutValue));
        Assert.Equal(all, withValue.Concat(withoutValue).OrderBy(t => t, StringComparer.Ordinal).ToList());

        Assert.Equal(
            ["r2_null", "r3_missing"],
            db.Entities.AsNoTracking().Where(x => !x.Score.HasValue).OrderBy(x => x.Title)
                .ToList().Select(x => x.Title).ToList());
    }

    [Fact]
    public void Negated_HasValue_emits_not_over_ne_null()
    {
        var collection = SeedRagged(nameof(Negated_HasValue_emits_not_over_ne_null));

        using var db = CreateContextWithLogging(collection, MongoQueryProvider.NativeOnly, out var spy);

        var titles = db.Entities.AsNoTracking().Where(x => !x.Score.HasValue)
            .OrderBy(x => x.Title).Select(x => x.Title).ToList();
        Assert.Equal(["r2_null", "r3_missing"], titles);

        var mql = spy.GetLogMessageByEventId(MongoEventId.ExecutedMqlQuery)!;
        Assert.Contains("\"$not\"", mql);
        Assert.Contains("\"$ne\" : null", mql);
    }

    // The oracle is LINQ to objects over the loaded entities, in which a missing value is null.
    [Fact]
    public void HasValue_over_a_computed_value_goes_native()
    {
        var collection = SeedRagged(nameof(HasValue_over_a_computed_value_goes_native));

        AssertAsOverObjects(rows => rows.Where(x => (x.Rank > 1 ? x.Score : null).HasValue).OrderBy(x => x.Title)
            .Select(x => x.Title));
        AssertAsOverObjects(rows => rows.Where(x => !(x.Rank > 1 ? (int?)x.Rank : null).HasValue).OrderBy(x => x.Title)
            .Select(x => x.Title));
        AssertAsOverObjects(rows => rows.Where(x => (x.Score + x.Rank).HasValue).OrderBy(x => x.Title).Select(x => x.Title));
        AssertAsOverObjects(rows => rows.Where(x => !(x.Score + 1).HasValue).OrderBy(x => x.Title).Select(x => x.Title));
        AssertAsOverObjects(rows => rows.Where(x => (x.Score ?? (x.Rank > 1 ? (int?)x.Rank : null)).HasValue)
            .OrderBy(x => x.Title).Select(x => x.Title));
        AssertAsOverObjects(rows => rows.OrderBy(x => (x.Score > 5 ? (bool?)true : null).HasValue).ThenBy(x => x.Title)
            .Select(x => x.Title));

        AssertAsOverObjects(rows => rows.OrderBy(x => x.Score.HasValue).ThenBy(x => x.Title).Select(x => x.Title));
        AssertAsOverObjects(rows => rows.OrderBy(x => (x.Score + 1).HasValue).ThenBy(x => x.Title).Select(x => x.Title));
        AssertAsOverObjects(rows => rows.OrderBy(x => x.Title)
            .Select(x => new { x.Title, Computed = (x.Score + 1).HasValue, Stored = x.Score.HasValue }));

        // The sort keys are over a projected value, which EF moves into the keys.
        AssertAsOverObjects(rows => rows.Select(x => x.Rank > 1 ? x.Score : null)
            .OrderBy(e => e.HasValue).ThenBy(e => e.HasValue));

        void AssertAsOverObjects<T>(Func<IQueryable<Item>, IQueryable<T>> query)
        {
            using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
            var expected = query(db.Entities.AsNoTracking().ToList().AsQueryable()).ToList();

            Assert.NotEmpty(expected);
            Assert.Equal(expected, query(db.Entities.AsNoTracking()).ToList());
        }
    }

    // r1 is true, r4 is false, r2 is null and r3 has no Flag. C# throws for the last two, which here satisfy neither the condition nor its negation.
    public static readonly TheoryData<string, Expression<Func<Item, bool>>, string[]> NullableBoolConditions = new()
    {
        { "value", x => x.Flag!.Value, ["r1_ten"] },
        { "not", x => !x.Flag!.Value, ["r4_three"] },
        { "not not", x => !!x.Flag!.Value, ["r1_ten"] },
        { "cast", x => (bool)x.Flag!, ["r1_ten"] },
        { "not cast", x => !(bool)x.Flag!, ["r4_three"] },
        { "guarded", x => x.Flag.HasValue && x.Flag.Value, ["r1_ten"] },
        { "guarded not", x => x.Flag.HasValue && !x.Flag.Value, ["r4_three"] },
        { "missing or not", x => !x.Flag.HasValue || !x.Flag.Value, ["r2_null", "r3_missing", "r4_three"] },
        { "and", x => x.Flag!.Value && x.Rank > 1, [] },
        { "or", x => x.Flag!.Value || x.Rank == 4, ["r1_ten", "r3_missing"] },
        { "compared with true", x => x.Flag!.Value == true, ["r1_ten"] },
        { "conditional test", x => (x.Flag!.Value ? x.Rank : 100) == 1, ["r1_ten"] },
        { "conditional branch", x => x.Rank > 1 ? x.Rank == 4 : x.Flag!.Value, ["r1_ten", "r3_missing"] },
    };

    [Theory, MemberData(nameof(NullableBoolConditions))]
    public void Nullable_bool_Value_as_a_condition(string name, Expression<Func<Item, bool>> condition, string[] expected)
    {
        var collection = SeedRagged(nameof(Nullable_bool_Value_as_a_condition) + name.Replace(" ", ""));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);

        Assert.Equal(expected, db.Entities.AsNoTracking().Where(condition).OrderBy(x => x.Title).Select(x => x.Title).ToList());
        Assert.Equal(expected.Length, db.Entities.Count(condition));
        Assert.Equal(expected.Length > 0, db.Entities.Any(condition));
        Assert.Equal(expected.Length == 4, db.Entities.All(condition));
    }

    [Fact]
    public void Nullable_bool_Value_as_a_condition_elsewhere()
    {
        var collection = SeedRagged(nameof(Nullable_bool_Value_as_a_condition_elsewhere));
        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);
        var items = db.Entities.AsNoTracking();

        Assert.Equal([1, 0, 0, 0], items.OrderBy(x => x.Title).Select(x => x.Flag!.Value ? 1 : 0).ToList());

        // The flag itself has three values, and so does its negation.
        Assert.Equal([true, null, null, false], items.OrderBy(x => x.Title).Select(x => new { V = x.Flag }).ToList().Select(x => x.V));
        Assert.Equal([false, null, null, true], items.OrderBy(x => x.Title).Select(x => new { V = !x.Flag }).ToList().Select(x => x.V));
        Assert.Equal([false, null, null, true], items.OrderBy(x => x.Title).Select(x => !x.Flag).ToList());
        Assert.Equal(["r1_ten", "r2_null", "r3_missing", "r4_three"], items.OrderBy(x => x.Flag!.Value ? 0 : 1).ThenBy(x => x.Title).Select(x => x.Title).ToList());
        Assert.Equal([(1, 1)], items.GroupBy(x => 1).Select(g => new { T = g.Count(x => x.Flag!.Value), F = g.Count(x => !x.Flag!.Value) })
            .ToList().Select(x => (x.T, x.F)));
    }

    [Fact]
    public void Parameterized_where_leg()
    {
        var collection = SeedRagged(nameof(Parameterized_where_leg));

        var prefix = "r";

        using var db = CreateContext(collection, MongoQueryProvider.NativeOnly);

        // Nullable leaves first: an alias miss there is silent (null), while a non-nullable leaf throws and would
        // abort the test before the silent case is observed.
        Assert.Equal(
            [10, null, null, 3],
            db.Entities.AsNoTracking().Where(x => x.Title.StartsWith(prefix))
                .OrderBy(x => x.Title).Select(x => x.Score).ToList());

        // Bare `.Value`: its $project alias is the document path rather than a member
        // name, so an alias miss would corrupt it silently. HasValue excludes the ragged rows.
        Assert.Equal(
            [10, 3],
            db.Entities.AsNoTracking().Where(x => x.Title.StartsWith(prefix) && x.Score.HasValue)
                .OrderBy(x => x.Title).Select(x => x.Score!.Value).ToList());

        Assert.Equal(
            ["r1_ten", "r4_three"],
            db.Entities.AsNoTracking().Where(x => x.Title.StartsWith(prefix) && x.Score.HasValue)
                .OrderBy(x => x.Title).Select(x => x.Title).ToList());

        Assert.Equal(
            ["r2_null", "r3_missing"],
            db.Entities.AsNoTracking().Where(x => x.Title.StartsWith(prefix) && !x.Score.HasValue)
                .OrderBy(x => x.Title).Select(x => x.Title).ToList());

        Assert.Equal(
            ["r1_ten"],
            db.Entities.AsNoTracking().Where(x => x.Title.StartsWith(prefix) && x.Score!.Value > 5)
                .OrderBy(x => x.Title).Select(x => x.Title).ToList());
    }

    [Fact]
    public void Convert_wrapped_nullable_target_projection_leaf_now_goes_native_too()
    {
        var collection = SeedRagged(nameof(Convert_wrapped_nullable_target_projection_leaf_now_goes_native_too));

        // `(int?)x.Score.Value` is a Convert that TranslateOperand unwraps to a bare MongoFieldExpression, which
        // NativeProjectionBinder's cast gate admits when the original leaf was a Convert. It's the same field
        // access as the un-cast leaf, and Score has default serialization, so there's no read-side hazard.
        foreach (var mode in new[] {MongoQueryProvider.NativeOnly, MongoQueryProvider.Native})
        {
            using var db = CreateContext(collection, mode);
            Assert.Equal(
                ["r1_ten=10", "r2_null=<null>", "r3_missing=<null>", "r4_three=3"],
                db.Entities.AsNoTracking().OrderBy(x => x.Title)
                    .Select(x => new {x.Title, V = (int?)x.Score!.Value})
                    .ToList().Select(a => $"{a.Title}={(a.V.HasValue ? a.V.Value.ToString() : "<null>")}").ToList());
        }
    }

    [Fact]
    public void HasValue_as_a_projection_leaf_is_false_for_a_missing_element()
    {
        var collection = SeedRagged(nameof(HasValue_as_a_projection_leaf_is_false_for_a_missing_element));

        // HasValue is only handled in predicate position (TranslateNode), so as a projection leaf the client evaluates it.
        // A missing element answers False, as in C#.
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = CreateContext(collection, mode);
            Assert.Equal(["r1_ten=True", "r2_null=False", "r3_missing=False", "r4_three=True"],
                db.Entities.AsNoTracking().OrderBy(x => x.Title).Select(x => new {x.Title, H = x.Score.HasValue})
                    .ToList().Select(a => $"{a.Title}={a.H}"));
        }
    }

    /// <summary>
    /// Both the read side (<c>MongoProjectionBindingRemovingExpressionVisitor.TryResolveFieldAccess</c>) and the
    /// emit side (<c>MongoExpressionTranslator.TryResolveMember</c>) peel <c>Nullable&lt;T&gt;.Value</c>, so
    /// <c>x.Converted.Value</c> resolves to the same <see cref="IProperty"/> and reads through its converter. If
    /// the sides disagree, the raw stored value (14 instead of 7) is returned silently.
    /// </summary>
    [Fact]
    public void Value_converted_nullable_Value_projection_leaf_goes_native_and_reads_through_the_converter()
    {
        var collection = SeedConverted(
            nameof(Value_converted_nullable_Value_projection_leaf_goes_native_and_reads_through_the_converter));

        using var db = CreateConvertedContext(collection, MongoQueryProvider.NativeOnly);

        Assert.Equal(
            [7, 2],
            db.Entities.AsNoTracking().OrderBy(x => x.Title)
                .Select(x => new {x.Title, V = x.Converted!.Value}).ToList().Select(a => a.V).ToList());

        Assert.Equal(
            [7, 2],
            db.Entities.AsNoTracking().OrderBy(x => x.Title)
                .Select(x => x.Converted!.Value).ToList());
    }

    public static TheoryData<string> NullableOperandShapes => new() { "add", "mul", "div", "abs", "cond" };

    /// <summary>
    /// The server propagates a null <c>Score</c> through <c>$add</c>/<c>$multiply</c>/<c>$divide</c>/<c>$abs</c>/
    /// <c>$cond</c>, and a plain non-nullable alias read would take that null as <c>0</c>. EF throws instead, so the leaf is flagged <c>MongoProjection.ThrowsOnNull</c> and read
    /// as <c>int?</c> + <c>.Value</c> (<c>MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead</c>).
    /// r2 has an explicit null Score, r3 omits it.
    /// </summary>
    [Theory]
    [MemberData(nameof(NullableOperandShapes))]
    public void Non_nullable_computed_leaf_over_null_or_missing_operand_throws(string shape)
    {
        var collection = SeedRagged(nameof(Non_nullable_computed_leaf_over_null_or_missing_operand_throws) + shape);

        foreach (var mode in new[] {MongoQueryProvider.Native, MongoQueryProvider.NativeOnly})
        {
            using var db = CreateContext(collection, mode);
            var ex = Assert.Throws<InvalidOperationException>(() => Run(db, shape));
            NullableValueMessage.AssertIs(ex.Message);
        }

        static List<int> Run(SingleEntityDbContext<Item> db, string shape)
        {
            var q = db.Entities.AsNoTracking().OrderBy(x => x.Title);
            return (shape switch
            {
                "add" => q.Select(x => x.Score!.Value + 1),
                "mul" => q.Select(x => (int)x.Score! * 2),
                "div" => q.Select(x => x.Score!.Value / 2),
                "abs" => q.Select(x => Math.Abs(x.Score!.Value)),
                _ => q.Select(x => x.Rank > 1 ? x.Score!.Value : 0),
            }).ToList();
        }
    }

    [Fact]
    public void Non_nullable_computed_leaf_inside_a_construction_over_null_operand_throws()
    {
        var collection = SeedRagged(nameof(Non_nullable_computed_leaf_inside_a_construction_over_null_operand_throws));

        foreach (var mode in new[] {MongoQueryProvider.Native, MongoQueryProvider.NativeOnly})
        {
            using var db = CreateContext(collection, mode);
            var ex = Assert.Throws<InvalidOperationException>(() =>
                db.Entities.AsNoTracking().OrderBy(x => x.Title)
                    .Select(x => new {x.Title, V = x.Score!.Value + 1}).ToList());
            NullableValueMessage.AssertIs(ex.Message);
        }
    }

    [Fact]
    public void Non_nullable_computed_leaf_over_a_proven_or_coalesced_operand_is_unchanged()
    {
        var collection = SeedRagged(nameof(Non_nullable_computed_leaf_over_a_proven_or_coalesced_operand_is_unchanged));

        foreach (var mode in new[] {MongoQueryProvider.NativeOnly, MongoQueryProvider.Native})
        {
            using var db = CreateContext(collection, mode);
            var q = db.Entities.AsNoTracking().OrderBy(x => x.Title);
            Assert.Equal([11, 1, 1, 4], q.Select(x => (x.Score ?? 0) + 1).ToList());
            Assert.Equal([11, 4], q.Where(x => x.Rank <= 2).Select(x => x.Score!.Value + 1).ToList());
        }

        // The test proves Score non-null in the true branch, so the leaf stays a plain read.
        NativeModeAssert.NativeAndExpected(
            mode =>
            {
                using var db = CreateContext(collection, mode);
                return db.Entities.AsNoTracking().OrderBy(x => x.Title)
                    .Select(x => x.Score != null ? x.Score.Value + 1 : 0).ToList();
            },
            [11, 0, 0, 4]);
    }

    // Distinct carries the flag onto its key part and flattened alias (NativeGroupByBinder), so it stays native and
    // the deduped null still throws rather than reading 0.
    [Fact]
    public void Distinct_over_a_flagged_computed_leaf_stays_native_and_throws_on_null()
    {
        var collection = SeedRagged(nameof(Distinct_over_a_flagged_computed_leaf_stays_native_and_throws_on_null));

        Assert.Equal(
            [4, 11],
            NativeModeAssert.NativeRows(mode =>
            {
                using var db = CreateContext(collection, mode);
                return db.Entities.AsNoTracking().Where(x => x.Rank <= 2)
                    .Select(x => x.Score!.Value + 1).Distinct().AsEnumerable().Order().ToList();
            }));

        foreach (var mode in new[] {MongoQueryProvider.Native, MongoQueryProvider.NativeOnly})
        {
            using var db = CreateContext(collection, mode);
            var ex = Assert.Throws<InvalidOperationException>(() =>
                db.Entities.AsNoTracking().Select(x => x.Score!.Value + 1).Distinct().ToList());
            NullableValueMessage.AssertIs(ex.Message);
        }
    }

    // A bare `.Value` leaf is read through the property's binding, which handles the null itself; it is not flagged, so
    // an aggregate over it stays native. Pins ClassifyNonNullableValueRead's bare-field arm.
    [Fact]
    public void Max_over_a_bare_Value_leaf_stays_native()
    {
        var collection = SeedRagged(nameof(Max_over_a_bare_Value_leaf_stays_native));

        Assert.Equal(
            [10],
            NativeModeAssert.NativeRows(mode =>
            {
                using var db = CreateContext(collection, mode);
                return new List<int> {db.Entities.AsNoTracking().Where(x => x.Rank <= 2).Select(x => x.Score!.Value).Max()};
            }));
    }

    // Max over a flagged bare leaf throws if any row is null (through the bare Select's flagged `_v` reference); over rows
    // that all have a value it returns the maximum.
    [Fact]
    public void Max_over_a_flagged_computed_leaf_goes_native()
    {
        var collection = SeedRagged(nameof(Max_over_a_flagged_computed_leaf_goes_native));

        using (var all = CreateContext(collection, MongoQueryProvider.NativeOnly))
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => all.Entities.Select(x => x.Score!.Value + 1).Max());
            NullableValueMessage.AssertIs(exception.Message);
        }

        Assert.Equal(
            [11],
            NativeModeAssert.NativeRows(mode =>
            {
                using var db = CreateContext(collection, mode);
                return new List<int> {db.Entities.AsNoTracking().Where(x => x.Rank <= 2).Select(x => x.Score!.Value + 1).Max()};
            }));
    }

    // r1/r4 have values, r2 is explicitly null, r3 omits the elements. The seed self-checks the stored shape,
    // since missing vs. null is invisible in results and a degraded seed would make the !HasValue tests vacuous.
    private TestCollection<Item> SeedRagged(string name)
    {
        var raw = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        raw.InsertMany(
        [
            new BsonDocument {{"_id", ObjectId.GenerateNewId()}, {"Title", "r1_ten"}, {"Rank", 1}, {"Score", 10}, {"Flag", true}},
            new BsonDocument {{"_id", ObjectId.GenerateNewId()}, {"Title", "r2_null"}, {"Rank", 3}, {"Score", BsonNull.Value}, {"Flag", BsonNull.Value}},
            new BsonDocument {{"_id", ObjectId.GenerateNewId()}, {"Title", "r3_missing"}, {"Rank", 4}},
            new BsonDocument {{"_id", ObjectId.GenerateNewId()}, {"Title", "r4_three"}, {"Rank", 2}, {"Score", 3}, {"Flag", false}}
        ]);

        var stored = raw.Find(FilterDefinition<BsonDocument>.Empty).ToList().ToDictionary(d => d["Title"].AsString);
        Assert.Equal(4, stored.Count);
        Assert.Equal(10, stored["r1_ten"]["Score"].AsInt32);
        Assert.True(stored["r2_null"]["Score"].IsBsonNull);
        Assert.True(stored["r2_null"]["Flag"].IsBsonNull);
        Assert.False(stored["r3_missing"].Contains("Score"));
        Assert.False(stored["r3_missing"].Contains("Flag"));
        Assert.Equal(3, stored["r4_three"]["Score"].AsInt32);

        return database.OpenCollection<Item>(raw.CollectionNamespace.CollectionName);
    }

    // Converter is v * 2 to store / v / 2 to read, so stored 14 is CLR 7. A value-transforming converter is
    // needed: re-encoding converters survive a raw read only because the driver's deserializers are lenient.
    // Stored values all differ from their CLR values, so a raw read is never mistaken for a correct one.
    private TestCollection<ConvertedItem> SeedConverted(string name)
    {
        var raw = database.MongoDatabase.GetCollection<BsonDocument>(UniqueCollectionName(name));
        raw.InsertMany(
        [
            new BsonDocument {{"_id", ObjectId.GenerateNewId()}, {"Title", "c1"}, {"Converted", 14}},
            new BsonDocument {{"_id", ObjectId.GenerateNewId()}, {"Title", "c2"}, {"Converted", 4}}
        ]);

        var stored = raw.Find(FilterDefinition<BsonDocument>.Empty).ToList().ToDictionary(d => d["Title"].AsString);
        Assert.Equal(14, stored["c1"]["Converted"].AsInt32);
        Assert.Equal(4, stored["c2"]["Converted"].AsInt32);

        return database.OpenCollection<ConvertedItem>(raw.CollectionNamespace.CollectionName);
    }

    private static SingleEntityDbContext<ConvertedItem> CreateConvertedContext(
        TestCollection<ConvertedItem> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            modelBuilderAction: mb => mb.Entity<ConvertedItem>()
                .Property(x => x.Converted)
                .HasConversion(new ValueConverter<int, int>(v => v * 2, v => v / 2)),
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

    private static SingleEntityDbContext<Item> CreateContext(TestCollection<Item> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

    // FunctionalTests has no TestMqlLoggerFactory/AssertMql, so MQL is captured through SpyLoggerProvider.
    private static SingleEntityDbContext<Item> CreateContextWithLogging(
        TestCollection<Item> collection, MongoQueryProvider mode, out SpyLoggerProvider spyLogger)
    {
        var (loggerFactory, provider) = SpyLoggerProvider.Create();
        spyLogger = provider;

        return SingleEntityDbContext.Create(
            collection,
            loggerFactory,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                b.EnableSensitiveDataLogging();
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });
    }

    private string UniqueCollectionName(string name)
        => TemporaryDatabaseFixtureBase.CreateCollectionName(name) + Guid.NewGuid().ToString("N")[..8];
}
