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

using System.Linq;
using System.Linq.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Rewrites <c>Count()</c>, <c>LongCount()</c> and <c>Any()</c> over a <c>byte[]</c> to its <c>Length</c>. It is stored as binary data, and
/// not as an array, so the length is the only one of these that a query can read (#297).
/// </summary>
internal sealed class ByteArrayLengthRewriter : ExpressionVisitor
{
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = base.VisitMethodCall(node);
        if (visited is not MethodCallExpression { Arguments: [var argument] } call
            || call.Method.DeclaringType != typeof(Enumerable) && call.Method.DeclaringType != typeof(Queryable)
            || MongoExpressionTranslator.UnwrapAsQueryable(argument) is not { } bytes
            || bytes.Type != typeof(byte[]))
        {
            return visited;
        }

        var length = Expression.ArrayLength(bytes);
        return call.Method.Name switch
        {
            nameof(Enumerable.Count) => length,
            nameof(Enumerable.LongCount) => Expression.Convert(length, typeof(long)),
            nameof(Enumerable.Any) => Expression.GreaterThan(length, Expression.Constant(0)),
            _ => call
        };
    }
}
