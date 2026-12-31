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
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// The same for a selector over a row that the client has built, as after a <c>GroupBy</c> or a <c>Distinct</c> (#593): <c>x.Name.Length</c> of a null <c>Name</c> is null
/// where the type can be null, and throws otherwise. A node is only changed where a member or a call of a null gives one of its operands a null that its type doesn't have, so
/// that everything else is what .NET answers. What is given to a constructor, a delegate, or a method or operator that isn't one of the framework's functions keeps its type.
/// </summary>
internal sealed class RowNullPropagatingEvaluator : NullPropagatingEvaluator
{
    private readonly ParameterExpression _row;
    private readonly bool _isConstructedRow;
    private readonly Expression _queryContext;

    // Whether an operand is changed is known only when it is evaluated, and the base class evaluates it again.
    private readonly Dictionary<Expression, Expression> _evaluated = new(ReferenceEqualityComparer.Instance);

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
    {
        if (!_evaluated.TryGetValue(node, out var result))
        {
            _evaluated.Add(node, result = EvaluateNode(node));
        }

        return result;
    }

    private Expression EvaluateNode(Expression node)
    {
        switch (node)
        {
            case var _ when NativeQueryParameter.IsQueryParameterRead(node, _queryContext):
                return node;

            case NewExpression construction when !MongoProjectionBindingExpressionVisitor.IsConstructedTime(construction):
                return construction.Update(construction.Arguments.Select(EvaluateAsTyped));

            case MemberInitExpression init:
                return init.Update((NewExpression)Evaluate(init.NewExpression), init.Bindings.Select(EvaluateBinding));

            case ListInitExpression init:
                return init.Update((NewExpression)Evaluate(init.NewExpression), init.Initializers.Select(i => i.Update(i.Arguments.Select(EvaluateAsTyped))));

            case NewArrayExpression array:
                return array.Update(array.Expressions.Select(EvaluateAsTyped));

            // A method reads the expression tree of a quoted lambda, and one without a result has none that could be null.
            case UnaryExpression { NodeType: ExpressionType.Quote }:
            case LambdaExpression action when action.ReturnType == typeof(void):
                return node;

            case LambdaExpression lambda:
                return Expression.Lambda(lambda.Type, EvaluateAsTyped(lambda.Body), lambda.Name, lambda.TailCall, lambda.Parameters);

            case InvocationExpression invocation:
                return invocation.Update(invocation.Expression, invocation.Arguments.Select(EvaluateAsTyped));

            case MethodCallExpression call when !IsFunction(call.Method) && !IsContains(call):
                return call.Object is null
                    ? call.Update(null, call.Arguments.Select(EvaluateAsTyped))
                    : PropagateNull(
                        call.Type, [Evaluate(call.Object)], [!call.Object.Type.IsNullableValueType()],
                        values => call.Update(values[0], call.Arguments.Select(EvaluateAsTyped)));

            case BinaryExpression { NodeType: ExpressionType.ArrayIndex } element:
                return PropagateNull(
                    element.Type, [Evaluate(element.Left), Evaluate(element.Right)], [true, true], values => element.Update(values[0], element.Conversion, values[1]));

            case UnaryExpression { NodeType: ExpressionType.ArrayLength } length:
                return PropagateNull(length.Type, [Evaluate(length.Operand)], [true], values => length.Update(values[0]));

            case BinaryExpression binary when !IsChanged(binary.Left) && !IsChanged(binary.Right):
                return binary.Update(Evaluate(binary.Left), binary.Conversion, Evaluate(binary.Right));

            case BinaryExpression binary when binary.Conversion is not null || !IsFunction(binary.Method):
                return binary.Update(EvaluateAsTyped(binary.Left), binary.Conversion, EvaluateAsTyped(binary.Right));

            case UnaryExpression cast when cast.Type.IsNullableValueType() && EvaluateCastOfValue(cast) is { } nullable:
                return nullable;

            // Unboxing throws for a null, `(int)(object)x.Name.Length`.
            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null, Operand.Type.IsValueType: false } unboxed
                when unboxed.Type.IsValueType && !unboxed.Type.IsNullableValueType():
                return unboxed.Update(EvaluateAsTyped(unboxed.Operand));

            case TypeBinaryExpression test:
                return test.Update(Evaluate(test.Expression));

            case UnaryExpression unary when !IsChanged(unary.Operand):
                return unary.Update(Evaluate(unary.Operand));

            case UnaryExpression unary when !IsFunction(unary.Method):
                return unary.Update(EvaluateAsTyped(unary.Operand));

            case ConditionalExpression conditional when !IsChanged(conditional.IfTrue) && !IsChanged(conditional.IfFalse):
                return Expression.Condition(
                    EvaluateTest(conditional.Test), Evaluate(conditional.IfTrue), Evaluate(conditional.IfFalse), conditional.Type);

            default:
                return base.Evaluate(node);
        }
    }

    // Whether the value of the node can be a null that its type doesn't have.
    private bool IsChanged(Expression node)
        => Evaluate(node).Type != node.Type;

    // `ids.Contains(x.Name.Length)` is a test, which is false for a null.
    private static bool IsContains(MethodCallExpression call)
        => call.Method.Name == nameof(Enumerable.Contains)
           && call.Type == typeof(bool)
           && (call.Method.DeclaringType == typeof(Enumerable) || call.Object is { } list && typeof(IEnumerable).IsAssignableFrom(list.Type));

    // Whether a null can be passed on instead of calling it. Tuple.Create or a delegate gives something else than a value computed from its arguments.
    private static bool IsFunction(MethodInfo? method)
        => method?.DeclaringType is not { } type
           || type.Assembly == typeof(object).Assembly
           && (type.IsValueType || type == typeof(string) || type == typeof(object) || type == typeof(Math) || type == typeof(MathF)
               || (type == typeof(Enum) || type == typeof(Convert)) && method.GetParameters().All(p => p.ParameterType != typeof(object)));

    // EF Core supports no other kind of binding.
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
