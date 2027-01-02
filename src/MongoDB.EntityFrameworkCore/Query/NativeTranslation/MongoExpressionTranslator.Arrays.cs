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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Serializers;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// <see cref="MongoExpressionTranslator"/> — LINQ operators over an array stored in the document: a primitive collection
/// (<c>x.Nums[1] == 7</c>, <c>x.Nums.Skip(1).Contains(8)</c>, <c>x.Nums.Any(n =&gt; n &gt; 7)</c>) or an owned or complex collection
/// (<c>x.Addresses[0].City == "Oslo"</c>, <c>x.Addresses.Where(...).Count()</c>).
/// </summary>
/// <remarks>
/// <para>
/// An item the array doesn't have (<c>x.Nums[99]</c>, or <c>First()</c> of an empty array) reads as null, like a missing field, where C#
/// throws: it equals null, differs from every value, and no relational operator is true for it. <c>string.Compare</c> and <c>CompareTo</c>
/// order it before every string, as they do a null field.
/// </para>
/// <para>
/// A plain count, <c>Any()</c> or <c>Contains</c> of a stored array, and a quantifier over an owned or complex collection, have their own arms
/// with an index-usable form. These methods take the rest.
/// </para>
/// </remarks>
internal sealed partial class MongoExpressionTranslator
{
    // Set on the translator of a predicate or selector over an array of scalars: its parameter, and what it stands for. Such an element has no
    // members, so nothing but an outer-scoped member resolves against the model (see TryResolveMember, TryBeginOwnedHopWalk).
    private ParameterExpression? ElementValueParam { get; init; }

    private MongoCurrentElementExpression? ElementValue { get; init; }

    /// <summary>A value computed from a stored array: an item, a reduction or the current element. <see langword="null"/> when it isn't one.</summary>
    private MongoExpression? TranslateArrayValue(Expression node)
    {
        while (node is MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullable }
               && Nullable.GetUnderlyingType(nullable.Type) is not null)
        {
            node = nullable;
        }

        // args[0], where args is a captured list, is a value of its own.
        if (IsSimpleValue(node))
            return null;

        if (node is ParameterExpression parameter)
            return ReferenceEquals(parameter, ElementValueParam) ? ElementValue : null;

        // x.L.Count, where L is a list that a grouped Select made
        if (ProjectedAliasScope is not null && node is MemberExpression { Member.Name: "Count" or "Length", Expression: { } counted } && node.Type == typeof(int))
        {
            return TryTranslateArray(counted, out var list)
                ? new MongoArrayAggregateExpression(MongoArrayAggregateExpression.SizeOperator, list, typeof(int))
                : null;
        }

        // x.Text.Split(' ').Length
        if (node is UnaryExpression { NodeType: ExpressionType.ArrayLength, Operand: var parts })
        {
            return TryTranslateArray(parts, out var split) && split.SplitText is not null
                   && new MongoArrayAggregateExpression(MongoArrayAggregateExpression.SizeOperator, split, typeof(int)) is var length
                   && MongoAggregationExpressionRenderer.CanRender(length)
                ? length
                : null;
        }

