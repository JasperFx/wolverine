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
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Bugs;

/// <summary>
/// GH-6933. Scheduled retries that came due wait in the memory of a native-ack listener, with their inbox rows owned by
/// this node. Pausing the listener deferred them to Rabbit MQ, which never had them, so the rows stayed with a live node
/// and the messages did not run again until InboxStaleTime, an hour by default.
/// </summary>
public class Bug_6933_paused_listener_strands_scheduled_retries : IAsyncLifetime
{
    private const string SchemaName = "gh6933_rabbit";
    private const int MessageCount = 20;

    private readonly string _queueName = "gh6933_" + Guid.NewGuid().ToString("N")[..8];
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        Gh6933Handler.Reset();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(SchemaName);
        await conn.CloseAsync();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6933";
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.UseRabbitMq().AutoProvision();
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6933Handler));
                opts.LocalRoutingConventionDisabled = true;

                opts.PublishMessage<Gh6933Message>().ToRabbitQueue(_queueName);
                opts.ListenToRabbitQueue(_queueName)
                    .ProcessInParallelWithNativeAcks()
                    .MaximumParallelMessages(2);

                opts.OnException<Gh6933Failure>().ScheduleRetry(1.Seconds());
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Gh6933Handler.Release();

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
    public async Task retries_waiting_in_memory_run_once_the_listener_is_back()
    {
        for (var i = 0; i < MessageCount; i++) await _host!.MessageBus().PublishAsync(new Gh6933Message(i));

        // Every message has failed once, and two retries hold both lanes with the rest queued behind them
        await waitUntilAsync(() => Gh6933Handler.RetriesStarted == 2, "the first retries never started");
        await waitUntilAsync(async () => await countAsync("status = 'Incoming'") == MessageCount,
            "some retries were never promoted");

        var agent = _host!.GetRuntime().Endpoints.FindListeningAgent(new Uri("rabbitmq://queue/" + _queueName))!;
        await agent.PauseAsync(2.Seconds());
        Gh6933Handler.Release();

        await waitUntilAsync(() => Gh6933Handler.Handled.Count == MessageCount,
            "some retries did not run after the pause");
        Gh6933Handler.Handled.Values.ShouldAllBe(x => x == 1);
    }

    private static Task waitUntilAsync(Func<bool> condition, string failure) =>
        waitUntilAsync(() => Task.FromResult(condition()), failure);

    private static async Task waitUntilAsync(Func<Task<bool>> condition, string failure)
    {
        var deadline = DateTime.UtcNow.Add(30.Seconds());
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"{failure}; handled {Gh6933Handler.Handled.Count} of {MessageCount}");
            }

            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    private static async Task<long> countAsync(string where)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        return (long)(await conn.CreateCommand($"select count(*) from {SchemaName}.wolverine_incoming_envelopes where {where}")
            .ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }
}

public record Gh6933Message(int Number);

public class Gh6933Failure() : Exception("The first attempt always fails");

public static class Gh6933Handler
{
    private static TaskCompletionSource _gate = new();
    private static int _retriesStarted;

    public static ConcurrentDictionary<int, int> Handled { get; } = new();

    public static int RetriesStarted => _retriesStarted;

    public static void Reset()
    {
        _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _retriesStarted = 0;
        Handled.Clear();
    }

    public static void Release() => _gate.TrySetResult();

    public static async Task Handle(Gh6933Message message, Envelope envelope)
    {
        if (envelope.Attempts == 1) throw new Gh6933Failure();

        Interlocked.Increment(ref _retriesStarted);
        await _gate.Task;
        Handled.AddOrUpdate(message.Number, 1, (_, count) => count + 1);
    }
}
