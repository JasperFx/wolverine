# Event Modeling gap analysis: the JasperFx.Events model and the board-to-spec path against the field

**Date:** 2026-11-27 · **Baseline:** JasperFx 3.15.1 (origin 3.16, no event-modeling diff), Wolverine 7.0.0-rc.1,
Bobcat 1.1.2 · **Companion to:** `SDD-EVENT-MODELING-COMPARISON-2026-11-07.md` (tool-by-tool comparison and
visualization) · **Raw research:** `EVENT-MODEL-GAP-ANALYSIS-2026-11-27-APPENDIX.md` (five passes, as delivered).

**Questions asked:** (1) what do the Event Modeling, Event Storming and spec-driven tools model that the
JasperFx.Events descriptor and fluent interface do not; (2) what prior art exists for modeling and specifying
Dynamic Consistency Boundaries; (3) what in emlang and the Event Modeling platform (Nebulit's EM-Studio at
eventmodelers.ai) would let us transform their model *directly* into Bobcat specifications, and where our path
falls short; (4) which other Event Modeling standards are worth reading or writing.

---

## 0. Headline findings

1. **The model has not moved since 11/7 except for one lane.** `.Emits<T>().OnStream<TAggregate>()` (jasperfx#1203)
   added `EmittedEventStreams`, and `HotspotOrigin` gained `PatternViolation`. The descriptor still carries no
   fields, examples, scenario steps, screens, actors, status, versions, time frames, element prose, or tags beyond
   `DeciderModel`. Every gap named below is confirmed against the code, not the 11/7 notes.
2. **The board-to-spec path reads about half of what the platform exports.** Nebulit's scenario model has
   `context` read models the command decides against, an inline `QUERY` act for state views, list expectations
   (`examples[]` rows, `expectEmptyList`), `contextNote`, `linkedId` resolution through linked copies, storylines
   with `isError` branches, `apiEndpoint` on commands, `generated` fields, and a schema-less `tag: true`. Our
   importer reads none of those, flattens chapter to slice title for `config.json`, refuses board backups without a
   chapter timeline, and matches steps by title. `write-specs` emits only `WhenReceived` acts and `ThenRefusedWith`
   refusals although `WhenPosted`, `WhenReading<T>`, `ThenDocuments`, `Expect.Rows`, `ThenNoReadModel`,
   `ThenValidationFails`, `ThenRefusedWithProblem`, time, tenancy, DCB and `[BobcatTheory]` all exist as targets.
3. **Nebulit's emlang export carries no tests and no field types; it says so.** The `tests:` blocks in our fixtures
   follow the community Emlang Project grammar (v1.0.0 spec, JSON Schema published), not the platform's export.
   The lossless input is the EM Spec JSON (`config.json` / `slice.json`), which is what we should treat as the
   primary format. Our `bobcat-tool.md` wording ("the board's props are intentionally omitted") should say this.
4. **DCB has a notation now, and it is textual.** dcb.events (Waidelich, Pellegrini, Grimshaw; CC BY-SA) publishes an
   experimental notation and a Playground with a JSON model schema: `tag type`, `event { tag … }`, `projection (tag
   …)`, `command { require P(tag) … else reject "msg"; emit … ; scenarios { given/when/then rejected } }`. Its design
   rule is the useful one: **a command never declares its boundary; it declares what it reads, and the query and
   append condition are derived.** The only Event Modeling format with DCB on the board is the tiny Fairway CUE spec.
   Nobody draws tags as lanes on a design board; the Playground's per-tag timeline is a runtime sandbox view.
5. **Our DCB test vocabulary is the strongest in the field; our DCB model vocabulary is the thinnest.** Bobcat's
   `ThenTheConsistencyBoundaryIs`, `ThenAConcurrentEventWould[Not]Conflict`, `Tagged`, `ThenDcbModel` have no peer
   (Axon's fixture cannot name a boundary; Alberto tests the decider over a pre-folded history). The model side is
   one `TypeDescriptor` (`DeciderModel<T>`) plus `NoAggregate()`. ESDM, Fairway, dcb.events and Cratis Screenplay all
   carry more: tags per event, reads per command, tag-parameter bindings, rejection reasons, untagged projections.
6. **Structural concepts present in two or more formats that we lack**: screens/UI as elements, actors/roles as lane
   owners, external *events* (as opposed to external systems), named business rules grouping examples (Gherkin
   `Rule`, Example Mapping), rejection reasons as model members, time/schedule triggers as elements, element
   descriptions, event generation/version, PII and generated flags on fields, clock givens, and the planning overlay
   (slice status, assignee, ticket, milestones). The first five are design-time and testable; the planning overlay
   belongs to Stoat, not the descriptor.
7. **Scenarios are the lowest common denominator across every format and the one thing we never put on the model.**
   Emlang `tests`, EM Spec `specifications[]`, EMN `specification` stages with values, ESDM `feature/scenarios`,
   prooph `scenario.json` expectations (exact/subset), Cratis Screenplay `specification` (clock, caller, readmodel,
   tags), dcb.events `scenarios`, Gherkin. Our internal shape is `EmlangTest(Given, When, Then)` of name-plus-props
   refs. A richer internal scenario model is the single change that makes every reader and the writer better.
8. **Cratis is reading our code.** `Cratis/Screenplay.CritterStack` generates `.play` files "from authorized Marten,
   Wolverine source semantics", pinned to Marten 9.62 and Wolverine 6.64.2, with our IncidentService sample as a
   fixture. Their Screenplay grammar (full EBNF, MIT) is the richest spec DSL surveyed and carries both event-source
   and tag-style scoping, `generation` on events, `@pii`, clock and caller givens.
9. **Standards worth reading, in order**: EM Spec JSON fully (we read it partially), the Emlang Project grammar
   (we are already compatible; prove it with a fixture), prooph's `scenario.json` (executable expectations with
   subset matching), dcb.events Playground JSON (DCB slices with scenarios), then EMN (Axon ecosystem, XML with
   instance values) and ESDM (Golo Roden; DCB kind plus a GWT extension). **Worth writing**: Mermaid `eventmodeling`
   (grammar has `gwt` blocks), EM Spec JSON, and Cucumber Messages from Bobcat results (every Cucumber reporter for
   free). The June 2026 Munich conference agreed to pursue a foundation for shared formats; nothing has shipped.
10. **Corrections to earlier notes**: Sara Pellegrini is now at Particular Software, not AxonIQ; dcb.events is
    maintained by Waidelich, Pellegrini and Grimshaw; the EM-Studio `tag` flag exists only in a build-kit reference
    file (`basics-architecture-element-types.md`), not in the public schema or docs, so one researcher could not
    find it; Kurrent's decoupled `checks` appear in client 1.2 docs, the "v26" attribution is unconfirmed.

---

## 1. Where the model stands today (verified 2026-11-27)

**Descriptor** (`src/JasperFx/Descriptors/EventModeling/`, 23 files): `EventModelSliceDescriptor` with
`Name, TriggerLabel, TriggerType, TriggerKind, TriggeredBy, TriggerOrigin (routes, gRPC, projection, label),
CommandType, HandlerType/HandlerMethod, AdditionalEntryPoints, AggregateTypes, AggregateDeclaration, StartsStream,
DeciderModel, EmittedEvents, EmittedEventStreams, PublishedMessages, ConsumedEvents, ReadsFrom, ProjectionTypes,
ReadModelTypes, ViewProjection, ExternalSystems, Hotspots, Specifications, Domain, Chapter, Origin, Provenance,
ClaimedBy`; computed `Elements`, `Edges`, `PatternViolations`. Model-level `Aggregates` (with `IdentityType`,
`AggregateKind` incl. `BoundaryModel`), `DomainAssignments`, `Hotspots`, computed `Links`. Seven hotspot origins.
Provenance Declared < Specified < Derived < Observed, per role (26 roles).

**Fluent interface**: model-level `InDomain`, `InChapter`, `Hotspot`, `Slice`, `Domain(...)` policies,
`ForAggregate`, `Command`, `Automation` (generic form sets `JobScheduler`), `View`, `Query`, `Translation`,
`Aggregate(kind).IdentifiedBy`; slice-level `TriggeredBy(label|kind|<T>)`, `Pattern`, `Command`, `HandledBy`,
`Against`/`UsesAggregate`, `StartsStream`, `NoAggregate`, `DeciderModel`/`DcbModel`, `ProjectedAs`/`AsSingleStream`/
`AsMultiStream`/`AsDcbModel`, `Emits(.OnStream)`, `Publishes`, `On`/`From`, `Reads`, `Produces`, `Projects`,
`ExternalSystem(name, direction, uri)`, `LinksToSpecification`, `Hotspot`, `ForFlowNotOwnedHere`. Strings or types.

**Derived source** reads `[Emits]`, `[WriteModel]`, `[ReadModel]`, `[DcbModel]`, `[Entity]`, `[DeciderFunction]`,
`[SlicePattern]`, `[Domain]`, return types and side effects; HTTP GET chains become Query slices. There is no
`[Chapter]` attribute. New since 11/7 on the Wolverine side: natural-key `[WriteModel<TKey>]`/`[ReadModel<TKey>]`,
`[WaitForProjection<T>]`, and the event-sourced saga spec vocabulary (GH-5415).

**Import** (`Bobcat.EventModel`): sniffs Emlang YAML, EM Spec `config.json`/`slice.json`, and board backup JSON;
builds `EmlangBoard → ImportedEventModel (CuratedSlice, CuratedScenario)`; writes `Features/{Chapter}/{Slice}.cs`
stubs with only the fields the model names (types inferred from declared spellings or sample values) and one
`EventModelDefinition` per chapter; `AggregateInference` with callouts; additive re-import via Roslyn.
**Dropped on the way to the descriptor**: element fields and identities, notes (actors), event streams (not mapped
to `EmittedEventStreams`), scenario bodies, aggregates list, domain assignments.

**`write-specs`**: one class per slice, one `[Fact]` per board example; `GivenEvents<Stream>`/`GivenEventsOn`/
`GivenEvents` (no stream)/`GivenReadModel<T>`/`GivenNoEventsFor`; **always `WhenReceived`**; `ThenEvents`/
`ThenEventsOn`/`ThenNoEventsOn`/`ThenEmitted`/`ThenStreamIsStartedWithEvents`/`ThenNoEvents`/`ThenReadModel`/
`ThenSingleReadModel`/`ThenNoReadModel`/`ThenRefusedWith(reason, mentioning…)`; literals typed from the stub field;
identities minted with `Guid.CreateVersion7()`; automations get a comment, the trigger is not exercised; re-run
merges new `[Fact]`s only.

---

## 2. Concept coverage: the field against the descriptor and fluent interface

Legend: **Yes** modelled; **Partial** representable only indirectly or only on one rung; **No** absent. "Where"
names the layer that would own it. Sources: EM = Event Modeling canon (eventmodeling.org, Nebulit cheat sheet),
EMS = EM-Studio/EM Spec, PB = prooph board, EMN, ESDM, CS = Cratis Screenplay, ML = Mermaid, EL = Emlang Project,
ES = Event Storming, XM = Example Mapping, GH = Gherkin, DCB = dcb.events/Fairway.

### 2.1 Structural elements

| Concept | Who has it | Ours | Notes |
|---|---|---|---|
| Event, command, read model, projection | all | **Yes** | roles with provenance |
| Slice with pattern (state change / view / automation / translation) | EM, EMS, EMN, CS, PB (by cell content) | **Yes** (+ Query) | EMS `sliceType` is **ignored by the importer** (pattern re-inferred from segmentation) |
| Chapter | EM, EMS, PB (`context`, `sliceOrder`), CS (module → feature) | **Partial** | `Chapter` is a string per slice; no chapter list, order, or description; `config.json` import sets chapter = slice title; no `[Chapter]` attribute |
| Domain / bounded context | EMS (`context`, `modelContext`), PB (`chapter.context`), EMN (category), ESDM, CS (`module`) | **Yes** | declared, never inferred; `DomainAssignments` |
| Swimlane / stream ownership | EM (Conway lanes), EMN aggregate lanes, EMS (`aggregate`, swimlane label) | **Yes** | `AggregateTypes`, `EmittedEventStreams`; import does not map `EventStreams` onto `EmittedEventStreams` |
| Screen / UI / wireframe | EM, EMS (SCREEN, HTML_SCREEN, images, `screenLayouts`), PB (`ui`, HTML wireframes), EMN `view`, ML `ui`, CS `screen`/`form`/`navigation` | **No** | only `TriggerLabel` text + `TriggerKind.Human`; the Wireframe lane is a rendering lane |
| Actor / role / persona | EM actor lanes, EMS `actors[] {authRequired, rolesRequired}`, PB user lanes, EMN trigger lanes, CS `persona`, ESDM `actor`, ES people | **No** | emlang `Actor/Label` prefix is dropped into notes at import |
| External system | ES, EMN, ESDM, CS `system`, EMS `context: EXTERNAL` | **Yes** | `ExternalSystem(name, direction, uri)` |
| External event (foreign fact entering a translation) | EMN `externalEvent`, howarddierking `externalEvent`, EM translation canon | **Partial** | `On<T>()` with `Translation` pattern; no "this event is foreign" marker on the event |
| Automation / processor / policy | all | **Yes** | `Automation` pattern; `TriggerKind.JobScheduler`; trigger label |
| Todo-list read model feeding an automation | EM canon, EMS (`listElement`, READMODEL → AUTOMATION edge) | **Partial** | `Reads<T>()` on an automation slice expresses it; nothing names the list as the automation's work list |
| Time / schedule trigger | BPMN timer, CS `every 15 minutes` / `at 09:00 on Monday`, ESDM PM `timer`; **absent in EM canon** | **Partial** | `TriggerKind.JobScheduler` only; Wolverine's recurring schedules are derivable and not derived; no cron/cadence on the slice |
| Hotspot / open question | ES, EM, EMS, PB, XM question | **Yes** | `Prose` hotspot; plus six computed origins |
| Opportunity, value, pivotal event | ES Big Picture only | **No** | planning-only; no code counterpart; leave out |
| Named business rule grouping examples | GH `Rule`, XM rule card, bobcat#575 (open), PB rule JSON, dcb.events `require … else reject` | **No** | specs attach to a slice, never to a rule |
| Rejection reason as a model member | dcb.events ("the complete set of rejection reasons"), EMS `errorDescription`, EMN `error`, ESDM `rejection.invariant`, CS `then error "…"` | **No** | lives only in spec bodies; scaffold says "guard reasons live in your specifications" |
| Element description / notes / prose | EMS `description` (incl. `## Implementation Guidelines`), `notes[]`, `comments[]`; PB details markdown; CS `documentation` | **No** | only hotspot text |
| Linked copies / shared elements across slices | EMS `linkedTo`/`linkedId`, PB similar-element rule, CS `shows event X` | **Partial** | computed `Links` by type; a type appearing in two slices is the same element; no explicit "shown here, owned there" |
| Dependencies / explicit edges | EMS `dependencies[] {INBOUND|OUTBOUND}`, EMN `messageFlow`, PB auto-connections | **Partial** | `Edges`/`Links` computed from roles; nothing stored; fine for a derived model |
| Element identity / version | CS `generation` + `id "old name"`, EMSL `schemaVersion`, EventCatalog `version` | **No** | `TypeDescriptor` triple only; upcasting lineage not modelled |

### 2.2 Data

| Concept | Who has it | Ours | Notes |
|---|---|---|---|
| Fields on commands/events/read models (name, type, cardinality) | EMS (11 types + `Custom`, `cardinality`, `subfields`), EMN schema, ESDM JSON Schema, CS typed properties, PB shorthand schema, EL `props` (untyped) | **No** on descriptor; **Partial** in import (stub fields) | the 11/7 direction 1; derivable from types on the Derived rung |
| Identity marker | EMS `idAttribute` (several allowed → compound id), CS `identifier`/`key`, ESDM `identifiedBy`, EMN `idSchema` | **Partial** | `AggregateIdentity` role + `IdentifiedBy<T>`; import uses `idAttribute` for minting only |
| Example values | EMS `example` per field (strings), EMN non-exhaustive `value`, EL `props`, PB YAML blocks | **No** on descriptor; **Yes** in generated specs | |
| Field provenance / data trail | EMS `mapping` ("upstream field this one is derived from"), information-completeness rule, Fairway view rules | **No** | needs fields first |
| Compliance / lifecycle flags | EMS `pii`, `generated`, `technicalAttribute`; CS `@pii`/`@sensitive`; EML `IsHashed` | **No** | `generated` matters for spec generation (exclude from `Then` comparison) |
| External schema reference | EMS `schema`, EMN `schema` any format, ESDM inline JSON Schema | **No** | |
| List read models | EMS `listElement`, scenario `examples[]`/`expectEmptyList`, FitNesse query tables | **Partial** | `Expect.Rows`/`ThenDocuments` exist in Bobcat; nothing in the model says a view is a list |

### 2.3 Specification

| Concept | Who has it | Ours (model) | Ours (Bobcat vocabulary) | Ours (`write-specs`) |
|---|---|---|---|---|
| Scenario identity bound to a slice | all | **Yes** (`Specifications[]` identity + resolved types) | `[BobcatFeature]`/`[BobcatSlice]` | yes |
| Scenario body (given/when/then) on the model | EMS, EMN, ESDM, CS, PB, EL, DCB | **No** | n/a | n/a |
| Given prior events, per stream | all | – | `GivenEvents<T>`, `GivenEventsOn<T>`, `GivenNoEventsFor<T>` | yes |
| Given read-model context the command decides against | EMS `context`, CS `given readmodel`, dcb.events `require P(tag)` | – | `GivenContext<T>`, `GivenReadModel<T>` | `GivenReadModel` from a `given` view only; EMS `context` **not read** |
| When command (message) | all | – | `WhenReceived`, `WhenPublished` | yes, always `WhenReceived` |
| When HTTP request | EMS `apiEndpoint`, CS, Wolverine.Http | – | `WhenPosted*`, `WhenPut/Patched/Deleted*` | **never** |
| When query / view read | EMS inline `QUERY`, ESDM read-model `when {query}`, CS `when query`, EM canon ("When the view is requested") | – | `WhenReading<T>`, `WhenReadingRoute<T>` | **not read** (a `when` view is ignored) |
| When time passes / clock | PB `clock`, CS `given clock`/`when clock`, ESDM PM `timer`; EMS puts time in a command field | – | `GivenTheDateIs`, `GivenTheTimeIs`, `WhenTheClockAdvancesBy/To`, `WhenTimePasses`, `WhenScheduledMessagesAreExecuted` | **never** |
| Caller / actor / tenant | CS `given caller`, EMS `actors[].rolesRequired`, Bobcat `ForTenant` | – | `ForTenant`; no caller step | **never** |
| Then events (ordered / any order / on stream / none) | all | – | `ThenEvents`, `ThenEventsInAnyOrder`, `ThenEventsOn`, `ThenNoEvents`, `ThenEmitted`, `ThenStreamIsStartedWithEvents` | yes |
| Then read model (single / partial / rows / none) | all; EMS `examples[]` rows, `expectEmptyList`; PB `match: subset`; CS subset-by-default `exactly` | – | `ThenReadModel`, `ThenSingleReadModel`, `ThenNoReadModel`, `ThenDocuments`, `Expect.Rows/InAnyOrder/Containing/NoneOf/NoItems`, `Expect.Value(...).Ignoring` | single/partial/none only; **rows and empty-list not read** |
| Then rejected with reason | EMS `expectError`+`errorDescription`/`SPEC_ERROR`, EL `x:`, EMN `error`, ESDM `rejection.invariant`, CS `then error`/`denied`, dcb `then rejected "…"` | – | `ThenRefusedWith(reason, mentioning…)`, `ThenRefusedWith<TException>`, `ThenValidationFails`, `ThenRefusedWithProblem`, `ThenCommandRefused`, `ThenNotFound` | `ThenRefusedWith` only |
| Then caused / published messages (automation outcome) | AxonIQ automation tests (`then command`), CS `then invokes`, ESDM PM `emits` | – | `ThenCaused`, `ThenEventuallyCaused`, `ThenMessageSent*`, `ThenMessageScheduled*` | **never** (automations get a comment) |
| Then boundary / concurrency (DCB) | Fairway `fromFuture`, dcb.events scenarios (implicit) | – | `ThenTheConsistencyBoundaryIs`, `ThenAConcurrentEventWould[Not]Conflict`, `Tagged`, `ThenDcbModel`, `WhileActing` | **never** |
| Parameterised examples / outlines | GH `Scenario Outline`, FitNesse decision tables, CS `parameter`/`case`, EMS storylines (loosely) | – | `[BobcatTheory]`, `[BobcatExample(s)]` | **never** |
| Shared setup | GH `Background`, Concordion `before`, FitNesse `reset` | – | fixture base class | per-test only |
| Spec status | GH `@ignore`/`@wip`, Concordion `ExpectedToFail`, EMS `Informational` | **Partial** | `[BobcatSpec(Pending = true)]` → `PendingSpecification` hotspot | not emitted |
| Living-docs result interchange | Cucumber Messages | – | Bobcat JSON results (own schema), CTRF, JUnit, NDJSON, HTML | n/a |

### 2.4 Planning overlay (belongs to Stoat and the consoles, not the descriptor)

Slice status with agent trigger semantics (EMS `Planned` starts a build; PB Draft → Deployed), assignee,
ticket/epic links, features, milestones and Hill Chart (PB), estimates by pattern counting, rework metrics (EMS),
comments and prompts. We hold status as Stoat `slice` nodes and spec evidence; the descriptor is right to stay out.
The one crossover worth keeping in mind is **`Informational`/`Blocked` on a slice → pending spec or hotspot**.

### 2.5 DCB (summarised; detail in §3)

| Concept | dcb.events / Fairway / ESDM / CS / Axon | Ours |
|---|---|---|
| Tag as a semantic reference on an event | `event X { tag a: A }`, Fairway `events.X.tags`, ESDM `identifiedBy`, CS `tag`, Axon `@EventTag`, EMS `tag: true` | **No** on the model; Marten has `RegisterTagType` and tag rules |
| Reads of a command (projection × tag binding) | `require P(tag)`, Fairway `query.items`, ESDM `consults`, Axon `@EventCriteriaBuilder` | **No**; Wolverine derives `EventTagQuery` from strong-typed ids in `Load()` |
| Derived boundary query | notation, Axon, Marten | **No** on the model (`DeciderModel<T>` only) |
| Untagged / global projection | notation `untagged projection`, invoice-number example | **No** |
| Rejection reasons as members | `require … else reject "msg"` | **No** |
| Boundary visualisation | consistency-boundary tables, Playground boxes with OR divider, per-tag timeline lanes | **No** (describe-event-model says "DCB decider") |
| Boundary and race in a spec | Fairway `fromFuture`; **Bobcat** | **Yes**, best in field |

---

## 3. DCB prior art, synthesised

**Who and what.** dcb.events is maintained by Bastian Waidelich, Sara Pellegrini (now at Particular Software) and
Paul Grimshaw. The specification is deliberately storage-level: events carry tags, a query is an OR of items where
each item ANDs its tags and any-ofs its types, and an append condition is `failIfEventsMatch` a query `after` a
position. The modeling vocabulary sits in the Topics pages: **tag** = "a reference to a unique instance of a concept
involved in a domain integrity rule"; **decision model** replaces "aggregate" for the per-interaction fold;
**projection** = `{initialState, handlers, tagFilter}` with `composeProjections` and `buildDecisionModel` returning
`{state, appendCondition}`. Waidelich's "atomic projections" is the same idea: small pure folds per tag, composed
per command. Pellegrini's and Savić's own material (Kill Aggregate series, javapro) uses Event Storming for
discovery and draws no board notation; the three-part write is events + criteria + consistency marker.

**The notation (experimental, Playground JSON schema `model/v10`).** Quoted rule: "a command never declares its own
consistency boundary. The notation states only what a command reads. The Query and Append Condition are derived from
those reads." Each `require P(tag)` contributes one query item (the projection's handled types, the tag bound from
the command parameter). Other keywords: `untagged projection` (uniqueness, gap-free sequences), `derived projection`,
`alias` for following references (produces a second query), `each` fan-out, `entity`/`lifecycle` (explicitly "not
consistency boundaries"), annotations `@feature`, `@icon`, `@tagSchema`. Scenarios: `given`/`and`/`when`/`then E {…}`
| `then nothing` | `then rejected "msg"`; projection scenarios `then P(tag) == v`; "the build fails if a scenario does
not hold"; every `require` must carry a rejection message so a scenario can name it. Ten worked examples each show a
**consistency-boundary table** per command (Read / Event types / Tags) plus the append-condition sentence and the
tags of the appended events; chained reads are numbered "Query 1 / Query 2".

**On a board.** The Fairway CUE spec (err0r500, Feb 2026) is the only Event Modeling format with DCB as a slice
member: `#ChangeSlice.command.query: #DCBQuery{items: [{types /*OR*/, tags /*AND*/}]}` with parameterised tags
`{tag: tags.cartId, value: fields.cartId}`, `#ViewSlice.dependentQuery{extract}` for two-phase reads, `#GWT` with
`fromFuture: true` events to spec a race, and validation rules "every event in query must have ALL required tags"
and "given events must be in command's query types". EM-Studio's only construct is a field-level `tag: true`, and
Nebulit's position is that DCB "changes nothing about Event Modeling itself"; the build kits pick tag scope per
event type from the scenario's rule, which the board does not express. EMN's Aggregate Lane is the opposite of DCB
(an event in exactly one lane). Mermaid has no aggregate or tag concept. howarddierking's Mermaid plugin has the
richest diagram vocabulary: `*` tag axes on event fields, `reads [a, b] by axis` as an OR of branches.

**Frameworks.** Axon 5: `@EventTag`, `@EventSourcedEntity(tagKey)` or `@EventCriteriaBuilder` returning
`EventCriteria.either(havingTags().andBeingOneOfTypes())`, immutable entities, append criteria = sourcing criteria
plus appended tags; its fixture cannot assert a boundary. Alberto (.NET): `DcbQuery.ByAllTags`, `[Tag]`, compiler-
staged `Spec.For(evolver).Given().When().ThenEmits/ThenState`; tests the decider, not the query. Sekiban: opt-in
consistency tags, reservation failures. Occurrent: `@DcbTag`, `DcbQuery`, decider helpers. Python `eventsourcing`:
`Slice.consistency_boundary() -> Selector(types, tags)`, borrowing "slice" from Event Modeling. ESDM: a
`dynamic-consistency-boundary` kind with `identifiedBy` tags and `consults` query items, and a GWT extension scoped
to it. Cratis Screenplay: `tag` lines on events, `concurrency` dimensions, `subject`, specs assert tags "ordered,
exact, duplicates kept". KurrentDB: decoupled `checks` on `appendRecords`. EventSourcingDB: `isEventQlQueryTrue`
preconditions. Oskar Dudycz (Oct 2026): "an interesting pattern, but not as a safe default choice"; Emmett has no DCB.

**What a faithful DCB slice needs on our model** (the researcher's list, checked against ours):

1. A tag catalogue at model level with inner type and the events carrying each tag. *Marten has the registry;
   the descriptor has nothing.*
2. Per-event tags separate from the event's stream lane. *`EmittedEventStreams` is the stream half; no tag half.*
3. The command's **reads** as (projection or model, tag bindings), with the boundary derived as their union.
   *Wolverine derives the query from strong-typed ids inside `Load()`; the model records only `DeciderModel<T>`.*
4. Tag-parameter bindings (which command member supplies which tag) and chained reads.
5. Untagged global projections.
6. Emitted events' tags as a fact distinct from the read query.
7. Rejection reasons as model members, so `then rejected` and `ThenRefusedWith` bind to a named rule.
8. Boundary-level scenario steps as first-class examples. *Bobcat has them; the model does not know they exist.*
9. Consistency tags distinguished from informational tags (Sekiban, Chronicle).
10. Entity/lifecycle grouping as presentation only.

**Visualisation prior art**: consistency-boundary tables (dcb.events), command page boxes with an OR divider and
numbered chained calls plus a per-tag timeline (Playground), AxonIQ's single-tagged-stream diagrams, Pellegrini's
highlighted event list. Nobody draws tags as swimlanes on a design board.

---

## 4. From a board to Bobcat specifications: what the formats carry and what we read

### 4.1 EM Spec JSON (`config.json` / `slice.json`), the primary input

The public schema is a subset of the live export ("may run ahead of it with local-only fields"). Per scenario the
live shape is:

```
{ id?, title, vertical?, examples?: object[],            // list-view rows
  context?: Step[]      // READMODELs the command decides against
  contextNote?: string  // markdown; "not part of the specification"
  given?: Step[]        // EVENTs, same timeline only
  when?: Step[]         // ≤1 COMMAND, or one inline {type:"QUERY", fields}; empty when then has a READMODEL
  then?: Step[]         // all EVENTs, or exactly one READMODEL, never mixed
  expectError?: bool, errorDescription?: string, expectEmptyList?: bool }
Step = { id } | { title, type, fields: [{name, example}] }   // example values are strings; types come from the element's field.type
```

Slice-level extras: `sliceType`, `status`, `chapter`, `context`, `description` (an `## Implementation Guidelines`
section "is to be followed"), `notes[]`, `comments[]`, `aggregates[]` (`"default"` is a sentinel), `actors[]`,
`storylines[]`. Element-level: `fields[]` with `type`, `cardinality`, `idAttribute`, `example`, `mapping`,
`optional`, `generated`, `pii`, `technicalAttribute`, `subfields`, `schema`, plus `tags[]` (free labels),
`apiEndpoint`, `aggregate`, `createsAggregate`, `aggregateDependencies`, `listElement`, `linkedId`, `elementCopy`,
and the undocumented field flag `tag: true`. Server validation: `SCENARIO_ITEM_AMBIGUOUS`,
`SCENARIO_ITEM_TYPE_MISMATCH`, `SCENARIO_THEN_MIXED_TYPES`, `SCENARIO_THEN_READMODEL_NEEDS_QUERY`,
`SCENARIO_STEP_LIST_EXPECTATION_UNSUPPORTED`, and more. `validate_model` flags command or read-model columns with
no scenario and read models with no inbound event.

**Coverage of our importer and writer:**

| Board construct | Importer | `write-specs` emits | Available target | Gap |
|---|---|---|---|---|
| `given` events with `fields[].example` | read | `GivenEvents*` with typed literals | – | stream chosen from `aggregate`; `"default"` sentinel handled by test |
| `context` read models | **not read** | – | `GivenContext<T>`, `GivenReadModel<T>` | read it; emit `GivenReadModel` |
| `given` READMODEL (older shape) | read | `GivenReadModel<T>` | – | fine |
| `when` COMMAND | read | `WhenReceived` | `WhenPosted` when `apiEndpoint` present | emit HTTP act from `apiEndpoint`; `--prefer-http` |
| `when` inline QUERY | **not read** | – | `WhenReading<T>(route, values)` | read it; emit a Query-slice spec |
| `then` events | read | `ThenEvents*` | – | fine; `generated` fields should be excluded via `Expect.Value(...).Ignoring` |
| `then` single READMODEL (partial) | read | `ThenReadModel`/`ThenSingleReadModel` | – | fine |
| scenario `examples[]` rows / `expectEmptyList` | **not read** | – | `ThenDocuments`, `Expect.Rows`, `Expect.InAnyOrder`, `ThenNoReadModel` | read; emit rows |
| `expectError` + `errorDescription` / `SPEC_ERROR` step | read (both shapes) | `ThenRefusedWith(reason, mentioning…)` | `ThenValidationFails`, `ThenRefusedWithProblem` (HTTP) | choose by act kind |
| `contextNote` | **not read** | – | doc comment | emit as a comment on the test |
| `title` ambiguity / `linkedId`, `linkedTo` | matched by **title** | – | – | resolve by id, follow copies to the origin |
| AUTOMATION slice scenarios (via todo-list view) | read as view tests | comment only | `ThenCaused`, `ThenMessageSent`, `WhenReceived(event)` | emit automation specs: given events → when trigger event → then caused command |
| TRANSLATION slice | segmentation only | – | `WhenPublished`/`WhenReceived` foreign event → `ThenEvents` | emit |
| `sliceType` | **ignored** | – | `[BobcatSlice(Pattern = …)]` | honour it |
| `status` (`Informational`, `Blocked`) | **ignored** | – | `[BobcatSpec(Pending = true)]` | map to pending |
| `description` / `## Implementation Guidelines` | **ignored** | – | class doc comment; scaffold input | carry |
| `chapter` on config slices | **ignored** (chapter = slice title) | – | `[BobcatSlice(Chapter = …)]` | fix |
| `idAttribute` (several) | read (single) | identity minting | strong-typed compound id | compound ids |
| `fields[].type` enum | mapped (uuid/int/…); `Custom`, `subfields` not | literals typed from stub | – | map the full enum; nested `Custom` |
| `tag: true` | **not read** | – | `Tagged(event, tags…)`, `ThenTheConsistencyBoundaryIs` | read; emit when a DCB target is chosen |
| `actors[].rolesRequired` | **not read** | – | none (no caller step) | would need a vocabulary addition |
| time as a command field | read as a field | literal | `GivenTheTimeIs` | optional: recognise a `now`/`at` field and freeze the clock |
| storylines, `isError` beats | **not read** | – | `[BobcatTheory]` rows or extra `[Fact]`s | low priority |
| board backup without `timelineData` | refused | – | – | acceptable; EM Spec JSON is the lossless path |

### 4.2 Emlang

Two unrelated things share the name. **Nebulit's emlang export** is "export-only: it doesn't emit Given/When/Then
tests or field types, and doesn't round-trip" (confirmed in the platform docs). **The Emlang Project** (MIT, Go
toolchain v1.4.0, spec v1.0.0 with a JSON Schema) has `tests:` with `given` (e, v), `when` (c), `then` (e, v, x), free
form `props` as example data, and a swimlane prefix. Our reader implements the Emlang Project grammar and therefore
reads *more* than Nebulit emits. There is nothing further to take from either beyond a conformance fixture against
the project's `schema.json`; the lint rules (`command-without-event`, `view-without-event`, `orphan-exception`) are
ideas for import callouts. The xmlang decider dialect (one maintainer) adds `s:` state elements whose `Id`-suffixed
props are DCB tags and fold tests that define the query; it is prior art for §3, not a format to support.

### 4.3 The other scenario shapes worth a reader

- **prooph `scenario.json`**: `clock`, `initialState` per context and view, `seededEvents`, `interactions` (UI
  storage), `expectations[] {sliceId, kind: events|information|rejection, match: exact|subset, expected}`.
  Expectations are per slice, not per command, and `subset` is the default for views. No schema; JSON examples
  only. Maps cleanly: `GivenTheTimeIs`, `GivenEvents`, `WhenReceived`/`WhenPosted`, `ThenEvents`/`ThenReadModel`
  partial/`ThenRefusedWith`.
- **EMN `specification`**: `given` (with `stateName`), `when`, `then` of typed instances with non-exhaustive `value`
  (JSON by default), `sliceRef`. XML; Apache-2.0; emn-kotlin ships the XSDs. Maps to partial objects directly.
- **ESDM `feature`**: scenarios scoped to an aggregate, a DCB, a process manager or a read model; `then {events} |
  {rejection: {invariant}}`; process-manager `when {timer}` → `then {emits, setTimers, cancelTimers, ended}`;
  read-model `when {query, parameters}` → `then {result}`. Rejections name an invariant, not a message.
- **dcb.events Playground JSON (`model/v10`)**: projections with handlers, commands with `require`/`emit`, scenarios
  with `then rejected`. The natural source for DCB slices and the only one that carries the reads.
- **Cratis Screenplay**: richest (clock, caller, readmodel givens; command/append/redelivered/clock/trigger/query
  acts; events/error/denied/readmodel/query/invokes/tags asserts; `parameter`/`case`). Reading `.play` is a parser
  project; they are reading us instead. Watch, do not build.

### 4.4 The internal shape is the bottleneck

Every reader today lowers to `EmlangTest(Name, Given, When, Then)` of `EmlangRef(Kind, Actor, Label) {Props}`, and
`write-specs` reads that, not the richer `CuratedScenario` (`ValidationFails`, `RefusedWith{Status, Reason}` exist
there and are never used). A scenario model that carries: given events with stream and tags; context read models;
an act that is a message, an HTTP request, a query, a clock move or a foreign event; expected events with
stream/tags and ignored members; expected read model single/rows/none with match mode; refusal with reason, kind
and mentions; caused messages; clock, tenant and actor; and a status, would let one writer serve every format in
§4.3 and would be the thing CritterWatch renders if scenarios ever reach the descriptor (11/7 direction 2).

---

## 5. Standards: read, write, or leave

| Format | Owner / licence / schema | DCB | Scenarios | Read | Write | Verdict |
|---|---|---|---|---|---|---|
| **EM Spec JSON** (`config.json`, board backup) | Nebulit; MIT schema (Draft-07, unversioned), live export is a superset | field `tag: true` only | rich (§4.1) | partial | no | **finish the reader; add a writer** (lossless once fields exist) |
| **Emlang Project YAML** | community; MIT; JSON Schema 2020-12; v1.4.0 toolchain | none | `tests` | yes (compatible) | no | add a conformance fixture; writer is cheap, low value |
| **Nebulit emlang export** | Nebulit | none | **none** | yes | – | nothing to do; fix our docs wording |
| **Mermaid `eventmodeling`** | Mermaid core 11.15+ (MIT); Langium grammar | none | `gwt` in grammar, undocumented | – | **yes** | docs and GitHub render it; emit from `event-model --format mermaid`; include `gwt` blocks from specs |
| **prooph spec-stream mirror** | prooph (MIT); JSON examples, no schema | none | `scenario.json` executable expectations | later | no | read when a prooph user asks; the expectation model is a good reference |
| **EMN** | Holisticon; Apache-2.0; XSD (+ OMG DI); incubating, emn-kotlin active | aggregate lanes (anti-DCB) | `specification` with values | later | no | Axon ecosystem; wait for a release |
| **ESDM** | the native web; MIT + notice; JSON Schema 2020-12; v0.15.0 | **first-class kind** | `feature` extension | maybe | no | competitor (EventSourcingDB) but the cleanest DCB + scenario schema; read-only is cheap and signals neutrality |
| **dcb.events Playground JSON** | dcb.events; MIT playground; `model/v10` schema | **the reference** | yes | **yes** for DCB slices | maybe | the best demo story for our DCB asserts: Playground model → Bobcat specs → Marten |
| **Fairway CUE** | err0r500; Feb 2026; tiny | yes | `#GWT` with `fromFuture` | no | no | prior art only |
| **Cratis Screenplay `.play`** | Cratis; MIT; full EBNF | tags + concurrency dims | richest | no | no | they generate `.play` from our code; coordinate, do not parse |
| **howarddierking Mermaid plugin** | MIT; README grammar | tag axes | none | no | no | prior art for drawing tag axes |
| **Cucumber Messages** | Cucumber; MIT; JSON Schema | – | result stream | – | **yes** from Bobcat results | every Cucumber reporter and living-doc tool reads it |
| **EventCatalog**, **AsyncAPI** | – | – | – | – | no | dropped 11/6 and 11/7; EM-Studio already exports EventCatalog |
| **eventmodeling.org** | Adaptech | – | – | – | – | publishes no format (an `.rtb` Miro snapshot and an abandoned EMSL); nothing to support |

---

## 6. Candidate directions from this round

These extend the nine from 11/7 (numbered there 1–9); references in brackets. Nothing filed.

1. **An internal scenario model, and `write-specs` reading it.** The shape in §4.4; readers for EM Spec JSON (full),
   Emlang Project, later prooph/EMN/ESDM/Playground; the writer gains HTTP, query, rows, empty-list, caused-message,
   validation and problem-details targets by choosing from the act and outcome kinds instead of hard-coding
   `WhenReceived`/`ThenRefusedWith`. This is the direct answer to "transform their model to Bobcat specifications".
   Wolverine + Bobcat, medium. [11/7 #2 becomes "put this model on the descriptor too"]
2. **Finish the EM Spec reader**: `context`, inline `QUERY`, `examples[]`/`expectEmptyList`, `linkedId`, `apiEndpoint`,
   `sliceType`, `status`, `description`, board-level `chapter`, compound `idAttribute`, the full type enum,
   `generated` (ignore in `Then`), `tag: true`, `actors`. Bobcat + Wolverine, small-to-medium; mostly subsumed by 1.
3. **DCB on the model.** Tags per emitted event (`Emits<T>().TaggedBy<TTag>()`), the command's reads
   (`Decides<TModel>().ByTag<TTag>(x => x.CourseId)` or `Reads<TProjection>().By<TTag>()`), a derived
   `BoundaryQuery` on the slice, untagged projections, and rejection reasons (`Refuses("Course is full")`); the
   derived source reads `RegisterTagType`, tag rules and the `EventTagQuery` returned by `Load()`; `scaffold` already
   derives the query from strong-typed ids; CritterWatch renders a consistency-boundary table per command slice
   (dcb.events convention) and, later, a per-tag timeline. Prior art: dcb.events notation rule "declare reads,
   derive the boundary", Fairway, ESDM `consults`, Axon `@EventCriteriaBuilder`. JasperFx + Wolverine + CritterWatch,
   medium-large. The test side needs nothing.
4. **Missing structural elements, cheap first**: a `Rule` grouping of specs on a slice (bobcat#575 is open and is
   the Example Mapping ask); actors/roles on triggers (`TriggeredBy("Volunteer", TriggerKind.Human)` already carries
   the label, so this is a role property, not a new element); external events (`From<T>().External()`); a cadence on
   `Automation<T>()` for schedules, derived from Wolverine recurring schedules; element descriptions as prose. Screens
   by name only (`Screen("Checkout")` on a trigger) if CritterWatch wants to draw them; no HTML.
5. **Fields on the model** [11/7 #1] with the EM type enum mapping, `mapping` for the data trail, `generated` and
   `pii` flags. Unchanged recommendation: the epic of the set.
6. **Exports**: Mermaid `eventmodeling` with `gwt` blocks [11/7 #3]; EM Spec JSON once fields exist; **Cucumber
   Messages from Bobcat results** (new) so Serenity-style and Cucumber reporters render our specs.
7. **Readers for the other standards**, in the order of §5: Emlang Project conformance fixture now; dcb.events
   Playground JSON as the DCB demo story; ESDM read-only; prooph `scenario.json` and EMN when asked. [11/7 #7]
8. **Spec scaffold for declared slices** (from this session's discussion): `scaffold` writes a pending `[BobcatSpec]`
   skeleton per declared-only slice (`GivenEvents<Aggregate>`, `WhenReceived(Specify<Command>())`,
   `ThenEvents(typeof(Emitted))`), so the pending-specification hotspot appears without hand-written stubs. Small;
   the writer machinery exists. Not necessary yet, as agreed.
9. **Hygiene**: `bobcat-tool.md` should say Nebulit's emlang export carries no tests or fields and that our `tests:`
   support follows the Emlang Project grammar; the importer should honour `sliceType` and the `"default"` aggregate
   sentinel consistently; map `EventStreams` onto `EmittedEventStreams` so the stream lane survives import.

Not recommended: parsing Cratis `.play`; a visual tag-lane notation of our own on the Event Model canvas (nobody
has one; the table convention is established); adopting ESDM or EMN as an authoring format.

---

## 7. Sources (primary)

dcb.events (specification, topics, notation, notation/reference, examples, playground, resources/libraries, about) ·
github.com/dcb-events/dcb-playground (design-notes, `schemas/model/v10.json`) · github.com/err0r500/event-modeling-dcb-spec ·
sara.event-thinking.io (Kill Aggregate ch. 1–9) · javapro.io (Savić, 10/2025) · docs.axoniq.io (AF5 event tagging,
event criteria, test fixture, University tutorial) · event-driven.io (Dudycz, Thoughts on DCB, 10/2026) ·
app.eventmodelers.ai/llms-full.txt · github.com/dilgerma/event-modeling-spec · github.com/Nebulit-GmbH/Eventmodelers-Build-Kits
(`learn-eventmodelers-api/references/*.md`, `s06-specifications.md`, build skills) · github.com/Cratis/Eventmodelers-Build-Kit-CSharp ·
github.com/RailsEventStore/eventmodelers-build-kit-res · emlang-project.github.io + github.com/emlang-project/{spec,emlang} ·
github.com/MartinRL/xmlang · github.com/lgazo/event-modeling-tools · github.com/holixon/{emn,emn-kotlin} · esdm.io +
github.com/thenativeweb/esdm · mermaid.js.org/syntax/eventmodeling.html + mermaid `event-modeling.langium` ·
npm @howarddierking/mermaid-event-model · github.com/proophboard/{spec-stream,skills} · github.com/Cratis/{Screenplay,Screenplay.CritterStack}
(`Documentation/screenplay/grammar.md`) · eventmodeling.org (what-is, cheat sheet, `.rtb`), github.com/event-modeling/eventmodeling-toolkit,
github.com/Adaptech/les · ddd-crew.github.io/eventstorming-glossary-cheat-sheet · cucumber.io (Gherkin reference, Example Mapping),
github.com/cucumber/messages · docs.reqnroll.net · fitnesse.org · concordion.org · egon.io + github.com/WPS/egon.io-examples ·
contextmapper.org · c4model.com · domo.tools · asyncapi.com. Local: `~/code/jasperfx/src/JasperFx/Descriptors/EventModeling/`,
`~/code/jasperfx/src/JasperFx.Events/EventModeling/`, `~/code/bobcat/src/Bobcat.EventModel/`, `~/code/wolverine/src/Bobcat/`,
`~/code/wolverine/docs/{tutorials/event-modeling,guide/testing-with-bobcat,guide/command-line}.md`, `~/code/bobcat/docs/bobcat-tool.md`,
`~/code/marten/docs/events/dcb.md`.
