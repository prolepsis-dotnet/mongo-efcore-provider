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
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Finds where <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> would turn a value into text, with <c>ToString()</c> or string concatenation,
/// on a server whose text for it is not .NET's (#298): the number for a <c>char</c> or the names of an enum with flags, an ISO form for a
/// date, and stored ticks for a <c>TimeOnly</c>. A query that only reads shows the wrong text; a bulk write stores it, or deletes the wrong
/// documents. A number is not refused: each database formats numbers its own way. Nor is what <see cref="MongoValueTextExpression"/> writes.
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

    public static string Message(string conversion)
        => $"{conversion} gives different text on the server than in .NET, so it can't be used in ExecuteUpdate or ExecuteDelete. "
           + "Compare the value itself, or load the entities and use SaveChanges.";

    private sealed class Finder(IReadOnlyModel model) : System.Linq.Expressions.ExpressionVisitor
    {
        public string? Found { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // A value the client has is turned into text by .NET before the query runs.
            if (node.Method.Name == nameof(ToString) && node.Object is { } receiver && ReadsRow(receiver))
            {
                if (Values(receiver).FirstOrDefault(Differs) is { } value)
                {
                    Found ??= $"ToString() over a {TypeOf(value).Name} value";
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

        // Concatenation runs on the server as a whole, so a captured date or a constant one is turned into text there too. Other values that the
        // client has are sent as .NET's text.
        private void CheckConcatenated(IEnumerable<Expression> operands)
        {
            foreach (var operand in operands.SelectMany(Values))
            {
                var type = TypeOf(operand);

                // A char read out of a string is already text on the server.
                if (Differs(operand) && (type != typeof(char) || IsStoredMember(operand)) && (!type.IsEnum || ReadsRow(operand)))
                {
                    Found ??= $"String concatenation with a {type.Name} value";
                }
            }
        }

        private bool Differs(Expression value)
        {
            // NamedPropertyTextRewriter couldn't tell which property it is.
            if (value is MethodCallExpression call && call.Method.IsEFPropertyMethod() && MongoExpressionTranslator.IsBoxType(call.Type)
                && TypesOfNamedProperty(call, model) is var types && (types.Count != 1 || types[0] != call.Type))
            {
                return true;
            }

            var type = TypeOf(value);
            if (type.IsEnum)
            {
                return !IsStoredAsString(value) && !MongoValueTextExpression.CanWrite(type);
            }

            return type == typeof(char)
                   || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly);
        }

        private static Type TypeOf(Expression value)
            => Nullable.GetUnderlyingType(value.Type) ?? value.Type;

        private bool IsStoredMember(Expression value)
            => ReadsRow(value) && TryGetMember(value, out _, out _);

        // The stored form of an enum stored as a string is its name, which is what ToString() gives.
        private bool IsStoredAsString(Expression value)
        {
            if (!TryGetMember(value, out var instance, out var name))
            {
                return false;
            }

            var properties = FindProperties(model, instance, name).ToList();
            return properties.Count > 0
                   && properties.All(p => (p.FindTypeMapping()?.Converter?.ProviderClrType ?? p.GetProviderClrType()) == typeof(string)
                                          || p.GetBsonRepresentation()?.BsonType == BsonType.String);
        }

        // `x.Flag ? (object)x.When : x.Name` and `(object)x.When ?? "none"` have the type object, so each value that can be chosen counts (#535).
        private static IEnumerable<Expression> Values(Expression expression)
            => Unbox(expression) switch
            {
                ConditionalExpression conditional => Values(conditional.IfTrue).Concat(Values(conditional.IfFalse)),
                BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce => Values(coalesce.Left).Concat(Values(coalesce.Right)),
                var value => [value]
            };

        private static Expression Unbox(Expression expression)
        {
            while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null } convert
                   && MongoExpressionTranslator.IsBoxType(convert.Type))
            {
                expression = convert.Operand;
            }

            return expression;
        }
    }

    /// <summary>The types that the property read by <paramref name="call"/>, an <c>EF.Property</c>, has in the model: more than one if a CLR type is mapped more than once.</summary>
    internal static IReadOnlyList<Type> TypesOfNamedProperty(MethodCallExpression call, IReadOnlyModel model)
        => TryGetMember(call, out var instance, out var name) ? FindProperties(model, instance, name).Select(p => p.ClrType).Distinct().ToList() : [];

    private static IEnumerable<IReadOnlyProperty> FindProperties(IReadOnlyModel model, Expression instance, string name)
        => AllTypes(model)
            .Where(t => t.ClrType == instance.Type)
            .Select(t => t.FindProperty(name))
            .OfType<IReadOnlyProperty>();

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

    // Whether value is a member or EF.Property read, and of what.
    private static bool TryGetMember(Expression value, [NotNullWhen(true)] out Expression? instance, out string name)
    {
        switch (value)
        {
            case MemberExpression { Expression: { } target } member:
                (instance, name) = (target, member.Member.Name);
                return true;
            case MethodCallExpression call when call.Method.IsEFPropertyMethod()
                                                && call.Arguments[1] is ConstantExpression { Value: string propertyName }:
                var boxed = call.Arguments[0];
                while (boxed is UnaryExpression { NodeType: ExpressionType.Convert } boxing && boxing.Type == typeof(object))
                {
                    boxed = boxing.Operand;
                }

                (instance, name) = (boxed, propertyName);
                return true;
            default:
                (instance, name) = (null, "");
                return false;
        }
    }

    /// <summary>Whether <paramref name="expression"/> reads the document, and so isn't a value that the client has.</summary>
    internal static bool ReadsRow(Expression expression)
    {
        var finder = new RowFinder();
        finder.Visit(expression);
        return finder.Found;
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
