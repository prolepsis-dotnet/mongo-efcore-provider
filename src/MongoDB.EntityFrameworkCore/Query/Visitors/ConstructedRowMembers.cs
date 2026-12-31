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
/// constructor parameter by name holds its argument. Also inside another object: <c>Select(o => new { R = new Row(o.Name) })</c>.
/// </summary>
/// <remarks>
/// Only for a type that a set operation takes, of which an operator reads a member, or that is inside another object. Any other query doesn't need the
/// convention: the constructor runs over the results. So it does for a last <c>Select</c> over a <c>Distinct</c>. An operator that takes the row itself
/// (<c>OrderBy(r => r)</c>, <c>r == other</c>) needs to know how the type compares, so its rows stay as they are, and are refused. Runs before navigation
/// expansion, which composes the selectors.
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

    // These, or `Count`, at the end of a query don't read the values either.
    private static readonly HashSet<string> ValueFreeOperators =
    [
        nameof(Queryable.Skip), nameof(Queryable.Take), nameof(Queryable.First), nameof(Queryable.FirstOrDefault), nameof(Queryable.Single),
        nameof(Queryable.SingleOrDefault), nameof(Queryable.Last), nameof(Queryable.LastOrDefault), nameof(Queryable.Any), nameof(Queryable.Count),
        nameof(Queryable.LongCount)
    ];

    // These read the values of a `Select` before them, unless they have a selector of their own: `Max(x => x.Year)`.
    private static readonly HashSet<string> ValueOperators =
    [
        nameof(Queryable.Max), nameof(Queryable.Min), nameof(Queryable.Sum), nameof(Queryable.Average), nameof(Queryable.Contains), nameof(Queryable.Distinct)
    ];

    private readonly Dictionary<Type, IReadOnlyDictionary<ConstructorInfo, MemberInfo[]>> _rowTypes;

    private ConstructedRowMembers(Dictionary<Type, IReadOnlyDictionary<ConstructorInfo, MemberInfo[]>> rowTypes)
        => _rowTypes = rowTypes;

    public static Expression Add(Expression query, IReadOnlyModel model)
    {
        var finder = new RowTypeFinder(model);
        finder.Find(query);
        var rowTypes = finder.RowTypes;
        return rowTypes.Count == 0 ? query : new ConstructedRowMembers(rowTypes).Visit(query);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = (MethodCallExpression)base.VisitMethodCall(node);
        if (RowSelector(visited) is not { } selector)
            return visited;

        var body = AddMembers(selector.Body);
        return body == selector.Body
            ? visited
            : visited.Update(
                null, [.. visited.Arguments.SkipLast(1), Expression.Quote(Expression.Lambda(selector.Type, body, selector.Parameters))]);
    }

    // To the row, and to the objects that it is made of.
    private Expression AddMembers(Expression value)
    {
        switch (value)
        {
            case MethodCallExpression when TryGetTupleConstruction(value) is { } tuple && _rowTypes.ContainsKey(tuple.Type):
                return AddMembers(tuple);

            case NewExpression { Constructor: { } constructor } row:
                var arguments = row.Arguments.Select(AddMembers).ToList();
                return row.Members is null && _rowTypes.TryGetValue(row.Type, out var constructors)
                    ? Expression.New(constructor, arguments, constructors[constructor])
                    : row.Update(arguments);

            case MemberInitExpression row:
                return row.Update(
                    row.NewExpression,
                    row.Bindings.Select(b => b is MemberAssignment assignment ? assignment.Update(AddMembers(assignment.Expression)) : b));

            default:
                return value;
        }
    }

    // `Tuple.Create(a, b)` and `ValueTuple.Create(a, b)`.
    private static NewExpression? TryGetTupleConstruction(Expression value)
        => value is MethodCallExpression { Object: null, Method.Name: nameof(Tuple.Create), Arguments: { Count: > 0 and <= 7 } arguments } call
           && (call.Method.DeclaringType == typeof(Tuple) || call.Method.DeclaringType == typeof(ValueTuple))
           && call.Type.GetConstructors() is [var constructor]
            ? Expression.New(constructor, arguments)
            : null;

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

        // The types of the objects that a type is made of, where a selector makes both.
        private readonly Dictionary<Type, HashSet<Type>> _inside = [];

        // A last `Select` over a `Distinct`: the rows are there, and the constructor makes them before the selector reads them.
        private Expression? _readByShaper;

        // A type of which one constructor doesn't match is left alone: its rows would be read in two ways.
        public Dictionary<Type, IReadOnlyDictionary<ConstructorInfo, MemberInfo[]>> RowTypes
        {
            get
            {
                // Comparing an object compares what it is made of.
                var whole = new Queue<Type>(_takenWhole);
                while (whole.TryDequeue(out var type))
                {
                    foreach (var part in _inside.GetValueOrDefault(type, []).Where(_takenWhole.Add))
                        whole.Enqueue(part);
                }

                return _constructors
                    .Where(t => _read.Contains(t.Key) && !_takenWhole.Contains(t.Key) && t.Value.Values.All(m => m is not null))
                    .ToDictionary(
                        t => t.Key, IReadOnlyDictionary<ConstructorInfo, MemberInfo[]> (t) => t.Value.ToDictionary(c => c.Key, c => c.Value!));
            }
        }

        public void Find(Expression query)
        {
            var last = query;
            while (last is MethodCallExpression { Arguments: [var source, ..] } call && ValueFreeOperators.Contains(call.Method.Name)
                   && call.Arguments.All(a => a.NodeType != ExpressionType.Quote))
                last = source;

            if (last is MethodCallExpression { Method.Name: nameof(Queryable.Select), Arguments: [MethodCallExpression { Method.Name: nameof(Queryable.Distinct) }, _] })
                _readByShaper = last;

            Visit(query);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (RowSelector(node) is { } selector)
                FindConstructions(selector.Body, outer: null);

            // `Sum()` and `Average()` are not generic.
            if (node.Method.DeclaringType == typeof(Queryable) && ReadsValues(node))
            {
                foreach (var source in node.Arguments)
                    TakeRowsBeforeSelectWhole(source);
            }

            // Of a query, or of the rows of a group: `g.Max()`.
            if ((node.Method.DeclaringType == typeof(Queryable) || node.Method.DeclaringType == typeof(Enumerable)) && node.Method.IsGenericMethod)
                FindReads(node);

            return base.VisitMethodCall(node);
        }

        private void FindConstructions(Expression value, Type? outer)
        {
            switch (TryGetTupleConstruction(value) ?? value)
            {
                case NewExpression row:
                    AddInside(outer, row.Type);
                    if (row is { Constructor: { } constructor, Members: null } && IsRowType(row.Type, model))
                    {
                        AddConstructor(constructor, MatchMembers(constructor));
                        // The objects around it are translated as a whole, and this one with them.
                        if (outer is not null)
                        {
                            _read.Add(row.Type);
                            _read.Add(outer);
                        }
                    }

                    foreach (var argument in row.Arguments)
                        FindConstructions(argument, row.Type);
                    break;

                case MemberInitExpression row:
                    AddInside(outer, row.Type);
                    // Its arguments are not translated with its initializers.
                    if (row.NewExpression is { Constructor: { } initialized, Arguments.Count: > 0 })
                        AddConstructor(initialized, null);

                    foreach (var assignment in row.Bindings.OfType<MemberAssignment>())
                        FindConstructions(assignment.Expression, row.Type);
                    break;
            }
        }

        private void AddConstructor(ConstructorInfo constructor, MemberInfo[]? members)
        {
            if (!_constructors.TryGetValue(constructor.DeclaringType!, out var constructors))
                _constructors.Add(constructor.DeclaringType!, constructors = []);

            // One that doesn't match stays so.
            if (members is null || !constructors.ContainsKey(constructor))
                constructors[constructor] = members;
        }

        private void AddInside(Type? outer, Type type)
        {
            if (outer is null)
                return;

            if (!_inside.TryGetValue(outer, out var parts))
                _inside.Add(outer, parts = []);

            parts.Add(type);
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
                if (call.Method.Name != nameof(Queryable.Select) && FollowsSetOperation(call.Arguments[0]))
                    _takenWhole.Add(rowType);

                if (call != _readByShaper)
                {
                    var reader = new MemberReader(this);
                    var lambdas = call.Arguments.Where(a => a.NodeType == ExpressionType.Quote).Select(a => a.UnwrapLambdaFromQuote()).ToList();
                    foreach (var lambda in lambdas)
                        reader.Visit(lambda.Body);

                    // The keys of a join are compared.
                    if (call.Method.Name.EndsWith(nameof(Queryable.Join), StringComparison.Ordinal))
                    {
                        foreach (var key in lambdas.SkipLast(1))
                            TakeWhole(key.Body.Type);
                    }
                }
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

        private static bool ReadsValues(MethodCallExpression call)
            => SetOperations.Contains(call.Method.Name)
               || RowOperators.Contains(call.Method.Name) && call.Method.Name != nameof(Queryable.Select)
               || ValueOperators.Contains(call.Method.Name) && call.Arguments.All(a => a.NodeType != ExpressionType.Quote);

        // The rows of a set operation of which a `Select` makes the values. Such a query isn't translated for rows with members, in any mode, and the driver can
        // do it for these: `rows.Concat(others).Select(r => r.Year).Max()`.
        private void TakeRowsBeforeSelectWhole(Expression values)
        {
            while (values is MethodCallExpression { Arguments.Count: > 0 } call && typeof(IQueryable).IsAssignableFrom(call.Arguments[0].Type)
                   && !SetOperations.Contains(call.Method.Name) && call.Method.Name != nameof(Queryable.GroupBy))
            {
                if (call.Method.Name == nameof(Queryable.Select))
                {
                    if (FollowsSetOperation(call.Arguments[0]))
                        _takenWhole.Add(call.Method.GetGenericArguments()[0]);
                }
                else if (RowOperators.Contains(call.Method.Name))
                {
                    return;
                }

                values = call.Arguments[0];
            }
        }

        private static bool FollowsSetOperation(Expression source)
            => source is MethodCallExpression { Arguments.Count: > 0 } call && typeof(IQueryable).IsAssignableFrom(call.Arguments[0].Type)
               && (SetOperations.Contains(call.Method.Name)
                   || !RowOperators.Contains(call.Method.Name) && call.Method.Name != nameof(Queryable.GroupBy) && FollowsSetOperation(call.Arguments[0]));

        // A type of the core library, such as a date, is a value of its own, except a tuple.
        internal static bool IsRowType(Type type, IReadOnlyModel model)
            => typeof(ITuple).IsAssignableFrom(type) || type.Assembly != typeof(object).Assembly && !model.FindEntityTypes(type).Any();

        // Null unless there are parameters, and each is for a member of its own.
        internal static MemberInfo[]? MatchMembers(ConstructorInfo constructor)
        {
            var parameters = constructor.GetParameters();
            if (parameters.Length == 0)
                return null;

            var members = parameters.Select(p => MatchMember(constructor.DeclaringType!, p)).OfType<MemberInfo>().Distinct().ToArray();
            return members.Length == parameters.Length ? members : null;
        }

        internal static MemberInfo? MatchMember(Type type, ParameterInfo parameter)
        {
            var matches = type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => string.Equals(m.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)
                            && (m is PropertyInfo { GetMethod.IsPublic: true } property && property.PropertyType == parameter.ParameterType
                                || m is FieldInfo field && field.FieldType == parameter.ParameterType))
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        // Finds the types of which a selector reads a member, and which it compares. What else it takes whole goes into its result as it is.
        private sealed class MemberReader(RowTypeFinder finder) : ExpressionVisitor
        {
            protected override Expression VisitBinary(BinaryExpression node)
            {
                // Also with null: such a test is left of a row that can be missing (ConstructedRowNullCheckRemover), and its members would all be null then.
                if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual)
                {
                    finder.TakeWhole(node.Left.RemoveConvert().Type);
                    finder.TakeWhole(node.Right.RemoveConvert().Type);
                }

                return base.VisitBinary(node);
            }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (node.Method.Name is nameof(Equals) or nameof(ReferenceEquals) or nameof(Queryable.Contains) or nameof(IComparable.CompareTo) or "Compare")
                {
                    foreach (var compared in node.Arguments.Prepend(node.Object).OfType<Expression>())
                        finder.TakeWhole(compared.RemoveConvert().Type);
                }

                return base.VisitMethodCall(node);
            }

            protected override Expression VisitMember(MemberExpression node)
            {
                if (node.Expression is not null)
                    finder._read.Add(node.Expression.Type);

                return base.VisitMember(node);
            }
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
