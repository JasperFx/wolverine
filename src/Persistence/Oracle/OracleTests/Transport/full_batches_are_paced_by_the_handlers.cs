using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Oracle.ManagedDataAccess.Client;
using Shouldly;
using Wolverine;
using Wolverine.Oracle;
using Wolverine.Oracle.Transport;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace OracleTests.Transport;

/// <summary>
/// GH-6777. The listener used to wait a flat 250ms after every full batch, so a backlog drained at four batches a
/// second however fast the handlers were. It now polls again at once while the handlers keep up, and only pauses
/// while more than <see cref="BufferingLimits.Restart" /> messages are waiting in memory. The Oracle twin of
/// GH-6766's PostgreSQL tests.
/// </summary>
[Collection("oracle")]
public class full_batches_are_paced_by_the_handlers : IAsyncLifetime
{
    private const string Schema = "WOLVERINE";
    private const string QueueName = "full_batches";
    private const int BatchSize = 20;

    public ValueTask InitializeAsync()
    {
        OraclePacedHandler.Reset();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        OraclePacedHandler.Gate.TrySetResult();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task a_backlog_drains_faster_than_four_batches_a_second()
    {
        // 50 batches: at least 12 seconds with the flat pause
        await publishBacklogAsync(50 * BatchSize);
        OraclePacedHandler.Gate.SetResult();

        using var listener = await startListenerAsync(new BufferingLimits(1000, 500));

        await waitUntilAsync(() => Task.FromResult(!OraclePacedHandler.Handled.IsEmpty), 30.Seconds());
        await waitUntilAsync(() => Task.FromResult(OraclePacedHandler.Handled.Count == 50 * BatchSize), 6.Seconds());

        await listener.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task rows_stay_in_the_queue_while_the_handlers_are_behind()
    {
        await publishBacklogAsync(50 * BatchSize);

        // No handler finishes until the gate opens, and 40 messages in memory is already behind
        using var listener = await startListenerAsync(new BufferingLimits(10000, 2 * BatchSize));

        await waitUntilAsync(() => Task.FromResult(OraclePacedHandler.Started > 0), 30.Seconds());
        await Task.Delay(1.Seconds(), TestContext.Current.CancellationToken);

        // Without the pause the whole backlog would be in this node's memory, out of reach of any other node
        (await queueFor(listener).CountAsync()).ShouldBeGreaterThan(25 * BatchSize);

        OraclePacedHandler.Gate.SetResult();
        await waitUntilAsync(() => Task.FromResult(OraclePacedHandler.Handled.Count == 50 * BatchSize), 30.Seconds());

        await listener.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_discarded_duplicate_does_not_make_a_full_batch_look_like_the_last_one()
    {
        await publishBacklogAsync(5 * BatchSize);
        OraclePacedHandler.Gate.SetResult();

        // The oldest message of the backlog was already handled at another address. The queue tables are in the
        // transport's own schema, WOLVERINE_QUEUES by default
        await using (var conn = new OracleConnection(Servers.OracleConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
insert into {Schema}.wolverine_incoming_envelopes (id, status, owner_id, body, message_type, received_at, keep_until)
select id, 'Handled', 0, body, message_type, 'oracle://elsewhere/', SYSTIMESTAMP + INTERVAL '1' HOUR
from WOLVERINE_QUEUES.wolverine_queue_{QueueName} order by timestamp fetch first 1 rows only";
            (await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        }

        // The first batch yields one envelope less than the batch size, and the polling interval is an hour
        using var listener = await startListenerAsync(new BufferingLimits(1000, 500));
        await waitUntilAsync(() => Task.FromResult(OraclePacedHandler.Handled.Count == 5 * BatchSize - 1), 30.Seconds());

        await listener.StopAsync(TestContext.Current.CancellationToken);
    }

    private static OracleQueue queueFor(IHost host)
    {
        return host.GetRuntime().Options.Transports.GetOrCreate<OracleTransport>().Queues[QueueName];
    }

    // The backlog is in the queue table before the listener starts
    private static async Task publishBacklogAsync(int count)
    {
        using var publisher = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, Schema).EnableMessageTransport();
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PublishMessage<OraclePacedMessage>().ToOracleQueue(QueueName);
            }).StartAsync(TestContext.Current.CancellationToken);

        // Oracle tests share one schema, so start from an empty queue
        await queueFor(publisher).PurgeAsync(NullLogger.Instance);

        var bus = publisher.MessageBus();
        for (var i = 0; i < count; i++) await bus.PublishAsync(new OraclePacedMessage(i));

        var queue = queueFor(publisher);
        await waitUntilAsync(async () => await queue.CountAsync() == count, 30.Seconds());

        await publisher.StopAsync(TestContext.Current.CancellationToken);
    }

    private static Task<IHost> startListenerAsync(BufferingLimits limits)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(OraclePacedHandler));
                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, Schema).EnableMessageTransport();
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.ListenToOracleQueue(QueueName)
                    .UseDurableInbox(limits)
                    .MaximumMessagesToReceive(BatchSize)
                    .PollingInterval(1.Hours());
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    private static async Task waitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Only {OraclePacedHandler.Handled.Count} messages were handled");
            }

            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }
}

public record OraclePacedMessage(int Number);

public static class OraclePacedHandler
{
    private static int _started;

    public static ConcurrentDictionary<int, bool> Handled { get; private set; } = new();
    public static TaskCompletionSource Gate { get; private set; } = new();
    public static int Started => Volatile.Read(ref _started);

    public static void Reset()
    {
        Handled = new ConcurrentDictionary<int, bool>();
        Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _started, 0);
    }

    public static async Task Handle(OraclePacedMessage message)
    {
        Interlocked.Increment(ref _started);
        await Gate.Task;
        Handled[message.Number] = true;
    }
}
