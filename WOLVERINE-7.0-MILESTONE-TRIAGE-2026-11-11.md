# Wolverine 7.0 milestone triage — draft for Jeremy, 2026-11-11 (noon Central)

**Gate:** no Wolverine 7.0 alpha until the `7.0` milestone has fewer than 10 open issues.
**Today:** 50 open (15 closed). They split three ways:

| Bucket | Count | What closes them |
|---|---|---|
| Plan nodes still being worked or queued | 13 | the runner, over the next day or two |
| Plan nodes Stoat already counts **done but accepted as partial**, issue still open on GitHub | 12 | nobody, until the partials sweep closes or re-files them |
| Issues outside the Stoat plan | 25 | you: keep, move or close |

The second row is the catch: the partials sweep is scheduled **after** the alpha, but these 12 open issues count against the alpha gate. Either the sweep moves ahead of the alpha, or the gate counts only issues that are not accepted partials. The recommendation below assumes the sweep moves first; it is mostly closes, and the spun-out issues go on a 7.1 milestone that does not exist yet.

## 1. Plan nodes done but still open on GitHub (12) — sweep now

Each closed as partial by the train. Recommendation per issue: **close, and spin the leftovers into a 7.1 issue only where the text below names real work.**

| Issue | Node | Left out (from the claim) | Recommendation |
|---|---|---|---|
| #5131 | `p0-tooling-wolverine` | take-local-upstream: issue does not define it | close; the one leftover (`take-local-upstream`) was never defined |
| #5132 | `p0-openapi-check` | #if NET11_0_OR_GREATER fork of transformer code: Wolverine has no OpenApi transformer code; Verify the 3.11.x  | close; Wolverine has no OpenApi transformer code to fork |
| #5137 | `wv-hc-handlerfor-routing` | Opt-in B local queue naming: opts.LocalRouting.NameQueuesByHandlerType() (plan doc 'Local  | close; `NameQueuesByHandlerType()` opt-in → 7.1 issue if you still want it |
| #5143 | `wv-cons-ops-subscriptions` | Projection outbox unified over JasperFx IMessageOutbox/IMessageBatch (needs JasperFx 3.0 v; One subscription r | close; projection outbox over `IMessageOutbox`/`IMessageBatch` → 7.1 issue (needs the JasperFx 3 contracts now on main) |
| #5144 | `wv-cons-outbox` | Register the outbox through JasperFx 3 AddSaveListener / IDbTransactionParticipant and col; Delete Polecat Flu | close; `AddSaveListener`/`IDbTransactionParticipant` registration + collapsing the three adapters → one 7.1 issue |
| #5145 | `wv-cons-docexists-tenanted` | Item 3: IDocumentStoreAdapter per store. It depends on #5144's leftovers (OpenOutboxedSess; Item 4: delete the | close; `IDocumentStoreAdapter` + the duplicate-type deletions (your API call) → one 7.1 issue |
| #5149 | `wv-deps` | MQTT (now #5495); NATS.Net 3 and Protobuf 4 deferred | close; NATS.Net 3 / Protobuf 4 → 7.1 issue only if you want them |
| #5153 | `aspire-community-toolkit` | Pulsar hosting package in CommunityToolkit/Aspire; LocalStack SQS/SNS hosting integration upstream; GCP Pub/Su | close or move whole to 7.1; 0 of 3 done, all upstream contributions |
| #5191 | `wv-restore-v6-defaults` | Restore entry + guide row for #5192 queue tables (deterministic ordering, SQL Server throu; Restore entry + gu | close; every leftover was a flip node's own restore line, and they landed |
| #5192 | `wv-queue-tables-new-only` | Wire RestoreV6Defaults(): each transport reads runtime.Options.V6DefaultsRestored in its f; Add the rows for t | close once `RestoreV6Defaults()` sets `QueueV6DefaultsRestored` (a one-line follow-up, still open from #5476) |
| #5196 | `wv-tenancy-strict` | gRPC: stop trusting client tenant-id header / make zero-config detection opt-in; Test 10: receiving side dead- | **keep in 7.0**: 6 of 16; gRPC header trust and the remaining receive-side tests are breaking-by-default behaviour that must ship with the flip, not after it |
| #5198 | `wv-remove-dead-flags` | Kafka UseReadCommitted() kept, not deleted: Dekaf 1.25.0 defaults to IsolationLevel.ReadUn | close; `UseReadCommitted()` stays because Dekaf defaults differ — document it, done |

