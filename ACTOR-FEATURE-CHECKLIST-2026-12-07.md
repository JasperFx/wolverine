# Actor framework feature checklist (for `Actor : Saga` keep/skip review)

2026-12-07. Sources are the official docs, fetched on this date (links at the bottom). Frameworks: **O** = Orleans
(10.x docs), **OD** = Orleans.Durable (prerelease, net11.0), **A** = Akka.NET (sharding, persistence, singleton,
Akka.Reminders), **D** = Dapr actors, **P** = Proto.Actor cluster, **R** = Restate virtual objects.
"(inferred)" means I did not read it in a fetched doc on this pass. The last column is how a saga-based actor on
Wolverine global partitioning (key hashes to one of N slots, one owning node per slot, failover) would cover it.

## Identity & addressing

| Capability | What it does | Who has it | Use case | Mapping to saga actor on partitioned queues |
|---|---|---|---|---|
| Type + key identity | Actor addressed by logical (type, key); the reference survives restarts and moves | O [id][o-id], A [entity id][a-shard], D [id][d-ov], P [kind/identity][p-cl], R [object key][r-svc] | All | Saga type + saga id; the key is what hashes to a slot |
| Key flavours and compound keys | Guid, long, string, plus Guid+string and long+string compound keys, all encoded as strings | O [compound keys][o-id]; D, P, R are string-only | Device per site, player per game | Strong-typed / composite saga ids need one canonical string for hashing and for the registry (inferred) |
| Stable type alias | Rename the class without breaking persisted identities (`[GrainType("cart")]`, generic arity) | O [GrainType][o-id], P kind string [p-cl] | Refactoring without data migration | Actor type name in registry rows and slot hashing must not be the CLR name |
| Storable reference value | A reference that can be persisted or sent in messages and resolved later | O grain refs [o-id], OD `DurableTaskAddress` [od-tasks], P cluster identity [p-cl] | Actor A remembers actor B | Identity is just (type, id) in a message; routing already does the rest |
| Singleton by well-known key | One instance cluster-wide via a fixed key, or a dedicated singleton manager with a buffering proxy | O `"default"` key [o-id], A [cluster singleton][a-single] | Global coordinator, sequence allocator | Fixed key = one slot = one node; free. Akka's proxy buffer maps to durable queue backlog |
| Message to id extraction | A function pulls entity id (and shard id) out of each message | A `IMessageExtractor`, `HashCodeMessageExtractor` [a-shard] | Routing commands to entities | Already exists: saga identity conventions + `MessagePartitioning.ByMessage` / `UseInferredMessageGrouping` |
| Shard count is fixed for cluster lifetime | Shards ~10x max nodes; changing the count re-homes everything | A [a-shard] | Capacity planning | Same constraint on N slots: changing N rehashes every actor; document it or version the slot map |

## Lifecycle (activation, passivation, teardown)

