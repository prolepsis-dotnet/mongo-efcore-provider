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
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Serializers;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// <see cref="MongoExpressionTranslator"/> — constructed-tuple equality/inequality
/// (<c>new Tuple&lt;string&gt;(c.City) == new Tuple&lt;string&gt;("London")</c>, plus <c>ValueTuple</c>,
/// multi-member, <c>!=</c> and <c>Tuple.Create(...)</c> spellings), and equality of two constructed objects
/// (<c>new { c.City } == new { City = "London" }</c>).
/// </summary>
/// <remarks>
/// Each tuple or object becomes an MQL array of its elements compared with <c>$eq</c>/<c>$ne</c>. In an array a missing field is null, and in a
/// document it is left out. A <see cref="DateTimeOffset"/> becomes its instant. A
/// <c>Tuple.Create(a, b)</c> with no free reference to the query source is funcletized by EF into a
/// <see cref="ConstantExpression"/> holding the whole <see cref="ITuple"/>; a whole-tuple query parameter is handled
/// defensively by per-element <see cref="MongoParameterExpression"/>s that <see cref="MongoPipelineFactory"/> indexes
/// positionally at execution.
/// </remarks>
internal sealed partial class MongoExpressionTranslator
{
    // True with no result refuses the comparison.
    private bool TryTranslateTupleEquality(BinaryExpression be, out MongoExpression? result)
    {
        result = null;

        if (be.Left.Type != be.Right.Type)
            return false;

        MongoExpression[] leftElements, rightElements;
        if (IsTupleType(be.Left.Type))
        {
            if (!TryDecomposeTupleOperand(be.Left, out leftElements)
                || !TryDecomposeTupleOperand(be.Right, out rightElements)
                || leftElements.Length != rightElements.Length)
            {
                return false;
            }
        }
        else if (be.NodeType != ExpressionType.Equal
                 || !be.Left.TryGetProjectionMembers(out var leftMembers)
                 || !be.Right.TryGetProjectionMembers(out var rightMembers)
                 || !leftMembers.Select(m => m.MemberName).SequenceEqual(rightMembers.Select(m => m.MemberName))
                 || !TryTranslateTupleArguments([.. leftMembers.Select(m => m.Value)], out leftElements)
                 || !TryTranslateTupleArguments([.. rightMembers.Select(m => m.Value)], out rightElements))
        {
            return false;
        }

        if (!TryCompareByInstant(leftElements, rightElements))
            return true;

        // A constant/parameter element whose CLR type BsonValue.Create rejects (Guid, ...) must serialize through
        // the property it is compared with; with no such counterpart the whole comparison declines.
        if (!TryRebindUnserializableElements(leftElements, rightElements)
            || !TryRebindUnserializableElements(rightElements, leftElements))
        {
            return false;
        }

        var leftTuple = new MongoTupleExpression(leftElements);
        var rightTuple = new MongoTupleExpression(rightElements);

        // A tuple element renders through the raw $expr field path with no serializer, so a converted member
        // would compare in stored form rather than model form.
        if (!AllFieldsDefaultSerialized(leftTuple) || !AllFieldsDefaultSerialized(rightTuple))
            return false;

        result = new MongoBinaryExpression(
            be.NodeType == ExpressionType.NotEqual ? MongoBinaryOperator.NotEqual : MongoBinaryOperator.Equal,
            leftTuple,
            rightTuple);
        return true;
    }

