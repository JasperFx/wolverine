# GH-5695: per-group ordering for partitioned messages with several handler types

Investigation only. No production code, no PR, no issue comments. Code read on `origin/main` at `4a1be49e5`
(7.0.0-beta.2). A throwaway spike ran in a detached worktree; its file and output are listed under "Spike" at the end.

## Summary

- **Today nothing names a target chain on an envelope.** The chain that runs is decided by *where* the envelope
  is received: the chain bound to that endpoint (`HandlerGraph.resolveHandlerFromGroup`, `HandlerGraph.cs:360-400`).
  Separated and sticky handlers both work that way: each handler type's chain is bound to its own local queue, and
  local routing sends one envelope per queue. There is no header or `Envelope` property for "run this chain".
- **Recommended design: expand inside the slot's execution lane, not at publish time.** Leave the sender alone (one
  envelope per message to the slot, as now). When the slot's single-worker lane picks up an envelope of a message
  type with more than one handler type, it splits it into one copy per handler type and runs the copies there and
  then, one after the other, before the lane takes its next envelope. Each copy carries a header naming its handler
  type, and a new slot executor dispatches on that header to the chain's own executor (`HandlerGraph.HandlerForChain`
  already exists, `HandlerGraph.cs:609`).
  - Contiguity comes for free: a lane is a `Block<Envelope>` with one worker (`ShardedExecutionBlock.cs:34`), so no
    other message of the group can run between the copies, however many publishers there are.
  - Messages from outside the process, envelopes recovered from before an upgrade, and old-version senders during a
    rolling deploy all arrive as one envelope and get expanded the same way. Publish-time expansion would need a
    second mechanism for all of these.
  - Each copy gets its **own envelope id**, derived deterministically from the original id and the handler type. Copies
    share a destination (the slot), so a shared id would collide in the inbox under both `IdOnly` and
    `IdAndDestination`. Deterministic ids make re-expansion after a crash idempotent.
  - On a **durable** slot the copies are stored as ordinary incoming rows before they run, and the original is then
    marked handled. A copy that leaves the lane (scheduled retry, requeue, dead letter) needs a row of its own. **No
    schema change**: the target is a header, which the envelope body already persists.
- **Ordering:** copies of message 1 run A then B, then message 2's copies. Inline retries hold the group, as now.
  Dead lettering one copy moves on to the next copy. A scheduled retry takes that copy out of line. These are today's
  documented single-handler semantics (`docs/guide/messaging/partitioning.md:140-157`), applied per copy. The big
  difference from pre-7.0 is that A and B now commit separately: B failing no longer rolls back A, and replaying B's
  dead letter re-runs only B.
- **Global partitioning has the same problem, and #5763's refusal does not cover it.** The spike shows a globally
  partitioned message type with two handler types starting fine and running two messages of one group
  **concurrently, out of order**, in the same handler type. The same lane-level expansion applies to global
  companion queues unchanged. Native-ack global partitioning is harder and should come later.
- **The spike found three adjacent problems** (details under question 3):
  1. A local partitioned topology silently never runs a `BatchMessagesOf<T>()` batch when `T` also has an ordinary
     handler.
  2. Two global topologies matching one message type run every handler twice.
  3. `PartitionProcessingByGroupId()` on an ordinary listener has the same silent fan-out as global topologies.
- **Size:** roughly a medium feature, in 3-4 phases (sketch below). It fits 7.0 GA without breaking changes if
  expansion becomes the default only where today's behaviour is "refused at startup" (local and external sharded
  topologies), and is opt-in for global topologies and for chains made sticky on purpose.

---

## 1. Today's mechanism

### Routing to the slot
- `PublishToPartitionedLocalMessaging` builds a `LocalPartitionedMessageTopology` of N local queues
  (`MessagePartitioningRules.cs:45-56`). Each slot is marked `UsedInShardedTopology`, made exclusive, and given
  `GroupShardingSlotNumber` (`PartitionedMessageTopology.cs:112-123`). The default is `PartitionSlots.Five`
  (`LocalPartitionedMessageTopology.cs:11`).
