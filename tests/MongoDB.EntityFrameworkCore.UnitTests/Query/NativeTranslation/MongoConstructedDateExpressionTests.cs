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
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using Xunit;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

public class MongoConstructedDateExpressionTests
{
    private static readonly MongoExpression When = new MongoElementRefExpression("When", typeof(DateTime));
    private static readonly MongoExpression Other = new MongoElementRefExpression("Other", typeof(DateTime));
    private static readonly MongoExpression Key = new MongoElementRefExpression(
        "_id", typeof(DateTime), computedTime: MongoComputedTime.ConstructedDate);
    private static readonly MongoExpression Test = new MongoElementRefExpression("Flag", typeof(bool));
    private static readonly MongoExpression Null = Constant(null);
    private static readonly MongoExpression Instant = new MongoParameterExpression("p", forSerialization: null, valueType: typeof(DateTime));
    private static readonly MongoExpression ClockTime = new MongoParameterExpression("p", forSerialization: null, valueType: typeof(DateTime))
    {
        IsClockTime = true
    };

    private static MongoExpression Constant(object? value) => new MongoConstantExpression(value, forSerialization: null);
    private static MongoExpression Part(MongoDatePart part, MongoExpression? date = null) => new MongoDatePartExpression(date ?? When, part);

    private static MongoExpression Compute(MongoBinaryOperator op, MongoExpression left, int right) => new MongoBinaryExpression(op, left, Constant(right));

    private static bool Exists(params MongoExpression[] parts) => MongoConstructedDateExpression.TryCreate(parts, out _);

    private static bool AlwaysExists(params MongoExpression[] parts) => MongoConstructedDateExpression.TryCreate(parts, out var date) && !date.MayNotExist;

    [Fact]
    public void Accepts_the_parts_of_a_date_that_always_exists()
    {
        var (year, month, day) = (Part(MongoDatePart.Year), Part(MongoDatePart.Month), Part(MongoDatePart.Day));
        var quarter = Compute(
            MongoBinaryOperator.Add,
            Compute(MongoBinaryOperator.Multiply, Compute(MongoBinaryOperator.IntegerDivide, Compute(MongoBinaryOperator.Subtract, month, 1), 3), 3), 1);

        Assert.True(AlwaysExists(year, month, Constant(1)));
        Assert.True(AlwaysExists(year, month, Constant(28)));
        Assert.True(AlwaysExists(year, month, day));
        Assert.True(AlwaysExists(year, quarter, Constant(1)));
        Assert.True(AlwaysExists(year, Constant(12), Constant(31)));
        Assert.True(AlwaysExists(year, Part(MongoDatePart.Month, Other), Constant(1)));
        Assert.True(AlwaysExists(year, month, day, Part(MongoDatePart.Hour), Part(MongoDatePart.Minute), Part(MongoDatePart.Second)));
        Assert.True(AlwaysExists(year, month, day, Constant(23), Constant(59), Constant(59), Part(MongoDatePart.Millisecond)));
    }

    [Fact]
    public void Lets_the_server_check_a_date_that_may_not_exist()
    {
        var (year, month, day) = (Part(MongoDatePart.Year), Part(MongoDatePart.Month), Part(MongoDatePart.Day));
        var variable = new MongoParameterExpression("p", forSerialization: null, valueType: typeof(int));

        AssertChecked(variable, month, Constant(1));
        AssertChecked(year, variable, Constant(31));
        AssertChecked(year, month, variable);
        AssertChecked(variable, month, day);
        AssertChecked(year, month, day, variable, Constant(0), Constant(0));
        AssertChecked(year, month, Constant(29));
        AssertChecked(year, Constant(2), Constant(29));
        AssertChecked(year, Constant(4), Constant(31));
        AssertChecked(year, Constant(2), day);
        AssertChecked(year, Part(MongoDatePart.Month, Other), day);
        AssertChecked(Part(MongoDatePart.Year, Other), month, day);

        static void AssertChecked(params MongoExpression[] parts)
        {
            Assert.True(MongoConstructedDateExpression.TryCreate(parts, out var date));
            Assert.True(date.MayNotExist);
            Assert.True(date.With(part => part).MayNotExist);
            Assert.Contains("There is no such date: ", MongoAggregationExpressionRenderer.Render(date, new PlaceholderTable()).ToString());
        }
    }

