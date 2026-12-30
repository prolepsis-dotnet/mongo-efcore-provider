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
using MongoDB.Bson.Serialization;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Expressions;

/// <summary>What one element of a <see cref="MongoArrayExpression"/> is.</summary>
/// <param name="ClrType">The CLR type of an element.</param>
/// <param name="Serializer">
/// The serializer that stored a scalar element; <see langword="null"/> for a document, and for an array selected from each document.
/// </param>
/// <param name="Property">The property a scalar element was read from by a <c>Select</c> over documents, if any.</param>
/// <param name="StructuralType">The owned or complex type of a document element; <see langword="null"/> for a scalar.</param>
/// <param name="IsDefaultSerialized">Whether a scalar element is stored as its type's default BSON, so a server operator can read it raw.</param>
/// <param name="Construction">
/// The object an element is made into (<c>g.Select(e =&gt; new { e.Id, e.Year })</c>); the element is a document of its members.
/// </param>
/// <param name="RowScopes">
/// The documents that an element, a grouped row of a join or a <c>SelectMany</c>, holds. A lambda over it reads them by their parameters.
/// </param>
/// <param name="IsRebuilt">
/// Whether a set operator has made the document again from its mapped members, so whether a member was stored can't be asked any more.
/// </param>
/// <param name="MayBeNull">
/// Whether a scalar element can be null although its type can't: a <c>Select</c> read it from an object that may not be there.
/// </param>
/// <param name="ComputedTime">What an element that the server computes is; <paramref name="Serializer"/> writes a value beside a clock time as one.</param>
internal sealed record MongoArrayElementInfo(
    Type ClrType, IBsonSerializer? Serializer, IProperty? Property, ITypeBase? StructuralType, bool IsDefaultSerialized,
    MongoDocumentConstructionExpression? Construction = null, IReadOnlyList<MongoExpressionTranslator.JoinedScope>? RowScopes = null,
    bool IsRebuilt = false, bool MayBeNull = false, MongoComputedTime ComputedTime = MongoComputedTime.None)
{
    /// <summary>Whether an element is a date without a time zone.</summary>
    public bool IsClockTime => ComputedTime is MongoComputedTime.ClockTime or MongoComputedTime.ClockTimeOrStoredDate;

    /// <summary>Whether the members of an element are read from what is stored.</summary>
    public bool IsStoredDocument => StructuralType is not null || RowScopes is not null;

    /// <summary>The element as a set operator compares it. An entity keeps its document: its key says which one it is.</summary>
    public MongoArrayElementInfo AsSetElement()
        => ComparesContents ? this with { IsRebuilt = true } : this;

    /// <summary>Whether it is an embedded object, which is equal to another by its contents.</summary>
    public bool ComparesContents
        => StructuralType is IComplexType || StructuralType is IEntityType entityType && !entityType.IsDocumentRoot();
}

/// <summary>The step a <see cref="MongoArrayExpression"/> performs.</summary>
internal enum MongoArrayOperation
{
    /// <summary>A stored array, read by its document path.</summary>
    Path,

    /// <summary>A stored array inside one element of another array (<c>x.Addresses[0].Codes</c>).</summary>
    ItemMember,

    /// <summary><c>Where</c>: the elements <see cref="MongoArrayExpression.Argument"/> is true for.</summary>
    Filter,

    /// <summary><c>Select</c>: <see cref="MongoArrayExpression.Argument"/> computed for each element.</summary>
    Map,

    /// <summary><c>Skip</c>: all but the first <see cref="MongoArrayExpression.Argument"/> elements.</summary>
    Skip,

    /// <summary><c>Take</c>: the first <see cref="MongoArrayExpression.Argument"/> elements.</summary>
    Take,

    /// <summary><c>TakeWhile</c>: the elements ahead of the first one <see cref="MongoArrayExpression.Argument"/> isn't true for.</summary>
    TakeWhile,

    /// <summary><c>SkipWhile</c>: the elements from the first one <see cref="MongoArrayExpression.Argument"/> isn't true for.</summary>
    SkipWhile,

    /// <summary><c>DefaultIfEmpty</c>: the source, or <see cref="MongoArrayExpression.Second"/> if it has no elements.</summary>
    DefaultIfEmpty,

    /// <summary><c>Distinct</c>, in no particular order.</summary>
    Distinct,

    /// <summary><c>OrderBy</c> and <c>ThenBy</c>: the elements in the order of <see cref="MongoArrayExpression.SortKeys"/>.</summary>
    Sort,

    /// <summary><c>Reverse</c>.</summary>
    Reverse,

    /// <summary><c>Concat</c>: the elements of <see cref="MongoArrayExpression.Second"/> after those of the source.</summary>
    Concat,

    /// <summary><c>Union</c>: the distinct elements of either array, in no particular order.</summary>
    Union,

