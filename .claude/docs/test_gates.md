# Test suites as Stoat gates (GH-5019)

How to run a Wolverine test suite as a gate in a Stoat plan (`stoat run-plan`, the
`serverless-with-outbox` plan of #5016, and so on): the command per suite, what the run publishes,
the Docker services each suite needs, and what can safely run side by side on one box.

## The command

Every gate is a Nuke target, run from the root of the worktree under test:

```bash
BOBCAT_RUN_TAG={plan}/{node} ./build.sh <Target> --framework net10.0
```

- **Exit code 0 is green.** A target fails if any of its projects fails.
- The target builds the test projects it runs, starts the Docker services it needs (see
  [Docker services](#docker-services)), and runs each project through Bobcat's supervisor
  (`build/SupervisedTests.cs`): Microsoft.Testing.Platform workers, a fresh-process retry within a
  budget, stall detection (since GH-6465 a test stalled 5 minutes is killed and retried alone, and failed if it
stalls again; `build/StallPolicy.cs`), a heartbeat, and the `[Trait("Category", "Flaky")]` exclusion. That is
  the same run CI does; the GitHub workflows call the same targets.
- `--framework net10.0` matches CI (`.nuke/parameters.json`). Projects that only target net10.0
  (Wolverine.Http.AspVersioning.Tests, RavenDB, EfCoreTests.MultiTenancy and the like) pick net10.0 on their own.
- **Set `BOBCAT_RUN_TAG` exactly.** It is the only thing that ties the run to the plan node, and the
  gate matches it literally. Do not invent a tag, shorten it or add a timestamp; use the one the plan
  gave the agent (`{plan}/{nodeId}`).

## LocalGate: every suite at once (GH-5125)

`./build.sh LocalGate` runs what the CI workflows run (tests.yml, dotnet.yml, http.yml, fsharp.yml,
command-line.yml, bobcat-samples.yml) on one box through Bobcat's Gate. It is the command a plan's
"green before push" step runs:

```bash
stoat gate run {plan}/{node}                        # from the worktree; the node's step is ./build.sh LocalGate
./build.sh LocalGate                                # by hand: the suites, then the extras
./build.sh LocalGateSuites                          # the suites alone
./build.sh LocalGateSuites --gate-only Marten Http  # only suites whose project name contains one of these
./build.sh LocalGate --gate-with AzureServiceBus    # the whole gate plus the opt-in Azure Service Bus suite
./build.sh LocalGate --framework all                # every framework each suite declares (EF Core 9 and 10)
```

- **Release**, as in CI, for every target it runs, unless `--configuration` is given.
- **Build once.** It starts (or reuses) every docker-compose service the selected suites need, builds
  them while the containers boot (one `dotnet build` per framework over a generated solution in
  `artifacts/local-gate/`), then waits for the services' readiness probes.
- **One unit per test project.** The CI shards of a project (CIMarten / CIMartenDistribution /
  CIMartenNaturalKeys / CIMartenTenancy, the SQL Server, Polecat, ASB and AWS shards) are one unit here. Each unit's
  supervisor is configured exactly as its CI target's is (`configureSupervisor` in
  `build/SupervisedTests.cs`), and leaves its ledger in `artifacts/test-ledger/LocalGate.*.json`.
- **Framework.** `.nuke/parameters.json` pins `net10.0`, as in CI; a suite that does not target it runs
  on its newest. `--framework all` runs every framework a suite declares (net10.0 and net11.0).
- **Local gating runs .NET 11 only** (Jeremy, 12/28): gate a change with `--framework net11.0`
  (`./build.sh LocalGate --framework net11.0`, `./build.sh ActorGate --framework net11.0`, a slice with
  `--gate-only`), not both frameworks. Since 12/28 the actor suites honour it: ActorTests, ActorTransportTests, PolecatTests, FisherTests,
  Wolverine.Http.Tests, Wolverine.Bobcat.Tests and TutorialSamples target net10.0;net11.0 and carry no `Frameworks`
  pin in `build/LocalGate.cs`, so the gate runs them on net11.0 (the ledger's `framework` says so). CI's own targets
  still pin net10.0 (`--framework net10.0` in the workflows, `frameworkOverride: "net10.0"` for CIPolecat and
  CITutorialSamples). A suite still pinned to net10.0 in the table or its project runs on net10.0 under
  `--framework net11.0`: RavenDbTests, PersistenceTests, PolecatIncidentService.Tests, Wolverine.Http.AspVersioning.Tests.
- **Most work first (predicted wall clock × workers, Bobcat 1.1.1+), under one worker budget** (`--gate-workers`, default two thirds of the cores: 12 on an 18-core box, GH-5958). Durations
  are kept in `bobcat/gate-durations.json` under the git common directory (`.git/` of the main checkout), which every
  worktree shares, and `--affected` and `--gate-only` runs read and record them too. A unit with no recorded run is
  seeded from the committed `build/gate-durations.seed.json`; without a prediction Bobcat starts a unit first, in table
  order, which is how a fresh worktree used to start Wolverine.RabbitMQ.Tests (the longest unit) ~11 minutes in.
  `./build.sh LocalGatePlan` prints the order the gate will use (build/LocalGateDurations.cs).
- **Extras**, which `LocalGate` runs one after another, as the ordinary targets they are:
  `CICommandLineSmoke` (describe-handlers and event-model), `CIAotSmoke`, `BobcatSamples`, `CICodegenTest`, then
  `CICodegenDrift`. The first three start beside the suites' tail, as soon as every unit has started (their schemas
  and databases are their own, so they share PostgreSQL and SQL Server with the suites safely); their targets then
  wait for them and report them. They run after the suites instead when the gate may recreate SQL Server mid-run
  (GH-5545), or with `--gate-extras-after-suites` (build/LocalGateExtras.cs). The codegen pair always runs after
  every suite and those three. The codegen pair rewrites the generated tree; drift goes last
  and regenerates it, so a green run leaves the tree as it was. A red one leaves the regenerated files
  for you to read (`git checkout -- .` puts them back). Every extra runs even when an earlier one is red.
- **Opt-in suites.** `Wolverine.AzureServiceBus.Tests` is left out of a default run (the log says it was
  skipped as opt-in). Include it only when the change touches `src/Transports/Azure/Wolverine.AzureServiceBus*`: add
  `--gate-with AzureServiceBus` to the whole gate, or run it alone with `--gate-only AzureServiceBus`. It is
  still in the table, not in `NotGated`, so `VerifyLocalGateCoverage` counts it as gated.
- **The list** is the table at the top of `build/LocalGate.cs`; `build/gates.json` is generated from it
  (`./build.sh LocalGateManifest`). `VerifyLocalGateCoverage` (part of `./build.sh ci`) fails when a
  test project in `wolverine.slnx` is in neither the table nor its `NotGated` list, or when
  `gates.json` is stale.

How the suites share the box (the tracks; a track is held by one unit at a time):

| Resource | Rule |
|---|---|
| Postgres, SQL Server | A suite that only uses the database its connection string names gets its own, `wolverine_gate_<project>`, recreated per run and handed over as `ConnectionStrings__postgres` / `ConnectionStrings__sqlserver`; it holds no track (`ServerUse.OwnDatabase`). A suite that also creates sibling databases under fixed names on Postgres (MartenTests, PostgresqlTests, PersistenceTests, the EF suites) gets a **Postgres server of its own per lane** (`ServerUse.LaneServers`, GH-5958, below), so it holds no `postgresql` track and can run on several lanes. On SQL Server those suites and PolecatTests each get a database of their own (`OwnDatabase`): their siblings there are theirs alone (`db1`-`db3`, `polecat_*`) or named after the catalog, so no suite holds the `sqlserver` track any more. SqlServerTests keeps its four `wolverine_w*` lanes (`ServerUse.Lanes`). |
| Each broker and emulator | One track per compose service: rabbitmq, kafka, localstack, asb-emulator, pulsar, nats, mysql, oracle, azurite, fake-gcs-server. The broker suites that run on lanes no longer use their compose service in the gate at all: each lane gets a broker of its own (Pub/Sub, RabbitMQ, Kafka, Pulsar, NATS and Amazon SQS's LocalStack; "Broker lanes", below), so they hold no track. |
| Fixed ports, heavy emulators | `mqtt-broker-ports` (both MQTT suites host a broker on 1883/1884), `cosmos-emulator` (each Cosmos suite starts one through Testcontainers), `ravendb`. |
| Nothing | CoreTests, SQLite, Fisher, gRPC, the extension and F# suites: the worker budget only. As fsharp.yml does, Wolverine.Core.FSharpTests gets redis-server, localstack and azurite (shared: its bucket, container and keys are its own), and the Marten, Marten aggregate and EF Core F# suites a Postgres database of their own (`OwnDatabase`). |

A broker a suite uses only under queue names of its own is listed in its `SharesServices`: the service is
started for it, but the suite holds no track on it. PostgresqlTests, PersistenceTests, EfCoreTests,
CircuitBreakingTests, TracingTests and MessageRoutingTests share `rabbitmq` that way. Wolverine.RabbitMQ.Tests
no longer uses the compose broker in the gate at all: each of its three lanes gets a RabbitMQ broker of its own
(GH-7076, "Broker lanes" below), so nothing holds the `rabbitmq` track.

### The lane modes (GH-5958)

| `ServerUse` | What each lane gets | Track | Used by |
|---|---|---|---|
| `OwnDatabase` | one database, `wolverine_gate_<project>`, on the compose server, shared by the suite's lanes | none | most suites that touch Postgres or SQL Server |
| `Shared` | the compose server's default database, as CI runs it | `postgresql` / `sqlserver` | none since GH-5958; kept for a suite that cannot run anywhere else |
| `Lanes` | `wolverine_w<lane>` on the compose SQL Server; siblings named through `LaneDatabases` | none | SqlServerTests (4 lanes) |
| `DatabasePerLane` | a database of its own per lane on the compose server, `wolverine_gate_<project>_w<lane>`, recreated as the unit starts | none | Wolverine.Redis.Tests (2 lanes), Wolverine.Pubsub.Tests (4), Wolverine.RabbitMQ.Tests (3, Postgres and SQL Server), Wolverine.Kafka.Tests, Wolverine.Pulsar.Tests, Wolverine.Nats.Tests, Wolverine.AmazonSqs.Tests (3 each) |
| `LaneServers` | a Postgres **server** of its own per lane: a `postgres:17` container the gate starts before the build (`<compose project>-gate-<unit>-w<lane>`, a port Docker picks, `fsync=off`), waits on after it, and removes when the suites finish, red or green | none | MartenTests (4 lanes), PostgresqlTests (3), PersistenceTests, EfCoreTests, EfCoreTests.MultiTenancy |

`LaneServers` exists because those suites create sibling databases under fixed, server-wide names
(`tenant1`-`4`, `db1`-`3`, `players`, `things`, `database1`-`4`, ...) and assert on them in agent URIs. A
server per lane makes every such name the lane's own with no change to a test. Bobcat starts discovery,
isolated and retry workers as lane 0 and never while the lanes are running, so lane 0's server is never
used by two processes at once. The code is `build/GateLaneServers.cs`; the per-suite settings are the
table in `build/LocalGate.cs`. A suite that also uses SQL Server through `OwnDatabase` stays on one lane, because
its lanes would share that one database.

### Broker lanes (GH-5958)

A broker suite runs on several lanes only when each lane has a broker of its own, because the suites use fixed
topic and queue names:

| Suite | Lanes | Broker per lane |
|---|---|---|
| Wolverine.Redis.Tests | 2 | already: every worker process starts its own Redis through Testcontainers (`RedisContainerFixture`) |
| Wolverine.Pubsub.Tests | 4 | an emulator container per lane (`GateSuite.LaneBrokers`, `build/GateLaneServers.cs`), its address handed to the lane's workers as `WOLVERINE_PUBSUB_EMULATOR` (read by `TestingExtensions.EmulatorHost`) and `PUBSUB_EMULATOR_HOST`. Four lanes, not two, since GH-7065 (403 s on two, 248 s on four) |
| Wolverine.Kafka.Tests | 3 | a `confluentinc/confluent-local:8.0.6` container per lane (the compose image, one KRaft node), handed over as `WOLVERINE_KAFKA_LANE` (read by `KafkaContainerFixture.ConnectionString`). GH-7065 |
| Wolverine.Pulsar.Tests | 3 | a standalone `apachepulsar/pulsar:4.2.4` per lane, its heap capped (~1.1 GB under load against ~2.7 GB uncapped), handed over as `WOLVERINE_PULSAR` and `WOLVERINE_PULSAR_HTTP` (`NAME:management`, its web service), which `PulsarContainerFixture` already read (GH-3799). GH-7065 |
| Wolverine.Nats.Tests | 3 | a `nats:2.14.7 --jetstream` container per lane (~15 MB), handed over as the `NATS_URL` the suite already read (`NatsTestHelpers.ResolveUrl()`). The classes on `NatsContainerFixture` still start a server of their own per process. GH-7065 |
| Wolverine.AmazonSqs.Tests | 3 | a `localstack/localstack:4` container per lane, limited to `sqs,sns,s3,sts,iam` (~150 MB), handed over as `WOLVERINE_LOCALSTACK_LANE` (read by `LocalStackLane`). GH-7065 |
| Wolverine.RabbitMQ.Tests | 3 | a `rabbitmq:4-management` container per lane (the compose image, ports Docker picks, ready when its management API's port-listener check passes), its AMQP address handed over as `WOLVERINE_RABBITMQ_LANE` and its management API as `WOLVERINE_RABBITMQ_LANE_MANAGEMENT` (a `LaneBrokers` variable written `NAME:management`), plus a Postgres and SQL Server database per lane (`DatabasePerLane`). GH-7076 |

How Wolverine.RabbitMQ.Tests follows its lane, without the transport reading anything (all of it is in
`RabbitTesting.Lanes.cs` in the test project):

- `RabbitTesting.LanePort` / `RabbitTesting.LaneManagementPort` read the two variables and fall back to the compose
  broker's 5672 / 15672, so CI (`CIRabbitMQ` / `CIRabbitMQCluster`, unchanged), an IDE and a one-lane run behave
  as before. Every raw `ConnectionFactory`, connection string, cluster node and management API address in the
  project uses them, and so does `RabbitManagementProbe`.
- Hosts need nothing: `[assembly: WolverineModule<RabbitLaneExtension>]` registers, on a lane only, an extension
  that runs after the host's own configuration and moves every RabbitMQ factory, cluster node, tenant and named
  broker on localhost's default port to the lane's port. That covers the ~300 bare `UseRabbitMq()` calls.
- `lane_brokers_are_used_everywhere` fails when a source file in the project names `localhost:5672`, `15672`,
  `5672` beside `localhost`, or builds a `ConnectionFactory` on localhost without `RabbitTesting.LanePort`:
  such a test passes in CI and then quietly shares the compose broker across lanes.

Measured in GH-7065 (net11.0, this box, the whole project): 883 s on one lane, 312 s on three, 816 tests green with
no retries. In the gate itself (GH-7076): 6m12s on three lanes, and 4m48s once GH-7077 took out the fixed waits. A virtual host per lane on one broker broke 43 tests; a queue-name prefix per lane would have touched
114 literal URIs. Lanes past four buy nothing: the floor is `leader_election` (~159 s).

Kafka, Pulsar, NATS and Amazon SQS follow their lane the same way, with no transport change (GH-7065):

- Each test project reads its lane's address in one place and falls back to the compose broker, so CI (`CIKafka`,
  `CIPulsar`, `CINATS`, `CIAWSSqs` / `CIAWSSqsCompliance`, all unchanged), an IDE and a one-lane run behave as
  before: `KafkaContainerFixture.ConnectionString`, `PulsarContainerFixture.ServiceUrl` / `HttpServiceUrl`,
  `NatsTestHelpers.ResolveUrl()` and `LocalStackLane.Url`.
- Amazon SQS hosts need nothing: `[assembly: WolverineModule<LocalStackLaneExtension>]` registers, on a lane only, an
  extension that moves every SQS transport on `http://localhost:4566` (what `UseAmazonSqsTransportLocally()` sets)
  to the lane's LocalStack. That covers the ~80 bare calls; raw `AmazonSQSClient`s and tenants' own service URLs
  use `LocalStackLane.Url`.
- `NatsContainerFixture` puts the lane's `NATS_URL` back when its own container goes, where it used to clear it
  and send the next classes to the compose server.
- Kafka, Pulsar and LocalStack each hand a client back their own address: Kafka in its metadata, Pulsar in a topic
  lookup, LocalStack in the queue URLs it returns. So the gate picks those lanes' host ports first and serves each
  broker on the same port inside its container. NATS, Pub/Sub, RabbitMQ and Postgres take a port Docker picks.
- Each project has a guard test (`kafka_lane_brokers_are_used_everywhere`, `pulsar_lane_brokers_are_used_everywhere`,
  `nats_lane_brokers_are_used_everywhere`, `localstack_lanes_are_used_everywhere`). It fails when a source file names
  the compose address (`"localhost:9092"`, `"pulsar://localhost:6650"` / `"http://localhost:8080"`,
  `"nats://localhost:4222"`, `localhost:4566`). The only exceptions are a short allow list of files that build options
  or stubbed hosts and never connect.
- Fresh brokers expose one race the long-lived compose brokers hid: a Kafka listener with no committed offset
  starts at the latest one and can skip a message sent before its partition was assigned. Kafka's CloudEvents
  receivers now read from `Earliest`, as five other classes already did.

Measured in GH-7065: one build per run, all five suites side by side, LPT-balanced on the worktree's own durations.
The full numbers are in `TRANSPORT-LANES-RESEARCH-2026-12-28.md`. Every run was green apart from the Kafka race above:

| Suite | 1 lane | 2 lanes | 3 lanes | 4 lanes |
|---|---|---|---|---|
| Wolverine.Pubsub.Tests | 636 s | 403 s | 333 s | 248 s |
| Wolverine.Pulsar.Tests | 581 s | 298 s | 202 s | 163 s |
| Wolverine.Kafka.Tests (net10.0) | 403 s | 212 s | 147 s | 174 s (a retry: the race above) |
| Wolverine.Nats.Tests | 362 s | 185 s | 124 s | 104 s |
| Wolverine.AmazonSqs.Tests | 309 s | 155 s | 105 s | 81 s |

The lane containers are started before the build and are ready as it ends, in 0-3 s each. On the chosen lane counts
they add ~9.5 GB to a full gate run; dropping the compose Kafka and Pulsar takes ~4.2 GB back.

Wolverine.Redis.Tests needs no more lanes: it takes about 2 minutes on two. Lanes do not shorten the full gate by
these amounts: it shares its worker budget across every unit, and EfCoreTests (~11 min) sets its floor. A
`--gate-only` or `--affected` run of one of these suites gets the whole gain.

## What the run publishes

Each supervised project run announces itself to a Bobcat monitor when one answers at
`BOBCAT_MONITOR_URL` (default `http://localhost:5525`; a local Stoat host or `bobcat ui` both
listen there). `PublishToMonitor` is on in `build/SupervisedTests.cs`, so the supervisor:

- owns the run bracket: `run_started` with mode `supervised`, the suite (the test project's name),
  the repository path and branch, `BOBCAT_RUN_TAG`, and the true post-filter test total; heartbeats;
  `run_finished` with passed, failed, passed-on-retry and indeterminate counts and the exit code;
- forwards every test's start and verdict as it happens, plus stalls, scheduled retries, lane and
  worker lifecycle, and worker faults;
- hands `BOBCAT_RUN_ID` and `BOBCAT_RUN_OWNER` to its workers, so a worker that publishes for itself
  (the Bobcat.Xunit spec projects below) lands on the same run instead of opening its own.

**A target that runs several projects publishes one run per project, all with the same tag.**
`CIPersistence` publishes `PersistenceTests` and `PostgresqlTests`; `CIMarten` publishes `MartenTests`
and `MartenSubscriptionTests`. A gate on such a target is green when every run under the tag is.

With no monitor listening, as on every CI runner, the probe costs one refused local connection and
nothing is published. `BOBCAT_MONITOR=0` turns publishing off.

### What published before GH-5019

- **No supervised suite published anything.** `Supervisor.PublishToMonitor` is opt-in and the build
  never set it. Stoat could only see these suites through `stoat gate exec` (exit code and commit).
- **The four Bobcat.Xunit spec projects** (`Wolverine.Bobcat.Tests`, `Wolverine.Bobcat.Http.Tests`,
  `IncidentService.Tests`, `ProcessManagerViaHandlers.Tests`, all in `CIBobcat`) published their own
  scenario streams through Bobcat's MTP adapter, including the tag. Under the supervisor each worker
  opened its own run; now they join the supervisor's.

### Targets that cannot publish

`CIAotSmoke`, `CICodegenDrift` and `CICodegenTest` run publish and codegen commands, not test hosts,
so there is no supervised run to announce. Gate on them with `stoat gate exec`, which records the exit
code and commit.

## The suites a plan gates on

| Suite | Command | Docker services |
|---|---|---|
| CoreTests | `./build.sh CoreTests --framework net10.0` | none |
| ActorTests (GH-6260: every actor test on PostgreSQL and SQL Server) | `./build.sh CIActors --framework net10.0` and `./build.sh CIActorFeatures --framework net10.0` (two shards; both make the whole suite) | postgresql, sqlserver, and rabbitmq for `CIActorFeatures` |
| **ActorGate** (the local gate for actor work: ActorTests and ActorTransportTests whole, plus the actor classes of PolecatTests, FisherTests, Wolverine.Bobcat.Tests, TutorialSamples and Wolverine.Http.Tests (GH-6941), as one Bobcat gate through LocalGate's machinery, `build/ActorGate.cs`; `--gate-only ActorTests` runs a slice; its unit durations are kept apart from LocalGate's) | `./build.sh ActorGate --framework net11.0` (`--gate-with AzureServiceBus` adds ActorTransportTests' opt-in Azure Service Bus slot classes and the emulator, GH-6938) | whatever those suites' LocalGate entries name |
| ActorTransportTests (GH-7095: the backend-neutral actor tests on every other slot transport, one target per transport: each runs the classes with its `ActorBackend` trait) | `./build.sh CIActorsRabbitMQ --framework net10.0`, and the same with `CIActorsKafka`, `CIActorsAmazonSqs`, `CIActorsNats`, `CIActorsRedis`, `CIActorsPulsar`, `CIActorsPubsub`, `CIActorsSqlite`, `CIActorsMySql`, `CIActorsOracle` | postgresql and the transport's own: rabbitmq, kafka, localstack, nats, redis-server, pulsar, gcp-pubsub, none, mysql + rabbitmq, oracle + rabbitmq |
| ActorTransportTests on Azure Service Bus slots (GH-6938, opt-in like the ASB suite: the `ActorBackend=AzureServiceBus` classes, which a default gate leaves out) | `./build.sh CIActorsAzureServiceBus --framework net10.0` and `./build.sh CIActorsAzureServiceBusSteps --framework net10.0` (two shards; each takes the box's Azure Service Bus lock and starts the emulator fresh) | postgresql, asb-emulator |
| PostgresqlTests (with PersistenceTests) | `./build.sh CIPostgresql --framework net10.0`, `./build.sh CIPostgresqlTransport --framework net10.0`, `./build.sh CIPostgresqlFeatures --framework net10.0` and `./build.sh CIPersistence --framework net10.0` (four shards of PostgresqlTests; all four make the whole suite) | postgresql, sqlserver, rabbitmq |
| MartenTests | `./build.sh CIMartenDistribution --framework net10.0`, `./build.sh CIMartenNaturalKeys --framework net10.0`, `./build.sh CIMartenTenancy --framework net10.0` and `./build.sh CIMarten --framework net10.0` (four shards of one project; all four make the whole suite) | postgresql |
| EfCoreTests (with EfCoreTests.MultiTenancy) | `./build.sh CIEfCore --framework net10.0` and `./build.sh CIEfCoreMultiTenancy --framework net10.0` | postgresql, sqlserver, rabbitmq |
| SqlServerTests | `./build.sh CISqlServer --framework net10.0` | sqlserver |

`CoreTests` is the one target that compiles the **whole solution** first (`Compile`, after
`Restore`/`Init`, which also empties `artifacts/` and `results/`); the `CI*` targets build only their
own projects.

## Every target

| Target | Test projects | Docker services | Notes |
|---|---|---|---|
| `CoreTests` | CoreTests | none | full-solution compile first; 2 workers in CI, 3 in LocalGate (TCP listeners on PortFinder ports) |
| `CIMessageRouting` | MessageRoutingTests | rabbitmq | `./build.sh ci` runs this after CoreTests |
| `CIPostgresql` / `CIPostgresqlTransport` / `CIPostgresqlFeatures` / `CIPersistence` | PostgresqlTests shards (+ PersistenceTests (net10.0) in `CIPersistence`) | postgresql (+ sqlserver, rabbitmq in `CIPersistence`) | |
| `CISqlServer` | SqlServerTests | sqlserver | 4 workers, one database per lane (`wolverine_w0..`) |
| `CIMySql` | MySqlTests | mysql | |
| `CIOracle` | OracleTests | oracle | the slowest image to become ready |
| `CISqlite` | SqliteTests | none | |
| `CIFisher` | FisherTests, InMemoryTests, ExtendingWolverine.Tests | none | |
| `CIEfCore` / `CIEfCoreMultiTenancy` | EfCoreTests; EfCoreTests.MultiTenancy (net10.0, own job) | postgresql, sqlserver, rabbitmq | |
| `CIMartenDistribution` / `CIMartenNaturalKeys` / `CIMartenTenancy` / `CIMarten` | MartenTests shards (+ MartenSubscriptionTests in `CIMarten`) | postgresql | |
| `CIActors` / `CIActorFeatures` | ActorTests shards | postgresql, sqlserver (+ rabbitmq in `CIActorFeatures`) | 2 workers, databases per lane |
| `CIActorsRabbitMQ`, `CIActorsKafka`, ... `CIActorsAzureServiceBus` | ActorTransportTests, one slot transport each (GH-7095) | postgresql and that transport's | 2 workers, a database per lane. Azure Service Bus is two targets (`CIActorsAzureServiceBusSteps` is the other): 21 minutes on one lane |
| `CIPolecat` / `CIPolecatWorkflow` / `CIPolecatSagas` | PolecatTests shards (+ PolecatIncidentService.Tests in `CIPolecat`) | sqlserver | net10.0 in CI; the local gate follows `--framework` |
| `CICosmosDb` | CosmosDbTests, CosmosDbTests.LeaderElection | rabbitmq (GH-6951: the actor specifications' slots) | starts its own emulator through Testcontainers (Docker required, dynamic ports) |
| `CIRavenDb` | RavenDbTests, RavenDbTests.LeaderElection | rabbitmq (GH-6952: the actor specifications' slots) | embedded RavenDB server; net10.0 |
| `CIClaimCheck` | Wolverine.ClaimCheck.*.Tests | postgresql, sqlserver, fake-gcs-server, nats | |
| `CIAmazonS3` | Wolverine.AmazonS3.Tests | localstack | |
| `CIAzureBlobStorage` | Wolverine.AzureBlobStorage.Tests | azurite | |
| `CIAWSSqs` / `CIAWSSqsCompliance` / `CIAWSSns` (`CIAWS` runs all three) | Wolverine.AmazonSqs.Tests, Wolverine.AmazonSns.Tests | localstack, postgresql | |
| `CIAzureServiceBusLeader` / `CIAzureServiceBusRouting` / `CIAzureServiceBus` | Wolverine.AzureServiceBus.Tests shards | asb-emulator, asb-emulator-2, postgresql | each emulator brings its SQL backend; asb-emulator-2 is a tenant namespace for GH-5196 |
| `CIAzureEventHubs` | Wolverine.AzureEventHubs.Tests | postgresql | starts the Event Hubs emulator and its Azurite with Testcontainers (`EventHubsEmulator`), unless `WOLVERINE_AZURE_EVENT_HUBS` points at one |
| `CIRabbitMQ` | Wolverine.RabbitMQ.Tests | rabbitmq, postgresql, sqlserver | |
| `CICircuitBreaking` | CircuitBreakingTests | rabbitmq, postgresql | |
| `CIKafka` | Wolverine.Kafka.Tests | kafka, postgresql | |
| `CINATS` | Wolverine.Nats.Tests | postgresql | |
| `CIPubsub` | Wolverine.Pubsub.Tests | gcp-pubsub, postgresql | |
| `CIPulsar` | Wolverine.Pulsar.Tests | pulsar, postgresql | |
| `CIRedis` | Wolverine.Redis.Tests | postgresql | |
| `CIMQTT` | Wolverine.MQTT.Tests | postgresql, sqlserver | |
| `CIHttp` | Wolverine.Http.Tests | postgresql | |
| `CIHttpAspVersioning` | Wolverine.Http.AspVersioning.Tests | none | net10.0 |
| `CIHttpCompat` | Wolverine.Http.Compat.Tests | none | runs net10.0 and net11.0 itself (GH-5147) |
| `CITutorialSamples` | TutorialSamples (the code in `docs/tutorials`) | postgresql, sqlserver, rabbitmq | net10.0 in CI; the local gate follows `--framework` |
| `CIGrpc` | Wolverine.Grpc.Tests | none | |
| `CISignalR` | Wolverine.SignalR.Tests | none | hosts its own hubs on free ports, envelopes in SQLite; net10.0 |
| `CIAspireHosting` | Wolverine.Aspire.Hosting.Tests | none from compose | starts the AspireWith* sample AppHosts through Aspire.Hosting.Testing, which run their own Pulsar / LocalStack / Pub/Sub emulator containers on random ports; net10.0 |
| `CIOtel` | TracingTests | rabbitmq | |
| `CIBobcat` | Wolverine.Bobcat.Tests, Wolverine.Bobcat.Http.Tests, IncidentService.Tests, ProcessManagerViaHandlers.Tests | postgresql, sqlserver | Bobcat.Xunit spec projects |
| `CIExtensions` | Wolverine.AI, DataAnnotationsValidation, FluentValidation, MemoryPack, MessagePack and Protobuf tests | none | |
| `CISlowTests` | SlowTests | postgresql, rabbitmq | wall-clock bound; not in the CI matrix |
| `CIAotSmoke` | (AOT publish smoke apps) | postgresql | not a supervised test run |
| `CICodegenDrift` / `CICodegenTest` | (codegen commands) | postgresql, rabbitmq, sqlserver / rabbitmq | not a supervised test run |

The service names are the `docker-compose.yml` service names; the ports are in that file and in the
CLAUDE.md table.

## Docker services

A target starts only the services it names, with `docker compose up -d`, then waits on a real
readiness probe for each (`AwaitDockerServices`). A service whose host port already answers is
**reused, not started**: every worktree is its own compose project, but the ports are fixed, so a
second worktree's `compose up` used to fail with "port is already allocated" while the first
worktree's stack was running. Now every worktree on the box shares whichever stack came up first.

Bringing a stack down is the box owner's call, not a gate's: `docker compose down` in one worktree
stops only that worktree's containers, but other worktrees may be using them.

### Fresh starts: SQL Server and the Azure Service Bus emulator (GH-5532)

Both pile up state on a box where they live for days: the emulator's SQL backend slowed the ASB suite
to about 2 minutes per test, and a 5-day-old SQL Server with hundreds of leftover schemas sat at 300%
CPU. So a run that **owns** one of them starts it fresh: `docker compose -p wolverine up -d
--force-recreate --renew-anon-volumes <services>`, then the usual readiness probes, before its first
test (`StartServicesFresh` in `build/FreshContainers.cs`).

| Target | Starts fresh |
|--------|--------------|
| `CISqlServer`, `CISqlServerTransport` | `sqlserver` |
| `CIPolecat*` shards | `sqlserver` |
| `CIAzureServiceBus`, `CIAzureServiceBusLeader`, `CIAzureServiceBusRouting` | `asb-sql`, `asb-emulator`, plus `asb-sql-2` and `asb-emulator-2` when they are already running. Each shard then starts that second pair if it is not up: `strict_tenancy_5196` uses it as a tenant's own namespace (GH-5196) |
| `TestAllPersistence` | `sqlserver` (through the `FreshContainers` target, before `DockerUp`) |
| `TestAllTransports` | the ASB containers, as above (same) |
| `LocalGate` / `LocalGateSuites` | whichever of the two the selected suites need (any suite with `sqlserver` or `asb-emulator` among its compose services, lanes included), once, after the build and before any unit provisions a database |

Nothing else starts anything fresh: not `DockerUp` (plenty of targets that do not own these services
depend on it), not the other CI targets that merely use SQL Server, and never a plain `dotnet test`.
It happens once per service per build, at the start (a degraded service can also be recreated mid-run,
see the next section). And it is skipped, with a warning and the service reused as it is, when:

- **`--no-fresh-containers`** is passed, or `WOLVERINE_NO_FRESH_CONTAINERS=1` is set: for a developer
  who wants to keep their data.
- **Someone is using it.** SQL Server has a session from another client process (a running test host
  keeps its pooled connections open), or a `Wolverine.AzureServiceBus.Tests` process is running. Every
  Stoat worker on the box shares the `wolverine-*` containers, and recreating one under another run's
  tests fails them.
- **It is not this compose project's container**: another repository's container holding the port.
- **Another run started it fresh within the last 10 minutes.**

Two runs cannot recreate the same service at once: each holds an exclusive file lock,
`~/.wolverine/locks/fresh-sqlserver.lock` or `fresh-asb.lock`, through the recreate and the readiness
wait (a second run waits up to 15 minutes for it). The OS releases it if the build dies. The lock file
also records when the service was last started fresh, which is what the 10 minute rule reads.

Recreating SQL Server drops every database on it, `wolverine_w0..N-1` lanes included; the runs that
use them create them after the fresh start, as they always have.

### Recreating a degraded service mid-run (GH-5545)

A run that started SQL Server or the ASB emulator fresh can also recreate it in the middle of the run,
when the run degrades on it, and carry on. This is for a service that still answers but crawls: SQL
Server spinning in RESOURCE MONITOR under Docker VM memory pressure, or the emulator's SQL backend full
of state. Neither fails a test, so a stall threshold never sees it.

Two signals have to agree:

1. **Bobcat's** (JasperFx/bobcat#824, Bobcat.Supervisor 1.1.0): the last 5 completed tests with a known
   duration each ran more than 10x it, or a test stalled (5 minutes). Bobcat then pauses the run: it
   kills the workers so nothing is mid-test.
2. **The service's own probe**, every 15 seconds while the run goes (`build/ServiceHeal.cs`): the last 3
   probes all unhealthy. SQL Server: a new connection plus a query on `sys.dm_exec_requests` slower than
   3 seconds, failing, or finding requests waiting 5 seconds or more on `RESOURCE_SEMAPHORE_QUERY_COMPILE`
   or `RESOURCE_SEMAPHORE`. The emulator: its management api (5300, and 5301 when the second pair runs)
   slower than 5 seconds, failing, or answering 503.

Slow tests on a service whose probes are healthy recreate nothing: the run resumes. After 2 of those the
run stops pausing and only reports, so a run that is slow for some other reason is not paused every 5
tests.

When both agree, the run recreates the service (`--force-recreate --renew-anon-volumes`, readiness
probes), creates again what the recreate dropped (SqlServerTests' `wolverine_w0..N-1` lanes, or a gate
suite's own database), and resumes. Every recreate is logged with `!!!! GH-5545: RECREATING ...` and the
evidence, and shows in the run's report under "Tracks healed" with the pace before and after.

The rules:

- **Only a run that started the service fresh itself.** Not with `--no-fresh-containers` or
  `WOLVERINE_NO_FRESH_CONTAINERS=1`, not a container another run started fresh a few minutes earlier,
  not one that was in use when the run started, and never another project's container.
- **Never under someone else.** The same guards as a fresh start, checked again under the same file
  lock: another client's SQL Server session or a running `Wolverine.AzureServiceBus.Tests` process
  stops it (after up to 30 seconds for the run's own killed workers to go). Then the run is **aborted**
  rather than left to crawl: its results are not worth having.
- **At most twice per service per run.** A third degradation aborts the run, naming the service.

| Target | May recreate mid-run |
|--------|----------------------|
| `CISqlServer`, `CISqlServerTransport`, `CIPolecat*`, `TestAllPersistence` | `sqlserver` |
| `CIAzureServiceBus*`, `TestAllTransports` | the ASB containers |
| `LocalGate` / `LocalGateSuites` | the ASB containers, through the `asb-emulator` track. SQL Server only when no two units use it at once: one SQL Server suite (`--gate-only SqlServerTests`), or every SQL Server suite on the `sqlserver` track. In a full gate most SQL Server suites have a database of their own and hold no track, so they run side by side and SQL Server is only reported |

The tests in flight when Bobcat paused the run are retried alone on fresh workers, the rest resume in
their lanes. **This is not a retry of failed tests.** Nothing here looks at a test's verdict, and a test
that fails after the recreate is a failure like any other. The retry budget is untouched and none of
these attempts can make a test read as flaky. The point is that results from a degraded service say
nothing about the code, so the run throws away the part of the run that was against it and runs it
again against a healthy one.

Bobcat needs known durations to read the signal. CI targets get CI's from `previous-durations/`;
LocalGate keeps its own in `.bobcat/test-durations/`, written by every unit that ran clean (no abort,
no degradation, no recreate), so the first gate run on a box can only detect a stall.

## Running suites side by side

For Stoat's resource declarations (JasperFx/stoat#101):

- **LocalGate already does all of this** for the whole CI set, with a finer rule for Postgres and SQL
  Server (a database per suite where the suite allows it); see [LocalGate](#localgate-every-suite-at-once-gh-5125).
  What follows is for scheduling separate targets yourself.
- **Treat each Docker service as an exclusive resource for the length of a run.** The suites are
  written to own their services: schema names, queue names, exchange names and topics are hard-coded,
  and fixtures drop and recreate them. Two suites that share a service collide, even from different
  worktrees, because they share the one container. Two suites whose service sets are disjoint can run
  at the same time.
- **PolecatTests waits for itself** (GH-6363). Two runs from different sessions against one SQL Server shared
  `master`'s hard-coded schemas, so two async daemons ran one shard: one run failed with
  `ProgressionProgressOutOfOrderException` ("Expected floor 0 but it had already moved"), the other published
  both runs' events. Each run now holds a server-wide application lock (`OneRunPerServer`), and a second run waits
  for the first, saying so on stderr.
- **The database suites wait for themselves** (GH-6375). The same guard, `TestRunGuard` in `src/TestRunGuards/`
  (linked into each suite like `Servers.cs`), is an assembly fixture in PolecatTests, PostgresqlTests, MartenTests,
  MartenSubscriptionTests, PersistenceTests, EfCoreTests, EfCoreTests.MultiTenancy, ActorTests, ActorTransportTests, SqlServerTests,
  MySqlTests and OracleTests. Each run holds a lock named `wolverine-tests:<suite>` on every server it works, on a
  session of its own (Postgres advisory lock in `postgres`, `sp_getapplock` in `master`, MySQL `GET_LOCK`, Oracle
  `DBMS_LOCK`), so a second run of the **same suite** against the same server waits for the first (up to an hour,
  then fails) and says so on stderr. SqlServerTests locks per catalog instead (`wolverine-tests:SqlServerTests:<catalog>`),
  because its lanes share one server. ActorTests locks per database too (GH-6983): every name it uses outside its own
  PostgreSQL database (tenant databases beside it, MySQL databases, slot queues and topics on every broker) is derived
  from that database by `ActorTests.RunScope`, unchanged on the default `postgres` database, so a gate unit and a run
  from an IDE no longer wait for each other, and the gate runs ActorTests on three lanes. In a gate, every worker is
  also told a file (`WOLVERINE_RUN_GUARD_LOG`) to copy its guard's waiting and finished lines to, and the gate prints
  them as `[run guard]` lines (`build/RunGuardLog.cs`): the supervisor shows none of a worker's own output. LocalGate and CI never wait on it: their lanes and units already get a server
  or database of their own. It does **not** keep two *different* suites apart, so the rule above still applies across
  suites, and to every suite not in that list (the transport suites, the claim-check and leader-election suites,
  Wolverine.Http.Tests, CIBobcat).
- **The per-lane databases are shared too.** `CISqlServer` runs four workers against `wolverine_w0..3`
  on SQL Server (the Postgres equivalent, `postgresDatabasePerLane`, is not used by any target today),
  so two runs that use lanes collide on those names.
- **Suites with no service** (`CoreTests`, `CISqlite`, `CIFisher`, `CIGrpc`, `CISignalR`,
  `CIHttpAspVersioning`, `CIHttpCompat`, `CIExtensions`) only compete for CPU and memory. `CICosmosDb` starts its own
  emulator on dynamic ports, so it does not collide either, but the emulator is heavy. `CIAspireHosting` is the
  same: Aspire starts each broker and emulator itself, on random host ports.
- **One target per worktree at a time.** The build writes `bin/` and `obj/` in place, and `CoreTests`
  compiles the whole solution, so two gates in one worktree race on the same outputs.
- **CPU.** The supervisor clamps a target's workers to half the machine's cores, so a box running
  several suites still oversubscribes. Budget roughly one core per worker plus the containers.