Net: **11 close, 1 keep** (`wv-tenancy-strict`), about **5 new 7.1 issues**.

## 2. Plan nodes still being worked or queued (13) — leave on 7.0

These close as the runner lands them; nothing to decide except two that are not 7.0 blockers:

| Issue | Node | Note |
|---|---|---|
| #5128 | `wv-otel-naming` (open) | 7.0: Meter name becomes "Wolverine" and WolverineOptions.ServiceName h |
| #5139 | `wv-hc-api-identity` (open) | HandlerChain 1:1 steps 7-8: remove MultipleHandlerBehavior; ChainsFor/ |
| #5140 | `wv-hc-tests-docs` (open) | HandlerChain 1:1 steps 9-10: 37 enum-referencing test files, ~82 multi |
| #5147 | `wv-http-compat` (open) | Wolverine.Http vs ASP.NET Core 11: CSRF default on form endpoints, asy |
| #5148 | `wv-options-json` (open) | IAsyncStartupValidator for connection budgets; JsonSerializerContext o |
| #5150 | `wv-runtime-async-bench` (open) | a measurement, not a feature; could move to 7.1 or close when the rig runs tonight |
| #5151 | `rel-repin` (open) | release mechanics, closes at the alpha itself |
| #5152 | `wv-servicedefaults` (open) | Aspire glue; fine in 7.0 but not a blocker — move to 7.1 if it is the last one standing |
| #5154 | `migration-guide-wolverine` (open) | Wolverine 7 migration guide (docs/guide/migration.md): HandlerChain 1: |
| #5155 | `migration-guides-complete` (open) | closes at the alpha itself |
| #5167 | `wv-scheduled-group-id` (open) | schema change (group_id column) → belongs in 7.0 |
| #5459 | `wv-exception-mapping` (open) | Wolverine 7: one 409 concurrency mapping over the JasperFx.Events exce |
| #5488 | `wv-alba9` (open) | small, lands today or tomorrow |

## 3. Outside the plan (25) — keep / move / close

Rule applied: **7.0 is for breaking changes, schema changes, default flips and upgrade safety.** Features that can ship in a minor go to 7.1. Bugs get fixed and lose the milestone question.

### Keep in 7.0 (8)

| Issue | Why it must be 7.0 | Next step |
|---|---|---|
| #5495 WolverineFx.MQTT → MQTTnet 5, Mqtt5 retired | your decision today; package removal is breaking | node `wv-mqtt-consolidate`, approved |
| #5496 backfill NULL `received_at` before the IdAndDestination PK migration | 7.0 upgrade safety; a database with one such row fails startup | small; node or do it in `wv-hc-tests-docs` |
| #3645 timestamp headers in a parseable format | wire-format change = major only; community PR #5407 is open | review #5407; confirm 6.64 already reads the new format before merging |
| #5450 metrics tag `message.type` collides with the OTel semantic convention | renaming a metric tag breaks dashboards; `wv-otel-naming` already breaks the meter name | fold into `wv-otel-naming` (#5128), close #5450 when it lands |
| #5345 `LastModified` on the base `Saga` | adds a column to every saga table = schema change | small; make it a node behind `wv-queue-tables-new-only`'s pattern (restore line not needed) |
| #3576 reconcile divergence detection with JasperFx 3's `ApplicationAssemblyReuseWarning` | JasperFx 3 is in; the duplicate warning is a 7.0 cleanup | small; node or fold into `wv-deps`'s successor |
| #4201 `EventModelSliceDescriptor.HandlerType` singular | HandlerChain 1:1 makes one chain per handler type; `MessageHandlerDescriptor.HandlerType` lands in #5139 | likely already fixed by #5139; verify in `wv-hc-tests-docs` and close |
| #5344 more opt-ins that could become defaults (erdtsieck) | any flip you accept is breaking and must ship in 7.0 | time-box: pick the flips this week, file each as a node, close the issue |

### Fix as bugs, no milestone needed (3)

