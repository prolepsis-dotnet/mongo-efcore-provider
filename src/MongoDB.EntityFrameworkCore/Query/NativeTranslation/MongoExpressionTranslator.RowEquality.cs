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
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// <see cref="MongoExpressionTranslator"/> — <c>row.Equals(new { .. })</c> where the row is an anonymous object or a tuple
/// that an earlier stage built (<c>Select(..).Distinct().Where(r => r.Equals(..))</c>). Such types are equal when their members
/// are, so it becomes one comparison per member.
/// </summary>
internal sealed partial class MongoExpressionTranslator
{
    private bool TryTranslateRowEquality(MethodCallExpression call, [NotNullWhen(true)] out MongoExpression? result)
    {
        result = null;

        if (SelfParam is null
            || (DistinctAliasScope is null && ProjectedAliasScope is null)
            || call.Method.Name != nameof(Equals))
            return false;

        var (left, right) = call switch
        {
            { Object: { } receiver, Arguments: [var argument] } => (receiver, argument),
            { Object: null, Arguments: [var first, var second] } when IsEqualsOfFramework(call.Method) => (first, second),
            _ => (null, null)
        };

        if (left is null || right is null)
            return false;

        left = left.RemoveObjectConvert();
        right = right.RemoveObjectConvert();
        if (!ReferenceEquals(left, SelfParam))
            (left, right) = (right, left);

        // A System.Tuple's == is not involved: only Equals reaches here.
        if (!ReferenceEquals(left, SelfParam) || right.Type != left.Type)
            return false;

        var rowType = left.Type;
        var parameterName = NativeQueryParameter.TryGetQueryParameterName(right, out var name) ? name : null;
        // A construction, or an object captured from outside the query, of the row's own type.
        if (right is not NewExpression && parameterName is null)
            return false;

        string[] memberNames;
        if (rowType.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) && rowType.Name.Contains("AnonymousType"))
        {
            memberNames = rowType.GetConstructors()[0].GetParameters().Select(p => p.Name!).ToArray();
        }
        else if (typeof(ITuple).IsAssignableFrom(rowType) && rowType.GetGenericArguments().Length is > 0 and < 8)
        {
            memberNames = Enumerable.Range(1, rowType.GetGenericArguments().Length).Select(i => "Item" + i).ToArray();
        }
        else
        {
            return false;
        }

        for (var i = 0; i < memberNames.Length; i++)
        {
            var member = Expression.PropertyOrField(left, memberNames[i]);
            // A nested object or a collection has its own idea of equality, which a comparison of documents is not.
            if (member.Type != typeof(string)
                && (!member.Type.IsValueType || typeof(ITuple).IsAssignableFrom(member.Type)))
                return Decline(out result);

            Expression value;
            if (parameterName is not null)
                value = new CapturedRowMember(parameterName, rowType, memberNames[i], member.Type);
            else if (right is NewExpression construction && construction.Arguments.Count == memberNames.Length)
                value = construction.Arguments[i];
            else
                return Decline(out result);
            var comparison = TranslateComparisonCore(member, value, ExpressionType.Equal);
            if (comparison is null)
                return Decline(out result);

            result = result is null ? comparison : new MongoBinaryExpression(MongoBinaryOperator.AndAlso, result, comparison);
        }

        // A captured object may be null, which no row equals; its members are then read as null.
        if (parameterName is not null && !rowType.IsValueType && result is not null)
        {
            result = new MongoBinaryExpression(
                MongoBinaryOperator.AndAlso,
                new MongoParameterExpression(
                    NativeQueryParameter.CreateSyntheticName("row", Interlocked.Increment(ref _runtimeParameterSeed)),
                    forSerialization: null, valueType: typeof(bool), runtimeEvaluator: values => values[parameterName] is not null),
                result);
        }

        return result is not null;

        static bool Decline(out MongoExpression? declined)
        {
            declined = null;
            return false;
        }
    }

    // Read for each execution. A null row reads as null members; the conjunct above then keeps it from matching.
    private static MongoParameterExpression TranslateCapturedMember(CapturedRowMember member, IProperty? forSerialization)
    {
        var holder = Expression.Parameter(typeof(object));
        var read = Expression.Lambda<Func<object, object?>>(
            Expression.Convert(
                Expression.PropertyOrField(Expression.Convert(holder, member.RowType), member.MemberName), typeof(object)),
            holder).Compile();
        var parameterName = member.ParameterName;

        return new MongoParameterExpression(
            NativeQueryParameter.CreateSyntheticName("member", Interlocked.Increment(ref _runtimeParameterSeed)),
            forSerialization, valueType: member.Type,
            runtimeEvaluator: values => values[parameterName] is { } captured ? read(captured) : null);
    }

    // A member of a captured row, as a node of its own that only row equality creates: it is a value like a captured variable, so it
    // is serialized as the member it is compared with. A member of a captured object read anywhere else is not affected.
    private sealed class CapturedRowMember(string parameterName, Type rowType, string memberName, Type type) : Expression
    {
        public string ParameterName => parameterName;
        public Type RowType => rowType;
        public string MemberName => memberName;
        public override Type Type => type;
        public override ExpressionType NodeType => ExpressionType.Extension;
        protected override Expression VisitChildren(ExpressionVisitor visitor) => this;
    }
}
