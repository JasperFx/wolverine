using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using IntegrationTests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.MySql;
using Wolverine.Oracle;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Sqlite;
using Wolverine.SqlServer;
using Wolverine.Tracking;

namespace KafkaPerfRig;

/// <summary>
/// GH-6781 / #6769. The receive-and-mark side of a durable endpoint: the batched mark-as-handled, and what it is
/// worth to a listener draining a backlog. Its own lane so it stays off <see cref="DbQueuePopLane" />, which times
/// the pop. The before/after comparison is independently built worktrees running this same file, interleaved,
/// because the changes are committed and there is no in-build switch for them.
///
/// <para><c>RIG_MARK_CELL</c> picks the cell:</para>
/// <list type="bullet">
/// <item><c>mark</c> (default) -- <c>IMessageInbox.MarkIncomingEnvelopeAsHandledAsync(batch)</c> against the real
/// database, <c>RIG_STORE_BATCH</c> envelopes (100) at one destination, already stored as Incoming. Reports ms per
/// batch and bytes allocated per envelope. The honest instrument for a change to that one method.</item>
/// <item><c>drain</c> -- end to end: <c>RIG_DRAIN_MESSAGES</c> (100,000) messages already in the store's database
/// queue, then a durable listener (<c>MaximumMessagesToReceive(RIG_RECEIVE_BATCH=100)</c>,
/// <c>MaximumParallelMessages(RIG_PARALLEL=64)</c>) drains them. The handler does one small insert unless
/// <c>RIG_MARK_INSERT=0</c>. Timed from the first handled message to the last: messages per second, bytes
/// allocated and CPU per message. The shape #6769 measured.</item>
/// <item><c>claim</c> -- GH-6780: <c>IMessageStore.TryClaimIncomingAsync</c> of a page of <c>RIG_STORE_BATCH</c>
/// (100) globally owned Incoming rows at one destination, what inbox recovery does for every page. Reports ms per
/// page.</item>
/// <item><c>outbox-delete</c> -- GH-6784: <c>IMessageOutbox.DeleteOutgoingAsync(Envelope[])</c> of 10 envelopes,
/// what a sender does after every successful send, with <c>RIG_BACKLOG</c> (50,000) other rows in the outbox. On SQLite
/// the delete compares lower(id), which the primary key cannot serve.</item>
/// <item><c>deserialize</c> -- <c>EnvelopeSerializer.Deserialize</c> of one realistic envelope in a loop on one
/// thread: bytes and ns per envelope. No database; isolates #6769's shared wire strings.</item>
/// </list>
///
/// <para><c>RIG_STORE</c>: postgresql (default) | sqlserver | mysql | sqlite | oracle.</para>
/// </summary>
public static class InboxMarkLane
{
    private const string QueueName = "rig_mark";

