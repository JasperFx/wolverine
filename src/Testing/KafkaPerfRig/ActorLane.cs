using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using IntegrationTests;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.RDBMS;

namespace KafkaPerfRig;

/// <summary>
///     GH-6936. Actors in the rig. One actor type (<see cref="RigCounter" />) on a global partitioned topology whose
///     slots are PostgreSQL queues or RabbitMQ queues, its state in PostgreSQL's lightweight saga tables.
///     <para>
///         Roles: <c>actor-solo</c> is one node that publishes to its own actors, so every message takes the local
///         shortcut to its slot's companion queue (the slot transport is not on the path once the node has caught up).
///         <c>actor-node</c> is one member of a <c>Balanced</c> cluster; with <c>RIG_ACTOR_PUBLISH=1</c> it also
///         publishes. In a two-node cluster about half the messages cross to the other node through the slot transport,
///         which is the cell that measures the transport.
///     </para>
///     <para>
///         Knobs: <c>RIG_GAMES</c> is the number of actors (1 = one hot actor), <c>RIG_ACTOR_SLOTS</c> =
///         postgresql | rabbitmq, <c>RIG_ACTOR_SLOT_COUNT</c> (default 4), <c>RIG_ACTOR_MAX_CONCURRENT</c> (the slot's
///         <c>MaxConcurrentActorsPerSlot</c>; 0 leaves the default of 50), <c>RIG_ACTOR_RELOAD=1</c> turns on
///         <c>ReloadOnEveryMessage</c>: the same actor loaded from storage for every message, as a saga is, from the same
///         build. <c>RIG_HANDLER_MS</c> defaults to the rig's 9 ms; actor cells usually set it to 0.
///     </para>
///     <para>
///         Recorded besides the usual stages: the actor's mailbox wait (<c>wolverine.actors.mailbox.wait</c>) and the
///         execution time Wolverine measures around the handler and its transaction (<c>wolverine.execution.time</c>),
///         through a <see cref="MeterListener" />. Execution time minus the handler's own time is the commit (and the
///         generated code around the handler), the figure GH-6956 waits for.
///     </para>
/// </summary>
public static class ActorLane
{
    private static readonly ConcurrentQueue<double> _mailboxWait = new();
    private static readonly ConcurrentQueue<double> _executionTime = new();

    public static async Task RunAsync(RigConfig cfg, bool solo)
    {
        RigCounter.HandlerMs = cfg.HandlerMs;

        var slotTransport = env("RIG_ACTOR_SLOTS", "postgresql");
        var slotCount = envInt("RIG_ACTOR_SLOT_COUNT", 4);
        var maxConcurrent = envInt("RIG_ACTOR_MAX_CONCURRENT", 0);
        var reload = envInt("RIG_ACTOR_RELOAD", 0) == 1;
        var publish = solo || envInt("RIG_ACTOR_PUBLISH", 0) == 1;
        var settleSeconds = envInt("RIG_ACTOR_SETTLE_S", solo ? 2 : 20);
        var nodeName = env("RIG_ACTOR_NODE", solo ? "solo" : publish ? "publisher" : "member");
        var schema = cfg.PostgresSchema;

        using var listener = listenToMetrics();

        var builder = RigHost.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = solo ? DurabilityMode.Solo : DurabilityMode.Balanced;
                opts.ServiceName = "actor-rig";
                opts.ApplicationAssembly = typeof(RigCounter).Assembly;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<RigCounter>();
                opts.AddSagaType<RigCounter>();

                if (!solo)
                {
                    // Short cluster timings, as the actor specifications use, so the slots settle within the warmup
                    opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
                    opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
                    opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
                }

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, schema)
                    .EnableMessageTransport(x => x.TransportSchemaName($"{schema}_queues").AutoProvision());