- Routing: `ExplicitRouting` yields the topology's `ShardedMessageRoute` (`WolverineRuntime.Routing.cs:123-129`).
  It is terminating (`:140`), so `LocalRouting` (`:150-191`) never runs for that message type, and the handler-type
  queues and the batch queue get nothing.
- `ShardedMessageRoute.CreateForSending` computes the slot from the group id and returns **one** envelope
  (`ShardedMessageRoute.cs:19-26`). `IMessageRoute.CreateForSending` returns exactly one envelope per route
  (`IMessageRoute.cs:12`, `MessageRouter.cs:79-89`).

### Inside a slot
- A slot has `PartitionSlots` lanes, and each lane is a single-worker block (`ShardedExecutionBlock.cs:31-35`).
  `PostAsync` hashes the group id to a lane (`:305-325`). Deserialization runs ahead of the lanes but hands envelopes
  over in arrival order (`:94-118`). "The slot" in the issue is really "the lane of the slot that the group hashes
  to", which other groups share.
- `HandlerPipeline` caches one executor per **message type** per endpoint (`HandlerPipeline.cs:52`, looked up at
  `:442`). Whatever chooses a chain per envelope therefore has to live inside the executor, not in `BuildFor`.

### Choosing a handler at an endpoint
- `ExecutorFactory.BuildFor(messageType, endpoint)` (`Wolverine.ExecutorFactory.cs:41-73`), in order:
  1. a batch member (`:45-46`, `HandlerGraph.ResolveBatchMember`, `HandlerGraph.cs:572-599`);
  2. `PartitionedMessageReRouter` when the message type is in a local or external sharded topology, the endpoint is
     not a slot, and (since #5763) no chain of the message type is bound to it (`:48-57`);
  3. `Handlers.HandlerFor(messageType, endpoint)` (`:59`).
- `resolveHandlerFromGroup` (`HandlerGraph.cs:360-400`) picks the chain bound to the endpoint, or the only unbound
  chain. Failing those, from a slot (`UsedInShardedTopology`) or from any non-local endpoint, it returns a
  `FanoutMessageHandler` to the handler types' queues (`:381-385`), and otherwise a fan-out to the non-sticky queues
  (`:391-397`).
- `FanoutMessageHandler.HandleAsync` sends a copy to each queue and returns (`FanoutMessageHandler.cs:22-40`). The
  slot's lane is released at once, which is why ordering is lost even without the loop.
- `PartitionedMessageReRouter` sends the message back to the slot from any other queue
  (`PartitionedMessageReRouter.cs:18-29`). Before #5763 that included the handler-type queues, which caused the loop.
- `MultipleChainInvoker` (`Wolverine.ExecutorFactory.cs:30-34`, `MultipleChainInvoker.cs:44-58`) is the in-process
  precedent for "run every chain one after another, each in its own scope and transaction, in discovery order". It
  is used only by `InvokeAsync`, never by a listener.

### The #5763 refusal
- `HandlerGraph.AssertPartitionedMessagesHaveOneHandlerType` (`HandlerGraph.cs:415-430`) is called at
  `WolverineRuntime.HostService.cs:1394`, after `AssertOneChainPerEndpoint` (`:1391`). It refuses any group with two or
  more chains that `MessagePartitioning.TryFindTopology` matches. `TryFindTopology` looks only at
  `ShardedMessageTopologies` (`MessagePartitioningRules.cs:301-305`), so:
  - it covers local topologies and external sharded topologies (`AddPublishingTopology`, `:32-36`);
  - it does **not** cover `GlobalPartitioned` topologies, which live in `GlobalPartitionedTopologies` with their
    companion local topology held privately (`GlobalPartitionedMessageTopology.cs:146-176`);
  - it does **not** count a `BatchMessagesOf<T>()` batch as a member, since a batch is not a chain;
  - it does not cover `PartitionProcessingByGroupId()` on an ordinary listener.

### Does an envelope name its target chain?
**No.** `EnvelopeConstants` (`EnvelopeConstants.cs:5-42`) and the `Envelope` properties have nothing of the kind.
The target is implicit in `Envelope.Destination` plus the chain bound there (`chain.Endpoints`). That holds for
separated handler-type queues (bound by local routing) and for sticky handlers (`Endpoint.RegisterStickyMessageHandler`
and `[StickyHandler]` both bind the chain, `HandlerGraph.cs:306-314`). The closest existing helpers are
`HandlerGraph.ChainFor(messageType, handlerType)` (`:278`), `HandlerForHandlerType` (`:296-304`) and `HandlerForChain`
(`:609`). Any new target has to be a header. That needs no wire or schema change: `ToDeliveryOptions` carries headers
(`Envelope.Internals.cs:624-637`), and the durable body keeps them.

## 2. The expansion design

### Where: in the slot's lane, on receipt
Expanding at publish time looks attractive for durability, because the copies would be written in the publisher's
outbox transaction. It has three problems:
- **Contiguity is not guaranteed.** Copies from two concurrent publishers can interleave as `A1, B1, B2, A2`, and then
  handler A sees 1 before 2 while handler B sees 2 before 1. Pre-7.0 could never do that.
- **It does not reach envelopes that arrive whole:** external senders, the re-router's relay from external listeners
  (`ExecutorFactory.cs:48-57`), recovered pre-upgrade rows, and old-version nodes during a rolling deploy. All of these
  would still need receive-side expansion.
- **The routing API returns one envelope per route**, so it would have to return N `ShardedMessageRoute`s per message
  type.

Receive-side, in-lane expansion handles all of these with one mechanism.

### Mechanics
1. **New slot executor.** `BuildFor(messageType, slot)` returns a `PartitionedGroupExecutor` (name illustrative) when the
   endpoint is a slot and the group has more than one member. It holds an `ImHashMap<string, IExecutor>` from
   handler-type key to that chain's executor (per CLAUDE.md, `ImHashMap`, pre-populated at build). This check goes
   *before* the re-router and `HandlerFor`. The slot never gets a chain bound to it, so `AssertOneChainPerEndpoint`
   needs no change, contrary to the README's guess.
2. **The envelope has the header** (`wolverine-handler-type`, name illustrative): dispatch to that executor. Retries,
   requeues and recovered copy rows all come back through here.
3. **The envelope has no header** (a fresh message): build the copies and return an `ExpandAndRunContinuation`. Inside
   the lane it will:
   - (durable) store the copies as incoming rows owned by this node, then mark the original handled;
   - run each copy with `pipeline.InvokeAsync(copy, channel)` in order, awaiting each one, so the lane stays occupied
     until the last copy has settled (succeeded, dead-lettered, discarded or scheduled out).

   The continuation runs inside `HandlerPipeline.InvokeAsync` (`HandlerPipeline.cs:120-121`), which is inside the
   lane's single worker, so nothing else in that lane runs meanwhile.
4. **Copies must not be re-posted to the block.** Posting would put them at the back of the lane, behind later
   messages of the same group, and break contiguity.

### Copy identity
- **One id per copy, derived deterministically** (a name-based GUID from original id + handler-type key).
- A shared id with a discriminator does not work. The inbox key is `id` (`IdOnly`, the default,
  `DurabilitySettings.cs:177`) or `(id, received_at)` (`IdAndDestination`, `:72-85`). All copies share
  `received_at` = the slot, so they collide either way. Putting the discriminator into the destination URI would break
  recovery, which selects rows by `received_at = <listener address>` (`PostgresqlMessageStore.cs:172-173`).
- Eager idempotency stores the handled row under the envelope's own id
  (`MessageContext.AssertEagerIdempotencyAsync`, `MessageContext.cs:137-163`). Per-copy ids give each handler type its
  own handled row, which is what we want.
- Deterministic ids make a crash between "store copies" and "mark original handled" safe. The recovered original
  re-expands to the same ids, the insert is a duplicate, and the expander treats that as "already expanded": it marks
  the original handled and leaves the copies to recovery. That avoids a new atomic store operation on every message
  store (PostgreSQL, SQL Server, MySQL, Oracle, SQLite, RavenDB, Cosmos DB and the delegating/tenanted wrappers). The
  cost is one batched insert per expanded message, and only for groups with more than one member.
- Copies keep `ConversationId`, `CorrelationId`, `GroupId`, `TenantId` and `SagaId`, and set `ParentId` to the
  original id. A handler that reads `Envelope.Id` sees the copy id. That already happens in 7.0, where local routing
  gives each handler-type queue a fresh envelope (`WolverineRuntime.HostService.cs:1031-1033`).

### Contiguous expansion
This follows from where the expansion runs (above). Two caveats are inherited, not introduced:
- groups that hash to the same lane wait behind the whole expansion. Today they wait behind one handler; pre-7.0 they
  waited behind one combined chain;
- crash recovery loads incoming rows with no `ORDER BY` (`PostgresqlMessageStore.cs:172-173`), so ordering after a
  crash is already best-effort today. That is pre-existing and worth a line in the docs.

### Durable and buffered slots
- **Buffered:** no persistence. The copies run inline, and a scheduled retry of a copy goes through the in-memory
  scheduler back to the slot carrying its header. A crash loses in-flight work, exactly as it does today.
- **Durable:** as above. The copies are real inbox rows, so the `DurableReceiver` machinery (complete, schedule,
  dead-letter, requeue) acts on the copy's own row. Risks: `DurableReceiver` per-envelope bookkeeping (latch/drain,
  `AlsoReleaseIncomingAt`), and the in-memory idempotency guard (`IIncomingIdempotencyGuard`) on native-ack endpoints.
  Both need a careful read before coding.

