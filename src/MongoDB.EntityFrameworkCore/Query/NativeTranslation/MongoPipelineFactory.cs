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
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation.Stages;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Renders a typed <see cref="MongoPipelineStage"/> list once per compiled query into a template of stage slots,
/// then binds per-execution parameter values via <see cref="Build(IReadOnlyDictionary{string, object})"/> /
/// <see cref="Build(in MongoNativeBuildContext)"/>.
/// </summary>
/// <remarks>
/// Constants are baked inline; parameters become sentinels in a shared <see cref="PlaceholderTable"/> that Build substitutes in a
/// cloned template. A slot whose BSON shape depends on runtime state is deferred to a builder run at Build time (same
/// substitution pass); deferred slots require <see cref="Build(in MongoNativeBuildContext)"/>, and the values-only overload throws.
/// </remarks>
internal sealed class MongoPipelineFactory
{
    private readonly IReadOnlyList<StageSlot> _template;
    private readonly PlaceholderTable _placeholders;
    private readonly bool _hasDeferredSlot;

    internal MongoPipelineFactory(IReadOnlyList<StageSlot> template, PlaceholderTable placeholders)
    {
        _template = template;
        _placeholders = placeholders;
        SingleOutputField = FindSingleOutputField(template);

        foreach (var slot in template)
        {
            if (slot.IsDeferred)
            {
                _hasDeferredSlot = true;
                break;
            }
        }
    }

    /// <summary>
    /// The name of the one field every document this pipeline yields holds, or <see langword="null"/> when that is not known: the last
    /// <c>$project</c> emits a single plain field (and suppresses <c>_id</c>) and only stages that neither add nor remove fields follow it. An
    /// absent value drops the field, so a document is that field or empty. The cursor reads such a document without matching names.
    /// </summary>
    internal string? SingleOutputField { get; }

    /// <summary>
    /// Whether the rendered pipeline may read the document field <paramref name="path"/>, or a field under it. Any mention of the path
    /// counts, as a key or as a field reference, whatever expression it is in; so does a deferred stage, which is not rendered yet.
    /// </summary>
    internal bool MayReadField(string path)
    {
        return _template.Any(slot => slot.RenderedDocument is not { } document || Mentions(document));

        bool Mentions(BsonValue value)
            => value switch
            {
                BsonDocument document => document.Any(element => IsAtOrUnder(element.Name) || Mentions(element.Value)),
                BsonArray array => array.Any(Mentions),
                BsonString { Value: var text } => IsAtOrUnder(text)
                                                  || text.StartsWith("$$ROOT.", StringComparison.Ordinal) && IsAtOrUnder(text[7..])
                                                  || text.StartsWith("$$CURRENT.", StringComparison.Ordinal) && IsAtOrUnder(text[10..])
                                                  || text.StartsWith('$') && IsAtOrUnder(text[1..]),
                _ => false
            };

        bool IsAtOrUnder(string name)
            => name.StartsWith(path, StringComparison.Ordinal) && (name.Length == path.Length || name[path.Length] == '.');
    }

    private static string? FindSingleOutputField(IReadOnlyList<StageSlot> template)
    {
        for (var i = template.Count - 1; i >= 0; i--)
        {
            if (template[i].RenderedDocument is not { ElementCount: > 0 } stage)
            {
                return null;
            }

            var stageName = stage.GetElement(0).Name;
            if (stageName is "$sort" or "$skip" or "$limit" or "$match")
            {
                continue;
            }

            if (stageName != "$project" || stage[0] is not BsonDocument body)
            {
                return null;
            }

            string? field = null;
            foreach (var element in body)
            {
                if (element.Name == "_id")
                {
                    if (element.Value is BsonInt32 { Value: 0 } or BsonBoolean { Value: false })
                    {
                        continue;
                    }

                    return null;
                }

                if (field != null || element.Name.Contains('.') || element.Name.StartsWith('$'))
                {
                    return null;
                }

                field = element.Name;
            }

            return field;
        }

        return null;
    }

    /// <summary>
    /// One template slot: a <see cref="BsonDocument"/> rendered at <see cref="Create"/> time, or a builder deferred to
    /// <see cref="Build(in MongoNativeBuildContext)"/> for a stage whose key set depends on runtime state.
    /// </summary>
    internal readonly struct StageSlot
    {
        private readonly BsonDocument? _document;
        private readonly Func<MongoNativeBuildContext, BsonDocument>? _builder;

        private StageSlot(BsonDocument? document, Func<MongoNativeBuildContext, BsonDocument>? builder)
        {
            _document = document;
            _builder = builder;
        }

        internal static StageSlot Rendered(BsonDocument document) => new(document, null);

        internal static StageSlot Deferred(Func<MongoNativeBuildContext, BsonDocument> builder) => new(null, builder);

        internal bool IsDeferred => _builder is not null;

        /// <summary>The rendered stage as it is in the template (not a copy; do not mutate), or <see langword="null"/> for a deferred slot.</summary>
        internal BsonDocument? RenderedDocument => _document;

        /// <summary>Deep-clones the template document so substitution never mutates it. Not for deferred slots.</summary>
        internal BsonDocument CloneDocument() => (BsonDocument)_document!.DeepClone();

        /// <summary>Runs the deferred builder. Only for deferred slots.</summary>
        internal BsonDocument Build(in MongoNativeBuildContext context) => _builder!(context);
    }

    /// <summary>Renders <paramref name="stages"/> into a template sharing one <see cref="PlaceholderTable"/>.</summary>
    public static MongoPipelineFactory Create(
        IReadOnlyList<MongoPipelineStage> stages,
        MongoQueryLanguageRenderer renderer)
    {
        var placeholders = new PlaceholderTable();
        var template = new List<StageSlot>(stages.Count);

        foreach (var stage in stages)
        {
            if (stage is MongoUnionWithStage unionWith)
                template.AddRange(RenderUnionWith(unionWith, renderer, placeholders).Select(StageSlot.Rendered));
            else if (stage is MongoSetDifferenceStage setDiff)
                template.AddRange(RenderSetDifference(setDiff, renderer, placeholders).Select(StageSlot.Rendered));
            else if (stage is MongoVectorSearchStage vectorSearch)
                template.Add(StageSlot.Deferred(CreateVectorSearchBuilder(vectorSearch.Search, placeholders)));
            else if (stage is MongoUnwindStage { ClientFiltered: true })
                continue;
            else if (stage is MongoUnwindStage { AtMostOneMatch: true } singleMatch)
                template.AddRange(RenderSingleMatchUnwind(singleMatch).Select(StageSlot.Rendered));
            else
                template.Add(StageSlot.Rendered(RenderStage(stage, renderer, placeholders)));
        }

        return new MongoPipelineFactory(template, placeholders);
    }

    // Renders an operand sub-pipeline. A right-nested set op (A.Concat(B.Union(C))) puts a set-op stage inside
    // an operand; it expands to several documents, as the unwind of a single match may, so they're handled here rather than by single-document
    // RenderStage. Anything else, including a deferred stage, goes to RenderStage and fails closed there.
    private static IEnumerable<BsonDocument> RenderOperandStages(
        IEnumerable<MongoPipelineStage> stages,
        MongoQueryLanguageRenderer renderer,
        PlaceholderTable placeholders)
    {
        foreach (var stage in stages)
        {
            if (stage is MongoUnionWithStage nestedUnion)
            {
                foreach (var rendered in RenderUnionWith(nestedUnion, renderer, placeholders))
                    yield return rendered;
            }
            else if (stage is MongoSetDifferenceStage nestedSetDiff)
            {
                foreach (var rendered in RenderSetDifference(nestedSetDiff, renderer, placeholders))
                    yield return rendered;
            }
            else if (stage is MongoUnwindStage { AtMostOneMatch: true } singleMatch)
            {
                foreach (var rendered in RenderSingleMatchUnwind(singleMatch))
                    yield return rendered;
            }
            else
            {
                yield return RenderStage(stage, renderer, placeholders);
            }
        }
    }

