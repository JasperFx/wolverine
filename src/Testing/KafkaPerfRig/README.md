# KafkaPerfRig

Load-test rig for the transport performance deep dives — GH-3490 (Kafka), GH-3492 (RabbitMQ),
GH-4026/GH-4039 (Kafka topic groups, NATS JetStream, Pulsar). Despite the name it is now a
multi-transport rig. Deliberately **not** part of either `.slnx` solution or CI.

Harnesses generate identical traffic (shared corpus, rate loops, and recorder) and share one
monotonic stage clock (`Stopwatch.GetTimestamp`, valid across processes on one box):

| Roles | Harness | Notes |
|---|---|---|
| `wolverine-{publisher,consumer}` | Kafka (`UseKafka`) | plus a **native** twin: raw Confluent.Kafka (`native-{publisher,consumer}`) |
| `rabbit-{publisher,consumer}` | RabbitMQ | plus a native RabbitMQ.Client twin (`native-rabbit-*`) |
| `nats-{publisher,consumer}` | NATS JetStream | deletes its per-run stream on shutdown |
| `pulsar-{publisher,consumer}` | Pulsar | per-run topics deleted via the admin API in `rig.sh` |
| `redis-{publisher,consumer}` | Redis Streams | per-run stream keys, deleted by the consumer on shutdown |
| `asb-{publisher,consumer}` | Azure Service Bus | emulator or real namespace via `RIG_ASB`; queues NOT torn down (see below) |
| `actor-solo`, `actor-node`, `actor-population`, `actor-reminders` | Actors (GH-6936) | PostgreSQL or RabbitMQ slots, lightweight or Marten storage; `cells-actors.sh`, see "Actors" below |

Stages recorded per message: `t0` publish call → `t2` consume return/envelope mapping →
`t3` handler entry → `t4` handler exit. Results land as raw CSV + p50/p95/p99 JSON.

## Running

```bash
docker compose up -d kafka rabbitmq nats pulsar postgresql   # whichever brokers the cells need

./rig.sh wolverine baseline             # one scenario (client-shaped defaults)
./rig.sh native native-anchor           # the native twin
./cells.sh                              # Kafka sweep (incl. max-durable-group cells)
./cells-rabbit.sh r-max-durable         # RabbitMQ cells, selected
./cells-nats.sh                         # NATS JetStream cells
./cells-pulsar.sh                       # Pulsar cells
```

Scenario knobs are `RIG_*` env vars — see `RigConfig.cs`. The defaults reproduce the
GH-3490 report shape: 1Kb flow @ 8/s + 100Kb flow @ 0.6/s, buffered listeners, sender
batching (10, 10ms), per-game semaphore sequencing, ~9ms simulated handler. Notable later
additions: `RIG_KAFKA_TOPIC_GROUP=1` (one `ListenToKafkaTopics` consumer over both topics),
`RIG_MAX_RECEIVE=n` (pin `MaximumMessagesToReceive`; `1` reproduces pre-batching behavior
inside the same build), `RIG_PUBLISHERS=n` (concurrent max-throughput publish loops — one
awaited DotPulsar produce is ~2ms, so a single loop publisher-bounds every Pulsar cell at
~450/s), `RIG_LOG_LISTENER=1` (surface back-pressure pause/restart logs, which are
Information-level and otherwise filtered).

## Hygiene — believe no number without it

Max-throughput cells publish millions of messages per run and the consumer keeps only a
fraction; the leftovers poison every later run:

- `rig.sh` **drops the rig's Postgres schema before each run** — 6M leftover inbox rows once
  made Wolverine's startup recovery time out, so consumer hosts failed to start and cells
  "measured" a dead host.
- Per-run Kafka topics / Rabbit queues / Pulsar topics are deleted by `rig.sh`; the NATS
  consumer deletes its own per-run stream (67M messages / 101 GB had accumulated in the broker
  container in one afternoon).
- Build with `MSBUILDDISABLENODEREUSE=1`: a day of builds leaves hundreds of idle MSBuild
  nodes holding tens of GB, which starves the brokers and skews cells.
- **A/B after the change is committed needs two worktrees built independently.** `git stash
  push` of already-committed paths exits 0 with nothing stashed — a stash-based A/B then
  silently measures fix-vs-fix.

### Actors (GH-6936): lanes, knobs and cells

Roles: `actor-solo` (one Solo node publishing to its own actors, so messages take the local shortcut), `actor-node`
(a member of a `Balanced` cluster; `RIG_ACTOR_PUBLISH=1` also publishes), `actor-population` (cell 5) and
`actor-reminders` (cell 6). The actor is `RigCounter` (`ActorLane.cs`), which only counts its messages, so with
`RIG_HANDLER_MS=0` every number is Wolverine's own cost per message. Its "before" twin is `RigCounterSaga`, the same
members and handlers as a plain `Saga` on a global partitioned topology over the same slots (`UseInferredMessageGrouping`,
no `UseActors`), loaded from storage for every message and run in the slot companion queues' fixed lanes.

