# Relational durability investigation, 2026-12-20

Read-only investigation against `origin/main` at `9e72dd3d8` (throwaway worktree, since removed). Nothing filed,
nothing pushed. tiz-sharp's four open PRs are used as the catalogue of problems, not reviewed:

| PR | Problem it fixes (PostgreSQL) |
|---|---|
| #6766 | (a) a flat 250 ms pause after every full batch in the PostgreSQL queue listener; (b) an anti-duplicate `DELETE ... WHERE id IN (SELECT id FROM inbox WHERE received_at = <address>)` before every durable pop, which scans the whole inbox (115 ms of a 116 ms poll at 405k inbox rows); (c) a discarded duplicate makes a full batch look like the last one, so the listener waits a whole polling interval with a backlog |
| #6767 | a late `RollbackAsync()` from `MessageContext.ClearAllAsync` acts on a pooled transaction/`DbContext` that already belongs to another message (`DatabaseEnvelopeTransaction`, `EfCoreEnvelopeTransaction`) |
| #6768 | outbox recovery sends one page of `RecoveryBatchSize` per `ScheduledJobPollingTime` (about 20 msg/s per destination) |
| #6769 | (a) batched mark-as-handled sends one `UPDATE` per envelope; (b) `EnvelopeSerializer` allocates the repeating header strings per envelope; also caches the in-transaction mark SQL |

Paths below are relative to `src/`. "Same bug" = the identical defect; "analogous" = the same class of cost or
pacing problem in a different shape; "fine" = checked and not present; "n/a" = the mechanism does not exist there.

## 1. Summary table

Rows are problems (the PR catalogue first, then the extra checks asked for and things found along the way).
Columns: PG = PostgreSQL (`Wolverine.Postgresql`), SS = SQL Server (`Wolverine.SqlServer`, also Polecat), My = MySQL,
Or = Oracle, Lite = SQLite (`Wolverine.Sqlite`, also Fisher), Base = `Wolverine.RDBMS` + core `Wolverine/Persistence/Durability`.

