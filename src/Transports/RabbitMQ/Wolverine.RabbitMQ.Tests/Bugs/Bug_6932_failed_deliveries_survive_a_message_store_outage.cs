using System.Collections.Concurrent;
using Bobcat;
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
/// GH-6932. A native-ack delivery is acked once its error policy has stored it. While the database was away that write
/// failed and the delivery was acked anyway, so every message that failed during the outage was in no queue and no table.
/// </summary>
public class Bug_6932_failed_deliveries_survive_a_message_store_outage : IAsyncLifetime
{
    private const string SchemaName = "gh6932_rabbit";
    private const int MessageCount = 10;

    private readonly string _queueName = "gh6932_" + Guid.NewGuid().ToString("N")[..8];
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        Gh6932Handler.Attempts.Clear();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(SchemaName);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6932";
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

                // Dead letters go to the database, like the retries
                opts.UseRabbitMq().AutoProvision().DisableDeadLetterQueueing();
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6932Handler));
                opts.LocalRoutingConventionDisabled = true;

                opts.PublishAllMessages().ToRabbitQueue(_queueName);
                opts.ListenToRabbitQueue(_queueName).ProcessInParallelWithNativeAcks();

                opts.OnException<Gh6932RetryFailure>().ScheduleRetry(1.Seconds());
                opts.OnException<Gh6932PoisonFailure>().MoveToErrorQueue();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        await channel.QueueDeleteAsync(_queueName);
    }

    private IListeningAgent theListener =>
        _host!.GetRuntime().Endpoints.FindListeningAgent(new Uri("rabbitmq://queue/" + _queueName))!;

    [Fact]
    public async Task messages_that_fail_during_the_outage_are_retried_or_dead_lettered_after_it()
    {
        await executeAsync($"alter table {SchemaName}.wolverine_incoming_envelopes rename to incoming_away");
        await executeAsync($"alter table {SchemaName}.wolverine_dead_letters rename to dead_letters_away");

        var retried = Enumerable.Range(0, MessageCount).Select(_ => new Gh6932Retried(Guid.NewGuid())).ToArray();
        var poison = Enumerable.Range(0, MessageCount).Select(_ => new Gh6932Poison(Guid.NewGuid())).ToArray();
        foreach (var message in retried) await _host!.MessageBus().PublishAsync(message);
        foreach (var message in poison) await _host!.MessageBus().PublishAsync(message);

        // The first failure whose retry or dead letter cannot be stored pauses the listener, so the rest wait in the
        // queue rather than each holding a handler while it waits for the database. That wait was what made this test
        // time out: ~18 s per failing message, a few at a time, against 30 s of patience
        await waitUntilAsync(() => Task.FromResult(theListener.Status == ListeningStatus.Paused),
            "the listener never paused");
        Gh6932Handler.Attempts.Count.ShouldBeGreaterThan(0);

        (await SpecAssert.ContinuallyAsync("theListener.Status", () => theListener.Status, ListeningStatus.Paused, 1.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("theListener.Status stays Paused for 1.Seconds()");

        await executeAsync($"alter table {SchemaName}.incoming_away rename to wolverine_incoming_envelopes");
        await executeAsync($"alter table {SchemaName}.dead_letters_away rename to wolverine_dead_letters");

        await waitUntilAsync(() => Task.FromResult(theListener.Status == ListeningStatus.Accepting),
            "the listener never resumed");

        // Nothing was lost: every message either ran again or was dead lettered once the database was back
        await waitUntilAsync(
            () => Task.FromResult(retried.All(x => Gh6932Handler.Attempts.TryGetValue(x.Id, out var count) && count >= 2)),
            "some messages were never retried");
        await waitUntilAsync(async () => await countDeadLettersAsync() == MessageCount,
            "some messages were never dead lettered");
    }

    private static async Task waitUntilAsync(Func<Task<bool>> condition, string failure)
    {
        var deadline = DateTime.UtcNow.Add(30.Seconds());
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(failure);
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.CreateCommand(sql).ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<long> countDeadLettersAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        return (long)(await conn.CreateCommand($"select count(*) from {SchemaName}.wolverine_dead_letters")
            .ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }
}

public record Gh6932Retried(Guid Id);

public record Gh6932Poison(Guid Id);

public class Gh6932RetryFailure() : Exception("The first attempt always fails");

public class Gh6932PoisonFailure() : Exception("Every attempt fails");

public static class Gh6932Handler
{
    public static ConcurrentDictionary<Guid, int> Attempts { get; } = new();

    public static void Handle(Gh6932Retried message)
    {
        if (Attempts.AddOrUpdate(message.Id, 1, (_, count) => count + 1) == 1) throw new Gh6932RetryFailure();
    }

    public static void Handle(Gh6932Poison message)
    {
        Attempts.AddOrUpdate(message.Id, 1, (_, count) => count + 1);
        throw new Gh6932PoisonFailure();
    }
}
