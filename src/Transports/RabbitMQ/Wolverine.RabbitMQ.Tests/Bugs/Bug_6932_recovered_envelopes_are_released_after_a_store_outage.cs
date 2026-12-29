using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using Shouldly;
using Weasel.Postgresql;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Bugs;

/// <summary>
/// GH-6932 on top of GH-6933. A store outage pauses a native-ack listener exactly when the store cannot release the
/// inbox rows of the recovered envelopes (scheduled retries that came due) the pause hands back. GH-6933 logged that
/// failed release and left the rows owned by this live node until InboxStaleTime, an hour by default. The listener now
/// remembers them and releases them in one batch once the probe that resumes it finds the store back.
/// </summary>
public class Bug_6932_recovered_envelopes_are_released_after_a_store_outage : IAsyncLifetime
{
    private const string SchemaName = "gh6932_release";
    private const int MessageCount = 12;

    private readonly string _queueName = "gh6932r_" + Guid.NewGuid().ToString("N")[..8];
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        Gh6932RecoveredHandler.Reset();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(SchemaName);
        await conn.CloseAsync();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6932Release";
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();
                opts.Durability.StoreRecoveryProbeFirstDelay = 200.Milliseconds();
                opts.Durability.StoreRecoveryProbeMaxDelay = 500.Milliseconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.UseRabbitMq().AutoProvision();
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6932RecoveredHandler));
                opts.LocalRoutingConventionDisabled = true;

                opts.PublishMessage<Gh6932RecoveredMessage>().ToRabbitQueue(_queueName);
                opts.ListenToRabbitQueue(_queueName)
                    .ProcessInParallelWithNativeAcks()
                    .MaximumParallelMessages(2);

                opts.OnException<Gh6932FirstAttemptFailure>().ScheduleRetry(1.Seconds());
                opts.OnException<Gh6932OutageFailure>().ScheduleRetry(1.Seconds());
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Gh6932RecoveredHandler.Release();

        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        await channel.QueueDeleteAsync(_queueName);
    }

    [Fact]
    public async Task recovered_envelopes_handed_back_during_the_outage_are_released_and_handled_once_after_it()
    {
        for (var i = 0; i < MessageCount; i++) await _host!.MessageBus().PublishAsync(new Gh6932RecoveredMessage(i));

        // Every message has failed once into a stored retry. Two retries hold both lanes, the rest are queued behind them
        await waitUntilAsync(() => Task.FromResult(Gh6932RecoveredHandler.RetriesStarted == 2),
            "the first retries never started");
        await waitUntilAsync(async () => await countAsync("status = 'Incoming'") == MessageCount,
            "some retries were never promoted");

        var agent = (ListeningAgent)_host!.GetRuntime().Endpoints
            .FindListeningAgent(new Uri("rabbitmq://queue/" + _queueName))!;

        // The store goes down. The two retries in the lanes fail again, their retries cannot be stored, and the first
        // of them pauses the listener, which hands back what it had queued
        await executeAsync($"alter table {SchemaName}.wolverine_incoming_envelopes rename to incoming_away");
        Gh6932RecoveredHandler.StoreIsDown = true;
        Gh6932RecoveredHandler.Release();

        await waitUntilAsync(() => Task.FromResult(agent.Status == ListeningStatus.Paused), "the listener never paused");

        // Every one of them is waiting for its inbox row to be released, none has been handled
        await waitUntilAsync(() => Task.FromResult(agent.UnreleasedCount == MessageCount),
            "not every recovered envelope is waiting for its release");
        Gh6932RecoveredHandler.Handled.ShouldBeEmpty();

        // The store comes back
        Gh6932RecoveredHandler.StoreIsDown = false;
        await executeAsync($"alter table {SchemaName}.incoming_away rename to wolverine_incoming_envelopes");

        await waitUntilAsync(() => Task.FromResult(agent.UnreleasedCount == 0), "the rows were never released");
        await waitUntilAsync(() => Task.FromResult(agent.Status == ListeningStatus.Accepting), "the listener never resumed");

        // Released to any node, recovered, and handled exactly once each, well before InboxStaleTime
        await waitUntilAsync(() => Task.FromResult(Gh6932RecoveredHandler.Handled.Count == MessageCount),
            "some recovered envelopes did not run after the outage");
        await Task.Delay(1.Seconds(), TestContext.Current.CancellationToken);
        Gh6932RecoveredHandler.Handled.Values.ShouldAllBe(x => x == 1);

        await waitUntilAsync(async () => await countAsync("status = 'Incoming'") == 0, "some rows are still Incoming");
    }

    private static async Task waitUntilAsync(Func<Task<bool>> condition, string failure)
    {
        var deadline = DateTime.UtcNow.Add(30.Seconds());
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(
                    $"{failure}; handled {Gh6932RecoveredHandler.Handled.Count} of {MessageCount}");
            }

            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.CreateCommand(sql).ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<long> countAsync(string where)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        return (long)(await conn.CreateCommand($"select count(*) from {SchemaName}.wolverine_incoming_envelopes where {where}")
            .ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }
}

public record Gh6932RecoveredMessage(int Number);

public class Gh6932FirstAttemptFailure() : Exception("The first attempt always fails");

public class Gh6932OutageFailure() : Exception("Fails while the store is down");

public static class Gh6932RecoveredHandler
{
    private static TaskCompletionSource _gate = new();
    private static int _retriesStarted;

    public static ConcurrentDictionary<int, int> Handled { get; } = new();

    public static int RetriesStarted => _retriesStarted;

    public static volatile bool StoreIsDown;

    public static void Reset()
    {
        _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _retriesStarted = 0;
        StoreIsDown = false;
        Handled.Clear();
    }

    public static void Release() => _gate.TrySetResult();

    public static async Task Handle(Gh6932RecoveredMessage message, Envelope envelope)
    {
        if (envelope.Attempts == 1) throw new Gh6932FirstAttemptFailure();

        Interlocked.Increment(ref _retriesStarted);
        await _gate.Task;

        // Its retry has to be stored, which the store cannot do
        if (StoreIsDown) throw new Gh6932OutageFailure();

        Handled.AddOrUpdate(message.Number, 1, (_, count) => count + 1);
    }
}
