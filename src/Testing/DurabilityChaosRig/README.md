# Durability chaos rig

An out-of-process crash rig for Wolverine's durability: the outbox, the durable inbox, the database queue
transports, scheduled and retried messages, dead letter replay and the node agents that recover all of them.
A driver runs a producer and several worker processes against a real database (and broker), injects faults at
random from one seed, then checks a ledger of what was sent against what was processed.

It found the envelope id collisions between processes fixed in GH-5399, the non-atomic scheduled retries on
the SQL Server, MySQL, Oracle and SQLite queues fixed in GH-5408, and the ambiguous EF Core commit in GH-5410.

Like `src/Testing/KafkaPerfRig`, it is **not** in either `.slnx` solution and not in CI. Build and run it
on its own.

## Build and run

```bash
MSBUILDDISABLENODEREUSE=1 dotnet build src/Testing/DurabilityChaosRig -c Release

cd src/Testing/DurabilityChaosRig/bin/Release/net10.0
dotnet DurabilityChaosRig.dll driver 180 3 21     # [chaos seconds] [workers] [seed]
```

The driver starts the nodes with `dotnet DurabilityChaosRig.dll worker|producer`, so always run the built
dll rather than `dotnet run`. The exit code is 0 for a clean run, 1 for a run with problems and 2 for a round the
driver aborted before the chaos started: a worker or the producer exited (its log is named in `schedule.log`), or
the producer committed nothing within a minute. A run that sent nothing is never clean.

The nodes start in the Production environment, so the rig asks for runtime code generation itself
(`CritterStackDefaults(x => x.Production.GeneratedCodeMode = TypeLoadMode.Dynamic)` in `Node.Build`); Wolverine 7
otherwise loads only pre-generated handler code there, and every node would die with `MissingPreBuiltTypesException`.
No environment variable is needed. Neither `DOTNET_ENVIRONMENT` nor `ASPNETCORE_ENVIRONMENT` changes this, and
`ASPNETCORE_ENVIRONMENT` alone would not have helped anyway: the nodes use `Host.CreateDefaultBuilder`, which reads
`DOTNET_ENVIRONMENT`.

## Roles