| Capability | What it does | Who has it | Use case | Mapping |
|---|---|---|---|---|
| Activate on first message | Actor exists virtually; first message loads it, no explicit create | O [o-life], A sharding [a-shard], D [d-feat], P [p-cl]; R has no in-memory activation [r-svc] | All | Saga "load or create" for actors, rather than Start vs `NotFound` split |
| Activate / deactivate hooks | Ordered lifecycle stages (SetupState, Activate) and On(De)ActivateAsync; components can join the lifecycle | O [lifecycle stages][o-life]; P `Started` msg [p-cl]; D, A (inferred) | Open connections, re-arm timers | Hooks when a node loads the actor into memory or evicts it. O warns deactivation is NOT guaranteed on crash |
| Idle passivation | Evict from memory after idle period; state stays persisted | O `CollectionAge` 15 min, quantum 1 min [o-life]; D `actorIdleTimeout` 60 min, scan 30 s [d-cfg]; A `passivate-idle-entity-after` [a-shard]; P manual `ReceiveTimeout` [p-cl] | Millions of mostly-idle carts/devices | In-memory cache per slot with idle eviction; only sharded messages count as activity in A |
| Explicit self-passivation | Actor asks to be unloaded (`DeactivateOnIdle`, `Passivate` to parent, poison) | O (inferred API name), A `Passivate` [a-shard], P [p-cl] | Session ended, free memory now | "Evict" distinct from `MarkCompleted` (evict keeps state, complete deletes it) |
| Keep-alive | Timer ticks or explicit calls hold off collection | O timer `KeepAlive` [o-tr]; D any timer/reminder firing resets idle timer [d-feat] | Hot actors, polling devices | Decide whether recurring-message ticks count as activity |
| Memory-pressure shedding | Deactivate least-recently-used actors when memory > limit, down to a target | O `EnableActivationSheddingOnMemoryPressure` 80/75% [o-life] | Protect the node from OOM | No obvious mapping today; LRU eviction in the per-slot cache would be new |
| Remember entities | Entities that were alive are restarted automatically after rebalance/restart | A `remember-entities` (eventsourced or ddata store) [a-shard]; disables passivation | Always-on device twins, pollers | Direct match for the persistent active-actor registry |
| Permanent teardown | Delete state and stop for good | O `ClearStateAsync` [o-pers]; A `DeleteMessages` [a-pers]; R `restate state clear` [r-intro]; D (inferred) | Cart checked out, call ended | `MarkCompleted` + remove registry row + cancel the actor's schedules, atomically |
| Graceful handoff on rebalance / shutdown | Drain in-flight work before the actor moves; custom handoff stop message | A handoff message, shutdown ordering [a-shard]; D `drainOngoingCallTimeout` 2 s, `drainRebalancedActors` [d-cfg] | No lost turn during deploys | Slot release must drain the slot queue and flush before the next owner loads the actor |
| Live migration with in-memory state | Dehydrate on source, rehydrate on target before OnActivate; `MigrateOnIdle`, `[Immovable]` | O grain migration [o-life] | Rebalance without reload cost | No obvious mapping (new owner reloads from store); could serialize on graceful release (inferred) |
| Failure fences the activation | A failed state write poisons the in-memory copy and deactivates; next activation recovers committed state | OD Journaling "Staging and failure boundaries" [od-jrn]; O read failure fails activation [o-pers] | Never serve stale or uncommitted state | Must evict the cached actor on any failed commit or concurrency exception (easy to miss with a long-lived in-memory saga) |

## Placement & failover

| Capability | What it does | Who has it | Use case | Mapping |
|---|---|---|---|---|
| Deterministic hash placement | Owner chosen by hash of the id, no directory lookup | O `[HashBasedPlacement]` [o-place]; P `PartitionActivatorLookup` [p-pal]; D placement table [d-feat] | Cheap routing, one hop | This IS global partitioning (key to slot to node) |
| Directory placement (identity owner != host) | A directory records where each actor lives so only actors on a dead node move | O grain directory [o-place]; P `PartitionIdentityLookup`, DB lookup [p-il] | Fewer moves on topology change | No; slot = host, so a slot move moves all its actors. Accept, or note it |
| Load-aware placement | Pick the least-loaded node (CPU/memory/activation count, power of two choices, round-robin) | O resource-optimized (default 9.2+), activation-count [o-place]; P member strategies [p-ms] | Even load | Only at slot granularity (Wolverine capacity-aware agent assignment); hot keys cannot be spread |
| Locality affinity | Activate where the caller is, e.g. where the Kafka partition with that key is consumed | O `[PreferLocalPlacement]` [o-place]; P `LocalAffinityStrategy` [p-ms] | Per-key stream processing | Align Kafka partition count with slot count so the consumer node owns the slot (inferred) |
| Role / zone constrained placement | Only certain nodes host a type; filters by silo metadata (zone, tier) | O silo-role placement, placement filtering [o-place]; A `WithRole` [a-shard]; P kinds per member [p-cl]; D `entities` per host [d-cfg] | Heterogeneous deployments, GPU nodes | Restrict which nodes may own slots for an actor type |
| Rebalance on topology change | Reassign shards/partitions when nodes join or leave; pluggable allocation strategy | A `LeastShardAllocationStrategy`, `IShardAllocationStrategy` [a-shard]; P pull/push, full/delta modes [p-pil]; D [d-feat] | Scale out/in | Slot reassignment via Wolverine agents already exists |
| Communication-locality repartitioning and entropy rebalancing | Move chatty actors next to each other; balance memory/activation counts (experimental) | O activation repartitioner / rebalancer [o-place] | Cut cross-node hops | No obvious mapping (placement is hash-fixed) |
| Buffer during handoff | Messages for a moving shard are buffered and delivered after reallocation | A coordinator + singleton proxy buffer [a-shard] [a-single] | No errors during moves | Durable queues hold the backlog while a slot is unowned; a strength |
| Duplicate-activation guard | Single activation, with documented split-brain exceptions | O single activation via directory [o-place]; P "rare multiple activations" [p-pil]; A singleton split brain [a-single] | Correctness | Slot leadership plus saga version / optimistic concurrency as the fence; an old owner must stop writing (inferred) |
| N always-on workers | Keep N numbered workers alive and spread across nodes; per-silo partitioned services | A ShardedDaemonProcess [a-sdp]; O GrainService owns a hash-ring range [o-gs] | Projections, pollers | Already Wolverine agents; not an actor feature |
| Stateless worker pool | Many local activations per node, autoscaled, not individually addressable | O `[StatelessWorker]` [o-sw]; R basic services [r-svc] | Pre-aggregation, decompression | Plain Wolverine handlers; skip |