### Messages from outside the process
- **Local topology:** an external listener receiving the type re-routes it to the slot as one envelope
  (`ExecutorFactory.cs:48-57`), and the slot expands it. Nothing extra is needed.
- **External sharded or global slot:** the envelope lands in that listener's or companion queue's lane and expands
  there. See question 3.
- Envelopes persisted to a handler-type queue before an upgrade still run their bound chain there (#5763's
  `HasChainBoundTo`).

### Batching and sagas
- **Batch.** Treat the batch as one more member: one copy targets the batch's handler (`BatchingOptions.BuildHandler`),
  which accepts it into the batcher and returns. Assembled `T[]` batches already go back to the topology's slots by
  group id (`ExecutionSlots`, `WolverineRuntime.HostService.cs:1252-1266`, `BatchingOptions.cs:275-300`). A batch
  cannot be strictly ordered against its siblings, because it waits for its window. Document that it is "sequenced on
  the slot, not in publish order".
  - **This also fixes a bug found in the spike.** Today a topology element type with an ordinary handler *and*
    `BatchMessagesOf<T>()` never runs the batch. `ExplicitRouting` is terminating, so `T` never reaches the batch
    queue, and `ResolveBatchMember` returns null on a slot (`HandlerGraph.cs:577-586`). The #5763 refusal doesn't
    catch it because a batch isn't a chain.
