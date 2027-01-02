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
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Serializers;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// <see cref="MongoExpressionTranslator"/> — equality of an object that the query makes, a tuple or an object with named members, with another one or
/// with a captured one: <c>new Tuple&lt;string&gt;(c.City) == tuple</c>, <c>new { c.City } != new { City = "London" }</c>, <c>new { c.City }.Equals(row)</c>.
/// </summary>
/// <remarks>
/// Two such objects are equal if their members are, for <c>==</c> too, where C# compares the references. Each becomes an MQL array of its members, compared
/// with <c>$eq</c>/<c>$ne</c>. In an array a missing field is null, and in a document it is left out. A <see cref="DateTimeOffset"/> becomes its
/// instant. EF turns an object without a reference to the row into one constant or parameter, whose members are read one by one, a parameter's for each execution.
/// </remarks>
internal sealed partial class MongoExpressionTranslator
{
    // Passes over (returns false) unless the query makes one of the objects, and the other one too or it is captured. So not for a property with a converter
    // that is compared with `new Key { .. }`. True with no result refuses the comparison.
    private bool TryTranslateObjectEquality(
        Expression left, Expression right, bool isNotEqual, out MongoExpression? result, MethodInfo? comparison = null)
    {
        result = null;
        (left, right) = (Unwrap(left.RemoveObjectConvert()), Unwrap(right.RemoveObjectConvert()));
        if (left.Type != right.Type
            || !IsMadeByQuery(left) && !IsMadeByQuery(right)
            || !IsMadeOrCaptured(left) || !IsMadeOrCaptured(right)
            || left is ConstantExpression { Value: null } || right is ConstantExpression { Value: null })
        {
            return false;
        }

        // The server doesn't know what an operator of the user's does. That of a record is generated, and calls the `Equals` of the record, which is
        // generated too unless the user wrote it.
        if (comparison is not null
            && !(IsGenerated(comparison) && left.Type.GetMethod(nameof(Equals), [left.Type]) is { } equals && IsGenerated(equals)))
        {
            return true;
        }

        var captured = new List<Expression>();
        if (TranslateMembers(left, right, captured) is not var (leftMembers, rightMembers))
            return true;

        // An array element renders as the stored value, so a converted member would be compared in another form than the other side's.
        if (!AllFieldsDefaultSerialized(leftMembers) || !AllFieldsDefaultSerialized(rightMembers))
            return true;

        result = new MongoBinaryExpression(isNotEqual ? MongoBinaryOperator.NotEqual : MongoBinaryOperator.Equal, leftMembers, rightMembers);

        // Nothing that the query makes equals a captured object that is null.
        foreach (var value in captured)
        {
            result = new MongoBinaryExpression(
                isNotEqual ? MongoBinaryOperator.OrElse : MongoBinaryOperator.AndAlso,
                CreateRuntimeParameter(Expression.MakeBinary(isNotEqual ? ExpressionType.Equal : ExpressionType.NotEqual, Expression.Convert(value, typeof(object)), Expression.Constant(null)), null),
                result);
        }

        return true;
    }

    private static bool IsMadeOrCaptured(Expression node)
        => IsMadeByQuery(node) || RuntimeClock.IsClosed(node);

    private static bool IsGenerated(MethodInfo method)
        => method.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    /// <summary>Whether <paramref name="node"/> makes a tuple or an object whose members are known.</summary>
    internal static bool IsMadeByQuery(Expression node)
        => node is NewExpression && IsTupleType(node.Type)
           || node is MethodCallExpression call && IsTupleCreateCall(call)
           || node.TryGetProjectionMembers(out _);

    private (MongoTupleExpression Left, MongoTupleExpression Right)? TranslateMembers(Expression left, Expression right, List<Expression> captured)
    {
        if (MembersOf(left, captured) is not { } leftMembers
            || MembersOf(right, captured) is not { } rightMembers
            || !leftMembers.Select(m => m.Name).SequenceEqual(rightMembers.Select(m => m.Name)))
        {
            return null;
        }

        var leftElements = new MongoExpression[leftMembers.Count];
        var rightElements = new MongoExpression[leftMembers.Count];
        for (var i = 0; i < leftElements.Length; i++)
        {
            var (leftValue, rightValue) = (Unwrap(leftMembers[i].Value), Unwrap(rightMembers[i].Value));
            if (leftValue.Type == rightValue.Type && (IsMadeByQuery(leftValue) || IsMadeByQuery(rightValue)))
            {
                if (TranslateMembers(leftValue, rightValue, captured) is not var (leftNested, rightNested))
                    return null;

                (leftElements[i], rightElements[i]) = (leftNested, rightNested);
            }
            else if (TranslateMember(leftMembers[i].Value) is { } leftElement && TranslateMember(rightMembers[i].Value) is { } rightElement
                     && TryCompareCharsAlike(leftValue.Type, rightValue.Type, ref leftElement, ref rightElement))
            {
                (leftElements[i], rightElements[i]) = (leftElement, rightElement);
            }
            else
            {
                return null;
            }
        }

        // A constant/parameter element whose CLR type BsonValue.Create rejects (Guid, ...) must serialize through
        // the property it is compared with; with no such counterpart the whole comparison declines.
        return TryCompareByInstant(leftElements, rightElements)
               && TryRebindUnserializableElements(leftElements, rightElements)
               && TryRebindUnserializableElements(rightElements, leftElements)
            ? (new MongoTupleExpression(leftElements), new MongoTupleExpression(rightElements))
            : null;

        // A member of a captured object, or a value such as `new Guid(..)`, is read for each execution.
        MongoExpression? TranslateMember(Expression value)
            => RuntimeClock.IsClosed(value) && !(IsSimpleValue(Unwrap(value)) && TranslateOperand(value) is not null)
                ? CreateRuntimeParameter(value, null)
                : TranslateOperand(value);
    }

