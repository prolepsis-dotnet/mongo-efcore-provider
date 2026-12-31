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
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>What <c>field &amp; parameter</c> is compared with in a parameterized flag test.</summary>
internal enum BitTestExpectation
{
    /// <summary>Zero: a null parameter matches nothing.</summary>
    Zero,

    /// <summary>The parameter: a null one matches everything, because <c>null == null</c>.</summary>
    Mask,

    /// <summary>The parameter, as in <see cref="System.Enum.HasFlag"/>: a null one matches nothing.</summary>
    NonNullMask
}

/// <summary>
/// Accumulates parameter sites encountered during rendering, keyed by the index of the sentinel embedded in the
/// BSON template. <c>MongoPipelineFactory.Build</c> substitutes the actual values per execution.
/// </summary>
internal sealed class PlaceholderTable
{
    /// <summary>The key of a placeholder sentinel document, <c>{ __mongoef_param__: &lt;index&gt; }</c>.</summary>
    /// <remarks>
    /// Must never start with <c>'$'</c>: the renderers treat a document whose first key starts with <c>'$'</c> as an
    /// operator document (for example <c>MongoQueryLanguageRenderer.CombineAnd</c>'s same-field merge), and a sentinel
    /// stands for a value. What is substituted for it is always in a value position (<c>$eq</c>, <c>$literal</c>, ...),
    /// so a substituted document is never read as an operator. The exceptions build the operator themselves and only place the
    /// parameter's value inside it: <see cref="CreateRegexPlaceholder"/>, <see cref="CreateStringComparisonPlaceholder"/>,
    /// <see cref="CreateBitTestPlaceholder"/>, <see cref="TryMakeArrayEquality"/>, <see cref="TryMakeArrayMembership"/> and
    /// <see cref="TryMakeNestedArrayMembership"/>.
    /// </remarks>
    internal const string SentinelKey = "__mongoef_param__";

    /// <summary>One recorded parameter site, substituted per execution by <c>MongoPipelineFactory.Build</c>.</summary>
    internal readonly record struct Entry(
        string Name,
        IBsonSerializer? Serializer,
        bool IsArray,
        MongoRegexKind? RegexKind,
        IProperty? EntityMemberProperty,
        int? ArrayElementIndex,
        string? RegexOptions,
        IReadOnlyList<IProperty>? CompositeKeyProperties = null,
        MongoBinaryOperator? StringComparison = null,
        BitTestExpectation? BitTest = null,
        bool NullMatchesNull = false)
    {
        /// <summary>See <see cref="MongoParameterExpression.IsKeyOfConstructedEntity"/>.</summary>
        public bool IsKeyOfConstructedEntity { get; init; }

        /// <summary>Set if the sentinel stands for the operators that compare an array with the value, and not for the value.</summary>
        public MongoBinaryOperator? ArrayEquality { get; init; }

        /// <summary>With <see cref="ArrayEquality"/>, whether the items of the array can be arrays.</summary>
        public bool ItemsCanBeArrays { get; init; }

        /// <summary>
        /// Set if the sentinel stands for the filters of which one matches if the array at this path is among the values, and not for the values.
        /// </summary>
        public string? NestedArrayMembershipPath { get; init; }

        /// <summary>
        /// Set if the sentinel stands for the operators that look for an array among the values, and not for the values: whether it is negated.
        /// </summary>
        public bool? ArrayMembershipNegated { get; init; }
    }

    private readonly List<Entry> _entries = [];

    /// <summary>All accumulated placeholder entries, in insertion order.</summary>
    public IReadOnlyList<Entry> Entries => _entries;

    private Dictionary<string, Func<IReadOnlyDictionary<string, object?>, object?>>? _runtimeEvaluators;

    /// <summary>
    /// Evaluators for runtime-computed parameters (<see cref="Expressions.MongoParameterExpression.RuntimeEvaluator"/>) by parameter
    /// name, or <see langword="null"/>; <see cref="MongoPipelineFactory"/> runs each once per Build, before substitution.
    /// </summary>
    public IReadOnlyDictionary<string, Func<IReadOnlyDictionary<string, object?>, object?>>? RuntimeEvaluators
        => _runtimeEvaluators;

