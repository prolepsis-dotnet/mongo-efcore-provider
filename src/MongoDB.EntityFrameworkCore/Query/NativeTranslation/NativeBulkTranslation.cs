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

#if !EF8

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;
using MongoDB.EntityFrameworkCore.Query.Visitors;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// The native rendering of an <c>ExecuteUpdate</c>/<c>ExecuteDelete</c>: the bulk source's predicate as a filter document (single
/// command), its whole pipeline (two-phase target ids), and the value of each self-referencing <c>SetProperty</c> as an aggregation
/// expression. Built once at compile time from the same native IR a read query is lowered from; only <c>Build*</c> runs per
/// execution, with that execution's parameter values.
/// </summary>
/// <remarks>
/// All or nothing: <see cref="TryCreate"/> returns <see langword="null"/> when any part (the source, or one value) is not natively
/// representable, so a plan is never half native. The caller then fails the translation.
/// </remarks>
internal sealed class NativeBulkTranslation
{
    private static readonly MongoQueryLanguageRenderer Renderer = new();

    private readonly MongoPipelineFactory? _filter;
    private readonly MongoPipelineFactory? _targets;
    private readonly MongoPipelineFactory? _values;
    private readonly IReadOnlyDictionary<string, string> _required;

    private NativeBulkTranslation(
        MongoPipelineFactory? filter, MongoPipelineFactory? targets, MongoPipelineFactory? values,
        IReadOnlyDictionary<string, string> required)
    {
        _filter = filter;
        _targets = targets;
        _values = values;
        _required = required;
    }

    /// <summary>
    /// Renders the bulk operation natively, or returns <see langword="null"/> and says why in <paramref name="declined"/>.
    /// </summary>
    internal static NativeBulkTranslation? TryCreate(
        MongoNonQueryExpression nonQuery, out string? declined)
    {
        declined = null;
        var query = nonQuery.SourceQuery;
        var entityType = query.CollectionExpression.EntityType;

        if (MongoShapedQueryCompilingExpressionVisitor.ClassifyNativeDisposition(query) != NativeDisposition.Native)
        {
            declined = "the source query can't be translated: "
                       + QueryLimitations.Explain(query, query.Select.DeclineReason ?? QueryRefusal.NoNativeTranslation);
            return null;
        }

        IReadOnlyList<MongoPipelineStage> stages;
        try
        {
            stages = new MongoSelectLowerer().Lower(query);
        }
        catch (NativeTranslationNotSupportedException exception)
        {
            declined = exception.Message;
            return null;
        }

        MongoPipelineFactory? filter = null;
        MongoPipelineFactory? targets = null;
        if (nonQuery.Strategy == MongoNonQueryExpression.BulkStrategy.TwoPhase)
        {
            targets = MongoPipelineFactory.Create(stages, Renderer);
        }
        else if (!TryBuildFilter(stages, out filter, out declined))
        {
            return null;
        }

        MongoPipelineFactory? values = null;
        var required = new Dictionary<string, string>(StringComparer.Ordinal);
        var selfReferencing = nonQuery.Setters.Where(s => s.IsSelfReferencing).ToList();
        if (selfReferencing.Count > 0)
        {
            // A path set twice keeps the last value (the update document does the same), and a $set stage cannot repeat a field.
            var fields = new Dictionary<string, MongoProjection>(StringComparer.Ordinal);
            foreach (var setter in selfReferencing)
            {
                var entityParameter = Expression.Parameter(entityType.ClrType, "e");
                var body = MongoBulkPlanBuilder.RebindSetterValueParameters(setter.ValueExpression, entityParameter, setter.Property);
                var translator = new MongoExpressionTranslator(entityType, entityParameter);
                var property = setter.Property as IProperty;

                MongoExpression? value = null;
                if (property != null && !StoredOrdering.PreservesClrValueForComputation(property))
                {
                    // The server computes the CLR value, which is not what a converted property stores ("9" for 9), so the value must
                    // be in the stored form already. A number stored as another type of number takes a computed number too.
                    if (!translator.TryTranslateInStoredForm(body, property, out value) && !StoredOrdering.StoresClrValue(property))
                    {
                        declined = $"the property '{property.DeclaringType.DisplayName()}.{property.Name}' is stored in another form than the value the server computes for it";
                        return null;
                    }
                }
                else if (property?.GetBinaryVectorDataType() != null)
                {
                    // A captured array is written as the vector that the property is.
                    translator.TryTranslateInStoredForm(body, property, out value);
                }
                else if (property != null)
                {
                    translator.TryTranslateStoredEnumName(body, property, out value);
                }

                if (value is null
                    && !translator.TryTranslateClockOffset(body, out value)
                    && (!translator.TryTranslateValue(body, out value) || MongoExpressionTranslator.ComparesUnlikeClient(value)))
                {
                    declined = $"the value of the setter for '{setter.Property.Name}' ({ExpressionShapePrinter.Print(body)}) can't be translated";
                    if (BulkTextFormRefusal.Find([setter.ValueExpression], entityType.Model) is { } conversion)
                        declined += ". " + BulkTextFormRefusal.Message(conversion);
                    return null;
                }

                if (property != null && !IsSameVectorForm(property, value))
                {
                    declined = $"the property '{property.DeclaringType.DisplayName()}.{property.Name}' is stored as "
                               + (property.GetBinaryVectorDataType() != null
                                   ? "a binary vector, and the value is an array that is not one of the same type"
                                   : "a plain array, and the value is a binary vector");
                    return null;
                }

                if (property != null && !TryKeepInRange(property, ref value))
                {
                    declined = $"the value of the setter for '{setter.Property.Name}' is computed, and the server can't check that it fits "
                               + $"'{property.ClrType.UnwrapNullableType().ShortDisplayName()}'";
                    return null;
                }

                if (property != null && NumberType(property.ClrType) is var number && (number == typeof(double) || number == typeof(decimal)))
                {
                    value = ToStoredNumber(value, number, keepMissing: property.IsNullable);
                }

                if (property is { IsNullable: false } && CanBeNull(value))
                {
                    required[setter.StoredPath] =
                        $"ExecuteUpdate would write null to the required property {property.DeclaringType.DisplayName()}.{property.Name}";
                }
                else
                {
                    // A path set twice keeps the last value.
                    required.Remove(setter.StoredPath);
                }

                fields[setter.StoredPath] = new MongoProjection(setter.StoredPath, value);
            }

            values = MongoPipelineFactory.Create([new MongoAddFieldsStage(fields.Values.ToList())], Renderer);
        }

        return new NativeBulkTranslation(filter, targets, values, required);
    }

