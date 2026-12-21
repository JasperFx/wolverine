using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Configuration.Capabilities;
using Wolverine.Persistence.Durability;
using Wolverine.MySql;
using Wolverine.Oracle;
using Wolverine.Postgresql;
using Wolverine.Sqlite;
using Wolverine.SqlServer;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Util;

namespace DurabilityChaosRig;

/// <summary>
/// GH-6779 / GH-6789. The `recover` role: seed a backlog straight into the outbox or the inbox of a PostgreSQL message
/// store, owned by no node, then start one node and time how fast durable recovery drains it, sampling every second how
/// many recovered envelopes that node holds in memory. One process, no faults: this measures recovery, not crashes.
/// </summary>
/// <remarks>
/// <para>The outbox destination is <see cref="BenchTransport" />, a broker-free transport whose sends can be throttled
/// to a fixed rate, so a destination slower than recovery can be had on demand. Its sender is either a
/// <see cref="BatchedSender" /> (the shape of Kafka, Azure Service Bus, SQS, SNS, Pub/Sub, Redis Streams, MQTT, TCP and HTTP: a send returns once the
/// envelope is queued for a batch) or an inline sender that returns once the envelope is "delivered" (the shape of
/// RabbitMQ and the database queues).</para>
/// <para>Deliberately written against APIs that exist before GH-6779 too, so the same rig builds against main for a
/// before/after pair. The GH-6779 settings and the sending agent's queue depth are reached by reflection, and read as
/// absent on a build that does not have them.</para>
/// </remarks>
public static class RecoveryBench
{
    public const string InboxQueue = "bench-inbox";
    public const string OutboxDestination = "slow";

    private static string env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;

    public static string Mode => env("BENCH_MODE", "outbox");
    public static int Backlog => int.Parse(env("BENCH_BACKLOG", "10000"));
    public static double Rate => double.Parse(env("BENCH_RATE", "0"), CultureInfo.InvariantCulture);
    public static string SenderShape => env("BENCH_SENDER", "batched");
    public static int HandlerMs => int.Parse(env("BENCH_HANDLER_MS", "0"));
    public static int Parallel => int.Parse(env("BENCH_PARALLEL", "10"));
    public static int TimeoutSeconds => int.Parse(env("BENCH_TIMEOUT", "300"));
    public static string Schema => env("CHAOS_SCHEMA", "bench");
    public static string Label => env("BENCH_LABEL", "");
    public static string Settings => env("BENCH_SETTINGS", "");
    public static string? ResultsFile => Environment.GetEnvironmentVariable("BENCH_RESULTS");

    /// <summary>GH-6789: postgresql (default), sqlserver, mysql, oracle or sqlite</summary>
    public static string Store => env("BENCH_STORE", "postgresql");

    /// <summary>GH-6788 H3: how many measured nodes share the database, in this process. More than one runs Balanced</summary>
    public static int Nodes => int.Parse(env("BENCH_NODES", "1"));

    private static string _dir = "";

    public static BenchLedger Ledger { get; } = new();

