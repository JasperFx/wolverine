# Actors and long-running jobs: a discussion brief

Date: 2026-12-06. For Jeremy. Research only: nothing filed, nothing posted.

**Sources.** Wolverine issues #5598, #5599, #5630, #5631, #5632, #5663 and CritterWatch#1687; `src/Wolverine/Runtime/Agents/`;
the partitioning, exclusive-node, saga and recurring docs; `LONG-RUNNING-JOBS-SURVEY-2026-11-17.md`;
`CQRS-FRAMEWORK-COMPARISON-2026-11-06.md`; the 11/27 Akka.Reminders note; CritterStackSamples#31 and its `EVALUATION.md`;
and the web sources in section 5. Every link in section 5 was checked on 2026-12-06. Anything marked **(inferred)** is
my reading, not something a source says.

## The short version

- People use actor frameworks for a small set of things. The main one is **many small, independent units of state
  addressed by a key**: a device, a call, a game, a player, a chat session, a cart. Each unit is processed one message
  at a time, kept in memory while it's busy, and moved to another node when its node dies. The other uses are mostly
  **durable timers per entity**, **presence and session state**, and **singletons or sharded background work**.
- Wolverine already has the **routing half** of that. Partitioned sequential messaging serializes work per key. Global
  partitioning gives each key one owning node, with failover through exclusive-listener agents. Sagas give durable
  per-id state with timeouts and compensation. Agents give leader-placed singletons and shards.
- What Wolverine lacks is the **in-memory half**. A handler reloads its entity from the database for every message.
  Nothing keeps per-key state warm between messages, drops it when the key goes idle, or answers a request about a key
  from memory. Low-latency request/reply to an entity (games, presence) is where Orleans and Akka are strongest, and
  where Wolverine has no story.
- **Orleans is moving towards Wolverine.** `Orleans.Durable` (in `dotnet/orleans` main, prerelease, `net11.0`) adds
  journaling, **Durable Jobs**, durable messaging with inbox deduplication, and Durable Tasks workflows. Orleans'
  "Durable Jobs" are **one-time scheduled grain callbacks**, not batch jobs. The name collides with Wolverine's `IJob`.

---

## 1. Use-case catalogue

Each entry has four parts: what it is and why teams reach for actors, who is known for it (with case studies and
samples), what Wolverine does today, and the gap.

### 1.1 Digital twins: one live object per device or asset

- **What and why:** Each physical thing (a battery, a meter, a vehicle, a smart bulb) gets an actor. The actor holds its
  latest state and reacts to telemetry. Telemetry is high-frequency and per-device, so keeping state in memory avoids a
  database read per reading. Because the actor processes one message at a time, there are no locks.
- **Known for it:**
  - Akka (JVM): Tesla's Virtual Power Plant. The QCon talk says digital twins of IoT assets are built on Akka and
    Kubernetes, and a later Tesla Energy talk describes "asset hierarchies modeled by distributed sharded actors".
  - Orleans: the `GPSTracker` sample.
  - Proto.Actor: the smart bulb and smart house cluster tutorial.
  - Dapr: the actors quickstart is `SmartDevice` (smoke detector actors plus a controller actor).
  - Restate: the `statefulactors` example, a factory machine as a state machine.
- **Wolverine today:** Partitioned sequential messaging, or global partitioning across nodes, keyed by device id. The
  state is a Marten aggregate or document that the handler loads for each message.
- **Gap:** No warm state between messages, so each reading costs a load and a save. That's fine at tens of messages a
  second per device and expensive at thousands **(inferred)**. There is also no idle eviction, because nothing is held.

### 1.2 Calls, sessions and conversations: one actor per live interaction

- **What and why:** A phone call, a support chat or an AI agent session is short-lived, stateful and driven by events
  from outside, such as webhooks. Every event for the session has to reach the same in-memory object, whichever node
  receives it.