| Issue | Status | Next step |
|---|---|---|
| #5456 recurring schedule breaks `codegen-preview`/`describe` | community PR #5457 open | review and merge; closes the issue |
| #5463 Wolverine.HTTP reads form data synchronously | community PR #5464 open | review and merge (a behaviour change, so 7.0 is the right vehicle anyway) |
| #5458 Solo mode on Polecat: paused subscription agent keeps advancing | bug, no PR | fix on main; small |

### Move to 7.1 (13)

| Issue | Why it can wait |
|---|---|
| #3476 Epic: dead-letter queue depth | feature epic, additive |
| #3478 Epic: Kafka exactly-once | feature epic; wants the Dekaf transport to settle first |
| #3479 Epic: unified replay/seek API | feature epic, additive |
| #4226 Proposal: declarative AI agent / chat support | proposal |
| #5401 read-your-writes for async projections | CQRS-survey feature, additive |
| #5402 sequence-aware dead lettering | CQRS-survey feature; pairs with #3476 |
| #5403 WolverineFx.Analyzers | separate package, ships any time |
| #5404 module boundary verification + diagram | additive tooling |
| #5405 durable workflow-as-code | large feature |
| #5415 first-class event-sourced sagas | large feature |
| #3475 Azure Service Bus: cancel scheduled messages | additive |
| #4484 saga identity from the saga-id header | additive |
| #5170 memory pressure at 52k agents (erdtsieck) | decide the direction now in a comment; the implementation is 7.1 unless it changes a default |

### Close (1)

| Issue | Why |
|---|---|
| #3521 `RememberedApplicationAssembly` pins discovery | #3530 shipped the loud warning; the remaining work is #3576 |

## 4. The arithmetic

| Step | Open on 7.0 after it |
|---|---|
| today | 50 |
| close 11 accepted partials, keep `wv-tenancy-strict` | 39 |
| move 13 to 7.1, close #3521 | 25 |
| merge #5457, #5464; fix #5458 | 22 |
| runner lands the 13 in-flight nodes (incl. `wv-alba9`, `wv-mqtt-consolidate`, HandlerChain 9-10) | 9 at most, fewer as the "keep" items are folded in |

So the gate is reachable this week with the moves above, but only if the partials sweep happens before the alpha rather than after it. Needs a `7.1` milestone first.

## What I did not do
Nothing was moved, closed or filed. Every row is a recommendation for you to react to.

---

## Decisions (running log, triage session `wv-7-0-triage`, 2026-11-11 afternoon)

Live re-check at ~2:45 PM Central: **43 open** on 7.0 (was 50). Closed since the draft: #5128, #5147, #5148, #5152, #5167, #5459, #5495, #5496; new: #5501. Done-in-Stoat-but-open grew 12 → 15 (+#5139, #5140, #5154). In flight: #5488, #5501, #5150, plus #5151 and #5155 (close at the release).