    public static async Task<int> RunAsync()
    {
        var dir = env("CHAOS_DIR", Path.Combine(Path.GetTempPath(), "recovery-bench", DateTime.Now.ToString("yyyyMMdd-HHmmss")));
        Directory.CreateDirectory(dir);
        _dir = dir;

        if (Store == "postgresql") await dropSchemaAsync();

        // 1. A node that builds the schema and seeds the backlog, with recovery held off for an hour, then stops
        using (var seeder = buildHost(seeding: true))
        {
            await seeder.StartAsync();
            // GH-6789: every store but PostgreSQL (whose schema was dropped above) starts from empty tables
            if (Store != "postgresql") await seeder.Services.GetRequiredService<IMessageStore>().Admin.ClearAllAsync();
            var seedWatch = Stopwatch.StartNew();
            await seedAsync(seeder);
            Console.WriteLine($"Seeded {Backlog} {Mode} rows in {seedWatch.Elapsed.TotalSeconds:F1}s");
            await seeder.StopAsync();
        }

        // 2. The measured node(s). GH-6788 H3: more than one share the database in this process, under Balanced
        var hosts = Enumerable.Range(0, Nodes).Select(_ => buildHost(seeding: false)).ToArray();
        var host = hosts[0];
        Ledger.Restart();
        var started = Stopwatch.StartNew();
        await Task.WhenAll(hosts.Select(x => x.StartAsync()));
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var node = runtime.Options.Durability.AssignedNodeNumber;
        var store = host.Services.GetRequiredService<IMessageStore>();

        var timeline = new List<string> { "t,delivered,outbox_rows,outbox_owned,inbox_incoming,agent_depth,listener_queue,heap_mb" };
        var peakOwned = 0L;
        var peakDepth = -1;
        var peakHeap = 0L;
        var peakQueue = 0;
        var timedOut = false;

        await using var conn = Store == "postgresql" ? new NpgsqlConnection(Servers.PostgresConnectionString) : null;
        if (conn != null) await conn.OpenAsync();

        while (true)
        {
            await Task.Delay(1000);

            var (outboxRows, outboxOwned, inboxIncoming) = await countsAsync(conn, store);
            var depth = agentDepth(runtime);
            var queue = hosts.Sum(x => x.Services.GetRequiredService<IWolverineRuntime>().Endpoints
                .FindListenerCircuit(new Uri($"local://{InboxQueue}"))?.QueueCount ?? 0);
            var heap = GC.GetTotalMemory(false) / (1024 * 1024);

            peakOwned = Math.Max(peakOwned, outboxOwned);
            peakDepth = Math.Max(peakDepth, depth);
            peakHeap = Math.Max(peakHeap, heap);
            peakQueue = Math.Max(peakQueue, queue);

            timeline.Add(string.Join(",", started.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture),
                Ledger.Distinct, outboxRows, outboxOwned, inboxIncoming, depth, queue, heap));

            var drained = Ledger.Distinct >= Backlog && (Mode == "outbox" ? outboxRows == 0 : inboxIncoming == 0);
            if (drained) break;

            if (started.Elapsed.TotalSeconds > TimeoutSeconds)
            {
                timedOut = true;
                break;
            }
        }

        // Anything sent twice would show up shortly after
        await Task.Delay(2000);
        var (leftOutbox, _, leftInbox) = await countsAsync(conn, store);

        await Task.WhenAll(hosts.Select(x => x.StopAsync()));
        foreach (var x in hosts) x.Dispose();

        await File.WriteAllLinesAsync(Path.Combine(dir, "timeline.csv"), timeline);

        var first = Ledger.FirstAt.TotalSeconds;
        var last = Ledger.LastAt.TotalSeconds;
        var drain = Math.Max(0.001, last - first);
        var summary = new Dictionary<string, object?>
        {
            ["label"] = Label,
            ["mode"] = Mode,
            ["backlog"] = Backlog,
            ["rate"] = Rate,
            ["sender"] = Mode == "outbox" ? SenderShape : null,
            ["handler_ms"] = Mode == "inbox" ? HandlerMs : null,
            ["parallel"] = Mode == "inbox" ? Parallel : null,
            ["settings"] = Settings,
            ["applied"] = AppliedSettings,
            ["first_delivered_s"] = Math.Round(first, 2),
            ["drain_s"] = Math.Round(drain, 2),
            ["msg_per_s"] = Math.Round(Ledger.Distinct / drain, 1),
            ["delivered"] = Ledger.Distinct,
            ["duplicates"] = Ledger.Duplicates,
            ["lost"] = Backlog - Ledger.Distinct,
            ["left_outbox"] = leftOutbox,
            ["left_inbox_incoming"] = leftInbox,
            ["peak_outbox_owned"] = peakOwned,
            ["peak_agent_depth"] = peakDepth,
            ["peak_listener_queue"] = peakQueue,
            ["peak_heap_mb"] = peakHeap,
            ["timed_out"] = timedOut,
            ["node"] = node,
            ["store"] = Store,
            ["nodes"] = Nodes,
            ["handled_by_node"] = Ledger.ByNode(),
            ["dir"] = dir
        };

