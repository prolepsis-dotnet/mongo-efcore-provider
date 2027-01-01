# Complex types

EF Core complex types map value objects that have no identity of their own (an address, a geo point, a money amount)
as part of an entity. The MongoDB provider stores a complex property as an embedded subdocument, and a complex
collection as an array of subdocuments, inside the entity's document.

Complex types are different from owned entity types (`OwnsOne`/`OwnsMany`), which the provider also stores as
embedded documents: owned types are entity types with a (hidden) key and identity; complex types are compared and
tracked as values.

## Mapping

```c#
public class Customer
{
    public ObjectId Id { get; set; }
    public string Name { get; set; } = null!;
    public Address Home { get; set; } = null!;
    public GeoPoint Pin { get; set; }               // struct complex type
    public Address? Billing { get; set; }           // optional: EF10 only
    public List<Address> PastAddresses { get; set; } = []; // complex collection: EF10 only
}

public class Address
{
    public string City { get; set; } = null!;
    public string? Street { get; set; }
    public GeoPoint Location { get; set; }          // nested complex type
}

public struct GeoPoint
{
    public double Lat { get; set; }
    public double Lon { get; set; }
}

modelBuilder.Entity<Customer>(e =>
{
    e.ComplexProperty(c => c.Home, a => a.ComplexProperty(x => x.Location));
    e.ComplexProperty(c => c.Pin);
    e.ComplexProperty(c => c.Billing, a => a.ComplexProperty(x => x.Location)); // EF10
    e.ComplexCollection(c => c.PastAddresses, a => a.ComplexProperty(x => x.Location)); // EF10
});
```

- `[ComplexType]` on the CLR type maps it by convention wherever it is used.
- Nested complex properties must be configured explicitly (`a.ComplexProperty(x => x.Location)`) when the outer one is
  configured with `ComplexProperty`; they are not discovered by convention.
- Element names: the CLR name by default; `CamelCaseElementNameConvention` camel-cases complex properties and their
  members; `[BsonElement("...")]` and `[Column("...")]` on a complex property or a member override it, as does the
  `Mongo:ElementName` annotation. There is no fluent `HasElementName` for complex properties or their members (it exists
  only on entity and owned-type property builders); set the annotation instead:

  ```c#
  e.ComplexProperty(c => c.Home, a =>
  {
      a.HasPropertyAnnotation(MongoAnnotationNames.ElementName, "home");             // the complex property
      a.Property(x => x.City).HasAnnotation(MongoAnnotationNames.ElementName, "c"); // a member
      // or: a.Property(x => x.City).Metadata.SetElementName("c");
  });
  ```

  Precedence, as for entity properties: an explicit name (the annotation) wins over an attribute, which wins over a
  convention (camel case), also when EF moves a complex property configured on a derived type to its base type. With both
  `[BsonElement]` and `[Column]` on one member, `[BsonElement]`'s name is used (for scalars too).
  `[BsonIgnore]` and `[BsonRequired]` are honored. `BsonRepresentation` and value converters on members work as they do
  for entity properties. `[Column(TypeName = ...)]` on a complex property raises the same `ColumnAttributeWithTypeUsed`
  error as on a property (suppress the event to ignore the type name).
- The same CLR type may be used at several places with different element names; each place is configured independently.

### Complex collection CLR types (EF10)

Measured end to end (save, read, replace, in-place change, an element predicate, `ExecuteUpdate`):

| Declared type | Model | Read and save | Queries | `ExecuteUpdate`/`ExecuteDelete` over the elements |
|---|---|---|---|---|
| `List<T>`, `IList<T>` | yes | yes | yes | yes |
| `ObservableCollection<T>`, `Collection<T>` | yes | yes | yes | refused (the bulk path cannot read a null array as empty for these types) |
| a class deriving from `List<T>` | yes | yes | yes | refused (same reason) |
| `T[]` | read (queries with `AsNoTracking`, projections); EF Core cannot snapshot an array, so `SaveChanges` and tracking queries fail inside EF Core ("Collection was of a fixed size"); bulk operators over it are refused | | | |
| `ReadOnlyCollection<T>`, other types without a public parameterless constructor | rejected by the provider's model validation (EF Core accepts them but cannot read or save them) | | | |
| `ICollection<T>`, `IReadOnlyList<T>`, `IReadOnlyCollection<T>`, `IEnumerable<T>`, `HashSet<T>` | rejected by EF Core (does not implement `IList<T>`) | | | |

EF10 also rejects collections of struct complex types ("complex value type collections are not supported").

### Per-version support

| Feature | EF8 | EF9 | EF10 |
|---|---|---|---|
| Class complex property | yes | yes | yes |
| Struct complex property | yes | yes | yes |
| Nested complex properties | yes | yes | yes |
| Optional (nullable) complex property | no (EF rejects it: call `IsRequired()`) | no (same) | yes |
| Complex collection (`ComplexCollection`) | no (API absent) | no (API absent) | yes |
| `ExecuteUpdate`/`ExecuteDelete` | no bulk operations on EF8 | yes | yes |