    private static BsonDocument RenderStage(
        MongoPipelineStage stage,
        MongoQueryLanguageRenderer renderer,
        PlaceholderTable placeholders)
        => stage switch
        {
            MongoMatchStage match => RenderMatch(match, renderer, placeholders),
            MongoSortStage sort => RenderSort(sort),
            MongoSkipStage skip => RenderSkip(skip, placeholders),
            MongoLimitStage limit => RenderLimit(limit, placeholders),
            MongoLookupStage lookup => RenderLookup(lookup.Lookup, renderer, placeholders),
            MongoUnwindStage unwind => RenderUnwind(unwind.Lookup, unwind.PreserveNullAndEmptyArrays),
            MongoUnwindFieldStage unwindField => unwindField.IncludeArrayIndex is null
                ? new BsonDocument("$unwind", "$" + unwindField.ElementPath)
                : new BsonDocument("$unwind", new BsonDocument
                {
                    { "path", "$" + unwindField.ElementPath },
                    { "includeArrayIndex", unwindField.IncludeArrayIndex }
                }),
            MongoReplaceRootStage replaceRoot => new BsonDocument("$replaceRoot",
                new BsonDocument("newRoot", replaceRoot.MergeOwnerKeySentinels
                    // Sentinels are nested under one reserved wrapper field, so a stored property can only
                    // collide with ShadowField, not OwnerKeyField/OrdinalField.
                    ? new BsonDocument("$mergeObjects", new BsonArray
                    {
                        "$" + replaceRoot.NewRoot,
                        new BsonDocument
                        {
                            {
                                MongoReplaceRootStage.ShadowField,
                                new BsonDocument
                                {
                                    { MongoReplaceRootStage.OwnerKeyField, "$_id" },
                                    { MongoReplaceRootStage.OrdinalField, "$" + MongoReplaceRootStage.OrdinalField }
                                }
                            }
                        }
                    })
                    : (BsonValue)("$" + replaceRoot.NewRoot))),
            MongoProjectStage project => RenderProject(project, placeholders),
            MongoAddFieldsStage addFields => RenderAddFields(addFields, placeholders),
            MongoUnsetStage unset => RenderUnset(unset),
            MongoCountStage count => new BsonDocument("$count", count.OutputField),
            MongoVectorSearchScoreStage => new BsonDocument("$addFields",
                new BsonDocument(MongoVectorSearchScoreStage.ScoreField,
                    new BsonDocument("$meta", "vectorSearchScore"))),
            MongoGroupAccumulatorStage group => RenderGroup(group, placeholders),
            MongoGroupStage keyedGroup => RenderKeyedGroup(keyedGroup, placeholders),
            MongoGroupKeyValuesStage keyValues => RenderGroupKeyValues(keyValues.Grouping),
            // First half of the whole-entity Distinct() dedup, shared with RenderUnionWith's Union dedup.
            MongoGroupByRootStage { By: { } by } => RenderGroupByValues(by, placeholders),
            MongoGroupByRootStage => GroupByRootStage(),
            // First half of the unordered Last()/LastOrDefault() pattern.
            MongoLastRowStage => new BsonDocument("$group",
                new BsonDocument { { "_id", BsonNull.Value }, { "_last", new BsonDocument("$last", "$$ROOT") } }),
            _ => throw new NativeTranslationNotSupportedException(
                $"MongoPipelineFactory does not support stage type '{stage.GetType().Name}'.")
        };

    /// <summary>
    /// Builds the deferred slot for <c>$vectorSearch</c>: the pre-filter is rendered now into the shared placeholder table;
    /// the rest is built per execution.
    /// </summary>
    /// <remarks>
    /// Deferred because <c>exact</c>/<c>numCandidates</c> and the index depend on runtime <c>VectorQueryOptions</c>.
    /// <see cref="VectorSearchStageBuilder.BuildStage"/> derives <c>numCandidates</c> from <c>limit</c> if the options
    /// don't have it. The pre-filter is deep-cloned per execution because substitution rewrites sentinels in place.
    /// </remarks>
    private static Func<MongoNativeBuildContext, BsonDocument> CreateVectorSearchBuilder(
        MongoVectorSearch search,
        PlaceholderTable placeholders)
    {
        var condition = search.PreFilter is { } filter && NativeVectorSearchBinder.IsConditionWithoutDocument(filter) ? filter : null;
        var preFilterTemplate = search.PreFilter is null || condition is not null
            ? null
            : (BsonDocument)new MongoQueryLanguageRenderer { IsVectorSearchFilter = true }.Render(search.PreFilter, placeholders);

        return context =>
        {
            var entityType = search.EntityType;

            // NativeQueryParameter bridges the EF8/EF9-vs-EF10 query-parameter node difference.
            var queryVector = (QueryVector)ResolveVectorSearchArgument(search.QueryVectorArgument, context.ParameterValues)!;
            var limit = (int)ResolveVectorSearchArgument(search.LimitArgument, context.ParameterValues)!;
            var options = (VectorQueryOptions?)ResolveVectorSearchArgument(search.OptionsArgument, context.ParameterValues);

            // Member and index resolution, with its exceptions and warning (VectorSearchNeedsIndex).
            var resolved = VectorSearchStageBuilder.Resolve(
                entityType, entityType.ClrType, search.PropertyLambda, options, context.QueryLogger);

            // Read back by QueryingEnumerable's zero-results diagnostic (VectorSearchReturnedZeroResults).
            context.AdditionalState[MongoExecutableQuery.VectorQueryProperty] = resolved.Member;
            context.AdditionalState[MongoExecutableQuery.VectorQueryIndexName] = resolved.Options.IndexName!;

            // A filter that is one value: true needs none, and $vectorSearch refuses the $type that is false elsewhere, but takes this $nor.
            var isFalse = condition switch
            {
                MongoConstantExpression constant => constant.Value is false,
                MongoParameterExpression parameter => context.ParameterValues[parameter.Name] is false,
                _ => false
            };

            // The pre-filter is already rendered, so it goes into the stage verbatim, sentinels and all, for the
            // substitution pass; it is cloned because that pass rewrites them in place.
            var preFilter = isFalse
                ? new BsonDocument("$nor", new BsonArray { new BsonDocument() })
                : (BsonDocument?)preFilterTemplate?.DeepClone();

            var path = VectorSearchStageBuilder.ResolvePath(entityType, search.PropertyLambda);

            return VectorSearchStageBuilder.BuildStage(
                path, resolved.Options, preFilter, queryVector, limit);
        };
    }

    /// <summary>
    /// Resolves a <c>VectorSearch</c> argument (query parameter or constant) to its runtime value.
    /// </summary>
    private static object? ResolveVectorSearchArgument(
        Expression argument,
        IReadOnlyDictionary<string, object?> parameterValues)
    {
        if (NativeQueryParameter.TryGetQueryParameterName(argument, out var name))
        {
            if (!parameterValues.TryGetValue(name, out var value))
                throw new InvalidOperationException(
                    $"MongoPipelineFactory.Build: vector-search parameter '{name}' is not present in "
                    + "parameterValues. This is a bug in the query compilation pipeline.");

            return value;
        }

        if (argument is ConstantExpression constant)
            return constant.Value;

        // Other shapes are declined at binding time.
        throw new NativeTranslationNotSupportedException(
            $"A VectorSearch argument must be a query parameter or a constant; got '{argument.NodeType}'.");
    }

