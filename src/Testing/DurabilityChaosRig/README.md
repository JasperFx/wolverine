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
| `worker` | Handles `Work`, `LocalStep` and `DelayedStep` in Balanced mode with short durability timings. With `CHAOS_ACTORS=1` it owns actor slots instead, see [Actors](#actors-gh-6937). |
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
| `roll` | A rolling restart: SIGTERM every worker and start it again, one after another, giving each a few seconds to join before the next one goes. Never drawn unless `CHAOS_FAULTS` names it. |
| `brokerdown` | `docker pause wolverine-rabbitmq-1` for a few seconds. Only with `CHAOS_TRANSPORT=rabbit`. |
| `refuse` | RabbitMQ refuses every publish to the default exchange for 3 to 12 seconds, while the broker stays up and consuming carries on. Only with `CHAOS_TRANSPORT=rabbit`. See [below](#native-ack-and-inline-listeners-and-a-broker-that-refuses-sends). |

After the chaos period the driver stops the producer, resumes anything paused, and polls the ledger every
5 seconds until the run is clean or stops changing for 3 minutes.

## Actors (GH-6937)

`CHAOS_ACTORS=1` (with `CHAOS_STORE=marten`) replaces the work queue with actors. The workers share the actors' slots
in a Balanced cluster, so a fault that takes a worker away moves its slots to the others. The slots are sharded
PostgreSQL queues (`CHAOS_TRANSPORT=pgqueue`, the default) or RabbitMQ queues (`CHAOS_TRANSPORT=rabbit`), four of them
unless `CHAOS_ACTOR_SLOTS` says otherwise. Without `CHAOS_ACTORS` nothing here applies and every other scenario runs as
it always has.

### The workload

Five kinds of actor run at once (`Actors.cs`):

| Actor | What it does |
|---|---|
| `ChaosActor` (document) and `ChaosEventActor` (event-sourced) | The population. The producer's batches go to them, each message to the actor its id maps to, so the report can work the actor out again. With `CHAOS_ACTOR_STORE=both` every other actor is event-sourced. |
| The same two, as senders | A share of the producer's messages (`CHAOS_ACTOR_HOPS`) makes its actor send a numbered message on to another actor, one to three actors along, through the outbox. Document actors send to event-sourced ones and the other way round. |
| `ChaosStepper` | Stepped work: every step is a message the actor sends itself, and the cursor is saved with the step. |
| `ChaosReminderActor` | An interval reminder every 2 seconds, declared with `[ActorReminder]`. Every tick arms a one-time reminder due 0.5 to 3 seconds later. It keeps the numbers of the ones still out, and completes only when none is. It used to count firings, so one that fired twice hid one that had not fired yet, and the report called that one lost. |
| `ChaosLongStepActor` | A long `ActorStep`: 20 pages of 250 ms, with a checkpoint per page in a table of its own (`chaos_step_checkpoints`), because the actor's state rolls back with an interrupted step. One step after another. |

The producer starts the steppers, the reminder actors and the long steps with its first batch. A marker row is
committed with those messages, so a producer that is killed and started again does not start them twice. They drive
themselves from then on and read the driver's `stop-producing` file to finish: a stepper stops at its next step, a
long step after the run it is in, and a reminder actor completes (`MarkCompleted()`) at the first tick that finds every
armed one-time reminder fired. The ledger then has an end to be checked against.

Every node is told which process it is (`CHAOS_INCARNATION`): `w2.3` is the third process started as `w2`. The actor
ledger records that instead of the bare name, so a slot that moves from a killed worker to the worker started in its
place counts as a move.

### The ledger and its checks

Every handler writes its ledger row in the actor's own transaction: a `Processed` row for the producer's numbered
messages (stage `work`) and for the hops (stage `hop`), an `ActorEntry` row for everything else (a step, a tick, an armed
or fired one-time reminder, a finished long step). Three more tables are written on connections of their own, outside
the actors' transactions: `chaos_actor_runs` (every handler run, with its node, start and end), `chaos_step_work` and
`chaos_step_checkpoints` (the pages of the long steps), and `chaos_faults` (every fault the driver injected, with its
target and its start and end).

A run is **clean** when the usual checks hold (`Sent > 0`, nothing lost, duplicated, left in the inbox or the outbox, or
dead-lettered) and every one of these is zero. They are in `ActorLedger.cs`, and each prints the rows it objects to:

| In the summary | What it holds the run to |
|---|---|
| `lost hops` | Every message an actor was told to send another actor is in the ledger. A hop in the ledger twice is a `duplicate`, like any other. |
| `actors disagreeing with the ledger` | Each population actor keeps a count and an order-free hash of the messages it applied, and another pair for the hops it received. Both must equal what the ledger has for that actor. An event-sourced actor's stream must hold exactly one event per applied message as well. |
| `event-sourced actors missing their starting event` | The one disagreement the rig knows by name, counted apart: an event-sourced actor whose stored state has every event of its stream but the first, the event of the message that started it. See [the first smoke runs](#the-first-smoke-runs-and-what-they-found). `CHAOS_ACTOR_ALLOW=starting-event` keeps counting it and stops holding it against the run. |
| `step problems` | Per stepper, the steps in the ledger in the order they were written are 1, 2, 3, ... with none missing, repeated or ahead of the one before it, and the stepper's cursor is where the ledger ends. |
| `reminder problems` | The ticks are numbered by the actor without a gap or a repeat. Tick n is never earlier than n intervals after the actor was created (occurrences are at least an interval apart, so an earlier one fired twice). Every armed one-time reminder fired exactly once. Nothing fired after the actor completed, and no row of a completed actor is left in `wolverine_actor_reminders`. |
| `long step problems` | Every finished run of a long step is in the ledger exactly once and has all its checkpoints. No page was worked again after its checkpoint was written, unless the node that wrote the checkpoint was still running then (see below). |
| `actors not finished` | A stepper, a reminder actor or a long step that never started, or has not reached its end. This is what a lost self-sent step, a lost reminder or a step that never resumed looks like. |

While the cluster settles, `actors not finished` counts down; the run is judged once it is zero or nothing has changed
for three minutes.

### What is measured

The final report adds an `actors:` block. None of it makes a run unclean:

* **Handler runs begun while another node was still running the same actor**: two live copies of one actor, from
  `chaos_actor_runs`. Expected to be zero with the fence on, or with a single active consumer on RabbitMQ. (The tables
  from 2026-12-28 below counted overlapping pairs of runs with SQL. This counts runs, so the numbers are not comparable.)
* **Time without an owner, by what took the owner away**: for every time an actor's committed work (the producer's
  messages for the population, the steps for the steppers) moves from one process to another, the time from the last
  row on the old owner to the first on the next. Each move is attributed to the fault that hit the old owner in that
  window (`kill`, `term`, `roll`, `pause`), else to an outage at that time (`dbdown`, `brokerdown`, `net`, `refuse`),
  else to `rebalance`: no fault, the cluster moved a slot to a node that joined. Printed per kind as n, p50, p95 and max,
  next to what the settings predict: `StaleNodeTimeout + HealthCheckPollingTime` for a killed or frozen node, and
  `HealthCheckPollingTime` or less for a stopped one. With the rig's timings that is 12 s and 2 s; with
  `CHAOS_TIMINGS=default` it is Wolverine's 70 s and 10 s. Every move is also a line in `handovers.csv` in `CHAOS_DIR`.
  Faults 2 to 7 seconds apart land on top of each other, and a second fault on the node that was taking a slot over
  doubles the wait: for a clean figure per fault, space them out with `CHAOS_FAULT_GAP`.
  It counts from the old owner's last committed message, so it includes whatever the fault itself took: the length of
  a pause, or the drain of a stopping node.
* **Stalls**: the other way a fault shows. The actor kept its owner through the fault and committed nothing for a
  second or more: an outage of the database, the broker or the network, or a frozen owner that was back before anything
  else could take its slot. With the fence on, a frozen owner still holds its slot's database lock, so its slots wait
  for it; the first `pause` smoke run showed waits as long as the pauses and no handover at all. Stalls are lines of
  `handovers.csv` too, marked `stall`.
* **Reminders**: how many ticks and one-time reminders fired, and the time between ticks. A gap between ticks is as
  long as the reminder actor's slot was without an owner.
* **Long steps**: how many finished, how many of those resumed from a checkpoint, how many were worked on more than one
  node, and how many pages were worked twice. A page worked again after its checkpoint, while the node that wrote the
  checkpoint was still running, is two live nodes running one step: a frozen owner that woke up next to the slot's new
  owner, or a step that outlasted the drain. That is counted here. With the first node gone, or on one node, it is a
  `long step problem`.

**The graceful handover under load** (the former cell 7 of the performance rig, #6936) is the `term` line of that block:
`CHAOS_FAULTS=term:1 CHAOS_TARGETS=workers` stops a worker that owns slots every few seconds while the producer and the
steppers keep the load on, and reports the gap until the next owner handled a message for each of its actors, per run
and as a distribution over the run's handovers.

### Actor knobs

| Variable | Values | Default |
|---|---|---|
| `CHAOS_ACTORS` | `1` for the actor workload | off |
| `CHAOS_ACTOR_COUNT` | how many population actors share the producer's messages | `40` |
| `CHAOS_ACTOR_STORE` | `both` (every other actor event-sourced), `doc` or `events` | `both` |
| `CHAOS_ACTOR_SLOTS` | slots in the actor topology | `4` |
| `CHAOS_ACTOR_HOPS` | the share of the producer's messages whose actor sends a message on to another actor; `0` for none | `0.3` |
| `CHAOS_ACTOR_STEPPERS` | stepped actors; `0` for none | `4` |
| `CHAOS_ACTOR_REMINDERS` | actors with reminders; `0` for none | `4` |
| `CHAOS_ACTOR_LONGSTEPS` | actors running long steps; `0` for none | `2` |
| `CHAOS_ACTOR_STEP_PAGES`, `CHAOS_ACTOR_STEP_PAGE_MS` | the pages of one long step, and how long a page takes | `20`, `250` |
| `CHAOS_ACTOR_STUBBORN` | `1` makes a long step ignore its cancellation and run its pages to the end, so a stopping node still has a handler running when the drain gives up. Use it with a short `CHAOS_DRAIN_SECONDS` and more pages | off |
| `CHAOS_DRAIN_SECONDS` | `DurabilitySettings.DrainTimeout` | Wolverine's 30 |
| `CHAOS_TIMINGS` | `default` leaves Wolverine's own cluster timings in place (stale after 60 s, health every 10 s) instead of the rig's (10 s and 2 s). A `pause` then lasts 62 to 72 seconds. Space the faults out with `CHAOS_FAULT_GAP` | the rig's |
| `CHAOS_TARGETS` | `workers` keeps `kill` and `term` off the producer, so the load never stops | workers and the producer |
| `CHAOS_FAULT_GAP` | `min-max` seconds between faults | `2-7` |
| `CHAOS_RESTART_DELAY` | `min-max` milliseconds a killed or stopped process stays down | `300-3000` |
| `CHAOS_DB_RETRY` | `1` adds the rule an application would write for a database it cannot reach: `RetryWithCooldown` (1, 2, 5, 10 and 10 seconds) on `NpgsqlException`, `MartenCommandException`, `TimeoutException` and `IOException`. Without it a message whose commit fails on a dropped connection is dead-lettered. Works without `CHAOS_ACTORS` too | off |
| `CHAOS_ACTOR_ALLOW` | `starting-event`: a run whose only disagreement is event-sourced actors missing their starting event is clean. The count is still printed | nothing allowed |
| `CHAOS_FENCE` | `1` turns `FenceExclusiveDatabaseQueueListeners` on, `0` turns it off; unset leaves Wolverine's default, which since 7.5 (#7056) is on for actor slots on PostgreSQL queues in a Balanced cluster | unset |
| `CHAOS_RABBIT_SAC` | `1` declares the RabbitMQ slot queues with `SingleActiveConsumer()`, `0` with `WithoutSingleActiveConsumer()`; unset leaves Wolverine's default, which since 7.5 (#7057) is a single active consumer for actor slot queues. The driver deletes the slot queues before every actor run on RabbitMQ, since the broker refuses to declare an existing queue again with other arguments | unset |

`CHAOS_TARGETS`, `CHAOS_FAULT_GAP` and `CHAOS_RESTART_DELAY` work without `CHAOS_ACTORS` too. Left unset, a seed draws
the same faults at the same times as before they existed. The `roll` fault (a rolling restart: every worker stopped and
started again, one after another) is new and has to be asked for in `CHAOS_FAULTS`.

```bash
# The whole workload on PostgreSQL slots, default faults
CHAOS_ACTORS=1 dotnet DurabilityChaosRig.dll driver 120 3 7
# Kill the owners under load, and measure how long their actors wait
CHAOS_ACTORS=1 CHAOS_FAULTS=kill:1 CHAOS_TARGETS=workers dotnet DurabilityChaosRig.dll driver 120 3 7
# The graceful handover under load
CHAOS_ACTORS=1 CHAOS_FAULTS=term:1 CHAOS_TARGETS=workers dotnet DurabilityChaosRig.dll driver 120 3 7
# A handler still running when the drain gives up
CHAOS_ACTORS=1 CHAOS_FAULTS=term:1 CHAOS_TARGETS=workers CHAOS_ACTOR_STUBBORN=1 CHAOS_DRAIN_SECONDS=2 \
  CHAOS_ACTOR_STEP_PAGES=40 dotnet DurabilityChaosRig.dll driver 120 3 7
# Frozen owners, with the fence off
CHAOS_ACTORS=1 CHAOS_FENCE=0 CHAOS_FAULTS=pause:1 dotnet DurabilityChaosRig.dll driver 150 3 11
# RabbitMQ slots
CHAOS_ACTORS=1 CHAOS_TRANSPORT=rabbit dotnet DurabilityChaosRig.dll driver 120 3 7
# Five workers restarted in turn
CHAOS_ACTORS=1 CHAOS_FAULTS=roll:1 CHAOS_FAULT_GAP=5-10 dotnet DurabilityChaosRig.dll driver 180 5 7
# Wolverine's own timings: about 70 s without an owner after a kill
CHAOS_ACTORS=1 CHAOS_TIMINGS=default CHAOS_FAULTS=kill:1 CHAOS_TARGETS=workers CHAOS_FAULT_GAP=95-110 \
  dotnet DurabilityChaosRig.dll driver 420 3 7
# What the first runs of 2026-12-28 ran: document actors only
CHAOS_ACTORS=1 CHAOS_ACTOR_STORE=doc CHAOS_ACTOR_HOPS=0 CHAOS_ACTOR_STEPPERS=0 CHAOS_ACTOR_REMINDERS=0 \
  CHAOS_ACTOR_LONGSTEPS=0 dotnet DurabilityChaosRig.dll driver 120 3 7
```

### A night of it

`actor-night.sh [hours] [first seed]` runs the actor scenario unattended: a matrix of 18 cells (PostgreSQL slots and
RabbitMQ slots under `kill`, `term`, `pause` with the fence on and off, `dbdown`, `brokerdown`, `net`, the mixed
default, a rolling restart of five workers, a step that outlasts the drain, and `kill` and `term` with Wolverine's own
timings), over and over, each round with the next seed, until the hours are up (3 by default). One round is about an
hour.

```bash
docker start wolverine-postgresql-1 wolverine-rabbitmq-1 wolverine-toxiproxy
src/Testing/DurabilityChaosRig/actor-night.sh 3
```

It builds the rig first (`CHAOS_NIGHT_NO_BUILD=1` skips that), needs `wolverine-postgresql-1`, and skips and lists the
cells whose container is not running: `wolverine-rabbitmq-1` for the `rabbit-*` cells and `wolverine-toxiproxy` (see
[below](#network-faults-with-toxiproxy)) for `pg-net`. It starts and stops no container. A run that is not clean does
not stop it: the run's folder keeps the logs, `schedule.log`, `report.txt`, `handovers.csv` and `ledger.sql.gz`, a
`pg_dump` of the run's two schemas taken before the next run drops them. A run still going 15 minutes past its chaos
is killed, with every process under it, and recorded as hung.

When something else holds port 5433, or uses `wolverine-postgresql-1` (a `dbdown` fault pauses it for everybody), give
the rig a PostgreSQL of its own and tell the rig and the script about it:

```bash
docker run -d --name wolverine-chaos-pg --shm-size 512mb -p 5443:5432 -e POSTGRES_USER=postgres \
  -e POSTGRES_PASSWORD=postgres postgres:17 -c max_connections=500

export WOLVERINE_POSTGRES="Host=localhost;Port=5443;Database=postgres;Username=postgres;password=postgres"
export CHAOS_DB_CONTAINER=wolverine-chaos-pg
export CHAOS_TOXIPROXY_UPSTREAM=host.docker.internal:5443
src/Testing/DurabilityChaosRig/actor-night.sh 3
```

Everything goes to `CHAOS_NIGHT_DIR` (`~/durability-chaos-nights/<date>-<time>` by default). `summary.md`, written at
the end and also when the script is interrupted, lists the runs that were not clean with the command that repeats
each, the time without an owner over every handover of the night by timings, slot transport and fault, and every run
with its result line. `pg-pause-unfenced` is expected to dead-letter (#7056), and says so in the summary. `pg-net` runs with
`CHAOS_DB_RETRY=1`.
The script allows for nothing else: a run with an event-sourced actor that misses its starting event (#7090) or an
outbox row left behind (#7091) is not clean, since both are fixed.
`CHAOS_NIGHT_CELLS="pg-kill pg-term"` runs only the cells named, and `CHAOS_NIGHT_SUMMARIZE=<folder of a night>` only
writes that night's `summary.md` again.

### Investigating an actor run that is not clean

The [steps below](#investigating-a-run-that-is-not-clean) apply. On top of them:

1. The report names the actor, the step, tick, reminder or run, the process (`w2.3`) and the time. `schedule.log` has
   the faults with the same clock, and `w2.log` has a `started pid ... as w2.3` line for each process.
2. `actors not finished` comes with what is stuck: the registry row and the unhandled inbox rows of each actor that
   still has any, what is left in each slot's queue table, and the reminders still stored.
3. The ledger is in the run's schema until the next run drops it (`actor-night.sh` dumps it for a run that is not
   clean). An actor's history is `select data from chaos.mt_doc_actorentry where data->>'Actor' = '<id>' order by
   data->>'At'`, its handler runs are in `chaos.chaos_actor_runs`, and an event-sourced actor's events are in
   `chaos.mt_events` under the actor's id as the stream id.
4. `dotnet DurabilityChaosRig.dll report`, with the run's environment, reads the ledger again and prints the report
   with the measurements.
5. A `dead letter` with `ConcurrencyException` and no disagreement between the actors and the ledger is two live copies
   of an actor, not a lost or doubled message: look at the overlapping runs, the fence and the single active consumer
   before anything else (#7056, #7057).

### Actor ledger

#### The first smoke runs and what they found

**2026-12-29**, branch `actor-chaos-rig-6937` on main at 2078a5529, one M-series laptop, a PostgreSQL container of the
rig's own, 3 workers, the whole workload with its defaults, the rig's timings (stale after 10 s, health every 2 s),
`CHAOS_ACTOR_ALLOW=starting-event` from the second calm run on. Short runs, one per kind of fault, to prove the rig and
not to measure: the faults are 2 to 7 seconds apart, so the handover figures have faults landing on top of each other.

| Run | Faults (seed), chaos | Result | Without an owner: n, p50 / p95 / max |
|---|---|---|---|
| calm | none (1), 25 s | CLEAN, 4,750 sent | 11 handovers as the nodes joined, 1.1 / 1.2 / 1.2 s |
| kill | `kill:1`, workers only (11), 50 s | CLEAN, 10,140 sent; 3 long steps resumed from a checkpoint | `kill` 66 handovers over 9 kills, 12.8 / 25.2 / 25.4 s; expected about 12 s |
| term | `term:1`, workers only (12), 40 s | CLEAN, 8,770 sent | `term` 75 handovers over 5 stops, 4.6 / 8.7 / 8.7 s; expected 2 s or less |
| pause | `pause:1` (13), 50 s | CLEAN, 12,660 sent | no handover in 3 pauses of 15 to 21 s: the actors waited for the frozen owner. Longest gap between two ticks of a reminder 22.9 s |
| dbdown | `dbdown:1` (14), 40 s | CLEAN, 3,650 sent | 178 stalls over 4 outages, 7.6 / 11.1 / 11.1 s |
| net | `net:1` with `CHAOS_TOXIPROXY=1 CHAOS_SHORT_TIMEOUTS=1` (15), 45 s | **8 dead letters, 4 messages and 2 hops lost, 1 outbox row left, 3 steppers stopped** | 214 stalls over 5 faults, 5.0 / 9.6 / 10.6 s |
| net, with `CHAOS_DB_RETRY=1` | the same (15) | **1 outbox row left, its hop lost**; no dead letters | 222 stalls, 4.6 / 10.1 / 10.2 s |
| RabbitMQ slots, brokerdown | `brokerdown:1` (16), 40 s | CLEAN, 8,330 sent | 165 stalls over 5 outages, 5.1 / 7.3 / 7.9 s |

Three things came out of them. The first and the third are fixed, each with a deterministic test.

1. **An event-sourced actor started by `StartOrHandle` loses its starting event from its stored state.** Every run,
   the calm one included: nothing lost, duplicated or stuck, and 19 or 20 of the 20 event-sourced actors disagreed with
   the ledger by exactly one message. The stream had one `ActorWorkApplied` per ledger row and the snapshot's
   `mt_version` equalled the stream's version, but the snapshot's count was one short and its hash was off by exactly
   the hash of the stream's first event. `ChaosEventActor` is started by an instance `StartOrHandle` method; the event
   that message returns is appended, and is missing from the state the actor is saved with from then on. In the
   runs with 19, the twentieth was right; a slot that moved between its first and second message, so that it was
   loaded from the store again, would explain that, and was not checked. Document actors, the hops, the steppers, the reminders and the long steps were in
   order. This is what `event-sourced actors missing their starting event` counts. **Fixed in #7090.**
2. **A network cut dead-letters actor messages unless the application has a rule for it.** With no error rule for a
   database that cannot be reached, a message whose commit failed on a dropped connection went to the dead letters
   after that one failure: 8 of them in 45 seconds. A stepper whose step is dead-lettered never steps again, and a
   dead-lettered numbered message is a lost one. With `CHAOS_DB_RETRY=1` the same seed had no dead letters and
   nothing lost but the hop below. That is by design: Wolverine adds no such rule by itself, and #7092 documents it.
3. **A commit that succeeded behind a dropped connection leaves its outgoing messages in the outbox, owned by a node
   that is still running.** In both net runs one `ActorHop` was still in `wolverine_outgoing_envelopes` three minutes
   after the network was back, owned by `w1`, which never stopped, with `attempts` 0. The message that sent it was
   applied and in the ledger. The worker log has, for that message's envelope, "was not moved to dead letter storage
   because the inbox already shows it handled": the commit went through, the node saw a failure, and nothing sends the
   outbox row the commit wrote. The hop waited for `OutboxStaleTime` (an hour by default). **Fixed in #7091.**

The logs of these runs, and a `pg_dump` of the ledgers of the two net runs, are in
`~/durability-chaos-nights/smoke-2026-12-29` on the machine that ran them.

The first cut of the workload, 2026-12-28: document actors only, no hops, steppers, reminders or long steps.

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
| `CHAOS_TARGETS`, `CHAOS_FAULT_GAP`, `CHAOS_RESTART_DELAY`, `CHAOS_TIMINGS`, `CHAOS_DRAIN_SECONDS` | who the faults are aimed at, how far apart they are, how long a process stays down, Wolverine's own cluster timings and the drain timeout: see [Actor knobs](#actor-knobs) | unchanged |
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

With `CHAOS_ACTORS=1` the summary has six more counts that must be zero, and the report an `actors:` block of
measurements that never make a run unclean: see [the ledger and its checks](#the-ledger-and-its-checks) and
[what is measured](#what-is-measured). The driver also writes the report to `report.txt` in `CHAOS_DIR`.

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