- **Known for it:**
  - Akka.NET: Luware Nimbus, a contact center on Microsoft Teams with millions of call minutes a month. It uses one
    actor per call, cluster sharding to route webhooks, event-sourced recovery on another node, scheduled messages to
    detect dead calls, and passivation.
  - Restate: AI sessions and chat on virtual objects.
  - Dapr: its docs give "each chat session as an actor" as the fitting example.
- **Wolverine today:** A saga per call or session, plus global partitioning by session id to avoid concurrent writes.
  The CritterStackSamples agent-loop saga covers the AI agent case.
- **Gap:** The saga is correct but goes through the database on every event. Wolverine has no notion of an "active"
  session that lives in memory and is passivated when idle. Luware's design (shard, journal, passivate) maps onto
  Wolverine pieces, but the passivation and in-memory parts are missing.

### 1.3 Presence: who is online, and in what state

- **What and why:** Presence is ephemeral, high-churn state per user, kept alive by heartbeats and expired by timeouts.
  Writing it to a database is wasteful. An actor per online member holds it, and the actor goes away when the member
  goes offline.
- **Known for it:**
  - Akka (JVM): LinkedIn's Real-Time Presence Platform. The post says the number of live actors equals the number of
    online members.
  - Erlang/Elixir: Discord runs one session process per connected user and one process per guild.
  - Orleans: the `Presence` sample (gaming presence).
  - Halo's backend ran on Orleans. The sources I could fetch confirm Halo cloud services in production since 2011 and
    Halo 4's launch-week scale (1M to 4M players). They don't say which grains modelled what.
- **Wolverine today:** The SignalR transport pushes messages to clients. Nothing holds presence state.
- **Gap:** Full. This needs in-memory per-key state with timeouts and low-latency fan-out. It's a weak fit for a
  durable message bus, and probably not worth chasing **(inferred)**.

### 1.4 Games, lobbies and matchmaking

- **What and why:** Each game or lobby is an actor, and each player is an actor. Moves need answers in milliseconds,
  and the state is small and hot.
- **Known for it:**
  - Orleans: Halo; Microsoft also lists Gears of War and PlayFab among its Orleans users. The `TicTacToe` and
    `Adventure` samples.
  - Elixir: Discord guilds.
- **Wolverine today:** HTTP endpoints over Marten. That works for turn-based games at modest scale.
- **Gap:** Request/reply to an in-memory object. Out of Wolverine's lane **(inferred)**.

### 1.5 Per-entity aggregates: carts, accounts, inventory

- **What and why:** The textbook sample for every actor framework: a cart or an account as an actor, often
  event-sourced. With actors, it's the way to get single-writer consistency without database concurrency checks.
- **Known for it:**
  - Orleans: the `ShoppingCart` sample, and `BankAccount` (ACID transactions across grains).
  - Akka.NET: Petabridge `sharding-sqlserver` and `cqrs-sqlserver` (product inventory).
  - Akka (JVM): the "Event Sourced Cart" tutorial behind the sharding docs.
  - Restate: lists carts and accounts as the typical virtual objects.
- **Wolverine today:** **Covered, arguably better.** The aggregate handler workflow (`FetchForWriting`, optimistic
  concurrency, events, outbox) gives the same consistency, with no actor runtime and with queryable state.
  `UseIdentityMapForAggregates` avoids a reload within one session.
- **Gap:** Docs only. A "your Orleans cart as a Wolverine aggregate" page would help people evaluating both.

### 1.6 Long-lived process managers: orders, subscriptions, approvals

- **What and why:** A workflow that waits days or months for messages and timers. Actor frameworks host it as an actor
  with a reminder. Durable-execution tools host it as a workflow instance.
- **Known for it:**
  - Temporal: documents an "Entity Workflow" pattern, one workflow per entity for its lifetime, using continue-as-new.
    Its docs compare this pattern directly to actors.
  - Dapr: Dapr Workflow is "built on top of Dapr Actors" and recovers using actor reminders.
  - Orleans: the new `DurableWorkflows` sample and the `DurableOrderProcessing` playground (durable tasks on grains:
    fan-out, signals with deadlines, compensation).