    // The server's arithmetic is wider than the property: an int that overflows becomes a long, a long a double, and a float is computed
    // as a double. Such a document can't be read back (#357). An int or long is converted to its type on the server, so overflow fails
    // the update. The server can't check a float, or an unsigned or small integer, so a computed value for one is declined.
    private static bool TryKeepInRange(IProperty property, ref MongoExpression value)
    {
        var type = NumberType(property.ClrType);
        if (type != typeof(int) && type != typeof(long) && type != typeof(float)
            && type != typeof(short) && type != typeof(byte) && type != typeof(sbyte)
            && type != typeof(ushort) && type != typeof(uint) && type != typeof(ulong) && type != typeof(char))
        {
            return true;
        }

        if (IsInRange(value, type))
        {
            return true;
        }

        if (type != typeof(int) && type != typeof(long))
        {
            return false;
        }

        value = new MongoConvertExpression(value, type);

        // Back to the stored type, so that the property doesn't change from one number type to another.
        var stored = property.GetBsonRepresentation()?.BsonType switch
        {
            BsonType.Int32 => typeof(int),
            BsonType.Int64 => typeof(long),
            BsonType.Double => typeof(double),
            BsonType.Decimal128 => typeof(decimal),
            _ => type
        };
        if (stored != type)
        {
            value = new MongoConvertExpression(value, stored);
        }

        return true;
    }

    // Whether the value is one that a property of the type can hold already: a constant, a copy of such a property, or a choice between
    // those. A bitwise operator on two of them gives another.
    private static bool IsInRange(MongoExpression value, Type type) => value switch
    {
        MongoConstantExpression or MongoParameterExpression => true,
        MongoFieldExpression or MongoElementRefExpression => NumberType(value.Type) == type,
        MongoConditionalExpression conditional => IsInRange(conditional.IfTrue, type) && IsInRange(conditional.IfFalse, type),
        MongoCoalesceExpression coalesce => IsInRange(coalesce.Left, type) && IsInRange(coalesce.Right, type),
        MongoBinaryExpression { Operator: MongoBinaryOperator.BitAnd or MongoBinaryOperator.BitOr or MongoBinaryOperator.BitXor } bits
            => IsInRange(bits.Left, type) && IsInRange(bits.Right, type),
        _ => false
    };

