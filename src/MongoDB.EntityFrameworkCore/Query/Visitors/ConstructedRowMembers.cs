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
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Gives <c>new Row(o.Name)</c> the members that its arguments are for, as the construction of an anonymous type has them, where a later operator reads the
/// rows: <c>Select(o => new Row(o.Name)).Distinct().Where(r => r.Name != "a")</c>, or a <c>Union</c> of such rows. By convention a member that matches a
/// constructor parameter by name holds its argument.
/// </summary>
/// <remarks>
/// Only for a type that a set operation takes, or of which a filter, sort, group or aggregate reads a member. Any other query doesn't need the convention:
/// the constructor runs over the results. An operator that takes the row itself (<c>OrderBy(r => r)</c>, <c>r == other</c>) needs to know how the type
/// compares, so its rows stay as they are, and are refused. Runs before navigation expansion, which composes the selectors.
/// </remarks>
internal sealed class ConstructedRowMembers : ExpressionVisitor
{
    private static readonly HashSet<string> SetOperations =
        [nameof(Queryable.Concat), nameof(Queryable.Union), nameof(Queryable.Intersect), nameof(Queryable.Except)];

    private static readonly HashSet<string> RowOperators =
        [nameof(Queryable.Select), nameof(Queryable.SelectMany), nameof(Queryable.Join), nameof(Queryable.GroupJoin), "LeftJoin", "RightJoin"];

    // These don't look into the rows.
    private static readonly HashSet<string> PassingOperators =
    [
        nameof(Queryable.Distinct), nameof(Queryable.Skip), nameof(Queryable.Take), nameof(Queryable.Reverse), nameof(Queryable.AsQueryable)
    ];

    private readonly Dictionary<Type, IReadOnlyDictionary<ConstructorInfo, MemberInfo[]>> _rowTypes;

    private ConstructedRowMembers(Dictionary<Type, IReadOnlyDictionary<ConstructorInfo, MemberInfo[]>> rowTypes)
        => _rowTypes = rowTypes;

    public static Expression Add(Expression query, IReadOnlyModel model)
    {
        var finder = new RowTypeFinder(model);
        finder.Visit(query);
        var rowTypes = finder.RowTypes;
        return rowTypes.Count == 0 ? query : new ConstructedRowMembers(rowTypes).Visit(query);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = (MethodCallExpression)base.VisitMethodCall(node);
        if (RowSelector(visited) is not { Body: NewExpression { Constructor: { } constructor } row } selector
            || !_rowTypes.TryGetValue(row.Type, out var constructors))
        {
            return visited;
        }

        var marked = Expression.Quote(
            Expression.Lambda(selector.Type, Expression.New(constructor, row.Arguments, constructors[constructor]), selector.Parameters));
        return visited.Update(null, [.. visited.Arguments.SkipLast(1), marked]);
    }

    // The selector that makes the rows of the operator.
    private static LambdaExpression? RowSelector(MethodCallExpression call)
        => call.Method.DeclaringType == typeof(Queryable) && RowOperators.Contains(call.Method.Name) && call.Arguments[^1].NodeType == ExpressionType.Quote
            ? call.Arguments[^1].UnwrapLambdaFromQuote()
            : null;

    internal sealed class RowTypeFinder(IReadOnlyModel model) : ExpressionVisitor
    {
        private readonly Dictionary<Type, Dictionary<ConstructorInfo, MemberInfo[]?>> _constructors = [];
        private readonly HashSet<Type> _read = [];
        private readonly HashSet<Type> _takenWhole = [];

        // A type of which one constructor doesn't match is left alone: its rows would be read in two ways.
        public Dictionary<Type, IReadOnlyDictionary<ConstructorInfo, MemberInfo[]>> RowTypes
            => _constructors
                .Where(t => _read.Contains(t.Key) && !_takenWhole.Contains(t.Key) && t.Value.Values.All(m => m is not null))
                .ToDictionary(t => t.Key, IReadOnlyDictionary<ConstructorInfo, MemberInfo[]> (t) => t.Value.ToDictionary(c => c.Key, c => c.Value!));

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (RowSelector(node) is { Body: NewExpression { Constructor: { } constructor, Members: null, Arguments.Count: > 0 } row }
                && IsRowType(row.Type, model))
            {
                if (!_constructors.TryGetValue(row.Type, out var constructors))
                    _constructors.Add(row.Type, constructors = []);

                constructors.TryAdd(constructor, MatchMembers(constructor));
            }