    private static BsonDocument RenderMatch(
        MongoMatchStage stage,
        MongoQueryLanguageRenderer renderer,
        PlaceholderTable placeholders)
        => new BsonDocument("$match", renderer.Render(stage.Predicate, placeholders));

    private static BsonDocument RenderSort(MongoSortStage stage)
    {
        var body = new BsonDocument();
        foreach (var ordering in stage.Orderings)
        {
            // A computed key was rewritten by the lowerer to a MongoElementRefExpression naming the field its
            // preceding $set wrote. $sort takes bare paths, never "$"-prefixed references.
            var path = ordering.KeySelector switch
            {
                MongoFieldExpression field => field.ElementName,
                MongoElementRefExpression elementRef => elementRef.Path,
                _ => throw new NativeTranslationNotSupportedException(
                    $"$sort key selector must be a MongoFieldExpression or a MongoElementRefExpression; got "
                    + $"'{ordering.KeySelector.GetType().Name}'. A computed sort key should have been rewritten "
                    + "onto a synthetic field by MongoSelectLowerer.")
            };

            body.Add(path, ordering.Ascending ? BsonInt32.Create(1) : BsonInt32.Create(-1));
        }

        return new BsonDocument("$sort", body);
    }

    private static BsonDocument RenderProject(MongoProjectStage stage, PlaceholderTable placeholders)
    {
        // $project reads a bare value as an inclusion/exclusion flag, so a constant/parameter leaf
        // (Select(x => 8)) must be $literal-wrapped, or a 0/false constant aborts the aggregate.
        var body = RenderFields(stage.Projections, placeholders, stage.MissingAsNull ? stage.PresentDocuments : null);

        // The rows of a set operation are compared as documents, with the order of their fields. The server takes a new object apart into the paths of its
        // members, and one of its two engines puts those first ({ N, Name } for { Name, N: { V } }). It can't do that to the value of an expression.
        if (stage.MissingAsNull)
        {
            foreach (var projection in stage.Projections)
            {
                if (projection.ServerExpression is MongoDocumentConstructionExpression && body.TryGetValue(projection.Alias, out var made))
                    body[projection.Alias] = new BsonDocument("$mergeObjects", new BsonArray { made });
            }
        }

        // Suppress the default _id unless the projection deliberately emits an "_id" output field.
        if (!body.Contains("_id"))
        {
            body.Add("_id", 0);
        }

        return new BsonDocument("$project", body);
    }

    // A bare constant/parameter value is $literal-wrapped: MongoDB reads an unwrapped string starting with '$'
    // as a field path, so OrderBy(x => "$Label") (or such a parameter value) would silently sort by that field.
    // SubstituteValue still finds a sentinel inside { "$literal": <sentinel> }.
    private static BsonDocument RenderAddFields(MongoAddFieldsStage stage, PlaceholderTable placeholders)
        => new("$set", RenderFields(stage.Fields, placeholders));

    // One "<alias>: <value>" element per field, each value $literal-wrapped if a constant/parameter (see RenderBranch).
    private static BsonDocument RenderFields(
        IEnumerable<MongoProjection> fields, PlaceholderTable placeholders, IReadOnlyList<string>? missingAsNullExceptIn = null)
    {
        var body = new BsonDocument();
        foreach (var field in fields)
        {
            if (field.InsideProjectedDocument)
                continue;

            body.Add(
                field.Alias,
                field.PrunedElementFields is { } keptFields && field.Expression is MongoElementRefExpression arrayRef
                    ? RenderPrunedArray(arrayRef.Path, keptFields)
                    : RenderField(field.ServerExpression, placeholders, missingAsNullExceptIn));
        }

        return body;
    }

    private static BsonValue RenderField(
        MongoExpression expression, PlaceholderTable placeholders, IReadOnlyList<string>? missingAsNullExceptIn)
    {
        var rendered = MongoAggregationExpressionRenderer.RenderBranch(expression, placeholders);
        return missingAsNullExceptIn is { } present
            ? MongoAggregationExpressionRenderer.ComparedMissingAsNull(expression, rendered, present)
            : rendered;
    }

    // A projected owned array with the sub-documents and arrays its consumer never reads left out of each element
    // (MongoProjection.PrunedElementFields). A value that is not an array (missing or null) passes through, and so does an element that is
    // not a document, so only a document element is rewritten; a kept field a document lacks stays missing, as it was.
    private static BsonValue RenderPrunedArray(string path, IReadOnlyList<string> keptFields)
    {
        var array = "$" + path;
        var element = new BsonDocument();
        foreach (var name in keptFields)
        {
            element.Add(name, "$$e." + name);
        }

        var isDocument = new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$$e"), "object" });
        var map = new BsonDocument(
            "$map",
            new BsonDocument
            {
                { "input", array },
                { "as", "e" },
                { "in", new BsonDocument("$cond", new BsonArray { isDocument, element, "$$e" }) }
            });

        return new BsonDocument("$cond", new BsonArray { new BsonDocument("$isArray", array), map, array });
    }

    // The first document for each combination of the values. A missing value counts as null, unless it can't be null: then it is read differently.
    private static BsonDocument RenderGroupByValues(IReadOnlyList<MongoProjection> values, PlaceholderTable placeholders)
    {
        var key = new BsonDocument();
        foreach (var value in values)
        {
            key.Add(
                "k" + key.ElementCount,
                TryRenderEqualityKey(value.ServerExpression, placeholders, EqualityKeys.TextOfNumber(value.Expression)) is { } instants ? instants
                    : value.Expression is MongoElementRefExpression { OwnedValue: { } owned, Path: var path }
                    ? MongoAggregationExpressionRenderer.TryRenderOwnedContents(owned, path)
                      ?? throw new NativeTranslationNotSupportedException("The members of an owned object can't be compared.")
                    : RenderField(
                        value.ServerExpression, placeholders,
                        missingAsNullExceptIn: value.ServerExpression is MongoFieldExpression { Property.IsNullable: false } ? null : []));
        }

        return new BsonDocument(
            "$group",
            new BsonDocument { { "_id", key }, { MongoGroupByRootStage.FirstField, new BsonDocument("$first", "$$ROOT") } });
    }

    private static BsonDocument RenderUnset(MongoUnsetStage stage)
        => new("$unset", new BsonArray(stage.FieldNames));

    // The operand is a value position: a captured "$Name" (Max(x => probe)) would otherwise be read as a field path and
    // return that field's stored maximum. RenderOperand $literal-wraps parameters and string/array/document constants,
    // leaving a numeric constant bare (Sum(x => 1) stays { $sum: 1 }).
    private static BsonDocument RenderGroup(MongoGroupAccumulatorStage stage, PlaceholderTable placeholders)
    {
        var operand = MongoAggregationExpressionRenderer.RenderOperand(stage.Operand, placeholders);
        if (stage.WrapsOperand)
        {
            var wrapped = new BsonDocument(NativeAggregateReadBack.WrappedValueField, operand);
            operand = stage.SkipsNullOperand
                ? new BsonDocument("$cond", new BsonArray
                {
                    new BsonDocument("$eq", new BsonArray { operand, BsonNull.Value }), BsonNull.Value, wrapped
                })
                : wrapped;
        }

        var group = new BsonDocument
        {
            { "_id", BsonNull.Value },
            { stage.OutputField, new BsonDocument(stage.Accumulator, operand) }
        };

        if (stage.NullRowField is { } nullRowField)
        {
            // MISSING sorts below null, and true above false.
            var checkedOperand = MongoAggregationExpressionRenderer.RenderOperand(stage.Operand, placeholders);
            group.Add(nullRowField, new BsonDocument("$max", new BsonDocument("$lte", new BsonArray { checkedOperand, BsonNull.Value })));
        }

        return new BsonDocument("$group", group);
    }