## Concurrency

| Capability | What it does | Who has it | Use case | Mapping |
|---|---|---|---|---|
| Turn-based, one message at a time per actor | No locks needed in actor code | O [o-sched], D per-actor lock [d-feat], R exclusive handlers [r-svc], A/P (actor model) | All | Partitioned sequential slot gives this, but per SLOT: unrelated keys on the same slot wait on each other (head-of-line blocking) |
| Per-key queue, keys concurrent | Different keys always run in parallel | R "queue per object key" [r-svc]; O, D (per actor) | Hot-key isolation | Only as fine as N slots; consider per-key sub-queues inside a slot |
| Read-only / shared handlers | Readers run concurrently with each other (and in R, beside the writer) | O `[ReadOnly]` [o-sched]; R shared handlers [r-svc] | Queries against actor state | Serve queries from the in-memory copy outside the slot queue (inferred design option) |
| Reentrancy (whole actor) | Turns from different requests may interleave while one awaits | O `[Reentrant]` [o-sched]; D opt-in reentrancy [d-re] | Throughput while waiting on I/O | No obvious mapping; avoid |
| Call-chain reentrancy | Only callbacks within the same call chain may re-enter (A->B->A) | O `AllowCallChainReentrancy` [o-sched]; D `Dapr-Reentrancy-Id`, `maxStackDepth` 32 [d-re] | Avoid A->B->A deadlock | `InvokeAsync` between two actors on the same slot, or a cycle, deadlocks until timeout; forbid or detect |
| Always-interleave / predicate | Mark a method, or decide per call, that it bypasses the turn lock | O `[AlwaysInterleave]`, `[MayInterleave]` [o-sched] | Ping, cancel, status | Exempt message types from partitioned processing (exists) |
| Deadlock breaking by timeout | Calls time out instead of hanging | O [o-sched]; D [d-feat]; P `RequestAsync` null on timeout [p-use] | Safety net | `InvokeAsync` timeout |
| Timer callbacks are turns | Timer ticks take the turn lock unless `Interleave = true` | O `GrainTimerCreationOptions.Interleave` [o-tr]; D [d-tr] | Consistent state in callbacks | Recurring messages go through the same slot queue; free |
| Blocking work blocks the actor | Sleeping or a slow call inside an exclusive handler queues everyone else | R [r-tim] (documented); all others implicitly | AI agent loops, slow I/O | Long LLM calls hold the slot; run them off-slot and send a result message back |
| Per-actor backpressure | Inbox capacity; sender sees `Backpressured` and retries | OD Messaging `MaxCapacity` [od-msg] | Protect a hot actor | No obvious mapping (queue limits are per slot/endpoint) |
| Stash during persist / recovery | Hold new commands until the write or replay completes | A stash, capacity, overflow strategies [a-pers] | Ordering under async persistence | Inline handling already waits for commit; skip |

## State & persistence

