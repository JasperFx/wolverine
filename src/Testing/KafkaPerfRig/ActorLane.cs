using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using IntegrationTests;
using JasperFx;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.RabbitMQ;
using Wolverine.RDBMS;
using Wolverine.Runtime.Partitioning;

namespace KafkaPerfRig;

/// <summary>
///     GH-6936. Actors in the rig. One actor type (<see cref="RigCounter" />) on a global partitioned topology whose
///     slots are PostgreSQL queues or RabbitMQ queues, its state in PostgreSQL's lightweight saga tables or a Marten
///     document. Its "before" twin (<c>RIG_ACTOR_AS_SAGA=1</c>) is the same counter as a plain <see cref="Saga" />
///     (<see cref="RigCounterSaga" />) on a global partitioned topology over the same slots, with no actors at all: every
///     message loads the saga from storage, and the slot's companion local queue runs its fixed lanes by saga id.
///     <para>
///         Roles: <c>actor-solo</c> is one node that publishes to its own actors, so every message takes the local
///         shortcut to its slot's companion queue (the slot transport is not on the path once the node has caught up).
///         <c>actor-node</c> is one member of a <c>Balanced</c> cluster; with <c>RIG_ACTOR_PUBLISH=1</c> it also
///         publishes. In a two-node cluster about half the messages cross to the other node through the slot transport,
///         which is the cell that measures the transport.
///     </para>
///     <para>
///         Knobs (all in <see cref="RigConfig" />): <c>RIG_ACTORS</c> (the number of actors, 1 = one hot actor),
///         <c>RIG_ACTOR_STORE</c> = lightweight | marten, <c>RIG_ACTOR_SLOTS</c> = postgresql | postgresql-notify |
///         rabbitmq, <c>RIG_ACTOR_SLOT_COUNT</c> (default 4), <c>RIG_ACTOR_CAP</c> (<c>MaxConcurrentActorsPerSlot</c>; 0
///         leaves the default of 50), <c>RIG_ACTOR_HOT</c> (the share of the traffic that goes to actor 0),
///         <c>RIG_ACTOR_AS_SAGA=1</c>, <c>RIG_ACTOR_RELOAD=1</c> (<c>ReloadOnEveryMessage</c>),
///         <c>RIG_ACTOR_SELF_SEND=1</c> (each actor sends its next message to itself), <c>RIG_ACTOR_SLOW_MS</c> (actor
///         1's handler takes this long), <c>RIG_ACTOR_TRACE=1</c> (the per-message stage split, see
///         <see cref="ActorStageTracer" />). <c>RIG_HANDLER_MS</c> defaults to the rig's 9 ms; actor cells set it to 0.
///     </para>
///     <para>
///         Recorded besides the usual stages: the actor's mailbox wait (<c>wolverine.actors.mailbox.wait</c>) and the
///         execution time Wolverine measures around the handler and its transaction (<c>wolverine.execution.time</c>),
///         through a <see cref="MeterListener" />.
///     </para>
/// </summary>
public static class ActorLane
{
    private static readonly ConcurrentQueue<double> _mailboxWait = new();
    private static readonly ConcurrentQueue<double> _executionTime = new();

