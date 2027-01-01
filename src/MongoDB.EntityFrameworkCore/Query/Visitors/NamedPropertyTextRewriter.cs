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
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Infrastructure; // IsEFPropertyMethod()
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Gives a property that is read by name as an object its own type where it is turned into text: <c>x.Name + EF.Property&lt;object&gt;(x, "When")</c> becomes
/// <c>x.Name + (object)EF.Property&lt;DateTime&gt;(x, "When")</c>. The text of a value goes by its type, so everything after this would take it for another (#535).
/// </summary>
/// <remarks>
/// Only for text, where a cast to an object makes no difference. A property that the model doesn't have, or has more than once with different types, is left as it is.
/// </remarks>
internal sealed class NamedPropertyTextRewriter(IReadOnlyModel model) : ExpressionVisitor
{
    protected override Expression VisitBinary(BinaryExpression node)
        => base.VisitBinary(
            node.NodeType == ExpressionType.Add && node.Type == typeof(string)
                ? node.Update(WithPropertyType(node.Left, typeof(object)), node.Conversion, WithPropertyType(node.Right, typeof(object)))
                : node);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node is { Method.Name: nameof(ToString), Object: { } receiver })
            node = node.Update(WithPropertyType(receiver, node.Method.DeclaringType == typeof(object) ? typeof(object) : receiver.Type), node.Arguments);
        else if (node.Method.DeclaringType == typeof(string) && node.Method.Name == nameof(string.Concat))
        {
            node = node.Update(
                null,
                node.Arguments.Select(
                    a => a is NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array
                        ? array.Update(array.Expressions.Select(e => WithPropertyType(e, typeof(object))))
                        : WithPropertyType(a, typeof(object))));
        }

        return base.VisitMethodCall(node);
    }

    // The values that a `?:` or a `??` can choose, too. The result has the given type, which the place of the value allows, if it is changed.
    private Expression WithPropertyType(Expression value, Type resultType)
    {
        switch (value)
        {
            // One cast is enough: `(object)EF.Property<IComparable>(x, "Number")` becomes `(object)EF.Property<int>(x, "Number")`.
            case UnaryExpression { NodeType: ExpressionType.Convert, Method: null } cast when MongoExpressionTranslator.IsBoxType(cast.Type):
                var operand = WithPropertyType(cast.Operand, cast.Type);
                return operand == cast.Operand ? cast : operand.Type == cast.Type ? operand : cast.Update(operand);
            case ConditionalExpression conditional:
                return conditional.Update(
                    conditional.Test, WithPropertyType(conditional.IfTrue, conditional.Type), WithPropertyType(conditional.IfFalse, conditional.Type));
            case BinaryExpression { NodeType: ExpressionType.Coalesce, Conversion: null } coalesce:
                return coalesce.Update(WithPropertyType(coalesce.Left, coalesce.Left.Type), null, WithPropertyType(coalesce.Right, coalesce.Right.Type));
            case MethodCallExpression call when call.Method.IsEFPropertyMethod() && MongoExpressionTranslator.IsBoxType(call.Type):
                return BulkTextFormRefusal.TypesOfNamedProperty(call, model) is [var type] && type != call.Type
                       && call.Type.IsAssignableFrom(Nullable.GetUnderlyingType(type) ?? type)
                    ? Expression.Convert(
                        Expression.Call(call.Method.GetGenericMethodDefinition().MakeGenericMethod(type), call.Arguments), resultType)
                    : call;
            default:
                return value;
        }
    }
}
