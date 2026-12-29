using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nuke.Common.Tooling;
using Serilog;

// GH-5958. A database SERVER of its own for each lane of a LocalGate unit, started by the gate for the run and
// removed after it.
//
// Why a server and not a database: MartenTests, PostgresqlTests, PersistenceTests and the EF suites create
// sibling databases beside their own under fixed, server-wide names (tenant1-4, db1-3, players, things,
// database1-4, ...), and several of them share those names, so they held the one `postgresql` track and ran
// one after another for ~100 minutes at the end of every full gate. Renaming every sibling per lane would touch
// ~40 call sites and every assertion that reads a database name back out of an agent URI. A server per lane makes
// every one of those names the lane's own with no test change at all, and a Postgres container costs a couple of
// seconds and a few hundred MB.
//
// Bobcat launches discovery, isolated and recycled workers as lane 0 and never while the pool is running
// (WorkerLaunchContext), so lane 0's server is never shared by two processes at once.
//
// GH-5958, broker lanes: the same for a broker a suite reaches through an address its workers are told
// (GateSuite.LaneBrokers). The Pub/Sub emulator: each lane's topics and subscriptions are on its own emulator, so
// the suite's fixed names ("orders", "sr", "colors", ...) cannot cross lanes.
//
// GH-7076, RabbitMQ: a broker per lane for Wolverine.RabbitMQ.Tests, which uses literal queue and exchange names
// (`incoming`, `one`, `two`, ...), purges and deletes them, kills connections by client name and adds virtual hosts
// and users through the management API. A virtual host per lane on one broker was measured and broke 43 tests
// (GH-7065); a broker per lane changed none.
//
// GH-7065, the other transports over five minutes: Kafka, Pulsar, NATS and LocalStack (Amazon SQS) get a broker per
// lane the same way, each about two thirds faster on three lanes (TRANSPORT-LANES-RESEARCH-2026-12-28.md). Kafka,
// Pulsar and LocalStack hand clients back their own advertised address (Kafka's metadata, Pulsar's lookup,
// LocalStack's queue URLs), so for those the gate picks the host port first and serves the broker on it inside the
// container too; the rest are published on a port Docker picks.
//
// The containers are this run's alone: named after the compose project, the unit and the lane, published on a
// free port (so two worktrees' gates never collide on a port), recreated empty at the start of the run and removed
// at the end of it, red or green.
partial class Build
{
    /// <summary>The image docker-compose.yml's postgresql service runs, so a lane server is the same Postgres.</summary>
    const string LaneServerPostgresImage = "postgres:17";

    /// <summary>The image docker-compose.yml's gcp-pubsub service runs.</summary>
    const string LaneServerPubsubImage = "gcr.io/google.com/cloudsdktool/google-cloud-cli:emulators";

    /// <summary>The image docker-compose.yml's rabbitmq service runs, management plugin included.</summary>
    const string LaneServerRabbitMqImage = "rabbitmq:4-management";

    /// <summary>The image docker-compose.yml's kafka service runs: a single KRaft node.</summary>
    const string LaneServerKafkaImage = "confluentinc/confluent-local:8.0.6";

    /// <summary>The image docker-compose.yml's pulsar service and PulsarContainerFixture run.</summary>
    const string LaneServerPulsarImage = "apachepulsar/pulsar:4.2.4";

    /// <summary>The image docker-compose.yml's nats service and NatsContainerFixture run.</summary>
    const string LaneServerNatsImage = "nats:2.14.7";

    /// <summary>The image docker-compose.yml's localstack service runs.</summary>
    const string LaneServerLocalStackImage = "localstack/localstack:4";

    /// <summary>The kinds of lane server the gate can start.</summary>
    const string PostgresLaneServer = "postgres";
    const string PubsubLaneServer = "pubsub";
    const string RabbitMqLaneServer = "rabbitmq";
    const string KafkaLaneServer = "kafka";
    const string PulsarLaneServer = "pulsar";
    const string NatsLaneServer = "nats";
    const string LocalStackLaneServer = "localstack";

    /// <summary>
    /// The address part a <see cref="GateSuite.LaneBrokers"/> variable written <c>NAME:management</c> gets, where a
    /// bare <c>NAME</c> gets the broker's own address: a RabbitMQ lane broker's management API, or a Pulsar lane
    /// broker's web service (its admin API).
    /// </summary>
    const string ManagementAddressPart = "management";

    /// <summary>One lane's server: the container, and the whole connection string its workers get.</summary>
    sealed record GateLaneServer(string Kind, string Container, int Lane)
    {
        public int Port { get; set; }

