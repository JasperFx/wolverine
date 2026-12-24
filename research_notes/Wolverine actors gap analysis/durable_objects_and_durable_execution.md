# Durable objects and durable execution: capability inventory for comparison with Wolverine actors

Scope: Cloudflare Durable Objects (DO) and Agents SDK, Restate, Temporal, Azure Durable Entities and Durable Task Scheduler (DTS), Rivet Actors, Akka SDK components, plus DBOS, Golem and Inngest. All pages fetched 2026-12-23. Items marked (unverified) were not confirmed in a fetched page. This goes deeper than `ACTOR-FEATURE-CHECKLIST-2026-12-07.md`, which covered Restate and Dapr at summary level.

Wolverine baseline used for the "Inferences" (from the assignment and `docs/guide/durability/actors.md`, "What Actors Don't Do (Yet)"): actors are durable sagas held in memory on one node, placed by hashing identity to a slot; state plus outgoing messages commit per message through the outbox; named reminders; registry with pause/resume/stop; idle passivation; long-running steps. Missing: read-only handlers beside the mailbox, replies from the in-memory copy, streams, supervision; `InvokeAsync` between actors can deadlock (same slot or a cycle); a message type handled by an actor cannot be handled by anything else.

Source keys used below:
[do-limits](https://developers.cloudflare.com/durable-objects/platform/limits/) ·
[do-gates](https://blog.cloudflare.com/durable-objects-easy-fast-correct-choose-three/) ·
[do-sqlite-blog](https://blog.cloudflare.com/sqlite-in-durable-objects/) ·
[do-alarms](https://developers.cloudflare.com/durable-objects/api/alarms/) ·
[do-ws](https://developers.cloudflare.com/durable-objects/best-practices/websockets/) ·
[do-location](https://developers.cloudflare.com/durable-objects/reference/data-location/) ·
[do-lifecycle](https://developers.cloudflare.com/durable-objects/concepts/durable-object-lifecycle/) ·
[do-rules](https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/) ·
[do-state](https://developers.cloudflare.com/durable-objects/api/state/) ·
[do-sql-api](https://developers.cloudflare.com/durable-objects/api/sqlite-storage-api/) ·
[do-pricing](https://developers.cloudflare.com/durable-objects/platform/pricing/) ·
[do-changelog](https://developers.cloudflare.com/changelog/product/durable-objects/index.md) ·
[cf-agents-api](https://developers.cloudflare.com/agents/api-reference/agents-api/) ·
[cf-agents-sched](https://developers.cloudflare.com/agents/api-reference/schedule-tasks/) ·
[r-svc](https://docs.restate.dev/foundations/services) ·
[r-state](https://docs.restate.dev/develop/ts/state) ·
[r-http](https://docs.restate.dev/services/invocation/http) ·
[r-ver](https://docs.restate.dev/services/versioning) ·
[r-flow](https://docs.restate.dev/services/flow-control) ·
[r-intro](https://docs.restate.dev/services/introspection) ·
[r-events](https://docs.restate.dev/develop/ts/external-events) ·
[r-manage](https://docs.restate.dev/services/invocation/managing-invocations) ·
[r-ai](https://docs.restate.dev/ai/patterns/sessions-and-chat) ·
[t-msg](https://docs.temporal.io/encyclopedia/workflow-message-passing) ·
[t-handling](https://docs.temporal.io/handling-messages) ·
[t-dotnet-msg](https://docs.temporal.io/develop/dotnet/message-passing) ·
[t-limits](https://docs.temporal.io/workflow-execution/limits) ·
[t-can](https://docs.temporal.io/workflow-execution/continue-as-new) ·
[t-wv](https://docs.temporal.io/worker-versioning) ·
[t-sched](https://docs.temporal.io/schedule) ·
[t-cli](https://docs.temporal.io/cli/workflow) ·
[t-ai](https://docs.temporal.io/ai-cookbook) ·
[de-concepts](https://learn.microsoft.com/en-us/azure/azure-functions/durable/durable-functions-entities) ·
[de-dotnet](https://learn.microsoft.com/en-us/azure/azure-functions/durable/durable-functions-dotnet-entities) ·
[dts](https://learn.microsoft.com/en-us/azure/azure-functions/durable/durable-task-scheduler/durable-task-scheduler) ·
[rivet-actors](https://www.rivet.dev/docs/actors/) ·
[rivet-limits](https://www.rivet.dev/docs/actors/limits/) ·
[akka-kve](https://doc.akka.io/sdk/key-value-entities.html) ·
[akka-views](https://doc.akka.io/sdk/views.html) ·
[akka-wf](https://doc.akka.io/sdk/workflows.html) ·
[dbos-arch](https://docs.dbos.dev/architecture) ·
[golem-agents](https://learn.golem.cloud/concepts/agents) ·
[inngest-conc](https://www.inngest.com/docs/guides/concurrency)

## 1. Reads and request/reply: querying a keyed object's state without blocking writes; "update with a synchronous result"

### Takeaway
Every system except classic Durable Objects has a distinct read path that bypasses the write queue; the designs split into (a) concurrent read-only handlers on live state (Restate shared handlers, Temporal queries, Akka `ReadOnlyEffect`, Golem read-only methods), (b) reading the last persisted snapshot from the client with no entity involvement (Durable Entities), and (c) an eventually consistent projection (Akka Views). "Write with a synchronous result" is a first-class, idempotent, attachable operation in Temporal (Update) and Restate (idempotency key + attach), which is exactly what Wolverine lacks.

### Cited Findings
**Restate**
- Per object key, "At most one handler with write access can run at a time"; shared handlers are read-only and run concurrently with each other, declared with `restate.handlers.object.shared(...)` + `ObjectSharedContext` (TS), `@Shared` (Java), `kind="shared"` (Python) — [r-svc]
- Shared handlers can only read state; exclusive handlers read and write — [r-state]
- Workflow shared handlers run concurrently with the `run` handler and are used to resolve promises, query state or wait for workflow events — [r-svc]
- Idempotent call: an `Idempotency-Key` header on `call` or `send` makes Restate run the handler once and return the same response to re-invocations; the response is retained 24 hours by default (tunable per service) — [r-http]
- Attach: `GET /restate/attach/{invocationId}` (or `POST /restate/attach` with a target of `invocation`, `idempotentInvocation` or `workflow`) blocks until the invocation finishes; `GET /restate/output/{invocationId}` returns the result without waiting, or `{"message":"not ready"}` while running; `POST /restate/lookup` resolves a workflow or idempotency target to an invocation id — [r-http]
- One-way send returns an invocation id and status `Accepted` (`/restate/send/...`), so a caller can send now and attach later; attach and output are documented as safe to retry — [r-http]
- A workflow can be submitted once per id; a resubmit fails with "Previously accepted" and the caller attaches instead — [r-http]

**Temporal**
- Queries are read-only, cannot block, never add entries to event history, and work on completed workflows — [t-msg]
- Signals are asynchronous writes; the sender cannot await the handler's result — [t-msg]
- Updates are synchronous tracked writes: the sender can wait for completion or an error, the worker must acknowledge them, and they can be validated before being accepted into history — [t-msg]
- Validator semantics: a read-only check; if it rejects, the workflow has no record of the request; validators cannot block — [t-handling]
- .NET API: `[WorkflowQuery]`, `[WorkflowSignal]`, `[WorkflowUpdate]`, `[WorkflowUpdateValidator(nameof(...))]` (void, same args; throwing rejects); `ExecuteUpdateAsync` waits for the result; `StartUpdateAsync` with `WaitForStage` = Accepted returns an `UpdateHandle` whose `GetResultAsync` fetches the result later — [t-dotnet-msg]
- Update-With-Start: `WithStartWorkflowOperation` with an `IdConflictPolicy`, `ExecuteUpdateWithStartWorkflowAsync` (Temporal Server 1.28+ recommended for OSS); Signal-With-Start: `options.SignalWithStart(...)` then `StartWorkflowAsync` — [t-dotnet-msg]
- Update dedupe: the server deduplicates by Update ID (UUID by default, settable), per workflow run only; across Continue-As-New the workflow code must dedupe; signals have no server-side dedupe — [t-handling]
- A query needs a polling worker; without one the client gets `RpcException` `FailedPrecondition`. Queries work on closed workflows inside the namespace retention period, except terminated ones — [t-dotnet-msg]
- Guidance: to read once a workflow reaches a certain state, either poll with queries or use an Update (more efficient but writes to history); for async read/write use Signal then poll with Query; for sync read/write use Update — [t-msg]

**Azure Durable Entities**
- Calling = two-way, signaling = one-way. Clients can signal and read entity state; orchestrations can signal and call; entities can only signal — [de-concepts]
- "Orchestrations are the only place you can use request-response with entities. Inside an entity, use one-way messaging (signaling)" and "Durable entities don't deadlock. Orleans can deadlock" — [de-concepts]
- Client state read: `client.Entities.GetEntityAsync<T>(entityId)` returning `EntityMetadata<T>?` (isolated) or `ReadEntityStateAsync<T>` (in-process). The in-process doc says the result "is just a local copy, that is, a snapshot of the entity state from some earlier point in time. In particular, it can be stale" — [de-dotnet]
- "Durable entities don't time out messages" and "prioritize durability over latency, so they might not fit applications with strict latency requirements" — [de-concepts]

**Akka SDK**
- Read-only handlers return `ReadOnlyEffect<T>` with `effects().reply(currentState())`; the return type prevents state changes at compile time — [akka-kve]
- Multi-region: each entity has a primary region for writes; reads can be served from any region with asynchronous replication, so a non-primary read may lag. For read-after-write, declare the handler as `Effect` so it runs in the primary — [akka-kve]
- Views: a separate read model built from Key Value Entity state changes, Event Sourced Entity events, Workflow state changes, topics or another service; "Views are not updated immediately when the Entity state changes"; at-least-once delivery with automatic dedupe by sequence number for entity sources; KVE views may skip intermediate states — [akka-views]
- View queries use a SQL-like `@Query`; `streamUpdates = true` returns current matches then keeps the stream open for changes (gRPC or SSE), with no delivery guarantee — [akka-views]

**Cloudflare Durable Objects**
- With compatibility date 2024-04-03 or later, public methods are called through stubs (RPC); legacy `fetch()` otherwise. Unawaited RPC calls swallow errors — [do-rules]
- A `get()` can opt out of the input gate with `{allowConcurrency: true}` — [do-gates]
- Read replication exists for D1 (which is built on SQLite-backed DOs) through asynchronous replicas and a Sessions API; a search found no documentation of native read replicas for Durable Objects themselves — [search result page](https://blog.cloudflare.com/d1-read-replication-beta) (D1 only; not fetched in full)

**Golem**
- A method marked read-only "can be answered from a cache without queuing"; Golem rejects outgoing HTTP, actor calls and storage writes inside such methods — [golem-agents] (Golem 1.6)

### Inferences
- Three transferable designs for Wolverine's missing read-only handlers, cheapest first: (1) Durable Entities style: a client API that reads the last committed saga document straight from the store (stale but never blocked; Wolverine can do this today with the saga table); (2) Restate/Akka/Golem style: a `[ReadOnly]`-like handler run on the owning node against the in-memory copy, outside the mailbox, with compile-time or analyzer enforcement that it cannot mutate or cascade; (3) Akka Views style: a projection, which the Critter Stack already has through Marten.
- Design (2) needs a consistency statement. Restate and Temporal read live state between turns; Akka says explicitly that a read must be declared as a write handler to get read-your-writes. A Wolverine read-only handler would see either the last committed state or uncommitted in-memory state of an in-flight turn, depending on whether the saga instance is mutated in place. Copy-on-commit (publish an immutable snapshot after each commit) gives "last committed" semantics cheaply.
- The Temporal Update shape (validator that rejects before anything is recorded, accepted stage, completed stage, update id for dedupe, handle to fetch the result later) and Restate attach are the missing "command with a result" for Wolverine actors. A send that returns a handle, plus "attach by idempotency key", would also remove most reasons to use `InvokeAsync` between actors and with it the deadlock.
- Durable Entities avoids deadlock by rule: entities may only signal, never call. Wolverine's doc already says "send messages instead"; the equivalent hard rule would be to refuse `InvokeAsync` from inside an actor handler (analyzer or runtime exception) rather than time out.

### Gaps
- Temporal's per-workflow numeric limits on in-flight and total Updates were not on any fetched page (the message-passing page only says Updates are "subject to per-Workflow concurrency limits").
- Restate's exact consistency for shared-handler reads (snapshot at invocation time versus live) is not stated on the fetched pages.
- Whether Durable Objects will get native read replicas: no official statement found.
- `GetEntityAsync` staleness in the isolated worker and with the DTS backend is not stated; only the in-process `ReadEntityStateAsync` note says it can be stale.

## 2. Concurrency semantics inside the object

### Takeaway
Cloudflare gets single-writer safety without a mailbox turn per request: input gates only close around storage operations, so plain I/O interleaves. Restate and Durable Entities are strict one-at-a-time per key, Temporal is a deterministic single thread whose async handlers can interleave and need explicit mutexes. Only Durable Entities offers multi-object locks with a no-deadlock guarantee.

### Cited Findings
- DO input gate rule: "While a storage operation is executing, no events shall be delivered to the object except for storage completion events"; other events wait until the object is not running JavaScript and has no outstanding storage operations — [do-gates]
- Input gates protect storage operations but `fetch()` and other non-storage I/O let other requests interleave; the recommended guard is optimistic locking (check-and-set with a version) around `fetch()` or R2 calls — [do-rules]
- `blockConcurrencyWhile()`: for one-time initialisation and migrations only; 30-second timeout after which the object is reset; a throw inside terminates and resets the object; used per request at about 5 ms per call it caps an object near 200 requests/second; never hold it across external I/O — [do-state], [do-rules]
- SQLite-backed DOs: `sql.exec()` is synchronous, so state cannot change between a check and an update; cursors must be consumed synchronously before the next `await` (no snapshot isolation across awaits) — [do-sqlite-blog], [do-sql-api]
- Only one `alarm()` instance runs at a time per object — [do-alarms]
- Restate: one write-access handler per key at a time (a queue per key); handlers run concurrently across keys; waiting on an awakeable in an exclusive handler queues all other calls to that object — [r-svc], [r-events]
- Restate "steerable agents" reference architecture splits the agent controller and the turn execution into two Virtual Objects so a running turn can be steered or approvals answered while it runs — [r-ai]
- Temporal: a handler that waits on an activity yields control, so handlers can interleave and race; guard with the SDK's workflow `Mutex` (`WaitOneAsync`/`ReleaseMutex`) or `Semaphore` — [t-handling], [t-dotnet-msg]
- Temporal: wait on `Workflow.AllHandlersFinished` before completing or continuing as new; `UnfinishedPolicy = Abandon` suppresses the warning; Continue-As-New must not be called inside an update handler — [t-dotnet-msg]
- Durable Entities: "a single entity runs operations serially, one after another" — [de-concepts]
- Durable Entities in-process: an unhandled exception rolls back the operation's state changes and the signals it sent (`rollbackEntityOperationsOnExceptions`, default true); with rollback on, state is serialized after each successful operation, with it off, at the end of the operation batch — [de-dotnet]
- Akka: exactly one instance per id in the cluster, one message at a time; only `updateState` persists, instance variables are lost on passivation — [akka-kve]
- Akka Workflows: mutating commands arriving while a step runs are queued until the step completes — [akka-wf]
- Golem: one method at a time per actor; other calls wait in its queue — [golem-agents]
- Rivet: up to 1,024 HTTP requests can wait per actor; action timeout 60 s soft (`actionTimeout`) — [rivet-limits]

### Inferences
- Cloudflare's model is "interleave on external I/O, serialise on storage", which is the opposite default from Wolverine's "serialise the whole turn". It buys throughput during slow outbound calls at the cost of the developer handling stale reads after an `await`. Wolverine's long-running steps already take slow work off the mailbox; an opt-in "release the mailbox while awaiting this call, revalidate version on return" is the DO-style alternative.
- Restate's two-object split for steerable agents is direct evidence that strict one-at-a-time per key is too coarse for agent turns; Wolverine's long-running steps with progress and cancellation cover the same need inside one actor, which is a strength worth stating.
- Durable Entities' "operation batch" wording shows it already processes several queued operations per state write when rollback is off. This is the batching idea in section 3 with an explicit trade: a failure can leave partial effects.

### Gaps
- Dapr/Orleans-style call-chain reentrancy has no counterpart in any system here; none was found.
- Whether Rivet actions interleave on await was not on the fetched pages.

## 3. Write batching and output gating: how Cloudflare makes write-behind safe, and whether it transfers

### Takeaway
Cloudflare's safety comes from three things together: writes go to an in-memory cache and return at once; all writes with no intervening `await` are coalesced into one atomic commit; and every outgoing network message (replies and outbound `fetch`) is held until the commit is confirmed, with a failed write discarding those messages and restarting the object. The idea transfers to a database-backed actor as "group commit per actor with held outbox and held replies", provided a failed batch evicts the in-memory actor.

### Cited Findings
- Output gate rule: "any new outgoing network messages will be held back until the write has completed"; it covers responses to clients and new `fetch()` requests; application code need not `await` the `put()` — [do-gates]
- The output gate holds outgoing network messages, not the storage operations themselves — [do-gates]
- Write failure: "the outgoing network messages will be discarded and replaced with errors" and the object "will be shut down and restarted from scratch" — [do-gates]
- Coalescing: writes with no intervening `await` are "automatically grouped together and stored atomically"; after a power failure "either all of the writes will have been stored, or none of them will" — [do-gates]
- In-memory cache: "up to several megabytes worth of data directly in memory"; `put()` "simply writes to cache" — [do-gates]
- Opt-outs: `allowUnconfirmed: true` on `put()` skips output gating ("OK with prematurely confirming writes in order to minimize latency"); `allowConcurrency: true` on `get()` skips the input gate — [do-gates]
- Awaiting a `put()` disables coalescing and applies backpressure against the 128 MB isolate memory limit; `ctx.storage.sync()` resolves once pending writes are persisted — [do-sql-api]
- SQLite-backed durability path: each commit is forwarded to five follower machines in different data centers and is confirmed once at least three acknowledge; WAL changes are batched to object storage every 10 seconds or 16 MB; if the host fails before the batch uploads, a follower uploads it — [do-sqlite-blog]
- Failover fencing: before a replacement starts, at least three followers are asked to stop confirming writes for the old instance — [do-sqlite-blog]
- Durable Entities with rollback disabled serializes state "at the end of the operation batch" — [de-dotnet]
- DBOS cost model for comparison: one database write per step and two per workflow; roughly 1,000 workflows or steps per second per Postgres vCPU, about 20K/s on 16 vCPU in their benchmark — [dbos-arch]

### Inferences
- Mapping to Wolverine: process K queued messages for one actor against the in-memory saga, buffer cascaded messages and replies, then commit state + all K inbox acks + all outgoing envelopes in one transaction, and only then release replies and flush the outbox. Wolverine's outbox already holds outgoing messages until commit, so the new parts are (a) holding request/reply responses, (b) acking several incoming envelopes in one transaction, (c) on a failed commit, evicting the actor and letting all K messages redeliver (Cloudflare's "restart from scratch"; the checklist already lists "failure fences the activation").
- What does not transfer free: Cloudflare can restart the object and lose nothing because unconfirmed callers got errors. In Wolverine the K incoming messages must remain unacked in the durable inbox until the batch commits, so per-message poison handling changes: one bad message in a batch fails the batch, so a failed batch must be retried message by message.
- The quorum-of-followers confirmation (3 of 5) is what lets Cloudflare ack in well under the 10-second object-storage batch. A database-backed actor has no equivalent of the cheap fast quorum; the gain is fewer round trips per message, not lower latency per commit. Durability stays that of one database transaction.
- `allowUnconfirmed` suggests a per-message-type opt-out worth considering ("reply before commit" for telemetry-grade messages), but it weakens the default guarantee.
- No perf number here applies to Wolverine; any claim needs the repo's perf rig.

### Gaps
- Cloudflare states no formal durability SLA or the latency of the 3-of-5 confirmation in the fetched posts.
- No fetched source documents write batching across turns in Restate or Temporal; their per-step journaling cost was not quantified here.

## 4. Timers

### Takeaway
Durable Objects expose exactly one alarm per object and expect the application (or the Agents SDK) to multiplex a schedule table onto it; Restate, Durable Entities and Rivet make "deliver this call later" the primitive; Temporal separates in-workflow timers from server-side Schedules with overlap, catch-up, backfill and pause-on-failure policies, which is the richest schedule model found.

### Cited Findings
- DO alarms: `setAlarm(ms)`, `getAlarm()`, `deleteAlarm()`, handler `alarm(alarmInfo)` with `retryCount`, `isRetry`, `scheduledTime`; one alarm per object; guaranteed at-least-once; exponential backoff starting at 2 seconds, up to 6 retries; to retry indefinitely, catch and schedule a new alarm — [do-alarms]
- Alarm handler wall time maximum 15 minutes per invocation — [do-limits]
- Alarms are millisecond-precision timestamps and do not repeat; `ctx.abort()` accepts `retryAlarm: false` (2026-08-25); `deleteAll()` also deletes the alarm for compatibility dates from 2026-02-24 — [do-rules], [do-changelog], [do-sql-api]
- Each `setAlarm()` is billed as one row written — [do-pricing]
- Cloudflare Agents SDK: `schedule(when, callback, payload?, options?)` where `when` is seconds, a `Date` or a cron string; `scheduleEvery(intervalSeconds, ...)`; `getScheduleById`, `listSchedules`, `cancelSchedule`; schedules are stored in SQLite and survive restarts; a cron `schedule()` called in `onStart()` is idempotent (one row) — [cf-agents-sched]
- Agents SDK `keepAliveWhile(fn)` / `keepAlive()` hold a heartbeat on the shared alarm; it only prevents idle eviction, a deploy or crash still stops the work — [cf-agents-sched]
- Restate: delayed send via the `delay` query parameter (`?delay=10s` or ISO 8601 `PT10S`); awakeables, promises and signals have no built-in timeout and are combined with a durable timer — [r-http], [r-events]
- Temporal Schedules: interval, calendar and cron specs with time zone and jitter; overlap policies `Skip` (default), `BufferOne`, `BufferAll`, `CancelOther`, `TerminateOther`, `AllowAll`; catchup window default one year, minimum ten seconds; pause/unpause with notes; `temporal schedule trigger`; backfill; action-count cap; pause-on-failure; actions generally start within 1 second of the scheduled time — [t-sched]
- Durable Entities: an operation takes an optional scheduled time ("schedule an operation to run several days later") — [de-concepts]
- Rivet: `c.schedule.after`, `c.schedule.get`, and `c.cron.set` for recurring jobs — [rivet-actors]
- Akka Workflows: per-step timeout default 5 seconds, `thenPause(pauseSetting(duration).timeoutHandler(...))`, global workflow `timeout`; timeouts stay active while suspended — [akka-wf]

### Inferences
- Wolverine's named durable reminders per actor are already richer than the DO primitive and equal to the Agents SDK layer. The gaps are policy vocabulary from Temporal Schedules: overlap policy for recurring reminders, catch-up window after an outage, backfill, pause-on-failure and jitter.
- Cloudflare's retry policy for alarms (6 retries from 2 s, then silently stops unless the handler reschedules) is a weak spot; Wolverine's error policies plus dead-letter queue are stronger and worth stating in a comparison.

### Gaps
- Restate timer resolution and limits, the Akka Timed Action API (`TimerScheduler`) and Durable Entities' maximum signal delay were not on fetched pages. (Timed Action details: unverified.)
- The Agents SDK page defers retry options, limits and interval-overlap behaviour to a Scheduler capability page that was not fetched.

## 5. Client push and connections

### Takeaway
Durable Objects and Rivet treat the client connection as part of the actor: the actor owns WebSockets, can broadcast, and (DO) can be evicted from memory while connections stay open. Akka offers best-effort notification streams from entities and live view queries over SSE. Restate and Temporal have no connection primitive; clients attach, poll or use a side channel.

### Cited Findings
- DO WebSocket Hibernation: `ctx.acceptWebSocket(ws, tags)` instead of `ws.accept()` lets the object hibernate with sockets open; handlers `webSocketMessage`, `webSocketClose`, `webSocketError`; on wake the constructor reruns and in-memory state is reset — [do-ws], [do-rules]
- Per-connection state: `serializeAttachment()` / `deserializeAttachment()`, limit 16,384 bytes, survives hibernation while the socket is healthy — [do-ws]
- Limits: 32,768 WebSocket connections per object under the Hibernation API; 10 tags per socket, 256 characters each; `setWebSocketAutoResponse` request and response each up to 2,048 characters; `setHibernatableWebSocketEventTimeout` up to 7 days; received message size 32 MiB — [do-state], [do-limits]
- Ping frames are answered by the runtime without waking the object; outbound WebSockets do not hibernate — [do-ws]
- Billing: incoming WebSocket messages bill at 20:1 (100 messages = 5 requests); outgoing messages are free; no duration charge while hibernated. Cloudflare's own examples: always-active WebSocket object $419.30/month versus $20.65/month with hibernation at 1 second active per minute — [do-pricing]
- Deploys: Hibernation-API connections stay connected when the object adopts new code unless the update is forced (`immediate` strategy, or `deferred` reaching `max_delay`) — [do-ws], [do-lifecycle]
- Agents SDK: `setState()` syncs state to the server and all connected clients; `onConnect`, `onMessage`, `onClose`; `@callable()` methods for client RPC; clients `AgentClient` (WebSocket), `agentFetch()`, React `useAgent()` and `useAgentChat()`; `AIChatAgent` adds message persistence and resumable streaming — [cf-agents-api]
- Rivet: `events` declared with `event<T>()`, `c.broadcast`, client `.on`; connections via `c.conn`, `c.conns`, `conn.params`, hooks `onBeforeConnect`, `onConnect`, `onDisconnect`; actors with open WebSockets do not sleep from inactivity; WebSockets close when the actor sleeps and clients reconnect; max frame 16 MiB — [rivet-actors], [rivet-limits]
- Akka: `NotificationPublisher<T>.publish()` inside `thenReply` (fires only after a successful persist) with a `NotificationStream<T>` method, usually exposed as SSE; live only, no replay, delivery not guaranteed, "use reconciliation against entity state" — [akka-kve], [akka-wf]
- Temporal: reading progress is by Query polling or an Update that waits for a state — [t-msg]

### Inferences
- An actor-to-browser story needs four parts, all visible in DO/Agents/Rivet: (1) a connection registry per actor that survives passivation (connection ids + small attachment), (2) broadcast from the actor to its connections, emitted after commit, (3) automatic state sync or change notifications, (4) resumable streams for long outputs. Wolverine has a SignalR transport; what is missing is the binding "connections that belong to actor X" (a SignalR group per actor identity) and an "after commit, push state/notification to the actor's group" convention.
- Akka's explicit "notifications are not guaranteed, reconcile against state" is the honest contract for this feature and avoids promising a durable stream.
- Hibernation's economics are a platform billing property; for Wolverine the analogue is that passivated actors must not need to be in memory for their clients to stay connected (connections live in the SignalR layer, not the actor).

### Gaps
- Restate's documented pattern for streaming tokens to clients was not on the fetched page (it says streaming is not covered there).
- Rivet's maximum connections per actor is not stated.

## 6. State model

### Takeaway
The trend is a private SQL database per object (Cloudflare, Rivet) with point-in-time recovery, against document or K/V state elsewhere. State size ceilings vary by four orders of magnitude: 1 MB entity state on DTS, 10 GB per Durable Object.

### Cited Findings
- DO SQLite-backed: 10 GB per object; key+value 8 MB; row/string/BLOB 8 MB; 100 columns per table; statement 100 KB; 100 bound parameters. KV-backed: key 2 KiB, value 128 KiB — [do-limits]
- Since 2026-07-09 new namespaces must use the SQLite backend; KV-backed is only for accounts that already have it; a class cannot be switched after first deploy — [do-changelog], [do-limits], [do-sqlite-blog]
- Point-in-time recovery: any SQLite-backed object can be restored to any point in the last 30 days; API `getCurrentBookmark()`, `getBookmarkForTime(ts)`, `onNextSessionRestoreBookmark(bookmark)` then `ctx.abort()`; restore is in place and returns a bookmark to undo it — [do-sql-api], [do-sqlite-blog]
- Schema migration: run in the constructor inside `blockConcurrencyWhile()`; `PRAGMA user_version` is unsupported, so track versions in a table — [do-rules]
- Synchronous KV API `ctx.storage.kv` (`get`, `put`, `delete`, `list`) on SQLite-backed objects, stored in hidden table `__cf_kv`; batch calls limited to 128 keys — [do-sql-api]
- Database export of a SQLite-backed object without waking it (2026-12-22); 2 concurrent exports and 10 starts per 60 s per account — [do-changelog], [do-limits]
- Restate K/V: `ctx.get`, `ctx.set`, `ctx.clear`, `ctx.clearAll`, `ctx.stateKeys`; eager loading (default) sends state with the invocation; lazy loading fetches per `get` and is set in service or handler configuration; Virtual Object state is kept until cleared, workflow state for the retention period — [r-state]
- Durable Entities: state is JSON (Json.NET in-process, `System.Text.Json` in isolated); adding a property gives the default, removing loses the content, a rename acts as remove + add, an incompatible type change throws; delete by `this.State = null` or `Entity.Current.DeleteState()`; `InitializeState` hook for first access — [de-dotnet]
- DTS limits: entity state 1 MB, orchestrator/activity inputs and outputs 1 MB, external event data 1 MB, work item completion 3.9 MB; large payload support offloads to Blob Storage — [dts]
- Rivet: SQLite per actor via `db({ onMigrate })` and `c.db.execute`; `vars`/`createVars` for non-durable data rebuilt on wake; one durable volume, no fixed total limit; one transaction can change at most 32,768 pages (128 MiB) — [rivet-actors], [rivet-limits]
- Akka KVE: full state persisted on every change, only the latest kept; `expireAfter(Duration)` TTL; `deleteEntity()` with physical removal after about a week by default — [akka-kve]
- Golem: each actor has an oplog recording invocations and durable operations; state persists without a save step — [golem-agents]

### Inferences
- Wolverine's saga document sits in the middle (whole-document write per message). Two ideas worth weighing: lazy/partial state for large actors (Restate lazy keys; Orleans named state slices in the checklist), and per-actor point-in-time restore. Event-sourced actors on Marten already give the second by replaying to a version; exposing "restore actor X to time T" as an operator action would match Cloudflare's PITR.
- Explicit state-evolution rules (the Durable Entities table of add/remove/rename effects) are documentation Wolverine could mirror for saga documents.
- TTL on state (`expireAfter`) and delayed physical delete with a tombstone period are small features Wolverine's "keeping completed actors" section partly covers.

### Gaps
- Restate documents no state size limit on the fetched pages.
- The Cloudflare limits page is internally inconsistent on the Free plan (5 GB per account versus a 1 GB per-object figure in its storage-full section).

## 7. Placement and locality

### Takeaway
Cloudflare offers per-object data residency as an identity-level property (jurisdiction sub-namespaces) plus a one-time location hint, and objects never move after creation. Akka offers per-entity primary region with replication filters. Temporal's unit of placement is the task queue and worker deployment version.

### Cited Findings
- DO jurisdictions `eu`, `us` (added 2026-06-26), `fedramp`: `env.NS.jurisdiction("eu").newUniqueId()` / `.idFromName()`; the same name in a jurisdiction yields a different id; workers anywhere can call the object, the jurisdiction controls where it runs and stores data; the id itself is logged outside the jurisdiction — [do-location], [do-changelog]
- Location hints `wnam`, `enam`, `sam`, `weur`, `eeur`, `apac`, `apac-ne`, `apac-se`, `oc`, `afr`, `me` via `ns.get(id, { locationHint })`; only the first `get()` uses it; best effort — [do-location]
- "Durable Objects don't currently move after creation"; dynamic relocation is planned but not available — [do-location]
- Hibernation after about 10 seconds idle if nothing is pending; an idle non-hibernateable object is evicted after roughly 70 to 140 seconds; pending operations block eviction up to 15 minutes; no shutdown hooks; runtime updates allow up to 30 seconds for in-flight requests — [do-lifecycle]
- 2026 changes: reactivated objects prefer the machine that last ran them (Nov 9); the runtime automatically retries failed `fetch()`/RPC to objects with `retryable()` opt-in (Nov 5); experimental `workerd` clustering to self-host Workers and DOs across machines (Dec 3) — [do-changelog]
- Sharding guidance: one object per coordination atom; `Required shards = ceil(peak rps for one atom / target rps per shard)`; parent-child pattern so listing hits only the parent and children stay hibernated — [do-rules]
- Akka: pinned-region mode forwards writes to the project's primary; request-region mode moves the primary to the region receiving the request (first writes and moves need responses from all regions); `@EnableReplicationFilter` with `ReplicationFilter.includeRegion/excludeRegion` limits which regions hold an entity — [akka-kve]
- Rivet: sleep after 30 seconds of inactivity (`sleepTimeout`); hooks `onCreate`, `onWake`, `onSleep`, `onDestroy`; deploy on Rivet Cloud, bring-your-own cloud or self-host — [rivet-limits], [rivet-actors]
- Restate: each scope is handled by one partition, so low-cardinality scopes create hot spots — [r-flow]
- Temporal: pinned workflows stay on one Worker Deployment Version; routing is by task queue within a deployment — [t-wv]
- DTS: multiple task hubs per scheduler share resources; task queues (preview) group work via the `DTS_TaskQueue` tag and can rate-limit delivery — [dts]

### Inferences
- "Data residency per actor" in these systems is identity-scoped: the residency tag is part of the id, so the same name in two jurisdictions is two objects. For Wolverine that maps to tenant-aware actor identity plus tenant-specific storage and slot ownership restricted to nodes in a region (the checklist's "role/zone constrained placement").
- Wolverine has shutdown/passivation hooks and graceful slot hand-off; Cloudflare has neither ("no shutdown hooks"). That is a Wolverine advantage to state.

### Gaps
- Rivet region selection API was not on the fetched pages.
- Restate multi-region/locality features were not researched.

## 8. Versioning and deployment

### Takeaway
Restate pins each in-flight invocation to an immutable deployment and routes new ones to the latest; Temporal now does the same per workflow type with Pinned versus Auto-Upgrade plus percentage ramping; Cloudflare defers code adoption until objects hibernate. All three treat long-lived keyed state as needing backward-compatible schemas, with no automatic help.

### Cited Findings
- Restate: each code version is an immutable deployment at its own endpoint; new requests go to the latest, in-flight invocations stay on their original; drain check `restate deployment describe <id> --extra`, then `restate deployments remove <id>` (`--force` to skip draining) — [r-ver]
- Restate: Virtual Object state persists across versions, so the state schema must stay backward compatible; removing or renaming handlers fails registration unless `--breaking` — [r-ver]
- Restate advises against handlers that run for days or months because old deployments must stay up; split work with delayed calls. Fixing in-flight invocations: pause and resume on a new deployment (`resume --deployment latest`), with a warning about non-determinism errors if logic changed — [r-ver], [r-manage]
- Temporal Worker Versioning: a Deployment Version = deployment name + Build ID; each workflow type is declared Pinned or Auto-Upgrade; a Ramping Version takes a configurable percentage of new and Auto-Upgrade workflows; move a pinned workflow with `temporal workflow update-options`; Auto-Upgrade workflows still need patching for replay safety — [t-wv]
- Temporal Continue-As-New is also a versioning tool: periodically continue as new so long-running workflows do not stay on stale code; pinned versions carry across the chain when the task queue is in the same deployment — [t-can], [t-wv]
- DBOS: patching (conditional code) or versioning (workflows recover only to compatible code); auto-upgrade is an Enterprise extension — [dbos-arch]
- Cloudflare: since 2026-10-30 objects defer code updates by default, letting active objects finish in-flight work; strategies `immediate` and `deferred` (best effort up to `max_delay`) — [do-changelog], [do-lifecycle]
- Cloudflare class lifecycle: a declarative `exports` field in Wrangler config replaced the ordered `migrations` array (2026-07-04) for renames and deletes; `state = "deleted"` removes all data; a read-only Deployments tab shows live versions and traffic splits per namespace (2026-08-20) — [do-changelog], [do-rules]
- Akka: the `@Component(id = "...")` must be stable after production deploy and unique across entity types — [akka-kve]

### Inferences
- Wolverine actors hold state, not replayable code histories, so they avoid the determinism/patching problem entirely; that is a real advantage over Temporal and Restate workflows. The remaining concerns are the ones every system leaves to the user: state schema compatibility and stable type aliases (already on the checklist).
- Two ideas to borrow: (1) a "which actors are on which version" read-out during rolling deploys with drain status, like `restate deployment describe` or Cloudflare's Deployments tab; (2) deferring a node's slot release until its active actors finish in-flight long-running steps, mirroring Cloudflare's deferred updates.

### Gaps
- Worker Versioning GA/preview status was not stated on the fetched page.
- Rivet's versions and upgrades page returned 404.
- Golem's update modes (snapshot-based, automatic/manual) are only listed in its navigation (unverified).

## 9. Cross-object coordination

### Takeaway
Durable Entities is the only system here with multi-object locking, and it guarantees no deadlock by restricting what code inside a critical section may do. Everyone else relies on single-object atomicity plus sagas with hand-written compensation.

### Cited Findings
- Durable Entities `LockAsync` (C#, returns `IDisposable`) / `context.df.lock` (JS) creates a critical section in an orchestration over a set of entities; the runtime sends "lock" operations and returns after a "lock acquired" response from each; while locked, operations from other callers go to a pending queue — [de-concepts]
- Locks are durable and persisted as part of the entity's state; they are released implicitly when the orchestration ends — [de-concepts]
- Critical sections "guarantee no deadlock" through rules: no nesting; no sub-orchestrations inside; only locked entities may be called; no parallel calls to the same entity; only signals to entities outside the lock set. Violations throw `LockingRulesViolationException` — [de-concepts]
- Critical sections do not roll back on error; write your own compensation. Go and Python use a different lock ordering from .NET, so overlapping lock sets must not be acquired from both. Python and PowerShell (Durable Functions) do not support critical sections — [de-concepts]
- Restate: cancellation propagates through the call graph from the leaves upward so parents can compensate; compensation is user code (catch the terminal error, undo, rethrow); one-way and delayed calls are detached and keep running — [r-manage]
- Akka Workflows: compensation is modelled as explicit steps; `RecoverStrategy.maxRetries(n).failoverTo(...)`; with no strategy retries are unlimited; a failed step does not commit its state — [akka-wf]
- DTS: its durability "covers workflow state, not cross-service ACID transactions" — [dts]
- Temporal: a default limit of 30 incomplete Nexus Operations per workflow execution (`MaxConcurrentOperations`); 2,000 pending activities, child workflows, signals and cancel requests each — [t-limits]

### Inferences
- The Durable Entities rule set is a ready-made specification for a Wolverine "lock these actors, then call them" helper run from a saga or handler outside any actor: acquire in a canonical order, forbid nesting, allow calls only to the locked set, persist the lock in the actor's state so it survives failover.
- The same rules explain why Wolverine's actor-to-actor `InvokeAsync` deadlocks: it permits what Durable Entities forbids (request/response from inside an entity).

### Gaps
- Restate's own guidance on deadlocks between Virtual Objects calling each other was not on the fetched pages.
- Temporal Nexus semantics beyond the limit were not fetched.

## 10. Operator tooling

### Takeaway
Restate has the deepest per-object tooling (SQL over invocations, inboxes, locks and state; state edit and JSON patch; pause/resume on another deployment; restart from a journal prefix). Temporal adds reset to a history point and batch operations by query. Cloudflare's 2026 additions focus on observability and export.

### Cited Findings
- Restate SQL tables: `sys_invocation` (status, `modified_at`, `invoked_by`, `pinned_deployment_id`), `sys_journal`, `sys_journal_events`, `sys_inbox`, `sys_locks` (`lock_name`, `acquired_by`, `scope`), `sys_promise`, `sys_service`, `sys_deployment`, `sys_vqueues`, `sys_scheduler`, `sys_rules`, `sys_user_limits`, and `state` (`service_name`, `service_key`, `key`, `value_utf8`) — [r-intro]
- Example: `select acquired_by from sys_locks where lock_name = 'MyServiceName/myKey'` finds what holds an object's lock; `select * from sys_invocation where modified_at <= now() - interval '1' hour` finds stalled invocations — [r-intro]
- Restate state CLI: `restate state get`, `state edit` (edits queue behind ongoing invocations; `--force` applies even if state changed), `state patch --patch '<JSON Patch>'` with `--dry-run` (recommended for scripts and coding agents), `state clear`; the UI has a state tab for viewing and editing — [r-intro]
- Restate invocations: `cancel` (terminal error at the next await, compensations run), `kill` (no compensation), `pause`, `resume [--deployment latest|<id>]`, `restart-as-new` (completed invocations, new id, same input), `purge`; bulk by service, handler or `Object/key/handler`; auto-pause after too many retries; "restart from prefix" replays a retained part of the journal and continues, UI only — [r-manage]
- Temporal CLI per workflow: `reset` (FirstWorkflowTask, LastWorkflowTask, LastContinuedAsNew, BuildId or `--event-id`, with `--reapply-type` / `--reapply-exclude`), `terminate`, `cancel`, `signal`, `query`, `update` (start/execute/result/describe), `stack` (stack-trace query), `show --follow`, `describe --reset-points`, `pause`/`unpause` (experimental), `update-options`; batch with `--query` and `--rps` — [t-cli]
- DTS dashboard: per task hub; overview of orchestrations and entity instances; filter; status, duration, input/output; drill into sub-orchestrations and activities; pause, terminate, restart; secured by RBAC; autopurge retention policies; a local emulator in Docker (in-memory state) — [dts]
- Cloudflare 2026: export a SQLite object's database without waking it (Dec 22); CPU and heap profiling by object id (Nov 23); spending limits and alerts (Nov 13); instance id in logs and OTel spans (Jul 24); RPC spans in traces (Sep 17); storage and memory charts; dashboard name search to 128 characters; `cloudflare:test` helpers to simulate eviction in tests (Jun 25) — [do-changelog]
- Cloudflare testing: `@cloudflare/vitest-plugin` with `runInDurableObject` and `runDurableObjectAlarm` — [do-rules]

### Inferences
- Wolverine's registry with pause/resume/stop is at parity with Restate pause/resume and ahead of Cloudflare (no per-object pause). Gaps worth considering: (1) "what is blocking actor X" (Restate `sys_locks` + `sys_inbox`): show the in-flight message and the queued backlog for one actor; (2) state edit/patch that queues behind the mailbox and evicts the in-memory copy; (3) restore/reset to a point (Temporal reset, Cloudflare PITR) for event-sourced actors; (4) bulk operations by query; (5) a test helper that forces passivation/eviction, as Cloudflare added.
- Restate's note that JSON patch is for "scripts and coding agents" matches the CritterWatch MCP direction.

### Gaps
- Cloudflare Data Studio capabilities and the Rivet inspector were not confirmed on fetched pages (unverified).
- The DTS dashboard page for entity-specific actions (edit state) was not fetched.

## 11. AI agent workloads (2025-2026)

### Takeaway
All vendors now position the keyed durable object as "one per agent session". The features they lean on are per-session state and serialized turns, scheduling, human-in-the-loop waits, durable retried LLM/tool calls, client state sync and resumable streaming, and a way to steer or cancel a running turn.

### Cited Findings
- Cloudflare Agents SDK `Agent` class (on Durable Objects): `this.state`/`setState()`/`onStateChanged()`/`initialState`; `this.sql`; `schedule()`/`scheduleEvery()`; `queue()`/`dequeue()`; `@callable()`; durable execution `runFiber()`, `startFiber()`, `stash()`, `onFiberRecovered()`; `runWorkflow()` and `waitForApproval()` for human-in-the-loop; MCP client `addMcpServer()`; `onEmail`; `AIChatAgent` with message persistence and resumable streaming; clients `useAgent()`, `useAgentChat()` — [cf-agents-api]
- Restate: "Persistent, isolated agent sessions keyed by ID" as a Virtual Object; history in `ctx.get`/`ctx.set`; a shared `getHistory` handler runs beside the `message` handler; concurrent messages to one session queue; LLM calls wrapped in `ctx.run()` or the Vercel AI `durableCalls` middleware; OpenAI Agents `DurableRunner.run(..., use_restate_session=True)`; integrations for Google ADK, Pydantic AI, LangChain — [r-ai]
- Restate human-in-the-loop: `ctx.awakeable<T>()` returns `{id, promise}`, resolved externally by `POST /restate/awakeables/{id}/resolve` (or `/reject`); signals (`ctx.signal<T>("name")`, resolvable many times) for steering a running invocation, e.g. a `steer` signal revising a draft until `done` — [r-events]
- Restate flow control is motivated by AI cost control: concurrency limits per scope and up to two limit-key levels (`tenant/user`), rules such as `checkout/*`, managed with `restate rules set`; rate limits, priorities and finite backlog limits are listed as planned — [r-flow]
- Temporal AI cookbook recipes: durable agentic loops with tool calling, tool calls as Activities, human-in-the-loop approval via Signals, durable MCP servers whose tools run as Workflows, OpenAI Agents SDK and Strands integrations, Google ADK multi-agent pipelines, claim-check to keep large payloads out of history — [t-ai]
- DTS lists "multi-agent orchestration" as a target scenario — [dts]
- Akka SDK navigation lists Agents and Autonomous Agents as components beside entities, workflows, views and consumers — [akka-kve]
- Golem 1.6 uses "agent" and "actor" for the same instance — [golem-agents]

### Inferences
- Mapped to Wolverine: per-session actor state, serialized turns, reminders, and long tool calls off the mailbox with progress and cancellation already exist. Missing pieces for an agent story are the same as the general gaps: a read-only `getHistory` beside the mailbox, a client-facing state sync/stream channel, a one-shot external callback token with a URL (awakeable) for approvals, and per-tenant concurrency budgets for LLM spend.
- An "awakeable" for Wolverine is small: a durable token row bound to (actor, name) that an HTTP endpoint resolves by sending the actor a message, with a reminder as the timeout.

### Gaps
- No vendor-neutral adoption or production-scale numbers for agents on these platforms were found in fetched sources.
- Temporal streaming and Updates for agents are not covered by the cookbook index page.

## 12. Known limits and complaints (for a fair comparison)

### Takeaway
Each system has a documented ceiling that Wolverine's database-backed actors do not share in the same form: about 1,000 requests/second per Durable Object, 51,200 events or 50 MB per Temporal run, 1 MB entity state on DTS, queries that need a live worker, and old deployments that must stay up for in-flight Restate invocations.

### Cited Findings
- Durable Objects: "soft limit of 1,000 requests per second" per object, overloaded errors beyond it, not guaranteed, load-test with headroom — [do-limits], [do-rules]
- Durable Objects: CPU 30 s per request by default, configurable to 5 minutes; 6 outgoing connections per request; duration billed at 128 MB per object regardless of use; 128 MB isolate memory limit; 500 classes per account (Paid), 100 (Free) — [do-limits], [do-pricing], [do-sql-api]
- Durable Objects pricing (Paid): 1M requests/month included then $0.15 per million; 400,000 GB-s included then $12.50 per million GB-s; SQLite rows read $0.001 per million past 25B, rows written $1.00 per million past 50M, storage $0.20/GB-month past 5 GB; SQLite billing began for usage on or after 2026-01-07 — [do-pricing]
- Durable Objects: in-memory state is lost on hibernation, eviction, code update, runtime update or host move, with no shutdown hook; in-flight requests that access storage fail on shutdown — [do-lifecycle]
- Temporal: hard limit 51,200 events or 50 MB of history per execution, warning at 10,240 events or 10 MB; hence Continue-As-New for entity workflows — [t-limits], [t-can]
- Temporal: queries fail with `FailedPrecondition` when no worker is polling; queries on terminated workflows are not supported; update dedupe does not span Continue-As-New — [t-dotnet-msg], [t-handling]
- Restate: old deployments must stay reachable until their invocations finish; cancel needs the service endpoint reachable; kill "may leave service state inconsistent"; only concurrency limits exist in flow control today — [r-ver], [r-manage], [r-flow]
- Durable Entities: latency is secondary to durability; request/response only from orchestrations; interface-based entity access is not supported in the .NET isolated worker; the in-process model's support ended 2026-11-10 — [de-concepts], [de-dotnet]
- DTS: 1 MB payload and entity state limits; instance ids up to 100 characters; Consumption SKU 10 schedulers per region and 5 task hubs per scheduler, Dedicated 25 task hubs per scheduler; task hubs on one scheduler share resources — [dts]
- Rivet: incoming message 64 KiB soft / 16 MiB hard; outgoing 1 MiB soft / 16 MiB hard; keys 1,024 bytes; actor names 64 bytes — [rivet-limits]
- Akka: step timeout default 5 seconds; unlimited retries unless a recover strategy is set; notification streams have no replay or delivery guarantee — [akka-wf], [akka-kve]
- DBOS: no .NET SDK listed (Python, TypeScript, Go, Java, Rust); workflows must be deterministic and steps idempotent — [dbos-arch]
- Inngest: per-key concurrency via a CEL `key` (e.g. `event.data.customerId`) with scopes `fn`, `env`, `account`, at most two constraints per function; ordering within a key is best-effort FIFO, except retries; no persistent per-key state object is described — [inngest-conc]

### Inferences
- Inngest and DBOS are durable-execution systems without a keyed stateful object; they belong in the comparison only for per-key concurrency and queue flow control. Golem and Rivet are true keyed single-writer objects.
- A fair summary line: Wolverine actors trade the platform ceilings above for database round-trip cost per message, which is the cost that section 3's batching would attack.

### Gaps
- Cold-start latency figures for any system, and community complaints (forum or issue-tracker evidence), were not gathered from fetched sources; only vendor-documented limits are listed.
- Resonate, Kalix heritage, Temporal Nexus detail, Dapr Workflows and Temporal Cloud pricing were not researched within the call budget.
- The Cloudflare changelog page fetched showed only entries from June to December 2026; earlier milestones (SQLite GA date, free-tier launch) come only from a search summary and are unverified.
