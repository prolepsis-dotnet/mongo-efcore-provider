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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Finds where <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> would turn a value into text, with <c>ToString()</c> or string concatenation,
/// on a server whose text for it is not .NET's (#298): <c>true</c> for <c>True</c>, the number for an enum name or a <c>char</c>, an ISO
/// form for a date, stored ticks for a <c>TimeOnly</c>, the binary expansion of a <c>float</c>, and null for the empty text of an empty
/// nullable. A query that only reads shows the wrong text; a bulk write stores it, or deletes the wrong documents.
/// </summary>
internal static class BulkTextFormRefusal
{
    /// <summary>The first such conversion in <paramref name="expressions"/>, described by type, or <see langword="null"/>.</summary>
    public static string? Find(IEnumerable<Expression?> expressions, IReadOnlyModel model)
    {
        var finder = new Finder(model);
        foreach (var expression in expressions)
        {
            finder.Visit(expression);
        }

        return finder.Found;
    }

    /// <summary>
    /// The first <c>ToUpper</c>/<c>ToLower</c> over stored data in <paramref name="expressions"/>, or <see langword="null"/>. The
    /// server's <c>$toUpper</c>/<c>$toLower</c> change ASCII letters only. The native translator never uses them (it matches a case
    /// change against a known value without regard to case), so this is for an operation that the driver renders.
    /// </summary>
    public static string? FindCaseChange(IEnumerable<Expression?> expressions, IReadOnlyModel model)
    {
        var finder = new Finder(model);
        foreach (var expression in expressions)
        {
            finder.Visit(expression);
        }

        return finder.CaseChange;
    }

    public static string CaseChangeMessage(string method)
        => $"{method}() would run on the server, which changes the case of only ASCII letters, so it can't be used here in "
           + "ExecuteUpdate or ExecuteDelete. Load the entities and use SaveChanges.";

    public static string Message(string conversion)
        => $"{conversion} gives different text on the server than in .NET, so it can't be used in ExecuteUpdate or ExecuteDelete. "
           + "Compare the value itself, or load the entities and use SaveChanges.";

    private sealed class Finder(IReadOnlyModel model) : System.Linq.Expressions.ExpressionVisitor
    {
        public string? Found { get; private set; }

        public string? CaseChange { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (NativeCaseMapping.IsCaseMappingCall(node) && ReadsRow(node))
            {
                CaseChange ??= node.Method.Name;
            }

            // A value the client has is turned into text by .NET before the query runs.
            if (node.Method.Name == nameof(ToString) && node.Object is { } receiver && ReadsRow(receiver))
            {
                receiver = Unbox(receiver);
                if (Nullable.GetUnderlyingType(receiver.Type) is { } underlying)
                {
                    Found ??= $"ToString() over a nullable {underlying.Name}";
                }
                else if (Differs(receiver))
                {
                    Found ??= $"ToString() over a {receiver.Type.Name} value";
                }
            }
            else if (node.Method.DeclaringType == typeof(string) && node.Method.Name == nameof(string.Concat) && ReadsRow(node))
            {
                CheckConcatenated(node.Arguments.SelectMany(a => a is NewArrayExpression array ? (IEnumerable<Expression>)array.Expressions : new[] { a }));
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType == ExpressionType.Add && node.Type == typeof(string) && ReadsRow(node))
            {
                CheckConcatenated([node.Left, node.Right]);
            }

            return base.VisitBinary(node);
        }

        // Concatenation runs on the server as a whole, so a captured value or a constant in it is turned into text there too.
        private void CheckConcatenated(IEnumerable<Expression> operands)
        {
            foreach (var operand in operands.Select(Unbox))
            {
                var type = Nullable.GetUnderlyingType(operand.Type) ?? operand.Type;

                // A char the client has, or one read out of a string, is already text on the server.
                if (Differs(operand) && (type != typeof(char) || IsStoredMember(operand)))
                {
                    Found ??= $"String concatenation with a {type.Name} value";
                }
            }
        }

        private bool Differs(Expression value)
        {
            var type = Nullable.GetUnderlyingType(value.Type) ?? value.Type;
            if (type.IsEnum)
            {
                return !IsStoredAsString(value);
            }

            return type == typeof(bool) || type == typeof(char) || type == typeof(float)
                   || type == typeof(DateTime) || type == typeof(DateOnly) || type == typeof(TimeOnly);
        }

        private bool IsStoredMember(Expression value)
            => ReadsRow(value) && TryGetMember(value, out _, out _);

        // The stored form of an enum stored as a string is its name, which is what ToString() gives.
        private bool IsStoredAsString(Expression value)
        {
            if (!TryGetMember(value, out var declaringType, out var name))
            {
                return false;
            }

            var properties = AllTypes(model)
                .Where(t => t.ClrType == declaringType)
                .Select(t => t.FindProperty(name))
                .OfType<IReadOnlyProperty>()
                .ToList();

            return properties.Count > 0
                   && properties.All(p => (p.FindTypeMapping()?.Converter?.ProviderClrType ?? p.GetProviderClrType()) == typeof(string)
                                          || p.GetBsonRepresentation()?.BsonType == BsonType.String);
        }

        private static bool TryGetMember(Expression value, out Type declaringType, out string name)
        {
            switch (value)
            {
                case MemberExpression { Expression: { } instance } member:
                    (declaringType, name) = (instance.Type, member.Member.Name);
                    return true;
                case MethodCallExpression call when call.Method.IsEFPropertyMethod()
                                                    && call.Arguments[1] is ConstantExpression { Value: string propertyName }:
                    (declaringType, name) = (Unbox(call.Arguments[0]).Type, propertyName);
                    return true;
                default:
                    (declaringType, name) = (typeof(object), "");
                    return false;
            }
        }

        private static IEnumerable<IReadOnlyTypeBase> AllTypes(IReadOnlyModel model)
        {
            var pending = new Stack<IReadOnlyTypeBase>(model.GetEntityTypes());
            while (pending.TryPop(out var type))
            {
                yield return type;
#if !EF8 && !EF9
                foreach (var complexProperty in type.GetComplexProperties())
                {
                    pending.Push(complexProperty.ComplexType);
                }
#endif
            }
        }

        private static Expression Unbox(Expression expression)
        {
            while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert
                   && (convert.Type == typeof(object) || convert.Type == typeof(Enum)))
            {
                expression = convert.Operand;
            }

            return expression;
        }

        private static bool ReadsRow(Expression expression)
        {
            var finder = new RowFinder();
            finder.Visit(expression);
            return finder.Found;
        }
    }

    private sealed class RowFinder : System.Linq.Expressions.ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
#if EF9
            // EF9 passes captured values in as parameters with a reserved prefix.
            Found |= node.Name?.StartsWith(QueryCompilationContext.QueryParameterPrefix, StringComparison.Ordinal) != true;
#else
            Found = true;
#endif
            return node;
        }
    }
}