        /// <summary>
        /// A RabbitMQ lane broker's management API port, or a Pulsar lane broker's web service port. Unused by the
        /// other kinds.
        /// </summary>
        public int ManagementPort { get; set; }

        /// <summary>
        /// What a lane's worker is told for one part of the server's address: the connection string, or a part
        /// named after a colon in the variable (<see cref="ManagementAddressPart"/>).
        /// </summary>
        public string AddressFor(string part) => part switch
        {
            null or "" => ConnectionString,
            ManagementAddressPart when Kind == RabbitMqLaneServer => $"localhost:{ManagementPort}",

            // WOLVERINE_PULSAR_HTTP's form, as PulsarContainerFixture reads it
            ManagementAddressPart when Kind == PulsarLaneServer => $"http://localhost:{ManagementPort}",
            _ => throw new ArgumentOutOfRangeException(nameof(part), part, $"A {Kind} lane server has no '{part}' address.")
        };

        public string ConnectionString => Kind switch
        {
            // As the compose default, but on the lane server's port. Database=postgres, so Servers.PostgresDatabaseName
            // and every assertion built on it read exactly what they read against the compose server.
            PostgresLaneServer => $"Host=localhost;Port={Port};Database=postgres;Username=postgres;password=postgres",

            // PUBSUB_EMULATOR_HOST's form
            PubsubLaneServer => $"localhost:{Port}",

            // The AMQP listener, as Wolverine.RabbitMQ.Tests' RabbitTesting.LanePort reads it
            RabbitMqLaneServer => $"localhost:{Port}",

            // The bootstrap address, as Wolverine.Kafka.Tests' KafkaContainerFixture reads it
            KafkaLaneServer => $"localhost:{Port}",

            // WOLVERINE_PULSAR's form, as PulsarContainerFixture reads it
            PulsarLaneServer => $"pulsar://localhost:{Port}",

            // NATS_URL's form, as Wolverine.Nats.Tests' NatsTestHelpers reads it
            NatsLaneServer => $"nats://localhost:{Port}",

            // The service URL, as Wolverine.AmazonSqs.Tests' LocalStackLane reads it
            LocalStackLaneServer => $"http://localhost:{Port}",
            _ => throw new ArgumentOutOfRangeException(nameof(Kind), Kind, null)
        };
    }

    /// <summary>
    /// Free host ports for the lane servers that advertise their own address and so must be served on the same port
    /// inside the container as outside it. All are held open until every one is chosen, so no two lanes get the same
    /// port; Docker then binds them a moment later.
    /// </summary>
    static void reserveAdvertisedPorts(IEnumerable<GateLaneServer> servers)
    {
        var listeners = new List<System.Net.Sockets.TcpListener>();
        int next()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            listeners.Add(listener);
            return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }

