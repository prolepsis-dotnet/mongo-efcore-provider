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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using MongoDB.EntityFrameworkCore.Extensions;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
#if !EF8
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
#endif
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.Linq;
using MongoDB.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using MongoDB.EntityFrameworkCore.Query.Visitors.Dependencies;
using MongoDB.EntityFrameworkCore.Serializers;
using MongoDB.EntityFrameworkCore.Storage;

namespace MongoDB.EntityFrameworkCore.Query.Visitors;

#if !EF8
/// <summary>Builds the <see cref="MongoBulkPlan"/> behind <c>ExecuteDelete</c>/<c>ExecuteUpdate</c>: the server-side filter, the update document or pipeline, and the two-phase target-id query.</summary>
internal static class MongoBulkPlanBuilder
{
    /// <summary>Builds the plan for a bulk delete or update: filter, update and target-id queries are translated at execution time; only the definitions cross to the executor.</summary>
    internal static MongoBulkPlan Create(
        IReadOnlyEntityType entityType, BsonSerializerFactory bsonSerializerFactory, MongoNonQueryExpression nonQuery)
        => (MongoBulkPlan)InvokeUnwrapped(
            CreateBulkPlanMethodInfo.MakeGenericMethod(entityType.ClrType), [entityType, bsonSerializerFactory, nonQuery])!;

    // MethodInfo.Invoke wraps whatever the target throws in TargetInvocationException, whose message ("Exception has been thrown by the
    // target of an invocation") hides the real failure (e.g. the driver's "Expression not supported: ..."). Rethrow the original.
    private static object? InvokeUnwrapped(MethodInfo method, object?[] arguments)
    {
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    // Generic over TSource so the deferred translation delegates close over the correctly-typed serializer/queryable;
    // invoked once via reflection from VisitNonQuery. Only the resulting definitions cross to the executor.
    private static MongoBulkPlan CreateBulkPlan<TSource>(
        IReadOnlyEntityType entityType,
        BsonSerializerFactory bsonSerializerFactory,
        MongoNonQueryExpression nonQuery)
    {
        var isUpdate = nonQuery.Kind == MongoNonQueryExpression.OperationKind.Update;
        var isTwoPhase = nonQuery.Strategy == MongoNonQueryExpression.BulkStrategy.TwoPhase;

        // What the translator declines is refused: a bulk operation must never touch other documents than the same query returns.
        var native = NativeBulkTranslation.TryCreate(nonQuery, out var declined)
                     ?? throw NonQueryTranslationFailed(
                         ExpressionShapePrinter.PrintQuery(nonQuery.SourceQuery.CapturedExpression),
                         declined!.Contains("use SaveChanges", StringComparison.Ordinal)
                             ? declined
                             : $"{declined.TrimEnd('.')}; load the entities and use SaveChanges instead.");

        return new MongoBulkPlan
        {
            Kind = isUpdate ? MongoBulkOperationKind.Update : MongoBulkOperationKind.Delete,
            Strategy = isTwoPhase ? MongoBulkStrategy.TwoPhase : MongoBulkStrategy.SingleCommand,
            CollectionName = nonQuery.SourceQuery.CollectionExpression.CollectionName,
            BuildFilter = isTwoPhase
                ? null
                : qc => TranslateBulkOrThrow(nonQuery, qc, () =>
                {
                    // A conservative net over shapes whose null-element reading is not pinned for bulk.
                    ThrowIfBulkRefused(qc, entityType, nonQuery);
                    return native.BuildFilter(NativeBuildContext(qc, bsonSerializerFactory));
                }),
            // BuildUpdate needs no check of its own: the executor always calls BuildFilter (single command) or
            // BuildTargetIdQuery (two-phase) first, and that check covers the setter values too.
            BuildUpdate = isUpdate
                ? qc => TranslateBulkOrThrow(nonQuery, qc, () => BuildNativeUpdate(qc, bsonSerializerFactory, nonQuery, native))
                : null,
            BuildTargetIdQuery = isTwoPhase
                ? qc => TranslateBulkOrThrow(nonQuery, qc, () =>
                {
                    ThrowIfBulkRefused(qc, entityType, nonQuery);
                    return new MongoBulkTargetQuery { Pipeline = native.BuildTargetPipeline(NativeBuildContext(qc, bsonSerializerFactory)) };
                })
                : null,
        };
    }

    private sealed class CheckedNarrowingFinder : System.Linq.Expressions.ExpressionVisitor
    {
        public Type? Found { get; private set; }

        protected override Expression VisitUnary(UnaryExpression node)
        {
            if (MongoExpressionTranslator.IsCheckedNarrowing(node))
            {
                Found ??= node.Type;
            }

            return base.VisitUnary(node);
        }
    }

