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
using System.Linq.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites <c>x.Rank as int?</c> to the conversion it is when <c>Rank</c> is an <c>int</c>, which every translator handles, and <c>(bool)x.Flag</c> to
/// <c>x.Flag.Value</c> when <c>Flag</c> is a <c>bool?</c>: the translators remove conversions, and a condition must know that this one was there.
/// </summary>
internal sealed class NullableConversionRewriter : ExpressionVisitor
{
    protected override Expression VisitUnary(UnaryExpression node)
        => base.VisitUnary(node) switch
        {
            UnaryExpression { NodeType: ExpressionType.TypeAs } typeAs when Nullable.GetUnderlyingType(typeAs.Type) == typeAs.Operand.Type
                => Expression.Convert(typeAs.Operand, typeAs.Type),
            UnaryExpression { NodeType: ExpressionType.Convert, Method: null } cast when cast.Type == typeof(bool) && cast.Operand.Type == typeof(bool?)
                => Expression.Property(cast.Operand, nameof(Nullable<bool>.Value)),
            var visited => visited
        };
}