1. **Partials sweep moves ahead of the alpha** (Jeremy: "Sweep now"). Done:
   - Created GitHub milestone **`7.1`** (#74) on JasperFx/wolverine.
   - Stoat: `wv-partials-sweep` no longer depends on `wv-publish`; **`wv-publish` now depends on `wv-partials-sweep`**; node retitled/briefed as a before-alpha step, with #5139/#5140/#5154 added.
2. **Plain closes** (Jeremy: close all four): closed #5131, #5132, #5154, #5198 with a decision comment each.
3. **RestoreV6Defaults() doesn't restore the queue-table defaults** (found while checking #5192: `QueueV6DefaultsRestored` is never set outside tests; guide warns at migration.md:284). Jeremy: new 7.0 issue + node. Filed **#5511** (7.0); Stoat node **`wv-restore-v6-queue-tables`** (deps `wv-tfm`, `wv-restore-v6-defaults`; manual-review; opus); `wv-publish` now depends on it. Closed #5191, #5192 pointing at #5511.
4. **Store-consolidation trio** (Jeremy: 7.1 issue for internals + 7.0 [Obsolete] issue; agent proposes the core API names and asks him first). Filed **#5513** (7.1, no node) and **#5514** (7.0); Stoat node **`wv-cons-obsolete-duplicates`** (deps `wv-tfm`, `wv-cons-docexists-tenanted`; manual-review; opus; first step = ask_person for names); `wv-publish` depends on it. Closed #5143, #5144, #5145 pointing at them.
5. **Rest of the partials.** Closed #5139 → CritterWatch#1450 (`cw-agent-2x`; added a comment there naming EmbeddedApp.cs:221) and #5140 → ai-skills#327 (`skills-wolverine-v6-to-v7`). **Moved #5153 to 7.1.** Closed #5137 → filed **#5518** (7.1, NameQueuesByHandlerType opt-in, no node). Closed #5149 → filed **#5517** (7.0, NATS.Net 3); Stoat node **`wv-nats3`** (dep `wv-tfm` — #5149 has no `wv-deps` node in the live plan; manual-review; opus); `wv-publish` depends on it. Google.Protobuf 4: no issue until 4.0 GA. **#5196 kept on 7.0.**
6. **Outside-the-plan moves.** Moved to 7.1 (comment each): #3475, #3476, #3478, #3479, #4226, #4484, #5401, #5402, #5403, #5404, #5405, and **#3521 (moved, not closed — Jeremy)**. **Kept on 7.0 (Jeremy): #5170, #5415.**
   - Meanwhile the runner landed #5511 (`wv-restore-v6-queue-tables`, PR #5516), #5501 and #5488.
7. **Quick ones.** Closed #4201 (fixed by HandlerChain 1:1; CritterWatch fan-out retirement → CritterWatch#1450). **#5456/#5463: Jeremy reviews community PRs #5457/#5464 himself** (no nodes). New Stoat nodes on existing issues: **`wv-polecat-solo-pause`** (#5458, dep `wv-tfm`) and **`wv-metrics-message-type-tag`** (#5450 → `wolverine.message.type`, deps `wv-tfm`, `wv-otel-naming`); both manual-review/opus, `wv-publish` depends on both.
8. **Smaller items.** **#3645 / PR #5407: Jeremy undecided — "Leave this pull request be"; untouched, stays on 7.0** (note: no published 5.x has the #4583 reader; latest 5.x on nuget is 5.41.0). **#5150 kept on 7.0** (decides the runtime-async default before the alpha). New nodes on existing issues: **`wv-assembly-reuse-warning`** (#3576; blocker jasperfx#697 closed 8/23; brief prefers consolidating onto JasperFx's detection if Wolverine's regression tests pass, else ask Jeremy) and **`wv-saga-last-modified`** (#5345; EF Core users will need a migration — goes in the guide). Both dep `wv-tfm`, manual-review/opus; `wv-publish` depends on both.
9. **#5344 opt-ins → defaults.** Taken: durable scheduled msgs (when a store exists), PG inbox partitioning, DLQ expiration, inbox/outbox stale times → **#5519** / node `wv-5344-durability-defaults`; RejectUnparseableHeaderValues, auto FluentValidation ProblemDetails, EnableRelayOfUserName on + claim hook → **#5520** / `wv-5344-http-defaults`; remove EnableAutomaticFailureAcks, EnableRecurringMessages internal, SuccessLogLevel docs → **#5521** / `wv-5344-removals`; Static codegen in Production **applied by Wolverine only** (JasperFx's shared profile untouched; Production profile lives in JasperFxOptions) → **#5523** / `wv-5344-static-codegen-production`. **Declined (kept opt-in):** AutoApplyTransactions, all-durable-when-store, UnknownMessageBehavior=DLQ. All four nodes: deps `wv-tfm`, `wv-restore-v6-defaults`; manual-review/opus; `wv-publish` depends on each. Closed #5344 with the full taken/declined list (@-mentioned erdtsieck).
10. **#5170 and #5415: no nodes for now** (Jeremy). Both stay on 7.0 without plan nodes until he writes the design direction into each issue.
11. **CritterWatch follow-up for PR #5522** (Jeremy: CritterWatch must use the new name for Wolverine >= 7.0; also cover #5508's dotted metric names in one issue). Filed **JasperFx/CritterWatch#1673** (2.0 milestone): every metrics source (Prometheus, App Insights, Datadog, the Grafana dashboard) picks the tag key and instrument names per service from its reported `WolverineVersion`, reading both when the version is unknown or the fleet is mixed. Stoat node **`cw-metrics-message-type-tag`** (dep `wv-metrics-message-type-tag`; manual-review; opus); **`cw-gate` now depends on it**. Commented on wolverine#5450 with the pointer. Related: CritterWatch#1670 (configurable label keys), #1514 (Datadog names).
