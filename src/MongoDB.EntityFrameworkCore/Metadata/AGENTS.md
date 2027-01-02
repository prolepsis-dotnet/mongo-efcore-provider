---
area: Metadata, attributes & conventions
scope: ["src/MongoDB.EntityFrameworkCore/Metadata/**"]
reviewer-agent: metadata-reviewer
adjacent-areas: [Extensions, Storage, Query, Serializers, ValueGeneration]
---

# Metadata — AGENTS.md

The `Mongo:` annotation registry (`MongoAnnotationNames`), attribute conventions, and the conventions that produce
annotations (assembled in `Conventions/MongoConventionSetBuilder.cs`). Runtime *use* of annotations belongs to
Query/Storage/Serializers/ValueGeneration; fluent entry points to `Extensions/`.

## Invariants

- **Annotation keys are serialized into compiled models** — add new keys, never rename or duplicate; never use a
  `Mongo:` string literal outside `MongoAnnotationNames`.
- **Configuration source precedence is Fluent > Data annotation > Convention.** Attribute conventions pass
  `fromDataAnnotation: true`, convention-set values `false`; reversing lets annotations override fluent config.
- **Discriminator element name**: `MongoDiscriminatorNamingConvention` forces `_t` unless the user set one
  explicitly (explicit must win). It is load-bearing for stored data (`BREAKING-CHANGES.md`).
- **Unsupported-attribute conventions record, not no-op** (`[BsonDefaultValue]`, `[BsonDictionaryOptions]`,
  `[BsonExtraElements]`, ... go under `Mongo:NotSupportedAttributes` so `MongoModelValidator` fails clearly).
  Removing one silently lets the attribute through.
- **Owned-collection ordinal keys**: `PrimaryKeyDiscoveryConvention` synthesizes an ordinal `Id`; a user who
  configures a PK there takes over that responsibility.
- **The key of an owned type follows its foreign key** (#342): EF Core gives the ownership a placeholder foreign key first and the
  real one when the owner's key or a foreign key property (`Line.OrderId`) is found, so `OwnedTypeKeyConvention` makes the key again when
  the model is finalized. A key left on the placeholder is 0 for every owner: the second owned entity loaded is dropped, and the next
  save erases it. Do not do this earlier: a type can be owned for a part of model building only (`OwnedTypeDemotion`), and changing its
  key in that time made a required relationship optional. An owned type with a collection of its own (`DbSet`) keeps its `_id` key. The
  foreign keys it touches are pinned, or EF Core would look for better ones afterwards and could take the user's own `Item.LineOrderId`.
- **A relationship to a type that is embedded in more than one place is refused** (#427): `HasOne` finds the named embedding
  (`A.Main#Item`) and leaves it owned without an owner. Don't repair that by registering the type for the user: EF Core then drops the
  foreign key, delete behavior and required setting of the relationship without a word. `MongoRelationshipDiscoveryConvention` leaves
  such a navigation alone, so that a later `Entity<Item>()` still works, and `MongoModelValidator` says what to do.
- **`HasMany`/`HasOne` that leaves the type embedded only warns** (#461, `RelationshipToEmbeddedTypeIgnored`): `HasMany(a => a.Items).WithOne()`
  keeps the ownership, and such models can have embedded data, so they are not refused. The sign is a navigation with the configuration
  source `Explicit` whose ownership is still from a convention. The join type of a many-to-many relationship doesn't count.
- **`AutoInclude(false)` on an owned navigation throws by default** (#759, `OwnedNavigationNotAutoIncluded`, `TryWithExplicit` in
  `UseMongoDB`): an entity loaded without it, changed and saved, would erase the stored data. Don't try to leave such a navigation out of
  the update on `IsLoaded`: it is right after a query, but also false for a loaded reference that was set to null and for entities that
  were added or attached. `IgnoreAutoIncludes()` still loads owned navigations.
- **`Mongo:StoredOwnedTypeKey` marks a foreign key property (`Line.OrderId`, shadow `SeatRow`) that became part of an owned key
  that way.** Key properties of an owned type have the element name `""` and are not stored; a marked one is stored under its own
  name, as before #342, because indexes in the database and queries use it (a unique index on a field that is no longer written
  breaks inserts). Entities get its value from the owner, queries read the stored one. Only a key chosen by convention has marks. A
  key part is under `_id` only if `IsCompositeKeyPart()`, which a marked one is not.
- **Complex properties reuse `Mongo:ElementName`** (no new key); read it only through
  `MongoStructuralMemberExtensions.GetElementName(IReadOnlyComplexProperty)`. Naming conventions implement
  `IComplexPropertyAddedConvention` and set the name through the builder (`propertyBuilder.HasAnnotation(...,
  fromDataAnnotation: true)` for the attribute conventions, NEVER `Metadata.SetAnnotation`, which replaces a higher-source
  name when EF lifts a derived type's complex property to its base) at their own configuration source, so explicit
  configuration wins. `MongoModelValidator` recurses into complex types (nested, collections): element-name rules (an
  empty/whitespace name is rejected on a complex PROPERTY, kept as "not stored" on a leaf), the unsupported-attribute
  checks (same code path and messages as entity/owned types), unusable complex collection CLR types (`T[]`,
  no parameterless constructor), and it REJECTS encryption annotations and concurrency tokens inside complex types
  (neither the QE schema generator nor the update filter walks them, so they would be silently ignored: plaintext / lost
  updates). `[Column(TypeName=...)]` on a complex property raises `ColumnAttributeWithTypeUsed` (ComplexPropertyEventData).
- **Write annotations only in conventions/builders** (mutable during model building, immutable on `IModel`/
  `IRuntimeModel`).
- A new BSON attribute needs a convention here and serializer support; a new annotation usually needs a builder
  method in `Extensions/`.
