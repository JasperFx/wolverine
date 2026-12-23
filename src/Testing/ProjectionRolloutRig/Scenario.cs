using System.Reflection;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using Marten;
using Marten.Events;
using Npgsql;

namespace ProjectionRolloutRig;

public static class Scenario
{
    private static readonly Release Before = Release.Parse("52");
    private static readonly Release Building = Release.Parse("53+52");
    private static readonly Release BuildingHeld = Release.Parse("53+52,held");
    private static readonly Release After = Release.Parse("53");
    private static readonly Release Next = Release.Parse("54+53,serves52");

    private static readonly List<(string Name, DateTimeOffset At)> Phases = [];
    private static readonly StreamWriter Schedule;
    private static string _phase = "seed";

    static Scenario()
    {
        if (Directory.Exists(Topology.RunDirectory)) Directory.Delete(Topology.RunDirectory, true);
        Directory.CreateDirectory(Topology.RunDirectory);
        Schedule = new StreamWriter(Path.Combine(Topology.RunDirectory, "schedule.log")) { AutoFlush = true };
    }

    private static void Log(string text)
    {
        var line = $"{DateTimeOffset.Now:HH:mm:ss.f} [{_phase}] {text}";
        Schedule.WriteLine(line);
        Console.WriteLine(line);
    }

    private static void Phase(string name)
    {
        _phase = name;
        Phases.Add((name, DateTimeOffset.UtcNow));
        Log("---");
    }

    private static Cluster _cluster = null!;
    private static Monitor _monitor = null!;
    private static Release _current = Before;
    private static readonly bool Kills = Topology.Number("ROLLOUT_KILLS", 0) == 1;
    private static readonly TimeSpan Pause = Topology.Number("ROLLOUT_PHASE_SECONDS", 10).Seconds();

    /// <summary>
    ///     The parts of the life of a version. Each can run on its own, next to the others with another ROLLOUT_PREFIX and
    ///     ROLLOUT_DIR, and "all" is the whole story in one run.
    /// </summary>
    public static async Task<int> RunAsync(string[] args)
    {
        var scenario = args.FirstOrDefault() ?? "all";
        Func<Task> story = scenario switch
        {
            // What the same cluster does without a second version, to compare the others with
            "steady" => async () =>
            {
                Phase("only 52, continued");
                await Task.Delay(Pause * 3);
            },
            "release" => async () =>
            {
                Phase("unrelated release with only 52");
                await _cluster.DeployAsync(Before);
                await Task.Delay(Pause);
            },
            "scale" => ScaleAsync,
            "limits" => LimitsAsync,
            "footprint" => FootprintAsync,
            "build" => BuildAsync,
            "long" => LongAsync,
            "held" => async () =>
            {
                await HoldAsync();
                await BuildAsync();
            },
            "switch" => async () =>
            {
                await DeployNextToAsync();
                await SwitchAsync();
            },
            "back" => async () =>
            {
                await DeployNextToAsync();
                await SwitchAsync();
                await BackAsync();
            },
            "all" => async () =>
            {
                await HoldAsync();
                await BuildAsync();
                await SwitchAsync();
                await BackAsync();
            },
            _ => throw new ArgumentOutOfRangeException(nameof(args), scenario, "steady, release, scale, limits, footprint, build, long, held, switch, back or all")
        };

        using var store = await SeedAsync();

        _cluster = new Cluster(Topology.Number("ROLLOUT_NODES", 3), Log);
        _monitor = new Monitor(() => _phase, () => _current);
        using var stop = new CancellationTokenSource();
        using var writing = new CancellationTokenSource();

        var completed = false;
        try
        {
            Phase("52 does the history");
            await _cluster.DeployAsync(Before);
            await UntilAsync("52 has done the history", async () => Behind(await _monitor.PositionsAsync(52)) == 0, 5.Minutes());
            Phase("only 52");
            var monitoring = _monitor.RunAsync(stop.Token);
            var writer = WriteAsync(store, writing.Token);
            await Task.Delay(Pause);

            using var chaos = new CancellationTokenSource();
            var killing = Kills ? KillAsync(_cluster, chaos.Token) : Task.CompletedTask;
            await story();
            await chaos.CancelAsync();
            await killing;

            Phase("quiet");
            await writing.CancelAsync();
            Log($"{await writer} events were appended");
            await UntilAsync($"{_current.Version} has done everything",
                async () => Behind(await _monitor.PositionsAsync(_current.Version, _current.Served)) == 0, 5.Minutes());

            // The last messages are still on their way
            await UntilAsync("no messages left", async () => await MessagesInFlightAsync() == 0, 1.Minutes());
            await stop.CancelAsync();
            await monitoring;
            completed = true;
        }
        catch (Exception e)
        {
            Log("ABORTED " + e);
        }
        finally
        {
            await writing.CancelAsync();
            await stop.CancelAsync();
            await _cluster.StopAllAsync();
        }

        var file = new StringWriter();
        await file.WriteLineAsync(
            $"Scenario {scenario}: {_cluster.Size} nodes, {Topology.Databases} databases with {Topology.TenantsPerDatabase} tenants, {Topology.History} events of history per tenant, {Topology.PoolSize} connections per database and node, {(Kills ? $"{_cluster.Killed} times kill -9" : "no kills")}. Marten {VersionOf(typeof(DocumentStore))}, JasperFx.Events {VersionOf(typeof(IEvent))}.");
        await file.WriteLineAsync();
        uint[] complete = _current.Prior is { } prior ? [prior, _current.Version] : [_current.Version];
        var problems = await Report.WriteAsync(Phases, _monitor, complete, file);
        await File.WriteAllTextAsync(Path.Combine(Topology.RunDirectory, "report.md"), file.ToString());
        Console.WriteLine(file);
        return completed ? problems == 0 ? 0 : 1 : 2;
    }

