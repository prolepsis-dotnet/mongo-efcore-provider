---
area: Query / LINQ translation
scope: ["src/MongoDB.EntityFrameworkCore/Query/**"]
reviewer-agent: query-reviewer
adjacent-areas: [Storage, Metadata, Serializers, "C# driver LINQ v3"]
---

# Query — AGENTS.md

Translates `IQueryable<T>` into aggregation pipelines via two paths, chosen at compile time by `MongoQueryProvider`:

- **Driver-LINQ (opt-in):** the query goes to the driver's LINQ v3 provider (`MongoQueryProvider.DriverLinq`), as in earlier releases.
- **Native (default):** `MongoQueryProvider.Native` builds the `BsonDocument[]` pipeline from the provider's own query
  tree; anything not representable natively falls back to the driver's LINQ v3 provider.
  `MongoQueryProvider.NativeOnly` throws at compile time instead of falling back.

Which path a query takes, the exact MQL, and the exception type for an unsupported shape are not contract.

## Pipeline

The QMTEV populates the native IR (`MongoSelectDefinition`) via `Native*Binder`s and always also captures the raw chain
(`CapturedExpression`) for the fallback. `MongoShapedQueryCompilingExpressionVisitor` is the gate
(`ClassifyNativeDisposition`): native goes `MongoSelectLowerer` (BSON-free) -> `MongoPipelineFactory` (template +
placeholders); fallback rewrites `CapturedExpression` via `MongoEFToLinqTranslatingExpressionVisitor`.

The template is built once at compile time; only `factory.Build(parameterValues)` runs per execution. `Select.Route` is
the authoritative is-native signal. `MongoExpression.VisitChildren` is a no-op. A question about a
whole tree walks `MongoExpression.Children` (`AnyNode`, or a `switch` with arms for the nodes that need a rule and `Children.All/Any` for the rest), and a
check that keeps a query safe answers "unsafe" for a node it doesn't know. A renderer or rewriter is still a hand-written `switch`.
`MongoQueryTranslationPreprocessor` lifts `VectorSearch` out before nav-expansion (which crashes on it) and re-inserts
it after; re-check if you reorder the preprocessor.

## Invariants

Breaking these usually yields **silently wrong rows**, not a failure.

Gate and fallback:

- **The gate must call the fix's predicate, not restate it.** A gate admitting more than the fix handles yields wrong rows.
- **A recognizer must not mutate then decline.** Stage into locals, commit only after every gate passes.
- **Post-terminal gating.** After a terminal operator (`GroupBy`, `Distinct`, set op, `SelectMany` unwind;
  `HasTerminalOperator`) every later operator must decide explicitly if it can stay native. A `Translate*` override
  bypasses the shared gates and must replicate the check.
  A `Where`, sort or paging operator after the `Select` that confirms a join declines too, unless it follows a finalized `GroupBy`, a
  projected `Distinct` or a projected set operation: those run after the join and give rows of their own (`PostGroupOps`, `TrailingOps`).
  Nor after a `Distinct` of one whole entity of the join (`Join(..).Select(x => x.Inner).Distinct()`): what follows goes after it, in
  `PostJoinOps`. The rows of an inner entity still hold it under `_lookup_<Nav>`, and its CLR type can be the root's, so every operator that takes a
  lambda over them must rewrite it, or it reads the root and gives nulls (`NativeJoinScopeGate.IsDistinctOverInnerEntity`; `TryRewriteDistinctJoinedEntity`
  for a slot operator or an aggregate, `CreateInnerAccess` for a `Select` or a `GroupBy`).
- **Structural classification beats metadata/depth/CLR-type shortcuts** (query filters, join-hop depth,
  self-referencing types defeat them). `DriverLinq` is no escape hatch for a misclassification.
- **Unsupported shapes call `MarkNotNativelyRepresentable(reason)`** so `Route` becomes `Fallback` instead of emitting a
  pipeline that drops the operator. The reason goes into the message of the refusal (`QueryRefusal`, the one place that writes
  it), so it names operators and members and never holds a constant or a parameter's value: print an expression with
  `ExpressionShapePrinter`. `NativeTranslationNotSupportedException` is an `InvalidOperationException`, so a `catch` for that
  type around the lowerer or a renderer would swallow a refusal.