| Knob | Default | What it does |
|---|---|---|
| `RIG_ACTORS` | `RIG_GAMES`, then 20 | Number of actors (1 = one hot actor) |
| `RIG_ACTOR_STORE` | `lightweight` | `lightweight` (PostgreSQL lightweight saga tables) or `marten` (a Marten document, `IntegrateWithWolverine`) |
| `RIG_ACTOR_SLOTS` | `postgresql` | `postgresql` (polled queues), `postgresql-notify` (`EnableQueueNotifications`) or `rabbitmq` |
| `RIG_ACTOR_SLOT_COUNT` | 4 (1 for `actor-reminders`) | Slots in the topology |
| `RIG_ACTOR_CAP` | 50 (Wolverine's default) | `MaxConcurrentActorsPerSlot`; `RIG_ACTOR_MAX_CONCURRENT` is the older name |
| `RIG_ACTOR_HOT` | 0 | Share of the publishers' traffic sent to actor 0; the rest is spread over the others |
| `RIG_ACTOR_AS_SAGA=1` | off | The saga twin instead of the actor (cell 1's "before") |
| `RIG_ACTOR_RELOAD=1` | off | `ReloadOnEveryMessage`: the actor loaded from storage for every message, in the same build |
| `RIG_ACTOR_SELF_SEND=1` | off | Each actor sends its next message to itself from its handler; the publisher sends only the first |
| `RIG_ACTOR_SLOW_MS` | 0 | Actor 1's handler takes this long; its messages are recorded as kind `slow` (cell 4) |
| `RIG_ACTOR_TRACE=1` | off | The per-message stage split (`ActorStageTracer.cs`), written to `<label>-stage-split.json` |
| `RIG_REMINDER_MODE` | `idle` | `actor-reminders`: `none`, `idle`, `firing` or `overdue` (see `ActorReminderLane.cs`) |
| `RIG_REMINDER_INTERVAL_S` | 100 | `firing`: the interval of every actor's reminder |
| `RIG_REMINDER_MAX_PER_POLL` | unset | `MaxRemindersPerPoll` |

**The stage split** (`RIG_ACTOR_TRACE=1`) needs no hook in Wolverine. The rig listens to Wolverine's
`ActivitySource` and to Npgsql's, timestamps each span's start and stop, and joins Wolverine's executing span of a
message (started after the mailbox hands the message over, stopped after the inbox row is marked handled) by its
`messaging.message_id` tag to the handler's own entry and exit timestamps. Per message that gives `to_pipeline`
(publish to the span: send, slot queue or shortcut, listener, mailbox wait), `before_handler` (deserialising, context,
connection and transaction, loading the actor), `handler`, and `after_handler` (save, reminder flush, commit, keeping
the actor in memory, outgoing flush, marking the inbox row handled: what group commit, #6956, would amortise), plus the
Npgsql commands run under the span after the handler and what they were. Npgsql 11 traces commands but not `COMMIT`, so
the commit itself is in `after_handler` minus `db_after_handler`. Listening costs something, so throughput figures come
from the untraced runs.

**Cell 6** (`actor-reminders`) seeds `RIG_ACTORS` actors through their starting messages, each with one interval
reminder a day away, then rewrites the reminder rows for the mode before a fresh node starts: `none` (no reminders,
the baseline), `idle` (held, never due: the node's CPU and allocations against `none`, and the poll's own work timed by
calling Wolverine's internal `ActorSlotReminders.TakeDue` and `NextDue` by reflection over the same count), `firing`
(due every `RIG_REMINDER_INTERVAL_S`, spread over the interval by a hash of the actor's identity) and `overdue` (all due
a minute before the node starts). Each reminder's message carries the time its first occurrence was due, so the
handler knows how late each firing reached it.

`./cells-actors.sh` runs the priority cells (1 `saga-vs-actor`, 2 `hot-actor` and `hot-actor-split`, 3 `concurrency`,
6 `reminders`), `ROUNDS` times each (default 3) with the arms in turns; `./cells-actors.sh all` then runs
`transport-latency` (PostgreSQL polled against notifications, two nodes, a fixed rate), `noisy-neighbour` (cell 4),
`transport` (PostgreSQL against RabbitMQ at saturation, skipped without RabbitMQ) and `population` (cell 5). A failed
run is logged in `rig-results/actors-<time>-failures.log` and the script goes on; every process has a time limit
(`RUN_LIMIT_S`, 900 s). Rows go to `rig-results/actors-<time>.tsv` and `actors-reminders-<time>.tsv`, and the median and
min-max over the rounds to the matching `-aggregate.tsv`. Cell 7 (graceful handover under load) is measured by the
durability chaos rig instead (`src/Testing/DurabilityChaosRig/actor-night.sh`).

### Actors (GH-6936) — measured 2026-12-27

Roles `actor-solo` and `actor-node`, cells in `cells-actors.sh` (see `ActorLane.cs` for the knobs). One actor type,
`RigCounter`, whose handler does nothing but count (`RIG_HANDLER_MS=0`), so every number is Wolverine's own cost per
message: the mailbox, the generated code and the commit of the actor's state (PostgreSQL lightweight saga tables).
Every run starts from a dropped `actor_rig` / `actor_rig_queues` schema; 10 s warmup, 30 s measured, max-rate
publishers (`RIG_SMALL_RATE=-1`). One M-series laptop, compose PostgreSQL and RabbitMQ only (the other containers
stopped), main at cb5c21eda. "Execution" is Wolverine's `wolverine.execution.time` for the actor's messages (handler,
generated code, the actor's transaction); "mailbox wait" is `wolverine.actors.mailbox.wait`.

**Saga vs. actor** (`actor-solo`, PostgreSQL slots x4, 100 actors, 8 publishers; `RIG_ACTOR_RELOAD=1` reloads the
actor from storage for every message, as a saga is, in the same build), in turns:

| arm | r1 | r2 | mean | total p50 / p99 | execution p50 |
|---|---|---|---|---|---|
| actor kept in memory | 3,167/s | 3,220/s | **3,194/s** | 2.53 / 5.4 ms | 1.92 ms |
| reloaded every message | 2,948/s | 2,947/s | **2,948/s** | 3.63 / 7.5 ms | 2.86 ms |

Keeping the actor in memory saves **0.94 ms of execution per message** (the load) and **8%** throughput here. This
single-node cell tops out near 3,200/s whatever the actors do (see the concurrency cell), so the throughput gap is the
smaller of the two numbers to trust; the execution time is the direct one.

**One hot actor** (`actor-solo`, 1 actor, 4 publishers): **711/s and 718/s** (two rounds). Execution p50 **0.81 ms**
of the 1.40 ms each message takes in turn (1/715 s), so the actor's transaction and the code around the handler are
about **58%** of a hot actor's serial time; the rest is outside the execution timer (handing the message over and
marking it handled). That 0.81 ms is the ceiling of what committing several of one actor's messages together (#6956)
could save per message. The publishers outran the actor (about 78,000 published against 36,000 handled), so its
unbounded mailbox grew: mailbox wait p50 775 ms, p99 5.2-5.3 s, and total p50 29 s by the end of the run.

**Many actors, each limit on actors running at once in a slot** (`actor-solo`, 4 slots, 8 publishers, one round):

| `MaxConcurrentActorsPerSlot` | 1,000 actors | 10,000 actors |
|---|---|---|
| 1 | 1,512/s (p50 17 s, backlog) | 1,514/s (p50 20 s, backlog) |
| 10 | 3,204/s | 3,201/s |
| 50 (default) | 3,204/s | 3,217/s |
| 200 | 3,221/s | 3,215/s |

A limit of 1 halves throughput; from 10 up the cell is at its single-node ceiling, so the limit is not what bounds it,
and 1,000 vs. 10,000 actors makes no difference. Nothing here argues for changing the default of 50.

**Slot transports** (`actor-node` x2, Balanced, 4 slots, 100 actors; the publishing node takes the shortcut for its own
slots, and the other node's messages cross the slot transport), in turns:

| slots | round | receiving node through the transport | publishing node (shortcut) | cluster |
|---|---|---|---|---|
| PostgreSQL queues | 1 | 1,428/s, total p50 2.8 s | 1,395/s, p50 1.9 ms | 2,823/s |
| RabbitMQ queues | 1 | 1,251/s, total p50 0.99 s | 925/s, p50 2.2 ms | 2,176/s |
| PostgreSQL queues | 2 | 1,446/s, total p50 2.8 s | 1,315/s, p50 1.8 ms | 2,761/s |
| RabbitMQ queues | 2 | 1,087/s, total p50 0.73 s | 1,185/s, p50 2.8 ms | 2,272/s |

Every published message was handled in all four runs. At saturation the PostgreSQL slot queues carried more (about
1,440/s into the receiving node) than RabbitMQ (1,090-1,250/s), but with a deeper backlog: the latency columns are
backlog at the publishers' full rate, not idle latency. A rate-controlled latency cell per transport is the next thing
to measure.

**Population: a fresh node over many registered actors** (cell 5, role `actor-population`, measured 2026-12-28 at
d0c3b0635; `./cells-actors.sh population`, `RIG_POPULATIONS` for the sizes). One Solo node registers `RIG_GAMES` actors
through their own starting messages, stops, and a fresh node starts on the same database. Its four PostgreSQL queue
slots load every registered actor in the background (`LoadSlotAsync`, then the actors' state in batches of
`LoadBatchSize`, 100); "loaded" is when the last slot logged its "Loaded N registered actor(s)" event, and the probe is
one message sent to one of the actors as soon as `StartAsync()` returned. Heap is `GC.GetTotalMemory(true)` before the
fresh node is built and after its slots loaded, so it includes the host itself.

| registered actors | seeding | `StartAsync()` | all slots loaded | first message handled (after start / after send) | heap growth | per actor |
|---|---|---|---|---|---|---|
| 10,000 | 7.4 s | 1.6 s | 1.7 s | 1.7 s / 70 ms | 21.6 MB | 2.3 KB (host included) |
| 100,000 | 39.7 s | 2.4 s | 5.8 s | 2.5 s / 112 ms | 124 MB | 1.3 KB |
| 1,000,000 | 382 s | 6.5 s | 49.2 s | 6.8 s / 278 ms | 589 MB | 0.6 KB |

No errors were logged while any of the three nodes started. A message to an actor doesn't wait for its slot to finish
loading: at a million actors the probe was handled 6.8 s after the node started, 42 s before the slots had loaded
everything. Loading is about 20,000 actors a second for the node, and the slot's in-memory actors cost well under
1 KB each at that size (the 10,000 row is mostly the host). `StartAsync()` itself grows with the population (1.6 s to
6.5 s); this cell does not say where that time goes.

The first try of this cell found #7061: seeding 10,000 new actors at the default `MaxConcurrentActorsPerSlot` of 50
across 4 slots (200 handlers, each holding a connection) exhausted Npgsql's default pool of 100, and 1,431 starts were
dead-lettered for `NpgsqlException`. The cell now seeds with `MaxConcurrentActorsPerSlot = 10`.

What these numbers are for: the 8.0 default mailbox bound (decision 5.3) — a hot actor's unbounded mailbox grew to
seconds of wait here — and the gated #6956 (group commit, 0.81 ms per message at stake) and #6957. They decide neither.

### Actors (GH-6936) — measured 2026-12-29

`./cells-actors.sh all`, 3 rounds, arms in turns, medians, at e7e353c6e (the Wolverine 7.5 Actors batch). Apple M5 Max (18
cores, 128 GB), postgres:17 and rabbitmq:4-management in Docker, nothing else building. No run failed. The handler only
counts, as above. These replace the numbers of 12/27 for the cells they share.

**Saga vs. actor**, 100 actors:

| store | saga | actor reloaded every message | actor in memory |
|---|---|---|---|
| lightweight | 2,351/s (2,257-2,823, backlog); execution p50 2.84 ms | 2,893/s; 2.91 ms | **3,154/s; 1.97 ms** |
| Marten | 3,181/s; 2.82 ms | 3,160/s; 2.83 ms | **3,589/s; 1.84 ms** |

**One hot actor** sending its own next message, and where its time goes (`hot-actor-split`, means):

| store | messages/s | from message to message | before the handler | after the handler | of that, in the database |
|---|---|---|---|---|---|
| lightweight | 818 | 1.22 ms | 0.002 ms | 1.217 ms | 0.876 ms (72%) |
| Marten | 1,474 | 0.68 ms | 0.002 ms | 0.675 ms | 0.339 ms (50%) |

With outside publishers at full rate: 689/s and 1,006/s, with a backlog. So the most that sharing one commit between
messages (#6956) could give one hot actor is about 3.5 times (lightweight) and 2 times (Marten), and only when it gets more
messages than that by itself. The lightweight store sends the state's update and the inbox update as statements of their
own where Marten sends one batch. That looks like the reason Marten is faster here, but it has not been tested.

**Actors at once per slot**, 1,000 and 10,000 actors: a limit of 1 gives 1,469/s and 1,450/s with a backlog; 10, 50 and
200 all give 3,135-3,151/s.

**Two nodes at a fixed rate** (`transport-latency`, 100 actors), the receiving node's messages, which cross the slot
queue: PostgreSQL polled, total p50 **2,510 ms**, p99 4,953 ms; with `EnableQueueNotifications` **2.4 ms**, p99 4.9 ms.
The publishing node's own slots take the shortcut: 0.50-0.56 ms. The polled number is the listener's 5 second polling
interval after every batch that is not full.

**Transports at saturation**: PostgreSQL 1,310/s into the receiving node plus 1,390/s on the publishing one; RabbitMQ
1,114/s plus 1,062/s.

**Noisy neighbour** (one actor at 50 ms a message): the quiet actors' total p50 0.61 to 0.67 ms, p99 1.09 to 5.33 ms.

**Population** (one run each): 10,000 actors, `StartAsync()` 0.85 s, slots loaded 0.95 s; 100,000 actors, 1.3 s and 5.2 s,
1.3 KB per actor, first message handled 167 ms after it was sent.

**Reminders**, 100,000 actors:

| arm | fired/s | lateness p50 / p99 | CPU ms per second |
|---|---|---|---|
| no reminders | 0 | | 9.5 |
| none due | 0 | | 15 |
| each every 100 s | 1,001 | 578 / 1,086 ms | 433 |
| each every 20 s | 5,000 | 783 / 1,442 ms | 2,072 |
| all overdue at start | 5,812 | all fired 18.0 s after start | |

### Redis (GH-4329) — measured 2026-09-06

`RIG_MAX_RECEIVE` maps to the Redis listener's `BatchSize`, which *is* the XREADGROUP COUNT and
is exactly what the GH-4329 batched dispatch keys off (`streamResults.Length > 1`). So `=1`
reproduces the pre-change one-at-a-time path **inside the same build** — a far stronger A/B than
two worktrees.

| durable cell | r1 | r2 | mean |
|---|---|---|---|
| `RIG_MAX_RECEIVE=1` (pre-GH-4329) | 1,059/s | 1,055/s | **1,057/s** |
| default batch (post-GH-4329) | 2,744/s | 2,729/s | **2,737/s** |

**+159% (2.6x)**, rounds within 0.6% of each other. The durable Redis endpoint had been paying one
inbox-insert round trip per message.

### Outbox store, per store (GH-4369) — measured 2026-09-06

Role `outbox-store`, selected with `RIG_STORE`. Not an end-to-end cell on purpose: GH-4369 changes
exactly one method on three stores, so the honest instrument is that method against the real
database. An end-to-end cell would bury a per-store round-trip change under broker time.

Each round stores a fresh batch of `RIG_STORE_BATCH` (default 100) envelopes twice — once as N calls
to the single-envelope overload (the pre-GH-4369 shape, and still the default-interface behaviour for
any store that does not override the batch), once as one call to the batch overload. **The two arms
alternate order round to round** so neither systematically owns the cold cache, each arm builds its
own envelopes so neither is re-writing rows the other wrote, and the outgoing table is cleared
between rounds so a steadily growing table cannot flatter whichever arm runs first. 20 rounds after
5 warmup rounds.

| store | sequential p50 | batched p50 | speedup |
|---|---|---|---|
| PostgreSQL — the control, batched since GH-4319 | 57.30ms | 2.46ms | **23.3x** |
| Oracle — new `INSERT ALL` | 49.75ms | 3.81ms | **13.1x** |
| RavenDB — new one-session batch | 348.81ms | 5.69ms | **61.4x** |

PostgreSQL is in the table as a **control, not a result**: it already had the batch override, so it
says the harness measures what it claims to. RavenDB is the largest because the un-batched path
opened its own `IAsyncDocumentSession` — and therefore its own HTTP round trip — per envelope.

**Cosmos DB is deliberately absent.** The only Cosmos here is the emulator, and GH-4331 above is the
standing lesson about quoting a number an emulator produced. Its `TransactionalBatch` implementation
is verified by the shared `MessageStoreCompliance` suite; it is not given a throughput claim.

Watch the machine before trusting a round here. These runs had eight orphaned Cosmos emulator
containers resident, which is visible in the p95 spread (PostgreSQL sequential p95 319ms against a
57ms p50) even though the p50 gap is far too large to be noise.

### Fixed-arity batched inserts (GH-4320) — measured 2026-09-06: premise REFUTED, change kept

Same `outbox-store` role, with two additions: an in-build **legacy-shape arm** that runs
`DatabasePersistence.BuildOutgoingStorageCommand` (the per-envelope values-clause form) against the
same database in the same process, and `RIG_VARY_BATCH=1`.

`RIG_VARY_BATCH` exists because of a flaw found in this harness while using it. **A constant batch
size cannot test a plan-cache claim at all**: at a fixed size even the per-envelope form has stable
command text and is auto-prepared like anything else. The defect GH-4320 described is that the text
varies *with* the batch size — and a coalescer produces varying sizes by construction. The flag walks
the size from 2 to 100 on a fixed seed so both arms see the same sequence.

| cell (varying batch size, legacy → fixed arity) | r1 | r2 |
|---|---|---|
| `Max Auto Prepare` unset — **Wolverine's default** | 1.318 → 0.988ms, **1.33x** | 1.057 → 0.771ms, **1.37x** |
| `Max Auto Prepare=20` | 1.100 → 1.138ms, 0.97x | 1.179 → 0.987ms, 1.19x |

**The change is a consistent ~1.35x on the batched insert, and the reason GH-4320 gave for it is
wrong.** Two things sank the plan-cache premise. Wolverine never sets `Max Auto Prepare` and Npgsql
defaults it to 0, so no Wolverine command was being auto-prepared either way. And when it *is* switched
on, the fixed-arity advantage disappears into noise rather than growing — prepared-statement reuse was
never where the cost was. The saving is the smaller command and the parameter count: binding 900
parameters client-side and parsing them server-side is more work than binding 9.

Kept anyway, on the measurement rather than the theory. The structural benefit that holds regardless:
parameter count no longer scales with batch size, so a batch cannot walk towards a provider's
parameter ceiling.

⚠️ **Do not compare absolute numbers across sessions here.** The same sequential arm measured 57.30ms
with eight orphaned emulator containers resident and 29.6ms once they were gone. That is why the legacy
arm is built into the run.

### Durable local queue (GH-4319) — measured 2026-09-06

The only lane with no broker in it: one process publishes into a durable local queue backed by
PostgreSQL and handles the messages itself. That isolates exactly what GH-4319 changes —
`DurableLocalQueue.StoreAndForwardAsync`'s inbox `INSERT`, which used to open its own pooled
connection for one row on every publish.

`RIG_STORE_BATCH=1` sets `StoreIncomingBatchSize` to 1, which is the pre-GH-4319 one-INSERT-per-publish
path **inside the same build**. Run it as `dotnet run -c Release -- local-queue`.

**Coalescing only happens where the application publishes concurrently.** There is no timer, so a
single awaited publish loop never has two writes in flight and forms no batches at all — it pays
nothing and gains nothing. The saturated cell therefore runs `RIG_PUBLISHERS=16`, which is the shape
a server handling concurrent requests actually has. A rig cell at `RIG_PUBLISHERS=1` would measure
this change as a null result, correctly and uselessly.

Two cells, two rounds each, interleaved, `RIG_HANDLER_MS=0 RIG_SEQ=none`:

**Saturated** (`RIG_SMALL_RATE=-1 RIG_PUBLISHERS=16`, 15s warmup + 45s):

| cell | r1 | r2 | mean | publish p50 | publish p99 |
|---|---|---|---|---|---|
| `RIG_STORE_BATCH=1` (pre-GH-4319) | 7,297/s | 7,413/s | **7,355/s** | 2.29ms | 3.69ms |
| default batch 100 (post-GH-4319) | 9,156/s | 9,164/s | **9,160/s** | **1.70ms** | **2.71ms** |

**+24.5% throughput, and latency went DOWN 26% at p50 / 27% at p99.** Round spread inside each arm
is 1.6% and 0.1%, well under the 24% gap. The latency direction is the point, not a bonus: a
time-windowed coalescer here would have moved p50 the other way, which is precisely the shape
GH-3490 measured at a 5,767ms transit p50. Batching that forms only from concurrency takes pressure
off the connection pool instead of adding delay.

**Trickle** (`RIG_SMALL_RATE=8 RIG_LARGE_RATE=0.6`, 20s warmup + 60s) — the safety cell:

| cell | r1 publish p50 | r2 publish p50 | mean |
|---|---|---|---|
| `RIG_STORE_BATCH=1` (pre-GH-4319) | 2.091ms | 2.057ms | **2.07ms** |
| default batch 100 (post-GH-4319) | 2.094ms | 2.130ms | **2.11ms** |

**No measurable change**, and that is the result being looked for: at 8/s the publishes are ~125ms
apart, nothing is ever concurrent, every write goes straight down the per-envelope path. The 0.04ms
gap is inside the round-to-round spread of the *before* arm alone (0.034ms). Throughput is identical
by construction — both arms are rate-controlled and handled all 640 messages.

Measure both cells for any future change here. Throughput alone cannot tell a coalescer that helps
under load from one that quietly taxes a lone publish.

### Azure Service Bus (GH-4331) — measured 2026-09-06: NULL RESULT → **change reverted**

`RIG_ASB_PREFETCH=-1` sets an explicit transport-wide 0, which by design still beat the computed
per-mode default — that was the pre-GH-4331 shape, again inside one build. Preferred over two
worktrees here because the emulator's throughput drifts across container restarts.

The emulator caps around 50 queues and wedges if its objects are deleted underneath it, so this
lane deliberately does **not** tear down its per-run queues the way Redis and NATS do. Restart the
emulator between long sweeps instead.

| buffered cell | r1 | r2 | mean |
|---|---|---|---|
| `RIG_ASB_PREFETCH=-1` (pre-GH-4331) | 34.9/s | 35.1/s | **35.0/s** |
| computed default (post-GH-4331) | 34.7/s | 31.1/s | **32.9/s** |

**No benefit detected.** The post-change arm is marginally lower and its own spread (~11%) exceeds
the gap. Read this as "the cell cannot see it", not "the change is worthless": the emulator tops
out near 35 msg/s with near-zero round-trip latency, and prefetch exists precisely to hide network
latency. Testing it properly needs a real Azure namespace. **Do not quote a throughput number for
GH-4331.**

**Outcome: the change was reverted.** No measured benefit, and prefetch is not free — a buffered
message ages against its Azure Service Bus lock from the moment the *client* holds it, with no
Envelope yet and therefore no `LeaseRenewalTracker` renewal. A default that trades real lock
exposure for an unmeasured gain does not earn its place. The lane and the knob stay; the knob's
polarity flipped. `RIG_ASB_PREFETCH=0` (the default) is now the shipping shape, and a **positive**
value reproduces what GH-4331 proposed — `RIG_ASB_PREFETCH=20` is one receive batch. Re-run this
against a real namespace to settle the issue.

GH-4331 also shipped with a red unit test: `native_ack_prefetch_defaults_4051.every_other_mode_
keeps_the_shipping_default_of_zero` asserts 0 for Buffered/Durable/Inline and was never updated,
so `main` carried a failing Azure Service Bus unit test from #4351 until the revert. The lesson is
in the ledger's own ground rules — run the covering lane, not just the one you were thinking about.

The emulator also needs BOTH connection strings — AMQP on 5673 and management on 5300 — because
AutoProvision goes through the management API. `UseAzureServiceBusEmulator(amqp, management)` is
the wiring; `UseAzureServiceBus(amqp)` alone fails at startup with an HTTP connect error.

### Database queue durable pop (GH-5015 / #5020 / #5021) — measured 2026-10-14: a cost, change kept

Role `db-queue-pop`, selected with `RIG_STORE` (postgresql | sqlserver | mysql | oracle). #5020 and #5021 moved the
durable pop of the database queue transports into an explicit transaction that commits only after
the batch is read -- the fix for popped envelopes stranded on a live node when the reply was lost.
That is one more round trip per poll. Not an end-to-end cell, for the same reason as the outbox-store
lane: the pop is called directly (the PostgreSQL one through reflection, since it only lives on the
internal listener), so no handler or broker time buries the round trip.

Three cells per round, 20 rounds after 5 warmup: 200 pops against an **empty** queue (most polls on
most queues), one pop of a **full batch** (`MaximumMessagesToReceive`, 20), and a **drain** of a
5,000-message backlog. Queue and inbox are cleared between rounds. Before and after are **two
independently built worktrees** -- `274a909d1` (the parent of the #5020 merge) and `c90020ac5` --
running this same lane, three interleaved pairs per store with the order flipped each pair.

| PostgreSQL (p50) | before | after | change |
|---|---|---|---|
| empty pop | 0.39-0.40ms | 0.55-0.56ms | **+0.16ms (+40%)** |
| full-batch pop | 0.75-0.79ms | 0.97-1.05ms | **+0.22ms (+28%)** |
| drain | 9,210-9,260 msg/s | 7,740-8,090 msg/s | **about -14%** |

| SQL Server (p50) | before | after | change |
|---|---|---|---|
| empty pop | 2.98-3.15ms | 3.78-4.29ms | **+1.2ms (+38%)** |
| full-batch pop | 11.7-12.3ms | 11.7-12.0ms | none measurable |
| drain | 1,970-2,110 msg/s | 1,770-1,970 msg/s | **about -11%** |

The first PostgreSQL "before" run is left out of the table: it was 3-4x slower on every cell, a cold
start against a Postgres container another session was also using. The other five runs were tight.

Read it this way: an idle queue polls once per polling interval (5s by default), so the added
fraction of a millisecond is invisible there; the drain number is the pop **ceiling** with no handler
at all, and real handler time sits on top of it. The change was kept because the bug it fixes loses
work. SQL Server pays more than PostgreSQL because Npgsql sends `BEGIN` with the pop itself, while
SqlClient's `BeginTransaction` is a round trip of its own.

The SQL Server cells need `dotnet build -c Release -p:InvariantGlobalization=false`: the rig builds
with invariant globalization, and SqlClient refuses to open a connection under it.

**MySQL**, added afterwards with the same two worktrees and three interleaved pairs. Its pop already
ran in an explicit transaction; what #5021 changed was the `TRUNCATE` of the pop's temp table, which
is an implicit commit -- it ended the transaction, so every statement after it auto-committed -- and
became a `DELETE`.

| MySQL (p50) | before | after | change |
|---|---|---|---|
| empty pop | 1.70-1.88ms | 1.60-2.22ms | none measurable |
| full-batch pop | 3.70-4.20ms | 2.83-3.63ms | **about 20% faster** (median 3.88 -> 3.12ms) |
| drain | 2,570-3,360 msg/s | 3,010-3,410 msg/s | none measurable |

Noisier than the other two stores, but the direction is clear enough: the fix cost MySQL nothing, and
the full-batch pop probably got faster. That fits `TRUNCATE` being DDL that recreates the table and
commits on every poll, where `DELETE` on a 20-row temp table is cheap.

**Tried and not shipped: opening the SQL Server transaction inside the pop's own batch.** Since
`BeginTransaction` is a round trip of its own in SqlClient, the obvious saving is a `BEGIN TRANSACTION`
at the top of the pop's SQL, leaving the `COMMIT` as the only added round trip. Two things got in the
way. A parameterized command runs inside `sp_executesql`, and a transaction begun in that scope does
not outlive it, so the pop had to become a parameterless batch. And under MARS, SQL Server rolls back
a transaction a batch opened as soon as that batch ends, so it only works with MARS off -- which most
connection strings, Wolverine's own test strings among them, do not have. Measured with MARS off on
both sides, `SqlTransaction` against the inline `BEGIN`, three interleaved pairs:

| SQL Server, MARS off (p50) | `SqlTransaction` | inline `BEGIN` |
|---|---|---|
| empty pop | 3.43-4.08ms (median 3.93) | 3.01-3.51ms (median 3.44) |
| full-batch pop | 11.9-12.2ms | 11.9-12.2ms |
| drain | 1,790-2,020 msg/s | 1,840-1,980 msg/s |

At most half a millisecond on an empty pop, with overlapping ranges, nothing on the other two cells,
and only for the minority without MARS -- not worth a second transaction path to keep correct.

### Database queue listeners: pacing and the whole-inbox delete (GH-6777 / GH-6778) — measured 2026-12-20: kept

Follow-up to #6766, which fixed both problems for PostgreSQL. GH-6777: the MySQL and Oracle listeners waited a
flat 250ms after every full batch, so one listener drained at most four batches a second. GH-6778: SQL Server,
MySQL and Oracle ran `delete from queue where id in (select id from inbox where received_at = <address>)` before
every durable pop, which reads the whole inbox, retained `Handled` rows included.

Two knobs were added to the lane for this. `RIG_INBOX_SEED=n` writes `n` `Handled` rows at the queue's own
address before the first round and keeps them through every reset, because an inbox emptied between rounds hides
any cost that grows with it. `RIG_LISTENER_DRAIN=n` adds one end-to-end cell: `n` messages are queued, then a
real durable listener (`MaximumMessagesToReceive` 20, a one-hour polling interval, a handler that only counts)
drains them, timed from the first message handled to the last. The pop cells call the pop directly, so only this
cell can see the pacing. The lane also gained an Oracle store.

Settings: `RIG_INBOX_SEED=400000 RIG_ROUNDS=5 RIG_WARMUP_ROUNDS=2 RIG_EMPTY_POPS=50 RIG_DRAIN_MESSAGES=2000
RIG_LISTENER_DRAIN=2000`. Before is `1f41c99c1` (main with #6766), after is the GH-6777/6778 branch; two
independently built worktrees running the same lane file, built with `-p:InvariantGlobalization=false`, three
interleaved pairs per store with the order flipped each pair, all databases in the local Docker containers.
Pop cells are p50s; the listener drain is one number per run. Ranges are across the three runs.

| Store | Cell | before | after |
|---|---|---|---|
| PostgreSQL (control) | empty pop | 0.39-0.44ms | 0.43-0.44ms |
| | full-batch pop | 0.97-1.09ms | 1.00-1.08ms |
| | pop drain | 20,300-22,500 msg/s | 18,600-21,100 msg/s |
| | listener drain | 11,900-15,000 msg/s | 11,300-14,900 msg/s |
| SQL Server | empty pop | 4.07-5.16ms | 3.69-4.04ms |
| | full-batch pop | 7.26-8.53ms | 6.06-6.53ms |
| | pop drain | 1,760-2,070 msg/s | **3,260-3,550 msg/s** |
| | listener drain | 437-1,857 msg/s | 554-1,907 msg/s |
| MySQL | empty pop | 1.89-1.97ms | 1.66-1.75ms |
| | full-batch pop | 3.33-3.76ms | 2.97-4.46ms |
| | pop drain | 4,080-4,300 msg/s | **5,140-6,080 msg/s** |
| | listener drain | 79-80 msg/s | **1,362-1,440 msg/s** |
| Oracle | empty pop | 0.84-1.07ms | 0.67-0.72ms |
| | full-batch pop | 14.4-19.2ms | 13.8-15.5ms |
| | pop drain | 870-1,090 msg/s | 810-1,060 msg/s |
| | listener drain | 73-75 msg/s | **650-1,240 msg/s** |

Read it this way:

- **PostgreSQL is the control.** Its pop is the same code on both sides (#6766 had already removed its delete,
  and this change only moved its pacing onto the shared helper), so the spread between its columns, up to about
  10%, is this box's noise.
- **The pacing (GH-6777) is the big one.** MySQL and Oracle listeners drained at 79 and 74 msg/s before, just
  under the 80 msg/s that four batches of 20 a second allow. After, they run at about 1,400 and 650-1,240 msg/s,
  limited by the pop and the handler pipeline instead.
- **The delete (GH-6778) shows on the pop cells.** SQL Server's pop drain went up about 70% and MySQL's about
  40% with 400k inbox rows; their empty pops got 10-20% cheaper. On Oracle the delete was cheap against the three
  round trips per envelope its pop still makes (P4 in the 12/20 investigation), so its pop drain is within noise
  and only the empty pop improved. All three stores paid far less for the delete than PostgreSQL did (115ms a poll
  at 405k rows in #6766), but the cost grows with the inbox on all of them.
- **SQL Server's listener drain is bimodal on both sides**, 437-1,907 msg/s before and 554-1,907 after. Its
  listener polls again after any batch without looking at how many messages it already holds, so a fast pop can
  run past `BufferingLimits.Maximum` and sit out a back pressure check. That is P19 in the investigation, it
  predates this change, and the shared pacing helper is the obvious candidate if it is worth fixing.

### Receive-and-mark, recovery claim and the Oracle pop (GH-6781 and the relational durability batch) — measured 2026-12-20

Role `inbox-mark` (`InboxMarkLane.cs`), selected with `RIG_STORE` (postgresql | sqlserver | mysql | sqlite | oracle)
and `RIG_MARK_CELL`:

- `mark`: `MarkIncomingEnvelopeAsHandledAsync` of 100 stored envelopes at one destination, 200 rounds after 20
  warmup, ms per batch (p50) and bytes allocated per envelope.
- `claim`: `TryClaimIncomingAsync` of a page of 100 globally owned rows, what inbox recovery does per page.
- `outbox-delete`: `DeleteOutgoingAsync(Envelope[])` of 10 envelopes with 50,000 other rows in the outbox.
- `drain`: end to end. `RIG_DRAIN_MESSAGES` messages in the store's database queue, then a durable listener
  (`MaximumMessagesToReceive(100)`, `MaximumParallelMessages(64)`) drains them with a handler that does one small
  insert (`RIG_MARK_INSERT=0` for none); first handled to last, with bytes and CPU per message.
- `deserialize`: `EnvelopeSerializer.Deserialize` of one realistic envelope on one thread.

PostgreSQL's schema is dropped and SQLite's file deleted before each run: an index one build creates otherwise
stays for the next build's run, and an older build's migration does not drop it (the first SQLite pass was
contaminated that way and is not reported). Builds, each an independently built worktree: **A** `1f41c99c1` (main
with #6766, before #6769), **B** `4e2f1c470` (#6769 merged), **M** `6ab429e7c` (main with #6810), **C** this branch.
Three interleaved pairs or triples per cell, order flipped each pair, `MSBUILDDISABLENODEREUSE=1`. Ranges are across
runs.

**#6769 on PostgreSQL (A → B → C).**

| Cell | A | B (#6769) | C (+ guard) |
|---|---|---|---|
| mark, ms per 100 | 2.25-2.29 | 0.644-0.652 | 0.645-0.661 |
| mark, B per envelope | 2,055 | 54 | 57 |
| drain, no handler work, msg/s | 27,700-29,500 | 43,600-50,900 | 39,100-50,500 |
| drain, no handler work, B per msg | 5,830 | 3,010 | 3,020 |
| drain, one insert per message, msg/s | 12,400-13,100 | 13,300-13,800 | 11,800-13,200 |
| drain, one insert per message, B per msg | 8,640 | 5,830 | 5,830 |
| deserialize, B per envelope | 3,032 | 1,744 | |
| deserialize, ns per envelope | 519-521 | 425-433 | |

#6769's +73% holds only when the handler does no database work of its own: +55-75% here. With one insert per
message, its own benchmark's shape, the drain is bound elsewhere on this box (Docker PostgreSQL on a laptop) and
moves 3-5%, inside the noise. The allocation claim holds and then some: the shared strings save about 1.3 KB per
envelope read (3,032 → 1,744 B, −17% time), and the drain allocates 2.8 KB less per message. The GH-5423 guard
(C) costs nothing measurable on the mark.

**The other stores (M → C).** C also carries the set-based claim, so the drain column is everything together.

| Store | mark, ms per 100 | mark, B per env | claim, ms per page of 100 | drain, msg/s (20,000, insert) |
|---|---|---|---|---|
| SQL Server | 29.8-30.5 → **3.7-3.8** | 1,552 → 334 | 31.9-32.0 → **4.9-5.3** | 1,330-1,750 → **3,020-3,950** |
| MySQL | 55.6-56.8 → **3.0-3.1** | 2,645 → 460 | 19.3-19.6 → **3.4** | 890-1,400 → **3,560-5,990** |
| SQLite | 3.06-3.17 → **0.31-0.32** | 46,840 → 692 | 0.35-0.36 → **0.28** | 2,240-2,540 → **2,800-3,320** |
| Oracle | 16.5-17.2 → **1.3-1.5** | 5,415 → 680 | 21.8-22.1 → **1.6-1.7** | 690-1,030 → **1,890-2,650** |

SQLite outbox delete of 10 with 50,000 rows queued (GH-6784, the `lower(id)` index): 4.99-5.05ms → **0.08ms**.
MySQL's outbox delete, which matches on the primary key, did not move (0.95-1.05ms both sides), as expected.

**Oracle durable pop (GH-6787)**, role `db-queue-pop` with `RIG_INBOX_SEED=400000 RIG_ROUNDS=5 RIG_WARMUP_ROUNDS=2
RIG_EMPTY_POPS=50 RIG_DRAIN_MESSAGES=2000 RIG_LISTENER_DRAIN=2000`, M → C: full-batch pop 13.7-27.7ms → **6.0-6.1ms**,
pop drain 750-1,130 → **2,070-2,080 msg/s**, listener drain 1,100-1,180 → 870-2,350 msg/s (one low run), empty pop
unchanged (0.62-1.12 → 0.67-0.69ms).

**P19, SQL Server listener on `FullBatchPacing`: not adopted.** Same `db-queue-pop` settings, M against M plus only
that change, four pairs: listener drain 2,070-2,420 msg/s before and 1,170-2,210 after, pop drain 2,830-3,980 and
3,160-3,980. The bimodal 437-1,907 the GH-6777 runs saw did not show on M, and the pacing did not help; it is left
out. SQLite does take the shared pacing, as part of its duplicate-batch fix.

Measured findings and the experiment ledgers live in the deep-dive issues (GH-3490/3492/3493/
3494, all closed with their ledgers) and the `*-PERF-DEEP-DIVE-PLAN.md` documents at the repo
root (session artifacts).
