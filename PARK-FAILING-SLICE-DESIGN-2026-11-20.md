# Park the failing slice: design (marten#6003 under #6002, polecat#1053, Fisher 2.0)

2026-11-20. Design note only: nothing merged, no PRs, no GitHub comments.

Read on origin: JasperFx `671da122` (3.9.0), Marten `c7c93e702` (10.0.0-alpha.6), Polecat `2f9b777`
(6.0.0-alpha.8), Fisher `0fa141b` (2.0.0-alpha.6, backfill reverted), Wolverine `origin/main`. Line numbers
are from those commits. Backfill (#5632 / fisher#643) is on hold and is not designed here; only its hand-back
lesson is used.

## 0. The short version

- Parking is a third answer to an apply error, next to skip and pause. When the slice for identity X fails,
  the batch drops X's slice, writes a parked row for X **inside the same batch** that moves progression, and
  the shard goes on. Later batches drop X's slices while X is parked. X's document stays at the last good
  state.
- The hand-back already exists. jasperfx#1201's per-identity rebuild (`RebuildIdentityAsync`) binds to the
  next batch the shard builds, re-folds the identity up to that batch's ceiling, takes the identity out of the
  page, and commits with the shard's progression. Its `InSameBatch` callback is where the parked row is
  deleted, and `OnCommitted` is where the in-memory parked set drops X. So replay is "a per-identity rebuild
  that also unparks". jasperfx#1000 (the in-agent backfill hook) is closed and not needed.
- Single-stream replay is #1201 unchanged. Multi-stream replay needs one new piece: a fold that starts from
  the stored (frozen) document at the parked row's `resume_after` over identity X's events since.
- Finding "identity X's events" is the real problem for multi-stream (section 10, added after Jeremy's review).
  Each multi-stream projection is classified at startup: exact by stream or DCB tag (A), exact through an
  opt-in slice index the daemon writes (B), or scan-only (C). A and B park and rebuild one identity; C pauses by
  default and can only rebuild one identity through an explicit full scan.
- Zero cost when nothing is parked: one indexed read per shard start, and a null check per batch.
- Default (#5812 item 15): park for identity-sliced async projections, pause where parking can't apply, skip
  only by explicit choice. The flip goes in each store's options (Marten 10 / Polecat 6 / Fisher 2) with a
  `RestoreVxDefaults()` entry, so JasperFx 3.10 stays additive.

## 1. How a failure becomes a park

### 1.1 Where failures surface today (evidence)

- Apply errors are wrapped per event as `ApplyEventException` by the generated evolvers
  (`JasperFxAggregationProjectionBase.cs:326, 381, 439`, `JasperFxAggregationProjectionBase.Runtime.cs:32, 57`).
  The exception carries the event (`ApplyEventException.cs:11-17`) but **not the slice identity**, which for a
  multi-stream projection is not the event's stream.
- They are thrown out of `AggregationRunner.ApplyChangesAsync` at `Projection.DetermineActionAsync`
  (`AggregationRunner.cs:411-412`) or the delete short-circuit (`:363-409`), collected by the slice block
  (`:118-156`) and rethrown after all slices ran (`:182-189`).
- `GroupedProjectionExecution.executeRangeAsync` picks skip or fail (`GroupedProjectionExecution.cs:254-259`).
  Skip is `buildBatchWithSkipping` (`:413-445`): it removes the event from the range, writes a
  `DeadLetterEvent` through `RecordDeadLetterEventAsync`, re-slices and **rebuilds the whole batch**. A systemic
  database failure is never skipped (`:425`, jasperfx#1029). Fail reports a critical failure and the shard
  pauses (`:319-330`).
- Dead letters are written out of band through a daemon block (`JasperFxAsyncDaemon.cs:1696-1699`), not in the
  projection batch. That is fine for a record. It is not fine for a park, which has to commit with the
  progression it explains.
- Serialization failures happen earlier, in the store's loader: Marten `EventLoader.cs:304-317` and `:511-523`
  dead-letter and skip when `SkipSerializationErrors`, else throw. `EventDeserializationFailureException` knows
  only the sequence and type alias (`EventDeserializationFailureException.cs:66-73`: stream id, key and tenant
  are all null), even though the row has them.
- Unknown event types (`SkipUnknownEvents`) are skipped in the same loader (`EventLoader.cs:292-303`).
- Defaults: `ProjectionGraph.Errors` is skip/skip/skip in continuous mode (`ProjectionGraph.cs:83-88`); rebuild
  errors default to off (`:40`). Marten maps them in `DocumentStore.EventStore.cs:188-192, 755-763`.

### 1.2 The new decision point (JasperFx.Events)

Park inside the runner, not by rebuilding the batch. `AggregationRunner.ApplyChangesAsync` knows `slice.Id` and
`slice.TenantId`, and nothing has been written for the slice when `DetermineActionAsync` throws (storage writes
come after it, `:463-494`). So:

1. In `ApplyChangesAsync`, catch `ApplyEventException` around the delete short-circuit and
   `DetermineActionAsync` **only when** the range's error action is `Park`, the batch is `Individual`, the mode is
   `Continuous`, and the store supports parking. Not transient (already rethrown before wrapping), not
   systemic (`ProjectionExceptions.IsSystemicDatabaseFailure`): those keep today's path.
2. On catch: add a `PendingPark(tenantId, id, firstFailingSeq = e.Event.Sequence, resumeAfter = range.SequenceFloor,
   failure)` to a per-build list, call `removeFromCache` for X (pending, per #4730), record
   `ActionType.Nothing` on the slice, and return. No batch rebuild, which is cheaper than today's skip loop.
3. After the slices finish (`AggregationRunner.cs:172`), the runner checks the cap (section 5), then calls
   `batch.ParkIdentity(...)` for each pending park, so the row rides the batch the progression rides.
4. In `ApplyPendingCacheUpdates` (`:224-253`, called only after commit), promote the pending parks into the
   runner's parked set, next to `completeBoundIdentityRebuilds()`. A build that never commits drops its pending
   parks the same way it drops its cache mutations (`:73-75`).

Why `resume_after = range.SequenceFloor`: every event of X at or below the floor was committed by earlier
batches, and this batch drops X's whole slice, so X's document is exactly "all of X's events up to the floor".
That is the invariant replay builds on.

Side-effect exceptions (`processPossibleSideEffects`, `:879`) are not parked in v1: by then the batch may hold
messages for the slice. They keep skip/pause.

### 1.3 Which errors park, which fall back

| Failure | Single-stream (async) | Multi-stream by identity (async) | Event / flat-table / subscription | Composite member |
|---|---|---|---|---|
| `ApplyEventException` (user code, incl. `InvalidEventToStartAggregateException`) | park | park the failing identity only, **if the projection is class A or B (section 10)**; class C falls back | fallback | fallback (pause the composite) |
| Serialization failure | park the row's stream | fallback (slicer needs the body) | fallback | fallback |
| Unknown event type | skip, as today (`SkipUnknownEvents` stays true) | same | same | same |
| Systemic DB failure / transient | pause / retry, as today | same | same | same |
| Exception from side effects or enrichment | fallback | fallback | fallback | fallback |

"Fallback" is the projection's configured fallback: pause by default (section 7), skip if the user chose skip.

### 1.4 Serialization failures for single-stream

- JasperFx: add `init` properties `StreamId`, `StreamKey`, `TenantId` to `EventDeserializationFailureException`
  (additive; the explicit `IEventFailureContext` members at `:69-73` return them instead of null).
- Add `EventRequest.ParksUnreadableEvents` (set by the agent when its projection is a single-stream aggregation
  and the action is `Park`) and `EventPage.Unreadable` (a list of `UnreadableEvent(Sequence, StreamId,
  StreamKey, TenantId, EventTypeName, Exception)`).
- Stores: the loaders read stream id/key and tenant from the row before resolving the body and fill the
  exception. When the request parks, they append to `page.Unreadable` instead of throwing or dead-lettering, and
  count it as skipped for `CalculateCeiling` (as `EventLoader.cs:325` does).
- The runner turns each unreadable event into a park: identity from a stub `IEvent` through
  `IEvent.CreateAggregateIdentitySource<TId>()` (`IEvent.cs:228`, the same function `ByStream` slices with,
  `Grouping/ByStream.cs:10`), category `EventSerialization`, and drops the stream's slice from the page.
- Multi-stream: the request does not ask for parking, so the loader keeps today's skip-or-fail per the
  fallback.

### 1.5 Skipping later events for a parked identity

The filter runs in `AggregationRunner.BuildBatchAsync`, **after** `bindIdentityRebuildsAsync` (`:158-164`) and
before the slice loop (`:166`):

```csharp
var parked = _parked;                 // null until the first park this runner ever sees
if (parked is { Count: > 0 }) dropParkedSlices(range, parked);   // group.Slices.Remove(id) per tenant group
```

- It must be at build time, not at grouping. Grouping runs ahead of building (`GroupedProjectionExecution.cs:27-29`
  pushes grouping upstream of the execution block), so a page grouped before an unpark commits would otherwise
  lose X's events. Building and committing are one at a time per shard (`Block<T>` defaults to one reader,
  `JasperFx/Blocks/Block.cs:30`), which is the same guarantee #1201 relies on
  (`AggregationRunner.IdentityRebuild.cs:8-15`).
- It must be after binding: a replay that fails leaves "the identity exactly as it was, page and all"
  (`AggregationRunner.IdentityRebuild.cs:193-209`), and then the filter drops X's page slices because X is still
  parked.
- The parked set is `ImHashMap<(string TenantId, TId Id), ParkedEntry>` per runner (house rule for hot lookups),
  swapped on park/unpark. Loaded at start (below). With nothing parked it is null: one field read per batch.
- Dropped slices are counted as "held" in a metric, and progression moves past them as usual.

### 1.6 Loading the parked set at start

`JasperFxAsyncDaemon` builds the start request after reading position (`JasperFxAsyncDaemon.cs:430-454`). Add one
call there, for continuous starts of identity-sliced shards when the store supports parking:
`Database.LoadParkedIdentitiesAsync(agent.Name, token)` and pass the rows on `SubscriptionExecutionRequest`.
One indexed read per shard start; an empty table answers immediately. The agent hands them to the execution,
which seeds the runner's set. Every (re)start re-reads, so a shard that moves nodes under Wolverine-managed
distribution picks up parks the previous node wrote.

## 2. The parked record and the per-store table

### 2.1 JasperFx type

```csharp
public sealed record ParkedIdentity
{
    public required string ProjectionName { get; init; }     // ShardName.Name
    public uint ProjectionVersion { get; init; } = 1;         // ShardName.Version (blue/green)
    public required string ShardKey { get; init; }            // "All" today; a slice range after #6005
    public required string TenantId { get; init; }           // the slice's tenant, never null
    public required object Identity { get; init; }           // native: Guid, string, int, long, or the strong-typed id
    public required string IdentityText { get; init; }        // canonical text of the unwrapped value
    public required string IdentityType { get; init; }        // guid | string | int | long
    public long FirstFailingSequence { get; init; }
    public long ResumeAfter { get; init; }                    // the document holds every event of X up to here
    public ShardFailureCategory Category { get; init; }       // ApplyEvent | EventSerialization
    public string? ExceptionType { get; init; }
    public string? ExceptionMessage { get; init; }
    public string? EventTypeName { get; init; }
    public Guid? EventId { get; init; }
    public string? FailingStream { get; init; }               // the failing event's stream (differs from Identity for multi-stream)
    public DateTimeOffset ParkedAt { get; init; }
    public int ReplayAttempts { get; init; }
    public DateTimeOffset? LastAttemptAt { get; init; }
    public string? LastAttemptError { get; init; }
    public ParkedAction? RequestedAction { get; init; }       // Replay | Discard, set by an operator from anywhere
    public DateTimeOffset? RequestedAt { get; init; }
}
```

Identity in its native type: strong-typed ids are unwrapped with `StrongTypedIdResolver` for storage and wrapped
again on read, as Marten's `projectedIdentityFor` does (`DocumentStore.IdentityRebuild.cs:94-102`) and the
re-fold loader does (`IdentityRebuildEventLoader.cs:204-217`). That code moves to JasperFx.Events
(`ParkedIdentityText.Format/Parse`) so all three stores share it. Guid as `"D"`, numbers with the invariant
culture (house rule since GH-1248).

Natural keys: a natural-key aggregate is still sliced by its stream, so it parks by stream id. Showing the
natural key in the list is natural-key work (10.1) and is left out.

The dead-letter row has no version (`DeadLetterEvent.cs:24-25` takes `Name` and `ShardKey` only); the parked
row needs one, because V1 and V2 of a projection run side by side under blue/green and park independently.

### 2.2 Tables

| Store | Table | Created | Key |
|---|---|---|---|
| Marten | `mt_parked_identities` | always, beside `mt_event_range_marks` (`EventGraph.FeatureSchema.cs:98-105`) | `(projection_name, projection_version, shard_key, tenant_id, identity)` |
| Polecat | `pc_parked_identities` | `Events.EnableParkedIdentities`, on in 6.0, off under `RestoreV5Defaults()` (the pattern at `EventStoreFeatureSchema.cs:54-74`) | same, sized with `eventGraph.KeyText(n)` to stay under SQL Server's 900-byte clustered key |
| Fisher | `fi_parked_identities` | always, beside the dead-letter and range-mark tables (`Events/Schema/EventStoreFeatureSchema.cs:36-43`) | same |

Marten creates it unconditionally for the reason written on `EventProgressionTable.cs:40-60` (#5309, #5765):
a shape that depends on options makes two stores over one schema drop each other's columns. polecat#1053 says
"created only when used"; Polecat's own 6.0 rule for new event tables is an on-by-default flag, and I'd follow
that (decision 6).

Columns besides the key: `identity_type`, `first_failing_seq`, `resume_after`, `failure_category varchar(50)`
(enum name, as `EventProgressionTable.cs:90-99` does), `exception_type`, `exception_message`, `event_type`,
`event_id`, `failing_stream`, `parked_at` (default transaction timestamp), `replay_attempts`,
`last_attempt_at`, `last_attempt_error`, `requested_action`, `requested_at`. No copy of the event: it is still
in the event table.

Cleanup duties, next to the existing ones:

- Rebuild teardown deletes the projection's parked rows where it deletes its dead letters
  (Marten `DocumentStore.EventStore.cs:471-472`; Polecat `DocumentStore.EventStore.cs:931-941`).
- Rewind deletes the shard's rows with `first_failing_seq >= floor` beside the dead-letter delete
  (Marten `DocumentStore.EventStore.cs:259-275`). Rows below the floor stay: those identities are still frozen.
- Tenant removal deletes the tenant's rows (Marten `PerTenantPartitionedCleanup.cs:327` does it for range marks).
- Ejecting a retired projection version (CritterWatch `eject_retired_projection_version`) deletes that version's rows.
- Projection floors and range marks survive teardown on purpose; parked rows do not, because a rebuild re-folds
  every identity.

## 3. Replay and the hand-back

### 3.1 Single-stream: #1201 with two callbacks

```csharp
var request = new IdentityRebuildRequest(tenantId, identity)
{
    InSameBatch = batch => { batch.UnparkIdentity(key); return ValueTask.CompletedTask; },  // delete the row
    OnCommitted = () => runner.DropParked(tenantId, id)                                     // in-memory set
};
```

What #1201 already guarantees, with evidence:

- The request binds to the next batch built (`AggregationRunner.cs:158-164`), re-folds from nothing over the
  stream up to that batch's ceiling C, through the projection's own write path with side effects off
  (`AggregationRunner.IdentityRebuild.cs:336-389`), and removes the identity from the page so no event is applied
  twice (`:233-238`).
- `InSameBatch` runs after the re-fold succeeded and before commit (`IdentityRebuild.cs:16-21`,
  `AggregationRunner.IdentityRebuild.cs:211-229`), so the row delete commits with the document and the
  progression, or not at all.
- `OnCommitted` runs after commit and before the next batch is built (`IdentityRebuildTicket.cs:41-54`, called
  from `ApplyPendingCacheUpdates` at `AggregationRunner.cs:238-240`). The next batch therefore sees X unparked and
  applies its events above C on top of the re-fold.
- A long stream is pre-folded off the loop to the committed position (`AggregationRunner.IdentityRebuild.cs:391-438`).
- An idle shard carries the request on an empty page `(C, C]` (`SubscriptionAgent.cs:1149-1163`).
- A failing re-fold faults the request and the shard carries on (`AggregationRunner.IdentityRebuild.cs:193-209`);
  a failing batch faults every bound request (`GroupedProjectionExecution.cs:326-327`).
- A stopping shard refuses every request (`AggregationRunner.IdentityRebuild.cs:118-134`).

Two changes to #1201:

1. `IdentityRebuildEventRequest` gets its own `SkipSerializationErrors` (default false). Marten's re-fold
   loader reads the store's continuous options today (`IdentityRebuildEventLoader.cs:69, 113`), so under the old
   defaults a replay would silently skip the unreadable event it is meant to repair.
2. A per-identity rebuild of a parked identity always unparks on success, whoever asked: `RebuildSingleStreamAsync`
   through the daemon (`DocumentStore.IdentityRebuild.cs:55-79`), late-event recovery
   (`LateEventRecovery.cs:279-295`), or a replay. The runner adds the unpark itself when the identity is in its
   set, so callers can't forget it.

Why a full re-fold instead of "from the first failing sequence": it reuses code that is already tested for
no-loss/no-double under appends (`IdentityRebuildCompliance.cs:333-362`), and it repairs a document even if
something else touched it. The cost is bounded by the pre-fold. The resume fold below works for single-stream
too, so this is a choice, not a constraint (decision 2).

### 3.2 Multi-stream: the resume fold

#1201 refuses anything that is not single-stream (`IdentityRebuild.cs:41-42`,
`AggregationRunner.IdentityRebuild.cs:31`). For a multi-stream identity, the events that touch X can only be
found by running the slicer, so replay starts from the frozen document instead of from nothing:

1. Off the loop (like `prefoldAsync`): load the stored document of X, then load X's candidate events over
   `(resume_after, M]` (M = committed position at submit) through the projection's identity source (section
   10.2: by stream, by tag, or from the slice index), run the slicer over them, keep X's slice, and fold it.
   Keep `(snapshot, M)`.
2. In the bound batch (floor F, ceiling C): fold `(M, F]` the same way (usually empty, since F is the previous
   batch's ceiling), then take X's slice from the page itself rather than reloading it, fold it, remove it from
   the page, write the document, unpark in the same batch.

Same invariants as #1201: one batch writes the document, the unpark and the progression; later batches apply
only events above C. With an exact identity source the cost is proportional to X's own events since the park.
A class C projection has no such source, which is why it does not park (section 10). Implemented as a sibling
of #1201's re-fold in `AggregationRunner.IdentityRebuild.cs` (a `ResumeFrom` on the request), not a new
mechanism.

### 3.3 The cases the brief asks about

- **While the shard advances.** Covered by binding to the shard's own batch: nothing writes X except the shard's
  sequential batches. This is also why replay does not have Fisher's backfill race (live batch loads before its
  transaction, a backfill page lands in between, `fisher-643-BACKFILL-DECISIONS.md` "Still open"): replay never
  writes outside the shard's batch.
- **Wolverine-managed distribution.** The replay must run where the shard runs (#1201 refuses with
  `ShardNotRunningHere`, `JasperFxAsyncDaemon.cs:1320-1346`; late-event recovery leaves it "for the node that
  does", `LateEventRecovery.cs:266-274`). So operator requests are durable: `requested_action` on the row. The
  agent polls for requests on its heartbeat (`SubscriptionAgent.cs:917-929`) **only when its parked set is not
  empty**, and turns each into a bound request. Any node, the CLI or CritterWatch can request; whichever node owns
  the shard does it. The in-process `IProjectionDaemon` verbs are the fast path on the owning node.
- **Node restart mid-replay.** Before commit: nothing committed, the row (and its request) is still there, the
  next owner loads it at start and retries. After commit: row gone, document and progression moved together.
  Requests bound when the shard stops are refused (`ShardStopped`); a durable request just waits.
- **Re-park after replay.** If X fails again on a later event, it parks again with a new row and a new
  `resume_after`. A stale request for the old row finds nothing to do at bind time and completes as a no-op.
- **Inline and Live.** Parking is only in the async daemon. Inline errors still throw to `SaveChanges`.
  `FetchLatest` of a parked async aggregate folds forward from the stored document and hits the same poison
  event, so the caller sees the error; parking does not change that. A projection registered Inline never parks.

## 4. Verbs: discard, list, replay one/all/oldest N

### 4.1 Discard

Discard is "accept the loss", and it must not lose more than skip would have. Releasing X as-is would drop every
event since the park, not one. So discard is a replay with skip semantics: the re-fold drops each event that
still fails (`ApplyEventException`, or unreadable with `SkipSerializationErrors = true` on the request), writes
the `DeadLetterEvent` that skip writes today for each, and unparks. Implemented as `SkipFailingEvents` on
`IdentityRebuildRequest`: the fold retries without the failing event, the way `buildBatchWithSkipping` does
(`GroupedProjectionExecution.cs:417-442`). The dead letters go out through the existing block, which is fine:
they are records, and the unpark is what has to be atomic.

### 4.2 API

On `IProjectionDaemon` (default members throwing `NotSupportedException`, like `RebuildIdentityAsync` at
`IProjectionDaemon.cs:317-319`), running in this daemon:

```csharp
Task<IReadOnlyList<ParkedIdentity>> FetchParkedIdentitiesAsync(string projectionName, string? tenantId, CancellationToken token);
Task<ParkedReplayResult> ReplayParkedIdentityAsync(string projectionName, string? tenantId, object identity, CancellationToken token);
Task<IReadOnlyList<ParkedReplayResult>> ReplayParkedIdentitiesAsync(string projectionName, string? tenantId, ParkedSelection selection, CancellationToken token);  // ParkedSelection.All / .Oldest(n)
Task<ParkedReplayResult> DiscardParkedIdentityAsync(string projectionName, string? tenantId, object identity, CancellationToken token);
```

`ParkedReplayResult(Identity, Outcome: Replayed | Discarded | FailedAgain | NotParked, BoundCeiling, Exception?)`.
A failed replay leaves the row, bumps `replay_attempts`, and writes `last_attempt_at/error` out of band (best
effort: losing it loses a counter, not data).

"All" and "oldest N" bind at most `ParkedReplayBatchSize` (default 10) identities per shard batch, so one
batch never carries a hundred re-folds. Oldest is by `parked_at`.

On `IEventDatabase` (store-level, works from any process, default members return empty):

```csharp
Task<IReadOnlyList<ParkedIdentity>> FetchParkedIdentitiesAsync(ParkedIdentityQuery query, CancellationToken token);
Task<IReadOnlyList<ParkedShardCount>> FetchParkedCountsAsync(string? tenantId, CancellationToken token);
Task<int> RequestParkedActionAsync(ParkedActionRequest request, CancellationToken token);  // sets requested_action on matching rows
// daemon-internal
Task<IReadOnlyList<ParkedIdentity>> LoadParkedIdentitiesAsync(ShardName shard, CancellationToken token);
Task<IReadOnlyList<ParkedIdentity>> LoadRequestedParkedActionsAsync(ShardName shard, CancellationToken token);
```

On `IProjectionBatch`: `ParkIdentity(ParkedIdentity)` and `UnparkIdentity(ParkedIdentityKey)`, default members
throwing. On `IEventStore`: `bool SupportsParkedIdentities => false`. All default members, so the
`AbstractInterfaceMemberRatchetTests` baseline (`EventStoreTests/ContractGrowth/abstract-interface-members.txt`)
does not grow.

### 4.3 Command line

A `parked` action on the existing `projections` command, handled by a `ParkedIdentityController` the way the
`floor` action is (`CommandLine/ProjectionInput.cs:22-65`, `ProjectionController.cs:22-26`):

```
projections parked [--projection Trip] [--tenant t1] [--database db]        # list with errors
projections parked --projection Trip --replay <identity>
projections parked --projection Trip --replay --all | --oldest 5
projections parked --projection Trip --discard <identity> [--yes]
projections parked ... --wait 60s                                            # wait for the rows to go
```

The CLI writes durable requests. If the shard is not live anywhere (`IdentityRebuildGuard.IsLive`,
`IdentityRebuild.cs:173-183`), it says the request runs when the shard next starts. No offline replay in v1
(decision 7).

### 4.4 CritterWatch contract (list only)

- `ShardState.ParkedCount` (new, like `SkippedEventsCount` at `ShardState.cs:189`) on every published state, and
  `parked_count` in extended progression for polling a node that is down.
- `ShardAction.Parked` / `Unparked` published when the set changes (additive enum values).
- `ShardFailureCategory.ParkedLimitReached` for a shard paused at the cap.
- Query: `IEventDatabase.FetchParkedIdentitiesAsync` / `FetchParkedCountsAsync` (fields of section 2.1).
- Commands: replay one, replay all, replay oldest N, discard one, each a `RequestParkedActionAsync`; the result
  is observed as the row disappearing or `last_attempt_error` changing.
- Discard writes ordinary dead letters, so the existing DLQ views show them.
- Metrics names (section 5).
- Nice to have: open the projection stepper on a parked identity's stream from `resume_after`.

## 5. Guard rails

- **Cap per shard: default 1,000** (`Projections.Errors.MaxParkedIdentitiesPerShard`), per tenant shard under
  partitioned events. When a park would pass it, the batch does not commit: the shard pauses with
  `ParkedLimitReached`, existing parks stay. Restarting hits the same event and pauses again until someone
  replays, discards or raises the cap. 1,000 is about Axon's 1,024, small enough that the set and the
  replay-all stay cheap, and large enough that a bad import of a few hundred streams doesn't stop the projection.
- **Systemic-failure trip (recommend):** if one batch would park more than half of its identities and at least
  20, pause instead. A projection bug on a new event type fails every slice that sees it; this pauses on the first
  batch instead of parking 1,000 identities over a few batches.
- **Metrics** on the shard's meter (`SubscriptionMetrics.cs:41` is where `skipped` lives): counters `parked`,
  `unparked` (tag `outcome`), `parked.held_events`, and an observable gauge `parked.current`.
- **Health:** Marten's `AsyncDaemonHealthCheck` (`Marten.AspNetCore/Daemon/AsyncDaemonHealthCheckExtensions.cs`)
  and Wolverine's `EventSubscriptionAgent.CheckHealthAsync` (`Wolverine/Runtime/Agents/EventSubscriptionAgent.cs:296-354`)
  report **Degraded** with "N identities parked" when the count is above 0; a shard paused at the cap is already
  Unhealthy through its failure (`:300-306`).
- **Extended progression:** `parked_count integer null` on the progression table, written with the heartbeat
  (always-created column, per `EventProgressionTable.cs:40-60`).
- **Describe/usage:** `ProjectionErrorHandlingDescriptor` gets the action names and the cap.

## 6. The hard cases

- **Multi-stream fan-out.** Parking is per identity: an event that fails for X and applies to Y leaves Y applied.
  The parked row records `failing_stream` because X's own id is not a stream. Serialization failures can't be
  sliced, so they fall back.
- **Composites.** v1 does not park inside a composite (`BatchBehavior.Composite`): a member failure falls back,
  which under the new default pauses the composite. A parked upstream document would feed stale data to
  downstream stages, and stage order across slices is unsolved (#6002 scope limits). Recommend keeping it that way
  for 10.0 (decision 4).
- **Side effects during replay.** #1201's re-fold runs in rebuild terms (no side effects) and respects the
  blue/green gate (`AggregationRunner.cs:97-103`). For late-event repair that is right. For a park it is not
  obviously right: the events after the park never ran their side effects, because they were dropped. Recommend:
  replay and discard run side effects for the events above `resume_after` once, under the same blue/green gate,
  committed in the same batch (so a Wolverine outbox sends them exactly once). Single-stream does it by
  pre-folding to `resume_after` silently and folding the rest in continuous terms (decision 3).
- **Tenancy.**
  - Conjoined, store-global shard: rows keyed by the slice's tenant; one shard holds parks for many tenants.
  - Tenant-partitioned events: per-tenant shards (`ShardName.TenantId`); `resume_after` and sequences are in that
    tenant's own sequence; load filters by the shard tenant; tenant removal deletes the rows.
  - Database-per-tenant: one table per database, one daemon per database; nothing new.
  - Identity uniqueness is (tenant, identity), the same as #1201's grouping (`AggregationRunner.IdentityRebuild.cs:184`).
- **Rebuilds.** A full rebuild clears the projection's parked rows in teardown and re-folds everything. During
  the rebuild, `RebuildErrors` applies (pause by default today). v1 does not park during a rebuild: the
  deferred-write accumulator (`AggregationRunner.cs:82-95`) would have to carry park rows through its flushes
  (decision 5). Per-identity rebuild and late-event repair on a parked identity act as replay (section 3.1).
- **Blue/green.** Rows carry the version; V2 parks independently of V1; retiring a version deletes its rows.
- **Late events (#6007).** A late event for a parked identity is covered by the eventual replay or discard, which
  folds past it. Late-event recovery should treat a refused or failed rebuild of a parked identity as "owed until
  unparked" and log at debug, rather than retry with an error on every probe (`LateEventRecovery.cs:310-315`).
- **Optimized rebuilds, subscriptions, event projections, flat tables:** unchanged (fallback).

## 7. #5812's default

#6084 closed #5812 with item 15 ("`SkipApplyErrors` / `SkipSerializationErrors` waits on #6003"). Recommend:

- New `ErrorHandlingOptions.ApplyErrors` and `SerializationErrors` of type `ProjectionErrorAction { Pause, Skip, Park }`.
  `SkipApplyErrors` / `SkipSerializationErrors` stay as properties: setting true means `Skip`, false means `Pause`,
  reading them answers `== Skip`. Existing user code keeps meaning what it meant.
- Continuous defaults in Marten 10, Polecat 6, Fisher 2: `ApplyErrors = Park`, `SerializationErrors = Park`,
  `SkipUnknownEvents = true`. Where parking can't apply (section 1.3), `Park` falls back to `Pause`. Skip only when
  set explicitly.
- Rebuild defaults unchanged (pause).
- The flip is made in each store's options, with an entry in `RestoreV9Defaults()` (Marten `StoreOptions.cs:1206`),
  `RestoreV5Defaults()` (Polecat `StoreOptions.cs:561`), `RestoreV1Defaults()` (Fisher `StoreOptions.cs:591`) that
  sets skip/skip, plus a migration-guide row. JasperFx's `ProjectionGraph.Errors` initializer stays skip, so
  JasperFx 3.10 changes no behaviour for anyone on its own.
- A store that does not support parking (no table, Polecat flag off) treats `Park` as `Pause` and logs once at start.
- Per-projection override (nice to have, not needed for 10.0): `o.Errors.ApplyErrors = ...` on the projection options.

Consequence to call out in the migration guide: an `EventProjection` or flat-table projection that hits a bad event
now pauses instead of skipping. That is #5812's "fail loud" and it is the reason for `RestoreV9Defaults()`.

## 8. Test matrix

### 8.1 JasperFx compliance suite `ParkedIdentityCompliance<TFixture, TOperations, TQuerySession>`

Gated on a new fixture flag `SupportsParkedIdentities` (and the existing `SupportsNaturalKeys`,
`SupportsConjoinedEventTenancy`, `SupportsMultipleDatabases` where they apply), so Marten, Polecat, Fisher and the
in-memory store inherit it. Projections are a "poison switch" set in the compliance assembly: a static
`PoisonSwitch` that makes `Apply` throw for chosen (tenant, identity, event) until turned off, plus a counter
aggregate whose sum proves no loss and no double-apply (the pattern of `IdentityRebuildCompliance.cs:333-362`).

Dimensions:

| Dimension | Values |
|---|---|
| Identity | Guid stream; string stream; strong-typed Guid; strong-typed string; natural-key aggregate (parks by stream); multi-stream keyed by Guid, string, int, strong-typed |
| Shape | single-stream; multi-stream with fan-out to two identities from one event |
| Lifecycle | Async (parks); Inline (throws to caller, no row); Live/`FetchLatest` (unchanged) |
| Tenancy | single; conjoined; tenant-partitioned events; database-per-tenant (store-specific fixture) |
| Failure | apply error; `InvalidEventToStartAggregateException`; serialization (single parks, multi falls back); unknown type (skips); systemic DB error (pauses, never parks) |
| Outcome | replay succeeds after the switch is off; replay fails again (row stays, attempts +1); discard (dead letter per failing event, the rest applied, row gone); replay all; replay oldest N |
| Timing | replay during continuous appends; replay on an idle shard (empty-page carry); durable request picked up on heartbeat; agent stopped after bind and before commit, then restarted; batch failure during replay rolls back document and unpark together |
| Guards | cap reached pauses with `ParkedLimitReached`; systemic trip; nothing parked = no extra store reads per batch (counted on the in-memory store) |
| Other | rebuild clears rows; rewind below/above `first_failing_seq`; blue/green V2 parks without V1; composite member pauses the composite; side effects for the replayed range fire once (or not, per decision 3); late event on a parked identity is folded in by the replay |

Not the full cross product. Each outcome/timing row runs over the identity kinds of one shape ([Theory] over
identity kinds), tenancy rows run with Guid single-stream and one multi-stream case. Roughly 60 to 80 cases.

Unit tests in `EventTests` (no database): the filter runs after binding; pending parks are dropped when the batch
does not commit; parked set promotion happens in `ApplyPendingCacheUpdates`; the cap and systemic trip; the
`SkipApplyErrors` shim maps both ways; `ParkedIdentityText` round trips every identity type with the invariant culture.

### 8.2 Store-specific

- **Marten:** the table is always created and two stores over one schema don't fight; both `EventLoader` paths
  (`:304`, `:520`) park an unreadable single-stream event with the row's stream and tenant; teardown, rewind and
  `PerTenantPartitionedCleanup` delete rows; database-per-tenant; `RebuildSingleStreamAsync` on a parked identity
  unparks; late-event recovery on a parked identity; `parked_count` in extended progression; health check Degraded;
  CLI list/replay/discard end to end; `RestoreV9Defaults()` restores skip.
- **Polecat:** the same, plus key length under the 900-byte limit, flag off falls back to pause, `RestoreV5Defaults()`.
- **Fisher:** the same minus distribution and late events; the park and unpark commit in the batch's
  `BEGIN IMMEDIATE` (`FisherProjectionBatch.cs:12-41`); `RestoreV1Defaults()`.
- **Wolverine** (MartenTests and PolecatTests `Distribution/`): a shard parks on node A, moves to node B, a replay
  requested through node A's store runs on B; health check text.

## 9. Work breakdown

Estimates in focused agent-days, including tests and docs.

| Repo | Work | Effort | Breaking? |
|---|---|---|---|
| JasperFx (3.10) | `ProjectionErrorAction` + shim; park capture in `ApplyChangesAsync`; pending parks; build-time filter; parked set load at start; durable-request poll on heartbeat; `IProjectionBatch` park/unpark; `IEventStore`/`IEventDatabase`/`IProjectionDaemon` members; unpark in #1201 + `SkipSerializationErrors` on the loader request; discard (skip-semantics re-fold); side-effect split; cap, systemic trip, metrics, `ShardState`, enum values; `projections parked` CLI; in-memory store implementation; compliance suite | 9-11 | No: additive, default members, defaults unchanged in JasperFx |
| JasperFx, multi-stream | resume fold over the identity source (off-loop pre-fold, in-batch remainder from the page); see section 10.5 for the classification, slice index and per-identity rebuild work, which replaces the earlier +3 | see 10.5 | No |
| Marten (10.0) | table; batch ops; queries; loader captures stream/tenant on unreadable events; teardown/rewind/tenant cleanup; `parked_count`; health check; late-event interplay; default flip + `RestoreV9Defaults()` + migration-guide row; docs | 4-5 | Default change and schema addition, fine in the 10.0 alpha |
| Polecat (6.0, polecat#1053) | port of the Marten work; `EnableParkedIdentities`; `RestoreV5Defaults()`; docs | 3-4 | Same, fine in the 6.0 alpha |
| Fisher (2.0) | table, batch ops, queries, loader capture, defaults + `RestoreV1Defaults()`, docs | 2-3 | Same, fine in the 2.0 alpha |
| Wolverine (7.0) | health check Degraded on parked; distribution tests; docs line | 1 | No (health text is additive) |
| CritterWatch | contract in 4.4; UI and MCP tools are its own work | contract only | n/a |

Order: JasperFx 3.10 first (published, since all three stores need it), then Marten, then Polecat and Fisher in
parallel, then Wolverine. Per the batch rules this is one JasperFx batch, one Marten batch, and so on. Nothing
here goes into a 9.x / 5.x / 1.x / 6.x minor.

## 10. Which multi-stream identities can be parked, rebuilt and stepped

Added after Jeremy's review of decision 1: both single-stream and multi-stream park in 10.0. Most multi-stream
projections have no cheap way to find one identity's events, so this section decides which ones can be parked
and replayed by identity, and gives multi-stream projections an on-demand per-identity rebuild and a
per-identity stepper.

### 10.1 The core problem

A slicer maps event to identity, and nothing maps identity back to events.

- The built-in rules are opaque delegates. `Identity<TEvent>(Func<TEvent, TId>)` and
  `Identities<TEvent>(Func<TEvent, IReadOnlyList<TId>>)` are stored as closures
  (`Grouping/IEventSlicer.cs:139-147`, `Grouping/EventSlicer.cs:35-47`, registered through
  `JasperFxMultiStreamProjectionBase.cs:183-202`). `SliceGroup.AddEvents` just calls the delegate per event
  (`Grouping/SliceGroup.cs:43-70`). The delegate can read the body, the stream id, or anything on `IEvent`, and
  nothing can invert it or tell which.
- Custom grouping can query the database while slicing: `IJasperFxAggregateGrouper.Group(session, events, grouping)`
  (`Grouping/IEventSlicer.cs:69-95`, run at `:116-119`). Its answer can depend on data that changed since.
- A custom `IEventSlicer` replaces the whole thing (`JasperFxMultiStreamProjectionBase.cs:18, 53-60`).
- Fan-out rules make child events from a parent before or after grouping (`Grouping/IEventSlicer.cs:106-124`).
- `RollUpByTenant` makes the tenant the identity (`JasperFxMultiStreamProjectionBase.cs:62-70, 169`).
- #1201 refuses anything that is not single-stream for exactly this reason (`IdentityRebuild.cs:41-42`,
  `AggregationRunner.IdentityRebuild.cs:31`), and late-event repair skips multi-stream projections
  (`LateEventRecovery.cs:212-218, 253-258`).
- The event table has no index on body fields. `mt_events` indexes are the sequence, stream/version, event id,
  the optional event-type index and the HStore tag GIN index (`Marten/Events/Schema/EventsTable.cs:32-93, 134-207`).
  There are no duplicated event fields to query, in Marten, Polecat or Fisher.

So for a general multi-stream projection, finding X's events means reading every event of the projection's
types (the event-type index helps when it's on) and running the slicer over all of them. That is a rebuild's
read cost to recover one document.

### 10.2 Classification, computed at startup

Each async aggregation gets an `IdentityAccess` value when the projection graph is assembled
(`AssembleAndAssertValidity`, `JasperFxMultiStreamProjectionBase.cs:35-46`), logged at start and shown in describe.
The value is the weakest over all of the projection's grouping rules.

| Class | Rule | How X's events are found | Exact? |
|---|---|---|---|
| **S** | single-stream projection | X's stream, `LoadEventsForIdentityRebuildAsync` (exists, #1201) | yes |
| **A-stream** | every grouping rule is a new declared rule `IdentityFromStream<TEvent>()` (identity is the event's stream id or key, strong-typed ids wrapped as `projectedIdentityFor` does, `DocumentStore.IdentityRebuild.cs:94-102`) | events of stream X with the projection's types, the same loader as S | yes |
| **A-tag** | every grouping rule is a new declared rule `IdentityFromTag<TTag>()`, where `TTag` is a registered DCB tag type (`EventRegistry.Tags.cs:38-70`) and `TId` is `TTag` or its simple type | the tag table by value: PK `(value, [tenant_id], seq_id)` (`Marten/Events/Schema/EventTagTable.cs:26-59`), or the HStore GIN index (`EventsTable.cs:78-93`); same in Polecat and Fisher tag tables | yes |
| **B** | the projection opts into the slice index (10.4), whatever its rules | the index rows for X | yes for slicers that are pure functions of the event; see "lookup groupers" below |
| **C** | anything else: plain `Identity`/`Identities` delegates, `CustomGrouping`, a custom `IEventSlicer`, `RollUpByTenant`, or a mix with any of these | scan the projection's event types and slice | only by full scan |
| **n/a** | composite members and staged projections; event, flat-table projections; subscriptions | not supported in 10.0 | — |

Rules:

- A plain `Identity<TEvent>(e => e.OrderId)` stays C even if a `TagWith<TEvent>(e => new OrderId(e.OrderId))`
  rule (Marten `EventGraph.cs:594-613`) tags the same value: delegates can't be compared, and a tag can also be
  added explicitly per event, so the tag table may hold more than the slicer would pick. A projection gets A-tag
  only by slicing **by the stored tag**, which is what `IdentityFromTag<TTag>()` does. That makes A-tag exact by
  construction.
- `IdentityFromTag` needs tags on the events the daemon loads. They are not hydrated today (tags are applied at
  append, `EventGraph.cs:615-659`; the daemon loader reads no tag data, `Marten/Events/Daemon/Internals/EventLoader.cs:270-325`).
  The loader hydrates tags only for shards whose projection declares the rule: HStore reads the `tags` column;
  table mode reads the tag tables by sequence range through their `seq_id` index (`EventTagTable.cs:61-66`).
- Mixed rules: a projection with one A-tag rule and one plain delegate is C. Two different A rules (stream for
  some event types, tag for others) stay A; the identity source is the union of both, merged by sequence.
- **Fan-out (one event to many identities).** `Identities<T>` and tags with several values of one type
  (table mode) both map one event to many identities. A-tag handles it naturally (one tag row per value); B
  writes one index row per (identity, event). Fan-out *rules* (`FanOut<TEvent, TChild>`) derive children from a
  parent; the identity source returns the parent, and re-running the slicer over it regenerates the children,
  so fan-out rules don't change the class.
- **Custom `IEventSlicer` and `CustomGrouping`.** C unless indexed. With the index (B), a lookup grouper is
  replayed "as recorded": the index rows are the grouping, so the replay feeds X the indexed events directly
  (re-applying after-grouping fan-out) instead of re-running a lookup whose answer may have changed. A lookup
  grouper combined with a before-grouping fan-out can't be replayed that way and stays C.
- **Composites and stages.** Downstream stages slice synthetic `Updated<TDoc>`/`References<T>` events that are not
  in the event store (`EventRange.Upstream`, `EventRange.cs:194`; `MarkSliceAction`, `:176-192`), so no store query
  finds a stage's events for X. n/a in 10.0, consistent with decision 4.
- **`RollUpByTenant`.** The identity is a tenant; its events are the tenant's events of the projection's types.
  That's a scan scoped to one tenant; classified C.

### 10.3 What each class supports

| | S | A-stream / A-tag | B (slice index) | C |
|---|---|---|---|---|
| Automatic parking | yes | yes | yes, once the index covers `resume_after` (always true for parks after the index was turned on) | **no**: falls back (pause by default) |
| Replay / discard of a parked identity | #1201 full re-fold | resume fold over the identity source | resume fold over the index | n/a |
| On-demand `RebuildIdentityAsync` | yes (exists) | yes, exact re-fold from nothing over the identity source | yes, if the index is complete from 0 (10.4); otherwise refused with the sequence it starts at | only `RebuildIdentityByScanAsync`: explicit, logged as a warning, reports progress |
| Stepper for one identity | exact | exact | exact (complete index) or exact from the index's start | bounded scan over a window the caller gives; marked not exact |

**On-demand multi-stream rebuild.** For A and B it is #1201's mechanism with a different loader: pre-fold off
the loop up to the committed position, then fold the remainder in the next batch, remove X from the page, write,
commit with progression (`AggregationRunner.IdentityRebuild.cs:157-248, 391-438`). The re-fold starts from
nothing, so it repairs a damaged document, and it unparks on success (decision 12). For C, the scan rebuild pages
through every event of the projection's types from 0 to the committed position off the loop, slices each page and
keeps X, reports `IProgress<IdentityScanProgress>` (scanned through, total, events found), and then binds only
the remainder to a batch. Cancelling it changes nothing. The CLI requires `--scan` and says to turn on
`EnableEventTypeIndex` when it's off.

**Stepper contract (CritterWatch `run_projection_stepper`).** Today the stepper takes an event list from the
caller. `RunProjectionByNameAsync` steps one identity (`IEventStore.cs:1025-1032`) and
`RunMultiStreamProjectionAsync` slices a list into timelines (`IEventStore.cs:1034-1039`,
`Projections/ProjectionStepThrough.cs:127-158`), and nothing can fetch X's events for it. Add:

```csharp
// placeholder names
Task<IdentityEventPage> LoadIdentityEventsAsync(IEventDatabase database, IdentityEventsRequest request, CancellationToken token);
//   request: ProjectionName, Version, TenantId, Identity, AfterSequence, Ceiling, Limit,
//            ScanWindow? (C only: the sequence range the caller lets it read)
//   page:    Events (EventRecord in sequence order, the events the slicer assigns to X, fan-out children marked),
//            Source (Stream | Tag | SliceIndex | Scan), Exact, NextAfter, ScannedThrough, Truncated

Task<ProjectionTimelineRaw> RunMultiStreamProjectionForIdentityAsync(string projectionName, object identity,
    IReadOnlyList<EventRecord> events, JsonElement? startingState, CancellationToken token);
```

So the stepper reads X's events a page at a time, then steps them with before/after state per event, starting
from nothing or from a given state. For a parked identity it starts from the stored document at `resume_after`
and steps from there, which lands on the failing event quickly. S, A and B serve it exactly; C serves a window
and says it is not exact.

### 10.4 The slice index (class B)

**What it is.** One table per indexed projection version, with the identity in its native column type:
`mt_slice_index_{projection}[_{version}]` with `(tenant_id when conjoined, identity, seq_id)` as the primary key.
Created through the projection's own schema objects (`IProjectionSchemaSource`, `EventGraph.FeatureSchema.cs:116-120`),
so a projection that doesn't opt in gets no table.

**When it's written.** In the same batch that applies the events: after the slices are built, the runner adds
one multi-row insert of `(identity, seq_id)` for every event of every slice (one `insert ... select unnest(...)`
statement, in the same round trip as the batch). It commits with the progression, so the index is exactly what
the daemon applied. During a rebuild it rides the deferred-write flush (`AggregationRunner.cs:82-95, 653-747`) and
a bulk copy on Marten (`RebuildBulkCopy.cs`).

**Cost (estimate, to be measured).** A row is about 24 bytes of header, 16 for a Guid identity (more for a
string), 8 for the sequence, plus the tenant under conjoined tenancy: about 50 to 65 bytes in the heap and 30 to
40 bytes in the primary key, so roughly 100 bytes per (event, identity) pair. An `mt_events` row with metadata
and its indexes is typically several hundred bytes to over a kilobyte, so expect about 10 to 25% more storage
per indexed projection, times the fan-out factor. The write is one extra statement per batch of a few hundred
rows; my guess is 5 to 15% more daemon batch time for that projection. These are estimates. Measure with the
CritterStackScalability daemon harness before choosing defaults (decision 13).

**Retention.**
- `SliceIndexRetention.Full` (needed for on-demand rebuild from 0 and full-history stepping): rows are kept.
- `SliceIndexRetention.ForParking(window)` (default when opted in, decision 14): a cleanup on the daemon's
  heartbeat deletes rows below `min(oldest parked resume_after for the shard, committed position − window)`.
  A parked identity pins the rows it needs, and the cap (decision 9) bounds how much it can pin.

**Rebuild, rewind, tenants, versions.**
- A full rebuild truncates the projection version's index and rewrites it during the replay, so the index is
  complete from 0 afterwards.
- Rewind deletes rows above the floor (beside the dead-letter delete, `DocumentStore.EventStore.cs:259-275`).
- Tenant removal deletes the tenant's rows. The version is in the table name, so blue/green versions don't share.
- Archived events stay indexed; the loader applies the projection's archive filter. Compacted or tombstoned
  events leave dangling rows, which the loader ignores (no foreign key: it would cost every delete of an event).

**Back-fill for existing data.** The index records a start mark (an event-range mark,
`index:{projection}:{version}`, jasperfx#1215's table) when it's first turned on: the shard's position then.
- Parking works straight away: every park after that has `resume_after` at or above the mark.
- On-demand rebuild from 0 and full-history stepping need it complete: after the next full rebuild of the
  projection, or after a one-off fill job that slices `(0, mark]` with the shard's slicer. The fill is a
  rewrite-style Wolverine job like #1215 (cursor in the marks). It is additive, so it can follow in 10.1; until
  then the operation is refused with "the slice index starts at sequence N; rebuild the projection or run the
  fill".

**Opting in.** Per projection, not store-wide:

```csharp
// placeholder names
opts.Projections.Add<OrderSummaryProjection>(ProjectionLifecycle.Async, o =>
{
    o.UseSliceIndex();                                   // retention defaults to ForParking(7 days)
    // o.UseSliceIndex(SliceIndexRetention.Full);
});

// or in the projection
public class OrderSummaryProjection : MultiStreamProjection<OrderSummary, Guid>
{
    public OrderSummaryProjection()
    {
        IdentityFromTag<OrderId>();                      // class A-tag, no index needed
        Options.UseSliceIndex();                         // class B
    }
}
```

### 10.5 API surface (names are placeholders)

- `IdentityAccess` on the projection source: `{ Class: Stream | Tag | SliceIndex | ScanOnly | NotSupported,
  Exact: bool, CompleteFrom: long?, Reason: string }`. Reported in `EventStoreUsage`'s projection descriptor
  (`Descriptors/SubscriptionDescriptor.cs`), in `describe`, in the `projections list` CLI, and to CritterWatch.
  The reason names the rule that made it C ("Identity<OrderPlaced> is a delegate; use IdentityFromTag<OrderId>()
  or UseSliceIndex()").
- Slicer rules: `IdentityFromStream<TEvent>()`, `IdentityFromTag<TTag>()` on `MultiStreamProjection` and on
  `EventSlicer`.
- Per-identity rebuild, extended to multi-stream:
  ```csharp
  Task<IdentityRebuildResult> RebuildIdentityAsync(string projectionName, string? tenantId, object identity, CancellationToken token);   // S, A, B (complete)
  Task<IdentityRebuildResult> RebuildIdentityByScanAsync(string projectionName, string? tenantId, object identity,
      IProgress<IdentityScanProgress>? progress, CancellationToken token);                                               // any class; C's only option
  ```
  New refusal reasons: `IdentityNotFindable` (class C on `RebuildIdentityAsync`, naming the scan method) and
  `SliceIndexIncomplete` (with the start sequence). `IdentityRebuildRefusal.NotASingleStreamProjection` stays for
  composites and event projections.
- Store contract: `IEventStore.LoadEventsForIdentityAsync(database, IdentityEventsRequest, token)` generalising
  `LoadEventsForIdentityRebuildAsync` (`IEventStore.cs:1316-1325`) with a `Source` (stream, tag, slice index),
  plus `IProjectionBatch.AppendSliceIndex(...)` for the batch write. Default members, so the contract ratchet
  doesn't grow.
- CLI: `projections rebuild-identity --projection X --identity Y [--tenant t] [--scan]`, and the `list` action
  shows the class.

### 10.6 Effort delta and what must be in 10.0

| Repo | Added work | Effort |
|---|---|---|
| JasperFx | classification and describe; `IdentityFromStream`/`IdentityFromTag` rules and the tag-hydration request flag; generalised identity loader contract; slice index write in batches and in the deferred rebuild flush; start mark; multi-stream `RebuildIdentityAsync` (A/B); `RebuildIdentityByScanAsync` with progress; `LoadIdentityEventsAsync` and the per-identity multi-stream step; compliance tests per class | +10 to 12 (replaces the earlier +3) |
| Marten | tag hydration in both loader paths; identity loader by tag and by index; per-projection index tables, bulk write, retention cleanup, teardown/rewind/tenant cleanup; harness measurement; CLI/describe | +5 to 6 |
| Polecat | port (SQL Server: index table with `KeyText` sizes, tag tables exist) | +4 |
| Fisher | port (SQLite tag tables exist; one writer, so the index write costs less contention) | +3 |
| Wolverine | none beyond section 9 | 0 |
| CritterWatch | contract: `IdentityAccess` in descriptors, `LoadIdentityEventsAsync`, per-identity step with starting state, scan-rebuild progress | contract only |

Must be in 10.0, because it decides defaults:
- The classification, and the rule that only S/A/B park while C falls back to pause. That is what the 10.0
  default means for every multi-stream projection.
- A (stream and tag rules) and B (slice index with `ForParking` retention), since without them almost no
  multi-stream projection could park in 10.0, which is what Jeremy decided.
- Multi-stream `RebuildIdentityAsync` for A/B, which is the replay path anyway.
- `LoadIdentityEventsAsync` for S/A/B (the stepper contract CritterWatch builds on).

Can follow in 10.1, additive and not a default:
- `RebuildIdentityByScanAsync` (C on demand) and scan-window stepping, if 10.0 runs short.
- The slice-index fill job for existing data, and `SliceIndexRetention.Full` tooling.
- Tag-identity for composites and stages.

## Decisions for Jeremy

1. **Scope of 10.0 (decided: both).** Single-stream and multi-stream park in 10.0, but a multi-stream projection
   parks only when its identity is findable exactly: class A (`IdentityFromStream`/`IdentityFromTag`) or B (slice
   index). Class C falls back to pause. The classification is computed at startup and shown in describe, so a
   user can see why a projection pauses and what to change (section 10).
2. **Single-stream replay: full re-fold (#1201 as is) or resume from the frozen document?** Recommend the full
   re-fold: no new fold code, already proven against concurrent appends, and it also repairs a document something
   else damaged. Resume fold is used only where it has to be (multi-stream).
3. **Side effects on replay and discard.** Recommend firing them once for events above `resume_after`, under the
   blue/green gate, in the replay's batch, because those events never ran them. The alternative is suppressing
   them like a rebuild does, which loses them silently.
4. **Composites.** Recommend no parking inside composites in 10.0; a member failure pauses the composite (under
   the new default) or skips (if chosen).
5. **Parking during a full rebuild.** Recommend no for 10.0: rebuilds keep `RebuildErrors` (pause), teardown
   clears parked rows. Parking through the deferred-write flush is possible later.
6. **Polecat table: always created or on-by-default flag?** polecat#1053 says "created only when used". Recommend
   Polecat's 6.0 pattern: `Events.EnableParkedIdentities` on by default and off under `RestoreV5Defaults()`.
   Marten and Fisher create it always (#5309 rule).
7. **Offline replay.** Recommend none in v1: a replay is a durable request that the shard's owner executes, so
   nothing ever writes a parked document outside the shard's batch. The CLI says so when no shard is live.
8. **Discard semantics.** Recommend "replay with skip semantics" (drop and dead-letter each event that still fails,
   apply the rest, unpark). Releasing as-is would lose every event since the park, and is not offered.
9. **Cap default.** Recommend 1,000 per shard (per tenant shard under partitioned events), plus the systemic trip
   (more than half of a batch's identities and at least 20 parks pauses at once). It applies to S, A and B. For B
   it also bounds the slice-index rows that parked identities pin under `ForParking` retention.
10. **Where the default flips.** Recommend each store's options with a `RestoreVxDefaults()` entry, leaving
    JasperFx's `ProjectionGraph.Errors` at skip so JasperFx 3.10 changes no behaviour. The 10.0 default is park
    for S/A/B and pause for everything else: class C multi-stream projections, event and flat-table projections,
    composites (#5812's "fail loud"). Startup logs each projection's class once, and the migration guide gets a
    row for "multi-stream projections pause unless you declare `IdentityFromTag`/`IdentityFromStream` or turn on
    the slice index".
11. **Health.** Recommend Degraded when anything is parked, Unhealthy only when paused at the cap.
12. **Unpark on any per-identity rebuild.** Recommend yes, for every class: `RebuildSingleStreamAsync`, late-event
    repair, replay, multi-stream `RebuildIdentityAsync` (A/B) and `RebuildIdentityByScanAsync` (any class) all
    unpark on success. That gives one way out of the parked state, and an operator can unpark a class C identity
    that ended up parked some other way (for example one parked before its index was removed).
13. **Slice index default.** Recommend opt-in per projection in 10.0, with defaults chosen after measuring the
    write and storage cost on the CritterStackScalability daemon harness (my estimate is about 100 bytes per
    (event, identity) pair and 5 to 15% more batch time). Not store-wide, and not on by default.
14. **Slice index retention default.** Recommend `ForParking(7 days)`: rows older than the window are deleted
    unless a parked identity still needs them. `Full` when the user wants on-demand rebuilds and full-history
    stepping.
15. **Tag identity is declared, not inferred.** Recommend `IdentityFromTag<TTag>()` slicing by the stored tag,
    rather than guessing that an `Identity<T>` delegate matches a `TagWith<T>` rule. Delegates can't be compared,
    and explicit tags can add values the slicer would not pick.
16. **Lookup groupers under the slice index.** Recommend replaying "as recorded" (the index is the grouping), and
    keeping a lookup grouper combined with a before-grouping fan-out in class C.
17. **Scan rebuild timing.** Recommend `RebuildIdentityByScanAsync` in 10.0 if capacity allows, else 10.1. It is
    additive and changes no defaults. The slice-index fill job for existing data goes to 10.1; until then a full
    rebuild completes the index.
