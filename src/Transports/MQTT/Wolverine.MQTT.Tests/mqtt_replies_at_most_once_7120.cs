using System.Collections.Concurrent;
using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Shouldly;
using Wolverine.MQTT.Internals;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.MQTT.Tests;

/// <summary>
/// GH-7120. A broker counts the unacknowledged messages at quality of service 1 and 2 for the whole connection, so while a
/// paused listener holds that limit, the replies to this node's requests wait too, and the request times out.
/// <c>ReceiveRepliesAtMostOnce()</c> subscribes to the system reply topic at quality of service 0, which the limit doesn't
/// count.
/// </summary>
public class mqtt_replies_at_most_once_7120 : IAsyncLifetime
{
    private readonly int _port = PortFinder.GetAvailablePort();
    private readonly ConcurrentDictionary<string, MqttQualityOfServiceLevel> _subscriptions = new();
    private MqttServer _server = null!;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointPort(_port).Build());

        _server.InterceptingSubscriptionAsync += e =>
        {
            _subscriptions[e.TopicFilter.Topic] = e.TopicFilter.QualityOfServiceLevel;
            return Task.CompletedTask;
        };

        await _server.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await _server.StopAsync();
        _server.Dispose();
    }

    private async Task<MqttQualityOfServiceLevel> replyTopicSubscriptionAsync(bool atMostOnce)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                var mqtt = opts.UseMqtt(builder => builder
                    .WithClientOptions(client => client.WithTcpServer("127.0.0.1", _port)));
                if (atMostOnce) mqtt.ReceiveRepliesAtMostOnce();

                opts.ListenToMqttTopic("app/in");
            }).StartAsync(TestContext.Current.CancellationToken);

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var reply = _subscriptions.Where(x => x.Key.Contains("wolverine/response/")).ToArray();
            if (reply.Length == 1) return reply[0].Value;

            stopwatch.Elapsed.ShouldBeLessThan(10.Seconds(), "The broker never saw the subscription to the reply topic");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task the_reply_topic_is_subscribed_at_least_once_by_default()
    {
        (await replyTopicSubscriptionAsync(false)).ShouldBe(MqttQualityOfServiceLevel.AtLeastOnce);
        _subscriptions["app/in"].ShouldBe(MqttQualityOfServiceLevel.AtLeastOnce);
    }

    [Fact]
    public async Task the_reply_topic_is_subscribed_at_most_once_when_asked()
    {
        (await replyTopicSubscriptionAsync(true)).ShouldBe(MqttQualityOfServiceLevel.AtMostOnce);

        // Only the reply topic
        _subscriptions["app/in"].ShouldBe(MqttQualityOfServiceLevel.AtLeastOnce);
        var transport = _host!.GetRuntime().Options.Transports.GetOrCreate<MqttTransport>();
        transport.ReplyEndpoint().ShouldBeOfType<MqttTopic>().QualityOfServiceLevel
            .ShouldBe(MqttQualityOfServiceLevel.AtMostOnce);
    }
}

/// <summary>
/// GH-7120, against Mosquitto. The receiving node asks for a Receive Maximum of 20, so a listener that back pressure has
/// stopped holds the connection's whole limit after 20 messages
/// </summary>
[Collection("mosquitto")]
public class mosquitto_replies_at_most_once_7120
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_request_while_a_listener_is_paused(bool atMostOnce)
    {
        var id = Guid.NewGuid().ToString("N");
        var (slow, asks) = ($"slow7120/{id}", $"asks7120/{id}");
        var state = new Paused7119();
        var arrived = 0;

        using var sender = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.ServiceName = "sender" + id;
            opts.UseMqtt(x => x.WithClientOptions(c =>
                    c.WithTcpServer(MosquittoContainerFixture.Host, MosquittoContainerFixture.Port)))
                .ScopeReplyTopicToApplication();
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Ask7119Handler));
            opts.ListenToMqttTopic(asks);
            opts.PublishMessage<Slow7119>().ToMqttTopic(slow).SendInline();
        }).StartAsync(TestContext.Current.CancellationToken);

        using var receiver = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.ServiceName = "receiver" + id;
            var mqtt = opts.UseMqtt(x => x.WithClientOptions(c =>
                {
                    c.WithTcpServer(MosquittoContainerFixture.Host, MosquittoContainerFixture.Port);
                    c.WithReceiveMaximum(20);
                }))
                .ScopeReplyTopicToApplication();
            if (atMostOnce) mqtt.ReceiveRepliesAtMostOnce();

            opts.Services.AddSingleton(state);
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Paused7119Handler));
            opts.ListenToMqttTopic(slow).BufferedInMemory(new BufferingLimits(10, 5)).MaximumParallelMessages(5);
            opts.PublishMessage<Ask7119>().ToMqttTopic(asks).SendInline();
        }).StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var agent = receiver.GetRuntime().Endpoints.ActiveListeners()
                .Single(x => x.Endpoint.Uri.ToString().Contains(slow));
            receiver.GetRuntime().Options.Transports.GetOrCreate<MqttTransport>().Client
                .ApplicationMessageReceivedAsync += args =>
            {
                if (args.ApplicationMessage.Topic == slow) Interlocked.Increment(ref arrived);
                return Task.CompletedTask;
            };

            // Works before the pause
            (await asksAsync(receiver)).ShouldBeTrue();

            // A buffered listener acknowledges what it takes in until back pressure stops it, so stop it first
            var bus = sender.MessageBus();
            for (var i = 0; i < 30; i++) await bus.PublishAsync(new Slow7119(i));

            var watch = Stopwatch.StartNew();
            while (agent.Status != ListeningStatus.TooBusy)
            {
                watch.Elapsed.ShouldBeLessThan(20.Seconds(), "The listener never paused");
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            for (var i = 30; i < 130; i++) await bus.PublishAsync(new Slow7119(i));

            // Until the broker stops sending: the paused topic's unacknowledged messages fill the connection's limit
            var seen = -1;
            while (Volatile.Read(ref arrived) != seen)
            {
                watch.Elapsed.ShouldBeLessThan(40.Seconds(), "The broker never stopped sending the paused topic");
                seen = Volatile.Read(ref arrived);
                await Task.Delay(1.Seconds(), TestContext.Current.CancellationToken);
            }

            seen.ShouldBeLessThan(130, "the broker sent everything, so nothing held up the connection");

            // At quality of service 1 the reply waits behind the paused topic's unacknowledged messages
            (await asksAsync(receiver)).ShouldBe(atMostOnce);
        }
        finally
        {
            state.Gate.TrySetResult();
            await receiver.StopAsync(CancellationToken.None);
            await sender.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<bool> asksAsync(IHost receiver)
    {
        try
        {
            await receiver.MessageBus()
                .InvokeAsync<Answer7119>(new Ask7119(1), TestContext.Current.CancellationToken, 5.Seconds());
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