| Role | What it does |
|---|---|
| `driver [seconds] [workers] [seed]` | Runs a whole round. Defaults: 120 seconds, 3 workers, a random seed. |
| `worker` | Handles `Work`, `LocalStep` and `DelayedStep` in Balanced mode with short durability timings. |
| `producer` | Commits batches of `Sent` ledger rows together with their `Work` messages through the outbox. |
| `report` | Reads the ledger of the run in `CHAOS_DIR` again and prints the report. |
| `recover` | Times durable recovery of a seeded outbox or inbox backlog on one node. See [recovery bench](#recovery-bench-recover). |

### What the messages do

- The **producer** commits ten `Sent` rows and ten `Work` messages per transaction: Marten's
  `OutboxedSessionFactory` for `CHAOS_STORE=marten`, `IDbContextOutbox` for `CHAOS_STORE=ef`.
- A `Work` message may:
  - cascade a `LocalStep` to the durable local queue `chaos-local`
  - schedule a `DelayedStep` two seconds later
  - fail on its first attempt, so it goes through a `ScheduleRetry`
  - fail as "poison" until the driver ships a fix, after which it is replayed from the dead letters
- Every handler writes a `Processed` ledger row in its own transaction, which also marks the inbox row
  handled. Two rows for one message and stage is a committed duplicate.

## Faults

The driver waits 2 to 7 seconds between faults and logs each one to `schedule.log`.

| Fault | What happens |
|---|---|
| `kill` | SIGKILL a worker or the producer, then restart it. |
| `term` | SIGTERM, a graceful stop, then restart it. |
| `pause` | SIGSTOP a worker past the 10 second stale node timeout, then SIGCONT. It wakes up after its agents moved. |
| `dbdown` | `docker pause` the database container for a few seconds. |
| `brokerdown` | `docker pause wolverine-rabbitmq-1` for a few seconds. Only with `CHAOS_TRANSPORT=rabbit`. |
| `refuse` | RabbitMQ refuses every publish to the default exchange for 3 to 12 seconds, while the broker stays up and consuming carries on. Only with `CHAOS_TRANSPORT=rabbit`. See [below](#native-ack-and-inline-listeners-and-a-broker-that-refuses-sends). |

After the chaos period the driver stops the producer, resumes anything paused, and polls the ledger every
5 seconds until the run is clean or stops changing for 3 minutes.

## Actors (GH-6937)

`CHAOS_ACTORS=1` (with `CHAOS_STORE=marten`) sends the producer's batches to a fixed population of document actors
(`ChaosActor`, kept in Marten with `IRevisioned`) instead of the work queue. Each message goes to the actor its id maps
to, so the report can work the actor out again. The actors' slots are sharded PostgreSQL queues
(`CHAOS_TRANSPORT=pgqueue`, the default) or RabbitMQ queues (`CHAOS_TRANSPORT=rabbit`), four of them, shared by the
workers of a Balanced cluster: a fault that takes a worker away moves its slots to the others.

Every handler writes its ledger row in the actor's own transaction, and the actor keeps a count of what it applied and
an order-free hash of the message ids. The report holds each actor's count and hash against the ledger's, on top of the
usual lost, duplicated and stuck checks; an actor that disagrees makes the run unclean and is listed.

Two more figures are measured and printed on the report's `actors:` line, but never make a run unclean (#6937):

* **Overlapping runs**: every handler run also writes a row to `chaos_actor_runs` (actor, node, start, end) on a
  connection of its own, outside the actor's transaction, so a run whose save then loses its version check counts too.
  Two runs of one actor on two nodes whose times overlap are two live copies of that actor. Expected to be zero with the
  fence on, or with a single active consumer on RabbitMQ
* **Time without an owner**: for every time an actor's committed messages move from one node to another, the time from
  the last one on the old node to the first on the new one, as p50, p95 and max. With a steady producer that is close
  to how long the actor's slot was without an owner after the fault that moved it

| Variable | Values | Default |
|---|---|---|
| `CHAOS_ACTORS` | `1` for the actor workload | off |
| `CHAOS_ACTOR_COUNT` | how many actors share the messages | `40` |
| `CHAOS_FENCE` | `1` turns `FenceExclusiveDatabaseQueueListeners` on, `0` turns it off; unset leaves Wolverine's default, which since 7.5 (#7056) is on for actor slots on PostgreSQL queues in a Balanced cluster | unset |
| `CHAOS_RABBIT_SAC` | `1` declares the RabbitMQ slot queues with `SingleActiveConsumer()`, `0` with `WithoutSingleActiveConsumer()`; unset leaves Wolverine's default, which since 7.5 (#7057) is a single active consumer for actor slot queues. The driver deletes the slot queues before every actor run on RabbitMQ, since the broker refuses to declare an existing queue again with other arguments | unset |

```bash
# Actors on PostgreSQL slots, default faults
CHAOS_ACTORS=1 dotnet DurabilityChaosRig.dll driver 120 3 7
# The same with the fence on, frozen owners only
CHAOS_ACTORS=1 CHAOS_FENCE=1 CHAOS_FAULTS=pause:1 dotnet DurabilityChaosRig.dll driver 120 3 11
# Actors on RabbitMQ slots
CHAOS_ACTORS=1 CHAOS_TRANSPORT=rabbit dotnet DurabilityChaosRig.dll driver 120 3 7
```

**Ledger, 2026-12-28** (main at cb5c21eda, one M-series laptop, 3 workers, 40 actors, 120 s of chaos):

| Run | Faults (seed) | Result |
|---|---|---|
| PostgreSQL slots, calm | none (1), 30 s | CLEAN, 6,250 sent; actors' state = ledger |
| PostgreSQL slots | `kill:6,term:2,pause:2,dbdown:1` (7) | CLEAN, 17,330 sent |
| PostgreSQL slots, fence on | `pause:3,kill:1` (11) | CLEAN, 21,720 sent |
| PostgreSQL slots, fence off | `pause:3,kill:1` (13) | **49 dead letters** (`ConcurrencyException`), state = ledger: #7056 |
| RabbitMQ slots | `kill:6,term:2,pause:2,dbdown:1,brokerdown:1` (7) | **10 dead letters** (`ConcurrencyException`), state = ledger: #7057 |

No run lost or duplicated an applied message, and no actor's state ever disagreed with the ledger. What went wrong in
the two unclean runs is the same thing: a frozen owner woke up next to the slot's new owner, their saves conflicted, and
after the actor's one built-in retry the message was dead-lettered, because the rig has no application rule for
`ConcurrencyException`. The fence (PostgreSQL) closed it.

**Ledger, 2026-12-28, afternoon** (main at d0c3b0635, where the fence is on by default for Balanced actor slots on
PostgreSQL queues, #7056, and RabbitMQ actor slot queues did not have a single active consumer by default yet, so the
plain "RabbitMQ slots" rows are what `CHAOS_RABBIT_SAC=0` runs now; same laptop, compose PostgreSQL and RabbitMQ only, 3 workers, 40 actors, 120 s of chaos).
With the overlap and time-without-an-owner figures (#6937) and the `CHAOS_RABBIT_SAC` knob (#7057):

| Run | Faults (seed) | Result | Overlapping runs (actors) | Handovers, time without an owner p50 / p95 / max |
|---|---|---|---|---|
| PostgreSQL slots, `CHAOS_FENCE=0` | `pause:3,kill:1` (13) | **9 dead letters** (`ConcurrencyException`), state = ledger | 32 (10) | 48, 13.5 / 27.3 / 27.3 s |
| PostgreSQL slots, fence left at the default (on) | `pause:3,kill:1` (13) | CLEAN, 23,010 sent | 0 | 28, 14.9 / 22.5 / 23.4 s |
| RabbitMQ slots | `kill:6,term:2,pause:2,dbdown:1,brokerdown:1` (7) | **4 dead letters** (`ConcurrencyException`), state = ledger | 24 (7) | 136, 1.6 / 11.1 / 14.7 s |
| RabbitMQ slots, `CHAOS_RABBIT_SAC=1` | the same (7) | CLEAN, 20,520 sent | 2 (2) | 44, 10.3 / 12.4 / 12.6 s |
| RabbitMQ slots | the same (21) | **3 dead letters** (`ConcurrencyException`), state = ledger | 12 (4) | 66, 2.7 / 13.9 / 14.1 s |
| RabbitMQ slots, `CHAOS_RABBIT_SAC=1` | the same (21) | CLEAN, 19,290 sent | 0 | 30, 4.1 / 10.1 / 10.7 s |

What it says:

* The fence's new default does what the opt-in did: no overlapping runs, no dead letters. With it turned off the same
  schedule dead-letters again (9 here, 49 in the morning's run: the count depends on how the pauses line up)
* On RabbitMQ, `SingleActiveConsumer()` closed the dead letters on both seeds, and nearly all the overlap. The 2
  overlapping runs left on seed 7 resolved through the actor's own retry (the run was clean); the likeliest cause is the
  handover itself, where the broker hands a departing consumer's unacknowledged messages to the next one while the old
  node may still be finishing them
* The price on RabbitMQ is a longer typical handover (p50 1.6-2.7 s without, 4.1-10.3 s with), because the new owner
  only gets messages once the old consumer is gone; the worst case is about the same (p95 10-14 s either way)
* "Time without an owner" counts from the last message an actor committed on the old node to the first on the new
  one, so it includes the gap the fault itself made (a frozen node's 13-21 s pause, a killed node's stale timeout)

Not built yet from the planned scenarios: the event-sourced, stepped, reminder and long-step actors, actor-to-actor
cascades, the Toxiproxy network cut, five workers with rolling restarts, and the stuck-registry check.

## Knobs

| Variable | Values | Default |
|---|---|---|
| `CHAOS_STORE` | `marten` (PostgreSQL), `ef` (EF Core on SQL Server), `efpg` (EF Core on PostgreSQL), `mysql`, `oracle` or `sqlite` | `marten` |
| `CHAOS_TRANSPORT` | `pgqueue`, `rabbit`, `sqlqueue`, `mysqlqueue`, `oraclequeue` or `sqlitequeue` | `pgqueue` |
| `CHAOS_FAULTS` | weights, e.g. `kill:6,term:2,pause:2,dbdown:1,brokerdown:1`. Add `net:N` with `CHAOS_TOXIPROXY=1`. Empty means a calm baseline. | `kill:6,term:2,pause:2,dbdown:1,brokerdown:1` |
| `CHAOS_LISTENER` | how the workers listen to the work queue: `durable` (the durable inbox), `nativeack` (`ProcessInParallelWithNativeAcks()`, RabbitMQ only) or `inline` (`ProcessInline()`) | `durable` |
| `CHAOS_SCHEDULED_FIRST_MS` | `ScheduledJobFirstExecution` in milliseconds, how soon after it starts a node first polls for due scheduled messages | `1000` |
| `CHAOS_HANDLER_DELAY` | `min-max` milliseconds every `Work` handler waits, e.g. `500-3000` for long handlers | `0-40` |
| `CHAOS_RETRY_COOLDOWN` | seconds a first-attempt failure waits before its `ScheduleRetry` | `1` |
| `CHAOS_TENANTS` | `1` (`CHAOS_STORE=marten` only) gives each tenant its own database, see below | off |
| `CHAOS_TENANT_PORT` | the port of the PostgreSQL that holds tenant `blue` | `5445` |
| `CHAOS_TOXIPROXY` | `1` routes the nodes' PostgreSQL traffic through Toxiproxy and enables the `net` fault | off |
| `CHAOS_DB_CONTAINER` | the container `dbdown` pauses, when it is not the compose default | per store |
| `CHAOS_POISON` | the share of `Work` messages that are poison, e.g. `0.05` | off |
| `CHAOS_SHORT_TIMEOUTS` | `1` adds `Command Timeout=5` to the connection string, which produces commits where "the error may mean it succeeded" | off |
| `CHAOS_SCHEMA` | the schema for the ledger and the message store. The queue tables go in `{schema}_queues`. | `chaos` |
| `CHAOS_DIR` | where the logs go | a new folder under `$TMPDIR/durability-chaos` |

Each database queue needs its own store: `pgqueue` with `marten` or `efpg`, `sqlqueue` with `ef`, `mysqlqueue`
with `mysql`, `oraclequeue` with `oracle`, `sqlitequeue` with `sqlite`. `rabbit` works with any store.

The `mysql`, `oracle` and `sqlite` stores have no transactional middleware for a plain connection, so
`AdoWorkHandler` does it by hand: one ADO.NET transaction holds the ledger row, the cascaded messages through an
enlisted `DatabaseEnvelopeTransaction`, and the mark that retires the envelope's inbox row. The driver creates their
`sent` and `processed` tables (`chaos_sent` and `chaos_processed` on Oracle). Oracle always uses the `WOLVERINE`
schema, whatever `CHAOS_SCHEMA` says, and SQLite uses `chaos.db` in `CHAOS_DIR`. SQLite takes one writer at a
time, so run it with one worker (`driver 120 1 <seed>`); there is no `dbdown` for it. The driver drops and recreates
both schemas at the start of each run, and on RabbitMQ deletes `chaos-work` and purges
`wolverine-dead-letter-queue`.

Examples:

```bash
# Calm baseline on the PostgreSQL queue
CHAOS_FAULTS= dotnet DurabilityChaosRig.dll driver 30 3 1

# RabbitMQ with Marten, default faults
CHAOS_TRANSPORT=rabbit dotnet DurabilityChaosRig.dll driver 120 3 7

# SQL Server with EF Core, 5 second command timeouts and poison messages
CHAOS_STORE=ef CHAOS_TRANSPORT=sqlqueue CHAOS_SHORT_TIMEOUTS=1 CHAOS_POISON=0.05 \
  dotnet DurabilityChaosRig.dll driver 180 3 23
```

### Native ack and inline listeners, and a broker that refuses sends

GH-6931. A retry scheduled by a native ack or inline listener parks in the inbox at the address of the queue it came
from. When it comes due, the scheduled poller hands it to the listener on that node. If it went to the queue's
sending agent instead, nothing durable stood behind the send: the inbox row was deleted, and a send that failed lost
the message. Every listener the rig had used the durable inbox, and no fault made a send fail, so it could not see
that loss. `CHAOS_LISTENER=nativeack` (or `inline`) and the `refuse` fault make it show up in the ledger as lost
`work` rows.

With `CHAOS_TRANSPORT=rabbit` the nodes connect as their own RabbitMQ user, `chaos`, which the driver creates at the
start of each run with every permission. The `refuse` fault takes away that user's write permission on
`amq.default` with `rabbitmqctl set_permissions` and gives it back afterwards, the `ACCESS_REFUSED` of the report.
A channel caches the permission checks it has already passed, so both changes also close the user's connections
(`close_all_user_connections`) and the nodes reconnect under the new permission. The fault is a connection drop as
well as a refusal.
Binding a queue needs write on the queue, not the exchange, so a node restarted during the fault still starts. Nothing
else using the broker is affected, and the next run's reset restores the permission if a run dies in the middle of
the fault.

The windows in which a due retry finds no listener on its node are short. On a worker restart in Solo mode, the
tenant databases (`CHAOS_TENANTS=1`) are polled by their durability agents before the transports start, and
`CHAOS_SCHEDULED_FIRST_MS` brings that first poll forward. A node that does not listen to the queue at all, such as
the producer, still forwards a due retry to the broker through its sending agent.

The producer's route to `chaos-work` uses the durable outbox (`UseDurableOutbox()`), so its commits are what the
ledger says they are. A worker's endpoint for the same queue takes its mode from `CHAOS_LISTENER`, though, because one
`Mode` covers both directions. When the producer dies, a worker's durability agent recovers its outbox rows and sends
them through that worker's sending agent, which under `nativeack` or `inline` has no outbox. A refused send there is
lost; the first runs (2026-12-26) showed losses of this kind on both sides of the GH-6931 change.

A native ack or inline listener is at-least-once: a kill between the handler's commit and the broker ack runs the
message again. In those modes the report counts duplicates but does not hold them against the run. Losses still make
it unclean.

```bash
CHAOS_TRANSPORT=rabbit CHAOS_LISTENER=nativeack CHAOS_FAULTS=refuse:4,kill:3,term:1 \
  dotnet DurabilityChaosRig.dll driver 120 3 31

# A Solo node and a database per tenant, polling 50 ms after it starts
CHAOS_TRANSPORT=rabbit CHAOS_LISTENER=nativeack CHAOS_DURABILITY=solo CHAOS_TENANTS=1 CHAOS_SCHEDULED_FIRST_MS=50 \
  CHAOS_FAULTS=refuse:3,kill:3 dotnet DurabilityChaosRig.dll driver 120 1 32
```

### Network faults with Toxiproxy

`CHAOS_TOXIPROXY=1` (PostgreSQL stores only) points the nodes at a Toxiproxy proxy on port 25433 instead of the
database, and the `net` fault adds one toxic for 3 to 10 seconds: 1 to 6 seconds of latency, `reset_peer` on half
the traffic, or a black hole that closes connections after 4 seconds. The driver itself connects directly.

```bash
docker run -d --name wolverine-toxiproxy -p 8474:8474 -p 25433:25433 ghcr.io/shopify/toxiproxy:2.9.0

CHAOS_TOXIPROXY=1 CHAOS_SHORT_TIMEOUTS=1 CHAOS_FAULTS=net:6,kill:1 dotnet DurabilityChaosRig.dll driver 120 3 61
```

The proxy forwards to `host.docker.internal:5433` (`CHAOS_TOXIPROXY_UPSTREAM`), and the API is at
`http://localhost:8474` (`CHAOS_TOXIPROXY_API`).

### A database per tenant

`CHAOS_TENANTS=1` turns the Marten store into Marten's database-per-tenant tenancy. Tenant `red` is the
`{schema}_tenant` database on the main PostgreSQL, and tenant `blue` is a database with the same name on a second
PostgreSQL at `CHAOS_TENANT_PORT`. The producer alternates batches between the two tenants, and the report adds up
the ledger and the inboxes over the main database and both tenant databases. With
`CHAOS_DB_CONTAINER=wolverine-tenant-pg`, a `dbdown` fault takes only `blue` away. The main database (queues,
nodes, the main inbox) and `red` keep working.

The two tenant databases share a name on one host on purpose, because that is what GH-5435 was: their agent Uris
collided, and `blue` never got a durability agent.

```bash
docker run -d --name wolverine-tenant-pg -p 5445:5432 -e POSTGRES_USER=postgres -e POSTGRES_PASSWORD=postgres \
  postgres:17 -c max_connections=300

CHAOS_TENANTS=1 CHAOS_DB_CONTAINER=wolverine-tenant-pg CHAOS_FAULTS=kill:4,term:2,pause:2,dbdown:3 \
  dotnet DurabilityChaosRig.dll driver 120 3 81
```

## Recovery bench (`recover`)

GH-6779 / GH-6789. One process, no faults: it drops and recreates `CHAOS_SCHEMA` on the compose PostgreSQL, seeds a
backlog straight into the outbox or the inbox, owned by no node, through a node whose recovery is held off, then starts
a fresh Solo node and samples once a second until the backlog is drained or `BENCH_TIMEOUT` runs out. The ledger is in
memory: every message id the destination (outbox) or the handler (inbox) saw, so duplicates and losses are exact.

```bash
CHAOS_SCHEMA=bench BENCH_MODE=outbox BENCH_BACKLOG=100000 dotnet DurabilityChaosRig.dll recover
CHAOS_SCHEMA=bench BENCH_MODE=outbox BENCH_BACKLOG=20000 BENCH_RATE=500 dotnet DurabilityChaosRig.dll recover
CHAOS_SCHEMA=bench BENCH_MODE=inbox BENCH_BACKLOG=10000 BENCH_HANDLER_MS=20 dotnet DurabilityChaosRig.dll recover
```

The outbox destination is `bench://slow`, a broker-free transport in `RecoveryBench.cs` whose sends wait on a fixed
rate. `BENCH_SENDER=batched` (the default) puts a `BatchedSender` in front of it, the shape of Kafka, Azure Service Bus,
SQS, SNS, Pub/Sub, Redis Streams, MQTT, TCP and HTTP, where a send returns once the envelope is queued for a batch.
`BENCH_SENDER=inline` returns only once the envelope is "delivered", the shape of RabbitMQ and the database queues. The inbox destination is the durable
local queue `bench-inbox`.

| Variable | Meaning | Default |
|---|---|---|
| `BENCH_MODE` | `outbox` or `inbox` | `outbox` |
| `BENCH_BACKLOG` | rows to seed | `10000` |
| `BENCH_RATE` | messages a second the outbox destination takes; `0` is as fast as it can | `0` |
| `BENCH_SENDER` | `batched` or `inline` | `batched` |
| `BENCH_HANDLER_MS` | how long each inbox handler takes | `0` |
| `BENCH_PARALLEL` | `MaximumParallelMessages` of the inbox queue | `10` |
| `BENCH_POLL_MS` | `ScheduledJobPollingTime`, when not the default 5 seconds | default |
| `BENCH_SETTINGS` | `DurabilitySettings` values, e.g. `OutboxRecoveryMaxInFlight=1000000,OutboxRecoveryMaxPagesPerPass=1`. Set by reflection, so the rig builds against a Wolverine without them; one the build lacks is reported as `absent` | none |
| `BENCH_TIMEOUT` | seconds before the run gives up and reports the rate so far | `300` |
| `BENCH_LABEL` / `BENCH_RESULTS` | a label for the run, and a file to append its summary JSON to | none |

`CHAOS_DIR` gets `timeline.csv` (once a second: delivered, outbox rows, outbox rows owned by the node, inbox rows still
`Incoming`, the sending agent's queue depth, the listener's queue count, the managed heap) and `summary.json`. The
outbox rows owned by the node are the recovered envelopes it holds in memory: claimed, and not yet sent and deleted.
That count works on any build; `agent_depth` is GH-6779's `ISendingQueueDepth` and reads -1 on a build without it. The
exit code is 0 for a clean run, 1 for duplicates, losses or rows left behind, and 3 for a run that timed out.

For a before/after pair, build two worktrees independently, each with this rig code, and interleave the runs:
`recover-bench.sh` does that. It is the same in every worktree, so only the product code differs.

### Ledger

**2026-12-20, GH-6779 (#6812).** PostgreSQL (compose, 5433), one Solo node, default timings (`ScheduledJobPollingTime`
5 s, `RecoveryBatchSize` 100), one M-series laptop. `main` is origin/main at f7fc72869 plus this rig; `branch` is #6812
at 795ae4f50; `pr6768` is #6768's head plus this rig. Two independently built worktrees per comparison, interleaved,
3 pairs per cell, medians with the range. Every completed run was clean (no duplicates, nothing lost, nothing left).
"Timed out" runs report the rate up to the cap.

| Cell | main msg/s | branch msg/s |
|---|---|---|
| outbox 10k, batched sender | 21.7 (timed out at 60 s) | 33,835 (32,663-39,149) |
| outbox 100k, batched sender | 20.9 (timed out at 120 s) | 2,215 (2,214-2,215), 45 s |
| outbox 10k, inline sender | 21.7 (timed out at 60 s) | 3,149 (1,944-3,212) |
| outbox 20k, destination at 500 msg/s | 21.2 (timed out at 90 s) | 495 (495-495) |
| inbox 10k, 0 ms handler | 1,902 (1,890-1,924) | 11,851 (11,684-11,879) |
| inbox 100k, 0 ms handler | 7,098 (6,950-7,178) | 10,656 (10,254-11,520) |
| inbox 10k, 20 ms handler, 10 parallel | 215 (215-215) | 454 (453-455) |
| inbox 100k, 20 ms handler, 10 parallel | 204 (202-206, timed out at 300 s) | 452 (446-453), 221 s |

The outbox 100k cell runs at the default page cap's ceiling: 100 pages of 100 per pass. The inbox 20 ms cells run at
the handlers' capacity on the branch (10 × 50 msg/s = 500) and at about one buffer (1,000) per 5 s poll on main, which
is H1 of #6789. The listener's queue never went above its `BufferingLimits.Maximum` of 1,000 on either build.

Memory against a slow destination (outbox 20k, `BatchedSender` destination taking 500 msg/s):

| Build | msg/s | peak envelopes held by the node (claimed, not yet sent) | peak `QueueDepth` |
|---|---|---|---|
| pr6768 | 493 (490-496) | 17,400 | n/a |
| branch | 495 (493-496) | 1,000 | 1,000 |
| main | 21.2 | 100 | n/a |

## Containers

The rig connects through `src/Servers.cs`, so it uses Wolverine's own `docker compose` services.

| Mode | Containers |
|---|---|
| `CHAOS_STORE=marten` | `wolverine-postgresql-1` |
| `CHAOS_STORE=ef` | `wolverine-sqlserver-1` |
| `CHAOS_TRANSPORT=rabbit` | `wolverine-rabbitmq-1` as well |
| `CHAOS_STORE=mysql` | `wolverine-mysql-1`, or any MySQL 8 through `WOLVERINE_MYSQL` and `CHAOS_DB_CONTAINER` |
| `CHAOS_STORE=oracle` | `wolverine-oracle-1`, or any Oracle Free 23 through `WOLVERINE_ORACLE` and `CHAOS_DB_CONTAINER` |
| `CHAOS_STORE=sqlite` | none |

Weasel's own containers hold ports 3306 and 1521 on a machine that also works on Weasel. Run MySQL and Oracle on
spare ports instead and point the rig at them:

```bash
docker run -d --name wolverine-mysql-3316 -p 3316:3306 -e MYSQL_ROOT_PASSWORD=P@55w0rd -e MYSQL_DATABASE=wolverine \
  mysql:8.0 --max-connections=500
docker run -d --name wolverine-oracle-1531 -p 1531:1521 -e ORACLE_PASSWORD=P@55w0rd -e APP_USER=wolverine \
  -e APP_USER_PASSWORD=wolverine -v $PWD/docker/oracle:/container-entrypoint-initdb.d gvenzl/oracle-free:23-slim

export WOLVERINE_MYSQL="Server=localhost;Port=3316;Database=wolverine;User=root;Password=P@55w0rd;"
export WOLVERINE_ORACLE="User Id=wolverine;Password=wolverine;Data Source=localhost:1531/FREEPDB1"
CHAOS_STORE=mysql CHAOS_TRANSPORT=mysqlqueue CHAOS_DB_CONTAINER=wolverine-mysql-3316 dotnet DurabilityChaosRig.dll driver 120 3 51
```

```bash
docker compose up -d postgresql sqlserver rabbitmq
```

`dbdown` and `brokerdown` pause these containers by name, so anything else using them during a run sees the
outage too.

## Reading the result

The last line of the driver's output, also written to `schedule.log`, starts with `CLEAN:` or `PROBLEMS:`.

A run is **clean** when every `Sent` message has exactly one `work` row, every `Work` that cascaded has
exactly one `local` and one `delayed` row, and nothing is left behind (with `CHAOS_LISTENER=nativeack` or `inline`,
at least one of each, see [above](#native-ack-and-inline-listeners-and-a-broker-that-refuses-sends)):

- no inbox rows still `Incoming` or `Scheduled`
- no outbox rows
- no database dead letters
- with RabbitMQ, nothing in `wolverine-dead-letter-queue`

The report also prints the slowest latency per stage, from the producer's commit to the handler's commit.

### Investigating a run that is not clean

The report prints the offending rows. Then:

1. Look up the fault times around the message in `schedule.log`. Times there are seconds since the driver
   started, and each line also has the clock time.
2. Look up the message's `Sent` and `Processed` rows in the ledger, and its inbox rows, matched by the
   message body.
3. Search the worker logs (`w1.log`, `w2.log`, ... and `producer.log` in `CHAOS_DIR`) for the envelope id.
4. Rerun the same seed to check whether it is deterministic. Faults come from the seed, but timing does not,
   so expect the shape to repeat rather than the exact rows.
5. File one issue per finding, with a deterministic test where possible. The rig is for finding bugs, not
   for proving fixes.

## Gotchas

- The driver starts each node under `/bin/sh -c 'dotnet ... ; true'` and sends signals to the `dotnet`
  grandchild. .NET's child process tracking spins once a **direct** child is SIGSTOPped, which stalls the
  driver itself.
- SqlClient refuses `InvariantGlobalization`, so do not turn it on in the project.
- Concurrent runs need different `CHAOS_SCHEMA` values. With `dbdown` they also need different database
  containers, because a pause takes down every run using that container.
- Build with `MSBUILDDISABLENODEREUSE=1`. Restarted nodes and leftover MSBuild nodes add up quickly.
- Several processes on one machine share an inbox here. Before GH-5399, envelope ids collided between them,
  which looked exactly like lost messages. Check for id collisions before theorising about recovery races.