    // A widening cast isn't sent to the server, so a value for a double or decimal property can still be a whole number there. Stored as one,
    // it may not fit the double, or is averaged as a double instead of a decimal. Each branch is converted by itself, so that a copy stays a copy.
    private static MongoExpression ToStoredNumber(MongoExpression value, Type type, bool keepMissing)
        => value switch
        {
            MongoConditionalExpression conditional => new MongoConditionalExpression(
                conditional.Test,
                ToStoredNumber(conditional.IfTrue, type, keepMissing),
                ToStoredNumber(conditional.IfFalse, type, keepMissing)),
            MongoCoalesceExpression coalesce => new MongoCoalesceExpression(
                ToStoredNumber(coalesce.Left, type, keepMissing: false), ToStoredNumber(coalesce.Right, type, keepMissing)),
            _ when IsComputedAs(value, type) => value,
            // The server converts a missing value to null. A copy of a missing field removes the target instead.
            MongoFieldExpression { NullSafe: false } field when keepMissing && CanBeNull(field) => new MongoConditionalExpression(
                new MongoFieldPresenceExpression(field.ElementName, MongoFieldPresence.Exists, pathMayBeArray: false),
                new MongoConvertExpression(field, type), field),
            _ => new MongoConvertExpression(value, type)
        };

    // Whether the server certainly has the value as a double, or as a decimal. A wrong no only adds a conversion that does nothing.
    private static bool IsComputedAs(MongoExpression value, Type type) => value switch
    {
        MongoConstantExpression { Value: null } => true,
        MongoParameterExpression parameter => IsNumber(parameter.ForSerialization?.ClrType ?? parameter.ValueType, type),
        MongoFieldExpression or MongoConstantExpression or MongoConvertExpression => IsNumber(value.Type, type),
        // The remainder of a whole number can be one, whatever it is divided by.
        MongoBinaryExpression { Operator: MongoBinaryOperator.Modulo } remainder => IsComputedAs(remainder.Left, type),
        MongoBinaryExpression { IsArithmetic: true } arithmetic => IsComputedAs(arithmetic.Left, type) || IsComputedAs(arithmetic.Right, type),
        // Most functions of a whole number give one. The number of digits doesn't count.
        MongoMathExpression { Function: MongoMathFunction.RoundDigits } round => IsComputedAs(round.Operands[0], type),
        MongoMathExpression math => IsNumber(math.Type, type) && math.Operands.All(o => IsComputedAs(o, type)),
        _ => false
    };

    // A float is a double on the server.
    private static bool IsNumber(Type? clrType, Type type)
        => clrType?.UnwrapNullableType() is var number && (number == type || number == typeof(float) && type == typeof(double));

    // Whether each array that the value can be is a binary vector of the property's type, or a plain array as the property is.
    private static bool IsSameVectorForm(IProperty property, MongoExpression value)
    {
        return value switch
        {
            MongoConditionalExpression conditional => IsSameVectorForm(property, conditional.IfTrue) && IsSameVectorForm(property, conditional.IfFalse),
            MongoCoalesceExpression coalesce => IsSameVectorForm(property, coalesce.Left) && IsSameVectorForm(property, coalesce.Right),
            MongoConstantExpression { Value: null } => true,
            MongoConstantExpression constant => IsSame(constant.ForSerialization),
            MongoParameterExpression parameter => IsSame(parameter.ForSerialization),
            MongoFieldExpression field => IsSame(field.Property),
            MongoElementRefExpression element => IsSame(element.ValueProperty),
            MongoArrayItemExpression item => IsSame(item.Value.Property),
            _ => IsSame(null)
        };

        bool IsSame(IProperty? stored) => stored?.GetBinaryVectorDataType() == property.GetBinaryVectorDataType();
    }

    private static Type NumberType(Type type)
    {
        type = type.UnwrapNullableType();
        return type.IsEnum ? Enum.GetUnderlyingType(type) : type;
    }

    // Whether a value may be null or missing. A wrong yes only adds a check to the command, so a node not listed here may be.
    private static bool CanBeNull(MongoExpression value) => value switch
    {
        MongoConstantExpression constant => constant.Value is null,
        MongoParameterExpression => MongoAggregationExpressionRenderer.MayBeNullOperand(value),
        // A nested field is missing where its parent is.
        MongoFieldExpression field => field.NullSafe || field.Property.IsNullable || field.ElementName.Contains('.'),
        MongoArrayItemExpression or MongoArrayReduceExpression or MongoMappedArrayReduceExpression or MongoArrayAggregateExpression
            => true,
        // Comparisons and logical operators answer true or false, and a null in a concatenation adds nothing.
        MongoBinaryExpression { IsArithmetic: false } or MongoUnaryExpression { Operator: MongoUnaryOperator.Not }
            or MongoConcatExpression or MongoClockExpression => false,
        MongoCoalesceExpression coalesce => CanBeNull(coalesce.Left) && CanBeNull(coalesce.Right),
        MongoConditionalExpression conditional => CanBeNull(conditional.IfTrue) || CanBeNull(conditional.IfFalse),
        _ => !value.Children.Any() || value.Children.Any(CanBeNull)
    };