- **Sagas.** A saga chain is one member and gets its own copy, so saga load, save and concurrency run in its own
  transaction. Two sagas on one message are two members. Inferred grouping by saga id
  (`MessagePartitioningRules.GroupsBySagaId`, `:215`) is unaffected, since copies keep the group id and saga id.

## 3. Global partitioning

**Yes, the same problem exists, and it is unguarded today.**
- A global topology bridges each external slot into a companion local queue, `global-<base>N`
  (`GlobalPartitionedReceiverBridge.cs:43-57`). That queue is a `LocalPartitionedMessageTopology` slot (so
  `UsedInShardedTopology`), created privately by `SetExternalTopology` (`GlobalPartitionedMessageTopology.cs:146-176`).
  The local shortcut goes straight to it when this node owns the slot (`GlobalPartitionedRoute.cs:59-69`).
- At the companion queue, `resolveHandlerFromGroup` fans out to the handler-type queues (`HandlerGraph.cs:381-385`).
  `TryFindTopology` doesn't see global topologies, so there is no re-router (no loop) and no refusal.
- **Spike result:**
  - `global_topology_two_handler_types_starts_and_loses_group_sequencing`: the host starts. Two messages of group `g1`
    ran in handler A **concurrently and out of order**: one run logged "A start 2, A end 2" while A for message 1 was
    still sleeping; the other logged "A start 1, A start 2" together. Per-group sequencing is lost silently, even
    within one handler type.
  - The existing green test `global_partitioning_with_separated_handlers.cs` deliberately starts this configuration.
  - `sticky_handlers_with_global_partitioning.cs` (GH-2303) tests the modular-monolith pattern of sticky handler-type
    queues plus global partitioning. **Users rely on this configuration today, so refusing it now would be breaking.**