        var value = TranslateArrayItem(node)
                    ?? (node is MethodCallExpression call
                        ? TranslateArrayAggregate(call) ?? TranslateArrayQuantifier(call) ?? TranslateArrayContains(call) ?? TranslateSequenceEqual(call)
                        : null);
        return value is not null && MongoAggregationExpressionRenderer.CanRender(value) ? value : null;
    }

    /// <summary>
    /// A scalar array computed from a stored one, as a projection leaf: <c>x.Nums.Skip(1).ToList()</c>. Its elements are read back through
    /// the leaf type's own serializer, so they must be stored as that type's default BSON.
    /// </summary>
    internal bool TryTranslateArrayLeaf(Expression leaf, [NotNullWhen(true)] out MongoArrayExpression? array)
    {
        array = null;
        if (leaf is not MethodCallExpression
            || leaf.Type.TryGetEnumerableElementType() is not { } elementType
            || !(leaf.Type.IsArray || BsonSerializerFactory.IsSupportedCollectionType(leaf.Type))
            || IsList(leaf)
            || !TryTranslateArray(leaf, out var translated)
            || !(translated.Element.IsDefaultSerialized || ReferenceEquals(translated.Element.Serializer, CharAsString))
            || translated.Element.ClrType != elementType
            // A final Select splits on the client. What reads the rows would take two arrays with the same parts for equal, and .NET doesn't.
            || translated.SplitText is not null
            || NativeDateTimeKindReadBack.ReferencesKindSensitiveProperty(translated)
            || !MongoAggregationExpressionRenderer.CanRender(translated))
        {
            return false;
        }

        array = translated;
        return true;
    }

    /// <summary>
    /// A member of an item of a stored array, whose property is not stored as its type's default BSON: <c>x.Lines[1].Code</c>. As a projection leaf
    /// it is read back through the property's serializer.
    /// </summary>
    internal bool TryTranslateStoredArrayItem(Expression leaf, [NotNullWhen(true)] out MongoArrayItemExpression? item)
    {
        item = TranslateArrayItem(leaf) as MongoArrayItemExpression;
        if (item is not { IsReadThroughProperty: true } || !MongoAggregationExpressionRenderer.CanRender(item))
            item = null;

        return item is not null;
    }

    /// <summary>
    /// A list made of a group's elements, as a member of the grouped result. Its elements are read back one by one, through the serializer they are
    /// stored with or as the members of what they are made into.
    /// </summary>
    internal bool TryTranslateGroupList(Expression leaf, IEntityType? entityType, [NotNullWhen(true)] out MongoArrayExpression? list)
        => TryTranslateArray(leaf, out list)
           && (list.Element is { Serializer: not null } or { Construction: not null }
               || entityType is not null && list.Element.Construction is null && list.Element.StructuralType == entityType)
           && list.Element.ClrType == leaf.Type.TryGetEnumerableElementType()
           && list.SplitText is null
           && MongoAggregationExpressionRenderer.CanRender(list);

    private MongoExpression? TranslateArrayItem(Expression node)
    {
        if (TryTranslateItem(node, out var item))
            return item.Value.StructuralType is null ? item : null;

        // x.Addresses[0].City, x.Addresses[0].Home.City
        if (!TryMatchItemMember(node, out var receiver, out var names)
            || !TryTranslateItem(receiver, out var document)
            || document.Value.StructuralType is not { } documentType
            || !StructuralPath.TryResolve(documentType, names, names.Count - 1, out var resolved)
            || resolved.Leaf is not IProperty property
            || !IsStored(property))
        {
            return null;
        }

        return new MongoArrayItemExpression(
            document.Array, document.Index, ForProperty(property, node.Type), JoinPath(document.MemberPath ?? "", string.Join(".", resolved.Segments)),
            isOrDefault: document.IsOrDefault);
    }

    // The member chain read from an element access: its root-first names, and the access itself.
    private static bool TryMatchItemMember(Expression node, out Expression receiver, out List<string> names)
    {
        names = [];
        receiver = node;
        while (receiver.TryGetMemberOrEFProperty(out var inner, out var name))
        {
            names.Add(name);
            receiver = inner.RemoveConvert();
        }

        names.Reverse();
        return names.Count > 0 && receiver is MethodCallExpression or BinaryExpression { NodeType: ExpressionType.ArrayIndex };
    }

    /// <summary>An item by position: <c>ElementAt</c>, an indexer, <c>First</c>, <c>Last</c> and their <c>OrDefault</c> forms.</summary>
    private bool TryTranslateItem(Expression node, [NotNullWhen(true)] out MongoArrayItemExpression? item)
    {
        item = null;
        if (!TryMatchItem(node, out var source, out var position, out var fromEnd, out var predicate, out var orDefault)
            || !TryTranslateArray(source, out var sourceArray)
            || (predicate is null ? sourceArray : TranslateFilter(sourceArray, predicate)) is not { IsOrdered: true } array
            || IsArray(array.Element))
        {
            return false;
        }

        MongoExpression? index = null;
        if (!fromEnd)
        {
            index = position is null ? new MongoConstantExpression(0, forSerialization: null) : TranslatePosition(position);
            if (index is null)
                return false;

            // No array has a negative position, and the server would count it from the end.
            if (index is MongoConstantExpression { Value: < 0 })
                index = new MongoConstantExpression(int.MaxValue, forSerialization: null);
        }

        var value = array.Element;
        string? memberPath = null;

        // Select(a => a.City).ElementAt(0) reads the member of one document rather than building the array of every document's.
        if (array is { Operation: MongoArrayOperation.Map, Argument: MongoFieldExpression selected, Source.Element.IsStoredDocument: true })
        {
            memberPath = selected.ElementName;
            array = array.Source;
        }

        BsonValue? defaultValue = null;
        if (orDefault && value.StructuralType is null && value.ClrType.IsValueType && Nullable.GetUnderlyingType(value.ClrType) is null)
        {
            if (SerializeElement(value, Activator.CreateInstance(value.ClrType)) is not { } serializedDefault)
                return false;

            defaultValue = serializedDefault;
        }

        item = new MongoArrayItemExpression(array, index, value, memberPath, defaultValue, orDefault);
        return true;
    }

    private static bool TryMatchItem(
        Expression node,
        [NotNullWhen(true)] out Expression? source,
        out Expression? position,
        out bool fromEnd,
        out LambdaExpression? predicate,
        out bool orDefault)
    {
        source = null;
        position = null;
        fromEnd = false;
        predicate = null;
        orDefault = false;

        switch (node)
        {
            case BinaryExpression { NodeType: ExpressionType.ArrayIndex } arrayIndex:
                source = arrayIndex.Left;
                position = arrayIndex.Right;
                return true;

            case MethodCallExpression { Method: { Name: "get_Item", IsStatic: false }, Object: { } list, Arguments: [{ } listIndex] }
                when listIndex.Type == typeof(int) && list.Type.TryGetEnumerableElementType() == node.Type:
                source = list;
                position = listIndex;
                return true;

            case MethodCallExpression call when IsSequenceOperator(call):
                source = call.Arguments[0];
                orDefault = call.Method.Name.EndsWith("OrDefault", StringComparison.Ordinal);
                switch (call.Method.Name)
                {
                    case nameof(Enumerable.ElementAt) or nameof(Enumerable.ElementAtOrDefault)
                        when call.Arguments is [_, var at] && at.Type == typeof(int):
                        position = at;
                        return true;

                    case nameof(Enumerable.First) or nameof(Enumerable.FirstOrDefault)
                        or nameof(Enumerable.Last) or nameof(Enumerable.LastOrDefault):
                        fromEnd = call.Method.Name.StartsWith("Last", StringComparison.Ordinal);
                        return call.Arguments.Count == 1
                               || (call.Arguments.Count == 2 && TryGetElementLambda(call.Arguments[1], out predicate));

                    default:
                        return false;
                }

            default:
                return false;
        }
    }

    /// <summary><c>Count</c>, <c>Max</c>, <c>Min</c>, <c>Sum</c> and <c>Average</c>, with or without a predicate or selector.</summary>
    private MongoExpression? TranslateArrayAggregate(MethodCallExpression call)
    {
        if (!IsSequenceOperator(call) || call.Arguments.Count > 2)
            return null;

        var operatorName = call.Method.Name switch
        {
            nameof(Enumerable.Count) or nameof(Enumerable.LongCount) => MongoArrayAggregateExpression.SizeOperator,
            nameof(Enumerable.Max) => "$max",
            nameof(Enumerable.Min) => "$min",
            nameof(Enumerable.Sum) => "$sum",
            nameof(Enumerable.Average) => "$avg",
            _ => null
        };

        LambdaExpression? lambda = null;
        if (operatorName is null
            || (call.Arguments.Count == 2 && !TryGetElementLambda(call.Arguments[1], out lambda))
            || !TryTranslateArray(call.Arguments[0], out var source))
        {
            return null;
        }

        var array = lambda is null ? source
            : operatorName == MongoArrayAggregateExpression.SizeOperator ? TranslateFilter(source, lambda)
            : TranslateMap(source, lambda);
        if (array is null)
            return null;

        if (operatorName is "$sum" or "$avg")
            array = ExactDecimal.EnsureElements(array, call.Type);

        var reducible = operatorName switch
        {
            MongoArrayAggregateExpression.SizeOperator => true,
            "$max" or "$min" => IsServerOrdered(array.Element, allowString: true),
            _ => array.Element.IsDefaultSerialized && IsNumericType(array.Element.ClrType)
        };

        return reducible ? new MongoArrayAggregateExpression(operatorName, array, call.Type) : null;
    }

    /// <summary><c>Any</c>, <c>Any(predicate)</c> and <c>All(predicate)</c>.</summary>
    private MongoExpression? TranslateArrayQuantifier(MethodCallExpression call)
    {
        if (!TryMatchQuantifierMethod(call, out var kind, out var source, out var lambda)
            || !TryTranslateArray(source, out var array))
        {
            return null;
        }

        MongoExpression result;
        if (lambda is null)
        {
            result = new MongoBinaryExpression(
                MongoBinaryOperator.GreaterThanOrEqual,
                new MongoArrayAggregateExpression(MongoArrayAggregateExpression.SizeOperator, array, typeof(int)),
                new MongoConstantExpression(1, forSerialization: null));
        }
        else
        {
            if (TranslateElementPredicate(array.Element, lambda) is not { } predicate)
                return null;

            // All(p) is "no element that p isn't true for". Not is the exact complement in both dialects: a null element answers false to any
            // comparison with a value, as in C#.
            if (predicate.AnyNode(n => n is MongoInstantExpression))
                _comparesStoredInstant = true;

            result = kind == MongoQuantifierKind.Any
                ? NarrowByInstantRange(array, predicate)
                : MongoArrayAnyExpression.Any(array, new MongoUnaryExpression(MongoUnaryOperator.Not, predicate), negated: true);
        }

        return MongoAggregationExpressionRenderer.CanRender(result) ? result : null;
    }

    /// <summary>
    /// <c>array.Contains(item)</c> over anything but a plain array field and a value that can't be null, and <c>values.Contains(element)</c>
    /// for a value read from an array.
    /// </summary>
    private MongoExpression? TranslateArrayContains(MethodCallExpression call)
    {
        if (!TryMatchContainsMethod(call, out var collection, out var item)
            && !TryMatchSequenceContains(call, out collection, out item))
        {
            return null;
        }

        // A list has forms of its own, which an index can serve; see TranslateListContains for what they don't take.
        if (IsList(collection))
            return TranslateValuesContainArrayValue(collection, item);

        return TryTranslateArray(collection, out var array) ? TranslateArrayContains(array, item) : null;
    }

    /// <summary>
    /// <c>list.Contains(item)</c> for a list that holds values of the row (<c>new[] { 1, x.Rank }.Contains(x.Level)</c>), or a computed item.
    /// </summary>
    private MongoExpression? TranslateListContains(Expression collection, Expression item)
    {
        if (!IsList(collection) || !TryTranslateArray(collection, out var array))
            return null;

        // new[] { x.At.DateTime, day }.Contains(time): if everything is known, all are compared as clock times.
        if (item.Type.UnwrapNullableType() == typeof(DateTime)
            && array is { Operation: MongoArrayOperation.Values, Element.IsDefaultSerialized: true }
            && TranslateOperand(item) is { } needle
            && (MongoClockTimes.HoldsClockTime(needle) || array.Items?.Any(MongoClockTimes.HoldsClockTime) == true)
            && MongoClockTimes.AsClockTime(needle) is not null
            && TranslateList(collection, ForClockTimes(array.Element.ClrType)) is { } clockTimes)
        {
            array = clockTimes;
        }

        return TranslateArrayContains(array, item);
    }

    private MongoExpression? TranslateArrayContains(MongoArrayExpression array, Expression item)
    {
        if (array.Element.StructuralType is { } documentType)
        {
            // A stored collection itself has an index-usable form.
            return array.Operation != MongoArrayOperation.Path
                   && TranslateDocumentEquality(documentType, item) is { } equality
                   && MongoArrayAnyExpression.Any(array, equality) is var containsDocument
                   && MongoAggregationExpressionRenderer.CanRender(containsDocument)
                ? containsDocument
                : null;
        }

        MongoExpression? value;
        var unwrapped = Unwrap(item);
        // A null literal is a plain test for a null element.
        if (IsStoredDateTimeOffset(array.Element) && unwrapped is not ConstantExpression { Value: null })
        {
            return TranslateDateTimeOffsetArrayContains(array, UnwrapNullableRelabel(item)) is { } containsInstant
                   && MongoAggregationExpressionRenderer.CanRender(containsInstant)
                ? containsInstant
                : null;
        }

        if (IsSimpleValue(unwrapped))
        {
            value = HasNonIdentityConvert(item, array.Element.ClrType) ? null : TranslateElementValue(unwrapped, array.Element);
        }
        else
        {
            value = array.Element.IsDefaultSerialized ? TranslateOperand(item) : null;
            if (value is null
                || value.Type.UnwrapNullableType() != array.Element.ClrType.UnwrapNullableType()
                || !AllFieldsDefaultSerialized(value)
                || IsCharAsString(value))
            {
                return null;
            }

            if (array.Element.IsClockTime)
                value = MongoClockTimes.AsClockTime(value) ?? value;
        }

        if (value is null)
            return null;

        var result = MongoArrayAnyExpression.Contains(array, value);
        return MongoAggregationExpressionRenderer.CanRender(result) ? result : null;
    }

    // Whether the current element, a document, equals a captured or constructed value: member by member, as in a stored collection's Contains.
    private static MongoExpression? TranslateDocumentEquality(ITypeBase documentType, Expression value)
    {
        if (documentType is IEntityType)
        {
            var element = Expression.Parameter(documentType.ClrType, "e");
            return new MongoExpressionTranslator(documentType) { ElementParam = element, ReadsMissingAsNull = true }
                .TryTranslateOwnedEntityEquality(element, value, isNotEqual: false, out var equality)
                ? equality
                : null;
        }

        return new MongoExpressionTranslator(documentType).TranslateComplexElementEquality(documentType, value);
    }

    // Queryable.Contains, which TryMatchContainsMethod leaves out.
    private static bool TryMatchSequenceContains(
        MethodCallExpression call, [NotNullWhen(true)] out Expression? collection, [NotNullWhen(true)] out Expression? item)
    {
        (collection, item) = call.Method.Name == nameof(Enumerable.Contains) && IsSequenceOperator(call) && call.Arguments.Count == 2
            ? (call.Arguments[0], call.Arguments[1])
            : (null, null);
        return collection is not null;
    }

    // new[] { 2, 10 }.Contains(n), where n is an element or item of a stored array.
    private MongoExpression? TranslateValuesContainArrayValue(Expression collection, Expression item)
    {
        if (TryTranslateDateTimeOffsetContains(collection, item, out var containsInstant))
            return containsInstant;

        if (TranslateArrayValue(Unwrap(item)) is not { } needle
            || StoredElement(needle) is not { StructuralType: null } element
            || HasNonIdentityConvert(item, element.ClrType)
            || TranslateInValuesRaw(collection, item.Type) is not { } values)
        {
            return null;
        }

        if (values is MongoConstantExpression { Value: IEnumerable constants })
        {
            var serialized = new List<BsonValue>();
            foreach (var constant in constants)
            {
                if (SerializeElement(element, constant) is not { } value)
                    return null;

                serialized.Add(value);
            }

            values = new MongoConstantExpression(serialized, forSerialization: null);
        }
        else if (!element.IsDefaultSerialized)
        {
            return null;
        }

        return new MongoComputedInExpression(needle, values, negated: false);
    }

    private MongoExpression? TranslateSequenceEqual(MethodCallExpression call)
        => call.Method.Name == nameof(Enumerable.SequenceEqual) && IsSequenceOperator(call) && call.Arguments.Count == 2
            ? TranslateArrayEquality(UnwrapSequence(call.Arguments[0]), UnwrapSequence(call.Arguments[1]), MongoBinaryOperator.Equal)
            : null;

    /// <summary>
    /// <c>array == list</c> and <c>!=</c>, where either side is computed (<c>x.Nums.Skip(1) == ints</c>, <c>x.Nums == new[] { a, b }</c>): the same
    /// elements in the same order. Returns <see langword="true"/> when it owns the comparison, with a <see langword="null"/>
    /// <paramref name="result"/> to decline it.
    /// </summary>
    private bool TryTranslateArrayComparison(Expression left, Expression right, ExpressionType nodeType, out MongoBinaryExpression? result)
    {
        result = null;
        left = UnwrapSequence(left);
        right = UnwrapSequence(right);
        if (nodeType is not (ExpressionType.Equal or ExpressionType.NotEqual) || !(IsComputedArray(left) || IsComputedArray(right)))
            return false;

        result = TranslateArrayEquality(left, right, MapComparisonOperator(nodeType)!.Value);
        return true;
    }

    private MongoBinaryExpression? TranslateArrayEquality(Expression left, Expression right, MongoBinaryOperator op)
    {
        // The stored array goes first: a list is serialized as its elements are, and only that order has an index-usable form.
        if (IsList(left) && (!IsList(right) || IsSimpleValue(left)))
            (left, right) = (right, left);

        if (!TryTranslateArray(left, out var array))
        {
            (left, right) = (right, left);
            if (!TryTranslateArray(left, out array))
                return null;
        }

        // Compared as the stored form of the elements, which for a document would include the order of its fields.
        if (!array.IsOrdered || !array.Element.IsDefaultSerialized)
            return null;

        if (IsStoredDateTimeOffset(array.Element) && right is not ConstantExpression { Value: null })
        {
            MongoExpression? instants = RuntimeClock.IsClosed(right)
                ? DateTimeOffsetBound(right, DateTimeOffsetBoundKind.SequenceInstants, rawElementType: typeof(long?))
                : TranslateOtherArray(right, array.Element) is { IsOrdered: true } otherDates ? ToInstants(otherDates, isKey: true) : null;
            _comparesStoredInstant = true;
            return instants is not null
                   && new MongoBinaryExpression(op, ToInstants(array, isKey: true), instants) is var instantComparison
                   && MongoAggregationExpressionRenderer.CanRender(instantComparison)
                ? instantComparison
                : null;
        }

        // A captured list may be null, which no array equals.
        MongoExpression? other = right is ConstantExpression { Value: null } ? new MongoConstantExpression(null, forSerialization: null)
            : NativeQueryParameter.TryGetQueryParameterName(right, out var name)
            ? right.Type.TryGetEnumerableElementType() == array.Element.ClrType
                ? new MongoParameterExpression(
                    name, forSerialization: null, valueType: right.Type, explicitSerializer: BsonSerializerFactory.CreateTypeSerializer(right.Type))
                : null
            : TranslateOtherArray(right, array.Element) is { IsOrdered: true } otherArray ? otherArray : null;
        return other is not null
               && new MongoBinaryExpression(op, array, other) is var comparison
               && MongoAggregationExpressionRenderer.CanRender(comparison)
            ? comparison
            : null;
    }

    private static MongoArrayExpression ToInstants(MongoArrayExpression dates, bool isKey)
        => dates.Map(new MongoInstantExpression(new MongoCurrentElementExpression(dates.Element), isKey), ForComputed(typeof(long?)));

    private static bool IsComputedArray(Expression node)
        => node is MethodCallExpression call
            ? IsSequenceOperator(call) && IsArrayOperator(call.Method.Name)
            : node is NewArrayExpression { NodeType: ExpressionType.NewArrayInit } or ListInitExpression && !IsSimpleValue(node);

    private static bool IsArrayOperator(string methodName)
        => methodName is nameof(Enumerable.Where) or nameof(Enumerable.Select) or nameof(Enumerable.Skip) or nameof(Enumerable.Take)
            or nameof(Enumerable.Distinct) or nameof(Enumerable.OrderBy) or nameof(Enumerable.OrderByDescending) or nameof(Enumerable.ThenBy)
            or nameof(Enumerable.ThenByDescending) or nameof(Enumerable.Order) or nameof(Enumerable.OrderDescending) or nameof(Enumerable.Concat)
            or nameof(Enumerable.Union) or nameof(Enumerable.Intersect) or nameof(Enumerable.Except) or nameof(Enumerable.Append)
            or nameof(Enumerable.Prepend) or nameof(Enumerable.Reverse) or nameof(Enumerable.TakeLast) or nameof(Enumerable.SkipLast)
            or nameof(Enumerable.TakeWhile) or nameof(Enumerable.SkipWhile) or nameof(Enumerable.DefaultIfEmpty);

    /// <summary>
    /// An array-valued expression: a stored array, possibly inside an item of another one, or a list from the query, under any number of LINQ
    /// operators (<see cref="IsArrayOperator"/>).
    /// </summary>
    /// <param name="node">The expression.</param>
    /// <param name="array">The translated array.</param>
    /// <param name="listElement">
    /// How to serialize the elements of a list that <paramref name="node"/> starts with, if it is combined with a stored array.
    /// </param>
    private bool TryTranslateArray(
        Expression node, [NotNullWhen(true)] out MongoArrayExpression? array, MongoArrayElementInfo? listElement = null)
    {
        node = UnwrapSequence(node);

        if (node is MethodCallExpression call && IsSequenceOperator(call) && IsArrayOperator(call.Method.Name))
        {
            // ints.Union(x.Nums): the list is serialized as the stored array's elements are. Its values are in the result, so they stay instants beside clock times.
            if (listElement is null
                && IsSetOperator(call)
                && StartsWithList(call.Arguments[0])
                && !StartsWithList(call.Arguments[1])
                && TryTranslateArray(call.Arguments[1], out var second))
            {
                listElement = AsStored(second.Element);
            }

            array = TryTranslateArray(call.Arguments[0], out var source, listElement) ? TranslateArrayOperator(call, source) : null;
            return array is not null;
        }

        array = IsList(node) ? TranslateRootList(node, listElement) : TranslateSplit(node) ?? TranslateStoredArray(node);
        return array is not null;
    }

    /// <summary>
    /// <c>text.Split(separator)</c> as <c>$split</c>, which divides at the same places for one separator that isn't empty, also in an array.
    /// <see cref="StringSplitOptions.RemoveEmptyEntries"/> is a filter of the parts. Several separators, a count and
    /// <see cref="StringSplitOptions.TrimEntries"/> decline.
    /// </summary>
    private MongoArrayExpression? TranslateSplit(Expression node)
    {
        if (IsSplit(node)
            && node is MethodCallExpression { Arguments: [var separators, ConstantExpression { Value: StringSplitOptions.RemoveEmptyEntries }] } removing)
        {
            var allParts = removing.Update(removing.Object, [separators, Expression.Constant(StringSplitOptions.None)]);
            return TryTranslateArray(Expression.Call(EnumerableMethods.Where.MakeGenericMethod(typeof(string)), allParts, PartIsNotEmpty), out var parts)
                ? parts
                : null;
        }

        if (!IsSplit(node)
            || node is not MethodCallExpression
            {
                Object: { } receiver,
                Arguments: [_] or [_, ConstantExpression { Value: StringSplitOptions.None }]
            } call
            || TranslateSeparator(call.Arguments[0]) is not { } translatedSeparator
            || TranslateOperand(receiver) is not { } text
            || !AllFieldsDefaultSerialized(text)
            || IsCharAsString(text))
        {
            return null;
        }

        return MongoArrayExpression.ForSplit(text, translatedSeparator, ForComputed(typeof(string)));
    }

    private static readonly Expression<Func<string, bool>> PartIsNotEmpty = part => part != "";

    private static bool IsSplit(Expression node)
        => node is MethodCallExpression { Method.Name: nameof(string.Split) } call && call.Method.DeclaringType == typeof(string);

    // .NET doesn't divide at a separator that is null or empty, where $split fails for an empty one and answers null for null.
    private static MongoExpression? TranslateSeparator(Expression separator)
    {
        separator = Unwrap(separator);
        if (separator is NewArrayExpression { NodeType: ExpressionType.NewArrayInit, Expressions: [var single] })
            separator = Unwrap(single);

        if (separator.Type != typeof(char) && separator.Type != typeof(string) && separator.Type != typeof(char[]) && separator.Type != typeof(string[]))
            return null;

        if (separator is ConstantExpression { Value: var constant })
            return SeparatorText(constant) is { } text ? new MongoConstantExpression(text, forSerialization: null) : null;

        return NativeQueryParameter.TryGetQueryParameterName(separator, out var name)
            ? new MongoParameterExpression(
                $"{name}__mongo_separator", forSerialization: null, valueType: typeof(string),
                runtimeEvaluator: values => SeparatorText(values[name])
                    ?? throw new InvalidOperationException(
                        "'string.Split' can't be translated for a separator that is null or empty, or for an array that doesn't hold exactly one separator."))
            : null;
    }

    // The text of a separator, or of the only one in an array. Null if there is none, or more than one.
    private static string? SeparatorText(object? separator)
        => separator switch
        {
            char[] { Length: 1 } chars => chars[0].ToString(),
            string[] { Length: 1 } texts => SeparatorText(texts[0]),
            char character => character.ToString(),
            string { Length: > 0 } text => text,
            _ => null
        };

    private static bool IsSetOperator(MethodCallExpression call)
        => call.Arguments.Count == 2
           && call.Method.Name is nameof(Enumerable.Concat) or nameof(Enumerable.Union) or nameof(Enumerable.Intersect) or nameof(Enumerable.Except);

    private static bool StartsWithList(Expression node)
    {
        node = UnwrapSequence(node);
        while (node is MethodCallExpression call && IsSequenceOperator(call) && IsArrayOperator(call.Method.Name))
            node = UnwrapSequence(call.Arguments[0]);

        return IsList(node);
    }

    // A captured list, or one written in the query, whose elements are scalars.
    private static bool IsList(Expression node)
    {
        node = UnwrapSequence(node);
        return node.Type != typeof(string)
               && node.Type.TryGetEnumerableElementType() is { } elementType
               && IsListScalar(elementType)
               && (node is ConstantExpression or NewArrayExpression { NodeType: ExpressionType.NewArrayInit } or ListInitExpression
                   || NativeQueryParameter.TryGetQueryParameterName(node, out _));
    }

    private static bool IsListScalar(Type type)
        => IsComputedScalar(type)
           || type.UnwrapNullableType() is var scalar
           && (scalar == typeof(Guid) || scalar == typeof(ObjectId) || scalar == typeof(DateOnly) || scalar == typeof(TimeOnly)
               || scalar == typeof(TimeSpan) || scalar == typeof(DateTimeOffset));

    private MongoArrayExpression? TranslateRootList(Expression node, MongoArrayElementInfo? listElement)
    {
        var elementType = node.Type.TryGetEnumerableElementType()!;
        return TranslateList(
            node,
            listElement is { Serializer: not null } && listElement.ClrType == elementType
                ? listElement
                : new MongoArrayElementInfo(
                    elementType, BsonSerializerFactory.CreateTypeSerializer(elementType), Property: null, StructuralType: null,
                    IsDefaultSerialized: true));
    }

    private MongoArrayExpression? TranslateArrayOperator(MethodCallExpression call, MongoArrayExpression source)
    {
        switch (call.Method.Name)
        {
            // Only anonymous types are equal by their members.
            case nameof(Enumerable.Distinct) when source.Element.Construction is { } construction && !IsAnonymousConstruction(construction):
                return null;

            // The set operators compare stored forms, and a document by its mapped members (MongoAggregationExpressionRenderer.SetOperands.cs).
            case nameof(Enumerable.Distinct) when call.Arguments.Count == 1:
                return source.Distinct();

            case nameof(Enumerable.Reverse) when call.Arguments.Count == 1:
                return source.Reverse();

            case nameof(Enumerable.Append) or nameof(Enumerable.Prepend) when source.Element.Serializer is not null:
                if (TranslateListItem(call.Arguments[1], AsStored(source.Element)) is not { } added)
                    return null;

                var addedArray = MongoArrayExpression.ForItems(
                    [added], MongoDatePartExpression.IsClockTime(added) ? ForComputed(source.Element.ClrType, added) : AsStored(source.Element));
                return call.Method.Name == nameof(Enumerable.Append)
                    ? Join(MongoArrayOperation.Concat, source, addedArray)
                    : Join(MongoArrayOperation.Concat, addedArray, source);

            case nameof(Enumerable.Concat) when call.Arguments.Count == 2:
                return TranslateOtherArray(call.Arguments[1], AsStored(source.Element)) is { } appended
                    ? Join(MongoArrayOperation.Concat, source, appended)
                    : null;

            case nameof(Enumerable.Union) when call.Arguments.Count == 2:
                return TranslateOtherArray(call.Arguments[1], AsStored(source.Element)) is { } united ? Join(MongoArrayOperation.Union, source, united) : null;

            case nameof(Enumerable.Intersect) or nameof(Enumerable.Except)
                when call.Arguments.Count == 2:
                return TranslateOtherArray(call.Arguments[1], source.Element) is { } second
                    ? source.Combine(
                        call.Method.Name == nameof(Enumerable.Intersect) ? MongoArrayOperation.Intersect : MongoArrayOperation.Except, second)
                    : null;

            case nameof(Enumerable.OrderBy) or nameof(Enumerable.OrderByDescending) or nameof(Enumerable.Order) or nameof(Enumerable.OrderDescending):
                return TranslateSortKey(call, source.Element) is { } key ? source.Sort(key) : null;

            // Elements that are equal by a key are still equal by it, so sorting by it again changes nothing; $sortArray rejects the repeated name.
            case nameof(Enumerable.ThenBy) or nameof(Enumerable.ThenByDescending) when source.Operation == MongoArrayOperation.Sort:
                return TranslateSortKey(call, source.Element) is { } nextKey
                    ? source.SortKeys!.Any(k => k.Path == nextKey.Path) ? source : source.ThenSort(nextKey)
                    : null;

            case nameof(Enumerable.Where) when TryGetElementLambda(call.Arguments[1], out var predicate):
                return TranslateFilter(source, predicate);

            // Which elements come first is only known for an array with an order.
            case nameof(Enumerable.TakeWhile) or nameof(Enumerable.SkipWhile)
                when source.IsOrdered && TryGetElementLambda(call.Arguments[1], out var whilePredicate):
                return TranslateElementPredicate(source.Element, whilePredicate) is { } holds
                    ? call.Method.Name == nameof(Enumerable.TakeWhile) ? source.TakeWhile(holds) : source.SkipWhile(holds)
                    : null;

            case nameof(Enumerable.DefaultIfEmpty) when source.Element.Serializer is not null:
                return TranslateDefaultItem(call, AsStored(source.Element)) is { } defaultItem
                    ? call.Arguments.Count == 1
                        ? source.DefaultIfEmpty(MongoArrayExpression.ForItems([defaultItem], source.Element))
                        : Describe(source.DefaultIfEmpty(MongoArrayExpression.ForItems([defaultItem], AsStored(source.Element))))
                    : null;

            case nameof(Enumerable.Select) when TryGetElementLambda(call.Arguments[1], out var selector):
                return TranslateMap(source, selector);

            case nameof(Enumerable.Skip) or nameof(Enumerable.Take)
                when source.IsOrdered && call.Arguments[1].Type == typeof(int) && TranslatePosition(call.Arguments[1]) is { } count:
                return call.Method.Name == nameof(Enumerable.Skip) ? source.Skip(count) : source.Take(count);

            case nameof(Enumerable.SkipLast) or nameof(Enumerable.TakeLast)
                when source.IsOrdered && call.Arguments[1].Type == typeof(int) && TranslatePosition(call.Arguments[1]) is { } lastCount:
                var reversed = source.Reverse();
                return (call.Method.Name == nameof(Enumerable.SkipLast) ? reversed.Skip(lastCount) : reversed.Take(lastCount)).Reverse();

            default:
                return null;
        }
    }

    private static MongoArrayExpression Join(MongoArrayOperation operation, MongoArrayExpression first, MongoArrayExpression second)
        => Describe(first.Combine(operation, second));

    // What the elements of two joined arrays are: g.Select(x => x.At.DateTime).Concat(g.Select(x => x.When)). A value stays an instant among clock times.
    private static MongoArrayExpression Describe(MongoArrayExpression joined)
    {
        if (joined.Element.ClrType.UnwrapNullableType() != typeof(DateTime)
            || joined is not { Source.Element: var first, Second.Element: var second }
            || first.ComputedTime == MongoComputedTime.ClockTime && second.ComputedTime == MongoComputedTime.ClockTime)
            return joined;

        if (joined.AnyNode(MongoClockTimes.MayHoldOtherDate))
            return joined.WithElement(AsStored(joined.Element) with { ComputedTime = MongoComputedTime.Unknown });

        return first.IsClockTime || second.IsClockTime
            ? joined.WithElement(
                joined.Element with
                {
                    Property = null,
                    Serializer = ClockTimeSerializer.For(joined.Element.ClrType, DateTimeKind.Utc),
                    ComputedTime = MongoComputedTime.ClockTimeOrStoredDate
                })
            : joined;
    }

    // Writes a value as an instant, as beside a stored date.
    private static MongoArrayElementInfo AsStored(MongoArrayElementInfo element)
        => element.IsClockTime ? element with { Serializer = ForComputed(element.ClrType).Serializer, ComputedTime = MongoComputedTime.None } : element;

    // The elements of a list that an earlier stage made, where its values can't be seen any more: Select(g => new { L = new[] { g.Max(x => x.When), time } }).
    private static MongoArrayElementInfo AsLaterElement(MongoArrayExpression list)
        => !list.Element.IsClockTime && list.AnyNode(MongoClockTimes.MayHoldOtherDate) ? AsUnknownDate(list.Element) : list.Element;

    private static MongoArrayElementInfo AsUnknownDate(MongoArrayElementInfo element)
        => element.ClrType.UnwrapNullableType() == typeof(DateTime) ? element with { ComputedTime = MongoComputedTime.Unknown } : element;

    private static MongoArrayElementInfo ForClockTimes(Type type)
        => ForComputed(type) with { Serializer = ClockTimeSerializer.For(type, DateTimeKind.Unspecified), ComputedTime = MongoComputedTime.ClockTime };

    // The item of DefaultIfEmpty(item), or of DefaultIfEmpty(): the default value of the elements' type.
    private MongoExpression? TranslateDefaultItem(MethodCallExpression call, MongoArrayElementInfo element)
    {
        if (call.Arguments.Count == 2)
            return TranslateListItem(call.Arguments[1], element);

        if (!element.ClrType.IsValueType || element.ClrType.IsNullableValueType())
            return new MongoConstantExpression(null, forSerialization: null);

        return SerializeElement(element, Activator.CreateInstance(element.ClrType)) is { } serialized
            ? new MongoConstantExpression(serialized, forSerialization: null)
            : null;
    }

    private static bool IsAnonymousConstruction(MongoDocumentConstructionExpression construction)
        => construction.OriginalExpression is NewExpression { Members: not null }
           && construction.Members.All(m => m.Value is not MongoDocumentConstructionExpression nested || IsAnonymousConstruction(nested));

    // An array selected from each document: Select(a => a.Codes).
    private static bool IsArray(MongoArrayElementInfo element)
        => element is { Serializer: null, IsStoredDocument: false };

    // $sortArray takes the path of a stored member, not an expression.
    private MongoArraySortKey? TranslateSortKey(MethodCallExpression call, MongoArrayElementInfo element)
    {
        var descending = call.Method.Name.EndsWith("Descending", StringComparison.Ordinal);
        if (call.Arguments.Count == 1)
            return IsServerOrdered(element, allowString: true) ? new MongoArraySortKey(Path: null, descending) : null;

        if (call.Arguments.Count != 2
            || !TryGetElementLambda(call.Arguments[1], out var keySelector)
            || CreateElementTranslator(element, keySelector) is not { } translator)
        {
            return null;
        }

        return translator.TranslateOperand(keySelector.Body) switch
        {
            MongoCurrentElementExpression when IsServerOrdered(element, allowString: true) => new MongoArraySortKey(Path: null, descending),
            MongoFieldExpression field when element.IsStoredDocument
                                            && IsServerOrdered(ForProperty(field.Property, field.Property.ClrType), allowString: true)
                => new MongoArraySortKey(field.ElementName, descending),
            _ => null
        };
    }

    // The other operand of a set operator or comparison, whose elements must be stored as `element` is: a list from the query, or another array.
    private MongoArrayExpression? TranslateOtherArray(Expression node, MongoArrayElementInfo element)
        => TranslateList(node, element)
           ?? (TryTranslateArray(node, out var array, element) && AreStoredAlike(element, array.Element) ? array
               // A list with something that can't be sent as clock times.
               : element.IsClockTime ? TranslateOtherArray(node, AsStored(element)) : null);

    private static bool AreStoredAlike(MongoArrayElementInfo first, MongoArrayElementInfo second)
    {
        if (first.StructuralType is { } firstType)
            return second.StructuralType is { } secondType && AreStoredAlike(firstType, secondType);

        if (IsArray(first) || first.ClrType != second.ClrType)
            return false;

        return (first.Property, second.Property) switch
        {
            ({ } firstProperty, { } secondProperty) => AreStoredAlike(firstProperty, secondProperty),
            _ => first.IsDefaultSerialized && second.IsDefaultSerialized && !IsKindSensitive(first) && !IsKindSensitive(second)
        };

        static bool IsKindSensitive(MongoArrayElementInfo element)
            => element.Property is { } property && NativeDateTimeKindReadBack.IsKindSensitive(property);
    }

    // The combined values are read back as the first array's are, which for a date includes its property's DateTimeKind.
    private static bool AreStoredAlike(IProperty first, IProperty second)
        => first.GetDateTimeKind() == second.GetDateTimeKind() && StoredSerialization.StoredAlike(first, second);

    // Two owned collections of one CLR type have an entity type each, which may be mapped differently.
    private static bool AreStoredAlike(ITypeBase first, ITypeBase second)
    {
        if (ReferenceEquals(first, second))
            return true;

        return first is IEntityType firstEntity && second is IEntityType secondEntity
               && first.ClrType == second.ClrType
               && !firstEntity.GetDerivedTypes().Any() && !secondEntity.GetDerivedTypes().Any()
               && !first.GetComplexProperties().Any() && !second.GetComplexProperties().Any()
               && HaveSame(
                   first.GetProperties().Where(IsStored), second.GetProperties().Where(IsStored),
                   (p1, p2) => p1.ClrType == p2.ClrType && p1.GetElementName() == p2.GetElementName()
                               && p1.IsCompositeKeyPart() == p2.IsCompositeKeyPart() && AreStoredAlike(p1, p2))
               && HaveSame(
                   firstEntity.GetNavigations().Where(n => n.IsEmbedded()), secondEntity.GetNavigations().Where(n => n.IsEmbedded()),
                   (n1, n2) => n1.IsCollection == n2.IsCollection
                               && n1.TargetEntityType.GetContainingElementName() == n2.TargetEntityType.GetContainingElementName()
                               && AreStoredAlike(n1.TargetEntityType, n2.TargetEntityType));

        static bool HaveSame<T>(IEnumerable<T> firstMembers, IEnumerable<T> secondMembers, Func<T, T, bool> alike)
            where T : IReadOnlyPropertyBase
        {
            var others = secondMembers.ToDictionary(m => m.Name);
            var count = 0;
            foreach (var member in firstMembers)
            {
                if (!others.TryGetValue(member.Name, out var other) || !alike(member, other))
                    return false;

                count++;
            }

            return count == others.Count;
        }
    }

    // A captured list, or one written in the query, whose elements are serialized as `element` is.
    private MongoArrayExpression? TranslateList(Expression node, MongoArrayElementInfo element)
    {
        node = UnwrapSequence(node);
        if (element.Serializer is null || node.Type.TryGetEnumerableElementType() != element.ClrType)
            return null;

        if (NativeQueryParameter.TryGetQueryParameterName(node, out var name))
        {
            return MongoArrayExpression.ForParameter(
                new MongoParameterExpression(name, forSerialization: null, valueType: node.Type, explicitSerializer: element.Serializer), element);
        }

        var written = node switch
        {
            NewArrayExpression { NodeType: ExpressionType.NewArrayInit } newArray => newArray.Expressions,
            ListInitExpression { NewExpression.Arguments.Count: 0 } newList
                when newList.Type == typeof(List<>).MakeGenericType(element.ClrType) && newList.Initializers.All(i => i.Arguments.Count == 1)
                => newList.Initializers.Select(i => i.Arguments[0]),
            _ => null
        };

        var items = new List<MongoExpression>();
        if (written is not null)
        {
            foreach (var expression in written)
            {
                if (TranslateListItem(expression, element) is not { } item)
                    return null;

                items.Add(item);
            }
        }
        else
        {
            if (!TryEvaluateClosedValue(node, out var closed) || closed is not IEnumerable values)
                return null;

            foreach (var value in values)
            {
                if (SerializeElement(element, value) is not { } serialized)
                    return null;

                items.Add(new MongoConstantExpression(serialized, forSerialization: null));
            }
        }

        return MongoArrayExpression.ForItems(items, element);
    }

    private MongoExpression? TranslateListItem(Expression item, MongoArrayElementInfo element)
    {
        var unwrapped = Unwrap(item);
        if (IsSimpleValue(unwrapped))
            return HasNonIdentityConvert(item, element.ClrType) ? null : TranslateElementValue(unwrapped, element);

        return element.IsDefaultSerialized
               && TranslateOperand(item) is { } computed
               && computed.Type.UnwrapNullableType() == element.ClrType.UnwrapNullableType()
               && AllFieldsDefaultSerialized(computed)
               && !IsCharAsString(computed)
               && !NativeDateTimeKindReadBack.ReferencesKindSensitiveProperty(computed)
            ? element.IsClockTime ? MongoClockTimes.AsClockTime(computed) : computed
            : null;
    }

    private static readonly CharSerializer CharAsString = new(BsonType.String);

    // The first or last character of a string is a one-character string on the server, but a char in an array is stored as a number.
    internal static bool IsCharAsString(MongoExpression value)
        => value switch
        {
            MongoStringFirstOrLastExpression or MongoElementRefExpression { CharForm: not MongoCharForm.Default } => true,
            MongoConvertExpression convert => IsCharAsString(convert.Operand),
            MongoConditionalExpression conditional => IsCharAsString(conditional.IfTrue) || IsCharAsString(conditional.IfFalse),
            MongoCoalesceExpression coalesce => IsCharAsString(coalesce.Left) || IsCharAsString(coalesce.Right),
            _ => false
        };

    private MongoArrayExpression? TranslateStoredArray(Expression node)
    {
        // The elements of a group (NativeGroupByBinder).
        if (node is MongoGroupValueExpression groupValue)
            return groupValue.Value as MongoArrayExpression;

        // A list that a grouped Select made: Select(g => new { L = g.Select(e => e.Year).ToList() }).Where(x => x.L.Count > 1)
        if (ProjectedAliasScope is { IsSetOperation: false } groups && groups.TryGetProjection(node, out var projection))
        {
            return projection.Expression switch
            {
                MongoArrayExpression { IsOrdered: true, Element: { Construction: null } } list => MongoArrayExpression.ForPath(projection.Alias, false, AsLaterElement(list)),
                MongoElementRefExpression { ValueProperty: null } reference
                    when reference.Type.TryGetEnumerableElementType() is { } listElement && NativeGroupByBinder.IsPushableScalarElementType(listElement)
                    => MongoArrayExpression.ForPath(projection.Alias, false, AsUnknownDate(ForComputed(listElement))),
                _ => null
            };
        }

        if (TryResolvePrimitiveCollectionPath(node, out var scalarPath, out var scalarIsOuter)
            && TryResolveMember(Unwrap(node), out var property, out _, out _))
        {
            return ForPrimitiveCollection(property) is { } element ? MongoArrayExpression.ForPath(scalarPath, scalarIsOuter, element) : null;
        }

        if (TryBeginOwnedHopWalk(node, minimumHops: 1, out var names, out var scopeType, out var isOuter, out var scopePath)
            && StructuralPath.TryResolveCollection(scopeType, names, out var collection))
        {
            return MongoArrayExpression.ForPath(JoinPath(scopePath, [collection.ArrayPath]), isOuter, ForDocument(collection.ElementType));
        }

        // x.Addresses[0].Codes
        if (!TryMatchItemMember(node, out var receiver, out var memberNames)
            || !TryTranslateItem(receiver, out var document)
            || document.Value.StructuralType is not { } documentType)
        {
            return null;
        }

        if (StructuralPath.TryResolveCollection(documentType, memberNames, out var nested))
            return ItemMember(nested.ArrayPath, ForDocument(nested.ElementType));

        return StructuralPath.TryResolve(documentType, memberNames, memberNames.Count - 1, out var resolved)
               && resolved.Leaf is IProperty nestedProperty
               && IsStoredAsScalarArray(nestedProperty)
               && ForPrimitiveCollection(nestedProperty) is { } nestedElement
            ? ItemMember(string.Join(".", resolved.Segments), nestedElement)
            : null;

        MongoArrayExpression ItemMember(string path, MongoArrayElementInfo element)
            => MongoArrayExpression.ForItemMember(
                new MongoArrayItemExpression(document.Array, document.Index, element, JoinPath(document.MemberPath ?? "", path)), element);
    }

    private MongoArrayExpression? TranslateFilter(MongoArrayExpression source, LambdaExpression predicate)
        => TranslateElementPredicate(source.Element, predicate) is { } translated ? source.Filter(translated) : null;

    private MongoExpression? TranslateElementPredicate(MongoArrayElementInfo element, LambdaExpression predicate)
        => CreateElementTranslator(element, predicate) is { } translator
           && translator.TryTranslate(predicate.Body, out var translated)
           && !(element.IsRebuilt && ReadsFieldPresence(translated))
            ? translated
            : null;

    private static bool ReadsFieldPresence(MongoExpression expression)
        => expression is MongoFieldPresenceExpression || expression.Children.Any(ReadsFieldPresence);

    private MongoArrayExpression? TranslateMap(MongoArrayExpression source, LambdaExpression selector)
        => TranslateMapCore(source, selector) is { } map && !(source.Element.IsRebuilt && ReadsFieldPresence(map.Argument!)) ? map : null;

    private MongoArrayExpression? TranslateMapCore(MongoArrayExpression source, LambdaExpression selector)
    {
        if (CreateElementTranslator(source.Element, selector) is not { } translator)
            return null;

        // Select(a => a.Codes): an array of arrays, which can be counted and compared whole. EF wraps an owned collection.
        var body = selector.Body is MaterializeCollectionNavigationExpression navigation ? navigation.Subquery : selector.Body;
        if (source.Element.IsStoredDocument && translator.TryTranslateArray(body, out var inner))
        {
            return source.Map(
                inner, new MongoArrayElementInfo(selector.Body.Type, Serializer: null, Property: null, StructuralType: null, IsDefaultSerialized: false));
        }

        // The elements of a group can be made into objects, which are read back as such (TryTranslateGroupList).
        if (ProjectedAliasScope is not null
            && source.Element.IsStoredDocument
            && selector.Body.TryGetProjectionMembers(out var members, allowPositionalConstructorArguments: true))
        {
            var values = new List<(string, MongoExpression)>();
            foreach (var (name, member) in members)
            {
                if (TranslateMapValue(translator, member) is not { } value
                    || MongoAggregationExpressionRenderer.ReadsNullAsDefault(member.Type, value.Argument))
                    return null;

                values.Add((name, value.Argument));
            }

            var construction = new MongoDocumentConstructionExpression(selector.Body, values);
            return source.Map(construction, ForConstruction(construction));
        }

        if (TranslateMapValue(translator, selector.Body) is not { } mapped)
            return null;

        // $map writes null where the object isn't there, whatever the type of the value.
        return source.Element.MayBeNull || translator.ReadsThroughOptionalObject(selector.Body)
            ? source.Map(mapped.Argument, mapped.Element with { MayBeNull = true })
            : source.Map(mapped.Argument, mapped.Element);
    }

    private bool ReadsThroughOptionalObject(Expression body)
    {
        if (StructuralPath.IsComplexElementScope(_scopeType) || _joinedScopes?.Any(scope => scope.MayBeMissing) == true)
            return true;

        var finder = new OptionalObjectFinder(this);
        finder.Visit(body);
        return finder.Found;
    }

    private sealed class OptionalObjectFinder(MongoExpressionTranslator translator) : System.Linq.Expressions.ExpressionVisitor
    {
        public bool Found { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            Found = Found || node is not null && node.TryGetMemberOrEFProperty(out _, out _) && translator.CrossesOptionalHop(node, includeOwned: true);
            return Found ? node : base.Visit(node);
        }
    }

    private static (MongoExpression Argument, MongoArrayElementInfo Element)? TranslateMapValue(MongoExpressionTranslator translator, Expression body)
    {
        switch (translator.TranslateOperand(body, allowNumericWidening: true))
        {
            case null:
                return null;

            // A stored member, whatever its serializer. $map writes a missing one as null.
            case MongoFieldExpression field when field.Property.ClrType.UnwrapNullableType() == body.Type.UnwrapNullableType():
                return IsStoredAsScalarArray(field.Property)
                    ? null
                    : (new MongoFieldExpression(field.Property, field.ElementName), ForProperty(field.Property, body.Type));

            // Select(t => t.FirstOrDefault()): an array of one-character strings.
            case MongoStringFirstOrLastExpression character
                when AllFieldsDefaultSerialized(character) && MongoAggregationExpressionRenderer.CanRender(character)
                                                           && body.Type == typeof(char):
                return (character, new MongoArrayElementInfo(typeof(char), CharAsString, Property: null, StructuralType: null, IsDefaultSerialized: false));

            // Computed, so it is read as its type's default BSON. A date computed from a Local-kind property would need that property.
            case var computed when IsComputedElement(computed, body.Type):
                return (computed, ForComputed(body.Type, computed));

            default:
                return null;
        }
    }

    /// <summary>Whether a value computed for an element is its type's default BSON, which <see cref="ForComputed(Type, MongoExpression)"/> reads.</summary>
    internal static bool IsComputedElement(MongoExpression computed, Type type)
        => AllFieldsDefaultSerialized(computed)
           && !IsCharAsString(computed)
           && !NativeDateTimeKindReadBack.ReferencesKindSensitiveProperty(computed)
           && MongoAggregationExpressionRenderer.CanRender(computed)
           && IsComputedScalar(type);

    private static bool IsComputedScalar(Type type)
    {
        type = type.UnwrapNullableType();
        return IsNumericType(type) || type.IsEnum || type == typeof(bool) || type == typeof(char) || type == typeof(string)
               || type == typeof(DateTime);
    }

    // As TryCreateElementPredicateTranslator, for either kind of element. A member the element lacks reads as null, as in LINQ.
    private MongoExpressionTranslator? CreateElementTranslator(MongoArrayElementInfo element, LambdaExpression lambda)
    {
        // Without a SelfParam a lambda inside this one can't read the row: it would be read from the root of the document, which is the group.
        if (element.RowScopes is { } rowScopes)
            return new MongoExpressionTranslator(rowScopes) { ReadsMissingAsNull = true, SelfParam = null };

        IReadOnlyList<JoinedScope>? outerScopes = null;
        if (ReferencesEnclosingScope(lambda.Body, lambda.Parameters[0], out var freeParams)
            && (!TryGetEnclosingScopes(freeParams, out outerScopes) || DistinctAliasScope is not null || ProjectedAliasScope is not null))
        {
            return null;
        }

        var scopeType = element.StructuralType ?? _scopeType;
        var elementParam = element.StructuralType is null ? lambda.Parameters[0] : null;
        var elementValue = element.StructuralType is null ? new MongoCurrentElementExpression(element) : null;
        var ownedElementParam = element.StructuralType is IEntityType ? lambda.Parameters[0] : null;
        return outerScopes is null
            ? new MongoExpressionTranslator(scopeType)
            {
                ReadsMissingAsNull = true, ElementParam = ownedElementParam, ElementValueParam = elementParam, ElementValue = elementValue
            }
            : new MongoExpressionTranslator(scopeType, outerScopes)
            {
                ReadsMissingAsNull = true, ElementParam = ownedElementParam, ElementValueParam = elementParam, ElementValue = elementValue
            };
    }

    // An index or a count: any integer the server can compute in this scope.
    private MongoExpression? TranslatePosition(Expression position)
        => TranslateOperand(position) is { } translated
           && AllFieldsDefaultSerialized(translated)
           && MongoAggregationExpressionRenderer.CanRender(translated)
            ? translated
            : null;

    /// <summary>
    /// <c>item OP value</c> (either side), where the item is an element of an array: the value is serialized as the array's elements are.
    /// Returns <see langword="true"/> when it owns the comparison, so a value it can't serialize declines rather than being compared raw.
    /// </summary>
    private bool TryTranslateArrayItemComparison(Expression left, Expression right, ExpressionType nodeType, out MongoBinaryExpression? result)
    {
        result = null;
        var mirrored = IsSimpleValue(Unwrap(left));
        var (itemSide, valueSide) = mirrored ? (right, Unwrap(left)) : (left, Unwrap(right));
        if (!IsSimpleValue(valueSide)
            || (TranslateArrayValue(Unwrap(itemSide)) ?? TranslateReferencedElementReduction(Unwrap(itemSide))) is not { } item
            || StoredElement(item) is not { } element
            || HasNumericConvert(itemSide, element.ClrType, out var wideningTarget, out _))
        {
            return false;
        }

        if (MapComparisonOperator(mirrored ? Mirror(nodeType) : nodeType) is not { } op
            || (IsRelational(nodeType) && !IsServerOrdered(element, allowString: false)))
        {
            return true;
        }

        // `(int)x.Shorts[0] < 70000` compares numbers; the value needn't fit the element's type.
        var value = wideningTarget is null ? TranslateElementValue(valueSide, element)
            : element.IsDefaultSerialized ? TranslateValue(valueSide, forSerialization: null)
            : null;
        if (value is not null)
            result = new MongoBinaryExpression(op, item, value);

        return true;
    }

    // What a value returned from an array is stored as; null for a count, sum or average, which the server computes.
    private static MongoArrayElementInfo? StoredElement(MongoExpression value)
        => value switch
        {
            MongoCurrentElementExpression current => current.Element,
            MongoArrayItemExpression item => item.Value,
            MongoArrayAggregateExpression { ReturnsElement: true } aggregate => aggregate.Array.Element,
            MongoArrayReduceExpression reduce => reduce.Element,
            _ => null
        };

    // Whether an operand of a general comparison was read from an array and the server would compare it differently from C#: an order the
    // stored form doesn't have, or a float reduction, which the server computes in double precision.
    private static bool IsMiscomparedArrayValue(MongoExpression operand, ExpressionType nodeType)
        => (IsRelational(nodeType) && StoredElement(operand) is { } element && !IsServerOrdered(element, allowString: false))
           || (operand is MongoArrayAggregateExpression { OperatorName: "$sum" or "$avg" } && operand.Type.UnwrapNullableType() == typeof(float));

    private static bool IsArrayValue(MongoExpression operand)
        => operand is MongoArrayItemExpression or MongoCurrentElementExpression or MongoArrayAggregateExpression
            or MongoArrayReduceExpression { Element: not null };

    // A constant or parameter in the stored form of an array's element.
    private MongoExpression? TranslateElementValue(Expression value, MongoArrayElementInfo element)
    {
        if (element.Serializer is null)
            return null;

        if (NativeQueryParameter.TryGetQueryParameterName(value, out var name))
        {
            return new MongoParameterExpression(
                name, forSerialization: null, valueType: value.Type, explicitSerializer: element.Serializer)
            {
                IsClockTime = element.IsClockTime
            };
        }

        // A clock is an instant, as a stored DateTime is.
        if (RuntimeClock.ContainsClock(value))
        {
            return element.IsDefaultSerialized && TranslateClock(value) is { } clock ? element.IsClockTime ? MongoClockTimes.AsClockTime(clock) : clock : null;
        }

        if (!TryEvaluateClosedValue(value, out var constant))
            return null;

        return constant is null ? new MongoConstantExpression(null, forSerialization: null)
            : SerializeElement(element, constant) is { } serialized ? new MongoConstantExpression(serialized, forSerialization: null)
            : null;
    }

    /// <summary>A constant or parameter in the form that a computed value of <paramref name="type"/> has on the server.</summary>
    internal static MongoExpression? TranslateComputedItem(Expression item, Type type)
        => HasNonIdentityConvert(item, type) || TranslateValue(Unwrap(item), forSerialization: null) is not { } value ? null
            : value is MongoConstantExpression { Value: null } ? value
            : TranslateElementValue(value, ForComputed(type));

    private static BsonValue? SerializeElement(MongoArrayElementInfo element, object? value)
    {
        try
        {
            return BsonValueSerializer.SerializeNullAware(
                element.Serializer!, BsonValueSerializer.Coerce(element.Serializer!.ValueType, value));
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException
                                       or InvalidOperationException or BsonSerializationException)
        {
            return null;
        }
    }

    internal static MongoArrayElementInfo ForComputed(Type type)
        => new(type, BsonSerializerFactory.CreateTypeSerializer(type), Property: null, StructuralType: null, IsDefaultSerialized: true);

    internal static MongoArrayElementInfo ForComputed(Type type, MongoExpression value)
    {
        if (type.UnwrapNullableType() != typeof(DateTime))
            return ForComputed(type);

        if (!MongoDatePartExpression.IsClockTime(value))
        {
            return ReferenceEquals(MongoClockTimes.AsClockTime(value), value) ? ForComputed(type) : ForComputed(type) with { ComputedTime = MongoComputedTime.Unknown };
        }

        return MongoDatePartExpression.ComputedTimeOf(value) == MongoComputedTime.ClockTimeOrStoredDate
            ? ForComputed(type) with
            {
                Serializer = ClockTimeSerializer.For(type, DateTimeKind.Utc), ComputedTime = MongoComputedTime.ClockTimeOrStoredDate
            }
            : ForClockTimes(type);
    }

    internal static MongoArrayElementInfo ForConstruction(MongoDocumentConstructionExpression construction)
        => new(construction.Type, Serializer: null, Property: null, StructuralType: null, IsDefaultSerialized: false, construction);

    internal static MongoArrayElementInfo ForDocument(ITypeBase type)
        => new(type.ClrType, Serializer: null, Property: null, type, IsDefaultSerialized: false);

    internal static MongoArrayElementInfo ForRow(Type type, IReadOnlyList<JoinedScope> scopes)
        => new(type, Serializer: null, Property: null, StructuralType: null, IsDefaultSerialized: false, RowScopes: scopes);

    internal static MongoArrayElementInfo ForProperty(IProperty property, Type readAs)
        => new(
            readAs, BsonSerializerFactory.GetPropertySerializationInfo(property).Serializer, property, StructuralType: null,
            StoredSerialization.HasDefaultKeySerialization(property));

    // The caller has established that the collection itself has no converter and is stored as an array.
    private static MongoArrayElementInfo? ForPrimitiveCollection(IProperty property)
        => property.ClrType.TryGetEnumerableElementType() is { } elementType
           && BsonSerializerFactory.GetPropertySerializationInfo(property).Serializer is IBsonArraySerializer arraySerializer
           && arraySerializer.TryGetItemSerializationInfo(out var item)
           && item.Serializer.ValueType == elementType
            ? new MongoArrayElementInfo(elementType, item.Serializer, Property: null, StructuralType: null, IsDefaultSerialized: true)
            : null;

    /// <summary>
    /// Whether the server orders the stored elements as .NET orders their values. Not for a <see cref="TimeSpan"/> (stored as text), a
    /// <see cref="Guid"/> (compared byte by byte) or a <see cref="DateTimeOffset"/> (stored as a document).
    /// </summary>
    private static bool IsServerOrdered(MongoArrayElementInfo element, bool allowString)
    {
        if (!element.IsDefaultSerialized)
            return false;

        var type = element.ClrType.UnwrapNullableType();
        return IsNumericType(type) || type.IsEnum || type == typeof(char) || type == typeof(bool) || type == typeof(DateTime)
               || type == typeof(DateOnly) || type == typeof(TimeOnly) || (allowString && type == typeof(string));
    }

    // The arguments[0]-is-the-source operators, in the Enumerable, Queryable and (EF8, whose trees keep C# 14's span overloads)
    // MemoryExtensions spellings.
    private static bool IsSequenceOperator(MethodCallExpression call)
        => call.Method.IsStatic
           && call.Arguments.Count > 0
           && (call.Method.DeclaringType == typeof(Enumerable) || call.Method.DeclaringType == typeof(Queryable)
               || call.Method.DeclaringType == typeof(MemoryExtensions));

    private static bool TryGetElementLambda(Expression argument, [NotNullWhen(true)] out LambdaExpression? lambda)
    {
        lambda = (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : argument) as LambdaExpression;
        if (lambda is not { Parameters.Count: 1 })
            lambda = null;

        return lambda is not null;
    }

    // Peels the calls and conversions that don't change which elements a sequence has.
    private static Expression UnwrapSequence(Expression source)
    {
        while (true)
        {
            switch (source)
            {
                case MethodCallExpression { Arguments: [var inner] } call
                    when call.Method.IsStatic
                         && ((call.Method.DeclaringType == typeof(Queryable) && call.Method.Name == nameof(Queryable.AsQueryable))
                             || (call.Method.DeclaringType == typeof(Enumerable)
                                 && call.Method.Name is nameof(Enumerable.AsEnumerable) or nameof(Enumerable.ToList) or nameof(Enumerable.ToArray))
                             || (call.Method.Name == "op_Implicit" && inner.Type.IsArray)):
                    source = inner;
                    continue;

                case UnaryExpression { NodeType: ExpressionType.Convert } convert
                    when !convert.Operand.Type.IsValueType && convert.Type.IsAssignableFrom(convert.Operand.Type):
                    source = convert.Operand;
                    continue;

                default:
                    return source;
            }
        }
    }
}