    /// <summary><c>Intersect</c>: the distinct elements both arrays have, in no particular order.</summary>
    Intersect,

    /// <summary><c>Except</c>: the distinct elements <see cref="MongoArrayExpression.Second"/> doesn't have, in no particular order.</summary>
    Except,

    /// <summary>
    /// Not stored: a captured list (<see cref="MongoArrayExpression.Argument"/>, a parameter) or one written in the query
    /// (<see cref="MongoArrayExpression.Items"/>).
    /// </summary>
    Values,

    /// <summary>Not stored: <c>text.Split(separator)</c> of <see cref="MongoArrayExpression.Argument"/> at <see cref="MongoArrayExpression.Separator"/>.</summary>
    Split
}

/// <summary>One key of a <see cref="MongoArrayOperation.Sort"/>.</summary>
/// <param name="Path">The element-relative path of a member of a document, or <see langword="null"/> for a scalar element itself.</param>
/// <param name="Descending">Whether the largest value comes first.</param>
internal sealed record MongoArraySortKey(string? Path, bool Descending);

/// <summary>
/// An array-valued expression: a stored array, or a LINQ operator over another one. Renders in the aggregation dialect and is always an
/// array there: a missing or null stored array reads as an empty one.
/// </summary>
/// <remarks>
/// The <see cref="Argument"/> of a <see cref="MongoArrayOperation.Filter"/>, <see cref="MongoArrayOperation.TakeWhile"/>,
/// <see cref="MongoArrayOperation.SkipWhile"/> or <see cref="MongoArrayOperation.Map"/> is relative to the element (<see cref="MongoCurrentElementExpression"/>, or element-relative field paths), so <c>MongoFieldPrefixRewriter</c> must not prefix
/// it. The argument of a <see cref="MongoArrayOperation.Skip"/> or <see cref="MongoArrayOperation.Take"/>, <see cref="Second"/> and
/// <see cref="Items"/> belong to the enclosing scope.
/// </remarks>
internal sealed class MongoArrayExpression : MongoExpression
{
    private MongoArrayExpression(MongoArrayOperation operation, MongoArrayElementInfo element, bool isOrdered)
    {
        Operation = operation;
        Element = element;
        IsOrdered = isOrdered;
    }

    public MongoArrayOperation Operation { get; }

    public MongoArrayElementInfo Element { get; }

    /// <summary>Whether the elements are in the order LINQ gives them, so an element or a slice can be taken by position.</summary>
    public bool IsOrdered { get; }

    /// <summary>The dotted document path of a <see cref="MongoArrayOperation.Path"/> array, relative to the enclosing scope.</summary>
    public string? Path { get; private init; }

    /// <summary>Whether <see cref="Path"/> is relative to the root document although the array is read inside an element scope.</summary>
    public bool IsOuter { get; private init; }

    /// <summary>The item a <see cref="MongoArrayOperation.ItemMember"/> array is read from.</summary>
    public MongoArrayItemExpression? Item { get; private init; }

    /// <summary>The array an operator reads.</summary>
    public MongoArrayExpression? Source { get; private init; }

    /// <summary>The predicate, selector or count of an operator.</summary>
    public MongoExpression? Argument { get; private init; }

    /// <summary>The other array of a <see cref="MongoArrayOperation.Concat"/>, <see cref="MongoArrayOperation.DefaultIfEmpty"/> or set operator.</summary>
    public MongoArrayExpression? Second { get; private init; }

    /// <summary>The elements of a <see cref="MongoArrayOperation.Values"/> list written in the query.</summary>
    public IReadOnlyList<MongoExpression>? Items { get; private init; }

    /// <summary>The constant or captured text at which a <see cref="MongoArrayOperation.Split"/> divides. Never null or empty.</summary>
    public MongoExpression? Separator { get; private init; }

    /// <summary>The text whose parts these are, or are taken from, if any. Without a text there are no parts, and their number is null.</summary>
    public MongoExpression? SplitText
        => Operation == MongoArrayOperation.Split ? Argument : Source?.SplitText;

    /// <summary>The keys of a <see cref="MongoArrayOperation.Sort"/>, the most significant first.</summary>
    public IReadOnlyList<MongoArraySortKey>? SortKeys { get; private init; }

    /// <inheritdoc />
    public override IEnumerable<MongoExpression> Children
        => new MongoExpression?[] { Item, Source, Argument, Separator, Second }.Concat(Items ?? []).OfType<MongoExpression>();

    /// <inheritdoc />
    public override Type Type
        => typeof(IEnumerable<>).MakeGenericType(Element.ClrType);

    public static MongoArrayExpression ForPath(string path, bool isOuter, MongoArrayElementInfo element)
        => new(MongoArrayOperation.Path, element, isOrdered: true) { Path = path, IsOuter = isOuter };

