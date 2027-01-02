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
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using MongoDB.EntityFrameworkCore.Query.Visitors.Dependencies;
using MongoDB.EntityFrameworkCore.Serializers;
using MongoDB.EntityFrameworkCore.Storage;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

/// <summary>
/// A query's native-execution disposition at the compile-time gate. A superset of
/// <see cref="Expressions.NativeRoute"/> that also accounts for a lifted-out vector search and the GroupBy+Join
/// decline. Streaming-vs-DOM (<c>AllPendingLookupsAreStreamable</c>) is a separate axis.
/// </summary>
internal enum NativeDisposition
{
    /// <summary>Build a native pipeline.</summary>
    Native,

    /// <summary>There is no native translation.</summary>
    Refused,

    /// <summary>As <see cref="Refused"/>, for a cause that the message names by itself.</summary>
    HardDecline
}

/// <inheritdoc/>
internal sealed class MongoShapedQueryCompilingExpressionVisitor : ShapedQueryCompilingExpressionVisitor
{
    private readonly Type _contextType;
    private readonly bool _threadSafetyChecksEnabled;
    private readonly BsonSerializerFactory _bsonSerializerFactory;

    /// <summary>
    /// Create a <see cref="MongoShapedQueryCompilingExpressionVisitor"/> with the required dependencies and compilation context.
    /// </summary>
    /// <param name="dependencies">The <see cref="ShapedQueryCompilingExpressionVisitorDependencies"/> used by this visitor.</param>
    /// <param name="mongoDependencies">MongoDB-specific dependencies used by this visitor.</param>
    /// <param name="queryCompilationContext">The <see cref="QueryCompilationContext"/> for this specific query.</param>
    public MongoShapedQueryCompilingExpressionVisitor(
        ShapedQueryCompilingExpressionVisitorDependencies dependencies,
        MongoShapedQueryCompilingExpressionVisitorDependencies mongoDependencies,
        QueryCompilationContext queryCompilationContext)
        : base(dependencies, queryCompilationContext)
    {
        _contextType = queryCompilationContext.ContextType;
        _threadSafetyChecksEnabled = dependencies.CoreSingletonOptions.AreThreadSafetyChecksEnabled;
        _bsonSerializerFactory = mongoDependencies.BsonSerializerFactory;
    }

#if !EF8
    /// <inheritdoc/>
    protected override Expression VisitExtension(Expression extensionExpression)
        => extensionExpression is MongoNonQueryExpression nonQueryExpression
            ? VisitNonQuery(nonQueryExpression)
            : base.VisitExtension(extensionExpression);

    private Expression VisitNonQuery(MongoNonQueryExpression nonQueryExpression)
    {
        var entityType = nonQueryExpression.SourceQuery.CollectionExpression.EntityType;

        // As for a query. Only the filter: a setter's value is evaluated once, which a new Guid is meant to be, and a lambda for one is
        // checked where the setter is built.
        if (nonQueryExpression.SourceQuery.CapturedExpression is { } captured)
        {
            NonDeterministicCalls.ThrowIfAnyNonDeterministic(MongoNonQueryExpression.UnwrapBulkOperator(captured));
        }

        if (nonQueryExpression.Strategy == MongoNonQueryExpression.BulkStrategy.TwoPhase)
        {
            // Two-phase needs the entity's _id key to project phase-1 targets and act by { _id: $in }.
            MongoBulkPlanBuilder.EnsureKeyOrThrow(entityType, nonQueryExpression);
        }

        // The plan closes over compile-time constants and is embedded in the compiled query; its delegates translate at
        // runtime and MongoBulkOperationExecutor (Storage) runs the writes.
        var plan = MongoBulkPlanBuilder.Create(
            entityType, _bsonSerializerFactory, nonQueryExpression);

        var executor = QueryCompilationContext.IsAsync
            ? MongoBulkExecuteAsyncMethodInfo
            : MongoBulkExecuteMethodInfo;

        return Expression.Call(
            null,
            executor,
            QueryCompilationContext.QueryContextParameter,
            Expression.Constant(plan));
    }

#endif

    /// <inheritdoc/>
    protected override Expression VisitShapedQuery(ShapedQueryExpression shapedQueryExpression)
    {
        try
        {
            return VisitShapedQueryOrDecline(shapedQueryExpression);
        }
        catch (NativeTranslationNotSupportedException exception) when (!exception.IsRefusal)
        {
            // Lowering, rendering or binding the shaper found what it can't do: say for which query.
            var compilationContext = (MongoQueryCompilationContext)QueryCompilationContext;
            var reason = shapedQueryExpression.QueryExpression is MongoQueryExpression query
                ? QueryLimitations.Explain(query, exception.Message, compilationContext.OriginalExpression)
                : exception.Message;
            throw QueryRefusal.Create(compilationContext.OriginalExpression, reason, exception);
        }
    }

    private Expression VisitShapedQueryOrDecline(ShapedQueryExpression shapedQueryExpression)
    {
        if (shapedQueryExpression.QueryExpression is not MongoQueryExpression { Select: { ClientDistinct: true } or { ClientContains: not null } } clientFinished)
        {
            return VisitNativeShapedQuery(shapedQueryExpression);
        }

        // The client finishes the rows of the query. What can't be lowered is refused first, as the query that was written.
        var select = clientFinished.Select;
        BuildNativeFactory(clientFinished);

        var rows = select.ClientContains is { } terminal
            ? shapedQueryExpression.UpdateShaperExpression(terminal.RowShaper).UpdateResultCardinality(ResultCardinality.Enumerable)
            : shapedQueryExpression;
        var finished = VisitNativeShapedQuery(rows);
        var rowType = finished.Type.GetInterfaces().Concat([finished.Type])
            .First(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)).GetGenericArguments()[0];

        if (select.ClientDistinct)
        {
            finished = Expression.Call(
                typeof(MongoClientOperators).GetMethod(nameof(MongoClientOperators.Distinct))!.MakeGenericMethod(rowType),
                finished,
                Expression.Constant(MadeTypeFinder.Find(shapedQueryExpression.ShaperExpression, QueryCompilationContext.Model), typeof(IReadOnlyDictionary<Type, IReadOnlyList<MemberInfo>>)));
        }

        if (select.ClientContains is { } contains)
        {
            finished = Expression.Call(
                typeof(MongoClientOperators).GetMethod(nameof(MongoClientOperators.Contains))!.MakeGenericMethod(rowType),
                QueryCompilationContext.QueryContextParameter,
                finished,
                BuildRuntimeValue(contains.Item, rowType));
        }

