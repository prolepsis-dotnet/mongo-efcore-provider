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
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// The same for a selector over a row that the client has built, as after a <c>GroupBy</c> or a <c>Distinct</c> (#593): <c>x.Name.Length</c> of a null <c>Name</c> is null
/// where the type can be null, and throws otherwise. What the evaluator doesn't know stays as it is, and so does what is given to a constructor or to a method that isn't of
/// the core library: a value that can't be null throws if it would be null.
/// </summary>
internal sealed class RowNullPropagatingEvaluator : NullPropagatingEvaluator
{
    private readonly ParameterExpression _row;
    private readonly bool _isConstructedRow;
    private readonly Expression _queryContext;

    private RowNullPropagatingEvaluator(ParameterExpression row, bool isConstructedRow, Expression queryContext)
        : base((_, _) => null)
    {
        _row = row;
        _isConstructedRow = isConstructedRow;
        _queryContext = queryContext;
    }

    /// <summary>Rewrites the body of a selector, whose query parameters are already reads of <paramref name="queryContext"/>. It keeps its type.</summary>
    internal static Expression Rewrite(Expression body, ParameterExpression row, bool isConstructedRow, Expression queryContext)
        => new RowNullPropagatingEvaluator(row, isConstructedRow, queryContext).EvaluateAsTyped(body);

    internal override Expression Evaluate(Expression node)
        => node switch
        {
            _ when NativeQueryParameter.IsQueryParameterRead(node, _queryContext) => node,
            NewExpression construction when !MongoProjectionBindingExpressionVisitor.IsConstructedTime(construction)
                => construction.Update(construction.Arguments.Select(EvaluateAsTyped)),
            MemberInitExpression init => init.Update((NewExpression)Evaluate(init.NewExpression), init.Bindings.Select(EvaluateBinding)),
            ListInitExpression init => init.Update(
                (NewExpression)Evaluate(init.NewExpression), init.Initializers.Select(i => i.Update(i.Arguments.Select(EvaluateAsTyped)))),
            NewArrayExpression array => array.Update(array.Expressions.Select(EvaluateAsTyped)),
            BinaryExpression { NodeType: ExpressionType.ArrayIndex } element
                => element.Update(EvaluateAsTyped(element.Left), element.Conversion, EvaluateAsTyped(element.Right)),
            // An operator of the model's own that gives an object can't be lifted.
            BinaryExpression { Method: not null, Type.IsValueType: false } binary when binary.Type != typeof(string)
                => binary.Update(EvaluateAsTyped(binary.Left), binary.Conversion, EvaluateAsTyped(binary.Right)),
            UnaryExpression { Method: not null, Type.IsValueType: false } unary => unary.Update(EvaluateAsTyped(unary.Operand)),
            MethodCallExpression call when call.Method.DeclaringType?.Assembly != typeof(object).Assembly => EvaluateOwnCall(call),
            _ => base.Evaluate(node)
        };

    private Expression EvaluateOwnCall(MethodCallExpression call)
        => call.Object is null
            ? call.Update(null, call.Arguments.Select(EvaluateAsTyped))
            : PropagateNull(
                call.Type, [Evaluate(call.Object)], [!call.Object.Type.IsNullableValueType()],
                values => call.Update(values[0], call.Arguments.Select(EvaluateAsTyped)));

    private MemberBinding EvaluateBinding(MemberBinding binding)
        => binding is MemberAssignment assignment ? assignment.Update(EvaluateAsTyped(assignment.Expression)) : binding;

    // The value with the type of the node: a null throws if that can't be null, also where the value is boxed.
    private Expression EvaluateAsTyped(Expression node)
    {
        if (node is UnaryExpression { NodeType: ExpressionType.Convert, Method: null, Type.IsValueType: false } boxed
            && boxed.Operand.Type.IsValueType
            && !boxed.Operand.Type.IsNullableValueType())
        {
            return boxed.Update(EvaluateAsTyped(boxed.Operand));
        }

        var value = Evaluate(node);
        return (value.Type.IsNullableValueType() && node.Type.IsValueType && !node.Type.IsNullableValueType()
            ? Expression.Property(value, nameof(Nullable<int>.Value))
            : value).ConvertIfRequired(node.Type);
    }

    protected override bool CanBeNull(Expression operand)
        => base.CanBeNull(operand)
           && operand is not (NewExpression or MemberInitExpression or ListInitExpression or NewArrayExpression)
           && !(_isConstructedRow && operand == _row);

    protected override Expression MarkUnresolved(Expression node)
        => node;
}
