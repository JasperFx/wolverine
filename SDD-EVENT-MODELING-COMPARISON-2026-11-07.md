# Spec-driven development and Event Modeling tooling vs. the Critter Stack

**Date:** 2026-11-07 · **Scope:** prooph board / Cody, EM-Studio (eventmodelers.ai), EventCatalog, every other
tool found that claims spec-driven development (SDD) around event sourcing or CQRS, the wider modeling and
living-documentation landscape, compared against JasperFx.Events, Bobcat, Wolverine and CritterWatch as they
exist today (JasperFx 2.100.1, Bobcat 1.0.2, Wolverine 6.62.1, CritterWatch 1.2.2, ai-skills 1.18.0).
**Method:** five parallel research passes (web + registries for the outside world; the local repos, design
notes and docs for ours). Items the research could not confirm from a primary source are marked *unverified*.
Companion to `CQRS-FRAMEWORK-COMPARISON-2026-11-06.md` (bus/store feature parity); this one is about the
model → spec → code → evidence loop and what each tool draws.

---

## 0. Headline findings

1. **Nobody else ships the full loop with a .NET story.** Model → deterministic executable specs → living docs
   → runtime overlay exists nowhere as one product. The Critter Stack is the only stack with a *derived* model
   (from handler/HTTP chains and the store), an *Observed* rung from production, and a deterministic board →
   spec compiler. Everyone else is either canvas-first with an AI agent writing the tests, or docs-only.
2. **The whole field pivoted to "SDD for AI agents" in 2026.** prooph board rebranded as a "Spec-Driven
   Development platform", Nebulit's EM-Studio sells a "Ralph loop" where a slice set to *Planned* makes a Claude
   Code agent implement it, AxonIQ markets "Event Modeling and Specification-Driven Development", EventCatalog
   added MCP, agents and Studio. The common shape: **the board is the source of truth, an MCP server exposes it,
   slice status drives the agents, tests are written by the agent from the example data.** None of them
   compile examples into tests deterministically.
3. **eventmodelers.ai is Nebulit's (Martin Dilger), not Adam Dymitruk's.** Dymitruk is the testimonial, the
   podcast co-host and the joint-venture partner (announced Munich, Oct 2025); the product, the CLI
   (`@eventmodelers/cli`, 250 versions since July 2026) and the build kits are Nebulit. The 2023 stub at
   eventmodeling.ai (singular) is dormant. Our docs' spelling is right; the memory note calling it Adam's platform is wrong.
4. **prooph board v2 is the most complete competitor on executable specs at the model level**: in-browser
   "Exploration Mode" runs scenarios against per-element TypeScript "play functions", pins expectations, gives
   red/green per chapter, and `spec-stream` runs the same scenarios headless in CI. But nothing is generated
   into the target language and there is no runtime link. Cody (the 2020-era generator) is now secondary.
5. **EventCatalog is a documentation and governance product, deliberately.** No Event Modeling notation, no
   Given/When/Then, no runtime data. What it has that we don't: fitness functions, breaking-change and
   change-detection agents, federation across catalogs, a self-contained HTML export, MCP with 22 tools, and
   three fixed zoom levels. It went Business Source License with v5 (Oct 2026) and has no .NET integration at all.
6. **The only runtime visualizers besides CritterWatch are AxonIQ Console (message-flow graph, handler
   insights) and Kurrent Navigator (per-correlation swimlanes from the store).** Neither is fed by a model or
   by specs, and neither has CritterWatch's spread: fleet-wide message **Topology** (table, graph, Sankey,
   architecture), the **Workflow** flow graph that unions inferred, observed and confirmed edges across every
   service with a per-instance "what happened" overlay, **Conversations** (causal graph plus Gantt timeline of one
   real request across services, with inline replay), declared-versus-observed **saga flows**, and the **Projection
   Stepper**. Spring Modulith is the closest "derived model + verification + per-module spans" analogue, JVM only.
