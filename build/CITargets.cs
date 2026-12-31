using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Bobcat.Supervisor;
using Confluent.Kafka;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Serilog;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

partial class Build
{
    /// <summary>
    /// Starts specific docker compose services and waits for them to be ready. Targets that have
    /// real work to do between the two halves (compiling the test projects, typically) should call
    /// <see cref="LaunchDockerServices"/> first and <see cref="AwaitDockerServices"/> after, so a
    /// container's boot overlaps the compile instead of following it.
    /// </summary>
    void StartDockerServices(params string[] services)
    {
        LaunchDockerServices(services);
        AwaitDockerServices(services);
    }

    /// <summary>
    /// The compose project every build target uses, whatever directory the checkout lives in.
    ///
    /// <para>Compose names a project after its directory by default, so each git worktree was its
    /// own project (<c>wolverine-runner-wv-gate-transports</c>, say) while the host ports in
    /// docker-compose.yml are fixed. A worktree's <c>docker compose up -d</c> then tried to create a
    /// second RabbitMQ, Postgres, SQL Server and so on beside the main checkout's
    /// <c>wolverine-*</c> containers and failed with "port is already allocated". Pinning the name
    /// makes every checkout on a machine share one stack, and <c>up -d</c> idempotent against it. The
    /// main checkout's directory is already <c>wolverine</c>, as is the CI runner's, so nothing changes
    /// there. <c>COMPOSE_PROJECT_NAME</c>, when set, still wins, for anyone who wants a stack of
    /// their own.</para>
    /// </summary>
    static string ComposeProjectName =>
        Environment.GetEnvironmentVariable("COMPOSE_PROJECT_NAME") is { Length: > 0 } name ? name : "wolverine";

    /// <summary>`compose -p {project} {args}`: every compose invocation in the build goes through this.</summary>
    static string composeArgs(string args) => $"compose -p {ComposeProjectName} {args}";

    /// <summary>
    /// How many times <see cref="ComposeUp"/> will try `docker compose up -d` before giving up.
    /// </summary>
    const int DockerComposeAttempts = 3;

    /// <summary>
    /// Fires `docker compose up -d` for the services and returns as soon as the containers are
    /// launched — no readiness wait. Pair with <see cref="AwaitDockerServices"/>.
    /// </summary>
    void LaunchDockerServices(params string[] services)
    {
        // GH-5019: a service whose host port already answers is reused rather than started. Every
        // worktree is its own compose project, but the ports in docker-compose.yml are fixed, so a
        // suite started in a second worktree -- an agent's gate in a Stoat plan, say -- failed with
        // "port is already allocated" while the first worktree's stack was up. AwaitDockerServices
        // still runs the real readiness probe on a reused service. On a CI runner nothing is
        // listening yet, so this changes nothing there.
        var ports = composeServicePorts();
        var reused = services
            .Where(service => ports.TryGetValue(service, out var port) && portAnswers(port))
            .ToArray();

        if (reused.Length > 0)
            Log.Information("Reusing docker services already listening on their ports: {Services}",
                string.Join(" ", reused));

        var toStart = services.Except(reused).ToArray();
        if (toStart.Length == 0) return;

        var serviceList = string.Join(" ", toStart);
        Log.Information("Starting docker services: {Services}", serviceList);

        // Pass each service as a separate argument to avoid quoting issues
        ComposeUp(composeArgs("up -d " + serviceList), serviceList);
    }

