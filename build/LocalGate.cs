using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Bobcat.Supervisor;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Serilog;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

// GH-5125. The local commit-and-push gate: one command that runs, on one box, what tests.yml,
// dotnet.yml, http.yml, fsharp.yml, command-line.yml and bobcat-samples.yml run as ~50 GitHub jobs.
// It is Bobcat's Gate (Bobcat.Supervisor 1.0.0, bobcat#729, docs/local-gates.md in JasperFx/bobcat):
//
//   ./build.sh LocalGate                              every suite, then the extras
//   ./build.sh LocalGateSuites                        the supervised suites alone
//   ./build.sh LocalGateSuites --gate-only Marten     only the suites whose project name contains "Marten"
//   ./build.sh LocalGate --gate-with AzureServiceBus  every suite plus the opt-in suites named (see OptIn below)
//   ./build.sh LocalGate --framework all              every framework a suite declares (every framework, net10.0 AND net11.0)
//   ./build.sh LocalGate --affected                   only what the change since the merge base with origin/main can
//                                                     reach, per dotnet-affected (build/AffectedGate.cs); --affected-from <ref>
//   ./build.sh LocalGatePlan --affected               what that would run, without running it
//
// Release, as in CI, unless --configuration says otherwise. The framework is .nuke/parameters.json's
// net10.0, as in CI; a suite that does not target it runs on its newest.
//
// What it does, in order:
//
//   1. Starts (or reuses) every docker-compose service a selected suite needs, without waiting.
//   2. Builds ONCE, Release, while the containers boot: one `dotnet build` per framework over a
//      generated solution of the selected test projects. Not the whole solution: `-f` on a
//      solution applies to every project in it, and wolverine.slnx has net10.0-only and net10.0;net11.0
//      projects side by side (bobcat#774), while building it unpinned builds everything twice.
//   3. Waits for the services' real readiness probes (AwaitDockerServices), then runs every suite as
//      a unit of one Bobcat gate: longest first, concurrently, under one worker budget, never two
//      units on one track. Each unit's supervisor is configured exactly as its CI target's is
//      (configureSupervisor), and each leaves the same ledger behind, filed under "LocalGate".
//   4. LocalGate then runs the gates that are not test hosts, one after another, as the targets they
//      are: the describe-handlers / event-model smoke, the AOT smoke, the Bobcat samples, then the two
//      codegen gates, which rewrite the tree. The first three start beside the suites' tail, as soon as
//      every unit has started (build/LocalGateExtras.cs); the codegen pair always runs after every suite.
//
// THE ISOLATION RULES, which are the whole design. A track is exclusive: units naming one run one at a
// time. What collides on a shared server is NAMES (schemas, queues, topics, sibling databases), never
// the server itself, so:
//
//   - Postgres and SQL Server: a suite that only ever touches the database its connection string
//     names gets a database of its own (wolverine_gate_<suite>, recreated per run, handed to every
//     worker as ConnectionStrings__postgres / ConnectionStrings__sqlserver, which src/Servers.cs
//     reads first) and holds no track at all. A suite that also creates databases BESIDE it on Postgres
//     under fixed names (tenant1-4, db1-3, players, things, ...) gets a Postgres SERVER of its own per
//     lane instead (ServerUse.LaneServers, GH-5958, build/GateLaneServers.cs): those names are
//     server-wide, and MartenTests, PostgresqlTests, PersistenceTests and the EF suites share several of
//     them. On SQL Server their siblings are their own or named after the catalog, so OwnDatabase does.
//     ServerUse.Shared (the default database, holding the server's track) is left for a suite that needs
//     it; none does today. SqlServerTests keeps its own four lanes (wolverine_w0..3, LaneDatabases-scoped
//     siblings).
//   - Brokers and emulators (rabbitmq, kafka, localstack, the ASB emulator, pulsar, gcp-pubsub,
//     nats, mysql, oracle, azurite, fake-gcs-server) are one track each: queue, topic and bucket
//     names are hard-coded across their suites.
//   - Fixed local ports are tracks too: the two MQTT suites both host a broker on 1883/1884; the
//     Cosmos DB suites each start an emulator through Testcontainers, which is heavy enough that two
//     at once is a bad trade; RavenDB's embedded servers.
//   - Everything else (CoreTests, the extension suites, SQLite, Fisher, gRPC, the F# compile gates)
//     holds nothing and is limited only by the worker budget.
//
// `VerifyLocalGateCoverage` fails when a test project in wolverine.slnx is neither a suite here nor
// named in NotGated with its reason, so a new suite cannot silently stay out of the gate.
// `LocalGateManifest` writes build/gates.json from the same table, for Stoat and anything else that
// wants the list without compiling the build.
partial class Build
{
    [Parameter("LocalGate: worker processes across every unit at once (default: two thirds of the cores)")]
    readonly int? GateWorkers;

    /// <summary>
    /// GH-5958: two thirds of the cores, not Bobcat's half. Most of the gate's time is broker and database waits, so
    /// half the cores left the box idle: on 18 cores, 12 workers ran the suites in 20m29s against 22m16s on 9, with a
    /// median load of about 10.5. --gate-workers still wins.
    /// </summary>
    static int defaultGateWorkers => Math.Max(1, Environment.ProcessorCount * 2 / 3);

    [Parameter("LocalGate: run only the suites whose project name contains one of these (case-insensitive)")]
    readonly string[] GateOnly;

    [Parameter("LocalGate: also run the opt-in suites whose project name contains one of these (case-insensitive), e.g. AzureServiceBus")]
    readonly string[] GateWith;

    [Parameter("LocalGate: reuse the test hosts already built under bin/Release instead of building them")]
    readonly bool GateSkipBuild;

    const string GateLedgerJob = "LocalGate";

    /// <summary>
    /// How a suite uses one of the two relational servers. See the isolation rules at the top.
    /// </summary>
    enum ServerUse
    {
        None,

        /// <summary>A database of its own, recreated per run; holds no track.</summary>
        OwnDatabase,

        /// <summary>The default database, as CI runs it, holding the server's track.</summary>
        Shared,

        /// <summary>SqlServerTests: its own wolverine_w0..N-1 lanes, as CISqlServer runs it.</summary>
        Lanes,

        /// <summary>
        /// GH-5958: a server of its own per lane, a container the gate starts for the run and removes after it
        /// (build/GateLaneServers.cs). For a suite that creates sibling databases under fixed names: each lane's
        /// siblings are on its own server, so the suite holds no track and can run on several lanes. Postgres only.
        /// </summary>
        LaneServers,

        /// <summary>
        /// GH-5958: a database of its own per lane on the compose server, recreated as the unit starts
        /// ({suite database}_w{lane}). For a suite on several lanes whose classes use the database under fixed schema
        /// names but create no sibling databases: each lane's schemas are in its own database, so the lanes cannot
        /// reset each other's tables. Holds no track.
        /// </summary>
        DatabasePerLane
    }

    /// <summary>One test project of the gate and everything its CI target knows about running it.</summary>
    sealed record GateSuite(string Path, string CITargets)
    {
        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

        /// <summary>Docker-compose services the suite needs, besides postgresql and sqlserver.</summary>
        public string[] Services { get; init; } = [];

        /// <summary>
        /// GH-5958: compose services in <see cref="Services"/> the suite uses only under names of its own (queues,
        /// exchanges), so it needs the service running but does not hold its track.
        /// </summary>
        public string[] SharesServices { get; init; } = [];

        /// <summary>Exclusive resources that are not compose services (fixed ports, heavy emulators).</summary>
        public string[] Holds { get; init; } = [];

        public ServerUse Postgres { get; init; }
        public ServerUse SqlServer { get; init; }
        public int Workers { get; init; } = 1;

        /// <summary>Frameworks the gate may pick from, when CI pins the suite to fewer than it declares.</summary>
        public string[] Frameworks { get; init; }

        /// <summary>Extra environment for every worker.</summary>
        public Dictionary<string, string> Environment { get; init; } = new();

        /// <summary>
        /// Connection strings each lane gets its own of, by lane number, handed over as ConnectionStrings__{name}
        /// (which src/Servers.cs reads first). For services the gate already runs one of per lane.
        /// </summary>
        public Dictionary<string, Func<int, string>> LaneConnectionStrings { get; init; } = new();

