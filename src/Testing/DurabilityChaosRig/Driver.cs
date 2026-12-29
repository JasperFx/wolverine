using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Npgsql;
using Weasel.Postgresql;
using Weasel.SqlServer;

namespace DurabilityChaosRig;

/// <summary>
/// Runs the workers and the producer as child processes, injects faults at random for a while, stops producing,
/// waits for the cluster to settle and then checks the ledger. Every fault is drawn from one seed and written to
/// schedule.log in the run directory.
/// </summary>
/// <remarks>
/// Faults, weighted by CHAOS_FAULTS (default "kill:6,term:2,pause:2,dbdown:1,brokerdown:1"):
/// kill = SIGKILL a process; term = SIGTERM (graceful stop); pause = SIGSTOP a worker past the stale node timeout,
/// then SIGCONT (it wakes up after its agents moved); dbdown / brokerdown = docker pause the database or the broker
/// container for a few seconds; refuse = the broker refuses every publish to the default exchange for a few seconds
/// (RabbitMQ only), the ACCESS_REFUSED of GH-6931. With CHAOS_POISON set, a share of messages fails until the driver "ships the fix"
/// part way through, and the driver keeps marking dead letters replayable from then on.
/// </remarks>
public class Driver
{
    private readonly string _dll = typeof(Driver).Assembly.Location;
    private readonly string _dir;
    private readonly Dictionary<string, Process> _processes = new();

    // The dotnet process under each wrapper shell. Signals go to it rather than to the wrapper: .NET's
    // child-process tracking spins once a DIRECT child is SIGSTOPped, which stalls the driver itself
    private readonly Dictionary<string, int> _pids = new();
    private readonly int _workers;
    private readonly TimeSpan _chaos;
    private readonly Random _random;
    private readonly int _seed;
    private readonly List<(string fault, int weight)> _faults;
    private readonly StreamWriter _schedule;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _poisonFixed;