    public static async Task RunAsync(RigConfig cfg, bool solo)
    {
        RigCounter.HandlerMs = cfg.HandlerMs;

        var publish = solo || envInt("RIG_ACTOR_PUBLISH", 0) == 1;
        var settleSeconds = envInt("RIG_ACTOR_SETTLE_S", solo ? 2 : 20);
        var nodeName = env("RIG_ACTOR_NODE", solo ? "solo" : publish ? "publisher" : "member");
        var schema = cfg.PostgresSchema;
        var asSaga = cfg.ActorAsSaga;
        var marten = cfg.ActorStore == "marten";
        var slotTransport = cfg.ActorSlots;
        var notify = slotTransport == "postgresql-notify";

        if (cfg.ActorTrace) ActorStageTracer.Start();
        using var listener = listenToMetrics();

        var builder = RigHost.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = solo ? DurabilityMode.Solo : DurabilityMode.Balanced;
                opts.ServiceName = "actor-rig";
                opts.ApplicationAssembly = typeof(RigCounter).Assembly;

                if (asSaga)
                {
                    opts.Discovery.DisableConventionalDiscovery().IncludeType<RigCounterSaga>();
                    opts.AddSagaType<RigCounterSaga>();
                }
                else
                {
                    opts.Discovery.DisableConventionalDiscovery().IncludeType<RigCounter>();
                    opts.AddSagaType<RigCounter>();
                }

                if (!solo)
                {
                    // Short cluster timings, as the actor specifications use, so the slots settle within the warmup
                    opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
                    opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
                    opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
                }

                if (marten)
                {
                    opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = schema;
                        m.DisableNpgsqlLogging = true;
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                    }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{schema}_queues");

                    opts.Services.AddResourceSetupOnStartup();
                    if (notify) opts.Transports.GetOrCreate<PostgresqlTransport>().EnableQueueNotifications = true;
                }
                else
                {
                    opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, schema)
                        .EnableMessageTransport(x =>
                        {
                            x.TransportSchemaName($"{schema}_queues").AutoProvision();
                            if (notify) x.EnableQueueNotifications();
                        });
                }

                if (slotTransport == "rabbitmq")
                {
                    opts.UseRabbitMq(new Uri(cfg.RabbitUri)).AutoProvision();
                }

                void slots(GlobalPartitionedMessageTopology t)
                {
                    if (slotTransport == "rabbitmq")
                    {
                        t.UseShardedRabbitQueues($"rig-actors-{cfg.RunId}", cfg.ActorSlotCount);
                    }
                    else
                    {
                        t.UseShardedPostgresqlQueues("rigactors", cfg.ActorSlotCount);
                    }
                }

                if (asSaga)
                {
                    // The "before" twin: a plain saga, its messages grouped by saga id on the same slots
                    opts.MessagePartitioning.UseInferredMessageGrouping().GlobalPartitioned(t =>
                    {
                        slots(t);
                        t.Message<RigStartCounter>();
                        t.Message<RigTick>();
                        t.Message<RigSelfTick>();
                    });
                }
                else
                {
                    opts.UseActors(actors =>
                    {
                        actors.GlobalPartitioned(slots);
                        if (cfg.ActorCap > 0) actors.MaxConcurrentActorsPerSlot = cfg.ActorCap;
                        actors.ReloadOnEveryMessage = cfg.ActorReload;
                    });
                }
            });

        using var host = builder.Build();
        await host.StartAsync();

        var actorCount = cfg.Actors;
        Console.WriteLine(
            $"[rig] actor-{(solo ? "solo" : "node")} '{nodeName}' up: {cfg.Describe()} as={(asSaga ? "saga" : "actor")} store={cfg.ActorStore} slots={slotTransport}x{cfg.ActorSlotCount} actors={actorCount} cap={(cfg.ActorCap > 0 ? cfg.ActorCap : 50)} reload={cfg.ActorReload} hot={cfg.ActorHot} selfSend={cfg.ActorSelfSend} slowMs={cfg.ActorSlowMs} trace={cfg.ActorTrace} publish={publish}");

        var ids = Enumerable.Range(0, actorCount).Select(i => idOf(cfg.RunId, i)).ToArray();
        long published = 0;

        if (publish)
        {
            // Every node of the cluster owns its share of the slots before the actors start
            await Task.Delay(TimeSpan.FromSeconds(settleSeconds));

            var bus = host.MessageBus();
            var startedAt = Stopwatch.GetTimestamp();
            foreach (var id in ids) await bus.SendAsync(new RigStartCounter(id));

            Console.WriteLine($"[rig] sent {ids.Length} starts in {Stopwatch.GetElapsedTime(startedAt).TotalSeconds:F1}s");

            // The starts are handled before the measured traffic begins
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, 1 + actorCount / 2000)));

            if (cfg.ActorSelfSend)
            {
                var now = Stopwatch.GetTimestamp();
                Volatile.Write(ref RigCounter.WarmupUntil, now + (long)(cfg.WarmupSeconds * Stopwatch.Frequency));
                Volatile.Write(ref RigCounter.SelfSendUntil,
                    now + (long)((cfg.WarmupSeconds + cfg.DurationSeconds) * Stopwatch.Frequency));
                foreach (var id in ids)
                {
                    await bus.SendAsync(new RigSelfTick { CounterId = id, Seq = 0, T0 = Stopwatch.GetTimestamp() });
                }

                await Task.Delay(TimeSpan.FromSeconds(cfg.WarmupSeconds + cfg.DurationSeconds));
                Console.WriteLine("[rig] self-send window over. Draining...");
            }
            else
            {
                var hotThreshold = (uint)(cfg.ActorHot * uint.MaxValue);

                // Actor 0 takes RIG_ACTOR_HOT of the traffic, the others share the rest evenly
                int actorFor(int seq)
                {
                    if (actorCount == 1) return 0;
                    if (cfg.ActorHot <= 0) return seq % actorCount;
                    var spread = unchecked((uint)seq * 2654435761u);
                    return spread < hotThreshold ? 0 : 1 + seq % (actorCount - 1);
                }

                RigTick tick(int seq, long t0, bool warmup, bool large)
                {
                    var index = actorFor(seq);
                    return new RigTick
                    {
                        CounterId = ids[index], Seq = seq, T0 = t0, Warmup = warmup,
                        Payload = large ? Payloads.Large : Payloads.Small, Large = large,
                        SlowMs = index == 1 ? cfg.ActorSlowMs : 0
                    };
                }

                var counters = await PublishLoops.RunAsync(cfg,
                    (_, seq, t0, warmup) => bus.SendAsync(tick(seq, t0, warmup, false)).AsTask(),
                    (_, seq, t0, warmup) => bus.SendAsync(tick(seq, t0, warmup, true)).AsTask());

                published = counters.small + counters.large;
                Console.WriteLine($"[rig] actors published: {counters.small} small, {counters.large} large. Draining...");
            }

            await Task.Delay(TimeSpan.FromSeconds(envInt("RIG_DRAIN_S", 15)));
        }
        else
        {
            // A member handles its share until the run tells it to stop
            var total = settleSeconds + 10 + cfg.WarmupSeconds + cfg.DurationSeconds + envInt("RIG_DRAIN_S", 15) + 10;
            await Task.Delay(TimeSpan.FromSeconds(total));
        }

        await host.StopAsync();
        if (cfg.ActorTrace) ActorStageTracer.Stop();

        var label = $"actor-{nodeName}";
        dumpMetrics(cfg.OutDir, label);
        ActorStageTracer.Dump(cfg.OutDir, label);
        StageRecorder.Dump(cfg.OutDir, label, new
        {
            harness = solo ? "wolverine-actor-solo" : "wolverine-actor-node",
            node = nodeName,
            arm = asSaga ? "saga" : cfg.ActorReload ? "actor-reload" : "actor",
            store = cfg.ActorStore,
            slots = slotTransport,
            slotCount = cfg.ActorSlotCount,
            actors = actorCount,
            maxConcurrentActorsPerSlot = cfg.ActorCap > 0 ? cfg.ActorCap : 50,
            reloadOnEveryMessage = cfg.ActorReload,
            hot = cfg.ActorHot,
            selfSend = cfg.ActorSelfSend,
            slowMs = cfg.ActorSlowMs,
            trace = cfg.ActorTrace,
            handlerMs = cfg.HandlerMs,
            publishers = cfg.Publishers,
            smallRate = cfg.SmallRate,
            published
        });
    }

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
                    // Only the counter's own messages (RigTick, RigSelfTick), not the starts
                    if (tag.Key == MetricsConstants.MessageTypeKey && tag.Value is string type &&
                        type.EndsWith("Tick", StringComparison.Ordinal))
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
            ["mailbox_wait_ms"] = Stats.Percentiles(_mailboxWait.ToArray()),
            ["execution_ms"] = Stats.Percentiles(_executionTime.ToArray()),
            ["handler_ms"] = Stats.Percentiles(RigCounter.HandlerTimes.ToArray())
        };

        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(outDir, $"{label}-actor-metrics.json"), json);
        Console.WriteLine($"[rig] {label} actor metrics:");
        Console.WriteLine(json);
    }

    private static string env(string key, string fallback) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : fallback;

    private static int envInt(string key, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(key), out var value) ? value : fallback;
}

