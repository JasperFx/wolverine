using System.Diagnostics;
using System.Text.Json;
using IntegrationTests;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace KafkaPerfRig;

/// <summary>
///     GH-6936, cell 5. How a node copes with a large population of registered actors: <c>RIG_GAMES</c> actors are
///     registered first (each started by its own message, as an application would), then a fresh node starts on the same
///     database and the cell records how long its slots take to load them (the slots' own "Loaded N registered actor(s)"
///     log events), how much the managed heap grew, and how long until a message to one of them is handled.
///     Role <c>actor-population</c>; Solo, PostgreSQL slots (<c>RIG_ACTOR_SLOT_COUNT</c>, default 4), lightweight saga
///     tables. Results go to <c>actor-population-summary.json</c>.
/// </summary>
public static class ActorPopulationLane
{
    public static async Task RunAsync(RigConfig cfg)
    {
        // RIG_ACTORS, or the older RIG_GAMES
        var count = cfg.Actors;
        var requested = count;
        var slotCount = int.TryParse(Environment.GetEnvironmentVariable("RIG_ACTOR_SLOT_COUNT"), out var s) ? s : 4;
        var schema = cfg.PostgresSchema;
        var ids = Enumerable.Range(0, count).Select(i => idOf(cfg.RunId, i)).ToArray();

        // ---- seed: register the population through the actors' own starting messages -----------------------------
        var seeding = Stopwatch.StartNew();
        // Ten actors at a time per slot while seeding: the default of 50 per slot, times four slots, starting new actors at
        // once, wants more connections than Npgsql's default pool of 100 holds, and the starts that time out waiting for
        // one are dead-lettered (seen on the first run of this cell)
        using (var seeder = build(schema, slotCount, null, seeding: true))
        {
            await seeder.StartAsync();
            var bus = seeder.MessageBus();
            foreach (var chunk in ids.Chunk(1000))
            {
                await Task.WhenAll(chunk.Select(id => bus.SendAsync(new RigStartCounter(id)).AsTask()));
            }

            var progress = Stopwatch.StartNew();
            long registered = 0;
            while (progress.Elapsed < TimeSpan.FromMinutes(1))
            {
                var now = await registeredAsync(schema);
                if (now != registered) progress.Restart();
                registered = now;
                if (registered >= count) break;
                await Task.Delay(1000);
            }

            count = (int)Math.Min(count, registered);

            Console.WriteLine($"[rig] actor-population: {registered} of {requested} registered in {seeding.Elapsed.TotalSeconds:F1}s");
            await seeder.StopAsync();
        }

        // ---- measure: a fresh node on the same database ----------------------------------------------------------
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var heapBefore = GC.GetTotalMemory(true);

        var loads = new SlotLoadLog(slotCount);
        RigCounter.Probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var host = build(schema, slotCount, loads);
        var started = Stopwatch.StartNew();
        await host.StartAsync();
        var startAsync = started.Elapsed;

        // A message to one of the registered actors, straight away
        var probeSent = started.Elapsed;
        await host.MessageBus().SendAsync(new RigTick { CounterId = ids[count / 2], Seq = RigCounter.ProbeSeq, Warmup = true });

        var probeTask = RigCounter.Probe.Task.WaitAsync(TimeSpan.FromMinutes(30));
        var loadedTask = loads.AllLoaded.WaitAsync(TimeSpan.FromMinutes(30));
        await probeTask;
        var probeHandled = started.Elapsed;
        await loadedTask;
        var loaded = started.Elapsed;

        var heapAfter = GC.GetTotalMemory(true);

        var result = new
        {
            harness = "wolverine-actor-population",
            actors = count,
            requested,
            slotCount,
            seedSeconds = Math.Round(seeding.Elapsed.TotalSeconds, 1),
            startAsyncMs = Math.Round(startAsync.TotalMilliseconds),
            slotsLoadedMs = Math.Round(loaded.TotalMilliseconds),
            loadedPerSlot = loads.Counts,
            firstMessageAfterStartMs = Math.Round(probeHandled.TotalMilliseconds),
            firstMessageAfterSendMs = Math.Round((probeHandled - probeSent).TotalMilliseconds),
            heapGrowthMb = Math.Round((heapAfter - heapBefore) / 1024.0 / 1024.0, 1),
            heapBytesPerActor = count == 0 ? 0 : Math.Round((heapAfter - heapBefore) / (double)count),
            errorsLoggedWhileStarting = loads.Errors
        };

        await host.StopAsync();

        Directory.CreateDirectory(cfg.OutDir);
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(cfg.OutDir, "actor-population-summary.json"), json);
        Console.WriteLine($"[rig] actor-population: {json}");
    }

    private static IHost build(string schema, int slotCount, SlotLoadLog? loads, bool seeding = false)
    {
        return RigHost.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Warning);
                if (loads != null)
                {
                    // Only the slot load events, at Debug, and only to this provider
                    logging.AddProvider(loads);
                    logging.AddFilter<SlotLoadLog>(null, LogLevel.Debug);
                }
            })
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.ServiceName = "actor-rig-population";
                opts.ApplicationAssembly = typeof(RigCounter).Assembly;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<RigCounter>();
                opts.AddSagaType<RigCounter>();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, schema)
                    .EnableMessageTransport(x => x.TransportSchemaName($"{schema}_queues").AutoProvision());

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("rigactors", slotCount));
                    if (seeding) actors.MaxConcurrentActorsPerSlot = 10;
                });
            })
            .Build();
    }

    private static async Task<long> registeredAsync(string schema)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select count(*) from {schema}.wolverine_actors";
        try
        {
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
        catch (PostgresException)
        {
            return 0;
        }
    }

    private static Guid idOf(string runId, int index)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"population/{runId}/{index}"));
        return new Guid(bytes);
    }

    /// <summary>Watches for each slot's "Loaded {Count} registered actor(s) into actor slot {Slot}" event</summary>
    private sealed class SlotLoadLog(int slotCount) : ILoggerProvider, ILogger
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<int> _counts = new();
        private int _errors;

        public int Errors => _errors;

        public Task AllLoaded => _all.Task;

        public int[] Counts
        {
            get
            {
                lock (_counts) return _counts.ToArray();
            }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Interlocked.Increment(ref _errors);
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> values) return;

            string? format = null;
            object? loaded = null;
            foreach (var pair in values)
            {
                if (pair.Key == "{OriginalFormat}") format = pair.Value as string;
                else if (pair.Key == "Count") loaded = pair.Value;
            }

            if (format == null || !format.StartsWith("Loaded {Count} registered actor(s)", StringComparison.Ordinal)) return;

            lock (_counts)
            {
                _counts.Add(Convert.ToInt32(loaded));
                if (_counts.Count >= slotCount) _all.TrySetResult();
            }
        }

        public void Dispose()
        {
        }
    }
}