- **The fix applies unchanged:** the companion queue's lanes expand exactly like a local slot. Global forces durable
  by default, so the durable path matters most there. Make it **opt-in** for global, because it moves sticky handlers
  off their own queues and changes behaviour for working apps. At minimum add a startup **warning** for global +
  several handler types.
- **Native-ack global** (`ProcessInParallelWithNativeAcks`) has no companion queue. The external slot's own receiver
  shards by group. Expansion there would need the broker delivery's ack held until every copy settles, and a
  retry/dead-letter story for copies that have no inbox row. Leave it out of the first phases and refuse or warn for
  it.
- **External sharded topologies** (`PublishToShardedRabbitQueues` and the like) are in `ShardedMessageTopologies` and
  are refused today. Their listener lanes can expand the same way: durable through `DurableReceiver`, buffered with
  ack-at-receipt. Native ack has the same caveat as above.
- **`PartitionProcessingByGroupId()` on any listener** (no topology) fans out the same way (`HandlerGraph.cs:381-397`)
  and silently loses ordering for multi-handler messages. The expansion is keyed on the lane, not the topology, so it
  could cover this too. It is a third scope decision.
- **A separate bug found in the spike:** `two_global_topologies_for_one_message_type_execution_count`. Two
  `GlobalPartitioned` topologies matching one message type (the docs' "modular monolith" point 3,
  `partitioning.md:719`) run **each handler twice**: "A 7" twice and "B 7" twice for one publish. Each topology gets
  its own envelope, and each companion queue fans out to every handler type. The existing test only asserts
  `Handled == true`, so it misses this. It needs its own issue.

## 4. Ordering semantics

With expansion, the lane runs `M1→A, M1→B, M2→A, M2→B` strictly in sequence. Member order is fixed per message type;
use discovery order, as `MultipleChainInvoker` does, or sort by handler-type name for stability (a decision below).

| Event on copy M1→A | What happens |
|---|---|
| Inline retry (`RetryTimes`, `RetryWithCooldown`) | Holds the lane: M1→B, M2 and other groups on that lane wait. `RetryInlineContinuation` re-executes in place (`RetryInlineContinuation.cs:33-54`). Same as a single handler today. |
| Dead letter / discard | M1→A's copy row goes to the DLQ; the lane moves on to M1→B, then M2. Today's documented "dead lettering releases the group". |
| Scheduled retry / requeue | M1→A leaves the line; M1→B, M2→A, M2→B run first, so **A sees M2 before M1**. Today's documented single-handler semantics. |
| Copy succeeds | Its own transaction commits and its cascades flush, before M1→B starts. |