    // Fails the update where it is evaluated. It reads a field, so the server can't evaluate it ahead of the documents.
    private static BsonDocument Fail(string message)
        => new("$toInt", new BsonDocument("$concat", new BsonArray { message + ": ", new BsonDocument("$type", "$_id") }));

    // The single-command filter is the AND of every Where's predicate. The stages left out change no document's membership in the
    // affected set: ordering and whole-entity Distinct (a $group by the whole document, then back to the document), and a lookup (and
    // its left $unwind) that only loads related data or is only sorted by. A predicate that reads a lookup's field declines: one command
    // cannot join, and no stored document has the field, so `!c.Orders.Any()` would match every document. Any other stage (paging, an
    // inner unwind, a projection) could change which documents match, so it declines rather than being silently left out.
    private static bool TryBuildFilter(
        IReadOnlyList<MongoPipelineStage> stages, out MongoPipelineFactory? filter, out string? declined)
    {
        filter = null;
        declined = null;
        MongoExpression? predicate = null;
        var lookupAliases = new List<string>();
        foreach (var stage in stages)
        {
            switch (stage)
            {
                case MongoMatchStage match:
                    predicate = predicate is null
                        ? match.Predicate
                        : new MongoBinaryExpression(MongoBinaryOperator.AndAlso, predicate, match.Predicate);
                    break;

                case MongoLookupStage lookup:
                    lookupAliases.Add(lookup.Lookup.As);
                    break;

                case MongoSortStage or MongoAddFieldsStage or MongoUnsetStage or MongoGroupByRootStage { By: null }:
                case MongoReplaceRootStage { MergeOwnerKeySentinels: false }:
                case MongoUnwindStage { PreserveNullAndEmptyArrays: true }:
                    break;

                default:
                    declined = $"the source query lowers to a '{stage.GetType().Name}' stage, which a single-command filter cannot carry";
                    return false;
            }
        }

        if (predicate is not null)
        {
            var match = MongoPipelineFactory.Create([new MongoMatchStage(predicate)], Renderer);
            if (lookupAliases.FirstOrDefault(match.MayReadField) is { } alias)
            {
                declined = $"the filter reads '{alias}', which is joined from another collection, and a single command cannot join";
                return false;
            }

            filter = match;
        }

        return true;
    }

    /// <summary>The filter of a single-command operation (an empty document matches every document).</summary>
    internal BsonDocument BuildFilter(in MongoNativeBuildContext context)
    {
        if (_filter is null)
        {
            return new BsonDocument();
        }

        var pipeline = _filter.Build(context);
        return pipeline[0]["$match"].AsBsonDocument;
    }

    /// <summary>The phase-1 pipeline of a two-phase operation: the source query's, ending in a projection of just each document's <c>_id</c>.</summary>
    internal BsonDocument[] BuildTargetPipeline(in MongoNativeBuildContext context)
    {
        var pipeline = _targets!.Build(context);

        // Last, after any ordering, paging or Distinct, so it cannot change which documents are selected; fewer bytes on the wire.
        // A fresh document per call, so no execution's output aliases another's.
        return [.. pipeline, new BsonDocument("$project", new BsonDocument("_id", 1))];
    }

    /// <summary>
    /// The aggregation expression of each self-referencing setter, keyed by stored path (the <c>$set</c> document the update pipeline
    /// needs). Empty when there is none.
    /// </summary>
    internal BsonDocument BuildSetValues(in MongoNativeBuildContext context)
    {
        if (_values is null)
        {
            return new BsonDocument();
        }

        var values = _values.Build(context)[0]["$set"].AsBsonDocument;
        return _required.Count == 0
            ? values
            : new BsonDocument(values.Select(
                v => _required.TryGetValue(v.Name, out var message)
                    ? new BsonElement(v.Name, new BsonDocument("$ifNull", new BsonArray { v.Value, Fail(message) }))
                    : v));
    }
}

#endif