    /// <summary>Records the evaluator for <paramref name="parameterName"/>. Idempotent: a parameter node may be rendered more than once (trial render).</summary>
    public void RegisterRuntimeEvaluator(string parameterName, Func<IReadOnlyDictionary<string, object?>, object?> evaluator)
        => (_runtimeEvaluators ??= new Dictionary<string, Func<IReadOnlyDictionary<string, object?>, object?>>())[parameterName]
            = evaluator;

    /// <summary>
    /// Appends a value placeholder and returns its sentinel. <paramref name="serializer"/> is <see langword="null"/> for
    /// property-less primitives (Skip/Take counts), serialized via <c>BsonValue.Create</c>.
    /// </summary>
    public BsonValue CreatePlaceholder(string parameterName, IBsonSerializer? serializer, bool isKeyOfConstructedEntity = false)
    {
        return Add(new Entry(parameterName, serializer, false, null, null, null, null) { IsKeyOfConstructedEntity = isKeyOfConstructedEntity });
    }

    /// <summary>
    /// Appends a placeholder for a whole-entity parameter (the <c>local</c> in <c>c == local</c>); at Build time the key is read
    /// from it via <paramref name="entityMemberProperty"/>'s getter before serializing.
    /// </summary>
    public BsonValue CreateEntityMemberPlaceholder(string parameterName, IProperty entityMemberProperty, IBsonSerializer serializer)
    {
        return Add(new Entry(parameterName, serializer, false, null, entityMemberProperty, null, null));
    }

    /// <summary>Appends a placeholder for a parameterized collection (<c>$in</c>/<c>$nin</c> values); <paramref name="elementSerializer"/> serializes each element.</summary>
    public BsonValue CreateArrayPlaceholder(string parameterName, IBsonSerializer elementSerializer)
    {
        return Add(new Entry(parameterName, elementSerializer, true, null, null, null, null));
    }

    /// <summary>
    /// Per-element analog of <see cref="CreateEntityMemberPlaceholder"/> for an entity-list <c>Contains</c>: the key is taken
    /// from each non-null entity; null elements pass through as BSON null.
    /// </summary>
    public BsonValue CreateEntityKeyArrayPlaceholder(string parameterName, IProperty entityMemberProperty, IBsonSerializer elementSerializer)
    {
        return Add(new Entry(parameterName, elementSerializer, true, null, entityMemberProperty, null, null));
    }

    /// <summary>
    /// Appends a placeholder for a composite-key entity-list <c>Contains</c>; at Build time <see cref="CompositeKeyClauses.Build"/>
    /// turns the list into the <c>$or</c>/<c>$nor</c> clause array, so the template doesn't depend on the list's length.
    /// </summary>
    public BsonValue CreateCompositeKeyArrayPlaceholder(string parameterName, IReadOnlyList<IProperty> keyProperties)
    {
        return Add(new Entry(parameterName, null, true, null, null, null, null, keyProperties));
    }

    /// <summary>Appends a placeholder extracting one element, at a constant index, from an array parameter (<c>args[0]</c>) per execution.</summary>
    public BsonValue CreateArrayElementPlaceholder(string parameterName, int elementIndex, IBsonSerializer? serializer)
    {
        return Add(new Entry(parameterName, serializer, false, null, null, elementIndex, null));
    }

    /// <summary>
    /// Appends a placeholder for a parameterized regex term (<c>StartsWith</c>/<c>EndsWith</c>/<c>Contains</c>/<c>Like</c>, or a
    /// <c>Regex.IsMatch</c> pattern); at Build time the string goes through <see cref="MongoRegexPatternBuilder.BuildPattern"/>
    /// (escaped and anchored, or verbatim for <see cref="MongoRegexKind.Pattern"/>) into a <see cref="BsonRegularExpression"/>
    /// with <paramref name="options"/>, as <see cref="MongoQueryLanguageRenderer.RenderRegex"/> does for a constant.
    /// </summary>
    public BsonValue CreateRegexPlaceholder(string parameterName, MongoRegexKind kind, string options, bool nullMatchesNull = false)
    {
        return Add(new Entry(parameterName, null, false, kind, null, null, options, NullMatchesNull: nullMatchesNull));
    }

