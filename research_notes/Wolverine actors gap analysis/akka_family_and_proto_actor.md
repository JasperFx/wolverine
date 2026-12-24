# Akka family (Akka JVM, Apache Pekko, Akka.NET) and Proto.Actor: capability inventory for a Wolverine actors gap analysis

Research date 2026-12-23. Versions seen in fetched sources: Akka core 2.11.2, Akka Projections / Distributed Cluster 1.7.3,
Akka Management 1.7.0, Apache Pekko 2.0.0 docs ("current"), Akka.NET 1.5.76 (stable) and 1.6.0-beta10 (prerelease),
Phobos 2.12.x. "(unverified)" marks anything I did not read in a fetched source. Inferences about Wolverine are mine and
are kept in the Inferences blocks. Wolverine baseline used for comparison (from the task brief and
`docs/guide/durability/actors.md`): durable sagas held in memory on one node, placed by hashing identity to slots,
per-actor mailboxes, state saved on every message, durable reminders, registry, idle passivation, long-running steps; no
supervision trees, no streams, no read-only handlers, `InvokeAsync` between actors can deadlock, and a message type
handled by an actor cannot be handled by anything else.

Short source keys used below:

- [akka-shard] https://doc.akka.io/libraries/akka-core/current/typed/cluster-sharding.html
- [akka-ft] https://doc.akka.io/libraries/akka-core/current/typed/fault-tolerance.html
- [akka-pers] https://doc.akka.io/libraries/akka-core/current/typed/persistence.html
- [akka-snap] https://doc.akka.io/libraries/akka-core/current/typed/persistence-snapshot.html
- [akka-ds] https://doc.akka.io/libraries/akka-core/current/typed/durable-state/persistence.html
- [akka-res] https://doc.akka.io/libraries/akka-core/current/typed/replicated-eventsourcing.html
- [akka-rd] https://doc.akka.io/libraries/akka-core/current/typed/reliable-delivery.html
- [akka-ip] https://doc.akka.io/libraries/akka-core/current/typed/interaction-patterns.html
- [akka-sdp] https://doc.akka.io/libraries/akka-core/current/typed/cluster-sharded-daemon-process.html
- [akka-sbr] https://doc.akka.io/libraries/akka-core/current/split-brain-resolver.html
- [akka-mbox] https://doc.akka.io/libraries/akka-core/current/typed/mailboxes.html
- [akka-disp] https://doc.akka.io/libraries/akka-core/current/typed/dispatchers.html
- [akka-rout] https://doc.akka.io/libraries/akka-core/current/typed/routers.html
- [akka-stash] https://doc.akka.io/libraries/akka-core/current/typed/stash.html
- [akka-life] https://doc.akka.io/libraries/akka-core/current/typed/actor-lifecycle.html
- [akka-ddata] https://doc.akka.io/libraries/akka-core/current/typed/distributed-data.html
- [akka-streams-actor] https://doc.akka.io/libraries/akka-core/current/stream/actor-interop.html
- [akka-ptest] https://doc.akka.io/libraries/akka-core/current/typed/persistence-testing.html
- [akka-synctest] https://doc.akka.io/libraries/akka-core/current/typed/testing-sync.html
- [akka-roll] https://doc.akka.io/libraries/akka-core/current/additional/rolling-updates.html
- [akka-proj] https://doc.akka.io/libraries/akka-projection/current/overview.html
- [akka-proj-run] https://doc.akka.io/libraries/akka-projection/current/running.html
- [akka-dc] https://doc.akka.io/libraries/akka-distributed-cluster/current/index.html
- [akka-mgmt] https://doc.akka.io/libraries/akka-management/current/index.html
- [akka-lic] https://doc.akka.io/libraries/akka-core/current/project/licenses.html
- [akka-bsl-faq] https://akka.io/bsl-license-faq
- [pekko-shard] https://pekko.apache.org/docs/pekko/current/typed/cluster-sharding.html
- [net-shard] https://getakka.net/articles/clustering/cluster-sharding.html
- [net-rel] https://github.com/akkadotnet/akka.net/releases
- [net-rd] https://getakka.net/articles/actors/reliable-delivery.html
- [net-shard-rd] https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/clustering/cluster-sharding-delivery.md
- [net-ft] https://getakka.net/articles/actors/fault-tolerance.html
- [net-recv] https://getakka.net/articles/actors/receive-actor-api.html
- [net-mbox] https://getakka.net/articles/actors/mailboxes.html
- [net-pers] https://getakka.net/articles/persistence/event-sourcing.html
- [net-sdp] https://getakka.net/articles/clustering/cluster-sharded-daemon-process.html
- [net-sbr] https://getakka.net/articles/clustering/split-brain-resolver.html
- [net-rout] https://getakka.net/articles/actors/routers.html
- [net-sched] https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/actors/schedulers.md
- [net-test] https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/actors/testing-actor-systems.md
- [net-ptest] https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/persistence/persistence-testing.md
- [net-rem] https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders/README.md
- [net-rem-bench] https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders.Benchmarks/README.md
- [net-host] https://github.com/akkadotnet/Akka.Hosting
- [pbm-shard] https://cmd.petabridge.com/articles/commands/cluster-sharding-commands.html
- [phobos] https://petabridge.com/blog/phobos-2.0-released/
- [pa-cluster] https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster.md
- [pa-codegen] https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/codegen-net.md
- [pa-il] https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/identity-lookup-net.md
- [pa-pil] https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/partition-idenity-lookup.md
- [pa-db] https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/db-identity-lookup.md
- [pa-ps] https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/cluster/pub-sub.md
- [pa-pers] https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/persistence.md
- [pa-pp] https://github.com/asynkron/protoactor-website/blob/master/hugo/content/docs/persistence-proto-persistence.md
- [pa-repo] https://github.com/asynkron/protoactor-dotnet

## 1. Supervision and fault tolerance

### Takeaway
Akka's own typed API retreated from "restart by default" to "stop by default" and tells users to put validation errors in
the message protocol, keeping supervision for unexpected failures such as a broken connection. For persistent entities the
practical recipe on both JVM and .NET is one thing: restart with exponential backoff when the journal fails. Death watch
(lifecycle notification) is the part with no per-message-retry equivalent.

