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
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Moves a <c>Select</c> inside the collection selector of a <c>SelectMany</c> to its result selector:
/// <c>SelectMany(o =&gt; o.Items.Select(i =&gt; new { o.Name, i.Price }))</c> becomes <c>SelectMany(o =&gt; o.Items, (o, i) =&gt; new { o.Name, i.Price })</c>.
/// The two mean the same, and what follows the second form can read the documents that its rows are made of.
/// </summary>
/// <remarks>Runs before navigation expansion, which composes the result selector with the operators after it.</remarks>
internal sealed class InnerSelectHoistingVisitor : ExpressionVisitor
{
    private static readonly InnerSelectHoistingVisitor Instance = new();

    private InnerSelectHoistingVisitor()
    {
    }

    public static Expression Hoist(Expression query)
        => Instance.Visit(query);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = base.VisitMethodCall(node);
        if (visited is not MethodCallExpression { Method: { IsGenericMethod: true } method } call
            || method.DeclaringType != typeof(Queryable))
        {
            return visited;
        }

        var definition = method.GetGenericMethodDefinition();
        if (definition != QueryableMethods.SelectManyWithoutCollectionSelector
            && definition != QueryableMethods.SelectManyWithCollectionSelector)
        {
            return visited;
        }

        var collection = call.Arguments[1].UnwrapLambdaFromQuote();
        if (!TrySplitSelect(collection.Body, out var elements, out var selector))
        {
            return visited;
        }

        var owner = collection.Parameters[0];
        var element = selector.Parameters[0];

        // `SelectMany<Owner, object>(o => o.Items.Select(i => i.Name))` gives the values as the type it names.
        var selectedType = method.GetGenericArguments()[1];
        var selected = selector.ReturnType == selectedType ? selector.Body : Expression.Convert(selector.Body, selectedType);
        if (definition == QueryableMethods.SelectManyWithoutCollectionSelector)
        {
            return Visit(CreateSelectMany(call.Arguments[0], elements, Expression.Lambda(selected, owner, element)));
        }

        // (o, x) => result, where x is what the inner Select gives and may be read any number of times.
        var result = call.Arguments[2].UnwrapLambdaFromQuote();
        var rowType = TransparentIdentifierFactory.Create(owner.Type, selectedType);
        var outer = rowType.GetField("Outer")!;
        var inner = rowType.GetField("Inner")!;
        var row = Expression.Parameter(rowType, "ti");
        var rows = CreateSelectMany(
            call.Arguments[0], elements,
            Expression.Lambda(
                Expression.New(rowType.GetConstructors().Single(), [owner, selected], outer, inner), owner, element));
        var body = ReplacingExpressionVisitor.Replace(
            result.Parameters[1], Expression.Field(row, inner),
            ReplacingExpressionVisitor.Replace(result.Parameters[0], Expression.Field(row, outer), result.Body));
        return Expression.Call(
            QueryableMethods.Select.MakeGenericMethod(rowType, result.ReturnType),
            Visit(rows), Expression.Quote(Expression.Lambda(body, row)));

        MethodCallExpression CreateSelectMany(Expression source, Expression body, LambdaExpression resultSelector)
        {
            var collectionSelector = Expression.Lambda(
                typeof(Func<,>).MakeGenericType(owner.Type, typeof(IEnumerable<>).MakeGenericType(element.Type)), body, owner);
            return Expression.Call(
                QueryableMethods.SelectManyWithCollectionSelector.MakeGenericMethod(owner.Type, element.Type, resultSelector.ReturnType),
                source, Expression.Quote(collectionSelector), Expression.Quote(resultSelector));
        }
    }

    // `elements.Select(selector)`, also with a Where after it, which then filters the elements.
    private static bool TrySplitSelect(Expression collection, out Expression elements, out LambdaExpression selector)
    {
        elements = null!;
        selector = null!;
        if (MongoExpressionTranslator.UnwrapAsQueryable(collection.RemoveConvert()!) is not MethodCallExpression { Method: { IsGenericMethod: true, Name: var name } method } call
            || method.DeclaringType != typeof(Queryable) && method.DeclaringType != typeof(Enumerable)
            || call.Arguments is not [var source, var argument]
            || (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : argument)
            is not LambdaExpression { Parameters: [var parameter] } lambda)
        {
            return false;
        }

        if (name == nameof(Enumerable.Select))
        {
            elements = source;
            selector = lambda;
            return true;
        }

        if (name != nameof(Enumerable.Where) || !TrySplitSelect(source, out var filtered, out selector))
        {
            return false;
        }

        var predicate = Expression.Lambda(
            ReplacingExpressionVisitor.Replace(parameter, selector.Body, lambda.Body), selector.Parameters[0]);
        elements = typeof(IQueryable).IsAssignableFrom(filtered.Type)
            ? Expression.Call(QueryableMethods.Where.MakeGenericMethod(predicate.Parameters[0].Type), filtered, Expression.Quote(predicate))
            : Expression.Call(EnumerableMethods.Where.MakeGenericMethod(predicate.Parameters[0].Type), filtered, predicate);
        return true;
    }
}