        return finished;
    }

    // `queryContext => value`: a constant, or the query parameter's value read from the context at execution.
    private static Expression BuildRuntimeValue(Expression item, Type valueType)
    {
        var queryContext = QueryCompilationContext.QueryContextParameter;
        var body = NativeQueryParameter.ReplaceQueryParameters(item, queryContext);

        if (body.Type != valueType)
        {
            body = Expression.Convert(body, valueType);
        }

        // The compiled form closes over nothing: the context is its parameter.
        var contextParameter = Expression.Parameter(typeof(QueryContext), "queryContext");
        body = new ParameterReplacer(queryContext, contextParameter).Visit(body);
        return Expression.Constant(Expression.Lambda(body, contextParameter).Compile(), typeof(Func<,>).MakeGenericType(typeof(QueryContext), valueType));
    }

    // The types of the objects that a selector makes, with the members that it sets. An object that can't be compared by those, nor by an `Equals` of its own, is
    // refused: a comparison of the references would keep every row (#752).
    private sealed class MadeTypeFinder(IModel model) : System.Linq.Expressions.ExpressionVisitor
    {
        private readonly Dictionary<Type, HashSet<MemberInfo>> _members = [];
        private readonly HashSet<Type> _unknown = [];
        private readonly HashSet<Type> _stored = [];

        public static IReadOnlyDictionary<Type, IReadOnlyList<MemberInfo>> Find(Expression shaper, IModel model)
        {
            var finder = new MadeTypeFinder(model);
            finder.Visit(shaper);
            // A stored object has more than the members that the query sets for one that it makes.
            finder._unknown.UnionWith(finder._members.Keys.Where(finder._stored.Contains));
            if (finder._unknown.FirstOrDefault(t => t.GetMethod(nameof(Equals), [typeof(object)])!.DeclaringType == typeof(object)) is { } type)
            {
                throw new NativeTranslationNotSupportedException(
                    $"'Distinct' can't compare the objects of type '{type.ShortDisplayName()}' that the query makes. Give each constructor parameter the name and the type of "
                    + "a readable member, set only members that can be read, or override 'Equals'.");
            }

            return finder._members.Where(t => !finder._unknown.Contains(t.Key)).ToDictionary(t => t.Key, IReadOnlyList<MemberInfo> (t) => t.Value.ToList());
        }

        protected override Expression VisitNew(NewExpression node)
        {
            Add(node.Type, node.Members ?? node.Constructor?.GetParameters().Select(p => MatchMember(node.Type, p)) ?? []);
            return base.VisitNew(node);
        }

        protected override Expression VisitMemberInit(MemberInitExpression node)
        {
            Add(node.Type, node.Bindings.Select(b => b is MemberAssignment ? b.Member : null));
            return base.VisitMemberInit(node);
        }

        // Also a member of a base class, which the constructor can set.
        private static MemberInfo? MatchMember(Type type, ParameterInfo parameter)
        {
            for (var declaring = type; declaring is not null; declaring = declaring.BaseType)
            {
                if (ConstructedRowMembers.RowTypeFinder.MatchMember(declaring, parameter) is { } member)
                    return member;
            }

            return null;
        }

        private void Add(Type type, IEnumerable<MemberInfo?> members)
        {
            // Compared by its items.
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                return;

            if (typeof(System.Collections.IEnumerable).IsAssignableFrom(type)
                || !ConstructedRowMembers.RowTypeFinder.IsRowType(type, model) && !model.FindEntityTypes(type).Any())
            {
                _unknown.Add(type);
                return;
            }

            if (!_members.TryGetValue(type, out var known))
                _members.Add(type, known = []);

            foreach (var member in members)
            {
                if (member is FieldInfo or PropertyInfo { GetMethod: not null })
                    known.Add(member);
                else
                    _unknown.Add(type);
            }
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is StructuralTypeShaperExpression)
                _stored.Add(node.Type);

            return node is ProjectionBindingExpression ? node : base.VisitExtension(node);
        }
    }

    private sealed class ParameterReplacer(ParameterExpression search, ParameterExpression replacement) : System.Linq.Expressions.ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
            => node == search ? replacement : node;
    }

    private Expression VisitNativeShapedQuery(ShapedQueryExpression shapedQueryExpression)
    {
        if (shapedQueryExpression.QueryExpression is not MongoQueryExpression mongoQueryExpression)
        {
            throw new NotSupportedException($" Unhandled expression node type '{nameof(shapedQueryExpression.QueryExpression)}'");
        }

        // A non-deterministic call (Random.Next, Guid.NewGuid) would be evaluated once and baked into the pipeline: refuse.
        NonDeterministicCalls.ThrowIfAnyNonDeterministic(mongoQueryExpression.CapturedExpression);

        if (ClassifyNativeDisposition(mongoQueryExpression) == NativeDisposition.HardDecline)
        {
            throw QueryRefusal.Explicit(
                ((MongoQueryCompilationContext)QueryCompilationContext).OriginalExpression,
                mongoQueryExpression.Select.IsGroupByWithJoin
                    ? "Query combines GroupBy with a Join, which can't be translated. Join first, or group in memory after 'AsEnumerable()'."
                    : $"{mongoQueryExpression.Select.DeclineReason} "
                      + (mongoQueryExpression.Select.HasUnreadableSetOperands
                          ? "The query has a set operation with an operand that joins another collection or reads one of a reference."
                          : "The query has a 'Distinct', a set operation or a 'GroupBy' over whole owned objects or complex values."));
        }

        var rootEntityType = mongoQueryExpression.CollectionExpression.EntityType;
        // The model doesn't find a shared-type entity by its CLR type, but the shaper of a whole entity knows it (`db.Set<Bag>("B")`).
        var projectedEntityType = QueryCompilationContext.Model.FindEntityType(
                                      shapedQueryExpression.ResultCardinality == ResultCardinality.Enumerable
                                          ? shapedQueryExpression.Type.TryGetItemType()!
                                          : shapedQueryExpression.Type)
                                  ?? (shapedQueryExpression.ShaperExpression.UnwrapIncludes() as StructuralTypeShaperExpression)?.StructuralType as IEntityType;

        // Whole-element owned SelectMany: the lowerer emits $unwind + $replaceRoot, so root the shaper at the owned type; each document is one element.
        // Must precede the projectedEntityType == null fallback: FindEntityType returns null for a shared-type owned element, but
        // InnerEntityType (from the navigation) is correct.
        // An aggregate over the elements (`Distinct().Count()`) returns a value.
        if (mongoQueryExpression.Select.WholeElementSource is { } wholeElementUnwind
            && mongoQueryExpression.Select.Route != NativeRoute.ScalarAggregate)
        {
            var elementType = wholeElementUnwind.InnerEntityType;
            return CompileShapedQuery(shapedQueryExpression, mongoQueryExpression, elementType,
                CreateDomBindingRemover(elementType, mongoQueryExpression));
        }

        // An entity the query constructs itself (`Select(o => new Order { Code = o.Code + "!" })`) has the entity's CLR type but is a projection:
        // it is bound and read as one, not materialized from the document. So is one of several joined entities (`Select(ti => ti.Inner ?? ti.Outer)`).
        // An owned entity (`Select(x => x.Address)`) is only ever a part of the root document; the lookup by CLR type finds it when the model uses the
        // type once (#224).
        // So is whatever the client evaluates, whatever the shape of its body (`Select(o => Make(o.Code))`): its values are not the document's.
        if (projectedEntityType == null
            || projectedEntityType.IsOwned()
            || mongoQueryExpression.Select.EvaluatesProjectionOnClient
            || (mongoQueryExpression.Select.Route == NativeRoute.Projection
                && shapedQueryExpression.ShaperExpression is MemberInitExpression or NewExpression or BinaryExpression or ConditionalExpression)
            || MongoQueryableMethodTranslatingExpressionVisitor.IsCastEntityShaper(shapedQueryExpression.ShaperExpression))
        {
            return VisitProjectedQuery(shapedQueryExpression, rootEntityType, mongoQueryExpression);
        }

        // Entity path. A bare join INNER leaf (Select(ti => ti.Inner)) is read from the whole document's _lookup_<Nav> field.
        return CompileShapedQuery(shapedQueryExpression, mongoQueryExpression, rootEntityType,
            CreateDomBindingRemover(rootEntityType, mongoQueryExpression),
            allowProjectionStreaming: true,
            allowWrappedEntityStreaming: true);
    }

    private MethodCallExpression VisitProjectedQuery(
        ShapedQueryExpression shapedQueryExpression,
        IEntityType rootEntityType,
        MongoQueryExpression mongoQueryExpression)
    {
        // A grouping with no bound aggregate projection still carries the placeholder GroupByShaperExpression, which VerifyNoClientConstant
        // would reject: surface the coverage decision first.
        if (mongoQueryExpression.Select.Route == NativeRoute.NotTranslated
            && shapedQueryExpression.ShaperExpression is GroupByShaperExpression)
        {
            throw Refusal(mongoQueryExpression, "The query groups without a supported aggregate projection.");
        }

        VerifyNoClientConstant(shapedQueryExpression.ShaperExpression);

        if (mongoQueryExpression.Select.Route == NativeRoute.GroupBy)
        {
            // A grouping's result documents are flat (`_id` parts and accumulators under their aliases), so a shaper that reads them only
            // through simple scalar reads streams like a scalar projection; any other read keeps the DOM shaper.
            return CompileShapedQuery(shapedQueryExpression, mongoQueryExpression, rootEntityType,
                CreateDomBindingRemover(rootEntityType, mongoQueryExpression),
                allowStreaming: false,
                allowProjectionStreaming: true);
        }

        if (mongoQueryExpression.Select.Route == NativeRoute.Projection)
        {
            return CompileShapedQuery(shapedQueryExpression, mongoQueryExpression, rootEntityType,
                CreateDomBindingRemover(rootEntityType, mongoQueryExpression),
                allowStreaming: false,
                allowProjectionStreaming: true);
        }

        if (mongoQueryExpression.Select.Route == NativeRoute.ScalarAggregate)
        {
            // BuildNativeFactory, which checks this for the other routes, isn't used here.
            if (mongoQueryExpression.HasJoinWithoutLookup)
            {
                throw Refusal(mongoQueryExpression, QueryRefusal.NoNativeTranslation);
            }

            var aggregateFactory = BuildPipeline(mongoQueryExpression);
            var cardinality = mongoQueryExpression.Select.Cardinality!;

            // Min/Max return a stored value, so a bare-property operand reads back through that property's serializer (enum, DateOnly, char,
            // Local-kind DateTime); a Local-kind DateTime reached through a ternary/coalesce reads back with that kind too.
            var minMaxOperand =
                cardinality is { Aggregate: MongoAggregateOperator.Min or MongoAggregateOperator.Max, Selector: { } operand }
                    ? operand
                    : null;
            var readProperty = minMaxOperand == null
                ? null
                : NativeAggregateReadBack.FindOperandProperty(mongoQueryExpression.Select, minMaxOperand);
            var dateTimeKind = readProperty == null && minMaxOperand != null
                ? NativeDateTimeKindReadBack.FindForAggregateOperand(mongoQueryExpression.Select, minMaxOperand)
                : null;
            // The greatest or least of local clock values has no property to read through, and is a local time.
            var scalarSerializer = RuntimeClock.IsReadAsLocalTime(shapedQueryExpression.ShaperExpression)
                ? cardinality.ResultType == typeof(DateTime?)
                    ? new MongoDB.Bson.Serialization.Serializers.NullableSerializer<DateTime>(
                        MongoDB.Bson.Serialization.Serializers.DateTimeSerializer.LocalInstance)
                    : (IBsonSerializer)MongoDB.Bson.Serialization.Serializers.DateTimeSerializer.LocalInstance
                : readProperty != null
                ? BsonSerializerFactory.CreateTypeSerializer(readProperty)
                : dateTimeKind != null
                    ? BsonSerializerFactory.CreateDateTimeSerializer(cardinality.ResultType, dateTimeKind.Value)
                    // A TimeOfDay is a number of ticks, which the default TimeSpan serializer reads. The driver maps the others to another type (#736).
                    : minMaxOperand != null
                      && (MongoDatePartExpression.IsTimeOfDay(minMaxOperand)
                          || cardinality.ResultType.UnwrapNullableType() is var resultType && (resultType == typeof(DateOnly) || resultType == typeof(TimeOnly)))
                        ? BsonSerializerFactory.CreateTypeSerializer(cardinality.ResultType)
                        : null;
            return Expression.Call(null,
                ExecuteAggregateMethodInfo.MakeGenericMethod(rootEntityType.ClrType, cardinality.ResultType),
                QueryCompilationContext.QueryContextParameter,
                Expression.Constant(rootEntityType),
                Expression.Constant(_bsonSerializerFactory),
                Expression.Constant(mongoQueryExpression),
                Expression.Constant(_contextType),
                Expression.Constant(_threadSafetyChecksEnabled),
                Expression.Constant(cardinality),
                Expression.Constant(aggregateFactory),
                Expression.Constant(
                    scalarSerializer,
                typeof(IBsonSerializer)));
        }

        // Native whole-entity ctor-wrap (`x => new SomeDto(x)`): stays on NativeRoute.WholeEntity with no $project; DOM only.
        // WholeEntity is Route's fallthrough answer, not an affirmative binding, so the shape is also checked (IsCtorWrappedEntityShaper).
        if (mongoQueryExpression.Select.Route == NativeRoute.WholeEntity
            && IsCtorWrappedEntityShaper(
                shapedQueryExpression.ShaperExpression, mongoQueryExpression.Select.HasClientWrappedWholeEntityShaper))
        {
            return CompileShapedQuery(shapedQueryExpression, mongoQueryExpression, rootEntityType,
                CreateDomBindingRemover(rootEntityType, mongoQueryExpression),
                allowStreaming: false,
                allowProjectionStreaming: true,
                allowWrappedEntityStreaming: true);
        }

        // A whole entity cast to another type: the same.
        if (mongoQueryExpression.Select.Route == NativeRoute.WholeEntity
            && MongoQueryableMethodTranslatingExpressionVisitor.IsCastEntityShaper(shapedQueryExpression.ShaperExpression))
        {
            return CompileShapedQuery(shapedQueryExpression, mongoQueryExpression, rootEntityType,
                CreateDomBindingRemover(rootEntityType, mongoQueryExpression),
                allowStreaming: false,
                allowProjectionStreaming: true,
                allowWrappedEntityStreaming: true);
        }

        // A selector the server can't evaluate as a whole: the pipeline returns whole documents, and the mixed reader evaluates the selector over them.
        if (mongoQueryExpression.Select is { EvaluatesProjectionOnClient: true, Route: NativeRoute.WholeEntity })
        {
            return CompileShapedQuery(shapedQueryExpression, mongoQueryExpression, rootEntityType,
                (bsonDoc, behavior) => new MongoMixedProjectionBindingRemovingExpressionVisitor(
                    rootEntityType, mongoQueryExpression, bsonDoc, behavior),
                allowStreaming: false);
        }

        throw Refusal(mongoQueryExpression, "The projection can't be computed by the server or read from the documents.");
    }

    /// <summary>
    /// True when <paramref name="shaperExpression"/> is a whole-entity wrap: a ctor-only DTO
    /// <see cref="NewExpression"/> (<c>Members == null</c>) over the entity shaper, an opaque client
    /// <see cref="MethodCallExpression"/> with exactly one operand being the entity shaper (possibly wrapped in
    /// <see cref="IncludeExpression"/>s), or a client-only body/construction around those. Narrows the
    /// <see cref="NativeRoute.WholeEntity"/> fallthrough route in <see cref="VisitProjectedQuery"/>.
    /// </summary>
    /// <remarks>
    /// The method-call and general arms share the emit side's shape rule (<see cref="NativeClientWholeEntityShape"/>). The general arm needs
    /// HasClientWrappedWholeEntityShaper so that a plain translatable tree isn't taken for one
    /// (Ternary_Null_Equals_Non_Numeric_First_Part).
    /// </remarks>
    private static bool IsCtorWrappedEntityShaper(Expression shaperExpression, bool hasClientWrappedWholeEntityShaper)
        => shaperExpression switch
        {
            NewExpression { Members: null, Arguments: [var ctorArgument] } => IsEntityShaperOperand(ctorArgument),
            MethodCallExpression methodCall => NativeClientWholeEntityShape.HasSoleWholeEntityOperand(
                methodCall, ClassifyClientWholeEntityShaperOperand),
            ConditionalExpression or BinaryExpression or UnaryExpression or MemberExpression
                or NewArrayExpression or ListInitExpression or MemberInitExpression or NewExpression
                when hasClientWrappedWholeEntityShaper =>
                NativeClientWholeEntityShape.IsClientOnlyTree(shaperExpression, ClassifyClientWholeEntityShaperOperand),
            _ => false
        };

    /// <summary>
    /// The read-side classifier for <see cref="NativeClientWholeEntityShape"/>: over the bound shaper the selector
    /// parameter has become the entity shaper. A <see cref="ProjectionBindingExpression"/> reads the row, so it
    /// classifies as <see cref="ClientWholeEntityOperand.Walk"/> and the walk declines it: resolved by its projection
    /// member off the whole raw document (no $project narrowed it), it would read null.
    /// </summary>
    internal static ClientWholeEntityOperand ClassifyClientWholeEntityShaperOperand(Expression node)
        => IsEntityShaperOperand(node)
            ? ClientWholeEntityOperand.WholeEntity
            : RowReadFinder.ReadsRow(node)
                ? ClientWholeEntityOperand.Walk
                : ClientWholeEntityOperand.EntityFree;

    private static bool IsEntityShaperOperand(Expression operand)
        => operand.UnwrapIncludes() is StructuralTypeShaperExpression;

    // Finds anything in a shaper subtree that reads the row: an entity shaper, a projection binding, or any other
    // extension node (conservatively, since it can't be proven row-free).
    private sealed class RowReadFinder : System.Linq.Expressions.ExpressionVisitor
    {
        private bool _found;

        internal static bool ReadsRow(Expression node)
        {
            var finder = new RowReadFinder();
            finder.Visit(node);
            return finder._found;
        }

        public override Expression? Visit(Expression? node)
        {
            if (_found || node == null)
            {
                return node;
            }

            if (node.NodeType == ExpressionType.Extension)
            {
                _found = true;
                return node;
            }

            return base.Visit(node);
        }
    }

    private static Func<ParameterExpression, QueryTrackingBehavior, System.Linq.Expressions.ExpressionVisitor>
        CreateDomBindingRemover(IEntityType entityType, MongoQueryExpression mongoQueryExpression)
        => (bsonDoc, behavior) => new MongoProjectionBindingRemovingExpressionVisitor(
            entityType, mongoQueryExpression, bsonDoc, behavior);

    private MethodCallExpression CompileShapedQuery(
        ShapedQueryExpression shapedQueryExpression,
        MongoQueryExpression mongoQueryExpression,
        IEntityType rootEntityType,
        Func<ParameterExpression, QueryTrackingBehavior, System.Linq.Expressions.ExpressionVisitor> createBindingRemover,
        bool allowStreaming = true,
        bool allowProjectionStreaming = false,
        bool allowWrappedEntityStreaming = false)
    {
        _shaperIncludes = IncludedNavigationFinder.Find(shapedQueryExpression.ShaperExpression);

        // An Include of a keyless entity has no key to join on: the DOM path reports it.
        if (rootEntityType.FindPrimaryKey() == null && _shaperIncludes.Count > 0)
        {
            allowStreaming = false;
            allowProjectionStreaming = false;
            allowWrappedEntityStreaming = false;
        }

        var bsonDocParameter = Expression.Parameter(typeof(BsonDocument), "bsonDoc");
        var trackingBehavior = QueryCompilationContext.QueryTrackingBehavior;

        // The gate is decided once at compile time; per execution the factory is only re-bound (factory.Build), so exactly one shaper is compiled.
        var nativeFactory = BuildNativeFactory(mongoQueryExpression);

        // The query makes new objects, so the client's part can't compare the instances. Entities are compared by key, which reads no owned data, so this comes
        // before the check for that data. What is left of other objects that the query makes is refused.
        var originalExpression = ((MongoQueryCompilationContext)QueryCompilationContext).OriginalExpression;
        var shaperBody = new ClientObjectComparisonRewriter(QueryCompilationContext.Model, originalExpression).Visit(shapedQueryExpression.ShaperExpression);
        shaperBody = new ClientObjectComparisonRefuser(originalExpression).Visit(shaperBody);

        // EF Core adds no Include for an entity that is in an object when a Distinct or a set operation follows. Every shaper is compiled here, so no
        // operator can return such an entity without its owned data. A Contains that the client finishes returns no entity, but a tracking query keeps them.
        if ((mongoQueryExpression.Select.ClientContains is null || trackingBehavior == QueryTrackingBehavior.TrackAll)
            && MissingOwnedDataFinder.Find(shaperBody) is { } missing)
        {
            throw QueryRefusal.Create(
                ((MongoQueryCompilationContext)QueryCompilationContext).OriginalExpression, QueryLimitations.EntityWithoutOwnedData(missing));
        }

        if (mongoQueryExpression.DropsOwnedIncludes
            && MissingOwnedDataFinder.FindOwnedValue(shaperBody, QueryCompilationContext.Model) is { } ownedValue)
        {
            throw QueryRefusal.Create(
                ((MongoQueryCompilationContext)QueryCompilationContext).OriginalExpression, QueryLimitations.OwnedObjectOfGroupFirst(ownedValue));
        }

        // The rows of `Posts.SelectMany(p => p.Notes)` carry the key of their owner and their position, which only the DOM shaper reads. The one-pass
        // shaper gives every row the same key, so with identity resolution they would all be the first one (#410).
        var resolvesOwnedRows = rootEntityType.IsOwned() && trackingBehavior != QueryTrackingBehavior.NoTracking;

        var streaming = allowStreaming
            && !resolvesOwnedRows
            && StreamingEligibility.IsEligible(rootEntityType, GetStreamingLookupCollections(mongoQueryExpression))
            // A bare join-INNER entity leaf (`Clients.Select(c => c.Company)`) materializes the joined entity, not the root, so
            // the root-typed streaming rewriter has no locals for it: DOM shaper.
            && !mongoQueryExpression.Select.HasBareJoinInnerEntityLeaf
            && AllPendingLookupsAreStreamable(mongoQueryExpression);

        if (trackingBehavior != QueryTrackingBehavior.NoTracking)
        {
            var untracked = MissingOwnedDataFinder.UntrackValueReads(shaperBody);

            // The cursor would read such an entity as one of the row's, and track it when the row is complete.
            allowProjectionStreaming &= untracked == shaperBody;
            shaperBody = untracked;
        }

        var bsonInjector = new BsonDocumentInjectingExpressionVisitor();
        shaperBody = bsonInjector.Visit(shaperBody);
#if EF8 || EF9
        var injectedBody = InjectEntityMaterializers(shaperBody);
#else
        var injectedBody = InjectStructuralTypeMaterializers(shaperBody);
#endif
        injectedBody = new DeferrableTrackingExpressionVisitor().Visit(injectedBody);

        // EF builds each complex property inline, reading its leaves as columns of the entity's value buffer; both
        // shapers below instead materialize it from its own stored element (ComplexTypeMaterializationBuilder).
        injectedBody = ComplexTypeMaterializationBuilder.MarkComplexPropertyAssignments(injectedBody);

        var standAloneStateManager = QueryCompilationContext.QueryTrackingBehavior ==
                                     QueryTrackingBehavior.NoTrackingWithIdentityResolution;

        if (streaming)
        {
            // One-pass "deserialize IS materialize": the compiled shaper reads one document off the cursor's IBsonReader and becomes the
            // output serializer's Deserialize body, so the cursor yields TEntity directly. Un-streamable shapes use the DOM shaper.
            var readerParameter = Expression.Parameter(typeof(IBsonReader), "__reader");
            var contextParameter = Expression.Parameter(typeof(BsonDeserializationContext), "__context");
            try
            {
                var trackedQuery = trackingBehavior is QueryTrackingBehavior.TrackAll
                    or QueryTrackingBehavior.NoTrackingWithIdentityResolution;
                // A reference a document must have (a required navigation to a collection the lookup matches by `_id`): the reader drops a row
                // whose lookup found nothing, so the pipeline need not filter on the server (see MongoUnwindStage.ClientFiltered).
                // A ThenInclude reads its parent's lookup, which the cursor must then see unwound by the server: it filters nothing itself.
                // Nor can it look for a document that a Distinct has removed from the rows: it would drop them all (#439).
                var referenceAliases = GetStreamingReferenceAliases(mongoQueryExpression);
                var requiredReferences = referenceAliases.Keys.Any(key => key.ParentAlias != null)
                    ? []
                    : mongoQueryExpression.GetPendingLookups()
                        .Where(lookup => lookup.CanBeFilteredOnClient && !mongoQueryExpression.Select.IsRemovedByDistinct(lookup))
                        .Select(lookup => lookup.Navigation!)
                        .ToList();
                var rewriter = new MongoStreamingEntityMaterializerRewriter(
                    rootEntityType, trackedQuery, GetStreamingLookupCollections(mongoQueryExpression), requiredReferences,
                    GetStreamingCollectionAliases(mongoQueryExpression), referenceAliases);
                var onePassBody = rewriter.Rewrite(injectedBody, readerParameter, contextParameter);

                var onePassLambda = Expression.Lambda(
                    onePassBody,
                    QueryCompilationContext.QueryContextParameter,
                    readerParameter,
                    contextParameter);
                var compiledOnePassShaper = onePassLambda.Compile(); // Func<QueryContext, IBsonReader, BsonDeserializationContext, TResult>

                // An untracked query's cursor yields the finished TResult, so the QueryingEnumerable shaper is identity. A tracked
                // query's yields MongoMaterializedRow<TResult>: the entity as constructed, plus the tracking left to do when the
                // enumerator reaches it, which the serializer's static RowShaper does. The output serializer is built per execution
                // (see ExecuteShapedQuery).
                var resultType = onePassLambda.ReturnType;
                Type rowType;
                object rowShaper;
                if (trackedQuery)
                {
                    rowType = typeof(MongoMaterializedRow<>).MakeGenericType(resultType);
                    rowShaper = typeof(MongoEntityMaterializerSerializer<>).MakeGenericType(resultType)
                        .GetField(nameof(MongoEntityMaterializerSerializer<object>.RowShaper))!.GetValue(null)!;
                }
                else
                {
                    rowType = resultType;
                    var rowParameter = Expression.Parameter(resultType, "row");
                    rowShaper = Expression.Lambda(
                        rowParameter, QueryCompilationContext.QueryContextParameter, rowParameter).Compile();
                }

                // The shaper returns no entity for a row it dropped, which the enumerator must skip. The pipeline stops filtering on the server
                // only when the shaper checks every required reference; otherwise it keeps its `$match`.
                Expression? isDropped = null;
                if (rewriter.RowDroppingReferences.Count > 0 && !resultType.IsValueType)
                {
                    var row = Expression.Parameter(rowType, "row");
                    isDropped = Expression.Constant(
                        Expression.Lambda(
                            Expression.Equal(
                                trackedQuery
                                    ? Expression.Property(row, nameof(MongoMaterializedRow<object>.Instance))
                                    : row,
                                Expression.Constant(null, resultType)),
                            row).Compile(),
                        typeof(Func<,>).MakeGenericType(rowType, typeof(bool)));

                    if (rewriter.RowDroppingReferences.Count == requiredReferences.Count)
                    {
                        mongoQueryExpression.FiltersReferenceLookupsOnClient = true;
                        nativeFactory = BuildNativeFactory(mongoQueryExpression);
                    }
                }

                return BuildExecuteCall(
                    rowType,
                    Expression.Constant(rowShaper),
                    resultType,
                    streaming: true,
                    onePassShaper: Expression.Constant(
                        compiledOnePassShaper,
                        typeof(Func<,,,>).MakeGenericType(
                            typeof(QueryContext), typeof(IBsonReader), typeof(BsonDeserializationContext), resultType)),
                    isDropped: isDropped);
            }
            catch (NativeTranslationNotSupportedException)
            {
                // Entity shape isn't streamable; use DOM. Only the rewriter's intended signal is
                // caught; any other exception surfaces.
                streaming = false;
            }
        }

        // A whole entity wrapped in client code (`x => new Dto(x)`) is read by the cursor as a whole entity; the wrapper runs per row at MoveNext.
        if (allowWrappedEntityStreaming
            && !resolvesOwnedRows
            && TryBuildWrappedEntityPlan(mongoQueryExpression, rootEntityType, injectedBody, trackingBehavior)
                is { } wrappedPlan)
        {
            return BuildProjectedRowsCall(wrappedPlan);
        }

        // A root-level owned collection of an untracked projection (`new { o.Code, o.Lines }`) is read by the cursor straight into a list of
        // its elements; the rest of the shaper is planned as any projection. If any part cannot be streamed, the DOM shaper below is used.
        if (allowProjectionStreaming
            && StreamedCollectionSubstituter.TryRewrite(
                    injectedBody, rootEntityType, mongoQueryExpression, trackingBehavior != QueryTrackingBehavior.NoTracking,
                    out var removedVariables,
                    out var narrowedArrays)
                is { } streamedBody
            && !bsonInjector.AllVariables.Except(removedVariables).Any()
            && MongoProjectionStreamingPlanner.TryPlan(
                    createBindingRemover(bsonDocParameter, trackingBehavior).Visit(streamedBody),
                    bsonDocParameter,
                    QueryCompilationContext.QueryContextParameter,
                    trackingBehavior != QueryTrackingBehavior.NoTracking,
                    nativeFactory.SingleOutputField)
                is { } streamedCollectionProjection)
        {
            // The shaper reads only the element fields its fused Selects need, so the pipeline may ship just those. The factory is rebuilt over the
            // narrowed projection.
            var narrowed = narrowedArrays
                .Select(array => (array.Alias, Replaced: mongoQueryExpression.Select.TryNarrowArrayProjection(array.Alias, array.ElementNames)))
                .Where(array => array.Replaced.HasValue)
                .ToList();
            if (narrowed.Count > 0)
            {
                nativeFactory = BuildNativeFactory(mongoQueryExpression);
            }

            return BuildProjectedRowsCall(streamedCollectionProjection);
        }

        var domShaperBody = createBindingRemover(
            bsonDocParameter, trackingBehavior).Visit(injectedBody);

        // A collection of an element of another collection can be read outside the lambda that has the element (#409).
        if (UnboundVariableFinder.HasUnboundVariable(domShaperBody, QueryCompilationContext.QueryContextParameter, bsonDocParameter))
        {
            throw new NativeTranslationNotSupportedException(
                "The projection of a collection that is nested in the elements of another collection can't be translated.");
        }

        // A scalar projection whose shaper reads the document only through simple scalar reads is read straight off the cursor into typed
        // slots instead of a BsonDocument per row; the same shaper runs per row over the slots. Anything else keeps the DOM shaper.
        if (allowProjectionStreaming
            && bsonInjector.AllVariables.Count == 0
            && MongoProjectionStreamingPlanner.TryPlan(
                    domShaperBody, bsonDocParameter, QueryCompilationContext.QueryContextParameter,
                    singleOutputField: nativeFactory.SingleOutputField)
                is { } streamingProjection)
        {
            return BuildProjectedRowsCall(streamingProjection);
        }

        var shaperLambda = Expression.Lambda(
            domShaperBody,
            QueryCompilationContext.QueryContextParameter,
            bsonDocParameter);
        var compiledShaper = shaperLambda.Compile();

        var projectedType = shaperLambda.ReturnType;

        return BuildExecuteCall(
            typeof(BsonDocument),
            Expression.Constant(compiledShaper),
            projectedType,
            streaming: false);

        MethodCallExpression BuildProjectedRowsCall(MongoProjectionStreamingPlanner.Plan plan)
            => Expression.Call(null,
                ExecuteProjectedRowsMethodInfo.MakeGenericMethod(plan.RowType, rootEntityType.ClrType, plan.ResultType),
                QueryCompilationContext.QueryContextParameter,
                Expression.Constant(rootEntityType),
                Expression.Constant(_bsonSerializerFactory),
                Expression.Constant(mongoQueryExpression),
                Expression.Constant(plan.Shaper),
                Expression.Constant(_contextType),
                Expression.Constant(_threadSafetyChecksEnabled),
                Expression.Constant(shapedQueryExpression.ResultCardinality),
                Expression.Constant(nativeFactory, typeof(MongoPipelineFactory)),
                Expression.Constant(plan.RowReader),
                Expression.Constant(plan.TracksEntities),
                Expression.Constant(plan.TracksEntities && standAloneStateManager));

        MethodCallExpression BuildExecuteCall(
            Type rowType, Expression compiledShaper, Type returnType, bool streaming, Expression? onePassShaper = null,
            Expression? isDropped = null)
            => Expression.Call(null,
                ExecuteShapedQueryMethodInfo.MakeGenericMethod(
                    rowType, rootEntityType.ClrType, returnType),
                QueryCompilationContext.QueryContextParameter,
                Expression.Constant(rootEntityType),
                Expression.Constant(_bsonSerializerFactory),
                Expression.Constant(mongoQueryExpression),
                compiledShaper,
                Expression.Constant(_contextType),
                Expression.Constant(standAloneStateManager),
                Expression.Constant(_threadSafetyChecksEnabled),
                Expression.Constant(shapedQueryExpression.ResultCardinality),
                Expression.Constant(nativeFactory, typeof(MongoPipelineFactory)),
                Expression.Constant(streaming),
                onePassShaper ?? Expression.Constant(
                    null,
                    typeof(Func<,,,>).MakeGenericType(
                        typeof(QueryContext), typeof(IBsonReader), typeof(BsonDeserializationContext), returnType)),
                isDropped ?? Expression.Constant(null, typeof(Func<,>).MakeGenericType(rowType, typeof(bool))));
    }

    // Whether an entity shaper reads the row's own document. A joined entity of the root's own type (a self-reference such as `e.Manager`)
    // is another entity, in a document of its own that may not be there. The document a shaper reads is what it assigns to its document variable.
    private static bool ReadsRootDocument(MongoQueryExpression queryExpression, Expression shaper)
    {
        while (shaper is IncludeExpression include)
        {
            shaper = include.EntityExpression;
        }

        return shaper is BlockExpression
               {
                   Expressions: [BinaryExpression { NodeType: ExpressionType.Assign, Right: UnaryExpression { NodeType: ExpressionType.TypeAs } assigned }, ..]
               }
               && StreamedCollectionSubstituter.TryGetEntityProjection(queryExpression, assigned.Operand, out _)
                   is { ParentAccessExpression: RootReferenceExpression };
    }

    // The one-pass form of a whole entity wrapped in client code: the cursor yields the entity (or, tracked, the entity with its deferred
    // tracking), and the shaper replays the tracking and runs the wrapper around the resulting entity.
    private MongoProjectionStreamingPlanner.Plan? TryBuildWrappedEntityPlan(
        MongoQueryExpression mongoQueryExpression,
        IEntityType rootEntityType,
        Expression injectedBody,
        QueryTrackingBehavior trackingBehavior)
    {
        if (!StreamingEligibility.IsEligible(rootEntityType, GetStreamingLookupCollections(mongoQueryExpression))
            || mongoQueryExpression.Select.HasBareJoinInnerEntityLeaf
            || !AllPendingLookupsAreStreamable(mongoQueryExpression))
        {
            return null;
        }

        var locator = new WholeEntityLocator(rootEntityType.ClrType);
        locator.Visit(injectedBody);

        // The wrapper may use the entity more than once (`new Dto(c) { City = c.City }`), each use its own materializer block. This route has
        // no `$project` and reads one entity from the row's own document, so (ReadsRootDocument) every block must read that. The block that
        // carries the Includes (at most one may) is the entity; the others are only less complete views of it. A ThenInclude the rewriter is
        // not given the plans for throws NativeTranslationNotSupportedException below, and the query keeps the DOM shaper.
        if (locator.Found.Count == 0
            || locator.Found.Any(found => found.Type != locator.Found[0].Type)
            || locator.Found.Count(found => found is IncludeExpression) > 1
            || locator.Found.Any(found => !ReadsRootDocument(mongoQueryExpression, found)))
        {
            return null;
        }

        var entityShaper = locator.Found.FirstOrDefault(found => found is IncludeExpression) ?? locator.Found[0];
        var tracked = trackingBehavior is QueryTrackingBehavior.TrackAll or QueryTrackingBehavior.NoTrackingWithIdentityResolution;
        var entityType = entityShaper.Type;
        var reader = Expression.Parameter(typeof(IBsonReader), "__reader");
        var context = Expression.Parameter(typeof(BsonDeserializationContext), "__context");

        Expression onePass;
        try
        {
            onePass = new MongoStreamingEntityMaterializerRewriter(
                    rootEntityType, tracked, GetStreamingLookupCollections(mongoQueryExpression), collectionAliases: GetStreamingCollectionAliases(mongoQueryExpression))
                .Rewrite(entityShaper, reader, context);
        }
        catch (NativeTranslationNotSupportedException)
        {
            return null;
        }

        var queryContext = QueryCompilationContext.QueryContextParameter;
        Type rowType;
        Expression readerBody;
        Expression entityOfRow;
        ParameterExpression row;
        if (tracked)
        {
            rowType = typeof(MongoMaterializedRow<>).MakeGenericType(entityType);
            row = Expression.Parameter(rowType, "row");
            var mongoQueryContext = Expression.Convert(queryContext, typeof(MongoQueryContext));
            var entity = Expression.Variable(entityType, "entity");
            readerBody = Expression.Block(
                rowType,
                [entity],
                Expression.Call(mongoQueryContext, typeof(MongoQueryContext).GetMethod(nameof(MongoQueryContext.BeginDeferral), BindingFlags.NonPublic | BindingFlags.Instance)!),
                Expression.Assign(entity, onePass),
                Expression.New(
                    rowType.GetConstructor([entityType, typeof(object)])!,
                    entity,
                    Expression.Call(
                        mongoQueryContext,
                        typeof(MongoQueryContext).GetMethod(nameof(MongoQueryContext.EndDeferral), BindingFlags.NonPublic | BindingFlags.Instance)!,
                        Expression.Convert(entity, typeof(object)))));

            var rowShaper = typeof(MongoEntityMaterializerSerializer<>).MakeGenericType(entityType)
                .GetField(nameof(MongoEntityMaterializerSerializer<object>.RowShaper))!.GetValue(null)!;
            entityOfRow = Expression.Invoke(Expression.Constant(rowShaper), queryContext, row);
        }
        else
        {
            rowType = entityType;
            row = Expression.Parameter(rowType, "row");
            readerBody = onePass;
            entityOfRow = row;
        }

        Expression wrapper;
        if (locator.Found.Count == 1)
        {
            wrapper = ReplacingExpressionVisitor.Replace(entityShaper, entityOfRow, injectedBody);
        }
        else
        {
            // Read the row once (a tracked row's tracking is replayed when it is read), then use it everywhere the entity was.
            var sharedEntity = Expression.Variable(entityType, "sharedEntity");
            wrapper = injectedBody;
            foreach (var found in locator.Found)
            {
                wrapper = ReplacingExpressionVisitor.Replace(found, sharedEntity, wrapper);
            }

            wrapper = Expression.Block(wrapper.Type, [sharedEntity], Expression.Assign(sharedEntity, entityOfRow), wrapper);
        }

        var shaper = Expression.Lambda(wrapper, queryContext, row).Compile();
        var rowReader = Expression.Lambda(readerBody, queryContext, reader, context).Compile();

        return new MongoProjectionStreamingPlanner.Plan(rowType, shaper, rowReader, injectedBody.Type, TracksEntities: tracked);
    }

    /// <summary>The compile-time gate: the pipeline of a query that returns rows, or a refusal that says why there is none.</summary>
    private MongoPipelineFactory BuildNativeFactory(MongoQueryExpression mongoQueryExpression)
        // Scalar aggregates are built by VisitProjectedQuery. An unbound vector search is refused here, so the lowerer is never reached without a
        // $vectorSearch slot.
        => ClassifyNativeDisposition(mongoQueryExpression) != NativeDisposition.Native
           || mongoQueryExpression.Select.Route == NativeRoute.ScalarAggregate
            ? throw Refusal(mongoQueryExpression, QueryRefusal.NoNativeTranslation)
            : BuildPipeline(mongoQueryExpression);

    private static MongoPipelineFactory BuildPipeline(MongoQueryExpression mongoQueryExpression)
        => MongoPipelineFactory.Create(new MongoSelectLowerer().Lower(mongoQueryExpression), new MongoQueryLanguageRenderer());

    // Runs a native scalar-aggregate pipeline with the empty-input contract. Returns ScalarAggregateEnumerable (sync + async) because EF picks
    // Single or SingleAsync by IsAsync and SingleAsync needs an IAsyncEnumerable<TResult>. Nothing runs until the first MoveNext, where the
    // cancellation token, concurrency detector and QueryCanceled/QueryIterationFailed logging apply as they do for QueryingEnumerable.
    private static ScalarAggregateEnumerable<TResult> ExecuteAggregate<TEntity, TResult>(
        QueryContext queryContext,
        IReadOnlyEntityType entityType,
        BsonSerializerFactory bsonSerializerFactory,
        MongoQueryExpression queryExpression,
        Type contextType,
        bool threadSafetyChecksEnabled,
        MongoCardinality cardinality,
        MongoPipelineFactory nativeFactory,
        IBsonSerializer? kindAwareScalarSerializer)
        => new((MongoQueryContext)queryContext, contextType, threadSafetyChecksEnabled,
            () => ComputeAggregate<TEntity, TResult>(
                queryContext, entityType, bsonSerializerFactory, queryExpression, cardinality, nativeFactory, kindAwareScalarSerializer));

    private static TResult ComputeAggregate<TEntity, TResult>(
        QueryContext queryContext,
        IReadOnlyEntityType entityType,
        BsonSerializerFactory bsonSerializerFactory,
        MongoQueryExpression queryExpression,
        MongoCardinality cardinality,
        MongoPipelineFactory nativeFactory,
        IBsonSerializer? kindAwareScalarSerializer)
    {
        var (mongoQueryContext, executableQuery) = TranslateQuery<TEntity>(
            queryContext, entityType, bsonSerializerFactory, queryExpression, ResultCardinality.Single,
            nativeFactory, streaming: false);

        // Execute sends the query, and sets this before it does.
        Action? log = null;
        TResult value;
        try
        {
            using var rows = mongoQueryContext.MongoClient
                .Execute<BsonDocument>(executableQuery, out log)
                .GetEnumerator();

            if (rows.MoveNext())
            {
                var doc = rows.Current;
                NativeAggregateReadBack.ThrowIfNullRow(cardinality, doc);

                // A non-nullable Min/Max reduced {_v: operand} documents: a MISSING winner reads default and a null one
                // throws; a value reads like a bare reduction's.
                var wrapped = NativeAggregateReadBack.ReducesWrappedValue(cardinality);
                var wrappedValue = wrapped ? NativeAggregateReadBack.ReadWrappedValue(doc[BsonValueSerializer.ScalarField], typeof(TResult)) : null;

                // Any/All are presence-only: Any's $match holds the predicate; All's holds the negated predicate,
                // so a surviving row means All is false.
                if (cardinality.PresenceOnly)
                {
                    value = (TResult)cardinality.PresentValue!;
                }
                else if (wrapped && wrappedValue is null)
                {
                    value = default!;
                }
                else
                {
                    var scalarDoc = wrapped ? new BsonDocument(BsonValueSerializer.ScalarField, wrappedValue) : doc;
                    value = kindAwareScalarSerializer != null
                        ? DeserializeKindAwareScalar<TResult>(scalarDoc, kindAwareScalarSerializer)
                        : DeserializeScalar<TResult>(scalarDoc);
                }
            }
            else
            {
                value = cardinality.EmptyBehavior switch
                {
                    MongoEmptyAggregateBehavior.DefaultValue => (TResult)cardinality.EmptyValue!,
                    MongoEmptyAggregateBehavior.ReturnNull => default!,
                    MongoEmptyAggregateBehavior.Throw => throw new InvalidOperationException(
                        "Sequence contains no elements"),
                    _ => throw new InvalidOperationException("Sequence contains no elements")
                };
            }
        }
        finally
        {
            log?.Invoke();
        }

        return value;
    }

    private sealed class ScalarAggregateEnumerable<T>(
        MongoQueryContext queryContextArg,
        Type contextTypeArg,
        bool threadSafetyChecksEnabledArg,
        Func<T> computeArg) : IEnumerable<T>, IAsyncEnumerable<T>
    {
        private readonly MongoQueryContext queryContext = queryContextArg;
        private readonly Type contextType = contextTypeArg;
        private readonly bool threadSafetyChecksEnabled = threadSafetyChecksEnabledArg;
        private readonly Func<T> compute = computeArg;

        public IEnumerator<T> GetEnumerator()
            => new Enumerator(this, default, isAsync: false);

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public IAsyncEnumerator<T> GetAsyncEnumerator(System.Threading.CancellationToken cancellationToken = default)
            => new Enumerator(this, cancellationToken, isAsync: true);

        private sealed class Enumerator(ScalarAggregateEnumerable<T> owner, System.Threading.CancellationToken cancellationToken, bool isAsync)
            : IEnumerator<T>, IAsyncEnumerator<T>
        {
            private readonly IConcurrencyDetector? _concurrencyDetector =
                owner.threadSafetyChecksEnabled ? owner.queryContext.ConcurrencyDetector : null;

            private bool _done;

            public T Current { get; private set; } = default!;

            object? System.Collections.IEnumerator.Current => Current;

            public bool MoveNext()
            {
                try
                {
                    using var _ = _concurrencyDetector?.EnterCriticalSection();

                    if (isAsync)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    if (_done)
                    {
                        Current = default!;
                        return false;
                    }

                    _done = true;

#if !EF8
#pragma warning disable EF9101
                    EntityFrameworkMetricsData.ReportQueryExecuting();
#pragma warning restore EF9101
#else
                    EntityFrameworkEventSource.Log.QueryExecuting();
#endif

                    Current = owner.compute();
                    return true;
                }
                catch (Exception exception)
                {
                    var logger = owner.queryContext.QueryLogger;
                    if (isAsync
                            ? owner.queryContext.ExceptionDetector.IsCancellation(exception, cancellationToken)
                            : owner.queryContext.ExceptionDetector.IsCancellation(exception))
                    {
                        logger.QueryCanceled(owner.contextType);
                    }
                    else
                    {
                        logger.QueryIterationFailed(owner.contextType, exception);
                    }

                    throw;
                }
            }

            public ValueTask<bool> MoveNextAsync()
            {
                try
                {
                    return new ValueTask<bool>(MoveNext());
                }
                catch (Exception exception)
                {
                    return new ValueTask<bool>(Task.FromException<bool>(exception));
                }
            }

            public void Reset() => throw new NotSupportedException();

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => default;
        }
    }

    // Reads a Min/Max "v" field holding a Local-kind DateTime property's stored value through the TResult serializer
    // with that property's kind (BsonTypeMapper would return Kind=Utc), built at compile time. BSON null is Min/Max over
    // all-null values (see ReadNullScalar).
    private static TResult DeserializeKindAwareScalar<TResult>(BsonDocument doc, IBsonSerializer serializer)
    {
        var bsonValue = doc[BsonValueSerializer.ScalarField];
        if (bsonValue.IsBsonNull)
        {
            return ReadNullScalar<TResult>();
        }

        var serializationInfo = new BsonSerializationInfo(BsonValueSerializer.ScalarField, serializer, serializer.ValueType);
        var value = serializationInfo.DeserializeValue(bsonValue);

        // The property's serializer yields its own CLR type (e.g. int? for a Max over an int? property); TResult may
        // differ only by nullability.
        return value is TResult typed
            ? typed
            : (TResult)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(TResult)) ?? typeof(TResult));
    }

    // A non-empty aggregate's BSON null: null for a nullable/reference TResult. For a non-nullable value type it is an Average with no numeric
    // row (malformed document): throw EF's "Nullable object must have a value.", not read 0.
    private static TResult ReadNullScalar<TResult>()
        => typeof(TResult).IsValueType && Nullable.GetUnderlyingType(typeof(TResult)) is null
            ? throw new InvalidOperationException(RuntimeNullableValueMessage.Text)
            : default!;

    private static TResult DeserializeScalar<TResult>(BsonDocument doc)
    {
        var bsonValue = doc[BsonValueSerializer.ScalarField];
        var mapped = BsonTypeMapper.MapToDotNetValue(bsonValue);

        // A non-empty aggregate can yield BSON null (e.g. Min over all-null values); Convert.ChangeType throws for null.
        if (mapped is null)
        {
            return ReadNullScalar<TResult>();
        }

        var targetType = Nullable.GetUnderlyingType(typeof(TResult)) ?? typeof(TResult);
        var converted = targetType.IsInstanceOfType(mapped) ? mapped : ConvertNumericNarrowing(mapped, targetType);

        return (TResult)converted!;
    }

    // $sum widens past int32/int64 server-side. LINQ's Sum is checked, so a total that doesn't fit the CLR type throws OverflowException
    // (divergence: a total overflowing only in an intermediate partial sum would have thrown in BCL Sum).
    private static object ConvertNumericNarrowing(object mapped, Type targetType) => mapped switch
    {
        long l when targetType == typeof(int) => checked((int)l),
        double d when targetType == typeof(int) => checked((int)d),
        double d when targetType == typeof(long) => checked((long)d),
        // `Select(o => o.Level ?? Level.Low).Max()`
        int or long when targetType.IsEnum => Enum.ToObject(targetType, mapped),
        _ => Convert.ChangeType(mapped, targetType)
    };

    private NativeTranslationNotSupportedException Refusal(MongoQueryExpression mongoQueryExpression, string otherwise)
    {
        var original = ((MongoQueryCompilationContext)QueryCompilationContext).OriginalExpression;
        return QueryRefusal.Create(
            original, QueryLimitations.Explain(mongoQueryExpression, mongoQueryExpression.Select.DeclineReason ?? otherwise, original));
    }

    /// <summary>
    /// The single source of truth for the is-native gate decision. Pure, so it is unit-testable.
    /// </summary>
    internal static NativeDisposition ClassifyNativeDisposition(
        NativeRoute route,
        bool isHardDecline,
        bool hasUnboundVectorSearch,
        bool hasJoinWithoutLookup)
    {
        if (isHardDecline)
        {
            return NativeDisposition.HardDecline;
        }

        if (route == NativeRoute.NotTranslated || hasUnboundVectorSearch || hasJoinWithoutLookup)
        {
            return NativeDisposition.Refused;
        }

        return NativeDisposition.Native;
    }

    /// <summary>
    /// Gathers the is-native signals from <paramref name="q"/> and classifies. Vector search presence is read
    /// from the captured chain (the call is lifted out before the Select is built) and paired with the bound slot.
    /// </summary>
    internal static NativeDisposition ClassifyNativeDisposition(MongoQueryExpression q)
        => ClassifyNativeDisposition(
            q.Select.Route,
            q.Select.IsHardDecline,
            q.CapturedExpression.ContainsVectorSearch() && q.Select.VectorSearch is null,
            q.HasJoinWithoutLookup);

    /// <summary>
    /// Streaming gate: whether every pending lookup is one the streaming reader reads (a reference from a root-level
    /// <c>_lookup_&lt;Nav&gt;</c> field, a collection Include's array, a ThenInclude) or one it can skip because no shaper reads it
    /// (<see cref="IsUnreadLookup"/>). A lookup that is neither stays on DOM.
    /// <para>
    /// Also not streamable when the looked-up target has an eager-loaded (e.g. owned) navigation of its own:
    /// <c>MongoStreamingEntityMaterializerRewriter</c> would throw, whereas DOM handles it.
    /// </para>
    /// </summary>
    private bool AllPendingLookupsAreStreamable(MongoQueryExpression mongoQueryExpression)
    {
        var referenceLookups = mongoQueryExpression.GetPendingLookups();

        if (mongoQueryExpression.IsJoinQuery
            && referenceLookups.Count < mongoQueryExpression.InnerCollections.Count)
        {
            return false;
        }

        // TargetEntityType, not Navigation.TargetEntityType: a navigation-less Join hop is also a streamable
        // reference, and its Navigation is null.
        return referenceLookups.All(lookup =>
            lookup.IsStreamableReference
            || IsFlattenedCollectionJoin(lookup)
            || IsStreamableCollectionLookup(lookup, mongoQueryExpression.CollectionExpression.EntityType)
            || IsStreamableThenIncludeLookup(lookup, referenceLookups)
            || IsUnreadLookup(lookup));
    }

    /// <summary>
    /// A <c>$lookup</c> that is in the pipeline for the query's own sake and that no shaper reads: a join (<c>ForceUnwind</c>: it contributes rows and a
    /// document under its alias the whole-entity reader skips, including a hop onto an earlier join's output), or an array a predicate, ordering or
    /// aggregate uses (a correlated keyed array, the unfiltered array behind a <c>Count</c>). An Include is never one of these: a reference or collection
    /// the shaper includes is one of the shapes above, or the reader declines it.
    /// </summary>
    private bool IsUnreadLookup(LookupExpression lookup)
        => (lookup.ForceUnwind && !(lookup.Navigation is { } navigation && _shaperIncludes.Contains(navigation)))
           || lookup.IsBareCountSizeSource
           || (lookup.IsCorrelatedArraySource && !lookup.ForceUnwind);

    // The navigations the query's shaper includes, found when the shaper is compiled.
    private HashSet<INavigationBase> _shaperIncludes = [];

    private sealed class IncludedNavigationFinder : System.Linq.Expressions.ExpressionVisitor
    {
        private readonly HashSet<INavigationBase> _found = [];

        public static HashSet<INavigationBase> Find(Expression shaper)
        {
            var finder = new IncludedNavigationFinder();
            finder.Visit(shaper);
            return finder._found;
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is IncludeExpression { Navigation: { } navigation })
            {
                _found.Add(navigation);
            }

            return base.VisitExtension(node);
        }
    }

    /// <summary>
    /// A <c>ThenInclude</c> the streaming reader can read off a streamable reference Include (<c>Include(d =&gt; d.Order).ThenInclude(o =&gt; o.Customer)</c>):
    /// <list type="bullet">
    /// <item>a reference with a lookup of its own at the document's root, whose key is a field of its parent's target
    /// (<c>_lookup_Order.CustomerID</c>), or</item>
    /// <item>a collection read from an array inside its parent's target (<c>_lookup_Customer._lookup_Orders</c>).</item>
    /// </list>
    /// Either is plain (no pipeline, not unwound) and sits at the alias its navigation names, under its parent's alias; the parent is itself streamable.
    /// </summary>
    private static bool IsStreamableThenIncludeLookup(LookupExpression lookup, IReadOnlyList<LookupExpression> all)
        => FindThenIncludeParent(lookup, all) != null;

    private static LookupExpression? FindThenIncludeParent(LookupExpression lookup, IReadOnlyList<LookupExpression> all)
    {
        if (lookup.Navigation is not { } navigation
            || lookup.IsCorrelatedArraySource
            || lookup.HasPipeline
            || navigation.TargetEntityType.IsOwned()
            || !StreamingEligibility.IsEligibleLookupElement(navigation.TargetEntityType))
        {
            return null;
        }

        var alias = LookupExpression.GetLookupAlias(navigation);
        foreach (var parent in all)
        {
            if (parent == lookup || parent.Navigation is not { IsCollection: false } parentNavigation)
            {
                continue;
            }

            if (!(navigation.DeclaringEntityType.IsAssignableFrom(parentNavigation.TargetEntityType)
                  || IsOwnedWithin(navigation.DeclaringEntityType, parentNavigation.TargetEntityType))
                || !(parent.IsStreamableReference || IsStreamableThenIncludeLookup(parent, all)))
            {
                continue;
            }

            if (navigation.IsCollection
                    ? !lookup.ForceUnwind && lookup.As == parent.As + "." + alias
                    : IsLookupAliasOf(lookup.As, alias) && lookup.LocalField.StartsWith(parent.As + ".", StringComparison.Ordinal))
            {
                return parent;
            }
        }

        return null;
    }

    /// <summary>
    /// A join onto a collection navigation (<c>Customers.Join(Orders, …)</c>): the <c>$lookup</c> is unwound, so each row carries one joined document under
    /// its alias. The whole-entity shaper reads the root document only and skips that element; a join's inner entity that a query returns is read as a
    /// projection leaf instead (<c>HasBareJoinInnerEntityLeaf</c>), never by this shaper.
    /// </summary>
    private static bool IsFlattenedCollectionJoin(LookupExpression lookup)
        => lookup is { Navigation.IsCollection: true, ForceUnwind: true, HasPipeline: false, IsCorrelatedArraySource: false };

    // The alias a navigation's lookup has, or that with the suffix `AddLookup` gives a second lookup of the same navigation (`_lookup_Leaf_1`).
    private static bool IsLookupAliasOf(string actual, string alias)
        => actual == alias
           || (actual.StartsWith(alias + "_", StringComparison.Ordinal) && actual.Length > alias.Length + 1
               && actual.AsSpan(alias.Length + 1).IndexOfAnyExceptInRange('0', '9') < 0);

    /// <summary>
    /// The alias of the lookup of each included reference, by the alias of the lookup its key is read from (<see langword="null"/> for the root) and
    /// the navigation.
    /// </summary>
    internal static IReadOnlyDictionary<(string? ParentAlias, INavigation Navigation), string> GetStreamingReferenceAliases(
        MongoQueryExpression mongoQueryExpression)
    {
        var lookups = mongoQueryExpression.GetPendingLookups();
        var aliases = new Dictionary<(string?, INavigation), string>();

        // A join of the query can have the navigation of an Include, and its document can be another one, so the Include's comes last.
        foreach (var lookup in lookups.OrderBy(lookup => lookup.IsIncluded))
        {
            if (lookup.Navigation is { IsCollection: false } navigation)
            {
                aliases[(lookup.IsStreamableReference ? null : FindThenIncludeParent(lookup, lookups)?.As, navigation)] = lookup.As;
            }
        }

        return aliases;
    }

    // Whether `owned` is owned, through a chain of owned references, by `owner` (a ThenInclude through an owned navigation: `b.Address.Region`).
    private static bool IsOwnedWithin(IEntityType owned, IEntityType owner)
    {
        for (var current = owned; current.IsOwned();)
        {
            if (current.FindOwnership() is not { IsUnique: true, PrincipalEntityType: var principal })
            {
                return false;
            }

            if (owner.IsAssignableFrom(principal))
            {
                return true;
            }

            current = principal;
        }

        return false;
    }

    /// <summary>
    /// A collection Include the streaming reader can read: a plain (no pipeline, not unwound, not renamed) <c>$lookup</c> array at the
    /// navigation's own alias, off the root entity, whose target is a plain entity (see <see cref="StreamingEligibility.IsEligibleLookupElement"/>).
    /// Filtered or paged includes (a pipeline), ThenInclude (a prefixed, transitive lookup) and correlated arrays are none of these and stay DOM.
    /// </summary>
    private static bool IsStreamableCollectionLookup(LookupExpression lookup, IEntityType rootEntityType)
        => lookup is { Navigation: { IsCollection: true } navigation, IsCorrelatedArraySource: false, ForceUnwind: false }
           && IsPlainOrPagedOrNestedCollectionArray(lookup, navigation)
           && !navigation.TargetEntityType.IsOwned()
           && navigation.DeclaringEntityType.IsAssignableFrom(rootEntityType)
           && StreamingEligibility.IsEligibleLookupElement(navigation.TargetEntityType);

    // The array sits at the navigation's own alias, unwound by nothing. A sub-pipeline is admitted only when it came from a sorted or paged
    // Include or from ThenInclude's nested lookups: neither changes what an element looks like, so the same reader applies. The others
    // (a discriminator narrowing, a correlated reducer, a filtered join) stay on the DOM shaper.
    private static bool IsPlainOrPagedOrNestedCollectionArray(LookupExpression lookup, INavigation navigation)
        => lookup.IsNativeCollectionLookup
           // The Include's array renamed to leave the plain alias to an unfiltered array a Count reads.
           || (lookup.RenamedToAvoidJoinCollision && !lookup.HasPipeline)
           || (!lookup.ForceUnwind
               && (lookup.As == LookupExpression.GetLookupAlias(navigation) || lookup.RenamedToAvoidJoinCollision)
               && lookup.PipelineKind is LookupPipelineKind.FilteredInclude or LookupPipelineKind.NestedInclude or LookupPipelineKind.DiscriminatorNarrowed);

    /// <summary>The alias each streamable collection Include's array sits under, where it is not the navigation's own (see <see cref="LookupExpression.RenamedToAvoidJoinCollision"/>).</summary>
    internal static IReadOnlyDictionary<INavigation, string> GetStreamingCollectionAliases(MongoQueryExpression mongoQueryExpression)
    {
        var rootEntityType = mongoQueryExpression.CollectionExpression.EntityType;
        var aliases = new Dictionary<INavigation, string>();
        foreach (var lookup in mongoQueryExpression.GetPendingLookups())
        {
            if (IsStreamableCollectionLookup(lookup, rootEntityType) && lookup.As != LookupExpression.GetLookupAlias(lookup.Navigation!))
            {
                aliases[lookup.Navigation!] = lookup.As;
            }
        }

        return aliases;
    }

    /// <summary>The collection navigations of the query's streamable collection lookups (see <see cref="IsStreamableCollectionLookup"/>).</summary>
    internal static IReadOnlyCollection<INavigation> GetStreamingLookupCollections(MongoQueryExpression mongoQueryExpression)
    {
        var rootEntityType = mongoQueryExpression.CollectionExpression.EntityType;
        var lookups = mongoQueryExpression.GetPendingLookups();
        return lookups
            .Where(lookup => IsStreamableCollectionLookup(lookup, rootEntityType)
                             || (lookup.Navigation is { IsCollection: true } && FindThenIncludeParent(lookup, lookups) != null))
            .Select(lookup => lookup.Navigation!)
            .ToList();
    }

    internal static (MongoQueryContext, MongoExecutableQuery) TranslateQuery<TEntity>(
        QueryContext queryContext,
        IReadOnlyEntityType entityType,
        BsonSerializerFactory bsonSerializerFactory,
        MongoQueryExpression queryExpression,
        ResultCardinality resultCardinality,
        MongoPipelineFactory nativeFactory,
        bool streaming,
        Func<MongoQueryContext, IBsonSerializer>? outputSerializerFactory = null)
    {
        var mongoQueryContext = (MongoQueryContext)queryContext;
        // A BsonDocument collection, not TEntity. GetCollection<TEntity> makes the driver look up a serializer for the entity type,
        // which auto-maps and globally registers a class map for it that this provider never uses (it supplies its own entity
        // serializer). It is also why a later application BsonClassMap.RegisterClassMap<TEntity> would throw.
        var collection = mongoQueryContext.MongoClient.GetCollection<BsonDocument>(queryExpression.CollectionExpression.CollectionName);

        var transaction = mongoQueryContext.Context.Database.CurrentTransaction as MongoTransaction;

        {
            // A deferred stage slot ($vectorSearch) is built during Build and records state (e.g. for the
            // zero-results warning) that the executor reads back from AdditionalState.
            var additionalState = new Dictionary<string, object>();
            var pipeline = nativeFactory.Build(new MongoNativeBuildContext(
                GetParameterValues(queryContext),
                bsonSerializerFactory,
                mongoQueryContext.QueryLogger,
                additionalState));

            var nativeExecutable = new MongoExecutableQuery(
                resultCardinality,
                collection.CollectionNamespace,
                new(additionalState))
            {
                NativePipeline = pipeline,
                Session = transaction?.ActiveSession,
                Streaming = streaming,
                // Built from the live context because Deserialize runs during cursor creation (batch 1) and must
                // see this execution's state manager.
                OutputSerializer = outputSerializerFactory?.Invoke(mongoQueryContext)
            };

            return (mongoQueryContext, nativeExecutable);
        }

    }

    // EF8/EF9 expose ParameterValues; EF10 renamed it to Parameters.
    private static IReadOnlyDictionary<string, object?> GetParameterValues(QueryContext queryContext)