    /// <summary>
    /// Refuses, before any document is written, the shapes a bulk operation would get wrong: text the server forms differently from .NET
    /// (<see cref="BulkTextFormRefusal"/>), and a read of a complex collection's element whose reading is not pinned for a null
    /// element (the strict allow-list of <c>ComplexElementNullGuardRefusal</c>; a no-op on EF9, which has no complex collections). Runs
    /// in <c>BuildFilter</c> and <c>BuildTargetIdQuery</c>, one of which <c>MongoBulkOperationExecutor</c> calls before anything else
    /// for every plan (and before <c>BuildUpdate</c>), with this execution's parameter values.
    /// </summary>
    private static void ThrowIfBulkRefused(
        QueryContext queryContext, IReadOnlyEntityType entityType, MongoNonQueryExpression nonQuery)
    {
        // The source chain without the ExecuteUpdate/ExecuteDelete marker (whose property-selector lambdas are targets,
        // checked by BuildSetter, not reads), and each setter value.
        Expression?[] expressions =
        [
            MongoNonQueryExpression.UnwrapBulkOperator(nonQuery.SourceQuery.CapturedExpression),
            .. nonQuery.Setters.Select(s => s.ValueExpression)
        ];

        if (BulkTextFormRefusal.Find(expressions, entityType.Model) is { } conversion)
        {
            throw new NativeTranslationNotSupportedException(BulkTextFormRefusal.Message(conversion));
        }

        var checkedCasts = new CheckedNarrowingFinder();
        foreach (var expression in expressions)
        {
            checkedCasts.Visit(expression);
        }

        if (checkedCasts.Found is { } narrowed)
        {
            throw new NativeTranslationNotSupportedException(
                $"A checked cast to {narrowed.ShortDisplayName()} can't be used in ExecuteUpdate or ExecuteDelete: .NET throws for a value that "
                + "doesn't fit, and the server would use it. Compare the value without the cast, or load the entities and use SaveChanges.");
        }

#if !EF8 && !EF9
        ComplexElementNullGuardRefusal.ThrowIfBulkMisreadsNullElements(
            expressions, (IModel)entityType.Model, name => queryContext.Parameters[name]);
#endif
    }

    // Bulk filter/update are translated at execution time. A shape that slipped past compile-time validation makes the driver throw a raw
    // ExpressionNotSupportedException/ArgumentException: convert those to EF's non-query translation failure. InvalidOperationException
    // is left as-is (it already carries that message or the cross-DbSet rejection), except the native translator's own, which doesn't
    // say for which operation.
    internal static T TranslateBulkOrThrow<T>(MongoNonQueryExpression nonQuery, QueryContext queryContext, Func<T> translate)
    {
        try
        {
            return translate();
        }
        catch (Exception exception) when (exception is not InvalidOperationException or NativeTranslationNotSupportedException)
        {
            throw TranslationFailedFrom(nonQuery, exception, queryContext);
        }
    }

    // The driver's own exceptions print the failing LINQ expression with its constants and captured values inlined ("... Where(x => x.Ssn ==
    // "123-45-6789")"), and an exception message is often logged or shown. EF masks constants in the expression it prints, so unless
    // sensitive-data logging is on (the switch that governs the bulk Command) the driver's text is kept with its string and numeric literals
    // masked, and the raw exception is not attached. The provider's own refusals print shapes through ExpressionShapePrinter and are kept.
    private static InvalidOperationException TranslationFailedFrom(MongoNonQueryExpression nonQuery, Exception exception, QueryContext queryContext)
    {
        var expression = ExpressionShapePrinter.PrintQuery(nonQuery.SourceQuery.CapturedExpression);
        var fromDriver = exception.GetType().Assembly == typeof(MongoClient).Assembly;
        var sensitive = queryContext is MongoQueryContext { UpdateLogger: var logger } && logger.ShouldLogSensitiveData();
        if (!fromDriver || sensitive)
        {
            return NonQueryTranslationFailed(expression, exception.Message, exception);
        }

        var masked = MaskLiterals(exception.Message);
        return NonQueryTranslationFailed(expression, masked, new InvalidOperationException(masked));
    }

    private static readonly System.Text.RegularExpressions.Regex StringLiteral = new(@"""(?:[^""\\]|\\.)*""");

    private static readonly System.Text.RegularExpressions.Regex NumericLiteral = new(@"(?<![\w.])\d+(?:\.\d+)?(?:[eE][+-]?\d+)?[LlMmFfDdUu]*(?![\w])");

