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
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Infrastructure; // IsEFPropertyMethod()
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites a query that ends with <c>Contains(value)</c> to a filter and <c>Any()</c> if the values are computed from a list navigation, or from the list of
/// a <c>GroupJoin</c>: <c>Select(c => c.Orders.Count + 1).Contains(2)</c> becomes <c>Where(c => c.Orders.Count + 1 == 2).Any()</c>. Also for a
/// <see cref="DateTimeOffset"/> that <c>??</c> or <c>?:</c> chooses. A <c>Distinct</c> or a sort right before it makes no difference and is left out.
/// </summary>
/// <remarks>
/// Before navigation expansion, which puts a <c>Select</c> into a condition, but not into a <c>Contains</c>: the value is then a projection that has to be
/// read back from an earlier stage, which the translator refuses for most of what is computed from a list. A member of an object made by its constructor is
/// read from the constructor's argument here (<see cref="ConstructedMemberReader"/>), because navigation expansion can't. Where a condition can do less than
/// a <c>Contains</c>, the query is left as it is.
/// </remarks>
internal static class ContainsOverComputedValueRewriter
{
    /// <param name="query">The query.</param>
    /// <param name="model">The model.</param>
    /// <param name="onlyIfNative">
    /// Whether the rewritten query is only for the native translator. If that refuses it, the driver may still translate the original one.
    /// </param>
    public static Expression Rewrite(Expression query, IModel model, out bool onlyIfNative)
    {
        onlyIfNative = false;
        if (query is not MethodCallExpression { Method.IsGenericMethod: true } contains
            || contains.Method.GetGenericMethodDefinition() != QueryableMethods.Contains
            || contains.Method.GetGenericArguments() is not [var type])
        {
            return query;
        }

        var reader = new ConstructedMemberReader(model);
        var rows = WithoutDistinctOrSort(contains.Arguments[0]);
        var row = Expression.Parameter(type, "x");
        Expression value = row;
        while (IsQueryable(rows, nameof(Queryable.Select), out var select) && select.Arguments[1].UnwrapLambdaFromQuote() is { Parameters: [var selected] } selector)
        {
            value = reader.Read(value, row, selector.Body);
            row = selected;
            rows = WithoutDistinctOrSort(select.Arguments[0]);
        }

        var result = TryReadInResult(rows, row, value, model);
        if (result is not null)
        {
            rows = result;
            value = row = Expression.Parameter(type, "x");
        }

        var item = contains.Arguments[1];
        if (RowOrigin.Find(rows, row, model) is { } origin
            && origin.InOrigin(value) is var original
            && (ListReadFinder.In(original, model, origin.List) || type.UnwrapNullableType() == typeof(DateTimeOffset) && IsChosen(original))
            && (IsComparedByValue(type) || type.UnwrapNullableType() == typeof(DateTimeOffset) && IsStoredDate(original))
            && !origin.ReadsArgument && !ConstructedObjectFinder.In(original)
            && DivisionGuard.TryGuard(value, origin, out var guarded)
            && TryFilter(rows, Expression.Lambda(Expression.Equal(guarded, item), row), origin, model) is { } filtered)
        {
            onlyIfNative = result is not null || reader.ReadsArgument || reader.ReadsMember || DivisionGuard.DividesByVariable(original);
            return Expression.Call(QueryableMethods.AnyWithoutPredicate.MakeGenericMethod(row.Type), filtered);
        }

        // Without a condition the translator still can't read the member back from the object.
        onlyIfNative = result is not null || reader.ReadsArgument || reader.ReadsMember;
        return result is not null ? contains.Update(null, [result, item])
            : onlyIfNative ? contains.Update(null, [Select(rows, Expression.Lambda(value, row)), item])
            : query;

        static Expression Select(Expression source, LambdaExpression selector)
            => Expression.Call(
                QueryableMethods.Select.MakeGenericMethod(selector.Parameters[0].Type, selector.ReturnType), source, Expression.Quote(selector));
    }

