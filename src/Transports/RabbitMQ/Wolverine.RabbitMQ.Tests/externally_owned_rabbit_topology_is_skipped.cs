using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

// GH-3064: a queue or exchange marked ExternallyOwned() must never be declared (created) at startup
// nor deleted during resource teardown, even with AutoProvision on - the escape hatch for topology
// owned by another system where the calling identity lacks configure/delete permissions. Assertions
// hit the broker directly (passive declare on a separate admin connection) rather than relying on
// Wolverine's in-memory model.
public class externally_owned_rabbit_topology_is_skipped : IAsyncLifetime
{
    private readonly string _externalQueue = "ext-queue-" + Guid.NewGuid().ToString("N");
    private readonly string _externalExchange = "ext-exchange-" + Guid.NewGuid().ToString("N");
    private readonly string _ownedQueue = "owned-queue-" + Guid.NewGuid().ToString("N");
    private readonly string _passiveExchange = "passive-exchange-" + Guid.NewGuid().ToString("N");
    private readonly string _deadLetterQueue = "dead-letter-queue-" + Guid.NewGuid().ToString("N");

    public async ValueTask InitializeAsync() =>await  ValueTask.CompletedTask;
    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
            await using var channel = await conn.CreateChannelAsync();
            foreach (var q in new[] { _externalQueue, _ownedQueue, _deadLetterQueue })
            {
                try { await channel.QueueDeleteAsync(q, false, false); } catch { }
            }
            foreach (var e in new[] { _externalExchange, _passiveExchange, _deadLetterQueue })
            {
                try { await channel.ExchangeDeleteAsync(e); } catch { }
            }
        }
        catch
        {
            // ignore cleanup failures
        }
    }

    // --- broker-side existence checks via a separate admin connection ---

    private static async Task<QueueDeclareOk?> PassiveDeclareQueueAsync(string name)
    {
        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        try { return await channel.QueueDeclarePassiveAsync(name); }
        catch { return null; } // passive declare on a missing queue closes the channel with a 404
    }

    private static async Task<bool> QueueExistsAsync(string name) => await PassiveDeclareQueueAsync(name) != null;

    private static async Task<bool> ExchangeExistsAsync(string name)
    {
        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        try { await channel.ExchangeDeclarePassiveAsync(name); return true; }
        catch { return false; }
    }

    private static async Task PreCreateQueueAsync(string name)
    {
        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        await channel.QueueDeclareAsync(name, durable: true, exclusive: false, autoDelete: false);
    }

    private static async Task PreCreateExchangeAsync(string name)
    {
        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(name, type: "fanout", durable: true, autoDelete: false);
    }

    private static async Task PreCreateQueueOwnedByAnotherSystemAsync(string name, bool autoDelete = false)
    {
        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        await channel.QueueDeclareAsync(name, durable: true, exclusive: false, autoDelete: autoDelete,
            arguments: new Dictionary<string, object?> { ["x-dead-letter-exchange"] = "someone-elses-dlx" });
    }

    private static async Task DeleteQueueAsync(string name)
    {
        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        await channel.QueueDeleteAsync(name, false, false);
    }

    private static async Task<bool> WaitForConsumerAsync(string queueName)
    {
        var deadline = DateTimeOffset.UtcNow + 15.Seconds();
        while (DateTimeOffset.UtcNow < deadline)
        {
            if ((await PassiveDeclareQueueAsync(queueName))?.ConsumerCount == 1) return true;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        return false;
    }

    private static async Task<Dictionary<string, string>?> QueueArgumentsAsync(string name)
    {
        using var probe = await RabbitManagementProbe.RequireAsync(TestContext.Current.CancellationToken);
        return await probe.GetQueueArgumentsAsync(name, token: TestContext.Current.CancellationToken);
    }

    private static RabbitMqListener FindListener(IHost host, string queueName)
    {
        var agent = host.GetRuntime().Endpoints.ActiveListeners()
            .Single(x => x.Uri == new Uri($"rabbitmq://queue/{queueName}"));
        return ((ListeningAgent)agent).Listener.ShouldBeOfType<RabbitMqListener>();
    }

    private static Task WhenListenerFailsToConsumeAsync(IHost host, string queueName, CancellationToken token)
    {
        // The broker closes the listener's channel when the listener consumes from a missing queue
        var channelClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FindListener(host, queueName).Channel!.ChannelShutdownAsync += (_, _) =>
        {
            channelClosed.TrySetResult();
            return Task.CompletedTask;
        };
        return channelClosed.Task.WaitAsync(15.Seconds(), token);
    }

    [Fact]
    public async Task externally_owned_listener_queue_is_listened_to_with_auto_provision()
    {
        await PreCreateQueueOwnedByAnotherSystemAsync(_externalQueue);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq().AutoProvision();
                opts.ListenToRabbitQueue(_externalQueue)
                    .ExternallyOwned()
                    .DeadLetterQueueing(new DeadLetterQueue(_deadLetterQueue, DeadLetterQueueMode.InteropFriendly));
            }).StartAsync(TestContext.Current.CancellationToken);

        (await PassiveDeclareQueueAsync(_externalQueue))!.ConsumerCount.ShouldBe(1u);
    }

    [Fact]
    public async Task externally_owned_listener_queue_is_consumed()
    {
        await PreCreateQueueOwnedByAnotherSystemAsync(_externalQueue);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq().AutoProvision();
                opts.ListenToRabbitQueue(_externalQueue)
                    .ExternallyOwned()
                    .DeadLetterQueueing(new DeadLetterQueue(_deadLetterQueue, DeadLetterQueueMode.InteropFriendly))
                    .DefaultIncomingMessage<ExtMessage>();
            }).StartAsync(TestContext.Current.CancellationToken);

        var session = await host.TrackActivity()
            .Timeout(30.Seconds())
            .WaitForMessageToBeReceivedAt<ExtMessage>(host)
            .ExecuteAndWaitAsync(async Task (_) =>
            {
                await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
                await using var channel = await conn.CreateChannelAsync();
                await channel.BasicPublishAsync(string.Empty, _externalQueue, true, new BasicProperties(),
                    "{\"Name\":\"sent by another system\"}"u8.ToArray());
            });

        session.Executed.SingleMessage<ExtMessage>().Name.ShouldBe("sent by another system");
    }

    [Fact]
    public async Task externally_owned_listener_queue_keeps_its_arguments()
    {
        await PreCreateQueueOwnedByAnotherSystemAsync(_externalQueue);
        var argumentsSetByTheOwner = await QueueArgumentsAsync(_externalQueue);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq().AutoProvision();
                opts.ListenToRabbitQueue(_externalQueue)
                    .ExternallyOwned()
                    .DeadLetterQueueing(new DeadLetterQueue(_deadLetterQueue, DeadLetterQueueMode.InteropFriendly));
            }).StartAsync(TestContext.Current.CancellationToken);

        var arguments = await QueueArgumentsAsync(_externalQueue);
        arguments.ShouldBe(argumentsSetByTheOwner);
        arguments!["x-dead-letter-exchange"].ShouldBe("someone-elses-dlx");
    }

    [Fact]
    public async Task externally_owned_listener_queue_is_not_declared_again_after_broker_cancel()
    {
        await PreCreateQueueOwnedByAnotherSystemAsync(_externalQueue);
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq().AutoProvision();
                opts.ListenToRabbitQueue(_externalQueue)
                    .ExternallyOwned()
                    .DeadLetterQueueing(new DeadLetterQueue(_deadLetterQueue, DeadLetterQueueMode.InteropFriendly));
            }).StartAsync(TestContext.Current.CancellationToken);
        var listenerFailedToConsumeTheMissingQueue =
            WhenListenerFailsToConsumeAsync(host, _externalQueue, TestContext.Current.CancellationToken);

        await DeleteQueueAsync(_externalQueue);
        await listenerFailedToConsumeTheMissingQueue;

        (await QueueExistsAsync(_externalQueue)).ShouldBeFalse();
    }

    [Fact]
    public async Task dead_letter_queue_of_an_externally_owned_listener_is_declared_by_its_own_flag()
    {
        await PreCreateQueueOwnedByAnotherSystemAsync(_externalQueue);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq().AutoProvision();
                opts.ListenToRabbitQueue(_externalQueue)
                    .ExternallyOwned()
                    .DeadLetterQueueing(new DeadLetterQueue(_deadLetterQueue, DeadLetterQueueMode.InteropFriendly));
            }).StartAsync(TestContext.Current.CancellationToken);

        (await QueueExistsAsync(_deadLetterQueue)).ShouldBeTrue();
    }

    [Fact]
    public async Task externally_owned_dead_letter_queue_of_an_externally_owned_listener_is_not_declared()
    {
        await PreCreateQueueOwnedByAnotherSystemAsync(_externalQueue);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq().AutoProvision();
                opts.ListenToRabbitQueue(_externalQueue)
                    .ExternallyOwned()
                    .DeadLetterQueueing(new DeadLetterQueue(_deadLetterQueue, DeadLetterQueueMode.InteropFriendly)
                    {
                        ConfigureQueue = q => q.IsExternallyOwned = true
                    });
            }).StartAsync(TestContext.Current.CancellationToken);

        (await QueueExistsAsync(_deadLetterQueue)).ShouldBeFalse();
    }

    [Fact]
    public async Task dead_letter_queue_is_declared_for_an_externally_owned_auto_delete_listener_queue()
    {
        await PreCreateQueueOwnedByAnotherSystemAsync(_externalQueue, autoDelete: true);
        await PreCreateExchangeAsync(_deadLetterQueue);
        var argumentsSetByTheOwner = await QueueArgumentsAsync(_externalQueue);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq();
                opts.ListenToRabbitQueue(_externalQueue, q => q.AutoDelete = true)
                    .ExternallyOwned()
                    .DeadLetterQueueing(new DeadLetterQueue(_deadLetterQueue, DeadLetterQueueMode.InteropFriendly));
            }).StartAsync(TestContext.Current.CancellationToken);

        (await QueueExistsAsync(_deadLetterQueue)).ShouldBeTrue();

        var arguments = await QueueArgumentsAsync(_externalQueue);
        arguments.ShouldBe(argumentsSetByTheOwner);
        arguments!["x-dead-letter-exchange"].ShouldBe("someone-elses-dlx");
    }

    [Fact]
    public async Task owned_listener_queue_is_still_declared_with_auto_provision()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq().AutoProvision();
                opts.ListenToRabbitQueue(_ownedQueue);
            }).StartAsync(TestContext.Current.CancellationToken);

        (await QueueExistsAsync(_ownedQueue)).ShouldBeTrue();
    }

    [Fact]
    public async Task owned_auto_delete_listener_queue_is_declared_without_auto_provision()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq();
                opts.ListenToRabbitQueue(_ownedQueue, q => q.AutoDelete = true).DisableDeadLetterQueueing();
            }).StartAsync(TestContext.Current.CancellationToken);

        (await QueueExistsAsync(_ownedQueue)).ShouldBeTrue();
    }

    [Fact]
    public async Task owned_auto_delete_listener_queue_is_declared_again_on_the_same_channel_after_broker_cancel()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq();
                opts.ListenToRabbitQueue(_ownedQueue, q => q.AutoDelete = true).DisableDeadLetterQueueing();
            }).StartAsync(TestContext.Current.CancellationToken);
        var listenerChannel = FindListener(host, _ownedQueue).Channel!;

        await DeleteQueueAsync(_ownedQueue);

        (await WaitForConsumerAsync(_ownedQueue)).ShouldBeTrue();
        listenerChannel.IsOpen.ShouldBeTrue();
    }

    [Fact]
    public async Task owned_listener_queue_is_not_declared_again_after_broker_cancel_without_auto_provision()
    {
        await PreCreateQueueAsync(_ownedQueue);
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq();
                opts.ListenToRabbitQueue(_ownedQueue);
            }).StartAsync(TestContext.Current.CancellationToken);
        var listenerFailedToConsumeTheMissingQueue =
            WhenListenerFailsToConsumeAsync(host, _ownedQueue, TestContext.Current.CancellationToken);

        await DeleteQueueAsync(_ownedQueue);
        await listenerFailedToConsumeTheMissingQueue;

        (await QueueExistsAsync(_ownedQueue)).ShouldBeFalse();
    }

    // === Setup: externally-owned topology is never created ===

    [Fact]
    public async Task externally_owned_queue_is_not_created_at_startup()
    {
        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.PublishMessage<ExtMessage>().ToRabbitQueue(_externalQueue).ExternallyOwned();
        });

        (await QueueExistsAsync(_externalQueue)).ShouldBeFalse();
    }

    [Fact]
    public async Task externally_owned_exchange_is_not_created_at_startup()
    {
        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.PublishMessage<ExtMessage>().ToRabbitExchange(_externalExchange).ExternallyOwned();
        });

        (await ExchangeExistsAsync(_externalExchange)).ShouldBeFalse();
    }

    [Fact]
    public async Task owned_topology_is_still_created_alongside_externally_owned()
    {
        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.UseRabbitMq().AutoProvision();
            opts.PublishMessage<ExtMessage>().ToRabbitQueue(_externalQueue).ExternallyOwned();
            opts.PublishMessage<OwnedMessage>().ToRabbitQueue(_ownedQueue); // owned -> should be created
        });

        (await QueueExistsAsync(_ownedQueue)).ShouldBeTrue();
        (await QueueExistsAsync(_externalQueue)).ShouldBeFalse();
    }

    // === Teardown: externally-owned topology survives ===

    [Fact]
    public async Task teardown_leaves_an_externally_owned_listener_queue_alone()
    {
        await PreCreateQueueAsync(_externalQueue);

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.UseRabbitMq();
            opts.ListenToRabbitQueue(_externalQueue).ExternallyOwned();
        });

        var queue = host.Get<WolverineOptions>().RabbitMqTransport().Queues[_externalQueue];
        await queue.TeardownAsync(NullLogger.Instance);

        (await QueueExistsAsync(_externalQueue)).ShouldBeTrue();
    }

    [Fact]
    public async Task teardown_leaves_an_externally_owned_exchange_alone()
    {
        await PreCreateExchangeAsync(_externalExchange);

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.UseRabbitMq();
            opts.PublishMessage<ExtMessage>().ToRabbitExchange(_externalExchange).ExternallyOwned();
        });

        var exchange = host.Get<WolverineOptions>().RabbitMqTransport().Exchanges[_externalExchange];
        await exchange.TeardownAsync(NullLogger.Instance);

        (await ExchangeExistsAsync(_externalExchange)).ShouldBeTrue();
    }

    // === Q3: DeclarePassive exchanges must also survive teardown (no longer deleted) ===

    [Fact]
    public async Task teardown_leaves_a_declare_passive_exchange_alone()
    {
        await PreCreateExchangeAsync(_passiveExchange);

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.PublishMessage<ExtMessage>().ToRabbitExchange(_passiveExchange, ex => ex.DeclarePassive = true);
        });

        var exchange = host.Get<WolverineOptions>().RabbitMqTransport().Exchanges[_passiveExchange];
        await exchange.TeardownAsync(NullLogger.Instance);

        (await ExchangeExistsAsync(_passiveExchange)).ShouldBeTrue();
    }
}

public record ExtMessage(string Name);

public record OwnedMessage(string Name);

public static class ExtMessageHandler
{
    public static void Handle(ExtMessage message)
    {
    }
}
