# DateOnly as a document identity and as a DCB tag value

Analysis only, 2026-12-17. No code was changed. Read against:

| Repo | Commit |
|------|--------|
| marten | `origin/master` ea1ab7d1d |
| polecat | `origin/main` 3b6108a |
| fisher | `origin/main` 8980450 |
| jasperfx | `origin/main` b9eaa186 |
| weasel | `origin/master` 25c9f0c |
| wolverine | `origin/main` cd50f1345 |

A throwaway probe (net10.0, Npgsql 11.0.0, Microsoft.Data.SqlClient 7.1.2, Microsoft.Data.Sqlite 10.0.15, no database)
is in the session scratchpad under `dateonly/`.

## Findings first

1. **The canonical text form is the real blocker, not the column types.** `TagValueStringifier.Stringify`
   (`jasperfx:src/JasperFx.Events/Tags/TagValueStringifier.cs:38-44`) formats any `IFormattable` with
   `ToString(null, InvariantCulture)`. For `DateOnly` that is **`12/17/2026`**, not `2026-12-17`. Every DCB version
   key (`mt_dcb_tag_version`, `pc_dcb_tag_version`, `fi_dcb_tag_version`) is that text. The set-based SQL halves
   render the native column as text: Postgres `value::text` gives `2026-12-17` under the default DateStyle, SQL Server
   `CONVERT(varchar, date)` gives `2026-12-17`, and Fisher binds DateOnly as ISO text. Without a fix, the .NET key and
   the SQL key would never match, and the DCB concurrency check would silently stop detecting conflicts. The fix is a
   `DateOnly => ToString("yyyy-MM-dd", InvariantCulture)` arm ahead of the `IFormattable` arm. That is safe now,
   because no DateOnly key can exist in any database yet: every store refuses the type (marten#6331, polecat#1237,
   fisher#776).
2. **`yyyy-MM-dd` alone is not enough; the culture must be pinned as well.** The probe under `ar-SA` gives
   `d.ToString("yyyy-MM-dd")` = `1448-07-08` (Hijri calendar) and under `th-TH` gives `2569-12-17` (Buddhist calendar).
   Plain `ToString()` gives `17.12.2026` (de-DE) or `1405/9/26` (fa-IR). Every text path has to use
   `ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)` and `DateOnly.ParseExact(s, "yyyy-MM-dd", InvariantCulture)`.
   `DateOnly.TryParse("2026-12-17")` under fa-IR returns 2648-03-07.
3. **There is a latent culture bug for the existing numeric tags.** Under `fa-IR`, `(-42).ToString()` is
   `"‎−42"`, under `sv-SE` it is `"−42"`, and under `ar-SA` it is `"؜-42"`. Marten writes
   int/long/short tags with culture `ToString()` in the quick-append arrays
   (`marten:src/Marten/Events/Operations/QuickAppendEventsOperationBase.cs:507`, cast back with `::integer` in
   `QuickAppendEventFunction.cs:108,115`, so the append fails with 22P02) and in the HStore paths
   (`EventTagOperations.cs:211`, `Dcb/HStoreDcbQueryFragment.cs:37,83`). In HStore those strings become DCB keys via
   `StreamDcbTagKeys.cs:52-58` and disagree with `Stringify`'s `-42`. This is independent of DateOnly and is filed as
   its own Marten bug.
4. **Drivers map DateOnly natively.** SqlClient 7.1.2 infers `SqlDbType.Date` from a DateOnly value. Microsoft.Data.Sqlite
   binds it as TEXT `2026-12-17` and reads it back with `GetFieldValue<DateOnly>`. Npgsql 11 has a
   `DateOnlyDateConverter` (DateOnly <-> `date`, resolved at bind time, so `NpgsqlDbType` reads `Unknown` on an unbound
   parameter). Weasel already maps DateOnly to `date` / `date` / `TEXT` (`weasel:src/Weasel.Postgresql/NpgsqlTypeMapping.cs:142`,
   `src/Weasel.SqlServer/SqlServerProvider.cs:39`, `src/Weasel.Sqlite/SqliteProvider.cs:43`,
   `src/Weasel.Core/DbCommandBuilder.cs:155`). The one gap is that `Weasel.Storage.StorageColumnType` has no `Date`
   member (`weasel:src/Weasel.Storage/StorageColumnType.cs`).
5. **Ordering is good everywhere.** Native `date` sorts chronologically in Postgres and SQL Server. ISO text sorts
   chronologically under ordinal or "C" collation for years 0001-9999, which covers Marten HStore paging
   (`MartenDatabase.TagValues.cs:136`) and Fisher TEXT columns. A `Prefix` of `2026-12` selects a month.

## 1. Current state per store

### Where types are limited

| | Tags | Ids |
|---|---|---|
| Marten | `EventGraph.SupportedTagValueTypes` = string, Guid, int, long, short (`src/Marten/Events/EventGraph.TagTypes.cs:28-29`), refused at registration (#6331); `EventTagTable.PostgresqlTypeFor` (`Events/Schema/EventTagTable.cs:85-95`); `BulkEventTags.writeValueAsync` (`Events/BulkEventTags.cs:176-185`) | `DocumentMapping.ValidIdTypes` = int, Guid, long, string (`Schema/DocumentMapping.cs:141`), enforced in the `IdMember` setter (`:338`); `DetermineIdStrategy` throws for anything else (`StoreOptions.Identity.cs:47-87`); closed-shape providers only for those four plus value types (`Internal/ClosedShape/ClosedShapeRegistration.cs:116-150`); a strong-typed wrapper's inner property must be one of `ValidIdTypes` (`Schema/Identity/ValueTypeIdGeneration.cs:177-179`) |
| Polecat | Only at schema build: `EventTagTable.SqlServerTypeFor` (`src/Polecat/Events/Schema/EventTagTable.cs:109-119`); registration-time parity is polecat#1237 | `SupportedIdTypes = ValueTypes.SupportedInnerTypes` = Guid, string, int, long (`Storage/DocumentMapping.cs:32,66-74`, `Storage/ValueTypes.cs:27-28`); id column `SqlTypeForIdentity` falls through to text (`Storage/DocumentTable.DeclaredObjects.cs:375-379`) |
| Fisher | Only at schema build: `EventTagTable.ColumnTypeFor` (`src/Fisher/Events/Schema/EventTagTable.cs:71-85`); parity is fisher#776 | `DocumentMapping.SupportedIdTypes` (`Storage/DocumentMapping.cs:46,294-300`), `StrongTypedId.IsSupportedIdType` (`Storage/StrongTypedId.cs:165`) |
| JasperFx | `TagTypeRegistration.Create/FromUnwrapper` accept any inner type (`src/JasperFx.Events/Tags/TagTypeRegistration.cs:28-61`); `[DcbTag]` members have no type rule (`Tags/DcbTagMembers.cs`) | `DocumentIdentity.ValidIdTypes` (`src/JasperFx/DocumentIdentity.cs:33`); `StrongTypedIdResolver.SupportedInnerTypes` = Guid, string, int, long (`Core/Reflection/StrongTypedIdResolver.cs:81-82`) |

### Tag write, read, query and the concurrency check

**Marten (Postgres).**
- *Rich append:* the value is a parameter (`Operations/InsertEventTagOperation.cs:46-75`).
- *Quick append:* one `varchar[]` per tag type, filled with culture `ToString()` and cast with `::<type>` in
  `mt_quick_append_events` (`QuickAppendEventsOperationBase.cs:507`, `Schema/QuickAppendEventFunction.cs:102,108,115`).
- *HStore:* values are text built with `ToString()` (`EventTagOperations.cs:211`). Queries use
  `hstore(key, ToString())` (`HStoreDcbQueryFragment.cs:37,83`).
- *Bulk COPY:* typed per inner type (`BulkEventTags.cs:176-185`).
- *Read-back* (`IncludeTags`, `IdentityFromTag`): `value::text` is parsed by `EventTagHydrator.parse`
  (`Daemon/Internals/EventTagHydrator.cs:137,207-214`). An unknown type comes back as a string, and the wrapper is
  rebuilt through `StrongTypedIdResolver` (`:189-205`).
- *Tag queries (TagTables mode):* native parameters (`Dcb/TagTablesDcbQueryFragment.cs`).
  `EventQuery.TagValues` compares `lower(value::text)` (`QueryEventStore.cs:514`).
- *Paging* (`FetchTagValuesAsync`): `t.value::text` and `t.value > $1::<type>`. `postgresqlTypeFor` falls back to
  `text` for an unknown type (`Storage/MartenDatabase.TagValues.cs:96,114-116,178-185`), so a date column would
  compare against text and fail.
- *Concurrency check:* `Stringify` keys (`Dcb/DcbTagVersionAssertion.cs:288`, `Dcb/FetchForWritingByTagsHandler.cs:102`,
  `Operations/EventTagOperations.cs:51`, `BulkEventTags.cs:85`) must equal the SQL `t.value::text` keys
  (`Dcb/StreamDcbTagKeys.cs:68,71`).

**Polecat (SQL Server).**
- *Quick append:* binds with `BindTagValue`, whose fallback arm types any unknown value as `String`
  (`Events/Storage/PolecatQuickAppendEventsOperation.cs:505-514`), so a DateOnly would go out as an nvarchar parameter.
- *SQL-side key text:* `TagValueSql.ToSql` renders `CONVERT(varchar(20), col)` (`Events/Dcb/TagValueSql.cs:16-18`).
- *Read-back:* `reader.GetValue(0)` returns `DateTime` for `date`, then goes through
  `Convert.ChangeType(value, SimpleType)` (`Events/Daemon/EventTagHydrator.cs:72,142,165`). That throws for DateOnly,
  and a raw DateOnly tag would come back as a `DateTime`.
- *Paging:* `Stringify(reader.GetValue(0))` would give `12/17/2026 00:00:00` (`Storage/PolecatDatabase.TagValues.cs:74`).
  The `After` keyset uses `TRY_CONVERT(<type>, @after)` (`:119`), which is fine for `date` and ISO text.
- *Concurrency:* `Stringify` keys (`Events/Dcb/DcbTagVersionCapture.cs:62`, `Internal/DocumentSessionBase.cs:276,1558`,
  `Events/Operations/AssignTagWhereOperation.cs:115`).

**Fisher (SQLite).**
- *Write:* tags are bound raw except Guid (`Events/Storage/EventTagWriter.cs:103-104`), so DateOnly would land as ISO
  TEXT.
- *Concurrency keys:* the SQL side is `cast(value as text)` (`Events/Storage/DcbTagVersions.cs:63-64,152`), but the .NET
  side is `Convert.ToString(value, InvariantCulture)` (`:172`), which gives `12/17/2026`. The captured version would
  always read as 0, so the DCB check would be lost.
- *Read-back:* `Convert.ChangeType(stored, simpleType)` (`Events/Daemon/FisherEventTagHydrator.cs:135-137`) throws for
  DateOnly.
- *Paging:* passes text through (`Storage/FisherDatabase.TagValues.cs:80-83`). The `After` keyset is treated as a
  string, and nothing checks that it is an ISO date (`:97-120`).

**JasperFx.** `TagStreamRouting` keys a stream by `Stringify(value)` on a string-identity store
(`Tags/TagStreamRouting.cs:106,132`). The in-memory store keys by `Stringify` as well
(`JasperFx.Events.InMemory/InMemoryDocumentStore.EventStore.cs:383`).

### Ids

- **Marten** is generic over `TId` once the mapping accepts the type:
  - LINQ on `d.id` binds parameters (`Linq/Members/IdMember.cs:59`).
  - `LoadAsync<T>(object)` dispatches by `id.GetType()` (`Internal/Sessions/QuerySession.Load.cs:75-90`), and batched
    `Load<T>(object)` exists (`Services/BatchQuerying/IBatchedQuery.cs:300`).
  - There is no generic `LoadManyAsync` (only string/Guid/int/long, `IQuerySession.cs:388-493`) and no
    `Patch<T>(object)` (`Patching/PatchingExtensions.cs:23-56`). Strong-typed ids already live with those gaps
    (`Query().Where(x => x.Id.IsOneOf(...))`).
  - The upsert argument's NpgsqlDbType comes from Weasel (`Schema/Arguments/UpsertArgument.cs:55`), which gives `Date`.
- **Polecat** would put a DateOnly id in a text column (`DocumentTable.DeclaredObjects.cs:375-379`,
  `Internal/DocumentTableEnsurer.cs:427`) and needs an assigner (`Storage/DocumentMapping.cs:739-755`). Its
  `SqlTypeMap` already knows `date` (`Storage/SqlTypeMap.cs:26`).
- **Fisher** would get a TEXT column, but `IdStorageColumnType` would default to `Long`
  (`Storage/DocumentMapping.cs:903-912`), and `LoadMany` refuses the value (`Storage/SqliteJsonArrays.cs:60`).

## 2. What DateOnly needs

### JasperFx (shared, first in the train)

- **`TagValueStringifier`:** add the `DateOnly` arm (finding 1). This fixes the format of every DCB key and every
  string-identity stream key.
- **A shared tag value codec** (`Format(object)` plus `Parse(string, Type)`, invariant, `yyyy-MM-dd`) to replace the
  four ad-hoc parsers: Marten `EventTagHydrator.parse`, Polecat `wrapperFor`, Fisher `TagInstance` and Fisher
  `KeysetValue`.
- **One list of supported tag inner types** in JasperFx, owned by JasperFx.Events, which the three stores'
  registration checks read (this also closes polecat#1237 and fisher#776 the same way).
- **Strong-typed wrappers:** `StrongTypedIdResolver.SupportedInnerTypes` is used both for identities and for tag
  read-back (`Resolve(..., AnyType)`). Split "may wrap as a tag" from "may wrap as an identity", so that tags can
  accept `BookingDay(DateOnly)` without silently widening Polecat/Fisher identity discovery. Phase 2 then adds
  DateOnly to the identity set and to `DocumentIdentity.ValidIdTypes`. `ValueTypeInfo.ForType(BookingDay)` already
  works (single `Value` property).
- **Event Model:** no format change. `DcbTagDescriptor.SimpleType` carries `"System.DateOnly"` as a string
  (`Descriptors/DcbTagDescriptor.cs:16`), and `EventModelBuilder.Tag(name, typeof(DateOnly))` already works.
  event-model-vue only displays `innerType` (`src/event-model-vue/src/types.ts:634`) and needs nothing.
- **Compliance suites:** a DateOnly tag compliance suite (append, rich, quick, bulk, HStore; query; `IncludeTags`;
  paging; `AssignTagWhere`; the DCB conflict check, including one append under `de-DE` and one under `ar-SA` against
  the same key). For phase 2, a DateOnly-id document suite. Also cover the in-memory store.

### Weasel

- Add **`StorageColumnType.Date`**, plus each dialect's switch: Marten `Internal/Storage/PostgresStorageDialect.cs:74`
  and `ClosedShape/ClosedShapeBulkLoader.cs:297`, Polecat `Storage/SqlServerStorageDialect.cs:108`, Fisher
  `Storage/SqliteStorageDialect.cs:93`.
- Phase 2: an **assigned identification** for DateOnly in `Weasel.Core/Identity` (like `StringIdentification`: never
  generates, refuses `default(DateOnly)`), and an "assigned only" generator in `ValueTypeIdentification` for a DateOnly
  inner value.
- Verify that the table delta turns a `text`->`date` column change into a usable migration, for users who convert an
  ISO-string tag. The column type mappings themselves already exist (finding 4).

### Marten

Phase 1, tags (medium; about 10 sites, all listed in section 1):
- `SupportedTagValueTypes`, `EventTagTable` and `BulkEventTags`.
- Quick append: build the array with the codec and keep `varchar[]` plus `::date` (ISO input is accepted under every
  DateStyle).
- HStore `BuildHstore` and `HStoreDcbQueryFragment`: use the codec instead of `ToString()`.
- `EventTagHydrator`: use `to_char(value,'YYYY-MM-DD')` or the codec's parse.
- `MartenDatabase.TagValues`: render `to_char` instead of `::text`, and give `postgresqlTypeFor` a `date` arm.
- `StreamDcbTagKeys` and `QueryEventStore.cs:514`: replace `value::text` with an expression that does not depend on
  DateStyle.

Phase 2, ids (medium):
- `ValidIdTypes`, `DetermineIdStrategy` (an assigned strategy), a closed-shape provider arm, and the
  `ValueTypeIdGeneration` filter.
- Optional: `LoadManyAsync<T>(IEnumerable<DateOnly>)`.

### Polecat

Phase 1 (medium):
- `SqlServerTypeFor` gets `date`.
- `BindTagValue` gets a `Date` arm.
- `TagValueSql` uses `CONVERT(varchar(10), col, 23)`, an explicit style.
- The hydrator uses `GetFieldValue<DateOnly>` rather than `GetValue` plus `ChangeType`.
- Paging uses the codec.
- Registration check (with polecat#1237).

Phase 2 (medium-large):
- Id column `date`, the assigner, `SupportedInnerTypes`, the ensurer and the batch paths.

### Fisher

Phase 1 (small-medium):
- `ColumnTypeFor` gets `TEXT`.
- `DcbTagVersions.ReadAsync:172` uses the codec.
- The hydrator parses with the codec.
- `KeysetValue` validates ISO.
- Registration check (with fisher#776).

Phase 2 (medium):
- `StoredIdType`/`IdStorageColumnType` (currently a silent `Long` default), `SqliteJsonArrays`, and `StrongTypedId`.

### Wolverine

- **HTTP:** `DateOnly` is already a route type (`src/Http/Wolverine.Http/CodeGen/RouteHandling.cs:36`). It is parsed
  with `TryParse(..., InvariantCulture)` (`CodeGen/SingleValueWrapper.cs:130`), which accepts ISO but also `12/01/2026`
  (December 1). A wrapper such as `BookingDay(DateOnly)` binds through `SingleValueWrapper` (it is `IParsable`). There
  is no `date` route constraint (`:41-51`).
- **`[Entity]` and saga loads:** the Polecat and Fisher `LoadDocumentFrame` call `ValueTypeInfo.ForType(idType)` for
  any id that is not Guid/string/int/long (`src/Persistence/Wolverine.Polecat/Persistence/Sagas/LoadDocumentFrame.cs:29-37`,
  and the same in Wolverine.Fisher). `DateOnly` has six public properties, so codegen throws there. Their batch lists
  (`:13`) need DateOnly too. The Marten frame emits `LoadAsync<T>(id)`, which binds to the `object` overload and works.
  `SagaChain.ValidSagaIdTypes` (`src/Wolverine/Persistence/Sagas/SagaChain.cs:35`) should stay as it is: sagas keyed by
  a date are out of scope.
- **`[DcbTag]` and the Event Model:** no type rule in Wolverine. `EventModelTags.cs:25` passes the inner type through.
- **Scaffold:** it writes only `Guid` ids (`Configuration/EventModeling/Scaffolding/SliceScaffolder.cs:2952`), and a
  DateOnly tag needs no scaffold change.
- **Docs and sample:** HotelManagement's `BookingWeek` text workaround can become a DateOnly week-start tag once phase 1
  ships.

## 3. Semantics and risks

- **Is a date a sensible identity?** As a stream or aggregate identity, no. As a *document* identity it is reasonable
  for one-per-day read models: daily totals, a calendar day's availability, a per-day ledger close. It is most often
  wanted as the identity of a projection grouped by a day tag (`IdentityFromTag<BookingDay>()`), because that
  projection's id type *is* the tag's inner type. So tags without ids leave the most natural use half-done, and that
  argues for phase 2 following phase 1.
- **Multi-tenancy:** nothing new. Conjoined tables already key on (tenant_id, id/value), and "the day, per tenant" is
  the natural shape.
- **Identity map and dirty tracking:** `DateOnly` and record-struct wrappers have value equality (by `DayNumber`), so
  dictionary keys behave. A caller passing a `DateTime` to `LoadAsync(object)` gets the id-type mismatch error, which is
  the right result.
- **Streams:** on a Guid-identity store a DateOnly tag can never key a stream (`TagStreamRouting.cs:106-112` refuses
  it). On a string-identity store, `AsStreamIdentity()` or `ForAggregate` routing *would* key a stream by
  `Stringify(value)`, so the ISO fix must land before any store accepts the type. Archiving and compaction then treat
  that stream like any other string-keyed stream. One stream per day is a hot-spot risk, so docs should steer to tags
  rather than to stream identity.
- **Schema migration:** adding a DateOnly tag type adds a table, and the quick-append function is regenerated, as for
  any new tag type. Converting an existing ISO-string tag (HotelManagement's pattern) to DateOnly changes the column
  type `text`->`date` (Weasel delta, `USING value::date`). Because the canonical text stays ISO, existing
  `*_dcb_tag_version` rows and HStore values keep matching with no data migration. Document ids: new types only; no
  conversion of existing ids is offered.
- **Other temporal types: keep them explicitly out of scope, each with a refusal that suggests DateOnly or string.**
  - `DateTime` has `Kind`, Postgres keeps microseconds against .NET's 100 ns, so a round trip loses equality, and
    `timestamp` vs `timestamptz` is a choice.
  - `DateTimeOffset` values are equal by instant while their text differs by offset, so the DCB keys would disagree.
  - `TimeOnly` has the precision issue and no real identity use.

## 4. Options

| | Scope | JasperFx | Weasel | Marten | Polecat | Fisher | Wolverine |
|---|---|---|---|---|---|---|---|
| **A** | DateOnly tags only | S-M | S | M | M | S-M | S |
| **B** | A, then DateOnly ids | +S (+M tests) | +M | +M | +M-L | +M | +S |
| **C** | Public "value-converted tag" API (text column and a registered converter) | M | - | M | M | M | S |

- **C mostly formalizes today's workaround** (a string tag holding ISO text). It loses native column typing and
  ordering, leaves the canonical form to the user (the exact hazard of finding 1), and still needs everything in A for
  the read-back wrapper. Its useful core, a single invariant codec plus one supported-type list in JasperFx, is worth
  building *inside* A as internal infrastructure, so the next type (for example `decimal` or an enum) is one entry.
- **Train order for every option:** JasperFx (Stringify arm, codec, type lists, compliance suites) -> Weasel
  (`StorageColumnType.Date`; identification in B) -> Marten, Polecat and Fisher (each enrolling the new compliance
  suites) -> Wolverine (load frames, docs, sample).
- **Test plan:**
  - JasperFx compliance suites run across Marten (TagTables and HStore, conjoined and single tenancy), Polecat and
    Fisher.
  - A culture fixture switches `CurrentCulture` and `CurrentUICulture` to `de-DE`, `ar-SA`, `fa-IR` and `th-TH` around
    append, query and read-back, and asserts the stored keys byte for byte.
  - One concurrency test appends under `de-DE` and checks under `ar-SA`.
  - Marten also runs one test with the session `DateStyle` set to `SQL, DMY` to show the SQL side does not depend on it.
  - Wolverine: an HTTP `[Entity]` test with a `{day}` DateOnly route on each store.

**Recommendation: B, phased.** Ship A first: the Stringify arm, the internal codec and one shared type list in
JasperFx, then the tag work in the three stores. Make the culture fixture part of A. Phase 2 (ids) follows in the next
train, driven by `IdentityFromTag` daily projections. Do not ship C as a public API. Separately and now, fix the
existing Marten culture bug for negative numeric tags (finding 3).

## 5. Issues to file

1. **jasperfx (umbrella):** "DateOnly as a DCB tag value and document identity across the Critter Stack". Tracks the
   phases and the train order. Phase 1 covers tags and phase 2 covers ids, with DateTime, DateTimeOffset and TimeOnly
   explicitly out of scope.
2. **jasperfx:** "Canonical yyyy-MM-dd DateOnly tag text, a shared invariant tag value codec, and one supported tag
   type list". Adds the `TagValueStringifier` arm and the codec that replaces the stores' parsers. Splits the tag and
   identity inner types in `StrongTypedIdResolver`, and adds the DateOnly and culture compliance suites.
3. **weasel:** "StorageColumnType.Date and an assigned identification for DateOnly ids". Phase 1 needs the dialect
   column type for tag binds. Phase 2 needs an assigned (never generated) identification for DateOnly and DateOnly-backed
   wrappers.
4. **marten:** "Allow DateOnly DCB tag values (TagTables and HStore) and DateOnly document ids". Phase 1 replaces the
   ~10 culture and `::text` sites with the codec and `to_char`. Phase 2 covers `ValidIdTypes`, the id strategy, the
   closed-shape provider and the strong-typed wrapper filter.
5. **polecat:** "Allow DateOnly DCB tag values and DateOnly document ids". Covers the `date` tag column, the bind arm,
   style-23 key text, `GetFieldValue<DateOnly>` read-back and paging, then the `date` id column and assigner. Builds on
   polecat#1237.
6. **fisher:** "Allow DateOnly DCB tag values and DateOnly document ids". Covers the TEXT ISO tag column, the codec in
   `DcbTagVersions.ReadAsync` (otherwise the DCB check reads every version as 0), read-back and paging, then the TEXT
   id with the correct storage column type. Builds on fisher#776.
7. **wolverine:** "DateOnly entity ids and tags: load frames, HTTP routes, docs and sample". Fixes the Polecat and
   Fisher `LoadDocumentFrame` calls to `ValueTypeInfo.ForType` on a raw DateOnly id and adds `[Entity]` route tests.
   Documents `[DcbTag]` DateOnly and moves HotelManagement off its ISO-string workaround.
8. **marten (bug, independent):** "Quick-append and HStore DCB tag writes format numeric tag values with the current
   culture". Negative int/long/short tags become `−42` or `‎−42` under fa-IR or sv-SE, so the quick append fails
   with 22P02 and HStore keys disagree with `TagValueStringifier`. The fix is to use `Stringify` or the invariant form.