    private static BsonDocument RenderKeyedGroup(MongoGroupStage stage, PlaceholderTable placeholders)
    {
        var grouping = stage.Grouping;

        BsonValue id;
        if (grouping.IsCompositeKey)
        {
            var idDoc = new BsonDocument();
            foreach (var part in grouping.Key)
            {
                // A part of a construction inside the key is named by its path.
                var owner = idDoc;
                var names = part.Name!.Split('.');
                foreach (var name in names[..^1])
                {
                    if (!owner.Contains(name))
                        owner.Add(name, new BsonDocument());
                    owner = owner[name].AsBsonDocument;
                }

                owner.Add(names[^1], TryRenderEqualityKey(part.FieldRef, placeholders, part.StoredProperty) ?? TryRenderKeyObject(part) ?? RenderCompositeKeyPart(part.FieldRef, placeholders));
                if (part.MarksMissing)
                {
                    // `$type` answers "missing" only for MISSING (an explicit null is "null"); see MarksMissing.
                    idDoc.Add(part.Name + MongoGroupingKeyPart.MissingMarkerSuffix, new BsonDocument("$eq", new BsonArray
                    {
                        new BsonDocument("$type", MongoAggregationExpressionRenderer.RenderBranch(part.FieldRef, placeholders)), "missing"
                    }));
                }
            }
            id = idDoc;
        }
        else
        {
            // A constant/parameter key part is $literal-wrapped: a "$"-prefixed string as _id (or an _id sub-field)
            // would otherwise be read as a field path and silently group by that field.
            id = TryRenderEqualityKey(grouping.Key[0].FieldRef, placeholders, grouping.Key[0].StoredProperty) ?? TryRenderKeyObject(grouping.Key[0]) ?? MongoAggregationExpressionRenderer.RenderBranch(grouping.Key[0].FieldRef, placeholders);
        }

        var group = new BsonDocument { { "_id", id } };
        foreach (var acc in grouping.Accumulators)
        {
            var operand = acc.Operand is null
                ? 1
                : MongoAggregationExpressionRenderer.RenderBranch(acc.Operand, placeholders);

            group.Add(acc.OutputField, new BsonDocument(acc.Operator, operand));
        }

        for (var i = 0; i < grouping.Key.Count; i++)
        {
            var part = grouping.Key[i];
            if (EqualityKeys.IsComparedByKey(part))
            {
                group.Add(
                    MongoGroupKeyValuesStage.FieldName(grouping, i),
                    new BsonDocument("$first", TryRenderKeyObject(part) ?? RenderCompositeKeyPart(part.FieldRef, placeholders)));
            }
        }

        return new BsonDocument("$group", group);
    }

    // The first stored value of each group in the place of the instant or the number that it was grouped by.
    private static BsonDocument RenderGroupKeyValues(MongoGrouping grouping)
    {
        var values = new BsonDocument();
        for (var i = 0; i < grouping.Key.Count; i++)
        {
            if (EqualityKeys.IsComparedByKey(grouping.Key[i]))
            {
                values.Add(
                    grouping.IsCompositeKey ? "_id." + grouping.Key[i].Name : "_id",
                    MongoAggregationExpressionRenderer.IfNull("$" + MongoGroupKeyValuesStage.FieldName(grouping, i), BsonNull.Value));
            }
        }

        return new BsonDocument("$set", values);
    }

    // A value with a DateTimeOffset or the text of a number in it as it is compared, by the instant or the number, or null for any other value.
    // storedAs: the property of a value that isn't the field itself.
    private static BsonValue? TryRenderEqualityKey(MongoExpression value, PlaceholderTable placeholders, IProperty? storedAs = null)
    {
        if (EqualityKeys.TextOfNumber(value) is not null || storedAs is not null && StoredValueConversion.HasSeveralTexts(storedAs))
            return MongoAggregationExpressionRenderer.RenderBranch(new MongoConvertExpression(value, value.Type), placeholders);

        if (!EqualityKeys.IsComparedByKey(value))
            return null;

        return value switch
        {
            MongoElementRefExpression { OwnedValue: { } owned, Path: var path }
                => MongoAggregationExpressionRenderer.TryRenderOwnedContents(owned, path, asKey: true)
                   ?? throw new NativeTranslationNotSupportedException("The members of an owned object can't be compared."),
            MongoDocumentConstructionExpression construction
                when MongoAggregationExpressionRenderer.RenderBranch(construction, placeholders) is BsonDocument document
                => MongoAggregationExpressionRenderer.RewriteMembers(
                    construction, document,
                    (member, rendered, _) => TryRenderEqualityKey(member, placeholders) ?? MissingKeyPartAsNull(member, rendered)),
            _ => MongoAggregationExpressionRenderer.RenderBranch(new MongoInstantExpression(value, isKey: true), placeholders)
        };
    }

    // A whole object in the key, by its mapped members, or null if it isn't there.
    private static BsonDocument? TryRenderKeyObject(MongoGroupingKeyPart part)
        => part.FieldRef is MongoElementRefExpression { OwnedValue: { } value, Path: var path }
            ? MongoAggregationExpressionRenderer.TryRenderOwnedContents(value, path)
              ?? throw new NativeTranslationNotSupportedException("The members of an object in the key can't be compared.")
            : null;

    // A composite _id omits a sub-key whose value is missing, so later reads of "_id.<Name>" (HAVING, flatten $project, projection
    // ternaries) would see missing, not null: $eq: [missing, null] is false and a missing and a null part would form two groups
    // where C# forms one. $ifNull: [part, null] normalizes once, here, for every part that may be null. A single-part _id needs
    // no wrapping ($group already groups a missing scalar _id as null). Each part is $literal-wrapped as in RenderKeyedGroup.
    // The members of a constructed object in the key are read the same way.
    private static BsonValue RenderCompositeKeyPart(MongoExpression fieldRef, PlaceholderTable placeholders)
        => MissingKeyPartAsNull(fieldRef, MongoAggregationExpressionRenderer.RenderBranch(fieldRef, placeholders));

    private static BsonValue MissingKeyPartAsNull(MongoExpression fieldRef, BsonValue rendered)
    {
        if (fieldRef is MongoDocumentConstructionExpression construction && rendered is BsonDocument document)
            return MongoAggregationExpressionRenderer.RewriteMembers(
                construction, document, (value, member, _) => MissingKeyPartAsNull(value, member));

        return fieldRef is not (MongoConstantExpression or MongoParameterExpression
                   or MongoFieldExpression { NullSafe: true }) // already renders as $ifNull
               && MongoAggregationExpressionRenderer.MayBeNull(fieldRef)
            ? MongoAggregationExpressionRenderer.IfNull(rendered, BsonNull.Value)
            : rendered;
    }