        /// <summary>
        /// GH-5958: brokers each lane gets a container of its own of (build/GateLaneServers.cs), by kind, and the
        /// environment variables that tell a worker its lane's address. For a suite that reaches its broker through
        /// an address it reads from the environment and uses fixed names on it, so its lanes cannot share one.
        /// A variable written <c>NAME:part</c> gets that part of the address instead of the connection string
        /// (GH-7076: <c>:management</c>, a RabbitMQ lane broker's management API).
        /// </summary>
        public Dictionary<string, string[]> LaneBrokers { get; init; } = new();

        /// <summary>
        /// Left out of a default LocalGate run; it runs only when named with --gate-with or --gate-only. Still a
        /// gated suite as far as VerifyLocalGateCoverage is concerned, so it never goes in NotGated.
        /// </summary>
        public bool OptIn { get; init; }

        /// <summary>
        /// GH-6938. Tests of the suite that need a service the suite does not start unless asked for, as an opt-in suite
        /// does: those whose class carries the trait <see cref="OptInTestGroup.Trait"/> = <see cref="OptInTestGroup.Value"/>.
        /// They are left out of the suite's unit unless --gate-with or --gate-only names <see cref="OptInTestGroup.OptInName"/>;
        /// named, they run, and their services join the suite's and hold their tracks.
        /// </summary>
        public OptInTestGroup[] OptInTests { get; init; } = [];

        /// <summary>
        /// Under --affected (build/AffectedGate.cs), the paths whose change brings this opt-in suite into the run.
        /// </summary>
        public string[] JoinsWhenChanged { get; init; } = [];

        /// <summary>
        /// Under --affected, project directories (path prefixes) the suite builds by shelling out rather than by
        /// ProjectReference, so the project graph cannot see them: the suite runs when one of them is affected.
        /// </summary>
        public string[] Watches { get; init; } = [];

        public IEnumerable<string> ComposeServices()
        {
            // A suite on lane servers never touches the compose Postgres
            if (Postgres is not (ServerUse.None or ServerUse.LaneServers)) yield return "postgresql";
            if (SqlServer != ServerUse.None) yield return "sqlserver";
            foreach (var service in Services) yield return service;
        }

        public IEnumerable<string> Tracks()
        {
            if (Postgres == ServerUse.Shared) yield return "postgresql";
            if (SqlServer == ServerUse.Shared) yield return "sqlserver";
            foreach (var service in Services.Except(SharesServices)) yield return service;
            foreach (var resource in Holds) yield return resource;
        }
    }