    public Driver(string dir, int workers, TimeSpan chaos, int seed)
    {
        _dir = dir;
        _workers = workers;
        _chaos = chaos;
        _seed = seed;
        _random = new Random(seed);
        Directory.CreateDirectory(_dir);
        _schedule = new StreamWriter(Path.Combine(_dir, "schedule.log")) { AutoFlush = true };

        var spec = Environment.GetEnvironmentVariable("CHAOS_FAULTS") ?? "kill:6,term:2,pause:2,dbdown:1,brokerdown:1";
        _faults = spec.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split(':'))
            .Select(x => (x[0], int.Parse(x[1])))
            .Where(x => x.Item2 > 0)
            .Where(x => x.Item1 is not ("brokerdown" or "refuse") || Node.Transport == "rabbit")
            .Where(x => x.Item1 != "dbdown" || Db.Container != null)
            .Where(x => x.Item1 != "net" || Toxiproxy.Enabled)
            .ToList();
    }

    private static string DatabaseContainer => Db.Container!;
    private static bool Poison => Environment.GetEnvironmentVariable("CHAOS_POISON") is { Length: > 0 } p && p != "0";

    // How many processes have been started under each name; see Node.Incarnation
    private readonly Dictionary<string, int> _starts = new();

    private string incarnationOf(string name) => $"{name}.{_starts.GetValueOrDefault(name, 1)}";

    /// <summary>CHAOS_TARGETS=workers keeps kill and term off the producer, so the load never stops. All by default</summary>
    private static bool WorkersOnly => Environment.GetEnvironmentVariable("CHAOS_TARGETS") == "workers";

    private static (int min, int max) range(string variable, int min, int max) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } spec && spec.Split('-') is [var low, var high]
            ? (int.Parse(low), int.Parse(high))
            : (min, max);

    /// <summary>CHAOS_FAULT_GAP=min-max, in seconds between faults. 2-7 by default</summary>
    private static readonly (int min, int max) FaultGap = range("CHAOS_FAULT_GAP", 2, 7);

    /// <summary>CHAOS_RESTART_DELAY=min-max, in milliseconds a killed or stopped process stays down. 300-3000 by default</summary>
    private static readonly (int min, int max) RestartDelay = range("CHAOS_RESTART_DELAY", 300, 3000);

    private TimeSpan restartDelay() => TimeSpan.FromMilliseconds(_random.Next(RestartDelay.min, RestartDelay.max));

    /// <summary>GH-6937. The actor report attributes every handover to the fault behind it, so each fault is recorded</summary>
    private static Task recordFaultAsync(string kind, string target, DateTimeOffset started) =>
        ChaosActors.Enabled ? ActorLedger.RecordFaultAsync(kind, target, started, DateTimeOffset.UtcNow) : Task.CompletedTask;

    private void log(string message) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {message}");

    private void schedule(string message)
    {
        log(message);
        _schedule.WriteLine($"{_clock.Elapsed.TotalSeconds:F1}s {message}");
    }

    public async Task<int> RunAsync()
    {
        File.Delete(Path.Combine(_dir, "stop-producing"));
        File.Delete(Node.PoisonFixedFile);
        schedule($"seed {_seed}, store {Node.Store}, transport {Node.Transport}, listener {Node.Listener}, schema {Node.Schema}, {_workers} workers, " +
                 $"chaos for {_chaos}, faults [{string.Join(", ", _faults.Select(x => $"{x.fault}:{x.weight}"))}], " +
                 $"poison {Environment.GetEnvironmentVariable("CHAOS_POISON") ?? "off"}, short timeouts " +
                 $"{Environment.GetEnvironmentVariable("CHAOS_SHORT_TIMEOUTS") ?? "off"}, logs in {_dir}");

        if (ChaosActors.Enabled)
        {
            schedule($"actors: {ChaosActors.Describe()}; a node is stale after {Node.StaleNodeTimeout.TotalSeconds:0.#}s, " +
                     $"health is checked every {Node.HealthCheckPollingTime.TotalSeconds:0.#}s" +
                     (Node.DefaultTimings ? " (Wolverine's defaults)" : "") +
                     $"; faults {FaultGap.min}-{FaultGap.max}s apart, aimed at {(WorkersOnly ? "workers only" : "workers and the producer")}");
        }

        await resetAsync();

        for (var i = 1; i <= _workers; i++) start($"w{i}", "worker");
        await Task.Delay(TimeSpan.FromSeconds(10));

        // GH-6436. A node that dies before the chaos starts (a startup exception, a missing container) would leave a
        // round that tests nothing, so stop here instead
        if (!nodesAreRunning("before the producer started")) return abort();

        start("producer", "producer");
        if (!await producerIsSendingAsync()) return abort();

        var counts = new Dictionary<string, int>();
        var started = DateTime.UtcNow;
        var ending = started.Add(_chaos);
        while (DateTime.UtcNow < ending)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(_random.Next(FaultGap.min * 1000, FaultGap.max * 1000)));

            if (Poison && !_poisonFixed && DateTime.UtcNow - started > _chaos * 0.4) await shipThePoisonFixAsync();
            if (_poisonFixed) await replayDeadLettersAsync();

            if (_faults.Count == 0) continue;

            var fault = pickFault();
            counts[fault] = counts.GetValueOrDefault(fault) + 1;
            await injectAsync(fault);
        }

        schedule($"chaos over: {string.Join(", ", counts.Select(x => $"{x.Value} {x.Key}"))}. Stopping the producer");
        if (Poison && !_poisonFixed) await shipThePoisonFixAsync();

        await File.WriteAllTextAsync(Path.Combine(_dir, "stop-producing"), "");
        if (!_processes["producer"].WaitForExit(TimeSpan.FromSeconds(30))) _processes["producer"].Kill(true);

        // Anything a fault left paused has to be running again before the cluster can settle
        foreach (var name in _processes.Keys) signal(name, "CONT");

        var report = await settleAsync();

        // GH-6937. The actors' measurements are read once, at the end: they take the whole ledger
        if (ChaosActors.Enabled)
        {
            var measured = await Report.ReadAsync(measures: true);
            if (measured.LostWork >= 0) report = measured;
        }

        foreach (var process in _processes.Values.Where(x => !x.HasExited))
        {
            process.Kill(true);
        }

        schedule(report.ToString());
        await File.WriteAllTextAsync(Path.Combine(_dir, "report.txt"), report + Environment.NewLine);
        if (report.Measures != null)
        {
            await ActorLedger.WriteHandoversAsync(Path.Combine(_dir, "handovers.csv"), report.Measures);
        }

        return report.Clean ? 0 : 1;
    }

    /// <summary>
    /// GH-6436. Whether every node the driver started is still running. Names each one that is not
    /// </summary>
    private bool nodesAreRunning(string when)
    {
        var exited = _processes.Where(x => x.Value.HasExited).Select(x => x.Key).ToArray();
        foreach (var name in exited)
        {
            schedule($"ABORTED: {name} exited {when}, before the chaos started. See {Path.Combine(_dir, name + ".log")}");
        }

        return exited.Length == 0;
    }

    /// <summary>
    /// GH-6436. Waits up to a minute for the producer's first committed batch, while every node stays up
    /// </summary>
    private async Task<bool> producerIsSendingAsync()
    {
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            if (!nodesAreRunning("while the producer was starting")) return false;
            if ((await Report.ReadAsync()).Sent > 0) return true;
        }

        schedule($"ABORTED: the producer sent nothing within a minute of starting. See {Path.Combine(_dir, "producer.log")}");
        return false;
    }

    private int abort()
    {
        foreach (var process in _processes.Values.Where(x => !x.HasExited))
        {
            process.Kill(true);
        }

        return 2;
    }

    private string pickFault()
    {
        var roll = _random.Next(0, _faults.Sum(x => x.weight));
        foreach (var (fault, weight) in _faults)
        {
            if (roll < weight) return fault;
            roll -= weight;
        }

        return _faults[^1].fault;
    }

    private async Task injectAsync(string fault)
    {
        // The producer is a fifth of the process targets, so outbox recovery gets its share
        var name = _random.NextDouble() < 0.2 ? "producer" : $"w{_random.Next(1, _workers + 1)}";

        // CHAOS_TARGETS=workers: the load keeps coming, which the time-without-an-owner measurements want
        if (name == "producer" && WorkersOnly) name = $"w{_random.Next(1, _workers + 1)}";
        var role = name == "producer" ? "producer" : "worker";
        var began = DateTimeOffset.UtcNow;

        switch (fault)
        {
            case "kill":
            {
                var hit = incarnationOf(name);
                schedule($"SIGKILL {name}");
                _processes[name].Kill(entireProcessTree: true);
                await _processes[name].WaitForExitAsync();
                await recordFaultAsync(fault, hit, began);
                await Task.Delay(restartDelay());
                start(name, role);
                break;
            }

            case "term":
            {
                var hit = incarnationOf(name);
                schedule($"SIGTERM {name}");
                await terminateAsync(name);
                await recordFaultAsync(fault, hit, began);
                await Task.Delay(restartDelay());
                start(name, role);
                break;
            }

            case "roll":
                // GH-6937. A rolling restart: every worker is stopped and started again, one after another, each
                // given time to join the cluster before the next one goes
                for (var i = 1; i <= _workers; i++)
                {
                    var worker = $"w{i}";
                    var hit = incarnationOf(worker);
                    var stopped = DateTimeOffset.UtcNow;
                    schedule($"rolling restart: SIGTERM {worker}");
                    await terminateAsync(worker);
                    await recordFaultAsync(fault, hit, stopped);
                    await Task.Delay(restartDelay());
                    start(worker, "worker");
                    await Task.Delay(Node.HealthCheckPollingTime + TimeSpan.FromSeconds(3));
                }

                break;

            case "pause":
            {
                // Past the stale node timeout (10 seconds with the rig's timings), so the cluster gives its agents
                // away while it sleeps
                var worker = $"w{_random.Next(1, _workers + 1)}";
                var seconds = _random.Next(12, 22) + (int)(Node.StaleNodeTimeout.TotalSeconds - 10);
                schedule($"SIGSTOP {worker} for {seconds}s");
                signal(worker, "STOP");
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                signal(worker, "CONT");
                schedule($"SIGCONT {worker}");
                await recordFaultAsync(fault, incarnationOf(worker), began);
                break;
            }

            case "dbdown":
            {
                var seconds = _random.Next(3, 12);
                schedule($"docker pause {DatabaseContainer} for {seconds}s");
                await dockerAsync($"pause {DatabaseContainer}");
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                await dockerAsync($"unpause {DatabaseContainer}");
                schedule($"docker unpause {DatabaseContainer}");
                await recordFaultAsync(fault, DatabaseContainer, began);
                break;
            }

            case "net":
            {
                var description = await Toxiproxy.InjectAsync(_random);
                schedule($"toxiproxy: {description}");
                await recordFaultAsync(fault, "toxiproxy", began);
                break;
            }

            case "refuse":
            {
                // GH-6931. The reported case: a user without write permission on the default exchange, so every send
                // to a queue fails with ACCESS_REFUSED while the broker stays up and consuming carries on. Only the
                // rig's own user loses it, and binding a queue still works, because that needs write on the queue.
                // A channel caches the permission checks it has already passed, so a change reaches the nodes only
                // through new connections: both changes close the user's connections, and the nodes reconnect
                var seconds = _random.Next(3, 12);
                schedule($"RabbitMQ refuses publishes to the default exchange for {seconds}s");
                try
                {
                    await setRabbitWritePermissionAsync(@"^(?!amq\.default$).*");
                    await closeRabbitConnectionsAsync("refuse fault: write on amq.default revoked");
                    await Task.Delay(TimeSpan.FromSeconds(seconds));
                }
                finally
                {
                    await setRabbitWritePermissionAsync(".*");
                    await closeRabbitConnectionsAsync("refuse fault over: write on amq.default restored");
                }

                schedule("RabbitMQ accepts publishes again");
                await recordFaultAsync(fault, "wolverine-rabbitmq-1", began);
                break;
            }

            case "brokerdown":
            {
                var seconds = _random.Next(3, 12);
                schedule($"docker pause wolverine-rabbitmq-1 for {seconds}s");
                await dockerAsync("pause wolverine-rabbitmq-1");
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                await dockerAsync("unpause wolverine-rabbitmq-1");
                schedule("docker unpause wolverine-rabbitmq-1");
                await recordFaultAsync(fault, "wolverine-rabbitmq-1", began);
                break;
            }
        }
    }

    private async Task shipThePoisonFixAsync()
    {
        schedule("shipping the poison fix; dead letters are replayed from now on");
        await File.WriteAllTextAsync(Node.PoisonFixedFile, "");
        _poisonFixed = true;
    }

    private async Task replayDeadLettersAsync()
    {
        try
        {
            await using var conn = openConnection();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"update {Db.DeadLetters} set replayable = {Db.True} where replayable = {Db.False}";
            var marked = await cmd.ExecuteNonQueryAsync();
            if (marked > 0) schedule($"marked {marked} dead letter(s) replayable");
        }
        catch (Exception e)
        {
            log($"replay failed (database down?): {e.Message}");
        }
    }

    private void signal(string name, string signal)
    {
        if (_processes[name].HasExited) return;
        Process.Start("kill", $"-{signal} {_pids[name]}")!.WaitForExit();
    }

    private static async Task dockerAsync(params string[] args)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);

        var docker = Process.Start(info)!;
        await docker.WaitForExitAsync();
    }

    private static Task setRabbitWritePermissionAsync(string write)
    {
        return dockerAsync("exec", "wolverine-rabbitmq-1", "rabbitmqctl", "set_permissions", "-p", "/", Node.RabbitUser,
            ".*", write, ".*");
    }

    private static Task closeRabbitConnectionsAsync(string explanation)
    {
        return dockerAsync("exec", "wolverine-rabbitmq-1", "rabbitmqctl", "close_all_user_connections", Node.RabbitUser,
            explanation);
    }

    private static async Task dockerAsync(string args)
    {
        var docker = Process.Start(new ProcessStartInfo("docker", args)
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
        await docker.WaitForExitAsync();
    }

    private void start(string name, string role)
    {
        // "; true" keeps sh from exec-ing dotnet in its place, so dotnet stays a grandchild
        var info = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", $"dotnet \"{_dll}\" {role}; true" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        var incarnation = _starts[name] = _starts.GetValueOrDefault(name) + 1;
        info.Environment["CHAOS_NODE"] = name;
        info.Environment["CHAOS_DIR"] = _dir;
        info.Environment["CHAOS_INCARNATION"] = incarnation.ToString();

        var process = Process.Start(info)!;
        var file = new StreamWriter(Path.Combine(_dir, $"{name}.log"), append: true) { AutoFlush = true };
        file.WriteLine($"===== {DateTime.Now:HH:mm:ss.fff} started pid {process.Id} as {name}.{incarnation}");
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (file) file.WriteLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (file) file.WriteLine("ERR " + e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _processes[name] = process;
        _pids[name] = findChild(process.Id);
    }

    private static int findChild(int parent)
    {
        for (var i = 0; i < 100; i++)
        {
            var pgrep = Process.Start(new ProcessStartInfo("pgrep", $"-P {parent}") { RedirectStandardOutput = true })!;
            var output = pgrep.StandardOutput.ReadToEnd().Trim();
            pgrep.WaitForExit();
            if (int.TryParse(output.Split('\n')[0], out var pid)) return pid;
            Thread.Sleep(20);
        }

        throw new InvalidOperationException($"No dotnet process appeared under the wrapper shell {parent}");
    }

    private async Task terminateAsync(string name)
    {
        var process = _processes[name];
        signal(name, "TERM");
        if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
        {
            schedule($"{name} did not stop within 30s of SIGTERM, killing it");
            process.Kill(true);
        }

        await process.WaitForExitAsync();
    }

    internal static DbConnection openConnection() => Db.Open();

    private async Task resetAsync()
    {
        await Db.ResetAsync();

        if (Toxiproxy.Enabled)
        {
            await Toxiproxy.CreateProxyAsync();
        }

        if (Node.Transport == "rabbit")
        {
            // Drop the work queue and empty the native dead letter queue, so a previous run cannot leak in
            await dockerAsync("exec wolverine-rabbitmq-1 rabbitmqctl delete_queue chaos-work");
            await dockerAsync("exec wolverine-rabbitmq-1 rabbitmqctl purge_queue wolverine-dead-letter-queue");

            // GH-7057. The actor slot queues too: CHAOS_RABBIT_SAC changes their arguments, and RabbitMQ refuses to
            // declare an existing queue again with other arguments. delete_queue fails harmlessly for a missing queue
            if (ChaosActors.Enabled)
            {
                for (var slot = 1; slot <= ChaosActors.SlotCount; slot++)
                {
                    await dockerAsync($"exec wolverine-rabbitmq-1 rabbitmqctl delete_queue {ChaosActors.RabbitSlotBaseName}{slot}");
                }
            }

            // The nodes' own user, with every permission, whatever a run that died in a refuse fault left behind.
            // add_user fails harmlessly when the user is already there
            await dockerAsync("exec", "wolverine-rabbitmq-1", "rabbitmqctl", "add_user", Node.RabbitUser, Node.RabbitUser);
            await setRabbitWritePermissionAsync(".*");
        }

        // GH-6937. The actors' tables that are written outside the actors' own transactions
        if (ChaosActors.Enabled) await ActorLedger.CreateTablesAsync();

        log("reset the database schemas");
    }

    /// <summary>
    /// Wait until the ledger is complete, or has made no progress for three minutes
    /// </summary>
    private async Task<Report> settleAsync()
    {
        var last = await Report.ReadAsync();
        var lastProgress = DateTime.UtcNow;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (_poisonFixed) await replayDeadLettersAsync();

            var report = await Report.ReadAsync();
            log($"settling: {report.Summary}");

            if (report.Clean) return report;

            if (report.Summary != last.Summary)
            {
                lastProgress = DateTime.UtcNow;
                last = report;
            }
            else if (DateTime.UtcNow - lastProgress > TimeSpan.FromMinutes(3))
            {
                return report;
            }
        }
    }
}

