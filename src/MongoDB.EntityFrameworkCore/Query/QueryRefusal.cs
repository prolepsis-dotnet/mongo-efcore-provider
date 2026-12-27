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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query;

/// <summary>
/// The one way to say that a query can't be translated, and why. A reason is a sentence that may name members and operators, and
/// never a constant or a parameter's value.
/// </summary>
internal static class QueryRefusal
{
    public const string NoNativeTranslation = "The query uses an operator or a shape that has no native translation.";

    public static string Predicate(string operatorName, Expression predicate)
        => $"The predicate of '{operatorName}' ({ExpressionShapePrinter.Print(predicate)}) can't be translated.";

    public static string Key(string operatorName, Expression keySelector)
        => $"The key of '{operatorName}' ({ExpressionShapePrinter.Print(keySelector)}) can't be translated.";

    public static string Selector(string operatorName, Expression selector)
        => $"The selector of '{operatorName}' ({ExpressionShapePrinter.Print(selector)}) can't be translated.";

    public static string RowCount(string operatorName)
        => $"The row count of '{operatorName}' can't be translated.";

    /// <summary>The exception for <paramref name="query"/>, which has no native translation and so no result.</summary>
    public static NativeTranslationNotSupportedException Create(
        Expression? query, string reason, MongoQueryProvider mode, Exception? innerException = null)
        => Explicit(
            query,
            $"{reason} The query is not natively representable"
            + (mode == MongoQueryProvider.NativeOnly
                ? " and MongoQueryProvider.NativeOnly forbids the driver-LINQ fallback."
                : "."),
            innerException);

    /// <summary>The same, for a refusal whose <paramref name="details"/> say everything by themselves.</summary>
    public static NativeTranslationNotSupportedException Explicit(Expression? query, string details, Exception? innerException = null)
        => new(
            CoreStrings.TranslationFailedWithDetails(ExpressionShapePrinter.PrintQuery(query), details),
            innerException,
            isRefusal: true);
}
