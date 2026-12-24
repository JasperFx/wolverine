# Critter Stack documentation review

Prepared 2026-12-08 for offline review. Every repository below is checked out on its latest `main` or `master` under `~/code`, so the links open the local files.

**What's listed:** documentation that was added or changed since 2026-11-01, the start of the .NET 11 work. That covers `docs/`, READMEs and the ai-skills `SKILL.md` files.

**What's left out:** generated copies (ai-skills `docs/skills/`, the jasperfx.net copy of the critterstack docs), test fixtures, CHANGELOGs, agent notes and design or spike folders.

**Suggested order:**

1. The `<!-- Jeremy to review -->` markers.
2. New pages.
3. Pages with major changes (40 or more lines).
4. Moderate changes (10 to 39 lines), if there's time.

Minor changes are folded away in each section.

**Still in flight when this file was written:**
- ~~a Wolverine docs snippet resync~~: merged as #6305 (only the source-link line numbers on 5 pages changed) and pulled into `~/code/wolverine`;
- ~~the polecat#1184 fix~~: mitigation merged as polecat#1199 (MARS off on the edge leg, TRX uploads) and pulled into `~/code/polecat`. The issue stays open, because the root cause looks like SqlClient's Linux network layer with MARS on.

Both are merged and pulled.

**Decisions waiting on you that these docs touch:**
- ~~Actors: their own WolverineFx.Actors package, or stay in core.~~ Decided: they move to WolverineFx.Actors (#6309, in CI when this was written). The actors pages will change with it.
- Wolverine.Http defaults:
  - a ProblemDetails 404 by default;
  - `BindAsync` on by default;
  - what a missing claim or cookie does;
  - a warning for `[RawBody]`.
- OpenAPI operationIds: `Class_Method`, as in rc.9, or `Class.Method`.


## At a glance

| Product | Checkout | Branch and head | Review markers | New | Major | Moderate | Minor |
|---|---|---|---:|---:|---:|---:|---:|
| Wolverine 7.0 | `~/code/wolverine` | `main` at 6f960db0e, 2026-12-08 | 54 | 54 | 111 | 72 | 49 |
| Marten 10 | `~/code/marten` | `master` at def655077, 2026-12-07 | 0 | 16 | 55 | 32 | 32 |
| Polecat 6 | `~/code/polecat` | `main` at 34f59c1, 2026-12-07 | 0 | 11 | 27 | 17 | 15 |
| Fisher 2 | `~/code/fisher` | `main` at bd66217, 2026-12-07 | 0 | 7 | 19 | 14 | 23 |
| JasperFx 3 | `~/code/jasperfx` | `main` at de25182f, 2026-12-07 | 8 | 19 | 7 | 7 | 7 |
| Weasel 10 | `~/code/weasel` | `master` at 9816788, 2026-12-07 | 0 | 4 | 4 | 10 | 10 |
| Bobcat 1.3 | `~/code/bobcat` | `main` at 4568b97, 2026-12-07 | 2 | 13 | 10 | 4 | 7 |
| critterstack 1.0 | `~/code/critterstack` | `main` at c5e9b7d, 2026-12-07 | 64 | 21 | 0 | 0 | 0 |
| CritterWatch 2.0 | `~/code/CritterWatch` | `main` at 2bcdfcab1, 2026-12-08 | 0 | 4 | 20 | 13 | 18 |
| ai-skills (.NET 11) | `~/code/ai-skills` | `main` at 7bc9eeb, 2026-12-07 | 0 | 29 | 73 | 46 | 26 |
| CritterStackSamples | `~/code/CritterStackSamples` | `main` at 7bd071e, 2026-12-07 | 0 | 40 | 4 | 3 | 0 |
| jasperfx.net website | `~/code/jasperfx-net` | `main` at fad5634, 2026-12-02 | 0 | 24 | 6 | 4 | 55 |
| Alba 9 | `~/code/alba` | `master` at 917477f, 2026-11-11 | 0 | 0 | 0 | 0 | 0 |

## 1. `<!-- Jeremy to review -->` markers (128)

These are spots the agents marked as needing your eye. Remove each marker once you're happy with the text.


**Wolverine 7.0**

- [ ] [docs/guide/command-line.md:381](docs/guide/command-line.md#L381) (under "Exporting the Event Model")
- [ ] [docs/guide/command-line.md:394](docs/guide/command-line.md#L394) (under "What the derived model says about a slice"): the new `Shapes` label text and the `Labels` row in the table below
- [ ] [docs/guide/command-line.md:407](docs/guide/command-line.md#L407) (under "What the derived model says about a slice")
- [ ] [docs/guide/durability/actors.md:25](docs/guide/durability/actors.md#L25) (under "Turning Actors On")
- [ ] [docs/guide/durability/actors.md:69](docs/guide/durability/actors.md#L69) (under "Turning Actors On")
- [ ] [docs/guide/durability/actors.md:199](docs/guide/durability/actors.md#L199) (under "How the State Is Kept")
- [ ] [docs/guide/durability/actors.md:269](docs/guide/durability/actors.md#L269) (under "Event-Sourced Actors")
- [ ] [docs/guide/durability/actors.md:403](docs/guide/durability/actors.md#L403) (under "Describing Actor Types")
- [ ] [docs/guide/durability/sqlserver.md:313](docs/guide/durability/sqlserver.md#L313) (under "Sql Server Messaging Transport")
- [ ] [docs/guide/handlers/persistence.md:775](docs/guide/handlers/persistence.md#L775) (under "What the Event Model reads off a DCB handler")
- [ ] [docs/guide/http/conditional-requests.md:3](docs/guide/http/conditional-requests.md#L3) (under "Conditional Requests")
- [ ] [docs/guide/http/conditional-requests.md:14](docs/guide/http/conditional-requests.md#L14) (under "The Version Member")
- [ ] [docs/guide/http/conditional-requests.md:46](docs/guide/http/conditional-requests.md#L46) (under "Reads")
- [ ] [docs/guide/http/conditional-requests.md:86](docs/guide/http/conditional-requests.md#L86) (under "Writes")
- [ ] [docs/guide/http/conditional-requests.md:181](docs/guide/http/conditional-requests.md#L181) (under "Turning it on everywhere")
- [ ] [docs/guide/http/conditional-requests.md:200](docs/guide/http/conditional-requests.md#L200) (under "OpenAPI")
- [ ] [docs/guide/http/conneg.md:194](docs/guide/http/conneg.md#L194) (under "RFC 9110 Content Negotiation")
- [ ] [docs/guide/http/conneg.md:252](docs/guide/http/conneg.md#L252) (under "Reading the request by Content-Type")
- [ ] [docs/guide/http/conneg.md:306](docs/guide/http/conneg.md#L306) (under "Turning it on for the application")
- [ ] [docs/guide/http/endpoints.md:339](docs/guide/http/endpoints.md#L339) (under "A ProblemDetails Body for a Missing Resource")
- [ ] [docs/guide/http/endpoints.md:417](docs/guide/http/endpoints.md#L417) (under "A ProblemDetails Body for a Missing Resource")
- [ ] [docs/guide/http/generated-clients.md:3](docs/guide/http/generated-clients.md#L3) (under "Generated Clients")
- [ ] [docs/guide/http/generated-clients.md:27](docs/guide/http/generated-clients.md#L27) (under "The OpenAPI Document")
- [ ] [docs/guide/http/generated-clients.md:57](docs/guide/http/generated-clients.md#L57) (under "The OpenAPI Document")
- [ ] [docs/guide/http/generated-clients.md:82](docs/guide/http/generated-clients.md#L82) (under "Generating a Kiota Client")
- [ ] [docs/guide/http/generated-clients.md:119](docs/guide/http/generated-clients.md#L119) (under "Creating the Client")
- [ ] [docs/guide/http/generated-clients.md:157](docs/guide/http/generated-clients.md#L157) (under "Calling Endpoints")
- [ ] [docs/guide/http/generated-clients.md:355](docs/guide/http/generated-clients.md#L355) (under "Union Responses")
- [ ] [docs/guide/http/generated-clients.md:464](docs/guide/http/generated-clients.md#L464) (under "What Shapes the Generated Client")
- [ ] [docs/guide/http/generated-clients.md:482](docs/guide/http/generated-clients.md#L482) (under "NSwag and Refit")
- [ ] [docs/guide/http/generated-clients.md:492](docs/guide/http/generated-clients.md#L492) (under "NSwag and Refit")
- [ ] [docs/guide/http/headers.md:78](docs/guide/http/headers.md#L78) (under "Binding a Header to an Array or List")
- [ ] [docs/guide/http/metadata.md:121](docs/guide/http/metadata.md#L121) (under "Swashbuckle and Wolverine")
- [ ] [docs/guide/http/metadata.md:128](docs/guide/http/metadata.md#L128) (under "Operation Ids, Summaries and Tags {#operation-id}")
- [ ] [docs/guide/http/parameter-binding.md:3](docs/guide/http/parameter-binding.md#L3) (under "Claims, Cookies and BindAsync")
- [ ] [docs/guide/http/parameter-binding.md:11](docs/guide/http/parameter-binding.md#L11) (under "Claims")
- [ ] [docs/guide/http/parameter-binding.md:40](docs/guide/http/parameter-binding.md#L40) (under "Cookies")
- [ ] [docs/guide/http/parameter-binding.md:68](docs/guide/http/parameter-binding.md#L68) (under "BindAsync")
- [ ] [docs/guide/http/patch.md:3](docs/guide/http/patch.md#L3) (under "PATCH and Partial Updates")
- [ ] [docs/guide/http/patch.md:18](docs/guide/http/patch.md#L18) (under "JSON Merge Patch")
- [ ] [docs/guide/http/patch.md:53](docs/guide/http/patch.md#L53) (under "JSON Merge Patch")
- [ ] [docs/guide/http/patch.md:106](docs/guide/http/patch.md#L106) (under "JSON Patch")
- [ ] [docs/guide/http/problemdetails.md:127](docs/guide/http/problemdetails.md#L127) (under "Using ProblemDetails")
- [ ] [docs/guide/http/problemdetails.md:222](docs/guide/http/problemdetails.md#L222) (under "ProblemDetails for a Missing Resource")
- [ ] [docs/guide/http/raw-body.md:3](docs/guide/http/raw-body.md#L3) (under "Raw Request Body")
- [ ] [docs/guide/http/raw-body.md:53](docs/guide/http/raw-body.md#L53) (under "Streaming the Body")
- [ ] [docs/guide/http/raw-body.md:109](docs/guide/http/raw-body.md#L109) (under "Content Types")
- [ ] [docs/guide/http/raw-body.md:135](docs/guide/http/raw-body.md#L135) (under "Raw Bytes and a JSON Model Together")
- [ ] [docs/guide/http/streaming.md:86](docs/guide/http/streaming.md#L86) (under "Streaming an IAsyncEnumerable")
- [ ] [docs/guide/http/streaming.md:178](docs/guide/http/streaming.md#L178) (under "Streaming an IAsyncEnumerable")
- [ ] [docs/guide/http/streaming.md:213](docs/guide/http/streaming.md#L213) (under "Streaming an IAsyncEnumerable")
- [ ] [docs/guide/migration.md:58](docs/guide/migration.md#L58) (under "At a glance: settings & APIs that changed in 7.0")
- [ ] [docs/guide/migration.md:320](docs/guide/migration.md#L320) (under "OpenAPI operation ids, summaries and tags in 7.0 {#openapi-operation-ids-summaries-and-tags-in-7-0}")
- [ ] [docs/tutorials/event-modeling.md:859](docs/tutorials/event-modeling.md#L859) (under "Seeing the Model"): (no 7.0 badge on this tip yet)

**JasperFx 3**

- [ ] [docs/event-modeling/declaring.md:378](../jasperfx/docs/event-modeling/declaring.md#L378) (under "Fields")
- [ ] [docs/event-modeling/declaring.md:597](../jasperfx/docs/event-modeling/declaring.md#L597) (under "Importing a board in the domain's language")
- [ ] [docs/event-modeling/declaring.md:621](../jasperfx/docs/event-modeling/declaring.md#L621) (under "Importing a board in the domain's language")
- [ ] [docs/event-modeling/declaring.md:635](../jasperfx/docs/event-modeling/declaring.md#L635) (under "Importing a board in the domain's language")
- [ ] [docs/event-modeling/declaring.md:641](../jasperfx/docs/event-modeling/declaring.md#L641) (under "Importing a board in the domain's language")
- [ ] [docs/event-modeling/declaring.md:645](../jasperfx/docs/event-modeling/declaring.md#L645) (under "Importing a board in the domain's language")
- [ ] [docs/event-modeling/descriptors.md:198](../jasperfx/docs/event-modeling/descriptors.md#L198) (under "Shapes")
- [ ] [docs/event-modeling/descriptors.md:323](../jasperfx/docs/event-modeling/descriptors.md#L323) (under "Labels")

**Bobcat 1.3**

- [ ] [docs/bobcat-tool.md:1177](../bobcat/docs/bobcat-tool.md#L1177) (under "A board in the domain's language {#domain-language}")
- [ ] [docs/bobcat-tool.md:1219](../bobcat/docs/bobcat-tool.md#L1219) (under "A board in the domain's language {#domain-language}")

**critterstack 1.0**

- [ ] [README.md:11](../critterstack/README.md#L11) (under "critterstack")
- [ ] [README.md:19](../critterstack/README.md#L19) (under "critterstack")
- [ ] [README.md:20](../critterstack/README.md#L20) (under "critterstack")
- [ ] [docs/guide/configuration.md:95](../critterstack/docs/guide/configuration.md#L95) (under "Plans and sessions")
- [ ] [docs/guide/configuration.md:98](../critterstack/docs/guide/configuration.md#L98) (under "Plans and sessions")
- [ ] [docs/guide/configuration.md:111](../critterstack/docs/guide/configuration.md#L111) (under "Spoken updates")
- [ ] [docs/guide/configuration.md:129](../critterstack/docs/guide/configuration.md#L129) (under "The command-line tools")
- [ ] [docs/guide/configuration.md:140](../critterstack/docs/guide/configuration.md#L140) (under "The command-line tools")
- [ ] [docs/guide/event-model.md:144](../critterstack/docs/guide/event-model.md#L144) (under "`critterstack import-event-model`")
- [ ] [docs/guide/event-model.md:146](../critterstack/docs/guide/event-model.md#L146) (under "`critterstack import-event-model`")
- [ ] [docs/guide/event-model.md:152](../critterstack/docs/guide/event-model.md#L152) (under "`critterstack import-event-model`")
- [ ] [docs/guide/event-model.md:181](../critterstack/docs/guide/event-model.md#L181) (under "A board in the domain's language")
- [ ] [docs/guide/event-model.md:183](../critterstack/docs/guide/event-model.md#L183) (under "A board in the domain's language")
- [ ] [docs/guide/event-model.md:187](../critterstack/docs/guide/event-model.md#L187) (under "A board in the domain's language")
- [ ] [docs/guide/index.md:31](../critterstack/docs/guide/index.md#L31) (under "What it actually holds")
- [ ] [docs/guide/index.md:35](../critterstack/docs/guide/index.md#L35) (under "What it actually holds")
- [ ] [docs/guide/index.md:36](../critterstack/docs/guide/index.md#L36) (under "What it actually holds")
- [ ] [docs/guide/index.md:72](../critterstack/docs/guide/index.md#L72) (under "Where to next")
- [ ] [docs/guide/index.md:74](../critterstack/docs/guide/index.md#L74) (under "Where to next")
- [ ] [docs/guide/index.md:78](../critterstack/docs/guide/index.md#L78) (under "Where to next")
- [ ] [docs/guide/installation.md:55](../critterstack/docs/guide/installation.md#L55) (under "Install")
- [ ] [docs/guide/installation.md:57](../critterstack/docs/guide/installation.md#L57) (under "Install")
- [ ] [docs/guide/installation.md:69](../critterstack/docs/guide/installation.md#L69) (under "Install")
- [ ] [docs/guide/installation.md:97](../critterstack/docs/guide/installation.md#L97) (under "Keep it running at login")
- [ ] [docs/guide/lead-work-queue.md:236](../critterstack/docs/guide/lead-work-queue.md#L236) (under "Supervising with the event stream {#event-stream}")
- [ ] [docs/guide/lead-work-queue.md:238](../critterstack/docs/guide/lead-work-queue.md#L238) (under "Supervising with the event stream {#event-stream}")
- [ ] [docs/guide/people.md:31](../critterstack/docs/guide/people.md#L31) (under "Who you are")
- [ ] [docs/guide/people.md:40](../critterstack/docs/guide/people.md#L40) (under "Light, dark or the system's")
- [ ] [docs/guide/people.md:239](../critterstack/docs/guide/people.md#L239) (under "The merge policy")
- [ ] [docs/guide/people.md:261](../critterstack/docs/guide/people.md#L261) (under "Merge when green")
- [ ] [docs/guide/plans.md:500](../critterstack/docs/guide/plans.md#L500) (under "An issue's pull requests")
- [ ] [docs/guide/plans.md:506](../critterstack/docs/guide/plans.md#L506) (under "Checks that may be cancelled")
- [ ] [docs/guide/plans.md:507](../critterstack/docs/guide/plans.md#L507) (under "Checks that may be cancelled")
- [ ] [docs/guide/plans.md:515](../critterstack/docs/guide/plans.md#L515) (under "Checks that may be cancelled")
- [ ] [docs/guide/progress.md:82](../critterstack/docs/guide/progress.md#L82) (under "What shows it")
- [ ] [docs/guide/progress.md:87](../critterstack/docs/guide/progress.md#L87) (under "Spoken updates")
- [ ] [docs/guide/progress.md:88](../critterstack/docs/guide/progress.md#L88) (under "Spoken updates")
- [ ] [docs/guide/progress.md:125](../critterstack/docs/guide/progress.md#L125) (under "Events, the browser, a voice each, quiet hours")
- [ ] [docs/guide/release-notes.md:6](../critterstack/docs/guide/release-notes.md#L6) (under "Release notes")
- [ ] [docs/guide/release-notes.md:214](../critterstack/docs/guide/release-notes.md#L214) (under "critterstack 0.5.0 (unreleased)")
- [ ] [docs/guide/release-notes.md:225](../critterstack/docs/guide/release-notes.md#L225) (under "critterstack 0.5.0 (unreleased)")
- [ ] [docs/guide/release-notes.md:227](../critterstack/docs/guide/release-notes.md#L227) (under "critterstack 0.5.0 (unreleased)")
- [ ] [docs/guide/release-notes.md:270](../critterstack/docs/guide/release-notes.md#L270) (under "critterstack 0.5.0 (unreleased)")
- [ ] [docs/guide/release-notes.md:402](../critterstack/docs/guide/release-notes.md#L402) (under "The surface")
- [ ] [docs/guide/release-notes.md:403](../critterstack/docs/guide/release-notes.md#L403) (under "The surface")
- [ ] [docs/guide/release-notes.md:406](../critterstack/docs/guide/release-notes.md#L406) (under "The surface")
- [ ] [docs/guide/release-notes.md:409](../critterstack/docs/guide/release-notes.md#L409) (under "The surface")
- [ ] [docs/guide/release-notes.md:410](../critterstack/docs/guide/release-notes.md#L410) (under "The surface")
- [ ] [docs/reference/cli.md:3](../critterstack/docs/reference/cli.md#L3) (under "Command-line reference")
- [ ] [docs/reference/cli.md:226](../critterstack/docs/reference/cli.md#L226) (under "`critterstack model plan` {#critterstack-model-plan}")
- [ ] [docs/reference/events.md:118](../critterstack/docs/reference/events.md#L118) (under "Merge when green {#kinds-merge}")
- [ ] [docs/reference/events.md:127](../critterstack/docs/reference/events.md#L127) (under "Merge when green {#kinds-merge}")
- [ ] [docs/reference/mcp-tools.md:67](../critterstack/docs/reference/mcp-tools.md#L67) (under "Authoring")
- [ ] [docs/reference/mcp-tools.md:75](../critterstack/docs/reference/mcp-tools.md#L75) (under "Authoring")
- [ ] [docs/reference/mcp-tools.md:216](../critterstack/docs/reference/mcp-tools.md#L216) (under "Relaying a person's decision — 12 tools {#relay}")
- [ ] [docs/reference/mcp-tools.md:231](../critterstack/docs/reference/mcp-tools.md#L231) (under "Repositories — 16 tools {#repositories}")
- [ ] [docs/reference/mcp-tools.md:263](../critterstack/docs/reference/mcp-tools.md#L263) (under "Merging when green — 2 tools {#merging}")
- [ ] [docs/reference/mcp-tools.md:271](../critterstack/docs/reference/mcp-tools.md#L271) (under "Merging when green — 2 tools {#merging}")
- [ ] [docs/reference/progress.md:130](../critterstack/docs/reference/progress.md#L130) (under "Report {#report}")
- [ ] [docs/reference/rest-api.md:213](../critterstack/docs/reference/rest-api.md#L213) (under "Merge when green {#merge-request}")
- [ ] [docs/reference/rest-api.md:223](../critterstack/docs/reference/rest-api.md#L223) (under "Merge when green {#merge-request}")
- [ ] [docs/reference/rest-api.md:404](../critterstack/docs/reference/rest-api.md#L404) (under "Repositories")
- [ ] [docs/reference/rest-api.md:406](../critterstack/docs/reference/rest-api.md#L406) (under "Repositories")
- [ ] [docs/reference/rest-api.md:423](../critterstack/docs/reference/rest-api.md#L423) (under "Spoken updates")

## 2. Changed documentation, by product


## Wolverine 7.0

### New pages (54)

- [ ] [docs/errors/ambiguous-handler-chain-exception.md](docs/errors/ambiguous-handler-chain-exception.md): 39 lines, last changed 2026-12-05
- [ ] [docs/errors/apply-item-exception.md](docs/errors/apply-item-exception.md): 39 lines, last changed 2026-12-05
- [ ] [docs/errors/cross-tenant-write-exception.md](docs/errors/cross-tenant-write-exception.md): 26 lines, last changed 2026-12-05
- [ ] [docs/errors/database-batch-command-exception.md](docs/errors/database-batch-command-exception.md): 28 lines, last changed 2026-12-05
- [ ] [docs/errors/handler-invocation-exception.md](docs/errors/handler-invocation-exception.md): 40 lines, last changed 2026-12-05
- [ ] [docs/errors/indeterminate-routes-exception.md](docs/errors/indeterminate-routes-exception.md): 40 lines, last changed 2026-12-05
- [ ] [docs/errors/indeterminate-saga-state-id-exception.md](docs/errors/indeterminate-saga-state-id-exception.md): 34 lines, last changed 2026-12-05
- [ ] [docs/errors/index.md](docs/errors/index.md): 66 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-entity-load-usage-exception.md](docs/errors/invalid-entity-load-usage-exception.md): 40 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-handler-exception.md](docs/errors/invalid-handler-exception.md): 33 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-listener-configuration-exception.md](docs/errors/invalid-listener-configuration-exception.md): 28 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-pulsar-uri-exception.md](docs/errors/invalid-pulsar-uri-exception.md): 38 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-saga-exception.md](docs/errors/invalid-saga-exception.md): 35 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-service-location-exception.md](docs/errors/invalid-service-location-exception.md): 33 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-wolverine-signalr-operation-exception.md](docs/errors/invalid-wolverine-signalr-operation-exception.md): 34 lines, last changed 2026-12-05
- [ ] [docs/errors/lightweight-saga-storage-exception.md](docs/errors/lightweight-saga-storage-exception.md): 28 lines, last changed 2026-12-05
- [ ] [docs/errors/message-too-large-exception.md](docs/errors/message-too-large-exception.md): 40 lines, last changed 2026-12-05
- [ ] [docs/errors/missing-deduplication-id-exception.md](docs/errors/missing-deduplication-id-exception.md): 43 lines, last changed 2026-12-05
- [ ] [docs/errors/missing-named-connection-strings-exception.md](docs/errors/missing-named-connection-strings-exception.md): 34 lines, last changed 2026-12-05
- [ ] [docs/errors/missing-pre-built-types-exception.md](docs/errors/missing-pre-built-types-exception.md): 40 lines, last changed 2026-12-05
- [ ] [docs/errors/projection-catch-up-timeout-exception.md](docs/errors/projection-catch-up-timeout-exception.md): 27 lines, last changed 2026-12-05
- [ ] [docs/errors/recurring-schedule-paused-exception.md](docs/errors/recurring-schedule-paused-exception.md): 28 lines, last changed 2026-12-05
- [ ] [docs/errors/required-data-missing-exception.md](docs/errors/required-data-missing-exception.md): 42 lines, last changed 2026-12-05
- [ ] [docs/errors/saga-concurrency-exception.md](docs/errors/saga-concurrency-exception.md): 42 lines, last changed 2026-12-05
- [ ] [docs/errors/send-rejected-exception.md](docs/errors/send-rejected-exception.md): 36 lines, last changed 2026-12-05
- [ ] [docs/errors/sqs-message-too-large-exception.md](docs/errors/sqs-message-too-large-exception.md): 44 lines, last changed 2026-12-05
- [ ] [docs/errors/tenant-database-braked-exception.md](docs/errors/tenant-database-braked-exception.md): 30 lines, last changed 2026-12-05
- [ ] [docs/errors/tenant-partition-exception.md](docs/errors/tenant-partition-exception.md): 38 lines, last changed 2026-12-05
- [ ] [docs/errors/tenanted-inbox-write-exception.md](docs/errors/tenanted-inbox-write-exception.md): 32 lines, last changed 2026-12-05
- [ ] [docs/errors/unknown-aggregate-exception.md](docs/errors/unknown-aggregate-exception.md): 42 lines, last changed 2026-12-05
- [ ] [docs/errors/unknown-broker-tenant-exception.md](docs/errors/unknown-broker-tenant-exception.md): 41 lines, last changed 2026-12-05
- [ ] [docs/errors/unknown-saga-exception.md](docs/errors/unknown-saga-exception.md): 36 lines, last changed 2026-12-05
- [ ] [docs/errors/unpartitioned-tenant-table-exception.md](docs/errors/unpartitioned-tenant-table-exception.md): 38 lines, last changed 2026-12-05
- [ ] [docs/errors/wolverine-request-reply-exception.md](docs/errors/wolverine-request-reply-exception.md): 42 lines, last changed 2026-12-05
- [ ] [docs/errors/wolverine-required-exception.md](docs/errors/wolverine-required-exception.md): 41 lines, last changed 2026-12-05
- [ ] [docs/errors/wolverine-schema-exception.md](docs/errors/wolverine-schema-exception.md): 39 lines, last changed 2026-12-05
- [ ] [docs/errors/wolverine-sns-transport-exception.md](docs/errors/wolverine-sns-transport-exception.md): 29 lines, last changed 2026-12-05
- [ ] [docs/errors/wolverine-sqs-transport-exception.md](docs/errors/wolverine-sqs-transport-exception.md): 31 lines, last changed 2026-12-05
- [ ] [docs/guide/analyzers/index.md](docs/guide/analyzers/index.md): 40 lines, last changed 2026-11-16
- [ ] [docs/guide/analyzers/wolv0001.md](docs/guide/analyzers/wolv0001.md): 45 lines, last changed 2026-12-05
- [ ] [docs/guide/analyzers/wolv0002.md](docs/guide/analyzers/wolv0002.md): 32 lines, last changed 2026-12-05
- [ ] [docs/guide/analyzers/wolv0003.md](docs/guide/analyzers/wolv0003.md): 30 lines, last changed 2026-12-05
- [ ] [docs/guide/analyzers/wolv0004.md](docs/guide/analyzers/wolv0004.md): 22 lines, last changed 2026-12-05
- [ ] [docs/guide/durability/actors.md](docs/guide/durability/actors.md): 461 lines, last changed 2026-12-08
- [ ] [docs/guide/durability/event-sourced-sagas.md](docs/guide/durability/event-sourced-sagas.md): 360 lines, last changed 2026-12-05
- [ ] [docs/guide/durability/marten/read-your-writes.md](docs/guide/durability/marten/read-your-writes.md): 111 lines, last changed 2026-11-23
- [ ] [docs/guide/durability/node-roles.md](docs/guide/durability/node-roles.md): 218 lines, last changed 2026-11-17
- [ ] [docs/guide/http/conditional-requests.md](docs/guide/http/conditional-requests.md): 205 lines, last changed 2026-12-07
- [ ] [docs/guide/http/generated-clients.md](docs/guide/http/generated-clients.md): 496 lines, last changed 2026-12-07
- [ ] [docs/guide/http/parameter-binding.md](docs/guide/http/parameter-binding.md): 111 lines, last changed 2026-12-07
- [ ] [docs/guide/http/patch.md](docs/guide/http/patch.md): 170 lines, last changed 2026-12-07
- [ ] [docs/guide/http/raw-body.md](docs/guide/http/raw-body.md): 200 lines, last changed 2026-12-07
- [ ] [docs/guide/messaging/scheduled-cancellation.md](docs/guide/messaging/scheduled-cancellation.md): 514 lines, last changed 2026-12-06
- [ ] [docs/introduction/from-orleans-and-akka.md](docs/introduction/from-orleans-and-akka.md): 277 lines, last changed 2026-12-07

### Major changes, 40 or more lines (111)

- [ ] [docs/guide/migration.md](docs/guide/migration.md): 1571 lines changed, last 2026-12-07
- [ ] [docs/guide/durability/sagas.md](docs/guide/durability/sagas.md): 1350 lines changed, last 2026-12-06
- [ ] [docs/guide/command-line.md](docs/guide/command-line.md): 832 lines changed, last 2026-12-07
- [ ] [docs/guide/messaging/transports/kafka.md](docs/guide/messaging/transports/kafka.md): 654 lines changed, last 2026-12-06
- [ ] [docs/guide/durability/marten/event-sourcing.md](docs/guide/durability/marten/event-sourcing.md): 574 lines changed, last 2026-12-06
- [ ] [docs/guide/logging.md](docs/guide/logging.md): 453 lines changed, last 2026-12-06
- [ ] [docs/guide/testing.md](docs/guide/testing.md): 413 lines changed, last 2026-12-05
- [ ] [docs/tutorials/event-modeling.md](docs/tutorials/event-modeling.md): 377 lines changed, last 2026-12-07
- [ ] [docs/guide/messaging/transports/mqtt.md](docs/guide/messaging/transports/mqtt.md): 374 lines changed, last 2026-11-23
- [ ] [docs/tutorials/cqrs-with-marten.md](docs/tutorials/cqrs-with-marten.md): 350 lines changed, last 2026-12-05
- [ ] [docs/guide/messaging/transports/nats.md](docs/guide/messaging/transports/nats.md): 342 lines changed, last 2026-11-23
- [ ] [docs/guide/http/deduplication.md](docs/guide/http/deduplication.md): 312 lines changed, last 2026-11-24
- [ ] [docs/guide/durability/marten/process-manager-via-handlers.md](docs/guide/durability/marten/process-manager-via-handlers.md): 304 lines changed, last 2026-12-05
- [ ] [docs/guide/http/validation.md](docs/guide/http/validation.md): 297 lines changed, last 2026-12-07
- [ ] [docs/guide/messaging/partitioning.md](docs/guide/messaging/partitioning.md): 278 lines changed, last 2026-11-24
- [ ] [docs/guide/handlers/error-handling.md](docs/guide/handlers/error-handling.md): 272 lines changed, last 2026-12-05
- [ ] [docs/guide/durability/sqlserver.md](docs/guide/durability/sqlserver.md): 242 lines changed, last 2026-12-07
- [ ] [docs/guide/testing-with-bobcat.md](docs/guide/testing-with-bobcat.md): 241 lines changed, last 2026-12-06
- [ ] [docs/guide/durability/postgresql.md](docs/guide/durability/postgresql.md): 240 lines changed, last 2026-12-05
- [ ] [docs/guide/messaging/transports/pulsar.md](docs/guide/messaging/transports/pulsar.md): 234 lines changed, last 2026-12-05
- [ ] [docs/guide/durability/marten/distribution.md](docs/guide/durability/marten/distribution.md): 228 lines changed, last 2026-11-23
- [ ] [docs/guide/messaging/transports/signalr.md](docs/guide/messaging/transports/signalr.md): 224 lines changed, last 2026-12-05
- [ ] [docs/guide/http/querystring.md](docs/guide/http/querystring.md): 218 lines changed, last 2026-11-23
- [ ] [docs/guide/http/endpoints.md](docs/guide/http/endpoints.md): 212 lines changed, last 2026-12-07
- [ ] [docs/guide/http/marten.md](docs/guide/http/marten.md): 209 lines changed, last 2026-12-07
- [ ] [docs/guide/durability/polecat/event-sourcing.md](docs/guide/durability/polecat/event-sourcing.md): 191 lines changed, last 2026-12-06
- [ ] [docs/guide/durability/fisher/index.md](docs/guide/durability/fisher/index.md): 183 lines changed, last 2026-12-06
- [ ] [docs/guide/messaging/listeners.md](docs/guide/messaging/listeners.md): 181 lines changed, last 2026-12-06
- [ ] [docs/guide/durability/index.md](docs/guide/durability/index.md): 177 lines changed, last 2026-12-05
- [ ] [docs/guide/codegen.md](docs/guide/codegen.md): 161 lines changed, last 2026-11-23
- [ ] [docs/tutorials/ping-pong.md](docs/tutorials/ping-pong.md): 159 lines changed, last 2026-12-05
- [ ] [docs/guide/durability/leadership-and-troubleshooting.md](docs/guide/durability/leadership-and-troubleshooting.md): 156 lines changed, last 2026-11-30
- [ ] [docs/guide/http/multi-tenancy.md](docs/guide/http/multi-tenancy.md): 154 lines changed, last 2026-12-05
- [ ] [docs/guide/http/exception-handling.md](docs/guide/http/exception-handling.md): 148 lines changed, last 2026-12-06
- [ ] [docs/guide/messaging/recurring.md](docs/guide/messaging/recurring.md): 148 lines changed, last 2026-12-05
- [ ] [docs/guide/durability/dead-letter-storage.md](docs/guide/durability/dead-letter-storage.md): 146 lines changed, last 2026-12-07
- [ ] [docs/guide/durability/managing.md](docs/guide/durability/managing.md): 143 lines changed, last 2026-12-05
- [ ] [docs/guide/handlers/index.md](docs/guide/handlers/index.md): 140 lines changed, last 2026-12-05
- [ ] [docs/guide/http/problemdetails.md](docs/guide/http/problemdetails.md): 138 lines changed, last 2026-12-07
- [ ] [docs/guide/http/conneg.md](docs/guide/http/conneg.md): 137 lines changed, last 2026-12-07
- [ ] [docs/guide/http/streaming.md](docs/guide/http/streaming.md): 135 lines changed, last 2026-12-07
- [ ] [docs/guide/messaging/transports/sqs/index.md](docs/guide/messaging/transports/sqs/index.md): 131 lines changed, last 2026-12-05
- [ ] [docs/guide/grpc/samples.md](docs/guide/grpc/samples.md): 119 lines changed, last 2026-12-05
- [ ] [docs/guide/aspire.md](docs/guide/aspire.md): 118 lines changed, last 2026-12-05
- [ ] [docs/guide/durability/idempotency.md](docs/guide/durability/idempotency.md): 118 lines changed, last 2026-11-24
- [ ] [docs/guide/http/integration.md](docs/guide/http/integration.md): 118 lines changed, last 2026-12-05
- [ ] [docs/guide/runtime.md](docs/guide/runtime.md): 115 lines changed, last 2026-12-06
- [ ] [docs/tutorials/leader-election.md](docs/tutorials/leader-election.md): 115 lines changed, last 2026-11-23
- [ ] [docs/guide/aot.md](docs/guide/aot.md): 114 lines changed, last 2026-11-28
- [ ] [docs/guide/messaging/message-bus.md](docs/guide/messaging/message-bus.md): 113 lines changed, last 2026-12-05
- [ ] [docs/introduction/getting-started.md](docs/introduction/getting-started.md): 112 lines changed, last 2026-12-05
- [ ] [docs/guide/durability/efcore/multi-tenancy.md](docs/guide/durability/efcore/multi-tenancy.md): 109 lines changed, last 2026-12-05
- [ ] [docs/guide/http/metadata.md](docs/guide/http/metadata.md): 105 lines changed, last 2026-12-07
- [ ] [docs/guide/handlers/batching.md](docs/guide/handlers/batching.md): 104 lines changed, last 2026-11-23
- [ ] [docs/guide/durability/efcore/transactional-middleware.md](docs/guide/durability/efcore/transactional-middleware.md): 103 lines changed, last 2026-12-05
- [ ] [docs/guide/handlers/persistence.md](docs/guide/handlers/persistence.md): 98 lines changed, last 2026-12-07
- [ ] [docs/guide/messaging/transports/rabbitmq/deadletterqueues.md](docs/guide/messaging/transports/rabbitmq/deadletterqueues.md): 96 lines changed, last 2026-12-07
- [ ] [docs/guide/messaging/transports/gcp-pubsub/index.md](docs/guide/messaging/transports/gcp-pubsub/index.md): 93 lines changed, last 2026-12-05
- [ ] [docs/guide/runtime/encryption.md](docs/guide/runtime/encryption.md): 93 lines changed, last 2026-11-24
- [ ] [docs/tutorials/middleware-migration.md](docs/tutorials/middleware-migration.md): 91 lines changed, last 2026-11-23
- [ ] [docs/guide/durability/marten/event-forwarding.md](docs/guide/durability/marten/event-forwarding.md): 87 lines changed, last 2026-12-05
- [ ] [docs/guide/messaging/transports/rabbitmq/index.md](docs/guide/messaging/transports/rabbitmq/index.md): 83 lines changed, last 2026-12-05
- [ ] [docs/guide/messaging/transports/rabbitmq/performance.md](docs/guide/messaging/transports/rabbitmq/performance.md): 83 lines changed, last 2026-11-23
- [ ] [docs/guide/messaging/transports/sqs/performance.md](docs/guide/messaging/transports/sqs/performance.md): 83 lines changed, last 2026-11-23
- [ ] [docs/guide/handlers/middleware.md](docs/guide/handlers/middleware.md): 81 lines changed, last 2026-12-05
- [ ] [docs/guide/messaging/transports/gcp-pubsub/listening.md](docs/guide/messaging/transports/gcp-pubsub/listening.md): 80 lines changed, last 2026-11-23
- [ ] [docs/guide/grpc/index.md](docs/guide/grpc/index.md): 79 lines changed, last 2026-12-05
- [ ] [docs/tutorials/mediator.md](docs/tutorials/mediator.md): 79 lines changed, last 2026-12-05
- [ ] [docs/guide/samples.md](docs/guide/samples.md): 77 lines changed, last 2026-12-05
- [ ] [docs/guide/durability/marten/transactional-middleware.md](docs/guide/durability/marten/transactional-middleware.md): 73 lines changed, last 2026-12-05
- [ ] [docs/guide/grpc/multi-tenancy.md](docs/guide/grpc/multi-tenancy.md): 72 lines changed, last 2026-11-23
- [ ] [docs/tutorials/vertical-slice-architecture.md](docs/tutorials/vertical-slice-architecture.md): 70 lines changed, last 2026-11-23
- [ ] [docs/guide/durability/marten/multi-tenancy.md](docs/guide/durability/marten/multi-tenancy.md): 69 lines changed, last 2026-12-05
- [ ] [docs/guide/http/policies.md](docs/guide/http/policies.md): 65 lines changed, last 2026-12-07
- [ ] [docs/guide/messaging/transports/azureservicebus/performance.md](docs/guide/messaging/transports/azureservicebus/performance.md): 65 lines changed, last 2026-11-23
- [ ] [docs/guide/durability/claim-checks.md](docs/guide/durability/claim-checks.md): 64 lines changed, last 2026-11-23
- [ ] [docs/guide/durability/oracle.md](docs/guide/durability/oracle.md): 64 lines changed, last 2026-11-23
- [ ] [docs/guide/handlers/discovery.md](docs/guide/handlers/discovery.md): 64 lines changed, last 2026-11-23
- [ ] [docs/guide/messages.md](docs/guide/messages.md): 64 lines changed, last 2026-11-23
- [ ] [docs/guide/durability/mysql.md](docs/guide/durability/mysql.md): 63 lines changed, last 2026-11-23
- [ ] [docs/guide/grpc/client.md](docs/guide/grpc/client.md): 60 lines changed, last 2026-11-27
- [ ] [docs/guide/serverless.md](docs/guide/serverless.md): 59 lines changed, last 2026-11-23
- [ ] [docs/guide/http/headers.md](docs/guide/http/headers.md): 57 lines changed, last 2026-12-07
- [ ] [docs/guide/messaging/transports/azureservicebus/deadletterqueues.md](docs/guide/messaging/transports/azureservicebus/deadletterqueues.md): 57 lines changed, last 2026-11-30
- [ ] [docs/guide/configuration.md](docs/guide/configuration.md): 55 lines changed, last 2026-12-05
- [ ] [docs/guide/durability/efcore/sagas.md](docs/guide/durability/efcore/sagas.md): 55 lines changed, last 2026-12-05
- [ ] [docs/guide/http/integration-testing.md](docs/guide/http/integration-testing.md): 55 lines changed, last 2026-12-05
- [ ] [docs/guide/durability/connection-budgets.md](docs/guide/durability/connection-budgets.md): 54 lines changed, last 2026-11-23
- [ ] [docs/guide/messaging/transports/redis.md](docs/guide/messaging/transports/redis.md): 54 lines changed, last 2026-11-23
- [ ] [docs/guide/grpc/contracts.md](docs/guide/grpc/contracts.md): 52 lines changed, last 2026-12-05
- [ ] [docs/guide/messaging/transports/azureservicebus/session-identifiers.md](docs/guide/messaging/transports/azureservicebus/session-identifiers.md): 52 lines changed, last 2026-11-23
- [ ] [docs/guide/durability/marten/inbox.md](docs/guide/durability/marten/inbox.md): 51 lines changed, last 2026-12-05
- [ ] [docs/guide/grpc/streaming.md](docs/guide/grpc/streaming.md): 51 lines changed, last 2026-12-05
- [ ] [docs/guide/messaging/transports/azureservicebus/interoperability.md](docs/guide/messaging/transports/azureservicebus/interoperability.md): 51 lines changed, last 2026-11-23
- [ ] [docs/guide/messaging/transports/local.md](docs/guide/messaging/transports/local.md): 51 lines changed, last 2026-11-23
- [ ] [docs/tutorials/command-line-diagnostics.md](docs/tutorials/command-line-diagnostics.md): 51 lines changed, last 2026-11-23
- [ ] [docs/guide/http/as-parameters.md](docs/guide/http/as-parameters.md): 50 lines changed, last 2026-11-23
- [ ] [docs/guide/http/transport.md](docs/guide/http/transport.md): 50 lines changed, last 2026-11-23
- [ ] [docs/guide/messaging/transports/azureservicebus/multi-tenancy.md](docs/guide/messaging/transports/azureservicebus/multi-tenancy.md): 50 lines changed, last 2026-11-23
- [ ] [docs/guide/messaging/transports/sqs/interoperability.md](docs/guide/messaging/transports/sqs/interoperability.md): 50 lines changed, last 2026-11-23
- [ ] [docs/guide/http/antiforgery.md](docs/guide/http/antiforgery.md): 47 lines changed, last 2026-11-11
- [ ] [docs/guide/messaging/transports/azureservicebus/scheduled.md](docs/guide/messaging/transports/azureservicebus/scheduled.md): 46 lines changed, last 2026-12-05
- [ ] [docs/guide/diagnostics.md](docs/guide/diagnostics.md): 45 lines changed, last 2026-12-05
- [ ] [docs/guide/messaging/transports/azureservicebus/listening.md](docs/guide/messaging/transports/azureservicebus/listening.md): 45 lines changed, last 2026-11-23
- [ ] [docs/guide/grpc/handlers.md](docs/guide/grpc/handlers.md): 42 lines changed, last 2026-11-23
- [ ] [docs/guide/health-checks.md](docs/guide/health-checks.md): 42 lines changed, last 2026-11-23
- [ ] [docs/guide/http/versioning.md](docs/guide/http/versioning.md): 42 lines changed, last 2026-11-23
- [ ] [docs/guide/durability/sqlite.md](docs/guide/durability/sqlite.md): 41 lines changed, last 2026-11-23
- [ ] [docs/tutorials/modular-monolith.md](docs/tutorials/modular-monolith.md): 41 lines changed, last 2026-11-23
- [ ] [docs/guide/durability/marten/fetch-specifications.md](docs/guide/durability/marten/fetch-specifications.md): 40 lines changed, last 2026-11-23
- [ ] [docs/tutorials/interop.md](docs/tutorials/interop.md): 40 lines changed, last 2026-11-23

### Moderate changes, 10 to 39 lines (72)

- [ ] [docs/guide/durability/marten/index.md](docs/guide/durability/marten/index.md): 39 lines, last 2026-12-05
- [ ] [docs/guide/durability/redis.md](docs/guide/durability/redis.md): 38 lines, last 2026-11-23
- [ ] [docs/tutorials/middleware.md](docs/tutorials/middleware.md): 37 lines, last 2026-12-05
- [ ] [docs/guide/handlers/side-effects.md](docs/guide/handlers/side-effects.md): 36 lines, last 2026-11-23
- [ ] [docs/guide/http/security.md](docs/guide/http/security.md): 36 lines, last 2026-12-07
- [ ] [docs/guide/messaging/transports/gcp-pubsub/customisation.md](docs/guide/messaging/transports/gcp-pubsub/customisation.md): 36 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/sns.md](docs/guide/messaging/transports/sns.md): 36 lines, last 2026-11-23
- [ ] [docs/guide/durability/polecat/event-forwarding.md](docs/guide/durability/polecat/event-forwarding.md): 35 lines, last 2026-11-23
- [ ] [docs/tutorials/from-mvc.md](docs/tutorials/from-mvc.md): 35 lines, last 2026-11-23
- [ ] [docs/guide/durability/efcore/query-plans.md](docs/guide/durability/efcore/query-plans.md): 34 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/index.md](docs/guide/messaging/transports/index.md): 33 lines, last 2026-11-23
- [ ] [docs/tutorials/from-minimal-api.md](docs/tutorials/from-minimal-api.md): 33 lines, last 2026-11-23
- [ ] [docs/guide/durability/cosmosdb.md](docs/guide/durability/cosmosdb.md): 31 lines, last 2026-11-29
- [ ] [docs/guide/handlers/sticky.md](docs/guide/handlers/sticky.md): 31 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/sqs/deadletterqueues.md](docs/guide/messaging/transports/sqs/deadletterqueues.md): 31 lines, last 2026-11-30
- [ ] [docs/guide/durability/azure-blob-storage.md](docs/guide/durability/azure-blob-storage.md): 30 lines, last 2026-11-23
- [ ] [docs/guide/http/middleware.md](docs/guide/http/middleware.md): 29 lines, last 2026-12-07
- [ ] [docs/guide/durability/efcore/migrations.md](docs/guide/durability/efcore/migrations.md): 28 lines, last 2026-11-23
- [ ] [docs/guide/durability/efcore/outbox-and-inbox.md](docs/guide/durability/efcore/outbox-and-inbox.md): 28 lines, last 2026-12-05
- [ ] [docs/guide/durability/marten/operations.md](docs/guide/durability/marten/operations.md): 28 lines, last 2026-12-05
- [ ] [docs/guide/durability/polecat/transactional-middleware.md](docs/guide/durability/polecat/transactional-middleware.md): 28 lines, last 2026-11-23
- [ ] [docs/guide/extensions.md](docs/guide/extensions.md): 28 lines, last 2026-12-07
- [ ] [docs/guide/messaging/transports/azureservicebus/topics.md](docs/guide/messaging/transports/azureservicebus/topics.md): 28 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/rabbitmq/object-management.md](docs/guide/messaging/transports/rabbitmq/object-management.md): 28 lines, last 2026-11-23
- [ ] [docs/tutorials/fsharp.md](docs/tutorials/fsharp.md): 28 lines, last 2026-11-23
- [ ] [docs/guide/durability/marten/sagas.md](docs/guide/durability/marten/sagas.md): 27 lines, last 2026-12-05
- [ ] [docs/guide/durability/efcore/index.md](docs/guide/durability/efcore/index.md): 26 lines, last 2026-11-23
- [ ] [docs/guide/grpc/errors.md](docs/guide/grpc/errors.md): 26 lines, last 2026-12-05
- [ ] [docs/guide/messaging/transports/azureservicebus/index.md](docs/guide/messaging/transports/azureservicebus/index.md): 26 lines, last 2026-11-23
- [ ] [docs/guide/durability/marten/ancillary-stores.md](docs/guide/durability/marten/ancillary-stores.md): 25 lines, last 2026-11-23
- [ ] [docs/guide/durability/amazon-s3.md](docs/guide/durability/amazon-s3.md): 24 lines, last 2026-11-23
- [ ] [docs/guide/durability/efcore/batch-queries.md](docs/guide/durability/efcore/batch-queries.md): 24 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/azureservicebus/conventional-routing.md](docs/guide/messaging/transports/azureservicebus/conventional-routing.md): 24 lines, last 2026-11-11
- [ ] [docs/guide/messaging/transports/sqs/conventional-routing.md](docs/guide/messaging/transports/sqs/conventional-routing.md): 24 lines, last 2026-11-23
- [ ] [docs/guide/migrating-to-wolverine.md](docs/guide/migrating-to-wolverine.md): 24 lines, last 2026-11-23
- [ ] [docs/tutorials/multi-tenancy.md](docs/tutorials/multi-tenancy.md): 24 lines, last 2026-11-23
- [ ] [docs/guide/durability/polecat/distribution.md](docs/guide/durability/polecat/distribution.md): 23 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/sqs/listening.md](docs/guide/messaging/transports/sqs/listening.md): 21 lines, last 2026-11-23
- [ ] [docs/guide/grpc/sagas.md](docs/guide/grpc/sagas.md): 20 lines, last 2026-11-23
- [ ] [docs/guide/http/fisher.md](docs/guide/http/fisher.md): 20 lines, last 2026-11-26
- [ ] [docs/guide/messaging/transports/sqs/fifo-queues.md](docs/guide/messaging/transports/sqs/fifo-queues.md): 20 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/sqs/scheduled.md](docs/guide/messaging/transports/sqs/scheduled.md): 20 lines, last 2026-12-05
- [ ] [docs/guide/http/routing.md](docs/guide/http/routing.md): 19 lines, last 2026-11-23
- [ ] [docs/guide/durability/marten/outbox.md](docs/guide/durability/marten/outbox.md): 18 lines, last 2026-12-05
- [ ] [docs/guide/http/polecat.md](docs/guide/http/polecat.md): 18 lines, last 2026-11-26
- [ ] [docs/guide/http/sagas.md](docs/guide/http/sagas.md): 18 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/gcp-pubsub/deadlettering.md](docs/guide/messaging/transports/gcp-pubsub/deadlettering.md): 18 lines, last 2026-11-23
- [ ] [docs/introduction/best-practices.md](docs/introduction/best-practices.md): 18 lines, last 2026-11-23
- [ ] [docs/guide/http/files.md](docs/guide/http/files.md): 17 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/azureservicebus/emulator.md](docs/guide/messaging/transports/azureservicebus/emulator.md): 17 lines, last 2026-11-23
- [ ] [docs/tutorials/dead-letter-queues.md](docs/tutorials/dead-letter-queues.md): 16 lines, last 2026-12-07
- [ ] [docs/tutorials/railway-programming.md](docs/tutorials/railway-programming.md): 16 lines, last 2026-12-05
- [ ] [docs/guide/grpc/deduplication.md](docs/guide/grpc/deduplication.md): 15 lines, last 2026-11-23
- [ ] [docs/guide/http/json.md](docs/guide/http/json.md): 15 lines, last 2026-11-26
- [ ] [docs/guide/messaging/endpoint-operations.md](docs/guide/messaging/endpoint-operations.md): 14 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/rabbitmq/multi-tenancy.md](docs/guide/messaging/transports/rabbitmq/multi-tenancy.md): 14 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/sqs/large-messages.md](docs/guide/messaging/transports/sqs/large-messages.md): 14 lines, last 2026-11-23
- [ ] [docs/introduction/from-mediatr.md](docs/introduction/from-mediatr.md): 14 lines, last 2026-11-23
- [ ] [docs/guide/handlers/cascading.md](docs/guide/handlers/cascading.md): 13 lines, last 2026-11-23
- [ ] [docs/guide/http/forms.md](docs/guide/http/forms.md): 13 lines, last 2026-11-23
- [ ] [docs/guide/durability/polecat/operations.md](docs/guide/durability/polecat/operations.md): 12 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/rabbitmq/topics.md](docs/guide/messaging/transports/rabbitmq/topics.md): 12 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/sqs/queues.md](docs/guide/messaging/transports/sqs/queues.md): 12 lines, last 2026-11-23
- [ ] [docs/tutorials/idempotency.md](docs/tutorials/idempotency.md): 12 lines, last 2026-11-23
- [ ] [docs/guide/handlers/return-values.md](docs/guide/handlers/return-values.md): 11 lines, last 2026-12-05
- [ ] [docs/guide/messaging/header-propagation.md](docs/guide/messaging/header-propagation.md): 11 lines, last 2026-11-23
- [ ] [docs/guide/messaging/policies.md](docs/guide/messaging/policies.md): 11 lines, last 2026-11-23
- [ ] [docs/guide/messaging/broadcast-to-topic.md](docs/guide/messaging/broadcast-to-topic.md): 10 lines, last 2026-11-23
- [ ] [docs/guide/messaging/expiration.md](docs/guide/messaging/expiration.md): 10 lines, last 2026-12-05
- [ ] [docs/guide/messaging/transports/azureservicebus/object-management.md](docs/guide/messaging/transports/azureservicebus/object-management.md): 10 lines, last 2026-11-23
- [ ] [docs/guide/messaging/transports/gcp-pubsub/conventional-routing.md](docs/guide/messaging/transports/gcp-pubsub/conventional-routing.md): 10 lines, last 2026-11-23
- [ ] [docs/introduction/support-policy.md](docs/introduction/support-policy.md): 10 lines, last 2026-11-23

<details><summary>Minor changes, under 10 lines (49)</summary>

- [README.md](README.md): 2 lines
- [docs/blog/2026-08-conjoined-efcore-tenancy.md](docs/blog/2026-08-conjoined-efcore-tenancy.md): 4 lines
- [docs/guide/ai.md](docs/guide/ai.md): 5 lines
- [docs/guide/durability/efcore/domain-events.md](docs/guide/durability/efcore/domain-events.md): 9 lines
- [docs/guide/durability/efcore/initial-data.md](docs/guide/durability/efcore/initial-data.md): 8 lines
- [docs/guide/durability/efcore/operations.md](docs/guide/durability/efcore/operations.md): 4 lines
- [docs/guide/durability/marten/subscriptions.md](docs/guide/durability/marten/subscriptions.md): 9 lines
- [docs/guide/durability/polecat/ancillary-stores.md](docs/guide/durability/polecat/ancillary-stores.md): 9 lines
- [docs/guide/durability/polecat/inbox.md](docs/guide/durability/polecat/inbox.md): 2 lines
- [docs/guide/durability/polecat/index.md](docs/guide/durability/polecat/index.md): 2 lines
- [docs/guide/durability/polecat/outbox.md](docs/guide/durability/polecat/outbox.md): 8 lines
- [docs/guide/durability/polecat/sagas.md](docs/guide/durability/polecat/sagas.md): 3 lines
- [docs/guide/durability/ravendb.md](docs/guide/durability/ravendb.md): 4 lines
- [docs/guide/handlers/dataannotations-validation.md](docs/guide/handlers/dataannotations-validation.md): 6 lines
- [docs/guide/handlers/fluent-validation.md](docs/guide/handlers/fluent-validation.md): 6 lines
- [docs/guide/handlers/multi-tenancy.md](docs/guide/handlers/multi-tenancy.md): 8 lines
- [docs/guide/http/caching.md](docs/guide/http/caching.md): 2 lines
- [docs/guide/http/index.md](docs/guide/http/index.md): 4 lines
- [docs/guide/http/mediator.md](docs/guide/http/mediator.md): 4 lines
- [docs/guide/http/output-caching.md](docs/guide/http/output-caching.md): 8 lines
- [docs/guide/http/rate-limiting.md](docs/guide/http/rate-limiting.md): 4 lines
- [docs/guide/messaging/exclusive-node-processing.md](docs/guide/messaging/exclusive-node-processing.md): 6 lines
- [docs/guide/messaging/introduction.md](docs/guide/messaging/introduction.md): 5 lines
- [docs/guide/messaging/sending-error-handling.md](docs/guide/messaging/sending-error-handling.md): 4 lines
- [docs/guide/messaging/subscriptions.md](docs/guide/messaging/subscriptions.md): 6 lines
- [docs/guide/messaging/transports/azureservicebus/publishing.md](docs/guide/messaging/transports/azureservicebus/publishing.md): 4 lines
- [docs/guide/messaging/transports/broker-health-probes.md](docs/guide/messaging/transports/broker-health-probes.md): 2 lines
- [docs/guide/messaging/transports/external-tables.md](docs/guide/messaging/transports/external-tables.md): 4 lines
- [docs/guide/messaging/transports/gcp-pubsub/interoperability.md](docs/guide/messaging/transports/gcp-pubsub/interoperability.md): 4 lines
- [docs/guide/messaging/transports/gcp-pubsub/publishing.md](docs/guide/messaging/transports/gcp-pubsub/publishing.md): 8 lines
- [docs/guide/messaging/transports/rabbitmq/conventional-routing.md](docs/guide/messaging/transports/rabbitmq/conventional-routing.md): 7 lines
- [docs/guide/messaging/transports/rabbitmq/interoperability.md](docs/guide/messaging/transports/rabbitmq/interoperability.md): 3 lines
- [docs/guide/messaging/transports/rabbitmq/multiple-brokers.md](docs/guide/messaging/transports/rabbitmq/multiple-brokers.md): 2 lines
- [docs/guide/messaging/transports/rabbitmq/publishing.md](docs/guide/messaging/transports/rabbitmq/publishing.md): 5 lines
- [docs/guide/messaging/transports/sqs/fair-queues.md](docs/guide/messaging/transports/sqs/fair-queues.md): 4 lines
- [docs/guide/messaging/transports/sqs/message-attributes.md](docs/guide/messaging/transports/sqs/message-attributes.md): 7 lines
- [docs/guide/messaging/transports/sqs/publishing.md](docs/guide/messaging/transports/sqs/publishing.md): 2 lines
- [docs/guide/messaging/transports/tcp.md](docs/guide/messaging/transports/tcp.md): 5 lines
- [docs/guide/messaging/unknown.md](docs/guide/messaging/unknown.md): 2 lines
- [docs/guide/runtime/heartbeats.md](docs/guide/runtime/heartbeats.md): 2 lines
- [docs/introduction/what-is-wolverine.md](docs/introduction/what-is-wolverine.md): 2 lines
- [docs/tutorials/concurrency.md](docs/tutorials/concurrency.md): 4 lines
- [docs/tutorials/index.md](docs/tutorials/index.md): 4 lines
- [src/Persistence/Wolverine.EntityFrameworkCore/INTERNALS.md](src/Persistence/Wolverine.EntityFrameworkCore/INTERNALS.md): 2 lines
- [src/Samples/Bobcat/MartenWithProjectAspire/README.md](src/Samples/Bobcat/MartenWithProjectAspire/README.md): 2 lines
- [src/Samples/WolverineCosmosFSharpSample/README.md](src/Samples/WolverineCosmosFSharpSample/README.md): 2 lines
- [src/Samples/WolverineFSharpSample/README.md](src/Samples/WolverineFSharpSample/README.md): 2 lines
- [src/Samples/WolverineMartenAggregateFSharpSample/README.md](src/Samples/WolverineMartenAggregateFSharpSample/README.md): 2 lines
- [src/Samples/WolverineMartenFSharpSample/README.md](src/Samples/WolverineMartenFSharpSample/README.md): 2 lines

</details>

## Marten 10

### New pages (16)

- [ ] [docs/documents/querying/linq/unions.md](../marten/docs/documents/querying/linq/unions.md): 94 lines, last changed 2026-11-23
- [ ] [docs/errors/ambiguous-full-text-index-exception.md](../marten/docs/errors/ambiguous-full-text-index-exception.md): 16 lines, last changed 2026-12-05
- [ ] [docs/errors/bad-linq-expression-exception.md](../marten/docs/errors/bad-linq-expression-exception.md): 34 lines, last changed 2026-12-05
- [ ] [docs/errors/concurrent-update-exception.md](../marten/docs/errors/concurrent-update-exception.md): 25 lines, last changed 2026-12-05
- [ ] [docs/errors/default-tenant-usage-disabled-exception.md](../marten/docs/errors/default-tenant-usage-disabled-exception.md): 23 lines, last changed 2026-12-05
- [ ] [docs/errors/document-id-type-mismatch-exception.md](../marten/docs/errors/document-id-type-mismatch-exception.md): 20 lines, last changed 2026-12-05
- [ ] [docs/errors/index.md](../marten/docs/errors/index.md): 48 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-compiled-query-exception.md](../marten/docs/errors/invalid-compiled-query-exception.md): 27 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-stream-operation-exception.md](../marten/docs/errors/invalid-stream-operation-exception.md): 23 lines, last changed 2026-12-05
- [ ] [docs/errors/marten-command-exception.md](../marten/docs/errors/marten-command-exception.md): 39 lines, last changed 2026-12-05
- [ ] [docs/errors/marten-schema-exception.md](../marten/docs/errors/marten-schema-exception.md): 28 lines, last changed 2026-12-05
- [ ] [docs/errors/session-transaction-unusable-exception.md](../marten/docs/errors/session-transaction-unusable-exception.md): 28 lines, last changed 2026-12-05
- [ ] [docs/errors/stream-type-missing-exception.md](../marten/docs/errors/stream-type-missing-exception.md): 19 lines, last changed 2026-12-05
- [ ] [docs/events/projections/grouping-by-tags.md](../marten/docs/events/projections/grouping-by-tags.md): 177 lines, last changed 2026-12-05
- [ ] [docs/events/rewriting.md](../marten/docs/events/rewriting.md): 286 lines, last changed 2026-11-23
- [ ] [docs/events/shrinking.md](../marten/docs/events/shrinking.md): 117 lines, last changed 2026-11-23

### Major changes, 40 or more lines (55)

- [ ] [docs/migration-guide.md](../marten/docs/migration-guide.md): 1907 lines changed, last 2026-12-07
- [ ] [docs/events/projections/async-daemon.md](../marten/docs/events/projections/async-daemon.md): 920 lines changed, last 2026-11-24
- [ ] [docs/events/natural-keys.md](../marten/docs/events/natural-keys.md): 545 lines changed, last 2026-11-23
- [ ] [docs/events/dcb.md](../marten/docs/events/dcb.md): 523 lines changed, last 2026-12-06
- [ ] [docs/documents/querying/linq/group-join.md](../marten/docs/documents/querying/linq/group-join.md): 436 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/linq/operators.md](../marten/docs/documents/querying/linq/operators.md): 414 lines changed, last 2026-11-23
- [ ] [docs/configuration/multitenancy.md](../marten/docs/configuration/multitenancy.md): 309 lines changed, last 2026-12-07
- [ ] [docs/documents/querying/linq/projections.md](../marten/docs/documents/querying/linq/projections.md): 307 lines changed, last 2026-11-23
- [ ] [docs/documents/sessions.md](../marten/docs/documents/sessions.md): 272 lines changed, last 2026-11-23
- [ ] [docs/configuration/storeoptions.md](../marten/docs/configuration/storeoptions.md): 241 lines changed, last 2026-11-23
- [ ] [docs/configuration/json.md](../marten/docs/configuration/json.md): 230 lines changed, last 2026-11-23
- [ ] [docs/events/projections/rebuilding.md](../marten/docs/events/projections/rebuilding.md): 229 lines changed, last 2026-11-30
- [ ] [docs/events/archiving.md](../marten/docs/events/archiving.md): 211 lines changed, last 2026-11-23
- [ ] [docs/documents/identity.md](../marten/docs/documents/identity.md): 201 lines changed, last 2026-11-23
- [ ] [docs/documents/multi-tenancy.md](../marten/docs/documents/multi-tenancy.md): 201 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/linq/index.md](../marten/docs/documents/querying/linq/index.md): 185 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/linq/child-collections.md](../marten/docs/documents/querying/linq/child-collections.md): 182 lines changed, last 2026-11-23
- [ ] [docs/configuration/cli.md](../marten/docs/configuration/cli.md): 180 lines changed, last 2026-11-23
- [ ] [docs/configuration/hostbuilder.md](../marten/docs/configuration/hostbuilder.md): 173 lines changed, last 2026-11-24
- [ ] [docs/events/projections/multi-stream-projections.md](../marten/docs/events/projections/multi-stream-projections.md): 165 lines changed, last 2026-12-05
- [ ] [docs/events/projections/project-latest.md](../marten/docs/events/projections/project-latest.md): 163 lines changed, last 2026-11-23
- [ ] [docs/documents/concurrency.md](../marten/docs/documents/concurrency.md): 153 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/linq/include.md](../marten/docs/documents/querying/linq/include.md): 147 lines changed, last 2026-11-23
- [ ] [docs/documents/metadata.md](../marten/docs/documents/metadata.md): 145 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/linq/strings.md](../marten/docs/documents/querying/linq/strings.md): 134 lines changed, last 2026-11-23
- [ ] [docs/schema/migrations.md](../marten/docs/schema/migrations.md): 132 lines changed, last 2026-11-23
- [ ] [docs/schema/exporting.md](../marten/docs/schema/exporting.md): 130 lines changed, last 2026-11-23
- [ ] [docs/events/projections/healthchecks.md](../marten/docs/events/projections/healthchecks.md): 123 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/compiled-queries.md](../marten/docs/documents/querying/compiled-queries.md): 118 lines changed, last 2026-11-23
- [ ] [docs/events/optimizing.md](../marten/docs/events/optimizing.md): 113 lines changed, last 2026-11-30
- [ ] [docs/schema/authorization.md](../marten/docs/schema/authorization.md): 112 lines changed, last 2026-11-23
- [ ] [docs/documents/storing.md](../marten/docs/documents/storing.md): 111 lines changed, last 2026-11-23
- [ ] [docs/events/projections/side-effects.md](../marten/docs/events/projections/side-effects.md): 111 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/linq/paging.md](../marten/docs/documents/querying/linq/paging.md): 108 lines changed, last 2026-11-23
- [ ] [docs/events/storage.md](../marten/docs/events/storage.md): 107 lines changed, last 2026-11-23
- [ ] [docs/testing/integration.md](../marten/docs/testing/integration.md): 103 lines changed, last 2026-11-23
- [ ] [docs/configuration/retries.md](../marten/docs/configuration/retries.md): 99 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/query-json.md](../marten/docs/documents/querying/query-json.md): 93 lines changed, last 2026-11-23
- [ ] [docs/events/appending.md](../marten/docs/events/appending.md): 81 lines changed, last 2026-11-23
- [ ] [docs/otel.md](../marten/docs/otel.md): 79 lines changed, last 2026-11-23
- [ ] [docs/events/projections/testing.md](../marten/docs/events/projections/testing.md): 75 lines changed, last 2026-11-29
- [ ] [docs/events/versioning.md](../marten/docs/events/versioning.md): 65 lines changed, last 2026-11-23
- [ ] [docs/events/projections/live-aggregates.md](../marten/docs/events/projections/live-aggregates.md): 63 lines changed, last 2026-11-30
- [ ] [docs/scenarios/command_handler_workflow.md](../marten/docs/scenarios/command_handler_workflow.md): 58 lines changed, last 2026-11-23
- [ ] [docs/diagnostics.md](../marten/docs/diagnostics.md): 54 lines changed, last 2026-11-23
- [ ] [docs/documents/aspnetcore.md](../marten/docs/documents/aspnetcore.md): 52 lines changed, last 2026-11-23
- [ ] [docs/events/projections/event-projections.md](../marten/docs/events/projections/event-projections.md): 52 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/linq/sql.md](../marten/docs/documents/querying/linq/sql.md): 51 lines changed, last 2026-11-23
- [ ] [docs/events/bulk-appending.md](../marten/docs/events/bulk-appending.md): 50 lines changed, last 2026-12-05
- [ ] [docs/events/projections/efcore.md](../marten/docs/events/projections/efcore.md): 49 lines changed, last 2026-11-23
- [ ] [docs/events/projections/conventions.md](../marten/docs/events/projections/conventions.md): 47 lines changed, last 2026-11-23
- [ ] [docs/schema/index.md](../marten/docs/schema/index.md): 47 lines changed, last 2026-12-06
- [ ] [docs/documents/indexing/metadata-indexes.md](../marten/docs/documents/indexing/metadata-indexes.md): 45 lines changed, last 2026-11-23
- [ ] [docs/configuration/aot-publishing.md](../marten/docs/configuration/aot-publishing.md): 44 lines changed, last 2026-11-23
- [ ] [docs/events/compacting.md](../marten/docs/events/compacting.md): 44 lines changed, last 2026-11-20

### Moderate changes, 10 to 39 lines (32)

- [ ] [docs/documents/querying/linq/async-enumerable.md](../marten/docs/documents/querying/linq/async-enumerable.md): 36 lines, last 2026-11-23
- [ ] [docs/schema/storage.md](../marten/docs/schema/storage.md): 35 lines, last 2026-11-23
- [ ] [docs/documents/indexing/index.md](../marten/docs/documents/indexing/index.md): 34 lines, last 2026-11-30
- [ ] [docs/documents/querying/batched-queries.md](../marten/docs/documents/querying/batched-queries.md): 34 lines, last 2026-11-23
- [ ] [docs/events/protection.md](../marten/docs/events/protection.md): 32 lines, last 2026-11-16
- [ ] [docs/introduction.md](../marten/docs/introduction.md): 32 lines, last 2026-11-23
- [ ] [docs/documents/querying/linq/extending.md](../marten/docs/documents/querying/linq/extending.md): 30 lines, last 2026-11-23
- [ ] [docs/configuration/environment-checks.md](../marten/docs/configuration/environment-checks.md): 29 lines, last 2026-11-23
- [ ] [docs/events/binary-serialization.md](../marten/docs/events/binary-serialization.md): 29 lines, last 2026-11-15
- [ ] [docs/documents/indexing/duplicated-fields.md](../marten/docs/documents/indexing/duplicated-fields.md): 28 lines, last 2026-11-23
- [ ] [docs/events/metadata.md](../marten/docs/events/metadata.md): 28 lines, last 2026-11-23
- [ ] [docs/troubleshoot.md](../marten/docs/troubleshoot.md): 28 lines, last 2026-11-23
- [ ] [src/EventAppenderPerfTester/Results.md](../marten/src/EventAppenderPerfTester/Results.md): 27 lines, last 2026-11-10
- [ ] [docs/documents/querying/linq/nulls.md](../marten/docs/documents/querying/linq/nulls.md): 26 lines, last 2026-11-23
- [ ] [docs/events/projections/custom.md](../marten/docs/events/projections/custom.md): 26 lines, last 2026-11-23
- [ ] [docs/support-policy.md](../marten/docs/support-policy.md): 26 lines, last 2026-11-23
- [ ] [docs/events/projections/index.md](../marten/docs/events/projections/index.md): 24 lines, last 2026-11-23
- [ ] [docs/devops/devops.md](../marten/docs/devops/devops.md): 23 lines, last 2026-11-23
- [ ] [docs/events/multitenancy.md](../marten/docs/events/multitenancy.md): 23 lines, last 2026-12-06
- [ ] [docs/events/projections/read-aggregates.md](../marten/docs/events/projections/read-aggregates.md): 23 lines, last 2026-11-23
- [ ] [docs/configuration/aspire-commands.md](../marten/docs/configuration/aspire-commands.md): 21 lines, last 2026-11-23
- [ ] [docs/documents/storage.md](../marten/docs/documents/storage.md): 19 lines, last 2026-11-23
- [ ] [docs/events/querying.md](../marten/docs/events/querying.md): 18 lines, last 2026-11-23
- [ ] [docs/testing/unit-testing-event-handlers.md](../marten/docs/testing/unit-testing-event-handlers.md): 18 lines, last 2026-11-23
- [ ] [docs/events/index.md](../marten/docs/events/index.md): 16 lines, last 2026-11-23
- [ ] [docs/events/projections/aggregate-projections.md](../marten/docs/events/projections/aggregate-projections.md): 16 lines, last 2026-11-23
- [ ] [docs/events/projections/single-stream-projections.md](../marten/docs/events/projections/single-stream-projections.md): 15 lines, last 2026-11-23
- [ ] [docs/events/skipping.md](../marten/docs/events/skipping.md): 15 lines, last 2026-11-16
- [ ] [docs/documents/indexing/computed-indexes.md](../marten/docs/documents/indexing/computed-indexes.md): 13 lines, last 2026-11-23
- [ ] [docs/documents/full-text.md](../marten/docs/documents/full-text.md): 12 lines, last 2026-11-23
- [ ] [docs/events/projections/flat.md](../marten/docs/events/projections/flat.md): 11 lines, last 2026-11-23
- [ ] [src/Marten/EventStorage/README.md](../marten/src/Marten/EventStorage/README.md): 11 lines, last 2026-11-16

<details><summary>Minor changes, under 10 lines (32)</summary>

- [docs/configuration/composite-configuration.md](../marten/docs/configuration/composite-configuration.md): 4 lines
- [docs/configuration/optimized_artifact_workflow.md](../marten/docs/configuration/optimized_artifact_workflow.md): 4 lines
- [docs/documents/deletes.md](../marten/docs/documents/deletes.md): 6 lines
- [docs/documents/indexing/foreign-keys.md](../marten/docs/documents/indexing/foreign-keys.md): 2 lines
- [docs/documents/indexing/gin-gist-indexes.md](../marten/docs/documents/indexing/gin-gist-indexes.md): 6 lines
- [docs/documents/initial-data.md](../marten/docs/documents/initial-data.md): 2 lines
- [docs/documents/partial-updates-patching.md](../marten/docs/documents/partial-updates-patching.md): 9 lines
- [docs/documents/pgvector.md](../marten/docs/documents/pgvector.md): 4 lines
- [docs/documents/postgis.md](../marten/docs/documents/postgis.md): 9 lines
- [docs/documents/querying/advanced-sql.md](../marten/docs/documents/querying/advanced-sql.md): 6 lines
- [docs/documents/querying/byid.md](../marten/docs/documents/querying/byid.md): 2 lines
- [docs/documents/querying/index.md](../marten/docs/documents/querying/index.md): 4 lines
- [docs/documents/querying/linq/booleans.md](../marten/docs/documents/querying/linq/booleans.md): 5 lines
- [docs/documents/querying/sql.md](../marten/docs/documents/querying/sql.md): 2 lines
- [docs/events/configuration.md](../marten/docs/events/configuration.md): 7 lines
- [docs/events/projections/ancillary-stores.md](../marten/docs/events/projections/ancillary-stores.md): 4 lines
- [docs/events/projections/composite.md](../marten/docs/events/projections/composite.md): 8 lines
- [docs/events/projections/fsharp.md](../marten/docs/events/projections/fsharp.md): 5 lines
- [docs/events/projections/inline.md](../marten/docs/events/projections/inline.md): 9 lines
- [docs/events/subscriptions.md](../marten/docs/events/subscriptions.md): 2 lines
- [docs/getting-started.md](../marten/docs/getting-started.md): 8 lines
- [docs/scenarios/aggregates-events-repositories.md](../marten/docs/scenarios/aggregates-events-repositories.md): 9 lines
- [docs/scenarios/dynamic-data.md](../marten/docs/scenarios/dynamic-data.md): 3 lines
- [docs/schema/cleaning.md](../marten/docs/schema/cleaning.md): 8 lines
- [docs/tutorials/advanced-considerations.md](../marten/docs/tutorials/advanced-considerations.md): 2 lines
- [docs/tutorials/conclusion.md](../marten/docs/tutorials/conclusion.md): 4 lines
- [docs/tutorials/event-sourced-aggregate.md](../marten/docs/tutorials/event-sourced-aggregate.md): 2 lines
- [docs/tutorials/evolve-to-event-sourcing.md](../marten/docs/tutorials/evolve-to-event-sourcing.md): 4 lines
- [docs/tutorials/getting-started.md](../marten/docs/tutorials/getting-started.md): 6 lines
- [docs/tutorials/read-model-projections.md](../marten/docs/tutorials/read-model-projections.md): 2 lines
- [docs/tutorials/wolverine-integration.md](../marten/docs/tutorials/wolverine-integration.md): 7 lines
- [src/Marten/Internal/ClosedShape/README.md](../marten/src/Marten/Internal/ClosedShape/README.md): 2 lines

</details>

## Polecat 6

### New pages (11)

- [ ] [docs/errors/column-value-outside-code-page-exception.md](../polecat/docs/errors/column-value-outside-code-page-exception.md): 27 lines, last changed 2026-12-05
- [ ] [docs/errors/index.md](../polecat/docs/errors/index.md): 44 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-tenant-for-database-exception.md](../polecat/docs/errors/invalid-tenant-for-database-exception.md): 18 lines, last changed 2026-12-05
- [ ] [docs/errors/key-too-long-exception.md](../polecat/docs/errors/key-too-long-exception.md): 15 lines, last changed 2026-12-05
- [ ] [docs/errors/native-json-number-exception.md](../polecat/docs/errors/native-json-number-exception.md): 16 lines, last changed 2026-12-05
- [ ] [docs/errors/session-transaction-unusable-exception.md](../polecat/docs/errors/session-transaction-unusable-exception.md): 32 lines, last changed 2026-12-05
- [ ] [docs/errors/snapshot-without-stream-exception.md](../polecat/docs/errors/snapshot-without-stream-exception.md): 18 lines, last changed 2026-12-05
- [ ] [docs/errors/string-id-outside-code-page-exception.md](../polecat/docs/errors/string-id-outside-code-page-exception.md): 21 lines, last changed 2026-12-05
- [ ] [docs/errors/tenant-id-outside-code-page-exception.md](../polecat/docs/errors/tenant-id-outside-code-page-exception.md): 19 lines, last changed 2026-12-05
- [ ] [docs/events/personal-data.md](../polecat/docs/events/personal-data.md): 69 lines, last changed 2026-11-16
- [ ] [docs/events/rewriting.md](../polecat/docs/events/rewriting.md): 177 lines, last changed 2026-11-23

### Major changes, 40 or more lines (27)

- [ ] [docs/migration-guide.md](../polecat/docs/migration-guide.md): 1456 lines changed, last 2026-12-06
- [ ] [docs/events/projections/async-daemon.md](../polecat/docs/events/projections/async-daemon.md): 667 lines changed, last 2026-12-06
- [ ] [docs/events/dcb.md](../polecat/docs/events/dcb.md): 660 lines changed, last 2026-12-06
- [ ] [docs/documents/querying/linq/index.md](../polecat/docs/documents/querying/linq/index.md): 424 lines changed, last 2026-12-06
- [ ] [docs/documents/querying/linq/operators.md](../polecat/docs/documents/querying/linq/operators.md): 415 lines changed, last 2026-12-06
- [ ] [docs/events/natural-keys.md](../polecat/docs/events/natural-keys.md): 326 lines changed, last 2026-11-24
- [ ] [docs/events/archiving.md](../polecat/docs/events/archiving.md): 182 lines changed, last 2026-11-21
- [ ] [docs/configuration/retries.md](../polecat/docs/configuration/retries.md): 167 lines changed, last 2026-12-02
- [ ] [docs/documents/querying/full-text-search.md](../polecat/docs/documents/querying/full-text-search.md): 167 lines changed, last 2026-11-30
- [ ] [docs/configuration/multitenancy.md](../polecat/docs/configuration/multitenancy.md): 120 lines changed, last 2026-11-24
- [ ] [docs/events/multitenancy.md](../polecat/docs/events/multitenancy.md): 118 lines changed, last 2026-11-24
- [ ] [docs/configuration/storeoptions.md](../polecat/docs/configuration/storeoptions.md): 115 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/linq/child-collections.md](../polecat/docs/documents/querying/linq/child-collections.md): 113 lines changed, last 2026-12-06
- [ ] [docs/events/projections/project-latest.md](../polecat/docs/events/projections/project-latest.md): 113 lines changed, last 2026-11-24
- [ ] [docs/schema/migrations.md](../polecat/docs/schema/migrations.md): 101 lines changed, last 2026-12-05
- [ ] [docs/diagnostics.md](../polecat/docs/diagnostics.md): 98 lines changed, last 2026-11-30
- [ ] [docs/documents/querying/linq/strings.md](../polecat/docs/documents/querying/linq/strings.md): 96 lines changed, last 2026-12-06
- [ ] [docs/events/upcasting.md](../polecat/docs/events/upcasting.md): 91 lines changed, last 2026-11-23
- [ ] [docs/documents/partial-updates-patching.md](../polecat/docs/documents/partial-updates-patching.md): 83 lines changed, last 2026-11-15
- [ ] [docs/documents/indexing/computed-indexes.md](../polecat/docs/documents/indexing/computed-indexes.md): 76 lines changed, last 2026-11-23
- [ ] [docs/documents/identity.md](../polecat/docs/documents/identity.md): 70 lines changed, last 2026-11-20
- [ ] [docs/documents/multi-tenancy.md](../polecat/docs/documents/multi-tenancy.md): 69 lines changed, last 2026-11-23
- [ ] [docs/configuration/json.md](../polecat/docs/configuration/json.md): 52 lines changed, last 2026-11-16
- [ ] [docs/documents/metadata.md](../polecat/docs/documents/metadata.md): 52 lines changed, last 2026-12-06
- [ ] [docs/events/projections/efcore.md](../polecat/docs/events/projections/efcore.md): 51 lines changed, last 2026-11-02
- [ ] [docs/documents/querying/hybrid-search.md](../polecat/docs/documents/querying/hybrid-search.md): 50 lines changed, last 2026-11-30
- [ ] [docs/events/projections/composite.md](../polecat/docs/events/projections/composite.md): 48 lines changed, last 2026-11-24

### Moderate changes, 10 to 39 lines (17)

- [ ] [docs/events/metadata.md](../polecat/docs/events/metadata.md): 36 lines, last 2026-11-23
- [ ] [docs/events/projections/side-effects.md](../polecat/docs/events/projections/side-effects.md): 33 lines, last 2026-11-23
- [ ] [docs/documents/indexing/json-indexes.md](../polecat/docs/documents/indexing/json-indexes.md): 28 lines, last 2026-11-02
- [ ] [docs/configuration/native-aot.md](../polecat/docs/configuration/native-aot.md): 26 lines, last 2026-11-08
- [ ] [docs/documents/querying/batched-queries.md](../polecat/docs/documents/querying/batched-queries.md): 25 lines, last 2026-11-24
- [ ] [docs/documents/querying/linq/paging.md](../polecat/docs/documents/querying/linq/paging.md): 24 lines, last 2026-11-16
- [ ] [docs/events/projections/flat.md](../polecat/docs/events/projections/flat.md): 24 lines, last 2026-11-18
- [ ] [docs/schema/index.md](../polecat/docs/schema/index.md): 20 lines, last 2026-11-18
- [ ] [docs/testing/unit-testing-event-handlers.md](../polecat/docs/testing/unit-testing-event-handlers.md): 20 lines, last 2026-11-23
- [ ] [docs/events/projections/event-projections.md](../polecat/docs/events/projections/event-projections.md): 19 lines, last 2026-11-02
- [ ] [docs/documents/querying/vector-search.md](../polecat/docs/documents/querying/vector-search.md): 17 lines, last 2026-11-30
- [ ] [docs/configuration/aspire-commands.md](../polecat/docs/configuration/aspire-commands.md): 15 lines, last 2026-11-23
- [ ] [docs/documents/aspnetcore.md](../polecat/docs/documents/aspnetcore.md): 15 lines, last 2026-11-15
- [ ] [docs/documents/partitioning.md](../polecat/docs/documents/partitioning.md): 15 lines, last 2026-11-24
- [ ] [docs/events/projections/index.md](../polecat/docs/events/projections/index.md): 11 lines, last 2026-11-23
- [ ] [docs/documents/querying/index.md](../polecat/docs/documents/querying/index.md): 10 lines, last 2026-11-16
- [ ] [docs/events/storage.md](../polecat/docs/events/storage.md): 10 lines, last 2026-11-18

<details><summary>Minor changes, under 10 lines (15)</summary>

- [docs/documents/bulk-insert.md](../polecat/docs/documents/bulk-insert.md): 3 lines
- [docs/documents/querying/store-neutral-search.md](../polecat/docs/documents/querying/store-neutral-search.md): 3 lines
- [docs/documents/sessions.md](../polecat/docs/documents/sessions.md): 5 lines
- [docs/documents/storage.md](../polecat/docs/documents/storage.md): 2 lines
- [docs/events/appending.md](../polecat/docs/events/appending.md): 7 lines
- [docs/events/binary-serialization.md](../polecat/docs/events/binary-serialization.md): 2 lines
- [docs/events/index.md](../polecat/docs/events/index.md): 4 lines
- [docs/events/projections/multi-stream-projections.md](../polecat/docs/events/projections/multi-stream-projections.md): 6 lines
- [docs/events/projections/vector-projections.md](../polecat/docs/events/projections/vector-projections.md): 3 lines
- [docs/events/querying.md](../polecat/docs/events/querying.md): 8 lines
- [docs/events/subscriptions.md](../polecat/docs/events/subscriptions.md): 2 lines
- [docs/getting-started.md](../polecat/docs/getting-started.md): 8 lines
- [docs/introduction.md](../polecat/docs/introduction.md): 2 lines
- [docs/schema/cleaning.md](../polecat/docs/schema/cleaning.md): 9 lines
- [docs/schema/storage.md](../polecat/docs/schema/storage.md): 6 lines

</details>

## Fisher 2

### New pages (7)

- [ ] [docs/configuration/aspire.md](../fisher/docs/configuration/aspire.md): 68 lines, last changed 2026-11-23
- [ ] [docs/errors/disabled-tenant-exception.md](../fisher/docs/errors/disabled-tenant-exception.md): 21 lines, last changed 2026-12-05
- [ ] [docs/errors/index.md](../fisher/docs/errors/index.md): 41 lines, last changed 2026-12-05
- [ ] [docs/errors/tenant-migration-exception.md](../fisher/docs/errors/tenant-migration-exception.md): 21 lines, last changed 2026-12-05
- [ ] [docs/errors/unknown-natural-key-exception.md](../fisher/docs/errors/unknown-natural-key-exception.md): 21 lines, last changed 2026-12-05
- [ ] [docs/errors/unknown-tenant-exception.md](../fisher/docs/errors/unknown-tenant-exception.md): 24 lines, last changed 2026-12-05
- [ ] [docs/events/personal-data.md](../fisher/docs/events/personal-data.md): 74 lines, last changed 2026-11-15

### Major changes, 40 or more lines (19)

- [ ] [docs/migration-guide.md](../fisher/docs/migration-guide.md): 685 lines changed, last 2026-12-07
- [ ] [docs/events/dcb.md](../fisher/docs/events/dcb.md): 512 lines changed, last 2026-12-06
- [ ] [docs/events/natural-keys.md](../fisher/docs/events/natural-keys.md): 368 lines changed, last 2026-11-24
- [ ] [docs/documents/querying/linq/operators.md](../fisher/docs/documents/querying/linq/operators.md): 248 lines changed, last 2026-12-06
- [ ] [docs/documents/querying/linq/index.md](../fisher/docs/documents/querying/linq/index.md): 162 lines changed, last 2026-12-06
- [ ] [docs/events/projections/async-daemon.md](../fisher/docs/events/projections/async-daemon.md): 162 lines changed, last 2026-11-30
- [ ] [docs/configuration/multitenancy.md](../fisher/docs/configuration/multitenancy.md): 114 lines changed, last 2026-12-06
- [ ] [docs/events/rewriting.md](../fisher/docs/events/rewriting.md): 113 lines changed, last 2026-11-20
- [ ] [docs/diagnostics.md](../fisher/docs/diagnostics.md): 94 lines changed, last 2026-12-06
- [ ] [docs/documents/listeners.md](../fisher/docs/documents/listeners.md): 87 lines changed, last 2026-11-16
- [ ] [docs/events/archiving.md](../fisher/docs/events/archiving.md): 87 lines changed, last 2026-11-15
- [ ] [docs/configuration/sqlite.md](../fisher/docs/configuration/sqlite.md): 81 lines changed, last 2026-11-24
- [ ] [docs/events/appending.md](../fisher/docs/events/appending.md): 72 lines changed, last 2026-11-24
- [ ] [docs/documents/aspnetcore.md](../fisher/docs/documents/aspnetcore.md): 68 lines changed, last 2026-12-06
- [ ] [docs/schema/index.md](../fisher/docs/schema/index.md): 59 lines changed, last 2026-11-23
- [ ] [docs/documents/querying/linq/joins.md](../fisher/docs/documents/querying/linq/joins.md): 48 lines changed, last 2026-11-20
- [ ] [docs/documents/metadata.md](../fisher/docs/documents/metadata.md): 44 lines changed, last 2026-12-06
- [ ] [docs/documents/querying/linq/strings.md](../fisher/docs/documents/querying/linq/strings.md): 40 lines changed, last 2026-11-23
- [ ] [docs/events/projections/project-latest.md](../fisher/docs/events/projections/project-latest.md): 40 lines changed, last 2026-11-24

### Moderate changes, 10 to 39 lines (14)

- [ ] [docs/documents/transaction-participants.md](../fisher/docs/documents/transaction-participants.md): 39 lines, last 2026-11-16
- [ ] [docs/documents/partial-updates-patching.md](../fisher/docs/documents/partial-updates-patching.md): 38 lines, last 2026-11-10
- [ ] [docs/documents/querying/linq/paging.md](../fisher/docs/documents/querying/linq/paging.md): 35 lines, last 2026-11-23
- [ ] [docs/configuration/native-aot.md](../fisher/docs/configuration/native-aot.md): 24 lines, last 2026-12-05
- [ ] [docs/events/projections/index.md](../fisher/docs/events/projections/index.md): 24 lines, last 2026-11-23
- [ ] [docs/documents/querying/batched-queries.md](../fisher/docs/documents/querying/batched-queries.md): 22 lines, last 2026-11-24
- [ ] [docs/configuration/storeoptions.md](../fisher/docs/configuration/storeoptions.md): 19 lines, last 2026-12-06
- [ ] [docs/events/metadata.md](../fisher/docs/events/metadata.md): 19 lines, last 2026-11-23
- [ ] [docs/configuration/hostbuilder.md](../fisher/docs/configuration/hostbuilder.md): 18 lines, last 2026-11-23
- [ ] [docs/documents/initial-data.md](../fisher/docs/documents/initial-data.md): 16 lines, last 2026-12-06
- [ ] [docs/events/storage.md](../fisher/docs/events/storage.md): 16 lines, last 2026-11-20
- [ ] [README.md](../fisher/README.md): 13 lines, last 2026-12-07
- [ ] [docs/documents/concurrency.md](../fisher/docs/documents/concurrency.md): 13 lines, last 2026-12-06
- [ ] [docs/schema/migrations.md](../fisher/docs/schema/migrations.md): 12 lines, last 2026-11-07

<details><summary>Minor changes, under 10 lines (23)</summary>

- [docs/configuration/json.md](../fisher/docs/configuration/json.md): 8 lines
- [docs/documents/bulk-insert.md](../fisher/docs/documents/bulk-insert.md): 4 lines
- [docs/documents/hierarchies.md](../fisher/docs/documents/hierarchies.md): 8 lines
- [docs/documents/identity.md](../fisher/docs/documents/identity.md): 8 lines
- [docs/documents/indexing/duplicated-fields.md](../fisher/docs/documents/indexing/duplicated-fields.md): 4 lines
- [docs/documents/indexing/foreign-keys.md](../fisher/docs/documents/indexing/foreign-keys.md): 4 lines
- [docs/documents/indexing/index.md](../fisher/docs/documents/indexing/index.md): 2 lines
- [docs/documents/indexing/indexes.md](../fisher/docs/documents/indexing/indexes.md): 4 lines
- [docs/documents/querying/hybrid-search.md](../fisher/docs/documents/querying/hybrid-search.md): 6 lines
- [docs/documents/querying/linq/includes.md](../fisher/docs/documents/querying/linq/includes.md): 4 lines
- [docs/documents/querying/store-agnostic-search.md](../fisher/docs/documents/querying/store-agnostic-search.md): 2 lines
- [docs/documents/querying/vector-search.md](../fisher/docs/documents/querying/vector-search.md): 2 lines
- [docs/documents/storage.md](../fisher/docs/documents/storage.md): 3 lines
- [docs/events/projections/efcore.md](../fisher/docs/events/projections/efcore.md): 7 lines
- [docs/events/projections/inline.md](../fisher/docs/events/projections/inline.md): 5 lines
- [docs/events/projections/side-effects.md](../fisher/docs/events/projections/side-effects.md): 8 lines
- [docs/events/projections/vector.md](../fisher/docs/events/projections/vector.md): 8 lines
- [docs/events/querying.md](../fisher/docs/events/querying.md): 8 lines
- [docs/getting-started.md](../fisher/docs/getting-started.md): 3 lines
- [docs/introduction.md](../fisher/docs/introduction.md): 4 lines
- [docs/schema/exporting.md](../fisher/docs/schema/exporting.md): 8 lines
- [docs/testing/integration.md](../fisher/docs/testing/integration.md): 4 lines
- [docs/testing/unit-testing-event-handlers.md](../fisher/docs/testing/unit-testing-event-handlers.md): 6 lines

</details>

## JasperFx 3

### New pages (19)

- [ ] [docs/codegen/diagnostics.md](../jasperfx/docs/codegen/diagnostics.md): 62 lines, last changed 2026-12-05
- [ ] [docs/errors/apply-event-exception.md](../jasperfx/docs/errors/apply-event-exception.md): 29 lines, last changed 2026-12-05
- [ ] [docs/errors/archived-stream-exception.md](../jasperfx/docs/errors/archived-stream-exception.md): 16 lines, last changed 2026-12-05
- [ ] [docs/errors/concurrency-exception.md](../jasperfx/docs/errors/concurrency-exception.md): 32 lines, last changed 2026-12-05
- [ ] [docs/errors/dcb-concurrency-exception.md](../jasperfx/docs/errors/dcb-concurrency-exception.md): 20 lines, last changed 2026-12-05
- [ ] [docs/errors/disabled-tenant-exception.md](../jasperfx/docs/errors/disabled-tenant-exception.md): 18 lines, last changed 2026-12-05
- [ ] [docs/errors/event-deserialization-failure-exception.md](../jasperfx/docs/errors/event-deserialization-failure-exception.md): 26 lines, last changed 2026-12-05
- [ ] [docs/errors/event-stream-unexpected-max-event-id-exception.md](../jasperfx/docs/errors/event-stream-unexpected-max-event-id-exception.md): 22 lines, last changed 2026-12-05
- [ ] [docs/errors/existing-stream-id-collision-exception.md](../jasperfx/docs/errors/existing-stream-id-collision-exception.md): 20 lines, last changed 2026-12-05
- [ ] [docs/errors/index.md](../jasperfx/docs/errors/index.md): 47 lines, last changed 2026-12-05
- [ ] [docs/errors/invalid-projection-exception.md](../jasperfx/docs/errors/invalid-projection-exception.md): 24 lines, last changed 2026-12-05
- [ ] [docs/errors/non-existent-stream-exception.md](../jasperfx/docs/errors/non-existent-stream-exception.md): 19 lines, last changed 2026-12-05
- [ ] [docs/errors/progression-progress-out-of-order-exception.md](../jasperfx/docs/errors/progression-progress-out-of-order-exception.md): 24 lines, last changed 2026-12-05
- [ ] [docs/errors/stream-locked-exception.md](../jasperfx/docs/errors/stream-locked-exception.md): 22 lines, last changed 2026-12-05
- [ ] [docs/errors/unknown-event-type-exception.md](../jasperfx/docs/errors/unknown-event-type-exception.md): 24 lines, last changed 2026-12-05
- [ ] [docs/errors/unknown-tenant-id-exception.md](../jasperfx/docs/errors/unknown-tenant-id-exception.md): 24 lines, last changed 2026-12-05
- [ ] [docs/events/dcb-tags.md](../jasperfx/docs/events/dcb-tags.md): 136 lines, last changed 2026-12-06
- [ ] [docs/events/index.md](../jasperfx/docs/events/index.md): 55 lines, last changed 2026-12-05
- [ ] [docs/events/parked-identities.md](../jasperfx/docs/events/parked-identities.md): 264 lines, last changed 2026-11-30

### Major changes, 40 or more lines (7)

- [ ] [docs/event-modeling/declaring.md](../jasperfx/docs/event-modeling/declaring.md): 623 lines changed, last 2026-12-07
- [ ] [docs/migration-guide.md](../jasperfx/docs/migration-guide.md): 420 lines changed, last 2026-12-05
- [ ] [docs/codegen/projection-apply-dispatch.md](../jasperfx/docs/codegen/projection-apply-dispatch.md): 359 lines changed, last 2026-11-23
- [ ] [docs/event-modeling/descriptors.md](../jasperfx/docs/event-modeling/descriptors.md): 242 lines changed, last 2026-12-07
- [ ] [src/event-model-vue/README.md](../jasperfx/src/event-model-vue/README.md): 193 lines changed, last 2026-12-07
- [ ] [docs/codegen/aot.md](../jasperfx/docs/codegen/aot.md): 129 lines changed, last 2026-11-23
- [ ] [docs/event-modeling/hotspots.md](../jasperfx/docs/event-modeling/hotspots.md): 92 lines changed, last 2026-12-07

### Moderate changes, 10 to 39 lines (7)

- [ ] [docs/configuration/jasperfx-options.md](../jasperfx/docs/configuration/jasperfx-options.md): 29 lines, last 2026-11-16
- [ ] [docs/cli/arguments-flags.md](../jasperfx/docs/cli/arguments-flags.md): 27 lines, last 2026-11-30
- [ ] [docs/cli/index.md](../jasperfx/docs/cli/index.md): 22 lines, last 2026-11-08
- [ ] [docs/guide/installation.md](../jasperfx/docs/guide/installation.md): 20 lines, last 2026-11-23
- [ ] [docs/codegen/index.md](../jasperfx/docs/codegen/index.md): 17 lines, last 2026-11-05
- [ ] [docs/index.md](../jasperfx/docs/index.md): 12 lines, last 2026-11-23
- [ ] [docs/codegen/cli.md](../jasperfx/docs/codegen/cli.md): 10 lines, last 2026-11-23

<details><summary>Minor changes, under 10 lines (7)</summary>

- [docs/cli/aspire.md](../jasperfx/docs/cli/aspire.md): 4 lines
- [docs/event-modeling/index.md](../jasperfx/docs/event-modeling/index.md): 2 lines
- [docs/event-modeling/overlay.md](../jasperfx/docs/event-modeling/overlay.md): 2 lines
- [docs/extensions/string-extensions.md](../jasperfx/docs/extensions/string-extensions.md): 2 lines
- [docs/guide/index.md](../jasperfx/docs/guide/index.md): 4 lines
- [src/JasperFx.Aspire/README.md](../jasperfx/src/JasperFx.Aspire/README.md): 2 lines
- [src/JasperFx.Events.InMemory/README.md](../jasperfx/src/JasperFx.Events.InMemory/README.md): 7 lines

</details>

## Weasel 10

### New pages (4)

- [ ] [docs/guide/schema-management.md](../weasel/docs/guide/schema-management.md): 114 lines, last changed 2026-11-07
- [ ] [docs/migration-guide-10.md](../weasel/docs/migration-guide-10.md): 563 lines, last changed 2026-11-30
- [ ] [docs/release-10-0.md](../weasel/docs/release-10-0.md): 101 lines, last changed 2026-11-30
- [ ] [docs/release-9-48.md](../weasel/docs/release-9-48.md): 394 lines, last changed 2026-11-02

### Major changes, 40 or more lines (4)

- [ ] [docs/sqlserver/partitioning.md](../weasel/docs/sqlserver/partitioning.md): 329 lines changed, last 2026-11-23
- [ ] [docs/core/command-builders.md](../weasel/docs/core/command-builders.md): 118 lines changed, last 2026-11-23
- [ ] [docs/cli/index.md](../weasel/docs/cli/index.md): 56 lines changed, last 2026-11-08
- [ ] [docs/core/schema-migrations.md](../weasel/docs/core/schema-migrations.md): 54 lines changed, last 2026-11-23

### Moderate changes, 10 to 39 lines (10)

- [ ] [docs/oracle/index.md](../weasel/docs/oracle/index.md): 31 lines, last 2026-11-02
- [ ] [docs/sqlserver/index.md](../weasel/docs/sqlserver/index.md): 30 lines, last 2026-11-23
- [ ] [docs/sqlserver/tables.md](../weasel/docs/sqlserver/tables.md): 21 lines, last 2026-11-23
- [ ] [docs/sqlite/functions.md](../weasel/docs/sqlite/functions.md): 20 lines, last 2026-11-23
- [ ] [docs/core/multi-tenancy.md](../weasel/docs/core/multi-tenancy.md): 16 lines, last 2026-11-23
- [ ] [docs/core/schema-objects.md](../weasel/docs/core/schema-objects.md): 16 lines, last 2026-11-23
- [ ] [docs/postgresql/partitioning.md](../weasel/docs/postgresql/partitioning.md): 12 lines, last 2026-11-20
- [ ] [docs/sqlite/index.md](../weasel/docs/sqlite/index.md): 11 lines, last 2026-12-07
- [ ] [docs/sqlserver/functions.md](../weasel/docs/sqlserver/functions.md): 10 lines, last 2026-11-23
- [ ] [docs/sqlserver/sequences.md](../weasel/docs/sqlserver/sequences.md): 10 lines, last 2026-11-23

<details><summary>Minor changes, under 10 lines (10)</summary>

- [docs/efcore/batch-queries.md](../weasel/docs/efcore/batch-queries.md): 2 lines
- [docs/efcore/index.md](../weasel/docs/efcore/index.md): 2 lines
- [docs/efcore/schema-customization.md](../weasel/docs/efcore/schema-customization.md): 2 lines
- [docs/guide/index.md](../weasel/docs/guide/index.md): 6 lines
- [docs/guide/installation.md](../weasel/docs/guide/installation.md): 2 lines
- [docs/mysql/index.md](../weasel/docs/mysql/index.md): 3 lines
- [docs/postgresql/extensions.md](../weasel/docs/postgresql/extensions.md): 2 lines
- [docs/sqlite/tables.md](../weasel/docs/sqlite/tables.md): 2 lines
- [docs/sqlserver/procedures.md](../weasel/docs/sqlserver/procedures.md): 8 lines
- [docs/sqlserver/table-types.md](../weasel/docs/sqlserver/table-types.md): 8 lines

</details>

## Bobcat 1.3

### New pages (13)

- [ ] [docs/errors/bad-cell-exception.md](../bobcat/docs/errors/bad-cell-exception.md): 34 lines, last changed 2026-12-07
- [ ] [docs/errors/bobcat-configuration-exception.md](../bobcat/docs/errors/bobcat-configuration-exception.md): 22 lines, last changed 2026-12-07
- [ ] [docs/errors/emlang-format-exception.md](../bobcat/docs/errors/emlang-format-exception.md): 28 lines, last changed 2026-12-07
- [ ] [docs/errors/index.md](../bobcat/docs/errors/index.md): 59 lines, last changed 2026-12-07
- [ ] [docs/errors/pending-specification-exception.md](../bobcat/docs/errors/pending-specification-exception.md): 26 lines, last changed 2026-12-07
- [ ] [docs/errors/preflight-exception.md](../bobcat/docs/errors/preflight-exception.md): 30 lines, last changed 2026-12-07
- [ ] [docs/errors/spec-assertion-exception.md](../bobcat/docs/errors/spec-assertion-exception.md): 32 lines, last changed 2026-12-07
- [ ] [docs/errors/spec-catastrophic-exception.md](../bobcat/docs/errors/spec-catastrophic-exception.md): 31 lines, last changed 2026-12-07
- [ ] [docs/errors/spec-critical-exception.md](../bobcat/docs/errors/spec-critical-exception.md): 40 lines, last changed 2026-12-07
- [ ] [docs/errors/spec-environment-lost-exception.md](../bobcat/docs/errors/spec-environment-lost-exception.md): 29 lines, last changed 2026-12-07
- [ ] [docs/errors/worker-failure-exception.md](../bobcat/docs/errors/worker-failure-exception.md): 25 lines, last changed 2026-12-07
- [ ] [docs/errors/worker-protocol-exception.md](../bobcat/docs/errors/worker-protocol-exception.md): 23 lines, last changed 2026-12-07
- [ ] [docs/living-docs.md](../bobcat/docs/living-docs.md): 258 lines, last changed 2026-12-02

### Major changes, 40 or more lines (10)

- [ ] [docs/bobcat-tool.md](../bobcat/docs/bobcat-tool.md): 687 lines changed, last 2026-12-07
- [ ] [docs/bobcat-ui.md](../bobcat/docs/bobcat-ui.md): 311 lines changed, last 2026-12-07
- [ ] [docs/local-gates.md](../bobcat/docs/local-gates.md): 136 lines changed, last 2026-12-03
- [ ] [docs/parallel-ready-suites.md](../bobcat/docs/parallel-ready-suites.md): 132 lines changed, last 2026-12-02
- [ ] [docs/diagnostics.md](../bobcat/docs/diagnostics.md): 131 lines changed, last 2026-12-05
- [ ] [docs/compatibility.md](../bobcat/docs/compatibility.md): 82 lines changed, last 2026-12-03
- [ ] [docs/monitor-design.md](../bobcat/docs/monitor-design.md): 71 lines changed, last 2026-12-03
- [ ] [docs/marker-steps.md](../bobcat/docs/marker-steps.md): 47 lines changed, last 2026-12-02
- [ ] [docs/agent-queries.md](../bobcat/docs/agent-queries.md): 46 lines changed, last 2026-12-02
- [ ] [docs/agents/event-model.md](../bobcat/docs/agents/event-model.md): 41 lines changed, last 2026-11-29

### Moderate changes, 10 to 39 lines (4)

- [ ] [docs/tutorials/aspire-test-infrastructure.md](../bobcat/docs/tutorials/aspire-test-infrastructure.md): 36 lines, last 2026-11-10
- [ ] [docs/agents/build-and-test.md](../bobcat/docs/agents/build-and-test.md): 27 lines, last 2026-12-07
- [ ] [docs/tutorials/data-intensive-specifications.md](../bobcat/docs/tutorials/data-intensive-specifications.md): 23 lines, last 2026-11-16
- [ ] [docs/agents/console-and-tool.md](../bobcat/docs/agents/console-and-tool.md): 12 lines, last 2026-11-30

<details><summary>Minor changes, under 10 lines (7)</summary>

- [README.md](../bobcat/README.md): 7 lines
- [docs/expected-objects.md](../bobcat/docs/expected-objects.md): 5 lines
- [docs/getting-started.md](../bobcat/docs/getting-started.md): 2 lines
- [docs/tutorials/continuous-integration.md](../bobcat/docs/tutorials/continuous-integration.md): 4 lines
- [docs/tutorials/event-modeling.md](../bobcat/docs/tutorials/event-modeling.md): 1 lines
- [docs/tutorials/test-automation-strategy.md](../bobcat/docs/tutorials/test-automation-strategy.md): 3 lines
- [docs/xunit.md](../bobcat/docs/xunit.md): 2 lines

</details>

## critterstack 1.0

### New pages (21)

- [ ] [README.md](../critterstack/README.md): 73 lines, last changed 2026-12-07
- [ ] [docs/guide/configuration.md](../critterstack/docs/guide/configuration.md): 146 lines, last changed 2026-12-07
- [ ] [docs/guide/event-model.md](../critterstack/docs/guide/event-model.md): 498 lines, last changed 2026-12-07
- [ ] [docs/guide/first-agent.md](../critterstack/docs/guide/first-agent.md): 287 lines, last changed 2026-12-07
- [ ] [docs/guide/gates.md](../critterstack/docs/guide/gates.md): 242 lines, last changed 2026-12-07
- [ ] [docs/guide/index.md](../critterstack/docs/guide/index.md): 79 lines, last changed 2026-12-07
- [ ] [docs/guide/installation.md](../critterstack/docs/guide/installation.md): 242 lines, last changed 2026-12-07
- [ ] [docs/guide/lead-work-queue.md](../critterstack/docs/guide/lead-work-queue.md): 276 lines, last changed 2026-12-07
- [ ] [docs/guide/people.md](../critterstack/docs/guide/people.md): 309 lines, last changed 2026-12-07
- [ ] [docs/guide/plans.md](../critterstack/docs/guide/plans.md): 924 lines, last changed 2026-12-07
- [ ] [docs/guide/progress.md](../critterstack/docs/guide/progress.md): 126 lines, last changed 2026-12-07
- [ ] [docs/guide/release-notes.md](../critterstack/docs/guide/release-notes.md): 434 lines, last changed 2026-12-07
- [ ] [docs/guide/run-board.md](../critterstack/docs/guide/run-board.md): 95 lines, last changed 2026-12-03
- [ ] [docs/index.md](../critterstack/docs/index.md): 60 lines, last changed 2026-12-07
- [ ] [docs/publishing.md](../critterstack/docs/publishing.md): 119 lines, last changed 2026-12-04
- [ ] [docs/reference/cli.md](../critterstack/docs/reference/cli.md): 226 lines, last changed 2026-12-07
- [ ] [docs/reference/events.md](../critterstack/docs/reference/events.md): 340 lines, last changed 2026-12-07
- [ ] [docs/reference/mcp-tools.md](../critterstack/docs/reference/mcp-tools.md): 316 lines, last changed 2026-12-07
- [ ] [docs/reference/ports.md](../critterstack/docs/reference/ports.md): 109 lines, last changed 2026-12-07
- [ ] [docs/reference/progress.md](../critterstack/docs/reference/progress.md): 241 lines, last changed 2026-12-07
- [ ] [docs/reference/rest-api.md](../critterstack/docs/reference/rest-api.md): 471 lines, last changed 2026-12-07

## CritterWatch 2.0

### New pages (4)

- [ ] [docs/deployment/migrating-to-2-0.md](../CritterWatch/docs/deployment/migrating-to-2-0.md): 123 lines, last changed 2026-12-04
- [ ] [docs/integrations/agent-memory.md](../CritterWatch/docs/integrations/agent-memory.md): 110 lines, last changed 2026-12-03
- [ ] [docs/ui/actor-explorer.md](../CritterWatch/docs/ui/actor-explorer.md): 84 lines, last changed 2026-12-08
- [ ] [docs/ui/tenants.md](../CritterWatch/docs/ui/tenants.md): 71 lines, last changed 2026-11-22

### Major changes, 40 or more lines (20)

- [ ] [docs/releases/index.md](../CritterWatch/docs/releases/index.md): 588 lines changed, last 2026-12-04
- [ ] [docs/ui/event-modeling.md](../CritterWatch/docs/ui/event-modeling.md): 389 lines changed, last 2026-12-04
- [ ] [docs/ui/event-store-explorer.md](../CritterWatch/docs/ui/event-store-explorer.md): 274 lines changed, last 2026-12-04
- [ ] [docs/deployment/upgrade-notes.md](../CritterWatch/docs/deployment/upgrade-notes.md): 271 lines changed, last 2026-12-04
- [ ] [docs/integrations/mcp.md](../CritterWatch/docs/integrations/mcp.md): 263 lines changed, last 2026-12-08
- [ ] [docs/ui/conversations.md](../CritterWatch/docs/ui/conversations.md): 255 lines changed, last 2026-12-04
- [ ] [docs/deployment/rbac.md](../CritterWatch/docs/deployment/rbac.md): 173 lines changed, last 2026-12-08
- [ ] [docs/ui/saga-explorer.md](../CritterWatch/docs/ui/saga-explorer.md): 164 lines changed, last 2026-12-04
- [ ] [docs/deployment/configuration.md](../CritterWatch/docs/deployment/configuration.md): 142 lines changed, last 2026-11-30
- [ ] [docs/ui/projections.md](../CritterWatch/docs/ui/projections.md): 140 lines changed, last 2026-12-03
- [ ] [docs/ui/schedule-explorer.md](../CritterWatch/docs/ui/schedule-explorer.md): 120 lines changed, last 2026-11-02
- [ ] [docs/libraries/critterwatch-services/http-api.md](../CritterWatch/docs/libraries/critterwatch-services/http-api.md): 106 lines changed, last 2026-12-04
- [ ] [docs/ui/alerts.md](../CritterWatch/docs/ui/alerts.md): 101 lines changed, last 2026-12-07
- [ ] [docs/integrations/datadog-metrics.md](../CritterWatch/docs/integrations/datadog-metrics.md): 63 lines changed, last 2026-11-12
- [ ] [docs/libraries/wolverine-critterwatch/commands.md](../CritterWatch/docs/libraries/wolverine-critterwatch/commands.md): 61 lines changed, last 2026-12-08
- [ ] [docs/ui/efcore-explorer.md](../CritterWatch/docs/ui/efcore-explorer.md): 59 lines changed, last 2026-11-03
- [ ] [docs/ui/aspnet-endpoints.md](../CritterWatch/docs/ui/aspnet-endpoints.md): 58 lines changed, last 2026-12-02
- [ ] [docs/ui/document-store-explorer.md](../CritterWatch/docs/ui/document-store-explorer.md): 56 lines changed, last 2026-12-04
- [ ] [docs/ui/scheduled-messages.md](../CritterWatch/docs/ui/scheduled-messages.md): 55 lines changed, last 2026-12-06
- [ ] [docs/ui/services.md](../CritterWatch/docs/ui/services.md): 47 lines changed, last 2026-12-04

### Moderate changes, 10 to 39 lines (13)

- [ ] [docs/ui/listeners.md](../CritterWatch/docs/ui/listeners.md): 38 lines, last 2026-12-03
- [ ] [src/BffHost/README.md](../CritterWatch/src/BffHost/README.md): 35 lines, last 2026-11-16
- [ ] [docs/ui/dead-letters.md](../CritterWatch/docs/ui/dead-letters.md): 34 lines, last 2026-12-03
- [ ] [docs/integrations/appinsights-metrics.md](../CritterWatch/docs/integrations/appinsights-metrics.md): 30 lines, last 2026-11-12
- [ ] [docs/ui/timeline.md](../CritterWatch/docs/ui/timeline.md): 26 lines, last 2026-11-02
- [ ] [docs/ui/index.md](../CritterWatch/docs/ui/index.md): 24 lines, last 2026-12-04
- [ ] [docs/deployment/database.md](../CritterWatch/docs/deployment/database.md): 23 lines, last 2026-12-04
- [ ] [docs/ui/workflow.md](../CritterWatch/docs/ui/workflow.md): 21 lines, last 2026-12-03
- [ ] [docs/guide/grafana.md](../CritterWatch/docs/guide/grafana.md): 20 lines, last 2026-11-12
- [ ] [docs/ui/store-inspector.md](../CritterWatch/docs/ui/store-inspector.md): 14 lines, last 2026-11-09
- [ ] [docs/libraries/wolverine-critterwatch/stream-compaction.md](../CritterWatch/docs/libraries/wolverine-critterwatch/stream-compaction.md): 11 lines, last 2026-12-04
- [ ] [docs/deployment/licensing.md](../CritterWatch/docs/deployment/licensing.md): 10 lines, last 2026-12-04
- [ ] [docs/ui/settings.md](../CritterWatch/docs/ui/settings.md): 10 lines, last 2026-11-23

<details><summary>Minor changes, under 10 lines (18)</summary>

- [README.md](../CritterWatch/README.md): 6 lines
- [docs/architecture/efcore-monitoring.md](../CritterWatch/docs/architecture/efcore-monitoring.md): 3 lines
- [docs/architecture/multi-tenancy.md](../CritterWatch/docs/architecture/multi-tenancy.md): 2 lines
- [docs/architecture/source-generator.md](../CritterWatch/docs/architecture/source-generator.md): 2 lines
- [docs/guide/index.md](../CritterWatch/docs/guide/index.md): 3 lines
- [docs/guide/installation.md](../CritterWatch/docs/guide/installation.md): 8 lines
- [docs/integrations/cli.md](../CritterWatch/docs/integrations/cli.md): 2 lines
- [docs/integrations/datadog-tracing.md](../CritterWatch/docs/integrations/datadog-tracing.md): 5 lines
- [docs/libraries/wolverine-critterwatch/events.md](../CritterWatch/docs/libraries/wolverine-critterwatch/events.md): 4 lines
- [docs/libraries/wolverine-critterwatch/index.md](../CritterWatch/docs/libraries/wolverine-critterwatch/index.md): 2 lines
- [docs/libraries/wolverine-critterwatch/observer.md](../CritterWatch/docs/libraries/wolverine-critterwatch/observer.md): 2 lines
- [docs/public/screenshots/README.md](../CritterWatch/docs/public/screenshots/README.md): 3 lines
- [docs/scenarios/downstream-system-broken.md](../CritterWatch/docs/scenarios/downstream-system-broken.md): 4 lines
- [docs/ui/alert-configuration.md](../CritterWatch/docs/ui/alert-configuration.md): 9 lines
- [docs/ui/dashboard.md](../CritterWatch/docs/ui/dashboard.md): 2 lines
- [docs/ui/http-chain-detail.md](../CritterWatch/docs/ui/http-chain-detail.md): 9 lines
- [docs/ui/projection-stepper.md](../CritterWatch/docs/ui/projection-stepper.md): 8 lines
- [src/Smoke/README.md](../CritterWatch/src/Smoke/README.md): 9 lines

</details>

## ai-skills (.NET 11)

### New pages (29)

- [ ] [docs/release-notes/1.18.0.md](../ai-skills/docs/release-notes/1.18.0.md): 84 lines, last changed 2026-11-03
- [ ] [docs/release-notes/1.18.1.md](../ai-skills/docs/release-notes/1.18.1.md): 16 lines, last changed 2026-11-16
- [ ] [docs/release-notes/1.19.0.md](../ai-skills/docs/release-notes/1.19.0.md): 345 lines, last changed 2026-12-04
- [ ] [skills/critterstack-coordination-agent-workflow/SKILL.md](../ai-skills/skills/critterstack-coordination-agent-workflow/SKILL.md): 741 lines, last changed 2026-12-07
- [ ] [skills/critterstack-coordination-plan-authoring/SKILL.md](../ai-skills/skills/critterstack-coordination-plan-authoring/SKILL.md): 511 lines, last changed 2026-12-07
- [ ] [skills/critterstack-coordination-supervisor/SKILL.md](../ai-skills/skills/critterstack-coordination-supervisor/SKILL.md): 476 lines, last changed 2026-12-07
- [ ] [skills/critterstack-coordination-supervisor/references/event-stream.md](../ai-skills/skills/critterstack-coordination-supervisor/references/event-stream.md): 221 lines, last changed 2026-12-07
- [ ] [skills/critterstack-help/SKILL.md](../ai-skills/skills/critterstack-help/SKILL.md): 67 lines, last changed 2026-12-06
- [ ] [skills/critterstack-sdd-bobcat-supervisor/SKILL.md](../ai-skills/skills/critterstack-sdd-bobcat-supervisor/SKILL.md): 178 lines, last changed 2026-12-05
- [ ] [skills/critterstack-sdd-bobcat-supervisor/references/command-line.md](../ai-skills/skills/critterstack-sdd-bobcat-supervisor/references/command-line.md): 153 lines, last changed 2026-11-24
- [ ] [skills/critterstack-sdd-bobcat-supervisor/references/gates.md](../ai-skills/skills/critterstack-sdd-bobcat-supervisor/references/gates.md): 164 lines, last changed 2026-12-03
- [ ] [skills/critterstack-sdd-bobcat-supervisor/references/lane-isolation.md](../ai-skills/skills/critterstack-sdd-bobcat-supervisor/references/lane-isolation.md): 273 lines, last changed 2026-11-24
- [ ] [skills/critterstack-sdd-bobcat-supervisor/references/supervisor-api.md](../ai-skills/skills/critterstack-sdd-bobcat-supervisor/references/supervisor-api.md): 190 lines, last changed 2026-11-24
- [ ] [skills/critterstack-troubleshooting-build-diagnostics/SKILL.md](../ai-skills/skills/critterstack-troubleshooting-build-diagnostics/SKILL.md): 218 lines, last changed 2026-12-05
- [ ] [skills/critterstack-unions/SKILL.md](../ai-skills/skills/critterstack-unions/SKILL.md): 342 lines, last changed 2026-12-05
- [ ] [skills/fisher-migration-v1-to-v2/SKILL.md](../ai-skills/skills/fisher-migration-v1-to-v2/SKILL.md): 619 lines, last changed 2026-12-06
- [ ] [skills/marten-migration-v9-to-v10/SKILL.md](../ai-skills/skills/marten-migration-v9-to-v10/SKILL.md): 635 lines, last changed 2026-11-30
- [ ] [skills/marten-migration-v9-to-v10/references/event-store-behavior-changes.md](../ai-skills/skills/marten-migration-v9-to-v10/references/event-store-behavior-changes.md): 107 lines, last changed 2026-11-30
- [ ] [skills/marten-migration-v9-to-v10/references/linq-result-changes.md](../ai-skills/skills/marten-migration-v9-to-v10/references/linq-result-changes.md): 53 lines, last changed 2026-11-30
- [ ] [skills/polecat-migration-v5-to-v6/SKILL.md](../ai-skills/skills/polecat-migration-v5-to-v6/SKILL.md): 570 lines, last changed 2026-12-06
- [ ] [skills/polecat-migration-v5-to-v6/references/landing-from-an-older-5x.md](../ai-skills/skills/polecat-migration-v5-to-v6/references/landing-from-an-older-5x.md): 25 lines, last changed 2026-11-30
- [ ] [skills/polecat-migration-v5-to-v6/references/linq-answers-that-change.md](../ai-skills/skills/polecat-migration-v5-to-v6/references/linq-answers-that-change.md): 41 lines, last changed 2026-11-30
- [ ] [skills/wolverine-integrations-critterwatch-agent-memory/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-agent-memory/SKILL.md): 216 lines, last changed 2026-12-07
- [ ] [skills/wolverine-integrations-critterwatch-setup/references/migrating-to-2-0.md](../ai-skills/skills/wolverine-integrations-critterwatch-setup/references/migrating-to-2-0.md): 164 lines, last changed 2026-11-30
- [ ] [skills/wolverine-migration-v6-to-v7/SKILL.md](../ai-skills/skills/wolverine-migration-v6-to-v7/SKILL.md): 545 lines, last changed 2026-12-06
- [ ] [skills/wolverine-migration-v6-to-v7/references/restore-v6-defaults.md](../ai-skills/skills/wolverine-migration-v6-to-v7/references/restore-v6-defaults.md): 60 lines, last changed 2026-11-30
- [ ] [skills/wolverine-migration-v6-to-v7/references/transport-clients.md](../ai-skills/skills/wolverine-migration-v6-to-v7/references/transport-clients.md): 107 lines, last changed 2026-11-30
- [ ] [skills/wolverine-testing-alba/references/alba-8-to-9.md](../ai-skills/skills/wolverine-testing-alba/references/alba-8-to-9.md): 64 lines, last changed 2026-11-24
- [ ] [skills/wolverine-testing-alba/references/host-pooling.md](../ai-skills/skills/wolverine-testing-alba/references/host-pooling.md): 251 lines, last changed 2026-11-24

### Major changes, 40 or more lines (73)

- [ ] [skills/wolverine-testing-alba/SKILL.md](../ai-skills/skills/wolverine-testing-alba/SKILL.md): 476 lines changed, last 2026-11-30
- [ ] [docs/whats-new.md](../ai-skills/docs/whats-new.md): 471 lines changed, last 2026-12-04
- [ ] [skills/marten-advanced-dynamic-consistency-boundary/SKILL.md](../ai-skills/skills/marten-advanced-dynamic-consistency-boundary/SKILL.md): 467 lines changed, last 2026-12-06
- [ ] [skills/wolverine-testing-with-aspire/SKILL.md](../ai-skills/skills/wolverine-testing-with-aspire/SKILL.md): 465 lines changed, last 2026-12-05
- [ ] [skills/critterstack-sdd-bobcat-authoring/references/running-specs.md](../ai-skills/skills/critterstack-sdd-bobcat-authoring/references/running-specs.md): 443 lines changed, last 2026-11-30
- [ ] [skills/critterstack-sdd-event-model-import/SKILL.md](../ai-skills/skills/critterstack-sdd-event-model-import/SKILL.md): 389 lines changed, last 2026-12-07
- [ ] [skills/wolverine-integrations-critterwatch-setup/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-setup/SKILL.md): 362 lines changed, last 2026-12-05
- [ ] [skills/wolverine-integrations-critterwatch-projection-troubleshooting/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-projection-troubleshooting/SKILL.md): 305 lines changed, last 2026-12-07
- [ ] [skills/wolverine-messaging-scheduled-messages/SKILL.md](../ai-skills/skills/wolverine-messaging-scheduled-messages/SKILL.md): 247 lines changed, last 2026-12-06
- [ ] [skills/wolverine-integrations-critterwatch-event-query/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-event-query/SKILL.md): 237 lines changed, last 2026-12-04
- [ ] [skills/critterstack-sdd-specs-from-model/SKILL.md](../ai-skills/skills/critterstack-sdd-specs-from-model/SKILL.md): 232 lines changed, last 2026-11-30
- [ ] [skills/wolverine-observability-opentelemetry-setup/SKILL.md](../ai-skills/skills/wolverine-observability-opentelemetry-setup/SKILL.md): 225 lines changed, last 2026-11-30
- [ ] [skills/wolverine-integrations-critterwatch-conversations/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-conversations/SKILL.md): 221 lines changed, last 2026-12-05
- [ ] [skills/critterstack-ai-features-with-marten-pgvector/SKILL.md](../ai-skills/skills/critterstack-ai-features-with-marten-pgvector/SKILL.md): 213 lines changed, last 2026-11-30
- [ ] [skills/critterstack-projection-troubleshooting/SKILL.md](../ai-skills/skills/critterstack-projection-troubleshooting/SKILL.md): 213 lines changed, last 2026-12-07
- [ ] [skills/wolverine-integrations-critterwatch-alerts/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-alerts/SKILL.md): 210 lines changed, last 2026-11-30
- [ ] [skills/wolverine-observability-metrics-and-auditing/SKILL.md](../ai-skills/skills/wolverine-observability-metrics-and-auditing/SKILL.md): 202 lines changed, last 2026-12-04
- [ ] [skills/wolverine-integrations-aspire/SKILL.md](../ai-skills/skills/wolverine-integrations-aspire/SKILL.md): 201 lines changed, last 2026-12-05
- [ ] [skills/wolverine-integrations-critterwatch-document-explorer/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-document-explorer/SKILL.md): 198 lines changed, last 2026-12-04
- [ ] [skills/wolverine-integrations-critterwatch-sagas/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-sagas/SKILL.md): 188 lines changed, last 2026-11-30
- [ ] [skills/wolverine-observability-grafana-dashboard-templates/SKILL.md](../ai-skills/skills/wolverine-observability-grafana-dashboard-templates/SKILL.md): 184 lines changed, last 2026-11-30
- [ ] [skills/polecat-setup-and-decision-guide/SKILL.md](../ai-skills/skills/polecat-setup-and-decision-guide/SKILL.md): 181 lines changed, last 2026-12-06
- [ ] [skills/wolverine-integrations-critterwatch-dlq-triage/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-dlq-triage/SKILL.md): 173 lines changed, last 2026-12-05
- [ ] [skills/critterstack-arch-new-project-wolverine-marten/SKILL.md](../ai-skills/skills/critterstack-arch-new-project-wolverine-marten/SKILL.md): 171 lines changed, last 2026-12-05
- [ ] [skills/marten-projections-multi-stream/SKILL.md](../ai-skills/skills/marten-projections-multi-stream/SKILL.md): 169 lines changed, last 2026-12-06
- [ ] [skills/critterstack-sdd-event-model-import/references/import-reference.md](../ai-skills/skills/critterstack-sdd-event-model-import/references/import-reference.md): 168 lines changed, last 2026-12-07
- [ ] [skills/critterstack-sdd-code-from-specs/SKILL.md](../ai-skills/skills/critterstack-sdd-code-from-specs/SKILL.md): 167 lines changed, last 2026-12-07
- [ ] [skills/critterstack-sdd-bobcat-authoring/SKILL.md](../ai-skills/skills/critterstack-sdd-bobcat-authoring/SKILL.md): 160 lines changed, last 2026-12-05
- [ ] [skills/marten-advanced-async-daemon-deep-dive/SKILL.md](../ai-skills/skills/marten-advanced-async-daemon-deep-dive/SKILL.md): 140 lines changed, last 2026-12-05
- [ ] [skills/wolverine-integrations-critterwatch-service-actions/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-service-actions/SKILL.md): 119 lines changed, last 2026-11-30
- [ ] [skills/critterstack-sdd-bobcat-authoring/references/resident-runner.md](../ai-skills/skills/critterstack-sdd-bobcat-authoring/references/resident-runner.md): 112 lines changed, last 2026-12-07
- [ ] [skills/marten-advanced-indexes-and-query-optimization/SKILL.md](../ai-skills/skills/marten-advanced-indexes-and-query-optimization/SKILL.md): 111 lines changed, last 2026-12-04
- [ ] [skills/critterstack-sdd-bobcat-authoring/references/bobcat-ui-and-queries.md](../ai-skills/skills/critterstack-sdd-bobcat-authoring/references/bobcat-ui-and-queries.md): 109 lines changed, last 2026-12-05
- [ ] [skills/fisher-setup-and-decision-guide/SKILL.md](../ai-skills/skills/fisher-setup-and-decision-guide/SKILL.md): 108 lines changed, last 2026-12-06
- [ ] [skills/wolverine-handlers-sagas/SKILL.md](../ai-skills/skills/wolverine-handlers-sagas/SKILL.md): 104 lines changed, last 2026-12-06
- [ ] [skills/wolverine-observability-code-generation/SKILL.md](../ai-skills/skills/wolverine-observability-code-generation/SKILL.md): 101 lines changed, last 2026-12-05
- [ ] [skills/marten-projections-raise-side-effects/SKILL.md](../ai-skills/skills/marten-projections-raise-side-effects/SKILL.md): 99 lines changed, last 2026-11-30
- [ ] [skills/wolverine-integrations-critterwatch-tenant-operations/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-tenant-operations/SKILL.md): 98 lines changed, last 2026-11-30
- [ ] [skills/critterstack-arch-modular-monolith/SKILL.md](../ai-skills/skills/critterstack-arch-modular-monolith/SKILL.md): 93 lines changed, last 2026-11-30
- [ ] [skills/critterstack-sdd-event-model-import/references/declaring-the-model.md](../ai-skills/skills/critterstack-sdd-event-model-import/references/declaring-the-model.md): 92 lines changed, last 2026-12-07
- [ ] [skills/critterstack-troubleshooting-stream-identity/SKILL.md](../ai-skills/skills/critterstack-troubleshooting-stream-identity/SKILL.md): 90 lines changed, last 2026-12-05
- [ ] [skills/wolverine-integrations-critterwatch-scheduled-messages/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-scheduled-messages/SKILL.md): 88 lines changed, last 2026-12-06
- [ ] [skills/wolverine-troubleshooting-service-location-codegen/SKILL.md](../ai-skills/skills/wolverine-troubleshooting-service-location-codegen/SKILL.md): 87 lines changed, last 2026-12-05
- [ ] [skills/critterstack-arch-new-project-wolverine-polecat/SKILL.md](../ai-skills/skills/critterstack-arch-new-project-wolverine-polecat/SKILL.md): 86 lines changed, last 2026-12-05
- [ ] [skills/critterstack-troubleshooting-projections/SKILL.md](../ai-skills/skills/critterstack-troubleshooting-projections/SKILL.md): 78 lines changed, last 2026-12-05
- [ ] [skills/critterstack-troubleshooting-concurrency/SKILL.md](../ai-skills/skills/critterstack-troubleshooting-concurrency/SKILL.md): 77 lines changed, last 2026-12-05
- [ ] [skills/critterstack-arch-store-agnostic-code/SKILL.md](../ai-skills/skills/critterstack-arch-store-agnostic-code/SKILL.md): 73 lines changed, last 2026-11-30
- [ ] [skills/marten-archiving-and-stream-compaction/SKILL.md](../ai-skills/skills/marten-archiving-and-stream-compaction/SKILL.md): 73 lines changed, last 2026-12-05
- [ ] [README.md](../ai-skills/README.md): 67 lines changed, last 2026-12-07
- [ ] [skills/marten-advanced-optimization/SKILL.md](../ai-skills/skills/marten-advanced-optimization/SKILL.md): 65 lines changed, last 2026-11-30
- [ ] [skills/wolverine-messaging-serverless/SKILL.md](../ai-skills/skills/wolverine-messaging-serverless/SKILL.md): 64 lines changed, last 2026-11-30
- [ ] [skills/marten-projections-single-stream/SKILL.md](../ai-skills/skills/marten-projections-single-stream/SKILL.md): 63 lines changed, last 2026-12-05
- [ ] [skills/critterstack-sdd-bobcat-authoring/references/tables-and-assertions.md](../ai-skills/skills/critterstack-sdd-bobcat-authoring/references/tables-and-assertions.md): 61 lines changed, last 2026-11-30
- [ ] [skills/critterstack-sdd-bobcat-troubleshooting/SKILL.md](../ai-skills/skills/critterstack-sdd-bobcat-troubleshooting/SKILL.md): 60 lines changed, last 2026-12-07
- [ ] [skills/wolverine-handlers-message-batching/SKILL.md](../ai-skills/skills/wolverine-handlers-message-batching/SKILL.md): 58 lines changed, last 2026-12-05
- [ ] [skills/critterstack-arch-new-project-wolverine-efcore/SKILL.md](../ai-skills/skills/critterstack-arch-new-project-wolverine-efcore/SKILL.md): 56 lines changed, last 2026-12-05
- [ ] [skills/critterstack-troubleshooting-linq/SKILL.md](../ai-skills/skills/critterstack-troubleshooting-linq/SKILL.md): 56 lines changed, last 2026-12-05
- [ ] [skills/wolverine-integrations-critterwatch-stream-compaction/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-stream-compaction/SKILL.md): 56 lines changed, last 2026-11-30
- [ ] [skills/wolverine-observability-command-line-diagnostics/SKILL.md](../ai-skills/skills/wolverine-observability-command-line-diagnostics/SKILL.md): 55 lines changed, last 2026-11-30
- [ ] [skills/critterstack-arch-new-project-wolverine-cosmosdb/SKILL.md](../ai-skills/skills/critterstack-arch-new-project-wolverine-cosmosdb/SKILL.md): 53 lines changed, last 2026-12-05
- [ ] [skills/marten-advanced-multi-tenancy/SKILL.md](../ai-skills/skills/marten-advanced-multi-tenancy/SKILL.md): 52 lines changed, last 2026-11-30
- [ ] [skills/wolverine-handlers-fundamentals/SKILL.md](../ai-skills/skills/wolverine-handlers-fundamentals/SKILL.md): 50 lines changed, last 2026-12-06
- [ ] [skills/wolverine-messaging-recurring-schedules/SKILL.md](../ai-skills/skills/wolverine-messaging-recurring-schedules/SKILL.md): 49 lines changed, last 2026-12-05
- [ ] [skills/wolverine-testing-integration/SKILL.md](../ai-skills/skills/wolverine-testing-integration/SKILL.md): 48 lines changed, last 2026-12-06
- [ ] [skills/wolverine-integrations-kafka/SKILL.md](../ai-skills/skills/wolverine-integrations-kafka/SKILL.md): 47 lines changed, last 2026-11-30
- [ ] [skills/marten-event-versioning-and-upcasting/SKILL.md](../ai-skills/skills/marten-event-versioning-and-upcasting/SKILL.md): 46 lines changed, last 2026-11-30
- [ ] [skills/wolverine-troubleshooting-transports/references/kafka.md](../ai-skills/skills/wolverine-troubleshooting-transports/references/kafka.md): 46 lines changed, last 2026-11-30
- [ ] [skills/wolverine-messaging-logical-deduplication/SKILL.md](../ai-skills/skills/wolverine-messaging-logical-deduplication/SKILL.md): 45 lines changed, last 2026-12-05
- [ ] [skills/critterstack-sdd-code-from-specs/references/wolverine-scaffold.md](../ai-skills/skills/critterstack-sdd-code-from-specs/references/wolverine-scaffold.md): 42 lines changed, last 2026-11-30
- [ ] [skills/wolverine-http-fundamentals/SKILL.md](../ai-skills/skills/wolverine-http-fundamentals/SKILL.md): 41 lines changed, last 2026-11-30
- [ ] [skills/critterstack-sdd-bobcat-authoring/references/vocabulary.md](../ai-skills/skills/critterstack-sdd-bobcat-authoring/references/vocabulary.md): 40 lines changed, last 2026-12-06
- [ ] [skills/marten-projections-composite/SKILL.md](../ai-skills/skills/marten-projections-composite/SKILL.md): 40 lines changed, last 2026-11-30
- [ ] [skills/wolverine-integrations-critterwatch-lifecycle-diagnostics/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-lifecycle-diagnostics/SKILL.md): 40 lines changed, last 2026-12-04

### Moderate changes, 10 to 39 lines (46)

- [ ] [skills/critterstack-sdd-bobcat-authoring/references/event-model-binding.md](../ai-skills/skills/critterstack-sdd-bobcat-authoring/references/event-model-binding.md): 39 lines, last 2026-11-30
- [ ] [skills/wolverine-converting-from-nservicebus/SKILL.md](../ai-skills/skills/wolverine-converting-from-nservicebus/SKILL.md): 38 lines, last 2026-11-30
- [ ] [skills/wolverine-handlers-middleware/SKILL.md](../ai-skills/skills/wolverine-handlers-middleware/SKILL.md): 38 lines, last 2026-11-30
- [ ] [skills/wolverine-integrations-critterwatch-cli/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-cli/SKILL.md): 37 lines, last 2026-11-16
- [ ] [skills/wolverine-troubleshooting-message-routing/SKILL.md](../ai-skills/skills/wolverine-troubleshooting-message-routing/SKILL.md): 37 lines, last 2026-12-06
- [ ] [skills/wolverine-troubleshooting-transports/SKILL.md](../ai-skills/skills/wolverine-troubleshooting-transports/SKILL.md): 36 lines, last 2026-12-05
- [ ] [skills/critterstack-mcp-servers-for-your-app/SKILL.md](../ai-skills/skills/critterstack-mcp-servers-for-your-app/SKILL.md): 33 lines, last 2026-11-30
- [ ] [skills/wolverine-integrations-grpc/SKILL.md](../ai-skills/skills/wolverine-integrations-grpc/SKILL.md): 33 lines, last 2026-11-30
- [ ] [skills/wolverine-testing-with-testcontainers/SKILL.md](../ai-skills/skills/wolverine-testing-with-testcontainers/SKILL.md): 33 lines, last 2026-11-30
- [ ] [skills/wolverine-handlers-declarative-persistence/SKILL.md](../ai-skills/skills/wolverine-handlers-declarative-persistence/SKILL.md): 28 lines, last 2026-12-05
- [ ] [skills/wolverine-handlers-ioc-and-service-optimization/SKILL.md](../ai-skills/skills/wolverine-handlers-ioc-and-service-optimization/SKILL.md): 28 lines, last 2026-11-30
- [ ] [skills/wolverine-integrations-critterwatch-sql-query/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-sql-query/SKILL.md): 25 lines, last 2026-11-16
- [ ] [skills/critterstack-troubleshooting-multi-tenancy/SKILL.md](../ai-skills/skills/critterstack-troubleshooting-multi-tenancy/SKILL.md): 24 lines, last 2026-12-05
- [ ] [skills/wolverine-integrations-nats/SKILL.md](../ai-skills/skills/wolverine-integrations-nats/SKILL.md): 24 lines, last 2026-12-05
- [ ] [skills/wolverine-messaging-endpoint-modes/SKILL.md](../ai-skills/skills/wolverine-messaging-endpoint-modes/SKILL.md): 24 lines, last 2026-11-30
- [ ] [docs/install.md](../ai-skills/docs/install.md): 23 lines, last 2026-12-06
- [ ] [skills/marten-integration-testing/SKILL.md](../ai-skills/skills/marten-integration-testing/SKILL.md): 23 lines, last 2026-11-30
- [ ] [skills/critterstack-troubleshooting-schema-and-migrations/SKILL.md](../ai-skills/skills/critterstack-troubleshooting-schema-and-migrations/SKILL.md): 22 lines, last 2026-12-05
- [ ] [skills/wolverine-handlers-efcore/SKILL.md](../ai-skills/skills/wolverine-handlers-efcore/SKILL.md): 21 lines, last 2026-12-05
- [ ] [skills/wolverine-troubleshooting-http/SKILL.md](../ai-skills/skills/wolverine-troubleshooting-http/SKILL.md): 21 lines, last 2026-12-05
- [ ] [skills/marten-full-text-search/SKILL.md](../ai-skills/skills/marten-full-text-search/SKILL.md): 20 lines, last 2026-11-30
- [ ] [skills/wolverine-messaging-handler-idempotency/SKILL.md](../ai-skills/skills/wolverine-messaging-handler-idempotency/SKILL.md): 18 lines, last 2026-11-30
- [ ] [skills/wolverine-integrations-mqtt/SKILL.md](../ai-skills/skills/wolverine-integrations-mqtt/SKILL.md): 17 lines, last 2026-11-30
- [ ] [skills/polecat-cross-stream-operations/SKILL.md](../ai-skills/skills/polecat-cross-stream-operations/SKILL.md): 16 lines, last 2026-11-30
- [ ] [skills/wolverine-http-marten-integration/SKILL.md](../ai-skills/skills/wolverine-http-marten-integration/SKILL.md): 16 lines, last 2026-11-30
- [ ] [skills/wolverine-integrations-rabbitmq/SKILL.md](../ai-skills/skills/wolverine-integrations-rabbitmq/SKILL.md): 16 lines, last 2026-11-30
- [ ] [skills/wolverine-messaging-resiliency-policies/SKILL.md](../ai-skills/skills/wolverine-messaging-resiliency-policies/SKILL.md): 16 lines, last 2026-11-30
- [ ] [skills/marten-advanced-ancillary-stores/SKILL.md](../ai-skills/skills/marten-advanced-ancillary-stores/SKILL.md): 15 lines, last 2026-11-30
- [ ] [skills/marten-aggregate-handler-workflow/SKILL.md](../ai-skills/skills/marten-aggregate-handler-workflow/SKILL.md): 15 lines, last 2026-12-05
- [ ] [skills/marten-operation-side-effects/SKILL.md](../ai-skills/skills/marten-operation-side-effects/SKILL.md): 15 lines, last 2026-11-30
- [ ] [skills/wolverine-handlers-railway-programming/SKILL.md](../ai-skills/skills/wolverine-handlers-railway-programming/SKILL.md): 15 lines, last 2026-11-30
- [ ] [skills/wolverine-http-sagas/SKILL.md](../ai-skills/skills/wolverine-http-sagas/SKILL.md): 15 lines, last 2026-11-30
- [ ] [skills/wolverine-integrations-azure-service-bus/SKILL.md](../ai-skills/skills/wolverine-integrations-azure-service-bus/SKILL.md): 15 lines, last 2026-11-30
- [ ] [skills/wolverine-messaging-message-routing/SKILL.md](../ai-skills/skills/wolverine-messaging-message-routing/SKILL.md): 15 lines, last 2026-11-30
- [ ] [skills/wolverine-testing-test-parallelization/SKILL.md](../ai-skills/skills/wolverine-testing-test-parallelization/SKILL.md): 15 lines, last 2026-11-30
- [ ] [skills/marten-advanced-load-distribution/SKILL.md](../ai-skills/skills/marten-advanced-load-distribution/SKILL.md): 13 lines, last 2026-11-30
- [ ] [skills/marten-migration-v8-to-v9/SKILL.md](../ai-skills/skills/marten-migration-v8-to-v9/SKILL.md): 13 lines, last 2026-11-30
- [ ] [skills/wolverine-refactor-to-compiled-query/SKILL.md](../ai-skills/skills/wolverine-refactor-to-compiled-query/SKILL.md): 12 lines, last 2026-12-05
- [ ] [skills/critterstack-sdd-specs-from-model/references/spec-shapes.md](../ai-skills/skills/critterstack-sdd-specs-from-model/references/spec-shapes.md): 11 lines, last 2026-11-29
- [ ] [skills/marten-event-subscriptions/SKILL.md](../ai-skills/skills/marten-event-subscriptions/SKILL.md): 11 lines, last 2026-11-30
- [ ] [skills/polecat-migration-v4-to-v5/SKILL.md](../ai-skills/skills/polecat-migration-v4-to-v5/SKILL.md): 11 lines, last 2026-11-30
- [ ] [skills/wolverine-converting-from-mvc-core/SKILL.md](../ai-skills/skills/wolverine-converting-from-mvc-core/SKILL.md): 11 lines, last 2026-11-30
- [ ] [skills/wolverine-integrations-signalr/SKILL.md](../ai-skills/skills/wolverine-integrations-signalr/SKILL.md): 11 lines, last 2026-11-30
- [ ] [skills/wolverine-testing-integration-marten/SKILL.md](../ai-skills/skills/wolverine-testing-integration-marten/SKILL.md): 11 lines, last 2026-11-30
- [ ] [skills/marten-advanced-cross-stream-operations/SKILL.md](../ai-skills/skills/marten-advanced-cross-stream-operations/SKILL.md): 10 lines, last 2026-11-30
- [ ] [skills/wolverine-integrations-aws-sqs-sns/SKILL.md](../ai-skills/skills/wolverine-integrations-aws-sqs-sns/SKILL.md): 10 lines, last 2026-11-30

<details><summary>Minor changes, under 10 lines (26)</summary>

- [dotnet/README.md](../ai-skills/dotnet/README.md): 2 lines
- [skills/critterstack-arch-vertical-slice-fundamentals/SKILL.md](../ai-skills/skills/critterstack-arch-vertical-slice-fundamentals/SKILL.md): 7 lines
- [skills/critterstack-sdd-code-from-specs/references/automation-slice.md](../ai-skills/skills/critterstack-sdd-code-from-specs/references/automation-slice.md): 6 lines
- [skills/critterstack-sdd-code-from-specs/references/state-change-slice.md](../ai-skills/skills/critterstack-sdd-code-from-specs/references/state-change-slice.md): 6 lines
- [skills/marten-projections-event-enrichment/SKILL.md](../ai-skills/skills/marten-projections-event-enrichment/SKILL.md): 7 lines
- [skills/marten-projections-flat-table/SKILL.md](../ai-skills/skills/marten-projections-flat-table/SKILL.md): 9 lines
- [skills/wolverine-converting-from-eventstoredb/SKILL.md](../ai-skills/skills/wolverine-converting-from-eventstoredb/SKILL.md): 8 lines
- [skills/wolverine-converting-from-masstransit/SKILL.md](../ai-skills/skills/wolverine-converting-from-masstransit/SKILL.md): 8 lines
- [skills/wolverine-converting-from-mediatr/SKILL.md](../ai-skills/skills/wolverine-converting-from-mediatr/SKILL.md): 8 lines
- [skills/wolverine-converting-from-minimal-api/SKILL.md](../ai-skills/skills/wolverine-converting-from-minimal-api/SKILL.md): 9 lines
- [skills/wolverine-handlers-a-frame-architecture/SKILL.md](../ai-skills/skills/wolverine-handlers-a-frame-architecture/SKILL.md): 8 lines
- [skills/wolverine-handlers-pure-functions/SKILL.md](../ai-skills/skills/wolverine-handlers-pure-functions/SKILL.md): 8 lines
- [skills/wolverine-handlers-query-plans/SKILL.md](../ai-skills/skills/wolverine-handlers-query-plans/SKILL.md): 7 lines
- [skills/wolverine-http-hybrid-handlers/SKILL.md](../ai-skills/skills/wolverine-http-hybrid-handlers/SKILL.md): 7 lines
- [skills/wolverine-integrations-critterwatch-routing-diagnostics/SKILL.md](../ai-skills/skills/wolverine-integrations-critterwatch-routing-diagnostics/SKILL.md): 7 lines
- [skills/wolverine-integrations-pulsar/SKILL.md](../ai-skills/skills/wolverine-integrations-pulsar/SKILL.md): 7 lines
- [skills/wolverine-integrations-redis/SKILL.md](../ai-skills/skills/wolverine-integrations-redis/SKILL.md): 7 lines
- [skills/wolverine-migration-v5-to-v6/SKILL.md](../ai-skills/skills/wolverine-migration-v5-to-v6/SKILL.md): 9 lines
- [skills/wolverine-refactor-to-batched-loads/SKILL.md](../ai-skills/skills/wolverine-refactor-to-batched-loads/SKILL.md): 7 lines
- [skills/wolverine-refactor-to-query-plan/SKILL.md](../ai-skills/skills/wolverine-refactor-to-query-plan/SKILL.md): 7 lines
- [skills/wolverine-testing-with-mstest/SKILL.md](../ai-skills/skills/wolverine-testing-with-mstest/SKILL.md): 7 lines
- [skills/wolverine-testing-with-nunit/SKILL.md](../ai-skills/skills/wolverine-testing-with-nunit/SKILL.md): 7 lines
- [skills/wolverine-testing-with-tunit/SKILL.md](../ai-skills/skills/wolverine-testing-with-tunit/SKILL.md): 7 lines
- [skills/wolverine-troubleshooting-transports/references/aws-sqs-sns.md](../ai-skills/skills/wolverine-troubleshooting-transports/references/aws-sqs-sns.md): 2 lines
- [skills/wolverine-troubleshooting-transports/references/azure-service-bus.md](../ai-skills/skills/wolverine-troubleshooting-transports/references/azure-service-bus.md): 2 lines
- [skills/wolverine-troubleshooting-transports/references/mqtt.md](../ai-skills/skills/wolverine-troubleshooting-transports/references/mqtt.md): 6 lines

</details>

## CritterStackSamples

### New pages (40)

- [ ] [AspireWithKafka/README.md](../CritterStackSamples/AspireWithKafka/README.md): 84 lines, last changed 2026-12-06
- [ ] [AspireWithLocalStack/README.md](../CritterStackSamples/AspireWithLocalStack/README.md): 81 lines, last changed 2026-12-06
- [ ] [AspireWithPubsub/README.md](../CritterStackSamples/AspireWithPubsub/README.md): 80 lines, last changed 2026-12-06
- [ ] [AspireWithPulsar/README.md](../CritterStackSamples/AspireWithPulsar/README.md): 83 lines, last changed 2026-12-06
- [ ] [AspireWithRabbitMq/README.md](../CritterStackSamples/AspireWithRabbitMq/README.md): 91 lines, last changed 2026-12-06
- [ ] [CQRSWithMarten/README.md](../CritterStackSamples/CQRSWithMarten/README.md): 96 lines, last changed 2026-12-06
- [ ] [ConjoinedMultiTenantedEfCore/README.md](../CritterStackSamples/ConjoinedMultiTenantedEfCore/README.md): 125 lines, last changed 2026-12-06
- [ ] [DocumentIndexing/README.md](../CritterStackSamples/DocumentIndexing/README.md): 92 lines, last changed 2026-12-06
- [ ] [EFCoreSample/README.md](../CritterStackSamples/EFCoreSample/README.md): 99 lines, last changed 2026-12-06
- [ ] [EventSourcedSagas/README.md](../CritterStackSamples/EventSourcedSagas/README.md): 124 lines, last changed 2026-12-06
- [ ] [FaultEventsAndEncryption/README.md](../CritterStackSamples/FaultEventsAndEncryption/README.md): 94 lines, last changed 2026-12-06
- [ ] [FitnessStudioDcb/README.md](../CritterStackSamples/FitnessStudioDcb/README.md): 161 lines, last changed 2026-12-07
- [ ] [GreeterCodeFirstGrpc/README.md](../CritterStackSamples/GreeterCodeFirstGrpc/README.md): 87 lines, last changed 2026-12-06
- [ ] [GreeterProtoFirstGrpc/README.md](../CritterStackSamples/GreeterProtoFirstGrpc/README.md): 85 lines, last changed 2026-12-06
- [ ] [GreeterWithGrpcErrors/README.md](../CritterStackSamples/GreeterWithGrpcErrors/README.md): 93 lines, last changed 2026-12-06
- [ ] [InMemoryMediator/README.md](../CritterStackSamples/InMemoryMediator/README.md): 112 lines, last changed 2026-12-06
- [ ] [IncidentService/README.md](../CritterStackSamples/IncidentService/README.md): 98 lines, last changed 2026-12-06
- [ ] [LoanUnderwriting/README.md](../CritterStackSamples/LoanUnderwriting/README.md): 79 lines, last changed 2026-11-12
- [ ] [Middleware/README.md](../CritterStackSamples/Middleware/README.md): 109 lines, last changed 2026-12-06
- [ ] [MultiTenantedTodoService/README.md](../CritterStackSamples/MultiTenantedTodoService/README.md): 103 lines, last changed 2026-12-06
- [ ] [OptimizedArtifactWorkflowSample/README.md](../CritterStackSamples/OptimizedArtifactWorkflowSample/README.md): 117 lines, last changed 2026-12-06
- [ ] [OrderChainWithGrpc/README.md](../CritterStackSamples/OrderChainWithGrpc/README.md): 107 lines, last changed 2026-12-06
- [ ] [OrderManagement/README.md](../CritterStackSamples/OrderManagement/README.md): 126 lines, last changed 2026-12-06
- [ ] [OrderSagaSample/README.md](../CritterStackSamples/OrderSagaSample/README.md): 94 lines, last changed 2026-12-06
- [ ] [PingPong/README.md](../CritterStackSamples/PingPong/README.md): 84 lines, last changed 2026-12-06
- [ ] [PingPongWithGrpc/README.md](../CritterStackSamples/PingPongWithGrpc/README.md): 76 lines, last changed 2026-12-06
- [ ] [PingPongWithGrpcStreaming/README.md](../CritterStackSamples/PingPongWithGrpcStreaming/README.md): 80 lines, last changed 2026-12-06
- [ ] [PingPongWithRabbitMq/README.md](../CritterStackSamples/PingPongWithRabbitMq/README.md): 87 lines, last changed 2026-12-06
- [ ] [ProcessManagerViaHandlers/ProcessManagerViaHandlers/OrderFulfillment/README.md](../CritterStackSamples/ProcessManagerViaHandlers/ProcessManagerViaHandlers/OrderFulfillment/README.md): 17 lines, last changed 2026-12-05
- [ ] [ProcessManagerViaHandlers/README.md](../CritterStackSamples/ProcessManagerViaHandlers/README.md): 123 lines, last changed 2026-12-06
- [ ] [ProgressTrackerWithGrpc/README.md](../CritterStackSamples/ProgressTrackerWithGrpc/README.md): 81 lines, last changed 2026-12-06
- [ ] [Quickstart/README.md](../CritterStackSamples/Quickstart/README.md): 88 lines, last changed 2026-12-06
- [ ] [RacerWithGrpc/README.md](../CritterStackSamples/RacerWithGrpc/README.md): 89 lines, last changed 2026-12-06
- [ ] [SAMPLE-STANDARD.md](../CritterStackSamples/SAMPLE-STANDARD.md): 197 lines, last changed 2026-12-06
- [ ] [SagaFaults/README.md](../CritterStackSamples/SagaFaults/README.md): 129 lines, last changed 2026-12-06
- [ ] [SagasVsDurableWorkflows/EVALUATION.md](../CritterStackSamples/SagasVsDurableWorkflows/EVALUATION.md): 327 lines, last changed 2026-12-05
- [ ] [SagasVsDurableWorkflows/README.md](../CritterStackSamples/SagasVsDurableWorkflows/README.md): 153 lines, last changed 2026-12-06
- [ ] [TodoWebService/README.md](../CritterStackSamples/TodoWebService/README.md): 95 lines, last changed 2026-12-06
- [ ] [WebApiWithMarten/README.md](../CritterStackSamples/WebApiWithMarten/README.md): 104 lines, last changed 2026-12-06
- [ ] [WolverineChat/README.md](../CritterStackSamples/WolverineChat/README.md): 77 lines, last changed 2026-12-06

### Major changes, 40 or more lines (4)

- [ ] [CritterCrush/README.md](../CritterStackSamples/CritterCrush/README.md): 231 lines changed, last 2026-12-06
- [ ] [CritterCrush/models/README.md](../CritterStackSamples/CritterCrush/models/README.md): 187 lines changed, last 2026-12-02
- [ ] [README.md](../CritterStackSamples/README.md): 61 lines changed, last 2026-12-07
- [ ] [sample-projects.md](../CritterStackSamples/sample-projects.md): 54 lines changed, last 2026-12-05

### Moderate changes, 10 to 39 lines (3)

- [ ] [critterwatch/Embedded.Sqlite/README.md](../CritterStackSamples/critterwatch/Embedded.Sqlite/README.md): 27 lines, last 2026-11-22
- [ ] [critterwatch/Fleet.PostgresqlQueues/README.md](../CritterStackSamples/critterwatch/Fleet.PostgresqlQueues/README.md): 18 lines, last 2026-12-02
- [ ] [ShipmentTracking/README.md](../CritterStackSamples/ShipmentTracking/README.md): 15 lines, last 2026-12-06

## jasperfx.net website

### New pages (24)

- [ ] [news/alba-9.md](../jasperfx-net/news/alba-9.md): 524 lines, last changed 2026-11-30
- [ ] [news/critter-stack-ai-skills-1-18.md](../jasperfx-net/news/critter-stack-ai-skills-1-18.md): 78 lines, last changed 2026-11-30
- [ ] [news/critter-stack-on-net-11.md](../jasperfx-net/news/critter-stack-on-net-11.md): 223 lines, last changed 2026-11-30
- [ ] [news/critterwatch-1-2-the-explorers.md](../jasperfx-net/news/critterwatch-1-2-the-explorers.md): 164 lines, last changed 2026-11-07
- [ ] [news/decision-table-testing-with-bobcat.md](../jasperfx-net/news/decision-table-testing-with-bobcat.md): 471 lines, last changed 2026-11-12
- [ ] [news/improving-wolverine-through-chaos-testing.md](../jasperfx-net/news/improving-wolverine-through-chaos-testing.md): 263 lines, last changed 2026-11-08
- [ ] [news/indexing-json-documents-marten-polecat.md](../jasperfx-net/news/indexing-json-documents-marten-polecat.md): 735 lines, last changed 2026-11-16
- [ ] [news/managed-projection-distribution.md](../jasperfx-net/news/managed-projection-distribution.md): 422 lines, last changed 2026-11-17
- [ ] [news/product/[product].md](../jasperfx-net/news/product/[product].md): 5 lines, last changed 2026-11-07
- [ ] [news/recurring-jobs-with-wolverine-and-critterwatch.md](../jasperfx-net/news/recurring-jobs-with-wolverine-and-critterwatch.md): 369 lines, last changed 2026-11-04
- [ ] [news/series/[series].md](../jasperfx-net/news/series/[series].md): 5 lines, last changed 2026-11-07
- [ ] [news/stateful-resources-and-database-migrations.md](../jasperfx-net/news/stateful-resources-and-database-migrations.md): 468 lines, last changed 2026-11-10
- [ ] [news/tag/[tag].md](../jasperfx-net/news/tag/[tag].md): 5 lines, last changed 2026-11-07
- [ ] [news/tenants-taking-turns.md](../jasperfx-net/news/tenants-taking-turns.md): 222 lines, last changed 2026-11-13
- [ ] [our-products/ai-skills/index.md](../jasperfx-net/our-products/ai-skills/index.md): 8 lines, last changed 2026-11-07
- [ ] [our-products/alba/index.md](../jasperfx-net/our-products/alba/index.md): 8 lines, last changed 2026-11-07
- [ ] [our-products/bobcat/index.md](../jasperfx-net/our-products/bobcat/index.md): 8 lines, last changed 2026-11-07
- [ ] [our-products/critterstack/index.md](../jasperfx-net/our-products/critterstack/index.md): 7 lines, last changed 2026-11-30
- [ ] [our-products/critterwatch/index.md](../jasperfx-net/our-products/critterwatch/index.md): 8 lines, last changed 2026-11-07
- [ ] [our-products/fisher/index.md](../jasperfx-net/our-products/fisher/index.md): 8 lines, last changed 2026-11-07
- [ ] [our-products/marten/index.md](../jasperfx-net/our-products/marten/index.md): 8 lines, last changed 2026-11-07
- [ ] [our-products/polecat/index.md](../jasperfx-net/our-products/polecat/index.md): 8 lines, last changed 2026-11-07
- [ ] [our-products/weasel/index.md](../jasperfx-net/our-products/weasel/index.md): 8 lines, last changed 2026-11-07
- [ ] [our-products/wolverine/index.md](../jasperfx-net/our-products/wolverine/index.md): 8 lines, last changed 2026-11-07

### Major changes, 40 or more lines (6)

- [ ] [why-critter-stack/index.md](../jasperfx-net/why-critter-stack/index.md): 577 lines changed, last 2026-11-07
- [ ] [news/index.md](../jasperfx-net/news/index.md): 300 lines changed, last 2026-11-08
- [ ] [case-studies/index.md](../jasperfx-net/case-studies/index.md): 234 lines changed, last 2026-11-07
- [ ] [our-products/index.md](../jasperfx-net/our-products/index.md): 176 lines changed, last 2026-11-30
- [ ] [news/critter-stack-release-wave-october-2026.md](../jasperfx-net/news/critter-stack-release-wave-october-2026.md): 63 lines changed, last 2026-11-30
- [ ] [news/full-text-vector-hybrid-search-across-the-critter-stack.md](../jasperfx-net/news/full-text-vector-hybrid-search-across-the-critter-stack.md): 59 lines changed, last 2026-11-30

### Moderate changes, 10 to 39 lines (4)

- [ ] [about-us/index.md](../jasperfx-net/about-us/index.md): 18 lines, last 2026-11-07
- [ ] [news/critter-stack-week-in-review-2026-10-12.md](../jasperfx-net/news/critter-stack-week-in-review-2026-10-12.md): 14 lines, last 2026-11-30
- [ ] [news/critter-stack-ai-skills-1-14.md](../jasperfx-net/news/critter-stack-ai-skills-1-14.md): 11 lines, last 2026-11-30
- [ ] [news/critter-stack-ai-skills-1-17.md](../jasperfx-net/news/critter-stack-ai-skills-1-17.md): 11 lines, last 2026-11-30

<details><summary>Minor changes, under 10 lines (55)</summary>

- [news/announcing-critterwatch-0-8-0.md](../jasperfx-net/news/announcing-critterwatch-0-8-0.md): 2 lines
- [news/announcing-critterwatch-1-0-rc-1.md](../jasperfx-net/news/announcing-critterwatch-1-0-rc-1.md): 2 lines
- [news/announcing-polecat-event-sourcing-with-sql-server.md](../jasperfx-net/news/announcing-polecat-event-sourcing-with-sql-server.md): 1 lines
- [news/bobcat-test-automation-strategy.md](../jasperfx-net/news/bobcat-test-automation-strategy.md): 1 lines
- [news/codebase-is-the-prompt-ai-assisted-development.md](../jasperfx-net/news/codebase-is-the-prompt-ai-assisted-development.md): 1 lines
- [news/cqrs-is-easier-than-you-think.md](../jasperfx-net/news/cqrs-is-easier-than-you-think.md): 2 lines
- [news/critter-stack-in-review-2026-08-18.md](../jasperfx-net/news/critter-stack-in-review-2026-08-18.md): 1 lines
- [news/critter-stack-in-review-2026-10-30.md](../jasperfx-net/news/critter-stack-in-review-2026-10-30.md): 3 lines
- [news/critter-stack-week-in-review-2026-08-02.md](../jasperfx-net/news/critter-stack-week-in-review-2026-08-02.md): 2 lines
- [news/critter-stack-week-in-review-2026-10-05.md](../jasperfx-net/news/critter-stack-week-in-review-2026-10-05.md): 3 lines
- [news/critter-stack-workshops-what-they-actually-look-like.md](../jasperfx-net/news/critter-stack-workshops-what-they-actually-look-like.md): 2 lines
- [news/critterwatch-1-0-is-here.md](../jasperfx-net/news/critterwatch-1-0-is-here.md): 1 lines
- [news/critterwatch-1-1-dead-letter-management.md](../jasperfx-net/news/critterwatch-1-1-dead-letter-management.md): 1 lines
- [news/critterwatch-1-1-embedded-mode.md](../jasperfx-net/news/critterwatch-1-1-embedded-mode.md): 1 lines
- [news/critterwatch-1-1-failure-groups.md](../jasperfx-net/news/critterwatch-1-1-failure-groups.md): 1 lines
- [news/critterwatch-alerts.md](../jasperfx-net/news/critterwatch-alerts.md): 1 lines
- [news/critterwatch-runtime-multi-tenancy.md](../jasperfx-net/news/critterwatch-runtime-multi-tenancy.md): 2 lines
- [news/ef-core-is-better-with-wolverine.md](../jasperfx-net/news/ef-core-is-better-with-wolverine.md): 1 lines
- [news/ef-core-multi-tenancy-with-wolverine.md](../jasperfx-net/news/ef-core-multi-tenancy-with-wolverine.md): 1 lines
- [news/event-and-message-metadata-in-the-critter-stack.md](../jasperfx-net/news/event-and-message-metadata-in-the-critter-stack.md): 1 lines
- [news/f5-experience-with-wolverine-messaging.md](../jasperfx-net/news/f5-experience-with-wolverine-messaging.md): 2 lines
- [news/fastest-possible-http-queries-with-marten.md](../jasperfx-net/news/fastest-possible-http-queries-with-marten.md): 1 lines
- [news/friction-free-ef-core-integration-testing.md](../jasperfx-net/news/friction-free-ef-core-integration-testing.md): 1 lines
- [news/generate-ef-core-migrations-with-weasel.md](../jasperfx-net/news/generate-ef-core-migrations-with-weasel.md): 1 lines
- [news/how-the-critter-stack-got-to-aot-compliance.md](../jasperfx-net/news/how-the-critter-stack-got-to-aot-compliance.md): 3 lines
- [news/inaugural-video-talking-with-jasperfx-founder-jeremymiller.md](../jasperfx-net/news/inaugural-video-talking-with-jasperfx-founder-jeremymiller.md): 2 lines
- [news/integration-testing.md](../jasperfx-net/news/integration-testing.md): 2 lines
- [news/introducing-bobcat-supervisor.md](../jasperfx-net/news/introducing-bobcat-supervisor.md): 3 lines
- [news/introducing-bobcat.md](../jasperfx-net/news/introducing-bobcat.md): 4 lines
- [news/introducing-critter-stack-ai-skills.md](../jasperfx-net/news/introducing-critter-stack-ai-skills.md): 2 lines
- [news/introducing-critterwatch.md](../jasperfx-net/news/introducing-critterwatch.md): 2 lines
- [news/jasperfx-in-2025.md](../jasperfx-net/news/jasperfx-in-2025.md): 2 lines
- [news/jasperfx-youtube-channel.md](../jasperfx-net/news/jasperfx-youtube-channel.md): 2 lines
- [news/jeremy-on-dotnetrocks.md](../jasperfx-net/news/jeremy-on-dotnetrocks.md): 2 lines
- [news/jeremy-on-multi-tenancy.md](../jasperfx-net/news/jeremy-on-multi-tenancy.md): 7 lines
- [news/marten-9-polecat-4-wolverine-6-live.md](../jasperfx-net/news/marten-9-polecat-4-wolverine-6-live.md): 1 lines
- [news/marten-as-document-database.md](../jasperfx-net/news/marten-as-document-database.md): 2 lines
- [news/marten-as-event-store.md](../jasperfx-net/news/marten-as-event-store.md): 2 lines
- [news/meet-weasel-critter-stack-schema-engine.md](../jasperfx-net/news/meet-weasel-critter-stack-schema-engine.md): 1 lines
- [news/multi-tenancy-end-to-end-with-wolverine.md](../jasperfx-net/news/multi-tenancy-end-to-end-with-wolverine.md): 1 lines
- [news/never-skip-an-event-marten-high-water-detection.md](../jasperfx-net/news/never-skip-an-event-marten-high-water-detection.md): 2 lines
- [news/official-support-plans-for-marten-and-wolverine.md](../jasperfx-net/news/official-support-plans-for-marten-and-wolverine.md): 2 lines
- [news/one-application-many-brokers-wolverine-multi-transport-multi-tenancy.md](../jasperfx-net/news/one-application-many-brokers-wolverine-multi-transport-multi-tenancy.md): 2 lines
- [news/open-core-model.md](../jasperfx-net/news/open-core-model.md): 2 lines
- [news/ordered-messaging-without-the-locks-wolverine-global-partitioning-and-re-sequencer.md](../jasperfx-net/news/ordered-messaging-without-the-locks-wolverine-global-partitioning-and-re-sequencer.md): 1 lines
- [news/oss-lessons-learned.md](../jasperfx-net/news/oss-lessons-learned.md): 2 lines
- [news/polecat-sql-server-native-event-store-whitepaper.md](../jasperfx-net/news/polecat-sql-server-native-event-store-whitepaper.md): 1 lines
- [news/postgresql-superpowers-in-action-at-buildstuff.md](../jasperfx-net/news/postgresql-superpowers-in-action-at-buildstuff.md): 2 lines
- [news/practical-introduction-to-event-sourcing.md](../jasperfx-net/news/practical-introduction-to-event-sourcing.md): 2 lines
- [news/result-pattern-or-exceptions-wolverine-neither.md](../jasperfx-net/news/result-pattern-or-exceptions-wolverine-neither.md): 1 lines
- [news/the-critter-stack-at-net-2003.md](../jasperfx-net/news/the-critter-stack-at-net-2003.md): 2 lines
- [news/why-a-jasperfx-support-contract.md](../jasperfx-net/news/why-a-jasperfx-support-contract.md): 2 lines
- [news/wolverine-five-million-downloads.md](../jasperfx-net/news/wolverine-five-million-downloads.md): 1 lines
- [news/wolverine-http-vertical-slice-architecture.md](../jasperfx-net/news/wolverine-http-vertical-slice-architecture.md): 1 lines
- [news/wolverine-undisputed-champion-low-ceremony-code.md](../jasperfx-net/news/wolverine-undisputed-champion-low-ceremony-code.md): 1 lines

</details>
