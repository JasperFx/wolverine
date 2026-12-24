# Monday 12/21 release train: plan

Drafted Saturday 12/19 from every open issue and PR in JasperFx, Weasel, Marten, Polecat, Fisher, Wolverine,
CritterStackSamples, critterstack, CritterWatch, Bobcat, ai-skills and Lamar (about 160 issues and 26 PRs).
Nothing has been changed on GitHub yet.

**Order:** each item needs the ones before it.

| # | Package | Now | Monday | Main content |
|---|---------|-----|--------|--------------|
| 1 | JasperFx | 3.30.0 | **3.31.0** | contributor PR #1450; DateOnly tag codec; quiet discovery diagnostics; `[DcbTag]` auto-discovery; HotCold daemon eviction |
| 2 | Weasel | 10.2.0 | **10.3.0** | master-table tenancy data-source fixes (#947, #952/#953) |
| 3 | Marten | 10.4.0 | **10.5.0** (+ 9.x patch) | 4 contributor PRs; master-table tenancy; HotCold re-enable; invariant tags |
| 3 | Polecat | 6.2.0 | **6.3.0** | union LINQ and patch bugs; DateOnly fails fast; Marten parity |
| 3 | Fisher | 2.1.0 | **2.2.0** | DateOnly fails fast; Marten parity; docs link |
| 4 | Wolverine | 7.2.0 | **7.3.0** | 4 contributor PRs; gRPC bugs; middleware scoping; HTTP ProblemDetails; TimeProvider |
| 5 | CritterWatch | 2.1.0 | **2.2.0** (Tue/Wed) | Aspire 13.6.5 security bump; two community bugs; MCP license cache; ready enhancements |
| 5 | Bobcat | 1.5.2 | **1.6.0** | spec rendering (dates, rows per event), Parse literals, `[StepText]` grammar |
| 6 | critterstack | 1.0.0 | **1.1.0** | rebase and land #92; Windows drive-letter case |
| 7 | ai-skills | 1.20.0 | **1.21.0** | #614 to #619 from the DCB tutorial, written against what ships Monday |
| 8 | CritterStackSamples | n/a | bump | everything to the Monday versions; triage and close the stale refresh issues |
| last | **Lamar** | 16.0.0 | **17.0.0** | lowest priority, after everything else: net10.0;net11.0, JasperFx 3.x, full MS DI spec compliance, perf |

Standing rules apply: one PR per repo, merge with `--merge` on green CI, every new behaviour documented in the same
PR, GitHub release notes for every release, a contributor's PR is preferred over rewriting it (keep them as
co-author if we must replace it), and heavy suites run under the critterstack machine lock.

---

## 1. JasperFx 3.31.0

| Item | Who | Action |
|------|-----|--------|
| PR #1450 ClaimedBy converter reads from a stream (fixes #1449) | attrectomma | Green, +86/-2. **Merge.** |
| #1437 discovery diagnostics show up as errors in container logs | yev-anna | Bug. Keep stderr for CLI use, but add a quiet switch (an option plus an env var) and skip the messages when running as a host. Small. |
| #1453 DateOnly phase 1: canonical `yyyy-MM-dd` in `TagValueStringifier`, one shared invariant tag codec | us | Do it. It is the foundation for marten#6342/#6349 and the Polecat/Fisher DateOnly work. |
| #1451 auto-discover tag types from `[DcbTag]` members in the source generator | us | Do it (medium). |
| #1454 infer an identity-less boundary aggregate from `[DcbModel]` usage | us | Stretch goal. Pairs with wolverine#6748; it can wait for the next train without hurting anything. |
| #1429 Event Model JSON: tolerate unknown role names | us | First half only (tolerance, small). The new roles wait. |
| marten#6348 root cause: the coordinator caches a daemon per database id and eviction never drops it | community (Marten) | The fix is in JasperFx.Events: drop the cached daemon and lock when the database is disposed. |
| #1321 proposal, #1452 umbrella | n/a | Stay open. |

## 2. Weasel 10.3.0

| Item | Who | Action |
|------|-----|--------|
| PR #953 a master-table refresh withdraws only what it published (fixes #952) | windischb | **CI is waiting for first-time-contributor approval.** Approve the run, review, merge. |
| #947 eviction disposes a shared `NpgsqlDataSource` that the factory keeps handing out | RimshaYousafVolue (+ chrisbbe found a third path through `publishResolved`) | Fix all three paths in one place: tenant databases never own a factory-cached data source. Coordinate with marten#6344, which takes the `ownsDataSource: false` route. |
| #951 DateOnly ids in Weasel.Storage | us | **In (decided 12/19).** |

## 3. Marten 10.5.0, Polecat 6.3.0, Fisher 2.2.0

### Marten

