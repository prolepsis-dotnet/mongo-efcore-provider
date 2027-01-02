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
/// <see cref="MongoAggregationExpressionRenderer"/> — the operands of <c>Distinct</c> and the set operators over embedded documents.
/// </summary>
/// <remarks>
/// Owned and complex objects are equal by their contents (#407), but the server compares stored documents, in which elements that aren't mapped, their
/// order, and the difference between a null and a missing value count too. So each document is built again from its mapped members, in the order of
/// their names. A key that EF Core made up is not one of them (<see cref="IsSynthesizedKey"/>); a key property that the user declared is, if it is stored.
/// </remarks>
internal static partial class MongoAggregationExpressionRenderer
{
    private static BsonValue RenderSetOperand(MongoArrayExpression array, PlaceholderTable placeholders, string? elementVariable)
    {
        var rendered = RenderArray(array, placeholders, elementVariable);
        var variable = NestedElementVariable(elementVariable);
        return !IsSetOperator(array.Operation) && TryRenderElementContents(array, "$$" + variable, variable) is { } contents
            ? RenderMap(rendered, variable, contents)
            : rendered;
    }

    // The server's set operators compare the stored documents. With a DateTimeOffset or the text of a number in the elements they are
    // compared by a key instead, with the instant or the number (EqualityKeys), and the first of the elements that are equal stays. Null if there is none.
    private static BsonDocument? TryRenderSetOperatorByKey(MongoArrayExpression array, PlaceholderTable placeholders, string? elementVariable)
    {
        var variable = NestedElementVariable(elementVariable);
        if (TryRenderElementKey(array.Source!.Element, "$$" + variable, variable) is not { } key)
        {
            return null;
        }

        var elements = RenderSetOperand(array.Source!, placeholders, elementVariable);
        if (array.Second is { } second)
        {
            var others = RenderSetOperand(second, placeholders, elementVariable);
            elements = array.Operation == MongoArrayOperation.Union
                ? new BsonDocument("$concatArrays", new BsonArray { elements, others })
                : Let("others", RenderMap(others, variable, key), new BsonDocument("$filter", new BsonDocument
                {
                    { "input", elements },
                    { "as", variable },
                    { "cond", NotIf(array.Operation == MongoArrayOperation.Except, new BsonDocument("$in", new BsonArray { key, "$$others" })) }
                }));
        }

        // The elements at the positions where their key is for the first time. The keys are computed once: an array can be long.
        var isFirst = new BsonDocument("$eq", new BsonArray
        {
            new BsonDocument("$indexOfArray", new BsonArray { "$$keys", new BsonDocument("$arrayElemAt", new BsonArray { "$$keys", "$$i" }) }), "$$i"
        });
        var positions = new BsonDocument("$filter", new BsonDocument
        {
            { "input", new BsonDocument("$range", new BsonArray { 0, new BsonDocument("$size", "$$keys") }) }, { "as", "i" }, { "cond", isFirst }
        });
        return Let("items", elements, Let("keys", RenderMap("$$items", variable, key),
            RenderMap(positions, "i", new BsonDocument("$arrayElemAt", new BsonArray { "$$items", "$$i" }))));

        static BsonDocument Let(string name, BsonValue value, BsonValue result)
            => new("$let", new BsonDocument { { "vars", new BsonDocument(name, value) }, { "in", result } });
    }

    private static BsonDocument? TryRenderElementKey(MongoArrayElementInfo element, string path, string variable)
        => MongoExpressionTranslator.IsStoredDateTimeOffset(element) ? RenderInstantKeyAt(path)
            : element is { StructuralType: { } type, ComparesContents: true } && EqualityKeys.IsComparedByKey(type)
                ? TryRenderItemContents(type, path, variable, asKey: true)
                : null;

    // An element of `array` made from the mapped members of the documents in it, or null if it holds none.
    private static BsonDocument? TryRenderElementContents(MongoArrayExpression array, string path, string variable)
    {
        if (array.Element.StructuralType is { } type)
        {
            return array.Element.ComparesContents ? TryRenderItemContents(type, path, variable) : null;
        }

        // `x.Posts.Select(p => p.Comments)`: each element is a list.
        var nestedVariable = NestedElementVariable(variable);
        return GetSelectedArray(array) is { } list && TryRenderElementContents(list, "$$" + nestedVariable, nestedVariable) is { } contents
            ? RenderMap(path, nestedVariable, contents)
            : null;
    }

    private static bool IsSetOperator(MongoArrayOperation operation)
        => operation is MongoArrayOperation.Distinct or MongoArrayOperation.Union or MongoArrayOperation.Intersect or MongoArrayOperation.Except;

    // The array that each element is, if a Select made it. The operators after the Select keep the elements as they are.
    private static MongoArrayExpression? GetSelectedArray(MongoArrayExpression array)
    {
        var current = array;
        while (current is { Operation: not MongoArrayOperation.Map, Source: { } source } && !IsSetOperator(current.Operation))
        {
            current = source;
        }

        return current.Operation == MongoArrayOperation.Map ? current.Argument as MongoArrayExpression : null;
    }

    private static BsonDocument RenderMap(BsonValue input, string variable, BsonValue result)
        => new("$map", new BsonDocument { { "input", input }, { "as", variable }, { "in", result } });