public class Report
{
    public long Sent { get; private set; }
    public long LostWork { get; private set; }
    public long LostLocal { get; private set; }
    public long LostDelayed { get; private set; }
    public long Duplicates { get; private set; }
    public long Incoming { get; private set; }
    public long Scheduled { get; private set; }
    public long Outgoing { get; private set; }
    public long DeadLetters { get; private set; }
    public long RabbitDeadLetters { get; private set; }

    /// <summary>GH-6937. Messages one actor sent another that were never applied</summary>
    public long LostHops { get; private set; }

    /// <summary>GH-6937. What the actor checks found: see <see cref="ActorLedger.CheckAsync" /></summary>
    public ActorFindings Actors { get; private set; } = new();

    public string Latency { get; private set; } = "";

    /// <summary>
    /// GH-6937. Overlapping handler runs, time without an owner per kind of fault, reminders and long steps. Measured,
    /// never part of Clean, and only read when asked for
    /// </summary>
    public ActorMeasures? Measures { get; private set; }

    public List<string> Details { get; } = new();

    /// <summary>
    /// A native-ack or inline listener is at-least-once by design: a kill between the handler's commit and the ack
    /// redelivers the message, and it runs again. Those duplicates are reported but do not make the run unclean.
    /// Losses always do
    /// </summary>
    public static bool DuplicatesExpected => Node.Listener != "durable";

