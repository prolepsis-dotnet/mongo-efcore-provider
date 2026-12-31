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
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites a computed leaf so that it answers what the server does where a value is null, or isn't there because the reference or the owned object that it belongs to is
/// missing, also if its type can't be null (<c>(int?)o.Customer.Since.Year</c>): every value is read as a nullable, and an operator, a member or a call of a null is null.
/// As on the server and with C#'s lifted operators, a comparison with a null is false (<c>!=</c> is true), a null test takes the other branch, a null text in a concatenation is
/// empty, and a call that answers a bool is false. What is returned can have the nullable form of the type of the node.
/// </summary>
/// <param name="readValue">Reads a member access as a value of the given type, or gives null if it isn't one that is stored.</param>
internal class NullPropagatingEvaluator(Func<Expression, Type, Expression?> readValue)
{
    private static readonly MethodInfo ObjectEqualsMethodInfo
        = typeof(object).GetMethod(nameof(Equals), BindingFlags.Static | BindingFlags.Public, [typeof(object), typeof(object)])!;

    // Whether something still references an entity.
    internal bool Unresolved { get; private set; }

    internal virtual Expression Evaluate(Expression node)
    {
        switch (node)
        {
            case ConstantExpression:
                return node;

            case var _ when NativeQueryParameter.TryGetQueryParameterName(node, out _):
                return NativeQueryParameter.ReplaceQueryParameters(node, QueryCompilationContext.QueryContextParameter);

            case BinaryExpression nullCheck when TryGetNullCheckedKey(nullCheck, out var key):
                return readValue(key, key.Type) is { } keyValue
                    ? Expression.MakeBinary(nullCheck.NodeType, keyValue, Expression.Constant(null, keyValue.Type))
                    : MarkUnresolved(node);

            case BinaryExpression { NodeType: ExpressionType.And or ExpressionType.Or or ExpressionType.ExclusiveOr } condition when condition.Type == typeof(bool):
                return Expression.MakeBinary(condition.NodeType, EvaluateTest(condition.Left), EvaluateTest(condition.Right));

            // `new DateTime(x.Since.Year, 1, 1)`
            case NewExpression { Constructor: not null } construction when MongoProjectionBindingExpressionVisitor.IsConstructedTime(construction):
                return PropagateNull(
                    construction.Type, construction.Arguments.Select(Evaluate).ToList(),
                    construction.Constructor.GetParameters().Select(p => p.ParameterType.IsValueType && !p.ParameterType.IsNullableValueType()).ToList(),
                    values => construction.Update(values));

            // `((DateTime?)o.Home.Since).Value`, as after `Select(o => (DateTime?)o.Home.Since)`: the Value of a required value is the value itself (#592).
            case MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } lift } value
                when lift.Type.IsNullableValueType() && lift.Operand.Type.IsValueType && !lift.Operand.Type.IsNullableValueType():
                return Evaluate(lift.Operand.Type == value.Type ? lift.Operand : Expression.MakeUnary(lift.NodeType, lift.Operand, value.Type, lift.Method));

            case MemberExpression member:
                return TryRead(member) ?? EvaluateMember(member);

            case MethodCallExpression call:
                return call.TryGetEFPropertyArguments(out _, out _) ? TryRead(call) ?? MarkUnresolved(call) : EvaluateCall(call);

            case ConditionalExpression conditional:
                var (ifTrue, ifFalse) = Align(Evaluate(conditional.IfTrue), Evaluate(conditional.IfFalse));
                return Expression.Condition(EvaluateTest(conditional.Test), ifTrue, ifFalse);

