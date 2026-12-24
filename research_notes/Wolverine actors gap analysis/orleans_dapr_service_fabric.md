# Virtual-actor frameworks: Orleans (10.4.2 + Orleans.Durable), Service Fabric Reliable Actors, Dapr Actors

Researched 2026-12-23. Versions seen in fetched sources: Orleans **v10.4.2** (30 Oct 2026, marked Latest), Orleans.Durable **prerelease** on `net11.0`, Dapr docs **v1.19** (latest; v1.20 labelled preview), Service Fabric runtime **11.8** (Sept 2026). "(unverified)" = not confirmed in a page fetched on this pass. Baseline already known: `/Users/jeremymiller/code/wolverine/ACTOR-FEATURE-CHECKLIST-2026-12-07.md`; Wolverine's stated gaps (actors.md "What Actors Don't Do (Yet)"): `InvokeAsync` between actors can deadlock on a shared slot or a cycle; no read-only handlers beside the mailbox; a message type handled by an actor can't be handled by anything else; no streams, no supervision trees.

Source keys used below:
[o-sched]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/request-scheduling
[o-life]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-lifecycle
[o-place]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-placement
[o-filter]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-placement-filtering
[o-pers]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-persistence/
[o-tr]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/timers-and-reminders
[o-dir]: https://learn.microsoft.com/en-us/dotnet/orleans/implementation/grain-directory
[o-tx]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/transactions
[o-str]: https://learn.microsoft.com/en-us/dotnet/orleans/streaming/
[o-bc]: https://learn.microsoft.com/en-us/dotnet/orleans/streaming/broadcast-channel
[o-obs]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/observers
[o-ver]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-versioning/grain-versioning
[o-filt]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/interceptors
[o-sw]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/stateless-worker-grains
[o-ct]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/cancellation-tokens
[o-dash]: https://learn.microsoft.com/en-us/dotnet/orleans/dashboard/
[o-test]: https://learn.microsoft.com/en-us/dotnet/orleans/implementation/testing
[o-gs]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grainservices
[o-ext]: https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-extensions
[o-het]: https://learn.microsoft.com/en-us/dotnet/orleans/host/heterogeneous-silos
[o-bp]: https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices
[o-rel]: https://github.com/dotnet/orleans/releases
[o-2428]: https://github.com/dotnet/orleans/issues/2428
[o-rt]: https://learn.microsoft.com/en-us/dotnet/api/orleans.configuration.messagingoptions.responsetimeout
[o-rta]: https://learn.microsoft.com/en-us/dotnet/api/orleans.responsetimeoutattribute
[o-mg]: https://learn.microsoft.com/en-us/dotnet/api/orleans.runtime.imanagementgrain.forceactivationcollection?view=orleans-8.0
[od]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/README.md
[od-jrn]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/Journaling/README.md
[od-jobs]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/DurableJobs/README.md
[od-msg]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/Messaging/README.md
[od-tasks]: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/DurableTasks/README.md
[d-ov]: https://docs.dapr.io/developing-applications/building-blocks/actors/actors-overview/
[d-feat]: https://docs.dapr.io/developing-applications/building-blocks/actors/actors-features-concepts/
[d-tr]: https://docs.dapr.io/developing-applications/building-blocks/actors/actors-timers-reminders/
[d-cfg]: https://docs.dapr.io/developing-applications/building-blocks/actors/actors-runtime-config/
[d-api]: https://docs.dapr.io/reference/api/actors_api/
[d-re]: https://docs.dapr.io/developing-applications/building-blocks/actors/actor-reentrancy/
[d-wf]: https://docs.dapr.io/developing-applications/building-blocks/workflow/workflow-architecture/
[d-sch]: https://docs.dapr.io/concepts/dapr-services/scheduler/
[d-streams]: https://docs.dapr.io/developing-applications/sdks/dotnet/dotnet-actors-next/dotnet-actorsnext-streams/
[d-perf]: https://docs.dapr.io/operations/performance-and-scalability/perf-service-invocation
[d-perf-a]: https://docs.dapr.io/operations/performance-and-scalability/perf-actors-activation
[sf-state]: https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-reliable-actors-state-management
[sf-tr]: https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-reliable-actors-timers-reminders
[sf-life]: https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-reliable-actors-lifecycle
[sf-plat]: https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-reliable-actors-platform
[sf-enum]: https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-reliable-actors-enumerate
[sf-re]: https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-reliable-actors-reentrancy
[sf-new]: https://learn.microsoft.com/en-us/azure/service-fabric/whats-new

## 1. Request/reply to an in-memory grain (latency, interleaving, reentrancy, stateless workers)

### Takeaway
Orleans answers a question from memory because state is loaded once at activation and a typed call is routed straight to the owning silo; what makes it usable is the set of interleaving controls (`[ReadOnly]`, `[AlwaysInterleave]`, `[MayInterleave]`, `[Reentrant]`, call-chain reentrancy) plus a timeout that breaks deadlocks. Service Fabric allows call-chain reentrancy by default; Dapr and Orleans make it opt-in. All three are at-most-once for the call itself.

### Cited Findings
**Orleans default scheduling**
- An activation is single-threaded and by default runs each request to completion before the next begins; while A awaits B, A can't process incoming requests, so A->B and B->A at the same time "might deadlock, depending on the non-deterministic timing of events" — [o-sched]
- The deadlock is broken only by timeout: "Orleans determines that the call has timed out, and each `Ping()` call results in an exception" which bubbles to the caller — [o-sched]. Best practices lists the cycle cases (grain calls itself; A->B->C->A; A->B->A) and says "Timeouts are used to automatically break deadlocks" — [o-bp]
- Default response timeout is 30 seconds (`MessagingOptions.ResponseTimeout`); `ResponseTimeoutWithDebugger` applies when a debugger is attached; `SiloMessagingOptions.SystemResponseTimeout` covers internal system requests — [o-rt]
- Per-method timeout: `[ResponseTimeout("...")]` on a grain interface method, constructor takes a string — [o-rta]
- Message delivery guarantee is at-most-once; "It is the responsibility of the caller to retry any failed calls"; common practice is end-to-end retry from the client (Polly suggested) — [o-bp]

**Interleaving controls (exact scopes)**
- `[Reentrant]` (grain class): all methods may interleave at `await` points; still one thread, one turn at a time — [o-sched]
- `[AlwaysInterleave]` (interface method): the method "always interleaves with any other request, and any other request can interleave with it"; the doc's example runs three 10 s `GoFast()` calls in ~10 s total — [o-sched]
- `[ReadOnly]` (interface method): declares the method doesn't modify state so it "can run concurrently with other `[ReadOnly]` methods"; "Callers awaiting this method invocation aren't blocked by other `[ReadOnly]` requests" — [o-sched]. Note: concurrent only with other read-only requests, not with a running writer.
- `[MayInterleave(nameof(Predicate))]` (grain class): static predicate over `IInvokable` decides per call (the doc example interleaves when the argument type carries a marker attribute) — [o-sched]
- `RequestContext.AllowCallChainReentrancy()` (call site): returns a disposable scope; reentrance is allowed "from any caller further down the call chain until the value is disposed", including the callee calling back. The doc contrasts it with `[AlwaysInterleave]`, which would let *any* grain interleave that method — [o-sched]
- `RequestContext.SuppressCallChainReentrancy()` exists for libraries (streams, broadcast channels) so the developer keeps control — [o-sched]
- Warning in the docs: reentrancy "can lead to race conditions, state corruption, or subtle bugs" — [o-sched]
- Release v10.4.1 (28 Oct 2026) lists "Read-only scheduling isolation" and "timer coalescing" among changes — [o-rel]

**Stateless workers (`[StatelessWorker]`)**
- Multiple activations per silo; requests execute locally when the silo is compatible "incurring no networking or serialization costs"; pool grows when existing activations are busy, capped by default at the number of CPU cores, or `[StatelessWorker(n)]` (`maxLocalWorkers`); idle tail activations are collected so the pool shrinks; activations are not individually addressable; not registered in the directory — [o-sw], [o-place]
- Non-reentrant by default like any grain; may hold state but nothing coordinates it across activations. Documented patterns: scaled-out hot cache item; reduce-style pre-aggregation on each silo before a global aggregator — [o-sw]
- Not supported: grain interface versioning on stateless workers [o-ver]; heterogeneous deployment (all silos must host the same stateless grains) [o-het]; migration [o-life]; Durable Messaging rejects them [od-msg]

**Service Fabric**
- `ActorReentrancyMode.LogicalCallContext` is the **default**: A->B->C->A in one call context is allowed; messages from another context wait. `Disallowed` makes a reentrant message throw `FabricException`. Set once per `ActorService` via `ActorServiceSettings.ActorConcurrencySettings.ReentrancyMode` — [sf-re]

