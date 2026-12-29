using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Shouldly;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ.Internal;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-6992. Sharded queues and exclusive listeners were declared without <c>x-single-active-consumer</c>, so on RabbitMQ
/// the leader's assignment was the only thing that kept a second node off a queue that should have one reader. A node
/// that hung, or was cut off from the leader but not from the broker, read beside the new owner when it woke up.
/// <c>SingleActiveConsumer()</c> is an opt-in that declares the queue with the argument, so the broker itself holds a
/// second consumer back as a standby. Off by default, because RabbitMQ refuses to redeclare an existing queue with
/// different arguments.
/// </summary>
public class single_active_consumer_6992
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task sharded_queues_are_declared_without_a_single_active_consumer_by_default()
    {
        var baseName = RabbitTesting.NextQueueName();

        using var host = await startShardedAsync(baseName, singleActiveConsumer: false);
        using var probe = await RabbitManagementProbe.RequireAsync(Token);

        try
        {
            foreach (var queue in new[] { baseName + "1", baseName + "2" })
            {
                var arguments = (await probe.GetQueueArgumentsAsync(queue, token: Token)).ShouldNotBeNull();
                arguments.ContainsKey(RabbitMqTransport.SingleActiveConsumerHeader).ShouldBeFalse();
            }
        }
        finally
        {
            await host.StopAsync(Token);
            await deleteQueuesAsync(baseName + "1", baseName + "2");
        }
    }

    [Fact]
    public async Task sharded_queues_can_opt_into_a_single_active_consumer()
    {
        var baseName = RabbitTesting.NextQueueName();

        using var host = await startShardedAsync(baseName, singleActiveConsumer: true);
        using var probe = await RabbitManagementProbe.RequireAsync(Token);

        try
        {
            foreach (var queue in new[] { baseName + "1", baseName + "2" })
            {
                // What the broker holds, not the dictionary Wolverine assembled to send it
                var arguments = (await probe.GetQueueArgumentsAsync(queue, token: Token)).ShouldNotBeNull();
                arguments[RabbitMqTransport.SingleActiveConsumerHeader].ShouldBe("True", StringCompareShould.IgnoreCase);
            }
        }
        finally
        {
            await host.StopAsync(Token);
            await deleteQueuesAsync(baseName + "1", baseName + "2");
        }
    }

    [Fact]
    public void a_node_that_only_publishes_to_the_sharded_queues_declares_them_the_same_way()
    {
        var options = new WolverineOptions();
        options.UseRabbitMq();

        options.MessagePartitioning.ByMessage<Sac6992Message>(x => x.RunId.ToString())
            .PublishToShardedRabbitQueues("sac6992-publish-only", 2, topology =>
            {
                topology.SingleActiveConsumer();
                topology.Message<Sac6992Message>();
            });

        // Set on the queues, not on listener configuration a publish-only node never builds
        var transport = options.RabbitMqTransport();
        transport.Queues["sac6992-publish-only1"].SingleActiveConsumer.ShouldBeTrue();
        transport.Queues["sac6992-publish-only2"].SingleActiveConsumer.ShouldBeTrue();
    }

    [Fact]
    public async Task a_second_listener_on_a_single_active_consumer_queue_waits_as_a_standby()
    {
        var queueName = RabbitTesting.NextQueueName();
        var runId = Guid.NewGuid();

        var one = await startListenerAsync(queueName, "one", singleActiveConsumer: true);
        var two = await startListenerAsync(queueName, "two", singleActiveConsumer: true);

        try
        {
            await sendAsync(one, queueName, runId, 20);
            var handled = await waitForAsync(runId, 20);

            // One node took every message. The broker picks the first consumer to attach, so which one is not asserted
            handled.Select(x => x.Node).Distinct().Count().ShouldBe(1);
            var active = handled[0].Node;

            // The standby takes over when the active consumer goes away
            var (stopping, remaining) = active == "one" ? (one, two) : (two, one);
            await stopping.StopAsync(Token);
            stopping.Dispose();

            var secondRun = Guid.NewGuid();
            await sendAsync(remaining, queueName, secondRun, 5);
            var afterFailover = await waitForAsync(secondRun, 5);

            afterFailover.ShouldAllBe(x => x.Node != active);
        }
        finally
        {
            foreach (var host in new[] { one, two })
            {
                try
                {
                    await host.StopAsync(Token);
                    host.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // the one stopped mid-test
                }
            }

            await deleteQueuesAsync(queueName);
        }
    }

    [Fact]
    public async Task without_the_option_two_listeners_both_read_the_queue()
    {
        // The control for the test above: without the argument the broker spreads the queue across both consumers
        var queueName = RabbitTesting.NextQueueName();
        var runId = Guid.NewGuid();

        using var one = await startListenerAsync(queueName, "one", singleActiveConsumer: false);
        using var two = await startListenerAsync(queueName, "two", singleActiveConsumer: false);

        try
        {
            await sendAsync(one, queueName, runId, 20);
            var handled = await waitForAsync(runId, 20);

            handled.Select(x => x.Node).Distinct().Count().ShouldBe(2);
        }
        finally
        {
            await two.StopAsync(Token);
            await one.StopAsync(Token);
            await deleteQueuesAsync(queueName);
        }
    }

    [Fact]
    public async Task opting_an_existing_queue_in_fails_at_startup_with_the_migration_steps()
    {
        var queueName = RabbitTesting.NextQueueName();

        // The queue as an earlier deployment, without the option, left it: declared by Wolverine, so with its dead letter
        // exchange. The broker names one mismatched argument at a time, and this one has to be the only mismatch
        var factory = new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort };
        await using (var connection = await factory.CreateConnectionAsync(Token))
        await using (var channel = await connection.CreateChannelAsync(cancellationToken: Token))
        {
            await channel.QueueDeclareAsync(queueName, true, false, false,
                new Dictionary<string, object?> { ["x-dead-letter-exchange"] = RabbitMqTransport.DeadLetterQueueName },
                cancellationToken: Token);
        }

        try
        {
            var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
            {
                using var host = await startListenerAsync(queueName, "one", singleActiveConsumer: true);
            });

            ex.Message.ShouldContain(queueName);
            ex.Message.ShouldContain(RabbitMqTransport.SingleActiveConsumerHeader);
            ex.Message.ShouldContain("SingleActiveConsumer()");
            ex.Message.ShouldContain("delete the queue");
            ex.InnerException.ShouldBeOfType<OperationInterruptedException>();
        }
        finally
        {
            await deleteQueuesAsync(queueName);
        }
    }

    [Fact]
    public async Task an_existing_queue_is_left_alone_without_the_option()
    {
        // The existing deployment: a queue declared before the option existed starts exactly as it did
        var queueName = RabbitTesting.NextQueueName();

        var factory = new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort };
        await using (var connection = await factory.CreateConnectionAsync(Token))
        await using (var channel = await connection.CreateChannelAsync(cancellationToken: Token))
        {
            await channel.QueueDeclareAsync(queueName, true, false, false,
                new Dictionary<string, object?> { ["x-dead-letter-exchange"] = RabbitMqTransport.DeadLetterQueueName },
                cancellationToken: Token);
        }

        try
        {
            using var host = await startListenerAsync(queueName, "one", singleActiveConsumer: false);
            await host.StopAsync(Token);
        }
        finally
        {
            await deleteQueuesAsync(queueName);
        }
    }

    private static Task<IHost> startShardedAsync(string baseName, bool singleActiveConsumer)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();
                opts.UseRabbitMq().AutoProvision();

                // The sharded queues are durable listeners, which refuse to start without a message store
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "sac6992");

                opts.MessagePartitioning.ByMessage<Sac6992Message>(x => x.RunId.ToString());
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedRabbitQueues(baseName, 2, queues =>
                    {
                        if (singleActiveConsumer) queues.SingleActiveConsumer();
                    });
                    topology.Message<Sac6992Message>();
                });
            }).StartAsync(Token);
    }

    private static Task<IHost> startListenerAsync(string queueName, string node, bool singleActiveConsumer)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Sac6992" + node;
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Sac6992Handler));
                opts.Services.AddSingleton(new Sac6992Node(node));

                opts.UseRabbitMq().AutoProvision();

                var listener = opts.ListenToRabbitQueue(queueName);
                if (singleActiveConsumer) listener.SingleActiveConsumer();

                opts.PublishMessage<Sac6992Message>().ToRabbitQueue(queueName);
            }).StartAsync(Token);
    }

    private static async Task sendAsync(IHost host, string queueName, Guid runId, int count)
    {
        var bus = host.MessageBus();
        for (var i = 0; i < count; i++)
        {
            await bus.EndpointFor(new Uri($"rabbitmq://queue/{queueName}")).SendAsync(new Sac6992Message(runId, i));
        }
    }

    private static async Task<IReadOnlyList<(string Node, int Number)>> waitForAsync(Guid runId, int count)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            var handled = Sac6992Handler.HandledFor(runId);
            if (handled.Count >= count) return handled;
            await Task.Delay(100, Token);
        }

        throw new TimeoutException(
            $"Only {Sac6992Handler.HandledFor(runId).Count} of {count} messages were handled within 30 seconds");
    }

    private static async Task deleteQueuesAsync(params string[] queueNames)
    {
        var factory = new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort };
        await using var connection = await factory.CreateConnectionAsync(CancellationToken.None);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken.None);
        foreach (var queueName in queueNames)
        {
            await channel.QueueDeleteAsync(queueName, false, false, cancellationToken: CancellationToken.None);
        }
    }
}

public record Sac6992Message(Guid RunId, int Number);

public record Sac6992Node(string Name);

public static class Sac6992Handler
{
    private static readonly ConcurrentQueue<(Guid RunId, string Node, int Number)> _handled = new();

    public static IReadOnlyList<(string Node, int Number)> HandledFor(Guid runId)
    {
        return _handled.Where(x => x.RunId == runId).Select(x => (x.Node, x.Number)).ToArray();
    }

    public static void Handle(Sac6992Message message, Sac6992Node node)
    {
        _handled.Enqueue((message.RunId, node.Name, message.Number));
    }
}