    private static BsonDocument RenderSkip(
        MongoSkipStage stage,
        PlaceholderTable placeholders)
        => RenderSkip(stage.Offset, stage.NegativeIsEmpty, placeholders);

    private static BsonDocument RenderSkip(MongoExpression count, bool negativeIsEmpty, PlaceholderTable placeholders)
    {
        var skip = new BsonDocument("$skip", MongoValueRenderer.RenderValue(count, placeholders));
        if (negativeIsEmpty)
            skip.Add(NegativeSkipIsEmptyMarker, true);

        return skip;
    }

    private static BsonDocument RenderLimit(
        MongoLimitStage stage,
        PlaceholderTable placeholders)
        => new BsonDocument("$limit", MongoValueRenderer.RenderValue(stage.Limit, placeholders));

    /// <summary>
    /// The pipeline form of a lookup that carries an inner filter, element stages or outer conditions.
    /// </summary>
    /// <remarks>
    /// A join whose inner side was filtered: the predicate is relative to the joined document, i.e. the scope inside the
    /// sub-pipeline. Rendered here, not stored as BSON on the lookup, so a parameter or clock value goes through the placeholder
    /// table and is read per execution instead of frozen into the cached plan. Stages nested by an inner-side collection Include
    /// follow the filter. Same indexable localField/foreignField + pipeline form as CorrelatedReducer.
    /// An element sort or limit (a keyed array behind `OrderBy(..).ToList()`/`FirstOrDefault()`) uses the same shape.
    /// </remarks>
    private static BsonDocument RenderFilteredLookup(
        LookupExpression lookup,
        MongoQueryLanguageRenderer renderer,
        PlaceholderTable placeholders)
    {
        var stages = new BsonArray();

        // A condition on the outer row is constant per outer row: a `let` of its field and a `$match` on it, so a group the condition
        // rejects is empty. The `let` is merged into whichever form carries the key below.
        var (outerLet, outerGate) = RenderOuterGate(lookup, placeholders);

        // A composite key matches every pair in the let/$expr form, ahead of the filter.
        BsonDocument? compositeLet = null;
        if (lookup.CompositeKey is { } compositeKey)
        {
            var (let, match) = LookupExpression.CompositeKeyLetAndMatch(compositeKey, byInstant: !lookup.ConnectsEntities);
            compositeLet = let;
            stages.Add(new BsonDocument("$match", new BsonDocument("$expr", match)));
        }

        if (outerGate is not null)
            stages.Add(outerGate);

        // The key and pipeline form without a `let` of its own adds the guard itself.
        if (compositeLet is not null && lookup.KeyGuard is { } guard)
        {
            guard.AddLet(compositeLet);
            stages.Add(guard.ToMatchStage());
        }

        // A null local key that must match nothing needs the let form; the filter then follows the key match.
        if (lookup.ExcludesNullLocalKey)
            stages.Add(new BsonDocument("$match", new BsonDocument("$expr", lookup.NullExcludingMatch())));

        if (lookup.InnerPredicate is { } innerPredicate)
            stages.Add(new BsonDocument("$match", renderer.Render(innerPredicate, placeholders)));

        // The arrays of the collections the element is itself correlated with, which a per-element key reads.
        foreach (var nested in lookup.ElementNestedLookups)
            stages.Add(RenderLookup(nested, renderer, placeholders));

        // Sort, then limit: the first element is the first by the ordering. Element stages are constants (field paths, directions), baked.
        if (lookup.ElementSort.Count > 0)
        {
            var sort = new BsonDocument();
            foreach (var (field, direction) in lookup.ElementSort)
                sort.Add(field, direction);
            stages.Add(new BsonDocument("$sort", sort));
        }

        if (lookup.ElementSkip is { } skip)
            stages.Add(RenderSkip(skip, lookup.ElementSkipNegativeIsEmpty, placeholders));

        if (lookup.ElementLimit is { } limit)
            stages.Add(new BsonDocument("$limit", MongoValueRenderer.RenderValue(limit, placeholders)));

        stages.AddRange(lookup.PipelineStages.Select(s => RenderLookupPipelineStage(s, renderer, placeholders)));

        if (compositeLet is not null)
        {
            compositeLet.AddRange(outerLet);
            return new BsonDocument("$lookup", new BsonDocument
            {
                { "from", lookup.From },
                { "let", compositeLet },
                { "pipeline", stages },
                { "as", lookup.As }
            });
        }

        if (lookup.ExcludesNullLocalKey)
        {
            var nullExcludingLet = lookup.NullExcludingLet();
            nullExcludingLet.AddRange(outerLet);
            return new BsonDocument("$lookup", new BsonDocument
            {
                { "from", lookup.From },
                { "let", nullExcludingLet },
                { "pipeline", stages },
                { "as", lookup.As }
            });
        }

        return lookup.ToKeyedLookupStageDocument(stages, outerLet);
    }

    private static BsonDocument RenderLookup(
        LookupExpression lookup,
        MongoQueryLanguageRenderer renderer,
        PlaceholderTable placeholders)
    {
        // A lookup carrying an inner filter, element stages or outer conditions needs the pipeline form.
        if (lookup.InnerPredicate is not null || lookup.HasElementStages || lookup.HasOuterConditions)
        {
            return RenderFilteredLookup(lookup, renderer, placeholders);
        }

        // A lookup only a Count reads brings back the count, not every related document.
        if (lookup.RendersAsCount)
        {
            return lookup.ToKeyedLookupStageDocument([.. NarrowingStages(), new BsonDocument("$count", LookupExpression.CountField)]);
        }

        // A lookup only a bare Any reads brings back one id, and the scan stops at the first match.
        if (lookup.RendersAsPresence)
        {
            return lookup.ToKeyedLookupStageDocument(
                [.. NarrowingStages(), new BsonDocument("$limit", 1), new BsonDocument("$project", new BsonDocument("_id", 1))]);
        }

        // CorrelatedReducer uses localField/foreignField plus a pipeline ($match/$sort/$limit:1): an indexable
        // equality join. ToLookupStageDocument's let+pipeline ($expr) shape is for kinds like NestedInclude,
        // which have no single equality field at this level.
        if (lookup.PipelineKind == LookupPipelineKind.CorrelatedReducer)
        {
            return lookup.ToKeyedLookupStageDocument(
                new BsonArray(lookup.PipelineStages.Select(s => RenderLookupPipelineStage(s, renderer, placeholders))));
        }

        return lookup.ToLookupStageDocument(s => RenderLookupPipelineStage(s, renderer, placeholders));

        // The only stages a lookup that renders as a count or a presence can have: the $match on the discriminator of a derived type.
        IEnumerable<BsonDocument> NarrowingStages()
            => lookup.PipelineStages.Select(s => RenderLookupPipelineStage(s, renderer, placeholders));
    }

    // A filter's parameters go through the placeholder table, so they are read per execution.
    private static BsonDocument RenderLookupPipelineStage(
        LookupPipelineStage stage,
        MongoQueryLanguageRenderer renderer,
        PlaceholderTable placeholders)
        => stage switch
        {
            LookupDocumentStage document => document.Document,
            LookupFilterStage filter => new BsonDocument("$match", renderer.Render(filter.Predicate, placeholders)),
            LookupNestedStage nested => RenderLookup(nested.Lookup, renderer, placeholders),
            // NormalizePagingStages then applies to it the rules it applies to the root's Skip and Take.
            LookupPagingStage paging => new BsonDocument(
                paging.Operator,
                MongoValueRenderer.RenderValue(
                    new MongoParameterExpression(paging.ParameterName, forSerialization: null, valueType: typeof(int)), placeholders)),
            _ => throw new NativeTranslationNotSupportedException($"Unsupported $lookup pipeline stage '{stage.GetType().Name}'.")
        };