            // Of a query, or of the rows of a group: `g.Max()`.
            if ((node.Method.DeclaringType == typeof(Queryable) || node.Method.DeclaringType == typeof(Enumerable)) && node.Method.IsGenericMethod)
                FindReads(node);

            return base.VisitMethodCall(node);
        }

        private void FindReads(MethodCallExpression call)
        {
            var rowType = call.Method.GetGenericArguments()[0];
            if (SetOperations.Contains(call.Method.Name))
            {
                _read.Add(rowType);
            }
            else if (RowOperators.Contains(call.Method.Name))
            {
                // Not translated for rows with members, in any mode, and the driver can do it for these.
                if (FollowsSetOperation(call.Arguments[0]))
                    _takenWhole.Add(rowType);
            }
            else if (!PassingOperators.Contains(call.Method.Name))
            {
                var lambdas = call.Arguments.Skip(1).Select(a => a.NodeType == ExpressionType.Quote ? a.UnwrapLambdaFromQuote() : a as LambdaExpression)
                    .OfType<LambdaExpression>().ToList();
                foreach (var lambda in lambdas)
                    new RowReader(this).Visit(lambda.Body);

                // `Max()` and `Contains(row)`, and not `Count()` or `First()`.
                if (lambdas.Count == 0
                    && call.Method.Name is nameof(Queryable.Max) or nameof(Queryable.Min) or nameof(Queryable.Contains) or "Order" or "OrderDescending")
                    TakeWhole(rowType);
            }
        }

        // Also a row inside the value: the type arguments of an anonymous type and a tuple are the types of their members. Not the rows of a group, which an
        // operator of its own reads (`g.Count() > 1`).
        private void TakeWhole(Type type)
        {
            if (_takenWhole.Add(type) && type.IsGenericType && !typeof(IEnumerable).IsAssignableFrom(type))
            {
                foreach (var argument in type.GetGenericArguments())
                    TakeWhole(argument);
            }
        }

        private static bool FollowsSetOperation(Expression source)
            => source is MethodCallExpression { Arguments.Count: > 0 } call && typeof(IQueryable).IsAssignableFrom(call.Arguments[0].Type)
               && (SetOperations.Contains(call.Method.Name)
                   || !RowOperators.Contains(call.Method.Name) && call.Method.Name != nameof(Queryable.GroupBy) && FollowsSetOperation(call.Arguments[0]));

        // A tuple is known to hold its arguments, and a type of the core library, such as a date, is a value of its own.
        internal static bool IsRowType(Type type, IReadOnlyModel model)
            => type.Assembly != typeof(object).Assembly && !typeof(ITuple).IsAssignableFrom(type) && !model.FindEntityTypes(type).Any();

        // Null unless each parameter is for a member of its own.
        internal static MemberInfo[]? MatchMembers(ConstructorInfo constructor)
        {
            var parameters = constructor.GetParameters();
            var members = parameters.Select(p => MatchMember(constructor.DeclaringType!, p)).OfType<MemberInfo>().Distinct().ToArray();
            return members.Length == parameters.Length ? members : null;
        }

        private static MemberInfo? MatchMember(Type type, ParameterInfo parameter)
        {
            var matches = type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => string.Equals(m.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)
                            && (m is PropertyInfo { GetMethod.IsPublic: true } property && property.PropertyType == parameter.ParameterType
                                || m is FieldInfo field && field.FieldType == parameter.ParameterType))
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        // Finds the types of the values that an operator uses: of which it reads a member, and which it takes whole. Not only the row of the operator, which
        // can have a constructed row in it (`Select(r => new { R = r }).OrderBy(x => x.R)`). It doesn't matter that most are the types of other values.
        private sealed class RowReader(RowTypeFinder finder) : ExpressionVisitor
        {
            public override Expression? Visit(Expression? node)
            {
                if (node is not null and not LambdaExpression && node.NodeType != ExpressionType.Quote)
                    finder.TakeWhole(node.Type);

                return base.Visit(node);
            }

            protected override Expression VisitMember(MemberExpression node)
            {
                if (node.Expression is null)
                    return node;

                finder._read.Add(node.Expression.Type);
                // The value that the member is read from isn't used itself, but one that it is read from in turn can be computed.
                base.Visit(node.Expression);
                return node;
            }
        }
    }
}
