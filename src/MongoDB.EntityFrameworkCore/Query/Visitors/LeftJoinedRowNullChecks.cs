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
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Makes a test for null of the row that a left join gives (<c>c == null</c>) one of the joined document's key, where the inner side of the join is a projection.
/// </summary>
/// <remarks>
/// Navigation expansion puts the projection behind the join, so the test arrives as <c>new { c.Id, c.Name } == null</c>, which is never true, and which document the row
/// is of can't be told any more: a member can be read through a navigation. So <see cref="MarkRows"/> marks every argument of the row with the key before the expansion,
/// and <see cref="Resolve"/> uses the marks after it, and removes them.
/// </remarks>
internal sealed class LeftJoinedRowNullChecks(IModel model)
{
    private const int Copy = -1;

    private static readonly MethodInfo MarkMethod = typeof(LeftJoinedRowNullChecks).GetMethod(nameof(Mark), BindingFlags.NonPublic | BindingFlags.Static)!;

    // Rows of which the document isn't known.
    private readonly HashSet<Type> _unmarked = [];

    // For each number that a mark has: the type of the row, and how many marks it has.
    private readonly List<(Type Type, int Marks)> _rows = [];

    private bool _stopped;

    // An argument of a row: the row it was written for, its place there, and the key of the document that the row is of.
    private static TValue Mark<TKey, TValue>(int row, int index, TKey key, TValue value)
        => throw new InvalidOperationException("Only for the translation of a query.");

    /// <summary>After <see cref="QueryTranslationPreprocessor.NormalizeQueryableMethod"/>, which makes a left join of a <c>GroupJoin</c> with a <c>DefaultIfEmpty</c>.</summary>
    public Expression MarkRows(Expression query)
    {
        if (_stopped)
            return query;

        var marked = new Marker(this).Visit(query);
        return _rows.Count == 0 ? marked : new CopyMarker(_rows.Select(r => r.Type).ToHashSet()).Visit(marked);
    }

    /// <summary>Makes <see cref="MarkRows"/> leave the query as it is. False if there are no marks.</summary>
    public bool StopMarking()
        => _stopped = _rows.Count > 0;

    /// <summary>After navigation expansion. With <paramref name="addMissingRows"/>, a row in the result is null where there is no document; the driver can't translate that.</summary>
    public Expression Resolve(Expression query, bool addMissingRows)
    {
        if (_rows.Count == 0 && _unmarked.Count == 0)
            return query;

        var resolver = new Resolver(_rows, _unmarked);
        return resolver.Visit(addMissingRows ? resolver.AddMissingRows(query) : query);
    }

    private sealed class Marker(LeftJoinedRowNullChecks owner) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var visited = (MethodCallExpression)base.VisitMethodCall(node);
            var side = visited.Method.Name switch
            {
                "LeftJoin" => 1,
                "RightJoin" => 0,
                _ => -1
            };
            if (side < 0
                || visited.Arguments.Count < 5
                || visited.Method.DeclaringType is not { Namespace: "System.Linq" or "Microsoft.EntityFrameworkCore.Internal" })
                return visited;