    /// <summary>
    /// The <c>let</c> variables and the <c>$match</c> of a lookup's <see cref="LookupExpression.OuterConditions"/>: each outer field
    /// null-normalized (a missing field reads as C# reads it, null), compared with the rendered value, and with a guard also not null.
    /// </summary>
    private static (BsonDocument Let, BsonDocument? Gate) RenderOuterGate(LookupExpression lookup, PlaceholderTable placeholders)
    {
        var let = new BsonDocument();
        if (!lookup.HasOuterConditions)
            return (let, null);

        var conditions = new BsonArray();
        for (var i = 0; i < lookup.OuterConditions.Count; i++)
        {
            var condition = lookup.OuterConditions[i];
            var variable = $"o{i}";
            let.Add(variable, new BsonDocument("$ifNull", new BsonArray { $"${condition.LocalField}", BsonNull.Value }));

            if (condition.Guarded)
                conditions.Add(new BsonDocument("$ne", new BsonArray { $"$${variable}", BsonNull.Value }));

            conditions.Add(new BsonDocument("$eq",
                new BsonArray { $"$${variable}", MongoAggregationExpressionRenderer.RenderBranch(condition.Value, placeholders) }));
        }

        return (let, new BsonDocument("$match", new BsonDocument("$expr", new BsonDocument("$and", conditions))));
    }

    private static BsonDocument RenderUnwind(LookupExpression lookup, bool preserveNullAndEmptyArrays)
        => lookup.ToUnwindStageDocument(preserveNullAndEmptyArrays);

    // An $unwind of a lookup that matches at most one document, as the lookup's array field replaced by its first element. An inner
    // unwind drops the rows whose array is empty, so a $match precedes the $set; a left-outer one keeps them, and $arrayElemAt of an
    // empty array is missing, which $set leaves out, as $unwind with preserveNullAndEmptyArrays does.
    private static IEnumerable<BsonDocument> RenderSingleMatchUnwind(MongoUnwindStage stage)
    {
        var field = stage.Lookup.As;

        if (!stage.PreserveNullAndEmptyArrays)
        {
            yield return new BsonDocument("$match", new BsonDocument(field + ".0", new BsonDocument("$exists", true)));
        }

        yield return new BsonDocument("$set", new BsonDocument(
            field, new BsonDocument("$arrayElemAt", new BsonArray { "$" + field, 0 })));
    }

    // Renders $unionWith with the operand pipeline in the shared placeholder table, then, for Union, the
    // full-document dedup.
    private static IEnumerable<BsonDocument> RenderUnionWith(
        MongoUnionWithStage stage,
        MongoQueryLanguageRenderer renderer,
        PlaceholderTable placeholders)
    {
        var innerPipeline = new BsonArray();
        foreach (var rendered in RenderOperandStages(stage.OperandStages, renderer, placeholders))
            innerPipeline.Add(rendered);   // shared placeholders

        yield return new BsonDocument("$unionWith", new BsonDocument
        {
            { "coll", stage.OperandCollectionName },
            { "pipeline", innerPipeline }
        });

        if (stage is { Dedup: true, By: { } by })
        {
            yield return RenderGroupByValues(by, placeholders);
            yield return ReplaceRootStage(MongoGroupByRootStage.FirstField);
        }
        else if (stage.Dedup)
        {
            yield return GroupByRootStage();
            yield return ReplaceRootStage("_id");
        }
    }

    // Intersect/Except as a source-tagging pipeline over the same collection (so $$ROOT equality is well-defined): dedup and tag
    // each side (_a first, _b second), union, regroup by full document, then $match (Intersect: _a && _b; Except: _a && !_b).
    // _a/_b sit beside _doc, so they can't collide with entity fields.
    private static IEnumerable<BsonDocument> RenderSetDifference(
        MongoSetDifferenceStage stage,
        MongoQueryLanguageRenderer renderer,
        PlaceholderTable placeholders)
    {
        // With values to compare, those are the _id of the first $group, and stay beside the first document of the group as _key.
        var by = stage.By;
        BsonDocument Dedup() => by is null ? GroupByRootStage() : RenderGroupByValues(by, placeholders);
        BsonDocument Tag(bool a, bool b)
        {
            var tagged = new BsonDocument
            {
                { "_id", 0 },
                { "_doc", by is null ? "$_id" : "$" + MongoGroupByRootStage.FirstField },
                { "_a", new BsonDocument("$literal", a) },
                { "_b", new BsonDocument("$literal", b) }
            };
            if (by is not null)
                tagged.Add("_key", "$_id");

            return new BsonDocument("$project", tagged);
        }

        yield return Dedup();
        yield return Tag(a: true, b: false);

        // Inner (second operand) side, rendered into the shared placeholder table, itself deduped + tagged.
        var innerPipeline = new BsonArray();
        foreach (var rendered in RenderOperandStages(stage.OperandStages, renderer, placeholders))
            innerPipeline.Add(rendered);   // shared placeholders
        innerPipeline.Add(Dedup());
        innerPipeline.Add(Tag(a: false, b: true));
        yield return new BsonDocument("$unionWith", new BsonDocument
        {
            { "coll", stage.OperandCollectionName },
            { "pipeline", innerPipeline }
        });

        // Re-unify by full document; collapse the side flags (BSON false < true, so $max over the group is
        // "present on that side").
        var regroup = new BsonDocument
        {
            { "_id", by is null ? "$_doc" : "$_key" },
            { "_a", new BsonDocument("$max", "$_a") },
            { "_b", new BsonDocument("$max", "$_b") }
        };
        if (by is not null)
            regroup.Add("_doc", new BsonDocument("$first", "$_doc"));

        yield return new BsonDocument("$group", regroup);

        var keepInB = stage.Kind == MongoSetOperationKind.Intersect;
        yield return new BsonDocument("$match", new BsonDocument { { "_a", true }, { "_b", keepInB } });

        yield return ReplaceRootStage(by is null ? "_id" : "_doc");
    }

    // { $group: { _id: "$$ROOT" } }: whole-document dedup (Distinct(), Union, each Intersect/Except side).
    private static BsonDocument GroupByRootStage()
        => new("$group", new BsonDocument("_id", "$$ROOT"));

    // { $replaceRoot: { newRoot: "$_id" } }: restores the document a preceding $group put under the field.
    private static BsonDocument ReplaceRootStage(string field)
        => new("$replaceRoot", new BsonDocument("newRoot", "$" + field));

    /// <summary>
    /// Clones the template and substitutes every placeholder sentinel with its serialized runtime value.
    /// </summary>
    /// <param name="parameterValues">Must contain every parameter recorded in <see cref="_placeholders"/>.</param>
    /// <exception cref="InvalidOperationException">A parameter is missing, or the template has a deferred slot (use <see cref="Build(in MongoNativeBuildContext)"/>).</exception>
    public BsonDocument[] Build(IReadOnlyDictionary<string, object?> parameterValues)
    {
        if (_hasDeferredSlot)
            throw new InvalidOperationException(
                "MongoPipelineFactory.Build(parameterValues) cannot bind a template containing a deferred "
                + "stage slot: such a stage is constructed at Build time and needs the serializer factory, "
                + "query logger and additional-state dictionary carried by MongoNativeBuildContext. "
                + "Call Build(in MongoNativeBuildContext) instead. "
                + "This is a bug in the query compilation pipeline.");

        // Runtime-computed values (a closed clock subtree) are evaluated per Build, never baked into the template.
        parameterValues = RuntimeParameterValues.Wrap(parameterValues, _placeholders.RuntimeEvaluators);

        var result = new BsonDocument[_template.Count];
        for (var i = 0; i < _template.Count; i++)
            result[i] = SubstituteDocument(_template[i].CloneDocument(), parameterValues);

        NormalizePagingStages(result);

        return result;
    }