    /// <summary>
    /// The members of an object that the query makes, or of a tuple or anonymous object that is known before the query runs; null for anything else.
    /// Each captured object that can be null is added to <paramref name="captured"/>; its members are then read as their defaults.
    /// </summary>
    private static List<(string Name, Expression Value)>? MembersOf(Expression node, List<Expression> captured)
    {
        if (node.TryGetProjectionMembers(out var members))
            return [.. members];

        var type = node.Type;
        var arguments = node switch
        {
            NewExpression made when IsTupleType(type) => made.Arguments,
            MethodCallExpression call when IsTupleCreateCall(call) => call.Arguments,
            _ => null
        };
        if (arguments is not null)
        {
            // The last argument of `new Tuple<T1, .., T7, TRest>(..)` is a tuple with the rest of the items.
            List<Expression> items = [.. arguments];
            if (node is NewExpression && items.Count == 8)
            {
                if (MembersOf(Unwrap(items[7]), captured) is not { } rest)
                    return null;

                items = [.. items.Take(7), .. rest.Select(m => m.Value)];
            }

            return [.. items.Select((item, i) => ("Item" + (i + 1), item))];
        }

        // Of a captured object of another class it isn't known which members make it equal.
        if (!RuntimeClock.IsClosed(node) || !ComparesByMembers(type))
            return null;

        var constant = (node as ConstantExpression)?.Value;
        if (constant is null && !type.IsValueType)
            captured.Add(node);

        return IsTupleType(type)
            ? [.. ItemTypes(type).Select((t, i) => ("Item" + (i + 1), Read(
                t, Expression.Convert(Expression.Property(Expression.Convert(node, typeof(ITuple)), "Item", Expression.Constant(i)), t))))]
            : [.. type.GetConstructors()[0].GetParameters().Select(p => (p.Name!, Read(p.ParameterType, Expression.Property(node, p.Name!))))];

        Expression Read(Type memberType, Expression read)
            => constant is not null
                ? Expression.Constant(Expression.Lambda(read).Compile().DynamicInvoke(), memberType)
                : Expression.Condition(
                    type.IsValueType ? Expression.Constant(false) : Expression.ReferenceEqual(Expression.Convert(node, typeof(object)), Expression.Constant(null)),
                    Expression.Default(memberType), read);
    }

    // The types of the items as ITuple numbers them: Tuple<T1, .., T7, TRest> has the rest of its items in another tuple.
    private static List<Type> ItemTypes(Type type)
    {
        var types = type.GetGenericArguments();
        return types.Length == 8 && IsTupleType(types[7]) ? [.. types.Take(7), .. ItemTypes(types[7])] : [.. types];
    }

    // Replaces, in place, each pair of dates by their instants. False for a date that has no stored form to read the instant from, such as
    // `x.Sent.AddDays(1)`: it would be compared with a stored document.
    private bool TryCompareByInstant(MongoExpression[] left, MongoExpression[] right)
    {
        for (var i = 0; i < left.Length; i++)
        {
            if (!IsDate(left[i]) && !IsDate(right[i]))
                continue;

            if (TryGetInstant(left[i]) is not { } leftInstant || TryGetInstant(right[i]) is not { } rightInstant)
                return false;

            (left[i], right[i]) = (leftInstant, rightInstant);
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
            var types = ItemTypes(item.Type);
            if (types.Count < 8 && !types.Exists(t => HasDate(t) || t.UnwrapNullableType() == typeof(char)))
                return false;

            members = [.. types.Select((t, i) => (t, (Func<object, object?>)(tuple => ((ITuple)tuple)[i])))];
            if (!TryTranslateTupleItems(item, out elements) || elements.Length != members.Count)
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
                    // A character of a text, so the chars of the list are sent as text too.
                    var isText = IsCharAsString(row[i]);
                    if (isText && AsCharString(row[i]) is null || HoldsCharText(row[i]))
                        return null;

                    var serializer = isText ? CharAsString : BsonSerializerFactory.CreateTypeSerializer(type);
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

    // Within an object or a tuple, where the other side would send its chars as numbers.
    private static bool HoldsCharText(MongoExpression value)
        => value is MongoTupleExpression or MongoDocumentConstructionExpression
           && value.Children.Any(member => IsCharAsString(member) || HoldsCharText(member));

    private static bool IsTupleType(Type type)
        => typeof(ITuple).IsAssignableFrom(type);

    // The items of a tuple that the query makes.
    private bool TryTranslateTupleItems(Expression tuple, out MongoExpression[] elements)
    {
        elements = [];
        return IsMadeByQuery(tuple)
               && MembersOf(tuple, []) is { } items
               && TryTranslateTupleArguments([.. items.Select(m => m.Value)], out elements);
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

    // The `Equals` of these types compares the members. That of another class that the query makes compares the references, or is the user's own.
    private static bool ComparesByMembers(Type type)
        => IsTupleType(type) || MongoElementSelectorRewriter.IsAnonymousType(type);

    private static bool IsTupleCreateCall(MethodCallExpression call)
        => call.Method is { IsStatic: true, IsGenericMethod: true, Name: nameof(Tuple.Create) }
            && call.Method.DeclaringType == typeof(Tuple);
}