### Cited Findings
- Typed Akka: an actor that throws with no supervision strategy is **stopped**; classic Akka restarted by default. — [akka-ft]
- Guidance: model validation errors as protocol replies, not exceptions; use "let it crash" for failures outside the actor's control (example: broken database connection), because the sender usually can't act on them. — [akka-ft]
- API: `Behaviors.supervise(behavior).onFailure[Ex](strategy)`; strategies `SupervisorStrategy.restart`, `.resume` (ignore failure, keep state, next message), `.stop`; `restart.withLimit(maxNrOfRetries, withinTimeRange)` (doc example 10 restarts in 10 s); nested `supervise` for per-exception-type strategies. — [akka-ft]
- On restart the original behavior is re-installed, so in-memory state is discarded; children created in `setup` are stopped by default (`restart.withStopChildren(false)` keeps them). `PreRestart` signal before restart; `PostStop` is not emitted on restart. — [akka-ft]
- Failure bubbling: parent must `watch` the child; failed child yields `ChildFailed` (extends `Terminated`); an unhandled `Terminated` makes the parent fail with `DeathPactException`; only the immediate parent sees the original exception by default. — [akka-ft]
- Death watch: `context.watch` gives `Terminated` when the watched actor stops permanently (not on restart); `watchWith` delivers a custom message; works on any `ActorRef`, not only children; `Terminated` is also sent when the watched actor's cluster node is removed; watching an already-dead actor gives an immediate message. — [akka-life]
- Persistent entities: default is that the actor **stops** on journal failure; override with `onPersistFailure(SupervisorStrategy.restartWithBackoff(...))` (examples min 10 s, max 30/60 s, random factor 0.1/0.2). Signals `PersistFailed`, `RecoveryFailed`, `PersistRejected`. Stashed commands survive a persist failure only if a backoff strategy is defined. — [akka-pers]
- Sharding restarts a remembered entity that stops without passivating after `entity-restart-backoff` (default 10 s); `shard-failure-backoff` 10 s; `coordinator-failure-backoff` 5 s. — [akka-shard]
- Akka.NET (classic model): each actor supervises its children; directives `Resume`, `Restart`, `Stop`, `Escalate`; default decider stops on `ActorInitializationException` and `ActorKilledException` and **restarts on any other exception**; `maxNrOfRetries`/`withinTimeRange` cap restarts (child is stopped when exceeded); `SupervisorStrategy.StoppingStrategy` available. — [net-ft]
- Akka.NET persistence: `OnPersistFailure` logs and stops the actor; `OnPersistRejected` logs and continues; docs recommend wrapping persistent actors in `BackoffSupervisor` with `Backoff.OnStop` (example 3 s min, 30 s max, 0.2 random factor). — [net-pers]
- Akka.NET lifecycle hooks: `PreStart`, `PostStop`, `PreRestart` (default stops all children and calls `PostStop`), `PostRestart` (default calls `PreStart`). `Context.Watch`/`Terminated`/`Unwatch`. — [net-recv]
- A recent Akka.NET change: remembered shard entities now honour `SupervisionStrategy` decisions and stop if the decider returns `Stop` or the restart limit is hit. — [nuget release notes surfaced by search](https://www.nuget.org/packages/Akka.Cluster.Sharding)
- Proto.Actor: on a grain exception the framework sends a `GrainErrorResponse` and the client throws. — [pa-codegen]

### Inferences
- What supervision buys a business system, as documented: (a) discard possibly corrupt in-memory state and reload; (b) back off while a dependency is down, at the actor level rather than per message; (c) lifecycle notification via watch; (d) scoped resource cleanup hooks. Akka itself says business-rule failures belong in replies, which is what Wolverine's per-message policies plus return values already cover.
- For Wolverine, (a) maps to "evict the cached saga on handler failure or failed commit" (the existing checklist calls this out). (b) is the real gap candidate: an actor-level circuit breaker, i.e. pause one actor's mailbox with backoff when its storage or a dependency fails, instead of every queued message burning its own retries. `resume` (keep state, skip message) vs `restart` (reload state) vs `stop` (passivate) is a compact, three-way per-exception choice that could be expressed on top of existing error policies.
- Death watch has no Wolverine equivalent. A durable analogue would be "notify me when actor X completes / is deleted" (a registry subscription that publishes a message), useful for parent/child sagas.
- Akka's restart-limit semantics (N failures in a window, then stop) are an actor-level poison detector; Wolverine's dead letter queue is per message. An actor that fails every message could be parked as a unit.

### Gaps
- `restartWithBackoff` parameters and defaults are in the `SupervisorStrategy` API docs, not on the fetched fault-tolerance page; only the persistence page examples were read.
- Akka.NET `BackoffSupervisor` reference page and `AllForOneStrategy` details were not on the fetched page.
- Proto.Actor supervision docs were not fetched (its README page lists no feature set).

## 2. Behaviours and state machines (Become, FSM, stash, receive timeout, timers, stop)

### Takeaway
The durable-entity APIs in Akka deliberately forbid behaviour switching (state decides the handler set instead), so the
features that matter for a saga-like actor are stash with a bounded capacity, keyed in-memory timers with fixed-delay vs
fixed-rate semantics, receive timeout, and a custom stop message for graceful shutdown.

### Cited Findings
- `EventSourcedBehavior` and `DurableStateBehavior` cannot return a new `Behavior`; dispatch by state (`forStateType(...)`, e.g. Blank/Draft/Published blog post). Reason given for durable state: behaviour can't be reconstructed from stored state. — [akka-pers], [akka-ds]
- Typed stash: `Behaviors.withStash(capacity)` (capacity mandatory), `StashBuffer.stash`, `unstashAll(behavior)`, `unstash(behavior, n, wrap)` for incremental replay, `isFull`; exceeding capacity throws `StashOverflowException`; during `unstashAll` the actor handles no new messages and can starve others on its thread. Use cases: load initial state from a DB; process one at a time while a save is pending. — [akka-stash]
- Persistence stash: commands arriving during a persist or during recovery are stashed automatically; `Effect.stash()` / `thenUnstashAll()` for user stashing; `akka.persistence.typed.stash-capacity = 10000` (shown as config), per-entity `.withStashCapacity(n)`; when full, commands are **dropped**; the stash is in memory and lost on passivation, rebalance, or restart after an exception. Task-manager example: stash commands for other task ids until `EndTask`. — [akka-pers]
- Timers: `Behaviors.withTimers` gives `TimerScheduler` with `startSingleTimer`, `startTimerWithFixedDelay`, `startTimerAtFixedRate`. Timers are keyed; starting with an existing key cancels the old one and a cancelled timer's message is never received even if already enqueued; timers cancel when the actor stops or restarts. Fixed-delay does not catch up after a stall; fixed-rate bursts to catch up (e.g. after a GC pause); docs say prefer fixed-delay when unsure. — [akka-ip]
- Stop: actor returns `Behaviors.stopped`; parent can `context.stop` only children; stopping a parent stops children; `PostStop` for cleanup. — [akka-life]
- Akka.NET: `Become(handler)`, `BecomeStacked`/`UnbecomeStacked` (unbalanced pushes leak); a restarted actor reverts to its original behaviour. — [net-recv]
- Akka.NET stash: `IWithStash` (deque mailbox, unbounded by default), `IWithUnboundedStash`, capacity via `Props.WithStashCapacity(n)` or HOCON `stash-capacity`; overflow throws `StashOverflowException`; `IStash.IsFull/Capacity/Count`; `PreRestart` unstashes so the new incarnation gets the messages. — [net-recv]
- Akka.NET persistence internal stash overflow strategies: `ThrowOverflowExceptionStrategy` (default), `DiscardToDeadLetterStrategy`, `ReplyToStrategy`; global `akka.persistence.internal-stash-overflow-strategy`; docs advise a bounded stash rather than a bounded mailbox for persistent actors. — [net-pers]
- Akka.NET receive timeout: `Context.SetReceiveTimeout(TimeSpan)` delivers `ReceiveTimeout` after each idle period until set to null; a timeout may be enqueued right after another message. — [net-recv]
- Akka.NET timers: `IWithTimers` (since 1.4.4, recommended) with `Timer.StartSingleTimer` and `Timer.StartPeriodicTimer`, cancelled automatically when the actor terminates; `IScheduler` underneath. — [net-sched]
- Akka.NET stop semantics: `Context.Stop` (async, remaining mail to dead letters), `PoisonPill` (ordinary queued message), `Kill` (throws `ActorKilledException`, supervisor decides), `GracefulStop(timeout, message)` awaits termination. Persistent actors should not use `PoisonPill` because stashed commands can be skipped; use an explicit shutdown message. — [net-recv], [net-pers]
- Akka.NET has an FSM article and a `persistent-fsm.md` article in its docs tree; JVM rolling-update docs treat PersistentFSM as legacy to migrate to EventSourcedBehavior. — [docs tree](https://github.com/akkadotnet/akka.net/tree/dev/docs/articles), [akka-roll]

### Inferences
- "State decides which commands are valid" (`forStateType`, `Effect.unhandled`) is a pattern Wolverine sagas can already write by hand; a small declarative form (handler valid only in states X, otherwise a typed refusal or a deferral) would match what Akka users expect from Become/FSM without behaviour swapping.
- Stash is the capability with a real Wolverine gap: "defer this message until the actor reaches a state, then replay in order". Today the choices are reject, retry later, or schedule. A durable defer (park in the actor's mailbox/inbox with a capacity and an overflow policy of drop / dead-letter / reply) would be stronger than Akka's, whose stash is memory-only and lost on passivation.
- In-memory keyed timers with replace-by-key semantics are a cheap complement to durable reminders: debounce, batch-after-timeout (Akka's `Buncher` example), short timeouts. Akka's "cancelled timer never delivers even if enqueued" is the detail to copy.
- Receive timeout is how Akka.NET and Proto.Actor users implement passivation by hand; Wolverine's built-in idle passivation already covers the common case.

### Gaps
- `context.setReceiveTimeout` in typed Akka and the typed replacement for PoisonPill were not on the fetched pages.
- Akka.NET FSM article content and `INotInfluenceReceiveTimeout` were not read.

## 3. Mailboxes, dispatchers, routers

### Takeaway
Akka offers bounded, priority and control-aware mailboxes plus dispatcher bulkheads; overflow of the non-blocking bounded
mailbox goes to dead letters rather than back-pressuring the sender. Routers are local load-spreading devices, and the
docs point to sharding for anything needing stable routing.

### Cited Findings
- Default typed mailbox `SingleConsumerOnlyUnboundedMailbox` (MPSC, unbounded, non-blocking). Selection via `MailboxSelector.bounded(capacity)` or `MailboxSelector.fromConfig(path)` at spawn. — [akka-mbox]
- Built-ins: `UnboundedMailbox`, `NonBlockingBoundedMailbox` (overflow to dead letters, never blocks), `UnboundedControlAwareMailbox`, `UnboundedPriorityMailbox`, `UnboundedStablePriorityMailbox` (FIFO among equal priority), `BoundedMailbox`, `BoundedPriorityMailbox`, `BoundedStablePriorityMailbox`, `BoundedControlAwareMailbox` (the bounded blocking ones block the sender only if `mailbox-push-timeout-time` is non-zero; docs say use zero). — [akka-mbox]
- Control-aware mailboxes deliver messages extending the marker trait `akka.dispatch.ControlMessage` ahead of ordinary ones. — [akka-mbox]
- Unbounded mailboxes can exhaust memory when senders outpace the actor (also stated on the fire-and-forget pattern: overloaded inbox can cause `OutOfMemoryError`). — [akka-mbox], [akka-ip]
- Dispatchers: default dispatcher is a fork-join pool; `throughput` controls messages per actor per turn (lower = fairer); `PinnedDispatcher` gives one thread per actor; `DispatcherSelector.default()/blocking()/sameAsParent()/fromConfig()`. Blocking work must go to a dedicated dispatcher (bulkheading; sample fixed pool of 16, throughput 1) or it starves every actor on the default dispatcher. Java 21+: `executor = "virtual-thread-executor"` for the blocking dispatcher. — [akka-disp]
- Typed routers: `Routers.pool` (local children, round-robin default, wrap routee in `supervise` to restart) and `Routers.group` (ServiceKey via receptionist, cluster-aware, random default, messages dropped as `Dropped` if no routees); `withConsistentHashingRouting(virtualNodesFactor, mapping)` is best-effort when the routee set changes; `withBroadcastPredicate`; `preferLocalRoutees`. The router is itself an actor and can be a bottleneck; for stable routing the page points to Cluster Sharding. — [akka-rout]
- Akka.NET mailboxes documented: `UnboundedMailbox` (default) and `UnboundedPriorityMailbox` (subclass, override `PriorityGenerator`, lower value first, order among equal priority undefined; stashing with it is discouraged because unstashed messages bypass priority). Per-actor config via `Props.WithMailbox("name")` or HOCON deployment. — [net-mbox]
- Akka.NET routers: RoundRobin, Broadcast, Random, ConsistentHashing (`IConsistentHashable`, `ConsistentHashableEnvelope`, `WithHashMapping`; `virtual-nodes-factor` 10), TailChopping, ScatterGatherFirstCompleted, SmallestMailbox (pool only). `DefaultResizer` defaults: disabled, lower-bound 1, upper-bound 10, messages-per-resize 10, rampup-rate 0.2, backoff-rate 0.1, pressure-threshold 1, backoff-threshold 0.3. Pool routers escalate routee failures by default. — [net-rout]

### Inferences
- Control-aware / priority delivery is a concrete Wolverine gap that maps cleanly: let a small set of message types (cancel, pause, status ping, "stop the long-running step") jump an actor's mailbox ahead of queued work. The checklist's Orleans `[AlwaysInterleave]` row is the reentrant cousin; Akka's version keeps single-threading and only reorders.
- Per-actor bounded mailbox with an explicit overflow policy is the second gap. Akka's own policy (drop to dead letters) is weak; Wolverine could offer reject-to-sender / dead-letter / shed-oldest per actor type, which lines up with Orleans.Durable's `MaxCapacity` in the checklist.
- Dispatcher bulkheads correspond to Wolverine's local queue / endpoint parallelism settings; the equivalent actor feature is assigning actor types to separate slot topologies so one noisy type can't starve another. Routers and resizers correspond to plain handlers with parallelism; no gap.
- Tail chopping and scatter-gather are request-fan-out helpers; in Wolverine these are application code over `InvokeAsync`, low priority.

### Gaps
- Akka.NET bounded and control-aware mailboxes: the fetched mailbox page lists only two types; whether .NET ships `UnboundedControlAwareMailbox` was not confirmed (unverified).
- Default values for `throughput` and fork-join parallelism are in reference.conf, not on the fetched page.

## 4. Request/reply (ask, pipeTo, replies from sharded entities)

### Takeaway
Akka documents ask as costly and hard to tune (timeouts, receiver unaware of timeout), provides typed building blocks
that keep replies inside the actor's single thread (`context.ask`, `pipeToSelf`, `StatusReply`, enforced replies), and
recommends that sharded entities reply by sending a message to the requester's entity id rather than to an actor
reference. None of this involves a blocking wait inside the callee, which is why Akka has no A-to-B-to-A deadlock.

### Cited Findings
- `context.ask(target, replyTo => Request)` with mandatory timeout maps success/failure into a message for the asking actor; listed problems: one response only; on timeout the receiver doesn't know and may still process; timeouts are hard to tune, especially for chained asks. — [akka-ip]
- Ask from outside (`AskPattern.ask`, `?`) returns a Future; same timeout problems; callbacks run on another thread. — [akka-ip]
- `StatusReply` + `askWithStatus`: one reply type for success or validation error; errors arrive as `StatusReply.ErrorMessage`, distinguishable from timeouts; `StatusReply.Ack`. — [akka-ip]
- `pipeToSelf(future)`: turn an async result into a message so continuation runs inside the actor; cost is wrapper-message boilerplate. — [akka-ip]
- Per-session child actor and a documented (not built-in) `Aggregator` for multi-reply fan-out; latency tail chopping example with `nextRequestAfter` / `finalTimeout`. — [akka-ip]
- Responding to a sharded actor: put the requester's `entityId` in the request and reply through sharding, because a reply to `ctx.self` goes to dead letters if the requester has moved or passivated; `EntityRef` can be carried in messages but needs a custom serializer; message adapters can't be used on this path. — [akka-ip]
- Enforced replies: `EventSourcedBehavior.withEnforcedReplies` / `DurableStateBehavior.withEnforcedReplies` require a `ReplyEffect` (`Effect.reply`, `thenReply`, `noReply`, `thenNoReply`), making a forgotten reply a compile error. — [akka-pers], [akka-ds]
- Persist-then-reply: `Effect.persist(event).thenReply(replyTo)(state => ...)`; side effects after persist are at-most-once (skipped if persist fails, not re-run on restart). — [akka-pers]
- Queries from memory: durable-state docs say reads are served from memory since each entity lives on one node; `Effect.none()`/`Effect.reply` for read-only commands. Reads still pass through the mailbox. — [akka-ds]
- Akka.NET: `Ask` costs more than `Tell` (timeout tracking, Task-to-actor bridge, must work over remoting), "use only when necessary"; exceptions are not forwarded automatically (send `Status.Failure`); `PipeTo` for task results; don't touch actor state from task callbacks. — [net-recv]
- Akka.NET 1.6.0-beta10 changes the default Ask timeout from infinite to 5 seconds (breaking). — [net-rel]
- Proto.Actor generated grain clients take a `CancellationToken` (`CancellationTokens.FromSeconds(5)`) and return **null on timeout**; the docs warn callers must check. Grain methods "should almost always return a response". — [pa-codegen]
- Streams `ask` operator bounds the number of in-flight asks to `parallelism`, giving back pressure against a single actor. — [akka-streams-actor]

### Inferences
- Wolverine's deadlock comes from a caller actor holding its turn while awaiting `InvokeAsync` to another actor. Akka's answer is structural: the caller's turn ends when it sends; the reply is a new message (`context.ask` adapter / `pipeToSelf`). A Wolverine equivalent would be a "request then continue" primitive: send a request tagged with a continuation, end the turn, and deliver the reply (or a timeout message) to a designated handler on the same actor. That removes same-slot and cyclic deadlocks without reentrancy.
- "Reply to entity id, not to a reference" is already natural in Wolverine (replies are routed messages); documenting the pattern and supplying a correlation helper would be most of the work.
- Typed replies distinguishing validation refusal from timeout (`StatusReply`) and compile-time enforced replies map to return-type conventions on actor handlers plus an analyzer.
- Read-only handlers: Akka does not have them either (queries queue in the mailbox). Orleans and Restate do. So this gap is a comparison with Orleans, not with Akka.

### Gaps
- No Akka doc sentence found that literally says "avoid ask between actors"; the guidance is the documented problem list above and Akka.NET's "use only when necessary".
- Typed `AskPattern` default timeouts are user-supplied; no default exists to cite.

## 5. Cluster sharding in depth (passivation, remember entities, allocation, handoff, daemon processes, singleton, leases, SBR, multi-DC)

### Takeaway
JVM Akka's sharding is well ahead of Akka.NET's on memory management (active-entity limits with LRU/LFU/admission
policies) and placement (external allocation for Kafka partition alignment, consistent-hashing allocation for
co-locating entity types, app-version aware allocation during rolling updates). Its costs are a fixed shard count,
coordinator state, remember-entities overhead, and slow, conservative failover (about 45 s with defaults).

### Cited Findings
Passivation
- Default: idle-entity passivation, timeout 120 s (`akka.cluster.sharding.passivation.default-idle-strategy.idle-entity.timeout`); only messages sent through sharding count as activity (self-messages and direct `ActorRef` sends do not); disabled with `strategy = none`, and automatically when remember-entities is on. — [akka-shard]
- Recommended `strategy = default-strategy` (will become the default later): segmented LRU main area + frequency-sketch admission filter + adaptive (hill-climbing) admission window; `active-entity-limit` 100000 when selected; limit is per region, split evenly among active shards; can be combined with an idle timeout. — [akka-shard]
- Custom policies: `least-recently-used`, `most-recently-used`, `least-frequently-used` (optional `dynamic-aging`), segmented LRU (`segmented.levels`, `proportions`), `admission.window.proportion` default 1%, `admission.filter = frequency-sketch`. — [akka-shard]
- Passivation flow: entity sends `ClusterSharding.Passivate` to its shard, optional stop message, messages arriving meanwhile are buffered and delivered to the next incarnation; `stop-timeout` 10 s. — [akka-shard]
- Pekko 2.0.0 has the same strategy set but marks every strategy except idle passivation "may change"; its page shows `stop-timeout` 60 s (conflicts with the 10 s read from the Akka page; one of the two extractions may be wrong). — [pekko-shard]
- Akka.NET: `passivate-idle-entity-after` / `ClusterShardingSettings.PassivateIdleEntityAfter` and manual `Passivate` after `SetReceiveTimeout`; no LRU or active-entity limit documented. — [net-shard]

Remember entities
- `remember-entities = on` restarts entities after rebalance or crash (otherwise they start on next message); state is not restored unless the entity is persistent; start/stop writes add overhead (batched, `max-updates-per-write` 100); an entity must `Passivate` to stop for good. Stores: `ddata` (default, LMDB on disk; needs `--add-opens` on Java 17; path includes remote port) or `eventsourced` (needs journal). — [akka-shard]
- Akka.NET: same feature; docs call `eventsourced` faster and more scalable than `ddata` and recommend a separate journal for sharding data so it can be purged in isolation; `Context.Stop`/`PoisonPill` don't work for remembered entities. — [net-shard]

Allocation and rebalance
- `number-of-shards` default 1000, same on all nodes, cannot change without stopping the whole cluster; rule of thumb 10x max nodes. — [akka-shard]
- `LeastShardAllocationStrategy` defaults: `rebalance-interval` 10 s, `rebalance-absolute-limit` 0 (new algorithm off; recommended on), `rebalance-relative-limit` 0.1, `rebalance-threshold` 1, `max-simultaneous-rebalance` 3. — [akka-shard]
- `ExternalShardAllocationStrategy` + `ExternalShardAllocation` client: shard locations set explicitly, applied on next rebalance, stored in one ddata `LWWMap`; documented use case is co-locating shards with Kafka partition consumers (Alpakka Kafka). — [akka-shard]
- `ConsistentHashingShardAllocationStrategy(rebalanceLimit)`: co-locates shards of different entity types that share a shard id; one instance per entity type. — [akka-shard]
- Rolling updates: set `akka.cluster.app-version`; the default strategy avoids allocating shards to old nodes and rebalance is disabled during the rollout; shards stopped on old nodes are allocated on new nodes without waiting for rebalance. Kubernetes: derive app-version from the Deployment revision annotation. — [akka-roll]
- Akka.NET: `LeastShardAllocationStrategy(absoluteLimit, relativeLimit)` and custom `IShardAllocationStrategy`; external and consistent-hashing strategies are not on the Akka.NET sharding page. — [net-shard]

Handoff and buffering
- `handoff-timeout` 60 s; entities not handling the stop message within `handoff-timeout - 5 s` are stopped forcibly; region `buffer-size` 100000 messages while a shard location is unknown; `retry-interval` 2 s. Kubernetes' default 30 s termination grace period can cut handoff short. — [akka-shard]
- Akka.NET handoff sequence: regions buffer, coordinator withholds location, owner sends `handOffStopMessage` (default `PoisonPill`; custom allows async cleanup), new home assigned, buffers flushed; entity state is not transferred. — [net-shard]

Inspection and repair
- `GetShardRegionState` (shards and live entity ids on a region), `GetClusterShardingStats` (cluster-wide counts, timeout); health check `sharding` readiness check enabled by default with Akka Management. — [akka-shard]
- Akka.NET adds `GetEntityLocation(entityId, timeout)`. — [net-shard]
- `RemoveInternalClusterShardingData` standalone tool for persistence-mode coordinator data (cluster must be fully stopped); Akka.NET equivalent is Petabridge's Akka.Cluster.Sharding.RepairTool. — [akka-shard], [net-shard]
- Petabridge.Cmd: `cluster-sharding regions`, `region-addr`, `region-stats [-v]`, `local-stats`, `locate-entity -r <region> -e <id>`. — [pbm-shard]

Coordinator state
- `state-store-mode = ddata` is the JVM default and persistence mode is deprecated. Akka.NET 1.5 defaults to `persistence` (deprecated, ddata recommended); 1.6.0-beta6 changes the default to `ddata`. Mode change requires a full cluster restart. — [akka-shard], [net-shard], [net-rel]

ShardedDaemonProcess
- Keeps N numbered actors alive and balanced; `init(name, n, id => Behavior)`; keep-alive from a singleton: `keep-alive-interval` 10 s, `keep-alive-from-number-of-nodes` 3, `keep-alive-throttle-interval` 100 ms. Dynamic rescaling: `initWithContext` returns a ref accepting `ChangeNumberOfProcesses`; relatively slow; concurrent requests rejected; static to dynamic is a rolling upgrade, dynamic to static needs full shutdown. Intended for "up to thousands" of processes. Co-locate same-index processes across names with `ConsistentHashingShardAllocationStrategy`. — [akka-sdp]
- Akka.NET: `ShardedDaemonProcess.Get(system).Init(name, n, propsFactory)`, `InitProxy`; marked "may change" and "not recommended for production yet"; no rescaling documented. — [net-sdp]

Leases and split brain
- Sharding lease: `akka.cluster.sharding.use-lease` (default none); one lease per shard named `<system>-shard-<type>-<shardId>`; `lease-retry-interval` 5 s; a shard without its lease stays uninitialised and messages buffer; lost lease terminates the shard. — [akka-shard]
- SBR strategies: `keep-majority` (default), `static-quorum`, `keep-oldest`, `down-all`, `lease-majority` (only supported lease: Kubernetes, via CRD). `stable-after` default 20 s (recommended minimum 7 s at 5 nodes to 30 s at 1000); `down-all-when-unstable` on by default; expected failover with defaults about 45 s (failure detection ~5 s + stable-after 20 s + removal margin 20 s); about 25 s for ~10 nodes with stable-after 10 s. A node paused longer than `stable-after * 2` may briefly run singletons or shards concurrently with the new owner. — [akka-sbr]
- Akka.NET: `keep-majority` is the default downing provider since 1.5.2; `stable-after` 20 s; lease implementations Akka.Coordination.KubernetesApi and Akka.Coordination.Azure (Blob Storage). — [net-sbr]
- Cluster singleton runs on the oldest node; upgrade the oldest node last so it moves once. — [akka-roll]

Multi-DC / replicated
- Replicated Event Sourcing runs one replica of an entity per region/DC; see section 6. Akka Distributed Cluster (1.7.3, BSL) covers stretching over regions, brokerless service-to-service eventing over gRPC, active-active replication over gRPC and projection filters. — [akka-res], [akka-dc]

### Inferences
- Wolverine gap candidates from this section, in rough order of value:
  1. Active-entity limit with LRU eviction per node (memory safety valve). Akka's evidence is that idle timeout alone is not enough for high-cardinality entities; a plain LRU cap would cover most of it without the admission-filter machinery.
  2. Kafka partition alignment (Akka's external allocation use case): make the node consuming partition P also own the slot(s) P maps to, so an actor's messages are consumed and processed on the same node. The checklist already flagged this as inferred; Akka documents it as a first-class strategy.
  3. Version-aware slot assignment during rolling deploys (prefer new-version nodes, suspend rebalancing while versions are mixed), which reduces double moves.
  4. Co-location of related actor types by shared hash (Akka's consistent-hashing allocation): Wolverine gets this for free if two actor types share a slot topology and identity; worth stating and testing.
  5. Operator queries: where is actor X, how many actors per slot/node, list live ids on a node; plus a readiness health check that fails until slot ownership is established.
- Where Wolverine is already stronger: buffering during handoff is a durable queue rather than a 100,000-message in-memory buffer that drops on overflow; no coordinator singleton state to corrupt and repair; no remember-entities write overhead beyond the registry it already keeps.
- Akka's ~45 s default failover is a useful benchmark for Wolverine's slot failover time; a faster, lease/DB-lock based takeover would be a selling point, provided the old owner is fenced (Akka's own caveat about paused nodes applies to any design).
- Fixed shard count applies equally to Wolverine's slot count; Akka's 1000-shard default with 10x-nodes guidance suggests choosing a generous slot count up front.

### Gaps
- Replicated sharding section and `ReplicatedShardingExtension` were not in the fetched text.
- Akka.NET default value of `passivate-idle-entity-after` not stated on its page (unverified; JVM default is 120 s).
- Whether Akka.NET has external shard allocation or lease-guarded shards was not confirmed (unverified).
- Akka Edge details (lightweight footprint, producer push) were only titles on fetched pages.

## 6. Persistence in depth

### Takeaway
Akka's persistence API is a pure "command handler returns an effect" model with at-most-once post-commit side effects,
snapshot retention criteria, event adapters, and a separate whole-state mode (`DurableStateBehavior`) with revision-based
optimistic writes. Akka.NET still exposes the classic imperative API (`Persist`/`PersistAsync`) and has no documented
typed or durable-state equivalent. Projections with offset stores, and replicated event sourcing with CRDT conflict
handling, are the JVM extras.

### Cited Findings
EventSourcedBehavior
- Components: `persistenceId`, `emptyState`, `commandHandler`, `eventHandler`; event handler must only update state (it also runs during recovery). — [akka-pers]
- Effects: `persist` (one or many, atomic), `none`, `unhandled`, `stop`, `stash`, `unstashAll`, `reply`, `async`, `asyncReply`; chained `thenRun`, `thenStop`, `thenUnstashAll`, `thenReply`. One primary effect per command. `thenRun` side effects are at-most-once; `RecoveryCompleted` can be used to redo unacknowledged side effects (duplicates possible). — [akka-pers]
- Recovery: automatic on start/restart, commands stashed meanwhile; `akka.persistence.max-concurrent-recoveries = 50`; `Recovery.disabled`; `Recovery.replayOnlyLast` (R2DBC only); replay filter modes `repair-by-discard-old`/`fail`/`warn`/`off`. — [akka-pers]
- Tagging (`withTagger`), event adapters (`EventAdapter[T, W]` with `toJournal`/`fromJournal`/`manifest`), `PersistenceId.of(entityTypeHint, entityId)` with `|` separator; single-writer principle enforced by pairing with sharding. — [akka-pers]
- Snapshots: `snapshotWhen` predicate; `RetentionCriteria.snapshotEvery(numberOfEvents, keepNSnapshots)`; `withDeleteEventsOnSnapshot` (off by default); snapshot save failure does not stop the actor; snapshot load failure stops it unless `snapshot-is-optional = true`; event deletion must not be combined with Projections and is disallowed with replicated event sourcing; recommended pattern is a final "deleted" event plus background cleanup. — [akka-snap]

DurableStateBehavior
- `(State, Command) => State`; whole state stored per command; next command waits for the write; `Effect.persist(state)` succeeds only if the revision is exactly stored+1; `delete()`, `none()`, `unhandled()`, `stop()`, `stash()`, `reply`, chained `thenRun`/`thenReply`; side effects at-most-once after successful persist; `withTag`; change stream via `DurableStateStoreQuery`; supported since 2.6.0. No history, no behaviour switching. — [akka-ds]

Akka.NET classic API
- `Persist` (stash incoming commands until handler runs), `PersistAsync` (no stashing; handlers may run after later commands; under load events are batched adaptively to journal round-trip time, one batch in flight), `PersistAll`/`PersistAllAsync` (atomic batch; rejected by journals without atomic-write support), `DeferAsync` (run a handler after preceding persists without storing anything; recommended for reads). — [net-pers]
- `Recovery.None`, skip snapshots, replay to an upper sequence bound (experiments only); `SaveSnapshot`, `SnapshotOffer`, `DeleteMessages(toSequenceNr)`. — [net-pers]
- Docs tree has `at-least-once-delivery.md`, `event-adapters.md`, `persistence-query.md`, `persistent-fsm.md`, `snapshots.md`; no durable-state or typed article. — [docs tree](https://github.com/akkadotnet/akka.net/tree/dev/docs/articles/persistence)
- Recent 1.5.74 to 1.6-beta8 releases fixed several persistence ordering/race bugs (async handler races, stash ordering, `PersistAll` completing after a journal rejection); 1.5.66 introduced a breaking plugin-contract change reverted in 1.5.67. — [net-rel], [release summary via search](https://newreleases.io/project/github/akkadotnet/akka.net/release/1.5.67)

Projections
- Akka Projections 1.7.3: process a stream of events/records with a stored offset; sources: event-sourced events, durable-state changes, events over gRPC, Kafka, custom `SourceProvider`; offset stores Cassandra, JDBC, R2DBC, Slick (community). — [akka-proj]
- Running: distribute N instances with ShardedDaemonProcess (tags `carts-0..n` or R2DBC slices; tag count ~10x max nodes; only R2DBC slices allow changing instance count at runtime); or Cluster Singleton; or a local actor. Two instances with the same `ProjectionId` corrupt the offset store. `ProjectionBehavior.Stop` for graceful stop. — [akka-proj-run]

Replicated Event Sourcing
- One replica per region/DC, every event replicated to all replicas; single-writer relaxed, state eventually consistent; version vectors detect concurrency (`ReplicationContext` concurrent flag, origin replica); built-in op-based CRDTs `Counter`, `ORSet`, `LwwTime`; LWW needs full-state events or per-field timestamps; no built-in "fully replicated" signal; transport gRPC via Akka Projection gRPC (recommended since 2.8.0, R2DBC 1.1.0+). — [akka-res]

Proto.Actor
- Simple load-on-start / save-after-change persistence with delegates; `BatchingPersistence(batchSize: 50)` groups writes (.NET only). — [pa-pers]
- Proto.Persistence: `Persistence.WithEventSourcing`, `WithSnapshotting`, `WithEventSourcingAndSnapshotting`, `RecoverStateAsync`, `PersistEventAsync`, `PersistSnapshotAsync`; snapshot strategies `IntervalStrategy`, `TimeStrategy`, `EventTypeStrategy`; stores via `IEventStore`/`ISnapshotStore`/`IProvider`. — [pa-pp]

### Inferences
- Write-behind / batching is the persistence capability most relevant to "state saved on every message". Akka.NET's `PersistAsync` and Proto.Actor's `BatchingPersistence(batchSize)` both trade durability-before-next-message for throughput. A Wolverine option per actor type ("commit every N messages or T ms, with outgoing messages held until the batch commits") would be the analogue, and unlike Akka it could keep the outbox atomic with the batch.
- Effects with at-most-once side effects are weaker than Wolverine's outbox. Akka docs explicitly push users to `RecoveryCompleted` tricks or reliable delivery to close the gap. This is a Wolverine strength to state plainly.
- Snapshot retention criteria (`snapshotEvery(n, keepN)`, optional event deletion) correspond to Marten snapshot/compaction policies for event-sourced actors; a declarative per-actor setting would match what Akka users expect.
- `Recovery.replayOnlyLast` and "load to version" are debugging/time-travel features; Marten can already aggregate to a version.
- DurableState's "revision must be exactly +1" is the same fence as a saga version check.
- Replicated event sourcing (active-active across regions with CRDT merge) is far outside Wolverine's current design; it should be recorded as "not planned" rather than a near-term gap.

### Gaps
- Projection delivery semantics (exactly-once / at-least-once / grouped; `saveOffsetAfterEnvelopes` defaults) are on sub-pages that returned 404 or redirected; not confirmed here (unverified: exactly-once is offered when offset and projection share a transaction in JDBC/R2DBC).
- No journal-plugin-specific batching settings were read for JVM Akka.
- Akka.NET typed/durable-state absence is inferred from the docs tree, not from a statement.
- Proto.Persistence concrete provider list not on the fetched page.

## 7. Reliable delivery

### Takeaway
Akka's built-in answer to at-most-once messaging is a producer/consumer controller pair with consumer-driven demand,
sequence numbers and an optional event-sourced producer queue. On the JVM it is still labelled "may change" and not
recommended for production; Akka.NET ships point-to-point and sharding variants but not work pulling.

### Cited Findings
- JVM status: marked "may change"; page says not recommended for production yet (Akka 2.11.2). — [akka-rd]
- Patterns: point-to-point (`ProducerController`/`ConsumerController`, `RequestNext`, `Delivery`, `Confirmed`; app must connect and reconnect the two), work pulling (`WorkPullingProducerController`, workers found via Receptionist `ServiceKey`, no ordering), sharding (`ShardingProducerController`/`ShardingConsumerController`, `RequestNext.entitiesWithDemand`, sends to entities without demand are buffered). — [akka-rd]
- Semantics: effectively-once with ordering while neither side crashes; producer crash without durable queue loses unconfirmed messages; with `EventSourcedProducerQueue` at-least-once with possible duplicates; sharding redelivers after consumer crash or rebalance. Durable queue has "a substantial performance overhead" and needs a unique `PersistenceId` (singleton or one producer per node). — [akka-rd]
- Flow control: a window limits unconfirmed messages in flight; producer may only send on `RequestNext`; chunking of large messages (`akka.reliable-delivery.producer-controller.chunk-large-messages`, point-to-point only); `only-flow-control` mode drops resend but keeps back pressure. — [akka-rd]
- Akka.NET: `ProducerController`/`ConsumerController`; sending before `RequestNext<T>` crashes the ProducerController; buffering is "10s of messages"; `ResendIntervalMin/Max`; `EventSourcedProducerQueue.Create<T>(persistentId, Sys)` (snapshot every 1000 events); `AskNextTo` completes when stored; pull-based delivery "not yet implemented". — [net-rd]
- Akka.NET sharding delivery: `ShardingProducerController` keeps a larger outbound buffer, exposes `BufferedForEntitiesWithoutDemand` and `EntitiesWithDemand`; one `ConsumerController` per producer id per entity; durable via `EventSourcedProducerQueue`. — [net-shard-rd]
- 1.6.0-beta9 added a Native AOT-compatible MessagePack serializer for Reliable Delivery; 1.5.74 fixed a sharding producer-controller crash. — [net-rel]

### Inferences
- Wolverine's durable inbox/outbox already gives at-least-once with idempotency without application-level controllers; this is a strength, not a gap.
- The part Wolverine lacks is **demand-based flow control per actor**: a producer learns which entities have capacity (`entitiesWithDemand`) and is prevented from flooding one. A Wolverine form would be per-actor mailbox depth exposed to senders or a bounded per-actor inbox with a back-pressure response.
- Chunking large messages solves head-of-line blocking on a shared connection; the Wolverine analogue is claim-check, not an actor feature.

### Gaps
- Window size config key and default were not on the fetched pages.

## 8. Distributed Data, Distributed PubSub, cluster-aware routers

### Takeaway
Distributed Data is an in-memory, gossip-replicated CRDT key-value store used mostly as infrastructure (sharding
coordinator state, remember-entities, external shard allocation) and for small shared state; it is documented as not for
big data. PubSub and group routers are best-effort, at-most-once fan-out.

### Cited Findings
- Replicator API: `Update`, `Get`, `Subscribe` (changes batched every 500 ms), `Delete` (keys can't be reused); consistency levels `WriteLocal`, `WriteTo(n)`, `WriteMajority`, `WriteMajorityPlus`, `WriteAll` and matching reads. — [akka-ddata]
- Types: `GCounter`, `PNCounter`, `PNCounterMap`, `GSet`, `ORSet` (add wins), `ORMap`, `ORMultiMap`, `LWWMap`, `LWWRegister` (clock dependent), `Flag`; delta-CRDTs on by default. — [akka-ddata]
- Limits: eventual consistency; all data in memory; recommended maximum 100,000 top-level entries; large entries can exceed remote message size; tombstones grow with add/delete churn. Gossip interval 2 s. Durable keys via LMDB with optional write-behind. — [akka-ddata]
- Used by sharding for coordinator state (`WriteMajorityPlus`), remember-entities, and the external allocation map (`LWWMap`). — [akka-shard]
- Typed pub/sub: `Topic` actors with `Topic.source` / `Topic.sink` stream integration. — [akka-streams-actor]
- Group routers discover routees through the receptionist, prefer reachable nodes, and drop messages when no routee is registered. — [akka-rout]
- Akka.NET has `distributed-data.md`, `distributed-publish-subscribe.md`, `cluster-routing.md`, `cluster-client.md` articles. — [docs tree](https://github.com/akkadotnet/akka.net/tree/dev/docs/articles/clustering)
- Akka.NET 1.6 beta9 Serialization V2 size reductions: GCounter/PNCounter state 39% smaller at 100 nodes; a 10-add string ORSet delta 984 to 304 bytes. — [net-rel]
- Proto.Actor cluster pub/sub (experimental): topic is a virtual actor; subscribers by PID or cluster identity (a publish reactivates an inactive virtual-actor subscriber); subscriptions not persisted unless an `IKeyValueStore<Subscribers>` is supplied; `BatchingProducer` with error handlers `FailBatchAndStop` (default), `FailBatchAndContinue`, `RetryBatchAfter`, `RetryBatchImmediately`; retried batches reach all subscribers again. — [pa-ps]

### Inferences
- No direct Wolverine gap: durable pub/sub via brokers is stronger than best-effort cluster pub/sub. The one pattern worth noting is Proto.Actor's "actor subscribes to a topic by identity and is woken by a publish", which in Wolverine is a routing rule from a published event to actor identities (dynamic subscription lists stored durably would be the new part).
- CRDT replicated state is not something a database-backed framework needs; skip.

### Gaps
- Akka.NET DistributedData and PubSub page contents were not fetched; behaviour is assumed to mirror the JVM (unverified).

## 9. Akka Streams and actor integration

### Takeaway
Streams are how Akka users get back pressure into and out of actors: bounded ask-in-flow against an entity, acked sinks,
and bounded sources with explicit overflow strategies. The documented use cases are integration with stream/actor APIs
and letting outside state influence a running stream.

### Cited Findings
- `ask` / `ActorFlow.ask(parallelism, timeout)`: at most `parallelism` messages in the target's mailbox, order preserved, stream fails with `TimeoutException` on timeout or when the target terminates. — [akka-streams-actor]
- `Sink.actorRefWithBackpressure` / `ActorSink.actorRefWithBackpressure`: init message then one ack per element. `Sink.actorRef` has no back pressure and is discouraged. — [akka-streams-actor]
- `Source.actorRef`: buffer with drop on overflow (back-pressure strategy unsupported); `Source.queue`: `offer` returns `Enqueued`/`Dropped`/`Failure`/`QueueClosed` and supports `OverflowStrategy.backpressure`; `ActorSource.actorRefWithBackpressure` acks each message. — [akka-streams-actor]
- Akka Streams is the one part of BSL Akka with an Additional Use Grant (Play Framework websocket and request/response bodies). — [akka-lic]
- Akka.NET: 1.5.66 added OpenTelemetry trace propagation in Akka.Streams; later releases fixed many stage bugs and added TLS for stream TCP. — [release summary via search](https://newreleases.io/project/github/akkadotnet/akka.net/release/1.5.66), [net-rel]
- Projections can be processed "with Actors or with Akka Streams". — [akka-proj]

### Inferences
- What actor users do with streams, per these docs: (1) feed an entity from a broker with bounded concurrency; (2) push actor output to a client connection; (3) throttle/batch. Wolverine covers (1) with listeners plus partitioned routing, (2) with SignalR/HTTP, (3) with batching handlers. The uncovered piece is an **actor-to-client live feed with back pressure** (an `IAsyncEnumerable` from an actor), which the checklist also lists under Orleans.Durable.
- Bounded ask (`parallelism`) is the same idea as a per-actor in-flight limit for request/reply callers.

### Gaps
- Alpakka connector catalogue and Akka.NET Streams articles were not fetched; no evidence gathered on actual usage frequency.

## 10. Reminders and schedulers in .NET

### Takeaway
Akka.Reminders is now an official Akka.NET module (ported into the main repo in November 2026): a cluster-singleton
scheduler over SQL storage delivering to sharded entities with an ack/nack protocol, delivery windows, latest-only
recurring reminders and an opt-in retry-until-acknowledged policy. It has intervals only, no cron.

### Cited Findings
- Akka.Reminders was brought into the akka.net repository in 1.6.0-beta8 (18 Nov 2026) and ported to the 1.5 line in 1.5.75; 1.5.76 added opt-in retry-until-acknowledged. — [net-rel]
- Design: `ReminderScheduler` cluster singleton; storage SQL Server, PostgreSQL, SQLite (in-memory for dev); the scheduler's nodes must host or proxy every target shard region; Apache 2.0. — [net-rem]
- API (`IReminderClient` from `Context.System.ReminderClient().CreateClient(region, entityId)`): `ScheduleSingleReminderAsync(key, when, message, maxDeliveryWindow)`, `ScheduleRecurringReminderAsync(key, firstOccurrence, interval, message, maxDeliveryWindow)`, `CancelReminderAsync`, `CancelAllRemindersAsync`, `ListRemindersAsync`, `AckAsync(envelope)`, `NackAsync(envelope, reason)`, `GetOccurrenceStatusAsync(key, dueTimeUtc)`. — [net-rem]
- Delivery: wrapped in `ReminderEnvelope<T>` carrying entity, key, `DueTimeUtc` and a `Deadline`; at-least-once, consumers must be idempotent (dedupe by entity + key + DueTimeUtc); states Pending, AwaitingAck, Delivered, Failed, Expired, Cancelled. — [net-rem]
- Settings shown: `MaxSlippage` 5 s, `MaxDeliveryAttempts` 10, `AckTimeout` 10 s, `AckTimeoutRedeliveryDelay` 2 s, `RetryBackoffBase` 60 s, `MaxRetryBackoff` 10 min, `MaxBatchSize` 1000, `DeliveryCommitChunkSize` 100, `PruneInterval` 12 h, `PruneOlderThan` 30 days (the README also says default completed-row retention is 12 days; the two statements conflict), `DefaultMaxDeliveryWindow` null by default. — [net-rem]
- Caveat in the README: with no delivery window, a backlog of stale reminders can fire at once after an outage; setting `DefaultMaxDeliveryWindow` (e.g. 24 h) is strongly recommended. — [net-rem]
- Recurring reminders are latest-only: an occurrence expires when a later one is delivered or the next becomes due; each occurrence has its own retry budget; a failed occurrence doesn't disable the reminder. — [net-rem]
- `ReminderRetryPolicy.UntilAcknowledged` (one-off only): survives scheduler restarts; permanently broken work stays active until cancelled; needs every scheduler node upgraded first. — [net-rem]
- Safety features: write circuit breaker (pauses batch delivery when DB writes fail, probes with one reminder), deliver/persist chunking to bound duplicates on first failure. — [net-rem]
- Testing: `WithLocalReminders()` (no cluster, instant start vs 30+ s singleton bootstrap), `TestShardRegionResolver`, `ITimeProvider` + `TestScheduler.Advance`. Clustered mode is not Native AOT compatible; local mode is. — [net-rem]
- Key limits: SQL Server 255 UTF-16 units per column and 446 combined for region + entity id + key. — [net-rem]
- Benchmark harness exists (PostgreSQL, 1,000/5,000/25,000 reminders, four scenarios) but the README publishes no numbers. — [net-rem-bench]
- In-memory scheduling: `IWithTimers` (`StartSingleTimer`, `StartPeriodicTimer`) recommended over raw `IScheduler`. — [net-sched]
- Older third-party Akka.Persistence.Reminders supports cron expressions, tick interval default 10 s, last updated about two years ago. — [NuGet](https://www.nuget.org/packages/Akka.Persistence.Reminders)

### Inferences
- Wolverine reminders already have cron and are stored with the message store, so the gaps are in delivery policy, not scheduling: (1) a per-reminder **delivery window** after which a late occurrence expires instead of firing; (2) **latest-only coalescing** for recurring reminders after an outage; (3) a per-occurrence status query and list/cancel-all by actor; (4) a circuit breaker that stops firing when the store is failing. The checklist's "missed-tick policy" row can now cite concrete Akka.Reminders semantics.
- Akka.Reminders' explicit ack/nack exists because Akka delivery is at-most-once; Wolverine's handler success/failure already plays that role.
- Single cluster-singleton scheduler is a scale and failover bottleneck that a per-node/per-slot durable scheduler avoids.

### Gaps
- Quartz integration (Akka.Quartz.Actor) was not fetched (unverified that it is still maintained).
- No published throughput numbers for Akka.Reminders.

## 11. Testing

### Takeaway
Akka has two test styles that Wolverine lacks in actor form: a synchronous, effect-asserting kit for a single behaviour
and a persistence kit that returns (events, state, reply) per command with storage failure injection. Virtual time is
available in both ecosystems.

### Cited Findings
- `BehaviorTestKit` (synchronous): `run(message)`, effect assertions (`Spawned`, `SpawnedAnonymous`, `AskInitiated` with `respondWith`/`timeout`, `Stopped`, `Watched`, `Scheduled`, `TimerScheduled`, `TimerCancelled`), `TestInbox`, `childInbox`, log capture. Limits: no Futures/async callbacks, no scheduler, no supervision, `EventSourcedBehavior` only partially. — [akka-synctest]
- `EventSourcedBehaviorTestKit`: `runCommand` returns reply, events and resulting state; automatic serialization round-trip checks for commands, events, state; `restart()` to test recovery; `clear()`. — [akka-ptest]
- `PersistenceTestKit` / `SnapshotTestKit`: in-memory journal, `expectNextPersisted`, `expectNothingPersisted`, fail or reject next write, custom `ProcessingPolicy` returning `ProcessingSuccess`/`StorageFailure`/`Reject` per operation (`WriteEvents`, `ReadEvents`, `DeleteEvents`, `ReadSeqNum`, snapshot ops). `UnpersistentBehavior` exposes `PersistenceProbe`s for use with `BehaviorTestKit`. Module readiness "Incubating"; multi-node tests need a real database. — [akka-ptest]
- Timer effects are observable (`TimerScheduled`), and the async testkit page lists "controlling the scheduler" (ManualTime) as a topic. — [akka-synctest], [testing overview](https://doc.akka.io/libraries/akka-core/current/typed/testing.html)
- Akka.NET TestKit: `ExpectMsg`, `ExpectNoMsg`, `FishForMessage`, `AwaitAssert` (100 ms default interval), `Within`, `TestProbe`, `TestActorRef` (synchronous via `CallingThreadDispatcher`; docs recommend behavioural testing instead), `TestFSMRef`, `EventFilter` for log assertions, `TestScheduler` config. — [net-test]
- Akka.NET Persistence TestKit: `TestJournal`/`TestSnapshotStore` with interceptors; `WithJournalWrite(write => write.Fail(), ...)`, `FailOnType`, `FailIf`, `FailUnless`, `Reject*`, `*WithDelay`; `WithJournalRecovery`, `WithSnapshotSave/Load/Delete`. — [net-ptest]
- Akka.NET multi-node testing article exists; 1.5.68 fixed xUnit 3 parallel context handling in Akka.TestKit. — [docs tree](https://github.com/akkadotnet/akka.net/tree/dev/docs/articles/testing), [release summary via search](https://newreleases.io/project/github/akkadotnet/akka.net/release/1.5.68)

### Inferences
- Gap candidates for Wolverine actors: (1) an actor test harness: "given state, send command, assert new state + outgoing messages + scheduled reminders + reply", in memory, with a `restart()` that evicts and reloads to prove state round-trips; (2) storage fault injection (fail/reject/delay the next save) to test eviction-on-failed-commit and retry behaviour; (3) virtual time for reminders, idle passivation and in-memory timers; (4) automatic serialization round-trip verification of actor state and messages.
- Wolverine's tracked sessions already cover the multi-actor integration style that Akka does with TestProbes.

### Gaps
- `ManualTime` API details and multi-node TestKit content were not fetched. `Akka.Hosting.TestKit` is referenced by the Reminders README but its docs were not read.

## 12. Operations

### Takeaway
The Akka operational story is cluster bootstrap/discovery, HTTP cluster management, health checks tied to sharding
readiness, rolling-update rules with a list of changes that force full shutdown, and (in .NET) commercial Petabridge
tooling for CLI inspection and OpenTelemetry.

### Cited Findings
- Akka Management 1.7.0 (BSL, requires Akka 2.11): management HTTP endpoint with pluggable health checks, Cluster Bootstrap over Akka Discovery (Kubernetes API, AWS, Azure), Cluster HTTP Management, Kubernetes lease, rolling-update extensions, dynamic log levels, JMX, native-image guidance. — [akka-mgmt]
- Sharding readiness check enabled by default; per-type via `akka.cluster.sharding.healthcheck.names`; timeout 5 s. — [akka-shard]
- Rolling updates: bump `akka.cluster.app-version`; serialization must be compatible both ways for messages and persisted data; upgrade the oldest node last; changes needing a full cluster restart include `number-of-shards`, shard-id extraction, sharding role, state-store mode, SBR strategy, remoting transport; `configuration-compatibility-check.enforce-on-join`. — [akka-roll]
- Graceful shutdown via Coordinated Shutdown on SIGTERM; set `akka.coordinated-shutdown.exit-jvm = on` with SBR. — [akka-roll], [akka-sbr]
- Projection management page (pause/resume, offsets) exists but was not read. — [akka-proj]
- Akka.Hosting: HOCON-less configuration (`AddAkka`, `WithActors`, `ActorRegistry`, `IRequiredActor<T>`, `WithClustering`, `WithShardRegion<T>`, `WithRemoting`, `AddHocon`, `ConfigureLoggers`), health checks (`WithActorSystemLivenessCheck`, `WithAkkaClusterReadinessCheck`, persistence journal/snapshot checks, DI health checks since 1.5.51), `AddAkkaTraceCorrelation`. The standalone repo was archived on 13 Nov 2026. — [net-host]
- Petabridge.Cmd sharding palette: see section 5. — [pbm-shard]
- Phobos 2.x (commercial): injects OpenTelemetry traces and metrics into actors; dashboards for throughput by message type, shard distribution, entity distribution; installed via Phobos.Hosting; release notes show 2.12.x in 2026. — [phobos], [Phobos release notes](https://phobos.petabridge.com/articles/releases/RELEASE_NOTES.html)
- Akka.NET 1.5.75/1.6 betas added restart-free TLS certificate rotation; 1.6 adds Artery remoting (experimental) and Serialization V2 (source-generated, MessagePack). 1.6.0-beta1 targets .NET 10 only. — [net-rel], [release summary via search](https://newreleases.io/project/github/akkadotnet/akka.net/release/1.6.0-beta1)

### Inferences
- Wolverine checks worth adding from this list: a readiness health check that is unhealthy until the node has settled slot ownership; a published list of "changes that need a full stop" for actors (slot count, identity hashing, actor type alias); a config-compatibility check at node join for those values (Akka refuses joins on mismatch).
- CLI parity target: locate actor, per-node and per-slot counts, list live ids, evict/passivate an actor, pause an actor's mailbox. CritterWatch is the natural home.
- Akka.Hosting archived suggests it moved into the main repo (the akka.net docs tree has a `hosting` folder); not confirmed.

### Gaps
- Cluster HTTP Management route list and Kubernetes pod-deletion-cost feature were not on the fetched index page.
- Phobos pricing and current Petabridge.Cmd version not gathered.

## 13. Proto.Actor specifics

### Takeaway
Proto.Actor layers Orleans-style virtual actors ("grains", generated from protobuf services) on classic actors, with a
choice of identity lookups that trade external dependencies against duplicate-activation risk. Documentation is thin on
defaults, and several cluster features are labelled experimental.

### Cited Findings
- Model: virtual actors addressed by kind + identity (`user/123`), spawned on first request, respawned elsewhere on member failure; a grain can front a graph of local child actors; communication expected to be request/response. — [pa-cluster]
- No built-in passivation: stop on a domain event or set `ReceiveTimeout` and poison the grain. Activation start counts are recorded to detect thrashing. — [pa-cluster]
- Code generation: `Proto.Cluster.CodeGen`; `.proto` `service` + `<ProtoGrain Include=...>`; generates `<Grain>Base` (override RPC methods, `OnStarted`/`OnStopping`/`OnStopped`/`OnReceive`), `<Grain>Actor` (with `Kind` constant) and `<Grain>Client`, plus `cluster.Get<Grain>(identity)`; registered with `WithClusterKind`. — [pa-codegen]
- Timeouts: client methods take a `CancellationToken`; **null is returned on timeout**. — [pa-codegen]
- Identity lookups: `PartitionIdentityLookup` (recommended default; identity ownership by consistent hash, placement by member strategy; up to 2 hops on cache miss; no external dependency; "rare cases" of multiple activations during topology change or split brain; rebalance modes Pull/Push x Full/Delta with all but Pull+Full experimental; `HandoverChunkSize` example 1000), DB identity lookup (`IdentityStorageLookup` over `RedisIdentityStorage` or `MongoIdentityStorage`, custom `IIdentityStorage`; activation may need 2 DB calls + 1 hop; per-node `maxConcurrency` e.g. 50), `PartitionActivatorLookup` (experimental, consistent hash, ignores member strategy). — [pa-il], [pa-pil], [pa-db]
- Cluster providers named in the overview: Consul, etcd, Kubernetes; membership state shared by gossip. — [pa-cluster]
- Pub/sub: experimental; see section 8. — [pa-ps]
- Persistence: see section 6. — [pa-pers], [pa-pp]
- Design principles: minimal API, reuse existing tech (gRPC streams, Protobuf, Consul), "be fast"; Apache-2.0; about 1.9k stars, 2,681 commits on `dev`, 20 open issues, copyright line 2026; Releases section empty. — [pa-repo]
- Performance claims: a benchmarks page (found only on a deploy-preview host) lists C# ~125,000,000 msg/s in-process ping-pong and ~8,500,000 msg/s remote; Go ~70,000,000 in-process and ~5,400,000 remote; hardware not stated. The Go package page states "over two million messages per second between nodes using only two actors". — [benchmarks preview page](https://deploy-preview-37--protoactor.netlify.app/docs/ProtoActor/performance/benchmarks), [pkg.go.dev](https://pkg.go.dev/github.com/asynkron/protoactor-go)

### Inferences
- Generated typed clients (`cluster.GetCounterGrain("id").Increment(...)`) are the ergonomic feature Akka lacks and Orleans has. A Wolverine source generator emitting a typed actor proxy over `InvokeAsync`/`SendAsync` would close an ergonomics gap without changing the runtime.
- "Null on timeout" is a documented footgun; throwing a typed timeout is the better contract.
- "Grain as entry point to local child actors" is the one hierarchy use case with business value: an aggregate actor owning short-lived in-memory workers. Wolverine's long-running steps partly cover this.
- Proto.Actor's partition lookup accepting rare duplicate activations confirms that every hash-placement design needs a storage-level fence (saga version), which Wolverine has.

### Gaps
- Proto.Actor version numbers, release cadence and last commit date could not be read (unverified activity level).
- The benchmark figures come from a preview deployment and search snippets, not a fetched official page; treat as vendor claims with unknown hardware.
- Go-specific cluster/persistence differences beyond "batched persistence is .NET only" were not researched.
- Deadline/timeout patterns beyond `CancellationTokens` not found.

## 14. Known weaknesses and complaints

### Takeaway
Akka JVM's biggest issue for adopters is licensing (BSL 1.1, commercial licence for production); technically all three
families share at-most-once default delivery, fixed shard counts and operationally heavy clustering. Akka.NET is
mid-transition (1.6 betas with breaking changes), and Proto.Actor's weaknesses are documentation depth and experimental
labels.

### Cited Findings
- Akka core 2.11.2 is BSL 1.1 (Licensor Lightbend, Inc.); Change Date 2029-12-16 to Apache 2.0, or the fourth anniversary of a version's first public release if earlier; the only Additional Use Grant is akka-streams as embedded in Play Framework. — [akka-lic]
- Production use requires a commercial licence; development/test/staging do not; hosted services and ISVs need one; each version reverts to Apache 2.0 three years after release; non-profits and governments with annual budgets above $25M must subscribe; "all other subscriptions start at $0.25 per core hour". — [akka-bsl-faq]
- Licence change announced September 2022 (Apache 2.0 to BSL 1.1). — [InfoQ](https://www.infoq.com/news/2022/09/akka-no-longer-open-source/), [Akka blog](https://akka.io/blog/why-we-are-changing-the-license-for-akka)
- Apache Pekko (the Apache-licensed fork) is at 2.0.0 in its "current" docs with the same sharding passivation/allocation features; a search result shows Pekko HTTP 2.0.0-M1 on 29 Jun 2026 and 1.4.x as a small maintenance release. — [pekko-shard], [Pekko 1.4 release notes](https://pekko.apache.org/docs/pekko/1.5/release-notes/releases-1.4.html)
- At-most-once by default: stated in both the JVM and .NET reliable delivery docs. — [akka-rd], [net-rd]
- JVM reliable delivery still "may change", not recommended for production. — [akka-rd]
- Fixed `number-of-shards`; several config changes need full cluster shutdown. — [akka-shard], [akka-roll]
- Remember-entities: write overhead on entity start/stop, disables automatic passivation, LMDB/disk requirements, one-way migration from the old persistence mode. — [akka-shard]
- Persistence-mode coordinator data can block startup after a hard crash and needs a repair tool. — [akka-shard], [net-shard]
- Failover is slow by design (~45 s with default SBR settings); when uncertain SBR downs more nodes than necessary or the whole cluster. — [akka-sbr]
- Side effects after persist are at-most-once. — [akka-pers], [akka-ds]
- In-memory stash and region buffers lose or drop messages on passivation, rebalance, or overflow. — [akka-pers], [akka-shard]
- Community report (JVM): asking a local actor ~127k req/s vs a remote sharded actor under 15k req/s. — [discuss.akka.io thread](https://discuss.akka.io/t/perf-cluster-sharding-perf-issue/8655)
- Akka.NET: 1.5 default `state-store-mode` is the deprecated persistence mode; 1.6 is a beta series with breaking changes (Serialization V2 wire changes, default Ask timeout, .NET 10 only); ShardedDaemonProcess "may change"; work-pulling delivery missing; a string of persistence ordering/race fixes in late 2026. — [net-shard], [net-rel], [net-sdp], [net-rd]
- Akka.NET persistence throughput: a benchmark on the Akka.Persistence.Sql NuGet page (beta era, single desktop, Docker databases) reported about 300 msg/s single `Persist` for the legacy SQL Server plugin vs ~496 with the Linq2Db-based plugin, and ~1,139 / 1,275 / 7,893 msg/s for `PersistAll`. — [NuGet page via search](https://packages.nuget.org/packages/Akka.Persistence.Sql/1.5.2-beta2)
- HOCON complexity is implicitly acknowledged by Akka.Hosting's stated purpose: "standardized Akka.NET hosting without any HOCON configuration". — [net-host]
- Proto.Actor: no built-in passivation; possible duplicate activations; pub/sub, partition activator and three of four rebalance modes experimental; null on timeout. — [pa-cluster], [pa-pil], [pa-ps], [pa-codegen]

### Inferences
- For a .NET shop the fair statement is: Akka.NET and Proto.Actor are Apache 2.0; the licence issue applies only to JVM Akka, and Pekko is the Apache alternative tracking most sharding features.
- Wolverine's durable-by-default messaging, outbox-atomic side effects and database-backed placement directly address the three most cited technical weaknesses (at-most-once, at-most-once side effects, coordinator-state repair).

### Gaps
- No runtime licence-key requirement was confirmed for Akka 2.11 (unverified; not on the licence page).
- Last Apache-licensed Akka version (commonly cited as 2.6.x) was not on fetched pages (unverified).
- No systematic survey of community complaints; items above are from vendor docs plus one forum thread.

## 15. Published performance numbers for sharded/persistent entities

### Takeaway
Reputable, reproducible numbers are scarce. Akka's vendor benchmark pages (surfaced by search, not fetchable) claim
100K to 500K operations per second for event-sourced entities on Postgres; Akka.NET and Proto.Actor publish raw
messaging numbers rather than sharded-persistent-entity numbers.

### Cited Findings
- Akka vendor benchmark (search-result summaries; pages returned 404 to the fetcher): about 100K-110K write-only operations/s with 60K entities and events sharded across four RDS instances; 252K ops/s at 75% read / 25% write with 40K entities on one event-log RDS instance; a separate page claims 500K mixed ops/s with 120K entities; storage IOPS named as the main cost driver. — [akka.io/performance-benchmark](https://akka.io/performance-benchmark), [demo post](https://akka.io/akka-performance-benchmark/demo-benchmark-post-1-0)
- SoftwareMill published independent "Reactive Event Sourcing benchmarks" on PostgreSQL (not fetched). — [SoftwareMill](https://softwaremill.com/reactive-event-sourcing-benchmarks-part-1-postgresql/)
- Akka.NET project-level claims: tens of millions of messages/s in memory and hundreds of thousands/s over remoting; a v1.4.27 release-note benchmark plateaued around 280k-290k msg/s over Akka.Remote. — [NuGet Akka.Cluster.Sharding 1.4.27 page via search](https://packages.nuget.org/packages/Akka.Cluster.Sharding/1.4.27)
- Akka.NET persistence: ~300-500 msg/s single persist, up to ~7.9k msg/s `PersistAll` (see section 14). — [NuGet page via search](https://packages.nuget.org/packages/Akka.Persistence.Sql/1.5.2-beta2)
- Proto.Actor ping-pong claims: see section 13. — [benchmarks preview page](https://deploy-preview-37--protoactor.netlify.app/docs/ProtoActor/performance/benchmarks)
- JVM forum data point: under 15k req/s for ask to a remote sharded actor vs ~127k local. — [discuss.akka.io thread](https://discuss.akka.io/t/perf-cluster-sharding-perf-issue/8655)
- Failover latency (a performance number of a different kind): ~45 s default, ~25 s tuned for 10 nodes. — [akka-sbr]

### Inferences
- Any Wolverine benchmark for persistent actors would be comparing against thin public evidence. The shape Akka uses (N entities, fixed read/write mix, ops/s, DB IOPS as limiting factor) is a sensible template; per-entity write latency percentiles are missing from everything found.
- In-memory ping-pong numbers (tens of millions/s) are not comparable to a save-on-every-message design; the comparable figures are the persistence ones (hundreds to low thousands of persists/s per journal connection in Akka.NET; 100K+ cluster-wide for JVM Akka on sharded Postgres).

### Gaps
- No latency percentiles found for any framework.
- No Akka.NET sharding + persistence end-to-end benchmark found; none from Petabridge.
- Akka benchmark figures could not be verified against the pages themselves (404); hardware, node counts and Akka version come only from search summaries.

## Cross-cutting summary of candidate additions for Wolverine (all inferences)

### Takeaway
Ranked by how directly the Akka-family evidence supports them and how well they fit a durable, slot-placed design.

### Cited Findings
- None new; each item below traces to the cited findings in the section named in brackets.

### Inferences
1. Non-blocking request/continue between actors (reply arrives as a new message with timeout message) to remove the `InvokeAsync` deadlock [4].
2. Control/priority messages that jump an actor's mailbox (cancel, pause, status) [3].
3. Durable stash/defer with capacity and overflow policy [2].
4. Active-actor limit with LRU eviction per node, in addition to idle timeout [5].
5. Actor-level failure policy: pause-with-backoff on storage/dependency failure, resume vs reload vs passivate per exception, park an actor after N failures in a window [1].
6. Write-behind / batched state commits per actor type, outbox held until commit [6].
7. Reminder delivery windows, latest-only recurring coalescing, per-occurrence status, cancel-all, storage circuit breaker [10].
8. Actor test harness: command in, (state, messages, reminders, reply) out; restart; storage fault injection; virtual time; serialization round-trip checks [11].
9. Placement: Kafka partition to slot alignment, version-aware assignment during rolling deploys, documented co-location of related actor types [5].
10. Operations: locate-actor and per-slot stats API/CLI, sharding readiness health check, join-time config compatibility check for slot count and hashing [5, 12].
11. Per-actor bounded mailbox with back pressure or demand signal to senders [3, 7].
12. Typed, generated actor proxies; typed timeout rather than null [13].
13. Completion/termination notification ("watch") for parent/child actors [1].
14. In-memory keyed timers with replace-by-key and fixed-delay vs fixed-rate semantics [2].
15. Actor output as a back-pressured stream to clients [9].
- Recorded as not worth pursuing now: supervision trees as such, Become/FSM behaviour swapping, routers/resizers, CRDT distributed data, replicated event sourcing, reliable-delivery controllers.

### Gaps
- Priorities are judgement calls from documentation, not from user demand data; no usage statistics for any feature were found.