| Capability | What it does | Who has it | Use case | Mapping |
|---|---|---|---|---|
| Snapshot state, explicit write | State object loaded on activation; actor calls `WriteStateAsync` | O `IPersistentState<T>` [o-pers]; D saved after each call, transactional store required [d-ov] [d-tr] | Carts, sessions | Saga document persistence |
| Load once, serve from memory | State read on activation only, not per message | O [o-pers]; D [d-feat] | Latency | The core gain over today's per-message saga load |
| Multiple named state slices | Several named states per actor, each on its own provider | O `[PersistentState("cart","cartStore")]` [o-pers] | Split hot/cold data | No obvious mapping (one saga doc); skip probably |
| Optimistic concurrency | ETag / write precondition; violation is `InconsistentStateException` | O [o-pers]; OD journal preconditions [od-jrn] | Fence stale owners | Saga version / revision; doubles as the split-brain fence |
| Event-sourced actor | Persist events, replay on recovery, snapshots, delete to sequence number | A Persistence [a-pers]; O `JournaledGrain` [o-es]; OD Journaling [od-jrn] | Audit, digital twins | Marten/Polecat/Fisher aggregate stream; `FetchForWriting` |
| Persist vs PersistAsync | Choose stash-until-durable versus higher throughput with later handlers | A [a-pers] | Throughput tuning | Skip |
| Recovery customization | Skip snapshots, cap replay at a sequence, or disable recovery | A `Recovery` [a-pers] | Debugging, time travel | Event-sourced actor: load to version (inferred) |
| Durable collections | Journaled `IDurableDictionary`/`Log`/`Value` with automatic snapshots at append/byte thresholds | OD Journaling [od-jrn] | Fine-grained state without whole-doc rewrites | No obvious mapping |
| Watch state as a stream | Actor exposes `IAsyncEnumerable` over its durable log (streaming drafts) | OD Journaling [od-jrn] | AI agent token streaming, presence feeds | SignalR transport or event subscriptions (inferred) |
| State schema retirement | Unused state names retained for a grace period (7 days) then compacted | OD [od-jrn]; O version-tolerant serializers [o-pers] | Rolling deploys | Saga doc versioning; event upcasting |
| State + outgoing messages atomically | Outbox lives in the same journal commit as state | OD Messaging [od-msg]; R durable execution [r-svc] | No lost or phantom sends | Wolverine transactional outbox; a strength |
| Cross-actor ACID transactions | Distributed 2PC across actors' transactional state | O Transactions [o-tx] | Transfers | No obvious mapping; sagas + outbox instead. Skip |
| Operator state edit | Read, edit, JSON-patch or clear an actor's state from CLI/API | R `restate state edit/patch/clear` [r-intro]; D state HTTP API [d-feat] | Support fixes | CritterWatch saga views (inferred); must also evict the in-memory copy |

## Timers & reminders

| Capability | What it does | Who has it | Use case | Mapping |
|---|---|---|---|---|
| Volatile timers | In-memory, per activation; lost on deactivation or move; can change period | O `RegisterGrainTimer` [o-tr]; D timers [d-tr]; A scheduler (inferred) | Seconds-level polling, heartbeats | In-memory timer on the owning node; re-arm in the activation hook |
| Durable recurring reminders | Persisted; fire even when inactive and reactivate the actor | O reminders (minutes+, missed ticks skipped) [o-tr]; D reminders on Scheduler [d-tr]; A Akka.Reminders, cluster singleton scheduler [a-rem] | Billing cycles, device checks | Recurring messages declared on the actor = durable scheduled messages |
| Durable one-shot jobs | Run once at a time; retries, metadata, cancellable; time-sharded, owned per node | OD Durable Jobs (1-min shards, `MaxConcurrentJobsPerSilo`) [od-jobs]; A single reminder [a-rem]; R delayed send [r-tim] | Timeouts, appointment reminders | `ScheduleAsync` / `TimeoutMessage` |
| Named reminder management | Get, list, cancel one, cancel all by actor and name | O `GetReminder`/`UnregisterReminder` [o-tr]; D get/list/delete + CLI export/import [d-tr]; A `ListRemindersAsync`, `CancelAllRemindersAsync` [a-rem] | Reschedule, teardown | Needs schedules keyed by (actor, name); cancel-all on teardown |
| Repetitions, TTL, overwrite | `R5/PT1M` counts, ttl expiry, overwrite resets count | D [d-tr] | Bounded retries, trial periods | Small additions to recurring declarations |
| Missed-tick / redelivery policy | Skip missed ticks; latest-only recurring; ack/nack with max attempts and delivery window | O [o-tr]; A ack/nack, `DefaultMaxDeliveryWindow` [a-rem]; D `failurePolicy` drop/constant [d-tr] | Avoid storms after outages | Decide coalesce versus catch-up for recurring actor messages |
| Durable sleep in handler | `await` a durable delay inside the method | R `ctx.sleep` [r-tim]; OD Durable Tasks durable delays [od-tasks] | Linear workflow code | No obvious mapping (use a scheduled self-message) |
| Cron | Calendar schedules | R has none native (pattern only) [r-tim]; A.Reminders fixed interval only [a-rem] | Nightly jobs | Wolverine recurring schedules; possible advantage |