    static bool portAnswers(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            return client.ConnectAsync("localhost", port).Wait(TimeSpan.FromSeconds(1)) && client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Each docker-compose.yml service's first published host port, read from the file itself so the
    /// reuse check in <see cref="LaunchDockerServices"/> cannot drift from it. A line-based read of the
    /// two shapes the file uses (<c>"5433:5432"</c> and <c>"127.0.0.1:4566:4566"</c>), not a YAML parser.
    /// </summary>
    Dictionary<string, int> composeServicePorts()
    {
        var ports = new Dictionary<string, int>();
        string service = null;
        var inPorts = false;

        foreach (var line in File.ReadAllLines(RootDirectory / "docker-compose.yml"))
        {
            var serviceMatch = System.Text.RegularExpressions.Regex.Match(line, @"^  ([A-Za-z0-9_-]+):\s*$");
            if (serviceMatch.Success)
            {
                service = serviceMatch.Groups[1].Value;
                inPorts = false;
                continue;
            }

            if (service is null) continue;

            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^    [A-Za-z_]+:"))
            {
                inPorts = line.Trim() == "ports:";
                continue;
            }

            if (!inPorts || ports.ContainsKey(service)) continue;

            var portMatch = System.Text.RegularExpressions.Regex.Match(line,
                @"^\s+-\s+""?(?:[0-9.]+:)?([0-9]+)(?:-[0-9]+)?:[0-9]+");
            if (portMatch.Success) ports[service] = int.Parse(portMatch.Groups[1].Value);
        }

        return ports;
    }

    /// <summary>
    /// Runs a `docker compose up` invocation, retrying a failed attempt.
    ///
    /// <para>`docker compose up` contacts the registry for any image not already cached, and GitHub's
    /// runners time out against Docker Hub often enough to redden main on their own. On 2026-08-03,
    /// three of the four red main runs were exactly this and nothing else — CIOtel twice and CIMQTT5
    /// once, each dying in under a minute on
    /// `Get "https://registry-1.docker.io/v2/": context deadline exceeded` before a single test ran.
    /// A pull timeout is transient and says nothing about the commit that triggered it, so it should
    /// cost a retry rather than a red build.</para>
    ///
    /// <para>Every failure is retried, not just registry-shaped ones: matching on the message text
    /// would be guessing at a moving target, and a genuinely broken compose file still fails — it
    /// just takes <see cref="DockerComposeAttempts"/> tries to get there, and the exception it throws
    /// carries the real reason either way. Each failed attempt logs the tool's own output, so the
    /// job log always says which it was instead of leaving the reader to infer it.</para>
    /// </summary>
    void ComposeUp(string args, string serviceList)
    {
        bool IsToolAvailable(string toolName)
        {
            try
            { ToolPathResolver.GetPathExecutable(toolName);
              return true; }
            catch (ArgumentException)
            { return false; }
        }

        string toolName = new List<string> { "docker", "podman" }
                              .FirstOrDefault(IsToolAvailable) ?? "docker";

        for (var attempt = 1;; attempt++)
        {
            var process = ProcessTasks
                .StartProcess(toolName, args, logOutput: false, logInvocation: false)
                .AssertWaitForExit();

            if (process.ExitCode == 0)
            {
                if (attempt > 1)
                {
                    Log.Information("docker compose up succeeded for {Services} on attempt {Attempt}",
                        serviceList, attempt);
                }

                return;
            }

            var output = string.Join(Environment.NewLine, process.Output.Select(x => x.Text));

            // Out of attempts: let AssertZeroExitCode throw with the tool's own message.
            if (attempt >= DockerComposeAttempts)
            {
                Log.Error("docker compose up failed for {Services} after {Attempts} attempts:{NewLine}{Output}",
                    serviceList, DockerComposeAttempts, Environment.NewLine, output);
                process.AssertZeroExitCode();
                return;
            }

            var delay = TimeSpan.FromSeconds(5 * attempt);
            Log.Warning(
                "docker compose up failed for {Services} (attempt {Attempt} of {Attempts}), retrying in {Delay}s:{NewLine}{Output}",
                serviceList, attempt, DockerComposeAttempts, delay.TotalSeconds, Environment.NewLine, output);
            Thread.Sleep(delay);
        }
    }

    /// <summary>
    /// Blocks until the given (already-launched) services answer their readiness probes.
    /// </summary>
    void AwaitDockerServices(params string[] services)
    {
        // Wait for databases that were requested
        if (services.Contains("postgresql"))
            WaitForDatabaseToBeReady();
        if (services.Contains("sqlserver"))
            WaitForSqlServerToBeReady();
        if (services.Contains("mysql"))
            WaitForMySqlToBeReady();
        if (services.Contains("oracle"))
            WaitForOracleToBeReady();
        if (services.Contains("localstack"))
            WaitForLocalStackToBeReady();
        if (services.Contains("asb-emulator"))
            WaitForAzureServiceBusEmulatorToBeReady();
        if (services.Contains("asb-emulator-2"))
            WaitForAzureServiceBusEmulatorToBeReady("asb-emulator-2", 5674, 5301);
        if (services.Contains("kafka"))
            WaitForKafkaToBeReady();
        if (services.Contains("rabbitmq"))
            WaitForRabbitMqToBeReady();
        if (services.Contains("gcp-pubsub"))
            WaitForPubsubEmulatorToBeReady();
        if (services.Contains("pulsar"))
            WaitForPulsarToBeReady();
        if (services.Contains("nats"))
            WaitForNatsToBeReady();
    }

    /// <summary>
    /// Polls until a service reports itself ready. When the budget runs out it restarts the container
    /// and probes once more; a service that fails to serve twice <b>throws</b> and kills the job.
    ///
    /// <para>Every gate in this file used to log a warning and carry on. That is how
    /// <c>CIAzureServiceBus</c> spent 22 of its 25-retry budget on four consecutive <i>green</i> main
    /// runs: the gate declared the emulator ready in under a second, provisioning ran against an api
    /// still answering 503, a class fixture threw, and 22 tests failed together — as flaky tests, not
    /// as infrastructure that never came up. It was found by accident. GH-3783 made that one gate
    /// fatal; this makes the rest of them fatal through a single shared path, so a gate added later
    /// cannot quietly reintroduce the warn-and-continue shape.</para>
    ///
    /// <para>A container that never starts should fail its job in seconds with a message naming the
    /// service, not hand the whole suite to a broker that cannot serve it.</para>
    ///
    /// <para>GH-3855 added the restart. The cost is the worst case: a service that is genuinely dead
    /// now burns twice its budget plus a restart before the job dies, so a budget here is a number
    /// that gets doubled. That is deliberate — these gates are fatal on purpose, there are many of
    /// them across the matrix, and an occurrence that costs a rerun and teaches nothing is the more
    /// expensive of the two.</para>
    /// </summary>
    /// <param name="composeService">
    /// The docker compose service name (e.g. <c>sqlserver</c>), which is what the evidence dump and
    /// the restart address. Deliberately separate from the display name: "SQL Server" is what a
    /// reader of the log wants and <c>sqlserver</c> is what compose answers to.
    /// </param>
    /// <param name="probe">
    /// Returns null when the service is ready, or a short reason why it is not. Exceptions are
    /// treated as "not ready" and their message becomes the reason, so the final error carries the
    /// last real failure rather than a generic timeout.
    /// </param>
    void awaitService(string name, string composeService, TimeSpan budget, Func<string> probe)
    {
        var first = pollForReadiness(name, budget, probe);
        if (first.Ready) return;

        // GH-3855. A gate that expires is not necessarily a gate whose budget was too small. Measured
        // across seven consecutive passing CIPersistence runs, SQL Server was ready on attempt 4, in
        // 28-35s, every time -- 4x headroom against this same 2 minute budget. The run that failed
        // burned all 61 attempts and never came up, which is a different failure, not a slower one:
        // its container took the full 10s SIGTERM grace period to die at teardown, so it was alive
        // and wedged rather than dead. Widening the budget fixes nothing there; restarting it might.
        //
        // The evidence dump comes FIRST, before the restart destroys the container's own account of
        // why it never initialized. That account was missing entirely from the run that prompted
        // this, which is why all that could be established was circumstantial.
        captureServiceEvidence(name, composeService, "before restart");
        restartService(name, composeService);

        var second = pollForReadiness(name, budget, probe);
        if (!second.Ready)
        {
            // Twice is a real signal rather than a wedge, so this is the throw the job dies on --
            // now with two attempts' worth of evidence attached to it.
            captureServiceEvidence(name, composeService, "after restart");

            throw new InvalidOperationException(
                $"{name} was not ready after {budget.TotalSeconds:n0}s ({first.Attempts} attempts), " +
                $"was restarted, and was still not ready after a further {budget.TotalSeconds:n0}s " +
                $"({second.Attempts} attempts). " +
                $"Last attempt before the restart: {first.LastReason} " +
                $"Last attempt after it: {second.LastReason}");
        }

        // Recorded, never reported as clean -- the same rule RetryFailuresInFreshProcess already
        // states. A silent restart would convert a degrading runner or a bad image push into
        // invisible latency, so this lands in the retry ledger where the roll-up diffs it against
        // the previous main run and a trend becomes visible.
        Log.Warning(
            "{Service} was not ready after {Budget}s ({Attempts} attempts), but came up after a restart. " +
            "This is recorded in the retry ledger, NOT treated as a clean start",
            name, budget.TotalSeconds, first.Attempts);

        recordServiceRestart(name, composeService, first.Attempts, first.LastReason, second.Attempts);
    }

    /// <summary>
    /// One pass of the polling loop: returns rather than throws, so <see cref="awaitService"/> owns
    /// what an expired budget means.
    /// </summary>
    static ReadinessResult pollForReadiness(string name, TimeSpan budget, Func<string> probe)
    {
        var deadline = DateTime.UtcNow.Add(budget);
        var lastReason = "no attempt completed";
        var attempts = 0;

        while (true)
        {
            attempts++;

            try
            {
                var reason = probe();
                if (reason is null)
                {
                    Log.Information("{Service} is up and ready (attempt {Attempts})", name, attempts);
                    return new ReadinessResult(true, attempts, null);
                }

                lastReason = reason;
            }
            catch (Exception e)
            {
                lastReason = e.Message;
            }

            if (DateTime.UtcNow >= deadline) return new ReadinessResult(false, attempts, lastReason);

            Thread.Sleep(2000);
        }
    }

    record ReadinessResult(bool Ready, int Attempts, string LastReason);

    /// <summary>
    /// Dumps what the container itself has to say about why it never came up: <c>compose ps</c> for
    /// its state, its own logs, and the host's free memory.
    ///
    /// <para>None of this existed on the failure path before GH-3855, so a wedged container took its
    /// explanation with it -- memory pressure, a bad layer and a genuine startup fault all look
    /// identical from outside. Best effort throughout: reporting on the failure must never replace
    /// the failure, or the job dies with a worse message than the one it already had.</para>
    /// </summary>
    void captureServiceEvidence(string name, string composeService, string moment)
    {
        var grouped = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
        if (grouped) Console.WriteLine($"::group::{name} readiness evidence ({moment})");

        try
        {
            runDiagnostic(composeTool(), composeArgs($"ps {composeService}"));
            runDiagnostic(composeTool(), composeArgs($"logs --tail=200 {composeService}"));

            // Linux-only, and the runner is the only place this matters -- a developer machine has
            // no OOM killer story worth telling here.
            if (File.Exists("/usr/bin/free")) runDiagnostic("free", "-m");
        }
        finally
        {
            if (grouped) Console.WriteLine("::endgroup::");
        }
    }

    /// <summary>
    /// Restarts a single compose service. Failure here is deliberately not fatal: the throw that
    /// matters is the second readiness failure, and it carries a far better message than "docker
    /// compose restart exited 1" would.
    /// </summary>
    void restartService(string name, string composeService)
    {
        Log.Warning("Restarting the {Service} container ({ComposeService}) and probing once more", name, composeService);
        runDiagnostic(composeTool(), composeArgs($"restart {composeService}"));
    }

    /// <summary>
    /// Runs a diagnostic command, logging whatever it produced. Never throws -- see
    /// <see cref="captureServiceEvidence"/>.
    /// </summary>
    static void runDiagnostic(string tool, string arguments)
    {
        try
        {
            var process = ProcessTasks
                .StartProcess(tool, arguments, logOutput: false, logInvocation: false)
                .AssertWaitForExit();

            var output = string.Join(Environment.NewLine, process.Output.Select(x => x.Text));

            Log.Information("$ {Tool} {Arguments} (exit {ExitCode}){NewLine}{Output}",
                tool, arguments, process.ExitCode, Environment.NewLine, output);
        }
        catch (Exception e)
        {
            Log.Warning("Could not run `{Tool} {Arguments}`: {Message}", tool, arguments, e.Message);
        }
    }

    /// <summary>
    /// docker, or podman where that is what is installed. Same resolution <see cref="ComposeUp"/>
    /// uses, so the evidence and restart paths cannot end up talking to a different daemon than the
    /// one that started the container.
    /// </summary>
    static string composeTool()
    {
        bool isAvailable(string toolName)
        {
            try
            {
                ToolPathResolver.GetPathExecutable(toolName);
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        return new List<string> { "docker", "podman" }.FirstOrDefault(isAvailable) ?? "docker";
    }

    /// <summary>
    /// Opens a TCP connection, returning null when it succeeds. The weakest probe shape available —
    /// a listening socket is not the same claim as a broker that will serve a request — so prefer a
    /// real protocol call wherever the client library is already referenced here.
    /// </summary>
    static string tcpProbe(string host, int port)
    {
        using var tcpClient = new System.Net.Sockets.TcpClient();
        tcpClient.Connect(host, port);
        return null;
    }

    void WaitForPubsubEmulatorToBeReady()
    {
        // The emulator answers HTTP on its main port, so this asks it a question rather than only
        // checking that something is listening — the distinction the ASB gate was built on.
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        awaitService("GCP Pub/Sub emulator", "gcp-pubsub", TimeSpan.FromSeconds(60), () =>
        {
            var response = http.GetAsync("http://localhost:8085/").GetAwaiter().GetResult();

            // Any HTTP answer means the emulator is serving. Deliberately not asserting 200: the
            // lesson from GH-3783 is that pinning a gate to one status code is how it hangs when the
            // service legitimately answers a different one.
            return response is null ? "no response" : null;
        });
    }

    /// <summary>
    /// GH-3799. Pulsar standalone takes tens of seconds to come up and its broker port accepts long
    /// before it will serve, so this asks the admin api a real question instead of checking the
    /// socket — the same distinction that made the Kafka gate below worth rewriting.
    ///
    /// <para>The budget is deliberately generous. This gate is also the thing that turns a Docker
    /// memory shortage into a named failure: previously the suite started its own container per
    /// worker process, and when Docker could not satisfy that the run simply sat at "224 test(s):
    /// 224 batched" forever with nothing pointing at Docker. Timing out here says which service
    /// never came up, in the job that owns it.</para>
    /// </summary>
    void WaitForPulsarToBeReady()
    {
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        awaitService("Pulsar", "pulsar", TimeSpan.FromMinutes(3), () =>
        {
            // /admin/v2/brokers/health is the broker's own readiness answer, not merely "something
            // is listening on 8080" — it stays unavailable while the standalone cluster boots.
            var response = http.GetAsync("http://localhost:8080/admin/v2/brokers/health")
                .GetAwaiter().GetResult();

            return response.IsSuccessStatusCode
                ? null
                : $"admin api answered {(int)response.StatusCode} {response.StatusCode}";
        });
    }

    /// <summary>
    /// GH-5736. The compose <c>nats</c> service had no gate at all, so a suite could start against a
    /// broker whose port was not yet served -- the shape of the RabbitMQ flake fixed in #5730. The
    /// service runs with <c>-m 8222</c>, and the monitoring server's <c>/healthz</c> is the broker's own
    /// readiness answer: it reports an error, not 200, until the server -- JetStream included, which
    /// the claim check object store needs -- will serve. A TCP connect to 4222 would succeed on
    /// Docker's port proxy before the broker is listening inside the container.
    /// </summary>
    void WaitForNatsToBeReady()
    {
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        awaitService("NATS", "nats", TimeSpan.FromMinutes(1), () =>
        {
            var response = http.GetAsync("http://localhost:8222/healthz").GetAwaiter().GetResult();

            return response.IsSuccessStatusCode
                ? null
                : $"/healthz answered {(int)response.StatusCode} {response.StatusCode}";
        });
    }

    void WaitForKafkaToBeReady()
    {
        // GH-3814: this was TCP-only, which is a far weaker claim than the suite depends on -- and
        // measurably useless. Racing both probes against a cold broker three times, the TCP connect
        // succeeded at 0.0s every time (Docker's port proxy accepts as soon as the container is
        // created, before the broker is listening inside it) while metadata was not served until
        // 2.4-3.0s. So the old gate passed instantly and unconditionally, then handed a ~3s window
        // to a suite that immediately creates topics: "Leader not available", "Not enough replicas"
        // and topic-creation errors, all reading as flaky tests rather than a broker that was not up.
        // Same defect class as the ASB emulator gate in GH-3783, which cost 22 retries per run
        // across four green main runs before anyone noticed.
        //
        // A metadata request is the real question: it round-trips the Kafka protocol and does not
        // answer until the broker will serve.
        var config = new AdminClientConfig
        {
            BootstrapServers = "localhost:9092",
            SocketTimeoutMs = 5000,

            // Without this the client spends the full default timeout on its own internal retries
            // before surfacing anything, which would blur the gate's own attempt/budget accounting.
            ApiVersionRequestTimeoutMs = 5000
        };

        // librdkafka writes connection failures straight to stderr while the broker is coming up.
        // awaitService already reports every attempt and carries the last real failure into the
        // final error, so silence the duplicate stream rather than print a scary log for what is
        // simply "not up yet".
        using var admin = new AdminClientBuilder(config)
            .SetLogHandler((_, _) => { })
            .SetErrorHandler((_, _) => { })
            .Build();

        awaitService("Kafka", "kafka", TimeSpan.FromSeconds(60), () =>
        {
            // Throws until the broker will actually serve; awaitService turns that into the reason.
            var metadata = admin.GetMetadata(TimeSpan.FromSeconds(5));

            // A broker mid-startup can answer with an empty cluster view, which is still not a
            // broker that will accept a topic creation.
            return metadata.Brokers.Count == 0 ? "metadata returned no brokers" : null;
        });
    }

    /// <summary>
    /// GH-5676. RabbitMQ had no readiness gate at all: every target that needs it started the
    /// container and went straight to the tests. A RabbitMQ container takes several seconds to boot,
    /// and Docker's port proxy accepts connections on 5672 as soon as the container exists, so the
    /// first test class to start a host got "connection.start was never received" out of
    /// <c>ResourceSetupHostService</c>, failed every test in the class, and was then rerun alone in a
    /// fresh process -- by which time the broker was up. CICircuitBreaking reported that as a flaky
    /// <c>buffered_not_parallelized</c> (the class the lane balancer happens to schedule first), not
    /// as a broker that was not up yet.
    ///
    /// <para>Like the Kafka gate, this asks the broker a real question rather than checking the
    /// socket: the AMQP handshake only completes once the broker will serve, and opening a channel is
    /// the first thing resource setup does with the connection.</para>
    /// </summary>
    void WaitForRabbitMqToBeReady()
    {
        var factory = new RabbitMQ.Client.ConnectionFactory
        {
            HostName = "localhost",
            Port = 5672,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5),

            // A probe connection that reconnects on its own would blur awaitService's attempt and
            // budget accounting, exactly as librdkafka's internal retries would for Kafka.
            AutomaticRecoveryEnabled = false
        };

        awaitService("RabbitMQ", "rabbitmq", TimeSpan.FromMinutes(2), () =>
        {
            try
            {
                using var connection = factory.CreateConnectionAsync().GetAwaiter().GetResult();
                using var channel = connection.CreateChannelAsync().GetAwaiter().GetResult();
                return null;
            }
            catch (RabbitMQ.Client.Exceptions.BrokerUnreachableException e)
            {
                // "None of the specified endpoints were reachable" says nothing; the inner exception
                // says why (refused, or the handshake was never answered).
                return $"{e.Message}: {e.InnerException?.Message}";
            }
        });
    }

    void WaitForSqlServerToBeReady()
    {
        // Budget is now wall-clock rather than an attempt count. The old "60 seconds" in the warning
        // was never true: each failed attempt could burn the connection's own 5s timeout before the
        // 2s sleep, so 30 attempts was anywhere from 60s to 210s depending on how the failure came
        // back. A deadline says what it means.
        awaitService("SQL Server", "sqlserver", TimeSpan.FromMinutes(2), () =>
        {
            using var conn = new Microsoft.Data.SqlClient.SqlConnection(
                "Server=localhost,1434;User Id=sa;Password=P@55w0rd;Timeout=5;Encrypt=False");
            conn.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            cmd.ExecuteNonQuery();
            return null;
        });
    }

    void WaitForMySqlToBeReady()
    {
        awaitService("MySQL", "mysql", TimeSpan.FromMinutes(2), () =>
        {
            using var conn = new MySqlConnector.MySqlConnection(
                "Server=localhost;Port=3306;Database=wolverine;User=root;Password=P@55w0rd;");
            conn.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            cmd.ExecuteNonQuery();
            return null;
        });
    }

    void WaitForOracleToBeReady()
    {
        // Oracle is the slowest image in the compose file to reach a usable state, hence the roomiest
        // budget. Connecting as the application user against FREEPDB1 (rather than pinging the
        // listener) is deliberate: the listener answers well before the pluggable database will
        // accept an application login.
        awaitService("Oracle", "oracle", TimeSpan.FromMinutes(3), () =>
        {
            using var conn = new Oracle.ManagedDataAccess.Client.OracleConnection(
                "User Id=wolverine;Password=wolverine;Data Source=localhost:1521/FREEPDB1");
            conn.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM DUAL";
            cmd.ExecuteNonQuery();
            return null;
        });
    }

    void WaitForLocalStackToBeReady()
    {
        using var httpClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        awaitService("LocalStack", "localstack", TimeSpan.FromMinutes(2), () =>
        {
            var response = httpClient.GetAsync("http://localhost:4566/_localstack/health")
                .GetAwaiter().GetResult();

            return response.IsSuccessStatusCode ? null : $"health endpoint answered {(int)response.StatusCode}";
        });
    }

    /// <summary>
    /// Waits for the Azure Service Bus emulator to be ready for <b>provisioning</b>, not merely accepting
    /// sockets.
    ///
    /// <para>The emulator binds its AMQP listener on 5673 as soon as Kestrel starts, but its MANAGEMENT api
    /// on 5300 — the one <c>ServiceBusAdministrationClient</c> uses to create queues and topics — answers
    /// <c>503 "Service is warming up. Please try after some time."</c> for a good while after that. This
    /// gate used to be a bare TCP connect to 5673, so it announced "up and ready!" while every provisioning
    /// call still failed. The first test class to provision anything (<c>InlineComplianceFixture</c>) threw
    /// out of <c>InitializeAsync</c>, which fails every test in its class — all 22 of them — and the
    /// standing retry policy then reran each one alone in a fresh process, by which time the emulator was
    /// warm. So the job reported GREEN while burning 22 of its 25-retry budget on every single run, and
    /// those 22 were 85% of all retries in the entire repository.</para>
    ///
    /// <para>It went unnoticed for so long partly because it does not reproduce locally: docker-compose
    /// pinned these images to <c>:latest</c>, and <c>servicebus-emulator:latest</c> moved from 2.0.0 to
    /// 2.0.1, which warms up more slowly. CI pulls fresh every run and gets 2.0.1; a developer machine
    /// keeps whatever it pulled months ago. The images are pinned now for exactly that reason.</para>
    /// </summary>
    void WaitForAzureServiceBusEmulatorToBeReady(string composeService = "asb-emulator", int amqpPort = 5673,
        int managementPort = 5300)
    {
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        // Any management request will do. While warming, the emulator answers 503 to all of them; once warm
        // it answers something else (200/400/401 depending on auth and api-version), so readiness does not
        // depend on getting the ATOM api-version right here.
        var managementProbe = $"http://localhost:{managementPort}/$Resources/topics";

        // Deliberately fatal, via the same shared path as every other gate. This used to log a warning
        // and carry on, so an emulator that never came up at all still fed the entire suite into a
        // broker that could not serve it — and the resulting failures read as flaky tests rather than
        // as infrastructure that never started.
        awaitService(composeService == "asb-emulator" ? "Azure Service Bus emulator" : $"Azure Service Bus emulator ({composeService})", composeService, TimeSpan.FromMinutes(3), () =>
        {
            using (var tcpClient = new System.Net.Sockets.TcpClient())
            {
                tcpClient.Connect("localhost", amqpPort);
            }

            var response = http.GetAsync(managementProbe).GetAwaiter().GetResult();

            // Keyed on "not 503", NOT on "== 200". CI answers 400 here and a developer machine
            // answers 200; asserting 200 would hang for the whole budget and then fail the job. This
            // distinction cost a day to find — do not tighten it.
            return response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable
                ? $"the management api on {managementPort} is still warming up (503)"
                : null;
        });
    }

    /// <summary>
    /// Builds specific test projects (not the entire solution).
    /// </summary>
    void BuildTestProjects(params AbsolutePath[] projects)
    {
        BuildTestProjectsWithFramework(null, projects);
    }

    void BuildTestProjectsWithFramework(string frameworkOverride, params AbsolutePath[] projects)
    {
        foreach (var project in projects)
        {
            var framework = frameworkFor(project, frameworkOverride);
            Log.Information("Building {Project} ({Framework})...", project.Name, framework ?? "all");
            DotNetBuild(c => c
                .SetProjectFile(project)
                .SetConfiguration(Configuration)
                .SetFramework(framework));
        }
    }

    // ─── Persistence CI Targets ────────────────────────────────────────

    // CIPersistence ran PersistenceTests and all of PostgresqlTests in one job, and outgrew the 20 minute
    // cap: green runs came in at ~18m and most runs on 2026-10-27/28 were cancelled at the cap. Split the
    // way CISqlServer is: CIPostgresql lists what it owns, and CIPersistence keeps PersistenceTests plus
    // the NEGATION of that list, so a newly added PostgresqlTests class or namespace still runs.
    //
    // Measured from the last green CIPersistence run (2026-10-28, job 122931451370): PersistenceTests
    // 183s; PostgresqlTests 750s, of which the root namespace is 481s and Transport 132s. The root
    // namespace is dominated by the four MessageStoreCompliance subclasses below (290s together), so the
    // split is keyed on those CLASS names plus the Transport namespace -- includeNamespaces is a prefix
    // match, and it works for a fully-qualified class name as well:
    //
    //   CIPostgresql    the four message store compliance classes + Transport    ~422s
    //   CIPersistence   PersistenceTests + everything else in PostgresqlTests    ~511s
    //
    // CIPersistence is deliberately the larger of the two only because PersistenceTests cannot be split
    // out without a third runner; it is still roughly half of what the single job used to carry.
    //
    // It outgrew the cap again with the 7.0 work (sagas, deduplication, recurring timers, failure groups,
    // tenancy): by 2026-11-20 green runs took 13-15m, ten of the last 37 took 17.5-19.7m, and #5688's
    // first run was cancelled at the cap on a runner ~1.4x slower across the board, 8 tests short. So a
    // third runner, CIPostgresqlFeatures, takes the Agents, Bugs, Durability, MultiTenancy and Sagas
    // namespaces plus the four deduplication classes in the root namespace. Measured from the green
    // rerun of that job (2026-11-20, job 136430545824), seconds of test time:
    //
    //   CIPostgresql           unchanged                                              ~7-10m job
    //   CIPostgresqlFeatures   Agents 52, Bugs 54, Durability 28, MultiTenancy 55,
    //                          Sagas 53, deduplication classes 87                      ~329s
    //   CIPersistence          PersistenceTests 126 + the rest of the root namespace 224 ~350s
    //
    // CIPersistence still excludes BOTH lists, so a newly added PostgresqlTests class or namespace
    // still runs somewhere.
    //
    // CIPostgresql itself reached the cap with the 7.5 work: on 2026-12-31 (job 164143526922, f809030a1) it was cancelled
    // at 20m with 842 of 861 tests done, 17m19s of them after a ~2.5m build. Seconds of test time from the starts in that
    // job's log, with the tests in flight sharing them:
    //
    //   PostgresqlMessageStoreTests 348, Transport 204, compliance_using_table_partitioning 184,
    //   PostgresqlMessageStore_with_DeadLetter_Expiration 184, PostgresqlMessageStore_with_IdAndDestination_Identity 134
    //
    // So it is split in two, by the best of those assignments:
    //
    //   CIPostgresql            PostgresqlMessageStoreTests + DeadLetter_Expiration             ~532s
    //   CIPostgresqlTransport   Transport + table partitioning + IdAndDestination_Identity       ~522s
    //
    // The names track the dominant part. CIPersistence excludes all three lists.

    AbsolutePath PostgresqlTests => RootDirectory / "src" / "Persistence" / "PostgresqlTests" / "PostgresqlTests.csproj";
    AbsolutePath ActorTests => RootDirectory / "src" / "Testing" / "ActorTests" / "ActorTests.csproj";

    static readonly string[] PostgresqlFeaturesShard =
    [
        "PostgresqlTests.Agents",                                              // 52.3s
        "PostgresqlTests.Bugs",                                                // 54.1s
        "PostgresqlTests.Durability",                                          // 27.5s
        "PostgresqlTests.MultiTenancy",                                        // 55.1s
        "PostgresqlTests.Sagas",                                               // 53.1s
        "PostgresqlTests.deduplication_store_compliance",                      // 29.1s / 44 tests
        "PostgresqlTests.an_identity_the_inbox_already_handled_is_a_duplicate", // 27.8s / 22 tests
        "PostgresqlTests.logical_message_deduplication",                       // 19.0s / 15 tests
        "PostgresqlTests.replayable_deduplication_store_compliance"            // 10.7s / 14 tests
    ];

    static readonly string[] PostgresqlShard =
    [
        "PostgresqlTests.PostgresqlMessageStoreTests",                        // 348s / 140 tests (2026-12-31)
        "PostgresqlTests.PostgresqlMessageStore_with_DeadLetter_Expiration"   // 184s / 143 tests
    ];

    static readonly string[] PostgresqlTransportShard =
    [
        "PostgresqlTests.Transport",                                          // 204s / 215 tests (2026-12-31)
        "PostgresqlTests.compliance_using_table_partitioning",                // 184s / 147 tests
        "PostgresqlTests.PostgresqlMessageStore_with_IdAndDestination_Identity" // 134s / 149 tests
    ];

    /// <summary>
    /// PersistenceTests, plus every PostgresqlTests test not claimed by <see cref="CIPostgresql"/>,
    /// <see cref="CIPostgresqlTransport"/> or <see cref="CIPostgresqlFeatures"/>.
    /// </summary>
    Target CIPersistence => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var persistenceTests = RootDirectory / "src" / "Persistence" / "PersistenceTests" / "PersistenceTests.csproj";

            BuildTestProjects(PostgresqlTests);
            // Pin PersistenceTests to net10.0 in CI; csproj targets net10.0;net11.0.
            BuildTestProjectsWithFramework("net10.0", persistenceTests);
            StartDockerServices("postgresql", "sqlserver", "rabbitmq");

            RunTestProject(persistenceTests, frameworkOverride: "net10.0");
            RunTestProject(PostgresqlTests,
                testFilter: excludeNamespaces([.. PostgresqlShard, .. PostgresqlTransportShard, .. PostgresqlFeaturesShard]));
        });