            var arguments = visited.Arguments.ToArray();
            arguments[side] = owner.MarkSource(arguments[side], out _);
            return visited.Update(visited.Object, arguments);
        }
    }

    // Another row of the same type can be made of the same members (`new { c.Id, c.Name }`), and is never null. After the expansion it would look the same.
    private sealed class CopyMarker(HashSet<Type> types) : ExpressionVisitor
    {
        protected override Expression VisitNew(NewExpression node)
        {
            var visited = (NewExpression)base.VisitNew(node);
            return types.Contains(node.Type) ? visited.Update(MarkFirst(visited.Arguments)) : visited;
        }

        protected override Expression VisitMemberInit(MemberInitExpression node)
        {
            var visited = (MemberInitExpression)base.VisitMemberInit(node);
            if (!types.Contains(node.Type) || visited.NewExpression.Arguments.Any(IsMark))
                return visited;

            var values = MarkFirst(visited.Bindings.Select(b => (b as MemberAssignment)?.Expression).ToList());
            return visited.Update(visited.NewExpression, visited.Bindings.Select((b, i) => b is MemberAssignment assignment ? assignment.Update(values[i]!) : b));
        }

        private static IReadOnlyList<T> MarkFirst<T>(IReadOnlyList<T> values) where T : Expression?
        {
            var first = values.ToList().FindIndex(v => v is not null && IsScalar(v.Type));
            if (first < 0 || values.Any(v => v is not null && IsMark(v)))
                return values;

            var marked = values.ToArray();
            marked[first] = (T)(Expression)MarkValue(Copy, first, Expression.Constant(null, typeof(object)), marked[first]!);
            return marked;
        }
    }

    // The operators that keep the rows are passed, down to the Select that makes them. `keyMember` is a member of the row that has a mark.
    private Expression MarkSource(Expression source, out MemberInfo? keyMember)
    {
        keyMember = null;
        if (source is not MethodCallExpression { Arguments: [var previous, ..] } call)
            return Unmarked();

        if (KeepsRows(call.Method))
        {
            var marked = MarkSource(previous, out keyMember);
            return marked == previous ? source : call.Update(null, [marked, ..call.Arguments.Skip(1)]);
        }

        if (call.Method.DeclaringType != typeof(Queryable)
            || call.Method.Name != nameof(Queryable.Select)
            || call.Arguments[1].UnwrapLambdaFromQuote() is not { Parameters: [var parameter], Body: NewExpression or MemberInitExpression } selector)
            return Unmarked();

        Expression key;
        if (FindEntityType(previous) is { } entityType)
        {
            if (entityType.ClrType != parameter.Type || entityType.FindPrimaryKey()?.Properties[0] is not { } property)
                return Unmarked();

            key = KeyOf(parameter, property);
        }
        else
        {
            // A row of another Select, whose marks have the key: Resolve finds it there.
            previous = MarkSource(previous, out var previousMember);
            if (previousMember is null)
                return Unmarked();

            key = Expression.MakeMemberAccess(parameter, previousMember);
        }

        var marker = new ArgumentMarker(_rows.Count, key);
        var row = marker.MarkRow(selector.Body);
        if (marker.Count == 0)
            return Unmarked();

        keyMember = marker.FirstMember;
        _rows.Add((row.Type, marker.Count));
        return call.Update(null, [previous, Expression.Quote(Expression.Lambda(selector.Type, row, selector.Parameters))]);

        Expression Unmarked()
        {
            if (source.Type.TryGetItemType() is { } rowType && !IsScalar(rowType) && !model.FindEntityTypes(rowType).Any())
                _unmarked.Add(rowType);
            return source;
        }
    }

    private static bool KeepsRows(MethodInfo method)
        => OfTypeBeforeJoinRewriter.IsQueryOption(method)
           || method.DeclaringType == typeof(Queryable)
           && method.Name is nameof(Queryable.Where) or nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy)
               or nameof(Queryable.ThenByDescending) or nameof(Queryable.Skip) or nameof(Queryable.Take);

    private IEntityType? FindEntityType(Expression source)
    {
        while (true)
        {
            switch (source)
            {
                case EntityQueryRootExpression root:
                    return model.FindEntityType(root.EntityType.Name) ?? root.EntityType;
                case MethodCallExpression { Arguments: [var previous, ..] } call
                    when KeepsRows(call.Method)
                         || call.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
                         || call.Method.DeclaringType == typeof(Queryable) && call.Method.Name == nameof(Queryable.Distinct):
                    source = previous;
                    break;
                default:
                    return null;
            }
        }
    }

    // As navigation expansion writes the test of an entity.
    private static Expression KeyOf(Expression entity, IReadOnlyProperty key)
    {
        var type = key.ClrType.IsValueType && !key.ClrType.IsNullableValueType() ? typeof(Nullable<>).MakeGenericType(key.ClrType) : key.ClrType;
        return Expression.Call(typeof(EF), nameof(EF.Property), [type], entity, Expression.Constant(key.Name));
    }

    private static MethodCallExpression MarkValue(int row, int index, Expression key, Expression value)
        => Expression.Call(MarkMethod.MakeGenericMethod(key.Type, value.Type), Expression.Constant(row), Expression.Constant(index), key, value);

    private static bool IsMark(Expression node)
        => node is MethodCallExpression { Method.IsGenericMethod: true } call && call.Method.GetGenericMethodDefinition() == MarkMethod;

    // Navigation expansion has to see that an argument is an entity or a collection, and take a member of a tuple from its construction, so only these get a mark.
    private static bool IsScalar(Type type)
        => type.UnwrapNullableType() is var unwrapped
           && !typeof(ITuple).IsAssignableFrom(unwrapped)
           && (unwrapped.IsPrimitive || unwrapped.IsEnum || unwrapped.IsValueType && unwrapped.Namespace is "System" or "MongoDB.Bson" || unwrapped == typeof(string));

    private sealed class ArgumentMarker(int row, Expression key)
    {
        public int Count { get; private set; }

        public MemberInfo? FirstMember { get; private set; }

        public Expression MarkRow(Expression body)
            => body switch
            {
                NewExpression construction => MarkNew(construction),
                MemberInitExpression initialized => initialized.Update(
                    MarkNew(initialized.NewExpression),
                    initialized.Bindings.Select((b, i) => b is MemberAssignment assignment
                        ? assignment.Update(MarkArgument(assignment.Expression, initialized.NewExpression.Arguments.Count + i, b.Member))
                        : b)),
                _ => body
            };

        private NewExpression MarkNew(NewExpression construction)
            => construction.Update(construction.Arguments.Select((a, i) => MarkArgument(a, i, construction.Members?[i])));

        private Expression MarkArgument(Expression argument, int index, MemberInfo? member)
        {
            if (!IsScalar(argument.Type))
                return argument;

            Count++;
            FirstMember ??= member;
            return MarkValue(row, index, key, argument);
        }
    }

    private sealed class Resolver(List<(Type Type, int Marks)> rows, HashSet<Type> unmarked) : ExpressionVisitor
    {
        // Only in the result of the query: other operators translate the row without a condition.
        public Expression AddMissingRows(Expression query)
        {
            if (query is not MethodCallExpression { Arguments: [var source, ..] } call || call.Method.DeclaringType != typeof(Queryable))
                return query;

            if (call.Method.Name == nameof(Queryable.Select))
            {
                var selector = call.Arguments[1].UnwrapLambdaFromQuote();
                var body = AddMissing(selector.Body);
                return body == selector.Body ? query : call.Update(null, [source, Expression.Quote(Expression.Lambda(selector.Type, body, selector.Parameters))]);
            }

            return call.Method.Name is nameof(Queryable.First) or nameof(Queryable.FirstOrDefault) or nameof(Queryable.Single) or nameof(Queryable.SingleOrDefault)
                       or nameof(Queryable.Last) or nameof(Queryable.LastOrDefault)
                   && call.Arguments.Count == 1
                   && AddMissingRows(source) is var added && added != source ? call.Update(null, [added]) : query;
        }

        private Expression AddMissing(Expression value)
        {
            Expression row;
            switch (value)
            {
                case NewExpression construction:
                    row = construction.Update(construction.Arguments.Select(AddMissing));
                    break;
                case MemberInitExpression initialized:
                    row = initialized.Update(
                        initialized.NewExpression,
                        initialized.Bindings.Select(b => b is MemberAssignment assignment ? assignment.Update(AddMissing(assignment.Expression)) : b));
                    break;
                default:
                    return value;
            }

            return !value.Type.IsValueType && FindKey(value) is { } key
                ? Expression.Condition(IsMissing(key), Expression.Constant(null, value.Type), row)
                : row;
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                && ConstructedRowNullCheckRemover.HasOwnOperator(node)
                && (IsRow(node.Left.Type) || IsRow(node.Right.Type)))
            {
                throw new NativeTranslationNotSupportedException(
                    "A row of a left join can't be compared with an operator that its type defines. Join the entity and compare that with null, and project afterwards.");
            }

            if (ConstructedRowNullCheckRemover.FindNullTested(node) is { } tested && IsNullRow(tested) is { } test)
            {
                var visited = Visit(test);
                return node.NodeType == ExpressionType.Equal ? visited
                    : visited is BinaryExpression { NodeType: ExpressionType.Equal } equal ? Expression.NotEqual(equal.Left, equal.Right)
                    : visited is ConstantExpression { Value: bool value } ? Expression.Constant(!value)
                    : Expression.Not(visited);
            }

            return base.VisitBinary(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
            => IsMark(node) ? Visit(node.Arguments[3]) : base.VisitMethodCall(node);

        // The test whether the value is null, if it is a row of a left join, or can be one.
        private Expression? IsNullRow(Expression value)
        {
            value = ConstructedRowNullCheckRemover.RemoveCasts(value);
            var type = value.Type;
            if (!IsRow(type))
                return null;

            // A struct has its default value where there is no document.
            if (type.IsValueType && !type.IsNullableValueType())
                return Expression.Constant(false);

            switch (value)
            {
                case NewExpression or MemberInitExpression when FindKey(value) is { } key:
                    return IsMissing(key);

                case NewExpression or MemberInitExpression when !unmarked.Contains(type):
                    return Expression.Constant(false);

                case ConstantExpression constant:
                    return Expression.Constant(constant.Value is null);

                case ConditionalExpression conditional when IsNullRow(conditional.IfTrue) is { } ifTrue && IsNullRow(conditional.IfFalse) is { } ifFalse:
                    return Expression.Condition(conditional.Test, ifTrue, ifFalse);

                case BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce when IsNullRow(coalesce.Left) is { } left && IsNullRow(coalesce.Right) is { } right:
                    return Expression.AndAlso(left, right);

                default:
                    throw new NativeTranslationNotSupportedException(
                        "A row of a left join can't be compared with null here, because it isn't known which document its projection is of. "
                        + "Join the entity and compare that with null, and project afterwards.");
            }
        }

        // The key of the document that a left join gives the row for. Another row can be made of some of the same values, so every mark has to be in its place.
        private Expression? FindKey(Expression row)
        {
            IEnumerable<Expression?> arguments = row switch
            {
                NewExpression construction => construction.Arguments,
                MemberInitExpression initialized
                    => initialized.NewExpression.Arguments.Concat(initialized.Bindings.Select(b => (b as MemberAssignment)?.Expression)),
                _ => []
            };

            var marks = arguments.Select((argument, index) => (Mark: argument is not null && IsMark(argument) ? (MethodCallExpression)argument : null, Index: index))
                .Where(m => m.Mark is not null).ToList();
            if (marks.Count == 0
                || NumberOf(marks[0].Mark!, 0) is var number && number == Copy
                || rows[number] != (row.Type, marks.Count)
                || marks.Any(m => NumberOf(m.Mark!, 0) != number || NumberOf(m.Mark!, 1) != m.Index))
                return null;

            // The key of a row of another row is a value of that, with its mark.
            var key = marks[0].Mark!.Arguments[2];
            while (IsMark(key))
                key = ((MethodCallExpression)key).Arguments[2];

            return key;

            static int NumberOf(MethodCallExpression mark, int argument)
                => (int)((ConstantExpression)mark.Arguments[argument]).Value!;
        }

        private bool IsRow(Type type)
            => unmarked.Contains(type) || rows.Any(r => r.Type == type);

        // Of the document and not of its key, as in a query over the entity: the driver takes a missing key for a value.
        private static Expression IsMissing(Expression key)
        {
            var tested = key is MethodCallExpression { Method.Name: nameof(EF.Property), Arguments: [{ Type.IsValueType: false } document, _] } ? document : key;
            return Expression.Equal(tested, Expression.Constant(null, tested.Type));
        }
    }
}