public static class Stats
{
    public static Dictionary<string, double> Percentiles(double[] values)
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
}

public record RigStartCounter([property: SagaIdentity] Guid CounterId);

public class RigTick
{
    [SagaIdentity] public Guid CounterId { get; set; }
    public int Seq { get; set; }
    public long T0 { get; set; }
    public bool Warmup { get; set; }
    public bool Large { get; set; }
    public int SlowMs { get; set; }
    public string Payload { get; set; } = string.Empty;
}

/// <summary>GH-6936. The self-send step: the handler sends the next one to its own actor</summary>
public class RigSelfTick
{
    [SagaIdentity] public Guid CounterId { get; set; }
    public int Seq { get; set; }
    public long T0 { get; set; }
}

/// <summary>
///     GH-6936. What the actor and its saga twin both do with a message, so the two arms run the same code: count it,
///     and record its stages
/// </summary>
internal static class RigCounting
{
    public static async Task CountAsync(RigTick tick, Envelope envelope, Action count)
    {
        var t3 = Stopwatch.GetTimestamp();

        var delay = RigCounter.HandlerMs + tick.SlowMs;
        if (delay > 0) await Task.Delay(delay);

        count();

        var t4 = Stopwatch.GetTimestamp();
        if (!tick.Warmup) RigCounter.HandlerTimes.Enqueue((t4 - t3) * 1000.0 / Stopwatch.Frequency);
        ActorStageTracer.RecordHandler(envelope.Id, tick.T0, t3, t4, tick.Warmup);

        // No transport timestamp of its own: T2 == T3, so transit_ms is publish to handler entry, mailbox wait
        // included, and is recorded separately. The slow actor (cell 4) is recorded under its own kind
        var kind = tick.SlowMs > 0 ? "slow" : tick.Large ? "large" : "small";
        StageRecorder.Record(new StageSample(kind, tick.Warmup, tick.T0, t3, t3, t4));
    }