**Dapr**
- Per-actor lock taken at turn start, released at turn end; circular calls can deadlock and "The Dapr actor runtime automatically times out on actor calls and throw an exception to the caller" — [d-feat]
- Reentrancy opt-in through `reentrancy.enabled` in `GET /dapr/config`; `maxStackDepth` default 32; the `Dapr-Reentrancy-Id` header identifies the chain and must be forwarded; only same-chain requests re-enter; reminder/timer callbacks carry the header only from Dapr 1.19; Go SDK doesn't support it — [d-re], [d-cfg]
- Default placement is random and "Every call therefore needs network I/O, with serialization and latency overhead"; invocation path is caller app -> own sidecar -> target sidecar -> target app — [d-feat], [d-ov]
- Measured overhead: both sidecars add ~1.40 ms at p90 and ~2.10 ms at p99 to service invocation (the mechanism under actor calls); an actor activation benchmark on Dapr v1.0 reported tp90 ~3 ms, tp99 ~6.2 ms — [d-perf], [d-perf-a]
- Dapr guidance: actors are a poor fit when callers would be blocked by "unpredictable I/O delays"; one actor serving many clients is a bottleneck — [d-ov], [d-feat]

### Inferences
- What "ask an actor and answer from memory" needs, reading across the three: (1) a reply path from the owning node to the caller that doesn't go through a durable queue; (2) a default timeout (Orleans: 30 s) plus a per-message override; (3) a way to mark a handler read-only so it bypasses or shares the mailbox; (4) a deadlock answer for A->B->A, which is either call-chain reentrancy (a correlation id carried on the envelope, as Dapr's header and Service Fabric's logical call context do) or a refusal at the call site; (5) at-most-once semantics for the query, with retries left to the caller.
- Wolverine's two stated gaps ("no read-only handlers" and "`InvokeAsync` deadlock") map one-to-one to `[ReadOnly]` and call-chain reentrancy. Because Wolverine's mailbox is per actor but ownership is per slot, an envelope header carrying the originating actor id + chain id would be enough to detect a cycle and either re-enter or fail fast, which is cheaper than waiting 30 s.
- `[ReadOnly]` in Orleans is weaker than it sounds (reads share with reads, not with writes). A Wolverine read-only handler running against a snapshot beside the mailbox would be a stronger guarantee than Orleans gives, at the cost of copy or immutability rules.
- `[StatelessWorker]` is plain Wolverine handlers plus "prefer local"; the only idea worth taking is the documented *pattern* (local pre-aggregation before a hot coordinator actor).

### Gaps
- Deadlock detection history (the old `PerformDeadlockDetection` option and when it was removed) could not be confirmed; searches returned only the current call-chain reentrancy docs. An older doc snippet mentions a silo-wide `SchedulingOptions.AllowCallChainReentrancy` switch (unverified against current releases).
- No fetched source describes the wire path (direct silo-to-silo TCP, gateway hop for external clients, grain reference caching) in detail; that the directory lookup is cached per silo is in [o-dir].
- The Orleans research papers were not fetched, so design rationale is not quoted from them.

## 2. State write policy