    private static string VersionOf(Type type) =>
        type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    private static async Task DeployAsync(string phase, Release release)
    {
        Phase(phase);

        // What is served changes node by node; the old release's version is the one everybody can still ask for
        await _cluster.DeployAsync(release);
        _current = release;
    }

    private static async Task HoldAsync()
    {
        await DeployAsync("deploy 53 next to 52, held", BuildingHeld);
        Phase("53 is held");
        await Task.Delay(Pause);
        if ((await _monitor.PositionsAsync(53)).Any(x => x.Progress > 0)) Log("PROBLEM: 53 has progress while it is held");

        Phase("release 53");
        await ReleaseAsync(BuildingHeld);
        _current = Building;
    }

    // Out while 53 is being built, and in again
    private static async Task ScaleAsync()
    {
        await DeployAsync("deploy 53 next to 52", Building);
        var nodes = _cluster.Pods.Count;
        Phase("scale out");
        await _cluster.ScaleAsync(nodes * 2);
        await Task.Delay(Pause);
        Phase("scale in");
        await _cluster.ScaleAsync(nodes);
        await Task.Delay(Pause);
        await CatchUpAsync();
    }

    // The limit per database server holds for all nodes together, and changes while they build. Run it with
    // ROLLOUT_BUILDS_PER_SERVER, enough ROLLOUT_HISTORY and a ROLLOUT_BATCH_DELAY_MS, so that there is something to limit
    private static async Task LimitsAsync()
    {
        await DeployAsync("deploy 53 next to 52", Building);
        Phase($"at most {Topology.Number("ROLLOUT_BUILDS_PER_SERVER", 0)}, as configured");
        await Task.Delay(Pause);

        await using var store = DocumentStore.For(m => Node.ConfigureStore(m, Building));
        var slots = ((IEventStore)store).ProjectionBuildSlots!;
        foreach (var limit in new[] { 5, 1 })
        {
            await slots.SetLimitsAsync(new ProjectionBuildLimits(null, limit), CancellationToken.None);
            Phase($"changed to {limit}");
            await Task.Delay(12.Seconds()); // a node renews its claim every ten seconds
            Phase($"at most {limit}");
            await Task.Delay(Pause);
        }

        await slots.SetLimitsAsync(new ProjectionBuildLimits(null, 0), CancellationToken.None);
        Phase("no limit");
        await CatchUpAsync();
    }

    // What the nodes use together with one version, with two that are both up to date, and with one again. Run it with many
    // tenants, few events and ROLLOUT_HEAP=1
    private static async Task FootprintAsync()
    {
        await MeasureAsync();
        await DeployNextToAsync();
        await MeasureAsync();
        await SwitchAsync();
        await MeasureAsync();
    }

    private static async Task MeasureAsync()
    {
        Phase($"measuring {_current}");
        await Task.Delay(15.Seconds());

        var (transactions, cpu, since) = (await TransactionsAsync(), Cpu(), DateTimeOffset.UtcNow);
        await Task.Delay(30.Seconds());
        var seconds = (DateTimeOffset.UtcNow - since).TotalSeconds;
        var heaps = _cluster.Pods.Select(x => HeapOf(x.Name)).ToArray();
        var (agents, _) = await _monitor.AssignmentsAsync();
        Log($"FOOTPRINT {_current}: {agents.Count} agents on {heaps.Length} nodes, heap {heaps.Sum()} MB, {_monitor.Samples[^1].Connections} connections, " +
            $"{(await TransactionsAsync() - transactions) / seconds:F0} transactions/s, {(Cpu() - cpu) / seconds:F2} cores");

        static double Cpu() => _cluster.Pods.Sum(x => x.Process.TotalProcessorTime.TotalSeconds);
    }

