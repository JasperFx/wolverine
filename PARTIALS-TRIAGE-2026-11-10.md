# Accepted partials in the `critter-stack-net11` plan: what got left out

Weasel, Marten, Polecat and Fisher, as of 2026-11-10 17:45 UTC. One section per node a person accepted as
partial (Weasel's three were already closed and split this morning; they are listed for completeness), plus
`marten-adopt-storage-lifts` (marten#5733), which is still in flight and included at Jeremy's request.

For every left-out item there is a recommendation in the right-hand column:

- **Issue** — cut a finer-grained issue on the repository's major milestone and close the original.
- **Covered** — already landed elsewhere, or belongs to a node still in the plan; nothing to cut.
- **Decide** — needs Jeremy's call before anyone can act.
- **Drop** — the worker's reading is that the item is not viable or not wanted; close with the original.

The default per Jeremy: close the original issue once its finer-grained remainders exist.

---

## Weasel (done this morning)

| Node / issue | Landed | Left out | Now |
|---|---|---|---|
| `weasel-tfm` weasel#736 | #790 | DB suites on net10/net11 (run by the gate since); JasperFx 3.0 pin (in #790); 10.0.0 version bump | closed; weasel#803 (bump + release-10-0 docs page) |
| `weasel-perf` weasel#737 | #791 | FrozenDictionary type maps (no target named); TryFormat params (no target named) | closed; weasel#804, weasel#805 |
| `weasel-core-serializer-tenancy` weasel#742 | #796 | item 3, `ITransactionParticipant` generic as the one contract: no Weasel change; generic shipped in 9.31 | closed; weasel#806 (decision) |

Also open from a Marten worker: weasel#808 (async Hi-Lo `NextLongAsync`), see Marten below.

---

## Marten

### `marten-tfm` marten#5728 — landed as #5849

| Left out | Recommendation |
|---|---|
| Weasel.EntityFrameworkCore pin | **Covered**: pushed into #5849 by the lead (c4556ea27) |
| `docs/support-policy.md` .NET table for Marten 10 | **Issue** (docs, 10.0): one table edit, could ride with the migration guide (#5737) |
| Only CoreTests run locally | **Covered**: `marten-gate` runs Test + TestExtensions + TestMultiHost + test-aot-runtime |

### `marten-npgsql-sync` marten#5729 — landed as #5855

| Left out | Recommendation |
|---|---|
| Fully async RLS applier: sync `Apply`/`Reset` kept for the public sync APIs (`IQuerySession.Connection`, `BeginTransaction()`, sync Serializable factories, sync `Dispose`) | **Decide**: the worker's decision 1b keeps them; either accept that for 10.0 (close) or cut an issue to retire the sync session surface, which is a 10.0-only breaking change |
| Async HiLo: needs Weasel `HiloSequenceBase.NextLongAsync` first (weasel#808), then where Marten assigns ids | **Issue**: one Marten issue blocked on weasel#808, milestone 10.0 or 10.1 depending on whether a Weasel 10.0.0-alpha.2 is in reach |

### `marten-perf` marten#5730 — **nothing landed** (no PR; accepted with all six items left)

| Left out | Recommendation |
|---|---|
| Prepare/MaxAutoPrepare on the daemon command | **Issue**, measurable, small |
| EventTracing `HasListeners` guard: a guard already exists in `SessionOptions.Initialize`, unclear what more is wanted | **Drop** unless Jeremy knows the missing site |
| ProviderGraph frozen | **Issue**, with the ImHashMap rule from Wolverine's CLAUDE.md (do not freeze what mutates) |
| UnitOfWork role walks | **Issue** or **Drop**: needs a profile first; the original named no number |
| ValueTask postprocess | **Issue** or **Drop**: same |
| LISTEN wakeup Channel (`PostgresqlListenWakeup` SemaphoreSlim -> Channel) | **Issue**, small and self-contained |

Suggest one perf epic for 10.x with these as a checklist rather than six issues, unless Jeremy wants
them on the plan as separate nodes.

### `marten-restore-v9-defaults` marten#5762 — landed as #5850

| Left out | Recommendation |
|---|---|
| Extended progression restore is a no-op until the flip lands | **Covered**: #5851 flipped it; verify the restore line now matters (one test) |
| JasperFx side-effect gate default: not a `StoreOptions` setting, flip not landed; needs restore line, test, guide row | **Covered** by jasperfx#1075 (closed, flipped in JasperFx 3.0) plus `marten-restore-v9-defaults` wiring: **Issue** for the Marten side (restore line + test + guide row) |
| Any other 10.0 flip must add its restore line | **Covered**: process note, lives in #5737 |

### `marten-extended-progression-default` marten#5763 — landed as #5851

| Left out | Recommendation |
|---|---|
| Hook the opt-out into `RestoreV9Defaults()` once that helper is on master | **Issue** (tiny): both are on master now; one line plus a test. Could be folded into the side-effect-gate issue above as "finish the restore helper" |

### `marten-exclusive-lock-measure` marten#5764 — landed as #5854 (measurement only)

| Left out | Recommendation |
|---|---|
| Flip/keep decision on `UseExclusiveLockOnConcurrentAppends` (measurement recommends flipping), plus guide entry and restore-helper wiring if flipped | **Decide**: read the numbers in #5854 and say flip or keep; if flip, one issue for the flip + restore line + guide row |

### `marten-always-create-event-objects` marten#5765 — landed as #5852

| Left out | Recommendation |
|---|---|
| Undo through `RestoreV9Defaults`: schema-only objects have no flag to restore | **Decide**: the honest answer is "there is no opt-out, the objects are cheap", and the guide should say so; if Jeremy agrees, close |
| Fold the new migration-guide section into #5737's structure | **Covered** by #5737 |

### `marten-cleanup-flags` marten#5766 — landed as #5853

| Left out | Recommendation |
|---|---|
| Delete `DaemonSettings.SideEffectGateTimeout`: lives in JasperFx (already `[Obsolete]`, ignored) | **Issue** on JasperFx 3.x (delete the obsolete member), then a one-line Marten follow-up |
| Migration-guide listing of the 9.x default flips and the restore helper | **Covered** by #5737 |

### `marten-adopt-storage-lifts` marten#5733 — PR #5857 open (accepted partial, 5 of 8 items)

Landed in #5857 (+150/-369, one commit per item): the OTel base (one "Marten" `ActivitySource` instead of
two), `MartenActivator` on JasperFx's `StoreActivator` (keeps the global lock, per-database failure mode,
`CreateDatabases`, the rolling-partition pass, and building every database at startup), the generic
`ITransactionParticipant` (source compatible, binary break for Marten 9 implementers), the dead
`Services.VersionTracker` deleted, and the storage helpers Marten had copies of (`StorageCastingSelector`,
`QueuedSqlOperation`, `DirtyTrackingSweep`). Four behaviour changes are listed in the PR for the migration
guide (#5737): seeders and the partition pass skip a database that failed to migrate under
`ContinueOnFailures`; a cancelled startup is not logged as a failed migration; one change tracker per
document stored twice in a unit of work; `OpenTelemetryOptions` is now the generic base.

| Left out | Recommendation |
|---|---|
| WC serializer base: `Weasel.Core.SystemTextJsonSerializer` has no virtual members and one options set; Marten has four option sets, skips the jsonb version byte, binds jsonb bytes on `NpgsqlParameter`, and differs in defaults (casing, nulls). Deriving would hide nearly every member with `new` | **Decide**: either Weasel grows virtual members (a 10.x additive change) and Marten derives in 10.1, or Marten keeps a non-deriving serializer and the item is dropped. The worker's table in #5857 is the evidence |
| `MasterTableTenancyBase`: a behavioural rewrite of the 597-line `MasterTableTenancy` (disabled tenant throws vs base returns null; control table migrated through Weasel's pipeline; sync `GetTenant`, `FindDatabase(DatabaseId)`, `ITenancy` surface; signature collisions with the base's token overloads) | **Issue** (10.x, own node, proved by MultiTenancyTests), after the Weasel eviction gap Polecat found is closed; the two stores should adopt the same base in the same shape |
| Closed-shape family: Weasel 10.0.0-alpha.1's tracking-mode bases and nine leaves are `internal`, built only through `ClosedShapeDocumentProviderFactory` | **Issue on Weasel** first (public bases, 10.x additive), then one adoption issue per store; Polecat and Fisher left the same item for the same reason |
| Storage helpers not adopted: `StorageVersionTracker` (Weasel replaces on an id-type mismatch where Marten throws `DocumentIdTypeMismatchException`; no `ByType` for the #4947 nested-tenant aliasing) and `OperationBatchExecutor` (Marten's loop interleaves session logging, retries and exception transforms; Fisher kept its loop for the same reason) | **Decide**: either Weasel's helpers grow the throw-on-mismatch option, `ByType`, and a logging/transform hook (three small additive Weasel issues), or the stores keep their own copies and these two items are dropped everywhere |

Also deliberately not adopted and not worth an issue: `StorageChangeSet` (Marten's `IChangeSet` is public API),
`ConnectionClosingDataReader` (a SqlClient workaround), `ForeignKeyOrdering` (Marten uses JasperFx's sort).

---

## Polecat

### `polecat-bytes-streaming` polecat#801 — landed as #947

| Left out | Recommendation |
|---|---|
| `GetStream`/`GetSqlBytes` reads: SqlClient / SQL Server 2025 do not support them on native json (probed) | **Drop**, with the probe result recorded on the issue |
| UTF-8 byte parameters against native json: rejected by SQL Server (probed) | **Drop**, same |
| `SerializeAsyncEnumerable` for `StreamMany`: needs a row-streaming `IQueryable` reader Polecat lacks | **Issue** (6.x, not 6.0): a real feature |

### `polecat-append-reflection` polecat#802 — landed as #948

| Left out | Recommendation |
|---|---|
| Memoizing the join selector `Compile()`: selectors capture per-query values, caching by expression is unsafe | **Drop**, the worker's reasoning is sound |
| Cached templates cover the event insert only, not stream-row or tag SQL | **Issue** (6.x perf), measurable |

### `polecat-sqlserver-2025` polecat#804 — landed as #951

| Left out | Recommendation |
|---|---|
| `VECTOR_SEARCH` ANN + vector index: SQL Server 2025 only offers DiskANN under PREVIEW_FEATURES, >=100 rows, table read-only | **Drop** for 6.0; revisit when SQL Server ships it GA (issue on a "later" milestone if Jeremy wants the reminder) |
| `JSON_CONTAINS`: no LINQ shape emits it | **Decide**: which LINQ shapes should map to it, or drop |
| `CREATE JSON INDEX`: already modeled via Weasel `JsonIndexDefinition` (#685) | **Covered**; confirm and close |

### `polecat-adopt-storage-lifts` polecat#807 — PR #953 open (not yet merged)

| Left out | Recommendation |
|---|---|
| Closed-shape family onto Weasel.Storage's public `ClosedShapeDocumentStorage`, then a DirtyTracking flavor, a dirty-tracked session mode and the ChangeTracker sweep; reverses CLAUDE.md's "no dirty tracking" | **Decide**, then **Issue**: this is a 6.x feature decision (dirty tracking in Polecat), not a lift |
| `MasterTableTenancyBase`: blocked on Weasel. `BuildDatabasesAsync` is non-virtual and never evicts, `EvictAsync` is private; adopting it brings back #871/#849 and merges disabled into unknown (#655) | **Issue on Weasel** (eviction in `BuildDatabasesAsync` or a protected evict hook), then a Polecat follow-up. Marten will hit the same |
| Batch executor: blocked on Weasel. `SkipNoDataReturned` walk has no drain (#273 E2b), cannot see `NoDataReturnedCall` through adapters, no surplus-result-set guard (#831) | **Issue on Weasel** (drain + guard), then Polecat and Fisher follow-ups. Fisher left the same executor half-adopted |

### `polecat-union-linq` polecat#808 — landed as #950

| Left out | Recommendation |
|---|---|
| Bobcat specs for union events/documents: blocked until a net11 WolverineFx.Bobcat on JasperFx 3 exists (wolverine#5134) | **Covered** by wolverine#5134 and the Wolverine 7 track; one Polecat issue to add the specs afterwards, or fold into the Wolverine consume node |

### `polecat-datasource-otel-docs` polecat#810 — PR #956 open, node still `partial` (not yet accepted)

| Left out | Recommendation |
|---|---|
| A literal `DbDataSource` overload: Microsoft.Data.SqlClient 7.1.1 has no public `SqlDataSource`, only the connection string is shared | **Drop** with the reason on the issue; revisit if SqlClient ships `SqlDataSource` |

### `migration-guide-polecat` polecat#811 — PR #955 open

| Left out | Recommendation |
|---|---|
| Aspire/`DbDataSource` guidance: placeholder until `polecat-datasource-otel-docs` lands | **Covered**: #956 is open; the guide needs one pass after it merges, same as Fisher's |

---

## Fisher

### `p0-tooling-fisher` fisher#459 — landed as #531

| Left out | Recommendation |
|---|---|
| "Version 1.21.1 -> 1.21.2": stale, `<Version>` was already 1.29.0 | **Drop**; close |

### `fisher-tfm` fisher#460 — landed as #532

| Left out | Recommendation |
|---|---|
| Weasel.* pins to 10.0.0-alpha.1 | **Covered**: pushed by the lead (328457afb) |

### `fisher-asynclocal-serializer-guid` fisher#461 — landed as #533

| Left out | Recommendation |
|---|---|
| Event row reader `GetStream` reads: reverted, adds statements and breaks `fetching_many_for_writing` count | **Drop**, measured regression |
| Guid `TryParse` on text ids in row readers | **Issue** (2.x perf, small) or **Drop** without a number |
| `busy_timeout` in code: intent unclear | **Decide**: Jeremy knows what was meant |

### `fisher-writer-queue` fisher#463 — landed as #535 (audit, docs only)

| Left out | Recommendation |
|---|---|
| `Channel<T>` single-writer queue vs Polly-absorbed `BEGIN IMMEDIATE` races: benchmark and decision; changes per-session failure and enlisted-session semantics | **Decide**: this is the whole issue; either commission the benchmark as a 2.x issue or close as "Polly stays" |

### `fisher-adopt-storage-lifts` fisher#465 — landed as #538

| Left out | Recommendation |
|---|---|
| Closed-shape document storage family: Weasel's leaves are internal, built only through `ClosedShapeDocumentProviderFactory`; Fisher's `UndeleteForId`/`RestoreForId`, the `IFisherDocumentStorage` surface (11 call sites), `MappedVersionFor` and `SubClassFisherStorage` wrapping must move onto an `IClosedShapeStorageRules` implementation | **Issue** (2.x), as the worker said; shares the Weasel question with Polecat and Marten |
| Batch executor only partly adopted: session `ExecuteBatchAsync` keeps its own loop for per-command logging; daemon progression uses `ExecuteEachAsync` | **Issue on Weasel** (a logging hook on `OperationBatchExecutor`) or **Drop** (Fisher keeps its loop); same decision as Polecat's |

### `fisher-union-linq` fisher#466 — landed as #536

| Left out | Recommendation |
|---|---|
| Bobcat specs for union-typed events/members (person ruled xUnit now; Fisher has no Bobcat spec project) | **Covered** by the ruling; close |

### `fisher-aspire-hosting` fisher#468 — landed as #541

| Left out | Recommendation |
|---|---|
| Pack target / publish workflow wiring for Fisher.Aspire.Hosting | **Issue** (2.0, blocking): without it the package never ships with the alpha |
| Docs claims unverified against CommunityToolkit SQLite output | **Issue** (docs, 2.0) or fold into the above |
| net11.0 test leg and docs build not run | **Covered** by `fisher-gate` |

### `migration-guide-fisher` fisher#469 — landed as #540

| Left out | Recommendation |
|---|---|
| Written before #536, #537, #538, #541 landed; still says those moves are pending | **Issue** (docs, 2.0): one pass before `fisher-publish` |
| `GateSideEffectsBehindPriorVersion` default: schema effect and opt-out unmeasured | **Covered** by jasperfx#1075 (closed) and the Fisher default-flip node still in the plan |

### `fisher-adopt-exceptions` fisher#530 — PR #544 open

| Left out | Recommendation |
|---|---|
| `StreamLockedException` stays: JasperFx.Events 3.0.0 lacks `StreamIds`; blocked on jasperfx#1172, then delete Fisher's subclass | **Covered** by jasperfx#1172 (open); one Fisher follow-up issue once it ships in a JasperFx 3.0.x |

---

## Cross-cutting: two Weasel gaps three stores hit

1. **`MasterTableTenancyBase` never evicts** (`BuildDatabasesAsync` non-virtual, `EvictAsync` private; disabled merges into unknown). Polecat refused to adopt it for that reason; Marten's lift is in flight and will meet it; Fisher's tenancy is per-file and unaffected.
2. **`OperationBatchExecutor` has no drain for the `SkipNoDataReturned` walk, no surplus-result-set guard, and no per-command logging hook.** Polecat refused it; Fisher adopted it halfway; Marten's lift will meet it.

Both deserve Weasel 10.x issues before any store is asked again. Jeremy's earlier rule applies: no breaking API in Weasel 10 for these, additive hooks only.

## Decisions applied 2026-11-10 (Jeremy)

| Original | Decision | Result |
|---|---|---|
| marten#5729 | delete the synchronous session surface in 10.0; sync LINQ operators throw `NotSupportedException`; loud guide entry | marten#5861 (sync surface), marten#5862 (async HiLo, blocked on weasel#808); #5729 closed |
| marten#5764 | flip `UseExclusiveLockOnConcurrentAppends` to true | marten#5863 (flip + restore line + guide row); #5764 closed |
| marten#5765 | no opt-out, the objects are cheap | closed |
| polecat#804 | drop VECTOR_SEARCH and JSON_CONTAINS | closed, reasons recorded |
| polecat#807 | dirty tracking only if Weasel's closed shapes give it almost for free, else skip | polecat#959 (closed-shape adoption, that rule stated); weasel#809 (tenancy eviction), weasel#810 (batch executor drain/guard/hook), weasel#811 (public closed-shape bases); #807 stays open until PR #953 merges |
| fisher#461 | drop `busy_timeout`; GetStream read already reverted | fisher#546 (Guid TryParse on text ids); #461 closed |
| fisher#463 | commission the `Channel<T>` benchmark | fisher#547; #463 closed |
| polecat#953, fisher#544 | conflicts with main resolved by separate sessions (Opus for Polecat); Jeremy merges | in flight |

Still open for Jeremy from the "Decide" column: marten#5733's serializer base and the version-tracker/executor helpers (now framed by weasel#810), and whether the Marten follow-ups go into the Stoat plan.

## Counts

28 accepted or pending partials: Weasel 3 (done), Marten 9, Polecat 7, Fisher 9.
Left-out items: 59. Recommended: Issue 24, Covered 17, Drop 9, Decide 9.