    /// <summary>
    /// Every suite the CI workflows run, one entry per test project. Each project's CI shards (CIMarten,
    /// CIMartenDistribution, CIMartenTenancy, ...) fold back into one unit here: the shards exist to fit
    /// GitHub's 20 minute job cap, and the namespaces they split by are the whole project between them.
    /// </summary>
    static readonly GateSuite[] GateSuites =
    [
        // ─── dotnet.yml (`./build.sh ci`) ───
        // Three lanes: no service, and its TCP listeners take their ports from PortFinder (CI runs it on two)
        new("src/Testing/CoreTests/CoreTests.csproj", "CoreTests") { Workers = 3 },
        // GH-5545: the build's own decisions (build/ServiceHeal.cs)
        new("src/Testing/BuildTests/BuildTests.csproj", "CoreTests"),
        // GH-5958: routing assertions over conventional queues named after its own message types, so it shares the broker
        new("src/Testing/MessageRoutingTests/MessageRoutingTests.csproj", "CIMessageRouting")
        {
            Services = ["rabbitmq"], SharesServices = ["rabbitmq"]
        },

        // ─── Persistence ───
        // GH-5958: the Postgres chain. These suites create sibling databases under fixed, server-wide names, and used to
        // share the compose Postgres and its track, one after another, for ~100 minutes at the end of the gate. Each
        // lane now gets a Postgres server of its own (ServerUse.LaneServers), so they run beside each other and beside
        // everything else. They still need RabbitMQ for a handful of classes, but on queue names of their own, so they
        // share the broker without holding its track. On SQL Server each has a database of its own (OwnDatabase): what
        // they collided on there was master itself, and the siblings they create are either theirs alone (db1-3 in
        // EfCoreTests.MultiTenancy, polecat_* in PolecatTests) or named after the catalog (EfCoreTests' {catalog}_anc_a).
        // Those that use SQL Server stay on one lane, because two lanes would share that one database.
        new("src/Persistence/PersistenceTests/PersistenceTests.csproj", "CIPersistence")
        {
            Postgres = ServerUse.LaneServers, SqlServer = ServerUse.OwnDatabase, Services = ["rabbitmq"], Frameworks = ["net10.0"],
            SharesServices = ["rabbitmq"]
        },
        new("src/Persistence/PostgresqlTests/PostgresqlTests.csproj", "CIPersistence, CIPostgresql, CIPostgresqlTransport, CIPostgresqlFeatures")
        {
            Postgres = ServerUse.LaneServers, Services = ["rabbitmq"], SharesServices = ["rabbitmq"], Workers = 3
        },
        new("src/Persistence/MartenTests/MartenTests.csproj", "CIMarten, CIMartenDistribution, CIMartenNaturalKeys, CIMartenTenancy")
        {
            Postgres = ServerUse.LaneServers, Workers = 4
        },
        new("src/Persistence/MartenSubscriptionTests/MartenSubscriptionTests.csproj", "CIMarten") { Postgres = ServerUse.OwnDatabase },
        new("src/Persistence/EfCoreTests/EfCoreTests.csproj", "CIEfCore")
        {
            Postgres = ServerUse.LaneServers, SqlServer = ServerUse.OwnDatabase, Services = ["rabbitmq"], SharesServices = ["rabbitmq"]
        },
        new("src/Persistence/EfCoreTests.MultiTenancy/EfCoreTests.MultiTenancy.csproj", "CIEfCoreMultiTenancy")
        {
            Postgres = ServerUse.LaneServers, SqlServer = ServerUse.OwnDatabase
        },
        // GH-6260: actor state in the database each connection string names, slot queues named per schema on the broker, which
        // it shares.
        // GH-6983: every name it uses outside its own database (sibling databases, broker names) is derived from its
        // PostgreSQL database (ActorTests.RunScope) and its run guard is per database, so its lanes run side by side, each
        // on databases of its own
        // 12/28: no Frameworks pin, so `--framework net11.0` runs it on net11.0 (CI's targets pin net10.0 themselves). The
        // same for ActorTransportTests, PolecatTests, FisherTests, Wolverine.Http.Tests and TutorialSamples, the other suites
        // ActorGate runs, which target net10.0;net11.0 for it
        new("src/Testing/ActorTests/ActorTests.csproj", "CIActors, CIActorFeatures")
        {
            Postgres = ServerUse.DatabasePerLane, SqlServer = ServerUse.DatabasePerLane, Workers = 3,
            Services = ["rabbitmq"], SharesServices = ["rabbitmq"]
        },
        // GH-7095: the backend-neutral actor tests on every other slot transport. Its names on every broker and database
        // server follow from its PostgreSQL database (RunScope), as ActorTests' do, so it shares all but one of them
        // GH-6954: a few of its Oracle classes use the one WOLVERINE schema OracleTests uses, whose compliance tests empty the
        // actor tables, so it holds Oracle's track
        // GH-6938: its Azure Service Bus classes are opt-in, like the Azure Service Bus suite: they run only with
        // --gate-with AzureServiceBus, and then the unit holds the emulator's track, because the emulator caps a namespace
        // at 50 entities and those classes empty it as they start
        new("src/Testing/ActorTransportTests/ActorTransportTests.csproj",
            "CIActorsRabbitMQ, CIActorsKafka, CIActorsAmazonSqs, CIActorsNats, CIActorsRedis, CIActorsPulsar, CIActorsPubsub, CIActorsSqlite, " +
            "CIActorsMySql, CIActorsOracle, CIActorsAzureServiceBus, CIActorsAzureServiceBusSteps")
        {
            Postgres = ServerUse.DatabasePerLane, Workers = 4,
            Services = ["rabbitmq", "kafka", "localstack", "nats", "redis-server", "pulsar", "gcp-pubsub", "mysql", "oracle"],
            SharesServices = ["rabbitmq", "kafka", "localstack", "nats", "redis-server", "pulsar", "gcp-pubsub", "mysql"],
            OptInTests = [new OptInTestGroup("ActorBackend", "AzureServiceBus", "AzureServiceBus", ["asb-emulator"])]
        },
        new("src/Persistence/SqlServerTests/SqlServerTests.csproj", "CISqlServer, CISqlServerTransport")
        {
            SqlServer = ServerUse.Lanes, Workers = 4
        },
        // GH-5958: their sibling databases are polecat_* names no other suite uses, or named after the catalog
        new("src/Persistence/PolecatTests/PolecatTests.csproj", "CIPolecat, CIPolecatWorkflow, CIPolecatSagas")
        {
            SqlServer = ServerUse.OwnDatabase
        },
        new("src/Persistence/Polecat/PolecatIncidentService.Tests/PolecatIncidentService.Tests.csproj", "CIPolecat")
        {
            SqlServer = ServerUse.OwnDatabase, Frameworks = ["net10.0"]
        },
        new("src/Persistence/MySql/MySqlTests/MySqlTests.csproj", "CIMySql") { Services = ["mysql"] },
        new("src/Persistence/Oracle/OracleTests/OracleTests.csproj", "CIOracle") { Services = ["oracle"] },
        // GH-6209. Its schemas and MySQL database have names of their own, so it shares MySQL and Oracle without holding
        // their tracks. It shells `dotnet build` on the 6.x seeder beside it, which no ProjectReference names
        new("src/Persistence/MessageStoreUpgrade/MessageStoreUpgradeTests/MessageStoreUpgradeTests.csproj", "CIMessageStoreUpgrade")
        {
            Postgres = ServerUse.OwnDatabase, SqlServer = ServerUse.OwnDatabase, Services = ["mysql", "oracle"],
            SharesServices = ["mysql", "oracle"],
            Watches = ["src/Persistence/MessageStoreUpgrade/Wolverine6StoreSeeder"]
        },
        new("src/Persistence/SqliteTests/SqliteTests.csproj", "CISqlite"),
        new("src/Persistence/FisherTests/FisherTests.csproj", "CIFisher"),
        new("src/Persistence/InMemoryTests/InMemoryTests.csproj", "CIFisher"),
        new("src/Samples/ExtendingWolverine/ExtendingWolverine.Tests/ExtendingWolverine.Tests.csproj", "CIFisher"),
        // GH-6951. Its actor specifications put their slots on RabbitMQ queues of their own names
        new("src/Persistence/CosmosDbTests/CosmosDbTests.csproj", "CICosmosDb")
        {
            Holds = ["cosmos-emulator"], Services = ["rabbitmq"], SharesServices = ["rabbitmq"]
        },
        new("src/Persistence/LeaderElection/CosmosDbTests.LeaderElection/CosmosDbTests.LeaderElection.csproj", "CICosmosDb")
        {
            Holds = ["cosmos-emulator"]
        },
        // GH-6952. Its actor specifications put their slots on RabbitMQ queues of their own names
        new("src/Persistence/RavenDbTests/RavenDbTests.csproj", "CIRavenDb")
        {
            Holds = ["ravendb"], Frameworks = ["net10.0"], Services = ["rabbitmq"], SharesServices = ["rabbitmq"]
        },
        new("src/Persistence/LeaderElection/RavenDbTests.LeaderElection/RavenDbTests.LeaderElection.csproj", "CIRavenDb")
        {
            Holds = ["ravendb"], Frameworks = ["net10.0"]
        },
        new("src/Persistence/Wolverine.ClaimCheck.Postgresql.Tests/Wolverine.ClaimCheck.Postgresql.Tests.csproj", "CIClaimCheck")
        {
            Postgres = ServerUse.OwnDatabase
        },
        new("src/Persistence/Wolverine.ClaimCheck.SqlServer.Tests/Wolverine.ClaimCheck.SqlServer.Tests.csproj", "CIClaimCheck")
        {
            SqlServer = ServerUse.OwnDatabase
        },
        new("src/Persistence/Wolverine.ClaimCheck.Marten.Tests/Wolverine.ClaimCheck.Marten.Tests.csproj", "CIClaimCheck")
        {
            Postgres = ServerUse.OwnDatabase
        },
        new("src/Persistence/Wolverine.ClaimCheck.GoogleCloudStorage.Tests/Wolverine.ClaimCheck.GoogleCloudStorage.Tests.csproj", "CIClaimCheck")
        {
            Services = ["fake-gcs-server"]
        },
        new("src/Persistence/Wolverine.ClaimCheck.Nats.Tests/Wolverine.ClaimCheck.Nats.Tests.csproj", "CIClaimCheck") { Services = ["nats"] },
        new("src/Persistence/Wolverine.AmazonS3.Tests/Wolverine.AmazonS3.Tests.csproj", "CIAmazonS3") { Services = ["localstack"] },
        new("src/Persistence/Wolverine.AzureBlobStorage.Tests/Wolverine.AzureBlobStorage.Tests.csproj", "CIAzureBlobStorage")
        {
            Services = ["azurite"]
        },

        // ─── Transports ───
        // GH-7076: three lanes, each on a RabbitMQ broker of its own (its classes use literal queue and exchange names,
        // purge and delete them, and add virtual hosts and users through the management API) and a Postgres and SQL
        // Server database of its own. RabbitTesting.Lanes.cs points every host and every raw client of the project at
        // the lane's broker. No compose broker and no rabbitmq track: 883 s on one lane, 312 s on three (GH-7065).
        // CI keeps its two shards on the compose broker.
        new("src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Wolverine.RabbitMQ.Tests.csproj", "CIRabbitMQ, CIRabbitMQCluster")
        {
            Postgres = ServerUse.DatabasePerLane, SqlServer = ServerUse.DatabasePerLane, Workers = 3,
            LaneBrokers = new()
            {
                [RabbitMqLaneServer] = ["WOLVERINE_RABBITMQ_LANE", $"WOLVERINE_RABBITMQ_LANE_MANAGEMENT:{ManagementAddressPart}"]
            }
        },
        // GH-5958: each class listens on a queue named after itself and the time (CircuitBreakerIntegrationContext), so
        // it shares the broker with Wolverine.RabbitMQ.Tests instead of waiting 13 minutes for its track
        new("src/Transports/RabbitMQ/CircuitBreakingTests/CircuitBreakingTests.csproj", "CICircuitBreaking")
        {
            Services = ["rabbitmq"], SharesServices = ["rabbitmq"], Postgres = ServerUse.OwnDatabase
        },
        // GH-7065: three lanes, each on a LocalStack of its own (fixed queue names, purged and deleted) and a database of
        // its own for the durable classes. LocalStackLane.cs points every host and raw client at the lane's LocalStack.
        // No compose LocalStack and no localstack track: 309 s on one lane, 105 s on three. CI keeps the compose one.
        new("src/Transports/AWS/Wolverine.AmazonSqs.Tests/Wolverine.AmazonSqs.Tests.csproj", "CIAWSSqs, CIAWSSqsCompliance")
        {
            Postgres = ServerUse.DatabasePerLane, Workers = 3,
            LaneBrokers = new() { [LocalStackLaneServer] = ["WOLVERINE_LOCALSTACK_LANE"] }
        },
        new("src/Transports/AWS/Wolverine.AmazonSns.Tests/Wolverine.AmazonSns.Tests.csproj", "CIAWSSns")
        {
            Services = ["localstack"], Postgres = ServerUse.OwnDatabase
        },
        new("src/Transports/Azure/Wolverine.AzureServiceBus.Tests/Wolverine.AzureServiceBus.Tests.csproj",
            "CIAzureServiceBus, CIAzureServiceBusLeader, CIAzureServiceBusRouting")
        {
            // Two lanes, one emulator pair each. The suite deletes everything in its emulator between tests, so two lanes
            // can never share one, and the supervisor keeps each class on one lane. GH-5196: strict_tenancy_5196 uses
            // asb-emulator-2 as a tenant's own namespace, so it is [Trait("Isolated", "true")] and runs alone after the
            // lanes. The Postgres-backed classes use schemas of their own (registry, asb_dlq_recovery, gletters_asb,
            // gh5116_asb, Bug_5202's prefix), so the lanes share the suite's database
            Services = ["asb-emulator", "asb-emulator-2"], Postgres = ServerUse.OwnDatabase, Workers = 2,
            LaneConnectionStrings = new()
            {
                ["azureservicebus"] = lane => azureServiceBusEmulatorForLane(lane, management: false),
                ["azureservicebus-management"] = lane => azureServiceBusEmulatorForLane(lane, management: true)
            },
            // Jeremy 2026-11-17: opt-in. The emulators are slow and contended, so the suite runs only when a change
            // touches src/Transports/Azure/Wolverine.AzureServiceBus*: --gate-with AzureServiceBus, or --gate-only AzureServiceBus alone, and
            // --affected brings it in on its own for exactly that change
            OptIn = true,
            JoinsWhenChanged = ["src/Transports/Azure/Wolverine.AzureServiceBus"]
        },
        new("src/Transports/Azure/Wolverine.AzureEventHubs.Tests/Wolverine.AzureEventHubs.Tests.csproj", "CIAzureEventHubs")
        {
            // Starts its own Event Hubs emulator and Azurite with Testcontainers, on random ports
            Postgres = ServerUse.OwnDatabase
        },
        // GH-7065: three lanes, each on a Kafka broker of its own (fixed topic names and consumer groups) and a database
        // of its own, read through KafkaContainerFixture. No compose Kafka and no kafka track: 403 s on one lane, 147 s
        // on three. CI keeps the compose broker.
        new("src/Transports/Kafka/Wolverine.Kafka.Tests/Wolverine.Kafka.Tests.csproj", "CIKafka")
        {
            Postgres = ServerUse.DatabasePerLane, Workers = 3,
            LaneBrokers = new() { [KafkaLaneServer] = ["WOLVERINE_KAFKA_LANE"] }
        },
        new("src/Transports/MQTT/Wolverine.MQTT.Tests/Wolverine.MQTT.Tests.csproj", "CIMQTT")
        {
            Holds = ["mqtt-broker-ports"], Postgres = ServerUse.OwnDatabase, SqlServer = ServerUse.OwnDatabase
        },
        // GH-7065: three lanes, each on a NATS server of its own (fixed subjects and streams), handed over as the
        // NATS_URL the suite already reads, and a database of its own. NatsContainerFixture's classes still start a
        // server of their own per process. No compose NATS and no nats track: 362 s on one lane, 124 s on three.
        // CINATS never starts nats and the suite falls back to Testcontainers.
        new("src/Transports/NATS/Wolverine.Nats.Tests/Wolverine.Nats.Tests.csproj", "CINATS")
        {
            Postgres = ServerUse.DatabasePerLane, Workers = 3,
            LaneBrokers = new() { [NatsLaneServer] = ["NATS_URL"] }
        },
        // GH-5958: lanes, each on a Pub/Sub emulator of its own (the suite's topics have fixed names: "orders",
        // "sr", "colors", ...) and a database of its own for the durable compliance classes. No compose emulator.
        // GH-7065: four lanes, not two: 403 s on two, 248 s on four (~570 MB an emulator).
        new("src/Transports/GCP/Wolverine.Pubsub.Tests/Wolverine.Pubsub.Tests.csproj", "CIPubsub")
        {
            Postgres = ServerUse.DatabasePerLane, Workers = 4,
            LaneBrokers = new() { [PubsubLaneServer] = ["WOLVERINE_PUBSUB_EMULATOR", "PUBSUB_EMULATOR_HOST"] }
        },
        // GH-7065: three lanes, each on a standalone Pulsar of its own (fixed topic names), handed over as the
        // WOLVERINE_PULSAR / WOLVERINE_PULSAR_HTTP that PulsarContainerFixture reads (GH-3799), so no worker starts a
        // container of its own, and a database of its own. Heap-capped at ~1.1 GB a broker. No compose Pulsar and no
        // pulsar track: 581 s on one lane, 202 s on three. CIPulsar keeps the compose broker.
        new("src/Transports/Pulsar/Wolverine.Pulsar.Tests/Wolverine.Pulsar.Tests.csproj", "CIPulsar")
        {
            Postgres = ServerUse.DatabasePerLane, Workers = 3,
            LaneBrokers = new()
            {
                [PulsarLaneServer] = ["WOLVERINE_PULSAR", $"WOLVERINE_PULSAR_HTTP:{ManagementAddressPart}"]
            }
        },
        // GH-5958: two lanes. Every worker process starts a Redis container of its own (RedisContainerFixture), so the
        // lanes never share a broker; the durable and partitioned classes keep their fixed schema names in a database
        // per lane.
        new("src/Transports/Redis/Wolverine.Redis.Tests/Wolverine.Redis.Tests.csproj", "CIRedis")
        {
            Postgres = ServerUse.DatabasePerLane, Workers = 2
        },
        // GH-5958: its queues are its own (otel.subscriber.*, retry-attempt-links-*), so it shares the broker
        new("src/Testing/OpenTelemetry/TracingTests/TracingTests.csproj", "CIOtel")
        {
            Services = ["rabbitmq"], SharesServices = ["rabbitmq"]
        },
        new("src/Wolverine.Grpc.Tests/Wolverine.Grpc.Tests.csproj", "CIGrpc"),
        // Hosts its own hubs on Kestrel and stores envelopes in SQLite, so no service and no track
        new("src/Transports/SignalR/Wolverine.SignalR.Tests/Wolverine.SignalR.Tests.csproj", "CISignalR"),
        // Starts the AspireWith* sample AppHosts through Aspire.Hosting.Testing: Pulsar, LocalStack and the gcloud
        // Pub/Sub emulator each run in a container of Aspire's own, on random host ports, so no compose service
        // and no track. They are heavy, so the suite runs its classes one at a time (NoParallelization.cs).
        new("src/Testing/Wolverine.Aspire.Hosting.Tests/Wolverine.Aspire.Hosting.Tests.csproj", "CIAspireHosting"),

        // ─── http.yml ───
        new("src/Http/Wolverine.Http.Tests/Wolverine.Http.Tests.csproj", "CIHttp") { Postgres = ServerUse.OwnDatabase },
        new("src/Http/Wolverine.Http.Compat.Tests/Wolverine.Http.Compat.Tests.csproj", "CIHttpCompat"),
        // GH-6282: the generated (Kiota) client against a Wolverine.Http sample. No database or broker
        new("src/Samples/GeneratedClientSample/OrdersApi.Tests/OrdersApi.Tests.csproj", "CIHttpCompat"),
        new("src/Http/Wolverine.Http.AspVersioning.Tests/Wolverine.Http.AspVersioning.Tests.csproj", "CIHttpAspVersioning")
        {
            Frameworks = ["net10.0"]
        },

        // The documentation tutorials' samples: a Marten schema per tutorial, and one SQL Server database of its own.
        // The dead letter queue and concurrency tutorials use RabbitMQ, on plain queue names ("control") and the
        // broker's default dead letter queue, so it holds the broker's track rather than sharing it
        new("src/Samples/TutorialSamples/TutorialSamples.csproj", "CITutorialSamples")
        {
            Postgres = ServerUse.OwnDatabase, SqlServer = ServerUse.OwnDatabase, Services = ["rabbitmq"]
        },

        // ─── CIBobcat ───
        new("src/Bobcat/Wolverine.Bobcat.Tests/Wolverine.Bobcat.Tests.csproj", "CIBobcat")
        {
            Postgres = ServerUse.OwnDatabase, SqlServer = ServerUse.OwnDatabase
        },
        new("src/Bobcat/Wolverine.Bobcat.Http.Tests/Wolverine.Bobcat.Http.Tests.csproj", "CIBobcat")
        {
            Postgres = ServerUse.OwnDatabase, SqlServer = ServerUse.OwnDatabase
        },
        new("src/Bobcat/Bobcat.CritterStackScenario.Tests/Bobcat.CritterStackScenario.Tests.csproj", "CIBobcat")
        {
            Postgres = ServerUse.OwnDatabase, SqlServer = ServerUse.OwnDatabase
        },
        new("src/Bobcat/Wolverine.Bobcat.EventModel.Tests/Wolverine.Bobcat.EventModel.Tests.csproj", "CIBobcat")
        {
            Postgres = ServerUse.OwnDatabase, SqlServer = ServerUse.OwnDatabase
        },

        // ─── CIExtensions ───
        new("src/Extensions/Wolverine.AI.Tests/Wolverine.AI.Tests.csproj", "CIExtensions"),
        new("src/Extensions/Wolverine.DataAnnotationsValidation.Tests/Wolverine.DataAnnotationsValidation.Tests.csproj", "CIExtensions"),
        new("src/Extensions/Wolverine.FluentValidation.Tests/Wolverine.FluentValidation.Tests.csproj", "CIExtensions"),
        new("src/Extensions/Wolverine.MemoryPack.Tests/Wolverine.MemoryPack.Tests.csproj", "CIExtensions"),
        new("src/Extensions/Wolverine.MessagePack.Tests/Wolverine.MessagePack.Tests.csproj", "CIExtensions"),
        new("src/Extensions/Wolverine.Protobuf.Tests/Wolverine.Protobuf.Tests.csproj", "CIExtensions"),

        // ─── fsharp.yml: `dotnet test` in that workflow, supervised here. ───
        // Each shells `dotnet build` on its sibling fixture (or app), which no ProjectReference names, so it watches
        // every project beside it with the same prefix: the paths fsharp.yml filters on. fsharp.yml starts postgresql,
        // redis-server, localstack and azurite (GH-6887, GH-6895), and these get the same: the F# storage handlers run
        // against Redis, LocalStack and Azurite on a bucket, container and keys of their own (fsharp-invoices,
        // fsharp-reports, random ids), so the suite shares those services rather than holding their tracks; the
        // Marten and EF Core samples run on PostgreSQL through Servers.PostgresConnectionString.
        new("src/Testing/Wolverine.Core.FSharpTests/Wolverine.Core.FSharpTests.csproj", "fsharp.yml")
        {
            Watches = ["src/Testing/Wolverine.Core.FSharp"],
            Services = ["redis-server", "localstack", "azurite"], SharesServices = ["redis-server", "localstack", "azurite"]
        },
        new("src/Testing/Wolverine.Http.FSharpTests/Wolverine.Http.FSharpTests.csproj", "fsharp.yml")
            { Watches = ["src/Testing/Wolverine.Http.FSharp"] },
        new("src/Testing/Wolverine.EfCore.FSharpTests/Wolverine.EfCore.FSharpTests.csproj", "fsharp.yml")
            { Watches = ["src/Testing/Wolverine.EfCore.FSharp"], Postgres = ServerUse.OwnDatabase },
        new("src/Testing/Wolverine.Marten.FSharpTests/Wolverine.Marten.FSharpTests.csproj", "fsharp.yml")
            { Watches = ["src/Testing/Wolverine.Marten.FSharp"], Postgres = ServerUse.OwnDatabase },
        new("src/Testing/Wolverine.MartenAggregate.FSharpTests/Wolverine.MartenAggregate.FSharpTests.csproj", "fsharp.yml")
            { Watches = ["src/Testing/Wolverine.MartenAggregate.FSharp"], Postgres = ServerUse.OwnDatabase },
        new("src/Testing/Wolverine.Cosmos.FSharpTests/Wolverine.Cosmos.FSharpTests.csproj", "fsharp.yml")
            { Watches = ["src/Testing/Wolverine.Cosmos.FSharp"] },
        new("src/Testing/Wolverine.RavenDb.FSharpTests/Wolverine.RavenDb.FSharpTests.csproj", "fsharp.yml")
            { Watches = ["src/Testing/Wolverine.RavenDb.FSharp"] },
        new("src/Testing/Wolverine.Behavioural.FSharpTests/Wolverine.Behavioural.FSharpTests.csproj", "fsharp.yml")
            { Watches = ["src/Testing/Wolverine.Behavioural.FSharp"] },
    ];