    private static long HeapOf(string node)
    {
        using var file = new StreamReader(new FileStream(Path.Combine(Topology.RunDirectory, $"reads-{node}.jsonl"),
            FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var last = file.ReadToEnd().Split('\n').Last(x => x.Contains("\"heap\"") && x.EndsWith('}'));
        return System.Text.Json.JsonDocument.Parse(last).RootElement.GetProperty("heap").GetInt64();
    }

    private static async Task<long> TransactionsAsync()
    {
        await using var conn = new NpgsqlConnection(Topology.ConnectionTo(Topology.Main));
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"select sum(xact_commit) from pg_stat_database where starts_with(datname, '{Topology.Prefix}_')", conn);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task DeployNextToAsync()
    {
        await DeployAsync("deploy 53 next to 52", Building);
        Phase("53 is being built");
        await CatchUpAsync();
    }

    private static Task CatchUpAsync() => UntilAsync("53 has caught up", HasCaughtUpAsync, 20.Minutes());

    // Nodes die, a release that has nothing to do with it comes by, and somebody removes 52 too early
    private static async Task BuildAsync()
    {
        if (_current.Version == 52) await DeployAsync("deploy 53 next to 52", Building);

        Phase("53 is being built");
        if (await _cluster.IsRefusedAsync(After)) Log("removing 52 too early is refused");
        else if (!await HasCaughtUpAsync()) Log("PROBLEM: removing 52 too early was not refused");
        await Task.Delay(Pause);

        Phase("unrelated release during the build");
        await _cluster.DeployAsync(_cluster.Release);

        Phase("53 is being built, continued");
        await CatchUpAsync();

        Phase("caught up");
        await Task.Delay(Pause);
    }

    // A build that takes days sees more than one release: a fix for something else, and the next change to the projection
    private static async Task LongAsync()
    {
        await DeployAsync("deploy 53 next to 52", Building);
        Phase("53 is being built");
        await Task.Delay(Pause);

        Phase("unrelated release during the build");
        await _cluster.DeployAsync(_cluster.Release);
        Phase("53 is being built, continued");
        await Task.Delay(Pause);

        Phase("54 while 53 is being built");
        if (await _cluster.IsRefusedAsync(Next)) Log("PROBLEM: 54 is refused while 53 is being built");
        else
        {
            await DeployAsync("deploy 54 while 53 is being built", Next);
            var before = await _monitor.PositionsAsync(53);
            Phase("54 waits, 53 is paused");
            await Task.Delay(Pause);
            var after = await _monitor.PositionsAsync(53);
            foreach (var (now, then) in after.Join(before, x => x.Tenant, x => x.Tenant, (now, then) => (now, then)).Where(x => x.now.Progress < x.then.Progress))
            {
                Log($"PROBLEM: 53 lost some of what it had built for {now.Tenant}, from {then.Progress} to {now.Progress}");
            }

            Log($"53 went from {before.Sum(x => x.Progress)} to {after.Sum(x => x.Progress)} while it was paused");
            await DeployAsync("back to 53 next to 52", Building);
        }

        if (await HasCaughtUpAsync()) Log("PROBLEM: 53 had caught up already, so this was not during the build");
        Phase("53 is being built to the end");
        await CatchUpAsync();
        Phase("caught up");
        await Task.Delay(Pause);
        await SwitchAsync();
    }

    private static async Task SwitchAsync()
    {
        await DeployAsync("deploy 53 without 52", After);
        Phase("only 53");
        await Task.Delay(Pause);
    }

    private static async Task BackAsync()
    {
        // Long enough for 52 to be behind by more than a reader puts up with
        await Task.Delay(Topology.Number("ROLLOUT_GRACE_SECONDS", 5).Seconds());

        await DeployAsync("back to 53 next to 52", Building);
        Phase("53 next to 52 again");
        await Task.Delay(Pause);
        await DeployAsync("deploy 53 without 52 again", After);
        Phase("only 53 again");
        await Task.Delay(Pause);
    }

    private static async Task<long> MessagesInFlightAsync()
    {
        var inFlight = 0L;
        foreach (var name in Topology.AllDatabases.Select(Topology.DatabaseName).Prepend(Topology.Main))
        {
            await using var conn = new NpgsqlConnection(Topology.ConnectionTo(name));
            await conn.OpenAsync();
            foreach (var table in new[] { "wolverine_incoming_envelopes where status <> 'Handled'", "wolverine_outgoing_envelopes" })
            {
                await using var command = new NpgsqlCommand($"select count(*) from {Topology.WolverineSchema}.{table}", conn);
                inFlight += Convert.ToInt64(await command.ExecuteScalarAsync());
            }
        }

        return inFlight;
    }

    private static long Behind(IEnumerable<Monitor.Position> positions) => positions.Sum(x => Math.Max(0, x.Last - x.Progress));

    private static async Task UntilAsync(string what, Func<Task<bool>> isTrue, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!await isTrue())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException($"Waited {timeout} until {what}");
            await Task.Delay(500);
        }

        Log(what);
    }

