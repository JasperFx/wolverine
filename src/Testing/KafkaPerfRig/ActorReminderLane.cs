using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text.Json;
using IntegrationTests;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace KafkaPerfRig;

/// <summary>
///     GH-6936, cell 6. Durable interval reminders: what holding them costs a slot, how late they fire, and the burst when
///     a slot starts with all of them overdue. Role <c>actor-reminders</c>; Solo, one PostgreSQL queue slot by default
///     (<c>RIG_ACTOR_SLOT_COUNT</c>), lightweight saga tables.
///     <para>
///         <c>RIG_ACTORS</c> actors are registered first through their own starting messages, each with one interval
///         reminder named "tick" first due a day later. Before a fresh node starts on the same database, the rig rewrites
///         the reminder rows for the mode (<c>RIG_REMINDER_MODE</c>):
///     </para>
///     <list type="bullet">
///         <item><c>none</c>: the same actors with no reminders at all, the baseline for <c>idle</c></item>
///         <item><c>idle</c>: left a day away. Measures the node's CPU and allocations while the slot holds them and polls
///         once a second, against <c>none</c>, and times the poll's own work by calling Wolverine's
///         <c>ActorSlotReminders.TakeDue</c> and <c>NextDue</c> (internal, reached by reflection) over the same number of
///         reminders</item>
///         <item><c>firing</c>: every <c>RIG_REMINDER_INTERVAL_S</c>, spread evenly over the interval by a hash of the
///         actor's identity, starting <c>RIG_WARMUP_S</c> after the node started. Measures firings per second, how late
///         each one reached its handler, the execution time of a firing (the actor's state saved and the reminder moved on,
///         in one transaction) and the node's CPU</item>
///         <item><c>overdue</c>: all due a minute before the node starts, then hourly. Measures how long until every one
///         has fired once, and how late they were. <c>RIG_REMINDER_MAX_PER_POLL</c> sets
///         <c>MaxRemindersPerPoll</c></item>
///     </list>
///     <para>
///         Each reminder's message carries the time its first occurrence was due (written into its row by the rig), so the
///         handler knows when each firing was due: that plus the actor's count of firings times the interval.
///     </para>
/// </summary>
public static class ActorReminderLane
{
    private static readonly ConcurrentQueue<double> _lateness = new();
    private static readonly ConcurrentQueue<double> _sinceStart = new();
    private static readonly ConcurrentQueue<double> _deliveryLateness = new();
    private static readonly ConcurrentQueue<double> _execution = new();
    private static readonly ConcurrentQueue<double> _mailboxWait = new();
    private static long _fired;
    private static long _measuredFired;