    /// <summary>
    /// The test projects in wolverine.slnx the gate deliberately leaves out, each with its reason. The
    /// gate is the CI workflows' set: a project no workflow runs is listed here rather than added, so
    /// the gate never goes red on a suite CI has never held to green.
    /// </summary>
    static readonly Dictionary<string, string> NotGated = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SlowTests"] = "wall-clock bound by design; slow-tests.yml runs it by hand (CISlowTests), not on a push",
        ["ChaosTesting"] = "a soak, in no workflow",
        ["PostgresqlTests.LeaderElection"] = "in no workflow",
        ["SqlServerTests.LeaderElection"] = "in no workflow",
        ["MySqlTests.LeaderElection"] = "in no workflow",
        ["OracleTests.LeaderElection"] = "in no workflow",
        ["Wolverine.HealthChecks.Tests"] = "in no workflow",
        ["BackPressureTests"] = "in no workflow",
        ["MetricsTests"] = "in no workflow",
        ["PolicyTests"] = "only the Test target runs it, and no workflow runs Test",
        ["DiagnosticsTests"] = "a sample's tests, in no workflow",
        ["BankingService.Tests"] = "a sample's tests; only the Full target runs it, and no workflow runs Full",
    };

    /// <summary>
    /// The gates that are not test hosts, which <see cref="LocalGate"/> runs in this order, as the ordinary
    /// targets they are: the first three beside the suites' tail once every unit has started
    /// (build/LocalGateExtras.cs), the codegen pair after every suite. CICodegenTest wipes ConsoleApp's generated tree and
    /// CICodegenDrift regenerates every committed tree, so drift goes last and leaves the tree as the
    /// source says it should be.
    /// <para>
    /// Inputs are the project directories (path prefixes) each one builds: under --affected an extra runs only
    /// when the change reaches one of them (build/AffectedGate.cs).
    /// </para>
    /// </summary>
    static readonly (string Target, string Workflow, string[] Inputs)[] GateExtras =
    [
        ("CICommandLineSmoke", "command-line.yml", ["src/Testing/CommandLineQuickstart/"]),
        ("CIAotSmoke", "tests.yml", ["src/Testing/Wolverine.AotSmoke", "src/Testing/Wolverine.AI.AotSmoke/"]),
        ("BobcatSamples", "bobcat-samples.yml", ["src/Samples/Bobcat/"]),
        ("CICodegenTest", "command-line.yml", ["src/Testing/ConsoleApp/"]),
        ("CICodegenDrift", "command-line.yml", CodegenDriftProjects.Select(x => x + "/").ToArray()),
    ];

    /// <summary>
    /// The whole gate: <see cref="LocalGateSuites"/>, then the extras. Every one runs even when an
    /// earlier one is red, and Nuke's summary names each with its verdict and duration.
    /// </summary>
    Target LocalGate => _ => _
        .Description("GH-5125: every CI suite on this box through Bobcat's Gate, then the AOT, samples, command-line and codegen gates")
        .DependsOn(LocalGateSuites, CICommandLineSmoke, CIAotSmoke, BobcatSamples, CICodegenTest, CICodegenDrift);

    /// <summary>
    /// The supervised suites alone: build once, then every suite as a unit of one Bobcat gate.
    /// </summary>
    Target LocalGateSuites => _ => _
        .Description("GH-5125: every CI test suite on this box through Bobcat's Gate -- build once, longest first, tracks per Docker service")
        .ProceedAfterFailure()
        .Before(CICommandLineSmoke, CIAotSmoke, BobcatSamples, CICodegenTest, CICodegenDrift)
        .Executes(async () =>
        {
            verifyLocalGateCoverage();

            var suites = selectGateSuites();
            if (suites.Length == 0) return;

            // Shared by every worktree and read under --affected and --gate-only too, so units start longest first;
            // units with no recorded run are seeded from build/gate-durations.seed.json (build/LocalGateDurations.cs)
            await runGateSuites(suites, new GateRun(nameof(LocalGateSuites), GateLedgerJob, gateDurationsPath(), SeedDurations: true));
        });

    /// <summary>
    /// How one run of <see cref="runGateSuites"/> differs from LocalGate's: its name in the log and the ledger, where its
    /// unit durations live, whether units with no recorded run are seeded from build/gate-durations.seed.json, and the
    /// test filter of each suite (null: the whole suite). <see cref="LocalGateSuites"/> runs every suite whole;
    /// <see cref="ActorGate"/> (build/ActorGate.cs) runs the actor slices of a few.
    /// </summary>
    sealed record GateRun(string Name, string LedgerJob, AbsolutePath DurationsPath, bool SeedDurations,
        Func<GateSuite, Func<WorkerTest, bool>> FilterFor = null);

    /// <summary>
    /// Build once, then every suite as a unit of one Bobcat gate: the body of <see cref="LocalGateSuites"/>, shared with
    /// <see cref="ActorGate"/> so a slice of the gate is run by exactly the same machinery.
    /// </summary>
    async Task runGateSuites(GateSuite[] suites, GateRun run)
    {
        var clock = Stopwatch.StartNew();

        // GH-6938: the opt-in tests named by --gate-with or --gate-only bring their services; the rest are filtered out
        suites = suites.Select(withOptedInServices).ToArray();
        Func<WorkerTest, bool> filterFor(GateSuite suite) => combineFilters(run.FilterFor?.Invoke(suite), optInFilter(suite));

        var gate = new GateDeclaration
        {
            Frameworks = FrameworkSelection.Parse(Framework),
            Configuration = Configuration,
            SkipBuild = true, // built below, overlapped with the containers' start
            DurationsPath = run.DurationsPath,
            Log = message => Log.Information("{Message}", message)
        };
        gate.WorkerBudget = GateWorkers ?? defaultGateWorkers;

        // GH-5545: SQL Server can be recreated mid-gate only when no two units use it at once. See gateHealsSqlServer.
        var healSqlServer = gateHealsSqlServer(suites.Select(s => (s.Name, s.SqlServer)).ToArray(), out var whyNotSqlServer);
        if (!healSqlServer && whyNotSqlServer is not null)
            Log.Information("GH-5545: SQL Server is not recreated mid-gate if it degrades: {Reason}", whyNotSqlServer);

        string[] tracksOf(GateSuite suite)
        {
            var tracks = suite.Tracks().ToList();

            // The one suite on SQL Server holds its track, so the heal is the track's
            if (healSqlServer && suite.SqlServer != ServerUse.None && !tracks.Contains("sqlserver")) tracks.Add("sqlserver");
            return tracks.ToArray();
        }

        foreach (var track in suites.SelectMany(tracksOf).Distinct(StringComparer.OrdinalIgnoreCase))
            gate.Tracks.Add(new Track(track));

        // GH-6983: where the suites' run guards say they are waiting, printed as it arrives
        await using var runGuardLog = RunGuardLog.Start(RootDirectory / "artifacts" / "local-gate", run.Name);

        // GH-5958: filled once the units are known, read as each unit starts
        var laneServers = new Dictionary<string, GateLaneServer[]>(StringComparer.OrdinalIgnoreCase);

        // The extras that start beside the suites' tail once every unit has started (build/LocalGateExtras.cs)
        var extrasBeside = extrasBesideTheSuites(healSqlServer);
        var startedUnits = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var unitCount = int.MaxValue;
        var extrasStarted = 0;

        foreach (var suite in suites)
        {
            var tracks = tracksOf(suite);
            var project = gate.Project(RootDirectory / suite.Path, suite.Workers)
                .Targeting(suite.Frameworks ?? gateFrameworksOf(suite))
                .Supervise((unit, supervisor) =>
                {
                    configureSupervisor(supervisor, suite.Name, unit.Framework, filterFor(suite),
                        message => Log.Information("  [{Unit}] {Message}", unit.Name, message));

                    // GH-5545: Bobcat's degradation signal reads each test against its known duration, and a box
                    // has none unless it fetched CI's. The gate's own last clean run is the next best thing.
                    supervisor.KnownTestDurations ??= gateKnownDurations(suite.Name, unit.Framework);

                    // The gate wired its heal for a unit on a healable track; check the service's probes first.
                    confirmBeforeHealing(supervisor, unit.Name, healedServicesOf(gate, tracks));

                    // Called as each unit starts: once the last one has, the extras that can start beside the tail do
                    if (startedUnits.TryAdd(unit.Name, true) && startedUnits.Count >= unitCount &&
                        Interlocked.Exchange(ref extrasStarted, 1) == 0)
                    {
                        startExtrasBesideTheSuites(extrasBeside);
                    }
                })
                // Provisioned when the unit starts rather than before the gate: a database is the
                // unit's alone, and recreating it is only safe once the unit is the one running.
                .LaunchingWith(unit =>
                {
                    // GH-5958: each lane's workers are told where its own brokers are
                    Func<WorkerLaunchContext, IReadOnlyDictionary<string, string>> brokersFor = null;
                    if (suite.LaneBrokers.Count > 0)
                    {
                        // "NAME" gets the lane server's connection string, "NAME:part" that part of its address
                        var brokers = suite.LaneBrokers
                            .SelectMany(pair => pair.Value.Select(variable => variable.Split(':', 2)).Select(split =>
                                (Variable: split[0], Part: split.Length > 1 ? split[1] : null,
                                    Servers: laneServers[laneServerKey(unit.Name, pair.Key)])))
                            .ToArray();
                        brokersFor = context => brokers.ToDictionary(b => b.Variable,
                            b => b.Servers[context.Lane].AddressFor(b.Part));
                    }

                    // GH-6983: a run guard's waiting and finished lines reach the gate's log (build/RunGuardLog.cs)
                    return workerFactoryFor(unit.Executable, gateConnectionStrings(suite, unit, laneServers),
                        runGuardLog.EnvironmentFor(suite.Environment), brokersFor);
                });

            if (tracks.Length > 0) project.On(tracks);
        }

        var units = gate.Units();
        unitCount = units.Count;
        if (run.SeedDurations) seedGateDurations(gate.DurationsPath, units);
        var services = suites.SelectMany(s => s.ComposeServices()).Distinct().OrderBy(x => x).ToArray();

        Log.Information("=== {Gate}: {Units} unit(s) from {Suites} suite(s), {Services} ===",
            run.Name, units.Count, suites.Length, services.Length == 0 ? "no docker services" : string.Join(" ", services));

        // GH-5532: the gate owns its services for the run, so SQL Server and the ASB emulator pairs
        // start fresh after the build and before any unit provisions a database or lane on them.
        // Keyed on the compose services, not the tracks: SqlServerTests' lanes hold no sqlserver track.
        var fresh = FreshServices.Select(f => f.Requested).Intersect(services).ToArray();
        var rest = services.Except(fresh).ToArray();

        if (rest.Length > 0) LaunchDockerServices(rest);

        // GH-5958: started before the build and awaited after it, as the compose services are
        var suitesByName = suites.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, servers) in startLaneServers(units.SelectMany(u =>
                 {
                     var suite = suitesByName[u.Project.Name];
                     var kinds = suite.LaneBrokers.Keys.ToList();
                     if (suite.Postgres == ServerUse.LaneServers) kinds.Add(PostgresLaneServer);
                     return kinds.Select(kind => (u.Name, u.Workers, kind));
                 })))
        {
            laneServers[key] = servers;
        }

        if (!GateSkipBuild) buildGateUnits(units);

        // Taken after the build and before the emulators are started fresh, and held until every unit is done: one
        // Azure Service Bus run on this box at a time (build/AzureServiceBusLock.cs)
        using var asbLock = services.Contains("asb-emulator") ? acquireAzureServiceBusLock() : null;

        if (fresh.Length > 0) StartServicesFresh(fresh);
        if (rest.Length > 0) AwaitDockerServices(rest);

        // GH-5545: the tracks of a service this gate started fresh may recreate it when a unit degrades on it
        healGateTracks(gate, suites, healSqlServer);

        awaitLaneServers(laneServers);

        var cleanBefore = cleanFSharpFixtures();
        GateResults results;
        try
        {
            results = await gate.Run();
        }
        finally
        {
            removeLaneServers();
        }

        restoreFSharpFixtures(cleanBefore);

        foreach (var unit in results.Units.Where(u => u.Results is not null))
        {
            recordLedger(unit.Unit.Project.Name, unit.Unit.Framework, unit.Results, run.LedgerJob);
            recordGateDurations(unit.Unit.Project.Name, unit.Unit.Framework, unit.Results);
        }

        clock.Stop();
        Console.WriteLine();
        Console.WriteLine($"{run.Name}: {humanize(clock.Elapsed)} wall clock with the build; suites {humanize(results.Duration)} " +
                          $"({humanize(results.SequentialDuration)} one after the other) on {results.WorkerBudget} worker(s), " +
                          $"exit code {results.ExitCode}");

        if (results.ExitCode != 0)
            throw new InvalidOperationException(
                $"{run.Name} is red: exit code {results.ExitCode}. The report above names every unit.");
    }

    /// <summary>GH-6938. The suite with the services of its opted-in tests added, holding their tracks (build/GateOptIn.cs)</summary>
    GateSuite withOptedInServices(GateSuite suite)
    {
        var services = GateOptIn.ServicesOf(suite.OptInTests, GateWith, GateOnly);
        return services.Length == 0 ? suite : suite with { Services = suite.Services.Concat(services).Distinct().ToArray() };
    }

    /// <summary>GH-6938. Leaves out the suite's opt-in tests that were not asked for; null when there are none</summary>
    Func<WorkerTest, bool> optInFilter(GateSuite suite) => GateOptIn.FilterFor(suite.OptInTests, GateWith, GateOnly);

    static Func<WorkerTest, bool> combineFilters(Func<WorkerTest, bool> one, Func<WorkerTest, bool> other)
        => one is null ? other : other is null ? one : test => one(test) && other(test);

    /// <summary>
    /// The suites this run of the gate covers: --gate-only and --gate-with, then --affected. Empty only when
    /// --affected finds that no suite is reachable.
    /// </summary>
    GateSuite[] selectGateSuites()
    {
        static bool named(GateSuite suite, string[] names) =>
            names is { Length: > 0 } && names.Any(x => suite.Name.Contains(x, StringComparison.OrdinalIgnoreCase));

        // --gate-only picks by name, opt-in suites included. Otherwise every suite runs except the opt-in
        // ones, unless --gate-with names them.
        var suites = GateSuites
            .Where(s => GateOnly is { Length: > 0 } ? named(s, GateOnly) : !s.OptIn || named(s, GateWith))
            .ToArray();
        if (suites.Length == 0)
            throw new InvalidOperationException($"--gate-only {string.Join(" ", GateOnly)} matched no suite.");

        if (GateWith is { Length: > 0 } && !GateSuites.Any(s => s.OptIn && named(s, GateWith)))
            throw new InvalidOperationException($"--gate-with {string.Join(" ", GateWith)} matched no opt-in suite.");

        // --affected narrows whatever the options above chose to what the change can reach (build/AffectedGate.cs)
        if (Affected)
        {
            suites = selectAffectedSuites(suites);
            if (suites.Length == 0)
            {
                Log.Information("--affected: no suite is affected, so no suite runs");
                return [];
            }
        }

        foreach (var skipped in GateSuites.Where(s => s.OptIn).Except(suites))
            Log.Information("Skipped {Suite}: an opt-in suite. Add --gate-with {Suite} to run it with the gate.",
                skipped.Name, skipped.Name);

        return suites;
    }

    /// <summary>
    /// What LocalGate would run with the same options, without building or running anything: the suites, then
    /// the extras. Meant for --affected, to see what a change reaches before paying for it.
    /// </summary>
    Target LocalGatePlan => _ => _
        .Description("Prints the suites and extras LocalGate would run with the same options (--affected, --gate-only, --gate-with), running nothing")
        .Executes(() =>
        {
            var suites = selectGateSuites();
            var extras = GateExtras.Where(x => gateExtraSelected(x.Target)).ToArray();

            Console.WriteLine();
            Console.WriteLine($"LocalGate would run {suites.Length} of {GateSuites.Length} suite(s):");
            foreach (var suite in suites) Console.WriteLine($"  {suite.Name,-50} {suite.CITargets}");
            Console.WriteLine($"and {extras.Length} of {GateExtras.Length} extra(s):");
            foreach (var extra in extras) Console.WriteLine($"  {extra.Target,-50} {extra.Workflow}");

            if (suites.Length == 0) return;

            // The order the gate offers its units to the worker budget, from the durations it would read (seed included)
            var planned = new GateDeclaration { Frameworks = FrameworkSelection.Parse(Framework), Configuration = Configuration };
            foreach (var suite in suites)
                planned.Project(RootDirectory / suite.Path, suite.Workers).Targeting(suite.Frameworks ?? gateFrameworksOf(suite));

            var budget = GateWorkers ?? defaultGateWorkers;
            Console.WriteLine($"in this order, on {budget} worker(s) (predicted wall clock x workers, from {gateDurationsPath()}):");
            foreach (var (unit, predicted) in predictedGateOrder(planned.Units(), budget))
            {
                var prediction = predicted is { } p ? humanize(p) : "unknown, so first";
                Console.WriteLine($"  {unit.Name,-50} {prediction,-18} x{unit.Workers}");
            }
        });

    Target VerifyLocalGateCoverage => _ => _
        .Description("Fails when a test project in wolverine.slnx is neither a LocalGate suite nor in NotGated. GH-5125.")
        .Executes(verifyLocalGateCoverage);

    Target LocalGateManifest => _ => _
        .Description("Writes build/gates.json, LocalGate's suites and extras, from the table in build/LocalGate.cs. GH-5125.")
        .Executes(() =>
        {
            File.WriteAllText(GateManifestPath, gateManifestJson());
            Log.Information("Wrote {Path}", GateManifestPath);
        });

    static AbsolutePath GateManifestPath => RootDirectory / "build" / "gates.json";

    /// <summary>
    /// The frameworks a suite's project declares: its own TargetFramework(s), or the repository's
    /// net10.0;net11.0 from Directory.Build.props when it declares none, which the gate's project-file
    /// reader cannot see.
    /// </summary>
    static string[] gateFrameworksOf(GateSuite suite)
    {
        var declared = declaredFrameworks(RootDirectory / suite.Path);
        if (declared.Count > 0) return declared.ToArray();

        return TargetFrameworks.Declared(RootDirectory / "Directory.Build.props").ToArray() is { Length: > 0 } inherited
            ? inherited
            : throw new InvalidOperationException("Could not read <TargetFrameworks> from Directory.Build.props.");
    }

    /// <summary>
    /// One `dotnet build` per framework, over a generated solution of the test projects that run on it.
    /// Their references build on whatever framework each negotiates, exactly as in any other build.
    /// </summary>
    void buildGateUnits(IReadOnlyList<GateUnit> units)
    {
        var directory = RootDirectory / "artifacts" / "local-gate";
        directory.CreateDirectory();

        foreach (var group in units.GroupBy(u => u.Framework).OrderByDescending(g => g.Key, StringComparer.Ordinal))
        {
            var filter = directory / $"gate.{group.Key}.slnx";
            var projects = group
                .Select(u => Path.GetRelativePath(RootDirectory, u.Project.Path).Replace('\\', '/'))
                .Distinct()
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();

            // A solution of its own rather than a filter over wolverine.slnx: that marks its net10.0-only
            // projects <Build Project="false" /> (Compile builds it pinned to one framework), and a filter
            // inherits the mark.
            File.WriteAllText(filter, "<Solution>\n" + string.Concat(projects.Select(p =>
                $"  <Project Path=\"{Path.GetRelativePath(directory, RootDirectory / p).Replace('\\', '/')}\" />\n")) + "</Solution>\n");

            Log.Information("=== LocalGate: building {Count} test project(s) for {Framework} ===", projects.Length, group.Key);
            DotNetBuild(s => s
                .SetProjectFile(filter)
                .SetConfiguration(Configuration)
                .SetFramework(group.Key)
                // Without this, a project the solution does not list (Wolverine itself, every library)
                // builds with Configuration unset, that is Debug, and its Debug assembly is what the
                // Release test host copies.
                .SetProperty("ShouldUnsetParentConfigurationAndPlatform", "false")
                // And the test projects find xunit.runner.json at $(SolutionDir), the repository root.
                .SetProperty("SolutionDir", RootDirectory.ToString().TrimEnd('/') + "/")
                .SetProcessEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1"));
        }
    }

    /// <summary>
    /// The connection strings a unit's workers get. A database of its own for each server the suite
    /// uses that way (recreated now, as the unit starts); SqlServerTests' lanes; nothing for Shared,
    /// which is the default database Servers.cs falls back to.
    /// </summary>
    WorkerConnectionStrings gateConnectionStrings(GateSuite suite, GateUnit unit,
        IReadOnlyDictionary<string, GateLaneServer[]> laneServers)
    {
        var connectionStrings = new WorkerConnectionStrings();
        var database = gateDatabaseName(suite);

        if (suite.Postgres == ServerUse.OwnDatabase)
        {
            recreatePostgresDatabase(database);
            var connectionString = new Npgsql.NpgsqlConnectionStringBuilder(PostgresConnectionString) { Database = database }
                .ConnectionString;
            connectionStrings.Add("postgres", connectionString);
        }

        if (suite.SqlServer == ServerUse.OwnDatabase)
        {
            recreateSqlServerDatabase(database);
            var connectionString = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SqlServerConnectionString)
            {
                InitialCatalog = database,
                MultipleActiveResultSets = true
            }.ConnectionString;
            connectionStrings.Add("sqlserver", connectionString);
        }

        if (suite.Postgres == ServerUse.DatabasePerLane)
        {
            var databases = Enumerable.Range(0, unit.Workers).Select(lane => laneDatabaseName(database, lane)).ToArray();
            foreach (var laneDatabase in databases) recreatePostgresDatabase(laneDatabase);
            connectionStrings.Add("postgres", context =>
                new Npgsql.NpgsqlConnectionStringBuilder(PostgresConnectionString) { Database = databases[context.Lane] }
                    .ConnectionString);
        }

        if (suite.SqlServer == ServerUse.DatabasePerLane)
        {
            var databases = Enumerable.Range(0, unit.Workers).Select(lane => laneDatabaseName(database, lane)).ToArray();
            foreach (var laneDatabase in databases) recreateSqlServerDatabase(laneDatabase);
            connectionStrings.Add("sqlserver", context =>
                new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SqlServerConnectionString)
                {
                    InitialCatalog = databases[context.Lane],
                    MultipleActiveResultSets = true
                }.ConnectionString);
        }

        if (suite.Postgres == ServerUse.LaneServers)
        {
            var servers = laneServers[laneServerKey(unit.Name, PostgresLaneServer)];
            connectionStrings.Add("postgres", context => servers[context.Lane].ConnectionString);
        }

        if (suite.SqlServer == ServerUse.Lanes)
        {
            ensureSqlServerLaneDatabases(unit.Workers);
            connectionStrings.Add("sqlserver", context => sqlServerLaneConnectionString(context.Lane));
        }

        foreach (var (name, forLane) in suite.LaneConnectionStrings)
        {
            connectionStrings.Add(name, context => forLane(context.Lane));
        }

        return connectionStrings.Names.Count > 0 ? connectionStrings : null;
    }

    static string laneDatabaseName(string database, int lane) => $"{database}_w{lane}";

    static string gateDatabaseName(GateSuite suite)
        => "wolverine_gate_" + new string(suite.Name.ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>
    /// The Azure Service Bus emulator pair for a lane: asb-emulator (5673, management 5300) for lane 0, which is also
    /// where retries and isolated tests run, and asb-emulator-2 (5674, management 5301) for lane 1. The same strings
    /// as Servers' defaults.
    /// </summary>
    static string azureServiceBusEmulatorForLane(int lane, bool management)
    {
        var port = (lane, management) switch
        {
            (0, false) => 5673,
            (0, true) => 5300,
            (1, false) => 5674,
            (1, true) => 5301,
            _ => throw new ArgumentOutOfRangeException(nameof(lane), lane,
                "There are two Azure Service Bus emulator pairs in docker-compose.yml, so two lanes at most")
        };

        return $"Endpoint=sb://localhost:{port};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
    }

    void recreatePostgresDatabase(string database)
    {
        using var conn = new Npgsql.NpgsqlConnection(PostgresConnectionString + ";Pooling=false");
        conn.Open();

        using var command = conn.CreateCommand();
        // Identifiers, not values: generated from the project name above, never user input.
        command.CommandText = $"DROP DATABASE IF EXISTS {database} WITH (FORCE)";
        command.ExecuteNonQuery();
        command.CommandText = $"CREATE DATABASE {database}";
        command.ExecuteNonQuery();
    }

    void recreateSqlServerDatabase(string database)
    {
        using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlServerConnectionString);
        conn.Open();

        using var command = conn.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText =
            $"if DB_ID('{database}') is not null begin ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}] end; " +
            $"CREATE DATABASE [{database}]";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The F# compile-gate suites regenerate their fixtures' committed *Generated.fs as they run, as they do
    /// in fsharp.yml's throwaway checkout. Here the checkout is yours, so a fixture that was clean before
    /// the gate is put back after it; one you had already changed is left alone.
    /// </summary>
    static string[] cleanFSharpFixtures()
    {
        var fixtures = Directory.GetDirectories(RootDirectory / "src" / "Testing", "*.FSharpFixture")
            // Generated.fs, and ReadYourWritesGenerated.fs beside it in the Http fixture (GH-5401)
            .SelectMany(d => Directory.GetFiles(d, "*Generated.fs"))
            .Select(f => Path.GetRelativePath(RootDirectory, f).Replace('\\', '/'))
            .ToArray();
        if (fixtures.Length == 0) return [];

        var status = ProcessTasks.StartProcess("git", "status --porcelain -- " + string.Join(" ", fixtures),
            workingDirectory: RootDirectory, logOutput: false);
        status.AssertZeroExitCode();
        var dirty = status.Output.Select(x => x.Text.Length > 3 ? x.Text[3..].Trim() : "").ToHashSet();
        return fixtures.Where(f => !dirty.Contains(f)).ToArray();
    }

    static void restoreFSharpFixtures(string[] cleanBefore)
    {
        if (cleanBefore.Length == 0) return;

        var status = ProcessTasks.StartProcess("git", "status --porcelain -- " + string.Join(" ", cleanBefore),
            workingDirectory: RootDirectory, logOutput: false);
        status.AssertZeroExitCode();
        var rewritten = status.Output.Select(x => x.Text.Length > 3 ? x.Text[3..].Trim() : "")
            .Where(f => f.Length > 0).ToArray();
        if (rewritten.Length == 0) return;

        Log.Information("Putting back the F# fixture(s) the F# suites regenerated: {Files}", string.Join(", ", rewritten));
        ProcessTasks.StartProcess("git", "checkout -- " + string.Join(" ", rewritten), workingDirectory: RootDirectory)
            .AssertZeroExitCode();
    }

    // GH-7069. Bobcat 1.6's UngatedProjects check (bobcat#989, bobcat#992 item 3) over the whole table: every test
    // project in wolverine.slnx is a suite of the gate or is left out of it with a reason. Bobcat reads which projects
    // are test projects from the project files alone (a direct xunit.v3 reference, among others), and a project that
    // sets IsTestingPlatformApplication false, as Wolverine.ComplianceTests does, is not one
    static GateDeclaration fullGateDeclaration()
    {
        var gate = new GateDeclaration
        {
            Solution = RootDirectory / "wolverine.slnx",
            TestProjectsIn = RootDirectory / "wolverine.slnx",
            UngatedProjects = GateCheck.Fail
        };

        foreach (var suite in GateSuites.Where(s => File.Exists(RootDirectory / s.Path)))
            gate.Project(RootDirectory / suite.Path, suite.Workers);

        foreach (var (project, reason) in NotGated) gate.NotGated(project, reason);

        return gate;
    }

    void verifyLocalGateCoverage()
    {
        var coverage = GateCoverage.Check(fullGateDeclaration(), RootDirectory / "wolverine.slnx");
        if (coverage.TestProjects.Count == 0)
            throw new InvalidOperationException("Found no test project in wolverine.slnx. That is a broken guard, not a clean one.");

        var stale = GateSuites.Where(s => !File.Exists(RootDirectory / s.Path)).Select(s => s.Path).ToArray();

        if (coverage.Failure is { } failure || stale.Length > 0)
        {
            throw new InvalidOperationException(
                (coverage.Failure is not null
                    ? $"{coverage.Failure} Add each to LocalGate's GateSuites (build/LocalGate.cs) with the services its CI " +
                      "target starts, or to NotGated with the reason it runs in no workflow. "
                    : "") +
                (stale.Length > 0 ? $"GateSuites names project file(s) that do not exist: {string.Join(", ", stale)}." : ""));
        }

        if (!File.Exists(GateManifestPath) || File.ReadAllText(GateManifestPath) != gateManifestJson())
        {
            throw new InvalidOperationException(
                $"{GateManifestPath} is out of date with build/LocalGate.cs. Run `./build.sh LocalGateManifest` and commit it.");
        }

        Log.Information("LocalGate covers {Gated} of {Total} test project(s) in wolverine.slnx; {NotGated} are in no workflow",
            coverage.Gated.Count, coverage.TestProjects.Count, coverage.NotGated.Count);
    }

    static string gateManifestJson()
    {
        var manifest = new
        {
            description = "Generated by ./build.sh LocalGateManifest from build/LocalGate.cs (GH-5125). Do not edit.",
            command = "./build.sh LocalGate",
            configuration = "Release",
            suites = GateSuites.Select(s => new
            {
                name = s.Name,
                path = s.Path,
                ciTargets = s.CITargets,
                workers = s.Workers,
                optIn = s.OptIn ? true : (bool?)null,
                joinsWhenChanged = s.JoinsWhenChanged.Length > 0 ? s.JoinsWhenChanged : null,
                watches = s.Watches.Length > 0 ? s.Watches : null,
                frameworks = s.Frameworks,
                postgres = s.Postgres == ServerUse.None ? null : s.Postgres.ToString(),
                sqlServer = s.SqlServer == ServerUse.None ? null : s.SqlServer.ToString(),
                services = s.ComposeServices().ToArray(),
                tracks = s.Tracks().ToArray()
            }),
            extras = GateExtras.Select(x => new { target = x.Target, workflow = x.Workflow, inputs = x.Inputs }),
            notGated = NotGated.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value)
        };

        return JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        }) + "\n";
    }

    static string humanize(TimeSpan duration)
        => duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}h{duration.Minutes:00}m"
            : duration.TotalMinutes >= 1 ? $"{(int)duration.TotalMinutes}m{duration.Seconds:00}s"
            : $"{duration.TotalSeconds:0}s";
}