            case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } condition:
                return Expression.MakeBinary(condition.NodeType, EvaluateTest(condition.Left), EvaluateTest(condition.Right));

            case BinaryExpression { NodeType: not ExpressionType.Coalesce } binary
                when binary.Left.Type.IsValueType && binary.Right.Type.IsValueType && binary.Left.Type.UnwrapNullableType() != binary.Right.Type.UnwrapNullableType():
                // A date and a time span: an operator is lifted only if both sides are nullable.
                var (one, other) = (Evaluate(binary.Left), Evaluate(binary.Right));
                return one.Type.IsNullableValueType() || other.Type.IsNullableValueType()
                    ? Expression.MakeBinary(
                        binary.NodeType, one.ConvertIfRequired(one.Type.MakeNullable()), other.ConvertIfRequired(other.Type.MakeNullable()), liftToNull: false, binary.Method)
                    : Expression.MakeBinary(binary.NodeType, one, other, liftToNull: false, binary.Method);

            case BinaryExpression binary:
                var (left, right) = Align(Evaluate(binary.Left), Evaluate(binary.Right));
                return Expression.MakeBinary(binary.NodeType, left, right, liftToNull: false, binary.Method);

            // A bool of an owned object that isn't there counts as false. MissingBoolNegation has rewritten one of a missing reference.
            case UnaryExpression { NodeType: ExpressionType.Not } not when not.Operand.Type == typeof(bool):
                return not.Update(readValue(not.Operand, typeof(bool)) ?? EvaluateTest(not.Operand));

            // `x.Score != null ? (int?)x.Score.Value : null` comes without its test: the value as a nullable is the nullable itself.
            case UnaryExpression cast when cast.Type.IsNullableValueType() && EvaluateCastOfValue(cast) is { } nullable:
                return nullable;

            case UnaryExpression unary:
                var operand = Evaluate(unary.Operand);
                return Expression.MakeUnary(
                    unary.NodeType, operand, operand.Type.IsNullableType() && unary.Type.IsValueType ? unary.Type.MakeNullable() : unary.Type, unary.Method);

            default:
                return MarkUnresolved(node);
        }
    }

    /// <summary>
    /// Whether <paramref name="node"/> compares a referenced entity with null, <c>o.Customer == null</c>: the entity is there if <paramref name="key"/>, a property of its
    /// key read as a nullable, is.
    /// </summary>
    internal static bool TryGetNullCheckedKey(Expression node, [NotNullWhen(true)] out Expression? key)
    {
        key = node is BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual } check
              && (IsNull(check.Right) ? check.Left : IsNull(check.Left) ? check.Right : null) is { } operand
              && NativeJoinScopeProjectionBinder.RemoveEmbeddedIncludes(StripConvert(operand)) is var entity
              && GetEntityType(entity) is { } entityType
              && !entityType.IsOwned()
              && entityType.FindPrimaryKey()?.Properties[0] is { } property
            ? Expression.Call(
                typeof(EF), nameof(EF.Property), [property.ClrType.MakeNullable()], entity, Expression.Constant(property.Name))
            : null;
        return key is not null;

        static bool IsNull(Expression expression)
            => expression is ConstantExpression { Value: null };

        // The joined side of a derived type is read as a cast of the document's. `as` is a test of the type, which the key doesn't answer.
        static Expression StripConvert(Expression expression)
            => expression is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } cast ? StripConvert(cast.Operand) : expression;

        static IEntityType? GetEntityType(Expression expression)
            => expression switch
            {
                StructuralTypeShaperExpression shaper => shaper.StructuralType as IEntityType,
                ObjectAccessExpression access => access.Navigation?.TargetEntityType ?? access.EntityType,
                _ => null
            };
    }

    // `(long?)x.Score.Value`: only casts around the Value.
    protected Expression? EvaluateCastOfValue(Expression node)
        => node switch
        {
            MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } source } when source.Type.IsNullableValueType() => Evaluate(source),
            UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } cast
                when cast.Type.IsValueType && (cast.Method is null || cast.Method.DeclaringType?.Assembly == typeof(object).Assembly) && EvaluateCastOfValue(cast.Operand) is { } value
                => Expression.MakeUnary(cast.NodeType, value, cast.Type.MakeNullable(), cast.Method),
            _ => null
        };

    protected Expression EvaluateTest(Expression node)
        => Evaluate(node) is var test && test.Type == typeof(bool?) ? Expression.Coalesce(test, Expression.Constant(false)) : test;

    private Expression EvaluateMember(MemberExpression node)
    {
        if (node.Expression is not { } source)
        {
            return node;
        }

        var receiver = Evaluate(source);
        return source.Type.IsNullableValueType()
            ? node.Update(receiver)
            : PropagateNull(node.Type, [receiver], [true], values => node.Update(values[0]));
    }

    private Expression EvaluateCall(MethodCallExpression node)
    {
        // They compare with a null: two nulls are equal, and a null text is less than any other.
        if (node is { Method.Name: nameof(Equals), Object: { } compared, Arguments: [var equalTo] })
        {
            return Expression.Call(
                ObjectEqualsMethodInfo, Expression.Convert(Evaluate(compared), typeof(object)), Expression.Convert(Evaluate(equalTo), typeof(object)));
        }

        if (node.Object?.Type == typeof(string) && node.Method.Name is nameof(string.CompareTo) or nameof(string.Equals)
            && node.Arguments[0].Type == typeof(string)
            && typeof(string).GetMethod(
                node.Method.Name == nameof(string.Equals) ? nameof(string.Equals) : nameof(string.Compare),
                [typeof(string), .. node.Arguments.Select(a => a.Type)]) is { IsStatic: true } comparison)
        {
            return Expression.Call(comparison, [Evaluate(node.Object!), .. node.Arguments.Select(Evaluate)]);
        }

        var parameters = node.Method.GetParameters();
        var operands = node.Arguments.Select(Evaluate).ToList();

        // .NET throws for most null texts given to a string's methods, but not for null separators or a null culture, and Split takes a null text too. Replace removes the text if the new one is null.
        var isTextCall = node.Object?.Type == typeof(string);
        var propagates = parameters.Select(
            (p, i) => p.ParameterType.IsValueType
                ? !p.ParameterType.IsNullableValueType()
                : isTextCall && p.ParameterType == typeof(string) && node.Arguments[i] is not ConstantExpression && node.Method.Name != nameof(string.Split)
                    && !(i == 1 && node.Method.Name == nameof(string.Replace))).ToList();
        if (node.Object is { } instance)
        {
            operands.Insert(0, Evaluate(instance));
            propagates.Insert(0, !instance.Type.IsNullableValueType());
        }

        return PropagateNull(node.Type, operands, propagates, values => node.Object is null ? node.Update(null, values) : node.Update(values[0], values.Skip(1)));
    }

    protected virtual bool CanBeNull(Expression operand)
        => operand.Type.IsNullableType() && operand is not ConstantExpression { Value: not null };

    // `operand == null ? null : create(operand)`, for each operand that can be null and that propagates it, evaluating each operand once, and none after a null.
    protected Expression PropagateNull(
        Type type, IReadOnlyList<Expression> operands, IReadOnlyList<bool> propagates, Func<IReadOnlyList<Expression>, Expression> create)
    {
        var variables = new List<ParameterExpression>();
        var values = new List<Expression>();
        Expression? anyNull = null;
        for (var i = 0; i < operands.Count; i++)
        {
            if (!propagates[i] || !CanBeNull(operands[i]))
            {
                values.Add(operands[i]);
                continue;
            }

            var variable = Expression.Variable(operands[i].Type);
            var isNull = Expression.Equal(Expression.Assign(variable, operands[i]), Expression.Constant(null, variable.Type));
            variables.Add(variable);
            values.Add(variable.Type.IsNullableValueType() ? Expression.Property(variable, nameof(Nullable<int>.Value)) : variable);
            anyNull = anyNull is null ? isNull : Expression.OrElse(anyNull, isNull);
        }

        var result = create(values);
        if (anyNull is null)
        {
            return result;
        }

        var resultType = type == typeof(bool) ? type : type.MakeNullable();
        return Expression.Block(
            resultType,
            variables,
            Expression.Condition(
                anyNull,
                type == typeof(bool) ? Expression.Constant(false) : Expression.Constant(null, resultType),
                result.ConvertIfRequired(resultType)));
    }

    // If one of two values of the same type can be null, both have the nullable type.
    private static (Expression, Expression) Align(Expression left, Expression right)
        => left.Type != right.Type && left.Type.UnwrapNullableType() == right.Type.UnwrapNullableType()
            ? (left.ConvertIfRequired(left.Type.MakeNullable()), right.ConvertIfRequired(right.Type.MakeNullable()))
            : (left, right);

    // `(int?)(x.Score.Value + 1)` throws for a null, as in C#.
    private Expression? TryRead(Expression node)
    {
        var isValueOfNullable = node is MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } source } && source.Type.IsNullableValueType();
        return readValue(node, isValueOfNullable ? node.Type : node.Type.MakeNullable());
    }

    protected virtual Expression MarkUnresolved(Expression node)
    {
        Unresolved = true;
        return node;
    }
}