| # | Problem | PG | SS | My | Or | Lite | Base / shared | Fix location |
|---|---|---|---|---|---|---|---|---|
| P1 | Fixed 250 ms pause after a full queue batch (#6766a) | PR fixes | fine (no pause) | **same bug** | **same bug** | fine (no pause) | n/a | per listener; a shared "wait for room" helper on `BackgroundReceiveLoop` would serve PG/My/Or |
| P2 | Whole-inbox anti-duplicate `DELETE` before every durable pop (#6766b) | PR fixes | **same bug** | **same bug** | **same bug** | fine (batch-scoped probe) but see P13 | n/a | per listener (each already has a batch-scoped duplicate probe, GH-5411, so the pre-delete is redundant everywhere) |
| P3 | Discarded duplicates make a full batch look short (#6766c) | PR fixes | analogous (only when *all* rows were duplicates) | **same bug** | **same bug** | analogous (only when all were duplicates) | n/a | per listener: pace on rows popped, not envelopes kept |
| P4 | Durable pop round trips per poll | 1 CTE | 1 batch | analogous: 8 statements | **analogous, worst: 3 per envelope + 2** | 4 | n/a | per listener |
| P5 | Late rollback ends another message's transaction (#6767) | PR fixes (`DatabaseEnvelopeTransaction`) | n/a for the driver (new `SqlTransaction` per begin), PR guard still avoids a throw | n/a (MySqlConnector), same | n/a (ODP.NET), same | n/a (Microsoft.Data.Sqlite), same | base class is shared, so the PR already covers every ADO store; EF Core fix covers every EF provider; Marten/Polecat/Fisher `RollbackAsync` is a no-op | already in base |
| P6 | Outbox recovery one page per poll (#6768) | PR fixes | PR fixes | PR fixes | PR fixes | PR fixes | core `RecoverOutgoingMessagesCommand` | already shared (RavenDb/Cosmos call `DestinationRecovery` directly and stay one page, per the PR) |
| P7 | Inbox recovery stops at `BufferingLimits.Maximum` and waits a whole `ScheduledJobPollingTime` (incoming analogue of P1/P6) | **analogous** | **analogous** | **analogous** | **analogous** | **analogous** | core `DestinationRecovery.RecoverIncomingAsync`, `ListenerInboxRecovery` | core, once |
| P8 | Inbox recovery claim: one `UPDATE` round trip per envelope | fine (one `UPDATE ... FROM unnest ... SKIP LOCKED` statement) | **analogous** | **analogous** | **analogous** (own copy) | **analogous** | base `TryClaimIncomingAsync` | base virtual + per-DB set-based override; better, one claim-and-load statement |
| P9 | Batched mark-as-handled: one statement per envelope (#6769a) | PR fixes | **same** (N statements, 1 round trip) | **same** (N statements, 1 round trip) | **worse: N round trips** in one transaction | **same** | base `buildMarkIncomingAsHandledBatch` | base: `id IN (...) and received_at = @uri` works on every dialect; PG keeps `ANY(@ids)` |
| P10 | Envelope read allocations (#6769b) | PR fixes (core serializer) | same, covered | same, covered | same, covered | same, covered | core `EnvelopeSerializer`; plus `DatabasePersistence.ReadIncomingAsync` re-reads `message_type`/`received_at` and allocates a `Uri` per row | core/base, once |
| P11 | Inbox indexes the recovery queries need (recover, keep_until, scheduled) | fine (partial) | fine (filtered) | **missing** recover + scheduled | **missing** recover + keep_until + scheduled | **missing** all but group_id | n/a | per DB schema |
| P12 | Outbox `(owner_id, destination)` recovery index | fine | fine | analogous (owner_id only) | analogous (owner_id only) | **missing** (no owner index) | n/a | per DB schema |
| P13 | `lower(id)` comparisons defeat the primary key (full scans of inbox/outbox per call) | n/a | n/a | n/a | n/a | **bug (perf)** | n/a | SQLite store + queue sender |
| P14 | Unbounded orphan release / expired-handled delete in one statement | fine | fine | fine | **analogous** (both unbounded) | **analogous** (orphan release unbounded, inside SQLite's single write lock) | base falls back to one statement when a provider returns null | per DB |
| P15 | Oracle mark-as-handled writes `keep_until = envelope.KeepUntil` (normally NULL), so Handled rows are never expired | n/a | n/a | n/a | **correctness bug** | n/a | n/a | Oracle |
| P16 | Oracle `ReassignIncomingAsync` matches `id` only (ignores `received_at`) | n/a | n/a | n/a | **correctness bug** under `IdAndDestination` | n/a | base matches both | Oracle |
| P17 | Batched mark-as-handled lacks the GH-5423 `status <> 'Handled'` guard that the single-envelope path has | inherited (PR #6769's PG statement has the same shape) | inherited | inherited | Oracle's single and batch paths lack it too | inherited | base | base |
| P18 | One durability agent per database runs *all* inbox recovery on one node (leader for a single database) | design | design | design | design | design | `MessageDatabase.Agents.cs:9` | design note for the perf plan, not a bug |
| P19 | Listener over-pull: SS/Lite pop with no look at receiver depth, relying on the 2 s back-pressure sweep | (PR adds wait-for-room) | analogous | (fixed pause) | (fixed pause) | analogous | core `BackPressureAgent` | measure first |

## 2. Detailed findings

### P1. Fixed 250 ms pause after a full batch (same as #6766a)

- PostgreSQL: `Persistence/Wolverine.Postgresql/Transport/PostgresqlQueueListener.cs:370-371`
  (`messages.Count >= MaximumMessagesToReceive ? 250.Milliseconds() : _pollingInterval`). PR fixes.
- MySQL: **same bug.** `Persistence/MySql/Wolverine.MySql/Transport/MySqlQueueListener.cs:413-415`. A backlog drains
  at most 4 × `MaximumMessagesToReceive` per second per listener (80/s with the default of 20).
- Oracle: **same bug.** `Persistence/Oracle/Wolverine.Oracle/Transport/OracleQueueListener.cs:403-405`.
- SQL Server: fine. `SqlServerQueueListener.cs:298-311` returns `true` after any non-empty batch and the
  `BackgroundReceiveLoop` polls again immediately.
- SQLite: fine. `SqliteQueueListener.cs:336-353` only delays when the pop was empty.
- Shared fix: the MySQL and Oracle listeners still run hand-written `while` loops (`listenForMessagesAsync`) rather than
  `BackgroundReceiveLoop`; moving them to the same loop and the same "wait for room up to `BufferingLimits.Restart`"
  helper PR #6766 introduces would give one implementation instead of three. See P19 for why SQL Server/SQLite might
  want the same helper rather than no pause at all.

### P2. Whole-inbox anti-duplicate delete before every durable pop (same as #6766b)

All four non-SQLite listeners run `delete from queue where id in (select id from inbox where received_at = <address>)`
before every durable pop. No provider has an index whose leading column is `received_at` alone (PG/SS `idx_..._recover`
is partial on `status='Incoming' and owner_id=0`; SS `idx_..._owner` leads with `owner_id` and is filtered to
`owner_id<>0`; the `IdAndDestination` primary key leads with `id`), so each poll scans the inbox, including the retained
`Handled` rows (`KeepAfterMessageHandling`, 5 minutes by default, so at 10k msg/s about 3M rows).

- PostgreSQL: `PostgresqlQueueListener.cs:429`. PR removes it.
- SQL Server: **same bug.** `Persistence/Wolverine.SqlServer/Transport/SqlServerQueueSql.cs:95`, run on every pop by
  `SqlServerDurablePop.cs:81`. The same batch already has the GH-5411 per-batch probe (`SqlServerQueueSql.cs:111-115`),
  so the pre-delete is redundant exactly as PR #6766 argues for PostgreSQL.
- MySQL: **same bug.** `MySqlQueueListener.cs:507`; the batch-scoped probe is `discardEnvelopesTheInboxHoldsAsync`
  (`:446-475`, called at `:548`).
- Oracle: **same bug.** `OracleQueueListener.cs:464`; the per-row probe is `:513-530`.
- SQLite: fine for this specific bug. The comment at `SqliteQueueListener.cs:458-470` says it deliberately probes only
  the batch's ids. But the probe uses `lower(id) in (...)` (`:564`), which defeats the primary key, so it scans the
  inbox anyway; see P13.

### P3. A discarded duplicate makes a full batch look short (same as #6766c)

- MySQL: **same bug.** Duplicates are deleted from the temp table (`MySqlQueueListener.cs:548`) before the bodies are
  read, so `messages.Count` at `:413` is the post-discard count.
- Oracle: **same bug.** `OracleQueueListener.cs:529` `continue`s past duplicates; `list.Count` drives the pause at `:403`.
- SQL Server: analogous, weaker. `SqlServerDurablePop.cs:89-95` drops duplicates from the returned list; only when
  *every* row was a duplicate does `pollOnceAsync` (`SqlServerQueueListener.cs:305-308`) return `false` and wait a full
  polling interval with a backlog still queued.
- SQLite: analogous, same weakness: `SqliteQueueListener.cs:482` / `:336` delay a polling interval when all popped rows
  were already in the inbox.

### P4. Round trips per durable pop (analogous inefficiency)

- PostgreSQL: one CTE (GH-4334), `PostgresqlQueueListener.cs:454-480`.
- SQL Server: one batch (`SqlServerQueueSql.cs:85-124`) plus `BeginTransaction`/`Commit` (README of KafkaPerfRig measured
  the extra round trip).
- MySQL: create temp table, dedupe delete, clear temp, insert-select with `FOR UPDATE SKIP LOCKED`, delete from queue,
  find duplicates, delete duplicates, insert into inbox, read back: 8-9 statements, each its own round trip
  (`MySqlQueueListener.cs:507-565`).
- Oracle: **worst.** After the select, every envelope costs three round trips: `DELETE ... WHERE id = :id`,
  `SELECT COUNT(*)` duplicate probe, `INSERT` (`OracleQueueListener.cs:506-551`). A batch of 100 is ~302 round trips.
  Could be `DELETE ... WHERE id IN (...)`, one probe with `IN (...)`, and `INSERT ALL` (already used for the Oracle
  outbox per GH-4369).
- SQLite: select, delete, probe, insert: 4 statements; cheap per statement but all under the single write lock.

### P5. Late rollback on a recycled transaction (#6767)

`DatabaseEnvelopeTransaction` (`Persistence/Wolverine.RDBMS/DatabaseEnvelopeTransaction.cs:73-76`) is the one class
every ADO.NET store uses (`MessageDatabase.cs:769,831` for saga storage, `Oracle/.../OracleMessageStore.cs:503`,
user code via `EnlistInOutboxAsync`), so PR #6767's guard already applies to SQL Server, MySQL, Oracle and SQLite.

- Same hazard only where the driver recycles the transaction object across pooled connections: Npgsql does. SqlClient,
  MySqlConnector, ODP.NET and Microsoft.Data.Sqlite create a new transaction object per `BeginTransaction`; after the
  owner disposes it, a late `RollbackAsync` throws (zombie transaction) rather than ending somebody else's. The throw is
  swallowed in `MessageContext.ClearAllAsync` (`Wolverine/Runtime/MessageContext.cs:~1390-1396`). So: not the same bug,
  and the PR's `ReferenceEquals(_tx.Connection, _connection)` check makes those drivers skip a doomed call (their
  `Connection` becomes null once completed). No separate fix needed.
- EF Core: `EfCoreEnvelopeTransaction` is provider-agnostic, so the PR's `ContextId` check covers EF on every database.
- Marten, Polecat, Fisher: `RollbackAsync` returns `ValueTask.CompletedTask` (`Wolverine.Marten/MartenEnvelopeTransaction.cs:57`,
  `Wolverine.Polecat/PolecatEnvelopeTransaction.cs:56`, `Wolverine.Fisher/FisherEnvelopeTransaction.cs:56`) and sessions
  are not pooled: not applicable.
- Worth a chaos round on SQL Server EF Core with `AddPooledDbContextFactory` + failures after the PR merges (the PR's
  numbers are PostgreSQL only).

### P6. Outbox recovery one page per poll (#6768)

Lives entirely in core (`Wolverine/Persistence/Durability/RecoverOutgoingMessagesCommand.cs`,
`DestinationRecovery.cs:166-236`), driven by the shared `CheckRecoverableOutgoingMessagesOperation`
(`Persistence/Wolverine.RDBMS/Durability/CheckRecoverableOutgoingMessagesOperation.cs:24`). Every relational store,
Marten, Polecat, Fisher and EF Core get the fix from the one PR. Per-store pieces it relies on:

- `LoadOutgoingAsync` page SQL: PG `PostgresqlMessageStore.cs:713-717`, SS `SqlServerMessageStore.cs:521-525`,
  My `MySqlMessageStore.cs:358-361`, Or `OracleMessageStore.Outgoing.cs:141-152`, Lite `SqliteMessageStore.cs:507-511`.
  All are `owner_id = 0 and destination = @d limit N`, no ORDER BY; cost depends on P12.
- Each page is 3 round trips everywhere (load, `DiscardAndReassignOutgoingAsync`, GH-6200 `LoadClaimedOutgoingAsync`).
  MySQL and Oracle's `DiscardAndReassign` are two more statements on one connection, fine.
- Oracle: `DeleteOutgoingAsync(Envelope[])` and `DiscardAndReassignOutgoingAsync` bind one parameter per id with no
  chunking (`OracleMessageStore.Outgoing.cs:266-324`); `LoadClaimedOutgoingAsync` does chunk (`OutboxIdChunkSize`).
  A `RecoveryBatchSize` or sender batch above 1,000 would hit ORA-01795. Low risk at defaults.

### P7. Inbox recovery is paced by the polling interval once the listener's buffer is full (analogous to P1/P6)

`DestinationRecovery.RecoverIncomingAsync` (`Wolverine/Persistence/Durability/DestinationRecovery.cs:56-94`) claims pages
of `RecoveryBatchSize` while `RecoverIncomingMessagesCommand.PageSizeFor` (`RecoverIncomingMessagesCommand.cs:70-104`)
says the listener has room (`pageSize + QueueCount <= BufferingLimits.Maximum`). The first time it has no room it
**returns**, and nothing claims more for that destination until the next `CheckRecoverableIncomingMessagesOperation`,
one `ScheduledJobPollingTime` (5 s) later (`Persistence/Wolverine.RDBMS/DurabilityAgent.cs:117-135`).

With handlers slower than the claim loop, one destination recovers roughly `BufferingLimits.Maximum` (1,000 by default)
plus whatever the handlers finish during the pass, per 5 s: on the order of 200-300 msg/s, no matter how fast the
handlers could go once they are idle. With fast handlers the loop keeps finding room and drains the whole snapshot in one
pass, which is why this does not show up in quick tests. `ListenerInboxRecovery` (single-node listeners) has the same
shape: `DetermineSweepCapacity` caps the sweep, then `Task.Delay(_pollingTime)` (`ListenerInboxRecovery.cs:95-99, 314`).

This is the same pattern #6766 fixes for the PostgreSQL queue listener and #6768 for the outbox, on the incoming side,
and it is core code, so the fix is shared by every store: keep the lane alive while the snapshot has rows left and
wait for the listener to drop to `BufferingLimits.Restart` (bounded by `ScheduledJobPollingTime`) instead of returning.
**This is the main hypothesis for the inbox-recovery perf plan (section 4).**

Smaller things in the same code: `remaining -= pageSize` (`DestinationRecovery.cs:92`) rather than the claimed count, so
a page partly lost to another node shortens the pass; and the recoverable count is a `count(*) ... group by received_at`
over every recoverable row every 5 s (`CheckRecoverableIncomingMessagesOperation.cs:24`), cheap only where P11's index
exists.

### P8. Inbox recovery claims one envelope per round trip (analogous)

- Base: `MessageDatabase.Incoming.cs:48-90`, one conditional `UPDATE` per envelope, each awaited, in one transaction.
  A page of 100 is 100 round trips plus begin/commit, after a separate `LoadPageOfGloballyOwnedIncomingAsync`.
  Used by SQL Server (and Polecat), MySQL, SQLite (and Fisher).
- Oracle: its own copy, same shape, `OracleMessageStore.Incoming.cs:534-565`.
- PostgreSQL: fine, one `WITH claimable AS MATERIALIZED (... FOR UPDATE SKIP LOCKED) UPDATE ... RETURNING`
  (`PostgresqlMessageStore.cs:739-787`).
- Base candidate: a virtual set-based claim. SQL Server can claim and load in one statement
  (`UPDATE TOP(@n) ... WITH (READPAST, ROWLOCK) ... OUTPUT inserted.*`), MySQL and Oracle with
  `SELECT ... FOR UPDATE SKIP LOCKED` + `UPDATE ... WHERE id IN (...)` in one transaction, SQLite with
  `UPDATE ... RETURNING` (SQLite 3.35+). Folding load and claim together removes the separate page query as well.
  The `InClaimOrder` deadlock guard (GH-5073) becomes unnecessary with SKIP LOCKED/READPAST.

### P9. Batched mark-as-handled: one statement per envelope (#6769a)

- Base: `MessageDatabase.Incoming.cs:527-597` appends one `UPDATE` per envelope to one `DbCommandBuilder` (one round
  trip, N statements, 3 parameters each). SQL Server, MySQL and SQLite use it as is. On SQL Server, a
  `MarkAsHandledBatchSize` above ~699 would cross the 2,100-parameter limit (default 100 is fine).
- Oracle: **worse**, one round trip per envelope inside a transaction (`OracleMessageStore.Incoming.cs:454-476`), and no
  deadlock retry (the base has `MarkAsHandledDeadlockRetry`).
- PR #6769 adds a protected virtual `markIncomingAsHandledAsync` and a PG override. The same set-based statement works
  on every dialect with an `IN (...)` list (`where id in (@p0..@pn) and received_at = @uri and status <> 'Handled'`), and
  SQL Server can reuse its existing `EnvelopeIdList` table type. So the default implementation in the base could become
  set-based with PG's `ANY(@ids)` as the override, instead of each provider adding one.

### P10. Envelope read allocations (#6769b)

The serializer part is core and covers all stores. The recovery reader adds more on top:
`Persistence/Wolverine.RDBMS/DatabasePersistence.cs:204-231` deserializes the body (which already carries message type
and destination), then overwrites `MessageType` from column 6 and allocates a new `Uri` from `received_at` (column 7) per
row, with an async `GetFieldValueAsync` per column. Every row of a recovery page has the same `received_at`, which the
caller already holds as a `Uri` (`LoadPageOfGloballyOwnedIncomingAsync(listenerAddress, ...)`). Small, shared, one fix.

### P11. Inbox indexes the recovery and cleanup queries need

| Query | PG | SS | My | Or | Lite |
|---|---|---|---|---|---|
| Recoverable count / page (`status='Incoming' and owner_id=0 [and received_at=@a]`) | `idx_..._recover` partial (`Schema/IncomingEnvelopeTable.cs:76`) | filtered (`:68`) | none; `idx_..._owner(owner_id)` matches every retained Handled row too, since marking sets `owner_id=0` | none | none |
| Expired handled (`status='Handled' and keep_until<=now`) | partial (`:86`) | filtered (`:78`) | `(status, keep_until)` (`:58`) | **none** | **none** |
| Due scheduled (`status='Scheduled' and execution_time<=now order by execution_time`) | partial (`:99`) | filtered (`:89`) | none | none | none (and `datetime(execution_time)` wraps the column, `SqliteMessageStore.cs:530`) |
| Orphan sweep (`owner_id in (...)`) | partial | filtered composite | `owner_id` | `owner_id` | none |

MySQL, Oracle and SQLite (Weasel `IndexDefinition` there has no predicate support, per the comments) can still get
composite indexes with the status leading: `(status, owner_id, received_at)` serves the recoverable count and page,
`(status, execution_time)` the scheduled poll, `(status, keep_until)` the cleanup (MySQL already has this one). Without
them each 5-second recovery poll on those databases is a scan of an inbox dominated by retained Handled rows, which is
exactly what GH-4316 fixed for PG and SQL Server.

### P12. Outbox recovery index

PG and SQL Server have `idx_outgoing_recover(destination) where owner_id = 0`. MySQL and Oracle only `owner_id`
(`MySql/.../Schema/OutgoingEnvelopeTable.cs:42`, `Oracle/.../Schema/OutgoingEnvelopeTable.cs:43`), fine-ish because the
outbox is usually small. SQLite has no owner index at all (`Wolverine.Sqlite/Schema/OutgoingEnvelopeTable.cs`), so
`select distinct destination ... where owner_id = 0` scans the outbox every poll. A composite `(owner_id, destination)`
for the three is cheap.

### P13. SQLite `lower(id)` comparisons defeat the primary key (bug, performance)

The SQLite inbox/outbox ids are `TEXT PRIMARY KEY`; wrapping the column in `lower()` prevents the index from being used,
so each of these is a full table scan, and SQLite runs every write under one database-wide lock:

- durable pop duplicate probe: `Wolverine.Sqlite/Transport/SqliteQueueListener.cs:564` (inbox scan on every pop; the
  comment at `:458-470` believes it is a primary key lookup).
- outbox delete after every successful durable send: `SqliteMessageStore.cs:503`; outbox recovery claim/discard `:491-492`.
- `deleteManyAsync`: `SqliteMessageStore.cs:343`; scheduled promotion `:566`; message-id lists `:950`.
- SQLite queue sender moves from the outbox: `Transport/SqliteQueueSender.cs:57-58, 66-67, 78, 224, 282` (two outbox
  scans per message sent to a SQLite queue).
- durability pass: `SqliteMessageStore.DurabilityPass.cs:125, 248`.

The `lower()` exists because ids reach SQLite in two spellings (queue tables hold lower-case "D" text from string
parameters; Microsoft.Data.Sqlite renders a `Guid` parameter differently, per the comment at
`SqliteQueueListener.cs:543-546`). Either normalise the binding (always bind ids as lower-case strings, so plain
`id = @id` works) or add expression indexes `ON t(lower(id))`. Fisher inherits all of this through
`SqliteMessageStore`. This is the largest single cost I found on SQLite and it scales with inbox/outbox size, so it
matters most during recovery of a large backlog.

### P14. Unbounded statements in the background sweeps

- Orphan release: `ReleaseOrphanedMessagesCommand.cs:243-256` falls back to one unbounded `UPDATE` when
  `BatchedReleaseOwnershipSql` is null and the store does not release by key. Oracle returns null
  (`OracleMessageStore.cs:434`); SQLite inherits the base null (`MessageDatabase.cs:629`). Releasing a crashed node's
  1M rows is then one statement (and on SQLite one write lock for its whole duration). PG/SS/My are bounded.
- Expired-handled cleanup: Oracle returns null from `BatchedDeleteExpiredHandledEnvelopesSql` (`OracleMessageStore.cs:425`),
  so the cleanup is one unbounded delete, and with no keep_until index (P11) a full scan. (Moot today because of P15.)

### P15. Oracle: Handled rows get `keep_until = NULL` and are never deleted (correctness bug, needs a test)

`OracleMessageStore.MarkIncomingEnvelopeAsHandledAsync(Envelope)` (`OracleMessageStore.Incoming.cs:379-391`, value at
`:386`) and the batch overload (`:454-476`, value at `:468`) bind `keep_until` from `envelope.KeepUntil`. Every other
store computes `now + Durability.KeepAfterMessageHandling` (`MessageDatabase.Incoming.cs:422, 530`), and Oracle's own
in-transaction path takes the computed value from its caller (`:412-430`). `Envelope.KeepUntil` is only set by
`Envelope.ForPersistedHandled` (`Wolverine/Envelope.cs:739`) or a `keep-until` wire header, so for an ordinary durable
receive it is null. The expired-handled delete is `status = 'Handled' and keep_until <= @now`
(`Durability/DeleteExpiredEnvelopesOperation.cs:24-26`), which never matches NULL. Expected effect: the Oracle inbox
keeps every handled row forever (DurableReceiver uses both overloads, `DurableReceiver.cs:356-360, 389`).
`OracleTests/OracleMessageStoreTests.cs:78-86` only checks the Handled count. A deterministic test: mark an envelope
handled through `IMessageInbox`, read `keep_until`, expect non-null; then advance and run the cleanup. The same two
methods also lack the GH-5423 `status <> 'Handled'` guard (P17) and the deadlock retry.

### P16. Oracle `ReassignIncomingAsync` matches on `id` alone (correctness bug under `IdAndDestination`)

`OracleMessageStore.Incoming.cs:509-532` updates `WHERE id = :id`; the base (`MessageDatabase.Incoming.cs:18-40`) and
every other Oracle incoming statement (`:187, 221, 243, 273, 371, 385, 422`) also match `received_at`. Under
`MessageIdentity.IdAndDestination` a fanned-out message has one inbox row per destination, so releasing one
destination's unclaimed copy (`DestinationRecovery.releaseIncomingAsync`, owner 0) also releases a copy another node is
running right now, which recovery can then claim and run again: a duplicate. GH-4701 class. Deterministic test: two rows
with one id at two destinations, both owned by node 5; reassign one to 0; the other must stay at 5.

### P17. Batched mark-as-handled lacks the GH-5423 guard

The single-envelope statement is `update ... where id = @id and received_at = @uri and status <> 'Handled'`
(`MessageDatabase.Incoming.cs:378`), because rewriting a row another execution already marked "erased the keep_until that
tells this execution's mark from the other's". The batch builder adds `status <> 'Handled'` only when the inbox is
partitioned (`:582-585`), so the coalesced path that DurableReceiver normally uses rewrites it. PR #6769's PG statement
follows the existing batch shape. Low severity (it extends retention; the handled-elsewhere check that reads keep_until
runs on the in-transaction path), but cheap to make consistent in the base while P9 is being done.

### P18. Who recovers (design note)

For a single database the durability agent family is "one `wolverinedb://default` agent on the leader"
(`Persistence/Wolverine.RDBMS/MessageDatabase.Agents.cs:9`). `RecoverIncomingMessagesCommand` hands what it claims to
the *local* listener circuit (`CheckRecoverableIncomingMessagesOperation.cs:71-91`). So with one database, every
recovered inbox message runs on the leader, whatever the cluster size; other nodes only help for database-queue
backlogs (they pop the queue table themselves) and with database-per-tenant (agents spread across nodes). Recovering
1M envelopes is therefore bounded by one node's handler capacity and by P7. Not a bug; it shapes the perf plan, and it
may be worth a follow-up: release recovered rows to whichever node listens, or let every listening node claim pages for
its own listener.

### P19. Listener over-pull without pacing (measure first)

SQL Server and SQLite listeners pop again immediately after any non-empty batch and do not look at the receiver's
depth; only `BackPressureAgent`, on the shared sweeper about every 2 s (`Wolverine/Transports/BackPressureAgent.cs:85-93`),
stops them once `QueueCount > BufferingLimits.Maximum`. At 10-20k pops/s the node can hold far more than `Maximum`
in memory, all owned by it, which is what a crash then leaves for orphan recovery (after `StaleNodeTimeout`, 1 minute).
PR #6766 measured this trade-off on PG (about 500 rows left per kill with its wait-for-room). Worth the same measurement
on SQL Server before deciding whether the shared helper belongs there too.

### Other notes

- Queue tables without the deterministic-ordering opt-in have no `timestamp` index on MySQL, Oracle and SQLite
  (`MySql/.../Transport/QueueTable.cs:38-48`, `Oracle/.../Transport/QueueTable.cs:36-49`,
  `Wolverine.Sqlite/Transport/QueueTable.cs:28-35`), so `ORDER BY timestamp LIMIT n FOR UPDATE SKIP LOCKED` sorts the
  whole queue per poll. GH-5192 made ordering the default for tables Wolverine creates, so this affects tables adopted
  from 6.x only.
- Inbox recovery pages have no `ORDER BY` (all `_findAtLargeEnvelopesSql`); `ListenerInboxRecovery` sorts by `SentAt`
  after loading, the agent path does not. Fine for throughput, relevant to anyone expecting FIFO after a crash.
- Marten/Polecat mark-as-handled inside the session (`Wolverine.Marten/FlushOutgoingMessagesOnCommit.cs:42`) rebuilds
  the statement per message, like the EF path the PR caches; minor.
- RavenDb and CosmosDb are outside this scope; #6768 already notes they keep one outbox page per pass.

### What could move into the shared RDBMS base

1. Set-based mark-as-handled (P9, P17) as the base default, PG `ANY` as override; Oracle joins the base shape.
2. Set-based claim, ideally claim-and-load in one statement (P8), as a base virtual with per-dialect SQL.
3. Inbox recovery pacing (P7): core, one change covers every store including Marten/Polecat/Fisher/EF.
4. Recovery reader allocations (P10).
5. Queue listener pacing (P1/P3) and the "probe only the batch" pattern (P2): the five listeners share no base class
   today; a small shared helper (pace on rows popped, wait for room) used by all five would stop the drift that
   produced P1-P3 in the first place.

Per-database only: P2's SQL, P4, P11/P12 indexes, P13 (SQLite), P14 bounds, P15/P16 (Oracle).

## 3. Proposed issues (not filed)

1. **MySQL and Oracle queue listeners pause 250 ms after every full batch**
   The MySQL (`MySqlQueueListener.cs:413`) and Oracle (`OracleQueueListener.cs:403`) listeners wait 250 ms after a full
   batch unless notified, so a durable queue backlog drains at most 4 × `MaximumMessagesToReceive` per second per
   listener (80/s by default). PostgreSQL has the same pause, fixed in #6766. Proposal: poll again at once while the
   receiver holds no more than `BufferingLimits.Restart`, as #6766 does, ideally through one shared helper, and pace on
   the number of rows popped rather than envelopes kept (the duplicate-discard case, which both listeners also have).
   Measure with KafkaPerfRig `db-queue-pop` (add Oracle) and an end-to-end drain.

2. **SQL Server, MySQL and Oracle durable pops scan the whole inbox on every poll**
   Each durable pop first runs `delete from queue where id in (select id from inbox where received_at = <address>)`
   (`SqlServerQueueSql.cs:95`, `MySqlQueueListener.cs:507`, `OracleQueueListener.cs:464`). No index serves
   `received_at` alone, so this scans the inbox including retained Handled rows; on PostgreSQL it was 115 ms of a 116 ms
   poll at 405k inbox rows (#6766). Since GH-5411 each pop already discards envelopes the inbox holds by probing only
   its own batch, so the pre-delete is redundant. Remove it, with a test that a duplicate is still discarded.

3. **Inbox recovery stops at the listener's buffer limit and waits a whole polling interval**
   `DestinationRecovery.RecoverIncomingAsync` returns as soon as the listener has no room for another page, and nothing
   claims more for that destination until the next recovery poll (`ScheduledJobPollingTime`, 5 s). With handlers slower
   than the claim loop this caps recovery near `BufferingLimits.Maximum` per poll (~200-300 msg/s per destination by
   default) however fast the handlers become once idle. `ListenerInboxRecovery` has the same shape. Proposal: wait for
   the listener to drop to `BufferingLimits.Restart` (bounded by the polling time) and continue the pass, as #6766 and
   #6768 do for the queue listener and the outbox. Core change; covers every store. Gate on the inbox-recovery bench.

4. **Inbox recovery claims each envelope with its own round trip on SQL Server, MySQL, Oracle and SQLite**
   The base `TryClaimIncomingAsync` (`MessageDatabase.Incoming.cs:48-90`) and Oracle's copy run one `UPDATE` per envelope;
   a page of 100 is 100+ round trips after a separate page query. PostgreSQL claims a page in one statement with
   `FOR UPDATE SKIP LOCKED`. Proposal: a base virtual for a set-based claim (ideally claim-and-load in one statement:
   `UPDATE TOP ... OUTPUT` on SQL Server, `SELECT ... FOR UPDATE SKIP LOCKED` + `UPDATE ... IN` on MySQL/Oracle,
   `UPDATE ... RETURNING` on SQLite), keeping the GH-5073 "only rows this node won" contract.

5. **Batched mark-as-handled: one statement per envelope on every database but PostgreSQL, one round trip per envelope on Oracle**
   The base batch (`MessageDatabase.Incoming.cs:527-597`) builds N `UPDATE`s; Oracle (`OracleMessageStore.Incoming.cs:454`)
   runs N round trips with no deadlock retry. #6769 makes PostgreSQL one statement. Proposal: make the set-based form the
   base default (`id IN (...) and received_at = @uri`, SQL Server via `EnvelopeIdList`, chunked under parameter limits),
   PG keeping `ANY(@ids)`, and bring Oracle onto it. Include the `status <> 'Handled'` guard the single-envelope path
   has (GH-5423), which the batch path omits unless the inbox is partitioned.

6. **Oracle: handled inbox rows are written with keep_until = NULL and never expire**
   `OracleMessageStore.MarkIncomingEnvelopeAsHandledAsync` (single and batch, `OracleMessageStore.Incoming.cs:386, 468`)
   binds `envelope.KeepUntil`, which is null for an ordinary durable receive, instead of
   `now + KeepAfterMessageHandling` as every other store does. The cleanup deletes `keep_until <= now`, which never
   matches NULL, so the Oracle inbox should grow without bound. Needs a deterministic test first (mark handled, assert
   keep_until is set; run the cleanup, assert the row goes). Fix together with the missing GH-5423 guard and deadlock
   retry on the same methods. Bug: auto-queue for a fix PR per the 12/12 rule once the test confirms it.

7. **Oracle: ReassignIncomingAsync releases every destination's copy of a message**
   `OracleMessageStore.Incoming.cs:509-532` matches `WHERE id = :id`; the base and every other Oracle inbox statement
   also match `received_at`. Under `MessageIdentity.IdAndDestination`, releasing one destination's unclaimed copy to any
   node also releases a copy another node is running, which recovery can claim and run again. Deterministic test: two
   rows with one id at two destinations owned by node 5; reassign one to 0; the other must stay owned by 5.

8. **SQLite: lower(id) comparisons turn primary key lookups into table scans**
   The SQLite store and queue transport compare `lower(id)` throughout (durable pop probe `SqliteQueueListener.cs:564`,
   outbox delete after every send `SqliteMessageStore.cs:503`, recovery claim `:491`, queue sender moves
   `SqliteQueueSender.cs:57-78`, and more), which SQLite cannot serve from the `TEXT PRIMARY KEY`, under the one
   database-wide write lock. Proposal: bind ids in one canonical lower-case text form everywhere so plain `id = @id`
   works (with a one-off normalising migration), or add `lower(id)` expression indexes. Fisher inherits it. Measure
   send and recovery throughput against inbox/outbox size before and after.

9. **MySQL, Oracle and SQLite inbox lack the indexes recovery and cleanup queries use**
   PostgreSQL and SQL Server got partial/filtered `recover`, `keep_until` and `scheduled` indexes in GH-4316/GH-4318/
   GH-5346. MySQL lacks recover and scheduled, Oracle all three, SQLite all three (plus an owner index); the outbox
   recovery index is missing on SQLite. Without predicates in those providers, composite indexes with the status leading
   do the same job: `(status, owner_id, received_at)`, `(status, execution_time)`, `(status, keep_until)`, and
   `(owner_id, destination)` on the outbox. Schema change on first start; check migration cost on large tables.

10. **Oracle and SQLite release a dead node's rows in one unbounded statement**
    `BatchedReleaseOwnershipSql` returns null on Oracle and SQLite, so `ReleaseOrphanedMessagesCommand` releases all of a
    dead node's inbox/outbox rows in one `UPDATE` (GH-3971 measured 82k rows / 368 ms on PG before bounding it); Oracle's
    expired-handled cleanup is unbounded too. Proposal: bounded forms (`FETCH FIRST`/`ROWNUM` subquery on Oracle,
    `rowid IN (select ... limit n)` on SQLite).

11. **Oracle durable pop runs three round trips per envelope**
    `OracleQueueListener.cs:506-551` deletes, probes and inserts each popped envelope separately (~302 round trips for
    a batch of 100). Proposal: `DELETE ... IN`, one probe, `INSERT ALL` (already used by the Oracle outbox, GH-4369).
    Lower priority (Oracle is lower priority per standing guidance); fold into issue 1 or 2 if someone is in that file.

12. **Inbox recovery runs entirely on the durability agent's node (design discussion, not a bug)**
    For a single database every recovered inbox envelope is handed to the agent node's own listener, so recovery after a
    crash is bounded by one node regardless of cluster size. Worth a conversation with Jeremy after the bench numbers:
    release to any listening node, or let each listening node claim pages for its own listener.

Not proposed as issues: P5 (covered by #6767 in the shared base), P6 (covered by #6768), P10 (small; fold into
#6769's follow-up if wanted), P17 (folded into issue 5), P19 (measure first, under section 4).

## 4. Performance and throughput test plan: recovering inbox messages

### Goals

1. Measure how fast Wolverine recovers a persisted inbox backlog after a crash, per database, per endpoint type, and
   with one vs several nodes, so there are numbers behind any recovery change (CLAUDE.md: "No perf claim without rig
   numbers").
2. Test hypotheses H1-H6 below, each tied to a finding above.
3. Give a before/after harness for tiz-sharp's PRs and the follow-up issues, with two independently built worktrees.

### Hypotheses to confirm or refute

- **H1 (P7)**: with handlers slower than the claim loop, recovery throughput is capped near
  `BufferingLimits.Maximum / ScheduledJobPollingTime` per destination, and rises with `BufferingLimits` or a shorter
  polling time rather than with handler speed.
- **H2 (P8)**: on SQL Server/MySQL/Oracle/SQLite the per-envelope claim is a visible share of recovery time; PostgreSQL's
  claim is not.
- **H3 (P18)**: with one database, adding nodes does not speed up recovery of a broker or local-queue backlog; with
  database-per-tenant it does.
- **H4 (P11)**: retained Handled rows slow the 5 s recoverable count and page queries on MySQL/Oracle/SQLite, not on
  PG/SQL Server.
- **H5 (P13)**: SQLite recovery and send throughput fall as the inbox/outbox grows.
- **H6 (P9/#6769)**: mark-as-handled cost is a large part of handler-side throughput during the drain.

### Scenarios

Backlog is created two ways:

- **Seeded (primary, for repeatability)**: the bench writes N inbox rows directly through the store's batched
  `StoreIncomingAsync(IReadOnlyList<Envelope>)` (or `COPY` on PG for 1M) with `status = 'Incoming'`,
  `received_at = <listener address>`, and either `owner_id = 0` (measures pure drain) or `owner_id = <a node number
  with no node row>` (adds orphan detection and release). Each envelope carries a ledger key, and the bench writes the
  matching `sent` ledger rows. This isolates recovery from the publish path and makes 1M rows feasible.
- **Natural (secondary, realism check)**: a producer floods a durable local queue (or cascades) while a gated handler
  holds the work, then the driver SIGKILLs the node, as the chaos rig does today. Broker listeners only leave about
  `BufferingLimits` rows per node, so large broker-listener backlogs come from the seeded form.

Matrix, PostgreSQL first:

| Axis | Values |
|---|---|
| Backlog | 10k, 100k, 1M envelopes (1M only for the cells that pass at 100k in reasonable time) |
| Retained Handled rows ("noise") | 0 and 1M (emulates `KeepAfterMessageHandling` at high throughput; needed for H4) |
| Owner at start | 0 (drain only) and dead node (detection + orphan release + drain) |
| Nodes | 1, 3 (5 for the tenancy cells) |
| Endpoint | durable local queue; RabbitMQ durable listener; database queue with the backlog in the **inbox** (recovery path) and, as a separate cell, in the **queue table** (pop path, the #6766 shape) |
| Tenancy | off; database-per-tenant with 2 and 4 tenant databases (rig's `CHAOS_TENANTS`, extended past two) |
| Handler | 0 ms (ledger insert only) and 20 ms (slower than the claim loop; needed for H1) |
| Settings | defaults; then `BufferingLimits(10000,5000)`; `ScheduledJobPollingTime=1s`; `RecoveryBatchSize=500` (one change at a time) |

Do not run the full cross product. Core PostgreSQL set: backlog {10k, 100k} × nodes {1, 3} × endpoint {local, rabbit,
pgqueue-inbox} × handler {0, 20 ms}, defaults, no noise = 24 cells. Then 1M for the 1-node local and pgqueue-inbox
cells, noise on for 100k local, tenancy {2, 4} for 100k local with 3-5 nodes, and the settings sweep on 100k local
20 ms. About 40 cells.

Other databases (after PostgreSQL, as docker-compose allows): SQL Server (compose `sqlserver`, 1434), MySQL (compose
`mysql`; mind `max_connections`, see memory note), Oracle (compose `oracle`, gvenzl 23 slim, slow to start), SQLite (one
node, `CHAOS_STORE=sqlite`, file in `CHAOS_DIR`). For each: backlog {10k, 100k} × nodes {1, 3 (not SQLite)} × endpoint
{local, own db queue inbox} × handler {0, 20 ms}, plus noise 1M at 100k local. About 12-16 cells each.

Outbox sibling cell (for #6768 and P6): seeded outbox backlog of 20k/100k for one destination (RabbitMQ queue and a
database queue), one node, defaults. Small, but it lets the same harness confirm #6768 on every database.

### Metrics

From the ledger (existing chaos-rig report, kept):
- lost (sent with no work row), duplicated (two work rows), stuck (inbox rows still Incoming/Scheduled at the end),
  outbox rows left. Every cell must report these; a fast cell with duplicates or losses is a failed cell.

New, from a 1 s sampler in the bench driver:
- time to first handled message after start (or after the kill), which includes agent assignment and, for dead-owner
  cells, `StaleNodeTimeout` + orphan sweep;
- time to drain (first to last handled), overall messages/s, and messages/s per tenth of the backlog (first tenth vs
  last tenth, as #6766 reported) to show slowdown as the inbox changes shape;
- per-node handled counts (H3);
- recovery passes and pages from the `Successfully recovered {Count}` / `Unable to recover ... BufferingLimits` log
  lines (H1 shows up as one "unable to recover" line per poll);
- inbox size over time by status.

Database side, sampled before/after and every 5 s:
- container CPU and memory (`docker stats --no-stream`);
- PostgreSQL: `pg_stat_statements` top statements by total time (reset per run), `pg_stat_activity` wait events,
  `pg_locks` waits, deadlocks from `pg_stat_database`;
- SQL Server: `sys.dm_os_wait_stats` deltas (LCK_%, PAGELATCH_%), `sys.dm_exec_query_stats` top statements,
  deadlock count;
- MySQL: `performance_schema.events_statements_summary_by_digest`, `Innodb_row_lock_waits/time`, deadlocks
  (`SHOW ENGINE INNODB STATUS`);
- Oracle: `v$sqlstats` top statements, `v$system_event` enqueue waits;
- SQLite: busy timeouts from the logs (no server stats).

App side: `dotnet-counters` (CPU, GC heap, allocation rate, thread pool queue) per node, and connection pool use.

### Rig changes

Extend `src/Testing/DurabilityChaosRig` rather than start a third rig; it already has the ledger, the five stores, the
queue transports, tenancy, process control and schema hygiene.

1. New driver role `recover [backlog] [workers] [seed]` (or `CHAOS_MODE=recover`): drop and recreate schemas as today;
   seed the backlog and ledger; optionally seed Handled noise; start the workers; run the sampler until the ledger is
   clean or stalls; write `timeline.csv` (t, handled per node, inbox by status, db cpu) and `summary.json`; print the
   existing report. `CHAOS_FAULTS=` (empty) by default; a `kill` after X% drained is a later variant.
2. A per-store seeder in `Db.cs` (five dialects; PG via `COPY`/binary import, others via the batched
   `StoreIncomingAsync` in chunks). Bodies built with `EnvelopeSerializer.Serialize` so recovery reads real envelopes.
3. Knobs, recorded in `summary.json`: `CHAOS_BACKLOG`, `CHAOS_BACKLOG_OWNER=0|dead`, `CHAOS_BACKLOG_TARGET=local|rabbit|dbqueue-inbox|dbqueue-table`,
   `CHAOS_HANDLED_NOISE`, `CHAOS_BUFFER=max,restart`, `CHAOS_POLL_MS`, `CHAOS_RECOVERY_BATCH`, `CHAOS_MAX_RECEIVE`,
   `CHAOS_DEFAULT_TIMINGS=1` (the worker currently forces `StaleNodeTimeout=10s` and `ScheduledJobPollingTime=1s`,
   `Node.cs:326-330`; the bench must run Wolverine's defaults unless a cell says otherwise).
4. Database stat collectors per store (the SQL above), behind an interface, run from the driver over its own direct
   connection.
5. Tenancy: allow more than two tenant databases (`Tenancy.cs` hard-codes red/blue) so the agent spread can be measured.
6. A micro-lane in `src/Testing/KafkaPerfRig`, next to `DbQueuePopLane`: `inbox-recovery-claim`, timing
   `LoadPageOfGloballyOwnedIncomingAsync` + `TryClaimIncomingAsync` per page and a full claim of a seeded 10k backlog
   with no handler, per store (`RIG_STORE`, adding oracle and sqlite). This is the honest instrument for H2 and issue 4,
   for the same reason the outbox-store lane exists: an end-to-end cell would bury one method's round trips.
   Same for mark-as-handled (issue 5): time `MarkIncomingEnvelopeAsHandledAsync(IReadOnlyList)` at batch sizes 1, 20, 100.

### Before/after method

- Never stash. Two (or more) worktrees under `~/code/_wolverine_worktrees`, each built independently with
  `MSBUILDDISABLENODEREUSE=1 dotnet build src/Testing/DurabilityChaosRig -c Release` (and `-p:InvariantGlobalization=false`
  for SQL Server cells, per the KafkaPerfRig README):
  - `base`: `origin/main` pinned to one SHA for the whole campaign;
  - one worktree per PR head (`gh pr checkout 6766` etc. inside the worktree), and one `combined` worktree with
    #6766 + #6768 + #6769 merged locally (scratch branch, never pushed).
- The rig code itself must be identical in every worktree: commit the rig changes first on their own branch, and
  build each "after" as that rig branch merged with the PR, so only product code differs.
- Interleave A/B/A/B per cell, flipping the order each pair, three pairs per cell (five for gaps under 15%). Report
  medians and the range. Drop the schemas and reset `pg_stat_statements` between runs; note other running containers
  (the KafkaPerfRig README's emulator lesson).
- Expected, and worth confirming as controls: #6766 changes only the database-queue pop path, so the `dbqueue-table`
  cells should move and the inbox-recovery cells should not; #6768 moves only the outbox sibling cell; #6769 should
  raise handler-side throughput in every drain cell where handlers are fast (H6); #6767 is correctness, so run it as a
  chaos round instead (pooled `DbContext`, 50% first-attempt failures, `RetryTimes(5)`, SQL Server EF and PG EF) and
  compare duplicate/stuck counts, not throughput.
- Later, the same harness gates issues 3, 4, 5, 8 and 9: each gets its own before/after pair on its own cells.

### Order of work and effort

| Step | What | Estimate |
|---|---|---|
| 1 | Rig changes 1-4 for PostgreSQL only (recover role, PG seeder, sampler, PG stats, default timings) | 1.5-2 days |
| 2 | PostgreSQL core set (24 cells) on `base`, sanity-check H1/H3, then 1M / noise / tenancy / settings cells | 1 day machine time, 0.5 day analysis |
| 3 | Before/after for #6766, #6768, #6769 and combined on the PG cells they touch | 1 day machine time |
| 4 | KafkaPerfRig claim and mark lanes, all five stores | 0.5-1 day |
| 5 | Seeders and stats for SQL Server, MySQL, Oracle, SQLite; their cell sets | 2-3 days (Oracle startup and SQLite single-writer quirks are the risk) |
| 6 | Write-up: numbers into the rig README ledger and the relevant issues | 0.5 day |

Roughly 6-8 working days end to end, with a useful PostgreSQL-only answer (H1, H3, and the PR before/after) after
steps 1-3, about 3-4 days. Machine contention matters: run one database's cells at a time with the other compose
services stopped, and keep under the three-full-gates limit if any gate runs alongside.

### Risks and caveats

- One laptop: database, nodes and driver share CPU; absolute numbers are only comparable within one session and one
  pair of builds, as the README already warns.
- Seeded rows skip the publish path; the natural-crash cells are the check that the seeded shape is representative.
- 1M-row cells on MySQL/Oracle/SQLite may take hours before the index issue (9) is fixed; cap them by time and report
  the rate rather than waiting for the drain.
- Dead-owner cells depend on `StaleNodeTimeout` (1 minute by default); report detection time separately from drain time.