    // `Join(.., (o, c) => new Row(o.Name, c.Name)).Select(r => r.Name)`: the join returns the value itself.
    private static MethodCallExpression? TryReadInResult(Expression rows, ParameterExpression row, Expression value, IModel model)
    {
        if (rows is not MethodCallExpression { Method.IsGenericMethod: true } join || join.Method.DeclaringType != typeof(Queryable)
            || !(join.Method.Name is nameof(Queryable.Join) or nameof(Queryable.GroupJoin) or "LeftJoin" or "RightJoin" && join.Arguments.Count == 5
                 || join.Method.Name == nameof(Queryable.SelectMany) && join.Arguments.Count == 3)
            || join.Arguments[^1].UnwrapLambdaFromQuote() is not { Parameters.Count: 2 } result)
        {
            return null;
        }

        var reader = new ConstructedMemberReader(model);
        var read = reader.Read(value, row, result.Body);
        return reader.ReadsArgument || reader.ReadsMember
            ? Expression.Call(
                join.Method.GetGenericMethodDefinition().MakeGenericMethod([.. join.Method.GetGenericArguments().SkipLast(1), value.Type]),
                [.. join.Arguments.SkipLast(1), Expression.Quote(Expression.Lambda(read, result.Parameters))])
            : null;
    }

    private static Expression WithoutDistinctOrSort(Expression source)
    {
        while (source is MethodCallExpression call && (IsQueryable(call, nameof(Queryable.Distinct), out _) && call.Arguments.Count == 1 || IsSort(call)))
            source = call.Arguments[0];

        return source;
    }