    public static async Task RunAsync(RigConfig cfg)
    {
        var mode = Environment.GetEnvironmentVariable("RIG_REMINDER_MODE") ?? "idle";
        var count = cfg.Actors;
        var slotCount = int.TryParse(Environment.GetEnvironmentVariable("RIG_ACTOR_SLOT_COUNT"), out var s) ? s : 1;
        var intervalSeconds = double.TryParse(Environment.GetEnvironmentVariable("RIG_REMINDER_INTERVAL_S"), out var i)
            ? i
            : 100;
        int? maxPerPoll = int.TryParse(Environment.GetEnvironmentVariable("RIG_REMINDER_MAX_PER_POLL"), out var m) ? m : null;
        var schema = cfg.PostgresSchema;
        var ids = Enumerable.Range(0, count).Select(x => idOf(cfg.RunId, x)).ToArray();

        // ---- seed ---------------------------------------------------------------------------------------------------
        var seeding = Stopwatch.StartNew();
        using (var seeder = build(schema, slotCount, null, null))
        {
            await seeder.StartAsync();
            var bus = seeder.MessageBus();
            var withReminder = mode != "none";
            foreach (var chunk in ids.Chunk(1000))
            {
                await Task.WhenAll(chunk.Select(id => bus.SendAsync(new RigReminderStart(id, withReminder)).AsTask()));
            }

            var progress = Stopwatch.StartNew();
            long registered = 0, reminders = 0;
            while (progress.Elapsed < TimeSpan.FromMinutes(1))
            {
                var (r, rem) = await countsAsync(schema);
                if (r != registered || rem != reminders) progress.Restart();
                registered = r;
                reminders = rem;
                if (registered >= count && (!withReminder || reminders >= count)) break;
                await Task.Delay(1000);
            }

            Console.WriteLine(
                $"[rig] actor-reminders: {registered} actors and {reminders} reminders of {count} seeded in {seeding.Elapsed.TotalSeconds:F1}s");
            await seeder.StopAsync();
        }

        var seedSeconds = seeding.Elapsed.TotalSeconds;

        // ---- set the reminders up for the mode ----------------------------------------------------------------------
        var nodeStartsAt = DateTimeOffset.UtcNow.AddSeconds(2);
        RigReminderActor.IntervalMs = (long)(intervalSeconds * 1000);
        if (mode == "firing")
        {
            await rewriteAsync(schema, nodeStartsAt.AddSeconds(cfg.WarmupSeconds), RigReminderActor.IntervalMs, spread: true);
        }
        else if (mode == "overdue")
        {
            RigReminderActor.IntervalMs = 3_600_000;
            await rewriteAsync(schema, nodeStartsAt.AddMinutes(-1), RigReminderActor.IntervalMs, spread: false);
        }

        // ---- measure: a fresh node ----------------------------------------------------------------------------------
        var log = new ReminderLog();
        using var listener = listenToMetrics();
        var process = Process.GetCurrentProcess();

        while (DateTimeOffset.UtcNow < nodeStartsAt) await Task.Delay(50);

        using var host = build(schema, slotCount, log, maxPerPoll);
        log.StartedAt = Stopwatch.GetTimestamp();
        var started = Stopwatch.StartNew();
        RigReminderActor.NodeStartedAt = DateTimeOffset.UtcNow;
        RigReminderActor.MeasureFrom = long.MaxValue;
        RigReminderActor.MeasureUntil = long.MaxValue;
        await host.StartAsync();
        var startAsyncMs = started.Elapsed.TotalMilliseconds;

        object result;
        if (mode == "overdue")
        {
            RigReminderActor.MeasureFrom = 0;
            var allFired = Stopwatch.StartNew();
            var deadline = TimeSpan.FromMinutes(10);
            long last = 0;
            var stalled = Stopwatch.StartNew();
            while (Interlocked.Read(ref _fired) < count && allFired.Elapsed < deadline && stalled.Elapsed < TimeSpan.FromSeconds(60))
            {
                var now = Interlocked.Read(ref _fired);
                if (now != last) stalled.Restart();
                last = now;
                await Task.Delay(100);
            }

            var drainMs = started.Elapsed.TotalMilliseconds;
            result = new
            {
                harness = "wolverine-actor-reminders",
                mode,
                actors = count,
                slotCount,
                maxRemindersPerPoll = maxPerPoll,
                seedSeconds = Math.Round(seedSeconds, 1),
                startAsyncMs = Math.Round(startAsyncMs),
                remindersLoadedMs = log.LoadedAtMs(),
                remindersLoaded = log.Loaded,
                fired = Interlocked.Read(ref _fired),
                allFiredAfterStartMs = Math.Round(drainMs),
                firedPerSecond = Math.Round(Interlocked.Read(ref _fired) / Math.Max(0.001, (drainMs - startAsyncMs) / 1000.0), 1),
                handledAfterNodeStartMs = Stats.Percentiles(_sinceStart.ToArray()),
                handlerLatenessMs = Stats.Percentiles(_lateness.ToArray()),
                deliveryLatenessMs = Stats.Percentiles(_deliveryLateness.ToArray()),
                mailboxWaitMs = Stats.Percentiles(_mailboxWait.ToArray()),
                executionMs = Stats.Percentiles(_execution.ToArray()),
                errorsLogged = log.Errors,
                deadLetters = await deadLettersAsync(schema)
            };
        }
        else
        {
            // The node settles first (the slot loads its actors and reminders), then one measured window
            await Task.Delay(TimeSpan.FromSeconds(cfg.WarmupSeconds));
            RigReminderActor.MeasureFrom = Stopwatch.GetTimestamp();
            RigReminderActor.MeasureUntil = RigReminderActor.MeasureFrom + (long)(cfg.DurationSeconds * Stopwatch.Frequency);

            process.Refresh();
            var cpuBefore = process.TotalProcessorTime;
            var allocatedBefore = GC.GetTotalAllocatedBytes();
            var window = Stopwatch.StartNew();
            await Task.Delay(TimeSpan.FromSeconds(cfg.DurationSeconds));
            var windowSeconds = window.Elapsed.TotalSeconds;
            process.Refresh();
            var cpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            var allocated = GC.GetTotalAllocatedBytes() - allocatedBefore;

            var poll = mode == "idle" ? TimeThePoll(count) : null;

            result = new
            {
                harness = "wolverine-actor-reminders",
                mode,
                actors = count,
                slotCount,
                intervalSeconds = mode == "firing" ? intervalSeconds : (double?)null,
                seedSeconds = Math.Round(seedSeconds, 1),
                startAsyncMs = Math.Round(startAsyncMs),
                remindersLoadedMs = log.LoadedAtMs(),
                remindersLoaded = log.Loaded,
                windowSeconds = Math.Round(windowSeconds, 1),
                cpuMsPerSecond = Math.Round(cpuMs / windowSeconds, 1),
                allocatedMbPerSecond = Math.Round(allocated / 1024.0 / 1024.0 / windowSeconds, 2),
                firedInWindow = Interlocked.Read(ref _measuredFired),
                firedPerSecond = Math.Round(Interlocked.Read(ref _measuredFired) / windowSeconds, 1),
                expectedPerSecond = mode == "firing" ? Math.Round(count / intervalSeconds, 1) : 0,
                handlerLatenessMs = Stats.Percentiles(_lateness.ToArray()),
                deliveryLatenessMs = Stats.Percentiles(_deliveryLateness.ToArray()),
                mailboxWaitMs = Stats.Percentiles(_mailboxWait.ToArray()),
                executionMs = Stats.Percentiles(_execution.ToArray()),
                poll,
                errorsLogged = log.Errors,
                deadLetters = await deadLettersAsync(schema)
            };
        }

        await host.StopAsync();

        Directory.CreateDirectory(cfg.OutDir);
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(cfg.OutDir, "actor-reminders-summary.json"), json);
        Console.WriteLine($"[rig] actor-reminders: {json}");
    }

    /// <summary>
    ///     The work one reminder poll does, timed directly: <c>FireDueReminders</c> asks the slot's
    ///     <c>ActorSlotReminders.TakeDue(now, MaxRemindersPerPoll)</c> every <c>ReminderPollingTime</c> (1 s), and the slot
    ///     asks <c>NextDue</c> when it works out its next wake-up. Both scan every reminder the slot holds under its lock.
    ///     Reached by reflection because the type is internal; the rig adds no hook to Wolverine
    /// </summary>
    public static object TimeThePoll(int count)
    {
        var type = typeof(ActorAttribute).Assembly.GetType("Wolverine.Actors.ActorSlotReminders", throwOnError: true)!;
        var reminders = Activator.CreateInstance(type, nonPublic: true)!;
        var load = type.GetMethod("Load", BindingFlags.Instance | BindingFlags.Public)!;
        var takeDue = (Func<DateTimeOffset, int?, IReadOnlyList<ActorReminder>>)Delegate.CreateDelegate(
            typeof(Func<DateTimeOffset, int?, IReadOnlyList<ActorReminder>>), reminders,
            type.GetMethod("TakeDue", BindingFlags.Instance | BindingFlags.Public)!);
        var nextDue = (Func<Func<string, bool>, DateTimeOffset?>)Delegate.CreateDelegate(
            typeof(Func<Func<string, bool>, DateTimeOffset?>), reminders,
            type.GetMethod("NextDue", BindingFlags.Instance | BindingFlags.Public)!);

        var now = DateTimeOffset.UtcNow;
        var all = Enumerable.Range(0, count).Select(x => new ActorReminder
        {
            ActorUri = $"rig-reminder://{Guid.NewGuid()}", Name = "tick", Alias = "rig-reminder",
            MessageType = "rig-reminder-tick", Body = "{}", NextDue = now.AddDays(1), Interval = TimeSpan.FromHours(1)
        }).ToArray();
        load.Invoke(reminders, [all]);

        double timeIt(Action action, int iterations)
        {
            action();
            var sw = Stopwatch.StartNew();
            for (var n = 0; n < iterations; n++) action();
            return Math.Round(sw.Elapsed.TotalMilliseconds / iterations, 3);
        }

        var takeDueNone = timeIt(() => takeDue(now, null), 200);
        var nextDueMs = timeIt(() => nextDue(_ => false), 200);

        // One percent due: the first call takes them (marks them in flight), later calls find nothing new, so this is
        // timed once per fresh load
        var due = all.Take(count / 100).Select(x => x with { NextDue = now.AddSeconds(-1) }).ToArray();
        var mixed = all.Skip(count / 100).Concat(due).ToArray();
        var samples = new List<double>();
        for (var n = 0; n < 20; n++)
        {
            load.Invoke(reminders, [mixed]);
            var sw = Stopwatch.StartNew();
            takeDue(now, null);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        return new
        {
            reminders = count,
            takeDueNothingDueMs = takeDueNone,
            takeDueOnePercentDueMs = Math.Round(samples.OrderBy(x => x).ElementAt(samples.Count / 2), 3),
            nextDueMs
        };
    }

    private static IHost build(string schema, int slotCount, ReminderLog? log, int? maxPerPoll)
    {
        return RigHost.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Warning);
                if (log != null)
                {
                    logging.AddProvider(log);
                    logging.AddFilter<ReminderLog>(null, LogLevel.Debug);
                }
            })
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.ServiceName = "actor-rig-reminders";
                opts.ApplicationAssembly = typeof(RigReminderActor).Assembly;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<RigReminderActor>();
                opts.AddSagaType<RigReminderActor>();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, schema)
                    .EnableMessageTransport(x => x.TransportSchemaName($"{schema}_queues").AutoProvision());

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("rigreminders", slotCount));
                    if (maxPerPoll is { } max) actors.MaxRemindersPerPoll = max;
                });
            })
            .Build();
    }

    // The reminder rows for the mode: first due at `first` (spread over one interval by a hash of the actor's identity),
    // and the message carrying that time, so the handler knows when each firing was due
    private static async Task rewriteAsync(string schema, DateTimeOffset first, long intervalMs, bool spread)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        var due = spread
            ? "(@first + ((abs(hashtext(uri)::bigint) % @interval) * interval '1 millisecond'))"
            : "@first";
        cmd.CommandText = $"""
            update {schema}.{DatabaseConstants.ActorRemindersTableName}
            set next_due = {due},
                interval_ms = @interval,
                body = json_build_object('FirstDueMs', (extract(epoch from {due}) * 1000)::bigint)::text
            """;
        cmd.Parameters.AddWithValue("first", first);
        cmd.Parameters.AddWithValue("interval", intervalMs);
        cmd.CommandTimeout = 300;
        var rows = await cmd.ExecuteNonQueryAsync();
        Console.WriteLine($"[rig] actor-reminders: rewrote {rows} reminder rows (first due {first:O}, every {intervalMs} ms, spread={spread})");
    }

    private static async Task<(long actors, long reminders)> countsAsync(string schema)
    {
        try
        {
            await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"select (select count(*) from {schema}.{DatabaseConstants.ActorsTableName}), (select count(*) from {schema}.{DatabaseConstants.ActorRemindersTableName})";
            await using var reader = await cmd.ExecuteReaderAsync();
            await reader.ReadAsync();
            return (reader.GetInt64(0), reader.GetInt64(1));
        }
        catch (PostgresException)
        {
            return (0, 0);
        }
    }

    private static async Task<long> deadLettersAsync(string schema)
    {
        try
        {
            await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select count(*) from {schema}.{DatabaseConstants.DeadLetterTable}";
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
        catch (PostgresException)
        {
            return -1;
        }
    }

    internal static void Fired(double latenessMs, double sinceStartMs, bool measured)
    {
        Interlocked.Increment(ref _fired);
        if (!measured) return;
        Interlocked.Increment(ref _measuredFired);
        _lateness.Enqueue(latenessMs);
        _sinceStart.Enqueue(sinceStartMs);
    }

    private static MeterListener listenToMetrics()
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name is MetricsConstants.ActorReminderLateness or MetricsConstants.ExecutionTime
                or MetricsConstants.ActorMailboxWait)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (!RigReminderActor.Measuring()) return;

            if (instrument.Name == MetricsConstants.ActorReminderLateness)
            {
                _deliveryLateness.Enqueue(value);
            }
            else if (instrument.Name == MetricsConstants.ActorMailboxWait)
            {
                _mailboxWait.Enqueue(value);
            }
            else
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == MetricsConstants.MessageTypeKey && tag.Value is string type &&
                        type.EndsWith(nameof(RigReminderTick), StringComparison.Ordinal))
                    {
                        _execution.Enqueue(value);
                        break;
                    }
                }
            }
        });

        listener.Start();
        return listener;
    }

    // Deterministic ids, new ones for every run
    private static Guid idOf(string runId, int index)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"reminders/{runId}/{index}"));
        return new Guid(bytes);
    }

    /// <summary>Errors logged, and when the slot logged "Loaded {Count} actor reminder(s) into actor slot {Slot}"</summary>
    private sealed class ReminderLog : ILoggerProvider, ILogger
    {
        private int _errors;
        private long _loadedAt;
        private int _loaded;

        public int Errors => _errors;
        public int Loaded => _loaded;

        // Stopwatch timestamp of the node's start, set just before it starts
        public long StartedAt { get; set; }

        public double? LoadedAtMs()
        {
            var at = Interlocked.Read(ref _loadedAt);
            return at == 0 ? null : Math.Round(Stopwatch.GetElapsedTime(StartedAt, at).TotalMilliseconds);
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

            if (format == null || !format.StartsWith("Loaded {Count} actor reminder(s)", StringComparison.Ordinal)) return;

            Interlocked.Add(ref _loaded, Convert.ToInt32(loaded));
            Interlocked.Exchange(ref _loadedAt, Stopwatch.GetTimestamp());
        }

        public void Dispose()
        {
        }
    }
}