        var json = JsonSerializer.Serialize(summary);
        await File.WriteAllTextAsync(Path.Combine(dir, "summary.json"), json);
        if (ResultsFile != null) await File.AppendAllTextAsync(ResultsFile, json + Environment.NewLine);

        Console.WriteLine(json);

        var clean = Ledger.Duplicates == 0 && Ledger.Distinct == Backlog && leftOutbox == 0 && leftInbox == 0;
        Console.WriteLine(clean
            ? "CLEAN: every message delivered exactly once, nothing left"
            : timedOut
                ? $"TIMED OUT after {TimeoutSeconds}s: {Ledger.Distinct} of {Backlog} delivered, {Ledger.Duplicates} duplicates"
                : $"PROBLEMS: {Ledger.Duplicates} duplicates, {Backlog - Ledger.Distinct} lost, {leftOutbox} outbox and {leftInbox} inbox rows left");

        return clean ? 0 : timedOut ? 3 : 1;
    }

    private static IHost buildHost(bool seeding)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
                services.CritterStackDefaults(x => x.Production.GeneratedCodeMode = TypeLoadMode.Dynamic))
            .ConfigureLogging(x =>
            {
                x.SetMinimumLevel(LogLevel.Warning);
                x.AddSimpleConsole(o => o.TimestampFormat = "HH:mm:ss.fff ");
            })
            .UseWolverine(opts =>
            {
                opts.ServiceName = "recovery-bench";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(BenchHandler));
                opts.Services.AddSingleton(Ledger);

                switch (Store)
                {
                    case "sqlserver":
                        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, Schema);
                        break;
                    case "mysql":
                        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, Schema);
                        break;
                    case "oracle":
                        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE");
                        break;
                    case "sqlite":
                        opts.PersistMessagesWithSqlite($"Data Source={Path.Combine(_dir, "bench.db")}");
                        break;
                    default:
                        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                        break;
                }

                // GH-6788 H3: several nodes on one database need leadership and agent assignment, so Balanced
                opts.Durability.Mode = Nodes > 1 ? DurabilityMode.Balanced : DurabilityMode.Solo;

                // Recovery starts one second after the measured node starts, and never on the seeding node
                opts.Durability.ScheduledJobFirstExecution = seeding ? 1.Hours() : 1.Seconds();
                if (Environment.GetEnvironmentVariable("BENCH_POLL_MS") is { Length: > 0 } poll)
                {
                    opts.Durability.ScheduledJobPollingTime = int.Parse(poll).Milliseconds();
                }

                if (!seeding) applySettings(opts.Durability);

                opts.LocalQueue(InboxQueue).UseDurableInbox().MaximumParallelMessages(Parallel);

                var transport = opts.Transports.GetOrCreate<BenchTransport>();
                transport.Endpoints[OutboxDestination].Mode = EndpointMode.Durable;
            }).Build();
    }

    private static readonly List<string> _applied = [];
    public static string AppliedSettings => string.Join(";", _applied);

    // BENCH_SETTINGS=OutboxRecoveryMaxInFlight=1000000,OutboxRecoveryMaxPagesPerPass=100. Set by reflection so the rig
    // builds against a Wolverine that does not have them; a setting this build lacks is reported and skipped
    private static void applySettings(DurabilitySettings durability)
    {
        _applied.Clear();
        foreach (var pair in Settings.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var property = typeof(DurabilitySettings).GetProperty(parts[0], BindingFlags.Public | BindingFlags.Instance);
            if (property == null || !property.CanWrite)
            {
                _applied.Add($"{parts[0]}:absent");
                continue;
            }

            var value = Convert.ChangeType(parts[1], property.PropertyType, CultureInfo.InvariantCulture);
            property.SetValue(durability, value);
            _applied.Add($"{parts[0]}={value}");
        }
    }

    // The GH-6779 sending agent queue depth, or -1 on a build without it
    private static int agentDepth(IWolverineRuntime runtime)
    {
        if (Mode != "outbox") return -1;

        var agent = runtime.Endpoints.GetOrBuildSendingAgent(BenchTransport.ToUri(OutboxDestination));
        var property = agent.GetType().GetInterfaces()
            .FirstOrDefault(x => x.Name == "ISendingQueueDepth")?.GetProperty("QueueDepth");

        return property == null ? -1 : (int)property.GetValue(agent)!;
    }

    private static async Task<(long OutboxRows, long OutboxOwned, long InboxIncoming)> countsAsync(
        NpgsqlConnection? conn, IMessageStore store)
    {
        if (conn == null)
        {
            // GH-6789: the other stores through the store's own counts. Owned outbox rows are not reported there
            var counts = await store.Admin.FetchCountsAsync();
            return (counts.Outgoing, -1, counts.Incoming);
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select (select count(*) from {Schema}.wolverine_outgoing_envelopes), " +
            $"(select count(*) from {Schema}.wolverine_outgoing_envelopes where owner_id <> 0), " +
            $"(select count(*) from {Schema}.wolverine_incoming_envelopes where status = 'Incoming')";
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static async Task dropSchemaAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"drop schema if exists {Schema} cascade";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task seedAsync(IHost host)
    {
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var store = host.Services.GetRequiredService<IMessageStore>();
        var serializer = runtime.Options.DefaultSerializer;

        var destination = Mode == "outbox"
            ? BenchTransport.ToUri(OutboxDestination)
            : new Uri($"local://{InboxQueue}");

        const int chunk = 1000;
        for (var start = 0; start < Backlog; start += chunk)
        {
            var count = Math.Min(chunk, Backlog - start);
            var envelopes = new List<Envelope>(count);
            for (var i = 0; i < count; i++)
            {
                var message = new BenchMessage(Guid.NewGuid(), start + i);
                var envelope = new Envelope(message)
                {
                    Id = message.Id,
                    Destination = destination,
                    Status = Mode == "outbox" ? EnvelopeStatus.Outgoing : EnvelopeStatus.Incoming,
                    OwnerId = TransportConstants.AnyNode,
                    ContentType = serializer.ContentType,
                    MessageType = typeof(BenchMessage).ToMessageTypeName(),
                    SentAt = DateTimeOffset.UtcNow
                };
                envelope.Data = serializer.Write(envelope);
                envelopes.Add(envelope);
            }

            if (Mode == "outbox")
            {
                await store.Outbox.StoreOutgoingAsync(envelopes, TransportConstants.AnyNode);
            }
            else
            {
                await store.Inbox.StoreIncomingAsync(envelopes);
            }
        }
    }
}

public record BenchMessage(Guid Id, int Seq);

public static class BenchHandler
{
    public static async Task Handle(BenchMessage message, BenchLedger ledger, IWolverineRuntime runtime)
    {
        if (RecoveryBench.HandlerMs > 0) await Task.Delay(RecoveryBench.HandlerMs);
        ledger.Record(message.Id, runtime.Options.Durability.AssignedNodeNumber);
    }
}

/// <summary>
/// What reached the destination (outbox) or the handler (inbox), by message id, in this process
/// </summary>
public class BenchLedger
{
    private readonly ConcurrentDictionary<Guid, int> _seen = new();
    private Stopwatch _clock = Stopwatch.StartNew();
    private int _duplicates;
    private long _firstTicks = -1;
    private long _lastTicks;

    public int Distinct => _seen.Count;
    public int Duplicates => Volatile.Read(ref _duplicates);

    /// <summary>When the first and last message arrived, since the process started</summary>
    public TimeSpan FirstAt => TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _firstTicks)));
    public TimeSpan LastAt => TimeSpan.FromTicks(Interlocked.Read(ref _lastTicks));

    /// <summary>Forget everything and time from now: the start of the measured node</summary>
    public void Restart()
    {
        _seen.Clear();
        _byNode.Clear();
        _duplicates = 0;
        _firstTicks = -1;
        _lastTicks = 0;
        _clock = Stopwatch.StartNew();
    }

    // GH-6788 H3: how many messages each node handled
    private readonly ConcurrentDictionary<int, int> _byNode = new();

    public Dictionary<string, int> ByNode() =>
        _byNode.OrderBy(x => x.Key).ToDictionary(x => x.Key.ToString(CultureInfo.InvariantCulture), x => x.Value);

    public void Record(Guid id, int node)
    {
        _byNode.AddOrUpdate(node, 1, (_, n) => n + 1);
        Record(id);
    }

    public void Record(Guid id)
    {
        var now = _clock.Elapsed.Ticks;
        Interlocked.CompareExchange(ref _firstTicks, now, -1);
        Interlocked.Exchange(ref _lastTicks, now);

        if (_seen.AddOrUpdate(id, 1, (_, n) => n + 1) > 1) Interlocked.Increment(ref _duplicates);
    }
}