## Messaging & request/reply

| Capability | What it does | Who has it | Use case | Mapping |
|---|---|---|---|---|
| Request/response to an actor | Typed call returning a result | O interface calls [o-sched]; P `RequestAsync` [p-use]; D HTTP invoke [d-feat]; R call [r-inv] | Queries, commands needing an answer | `InvokeAsync<T>` routed to the owning node; needs a cross-node reply path |
| One-way send | Fire and forget, no response | O `[OneWay]` [o-obs]; R send [r-inv] | Telemetry | `SendAsync`; free |
| Delayed send | Deliver at a later time | R [r-tim]; OD `DeliverAt` [od-msg] | Timeouts | `ScheduleAsync`; free |
| Durable actor-to-actor messaging | Outbox/inbox with dedupe window (7 d), retry budget (6 h), dead letters | OD Messaging [od-msg]; A sharding reliable delivery (`ShardingProducerController`) [a-shard] | Exactly-once effect between actors | Durable inbox/outbox + idempotency; a strength |
| Idempotency key + attach | Retried request returns the first result; attach to a running invocation | R [r-inv] [r-mng] | API retries | Message-id dedupe yes; "attach to result" no obvious mapping |
| Durable async methods | Method survives crashes across awaits; signals, cancel with reason, task references | OD Durable Tasks [od-tasks]; R workflows, awakeables [r-svc] | Long agent loops, approvals | No obvious mapping; sagas are the message-driven equivalent |
| Observers / push to clients | Clients register callbacks; manager expires stale subscribers | O `IGrainObserver`, `ObserverManager` [o-obs] | Live UI, presence | SignalR transport / publish events (inferred) |
| Streams that activate consumers | Logical streams; implicit subscriptions activate the actor; rewindable | O streams [o-str]; P cluster pub-sub (experimental, persistent subs, batching) [p-ps]; R Kafka to handler [r-inv] | Per-key stream processing | Broker listeners + partitioned routing by key |
| Call filters / middleware | Intercept incoming and outgoing calls | O grain call filters [o-filt] | Auth, logging, error mapping | Wolverine middleware; a strength |
| Ambient context propagation | Key/values flow with the call chain | O `RequestContext` [o-filt]; D reentrancy id [d-re] | Tenant, user, trace | Envelope headers; free |
| Cancellation propagation | Cancel tokens flow into the actor call; durable cancel with reason | O observers CT [o-obs]; OD [od-tasks]; R cancel/kill [r-mng] | Abort long work | No obvious mapping for an in-flight turn |

## Observability & management

| Capability | What it does | Who has it | Use case | Mapping |
|---|---|---|---|---|
| Activation metrics | Activations, created/destroyed/collected, failed activations, reminder tardiness | O meters [o-mon]; P activation and restart counts [p-cl] | Capacity, thrash detection | OTEL meters per actor type and slot |
| Where is actor X / shard stats | Entity location, per-region shards and entities, cluster-wide counts | A `GetEntityLocation`, `GetShardRegionState`, `GetClusterShardingStats` [a-shard] | Ops, debugging | Slot table + registry answer it; needs an API/CLI |
| Tracing incl. timers and lifecycle | Spans for calls, timer callbacks, activation, storage | O [o-mon] [o-tr] | Debugging | Wolverine OTEL; add spans for load/evict |
| SQL over invocations, queues, locks, state | Query inbox per object, held locks, journals, state | R `sys_invocation`, `sys_inbox`, `sys_locks`, `state` [r-intro] | Stuck-actor diagnosis | Registry + saga tables + node tables are queryable; CritterWatch |
| Cancel / kill / pause / resume / restart / purge | Operator control of individual invocations | R [r-mng] | Poison handling | DLQ replay exists; per-actor pause has no obvious mapping |
| Diagnostic events as test barriers | Runtime events (created, completed, wait started) used instead of polling in tests | OD `DurableTaskEvents` [od-tasks] | Deterministic tests | Tracked sessions; a strength |
| Stale placement repair | Tool to purge leftover sharding data after a crash | A RepairTool [a-shard] | Recovery | Registry cleanup / reassignment command |