    private static bool IsSort(MethodCallExpression call)
        => call.Method.DeclaringType == typeof(Queryable) && call.Arguments.Count == 2
           && call.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy)
               or nameof(Queryable.ThenByDescending);

    private static bool IsQueryable(Expression node, string name, [NotNullWhen(true)] out MethodCallExpression? call)
    {
        call = node as MethodCallExpression;
        return call is { Method.IsGenericMethod: true } && call.Method.DeclaringType == typeof(Queryable) && call.Method.Name == name;
    }

    /// <summary>
    /// The rows that meet the condition, or <see langword="null"/> if the condition can't follow what comes before it.
    /// </summary>
    /// <remarks>
    /// A list can't be looked up in a condition after a reference was. So if the rows are filtered or sorted by a reference, the condition goes ahead of that,
    /// with the other filters that read a list, and an <c>OfType</c> ahead of them. Only if none of them can fail for a row that is left out otherwise. The
    /// order of the rows makes no difference, unless they are paged.
    /// </remarks>
    private static Expression? TryFilter(Expression rows, LambdaExpression condition, RowOrigin origin, IModel model)
    {
        var type = condition.Parameters[0].Type;
        List<MethodCallExpression> later = [];
        var source = rows;
        while (source is MethodCallExpression { Method.IsGenericMethod: true } call && (IsFilterOrSort(call) || OfTypeBeforeJoinRewriter.IsQueryOption(call.Method)))
        {
            later.Add(call);
            source = call.Arguments[0];
        }

        if (!OfTypeBeforeJoinRewriter.JoinFinder.HasJoin(rows, model)
            || OfTypeBeforeJoinRewriter.JoinFinder.HasJoin(source, model)
            || OfTypeBeforeJoinRewriter.JoinFinder.HasJoin(condition.Body, model))
        {
            return NarrowsJoin.In(rows, model) ? null : Where(rows, Expression.Quote(condition));
        }

        if (later.Any(call => call.Method.Name == nameof(Queryable.OfType)))
            source = Expression.Call(QueryableMethods.OfType.MakeGenericMethod(type), source);

        List<Expression> filters = [];
        List<Expression> listFilters = [Expression.Quote(condition)];
        foreach (var call in later.AsEnumerable().Reverse())
        {
            switch (call.Method.Name)
            {
                case nameof(Queryable.Where) when OfTypeBeforeJoinRewriter.TryNarrowLambda(call.Arguments[1], type) is { } filter:
                    (ListReadFinder.In(filter, model) && !OfTypeBeforeJoinRewriter.JoinFinder.HasJoin(filter, model) ? listFilters : filters).Add(filter);
                    break;
                // The last one has the type of the rows. One before it can be for a type that has fewer rows.
                case nameof(Queryable.OfType) when call.Type.GetGenericArguments()[0].IsAssignableFrom(type):
                case nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending):
                    break;
                case var _ when OfTypeBeforeJoinRewriter.IsQueryOption(call.Method):
                    source = Expression.Call(call.Method.GetGenericMethodDefinition().MakeGenericMethod(type), [source, .. call.Arguments.Skip(1)]);
                    break;
                default:
                    return null;
            }
        }

        // Also one of the other filters: the server moves those that read no reference ahead of the rest.
        var reordered = listFilters.Concat(filters).ToList();
        return reordered.Any(filter => FailureFinder.In(origin.InOrigin(filter.UnwrapLambdaFromQuote()))) ? null : reordered.Aggregate(source, Where);

        Expression Where(Expression filtered, Expression predicate)
            => Expression.Call(QueryableMethods.Where.MakeGenericMethod(type), filtered, predicate);

        static bool IsFilterOrSort(MethodCallExpression call)
            => call.Method.DeclaringType == typeof(Queryable)
               && (call.Method.Name == nameof(Queryable.Where) && call.Arguments[1].UnwrapLambdaFromQuote().Parameters.Count == 1
                   || call.Method.Name is nameof(Queryable.OfType)
                   || IsSort(call));
    }

    // Whether the server can fail on an expression, depending on the row. A division that DivisionGuard has let through is in a condition that rules out zero.
    private sealed class FailureFinder : ExpressionVisitor
    {
        private static readonly HashSet<string> StringMethods =
        [
            nameof(string.Concat), nameof(string.Contains), nameof(string.StartsWith), nameof(string.EndsWith), nameof(string.ToUpper), nameof(string.ToLower),
            nameof(string.Trim), nameof(string.IsNullOrEmpty), nameof(string.Equals)
        ];

        private bool _found;

        public static bool In(Expression expression)
        {
            var finder = new FailureFinder();
            finder.Visit(expression);
            return finder._found;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var type = node.Method.DeclaringType;
            _found |= type != typeof(Enumerable) && type != typeof(Queryable) && !node.Method.IsEFPropertyMethod()
                      && !(type == typeof(string) && StringMethods.Contains(node.Method.Name));
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitUnary(UnaryExpression node)
        {
            // A number that is converted to a type that it may not fit.
            _found |= node.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked && node.Type.UnwrapNullableType().IsPrimitive
                      && node.Operand.Type.UnwrapNullableType() is var from && !from.IsEnum && from != node.Type.UnwrapNullableType()
                      && !MongoExpressionTranslator.IsWideningNumericConvert(from, node.Type.UnwrapNullableType());
            return base.VisitUnary(node);
        }

        protected override Expression VisitConditional(ConditionalExpression node)
            => node.IfTrue is BinaryExpression { NodeType: ExpressionType.Divide or ExpressionType.Modulo } quotient
               && node.Test is BinaryExpression test && DivisionGuard.IsTested(quotient.Right, test)
                ? node.Update(Visit(node.Test), quotient.Update(Visit(quotient.Left), null, Visit(quotient.Right)), Visit(node.IfFalse))
                : base.VisitConditional(node);

        protected override Expression VisitBinary(BinaryExpression node)
        {
            _found |= node.NodeType is ExpressionType.Divide or ExpressionType.Modulo && !DivisionGuard.IsNeverZero(node.Right);
            return base.VisitBinary(node);
        }
    }

    // `==` means the same as Contains for these.
    private static bool IsComparedByValue(Type type)
    {
        type = type.UnwrapNullableType();
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid)
               || type == typeof(DateTime) || type == typeof(TimeSpan) || type == typeof(DateOnly) || type == typeof(TimeOnly);
    }

    private static bool IsChosen(Expression value)
        => value.RemoveConvert() is ConditionalExpression or BinaryExpression { NodeType: ExpressionType.Coalesce };

    // Whether a DateTimeOffset is one that is stored, or known before the query runs. It is then compared by its instant. Of the values of a list only
    // `FirstOrDefault` is translated. For `Min`, `First` and others the driver LINQ fallback would compare the stored documents, where the same instant can
    // have another offset. Allow one here once it is translated.
    private static bool IsStoredDate(Expression value)
        => value.RemoveConvert() switch
        {
            ConditionalExpression conditional => IsStoredDate(conditional.IfTrue) && IsStoredDate(conditional.IfFalse),
            BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce => IsStoredDate(coalesce.Left) && IsStoredDate(coalesce.Right),
            MemberExpression { Expression: { } owner } => owner.Type.UnwrapNullableType() != typeof(DateTimeOffset) || IsStoredDate(owner),
            MethodCallExpression { Method.Name: nameof(Queryable.FirstOrDefault) } first
                when first.Method.DeclaringType == typeof(Enumerable) || first.Method.DeclaringType == typeof(Queryable) => true,
            var other => RuntimeClock.IsClosed(other)
        };

    /// <summary>
    /// What the rows of a query are made from: the row of the first operator that can be followed back to, and the conditions that hold for it.
    /// </summary>
    private sealed class RowOrigin(ParameterExpression row, ConstructedMemberReader reader)
    {
        private readonly ParameterExpression _row = row;
        private Expression _value = row;

        /// <summary>The row that <see cref="InOrigin(Expression)"/> reads.</summary>
        public ParameterExpression Row { get; private set; } = row;

        /// <summary>The list that a <c>GroupJoin</c> adds to it.</summary>
        public ParameterExpression? List { get; private set; }

        /// <summary>Whether a member is read from an object that its constructor made before another operator, which reads the object.</summary>
        public bool ReadsArgument => reader.ReadsArgument;

        public List<Expression> Filters { get; private set; } = [];

        /// <summary>Whether there can be rows that the query leaves out.</summary>
        public bool LeavesOutRows { get; private set; }

        public Expression InOrigin(Expression value)
            => reader.Read(value, _row, _value);

        /// <summary>The body of a lambda over the rows.</summary>
        public Expression InOrigin(LambdaExpression lambda)
            => InOrigin(ReplacingExpressionVisitor.Replace(lambda.Parameters[0], _row, lambda.Body));

        // Null after a join: a list can't be looked up then, in a condition or in a projection.
        public static RowOrigin? Find(Expression source, ParameterExpression row, IModel model)
        {
            var origin = new RowOrigin(row, new ConstructedMemberReader(model));
            while (source is MethodCallExpression { Method.IsGenericMethod: true } call)
            {
                if (OfTypeBeforeJoinRewriter.IsQueryOption(call.Method))
                {
                    source = call.Arguments[0];
                    continue;
                }

                switch (call.Method.DeclaringType == typeof(Queryable) ? call.Method.Name : null)
                {
                    case nameof(Queryable.Select) when call.Arguments[1].UnwrapLambdaFromQuote() is { Parameters: [var selected] } selector:
                        origin.Continue(selector.Body);
                        origin.Row = selected;
                        break;

                    case nameof(Queryable.GroupJoin) when origin.List is null && call.Arguments.Count == 5:
                        var joined = call.Arguments[4].UnwrapLambdaFromQuote();
                        origin.Continue(joined.Body);
                        origin.Row = joined.Parameters[0];
                        origin.List = joined.Parameters[1];
                        break;

                    case nameof(Queryable.Where):
                        origin.LeavesOutRows = true;
                        if (call.Arguments[1].UnwrapLambdaFromQuote() is { Parameters: [var tested] } filter)
                            origin.Filters.Add(ReplacingExpressionVisitor.Replace(tested, origin.Row, filter.Body));
                        break;

                    case nameof(Queryable.Skip) or nameof(Queryable.Take):
                        origin.LeavesOutRows = true;
                        break;

                    case nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending):
                        break;

                    case nameof(Queryable.Join) or "LeftJoin" or "RightJoin":
                        return null;

                    default:
                        origin.LeavesOutRows = true;
                        return origin;
                }

                source = call.Arguments[0];
            }

            origin.LeavesOutRows |= source is not EntityQueryRootExpression { EntityType: { } entityType }
                                    || OfTypeBeforeJoinRewriter.JoinFinder.GetQueryFilters(entityType.GetRootType()).Any();
            return origin;
        }

        private void Continue(Expression selected)
        {
            _value = reader.Read(_value, Row, selected);
            Filters = [.. Filters.Select(filter => reader.Read(filter, Row, selected))];
        }
    }

    /// <summary>
    /// Reads a member of a constructed object from what the member was made from: <c>new { c.Name, N = c.Orders.Count }.N</c> and
    /// <c>new Tuple&lt;string, int&gt;(c.Name, c.Orders.Count).Item2</c> are <c>c.Orders.Count</c>. A member of a record or another class holds the argument for
    /// the parameter with its name, as in <see cref="ConstructedRowMembers"/>.
    /// </summary>
    internal sealed class ConstructedMemberReader(IModel model) : ExpressionVisitor
    {
        /// <summary>Whether a member was read from the argument of a constructor, which navigation expansion doesn't do.</summary>
        public bool ReadsArgument { get; private set; }

        /// <summary>
        /// Whether one was read that <see cref="ConstructedRowMembers"/> gave its members. Navigation expansion does the same for it, but not over a <c>Distinct</c>.
        /// </summary>
        public bool ReadsMember { get; private set; }

        private ParameterExpression? _row;
        private Expression? _selected;

        // Not with EF's ReplacingExpressionVisitor: that reads the member of a construction itself, and nothing says then that it was an argument.
        public Expression Read(Expression value, ParameterExpression row, Expression selected)
        {
            (_row, _selected) = (row, selected);
            return Visit(value);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node != _row)
                return node;

            _row = null;
            var selected = Visit(_selected!);
            _row = node;
            return selected;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var visited = base.VisitMethodCall(node);
            return visited is MethodCallExpression call && call.TryGetEFPropertyArguments(out var instance, out var name)
                   && FindMember(instance, m => m.Name == name) is { } value && value.Type == call.Type
                ? value
                : visited;
        }

        /// <summary>
        /// Whether <paramref name="read"/> is the member that was given a value. One of an interface, or one that a derived class hides, can have its name and
        /// another value: <c>((ICounted)r).Count</c>.
        /// </summary>
        public static bool IsSameMember(MemberInfo given, MemberInfo read)
            => given.Name == read.Name && given.DeclaringType == read.DeclaringType;

        // What a member was given, in an initializer or an anonymous type.
        private Expression? FindMember(Expression? instance, Func<MemberInfo, bool> isMember)
        {
            while (instance is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } cast)
                instance = cast.Operand;

            if (instance is MemberInitExpression { Bindings: var bindings }
                && bindings.OfType<MemberAssignment>().FirstOrDefault(b => isMember(b.Member)) is { } assignment)
            {
                return assignment.Expression;
            }

            var construction = instance is MemberInitExpression init ? init.NewExpression : instance as NewExpression;
            for (var i = 0; i < construction?.Members?.Count; i++)
            {
                if (isMember(construction.Members[i]))
                {
                    ReadsMember |= !MongoElementSelectorRewriter.IsAnonymousType(construction.Type);
                    return construction.Arguments[i];
                }
            }

            return null;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            var instance = Visit(node.Expression);
            if (FindMember(instance, m => IsSameMember(m, node.Member)) is { } value)
                return value;

            if (FindArgument(instance, node.Member) is not { } argument)
                return node.Update(instance);

            ReadsArgument = true;
            return argument;
        }

        private Expression? FindArgument(Expression? instance, MemberInfo member)
        {
            IReadOnlyList<Expression> arguments;
            switch (instance)
            {
                case NewExpression { Members: null, Constructor: { } constructor } construction when !typeof(ITuple).IsAssignableFrom(construction.Type):
                    var members = ConstructedRowMembers.RowTypeFinder.IsRowType(construction.Type, model)
                        ? ConstructedRowMembers.RowTypeFinder.MatchMembers(constructor)
                        : null;
                    return members is not null && Array.FindIndex(members, m => IsSameMember(m, member)) is >= 0 and var position
                        ? construction.Arguments[position]
                        : null;
                case NewExpression tuple when typeof(ITuple).IsAssignableFrom(tuple.Type):
                    arguments = tuple.Arguments;
                    break;
                case MethodCallExpression { Object: null, Method.Name: nameof(Tuple.Create) } create
                    when create.Method.DeclaringType == typeof(Tuple) || create.Method.DeclaringType == typeof(ValueTuple):
                    arguments = create.Arguments;
                    break;
                default:
                    return null;
            }

            // Item1 to Item7. The eighth argument of a constructor is a tuple with the rest.
            return member.Name is ['I', 't', 'e', 'm', >= '1' and <= '7' and var digit] && digit - '1' < arguments.Count ? arguments[digit - '1'] : null;
        }
    }

    private sealed class ListReadFinder(IModel model, ParameterExpression? list) : ExpressionVisitor
    {
        private bool _found;

        public static bool In(Expression value, IModel model, ParameterExpression? list = null)
        {
            var finder = new ListReadFinder(model, list);
            finder.Visit(value);
            return finder._found;
        }

        public override Expression? Visit(Expression? node)
            => _found ? node : base.Visit(node);

        protected override Expression VisitParameter(ParameterExpression node)
        {
            _found |= node == list;
            return node;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            _found |= node.Expression is { } owner && IsList(owner.Type, node.Member.Name);
            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            _found |= node.Method.IsEFPropertyMethod() && node.Arguments is [var owner, ConstantExpression { Value: string name }]
                      && IsList(owner.RemoveConvert().Type, name);
            return base.VisitMethodCall(node);
        }

        private bool IsList(Type owner, string name)
            => model.FindEntityTypes(owner).Any(type => type.FindNavigation(name) is { IsCollection: true });
    }

    // An object that is made for each row, and used as a whole or by a member that isn't known.
    private sealed class ConstructedObjectFinder : ExpressionVisitor
    {
        private bool _found;

        public static bool In(Expression value)
        {
            var finder = new ConstructedObjectFinder();
            finder.Visit(value);
            return finder._found;
        }

        public override Expression? Visit(Expression? node)
        {
            _found |= node is NewExpression or MemberInitExpression && !IsComparedByValue(node.Type) && node.Type != typeof(DateTimeOffset)
                      || node is not null && typeof(ITuple).IsAssignableFrom(node.Type);
            return _found ? node : base.Visit(node);
        }
    }

    /// <summary>
    /// Whether a <c>Distinct</c> or <c>OfType</c> runs over the rows of a join, also of one for a reference. No condition can follow it.
    /// </summary>
    private sealed class NarrowsJoin(IModel model) : ExpressionVisitor
    {
        private bool _found;

        public static bool In(Expression source, IModel model)
        {
            var finder = new NarrowsJoin(model);
            finder.Visit(source);
            return finder._found;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            _found |= node.Method.DeclaringType == typeof(Queryable)
                      && (node.Method.Name is nameof(Queryable.OfType) or nameof(Queryable.Distinct))
                      && OfTypeBeforeJoinRewriter.JoinFinder.HasJoin(node.Arguments[0], model);
            return _found ? node : base.VisitMethodCall(node);
        }
    }

    /// <summary>
    /// Makes sure that a condition divides by zero only if the query over objects would throw too. The server can evaluate the condition for a row that a
    /// filter leaves out. If the filter is what rules out zero, the condition tests for it again: <c>c.Orders.Count != 0 ? c.Rank / c.Orders.Count : 0</c>.
    /// </summary>
    private sealed class DivisionGuard(RowOrigin origin) : ExpressionVisitor
    {
        private readonly List<(Expression Condition, bool Holds)> _conditions = [];
        private bool _canDiffer;

        // False if a division could be by zero for a row that the query leaves out, or without an exception in .NET, or if its result has other digits on the
        // server. The value can also read a quotient from an earlier projection, where it can't be guarded.
        public static bool TryGuard(Expression value, RowOrigin origin, out Expression guarded)
        {
            var guard = new DivisionGuard(origin);
            guarded = guard.Visit(value);
            var original = origin.InOrigin(guarded);
            return ReferenceEquals(guard.Visit(original), original) && !guard._canDiffer;
        }

        public static bool DividesByVariable(Expression value)
        {
            var finder = new DivisionFinder();
            finder.Visit(value);
            return finder.Found;
        }

        // A captured value isn't known.
        public static bool IsNeverZero(Expression divisor)
            => WithoutWidening(divisor) is ConstantExpression constant && ToNumber(constant) is not null and not 0 || IsPositive(divisor);

        // Whether the divisor is not zero if the test holds.
        public static bool IsTested(Expression divisor, BinaryExpression test)
            => RulesOutZero(test, true, WithoutWidening(divisor));

        protected override Expression VisitConditional(ConditionalExpression node)
        {
            var test = Visit(node.Test);
            var condition = origin.InOrigin(node.Test);
            _conditions.Add((condition, true));
            var ifTrue = Visit(node.IfTrue);
            _conditions[^1] = (condition, false);
            var ifFalse = Visit(node.IfFalse);
            _conditions.RemoveAt(_conditions.Count - 1);
            return node.Update(test, ifTrue, ifFalse);
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            var visited = base.VisitBinary(node);
            if (!IsByVariable(node))
                return visited;

            // A decimal has more digits on the server, and a float is computed as a double.
            var type = node.Type.UnwrapNullableType();
            if (!type.IsPrimitive || type == typeof(float))
            {
                _canDiffer = true;
                return visited;
            }

            var divisor = WithoutWidening(origin.InOrigin(node.Right));
            if (RuntimeClock.IsClosed(divisor) || IsNeverZero(divisor) || _conditions.Any(c => RulesOutZero(c.Condition, c.Holds, divisor)))
                return visited;

            if (origin.Filters.Any(filter => RulesOutZero(filter, true, divisor)))
            {
                var tested = WithoutWidening(node.Right);
                return Expression.Condition(Expression.NotEqual(tested, Zero(tested.Type)), visited, Zero(node.Type));

                static ConstantExpression Zero(Type type)
                    => Expression.Constant(Convert.ChangeType(0, type.UnwrapNullableType(), CultureInfo.InvariantCulture), type);
            }

            _canDiffer |= origin.LeavesOutRows || type == typeof(double) || ReadsElement(divisor);
            return visited;
        }

        // Whether it reads an element of a list in a lambda. The list can be filtered.
        private bool ReadsElement(Expression divisor)
            => FreeParameterFinder.Find(divisor).Any(p => p != origin.Row && p != origin.List);

        // The comparer takes parameters with the same name for the same one.
        private static bool AreSame(Expression left, Expression right)
            => ExpressionEqualityComparer.Instance.Equals(left, right) && FreeParameterFinder.Find(left).SequenceEqual(FreeParameterFinder.Find(right));

        private static bool IsByVariable(BinaryExpression node)
            => node.NodeType is ExpressionType.Divide or ExpressionType.Modulo && node.Right.RemoveConvert() is not ConstantExpression;

        private static bool RulesOutZero(Expression condition, bool holds, Expression divisor)
        {
            switch (condition)
            {
                case UnaryExpression { NodeType: ExpressionType.Not } not:
                    return RulesOutZero(not.Operand, !holds, divisor);

                case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } both:
                    return holds == (both.NodeType == ExpressionType.AndAlso)
                           && (RulesOutZero(both.Left, holds, divisor) || RulesOutZero(both.Right, holds, divisor));

                case BinaryExpression comparison:
                    var (left, right, nodeType) = (WithoutWidening(comparison.Left), WithoutWidening(comparison.Right), comparison.NodeType);
                    if (left is ConstantExpression)
                        (left, right, nodeType) = (right, left, Mirror(nodeType));

                    return ToNumber(right) is { } number && AreSame(left, divisor)
                           && (holds ? nodeType : Negate(nodeType)) switch
                           {
                               ExpressionType.NotEqual => number == 0,
                               ExpressionType.Equal => number != 0,
                               ExpressionType.GreaterThan => number >= 0,
                               ExpressionType.GreaterThanOrEqual => number > 0,
                               ExpressionType.LessThan => number <= 0,
                               ExpressionType.LessThanOrEqual => number < 0,
                               _ => false
                           };

                // `Where(c => c.Orders.Any())` for `c.Orders.Count`.
                case MethodCallExpression { Method.Name: nameof(Enumerable.Any), Arguments: [var list] } when holds:
                    return CountedList(divisor) is { } counted && AreSame(list, counted);

                default:
                    return false;
            }
        }

        private static ExpressionType Mirror(ExpressionType comparison)
            => comparison switch
            {
                ExpressionType.GreaterThan => ExpressionType.LessThan,
                ExpressionType.GreaterThanOrEqual => ExpressionType.LessThanOrEqual,
                ExpressionType.LessThan => ExpressionType.GreaterThan,
                ExpressionType.LessThanOrEqual => ExpressionType.GreaterThanOrEqual,
                _ => comparison
            };

        private static ExpressionType Negate(ExpressionType comparison)
            => comparison switch
            {
                ExpressionType.Equal => ExpressionType.NotEqual,
                ExpressionType.NotEqual => ExpressionType.Equal,
                ExpressionType.GreaterThan => ExpressionType.LessThanOrEqual,
                ExpressionType.GreaterThanOrEqual => ExpressionType.LessThan,
                ExpressionType.LessThan => ExpressionType.GreaterThanOrEqual,
                ExpressionType.LessThanOrEqual => ExpressionType.GreaterThan,
                _ => ExpressionType.Default
            };

        // A count and a positive number.
        private static bool IsPositive(Expression value)
            => WithoutWidening(value) switch
            {
                ConstantExpression constant => ToNumber(constant) > 0,
                BinaryExpression { NodeType: ExpressionType.Add } sum
                    => IsPositive(sum.Left) && IsPositiveOrZero(sum.Right) || IsPositiveOrZero(sum.Left) && IsPositive(sum.Right),
                _ => false
            };

        private static bool IsPositiveOrZero(Expression value)
            => WithoutWidening(value) switch
            {
                ConstantExpression constant => ToNumber(constant) >= 0,
                BinaryExpression { NodeType: ExpressionType.Add } sum => IsPositiveOrZero(sum.Left) && IsPositiveOrZero(sum.Right),
                var other => CountedList(other) is not null
            };

        private static Expression? CountedList(Expression value)
            => value switch
            {
                MemberExpression { Member.Name: "Count", Expression: { } list } when typeof(IEnumerable).IsAssignableFrom(list.Type) => list,
                MethodCallExpression { Method.Name: nameof(Enumerable.Count) or nameof(Enumerable.LongCount), Arguments: [var list] } call
                    when call.Method.DeclaringType == typeof(Enumerable) || call.Method.DeclaringType == typeof(Queryable) => list,
                _ => null
            };

        // Only to compare it with zero.
        private static double? ToNumber(Expression value)
            => value is ConstantExpression { Value: int or long or short or byte or sbyte or uint or ulong or ushort or decimal or double or float } constant
                ? Convert.ToDouble(constant.Value, CultureInfo.InvariantCulture)
                : null;

        private static Expression WithoutWidening(Expression value)
        {
            while (value is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null, Operand: { } operand }
                   && (operand.Type.UnwrapNullableType() == value.Type.UnwrapNullableType()
                       || MongoExpressionTranslator.IsWideningNumericConvert(operand.Type.UnwrapNullableType(), value.Type.UnwrapNullableType())))
            {
                value = operand;
            }

            return value;
        }

        // The parameters that no lambda in the expression declares, in the order in which they are read.
        private sealed class FreeParameterFinder : ExpressionVisitor
        {
            private readonly List<ParameterExpression> _parameters = [];
            private readonly HashSet<ParameterExpression> _declared = [];

            public static IEnumerable<ParameterExpression> Find(Expression expression)
            {
                var finder = new FreeParameterFinder();
                finder.Visit(expression);
                return finder._parameters.Where(p => !finder._declared.Contains(p));
            }

            protected override Expression VisitLambda<T>(Expression<T> node)
            {
                _declared.UnionWith(node.Parameters);
                return base.VisitLambda(node);
            }

            protected override Expression VisitParameter(ParameterExpression node)
            {
                // On EF8 and EF9 a query parameter is one too.
                if (!NativeQueryParameter.TryGetQueryParameterName(node, out _))
                    _parameters.Add(node);

                return node;
            }
        }

        private sealed class DivisionFinder : ExpressionVisitor
        {
            public bool Found { get; private set; }

            protected override Expression VisitBinary(BinaryExpression node)
            {
                Found |= IsByVariable(node);
                return base.VisitBinary(node);
            }
        }
    }
}
