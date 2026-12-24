# Wolverine actors: shipped baseline (WolverineFx.Actors, 7.4.1)

Scope and method: read from `origin/main` at `342e0240a` (2026-12-22, "Merge pull request #6905 ... wolverine-7.4.1-release";
`Directory.Build.props:35` says `<Version>7.4.1</Version>`). The local working tree is on another branch and is behind for
several actor files, so everything below was read with `git show origin/main:<path>`. All paths are relative to the
repository root `/Users/jeremymiller/code/wolverine`. Line numbers for `docs/guide/durability/actors.md` are the file's own
line numbers. No builds or tests were run. Anything marked (inferred) was not read directly.

## 1. Programming model, identity, placement and message delivery

### Takeaway
A Wolverine actor is a saga (`Actor : Saga`, or `EventSourcedActor : EventSourcedSaga`) kept in memory on the one node that
owns its slot; identity is `actor://{name}[/{tenant}]/{id}`, the slot is a pure hash of that identity over a global
partitioned topology, and a slot is owned by that topology's exclusive listener agent. There is no per-actor placement,
no actor reference type and no direct in-memory call path: everything is a routed, durable message.

### Cited Findings
- `Actor` derives from `Saga` and uses the same `Start`, `Handle`, `NotFound`, `MarkCompleted()` conventions; `EventSourcedActor` derives from `EventSourcedSaga` — `src/Wolverine.Actors/Actor.cs:7-19, 54-60`; `docs/guide/durability/actors.md:3-6`.
- "Activate on first message" is a `StartOrHandle` method; `Start` is for an actor only one particular message may create — `docs/guide/durability/actors.md:204-234`; tested in `src/Testing/ActorTests/start_or_handle_actors_6344.cs`.
- Actors handle `Fault<T>` / `Compensate(T, ...)` like sagas, and ask for the fault of every `T` they send even without `PublishFaultEvents()` — `docs/guide/durability/actors.md:199-202`.
- Ships as a separate package `WolverineFx.Actors`; opt-in through `opts.UseActors(...)`. An actor type found without `UseActors()` fails startup — `docs/guide/durability/actors.md:26-39, 97-98`; `src/Wolverine/Actors/ActorSeams.cs:204`.
- Refused in `MediatorOnly`, `Serverless` and `ServerlessWithOutbox` durability modes — `docs/guide/durability/actors.md:99-100`; `src/Wolverine.Actors/ActorRuntime.cs:104`.
- The actor topology must be durable and cannot use `ProcessInParallelWithNativeAcks()` — `src/Wolverine.Actors/ActorOptions.cs:231-247`.
- Identity: `actor://{name}/{id}` or `actor://{name}/{tenant}/{id}`; `{name}` is the stable alias from `[Actor("...")]` (default: type name lower-cased); maximum identity length 500 characters, because it can be a message's `GroupId`, stored in a 500 character column — `src/Wolverine/Actors/ActorIdentity.cs:9-22`; `src/Wolverine.Actors/ActorAttribute.cs:3-23`.
- Alias rules: letters, digits, `-` and `.`, must start with a letter; two actor types may not share an alias — `src/Wolverine.Actors/ActorType.cs:35`; `src/Wolverine.Actors/ActorRuntime.cs:164`.
- Placement: slot = `PlacementHash(placementKey) % slotCount`, the same hash global partitioning applies to a `GroupId`; the registry stores the hash so a slot finds its actors with `hash % slot_count = slot` — `src/Wolverine/Actors/ActorIdentity.cs:94-107`; `src/Wolverine.Actors/ActorOptions.cs:273-276`.
- Default placement key is the whole identity (a tenant's actors spread over the cluster). `[Actor("x", TenantPlacement = true)]` puts all of one tenant's actors of that type in one slot — `docs/guide/durability/actors.md:241-243`; `src/Wolverine.Actors/ActorAttribute.cs:25-30`.
- Slot ownership is global partitioning's: the node whose exclusive listener holds the slot's sharded endpoint owns the slot, and the slot's companion local queue runs the mailboxes — `src/Wolverine.Actors/ActorSlot.cs:8-12`.
- A slot's agent Uri is `wolverine-listener://{transport}/{slot endpoint name}`; a slot can be pinned to a node or paused like any agent, which affects every actor in it — `docs/guide/durability/actors.md:254-274`.
- "You can't pin one actor to one node, and that's on purpose": every sender computes the slot from the identity without a lookup, so there is nowhere to record a per-actor location — `docs/guide/durability/actors.md:248-252`.
- An actor type can get slots of its own with `ForActor<T>(x => x.GlobalPartitioned(...))` and its own `MaxConcurrentActorsPerSlot` — `src/Wolverine.Actors/ActorOptions.cs:149-183`.
- Routing: `ActorRouteSource` is a terminating (non-additive) route source; `ActorMessageRoute` works out the id from the message (or `DeliveryOptions.SagaId`), stamps the identity in the `EnvelopeConstants.ActorIdKey` header (`Envelope.ActorId`), sets `GroupId` to the placement key, and refuses a caller-supplied `GroupId` that disagrees — `src/Wolverine.Actors/ActorRouting.cs:10-13, 35, 46-99`.
- Local shortcut: a message for an actor in a slot this node owns (including every self-send) goes straight to the slot's local companion queue and never leaves the node; only a message for a slot owned by another node travels through the transport — `docs/guide/durability/actors.md:85-88`; `src/Wolverine.Actors/ActorRouting.cs:22-24`.
- A starting message that carries no actor id is sent to an arbitrary slot, and that slot never keeps the new actor in memory; later messages carry the id and go to the real slot — `src/Wolverine.Actors/ActorRouting.cs:73-76`; `src/Wolverine.Actors/ActorExecution.cs:106-108`.
- A message type handled by an actor cannot be handled by anything else (startup error) — `src/Wolverine.Actors/ActorRuntime.cs:139`; `docs/guide/durability/actors.md:1161`.
- An actor type that declares `IdNotProvided()` is refused: a message for an actor must say which actor it is for — `src/Wolverine.Actors/ActorRuntime.cs:182`.
- Slot transports available (any global partitioned topology): `UseShardedPostgresqlQueues`, `UseShardedSqlServerQueues`, `UseShardedSqliteQueues`, `UseShardedRabbitQueues`, `UseShardedAmazonSqsQueues`, `UseShardedAzureServiceBusQueues`, `UseShardedKafkaTopics`, `UseShardedNatsSubjects`, `UseShardedPulsarTopics`, `UseShardedRedisStreams`, `UseShardedPubsubTopics` — `git grep "public static GlobalPartitionedMessageTopology UseSharded" origin/main -- src`; `docs/guide/durability/actors.md:80-83`.
- Fisher (SQLite) actors run on a single node in `DurabilityMode.Solo`, because a SQLite file has one writer — `docs/guide/durability/actors.md:117-119`.

### Inferences
- There is no actor reference or proxy type (no counterpart to `IGrainFactory.GetGrain<T>()`, `IActorRef` or a typed client); a sender needs only the message type and the id inside it (inferred from the routing code and the absence of any such type in `src/Wolverine.Actors`).
- The slot count is fixed by configuration, and changing it changes `hash % slotCount` for existing actors (inferred from `ActorIdentity.SlotFor`; I did not find documentation of a re-slotting procedure).
- Cluster membership, failure detection and rebalancing are whatever Wolverine's agent assignment and leader election provide; the actor package adds nothing of its own there (inferred from `ActorSlot.cs:8-12` and `docs/introduction/from-orleans-and-akka.md:13-18`).

### Gaps
- I did not read `GlobalPartitionedMessageTopology` itself, so the exact handover protocol of the exclusive listener (GH-4776/4777) is taken from issue #6279's closing comment, not from code.
- How quickly a dead node's slots are reassigned (failover time) is not stated in the actor docs or code I read.

## 2. The mailbox and its limits

### Takeaway
Each actor has its own strictly ordered, single-threaded mailbox inside its slot's execution block; a per-slot semaphore
caps how many different actors run at once (default 50) and a fairness quantum of 16 messages stops one busy actor from
starving others. There are no priorities, no per-actor inbox bound, no read-only or interleaved handlers, no reentrancy,
and `InvokeAsync()` bypasses the mailbox entirely.

### Cited Findings
- `ActorMailboxBlock` replaces global partitioning's fixed lanes: every actor gets a mailbox keyed by `Envelope.ActorId`, each mailbox runs strictly in order, different actors run independently — `src/Wolverine.Actors/ActorMailboxBlock.cs:7-13`.
- Per-slot cap: a `SemaphoreSlim(maxConcurrentActors)` gates mailbox runs; default `MaxConcurrentActorsPerSlot` is 50 — `src/Wolverine.Actors/ActorMailboxBlock.cs:41, 103`; `src/Wolverine.Actors/ActorOptions.cs:23-28`.
- Fairness: an actor processes at most 16 messages before giving its place under the cap back (`Fairness = 16`) — `src/Wolverine.Actors/ActorMailboxBlock.cs:15-17, 107, 155-171`.
- The per-actor mailbox is an in-memory `Queue<(Envelope, long EnqueuedAt)>` with no capacity limit of its own; `Post` never blocks. The `boundedCapacity` argument is applied only to the block for messages with no actor id — `src/Wolverine.Actors/ActorSlot.cs:275`; `src/Wolverine.Actors/ActorMailboxBlock.cs:43-45, 60-93`.
- A message with no actor id on an actor slot still runs, one at a time, and never waits behind an actor's mailbox — `src/Wolverine.Actors/ActorMailboxBlock.cs:43-45`.
- Back pressure is per slot, not per actor: a paused actor's held messages "count toward its slot's buffering limits like any other messages, so a flood of messages to a paused actor eventually applies back pressure to its whole slot" — `docs/guide/durability/actors.md:479-481`.
- Pausing one actor: mailbox not dispatched, messages held in order, a running message or step is not interrupted, reminders wait and fire once on resume, the actor is not passivated, the pause is on the registry row and survives handover/restart; on handover the held messages go back to the inbox unacknowledged — `docs/guide/durability/actors.md:449-475`; `src/Wolverine.Actors/ActorMailboxBlock.cs:226-232`.
- Controls that go through the mailbox (`StopAsync`, `PassivateAsync`, reminder controls) wait behind a pause — `docs/guide/durability/actors.md:482-483`.
- An actor type can opt out of pausing with `[Actor(..., Pausable = false)]` — `src/Wolverine.Actors/ActorAttribute.cs:32-36`.
- `InvokeAsync()` on an actor's message "runs right there and then, outside the actor's mailbox"; the docs say to send instead — `docs/guide/durability/actors.md:306-309`.
- Request/reply between actors with `InvokeAsync()` "can deadlock when the two actors share a slot or the calls form a cycle" — `docs/guide/durability/actors.md:1158-1159`.
- A generated Wolverine gRPC service forwards with `InvokeAsync<T>()`, so overlapping calls to one actor run side by side, fail the version check and return `Aborted` — `docs/guide/durability/actors.md:311-317`.
- "There are no read-only handlers that run beside an actor's mailbox" — `docs/guide/durability/actors.md:1160`.
- Handlers run with `CancellationToken.None` from the mailbox runner (cancellation reaches a handler through `ActorStep` or an explicit timeout) — `src/Wolverine.Actors/ActorMailboxBlock.cs:120`; `src/Wolverine.Actors/ActorSlot.cs:328-329`.
- Mailbox metrics: `wolverine.actors.mailbox.depth` (gauge, per topology and slot) and `wolverine.actors.mailbox.wait` (histogram, per alias) — `docs/guide/durability/actors.md:1141-1142`.
- The pre-implementation checklist marked whole-actor reentrancy as "No obvious mapping; avoid" — `ACTOR-FEATURE-CHECKLIST-2026-12-07.md:60` (design research that predates the code; the code has no reentrancy).

### Inferences
- No message priorities, no stashing/`Become`, no per-message-type interleave: a grep of `src/Wolverine.Actors` and `src/Wolverine/Actors` for priority, reentrancy, interleave or read-only handler concepts found nothing (inferred from absence).
- Because each actor's queue is unbounded and the only limit is the slot's buffering limit, one hot actor can consume its whole slot's buffer and back-pressure every other actor in the slot (inferred from `ActorSlot.cs:275` plus `actors.md:479-481`; the docs state this only for a paused actor).
- Request/reply to an actor that goes through the mailbox would be an ordinary Wolverine request/reply over messaging (inferred; the docs only say request/reply "goes through a handler and the database", `docs/introduction/from-orleans-and-akka.md:267-268`).

### Gaps
- I did not read the durable receiver's buffering-limit code, so the exact numbers at which a slot's listener pauses and resumes are not confirmed.
- No documented guidance or measurement of how many actors a slot or node can hold in memory.

## 3. State, storage and the fence

### Takeaway
State is written on every message, in the same transaction as outgoing messages and reminder changes; the in-memory copy
only saves the load. The saga store's optimistic concurrency check is the single fence against two live copies. There is
no write-behind, no skip-unchanged-save, no volatile state mode, no activation or deactivation hooks, and no in-memory
timers. RavenDB and CosmosDB cannot store actors.

### Cited Findings
- "The state is still saved on every message, so the database always has the latest state"; the first message loads the actor, later messages run against the copy in memory — `docs/guide/durability/actors.md:289-291`.
- The optimistic concurrency check is the only fence; an actor type whose storage has none is refused at startup — `src/Wolverine/Persistence/Sagas/IActorPersistenceSupport.cs:7-13`; `docs/guide/durability/actors.md:293-300`.
- Storage providers that implement `IActorPersistenceSupport`: lightweight saga tables (`LightweightSagaPersistenceFrameProvider`), Marten, Polecat, Fisher, EF Core — `git grep IActorPersistenceSupport origin/main -- src` (`src/Wolverine/Persistence/Sagas/LightweightSagaPersistenceFrameProvider.cs:11`, `src/Persistence/Wolverine.Marten/Persistence/Sagas/MartenPersistenceFrameProvider.cs:28`, `src/Persistence/Wolverine.Polecat/Persistence/Sagas/PolecatPersistenceFrameProvider.cs:22`, `src/Persistence/Wolverine.Fisher/Persistence/Sagas/FisherPersistenceFrameProvider.cs:22`, `src/Persistence/Wolverine.EntityFrameworkCore/Codegen/EFCorePersistenceFrameProvider.cs:49`).
- "A provider that does not implement this interface cannot store actors, and an actor type it would store is refused at startup" — `src/Wolverine/Persistence/Sagas/IActorPersistenceSupport.cs:11-12`. No RavenDB or CosmosDB type implements it (same grep; no actor code under `src/Persistence/Wolverine.RavenDb` or `src/Persistence/Wolverine.CosmosDb`).
- The registry and reminder tables (`wolverine_actors`, `wolverine_actor_reminders`) exist for PostgreSQL, SQL Server and SQLite only — `docs/guide/durability/actors.md:103-104`; `src/Persistence/Wolverine.Postgresql/Schema/ActorTables.cs`, `src/Persistence/Wolverine.SqlServer/Schema/ActorTables.cs`, `src/Persistence/Wolverine.Sqlite/Schema/ActorTables.cs`; one store implementation, `src/Persistence/Wolverine.RDBMS/Actors/RdbmsActorStore.cs:13`.
- Per-provider fence: lightweight tables always check the saga version; Marten/Polecat/Fisher document actors must implement `JasperFx.IRevisioned`; EF Core actors need a concurrency token mapped on a real property (a shadow property such as Npgsql `xmin` does not work); event-sourced actors use the stream version — `docs/guide/durability/actors.md:296-300, 985-987`.
- Eviction on any failure: the in-memory instance is taken out at the start of each message and only handed back after success — `src/Wolverine.Actors/ActorSlot.cs:266-271, 624-628`; `docs/guide/durability/actors.md:302-304`.
- On a version-check failure caused by an outside change, the stale copy is dropped and the message is retried once against a fresh load — `docs/guide/durability/actors.md:303-304`.
- Handover: the old owner stops taking messages, waits for running messages up to `DurabilitySettings.DrainTimeout`, forgets every actor in the slot, then releases it. A handler that outlives the drain fails the version check on save and its message is retried against the new owner's state — `docs/guide/durability/actors.md:319-325`; `src/Wolverine.Actors/ActorSlot.cs:119-149`.
- A generation counter on the slot stops an activation from an earlier ownership feeding an instance into a later one — `src/Wolverine.Actors/ActorSlot.cs:42-46, 690-691`.
- Eager load: when a slot starts on a node, its registered actors are loaded in the background in batches (`LoadBatchSize` 100); a message for an actor not yet loaded loads it — `src/Wolverine.Actors/ActorSlotOwnership.cs:7-11, 26`; `src/Wolverine.Actors/ActorOptions.cs:113-116`.
- Event-sourced actors are not eagerly loaded; their first message after a slot start loads them — `src/Wolverine.Actors/ActorSlotOwnership.cs:157-158`; `docs/guide/durability/actors.md:628-630`.
- Event-sourced write cache: the slot's copy is served to `FetchForWriting` through the event store's `IAggregateWriteCache` (shared by Marten, Polecat, Fisher), so the fetch reads only the stream version, not the snapshot; the store hands the copy back fast-forwarded after a successful commit — `src/Wolverine/Actors/ActorAggregateWriteCache.cs:7-21`; `docs/guide/durability/actors.md:622-630`.
- EF Core actors: state, the handler's other `DbContext` changes, outbox messages and reminder changes commit in the `DbContext`'s transaction; an event-sourced actor cannot be stored through EF Core — `docs/guide/durability/actors.md:906-911, 1043`.
- Reminder changes commit in the actor's transaction except where that transaction cannot reach the reminder table (a tenant database session, a `DbContext` in an ancillary store or tenant database, `TransactionMiddlewareMode.Lightweight`), where they are written right after the commit — `docs/guide/durability/actors.md:113-115, 1039-1042`.
- Decided 2026-12-07 and still true: "state saved on every message for now"; write-behind and skip-unchanged-save were recorded as "Not now" — epic issue [#5599](https://github.com/JasperFx/wolverine/issues/5599) body; the checklist marks Akka's `Persist` vs `PersistAsync` as "Skip" — `ACTOR-FEATURE-CHECKLIST-2026-12-07.md:78`.
- The docs concede the cost: "What you give up is raw speed for chatty, low latency work"; "If you need many thousands of messages a second for a single key, or request/reply to an object already sitting in memory, an actor framework is the better fit" — `docs/introduction/from-orleans-and-akka.md:38-41, 221-225`.
- Purging a tenant leaves the actors' state in the tenant's storage; it is "not a tombstone" — `docs/guide/durability/actors.md:499-501`.

### Inferences
- No lifecycle hooks: a grep of `src/Wolverine.Actors` and `src/Wolverine/Actors` for `OnActivate`, `OnDeactivate`, `OnPassivate` or a timer registration API returned nothing, so an actor cannot run code on activation, passivation or handover (inferred from absence). The nearest thing is a `Start`/`StartOrHandle` method, which runs on creation, not on each activation.
- No volatile state: the base classes keep only a private reminder-request field outside the persisted state (`Actor.cs:21-22`). Any other non-serialized field an application adds would be lost on every failure, passivation and handover, and nothing documents that as a supported pattern (inferred).
- MySQL and Oracle message stores have no actor tables, so actors cannot run with those as the main message store (inferred: no `ActorTables` file and no actor code under those providers; not stated in the docs).
- A plain lightweight-saga actor on SQLite without Fisher is plausibly supported (the SQLite `ActorTables` exists) but I found no test of it (inferred).

### Gaps
- No measurement of the saving from skipping the load, or of per-message latency, exists in the repository (see section 8).
- Whether RavenDB/CosmosDB support is planned: no open issue found.

## 4. Reminders, registry, declared actors, passivation, long-running steps, HTTP status

### Takeaway
Reminders are durable rows in `wolverine_actor_reminders`, loaded into the owning slot's memory and fired into the
actor's mailbox at 1 second resolution, with one catch-up firing for any number of missed occurrences. `IActorRegistry`
is a broad operator API. Passivation is idle-timeout only and off by default. Long-running work is either stepped
self-sends or one `ActorStep` handler with out-of-band cancel and progress.

### Cited Findings
- Reminder kinds: one-time (`dueAt`), interval (optional `firstDue`), cron; scheduling under an existing name replaces it; `CancelReminder(name)` — `src/Wolverine.Actors/Actor.cs:24-49`.
- Declared reminders: `[ActorReminder(name, messageType, IntervalSeconds=... | Cron=...)]` on the type; rows are written only when an actor is created, so cancelling a declared reminder turns it off for that actor for good; the declared message type needs a public parameterless constructor and must be one the actor handles — `docs/guide/durability/actors.md:516-520, 558-560`; `src/Wolverine.Actors/ActorType.cs:126-140`.
- Reminders fire from the owning slot's memory into the actor's mailbox, so they put no load on the scheduled-message poller and always fire on the actor's node — `src/Wolverine.Actors/ActorSlotReminders.cs:8-12`.
- A reminder's envelope never touches the inbox; a failed reminder message is redelivered after `ReminderRetryDelay` (default 30 s) — `src/Wolverine.Actors/ActorMailboxBlock.cs:175-192`; `src/Wolverine.Actors/ActorOptions.cs:124-127`.
- Resolution: `ReminderPollingTime`, default 1 second, "which is also the resolution of a reminder" — `src/Wolverine.Actors/ActorOptions.cs:118-122`.
- Missed-occurrence policy: fires once when the slot starts again, not once per missed occurrence; same for a paused actor on resume. This is the only policy; there is no catch-up or skip option — `docs/guide/durability/actors.md:562-563, 456-457`; `src/Wolverine.Actors/ActorSlotOwnership.cs:222-225`.
- Reminders follow the registered `TimeProvider` (GH-6410); the poll itself runs on real time — `docs/guide/durability/actors.md:570-577, 605-606`; `src/Wolverine.Actors/ActorSlotOwnership.cs:206-207`.
- `[Schedules(typeof(X), Reminder = "name")]` on a handler is a diagnostic declaration of a runtime reminder for `saga-flow`, `describe-event-model` and CritterWatch — `docs/guide/durability/actors.md:522-528`.
- "No timers that live only in memory for now" — epic [#5599](https://github.com/JasperFx/wolverine/issues/5599) decisions; no timer API exists in `src/Wolverine.Actors`.
- `IActorRegistry` surface: `StartAsync`, `FindAsync`, `QueryAsync`, `QuerySnapshotsAsync`, `CountAsync`, `CountBySlotAsync`, `CountByNodeAsync`, `StopAsync`, `PassivateAsync`, `PurgeTenantAsync`, `RemindersAsync`, `CancelStepAsync`, `ProgressOf`, `ProgressAsync`, `CancelReminderAsync`, `RescheduleReminderAsync`, `FireReminderNowAsync`, `PauseAsync`, `ResumeAsync` — `src/Wolverine.Actors/IActorRegistry.cs` (interface members).
- Controls return `ActorControlResult` with `Accepted`, `NotFound`, `AlreadyCompleted`, `UnknownActorType` or `Refused`; `StopAsync` puts a stop message in the actor's own mailbox — `docs/guide/durability/actors.md:354-356`.
- `ActorQuery` filters: `Alias`, `TenantId`, `Status`, `IdPrefix`; ordering by Uri or last activity; paging with `TotalCount` — `src/Wolverine/Actors/IActorStore.cs:78-99, 106-115`. No query over actor state through the registry (state is queried in its own storage).
- `ActorStatus`: `Active`, `Passivated`, `Completed`, `Paused` — `src/Wolverine/Actors/IActorStore.cs:6-27`.
- `OwningNodeNumber` is null when the slot is unassigned and "outside of `Balanced` mode" — `docs/guide/durability/actors.md:276-278`.
- Cross-node controls (`PauseAsync`, `ResumeAsync`, `PurgeTenantAsync`, `CancelStepAsync`, `ProgressAsync`) ask the other nodes; a node that does not answer within ten seconds is reported or logged, and the call still answers — `docs/guide/durability/actors.md:462-471, 496-498, 737-742`.
- Registry row is written right after an actor's first successful message — `docs/guide/durability/actors.md:329-331`.
- Declared well-known actors: `actors.Declare(startMessage)`; the row is inserted only if absent and only the inserting node sends the message; a declared actor keeps a `Completed` row forever so it never runs again — `src/Wolverine.Actors/ActorOptions.cs:91-103`; `docs/guide/durability/actors.md:1047-1052`.
- Passivation: "By default every registered actor stays in memory"; `IdleTimeout` per actor type is the only automatic trigger, checked every `PassivationPollingTime` (30 s); a passivated actor stays registered and its reminders keep firing; `PassivateAsync` is the manual trigger. Metric tag `wolverine.actor.passivation.reason` has exactly two values, `idle` or `requested` — `docs/guide/durability/actors.md:488-490, 1062, 1138`; `src/Wolverine.Actors/ActorOptions.cs:185-190`.
- Completed actors: the registry row is deleted unless `KeepCompletedFor` or saga retention says otherwise; each slot purges its own expired rows — `docs/guide/durability/actors.md:1047-1052`.
- Long-running work, two forms: stepped (one chunk per message, self-send the next step, cursor in the same transaction) and a long-running step (a handler that takes `ActorStep`) — `docs/guide/durability/actors.md:634-702`.
- `ActorStep` API: `Report(processed, total, step, message)`, `Skip`, `Fail`, `Count(name, by)`, `ExpectProgressWithin(window)`, `Cancellation`, `IsCancellationRequested`, `Progress` — `src/Wolverine.Actors/ActorStep.cs:97-154`.
- `ActorProgress.Transition`: `Started`, `Progressed`, `Completed`, `Failed`, `Cancelled`, `Interrupted`; observers (`IActorProgressObserver`) get at most one progress report per 500 ms, with start and end always published — `docs/guide/durability/actors.md:745-762`.
- A step is exempt from `DefaultExecutionTimeout`; it ends early only by `CancelStepAsync` (Cancelled), application stop or slot handover after the drain gave up (Interrupted: nothing commits, the message reruns on the next owner without counting an attempt), or an explicit `[MessageTimeout]` (Failed with `TimeoutException`) — `docs/guide/durability/actors.md:840-860, 878-889`.
- An interrupted step's actor state rolls back with the message, so the step's checkpoints must live outside the actor's state — `docs/guide/durability/actors.md:888-889`.
- While a long step runs, the actor's mailbox is blocked: `StopAsync()` and `PassivateAsync()` "wait until the step is over" — `docs/guide/durability/actors.md:854-855`.
- `ExpectProgressWithin` states an expectation only; nothing in Wolverine acts on a stuck step ("tools like CritterWatch decide what to do") — `docs/guide/durability/actors.md:796-799, 872-873`.
- HTTP: an endpoint returning `AcceptedOperation<TActor>` answers 202 with a `Location` to a generated status endpoint that reports `Running`, `Completed` or `Failed` from `ActorProgress`, or the actor's own `IOperationStatus<TResult>` (7.1) — `docs/guide/durability/actors.md:807-818`; tested in `src/Testing/ActorTests/Marten/actor_operation_status_6284.cs`.

### Inferences
- No memory-pressure, LRU or max-loaded-actors limit exists: the only passivation reasons in code and metrics are `idle` and `requested`, and a grep for LRU/memory-pressure/max-loaded options found nothing (inferred from absence). With the default (no `IdleTimeout`) every registered actor of a slot is held in memory by its owner.
- Sub-second timers, or high-frequency ticks, are a poor fit: every reminder firing is a full message with a state save, at 1 second polling resolution (inferred from the cited mechanics).
- Idle passivation does not flush anything, because state is already saved on every message (inferred).

### Gaps
- I did not read `IActorRegistry.cs` beyond the interface, so the behaviour of `StartAsync` when the actor already exists is not confirmed.
- Documentation conflict: `docs/guide/durability/actors.md:608-609` says idle passivation, purging completed actors and registry timestamps "stay on the real clock", but code comments for GH-6821 say idle passivation and the completed purge judge time on the application's clock, which also stamps `LastActivity` (`src/Wolverine.Actors/ActorSlotOwnership.cs:269-270`, `src/Wolverine.Actors/ActorSlot.cs:192-196`), and a test named `actor_housekeeping_follows_the_application_clock_6821.cs` exists. The docs line looks stale; not verified by running anything.

## 5. Observability, tooling and testing support

### Takeaway
Actors publish eleven instruments on the `Wolverine` meter, tag handling spans with the actor id and alias, describe
themselves through `ActorDescriptor` in the service capabilities, and are drawn by `saga-flow`. Testing support is the
ordinary tracked-session and `TimeProvider` machinery plus reminder playback; there is no actor-specific test kit.

### Cited Findings
- Instruments: `wolverine.actors.loaded`, `.activations`, `.passivations`, `.completions`, `.load_failures`, `.mailbox.depth`, `.mailbox.wait`, `.reminders.fired`, `.reminders.lateness`, `.steps.running`, `.steps.ended` — `docs/guide/durability/actors.md:1134-1146`; `src/Wolverine.Actors/ActorMetrics.cs`.
- The actor id and tenant are never metric tags (unbounded cardinality); the handling span carries `wolverine.actor.id` and `wolverine.actor.alias`; message execution/succeeded/failed/dead-letter instruments get `wolverine.actor.alias` — `docs/guide/durability/actors.md:1148-1154`.
- `SagaDescriptor.Actor` is an `ActorDescriptor`: `Alias`, `TenantPlacement`, `IsEventSourced`, `Pausable`, `IdleTimeout`, `KeepCompletedFor`, `ExpectProgressWithin`, `Topology` (name, slot count, own slots, cap, slot endpoints and agents), `Reminders`, `StepMessages`, `Declared`; filled in only for a started host; serializes to JSON for an out-of-process console — `docs/guide/durability/actors.md:1073-1126`; `src/Wolverine/Configuration/Capabilities/ActorDescriptor.cs`.
- CritterWatch hooks in this repository are the contracts it reads: `IActorRegistry` queries and counts, `ActorDescriptor`, `ActorProgress` and `IActorProgressObserver` — `src/Wolverine/Configuration/Capabilities/ActorDescriptor.cs:7`; `src/Wolverine/Actors/ActorProgress.cs:8`; `docs/guide/durability/actors.md:1074-1075`.
- `dotnet run -- saga-flow <Actor>` draws `[ActorReminder]` reminders and `[Schedules(..., Reminder=)]` declarations; undeclared runtime reminders are not drawn — `docs/guide/durability/actors.md:522-528`.
- Startup validation raises `InvalidActorException` naming the type and the broken rule, with its own error reference page — `docs/errors/invalid-actor-exception.md`; `src/Wolverine/Actors/ActorSeams.cs:38-48`.
- Testing: a tracked session can play reminders with `PlayScheduledMessagesAsync(advanceBy:)`; a registered `FakeTimeProvider` drives reminder due times — `docs/guide/durability/actors.md:605-608`; `docs/guide/testing.md:1185-1190`.
- `IHost.ResetResourceState()` also drops the actors and reminders a node holds in memory (since 7.4) — `docs/guide/durability/actors.md:611-614`; `src/Wolverine/Actors/ActorSeams.cs:111-117`.
- Bobcat: `WolverineSpec` time passing plays actor reminders and `ResetAsync` forgets them — `src/Bobcat/Wolverine.Bobcat.Tests/time_passing_plays_actor_reminders_6900.cs`, `src/Bobcat/Wolverine.Bobcat.Tests/reset_forgets_actor_reminders_6901.cs`.

### Inferences
- An actor is a plain class with plain handler methods, so unit-testing a handler is calling a method on an instance, as for any saga (inferred); there is no in-memory actor host or test double for `IActorRegistry` in the package.
- There is no per-actor event log, mailbox inspection or message-history view in this repository beyond saga message history; whatever CritterWatch shows is outside this repo (inferred; CritterWatch source not read).
- No actor-specific logging categories or health checks were found (inferred from not finding any; not searched exhaustively).

### Gaps
- CritterWatch's actual actor screens and commands are in another repository and were not examined.
- I did not read `ActorMetrics.cs` line by line; the instrument list is from the docs table.

## 6. Stated limits, open issues and explicit decisions against

### Takeaway
The docs list six "don't do" items for actors and three "not here" use cases, and the 2026-12-07 design decisions
explicitly rejected per-actor pinning, in-memory timers, write-behind and a separate jobs model. Only one actor issue is
open (#5631).

### Cited Findings
- "What Actors Don't Do (Yet)" (`docs/guide/durability/actors.md:1156-1164`): (1) request/reply between actors with `InvokeAsync()` can deadlock when they share a slot or the calls form a cycle; (2) no read-only handlers beside an actor's mailbox; (3) a message type handled by an actor cannot be handled by anything else; (4) no streams; (5) no supervision trees.
- "What's Not Here" (`docs/introduction/from-orleans-and-akka.md:258-288`): presence; multiplayer games and lobbies; request/reply to an entity held in memory; plus streams (use published messages, Marten event subscriptions or SignalR) and supervision (use per-message error policies and `Fault<T>`). The page says "use Orleans or Akka.NET for that part of the system".
- Rate limiting per key is not built in; "an actor per key holding a token bucket is a perfectly reasonable way to build one" — `docs/introduction/from-orleans-and-akka.md:250-256`.
- Open actor issues (`gh issue list --search actor --state open`, 2026-12-23): only [#5631](https://github.com/JasperFx/wolverine/issues/5631), "7.1: run the stored-event rewrite and the projection backfill as actors (Marten and Polecat)", milestone 7.1.
- Closed as not planned: [#6279](https://github.com/JasperFx/wolverine/issues/6279) (advisory-lock fence for PostgreSQL slot queues; closed because actors moved onto global partitioning's exclusive listeners); [#5630](https://github.com/JasperFx/wolverine/issues/5630) (`IJob : IAgent`, `wolverine_jobs` table); [#5598](https://github.com/JasperFx/wolverine/issues/5598) (long-running jobs on durable workflows); [#6332](https://github.com/JasperFx/wolverine/issues/6332) (superseded by #6336, which shipped tenant-aware stop).
- #6279's closing comment leaves a known gap: "A node that is hung or partitioned but still thinks it owns a slot affects every exclusive listener on a database queue, not just actors. If we want a fence for that, it belongs in its own global partitioning issue." RabbitMQ slot queues get single active consumer from the broker — [#6279](https://github.com/JasperFx/wolverine/issues/6279).
- Decisions recorded in the epic [#5599](https://github.com/JasperFx/wolverine/issues/5599): one agent per slot, not per actor; state saved on every message "for now"; "No timers that live only in memory for now"; "Accepted: no pinning a single actor to a node"; actors replace long-running jobs (`IJob` never built); perf-rig and chaos-rig gates "before actors are called done".
- Epic closed 2026-12-08: actors shipped in 7.0 (not 7.1 as the epic body says) with all child issues closed — [#5599](https://github.com/JasperFx/wolverine/issues/5599) closing comment.
- Pre-implementation design notes: `ACTOR-FEATURE-CHECKLIST-2026-12-07.md` and `ACTORS-AND-LONG-RUNNING-JOBS-BRIEF-2026-12-06.md` at the repo root predate the code; the brief's original shape was replaced on 12/7. Checklist rows marked "Skip"/"avoid" include `Persist` vs `PersistAsync` (line 78) and whole-actor reentrancy (line 60).

### Inferences
- "For now" appears on both the persist-every-message and the no-in-memory-timers decisions, so both read as deferred rather than rejected; per-actor pinning reads as rejected by design (it conflicts with lookup-free routing).
- Nothing in the issue tracker asks for streams, supervision, reentrancy, read-only handlers, priorities, in-memory timers, write-behind, memory-based passivation, RavenDB/CosmosDB storage or more transports under test; these are undocumented or documented gaps without tracking issues (inferred from the open-issue list having one entry).

### Gaps
- The `reason:"not planned"` search returned four issues; issues closed as completed that only partly delivered (for example #6260, below) are not flagged by GitHub state.
- I read only the first part of the two root notes via targeted greps, not in full.

## 7. Test coverage and what is not covered

### Takeaway
`src/Testing/ActorTests` (43 files, CI target `CIActors`) runs actors on three backends: PostgreSQL with PostgreSQL slot
queues, PostgreSQL with RabbitMQ slot queues, and SQL Server with SQL Server slot queues, plus Marten and EF Core storage;
Polecat and Fisher have three test files each in their own suites. No actor code exists in the performance rig or the
durability chaos rig, and eight sharded transports have never run an actor test.

### Cited Findings
- Backends defined: `PostgresqlActors` (PostgreSQL store + `UseShardedPostgresqlQueues`), `RabbitMqActors` (PostgreSQL store + `UseShardedRabbitQueues`), `SqlServerActors` (SQL Server store + `UseShardedSqlServerQueues`); specifications are abstract classes generic over the backend — `src/Testing/ActorTests/Backends/ActorBackends.cs:14-19, 41-121`.
- Project references: Wolverine.Actors, Postgresql, SqlServer, Marten, EntityFrameworkCore, RabbitMQ, Wolverine.Http — `src/Testing/ActorTests/ActorTests.csproj`.
- Storage-specific folders: `Marten/` (document actors, event-sourced actors, reminders, tenant stop, tenant-database reminders, operation status, fan-in, commit-failure) and `EfCore/` (`efcore_actors_6355.cs`, `efcore_actor_storage_6355.cs`) — `git ls-tree origin/main src/Testing/ActorTests`.
- Polecat and Fisher: `src/Persistence/PolecatTests/Actors/` and `src/Persistence/FisherTests/Actors/` each have document-actor, event-sourced-actor and reminder tests (GH-6359). Fisher is the only user of `UseShardedSqliteQueues` in tests.
- Topics covered by file name: slots and mailboxes, registry and lifecycle, registry paging/counts, reminders, reminder controls, clock-following reminders and housekeeping, pause/resume, tenant purge (three files), metrics, owning node and progress, long-running actors, step timeouts, interrupted-step resume, fault replies, `StartOrHandle`, completed retention, child sagas, storage reset — `src/Testing/ActorTests/*.cs`.
- Multi-node: `actor_slot_failover_balanced_6260.cs` (a two-node `Balanced` cluster hands a stepped run over mid-way; `[Fact]` at line 88) and `actor_slot_handover_chaos_6260.cs` ("a late writer from the old owner fails the version check and nothing is lost", line 58). `DurabilityMode.Balanced` appears in 7 ActorTests files, `DurabilityMode.Solo` in 32 — `git grep -l` counts on origin/main.
- CI: `CIActors` in `.github/workflows/tests.yml:77-78` ("every actor specification on PostgreSQL, SQL Server and Rabbit MQ slots") and `build/LocalGate.cs:254-255`.
- Rigs: a word-match grep for `actor`, `actors` or `UseActors` in `src/Testing/KafkaPerfRig` and `src/Testing/DurabilityChaosRig` on origin/main returns nothing.
- [#6260](https://github.com/JasperFx/wolverine/issues/6260) ("Actors: performance rig and chaos rig gates") asked for a perf-rig comparison (in-memory actor vs saga reloaded per message, mailbox block vs lane-per-slot, one slow actor in a slot) and chaos-rig scenarios (kill/stop/pause/starve the owner, drain timeout with a running handler, reminders across a move, a stepped actor killed mid-run). It is closed as completed with no comments; what exists under its number are the two in-process tests above.
- Sharded transports with zero actor tests: Kafka, Amazon SQS, Azure Service Bus, NATS, Pulsar, Redis Streams, GCP Pub/Sub — `git grep -ohE "UseSharded[A-Za-z]+" origin/main -- src/Testing/ActorTests src/Persistence/*Tests/Actors src/Samples` returns only PostgreSQL (9), RabbitMQ (3), SQL Server (2), SQLite (1).
- The only performance figure found anywhere: issue #6279 mentions notified PostgreSQL queues "at about 2ms per step with no broker", measured on a pre-pivot branch whose slot design was later replaced — [#6279](https://github.com/JasperFx/wolverine/issues/6279).

### Inferences
- The perf-rig half of #6260 was not delivered as rig code or recorded numbers: there is no actor role in the perf rig and no actor throughput or latency figure in the repo's docs or notes (inferred from the greps; a measurement could exist outside the repository). This matters under the project's own rule "No perf claim without rig numbers" (`CLAUDE.md`, Performance Rig section): the claim that keeping an actor in memory helps is currently unmeasured.
- The chaos-rig half was delivered as deterministic in-process tests, not out-of-process kill/pause/starve runs, so crash (as opposed to graceful handover) behaviour of actors, reminders across a crash and a long step killed mid-run rest on the general durability machinery rather than on an actor-specific chaos run (inferred).
- No load, soak or large-population test exists (for example 100k registered actors eager-loading at slot start, or slot rebalancing under load) (inferred from file names; test bodies not read).
- Actors on Kafka, SQS, Azure Service Bus, NATS, Pulsar, Redis and Pub/Sub slots are documented as working ("anything that works there works here", `docs/guide/durability/actors.md:80-83`) but are untested with actors; the repository's own convention treats documented-and-untested as a risk (inferred).
- Three-or-more-node clusters, network partitions and a hung owner are not covered (inferred; #6279's closing comment confirms the hung-owner case is unaddressed for database queues).

### Gaps
- I did not read test bodies, so depth of assertions (ordering, exactly-once, concurrency) is taken from test and file names plus #6279's closing comment ("every step exactly once and in order, six runs green").
- Whether the EF Core actor tests run on both SQL Server and PostgreSQL was not confirmed (both EF provider packages are referenced).
- CI pass/flake history for `CIActors` was not examined.