    internal static string MaskLiterals(string message)
        => NumericLiteral.Replace(StringLiteral.Replace(message, "\"?\""), "?");

    // EF11 dropped the "with details" message: the details travel as the inner exception instead.
    internal static InvalidOperationException NonQueryTranslationFailed(
        object? expression, string? details, Exception? innerException = null)
#if EF11
        => new(CoreStrings.NonQueryTranslationFailed(expression), innerException ?? new InvalidOperationException(details));
#else
        => new(CoreStrings.NonQueryTranslationFailedWithDetails(expression, details), innerException);
#endif

    internal static void EnsureKeyOrThrow(IReadOnlyEntityType entityType, MongoNonQueryExpression nonQuery)
    {
        if (entityType.FindPrimaryKey() == null)
        {
            throw NonQueryTranslationFailed(
                ExpressionShapePrinter.PrintQuery(nonQuery.SourceQuery.CapturedExpression),
                "the entity must have a primary key to use paging (Skip/Take) in a bulk delete or update.");
        }
    }

    private static MongoNativeBuildContext NativeBuildContext(QueryContext queryContext, BsonSerializerFactory bsonSerializerFactory)
        => new(
#if EF9
            queryContext.ParameterValues,
#else
            queryContext.Parameters,
#endif
            bsonSerializerFactory,
            ((MongoQueryContext)queryContext).QueryLogger,
            new Dictionary<string, object>());

    /// <summary>
    /// The update of a natively rendered plan: the same <c>$set</c> document of serialized values as the bridge builds, or, when a
    /// setter reads the document, a one-stage update pipeline whose self-referencing values are the native translator's aggregation
    /// expressions (constants stay <c>$literal</c>-wrapped, as a <c>$</c>-prefixed string would otherwise read as a field path).
    /// </summary>
    private static MongoBulkUpdate BuildNativeUpdate(
        QueryContext queryContext, BsonSerializerFactory bsonSerializerFactory, MongoNonQueryExpression nonQuery, NativeBulkTranslation native)
    {
        var setters = nonQuery.Setters;
        if (!setters.Any(s => s.IsSelfReferencing))
        {
            var setDoc = new BsonDocument();
            foreach (var setter in setters)
            {
                setDoc[setter.StoredPath] = SerializeConstant(queryContext, setter);
            }

            return MongoBulkUpdate.FromDocument(new BsonDocument("$set", setDoc));
        }

        var values = native.BuildSetValues(NativeBuildContext(queryContext, bsonSerializerFactory));
        var setStageDoc = new BsonDocument();
        foreach (var setter in setters)
        {
            setStageDoc[setter.StoredPath] = setter.IsSelfReferencing
                ? values[setter.StoredPath]
                : new BsonDocument("$literal", SerializeConstant(queryContext, setter));
        }

        return MongoBulkUpdate.FromPipeline([new BsonDocument("$set", setStageDoc)]);
    }

    /// <summary>
    /// Evaluates a constant/parameter setter value to a CLR constant and serializes it to a <see cref="BsonValue"/>
    /// using the same property serializer the write pipeline uses, so enum / Guid / representation handling matches
    /// inserts and SaveChanges updates.
    /// </summary>
    private static BsonValue SerializeConstant(QueryContext queryContext, MongoNonQueryExpression.Setter setter)
    {
        var value = EvaluateToConstant(queryContext, setter);
        if (setter.Property is IComplexProperty complexProperty)
        {
            // A null REQUIRED complex property or collection would be stored, then fail every read ("... is null for required
            // complex property ..."); SaveChanges rejects the same value (EF), so this does too, before any write.
            if (value is null && !complexProperty.IsOptional())
            {
                throw new InvalidOperationException(
                    ComplexTypeRefusals.BulkSetRequiredComplexToNull(complexProperty.DeclaringType.DisplayName(), complexProperty.Name));
            }

            // A whole complex value: the stored form SaveChanges writes (same writer), or BSON null for an optional one.
            return ComplexValueWriter.SerializeDetachedComplexValue(complexProperty, value);
        }

        // A null for a required property, of the entity or of a complex value, is refused for the same reason.
        if (value is null && setter.Property is IReadOnlyProperty { IsNullable: false } property)
        {
            throw new InvalidOperationException(
                setter.ElementPath is null
                    ? $"ExecuteUpdate cannot set the required property '{property.DeclaringType.DisplayName()}.{property.Name}' to null: the "
                      + "stored document would no longer be readable. No document was modified."
                    : ComplexTypeRefusals.BulkSetRequiredComplexLeafToNull(setter.ElementPath));
        }

        var serializationInfo = BsonSerializerFactory.GetPropertySerializationInfo((IReadOnlyProperty)setter.Property);
        return serializationInfo.SerializeValue(value);
    }