### Model validation

The model validator rejects, with an `InvalidOperationException` or `NotSupportedException` naming the member:

- two members of one document level mapped to the same element name, including a complex property and a scalar or owned
  navigation, and a collision produced by `CamelCaseElementNameConvention` (`Home` and a property `home`);
- an element name that starts with `$` or contains `.`;
- **encryption** (Queryable Encryption or client-side field level encryption) annotations on a complex property or on any
  member of a complex type: encryption is not supported inside complex types. Map the value as a property of an entity
  type or an owned entity type to encrypt it;
- a **concurrency token or row version** on a member of a complex type. Put the token on the entity: it guards the whole
  document, including its complex properties;
- an empty or whitespace element name on a complex property (a complex value is always stored). On a member of a complex
  type an empty name means "not stored", as for an entity property;
- the BSON attributes the provider does not support (`[BsonDefaultValue]`, `[BsonIgnoreIfNull]`, `[BsonIgnoreIfDefault]`,
  `[BsonSerializer]`, `[BsonExtraElements]`, `[BsonGuidRepresentation]`, `[BsonTimeSpanOptions]`,
  `[BsonDictionaryOptions]` on a member; `[BsonDiscriminator]`, `[BsonKnownTypes]`, `[BsonNoId]`, `[BsonSerializer]`,
  `[BsonMemberMapAttributeUsage]` on the class; `[BsonConstructor]`, `[BsonFactoryMethod]`), at any depth, with the same
  `NotSupportedException` as for entity and owned types;
- a complex collection whose CLR type EF Core cannot read or save (`ReadOnlyCollection<T>`, a type without a public parameterless constructor; see the table above).

## Stored shape

```json
{
  "_id": ObjectId("..."),
  "Name": "Ann",
  "Home": { "City": "Oslo", "Street": null, "Location": { "Lat": 59.9, "Lon": 10.7 } },
  "Pin": { "Lat": 1.0, "Lon": 2.0 },
  "Billing": null,
  "PastAddresses": [ { "City": "Bergen", "Street": "Bryggen", "Location": { "Lat": 60.4, "Lon": 5.3 } } ]
}
```

- Members are read by element name: element order does not matter and unmapped elements are ignored.
- A null optional complex property is stored as BSON `null`. When reading, `null` and a missing element both read as
  `null`; `{}` reads as an instance whose members follow the rules below.
- A **required** complex property whose element is missing or BSON `null` throws when the entity (or the value) is
  read ("... is missing/null for required complex property ..."); it never reads as `null` or a default struct. This holds
  even when every member of the complex type is nullable (a missing element is not read as an instance with `null`
  members).
- A missing or `null` **required complex collection** reads as an empty collection. EF10 can store a `null` element in a
  complex collection; it reads back as `null`.
- Members inside a complex value follow the same rules as entity properties: a missing required member throws, a
  missing nullable member reads `null`.

Documents written by provider versions before complex type support do not contain the complex property's element
(those versions silently did not write it; see `BREAKING-CHANGES.md`). Reading such a document now throws for a required
complex property, including one whose members are all nullable, which earlier versions read as an instance with `null`
members. On EF10, make the property optional if that suits the model. On any version, backfill the element before reading
(for example `db.customers.updateMany({ Home: { $exists: false } }, { $set: { Home: {} } })` with the stored element
name; nullable members of `{}` then read `null`, and a required member still throws), or keep `Ignore(c => c.Home)` until
the data is migrated.

## Saving and change tracking

- Inserts write every complex property.
- When any member of a complex property changes (at any depth), the **whole top-level complex property** is rewritten
  with `$set`; unchanged complex properties are not written. Concurrent changes to different members of the **same**
  complex property from two contexts are therefore last-writer-wins for that property; changes to different complex
  properties, or to scalar properties, do not overwrite each other.
- A complex collection is rewritten as a whole when any element or member changes.
- `SaveChanges` rejects `null` for a required complex property (and, from EF10 on, a required complex collection), and saves
  nothing.
- Replacing a complex value with an equal value is not a change.

## Queries

Complex-type queries are translated by the provider. A query that can't be translated throws.

Supported:

- predicates, ordering and grouping keys over members at any depth (`c.Home.City == "Oslo"`, `OrderBy(c => c.Home.Location.Lat)`,
  `GroupBy(c => c.Home.City)`), aggregates over members (`Max(c => c.Pin.Lat)`), and set operations over member projections;
- projections of members and of whole complex values (`Select(c => c.Home)`, `new { c.Name, c.Home }`, nested values,
  complex collections), and materialization of entities holding complex properties, tracked or not;
- `== null` / `!= null` on an optional single complex property (EF10; not on a complex collection, see below), and
  equality between a complex value and `null`, an instance
  (constant, captured or constructed inline) or another stored complex value of the same CLR type. Equality is
  **member-wise** (it compares every mapped member, recursing into nested values) and follows C# null propagation;