    /// <summary>
    /// Appends a placeholder for the whole operator document of <c>string.Compare(field, parameter) RELATION 0</c>; at Build time
    /// <see cref="MongoQueryLanguageRenderer.StringComparisonOperators"/> builds it, because a null value needs different operators.
    /// <paramref name="serializer"/> is <see langword="null"/> for text that is compared with stored text.
    /// </summary>
    public BsonValue CreateStringComparisonPlaceholder(
        string parameterName, MongoBinaryOperator relation, int? arrayElementIndex, IBsonSerializer? serializer)
    {
        return Add(new Entry(parameterName, serializer, false, null, null, arrayElementIndex, null, StringComparison: relation));
    }

    /// <summary>
    /// Appends a placeholder for the whole operator document of <c>(field &amp; parameter) == expected</c>; at Build time <see cref="MongoQueryLanguageRenderer.ParameterBitTestOperators"/> builds it, because the
    /// form depends on the value's sign and on whether it is null.
    /// </summary>
    public BsonValue CreateBitTestPlaceholder(string parameterName, BitTestExpectation expected, int? arrayElementIndex)
    {
        return Add(new Entry(parameterName, null, false, null, null, arrayElementIndex, null, BitTest: expected));
    }

    /// <summary>
    /// Makes <paramref name="sentinel"/>, a placeholder for a value, one for the whole operator document of <c>array == value</c> or <c>!=</c>; at
    /// Build time <see cref="MongoQueryLanguageRenderer.ArrayEqualityOperators"/> builds it, because null needs different operators. False if
    /// it isn't a placeholder.
    /// </summary>
    public bool TryMakeArrayEquality(BsonValue sentinel, MongoBinaryOperator comparison, bool itemsCanBeArrays)
    {
        if (!TryGetPlaceholderIndex(sentinel, out var index))
            return false;

        _entries[index] = _entries[index] with { ArrayEquality = comparison, ItemsCanBeArrays = itemsCanBeArrays };
        return true;
    }

    /// <summary>
    /// Makes <paramref name="sentinel"/>, a placeholder for a list, one for the whole operator document of <c>list.Contains(array)</c>; at Build
    /// time <see cref="MongoQueryLanguageRenderer.ArrayMembershipOperators"/> builds it. False if it isn't a placeholder.
    /// </summary>
    public bool TryMakeArrayMembership(BsonValue sentinel, bool negated)
    {
        if (!TryGetPlaceholderIndex(sentinel, out var index))
            return false;

        _entries[index] = _entries[index] with { ArrayMembershipNegated = negated };
        return true;
    }

    /// <summary>
    /// As <see cref="TryMakeArrayMembership"/>, for an array at <paramref name="path"/> whose items can be arrays: the sentinel stands for the array of
    /// filters of a <c>$or</c> or <c>$nor</c>, which <see cref="MongoQueryLanguageRenderer.NestedArrayMembershipFilters"/> builds.
    /// </summary>
    public bool TryMakeNestedArrayMembership(BsonValue sentinel, string path)
    {
        if (!TryGetPlaceholderIndex(sentinel, out var index))
            return false;

        _entries[index] = _entries[index] with { NestedArrayMembershipPath = path };
        return true;
    }

    private BsonValue Add(Entry entry)
    {
        var index = _entries.Count;
        _entries.Add(entry);
        return new BsonDocument(SentinelKey, new BsonInt32(index));
    }

    /// <summary>Whether <paramref name="value"/> is a sentinel produced by <see cref="CreatePlaceholder"/>; if so, its zero-based <paramref name="index"/>.</summary>
    public static bool TryGetPlaceholderIndex(BsonValue value, out int index)
    {
        index = 0;
        if (value is BsonDocument doc
            && doc.ElementCount == 1
            && doc.TryGetValue(SentinelKey, out var indexValue)
            && indexValue is BsonInt32 bsonInt)
        {
            index = bsonInt.Value;
            return true;
        }

        return false;
    }
}