- **Bulk `ExecuteUpdate`/`ExecuteDelete` (EF9+) are rendered natively under `Native`/`NativeOnly`, and by the driver-LINQ bridge
  (`MongoEFToLinqTranslatingExpressionVisitor`) under `DriverLinq` only. Under `Native` a bulk operation does NOT fall back: what the
  translator declines is refused, because the driver answers differently and a bulk write would lose data (#374).**
  `NativeBulkTranslation` lowers the source query (the same native IR a read uses) once at compile time: the single-command filter is the AND of
  the `$match` stages (ordering, whole-entity `Distinct` and lookups are dropped: they change no document's membership; a predicate that reads a
  dropped lookup's field, `!c.Orders.Any()`, declines (`MongoPipelineFactory.MayReadField`), or it would match every document), the two-phase phase-1 query is the whole pipeline plus a last `{ $project: { _id: 1 } }`
  (run by `MongoBulkOperationExecutor` with `Aggregate`), and a self-referencing `SetProperty` value is rendered into one
  `$set` stage. A value for a property stored in another form than the server computes (converter, representation) must already be in
  that form: constants, captured values and copies of properties stored alike, under conditionals and `??`
  (`TryTranslateInStoredForm`); only an integer or enum stored as another type of number takes a computed value
  (`StoredOrdering.StoresClrValue`). A computed number must fit the property (`TryKeepInRange`, #357): the server's arithmetic widens, so an
  `int` or `long` is converted back on the server (overflow fails the update) and a computed `float`, unsigned or small integer is declined. A computed value that
  `CanBeNull` for a required property is wrapped in `$ifNull` with an expression that fails the command. A copied field must be in every document (required hops only), or be the left of `??`. All or nothing
  (`MongoBulkPlan.IsNative`): any declined part fails the translation; `DriverLinq` never tries. `MongoBulkUpdate`/`MongoBulkTargetQuery` are plain data, so the plan holds no
  driver update or LINQ type. The refusals below still run before a native render (a deliberately conservative net).
  A checked narrowing cast is refused, because .NET throws for a value that doesn't fit.
  A bulk operation refuses text the server forms differently from .NET (`BulkTextFormRefusal`, #298), in the native render too:
  `ToString()`/concatenation over a stored `char`, an enum with flags and dates, in each value that a `?:` or `??` can choose (#535).
  `EF.Property<object>(x, "When")` is given the property's own type before translation (`NamedPropertyTextRewriter`), for queries too: the text goes by the type of
  the C# expression, never by that of the translated field, which has lost a cast such as `(int)x.Level`.
  The rest of this bullet is a guard from when the driver rendered these operations. Over a
  complex collection's elements (EF10) a bulk operation is still guarded by a POSITIVE list, not the query net's deny-list: every element read must be an
  atom the driver answers like the native null-element rule (`member ==/!= v` with `v` non-null and not a `false` bool; a bare non-nullable, default-serialized bool member
  and `!`; a list that can't hold null `.Contains(member)`; `&&`/`||`/`!` over those) under `Any`/`All`/`Count`/`LongCount`/
  `Where`/`Skip`/`Take` over a REQUIRED collection whose CLR type a `List<T>` fits (`IsNormalizableToEmptyList`, the bridge's own
  coalesce condition: `T[]`/`ObservableCollection<T>` are refused, as are unknown extension nodes); anything else (relational, null tests, `Select`, aggregates, an optional
  collection's operators or null check: the driver's `{p: null}` also matches `[null]`, an element lambda the keying can't
  bind) is refused before any write (`ComplexElementNullGuardRefusal.ThrowIfBulkMisreadsNullElements`, called in every bulk
  plan delegate with this execution's parameter values; explicit `DriverLinq` opts out). A wrong bulk filter deletes data,
  so bulk takes the refusal cost where queries take the net's documented limits. Setters: a complex leaf through REQUIRED single
  complex hops (dotted stored path, `StructuralPath`), a whole complex property/collection from a captured value (serialized by
  `ComplexValueWriter`, as SaveChanges writes it; a required one can't be null); refused: a leaf under an optional complex
  hop (the server's `$set` of a dotted path under a null parent errors mid-operation), a leaf whose element name is empty (not stored),
  a required leaf set to null, a computed value that reads through an optional complex hop unless null-coalesced (a missing value would
  remove or null the target), a whole complex value read from the row,
  a self-referencing value for a BsonRepresentation leaf, and two setters
  whose stored paths contain one another (`ThrowIfSetterPathsOverlap`: the server rejects such a `$set`), and a value LAMBDA containing a
  non-deterministic call (`NonDeterministicCalls.FindFirst` in `BuildSetter`, #70: it reads as per-document but is evaluated once per
  execution and written to every document). A non-lambda value (`SetProperty(o => o.X, Guid.NewGuid())`) is deliberately not checked: on
  EF10+ the C# compiler evaluates it inside the caller's `Action<UpdateSettersBuilder>`, so no call ever reaches the provider, and EF9
  must agree. Refusal messages
  print expressions through `ExpressionShapePrinter` (constants as `?`), never `Expression.ToString()`.
  The source chain is always read through `MongoNonQueryExpression.UnwrapBulkOperator` (classifier, filter, two-phase id query,
  null-element scan), which also strips the OUTERMOST auto-include wrapper navigation expansion leaves for an entity type with an
  included navigation (always on EF9, and for `ExecuteDelete` on EF10+; #69). It loads related data only, so it never changes the
  affected set. Two shapes, matched narrowly: `Select(e => Include(e, ...))` for an owned navigation (auto-included by convention),
  and `LeftJoin(source, DbSet<Related>, ...)` + `Select(ti => Include(ti.Outer, nav, ti.Inner))` (n nested of each) for REFERENCE
  navigations to another collection, which is stripped to `source`. A required navigation's inner `Join` is NOT stripped (it drops
  documents whose reference dangles, changing the affected set), nor is a collection include, nor a `Where` above the join (a
  predicate on the navigation, which stays unsupported); any other `Select` is still refused. A new reader of the chain must go
  through `UnwrapBulkOperator`, not through `CapturedExpression` directly.
- **A recognizer turning a correlated `DbSet` subquery into a navigation** (`db.Orders.Where(o => o.CustomerId == c.X)`
  -> `c.Orders`) must prove `c.X` is that navigation's FK principal key via `NativeCorrelationMatcher` (single-property FK;
  alternate key via `ForeignKey.PrincipalKey`; composite declines). Binding emits `$lookup {localField: principalKey}`,
  so any other outer member silently reads key-correlated rows.

Scope, joins, grouping:

- **Scope resolves by parameter identity (`ReferenceEquals`), never member name** (shared property names across types is
  the regression). Primitive: `MongoExpressionTranslator.TryBeginOwnedHopWalk`.
- **An included collection's subquery is applied whole or refused** (`ExtractFilteredIncludePipeline`); the walk never ends early.
  The user's operators and the target's `HasQueryFilter` are below the `Select` nav-expansion adds for owned types and
  ThenIncludes, and below the `Join`/`LeftJoin` of a reference, so stopping there dropped them. Only the one FK correlation is skipped;
  on EF8/EF9 a query parameter is a `ParameterExpression` and must not be taken for the parent.
- **The shaper of an included or projected collection's element includes its owned navigations** (`WrapWithElementIncludes`). Without them a tracked element
  overwrites its stored owned data on the next save. Its `RootReferenceExpression` has an identity (`CreateIncludedArrayProjection`),
  because the query root may be of the same type.
- **A shaper binding lives as long as its variable** (`_projectionBindings`, scoped by `VisitBlock` and the `IncludeExpression` case). `bsonDocN`/`bsonArrayN`
  is declared by the block that assigns it, so a sibling member (`new { p, Kids = p.Kids.ToList() }`) reads from the row's document, not from the entity's
  variable. Don't lift the variables to the lambda to share them: a sibling evaluated before the entity would read null.
- **A projected collection's `$lookup` goes in its owner's document** (`TryBindProjectedCollectionNavigation`): `_outer` or `_inner` when the driver joins
  (`UsesDriverJoinFields`), else the root or `_lookup_<Nav>`. When the join matched nothing, `$lookup` creates the owner's document to
  hold the (empty) array: the shaper reads a joined document with no key as no entity, and its arrays as empty (`GetJoinedBsonArray`).
  A scalar of it, or of what it owns, is null if the type in the query can be null (`CreateGetScalarExpression`): reading it by the property's own type
  first makes it `0`. If the type can't be null, the placeholder throws. Which joined entity a scalar belongs to is resolved where the leaf is registered
  (`JoinedEntityResolver`), not later by entity type: the root, or two references, can be of the same type. The array is the navigation's whole array (`IsProjectedCollection`), so a paged Include never shares its alias; the native binder stamps the lookup it stages
  at commit (`PendingProjectionStaging.ProjectedCollections`), because the Include may be bound before the collection. A filtered Include throws instead (`AddLookup`).
  The whole root of a native projection is bound by its member, not by an index, so `RewriteCollectionIncludeForLookup` accepts both.
- **A lookup read through a left-outer join must match nothing when that join did (#243).** Its local key is then missing, and `$lookup` matches a
  missing local value to every document whose foreign key is null or missing: unrelated entities, and repeated rows. `LookupExpression.ParentGuard`
  prevents it. A navigation's lookup gets one from `ReadLocalFieldThrough`, the only way to move its `LocalField` into a joined document (don't
  prefix the property by hand), and a raw-key join from `BuildRawKeyJoinLookup`. Every form a lookup renders in honors it. It is `{ <foreign key>: { $ne: null } }`,
  which can use the foreign key's index, unless the key can also be null in a joined document that is there (`join k on c.Region equals k.Region`). That still
  matches null, so the guard then tests whether the joined document has an `_id`. There is no guard where the foreign field is never null, as from the dependent side.
  The references inside an included collection (`NativeIncludeScopes`) prefix the key themselves: `ExcludesNullLocalKey` covers a missing one there.
- **A reference of a collection's element is read from the element's document under its own alias**, never `_inner` (`GetCrossCollectionFieldName`), also when the driver joins.
- **On the bridge a bare `Select(ti => ti.Inner)` over several joins leaves only `_v`.** `RepresentBareInnerJoinLeaf` moves it back to the field the shaper reads. Owned
  auto-includes are looked through; an Include of another document refuses the query, since the `$project` has dropped that document and the shaper would read every row as null.
- **Includes over joins are recognized in one place, by position** (`TryGetJoinedIncludes`, `TryConfirmJoinedIncludes`). nav-expansion adds one join for
  every reference `Include`, and the include reads that join (`ti.Outer.Inner`), so the join is `Joins[k-1]` of the scope it names. Never look for it by
  navigation or by type: two references can have one target, and one navigation can be reached through several parents. The joins no include reads are the
  query's own (an explicit join, a filter on a navigation). Siblings, `ThenInclude`s, references of owned types and collections can be mixed at any depth, on
  the root or on one joined entity. What declines: a reference Include whose target has a query filter or whose foreign key is composite, a collection behind
  an owned type, and an Include after paging that sits between two joins that can change the row count.
  `ReferenceIncludeRecognizerTests` covers the recognizer; `IncludeShapeTests` compares every source shape with LINQ in memory.
- **A collection Include is placed by the document that declares it** (`TryGetDeclaringDocument`): the join its entity is read from says which `$lookup` it goes
  inside. The type is only a fallback for an entity that names no join (`IsCollectionIncludeIntermediateFor`), and two candidates refuse.
  A join holding the Include's `_lookup_<Nav>` alias would be collapsed into it by `AddLookup`; renames use `MongoQueryExpression.GetUnusedLookupAlias`.
- **Sibling types can declare navigations with one name** (`Red.Items`, `Blue.Items`), and `Include("Items")` loads both. Their alias has the declaring type in it,
  `_lookup_Red_Items` (#405), so always get it from `LookupExpression.GetLookupAlias`, never from the navigation's name. `AddLookup` refuses two navigations
  under one alias.
- **A `$lookup` made from a navigation compares every part of its foreign key** (`LookupExpression.CompositeKey`). A prefix for a local field moves all
  the parts (`PrefixLocalField`); setting `LocalField` alone would leave the others reading the root.
- **One of several joined entities** (`Select(ti => ti.Inner ?? ti.Outer)`, `ti.Inner != null ? ti.Inner : ti.Outer`): `TryTranslateJoinedEntityChoice` projects
  every entity and the shaper chooses. The rows still hold all of them, so an operator that compares or reads the chosen entity on the server
  can't follow: `Distinct` and the set operations are refused in every mode (`RefusesChosenEntity`), because the driver would compare the joined
  documents too. That includes a choice inside a construction (`new { E = ti.Inner ?? ti.Outer }`).
- **A sort ahead of a join that can drop or multiply rows is never flipped** for `Last` or `Reverse` (`IsSortAheadOfRowChangingJoins`): that turns the
  documents round, but not the matches of each one. `Last` takes the last joined row instead; `Reverse` declines.
- **Owned auto-includes are transparent to every Include recognizer, but only with nothing non-embedded nested past them**
  (`HasNonEmbeddedThenInclude`; otherwise that navigation is left unloaded in silence). That goes for the join unwrap too
  (`IsTransparentIdentifierMemberAccessSelector`): `Include(o => o.Address.Region)` arrives as `ti.Outer` under owned includes only (#231).
  Nav-expansion mixes them with the user's Includes in any order, on the root and inside an included collection's own `Select(k => Include(k, ...))` (#212):
  - **A filter is a `LookupFilterStage` of `LookupExpression.PipelineStages`, not BSON (#228).** `MongoPipelineFactory` renders it through the
    placeholder table, so a parameter is read per execution. Whatever else reads the stages must check `HasNativeOnlyStages` and refuse (the
    driver-LINQ bridge's constructor does, and `ToLookupStageDocument` throws without a renderer).
  - **A filter has the root's null handling (#183)**: `NativeIncludeScopes.TranslateFilter` gives the predicate to `MongoExpressionTranslator`,
    with a joined scope for each reference it reads. So `!x.Name.StartsWith(..)` matches a null `Name`, unlike EF's in-memory provider. Don't
    add a null rule that applies only here: a query filter must keep the same entities at the root and in an `Include`.
  - **`NativeIncludeScopes` resolves `ti.Outer`/`ti.Inner` from the shape of the source**, and builds a joined reference's `$lookup`. The join runs
    where nav-expansion put it, only if a filter reads it or the referenced type has a query filter; otherwise a ThenInclude adds its own
    (`AddReferenceLookupStages`, which skips a reference that is already there: a second, unfiltered `$lookup` under the same alias would undo the
    filter). A joined document that no ThenInclude reads is `$unset`. A reference of a reference has an alias at the element's root,
    because a `$lookup` into a missing sub-document creates it.
  - Refused: a leaf that reads two references, or a reference and an owned type, a sort key read through a reference, a composite foreign key, and a filter that reads a
    navigation which the referenced type's own query filter also reads (nav-expansion reuses the join inside the reference's subquery).
  - The element shaper includes the element's owned navigations (see above), and `BsonDocumentInjectingExpressionVisitor`
    must visit them, or an absent owned reference of an element is materialized rather than read as null.
- **An expression over several documents of a joined row** (`o.Label == o.Customer.Region.Name`, `||`, sort keys, aggregates, projected
  values; #217) goes through `NativeJoinScopeTranslator.TryRewriteJoined`, which gives each joined document its own parameter, and
  `MongoExpressionTranslator`'s joined scopes (`MongoExpressionTranslator.JoinedScopes.cs`). A parameter with no scope declines, never resolves
  by type. Every path the translator builds must go through the scope (`JoinPath`, `JoinedScope.Prefix`): an unprefixed one reads
  the root's field of that name, without an error. A document that may be missing (a left-outer level, or one read through it) makes its
  fields `NullSafe`, which is what gives the comparisons their null guards. An entity is compared by key, and `== null` tests its document. The
  single-scope arms run first and keep their pipelines; this is what they decline. What it projects goes through `CreateValueProjection` (#244, below).
- **A whole complex value or an owned object of a joined entity (#285)** is staged by `NativeJoinScopeProjectionBinder` and bound by `TryBindStructuralValue`.
  - A complex value is its element in the joined document (`"$_lookup_Customer.Address"`). It is null when the join matched nothing, `default` for a struct
    that isn't lifted to `Nullable<T>`, and empty for a collection. `ClassifyOptionalAncestors` must see from `Source` that the entity is joined: its type can be the root's.
  - An owned object is read from the whole joined document, which is staged under its level's prefix, because its key says whether there is an entity. Both sides
    match it with `NativeJoinScopeTranslator.TryMatchOwnedReference`.
  - `ComplexValueProjectionExpression.Source` names the document (`ResolveJoinedEntities`), not only its type, or a reader of whole documents takes the first of two references to one type.
  - An owned list (`o.Customer.Tags`, `o.Customer.Home.Notes`) is matched and read the same way, and is empty where there is nothing to hold it. An owned object or
    list of the ROOT (#287) is projected under its own element name, with `_id`: the shaper reads both from the row's document. So a member of the
    result that has the name of that element, but another value, declines (`TryStageRootElement`).
  - Not yet: either kind inside a nested construction.
- **The collection of an entity of a joined row (#287)**, `new { k, Siblings = k.Parent.Kids.ToList() }`, reaches the binder as a query of its own that compares the
  entity's key. `NativeJoinScopeProjectionBinder.TryResolveCollection` matches it on the emit side and `TryBindJoinedCollection` on the shaper side; both use
  `TryMatchProjectedCollectionList`, and both get the alias from `MongoQueryExpression.PlaceProjectedCollection`.
  - The array of a joined entity is in that entity's document, which is staged whole. The root's array is a projection of its own, and its lookup is registered by
    the binder (`AddCollections`), ahead of the shaper, so that a paged Include of the navigation gets another alias.
  - The same collection selected twice is one `$lookup` and one array, read twice.
  - The shaper makes the collection type of the navigation, a `HashSet<T>` for an `ICollection<T>` or `ISet<T>`. `ConvertCollection` copies it to the list that the
    query selects; a cast fails when the query runs.
  - An element type that includes nothing has no `Select` in its query. Without a join that is an element leaf (`TryTranslateReferencedElementLeaf`), so only a
    join scope passes `allowNoSelector`.
  - The `$lookup` creates the document of a joined entity that isn't there (see "A projected collection's `$lookup`" above), so a scalar beside it is null
    only because the shaper tests the document's key (`MongoMixedProjectionBindingRemovingExpressionVisitor.TryBindNativeFieldLeafAsDocumentPath`).
- **A computed value beside an entity, an owned object or an array (#248)** is a leaf of the `$project` like any other, read by its alias. The driver returns whole
  documents for such a projection, which don't have the value, so the binders accept it only if the native pipeline runs the query as far as is known (`MongoQueryExpression.AllowsComputedLeafBesideDocument`:
  not `DriverLinq`, no unsupported operator yet, no operator that reads the rows of the `Select`) and set `MongoSelectDefinition.HasComputedLeafBesideDocument`. If it can't
  run natively after all, it is refused (`ThrowIfComputedLeafNeedsNativePipeline`): the shaper would read null.
  - A null check of a joined entity tests the document's KEY in an aggregation expression (`MongoLookupNullCheckExpression`), because the `$lookup` of a collection
    below it creates the document.
  - Under `DriverLinq` the mixed reader computes what it can on the client, and throws for the `Length` of a string or a part of a date of a joined entity
    (`ThrowIfComputedMember`). It returned null.
- **What follows a `SelectMany` runs over the unwound rows (#284)**: `MongoSelectDefinition.UnwindOps` holds each unwind (`MongoUnwindOp`) and the
  operators after it, in the order written, and `ActiveOps` records there while `IsUnwindTerminalOnly`. The rows are resolved like a joined row
  (`NativeJoinScopeTranslator.TryGetRowScope`, `TryRewriteJoined`): the owner, then one scope for each source.
  - After `{ $unwind: "$Items" }` the owner's `Items` is ONE element. A read of the collection off the owner (`o.Items.Count`) reads a copy of the array,
    which a `$set` before the `$unwind` puts in `__mongoef_unwound` (`TryReadKeptArrays`, `MongoUnwindSource.KeepsArray`): one more scope of the row, so it is translated like
    any other document. The array's own place would fail on the server, or read null, so a new arm that translates an owner-scope expression must use
    `TryRewriteJoined` or ask `ReadsUnwoundCollection`. Not for a referenced collection, nor through a cast of the owner.
    - The copy is made only if something reads it: every row holds the whole array.
    - The operand of a `MongoConcatOp` makes the copies that are read after it (`AppendUnwindStages`).
  - A condition on the elements of an array can read every document of a joined row (`o.Items.Any(x => x.Price > i.Price)`, also over a plain join), but not one
    that a left join can leave out (`TryGetEnclosingScopes`). Each has a path of its own (`MongoOuterFieldExpression`), so whatever resolves a member must prefix it
    with that of `FindJoinedScope` or `FindOuterScope`: without it the root's field of that name is read, without an error. Refused in the list of a group, whose
    rows are not the root of the document.
  - Such a condition can also read an object that the element or the row owns (`x.Size.Width > o.Rank`). The server compares the two values, and a missing one is
    less than any other, so a member behind an optional object is read as null there (`ReadsThroughMissingObject`, `OuterField`). In the aggregates and the key of a
    group the row is `RowParam`, not `SelfParam`, which would turn on the whole-entity arms. In a sorted list of a group it is unknown, and refused (#470).
  - A `Select` over the elements that reads through such an object gives nulls, whatever the type of the value (`x.Items.Select(i => i.Size.Width).Distinct().Any(w => w < 3)`).
    `MongoArrayElementInfo.MayBeNull` says so to the operators after it, through a `Distinct` or set operator: without it the null is less than any value.
  - A join from the rows (`join p in products on i.ProductId equals p.Id`, or a navigation of a referenced element) is one more source
    (`MongoUnwindSource.Join`, `TryTranslateJoinFromUnwoundRows`), not a `JoinInfo`: its `$lookup` reads its key from inside the unwound element, so the
    lowerer emits it in its place among `UnwindOps` and leaves it out of the `$lookup`s before them. The fallback must not see that `$lookup`: the
    driver runs the join itself, so the compile step gives the bridge the joined collection as a join source instead. `DriverLinq` still takes
    `TranslateJoinCore`.
  - The whole element can be any source, not only the last (`join p in products .. select i`): ask `WholeElementSource`, not `UnwindSource`.
  - Whole-element `Distinct` over a referenced collection is a no-op, because each row is a document of its own; not after a join, which can repeat one. Over an
    owned collection it compares contents (`OwnedDistinctRewriter`, below).
  - A `GroupBy` of the rows is one over a join scope (below), with the scope of the rows as `GroupByJoinScope`. The joins among the sources are not confirmed.
  - A `Select` in the collection selector (`SelectMany(o => o.Items.Select(i => ..))`) is moved to the result selector before navigation expansion
    (`InnerSelectHoistingVisitor`), with a `Where` after it, so there is one form to translate. In the same way `GroupBy(key, (k, g) => ..)` becomes
    `GroupBy(key).Select(g => ..)` (`GroupByResultSelectorRewriter`): no translator sees the overload with a result selector.
  - In the final `Select` the shaper evaluates a method or an operator that the server can't (`i.Grade.ToString()`), over the values that it reads, each
    projected as `_cr<N>` (`TryStageClientMember`, `TryGetClientOperands`). The rows are not whole documents, so the mixed reader can't do it.
    What the server would write as other text than .NET (an enum, a bool, a date) is read as it is, not concatenated there. A method of the driver
    (`Truncate`) is left to the driver, and a change of case is null for a null, as in any other `Select`.
  - As an operand of a set operation it needs a projection of values, or a `Distinct` or `GroupBy` of its own. `AppendUnwindStages` runs in the operand's
    pipeline, ahead of its `$group` and `$project`, on either side. After the combine the rows are no longer the unwound ones: ask `IsUnwindTerminalOnly`
    or `IsProjectedSetOpOutput`, not whether there are `UnwindSources`.
  - An unwound document that is in every row is like the root (`PresentUnwoundDocuments`): a required property is only missing from a malformed one,
    and reads as its default then, except one of a derived type. One of an owned reference or a left join can be absent, so its members are null in a set operation.
  - Refused: another `SelectMany` after it, a set operation over whole elements, and a whole entity beside other values.
- **A construction or conditional over a join that can't be read back whole is built by the shaper**
  (`NativeJoinScopeProjectionBinder.TryStageClientMember`): one whose class map names a member differently (`Id` is `_id`), or any over a
  chain. Each value it reads, and a conditional's test, is projected as `_cr<N>`; `MongoSelectDefinition.AddJoinedClientMember` keeps the
  rest for `JoinedClientMemberBinder`, which also turns a query parameter into a read of the query context. Fallback pipelines have no
  `_cr<N>`, so the mixed shaper throws for one instead of reading null.
- **Bare join-scope leaves.** A bare scalar leaf over a chain re-roots onto the ONE scope its hop chain names
  (`TryTranslateSingleScope`), never by CLR type; paging is left to the join gate. A bare INNER entity leaf (`HasBareJoinInnerEntityLeaf`), of a chain too,
  is not the whole-entity streaming shape (that rewriter is typed by the root entity); it is read as a projection leaf instead,
  the inner document under its join level's prefix (`StreamedCollectionSubstituter.TryStreamJoinInner`, which also serves the inner
  entity beside other projected values). A reference Include on the inner entity keeps the DOM (see below). A construction whose members are ALL whole-entity
  inner leaves stages each level whole; `BindResultMember` rebinds each shaper with `alias: null` so a sibling
  `o1.o2` is the same instance.
- **A required reference Include is filtered by the cursor, not the server** (`LookupExpression.CanBeFilteredOnClient`,
  `MongoUnwindStage.ClientFiltered`). In a document database "required" means non-null if present, and a document may point at
  nothing. A server `$match` on a `$lookup`'s output costs about as much as the lookup, so once the whole-entity streaming shaper is chosen
  the compile step sets `MongoQueryExpression.FiltersReferenceLookupsOnClient` (only if the shaper checks EVERY such reference) and rebuilds
  the factory: the stage then renders nothing, the shaper reads the `[doc]` array form (`BuildLookupReferenceDescent` also reads the `$set`
  document form) and returns `default` for a row whose reference is absent, which `QueryingEnumerable` skips (`isDropped`). The lowerer keeps
  the server `$match` + `$set` when any stage after the first such lookup is not a further lookup/unwind (paging, sort or `Where` over
  the join, set operations, a count), because those depend on the dropped rows. Dropped rows must record no tracking.
  A `Distinct` of the outer entity removes the joined document from the rows, so the shaper must not look for it (`IsRemovedByDistinct`, #439).
- **ThenInclude off a reference Include is streamed** (`IsStreamableThenIncludeLookup`, `LookupReferencePlan.AtRoot`). A further reference is a
  `$lookup` of its own at the document's ROOT (`_lookup_Customer`, `localField` `_lookup_Order.CustomerID`), so the root fill loop reads it and
  the parent target's materializer uses it. A collection is an array INSIDE its parent's document (`_lookup_Customer._lookup_Notes`) and is
  streamed only under a REQUIRED parent: under an optional one that matched nothing, `$lookup` still creates the parent document to hold the
  array, a joined entity with no key (the DOM shaper reads it as no reference: `BsonBinding.ReferenceDocumentOrNull`). A reference is read from the lookup at its place,
  parent alias and navigation (`GetStreamingReferenceAliases`), because one navigation or one type can be there several times, and the cursor filters no row when a ThenInclude is present.
- **Collection lookups the streaming shaper does not read.** A Join onto a collection navigation is a flattened `$lookup` (`IsFlattenedCollectionJoin`):
  the whole-entity shaper ignores it, and the joined entity it returns is read as a projection leaf (`TryStreamEntityLeaf`'s collection-navigation
  branch). A ThenInclude collection under an optional parent that matched nothing leaves a key-less placeholder document, which the reader reads as
  no match (`BuildLookupReferenceDescent`, `tolerateNoKey`). The array of a correlated subquery, or of a collection navigation, projected beside other
  values is read into a `List<T>` of entities (`TryStreamEntityCollection`, `MongoEntityListSerializer`); a tracked query's elements are remapped to the
  instances the state manager tracks (`CanonicalList`). An element that includes a collection reads it from the `_lookup_<Nav>` array inside the element
  (`BuildRootEntityReader(readIncludedCollections: true)`), like a ThenInclude collection.
- **A navigation `$lookup` shrinks only when nothing reads its elements** (`LookupExpression.RendersAsCount`/`RendersAsPresence`, native renderer only; the
  driver-LINQ bridge always sees the plain array). A bare `Count` reads `[{n}]` from a `$count` sub-pipeline, a bare `Any` reads `$size >= 1` over a
  `$limit 1` + `_id` sub-pipeline, and a lookup both read is count-shaped. Every reader of the array that needs elements (Include, `Sum`/`Min`/`Max`/`Average`, `MinBy`/`MaxBy`,
  `Any(pred)`, a projected list) must record `ReferencedUse.Array` or register through `AddLookup` (which sets `IsReadAsArray` and points a dropped duplicate at
  the survivor via `MergedInto`); a reader that forgets reads `[{n}]` as its elements. Uses are recorded in `PendingProjectionStaging.LookupUses` and applied at
  commit, never on a lookup an earlier operator registered. Negation of a size comparison does not depend on the query dialect (`IsNegatable`): one with
  no `$exists` form renders through `$expr`.
- **Lookups no shaper reads do not block streaming** (`IsUnreadLookup`): an explicit join (`ForceUnwind`) whose navigation the shaper does not include, the
  array behind a `Count` (`IsBareCountSizeSource`; count- or presence-shaped, see above) and a correlated keyed array only a predicate uses. A join lookup whose navigation IS included
  (two ThenIncludes through one type: `_lookup_Leaf`, `_lookup_Leaf_1`) is not skipped, because the reader would fill both branches from one array. A
  collection Include renamed to leave its plain alias to such an array (`RenamedToAvoidJoinCollision`) is read from the alias it was given
  (`GetStreamingCollectionAliases`); filtered, paged and discriminator-narrowed Includes only change which elements the array holds.
- **A dotted projection alias is a path of sub-documents.** The projection row reader descends one level per segment (`BuildNameLoop`), so an owned collection
  under owned references (`b.Home.Notes`) and a nested construction's scalars (`GetPropertyValueAtPath`, `GetElementValueAtPath`) are slots like any other.
  When a sub-document is a slot and so is something inside it (`new { b.Home, b.Home.Notes }`), each reads its own copy (`ReadSlotsFromCopy`).
  One element of the cursor is read once, so an array read both whole and through a fusable element `Select` cannot be fused. A referenced
  element leaf's keyed array is then read whole and the `Select` re-applied to the list; an owned array's `ScalarMembersOnly` `Select`
  (`OwnedElementStoredSelectExpression`) declines streaming instead, and the DOM shaper serves the query (the `Select` must read the stored
  values, never the constructed elements; #121).
- **A collection Include on a join's inner entity** is the array inside the joined document and streams with it; a REFERENCE Include on it is a `$lookup`
  of its own at the root, which a single-document reader cannot see, so it keeps the DOM. A whole-element `SelectMany` over an owned collection streams: its
  documents are the elements, with no owner document to take keys from. Not with `AsNoTrackingWithIdentityResolution`, where EF Core looks up each row by its
  key: only the DOM shaper reads the owner's key and the position that the pipeline adds to a row (`MongoReplaceRootStage.ShadowField`, #410).
- **A reference or collection Include on an entity that is a slot of its own** (a join's inner entity, the root beside other values) is done by the row reader
  once both slots are read (`MongoStreamedIncludeExpression`, `MongoIncludeFixups` while the row's tracking is deferred): the including entity's tracking is replayed
  AFTER the entities it includes (`MongoQueryContext.TrackAfterIncluded`), which is what makes the state manager wire the graph. A root's own included
  collection is an array inside its document and is read by its reader, not by this. One entity read twice in an untracked projection is two instances, so the
  row reader copies the sub-document and reads each slot from the copy (`ReadSlotsFromCopy`); a tracked query reads it once.
- **ThenInclude through an owned navigation** (`Include(o => o.Buyer).ThenInclude(b => b.Address).ThenInclude(a => a.Region)`) is the same root-level lookup
  as any ThenInclude reference (`IsOwnedWithin`); two ThenIncludes of one navigation under different parents, or through itself (`Parent.Parent`), have lookups
  `_lookup_Leaf`, `_lookup_Leaf_1`, which the reader finds by parent (`GetStreamingReferenceAliases`).
- **An entity with no `$project` is the row's whole document** (`WholeRowAlias`): a client method over it, or a conditional beside its own lookups. The row reader
  copies the document, reads that slot from one copy and every other slot (the lookups inside it) from a second. Anything else the shaper needs of the
  document is read from the lookups it holds; the polymorphic storage conflicts that cannot be read by one plan (sibling derived types storing one element
  differently, or owning different navigations under one element name) stay on the DOM.
- **A filtered join inner is carried on the join's own `$lookup`** (`LookupExpression.InnerPredicate`), set by
  `TryCarryInnerFilterOnLookup` only for `IsFilterOnlyCollectionScan` on an otherwise-eligible, single-pair, un-stamped
  lookup. An inner's ordering without paging is ignored, as in the relational providers. It renders in `MongoPipelineFactory.RenderLookup` through the placeholder table so parameters and clocks are
  read per execution; never bake it into `PipelineStages`. The predicate is relative to the joined document: nothing is
  re-rooted (a translated predicate cannot be rebased).
  - **No non-native consumer may see such a lookup.** The driver-LINQ bridge drops a join's inner source and with it the
    filter; `MongoEFToLinqTranslatingExpressionVisitor`'s constructor refuses any pending lookup with `IsJoinWithNativeOnlyInnerFilter`
    (or `HasElementStagesWithoutLeaf`). Call those predicates; don't restate them.
  - **A TPH-derived entity set is narrowed in the preprocessor** (`DerivedEntityRootNarrower`:
    `Set<Dog>()` -> `Set<Animal>().OfType<Dog>()` before nav-expansion), so one discriminator predicate applies in every
    mode, on any join side or subquery. Not applied with a vector search.
    After nav-expansion, `DerivedNavigationSubqueryRootRestorer` puts `Set<Dog>()` back under a `Where` whose correlation is
    that of a collection navigation to `Dog` (#359): the binders know that form, and its `$lookup` narrows by discriminator
    itself. Restore no other shape, because a navigation-less join's lookup (`SelectMany`) has no narrowing.
  - **Paging written before a join stays ahead of its `$lookup` whenever the join can drop rows**
    (`JoinInfo.PagingBeforeItMustStayAhead`): collection/navigation-less joins, inner joins onto optional or
    principal-side references, any lookup with an `InnerPredicate`. Only a REQUIRED dependent-side reference defers it
    (dangling data is the accepted divergence). Paging written AFTER the join applies to joined rows.
    Deferring moves the first paging op and what follows it; the filters and sorts ahead of it stay before the `$lookup`
    (`DeferPipelineOpsPastConfirmedJoin`), so they can use an index and the server stops joining once the page is full.
  - **A collection Include's `$lookup`, or an optional reference's by `_id`, follows paging that waited for another join** (`MongoSelectLowerer.LookupsToRunAfterPaging`):
    `OrderBy(o => o.Customer.City).Take(2)` with `Include(o => o.OrderDetails)` joins the details of 2 rows, not of all. Only a root-level
    lookup that no held-back op and no other lookup may read moves. `MayRead` answers yes for a node it has no arm for, which keeps the old order;
    give a new node an arm only if you can name every path it reads.
- **Aggregates and quantifiers over a referenced (cross-document) collection** (`c.Orders.Any/All/Count(pred)`,
  `.Sum/Min/Max/Average(o => o.Prop)`, GroupJoin aggregates) are projection leaves over the not-unwound `$lookup` array
  `_lookup_<Nav>`. `MongoExpressionTranslator.ReferencedCollectionResolver` (set only on the projection binder's root
  translator) maps the strict FK correlation (`NativeCorrelationMatcher`, never a target-type guess) to that array.
  Value-position `Any(pred)` is `Count(pred) >= 1` and `All(pred)` is `Count(not pred) == 0` (`$elemMatch` is query
  dialect only). Empty group: `$sum` is 0; `$min/$max/$avg` are null, read strictly for a non-nullable result (throws
  like LINQ). The read side binds the whole call only once the native binder accepted the projection
  (`Route == Projection`). Owned collections keep their existing behavior (no `Sum/Min/Max/Average`, no value-position
  `Any/All`). Element leaves and the driver-LINQ bridge are below.
  - **`Min`/`Max` of a property that isn't a number** (a date, text, an enum) returns one of the stored values, so `MongoArrayReduceExpression.Element`
    names the property: a value beside it is serialized like the property (`TryTranslateArrayItemComparison`), and a Local-kind date is read back with its kind
    and refused in a date part. Only default storage, in an order that the server has, and not a `DateTimeOffset` (#324).
  - **A part of a computed date in a key** (`g.Key.Y.Year` of `x.Date.Date`) has no property to ask, so `ReadKey` marks the key (`IsComputedUtcDate`) if `IsUtcKeyPart` follows it to
    stored dates alone: not a Local one, a captured value or the clock, and not after a set operation, where only the first operand would be followed. `IsFromStoredDates` lists
    what is known, so a new kind of expression is refused until it is added there. A member of a whole key (`x.Key.Y`) resolves by the same rule.
  - **`Min`/`Max`/`Average` of an empty group is null also where the CLR type is not nullable** (`MayBeNull`), so `<` leaves the row out, where
    driver LINQ keeps it. For the same reason `Math.Max`, `Math.Min` and `Math.Sign` over one decline without a `??`.
  - `c.Orders.Select(o => o.Total).Sum()` is `c.Orders.Sum(o => o.Total)` (`TryMatchElementAggregateMethod`).
  - **A computed selector** (`Sum(o => o.Paid ? o.Total : 0)`) is `MongoMappedArrayReduceExpression`: the reduction of a per-element `$map`
    (`TranslateReferencedComputedAggregate`), where `MongoArrayReduceExpression` reduces the path through the array to one property.
    Whatever the element's translator accepts, values of the enclosing entity included, for a number, and for `Min`/`Max` also text, a date, a bool
    or an enum. The reduction skips a null element, as SQL does and as LINQ to objects doesn't, and a `Max` of nothing else is null, which is read strictly.
    A selector that could take a null for something else on the way (`Math.Max(o.Rating.Value, 1)`) declines (`ClassifyNonNullableValueRead`).
    Any property of the element counts as one that can be missing there, so `Math.Max(o.Quantity, 1)` declines too.
    A cast is only left out where it keeps the number (`UnwrapValuePreservingCasts`): `Sum(o => (int)o.Total)` is computed. Integer division follows the result type, so it truncates per element as C# does; the
    driver-LINQ bridge cannot answer that one (the driver turns `int / int` into a fractional `$divide` and fails on truncation), so it
    fails loudly there.
  - **A correlation with no collection navigation** (`o => c.Key != null && c.Key == o.Fk`) is a keyed array lookup
    (`IsCorrelatedArraySource`, `NativeCorrelationMatcher.TryMatchRawKeyCorrelation`; exactly one such `Where`, the rest
    are element filters). `$lookup` matches a null/missing local key to null/missing foreign values (C# `==` for an
    unguarded subquery); a guarded outer key means null matches NOTHING, which only the `let`/`pipeline` form
    (`ExcludesNullLocalKey`) expresses. Each distinct element-filter set (structural comparer) gets its own alias suffix
    `_fN`; a filter referencing the outer entity is a second correlation and declines.
  - **A correlation on several properties** (an anonymous-type `GroupJoin` key, or `r.A == s.A && r.B == s.B`) is a composite-key
    keyed array: `NativeCorrelationMatcher.TryMatchCorrelationKeys` returns `CorrelationKeyPart`s (the single-pair match is its one-part
    case). The predicate must be a pure conjunction of equalities, each compared property used once per side, plus at most one null guard
    per compared OUTER property (or per outer condition, below); a guard on a property not compared, a conjunct that is not an equality
    or an `||` declines. A guarded part excludes a null outer value (`LookupKeyPair.ExcludesNullLocal`), an unguarded part equates null
    with null, as in a `Join`.
    - **An equality that is not outer-vs-inner is a condition on one side** (`TryMatchCorrelation`; `TryMatchCorrelationKeys` is the
      strict form that admits none). On the ELEMENT alone against a constant or query parameter (`r.Zone == 1`, `1996 == r.OrderDate.Year`,
      `r.Zone + 1 == 2`, `== p`) it becomes an element filter (`CorrelationConditions.Element`, a lambda into `InnerPredicate`). On the OUTER
      row alone (`c.City == "London"`, an outer property against a non-null constant or parameter) it gates the group
      (`LookupExpression.OuterConditions`): `RenderLookup` adds a `let` of the outer field (`$ifNull`-normalized) and a `$match $expr`, so the
      group is empty for an outer row that fails it, a parameter read per execution. At least one outer/inner key pair must remain, and
      only equalities are admitted: `r.Price > 100` is still never dropped. EF's GroupJoin rewrite writes the parts as
      `object.Equals((object)x, (object)y)` and guards a constant (`!(1 == null)`, ignored); both are normalized by the matcher. The
      driver-LINQ bridge applies element conditions as `Enumerable.Where` over its plain array and leaves an outer gate UNRESOLVED (it
      fails at translation, never empty): a gated lookup is `IsNativeOnlyArray`/`IsBridgeIgnorable`, and an element leaf's gated lookup is
      rendered natively like any other (`RenderElementLeafLookup`). Each distinct gate gets its own `_fN` alias.
    EF10's GroupJoin rewrite guards every outer part, so the group is EMPTY for an outer row with a null part. EF8/EF9 keep the key whole
    (`Equals(new { s.A, s.B }, new { r.A, r.B })` behind a guard on a constructed object that is never false): member-wise, null equals
    null; `TryExpandAnonymousKeys` expands it to unguarded pairs. Each version's own rewrite is answered, so the two differ for a null
    part. A composite lookup renders `let` + `$match $expr` and can carry an element filter, ordering and paging in the same
    sub-pipeline (`LookupExpression.CompositeKeyLetAndMatch`).
  - **A keyed array lookup to a derived type is narrowed by discriminator** where it is built (`BuildCorrelatedArrayLookup`), as part of its
    element filter, so before any ordering or paging. A navigation-less join hop is not.
  - **Element leaves, `ToList`/`FirstOrDefault` of the group** (`c.Orders.Where(..).OrderBy(..).Skip(..).Take(..).ToList()`,
    `.FirstOrDefault(pred)`, off a GroupJoin group, `Select(o => o.Total).ToList()`) match `NativeReferencedElementMatcher` (structural,
    shared by both sides) and stage ONE keyed array lookup, whether or not a navigation exists
    (`TryTranslateReferencedElementLeaf`, correlation via `TryMatchCorrelationKeys`, never the navigation). The projected
    navigation-list arm ahead of it (`TryTranslateProjectedCollectionNavigationList`) claims only a `Select` the read side binds
    (`IsProjectedNavigationListSelector`: the element itself or its ThenIncludes), checking the alias before staging; so a correlation-only
    leaf beside other members (`new { a, M = a.Nav.Select(m => m.X).ToList() }`, `new { a, M = a.Nav.ToList() }`) is an element leaf (#122). Filters ride in
    `InnerPredicate`; ordering, `Skip` and the limit are the typed `ElementSort`/`ElementSkip`/`ElementLimit`, rendered by `RenderLookup`
    after the filter (not `PipelineStages`: `HasPipeline` would make the lookup non-native). A filter moved ahead of the ordering is
    equivalent, but `Skip`/`Take` must be the OUTERMOST operators: a `Where` after them filters the page, so it declines. `Take` on a
    `FirstOrDefault`, a non-positive CONSTANT `Take`, a second `OrderBy` and a sort key that is not a default-stored scalar in CLR order
    also decline. `Skip`/`Take` may be a constant or a query parameter (`LookupExpression.ElementSkip`/`ElementLimit` are
    `MongoExpression`s rendered through the placeholder table, so the value is read per execution); a parameter's value is checked at
    `Build` (zero is an empty array, a negative count throws), see Paging below. Each distinct (filters, sort, skip, limit) gets its own
    `_fN` alias; parameters are told apart by name (`LookupExpression.SameElementCount`), never by value.
    - **The terminal is explicit** (`ElementTerminal`): `ToList`, `First`/`FirstOrDefault`, `Single`/`SingleOrDefault`, `Last`/`LastOrDefault`,
      `ElementAt`/`ElementAtOrDefault`, optionally under a scalar `Select` (fused into the read when it can be, see #32 below; otherwise applied to the materialized entities, as for a list). The lookup keeps what
      the terminal needs and the shaper runs the real LINQ operator over it, so empty and ambiguous groups throw as LINQ does: one element for
      `First`/`Last`/`ElementAt`, **two for `Single`** (a second match must be visible to throw), the `Skip` count or the `ElementAt` index as the lookup
      skip, and `Last` as the first element of the REVERSED ordering (`ReferencedElementShape.ReversesSort`; it needs an ordering and declines with a
      `Skip` ahead of it). Limit and skip come from one place, `NativeProjectionBinder.TranslateElementLimit/Skip`, so the emit and read sides cannot
      disagree. `ElementAt` with a `Skip` in the chain declines.
    - **Bare bodies are admitted** (`Select(c => c.Orders.OrderBy(..).FirstOrDefault())`). The emit side stages the leaf under the provisional bare alias and
      `TryBindAsBareProjection` remaps it to the derived alias; the read side resolves a null member name through the bare-body alias override.
    - **A scalar selector reads the stored value, not the tracked entity (#32).** `Select(<element leaf's keyed array>, l => <scalar body>)` is fused by
      `StreamedCollectionSubstituter.TryStreamReferencedElementSelect` when the streaming shaper is chosen (`StreamedCollectionSubstituter.TryRewrite` and `MongoProjectionStreamingPlanner.TryPlan` accept the
      query), the element type is not owned and is `StreamingEligibility.IsEligible` (so no hierarchy), the alias is not also read whole, and
      `MongoElementSelectorRewriter` accepts the lambda (member reads of the element's scalar properties, operators, conditionals, anonymous types,
      `string`/`Math`/`Nullable<T>` methods, a captured value read from the query context (see below); `int.ToString()`, `DateTime` methods, `EF.Property` and collection `Contains` are not accepted), tracked or not: the cursor evaluates
      it per element (`BuildReferencedCollectionSelectReader`) and yields the `List<TResult>`, so no element entity is constructed, resolved against the
      change tracker or tracked, and an unsaved change to an already tracked row is never read. The terminal then runs over that list. Only the streaming
      materializer does this (the DOM one is going away). Because no entity is built, the selector reads the stored value of each property, so a property
      getter or constructor normalization of the element type is not run (`Title { get => _title.ToUpperInvariant() }` reads the stored case), and a stored
      element missing a required scalar the lambda does NOT read no longer throws (one it reads still does); the owned-element fusion does the same. The
      selector now runs eagerly per element inside the batch, bounded by the lookup limit for a terminal. The lookup's array still holds whole documents
      (no `TryNarrowArrayProjection` for it).
      A selector the rewriter declines is applied to the materialized elements, and what it sees depends on how it uses them
      (`NativeReferencedElementMatcher.ClassifySelector`, `ElementSelectorKind`):
      - `ScalarMembersOnly` (every use of the element is the read of a mapped scalar property, e.g. `Rank.ToString()`, which the rewriter does not accept): the
        elements are built outside the change tracker (`ArrayAliasProjectionExpression.UntrackedElements`, `MongoQueryContext.BeginUntracked`: EF's identity lookup finds
        nothing and `StartTrackingOrDefer` starts nothing), so the selector reads the stored values and tracks nothing, as a relational provider reads the columns it
        fetched. Both shapers do this (the streamed one in `MongoEntityListSerializer`, the DOM one by wrapping the list in `MongoQueryContext.RunUntracked`), so the
        result does not depend on which one the query takes. The DOM shaper is taken for a hierarchy element type, for a projection with a member the streaming
        planner cannot stream, past 32 slots, and on the fallback routes; the fusion above is streaming only, so there the whole element is built (untracked) and the
        selector runs over it.
      - `Other` (the element itself, a user method, a nested member, an owned member; a navigation to another collection is refused, see below): applied to the materialized, and under `TrackAll`
        tracked, entity, so it sees the tracked instance and its unsaved change. That is EF Core's identity resolution (a tracking query never overwrites a
        tracked instance with what it read), and it is not refused: EF refuses a query because of its tracking behavior only when it cannot build a coherent
        result under it (an owned entity without its owner under `TrackAll`, an include cycle without a query state manager), and an element used as an entity
        under `TrackAll` is coherent. The scalars such a selector reads from the element (`new { m, m.Method }`, `m.Method + m.Describe()`) are read from that same
        instance, where a relational, Cosmos or InMemory provider reads each one as a stored value and only the entity as the tracked instance (per leaf, not
        per selector): a known divergence, not a rule, so no test pins the value of such a scalar.
    - **`ElementAtOrDefault` of a negative index selects nothing**, here and at the end of a query (`MongoSkipOp.NegativeIsEmpty`), where `ElementAt` and `Skip` throw: the `$skip` stage carries a marker
      (`LookupExpression.ElementSkipNegativeIsEmpty`) that `MongoPipelineFactory.NormalizePagingStages` turns into an always-false `$match` and strips; it is part of
      lookup identity, so the two never share an alias.
    - **`let c = <single-result subquery>` plus `c.Member` reads** is rewritten before nav-expansion (`LetSingleResultMemberRewriter`, EF11) to one
      member-selecting single-result subquery per read, all sharing one keyed lookup. Only a `let` whose every use is a member read; an `OrDefault`
      terminal needs a nullable member (a missing element's value-type member would read `default`, where EF reads null).
    - **A declined element leaf names why (R7).** Element leaves have no driver-LINQ fallback, so once `TryMatch` recognized a leaf every
      decline in `TryTranslateReferencedElementLeaf` (and in `TryStageKeyedArrayLookup`, through `onDecline`) records a reason from
      `ElementLeafDeclineReasons` on `MongoQueryExpression.ElementLeafDeclines`. The binding visitor fails inside that leaf as before, but
      with `CoreStrings.TranslationFailedWithDetails(<leaf>, <reason>)` instead of the bare `DbSet<T>()`, in every mode. The channel is
      diagnostic only: it stages nothing and never changes which queries translate. It is the one sanctioned exception to "a recognizer
      must not mutate then decline": it writes only `ElementLeafDeclines`, never staging state, so don't copy the pattern for staging. A
      reason names only a cause the binder established (`SelectorNotSelfContained` is the neutral fallback). The two sides see different trees (the read side has
      the source's shaper where the emit side has the selector's parameter), so leaves are matched on a normalized key
      (`ElementLeafDeclineKey`); a join-scope leaf is not matched and keeps the bare message. Reasons are shared constants: tests assert them.
      What is refused today, and why: an eagerly loaded cross-collection navigation of the element, the outer entity in the selector, `EF.Property`
      in it (`SelectorUsesEFProperty`), a subquery in it (neutral `SelectorNotSelfContained`), a navigation of the element read in it (below), a
      correlation that is not a key equality, a sort key that is not a default-stored scalar, an element filter reading the outer entity or not
      translating, an `OrDefault` member under an operator (below), and an element leaf as an argument of a construction that names no
      members (`ConstructorArgument`, next bullet). A captured value is NOT refused (next bullet but one).
    - **An element leaf as an argument of a member-less construction is refused** (`new Holder(a.Name, a.Nav.Select(m => new Info(..)).ToList())`,
      a positional container element; `ConstructorArgument`). The positional shaper (`BuildPositionalCtorProjectionShaper`) and the mixed reader bind
      such an argument by position and read the array through the result type's serializer, which never runs the element selector: silently the
      stored values for a DTO that ignores extra elements, a `FormatException` otherwise. Both positional arms check every argument with
      `IsElementLeafWithSelector` (a `NativeReferencedElementMatcher.TryMatch` leaf with a non-null selector) before staging and record the
      reason. A leaf with no selector (`new Pair(a.Name, a.Methods.ToList())`) reads whole entities through their own serializer, so it is not
      refused and stays native, as on `future`; the same leaf with a selector as a
      member of an anonymous or named type, or as the only argument of a constructor (the bare-body path binds the leaf itself), runs the selector.
      A member-less construction nested inside an anonymous type is not translated either, with the bare message. Reading such an argument for
      real needs per-argument binding on the positional shaper (follow-up).
    - **A captured value in an element selector is read per execution** (`m => m.Name + suffix`, #119). `IsSelfContainedLambda` admits a query
      parameter, and the binding visitor puts every element selector into the shaper through `ReadQueryParametersPerExecution`
      (`NativeQueryParameter.ReplaceQueryParameters`: each parameter becomes `QueryContext.Parameters[name]`), at each of its three binding sites
      (the owned stored-value Select, the owned `Other` arm, `TryBindReferencedElementLeaf`), so the DOM, mixed and streaming shapers all read
      this execution's value and the cached plan never holds one. `MongoElementSelectorRewriter` accepts exactly that read
      (`NativeQueryParameter.IsQueryParameterRead` against the cursor's own query-context parameter), so a captured value does not stop the fusion.
    - **The element's owned navigations are read through the element (#119).** Their data is in the element's own document and the element shaper
      includes them (`CreateElementShaperWithOwnedIncludes`), so `NativeReferencedElementMatcher.TryMatch` normalizes nav-expansion's spelling of
      them in the selector (`NormalizeOwnedNavigationReads`): `EF.Property<Detail>(m, "Detail")` (and a nested owned navigation off it) becomes the
      member read `m.Detail`, and the owned-navigation `Include(Include(m, Detail), Pieces)` nav-expansion adds as the selector of a whole element
      becomes the element itself, i.e. no selector. Both sides call `TryMatch`, so they see the same selector. Classification is unchanged (#120,
      R2): a selector reading an owned member (`m.Detail.Label`, `m.Pieces.Count`) is `Other`, so under `TrackAll` it runs over the tracked
      element with its tracked owned graph (an unsaved change is seen) and, untracked, over the stored element. The element and its owned
      entities are tracked together or not at all, never an owned entity without its owner. An `EF.Property` the user wrote (or a shadow
      property) is not rewritten and is still refused. Nav-expansion's `Queryable.X(AsQueryable(<owned read>), ..)` chains over such a read
      (`m.Pieces.Count`, `m.Pieces.Where(..).Count()`) become the matching `Enumerable` operators, lambdas unquoted (the shaper runs the selector
      per element and row, and a `Queryable` operator over an `EnumerableQuery` compiles a tree per call); an operator with no `Enumerable`
      overload, or a chain whose result must stay an `IQueryable`, is left as it is. A missing optional owned reference read in the selector
      (`i.Detail.Label` for an element with no `Detail`) throws `NullReferenceException` in the shaper, as C# would.
    - **A navigation of the element to another collection read in the selector is refused, naming it** (`m.Animal.Name`, also as
      `First().Animal.Name`, #119). Nav-expansion turns it into a `Join` (EF10+: `LeftJoin` for an optional one) onto `DbSet<Animal>` with a
      `TransparentIdentifier` result directly below the selector (only the required `Join` is tested); `TryMatch` recognizes that join (only there, only one, only when the outer
      key names the reference navigation's element-side key) and sets `ReferencedElementShape.JoinedNavigation`, so the binder declines with
      `ElementLeafDeclineReasons.SelectorReadsNavigation(<Type>, <Nav>)` instead of the bare `DbSet<Method>()` message. Recognition only: the
      lookup of a projected collection cannot carry the join (it would need a `$lookup` inside the element array's sub-pipeline, as
      `ElementNestedLookups` does for `MinBy` keys), so it is never translated. EF8/EF9's optional-navigation form (`GroupJoin` +
      `SelectMany(DefaultIfEmpty)`) is not recognized and keeps the bare message.
    - **An element leaf as an operand** (`R = a.Nav.OrderBy(..).First().Rank + 1`, `a.Name == "Rex" ? a.Nav.OrderBy(..).First().Name : "n/a"`, bare or
      wrapped) is a member the shaper evaluates over its operands (`NativeProjectionBinder.TryStageClientOperandMember`, the last resort after the
      client-conditional arm). Both sides walk the member with one classifier, `ClassifyClientOperandNode`: an operator or conditional holding an element
      leaf is rebuilt in the shaper; each element leaf, and each other row-reading operand (the test `a.Name == "Rex"`), is staged as a leaf of its own
      under a `_cr<N>` alias (`NextClientReadAlias`, shared with the client-conditional branch reads); a row-independent operand is evaluated in place.
      The read side (`BindClientOperands`, admitted by `MongoSelectDefinition.IsClientOperandMember`) binds each operand under a synthetic member named
      by its alias (`ClientOperandMemberInfo`, found from the staged read by `TryGetClientConditionalReadAlias`), so the element leaf binds as a member
      leaf. So a projection member can be a synthetic `MemberInfo` (`ClientOperandMemberInfo`, null `DeclaringType`): never reflect over projection
      members (`DeclaringType`, `GetValue`, attributes). The terminal (`First`, ...) stays inside the rebuilt operator, so a conditional runs only the leaf of the branch it takes, and an empty
      group throws as LINQ does. Only `First`, `Single`, `Last`, `ElementAt` and `ToList` are admitted: an `OrDefault` terminal declines
      (`OrDefaultMemberUnderOperator`), because EF lowers `FirstOrDefault().Rank` to `(int)Select(m => (int?)m.Rank).FirstOrDefault()` and
      null-propagates a missing element where the operator evaluated in C# would throw or read null. Such a member counts as a client conditional
      (`HasClientConditionalProjectionLeaf`). A method over an element leaf (`First().Method.ToUpper()`) is not an operator and still declines.
    - The read side finds the lookup by the member's alias in `LookupExpression.ElementLeafAliases` (written at the binder's commit),
      never by re-deriving it (`TryBindReferencedElementLeaf`, native route only). The shaper is a `CollectionShaperExpression` with NO
      navigation over an `ArrayAliasProjectionExpression`: the list is assigned plainly and never fixed up into the principal's own
      collection (it would hold only the filtered subset). A scalar `Select` the streaming reader cannot fuse (#32 above) is re-applied to the materialized entities. The leaf is
      not an `isArrayLeaf` (siblings such as `Count` stay readable) but sets `HasArrayProjectionLeaf`.
    - Two element leaves of one element type in a projection need distinct `Identity` (the projection member) on their
      `ArrayAliasProjectionExpression` and element `RootReferenceExpression`: otherwise they are structurally equal and the shaper
      pipeline merges them into one variable declared only in the first array's lambda.
  - **`Where` and `OrderBy`/`ThenBy` keys** use the same resolver via `NativeReferencedCollectionBinder`. Accept on "the
    resolver resolved a source", never on "it staged a new lookup" (an earlier op may have registered it). Stage nothing
    until the whole predicate/key translated, then relocate a trailing sort
    (`DeferTrailingSortPastConfirmedJoin`: one ordering must stay one `$sort`) and flip to `PostJoinOps`. Ops recorded
    earlier stay ahead (`Take(n).Where(Any(..))` pages first). A join scope or terminal operator declines.
  - **`MinBy`/`MaxBy(key).Member` as a `Where`/`OrderBy`/aggregate-operand value** (nav-expansion's `Where(corr).OrderBy(key).Select(member).FirstOrDefault()`)
    is `MongoMappedArrayReduceExpression` with `MinByOperator`/`MaxByOperator` (`TranslateReferencedOrderedFirst`): a `$map` of `{k: key, m: member}` pairs,
    a `$reduce` that keeps the FIRST pair with the smallest (largest) key (strict `$lt`/`$gt`, so a tie keeps the earlier element as LINQ does, which a
    `$sort` + `$limit` would not guarantee), and `$ifNull: ["$$best.m", null]` (`$$best.m` of an empty group is MISSING, and `$eq: [missing, null]` is false).
    An empty group answers null, or `default(T)` for `Select(o => o.Quantity).FirstOrDefault()` with a non-nullable type (EF makes the selector of `MinBy(..).Quantity` nullable). Only the referenced-collection binder wires
    `ReferencedCollectionWithNestedResolver` (the projection binder does not, so projections are unchanged: the arm declines there).
    - **The key may read the collections its element is correlated with** (`5 + o.OrderDetails.Max(d => d.ProductID)`, or another `MinBy`). Each becomes a
      keyed lookup in `LookupExpression.ElementNestedLookups`, rendered as a `$lookup` stage inside the element array's sub-pipeline (after the element
      filter, before the element ordering), so every element carries the arrays the key reads; the element-relative key then reads them as `$$e.<alias>`.
      The array gets its own `_fN` alias (never the shared navigation lookup, which holds no nested arrays); `SameNestedLookups` is part of what makes two
      arrays the same. Only a plain correlation resolves in the element scope (no extra filter, no condition on a side), the key
      and member lambdas may not read the enclosing entity (single-scope translation resolves a member by name), and the key must be CLR-ordered
      (`SortKeyPreservesClrOrdering`). A lookup with nested lookups has `HasElementStages`, so the driver-LINQ bridge refuses it, as for other element stages.
  - **The driver-LINQ bridge answers the aggregate, quantifier and count leaves itself**
    (`MongoEFToLinqTranslatingExpressionVisitor.ReferencedCollection.cs`): the terminal operator and the `Where`/`Select`/`OrderBy`
    chain under it become the `Enumerable` operators over `Mql.Field(outerDoc, <array alias>, serializer)`. It reads only PLAIN arrays
    (`IsBridgeReadableArray`) and stages its own for the query root's correlations (`StageBridgeOwnedLookups`), applying the filter as
    `Enumerable.Where`, because the binder folds the filter into the lookup it stages; that filtered array is `IsBridgeIgnorable`.
    - The correlation `Where` may sit anywhere in the chain (`TryFindCorrelationBase`); any other `Where` is an element filter and two
      outer-reading predicates are ambiguous. A query parameter is not the outer entity.
    - Never resolve a subquery correlated with a non-root document (an aggregate inside another aggregate's lambda reads the wrong
      rows) nor a set operation's other operands (`$unionWith` cannot see an array staged after the root). A set operation with any
      referenced terminal fails at translation (`MultiBranchNavigationCountFinder`), not at the server.
    - A relational comparison of a nullable rewritten aggregate is null-guarded (`VisitBinary`): the aggregation dialect orders null
      below every number, so `Max(..) < 650` would match the empty group.
    - **Element leaves are answered by the native lookup, not by driver LINQ.** The emit side stages their keyed lookups in every mode and
      the shaper reads them from the member's alias in a whole document, so the bridge renders each one as the native pipeline would
      (`RenderElementLeafLookup`: a one-stage `MongoPipelineFactory`, built with this execution's parameters, so a filter parameter is
      read per execution) and copies its array to every alias in `ElementLeafAliases` with `$set`. The bridge's constructor refuses a
      lookup that has element stages but no leaf, a join-inner predicate, and an alias that is a stored field of the root or dotted
      (the `$set` would overwrite what another leaf reads). A computed sibling leaf (`N = c.Orders.Count`) beside an element leaf cannot
      be read from whole documents and fails at compile time under `DriverLinq`; the native modes answer it.
- **Navigation-less joins** are native iff `RebindInnerShaperToOuterQuery`'s raw-key branch resolved both keys
  (`JoinInfo.Lookup != null`); a non-simple key declines. Composite-PK components live at `_id.<Name>`
  (`LookupExpression.GetFieldPath`). "Simple" includes an anonymous key of scalar properties (same anonymous type both
  sides, `StoredAlike` per pair), rendered as `let` + `$and`.
- **A join key is resolved by its whole path, on both sides** (`TryResolveJoinKeyField`: off the key parameter or an `Outer`/`Inner` chain, directly or
  through owned and complex objects), never by its last name: `x => x.Ship.City` shares the root `City`'s simple name, and `a => a.Ref.Id` the
  PK's. A navigation's `$lookup` implements only an inner key that is a direct read (`IsDirectKeyRead`). A key inside an object must be stored alike
  on both sides, or the join declines. Selector-addressed fields elsewhere (bridge left-join keys, filtered-Include sort keys) resolve the whole chain
  (`StructuralPath.TryResolveSelectorLeaf`). On the bridge, join-result complex hops read through the complex
  serializer, and the mixed reader's `_outer` redirect applies to every hop's source (`ResolveWholeDocumentSource`).
- **Paging vs. joins.** EF hoists `Skip`/`Take`/`Where`/`OrderBy` ahead of a join's result selector; recorded ops are
  deferred until after the join unless the join is a left-outer reference navigation. A reducer over a join that can change the row count, one of the
  query's own or that of a required reference Include, has its `$limit` after the joins (`NativeCardinalityBinder`, `AppendLimitAfterJoins`), so
  `First` looks past the rows the join drops; a `Take` before it does not. With paging both before and after a join, only what was recorded after it
  moves (`_pagingBeforeJoinsEnd`). Paging ahead
  of the first operator that reads a joined document stays ahead of the `$lookup`s if it pages outer rows or no join changes the row count. Paging *between* joins:
  a later join that can drop or repeat rows is recorded among `PostJoinOps` (`MongoJoinOp`, `AppendJoin`), as is every join after it, and the
  lowerer emits its `$lookup` there; `MovePagingPastRecordedJoins` first moves paging that was recorded ahead of the earlier joins. Not after a
  Distinct, and an Include over such a chain declines. Deferring
  paging past a non-1:1 join in a GroupBy silently changes group counts, so that declines.
- **GroupBy over a join scope** or over the rows of a `SelectMany` needs a `TransparentIdentifier` key parameter. A body that reads one joined document is
  translated over it (`TryTranslateSingleScope`), one that reads several, or an object that a joined entity owns, with `TryRewriteJoined`.
  A non-nullable value in an owned object that a joined entity doesn't have is null (`ReadsThroughOptionalObject`): a key or a `Min`/`Max`/`Average` throws for it, and
  what could absorb it (`Math.Max`) or leave it out (a list) declines. A join is confirmed only at the binder's
  commit point. Key parts/accumulators/conditions that may read an unmatched left-outer side decline unless every
  operator propagates missing as null (`MongoGroupElementTranslator.PropagatesMissingAsNull`).
- **A lambda over a group** (`g => ..` in a `Select`, or in an operator directly on the `GroupBy`) is rewritten first: each key and aggregate becomes a
  `MongoGroupValueExpression` naming what the `$group` outputs, with an accumulator for each aggregate (`GroupValueRewriter`); the ordinary translator
  does the rest. In a lambda over the group's elements `g.Key` is the key selector applied to the element. A list or an element of the group that no
  accumulator can give (`g.Select(..).ToList()`, `g.OrderBy(..).Take(2)`, `g.OrderBy(..).Select(..).First()`) reads the pushed elements as an array.
  Of a joined row the documents that the lambdas read are pushed, and each lambda reads them by their scopes (`MongoArrayElementInfo.RowScopes`). A
  document that a left join can leave out declines, and so does a whole row.
- **A key, an aggregate or a condition can read a related collection** (`GroupBy(c => c.Orders.Count())`, `g.Sum(c => c.Orders.Sum(..))`). The ordinary translator
  has the first try; then `NativeReferencedCollectionBinder.TryTranslateGrouped` resolves the collection to its `$lookup`, which runs ahead of the `$group`. The lookups wait in
  `MongoSelectDefinition.PendingGroupLookups` until the grouping is bound (`ConfirmGroupByJoinScope`), and those of a value that declines are taken back.
  - Only where the elements are documents of the root: not over a join, a `SelectMany` or an earlier stage. A list that reads the pushed elements (`g.OrderBy(..).Select(c => c.Orders.Count())`) declines.
  - The largest value of no related documents is null. As a key it is read strictly; an aggregate over the elements skips it, and throws if the group has nothing else.
- **`Any(pred)` over a related collection inside a computed value is a count** (`MongoExpressionTranslator.ComputesValue`), also below `!` and `&&`: `$elemMatch` exists only in a filter.
- **A list of the group's whole elements** (`g.ToList()`, `g.OrderBy(..).Skip(1).Take(2)`) is shaped as entities (`TryBindGroupEntityList`), tracked
  as the query tracks. Only as a member of the result (a nested construction is read by its class map), and only over rows that are the collection's
  own documents (no join, set operation, unwind or earlier stage): that is what lets a `Distinct` over them be left out. An `Include` of another
  collection on the elements declines; owned types are included by the element shaper.
- **Operators directly on a group** (`Where`/`OrderBy`/`Skip`/`Take` over `IGrouping`) wait in `PendingGroupOps` until the `Select` or terminal
  finalizes the grouping (`TryResolveGroupOps`). If one can't be resolved, the query is marked non-native but the `Select` is still bound: the
  fallback reads its rows with that shaper, and without one the placeholder `GroupByShaperExpression` crashes the compiler. Not for a client
  conditional, whose reads the fallback's rows don't have.
- **Operators after a grouped `Select` resolve by its output alias** (`MongoProjectedAliasScope`), never key-part name or entity property, and are
  recorded in `PostGroupOps` after the flatten `$project`, also over a join.
- **A grouping, or the rows of a projected set op, can be grouped once more** (`PriorStage`); a third level declines.
  A `Distinct` of groups is such a second grouping, unless the rows have the whole key in them: they are distinct already, so it adds nothing
  (`TryBindDistinctOfGroups`) and the rows can also be an operand of a set op, which a second grouping can't. It is declined if the reader casts a value
  in a way that can make two of them one (`(float)g.Key`, `MongoProjection.CastByReader`).
- **A column of a `Distinct` keeps what its alias doesn't say** (`MongoGroupingKeyPart`): that its null is one C# throws for (`ReadsNullStrictly`: a joined document that
  isn't there, `o.Score.Value`), so that a `GroupBy` of the rows doesn't make a group of 0 from it, the property it is stored as (`StoredProperty`), and that the reader casts it (`CastByReader`).
  An operator that would hide such a null (a comparison, `$max` over whole rows, `Math.Max`) is declined; one that passes it on is read strictly.
- **A null has to stay distinguishable.** A value read as non-nullable that the server can make null is flagged `ThrowsOnNull` and read strictly, as
  LINQ throws; where a filter or sort would answer instead of throwing, or where only an outer value is read strictly, it declines. A pushed list
  keeps a missing value as null.
- **A `bool` computed by a grouping or projection** used as a condition is compared with `true`, so a null is not true.
- **Set ops form a tree; each `Union`'s dedup belongs to its own link**, never hoisted or flattened
  (`A.Concat(B.Union(C))` differs from a left chain). Over projected operands, ops recorded between links go to `TrailingOps`, then move to the new
  link's `PrecedingOps` (`AppendSetOperation`). All four operators nest and chain (`IsEntityOperand`, `IsProjectedSetOpChainSelect`).
- **A set operation of whole entities is a query of its own** (`CombineEntities`): `MongoSelectDefinition.FirstOperand` and one link hold the operands, each
  a whole query with its own joins, and the combined entities are the rows that the new query starts from. So a join, an `Include` or a collection read
  after it is one of the new query, and goes after the combine (`AppendSetOperationStages`).
  - Operators ahead of those joins are in `TrailingOps` where a query over a collection has them in `PipelineOps`: ask `OpsBeforeJoins`, and
    `HasTerminalOperatorOverEntities` where only a set operation of entities is allowed. A `SelectMany` after one is still refused.
  - An operand is lowered whole (`AppendEntityOperandStages`), and then what it joined is `$unset`: the combine compares whole documents.
  - Not an operand: a joined entity (`Select(o => o.Customer)`), which is not the row's document.
  - A projection, projected `Distinct` or grouping of the combined entities can be a projected operand (`a.Concat(b).Select(..).Union(..)`):
    `MakeCombinedEntitiesTheSource` moves the set operation of entities to a query of its own, in `FirstOperand`, and what is left is lowered like any other
    projected operand, on either side. It runs only after every check has passed.
  - The driver-LINQ bridge sees only the lookups of the outermost query, so operands with joins have no fallback (`HasUnreadableSetOperands`; `HasNoFallback`
    in the `catch` filters).
  - Under explicit `DriverLinq` there is no new query (`CombinesEntities` is false): the set operation is only noted on source1, and the joins after it stay
    unconfirmed, because the driver makes the pipeline from the query as written.
- **A `Distinct` over the root of a join or a chain compares the root alone**: it `$unset`s the documents of every join before it (`MongoDistinctOp.ExcludeFields`),
  and runs after all of them, also when no operator read them. A join that can drop rows is refused after it.
- **A terminal `Contains` over one value is a filter on the rows as they are at that point** (`TryBindContains`): behind every `$lookup`, also one that only
  the value itself needs (`Select(c => c.Orders.Count).Contains(1)`, where `Joins` is empty), and behind deferred paging. Ahead of the `$lookup` it doesn't
  fail, it gives a wrong answer.
  - Over a value computed from a list navigation, or a `DateTimeOffset` that `??` or `?:` chooses, it is a `Where` and `Any` instead
    (`ContainsOverComputedValueRewriter`, before navigation expansion, which puts a `Select` into a condition but not into a `Contains`). The rewriter also
    reads members of tuples, records and other objects from the arguments of their constructors.
  - The condition must not fail or answer where the `Contains` wouldn't: the server can evaluate it for a row that an earlier filter leaves out, so a
    division needs a divisor that can't be zero (`DivisionGuard`). It goes ahead of a filter by a reference, because a list can't be looked up after that.
    Then no filter that moves with it may fail either. A quotient that is a `decimal` or `float` is left out: the server computes other digits.
    Compare expressions with `AreSame`, because EF's comparer takes two parameters with one name for the same one.
  - Where the driver could translate the query before (a constructor's member, a division), the default mode compiles the rewritten query as `NativeOnly` first,
    and the original one if that is refused (`MongoQueryCompilationContext.TryNativeFirst`), also without `ConstructedRowMembers`. Remove that with the fallback.
  - `Min`, `Max`, `First` and `Single` of a list's `DateTimeOffset` are left out (`IsStoredDate`): a condition on them isn't translated either, and the driver LINQ
    fallback would answer it wrongly. Once one is translated, it can be allowed there.
- **`OfType` is a filter on the rows as they are at that point**: after paging that was deferred past a join it goes behind that paging
  (`AddPredicateAfterDeferredPaging`), and a join after it is placed after both (`MoveDeferredPagingAheadOfNextJoin`). On a joined entity it is refused, under
  `Native` too: what follows would read the row's own document, natively and through the driver.
  - After a join that returns its outer row (`Join(.., (a, c) => a)`), also with a filter or a sort in between, `OfTypeBeforeJoinRewriter` moves it ahead of the join
    before navigation expansion, so what follows is translated as for `Set<Dog>().Join(..)`. Not past paging, which it would change, and not from
    `Select(x => x.a)` over the pair of a join (`join .. where .. select a`): that is still closed by the `Select`. It also stays where it is if the source of
    the join has a join of its own, a written one or one for a reference that an operator or a query filter reads (`JoinFinder`), because hardly anything is
    translated after an `OfType` between two joins; and if a filter in between casts the row to a type outside `T`'s line.
- **A join from an entity that was selected out of an earlier join** (`Join(..).Take(3).OfType<Dog>().Select(d => d.Kennel.Name)`, `HasJoinAfterSelectedEntity`): the
  row shows only the later joins, and the scope has a level for every one. A `Select` is rewritten to a row of all joins (`OverRowOfAllJoins`); other
  operators decline. The driver-LINQ bridge loses every row if an `OfType` is between two joins that it can't strip (`GuardAgainstOfTypeBetweenJoins`).
- **A joined entity that no arm of `Select` could bind declines the query** (`HasUnboundJoinInnerEntityLeaf`). Left alone, a later `Select` confirms the joins and
  reads the root in its place.
- **A projected set-op operand runs whole in its own pipeline, on either side**: its joins and what reads them (`MongoSetOperation.OperandQuery`,
  `AppendLookupAndPostJoinStages`), its `SelectMany` (`AppendUnwindStages`), its `$group` with the filter, sort and paging on the groups, its `$project`, and the operators on that. A new
  kind of stage has to be emitted there, or `IsProjectedOperandSelect` has to decline it: one that is left out is silently wrong.
- **Projected set-op operands are read through source1's shaper.** Bare scalars with different aliases re-alias source2
  (`CanAlignBareScalarAliases`); one with operators or a set operation of its own keeps its alias for them (`EmittedAlias`) and is renamed at the
  end (`RenamedFrom`). A required property of source1 reads a null where some operand can give one (`AnOperandCanGiveNull`). That shaper holds a constant or captured value of source1 as it is, so it is made to read it from the document
  (`TryFindBakedInLeaves`, `ReadLeavesFromDocument`); a type that doesn't read back as the same C# value declines (`IsReadBackUnchanged`). A joined
  `Select` leaves such values to the shaper altogether, and a set operation projects them after all (`ProjectJoinedConstants`).
  Operands must store each alias the same way
  (`OperandSerializationsMatch`), also in the members of a constructed object. The server also compares the order of the fields, so the lowerer writes each
  operand in the first one's order (`InOrderOf`); an object in a key can't be reordered and declines (`NewObjectsHaveOneMemberOrder`). An
  operand's new object is a `$mergeObjects`, because the server otherwise takes it apart into the paths of its members, and one of its two engines puts those
  before the other fields: rows that are equal then didn't match (`RenderProject`). A missing member is read as null like the others, except where C# reads a non-nullable type:
  that has to throw. A null of source2 behind one declines. A `Distinct` keeps a missing required member apart from a null one, but not under a joined
  or owned document, which is missing in ordinary data (`WithNullUnderMissingParent`).
  - A whole number or an enum that the operands store as different types of number is converted to its own type in each operand that doesn't store it so
    (`ReadNumbersAlike`, #280), also in a new object and in all operands of an earlier link; later operators then see a computed number. Not if all store it alike, so that a
    filter after them can compare the stored value, unless one is a group's aggregate, which has no property to compare it by. A small or an unsigned integer is converted as
    `ComputationTypeOf` says, and an enum as `NumberTypeOfEnum`. A `ulong` (#482) and an enum over a `uint` or `ulong`, whose larger values are stored as negative numbers, decline. It replaces the projections before the checks, and puts them back if one declines. Text, a converter of the
    model's own, and a `double` or `decimal` stored as the other still decline (#476).
    The shaper reads such a number by its own type (`AnOperandConvertsNumber`), never through source1's property, which says nothing about the other rows: they can hold
    a number too large for its converter, or a null. A null behind a non-nullable type throws, also in a new object or a group key. Only a row that is read can throw: a missing number that `Intersect`, a filter
    or an aggregate leaves out does not, as with numbers that are stored alike. A cast that the query itself has doesn't change how the rows are read.
  An operand with lookups that projects a whole entity declines (`HoldsAnEntity`): the root holds the joined documents, and a joined entity is under its
  join's alias, so both would be compared wrongly, also where only a `Count` follows. A read flag of one operand's projection counts for the rows of all
  (`FindThrowOnNullProjection`, `ThrowsWhenUnmatched`).
- **Operators after a projected set op read its aliases, in `TrailingOps`** (`IsProjectedSetOpOutput`, `MongoProjectedAliasScope.For`): `Where`,
  sorting, paging, `First`/`Single`/`Last`, scalar aggregates, `Contains`, `Distinct` and further set ops. An alias's rows come from every
  operand, so check all of them (`Operands`): each must be a property stored alike, which then serializes the other side of a comparison, or a
  default-serialized value of a type `BsonValue.Create` maps. `(int)x.Level` and `(long)x.Short` project the bare field, whose type is not the one that the operator sees
  (`HoldsWholeNumber`). A value that some operand can store as null behind a non-nullable type declines,
  because a filter would silently drop or keep the row that reading must throw for (`HasValueInEveryRow`). A value of a reference has one on the
  branch where a test of that reference proves it is there (`x.Ref == null ? 0 : x.Ref.Num`), not where its key is tested. A member of an object that an
  operand constructs, or of its whole key (`x.N.Value`), is looked up by its path (`ProjectionOf`). The client evaluates a final
  `Select` over the combined rows (`TryEvaluateSelectOverProjectedRows`, #558), and an operator that reads what it computes is refused.
  - A computed date (`x.Date.Date`, `x.Date.AddDays(1)`) has no property that says how to send a value to compare it with, so it is compared and sorted only if every operand's is
    known to be made from stored UTC dates (`HoldsStoredUtcDates`): not a Local one, a clock time, a captured value or the clock. `IsFromStoredDates` lists what is known. An operand
    that groups the rows of a set operation of its own is refused. Its text is refused too, also after a `GroupBy` of the rows (`ReadsSetOperation`), because the server has a date format of its own (#608).
- **After a `Select` on a set op of whole entities** (`a.Concat(b).Select(x => x.Rank)`, `IsProjectionOfSetOpOutput`) the rows are documents until the final
  `$project`, as without a set op: the `$limit` of `First`/`Single` and the `$match` of `Contains` go to `TrailingOps`, and `Sum`/`Max` reduce the projected value.
- **A whole owned object or complex value as a key, or in one** (`GroupBy(o => o.Address)`) is grouped by its contents (`TryTranslateObject`): one key part, rendered by
  `TryRenderOwnedContents` as for a `Distinct`, null if there is no object. `g.Key.City` is the element of that member in it (`TryGetKeyObject`), and `g.Key == null` whether there is one.
  A value that can't be null, of an object that may be missing, throws, and nothing can be computed from it, unless a null check guards it (`PresentObjects`). Refused:
  the whole object in the result, and an owned type with a key of its own, also inside the object. Once bound it never falls back (`HasDistinctOfOwnedValues`): the driver
  would compare what is stored.
- **A `GroupBy` after a set op** groups the combined rows (`GroupsSetOperation`). `MoveRowsToPriorStage` moves source1's projection, and its own
  `$group` if it has one, to `PriorStage`, which the lowerer emits ahead of the combine. The key and aggregates read the rows of every operand
  (`PriorRows`), not source1's alone. Numbers of different widths can be grouped and aggregated (`IsGrouped`). `g.First()` is an entity only where the rows
  are documents (`RootClrType`), not where a projection constructs the entity's class. After whole-entity operands the rows are documents, and `OfType` filters them in `TrailingOps`.
- **A composite `$group` `_id` omits a missing sub-key**; `RenderCompositeKeyPart` `$ifNull`-normalizes every possibly-null
  part once. Key-only accumulator conditions use `NullSafeKeyRead`.

Rendering (null/missing/dialect semantics):

- **A missing member counts as null everywhere** (#183), at the root and in element scopes. The aggregation renderer owns it:
  `$eq`/`$ne`/`$cmp` wrap a value that `CanAnswerMissing` in `$ifNull` unless the other side is never null; a relational
  comparison guards its less side whenever it `MayReadMissing` (any stored field, whatever its CLR type); `$in` wraps its needle
  when the list may hold null; and a set-operation operand's `$project` writes null for a missing member
  (`ComparedMissingAsNull`). `NativeMissingAsNullTests` compares each shape with LINQ; add new shapes there.

- **Every string constant/parameter in the aggregation dialect is `$literal`-wrapped** (else `"$Field"` user input is read
  as a field path). New operand positions must go through `RenderBranch` or `RenderOperand`.
- **Negation is exact complement or decline.** `$eq`/`$ne` may be inverted; `$lt/$lte/$gt/$gte` must be `$not`-wrapped
  (they don't partition missing/null). A negated `&&`/`||` is De Morgan'd by `MongoExpressionNegator`, never one
  aggregation `$not` around both sides: a side with only an `$expr` form gets a `$not` of its own (`TryNegateInMatch`, #283), and the other
  keeps its query-dialect complement.
- **The aggregation dialect orders null/missing below every value**, so bare `$lt`/`$lte` (or `$gt`/`$gte` vs null) answer
  true where C# answers false. The renderer conjoins `$gt: [<lower side>, null]` when `MayBeNull`. Non-nullable values
  that may be *missing* (unmatched left-join side) get no guard; conditions over them decline.
- **A count comparison is inverted only against a value that can't be null** (`IsInvertibleSizeComparison`), and `$not`-wrapped otherwise
  (#365). In an element predicate, one with no query-dialect form makes the quantifier a `MongoQuantifierExpression` instead of `$elemMatch`
  (`ComparesCountOutsideQueryDialect`): a decline there leaves it to driver LINQ, where `Count > null` matches everything (#371).
- **An owned quantifier uses `$elemMatch` only if that can express it** (`TryCreateElemMatch`). Two fields of the element, a computed
  value, a cast, or an `All` whose predicate has no exact complement make it a `MongoQuantifierExpression` instead (#282), which no
  index serves. A root `All` negates an `$expr`-only condition with `$not` (`MongoExpressionNegator.TryNegateInMatch`).
- **`$expr` inside `$elemMatch` is a hard server error**; reject at `IsQueryDialectRenderable`. `$size` on a missing/null
  array also errors: `$ifNull` around `$size`/`$filter` is mandatory.
- **Relational comparisons, sort keys and aggregates run on the stored form**: over a converted or non-default-represented
  property they decline natively and the driver-LINQ bridge throws (EF-337). Shared predicates:
  `StoredOrdering.PreservesClrOrdering` and `PreservesClrOrderingForAggregateAndSort`; equality is never gated. Native
  aggregates stay on `HasDefaultKeySerialization`. The bridge walks the whole key/operand; an unclassifiable construct is
  refused if the query reads such a property.
  A numeric property stored as a string is the exception (`StoredValueConversion`, #292): the server converts it. The bridge does so for root properties only.
  Native reads it as `MongoConvertExpression` over the field (`TranslateOperand`), and `AllFieldsDefaultSerialized` accepts exactly that form.
  - An `int`, `long`, `double` or `decimal` stored exactly as another type of number (`StoredOrdering.IsStoredAsOtherNumber`, #280) is read the same way
    where the server computes with it or adds it up: `9.0 / 2` is `4.5`, and a sum has the stored type. By itself the field stays as it is stored in a filter, a sort
    key, a group key and `Min`/`Max` (read back through the property), so that an index can serve it: `TryTranslateValue` declines it, and each caller takes
    `TryTranslateField`.
    - A `byte`, `sbyte`, `short` or `ushort` is computed with as an `int`, and a `uint` as a `long` (`StoredOrdering.ComputationTypeOf`). The node keeps the
      property's type, and only `MongoConvertExpression.RenderedOperator` knows the operator. A cast to such a type is still refused, because it can wrap: the
      translator asks `ToOperatorFor`. A `ulong` or `float` that is stored as another number is refused (#482).
    - An enum stored as another number is converted where the server needs the number: a cast to its underlying type, and a branch of `??` or `?:` (`AsNumberOfEnum`).
      A final `Select` leaves both to the client (`ConvertsStoredEnum`), which reads a null of a required enum as its default.
  - Equality with a value still compares the stored string, which an index can serve. The other comparisons go to `$expr`.
  - `$elemMatch` can't convert, so such a predicate over an owned collection is a `MongoQuantifierExpression`, like a correlated one.
  - The conversion of a missing element is null, so `MayBeNull` is true for it and `<` gets its null guard.
  - Don't store such a value: `ExecuteUpdate` declines a computed value for a property that isn't stored as its CLR value (`NativeBulkTranslation`).
  - **Opt-in (EF-472)**: `HasOrderPreservingStorage()` / `HaveOrderPreservingStorage()` (annotation `Mongo:OrderPreservingStorage`) and EF's
    `DateTimeToTicks`/`TimeSpanToTicks`/`BoolToZeroOne` converters count as order-preserving (`StoredOrdering.IsDeclaredOrderPreserving`,
    folded into `PreservesClrOrdering`). It is an ordering claim only: `Sum`/`Average` (bridge use `SumOrAverage`), functions
    (`PreservesClrValueForComputation`), the numeric reductions and every `HasDefaultKeySerialization` gate ignore it. The bridge honors it only
    for a bare read: the walker counts enclosing computations (`_computed`: arithmetic, `??`, `?:`, a method, a type-changing convert) and a
    relational comparison passes `allowDeclared` only against a value-only operand (`IsValueOnly`, no lambda parameter); anything else falls
    back to `...ByConstruction`. Native member-vs-value comparisons and bare-field sort/Min/Max follow the shared predicate. A new gate that
    reads a stored value must say whether a declaration is enough; default to no.
  - **A function computed from such a property is refused too** (EF-465): a string method, `Length`/date part, arithmetic
    or `Math` over it, in a filter, projection or group key. Predicate: `StoredOrdering.PreservesClrValueForComputation`
    (default storage, or a number the server holds exactly). The bridge runs it per node
    (`ThrowIfComputedFromStoredValue`, the walker with `StoredOrderingUse.Computation`); native computed leaves already
    require `AllFieldsDefaultSerialized`, and `IsRegexSearchableString` (Contains/StartsWith/EndsWith/Like/case-folded
    equality) declines any converter. Reading the property and equality stay exact. Not covered: properties of EF complex types
    (`FindMappedProperties` only sees entity types; the ordering checks share the gap).
    Two exceptions, where the stored form is the text or sorts as it does (#280):
    - `x.Level.ToString().Contains("Med")`, also `StartsWith` and `EndsWith`, where EF's own converter stores the enum as text (`IsEnumStoredAsToString`).
      The term isn't serialized as the enum. A cast below `ToString()` (`((int)x.Level).ToString()`) gives other text, so it must not be stripped.
    - `CompareTo` and `string.Compare` of a `string` stored as an `ObjectId` (`IsStoredAsObjectIdText`) with a value, which is serialized as the property, or with
      another such property. The filter has a query-operator form, which paging by key needs for the index.
  - **The text of a value** (`ToString()`, concatenation) is .NET's, not the stored form (#298): `TextOf` makes a `MongoValueTextExpression` (a `$switch` over the
    names) for a `bool` or an enum, and has .NET write a constant or a captured value. It declines a stored `char`, an enum with flags and one over an unsigned
    type: a final `Select` computes those on the client, and the bridge refuses them (`ThrowIfServerTextDiffers`). The format of numbers and dates is the server's.
  - **A conditional test that yields the stored value of a converted bool is refused** (EF-466), such as `(x.NFlag ?? false) ? a : b`
    (`RenderBoolean`, `CanRender`): `$cond` tests by truthiness. A bare converted bool is compared instead (see "Non-default-serialized bools" below). The bridge refuses a
    conditional whose test reads a non-preserving property.
  - **Equality or `Contains` between two stored operands must be stored alike** (EF-467, `ThrowIfStoredDifferently`): a property
    and a stored primitive collection (or its element) with different converter/representation compare stored forms, unless both
    store the CLR value (`PreservesClrValueForComputation`). A constant, parameter or captured list goes through the property's
    own serializer and is exact.
    Best-effort: operands reached through `Where`/`Distinct` receivers, anonymous projections, `g.Key` or dictionary values are not
    resolved for this check.
- **Non-default-serialized bools are truthiness-tested wrongly** (`HasConversion<string>()` stores `"True"`/`"False"`, both
  truthy). Whatever the server tests by truthiness (`$and`/`$or` operands, a `$filter`, a quantifier's `$map`, a `$cond` test) is rendered by `RenderBoolean`, which
  compares a bare converted bool with its stored `true` (`MongoExpressionTranslator.AsBoolean`); `RenderUnary` does the same for `$not`.
- **Negator, dialect classifier and both renderers must agree** (`MongoExpressionNodeCoverageTests` checks every
  `MongoExpression` subtype x dispatcher). It is blind to shape-conditional dispatch (e.g. `MongoRegexExpression`
  constant vs field-to-field); those need dedicated tests.
- **String operators that don't propagate null are null-guarded at render** (`NullPropagating`; `$concat` coalesces to
  `""`). A non-nullable projection leaf over a guarded `Length`/`IndexOf` is flagged `MongoProjection.ThrowsOnNull` and
  read as `T?` (throws "Nullable object must have a value."); one whose null an operator may absorb (`$max`/`$min`,
  `Sign`) declines (`ClassifyNonNullableValueRead`). Accumulators over such values
  decline rather than read null as `0`, including via an upstream alias (`MongoElementRefExpression.ThrowsOnNull`). A terminal `Min`/`Max`/`Average`
  throws if any row is null (`MongoCardinality.ThrowsOnAnyNull`): the winner of a `$min`/`$max` shows it, and an `$avg`, which skips a null, gets a second
  accumulator that says so (`NativeAggregateReadBack.NullRowField`). `Average` over what a group or an array was reduced to declines if the
  reduction can have skipped a null (`NativeAggregateReadBack.MayHaveSkippedNull`), and so does one after a set operation over projected values (#280). The exception is a
  grouped `Min`/`Max`/`Average` of a BARE leaf under an optional complex property (#73): its all-missing group is null, so the group output
  is flagged `ThrowsOnNull` and read strictly (`ReducesPossiblyUnmatchedJoinSideToDefault`'s `readsStrictly`). A flagged output cannot be
  a post-group `Where`/`OrderBy` operand (`TryResolveProjectedAlias`; a throwing group KEY stays usable there), a `Having` side, an ordering aggregate or a nested construction
  member, which decline.
- **`text.Split(separator)` is an array source** (`MongoArrayOperation.Split`, `$split`), so an index, `First`, `Last`, `Length`, `Contains` and the other array operators
  read it like a stored array (#280). A part that isn't there is null.
  - `RemoveEmptyEntries` is `.Where(p => p != "")` over the parts, so a text of separators only has none. `TrimEntries` and a count decline.
  - Only one constant or captured separator, also as an array of one (`Split(new[] { ' ' })`). A captured one that is null or empty fails when
    the query runs, because .NET doesn't split then, and so does a captured array that doesn't hold exactly one separator (`SeparatorText`).
  - The number of parts of a null text is null, like its `Length`, or `Length < 3` would match it (`MongoArrayAggregateExpression.CountedText`).
  - A final `Select` is left to the client, which throws as .NET does (`BelongsOnClientInSelect` with the query, `SplitsInFinalSelect` for a part of a joined row's value). The
    results of a `GroupBy` are the server's.
  - `Any` and `All` over the parts of a null text answer as over an empty array, as for a stored array: `!x.Text.Split(..).Any()` matches a null text.
  - The array itself isn't projected for an operator that reads the rows: .NET compares two arrays by reference.
- **`$toLower`/`$toUpper` are never emitted natively** (ASCII-only): `Where` becomes an anchored case-insensitive regex;
  `Select` projects the raw string and re-applies the mapping client-side. After such a leaf
  (`HasClientCaseMappingProjectionLeaf`) value-reading operators decline. A GroupBy query that would run on driver-LINQ
  with a case mapping anywhere in its chain throws (`ThrowIfDriverLinqCaseMapsGroupedResult`); ungrouped driver-LINQ
  queries still emit `$toUpper`/`$toLower`.
- **A retained pushed-down Select (`Select(..).Distinct()` / set op beside an owned reference) returns projected documents keyed by member
  name** (EF-469): the mixed reader reads an owned reference through the member that selects its navigation
  (`ResolveProjectedOwnedReferenceAlias`) and a bare root scalar through its alias (`CreateGetPropertyValueAtPath`); a server-evaluated
  case mapping there fails loudly (the server answers `""` for null). Not covered: a retained Select over a Join.
- **DateTime read-back must honour the property's `DateTimeKind`** (`NativeDateTimeKindReadBack`): untraceable values,
  whole-document class-map reads with kind-sensitive members, and set ops whose operands differ in kind decline. Don't fold
  this into `HasDefaultKeySerialization`.
  The server would extract a date part of a Local-kind property in UTC (EF-459), so both paths refuse it wherever the server needs it: filters, sorts,
  groups, aggregates, set operations and bulk operations. In a final `Select` the client evaluates it, in the time zone of the computer.
  - A part of a date in the rows of a `GroupBy`, `Distinct` or set operation (`x.Last.Year`): the row doesn't tell the property, so ask what the value was made from
    (`IsStoredAsUtc`), also through an earlier grouping. Refused: a value made from the clock or a captured date, whose kind decides what it shows, and one of an
    optional reference that can be missing (`MongoGroupingKeyPart.ReadsNullStrictly`), whose null would be read as 0.
  - In `(x.Sent ?? day).Hour` a captured `day` is sent as the time that it shows (`DateTimeOffsetBoundKind.ClockTime`). `.Date` gives a date again, which is compared with
    instants, so off UTC it throws for a `day` that isn't UTC, and it is refused for the clock.
  - A moved date that is selected on its own (`Select(x => x.When.AddDays(1))`) is computed by the client, as .NET does, unless an operator reads it (`Distinct`, `Max`, `Union`):
    then by the server (`IsMovedDateOfServer`). Refused there: a value with a captured date or the clock anywhere in it (`x.Flag ? x.When.AddDays(1) : day`), a `Local`
    property, a moved `DateTimeOffset`, a constant amount that isn't a whole number, and text with the date in it.
- **A projection that is the whole row is marked** (`MongoProjection.IsRow`, `Select(o => o.Date)`): its alias is no member. A `DateTime` has a `Date` of its own (#556). Set it
  wherever a bare body is staged. After a `Distinct` of single values the parameter is the value (`MongoGroupingKeyPart.IsValueOfRow` sets `SelfParam`).
- **A date constructed from parts (`new DateTime(x.When.Year, x.When.Month, 1)`) is translated only as a group key** (`MongoConstructedDateExpression`, `$dateFromParts`).
  A final `Select` constructs it on the client, and a `Distinct` compares its parts.
  - .NET throws for a date that doesn't exist, where the server carries it over into the next month, so a date that isn't known to exist (`MayNotExist`) is
    checked by the server: one with a variable (`new DateTime(year, x.When.Month, 1)`) or a stored number as a part, or with a day that some months don't have. If one of its parts
    isn't what it was made of, it was carried over, and a `$toDate` of a message fails the query. A computation with a variable or a stored number is refused: it can overflow. A check on the client would also throw where .NET doesn't: if no row is grouped, or for day 31 where all rows are in January.
    - Refused if no part reads the row (`new DateTime(DateTime.UtcNow.Year, month, 1)`): the server evaluates such an expression, with the message, before it reads a row.
    - Refused if the variable may be null (`(int)year` in a compiled query): the key would be null, which is read as `0001-01-01`. A stored number that is null or missing fails the
      query. One that is stored in another form (not `HasDefaultKeySerialization`) is refused.
  - It is a clock time of kind `Unspecified`. Every reference to it from a later stage is marked (`MongoDatePartExpression.ComputedTimeOf`): it is read back with that kind
    (`NativeDateTimeKindReadBack`), and compared with what a value shows, not with its instant (`TryTranslateConstructedDateComparison`). An unmarked reference
    would compare in local time, which no test shows on a computer in UTC.
  - The `DateTime` and `Date` of a stored `DateTimeOffset`, and what is computed from them, are marked too (`MongoComputedTime.ClockTime`, #321): after a `Distinct`, as a group key or
    the `Max` of one, and in an array (`MongoArrayElementInfo.ComputedTime`, with `ClockTimeSerializer`). Unlike a constructed date it can be used wherever another date can.
    - A value is changed to what it shows only inside the one comparison with a clock time that needs it, and only if everything on both sides is known (`MongoClockTimes.AsClockTime`,
      `CompareAsClockTimes`). Otherwise the comparison stays as it was. Never change a value where it is selected, grouped by, put into a tuple or a list, or set: there it is compared with
      one that wasn't changed, and a bulk delete takes the wrong documents, only off UTC. Refusing isn't safe either: driver LINQ answers some refused queries over groups with zeros.
    - A conditional with a clock time and a value is therefore not a clock time in a later stage: `GroupBy(x => x.Paid ? x.At.DateTime : time)` still has an instant for the value.
    - Beside a stored `DateTime` (`x.When ?? x.At.DateTime`, `Union`) it is a `ClockTimeOrStoredDate`: compared as a clock time, because a stored date shows UTC, and read back as `Utc`.
  - A test of any of this needs another time zone: `LocalTimeZone` in the functional tests, whose tests run alone.
  - The renderer refuses whatever else an expression does with it (`MongoConstructedDateExpression.IsMisreadBy`): beside another date it would be read back with the wrong kind.
  - The driver compares such a key in local time. A query that returns one bare value for each group (`Select(g => g.Key)`) and can't be translated is refused in the default mode too
    (`MongoSelectDefinition.BareConstructedDateGroupRows`, `ThrowIfDriverLinqMisreads`): it threw before these keys were translated. One that returns objects, or an aggregate over
    the groups, was always answered by the driver, and still is.
- **The current date and time (`DateTime.Now/UtcNow/Today`, `DateTimeOffset.Now/UtcNow`) is the server's, `$$NOW`, never the client's** (#281,
  `MongoExpressionTranslator.Clock.cs`). `TryEvaluateClosedSubtree` declines any clock; what the server can't compute from it is refused, not evaluated by the client.
  - `$$NOW` exists only in the aggregation dialect: in the query dialect it is an ordinary string that matches nothing, without an error. So `MongoClockExpression` is not an
    `IsSimpleValue`, an element predicate that reads it becomes a `MongoQuantifierExpression` instead of `$elemMatch` (`_readsClock`), and a vector search filter declines.
  - `$expr` sorts a missing field below every date, which the query dialect leaves out. `MissingComparesWithClock` guards every `<` with the clock, also for a required property;
    without it `ExecuteDelete(x => x.Created < DateTime.UtcNow)` deletes documents that don't have the field.
  - A local `DateTime` (`Now`, `Today`) is held as a clock time, so parts and every `Add` work on it without a time zone, as in .NET. It becomes an instant only where it is
    compared, stored or sent (`ToInstant`, `MongoTimeZoneExpression`), with the client's time zone by its IANA name (`ClientTimeZone`; the server rejects Windows names).
    A `DateTimeOffset` is an instant and an offset in minutes.
  - The server sends an instant, so everything that binds a projected value calls `RuntimeClock.ReadAsLocalTime` (a scalar `Max`/`Min` picks a local serializer, and a
    group key is resolved back to what the key selector wrote). Where the value is read through a class map (a whole composite key), the query is declined.
  - `$dateAdd` takes whole amounts, so a fractional or captured `AddDays`, or a `TimeSpan`, is sent in milliseconds.
  - A `DateTimeOffset` clock compares the stored `DateTime`, the instant. `MongoClockOffsetExpression` builds the stored document, for a projection or a setter.
  - In `ExecuteUpdate` a value lambda (`x => DateTime.UtcNow`) is the server's; a value that isn't a lambda is the client's, as for `Guid.NewGuid()`.
- **A value constructed in the query (`x.Id == new Key { V = 1 }`) uses the same `RuntimeEvaluator`** unless its type is in the core library:
  its constructor is user code. EF evaluates everything else that is closed, but leaves a `new` with only constants in the tree.
- **What a compiled query computes from its parameters becomes a runtime parameter before translation** (`ParameterExpressionEvaluatingVisitor`, #293):
  `o.Address.City`, `f.Names`, `p.HasValue`, `o.Name.ToLower()`. EF does this for an ordinary query but leaves it in a compiled one. Don't add
  translations for such expressions.
  - It is evaluated once per execution, and only if the parameter checks around it allow that (`o != null && x.Rank > 0 && x.Name == o.Name`, `ConditionsIn`).
  - These stay in the query: what EF's evaluatable-expression filter keeps (the clock, random values, `EF.Functions`), `EF.*`, the driver's own methods
    (`Mql`, `DateTime.Truncate`), and conversions to `object` or `Enum`, or of an enum operand, because translators look at the type below them.
  - It runs again after navigation expansion, for an object of the client that a `Select` put in the row (`Select(x => new { f = filter, x.Id }).Where(p => p.f.City == "q")`): only
    then is `p.f.City` read from the parameter. Only for what is computed from such a member (`onlyMembersOfValues`), and not of an entity or an owned type with a key of
    its own, which are refused (#280), whatever the variable is declared as. EF Core would take `p.f == null ? null : p.f.City` for `p.f.City`, which throws for a null
    object, so `CapturedObjectNullCheck` hides that check from it.
- **A user-defined cast of a converted property to the type it is stored as reads the stored value** (`(string)x.Code == "a"`,
  `CastToStoredTypeSerializer`), as in EF's relational providers; the value goes through the converter's provider-type serializer. It is taken on
  trust that the operator agrees with the converter, so a framework conversion (`x.Quantity == 5m`, int to decimal) must not take this path.
  Elsewhere (`TryTranslateCastToStoredType`) it is a plain field reference: `Contains` (`$in`), arithmetic, projections, sort keys, aggregates and comparison with
  another cast or property. `<` and `>` with a value are refused, and so is everything here if the property also has a `BsonRepresentation`, or if its
  parent may be missing (`ValueScopeField`) and the cast isn't to a nullable type: a missing value sorts below every number.
- **EF8 and EF9 include an entity's owned navigations also where only a complex property is read** (`Include(b, b.Owned).Complex.Year`).
  `MongoQueryTranslationPreprocessor.ComplexMemberIncludeRemover` removes such an include; EF10 and EF11 don't add it. Without this, every projection of a complex member
  or value of an entity with an owned navigation is refused natively.
- **A projected converted value is read through its property, also under a cast that changes no value** (`(decimal?)o.Customer.Fee`, `(object)o.Fee`), or the reader returns
  what is stored, without an error (#618). `TryResolveFieldAccess` doesn't find the property of a joined document, so its reads ask the projection
  (`TryCreateJoinScopeLiftedRead`) or the key of a `Distinct` for it (`MongoGroupingKeyPart.StoredProperty`: the key of an optional reference's value isn't the field itself). Test with a converter that changes the number: reading by
  type is lenient, and right by chance for a number or an enum that is stored as text.
- **A value selected as `object` is read by the type that the query boxes** (`(object)o.Price`, `(object)g.Key`; `CreateAliasRead`, `FindBoxedType`), or the reader returns what is stored, without
  an error: a `Decimal128`, or an `int` for an enum (#624). The type comes from the C# expression, not from the staged field, which has lost a cast such as `(object)(int)o.Level`.
- **Two converted properties can be compared if they are stored alike** (`AreFieldsStoredAlike`: the same CLR type, representation and converter); `<` and `>`
  also need a stored form that is ordered like the values. `AllFieldsDefaultSerialized` accepts such a comparison, because its result is a bool, so it can
  be projected, sorted and grouped by. C# compares enums as numbers; `TryUnwrapEnumRelabel` takes that conversion off again.
- **A converted property can also be compared with a constant or a parameter inside a computed value** (`g.Sum(o => o.Status == Status.Paid ? o.Total : 0)`),
  for the same reason, if the value is serialized by that property (`ComparesFieldWithItsStoredValue`). Anything else computed from a converted property declines.
  An aggregate, a key and a sort compare what is stored, like a filter. A projected value is left to the client where that can differ from .NET
  (`1.0m == 1m` as text, a converter of the user's: `ComparesUnlikeClient`); a list of a group, whose elements
  are not there, declines, and so does a bulk setter, unless it chooses between values for a property stored in another form (`TryTranslateInStoredForm`).
  An array operator is asked for its parts: a position, an item to look for or a list in the query is of the row, a predicate is a filter.
- **Local-collection folding never evaluates the filter at compile time** (`LocalCollectionFilterFoldingVisitor`). Every
  source, constant included, becomes a runtime parameter filtered per execution. A non-deterministic call is not folded
  at all, nor is a filter that reads the clock, which the server applies. The fold runs in the preprocessor for every mode, so a compile-time fold would bake a clock reading, or the answer
  of user code over mutable state (`e => Policy.IsAllowed(e)`, which passes the closed-predicate check), into the cached plan.
- **A non-deterministic call must stay in the tree for `NonDeterministicCalls` to refuse it.** EF's default filter only keeps
  `Random.Next` and `Guid.NewGuid`; `MongoEvaluatableExpressionFilter` keeps every call `IsNonDeterministic` recognizes
  (`NextDouble`, `NextSingle`, `NextInt64`, `Guid.CreateVersion7`), or EF parameterizes it and every row shares one value (EF-464).
- **Stored data that contradicts the model is not recovered from.** A string in an `int` property throws from the driver's batch
  deserialization (it deserializes the whole batch before yielding row 1, as under driver-LINQ), as EF Core does when a column breaks
  its declared shape. The native serializers hold no per-row reader bookmark, `try`/`catch` or deferred row failure; don't add one back
  (it cost ~130 B/row on every streamed query). Tracking is still deferred to the enumerator (`BeginDeferral`).
- **`StartTracking` never returns null.** EF Core 11.0.2+ generates `instance = entry.Entity` after it. While tracking is deferred or switched off there
  is no entry, so `DeferrableTrackingExpressionVisitor` rewrites every injected materializer to call `StartTrackingOrDefer` and to keep its instance
  when that returns null; `StartTracking` itself throws then. The entry variable must stay null: `MongoIncludeFixups` tests it (EF-522).
- **Read modes: how a non-nullable value read back treats null and MISSING.** Driver-LINQ is the oracle: a malformed
  document must answer what it answered there, never a silent `0`. Emit side decides once per value leaf
  (`MongoAggregationExpressionRenderer.ClassifyNonNullableValueRead`; projected Distinct over a bare field uses
  `ClassifyMalformedFieldRead`):
  - `Plain`: a bare field leaf, read through its property (D-F10). Non-nullable fields are never flagged on the emit side
    (it would decline `Min`/`Max`/`Average`/group keys over every `x.A + x.B`).
  - `ThrowOnNull`: every operator between a null and the leaf propagates it (`Length`/`IndexOf`, date operator over a
    nullable date, `x.Score.Value + 1`): read as `T?`; an operator that may absorb the null declines. Group
    keys/accumulators over a date operator over a nullable date decline (EF-461); `x.Score.Value + 1` there still reads `0`.
  - `ThrowOnMalformedNull`: computed leaf over a non-nullable field (`x.Rank + 1`), null only when a document omits the
    field: strict on the `Projection` route; read side only (emit-side callers treat it as `Plain`).
  - `DefaultOnMalformedMissing`: the leaf selects the field itself through `$cond`/`$ifNull` (`x.Rank > 1 ? -1 : x.Rank`):
    MISSING reads `default`, null throws, only where native answers MISSING exactly as the driver (`MayAnswerMissing`); a
    widening the translator dropped (the driver's `$toLong` answers null) makes it strict (`ReclassifyMalformedReadAs`).
- **D-F10: on the `Projection` route a MISSING bare stored scalar reads `default(T)`, as driver-LINQ's `$project` push-down
  did; an explicit BSON null throws** (a `bool` reads false). Covers root leaves
  (`BsonBinding.GetScalarProjectionValueAtElement`) and join-scope leaves (`ReadsJoinScopeBareScalarThroughProperty`).
  Whole-entity reads stay strict. The exception TYPE for malformed stored data is not contract; value-vs-throw is.
- **A non-nullable value of an optional reference that isn't there throws; it is not D-F10's MISSING element (#244).** Both are MISSING after the
  `$lookup`, so a join-scope leaf is projected as null when the joined document has no KEY (`NativeJoinScopeProjectionBinder.CreateValueProjection`,
  every position a value is selected from: a bare field, a conditional's branches, the fallback of `??`; and `Math.Sign`/`Min`/`Max`, which would absorb it), and the shaper throws on that null
  (`MongoProjection.ThrowsWhenUnmatched`) while MISSING still reads `default`. `Expression` stays the bare leaf, by which everything classifies and
  resolves it; only what renders the value uses `MongoProjection.ServerExpression` (`$project`, a projected `Distinct`'s key). A new consumer that
  renders a projection must too, or the null never arrives. A terminal `Min`/`Max` over such a leaf skips the null, as SQL does, and throws if nothing
  else is left (`NativeAggregateReadBack.SkipsUnmatched`). So does `Min(o => o.Customer.Rank)` itself (`MongoCardinality.SkipsUnmatched`).
  The driver-LINQ push-down still answers `default`, so a shape that falls back (a converter) does too. Binding another one natively must go through
  `CreateValueProjection`, or skip the null.
- **`!o.Customer.Active` is null, not true, for a row without the reference** (#404), but a `$not` or `$ne: true` over the missing field is true.
  `MissingBoolNegation` rewrites the expression before a filter, a conditional's test, a sort key, a `Select` or an aggregate over the rows of a join, of a
  `SelectMany` or of a `Distinct` over the reference is translated, following C#'s lifted operators (`&&`, `||`, `&`, `|`, `^`, `==` between bools). A new
  place that translates such a lambda must call it. `!(o.Customer.Rank > 5)` is true there in C# too, so comparisons are left alone. So is
  `HasValue`, which is `!= null` (#561). Only a missing reference counts, not a missing owned object: `!o.Ship.Open` still matches an order without a
  `Ship`.
- **A null parameter for a non-nullable property serializes as BSON null** (`BsonValueSerializer.SerializeNullAware`), so
  `x.Rank == p` with `int? p = null` matches null/missing rows, as driver-LINQ did.
- **`StructuralPath` is the single walker of mixed owned/complex hop chains for the native translator's member-chain and
  field-path resolution, and for join/sort keys** (`TryResolve`; `TryResolveCollection` for a chain ending in an owned or
  complex collection; `TryResolveSelectorLeaf` for selector-addressed keys; `IsComplexElementScope` for "is this a complex
  element scope"). Don't add another walker there or resolve a hop by simple name; a failed resolve's partial segments are
  not usable. Collection hops without a quantifier decline. Other trees have their own hop walkers, kept in step with it by
  hand: the bridge's `FindComplexHopTypes`/`FindComplexCollectionElementTypes` (`StoredFormRefusals.cs`,
  also used by the empty-list coalesce), `MongoProjectionBindingExpressionVisitor.ResolveHopType`/`ResolveComplexHopType`,
  and `MongoProjectionBindingRemovingExpressionVisitor.TryResolveComplexPropertyDocument` (read side).
- **A binder that can't bind a selector node fails the translation, never `default(T)`**:
  `MongoProjectionBindingExpressionVisitor.TranslationFailed` (set where `MatchTypes` receives a null binding and substitutes
  a default stand-in; reset per `Translate`) makes `TranslateSelect` decline (NativeOnly throws, Native falls back). Silent null rows were the
  bug class it closes.
- **A new `MongoExpression` node must list every node it holds in `Children` and be handled in every consumer switch** (both renderers, `IsQueryDialectRenderable`,
  `CanRender`, the negator, `MongoFieldPrefixRewriter`, projection-binder gates); `MongoExpressionNodeCoverageTests` fails
  for an unhandled node (complex types added `MongoElementNullCheckExpression` and `MongoCurrentElementNullCheckExpression`).
  The read-side EF extension nodes `ComplexValueProjectionExpression` and `ComplexPropertyMaterializationExpression` are
  outside that matrix: every shaper visitor that walks a shaper (DOM, one-pass, mixed reader) must lower or reject them.
- **Complex-property leaves are stored scalars at a dotted path** (`StructuralPath`). The read side resolves the same
  hops (`MongoProjectionBindingRemovingExpressionVisitor.TryResolveComplexPropertyDocument`), so a leaf reads through its
  `IProperty` (D-F10, serializer); the EF-337 bridge refusal walks them too (`FindComplexLeafProperties`). A bare dotted
  field (owned, complex or composite-key hop) takes the Synthetic `_v` tier (`TryDeriveSyntheticAlias` gate 1f; this
  replaced the EF-362 owned-hop decline). The EF-362 bug (a dotted alias read back as a literal key but rendered
  nested) can't recur: `_v` is never dotted and is what the driver's un-stripped fallback writes. Converted dotted
  fields stay declined (gate 1f checks `HasDefaultKeySerialization`).
  A field under an optional complex parent is MISSING whenever the parent is null/absent: ordinary data, so a projected
  `Distinct` key over a required reference-typed scalar (`string`, `byte[]`, primitive collection) is marked (`NativeGroupByBinder.IsRequiredReferenceTypedFieldKey`).
- **Complex values are materialized by one builder** (`Visitors/ComplexTypeMaterializationBuilder`). EF inlines each
  complex property's construction into the entity materializer, reading its leaves as value-buffer columns;
  `MarkComplexPropertyAssignments` replaces each with a `ComplexPropertyMaterializationExpression`, which the DOM shaper
  and the one-pass rewriter both lower through `Build` over the property's own stored element (one-pass reads that element
  whole off the reader into a `BsonValue` local, reset per pass). A projected whole complex value (`c.Address`,
  `c.Address.Location`, a complex collection) is a `MongoElementRefExpression { ComplexValue }` leaf on the emit side
  (`TryTranslateComplexValue`; a dotted one takes `_v`, gate 1g) and a `ComplexValueProjectionExpression` on the read side
  (`ResolveComplexValueProperty`), which keeps it off the driver's typed push-down (`ComplexTypeSerializer` can't
  deserialize). Read rules are strict, like a whole entity, not D-F10: a REQUIRED complex property missing or BSON null
  throws ("... is missing/null for required complex property ..."), never a null instance or default struct; an OPTIONAL
  one (EF10) reads null; `{}` is an instance; leaves use the entity-member read (`BsonBinding.CreateGetValueExpression`);
  a required collection missing/null reads empty; a wrong BSON type throws `FormatException`. The projected document is
  the STORED form and the driver can't read a complex value back, so EVERY value-reading operator over a projection that
  reads a whole complex value anywhere throws `NotSupportedException` ("... cannot be the operand of '<Op>' ...") in every
  mode (`ThrowIfComplexValueOperand` in `VisitMethodCall`): Distinct (incl. `Distinct().Count()`), Union,
  Concat, Intersect, Except, Contains, Cast, Select/Where/OrderBy written after a paging operator, Min/Max/Sum/Average
  without a selector, Join, DefaultIfEmpty, etc. Only `IsProjectedValueFreeOperator`
  passes: Take, Skip, predicate-less First/Single/Last(OrDefault), Count, LongCount, Any, and so ElementAt(OrDefault), which the
  preprocessor rewrites to `Skip(index).First(OrDefault)` (`RewriteElementAt`, before navigation expansion). DefaultIfEmpty reads no
  value but stays refused: it has no native translation even for a scalar projection, and the
  fallback cannot read a complex value (EF8/EF9 reject it first with EF's own message;
  `ComplexValueElementOperatorTests`). EF folds Where/OrderBy/All/Min/Max(selector) written directly after
  the Select onto the source, so those never see the projection (native, correct). The flag
  (`HasComplexValueShaperLeaf`) is set by ONE predicate (`RecordComplexValueShaperLeaf`) on the result of every
  `TranslateSelect` arm (shaper holds a `ComplexValueProjectionExpression`, or the native projection staged a complex
  value). A positional-ctor/container projection never stages a complex argument (`IsScalarPositionalConstruction`: its
  index shaper would read it through a class map); it declines. On the fallback (mixed reader, whole documents) a
  construction whose arguments are all whole complex values is served, and one mixing a complex value with a scalar is
  refused by the member-less construction refusal (`AliasedConstructionMembers`). A one-argument record/constructor of a
  whole complex value (`new Holder(x.Home)`, renamed members too) and member-init DTOs are served in every mode
  (`ComplexValueConstructorProjectionTests`, `ComplexValueSameTypeArgumentTests`). **A whole-document read of a complex
  value resolves from the node's own `ComplexValueProjectionExpression.Source`, never from the registration under its
  projection member**: a member-less construction's or method call's arguments share one member whose registration is
  the last argument's, so `new P(x.Home, x.Work)` read `W|W` (fixed).
  GroupBy that reads a whole complex value off the grouped elements in a post-group Select (`ThrowIfGroupByOverComplexValue`), or whose key holds one and
  can't be bound, is refused with the same message naming GroupBy. Where EF erases the value
  (`Select(c => c.Address).GroupBy(a => a.City).Select(g => g.Key)` becomes a leaf-key grouping over the entity) the outcome is
  the pre-existing one of its scalar analogue. Complex types are new
  in this slice, so none of this changes released behaviour.
  The wording of every complex-type refusal (model validation, bulk setters, materialization, the whole-value operand and GroupBy
  refusals, the null-element scanner and bulk allow-list, the serializers) lives in `ComplexTypeRefusals`; call sites pick the
  exception type. Tests assert on the text, so edit it there, not inline.
  The query root's own shaper (bound to THIS query's empty projection member) resolves to the root document even when
  typed as a derived type after `OfType` and even in a join (`IsRootProjectionShaper`, by binding not CLR type); any other
  derived shaper does only outside a join. This also corrected a pre-existing NON-complex wrong read (an intentional
  behavior fix): `OfType<E>().Select(e => new { e, e.Name, R = e.Referrer!.Name })` read `e.Name` off the joined
  referrer at 040cecdf (`Dev|Boss|Boss`, and so did published 10.0.4), now `Dev|Dev|Boss`. A shaper of the root's OWN CLR
  type in a join is the root only through that binding (`!IsJoinQuery || IsRootProjectionShaper`): a same-type joined row
  (self-join inner side, same-type reference navigation, a BASE-typed referrer after `OfType`) projected beside the whole
  outer entity reads the joined document (an intentional behavior fix; every released version read the outer document).
  A bare-nav SelectMany's ITEM shaper
  (`BuildBareNavWrappedShaper`) is bound to the same empty member, so `IsRootProjectionShaper` is true for it too; this
  is harmless today because the arm is never reached for a served row (an item type in the root's EF hierarchy needs a
  reference unwind, which has no driver-LINQ fallback; the native path binds by scope depth and reads by alias; an owned
  element type is never in the root's hierarchy). Pinned per mode in `ComplexTypeDerivedSelectManyItemTests`; if a
  reference-unwind fallback is ever added, distinguish the item shaper first.
- **A whole complex value in `==`/`!=`/`.Equals` is owned by `MongoExpressionTranslator.ComplexEquality.cs`** (its decline is
  final): member-wise, never by example. Null/missing of a value is `MongoElementNullCheckExpression` (`{p: null}`, `$ifNull`
  in `$expr`; flips exactly); each comparison is built with its complement (`EqualityPair`), so negation never wraps; stored
  pairs need the same mapped members (both orders agree) and `StoredAlike` leaves; a captured comparand is read per execution
  (`RuntimeEvaluator` parameters). A value with ANY optional ancestor (owned or complex) equals an instance only when its
  own element is present; leaves are `NullSafe` so element scopes agree with the null check. A value that has a member which can't be
  compared (a collection) can still be compared with a variable that is null. That is known only per execution, and the execution is
  refused if it isn't (`IsNullLikeParameter`).
- **The `.Value` of a nullable struct complex property names no stored element** (`c.Pin.Value.Lat` is `Pin.Lat`), so a walker of member
  chains takes it off the receiver (`RemoveNullableValue`). One that doesn't, and guards against an optional parent, lets the read through:
  in `ExecuteUpdate` it would remove the field.
  The read side must resolve the same hops (`TryResolveFieldAccessSource`, `ResolveComplexHopType`): when it doesn't, the value is read by
  alias as its CLR type's default, without its converter.
- **A non-nullable member of an optional complex value that isn't there throws, or is null where it is cast to a nullable type**, also where
  the client computes the `Select` (`CreateGetScalarExpression`). A flagged value (`ThrowsOnNull`) of a converted property is read through the property.
- **Complex COLLECTIONS (EF10) share the owned-collection element machinery through one resolver**
  (`StructuralPath.TryResolveCollection` → `TryResolveEmbeddedCollectionPath`): the array path plus the element's structural
  type (`IComplexType` for a complex collection); the translator's scope is an `ITypeBase`, so an element-scoped predicate
  resolves members (and nested collections) against the element's complex type. Entity-only arms (key equality, `$$ROOT`,
  type folds) are gated on `IsSelfParamTheEntity`, false in a complex scope. EF10 stores a null ELEMENT as BSON null, and
  `$elemMatch` never matches a non-document element, so a complex-collection quantifier always renders in an aggregation
  element scope (`$anyElementTrue`/`$allElementsTrue` over `$map`, `RequiresAggregationElementScope`); owned collections keep
  `$elemMatch`. A null complex element reads every leaf as null. Field reads in a complex element scope are
  `NullSafe` (`ScopeField`) and rendered through `Render(field)` (`$ifNull`), incl. `$in` needles and `UtcDateTime`; the
  DateTimeOffset `$dateAdd` reconstruction and the array inputs read raw paths, safe because they propagate null / are
  `$ifNull`'d to `[]`. `MayBeNull` is structural for the null-propagating nodes (NullSafe fields/refs, arithmetic, convert,
  math, date part, DTO local, and date-add: start or amount; coalesce: both sides; conditional: either branch)
  with the CLR-type check as fallback, so relational comparisons over them get the null guard. Those operands are judged
  by `MayBeNullOperand` (a captured non-nullable parameter is never null), so root queries over captured values render
  the base MQL. A non-nullable,
  default-serialized bool leaf compared as a value reads `$ifNull: [f, false]` (`ScopeValue`), so `== false`/`!= true`/
  `== p` agree with `!a.Verified` (true for a null element; two-valued; no owned pin exists); a `bool?` keeps null semantics;
  owned element scopes keep the RenderBinary no-`$ifNull` rule (a missing owned leaf is malformed data, a null complex element
  is EF-written). Driver-LINQ answers such rows differently (pinned per mode). A query the native path
  DECLINES whose complex-element predicate holds a null-guard-requiring shape (relational, `==`/`!=` null, local-list
  `Contains` of a member, a `Contains` over a primitive-collection member of the element that the native path declined (a non-constant, non-parameter item, or an
  unsupported array; the driver's `$in` over a null element's missing array fails the whole query, #40), non-nullable bool equality) is refused at the compile-time gate under `Native` instead of falling
  back to those wrong rows (`ComplexElementNullGuardRefusal`, called where the gate commits to the fallback; structural,
  so it refuses even over data with no null element; explicit `DriverLinq` runs the driver; owned scopes untouched).
  It is a BEST-EFFORT net for structurally keyable shapes, not a guarantee. The scanner RESTATES the node kinds
  that need the null-element guards (`ScopeField`/`MayBeNull`/`ScopeValue`) rather than calling those predicates (design debt): a
  new null-guard-requiring node kind must be added to both, and to the bulk allow-list's refusal side. Known limits (the fallback
  returns wrong rows, and `NativeOnly` refuses or answers natively): element predicates
  reached through a navigation/join root (`s.Store.Tags.Any(t => t.Rank < 1)`: lambda roots are keyed by
  `FindEntityTypes(param.Type)`, never a `TransparentIdentifier`); element-leaf `Select` chains
  (`Select(s => s.Verified).Contains(false)`; `Select` is opaque to the keying); null tests not spelled against a null
  CONSTANT (`Zip.HasValue`, `Zip == nullParameter`, `string.IsNullOrEmpty(Note)`, `Note == r.NullableRootMember`); an element
  read inside a nested lambda whose result feeds a relational (`Select(s2 => s.Floor).First() < 1`: the operand check stops
  at lambdas so `Count(s2 => s2.City == s.City) >= 1` isn't refused). Indexed overloads and `SelectMany` over a complex
  collection are refused by EF in every mode. In those limits the default mode serves the driver's rows. The structural
  cost: a keyed shape is refused even over clean data and even where the driver's rows would have been right
  (`s.Tags.Count(...) >= 0`). The same net refuses a complex COLLECTION itself compared with null
  (`r.Detours == null`, `!=`, in a predicate, projection, ternary or sort key; keyed through the scanner's structural
  resolver, owned collections untouched): native declines it, and the driver's `{Detours: null}` also matches `[null]` (and,
  for a required collection, a missing/null array that reads empty). Remedies the message names: `!c.X.Any()`/`c.X.Count == 0`
  (native), or explicit `DriverLinq`.
  `c.Lines.Contains(x)` / `Any(l => l == x)` is member-wise equality with the element as the value
  (`MongoCurrentElementNullCheckExpression`, `$$e`), `!Contains` its exact `All` complement. The bridge coalesces a REQUIRED
  complex collection used as an operator source to `[]` (`TryRewriteRequiredComplexCollectionSource`; it reads empty, and
  the driver's `$size`/`$map` over null is a server error; it also serves bulk ExecuteUpdate/Delete); an optional one, or a
  `T[]`-typed one (no `List<T>` fits), is not coalesced and stays a loud server error on the fallback. EF-337's walker resolves an
  element parameter of a complex collection to its complex type (`ComplexCollectionElementExpression`), so a relational
  comparison over a converted element leaf is refused on the bridge.
- **`TranslateOperand` may return an enum-typed `MongoFieldExpression` for `(int)x.E`** over a default-serialized
  enum field (`IsEnumUnderlyingRelabel`: the stored value is already the integer), so an operand's `Type` may be the
  enum, not the cast target. Callers comparing or reading by type must allow for it.
- **A null parameter for a non-nullable property serializes as BSON null** (`BsonValueSerializer.SerializeNullAware`),
  never through the property's non-nullable serializer, so `x.Rank == p` with `int? p = null` matches the null/missing
  rows, as driver-LINQ did.

Shapers and projections:

- **A final `Select` the server can't evaluate as a whole runs on the client (#288)**: the pipeline returns whole documents and the mixed reader evaluates the
  selector over them (`MongoSelectDefinition.EvaluatesProjectionOnClient`, set in `TranslateSelectCore` under `CanEvaluateProjectionOnClient` or
  `CanEvaluateJoinedProjectionOnClient`). Any later operator that reads the rows is refused. Each value has a member of its own (`_cd<N>`): under one shared
  member, two branches of a conditional read the last value bound. The reader is strict (`refusesUnresolvedLeaves`), so a value it can't find in a document
  goes to the driver (`Native`) or is refused (`NativeOnly`). A count of a list inside a bare computed value is computed by the server, so only if the query
  runs natively (`allowSizes`).
  By convention, a member that matches a constructor parameter by name holds its argument: `ConstructedRowMembers` gives the `new Row(o.Name)` its members before
  navigation expansion, and it is then translated as an anonymous type is, also inside another object (`new { R = new Row(o.Name) }`). `Tuple.Create` and a tuple's
  constructor are the same. Only for a type that a set operation takes, of which an operator reads a member, or that is inside another object,
  and whose every constructor in the query matches. Rows that are taken whole (`OrderBy(r => r)`, `r == other`, `GroupBy(x => x.R)`, `g.Max()`) aren't marked, because the type decides how they
  compare, nor for a last `Select` over a `Distinct`, which the shaper evaluates. After a set operation the driver can translate some queries only without the members
  (`Select(r => r.Year).Max()`, a `Where` that the native translator refuses), so a query with a `Select` or a join there is compiled as `NativeOnly` first, and as it was written if
  that is refused (`MongoQueryCompilationContext.TryRewrittenFirst`). Without the fallback, the second time only gives a better refusal.
  A member of any other row that a constructor makes (`Select(o => new Row(o.Name)).Distinct()`) isn't known to be the argument, whatever its name, so an operator
  that reads one is refused (`MongoGrouping.HasConstructedRows`, #400), as it is over a join. In a last `Select` the shaper constructs the object and reads the member.
  No document has such a member, nor one of an object that a method or a conditional gives: never look for an element with its name (`IsMemberOfDocument`),
  which is another value of the entity. A constructor's parameter and the member must have the same type (`MatchMember`).
  A row compared with null is a constant where a `Select` gave it (`ConstructedRowNullCheckRemover`, before navigation expansion). After a left join it can be missing, and
  after expansion that isn't visible any more: don't conclude there from a `NewExpression` that there is a row. `LeftJoinedRowNullChecks` (#552) keeps it: before the expansion
  it marks each scalar argument of the row of the inner side with the key of the document, and after it `y == null` is a test of that key, and a row in the result is null
  without a document. Every other mark is replaced by its value, so a query without such a test sends the MQL that it would send without the marks. A copy
  (`new { y.Id, y.Name }`) is never null, so it gets a mark of its own. Where the document isn't known (a row without a scalar, or one that went through a `Distinct`), the test is refused.
  A class without an `Equals` of its own is compared by its members in a `Distinct` or a set operation, also inside another object, where .NET compares references.
  A `Distinct` that a later `Distinct`, `Max` or `Min` makes redundant is left out before navigation expansion (`RedundantDistinctRemover`), with only `Select` and
  `Where` in between, unless one of their lambdas can tell equal rows apart (a `decimal` or `double` as text, a member of a `DateTimeOffset`). Only where the
  query would be refused with it: the members of a tuple row, for one, are translated over a `Distinct` but not over a projection.
  Over the rows of a projected `Distinct`, a `GroupBy` with a `Select` or a set operation over projections, the shaper builds each row and evaluates the
  selector over it (`TryEvaluateSelectOverProjectedRows`), only if the rows hold nothing but values.
  `RowNullPropagatingEvaluator` first gives it the nulls of the server (#593): `x.Name.Length` of a null `Name` is null, or throws `InvalidOperationException` if its type
  can't be null, instead of a `NullReferenceException`. A node is changed only if one of its operands was (`IsChanged`), so what has no null in it is answered as by .NET.
  A constructor, a delegate and a method that isn't a function of the framework (`IsFunction`) get their arguments with their own types. The `.Value` of a null number
  or date throws, but `(int?)x.Score.Value` is null, as on the server.
- **The mixed reader reads a computed scalar leaf whole** (`IsClientComputedLeaf`, `TryBindClientComputedLeaf`);
  operand-by-operand binding makes every operand read as the last one bound. Ambiguous member-less construction arguments
  are recorded in `AliasedConstructionMembers` and the mixed reader declines them loudly.
  `NullPropagatingEvaluator` evaluates it with the server's nulls: it reads every value as a nullable and passes a null on through each operator, member and call, so
  that `new Row(o.Name, (int?)o.Customer.Since.Year)` gives what the same value gives in an anonymous type, also if the customer or an owned object is missing (#545).
  Only a computation with an explicit `.Value` of a null throws, and a null that is left for a type that can't be null. A value of the root document is read with its own type.
- **`Math.Max`, `Min` and `Sign` of a value whose reference or owned object isn't there are null (#588)**, as every other function is, although `$max`/`$min` skip a null and `Sign`'s `$switch`
  orders it below 0: `RenderNullPropagatingMath` tests for the object, not for the value, so a required value that only its document lacks still goes to the operator. Only an owned
  or complex object's own path and a `_lookup_` alias are objects that can be missing: `N.Rank` of a row constructed by an earlier `Select` isn't. A non-nullable group key
  over one throws (`IsNullForMathOfOptionalObject`).
- **A ternary over constructions is read whole only if its type's class map reads each member by name**
  (`IsMisreadWholeValueLeaf`, called by every binder staging a ternary/coalesce leaf; `Id` maps to `_id`, so
  `new P { Id = ... }` would throw FormatException). Otherwise only the test is staged and the shaper evaluates the
  ternary (`TryCollectClientConditionalBranches`). Branch reads are staged as `_cr<N>` and the read side takes each alias
  from the staged read (`TryGetClientConditionalReadAlias`), never the member path. `HasClientConditionalProjectionLeaf`
  declines set ops, value-reading operators and `Distinct`.
- **Client-only bodies over the whole entity** (client method on it, a combinator around one, or a construction with a
  whole-entity operand) fetch whole documents (`HasClientWrappedWholeEntityShaper`, so set ops decline). Binder and shaper
  gate both call `NativeClientWholeEntityShape`; at least one whole-entity operand is required (`new[] { x.Id }` must not
  match).
- **A whole entity cast to another reference type** (`x => (object)x`, which EF adds for `FindAsync(Type, ...)`; also `(Derived)x`,
  `x as Derived`) is translated as the entity, and the cast is applied to each row (`TranslateSelectCore`, `IsCastEntityShaper`), but only when
  nothing except an operator that does not read the rows (`IsProjectedValueFreeOperator`: paging, `First`, `Count`) follows it. EF adds no Include when another operator (`Distinct`, a set operation) does, so the
  entities would lack their owned data and saving one would erase it. This is decided before the `Select` is translated
  (`_selectorsReadByAnOperator`): declining at the later operator leaves the fallback with a shaper that cannot read its rows.
- **Positional containers of scalars** (`new[] { x.A, x.B }`) are `_ctorArg<N>` leaves read by index
  (`HasPositionalCtorProjectionShaper`); both sides peel the boxing `Convert` with
  `NativeProjectionBinder.UnwrapContainerElementBoxing`. A whole-entity element never takes this path
  (`IsScalarPositionalConstruction`). Containers are an opt-in of `TryGetProjectionMembers` (`allowContainerElements`,
  plain-`Select` callers only); never widen `allowPositionalConstructorArguments`, which `GroupBy`/`SelectMany` result
  selectors share. `new List<T> { ... }` is not a container.
- **An element `Select` over a root-declared owned collection** (`e.Kids.Select(k => k.W).ToList()`) is staged as the
  collection's whole array (`TryMatchOwnedArraySelectLeaf`, the one predicate both sides call), as a wrapped member, as a bare body
  (`Select(r => r.Kids.Select(k => k.W).ToList())`: staged under the array's document path, read back through the bare alias override, like a
  bare `r => r.Kids`) and beside the whole root (`new { r, Ws = ... }`: the array leaf's sibling-readability check admits a `$$ROOT` leaf; a late
  fallback that strips the projection then reads the whole documents with the mixed reader (`ReadsWholeRootLeafFromStrippedDocuments`), which reads
  that leaf as the document itself; one predicate, `MongoElementRefExpression.IsWholeRootDocument`). The lambda must be self-contained
  (`IsSelfContainedLambda`); a captured value is admitted and read per execution, as in an element leaf's selector. A lambda reading the outer entity crashes shaper build in every mode (pre-existing). What the shaper does
  with the elements depends on the selector, classified by the same `NativeReferencedElementMatcher.ClassifySelector` as an element
  leaf's (#32; owned and navigation members of the element are `Other`, and so is a read of an OWNED element's primary-key or
  ownership-FK property, which is synthesized, not stored: `IsOwnedTypeKey` gives it element name ""):
  - **`ScalarMembersOnly` reads the stored values and builds no owned entity (#121)**, in every query mode and for every tracking
    behavior. The binding visitor (`TryBindOwnedElementStoredSelect`) binds an `OwnedElementStoredSelectExpression`, which holds the
    array (the leaf's projection binding on the native projection route; the navigation's `ObjectArrayProjectionExpression` on every other
    route whose shaper the provider builds: the mixed fallback shaper, a client-wrapped whole entity) and the selector, and NO owned
    entity shaper. That is load-bearing: EF's materializer injector (`InjectStructuralTypeMaterializers`) throws "owned entity without a
    corresponding owner" for a tracking query that projects an owned shaper without its owner, before any provider code runs. The DOM and
    mixed shapers lower the node to `ToList(Select(Cast<BsonDocument>(<array> ?? new BsonArray()), e => <body>))`, each `k.P` read from
    the stored element through `P`'s serializer (`BuildOwnedElementStoredSelect`). So nothing is resolved against or added to the change
    tracker: `new { r.Name, Ws = ... }` is no longer refused under `TrackAll`, and beside its owner (`new { r, Ws = ... }`) the owner and its
    owned graph are tracked as usual while `Ws` is the stored values, not the tracked owner's unsaved change. A property getter or
    constructor of the element type is not run, and a stored element missing a member the selector does not read is not an error (one it
    reads and requires still throws). `ProjectionAnalyzer` keeps the node off the driver's push-down (`ExecuteProjectedQuery`), as it did
    the collection shaper it replaces, so no route returns a driver-built value for it.
  - **`Other`** (the element itself, a method taking it, a nested owned member) is re-applied over the materialized owned entities, under
    `TrackAll` the owner's tracked instances with their unsaved changes (EF Core's identity resolution); without the owner a tracking query
    is still refused by EF.
  - **The streaming shaper evaluates a `ScalarMembersOnly` Select in place, tracked or not**
    (`StreamedCollectionSubstituter.TryStreamOwnedElementStoredSelect`, `MongoElementSelectorRewriter`): no element (nor its nested owned
    types) is constructed, and the lambda runs inside the driver's batch deserialization. So it must be side-effect free: member reads,
    operators, conditionals, anonymous types, `string`/`Math`/`Nullable<T>` methods, and a captured value, read per execution from the
    cursor's query context (`ReadQueryParametersPerExecution`, as every element selector), only; a lambda the rewriter declines
    (`k.W.ToString()`, a user method), or an array also read whole in the same projection (an element of the cursor is read once), leaves the
    query to the DOM shaper, which still reads the stored values. Once the streaming shaper is chosen the pipeline is narrowed to the scalars
    the lambda reads (`MongoSelectDefinition.TryNarrowArrayProjection`, factory rebuilt); the pruning above never drops a scalar otherwise.
- **`Mql.Field(p, "element", serializer)` resolves like a mapped field** (`TryResolveMqlField`, shared by Where, OrderBy,
  Select, aggregate selectors) by STORED element name. The serializer argument is ignored (can't be inspected at compile
  time), so a converter/non-default representation or a CLR-type mismatch declines.
- **A nested construction that is not all plain top-level fields is flattened** into the enclosing projection
  (`FlattenNestedConstructions`): each member becomes a leaf aliased by its LAST name; an all-plain nest stays a
  sub-document leaf. Two members sharing a last name collide in `seenAliases` and decline.
  - The name of a flattened object is no alias, so it can be that of a leaf: in `new { A = new { B = new { x.N }, M = x.N + 1 }, B = new { K = x.N + 2 } }` the alias `B` is
    `A.B`. So whatever finds a member of the row looks it up by its path, `MongoProjection.MemberPath`: an operator after a `Distinct` (`FindDistinctKeyPart`) or a set operation
    (`MongoProjectedAliasScope`), whose operands must have the same path for an alias, and the shaper. By the last name alone it reads another object's value.
  - A non-nullable member that is read from an optional reference (`new { P = new { o.Customer!.Rank } }`) is refused there (`MembersOfOptionalReference`): nothing in the object
    says that the reference is missing.
  - No operator after a projected `Distinct` resolves a member against the entity: `r.Address.City` is that of the row's `Address`, whatever the query put there.
- **Mixed-projection alias agreement.** An array/owned-nav projection leaf's alias must equal the navigation's document
  path, or a fallback silently returns an empty collection. A member NAMED differently, or an element renamed with
  `HasElementName`, takes the path as alias plus a `DocumentPath` alias override. The same rule applies to a dotted scalar
  beside an array or owned-reference leaf; a path that equals/prefixes/extends another alias declines (`ProjectionPathsCollide`).
  - **An owned reference is a leaf bare, nested, repeated and as a sole constructor argument (#218)** (`TryGetOwnedReferenceNavigationLeaf`). Its alias is always its
    document path (`Address.Geo`), which is where the shaper reads an owned entity; a repeated one shares the first's projection. A bare owned collection takes its path the same way.
  - Alias overrides are looked up by a member's last name, so two flattened constructions may use one name only for one alias; otherwise the selector declines (`TryFinish`).
  - A leaf inside a projected owned reference is `MongoProjection.InsideProjectedDocument`: it stays staged, because the read side resolves its alias,
    but is not rendered, because the server rejects `Address` together with `Address.Geo`.
  - Any read by alias must accept a dotted one (`BsonBinding.TryGetAliasValue`): a literal-key lookup silently reads null.
- **An owned entity result is a projection, never the root document** (#224). `VisitNativeShapedQuery` finds the result's entity type by CLR type, which
  also finds an owned type that the model uses once, so it excludes owned types.
- **The key of an owned entity is rewritten before translation** (`OwnedKeyRewritingVisitor`, #256), because its document doesn't store it. `Reload` and
  `GetDatabaseValues` of an owned entity query by that key.
  - For an owned reference it is the owner's key, and a comparison also tests that the reference is there: the owner of a missing one has the same key,
    and EF would take it for an entity whose values are all null. A key compared with a null parameter throws: matching null needs a second
    condition, on which the server can't use the index on the key. The constant null works.
  - A value compared with the key becomes a runtime parameter of the key's own type, because EF compares a `Guid` or `ObjectId` key as `object`.
  - `SelectMany(o => o.Lines).Where([owner key and position])` becomes a read of `o.Lines.ElementAt(position - 1)`. Positions start at 1, and saving renumbers them.
    The collection may be below an owned reference (`o.Shipping.Lines`) or inside an element, `SelectMany(..).SelectMany(l => l.Parts)`: every list needs its
    own position (#446).
  - The key of an entity below an element (`l.Product.LineId`) is a copy of the element's, so it is a position too. Whether a reference below an element is
    there is tested with `o.Lines.Skip(position - 1).Take(1).Any(l => l.Product != null)`, because the translator can't compare an owned object of an item with null.
  - A converted member of an array item is a leaf only in a `new object[] { .. }`, which is what `GetDatabaseValues` projects, and is read through its
    property. `Distinct` and set operations decline it (`MongoArrayItemExpression.IsReadThroughProperty`), because their output loses the property.
    Those over an item of a group (`g.OrderBy(..).First().Code`) keep it (`NativeGroupByBinder.ValuePropertyOf`, `StoredField`), as do the other operators.
  - Anything else, such as an element without its position, is still refused (`UnstoredOwnedKeyRefusal`). The key of a type that is owned in several places
    has another name for each owner, so the refusal looks only at the mappings that have a property with the name that is read.
- **A constant or captured value beside no property** (a branch of `?:` or `??`) is sent as its type is stored by default
  (`MongoValueRenderer.SerializeByType`), so a converted property beside it must decline (`AllFieldsDefaultSerialized`). A `char` is a number there, but the
  operand of a string operator is text (`CharAsString`). Beside a character of a string, a constant or captured one is
  sent as text (`StoreCharsAlike`, `TryStoreCharsAlike` for a set operation). Beside a stored `char` the value is text in some rows and a number in others
  (`MixesCharForms`): it can be projected, but not sorted, grouped, deduplicated or compared.
- **Owned-entity equality** (`p.Home == x`, `Visits.Contains(x)`) is a per-property conjunction over every CLR-mapped
  non-shadow property (driver-LINQ's rewrite), not a sub-document match; `ElementParam` (not `SelfParam`, which enables
  root-entity arms wrong inside `$elemMatch`) marks the element operand. Parameter comparands over all-nullable
  properties, owned == owned, TPH-owned and outer-scoped operands decline.

## Conventions and traps

- **Layering:** Query never calls `IMongoCollection<>.Aggregate` (Storage executes via `MongoClientWrapper.Execute`),
  never instantiates serializers (`BsonSerializerFactory`), and only reads metadata. The lowerer is BSON-free. Bulk writes
  cross to Storage as behavior (`MongoBulkPlan` delegates), not data.
- **Adding a native operator:** slot-style needs `NativeSlotPopulator.PopulateNativeSlots` and
  `IsNativeRepresentableSlotOperator`; a `Translate*`-override operator needs the override and
  `IsNativeRepresentableSlotOperator`. QMTEV's `TranslateWhere/OrderBy/ThenBy/Skip/Take` are deliberately inert
  (`=> null`); routing them through the switch double-populates slots.
- **Paging:** MongoDB rejects `{$limit: 0}`, so `Build` rewrites it to an always-false `$match`; negative values throw.
  Normalization covers top level, `$unionWith` and `$lookup` sub-pipelines (an element leaf's parameterized `Take`).
- **One discriminator test for `OfType<T>`, `x is T` and `x.GetType() ==/!= typeof(T)`**
  (`MongoDiscriminatorPredicate.TryBuild`): values go through the discriminator property's serializer, and an abstract type
  contributes no value (its `null` in `$in` would match a document with no discriminator). A `GetType()` test against a
  type outside the hierarchy folds to false (EF-202: driver-LINQ answers every row). It tests the root row or either side of a
  join (`pathPrefix`), never an array element.
- **A cast entity compared with a value** (`(a as Dog) == dog`, `!=`, `Equals`, `dogs.Contains(a as Dog)`, #320) compares the type as well as the key:
  `DowncastEqualityRewriter` writes it as `a is Dog && a == dog || !(a is Dog) && dog == null` before parameters are extracted, so in every mode, and again
  after navigation expansion, for query filters and casts from an earlier `Select`, where whether the value is null is a parameter of its own. It leaves alone
  `(a as Dog) == null` (a type test, `TryTranslateDowncastNullCheck`), a comparison of two rows, and `(Dog)a == dog`, for which .NET throws.
  A value of a wider type is read as the cast type first (`animal as Dog`, null for a cat), and the items of a list too, so the value's own type counts.
  In the driver fallback `v.Animal is Dog` reads the model's discriminators (`VisitTypeBinary`): the driver asks its own registry for a joined row's, which depends on what
  ran before in the process. So run a test of a reference alone, in a new process.
  - **A reference** (`v.Animal == dog`, `animals.Contains(v.Animal)`) is compared by key with a captured entity of any type of the hierarchy (`IsOfHierarchy`). For
    `(Dog)v.Animal == dog` the type is tested too (`TryTranslateDocumentCast`): .NET throws for a cat, which equals no dog here. The same cast on the row itself
    (`(Dog)a == dog`) is refused, unless the predicate also reads a reference. `(v.Animal as Puppy) is Dog` tests both types (`TryTranslateTypeIsOfCast`).
  - What the client evaluates in a final `Select` compares instances, so it is false for a captured entity (#613). So an entity's key is compared on the server
    also when it has a converter (`MongoBinaryExpression.ComparesEntityKey`), unlike other converted values (`ComparesUnlikeClient`).
  - A captured entity whose key is null is still an entity, so it isn't equal to a missing reference, whose key also reads as null: a list leaves it out, and a
    single one is compared with `MinKey`, which no document has as its key (`MongoParameterExpression.IsEntityKey`). A null property of an owned object is a value.
  - After a `SelectMany` a reference is a join without a navigation (`TryTranslateJoinFromUnwoundRows`), which has to narrow its `$lookup` to a derived type itself.
- **Members of a derived type resolve on the type the row is narrowed to** (`MemberOwnerType.Narrow`): by the parameter's own type
  after `OfType<TDerived>`, or by the cast in `((Derived)e).Member` / `(e as Derived).Member`. Always narrow before `FindProperty` /
  `FindNavigation`: resolving on the base type finds nothing, and a join built without its navigation is an inner join that loses rows.
  - A row of another type has no such element, so a read through a cast counts as optional (`CrossesOptionalHop`): `<` and `<=` need the
    null-safe form, or `$lt` matches the missing value.
  - Sibling types can store different properties under one element name (`MemberOwnerType.SharesElementWithSibling`). A cast member then
    reads `{ $cond: [<is type>, "$Element", null] }`; navigations and owned data keyed on such an element decline. An `Include` is
    safe, because its fix-up skips rows of other types. Code that resolves a selector to a bare path must check
    `MemberOwnerType.ReadsSiblingElementThroughCast`.
- **The bridge refuses to strip a join whose inner side is filtered** (`GuardAgainstDiscardedInnerFilter`): the `$lookup` that replaces the join
  has no place for the filter. A filter carried natively is refused earlier, by `LookupExpression.IsJoinWithNativeOnlyInnerFilter`; this guard
  covers a filter that could not be carried, such as one on a narrowed reference.
- **TPH `$lookup` to a derived type must narrow by discriminator** (in `LookupExpression`'s constructor). The kind
  `LookupPipelineKind.DiscriminatorNarrowed` is write-once; native for a reference (`LookupExpression.IsNarrowedReference`, when the type
  test is the join inner's only filter) and for a collection. A collection lookup with only that stage holds the whole navigation, so
  everything that reads an array reads it (#378). A filtered, paged or nested Include of a derived type has the same kind, so ask
  `HasStagesAfterNarrowing`, not the kind or `HasPipeline`, whether an array is the whole navigation.
- **A widening cast is dropped, so a decimal calculation can reach the server as one of whole numbers** (#271): `$divide` and `$avg` then answer a
  double, and so does a sum or product that overflows a long. Pass the operand of decimal arithmetic, and of a `$sum` or `$avg` with a decimal
  result, through `ExactDecimal`. Don't convert a cast that is only projected, compared or sorted by.
- **An integer quotient has to be a whole number on the server** (#278): `$divide` answers a double, exact only up to 2^53, and one double turns the
  long arithmetic it is part of into that of doubles (and `$bitAnd` refuses it). So `IntegerDivide` ends in `$toLong`, which truncates, and `LongDivide`
  (a `long` or `ulong` result) also divides as Decimal128, of operands made long first: `$toDecimal` keeps 15 digits of a double, which is how another
  client can have stored a long. A quotient cast to `double` keeps its `$toDouble` (`HoldsIntegerQuotient`): longs that differ can be the same double,
  which `Distinct` and `GroupBy` must see, and `ExecuteUpdate` must store a double. Other widening casts are dropped, so an alias read as a `double` may
  hold a long and is rounded (`BsonBinding.CreateRoundingSerializer`). An intermediate that overflows a long fails the query.
- **Primitive collections, dictionaries and composite-key `Contains` are query-dialect only**, except `arrayField.Contains(item)`
  (`MongoArrayContainsExpression`), which also has an aggregation form `{$in: [item, {$ifNull: [<array>, []]}]}` (negation wraps `$not`).
  The `$ifNull` matters: `$in` over a missing array is a server error, and a NULL complex element reads every member as missing (#40).
  - The item is a constant or a query parameter of exactly the element type, serialized through the array's ELEMENT serializer. A
    converted or whole-collection-serialized array declines.
  - Outside a complex element scope the item must be unable to be null, because the query dialect's `{f: null}` also matches a missing
    field. Any other item (null, a string or nullable parameter, a member) is a `MongoArrayAnyExpression.Contains`, see below.
  - Inside one (always the aggregation dialect, `ScopeField` NullSafe) `$in: [null, array]` is exactly `list.Contains(null)`, so
    null-capable items are translated.
  - `Any()`/`Count()`/`Length` over a primitive-collection PROPERTY reuse the owned size forms
    (`TryResolvePrimitiveCollectionPath`); a missing/null array counts as empty.
  - A string-keyed dictionary entry is the sub-field `<dict>.<key>` (`MongoDictionaryEntryExpression`, serialized by the
    dictionary's VALUE serializer, hence `MongoParameterExpression.ExplicitSerializer`); `ContainsKey` is `$exists`. Only a
    constant, dotted-path-addressable key (not empty, no `.`, no leading `$`, no NUL). The aggregation dialect
    deliberately has no arm: a bare `$lt` over a possibly-missing key answers true there.
  - `entities.Contains(e)` over a composite key is a per-entity `$or` of `_id.<Key>` conjunctions
    (`MongoCompositeKeyInExpression`), never an order-sensitive `_id: {$in: [docs]}`; a parameter list is built per
    execution (`CompositeKeyClauses`). An empty list emits one always-false clause (`$or: []`/`$nor: []` are server errors).
- **Operators composed on an array field (#214)** live in `MongoExpressionTranslator.Arrays.cs`, over a primitive or an owned collection alike.
  - **Nodes.** `MongoArrayExpression` is a stored array, or a list from the query (`Values`), plus a list of steps (`MongoArrayOperation`); `MongoArrayItemExpression`
    is one item (index, `First`, `Last`), optionally a member path inside it; `MongoArrayAggregateExpression` is `$size`/`$max`/`$min`/`$sum`/`$avg`;
    `MongoArrayAnyExpression` is `Any`/`All`/`Contains`. `MongoCurrentElementExpression` is the element itself (`n` in `n => n > 1`), so an element
    translator over scalars has `ElementValueParam`/`ElementValue` set and resolves no member of the enclosing type.
  - **An item that does not exist is null**, exactly like a missing field: `$ifNull` around `$arrayElemAt`, relational operators null-guarded, and
    negation the exact complement. A missing/null array is empty. An `OrDefault` form puts `default(T)` in the `$ifNull` instead
    (`MongoArrayItemExpression.DefaultValue`). A negative index would count from the end on the server, so a non-constant one is guarded.
  - **A constant index into an array of scalars compared with a value is `{ "Nums.1": { $eq: v } }`**, which an index can serve. Never use the dotted
    form for a member of a document (`"Addresses.0.City"` also matches a field named `0`), and never read it as `$arrayElemAt: ["$Addresses.City", 0]`:
    `"$Addresses.City"` drops the elements that have no `City`, which shifts the rest. It is `$let` over the element.
  - **`TakeWhile` and `SkipWhile` cut the array at the first element the predicate isn't true for** (`RenderWhile`: `$indexOfArray` over a `$map` of
    `$not`, then `$slice`), so they need an order. `DefaultIfEmpty` holds its item as `Second`; an array of documents has no default to put there.
  - **A `HasBsonRepresentation` on a collection has no effect on its items**, so `StoredSerialization.HasDefaultKeySerialization` ignores it. A `byte[]` is binary
    data, not an array: its items can't be read, and the refusal says so (`QueryLimitations.ByteArrayItems`). Its `Length` is `$binarySize` (`MongoStringLengthExpression`, #297); `ByteArrayLengthRewriter` makes `Count()`, `LongCount()` and `Any()` a `Length`, also the `Any()` that EF Core makes of `Length > 0`, but not in the pre-filter of a vector search, which is taken out before.
    The bridge refuses the length in every query that falls back (`QueryLimitations.ByteArrayLength`): the driver's `$size` matches no binary value. A `byte[]` that is stored
    as a binary vector declines (`ReadsBinaryVector`), because its bytes have a header.
  - **`{ Tags: null }` also matches an array that has a null item** (#302), so a null check of an array whose items can be null gets `$type: "array"` beside it
    (`ArrayEqualityOperators`), for a parameter in each execution (`TryMakeArrayEquality`). Don't use `$expr` for it: no index, no dictionary entries, and
    `$elemMatch` can't have it. The filter of a vector search has neither `$type` nor `$expr`, so it keeps the plain form. The bridge compares a computed
    value, but only for a stored member (`WholeArrayIsNull`): `Mql.IsMissing` takes nothing else. `list.Contains(x.Tags)` with a null in the
    list has the same problem inside `$in` (#510): `ArrayMembershipOperators` keeps the `$in`, for the index, and takes out the arrays that aren't among the other
    values. For a parameter that is decided in each execution (`TryMakeArrayMembership`); `new[] { a, b }` with parameters is an `$or` of equalities.
  - **`{ Nested: [] }` also matches `[[]]`** (#586): where the items can be arrays (`HasArrayItems`), any value can be that of an item, so every comparison
    gets `$not: { $elemMatch: { $eq: value } }` beside it, which is exact because no array holds itself. In a list one value can be an item of another, but not of one
    that is nested as deeply, so `Contains` is an `$or` or `$nor` with a filter for each depth, built in each execution (`TryMakeNestedArrayMembership`). All of this goes by the type
    that is stored (`StoredTypeOf`), which a converter can make an array. The bridge doesn't do it.
  - **Values are serialized by the array's ITEM serializer** (`TranslateElementValue`), and relational operators, `Max` and `Min` need
    `IsServerOrdered`: a `Guid`, `TimeSpan` or `DateTimeOffset` does not sort as in .NET.
  - **A `DateTimeOffset` in an array is compared by its instant** (`MongoInstantExpression`, #324), like a property. The range over the elements goes in an `$elemMatch`
    of its own (`NarrowByInstantRange`), because only that can use an index; it always matches at least what the exact test does, so both can be negated.
    As a key (`InstantKeys`) the server compares the instant, and the first stored value goes on: `MongoGroupKeyValuesStage` puts it back into the `_id` of a `$group`, so
    nothing that reads a key has to know; the set operations keep the first row, and a `$lookup` tests the range of the millisecond, which can use an index, before the exact instant (`ComparesInstants`; not for an `Include`, because
    EF Core compares the offsets of keys when it connects entities). A value that isn't stored as the document counts as it is stored (`RenderInstantKeyAt`): old data, or a converted property whose
    converter isn't known after an earlier stage.
    Sorting, `Max` and `Min` stay by the stored value, wrong only within a millisecond: an exact order can't use an index (the owner's decision, in `BREAKING-CHANGES.md`).
  - **Owned types are value objects wherever they can be, like complex types** (owner's rule, #407): `Distinct` and the set operators compare contents, also
    where LINQ to objects compares instances or a relational provider includes the key. A synthesized key never counts; a key property the user declared
    does, unless it isn't stored (an `int` that takes the place of the position, `IsOwnedTypeKey`). Never compare the stored documents: an unmapped element, their order, or missing instead
    of null would count (`RenderSetOperand` rebuilds each one from its mapped members). A required property stays missing or null as stored, because the two are read differently.
    After it, whether a member was stored can't be asked (`MongoArrayElementInfo.IsRebuilt`, `Mql.Exists`).
  - **A `Distinct` whose rows hold whole owned objects** (#252; `Select(o => new { o.Title, o.Address }).Distinct()`, a DTO, the elements of a `SelectMany`) is moved
    ahead of its `Select` after navigation expansion (`OwnedDistinctRewriter`): `DistinctBy(s).Where(p of s).Select(f of s)`. `MongoDistinctOp.By` groups by the values
    that `s` reads and keeps the first document of each group, so whatever follows is an operator over an ordinary entity query and needs no arm of its own.
    - Every operator with a lambda over the rows must be composed with `s` or refused there (`VisitMethodCall`). One left on top of the `Select` finds the members of
      the rows by name in the entity below it, and answers with other values. Joins and `SelectMany` are refused.
    - `GroupBy` groups the documents by the key composed with `s`, and `GroupReader` composes the lambdas that read elements of `g` (`g.Max(r => r.City)`) in the operators over
      the groups. An element selector of `s` in its place gives wrong rows: navigation expansion applies those, so `TranslateGroupBy` ignores one that is still there.
      What it can't compose is refused in every mode. After a `Concat` of `Select`s, what it composes but the binder declines can still fall back.
    - `A.Select(s).Concat(B.Select(s))` with the same `s` is `A.Concat(B).Select(s)`, and `Union` has a `DistinctBy(s)` in between. Other selectors, `Intersect`
      and `Except` stay as they are written, and decline: `HoldsAnEntity`, `HasArrayProjectionLeaf`.
    - The elements of two `SelectMany`s over the same owned list are combined while the rows are still unwound documents, all of one form: a `MongoConcatOp` among
      the `UnwindOps` (`HaveSameUnwoundRows`), not a `SetOperation`. So what follows reads them as unwound rows. The `$unwind` of each operand has to write
      the element's position too, if the element is the result (`AppendUnwindStages`, `wholeElementPath`).
    - `s` is bound in a scratch `MongoQueryExpression` to find the values (`TryGetDistinctValues`). One that the client would change afterwards declines.
    - Navigation expansion leaves out the includes of an entity's or owned object's own owned types where it doesn't recognize the object after a `Distinct`; the
      rewriter adds them wherever the result reads a whole one (`IncludeAdder`). Without them the result holds nulls.
    - A filter or sort on a navigation makes the rows a join's. If `s` reads only the entity the query started with, `Select(ti => ti.Outer)` goes in first. Refused: values
      of a joined entity, and paging deferred past the joins.
    - Composing with `s` leaves operators over lists that would be loaded, with their includes. `ReadSimplifier` turns one whose result is a value (`Lines.Count`,
      `Lines.First().Sku`) into one over the stored list. One that gives an item, or something that holds one, keeps its includes, which load what the item owns.
    - The fallback would return null for the objects, so such a query never falls back, nor does one with a `MongoConcatOp` (`HasDistinctOfOwnedValues`).
  - **`Distinct` and the set operators have no order**, so nothing positional composes after them (`MongoArrayExpression.IsOrdered`); a sort restores one.
  - **A set operator compares stored forms**, an embedded object by its mapped members, so both arrays must be stored alike (`AreStoredAlike`). A list from the query is
    serialized with the stored array's item serializer, so translate the stored side first.
  - **A list from the query can also be the source (#215)**: `ints.Count(i => i > x.Rank)`, `new[] { 1, x.Rank }.Max()`, `ints[x.Rank]`
    (`IsList`, `TranslateRootList`). Its items are serialized as their type's default, or as the stored array's items are when it is combined with
    one (`ints.Union(x.Nums)`; the `listElement` argument). `list.Contains(x.Field)` keeps its `$in` arms, which an index can serve;
    `TranslateListContains` takes only what they decline.
  - **A literal array that is an operator's only operand is wrapped**: `{ $max: [[a, b]] }`, since the server reads `[a, b]` there as the list of
    operands (`RenderSoleOperand`).
  - **`StartsWith`/`EndsWith`/`Contains` with a term that is a field, computed, or read from an array** (`list.Any(p => x.Name.StartsWith(p))`) is
    `$indexOfCP`, with a null on either side matching nothing (#408). The guard is a `$cond`: `$and` may evaluate every operand, and the server
    rejects a null one. Ignoring case declines: `$toLower` only folds ASCII.
  - **`string.FirstOrDefault()` is a `char` that the server holds as a string**, but a `char` in an array is stored as a number (`IsCharAsString`). A
    list item or `Contains` item of that kind declines. `Select(t => t.FirstOrDefault())` gives an array of strings (`CharAsString`), which can be
    counted, projected and searched for a constant. Cast to `char?` it is null for a null string (`IsNullable`, #406), and without the cast `'\0'`.
  - **A null list parameter is empty in a set operator, but equals no array.** An array expression itself is never null.
  - **`array == list` is `{ "Nums": { $eq: [..] } }`** for a stored array and a list of values, which an index can serve; anything else compares in `$expr`.
    Not for an empty list, which a missing array equals.
  - **An array of an optional reference that isn't there is empty** (`o.Customer.Nums.Count(..)` is 0, `Any` is false), as a collection subquery is
    in relational providers, so `CreateValueProjection` (#244) leaves these nodes alone. An item of it is null, and a non-nullable read of that throws.
  - **A property with an empty element name is not stored** (`IsStored`): the translator declines the synthesized key of an owned element instead of reading
    a field `""`. The driver-LINQ fallback would do just that, so the fallback gate refuses it
    (`UnstoredOwnedKeyRefusal`, called by `ThrowIfDriverLinqMisreads`). A `Select` inside a projection reads materialized elements and is left alone.
  - **The projection side binds such a leaf whole** (`NativeProjectionBinder.ReadsArrayValue` and the matching arm of
    `MongoProjectionBindingExpressionVisitor.Visit`): the element lambda has no client form over the projected value.
  - The vectorSearch pre-filter language has neither `$elemMatch` nor `$expr`, so `NativeVectorSearchBinder` declines a filter that reads an array value,
    and `IsVectorSearchFilter` keeps `Contains` of a value that can be null as `{ field: value }`.
- **A member read through an interface** (`((ISoftDelete)e).IsDeleted`, #283) becomes a read of the member that implements it (`InterfaceMemberRewriter`), before
  nav-expansion and again after it, which adds the query filters. An explicit implementation is left as it is, and declines.
- **Spec scalar functions.**
  - `.Value` of a nullable is the nullable itself, for a stored value (`TryResolveMember`), an alias (`TryResolveFlattenedAlias`) and a computed one (`TranslateOperand`, #566):
    a filter leaves a null out. Where it is read back, `ClassifyNonNullableValueRead` has to see every null that can get there, a constant and a variable too, or it is read as 0.
  - `x.Flag.Value` of a `bool?` as a condition is `x.Flag == true`, and its negation `x.Flag == false` (`TryGetNullableBoolRead`): a null, for which C# throws,
    satisfies neither. A negation of more than that (`!(x.Flag.Value && y)`) is an ordinary one, so it holds for a null.
  - `|`, `&` and `^` over `bool?` have three values (`TranslateLiftedBoolLogical`): `$or`/`$and` would read a null as false, and answer false where .NET answers null.
  - `captured.Contains(x.Name)`, `StartsWith` and `EndsWith` take the text from the query and the term from the row. `EndsWith` with a term from the row
    compares the end of the text (`$substrCP`), because `$indexOfCP` doesn't find an empty term there.
  - A checked cast to a type with no server conversion (`checked((byte)x.Level)`) is dropped: a value that fits keeps its number, and .NET throws for any other. An unchecked
    one wraps, and declines.
  - `x.Sent.UtcDateTime` beside a `DateTime` of unspecified kind reads that as UTC (`TranslateUtcComparand`). A result can't show this on a machine whose
    local time is UTC, so a unit test covers it.
  - Integer and enum `&`/`|`/`^`/`~` are `$bitAnd`/`$bitOr`/`$bitXor`/`$bitNot` (server 6.3+), in filters, sort and group keys and `Select` leaves
    (`MongoExpressionTranslator.Bitwise.cs`). An enum stored by its default serializer is its number, so the casts C# puts around the operands
    are dropped (`IsBitwiseShape`, shared with the projection binder); `HasFlag` is `(value & flag) == flag`, with `flag ?? false` for a
    flag that can be null (a nullable column read through `.Value` too): `null == null` would match, and a separate null check cannot be negated. `uint`/`ulong` and enums of them decline (the server's results are signed), as does `~` of a byte or short enum, whose int result does not fit the enum. A
    converted enum declines (`AllFieldsDefaultSerialized`), and the bridge then throws an error that names the property.
  - `(field & mask) ==/!= (mask | 0 | part of mask)` renders as `$bitsAllSet`/`$bitsAllClear` (`TryRenderBitTest`), which every supported server
    has, so flag tests must keep that form. `!=` is `$not` of it, never `$bitsAnySet`: null and missing must match (C#'s lifted `!=`). A parameter
    mask is a placeholder for the whole operator document, because a negative mask is written as bit positions and a null one has no form.
  - `MapBitwiseOperator` is separate from `MapArithmeticOperator` (shared with `SelectMany`). Boolean `^` declines.

## Testing

- **MQL shape cannot prove a query went native**; use `MongoQueryProvider.NativeOnly` (`MONGODB_EF_QUERY_PROVIDER=NativeOnly`
  flips every spec and functional context; `MONGODB_EF_NATIVE_ONLY=1` is an alias).
- For result-affecting native shapes, write a `[Theory]` comparing native results to an in-memory LINQ oracle over
  ragged/missing/null/empty data (`NativeOwnedCollectionAllTests`, `NativeModeAssert`).
- MQL baselines are regenerated (see SpecificationTests `AGENTS.md`). Tests: `tests/…UnitTests/Query/` (native in
  `NativeTranslation/`), `tests/…FunctionalTests/Query/`; filter `FullyQualifiedName~Query`.