#if EF8 || EF9
        => queryContext.ParameterValues;
#else
        => queryContext.Parameters;
#endif

    private static Action<MongoQueryContext, MongoExecutableQuery>? GetOnZeroResultsAction(MongoQueryExpression queryExpression)
    {
        if (queryExpression.CapturedExpression is MethodCallExpression methodCallExpression)
        {
            if (methodCallExpression.Method.Name == "Select" && methodCallExpression.Arguments is [MethodCallExpression mce, _])
            {
                methodCallExpression = mce;
            }

            if (methodCallExpression.IsVectorSearch())
            {
                return (qc, eq) => qc.QueryLogger.VectorSearchReturnedZeroResults(
                    (IProperty)eq.AdditionalState[MongoExecutableQuery.VectorQueryProperty],
                    (string)eq.AdditionalState[MongoExecutableQuery.VectorQueryIndexName]);
            }
        }

        return null;
    }

    // TSource is TResult for an untracked one-pass query, MongoMaterializedRow<TResult> for a tracked one, otherwise BsonDocument; the one
    // compiled shaper matches it.
    private static QueryingEnumerable<TSource, TResult> ExecuteShapedQuery<TSource, TEntity, TResult>(
        QueryContext queryContext,
        IReadOnlyEntityType entityType,
        BsonSerializerFactory bsonSerializerFactory,
        MongoQueryExpression queryExpression,
        Func<QueryContext, TSource, TResult> shaper,
        Type contextType,
        bool standAloneStateManager,
        bool threadSafetyChecksEnabled,
        ResultCardinality resultCardinality,
        MongoPipelineFactory? nativeFactory,
        bool streaming,
        Func<QueryContext, IBsonReader, BsonDeserializationContext, TResult>? onePassShaper,
        Func<TSource, bool>? isDropped)
    {
        Func<MongoQueryContext, IBsonSerializer>? outputSerializerFactory =
            onePassShaper is null
                ? null
                : typeof(TSource) == typeof(TResult)
                    ? qc => new MongoUntrackedEntitySerializer<TResult>(onePassShaper, qc)
                    : qc => new MongoEntityMaterializerSerializer<TResult>(onePassShaper, qc);

        var mongoQueryContext = (MongoQueryContext)queryContext;

        // Translated (and, natively, the pipeline built) at first MoveNext, so failures surface at enumeration and are logged.
        return new QueryingEnumerable<TSource, TResult>(
            mongoQueryContext,
            () => TranslateQuery<TEntity>(
                queryContext, entityType, bsonSerializerFactory, queryExpression, resultCardinality,
                nativeFactory!, streaming,
                outputSerializerFactory).Item2,
            shaper,
            contextType,
            standAloneStateManager,
            threadSafetyChecksEnabled,
            GetOnZeroResultsAction(queryExpression),
            isDropped);
    }

    // A native scalar projection read straight off the cursor: the cursor yields TRow (typed slots, see MongoProjectedRow), and the shaper
    // turns each into the projection's TResult when the enumerator reaches it. The row reader has no per-query state, so the serializer
    // only needs the query context to defer a malformed row's failure to that row (as for the entity serializers).
    private static QueryingEnumerable<TRow, TResult> ExecuteProjectedRows<TRow, TEntity, TResult>(
        QueryContext queryContext,
        IReadOnlyEntityType entityType,
        BsonSerializerFactory bsonSerializerFactory,
        MongoQueryExpression queryExpression,
        Func<QueryContext, TRow, TResult> shaper,
        Type contextType,
        bool threadSafetyChecksEnabled,
        ResultCardinality resultCardinality,
        MongoPipelineFactory nativeFactory,
        Func<QueryContext, IBsonReader, BsonDeserializationContext, TRow> rowReader,
        bool tracksEntities,
        bool standAloneStateManager)
    {
        var mongoQueryContext = (MongoQueryContext)queryContext;

        return new QueryingEnumerable<TRow, TResult>(
            mongoQueryContext,
            () => TranslateQuery<TEntity>(
                queryContext, entityType, bsonSerializerFactory, queryExpression, resultCardinality,
                nativeFactory, streaming: true,
                qc => tracksEntities
                    ? new MongoTrackedProjectionSerializer<TRow>(rowReader, qc)
                    : new MongoUntrackedEntitySerializer<TRow>(rowReader, qc)).Item2,
            shaper,
            contextType,
            standAloneStateManager,
            threadSafetyChecksEnabled,
            GetOnZeroResultsAction(queryExpression));
    }

    private static readonly MethodInfo ExecuteProjectedRowsMethodInfo =
        typeof(MongoShapedQueryCompilingExpressionVisitor)
            .GetTypeInfo()
            .DeclaredMethods
            .Single(m => m.Name == nameof(ExecuteProjectedRows));

#if !EF8
    private static readonly MethodInfo MongoBulkExecuteMethodInfo =
        typeof(MongoBulkOperationExecutor)
            .GetTypeInfo()
            .DeclaredMethods
            .Single(m => m.Name == nameof(MongoBulkOperationExecutor.Execute));

    private static readonly MethodInfo MongoBulkExecuteAsyncMethodInfo =
        typeof(MongoBulkOperationExecutor)
            .GetTypeInfo()
            .DeclaredMethods
            .Single(m => m.Name == nameof(MongoBulkOperationExecutor.ExecuteAsync));

#endif

    private static readonly MethodInfo ExecuteShapedQueryMethodInfo =
        typeof(MongoShapedQueryCompilingExpressionVisitor)
            .GetTypeInfo()
            .DeclaredMethods
            .Single(m => m.Name == nameof(ExecuteShapedQuery));

    private static readonly MethodInfo ExecuteAggregateMethodInfo =
        typeof(MongoShapedQueryCompilingExpressionVisitor)
            .GetTypeInfo()
            .DeclaredMethods
            .Single(m => m.Name == nameof(ExecuteAggregate));


}