    public static MongoArrayExpression ForItemMember(MongoArrayItemExpression item, MongoArrayElementInfo element)
        => new(MongoArrayOperation.ItemMember, element, isOrdered: true) { Item = item };

    public MongoArrayExpression Filter(MongoExpression predicate)
        => new(MongoArrayOperation.Filter, Element, IsOrdered) { Source = this, Argument = predicate };

    public MongoArrayExpression Map(MongoExpression selector, MongoArrayElementInfo element)
        => new(MongoArrayOperation.Map, element, IsOrdered) { Source = this, Argument = selector };

    public MongoArrayExpression Skip(MongoExpression count)
        => new(MongoArrayOperation.Skip, Element, IsOrdered) { Source = this, Argument = count };

    public MongoArrayExpression Take(MongoExpression count)
        => new(MongoArrayOperation.Take, Element, IsOrdered) { Source = this, Argument = count };

    public MongoArrayExpression TakeWhile(MongoExpression predicate)
        => new(MongoArrayOperation.TakeWhile, Element, IsOrdered) { Source = this, Argument = predicate };

    public MongoArrayExpression SkipWhile(MongoExpression predicate)
        => new(MongoArrayOperation.SkipWhile, Element, IsOrdered) { Source = this, Argument = predicate };

    /// <summary><c>DefaultIfEmpty</c>, where <paramref name="defaults"/> holds the one default item.</summary>
    public MongoArrayExpression DefaultIfEmpty(MongoArrayExpression defaults)
        => new(MongoArrayOperation.DefaultIfEmpty, Element, IsOrdered) { Source = this, Second = defaults };

    public MongoArrayExpression Distinct()
        => new(MongoArrayOperation.Distinct, Element.AsSetElement(), isOrdered: false) { Source = this };

    /// <summary>
    /// <c>OrderBy(key)</c>. Elements with equal keys come in no particular order, as for a sort of documents.
    /// </summary>
    public MongoArrayExpression Sort(MongoArraySortKey key)
        => new(MongoArrayOperation.Sort, Element, isOrdered: true) { Source = this, SortKeys = [key] };

    /// <summary><c>ThenBy(key)</c>, on a <see cref="MongoArrayOperation.Sort"/>.</summary>
    public MongoArrayExpression ThenSort(MongoArraySortKey key)
        => new(MongoArrayOperation.Sort, Element, isOrdered: true) { Source = Source, SortKeys = [.. SortKeys!, key] };

    public MongoArrayExpression Reverse()
        => new(MongoArrayOperation.Reverse, Element, IsOrdered) { Source = this };

    /// <summary><c>Concat</c> or a set operator with <paramref name="second"/>, whose elements are stored as this array's are.</summary>
    public MongoArrayExpression Combine(MongoArrayOperation operation, MongoArrayExpression second)
        => operation == MongoArrayOperation.Concat
            ? new(operation, CombinedElement(second, second.Element.IsRebuilt), IsOrdered && second.IsOrdered) { Source = this, Second = second }
            : new(operation, CombinedElement(second, isRebuilt: true), isOrdered: false) { Source = this, Second = second };

    private MongoArrayElementInfo CombinedElement(MongoArrayExpression second, bool isRebuilt)
    {
        var element = isRebuilt ? Element.AsSetElement() : Element;
        return second.Element.MayBeNull && !element.MayBeNull ? element with { MayBeNull = true } : element;
    }

    public static MongoArrayExpression ForParameter(MongoParameterExpression list, MongoArrayElementInfo element)
        => new(MongoArrayOperation.Values, element, isOrdered: true) { Argument = list };

    public static MongoArrayExpression ForItems(IReadOnlyList<MongoExpression> items, MongoArrayElementInfo element)
        => new(MongoArrayOperation.Values, element, isOrdered: true) { Items = items };

    public static MongoArrayExpression ForSplit(MongoExpression text, MongoExpression separator, MongoArrayElementInfo element)
        => new(MongoArrayOperation.Split, element, isOrdered: true) { Argument = text, Separator = separator };

    /// <summary>This array with another description of its elements.</summary>
    public MongoArrayExpression WithElement(MongoArrayElementInfo element)
        => new(Operation, element, IsOrdered)
        {
            Path = Path, IsOuter = IsOuter, Item = Item, Source = Source, Argument = Argument, Second = Second, Items = Items, Separator = Separator, SortKeys = SortKeys
        };

    /// <summary>This step over other operands.</summary>
    public MongoArrayExpression With(MongoArrayExpression source, MongoExpression? argument = null, MongoArrayExpression? second = null)
        => new(Operation, Element, IsOrdered) { Source = source, Argument = argument, Second = second, SortKeys = SortKeys };
}