    public static RigSelfTick? Step(RigSelfTick tick, Envelope envelope, Guid id, Action count)
    {
        var t3 = Stopwatch.GetTimestamp();
        count();
        var t4 = Stopwatch.GetTimestamp();

        var warmup = t3 < Volatile.Read(ref RigCounter.WarmupUntil);
        if (!warmup) RigCounter.HandlerTimes.Enqueue((t4 - t3) * 1000.0 / Stopwatch.Frequency);
        ActorStageTracer.RecordHandler(envelope.Id, tick.T0, t3, t4, warmup);

        // T0 is when the previous step sent this one, so total_ms is one step: the send, the trip back to the actor's
        // mailbox, the commit of the previous step around it, and this handler
        StageRecorder.Record(new StageSample("small", warmup, tick.T0, t3, t3, t4));

        if (t4 >= Volatile.Read(ref RigCounter.SelfSendUntil)) return null;
        return new RigSelfTick { CounterId = id, Seq = tick.Seq + 1, T0 = Stopwatch.GetTimestamp() };
    }
}

/// <summary>
///     GH-6936. The rig's one actor type: it counts its ticks, so every message changes and saves its state. Implements
///     IRevisioned (through <see cref="Saga.Version" />) so it can be kept as a Marten document too
/// </summary>
[WolverineIgnore]
[Actor("rig-counter")]
public class RigCounter : Actor, IRevisioned
{
    public static int HandlerMs;
    public static long WarmupUntil;
    public static long SelfSendUntil;

    // GH-6936, cell 5: the population cell's one probe message, handled by whichever actor it is sent to
    public const int ProbeSeq = -6936;
    public static TaskCompletionSource? Probe;

    // Post-warmup handler times, so the commit can be worked out from the execution time
    public static readonly ConcurrentQueue<double> HandlerTimes = new();

    public Guid Id { get; set; }
    public long Ticks { get; set; }
    public int LastSeq { get; set; }

    public static RigCounter Start(RigStartCounter command) => new() { Id = command.CounterId };

    public Task Handle(RigTick tick, Envelope envelope)
    {
        if (tick.Seq == ProbeSeq)
        {
            Probe?.TrySetResult();
            return Task.CompletedTask;
        }

        return RigCounting.CountAsync(tick, envelope, () =>
        {
            Ticks++;
            LastSeq = tick.Seq;
        });
    }

    public RigSelfTick? Handle(RigSelfTick tick, Envelope envelope) =>
        RigCounting.Step(tick, envelope, Id, () =>
        {
            Ticks++;
            LastSeq = tick.Seq;
        });
}

/// <summary>
///     GH-6936, cell 1. The "before" twin of <see cref="RigCounter" />: the same members and the same handlers, as a plain
///     saga. On a global partitioned topology (RIG_ACTOR_AS_SAGA=1) it is loaded from storage for every message
/// </summary>
[WolverineIgnore]
public class RigCounterSaga : Saga, IRevisioned
{
    public Guid Id { get; set; }
    public long Ticks { get; set; }
    public int LastSeq { get; set; }

    public static RigCounterSaga Start(RigStartCounter command) => new() { Id = command.CounterId };

    public Task Handle(RigTick tick, Envelope envelope) =>
        RigCounting.CountAsync(tick, envelope, () =>
        {
            Ticks++;
            LastSeq = tick.Seq;
        });

    public RigSelfTick? Handle(RigSelfTick tick, Envelope envelope) =>
        RigCounting.Step(tick, envelope, Id, () =>
        {
            Ticks++;
            LastSeq = tick.Seq;
        });
}
