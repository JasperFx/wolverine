using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Bugs;

/// <summary>
/// GH-6028. The broker can cancel a consumer with basic.cancel and leave its channel and connection open: a quorum
/// queue's delivery acknowledgement timeout on RabbitMQ 4.3+, or the queue being deleted and declared again. #3171
/// rebuilds a listener whose channel closes, but here nothing closes, so the listener sat on an open channel with no
/// consumer and messages piled up in the queue until the application restarted
/// </summary>
public class Bug_6028_consumer_reregisters_after_broker_cancel : IAsyncLifetime
{
    private readonly string _queueName = $"bug6028-{Guid.NewGuid():N}";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Bug6028";
                opts.UseRabbitMq()
                    .AutoProvision()
                    .AutoPurgeOnStartup();

                opts.PublishMessage<Bug6028Message>().ToRabbitQueue(_queueName);
                opts.ListenToRabbitQueue(_queueName).ProcessInline().PreFetchCount(1);

                opts.LocalRoutingConventionDisabled = true;
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private RabbitMqListener findListener()
    {
        var agent = _host.GetRuntime().Endpoints.ActiveListeners()
            .Single(x => x.Uri == new Uri($"rabbitmq://queue/{_queueName}"));
        return ((ListeningAgent)agent).Listener.ShouldBeOfType<RabbitMqListener>();
    }

    private static async Task<bool> waitForAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return true;
            await Task.Delay(100);
        }

        return await condition();
    }

    private async Task publishAndExpectHandledAsync(string value)
    {
        await _host.MessageBus().PublishAsync(new Bug6028Message(value));

        var handled = await waitForAsync(() =>
        {
            lock (Bug6028MessageHandler.Received)
            {
                return Task.FromResult(Bug6028MessageHandler.Received.Contains(value));
            }
        }, 30.Seconds());

        handled.ShouldBeTrue($"Expected the message '{value}' to be received and handled");
    }

    // A fresh channel per probe: a passive declare of a missing queue closes the channel it runs on
    private async Task<uint> consumerCountAsync(IConnection connection)
    {
        try
        {
            await using var channel = await connection.CreateChannelAsync();
            return (await channel.QueueDeclarePassiveAsync(_queueName)).ConsumerCount;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    [Fact]
    public async Task the_listener_consumes_again_after_the_broker_cancels_its_consumer()
    {
        await publishAndExpectHandledAsync("before-cancel");

        var listener = findListener();
        var originalChannel = listener.Channel!;

        var factory = new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort };
        await using var connection = await factory.CreateConnectionAsync(TestContext.Current.CancellationToken);

        (await consumerCountAsync(connection)).ShouldBe(1u);

        // Deleting the queue makes the broker send basic.cancel to its consumer and keep the consumer's channel open
        await using (var admin = await connection.CreateChannelAsync(cancellationToken: TestContext.Current.CancellationToken))
        {
            await admin.QueueDeleteAsync(_queueName, cancellationToken: TestContext.Current.CancellationToken);
        }

        // Exactly one consumer again, without restarting anything. The listener declares the queue again itself,
        // since it owns provisioning here
        (await waitForAsync(async () => await consumerCountAsync(connection) == 1, 15.Seconds()))
            .ShouldBeTrue("the listener never registered a consumer again after basic.cancel");

        // On the channel it already had: the broker never closed it
        listener.Channel.ShouldBeSameAs(originalChannel);
        originalChannel.IsOpen.ShouldBeTrue();

        await publishAndExpectHandledAsync("after-cancel");

        (await consumerCountAsync(connection)).ShouldBe(1u);
    }
}

public record Bug6028Message(string Value);

public static class Bug6028MessageHandler
{
    public static readonly List<string> Received = new();

    public static void Handle(Bug6028Message message)
    {
        lock (Received)
        {
            Received.Add(message.Value);
        }
    }
}
