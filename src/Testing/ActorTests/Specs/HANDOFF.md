# Actor specifications: handoff

Written 2026-12-25 at the end of a cloud session, for whoever picks this up next. Delete this file when the work
it describes is done.

## Where things stand

Merged to `main`:

| PR | What |
|----|------|
| #6961 | The Bobcat specifications of the shipped actors, the Pending specifications of every planned actor issue (`Planned/*_69xx.cs`), `npm run specs` and the `<!-- spec: ... -->` blocks in `docs/guide/durability/actors.md` |
| #6965 | GH-6950: invoking a message for an actor, members that are not saved, last activity, what a slot loads when it starts |
| #6972 | A cluster of two real nodes (`TwoNodes/`), and the hung-owner fence |

The last full local run was 146 real specifications passing and 342 Pending, on PostgreSQL. Nothing is in
progress on the branch `actor-bobcat-specs-hhpj06` apart from this file.

## Standing instructions from Jeremy

- Every actor issue gets Bobcat specifications, and they are what the work is reviewed against.
- The gap-analysis research (Akka, Orleans and others) is parked. Its report is unreviewed and its ranking is not accepted.
- The wording of the actor documentation is Jeremy's. Mark any sentence a session adds with `<!-- Jeremy to review -->`.
- Push specification work only. The untracked files in the working tree of the desktop checkout are private notes.

## Next: unblocked work

### 1. Back pressure from one hot actor (GH-6950). Explored, not written

An experiment (thrown away, not committed) on a host with `BufferingLimits(5, 2)` on its slot listeners showed:

- One gauge was held in the middle of a `RecordPressureSlowly` with `Valve.Shut`, and 12 more were sent to it.
- The slot's listener took in **all 12**, well past the maximum of 5, and only then reported `TooBusy`,
  about 1.5 to 2 seconds later. The limit is checked on a timer, so it is not a hard bound.
- A `RecordPressure` sent to another gauge in the same slot while the listener was `TooBusy` was **not handled**
  for the 5 seconds watched, though that gauge was idle.
- After `Valve.Open` the count fell to 0, the listener was `Accepting` within a second, and the other gauge's
  message was handled.

So the Pending specification `one_hot_actor_applies_back_pressure_to_its_slot` is true as written, with one
correction worth stating: the slot can take in more than its maximum before it stops.

To make it real:

- A host deriving from `ActorSpecHost` with its own `Schema`, and in `Configure`:
  `opts.Policies.Add(new LambdaEndpointPolicy<Endpoint>((e, _) => { if (e.Uri.Scheme != "local" && e.IsListener) e.BufferingLimits = new BufferingLimits(5, 2); }))`
  (`BufferingLimits` is in `Wolverine.Transports`).
- Steps: read the listener with `theRuntime.Endpoints.FindListeningAgent(slot.External.Uri)` and assert its
  `Status` with `SpecAssert.EventuallyAsync`, as `ActorSpec.Fence.cs` does for the fence.
- "Not handled while busy" is a negative, so it needs a short fixed wait. Keep it to a second or two.
- Register `Valve.Open` for clean-up as `shutTheValveUntilCleanUp` in `ActorSpec.Invoking.cs` does, and make the
  class `IAsyncDisposable` calling `CleanUpLongRunningWorkAsync()`.

### 2. An event-sourced actor through EF Core is refused at startup (GH-6950). Not started

- The refusal is `EFCorePersistenceFrameProvider.WhyActorIsNotSupported`
  (`src/Persistence/Wolverine.EntityFrameworkCore/Codegen/EFCorePersistenceFrameProvider.Actors.cs`): "it is
  event sourced, and EF Core has no event store".
- Model it on `actor_types_refused_at_startup.cs` (`WhenAServiceStarts` / `ThenTheServiceRefusedToStart`) and on
  the host set-up in `EfCore/efcore_actor_storage_6355.cs`.
- Unknown: whether an `EventSourcedActor` mapped in a `DbContext` reaches that check, or is refused earlier for
  another reason. Run it and write down what happens.
- The two refusals already tested in `efcore_actor_storage_6355.cs` (no concurrency token, a shadow token) are
  cheap to add as specifications in the same class.

### 3. A stopped node's slots start at the leader's next check (GH-6950)

Only provable with the short timings of `TwoNodeSpecHost` (checks every second), not with the defaults the
Pending specification names. `a_node_of_the_cluster_stops` already shows the slot moves; a timing claim would be
new. Decide whether it is worth a specification before writing one.