    // GH-6436: a round that sent nothing tested nothing, so it is not clean
    public bool Clean => Sent > 0 && LostWork == 0 && LostLocal == 0 && LostDelayed == 0 &&
                         (Duplicates == 0 || DuplicatesExpected) && Incoming == 0 &&
                         Scheduled == 0 && Outgoing == 0 && DeadLetters == 0 && RabbitDeadLetters == 0 &&
                         LostHops == 0 && Actors.StateMismatches == 0 && Actors.StepProblems == 0 &&
                         (Actors.StartingEventMissing == 0 || ActorFindings.StartingEventAllowed) &&
                         Actors.ReminderProblems == 0 && Actors.LongStepProblems == 0 && Actors.Unfinished == 0;

    public string Summary =>
        $"sent {Sent}, lost work {LostWork}, lost local {LostLocal}, lost delayed {LostDelayed}, duplicates {Duplicates}" +
        (DuplicatesExpected ? " (at-least-once, not counted)" : "") + ", " +
        $"inbox incoming {Incoming}, inbox scheduled {Scheduled}, outbox {Outgoing}, dead letters {DeadLetters}" +
        (Node.Transport == "rabbit" ? $", rabbit DLQ {RabbitDeadLetters}" : "") +
        (ChaosActors.Enabled
            ? $", lost hops {LostHops}, actors disagreeing with the ledger {Actors.StateMismatches}, " +
              $"event-sourced actors missing their starting event {Actors.StartingEventMissing}" +
              (ActorFindings.StartingEventAllowed ? " (known, not counted)" : "") + ", " +
              $"step problems {Actors.StepProblems}, reminder problems {Actors.ReminderProblems}, " +
              $"long step problems {Actors.LongStepProblems}, actors not finished {Actors.Unfinished}"
            : "");