Compared with pre-7.0 (`ClassicCombineIntoOneLogicalHandler`, which 7.0 removed; only a doc reference is left,
`WolverineOptions.Batching.cs:13`):
- **Then:** one chain, one transaction, one retry unit. A failure in B rolled back A (when transactional) and retried
  both. Dead lettering dead-lettered the message for every handler. Cascades went out once, after everything. Replay
  re-ran every handler.
- **Now:** per-handler transactions, so partial success is possible: A committed, B dead-lettered. Replaying B's dead
  letter re-runs only B, which is better for idempotency. Cascades from A go out before B runs. Ordering guarantees per
  handler type are the same as the documented single-handler ones.
- **Whether a failing copy blocks the group** depends on the policy, exactly as today. It is never a permanent park:
  Wolverine does not park a group behind a dead letter (`partitioning.md:147-149`).

## 5. Implementation sketch

**Phase 1: buffered local topology** (good candidate for the reporter)
- Add a header constant and an internal handler-type key: a stable name, for example the handler type's full name.
- Add `PartitionedGroupExecutor`, wired in `ExecutorFactory.BuildFor` for slots of groups with more than one member,
  ahead of the re-router.
- Add `ExpandAndRunContinuation` with deterministic copy ids, `ParentId` and message tracking. Record each copy as
  sent, so `TrackedSession` and metrics stay coherent.
- Replace the #5763 refusal for local topologies with expansion. Keep refusing what expansion doesn't cover yet.
- Tests (CoreTests):
  - two handler types × three groups, interleaved publishes, asserting per-group order per handler and no overlap
    within a group (the shape of `batching_with_partitioned_processing.cs`);
  - inline retry holds; dead letter moves on; scheduled retry reorders;
  - an external-listener arrival re-routed into the slot;
  - one handler type keeps today's executor, with zero overhead;
  - an unknown handler key dead-letters with a clear error.

Size: roughly 400-700 lines of production code plus tests.

**Phase 2: durable local slots**
- Store the copies, then mark the original handled; treat a duplicate as already expanded. Verify against
  `DurableReceiver` bookkeeping.
- Tests: PostgreSQL and SQL Server durable local queues, crash after expansion (kill between the two writes), DLQ
  replay of one copy, `IdOnly` and `IdAndDestination`, eager idempotency per copy.
- Size: medium. Most of the risk is here.

**Phase 3: batch member and global companion queues** (opt-in for global)
- The batch member fixes the silent batch skip.
- Global companion queues behind an option. Add a warning for global + several handler types when the option is off.
- External sharded listeners (durable and buffered).

**Phase 4 (optional, later):** native-ack slots and `PartitionProcessingByGroupId()` on arbitrary listeners.

**Schema:** none. **Wire format:** one new optional header. Old nodes ignore it, and new nodes expand header-less
envelopes from old nodes.

**API and breaking changes:** nothing breaks if expansion is on by default only where the configuration is refused
today: local topologies and external sharded topologies, both added by `ShardedMessageTopologies`. Global topologies
and sticky chains get an explicit opt-in: a topology method or a `MessagePartitioning` option, plus an attribute for a
handler type to opt in or out. Per the "new behaviour = new attribute" rule, no existing behaviour changes for apps
that start today.

**Should the refusal stay?** Once phases 1-2 land, the refusal should go for local and external sharded topologies,
and expansion becomes the default there. Keep it, with a precise message, for what expansion still can't do: native
ack, and a chain explicitly sticky to an endpoint other than its auto handler-type queue, unless the user opts that
chain in. Do not add a global refusal (that would break the GH-2303 pattern). Add a warning instead, and the opt-in.

**Risks**
- Lane occupancy grows with the number of handler types. That is inherent to the guarantee and equals pre-7.0.
- `DurableReceiver` internals: nested `InvokeAsync` inside a continuation, latch/drain during shutdown in the middle
  of an expansion. A partly run expansion on shutdown is safe on durable slots, because the copies are rows. On
  buffered slots it is lost, as today.