    /// <summary>
    /// Builds this execution's pipeline: runs deferred slots, clones baked ones, then substitutes sentinels
    /// across the whole result (including deferred output, e.g. a vector-search pre-filter).
    /// </summary>
    public BsonDocument[] Build(in MongoNativeBuildContext context)
    {
        // Runtime-computed values (a closed clock subtree) are evaluated per Build, never baked into the template.
        var parameterValues = RuntimeParameterValues.Wrap(context.ParameterValues, _placeholders.RuntimeEvaluators);
        var buildContext = context with { ParameterValues = parameterValues };
        var result = new BsonDocument[_template.Count];

        for (var i = 0; i < _template.Count; i++)
        {
            var slot = _template[i];

            var document = slot.IsDeferred ? slot.Build(buildContext) : slot.CloneDocument();

            result[i] = SubstituteDocument(document, parameterValues);
        }

        NormalizePagingStages(result);

        return result;
    }

    /// <summary>
    /// MongoDB rejects <c>$limit: 0</c>, but <c>Take(0)</c> must return empty, so it is rewritten to an
    /// always-false <c>$match</c> (an impossible <c>$type</c>). Negative <c>$limit</c> or
    /// <c>$skip</c> throws <see cref="ArgumentOutOfRangeException"/> client-side.
    /// </summary>
    // Marks a $skip that is an ElementAtOrDefault index; NormalizePagingStages removes it, so it never reaches the server.
    private const string NegativeSkipIsEmptyMarker = "__negativeSkipIsEmpty";

    private static void NormalizePagingStages(BsonDocument[] pipeline)
    {
        for (var i = 0; i < pipeline.Length; i++)
        {
            var stage = pipeline[i];

            if (stage.TryGetValue("$limit", out var limitValue))
            {
                var limit = limitValue.ToInt64();
                if (limit == 0)
                {
                    pipeline[i] = new BsonDocument("$match", MongoQueryLanguageRenderer.AlwaysFalseFilter());
                    continue;
                }

                if (limit < 0)
                    throw new ArgumentOutOfRangeException("count",
                        $"Take must be positive; got {limit}.");
            }
            else if (stage.TryGetValue("$skip", out var skipValue))
            {
                var skip = skipValue.ToInt64();

                // ElementAtOrDefault of a negative index is the default, not an error: select nothing.
                if (stage.Contains(NegativeSkipIsEmptyMarker))
                {
                    stage.Remove(NegativeSkipIsEmptyMarker);
                    if (skip < 0)
                    {
                        pipeline[i] = new BsonDocument("$match", MongoQueryLanguageRenderer.AlwaysFalseFilter());
                        continue;
                    }
                }

                if (skip < 0)
                    throw new ArgumentOutOfRangeException("count",
                        $"Skip must be non-negative; got {skip}.");
            }

            // A $lookup sub-pipeline (an element leaf's Skip/Take) needs the same rules: `$limit: 0` is a server error there too.
            foreach (var nested in new[] { "$unionWith", "$lookup" })
            {
                if (stage.TryGetValue(nested, out var nestedValue)
                    && nestedValue.IsBsonDocument
                    && nestedValue.AsBsonDocument.TryGetValue("pipeline", out var innerPipeline)
                    && innerPipeline.IsBsonArray)
                {
                    var innerArray = innerPipeline.AsBsonArray.Select(d => d.AsBsonDocument).ToArray();
                    NormalizePagingStages(innerArray);
                    nestedValue.AsBsonDocument["pipeline"] = new BsonArray(innerArray);
                }
            }
        }
    }

    private BsonDocument SubstituteDocument(
        BsonDocument doc,
        IReadOnlyDictionary<string, object?> parameterValues)
    {
        for (var i = 0; i < doc.ElementCount; i++)
        {
            var element = doc.GetElement(i);

            // A filter with a condition that is false in this execution matches nothing, whatever stands beside it. Servers before 8.3 don't use
            // an index for an $or with a constant $expr in it, but do with this filter.
            if (element.Name == "$expr" && ParameterCondition(element.Value, parameterValues) == false)
                return MongoQueryLanguageRenderer.AlwaysFalseFilter();

            var newValue = SubstituteValue(element.Value, parameterValues);
            if (ReferenceEquals(newValue, element.Value))
                continue;

            if (MongoQueryLanguageRenderer.StrictOperator(element.Name) is { } strict && IsNullParameter(element.Value, parameterValues))
            {
                doc.RemoveAt(i--);
                doc[strict] = newValue;
            }
            else
            {
                doc[i] = newValue;
            }
        }

        return doc;
    }

    // The value in this execution of an expression that is a bool parameter or a negated one; null if it is anything else. A bool that isn't a
    // parameter can be data: `x.Flags == EF.Constant(flags)` with a key "$expr" in the dictionary.
    private bool? ParameterCondition(BsonValue expression, IReadOnlyDictionary<string, object?> parameterValues)
        => PlaceholderTable.TryGetPlaceholderIndex(expression, out _) ? (SubstituteValue(expression, parameterValues) as BsonBoolean)?.Value
            : expression is BsonDocument { ElementCount: 1 } not && not.TryGetValue("$not", out var operand) && operand is BsonArray { Count: 1 } operands
                ? !ParameterCondition(operands[0], parameterValues)
                : null;

    /// <summary>Whether <paramref name="sentinel"/> stands for a parameter whose value is null in this execution.</summary>
    /// <remarks>
    /// The .NET value, and not what it is stored as. A range that is to match null has <see cref="BsonNull"/> as its ends
    /// (<c>x.Sent == sent</c> over a <see cref="DateTimeOffset"/>), and a converter can store a value as null.
    /// </remarks>
    private bool IsNullParameter(BsonValue sentinel, IReadOnlyDictionary<string, object?> parameterValues)
    {
        if (!PlaceholderTable.TryGetPlaceholderIndex(sentinel, out var index))
            return false;

        var entry = _placeholders.Entries[index];
        var value = parameterValues[entry.Name];
        return (entry.ArrayElementIndex is { } elementIndex ? ElementOf(value, elementIndex, entry.Name) : value) is null;
    }

    internal static object? ElementOf(object? value, int elementIndex, string name)
        => value switch
        {
            System.Collections.IList list => list[elementIndex],
            System.Runtime.CompilerServices.ITuple tuple => tuple[elementIndex],
            _ => throw new InvalidOperationException(
                $"MongoPipelineFactory.Build: parameter '{name}' "
                + $"was expected to be an array/list or tuple but was '{value?.GetType().Name ?? "null"}'.")
        };