    public override string ToString() =>
        (Clean ? "CLEAN: " : "PROBLEMS: ") + Summary + Environment.NewLine + "  latency: " + Latency +
        (Measures == null ? "" : Environment.NewLine + "  actors: " + Measures) +
        (Details.Count == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine, Details));

    private static bool marten => Db.MartenLedger;
    private static string sentTable => Db.SentTable;
    private static string processedTable => Db.ProcessedTable;
    private static string sentAt => marten ? "(sent.data->>'At')::timestamptz" : "sent.at";
    private static string processedAt => marten ? "(p.data->>'At')::timestamptz" : "p.at";
    private static string nodeAndAttempts => marten
        ? "coalesce(data->>'Node', data->>'node') || '@' || coalesce(data->>'Attempts', data->>'attempts') || '/' || coalesce(data->>'EnvelopeId', data->>'envelopeId', '')"
        : Db.Concat("node", "'@'", Db.Kind == DbKind.Oracle ? "to_char(attempts)" : Db.Kind == DbKind.Postgres ? "attempts::text" : "attempts", "'/'", "coalesce(envelope_id, '')");

    /// <param name="measures">
    /// GH-6937. Also read the actor workload's measurements, which take the whole ledger. The driver leaves them out
    /// while it polls for the cluster to settle
    /// </param>
    public static async Task<Report> ReadAsync(bool measures = false)
    {
        var s = Node.Schema;
        var report = new Report();
        try
        {
            // With CHAOS_TENANTS=1 the ledger and the inboxes are spread over the main and tenant databases. A
            // message's sent and processed rows are always in the same tenant database, so the counts add up
            foreach (var connectionString in Tenancy.AllConnectionStrings)
            {
                await using var conn = Db.Open(connectionString);
                await conn.OpenAsync();

                report.Sent += await scalar(conn, $"select count(*) from {sentTable}");
                report.LostWork += await scalar(conn, lost("work", 0));
                report.LostLocal += await scalar(conn, lost("local", Flags.Local));
                report.LostDelayed += await scalar(conn, lost("delayed", Flags.Delayed));
                report.Duplicates += await scalar(conn,
                    $"select count(*) from (select message_id, stage from {processedTable} group by message_id, stage having count(*) > 1) d");
                report.Incoming += await scalar(conn, $"select count(*) from {Db.Incoming} where status = 'Incoming'");
                report.Scheduled += await scalar(conn, $"select count(*) from {Db.Incoming} where status = 'Scheduled'");
                report.Outgoing += await scalar(conn, $"select count(*) from {Db.Outgoing}");
                report.DeadLetters += await scalar(conn, $"select count(*) from {Db.DeadLetters}");
            }

            report.RabbitDeadLetters = Node.Transport == "rabbit" ? await rabbitDeadLettersAsync() : 0;

            if (ChaosActors.Enabled)
            {
                // The driver's own connection, never through the proxy
                await using var conn = Db.Open(Db.ConnectionString);
                await conn.OpenAsync();
                report.LostHops = await scalar(conn, lost("hop", Flags.Hop));
                report.Actors = await ActorLedger.CheckAsync(conn);
                report.Details.AddRange(report.Actors.Details);
                if (measures) report.Measures = await ActorLedger.MeasureAsync(conn);
            }

            var latencies = new List<string>();
            foreach (var connectionString in Tenancy.AllConnectionStrings)
            {
                await using var conn = Db.Open(connectionString);
                await conn.OpenAsync();

                if (!report.Clean)
                {
                    await detailsAsync(conn, report, s);
                }
                else if (await scalar(conn, $"select count(*) from {sentTable}") > 0)
                {
                    latencies.Add(await latencyAsync(conn));
                }
            }

            report.Latency = string.Join(" / ", latencies);
        }
        catch (Exception e)
        {
            // The database may be paused by a fault; report "no progress" rather than crash the driver
            report.Details.Add($"  could not read the ledger: {e.GetType().Name}: {e.Message}");
            report.LostWork = -1;
        }

        return report;
    }

    private static async Task<long> scalar(DbConnection conn, string sql)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
        }
        catch (DbException e) when (Db.IsMissingTable(e))
        {
            return 0; // not created yet
        }
    }

    private static async Task<long> rabbitDeadLettersAsync()
    {
        var info = new ProcessStartInfo("docker",
            "exec wolverine-rabbitmq-1 rabbitmqctl list_queues name messages") { RedirectStandardOutput = true };
        var process = Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        var line = output.Split('\n').FirstOrDefault(x => x.StartsWith("wolverine-dead-letter-queue"));
        return line != null && long.TryParse(line.Split('\t').Last().Trim(), out var count) ? count : 0;
    }

    // The Marten ledger duplicates the columns it is queried by (flags, message_id, stage), so this is the same SQL
    private static string lost(string stage, int flag) =>
        $"select count(*) from {sentTable} sent where {(flag == 0 ? "1 = 1" : $"{Db.BitAnd("sent.flags", flag)} <> 0")} " +
        $"and not exists (select 1 from {processedTable} p where p.message_id = sent.id and p.stage = '{stage}')";

    /// <summary>
    /// How long the slowest messages took from the producer's commit to their handler's commit, per stage
    /// </summary>
    private static async Task<string> latencyAsync(DbConnection conn)
    {
        var seconds = Db.Seconds(sentAt, processedAt);
        var results = new List<string>();
        foreach (var stage in new[] { "work", "local", "delayed" })
        {
            var max = await scalarText(conn,
                $"select max({seconds}) from {sentTable} sent join {processedTable} p on p.message_id = sent.id and p.stage = '{stage}'");
            results.Add($"{stage} max {max}s");
        }

        return string.Join(", ", results);
    }

    private static async Task<string> scalarText(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? "-" : Convert.ToDouble(value).ToString("F1");
    }

    private static async Task detailsAsync(DbConnection conn, Report report, string s)
    {
        async Task rows(string title, string sql)
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await using var reader = await cmd.ExecuteReaderAsync();
                var count = 0;
                while (await reader.ReadAsync() && count++ < 15)
                {
                    var values = new object[reader.FieldCount];
                    reader.GetValues(values);
                    report.Details.Add($"  {title}: {string.Join(" | ", values)}");
                }
            }
            catch (DbException)
            {
            }
        }

        var stages = new List<(string, int)> { ("work", 0), ("local", Flags.Local), ("delayed", Flags.Delayed) };
        if (ChaosActors.Enabled) stages.Add(("hop", Flags.Hop));

        foreach (var (stage, flag) in stages)
        {
            await rows("lost", $"select sent.id, sent.flags, '{stage}' from {sentTable} sent " +
                               $"where {(flag == 0 ? "1 = 1" : $"{Db.BitAnd("sent.flags", flag)} <> 0")} " +
                               $"and not exists (select 1 from {processedTable} p where p.message_id = sent.id and p.stage = '{stage}')");
        }

        await rows("duplicate", $"select message_id, stage, count(*), {Db.StringAgg(nodeAndAttempts)} from {processedTable} group by message_id, stage having count(*) > 1");
        await rows("inbox", $"select id, status, owner_id, attempts, message_type, received_at, execution_time from {Db.Incoming} where status <> 'Handled'");
        await rows("outbox", $"select id, owner_id, destination, attempts, message_type from {Db.Outgoing}");
        await rows("dead letter", $"select id, message_type, exception_type, exception_message, replayable from {Db.DeadLetters}");

        // GH-6937. Which actors are stuck, what is left in their slots' queues and which reminders are still stored
        if (ChaosActors.Enabled) report.Details.AddRange(await ActorLedger.StuckAsync(conn));
    }
}