- joins, `Include` and TPH queries over entities that have complex properties;
- complex collections (EF10): `Any`, `All`, `Count`, `Count(predicate)`, `LongCount`, ordering by a count, count projections,
  `Contains`/`!Contains` of a complex value (member-wise), nested and correlated element predicates. Inside an element
  predicate a `null` element reads every member as `null` (and a non-nullable `bool` member as `false`);
- element-member projections (`Select(l => l.X)`, also beside a count), indexers, `ElementAt`, `First(predicate).Member` and
  `Select(l => l.X).Contains(v)` over complex collections;
- members reached through a join or a reference navigation, and join keys through a complex property, also in an anonymous key
  (both sides must be stored alike);
- members declared only on a derived type, after `OfType`;
- constructor, record, `Tuple.Create` and member-initialized projections of whole complex values, also beside other values
  (`new Holder(x.Home, x.Name)`, `new P(x.Home, x.Work)`, `new Dto { A = x.Home }`).

Not supported (each fails with a clear exception, never wrong rows):

- A whole complex value as the operand of `Distinct`, `Union`, `Concat`, `Intersect`, `Except`, `Contains`, `Cast`, `Join`,
  `Min`/`Max`/`Sum`/`Average` without a selector, `DefaultIfEmpty`, or of
  `Select`/`Where`/`OrderBy` written after a paging operator over such a projection ("... cannot be the operand of '<Op>'
  ..."; on EF8/EF9 EF itself rejects `DefaultIfEmpty` first). Projections holding whole complex values allow `Take`, `Skip`,
  `First`/`Single`/`Last`(`OrDefault`) without a predicate, `ElementAt`(`OrDefault`), `Count`, `LongCount` and `Any`. Use member projections instead.
- `GroupBy` in which a whole complex value takes part (as the key, part of the key, or read off the grouped elements).
  Grouping by a member is supported.
- `Sum`/`Max`/`Min`/`Average` over the members of complex collection elements.
- A **complex collection compared with `null`** (`c.PastAddresses == null`, `!= null`) in a filter or a sort key:
  `{PastAddresses: null}` also matches an array that contains a `null` element (and, for a required collection, a missing or
  `null` array, which reads as empty). Use `!c.PastAddresses.Any()` or `c.PastAddresses.Count == 0` (a
  null, missing or empty array all count as empty). To tell `null` from empty for an optional collection, compare in a final
  `Select`, which the client evaluates.

## Bulk operations (`ExecuteUpdate` / `ExecuteDelete`, EF9+)

- Setters: a member of a complex property at any depth through required complex properties (`SetProperty(c => c.Home.City, "x")`),
  with a constant or a value computed from the row; a whole complex property or complex collection set to a client value
  (written as `SaveChanges` would write it).
- Refused setters: a member under an optional complex property (set the whole optional property instead); a whole complex
  value read from the row; `null` for a required complex property; a member of a complex collection element; a value
  computed from the row for a member stored with a `BsonRepresentation`; setting both a complex property and one of its
  members in the same operation.
- Filters over complex members are supported (relational comparisons over converted or represented members are refused,
  as for entity properties, except for a number stored as a string). Whole-value equality compares member by member, as in a query.
- Filters over complex collection elements are restricted to forms that are known to select the same rows as a query:
  `==`/`!=` between a member and a non-null value, a non-nullable `bool` member and its negation, `list.Contains(member)` over a list that
  cannot hold `null`, and `&&`/`||`/`!` over those, under `Any`/`All`/`Count`/`LongCount`/`Where`/`Skip`/`Take` over a
  required collection typed `List<T>`/`IList<T>`. Anything else is refused before anything is written.
- Bulk operations bypass concurrency tokens, as for every entity.

## Known limitations

- A required complex value or collection projected THROUGH an optional complex property (`Select(r => r.Optional!.Nested)`)
  reads `null` when the optional parent is null or missing, as EF's null propagation expects. The projection reads only the
  nested element, so it cannot tell a missing parent from a present parent whose required child is missing: for a
  malformed document such as `{Optional: {}}` the projection reads `null` (a required collection too, not empty) where a
  whole-entity read throws.
- There is no fluent `HasElementName` for complex properties or their members; use the annotation spellings above.
- A required complex property whose element is missing throws on read even when all its members are nullable (see
  Stored shape).
- A positive `Any` over a complex collection is evaluated in an aggregation element scope, so it cannot use an index on
  the array's members (owned collections use `$elemMatch`).
- `collection == null` / `!= null` is refused in a filter (see above), so a defensive `Addresses != null && Addresses.Count > 0`
  guard fails with a message; use `.Any()` or `Count` instead.

## Design time

The compiled model (`dotnet ef dbcontext optimize`) supports complex properties: nested, struct, renamed, and (EF10)
complex collections. Element names are carried in the generated model. Migrations are not supported by the provider.