    private BsonValue SubstituteValue(
        BsonValue value,
        IReadOnlyDictionary<string, object?> parameterValues)
    {
        // Test for sentinel BEFORE recursing — a sentinel is a one-element BsonDocument.
        if (PlaceholderTable.TryGetPlaceholderIndex(value, out var index))
        {
            var parameterValue = SerializeParameter(index, parameterValues);
            return _placeholders.Entries[index] switch
            {
                { ArrayEquality: { } comparison } entry
                    => MongoQueryLanguageRenderer.ArrayEqualityOperators(comparison, parameterValue, entry.ItemsCanBeArrays),
                { NestedArrayMembershipPath: { } path }
                    => MongoQueryLanguageRenderer.NestedArrayMembershipFilters(path, parameterValue.AsBsonArray),
                { ArrayMembershipNegated: { } negated }
                    => MongoQueryLanguageRenderer.ArrayMembershipOperators(negated, parameterValue.AsBsonArray),
                _ => parameterValue
            };
        }

        return value switch
        {
            BsonDocument doc => SubstituteDocument(doc, parameterValues),
            BsonArray array => SubstituteArray(array, parameterValues),
            _ => value   // scalar — already baked constant, no substitution needed
        };
    }

    private BsonArray SubstituteArray(
        BsonArray array,
        IReadOnlyDictionary<string, object?> parameterValues)
    {
        for (var i = 0; i < array.Count; i++)
        {
            // Read once: a lazily-materializing array returns a fresh BsonValue per access.
            var element = array[i];
            var newValue = SubstituteValue(element, parameterValues);

            // Assign only on replacement: writing to the driver's read-only $vectorSearch QueryVectorBsonArray
            // throws.
            if (!ReferenceEquals(newValue, element))
                array[i] = newValue;
        }

        return array;
    }

    private BsonValue SerializeParameter(
        int index,
        IReadOnlyDictionary<string, object?> parameterValues)
    {
        var (name, serializer, isArray, regexKind, entityMemberProperty, arrayElementIndex, regexOptions, compositeKeys,
                stringComparison, bitTest, nullMatchesNull) =
            _placeholders.Entries[index];

        // Coerces to the serializer's ValueType (which differs from the property ClrType the compile-time path
        // uses when a value converter is present) and serializes via the shared path used for constants.
        BsonValue Serialize(object? value)
            => value as BsonMaxKey // equals nothing (TranslateEqualsBoxedParameter)
               ?? BsonValueSerializer.SerializeNullAware(serializer!, BsonValueSerializer.Coerce(serializer!.ValueType, value));

        if (!parameterValues.TryGetValue(name, out var rawValue))
            throw new InvalidOperationException(
                $"MongoPipelineFactory.Build: parameter '{name}' (placeholder index {index}) "
                + "is not present in parameterValues. This is a bug in the query compilation pipeline.");

        // Composite-key entity-list Contains: the value is the entity list; build the per-entity key conjunctions.
        if (compositeKeys is not null)
            return CompositeKeyClauses.Build((System.Collections.IEnumerable)(rawValue ?? Array.Empty<object>()), compositeKeys);

        // Entity-list Contains (`customers.Contains(c)`): the value is an array of entities; extract each key.
        // Null elements stay BSON null (see MongoExpressionTranslator.TryTranslateEntityListContains). Must
        // precede the single-entity branch, which would misread the array as one entity.
        if (entityMemberProperty is not null && isArray)
        {
            // A null list (a captured/context member that is unset) is an empty list, as EF Core treats a null
            // collection parameter: Contains matches nothing (EF-X701). The composite-key branch above does the same.
            if (rawValue is null)
                return new BsonArray();

            var getter = entityMemberProperty.GetGetter();
            var array = new BsonArray();
            foreach (var element in (System.Collections.IEnumerable)rawValue!)
            {
                if (element is null)
                {
                    array.Add(BsonNull.Value);
                    continue;
                }

                if (!entityMemberProperty.DeclaringType.ClrType.IsInstanceOfType(element))
                    continue; // another object in a list of object or of an interface

                // An entity without a key is equal to no document, also to none at all, which a null item is.
                if (getter.GetClrValue(element) is { } key)
                    array.Add(Serialize(key));
            }

            return array;
        }

        // Entity equality (`c == local`): the value is an entity; extract its key before normal serialization.
        // A NULL entity (`local == null` at run time, or a terminal `Contains(null)`) has no key: compare against BSON
        // null. No persisted primary key matches it ("an entity never equals null"), while a navigation comparison
        // (`o.Customer == local`) correctly matches the null-FK rows. Handing null to the key serializer would throw.
        if (entityMemberProperty is not null)
        {
            if (rawValue is null)
                return BsonNull.Value;

            rawValue = entityMemberProperty.GetGetter().GetClrValue(rawValue);
        }

        // An entity without a key is equal to no document, also to a missing one, whose key reads as null: no document has this key.
        if (rawValue is null && _placeholders.Entries[index].IsEntityKey)
            return BsonMinKey.Value;

        // `args[0]` into a compiled query's array parameter (NativeQueryParameter.TryGetParameterArrayElementIndex)
        // or an element of a funcletized Tuple (MongoExpressionTranslator.TryDecomposeTupleOperand): the value is
        // the whole list/tuple, so extract the element per execution.
        if (arrayElementIndex is int elementIndex)
            rawValue = ElementOf(rawValue, elementIndex, name);

        // Parameterized string.Compare/CompareTo: the operators depend on whether the value is null.
        if (stringComparison is { } relation)
            return MongoQueryLanguageRenderer.StringComparisonOperators(relation, serializer is null ? BsonValue.Create(rawValue) : Serialize(rawValue));

        // Parameterized flag test: the operators depend on the value's sign and on whether it is null.
        if (bitTest is { } expected)
            return MongoQueryLanguageRenderer.ParameterBitTestOperators(rawValue, expected);

        // Parameterized StartsWith/EndsWith/Contains/Like: escape and anchor per execution; a Regex.IsMatch pattern
        // passes through verbatim. Matches MongoQueryLanguageRenderer.RenderRegex's constant branch.
        if (regexKind is not null)
        {
            // A null parameter is only known per execution, after translation (a literal null
            // is folded earlier, in MongoExpressionTranslator). Match nothing rather than throwing from Regex.Escape.
            // For StartsWith/EndsWith/Contains this is what EF relational does, and the negation matches every row. A
            // null Regex.IsMatch pattern gets the same, but there EF's negated form returns no rows (NOT NULL is
            // NULL) while this returns every row: a known divergence, pinned by NativeStringNullTermTests.
            // "(?!)" can never match, so { $not: /(?!)/ } is the complement.
            // A string.Equals against a captured null matches a null or missing field, which the value BsonNull says.
            if (rawValue is null && nullMatchesNull)
                return BsonNull.Value;

            if (rawValue is null || rawValue == MongoRegexPatternBuilder.NoTerm)
                return new BsonRegularExpression(MongoRegexPatternBuilder.NeverMatchPattern);

            var term = rawValue is char ch ? ch.ToString() : (string)rawValue;
            var pattern = MongoRegexPatternBuilder.BuildPattern(term, regexKind.Value);
            return new BsonRegularExpression(pattern, regexOptions);
        }

        // No property (a Skip/Take count, a branch of ?:): only the value's type to go on. The char operand of a string operator has a serializer.
        if (serializer is null)
            return MongoValueRenderer.SerializeByType(rawValue);

        // Parameterized $in/$nin collection: serialize each element with the element serializer.
        if (isArray)
        {
            // See the entity-list branch: an unset list is an empty array, not a build-time NullReferenceException (EF-X701).
            if (rawValue is null)
                return new BsonArray();

            var array = new BsonArray();
            foreach (var element in (System.Collections.IEnumerable)rawValue)
                array.Add(Serialize(element));

            return array;
        }

        return Serialize(rawValue);
    }
}