    [Fact]
    public void Refuses_what_never_is_a_date_or_what_the_server_would_compute_otherwise()
    {
        var (year, month, day) = (Part(MongoDatePart.Year), Part(MongoDatePart.Month), Part(MongoDatePart.Day));
        var variable = new MongoParameterExpression("p", forSerialization: null, valueType: typeof(int));

        Assert.False(Exists(year, Constant(13), Constant(1)));
        Assert.False(Exists(year, Constant(13), Constant(31)));
        Assert.False(Exists(variable, Constant(13), Constant(1)));
        Assert.False(Exists(year, month, Constant(0)));
        Assert.False(Exists(variable, month, Constant(0)));
        Assert.False(Exists(year, month, Constant(32)));
        Assert.False(Exists(year, month, day, Constant(24), Constant(0), Constant(0)));
        // It isn't known how this is stored.
        Assert.False(Exists(year, new MongoElementRefExpression("Rank", typeof(int)), Constant(1)));
        Assert.False(Exists(Compute(MongoBinaryOperator.Add, year, 1), month, Constant(1)));
        Assert.False(Exists(year, Compute(MongoBinaryOperator.Subtract, month, 1), Constant(1)));
        Assert.False(Exists(year, Compute(MongoBinaryOperator.Add, variable, 1), Constant(1)));
        // Int32 overflow gives another number in .NET.
        Assert.False(
            Exists(Compute(MongoBinaryOperator.IntegerDivide, Compute(MongoBinaryOperator.Multiply, year, 2_000_000), 2_000_000), Constant(1), Constant(1)));
        // The server would evaluate these before it reads a row.
        Assert.False(Exists(Constant(2024), variable, Constant(1)));
        Assert.False(Exists(variable, variable, variable));
        Assert.False(Exists(Constant(2023), Constant(2), Constant(29)));
        // Null, where .NET throws.
        Assert.False(Exists(new MongoParameterExpression("p", forSerialization: null, valueType: typeof(int?)), month, Constant(1)));
        Assert.False(Exists(new MongoParameterExpression("p", forSerialization: null), month, Constant(1)));
    }

    [Fact]
    public void Renders_what_is_right_over_a_clock_time()
    {
        var moved = new MongoDateAddExpression(Key, MongoDateAddUnit.Month, Constant(1));

        AssertRenders(Key);
        AssertRenders(moved);
        AssertRenders(Part(MongoDatePart.Year, Key));
        AssertRenders(new MongoBinaryExpression(MongoBinaryOperator.LessThan, Key, ClockTime));
        AssertRenders(new MongoBinaryExpression(MongoBinaryOperator.LessThan, Key, moved));
        AssertRenders(new MongoBinaryExpression(MongoBinaryOperator.Equal, Key, Null));
        AssertRenders(new MongoConditionalExpression(Test, Key, Null));
        AssertRenders(new MongoConditionalExpression(Test, Key, moved));
        AssertRenders(new MongoConditionalExpression(new MongoBinaryExpression(MongoBinaryOperator.LessThan, Key, ClockTime), When, Other));
    }

    [Fact]
    public void Refuses_to_mix_a_clock_time_with_an_instant()
    {
        AssertRefuses(new MongoBinaryExpression(MongoBinaryOperator.LessThan, Key, Instant));
        AssertRefuses(new MongoBinaryExpression(MongoBinaryOperator.LessThan, When, Key));
        AssertRefuses(new MongoBinaryExpression(MongoBinaryOperator.Subtract, When, Key));
        AssertRefuses(new MongoConditionalExpression(Test, Key, When));
        AssertRefuses(new MongoConditionalExpression(Test, Instant, Key));
        AssertRefuses(new MongoCoalesceExpression(Key, When));
        AssertRefuses(new MongoCoalesceExpression(new MongoConditionalExpression(Test, Key, Null), Instant));
        AssertRefuses(new MongoDateAddExpression(new MongoConditionalExpression(Test, Key, When), MongoDateAddUnit.Month, Constant(1)));
        AssertRefuses(new MongoConvertExpression(Key, typeof(long)));
        AssertRefuses(new MongoTupleExpression([Key, Constant(1)]));
    }

    private static void AssertRenders(MongoExpression node)
    {
        Assert.True(MongoAggregationExpressionRenderer.CanRender(node));
        Assert.NotNull(MongoAggregationExpressionRenderer.Render(node, new PlaceholderTable()));
    }

    private static void AssertRefuses(MongoExpression node)
    {
        Assert.False(MongoAggregationExpressionRenderer.CanRender(node));
        Assert.Throws<NativeTranslationNotSupportedException>(() => MongoAggregationExpressionRenderer.Render(node, new PlaceholderTable()));
    }
}