    // Replaces, in place, each pair of dates by their instants, also in objects within the objects. False for a date that has no stored form to read
    // the instant from, such as `x.Sent.AddDays(1)`: it would be compared with a stored document.
    private bool TryCompareByInstant(MongoExpression[] left, MongoExpression[] right)
    {
        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] is MongoDocumentConstructionExpression leftObject && right[i] is MongoDocumentConstructionExpression rightObject
                && leftObject.Members.Select(m => m.MemberName).SequenceEqual(rightObject.Members.Select(m => m.MemberName)))
            {
                MongoExpression[] leftElements = [.. leftObject.Members.Select(m => m.Value)], rightElements = [.. rightObject.Members.Select(m => m.Value)];
                if (!TryCompareByInstant(leftElements, rightElements))
                    return false;

                (left[i], right[i]) = (new MongoTupleExpression(leftElements), new MongoTupleExpression(rightElements));
            }
            else if (IsDate(left[i]) || IsDate(right[i]))
            {
                if (TryGetInstant(left[i]) is not { } leftInstant || TryGetInstant(right[i]) is not { } rightInstant)
                    return false;

                (left[i], right[i]) = (leftInstant, rightInstant);
            }
        }

        return true;

        static bool IsDate(MongoExpression value)
            => ((value as MongoParameterExpression)?.ValueType ?? value.Type).UnwrapNullableType() == typeof(DateTimeOffset);
    }

    private MongoExpression? TryGetInstant(MongoExpression date)
    {
        if (!IsStoredDateTimeOffsetValue(date))
            return null;

        _comparesStoredInstant = true;
        return ReadKnownValue(date) is { } read
            ? DateTimeOffsetBound(values => BoundValue(read(values), DateTimeOffsetBoundKind.Instant), DateTimeOffsetBoundKind.Instant, typeof(long?))
            : date is MongoFieldExpression field
                ? InstantKey(StoredOffset.Of(field))
                : new MongoInstantExpression(date, isKey: true);
    }

    // What a constant or a parameter is in each execution, or null for anything else.
    private static Func<IReadOnlyDictionary<string, object?>, object?>? ReadKnownValue(MongoExpression value)
    {
        switch (value)
        {
            case MongoConstantExpression { Value: var constant }:
                return _ => constant;

            case MongoParameterExpression { Name: var name } parameter:
                var read = parameter.RuntimeEvaluator ?? (values => values[name]);
                if (parameter is { ExtractFromEntityValue: true, ForSerialization: { } property })
                    return values => read(values) is { } entity ? property.GetGetter().GetClrValue(entity) : null;

                return parameter.ArrayElementIndex is { } index
                    ? values => MongoPipelineFactory.ElementOf(read(values), index, name)
                    : read;

            default:
                return null;
        }
    }

    /// <summary>
    /// <c>list.Contains(new { x.Sent, x.Flag })</c>, or a tuple with a date. Each item of the list is sent as an array, which the values of the row are
    /// too, as for an equality. Passes over (returns false) for anything else; true with no result refuses the query.
    /// </summary>
    private bool TryTranslateRowInList(Expression collection, Expression item, out MongoExpression? result)
    {
        result = null;
        item = Unwrap(item);
        MongoExpression[] elements;
        List<(Type Type, Func<object, object?> Read)> members;
        if (IsTupleType(item.Type))
        {
            // The tuple serializer writes the others, except for the last item of a longer one, which it puts in an array of its own.
            members = TupleItems(item.Type);
            if (members.Count < 8 && !members.Exists(m => HasDate(m.Type)))
                return false;

            if (!TryDecomposeTupleOperand(item, out elements) || elements.Length != members.Count)
                return true;
        }
        else if (MongoElementSelectorRewriter.IsAnonymousType(item.Type) && item.TryGetProjectionMembers(out var values))
        {
            members = ObjectMembers(item.Type, values.Select(v => v.MemberName));
            if (!TryTranslateTupleArguments([.. values.Select(v => v.Value)], out elements))
                return true;
        }
        else
        {
            return false;
        }

        // A list that holds values of the row: compared as documents, so not with a date.
        if (!RuntimeClock.IsClosed(collection))
            return HasDate(item.Type);

        if (ToSent(elements, members) is not var (row, write)
            || !AllFieldsDefaultSerialized(row)
            || !MongoAggregationExpressionRenderer.CanRender(row))
        {
            return true;
        }

        var readList = RuntimeClock.CompileEvaluator(collection);
        result = new MongoComputedInExpression(
            row,
            new MongoParameterExpression(
                NativeQueryParameter.CreateSyntheticName("runtime", Interlocked.Increment(ref _runtimeParameterSeed)),
                forSerialization: null, rawElementType: typeof(BsonValue),
                runtimeEvaluator: values => ((IEnumerable?)readList(values) ?? Array.Empty<object>()).Cast<object?>().Select(write).ToList()),
            negated: false);
        return true;

        static bool HasDate(Type type)
            => type.UnwrapNullableType() == typeof(DateTimeOffset)
               || (IsTupleType(type) || MongoElementSelectorRewriter.IsAnonymousType(type)) && type.GetGenericArguments().Any(HasDate);

        // Tuple<T1, .., T7, TRest> has the rest of its items in another tuple. ITuple numbers them all.
        static List<(Type, Func<object, object?>)> TupleItems(Type type)
        {
            var types = type.GetGenericArguments().ToList();
            while (types.Count > 0 && types.Count % 7 == 1 && types.Count > 7 && IsTupleType(types[^1]))
            {
                var rest = types[^1].GetGenericArguments();
                types.RemoveAt(types.Count - 1);
                types.AddRange(rest);
            }

            return [.. types.Select((t, i) => (t, (Func<object, object?>)(tuple => ((ITuple)tuple)[i])))];
        }

        static List<(Type, Func<object, object?>)> ObjectMembers(Type type, IEnumerable<string> names)
            => [.. names.Select(name => type.GetProperty(name)!).Select(p => (p.PropertyType, (Func<object, object?>)p.GetValue))];

        // The values of the row, and how an item of the list is written to be compared with them. An object within it is an array too.
        (MongoTupleExpression Row, Func<object?, BsonValue> Write)? ToSent(
            IReadOnlyList<MongoExpression> row, List<(Type Type, Func<object, object?> Read)> members)
        {
            var sent = new MongoExpression[row.Count];
            var writers = new Func<object, BsonValue>[row.Count];
            for (var i = 0; i < row.Count; i++)
            {
                var (type, read) = members[i];
                if (type.UnwrapNullableType() == typeof(DateTimeOffset))
                {
                    if (TryGetInstant(row[i]) is not { } instant)
                        return null;

                    sent[i] = instant;
                    writers[i] = listed => (BsonValue)BoundValue(read(listed), DateTimeOffsetBoundKind.Instant);
                }
                else if (row[i] is MongoDocumentConstructionExpression nested && MongoElementSelectorRewriter.IsAnonymousType(type))
                {
                    if (ToSent([.. nested.Members.Select(m => m.Value)], ObjectMembers(type, nested.Members.Select(m => m.MemberName))) is not var (nestedRow, writeNested))
                        return null;

                    sent[i] = nestedRow;
                    writers[i] = listed => writeNested(read(listed));
                }
                else if (HasDate(type))
                {
                    return null;
                }
                else
                {
                    var serializer = BsonSerializerFactory.CreateTypeSerializer(type);
                    sent[i] = row[i];
                    writers[i] = listed => BsonValueSerializer.SerializeNullAware(serializer, read(listed));
                }
            }

            return (new MongoTupleExpression(sent), listed => listed is null ? BsonNull.Value : new BsonArray(writers.Select(write => write(listed))));
        }
    }

    /// <summary>
    /// Rebinds, in place, each constant/parameter element that <c>BsonValue.Create</c> cannot serialize
    /// (<see cref="NativeSlotPopulator.TryProbeBareValueRenders"/>; <see cref="Guid"/>, ...) to the <see cref="IProperty"/>
    /// of the field at the same position in <paramref name="others"/>, or, where that is not a field, to its type's own serializer. Returns
    /// <see langword="false"/> when neither can serialize it. Elements <c>BsonValue.Create</c> handles are left untouched.
    /// </summary>
    private static bool TryRebindUnserializableElements(MongoExpression[] elements, MongoExpression[] others)
    {
        for (var i = 0; i < elements.Length; i++)
        {
            var declaredType = elements[i] switch
            {
                MongoConstantExpression { ForSerialization: null } constant => constant.Type,
                MongoParameterExpression { ForSerialization: null, ValueType: { } valueType } => valueType,
                _ => null
            };

            if (declaredType is null || NativeSlotPopulator.TryProbeBareValueRenders(elements[i], declaredType))
                continue;

            if (others[i] is not MongoFieldExpression field)
            {
                // Beside another value, or something computed from fields that are stored as their types' default BSON.
                var serialized = declaredType.IsValueType ? TranslateElementValue(elements[i], ForComputed(declaredType)) : null;
                if (serialized is null)
                    return false;

                elements[i] = serialized;
                continue;
            }

            elements[i] = elements[i] switch
            {
                MongoConstantExpression constant => new MongoConstantExpression(constant.Value, field.Property),
                MongoParameterExpression parameter => new MongoParameterExpression(
                    parameter.Name, field.Property, arrayElementIndex: parameter.ArrayElementIndex,
                    valueType: parameter.ValueType, runtimeEvaluator: parameter.RuntimeEvaluator),
                _ => elements[i]
            };
        }

        return true;
    }

    // A value of the query in the stored form of an array's element.
    private static MongoExpression? TranslateElementValue(MongoExpression value, MongoArrayElementInfo element)
        => value switch
        {
            MongoConstantExpression { Value: { } constant } when SerializeElement(element, constant) is { } serialized
                => new MongoConstantExpression(serialized, forSerialization: null),
            MongoParameterExpression parameter
                => new MongoParameterExpression(
                    parameter.Name, forSerialization: null, arrayElementIndex: parameter.ArrayElementIndex, valueType: parameter.ValueType,
                    runtimeEvaluator: parameter.RuntimeEvaluator, explicitSerializer: element.Serializer),
            _ => null
        };

    private static bool IsTupleType(Type type)
        => typeof(ITuple).IsAssignableFrom(type);

    private bool TryDecomposeTupleOperand(Expression operand, out MongoExpression[] elements)
    {
        switch (operand)
        {
            case NewExpression newTuple:
                return TryTranslateTupleArguments(newTuple.Arguments, out elements);

            case MethodCallExpression call when IsTupleCreateCall(call):
                return TryTranslateTupleArguments(call.Arguments, out elements);

            // A funcletized Tuple.Create(...) (the common shape).
            case ConstantExpression { Value: ITuple tupleValue }:
            {
                var constantElements = new MongoExpression[tupleValue.Length];
                for (var i = 0; i < tupleValue.Length; i++)
                    constantElements[i] = new MongoConstantExpression(tupleValue[i], forSerialization: null);

                elements = constantElements;
                return true;
            }

            default:
                // Defensive: a whole-tuple query parameter; MongoPipelineFactory extracts each ArrayElementIndex from the ITuple.
                if (NativeQueryParameter.TryGetQueryParameterName(operand, out var parameterName))
                {
                    var elementTypes = operand.Type.GetGenericArguments();
                    var parameterElements = new MongoExpression[elementTypes.Length];
                    for (var i = 0; i < elementTypes.Length; i++)
                    {
                        parameterElements[i] = new MongoParameterExpression(
                            parameterName, forSerialization: null, arrayElementIndex: i, valueType: elementTypes[i]);
                    }

                    elements = parameterElements;
                    return true;
                }

                elements = [];
                return false;
        }
    }

    private bool TryTranslateTupleArguments(
        IReadOnlyList<Expression> arguments, out MongoExpression[] elements)
    {
        var translated = new MongoExpression[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
        {
            var element = TranslateOperand(arguments[i]);
            if (element is null)
            {
                elements = [];
                return false;
            }

            translated[i] = element;
        }

        elements = translated;
        return true;
    }

    private static bool IsTupleCreateCall(MethodCallExpression call)
        => call.Method is { IsStatic: true, IsGenericMethod: true, Name: nameof(Tuple.Create) }
            && call.Method.DeclaringType == typeof(Tuple);
}