7. **Our visual gaps versus the canvases are real and specific**: no field-level data trail (EM-Studio's
   "Information Completeness"), no screens or wireframes, no Given/When/Then text on the canvas (we show identity
   and verdict and link out to Bobcat), no presentation or exploration mode, no image/Mermaid export of the
   event-model canvas (the Workflow graph has Copy as Mermaid / SVG / PNG; the canvas does not), and no runtime
   metrics overlay on the canvas yet (CW #1622). Cross-service is **not** a gap: it lives on Topology, Workflow and
   Conversations rather than on the Event Model canvas, whose "Whole fleet" fold is being replaced (CW #1619).
8. **Our structural gaps versus the field**: no field shapes or scenarios on the JasperFx descriptor (so
   import writes field-less events and CritterWatch cannot render examples), no export of our model to any
   interchange format (EM Spec JSON, EventCatalog, Mermaid `eventmodeling`), no Critter Stack build kit in the
   eventmodelers.ai ecosystem (Cratis has a C# one), no event-model MCP tool in CritterWatch, and a stale
   CritterCrush sample.
9. **Cratis (Einar Ingebrigtsen) is the closest .NET claimant**: Studio canvas (paid), explicit Event Modeling →
   attribute mapping, scenario specs, a `.play` Screenplay DSL feeding source generation, an eventmodelers.ai C#
   build kit. Alberto (DCB store, compiler-enforced Given/When/Then stages, 0 stars, Nov 2026) is a watch item.
10. **Interchange is fragmenting, not converging**: EM Spec JSON (Nebulit, Draft-07 schema, MIT), emlang
    (two unrelated things share the name), EMN (Holisticon, XML, incubating), ESDM (Golo Roden, YAML), Mermaid
    `eventmodeling` (11.15+), Cratis Screenplay, prooph's proprietary workspace JSON. The June 2026 Munich
    conference agreed to pursue a foundation for "shared terminology, file formats, and examples". We read two
    of these (Nebulit JSON/board, emlang YAML) and write none.

---

## 1. The field, tool by tool

### 1.1 prooph board v2 and Cody (prooph software GmbH, Alexander Miertsch)

**Positioning.** "Hassle-free Agentic Engineering with Event Modeling"; "Spec-Driven Development platform for
Product Engineering teams". The product is flow.prooph-board.com; the v1 wiki was marked outdated in July 2026.
Miertsch is publishing an online book, *The Living Specification* (July 2026, many chapters unwritten).

**Model.** Workspace → Chapter (one process, has a `context`) → horizontal **lanes** (user lane, information-flow
lane, system lane per bounded context) × vertical **slices**. Six element types: UI, Command, Event, Information,
Automation, Hot Spot. No aggregate, policy, actor or external-system card; roles are lanes, foreign contexts are
a "Dot" in a system lane. Slice patterns: Read, Write, Automation, Event Reaction. Connections are drawn
automatically from placement under fixed rules (UI→Command, Command→Event, Event→Information, …). Each element
has markdown details, a TypeScript `type Payload` with JSDoc schema annotations, example data, and an optional
play function. Elements with the same name, type and context share details across chapters.

**Scenarios.** Given/When/Then is markdown in slice details with `:::element` blocks and YAML example data; Then
may be an event, a hotspot (rule or permission failure), an Information value, or prose. Convention from the
skills: "A slice is not covered until it has success and failure."

**Executable specs: Exploration Mode (beta).** The model runs in the browser: per-element `decide` / `apply` /
`read` / `react` play functions in TypeScript, deterministic clock and ids, scenarios record seeded events and
UI interactions, and **pinned expectations** (event emitted, Information value, rejection) are "the sole
correctness oracle". Verdicts per scenario and a chapter-wide red/green "Run all". `npx @proophboard/spec-stream
scenario test` runs the same scenarios headless (exit 1 on broken) against a local file mirror of the model.
This is a *model-level* regression check; nothing is emitted as Jest/PHPUnit/xUnit tests.

**Agent loop.** MCP server at flow.prooph-board.com/mcp plus REST; tools to read chapters, add slices/elements,
update details, set slice status, list changelog events, manage milestones. `@proophboard/spec-stream` (MIT,
0.8.3, Oct 2026) subscribes to the workspace changelog and routes events to shell commands (the documented
example runs `claude -p "Implement the spec for …"`), mirrors the model to `.spec-stream/model/` ("a read replica,
not a source of truth"), and syncs local edits back last-write-wins. Slice status Draft → Planned → In Progress →
Ready → Reviewed → Deployed; "Developers or AI agents can pick up planned slices". `@proophboard/spec-modeling`
scaffolds `AGENTS.md` and skills.

**Cody.** The HTTP code-generation bot (PHP Event Engine, Node Cody Engine, a one-commit Axon variant) still
exists; Cody Engine v1.0-beta-46 shipped June 2026 and name-checks Marten as an inspiration. "Cody Play" lives
on as vibe-cody.ai (prompt-driven prototyping). The marketing site no longer mentions Cody at all.

**Visualization.** Lanes × slices grid, typed arrows styled by slice status (grey dashed draft → animated green
deployed), Chapter Overview (unified event timeline across chapters + per-chapter status donut), Chapter
Previews, Dependency Viewer, **Presentation Mode** (playable story with Stage/Backpack/timeline, HTML
wireframes in sandboxed iframes, "the specification is the presentation"), Exploration Mode, Hill Chart
milestones with snapshots and diffs, mobile canvas. Mermaid and HTML render inside the board. No PNG/SVG export
of the board found (*unverified*); the only export is a proprietary workspace JSON with no published schema.
**No runtime link of any kind.**

**Commercial.** Free up to 3 seats; Business €6/seat/month; Enterprise = on-premise. SaaS is closed source;
spec-stream, skills, Cody Engine, v1 client are MIT. API keys consume a seat.

**Legacy.** The classic prooph components (service-bus, event-sourcing, …) were deprecated effective
2019-12-31; only `prooph/event-store` 7.x and `pdo-event-store` are maintained; Event Engine PHP last released
Jan 2025.

### 1.2 EM-Studio at eventmodelers.ai (Nebulit GmbH, Martin Dilger)

**Positioning.** "Make your Engineering Team AI Ready with Event Modeling"; "Code Is the Finish Line, Not the
Start"; "the model is the spec". Grew out of Nebulit's free Miro app (Feb 2024, ~1.3K users); web platform
started Aug 2025; domain registered 2026-05-31; `@eventmodelers/cli` first published 2026-07-27, at 2.0.55 on
2026-11-06 with **250 versions** in three and a half months. Licence of CLI and build kits is CC BY-NC 4.0
(mixed with MIT in places). Joint venture with Dymitruk/Adaptech on tooling, standardisation and certification.

**Model.** Board → Model Contexts → Chapters (timelines) → slices as columns. Rows: Actor, Interaction,
Swimlane(s), **Spec Lane**, feedback lane. Elements: COMMAND, EVENT, READMODEL, SCREEN (sketch, HTML/CSS, Figma
preview, image), AUTOMATION, TABLE, SCENARIO, SPEC_ERROR, ACTOR, LANE, MARKDOWN, VIDEO, DIAGRAM, REPORT, PDF,
TIMELINE_REFERENCE. **Fields are first-class**: name, type (String/Int/UUID/…/Custom), cardinality,
`idAttribute`, `example`, `tag` (DCB), `optional`, `pii`, `mapping`, `subfields`, `schema`. Slice types
STATE_CHANGE / STATE_VIEW / AUTOMATION / TRANSLATION. Slice statuses Ready → Planned → InProgress → (Handover) →
Done; "A slice … becomes a ticket."

**Scenarios.** Given (events) / When (one command or inline query) / Then (events, or exactly one read model,
never mixed), each step with field examples; `expectError` + description for refusals; server rejects ambiguous
names and type mismatches. Storylines (branchable "beats") sit beside scenarios. Agents can generate scenarios.

**The loop (the product's centre).** `npx @eventmodelers/cli init --stack <name>` scaffolds a project, a
`.build-kit/`, Claude skills and an MCP registration against `api.eventmodelers.ai/mcp`. `eventmodelers run`
starts the "Ralph loop": claim a *Planned* slice → *InProgress* → write `.slices/<ctx>/<slice>/slice.json`
("source of truth") → pick a skill by slice shape (`build-state-change`, `build-state-view`,
`build-automation`) → build and test → commit → *Done*; failure reverts to *Planned* and records a "learning";
ambiguity posts a board comment and sets *Blocked*. Official kits: Node (Emmett over Postgres), Supabase, React,
Axon (Kotlin), OpenCQRS, UmaDB, Kurrent, "classic" (existing codebase). Community kits: **Cratis C#**,
RailsEventStore, Elixir FACT. **How examples become tests: the skill prompt tells the agent to write one test
per scenario.** There is no deterministic spec → test compiler; the 2025 Miro pipeline emitted "AI-TODO"
comments and the earlier Kotlin static generator was retired ("maintaining them was not worth the cost").

**MCP surface.** ~50 tools: read (`get_slice_data` with outline/fields/specs/full projections in json/yaml/toon,
`validate_model`, `get_attribute_chain`, `get_board_events`), write (create chapter/slice, place element, set
connection, create screen, render screen, post chat message, `commit_board_to_git`), status, scenario
(`add_scenario`, `add_storyline`), comments.

**Interchange.** Six export formats of the same data: JSON (lossless, "the shape the code-generation backend
consumes"), YAML, Textual (markdown for prompts), Toon, Emlang (terse single-letter steps), Esdm. A **published
JSON Schema**, "EM Spec" (`dilgerma/event-modeling-spec`, Draft-07, MIT, no version field). Also EventCatalog
export (domain per context, flow per chapter, `--check` for CI), whole-board backup JSON, 30-day snapshot links,
PNG of the viewport, webhook on `slice:changed`, a **Git extension** committing the model after every save.

**Visualization.** Spreadsheet-like timelines per chapter; planning view filtering slices by context, chapter and
status; **Data Trail** (click a field → Screen → Command → Event → Read Model graph, dashed edge = renamed via
mapping); `validate_model` flags read models with no inbound event, commands with zero or several issuers,
columns with no scenario; screens incl. AI-generated sketches and Lovable drafts; Narrative Mode and real-time
prototyping in the Miro toolkit; Board History slider with restore; slice-based forecasting ("99 slices, 76%
done"). **No runtime link**; the nearest is "Inverse Event Modeling" (agent derives a model from code,
watermarked with the git commit).

**Commercial.** No public price list. Free modeling; code-generation panel "requires a license"; 7-day
3-seat trial; Solo and Enterprise tiers exist; on-prem via Docker Compose with signed offline licence; bundled
with the "Accelerate" coaching route and a €1,150 Agentic Engineer course. Named users: Customers.ai, DCCS
(Austria; "We Stopped Writing Issues: Everything Lives on the Event Modeling Board"), a ~240-slice SaaS
"~90% generated" on Kotlin/Axon.

### 1.3 EventCatalog (David Boyne)

**Positioning.** "Document your domains, services, events and schemas — for your teams and your AI agents."
Docs-as-code: MDX + YAML frontmatter, Astro static site or SSR. v5 shipped 2026-10-14; **core moved from MIT to
Business Source License 1.1** (converts to MIT after four years per release); SDK, CLI, generators, linter stay
MIT. Free for orgs under $10M revenue; Business from $5,995/yr; Enterprise from $24,995/yr (federation in
production). ~3,000 GitHub stars, 30 releases in the last two weeks of October alone.

**Model.** Domains (nested), Systems, Services (`sends`/`receives` with versions, `triggers[]` command → events
with a `condition`, `writesTo`/`readsFrom` data stores, `specifications` openapi/asyncapi/graphql), Messages
(event/command/query, multiple schemas, `operation` HTTP metadata, `draft`, `deprecated`), Channels with routes,
Data Stores, Data Products, Entities (`aggregateRoot: true` is the only aggregate concept), Flows, ADRs, **Agents**
(AI agents as documentable resources), Teams/Users, Diagrams, Fitness functions, Changelogs, ubiquitous
language. Versioning per resource with `versioned/` folders and automated schema diffs.

**Generators and tooling.** AsyncAPI, OpenAPI, GraphQL, EventBridge, Glue, Confluent, Apicurio, Azure Schema
Registry, GitHub-as-registry, API Gateway. Federation v2 built in. SDK (200+ functions, also a JSON CLI). **MCP
server built into core**: 22 read-only tools incl. `getProducersOfMessage`, `analyzeChangeImpact` ("blast
radius"), `explainBusinessFlow`, `getC4Diagram`; 13 canvas-mutating tools with Studio. **Agents** as GitHub
Actions: Code-to-Docs (reads PR diff, opens a catalog PR), Breaking Changes (schema diff against documented
consumers, version-range aware), ADR checks. **Governance**: linter with ~20 rules, `defineFitnessFunction`
(`npx eventcatalog fitness check` fails PRs), `governance.yaml` change detection with CloudEvents webhooks.

**Design-first.** `draft` resources, domain-level messages for planning, and **Studio v2** (Oct 2026): canvases
mixing real catalog resources with proposed components, hotspots, comments, status Draft → Proposed → Accepted /
Rejected, "Draw with AI". No "promote canvas to resources" button; the path is export → coding agent with
EventCatalog skills → MDX → PR.

**Visualization.** Per-resource visualiser with saved layouts, Focus Mode, minimap, legend-click hiding; since v5
every domain/system diagram has **three fixed levels** (L1 domains and systems, L2 services and data stores,
L3 plus messages and channels) with a cross-domain highlight; Architecture Graph (force-directed, lenses, "unproven
on very large catalogs"); **Flows** as hand-authored step graphs with lanes by domain/system/team and a
keyboard walkthrough; Entity maps; Resources tables; Field Usage; side-by-side version comparison; Mermaid export;
`embed=true` iframes; v5.1 **single self-contained `architecture.html`** of the whole catalog. **What it never
shows:** runtime traffic, Given/When/Then, streams or projections, an Event Modeling swimlane-by-aggregate view.

**.NET.** Nothing first-party; the practical path is AsyncAPI emitted from code (Neuroglia, Saunter) into the
AsyncAPI generator, or scripting the SDK. A real gap and an opportunity for Wolverine's handler/message graph.

### 1.4 Other SDD-for-event-sourcing claimants

| Tool | Claim | What ships | Tests from examples | Viz | Runtime | .NET |
|---|---|---|---|---|---|---|
| **AxonIQ** (Axon 5.4.1, Console, EMN, Discovery) | Blog: "Event Modeling and Specification-Driven Development" (2026); specs precise enough "for an engineer or AI code generator" | Axon 5 GWT test fixtures; Console with Message Flow graph, Handler Insights, DLQ; EMN spec (incubating, Apache-2.0, XML + OMG DI) with a conference-demo Axon 5 generator; "AI Development Agent" demo (Claude Sonnet 4.5); Discovery (legacy code → event model, private preview) | hand-written fixtures; demo-stage generation | Console graphs (runtime); no canvas | **yes** (message flow, handler latency) | none |
| **Cratis** (Chronicle 19.138, Arc 22.173, Studio) | Explicit EM → attribute mapping; "a model column becomes an executable stack spec" | Studio (paid per-seat EM canvas + C# codegen), `Cratis.Specifications.XUnit` (`CommandScenario<T>`, `EventScenario`, `ReadModelScenario<T>`), Screenplay `.play` DSL → source gen, eventmodelers.ai C# build kit (MIT, 119 commits) | agent-written from slice.json; Screenplay maturity *unverified* | Studio canvas (static) | not described | **yes** (MIT) |
| **Nebulit build kits** | "Spec-Driven Development Enabler" | see 1.2 | agent-written | board | none | via Cratis kit only |
| **Alberto** (CODEST, 0.7.0, 4 Nov 2026) | "consistency boundary is a query, not an aggregate" (DCB) | `Alberto.Testing`: compiler-enforced Given → When → Then stages, `ProjectionSpec`, xUnit conformance suite; Postgres/EF/telemetry packages | hand-written, typed | none | OTel only | yes, 0 stars, pre-1.0 |
| **Sekiban DCB** (J-Tech) | MCP server for coding assistants; GWT framework claimed | DCB over Orleans, Cosmos/Postgres/Dynamo templates (Nov 2026) | *unverified* | none | none | yes |
| **Emmett** (Dudycz, 0.42.4) | "Event-Centric Modeling"; GWT `DeciderSpecification` | typed given/when/then for deciders, API and app specs; stores Postgres/ESDB/Mongo/SQLite | hand-written, typed | none | none | no (Ogooreck is his C# GWT lib) |
| **EvidentSource** (Calderwood; oNote successor) | Designer canvas → `decide()`/`evolve()` as Wasm components | Designer (free), Sandbox, Platform (AWS Marketplace), OTel tracing | none stated | Designer canvas | traces of the store | no SDK named |
| **prooph board**, **EM-Studio** | see above | | | | | |
| **EMN** (Holisticon), **ESDM** (Golo Roden), **emlang** project, **xmlang** (.NET dialect, NuGet 0.6.0), **Mermaid `eventmodeling`** (11.15+), **Cratis Screenplay** | interchange / notation | formats and renderers; emlang YAML carries GWT `tests:` blocks; Mermaid is a static renderer with four patterns | none | static HTML/SVG | none | xmlang only |
| **Kurrent Navigator** 0.3 | – | stream browser, SQL, projections, **"Visualize": one swimlane per stream with causation edges and critical-path timing** per correlation | – | runtime-derived | **yes** | client yes |
| **Eventuous, EventFlow, Equinox, Commanded, Occurrent, Eventide, Rails Event Store** | none | plain frameworks; RES has a stream browser, Equinox a text `eqx` tool | hand-written | – | RES browser | Eventuous/EventFlow yes |
| **Ambar, Tayra, Qlerify, Kalele Domo, XSpecs/Narrative** | adjacent | Ambar pivoted to AI-built apps; Tayra = crypto-shredding (orthogonal, sanctioned); Qlerify = AI EventStorming → Jira; Domo = EventStorming/C4 + code→model; Narrative = beta sign-up | – | canvases | none | Tayra yes |

### 1.5 AI-era "spec-driven development" (not event-centric)

Kiro (requirements.md in EARS notation, design.md, tasks.md; GA date contested), GitHub Spec Kit (MIT, 148k
stars, `/speckit-specify → plan → tasks → implement`, v1.3.2 on 6 Nov 2026), Tessl ("spec as source", pivoting to
a skills registry), BMAD (agent role-play), OpenSpec (Thoughtworks Radar: Trial, Nov 2026), OpenAI's
`PLANS.md` cookbook. All are **planning documents for an agent**: prose plus acceptance criteria, no model of the
system, no executable examples beyond "the agent runs the tests it wrote", no diagram, no runtime. The only
overlap with Bobcat-style SDD is vocabulary. Neither OpenAI nor Anthropic endorses "SDD" by name (*unverified*).

### 1.6 Executable-specification and living-documentation lineage

Cucumber (community-owned again; reports.cucumber.io anonymous-only), **Reqnroll** 3.3.4 (.NET; **no official
LivingDoc**, community `LivingDocGen` / `Expressium.LivingDoc`; Pickles end-of-life), Serenity BDD (richest:
requirements tree with functional coverage per requirement), Concordion (dormant since 2023), FitNesse, Spock
2.5, Gauge 1.6.42 (has a .NET runner). All render *requirement → scenario → pass/fail*; **none links a spec to
an event model or to runtime**. Bobcat's HTML results page and UI are in this family, plus the event-model fold.

### 1.7 Architecture-as-code visualizers that overlap

Structurizr consolidated into one tool (v2026.10.26; cloud service shut down Sep 2026 *unverified*) with an MCP
server; IcePanel (model-first C4, MCP, $40–50/editor/month); Backstage catalog graph (declared YAML); AsyncAPI
Studio 1.4.2; Specmatic (contract tests from OpenAPI; AsyncAPI is Enterprise-only); **Spring Modulith 2.1**
(module verification, PlantUML C4 + Application Module Canvases derived from code, `/actuator/modulith`, spans
per cross-module call, event counters); ArchUnit / ArchUnitNET 0.13.5 (NetArchTest original unmaintained).
Spring Modulith is the analogue for wolverine#5404.

---

## 2. The Critter Stack today (what the research confirmed exists)

**JasperFx.Events.** Fluent `EventModelDefinition` / `EventModelBuilder` with role verbs (`Command<T>`,
`HandledBy<T>`, `Against<T>`, `StartsStream<T>`, `DeciderModel<T>`, `Emits<T>`, `Publishes<T>`, `Reads<T>`,
`Produces<T>`, `Projects<T>`, `ExternalSystem`, `Query`, `LinksToSpecification`, `Hotspot`), slices by type or
string, chapters, declared domains (`[Domain]`, namespace policies, most-specific-wins with conflicts reported),
five patterns (Command, View, Automation, Translation, **Query**). **Provenance ladder per role**: Declared <
Specified < Derived < Observed. `Merge` emits hotspots for `SourceDisagreement`, `ModelCollapse`,
`SliceCollision` (the Separated-handlers case, jasperfx#954 closed), `PendingSpecification`, `Prose`,
`UnresolvedSpecification`. Store rung: one View slice per registered projection. `JasperFx.Events.InMemory` for
stub-first prototyping (refuses Production). Renderer `@jasperfx/event-model-vue` 0.16 (provenance wedges, routed
edges, stream-as-row, cause-and-effect, chapter bands, disagreement badge). **Not on the descriptor:** field
shapes, example rows, Given/When/Then text; `SpecificationDescriptor` is an identity plus resolved types.

**Bobcat 1.0.2.** Code-first projected specs only (xUnit v3 / TUnit / NUnit / MSTest); Gherkin removed in
0.50.0; curated `.emodel.yaml` removed; core has no JasperFx or Wolverine dependency since rc.2. Source generator
emits the spec manifest and an `IEventModelDefinitionSource` from the vocabulary (last `Command` call is the act,
read act → Query, arranged events → `ConsumedEvents` only on View). `bobcat import-event-model` reads **emlang
YAML, an eventmodelers.ai board backup or config.json** and writes `Features/{Chapter}/{Slice}.cs` stub records
plus one `EventModelDefinition` per chapter, inferring aggregates with callouts; re-import merges additively.
Reports: console tree, JSON results with a shipped schema, self-contained HTML page, CTRF/JUnit/NDJSON/TRX.
**UI** (`bobcat ui`, port 5525): run board, status strip, **Event Model canvas** (same renderer as CritterWatch,
slices coloured from a selected run, hotspots on merge, click → bound specs with outcome). Persistence is flat
files under `~/.bobcat/monitor`. Supervisor with `BOBCAT_RUN_TAG`. No MCP server (CLI queries instead). No
Rider plugin (bobcat#109 unscheduled).

**Wolverine 6.62.1.** `WolverineFx.Bobcat` (`WolverineSpec`, `CritterStackSpec`, ~70 vocabulary members incl.
DCB asserts), `WolverineFx.Bobcat.Http` (Alba), `WolverineFx.Bobcat.EventModel` with **`write-specs`** (one spec
per board example, deterministic, into a sibling `{Model}.Specs` project). `WolverineEventModelSource` derives
slices from handler chains and HTTP chains (GET → Query); `DiscoveredEventModelDefinitions` auto-registers
declarations. Commands `event-model` (JSON / PUT to a console), `describe-event-model` (tree by domain/chapter
with provenance), **`scaffold`** (declared-only slices → store-agnostic skeletons, never overwrites, notice
codes). Store-agnostic `[WriteModel]`, `[ReadModel]`, `[DeciderFunction]`, `[Emits]`, `[SlicePattern]`,
`[Storage]`. Docs: `docs/guide/testing-with-bobcat.md`, `docs/tutorials/event-modeling.md` (still has review
markers and documents a Stoat `plan-from-model` command that exists only on an unpushed branch). Dogfood vehicle:
`src/Samples/Bobcat/BankAccountES` (four sources, planted disagreement).

**CritterWatch 1.2.2.** `/event-model` folds Observed (from `ObservedSliceProjection`) and Derived (each
service's manifest pushed at activation) through `EventModelDescriptor.Merge`. Renders four lanes, five patterns
plus unclassified, multi-entry marks, aggregates with identity type, HTTP routes on triggers, cross-slice
chevrons, chapter bands, **evidence dots from Bobcat's monitor** (green/red/drift/no-spec, stale dimming, run-vs-
model pairing warning), provenance badges (observed wedge, hotspot sticky, `≠` disagreement with both claims),
model-level hotspot row, staleness badge. **Drill-down** from every element into runtime: trigger → HTTP chain,
handler → handler page, event → Event Store Explorer, read model → projection detail, aggregate → Streams,
command → message page; right-click Trace / Query documents. Slice cards on handler, endpoint, event and
projection pages. Embedded (inner-loop) mode on an ancillary store. **Not rendered:** Given/When/Then text or
examples, screens, field-level flow, per-slice dead-letter or saga links, metrics overlay (#1622, 1.3),
cross-service view (#1619, 1.3). Canvas image/Mermaid export exists only for `?type=` lifecycle views. **No
event-model MCP tool** (families: alerts, health, traces, sagas, routing, documents, dead letters, projections,
event query, SQL, tenants, compaction).

**CritterWatch beyond the Event Model page.** The Event Model canvas is one screen of a console whose other screens
are the runtime half of the comparison, and most of them are cross-service by construction:
- **Topology** (Messaging Explorer): every route in the fleet as source service → message type → broker →
  destination service, in four renderings of one dataset: Table, force-directed Graph, Sankey **Flow** weighted by
  throughput, and a layered **Architecture** view. Nodes are services and brokers, message types ride the edges;
  Msgs/hr, DLQ/hr and active alerts per route; message-type and broker drawers; runtime-observed **causation
  chains**; a modular-monolith reading that names each handler class behind one service node.
- **Workflow**: give it a type and it traces it across **every** monitored service into one Flow Graph built from
  three sources, inferred (code signatures), observed (runtime causation and event appends) and confirmed (both),
  with a provenance legend, per-service compound nodes, depth control, gaps list and clickable nodes. The
  **per-instance lookup** stitches all correlated traces for one saga or correlation id into "what happened", and
  the graph then fuses **observed** (solid) with **still to come** (dashed). Toolbar: Copy as Mermaid, SVG, PNG.
- **Conversations**: one real request across services, captured from Wolverine's own `ActivitySource` with no
  tracing backend, drawn as a **Why** causal graph (ServiceInsight-style, failed red, recovered ↻) and a **When**
  compacted Gantt with real gap markers. Failed messages are replayed or discarded inline through the same
  dead-letter machinery. Every span links to the handler chain, HTTP endpoint, gRPC method, message type, saga
  instance, stream, schedule, and to the **Event Model focused on that span's slice**; "Events this message
  appended" opens the Event Store Explorer on the causation id. Completeness notices say when hops are missing
  and which edges are inferred. Workflow and Conversations cross-link both ways (edge → the conversations that
  traversed it; conversation → its path lit on the workflow map).
- **Saga flow**: what the saga declares beside what its instances were seen to do (►/◆/✓), with instance counts
  per step and "last seen" positions; one instance's path lit on the flow; "based on N instances" honesty.
- **Projection Stepper**: replay a projection over a stream, a stream slice or a DCB tag query with the
  service's own projection code, one tab per aggregate instance, before/after Monaco diff per event, play/scrub.
- **Service pages**: Workflow neighborhood (edges crossing the service boundary, observed marked ◆), mini metrics
  dashboard, cluster/nodes/agents, brokers, tenants. **HTTP chain pages**: a Cause & Effect neighborhood plus the
  slice card and generated code. **Durability grid** with inbox/outbox/scheduled sparklines per message database.
  Dashboard, Activity Timeline and Audit Log, Dead Letters with failure groups, Message Routing explanation ("why
  does it route there", also over MCP and CLI), Event Store, Document Store and EF Core explorers, Grafana board.
- **Agents** get the same views as JSON through the MCP server and CLI (conversations with observed/inferred
  edges and completeness, workflow Mermaid, routing explanations, sagas, dead letters, projections, lifecycle).

**ai-skills 1.18.0 and Stoat.** Five `critterstack-sdd-*` skills encode board → import → write-specs → review →
scaffold → implement → describe. Stoat has a `slice` node kind (bound specs green *is* done), `BOBCAT_RUN_TAG`
correlation and its own Event Model canvas on the same renderer. No board → plan command exists.

**CritterCrush.** The committed sample pins Bobcat 0.27.3 and uses the retired `.emodel.yaml` path; README still
describes `.feature` files. The live end-to-end checkouts are uncommitted scratch folders. No CritterWatch
wiring in any CritterCrush checkout.

---

## 3. Comparison

### 3.1 Where the spec lives and who owns the truth

| | Source of truth | Direction | Roles come from |
|---|---|---|---|
| prooph board | the board (SaaS); local files are "a read replica" | board → code via agents; status and details written back over MCP | the modeller |
| EM-Studio | the board; `slice.json` per slice is the agent's "source of truth" during a build | board → code via agents; "Inverse Event Modeling" agent reads code → model | the modeller (fields typed) |
| EventCatalog | MDX files in git, generated from registries or hand-written | both ("keep the registry, add the map"); Studio canvas → agent → MDX | documented, never derived from code |
| AxonIQ | code + fixtures; EMN as an incubating model format | model → Axon 5 code (demo); Discovery code → model (preview) | the modeller |
| Cratis | Studio canvas / `.play` script → generated C# | model → code | the modeller |
| **Critter Stack** | **the code**, overlaid by declarations; board import is a one-way projection (design D1 "never round-trips") | board → stubs + specs (deterministic) → scaffold → code → derived model → console | **derived from chains, specs and the store; declared only for what code cannot express** |

The Critter Stack is the only one where the model is *mostly derived* and where a declaration can be
*contradicted* by code (the `≠` badge). Everyone else treats drift as something an agent should notice.

### 3.2 The loop

| Step | prooph board | EM-Studio | EventCatalog | AxonIQ | Cratis | Critter Stack |
|---|---|---|---|---|---|---|
| Model authoring | canvas (6 types, auto-connected) | canvas (typed fields, screens, storylines) | MDX / canvas (Studio) | EMN XML / Miro | Studio canvas / `.play` | **C# fluent or attributes**; or import |
| Examples | markdown + YAML on slice | typed GWT with field examples | `triggers[].condition` only | GWT fixtures in Java | scenario classes | **ordinary C# tests** rendered as GWT |
| Example → executable | **model-level** play functions, pinned expectations, headless runner | **agent writes a test per scenario** | none | hand-written | agent / Screenplay | **deterministic `write-specs`**, then red specs drive implementation |
| Code generation | Cody (secondary); agents | agents via build kits (Node, Supabase, Axon, Cratis C#, …) | none | demo | Studio codegen, Screenplay | **`scaffold`** skeletons from declared-only slices (store-agnostic) |
| Work tracking | slice status, milestones, Hill Chart, time tracking | slice status drives the agent loop; forecasting | ADRs, draft/proposed/accepted | – | – | **Stoat** slice nodes, `BOBCAT_RUN_TAG` evidence |
| Living docs | board + snapshots + diffs | board + git extension + snapshots | the site + `architecture.html` | – | – | `describe-event-model` text; Bobcat HTML; CritterWatch canvas |
| Runtime evidence | none | none | none (custom tools can query APM) | Console graphs, not model-bound | none | **Observed rung on the model; Topology, Workflow, Conversations, saga flows and Projection Stepper across the fleet; drill-down from any slice element** |
| AI surface | MCP (~30 tools) + spec-stream + skills | MCP (~50 tools) + CLI loop + skills | MCP (22 read + 13 canvas) + agents + skills | demo agents | MCP in Screenplay | **skills + Stoat MCP**; CritterWatch MCP has no event-model tool; Bobcat exposes CLI queries |

### 3.3 Executable-spec semantics, side by side

- **prooph**: the spec is executable *against the model* (TypeScript play functions), not against the product.
  Strength: red/green before any code; weakness: a second implementation of the rules that must be kept honest.
- **EM-Studio / Cratis kit / Rails kit**: the spec is a *prompt*; the agent produces the test. Strength: any
  stack; weakness: nothing guarantees one test per example or that the test asserts what the board says.
- **Axon, Emmett, Alberto, Equinox, Ogooreck**: typed GWT libraries, hand-written, no link to a model.
- **Critter Stack**: the spec is an *ordinary test* that is also the model's evidence; generated deterministically
  from the board's examples, bound to a slice by identity, folded into the model by a source generator, and its
  verdict is rendered on the canvas with provenance. Nobody else has the "spec outranks derived for the roles it
  claims" rule or the identity audit.

### 3.4 Visualization matrix

| Capability | prooph board v2 | EM-Studio | EventCatalog | AxonIQ Console | Kurrent Navigator | **Bobcat UI / CritterWatch** |
|---|---|---|---|---|---|---|
| Event Modeling timeline (lanes × slices) | yes, auto-connected | yes, spreadsheet-like | **no** (flows with lanes by team/domain) | no | no | **yes**, four lanes, five patterns, chapter bands |
| Chapters / domains navigation | chapter overview, unified timeline, previews | chapters, contexts, planning filters | domains/systems, 3 zoom levels | – | – | chapter bands; no chapter/domain filter on CW page; name/pattern filters |
| Given/When/Then visible on canvas | in slice details, Exploration Mode results | Spec Lane with scenarios | no | no | no | **identity + verdict only**, link out to Bobcat page |
| Field-level data flow | types per element; no trail | **Data Trail**, Information Completeness, `validate_model` | Field Usage table | no | no | **no** |
| Screens / wireframes | HTML wireframes, Connect Mode | sketches, HTML/CSS, Figma, Lovable | no | no | no | **no** (Wireframe lane holds triggers) |
| Status / planning overlay | arrow style by slice status, Hill Chart, donuts | status filters, forecasting | draft/deprecated banners, Studio status | – | – | **spec verdict dots**, Stoat node state (separate canvas) |
| Provenance / drift | changelog, snapshots diff | board history, git revisions, Inverse EM | version diffs, breaking-change agent | – | – | **per-role rungs, `≠` disagreement with both claims, hotspots, stale badge** |
| Runtime overlay on the model | none | none | none | message-flow graph, handler latency, DLQ (not model-bound) | per-correlation stream swimlanes with causation (not model-bound) | **observed wedge per slice; drill-down to chains, streams, projections, messages; metrics overlay on the canvas planned (#1622)** |
| Fleet message topology | no | no | declared L2/L3 service/message graph | **yes**, runtime message flow | no | **yes**: Table / Graph / Sankey / Architecture, throughput and DLQ per route, causation chains |
| One request, end to end | no | no | no | no | **yes**, swimlane per stream for one correlation | **yes**: Conversations Why graph + When Gantt, inline replay; Workflow per-instance "what happened" with still-to-come |
| Declared vs observed flow | status-styled arrows (planning state) | status (planning state) | no | no | no | **Workflow** inferred/observed/confirmed edges; **saga flow** ►/◆/✓ |
| Presentation / playback | **Presentation Mode**, Exploration Mode | Narrative Mode (Miro), prototyping | flow walkthrough | – | – | Conversations When timeline; Projection Stepper play/scrub; no story mode for the Event Model |
| Export | workspace JSON only | PNG, snapshots, JSON/YAML/Toon/Emlang/Esdm, EventCatalog, git | Mermaid, embed, **single HTML**, Studio PNG | – | – | Workflow graph Copy as Mermaid / SVG / PNG; run exports (CTRF/JUnit/NDJSON/HTML); dead-letter and document CSV/JSON; **no Event Model canvas image or Mermaid**; `describe-event-model` text |
| Cross-service / fleet | one workspace, many contexts as lanes | contexts + TIMELINE_REFERENCE | federation across catalogs | per application | per cluster | **Topology, Workflow and Conversations are fleet-wide**; the Event Model canvas is per service, its fleet fold being replaced (#1619) |
| Embedding elsewhere | deep links | snapshot links | iframes, Backstage | – | – | slice cards on handler/endpoint/event/projection pages |

### 3.5 Interchange

| Format | Owner | Shape | Schema | GWT | Fields | We read | We write |
|---|---|---|---|---|---|---|---|
| EM Spec JSON / config.json | Nebulit | slices with commands/events/readmodels/specifications | Draft-07, MIT, unversioned | yes | yes | **yes** | no |
| eventmodelers board backup | Nebulit | nodes + metadata + timelineData | none | yes | yes | **yes** | no |
| emlang (Nebulit export) | Nebulit | `slices:` → `steps:` t/c/e/v/x, `tests:` | none | yes (docs say "no tests"; fixtures disagree) | props | **yes** | no |
| emlang (project) | independent, MIT | same grammar, Go linter, HTML diagram | spec v1.0.0 | yes | props | likely | no |
| EMN | Holisticon | XML + OMG DI, JSON Schema/Avro types, instance values | incubating | examples as instance values | yes | no | no |
| ESDM | Golo Roden | YAML per element, GWT extension, linter | yes | yes | yes | no | no |
| Mermaid `eventmodeling` | Mermaid 11.15+ | text diagram, four patterns, data blocks | grammar | no | inline data | – | no |
| EventCatalog MDX | Boyne | domains/services/messages/flows | frontmatter schema + linter | no | schemas | no | no |
| prooph workspace JSON | prooph | chapters/lanes/slices/elements | none | in markdown | TS types | no | no |
| Cratis Screenplay `.play` | Cratis | text DSL | ? | ? | ? | no | no |

### 3.6 Licensing and commercial shape

prooph board: free 3 seats, €6/seat, on-prem Enterprise, SaaS closed. EM-Studio: no public pricing, licence-gated
codegen, CC BY-NC tooling, coaching bundles. EventCatalog: BSL core, free under $10M, $6k–$25k/yr. AxonIQ:
Apache framework, commercial Console. Cratis: MIT framework, paid Studio seats. Kurrent: source-available DB,
proprietary Navigator. Critter Stack: MIT libraries, CritterWatch commercial, Bobcat free; tooling is libraries
and CLIs rather than a SaaS canvas.

### 3.7 CritterWatch's visualization screens against their nearest equivalents

The canvases compete with one CritterWatch screen. The rest of the console has no equivalent in the Event Modeling
tools at all; its competitors are observability and framework consoles.

| CritterWatch screen | Question it answers | Nearest equivalent elsewhere | Difference |
|---|---|---|---|
| Event Model canvas | what the system is, with provenance and spec evidence | prooph board, EM-Studio, Cratis Studio canvases | theirs is authored; ours is derived + declared + specified + observed, and every element drills into runtime |
| Topology (Table / Graph / Sankey / Architecture) | which services produce and handle which messages over which brokers | AxonIQ Console Message Flow; EventCatalog L2/L3 visualiser | Axon is runtime but JVM and one application; EventCatalog is declared frontmatter with no traffic; ours is runtime-observed with throughput, DLQ and alerts per route |
| Workflow flow graph | where does this type fit across every service | EventCatalog Flows (hand-authored); Spring Modulith module diagrams (code-derived) | ours unions code structure with observed causation and marks confirmed edges; per-instance fusion of observed vs still-to-come has no peer |
| Conversations (Why / When) | what one request actually did across services | Kurrent Navigator Visualize (streams of one correlation); Jaeger/Zipkin trace views; ServiceInsight (NServiceBus) | no tracing backend needed; messages not spans as the unit; inline replay from the graph; links into the Event Model slice |
| Saga flow | what the saga declares vs what instances did | none in the surveyed tools (Axon has saga state, no flow) | declared/observed/both edges with instance counts |
| Projection Stepper | what did this projection do at version N | Kurrent Navigator projection management; Axon processor control | neither replays with before/after diffs per event |
| Durability grid, Dead Letters, Scheduled | is anything stuck | AxonIQ Console DLQ; Grafana | failure groups across the fleet; replay from inside a conversation |
| Message Routing explanation | why does this message route there | none | ordered source chain, also over MCP and CLI |
| Event Store / Document Store / EF Core explorers | what is in the stores | Kurrent Navigator stream browser; Rails Event Store browser | multi-store, multi-tenant, linked from spans and slices |

What this means for the comparison: the Event Modeling tools draw **one** picture, the design, and keep it current by
process (status, changelog, agents). CritterWatch draws the design (Event Model), the structure (Topology, Workflow)
and the behaviour (Conversations, saga flow, stepper) from the running fleet and links them. The gap is only on the
design picture, where the authored canvases carry fields, screens and scenarios we do not yet render.

---

## 4. Where the Critter Stack is ahead, behind, and simply different

**Ahead (unique or best in class).**
- Derived model from real chains plus store, with per-role provenance and rendered disagreements.
- Observed rung and runtime drill-down from the model into streams, projections, chains and dead letters.
- A fleet-wide runtime visualization suite nobody in the Event Modeling space has: Topology in four renderings,
  the Workflow graph with inferred/observed/confirmed edges and per-instance replay, Conversations with inline
  recovery, declared-versus-observed saga flows and the Projection Stepper, all cross-linked and all exposed to
  agents over MCP and CLI.
- Deterministic board → specs → stubs → scaffold pipeline; specs are ordinary tests in the developer's runner.
- Store-agnostic scaffolds (Marten/Polecat/Fisher/in-memory) and the in-memory prototyping store.
- A coordination layer (Stoat) whose unit of work *is* the slice and whose evidence is the spec run.
- Everything is .NET-native; the only other .NET claimant with a canvas is Cratis.

**Behind (they have it, we do not).**
- Field shapes and example rows in the model, and the field-level **Data Trail** / Information Completeness
  check that falls out of them (EM-Studio, Miro toolkit). Our import drops board props on purpose.
- Scenarios visible *on the canvas* (prooph slice details and Exploration results; EM-Studio Spec Lane). We show
  identity and verdict and link out.
- A browser-side "run the model before code" mode (prooph Exploration Mode). Our nearest equivalent is the
  in-memory store plus `write-specs` red specs, which needs a build.
- Screens / wireframes in the model (both canvases; Cratis Studio).
- Export of the model to anything: image, Mermaid `eventmodeling`, EM Spec JSON, EventCatalog, single-file HTML
  living doc (EventCatalog's `architecture.html` is a good target shape).
- An event-model MCP tool surface. prooph (~30 tools), EM-Studio (~50), EventCatalog (22 + 13) all expose the
  model to agents; CritterWatch's MCP exposes everything *except* the model, Bobcat exposes CLI queries only.
- A build kit in the eventmodelers.ai ecosystem. The CLI's stack list has Cratis C# and "Looking for adopters".
- Catalog-style governance: breaking-change detection against documented consumers, fitness functions, change
  detection webhooks (EventCatalog). We have `SpecIdentityAudit` and disagreement hotspots, nothing on
  message-schema evolution.
- Slice status as a first-class planning state on the canvas with forecasting (both boards). Stoat holds this,
  but on a separate canvas and only when a plan exists.
- Multi-chapter overview and cross-context views **on the Event Model canvas** (prooph Chapter Overview,
  EM-Studio TIMELINE_REFERENCE, EventCatalog L1–L3 levels). CW #1619 replaces the canvas's "Whole fleet" fold;
  Topology and Workflow already cover the fleet for structure and behaviour.

**Different by choice (not gaps, but worth restating because the field went the other way).**
- The board is *not* the source of truth here; code is, declarations overlay it, import is one-way (D1). Every
  competitor now says the board is the truth and the agent must keep code in line. Our bet is that the derived
  model cannot rot; theirs is that the canvas is where non-developers can live.
- We generate tests deterministically and let the agent write *implementation*; they let the agent write both.
- We have no SaaS canvas. Both boards monetise seats on a canvas; we monetise the console that *reads* the model.

---

## 5. Candidate directions (for Jeremy to pick from; none filed)

Ordered by how directly the research supports them. Each is a direction, not a design.

1. **Field shapes and examples on the JasperFx descriptor.** Unlocks: typed stubs from import instead of
   field-less records, a Data Trail / completeness hotspot ("view field no event provides"), examples rendered
   on the CritterWatch and Bobcat canvases, and a lossless EM Spec export. This is the single structural gap the
   10/5 handoff already named and that every canvas competitor has.
2. **Scenarios (Given/When/Then + example rows) on the descriptor, or a Bobcat-side hover.** Cheapest visible
   win on the canvas: show the spec's steps where competitors show them, instead of identity + dot.
3. **Export the model**: Mermaid `eventmodeling` text (now in Mermaid core), EM Spec JSON (schema is MIT),
   EventCatalog (EM-Studio already ships that export, so docs teams expect it), and a single-file HTML living doc
   from `describe-event-model` + the renderer. All are projections out, consistent with D1.
4. **An event-model MCP tool in CritterWatch and/or Bobcat** (`get_event_model`, `get_slice`, `slice_coverage`,
   `hotspots`, `disagreements`). Every competitor's agent story starts here; ours starts from the CLI.
5. **A Critter Stack build kit for `@eventmodelers/cli`** (stack = Wolverine + Marten/Polecat/Fisher + Bobcat)
   whose build skill runs `write-specs` and `scaffold` instead of asking the agent to write tests. It would be
   the only kit in that ecosystem with deterministic specs. Licence friction: the CLI and kits are CC BY-NC.
6. **Metrics overlay on the Event Model canvas and its cross-service replacement** (CW #1622, #1619, already
   planned for 1.3). Topology, Workflow and Conversations already carry the fleet; these bring that evidence onto
   the design picture, which is where the canvases compete.
7. **Import the other formats** cheaply: EMN instance values, ESDM, the independent emlang project. Low cost,
   signals neutrality while the Munich foundation sorts out a standard.
8. **Reconcile the emlang "no tests" wording** with EM-Studio (our fixtures carry `tests:`); and refresh the
   CritterCrush sample to Bobcat 1.x (retired `.emodel.yaml`, stale README), and remove `stoat plan-from-model`
   from the Wolverine tutorial until it exists.
9. **Module verification + diagram** (wolverine#5404, open) remains the Spring Modulith parity item.

Not recommended from this research: a hosted canvas of our own (two funded competitors, Miro and Studio ecosystems
already there), a model-level play-function runtime (prooph's; it duplicates the rules), or round-tripping edits
back to a board (D1).

---

## 6. Corrections to prior assumptions

- eventmodelers.ai / EM-Studio is Nebulit GmbH (Dilger); Dymitruk is partner and co-host, not owner. The
  `project_next_event_model_fluent_api_in_jasperfx` memory calls it "the Event Modeling (eventmodeling.ai)
  platform" — the singular domain is a dormant 2023 stub.
- "emlang" is two things: Nebulit's export (which Bobcat reads) and an independent MIT project with a Go CLI.
- EventCatalog's Starter/Scale plans are gone; v5 is one BSL product with a revenue-based free tier.
- prooph components are deprecated since 2019; prooph board is the live product and Cody is secondary.
- Modellus does not exist as an event-modeling tool; "Modellution" is a placeholder site. oNote is gone;
  EvidentSource is its successor.
- Mermaid has a native `eventmodeling` diagram since 11.15 (May 2026).

## 7. Sources (primary)

prooph: prooph-board.com · flow.prooph-board.com/docs (SPA; text pulled via browser) · book.prooph-board.com ·
github.com/proophboard/{cody-engine,spec-stream,spec-modeling,skills,cody-play} · sasaprolic.com (2018-08-21).
EM-Studio: eventmodelers.ai · app.eventmodelers.ai/llms-full.txt · github.com/Nebulit-GmbH/Eventmodelers-Build-Kits ·
github.com/dilgerma/event-modeling-spec · registry.npmjs.org/@eventmodelers/cli · github.com/Cratis/Eventmodelers-Build-Kit-CSharp ·
eventmodeling.org · adaptechgroup.com.
EventCatalog: eventcatalog.dev/docs, /blog, /pricing · github.com/event-catalog/{eventcatalog,generators,agents}.
Others: axoniq.io blog + docs · holixon.io/emn · esdm.io · emlang-project.github.io · mermaid.js.org/syntax/eventmodeling ·
flathub io.kurrent.navigator · github.com/event-driven-io/emmett · github.com/codest-be/alberto · cratis.io ·
evidentsource.com · kiro.dev · github.com/github/spec-kit · docs.spring.io/spring-modulith · nuget.org (Reqnroll, Eventuous, Alberto, Sekiban, Cratis).
Local: `~/code/CritterWatch/.claude/notes/DESIGN-2026-08-20-spec-driven-development.md`,
`DESIGN-2026-08-26-inner-loop-provenance-and-embedded.md`, `~/code/jasperfx/docs/event-modeling/*`,
`~/code/bobcat/docs/{bobcat-tool,agents/event-model}.md`, `docs/guide/testing-with-bobcat.md`,
`docs/tutorials/event-modeling.md`, `docs/guide/command-line.md`, `~/code/CritterWatch/docs/ui/event-modeling.md`,
`~/code/ai-skills/skills/critterstack-sdd-*`.