    /// <summary>
    /// GH-6260. Every backend-neutral actor test on PostgreSQL and SQL Server, message store and slots both, on two lanes,
    /// each its own test host and databases (GH-6983). The classes of <see cref="ActorFeaturesShard"/> are left to
    /// <see cref="CIActorFeatures"/>; a new class runs here unless it is listed there. GH-7095: the same tests on every
    /// other slot transport are ActorTransportTests, one target per transport below.
    /// </summary>
    Target CIActors => _ => _
        .ProceedAfterFailure()
        .Executes(() => runActorShard(t => !inActorFeatures(t), "postgresql", "sqlserver"));

    /// <summary>
    /// The other half of ActorTests, see <see cref="ActorFeaturesShard"/>. RabbitMQ is for the Marten classes and the
    /// specifications whose slots are on it
    /// </summary>
    Target CIActorFeatures => _ => _
        .ProceedAfterFailure()
        .Executes(() => runActorShard(inActorFeatures, "postgresql", "sqlserver", "rabbitmq"));

    // Two lanes in one job took 18 minutes on main, and the Actors batch of 7.5 ran past the job's 20-minute cap. Shares
    // of the test time, from a local ActorGate run (2026-12-29): these about 54%, all others 46%
    static readonly string[] ActorFeaturesShard =
    [
        "ActorTests.Specs.",                      // 27%, with the two-node specifications
        "ActorTests.failures_of_an_unreachable_", // 19%
        "ActorTests.Marten.",                     // 6%
        "ActorTests.EfCore.",                     // 1%
        "ActorTests.Grpc.",
        "ActorTests.Recipes."
    ];

    static bool inActorFeatures(WorkerTest test)
        => ActorFeaturesShard.Any(x => test.DisplayName.StartsWith(x, StringComparison.Ordinal));

    void runActorShard(Func<WorkerTest, bool> testFilter, params string[] services)
    {
        LaunchDockerServices(services);
        BuildTestProjects(ActorTests);
        AwaitDockerServices(services);

        // GH-6983: two lanes, each on its own PostgreSQL and SQL Server database (RunScope keeps their broker names apart)
        RunTestProject(ActorTests, testFilter: testFilter, workers: 2,
            postgresDatabasePerLane: true, sqlServerDatabasePerLane: true);
    }

    AbsolutePath ActorTransportTests =>
        RootDirectory / "src" / "Testing" / "ActorTransportTests" / "ActorTransportTests.csproj";

    // GH-6938. The tests of one slot transport, by the trait each class of ActorTransportTests carries
    // (ActorTransportTests.Backends.ActorBackends), and the few that carry none because they need no broker
    static bool onSlotTransport(WorkerTest test, string transport)
        => !test.Traits.TryGetValue("ActorBackend", out var value) || value.Contains(transport);

    /// <summary>
    /// GH-7095. Every backend-neutral actor test, with the actor topology's slots on one transport: only that transport's
    /// services and PostgreSQL, which holds the actors on the broker transports and the suite's one-run guard on all.
    /// Two lanes, each on a PostgreSQL database of its own; every name on a broker or another database server follows
    /// from the lane's database (ActorTests.RunScope)
    /// </summary>
    void runActorSlotTransport(string transport, params string[] services)
    {
        string[] all = ["postgresql", .. services];
        LaunchDockerServices(all);
        BuildTestProjects(ActorTransportTests);
        AwaitDockerServices(all);

        RunTestProject(ActorTransportTests, testFilter: t => onSlotTransport(t, transport), workers: 2,
            postgresDatabasePerLane: true);
    }