### Takeaway
Orleans writes only when the grain calls `WriteStateAsync` (write-behind is the application's choice), Service Fabric and Dapr save automatically at the end of every turn, and Orleans.Durable journaling replaces whole-document rewrites with appended commands plus snapshots. Every one of them deactivates the in-memory actor when a save fails.

### Cited Findings
**Orleans classic persistence**
- "Grain state automatically reads when the grain activates, but grains are responsible for explicitly triggering the write"; state is loaded before `OnActivateAsync`, not at constructor injection — [o-pers]
- Multiple named states per grain, each on its own provider: `[PersistentState("profile", "profileStore")] IPersistentState<ProfileState>`; members `State`, `Etag`, `RecordExists`, `ReadStateAsync`, `WriteStateAsync`, `ClearStateAsync`. `Grain<TState>` is "legacy" — [o-pers]
- `ReadStateAsync` can be called to refresh state changed externally (a timer can do this periodically for cache-style grains) — [o-pers], [o-bp]
- Write-behind guidance: "Typically, grains call `State.WriteStateAsync()` at the end of grain method"; "A timer is an alternative method to write updates periodically", letting the application decide the amount of eventual consistency — [o-bp]
- ETag fencing: a provider that detects an ETag violation "should" fault the write with `InconsistentStateException` (carries `StoredEtag`, `CurrentEtag`); ETag may be null for providers that don't use it — [o-pers]
- Failure modes: initial read failure fails the activation (no `OnActivateAsync`); a write failure surfaces as an exception from `WriteStateAsync`; "Other than the initial read, there is not a concept that automatically destroys activations if a storage operation fails" and "Retrying failing storage is not a default feature for built-in storage providers" — [o-pers], [o-bp]
- `ClearStateAsync` clears state; whether the row is deleted is per provider (`DeleteStateOnClear` default false on Redis and Cosmos) — [o-pers]
- Official providers: AdoNet, AzureStorage (Blob/Table), Cosmos, DynamoDB, Redis; default serializer for grain storage is Newtonsoft JSON via `IGrainStorageSerializer`. Azure Table cell limit 64 KB (community extension to 1 MB) — [o-pers], [o-bp]
- Split brain is settled at the store: "when two instances of a grain write state, one wins and the other is terminated" (Reuben Bond, 30 Mar 2022) — [o-2428]

**Orleans.Durable Journaling (prerelease)**
- Durable components from `IDurableStateManager`: `GetOrAddDictionary`, `GetOrAddList`, `GetOrAddQueue`, `GetOrAddSet`, `GetOrAddLog`, `GetOrAddValue`, `GetOrAddTaskCompletionSource`, `GetOrAddPersistentState`, `GetOrAddState<TState>(name)`; keyed injection `[FromKeyedServices("cart")]`; base class `DurableGrain` with `StateManager` and `WriteStateAsync` — [od-jrn]
- Writes are still explicit: `WriteStateAsync` captures all current state, persists, then acknowledges; changes made during an in-flight write go to the next write — [od-jrn]
- Journal format: JSON Lines by default (`[stateId, [commandName, operands...]]`), legacy `orleans-binary`; a format change forces the next write to be a full snapshot — [od-jrn]
- Snapshot thresholds (volatile provider shown): `MaxAppendsBeforeSnapshot` default 100, `MaxBytesBeforeSnapshot` default 1,048,576; either one requests a snapshot before the next write — [od-jrn]
- Failure boundary: preparation failures keep pending changes and throw `JournaledStatePreCommitException`; "A failed write or delete permanently fences the manager, faults queued operations, and requests grain deactivation"; recovery on a new activation reads the actual durable outcome — [od-jrn]
- Preconditions: Append/Replace/Delete throw `InconsistentStateException` on mismatch — [od-jrn]
- Schema retirement: streams absent from setup enter `JournaledStateManagerOptions.RetirementGracePeriod` (default 7 days), then compaction removes them — [od-jrn]
- Watch APIs: `WatchAsync` (latest committed value, no backlog); `IDurableLog<T>` with `Append`, `TrimBefore`, `Seal`, `ReadAsync(fromSequence, epoch, includeDrafts, resumeDraftId)`, drafts (`BeginDraft`/`Commit`/`Abandon`); watches publish only after the write is acknowledged — [od-jrn]
- Providers: Volatile, Azure Blob, Azure Table, S3 (incl. S3 Express One Zone), Redis; named providers `[JournalStorageProvider("orders")]`; catalog listing `IJournalStorageCatalog.ListAsync` (prefix, MinId/MaxId) — [od-jrn], [o-rel]
- AOT: source-generated JSON metadata is required for every key/value/state type, no reflection fallback — [od-jrn]

**Service Fabric Reliable Actors**
- `[StatePersistence(StatePersistence.Persisted)]` = disk + replica count 3; `Volatile` = in memory only, replica count 3 (survives node loss, lost if all replicas die); `None` = in memory, replica count 1. Attribute is not inherited — [sf-state]
- State manager is a per-actor dictionary of named states with string keys; values must be data-contract serializable — [sf-state]
- The runtime saves State Manager changes automatically when a method, timer callback or reminder callback finishes; "If an error occurs in saving the state, that actor object will be deactivated and a new instance will be activated" — [sf-tr]
- Cost model: any write to a named state serializes and replicates the *whole* value for that name to a quorum of secondaries; "Make the actor state as granular as possible" (1 MB value with a 1 KB change still ships 1 MB) — [sf-state]
- Deleting an actor's state doesn't remove the framework's per-actor metadata; the actor must be deleted explicitly — [sf-state]

**Dapr**
- Needs a transactional state store with `actorStateStore: true`; only one store component can serve all actors — [d-ov]
- State API: `POST/PUT /v1.0/actors/<type>/<id>/state` with `upsert`/`delete` operations as one multi-item transaction; key scheme `appID||actorType||actorID||key` — [d-api]
- State is saved when a callback completes; "If the save fails, the actor is deactivated and reactivated" — [d-tr]
- TTL: `metadata.ttlInSeconds` per item, behind the `ActorStateTTL` preview feature; SDKs keep expired state in their local cache until the actor deactivates — [d-api]
- `Dapr-Actor-Activation-Id` header is always sent; a new value means the actor was reactivated and cached state must be discarded (no SDK reads it in 1.19) — [d-api]

### Inferences
- Wolverine saves on every message, which is the Service Fabric/Dapr policy. The missing option is Orleans' explicit/write-behind policy for high-frequency, loss-tolerant actors (telemetry counters, presence, game state). A per-actor-type `SaveState` policy (every message / every N messages or T seconds / explicit / on passivation) would be the equivalent; it is safe only because the inbox still holds unacknowledged messages if the durable inbox is used, which Orleans can't claim.
- The universal rule "failed save => evict the in-memory copy" (Orleans.Durable, SF, Dapr all state it) is a correctness requirement for any long-lived in-memory saga. Classic Orleans does *not* do it automatically, and its docs call that out.
- Service Fabric's granular-named-state advice and Orleans' multiple `IPersistentState` slices solve the same problem: big actors rewriting the whole document. Orleans.Durable's journaled collections are the next step. For Wolverine the nearer equivalent is an event-sourced actor (Marten stream) rather than a new journal format.
- `Volatile` (replicated, memory only) has no Wolverine equivalent; it would need state replication between nodes, which is outside the saga-storage design.

### Gaps
- Whether classic Orleans providers batch or coalesce writes is described only as "could"; no numbers.
- Dapr state transaction size limits were not on the API page; the workflow page mentions Cosmos DB's 2 MB per item only.

## 3. Lifecycle

### Takeaway
Orleans has the richest lifecycle: ordered stages that components can join, idle collection, optional LRU shedding under memory pressure, and live migration that carries in-memory state. Dapr and Service Fabric offer activate/deactivate hooks and an idle timeout only.

### Cited Findings
**Orleans**
- Stages: `GrainLifecycleStage.First`, `SetupState = 1000` (state loaded here), `Activate = 2000` (`OnActivateAsync` / `OnDeactivateAsync`), `Last`. Any injected component can join via `ILifecycleParticipant<IGrainLifecycle>` and `IGrainContext.ObservableLifecycle` — [o-life]
- Deactivation is not guaranteed: "grains aren't always deactivated during some error cases (such as silo crashes)" — [o-life]
- Idle collection: `GrainCollectionOptions.CollectionAge` default 15 minutes, `CollectionQuantum` default 1 minute — [o-life]
- Memory-based shedding (Orleans 9/10): `EnableActivationSheddingOnMemoryPressure` default false; `MemoryUsageLimitPercentage` 80; `MemoryUsageTargetPercentage` 75; `MemoryUsagePollingPeriod` 5 s; deactivates "older and less-recently-used grains first" until usage is under the target — [o-life]
- Keep-alive: `GrainTimerCreationOptions.KeepAlive = true` makes timer ticks extend the activation; default false (ticks don't count as activity) — [o-tr], [o-life]
- Migration: dehydrate on the source, transfer, rehydrate on the target before `OnActivateAsync`; `IGrainMigrationParticipant.OnDehydrate(IDehydrationContext)` / `OnRehydrate(IRehydrationContext)` with `TryAddValue`/`TryGetValue`; `IPersistentState<T>` and `Grain<TState>` migrate automatically; `this.MigrateOnIdle()`; target hint via `RequestContext.Set(IPlacementDirector.PlacementHintKey, silo)` — [o-life]
- `[Immovable]` / `[Immovable(ImmovableKind.Repartitioner | Rebalancer | Any)]` stops automatic migration only; `MigrateOnIdle()` still works. Not migratable: client grains, system targets, grain services, stateless workers — [o-life]
- v10.4.1: "Queued requests carry over with migrating activations"; v10.4.0: "Idle migrated activations are collected"; v10.2.2: outstanding callbacks are faulted on host shutdown — [o-rel]
- Explicit deactivation from outside: `IGrainManagementExtension` (the grain-extension doc builds the same thing with `IGrainContext.Deactivate(new DeactivationReason(DeactivationReasonCode.ApplicationRequested, msg))`); v10.4.1 adds a management `DeactivateGrain` operation — [o-ext], [o-rel]
- Operator-forced collection: `IManagementGrain.ForceActivationCollection(TimeSpan ageLimit)` and an overload taking `SiloAddress[]` — [o-mg]
- After scale-out "activated grains are not rebalanced when a new silo is added" unless the experimental rebalancer is on — [o-bp], [o-place]

**Service Fabric**
- `OnActivateAsync` / `OnDeactivateAsync`; state changes should not be made in `OnDeactivateAsync`; deactivation clears timers — [sf-life]
- GC defaults: idle timeout 60 minutes, scan interval 1 minute, set via `ActorServiceSettings.ActorGarbageCollectionSettings(idleTimeoutInSeconds, scanIntervalInSeconds)`. A method call or reminder callback counts as use; a timer callback does **not** (but GC waits for a running callback) — [sf-life]
- GC removes only the object; state stays until the actor is explicitly deleted — [sf-life]

**Dapr**
- `actorIdleTimeout` 60 minutes; `actorScanInterval` 30 seconds; method calls, timers *and* reminders all reset idle time — [d-cfg], [d-feat]
- Rebalance drain: `drainRebalancedActors` true; `drainOngoingCallTimeout` 2 s, clamped from v1.17.7 to 80% of `actors-disseminate-timeout` (default 30 s, so a 24 s ceiling); docs recommend 5 s or less. On Kubernetes the app and sidecar get SIGTERM together, so draining only works if the app container outlives the sidecar — [d-cfg]
- Per-type overrides through `entitiesConfig` — [d-cfg]
- App-facing deactivate callback: `DELETE /actors/<type>/<id>` — [d-api]

### Inferences
- Wolverine has idle passivation. Three lifecycle capabilities it likely lacks: (a) memory-pressure shedding (LRU eviction with a high/low watermark, 80/75 in Orleans); (b) lifecycle participants, so middleware or injected services can re-arm timers or open connections at activation without code in the actor; (c) carrying in-memory state across a graceful slot handoff. Because Wolverine saves on every message, (c) buys little; it matters only if a write-behind policy is added.
- The three frameworks disagree on whether timer ticks keep an actor alive (Orleans: opt-in; SF: never; Dapr: always). Wolverine should document its choice and probably make it a per-timer flag like Orleans.
- Dapr's SIGTERM caveat is a reminder that graceful handoff needs the node to release its slot and drain mailboxes *before* the process stops listening.

### Gaps
- `DeactivateOnIdle()` and `DelayDeactivation(TimeSpan)` are not on the current lifecycle page fetched; their existence in Orleans 10 is (unverified) here. Per-grain-type collection age (`[CollectionAgeLimit]` / `ClassSpecificCollectionAge`) likewise (unverified).

## 4. Placement, directory, rebalancing

### Takeaway
Orleans separates "who owns the identity" (a directory) from "where it runs" (pluggable placement), so it can place by load, locality, role or metadata and move single actors. Service Fabric and Dapr hash the id to a partition, like Wolverine's slots.

### Cited Findings
**Orleans placement strategies**
- Resource-optimized is the **default since 9.2** (was random). Weights in `ResourceOptimizedPlacementOptions`: `CpuUsageWeight` 40, `MemoryUsageWeight` 20, `AvailableMemoryWeight` 20, `MaxAvailableMemoryWeight` 5, `ActivationCountWeight` 15, `LocalSiloPreferenceMargin` 5 (0 = always least loaded, 100 = always local); signal smoothed with a dual-mode Kalman filter. Revert with `AddSingleton<PlacementStrategy, RandomPlacement>()` — [o-place]
- `[RandomPlacement]`; `[PreferLocalPlacement]` (local silo if compatible, else random); `[HashBasedPlacement]` (hash mod compatible silo count, "isn't guaranteed to remain stable as cluster membership changes", harmless because the grain is in the directory); `[ActivationCountBasedPlacement]` (power of two choices, 2 candidates by default, `ActivationCountBasedPlacementOptions`); `[StatelessWorker]`; `[SiloRoleBasedPlacement]` — [o-place]
- Custom: `IPlacementDirector.OnAddActivation(strategy, target, context)` + a `PlacementStrategy` + a `PlacementAttribute`, registered with `AddPlacementDirector<TStrategy, TDirector>()` — [o-place]
- Random placement is "usually a good default for unpredictable loads spread across many grains (10,000 or more)" — [o-place]
- v10.2.2: placement hints respected in local-first directors; non-Active silos excluded. v10.3: placement caches compatible silos — [o-rel]

**Placement filters (Orleans 9/10)**
- Filters run before the strategy and narrow the candidate silos; two or more filters on one type need an explicit unique `order:` — [o-filter]
- Silo metadata: `UseSiloMetadata()` (env `ORLEANS__METADATA__key=value`, an `IConfiguration` section or a dictionary); read at runtime via `ISiloMetadataCache` — [o-filter]
- `[RequiredMatchSiloMetadataPlacementFilter(new[] {"zone"})]`: candidates must match the *calling* silo's value for every key, else placement fails. `[PreferredMatchSiloMetadataPlacementFilter(new[] {"zone","rack"}, minCandidates: 2)]`: drops keys from the front until at least `minCandidates` (default 2) silos match, else returns all — [o-filter]
- Custom: `PlacementFilterAttribute`, `PlacementFilterStrategy`, `IPlacementFilterDirector.Filter(...)`, `AddPlacementFilter<TStrategy, TDirector>()` — [o-filter]

**Repartitioning and rebalancing (experimental)**
- Activation repartitioner (`AddActivationRepartitioner()`, `ORLEANSEXP001`, introduced 8.2): tracks the heaviest grain-to-grain edges probabilistically and migrates grains toward their partners while keeping counts balanced. `MaxEdgeCount` 10,000; `MaxUnprocessedEdges` 100,000; `MinRoundPeriod` 1 min; `MaxRoundPeriod` 2 min; `RecoveryPeriod` 1 min; `AnchoringFilterEnabled` true. Not advised for 2-3 silo clusters or random communication patterns — [o-place]
- Activation rebalancer (`AddActivationRebalancer()`, `ORLEANSEXP002`, Orleans 10): a singleton grain computes cluster entropy from memory and activation counts and tells heavy silos to migrate to light ones. `RebalancerDueTime` 60 s; `SessionCyclePeriod` 15 s; `MaxStagnantCycles` 3; `ActivationMigrationCountLimit` int.MaxValue. Needs 2+ silos and non-zero memory stats — [o-place]

**Grain directory**
- Key/value store from grain id to hosting silo, cached per silo, pluggable via `IGrainDirectory`, configurable per grain type — [o-dir]
- The original eventually consistent DHT "was superseded by a strongly consistent directory in Orleans v9.0", based on Virtual Synchrony with similarities to Vertical Paxos: consistent hash ring, 30 ranges (virtual nodes) per silo by default, requests carry membership view numbers, range locks during view change, snapshot handoff from old to new owner, and recovery (query all silos for registrations) after a crash — [o-dir]
- Issue #2428 "Support for stronger single-activation guarantee" (opened 21 Nov 2016) was closed 11 Oct 2026 as implemented: the strongly consistent in-cluster directory uses membership views and lease holds after ungraceful failures; "Registration waits for a hold to expire before allowing a replacement activation"; enabled with `AddDistributedGrainDirectory`, `GrainDirectoryOptions`, experimental `ORLEANSEXP003` (PRs #9958, #10323) — [o-2428]. Conflict to note: the docs page says it superseded the old directory in v9.0, the issue says it is opt-in and experimental.
- 2026 hardening: v10.2.2 fences silos missing from newer membership views; v10.3.0 "durable rolling-upgrade handoffs ... stronger single-activation guarantees"; v10.4.0 "Directory recovery deactivates duplicate activations"; v10.4.1 preserves partition count and boundaries during upgrade (`GetPartitionBoundaries`) — [o-rel]
- Remaining duplicate risk (Bond, 2022): a silo declared dead that hasn't learned of it yet; "major clock skew, VM migration, massive GC pauses" — [o-2428]

**Heterogeneous silos**
- Silos may host different grain classes; no configuration needed; all silos reference all interfaces. Clients aren't notified when the supported set changes (`TypeManagementOptions.TypeMapRefreshInterval`); implicit stream subscriptions are unsupported; every silo must configure reminders even if it hosts none — [o-het], [o-tr]

**Service Fabric**
- The actor service is a partitioned stateful service using `UniformInt64Partition` over the full Int64 range; generated default `PartitionCount` 10, `MinReplicaSetSize`/`TargetReplicaSetSize` 3; `ActorId` (Guid, string, long) is hashed to Int64, except an explicit long id maps directly to a partition, which lets the application choose the partition — [sf-plat], [sf-state]

**Dapr**
- Sidecar registers its actor types (`entities`) with the Placement service; partition tables are cached in every sidecar; the caller's sidecar hashes type + id to pick the host — [d-feat]
- From 1.19 the Scheduler can serve placement (`global.scheduler.placement.enabled=true`, `dapr init --scheduler-placement`), removing the Placement StatefulSet; one Scheduler replica is placement leader — [d-sch]
- Actors are namespaced: calls go to instances in the same namespace — [d-ov]
- Workflow-level placement can't be controlled — [d-wf]

### Inferences
- Wolverine = hash to slot, slot to node, the same shape as Service Fabric and Dapr. The capabilities only a directory gives (per-actor placement by load, per-actor migration, communication-locality repartitioning) are out of reach without a per-actor directory; the checklist already accepted this.
- Capabilities that *do* fit the slot model and seem to be missing: (1) node metadata + placement filters restricting which nodes may own slots for an actor type (zone, tier, GPU); (2) application-controlled co-location, as Service Fabric's "explicit long maps straight to a partition": a partition-key override so related actors (a room and its members) share a slot, removing cross-node hops and cross-slot `InvokeAsync`; (3) load-weighted slot assignment using CPU/memory/active-actor count, like the resource-optimized weights.
- Orleans spent 2026 hardening single activation (lease holds, fencing, duplicate cleanup). Wolverine's fence is slot leadership + saga version; the analogous hold ("a new owner waits out the old owner's lease after an ungraceful failure") is worth checking against Wolverine's agent reassignment.

### Gaps
- `[SiloRoleBasedPlacement]` configuration details are one sentence in the docs.
- Dapr placement internals (vnode count, dissemination) were not fetched.

## 5. Streams, pub/sub, observers

### Takeaway
Orleans has three push mechanisms: persistent streams over real queues (subscriptions that activate the consuming grain, rewindable on some providers), best-effort broadcast channels, and observers for pushing to clients. Dapr only recently got host-level topic-to-actor routing in the .NET Actors.Next SDK; Service Fabric has none.

### Cited Findings
**Orleans Streams**
- Streams are virtual ("a stream always exists"), identified by `StreamId`, work the same for grains and clients; subscription semantics are sequentially consistent (after `SubscribeAsync` resolves the consumer sees all later events); rewindable streams subscribe from a past `StreamSequenceToken` — [o-str]
- Delivery and order are per provider: broadcast/SMS best-effort at-most-once; Azure Queue at-least-once and not FIFO — [o-str]
- Providers named in docs: Azure Event Hubs, Azure Queue, generic queue adapters; 2026 releases add Kinesis, SQS FIFO, Event Hubs Aspire integration, grain-backed checkpointing (v10.3.0), per-subscription start positions and configurable dequeue sizes (v10.4.0), a fix for ADO.NET stream message loss (v10.4.1), cancellation flowing through persistent streams (v10.3.0) — [o-str], [o-rel]
- Streaming interfaces aren't versioned; `[ImplicitStreamSubscription]` is unsupported with heterogeneous silos — [o-ver], [o-het]

**Broadcast channels**
- `AddBroadcastChannel(name)`; consumer grain has `[ImplicitChannelSubscription]` and implements `IOnBroadcastChannelSubscribed.OnSubscribed(IBroadcastChannelSubscription)` then `subscription.Attach<T>(onItem, onError)`; publisher uses `IClusterClient.GetBroadcastChannelProvider(name).GetChannelWriter<T>(ChannelId.Create(name, Guid.Empty)).Publish(item)` — [o-bc]
- Not persistent, best-effort fire-and-forget, no history; for "the same message to all instances of a grain type" when occasional loss is acceptable — [o-bc]

**Observers**
- Interface derives from `IGrainObserver`; client makes a reference with `IGrainFactory.CreateObjectReference<T>(obj)` and must call `DeleteObjectReference` (otherwise a client memory leak); grains pass `this.AsReference<T>()` — [o-obs]
- `ObserverManager<T>(TimeSpan expiration, logger)` (in Orleans since 7.0) with `Subscribe`, `Unsubscribe`, `Notify`/`NotifyAsync`; it expires subscribers, so clients resubscribe on a timer. "Observers are inherently unreliable" — [o-obs]
- `[OneWay]` on an observer method = no response, returns at once; observers are non-reentrant and can't be customized; `CancellationToken` parameters supported from 9.0 — [o-obs]

**Orleans.Durable watch**
- A grain can expose an `IAsyncEnumerable` over a durable log, with drafts (`includeDrafts: true`) for streaming partial output — [od-jrn], [od-tasks]

**Dapr**
- `Dapr.Actors.Next.Streams`: "the subscription lives at the host, not in the actor body"; the host forwards each topic event as a placement-routed actor invocation; routing key from `RouteBy` (event property, CloudEvents attribute such as `subject`, or a content path) on `[Subscribe]` plus an `ActorStreamSubscription` in `ActorStreamSubscriptionRegistry`; `AddDaprActorStreams()`. At-least-once, no ordering guarantee, handlers must be idempotent; not auto-discovered — [d-streams]
- Alpha `SubscribeActorEventsAlpha1` bidirectional gRPC stream lets the actor host dial the sidecar (no inbound port) — [d-api]

### Inferences
- Wolverine's answer ("publish messages, Marten subscriptions, SignalR") covers persistent streams better than Orleans does, since its transports are real brokers. The specific gaps are narrower: (1) **broadcast to all active actors of a type** (cache invalidation, config push, price ticks): no partitioned route reaches "every in-memory instance"; a node-local fan-out over the registry would do it; (2) **observers with expiry**: a first-class "subscribe this client/actor to that actor, expire after N minutes unless renewed" helper; (3) **topic-to-actor routing by a message property**, which Wolverine already has through saga identity + partitioning, and Dapr only just added.
- "A message type handled by an actor can't also be handled by anything else" is a real limitation next to Orleans, where one stream event can reach many grain types via implicit subscriptions.

### Gaps
- Stream provider page and streams programming APIs (explicit `SubscribeAsync`/`ResumeAsync`, pulling agents, queue balancers, PubSubStore) were not fetched in detail.

## 6. Timers, reminders, durable jobs

### Takeaway
All three split volatile timers from durable reminders. Orleans reminders are coarse (minutes or longer) and skip missed ticks; Durable Jobs (prerelease) adds one-shot, retried, cancellable jobs; Dapr's Scheduler-backed reminders are the most featureful (sub-second periods, repetition counts, TTL, failure policy, CLI export/import).

### Cited Findings
**Orleans timers**
- `this.RegisterGrainTimer<TState>(Func<TState, CancellationToken, Task> callback, TState state, GrainTimerCreationOptions options)` returns `IGrainTimer` (`Change`, `Dispose`). Options: `DueTime`, `Period` (`Timeout.InfiniteTimeSpan` = one-shot), `Interleave` default false, `KeepAlive` default false — [o-tr]
- Period is measured from the completion of the previous callback, so callbacks never overlap; each is a separate turn, subject to call filters and visible in tracing; the token is cancelled on dispose or deactivation — [o-tr]
- Behaviour change: old `RegisterTimer` (obsolete since 8.2) interleaved by default; `RegisterGrainTimer` does not — [o-tr]

**Orleans reminders**
- `RegisterOrUpdateReminder(string reminderName, TimeSpan dueTime, TimeSpan period)`, `IRemindable.ReceiveReminder(string reminderName, TickStatus status)`, `GetReminder(name)`, `UnregisterReminder(IGrainReminder)`; POCO grains inject `IReminderRegistry` / `ITimerRegistry` — [o-tr]
- Only the definition is stored, not each occurrence: "if the cluster is down when a specific reminder tick is due, it will be missed, and only the next tick of the reminder occurs" — [o-tr]
- "You shouldn't use reminders for high-frequency timers; their period should be measured in minutes, hours, or days"; documented pattern: a 5-minute reminder whose only job is to wake the grain and restart a fine-grained timer — [o-tr]
- Storage: `UseAzureTableReminderService`, `UseAdoNetReminderService`, `UseRedisReminderService`, `UseCosmosReminderService`, `UseInMemoryReminderService` (dev only) — [o-tr]
- Reminders are implemented as a GrainService, each silo handling a range of grains — [o-gs]
- 2026 fixes show where it hurt: long due times (v10.2.2); ticks continuing after unregistration (v10.3.0-rc.1); "Early reminder occurrences can be missed until reconciliation, which defaults to about five minutes" with `UseVirtualBucketsConsistentRing = false` (v10.4.1); startup and topology reconciliation ordering (v10.4.0) — [o-rel]
- Dashboard browses all registered reminders — [o-dash]

**Orleans Durable Jobs (prerelease)**
- `ILocalDurableJobManager.ScheduleJobAsync(new ScheduleJobRequest { Target, JobName, DueTime, Metadata }, ct)` returns `DurableJob`; `CancelAsync(job, ct)`; grain implements `IDurableJobHandler.ExecuteJobAsync(IJobRunContext context, CancellationToken attemptCancellationToken)`; context has `Job.Id`, `Job.Metadata`, `RunId`, `DequeueCount` — [od-jobs]
- One-time and future-dated (reminders stay the recurring mechanism); at-least-once, handlers must be idempotent — [od-jobs]
- Time shards: `ShardDuration` default 1 minute; one owning silo per shard; dead silos' shards are adopted and replayed; `ShardLoadLookaheadPeriod` 10 min; `ShardCheckInterval` 5 min; overdue jobs after an outage stay eligible — [od-jobs]
- Retry: `DurableJobsOptions.ShouldRetry` (`Func<IJobRunContext, Exception, DateTimeOffset?>`), default 3 retries with exponential backoff; `MaxConcurrentJobsPerSilo` default 100 — [od-jobs]
- Cancellation is durable for future attempts but can't stop a running attempt — [od-jobs]
- Storage: in-memory, Azure Blob, Azure Table, Redis, S3; live provider migration with `ActiveProviderName` + `DrainingProviderNames` and `IDurableJobsStorageInspector.InspectAsync` to verify the drain — [od-jobs], [o-rel]

**Service Fabric**
- `RegisterTimer(callback, state, dueTime, period)` (the doc's sample uses 15 ms); next period starts after the callback completes; timers can't be updated; lost on deactivation — [sf-tr]
- `RegisterReminderAsync(name, byte[] context, dueTime, period)`; `IRemindable.ReceiveReminderAsync(name, context, dueTime, period)`; `GetReminder(name)`; `UnregisterReminderAsync`; registering again with the same name updates it; fires across deactivation and failover; with `StatePersistence.None` reminders don't survive failover — [sf-tr]

**Dapr**
- Timers: in the sidecar's memory, lost on deactivation; from 1.19 the old host deletes them when the actor moves (before, the actor could run twice). Timer API must hit the owning sidecar (`ERR_ACTOR_TIMER_NOT_OWNED`) — [d-tr], [d-api]
- Reminders are "Persisted in the Dapr Scheduler service" [d-tr]; the overview page still says "persisted through the actor state provider" [d-ov] (conflict; the timers page is newer)
- Fields: `dueTime` (RFC3339, Go duration, ISO 8601; omitted = fire now), `period` (sub-second allowed, e.g. `500ms`; `R5/PT1M30S` caps invocations; omitted = once), `ttl`, `data`, `overwrite` (default false: an existing name fails with "already exists"; true resets count and error state) — [d-tr]
- `failurePolicy`: `drop`, or `constant` with `interval` (default 0s) and `maxRetries` (default unlimited); if unset, 3 retries 1 s apart — [d-tr]
- Scheduler: embedded etcd, all replicas are peers, always HA on Kubernetes; scaling replicas with the embedded store loses data; deleting a namespace deletes its reminders; 1.19 cut etcd compaction retention to 10,000 revisions because payloads grew databases to gigabytes — [d-sch]
- CLI: `dapr scheduler list --filter actor`, `get`, `delete`, `delete-all actor/<type>[/<id>]`, `export -o`, `import -f` — [d-tr], [d-sch]
- gRPC `ListActorReminders` can list every reminder for an actor type — [d-tr]

### Inferences
- Wolverine's reminders ride on durable scheduled messages, so each occurrence is stored and overdue ones fire after an outage. That is a strength over Orleans reminders (skip) and matches Durable Jobs.
- Small additions Dapr shows are worth copying: bounded repetition count, TTL on a recurring reminder, an explicit per-reminder failure policy (drop vs retry), `overwrite` semantics, and an operator export/import + "list all reminders for an actor type".
- A missed-tick policy switch (fire all / fire latest only / skip) is the explicit design decision each framework had to make; Orleans hard-codes skip.
- Volatile timers with `Interleave` and `KeepAlive` flags and a cancellation token cancelled on passivation are the Orleans details to match if Wolverine has in-memory timers.

### Gaps
- `ReminderOptions.MinimumReminderPeriod` (believed 1 minute) is not on the fetched page (unverified).
- `ShardActivationBufferPeriod` default not stated in the Durable Jobs README.
- The Dapr version that made Scheduler the default reminder store was not on fetched pages (unverified: 1.15).

## 7. Durable messaging and durable async methods (Orleans.Durable, Dapr Workflow)

### Takeaway
Orleans.Durable is Microsoft building, inside Orleans, what Wolverine already has (per-actor inbox/outbox committed with state) plus what it doesn't (durable async methods with replay). It is prerelease alpha on net11.0. Dapr Workflow is durable execution built on internal actors and reminders.

### Cited Findings
**Durable Messaging**
- Grain-scoped `IInbox` / `IOutbox` stored in the grain's journal (states `orleans.messaging.inbox` / `.outbox`); `AddMessaging`, `AddMessageType<T>(subject)`; built on Journaling + Durable Jobs — [od-msg]
- `Envelope`: `MessageId` (hierarchical key, max 1,024 UTF-8 bytes), `Payload`, `Subject` (max 256 bytes), `Headers`, `DeliverAt`. `IOutbox.Send`, `SendReply` (reply id is the received id's `result` child) — [od-msg]
- Outgoing messages deliver only after the sender's journal write; the inbox persists a batch's outcomes, business state changes and outgoing messages in one journal write — [od-msg]
- Handler outcome is explicit: `Complete()`, `Fail(reason)` (dead letter), or unknown (exception / neither) which retries with exponential backoff until `InboxRetryTimeout` 6 h — [od-msg]
- Dedupe: processed ids retained for `DeduplicationWindow` 7 days; `OutboxRetryTimeout` 6 h must be shorter; messages older than the admission floor return `Expired` — [od-msg]
- Backpressure: receiver returns `Backpressured` at `MaxCapacity` pending messages and the sender retries durably; "slow receivers delay only their own messages" (`OutboxBatchSize` in flight) — [od-msg]
- Delivery order is unspecified; at-least-once with id dedupe, no exactly-once claim — [od-msg]
- Payload-once sources/sinks: `IOutboxMessageSource` / `IInboxMessageSink` keep a single journaled copy of the payload; `OnRetired` reports `Delivered` / `Rejected` / `DeadLettered` — [od-msg]
- Diagnostics: `IMessagingDiagnostics` (`InboxDeadLetters`, `OutboxDeadLetters`, remove), counters/histograms, `MessagingEvents` — [od-msg]

**Durable Tasks**
- Status: "Pre-release alpha"; "APIs and persisted formats can change before stabilization" — [od-tasks]
- Grain methods return `DurableTask`; references `DurableTaskReference<T>` (`GetResponseAsync`, `GetStatusAsync`, `CancelAsync(reason)`, `AbortAsync`); serializable `DurableTaskAddress(GrainId Target, TaskId Id)` — [od-tasks]
- Call builders `.WithId(taskId)`, `.Detached(rootId)`, `.ScheduleAsync()` (returns once durably stored), `.Post()` (staged in the caller's outbox), `.Shielded()` (ignore ancestor cancellation, for compensation) — [od-tasks]
- In-body: `DurableTask.DelayUntil`, `DurableTask.RunInline` (recorded effect), `DurableTask.GetVersion(name, min, max)`, `WhenAny` / `WhenEach` / `Race`, `IsReplaying`; signals `DurableSignal<T>.WaitAsync()` with results `Accepted | Duplicate | Conflict | TaskNotFound | TaskCompleted` — [od-tasks]
- Replay identity is kind + identifier + target, not arguments; divergence stalls the attempt (`ExecutionStalled`) and retries every `StalledExecutionRetryInterval` — [od-tasks]
- Segments run between durable waits; a non-reentrant grain excludes other requests during a segment; a crash while runnable reactivates the grain within about 30 seconds — [od-tasks]
- `DurableTaskEvents` (`TaskCreated`, `TaskCompleted`, `ExecutionStarted`, `ReplayEnded`, `SignalWaitStarted`, `ExecutionStalled`...) fire synchronously and are meant as test barriers — [od-tasks]
- No authorization: "any client or grain in the cluster can call durable tasks, signals, and cancellation" — [od-tasks]

**Dapr Workflow**
- Engine in the sidecar (`durabletask-go`) on the actor runtime; internal actor types `dapr.internal.{namespace}.{appID}.workflow` and `.activity`; workflow actor id = instance id; activity actors are stateless and short-lived — [d-wf]
- A one-shot reminder is created before app code runs and retries indefinitely if the host crashes (decorrelated jitter 50 ms to 2 s); preview "fast path" replaces per-event reminders with one 20 s janitor reminder per instance — [d-wf]
- State keys per instance: `inbox-NNNNNN`, `history-NNNNNN`, `customStatus`, `metadata`; approximate records per action: start workflow 5, call activity 3, timer 3, raise event 3, child workflow 8 — [d-wf]
- Stated limits: "Not suited to latency-sensitive workloads"; no default concurrency limits; every replica must register identical workflows/activities; completed state stays until purged or a retention policy removes it; activity input/output bounded by the store (2 MB on Cosmos DB) — [d-wf]

### Inferences
- Wolverine's durable inbox/outbox + saga persistence is the mature version of Durable Messaging. Details Orleans adds that Wolverine may lack **per actor**: an inbox capacity with a `Backpressured` reply, a per-actor dead-letter view, an explicit dedupe window tied to the retry budget, and "payload stored once".
- Durable Tasks is the main thing Orleans is building that Wolverine has no analogue for (the checklist says "No obvious mapping"). The reusable ideas short of full replay: storable task references with `GetStatusAsync` / cancel-with-reason, named signals with first-value-wins, `Shielded` compensation, and synchronous diagnostic events as test barriers (Wolverine's tracked sessions already cover the last).
- Dapr's numbers (3-8 state records per step) show the storage cost of durable execution on a key-value actor store; Wolverine's "long-running steps" on a relational store are cheaper per step.

### Gaps
- Default `MaxCapacity`, `DeadLetterRetentionPeriod`, `MaxRetainedDeadLetters`, `ResultRetentionPeriod` not stated in the READMEs.
- No NuGet version or ship date for `Microsoft.Orleans.Durable`; the Durable Tasks README says the package "has not yet had its first NuGet publication" while the release notes mention "10.4.0-alpha.1" for Durable Jobs/Journaling (conflict, unresolved).

## 8. Cross-actor transactions

### Takeaway
Orleans is the only one with distributed ACID transactions across actors. They are opt-in, need a transaction-specific store, force `[Reentrant]`, and report "unknown" outcomes the caller must reconcile.

### Cited Findings
- `UseTransactions()` on silo and client, else `OrleansTransactionsDisabledException`; package `Microsoft.Orleans.Transactions` — [o-tx]
- `[Transaction(TransactionOption.X)]` on interface methods: `Create`, `Join`, `CreateOrJoin`, `Suppress`, `Supported`, `NotAllowed` — [o-tx]
- State through `[TransactionalState("name", "storage")] ITransactionalState<T>` with synchronous delegates `PerformRead` / `PerformUpdate`; grain "must be marked with `[Reentrant]`"; can't be used in `OnActivateAsync` — [o-tx]
- Client side: `ITransactionClient.RunTransaction(TransactionOption.Create, async () => ...)` — [o-tx]
- Storage is `ITransactionalStateStorage<T>` (Azure Table via `AddAzureTableTransactionalStateStorage`; DynamoDB transactional storage added in v10.3.0); bridging to plain `IGrainStorage` is "less efficient and might not be supported in the future", development only — [o-tx], [o-rel]
- Failures: `OrleansTransactionAbortedException` = failed, retryable; any other exception = unknown state ("could have succeeded, failed, or still be in progress"); wait `SiloMessagingOptions.SystemResponseTimeout` before checking or retrying — [o-tx]
- Service Fabric and Dapr: transactions are per actor only (Dapr's multi-item state transaction, SF's end-of-turn save) — [d-api], [sf-tr]

### Inferences
- Not worth copying. Wolverine's outbox + saga compensation covers the use case, and the Orleans constraints (special store, reentrancy, in-doubt outcomes) confirm the checklist's "Skip". A cheaper win is two actors **on the same slot and same database** committing in one local transaction, which Orleans can't do.

### Gaps
- No throughput numbers or maturity statement beyond the docs; the "Transactions for distributed actors in the cloud" paper was not fetched.

## 9. Versioning and rolling upgrades

### Takeaway
Orleans versions grain *interfaces* and routes by compatibility during mixed-version clusters; state versioning is left to serializers. Dapr and Service Fabric rely on platform rolling upgrades.

### Cited Findings
- `[Version(n)]` on the grain interface, default 0; if an existing activation isn't compatible with the caller's version, Orleans deactivates it and creates a compatible one — [o-ver]
- Defaults: backward-compatible only ("a v1 grain can make calls to a v2 grain, but a v2 grain cannot call a v1 grain") and random placement among compatible silos; change with `GrainVersioningOptions.DefaultCompatibilityStrategy` (e.g. `nameof(BackwardCompatible)`) and `DefaultVersionSelectorStrategy` (e.g. `nameof(MinimumVersion)`) — [o-ver]
- Limitations: no versioning on stateless workers; streaming interfaces aren't versioned; "versioning of grain state is out of scope" — [o-ver]
- State: use a version-tolerant serializer (`IGrainStorageSerializer`, JSON by default) — [o-pers]. Journaling: keep names, format keys and codecs stable across deployments and rollbacks; 7-day retirement grace — [od-jrn]
- Durable Tasks: `DurableTask.GetVersion(name, min, max)` records the version in history; an out-of-range version stalls with `UnsupportedVersion` and a one-minute wake-up — [od-tasks]
- 2026: Azure membership tolerates legacy writers during rolling upgrades (v10.4.2); directory rolling-upgrade handoffs (v10.3.0); version contract compatibility analyzers (v10.3.1); migration to named providers is opt-in (v10.4.0) — [o-rel]
- Dapr Workflow: all replicas must register the identical set of workflows and activities — [d-wf]. Dapr sidecars older than 1.19 stall without a Placement service when Scheduler serves placement — [d-sch]
- Service Fabric: the actor service is a Reliable Service, so application upgrade concepts apply unchanged; changing a running service between Volatile and Persisted isn't guaranteed to preserve data — [sf-plat], [sf-state]

### Inferences
- A mixed-version cluster matters more for in-memory actors than for stateless handlers: a node running old code may own the slot when a new message type arrives. Wolverine probably needs a stated answer: either version-aware slot ownership (only nodes that can handle the message type may own the slot, similar to compatible-silo placement) or a documented rule that actor message contracts must be backward compatible for one deploy.
- Evicting and reactivating an actor on a compatible node when versions mismatch is the Orleans mechanism; with slots, the unit would be the slot.

### Gaps
- Version selector strategy names (`AllCompatibleVersions`, `LatestVersion`, `MinimumVersion`) and compatibility strategies (`BackwardCompatible`, `StrictVersionCompatible`, `AllVersionsCompatible`) were only partly confirmed; the sub-pages were not fetched.

## 10. Call filters, RequestContext, cancellation, extensions, GrainServices

### Takeaway
Orleans exposes incoming and outgoing interception, ambient context, cross-silo cancellation and per-grain extension interfaces. Wolverine middleware covers filters; cancellation of an in-flight turn and extensions are the open items.

### Cited Findings
- `IIncomingGrainCallFilter.Invoke(IIncomingGrainCallContext)` (`Grain`, `InterfaceMethod`, `ImplementationMethod`, `Arguments`, `Invoke()`, `Result`); silo-wide via `AddIncomingGrainCallFilter`, or per grain by implementing the interface; order = DI filters in registration order, then the grain's own filter, then the method. Filters also see grain-extension calls and timer callbacks — [o-filt], [o-tr]
- `IOutgoingGrainCallFilter` on silos and clients, including system calls — [o-filt]
- `RequestContext.Set/Get/Remove` carries values with the call; documented uses: authorization flag, exception conversion for clients that lack the exception's assembly — [o-filt]
- Cancellation: a trailing `CancellationToken` parameter (only one, else `ORLEANS0109`) flows client-to-grain and grain-to-grain across silos; a token already cancelled throws before sending; "if an enqueued request is canceled before a grain begins executing it, it is cancelled without being executed"; cooperative only — [o-ct]
- `MessagingOptions.CancelRequestOnTimeout` default true (a timed-out call sends a cancel to the callee); `WaitForCancellationAcknowledgement` default false; metric `orleans-app-requests-canceled`; cancellations are batched — [o-ct]
- Adding/removing the token parameter is wire-compatible; works with `IAsyncEnumerable<T>` grain methods; `GrainCancellationToken` is legacy — [o-ct]
- 2026: trailing tokens flow through framework APIs (v10.4.0); client startup and storage operations honor tokens (v10.4.1) — [o-rel]
- Grain extensions: an interface deriving `IGrainExtension`, registered with `AddGrainExtension<TInterface, TImpl>()` or per activation with `IGrainContext.SetComponent<T>()`, called through `grain.AsReference<TExtension>()`. Doc examples: deactivate any grain; get/set any grain's internal state — [o-ext]
- GrainService: runs on every silo for the silo's lifetime, not collected; grains reach the instance responsible for them through `GrainServiceClient<T>.GetGrainService(GrainId | uint hash | SiloAddress)`; registered with `AddGrainService<T>()` — [o-gs]

### Inferences
- Missing in Wolverine per the checklist: cancelling an in-flight or still-queued actor message. Orleans' three behaviours are a clear spec: drop a queued request whose caller cancelled, signal a running handler's token, and cancel the callee when the caller's `InvokeAsync` times out (`CancelRequestOnTimeout`). The last one matters most for request/reply, since otherwise a timed-out query still occupies the mailbox.
- Grain extensions suggest an "actor management extension" for Wolverine: uniform operator messages every actor answers (evict, dump state, set state) without per-actor code, which CritterWatch could use.

### Gaps
- Startup tasks (`AddStartupTask`) were not on the fetched pages (unverified).
- RequestContext propagation limits (size, what flows into timers) not documented on the fetched page.

## 11. Testing

### Takeaway
Orleans ships a real in-process multi-silo cluster for tests with add/stop/restart silo operations; unit testing in isolation is a community library.

### Cited Findings
- `InProcessTestClusterBuilder(initialSilosCount: n)` with `ConfigureSilo`, `ConfigureClient`, `ConfigureHost`; `DeployAsync`, `StartSiloAsync`, `StopSiloAsync`, `RestartAsync`; recommended for Orleans 9/10. Options: `InitialSilosCount` 1, `GatewayPerSilo` true, `UseRealEnvironmentStatistics` false — [o-test]
- `TestClusterBuilder` / `TestCluster` (two silos by default) with `ISiloConfigurator`; also supports multi-process — [o-test]
- Mocking grains has limits "around scheduling reentrancy and serialization"; the docs point to OrleansTestKit (`github.com/OrleansContrib/OrleansTestKit`) — [o-test]
- Journaling tests: `InProcessTestCluster` + `AddVolatileJournalStorage()`; a `JournalStorageConformanceTests` suite exists for provider authors — [od-jrn]
- Durable Jobs/Messaging use a named `TimeProvider` (`DurableJobTimeProviderNames.DurableJobs`), so time can be faked — [od-tasks], [od-msg]

### Inferences
- Wolverine's tracked sessions are stronger for message flows. What Orleans has that is worth matching for actors: a one-line multi-node in-process cluster with "stop node / add node" so failover, passivation and slot handoff of an actor can be asserted in a normal test, plus fake time for reminders.

### Gaps
- OrleansTestKit's API (e.g. `TestKitSilo`, timer/reminder firing helpers) was not fetched. Dapr actor unit-testing docs were not fetched (unverified: the .NET SDK supports constructing actors with a mocked `IActorStateManager` and `ActorTimerManager`).

## 12. Operations

### Takeaway
Orleans 10 has an official (preview) dashboard and a management grain; Dapr has HTTP/gRPC list APIs and a scheduler CLI; Service Fabric has per-partition actor enumeration and explicit delete.

### Cited Findings
- Orleans Dashboard: packages `Microsoft.Orleans.Dashboard` (+ `.Abstractions`), `siloBuilder.AddDashboard()`, `app.MapOrleansDashboard(routePrefix)`; "available starting with Orleans 10.0 ... currently in preview". Shows silos, activations per grain type, method call frequency/latency/errors, reminders, live logs, individual grain state. Options: `HideTrace` false, `CounterUpdateIntervalMs` 1000, `HistoryLength` 100; profiler `TraceAlways` false, `DeactivationTime` 1 min; `[NoProfiling]`; secure with `.RequireAuthorization()`; can be hosted on a client. Before 10.0: community OrleansDashboard — [o-dash]
- `IManagementGrain`: `GetDetailedGrainStatistics(string[] types, SiloAddress[] hostsIds)`, `ForceActivationCollection(TimeSpan ageLimit)` (+ per-silo overload), `GetHosts`/`GetDetailedHosts`, `GetTotalActivationCount`, `GetActiveGrains(GrainType)`, `GetGrainActivationCount`, `GetRuntimeStatistics`, `GetGrainCallFrequencies`, `GetActivationAddress(IAddressable)` (signature seen only on a non-English page) — [o-mg]
- Metrics changes in v10.4.0: request latency is a `Histogram<double>`; tag `grain_type` replaces `type`. v10.4.1 adds management `DeactivateGrain` — [o-rel]
- Dapr: `GET .../reminders` and `.../timers` list per actor; `Dapr-Actor-Activation-Id`; metric `dapr_runtime_actor_timers_dropped_total`; Dev Dashboard shows actor types, active counts per type and actor state in local development; `dapr workflow list|history`; `dapr scheduler` commands — [d-tr], [d-api], [d-ov], [d-wf]
- Service Fabric: `IActorService.GetActorsAsync(ContinuationToken, CancellationToken)` returns `PagedResult<ActorInformation>` (with `IsActive`) one partition at a time; enumerating all actors across partitions "should be done by exception as it's quite a heavy task"; actors are deleted through the actor service proxy (delete-actors doc), which is the only way to remove framework metadata — [sf-enum], [sf-state], [sf-life]

### Inferences
- Wolverine has a registry and CritterWatch. Operator verbs seen across the three that are worth checking for parity: where is actor X; list active actors of a type on a node; force-evict by idle age; deactivate one actor; per-method latency/error profile by actor type; view an actor's state; list/cancel an actor's reminders; delete an actor and all its metadata.

### Gaps
- Service Fabric Explorer's actor views and `DeleteActorAsync` signature were not fetched directly (unverified; referenced through links on the lifecycle and state pages).

## 13. Known weaknesses and common complaints

### Takeaway
Each framework's documented caveats are specific enough to keep the comparison fair: Orleans trades strict single activation and delivery guarantees for availability, Dapr pays a sidecar hop and couples everything to one state store and the Scheduler, and Service Fabric Reliable Actors is maintained but static.

### Cited Findings
**Orleans**
- Duplicate activations were possible for years; the 2016 issue was closed only on 11 Oct 2026, and the fix is flagged experimental (`ORLEANSEXP003`) — [o-2428]
- At-most-once calls with caller-side retry; no storage retry by default; a failed write doesn't deactivate the grain in classic persistence — [o-bp]
- Reminders are coarse, skip missed ticks, and had several correctness fixes in 2026 — [o-tr], [o-rel]
- Deadlocks resolve only by a 30 s timeout unless the developer opts into reentrancy — [o-sched], [o-rt]
- Poor fit per docs: global coordination, long-running operations (batch jobs), shared memory, a small number of large multithreaded entities; avoid chatty grains and bottleneck grains (single coordinator/registry/monitor) — [o-bp]
- Existing activations are not rebalanced on scale-out; repartitioner and rebalancer are experimental — [o-bp], [o-place]
- Observers and broadcast channels are unreliable by design; heterogeneous silos don't notify clients — [o-obs], [o-bc], [o-het]
- Azure Table grain state limit 64 KB per cell — [o-bp]
- Orleans.Durable is alpha, net11.0 only, persisted formats may change, no authorization — [od], [od-tasks]

**Dapr**
- Every actor call crosses two sidecars (~1.4 ms p90, ~2.1 ms p99 added) and placement is random by default — [d-perf], [d-feat]
- One state store for all actors, must be transactional — [d-ov]
- Before 1.19 a moved actor's timers kept firing on the old host (double execution) — [d-tr]
- Scheduler: embedded etcd grew to gigabytes before 1.19; scaling replicas loses data unless etcd is external; switching HA mode requires deleting the data directory — [d-sch]
- Workflows: not for latency-sensitive work; no concurrency limits; unbounded storage growth without purge — [d-wf]
- Drain on rebalance defaults to 2 s and depends on container shutdown order — [d-cfg]
- State TTL is a preview feature and SDK caches ignore expiry — [d-api]

**Service Fabric**
- Still shipping: 11.4 (Mar 2026), 11.5 (May), 11.6 (Jul), 11.7 (Aug), 11.8 (Sep 2026); the what's-new page lists runtime releases and Key Value Store fixes but no Reliable Actors features in 2023-2026; last programming-model item is .NET 8.0 support (June 2024) — [sf-new]
- Whole named-state value is serialized and replicated on any change; actor metadata accumulates until actors are deleted; partition count is set in the manifest — [sf-state], [sf-plat]
- Timers don't keep an actor alive and can't be updated — [sf-life], [sf-tr]

### Inferences
- Honest scorecard for Wolverine's docs: Wolverine is ahead on delivery guarantees (durable inbox/outbox vs at-most-once), reminder durability (stored occurrences), store retries/error policies, and broker-backed streams. It is behind on low-latency request/reply with interleaving control, per-actor placement and migration, memory-pressure shedding, cancellation, versioned routing, and a multi-node test cluster.
- Service Fabric Reliable Actors is in maintenance; it is useful as a design reference (granular named state, Volatile replication, default call-chain reentrancy) rather than a competitor.

### Gaps
- No community-sourced complaints (forum threads, blog posts) were gathered; the above is from official docs and release notes. Storage cost complaints specifically were not found.
- No fetched source states a retirement or end-of-life plan for Service Fabric or Reliable Actors.

## 14. What is new in Orleans in 2026

### Takeaway
2026 was a hardening year for the core (directory, membership, reminders, cancellation) and the start of Orleans.Durable as a prerelease add-on for net11.0.

### Cited Findings
- v10.2.1 (24 Jun), v10.2.2 (21 Jul): placement hints, long-due-time reminder fix, silo fencing, shutdown faults outstanding callbacks — [o-rel]
- v10.3.0 (27 Aug): durable rolling-upgrade directory handoffs and "stronger single-activation guarantees"; membership liveness checks, adaptive probe timeouts, local-stall detection; reminder delivery/reconciliation; Kinesis, SQS FIFO, grain-backed stream checkpointing; Azure Table and Redis journal providers; DynamoDB transactional storage; Durable Jobs retry semantics hardened; Orleans 10 migration guides — [o-rel]
- v10.4.0 (3 Oct): Durable Jobs / Journaling preview "10.4.0-alpha.1" with controlled provider migration, S3 Express One Zone journal storage, named journal providers; latency histogram; directory recovery deactivates duplicates; idle migrated activations collected; trailing cancellation tokens; per-subscription stream start positions — [o-rel]
- v10.4.1 (28 Oct): directory partition boundaries preserved across upgrade; queued requests carry over with migrating activations; read-only scheduling isolation; timer coalescing; management `DeactivateGrain`; dashboard fixes — [o-rel]
- v10.4.2 (30 Oct, Latest): Azure membership tolerates legacy writers during rolling upgrades — [o-rel]
- Orleans.Durable: `AddJournaling()`, `AddDurableJobs()`, `AddMessaging()`, `AddDurableTasks()`; packages `Microsoft.Orleans.Durable`, `.Abstractions`, `.AzureStorage`, `.S3`, `.Redis`; `net11.0` — [od]
- Orleans 10 features documented as preview/experimental: Dashboard (preview), activation rebalancer (`ORLEANSEXP002`), repartitioner (`ORLEANSEXP001`), distributed grain directory (`ORLEANSEXP003`) — [o-dash], [o-place], [o-2428]

### Inferences
- Microsoft's direction (journaled state + inbox/outbox + durable jobs + durable tasks inside the actor) converges on what Wolverine actors already are: a durable message-driven saga held in memory. The differentiators left on Orleans' side are the in-memory call path and placement; on Wolverine's side, shipped (not alpha) durability, relational/Marten storage and real brokers.
- Priority list for Wolverine implied by this research, highest value first: (1) read-only/query handlers + reply path + timeout + cancel-on-timeout; (2) cycle detection or call-chain reentrancy for actor-to-actor `InvokeAsync`; (3) configurable state write policy (write-behind / explicit) with mandatory evict-on-failed-save; (4) memory-pressure shedding; (5) co-location key and node-metadata filters for slot ownership; (6) broadcast to active actors and expiring observers; (7) reminder options (repeat count, TTL, failure policy, missed-tick policy); (8) multi-node in-process test cluster; (9) version-aware slot ownership for rolling deploys.

### Gaps
- No public roadmap document for Orleans 11 / a GA date for Orleans.Durable was found.
- Release dates on the releases page show day and month only; the year 2026 is inferred from the page footer and the 11 Oct 2026 issue comment.