        try
        {
            foreach (var server in servers)
            {
                switch (server.Kind)
                {
                    case KafkaLaneServer or LocalStackLaneServer:
                        server.Port = next();
                        break;

                    case PulsarLaneServer:
                        server.Port = next();
                        server.ManagementPort = next();
                        break;
                }
            }
        }
        finally
        {
            foreach (var listener in listeners) listener.Stop();
        }
    }

    /// <summary>The key a unit's lane servers of one kind are filed under.</summary>
    static string laneServerKey(string unit, string kind) => $"{unit}|{kind}";

    /// <summary>
    /// The lane servers of every unit whose suite asks for them, by unit name. Containers are started here and
    /// not awaited: <see cref="awaitLaneServers"/> waits on them after the build, as the compose services are.
    /// </summary>
    Dictionary<string, GateLaneServer[]> startLaneServers(IEnumerable<(string Unit, int Workers, string Kind)> units)
    {
        removeLaneServers(); // a previous run killed before its cleanup

        var servers = new Dictionary<string, GateLaneServer[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (unit, workers, kind) in units)
        {
            servers[laneServerKey(unit, kind)] = Enumerable.Range(0, workers)
                .Select(lane => new GateLaneServer(kind, laneServerContainerName(unit, kind, lane), lane))
                .ToArray();
        }

        var all = servers.Values.SelectMany(x => x).ToArray();
        if (all.Length == 0) return servers;

        Log.Information("GH-5958: starting {Count} lane server(s): {Containers}", all.Length,
            string.Join(" ", all.Select(s => s.Container)));

        reserveAdvertisedPorts(all);

        Parallel.ForEach(all, server =>
        {
            var label = $"--label {LaneServerLabel}={ComposeProjectName}";
            switch (server.Kind)
            {
                case PostgresLaneServer:
                    // max_connections as the compose service has it (#2810). fsync and friends off: a lane server is
                    // thrown away at the end of the run, so durability across a crash buys nothing and costs every
                    // commit a flush.
                    docker($"run -d --name {server.Container} {label} " +
                           "--shm-size 512m -e POSTGRES_USER=postgres -e POSTGRES_PASSWORD=postgres -p 5432 " +
                           $"{LaneServerPostgresImage} postgres -c max_connections=500 -c fsync=off " +
                           "-c synchronous_commit=off -c full_page_writes=off");
                    server.Port = laneServerPort(server.Container, 5432);
                    break;

                case PubsubLaneServer:
                    // As the compose service starts it, less its debug logging
                    docker($"run -d --name {server.Container} {label} -p 8085 {LaneServerPubsubImage} " +
                           "gcloud --quiet beta emulators pubsub start --host-port 0.0.0.0:8085 --project wolverine");
                    server.Port = laneServerPort(server.Container, 8085);
                    break;

                case RabbitMqLaneServer:
                    // As the compose service runs it: guest/guest, the default virtual host, the management plugin.
                    // About 250 MB idle and ready in ~3 s (GH-7065).
                    docker($"run -d --name {server.Container} {label} -p 5672 -p 15672 {LaneServerRabbitMqImage}");
                    server.Port = laneServerPort(server.Container, 5672);
                    server.ManagementPort = laneServerPort(server.Container, 15672);
                    break;

                case KafkaLaneServer:
                    // As the compose service runs it, but advertising the lane's host port to clients: a client
                    // bootstraps on any address and then dials whatever the broker's metadata names. About 0.9 GB
                    // and ready in ~2 s (GH-7065).
                    docker($"run -d --name {server.Container} {label} -p {server.Port}:9092 " +
                           $"-e KAFKA_ADVERTISED_LISTENERS=PLAINTEXT://localhost:29092,PLAINTEXT_HOST://localhost:{server.Port} " +
                           LaneServerKafkaImage);
                    break;

                case PulsarLaneServer:
                    // A standalone broker on the lane's ports inside the container too, because a client's topic
                    // lookup answers with the broker's own service URL. The heap is capped: uncapped, a standalone
                    // Pulsar holds ~2.5 GB idle; capped, ~1.1 GB under the suite's load, every test green (GH-7065).
                    // Fresh state, as the compose service's tmpfs gives it.
                    docker($"run -d --name {server.Container} {label} -p {server.Port}:{server.Port} " +
                           $"-p {server.ManagementPort}:{server.ManagementPort} --tmpfs /pulsar/data " +
                           "-e \"PULSAR_MEM=-Xms256m -Xmx768m -XX:MaxDirectMemorySize=512m\" " +
                           $"-e brokerServicePort={server.Port} -e webServicePort={server.ManagementPort} " +
                           $"-e advertisedAddress=localhost {LaneServerPulsarImage} " +
                           "bash -c \"bin/apply-config-from-env.py conf/standalone.conf && exec bin/pulsar standalone -nfw -nss\"");
                    break;

                case NatsLaneServer:
                    // As the compose service runs it, JetStream on, less the monitoring port
                    docker($"run -d --name {server.Container} {label} -p 4222 {LaneServerNatsImage} --jetstream");
                    server.Port = laneServerPort(server.Container, 4222);
                    break;

                case LocalStackLaneServer:
                    // On the lane's port inside the container too, because LocalStack writes its own host and port into
                    // the queue URLs it hands back. Only the services the suite reaches: ~150 MB, ready in ~2 s.
                    docker($"run -d --name {server.Container} {label} -p {server.Port}:{server.Port} " +
                           $"-e GATEWAY_LISTEN=0.0.0.0:{server.Port} -e LOCALSTACK_HOST=localhost.localstack.cloud:{server.Port} " +
                           $"-e SERVICES=sqs,sns,s3,sts,iam {LaneServerLocalStackImage}");
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(server.Kind), server.Kind, null);
            }
        });

        return servers;
    }

    const string LaneServerLabel = "wolverine.gate.lane-server";

    /// <summary>Blocks until every lane server accepts a connection and a query.</summary>
    static void awaitLaneServers(Dictionary<string, GateLaneServer[]> servers)
    {
        var all = servers.Values.SelectMany(x => x).ToArray();
        if (all.Length == 0) return;

        var clock = Stopwatch.StartNew();
        Parallel.ForEach(all, server =>
        {
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (true)
            {
                try
                {
                    if (server.Kind == PubsubLaneServer)
                    {
                        // The emulator answers "Ok" on its root once it serves the API
                        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                        http.GetStringAsync($"http://{server.ConnectionString}/").GetAwaiter().GetResult();
                        return;
                    }

                    if (server.Kind == RabbitMqLaneServer)
                    {
                        // The management API answers once the broker has booted its plugins, and its port-listener
                        // health check is a 200 only once the AMQP listener accepts connections
                        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                            "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("guest:guest")));
                        using var response = http
                            .GetAsync($"http://{server.AddressFor(ManagementAddressPart)}/api/health/checks/port-listener/5672")
                            .GetAwaiter().GetResult();
                        response.EnsureSuccessStatusCode();
                        return;
                    }

                    if (server.Kind == KafkaLaneServer)
                    {
                        // Lists topics through the broker's internal listener: it answers once the KRaft node is up
                        docker($"exec {server.Container} kafka-topics --bootstrap-server localhost:29092 --list");
                        return;
                    }

                    if (server.Kind == PulsarLaneServer)
                    {
                        // The default namespace exists once the standalone broker has finished initializing its cluster
                        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                        http.GetStringAsync($"{server.AddressFor(ManagementAddressPart)}/admin/v2/namespaces/public/default/topics")
                            .GetAwaiter().GetResult();
                        return;
                    }

                    if (server.Kind == NatsLaneServer)
                    {
                        // A NATS server greets every connection with its INFO line
                        using var tcp = new System.Net.Sockets.TcpClient();
                        tcp.Connect("localhost", server.Port);
                        var stream = tcp.GetStream();
                        stream.ReadTimeout = 2000;
                        var greeting = new byte[4];
                        if (stream.Read(greeting, 0, greeting.Length) < greeting.Length ||
                            System.Text.Encoding.ASCII.GetString(greeting) != "INFO")
                        {
                            throw new InvalidOperationException("no INFO greeting yet");
                        }

                        return;
                    }

                    if (server.Kind == LocalStackLaneServer)
                    {
                        // The health endpoint lists SQS as "available" (or "running" once used) when it serves requests
                        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                        var health = http.GetStringAsync($"{server.ConnectionString}/_localstack/health").GetAwaiter().GetResult();
                        if (!health.Contains("\"sqs\": \"available\"") && !health.Contains("\"sqs\": \"running\""))
                        {
                            throw new InvalidOperationException("SQS is not available yet: " + health);
                        }

                        return;
                    }

                    using var conn = new Npgsql.NpgsqlConnection(server.ConnectionString + ";Pooling=false;Timeout=5");
                    conn.Open();
                    using var command = conn.CreateCommand();
                    command.CommandText = "select 1";
                    command.ExecuteScalar();
                    return;
                }
                catch (Exception e) when (DateTime.UtcNow < deadline)
                {
                    // The image's entrypoint starts Postgres once to initialize, stops it, then starts it for real:
                    // a connection in that window is refused or dropped
                    Log.Debug("Lane server {Container} is not ready yet: {Message}", server.Container, e.Message);
                    Thread.Sleep(500);
                }
            }
        });

        Log.Information("GH-5958: {Count} lane server(s) ready in {Seconds:0.0}s", all.Length, clock.Elapsed.TotalSeconds);
    }

    /// <summary>Removes every lane server this compose project's gate started. Never anyone else's.</summary>
    static void removeLaneServers()
    {
        var list = ProcessTasks.StartProcess("docker",
                $"ps -aq --filter label={LaneServerLabel}={ComposeProjectName}", logOutput: false, logInvocation: false)
            .AssertWaitForExit();
        var ids = list.Output.Select(x => x.Text.Trim()).Where(x => x.Length > 0).ToArray();
        if (ids.Length == 0) return;

        Log.Information("GH-5958: removing {Count} lane server(s)", ids.Length);
        docker("rm -f -v " + string.Join(" ", ids));
    }

    string laneServerContainerName(string unit, string kind, int lane)
        => $"{ComposeProjectName}-gate-{new string(unit.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray())}-{kind}-w{lane}";

    static int laneServerPort(string container, int containerPort)
    {
        // "0.0.0.0:55012" and "[::]:55012", one per line
        var output = ProcessTasks.StartProcess("docker", $"port {container} {containerPort}/tcp", logOutput: false,
            logInvocation: false).AssertZeroExitCode().Output;

        foreach (var line in output.Select(x => x.Text.Trim()))
        {
            var colon = line.LastIndexOf(':');
            if (colon > 0 && int.TryParse(line[(colon + 1)..], out var port)) return port;
        }

        throw new InvalidOperationException($"Could not read the host port Docker published for {container}:{containerPort}.");
    }

    static void docker(string args)
        => ProcessTasks.StartProcess("docker", args, logOutput: false, logInvocation: false).AssertZeroExitCode();
}