    // One item of a list. A complex collection can hold nulls.
    private static BsonDocument? TryRenderItemContents(ITypeBase type, string path, string variable, bool asKey = false)
        => TryRenderContents(type, path, variable, asKey) is { } contents
            ? type is IComplexType ? NullOr(path, contents) : contents
            : null;

    private static BsonDocument NullOr(BsonValue field, BsonValue otherwise)
        => new("$cond", new BsonArray
        {
            new BsonDocument("$eq", new BsonArray { IfNull(field, BsonNull.Value), BsonNull.Value }), BsonNull.Value, otherwise
        });

    // The mapped members of the document at `path`, or null if one can't be written as a field.
    // asKey: with the instant of each DateTimeOffset and the number of each text of one, to compare the contents and not to read them (EqualityKeys).
    private static BsonDocument? TryRenderContents(ITypeBase type, string path, string variable, bool asKey = false)
    {
        var contents = new BsonDocument();
        var keyParts = new BsonDocument();
        IEnumerable<ITypeBase> types = type is IEntityType entityType ? entityType.GetDerivedTypes().Prepend(entityType) : [type];
        foreach (var declaringType in types)
        {
            foreach (var property in declaringType.GetProperties())
            {
                var name = property.GetElementName();
                if (name.Length == 0 || IsSynthesizedKey(property))
                {
                    continue;
                }

                if (!NativeProjectionBinder.IsPrunableFieldName(name))
                {
                    return null;
                }

                var isKeyPart = property.IsCompositeKeyPart();
                var field = $"{path}.{(isKeyPart ? "_id." : "")}{name}";
                // A missing value that can't be null is read as a default, or refused, so it stays missing.
                (isKeyPart ? keyParts : contents)[name] = asKey && MongoExpressionTranslator.IsStoredDateTimeOffset(property) ? RenderInstantKeyAt(field)
                    : asKey && StoredValueConversion.HasSeveralTexts(property) ? new BsonDocument(MongoConvertExpression.ToOperatorFor(property.ClrType)!, field)
                    : property.IsNullable ? IfNull(field, BsonNull.Value) : field;
            }

            foreach (var complexProperty in declaringType.GetComplexProperties())
            {
                if (!TryAdd(complexProperty.GetElementName(), complexProperty.ComplexType, complexProperty.IsCollection, complexProperty.IsNullable))
                {
                    return null;
                }
            }

            if (declaringType is not IEntityType owner)
            {
                continue;
            }

            foreach (var navigation in owner.GetNavigations().Where(n => n.IsEmbedded()))
            {
                if (!TryAdd(navigation.TargetEntityType.GetContainingElementName(), navigation.TargetEntityType, navigation.IsCollection, canBeNull: false))
                {
                    return null;
                }
            }
        }

        if (keyParts.ElementCount > 0)
        {
            contents["_id"] = InNameOrder(keyParts);
        }

        // The server compares the order too, and two types with different keys list their properties differently.
        return InNameOrder(contents);

        static BsonDocument InNameOrder(BsonDocument document)
            => new(document.OrderBy(member => member.Name, StringComparer.Ordinal));

        bool TryAdd(string? name, ITypeBase memberType, bool isCollection, bool canBeNull)
        {
            if (name is null || !NativeProjectionBinder.IsPrunableFieldName(name))
            {
                return false;
            }

            if (TryRenderMemberContents(memberType, $"{path}.{name}", isCollection, canBeNull, variable, asKey) is not { } member)
            {
                return false;
            }

            // Types that derive from one another repeat a member. Two siblings can use one element for different things.
            if (contents.TryGetValue(name, out var existing))
            {
                return existing == member;
            }

            contents[name] = member;
            return true;
        }
    }

    private static BsonDocument? TryRenderMemberContents(
        ITypeBase type, string field, bool isCollection, bool canBeNull, string variable, bool asKey = false)
    {
        if (!isCollection)
        {
            return TryRenderContents(type, field, variable, asKey) is { } contents ? NullOr(field, contents) : null;
        }

        var nestedVariable = NestedElementVariable(variable);
        if (TryRenderItemContents(type, "$$" + nestedVariable, nestedVariable, asKey) is not { } item)
        {
            return null;
        }

        // A list that can't be null is read as empty when it is.
        return canBeNull
            ? NullOr(field, RenderMap(field, nestedVariable, item))
            : RenderMap(IfNull(field, new BsonArray()), nestedVariable, item);
    }

    /// <summary>
    /// What a whole owned object, or a list of them, contains, in a form that is equal when the contents are. <see langword="null"/> if a member can't be
    /// written as a field.
    /// </summary>
    internal static BsonDocument? TryRenderOwnedContents(MongoOwnedValue value, string path, bool asKey = false)
        => TryRenderMemberContents(value.EntityType, "$" + path, value.IsCollection, canBeNull: false, NestedElementVariable(null), asKey);

    // A key that EF Core made up: it says which object this is, or whose, not what it contains. A type with a key of its own stores its foreign key.
    private static bool IsSynthesizedKey(IReadOnlyProperty property)
        => property.IsShadowProperty()
           && (property.IsStoredOwnedTypeKey()
               || property.DeclaringType is IReadOnlyEntityType entityType && entityType.FindOwnership()?.Properties.Contains(property) == true);
}