    private static async Task KillAsync(Cluster cluster, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(Random.Shared.Next(4_000, 10_000), token);
                await cluster.KillRandomAsync();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // From then on 53 has the side effects everywhere, and a release may drop 52
    private static async Task<bool> HasCaughtUpAsync() => await StateAsync() is "Promoted" or "Retired";

    private static async Task<string?> StateAsync()
    {
        await using var conn = new NpgsqlConnection(Topology.ConnectionTo(Topology.Main));
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"select state from {Topology.Schema}.mt_event_projection_rollouts where name = $1 and version = 53 and scope = ''", conn);
        command.Parameters.AddWithValue(WorkLogProjection.ProjectionName);
        return await command.ExecuteScalarAsync() as string;
    }

    private static async Task ReleaseAsync(Release release)
    {
        // As the command line would: from a store of its own
        await using var store = DocumentStore.For(m => Node.ConfigureStore(m, release));
        Log($"released: {await store.Advanced.ProjectionRollouts.ReleaseAsync(WorkLogProjection.ProjectionName, release.Version)}");
    }

    private static async Task<DocumentStore> SeedAsync()
    {
        Log($"{Topology.Databases} databases, {Topology.TenantsPerDatabase} tenants each, {Topology.History} events of history per tenant");
        await using (var admin = new NpgsqlConnection(Topology.ConnectionTo("postgres")))
        {
            await admin.OpenAsync();
            foreach (var name in Topology.AllDatabases.Select(Topology.DatabaseName).Prepend(Topology.Main))
            {
                await using var drop = new NpgsqlCommand($"drop database if exists {name} with (force)", admin);
                await drop.ExecuteNonQueryAsync();
                await using var create = new NpgsqlCommand($"create database {name}", admin);
                await create.ExecuteNonQueryAsync();
            }
        }

        await using (var main = new NpgsqlConnection(Topology.ConnectionTo(Topology.Main)))
        {
            await main.OpenAsync();
            await using var table = new NpgsqlCommand(
                "create table messages (tenant text, number int, effect_id uuid primary key, node text, member text, at timestamptz default now())", main);
            await table.ExecuteNonQueryAsync();
        }

        var store = DocumentStore.For(m => Node.ConfigureStore(m, null));
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await Parallel.ForEachAsync(Topology.AllDatabases, async (database, token) =>
        {
            foreach (var tenant in Topology.TenantsOf(database))
            {
                await store.Advanced.AddTenantToShardAsync(tenant, Topology.DatabaseName(database), token);
                var number = 0;

                // The last tenth has side effects
                foreach (var page in Enumerable.Range(0, Topology.History).Chunk(1000))
                {
                    await using var session = store.LightweightSession(tenant);
                    foreach (var i in page)
                    {
                        object e = i < Topology.History * 9 / 10 ? new WorkImported(++number) : new WorkLogged(++number);
                        session.Events.Append(Topology.StreamOf(tenant, i % Topology.StreamsPerTenant), e);
                    }

                    await session.SaveChangesAsync(token);
                }
            }
        });
        Log("seeded");
        return store;
    }

    /// <summary>One event at a time for a random stream of a random tenant, until told to stop</summary>
    private static async Task<int> WriteAsync(IDocumentStore store, CancellationToken token)
    {
        var perSecond = Topology.Number("ROLLOUT_EVENTS_PER_SECOND", 100);
        var numbers = Topology.AllTenants.ToDictionary(x => x, _ => Topology.History);
        var appended = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / perSecond));
        while (!token.IsCancellationRequested)
        {
            var tenant = Topology.AllTenants[Random.Shared.Next(Topology.AllTenants.Length)];
            try
            {
                await using var session = store.LightweightSession(tenant);
                session.Events.Append(Topology.StreamOf(tenant, Random.Shared.Next(Topology.StreamsPerTenant)),
                    new WorkLogged(++numbers[tenant]));
                await session.SaveChangesAsync(CancellationToken.None);
                appended++;
                await timer.WaitForNextTickAsync(token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                Log("append failed: " + e.Message);
            }
        }

        return appended;
    }
}