    /// <summary>
    /// Evaluates a setter value expression (constant, captured closure, or query parameter) to a CLR value.
    /// Unlike <c>MongoEFToLinqTranslatingExpressionVisitor.TryEvaluateToConstant</c>, this method intentionally
    /// lets compile-and-evaluate failures propagate as exceptions — throwing on an un-evaluatable setter value
    /// is preferable to silently writing null.
    /// </summary>
    private static object? EvaluateToConstant(QueryContext queryContext, MongoNonQueryExpression.Setter setter)
    {
        var expression = setter.ValueExpression;
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
        {
            expression = convert.Operand;
        }

        if (expression is ConstantExpression constant)
        {
            return constant.Value;
        }

        if (expression is MemberExpression { Expression: ConstantExpression closureConstant } member)
        {
            // A MemberExpression's member is always a field or a property (Expression.MakeMemberAccess rejects anything else).
            switch (member.Member)
            {
                case FieldInfo field:
                    return field.GetValue(closureConstant.Value);
                case PropertyInfo prop:
                    return prop.GetValue(closureConstant.Value);
            }
        }

#if EF8 || EF9
        if (expression is ParameterExpression param
            && param.Name?.StartsWith(QueryCompilationContext.QueryParameterPrefix, StringComparison.Ordinal) == true
            && queryContext.ParameterValues.TryGetValue(param.Name, out var value))
        {
            return value;
        }
#else
        if (expression is Microsoft.EntityFrameworkCore.Query.QueryParameterExpression queryParam)
        {
            return queryContext.Parameters[queryParam.Name];
        }
#endif

        // Compile-and-evaluate fallback. The delegate is cached on the setter (see Setter.CompiledValue); it is stored only after Compile()
        // succeeds, so a shape that cannot be compiled keeps failing identically on every execution rather than being cached. Failures
        // propagate: throwing on an un-evaluatable setter value is preferable to silently writing null.
        var compiled = setter.CompiledValue;
        if (compiled == null)
        {
            compiled = Expression.Lambda<Func<object?>>(Expression.Convert(expression, typeof(object))).Compile();
            setter.CompiledValue = compiled;
        }

        return compiled();
    }

    /// <summary>
    /// Rebinds the parameters in a translated self-referencing setter body to the shared entity parameter, so the assembled value
    /// lambda has exactly one parameter as the renderer requires. Rebinding is by type rather than identity because translation
    /// through <c>MongoEFToLinqTranslatingExpressionVisitor</c> discards the original parameter identity, which is only
    /// sound while the body has exactly one parameter of the entity type. A second one is rejected rather than merged, because
    /// merging renders a wrong update with no error: <c>SetProperty(e =&gt; e.Rank, e =&gt; e.DirectReports.Max(r =&gt; r.Rank))</c> over a
    /// self-referencing navigation has two <c>Employee</c> parameters, and collapsing them degenerates the update to a no-op.
    /// <paramref name="property"/> is used only to name the offending setter in the error.
    /// </summary>
    internal static Expression RebindSetterValueParameters(Expression body, ParameterExpression target, IPropertyBase property)
    {
        var collector = new EntityParameterCollector(target.Type);
        collector.Visit(body);

        if (collector.Parameters.Count > 1)
        {
            throw new InvalidOperationException(
                $"The self-referencing bulk update setter for '{property.DeclaringType.DisplayName()}.{property.Name}' referenced more "
                + $"than one '{target.Type.Name}' parameter, which the MongoDB provider cannot render as a single aggregation "
                + "expression; compute the value first and pass it as a constant/parameter, or perform the update via the change "
                + "tracker instead.");
        }

        return new ParameterRebindingExpressionVisitor(target).Visit(body)!;
    }

    private sealed class EntityParameterCollector(Type entityType) : System.Linq.Expressions.ExpressionVisitor
    {
        // Distinct by identity: a body that reads the same parameter twice (o.Quantity + o.Quantity) is still one parameter.
        public HashSet<ParameterExpression> Parameters { get; } = [];

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node.Type == entityType)
            {
                Parameters.Add(node);
            }

            return base.VisitParameter(node);
        }
    }

    private sealed class ParameterRebindingExpressionVisitor(ParameterExpression target)
        : System.Linq.Expressions.ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
            => node.Type == target.Type ? target : base.VisitParameter(node);
    }

    private static readonly MethodInfo CreateBulkPlanMethodInfo =
        typeof(MongoBulkPlanBuilder)
            .GetTypeInfo()
            .DeclaredMethods
            .Single(m => m.Name == nameof(CreateBulkPlan));

}
#endif