                if (slotTransport == "rabbitmq")
                {
                    opts.UseRabbitMq(new Uri(cfg.RabbitUri)).AutoProvision();
                }

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t =>
                    {
                        if (slotTransport == "rabbitmq")
                        {
                            t.UseShardedRabbitQueues($"rig-actors-{cfg.RunId}", slotCount);
                        }
                        else
                        {
                            t.UseShardedPostgresqlQueues("rigactors", slotCount);
                        }
                    });

                    if (maxConcurrent > 0) actors.MaxConcurrentActorsPerSlot = maxConcurrent;
                    actors.ReloadOnEveryMessage = reload;
                });
            });

        using var host = builder.Build();
        await host.StartAsync();

        Console.WriteLine(
            $"[rig] actor-{(solo ? "solo" : "node")} '{nodeName}' up: {cfg.Describe()} slots={slotTransport}x{slotCount} actors={cfg.Games} maxConcurrent={(maxConcurrent > 0 ? maxConcurrent : 50)} reload={reload} publish={publish}");

        var ids = Enumerable.Range(0, cfg.Games).Select(i => idOf(cfg.RunId, i)).ToArray();

        if (publish)
        {
            // Every node of the cluster owns its share of the slots before the actors start
            await Task.Delay(TimeSpan.FromSeconds(settleSeconds));

            var bus = host.MessageBus();
            var startedAt = Stopwatch.GetTimestamp();
            foreach (var id in ids) await bus.SendAsync(new RigStartCounter(id));

            Console.WriteLine($"[rig] sent {ids.Length} starts in {Stopwatch.GetElapsedTime(startedAt).TotalSeconds:F1}s");

            var counters = await PublishLoops.RunAsync(cfg,
                (gameId, seq, t0, warmup) => bus.SendAsync(new RigTick
                {
                    CounterId = ids[indexOf(gameId)], Seq = seq, T0 = t0, Warmup = warmup, Payload = Payloads.Small
                }).AsTask(),
                (gameId, seq, t0, warmup) => bus.SendAsync(new RigTick
                {
                    CounterId = ids[indexOf(gameId)], Seq = seq, T0 = t0, Warmup = warmup, Payload = Payloads.Large,
                    Large = true
                }).AsTask());

            Console.WriteLine($"[rig] actors published: {counters.small} small, {counters.large} large. Draining...");
            await Task.Delay(TimeSpan.FromSeconds(envInt("RIG_DRAIN_S", 15)));
        }
        else
        {
            // A member handles its share until the run tells it to stop
            var total = settleSeconds + cfg.WarmupSeconds + cfg.DurationSeconds + envInt("RIG_DRAIN_S", 15) + 10;
            await Task.Delay(TimeSpan.FromSeconds(total));
        }

        await host.StopAsync();

        var label = $"actor-{nodeName}";
        dumpMetrics(cfg.OutDir, label);
        StageRecorder.Dump(cfg.OutDir, label, new
        {
            harness = solo ? "wolverine-actor-solo" : "wolverine-actor-node",
            node = nodeName,
            slots = slotTransport,
            slotCount,
            actors = cfg.Games,
            maxConcurrentActorsPerSlot = maxConcurrent > 0 ? maxConcurrent : 50,
            reloadOnEveryMessage = reload,
            handlerMs = cfg.HandlerMs,
            publishers = cfg.Publishers
        });
    }

    private static int indexOf(string gameId) => int.Parse(gameId.AsSpan(gameId.LastIndexOf('-') + 1));

    // The same ids on every node of one run, and new ones for every run
    private static Guid idOf(string runId, int index)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"{runId}/{index}"));
        return new Guid(bytes);
    }

    private static MeterListener listenToMetrics()
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name is MetricsConstants.ActorMailboxWait or MetricsConstants.ExecutionTime)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (instrument.Name == MetricsConstants.ActorMailboxWait)
            {
                _mailboxWait.Enqueue(value);
            }
            else if (instrument.Name == MetricsConstants.ExecutionTime)
            {
                foreach (var tag in tags)
                {
                    // Only the actor's own messages, not the starts
                    if (tag.Key == MetricsConstants.MessageTypeKey && tag.Value is string type &&
                        type.Contains(nameof(RigTick), StringComparison.Ordinal))
                    {
                        _executionTime.Enqueue(value);
                        break;
                    }
                }
            }
        });

        listener.Start();
        return listener;
    }

    private static void dumpMetrics(string outDir, string label)
    {
        Directory.CreateDirectory(outDir);
        var summary = new Dictionary<string, object>
        {
            ["mailbox_wait_ms"] = percentiles(_mailboxWait.ToArray()),
            ["execution_ms"] = percentiles(_executionTime.ToArray()),
            ["handler_ms"] = percentiles(RigCounter.HandlerTimes.ToArray())
        };

        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(outDir, $"{label}-actor-metrics.json"), json);
        Console.WriteLine($"[rig] {label} actor metrics:");
        Console.WriteLine(json);
    }

    private static Dictionary<string, double> percentiles(double[] values)
    {
        if (values.Length == 0) return new Dictionary<string, double> { ["count"] = 0 };

        Array.Sort(values);
        double at(double p)
        {
            var index = (int)Math.Ceiling(p / 100.0 * values.Length) - 1;
            return Math.Round(values[Math.Clamp(index, 0, values.Length - 1)], 3);
        }

        return new Dictionary<string, double>
        {
            ["count"] = values.Length,
            ["mean"] = Math.Round(values.Average(), 3),
            ["p50"] = at(50),
            ["p95"] = at(95),
            ["p99"] = at(99),
            ["max"] = Math.Round(values[^1], 3)
        };
    }

    private static string env(string key, string fallback) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : fallback;

    private static int envInt(string key, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(key), out var value) ? value : fallback;
}

public record RigStartCounter([property: SagaIdentity] Guid CounterId);

public class RigTick
{
    [SagaIdentity] public Guid CounterId { get; set; }
    public int Seq { get; set; }
    public long T0 { get; set; }
    public bool Warmup { get; set; }
    public bool Large { get; set; }
    public string Payload { get; set; } = string.Empty;
}

/// <summary>GH-6936. The rig's one actor type: it counts its ticks, so every message changes and saves its state</summary>
[WolverineIgnore]
[Actor("rig-counter")]
public class RigCounter : Actor
{
    public static int HandlerMs;

    // GH-6936, cell 5: the population cell's one probe message, handled by whichever actor it is sent to
    public const int ProbeSeq = -6936;
    public static TaskCompletionSource? Probe;

    // Post-warmup handler times, so the commit can be worked out from the execution time
    public static readonly ConcurrentQueue<double> HandlerTimes = new();

    public Guid Id { get; set; }
    public long Ticks { get; set; }
    public int LastSeq { get; set; }

    public static RigCounter Start(RigStartCounter command) => new() { Id = command.CounterId };

    public async Task Handle(RigTick tick)
    {
        if (tick.Seq == ProbeSeq)
        {
            Probe?.TrySetResult();
            return;
        }

        var t3 = Stopwatch.GetTimestamp();

        if (HandlerMs > 0)
        {
            await Task.Delay(HandlerMs);
        }

        Ticks++;
        LastSeq = tick.Seq;

        var t4 = Stopwatch.GetTimestamp();
        if (!tick.Warmup) HandlerTimes.Enqueue((t4 - t3) * 1000.0 / Stopwatch.Frequency);

        // No transport timestamp of its own: T2 == T3, so transit_ms is publish to handler entry, mailbox wait
        // included, and is recorded separately above
        StageRecorder.Record(new StageSample(tick.Large ? "large" : "small", tick.Warmup, tick.T0, t3, t3, t4));
    }
}