- Copies double the counts in metrics and tracking. That needs a deliberate choice (record copies as `Sent`).
- Renaming a handler type between deploys leaves persisted copies with an unknown key (a decision below).

## 6. Decisions for Jeremy

1. **Where to expand:** in the lane on receipt (recommended), or at publish time. Lane expansion is the only option
   that covers external, recovered and rolling-deploy envelopes and guarantees contiguity.
2. **Copy identity:** a deterministic id per copy (recommended), versus random ids with a separate expansion marker.
3. **Durable mechanics:** two writes with idempotent deterministic ids and no new store API (recommended), versus a
   new atomic "replace incoming with copies" operation on every message store.
4. **Default versus opt-in:**
   - on by default for local and external sharded topologies, replacing the #5763 refusal (recommended);
   - opt-in for global topologies;
   - out of scope for native ack in the first cut.
5. **Sticky chains in a partitioned group:** include them on the slot (they lose their own queue's settings), or
   keep relaying to their sticky queue, unordered and documented (recommended default), with an opt-in attribute to
   include them.
6. **Member order:** discovery order, matching `MultipleChainInvoker` (recommended, documented), or sorted by handler
   type name.
7. **Unknown handler key on a persisted copy** (handler type renamed or removed): dead-letter with a clear exception
   (recommended), or re-expand to every current member.
8. **Global now:** add a startup warning for global + several handler types in a 7.0 patch, before the redesign
   (recommended), or leave it silent until phase 3.
9. **Spin-off issues** (not filed, per the brief):
   - two global topologies matching one message type run each handler twice;
   - a local topology plus `BatchMessagesOf<T>()` plus an ordinary `T` handler never runs the batch;
   - `PartitionProcessingByGroupId()` on any listener silently fans out multi-handler messages;
   - stale comment: `WolverineOptions.Migration.cs:69` says 7.0 identifies inbox rows by id and destination, but
     `DurabilitySettings.cs:177` defaults to `IdOnly` and `WolverineRuntime.HostService.cs:1027` calls `IdOnly` the
     default.
10. **Milestone:** phases 1-2 for 7.0 GA, with global and batch (phase 3) in 7.1 since they are opt-in and
    non-breaking. Or everything in 7.1, with the refusal (plus a global warning) carrying 7.0 GA.

### What the reporter (adamzalesak) could take on
Phase 1 end to end, once decisions 1, 2, 4, 6 and 7 are made: the header, `PartitionedGroupExecutor`, buffered
in-lane expansion, replacing the local refusal, the ordering and failure tests, and the docs section in
`partitioning.md`. The spin-off "batch never runs" fix fits naturally after it. Phase 2 (durable inbox interplay) and
the global opt-in are better done by, or closely reviewed by, a core committer, because they touch `DurableReceiver`
and the store recovery semantics.

## Spike
- File: `/private/tmp/claude-501/-Users-jeremymiller-code-wolverine/80e83fda-3fdb-4d59-bd7b-2f83748742f1/scratchpad/wt5695/src/Testing/CoreTests/Runtime/Partitioning/Spike5695.cs`
  (detached worktree at `origin/main` `4a1be49e5`; not committed).
- Output: `/private/tmp/claude-501/-Users-jeremymiller-code-wolverine/80e83fda-3fdb-4d59-bd7b-2f83748742f1/scratchpad/5695-spike-out.txt`
- Four tests, run alone with `--filter-class "*Spike5695.spike_5695"`, all observational:
  - global + two handler types: starts; group `g1` ran concurrently and out of order in handler A;
  - two global topologies: each handler ran twice per publish;
  - local topology + handler + batch: the handler ran for both messages, and the batch never ran (2 s wait, 100 ms
    trigger);
  - control, the same without the topology: the batch ran (`batch 2,1`).