/// <summary>
/// A send rate limit, shared by everything sent to one destination
/// </summary>
public class Throttle(double perSecond)
{
    private readonly object _lock = new();
    private DateTime _next = DateTime.MinValue;

    public Task WaitAsync(int count)
    {
        if (perSecond <= 0) return Task.CompletedTask;

        TimeSpan wait;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_next < now) _next = now;
            _next = _next.AddSeconds(count / perSecond);
            wait = _next - now;
        }

        return wait > TimeSpan.Zero ? Task.Delay(wait) : Task.CompletedTask;
    }
}

/// <summary>
/// A broker-free destination for the recovery bench. Nothing listens; a send is "delivered" when it is recorded in the
/// <see cref="BenchLedger" />, after waiting on the destination's <see cref="Throttle" />
/// </summary>
public class BenchTransport : TransportBase<BenchEndpoint>
{
    public const string ProtocolName = "bench";

    public BenchTransport() : base(ProtocolName, "Recovery bench destination", [])
    {
        Endpoints = new LightweightCache<string, BenchEndpoint>(name => new BenchEndpoint(name));
    }

    public new LightweightCache<string, BenchEndpoint> Endpoints { get; }

    public static Uri ToUri(string name) => new($"{ProtocolName}://{name}");

    public override Endpoint? ReplyEndpoint() => null;

