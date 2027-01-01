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
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Renders a <see cref="MongoExpression"/> subtree to an aggregation expression (the body inside
/// <c>{ $expr: … }</c>), for subtrees with no correct query-dialect rendering.
/// </summary>
internal static partial class MongoAggregationExpressionRenderer
{
    /// <summary>
    /// Renders <paramref name="node"/> to an aggregation-expression <see cref="BsonValue"/>.
    /// </summary>
    /// <param name="node">The expression to render.</param>
    /// <param name="placeholders">Receives one entry per <see cref="MongoParameterExpression"/>.</param>
    /// <param name="elementVariable">
    /// The <c>$filter</c>/<c>$map</c> <c>as</c> variable in scope, or <see langword="null"/> at the document root.
    /// When set, field refs render as <c>"$$var.path"</c>.
    /// </param>
    /// <exception cref="NativeTranslationNotSupportedException">
    /// Thrown for any node type or operator this renderer doesn't handle.
    /// </exception>
    public static BsonValue Render(MongoExpression node, PlaceholderTable placeholders, string? elementVariable = null)
        => node switch
        {
            _ when MongoConstructedDateExpression.IsMisreadBy(node) => throw new NativeTranslationNotSupportedException(
                "A date that the query constructs from its parts can only be combined or compared with another one, or compared with a value."),
            MongoFieldExpression { NullSafe: true } nullSafeField
                => IfNull(FieldRef(nullSafeField.ElementName, elementVariable), BsonNull.Value),
            MongoFieldExpression field => FieldRef(field.ElementName, elementVariable),
            // Treats a missing element like null (needed for owned-nav null checks: $expr's $eq doesn't).
            MongoElementRefExpression { NullSafe: true } nullSafeElementRef
                => IfNull(FieldRef(nullSafeElementRef.Path, elementVariable), BsonNull.Value),
            MongoElementRefExpression elementRef => FieldRef(elementRef.Path, elementVariable),
            // Always at document root, regardless of elementVariable. See MongoOuterFieldExpression.NullSafe.
            MongoOuterFieldExpression { NullSafe: true } nullSafeOuter
                => IfNull(FieldRef(nullSafeOuter.ElementName, elementVariable: null), BsonNull.Value),
            MongoOuterFieldExpression outer => FieldRef(outer.ElementName, elementVariable: null),
            // Join-scope null-check ternary (NativeJoinScopeProjectionBinder.TryBindConditionalProjection).
            // $ifNull-wrapped: after $lookup + $unwind(preserveNullAndEmptyArrays) an unmatched row's alias is
            // missing, and aggregation $eq/$ne don't equate missing with null, so a bare $ne would answer "present".
            // Always root-level: a $lookup alias is never inside a $filter/$map element scope.
            // The key, not the document: a $lookup nested in a document that isn't there creates it, without a key. A keyless entity has none nested in it.
            MongoLookupNullCheckExpression lookupNullCheck
                => new BsonDocument(lookupNullCheck.IsNotNull ? "$ne" : "$eq",
                    new BsonArray
                    {
                        IfNull(FieldRef(lookupNullCheck.LookupAlias + (lookupNullCheck.HasKey ? "._id" : ""), elementVariable: null), BsonNull.Value),
                        BsonNull.Value
                    }),
            // $ifNull-wrapped for the same reason: $eq/$ne don't equate a missing element with null. Element-relative
            // inside a $filter/$map scope (MongoFieldPrefixRewriter prefixes the path for a SelectMany scope).
            MongoElementNullCheckExpression elementNullCheck
                => new BsonDocument(elementNullCheck.IsNotNull ? "$ne" : "$eq",
                    new BsonArray { IfNull(FieldRef(elementNullCheck.Path, elementVariable), BsonNull.Value), BsonNull.Value }),
            // The element scope's current element itself ("$$e"); at the document root, the document ("$$CURRENT", never null).
            MongoCurrentElementNullCheckExpression currentElementNullCheck
                => new BsonDocument(currentElementNullCheck.IsNotNull ? "$ne" : "$eq",
                    new BsonArray { IfNull("$$" + (elementVariable ?? "CURRENT"), BsonNull.Value), BsonNull.Value }),
            MongoCurrentElementExpression => "$$" + (elementVariable ?? "CURRENT"),
            MongoArrayExpression array => RenderArray(array, placeholders, elementVariable),
            MongoArrayItemExpression arrayItem => RenderArrayItem(arrayItem, placeholders, elementVariable),
            MongoArrayAggregateExpression aggregate => RenderArrayAggregate(aggregate, placeholders, elementVariable),
            MongoArrayAnyExpression any => RenderArrayAny(any, placeholders, elementVariable),
            MongoInstantExpression instant => RenderInstant(instant, placeholders, elementVariable),
            MongoConstantExpression or MongoParameterExpression => MongoValueRenderer.RenderValue(node, placeholders),
            // $and short-circuits, so a following $toX never sees a non-number.
            MongoNumericTypeBracketExpression bracket
                => new BsonDocument("$isNumber", Render(bracket.Field, placeholders, elementVariable)),
            // The range over a stored DateTimeOffset document is for the query dialect's index. The exact test beside it is the whole answer
            // here, where a comparison with a document also orders nulls and missing values.
            MongoBinaryExpression range when MongoExpressionTranslator.IsStoredInstantRange(range) => true,
            MongoBinaryExpression binary => RenderBinary(binary, placeholders, elementVariable),
            MongoSizeExpression size => RenderSize(size, elementVariable),
            MongoFieldPresenceExpression presence => RenderFieldPresence(presence, elementVariable),
            // Array-expression $avg/$max/$min/$sum over an $addToSet output, not a $group accumulator.
            MongoArrayReduceExpression arrayReduce
                => new BsonDocument(arrayReduce.OperatorName, FieldRef(arrayReduce.FieldName, elementVariable)),
            MongoFilteredSizeExpression filtered => RenderFilteredSize(filtered, placeholders, elementVariable),
            MongoMappedArrayReduceExpression mappedReduce => RenderMappedArrayReduce(mappedReduce, placeholders, elementVariable),
            MongoInExpression inExpr => RenderIn(inExpr, placeholders, elementVariable),
            MongoArrayContainsExpression arrayContains => RenderArrayContains(arrayContains, placeholders, elementVariable),
            MongoComputedInExpression computedIn => RenderComputedIn(computedIn, placeholders, elementVariable),
            MongoUnaryExpression unary => RenderUnary(unary, placeholders, elementVariable),
            // RenderOperand: the operand's CLR type is unconstrained (an object-typed concat operand gets $toString),
            // so a bare "$"-prefixed string would be read as a field path and a document as an expression.
            MongoConvertExpression convert
                => new BsonDocument(
                    convert.RenderedOperator
                        ?? throw new NativeTranslationNotSupportedException(
                            $"MQL has no conversion operator for '{convert.Type.Name}'. A convert to an "
                            + "unrenderable target should have been declined at translate time."),
                    RenderOperand(convert.Operand, placeholders, elementVariable)),
            MongoConditionalExpression conditional
                => new BsonDocument("$cond", new BsonDocument
                {
                    { "if", RenderBoolean(conditional.Test, placeholders, elementVariable) },
                    {
                        // The test of the condition itself needn't be repeated (NativeJoinScopeProjectionBinder.NullWhenUnmatched).
                        "then", conditional is { Test: MongoElementNullCheckExpression { IsNotNull: true } check, IfTrue: MongoMathExpression math }
                            ? RenderMath(math, placeholders, elementVariable, presentPath: check.Path)
                            : RenderBranch(conditional.IfTrue, placeholders, elementVariable)
                    },
                    { "else", RenderBranch(conditional.IfFalse, placeholders, elementVariable) }
                }),
            MongoCoalesceExpression coalesce
                => IfNull(
                    RenderBranch(coalesce.Left, placeholders, elementVariable),
                    RenderBranch(coalesce.Right, placeholders, elementVariable)),
            MongoDateTimeOffsetLocalExpression local
                => new BsonDocument("$dateAdd", new BsonDocument
                {
                    { "startDate", FieldRef(local.Operand.ElementName + ".DateTime", elementVariable) },
                    { "unit", "minute" },
                    { "amount", FieldRef(local.Operand.ElementName + ".Offset", elementVariable) }
                }),
            MongoClockExpression => "$$NOW",
            MongoClockOffsetExpression clockOffset => RenderClockOffset(clockOffset, placeholders, elementVariable),
            MongoTimeZoneExpression timeZone => RenderTimeZone(timeZone, placeholders, elementVariable),
            MongoDatePartExpression datePart => RenderDatePart(datePart, placeholders, elementVariable),
            MongoDateAddExpression dateAdd => RenderDateAdd(dateAdd, placeholders, elementVariable),
            MongoConstructedDateExpression constructed => RenderConstructedDate(constructed, placeholders, elementVariable),
            MongoStringIndexOfExpression indexOf => RenderIndexOf(indexOf, placeholders, elementVariable),
            // Code points, not UTF-16 code units (a surrogate pair counts as 1), same as driver-LINQ; see
            // MongoExpressionTranslator.TryMatchStringLength.
            MongoStringLengthExpression length
                => RenderLength(length, placeholders, elementVariable),
            MongoMathExpression math => RenderMath(math, placeholders, elementVariable),
            MongoTrimExpression trim => RenderTrim(trim, placeholders, elementVariable),
            MongoSubstringExpression substring => RenderSubstring(substring, placeholders, elementVariable),
            // $cmp orders missing below null, where string.Compare(null, null) is 0, so a stored field compared with
            // an operand that may be null reads missing as null. Unlike $eq/$ne this applies inside element scopes too
            // (that exception only agrees with driver-LINQ's element-scope equality).
            MongoStringCompareExpression cmp
                => new BsonDocument("$cmp", new BsonArray
                {
                    MissingAsNullWhenOtherMayBeNull(cmp.Left, cmp.Right, RenderBranch(cmp.Left, placeholders, elementVariable)),
                    MissingAsNullWhenOtherMayBeNull(cmp.Right, cmp.Left, RenderBranch(cmp.Right, placeholders, elementVariable))
                }),
            MongoReplaceExpression replace
                => new BsonDocument("$replaceAll", new BsonDocument
                {
                    { "input", RenderBranch(replace.Input, placeholders, elementVariable) },
                    { "find", RenderBranch(replace.Find, placeholders, elementVariable) },
                    { "replacement", IfNull(RenderBranch(replace.Replacement, placeholders, elementVariable), "") }
                }),
            MongoStringFirstOrLastExpression firstOrLast
                => RenderStringFirstOrLast(firstOrLast, placeholders, elementVariable, nullForNullSource: firstOrLast.IsNullable),
            MongoQuantifierExpression quantifier => RenderQuantifier(quantifier, placeholders, elementVariable),
            // Members go through RenderBranch so constants/parameters get $literal-wrapped; otherwise MongoDB reads a
            // bare number/bool as an inclusion flag and a "$"-prefixed string as a field path.
            MongoDocumentConstructionExpression construction
                => new BsonDocument(construction.Members.Select(
                    m => new BsonElement(m.MemberName, RenderBranch(m.Value, placeholders, elementVariable)))),
            // $concat answers null if any operand is null or missing; C# (and EF) concatenation reads null as "".
            MongoValueTextExpression text => RenderValueText(text, placeholders, elementVariable),
            MongoConcatExpression concat
                => new BsonDocument("$concat",
                    new BsonArray(concat.Operands.Select(o => ConcatOperandMayBeNull(o)
                        ? IfNull(RenderOperand(o, placeholders, elementVariable), "")
                        : RenderOperand(o, placeholders, elementVariable)))),
            // Any Term shape: callers are in aggregation scopes with no $regularExpression alternative.
            MongoRegexExpression regex => RenderRegexAsExpr(regex, placeholders, elementVariable),
            // Only ever a top-level $eq/$ne operand, unlike MongoValueListExpression.
            MongoTupleExpression tuple
                => new BsonArray(tuple.Elements.Select(e => RenderOperand(e, placeholders, elementVariable))),
            _ => throw new NativeTranslationNotSupportedException(
                $"MongoAggregationExpressionRenderer does not support node type '{node.GetType().Name}'.")
        };

    /// <summary>
    /// Whether <see cref="Render"/> would render <paramref name="node"/> without throwing; change both together.
    /// </summary>
    /// <remarks>
    /// Only consult it where a render-time throw has no fallback (e.g. <c>NativeSlotPopulator.TryTranslateComputedSortKey</c>).
    /// The filtered-count branch of <see cref="MongoExpressionTranslator"/> deliberately doesn't: its render-time throw
    /// is caught by <c>TryBuildPipeline</c> and falls back to driver-LINQ, whereas a translate-time decline hard-fails
    /// in every mode.
    /// </remarks>
    public static bool CanRender(MongoExpression node)
        => node switch
        {
            _ when MongoConstructedDateExpression.IsMisreadBy(node) => false,
            MongoFieldExpression or MongoElementRefExpression or MongoOuterFieldExpression or MongoLookupNullCheckExpression => true,
            MongoElementNullCheckExpression => true,
            // Only built inside an element predicate (rendered with the scope's variable); see the Render arm.
            MongoCurrentElementNullCheckExpression or MongoCurrentElementExpression => true,
            MongoArrayExpression array => CanRenderArray(array),
            MongoArrayItemExpression arrayItem
                => CanRenderArray(arrayItem.Array) && (arrayItem.Index is null || CanRender(arrayItem.Index)),
            MongoArrayAggregateExpression aggregate => CanRenderArray(aggregate.Array),
            MongoArrayAnyExpression any => CanRenderArrayAny(any),
            MongoNumericTypeBracketExpression => true,
            MongoConstantExpression or MongoParameterExpression => true,
            MongoBinaryExpression binary
                => IsRenderableOperator(binary.Operator) && CanRender(binary.Left) && CanRender(binary.Right),
            MongoSizeExpression => true,
            MongoArrayReduceExpression => true,
            MongoFieldPresenceExpression => true,
            MongoFilteredSizeExpression filtered => CanRender(filtered.ElementPredicate),
            MongoMappedArrayReduceExpression mappedReduce => CanRender(mappedReduce.ElementExpression)
                && (mappedReduce.ResultExpression is null || CanRender(mappedReduce.ResultExpression)),
            MongoInExpression inExpr => MongoValueRenderer.IsRenderableInValues(inExpr.Values),
            MongoArrayContainsExpression arrayContains => arrayContains.Value is MongoConstantExpression or MongoParameterExpression,
            MongoComputedInExpression computedIn
                => CanRender(computedIn.Needle) && MongoValueRenderer.IsRenderableInValues(computedIn.Values),
            // A converted bool is compared with its stored true rather than truthiness-tested; see RenderUnary.
            MongoUnaryExpression { Operator: MongoUnaryOperator.Not } unary => CanRender(unary.Operand),
            MongoUnaryExpression { Operator: MongoUnaryOperator.BitNot } bitNot => CanRender(bitNot.Operand),
            MongoConvertExpression convert
                => convert.RenderedOperator is not null && CanRender(convert.Operand),
            MongoConditionalExpression conditional
                => CanRender(conditional.Test) && !YieldsConvertedBool(conditional.Test) && CanRender(conditional.IfTrue) && CanRender(conditional.IfFalse),
            MongoCoalesceExpression coalesce => CanRender(coalesce.Left) && CanRender(coalesce.Right),
            MongoDateTimeOffsetLocalExpression local => CanRender(local.Operand),
            MongoClockExpression => true,
            MongoClockOffsetExpression clockOffset
                => CanRender(clockOffset.Instant) && (clockOffset.OffsetMinutes is null || CanRender(clockOffset.OffsetMinutes)),
            MongoTimeZoneExpression timeZone => CanRender(timeZone.Operand),
            MongoDatePartExpression datePart => CanRender(datePart.Operand),
            MongoDateAddExpression dateAdd => CanRender(dateAdd.StartDate) && CanRender(dateAdd.Amount),
            MongoConstructedDateExpression constructed => constructed.Parts.All(CanRender),
            MongoStringIndexOfExpression indexOf => CanRender(indexOf.Haystack) && CanRender(indexOf.Needle)
                && (indexOf.Start is null || CanRender(indexOf.Start)),
            MongoStringLengthExpression length => CanRender(length.Operand),
            MongoInstantExpression instant => CanRender(instant.Operand),
            MongoMathExpression math => math.Operands.All(CanRender),
            MongoTrimExpression trim => CanRender(trim.Source) && (trim.Chars is null || CanRender(trim.Chars)),
            MongoSubstringExpression s => CanRender(s.Source) && CanRender(s.Start) && (s.Length is null || CanRender(s.Length)),
            MongoReplaceExpression replace => CanRender(replace.Input) && CanRender(replace.Find) && CanRender(replace.Replacement),
            MongoStringCompareExpression cmp => CanRender(cmp.Left) && CanRender(cmp.Right),
            MongoStringFirstOrLastExpression firstOrLast => CanRender(firstOrLast.Source),
            MongoQuantifierExpression quantifier => CanRender(quantifier.ArrayPath) && CanRender(quantifier.ElementPredicate),
            MongoConcatExpression concat => concat.Operands.All(CanRender),
            MongoValueTextExpression text => CanRender(text.Operand),
            // Relies on RenderRegexAsExpr's switch staying exhaustive; a new MongoRegexKind must be added to both.
            // Like renders only via $regexMatch with a constant/parameter term (RenderLiteralRegexAsExpr); any other
            // term must decline here rather than crash there.
            MongoRegexExpression { Kind: MongoRegexKind.Like, Term: not (MongoConstantExpression { Value: string } or MongoParameterExpression) } => false,
            // Exact has a constant string or a captured term; field-to-field throws.
            MongoRegexExpression { Kind: MongoRegexKind.Exact } exact
                => exact.Term is MongoConstantExpression { Value: string } or MongoParameterExpression
                   && (exact.NullOperand is null || CanRender(exact.NullOperand)),
            // Pattern: a constant string, string parameter or string field term (EF-247); $regexMatch accepts all three.
            MongoRegexExpression { Kind: MongoRegexKind.Pattern } pattern
                => CanRender(pattern.Field)
                   && (pattern.Term is MongoConstantExpression { Value: string } or MongoParameterExpression or MongoFieldExpression)
                   && CanRender(pattern.Term),
            MongoRegexExpression regex => CanRender(regex.Field) && CanRender(regex.Term),
            MongoTupleExpression tuple => tuple.Elements.All(CanRender),
            MongoDocumentConstructionExpression construction => construction.Members.All(m => CanRender(m.Value)),
            _ => false
        };

    // Must match RenderBinary's switch (currently every MongoBinaryOperator); re-check when either changes.
    private static bool IsRenderableOperator(MongoBinaryOperator op)
        => op is MongoBinaryOperator.Equal
            or MongoBinaryOperator.NotEqual
            or MongoBinaryOperator.LessThan
            or MongoBinaryOperator.LessThanOrEqual
            or MongoBinaryOperator.GreaterThan
            or MongoBinaryOperator.GreaterThanOrEqual
            or MongoBinaryOperator.AndAlso
            or MongoBinaryOperator.OrElse
            or MongoBinaryOperator.Add
            or MongoBinaryOperator.Subtract
            or MongoBinaryOperator.Multiply
            or MongoBinaryOperator.Divide
            or MongoBinaryOperator.IntegerDivide
            or MongoBinaryOperator.LongDivide
            or MongoBinaryOperator.Modulo
            or MongoBinaryOperator.BitAnd
            or MongoBinaryOperator.BitOr
            or MongoBinaryOperator.BitXor;

    private static BsonValue FieldRef(string path, string? elementVariable)
        => elementVariable is null ? "$" + path : "$$" + elementVariable + "." + path;

    // Per-level names ("e", "ee", ...) stay distinct without a counter and lowercase-initial, as the server requires.
    private static string NestedElementVariable(string? elementVariable)
        => elementVariable is null ? "e" : elementVariable + "e";

    internal static BsonDocument IfNull(BsonValue value, BsonValue replacement)
        => new("$ifNull", new BsonArray { value, replacement });

    /// <summary>
    /// <see cref="Render"/>, with a constant/parameter <paramref name="node"/> <c>$literal</c>-wrapped, for every value
    /// position where a bare value would be misread (<c>$cond</c>/<c>$ifNull</c> branch, <c>$project</c>/<c>$set</c>
    /// field, <c>$group</c> <c>_id</c> part or accumulator operand).
    /// </summary>
    /// <remarks>
    /// An unwrapped "$"-prefixed string is read as a field path (<c>OrderBy(x => "$Label")</c> would sort by that
    /// field), and <c>$project</c> reads a bare number/bool as an inclusion flag (<c>Select(x => 0)</c> would abort).
    /// <c>MongoPipelineFactory.SubstituteValue</c> still finds a sentinel inside <c>{ "$literal": &lt;sentinel&gt; }</c>.
    /// </remarks>
    internal static BsonValue RenderBranch(MongoExpression node, PlaceholderTable placeholders, string? elementVariable = null)
    {
        var rendered = Render(node, placeholders, elementVariable);
        return node is MongoConstantExpression or MongoParameterExpression
            ? new BsonDocument("$literal", rendered)
            : rendered;
    }

    // A constant is wrapped only when its BSON would otherwise be evaluated as an expression (string, array,
    // document), so numeric operands stay bare; a parameter's value is only known per execution, so always wrapped.
    internal static BsonValue RenderOperand(MongoExpression node, PlaceholderTable placeholders, string? elementVariable = null)
    {
        var rendered = Render(node, placeholders, elementVariable);
        return node is MongoParameterExpression
               || (node is MongoConstantExpression && rendered is BsonString or BsonArray or BsonDocument)
            ? new BsonDocument("$literal", rendered)
            : rendered;
    }

    // $dayOfWeek is 1 (Sunday)..7; .NET DayOfWeek is 0..6. Omitting the subtraction shifts every day by one.
    private static BsonValue RenderDatePart(MongoDatePartExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        // A DateTimeOffset's time of day comes from its stored local-clock "Ticks" (exact), not from the millisecond BSON date.
        if (node.Part == MongoDatePart.TimeOfDayTicks)
        {
            return node.Operand is MongoDateTimeOffsetLocalExpression ticksSource
                ? new BsonDocument("$mod", new BsonArray
                {
                    FieldRef(ticksSource.Operand.ElementName + ".Ticks", elementVariable),
                    new BsonInt64(TimeSpan.TicksPerDay)
                })
                : throw new NativeTranslationNotSupportedException($"{nameof(MongoDatePart.TimeOfDayTicks)} needs a stored DateTimeOffset operand.");
        }

        var operand = Render(node.Operand, placeholders, elementVariable);
        return node.Part switch
        {
            MongoDatePart.Year => new BsonDocument("$year", operand),
            MongoDatePart.Month => new BsonDocument("$month", operand),
            MongoDatePart.Day => new BsonDocument("$dayOfMonth", operand),
            MongoDatePart.Hour => new BsonDocument("$hour", operand),
            MongoDatePart.Minute => new BsonDocument("$minute", operand),
            MongoDatePart.Second => new BsonDocument("$second", operand),
            MongoDatePart.Millisecond => new BsonDocument("$millisecond", operand),
            MongoDatePart.DayOfYear => new BsonDocument("$dayOfYear", operand),
            MongoDatePart.DayOfWeek
                => new BsonDocument("$subtract", new BsonArray { new BsonDocument("$dayOfWeek", operand), 1 }),
            // A DateOnly is stored as midnight UTC.
            MongoDatePart.Date or MongoDatePart.CalendarDate
                => new BsonDocument("$dateTrunc", new BsonDocument { { "date", operand }, { "unit", "day" } }),
            // Ticks since midnight, which is what the default TimeSpan serializer reads a number as.
            MongoDatePart.TimeOfDay => new BsonDocument("$multiply", new BsonArray
            {
                new BsonDocument("$dateDiff", new BsonDocument
                {
                    { "startDate", new BsonDocument("$dateTrunc", new BsonDocument { { "date", operand }, { "unit", "day" } }) },
                    { "endDate", operand },
                    { "unit", "millisecond" }
                }),
                new BsonInt64(TimeSpan.TicksPerMillisecond)
            }),
            _ => throw new NativeTranslationNotSupportedException($"Unhandled {nameof(MongoDatePart)} '{node.Part}'.")
        };
    }

    private static BsonValue RenderMath(
        MongoMathExpression node, PlaceholderTable placeholders, string? elementVariable, string? presentPath = null)
    {
        BsonValue Arg(int i) => Render(node.Operands[i], placeholders, elementVariable);

        return node.Function switch
        {
            MongoMathFunction.Abs => new BsonDocument("$abs", Arg(0)),
            MongoMathFunction.Ceiling => new BsonDocument("$ceil", Arg(0)),
            MongoMathFunction.Floor => new BsonDocument("$floor", Arg(0)),
            MongoMathFunction.Exp => new BsonDocument("$exp", Arg(0)),
            MongoMathFunction.Sqrt => new BsonDocument("$sqrt", Arg(0)),
            MongoMathFunction.Truncate => new BsonDocument("$trunc", Arg(0)),
            MongoMathFunction.Round => new BsonDocument("$round", Arg(0)),
            MongoMathFunction.RoundDigits => new BsonDocument("$round", new BsonArray { Arg(0), Arg(1) }),
            MongoMathFunction.Ln => new BsonDocument("$ln", Arg(0)),
            MongoMathFunction.Log10 => new BsonDocument("$log10", Arg(0)),
            MongoMathFunction.Log2 => new BsonDocument("$log", new BsonArray { Arg(0), 2 }),
            MongoMathFunction.LogNewBase => new BsonDocument("$log", new BsonArray { Arg(0), Arg(1) }),
            MongoMathFunction.Sign => RenderNullPropagatingMath(node, placeholders, elementVariable, presentPath, args => new BsonDocument("$switch", new BsonDocument
            {
                {
                    "branches", new BsonArray
                    {
                        new BsonDocument { { "case", new BsonDocument("$gt", new BsonArray { args[0], 0 }) }, { "then", 1 } },
                        new BsonDocument { { "case", new BsonDocument("$lt", new BsonArray { args[0].DeepClone(), 0 }) }, { "then", -1 } }
                    }
                },
                { "default", 0 }
            })),
            MongoMathFunction.Pow => new BsonDocument("$pow", new BsonArray { Arg(0), Arg(1) }),
            MongoMathFunction.Atan2 => new BsonDocument("$atan2", new BsonArray { Arg(0), Arg(1) }),
            MongoMathFunction.Max => RenderNullPropagatingMath(node, placeholders, elementVariable, presentPath, args => new BsonDocument("$max", new BsonArray(args))),
            MongoMathFunction.Min => RenderNullPropagatingMath(node, placeholders, elementVariable, presentPath, args => new BsonDocument("$min", new BsonArray(args))),
            MongoMathFunction.DegreesToRadians => new BsonDocument("$degreesToRadians", Arg(0)),
            MongoMathFunction.RadiansToDegrees => new BsonDocument("$radiansToDegrees", Arg(0)),
            MongoMathFunction.Acos => new BsonDocument("$acos", Arg(0)),
            MongoMathFunction.Acosh => new BsonDocument("$acosh", Arg(0)),
            MongoMathFunction.Asin => new BsonDocument("$asin", Arg(0)),
            MongoMathFunction.Asinh => new BsonDocument("$asinh", Arg(0)),
            MongoMathFunction.Atan => new BsonDocument("$atan", Arg(0)),
            MongoMathFunction.Atanh => new BsonDocument("$atanh", Arg(0)),
            MongoMathFunction.Cos => new BsonDocument("$cos", Arg(0)),
            MongoMathFunction.Cosh => new BsonDocument("$cosh", Arg(0)),
            MongoMathFunction.Sin => new BsonDocument("$sin", Arg(0)),
            MongoMathFunction.Sinh => new BsonDocument("$sinh", Arg(0)),
            MongoMathFunction.Tan => new BsonDocument("$tan", Arg(0)),
            MongoMathFunction.Tanh => new BsonDocument("$tanh", Arg(0)),
            _ => throw new NativeTranslationNotSupportedException(
                $"Unhandled {nameof(MongoMathFunction)} '{node.Function}'.")
        };
    }

    // $max and $min skip a null, and Sign's $switch orders it below 0, where every other function answers null for it: null if an operand is, or if the reference or the owned
    // object that it belongs to isn't there (#588). A required value that only its document lacks is left to the operator, as before.
    private static BsonValue RenderNullPropagatingMath(
        MongoMathExpression node, PlaceholderTable placeholders, string? elementVariable, string? presentPath, Func<BsonValue[], BsonValue> render)
    {
        var rendered = render([.. node.Operands.Select(o => Render(o, placeholders, elementVariable))]);
        var tests = node.Operands.SelectMany(AbsenceTests).Distinct().ToList();
        return tests.Count == 0
            ? rendered
            : new BsonDocument("$cond", new BsonDocument { { "if", AnyOf(tests) }, { "then", BsonNull.Value }, { "else", rendered } });

        IEnumerable<BsonValue> AbsenceTests(MongoExpression operand)
        {
            switch (operand)
            {
                // Null for a null operand, so the operands tell.
                case MongoConvertExpression or MongoBinaryExpression { IsArithmetic: true } or MongoMathExpression or MongoDatePartExpression or MongoDateAddExpression
                    or MongoDateTimeOffsetLocalExpression or MongoInstantExpression:
                    return operand.Children.SelectMany(AbsenceTests);

                case MongoConditionalExpression conditional:
                    var ifTrue = AbsenceTests(conditional.IfTrue).Distinct().ToList();
                    var ifFalse = AbsenceTests(conditional.IfFalse).Distinct().ToList();
                    return ifTrue.Count + ifFalse.Count == 0
                        ? []
                        :
                        [
                            new BsonDocument("$cond", new BsonDocument
                            {
                                { "if", RenderBoolean(conditional.Test, placeholders, elementVariable) }, { "then", AnyOf(ifTrue) }, { "else", AnyOf(ifFalse) }
                            })
                        ];

                case MongoCoalesceExpression coalesce:
                    var fallback = AbsenceTests(coalesce.Right).Distinct().ToList();
                    return fallback.Count == 0
                        ? []
                        : [new BsonDocument("$and", new BsonArray { IsNull(Render(coalesce.Left, placeholders, elementVariable)), AnyOf(fallback) })];

                default:
                    var optional = FindOptionalObject(operand);
                    if (optional is not null && optional == presentPath && operand is not MongoOuterFieldExpression)
                    {
                        return [];
                    }

                    return optional is { } path
                        ? [IsNull(FieldRef(path, operand is MongoOuterFieldExpression ? null : elementVariable))]
                        : MayBeNullOperand(operand) || operand.AnyNode(n => FindOptionalObject(n) is not null)
                            ? [IsNull(Render(operand, placeholders, elementVariable))]
                            : [];
            }
        }

        static BsonValue AnyOf(List<BsonValue> tests)
            => tests.Count switch { 0 => false, 1 => tests[0], _ => new BsonDocument("$or", new BsonArray(tests)) };

        static BsonValue IsNull(BsonValue value)
            => new BsonDocument("$eq", new BsonArray { IfNull(value, BsonNull.Value), BsonNull.Value });
    }

    /// <summary>
    /// Whether <paramref name="node"/> is null, whatever its type, where an optional owned or complex object that a <c>Math.Max</c>, <c>Min</c> or <c>Sign</c> in it reads isn't
    /// there (<see cref="RenderNullPropagatingMath"/>). Not for a reference, which the callers know more about.
    /// </summary>
    internal static bool IsNullForMathOfOptionalObject(MongoExpression node)
    {
        return IsNull(node, [], isOperandOfMath: false);

        // proven: what the conditions around the node have proven to be there, as in `Math.Max(o.Home == null ? 0 : o.Home.Number, 5)`.
        static bool IsNull(MongoExpression node, IReadOnlyList<MongoExpression> proven, bool isOperandOfMath)
            => node switch
            {
                MongoMathExpression math
                    => math.Operands.Any(o => IsNull(o, proven, isOperandOfMath || !MongoGroupElementTranslator.IsNullPropagatingMathFunction(math.Function))),
                MongoConvertExpression or MongoBinaryExpression { IsArithmetic: true } or MongoUnaryExpression { Operator: MongoUnaryOperator.BitNot } or MongoDatePartExpression
                    or MongoDateAddExpression or MongoDateTimeOffsetLocalExpression or MongoInstantExpression or MongoConstructedDateExpression
                    => node.Children.Any(c => IsNull(c, proven, isOperandOfMath)),
                MongoConditionalExpression conditional
                    => IsNull(conditional.IfTrue, [.. proven, .. ProvenNonNullWhen(conditional.Test, true)], isOperandOfMath)
                       || IsNull(conditional.IfFalse, [.. proven, .. ProvenNonNullWhen(conditional.Test, false)], isOperandOfMath),
                MongoCoalesceExpression coalesce => IsNull(coalesce.Right, proven, isOperandOfMath),
                _ => isOperandOfMath && node.AnyNode(n => IsOptional(n, proven))
            };

        static bool IsOptional(MongoExpression node, IReadOnlyList<MongoExpression> proven)
            => FindOptionalObject(node) is { } path
               && !path.EndsWith("._id", StringComparison.Ordinal)
               && !proven.Any(p => p is MongoElementNullCheckExpression check && check.Path == path || p is MongoElementRefExpression element && element.Path == path);
    }

    // The path that is null or missing if the object that a stored value belongs to isn't there: that of an owned or complex object itself, and the key of a joined document, since
    // a $lookup nested in one that isn't there creates it without a key. Null for a value of the current document, for one that can be null itself, and for one that an earlier
    // stage gave another path: `N.Rank` after `Select(c => new { N = new { c.Rank } }).Distinct()` is no value of a document N.
    private static string? FindOptionalObject(MongoExpression node)
    {
        var (property, elementName) = node switch
        {
            MongoFieldExpression { NullSafe: false } field => (field.Property, field.ElementName),
            MongoOuterFieldExpression { NullSafe: false } outer => (outer.Property, outer.ElementName),
            // `o.Home.At.UtcDateTime`
            MongoElementRefExpression { NullSafe: false, ValueProperty: { } valueProperty } element => (valueProperty, element.Path),
            _ => (default(IProperty), "")
        };
        if (property is null || node is not MongoElementRefExpression && MayBeNull(node))
        {
            return null;
        }

        var segments = elementName.Split('.');
        var position = Array.LastIndexOf(segments, property.GetElementName());
        if (position > 0 && segments[position - 1] == "_id" && property.IsPrimaryKey())
        {
            position--;
        }

        if (position <= 0)
        {
            return null;
        }

        // The object itself if it or one that it is in is optional. Otherwise it is there if the document is, which a joined one may not be.
        var depth = position;
        IReadOnlyTypeBase type = property.DeclaringType;
        while (depth > 0)
        {
            switch (type)
            {
                case IReadOnlyComplexType { ComplexProperty: { IsCollection: false } complexProperty }:
                    if (complexProperty.IsNullable)
                    {
                        return string.Join('.', segments[..position]);
                    }

                    type = complexProperty.DeclaringType;
                    break;

                case IReadOnlyEntityType entityType when entityType.FindOwnership() is { IsUnique: true } ownership:
                    if (!ownership.IsRequiredDependent)
                    {
                        return string.Join('.', segments[..position]);
                    }

                    type = ownership.PrincipalEntityType;
                    break;

                default:
                    return segments[depth - 1].StartsWith(LookupExpression.LookupAliasPrefix, StringComparison.Ordinal)
                        ? string.Join('.', segments[..depth]) + "._id"
                        : null;
            }

            depth--;
        }

        return null;
    }

    // MongoDB's default $trim whitespace set differs from char.IsWhiteSpace (e.g. it includes U+0000), so the
    // zero-arg overload renders an explicit "chars".
    private static BsonValue RenderTrim(MongoTrimExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var op = node.Side switch
        {
            MongoTrimSide.Both => "$trim",
            MongoTrimSide.Start => "$ltrim",
            MongoTrimSide.End => "$rtrim",
            _ => throw new NativeTranslationNotSupportedException($"Unhandled {nameof(MongoTrimSide)} '{node.Side}'.")
        };

        var spec = new BsonDocument("input", RenderOperand(node.Source, placeholders, elementVariable));
        spec.Add(
            "chars",
            node.Chars is not null
                ? RenderOperand(node.Chars, placeholders, elementVariable)
                : DotNetWhitespaceChars);

        return new BsonDocument(op, spec);
    }

    // No length means "to the end". $strLenCP is a server error over a null/missing source, so it measures
    // { $ifNull: [source, ""] }.
    private static BsonValue RenderSubstring(MongoSubstringExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var source = RenderBranch(node.Source, placeholders, elementVariable);
        var start = Render(node.Start, placeholders, elementVariable);
        var length = node.Length is not null
            ? Render(node.Length, placeholders, elementVariable)
            : new BsonDocument("$subtract", new BsonArray
            {
                new BsonDocument("$strLenCP", IfNull(source, "")), start
            });
        return NullPropagating(
            new BsonDocument("$substrCP", new BsonArray { source, start, length }), (node.Source, source));
    }

    // $subtract and $multiply are null for a null or missing operand, and so is an element of a document that isn't there.
    private static BsonValue RenderInstant(MongoInstantExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var date = Render(node.Operand, placeholders, elementVariable);
        return date is BsonString path
            ? InstantAt(path.Value)
            : new BsonDocument("$let", new BsonDocument { { "vars", new BsonDocument("date", date) }, { "in", InstantAt("$$date") } });

        BsonDocument InstantAt(string at)
            => node.IsKey ? RenderInstantKeyAt(at) : WhenDocument(at, RenderInstantAt(at), BsonNull.Value);
    }

    /// <summary>
    /// What the <see cref="DateTimeOffset"/> stored at the path is compared by with others: its exact instant, or what is stored if that isn't the
    /// document with the ticks and the offset. Null for nothing.
    /// </summary>
    internal static BsonDocument RenderInstantKeyAt(string path)
        => WhenDocument(
            path, new BsonDocument("$ifNull", new BsonArray { RenderInstantAt(path), path }), IfNull(path, BsonNull.Value));

    /// <summary><paramref name="then"/> if a document is stored at the path. A number operator over anything else is a server error.</summary>
    internal static BsonDocument WhenDocument(string path, BsonValue then, BsonValue otherwise)
        => new("$cond", new BsonArray
        {
            new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", path), "object" }), then, otherwise
        });

    private static BsonDocument RenderInstantAt(string path)
        => new("$subtract", new BsonArray
        {
            path + ".Ticks", new BsonDocument("$multiply", new BsonArray { path + ".Offset", TimeSpan.TicksPerMinute })
        });

    private static BsonValue RenderLength(MongoStringLengthExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var operand = RenderOperand(node.Operand, placeholders, elementVariable);
        return node.IsBinary
            ? new BsonDocument("$binarySize", operand)
            : NullPropagating(new BsonDocument("$strLenCP", operand), (node.Operand, operand));
    }

    // $indexOfCP already answers null for a null/missing haystack, but a null/missing needle is a server error.
    private static BsonValue RenderIndexOf(MongoStringIndexOfExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var haystack = RenderOperand(node.Haystack, placeholders, elementVariable);
        var needle = RenderBranch(node.Needle, placeholders, elementVariable);
        var args = new BsonArray { haystack, needle };
        if (node.Start is not null)
            args.Add(Render(node.Start, placeholders, elementVariable));

        return NullPropagating(new BsonDocument("$indexOfCP", args), (node.Needle, needle));
    }

    // The operand is null in neither case, so a null or missing one falls to the default, where $toString of it is null.
    private static BsonValue RenderValueText(MongoValueTextExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var operand = RenderOperand(node.Operand, placeholders, elementVariable);
        return operand is BsonString path
            ? Text(path.Value)
            : new BsonDocument("$let", new BsonDocument { { "vars", new BsonDocument("value", operand) }, { "in", Text("$$value") } });

        BsonValue Text(string value)
        {
            var branches = new BsonArray(node.Texts.Select(text => new BsonDocument
            {
                { "case", new BsonDocument("$eq", new BsonArray { value, text.Stored }) },
                { "then", new BsonDocument("$literal", text.Text) }
            }));
            var other = node.ValueType == typeof(bool) ? (BsonValue)BsonNull.Value : new BsonDocument("$toString", value);

            // $switch needs a branch, and an enum may have no names.
            return branches.Count == 0 ? other : new BsonDocument("$switch", new BsonDocument { { "branches", branches }, { "default", other } });
        }
    }

    // Narrower than MayBeNull for two shapes that can't be null: $toString of a non-null constant, and string.Join's
    // elements already coalesced to a constant. Not $toString of a non-nullable field: it may be missing (an
    // unmatched join side), answering null.
    private static bool ConcatOperandMayBeNull(MongoExpression operand)
        => operand is not (MongoConvertExpression { Operand: MongoConstantExpression { Value: not null } }
               or MongoCoalesceExpression { Right: MongoConstantExpression { Value: not null } })
           && MayBeNull(operand);

    // C#/EF null propagation for a member-style string call (s.Substring(0, 1) is null for a null s) whose server
    // operator doesn't propagate null/missing: $substrCP answers "", $strLenCP and a $indexOfCP needle are server
    // errors ($binarySize does propagate). Wraps in a lazy $cond answering null when any operand that MayBeNull is null or missing. Operands'
    // rendered values are cloned, not re-rendered, so a parameter keeps a single placeholder-table entry. $trim,
    // $replaceAll, $toString and a $indexOfCP haystack already propagate and aren't wrapped.
    private static BsonValue NullPropagating(BsonValue rendered, params (MongoExpression Node, BsonValue Rendered)[] operands)
        => IfAnyNull(BsonNull.Value, rendered, operands);

    // $cond, because $and and $or may evaluate every operand, and so don't protect an operator that fails for null.
    private static BsonValue IfAnyNull(
        BsonValue whenNull, BsonValue rendered, params (MongoExpression Node, BsonValue Rendered)[] operands)
    {
        var tests = new BsonArray();
        foreach (var (node, operand) in operands)
        {
            if (MayBeNull(node))
                tests.Add(new BsonDocument("$eq", new BsonArray
                {
                    IfNull(operand.DeepClone(), BsonNull.Value), BsonNull.Value
                }));
        }

        return tests.Count == 0
            ? rendered
            : new BsonDocument("$cond", new BsonDocument
            {
                { "if", tests.Count == 1 ? tests[0] : new BsonDocument("$or", tests) },
                { "then", whenNull },
                { "else", rendered }
            });
    }

    // Every code point char.IsWhiteSpace accepts. Built from char values because U+2028/U+2029 are line terminators
    // even inside a C# string literal (CS1010).
    internal static readonly string DotNetWhitespaceChars = new(
    [
        '\u0009', '\u000A', '\u000B', '\u000C', '\u000D', ' ', '\u0085', ' ', ' ',
        ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ',
        (char)0x2028 /* LINE SEPARATOR */, (char)0x2029 /* PARAGRAPH SEPARATOR */, ' ', ' ', '　'
    ]);

    // A negative $substrCP start (Last on an empty string) is a server error, so both kinds gate on strLenCP == 0 via
    // $cond. Both branches yield a one-char string (the empty branch is "\0", not Int32 0) so a comparison against
    // '\0' never crosses BSON type brackets.
    // nullForNullSource: a comparison operand answers null for a null/missing source, as EF's comparison over a null
    // receiver does, and so does a cast to char?; elsewhere a null source behaves like empty and yields '\0'.
    private static BsonValue RenderStringFirstOrLast(
        MongoStringFirstOrLastExpression node, PlaceholderTable placeholders, string? elementVariable, bool nullForNullSource)
    {
        // $strLenCP errors on a null/missing source, so coalesce to "" first.
        var rawSource = RenderOperand(node.Source, placeholders, elementVariable);
        var source = IfNull(rawSource, "");
        var length = new BsonDocument("$strLenCP", source);
        var isEmpty = new BsonDocument("$eq", new BsonArray { length, 0 });

        BsonValue start = node.Kind switch
        {
            MongoStringFirstOrLastKind.First => 0,
            MongoStringFirstOrLastKind.Last => new BsonDocument("$subtract", new BsonArray { length, 1 }),
            _ => throw new NativeTranslationNotSupportedException(
                $"Unhandled {nameof(MongoStringFirstOrLastKind)} '{node.Kind}'.")
        };

        var extract = new BsonDocument("$substrCP", new BsonArray { source, start, 1 });

        var rendered = new BsonDocument("$cond", new BsonDocument
        {
            { "if", isEmpty },
            { "then", "\0" },
            { "else", extract }
        });

        return nullForNullSource ? NullPropagating(rendered, (node.Source, rawSource)) : rendered;
    }

    // As DateTimeOffsetSerializer writes it: the UTC instant, the ticks of the local time and the offset in minutes.
    private static BsonValue RenderClockOffset(MongoClockOffsetExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var instant = Render(node.Instant, placeholders, elementVariable);
        // A bare 0 in a $project means that the field is left out.
        BsonValue offset = node.OffsetMinutes switch
        {
            null => new BsonDocument("$literal", 0),
            MongoTimeZoneExpression timeZone => RenderTimeZone(timeZone, placeholders, elementVariable),
            _ => new BsonDocument("$toInt", Render(node.OffsetMinutes, placeholders, elementVariable))
        };

        var ticks = new BsonArray
        {
            new BsonDocument("$multiply", new BsonArray
            {
                new BsonDocument("$toLong", instant.DeepClone()), new BsonInt64(TimeSpan.TicksPerMillisecond)
            }),
            new BsonInt64(DateTime.UnixEpoch.Ticks)
        };

        if (node.OffsetMinutes is not null)
            ticks.Add(new BsonDocument("$multiply", new BsonArray { offset.DeepClone(), new BsonInt64(TimeSpan.TicksPerMinute) }));

        return new BsonDocument { { "DateTime", instant }, { "Ticks", new BsonDocument("$add", ticks) }, { "Offset", offset } };
    }

    private static BsonValue RenderTimeZone(MongoTimeZoneExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        // `DateTime.Today`: the server has an operator for midnight in a time zone.
        if (node is
            {
                Operation: MongoTimeZoneOperation.ToInstant,
                Operand: MongoDatePartExpression
                {
                    Part: MongoDatePart.Date,
                    Operand: MongoTimeZoneExpression { Operation: MongoTimeZoneOperation.ToClockTime } clockTime
                }
            }
            && clockTime.TimeZone == node.TimeZone)
        {
            return new BsonDocument("$dateTrunc", new BsonDocument
            {
                { "date", Render(clockTime.Operand, placeholders, elementVariable) }, { "unit", "day" }, { "timezone", node.TimeZone }
            });
        }

        // The server has no operator that converts, but it writes and reads a date in a time zone.
        var operand = Render(node.Operand, placeholders, elementVariable);
        const string dateAndTime = "%Y-%m-%dT%H:%M:%S.%L";
        return node.Operation switch
        {
            MongoTimeZoneOperation.ToClockTime
                => new BsonDocument("$dateFromString", new BsonDocument("dateString", DateToString(dateAndTime, inTimeZone: true))),
            MongoTimeZoneOperation.ToInstant
                => new BsonDocument("$dateFromString", new BsonDocument
                {
                    { "dateString", DateToString(dateAndTime, inTimeZone: false) }, { "timezone", node.TimeZone }
                }),
            MongoTimeZoneOperation.OffsetMinutes => new BsonDocument("$toInt", DateToString("%Z", inTimeZone: true)),
            _ => throw new NativeTranslationNotSupportedException($"Unhandled {nameof(MongoTimeZoneOperation)} '{node.Operation}'.")
        };

        BsonDocument DateToString(string format, bool inTimeZone)
            => new("$dateToString", new BsonDocument { { "date", operand }, { "format", format }, { "timezone", node.TimeZone, inTimeZone } });
    }

    private static readonly string[] DatePartNames = ["year", "month", "day", "hour", "minute", "second", "millisecond"];

    private static readonly string[] DatePartOperators = ["$year", "$month", "$dayOfMonth", "$hour", "$minute", "$second", "$millisecond"];

    private static BsonValue RenderConstructedDate(MongoConstructedDateExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var date = new BsonDocument("$dateFromParts", new BsonDocument(node.Parts.Select((_, i) => new BsonElement(DatePartNames[i], Part(i)))));
        if (!node.MayNotExist)
            return date;

        // A part that is out of range carries over into the others, so the date has other parts than it was made of. The server fails for a year that is out of
        // range by itself. There is no operator that fails with a message, so this converts the message to a date. It is null if a date that a part is taken from is
        // null, as the key is then, which fails when it is read. A stored number that is missing or null fails here. The date is
        // null then, and so are its parts, which a month and a day that are both null would be equal to, so the date itself is checked too.
        const string variable = "date";
        var checks = Enumerable.Range(1, node.Parts.Count - 1).Select(
            i => new BsonDocument("$eq", new BsonArray { new BsonDocument(DatePartOperators[i], "$$" + variable), Part(i) }))
            .Prepend(new BsonDocument("$ne", new BsonArray { "$$" + variable, BsonNull.Value }));
        var message = new BsonArray { "There is no such date: " };
        for (var i = 0; i < node.Parts.Count; i++)
        {
            if (i > 0)
                message.Add(i < 3 ? "-" : i == 3 ? " " : i == 6 ? "." : ":");
            var text = new BsonDocument("$toString", Part(i));
            message.Add(MongoConstructedDateExpression.IsStoredNumber(node.Parts[i]) ? IfNull(text, "null") : text);
        }

        return new BsonDocument("$let", new BsonDocument
        {
            { "vars", new BsonDocument(variable, date) },
            {
                "in", new BsonDocument("$cond", new BsonArray
                {
                    new BsonDocument("$and", new BsonArray(checks)), "$$" + variable, new BsonDocument("$toDate", new BsonDocument("$concat", message))
                })
            }
        });

        BsonValue Part(int i) => Render(node.Parts[i], placeholders, elementVariable);
    }

    private static BsonValue RenderDateAdd(MongoDateAddExpression node, PlaceholderTable placeholders, string? elementVariable)
        => new BsonDocument("$dateAdd", new BsonDocument
        {
            { "startDate", Render(node.StartDate, placeholders, elementVariable) },
            { "unit", UnitName(node.Unit) },
            { "amount", Render(node.Amount, placeholders, elementVariable) }
        });

    private static string UnitName(MongoDateAddUnit unit)
        => unit switch
        {
            MongoDateAddUnit.Year => "year",
            MongoDateAddUnit.Month => "month",
            MongoDateAddUnit.Day => "day",
            MongoDateAddUnit.Hour => "hour",
            MongoDateAddUnit.Minute => "minute",
            MongoDateAddUnit.Second => "second",
            MongoDateAddUnit.Millisecond => "millisecond",
            _ => throw new NativeTranslationNotSupportedException($"Unhandled {nameof(MongoDateAddUnit)} '{unit}'.")
        };

    // $size over a missing or null array is a server error, so an embedded path is $ifNull-wrapped (count 0, as
    // LINQ answers). A $lookup alias is always an array and keeps the plain form.
    private static BsonValue RenderSize(MongoSizeExpression size, string? elementVariable)
        => size.CountSource is { RendersAsCount: true }
            // The lookup holds [{ n: <count> }], or [] when nothing matched: that is a count of 0.
            ? IfNull(
                new BsonDocument("$arrayElemAt",
                    new BsonArray { FieldRef(size.FieldName + "." + LookupExpression.CountField, elementVariable), 0 }),
                0)
            : size.NullSafe
            ? new BsonDocument("$size",
                IfNull(FieldRef(size.FieldName, elementVariable), new BsonArray()))
            : new BsonDocument("$size", FieldRef(size.FieldName, elementVariable));

    // Presence by $type, which tells a missing element from a null one; a bare comparison to null can't.
    private static BsonValue RenderFieldPresence(MongoFieldPresenceExpression presence, string? elementVariable)
    {
        var type = new BsonDocument("$type", FieldRef(presence.Path, elementVariable));
        var nullOrMissing = new BsonDocument("$in", new BsonArray { type, new BsonArray { "null", "missing" } });
        return presence.Kind switch
        {
            MongoFieldPresence.Exists => new BsonDocument("$ne", new BsonArray { type, "missing" }),
            MongoFieldPresence.Missing => new BsonDocument("$eq", new BsonArray { type, "missing" }),
            MongoFieldPresence.NullOrMissing => nullOrMissing,
            _ => new BsonDocument("$not", new BsonArray { nullOrMissing })
        };
    }

    private static BsonValue RenderFilteredSize(
        MongoFilteredSizeExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var variable = NestedElementVariable(elementVariable);

        return new BsonDocument("$size",
            new BsonDocument("$filter", new BsonDocument
            {
                // $filter over a missing or null array is a server error.
                { "input", IfNull(FieldRef(node.ArrayPath, elementVariable), new BsonArray()) },
                { "as", variable },
                { "cond", RenderBoolean(node.ElementPredicate, placeholders, variable) }
            }));
    }

    private static BsonValue RenderMappedArrayReduce(
        MongoMappedArrayReduceExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var variable = NestedElementVariable(elementVariable);

        if (node.IsElementSelection)
            return RenderElementSelection(node, placeholders, elementVariable, variable);

        return new BsonDocument(node.OperatorName, new BsonDocument("$map", new BsonDocument
        {
            // $map over a missing or null array is a server error; [] reduces to 0 ($sum) or null, as LINQ answers.
            { "input", IfNull(FieldRef(node.ArrayPath, elementVariable), new BsonArray()) },
            { "as", variable },
            { "in", RenderBranch(node.ElementExpression, placeholders, variable) }
        }));
    }

    // MinBy/MaxBy(key).Member: each element becomes a { k: key, m: member } pair, and a $reduce keeps the first pair with the smallest (largest)
    // key. The comparison is strict, so a later element with an equal key never replaces the earlier one, as in LINQ. An empty array leaves
    // the initial null, and `$$best.m` of null is null.
    private static BsonValue RenderElementSelection(
        MongoMappedArrayReduceExpression node, PlaceholderTable placeholders, string? elementVariable, string variable)
    {
        var comparison = node.OperatorName == MongoMappedArrayReduceExpression.MinByOperator ? "$lt" : "$gt";

        var pairs = new BsonDocument("$map", new BsonDocument
        {
            // $map over a missing or null array is a server error.
            { "input", IfNull(FieldRef(node.ArrayPath, elementVariable), new BsonArray()) },
            { "as", variable },
            {
                "in", new BsonDocument
                {
                    { "k", RenderBranch(node.ElementExpression, placeholders, variable) },
                    { "m", RenderBranch(node.ResultExpression!, placeholders, variable) }
                }
            }
        });

        var reduce = new BsonDocument("$reduce", new BsonDocument
        {
            { "input", pairs },
            { "initialValue", BsonNull.Value },
            {
                "in", new BsonDocument("$cond", new BsonArray
                {
                    new BsonDocument("$or", new BsonArray
                    {
                        new BsonDocument("$eq", new BsonArray { "$$value", BsonNull.Value }),
                        new BsonDocument(comparison, new BsonArray { "$$this.k", "$$value.k" })
                    }),
                    "$$this",
                    "$$value"
                })
            }
        });

        // `$$best.m` of a null `best` (no element) is MISSING, not null, and `$eq: [missing, null]` is false: coalesce, so an empty group
        // is the null LINQ compares with. (A member that is itself missing in the selected element reads as null here too.)
        return new BsonDocument("$let", new BsonDocument
        {
            { "vars", new BsonDocument("best", reduce) },
            { "in", IfNull("$$best.m", BsonNull.Value) }
        });
    }

    private static BsonValue RenderQuantifier(
        MongoQuantifierExpression node, PlaceholderTable placeholders, string? elementVariable)
    {
        var variable = NestedElementVariable(elementVariable);


        var map = new BsonDocument("$map", new BsonDocument
        {
            // $map over a missing or null array is a server error; [] gives false/true, matching LINQ Any/All.
            { "input", IfNull(Render(node.ArrayPath, placeholders, elementVariable), new BsonArray()) },
            { "as", variable },
            { "in", RenderBoolean(node.ElementPredicate, placeholders, variable) }
        });

        var op = node.Kind == MongoExpressionTranslator.MongoQuantifierKind.All ? "$allElementsTrue" : "$anyElementTrue";
        return new BsonDocument(op, map);
    }

    // Constant/parameter terms render as $regexMatch (RenderLiteralRegexAsExpr). Other terms mirror the driver's
    // StartsWithContainsOrEndsWithMethodToAggregationExpressionTranslator.CreateAst, plus a null guard (#408).
    private static BsonValue RenderRegexAsExpr(MongoRegexExpression regex, PlaceholderTable placeholders, string? elementVariable)
    {
        var field = RenderOperand(regex.Field, placeholders, elementVariable);

        // Never the $toLower fold below for these: $toLower only folds ASCII, so an OrdinalIgnoreCase term would miss
        // a non-ASCII match ("École" vs "école"), whereas the regex "i" option is Unicode-correct.
        if (regex.Kind == MongoRegexKind.Exact
            || (regex.Kind is not (MongoRegexKind.IsMatch or MongoRegexKind.Pattern)
                && regex.Term is MongoConstantExpression { Value: string } or MongoParameterExpression))
            return RenderLiteralRegexAsExpr(regex, field, placeholders);

        // Pattern: options come from PatternOptions verbatim, never CaseInsensitive/$toLower.
        if (regex.Kind == MongoRegexKind.Pattern)
        {
            var patternTerm = RenderOperand(regex.Term, placeholders, elementVariable);
            var patternMatch = new BsonDocument("$regexMatch",
                new BsonDocument { { "input", field }, { "regex", patternTerm }, { "options", regex.PatternOptions } });
            return NotIf(regex.Negated, patternMatch);
        }

        var term = RenderOperand(regex.Term, placeholders, elementVariable);

        // $indexOfCP/$strLenCP have no case-insensitive option, so fold both operands through $toLower (ASCII-only;
        // unreachable today, as the translator declines a case-insensitive term that isn't a literal). IsMatch has its own "options".
        if (regex.CaseInsensitive && regex.Kind != MongoRegexKind.IsMatch)
        {
            field = new BsonDocument("$toLower", field);
            term = new BsonDocument("$toLower", term);
        }

        BsonValue test = regex.Kind switch
        {
            MongoRegexKind.StartsWith
                => new BsonDocument("$eq", new BsonArray { new BsonDocument("$indexOfCP", new BsonArray { field, term }), 0 }),
            MongoRegexKind.Contains
                => new BsonDocument("$gte", new BsonArray { new BsonDocument("$indexOfCP", new BsonArray { field, term }), 0 }),
            MongoRegexKind.EndsWith => RenderEndsWithAsExpr(field, term),
            // Roles are swapped (see MongoRegexKind.IsMatch): Field feeds "regex", Term feeds "input".
            MongoRegexKind.IsMatch => new BsonDocument("$regexMatch", new BsonDocument
            {
                { "input", term },
                { "regex", field },
                { "options", regex.CaseInsensitive ? "i" : "" }
            }),
            _ => throw new NativeTranslationNotSupportedException($"Unsupported {nameof(MongoRegexKind)} '{regex.Kind}'.")
        };

        // A null term is a server error for all three, and a null field for $strLenCP. Null matches nothing.
        test = regex.Kind switch
        {
            MongoRegexKind.IsMatch => test,
            MongoRegexKind.EndsWith => IfAnyNull(false, test, (regex.Term, term), (regex.Field, field)),
            _ => IfAnyNull(false, test, (regex.Term, term))
        };

        return NotIf(regex.Negated, test);
    }

    // Matches MongoQueryLanguageRenderer.RenderRegex's constant/parameter handling (including Like's "is"). A
    // field-to-field Exact term has no dialect form (the translator never builds one) and throws rather than
    // silently folding through $toLower.
    private static BsonValue RenderLiteralRegexAsExpr(MongoRegexExpression regex, BsonValue field, PlaceholderTable placeholders)
    {
        var options = MongoRegexPatternBuilder.GetOptions(regex);
        var (kind, negated) = MongoRegexPatternBuilder.Polarity(regex);
        BsonValue regexValue = regex.Term switch
        {
            MongoConstantExpression { Value: string literal } => new BsonRegularExpression(
                MongoRegexPatternBuilder.BuildPattern(literal, kind), options),
            MongoParameterExpression parameter => RenderRegexParameter(parameter, kind, options, placeholders),
            _ => throw new NativeTranslationNotSupportedException(
                $"MongoAggregationExpressionRenderer cannot render a field-to-field {nameof(MongoRegexKind)}."
                + $"{nameof(MongoRegexKind.Exact)} term.")
        };

        BsonValue test = new BsonDocument("$regexMatch", new BsonDocument { { "input", field }, { "regex", regexValue } });

        // A captured null matches a null or missing field; $regexMatch matches neither.
        if (regex.NullOperand is { } nullOperand)
        {
            test = new BsonDocument("$or", new BsonArray
            {
                new BsonDocument("$and", new BsonArray
                {
                    new BsonDocument("$eq", new BsonArray { RenderOperand(nullOperand, placeholders), BsonNull.Value }),
                    new BsonDocument("$eq", new BsonArray { IfNull(field, BsonNull.Value), BsonNull.Value })
                }),
                test
            });
        }

        return NotIf(negated, test);
    }

    private static BsonValue RenderRegexParameter(
        MongoParameterExpression parameter, MongoRegexKind kind, string options, PlaceholderTable placeholders)
    {
        if (parameter.RuntimeEvaluator is { } evaluator)
            placeholders.RegisterRuntimeEvaluator(parameter.Name, evaluator);

        return placeholders.CreateRegexPlaceholder(parameter.Name, kind, options);
    }

    // True iff start >= 0 and the text from start is the term, where start = strLenCP(field) - strLenCP(term), bound once via $let.
    // $indexOfCP doesn't find an empty term at the end of the text, where every text ends with it.
    private static BsonValue RenderEndsWithAsExpr(BsonValue field, BsonValue term)
    {
        var start = new BsonDocument("$subtract", new BsonArray
        {
            new BsonDocument("$strLenCP", field),
            new BsonDocument("$strLenCP", term)
        });

        var test = new BsonDocument("$and", new BsonArray
        {
            new BsonDocument("$gte", new BsonArray { "$$start", 0 }),
            new BsonDocument("$eq", new BsonArray
            {
                new BsonDocument("$substrCP", new BsonArray
                {
                    field, new BsonDocument("$max", new BsonArray { "$$start", 0 }), new BsonDocument("$strLenCP", term)
                }),
                term
            })
        });

        return new BsonDocument("$let", new BsonDocument
        {
            { "vars", new BsonDocument("start", start) },
            { "in", test }
        });
    }

    // A value that the server tests by truthiness ($and/$or, $filter, $map under $anyElementTrue, $cond). A converted bool can't be ("N" is
    // truthy), so it is compared with what is stored for true.
    private static BsonValue RenderBoolean(MongoExpression node, PlaceholderTable placeholders, string? elementVariable)
        => YieldsConvertedBool(node)
            ? throw new NativeTranslationNotSupportedException(
                "Cannot render a condition that yields the stored value of a converted bool: it does not use default BSON "
                + "serialization, and a condition is evaluated by truthiness, which would answer the wrong boolean.")
            : Render(MongoExpressionTranslator.AsBoolean(node), placeholders, elementVariable);

    // `(x.NFlag ?? false) ? a : b`: a coalesce one of whose sides is a converted bool yields its stored value.
    private static bool YieldsConvertedBool(MongoExpression node)
        => node is MongoCoalesceExpression coalesce && (IsConvertedBool(coalesce.Left) || IsConvertedBool(coalesce.Right));

    private static bool IsConvertedBool(MongoExpression node)
        => MongoExpressionTranslator.IsUnsafeTruthinessRoot(node, out _) || YieldsConvertedBool(node);

    // { $in: [needle, haystack] }; negation wraps in $not (the query dialect has $nin, this one doesn't).
    private static BsonValue RenderIn(MongoInExpression inExpr, PlaceholderTable placeholders, string? elementVariable)
    {
        // Through Render, so a NullSafe field (a complex element scope) is $ifNull'd like every other read:
        // aggregation $in doesn't equate MISSING with a null list member. A plain field renders the same FieldRef.
        var needle = Render(inExpr.Field, placeholders, elementVariable);
        if (MayContainNull(inExpr.Values))
            needle = MissingAsNull(inExpr.Field, needle);

        var haystack = new BsonDocument("$literal", MongoValueRenderer.RenderInValues(inExpr.Values, placeholders));
        return NotIf(inExpr.Negated, new BsonDocument("$in", new BsonArray { needle, haystack }));
    }

    // arrayField.Contains(value): { $in: [value, { $ifNull: [<array>, []] }] }; negation wraps in $not. The array is $ifNull'd to
    // empty because aggregation $in over a missing/null array is a server error that fails the whole query, and inside a
    // complex collection's element scope a NULL element (EF10 writes one as BSON null) reads every member as missing. An
    // empty array contains nothing, as an absent list does in the query dialect's `{ field: value }` (whose `$ne` complement
    // is true for a missing field, as the `$not` here is). The value is never null (the translator declines a null item).
    private static BsonValue RenderArrayContains(
        MongoArrayContainsExpression contains, PlaceholderTable placeholders, string? elementVariable)
    {
        var array = IfNull(FieldRef(contains.Field.ElementName, elementVariable), new BsonArray());
        var value = RenderBranch(contains.Value, placeholders, elementVariable);
        return NotIf(contains.Negated, new BsonDocument("$in", new BsonArray { value, array }));
    }

    // Only a null in the list tells a missing needle from a null one. A captured list's items are only known per execution.
    private static bool MayContainNull(MongoExpression values)
        => values switch
        {
            MongoConstantExpression { Value: System.Collections.IEnumerable items } => items.Cast<object?>().Any(item => item is null),
            _ => true
        };

    // Computed-needle variant of RenderIn.
    private static BsonValue RenderComputedIn(
        MongoComputedInExpression computedIn, PlaceholderTable placeholders, string? elementVariable)
    {
        var needle = Render(computedIn.Needle, placeholders, elementVariable);
        if (MayContainNull(computedIn.Values))
            needle = MissingAsNull(computedIn.Needle, needle);

        var haystack = new BsonDocument("$literal", MongoValueRenderer.RenderInValues(computedIn.Values, placeholders));
        return NotIf(computedIn.Negated, new BsonDocument("$in", new BsonArray { needle, haystack }));
    }

    private static BsonValue NotIf(bool negated, BsonValue test)
        => negated ? new BsonDocument("$not", new BsonArray { test }) : test;

    private static BsonValue RenderUnary(MongoUnaryExpression unary, PlaceholderTable placeholders, string? elementVariable)
    {
        if (unary.Operator == MongoUnaryOperator.BitNot)
            return new BsonDocument("$bitNot", Render(unary.Operand, placeholders, elementVariable));

        if (unary.Operator != MongoUnaryOperator.Not)
            throw new NativeTranslationNotSupportedException($"Unsupported unary operator '{unary.Operator}'.");

        // $not is truthiness-based, so it can't read a converted bool ("N" is truthy). Compare with what the converter stores for
        // true, as the query dialect does. $not over a comparison result is always correct.
        if (MongoExpressionTranslator.IsUnsafeTruthinessRoot(unary.Operand, out var converted))
        {
            return new BsonDocument("$ne", new BsonArray
            {
                Render(unary.Operand, placeholders, elementVariable),
                RenderBranch(new MongoConstantExpression(true, converted), placeholders, elementVariable)
            });
        }

        return new BsonDocument("$not", new BsonArray { Render(unary.Operand, placeholders, elementVariable) });
    }

    // The server keeps only 15 digits of a double that it converts to a Decimal128, and another client can have stored a long as a double. Not needed
    // for a value that can't be a double, or that is small enough for 15 digits.
    private static BsonValue ToLong(MongoExpression operand, BsonValue rendered)
        => operand is MongoConstantExpression or MongoParameterExpression or MongoDatePartExpression or MongoSizeExpression
               or MongoBinaryExpression { Operator: MongoBinaryOperator.IntegerDivide or MongoBinaryOperator.LongDivide }
           || operand is MongoConvertExpression convert && IsLongOrSmaller(convert.Type)
           || operand is MongoFieldExpression field && IsLongOrSmaller(field.Property.ClrType) && !IsLong(field.Property.ClrType)
            ? rendered
            : new BsonDocument("$toLong", rendered);

    private static bool IsLong(Type type)
        => type.UnwrapNullableType() is var number && (number == typeof(long) || number == typeof(ulong));

    private static bool IsLongOrSmaller(Type type)
        => IsLong(type) || type.UnwrapNullableType() is var number
            && (number == typeof(int) || number == typeof(uint) || number == typeof(short) || number == typeof(ushort)
                || number == typeof(byte) || number == typeof(sbyte));

    private static BsonValue RenderBinary(MongoBinaryExpression binary, PlaceholderTable placeholders, string? elementVariable)
    {
        if (binary.Operator is MongoBinaryOperator.AndAlso or MongoBinaryOperator.OrElse)
        {
            return new BsonDocument(binary.Operator == MongoBinaryOperator.AndAlso ? "$and" : "$or", new BsonArray
            {
                RenderBoolean(binary.Left, placeholders, elementVariable), RenderBoolean(binary.Right, placeholders, elementVariable)
            });
        }

        // C# integer division truncates, as $toLong does; $divide yields a double. See MongoBinaryOperator.IntegerDivide and LongDivide.
        if (binary.Operator is MongoBinaryOperator.IntegerDivide or MongoBinaryOperator.LongDivide)
        {
            var dividend = Render(binary.Left, placeholders, elementVariable);
            var divisor = Render(binary.Right, placeholders, elementVariable);
            if (binary.Operator == MongoBinaryOperator.LongDivide)
            {
                // One Decimal128 operand makes $divide calculate in decimal.
                dividend = new BsonDocument("$toDecimal", ToLong(binary.Left, dividend));
                divisor = ToLong(binary.Right, divisor);
            }

            return new BsonDocument("$toLong", new BsonDocument("$divide", new BsonArray { dividend, divisor }));
        }

        var op = binary.Operator switch
        {
            MongoBinaryOperator.Equal => "$eq",
            MongoBinaryOperator.NotEqual => "$ne",
            MongoBinaryOperator.LessThan => "$lt",
            MongoBinaryOperator.LessThanOrEqual => "$lte",
            MongoBinaryOperator.GreaterThan => "$gt",
            MongoBinaryOperator.GreaterThanOrEqual => "$gte",
            MongoBinaryOperator.Add => "$add",
            MongoBinaryOperator.Subtract => "$subtract",
            MongoBinaryOperator.Multiply => "$multiply",
            MongoBinaryOperator.Divide => "$divide",
            MongoBinaryOperator.Modulo => "$mod",
            MongoBinaryOperator.BitAnd => "$bitAnd",
            MongoBinaryOperator.BitOr => "$bitOr",
            MongoBinaryOperator.BitXor => "$bitXor",
            _ => throw new NativeTranslationNotSupportedException(
                $"Unsupported aggregation operator '{binary.Operator}'.")
        };

        var left = binary.IsComparison
            ? RenderComparisonOperand(binary.Left, placeholders, elementVariable)
            : Render(binary.Left, placeholders, elementVariable);
        var right = binary.IsComparison
            ? RenderComparisonOperand(binary.Right, placeholders, elementVariable)
            : Render(binary.Right, placeholders, elementVariable);

        // A missing member is null, at the root and in an element scope alike.
        if (binary.Operator is MongoBinaryOperator.Equal or MongoBinaryOperator.NotEqual)
        {
            left = MissingAsNullWhenOtherMayBeNull(binary.Left, binary.Right, left);
            right = MissingAsNullWhenOtherMayBeNull(binary.Right, binary.Left, right);
        }

        var rendered = new BsonDocument(op, new BsonArray { left, right });

        // Relational null-ordering guard (see LowerRelationalOperand), also applied in element scopes. Reuses the
        // operand's rendered value (cloned) rather than re-rendering, so a parameter keeps a single placeholder entry.
        return LowerRelationalOperand(binary) is { } lower
               && (MayBeNull(lower) || MayReadMissing(lower) || MissingComparesWithClock(binary, lower))
            ? new BsonDocument("$and", new BsonArray
            {
                new BsonDocument("$gt", new BsonArray
                {
                    (ReferenceEquals(lower, binary.Left) ? left : right).DeepClone(), BsonNull.Value
                }),
                rendered
            })
            : rendered;
    }

    // A string FirstOrDefault()/LastOrDefault() comparison operand renders null (not '\0') for a null/missing
    // receiver, as C#/EF compare the null: `== '\0'` is false, `!= '\0'` true. Negation stays exact.
    private static BsonValue RenderComparisonOperand(
        MongoExpression node, PlaceholderTable placeholders, string? elementVariable)
        => node is MongoStringFirstOrLastExpression firstOrLast
            ? RenderStringFirstOrLast(firstOrLast, placeholders, elementVariable, nullForNullSource: true)
            : RenderOperand(node, placeholders, elementVariable);

    // $eq/$ne/$cmp don't equate a missing field with null (the query dialect and .NET do), so a value that can be MISSING is read
    // as null unless the other side is a value that is never null. A comparison with a non-null constant is left bare: the answer
    // is the same, and an index can serve it. So is the root key, which every document has.
    private static BsonValue MissingAsNullWhenOtherMayBeNull(MongoExpression operand, MongoExpression other, BsonValue rendered)
        => other is MongoConstantExpression { Value: null } or MongoParameterExpression
           || (!IsRootPrimaryKey(operand) && (MayBeNull(other) || MayReadMissing(other)))
            ? MissingAsNull(operand, rendered)
            : rendered;

    private static BsonValue MissingAsNull(MongoExpression operand, BsonValue rendered)
        => CanAnswerMissing(operand) ? IfNull(rendered, BsonNull.Value) : rendered;

    /// <summary>
    /// Whether the rendered <paramref name="node"/> can itself be MISSING: a stored value, or an operator that hands one on.
    /// </summary>
    private static bool CanAnswerMissing(MongoExpression node)
        => node switch
        {
            MongoFieldExpression { NullSafe: false } or MongoOuterFieldExpression { NullSafe: false } => true,
            MongoElementRefExpression { NullSafe: false, Path: not MongoElementRefExpression.WholeRootDocumentPath } => true,
            MongoConditionalExpression conditional => CanAnswerMissing(conditional.IfTrue) || CanAnswerMissing(conditional.IfFalse),
            MongoCoalesceExpression coalesce => CanAnswerMissing(coalesce.Right),
            MongoArrayItemExpression => true,
            _ => false
        };

    /// <summary>
    /// <paramref name="rendered"/>, read as null where it is MISSING, for a value that documents are compared by (a set-operation
    /// operand). Left alone for the root key, which every document has, and for a non-nullable member of the document itself, where
    /// a document without it is malformed and the read side tells it from a null one. A member under a parent is wrapped whatever
    /// its type: the parent may be an absent optional value. One of <paramref name="presentDocuments"/> (their paths) never is, so its members are
    /// like the root's. Left alone too where a Distinct removed the member on purpose
    /// (<c>$$REMOVE</c>), so it reads as the Distinct's own result does. The members of a constructed object are each read so,
    /// but not where C# reads a non-nullable type: a missing value throws there, and a null would be read as its default.
    /// </summary>
    internal static BsonValue ComparedMissingAsNull(MongoExpression node, BsonValue rendered, IReadOnlyList<string> presentDocuments)
        => node is MongoDocumentConstructionExpression construction && rendered is BsonDocument document
            ? RewriteMembers(
                construction, document,
                (value, member, readType) => value is MongoDocumentConstructionExpression || readType.IsNullableType()
                    ? ComparedMissingAsNull(value, member, presentDocuments)
                    : member)
            : !IsRootPrimaryKey(node) && !RemovesMissing(node) && (IsNullableClrType(node.Type) || IsUnderParent(node, presentDocuments))
            ? MissingAsNull(node, rendered)
            : rendered;

    /// <summary>Applies <paramref name="rewrite"/> to each member of a rendered construction, given the type that C# reads it as.</summary>
    internal static BsonDocument RewriteMembers(
        MongoDocumentConstructionExpression construction, BsonDocument rendered, Func<MongoExpression, BsonValue, Type, BsonValue> rewrite)
        => new(construction.Members.Select(
            m => new BsonElement(m.MemberName, rewrite(m.Value, rendered[m.MemberName], construction.TypeOfMember(m.MemberName)))));

    private static bool RemovesMissing(MongoExpression node)
        => node is MongoConditionalExpression { IfTrue: MongoElementRefExpression { Path: MongoElementRefExpression.RemoveSentinelPath } };

    /// <summary>
    /// Whether <paramref name="node"/> is, or can hand on, a member of a document that a row can be without: a referenced or an owned one. Such a member is
    /// MISSING in ordinary data. <paramref name="presentDocuments"/> are the paths of the documents that every row has.
    /// </summary>
    internal static bool IsUnderParent(MongoExpression node, IReadOnlyList<string> presentDocuments)
        => node switch
        {
            MongoFieldExpression { ElementName: var name, Property: var property }
                => name.LastIndexOf('.') is >= 0 and var end
                   // A document of another type doesn't have the property of a derived one.
                   && !(property.DeclaringType is IEntityType { BaseType: null } && presentDocuments.Contains(name[..end])),
            MongoConditionalExpression conditional
                => IsUnderParent(conditional.IfTrue, presentDocuments) || IsUnderParent(conditional.IfFalse, presentDocuments),
            MongoCoalesceExpression coalesce => IsUnderParent(coalesce.Right, presentDocuments),
            _ => false
        };

    // Whether node is null because a stored value under it is missing, which MayBeNull, judging by CLR type, doesn't see for a
    // non-nullable member (one under an absent optional owned value, say).
    private static bool MayReadMissing(MongoExpression node)
        => !IsRootPrimaryKey(node) && node switch
        {
            MongoFieldExpression or MongoOuterFieldExpression => true,
            MongoElementRefExpression elementRef => elementRef.Path != MongoElementRefExpression.WholeRootDocumentPath,
            MongoBinaryExpression { IsArithmetic: true } arithmetic
                => MayReadMissing(arithmetic.Left) || MayReadMissing(arithmetic.Right),
            MongoConvertExpression convert => MayReadMissing(convert.Operand),
            MongoMathExpression math => math.Operands.Any(MayReadMissing),
            MongoDatePartExpression datePart => MayReadMissing(datePart.Operand),
            MongoDateTimeOffsetLocalExpression local => MayReadMissing(local.Operand),
            MongoDateAddExpression dateAdd => MayReadMissing(dateAdd.StartDate) || MayReadMissing(dateAdd.Amount),
            MongoConstructedDateExpression constructed => constructed.Parts.Any(MayReadMissing),
            MongoConditionalExpression conditional => MayReadMissing(conditional.IfTrue) || MayReadMissing(conditional.IfFalse),
            MongoCoalesceExpression coalesce => MayReadMissing(coalesce.Right),
            MongoArrayAggregateExpression { CountedText: { } text } => MayReadMissing(text),
            _ => false
        };

    // A document without the field sorts below every date, also where the property is required. The query dialect, which compares a field with any
    // other value, leaves such a document out; a comparison with the clock has to do so itself, or `x.Created < DateTime.UtcNow` would delete it.
    private static bool MissingComparesWithClock(MongoBinaryExpression comparison, MongoExpression lower)
        => (MongoClockExpression.IsReadBy(comparison.Left) || MongoClockExpression.IsReadBy(comparison.Right))
           && !MongoClockExpression.IsOnlySourceOf(lower);

    // The "less" side of a relational comparison: Left of </<=, Right of >/>=; null for any other operator.
    // The aggregation dialect orders null/missing below every value, so `$lt: [null, 5]` and `$gte: [null, null]` are
    // true where C# answers false for any null operand. Only the less side can make the operator wrongly true, so
    // RenderBinary conjoins `$gt: [lower, null]` when that side may be null. Done here rather than at each
    // construction site so every aggregation-dialect comparison gets it. Negation stays exact: negators $not-wrap
    // relational operators and the guard is inside the wrapped node.
    private static MongoExpression? LowerRelationalOperand(MongoBinaryExpression binary)
        => binary.Operator switch
        {
            MongoBinaryOperator.LessThan or MongoBinaryOperator.LessThanOrEqual => binary.Left,
            MongoBinaryOperator.GreaterThan or MongoBinaryOperator.GreaterThanOrEqual => binary.Right,
            _ => null
        };

    /// <summary>
    /// Whether <paramref name="node"/> may evaluate to null or missing in the aggregation dialect, judged
    /// conservatively from its CLR type and null-propagating operators. A query parameter always may (its value is
    /// only known at execution).
    /// </summary>
    /// <remarks>
    /// KEEP IN STEP: an arm that is STRUCTURAL (true over a <c>NullSafe</c> complex-element operand that its CLR type alone
    /// would not flag) makes the native path null-guard a relational comparison the driver-LINQ fallback does not, so the
    /// null-element refusal scanner (<c>ComplexElementNullGuardRefusal</c>) must refuse that shape. <c>ComplexElementNullGuardRefusalTests</c>
    /// discovers the structural arms and fails for one without a paired scanner example.
    /// </remarks>
    internal static bool MayBeNull(MongoExpression node)
        => node switch
        {
            MongoConstantExpression constant => constant.Value is null,
            MongoFieldExpression { NullSafe: true } or MongoElementRefExpression { NullSafe: true }
                or MongoOuterFieldExpression { NullSafe: true } => true,
            MongoElementRefExpression { ThrowsOnNull: true } => true,
            MongoParameterExpression => true,
            MongoBinaryExpression { IsArithmetic: true } arithmetic
                => IsNullableClrType(arithmetic.Type) || MayBeNull(arithmetic.Left) || MayBeNull(arithmetic.Right),
            // `$toInt` of a missing element is null, which would be less than any number; the query dialect leaves such a document out.
            MongoConvertExpression convert
                => IsNullableClrType(convert.Type) || MongoExpressionTranslator.IsStoredNumberRead(convert) || MayBeNull(convert.Operand),
            MongoDatePartExpression datePart => MayBeNull(datePart.Operand),
            MongoConstructedDateExpression constructed => constructed.Parts.Any(MayBeNull),
            // Structural: these take their CLR type from one operand, but are null whenever the operands that
            // feed them are, e.g. a null complex element's NullSafe leaf. The type check stays as the fallback, so a node
            // over non-NullSafe operands (owned scopes, the root) is judged as before. Operands are judged by
            // MayBeNullOperand, so a captured non-nullable value (`x.Date.AddDays(days)`, `x.D ?? fallback`) is not
            // "may be null" and adds no guard the CLR-type check alone did not add.
            // $dateAdd is null for a null start date or amount.
            MongoDateAddExpression dateAdd
                => IsNullableClrType(dateAdd.Type) || MayBeNullOperand(dateAdd.StartDate) || MayBeNullOperand(dateAdd.Amount),
            // $ifNull is null only when its fallback is too.
            MongoCoalesceExpression coalesce
                => IsNullableClrType(coalesce.Type) || (MayBeNullOperand(coalesce.Left) && MayBeNullOperand(coalesce.Right)),
            // $cond yields either branch (a null test reads false and takes the false branch, which is covered).
            MongoConditionalExpression conditional
                => IsNullableClrType(conditional.Type) || MayBeNullOperand(conditional.IfTrue) || MayBeNullOperand(conditional.IfFalse),
            // The $dateAdd local reconstruction of a stored DateTimeOffset: null when its subdocument is absent, which a
            // NullSafe operand (a complex element scope) says it may be; otherwise judged by type as before.
            MongoDateTimeOffsetLocalExpression local => local.Operand.NullSafe || IsNullableClrType(local.Type),
            MongoMathExpression math => IsNullableClrType(math.Type) || math.Operands.Any(MayBeNull),
            // Null-guarded or null-propagating over a possibly-null string (see NullPropagating).
            MongoStringLengthExpression length => MayBeNull(length.Operand),
            MongoStringIndexOfExpression indexOf => MayBeNull(indexOf.Haystack) || MayBeNull(indexOf.Needle),
            MongoConcatExpression => false,
            MongoInstantExpression => true,
            // An item the array doesn't have is null, whatever its CLR type.
            MongoArrayItemExpression arrayItem => arrayItem.DefaultValue is null,
            MongoArrayAggregateExpression aggregate => aggregate.IsNullWhenEmpty || aggregate.CountedText is { } text && MayBeNull(text),
            // Select(x => x.Size.Width).Distinct() has a null for each x without a Size.
            MongoCurrentElementExpression current => IsNullableClrType(current.Type) || current.Element.MayBeNull,
            // The looked-up array can be empty.
            MongoArrayReduceExpression { OperatorName: not "$sum" } or MongoMappedArrayReduceExpression { OperatorName: not "$sum" } => true,
            // Only its comparison-operand form is ever null (see RenderComparisonOperand).
            MongoStringFirstOrLastExpression firstOrLast => MayBeNull(firstOrLast.Source),
            _ => IsNullableClrType(node.Type)
        };

    /// <summary>
    /// <see cref="MayBeNull"/>, except that a query parameter is judged by its CLR type (a captured non-nullable
    /// <c>int</c> is never null).
    /// </summary>
    internal static bool MayBeNullOperand(MongoExpression operand)
        => operand is MongoParameterExpression { ValueType: { } valueType } ? IsNullableClrType(valueType) : MayBeNull(operand);

    /// <summary>
    /// Whether <paramref name="node"/>, whose CLR type is a non-nullable value type, may nonetheless evaluate to null
    /// (<c>$strLenCP</c>/<c>$indexOfCP</c> over a possibly-null string, directly or through arithmetic, a cast, a math
    /// function or a conditional branch). Read back as that type the null would silently become <c>default(T)</c>
    /// where EF throws, so a group key, <c>$min</c>/<c>$max</c>/<c>$avg</c> or <c>$push</c> operand declines and a
    /// projection leaf throws or declines (see <see cref="ClassifyNonNullableValueRead"/>).
    /// </summary>
    /// <remarks>
    /// Counts a date operator over a nullable date: a group key has no throw-on-null read, so that declines to the
    /// fallback rather than reading the null as <c>0</c> (EF-461). Unlike <see cref="ClassifyNonNullableValueRead"/>, an
    /// operator over a nullable stored value (<c>x.Score.Value + 1</c>) is still not counted.
    /// </remarks>
    internal static bool MayBeNullBehindNonNullableType(MongoExpression node)
        => WalkNullBehindNonNullableType(node, [], new(StoredFields: false)).MayBeNull;

    /// <summary>As <see cref="MayBeNullBehindNonNullableType"/>, also for a nullable stored value (<c>x.Score.Value</c>), but not where a condition has checked it for null.</summary>
    internal static bool MayBeNullUnlessChecked(MongoExpression node)
        => MayBeNullUnlessChecked(node, []);

    /// <summary>As <see cref="MayBeNullUnlessChecked(MongoExpression)"/>, where the values <paramref name="nonNull"/> are known to be there.</summary>
    internal static bool MayBeNullUnlessChecked(MongoExpression node, IReadOnlyList<MongoExpression> nonNull)
        => WalkNullBehindNonNullableType(node, nonNull, new(StoredFields: true)).MayBeNull;

    /// <summary>
    /// Whether a value that is read as a non-nullable type is null where an optional value is absent (<c>x.Name!.Length</c>), so that C# throws. Not where only a malformed
    /// document, without a required value, makes it null.
    /// </summary>
    internal static bool IsNullForAbsentValue(MongoExpression node)
        => WalkNullBehindNonNullableType(node, [], new(OuterIsRow: true, RequiredFields: false)).MayBeNull;

    // Whether a value may be null behind its non-nullable type, and whether an operator between that null and the value
    // may absorb it into a non-null answer (Decline). One walker answers both so they can't cover different nodes: a
    // node one saw and the other didn't would classify a hidden Math.Max as ThrowOnNull (a silent wrong value).
    private readonly record struct NullBehindNonNullable(bool MayBeNull, bool MayAbsorb)
    {
        public static NullBehindNonNullable operator |(NullBehindNonNullable a, NullBehindNonNullable b)
            => new(a.MayBeNull || b.MayBeNull, a.MayAbsorb || b.MayAbsorb);
    }

    // What the walk counts as a possible null. MissingFields: a non-nullable property's field too, as in a malformed document that omits it (projection leaves only; see
    // NonNullableValueRead.ThrowOnMalformedNull). StoredFields: a nullable stored value, a null constant or variable, and a `??` whose two sides can be null.
    // OuterIsRow: an outer field and a field are of the same document, as in the rows of a join, so that a check of one is a check of the other.
    // RequiredFields: a required value that only a malformed document lacks. Without them, one in an object that may be missing counts whatever its type.
    // Name at least one of them: `new()` leaves all of them false, without the defaults.
    private readonly record struct NullWalk(bool MissingFields = false, bool StoredFields = true, bool OuterIsRow = false, bool RequiredFields = true);

    // nonNull: operands a conditional's test has proven non-null on the branch being inspected.
    private static NullBehindNonNullable WalkNullBehindNonNullableType(
        MongoExpression node, IReadOnlyList<MongoExpression> nonNull, NullWalk counts)
        => node switch
        {
            MongoStringLengthExpression length => new(MayBeNullUnlessProven(length.Operand, nonNull, counts), false),
            MongoStringIndexOfExpression indexOf
                => new(MayBeNullUnlessProven(indexOf.Haystack, nonNull, counts) || MayBeNullUnlessProven(indexOf.Needle, nonNull, counts), false),
            // $min/$max/$avg over an empty array answer null with nothing to absorb it, so a non-nullable result throws
            // on read like LINQ's Min/Max/Average over an empty sequence. $sum of an empty array is 0.
            // ElementRef: an upstream alias the emit side flagged MongoProjection.ThrowsOnNull.
            MongoArrayReduceExpression { OperatorName: "$min" or "$max" or "$avg" } => new(true, false),
            MongoMappedArrayReduceExpression { OperatorName: "$min" or "$max" or "$avg" or MongoMappedArrayReduceExpression.MinByOperator or MongoMappedArrayReduceExpression.MaxByOperator } => new(true, false),
            MongoElementRefExpression { ThrowsOnNull: true } => new(true, false),
            // An item the array doesn't have, or a Max/Min/Average over no elements.
            MongoArrayItemExpression or MongoArrayAggregateExpression => new(MayBeNull(node), false),
            MongoBinaryExpression { IsArithmetic: true } arithmetic
                => WalkNullBehindNonNullableType(arithmetic.Left, nonNull, counts)
                   | WalkNullBehindNonNullableType(arithmetic.Right, nonNull, counts),
            MongoConvertExpression convert => WalkNullBehindNonNullableType(convert.Operand, nonNull, counts),
            // Date operators answer null for a null date, which a non-nullable read would take as 0 / DateTime.MinValue
            // where EF throws. $dateAdd is also null for a null amount; a DateTimeOffset's local reconstruction is a
            // $dateAdd over the nullable stored offset.
            MongoDatePartExpression datePart
                => new NullBehindNonNullable(MayBeNullUnlessProven(datePart.Operand, nonNull, counts), false)
                   | WalkNullBehindNonNullableType(datePart.Operand, nonNull, counts),
            MongoDateAddExpression dateAdd
                => new NullBehindNonNullable(
                       MayBeNullUnlessProven(dateAdd.StartDate, nonNull, counts) || DateAddAmountMayBeNull(dateAdd.Amount, nonNull, counts), false)
                   | WalkNullBehindNonNullableType(dateAdd.StartDate, nonNull, counts)
                   | WalkNullBehindNonNullableType(dateAdd.Amount, nonNull, counts),
            // $dateFromParts is null if a part is.
            MongoConstructedDateExpression constructed
                => constructed.Parts.Aggregate(
                    default(NullBehindNonNullable),
                    (all, part) => all | WalkNullBehindNonNullableType(part, nonNull, counts)),
            MongoDateTimeOffsetLocalExpression local
                => new NullBehindNonNullable(MayBeNullUnlessProven(local.Operand, nonNull, counts), false)
                   | WalkNullBehindNonNullableType(local.Operand, nonNull, counts),
            // A nullable stored value under a non-nullable operator (`x.Score!.Value + 1`, with `.Value` peeled to the
            // field): the operator propagates its null, which a non-nullable read would take as 0 where EF throws.
            // A non-nullable property's field answers false (so `x.A + x.B` is not flagged) unless MissingFields.
            // Projection leaves only (StoredFields): group keys and accumulators are unchanged.
            // A field under an optional complex property is the exception: a null or missing parent leaves it MISSING wherever it is read, so
            // a group key over it groups those rows under null (flagged to throw) and a Min/Max/Average accumulator over it can reduce an
            // all-missing group to null, so the group output is flagged to throw too (NativeGroupByBinder, #73); a computed operand declines.
            // A test that proves every optional ancestor present (`c.Address != null ? c.Address.Lat : 0`) lifts it on that branch.
            MongoFieldExpression when ReadsThroughUnprovenOptionalComplexParent(node, nonNull) => new NullBehindNonNullable(true, false),
            MongoFieldExpression or MongoOuterFieldExpression when counts.StoredFields
                => new NullBehindNonNullable(
                    MayBeNullUnlessProven(node, nonNull, counts) || ReadsThroughUnprovenOptionalComplexParent(node, nonNull), false),
            MongoMathExpression math => WalkMath(math, nonNull, counts),
            // Either branch may be the value read, each under what the test proves on it
            // (`s == null ? a : b` makes s non-null in b).
            MongoConditionalExpression conditional
                => WalkNullBehindNonNullableType(conditional.IfTrue, [.. nonNull, .. ProvenNonNullWhen(conditional.Test, true)], counts)
                   | WalkNullBehindNonNullableType(conditional.IfFalse, [.. nonNull, .. ProvenNonNullWhen(conditional.Test, false)], counts),
            // `(x.Rank > 1 ? five : null).Value`, for a constant or a variable (#566).
            MongoConstantExpression { Value: null } when counts.StoredFields => new(true, false),
            MongoParameterExpression { ValueType: { } parameterType } when counts.StoredFields => new(IsNullableClrType(parameterType), false),
            // `x.Score ?? x.Rank.Value` and `(x.Score ?? x.Other).Value` are null where both sides are. `x.Score ?? x.Rank`: a missing non-nullable
            // fallback field (or an operator over one) is the leaf's malformed-document value, only with MissingFields.
            // Group keys and accumulators are unchanged.
            MongoCoalesceExpression coalesce when counts.MissingFields || counts.StoredFields && MayBeNullUnlessProven(coalesce.Left, nonNull, counts)
                => WalkNullBehindNonNullableType(coalesce.Right, nonNull, counts),
            _ => default
        };

    // $max/$min skip a null operand and Sign's $switch orders it below 0 (MongoGroupElementTranslator
    // .IsNullPropagatingMathFunction), so over a possibly-null operand they may answer non-null where EF throws.
    private static NullBehindNonNullable WalkMath(
        MongoMathExpression math, IReadOnlyList<MongoExpression> nonNull, NullWalk counts)
    {
        var operands = default(NullBehindNonNullable);
        foreach (var operand in math.Operands)
            operands |= WalkNullBehindNonNullableType(operand, nonNull, counts);

        return MongoGroupElementTranslator.IsNullPropagatingMathFunction(math.Function)
            ? operands
            : operands with { MayAbsorb = operands.MayAbsorb || operands.MayBeNull };
    }

    // A primary-key field is never null in a stored document. Only the root document's own key (element "_id",
    // unprefixed): a join's inner-scope field is a prefixed path, and under a left-outer join that sub-document is
    // missing for an unmatched row. Deliberately local here, not in MayBeNull, which also drives render-time $ifNull
    // guards. MissingFields: a stored field counts whatever its property's nullability, except the key and proven operands.
    private static bool MayBeNullUnlessProven(
        MongoExpression operand, IReadOnlyList<MongoExpression> nonNull, NullWalk counts)
        => (MayBeNull(operand)
            || counts.MissingFields && operand is MongoFieldExpression or MongoOuterFieldExpression
            || !counts.RequiredFields && operand is MongoFieldExpression { Property.IsNullable: false } absent && FindDocumentOf(absent, nonNull) is null)
           && !(!counts.RequiredFields
                && operand is MongoFieldExpression { NullSafe: false, Property.IsNullable: false } required && FindDocumentOf(required, nonNull) is not null)
           && !(operand is MongoFieldExpression { NullSafe: false, ElementName: "_id" } field
                 && field.Property.IsPrimaryKey())
           && !nonNull.Any(
               proven => IsSameStoredValue(proven, operand)
                         || counts.OuterIsRow && FieldNameOf(proven) is { } name && name == FieldNameOf(operand)
                         || !counts.MissingFields && IsProvenByReference(proven, nonNull, operand));

    private static string? FieldNameOf(MongoExpression node)
        => (node as MongoFieldExpression)?.ElementName ?? (node as MongoOuterFieldExpression)?.ElementName;

    // `o.Customer != null ? o.Customer.Rank : 0`: a value that every customer has, so only the reference could have made it null.
    private static bool IsProvenByReference(MongoExpression proven, IReadOnlyList<MongoExpression> nonNull, MongoExpression operand)
        => proven is MongoLookupNullCheckExpression check
           && operand is MongoFieldExpression { Property.IsNullable: false } field
           && FindDocumentOf(field, nonNull) == check.LookupAlias;

    // The path of the document that a field is in ("" for the root), if every such document has the objects that the field is stored in, or a null check has proven that
    // this one has them (nonNull). Null otherwise, and for a property of a derived type, which other documents of the hierarchy don't have.
    private static string? FindDocumentOf(MongoFieldExpression field, IReadOnlyList<MongoExpression> nonNull)
    {
        var path = WithoutLastSegment(field.ElementName);
        Microsoft.EntityFrameworkCore.Metadata.IReadOnlyTypeBase type = field.Property.DeclaringType;
        while (true)
        {
            bool isOptional;
            Microsoft.EntityFrameworkCore.Metadata.IReadOnlyTypeBase owner;
            switch (type)
            {
                case Microsoft.EntityFrameworkCore.Metadata.IReadOnlyComplexType { ComplexProperty: { IsCollection: false } complexProperty }:
                    isOptional = complexProperty.IsNullable;
                    owner = complexProperty.DeclaringType;
                    break;
                case Microsoft.EntityFrameworkCore.Metadata.IReadOnlyEntityType entityType when entityType.FindOwnership() is { IsUnique: true } ownership:
                    isOptional = !ownership.IsRequiredDependent;
                    owner = ownership.PrincipalEntityType;
                    break;
                default:
                    return type is Microsoft.EntityFrameworkCore.Metadata.IReadOnlyEntityType { BaseType: not null } ? null : path;
            }

            if (path.Length == 0
                || isOptional
                && !nonNull.Any(
                    proven => proven is MongoElementNullCheckExpression { IsNotNull: true } check && check.Path == path
                              || proven is MongoElementRefExpression element && element.Path == path))
                return null;

            path = WithoutLastSegment(path);
            type = owner;
        }

        static string WithoutLastSegment(string path)
            => path.LastIndexOf('.') is > 0 and var end ? path[..end] : "";
    }

    // Whether a stored field sits under an optional complex property (EF10): a null or missing parent element leaves the field missing, so
    // reading it as a non-nullable value type must throw like EF rather than read default(T).
    internal static bool ReadsThroughOptionalComplexParent(MongoExpression node)
        => OptionalComplexAncestorCount(node) > 0;

    // Like ReadsThroughOptionalComplexParent, but false when the enclosing tests (nonNull) prove every optional ancestor present: an
    // element null check on the ancestor's stored path. The leaf's stored path is the dotted ancestors' element names then its own, so
    // the ancestor `i` hops up (0 = the nearest) is the path without its last i + 1 segments.
    private static bool ReadsThroughUnprovenOptionalComplexParent(MongoExpression node, IReadOnlyList<MongoExpression> nonNull)
    {
        if (node is not MongoFieldExpression field || !ReadsThroughOptionalComplexParent(node))
            return false;

        var segments = field.ElementName.Split('.');
        var hop = 0;
        var type = field.Property.DeclaringType;
        while (type is Microsoft.EntityFrameworkCore.Metadata.IComplexType complexType)
        {
            hop++;
            if (complexType.ComplexProperty.IsOptional())
            {
                var ancestorPath = segments.Length > hop ? string.Join('.', segments[..^hop]) : null;
                if (ancestorPath is null
                    || !nonNull.Any(proven => proven is MongoElementNullCheckExpression { IsNotNull: true } check && check.Path == ancestorPath))
                {
                    return true;
                }
            }

            type = complexType.ComplexProperty.DeclaringType;
        }

        return false;
    }

    private static int OptionalComplexAncestorCount(MongoExpression node)
        => node is MongoFieldExpression field ? OptionalComplexAncestorCount(field.Property) : 0;

    internal static int OptionalComplexAncestorCount(Microsoft.EntityFrameworkCore.Metadata.IProperty property)
    {
        var count = 0;
        var type = property.DeclaringType;
        while (type is Microsoft.EntityFrameworkCore.Metadata.IComplexType complexType)
        {
            if (complexType.ComplexProperty.IsOptional())
                count++;

            type = complexType.ComplexProperty.DeclaringType;
        }

        return count;
    }

    // A parameter amount is judged by its CLR type (`AddDays(days)` over a captured non-nullable `days` is never
    // null), although MayBeNull counts every parameter as possibly null.
    private static bool DateAddAmountMayBeNull(MongoExpression amount, IReadOnlyList<MongoExpression> nonNull, NullWalk counts)
        => amount is MongoParameterExpression { ValueType: { } valueType }
            ? IsNullableClrType(valueType)
            : MayBeNullUnlessProven(amount, nonNull, counts);

    // The operands that `test` answering `outcome` proves non-null: only a null comparison of a stored value, combined
    // through ||/&&/! the way that preserves the proof (a false `a || b` makes both false; a true `a && b` both true).
    internal static IEnumerable<MongoExpression> ProvenNonNullWhen(MongoExpression test, bool outcome)
        => test switch
        {
            MongoBinaryExpression { Operator: MongoBinaryOperator.Equal or MongoBinaryOperator.NotEqual } comparison
                when (comparison.Operator == MongoBinaryOperator.NotEqual) == outcome
                     // That a null check has an answer says nothing about what it checks.
                     && NullComparedOperand(comparison) is { } operand
                         and not (MongoLookupNullCheckExpression or MongoElementNullCheckExpression)
                => [operand],
            MongoBinaryExpression { Operator: MongoBinaryOperator.OrElse } orElse when !outcome
                => ProvenNonNullWhen(orElse.Left, false).Concat(ProvenNonNullWhen(orElse.Right, false)),
            MongoBinaryExpression { Operator: MongoBinaryOperator.AndAlso } andAlso when outcome
                => ProvenNonNullWhen(andAlso.Left, true).Concat(ProvenNonNullWhen(andAlso.Right, true)),
            MongoUnaryExpression { Operator: MongoUnaryOperator.Not } negation => ProvenNonNullWhen(negation.Operand, !outcome),
            // `c.Address != null` over a complex element: present on the true branch of a not-null test, on the false branch of a null test.
            MongoElementNullCheckExpression check when check.IsNotNull == outcome => [check],
            // `o.Customer != null`: the joined document is there.
            MongoLookupNullCheckExpression { HasKey: true } check when check.IsNotNull == outcome => [check],
            _ => []
        };

    private static MongoExpression? NullComparedOperand(MongoBinaryExpression comparison)
        => comparison.Right is MongoConstantExpression { Value: null } ? comparison.Left
            : comparison.Left is MongoConstantExpression { Value: null } ? comparison.Right
            : null;

    internal static bool IsSameStoredValue(MongoExpression a, MongoExpression b)
        => (a, b) switch
        {
            (MongoFieldExpression fa, MongoFieldExpression fb) => fa.ElementName == fb.ElementName,
            (MongoOuterFieldExpression oa, MongoOuterFieldExpression ob) => oa.ElementName == ob.ElementName,
            (MongoElementRefExpression ea, MongoElementRefExpression eb) => ea.Path == eb.Path,
            _ => false
        };

    /// <summary>
    /// <see cref="MayBeNullBehindNonNullableType(MongoExpression)"/>, only when <paramref name="readType"/> is a
    /// non-nullable value type.
    /// </summary>
    internal static bool ReadsNullAsDefault(Type readType, MongoExpression node)
        => readType.IsValueType && Nullable.GetUnderlyingType(readType) is null && MayBeNullBehindNonNullableType(node);

    /// <summary>
    /// How a projection leaf read back as <paramref name="readType"/> handles a null behind the non-nullable type
    /// (<see cref="ReadsNullAsDefault"/>, plus a date operator over a nullable date and an operator over a nullable
    /// stored value such as <c>x.Score.Value + 1</c>):
    /// <see cref="NonNullableValueRead.Plain"/> when there is none or the leaf is a bare field (read through its
    /// property's binding); <see cref="NonNullableValueRead.ThrowOnNull"/> when every operator between that null and the
    /// value propagates it, so reading as <c>T?</c> and throwing is exactly EF's "Nullable object must have a value.";
    /// <see cref="NonNullableValueRead.Decline"/> when an operator may absorb it into a non-null answer where EF
    /// throws (<c>Math.Max</c>: <c>$max</c>/<c>$min</c> skip a null, <c>Math.Sign</c>'s <c>$switch</c> orders it below 0).
    /// </summary>
    /// <remarks>
    /// The one call a projection binder makes for a value leaf; its answer is both the gate and the read side's
    /// <c>MongoProjection.ThrowsOnNull</c>. With <paramref name="isJoinedRow"/> an outer field is one of the row itself.
    /// </remarks>
    internal static NonNullableValueRead ClassifyNonNullableValueRead(Type readType, MongoExpression node, bool isJoinedRow = false)
    {
        if (!readType.IsValueType || Nullable.GetUnderlyingType(readType) is not null)
            return NonNullableValueRead.Plain;

        // A bare property leaf is read through the property's binding, which already handles its null; flagging it
        // would only make later operators (Distinct, set ops, groups) decline it.
        // A bare leaf under an optional complex property is not plain: a null/missing parent leaves the field missing, which EF reads
        // as "Nullable object must have a value." (ReadsThroughOptionalComplexParent), so it takes the walk below.
        if (node is MongoFieldExpression or MongoOuterFieldExpression && !ReadsThroughOptionalComplexParent(node))
            return NonNullableValueRead.Plain;

        var walk = WalkNullBehindNonNullableType(node, [], new(OuterIsRow: isJoinedRow));
        if (walk.MayBeNull)
            return walk.MayAbsorb ? NonNullableValueRead.Decline : NonNullableValueRead.ThrowOnNull;

        // A computation over a non-nullable field (`x.Rank + 1`) answers null when a malformed document omits it. The
        // read side alone reads it strictly; the emit side and later operators treat it as Plain (flagging would
        // decline Distinct/Min/Max/group keys over every `x.A + x.B`).
        if (!WalkNullBehindNonNullableType(node, [], new(MissingFields: true, OuterIsRow: isJoinedRow)).MayBeNull)
            return NonNullableValueRead.Plain;

        // Where the leaf selects the omitted field itself (`x.Rank > 1 ? -1 : x.Rank`), the server answers MISSING
        // rather than null, which driver-LINQ's deserializer read as default.
        return MayAnswerMissing(readType, node) == MissingAnswer.Missing
            ? NonNullableValueRead.DefaultOnMalformedMissing
            : NonNullableValueRead.ThrowOnMalformedNull;
    }

    /// <summary>
    /// How a bare stored field <paramref name="node"/>, grouped on by a projected Distinct and read back as
    /// <paramref name="readType"/>, treats a malformed document. <see cref="ClassifyNonNullableValueRead"/> says
    /// <see cref="NonNullableValueRead.Plain"/> for a bare field, but a Distinct key is read from the <c>$group</c>
    /// output, where a lone key turns MISSING into null.
    /// <see cref="NonNullableValueRead.DefaultOnMalformedMissing"/> when read as the field's own type (including identity
    /// casts the driver drops); <see cref="NonNullableValueRead.ThrowOnMalformedNull"/> under a widening the translator
    /// dropped (<c>(long)x.Rank</c>), which the driver renders as <c>$toLong</c>;
    /// <see cref="NonNullableValueRead.Plain"/> for a nullable read, a <c>bool</c> (<see cref="DriverReadsNullAsDefault"/>),
    /// the primary key and anything that isn't a bare field. A value-converted field is marked too when read as its own
    /// type (the flatten is read through the property, so the converter applies); under a dropped widening it stays
    /// <see cref="NonNullableValueRead.Plain"/>, since a strict read is a generic read the converter would defeat. A
    /// marked converted key no longer combines with a plain projected operand in a set op (it declines).
    /// </summary>
    internal static NonNullableValueRead ClassifyMalformedFieldRead(Type readType, MongoExpression node)
    {
        if (!readType.IsValueType
            || Nullable.GetUnderlyingType(readType) is not null
            || DriverReadsNullAsDefault(readType)
            || node is not (MongoFieldExpression or MongoOuterFieldExpression)
            || IsRootPrimaryKey(node))
            return NonNullableValueRead.Plain;

        var missingAnswer = MayAnswerMissing(readType, node);
        if (!MongoExpressionTranslator.AllFieldsDefaultSerialized(node))
            return missingAnswer == MissingAnswer.Missing && ReadsConvertedDistinctKeyThroughProperty(readType, node)
                ? NonNullableValueRead.DefaultOnMalformedMissing
                : NonNullableValueRead.Plain;

        return missingAnswer == MissingAnswer.Missing
            ? NonNullableValueRead.DefaultOnMalformedMissing
            : NonNullableValueRead.ThrowOnMalformedNull;
    }

    /// <summary>
    /// Whether a marked projected-Distinct key over the value-converted bare field <paramref name="node"/>, read back as
    /// <paramref name="readType"/>, is read through the field's property (so its converter applies). The read side
    /// (<c>MongoProjectionBindingRemovingExpressionVisitor.TryCreateThrowOnMalformedNullAliasRead</c>) calls this too.
    /// </summary>
    internal static bool ReadsConvertedDistinctKeyThroughProperty(Type readType, MongoExpression node)
        => node is MongoFieldExpression field
           && !MongoExpressionTranslator.AllFieldsDefaultSerialized(field)
           && field.Property.ClrType == readType;

    /// <summary>
    /// Whether driver-LINQ's deserializer reads an explicit BSON null as <c>default</c> rather than throwing: only the
    /// driver's <c>BooleanSerializer</c> does (every other value serializer throws <c>FormatException</c>).
    /// </summary>
    internal static bool DriverReadsNullAsDefault(Type readType)
        => readType == typeof(bool);

    /// <summary>
    /// Whether a join-scope projection leaf <paramref name="node"/> read back as <paramref name="readType"/> is a bare
    /// stored scalar of a non-nullable property read as its own type (<c>o.Customer!.Rank</c>), which the Projection
    /// route reads through that property like a root bare leaf (D-F10): a MISSING element (a document
    /// omitting the field; an unmatched optional reference is null instead, see <c>MongoProjection.ThrowsWhenUnmatched</c>)
    /// reads <c>default</c> as driver-LINQ did; an explicit null throws,
    /// except a <c>bool</c> (<see cref="DriverReadsNullAsDefault"/>). A property of any type that isn't stored as its type's default BSON is always
    /// read through the property, which has the converter. The single predicate behind
    /// <c>MongoProjectionBindingRemovingExpressionVisitor.TryCreateJoinScopeBareScalarRead</c>.
    /// </summary>
    internal static bool ReadsJoinScopeBareScalarThroughProperty(Type readType, MongoExpression node)
        => node is MongoFieldExpression field
           && (readType.IsValueType && Nullable.GetUnderlyingType(readType) is null && field.Property.ClrType == readType
               || !StoredSerialization.HasDefaultKeySerialization(field.Property)
               && field.Property.ClrType.UnwrapNullableType() == readType.UnwrapNullableType());

    /// <summary>
    /// <paramref name="classified"/> (for a projected Distinct key of type <paramref name="classifiedType"/>) when
    /// read back as <paramref name="readType"/>. Read as a wider type (<c>(long)(c ? -1 : x.Rank)</c>, whose widening the
    /// translator unwrapped where driver-LINQ renders <c>$toLong</c>), a
    /// <see cref="NonNullableValueRead.DefaultOnMalformedMissing"/> MISSING is driver-LINQ's null, so it reads strictly.
    /// </summary>
    internal static NonNullableValueRead ReclassifyMalformedReadAs(NonNullableValueRead classified, Type classifiedType, Type readType)
        => classified == NonNullableValueRead.DefaultOnMalformedMissing
           && classifiedType.UnwrapNullableType() != readType.UnwrapNullableType()
           && !MongoExpressionTranslator.IsEnumUnderlyingRelabel(classifiedType, readType)
            ? NonNullableValueRead.ThrowOnMalformedNull
            : classified;

    /// <summary>
    /// Whether <paramref name="node"/>, read back as <paramref name="readType"/>, may be MISSING on the server where
    /// driver-LINQ's rendering is null (a field under a dropped widening; see <see cref="MayAnswerMissing"/>).
    /// </summary>
    internal static bool MayAnswerUnfaithfulMissing(Type readType, MongoExpression node)
        => !IsRootPrimaryKey(node) && MayAnswerMissing(readType.UnwrapNullableType(), node) == MissingAnswer.Unfaithful;

    private static bool IsRootPrimaryKey(MongoExpression node)
        => node is MongoFieldExpression { NullSafe: false, ElementName: "_id" } key && key.Property.IsPrimaryKey();

    private enum MissingAnswer
    {
        // An operator or $toX over the field answers null instead.
        Never,

        // MISSING exactly where driver-LINQ's rendering of the same leaf is.
        Missing,

        // MISSING natively where driver-LINQ answers null: under a widening cast the translator unwrapped
        // (TryTranslateValue) but the driver renders as $toX.
        Unfaithful
    }

    // A stored field reached through the value positions of $cond (either branch) and $ifNull (the fallback) may be
    // MISSING; any other operator answers null for a missing operand. A field whose type isn't the read type sits under
    // a widening the translator dropped, which driver-LINQ renders as $toX (answering null), so its native MISSING must
    // not read as default. One unfaithful position makes the whole leaf strict: the read can't tell which branch ran.
    private static MissingAnswer MayAnswerMissing(Type readType, MongoExpression node)
        => node switch
        {
            MongoConditionalExpression conditional
                => Combine(MayAnswerMissing(readType, conditional.IfTrue), MayAnswerMissing(readType, conditional.IfFalse)),
            MongoCoalesceExpression coalesce => MayAnswerMissing(readType, coalesce.Right),
            // An enum read as its underlying type is a bare relabel, which the driver doesn't render as $toX either.
            MongoFieldExpression or MongoOuterFieldExpression
                => node.Type.UnwrapNullableType() == readType
                   || MongoExpressionTranslator.IsEnumUnderlyingRelabel(node.Type, readType)
                    ? MissingAnswer.Missing
                    : MissingAnswer.Unfaithful,
            _ => MissingAnswer.Never
        };

    private static MissingAnswer Combine(MissingAnswer a, MissingAnswer b)
        => a == MissingAnswer.Unfaithful || b == MissingAnswer.Unfaithful ? MissingAnswer.Unfaithful
            : a == MissingAnswer.Missing || b == MissingAnswer.Missing ? MissingAnswer.Missing
            : MissingAnswer.Never;

    private static bool IsNullableClrType(Type type)
        => !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;
}

/// <summary>
/// How a projection value read back as a non-nullable value type treats a server null; see
/// <see cref="MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead"/>.
/// </summary>
internal enum NonNullableValueRead
{
    /// <summary>The value is never null behind the non-nullable type: read it as usual.</summary>
    Plain,

    /// <summary>The value may be null and the null reaches it: read as <c>T?</c> and throw EF's exception on null.</summary>
    ThrowOnNull,

    /// <summary>An operator may absorb the null into a non-null answer where EF throws: decline.</summary>
    Decline,

    /// <summary>
    /// Never null over well-formed documents, but a computation over a non-nullable field (<c>x.Rank + 1</c>) answers
    /// null when a document omits it. Emit-side callers treat it as <see cref="Plain"/>; only the <c>Projection</c>-route
    /// read side acts on it, reading as <c>T?</c> and throwing EF's "Nullable object must have a value." on null.
    /// </summary>
    ThrowOnMalformedNull,

    /// <summary>
    /// As <see cref="ThrowOnMalformedNull"/>, but the leaf may select the omitted field itself (a <c>$cond</c> branch or
    /// <c>$ifNull</c> fallback), for which the server answers MISSING rather than null, as driver-LINQ's rendering does.
    /// The read side reads MISSING as <c>default(T)</c> and throws on null. Emit-side callers treat it as <see cref="Plain"/>.
    /// </summary>
    DefaultOnMalformedMissing
}
