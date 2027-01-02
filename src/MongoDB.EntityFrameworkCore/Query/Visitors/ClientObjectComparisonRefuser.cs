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

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// Refuses <c>==</c> and <c>!=</c> of tuples, anonymous objects and other objects that the query makes, in the part of a <c>Select</c> that the client
/// evaluates (#730). The server compares them by their members, as in a filter. The client would compare the references, which are always different.
/// </summary>
/// <remarks>Their <c>Equals</c> compares the members in C# too, and so does the operator of a record, so the client can answer these. An operator of the user's is for the client only.</remarks>
internal sealed class ClientObjectComparisonRefuser(Expression? query) : ExpressionVisitor
{
    protected override Expression VisitExtension(Expression node)
        => node is ShapedQueryExpression or StructuralTypeShaperExpression or ProjectionBindingExpression or NativeComputedLeafExpression
            ? node
            : base.VisitExtension(node);

    protected override Expression VisitBinary(BinaryExpression node)
        => node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && node.Method is null && IsComparisonOfObjects(node)
            ? throw QueryRefusal.Explicit(
                query,
                $"Objects of type '{node.Left.Type.ShortDisplayName()}' can't be compared in this part of a 'Select', which doesn't run on the server. "
                + "Compare their members, or compare the objects after 'AsEnumerable()'.")
            : base.VisitBinary(node);

    /// <summary>Whether <paramref name="node"/> compares two objects, of which the query makes at least one or which are tuples or anonymous objects.</summary>
    internal static bool IsComparisonOfObjects(Expression node)
    {
        var (left, right) = node switch
        {
            BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual } comparison => (comparison.Left, comparison.Right),
            MethodCallExpression { Method.Name: nameof(Equals), Object: { } receiver, Arguments: [var argument] } => (receiver, argument),
            MethodCallExpression { Method.Name: nameof(Equals), Object: null, Arguments: [var first, var second] } => (first, second),
            _ => (null, null)
        };
        return left is not null && right is not null && !IsNull(left) && !IsNull(right) && (IsObject(left) || IsObject(right));
    }

    private static bool IsNull(Expression node)
        => MemberOwnerType.StripCasts(node) is ConstantExpression { Value: null } or DefaultExpression;

    private static bool IsObject(Expression node)
        => MemberOwnerType.StripCasts(node) is var value
           && !value.Type.IsValueType
           && (MongoExpressionTranslator.IsMadeByQuery(value)
               || typeof(ITuple).IsAssignableFrom(value.Type)
               || MongoElementSelectorRewriter.IsAnonymousType(value.Type));
}