public record RigReminderStart([property: SagaIdentity] Guid ActorId, bool WithReminder);

/// <summary>A reminder's message: the time its first occurrence was due, in Unix milliseconds, written by the rig</summary>
public class RigReminderTick
{
    public long FirstDueMs { get; set; }
}

/// <summary>GH-6936, cell 6. An actor whose only work is its interval reminder: count the firing and save</summary>
[WolverineIgnore]
[Actor("rig-reminder")]
public class RigReminderActor : Actor
{
    public static long IntervalMs;
    public static DateTimeOffset NodeStartedAt;
    public static long MeasureFrom = long.MaxValue;
    public static long MeasureUntil = long.MaxValue;

    public Guid Id { get; set; }
    public long Fired { get; set; }

    public static bool Measuring()
    {
        var now = Stopwatch.GetTimestamp();
        return now >= Volatile.Read(ref MeasureFrom) && now < Volatile.Read(ref MeasureUntil);
    }

    public static RigReminderActor Start(RigReminderStart command)
    {
        var actor = new RigReminderActor { Id = command.ActorId };
        if (command.WithReminder)
        {
            actor.ScheduleReminder("tick", new RigReminderTick(), TimeSpan.FromHours(1), DateTimeOffset.UtcNow.AddDays(1));
        }

        return actor;
    }

    public void Handle(RigReminderTick tick)
    {
        var now = DateTimeOffset.UtcNow;
        var dueMs = tick.FirstDueMs + Fired * IntervalMs;
        var lateness = (now - DateTimeOffset.FromUnixTimeMilliseconds(dueMs)).TotalMilliseconds;
        var sinceStart = (now - NodeStartedAt).TotalMilliseconds;
        Fired++;

        ActorReminderLane.Fired(lateness, sinceStart, Measuring());
    }
}