## Tenancy

| Capability | What it does | Who has it | Use case | Mapping |
|---|---|---|---|---|
| Namespace / scope isolation | Same key in different scopes = different object, state, queue, lock and idempotency keys | R scopes [r-flow]; D namespaces [d-ov]; O, A, P none built in (inferred) | SaaS | Tenant id as part of actor identity and hash; tenant-aware saga storage |
| Per-tenant concurrency budgets | Concurrency limits per scope, plus two nested limit keys (tenant/user) | R flow control [r-flow] (rate limits planned) | Noisy-neighbour control | No obvious mapping (slot-level only) |
| Per-tenant or per-state storage | Route state to a named store | O named providers per state [o-pers] | Database per tenant | Wolverine tenant-aware persistence; free (inferred) |

[o-life]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-lifecycle
[o-tr]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/timers-and-reminders
[o-id]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-identity
[o-place]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-placement
[o-sched]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/request-scheduling
[o-sw]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/stateless-worker-grains
[o-obs]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/observers
[o-str]: https://learn.microsoft.com/en-us/dotnet/orleans/streaming/
[o-gs]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grainservices
[o-tx]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/transactions
[o-pers]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-persistence/
[o-es]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/event-sourcing/
[o-filt]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/interceptors
[o-mon]: https://learn.microsoft.com/en-us/dotnet/orleans/host/monitoring/
[od]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/README.md
[od-jrn]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/Journaling/README.md
[od-jobs]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/DurableJobs/README.md
[od-msg]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/Messaging/README.md
[od-tasks]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/DurableTasks/README.md
[a-shard]: https://getakka.net/articles/clustering/cluster-sharding.html
[a-pers]: https://getakka.net/articles/persistence/event-sourcing.html
[a-single]: https://getakka.net/articles/clustering/cluster-singleton.html
[a-rem]: https://www.nuget.org/packages/Akka.Reminders
[a-sdp]: https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/clustering/cluster-sharded-daemon-process.md
[d-ov]: https://docs.dapr.io/developing-applications/building-blocks/actors/actors-overview/
[d-feat]: https://docs.dapr.io/developing-applications/building-blocks/actors/actors-features-concepts/
[d-tr]: https://docs.dapr.io/developing-applications/building-blocks/actors/actors-timers-reminders/
[d-re]: https://docs.dapr.io/developing-applications/building-blocks/actors/actor-reentrancy/
[d-cfg]: https://docs.dapr.io/developing-applications/building-blocks/actors/actors-runtime-config/
[p-cl]: https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster.md
[p-il]: https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/identity-lookup-net.md
[p-pil]: https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/partition-idenity-lookup.md
[p-pal]: https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/partition-activator-lookup.md
[p-ms]: https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/member-strategies.md
[p-use]: https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/using-cluster-net.md
[p-ps]: https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/pub-sub.md
[r-svc]: https://docs.restate.dev/foundations/services
[r-inv]: https://docs.restate.dev/foundations/invocations
[r-tim]: https://docs.restate.dev/develop/ts/durable-timers
[r-intro]: https://docs.restate.dev/services/introspection
[r-mng]: https://docs.restate.dev/services/invocation/managing-invocations
[r-flow]: https://docs.restate.dev/services/flow-control

Source notes: proto.actor/docs URLs returned 404 to the fetcher, so Proto.Actor rows cite the website's source
markdown on GitHub. The Akka.NET sharding page did not mention LRU passivation strategies or external shard
allocation, so they are left out. Dapr's overview page says reminders persist in the actor state provider, but the
timers/reminders page says they persist in the Dapr Scheduler. The newer page is cited here.
