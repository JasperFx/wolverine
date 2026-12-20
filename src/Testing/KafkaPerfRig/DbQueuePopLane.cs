using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using Wolverine;
using Wolverine.MySql;
using Wolverine.MySql.Transport;
using Wolverine.Oracle;
using Wolverine.Oracle.Transport;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace KafkaPerfRig;

/// <summary>
/// GH-5015 follow-up. A direct timing of the database queue transports' durable pop, which #5020 and #5021
/// moved from an implicit transaction (PostgreSQL) and auto-committed statements (SQL Server) to an explicit
/// transaction that commits after the batch is read -- one more round trip per poll.
///
/// <para>
/// Deliberately NOT an end-to-end cell, for the reason <see cref="OutboxStoreLane" /> gives: the change is one
/// round trip on one method, and broker or handler time would bury it. The before/after comparison is two
/// independently built worktrees running this same file, interleaved, because the change is committed and
/// there is no in-build switch for it.
/// </para>
///
/// <para>
/// Three cells per round:
/// <list type="bullet">
/// <item><c>empty_pop_ms</c> -- one pop against an empty queue. Most polls on most queues are this shape,
/// and it is where one extra round trip is the largest fraction of the work.</item>
/// <item><c>batch_pop_ms</c> -- one pop of a full batch (<c>MaximumMessagesToReceive</c>, 20 by default).</item>
/// <item><c>drain_msgs_per_s</c> -- pop a <c>RIG_DRAIN_MESSAGES</c> backlog to empty, batch by batch. The
/// listener's pop ceiling, with no handler in the way.</item>
/// </list>
/// </para>
///
/// <para><c>RIG_STORE</c>: postgresql (default) | sqlserver | mysql | oracle.</para>
///
/// <para>
/// GH-6778. <c>RIG_INBOX_SEED</c> (default 0) puts that many <c>Handled</c> rows into the inbox at the queue's own
/// address before the first round, the rows <c>KeepAfterMessageHandling</c> keeps on a busy node, and every reset
/// between rounds keeps them, deleting only what the pops themselves inserted. Without it the inbox starts every
/// round empty, which hides any cost that grows with the inbox.
/// </para>
///
/// <para>
/// GH-6777. <c>RIG_LISTENER_DRAIN</c> (default 0) adds one end-to-end cell after the rounds,
/// <c>listener_drain_msgs_per_s</c>: that many messages are put in the queue, then a real durable listener with a
/// trivial handler, <c>MaximumMessagesToReceive</c> 20 and a one-hour polling interval drains them, timed from the
/// first message handled to the last. The pop cells call the pop directly, so they cannot see how the listener paces
/// its polls; this one can.
/// </para>
/// </summary>
public static class DbQueuePopLane
{
    private const string QueueName = "rig_pop";

