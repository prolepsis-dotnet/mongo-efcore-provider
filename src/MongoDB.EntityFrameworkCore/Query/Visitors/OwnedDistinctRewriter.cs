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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites a <c>Distinct</c> over whole owned objects, and what follows it, to run over the documents that hold the objects (#252):
/// <c>Select(s).Distinct().Where(p).Select(f)</c> becomes <c>DistinctBy(s).Where(o => p(s(o))).Select(o => f(s(o)))</c>.
/// </summary>
/// <remarks>
/// The documents that <c>DistinctBy</c> takes for equal give the same <c>s</c>, so it doesn't matter which of them the later operators read. They are then
/// operators over an ordinary entity query, and so is the last <c>Select</c>, which holds the includes that navigation expansion adds for the owned types
/// of an owned object. The translator gives <c>DistinctBy</c> its meaning: owned objects are equal by their contents.
/// </remarks>
internal sealed partial class OwnedDistinctRewriter(MongoQueryCompilationContext compilationContext) : ExpressionVisitor
{
    private readonly IModel _model = compilationContext.Model;

    private static readonly MethodInfo DistinctByMethod
        = typeof(Queryable).GetMethods().Single(m => m.Name == nameof(Queryable.DistinctBy) && m.GetParameters().Length == 2);

    private static readonly HashSet<MethodInfo> LambdaOperators =
    [
        QueryableMethods.Where, QueryableMethods.OrderBy, QueryableMethods.OrderByDescending, QueryableMethods.ThenBy, QueryableMethods.ThenByDescending
    ];

    // Terminal operators with a lambda over the rows. (Count and Any with a predicate are a Where by now.)
    private static readonly HashSet<string> LambdaTerminals =
        [nameof(Queryable.All), nameof(Queryable.Sum), nameof(Queryable.Average), nameof(Queryable.Min), nameof(Queryable.Max)];

    // These return none of the objects.
    private static readonly HashSet<MethodInfo> ValueOperators =
    [
        QueryableMethods.CountWithoutPredicate, QueryableMethods.LongCountWithoutPredicate, QueryableMethods.AnyWithoutPredicate
    ];

    /// <summary>Whether <paramref name="call"/> is a <c>DistinctBy</c>. Navigation expansion rejects one that the user wrote.</summary>
    public static bool IsDistinctBy(MethodCallExpression call)
        => IsMethod(call, DistinctByMethod);

    protected override Expression VisitExtension(Expression node)
        => node is ShapedQueryExpression ? node : base.VisitExtension(node);

    // A Distinct inside a lambda is over a list of the document, which MongoExpressionTranslator translates.
    protected override Expression VisitLambda<T>(Expression<T> node)
        => node;

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (TryRewrite(node) is var (source, selector))
        {
            return CreateSelect(source, AddIncludes(selector));
        }

        if (!node.Method.IsStatic || node.Arguments.Count == 0 || !typeof(IQueryable).IsAssignableFrom(node.Arguments[0].Type))
        {
            return base.VisitMethodCall(node);
        }

        if (TryRewriteGroups(node.Arguments[0]) is var (groups, element))
        {
            // Groups that are the result, or that are read in another way, stay as they are written.
            return TryApplyToGroups(node, groups, element)
                   ?? (HasDistinct(node.Arguments[0])
                       ? throw Refuse($"'{node.Method.Name}' can't be applied to groups of whole owned objects after a 'Distinct'.")
                       : node);
        }

        if (TryRewrite(node.Arguments[0]) is not var (rows, values))
        {
            return node.Arguments.Skip(1).Any(argument => HasDistinct(argument) && TryRewrite(argument) is not null)
                ? throw Refuse($"'{node.Method.Name}' can't take the result of a 'Distinct' over whole owned objects.")
                : base.VisitMethodCall(node);
        }

        if (node.Method.IsGenericMethod && node.Method.DeclaringType == typeof(Queryable))
        {
            var definition = node.Method.GetGenericMethodDefinition();
            if (ValueOperators.Contains(definition))
            {
                return Expression.Call(definition.MakeGenericMethod(values.Parameters[0].Type), rows);
            }

            if (LambdaTerminals.Contains(node.Method.Name) && node.Arguments.Count == 2)
            {
                return ApplyComposed(node, rows, values);
            }
        }

        // Any other lambda, and the other sequence of a join or a set operation, is about the rows of the Select. The translator would look up their
        // members in the entity that is below it. Without a Distinct the query stays as it was written.
        return !node.Arguments.Skip(1).Any(argument => argument.NodeType == ExpressionType.Quote || typeof(IQueryable).IsAssignableFrom(argument.Type))
            ? base.VisitMethodCall(node)
            : HasDistinct(node.Arguments[0])
                ? throw Refuse($"'{node.Method.Name}' can't follow a 'Distinct' over whole owned objects.")
                : node;
    }

    private static bool HasDistinct(Expression query)
        => query is MethodCallExpression call
           && (IsMethod(call, QueryableMethods.Distinct)
               || call.Arguments.Any(argument => typeof(IQueryable).IsAssignableFrom(argument.Type) && HasDistinct(argument)));

    private NativeTranslationNotSupportedException Refuse(string reason)
        => QueryRefusal.Create(compilationContext.OriginalExpression, reason, compilationContext.QueryProvider);

    // An operator with a lambda over the rows, over the documents that give them.
    private static MethodCallExpression ApplyComposed(MethodCallExpression call, Expression source, LambdaExpression selector)
    {
        var types = call.Method.GetGenericArguments();
        types[0] = selector.Parameters[0].Type;
        return Expression.Call(
            call.Method.GetGenericMethodDefinition().MakeGenericMethod(types), source,
            Expression.Quote(Compose(call.Arguments[1].UnwrapLambdaFromQuote(), selector)));
    }

    // The query that `node` is, as a selector over the documents of another one, if there is a Distinct over owned objects in it.
    private (Expression Source, LambdaExpression Selector)? TryRewrite(Expression node)
    {
        if (node is not MethodCallExpression { Method.IsGenericMethod: true } call || call.Method.DeclaringType != typeof(Queryable))
        {
            return null;
        }

        var definition = call.Method.GetGenericMethodDefinition();
        if (definition == QueryableMethods.Concat || definition == QueryableMethods.Union)
        {
            return TryRewriteSetOperation(call.Arguments[0], call.Arguments[1], definition);
        }

        if (call.Arguments.Count == 0 || TryRewrite(call.Arguments[0]) is not var (source, selector))
        {
            return definition == QueryableMethods.Distinct ? TryRewriteFirstDistinct(call.Arguments[0]) : null;
        }

        if (definition == QueryableMethods.Distinct)
        {
            // Over values of unwound rows (`SelectMany(..).Concat(..).Select(l => l.Sku).Distinct()`) it is an ordinary one, after the Select.
            return HasSelectMany(source) && !HasOwnedValue(selector) ? null : (CreateDistinctBy(source, selector), selector);
        }

        if (definition == QueryableMethods.Take || definition == QueryableMethods.Skip)
        {
            return (Expression.Call(definition.MakeGenericMethod(selector.Parameters[0].Type), source, call.Arguments[1]), selector);
        }

        if (definition == QueryableMethods.Select)
        {
            return (source, Compose(call.Arguments[1].UnwrapLambdaFromQuote(), selector));
        }

        if (LambdaOperators.Contains(definition))
        {
            return (ApplyComposed(call, source, selector), selector);
        }

        return null;
    }

    // A Distinct over `rows`, if they are a Select of owned objects.
    private (Expression Source, LambdaExpression Selector)? TryRewriteFirstDistinct(Expression rows)
        => TryGetOwnedRows(rows) is var (source, values) ? (CreateDistinctBy(source, values), values) : null;

    // `A.Select(s).Concat(B.Select(s))` is `A.Concat(B).Select(s)`, and a Union is a Concat with a Distinct after it. Both sides must be made the same way from
    // entities of one type. Any other set operation is left as it is.
    private (Expression Source, LambdaExpression Selector)? TryRewriteSetOperation(Expression first, Expression second, MethodInfo definition)
    {
        if ((TryRewrite(first) ?? TryGetOwnedRows(first)) is not var (source1, selector1)
            || (TryRewrite(second) ?? TryGetOwnedRows(second)) is not var (source2, selector2)
            // The rows of a join, with values of a joined entity.
            || selector1.Parameters[0].Type.IsTransparentIdentifierType() && !HasSelectMany(source1)
            || !HaveSameUnwinds(source1, source2)
            || selector1.Parameters[0].Type != selector2.Parameters[0].Type
            || !AreSame(selector1, selector2))
        {
            return null;
        }

        var source = Expression.Call(QueryableMethods.Concat.MakeGenericMethod(selector1.Parameters[0].Type), source1, source2);
        return (definition == QueryableMethods.Union ? CreateDistinctBy(source, selector1) : source, selector1);
    }

    private static bool AreSame(LambdaExpression selector1, LambdaExpression selector2)
    {
        // The comparer tells parameters of different names apart.
        var body2 = ReplacingExpressionVisitor.Replace(selector2.Parameters[0], selector1.Parameters[0], selector2.Body);
        var visitor = new ComparableNodesVisitor();
        return ExpressionEqualityComparer.Instance.Equals(visitor.Visit(selector1.Body), visitor.Visit(body2));
    }

    // The comparer takes two of these nodes for equal only if they are the same instance. This gives nodes with the same parts that it can compare; they
    // are only for comparing.
    private sealed class ComparableNodesVisitor : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => node switch
            {
                MaterializeCollectionNavigationExpression list
                    => Combine(list.Type, Expression.Constant(list.Navigation), Visit(list.Subquery)),
                IncludeExpression include
                    => Combine(
                        include.Type, Visit(include.EntityExpression), Expression.Constant(include.Navigation), Visit(include.NavigationExpression),
                        Expression.Constant(include.SetLoaded)),
                _ => base.VisitExtension(node)
            };

        private static UnaryExpression Combine(Type type, params Expression[] parts)
            => Expression.Convert(
                Expression.Convert(
                    Expression.NewArrayInit(typeof(object), parts.Select(part => Expression.Convert(part, typeof(object)))), typeof(object)), type);
    }

    // `rows` as a selector over documents, if they are a Select of owned objects.
    private (Expression Source, LambdaExpression Selector)? TryGetOwnedRows(Expression rows)
    {
        if (rows is not MethodCallExpression select
            || !IsMethod(select, QueryableMethods.Select)
            || !HasOwnedValue(select.Arguments[1].UnwrapLambdaFromQuote()))
        {
            return null;
        }

        var values = select.Arguments[1].UnwrapLambdaFromQuote();
        var source = Visit(select.Arguments[0]);
        if (!HasSelectMany(source) && OuterEntitySelector.TryCreate(values) is var (entity, valuesOfEntity))
        {
            (source, values) = (CreateSelect(source, entity), valuesOfEntity);
        }

        return (source, values);
    }

    // The rows of a SelectMany repeat the entity it started from, and can't be made that entity again.
    private static bool HasSelectMany(Expression source)
        => source is MethodCallExpression { Method: var method, Arguments: [var first, ..] }
           && (method.Name == nameof(Queryable.SelectMany) || HasSelectMany(first));

    private bool HasOwnedValue(LambdaExpression selector)
        => Leaves(selector.Body).Any(leaf => TryGetOwnedType(leaf, out _));

    // Whether both are without a SelectMany, or each has one over the same owned list: the rows are then alike, and can be combined as they are.
    private static bool HaveSameUnwinds(Expression source1, Expression source2)
        => (HasSelectMany(source1), HasSelectMany(source2)) switch
        {
            (false, false) => true,
            (true, true) => TryGetUnwoundList(source1) is { } list1 && TryGetUnwoundList(source2) is { } list2 && AreSame(list1, list2),
            _ => false
        };

    // The list `o => o.Lines` that the one SelectMany in `source` goes through, or null if it isn't an owned one, or if the rows are also those of a join.
    private static LambdaExpression? TryGetUnwoundList(Expression source)
    {
        LambdaExpression? list = null;
        while (source is MethodCallExpression { Method: { IsGenericMethod: true } method, Arguments: [var first, ..] arguments } call
               && method.DeclaringType == typeof(Queryable))
        {
            var definition = method.GetGenericMethodDefinition();
            if (definition == QueryableMethods.SelectManyWithCollectionSelector)
            {
                if (list is not null)
                {
                    return null;
                }

                list = arguments[1].UnwrapLambdaFromQuote();
            }
            else if (!LambdaOperators.Contains(definition)
                     && !IsDistinctBy(call)
                     && definition != QueryableMethods.Distinct
                     && definition != QueryableMethods.Take
                     && definition != QueryableMethods.Skip
                     && definition != QueryableMethods.OfType
                     && definition != QueryableMethods.Concat)
            {
                return null;
            }

            source = first;
        }

        if (list is null)
        {
            return null;
        }

        // A filter in the collection selector belongs to one side only. A list that isn't owned is a query of its own.
        var items = list.Body;
        while (items is MethodCallExpression { Arguments: [var inner, ..] } call
               && (IsMethod(call, QueryableMethods.Where) || IsMethod(call, QueryableMethods.AsQueryable)))
        {
            items = inner;
        }

        return RemoveIncludes(items.RemoveConvert()) is { } read && read.TryGetMemberOrEFProperty(out _, out _)
            ? Expression.Lambda(read, list.Parameters)
            : null;
    }

    // `outer(inner(x))`, where a member of an object that `inner` constructs is the value it is constructed with.
    private static LambdaExpression Compose(LambdaExpression outer, LambdaExpression inner)
        => Expression.Lambda(
            new ReadSimplifier().Visit(ReplacingExpressionVisitor.Replace(outer.Parameters[0], inner.Body, outer.Body)), inner.Parameters);

    // `Include(o.Home, Geo).City` reads nothing of the include, and an operator over a list that would be loaded, such as `Lines.Count` or
    // `Lines.Any(p)`, is one over the stored list: navigation expansion would have written it so if it had known the list. Only where the result is a
    // value: an item of the list, such as `Lines.First()`, needs what the includes load.
    private sealed class ReadSimplifier : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
            => IsValue(node.Type) && node.Expression is not null && TryReadStoredItem(node.Expression) is { } item
                ? node.Update(item)
                : Visit(node.Expression) is var source && source is MaterializeCollectionNavigationExpression list
                    ? node.Member.Name == nameof(ICollection<object>.Count)
                        ? Expression.Call(QueryableMethods.CountWithoutPredicate.MakeGenericMethod(GetItemType(list)), StoredItems(list))
                        : node.Update(source)
                    : node.Update(RemoveIncludes(source)!);

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.IsEFPropertyMethod())
            {
                return node.Update(
                    null,
                    [
                        IsValue(node.Type) && TryReadStoredItem(node.Arguments[0]) is { } item ? item : RemoveIncludes(Visit(node.Arguments[0]))!,
                        node.Arguments[1]
                    ]);
            }

            // Only for an operator over a list: TryReadStoredItems visits anything else, which would come back here.
            return IsListOperator(node) && IsValue(node.Type) && TryReadStoredItems(node) is { } values ? values : base.VisitMethodCall(node);
        }

        private static bool IsListOperator(MethodCallExpression node)
            => node.Method.IsGenericMethod && node.Method.DeclaringType == typeof(Enumerable);

        // Whether a result, or each item of it, can't be an owned object or hold one.
        private static bool IsValue(Type type)
            => (type == typeof(string) ? type : type.TryGetItemType() ?? type) is var value && (value.IsValueType || value == typeof(string));

        // `Lines.First()` or `Lines.First().Geo`, for a member of it to be read, over the stored items.
        private Expression? TryReadStoredItem(Expression item)
            => item switch
            {
                MemberExpression { Expression: { } owner } member => TryReadStoredItem(owner) is { } read ? member.Update(read) : null,
                MethodCallExpression call when call.Method.IsEFPropertyMethod()
                    => TryReadStoredItem(call.Arguments[0]) is { } read ? call.Update(null, [read, call.Arguments[1]]) : null,
                MethodCallExpression call => TryReadStoredItems(call),
                _ => null
            };

        // The Queryable operators for the Enumerable ones over the items of a list, or null if it is something else. ToList() and the like have none.
        private Expression? TryReadStoredItems(Expression node)
        {
            if (node is not MethodCallExpression call || !IsListOperator(call))
            {
                return Visit(node) is MaterializeCollectionNavigationExpression list ? StoredItems(list) : null;
            }

            if (TryReadStoredItems(call.Arguments[0]) is not { } source)
            {
                return null;
            }

            var arguments = call.Arguments.Skip(1).Select(argument => Visit(argument)!).ToList();
            var enumerable = call.Method;
            var types = enumerable.GetGenericArguments();
            var parameters = enumerable.GetParameters().Skip(1).Select(p => p.ParameterType).ToList();
            var method = typeof(Queryable).GetMethods()
                .Where(m => m.Name == enumerable.Name && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == types.Length)
                .Select(m => m.MakeGenericMethod(types))
                .SingleOrDefault(m => m.GetParameters().Skip(1).Select(p => WithoutQuote(p.ParameterType)).SequenceEqual(parameters));

            return method is not null && method.GetParameters()[0].ParameterType.IsAssignableFrom(source.Type)
                ? Expression.Call(method, arguments.Select(a => a is LambdaExpression ? Expression.Quote(a) : a).Prepend(source))
                : enumerable.GetParameters()[0].ParameterType.IsAssignableFrom(source.Type)
                    ? call.Update(null, arguments.Prepend(source))
                    : null;
        }

        private static Type WithoutQuote(Type type)
            => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Expression<>) ? type.GetGenericArguments()[0] : type;

        private static Type GetItemType(MaterializeCollectionNavigationExpression list)
            => list.Navigation.TargetEntityType.ClrType;

        // Without the Select that includes what the items own.
        private static Expression StoredItems(MaterializeCollectionNavigationExpression list)
            => list.Subquery is MethodCallExpression select
               && IsMethod(select, QueryableMethods.Select)
               && select.Arguments[1].UnwrapLambdaFromQuote() is var selector
               && RemoveIncludes(selector.Body) == selector.Parameters[0]
                ? select.Arguments[0]
                : list.Subquery;
    }

    private static Expression? RemoveIncludes(Expression? entity)
    {
        while (entity is IncludeExpression include)
        {
            entity = include.EntityExpression;
        }

        return entity;
    }

    private static readonly Type[] TupleTypes =
    [
        typeof(Tuple<>), typeof(Tuple<,>), typeof(Tuple<,,>), typeof(Tuple<,,,>), typeof(Tuple<,,,,>), typeof(Tuple<,,,,,>), typeof(Tuple<,,,,,,>)
    ];

    private static MethodCallExpression CreateDistinctBy(Expression source, LambdaExpression selector)
    {
        // Which rows are equal depends on what `new Row(o.Title, o.Address)` is made from, not on what it makes. The translator needs a member for each
        // value, which a tuple has.
        if (HasUnnamedArguments(selector.Body) && Leaves(selector.Body).ToList() is var values && values.Count <= TupleTypes.Length)
        {
            var tuple = TupleTypes[values.Count - 1].MakeGenericType(values.Select(v => v.Type).ToArray());
            selector = Expression.Lambda(
                Expression.New(tuple.GetConstructors().Single(), values, values.Select((_, i) => tuple.GetProperty($"Item{i + 1}")!)),
                selector.Parameters);
        }

        return Expression.Call(
            DistinctByMethod.MakeGenericMethod(selector.Parameters[0].Type, selector.ReturnType), source, Expression.Quote(selector));
    }

    private static bool HasUnnamedArguments(Expression body)
        => body.RemoveConvert() switch
        {
            NewExpression { Members: null, Arguments.Count: > 0 } => true,
            NewExpression construction => construction.Arguments.Any(HasUnnamedArguments),
            MemberInitExpression initialization
                => HasUnnamedArguments(initialization.NewExpression)
                   || initialization.Bindings.OfType<MemberAssignment>().Any(binding => HasUnnamedArguments(binding.Expression)),
            _ => false
        };

    private static MethodCallExpression CreateSelect(Expression source, LambdaExpression selector)
        => Expression.Call(QueryableMethods.Select.MakeGenericMethod(selector.Parameters[0].Type, selector.ReturnType), source, Expression.Quote(selector));

    private static bool IsMethod(MethodCallExpression call, MethodInfo definition)
        => call.Method.IsGenericMethod && call.Method.GetGenericMethodDefinition() == definition;

    // Navigation expansion includes the owned types of an entity, or of an owned object, only where it finds it again after the Distinct, which it doesn't
    // inside `new Row { Address = o.Address }`, or after a second Distinct. They would be null in the result, so the missing includes are added here.
    private LambdaExpression AddIncludes(LambdaExpression selector)
    {
        var adder = new IncludeAdder(this, selector.Parameters[0]);
        var body = adder.Visit(selector.Body);
        return adder.Failed
            ? throw Refuse("The owned types or included navigations of an object in the result can't be loaded after a 'Distinct'.")
            : Expression.Lambda(body, selector.Parameters);
    }

    private sealed class IncludeAdder(OwnedDistinctRewriter rewriter, ParameterExpression row) : ExpressionVisitor
    {
        public bool Failed { get; private set; }

        protected override Expression VisitExtension(Expression node)
            => node switch
            {
                IncludeExpression => node,
                MaterializeCollectionNavigationExpression list => AddTo(list),
                _ => base.VisitExtension(node)
            };

        protected override Expression VisitParameter(ParameterExpression node)
            => AddTo(node);

        protected override Expression VisitMember(MemberExpression node)
            => IsReadOfRow(node) ? AddTo(node) : base.VisitMember(node);

        protected override Expression VisitMethodCall(MethodCallExpression node)
            => IsReadOfRow(node) ? AddTo(node) : base.VisitMethodCall(node);

        // A comparison with null needs none of what an object holds.
        protected override Expression VisitBinary(BinaryExpression node)
            => node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
               && (IsReadOfRow(node.Left) && node.Right.RemoveConvert() is ConstantExpression { Value: null }
                   || IsReadOfRow(node.Right) && node.Left.RemoveConvert() is ConstantExpression { Value: null })
                ? node
                : base.VisitBinary(node);

        // Whether it is the row, or a member of it, of a member of it, and so on. The members of anything else, such as an item of a list that is included,
        // are loaded with it.
        private bool IsReadOfRow(Expression node)
            => node == row
               || node.TryGetMemberOrEFProperty(out var receiver, out _) && RemoveIncludes(receiver.RemoveConvert()) is { } owner && IsReadOfRow(owner);

        private Expression AddTo(Expression value)
        {
            if (value is not MaterializeCollectionNavigationExpression && !IsReadOfRow(value)
                || rewriter._model.FindEntityTypes(value.Type).FirstOrDefault() is null && value is not MaterializeCollectionNavigationExpression)
            {
                return value;
            }

            if (rewriter.FindEntityType(value) is { } type && TryInclude(value, type) is { } included)
            {
                return included;
            }

            Failed = true;
            return value;
        }
    }

    // The type of the entity or owned object that `leaf` reads, or of the items of the list, by the navigations it goes through.
    private IEntityType? FindEntityType(Expression leaf)
    {
        if (leaf is MaterializeCollectionNavigationExpression { Navigation: INavigation collection })
        {
            return collection.TargetEntityType;
        }

        if (leaf.TryGetMemberOrEFProperty(out var receiver, out var name)
            && RemoveIncludes(receiver) is { } owner
            && FindEntityType(owner)?.FindNavigation(name) is { } navigation)
        {
            return navigation.TargetEntityType;
        }

        return _model.FindEntityTypes(leaf.Type).ToList() is [var only] ? only : null;
    }

    // `value`, an object of the given type or a list of them, in the form that navigation expansion gives it.
    private static Expression? TryInclude(Expression value, IEntityType type)
    {
        // A reference to another collection that is always included would need a join after the Distinct, and a navigation of a derived type a cast.
        if (type.GetDerivedNavigations().Any(n => n.IsEagerLoaded)
            || type.GetSkipNavigations().Any(n => n.IsEagerLoaded)
            || type.GetNavigations().Any(n => n.IsEagerLoaded && !n.IsEmbedded()))
        {
            return null;
        }

        if (value is MaterializeCollectionNavigationExpression list)
        {
            // What is in a Select already includes them.
            if (!type.GetNavigations().Any(n => n.IsEagerLoaded) || list.Subquery is MethodCallExpression { Method.Name: nameof(Queryable.Select) })
            {
                return list;
            }

            var item = Expression.Parameter(type.ClrType, "i");
            return TryInclude(item, type) is { } includedItem
                ? new MaterializeCollectionNavigationExpression(CreateSelect(list.Subquery, Expression.Lambda(includedItem, item)), list.Navigation)
                : null;
        }

        var result = value;
        foreach (var navigation in type.GetNavigations().Where(n => n.IsEagerLoaded))
        {
            Expression read = Expression.Call(typeof(EF), nameof(EF.Property), [navigation.ClrType], value, Expression.Constant(navigation.Name));
            if (navigation.IsCollection)
            {
                read = new MaterializeCollectionNavigationExpression(
                    Expression.Call(QueryableMethods.AsQueryable.MakeGenericMethod(navigation.TargetEntityType.ClrType), read), navigation);
            }

            if (TryInclude(read, navigation.TargetEntityType) is not { } included)
            {
                return null;
            }

            result = new IncludeExpression(result, included, navigation);
        }

        return result;
    }

    // A filter or sort that reads a navigation makes the rows those of a join. If the values are still all from the entity the query started with
    // (`ti => new { ti.Outer.Title, ti.Outer.Home }`), they are the values of `Select(ti => ti.Outer)`, whose rows are entities again.
    private sealed class OuterEntitySelector(ParameterExpression row) : ExpressionVisitor
    {
        private MemberExpression? _entity;
        private ParameterExpression? _parameter;
        private bool _readsOther;

        public static (LambdaExpression Entity, LambdaExpression Values)? TryCreate(LambdaExpression values)
        {
            var row = values.Parameters[0];
            if (!row.Type.IsTransparentIdentifierType())
            {
                return null;
            }

            var visitor = new OuterEntitySelector(row);
            var body = visitor.Visit(values.Body);
            return visitor is { _readsOther: false, _entity: { } entity, _parameter: { } parameter }
                ? (Expression.Lambda(entity, row), Expression.Lambda(body, parameter))
                : null;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Type.IsTransparentIdentifierType() || !IsOuterOfRow(node))
            {
                return base.VisitMember(node);
            }

            _entity ??= node;
            return _parameter ??= Expression.Parameter(node.Type, "o");
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            _readsOther |= node == row;
            return node;
        }

        private bool IsOuterOfRow(MemberExpression node)
            => node is { Member.Name: "Outer", Expression: { } source }
               && source.Type.IsTransparentIdentifierType()
               && (source == row || source is MemberExpression outer && IsOuterOfRow(outer));
    }

    // The values a selector's result is made from.
    private static IEnumerable<Expression> Leaves(Expression body)
        => body.RemoveConvert() switch
        {
            NewExpression construction => construction.Arguments.SelectMany(Leaves),
            MemberInitExpression initialization
                => Leaves(initialization.NewExpression)
                    .Concat(initialization.Bindings.OfType<MemberAssignment>().SelectMany(binding => Leaves(binding.Expression))),
            NewArrayExpression array => array.Expressions.SelectMany(Leaves),
            var leaf => [leaf]
        };

    // Whether a value is a whole owned object, or a list of them, that is stored in the document of its owner.
    private bool TryGetOwnedType(Expression leaf, out IEntityType ownedType)
    {
        ownedType = null!;
        if (leaf is MaterializeCollectionNavigationExpression { Navigation: INavigation navigation })
        {
            ownedType = navigation.TargetEntityType;
        }
        else
        {
            while (leaf is IncludeExpression include)
            {
                leaf = include.EntityExpression;
            }

            if (leaf is not MemberExpression && !(leaf is MethodCallExpression call && call.Method.IsEFPropertyMethod()))
            {
                return false;
            }

            // Several owned types can have one CLR type; the model validator makes them store their properties alike.
            if (_model.FindEntityTypes(leaf.Type).FirstOrDefault() is not { } entityType)
            {
                return false;
            }

            ownedType = entityType;
        }

        return ownedType.IsOwned() && !ownedType.IsDocumentRoot();
    }
}
