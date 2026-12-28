# Projection rollout rig

An out-of-process rig for putting a new version of a projection into production while the application keeps running
(JasperFx/marten#6420). Every node is a process of its own. They are deployed one by one, killed with `kill -9` at
random and replaced, while events keep coming in. Afterwards every side effect is traced back to its event.

What it is for: does each event have its side effects exactly once, does a reader ever get incomplete data, how long
does anything stand still, and which agents have no node.

Like `src/Testing/DurabilityChaosRig`, it is **not** in either `.slnx` solution and not in CI. Build and run it on its
own.

## Build and run

```bash
dotnet build src/Testing/ProjectionRolloutRig -c Release

export ROLLOUT_SERVER="Host=localhost;Port=5433;Username=postgres;Password=postgres"
cd src/Testing/ProjectionRolloutRig/bin/Release/net10.0
dotnet ProjectionRolloutRig.dll run back                       # one scenario
ROLLOUT_KILLS=1 dotnet ProjectionRolloutRig.dll run back       # and kill a node every now and then
dotnet ProjectionRolloutRig.dll cost                           # what tens of thousands of agents cost the leader
```

The rig drops and creates the databases it uses, `{ROLLOUT_PREFIX}_main` and `{ROLLOUT_PREFIX}_1` and up. Give it a server of its own,
with `max_connections` of a few hundred. A run writes `report.md`, `schedule.log`, `monitor.jsonl` and a log for each node
to `ROLLOUT_DIR`. The exit code is 0 for a clean run, 1 when something was missing, double or incomplete, and 2 when the
run was aborted.

## The store

Sharded databases with several tenants in each, partitioned per tenant, and Wolverine distributing the agents with
database affinity. One projection counts events and has two side effects for every one of them: it appends an event, and
publishes a message. The event it belongs to has a number that is unique in its tenant.

Version 52 is what production runs, and 53 is the new one. A release is written as `52`, `53+52` (53 with
`KeepPriorVersion(52)`), `53+52,held` (and `StartWhenReleased()`) or `53`. `54+53,serves52` is the next change to the
projection while 53 is still being built.

## Scenarios

| Scenario | What happens after 52 did the history |
|---|---|
| `steady` | Nothing. What the same cluster does by itself, to compare the others with. |
| `release` | A rolling deployment that has nothing to do with the projection. |
| `scale` | `53+52`, and then twice as many nodes and back while 53 is being built. |
| `limits` | `53+52`, and then another limit per database server while it is being built. |
| `footprint` | Measures heap, connections, transactions and CPU with one version, with two, and with one again. |
| `build` | `53+52`, an attempt to remove 52 too early, and an unrelated release during the build. |
| `long` | `53+52`, and during the build an unrelated release, a release with 54, and back to `53+52`. |
| `held` | `build`, with 53 deployed first and released later. |
| `switch` | `53+52`, and `53` once it has caught up. |
| `back` | `switch`, then back to `53+52`, and `53` again. |
| `all` | `held`, `switch` and `back` in one run. |

## Knobs

| Variable | Default | |
|---|---|---|
| `ROLLOUT_SERVER` | port 5433 | Connection string of the server, without a database |
| `ROLLOUT_PREFIX` | `rollout` | Of the database names, so that runs can share a server |
| `ROLLOUT_DIR` | in the temp folder | Where the output goes. It is emptied first |
| `ROLLOUT_NODES` | 3 | |
| `ROLLOUT_DATABASES`, `ROLLOUT_TENANTS` | 4, 5 | Databases, and tenants in each of them |
| `ROLLOUT_HISTORY` | 3000 | Events per tenant before the run starts |
| `ROLLOUT_EVENTS_PER_SECOND` | 100 | While it runs, over all tenants |
| `ROLLOUT_HAND_OVER` | 0 | 1 turns on `HandOverAgentsOnShutdown` and `LeaderSuccession.NewestFirst` |
| `ROLLOUT_KILLS` | 0 | 1 kills a random node every few seconds |
| `ROLLOUT_GRACE_SECONDS` | 5 | How old an event has to be before a read without it counts as incomplete |
| `ROLLOUT_PHASE_SECONDS` | 10 | How long the quiet phases take |
| `ROLLOUT_WARMUPS`, `ROLLOUT_BUILDS_PER_SERVER` | 0 | The limits on building, per database and per server |
| `ROLLOUT_POOL` | 40 | The connection pool of a node for each database of tenants |
| `ROLLOUT_BATCH_DELAY_MS` | 0 | A query of this long for every full page, for a build that takes a while without millions of events |
| `ROLLOUT_COMPOSITE` | 0 | 1 has a composite projection of twelve members in four stages do the work. Three of them have side effects |
| `ROLLOUT_WITHOUT_NUMBER` | 0 | 1 has `KeepPriorVersion()` without a number in every release. Not for `back`: 53 was complete, so it stays |
| `ROLLOUT_HEAP` | 0 | 1 measures the heap after a full collection, for `footprint` |
| `COST_NODES`, `COST_DATABASES`, `COST_TENANTS`, `COST_PROJECTIONS` | 8, 200, 3000, 20 | The size of the store for `cost` |

## Reading a report

- **Missing or twice** has to be 0, with and without kills. A message that is merely delivered again is not counted: every
  side effect that is raised has an id of its own.
- **Incomplete reads** with kills are not a defect as such. The databases of a dead node stand still until the others notice,
  which takes `StaleNodeTimeout`: 8 seconds here. Compare with `steady` and the same kills.
- **Shard stood still** includes shards of the new version that wait for their turn under a limit.
- **The heartbeat is every second** and the assignments every two, so that a run takes minutes. The proportions are those of
  the defaults. The numbers of seconds in a report are not what production would show.
- **A busy machine makes everything look bad.** On a machine with ten runnable processes per core the heartbeats of
  healthy nodes come late, and they are declared dead. Run it again before looking for a defect.