    public static async Task RunAsync(RigConfig cfg)
    {
        var cell = Environment.GetEnvironmentVariable("RIG_MARK_CELL") ?? "mark";
        var store = Environment.GetEnvironmentVariable("RIG_STORE") ?? "postgresql";

        var summary = cell switch
        {
            "drain" => await drainAsync(store),
            "deserialize" => deserialize(),
            "claim" => await claimAsync(store, cfg),
            "outbox-delete" => await outboxDeleteAsync(store),
            _ => await markAsync(store, cfg)
        };

        Directory.CreateDirectory(cfg.OutDir);
        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(cfg.OutDir, $"inbox-mark-{cell}-{store}.json"), json);
        Console.WriteLine(json);
    }

    private static async Task<Dictionary<string, object>> markAsync(string store, RigConfig cfg)
    {
        var batchSize = cfg.StoreIncomingBatchSize > 0 ? cfg.StoreIncomingBatchSize : 100;
        var rounds = envInt("RIG_ROUNDS", 200);
        var warmup = envInt("RIG_WARMUP_ROUNDS", 20);

        await dropPostgresqlSchemaAsync(store);
        using var host = await buildHostAsync(store, listen: false);
        var messageStore = host.Services.GetRequiredService<IMessageStore>();
        await messageStore.Admin.ClearAllAsync();

        Console.WriteLine($"[rig] inbox-mark mark: store={store} batch={batchSize} rounds={rounds} (+{warmup} warmup)");

        var destination = new Uri($"{store}://{QueueName}/");
        var elapsed = new List<double>();
        var bytes = new List<double>();

        for (var round = 0; round < rounds + warmup; round++)
        {
            var batch = Enumerable.Range(0, batchSize).Select(_ => new Envelope
            {
                Id = Guid.NewGuid(),
                MessageType = "rig-inbox-mark-probe",
                ContentType = EnvelopeConstants.JsonContentType,
                Data = "{}"u8.ToArray(),
                Destination = destination,
                Status = EnvelopeStatus.Incoming,
                OwnerId = 1
            }).ToList();

            await messageStore.Inbox.StoreIncomingAsync(batch);

            var allocated = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            await messageStore.Inbox.MarkIncomingEnvelopeAsHandledAsync(batch);
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated = GC.GetTotalAllocatedBytes(true) - allocated;

            if (round >= warmup)
            {
                elapsed.Add(ms);
                bytes.Add((double)allocated / batchSize);
            }

            // A growing inbox is a confound that would flatter whichever build ran first
            if (round % 10 == 9) await messageStore.Admin.ClearAllAsync();
        }

        var counts = await messageStore.Admin.FetchCountsAsync();
        await host.StopAsync();

        return new Dictionary<string, object>
        {
            ["cell"] = "mark",
            ["store"] = store,
            ["batchSize"] = batchSize,
            ["rounds"] = rounds,
            ["mark_ms"] = describe(elapsed),
            ["envelopes_per_s_at_p50"] = Math.Round(batchSize / (percentile(elapsed, 50) / 1000.0)),
            ["bytes_per_envelope"] = describe(bytes),
            ["incoming_left_after_last_clear"] = counts.Incoming
        };
    }

    private static async Task<Dictionary<string, object>> claimAsync(string store, RigConfig cfg)
    {
        var batchSize = cfg.StoreIncomingBatchSize > 0 ? cfg.StoreIncomingBatchSize : 100;
        var rounds = envInt("RIG_ROUNDS", 200);
        var warmup = envInt("RIG_WARMUP_ROUNDS", 20);

        await dropPostgresqlSchemaAsync(store);
        using var host = await buildHostAsync(store, listen: false);
        var messageStore = host.Services.GetRequiredService<IMessageStore>();
        var owner = host.GetRuntime().DurabilitySettings.AssignedNodeNumber;
        await messageStore.Admin.ClearAllAsync();

        Console.WriteLine($"[rig] inbox-mark claim: store={store} batch={batchSize} rounds={rounds} (+{warmup} warmup)");

        var destination = new Uri($"{store}://{QueueName}-claim/");
        var elapsed = new List<double>();
        var claimedCounts = new List<double>();

        for (var round = 0; round < rounds + warmup; round++)
        {
            var page = Enumerable.Range(0, batchSize).Select(_ => new Envelope
            {
                Id = Guid.NewGuid(),
                MessageType = "rig-inbox-mark-probe",
                ContentType = EnvelopeConstants.JsonContentType,
                Data = "{}"u8.ToArray(),
                Destination = destination,
                Status = EnvelopeStatus.Incoming,
                OwnerId = 0
            }).ToList();

            await messageStore.Inbox.StoreIncomingAsync(page);

            var start = Stopwatch.GetTimestamp();
            var claimed = await messageStore.TryClaimIncomingAsync(owner, page);
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

            if (round >= warmup)
            {
                elapsed.Add(ms);
                claimedCounts.Add(claimed.Count);
            }

            if (round % 10 == 9) await messageStore.Admin.ClearAllAsync();
        }

        await host.StopAsync();

        return new Dictionary<string, object>
        {
            ["cell"] = "claim",
            ["store"] = store,
            ["batchSize"] = batchSize,
            ["rounds"] = rounds,
            ["claim_ms"] = describe(elapsed),
            ["envelopes_per_s_at_p50"] = Math.Round(batchSize / (percentile(elapsed, 50) / 1000.0)),
            ["claimed_per_page"] = describe(claimedCounts)
        };
    }

    private static async Task<Dictionary<string, object>> outboxDeleteAsync(string store)
    {
        var backlog = envInt("RIG_BACKLOG", 50_000);
        var rounds = envInt("RIG_ROUNDS", 200);
        var warmup = envInt("RIG_WARMUP_ROUNDS", 20);

        await dropPostgresqlSchemaAsync(store);
        using var host = await buildHostAsync(store, listen: false);
        var messageStore = host.Services.GetRequiredService<IMessageStore>();
        await messageStore.Admin.ClearAllAsync();

        var destination = new Uri($"{store}://{QueueName}-outbox/");
        Envelope outgoing() => new()
        {
            Id = Guid.NewGuid(),
            MessageType = "rig-inbox-mark-probe",
            ContentType = EnvelopeConstants.JsonContentType,
            Data = "{}"u8.ToArray(),
            Destination = destination
        };

        // Rows a live node owns and has not sent yet: what the delete has to find its ten among
        for (var stored = 0; stored < backlog; stored += 500)
        {
            await messageStore.Outbox.StoreOutgoingAsync(Enumerable.Range(0, 500).Select(_ => outgoing()).ToList(), 77);
        }

        Console.WriteLine($"[rig] inbox-mark outbox-delete: store={store} backlog={backlog} rounds={rounds} (+{warmup} warmup)");

        var elapsed = new List<double>();
        for (var round = 0; round < rounds + warmup; round++)
        {
            var sent = Enumerable.Range(0, 10).Select(_ => outgoing()).ToArray();
            await messageStore.Outbox.StoreOutgoingAsync(sent, 1);

            var start = Stopwatch.GetTimestamp();
            await messageStore.Outbox.DeleteOutgoingAsync(sent);
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

            if (round >= warmup) elapsed.Add(ms);
        }

        await messageStore.Admin.ClearAllAsync();
        await host.StopAsync();

        return new Dictionary<string, object>
        {
            ["cell"] = "outbox-delete",
            ["store"] = store,
            ["backlog"] = backlog,
            ["rounds"] = rounds,
            ["delete_ms"] = describe(elapsed)
        };
    }

    private static async Task<Dictionary<string, object>> drainAsync(string store)
    {
        var messages = envInt("RIG_DRAIN_MESSAGES", 100_000);
        var rounds = envInt("RIG_ROUNDS", 3);
        var receiveBatch = envInt("RIG_RECEIVE_BATCH", 100);
        var parallel = envInt("RIG_PARALLEL", 64);
        InboxMarkDrain.Insert = envInt("RIG_MARK_INSERT", 1) == 1;

        Console.WriteLine(
            $"[rig] inbox-mark drain: store={store} messages={messages} rounds={rounds} receive={receiveBatch} parallel={parallel} insert={InboxMarkDrain.Insert}");

        var rates = new List<double>();
        var bytes = new List<double>();
        var cpu = new List<double>();

        for (var round = 0; round < rounds; round++)
        {
            // A fresh schema each round: 100,000 updated and deleted rows leave dead tuples behind, and when
            // autovacuum gets to them is a confound that has nothing to do with the build under test
            await dropPostgresqlSchemaAsync(store);

            // Fill with a host that has no listener, so the backlog is all there before the drain starts
            using (var filler = await buildHostAsync(store, listen: false))
            {
                var runtime = filler.GetRuntime();
                await filler.Services.GetRequiredService<IMessageStore>().Admin.ClearAllAsync();
                var send = queueSender(runtime);
                await purgeAsync(runtime);
                await prepareWorkTableAsync(filler, store);
                await fillAsync(messages, send);
                await filler.StopAsync();
            }

            InboxMarkDrain.Reset(messages);
            InboxMarkDrain.InsertSql = store == "oracle"
                ? "insert into rig_mark_work (id) values (:id)"
                : "insert into rig_mark_work (id) values (@id)";
            GC.Collect();
            GC.WaitForPendingFinalizers();

            using var drainer = await buildHostAsync(store, listen: true, receiveBatch, parallel);

            var finished = await Task.WhenAny(InboxMarkDrain.Done, Task.Delay(TimeSpan.FromMinutes(10)));
            if (finished != InboxMarkDrain.Done)
            {
                throw new TimeoutException($"Handled {InboxMarkDrain.Count} of {messages} in 10 minutes");
            }

            var result = InboxMarkDrain.Result();
            await drainer.StopAsync();

            Console.WriteLine(
                $"[rig] round {round + 1}: {result.Rate:N0} msg/s, {result.BytesPerMessage:N0} B/msg, {result.CpuMicrosPerMessage:N1} µs CPU/msg");

            rates.Add(result.Rate);
            bytes.Add(result.BytesPerMessage);
            cpu.Add(result.CpuMicrosPerMessage);
        }

        return new Dictionary<string, object>
        {
            ["cell"] = "drain",
            ["store"] = store,
            ["messages"] = messages,
            ["receiveBatch"] = receiveBatch,
            ["parallel"] = parallel,
            ["insert"] = InboxMarkDrain.Insert,
            ["msgs_per_s"] = describe(rates),
            ["bytes_per_msg"] = describe(bytes),
            ["cpu_us_per_msg"] = describe(cpu)
        };
    }

    private static Dictionary<string, object> deserialize()
    {
        var iterations = envInt("RIG_ITERATIONS", 500_000);
        var rounds = envInt("RIG_ROUNDS", 5);

        var envelope = new Envelope
        {
            Id = Guid.NewGuid(),
            ConversationId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid().ToString(),
            MessageType = "rig-inbox-mark-probe",
            Source = "rig-inbox-mark-app",
            ContentType = EnvelopeConstants.JsonContentType,
            Destination = new Uri("postgresql://rig_mark/"),
            ReplyUri = new Uri("postgresql://rig_replies/"),
            SentAt = DateTimeOffset.UtcNow,
            Attempts = 1,
            Data = Encoding.UTF8.GetBytes(Payloads.Small)
        };
        var wire = EnvelopeSerializer.Serialize(envelope);

        for (var i = 0; i < 50_000; i++) EnvelopeSerializer.Deserialize(wire);

        var bytes = new List<double>();
        var nanos = new List<double>();
        for (var round = 0; round < rounds; round++)
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < iterations; i++) EnvelopeSerializer.Deserialize(wire);
            var elapsed = Stopwatch.GetElapsedTime(start);
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

            bytes.Add((double)allocated / iterations);
            nanos.Add(elapsed.TotalNanoseconds / iterations);
        }

        return new Dictionary<string, object>
        {
            ["cell"] = "deserialize",
            ["wireBytes"] = wire.Length,
            ["iterations"] = iterations,
            ["bytes_per_envelope"] = describe(bytes),
            ["ns_per_envelope"] = describe(nanos)
        };
    }

    private static async Task<IHost> buildHostAsync(string store, bool listen, int receiveBatch = 100,
        int parallel = 64)
    {
        var schema = Environment.GetEnvironmentVariable("RIG_MARK_SCHEMA") ?? "rig_mark";

        return await RigHost.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.ApplicationAssembly = typeof(LocalRigHandlers).Assembly;

                switch (store)
                {
                    case "sqlserver":
                        opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, schema)
                            .AutoProvision();
                        opts.PublishMessage<InboxMarkProbe>().ToSqlServerQueue(QueueName);
                        if (listen)
                        {
                            opts.ListenToSqlServerQueue(QueueName).MaximumMessagesToReceive(receiveBatch)
                                .MaximumParallelMessages(parallel).UseDurableInbox();
                        }

                        break;

                    case "mysql":
                        opts.UseMySqlPersistenceAndTransport(Servers.MySqlConnectionString, schema,
                            transportSchema: schema);
                        opts.PublishMessage<InboxMarkProbe>().ToMySqlQueue(QueueName);
                        if (listen)
                        {
                            opts.ListenToMySqlQueue(QueueName).MaximumMessagesToReceive(receiveBatch)
                                .MaximumParallelMessages(parallel).UseDurableInbox();
                        }

                        break;

                    case "sqlite":
                        var file = Path.Combine(Path.GetTempPath(), $"{schema}.db");
                        opts.UseSqlitePersistenceAndTransport($"Data Source={file}");
                        opts.PublishMessage<InboxMarkProbe>().ToSqliteQueue(QueueName);
                        if (listen)
                        {
                            opts.ListenToSqliteQueue(QueueName).MaximumMessagesToReceive(receiveBatch)
                                .MaximumParallelMessages(parallel).UseDurableInbox();
                        }

                        break;

                    case "oracle":
                        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE")
                            .EnableMessageTransport(x => x.AutoProvision());
                        opts.PublishMessage<InboxMarkProbe>().ToOracleQueue(QueueName);
                        if (listen)
                        {
                            opts.ListenToOracleQueue(QueueName).MaximumMessagesToReceive(receiveBatch)
                                .MaximumParallelMessages(parallel).UseDurableInbox();
                        }

                        break;

                    default:
                        opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, schema,
                            transportSchema: schema);
                        opts.PublishMessage<InboxMarkProbe>().ToPostgresqlQueue(QueueName);
                        if (listen)
                        {
                            opts.ListenToPostgresqlQueue(QueueName).MaximumMessagesToReceive(receiveBatch)
                                .MaximumParallelMessages(parallel).UseDurableInbox();
                        }

                        break;
                }
            }).StartAsync();
    }

    private static async Task dropPostgresqlSchemaAsync(string store)
    {
        if (store == "sqlite")
        {
            // A fresh file each run: an index one build created stays for the next build's run otherwise, and
            // an older build's migration does not drop it
            var schemaName = Environment.GetEnvironmentVariable("RIG_MARK_SCHEMA") ?? "rig_mark";
            var file = Path.Combine(Path.GetTempPath(), $"{schemaName}.db");
            foreach (var path in new[] { file, file + "-wal", file + "-shm" })
            {
                if (File.Exists(path)) File.Delete(path);
            }

            return;
        }

        if (store != "postgresql") return;

        var schema = Environment.GetEnvironmentVariable("RIG_MARK_SCHEMA") ?? "rig_mark";
        await using var conn = new Npgsql.NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"drop schema if exists {schema} cascade";
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// The queue endpoint's own <c>SendAsync(Envelope)</c>: one insert into the queue table, no outbox
    /// </summary>
    private static Func<Envelope, ValueTask> queueSender(IWolverineRuntime runtime)
    {
        var endpoint = runtime.Options.Transports.AllEndpoints()
            .Single(x => x.EndpointName.Equals(QueueName, StringComparison.OrdinalIgnoreCase) && !x.IsListener &&
                         x.Uri.Scheme != "local");
        var method = endpoint.GetType().GetMethod("SendAsync", [typeof(Envelope)])!;
        return envelope =>
        {
            envelope.Destination = endpoint.Uri;
            return (ValueTask)method.Invoke(endpoint, [envelope])!;
        };
    }

    private static async Task purgeAsync(IWolverineRuntime runtime)
    {
        var endpoint = runtime.Options.Transports.AllEndpoints()
            .Single(x => x.EndpointName.Equals(QueueName, StringComparison.OrdinalIgnoreCase) && x.Uri.Scheme != "local");
        var purge = endpoint.GetType().GetMethod("PurgeAsync", [typeof(ILogger)])!;
        await (ValueTask)purge.Invoke(endpoint, [NullLogger.Instance])!;
    }

    private static async Task prepareWorkTableAsync(IHost host, string store)
    {
        if (host.Services.GetRequiredService<IMessageStore>() is not IMessageDatabase database) return;

        await using var conn = await database.DataSource.OpenConnectionAsync();
        try
        {
            await using var drop = conn.CreateCommand();
            drop.CommandText = "drop table rig_mark_work";
            await drop.ExecuteNonQueryAsync();
        }
        catch (DbException)
        {
            // Not there yet
        }

        await using var create = conn.CreateCommand();
        create.CommandText = "create table rig_mark_work (id varchar(40) not null)";
        await create.ExecuteNonQueryAsync();
    }

    private static async Task fillAsync(int count, Func<Envelope, ValueTask> send)
    {
        var data = "{}"u8.ToArray();
        var next = -1;

        // Sixteen at a time: one insert per message, and a 100,000-message backlog should not take minutes
        await Parallel.ForEachAsync(Enumerable.Range(0, 16), async (_, _) =>
        {
            while (Interlocked.Increment(ref next) < count)
            {
                await send(new Envelope
                {
                    Id = Guid.NewGuid(),
                    MessageType = "rig-inbox-mark-probe",
                    ContentType = EnvelopeConstants.JsonContentType,
                    Data = data
                });
            }
        });
    }

    private static Dictionary<string, double> describe(List<double> values)
    {
        if (values.Count == 0) return new Dictionary<string, double>();
        return new Dictionary<string, double>
        {
            ["mean"] = Math.Round(values.Average(), 3),
            ["p50"] = Math.Round(percentile(values, 50), 3),
            ["p95"] = Math.Round(percentile(values, 95), 3),
            ["min"] = Math.Round(values.Min(), 3),
            ["max"] = Math.Round(values.Max(), 3),
            ["n"] = values.Count
        };
    }

    private static double percentile(List<double> values, double p)
    {
        var sorted = values.OrderBy(x => x).ToArray();
        var index = (int)Math.Ceiling(p / 100 * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static int envInt(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;
}

[MessageIdentity("rig-inbox-mark-probe")]
public record InboxMarkProbe;

/// <summary>
/// The drain cell's clock: started by the first handled message, stopped by the last
/// </summary>
public static class InboxMarkDrain
{
    private static int _count;
    private static int _target;
    private static long _firstTicks;
    private static long _firstAllocated;
    private static TimeSpan _firstCpu;
    private static long _lastTicks;
    private static long _lastAllocated;
    private static TimeSpan _lastCpu;
    private static TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static bool Insert;
    public static string InsertSql = "";

    public static int Count => Volatile.Read(ref _count);
    public static Task Done => _done.Task;

    public static void Reset(int target)
    {
        _count = 0;
        _target = target;
        _done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static void Record()
    {
        var n = Interlocked.Increment(ref _count);
        if (n == 1)
        {
            _firstTicks = Stopwatch.GetTimestamp();
            _firstAllocated = GC.GetTotalAllocatedBytes();
            _firstCpu = Process.GetCurrentProcess().TotalProcessorTime;
        }
        else if (n == _target)
        {
            _lastTicks = Stopwatch.GetTimestamp();
            _lastAllocated = GC.GetTotalAllocatedBytes();
            _lastCpu = Process.GetCurrentProcess().TotalProcessorTime;
            _done.TrySetResult();
        }
    }

    public static (double Rate, double BytesPerMessage, double CpuMicrosPerMessage) Result()
    {
        var handled = _target - 1;
        var seconds = Stopwatch.GetElapsedTime(_firstTicks, _lastTicks).TotalSeconds;
        return (Math.Round(handled / seconds), Math.Round((double)(_lastAllocated - _firstAllocated) / handled),
            Math.Round((_lastCpu - _firstCpu).TotalMicroseconds / handled, 1));
    }
}

public class InboxMarkProbeHandler
{
    public static async Task Handle(InboxMarkProbe probe, Envelope envelope, IMessageStore store)
    {
        if (InboxMarkDrain.Insert && store is IMessageDatabase database)
        {
            await using var cmd = database.DataSource.CreateCommand(InboxMarkDrain.InsertSql);
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = "id";
            parameter.Value = envelope.Id.ToString();
            cmd.Parameters.Add(parameter);
            await cmd.ExecuteNonQueryAsync();
        }

        InboxMarkDrain.Record();
    }
}