    Target CIActorsRabbitMQ => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("RabbitMq", "rabbitmq"));
    Target CIActorsKafka => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("Kafka", "kafka"));
    Target CIActorsAmazonSqs => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("AmazonSqs", "localstack"));
    Target CIActorsNats => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("Nats", "nats"));
    Target CIActorsRedis => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("Redis", "redis-server"));
    Target CIActorsPulsar => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("Pulsar", "pulsar"));
    Target CIActorsPubsub => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("Pubsub", "gcp-pubsub"));

    // A SQLite file: PostgreSQL only for the suite's one-run guard
    Target CIActorsSqlite => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("Sqlite"));

    // GH-7046. Slots on MySQL queues; GH-6953: and a MySQL message store with its slots on RabbitMQ
    Target CIActorsMySql => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("MySql", "mysql", "rabbitmq"));

    // GH-7056. Slots on Oracle queues; GH-6954: and an Oracle message store with its slots on RabbitMQ
    Target CIActorsOracle => _ => _.ProceedAfterFailure().Executes(() => runActorSlotTransport("Oracle", "oracle", "rabbitmq"));

    /// <summary>
    /// GH-6938. The same on Azure Service Bus slots in the emulator, without the classes of
    /// <see cref="ActorsAzureServiceBusStepsShard"/>
    /// </summary>
    Target CIActorsAzureServiceBus => _ => _
        .ProceedAfterFailure()
        .Executes(() => runActorsOnAzureServiceBus(t => !inActorsAzureServiceBusSteps(t)));

    /// <summary>The other half, see <see cref="ActorsAzureServiceBusStepsShard"/></summary>
    Target CIActorsAzureServiceBusSteps => _ => _
        .ProceedAfterFailure()
        .Executes(() => runActorsOnAzureServiceBus(inActorsAzureServiceBusSteps));

    // GH-7095. The slowest transport by far: a host spends most of its start creating queues in the emulator. Every class
    // on one lane took 21 minutes on a developer box (2026-12-30): these 616 seconds of it, all others 647
    static readonly string[] ActorsAzureServiceBusStepsShard =
    [
        "ActorTransportTests.interrupted_steps_resume_",      // 143s
        "ActorTransportTests.actor_registry_and_lifecycle_",  // 116s
        "ActorTransportTests.long_running_",                  // 179s, both classes
        "ActorTransportTests.acknowledged_purge_and_cancel_", //  91s
        "ActorTransportTests.actor_reminders_6257_"           //  87s
    ];

    static bool inActorsAzureServiceBusSteps(WorkerTest test)
        => ActorsAzureServiceBusStepsShard.Any(x => test.DisplayName.StartsWith(x, StringComparison.Ordinal));

    /// <summary>
    /// The emulator is started fresh and held under the box's Azure Service Bus lock, as Wolverine.AzureServiceBus.Tests'
    /// own shards do (runAzureServiceBusShard). Two lanes: a class empties the emulator of its own lane's queues only
    /// (EmptyAzureServiceBusEmulator), and two classes at a time stay well below its cap of 50 queues and topics
    /// </summary>
    void runActorsOnAzureServiceBus(Func<WorkerTest, bool> shard)
    {
        LaunchDockerServices("postgresql");
        BuildTestProjects(ActorTransportTests);

        using var asbLock = acquireAzureServiceBusLock();
        StartServicesFresh("asb-emulator");
        AwaitDockerServices("postgresql");

        RunTestProject(ActorTransportTests, testFilter: t => onSlotTransport(t, "AzureServiceBus") && shard(t), workers: 2,
            postgresDatabasePerLane: true, heal: ["asb"]);
    }

    /// <summary>
    /// PostgresqlTests shard: the agent, bug regression, durability, multi-tenancy and saga namespaces,
    /// and the deduplication classes.
    /// </summary>
    Target CIPostgresqlFeatures => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            // Bugs.Bug_1942_replay_dlq_to_buffered_or_inline replays dead letters to a RabbitMQ listener.
            LaunchDockerServices("postgresql", "rabbitmq");
            BuildTestProjects(PostgresqlTests);
            AwaitDockerServices("postgresql", "rabbitmq");

            RunTestProject(PostgresqlTests, testFilter: includeNamespaces(PostgresqlFeaturesShard));
        });

    /// <summary>
    /// PostgresqlTests shard: two of the message store compliance batteries, the plain one and the one with dead letter
    /// expiration.
    /// </summary>
    Target CIPostgresql => _ => _
        .ProceedAfterFailure()
        .Executes(() => runPostgresqlShard(PostgresqlShard));

    /// <summary>
    /// PostgresqlTests shard: the PostgreSQL transport, and the compliance batteries with table partitioning and with the
    /// IdAndDestination message identity.
    /// </summary>
    Target CIPostgresqlTransport => _ => _
        .ProceedAfterFailure()
        .Executes(() => runPostgresqlShard(PostgresqlTransportShard));

    void runPostgresqlShard(string[] shard)
    {
        LaunchDockerServices("postgresql");
        BuildTestProjects(PostgresqlTests);
        AwaitDockerServices("postgresql");

        RunTestProject(PostgresqlTests, testFilter: includeNamespaces(shard));
    }

    /// <summary>
    /// GH-3566 / GH-4007: the claim-check backend suites had no CI target at all -- every backend shipped
    /// with tests that only ever ran on a developer machine, and were merely *compiled* by the
    /// full-solution build. This runs all seven, database-backed and object-store alike.
    /// </summary>
    /// <remarks>
    /// The object-store suites keep their own per-emulator skip guards so a developer without, say,
    /// Azurite running still gets a clean local run. The point of this target is that CI has every
    /// emulator, so nothing skips there. Azurite in particular was missing from the compose file
    /// entirely, which meant the Azure Blob suite skipped everywhere -- see GH-4007.
    /// </remarks>
    Target CIClaimCheck => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            AbsolutePath suite(string name) =>
                RootDirectory / "src" / "Persistence" / $"Wolverine.ClaimCheck.{name}.Tests" /
                $"Wolverine.ClaimCheck.{name}.Tests.csproj";

            var databaseSuites = new[] { suite("Postgresql"), suite("SqlServer"), suite("Marten") };
            // GH-4160: Amazon S3 and Azure Blob Storage are deliberately absent. Their claim check
            // stores moved into WolverineFx.AmazonS3 and WolverineFx.AzureBlobStorage, so their tests
            // run under CIAmazonS3 and CIAzureBlobStorage with the rest of those packages.
            var objectStoreSuites = new[]
            {
                suite("GoogleCloudStorage"), suite("Nats")
            };

            var all = databaseSuites.Concat(objectStoreSuites).ToArray();

            BuildTestProjects(all);
            StartDockerServices("postgresql", "sqlserver", "fake-gcs-server", "nats");

            foreach (var project in all)
            {
                RunTestProject(project);
            }
        });

    /// <summary>
    /// GH-4160. WolverineFx.AmazonS3 stores documents as S3 objects, and carries the S3 claim check
    /// store that used to live in WolverineFx.ClaimCheck.AmazonS3. The suite keeps its own LocalStack
    /// skip guard so a developer without the emulator still gets a clean local run.
    /// </summary>
    Target CIAmazonS3 => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var project = RootDirectory / "src" / "Persistence" / "Wolverine.AmazonS3.Tests" /
                "Wolverine.AmazonS3.Tests.csproj";

            BuildTestProjects(project);
            StartDockerServices("localstack");

            RunTestProject(project);
        });

    /// <summary>
    /// GH-4160. WolverineFx.AzureBlobStorage stores documents and sagas as Azure blobs, and carries the
    /// claim check store that used to live in WolverineFx.ClaimCheck.AzureBlobStorage. The suite keeps
    /// its own Azurite skip guard so a developer without the emulator still gets a clean local run.
    /// </summary>
    Target CIAzureBlobStorage => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var project = RootDirectory / "src" / "Persistence" / "Wolverine.AzureBlobStorage.Tests" /
                "Wolverine.AzureBlobStorage.Tests.csproj";

            BuildTestProjects(project);
            StartDockerServices("azurite");

            RunTestProject(project);
        });

    Target CISqlite => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var sqliteTests = RootDirectory / "src" / "Persistence" / "SqliteTests" / "SqliteTests.csproj";

            BuildTestProjects(sqliteTests);

            RunTestProject(sqliteTests);
        });

    // GH-3907. Fisher is a SQLite file, so this needs no container at all - which is also why it is
    // its own target rather than a passenger on someone else's: there is nothing to share. Being in
    // wolverine.slnx makes the solution build catch a COMPILE break; only running it catches a
    // behavioural one, and FisherTests is the acceptance test for the whole GH-3907 unification.
    // PolecatIncidentService.Tests sat un-compilable for four months for exactly the want of this.
    Target CIFisher => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var fisherTests = RootDirectory / "src" / "Persistence" / "FisherTests" / "FisherTests.csproj";

            // GH-4838. The in-memory prototyping store needs no infrastructure either, and its suite runs
            // in seconds, so it rides this job rather than paying for a runner of its own.
            var inMemoryTests = RootDirectory / "src" / "Persistence" / "InMemoryTests" / "InMemoryTests.csproj";

            // The transport and message store samples in docs/guide/extending, run through the compliance
            // suites. They only need a folder on disk.
            var extendingTests = RootDirectory / "src" / "Samples" / "ExtendingWolverine" /
                                 "ExtendingWolverine.Tests" / "ExtendingWolverine.Tests.csproj";

            BuildTestProjects(fisherTests, inMemoryTests, extendingTests);

            RunTestProject(fisherTests);
            RunTestProject(inMemoryTests);
            RunTestProject(extendingTests);
        });

    // SqlServerTests outgrew one job. Profiled 2026-08-01 it was 931s of test time; by 2026-10-22 it was 658
    // tests and ~2300s, so even a perfectly balanced 2-lane run (hosted runners clamp 4 workers to 2) is
    // ~19m of tests plus ~2m of setup against the 20 minute cap, and it had sat at 16-19.9m with regular
    // cancellations since 2026-10-12. Split the way CIPolecat and CIMarten are: one named shard lists its
    // namespaces, and CISqlServer is the NEGATION of that list, so a brand new namespace still runs.
    //
    // Measured by namespace from the lane log of the cancelled #5122 run: Transport 660s, Agents 187s,
    // ScheduledJobs 67s, Sagas 62s, MultiTenancy 29s (~1000s) here; the root namespace 593s and
    // Persistence 586s (~1180s) in CISqlServer. Each shard is ~10m of tests on 2 lanes.

    AbsolutePath SqlServerTests => RootDirectory / "src" / "Persistence" / "SqlServerTests" / "SqlServerTests.csproj";

    static readonly string[] SqlServerTransportNamespaces =
    [
        "SqlServerTests.Transport",
        "SqlServerTests.Agents",
        "SqlServerTests.ScheduledJobs",
        "SqlServerTests.Sagas",
        "SqlServerTests.MultiTenancy"
    ];

    void runSqlServerShard(Func<WorkerTest, bool> testFilter)
    {
        // This run owns SQL Server, so it starts it fresh (GH-5532). That waits until the recreated
        // server answers, so it no longer overlaps the compile; a reused server costs nothing.
        BuildTestProjects(SqlServerTests);
        StartServicesFresh("sqlserver");

        // The sibling databases the multi-tenancy and NSB dedicated-db suites create are lane-scoped via
        // LaneDatabases.Name, so lanes cannot collide on them.
        // GH-5545: and it may recreate SQL Server mid-run (lane databases included) when the run degrades on it.
        RunTestProject(SqlServerTests, testFilter: testFilter, workers: 4, sqlServerDatabasePerLane: true, heal: ["sqlserver"]);
    }

    /// <summary>
    /// SQL Server shard 1: the database-backed transport, agents and node persistence, scheduled jobs, sagas
    /// and multi-tenancy.
    /// </summary>
    Target CISqlServerTransport => _ => _
        .ProceedAfterFailure()
        .Executes(() => runSqlServerShard(includeNamespaces(SqlServerTransportNamespaces)));

    /// <summary>
    /// SQL Server shard 2: everything not claimed by CISqlServerTransport -- the message store compliance
    /// suites, the root namespace, and any newly added namespace, which lands here by default.
    /// </summary>
    Target CISqlServer => _ => _
        .ProceedAfterFailure()
        .Executes(() => runSqlServerShard(excludeNamespaces(SqlServerTransportNamespaces)));

    // MartenTests was the 18m long pole of the matrix (#3752). It was first attacked with worker lanes —
    // four processes, each on its own database via its own connection string — and that halved the wall clock but
    // did not hold up: the runner itself was killed outright ("The runner has received a shutdown signal")
    // twice in a row at ~15 minutes on an unrelated diff (#3771), which is the OOM signature, not a test
    // failure. Several Marten test hosts plus Postgres does not fit a 4-vCPU/16GB hosted runner, and a lane
    // count that dies to the OOM killer on a busy day is not a stable halving.
    //
    // So the wall clock is bought the way CIPolecat buys it (#3350): SEGMENT the suite across parallel CI
    // JOBS, each running strictly sequentially against exactly ONE database. Concurrency moves off the
    // runner VM and onto the matrix, where every shard gets its own 16GB. This also closes #3762 — the
    // sibling databases some suites create beside the primary (tenant1-3, players, things) are fixed names,
    // and with a single lane per job they have a single owner again, so no lane-scoping sweep is needed.
    //
    // Balanced by MEASURED per-namespace duration, from `MartenTests --output Detailed` over the full suite
    // (533 tests, 880s, zero failures). This matters: the first cut of this split was balanced by test-CLASS
    // count on the PolecatTests precedent, and class count turned out to be very nearly an *inverted*
    // predictor of cost here. The expensive namespaces are the ones with few, slow tests:
    //
    //     Distribution     192.6s / 49 tests    (multi-node agent distribution, real leader election)
    //     MultiTenancy     148.4s / 53 tests    (creates tenant databases)
    //     Bugs             126.5s / 53 tests
    //     AggregateHandlerWorkflow  73.4s / 90 tests   <- most tests, a third of Distribution's cost
    //
    // Distribution and MultiTenancy alone are 39% of the suite, and the class-count split had put BOTH in
    // the same shard — which is why that shard came in at 7m56s against 4m22s and 4m39s for the other two.
    // The split below is the best of all 3-way assignments, found by brute force over the measured totals:
    //
    //   CIMartenDistribution  Distribution, AggregateHandlerWorkflow,
    //                         AncillaryStores, Requirements, Sample              293.6s
    //   CIMartenTenancy       MultiTenancy, TestHelpers, ScheduledJobs,
    //                         Persistence (incl. Persistence.Sagas), Dcb         293.4s
    //   CIMarten              everything else (root namespace, Bugs, Saga)
    //                         + MartenSubscriptionTests                          293.5s
    //
    // A 0.2s spread on the measured numbers. Local timings on an M-series machine, so CI's absolute values
    // differ, but the relative costs are what the split keys off.
    //
    // The shards are named for what dominates them. Note that `MartenTests.Saga` lands in the catch-all
    // while `MartenTests.Persistence.Sagas` lands in CIMartenTenancy — the balance does not respect theme,
    // which is exactly why the names track the dominant namespace rather than pretending otherwise.
    //
    // Defined ONCE below: the two named shards list their namespaces and CIMarten is the *negation* of both,
    // so a brand new namespace lands in CIMarten automatically instead of being silently dropped from CI.
    //
    // Note the root namespace `MartenTests` cannot be an *include* list entry — every shard's display names
    // start with it — which is precisely why the catch-all has to be the negation.
    //
    // GH-6163: CIMartenDistribution grew back to 17:31 and 17:29 of the 20 minute cap on main (runs 47126586149
    // and 47173742063, 2026-12-03: ~2.5m of build and docker, ~15m of tests for 523 tests), most of the
    // growth from the natural key matrices added to AggregateHandlerWorkflow since the split above. It is split again
    // by CLASS, the way CIRabbitMQ was (#6141). Per-class times from run 47173742063's log:
    //
    //   natural_key_load_matrix                                  197.4s
    //   natural_key_load_matrix_with_conjoined_tenancy           110.8s
    //   natural_key_explicit_key_type                             24.6s
    //   natural_key_decider_workflow                              18.9s
    //   natural_key_aggregate_handler_workflow                    11.4s
    //   natural_key_nullable_mapped_and_batched                    8.6s
    //   tenant_partitioned_natural_key_aggregate                   6.7s
    //   natural_key_read_aggregate                                 6.3s
    //   MultiStream.multi_stream_batched_fetches_with_natural_keys 5.0s
    //   natural_key_ambiguous_command                              3.2s
    //   MultiStream.multi_stream_batched_fetches                  35.9s   (not natural keys: here for balance)
    //   tenant_partitioned_aggregate_matrix                       16.2s   (not natural keys: here for balance)
    //                                                            ~445s    -> CIMartenNaturalKeys
    //   the rest of CIMartenDistribution's namespaces            ~448s    -> CIMartenDistribution
    //
    // CIMartenDistribution is its namespaces minus that class list, so a newly added class in one of them
    // still runs there. The prefix matcher appends '.', so each entry takes that class only (the
    // natural_key_load_matrix entry does not also take natural_key_load_matrix_with_conjoined_tenancy).

    AbsolutePath MartenTests => RootDirectory / "src" / "Persistence" / "MartenTests" / "MartenTests.csproj";

    AbsolutePath MartenSubscriptionTests =>
        RootDirectory / "src" / "Persistence" / "MartenSubscriptionTests" / "MartenSubscriptionTests.csproj";

    static readonly string[] MartenDistributionNamespaces =
    [
        "MartenTests.Distribution",
        "MartenTests.AggregateHandlerWorkflow",
        "MartenTests.AncillaryStores",
        "MartenTests.Requirements",
        "MartenTests.Sample"
    ];

    // GH-6163: carved out of MartenDistributionNamespaces by class, see the measured numbers above.
    static readonly string[] MartenNaturalKeysShard =
    [
        "MartenTests.AggregateHandlerWorkflow.natural_key_load_matrix",
        "MartenTests.AggregateHandlerWorkflow.natural_key_load_matrix_with_conjoined_tenancy",
        "MartenTests.AggregateHandlerWorkflow.natural_key_explicit_key_type",
        "MartenTests.AggregateHandlerWorkflow.natural_key_decider_workflow",
        "MartenTests.AggregateHandlerWorkflow.natural_key_aggregate_handler_workflow",
        "MartenTests.AggregateHandlerWorkflow.natural_key_nullable_mapped_and_batched",
        "MartenTests.AggregateHandlerWorkflow.tenant_partitioned_natural_key_aggregate",
        "MartenTests.AggregateHandlerWorkflow.natural_key_read_aggregate",
        "MartenTests.AggregateHandlerWorkflow.MultiStream.multi_stream_batched_fetches_with_natural_keys",
        "MartenTests.AggregateHandlerWorkflow.natural_key_ambiguous_command",
        "MartenTests.AggregateHandlerWorkflow.MultiStream.multi_stream_batched_fetches",
        "MartenTests.AggregateHandlerWorkflow.tenant_partitioned_aggregate_matrix"
    ];

    // "MartenTests.Persistence" also claims MartenTests.Persistence.Sagas, which is where most of that
    // subtree's tests live — the prefix match is on "MartenTests.Persistence." so both are covered.
    static readonly string[] MartenTenancyNamespaces =
    [
        "MartenTests.MultiTenancy",
        "MartenTests.TestHelpers",
        "MartenTests.ScheduledJobs",
        "MartenTests.Persistence",
        "MartenTests.Dcb"
    ];

    /// <param name="testFilter">Which slice of MartenTests this shard owns.</param>
    /// <param name="alsoSubscriptions">
    /// MartenSubscriptionTests is a single 12-test class, too small to shard and too small to justify a job
    /// of its own, so it rides along with the catch-all shard.
    /// </param>
    void runMartenShard(Func<WorkerTest, bool> testFilter, bool alsoSubscriptions = false)
    {
        AbsolutePath[] projects = alsoSubscriptions
            ? [MartenTests, MartenSubscriptionTests]
            : [MartenTests];

        BuildTestProjects(projects);
        StartDockerServices("postgresql");

        // workers: 1 and no postgresDatabasePerLane, deliberately. One database is active at a time —
        // that is the whole point of segmenting rather than lane-splitting. See the note above.
        RunTestProjects(projects.Select(x => x.ToString()).ToArray(), testFilter: testFilter);
    }

    /// <summary>
    /// Marten shard 1: multi-node agent distribution — the single most expensive namespace in the suite —
    /// plus the aggregate handler workflow tests and ancillary stores, less the classes
    /// <see cref="CIMartenNaturalKeys"/> takes.
    /// </summary>
    Target CIMartenDistribution => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var namespaces = includeNamespaces(MartenDistributionNamespaces);
            var notNaturalKeys = excludeNamespaces(MartenNaturalKeysShard);
            runMartenShard(t => namespaces(t) && notNaturalKeys(t));
        });

    /// <summary>
    /// Marten shard 4: the natural key matrices of AggregateHandlerWorkflow, plus two more of its classes for
    /// balance (GH-6163). See <see cref="MartenNaturalKeysShard"/>.
    /// </summary>
    Target CIMartenNaturalKeys => _ => _
        .ProceedAfterFailure()
        .Executes(() => runMartenShard(includeNamespaces(MartenNaturalKeysShard)));

    /// <summary>
    /// Marten shard 2: multi-tenancy (the second most expensive namespace, since it provisions tenant
    /// databases), the test helpers, scheduled jobs, saga persistence and DCB.
    /// </summary>
    Target CIMartenTenancy => _ => _
        .ProceedAfterFailure()
        .Executes(() => runMartenShard(includeNamespaces(MartenTenancyNamespaces)));

    /// <summary>
    /// Marten shard 3: everything not claimed by CIMartenDistribution or CIMartenTenancy — the root
    /// namespace, Bugs, Saga, and any newly added namespace, which lands here by default — plus
    /// MartenSubscriptionTests.
    /// </summary>
    Target CIMarten => _ => _
        .ProceedAfterFailure()
        .Executes(() => runMartenShard(
            excludeNamespaces([..MartenDistributionNamespaces, ..MartenTenancyNamespaces]),
            alsoSubscriptions: true));

    Target CIMySql => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var mySqlTests = RootDirectory / "src" / "Persistence" / "MySql" / "MySqlTests" / "MySqlTests.csproj";

            BuildTestProjects(mySqlTests);
            StartDockerServices("mysql");

            RunTestProject(mySqlTests);
        });

    Target CIOracle => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var oracleTests = RootDirectory / "src" / "Persistence" / "Oracle" / "OracleTests" / "OracleTests.csproj";

            BuildTestProjects(oracleTests);
            StartDockerServices("oracle");

            RunTestProject(oracleTests);
        });

    /// <summary>
    /// GH-6209. A message store built and filled by the published Wolverine 6.x packages, upgraded by 7.0, on every
    /// relational store. The tests build the 6.x seeder (src/Persistence/MessageStoreUpgrade/Wolverine6StoreSeeder,
    /// outside the solutions) themselves, restoring its 6.x packages from nuget.org.
    /// </summary>
    Target CIMessageStoreUpgrade => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var upgradeTests = RootDirectory / "src" / "Persistence" / "MessageStoreUpgrade" / "MessageStoreUpgradeTests" /
                               "MessageStoreUpgradeTests.csproj";

            BuildTestProjects(upgradeTests);
            StartDockerServices("postgresql", "sqlserver", "mysql", "oracle");

            RunTestProject(upgradeTests);
        });

    AbsolutePath EfCoreTests => RootDirectory / "src" / "Persistence" / "EfCoreTests" / "EfCoreTests.csproj";

    AbsolutePath EfCoreMultiTenancyTests => RootDirectory / "src" / "Persistence" / "EfCoreTests.MultiTenancy" /
                                            "EfCoreTests.MultiTenancy.csproj";

    /// <param name="framework">
    /// Which target framework the EF suites run on, or null to inherit <c>--framework</c>.
    /// EfCoreTests multi-targets net10.0;net11.0, but <c>Directory.Packages.props</c> holds EF Core on 10.x
    /// for both until Npgsql.EntityFrameworkCore.PostgreSQL 11 ships GA (GH-5134), so there is no separate
    /// EF Core 11 lane yet; CI passes <c>--framework net10.0</c> globally (tests.yml). See GH-4635.
    /// EfCoreTests.MultiTenancy is net10.0-only: its MultiTenancyCompliance base hosts through Alba,
    /// and Alba 9 has no net11.0 target.
    /// </param>
    void runEfCoreProjects(string framework, params AbsolutePath[] suites)
    {
        BuildTestProjectsWithFramework(framework, suites);
        // RabbitMQ is required by Bug_2588_ef_core_durable_outbox_with_conventional_routing,
        // which exercises EF Core + RabbitMQ conventional routing + durable outbox policy.
        // See GH-2588.
        StartDockerServices("postgresql", "sqlserver", "rabbitmq");

        RunTestProjects(suites.Select(x => (string)x).ToArray(), frameworkOverride: framework);
    }

    /// <summary>
    /// EfCoreTests. EfCoreTests.MultiTenancy runs in <see cref="CIEfCoreMultiTenancy" />: the pair ran right up
    /// against the 20 minute job cap in one job (EfCoreTests about 12 minutes, EfCoreTests.MultiTenancy about 8,
    /// plus build and container start) and was cancelled by it. See #3350.
    /// </summary>
    Target CIEfCore => _ => _
        .ProceedAfterFailure()
        .Executes(() => runEfCoreProjects(null, EfCoreTests));

    /// <summary>
    /// EfCoreTests.MultiTenancy on net10.0 (it has no net11.0 target), as its own matrix job so neither EF Core
    /// job comes near the 20 minute cap. See <see cref="CIEfCore" />.
    /// </summary>
    Target CIEfCoreMultiTenancy => _ => _
        .ProceedAfterFailure()
        .Executes(() => runEfCoreProjects("net10.0", EfCoreMultiTenancyTests));

    // ─── Transport CI Targets ──────────────────────────────────────────

    // ─── AWS CI Targets ────────────────────────────────────────────────
    //
    // CIAWS used to run the SQS project and then the SNS project back to back in a single job, which chronically
    // blew past the 20 minute job timeout on CI runners. It is now split three ways so the shards run as parallel
    // jobs. Measured locally (Release, net9.0 at the time, serial, LocalStack in docker):
    //
    //   whole SQS project  199 tests  6m27s   <- the real hog
    //   whole SNS project  118 tests  1m30s
    //
    // Within SQS, the wall-clock is concentrated in a handful of end-to-end classes (send_and_receive alone is
    // ~121s for 2 tests, end_to_end_with_named_broker ~60s for 1), while the four *SendingAndReceivingCompliance
    // batteries are ~93 tests / ~77s. Peeling the compliance batteries off into their own shard splits the project
    // into ~191s + ~77s of test time. CIAWS is retained as an aggregate so "./build.sh CIAWS" still runs everything.
    // See #3350.

    // The four batteries are named Buffered/Inline/Durable/PrefixedSendingAndReceivingCompliance, so a single
    // substring selects (and its negation excludes) all of them.
    static bool ComplianceBatteries(WorkerTest t) => t.DisplayName.Contains("SendingAndReceivingCompliance");
    static bool NotComplianceBatteries(WorkerTest t) => !ComplianceBatteries(t);

    AbsolutePath AmazonSqsTests => RootDirectory / "src" / "Transports" / "AWS" / "Wolverine.AmazonSqs.Tests" / "Wolverine.AmazonSqs.Tests.csproj";
    AbsolutePath AmazonSnsTests => RootDirectory / "src" / "Transports" / "AWS" / "Wolverine.AmazonSns.Tests" / "Wolverine.AmazonSns.Tests.csproj";

    void runAwsShard(AbsolutePath project, Func<WorkerTest, bool> testFilter = null)
    {
        BuildTestProjects(project);
        StartDockerServices("localstack", "postgresql");

        RunTestProject(project, testFilter: testFilter);
    }

    /// <summary>
    /// AWS shard 1: the SQS project, minus the sending/receiving compliance batteries.
    /// </summary>
    Target CIAWSSqs => _ => _
        .ProceedAfterFailure()
        .Executes(() => runAwsShard(AmazonSqsTests, NotComplianceBatteries));

    /// <summary>
    /// AWS shard 2: the SQS Buffered/Inline/Durable/Prefixed sending and receiving compliance batteries.
    /// </summary>
    Target CIAWSSqsCompliance => _ => _
        .ProceedAfterFailure()
        .Executes(() => runAwsShard(AmazonSqsTests, ComplianceBatteries));

    /// <summary>
    /// AWS shard 3: the whole SNS project, which is small enough not to need splitting.
    /// </summary>
    Target CIAWSSns => _ => _
        .ProceedAfterFailure()
        .Executes(() => runAwsShard(AmazonSnsTests));

    Target CIAWS => _ => _
        .ProceedAfterFailure()
        .DependsOn(CIAWSSqs, CIAWSSqsCompliance, CIAWSSns);

    /// <summary>
    /// GH-4833. WolverineFx.Bobcat and WolverineFx.Bobcat.Http. Their tests run on Marten until the
    /// in-memory prototyping store implements IEventStore (JasperFx/jasperfx#985). The HTTP suite is
    /// net10.0-only (Alba 9); frameworkFor picks that up from the project.
    /// </summary>
    Target CIBobcat => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Bobcat" / "Wolverine.Bobcat.Tests" / "Wolverine.Bobcat.Tests.csproj";
            var httpTests = RootDirectory / "src" / "Bobcat" / "Wolverine.Bobcat.Http.Tests" / "Wolverine.Bobcat.Http.Tests.csproj";
            // GH-5082: the store-only Critter Stack vocabulary moved here from Bobcat core, with its tests (Marten on
            // Postgres, Fisher on SQLite). [PostgresFact] never skips with CI=true, so a missing database fails.
            var storeOnlyTests = RootDirectory / "src" / "Bobcat" / "Bobcat.CritterStackScenario.Tests" / "Bobcat.CritterStackScenario.Tests.csproj";
            // GH-5082: the spec writer (write-specs), which moved here from bobcat import-event-model --specs
            var specWriterTests = RootDirectory / "src" / "Bobcat" / "Wolverine.Bobcat.EventModel.Tests" / "Wolverine.Bobcat.EventModel.Tests.csproj";

            // GH-6188: the sample suites that ran here (IncidentService, ProcessManagerViaHandlers, SagaFaults,
            // EventSourcedSagas, SagaWorkflows) moved to CritterStackSamples. Their framework checks stayed: the
            // event-sourced saga checks are in Wolverine.Bobcat.Tests (EventSourcedSagas/), the GH-5004 spec-manifest
            // check in Wolverine.Bobcat.Http.Tests (Incidents/).
            BuildTestProjects(tests, httpTests, storeOnlyTests, specWriterTests);

            // The store-agnostic specs (GH-4892, GH-4920, GH-4921) run on Marten, Polecat AND Fisher, and
            // Polecat needs SQL Server. Without it every Polecat fixture fails to start, which surfaced as a
            // NullReferenceException in DisposeAsync rather than as the connection failure it was.
            StartDockerServices("postgresql", "sqlserver");

            RunTestProjects([tests, httpTests, storeOnlyTests, specWriterTests]);
        });

    Target CIAzureEventHubs => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Transports" / "Azure" / "Wolverine.AzureEventHubs.Tests" / "Wolverine.AzureEventHubs.Tests.csproj";

            BuildTestProjects(tests);

            // The suite starts the Event Hubs emulator and its Azurite itself, with Testcontainers (EventHubsEmulator)
            StartDockerServices("postgresql");

            RunTestProject(tests);
        });

    Target CIKafka => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Transports" / "Kafka" / "Wolverine.Kafka.Tests" / "Wolverine.Kafka.Tests.csproj";

            BuildTestProjects(tests);
            StartDockerServices("kafka", "postgresql");

            RunTestProject(tests);
        });

    Target CIMQTT => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Transports" / "MQTT" / "Wolverine.MQTT.Tests" / "Wolverine.MQTT.Tests.csproj";

            BuildTestProjects(tests);
            StartDockerServices("postgresql", "sqlserver");

            RunTestProject(tests);
        });

    Target CINATS => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Transports" / "NATS" / "Wolverine.Nats.Tests" / "Wolverine.Nats.Tests.csproj";

            BuildTestProjects(tests);
            StartDockerServices("postgresql");

            RunTestProject(tests);
        });

    Target CIPubsub => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Transports" / "GCP" / "Wolverine.Pubsub.Tests" / "Wolverine.Pubsub.Tests.csproj";

            // Durable compliance fixtures persist through Marten/Postgres; the rest use the
            // Pub/Sub emulator started via docker compose. See #3191. GH-7078: the containers boot
            // while the project builds.
            LaunchDockerServices("gcp-pubsub", "postgresql");
            BuildTestProjects(tests);
            AwaitDockerServices("gcp-pubsub", "postgresql");

            RunTestProject(tests);
        });

    Target CIPulsar => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Transports" / "Pulsar" / "Wolverine.Pulsar.Tests" / "Wolverine.Pulsar.Tests.csproj";

            BuildTestProjects(tests);

            // The global partitioning topology forces durable mode on every slot, so that suite
            // needs a real message store. See #3467.
            //
            // GH-3799: Pulsar now comes from docker-compose rather than Testcontainers. The fixture's
            // [ModuleInitializer] starts a container per *process*, and the supervisor partitions this
            // project across worker processes (2-24 observed, plus a fresh process per retried test) —
            // so one job could ask Docker for that many concurrent Pulsar standalone brokers, an image
            // that is not small. One compose broker, started once and shared, is the whole fix.
            StartDockerServices("pulsar", "postgresql");

            // The fixture already honours these ("an already-running Pulsar wins") and they were set
            // nowhere. With them set, no worker process starts a container at all.
            Environment.SetEnvironmentVariable("WOLVERINE_PULSAR", "pulsar://localhost:6650");
            Environment.SetEnvironmentVariable("WOLVERINE_PULSAR_HTTP", "http://localhost:8080");

            RunTestProject(tests);
        });

    // Covers both halves of WolverineFx.Redis: the Streams transport and, since 6.32, the document and
    // saga persistence under Wolverine.Redis.Tests/Persistence. No new target and no redis-server
    // service, because RedisContainerFixture starts its own Redis via Testcontainers before Main and
    // the persistence suites take their address from it -- they skip cleanly if it is not there.
    Target CIRedis => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Transports" / "Redis" / "Wolverine.Redis.Tests" / "Wolverine.Redis.Tests.csproj";

            BuildTestProjects(tests);
            StartDockerServices("postgresql");

            RunTestProject(tests);
        });

    Target CIHttp => _ => _
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Http" / "Wolverine.Http.Tests" / "Wolverine.Http.Tests.csproj";

            BuildTestProjects(tests);
            StartDockerServices("postgresql");

            // Was a bare DotNetTest, which made this the only test target without the flaky-retry
            // harness -- so a single intermittent test failed the whole http workflow job, where
            // the same flake in CIRabbitMQ or CIMarten is retried and reported as flaky-but-passing.
            // It also missed the standard Category!=Flaky filter that RunTestProject applies.
            // See GH-3705.
            RunTestProject(tests);
        });

    /// <summary>
    /// The sample code in the documentation's tutorials (docs/tutorials), and the tests that run it, so a published
    /// sample that stops working fails a build. net10.0 only.
    /// </summary>
    Target CITutorialSamples => _ => _
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Samples" / "TutorialSamples" / "TutorialSamples.csproj";

            // RabbitMQ for the dead letter queue and concurrency tutorials, which show a broker's own behavior
            LaunchDockerServices("postgresql", "sqlserver", "rabbitmq");
            BuildTestProjectsWithFramework("net10.0", tests);
            AwaitDockerServices("postgresql", "sqlserver", "rabbitmq");

            RunTestProject(tests, frameworkOverride: "net10.0");
        });

    Target CIHttpAspVersioning => _ => _
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Http" / "Wolverine.Http.AspVersioning.Tests" / "Wolverine.Http.AspVersioning.Tests.csproj";

            BuildTestProjectsWithFramework("net10.0", tests);

            RunTestProject(tests, frameworkOverride: "net10.0");
        });

    // GH-5147: Wolverine.Http against ASP.NET Core 11 (CSRF default, async DataAnnotations, [ShortCircuit],
    // OpenAPI 3.2). Runs on both frameworks whatever --framework says, because the behaviour under test is
    // deliberately different between them. No database or broker.
    //
    // GH-6282: also the generated (Kiota) client sample's tests, which call a Wolverine.Http application through a
    // client generated from its OpenAPI document. Both frameworks too: the union endpoint is net11.0 only.
    Target CIHttpCompat => _ => _
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Http" / "Wolverine.Http.Compat.Tests" / "Wolverine.Http.Compat.Tests.csproj";
            var generatedClient = RootDirectory / "src" / "Samples" / "GeneratedClientSample" / "OrdersApi.Tests" / "OrdersApi.Tests.csproj";

            foreach (var framework in new[] { "net10.0", "net11.0" })
            {
                BuildTestProjectsWithFramework(framework, tests, generatedClient);
                RunTestProjects([tests, generatedClient], frameworkOverride: framework);
            }
        });

    // ─── RabbitMQ CI Targets ───────────────────────────────────────────
    //
    // Wolverine.RabbitMQ.Tests is sharded two ways by CLASS. As one job it ran 18:22 of the 20 minute cap on
    // main (run 47126586149, 2026-12-03: ~3.7m of build and docker, ~15.75m of tests for 655 tests) and was
    // cancelled at the cap on #6141. Per-class times from that run's log:
    //
    //   leader_election                               168.8s
    //   native_ack_global_partitioning_failover       129.5s
    //   Bugs.Bug_1716_weird_serialization_issue       120.5s   (not clustering: here for balance)
    //   leader_pinned_listener                         26.6s
    //   multi_node_exclusive_listener_failover         22.2s
    //   multi_node_exclusive_listener_recovery         12.0s
    //                                                 ~480s    -> CIRabbitMQCluster
    //   everything else                               ~465s    -> CIRabbitMQ
    //
    // CIRabbitMQ is the negation of the cluster list, so a newly added class always runs somewhere. The prefix
    // matcher appends '.', so each entry takes that class only.
    static readonly string[] RabbitMqClusterShard =
    [
        "Wolverine.RabbitMQ.Tests.leader_election",
        "Wolverine.RabbitMQ.Tests.native_ack_global_partitioning_failover",
        "Wolverine.RabbitMQ.Tests.Bugs.Bug_1716_weird_serialization_issue",
        "Wolverine.RabbitMQ.Tests.leader_pinned_listener",
        "Wolverine.RabbitMQ.Tests.multi_node_exclusive_listener_failover",
        "Wolverine.RabbitMQ.Tests.multi_node_exclusive_listener_recovery"
    ];

    void runRabbitMqShard(Func<WorkerTest, bool> testFilter)
    {
        var rabbitTests = RootDirectory / "src" / "Transports" / "RabbitMQ" / "Wolverine.RabbitMQ.Tests" / "Wolverine.RabbitMQ.Tests.csproj";

        // GH-7078: the containers boot while the project builds, as CITutorialSamples does: ~30 s per shard
        LaunchDockerServices("rabbitmq", "postgresql", "sqlserver");
        BuildTestProjects(rabbitTests);
        AwaitDockerServices("rabbitmq", "postgresql", "sqlserver");

        RunTestProject(rabbitTests, testFilter: testFilter);
    }

    /// <summary>
    /// RabbitMQ shard 1: everything except <see cref="RabbitMqClusterShard"/>.
    /// </summary>
    Target CIRabbitMQ => _ => _
        .ProceedAfterFailure()
        .Executes(() => runRabbitMqShard(excludeNamespaces(RabbitMqClusterShard)));

    /// <summary>
    /// RabbitMQ shard 2: leader election, multi-node failover and partitioning, plus Bug_1716 for balance.
    /// </summary>
    Target CIRabbitMQCluster => _ => _
        .ProceedAfterFailure()
        .Executes(() => runRabbitMqShard(includeNamespaces(RabbitMqClusterShard)));

    Target CICircuitBreaking => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var circuitTests = RootDirectory / "src" / "Transports" / "RabbitMQ" / "CircuitBreakingTests" / "CircuitBreakingTests.csproj";

            BuildTestProjects(circuitTests);
            StartDockerServices("rabbitmq", "postgresql");

            RunTestProject(circuitTests);
        });

    /// <summary>
    /// MessageRoutingTests live in src/Testing but exercise core routing precedence
    /// against a real RabbitMQ broker (the convention surface that matters in
    /// production). The PR #2596 PreregisterSenders regression that motivated this
    /// target is not catchable from CoreTests — it only manifests when conventional
    /// routing actually creates broker endpoints. Keep this in CI going forward so
    /// any future refactor that breaks routing precedence between Explicit /
    /// LocalRouting / MessageRoutingConventions fails fast on PRs.
    /// </summary>
    Target CIMessageRouting => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Testing" / "MessageRoutingTests" / "MessageRoutingTests.csproj";

            BuildTestProjects(tests);
            StartDockerServices("rabbitmq");

            RunTestProject(tests);
        });

    Target CICosmosDb => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var cosmosDbTests = RootDirectory / "src" / "Persistence" / "CosmosDbTests" / "CosmosDbTests.csproj";
            var leaderElectionTests = RootDirectory / "src" / "Persistence" / "LeaderElection" / "CosmosDbTests.LeaderElection" / "CosmosDbTests.LeaderElection.csproj";

            // GH-6951. The actor specifications put their slots on RabbitMQ
            LaunchDockerServices("rabbitmq");
            BuildTestProjects(cosmosDbTests, leaderElectionTests);
            AwaitDockerServices("rabbitmq");

            RunTestProjects([cosmosDbTests, leaderElectionTests]);
        });

    Target CIRavenDb => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var ravenDbTests = RootDirectory / "src" / "Persistence" / "RavenDbTests" / "RavenDbTests.csproj";
            var leaderElectionTests = RootDirectory / "src" / "Persistence" / "LeaderElection" / "RavenDbTests.LeaderElection" / "RavenDbTests.LeaderElection.csproj";

            // GH-6952. The actor specifications put their slots on RabbitMQ
            LaunchDockerServices("rabbitmq");
            BuildTestProjectsWithFramework("net10.0", ravenDbTests, leaderElectionTests);
            AwaitDockerServices("rabbitmq");

            RunTestProjects([ravenDbTests, leaderElectionTests], frameworkOverride: "net10.0");
        });

    /// <summary>
    /// GH-5603/5604/5605: Wolverine's Aspire hosting integrations (WolverineFx.Aspire.Hosting.*). Each test starts a
    /// sample AppHost through Aspire.Hosting.Testing, so the broker or emulator runs in a container Aspire starts
    /// on random host ports. No docker-compose service is needed or touched.
    /// </summary>
    Target CIAspireHosting => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Testing" / "Wolverine.Aspire.Hosting.Tests" / "Wolverine.Aspire.Hosting.Tests.csproj";

            BuildTestProjects(tests);

            RunTestProject(tests);
        });

    Target CIGrpc => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Wolverine.Grpc.Tests" / "Wolverine.Grpc.Tests.csproj";

            BuildTestProjects(tests);

            RunTestProject(tests);
        });

    /// <summary>
    /// The SignalR transport's tests were in no workflow until GH-7089, so nothing noticed that a message received over
    /// SignalR could not be stored. They host their own hubs on Kestrel and keep envelopes in SQLite: no container.
    /// </summary>
    Target CISignalR => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Transports" / "SignalR" / "Wolverine.SignalR.Tests" / "Wolverine.SignalR.Tests.csproj";

            BuildTestProjects(tests);

            RunTestProject(tests);
        });

    /// <summary>
    /// TracingTests asserts that correlation and causation IDs survive an HTTP invoke, a local
    /// message, a TCP hop and two RabbitMQ subscribers -- the OpenTelemetry plumbing no unit test
    /// covers. It had rotted to the point of not compiling (GH-3704), because nothing built it: it
    /// was outside wolverine.slnx *and* outside every CI target. It is in the solution now, and this
    /// target keeps it honest by actually running it.
    /// </summary>
    Target CIOtel => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var tests = RootDirectory / "src" / "Testing" / "OpenTelemetry" / "TracingTests" / "TracingTests.csproj";

            BuildTestProjects(tests);
            StartDockerServices("rabbitmq");

            RunTestProject(tests);
        });

    /// <summary>
    /// GH-3779 / GH-3781. <c>SlowTests</c> has never run in <b>any</b> CI workflow — no job, no Nuke
    /// target — even though it holds the only real-host reproductions of the GH-3753 agent
    /// assignment chain (<c>SlowTests/Agents</c>: three multi-node classes over a 480-agent universe).
    /// A reproduction nothing runs is a reproduction that rots, and GH-3781 is exactly what it caught
    /// the moment anyone did run it: a Balanced-mode host that would not finish <c>StopAsync</c>.
    ///
    /// <para>Postgres and RabbitMQ are the infrastructure the project needs — the SqlServer and Kafka
    /// project references are transitive, and nothing here opens either. RabbitMQ arrived with GH-3713's
    /// five-node webhook flood, whose message path is the broker and whose Postgres usage is node
    /// coordination only.</para>
    ///
    /// <para>This is deliberately one unsharded job to begin with: the point is to <i>measure</i> what
    /// the suite costs on a hosted runner, against the same 20 minute cap every other job answers to.
    /// If it does not fit, the answer is to shard it the way CIMarten and CIPolecat were sharded (see
    /// #3350), balanced on the measured per-class durations this job prints — not to raise the cap.</para>
    /// </summary>
    Target CISlowTests => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var slowTests = RootDirectory / "src" / "Testing" / "SlowTests" / "SlowTests.csproj";

            // The agent scale classes are wall-clock bound, so overlap the container boot with the
            // compile rather than paying them serially.
            //
            // RabbitMQ joined the list with GH-3713's webhook flood reproduction: its message path is the
            // broker, and Postgres is there only as the cluster's node registry.
            LaunchDockerServices("postgresql", "rabbitmq");
            BuildTestProjects(slowTests);
            AwaitDockerServices("postgresql", "rabbitmq");

            RunTestProject(slowTests);
        });

    // ─── AOT Smoke ──────────────────────────────────────────────────────
    //
    // Builds the Wolverine.AotSmoke project, which sets IsAotCompatible=true +
    // TrimMode=full + WarningsAsErrors for IL2026/IL2046/IL2055/IL2065/IL2067/
    // IL2070/IL2072/IL2075/IL2090/IL2091/IL2111/IL3050/IL3051. If any change
    // adds a [RequiresDynamicCode] / [RequiresUnreferencedCode] dependency to a
    // Wolverine API that the smoke exercises (Envelope, WolverineOptions,
    // DeliveryOptions, the scheduling helpers, etc.), the build fails with the
    // specific warning code and call chain pinpointing the regression.
    //
    // Also runs the smoke binary end-to-end as a sanity check that the
    // exercised surfaces don't just compile but actually work.
    //
    // Companion smoke project Wolverine.AotSmoke.Static (added in #2746
    // sub-PR I) covers the static-load contract: it boots under
    // TypeLoadMode.Static + AssertAllPreGeneratedTypesExist + a sentinel
    // IAssemblyGenerator that throws on any runtime compilation. If the
    // committed pre-gen under that project's Internal/Generated/ drifts
    // or the static-load path silently falls back to Roslyn, the smoke
    // binary exits non-zero with a clear diagnostic.
    //
    // GH-4810. Every lane runs, even after one has failed, and the target reports ALL of them at the end.
    //
    // This used to be one inline sequence of AssertZeroExitCode() calls, so it stopped at the first
    // failure and the lanes after it never published. That is not a theoretical cost: it is the literal
    // explanation in GH-4825's report -- "each one appears once the previous one is worked around" -- three
    // distinct bugs discovered one per publish cycle, because nothing could report more than one per run.
    //
    // Cheapest-first, so a breakage in core fails fast before an ILC-expensive store lane spends minutes
    // proving the same thing.
    Target CIAotSmoke => _ => _
        .ProceedAfterFailure()
        .OnlyWhenDynamic(() => gateExtraSelected(nameof(CIAotSmoke)))
        .Executes(() => runOrJoinExtra(nameof(CIAotSmoke), ciAotSmoke));

    /// <summary>The work of <see cref="CIAotSmoke"/>, apart from the target, so LocalGate can start it beside the
    /// suites' tail and the target then only waits for it (build/LocalGateExtras.cs).</summary>
    Action ciAotSmoke => () =>
        {
            var failures = new List<string>();

            // The two CoreCLR smokes. They never leave the JIT, which is exactly how every Native AOT
            // startup crash in GH-4287 shipped unseen -- GetReferencedAssemblies() throwing, the stack walk
            // with no frame metadata, and Activator.CreateInstance over trimmed closed generics all behave
            // fine here. Kept because they are seconds each and still catch ordinary bootstrap breaks.
            lane(failures, "Wolverine.AotSmoke", () => runJitAotSmoke("Wolverine.AotSmoke"));
            lane(failures, "Wolverine.AotSmoke.Static", () => runJitAotSmoke("Wolverine.AotSmoke.Static"));

            // GH-4230. Runs as well as builds: the schema generation this gates fails by returning an
            // empty schema rather than by throwing, so a build-only check would pass over exactly the
            // regression it exists to catch.
            lane(failures, "Wolverine.AI.AotSmoke", () => runJitAotSmoke("Wolverine.AI.AotSmoke"));

            // ─── GH-4810: the startup close census ───
            //
            // The JIT half's real gate. Runs every container-free smoke plus the JIT-only shape zoo under an
            // in-process EventPipe trace and fails on any generic closed reflectively at startup that
            // build/aot-startup-closes.txt does not list with a reason. Seconds, not ILC minutes, and every
            // close is reported at once -- the native lanes below only ever show the first one that crashes.
            lane(failures, "Startup close census", runStartupCloseCensus);

            // ─── GH-6393: ReadyToRun on net11.0, with runtime-async ───
            //
            // Wolverine's net11.0 assemblies are compiled with runtime-async, which JasperFx, Marten, Polecat and
            // Fisher turned off because crossgen2 failed on it during PublishReadyToRun (jasperfx#1338, marten#6222).
            // Wolverine's pass, so they stay on; this lane fails the moment crossgen2 rejects one of them.
            lane(failures, "Wolverine.AotSmoke.ReadyToRun", runReadyToRunLane);

            // ─── AOT smoke #3 (GH-4287): the first REAL native image ───
            //
            // Does a real PublishAot and executes the produced binary, asserting the full boot plus one
            // dispatched message. The pinned JasperFx (2.63.1+) carries the jasperfx#742 bootstrap guard,
            // so any regression here fails the lane outright.
            lane(failures, "Wolverine.AotSmoke.Publish",
                () => runNativeAotLane("Wolverine.AotSmoke.Publish", "aot-publish"));

            // ─── AOT smoke #4 (GH-4778): the HTTP entry path ───
            //
            // Every lane above references Wolverine.csproj alone, so HttpGraph.DiscoverEndpoints -- the
            // frame at the top of the stack traces in GH-4752 and GH-4778 both -- never executed in a
            // native image here. That is why this class of bug kept arriving from users' production
            // publishes instead of from CI.
            //
            // Boots Wolverine.Http through MapWolverineEndpoints with an endpoint whose return type
            // implements IResponseAware, and serves one request. Without the rooting block
            // HttpEndpointRegistryCodeFile emits, this does NOT crash: the registry is trimmed, the
            // fallback scan finds nothing in a native image, and the host boots clean having discovered
            // ZERO endpoints. Hence the smoke's own vacuity guard -- it asserts ConfigureResponse actually
            // ran, which is the only thing that distinguishes a working API from a silently empty one.
            lane(failures, "Wolverine.AotSmoke.Http",
                () => runNativeAotLane("Wolverine.AotSmoke.Http", "aot-http"));

            // ─── AOT smoke #5 (GH-4805): the STORE-BACKED lane ───
            //
            // The gap GH-4765 was filed over. Every lane above references Wolverine.csproj or
            // Wolverine.Http alone, so until this one no native image in CI had ever executed a chain that
            // a PERSISTENCE package composed -- which is why this whole class of bug reached us from
            // users' production publishes (GH-4752, GH-4778, the EF Core frames in #4803, and the three
            // separate saga blockers in GH-4805).
            //
            // Sqlite-backed, so it costs a runner nothing: a file, no server, no container. It drives a
            // Guid-keyed saga through start and advance and asserts the saga actually handled the second
            // message -- the vacuity guard matters, because an earlier revision of this smoke booted
            // perfectly while the saga never ran at all.
            //
            // GH-7093: and an actor with OnActivated and OnPassivating methods, taken out of memory and brought
            // back. The code that calls those methods belongs to no handler chain, so nothing else here covers it.
            lane(failures, "Wolverine.AotSmoke.Saga",
                () => runNativeAotLane("Wolverine.AotSmoke.Saga", "aot-saga"));

            // ─── AOT smoke #7 (GH-4825): the FISHER-backed HTTP lane ───
            //
            // Two of GH-4825's failures are in Wolverine itself and reach any store that returns side
            // effects from a handler or an endpoint -- SideEffectPolicy losing an op interface's Execute
            // metadata, and HttpChain closing its own Applier<T> over a Results<Ok<T>, ProblemHttpResult>
            // return type. IStartStream, IPolecatOp and IFisherOp are three unrelated interfaces in three
            // packages and the rooting block is emitted per application, so proving a fix against one
            // store says nothing about the others.
            //
            // Before the Marten lane below because it needs no container at all.
            lane(failures, "Wolverine.AotSmoke.Fisher",
                () => runNativeAotLane("Wolverine.AotSmoke.Fisher", "aot-fisher"));

            // ─── AOT smoke #6 (GH-4825): the MARTEN-backed HTTP lane ───
            //
            // No lane above references Wolverine.Marten, so a Marten-backed application was the one shape
            // no native image in CI had booted. Three startup failures reached 6.46 that way, each masked
            // by the one before it -- see the note at the top of this target, which is why they could only
            // be found one per run: SideEffectPolicy losing IStartStream's Execute method,
            // HttpChain+Applier<T> closed over a Results<Ok<T>, ProblemHttpResult> return type, and Marten
            // unable to find Envelope.Id. The lane asserts the stream really was started, so a host that
            // boots while silently dropping the side effect still fails.
            //
            // GH-6569. Also the shapes of a real Native AOT application that no lane had -- [WriteAggregate] and
            // [ReadAggregate] over an inline snapshot, Validate, malformed bodies, [Entity], CreationResponse<T> and
            // AcceptResponse, a cascade through a durable local queue with a source generated serializer -- and it is
            // published with every trim and AOT warning reported, for the strict lane below.
            IReadOnlyCollection<Output> strictPublish = null;
            lane(failures, "Wolverine.AotSmoke.Marten", () =>
            {
                StartDockerServices("postgresql");
                strictPublish = publishNativeAotLane("Wolverine.AotSmoke.Marten", "aot-marten",
                    "-p:WolverineAotStrictWarnings=true");
                runNativeAotBinary("Wolverine.AotSmoke.Marten", "aot-marten");
            });

            // ─── GH-6569: the strict lane ───
            //
            // Every native lane suppresses trim analysis, so ILC's verdict on Wolverine's own code was never read: the
            // IL2111 the generated HttpAotRoots raised once per endpoint (GH-6567) and two suppressions naming the
            // wrong IL code (GH-6568) shipped in every Wolverine.Http publish and were found by a user. This reads the
            // Marten lane's publish, made with TrimmerSingleWarn=false so each warning names its member, and fails on
            // any warning whose origin is Wolverine's source or the Internal.Generated code it writes. Warnings from
            // dependencies (JasperFx, Marten, Weasel, System.Linq.Dynamic.Core, ...) and the smoke application's own
            // code are listed, not failed on.
            lane(failures, "Strict trim/AOT warnings (Wolverine.AotSmoke.Marten publish)", () =>
            {
                if (strictPublish == null)
                {
                    throw new Exception("The Wolverine.AotSmoke.Marten publish did not complete, so there are no warnings to read");
                }

                var classified = AotWarnings.Classify(strictPublish.Select(x => x.Text),
                    (RootDirectory / "src").ToString().TrimEnd('/', '\\') + "/");
                var description = AotWarnings.Describe(classified);
                Log.Information("Strict trim/AOT warnings:{NewLine}{Description}", Environment.NewLine, description);

                if (classified.Wolverine.Count > 0)
                {
                    throw new Exception(
                        $"{classified.Wolverine.Count} trim/AOT warning(s) originate in Wolverine's own source or generated code:{Environment.NewLine}{description}");
                }
            });

            // ─── AOT smoke #8 (GH-4825): the POLECAT-backed HTTP lane ───
            //
            // The SQL Server twin of the Marten lane. It was held back until JasperFx/polecat#733 (DocumentStore's
            // constructor closing RawIdAccessors<DeadLetterEvent, Guid> with MakeGenericMethod, which no rooting can
            // reach) shipped in Polecat 6.0.0. Turned on by GH-6447. Unlike the other lanes it is not built with
            // InvariantGlobalization: SqlClient refuses to open a connection in that mode.
            lane(failures, "Wolverine.AotSmoke.Polecat", () =>
            {
                StartDockerServices("sqlserver");
                runNativeAotLane("Wolverine.AotSmoke.Polecat", "aot-polecat");
            });

            if (failures.Count > 0)
            {
                throw new Exception(
                    $"{failures.Count} of the Native AOT smoke lanes failed:{Environment.NewLine}" +
                    string.Join(Environment.NewLine, failures.Select(x => "  " + x)) +
                    $"{Environment.NewLine}{Environment.NewLine}Each lane's own output is above, in the order they ran.");
            }
        };

    /// <summary>
    ///     Run one AOT smoke lane, recording a failure instead of aborting the target.
    /// </summary>
    /// <remarks>
    ///     GH-4810. The first line of the exception message is what goes in the summary -- a publish
    ///     failure's message is the whole MSBuild log otherwise, and the useful detail is already in the
    ///     lane's own streamed output.
    /// </remarks>
    static void lane(List<string> failures, string name, Action run)
    {
        try
        {
            run();
        }
        catch (Exception e)
        {
            var firstLine = e.Message.Trim().Split('\n', 2)[0].Trim();
            failures.Add($"{name} -- {firstLine}");
            Log.Error("Native AOT lane {Lane} FAILED: {Message}", name, firstLine);
        }
    }

    /// <summary>
    ///     Build and run one <c>src/Testing/&lt;name&gt;</c> smoke on CoreCLR. Not a native image — these
    ///     catch ordinary bootstrap breaks, and cost seconds rather than ILC minutes.
    /// </summary>
    void runJitAotSmoke(string projectName)
    {
        var project = RootDirectory / "src" / "Testing" / projectName / $"{projectName}.csproj";

        DotNet($"build {project} --configuration {Configuration} --framework net10.0");
        DotNet($"run --project {project} --no-build --configuration {Configuration} --framework net10.0");
    }

    /// <summary>
    ///     GH-4810. The smokes the startup close census runs: every AOT smoke that boots without a container,
    ///     plus <c>Wolverine.AotSmoke.Zoo</c>, which exists only to carry shapes no native lane has.
    /// </summary>
    static string[] CloseCensusSmokes =>
    [
        "Wolverine.AotSmoke.Static",
        "Wolverine.AotSmoke.Publish",
        "Wolverine.AotSmoke.Http",
        "Wolverine.AotSmoke.Saga",
        "Wolverine.AotSmoke.Fisher",
        "Wolverine.AotSmoke.Zoo"
    ];

    /// <summary>
    ///     GH-4810. Runs <see cref="CloseCensusSmokes" /> under the startup close census on their own, without
    ///     the native lanes: <c>./build.sh AotCloseCensus</c>.
    /// </summary>
    Target AotCloseCensus => _ => _
        .Executes(runStartupCloseCensus);

    /// <summary>
    ///     GH-4810. Build each census smoke on CoreCLR, run it under an in-process EventPipe session, and compare
    ///     the reflective closes it performed with <c>build/aot-startup-closes.txt</c>. See
    ///     <see cref="StartupCloseCensus" />.
    /// </summary>
    void runStartupCloseCensus()
    {
        var census = StartupCloseCensus.ReadCensus(RootDirectory / StartupCloseCensus.CensusFile);
        var traces = TemporaryDirectory / "aot-close-census";
        var runs = new List<StartupCloseCensus.SmokeCensus>();

        foreach (var smoke in CloseCensusSmokes)
        {
            var project = RootDirectory / "src" / "Testing" / smoke / $"{smoke}.csproj";
            DotNet($"build {project} --configuration {Configuration} --framework net10.0");

            var dll = RootDirectory / "src" / "Testing" / smoke / "bin" / Configuration.ToString() / "net10.0" / $"{smoke}.dll";
            var run = StartupCloseCensus.Run(smoke, dll, RootDirectory, traces);
            runs.Add(run);

            Log.Information("{Smoke}: exit {ExitCode}, {Loads} generic type loads, {Closes} reflective closes at Critter Stack call sites",
                smoke, run.ExitCode, run.GenericTypeLoads, run.Closes.Count);
            foreach (var close in run.Closes)
            {
                Log.Information("    {Open} | {Caller}   ({Closed})", close.OpenGeneric, close.Caller, close.ClosedType);
            }
        }

        var failures = StartupCloseCensus.Compare(runs, census);
        if (failures.Count > 0)
        {
            throw new Exception(
                $"The startup close census failed:{Environment.NewLine}" +
                string.Join(Environment.NewLine, failures.Select(x => "  " + x)) +
                $"{Environment.NewLine}{Environment.NewLine}{StartupCloseCensus.Guidance}");
        }

        Log.Information("The startup close census matches {File} across {Count} smokes", StartupCloseCensus.CensusFile,
            runs.Count);
    }

    /// <summary>
    ///     GH-6393. Publish Wolverine.AotSmoke.ReadyToRun for net11.0 with PublishReadyToRun and run it. The
    ///     publish fails if crossgen2 rejects a Wolverine assembly; the run asserts the images really are
    ///     ReadyToRun with runtime-async methods in them.
    /// </summary>
    void runReadyToRunLane()
    {
        const string projectName = "Wolverine.AotSmoke.ReadyToRun";
        var project = RootDirectory / "src" / "Testing" / projectName / $"{projectName}.csproj";
        var output = RootDirectory / "src" / "Testing" / projectName / "bin" / "ready-to-run";

        DotNet(
            $"publish {project} --configuration {Configuration} --framework net11.0 --use-current-runtime --self-contained false -p:PublishReadyToRun=true --output {output}");

        var binaryName = EnvironmentInfo.IsWin ? $"{projectName}.exe" : projectName;
        ProcessTasks.StartProcess(output / binaryName, "expect-ready-to-run", workingDirectory: RootDirectory)
            .AssertZeroExitCode();
    }

    /// <summary>
    ///     Publish one <c>src/Testing/&lt;name&gt;</c> project as a REAL native image and run it, throwing
    ///     on a non-zero exit code.
    /// </summary>
    void runNativeAotLane(string projectName, string outputFolder)
    {
        publishNativeAotLane(projectName, outputFolder);
        runNativeAotBinary(projectName, outputFolder);
    }

    /// <summary>
    ///     Publish one <c>src/Testing/&lt;name&gt;</c> project as a REAL native image, returning the publish output
    ///     (GH-6569: the strict lane reads its warnings).
    /// </summary>
    IReadOnlyCollection<Output> publishNativeAotLane(string projectName, string outputFolder, string extraArguments = "")
    {
        var project = RootDirectory / "src" / "Testing" / projectName / $"{projectName}.csproj";
        var output = RootDirectory / "src" / "Testing" / projectName / "bin" / outputFolder;

        return DotNet(
            $"publish {project} --configuration {Configuration} --framework net10.0 --use-current-runtime --output {output} {extraArguments}".TrimEnd());
    }

    void runNativeAotBinary(string projectName, string outputFolder)
    {
        var output = RootDirectory / "src" / "Testing" / projectName / "bin" / outputFolder;
        var binaryName = EnvironmentInfo.IsWin ? $"{projectName}.exe" : projectName;
        ProcessTasks.StartProcess(output / binaryName, workingDirectory: RootDirectory)
            .AssertZeroExitCode();
    }

    // ─── Codegen drift gate ────────────────────────────────────────────
    //
    // GH-4421. Wolverine commits the output of `codegen write` for a handful of projects, and until
    // JasperFx 2.69.2 nothing could tell a real change in that output from noise: jasperfx#832 walked
    // an ImHashMap keyed by Frame, and Frame does not override GetHashCode, so that walk followed
    // per-process IDENTITY hash codes and two arrangements of the same logical method emitted the same
    // statements in a different order. A byte comparison over the committed files was therefore
    // worthless as a gate. That order is stable now, which is the whole reason this target can exist.
    //
    // Two mechanics it exists to get right, both of which cost real time to find:
    //
    //   1. `codegen write` writes relative to the PROCESS WORKING DIRECTORY for a plain console host,
    //      not to the project folder. Run as `dotnet run --project X` from the repo root it silently
    //      produces an `Internal/Generated` tree at the ROOT and leaves X's committed output
    //      untouched -- a gate written that way passes while comparing nothing. Each project is
    //      therefore run with its own directory as the working directory. Web hosts resolve their
    //      content root to the project directory and are unaffected, which is what makes this easy
    //      to miss: four of the six projects here would have looked fine either way.
    //
    //   2. The verdict is `git status --porcelain`, which reports ADDED and DELETED as well as
    //      modified. Both of those matter, because a generated type name carries a hash of the
    //      message type's full name: a renamed or moved message type emits a NEW file and orphans the
    //      old one instead of modifying anything in place. That is exactly how ConsoleApp's committed
    //      pre-gen had gone stale by six files before this gate existed.
    //
    // Deliberately NOT covered, so the reach of this gate is honest:
    //   - The six projects whose committed output has no reachable `codegen write` CLI at all
    //     (CoreTests, Wolverine.Http.Tests, RavenDbTests, CosmosDbTests and EfCoreTests). They are test libraries, or hosts that never hand off to
    //     RunJasperFxCommands, so there is no command to run and nothing to compare against.
    //   - StartupStyleTarget. Regenerating it today DELETES both of its committed endpoint files and
    //     emits an empty registry, because its Startup-class host hands off to RunJasperFxCommands on
    //     the Host builder and the web pipeline that MapWolverineEndpoints runs inside is never built
    //     during the command, so no HTTP chains are discovered. That is a bug to fix, not drift to
    //     gate on, and gating it would only pin the broken output in place.
    //
    // This target REWRITES the working tree. On a red run the regenerated files are left in place on
    // purpose so the diff can be read; `git checkout -- .` puts them back.
    /// <summary>
    /// The projects whose committed <c>codegen write</c> output <see cref="CICodegenDrift"/> regenerates and
    /// compares, repository-relative. A property rather than a field: GateExtras (build/LocalGate.cs) reads it as
    /// the drift gate's inputs, and static field initializers in different partial files run in no set order.
    /// </summary>
    static string[] CodegenDriftProjects =>
    [
        "src/Testing/ConsoleApp",
        "src/Testing/Wolverine.AotSmoke.Static",
        "src/Testing/Wolverine.AotSmoke.Publish",
        // GH-4778. Its committed pre-gen is what CIAotSmoke's native HTTP lane runs, so it has to
        // be held to the same freshness gate as the rest -- a stale tree here would make that lane
        // assert against generated code nobody has regenerated since the emitters changed.
        "src/Testing/Wolverine.AotSmoke.Http",
        // GH-4805. Same reasoning, and this one finally gives the drift gate a SAGA: it is the
        // first project here whose committed output contains a saga chain, so the saga emission
        // is byte-compared from now on. Before it, GH-4765's and GH-4803's rooting changes both
        // came out identical across every project in this list because none of them had one.
        "src/Testing/Wolverine.AotSmoke.Saga",
        // GH-4825. Their committed pre-gen is what the store-backed native lanes run, and the
        // rooting block is the part of that output this issue changed -- these three are the only
        // projects here whose emitted roots cover a side effect or an IEndpointMetadataProvider
        // resource type at all. A project whose output nothing regenerates is exactly how the
        // committed pre-gen went stale by six files before this gate existed.
        "src/Testing/Wolverine.AotSmoke.Marten",
        "src/Testing/Wolverine.AotSmoke.Polecat",
        "src/Testing/Wolverine.AotSmoke.Fisher",
        // GH-4810. The startup close census's shape zoo runs on this committed pre-gen in TypeLoadMode.Static,
        // so a stale tree would have the census observe generated code nobody has regenerated.
        "src/Testing/Wolverine.AotSmoke.Zoo",
        "src/Http/CodeGenTarget",
        "src/Http/StaticCodeGenDemonstrator",
        "src/Http/DeepMiddlewareUsage"
    ];

    Target CICodegenDrift => _ => _
        // Under LocalGate (GH-5125) the two codegen gates run in one tree: CICodegenTest wipes
        // ConsoleApp's generated code, and this regenerates it, so this goes second.
        .After(CICodegenTest)
        // --affected (build/AffectedGate.cs): only when the change reaches a project it regenerates
        .OnlyWhenDynamic(() => gateExtraSelected(nameof(CICodegenDrift)))
        .Executes(() =>
        {
            // ConsoleApp configures RabbitMQ, and DeepMiddlewareUsage configures Marten against
            // Postgres. `codegen write` compiles the handler graph without ever starting the host, so
            // neither is strictly contacted -- but both containers are cheap, and their absence would
            // make this gate flaky instead of red if that ever stops being true. GH-4825 adds sqlserver
            // for the same reason, for Wolverine.AotSmoke.Polecat.
            StartDockerServices("postgresql", "rabbitmq", "sqlserver");

            var projects = CodegenDriftProjects.Select(x => RootDirectory / x).ToArray();

            foreach (var project in projects)
            {
                DotNet($"build {project} --configuration {Configuration} --framework net10.0");
            }

            foreach (var project in projects)
            {
                // Wipe first. `codegen write` overwrites and adds but never deletes, so an orphan left
                // behind by a renamed message type would survive the regeneration and hide from the
                // comparison below -- the exact failure this gate is meant to catch.
                var generated = Path.Combine(project, "Internal", "Generated");
                if (Directory.Exists(generated))
                {
                    Directory.Delete(generated, true);
                }

                ProcessTasks
                    .StartProcess("dotnet",
                        $"run --configuration {Configuration} --framework net10.0 --no-build -- codegen write",
                        workingDirectory: project)
                    .AssertZeroExitCode();
            }

            var status = ProcessTasks.StartProcess("git", "status --porcelain",
                workingDirectory: RootDirectory, logOutput: false);
            status.AssertZeroExitCode();

            var drift = status.Output
                .Select(x => x.Text)
                .Where(line => !string.IsNullOrWhiteSpace(line) && line.Contains("Internal/Generated"))
                .Where(line => !differsOnlyInAssemblyVersions(line))
                .OrderBy(x => x)
                .ToArray();

            if (drift.Length > 0)
            {
                throw new Exception(
                    $"The committed code generation output is {drift.Length} file(s) out of date with what `codegen write` emits:{Environment.NewLine}" +
                    string.Join(Environment.NewLine, drift.Select(x => "  " + x.Trim())) +
                    $"{Environment.NewLine}{Environment.NewLine}Regenerate by running `dotnet run -- codegen write` FROM EACH PROJECT'S OWN DIRECTORY (a plain console host writes relative to the working directory, not the project folder) and commit the result. A status letter of A or D is as real as M: a renamed message type changes the hash in the generated type name, which adds a file and orphans another.");
            }

            Log.Information("The committed code generation output for all {Count} projects matches `codegen write`",
                projects.Length);
        });

    /// <summary>
    ///     A generated F# file that differs from the committed one only in the <c>Version=</c> of its assembly-qualified type
    ///     names is not drift. The F# HTTP endpoint registry names endpoint types by <c>AssemblyQualifiedName</c> (F#'s
    ///     <c>typeof&lt;&gt;</c> cannot name module types), which carries the assembly version, so every Wolverine version
    ///     bump changed the file without changing what it does; the C# registry uses <c>typeof()</c> and has no stamp to
    ///     drift. Such a file is put back as committed, so a green run still leaves the tree as it was.
    /// </summary>
    static bool differsOnlyInAssemblyVersions(string statusLine)
    {
        // Porcelain v1: "XY path". Only a modified F# file can be a version-stamp-only change
        if (statusLine.Length < 4 || statusLine[1] != 'M' && statusLine[0] != 'M') return false;
        var path = statusLine[3..].Trim();
        if (!path.EndsWith(".fs", StringComparison.Ordinal)) return false;

        var committed = ProcessTasks.StartProcess("git", $"show HEAD:{path}", workingDirectory: RootDirectory, logOutput: false);
        committed.WaitForExit();
        if (committed.ExitCode != 0) return false;

        static string withoutVersions(string text) =>
            System.Text.RegularExpressions.Regex.Replace(text.Replace("\r\n", "\n"), @"Version=\d+(\.\d+){1,3}", "Version=*");

        var before = withoutVersions(string.Join("\n", committed.Output.Select(x => x.Text)));
        var after = withoutVersions(string.Join("\n", File.ReadAllLines(RootDirectory / path)));
        if (before != after) return false;

        Log.Information("Ignoring a version-stamp-only change to {Path}; restoring the committed file", path);
        ProcessTasks.StartProcess("git", $"checkout -- {path}", workingDirectory: RootDirectory).AssertZeroExitCode();
        return true;
    }

    // GH-4486. `codegen test` (JasperFx's TryBuildAndCompileAll) is what applications use as the PR gate
    // on their pre-generated code, and nothing in this repo ran it against a project with message
    // handlers. The drift gate above runs `codegen write`; the AotSmoke projects run `publish`. So when
    // GH-4426 taught HandlerRegistryCodeFile to root every generated handler by NAME through AotRoots, and
    // jasperfx#227 had already made `codegen test` compile each file into its own assembly, the two
    // collided into a CS0234 for every handler -- and it shipped in 6.37.0 and survived two more releases
    // with a fully green CI.
    //
    // The ordering below is the whole gate, and getting it wrong makes this prove nothing:
    //
    //   Wipe Internal/Generated, THEN build, THEN run `codegen test`.
    //
    // Build before the wipe (which is what the drift gate does, deliberately, for its own purposes) and
    // the application assembly still carries the previously generated types. The in-memory compile then
    // resolves every AotRoots name against them and passes no matter what -- the exact reason the
    // reporter's own `codegen test` went green whenever `codegen write` + build had run first.
    //
    // ConsoleApp alone, because it is the shape that broke: a plain console host with message handlers
    // that hands off to RunJasperFxCommands. The HTTP projects were never affected -- an HTTP-only app's
    // AotRoots root only the registry itself, which is in the same file.
    //
    // Like the drift gate, this REWRITES the working tree by design. CI checkouts are disposable;
    // locally, `git checkout -- .` puts the generated tree back.
    Target CICodegenTest => _ => _
        // Under LocalGate (GH-5125) the two codegen gates run last, after the other gates that are not
        // test hosts, and this one before CICodegenDrift.
        .After(CICommandLineSmoke, CIAotSmoke, BobcatSamples)
        .ProceedAfterFailure()
        .OnlyWhenDynamic(() => gateExtraSelected(nameof(CICodegenTest)))
        .Executes(() =>
        {
            // ConsoleApp configures RabbitMQ. `codegen test` compiles the handler graph without starting
            // the host, so it is not strictly contacted -- same reasoning as the drift gate.
            StartDockerServices("rabbitmq");

            var project = RootDirectory / "src" / "Testing" / "ConsoleApp";

            var generated = Path.Combine(project, "Internal", "Generated");
            if (Directory.Exists(generated))
            {
                Directory.Delete(generated, true);
            }

            // AFTER the wipe, so the assembly under test genuinely has no generated types in it.
            DotNet($"build {project} --configuration {Configuration} --framework net10.0");

            // From the project's own directory, for the same working-directory reason the drift gate
            // documents above.
            ProcessTasks
                .StartProcess("dotnet",
                    $"run --configuration {Configuration} --framework net10.0 --no-build -- codegen test",
                    workingDirectory: project)
                .AssertZeroExitCode();

            Log.Information("`codegen test` compiles cleanly for a handler-bearing project with no pre-generated code");
        });

    // ─── Azure Service Bus CI Targets ──────────────────────────────────
    //
    // GH-3790. Wolverine.AzureServiceBus.Tests was the tests.yml wall-clock pole and sat at 84% of the
    // hard 20 minute job cap (1012s of 1200s, stable over six runs), with no headroom for the next
    // batch of ASB tests. It is now sharded three ways.
    //
    // Sharding was deliberately abandoned once before, and correctly: at the time 57 of the suite's 68
    // minutes were broker timeouts, so splitting would have spread a real defect across three jobs and
    // hidden it a second time. GH-3789 removed those timeouts, so what is left is genuine capacity.
    //
    // Measured, not guessed (Release, net9.0 at the time, serial, freshly recreated emulator in docker):
    // 300 tests, 806s of test-body time across 42 classes, 14m36s wall clock. Two properties of that
    // measurement shaped the split:
    //
    //   - Unlike PolecatTests, per-class fixture cost does NOT dominate here: the test bodies account
    //     for 806s of the 876s wall clock, so balancing on measured test time translates almost
    //     directly into balanced jobs.
    //   - The distribution is extremely top-heavy. 21 of the 42 classes are pure unit tests costing
    //     ~0s, while leader_election alone is 212s — 26% of the entire suite.
    //
    // Namespaces could not carry this split (264 of 306 tests live in the root namespace), so the
    // shards are keyed on class prefixes. includeNamespaces/excludeNamespaces are prefix matchers and
    // work unchanged for that — see the note on them.
    //
    // Resulting balance, and the reason the catch-all is deliberately the SMALLEST of the three:
    // new tests land in the catch-all, so it is the shard that must have room to grow.
    //
    //   Leader   280.3s   21 tests   34.8%
    //   Routing  277.6s   27 tests   34.4%
    //   catch-all 248.1s 252 tests   30.8%
    //
    // Each shard is its own matrix job on its own runner, so each gets its own emulator container.
    // That also makes the emulator's 50-queue-per-namespace cap (SubCode=40300, reported as a
    // broker-initialization timeout that never mentions a cap) strictly less likely than before,
    // because each shard now declares a fraction of the queues the single job used to.
    //
    // A couple of members sit outside what their shard's name suggests — StatefulResourceSmokeTests
    // with leader election, using_native_scheduling with conventional routing. That is balance
    // talking, not taxonomy, and it is why the numbers above are recorded here.

    /// <summary>
    /// ASB shard 1: the two most expensive classes in the suite, 34.8% of its measured time in
    /// 21 tests.
    /// </summary>
    static readonly string[] AsbLeaderShard =
    [
        "Wolverine.AzureServiceBus.Tests.leader_election",            // 212.3s / 15 tests — 26% of the suite
        "Wolverine.AzureServiceBus.Tests.StatefulResourceSmokeTests", //  68.0s /  6 tests
        // 209s / 2 tests on CI (#5574's CIAzureServiceBus log): the most expensive class left in the "everything
        // else" shard, which was still at 19m18s of the 20 minute cap after strict_tenancy_5196 moved out.
        "Wolverine.AzureServiceBus.Tests.Bugs.Bug_1933_multi_tenant_conventional_routing"
    ];

    /// <summary>
    /// ASB shard 2: the whole ConventionalRouting namespace, plus native scheduling and the GH-5196 strict
    /// tenancy tests to balance it. strict_tenancy_5196 landed in the "everything else" shard, which already ran
    /// 18-19.5 minutes on main, and pushed it past the 20 minute job cap; this shard and the leader shard ran ~9.
    /// GH-3475's native scheduled cancellation classes join it for the same reason: the "everything else" shard has no
    /// room, and their tenant class uses the second emulator pair like strict_tenancy_5196.
    /// </summary>
    static readonly string[] AsbRoutingShard =
    [
        "Wolverine.AzureServiceBus.Tests.ConventionalRouting",        // 221.6s / 22 tests — a real namespace
        "Wolverine.AzureServiceBus.Tests.using_native_scheduling",    //  55.9s /  5 tests
        "Wolverine.AzureServiceBus.Tests.strict_tenancy_5196",        // GH-5196, uses the second emulator pair
        // GH-3475
        "Wolverine.AzureServiceBus.Tests.native_scheduled_cancellation_3475",
        "Wolverine.AzureServiceBus.Tests.native_scheduled_cancellation_across_nodes_3475",
        "Wolverine.AzureServiceBus.Tests.native_scheduled_cancellation_tenants_3475", // uses the second emulator pair
        "Wolverine.AzureServiceBus.Tests.native_scheduled_cancellation_emulator_limitation_3475" // explicit only
    ];

    void runAzureServiceBusShard(Func<WorkerTest, bool> testFilter)
    {
        var tests = RootDirectory / "src" / "Transports" / "Azure" / "Wolverine.AzureServiceBus.Tests" / "Wolverine.AzureServiceBus.Tests.csproj";

        BuildTestProjects(tests);
        // Postgres is needed for leader election tests. Started for every shard rather than only the
        // one holding leader_election: durability-backed tests are spread across all three, and the
        // container is cheap next to the emulator's warm-up.
        // This run owns the emulators, so it starts both pairs fresh (GH-5532). GH-5196: strict_tenancy_5196 uses the
        // second pair (asb-emulator-2, Servers' tenant connection strings) as a tenant's own namespace, so every shard
        // starts it: the "everything else" shard holds that class today, and a rebalance must not strand it.
        // One Azure Service Bus run on the box at a time, when a shard is run locally (build/AzureServiceBusLock.cs)
        using var asbLock = acquireAzureServiceBusLock();
        StartServicesFresh("asb-emulator", "asb-emulator-2", "postgresql");

        // GH-5545: and it may recreate the emulators mid-run when the run degrades on them.
        RunTestProject(tests, testFilter: testFilter, heal: ["asb"]);
    }

    /// <summary>
    /// ASB shard 1 — leader election and stateful resources.
    /// </summary>
    Target CIAzureServiceBusLeader => _ => _
        .ProceedAfterFailure()
        .Executes(() => runAzureServiceBusShard(includeNamespaces(AsbLeaderShard)));

    /// <summary>
    /// ASB shard 2 — conventional routing and native scheduling.
    /// </summary>
    Target CIAzureServiceBusRouting => _ => _
        .ProceedAfterFailure()
        .Executes(() => runAzureServiceBusShard(includeNamespaces(AsbRoutingShard)));

    /// <summary>
    /// ASB shard 3 — everything else, so a newly added class always runs somewhere.
    /// </summary>
    Target CIAzureServiceBus => _ => _
        .ProceedAfterFailure()
        .Executes(() => runAzureServiceBusShard(
            excludeNamespaces([..AsbLeaderShard, ..AsbRoutingShard])));

    // ─── Polecat CI Targets ────────────────────────────────────────────
    //
    // PolecatTests is a single project of serial (NoParallelization) SqlServer integration tests. As one job it sat
    // right at — and frequently over — the 20 minute CI job timeout, so it is sharded across three parallel jobs.
    //
    // Measured locally (Release, net10.0, serial, SqlServer in docker): the whole project is 235 tests in 8m14s,
    // but the test bodies themselves only account for ~173s of that. The other ~2/3 of the wall-clock is per-CLASS
    // fixture cost (Wolverine + Polecat host bootstrap and SqlServer schema application). The shards are therefore
    // balanced by test-CLASS count, not by test count or test duration:
    //
    //   CIPolecatWorkflow   AggregateHandlerWorkflow + Bugs                            20 classes / 82 tests
    //   CIPolecatSagas      Sagas, Distribution, Subscriptions, Dcb, Publishing        19 classes / 70 tests
    //   CIPolecat           everything else (root namespace, AncillaryStores, ...)     18 classes / 83 tests
    //
    // The shards are defined ONCE below: the two named shards list their namespaces, and CIPolecat is the
    // *negation* of both lists. A brand new namespace therefore lands in CIPolecat automatically rather than
    // being silently dropped from CI. See #3350.

    AbsolutePath PolecatTests => RootDirectory / "src" / "Persistence" / "PolecatTests" / "PolecatTests.csproj";

    static readonly string[] PolecatWorkflowNamespaces =
    [
        "PolecatTests.AggregateHandlerWorkflow",
        "PolecatTests.Bugs"
    ];

    static readonly string[] PolecatSagaNamespaces =
    [
        "PolecatTests.Sagas",
        "PolecatTests.Distribution",
        "PolecatTests.Subscriptions",
        "PolecatTests.Dcb",
        "PolecatTests.Publishing"
    ];

    // A trailing '.' keeps "PolecatTests.Sagas" from also matching a future "PolecatTests.SagasSomethingElse".
    /// <summary>
    /// Shard filter over test-name prefixes. A prefix is usually a namespace, but since a test's
    /// DisplayName is <c>Namespace.Class.Method</c> the same match works for a fully-qualified CLASS
    /// name — which is what the Azure Service Bus shards use, because 264 of that project's 306 tests
    /// live in the root namespace and namespaces cannot split it (GH-3790).
    /// </summary>
    static Func<WorkerTest, bool> includeNamespaces(params string[] namespaces)
    {
        return t => namespaces.Any(n => t.DisplayName.StartsWith(n + "."));
    }

    static Func<WorkerTest, bool> excludeNamespaces(params string[] namespaces)
    {
        return t => !namespaces.Any(n => t.DisplayName.StartsWith(n + "."));
    }

    void runPolecatShard(Func<WorkerTest, bool> testFilter)
    {
        BuildTestProjectsWithFramework("net10.0", PolecatTests);
        // PolecatTests owns SQL Server for the run, so it starts it fresh (GH-5532).
        StartServicesFresh("sqlserver");

        RunTestProject(PolecatTests, frameworkOverride: "net10.0", testFilter: testFilter, heal: ["sqlserver"]);
    }

    /// <summary>
    /// Polecat shard 1: the aggregate handler workflow tests and the Bugs regressions (mostly aggregate handler
    /// regressions themselves).
    /// </summary>
    Target CIPolecatWorkflow => _ => _
        .ProceedAfterFailure()
        .Executes(() => runPolecatShard(includeNamespaces(PolecatWorkflowNamespaces)));

    /// <summary>
    /// Polecat shard 2: sagas, multi-node distribution, subscriptions, DCB and outbox publishing.
    /// </summary>
    Target CIPolecatSagas => _ => _
        .ProceedAfterFailure()
        .Executes(() => runPolecatShard(includeNamespaces(PolecatSagaNamespaces)));

    /// <summary>
    /// Polecat shard 3: everything not claimed by CIPolecatWorkflow or CIPolecatSagas — including any newly
    /// added namespace, which lands here by default.
    /// </summary>
    Target CIPolecat => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            runPolecatShard(excludeNamespaces([..PolecatWorkflowNamespaces, ..PolecatSagaNamespaces]));

            // GH-3839. This ran in no CI target at all, which is half of why it sat un-compilable
            // for four months. Re-enabling it in wolverine.slnx makes the solution build catch a
            // *compile* break; only running it catches a behavioural one, and the sample is the
            // worked example a reader follows.
            //
            // Lives on this shard because it is the catch-all and because runPolecatShard has
            // already started the SQL Server the sample connects to. ~9s against a 338s job.
            BuildTestProjectsWithFramework("net10.0", PolecatIncidentServiceTests);
            RunTestProject(PolecatIncidentServiceTests, frameworkOverride: "net10.0");
        });

    AbsolutePath PolecatIncidentServiceTests => RootDirectory / "src" / "Persistence" / "Polecat" /
                                                "PolecatIncidentService.Tests" / "PolecatIncidentService.Tests.csproj";
    /// <summary>
    /// The extension test projects. Every one of these was outside CI entirely: <c>TestExtensions</c>
    /// gathers five of them, but only the <c>Test</c> and <c>Full</c> targets depend on it, and no
    /// workflow invokes either -- dotnet.yml runs <c>ci</c> (CoreTests + CIMessageRouting) and
    /// tests.yml runs its own CI* matrix.
    ///
    /// <para>VerifyCITargetCoverage did not report this, and is not wrong to have missed it: it audits
    /// targets whose names begin with CI, which is the convention for "this is a lane". <c>AiTests</c>
    /// and its siblings never claimed to be lanes. Giving them one is the fix, and the guard covers
    /// them from here on.</para>
    ///
    /// <para>What it cost: Wolverine.AI.Tests went red on main and stayed red, with the first
    /// WolverineFx.AI release in flight. Wolverine.Protobuf.Tests is worse -- it is in wolverine.slnx,
    /// so it compiles on every build, but it runs in no Nuke target at all, not even TestExtensions.
    /// It is included here.</para>
    ///
    /// <para>No docker services: none of these projects reference a persistence package or touch
    /// <c>Servers</c>. That is what makes this lane cheap enough to be uncontroversial.</para>
    /// </summary>
    Target CIExtensions => _ => _
        .ProceedAfterFailure()
        .Executes(() =>
        {
            var projects = new[]
            {
                extensionTests("Wolverine.AI.Tests"),
                extensionTests("Wolverine.DataAnnotationsValidation.Tests"),
                extensionTests("Wolverine.FluentValidation.Tests"),
                extensionTests("Wolverine.MemoryPack.Tests"),
                extensionTests("Wolverine.MessagePack.Tests"),
                extensionTests("Wolverine.Protobuf.Tests")
            };

            BuildTestProjects(projects);

            foreach (var project in projects)
            {
                RunTestProject(project);
            }
        });

    AbsolutePath extensionTests(string name) => RootDirectory / "src" / "Extensions" / name / $"{name}.csproj";

}