- **Wolverine today:** **Covered.** Sagas with compensation, the undo stack, `[ReplacesEarlierTimeouts]`, idle-saga
  queries and history (7.0). CritterStackSamples#31 rebuilt eight Temporal, Restate, Durable Functions and Dapr samples
  as sagas. Its conclusion was that nothing a workflow does is out of a saga's reach.
- **Gap:** Concurrent replies to one saga (fan-in): #5663 is parked, and the answer for now is documentation of global
  partitioning plus inferred grouping (#5666). A step-by-step history for document sagas is also missing.

### 1.7 Durable timers and reminders per entity

- **What and why:** "Wake this entity at time T", re-armed, replaced or cancelled by the entity itself. Every actor
  framework has a persistent version (reminders) next to a non-persistent one (timers).
- **Known for it:**
  - Orleans: reminders, and the new Durable Jobs (one-shot, at-least-once, time-sharded, rebalanced across silos).
  - Akka.NET: Akka.Reminders, a singleton scheduler over a SQL table.
  - Dapr: actor reminders and timers.
  - Temporal: the `UpdatableTimer` sample.
- **Wolverine today:** Scheduled messages (with the #6002 drain loop in 7.0, which took a 5,000-message burst from 245s
  to about 1.5s in the prototype). A saga's `TimeoutMessage` can replace earlier timeouts. Recurring schedules come
  with timer agents for short cadences.
- **Gap:** Two items from the 11/27 Akka comparison:
  - **Schedule-by-key upsert outside sagas:** an entity and a reminder name replace the earlier one.
  - **Per-entity recurring reminders created at runtime:** Wolverine's recurring schedules are static `opts.Schedules`.

  Both are small and don't need actors.

### 1.8 Rate limiting, quotas and per-key counters

- **What and why:** A token bucket per tenant, API key or partner. It's a natural single-writer object.
- **Known for it:** Restate's `ratelimit` example (a token bucket on a virtual object). I found no official Orleans or
  Akka.NET sample. That it's common practice there is **(inferred)**.
- **Wolverine today:** Nothing built in. Possible with a partitioned queue plus a row per key.
- **Gap:** Real, but it's a feature (a limiter) more than an actor model **(inferred)**.

### 1.9 Stream processing per key: complex event processing, windows, pricing

- **What and why:** Customer activity or market ticks are fanned out to a per-key actor that holds a window and reacts
  to patterns. Trading and order books are often cited for this. I found no verified case study in this pass.
- **Known for it:**
  - Akka.NET: DigiOutsource ran real-time complex event processing on customer activity, about 10k events/s, with
    clustering and sharding.
  - Akka.NET: the "Wall Street" story was shared forecast state edited by many users, and long calculations kept off
    the request path.
  - Orleans: the `Stocks` sample (timers and caching).
  - Proto.Actor: `cluster.kafka-virtual-actor-ingress` (Kafka partitions into virtual actors).
- **Wolverine today:** Kafka or other partitioned consumers, batching handlers, and Marten async projections, which
  are the stateful per-key layer here.
- **Gap:** A window kept in memory per key, again **(inferred)**. Projections cover most of the durable version.

### 1.10 Singletons and sharded background workers

- **What and why:** "Exactly one of these runs in the cluster", or "these N shards spread over nodes and move on
  failure".
- **Known for it:**
  - Akka cluster singleton: Petabridge's `rabbitmq-backpressure` sample runs one RabbitMQ consumer as a
    `ClusterSingletonManager` that feeds sharded actors.
  - Orleans grain services.
- **Wolverine today:** **Covered, and a strength.** `IAgent`/`IAgentFamily` with leader assignment, pin and pause,
  workloads (#5601), capacity-aware placement, exclusive listeners, projection and subscription agents.
- **Gap:** None that actors would close.

### 1.11 Long-running jobs: imports, rewrites, backfills, campaigns

- **What and why:** Work too long for one message: it reports X of Y, survives a crash, and can be paused or cancelled.
  Actor users host it in an actor so it stays responsive while it runs.
- **Known for it:**
  - Akka.NET: Petabridge's `long-running-tasks` sample, a `BatchImportActor` that streams a CSV import and still
    answers status and cancel messages.
  - Temporal: activity heartbeats with progress details.
  - MassTransit: Job Consumers; the rest of the field is in the 11/17 survey.
- **Wolverine today:** Planned as `IJob : IAgent` for 7.1 (section 3).
- **Gap:** The whole feature. It needs no actors.

### 1.12 AI agent loops

- **What and why:** A conversation or tool loop per session that waits on humans and tools. Restate and Temporal both
  sell durable agent loops on keyed objects or workflows.
- **Wolverine today:** The CritterStackSamples agent-loop saga, with idle detection by `LastModified`.
- **Gap:** The same as 1.2: covered durably, with no in-memory session.

### Summary table

| # | Use case | Main frameworks | Wolverine today | Gap |
|---|---|---|---|---|
| 1 | Digital twins / devices | Akka (Tesla), Orleans, Proto.Actor, Dapr | Partitioned handler + aggregate | Warm state, passivation |
| 2 | Calls, sessions | Akka.NET (Luware), Restate, Dapr | Saga + global partitioning | In-memory active session |
| 3 | Presence | Akka (LinkedIn), Elixir (Discord), Orleans | SignalR only | Full; probably out of scope |
| 4 | Games, lobbies | Orleans (Halo), Elixir | HTTP + Marten | Low-latency request/reply; out of scope |
| 5 | Carts, accounts | All | Aggregate handler workflow | Docs only |
| 6 | Process managers | Temporal, Dapr Workflow, Orleans Durable Tasks | Sagas (7.0) | Fan-in (#5663), step history |
| 7 | Per-entity reminders | Orleans, Akka.Reminders, Dapr | Scheduled msgs, saga timeouts, recurring | Keyed upsert; runtime recurring per entity |
| 8 | Rate limiting | Restate | None | A limiter feature |
| 9 | Per-key stream processing | Akka.NET, Proto.Actor, Orleans | Kafka partitions, projections | In-memory windows |
| 10 | Singletons, shards | Akka, Orleans | Agents | None |
| 11 | Long-running jobs | Akka.NET, Temporal, MassTransit | `IJob` planned (7.1) | The feature |
| 12 | AI agent loops | Restate, Temporal | Saga sample | Same as 2 |

---

## 2. What "actors" could mean for Wolverine

Context: #5599 ("Explore virtual actors on IAgent", 7.1, no comments) is the only open issue. #5405 (workflow-as-code)
is permanently parked.

### (a) Virtual actors per entity id, on the agent and partitioning machinery

This means keyed, single-activation entities with durable state, placed on one node, failing over, and passivated
when idle: Orleans grains or Akka sharded entities.

- **How it could be built (inferred):** Not one `IAgent` per entity. Agents are placed by the leader in
  `EvaluateAssignmentsAsync` over an `AssignmentGrid`, which is sized for tens to thousands of agents, not millions of
  keys. The Akka shape fits better: a fixed set of **shard agents**, each owning a hash range of keys and hosting
  activations inside it. Global partitioning already does exactly this for routing: N slots, each an exclusive
  listener agent, with failover. The new part is a per-key activation inside the slot: a mailbox (the partition queue
  already is one), in-memory state loaded on first message, saved per message or per batch, and evicted when idle.
- **Pros:**
  - Covers use cases 1, 2, 9 and 12 with warm state.
  - Most of the placement and failover exists already.
  - A real answer for people comparing against Orleans.
- **Cons:**
  - Request/reply to an entity with low latency (cases 3 and 4) still goes through a broker or a local queue hop, so
    it won't match Orleans.
  - The cache must be dropped exactly when slot ownership moves, or two nodes act on stale state. A new correctness
    surface for the chaos rig.
  - It overlaps sagas and aggregates heavily, so users will have to choose between three ways to write a keyed handler.

### (b) `IJob` / agent-hosted long-running work only

Build #5630/#5598 and stop there. Answer "actors" with docs that map each use case to sagas, aggregates, partitioning
and agents.

- **Pros:**
  - Already designed and already has a consumer (the rewrite job, CritterWatch#1687).
  - No new state model.
  - Fits the "one job model across the Critter Stack" goal.
- **Cons:**
  - Leaves the in-memory gap (1, 2, 3, 4, 9) open.
  - "Wolverine has no actors" stays true in comparisons.

### (c) A lightweight stateful handler: keyed state cached across messages

A handler or saga option, for example a `[KeepWarm]`-style attribute **(hypothetical name)**, that runs on a
partitioned queue (local, or global for the cluster). It keeps the loaded entity in memory between messages for that
key, evicts it after an idle timeout or a size cap, and invalidates it when the partition slot stops. The handler code
is unchanged: same `[Entity]`, `[WriteAggregate]` or saga loading, with a cache in front.

- **Pros:**
  - Smallest change: no new programming model, and it reuses partitioning.
  - With global partitioning it gives most of (a) for 1, 2, 9 and 12 **(inferred)**.
  - It's opt-in per handler type.
- **Cons:**
  - Still per-message persistence unless writes are batched. Batching writes changes the durability guarantee, which
    has to be explicit.
  - No request/reply to the entity from outside.
  - Cache invalidation on slot moves is the same hazard as in (a).

### How each shape covers the use cases

| Use case | (a) virtual actors | (b) jobs only | (c) stateful handler |
|---|---|---|---|
| 1 Digital twins | Yes | No | Mostly |
| 2 Sessions | Yes | No | Mostly |
| 3 Presence, 4 Games | Partly (latency) | No | No |
| 5 Carts | Already covered | Already covered | Already covered |
| 6 Process managers | Overlaps sagas | No | Warmer sagas |
| 7 Reminders | Needs keyed timers either way | No | Needs keyed timers |
| 9 Stream processing | Yes | No | Mostly |
| 11 Jobs | Could host | Yes | No |

---

## 3. Long-running jobs: where #5630–#5632 stand

**Milestones:** All three are open in **7.1**, and CritterWatch#1687 is in **CW 2.1**. On 11/20 Jeremy moved them out
of 7.0 because nothing in 7.0 consumes jobs. Jobs are probably the 7.1 headline. Jeremy's 11/20 comment on #5598 says work
resumes in December.

**Settled (11/17–11/20 decision comments):**

- **Shape:** `IJob : IAgent`, placed by a `JobAgentFamily` on the `jobs://` scheme. Identity is a `Uri`; a new version
  is a new job.
- **Storage:** `JobState` holds first-class counts (Processed, Total, Skipped, Failed, Step, Message) plus a `Data`
  dictionary. `IJobStore` is backed by a new `wolverine_jobs` table, with `tenant_id` from the start. There are new
  tables only, and no change to existing schema.
- **Discovery and completion:** Jobs are discovered from code (inserted only if absent) or requested at runtime.
  Completion is persisted, so a completed job never runs again, and completed rows are never purged automatically.
- **Crashes:** Unfinished jobs are placed again and resume from saved state. A crash never marks a job `Failed`.
- **Controls and health:** Pause and pin go through `AgentRestrictions`. Stop, restart and rewind are row commands.
  Each job declares its own stall timeout, and a stall is reported, not restarted.
- **Modes:** Jobs are refused in `MediatorOnly` and `Serverless`.
- **Not now:** No chunking.
- **First consumers (#5631):** The stored-event rewrite, `jobs://rewrite/{store}/{rewrite}/{database}`, and the
  projection backfill, `jobs://backfill/...`. The backfill is parked until Marten 10.1, Polecat 6.1 and Fisher 2.1.

**Open:**

1. **Writing job state in the same transaction as the work.** The `IJobContext` / outboxed-session proposal on #5598
   is undecided. It's the Spring Batch property that makes resume exact.
2. **Job vs run.** This covers a run history, a reuse policy for requested jobs, and a restart cap that resets when the
   job saves progress. The CritterWatch requirements comment (11/30) shows why it's forced: a **dry-run rewrite followed
   by the real run collides** under "refuse a completed job".
3. **The console's read API (from the CW comment on #5630):**
   - `IJobControl.QueryAsync` across nodes and every message store, including database-per-tenant.
   - A serializable `JobSnapshot` with `Counters` separate from `Data`, `LastProgressAt` separate from `UpdatedAt`, and
     `Attempt` and `NodeNumber` on every snapshot.
   - One `JobChanged(snapshot, transition)` callback.
   - Controls that confirm or refuse.
   - Discovery of the job types that can be requested.
4. **Who reports a paused job that no node owns:** the leader?
5. **Where jobs can run:** whether Solo and Fisher-backed services can run jobs.
6. **Requests from ayuksekkaya on #5598:**
   - tenancy on the job row
   - starting a job by returning it from a handler, through the outbox
   - a per-node concurrency cap per job type, which is the one item that would change agent placement
7. **Retention:** "keep until" (#5632) for job rows. A discovered job needs a marker that outlives its row.

**Relation to actors:** Jobs need none of section 2. Under shape (a), a job could later be "a keyed activation that
knows when it's done", but nothing in the use cases needs that **(inferred)**. Also note the **naming collision**:
Orleans' new "Durable Jobs" are one-shot timers (use case 7), not batch work. Wolverine docs should say so in one line.

---

## 4. Decisions for Jeremy

1. **Is "actors" a Wolverine feature, or a docs page?**
   - **Recommendation:** Docs first. Write a "Wolverine for Orleans and Akka.NET users" page that maps use cases 5, 6,
     7, 10 and 11 to aggregates, sagas, scheduling, agents and jobs, using the samples in section 5 as the comparison
     points. Say plainly that real-time presence and games (3, 4) are not Wolverine's target.
   - Close or re-scope #5599 after the page exists.

2. **If a feature, which shape?**
   - **Recommendation:** (c), a stateful handler or saga option with a warm per-key cache on (global) partitioned
     queues, after jobs and not before.
   - It reuses the routing and failover that global partitioning already has, and adds no third programming model.
   - Don't build one-agent-per-entity. Don't build (a) unless (c) shows demand for request/reply to an entity.
   - Gate it on a perf-rig number (warm vs reload per message) and a chaos-rig test for slot moves.

3. **For 7.1 jobs, is the job/run split in the base or a follow-up?**
   - **Recommendation:** In the base.
   - The dry-run-then-real-run rewrite, CritterWatch's attempt and node fields, and the restart cap all depend on it.
     Retrofitting it changes the `wolverine_jobs` schema after release.
   - Keep the transactional `IJobContext` as the one open design item to settle before coding #5630.

4. **Keyed and per-entity reminders without sagas?**
   - **Recommendation:** Yes, small, in 7.1. Add schedule-by-key upsert (entity plus reminder name replaces the
     earlier one) on the scheduled-message store, and runtime recurring schedules per entity.
   - This is the actor feature users meet most often (Orleans reminders, Akka.Reminders, Dapr reminders). It closes
     the 11/27 comparison's two gaps without any actor model.

5. **Fan-in for sagas: a feature or docs?**
   - **Recommendation:** Keep #5663 parked, ship #5666's docs (global partitioning plus inferred grouping), and use
     large fan-out/fan-in as one of the first sample jobs, as the 11/18 note on #5598 suggests.
   - Revisit #5663 only if (c) lands, because a warm, sequential saga is the same mechanism.

---

## 5. Sources (all checked on 2026-12-06)

### Wolverine and Critter Stack
- Long-running jobs base: https://github.com/JasperFx/wolverine/issues/5630
- Rewrite and backfill as jobs: https://github.com/JasperFx/wolverine/issues/5631
- Job row retention: https://github.com/JasperFx/wolverine/issues/5632
- Jobs growth (restart cap, runs, `IJobContext`): https://github.com/JasperFx/wolverine/issues/5598
- Virtual actors exploration: https://github.com/JasperFx/wolverine/issues/5599
- Sequential saga switch (parked): https://github.com/JasperFx/wolverine/issues/5663
- Scheduled drain loop (fixed in 7.0): https://github.com/JasperFx/wolverine/issues/6002
- CritterWatch jobs view: https://github.com/JasperFx/CritterWatch/issues/1687
- Sagas vs durable workflows samples: https://github.com/JasperFx/CritterStackSamples/pull/31 and
  https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows
- Local files: `LONG-RUNNING-JOBS-SURVEY-2026-11-17.md`, `CQRS-FRAMEWORK-COMPARISON-2026-11-06.md`,
  `docs/guide/messaging/partitioning.md`, `docs/guide/messaging/exclusive-node-processing.md`,
  `docs/guide/durability/sagas.md`, `docs/guide/messaging/recurring.md`

### Microsoft Orleans
- Overview (use cases, Microsoft users): https://learn.microsoft.com/en-us/dotnet/orleans/overview
- Benefits: https://learn.microsoft.com/en-us/dotnet/orleans/benefits
- Timers and reminders: https://learn.microsoft.com/en-us/dotnet/orleans/grains/timers-and-reminders
- Research project (Halo since 2011): https://www.microsoft.com/en-us/research/project/orleans-virtual-actors/ (read
  with WebFetch; it timed out from curl)
- Halo 4 on Orleans: https://www.infoq.com/news/2015/03/halo4-actor-model
- Orleans.Durable (journaling, Durable Jobs, messaging, Durable Tasks):
  https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/README.md
- Durable Jobs: https://github.com/dotnet/orleans/blob/main/src/Orleans.Durable/DurableJobs/README.md
- Durable Jobs package (alpha versions only): https://www.nuget.org/packages/Microsoft.Orleans.DurableJobs
- Samples index: https://github.com/dotnet/orleans/tree/main/samples (originals at
  https://github.com/dotnet/samples/tree/main/orleans)
  - https://github.com/dotnet/orleans/tree/main/samples/Presence
  - https://github.com/dotnet/orleans/tree/main/samples/GPSTracker
  - https://github.com/dotnet/orleans/tree/main/samples/ShoppingCart
  - https://github.com/dotnet/orleans/tree/main/samples/BankAccount
  - https://github.com/dotnet/orleans/tree/main/samples/Chirper
  - https://github.com/dotnet/orleans/tree/main/samples/ChatRoom
  - https://github.com/dotnet/orleans/tree/main/samples/Stocks
  - https://github.com/dotnet/orleans/tree/main/samples/TicTacToe
  - https://github.com/dotnet/orleans/tree/main/samples/Adventure
  - https://github.com/dotnet/orleans/tree/main/samples/DurableWorkflows
  - https://github.com/dotnet/orleans/tree/main/samples/Messaging
  - https://github.com/dotnet/orleans/tree/main/playground/DurableOrderProcessing

### Akka.NET
- Cluster sharding: https://getakka.net/articles/clustering/cluster-sharding.html
- Case studies index: https://petabridge.com/blog/category/case-studies/
  - Luware (one actor per call): https://petabridge.com/blog/luware-akkadotnet-case-study/
  - DigiOutsource (complex event processing): https://petabridge.com/blog/digioutsource-akkanet-case-study/
  - Wall Street (shared forecast state): https://petabridge.com/blog/akkadotnet-goes-to-wall-street/
- Akka.Reminders: https://petabridge.com/blog/akka-reminders-v1/ and
  https://github.com/akkadotnet/akka.net/tree/dev/src/contrib/reminders
- Official examples: https://github.com/akkadotnet/akka.net/tree/dev/src/examples
- Petabridge samples: https://github.com/petabridge/akkadotnet-code-samples
  - https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/clustering/sharding-sqlserver
  - https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/cqrs/cqrs-sqlserver
  - https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/async/long-running-tasks
  - https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/reliability/rabbitmq-backpressure

### Proto.Actor
- Site: https://proto.actor/ (the `/docs/` paths returned 404 today)
- Examples: https://github.com/asynkron/protoactor-dotnet/tree/dev/examples
  - https://github.com/asynkron/protoactor-dotnet/tree/dev/examples/cluster.kafka-virtual-actor-ingress
  - https://github.com/asynkron/protoactor-dotnet/tree/dev/examples/actor.saga

### Dapr
- Actors overview (when to use, turn-based concurrency, reminders):
  https://docs.dapr.io/developing-applications/building-blocks/actors/actors-overview/
- Workflow built on actors: https://docs.dapr.io/developing-applications/building-blocks/workflow/workflow-architecture/
- Actors quickstart (SmartDevice): https://github.com/dapr/quickstarts/tree/master/actors/csharp/sdk
- .NET SDK actor example: https://github.com/dapr/dotnet-sdk/tree/master/examples/Actor

### Akka (JVM)
- Cluster sharding: https://doc.akka.io/libraries/akka-core/current/typed/cluster-sharding.html
- Tesla Virtual Power Plant: https://www.infoq.com/presentations/tesla-vpp and
  https://akka.io/blog/external/2020/03/24/external-tesla-virtual-power-plant
- Tesla Energy Platform: https://www.infoq.com/presentations/tesla-energy-platform/
- LinkedIn presence:
  https://engineering.linkedin.com/blog/2018/01/now-you-see-me--now-you-dont--linkedins-real-time-presence-platf and
  https://www.lightbend.com/case-studies/linkedin-real-time-presence-platform

### Erlang / Elixir OTP
- Discord, 5M concurrent users: https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users
- Discord on elixir-lang.org:
  https://elixir-lang.org/blog/2020/10/08/real-time-communication-at-scale-with-elixir-at-discord/
- OTP design principles: https://www.erlang.org/doc/system/design_principles.html
- GenServer: https://hexdocs.pm/elixir/GenServer.html

### Durable execution
- Temporal Entity Workflow pattern: https://docs.temporal.io/design-patterns/entity-workflow
- Temporal loyalty-points entity guide: https://docs.temporal.io/guides/entity-pattern-loyalty-points
- Temporal .NET samples: https://github.com/temporalio/samples-dotnet
  - https://github.com/temporalio/samples-dotnet/tree/main/src/Saga
  - https://github.com/temporalio/samples-dotnet/tree/main/src/UpdatableTimer
  - https://github.com/temporalio/samples-dotnet/tree/main/src/ActivityHeartbeatingCancellation
- Restate services and virtual objects: https://docs.restate.dev/foundations/services
- Restate AI sessions: https://docs.restate.dev/ai/patterns/sessions-and-chat
- Restate pattern examples: https://github.com/restatedev/examples/tree/main/typescript/patterns-use-cases
  - Rate limiter:
    https://github.com/restatedev/examples/blob/main/typescript/patterns-use-cases/src/ratelimit/limiter.ts
  - Stateful actor:
    https://github.com/restatedev/examples/blob/main/typescript/patterns-use-cases/src/statefulactors/machine_operator.ts