    public override bool TryBuildBrokerUsage(out BrokerDescription description)
    {
        description = default!;
        return false;
    }

    protected override IEnumerable<BenchEndpoint> endpoints() => Endpoints;

    protected override BenchEndpoint findEndpointByUri(Uri uri) => Endpoints[uri.Host];
}

public class BenchEndpoint : Endpoint
{
    private readonly Throttle _throttle = new(RecoveryBench.Rate);

    public BenchEndpoint(string name) : base(BenchTransport.ToUri(name), EndpointRole.Application)
    {
        EndpointName = name;
        BrokerRole = "bench";
    }

    protected override bool supportsMode(EndpointMode mode) => true;

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        throw new NotSupportedException("Nothing listens to a bench destination");
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        return RecoveryBench.SenderShape == "inline"
            ? new BenchInlineSender(Uri, _throttle, RecoveryBench.Ledger)
            : new BatchedSender(this, new BenchProtocol(_throttle, RecoveryBench.Ledger),
                runtime.DurabilitySettings.Cancellation, runtime.LoggerFactory.CreateLogger<BatchedSender>());
    }
}

/// <summary>
/// The batched shape: the sending agent hands envelopes to a <see cref="BatchedSender" /> and moves on
/// </summary>
public class BenchProtocol(Throttle throttle, BenchLedger ledger) : ISenderProtocol
{
    public async Task SendBatchAsync(ISenderCallback callback, OutgoingMessageBatch batch)
    {
        await throttle.WaitAsync(batch.Messages.Count);
        foreach (var envelope in batch.Messages) ledger.Record(envelope.Id);
        await callback.MarkSuccessfulAsync(batch);
    }
}

/// <summary>
/// The inline shape: a send returns once the destination has the envelope
/// </summary>
public class BenchInlineSender(Uri destination, Throttle throttle, BenchLedger ledger) : ISender
{
    public bool SupportsNativeScheduledSend => false;
    public Uri Destination => destination;
    public Task<bool> PingAsync() => Task.FromResult(true);

    public async ValueTask SendAsync(Envelope envelope)
    {
        await throttle.WaitAsync(1);
        ledger.Record(envelope.Id);
    }
}