### 4. Slot transport coverage (GH-6938)

`Planned/slot_transport_coverage_6938.cs` has no open questions, but it was not re-read this session. Only
PostgreSQL and SQL Server run in a cloud container, so anything that needs RabbitMQ, Kafka or another broker
needs a machine with Docker.

## Blocked

- **On Jeremy's design decisions:** 20 of the 24 files in `Planned/` carry open questions (search them for
  "open question"). The ones raised with him directly: GH-6939, GH-6941, GH-6943, GH-6945, GH-6946.
- **A question for Jeremy:** the registry stamps `LastActivity` when an actor is recorded or changes status, and
  a message an Active actor handles afterwards does not move it. Intended, or a bug? The specification in
  `the_actor_registry.cs` says what the code does today.
- **A question for Jeremy:** should an application fail at startup on a message store that cannot hold the
  registry (MySQL, Oracle)? The Pending specification is from a comment on GH-6953 that was not verified by running.
- **On infrastructure a cloud container lacks:** RavenDB, CosmosDB, MySQL and Oracle specifications, the perf rig
  lanes (GH-6936), and probably the chaos rig scenarios (GH-6937). The two default-timing specifications of
  GH-6950 (a killed node, a stopped node) need a minute or more of real time and a process that can be killed.

## Things learned the hard way

- **Do not move the clock while two nodes run.** The nodes of a Balanced cluster judge each other's health on the
  application's clock. Setting it months ahead had one node judged stale and its slot moved, in 2 runs of 6.
  `TwoNodes/` only moves the clock once one node is gone.
- **A message for a slot another node owns goes through the slot's queue,** which the owner polls. Tracked
  sessions across the two nodes need about 30 seconds of timeout, not 5.
- **A starting slot loads every Active actor,** whatever the type's idle timeout. A Passivated one waits for its
  next message.
- **Two overlapping invokes both succeed.** The loser of the version check runs again against a fresh load.
  GH-6950 said one fails.
- **Two actors that invoke each other do not deadlock.** The first message is tried twice and dead-lettered with
  `SagaConcurrencyException`.
- `reminder_controls` once took 66 seconds and 6 seconds on two reruns. The cause was not found.

## Running the specifications in a cloud session

The personal cloud environment `wolverine` installs the .NET 11 SDK. There is no Docker, so the databases run by
hand, and must be started again after every container restart:

```bash
# PostgreSQL 16 on 5433 (postgres / postgres)
sudo -u postgres /usr/lib/postgresql/16/bin/pg_ctl -D /var/lib/postgresql/wolv \
  -o "-p 5433 -c max_connections=400" -l /var/lib/postgresql/wolv.log start

# SQL Server on 1434. Takes about 30 seconds. ActorTests' one-run-at-a-time guard needs it even for PostgreSQL-only runs
sudo -u mssql bash -c 'nohup /opt/mssql/bin/sqlservr > /var/opt/mssql/start.log 2>&1 &'
```

On a fresh container neither is installed. PostgreSQL comes from apt (`initdb` into the postgres user's home).
SQL Server's package host is not reachable by apt there: download the `mssql-server` .deb from
`packages.microsoft.com` with curl, `dpkg -i` it, `apt-get install -f`, then `mssql-conf -n setup` for port 1434.

```bash
export DOTNET_CLI_TELEMETRY_OPTOUT=1 MSBUILDDISABLENODEREUSE=1
dotnet build src/Testing/ActorTests -c Release -f net10.0
src/Testing/ActorTests/bin/Release/net10.0/ActorTests --filter-namespace "ActorTests.Specs*"   # about 2.5 minutes

dotnet tool restore
npm run specs -- --no-build --check      # the specifications in the docs are up to date
```

CI runs them in the `CIActors` job.

## Conventions used so far

- Shared steps live in `ActorVocabulary`. `ActorSpec` (one node, `ActorSpecHost`), `MartenActorSpec` and
  `TwoNodeActorSpec` derive from it.
- A host that needs different settings derives from `ActorSpecHost` and takes its own `Schema`.
- An actor that must not join `ActorSpecHost` goes in a sub-namespace (`ActorTests.Specs.TwoNodes`,
  `.EventSourced`, `.Refused`) with `[WolverineIgnore]`.
- When a specification becomes real, remove its Pending twin from `Planned/` and say so in that file's header,
  marking with CHANGED anything the code turned out to do differently from the issue.
- Throwaway experiments go in an `explore_tmp.cs` that is deleted before the commit.