    public static async Task RunAsync(RigConfig cfg)
    {
        var store = Environment.GetEnvironmentVariable("RIG_STORE") ?? "postgresql";
        var rounds = envInt("RIG_ROUNDS", 20);
        var warmup = envInt("RIG_WARMUP_ROUNDS", 5);
        var emptyPops = envInt("RIG_EMPTY_POPS", 200);
        var drainMessages = envInt("RIG_DRAIN_MESSAGES", 5000);
        var inboxSeed = envInt("RIG_INBOX_SEED", 0);
        var listenerDrain = envInt("RIG_LISTENER_DRAIN", 0);
        var schema = Environment.GetEnvironmentVariable("RIG_POP_SCHEMA") ?? (store == "oracle" ? "RIG_POP" : "rig_pop");

        using var host = await RigHost.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.ApplicationAssembly = typeof(LocalRigHandlers).Assembly;

                // Declare the queue without a listener: the lane pops it directly
                configureStore(opts, store, schema);
            }).StartAsync();

        var runtime = host.GetRuntime();
        var popper = store switch
        {
            "sqlserver" => sqlServerPopper(runtime),
            "mysql" => mySqlPopper(runtime),
            "oracle" => oraclePopper(runtime),
            _ => postgresqlPopper(runtime)
        };
        var batchSize = popper.BatchSize;

        Console.WriteLine(
            $"[rig] db-queue-pop: store={store} batch={batchSize} rounds={rounds} (+{warmup} warmup) emptyPops={emptyPops} drain={drainMessages} inboxSeed={inboxSeed}");

        await popper.ResetAsync();

        var inbox = new SeededInbox(store, schema, popper.Address);
        if (inboxSeed > 0)
        {
            var seeding = Stopwatch.GetTimestamp();
            await inbox.SeedAsync(inboxSeed);
            Console.WriteLine(
                $"[rig] seeded {inboxSeed} Handled inbox rows at {popper.Address} in {Stopwatch.GetElapsedTime(seeding).TotalSeconds:N1}s");

            // From here on a reset keeps the seed
            var purgeQueue = popper.PurgeQueueAsync;
            popper = popper with
            {
                ResetAsync = async () =>
                {
                    await purgeQueue();
                    await inbox.DeleteAllButTheSeedAsync();
                }
            };
        }

        var emptyPop = new List<double>();
        var batchPop = new List<double>();
        var drainRate = new List<double>();

        for (var round = 0; round < rounds + warmup; round++)
        {
            var measured = round >= warmup;

            // Empty pops: the queue and inbox start empty every round
            for (var i = 0; i < emptyPops; i++)
            {
                var start = Stopwatch.GetTimestamp();
                var popped = await popper.PopAsync(batchSize);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (popped != 0) throw new InvalidOperationException("The queue was expected to be empty");
                if (measured) emptyPop.Add(elapsed);
            }

            // One full batch
            await popper.FillAsync(batchSize);
            {
                var start = Stopwatch.GetTimestamp();
                var popped = await popper.PopAsync(batchSize);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (popped != batchSize) throw new InvalidOperationException($"Popped {popped}, expected {batchSize}");
                if (measured) batchPop.Add(elapsed);
            }
            await popper.ResetAsync();

            // Drain a backlog
            await popper.FillAsync(drainMessages);
            {
                var start = Stopwatch.GetTimestamp();
                var total = 0;
                while (total < drainMessages)
                {
                    var popped = await popper.PopAsync(batchSize);
                    if (popped == 0) throw new InvalidOperationException($"Queue ran dry at {total} of {drainMessages}");
                    total += popped;
                }

                var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
                if (measured) drainRate.Add(drainMessages / seconds);
            }

            // A growing inbox is a confound that would flatter whichever run went first
            await popper.ResetAsync();
        }

        double? listenerDrainRate = null;
        if (listenerDrain > 0)
        {
            await popper.ResetAsync();
            listenerDrainRate = await listenerDrainAsync(store, schema, popper, listenerDrain);
            Console.WriteLine($"[rig] listener drain: {listenerDrainRate:N0} msg/s over {listenerDrain} messages");
            await popper.ResetAsync();
        }

        var summary = new Dictionary<string, object>
        {
            ["store"] = store,
            ["batchSize"] = batchSize,
            ["rounds"] = rounds,
            ["inboxSeed"] = inboxSeed,
            ["empty_pop_ms"] = describe(emptyPop),
            ["batch_pop_ms"] = describe(batchPop),
            ["drain_msgs_per_s"] = describe(drainRate)
        };
        if (listenerDrainRate.HasValue) summary["listener_drain_msgs_per_s"] = Math.Round(listenerDrainRate.Value, 1);

        Directory.CreateDirectory(cfg.OutDir);
        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(cfg.OutDir, $"db-queue-pop-{store}{(inboxSeed > 0 ? $"-seed{inboxSeed}" : "")}.json"), json);
        Console.WriteLine(json);

        await host.StopAsync();
    }

    private static async Task<double> listenerDrainAsync(string store, string schema, Popper popper, int count)
    {
        var body = "{}"u8.ToArray();
        var messageType = typeof(PopProbe).ToMessageTypeName();
        for (var i = 0; i < count; i++)
        {
            await popper.SendAsync(new Envelope
            {
                Id = Guid.NewGuid(),
                MessageType = messageType,
                ContentType = "application/json",
                Data = body
            });
        }

        PopProbeHandler.Reset();

        using var listener = await RigHost.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.ApplicationAssembly = typeof(LocalRigHandlers).Assembly;
                configureStore(opts, store, schema);

                // Nothing but the drain itself brings on the next poll
                switch (store)
                {
                    case "mysql":
                        opts.ListenToMySqlQueue(QueueName).UseDurableInbox().MaximumMessagesToReceive(20)
                            .PollingInterval(1.Hours());
                        break;
                    case "oracle":
                        opts.ListenToOracleQueue(QueueName).UseDurableInbox().MaximumMessagesToReceive(20)
                            .PollingInterval(1.Hours());
                        break;
                    case "sqlserver":
                        opts.ListenToSqlServerQueue(QueueName).UseDurableInbox().MaximumMessagesToReceive(20)
                            .PollingInterval(1.Hours());
                        break;
                    default:
                        opts.ListenToPostgresqlQueue(QueueName).UseDurableInbox().MaximumMessagesToReceive(20)
                            .PollingInterval(1.Hours());
                        break;
                }
            }).StartAsync();

        var deadline = Stopwatch.GetTimestamp();
        while (PopProbeHandler.Count < count)
        {
            if (Stopwatch.GetElapsedTime(deadline) > TimeSpan.FromMinutes(10))
            {
                throw new TimeoutException($"The listener handled {PopProbeHandler.Count} of {count}");
            }

            await Task.Delay(20);
        }

        await listener.StopAsync();

        return (count - 1) / Stopwatch.GetElapsedTime(PopProbeHandler.First, PopProbeHandler.Last).TotalSeconds;
    }

    private static void configureStore(WolverineOptions opts, string store, string schema)
    {
        if (store == "mysql")
        {
            opts.UseMySqlPersistenceAndTransport(Servers.MySqlConnectionString, schema,
                transportSchema: schema);
            opts.PublishMessage<PopProbe>().ToMySqlQueue(QueueName);
        }
        else if (store == "oracle")
        {
            // In Oracle a schema is a user; the queue tables go to the transport's WOLVERINE_QUEUES
            opts.PersistMessagesWithOracle(Servers.OracleConnectionString, schema).EnableMessageTransport();
            opts.PublishMessage<PopProbe>().ToOracleQueue(QueueName);
        }
        else if (store == "sqlserver")
        {
            opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, schema)
                .AutoProvision();
            opts.PublishMessage<PopProbe>().ToSqlServerQueue(QueueName);
        }
        else
        {
            opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, schema,
                transportSchema: schema);
            opts.PublishMessage<PopProbe>().ToPostgresqlQueue(QueueName);
        }
    }

    private sealed record Popper(int BatchSize, string Address, Func<int, Task<int>> PopAsync,
        Func<Envelope, ValueTask> SendAsync, Func<Task> PurgeQueueAsync, Func<Task> ResetAsync)
    {
        public Task FillAsync(int count) => fillAsync(count, SendAsync);
    }

    private static Popper sqlServerPopper(IWolverineRuntime runtime)
    {
        var transport = runtime.Options.Transports.OfType<SqlServerTransport>().Single();
        var queue = transport.Queues[QueueName];
        var store = runtime.Storage;

        return new Popper(
            queue.MaximumMessagesToReceive,
            queue.Uri.ToString(),
            async count => (await queue.TryPopDurablyAsync(count, runtime.DurabilitySettings, NullLogger.Instance,
                CancellationToken.None)).Count,
            envelope => queue.SendAsync(envelope),
            async () => await queue.PurgeAsync(NullLogger.Instance),
            async () =>
            {
                await queue.PurgeAsync(NullLogger.Instance);
                await store.Admin.ClearAllAsync();
            });
    }

    private static Popper postgresqlPopper(IWolverineRuntime runtime)
    {
        var queue = runtime.Options.Transports.GetOrCreate<PostgresqlTransport>().Queues[QueueName];
        return listenerPopper(runtime, queue, "Wolverine.Postgresql.Transport.PostgresqlQueueListener",
            queue.MaximumMessagesToReceive, envelope => queue.SendAsync(envelope),
            () => queue.PurgeAsync(NullLogger.Instance));
    }

    private static Popper mySqlPopper(IWolverineRuntime runtime)
    {
        var queue = runtime.Options.Transports.GetOrCreate<MySqlTransport>().Queues[QueueName];
        return listenerPopper(runtime, queue, "Wolverine.MySql.Transport.MySqlQueueListener",
            queue.MaximumMessagesToReceive, envelope => queue.SendAsync(envelope),
            () => queue.PurgeAsync(NullLogger.Instance));
    }

    private static Popper oraclePopper(IWolverineRuntime runtime)
    {
        var queue = runtime.Options.Transports.GetOrCreate<OracleTransport>().Queues[QueueName];
        return listenerPopper(runtime, queue, "Wolverine.Oracle.Transport.OracleQueueListener",
            queue.MaximumMessagesToReceive, envelope => queue.SendAsync(envelope),
            async () => await queue.PurgeAsync(NullLogger.Instance));
    }

    /// <summary>
    /// The PostgreSQL, MySQL and Oracle pops live only on their internal listeners, so the listener is built and
    /// called through reflection. Its constructor -- queue, runtime, receiver, data source, database name --
    /// is the same on both sides of the change, and the receiver is only stored, never called by a pop.
    /// </summary>
    private static Popper listenerPopper(IWolverineRuntime runtime, object queue, string listenerTypeName,
        int batchSize, Func<Envelope, ValueTask> send, Func<ValueTask> purge)
    {
        var store = runtime.Storage;

        var dataSource = queue.GetType()
            .GetProperty("DataSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .GetValue(queue)!;

        var listenerType = queue.GetType().Assembly.GetType(listenerTypeName, throwOnError: true)!;
        var listener = Activator.CreateInstance(listenerType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
            [queue, runtime, DispatchProxy.Create<IReceiver, InertProxy>(), dataSource, null], null)!;
        var pop = listenerType.GetMethod("TryPopDurablyAsync")!;
        var address = listenerType.GetProperty("Address")!.GetValue(listener)!.ToString()!;

        return new Popper(
            batchSize,
            address,
            async count =>
            {
                var task = (Task<IReadOnlyList<Envelope>>)pop.Invoke(listener,
                    [count, runtime.DurabilitySettings, NullLogger.Instance, CancellationToken.None])!;
                return (await task).Count;
            },
            send,
            async () => await purge(),
            async () =>
            {
                await purge();
                await store.Admin.ClearAllAsync();
            });
    }

    private static async Task fillAsync(int count, Func<Envelope, ValueTask> send)
    {
        var data = System.Text.Encoding.UTF8.GetBytes(Payloads.Small);
        for (var i = 0; i < count; i++)
        {
            await send(new Envelope
            {
                Id = Guid.NewGuid(),
                MessageType = "rig.pop.message",
                ContentType = "application/json",
                Data = data
            });
        }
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

public record PopProbe;

/// <summary>
/// GH-6777. The listener-drain cell's handler: counts, and stamps the first and last message handled
/// </summary>
public static class PopProbeHandler
{
    private static int _count;
    private static long _first;
    private static long _last;

    public static int Count => Volatile.Read(ref _count);
    public static long First => Interlocked.Read(ref _first);
    public static long Last => Interlocked.Read(ref _last);

    public static void Reset()
    {
        Volatile.Write(ref _count, 0);
        Interlocked.Exchange(ref _first, 0);
        Interlocked.Exchange(ref _last, 0);
    }

    public static void Handle(PopProbe message)
    {
        var now = Stopwatch.GetTimestamp();
        Interlocked.CompareExchange(ref _first, now, 0);
        Interlocked.Exchange(ref _last, now);
        Interlocked.Increment(ref _count);
    }
}

/// <summary>
/// GH-6778. Handled inbox rows at the queue's own address, written straight into the inbox table in one statement
/// so a seed of hundreds of thousands takes seconds. Their message type marks them, so a reset between rounds can
/// delete what the pops inserted and keep the seed.
/// </summary>
internal sealed class SeededInbox(string store, string schema, string address)
{
    private const string SeedMessageType = "rig.seed";

    private string inboxTable => $"{schema}.wolverine_incoming_envelopes";

    public async Task SeedAsync(int count)
    {
        var sql = store switch
        {
            "sqlserver" => $@"
insert into {inboxTable} (id, status, owner_id, body, message_type, received_at, keep_until)
select top (@seed_count) newid(), 'Handled', 0, 0x00, '{SeedMessageType}', @seed_address, dateadd(day, 1, sysdatetimeoffset())
from sys.all_objects a cross join sys.all_objects b cross join sys.all_objects c",
            "mysql" => $@"
SET SESSION cte_max_recursion_depth = {count + 1};
insert into {inboxTable} (id, status, owner_id, body, message_type, received_at, keep_until)
with recursive seq (n) as (select 1 union all select n + 1 from seq where n < @seed_count)
select uuid(), 'Handled', 0, x'00', '{SeedMessageType}', @seed_address, DATE_ADD(UTC_TIMESTAMP(6), INTERVAL 1 DAY) from seq",
            "oracle" => $@"
insert into {inboxTable} (id, status, owner_id, body, message_type, received_at, keep_until)
select sys_guid(), 'Handled', 0, hextoraw('00'), '{SeedMessageType}', :seed_address, systimestamp + interval '1' day
from dual connect by level <= :seed_count",
            _ => $@"
insert into {inboxTable} (id, status, owner_id, body, message_type, received_at, keep_until)
select gen_random_uuid(), 'Handled', 0, '\x00'::bytea, '{SeedMessageType}', @seed_address, now() + interval '1 day'
from generate_series(1, @seed_count)"
        };

        await executeAsync(sql, count);

        // Both sides of a comparison start from the same table state and fresh statistics. VACUUM cannot run inside
        // the implicit transaction of a multi-statement command, so it goes on its own.
        if (store == "postgresql") await executeAsync($"vacuum analyze {inboxTable}", null);
    }

    public Task DeleteAllButTheSeedAsync()
    {
        return executeAsync($"delete from {inboxTable} where message_type <> '{SeedMessageType}'", null);
    }

    private async Task executeAsync(string sql, int? count)
    {
        await using var conn = open();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 600;

        if (count.HasValue)
        {
            if (cmd is OracleCommand oracle) oracle.BindByName = true;
            add(cmd, "seed_count", count.Value);
            add(cmd, "seed_address", address);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private static void add(System.Data.Common.DbCommand cmd, string name, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }

    private System.Data.Common.DbConnection open() => store switch
    {
        "sqlserver" => new SqlConnection(Servers.SqlServerConnectionString),
        "mysql" => new MySqlConnection(Servers.MySqlConnectionString),
        "oracle" => new OracleConnection(Servers.OracleConnectionString),
        _ => new NpgsqlConnection(Servers.PostgresConnectionString)
    };
}

/// <summary>
/// Stands in for the listener's receiver, which a pop never calls
/// </summary>
public class InertProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var returnType = targetMethod?.ReturnType;
        if (returnType == typeof(Task)) return Task.CompletedTask;
        if (returnType == typeof(ValueTask)) return ValueTask.CompletedTask;
        return returnType is { IsValueType: true } ? Activator.CreateInstance(returnType) : null;
    }
}