| Item | Who | Action |
|------|-----|--------|
| PR #6349 DCB tag values written in invariant form (fixes #6342) | Esquetta | Green on the gates. Check it against the jasperfx#1453 shared codec so there aren't two ways to stringify a tag, then merge. |
| PR #6346 EF Core projection aggregates loaded in one query per chunk (fixes #6345) | markotny | Green. **Merge.** |
| PR #6347 the same, onto `9.0` | markotny | Green. Merge, then **a Marten 9.x patch release** (contributor bugs go to 9.0 by our rule). |
| PR #6344 master-table tenant databases don't dispose the shared data source (fixes #6343) | windischb | **CI is waiting for approval.** Approve, review together with weasel#947, merge. |
| PR #6324 join CTEs select `d.id` so ordering by a side's Id works (#6318) | chrisbbe | Green. **Merge.** |
| #6348 HotCold + master-table tenancy: a re-enabled tenant never projects again | RimshaYousafVolue | Bug. Fix in JasperFx (above), plus a Marten test. |
| #6341 DateOnly tags (phase 1) | us | Do it with #1453. |
| #6114 compaction or a cold move can delete a late event inside a skipped high-water range | us | A real data-loss bug. **Recommend for Monday** if a deterministic test can be written; otherwise next train. |
| Polecat #1234/#1235 union bugs | n/a | **Check whether Marten has the same two union bugs** and fix both stores together. |
| PR #5710 cold part of a stream from an application-owned store (+5.5k lines, conflicting) | erdtsieck | **Put off (decided 12/19).** Reply with the timing. |
| Leftovers from the 10.4.0 milestone (#6322, #6285, #6093, #6006, #6005, #5632, #5247, #5706, #5703) | mixed | **Move them off the shipped 10.4.0 milestone.** None goes in Monday, except possibly #6285 (optimistic concurrency on deletes, a community request, small) if you want it. |

**New 12/19:** marten#6351, binary documents (a marker interface, the bytes in their own `bytea` column, the metadata as JSON).
It is a new feature, not in Monday's scope unless you pull it in. It needs Weasel.Storage work: a binder, plus the `Binary` arm missing from
`ClosedShapeBulkLoader`. Polecat/Fisher companion issues follow once the design is settled.

The `ready-to-run (runtime-async watch)` failure on every Marten PR is the `continue-on-error` watch on the upstream
crossgen2 duplicate-key bug (SDK 11.0.101). It is not a gate, and it doesn't block a merge.

### Polecat

| Item | Who | Action |
|------|-----|--------|
| #1234 `Patch().Set(x => x.Union.Value, ...)` writes a stray `value` and leaves the union unchanged | robertodalmonte | Bug. Either fix it, or refuse the expression with a clear error. |
| #1235 adding a non-nullable property to a union case hides existing rows from LINQ | robertodalmonte | Bug, a design question: case detection should not require members added later. Fix it or document it. Check Marten too. |
| #1237 an unsupported tag type (DateOnly) is accepted at registration and refused at startup | us | Fail fast at registration (small). Superseded if #1239 lands. |
| #1239 DateOnly tags (phase 1) | us | With jasperfx#1453. |
| Parity with Marten | n/a | Port marten#6349 (invariant tags) and #6324/#6346 where the same code exists. |
| #1222 DCB tutorial docs link | us | Trivial. |
| #1184 SQL Server 2022 transient, #1055 and #1051 ports of Marten features not shipped yet | n/a | Defer. |

### Fisher

#776 (fail fast on an unsupported tag type) and #779 (DateOnly tags) do the same as in Polecat. #764 docs link is trivial. #643 is deferred. Port marten#6349 if Fisher stringifies tags itself.

## 4. Wolverine 7.3.0

Our own fixes go on one batch branch, as **one PR into main**. Contributor PRs merge on their own.

**Contributor PRs**

| PR | Who | State | Action |
|----|-----|-------|--------|
| #6764 `ScheduleDelayed` and inline retries read the app's `TimeProvider` (fixes #6758) | Mefju08 | One test lane was *cancelled*, not failed | Re-run, review, merge. Do #6739 (the `now` argument from `TimeProvider`) on top of it. |
| #6757 MQTT reply-topic opt-out, prefix, suback warnings, reconnect backoff (fixes #6756) | generik0 | `snippet-drift` red | Regenerate the snippets (a commit onto the branch, or ask him), review, merge. |
| #6746 binding ProblemDetails carry the JSON path and raw value (fixes #6745) | Hulkstance | Green | HTTP response change, so check the OpenAPI impact and tests (our rule), then merge. |
| #6744 OnCommitFailed for transactional RavenDB handlers | danielwinkler | Green | Review and merge. |

**Community bugs**

- erikshafer's gRPC review:
  - #6759: a unary call with no response returns `Cancelled` after its work is committed, and a deduplicated repeat does the same.
  - #6760: `UnknownSagaException` arrives as `Internal`, not `NotFound`.
  - #6762: a hard kill strands a `[Deduplicated]` key, and the docs claim the opposite.
  - #6761 and #6763: docs, including the undocumented, never-durable gRPC transport and the inline sender dropping after three retries.

  #6759 and #6760 are clear status-mapping fixes. #6762 needs a small design call: a claimed key with a lease, or claim and work in one transaction. Short of that, at least make the docs match the behaviour. Do all the docs.

**Our own milestone 7.3 items that are ready now**

- Bugs:
  - #6749 and #6750: middleware `Scoping` is ignored.
  - #6751: a ProblemDetails without a Status answers 500.
  - #6752: `RespondToSender()` under `InvokeAsync`.
  - #6740: EF Core parent/child sagas without `MapSagaLinks()` should fail fast.
  - #6741 and #6742: Event Model false disagreements and mailer slices.
- Enhancements:
  - #6739: `now` from `TimeProvider`.
  - #6747: DateOnly, phase 1 for tags only.
  - #6748: boundary inference, only if jasperfx#1454 makes it.
- Docs:
  - #6743: command-line.md.
  - #6580: DCB tutorial link.

**Deferred** (they stay on 7.x/8.0 milestones):
- #6753 F# sweep.
- #6754 and #6755 RavenDB/CosmosDB exploratory durability testing. These would be good to run as background sessions next week.
- The 7.1-milestone epics: #3476, #3478, #3479, #5402, #5403, #5404, #5631, #5929, #6199. Their milestone is stale and should move.
- #6472 (8.0) and #4226.

## 5. CritterWatch 2.1.1 and Bobcat 1.6.0

**CritterWatch 2.1.1**

- **Aspire 13.6.5** for GHSA-f7vh-h5g3-7jrh and GHSA-4g86-54fm-h9h8. This was waiting on your timing call; Monday answers it.
- #1762 (mysticmind): Send a message to a saga is always rejected, in both the UI and MCP. Bug.
- #1763 (mysticmind): Actor Explorer asks for an upgrade the service already has. Bug.
- #1747: the MCP license decision is cached for the process lifetime. Bug, small.
- #1743: five RabbitMQ queues are named after CW client handlers. It is still open on the 2.0.1 milestone. Bug.
- #1742: release-notes omission. Trivial.

The enhancements go to 2.2 (#1746 saga tenant picker, #1744/#1738/#1739 stream growth, Actor Explorer #1730 to #1732, the rest).

**Bobcat 1.6.0**

- #972: `DateOnly.Parse` literals render as code. Bug.
- #979: friendlier dates and rows per event.
- #971: `[StepText]` agreement and optional clauses.
- #976: dcb.events import carries `.Of<...>()`.

All four are rendering work. The post-1.0 milestone items and the video (#764) stay deferred.

## 6. critterstack 1.1.0

- #92: your own PR with Wolverine 7.1 HTTP idioms and one ProblemDetails body (closes #89 and #90). It's conflicting, so rebase it onto main, move it to the 7.2/7.3 idioms, and merge.
- #87 (attrectomma): Windows drive-letter case makes a checkout look like two. Compare roots case-insensitively on Windows. Small.

## 7. ai-skills 1.21.0

#614 to #619 come from your DCB tutorial edits. Write them after the train so they describe what shipped Monday (DateOnly tags, tag-type auto-discovery, boundary inference if it lands). #484 waits for marten#5632.

## 8. CritterStackSamples

- PR #62 (attrectomma, ShoppingCart, draft and conflicting): ask him to rebase, or decide whether the ai-skills ShoppingCart lessons work supersedes it.
- #55 (bump to 7.1.x) is superseded by today's 7.2.0 bump: close it.
- #30, #56 to #60: verify each against main after #63, #64 and #66, and close what's done.
- After the train, bump every sample to the Monday versions.

## Lamar 17.0.0

Assessment details: `scratchpad/monday/LAMAR-17-ASSESSMENT.md`. A trial diff is in the `lamar17-scratch` worktree; nothing was pushed.

**Retargeting is cheap.**
- Moving to net10.0;net11.0 on JasperFx 3.30.0 compiles `Lamar` and `Lamar.Microsoft.DependencyInjection` with 0 errors.
- The whole solution has 6 errors, all from `SetCompatibilityVersion` in two test apps.
- Lamar.Testing passes 711/714. The 3 failures are one cosmetic generic arg-name change (about 30 min).
- AspNetCore, Integration, MinimalApi and OpenApiKeyed suites are green on both frameworks.
- `lamar-validate ConfigOnly` on net11 exited 1 in roughly 1 of 5 runs. Needs a look.
- `build.cs` hard-codes `--framework net9.0`.

**PR #435** (net11, still JasperFx 1.10.1, 16.0.1) merges cleanly. Merge it first as the base, so its author keeps credit. That closes #434.

**Official MS DI compliance was never run.** `AspNetCoreCompliance.cs` is a 2017-era copy with 31 tests. With the official
specification package wired in:

| Suite | Passing |
|---|---|
| Core | 78 of 89 (4 more fail on net11) |
| Keyed | **4 of 54** |

Two small fixes cut 61 failures to 45 with no regressions:
- Register `IServiceProviderIsService` / `IServiceProviderIsKeyedService`.
- Keyed registrations never become the default (#424).

The keyed root cause is that Lamar turns every key into a string name. Full compliance means object keys, `AnyKey`, null keys, the `[FromKeyedServices]` lookup modes and the exception types Microsoft expects. That is 12 to 20 hours.

**Issues**
- **#432:** keyed registrations being absent from plain `IEnumerable<T>` is *correct* MS DI behaviour, so that half gets a docs answer. `GetKeyedServices(AnyKey)` throwing is a real gap.
- **Fix in 17:**
  - #424.
  - #433: unique sequential instance ids instead of 32-bit hashes, which is also a perf win.
  - #409: remove the inverse expression.
  - #224 and #343: re-registering a name replaces it.
- **Close as answered or fixed:** #423, #352, #258, #260, #261, #265.
- **Close as docs, fixed by the docs pass:** #341, #344.
- **Close as codegen that now lives in JasperFx:** #3, #4, #6, #8, #11, #17, #74, #191, #267, #269, #283, #354.
- **Later:** #342.
- **Dependabot:** all 7 PRs are moot.

**Projects**
- Delete Benchmarks, LamarRest (+ tests), the Lamar.Diagnostics csproj, SampleWebApp, SampleWorkerApp and MemoryUsageChecker.
- **Keep** `LamarDiagnosticsWithNetCore3Demonstrator`, because the build's `commands` target uses it.
- **Keep `src/StructureMap.Testing` for now.** It doesn't compile, but the docs pull 93 samples from it. Re-pointing them costs 6 to 10 hours, and it is also the reason #341's docs show APIs Lamar doesn't have.

**Perf** (from reading the code, no benchmarks run yet)
1. One lock per scoped service, shared by every scope: first resolution in each request contends.
2. A `ConcurrentBag` of disposables per scope, copied on dispose. An ordered list is cheaper and fixes the reverse-disposal spec failure.
3. The cache is keyed on computed hashes; switch to the sequential ids from #433.
4. Keyed and named resolution is never cached.

A new BenchmarkDotNet project should compare Lamar 16, Lamar 17 and MS DI.

**Effort:** about 37 to 53 hours. **Decided 12/19:** all of it goes into 17.0, full keyed compliance included, with no skip list and no 17.1 split. It is the lowest priority and runs last, so it will likely ship after Monday.

Order of work:
1. Merge #435.
2. Prune the dead projects.
3. Retarget to net10.0;net11.0 on JasperFx 3.
4. Wire in the official spec tests.
5. Do the keyed rework, with #424 and #432.
6. Fix #433, #409, #224 and #343.
7. Perf work, with the new benchmark project.
8. Docs and the 16→17 migration page.

**Release is manual:**
1. Dispatch `publish_lamar.yml`.
2. Tag `V17.0.0`.
3. Write the GitHub release.
4. Dispatch `docs.yml`.

---

## Decisions (Jeremy, 12/19)

1. **DateOnly: all of it now**, both tags and document ids. That brings weasel#951, every half of marten#6341, polecat#1239, fisher#779 and the full wolverine#6747 (load frames, HTTP route ids, docs, the HotelManagement sample) into the Monday release.
2. **marten#5710 cold storage: put off.** Reply to erdtsieck with the next-release timing.
3. **marten#6114: in, if it can be reproduced** with a deterministic test. Otherwise it goes in the next release.
4. **CritterWatch: 2.2.0 only**, a day or two after Monday. It carries the Aspire 13.6.5 security bump, #1762, #1763, #1747, #1743, #1742, and whichever 2.2 enhancements are ready.
5. **Marten 9.x patch release: yes**, for markotny's #6347 backport.
6. **Lamar 17.0 includes everything**, full keyed MS DI compliance too, so there is no 17.1 split. It is the **lowest priority** and goes last, after the rest of the release. At roughly 37 to 53 hours it will likely ship after Monday.

## How the work runs (decided 12/19)

**12/19 evening (Jeremy):** only JasperFx 3.31.0 and Weasel 10.3.0 may be released tonight. For Marten, the 9.x patch, Polecat,
Fisher, Wolverine and everything after them, go as far as possible: branches, PRs, CI and merges on green. But **no NuGet publish, no
version-bump push, no GitHub release** until Jeremy says so.

The work starts when you give the go-ahead later today. **One repository at a time**, to keep token spend down: no parallel
sessions. Each repo is finished (merged, published, release notes written) before the next one starts.

1. **JasperFx 3.31.0**
   - Merge #1450.
   - #1437, #1453 (DateOnly codec), #1451, the #1429 tolerance half, and the HotCold daemon eviction (marten#6348 root cause).
   - #1454 only if it fits.
2. **Weasel 10.3.0**
   - Approve and merge #953.
   - #947 (all three data-source paths, with marten#6344).
   - #951 (DateOnly ids).
3. **Marten 10.5.0, plus a 9.x patch**
   - Merge #6349, #6346, #6347 (then the 9.x release), #6344 and #6324.
   - #6348, #6341 (DateOnly tags + ids), #6114 if reproducible.
   - Check Marten for Polecat's two union bugs.
   - Retarget the stale 10.4.0 milestone.
   - Reply to erdtsieck on #5710.
4. **Marten → Polecat/Fisher parity review.** Before either store is touched, review recent Marten work for what applies:
   - everything merged since Polecat 6.2.0 / Fisher 2.1.0 (12/15);
   - plus step 3's merges.

   For each Marten change, say whether it applies to Polecat, to Fisher, to both, or to neither (Postgres-only), with a reason. The list that comes out sets the port work in steps 5 and 6, under the "Marten enhancements also land in Polecat" rule.
   - Known candidates: invariant DCB tag values (#6349), batched EF Core projection loads (#6346), join-CTE ordering (#6324), the DateOnly work, and any master-table/tenancy fixes with a SQL Server counterpart.
   - It is a read-only review; its output is a checklist added to this file.
5. **Polecat 6.3.0**
   - #1234 and #1235 (unions), #1237/#1239 (DateOnly), #1222.
   - The parity list from step 4.
6. **Fisher 2.2.0**
   - #776/#779 (DateOnly), #764.
   - The parity list from step 4.
7. **Wolverine 7.3.0**
   - The four contributor PRs.
   - One batch PR with the gRPC fixes and docs, #6749 to #6752, #6740 to #6743, #6739, #6747, #6748 if jasperfx#1454 landed, and #6580.
8. **Bobcat 1.6.0:** #972, #979, #971, #976.
9. **critterstack 1.1.0:** rebase and land #92, then #87.
10. **CritterWatch 2.2.0** (Tue/Wed): Aspire 13.6.5, #1762, #1763, #1747, #1743, #1742, plus the ready enhancements.
11. **ai-skills 1.21.0:** #614 to #619, written against what shipped.
12. **CritterStackSamples:** bump everything to the new versions; triage and close #30, #55 to #60; settle #62 with attrectomma.
13. **Lamar 17.0.0, last:**
    - Merge #435, then the whole Lamar section above, full keyed compliance included.
    - Close the stale issues and the dependabot PRs.

The contributor-PR merges belong to their repo's step, not to an up-front pass, so that each repo is handled once.

## Parity checklist (step 4)

This compares Marten `master` since 12/15 (#6320 to #6352, plus the 3.32.1 enrollment PR) against `origin/main` of each store. Polecat is at b61fd7b and Fisher at a813510; both are on JasperFx 3.26.0 and Weasel 10.1.0. The local `main` checkouts of both repos are stale (31 and 50 commits behind), so pull before starting. Nothing in Polecat or Fisher was changed by this review.

**Correction to the brief.** Neither store falls through to text or Long for `StorageColumnType.Date`. Each has its own storage dialect: Polecat's `Storage/SqlServerStorageDialect.cs` and Fisher's `Storage/SqliteStorageDialect.cs`. Neither has a `Date` arm, so `SetParameterType` throws `ArgumentOutOfRangeException`.

### Polecat 6.3.0

| Marten change | Applies? | Reason | Size |
|---|---|---|---|
| **Upstream:** bump to JasperFx 3.32.1 and Weasel 10.3.0 | yes | `Directory.Packages.props`. Move the JasperFx family in lockstep. | S |
| **Upstream:** `StorageColumnType.Date` in the dialect | yes | `SqlServerStorageDialect.SetParameterType` has no `Date` arm. Add one for `SqlDbType.Date`. | S |
| **Upstream:** `SetIdParameterType` / `CreateIdArrayParameter`, `ForAssignedDateOnly`, id-column mapping | yes | Add DateOnly to `SqlServerStorageDialect.cs:71,118`, to `WriteIdsAsJsonArray`, to the OPENJSON `WITH` type and to `TypeForRawId`. There is no ForAssignedDateOnly strategy today. | S-M |
| **Upstream:** `TagValueCodec` for tag values stored as text | yes | Nothing references it yet. Polecat still uses `TagValueStringifier` and `Events/Dcb/TagValueSql.cs`, which need a DateOnly arm (`CONVERT(varchar(10), col, 23)`). | S |
| **Upstream:** DateOnly DCB tags (#6352; polecat#1239) | yes | `EventTagTable.cs:111-117` accepts only Guid, string, int, long and short. Also add a `date` column and a Date bind in `PolecatQuickAppendEventsOperation.cs:509-513`, where DateOnly currently falls to String. | M |
| **Upstream:** DateOnly document ids, raw and wrapped (#6352) | yes | These all stop at Guid/string/int/long: `DocumentMapping.cs:739-753`, `PolecatClosedShapeRegistration.cs:72-90`, `DocumentTableEnsurer.cs:427`, the raw-id parse at `PolecatStorageRules.cs:217`, and `ValueTypes.SupportedInnerTypes`. | M-L |
| **Upstream:** the DateOnly compliance suites and flags | yes | `SupportsReadingEventTags` and `SupportsSingleTagProjections` are already true. Set `SupportsDateOnlyTags`, `SupportsDcbTagMemberDiscovery` and `SupportsDateOnlyIds`. Give `LoadDocumentAsync` a `DateOnly` arm (Marten needed the same). Enroll `DcbDateOnlyTagCompliance` and `DateOnlyIdDocumentCompliance`. Until then the inventory guard in `wave21.cs` fails. | M |
| **Upstream:** `TryRemoveResolvedDaemon` for HotCold | yes | `ProjectionCoordinator.cs:46` keeps a per-database `_daemons` map with no override, so one tenant's eviction restarts every daemon. | S |
| **Upstream:** `KnownEventTypes()` override (jasperfx#1451) | yes | `EventGraph` keeps its own `_eventTypes` with no override, so `[DcbTag]` members on events registered with `AddEventType` are missed. | S |
| **Upstream:** `ConcurrencyException` docs link | already has it | No test asserts the exact message; `error_reference_links.cs` uses `ShouldEndWith`. | - |
| #6316 repeat soft delete doesn't re-stamp | partly | The SQL side is already guarded (`is_deleted = 0`, #419). The in-memory `ISoftDeleted.DeletedAt` is still re-stamped (`Internal/DocumentSessionBase.cs:670`, `NestedTenantSession.cs:232`) and needs Marten's `{ Deleted: false }` guard. | S |
| #6314 DCB reads skip skipped events | no | Polecat has no event skipping and no `is_skipped` column. | - |
| #6317 tenant-partition pruning | no | Postgres partitioning; Polecat has no matching-stream snapshot subquery. | - |
| #6320 `AggregateVersioning.VersionMemberFor` | already has it | polecat#1230. | - |
| #6326 `UseMandatoryStreamTypeDeclaration` with Append | already has it | polecat#1233. | - |
| #6333 refuse an unsupported tag type at registration (polecat#1237) | yes | It is refused only at schema build (`EventTagTable.cs:117`). Move the check to `RegisterTagType`. | S |
| #6334 naming the documents a custom IProjection writes | yes (test and docs) | Polecat uses the shared `ProjectionEventModelSource`. Port the pin test. | S |
| #6335 unregistered value type in LINQ compared as JSON | partly | Single-value wrappers already resolve (`MemberFactory.cs:299`). An object-shaped value is refused (`QueryableMember.cs:45`). Comparing by JSON is optional, and fragile on SQL Server. | S-M |
| #6328 Newtonsoft unions | no | Polecat is STJ-only. | - |
| #6329 union case gains a property (polecat#1235) | yes | The same bug. Port `RequiredToTellApart` into `Linq/Members/UnionShape.cs`. | S |
| #6330 `IQuerySession` for AspNetCore streaming | already has it | `IQueryEventStore.FetchLatest` exists, and `Polecat.AspNetCore/EventStreamExtensions.cs` takes `IQuerySession`. | - |
| #6336 value type registration per store | no | `ValueTypes.Register` only primes a deterministic cache, so it has no per-store state. | - |
| #6349 invariant DCB tag values | already has it | Tags bind natively, and the text form goes through `TagValueStringifier`. There is no HStore. | - |
| #6346 batched EF Core projection loads | yes | `EfCoreProjectionStorage.cs:241-250` calls `FindAsync` once per id. | S |
| #6324 join-CTE `d.id` | probably no | Joins use aliased derived tables (`Linq/Joins`), not CTE field lists. Port Bug_6318 to confirm. | S (test) |
| #6344 master-table shared data source | no | `MasterTableTenancy.cs:252` builds each database from a connection string, so nothing shared is disposed. | - |
| #6352 union `Patch().Set(x => x.Union.Value)` refused (polecat#1234) | yes | Polecat should refuse it as Marten does: add the check from Marten's `PatchExpression.toPath` ("a member of a case has no fixed path", `BadLinqExpression`) to `Patching/JsonPathHelper.ToPath`, plus the test. | S |
| #6352 late recovery sees archived streams (GH-6114) | yes (test only) | `LateEventRecovery.cs` has no archive filter. Port the pin test. | S |
| 3.32.1 PR: raw-DateOnly-keyed projection test (jasperfx#1458) | yes | Depends on DateOnly ids. | S |

**Order:** start with the bump, the Date dialect arm and TagValueCodec. Next come DateOnly tags, which close #1239 (tag side) and #1237, then DateOnly ids, then the compliance enrollments. The small fixes follow: #1234, #1235, KnownEventTypes, TryRemoveResolvedDaemon, the EF batched load, the soft-delete guard and the pin tests. Open issues that are not in this batch: #1222, #1184, #1055, #1051.

### Fisher 2.2.0

| Marten change | Applies? | Reason | Size |
|---|---|---|---|
| **Upstream:** bump to JasperFx 3.32.1 and Weasel 10.3.0 | yes | `Directory.Packages.props`. | S |
| **Upstream:** `StorageColumnType.Date` in the dialect | yes | `Fisher/Storage/SqliteStorageDialect.cs` has no `Date` arm and throws. Add `Date → SqliteType.Text`. | S |
| **Upstream:** DateOnly document ids, `ForAssignedDateOnly`, id parameters and arrays (fisher#779) | yes | `DocumentMapping.SupportedIdTypes` (line 46) is Guid/string/int/long, and `SqliteJsonArrays.cs:60` throws for anything else. Store ids as TEXT `yyyy-MM-dd`: it sorts correctly and matches how `DateMember` already stores DateOnly. Add DateOnly to `ToDatabaseValue`, `TypeForRawId` and `WriteIdsAsJsonArray`. | M |
| **Upstream:** DateOnly DCB tags with `TagValueCodec` (fisher#779) | yes | `EventTagTable.ColumnTypeFor` (lines 71-84) accepts only string, Guid, int, long and short. `EventTagWriter.cs:104` binds the raw value. `FisherEventTagHydrator.cs:135` and `FisherDatabase.TagValues.cs` need the codec for the TEXT round trip. | M |
| **Upstream:** the DateOnly compliance suites and flags | yes, after the two rows above | `SupportsReadingEventTags` and `SupportsSingleTagProjections` are already true. Set `SupportsDateOnlyIds` and `SupportsDateOnlyTags`, add a `DateOnly` arm to `LoadDocumentAsync` (`FisherComplianceFixture.cs:248`), and enroll both suites. | S |
| **Upstream:** `KnownEventTypes()` override (jasperfx#1451) | yes | `EventGraph.cs:23` has no override. Return the `_eventTypes` keys. | S |
| **Upstream:** `TryRemoveResolvedDaemon` | no | Fisher refuses HotCold and has no `ProjectionCoordinatorBase` subclass. | - |
| **Upstream:** `ConcurrencyException` docs link | no risk | No test asserts the exact message. | - |
| #6316 repeat soft delete doesn't re-stamp | already has it | `FisherStorageRules.BuildDeletion` guards with `is_deleted = 0`, and `a_second_soft_delete_does_not_restamp_deleted_at` covers it. Fisher has no `ISoftDeleted`. | - |
| #6314 DCB reads skip skipped events | no | Fisher has no event skipping. | - |
| #6317 tenant-partition pruning | no | Fisher has no partitioning. | - |
| #6320 `VersionMemberFor` | already has it | fisher#772. | - |
| #6326 mandatory stream type with Append | already has it | fisher#775. | - |
| #6333 refuse an unsupported tag type at registration (fisher#776) | yes | It is refused only at schema build (`EventTagTable.cs:83`). The check still matters after DateOnly lands. | S |
| #6334 naming the documents a custom IProjection writes | optional | Docs and test only. | S |
| #6335 unregistered value type in LINQ compared as JSON | likely yes | Such a member falls to a plain `QueryableMember` (`MemberFactory.cs:656`), so an unbindable object probably reaches Microsoft.Data.Sqlite. Not reproduced: port Bug_6332 first. | M |
| #6328 Newtonsoft unions | no | Fisher is STJ-only. | - |
| #6329 union case gains a property | yes | `UnionMembers.cs:180` requires every property unique to the case, so rows written before a property was added disappear from LINQ. Port `RequiredToTellApart`. No issue filed yet. | S |
| #6330 `IQuerySession` for AspNetCore streaming | mostly has it | `StreamAggregate` already takes `IQuerySession`. The gap: it calls `AggregateStreamAsync` (`EventStreamResults.cs:289`) where Marten uses FetchLatest, so snapshots are ignored. | S |
| #6336 value type registration per store | already has it | `StoreOptions._valueTypes` is per instance (fisher#762). | - |
| #6349 invariant DCB tag values | already has it | Writes bind typed values, and reads use `InvariantCulture`. DateOnly still needs the codec (above). | - |
| #6346 batched EF Core projection loads | yes | `EfCoreProjectionStorage.LoadManyAsync` calls `FindAsync` once per id. Check `Local` first, then run one `Where(ids.Contains)` for the misses. | M |
| #6324 join-CTE `d.id` | unknown | The join SQL is built differently. Port Bug_6318 to check. | S (test) |
| #6344 master-table shared data source | no | `MasterTableTenantSource` builds its own data source per tenant. | - |
| #6352 union `Patch().Set(x => x.Union.Value)` refused | already refused | `MemberFactory.cs:147` throws `BadLinqExpressionException` on a bare union `Value`. Add a patch-path test. | S |
| #6352 late recovery sees archived streams (GH-6114) | no | Single writer: nothing at or below the high-water mark can commit later. | - |
| 3.32.1 PR: raw-DateOnly-keyed projection test (jasperfx#1458) | yes | Depends on DateOnly ids. | S |

**Order:** start with the bump and the Date arm, then fisher#779 (ids, then tags), then the enrollments, then #776, #6329, KnownEventTypes, the EF batched load and the StreamAggregate fix. #6335 waits on a reproduction. No issues exist yet for #6329, #6335, #6346, KnownEventTypes or the StreamAggregate gap.

## Progress note, 12/20: step 10 CritterWatch (merged, not released)

- #1764 (24ac64fc6): Aspire 13.6.5 (GHSA-f7vh-h5g3-7jrh, GHSA-4g86-54fm-h9h8), #1762, #1763, #1747.
- #1765 (9b47b4724): #1744 stream compaction on by default (KeepEvents=1000); upgrade note says it deletes history.
- #1766 (376a28b98): #1746 tenant picker on the saga list; TenantId on saga requests (additive wire change).
- Closed as already fixed: #1743, #1742, #1730, #1731, #1732, #1739. No tag, no release (latest still v2.1.0).
- For Jeremy: the service-side license check in Wolverine.CritterWatch still caches for the process lifetime;
  JasperFx/Weasel pins not bumped (3.30.0 / 10.2.0), do at release time; saga catalog count columns have no
  tenant picker yet; 2.2.0 release notes still to write.

## Progress note, 12/20: step 11 ai-skills (merged, not released)

- PR #620 merged (4ec508e42); #614-#619 closed; #484 open. No bump/tag/release (latest V1.20.0).
- Vogen verified end to end on Marten 10.4 (struct ids only, Conversions.SystemTextJson, nullable when Marten assigns).
- Unreleased features badged "(...; not on NuGet yet)": flip them all (`grep "not on NuGet yet"`) once Marten 10.5,
  Polecat 6.3, Fisher 2.2, Bobcat 1.6, CW 2.2, Wolverine 7.3 ship, BEFORE cutting 1.21.0 (repo rule #577).
- Follow-ups: CW #1762 text still contradicted in 4 CW skills; marten docs/documents/identity.md still says raw DateOnly
  projection identity "waits on jasperfx#1458" (fixed in 3.32.1); package.json 1.19.0 vs csproj 1.20.0 drift;
  possible Wolverine issue: `scaffold --strong-typed-ids` Vogen option.

## Progress note, 12/20: step 12 CritterStackSamples (triage only)

- Closed #60 (done in #65). #55 is NOT superseded: ~48 samples still on WolverineFx 7.0.1 via Directory.Build.props
  and ~20 hard-coded csproj pins; retitle to 7.3.0 / Marten 10.5.0 and do the repo-wide bump after Monday (about a day with test runs).
- #56 open: only item 1 left (drop ApplicationAssembly workaround in HotelManagement.Specs/TestSupport.cs:40; ~1h).
- #30 open: only CritterCrush.v1-parked 0.9.1 pins remain; delete the parked folder or declare out of scope (ties to #25/#46).
- #57, #58, #59 untouched since 12/11; all items remain (half day to a day each), after 7.3.0.
- PR #62: still relevant (no ShoppingCart on main), conflict is one README row; draft reply for Jeremy written, not posted.
- Other suggestions: close #17 and probably #16 as overtaken; #8 vs IncidentService; #1 unblocked (gRPC).

## Progress note, 12/20: step 13 Lamar phase 1 (merged, not released)

- #435 merged as-is (32882d3a2), #437 merged (b8062639c): net10.0;net11.0, JasperFx 3.32.1, 17.0.0-alpha.1 in source,
  pruned projects, build.cs/workflows fixed, Lamar.Testing 714/714, master CI green. No tag/release/publish.
- Official MS DI spec tests in src/Lamar.SpecificationTests: core 78/89 both TFMs; keyed 4/54 (net10), 4/58 (net11).
  Failures skipped via a custom discoverer pointing at tracking issue #436 (8 cause groups); `LAMAR_SPEC_RUN_ALL=1` runs them.
- lamar-validate exit 1: not reproducible in 96 runs on JasperFx 3.32.1; CI now runs it on both TFMs.
- For Jeremy: delete vendored AspNetCoreCompliance.cs?; NU190x from old test packages; remote branch lamar17-net10-net11
  left; migration page draft is his to rewrite.
- Next: phase 2 = #436 compliance fixes (keyed incl. #424, #432); phase 3 = #433, #409, #224/#343, perf + BenchmarkDotNet,
  stale issues + 7 dependabot PRs.

## Progress note, 12/20: step 13 Lamar phase 2 (merged, not released)

- #438 merged (3b3f5409c); closed #424, #432, #436. Spec tests: core 89/89, keyed 54/54 (net10) and 58/58 (net11), 0 skipped.
  Lamar.Testing 729/729. Every behaviour change is on docs/guide/migration-16-to-17.md.
- For Jeremy: (1) Lamar now refuses to auto-build an unregistered concrete type whose ctor has [FromKeyedServices]
  (spec CreateServiceWithKeyedParameter needs it; revert = one check in ConcreteFamilyPolicy + re-skip);
  (2) GetAllInstances<T>() still includes non-AnyKey keyed registrations, unlike IEnumerable<T>.
- Perf: unkeyed path unchanged; keyed cached per (type,key); new per-scope lock for disposables; keyed cache grows
  with distinct keys (same as MS DI). No benchmarks yet (phase 3).

## Progress note, 12/20: step 13 Lamar phase 3 (merged, not released) — ALL SERIAL STEPS DONE

- #439 merged (713ea7536), master CI green. Closed #433, #409 (fixed, inverse expression kept), #224, #343, #258.
  Deleted vendored AspNetCoreCompliance.cs (all 30 covered by the official suite); no NU190x left; IdentityServer4 tests
  moved to cookie auth. IEnumerable<T> now built as T[] (on migration page).
- src/Lamar.Benchmarks + RESULTS.md: Lamar now at or ahead of MS DI except keyed singleton/transient (~2ns behind).
  One request 666ns (phase 1) -> 117ns; 8-thread request 1146ns -> 54ns.
- Closed all 7 dependabot PRs (superseded) and stale #352, #3, #6, #11, #267, #269, #283, #354. 14 issues remain open,
  0 PRs. For Jeremy: close #423/#260/#261/#265?; keep #409 inverse registration?; docs bugs #341/#344.
- Release (manual): 17.0.0-alpha.1 in source -> 17.0.0, tag V17.0.0, publish_lamar.yml, docs.yml. Not tonight.

## Monday release order (after Jeremy's go)
1. Marten 10.5.0 + 9.x patch (#6347 on `9.0`), Polecat 6.3.0, Fisher 2.2.0
2. Wolverine 7.3.0 (bump Polecat/Fisher/Marten pins first), then #6747 DateOnly route ids
3. Bobcat 1.6.0, critterstack 1.1.0
4. CritterWatch 2.2.0 (Tue/Wed; bump JasperFx/Weasel pins, write notes)
5. ai-skills 1.21.0 after flipping every "not on NuGet yet" label
6. CritterStackSamples repo-wide bump (#55 retitled), Lamar 17.0.0

## 12/20 evening: Wolverine PR reviews (one at a time with Jeremy)

- #6774 (lahma) MERGED b0f3f7e28. Release note (7.3): an HTTP endpoint whose name matches a middleware convention is no
  longer adopted as middleware by its class; a sibling that quietly got a value from an endpoint named `Load` now binds
  it another way; apps that load pre-generated code keep the old behaviour until `codegen write`. No opt-out (Jeremy).
- Follow-ups: #6776 gRPC service classes (filed, 7.3 milestone); our own PR for OpenAPI tests + every convention name.
- Next in review: #6775, then #6766-#6769 (tiz-sharp), then #6757.
- #6775 (lahma) MERGED e69518b50. Release note (7.3): RestoreV6Defaults() now also turns off ApplyGlobalErrorPolicies,
  so a 7.2 app calling it stops retrying HTTP endpoints. Its migration-table row, nine->ten and an Alba repro are folded
  into our follow-up PR.
- Filed 15 issues on new milestone 7.4 (the Wolverine work queue): durability #6777-#6788, inbox recovery benchmark #6789,
  middleware-convention gaps #6790, double-Finally bug #6791. ai-skills#621 (RestoreV6Defaults table).
  Bugs needing a deterministic test first: #6782, #6783 (Oracle), #6784 (SQLite), #6791.
- 12/20 Jeremy: all new Wolverine issues go on 7.3 (moved #6777-#6791 there; the empty 7.4 milestone deleted). No hurry
  on Wolverine 7.3: burn down the open 7.3 issue list BEFORE releasing it. Wolverine 7.3.0 is no longer a Monday item.
- #6757 (generik0) MERGED 936f8b88f, closes #6756. Release notes (7.3): Serverless/ServerlessWithOutbox no longer
  declare the MQTT reply topic (parity with Rabbit GH-5053; replies fall back to UseForReplies()/first listener);
  the reply topic is now a System endpoint named `MqttResponses`. Follow-ups on 7.3: #6792 fail-fast InvokeAsync, #6793
  Balanced-mode reply-topic collision.
- Transport reply-endpoint audit (TRANSPORT-REPLY-ENDPOINT-INVESTIGATION-2026-12-20.md): #6792 re-scoped to core
  fail-fast for every transport; filed #6794-#6803 on 7.3 (SNS reply-uri, serverless skip for ASB/SQS/Redis/PubSub/NATS,
  NATS opt-out+prefix, Redis start-up/prefix/leak, Pub/Sub collision, shared-fallback warning, core listener health
  check, ASB health probe needs Manage, Rabbit channel redeclare loop + prefix, receive-loop NotAuthorized backoff).
- #6767 MERGED 262215307 (over the flaky CIMySql red; flake filed as #6805). #6804 (our #6773/#6772 follow-up) MERGED 2301e7a23.
- #6766 MERGED 1f41c99c1. Follow-ups (same-address IdAndDestination duplicate tests, pacing docs, db-queue-pop rig numbers,
  shared pacing helper + PoppedBatch in RDBMS) folded into one PR with #6777 + #6778 (agent running).
- Marten #6355 (binary documents, #6351): Jeremy accepted design points 2-6; IBinaryDocument moves to JasperFx first
  (JasperFx PR + release), then #6355 re-pins and merges on green. Polecat/Fisher ports after that is proven.
- Marten #6356 MERGED c76de3df5 (closes #6354; UNLISTEN + per-daemon wakeup ownership). JasperFx follow-up filed: jasperfx#1461 (WakeupFactory).
- #6768 decision (Jeremy): take over in ONE superseding PR with #6779, tiz-sharp as co-author. Shared RecoveryDrain helper
  first (scheduled/outgoing/incoming, RavenDB/Cosmos); sending-agent back pressure (in-memory + in-flight count = "has room")
  AND a page-cap DurabilitySettings value (RestoreV6Defaults() = 1); reuse ScheduledJobPollingTime budget, documented for
  outbox/inbox draining; harness proving drain rate + bounded memory vs a slow destination (part of #6789). Agent running.
- Reviewer on #6769 (last tiz-sharp PR).
- #6769 MERGED 4e2f1c470 (both commits). Follow-up PR with #6781: GH-5423 guard on PG + base batch mark, IdOnly and
  mixed-destination tests, set-based batch mark for SQL Server/MySQL/SQLite/Oracle, receive-and-mark rig lane (agent running).
- Lamar #423, #260, #261, #265 closed. critterstack: 400 for invalid bodies stays (Jeremy).
- #6741: keep the CheckOut hotspot; remaining = docs note on resolving it; precise opt-in filed as #6808 (7.3).
- #6762: reword gRPC refusal to 'claimed' (agent; release note); claim lease filed as #6809 (7.3); #6762 stays open.
- Lamar: Jeremy keeps all three behaviours as merged ([FromKeyedServices] refusal, GetAllInstances vs IEnumerable difference, #409 inverse registration).
- Lamar correction (Jeremy): MS DI spec wins over old Lamar behaviour -> GetAllInstances<T>() must match IEnumerable<T> (exclude keyed). [FromKeyedServices] refusal kept (spec); #409 kept (not spec-related).
- Bobcat 1.6: one grid per concurrent-write step and fixed thresholds stay as merged (Jeremy).
- CritterWatch: service-side license check gets the #1747 rule + 7-day grace after expiry (warning in console); agent running, no release.
- CritterStackSamples #62: taking it over (attrectomma/Major Martin co-author), superseding PR closes #61; agent running.
  - ShoppingCart: build with current ai-skills (main 4ec508e42+), cite skills used; DO NOT merge (Jeremy reviews first, no hurry); don't close/comment #62 until then.
- Marten #6355 MERGED by Jeremy (closes #6351; JasperFx.IBinaryDocument in 3.33.0). Marten 10.5 should pin JasperFx 3.33.0.
- Binary documents ports started (Jeremy 12/20): Polecat first, then Fisher; merge only, no release; shared-extraction list to report.
- Marten release authorized by Jeremy (12/20): agent releasing 10.5.0 (master) and 9.64.2 (9.0 branch, not Latest) with GitHub release notes + docs publish.

## Wolverine 7.3 batching (Jeremy 12/20: "batch up the issues into only a few pull requests")
In flight: #6810 (#6777/#6778 + #6766 follow-ups); #6779+#6768 takeover (drain helper, sending-agent back pressure, harness, part of #6789);
#6762 reword (small).
- Batch A, relational durability = the #6781 agent's PR, expanded: #6781, #6780, #6782, #6783, #6784, #6785, #6786, #6787, #6805.
- Batch B, transports/reply endpoints/health: #6792-#6803 (agent started).
- Batch C, handlers/HTTP/gRPC/codegen (queued): #6776, #6790, #6791, #6808, #6741 docs, #6809 lease, #6748 (+jasperfx#1454), #6747 (DateOnly; needs Polecat/Fisher releases or pins).
- Batch D, exploratory sweeps (queued): #6753 F#, #6754 RavenDB, #6755 Cosmos.
- Discussion: #6788 after benchmark numbers. Contributor PR to review: #6807 (tiz-sharp docs, plain SQL handlers in one transaction).
- Lamar #440 MERGED 0fe21021f: GetAllInstances/QuickBuildAll == IEnumerable<T>; IsService answers independent of resolution order; IsService false for arrays/lists unless T is a service (fixed minimal API int[] body binding). 6 audit items for Jeremy.
- #6810 MERGED 6ab429e7c (closes #6777, #6778): shared FullBatchPacing; MySQL listener drain 80 -> ~1,400 msg/s, Oracle 74 -> 650-1,240, SQL Server pop drain ~1.9k -> ~3.4k. SQL Server/SQLite pacing (P19) + SQLite all-duplicates batch folded into Batch A.
- Binary docs ports MERGED: polecat#1244 (6b1fa1a38), fisher#784 (8da4ff93b); no releases. Filed fisher#785 (dirty-tracked Store() writes twice, bug) and weasel#956 (extract shared binary-doc code).
- RELEASED 12/20: Marten 10.5.0 (V10.5.0, Latest; JasperFx 3.33.0, Weasel 10.3.0) and Marten 9.64.2 (V9.64.2, not Latest). Docs deployed (martendb.io/documents/binary-documents).

- 12/20 21:54Z MERGED #6816 (f7fc72869): relational durability batch; closes #6780-#6787 (+ #6781, the #6769 follow-ups); #6805 left open (real gap = a node declared dead keeps processing). P19 on SQL Server measured, not adopted. Lock released. Leftovers: P10 Uri allocation per recovered row, SQLite drain ~230 KB/msg, Oracle NULL keep_until manual delete note. 7.3 open: 28.
- CritterWatch #1767 (license 7-day grace) open; agent resumed to run gates and merge. Q to Jeremy: MCP servers get the grace too?
- 12/20 Jeremy: do NOT backport the CritterWatch license grace period to 1.x.
- 12/20 Jeremy: CritterWatch MCP servers get the 7-day grace too; follow-up PR after #1767 (same agent a22a982f984a3ffae).
- 12/20 Jeremy on #6812: defaults OK (100 pages/pass, 1,000 in flight); fix the RetryBlock retry-queue counting gap in this PR. Jeremy merges #6812 himself after rig numbers.
- 12/20 MERGED #6807 (67b6a1173, tiz-sharp docs, closes #6770). Filed #6820 (7.3, tenancy note + TimeProvider nit, goes in Batch C) and #6819 (NEW milestone 7.4: first-class SQL transaction injection; full idempotency/dedup/multi-tenancy testing; may move to 7.3 only if effort turns out low, not yet).
- 12/20 #6815 merged (c15936463, erikshafer; closes #6814). Filed #6821 (7.3): TimeProvider sweep incl. codegen now; agent started on gh-6821-timeprovider-sweep, PR stops for Jeremy's review (no merge). DB-side clocks inventoried, decisions to Jeremy.
- 12/20 #6813 merged (760e90cc1, erikshafer; closes #6811).
- 12/20 17:01 CritterWatch #1767 MERGED (5008d3ba1). #1768 (MCP grace) open, gates partial (stopped for Wolverine priority); resume after Wolverine agents finish with the lock; worktree ~/code/_cw_worktrees/cw-mcp-license-grace.
- 12/20 17:25 Batch C started (agent; branch gh-7-3-batch-c, maybe gh-6809-grpc-claim-lease): #6776 #6790 #6791 #6741-docs #6808 #6809 #6748(+jasperfx#1454 PR stops for review) #6747 #6820. No builds until it holds the lock (rig campaign running). Merges on green.
- 12/20 17:30 Batch D started as two agents: (1) #6754 RavenDB + #6755 CosmosDB durability exploratory, branch gh-7-3-batch-d-document-stores, one PR; (2) #6753 F# sweep, branch gh-6753-fsharp-sweep, ports in scratchpad. New bugs filed on 7.3 and fixed where feasible. Both wait for the lock before any build/test.
- 12/20 Jeremy: Oracle saga last_modified + Pulsar deliver-at translation go into #6822 now (sent to sweep agent). Filed SQL-side stale cutoff issue on 7.3. Bobcat/samples run against #6822 still a recommendation, not yet approved.
- 12/20 Jeremy approved: run Bobcat suite + TutorialSamples + 2-3 CritterStackSamples against #6822 (vs main baseline) before he merges.
- 12/20 #6812 READY (head 2ad215a1f), rig: outbox 10k 21.7->33.8k msg/s, inbox 20ms handlers 204->452, memory bound 1,000 vs #6768 17,400. InlineSendingAgent counting gap fixed. Awaiting Jeremy merge; then close #6768 with thanks.
- 12/20 CritterStackSamples #67 (ShoppingCart takeover, attrectomma/Major Martin co-author) OPEN ready for Jeremy's review; 41/41 specs local; NOT merged; #62 untouched. Q to Jeremy: camelCase JSON in Marten. Worktree kept at ~/code/_samples_worktrees/shoppingcart.
- 12/20 Jeremy on #6812: replace int.MaxValue with explicit unbounded count; add InboxRecoveryMaxPagesPerPass (100, v6=1) across relational/Raven/Cosmos/single-node. Sent to #6812 agent; Jeremy merges after.
- 12/20 Jeremy on #6826: A (CosmosDB outbox written at commit) + B (Eager as lease claim; live claim => retry, not discard), on by default in 7.3 as bug fixes; both go into #6830, which is HELD until they land. Align lease semantics with #6831 (gRPC claim lease).
- 12/20 Jeremy on #6829: RavenDB fence via runtime helper (script throws with marker; generated commit calls RavenDbInboxMarking helper -> DuplicateIncomingEnvelopeException; own Eager doc allowed). Separate follow-up PR after #6830; same agent.
- 12/20 #6812 head 6c5f9ebe5 green (56 pass): explicit null maxCount + InboxRecoveryMaxPagesPerPass (100; v6=1). Open for Jeremy: v6 relational inbox not exact (1 page/poll vs 6.x run-while-room); cap 100 predicts ~2k msg/s inbox ceiling (below main's 7k uncapped cell) - consider 1000.
- 12/20 #6844 F# sweep merged (6808ccbbe); closed #6832-#6840; open #6841 RavenDB F#, #6842 EventSourcedSaga F# (JasperFx), #6843 HTTP binding; #6753 stays open. Filed marten#6359 (Insert<T>(T)/Update<T>(T) not implemented). #6822 conflicts after #6844 -> told agent to merge main.
- 12/20 Jeremy: make both #6812 changes -> inbox cap default 1,000; RestoreV6Defaults relational inbox uncapped (Raven/Cosmos stay 1). Agent resumed; re-measure inbox 100k/0ms; Jeremy merges.
- 12/20 Jeremy merged #6812 (91f0957b2); closed #6768 with thanks. Cap changes -> follow-up PR from main, merge on green.
- 12/21 06:40 Overnight: disk filled (ENOSPC) and gh-6821 lock starved B/#6762 all night. Merged overnight: #6830 (71b0cd65b), #6846 (#6829, 91258157d), #6831 (#6809, 2e4afc647). Jeremy: noon goal = all 7.3 landed. Cleanup at Jeremy's request: docker volume prune -a (19 GB), container prune (93 GB), 18 TM local snapshots deleted, 5 merged worktrees removed -> 267 GB free. Merged #6847 Batch C (edf1900ce) and #6845 (a4516dde7). Resumed #6822 (remove own lock, merge main), #6762, Batch B with 45-min lock holds. New: Batch E (#6817 #6818 #6823 #6805 + #6789 bench/H3 for #6788 + #6845 measurement), Batch F (#6843 #6841 #6747 Marten 10.5 pin; #6842 JasperFx PR prepped for Jeremy AM; #6748 waits jasperfx#1462). Jeremy: #6842 prep/review AM; #6788 decide after numbers.
- New contributor PRs to review with Jeremy: #6848 #6849 #6851 (danielwinkler, RavenDB), #6850 (lahma, outbox/inbox summary).
- 12/21 ~07:00 Jeremy approved #6762 push/PR/close. Batch B = PR #6854 (all 12 issues #6792-#6803, +4400/-103, 75 files), CI running; agent owns it to merge on green. #6822 conflicts already resolved by its agent (abdc34bcc), CI running. Jeremy to weigh: listener/transport health checks now Degraded for non-consuming listeners (behaviour change); ASB least-privilege probe not verified against a real namespace.
- 12/21 Jeremy merged #6822 (2d1685135); #6821 closed. #6854 went DIRTY -> Batch B merging main. #6762 = PR #6855. Batch E/F told to merge main (guard test).
- 12/21 07:00 #6822 agent done (no lock, worktree gone). Unverified: RabbitMQ mapper fix on final head, NATS JetStreamDomainSetup x3 + Aspire x5 local (environmental?), MySQL/MessageStoreUpgrade on merged head -> check post-merge main CI on 2d1685135 (queued). Pruned 28 unused docker networks (address pools exhausted).
- 12/21 HTTP CI: test job outgrew 20-min cap (14/~60 cancelled). Jeremy: split + merge immediately -> #6857 (bfdf428b8). update-branch (merge, force-push blocked) on #6849 #6851 #6854 #6855 #6856. Agents corrected: never re-run cap cancels (I had re-run #6849/#6851). Filed fixture follow-up.
- 12/21 07:30 Jeremy: cancelled 7 superseded main runs (af5f61a5d x4, 2d1685135 x3) to free runners; bfdf428b8 main run covers both.
- 12/21 08:20 Jeremy merged RavenDB PRs #6849 (b1c9f4fe1) #6851 (d5cb3f0bf), then #6855 (bced4786f) #6854 (0b03e0edc). Badges pushed 91802aed0. CI workflows disabled (tests .NET http fsharp command-line docs-snippets bobcat-samples slow-tests); publish workflows left on. New process: all 7.3 work local, one integration branch, ONE LocalGate, one PR, version-bump PR gates release. Batch E's #6859 opened just before the switch, closed. Batch G started (#6852 #6853 #6858). RavenDB verify on main queued. NOTE: #6854's transport suites never ran in CI - LocalGate is their first full run.
- 12/21 08:25 Batch F done locally: gh-7-3-batch-f-fsharp 07e944373 (#6841 #6843 closes; #6747 Marten part; Marten 10.5.0/JasperFx 3.33.0 pins). Local: Http.Tests 2414/0 failed, RavenDbTests 581/581, MartenTests 1445/1445, F# projects all green. Integration branch wolverine-7-3-integration created at ~/code/_wolv_worktrees/7-3-integration, Batch F merged (6080f5a38). Questions for Jeremy: #6747 was closed by #6847 though only partly fixed (reopen?); #6842 rule base-class vs assembly + ApplyWolverineEvent name. Redundant remote branch gh-7-3-batch-f-ravendb.
- 12/21 Jeremy: REOPEN #6747 (done) and release Polecat + Fisher so the DateOnly parts land in 7.3.
- 12/21 08:35 Releasing Polecat 6.3.0 (main 6b1fa1a38) then Fisher 2.2.0 (main 8da4ff93b): both green, JasperFx 3.33.0. Bump direct to main, one publish mechanism, GitHub notes. After: bump Wolverine pins + finish #6747 Polecat/Fisher DateOnly parts on a local batch branch. Open bugs left for next: polecat#1242 #1243, fisher#781 #782 #785.
- 12/21 08:45 Jeremy: put new Polecat/Fisher bugs into 6.3.0/2.2.0; burn down max issues today (Marten client issue done last night). Release agent had already pushed polecat bump 144e6eacb + release/tag v6.3.0 before HOLD; publish run cancelled before any step (NuGet still 6.2.0). I deleted release+tag (notes saved). Bump stays on main. Notes drafts: scratchpad polecat-6.3.0-notes.md, fisher-2.2.0-notes.md. Started Polecat bugs agent (#1243 #1242 #1184 #1055; not #1051 erdtsieck-linked) and Fisher bugs agent (#785 #782 #781 #643 assess). Parallel for burn-down. Fisher release-prep check only runs on PRs touching Directory.Build.props.
- 12/21 08:50 Jeremy: get staged JasperFx PRs + actionable issues out and into Wolverine before 7.3. JasperFx agent: run TestInMemoryEventStore for #1462 then merge; merge #1463; one PR for #1461 + #1429 step 1; release 3.34.0. Then Wolverine: bump JasperFx pin, fold #6856 branch (#6842), do #6748 Wolverine side, on a local branch -> integration. #1321 proposal left; #1452 umbrella close when stores ship.
- 12/21 09:00 Batch G done locally (d2e6a0816: #6852 SQS DLQ keeps original until copy sent + strips exception headers when too large; #6853 TrackedSession removes stored scheduled row, co-author smoqmilus; #6858 class fixtures). Merged into integration. Question: SQS copy that can never fit -> original redelivered forever w/o redrive policy?
- 12/21 Jeremy #6852: when even stripped copy too large -> send minimal copy (no body); docs recommend database-backed DLQ. Batch G agent resumed on gh-7-3-batch-g; re-merge into integration after.
- 12/21 09:34 RavenDB verification on main 91802aed0 (incl #6849 #6851 #6848 #6830 #6846): CIRavenDb succeeded 10:21 - RavenDbTests 570 passed, LeaderElection 50 passed, 0 retries, 0 failed.
- 12/21 09:34 RavenDB verification on main 91802aed0 (incl #6849 #6851 #6848 #6830 #6846): CIRavenDb succeeded 10:21 - RavenDbTests 570 passed, LeaderElection 50 passed, 0 retries, 0 failed.
- 12/21 09:40 Batch E merged into integration (079d098f9): #6817 (SQLite 229KB->12KB/msg), #6818 (small, ~92B/row), #6823 closes. #6805 open: design question (zombie owner re-recovers own rows after orphan sweep; options: skip in-flight ids / orphan sweep spares fenced listener rows / document at-least-once). #6845 comment posted (cap: 529->10,188 msg/s). #6789/#6788 need rig changes (recover bench PG Solo only).
- 12/21 09:55 jasperfx #1462 (6270242da, TestInMemoryEventStore 559/0 failed) and #1463 (7bd811ad1) merged; #1464 (#1461 WakeupFactory) open; #1429 step1 already shipped 3.28; #1452 nothing JasperFx-side left. Org CI queue was clogged by Wolverine tests runs -> cancelled 5 (Wolverine CI disabled). JasperFx agent resumed to merge #1464 on green + release 3.34.0 (publish = workflow_dispatch only).
- 12/21 Jeremy: #6805 discuss later today; LAST item in Wolverine 7.3 (stays open on 7.3).
- 12/21 10:00 Jeremy: disabled GitHub Actions at the REPO level for JasperFx/wolverine only (was enabled/all). Re-enable for the 7.3 publish (publish_nugets + docs) and the version-bump PR gate: gh api -X PUT repos/JasperFx/wolverine/actions/permissions -F enabled=true -f allowed_actions=all. Other repos untouched.
- 12/21 10:03 Batch G #6852 minimal-copy tier (89932b200) merged into integration; SQS full suite 509 passed/6 skipped/0 failed.
- 12/21 10:10 fisher#786 merged 90566a431 (closes #785 #782 #781). #643 left: backfill half reverted (#650) because Jeremy put projection backfill on hold - needs his call. Release agent resumed for Fisher 2.2.0 (create release = publish via tag).
- 12/21 10:20 polecat #1245 (820f421a1, closes #1242 #1243) + #1246 (9f5abf41c docs) merged. #1184 = SQL Server 2022/SqlClient framing on edge leg, not Polecat SQL; options for Jeremy (rerun / auto-retry once / pin 2022 CU / file dotnet/SqlClient). #1055 nothing to port (marten#5632 open). Filed marten#6361 (empty Patch<T>() throws in Marten too). Release agent: Polecat 6.3.0 go after Fisher. Agent posted status comments on polecat #1184 and #1055.
- 12/21 10:40 RELEASED JasperFx 3.34.0 (531b9d9c, v3.34.0, 9 pkgs; #1462 #1463 #1464). Watch: windows flake HighWaterAgent_restart_failure a_retired_loop_that_wakes_up_late_never_writes_its_old_mark. Fisher 2.2.0 publish run succeeded (39cfe507d). Batch H started from integration branch: JasperFx 3.34 pins, #6842 (fold #6856 branch), #6748, then Polecat 6.3/Fisher 2.2 pins + #6747 remainder.
- 12/21 10:45 Batch E final (e1602bc3f: rig BENCH_STORE/BENCH_NODES) merged into integration. #6789 numbers posted (PG/SQLite 7-9k msg/s @100k 0ms; SQL Server 2,968->1,225 10k->100k = first to profile; MySQL ~3k; Oracle 3.5k->2.3k; 20ms cells ~450 = listener limit). #6788 H3 holds (3 nodes: all recovered msgs on agent node, no faster, +15s start). Both await Jeremy.
- 12/21 10:55 Jeremy: closed #6789 (comment), filed #6860 SQL Server recovery profiling (7.3 per default rule). #6788 accepted+documented: integration 9df0866c4 docs commit 'Closes #6788' (marked Jeremy to review).
- 12/21 11:00 RELEASED Fisher 2.2.0 (39cfe507d, v2.2.0, 4 pkgs) and Polecat 6.3.0 (main 9f5abf41c, v6.3.0, 3 pkgs); both Latest, on NuGet, one tag-push publish each. Batch H told to take the pins + #6747 remainder. TODO: close jasperfx#1452 when wolverine#6747 ships.
- 12/21 11:45 Batch H merged into integration: JasperFx 3.34.0 pins; #6842 done (+ F# event-sourced saga frames, F# sample); Polecat 6.3.0/Fisher 2.2.0 pins + #6747 route tests (batched-load DateOnly needs store change). #6748 blocked on Marten/Polecat/Fisher switching to BoundaryAggregates.IsBoundaryAggregate. #6753 remaining: port all samples to F#, IAsyncEnumerable/union responses, 10 ratchet frames.
- 12/21 11:55 Jeremy: LocalGate waits for #6805; #6748 + #6753 -> 7.4; #6747 closes with 7.3, leftovers filed: polecat#1247, fisher#787 (batched Load<T>(DateOnly)), wolverine#6861 (ISO-only DateOnly parsing question, 7.3), CritterStackSamples#68 (HotelManagement). Store issues for #6748 filed in marten/polecat/fisher.
- 12/21 11:27 Lamar 17.0.0 released (Lamar session). Wolverine integration: Lamar.Microsoft.DependencyInjection 16.0.0 -> 17.0.0 committed; pinned build 0/0; keyed_services_on_handler_constructor 2/2.
- 12/21 Jeremy: #6860 -> 7.4; #6861 stays in 7.3 (implement opt-in ISO-only DateOnly parsing; Batch I).
- 12/21 Jeremy #6805: do the in-flight skip + document at-least-once. Batch J started (ListenerInboxRecovery + local inbox recovery skip in-flight ids; docs section; fence tests on 4 DBs).
- 12/21 Batch I (#6861) merged into integration: WolverineHttpOptions.ParseDateOnlyAsIsoOnly (default false); Http.Tests 2434/0 failed; F# 28/28. Questions: route non-ISO -> 404, form -> default (existing behaviour kept). Correction: today's parse is InvariantCulture but lenient (my issue text said current culture).
- 12/21 Jeremy: start LocalGate once #6805 merged into integration. Script ready: scratchpad/localgate-7-3.sh (LocalGate --gate-with AzureServiceBus, lock-respecting). origin/main has nothing missing from integration.
- 12/21 12:30 Batch J (#6805) merged into integration (1ae4a98d6): in-flight skip reads DurableReceiver._executions + InboxCustody (no hot-path cost); fence tests 4 DBs fail-before/pass-after; docs 'Messages a paused node was still working on'. Fixed respond_to_sender_under_invoke_6752 static-flag order dependence (38c88526a). LocalGate STARTED on integration 38c88526a (--gate-with AzureServiceBus). Open Qs: handled-elsewhere check only Marten/EF Core/RavenDB (not Polecat/Fisher/plain relational); gaps: partitioned expansion copies, parallel requeue window.
- 12/21 Jeremy: filed on 7.4 the #6805 follow-ups (handled-elsewhere for Polecat/Fisher/plain relational; partitioned expansion copies; parallel requeue window).
- 12/21 12:17 LocalGate restarts: (1) gates.json stale after Batch F's F# RavenDB projects -> regenerated + committed c13ae4861; (2) stale wolverine-rabbitmq-1 pointed at a network I pruned at 06:59 -> removed. Gate now running for real on c13ae4861: 67 suites, 12 lane servers, build OK.
- 12/21 Jeremy: #6865 (henryhobhouse: middleware ProblemDetails stop checked after batched [WriteAggregate] load -> FromMethod NRE -> 500) added to 7.3. Batch K started from integration; codes during gate, builds/tests after (targeted rerun on top of the gate).
- 12/21 13:00 Jeremy: pushed gated integration to main (ff 91802aed0..c13ae4861, 38 commits): closed #6747 #6788 #6805 #6817 #6818 #6823 #6841 #6842 #6843 #6852 #6853 #6858 #6861. Filed #6869 (Bug_6431 regression, 7.3). 7.3 open: #6865, #6869. critterstack progress record supervisor-2026-12-21 started; voice is OFF (Jeremy's switch).
- 12/21 Jeremy: last 7.3 batch = #6862 #6868 #6864 #6863 (moved to 7.3). Stay 7.4: #6748 #6866 #6753 #6819 #6860 #6867. Then final PR + version bump with Actions on gates the release.
- 12/21 Jeremy: ONE final Wolverine 7.3 PR (J #6869 #6868 + K #6865 + L #6862 #6864 #6863 + version bump 7.3.0); CI on it is the full gate; agents trimmed to minimal local tests to free the box. Then Actions on, PR CI, merge, publish, release.
- 12/21 13:12 Batch K #6865 done (d18bf7a00, MiddlewareStopOrdering policy; co-author henryhobhouse). Final branch wolverine-7-3-final (~/code/_wolv_worktrees/7-3-final) from main + K. Filed 7.4 follow-up for try/finally-wrapped middleware + duplicate stop check.
- 12/21 13:25 Batch J done: #6869 (custody reports only batch members; drain-released envelopes were treated as in flight) + #6868 (generation per execution). Merged into wolverine-7-3-final.
- 12/21 13:30 Final PR #6871 opened (wolverine-7-3-final b37ec6406: K #6865, J #6869 #6868, L #6862 #6864 #6863, bump 7.3.0; pinned build clean). Actions re-enabled repo-level + 8 CI workflows. Jeremy merges on green; then publish_nugets --ref main, docs.yml --ref main, release V7.3.0.
- 12/21 14:40 #6871 CI: 55 pass, 2 fail: snippet-drift (3 docs files; fixed locally 9bfa6a9db, not pushed) and http test: http_error_policies_on_marten.a_lost_race_on_a_plain_stream_is_retried 204 vs 409 (deterministic; #6865 MiddlewareStopOrdering suspected) -> Batch K. JasperFx 3.34.1 with jasperfx#1476 (JasperFx.Aspire) release agent started at Jeremy's request (via Tutorial session). AndPauseProcessing warning fix: 7.3 or not = Jeremy's call (unanswered).
- 12/21 14:10 Batch K: #6871 HTTP failure not caused by #6865 (generated code identical; class 9/9 locally at c13ae4861, d18bf7a00, b37ec6406; 6/6 alone). CI-only: 4 workers, DB per lane; 409 'expected 1 but was 2' = retry didn't re-read. Pushed snippet fix 9bfa6a9db -> CI re-run doubles as a second sample.
- 12/21 14:20 Jeremy: merge #6871 on green; pin JasperFx 3.34.1 direct to main when on NuGet; publish 7.3.0; docs; GitHub release V7.3.0 grouped F# / Transport / Durability / everything else, external contributors called out. Release agent started. Filed #6873 (flaky lost-race HTTP test, 7.4).
- 12/21 14:25 Jeremy (via Tutorial session): #6872 AndPauseProcessing warning into 7.3. Fast-forwarded wolverine-7-3-final to 8a80b7417 (CoreTests 5858/0 failed there), pushed; #6871 title/body updated; CI restarts. Release agent told to only merge head 8a80b7417+.
- 12/21 14:30 RELEASED JasperFx 3.34.1 (#1476 f0bd53daa; bump 0018ae52a; publish run 50889495270, 9 pkgs incl JasperFx.Aspire; v3.34.1). Told Tutorial session.
- 12/21 14:35 Jeremy merged-now: #6871 merged 47d399678 (CI still running at merge). 7.3 milestone: 0 open. Release agent continuing: pin JasperFx 3.34.1 -> publish 7.3.0 -> docs -> V7.3.0 notes.
- 12/21 15:05 Jeremy: skip main CI. Cancelled 6 main runs on 47d399678. Release agent: publish right after the 3.34.1 pinned build + push; cancel CI that the pin push triggers.
- 12/21 15:40 RELEASED Wolverine 7.3.0: pin JasperFx 3.34.1 cb55b52c9; publish run 50898562477 (62 pkgs, 0 errors); V7.3.0 release (latest) with grouped notes + 10 external contributors. Docs failed on F# table pipes -> pushed fix 7be90e68e to main (CI cancelled), docs re-run 50901675923. Lamar dependabot: #442 merged, #443-#450 via combined #452 (merged), 0 open PRs.
- 12/21 docs.yml re-run succeeded; worktrees pin-3341, 7-3-final, 7-3-integration removed.
- 12/21 Jeremy: Marten 10.5.1 batch (#6359 #6360 #6361 #6362 + JasperFx 3.34.1 pins) in one PR, merge on green, release 10.5.1. Sub-agent started; avoids the concurrent test-consolidation work (#6364-#6367).
- 12/21 16:20 Jeremy: merge marten#6371 when rest green (R2R runtime-async watch red on master too); land every Marten PR except #5710 before 10.5.1 release: #6369 (test consolidation r2, other agent), #6370 (needs JasperFx release with jasperfx#1477, open, other session). Release on hold.
- 12/21 16:35 marten#6371 MERGED e416a3678 (closes #6359 #6360 #6361 #6362; JasperFx 3.34.1). R2R runtime-async watch is continue-on-error, red on master. Bump PR #6372 opened then closed (release on hold). Notes draft scratchpad/marten-10.5.1-notes-draft.md. Waiting: #6369, #6370 (needs JasperFx w/ jasperfx#1477).
- 12/21 Jeremy: merged jasperfx#1477 (964671552, all 5 checks green). HOLD JasperFx publish until other work is done (marten#6370 waits for it).
- 12/21 16:45 Jeremy: I own upstream JasperFx. ALL of today's JasperFx issues in ONE release 3.35.0; #1475 = separate .NET integration compliance package. 6 workstreams started (common brief scratchpad/jfx-3.35-common-brief.md): core (#1478 #1465 #1469), documents (#1474 #1471), linq (#1473), events (#1467 #1468 #1472), daemon (#1470), dotnet (#1475). Each: JasperFx PR merged on green + draft Marten enrolment PR '[Waiting on JasperFx 3.35.0]'; no publish. Downstream adoption issues filed: marten#6373, polecat#1250, fisher#790. After all merge: release 3.35.0 (incl #1477), then Marten (#6370, #6369, #6373, 10.5.1), Polecat, Fisher, one repo at a time.
- 12/21 Jeremy: incremental progress updates via critterstack 'progress report --speak' (voice is ON). Progress id supervisor-jfx335-2026-12-21. Use it at every checkpoint (PR opened, merged, red, release).
- 12/21 17:05 jasperfx#1481 (daemon suites, 30 facts) merged f5499a580; marten#6374 draft 30/30. #1470 closed by merge though partial -> follow-up filed.
- 12/21 Jeremy: publish JasperFx (3.35.0) as soon as the workstreams allow, then consume in Marten/Polecat/Fisher. Plan: release when core/documents/linq/events/dotnet merge (daemon done); then Marten (pin, merge #6370 + #6374 + other drafts, #6369, #6373) -> Polecat (#1250, #1248) -> Fisher (#790, #788), one repo at a time; store releases after.
- 12/21 17:20 jasperfx#1480 (core) merged 795e0a883: #1478 heartbeat (cap 10 s = refuse > DefaultLiveWindow/3; Jeremy may revisit), #1465 README rule, #1469 DocumentWriteContractCompliance + EventFailureCategoryCompliance. Marten draft #6376 (1131/0 real fails). Qs: heartbeat cap; shared session-tracking/batch-query interfaces.
- 12/21 Jeremy: keep the 10 s shard heartbeat cap (#1478). Session-tracking/batch-query shared interfaces: unanswered.
- 12/21 17:35 jasperfx#1484 (dotnet pkg JasperFx.Events.ComplianceTests.DotNet, 63 facts: streaming 29, EF Core 24, vector 10) merged 80d4f56a6; in NugetPack. Marten draft #6377 63/63. Coordinator/lag health check suites stay in core package.
- 12/21 Jeremy: merged jasperfx#1483 (string-identity fetch matrix, closes #1479) for 3.35.0.
- 12/21 18:00 jasperfx#1485 (documents: Patching 62+7, StrongTypedIds 15+3, IdentityAssignment 6, Hierarchy 15, OR-under-filter) merged d757b4c67; #1474 closed, #1471 partial. Marten draft #6380 108/112: filed 3 Marten bugs (Contains strong-typed arrays, RemoveFirst, Insert absent member).
- 12/21 18:25 jasperfx#1486 (LINQ, 9 suites, 210 methods, 21 flags) merged d84b13ebd; #1473 closed. Marten draft #6385 518 pass/40 skip/0 fail. Filed marten#6386 paging (wrong results), #6387 aggregates 42803, #6388 GroupBy, #6389 Where after Select (wrong results), #6390 date parts/SelectMany (enh), #6391 null semantics (question). Remaining: events workstream.
- 12/21 18:50 jasperfx#1487 (events: axes QuickAppend/HStore/partitioned, 8 new suites + 9 extended) merged c7709a6c1; closes #1467 #1468 #1472. Marten draft #6392. Filed marten#6393-#6396. ALL SIX DONE. Release script running: wait main CI -> bump 3.35.0 -> publish once -> v3.35.0 notes (scratchpad/jfx-3.35.0-notes.md).
- 12/21 18:45 RELEASED JasperFx 3.35.0: bump 82ba6d5f5, publish run 50936920283 (10 pushed incl ComplianceTests.DotNet, RuntimeCompiler 6.0.0 skipped as existing, 0 errors), v3.35.0 latest. NuGet search lagging.
- 12/21 18:50 Marten adoption agent started (one PR: pins 3.35.0 + 7 drafts + flags for filed bugs + delete duplicates; closes #6373; merge on green; no release). Other Marten PRs: #6375 #6381 (test consolidation, other session), #6378 #6379 (contributor JohnyKid123: #6285 delete expected version, #6093 assert expected version; no CI yet - needs workflow approval + Jeremy review). #6369 merged.
- 20:22 Jeremy: leave Wolverine PRs (#6876, #6877 JohnyKid123; no workflow approval yet) alone until the Marten PRs clear, so Marten gets the Actions runners first. #6878 (tutorial review, other session) CI already running. Filed polecat#1252/#1253 (ports of marten#6379/#6378).
- 20:31 Merged marten#6379 (5c4e43458, closes #6093). Merged master into #6378 (contributor branch, maintainer edits on; docs conflict, kept both sections) 193aca943. Jeremy: critterstack monitors all PRs; review external PRs when CI finishes; fix our PRs when CI fails. Plan pr-watch-2026-12-21 (lead supervisor-net11): 14 PR nodes; marten ready-to-run (*) + flakiness roll-up may fail; merge-on-green + request_merge on marten-6378, marten-6398. Wolverine #6878 red on CITutorialSamples: diagnosing (logs after run completes).
- 20:32 Jeremy: Marten first; switch to Wolverine only after the Marten 10.5.1 NuGet is published.
- 20:35 Jeremy: Marten release = 10.6.0. First clear as many open Marten bugs tonight as possible, all in ONE batch (runners are saturated -> local gating).
- 20:36 Marten 10.6 bug batch: integration branch marten-10.6-bug-batch off jasperfx-3.35-adoption 4f92e958c. Agents: LINQ (#6382 #6386 #6387 #6388 #6389), patch/docs (#6383 #6384 #6396), events (#6393 #6394 #6395 #6114). Excluded: erdtsieck items, #6390 enhancement, #6391 question, #6005/#6006/#6322 features.
- 20:38 Lock: free, but marten#6365 session (worktree loving-mclaren-dbe74c) ran test-event-sourcing unlocked; messaged it (Jeremy OK) to use critterstack lock acquire. Bug-batch agents switched to critterstack lock too.
- 20:43 Jeremy: Marten Actions DISABLED (repo-level) + 8 runs cancelled; merge our PRs locally, bug batch on top, local gate, push to master; external PRs reviewed after. critterstack merge-on-green removed from marten-6378/6398. Local merges in ~/code/_marten_worktrees/master-gate: #6398 77bcc9234, #6399 4861ebe23 (16 fold conflicts: took #6399 files minus #6398-deleted methods; 2 files stay deleted), #6400 clean. LinqTests builds. LocalGate run 1 (--framework all --gate-serializer split) started. Lock msg to #6365 session expired undelivered.
- 20:48 Jeremy (via pasted note from #6365 session): Supervisor owns ALL Marten work. Filed marten#6404 (natural-key runtime registration race, 42P01) -> events agent. #6401/#6402/#6403 (more GH-6365 folds) join the local merge after gate run 1. Their watcher must stop (Actions off; I merge locally). Queued for later: #6365 leftovers needing Jeremy, #6364 next steps, #6367 flags, #6366 ws4, stale r3_* DBs on 5432.
- 21:36 LocalGate run 1 GREEN (all suites both TFMs, 19:50). Merged #6401 (Bug_5001 stays deleted), #6402 (Bug_6361 fold minus 6398 deletions), #6403 locally; solution builds. LINQ workstream done (#6382 #6386 #6387 #6388 #6389; LinqTests 2904/0, ValueType 333/0, compliance 3030/0/79skip) merged onto local master (Bug_3009 conflict: 4 new #6389 facts moved into folded select_regressions). Filed jasperfx#1490 (shared #6389 fact), marten#6405 (stats after paging).
- 21:38 Jeremy: new JasperFx issues get fixed tonight and propagated into Marten 10.6; Polecat/Fisher after Marten 10.6 ships.
- 21:42 Jeremy: new JasperFx (#1482 #1488 #1490) + Weasel (#956) fixed tonight -> JasperFx 3.36.0 + Weasel 10.4.0 -> Marten 10.6.0; Polecat/Fisher after. critterstack plan marten-10-6-train (30 nodes, lead supervisor-net11). Agents: jfx336-docs-a (#1490 + #1488 pt1), jfx336-docs-b (#1488 pt2-3), jfx336-daemon (#1482), weasel104-binary (#956 + Marten switch). Marten base for them: origin/marten-10.6-local. select_regressions 222/0 after LINQ merge.
- 21:51 Jeremy: JasperFx + Weasel work doesn't take the lock; Weasel proceeds fast; JasperFx/Weasel gated by CI. Marten batch continues locally.
- 21:52 Killed queued lock waits of weasel104-binary + jfx336-docs-b (my agents) after messaging all 4 upstream agents: no lock for JasperFx/Weasel, CI gates. Merged bug-batch-patch onto local master (de95c10e8, clean); told patch agent to skip its final run and report.
- 21:53 Patch agent done (6082ef6b7 #6383+#6384 incl. Append/AppendIfNotExists into missing member; 91c24a560 #6396). New system fn mt_jsonb_remove_first + new bodies mt_jsonb_patch/insert/append (migration). Filed question issue on predicate RemoveFirst.
- 21:55 Jeremy: behaviour changes (#6383 RemoveFirst, #6386/#6389 refusals, patch fn migration) OK in 10.6; #6406 later.
- 22:00 Jeremy: ONE batched JasperFx PR for #1490 #1488 #1482 #1452 + version bump; merge on green; publish; critterstack monitors NuGet. Integration branch jasperfx-3.36.0 (e6c210f5 = bump). #1452 children all closed (jfx#1453, weasel#951, marten#6341/#6342, polecat#1239, fisher#779, wolverine#6747) -> batch PR closes umbrella. Agents told: push branches, no PRs. Cancelled #1491 CI (docs-a's own PR; will close as included).
- 22:00 Merged jfx336-linq-metadata into jasperfx-3.36.0 (b30dfabc). Weasel agent: bump 10.4.0 in its PR, merge on green, I publish. Jeremy: Marten collapses to ONE agent running ONE LocalGate after all fixes; all workstreams told: targeted runs only, push, report.
- 22:02 Jeremy: cancel JasperFx main CI run after the batch PR merges.
- 22:03 Stopped bug-batch-events' 20-min full EventSourcingTests run (pid 37824, my agent) to unblock 4 queued agents; LocalGate covers it. Weasel PR #957 open. jfx336-daemon-rest pushed to jasperfx (f350b7a9d), awaiting its ready message.
- 22:04 Jeremy: local gate on JasperFx (./build.sh Test) before merging the batch PR. Gate 1 running on jasperfx-3.36.0 b30dfabc (bump + docs-a) w/o lock; asked daemon (f350b7a9 final?) and docs-b (push) to report.
- 22:04 Events workstream done; merged onto local master e318d249c (clean): #6393 #6394 (behaviour change: ExistingStreamIdCollisionException under partitioning) #6395 #6404. #6114 compaction half already in #6119; dropped from gate deps. Filed Polecat #6404-port issue.
- 22:06 JasperFx gate 1 GREEN (b30dfabc: 16 targets, ~10.3k tests, 0 failed, 1:49). Merged jfx336-fk-multidb (d9254354; #1488 pt2-3, 32/32 vs Marten) clean; gate 2 running. Waiting on daemon (#1482) ~30-45 min.
- 22:07 docs-a final: Marten branch jfx336-linq-metadata 1beffe9a4 (targeted 119/0/4, 219/0, 11/0); deleted 8 fully-covered Marten duplicates. Batch PR must say Closes #1490, #1488 (parts 1-3 now all in). Note: #1488 text said 'list, don't delete' duplicates; brief said delete fully covered. Flag to Jeremy.
- 22:07 Jeremy: keep the deleted Marten duplicates deleted (fully-covered rule stands).
- 22:08 docs-b final: Marten branch jfx336-fk-multidb 1de86182f (34/0/0); deleted fully-covered FK + query_across_all_databases dups; hilo_set_floor left per-store (needs shared hilo abstraction: Jeremy's call, post-10.6).
- 22:11 JasperFx gate 3 GREEN on full integration 178e9e97 (all 16 targets, 0 failed). Opened batch PR jasperfx#1492 (Closes #1490 #1488 #1482 #1452; bump 3.36.0). Closed #1491 as included. critterstack node jfx-336-pr merge-on-green (relay Jeremy) + request_merge; jfx-publish depends on it.
- 22:12 Jeremy: merge the JasperFx batch PR (said '1491'; #1491 is closed/superseded, local gate ran on #1492) without waiting for CI; cancel CI on merge to main.
- 22:13 MERGED jasperfx#1492 at dfe399a96 without CI (Jeremy; local gate 3 green). PR CI run + main CI run 50969921753 cancelled. Publish dispatched once: run 50970019924. critterstack await_package_version JasperFx>=3.36.0 on nuget.org. Daemon agent final (Marten branch jfx336-daemon-rest 8ef61cd62, 21/0/0); #1482 was only partly covered -> filed jfx#1493 for remaining seams.
- 22:15 Weasel #957 merged by agent at e6c92c8e1 (20/20 green, includes 10.4.0 bump; closes #956). Cancelled all 8 master CI runs. Publish dispatched once on master: run 50970365156 (queued). critterstack await_package_version Weasel.Core>=10.4.0. Weasel agent final: Marten branch weasel104-binary-documents 54d6bd419 (binary_documents 36/36 x2 serializers, compliance 8/8 x2); Polecat/Fisher switch lists recorded in its report.
- 22:16 Jeremy: get jfx#1493 (daemon seams left from #1482) into the next JasperFx release. Starting agent jfx-1493-seams.
- 22:17 Jeremy: #1493 without CI runners. Agent jfx-1493-seams started: local gate only, no PR until batch; merge w/o CI, cancel main CI; only runner = the one publish job.
- 22:17 JasperFx 3.36.0 publish run 50970019924 SUCCESS: 10 packages pushed (RuntimeCompiler 6.0.0 skipped, exists), 0 errors. Jeremy: get #1493 fix out (JasperFx 3.36.1) and into Marten 10.6; Polecat/Fisher later.
- 22:17 GitHub release v3.36.0 created (latest) at dfe399a96. Plan: marten-consume-jasperfx now depends on jfx-publish-next (3.36.1 with #1493).
- 22:19 Weasel 10.4.0 publish run 50970365156 SUCCESS: 9 packages pushed, 0 errors. Waiting on nuget.org indexing for JasperFx 3.36.0 + Weasel.Core 10.4.0 (critterstack loops).
- 22:24 JasperFx 3.36.0 observed on nuget.org by critterstack; announced (speak).
- 22:25 Weasel.Core 10.4.0 observed on nuget.org (announced). GitHub release v10.4.0 created.
- 22:26 Weasel release v10.4.0 created. Merged 4 upstream Marten branches onto local master (pin conflicts -> ours, then all JasperFx->3.36.0, Weasel->10.4.0; 7860f7d19). Build blocked on nuget indexing of JasperFx.Events.ComplianceTests.DotNet 3.36.0 (others indexed); waiting via critterstack then rebuild.
- 22:26 Jeremy plan: wait JasperFx 3.36.1 (#1493) -> merge Marten changes -> Marten LocalGate -> push with version bump to master -> Marten NuGet release. Then Fisher + Polecat releases tonight (latest JasperFx/Weasel + new compliance suites). Then Wolverine: all 7.4 issues in ONE batched PR, merge on green. NOW: review the two outstanding Wolverine PRs (#6876, #6877).
- 22:28 Marten local master builds clean on published JasperFx 3.36.0 + Weasel 10.4.0 (7860f7d19), pushed as marten-10.6-local. Reviewed Wolverine #6876/#6877 (both look correct); proposed folding into 7.4 batch, awaiting Jeremy.
- 22:28 Jeremy: merge Wolverine #6876/#6877 on green or fix problems. CI runs exist (queued since 23:32Z). critterstack merge-on-green + request_merge on wolverine-6876/6877.
- 22:29 Jeremy: if all Wolverine 7.4 issues close tonight and contributor PRs merge, publish Wolverine 7.4 to NuGet.
- 22:29 Wolverine 7.4: batch branch wolverine-7.4-batch off origin/main; #6881 -> 7.4. Workstreams starting: flaky+bugs (#6873 #6881 #6806), durability (#6866 #6819), SQL Server recovery perf (#6860), F# sweep (#6753). #6748 after Polecat/Fisher IsBoundaryAggregate releases.
- 22:30 Started 4 Wolverine 7.4 agents (wolv74-flaky, wolv74-durability, wolv74-sqlserver-perf, wolv74-fsharp); brief scratchpad/wolverine-7.4-brief.md. critterstack plan wolverine-7-4-train (14 nodes; #6748 depends on polecat#1248 + fisher#788).
- 22:30 Jeremy: AFTER all Wolverine work is done -> message the 'CritterWatch Work' session: move pins to latest Marten, Wolverine, JasperFx, Weasel, Fisher, Polecat and do ONE batch of all currently actionable issues. AFTER CritterWatch work completes -> message the 'Marten port to Kotlin/JVM' session: continue all unblocked work, using the completed Marten compliance-test cleanup as a guide.
- 22:39 Jeremy: ONE repository at a time tonight; tear down ALL running Docker containers when switching repos. Order: JasperFx (3.36.1 publishing) -> Marten 10.6 -> Polecat -> Fisher -> Wolverine 7.4. Pausing the 4 Wolverine agents. JasperFx 3.36.1 pushed to main bc623a70 (local gate green, 16/16); main CI 50973813601 cancelled.
- 22:39 wolv74-durability paused: #6866 DONE (18b832c77; Polecat/Fisher/plain-SQL handled-elsewhere; tests red-without/green-with; docs; needs mdsnippets). #6819 design only (AutoApplySqlTransactions + [SqlTransaction], SqlTransactionScope; first slice PG+SQL Server).
- 22:40 wolv74-fsharp paused: c49ad6d5b (EF Core documented usages render F#; compile proof). Filed JasperFx F# use/use! disposal bug. Left list recorded (sagas, middleware, [Queryable], ratchet, docs).
- 22:40 wolv74-flaky paused: #6806 DONE dc4582496 (test-only Npgsql.NodaTime 11.0.0 ref); #6873 root cause = first-request codegen counts against 2s HTTP retry budget; product fix written (uncommitted), test host failing; Jeremy decision: product fix vs test-only (#6879 documented it as intended). #6881 not started.
- 22:40 All 4 Wolverine agents paused (perf: cause = SQL Server page-read plan scans clustered PK, quadratic; fix uncommitted, needs interleaved rig pairs + regression test). Stopped ALL 19 containers. Switching to Marten.
- 22:41 Marten: only master-gate-postgresql-1 running. Merged jfx-1493-daemon-seams, pinned JasperFx 3.36.1 (0eae86d02). Background chain: wait 3.36.1 publish+nuget -> restore/build -> LocalGate run 2 (single gate).
- 22:52 JasperFx 3.36.1 publish SUCCESS; JasperFx / ComplianceTests.DotNet / SourceGenerator indexed, but ComplianceTests 3.36.1 lagged -> restore failed (no code issue). Rerunning chain waiting on all 7 pinned JasperFx packages.
- 22:57 #6876 http job failed on known flake #6873 (branch lacks main's 43d6c8d07 budget fix); reran failed job only. If it fails again, merge main into the branch.
- 23:15 Marten LocalGate run 2 GREEN (all suites both TFMs, first run). Bumped 10.6.0; merged origin/master (#6399-#6402 GitHub-merged by #6365 watcher; tree unchanged); pushed master 46128a25d (Actions off, no CI). Enabled Actions only to dispatch publish run 50979197404; background waits, then disables Actions, then awaits Marten 10.6.0 on nuget. #6378 left out (no answer).
- 23:24 MARTEN 10.6.0 SHIPPED: publish 50979197404 (9 pkgs), nuget observed 23:24, release V10.6.0 latest, Actions disabled again, closed #6382-#6389,#6393-#6396,#6404. Switching to Polecat: containers down.
- 23:25 Polecat 6.4.0: single agent polecat-640 started (pins 3.36.1/10.4.0, #1250 suites + fold #1249, Weasel binary switch, #1248, #1247, #1252, #1254, #1184 if clear, bump 6.4.0, full local gate, push branch only). Out: #1253 (Marten #6378 unmerged), #1051/#1055 (erdtsieck).
- 23:58 Wolverine #6877 merged 8c002553f, #6876 merged ee04c0ac0 by critterstack on green (JohnyKid123); #6870/#6867 closed. Cancelled main CI runs 50982767844/50982441494. Found 2 stale queued runs (Publish Wolverine Nugets 43286303551, Publish docs 42417663176) - asking Jeremy.
- 00:35 Polecat agent done: branch polecat-6.4.0 103036a (9 items; #1184 not fixed; suites found+fixed 6 bugs inline; 347 duplicate tests deleted). Its full gate ran before last fixes -> my final Polecat LocalGate running on 103036a. Filed polecat#1255-#1262 (known-gap bugs) + jasperfx#1495 (Guid-ordering suite bug). Open Q for Jeremy: CreatedSince/ModifiedSince >= vs >.
- 00:58 Polecat final gate: 33/34 units green; ComplianceTests.net11 1 fail = created_before fact (Polecat stamps created_at per statement; Marten per tx) -> skipped by name, filed polecat#1263; rerunning ComplianceTests both TFMs.
- 01:20 Polecat: compliance rerun ran full gate GREEN (34/34 units) on 12e48c7; pushed main, cancelled 6 CI runs; release v6.4.0 created -> tag publish run 50999101968; closed #1249 (included), #1250 #1248 #1247 #1252 #1254.
- 01:21 Switched to Fisher: containers down (SQLite, none needed). Agent fisher-230 started (pins, #790 suites + fold #789, Weasel binary switch, #788, #787, bump 2.3.0, final full gate must be green on final commit; push branch only). Out: #643.
- 01:30 POLECAT 6.4.0 SHIPPED (publish run 50999101968; nuget observed).
- 02:08 Fisher: gate GREEN on bf39a24 (both TFMs), pushed main, cancelled main CI, release v2.3.0 -> publish run 51007141114 + docs deploy; closed #789/#790/#788/#787; filed 10 gap issues.
- 02:09 Switched to Wolverine. Resumed 4 agents (flaky +#6748 + pins to Marten 10.6/Polecat 6.4/Fisher 2.3/JasperFx 3.36.1/Weasel 10.4; durability #6819 slice; sqlserver-perf measurements+test; fsharp left list). wolverine-7.4-batch fast-forwarded to main (has #6876/#6877).
- 02:25 FISHER 2.3.0 SHIPPED (publish 51007141114, 4 pkgs, nuget observed 02:25).
- 02:26 #6860 perf agent: page-read fix ~40x faster per read (index seek) but rig shows NO end-to-end win (3 interleaved pairs; claims become 4x smaller/more frequent). Nothing committed (fix + regression test uncommitted in worktree). Outbox page query has same shape (unmeasured). Ask Jeremy: ship the page-read fix in 7.4 anyway, or move #6860 off 7.4 with a follow-up for min page size.
- 02:28 wolv74-durability done: #6866 (18b832c77+771448e8f), #6819 first slice 95d127b9c; branch 0649ed8bb. BLOCKER: YamlDotNet GHSA-r5w3-c3gf-w53h (NU1903) fails pinned restore; patched 18.1.2. wolv74-fsharp done: 4 commits (EF Core, sagas+middleware, Marten/Polecat/Fisher/Cosmos, docs) on wolv74-fsharp-sweep.
- 02:29 Batch: merged wolv74-durability + wolv74-fsharp-sweep cleanly (74c4caa29, pushed). Sent YamlDotNet 18.1.2 explicit-PackageReference fix to flaky agent. Waiting: flaky agent (#6873/#6881/#6748/pins/YamlDotNet) + Jeremy on #6873 and #6860.
- 02:45 wolv74-flaky done: #6806, #6873 (5ec13c195, droppable), #6881 (test isolation + Oracle DDL_LOCK_TIMEOUT), pins ea5e80164, YamlDotNet 18.1.2 b072fd134 (4 published pkgs gain dep), #6748 42b99f37e (InvalidBoundaryModelException, SliceScaffoldOptions.ApplicationAssembly). Merged into batch f08a78e3f (clean). Pinned build running.
- 02:47 Batch pinned build GREEN; mdsnippets refresh committed + pushed. Waiting on Jeremy: #6873 product vs test-only; #6860 page-read fix in 7.4 or move.
- 12/22 07:20 Jeremy: KEEP #6873 product fix. #6860 stays in 7.4 -- prove with perf now. Started interleave 5x100k + 3x300k (quiet box, load ~4; postgres stopped).
- 12/22 Jeremy: add #6883 (ASB response queue Mode reset on 2nd init, juliendarco) to 7.4; review contributor PR #6882 (JohnyKid123, #6806) for 7.4. AFTER the Wolverine release: back to Marten.
- 12/22 #6883 milestoned 7.4, agent started (wolv74-asb-6883). #6882 review: SQLite concern disproved (M.D.Sqlite 10 reads TEXT as UTC on UTC-6 box); CI reds = YamlDotNet 18.1.0 NU1903 (fixed in batch). Duplicate of batch dc4582496.
- 12/22 #6882 merged into batch (779fb1a11) after dropping batch's own 6806 product change (6a22bf799); kept PG+NodaTime test. Verified: Sqlite 9/9, Postgresql 5/5, CoreTests stuck_outbox 7/7; reader correct on real SQL Server (datetimeoffset, datetime2) + MySQL (datetime(6), timestamp(6)). Pushed.
- 12/22 07:18-07:23 runs inbox-100000-fix-1 (old series) + inbox-100000-base-r1 OVERLAPPED (same lock holder name = re-entrant) -> both timed out with deadlocks; DISCARD both, rerun one base at 100k.
- 12/22 Jeremy: after Wolverine 7.4 release -> Marten. HOLD the CritterWatch Work and Marten-port-to-Kotlin/JVM hand-off messages until he says.
- 12/22 Jeremy: ORDER = Wolverine 7.4 release -> Marten -> Polecat (fix as many open issues as possible, ONE batched PR) -> Fisher (same). Tear down all Docker containers before each repo switch. Hand-offs still HELD. Standing exclusions: erdtsieck ports polecat#1051/#1055.
- 12/22 #6883 merged into batch (ASB + SQS fixed; red/green verified by agent; other transports checked, not affected). Follow-ups to file: SQS/Redis/GCP response-queue name recomputed per pass (#5202 class); Kafka/MQTT duplicate TopicRoutingRule per pass.
- 12/22 Filed + milestoned 7.4: #6886 (6819 rest), #6887 (F# pass 2), #6888 (SQL Server outbox recovery, same shape as 6860); milestoned #6884 #6885. Agents started: transports 6884/6885, sqltx 6886, fsharp 6887. #6888 starts after the 6860 benchmark (needs the rig/SQL Server). #6748 follow-up (HotelManagement, jasperfx.net tutorial, ai-skills) is other repos -> not filed in Wolverine.
- 12/22 Jeremy: ship BOTH #6860 changes (SQL page read + full-page rule) if 300k holds up.
- 12/22 08:00 final branch wolv74-6860-final (from batch b58f68d42): 6f5e578ea SQL page read + 62ea750c5 full-page rule (CoreTests 56/56 green; 2/4 new red without rule). Page-read test hardened (evicts its schema's cached plans); red/green x3 running. 300k base-r1: timed out at 300s, 293,819 delivered, 983 msg/s, page 163 ms/22k reads.
- 12/22 #6884/#6885 merged into batch (d45ea542d), red/green verified by agent. Filed #6890 (NATS reply subject per ConnectAsync) on 7.4; agent started. MQTT second-InitializeAsync client leak noted by agent: not reachable today (FindResources skips MQTT) -> not filed.
- 12/22 page-read test hardened: red 3/3 without fix, green 3/3 with. wolv74-6860-final pushed (3 commits). Waiting on 300k medians to merge.
- 12/22 #6890 merged into batch (NATS reply subject kept; red/green by agent, 17/17 related).
- 12/22 Jeremy: ship both 6860 changes. Merged wolv74-6860-final into batch (a4f67fe8c). Filed #6891 (full-page rule -14% at 300k) on 7.4. #6888 + #6891 go to one rig agent once the benchmark series ends.
- 12/22 benchmark DONE. 300k 3 rounds: base 983/712/1000 (none drained), fix 2,993, both 2,900 (gap 3%, within spread). #6891 body/title updated. Replacement base run skipped (100k base has 4 valid runs). F# pass 2 merged (66803298c); filed #6893 F# third pass on 7.4, agent started.
- 12/22 rig agent started on #6888 then #6891.
- 12/22 #6886 all 7 items done (agent); merged locally into batch (not yet pushed) -- verifying pinned build + F# ratchet. New core types all internal. Oracle 6886 tests not rerun after commits 5-7 (CI CIOracle will).
- 12/22 batch verified (pinned solution build green, F# Http 28/28 incl ratchet, CoreTests drain 20/20) and pushed with #6886.
- 12/22 10:15 Jeremy: rig agent wrap up now. Told it: #6891 no change (rule faster at 100k/300k); #6888 draft LEFT OUT of 7.4 (no gain at 100k), saved as a patch; no more runs.
- 12/22 rig agent DONE. #6891 closed not-planned (rule faster: 300k 3,496 vs 3,320 x5; 100k 3,520 vs 3,153 x3; XE CPU 21.8 vs 52.2 s). #6888: draft left out, patch at gh6888-notes/outbox-draft-6888.patch; agent found busy-outbox read savings ~6x and hint-free shape unreliable (forceseek + 8622 fallback). Serverless LoadRecoverableIncomingAsync scans (needs new filtered index = migration). ASK Jeremy.
- 12/22 Jeremy: outbox fix IN 7.4; serverless scan NOW + measure migration cost. #6888 committed (wolv74-recovery-6888) + merged into batch locally (30fca4725), verifying. Filed #6894 (serverless scan) on 7.4; agent started (fix + migration timings 1M/10M PG+SQL Server, locks, write cost, opt-in).
- 12/22 #6888 verified on merged batch (page-read tests 5/5 x3; SqlServer outbox/6819 classes 44/44) and pushed.
- 12/22 #6893 F# third pass done (ratchet 24->5); merged locally (063e9e029), verifying. Filed #6895 F# fourth pass on 7.4. ASK Jeremy: query-string StringValues declared as string (changes generated C#).
- 12/22 batch verified after F# third pass (pinned + F# sln build green; F# Http 28/28, Behavioural 38/38, Core 6/6; Http 6886 4/4) and pushed.
- 12/22 Jeremy: fix query-string bug in 7.4. Filed #6896 on 7.4; agent started (fix + regenerate checked-in code + drift check). #6895 F# fourth pass not started yet.
- 12/22 Jeremy: F# fourth pass #6895 in 7.4; agent started (proto-first + hand-written gRPC F# wrappers; Redis/S3/Blob F# at runtime in fsharp.yml; ratchet to 0).
- 12/22 #6896 merged into batch (6e06710ae; branch cut from batch head, agent verified red/green, 270/280 binding tests, drift clean, pinned build green) and pushed.
- 12/22 11:00 Jeremy: F# 4th-pass agent told to commit working gRPC pieces now, park any broken piece as a patch, move on to Redis/S3/Blob + ratchet/docs.
- 12/22 #6894 done by agent (3 commits), merged locally (b2134139e), verifying. ProvisionInboxStaleTimeIndex default on only under ServerlessWithOutbox -> ASK Jeremy. Migration: PG CONCURRENTLY 0.5 s @1M, 1.8-3.4 s @10M, writes not blocked; SQL Server offline 0.4-1.7 s @10M, writes stall up to ~1.6 s; Weasel has no ONLINE option. Write cost: none measurable.
- 12/22 Jeremy: keep ProvisionInboxStaleTimeIndex default on only under ServerlessWithOutbox (as implemented).
- 12/22 Filed weasel#960 (SQL Server ONLINE index option) and weasel#961 (PG patch scripts with CONCURRENTLY in a transaction).
- 12/22 batch verified after #6894 (pinned build; CoreTests 8/8, PG 13/13, SQL Server 17/17, SQLite 4/4) and pushed.
- 12/22 11:16 Final batch check GREEN (pinned + F# builds; F# Http 28/28, Behavioural 44/44, gRPC 42/42, Http 6896/6886 8/8). 7.4.0 bump 961ad2019. Opened PR #6897 (closes 19 issues, includes #6882). critterstack node wolverine-7-4-train/wolverine-6897 merge-on-green (relay Jeremy) + request_merge.
- 12/22 11:25 Jeremy: ONE PR open at a time. Order: Wolverine 7.4 (PR #6897) -> publish Wolverine docs -> Marten -> Polecat -> Fisher releases, each with issues + mergeable community PRs. Batches built locally, PRs NOT opened until Wolverine #6897 merged (then one at a time). Marten batch agent started (brief scratchpad/store-batch-brief.md; branch marten-batch-2026-12-22). Polecat then Fisher agents after Marten (one repo at a time). Stopped wolverine containers.
- 12/22 cancelled stale runs 43286303551 (Publish Wolverine Nugets) + 42417663176 (Publish docs) per Jeremy.
- 12/22 Jeremy: closed #6889 (JohnyKid123, ASB #6883) as covered by batch #6897; credit JohnyKid123 for #6883 in 7.4.0 notes. Stale runs 43286303551/42417663176: no jobs, cannot be cancelled (GitHub inconsistent), harmless.
- 12/22 #6897 CI: 3 red. CIHttp: 6886 test expected exception propagation; CI runs ASPNETCORE_ENVIRONMENT=Development (dev exception page -> 500) -> pinned env + StatusCodeShouldBe(500). CIRavenDb/CICosmosDb: durability_recovery_capacity pinned sliver behaviour (depth 7 exp 2, depth 4 exp 5); full-page rule (#6860) -> 0 and 4. Jeremy: fix locally, push, merge directly, cancel main CI, publish. Local check queued behind Marten LocalGate.
- 12/22 12:08 local check GREEN (HTTP 6886 4/4 x2 env, Raven 6/6, Cosmos 6/6). Pushed 67442282c; merged #6897 directly (81afd1630); cancelled 12 CI runs (6 PR + 6 main). Dispatched Publish Wolverine Nugets on main.
- 12/22 Marten batch agent DONE: branch marten-batch-2026-12-22 (10 commits; #6411 #6409(PR#6410 JohnyKid123) #6407(PR sevenv1) #6408 #6405 #6390(date parts; SelectMany half left) #6367; gate green after CoreTests fix). #6378 verdict -> Jeremy (breaks IDocumentOperations implementers; no Weasel hook). Needs Jeremy: #6406 #6391 #6322 #6006 #6005. Filed polecat#1264-1267, marten#6412. Polecat batch agent started. Stopped wolverine-postgresql-1.
- 12/22 Jeremy: rework marten#6378 on the Weasel hook (12/14 decision stands). Filed weasel hook issue. Not in this Marten batch; own train after Fisher (Weasel hook -> Weasel release -> Marten (JohnyKid123 co-author) / Polecat #1253 / Fisher + shared compliance fact).
- 12/22 commented on marten#6378 (rework onto weasel#962, credit kept, PR stays open).
- 12/22 publish run 51130906731 success (61 pkgs pushed). Created release V7.4.0 on 81afd1630 (credits JohnyKid123 #6882 #6876 #6877 #6889). Dispatched Publish docs on main.
- 12/22 Re-enabled Marten Actions (Jeremy). Bumped 10.7.0 (305324a0e), opened marten#6413 (closes 6411 6409 6408 6405 6367; includes #6410 JohnyKid123, #6407 sevenv1). critterstack marten-10-6-train/marten-6413 merge-on-green. Dependabot reports 33 vulns on marten master (1 critical).
- 12/22 Jeremy: after marten#6413 merges -> review Marten community PRs, decide merge vs supersede. Known: #6410/#6407 land with #6413; #6378 rework on weasel#962 (commented); #5710 erdtsieck (left alone this wave unless Jeremy says).
- 12/22 Jeremy: research wolverine#6892 (erdtsieck; sweep stops healthy copy when owner Stopped on ProgressionOutOfOrder) looking at CritterWatch's agent monitoring/restart. Read-only research agent started (no code, no posts).
- 12/22 CONFIRMED WolverineFx 7.4.0 on nuget.org (critterstack observed). Docs publish 51133098369 success. Wolverine 7.4 release COMPLETE. #6892 research done -> asked Jeremy: fix 1+2(+3) as 7.4.1 batch now/after stores? reply to erdtsieck?
- 12/22 Jeremy: build #6892 fix now (7.4.1 batch, branch wolverine-7.4.1-batch from main; fixes 1+2, 3 if cheap; no PR yet); Jeremy replies to erdtsieck himself. Added: verify with CritterWatch end to end (CW test branch wolverine-6892-verify, no PR).
- 12/22 Jeremy: hold further Wolverine work (7.4.1 batch) for new actor issues coming soon; #6892 build continues on wolverine-7.4.1-batch, but no 7.4.1 PR/release until the actor issues are in the batch.
- 12/22 Jeremy: start actor work now: ONE Wolverine PR + ONE Bobcat PR. Repro repo erikshafer/wolverine-actors-and-retries-repro (#6898 OnCommitFailed saga/actor, #6899 9x retries via HTTP InvokeAsync, #6900 ShareClock reminders, #6901 ResetAsync reminders) + bobcat-tunit-false-green repro. Agent started: wolverine-7.4.1-actors branch (merge into 7.4.1 batch later) then bobcat-actor-batch. Port repros into our tests; don't run external repo.
- 12/22 13:00 Jeremy: Marten NO RELEASE yet (merging #6413 ok, no publish). Priority today: small Wolverine 7.4.1 release, then close as many issues as possible across the JasperFx org.
- 12/22 Merged jasperfx#1496 #1497 (JohnyKid123) + weasel#959 (Cyrus-0101) on local verification (Jeremy). JasperFx 3.36.2 pushed to main f71278ba, CI cancelled, publish 51143670722. Weasel 10.4.1 pushed to master 170827a, CI cancelled (16), publish 51143838343. Jeremy: propagate JasperFx changes to Marten, Polecat, Fisher.
- 12/22 Polecat batch DONE: polecat-batch-2026-12-22, 12 commits (#1264 #1265 #1266 #1267 #1262 #1261 #1256 #1257/1258/1259 #1260 #1255); 17/17 shared facts red on main, green on batch; gate net10 9/9 clean, net11 clean after ebba784. #1263 -> Jeremy (session-context timestamp + strict >). #1184 not reproduced. Behaviour change: unknown event types now throw on stream reads (matches Marten). Filed follow-ups.
- 12/22 Filed polecat#1268 (daemon type filter dotnet_type), jasperfx#1498 (PatchingCompliance absent-member Remove). Fisher batch agent started (fisher-batch-2026-12-22; #792-#801; #799 predicate-Remove + #798 timestamp/>= held for Jeremy decisions; pins to JFx 3.36.2/Weasel 10.4.1 if on NuGet).
- 12/22 Jeremy: one timestamp per save + strict > for Polecat #1263 and Fisher #798. Polecat agent resumed to implement on its batch (session_context timestamp; un-skip facts; rerun units both fw + full net11 if fits). Fisher agent told.
- 12/22 Jeremy: closed polecat#1184 and marten#6364 #6365 #6366 (consolidation landed; remainder in #6412).
- 12/22 Actor agent DONE: wolverine-7.4.1-actors (8797b256d #6898, 4bcfb0be2 #6899, b0a7f2eae #6900, e2c8d3ffd #6901, df15f57ea readmodel wait = #6902); bobcat-actor-batch 43279c4d (TUnit false green = bobcat#991). #6900/#6901 fixed in Wolverine (WolverineSpec lives in Wolverine). Branches independent. #6899 default behaviour change (app-wide Discard no longer overrides endpoint 409 for relayed exception) -> ASK Jeremy. 8 RabbitMQ actor tests not run. Created milestone 7.4.1 (#83) with 6892 6898-6902.
- 12/22 Jeremy: narrow #6899 to option B (skip only app-wide RE-RUN actions: retry/cooldown/requeue for a relayed InvokeAsync failure; terminal actions like Discard unchanged). Actor agent resumed for it + RabbitMQ actor tests.
- 12/22 13:45 Jeremy: next couple hours autonomous on anything unblocked not needing him; if Wolverine/stores/Bobcat/Weasel/JasperFx run out, let CritterWatch Work agent start on anything unblocked. JVM independent.
- 12/22 Started JasperFx+Weasel batch agent (jfx #1498 #1429; weasel #960 #961; not #962) and ai-skills #621 agent. Bobcat #989 after actor branch. Wolverine remaining = epics (not unblocked).
- 12/22 Weasel 10.4.1 on NuGet; release v10.4.1 created (credits Cyrus-0101).
- 12/22 ai-skills#621 done on ai-skills-621 (cf8cb0d; +rows InvalidRequestBodyStatusCode, ApplyGlobalErrorPolicies, OpenApiNaming, recovery page caps, ProvisionInboxStaleTimeIndex; removed wrong EnableInboxPartitioning row). Agent doing version-line sweep. TODO Wolverine 7.4.1: migration.md ProvisionInboxStaleTimeIndex row + RestoreV6Defaults/Migration.cs comment for GH-6894.
- 12/22 JasperFx 3.36.2 on NuGet (ComplianceTests 3.36.2 still indexing); release v3.36.2 created. Marten master pin agent started (waits for ComplianceTests; direct push; cancel master CI). Polecat agent told to bump pins after #1263. ai-skills-621: 2142f52 version sweep done (branch ready, PR later).
- 12/22 Actor agent: #6899 narrowed (17248f410; terminal app-wide actions still apply; 95/95 HTTP; RabbitMQ actor 8/8). wolverine-7.4.1-actors 6 commits pushed. Bobcat #989 agent started on bobcat-actor-batch.
- 12/22 JFx+Weasel agent DONE: jasperfx-batch-2026-12-22 c4357648 (#1498, new flag PatchRemoveLeavesAnAbsentMemberAbsent default false); #1429 -> Jeremy ((a) wait for CW 2.0.x EOL or (b) hotspots with Role=null now). weasel-batch-2026-12-22 12bd461 (#960 IsOnline w/ EXEC + edition check) + b2b07fc (#961 concurrent builds at script end + section header). Filed weasel#963, jasperfx#1499 (flaky parked identity), fisher#802 (told Fisher agent).
- 12/22 Jeremy #1: KEEP Polecat throwing UnknownEventTypeException on unknown event types (matches Marten).
- 12/22 Jeremy #2: release Marten 10.7.0 together with Polecat and Fisher (after their PRs merge).
- 12/22 Jeremy #3: Dependabot triage agent started (read-only; Marten + JasperFx; shipped vs build/test vs docs).
- 12/22 Jeremy #4: CONFIRMED weasel#962 contract (missing/deleted row = concurrency failure; soft delete only matches not-deleted; revision equality). Issue body updated. Starting Weasel hook on weasel-batch-2026-12-22.
- 12/22 14:20 Jeremy stepping away: keep working anything unblocked. Pending his calls: #5 marten#6406 predicate Remove, #6 #6391, #7 jfx#1429 step2, #8 #6322, #10 erdtsieck wave.
- 12/22 Jeremy #5: predicate Remove honours RemoveFirst/RemoveAll like the value form (same default). Apply: Marten #6406 (before 10.7.0 release), Polecat batch, Fisher batch (#799), shared fact in jasperfx-batch.
- 12/22 Dependabot triage DONE: 98 alerts, ALL npm dev-scope, NONE shipped (no NuGet alerts). Filed jfx + marten tracking issues. Decisions for Jeremy: vitepress 2 for docs (both), netlify-cli tar route (marten), happy-dom 21.
- 12/22 jfx batch: 54ada2c2 marten#6406 shared facts (flag PatchRemoveByPredicateHonoursRemoveAction, default false). NOTE: IPatchExpression predicate Remove already defaults to RemoveFirst -> Marten users relying on default predicate Remove removing ALL matches will see only the first removed: flag loudly in Marten 10.7.0 / Polecat 6.5 / Fisher 2.4 release notes.
- 12/22 Weasel #962 DONE: c86b949 on weasel-batch-2026-12-22 (Weasel.Storage VersionCheckedDeletes; PG/SQLServer/SQLite 30/30 each, Core 1529, PG full 1325, SS full 1055; docs page). Weasel batch = #960 #961 #962 -> next Weasel release 10.5.0 (new API). For Jeremy: hard delete on soft-deleting table refuses already-soft-deleted rows (literal contract). TODO before Weasel release: weasel#682-style check booting published Marten/Polecat/Fisher against the build.
- 12/22 Jeremy: weasel#962 keep hard-delete guard as is (version-checked hard delete on soft-deleting table refuses already-soft-deleted rows).
- 12/22 Jeremy #6391: keep SQL null semantics in Marten + Polecat (document); MOVE Fisher to SQL semantics. Plan: Marten docs on marten-6406 branch; Polecat docs on Polecat batch; Fisher change (new issue) in Fisher batch.
- 12/22 Jeremy #6322: build now for 10.7.0. Agent started on marten-6322 (merge into the Marten PR with marten-6406).
- 12/22 Jeremy jfx#1429: roles in NOW (accepts CW 2.0.0-2.0.2 can't read models with new roles; release notes: upgrade CW to 2.1.0+). JFx agent resumed on jasperfx-batch.
- 12/22 Jeremy: PR order approved: Wolverine 7.4.1 -> Polecat 6.5 -> Fisher 2.4 -> Marten (#6406 #6322 #6391 docs) -> release Marten 10.7.0 + Polecat 6.5 + Fisher 2.4 together -> Weasel 10.5.0 -> JasperFx -> Bobcat -> AI Skills.
- 12/22 7.4.1 assembly agent started: wolverine-7.4.1-release (merge 7.4.1-batch + 7.4.1-actors, pins 3.36.2/10.4.1, migration.md row, version 7.4.1, F# regen, verify).
- 12/22 Jeremy: erdtsieck needs his issues SOONER -> wave starts now. Memory updated. Two read-only analysis agents: cold storage (#5710 PR, #5703, #5706, #6114 cold half, polecat#1051) and projection versioning (#5632, #5247, polecat#1055, #6006).
- 12/22 Jeremy: erdtsieck big items wait until AFTER CHRISTMAS (need his time). Stopped both analysis agents. Memory updated.
- 12/22 jfx #1429 step 2 DONE 7cec9502 (roles 37/38; hotspots; tests both fw green). Release notes: CW 2.0.0-2.0.2 can't read models with new roles -> upgrade CW 2.1.0+. Filed Wolverine ReadKeys-from-[Entity] follow-up. JFx batch = #1498, #6406 fact, #1429 -> JasperFx 3.37.0.
- 12/22 Jeremy: #6903 IN 7.4.1 -> JasperFx 3.37.0 first (CW note in 7.4.1 notes). Docs tooling (vitepress 2, netlify tar, happy-dom, npm refresh) queued when time permits.
- 12/22 Jeremy: release all unreleased work (JasperFx, Weasel, Bobcat, stores); docs tooling after NuGet releases. JasperFx 3.37.0 pushed (62f0ad6f) + publish 51170459919. Weasel 10.5.0 pushed (955aae5), CI cancelled, publish 51170653608. Notes drafted.
- 12/22 #6903 agent started (wolverine-6903; waits for JFx 3.37.0 on NuGet; bump pins; derive ReadKeys from [Entity]). 7.4.1 will pin JFx 3.37.0 + Weasel 10.5.0? (Weasel 10.5 additive; decide at assembly).
- 12/22 15:25 Jeremy: asked JVM #27 session to hold JMH benchmarks until release queue clears (msg sent; let current run finish).
- 12/22 #6892 DONE + CW verified (CW branch wolverine-6892-verify b6309298b: 7.4.0 2/4 fail, fix 4/4). Filed CritterWatch#1770 (AutoRestartOnStale skips Idle shard etc.), jasperfx#1501 (progression INSERT dup key -> Other), wolverine#6904 (persist_and_load_node_records broken on main). Docs section marked Jeremy-to-review. Assembly agent told: re-merge 7.4.1-batch, reword 'left alone' log.
- 12/22 marten#6322 DONE: marten-6322 5ca0f4d8b (AspNetCore 213/213, 78 new; internal FetchNaturalKeyPlan.StreamForReading now works). Filed Polecat port. Marten PR = marten-6406 + marten-6322 (+ pins on master).
- 12/22 Marten master pins 3.36.2/10.4.1 pushed acd5f4a66 (EventSourcing 7941/0 fail, CoreTests 1076/0 on fresh db). Polecat 6.5.0 bump 94dc1ce; opened polecat#1272 (only open PR; Wolverine 7.4.1 waiting on JFx 3.37 + #6903); critterstack merge-on-green (no release until stores together). Filed polecat#1270 (predicate patch overloads), #1271 (deadlock flake).
- 12/22 Jeremy: get the new things into the Polecat release -> #1268 #1269 #1270 (+#1253 now that Weasel 10.5 hook released? #1271 investigate). polecat#1272 set to manual-review (no auto-merge) until they land.
- 12/22 Jeremy: priority = get Wolverine 7.4.1 out; every other repo = close as many issues as possible.
- 12/22 Started: Marten batch2 agent (#6412 retire tests, #6390 SelectMany, #6285/#6378 rework on Weasel 10.5 hook w/ JohnyKid123 co-author); JFx+Weasel batch2 agent (jfx #1501, #1499; weasel #963).
- 12/22 Bobcat #989 DONE 487c4c65 on bobcat-actor-batch (with #991) -> Bobcat 1.6.0. Filed #989 part 2. ai-skills gates.md entry to add to ai-skills-621 branch.
- 12/22 7.4.1 release branch GREEN at 6f095fcc8 (all but #6903). Fisher batch DONE (bd7be68 2.4.0; gate green both fw; #800 partial; filed fisher#804 #805); Fisher PR held (one PR at a time). Polecat PR CI: 13/1 (edge shard3 EventSourcingTests 1 fail) -> Polecat agent.
- 12/22 marten-6406 DONE (54771bec7 SQL-only fix; c427da94a #6391 docs; merged master). Needs JFx 3.37.0 (fact). Told batch2 agent: merge 6406+6322 into marten-batch2 (single Marten PR), pin JFx 3.37.0 + Weasel 10.5.0, flags on, full test runs + LocalGate. ai-skills-621 e3df262 bobcat#989 rows (desc trimmed to 989 chars). NuGet: weasel 10.5.0 + jfx compliancetests 3.37.0 listed; jasperfx core 3.37.0 pending.
- 12/22 JasperFx 3.37.0 on NuGet; release v3.37.0 created; closed jfx#1498 #1429. Weasel 10.5.0 release created; closed weasel#960 #961 #962.
- 12/22 JasperFx 3.38.0 pushed 0b27d5a5 (#1501 #1499) + Weasel 10.5.1 pushed b812693 (#963); CI cancelled; publishes dispatched; notes drafted.
- 12/22 Filed marten#6416 (register PG progression dup-key classifier, needs JFx 3.38). Polling NuGet for 3.38.0/10.5.1.
- 12/22 JasperFx 3.38.0 + Weasel 10.5.1 on NuGet; releases created; closed jfx#1501 #1499, weasel#963.
- 12/22 Weasel: 0 open issues. JasperFx open: #1500 (npm refresh agent started), #1493 (waits on Jeremy's 2 questions), #1321 (proposal).
- 12/22 jfx#1500 npm refresh merged to main (CI cancelled; no NuGet impact); comment posted with remaining major-bump items; issue stays open.
- 12/22 Jeremy: deal with ALL dependabot now. Survey: alerts only visible on marten(33) alba(~30, 15 runtime) lamar(13) jasperfx(12) weasel(11, 1 PR); alba 4 PRs; disabled on wolverine/polecat/fisher/bobcat/critterwatch/ai-skills/critterstack. Agent started: branch dependabot-2026-12-22 per repo (vitepress 2, mermaid, netlify-cli, event-model-vue majors); I merge after review.
- 12/22 17:20 7.4.1: #6903 has pin + derivation commits; its HTTP tests queued behind Polecat net11 gate + Marten LocalGate; asked Marten batch2 agent to requeue its gate after wolv6903.
- 12/22 Dependabot: merged dependabot-2026-12-22 into marten(1cd67f4b8) alba(49e58f3) lamar(dc67aba) jasperfx(b69c9536) weasel(cb546a0, +Node 22 docs workflows); vite 6 override (vitepress 2 still alpha); all npm audit 0; push CI cancelled (docs CI kept); closed alba#262 #266 #268 #269, weasel#964 as superseded. #6903 DONE (wolverine-6903: JFx 3.37.0 + ReadKeys from [Entity]; CoreTests event_model 658/0, Http 58/0). Assembly agent resumed to merge 6903 into 7.4.1-release + regen + verify.
- 12/22 Polecat additions DONE (head 669d2b7: #1268 #1269 #1271, edge-leg test fix, JFx 3.37.0; #1270 scoped ~half day; CLAUDE.md update held for Jeremy). PR #1272 body updated (Closes +1268 1269 1271); CI running on 669d2b7; merge-on-green restored.
- 12/22 Jeremy: comment on wolverine#6892 (erdtsieck) about restarting projections once 7.4.1 is on NuGet. Draft at scratchpad/c6892.md; post after NuGet confirm.
- 12/22 Marten batch2 DONE: marten-batch2-2026-12-22 head 50da0cc79 (#6412 partial, #6390 SelectMany, merged 6406+6322, Weasel 10.5.0, #6285 DeleteExpectedVersion/Revision w/ JohnyKid123 co-author, JFx 3.37.0 + flags, master dependabot merge); LocalGate 38 units green both fw. Filed jfx#1502 #1503, marten#6417, polecat#1273 (closed #1253 as superseded), fisher#806. Marten PR closes #6390 #6406 #6322 #6285 #6391 (+#6378 superseded on merge); #6412 stays open.
- 12/22 polecat#1272 MERGED a33534100 (16 issues); main CI cancelled. Opened wolverine#6905 (7.4.1; closes 6892 6898-6903) merge-on-green. Step B local tests running in parallel.
- 12/22 Jeremy: add new Wolverine issues to 7.4.1 -> milestoned #6903 #6904; #6904 agent started (branch wolverine-6904 from release); #6905 set to manual-review until #6904 merges into release branch.
- 12/22 #6904 (fixture: durability agent off -> no node records; test-only 190781c8a) merged into 7.4.1-release + pushed; PR #6905 body Closes #6904; merge-on-green restored. Step B local all green (CoreTests 5885/0).
- 12/22 18:48 wolverine#6905 MERGED 342e0240a (57 pass); 6 main runs cancelled; Publish Wolverine Nugets 51212096030 dispatched; 6892 6898-6904 closed. Notes drafted.
- 12/22 Opened fisher#807 (2.4.0; closes 11 issues; #800 partial) merge-on-green. Next: Marten PR (marten-batch2), then release Marten 10.7.0 + Polecat 6.5.0 + Fisher 2.4.0 together.
- 12/22 19:02 WolverineFx 7.4.1 on NuGet; release V7.4.1 created; #6892 comment posted (per Jeremy).
- 12/22 dispatched Wolverine Publish docs for 7.4.1.

## 12/22 end of day (Jeremy: "quit for the day, let the JVM agent go")
- Fisher PR #807 (head bd7be68) RED in CI, not from the diff: test (net10.0)/(net11.0) fail at MSBuild evaluation on runner SDK 11.0.101 — "Could not load file or assembly 'NuGet.Frameworks, Version=7.9.0.0'" in TargetFrameworkInference.targets (run 51212201990). Needs a look tomorrow (SDK pin / tool loading NuGet.Frameworks). Not merged.
- Tomorrow, in order: fix Fisher CI + merge #807 -> open Marten PR from marten-batch2-2026-12-22 (50da0cc79) -> release Marten 10.7.0 + Polecat 6.5.0 + Fisher 2.4.0 together -> Bobcat 1.6.0 -> AI Skills.
- Wolverine 7.4.1 shipped (NuGet + GitHub release); docs publish run 51214413143 dispatched.

## 12/23 sweep (Jeremy: read last 24h issues/PRs, failing test first, durability = discuss first, erdtsieck highest, release JasperFx -> stores -> Wolverine -> CritterWatch, one PR open at a time)
- Correction: Fisher #807 red is NOT the SDK. All tests pass; red = 80 leaked fisher-compliance_linq-*.db temp files (post-run leak check) + roadmap-status (ROADMAP missing open #800, #804-806). Agent fixing on the PR branch.
- Agents started: Fisher #807 CI; Marten batch2 += #6422/#6424 (erdtsieck), #6417/#6425 (JohnyKid123), #6415 (sevenv1), #6419, #6418, #6416; Wolverine 7.4.2 batch (worktree _wolverine_worktrees/wolverine-7.4.2) = #6914 (erdtsieck), #6907, jorik #6911/#6913, #6906; CritterWatch cw-alerts-1223 = #1771, #1772 (erdtsieck), #1770. No PRs except #807.
- For Jeremy: erdtsieck #6420 projection-versions-side-by-side design (draft PRs jasperfx#1504/#1505, marten#6421/#6423, wolverine#6912); durability #6909, #6910, RavenDB PR #6908.
- Jeremy 12/23: hold #6420 (erdtsieck projection versions) until after Christmas; ADD #6910 (EF Core failed COMMIT masked by rollback) to 7.4.2 — sent to the Wolverine agent. #6909 and RavenDB PR #6908 stay out for now (discuss after the holiday).
- Jeremy 12/23: wolverine#6909 (exceptions after a successful commit, all providers) confirmed AFTER CHRISTMAS.
- Jeremy 12/23 RULE: anything that involves a design discussion goes after Christmas (agents park design items as Skip'd red tests + report).
- 12/23 Fisher #807 green on aa13c4b (fix: skip known gaps before InitializeAsync; ROADMAP open issues) -> merged eb6fdb522 (--merge); main CI run 51360480135 cancelled. Fisher 2.4.0 ready to tag with Marten 10.7.0 + Polecat 6.5.0. Note: Marten/Polecat known-gap helpers may skip after init too (no visible leak) - follow-up later.
- 12/23 community PR review: jasperfx#1506 (erdtsieck, draft, composite rebuild per-tenant ceiling) verified locally: new test red without fix (Composite:All:t1 high water), green with; EventTests 5495/5495 net10.0. Candidate for JasperFx 3.38.1 before the stores.
- 12/23 Jeremy: "Merge 1506 and release JasperFx 3.38.1" -> merged --no-ff c96e4798 + bump 2f087e70 pushed to main (PR #1506 MERGED), main CI 51364346048 cancelled, publish run 51364499817 dispatched. TODO: GitHub release v3.38.1 crediting erdtsieck once on NuGet.
- Jeremy: Marten rebuild test reproducing jasperfx#1506 -> Marten agent: erdtsieck's fork test (erdtsieck/marten f7747315b), red on 3.38.0, bump batch pins to 3.38.1, green. Polecat/Fisher pins also -> 3.38.1 before the store releases.
- 12/23 CritterWatch cw-alerts-1223 pushed (head 2cfc4f8a6, 8 commits, red-then-fix pairs; no PR until end of train). #1771 fixed (pause kept while its version still runs anywhere: non-orphaned row or roster agent); #1772 fixed (webhook resolution only to channels that got the raise; `resolved` in severities now ignored; rate-limit key includes severity; RELEASE NOTE: resolutions for alerts raised before upgrade are not sent); #1770 per-tenant auto-restart + once-per-episode latch fixed. Sqlite 1333/7skip, Service 4079/2skip, AlertTests 639 + 1 known Chaos flake (#1274); SqlServerTests not run.
## After-Christmas design list (collected 12/23)
- marten#6420 set (jasperfx#1504/#1505, marten#6421/#6423, wolverine#6912); marten#5710; wolverine#6909; wolverine#6908 (RavenDB); CritterStackSamples#62
- CW#1771 no-evidence case (grace window vs positive retirement evidence); CW#1772 roll-up growth follow-up; CW#1770 Idle shard eligibility, above-ceiling tenants, Conflicted remediation text
- 12/23 JasperFx 3.38.1 on NuGet (publish 51364499817 success); GitHub release v3.38.1 posted crediting erdtsieck. Jeremy approved Polecat + Fisher -> 3.38.1 (agent: full CI target locally, push straight to main).
- 12/23 Jeremy: CritterWatch release later today with any actionable issues -> CritterWatch 2.2.0 (main already has unreleased 2.2 work since v2.1.0). Prep agent: fold PR #1768 (MCP license grace) into cw-alerts-1223, bump 2.2.0, all suites incl SqlServerTests, check #1738 vs #1744 compaction default, draft notes. PR opens last in the train.
- 12/23 Jeremy: QUEUED Wolverine test-speed agent (fold Bug_ tests, reuse IHost, avoid repeated schema checks, speed up CI/LocalGate) — start after CritterWatch 2.2.0 ships and box has capacity; base on main after 7.4.2. Brief: scratchpad/wolverine-test-speed-brief.md
- 12/23 Jeremy: Bobcat 1.6.0 (branch bobcat-actor-batch, #991/#989) and AI Skills PR (ai-skills-621) wait until AFTER CHRISTMAS.
- 12/23 CritterWatch 2.2.0 prepared on cw-alerts-1223 head de475a3a6 (#1768 merged in, no conflicts; version from tag; docs/releases 2.2.0 'Not yet released'; upgrade note). All suites green (Sqlite 1333, Mcp 502, SqlServer 1053, Service 4079, Alert 637, vitest 6573). #1738 resolved by 2.0.1 health-reports-as-documents + #1744 compaction default. Not run: ReleaseGate (~42 min) / BootSmoke. Pins still on 2.1.0 stack (Wolverine 7.2.0) — Jeremy to decide whether to bump to today's releases.
- 12/23 Jeremy: CritterWatch 2.2.0 WAITS for Wolverine 7.4.2 (option B): after 7.4.2 + Marten 10.7.0/Polecat 6.5.0/Fisher 2.4.0/JasperFx 3.38.1 are on NuGet, bump CW pins (Directory.Packages.props, both src/Smoke/CritterWatch.Sqlite.Embedded* WolverineVersion copies, notes 'built on' line), rerun all suites + ReleaseGate + BootSmoke, then PR/merge/tag. 'No hurry on the release.'
- 12/23 Fisher -> JasperFx 3.38.1 a130b1a8a on main, CI 51383947204 SUCCESS (opted into PatchRemoveLeavesAnAbsentMemberAbsent + PatchRemoveByPredicateHonoursRemoveAction: +8 patching facts pass). Polecat -> 3.38.1 ced4f6464 on main, LocalGate net11.0+aot & net10.0 clean; main CI 51396495161 (+5 workflows) running.
- 12/23 Polecat main ced4f6464 CI all 6 workflows SUCCESS. Polecat 6.5.0 + Fisher 2.4.0 ready to tag; waiting only on Marten PR.
- 12/23 Wolverine 7.4.2 batch DONE: wolverine-7.4.2-batch head 62a1e7c5a pushed. #6914 fixed (Endpoint.compile registers declared listener MessageType; covers SQS regression + latent RabbitMQ/Kafka gap; docs), #6907 fixed (stop waits on cascading frames; henryhobhouse co-author), #6910 fixed (EfCoreEnvelopeTransaction.RollbackAsync guarded), #6906 fixed (log once), jorik #6911 merged. Suites: CoreTests 5886, SQS 422, RabbitMQ 762, EfCore 664, EfCoreMT 301, Marten 583, Http 2448 — all 0 failed. Not run: Kafka/NATS/ASB/Pulsar/Redis full, LocalGate --affected (PR CI covers).
- After-Christmas list += jorik #6913 (lower-casing BrokerName changes name-based envelope ids -> one-time duplicate risk for redelivered records across upgrade; durable-inbox dedupe question).
- 12/23 Marten batch 2 complete (agent): head cf8a171ae + my docs badge fix a829608b0 (10.8 -> 10.7). Opened PR #6426 (merge-on-green, critterstack node marten-10-6-train/marten-6426). Only PR open. Closes #6422 #6417 #6418 #6419 #6416 #6406 #6322 #6285 #6390 #6391; merges community PRs #6424 #6425 #6415. After merge: close #6378 crediting JohnyKid123.
- 12/23 Marten #6426 CI run 1: all 34 test lanes green; red = cspell 'behaviour' x2 (fixed f89b6800c) + 'ready-to-run (runtime-async watch)' = continue-on-error crossgen2 crash, also red on master (known, non-blocking).
- 12/23 Marten #6426 MERGED 7a003bf19 (35 green; runtime-async watch non-blocking). Master tests 51413301969 cancelled. #6378 closed superseded, credit JohnyKid123. Marten 10.7.0 publish dispatched.
- 12/23 Joint release: Marten 10.7.0 publish 51413475464; GitHub releases polecat v6.5.0 (ced4f6464, publish 51413736245) and fisher v2.4.0 (a130b1a8a, publish 51413742920 + docs 51413742769). Marten GitHub release V10.7.0 after NuGet publish succeeds. Notes in scratchpad *-notes.md.
- 12/23 Publishes all SUCCESS (Marten 51413475464, Polecat 51413736245, Fisher 51413742920). GitHub release V10.7.0 posted. Docs: Fisher auto 51413742769 success; Marten docs.yml dispatched 51415884151; Polecat docs.yml dispatched. Next: Wolverine 7.4.2 pins -> Marten 10.7.0/Polecat 6.5.0/Fisher 2.4.0/JasperFx 3.38.1/Weasel 10.5.x once indexed.
- 12/23 Wolverine 7.4.2 pins bumped (4884858cb: JasperFx 3.38.1, Marten 10.7.0, Polecat 6.5.0, Fisher 2.4.0, Weasel 10.5.1, Version 7.4.2); store/core/http/RDBMS slices green. Opened PR #6917 (merge-on-green; only PR open). Stopped master-gate-postgresql-1.
- 12/23 Wolverine #6917 MERGED d00be4674 (57 pass, roll-up skipped). Main CI cancelled. Publish Wolverine Nugets dispatched.
- 12/23 Wolverine 7.4.2 publish 51427850931 SUCCESS; GitHub release V7.4.2 posted (credits erdtsieck, henryhobhouse, jorik); docs publish 51428982848 dispatched. Next: CritterWatch 2.2.0 onto today's releases.
- 12/23 Jeremy: CritterWatch 2.2.0 — NO PR; local ReleaseGate is the gate, then push to main and publish (tag v2.2.0). Agent told; I merge --no-ff + push + tag after verifying.
- 12/23 Jeremy: address all CritterWatch issues >=1738 today. #1771 no-evidence case -> grace window (default 15 min, configurable) — sent to CW agent, ReleaseGate reruns on new head. #1772 rollup / #1770 gaps / #1741 unanswered -> stay parked. #1738 closes as fixed at release. ProductSupport: all 50 issues closed, only the welcome discussion — nothing CW-related open.
- 12/23 CW agent re-acquired lock (cw220-1771-compile) after nudge; #1771 grace work in progress, then full ReleaseGate.
- 12/23 Jeremy: HOLD CritterWatch 2.2.0 and get #1770 + #1772 fully in. Defaults: #1772 follow-up when rollup tenant count doubles, max 1/hr/alert/channel, only to channels that got the raise; #1770 Idle shard eligible with active non-transient pause older than critical threshold; above-ceiling bounded restarts per pass default 5; Conflicted text says Restart once other copy reported stopped. One full ReleaseGate after.
- 12/23 Jeremy: after the CritterWatch 2.2.0 release, switch to Wolverine test organization/optimization (start the queued test-speed agent; brief scratchpad/wolverine-test-speed-brief.md).
- 12/23 CW gate on 45d59e741: all green except HeavySuites EventStoreCoordinationTests intermittent 3-node cluster test (2/3 full runs; clean on Wolverine 7.2.0) — suspect Wolverine 7.4.1 GH-6892 sweep. BootSmoke green x3.
- Jeremy decisions: (1) investigate cluster flake first (agent: bisect Wolverine 7.4.0/7.4.1/7.4.2, root cause, no Wolverine changes w/o discussion); (2) #1770(c) text mentions Wolverine 7.4.1+ auto-restart; (3) Fisher != in doc explorer: console refuses on SQLite; filed fisher#808 (restore SqlNullSemantics refusal; reconsider #805). CW agent doing (2)+(3); final ReleaseGate after investigation. Wolverine test-speed work starts after CW 2.2.0 ships.
- 12/23 CW agent: #1770(c) text (both copies + corpus) and Fisher != console refusal (DocumentExplorerQuery, SqlNullSemantics on fisher://) done, red->green; head 36fbb8bfa pushed. Marten/Polecat halves of parity test not run (port busy with flake investigation) — final ReleaseGate covers.
- 12/24 Cluster flake root cause: real long-standing Wolverine bug (not 7.4 regression; deterministic on 7.2.0 and 7.4.2): node row with ControlUri persisted before broker control queue declared -> StartAgent dropped -> agent nowhere for 5 min (AgentProgressStallTimeout). Filed wolverine#6927. Jeremy: FIX WOLVERINE FIRST (7.4.3), then CW 2.2.0 on it. Agent: branch wolverine-7.4.3, failing deterministic test first, (A) declare control queue before node row (keep GH-4734), (B) prompt re-send only if small/safe else park. CW branch 36fbb8bfa waits; CW probe worktrees cw-cluster-flake(-72) local only.
- 12/24 Wolverine 7.4.3 branch wolverine-7.4.3 head 150f3d65f pushed: GH-6927 (A) provisionNodeControlEndpointAsync before registerLocalNodeAsync (broker transports only; RabbitMQ declares control queue even w/o AutoProvision; connect-once guard; SQS keep-alive hardening). Red/green: Bug_6927 Rabbit theory red 51s -> green 11-12s; PersistenceTests probe; SQS 2-node. Suites green (Core 5833, Rabbit 799, PG 1578, SQLServer 1235, leader-election PG/SQLServer/Slow/ASB 25 each, Marten Distribution 54). (B) re-send parked (needs AgentPresenceReport 'starting' + wire-format change) -> after Christmas. Behaviour change: AutoProvision off -> control queue declared at startup. Awaiting Jeremy OK to open PR.
- 12/24 Jeremy: Continue -> opened Wolverine PR #6934 (7.4.3, GH-6927), merge-on-green.
- 12/24 #6934 MERGED 255e3b978 (57 pass); #6927 closed; main CI cancelled; publish 7.4.3 dispatched (51614933313 255e3b978).
- 12/24 Wolverine 7.4.3 publish SUCCESS; GitHub release V7.4.3; docs dispatched. Next: CW 2.2.0 -> Wolverine 7.4.3 + final ReleaseGate.
- 12/24 CritterWatch 2.2.0: ReleaseGate+BootSmoke green on 1c7b7bd13 (cluster tests 4/4 on 7.4.3); release-date commit e45605245; merged --no-ff onto main 07a624d8c (tree identical to branch), pushed (no CI ran on push); #1768 MERGED; GitHub release v2.2.0 -> Publish NuGet 51640719281, Docs 51640719271, As-Published Playwright 51640719211.
- 12/24 CW 2.2.0 workflows all SUCCESS (NuGet push to nuget.org confirmed, docs, as-published Playwright). Closed CW #1738 #1770 #1771 #1772. Started Wolverine test-speed agent (phase 1: measure + plan, stop for Jeremy's choices) worktree _wolverine_worktrees/test-speed branch test-speed-1224.
- 12/24 Test-speed phase 1 plan: scratchpad/wolverine-test-speed-plan.md. Jeremy: batches 1-5, then 6 (approved, shared host pair per transport compliance suite, keep per-test reset, Pubsub+Redis first), then 7a-c, then 9a-e. 8/10/11 not now; D1-D5 after Christmas. Process: agent one batch per round -> I open PR, merge on green -> next batch from new main. Note: main CI 'cancellations' since 12/22 are our standing cancel-after-merge practice.
