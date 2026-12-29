using System.Collections.Concurrent;
using System.Diagnostics;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MQTTnet.Server;
using Shouldly;
using Wolverine.MQTT.Internals;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Wolverine.MQTT.Tests;

public record AppReplyRequest6793(string Name);

public record AppReplyResponse6793(string Name);

public static class AppReplyRequest6793Handler
{
    public static AppReplyResponse6793 Handle(AppReplyRequest6793 request) => new(request.Name);
}

/// <summary>
/// Stands in for the other application: a reply for the first application that reaches it is no reply it is
/// waiting for, so it falls through to ordinary handling, which this records
/// </summary>
public static class AppReplyResponse6793Handler
{
    public static readonly ConcurrentQueue<string> Received = new();

    public static void Handle(AppReplyResponse6793 response) => Received.Enqueue(response.Name);
}

/// <summary>
/// #6793. Balanced node numbers are elected per application, so node 1 of two different applications on one broker
/// both subscribed to <c>wolverine/response/1</c>, and each received the other's replies. In a non-shared MQTT
/// subscription every subscriber gets a copy
/// </summary>
public class mqtt_reply_topic_per_application_6793 : IAsyncLifetime
{
    private readonly int _port = PortFinder.GetAvailablePort();
    private readonly ConcurrentQueue<(string ClientId, string Topic)> _subscriptions = new();
    private MqttServer _server = null!;
    private readonly List<IHost> _hosts = new();

    public async ValueTask InitializeAsync()
    {
        _server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointPort(_port).Build());

        _server.InterceptingSubscriptionAsync += e =>
        {
            _subscriptions.Enqueue((e.ClientId, e.TopicFilter.Topic));
            return Task.CompletedTask;
        };

        await _server.StartAsync();

        while (AppReplyResponse6793Handler.Received.TryDequeue(out _))
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }

        await _server.StopAsync();
        _server.Dispose();
    }

    private async Task<IHost> startApplicationAsync(string serviceName, Action<MqttTransportExpression>? configureMqtt,
        Type handlerType)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = serviceName;

                // Balanced, each application with a message store of its own, so each elects its own node 1
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString,
                    serviceName.ToLowerInvariant().Replace('.', '_'));
                opts.Services.AddResourceSetupOnStartup();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(handlerType);

                var mqtt = opts.UseMqtt(builder => builder
                    .WithClientOptions(client => client.WithTcpServer("127.0.0.1", _port)));
                configureMqtt?.Invoke(mqtt);

                opts.ListenToMqttTopic($"{serviceName}/in");
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private static MqttTransport transportOf(IHost host) =>
        host.GetRuntime().Options.Transports.GetOrCreate<MqttTransport>();

    private async Task waitForSubscriptionAsync(string topic, int subscribers)
    {
        var stopwatch = Stopwatch.StartNew();
        while (_subscriptions.Where(x => x.Topic == topic).Select(x => x.ClientId).Distinct().Count() < subscribers)
        {
            stopwatch.Elapsed.ShouldBeLessThan(15.Seconds(), $"Fewer than {subscribers} subscriptions to {topic}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<AppReplyResponse6793> invokeAsync(IHost requester, string serviceName, string name)
    {
        // Through the MQTT endpoint, as a remote node would, rather than to the handler in this process
        return await requester.MessageBus().EndpointFor(new Uri($"mqtt://topic/{serviceName}/in"))
            .InvokeAsync<AppReplyResponse6793>(new AppReplyRequest6793(name), TestContext.Current.CancellationToken,
                15.Seconds());
    }

    [Fact]
    public async Task by_default_node_1_of_two_applications_share_one_reply_topic_and_see_each_others_replies()
    {
        var first = await startApplicationAsync("gh6793_first", null, typeof(AppReplyRequest6793Handler));
        var second = await startApplicationAsync("gh6793_second", null, typeof(AppReplyResponse6793Handler));

        var firstNode = first.GetRuntime().DurabilitySettings.AssignedNodeNumber;
        second.GetRuntime().DurabilitySettings.AssignedNodeNumber.ShouldBe(firstNode);

        var replyTopic = transportOf(first).ResponseTopic!;
        replyTopic.ShouldBe($"wolverine/response/{firstNode}");
        transportOf(second).ResponseTopic.ShouldBe(replyTopic);

        await waitForSubscriptionAsync(replyTopic, 2);
        await waitForSubscriptionAsync("gh6793_first/in", 1);

        (await invokeAsync(first, "gh6793_first", "for the first application")).Name
            .ShouldBe("for the first application");

        // The other application got a copy of the reply too
        var stopwatch = Stopwatch.StartNew();
        while (!AppReplyResponse6793Handler.Received.Contains("for the first application"))
        {
            stopwatch.Elapsed.ShouldBeLessThan(10.Seconds(),
                "The second application never received the first application's reply");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task with_the_service_name_in_the_reply_topic_each_application_gets_only_its_own_replies()
    {
        var first = await startApplicationAsync("gh6793_first",
            mqtt => mqtt.ScopeReplyTopicToApplication(), typeof(AppReplyRequest6793Handler));
        var second = await startApplicationAsync("gh6793_second",
            mqtt => mqtt.ScopeReplyTopicToApplication(), typeof(AppReplyResponse6793Handler));

        var node = first.GetRuntime().DurabilitySettings.AssignedNodeNumber;
        second.GetRuntime().DurabilitySettings.AssignedNodeNumber.ShouldBe(node);

        transportOf(first).ResponseTopic.ShouldBe($"wolverine/response/gh6793_first/{node}");
        transportOf(second).ResponseTopic.ShouldBe($"wolverine/response/gh6793_second/{node}");

        await waitForSubscriptionAsync(transportOf(first).ResponseTopic!, 1);
        await waitForSubscriptionAsync(transportOf(second).ResponseTopic!, 1);
        await waitForSubscriptionAsync("gh6793_first/in", 1);

        (await invokeAsync(first, "gh6793_first", "for the first application")).Name
            .ShouldBe("for the first application");

        // Long enough for a stray copy to have arrived, as it does within milliseconds without the option
        (await SpecAssert.ContinuallyAsync(() => !AppReplyResponse6793Handler.Received.Contains("for the first application"),
                2.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("no stray copy of the first application's reply arrives in 2.Seconds()");
    }

    [Fact]
    public async Task the_service_name_goes_inside_the_reply_topic_prefix()
    {
        var host = await startApplicationAsync("Orders.Api",
            mqtt => mqtt.ReplyTopicPrefix("app/acme").ScopeReplyTopicToApplication(),
            typeof(AppReplyRequest6793Handler));

        var node = host.GetRuntime().DurabilitySettings.AssignedNodeNumber;
        transportOf(host).ResponseTopic.ShouldBe($"app/acme/wolverine/response/orders-api/{node}");
        await waitForSubscriptionAsync(transportOf(host).ResponseTopic!, 1);
    }
}

public static class mqtt_reply_topic_per_application_samples_6793
{
    public static async Task include_the_service_name_in_the_reply_topic()
    {
        #region sample_mqtt_reply_topic_with_service_name
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "orders";

                opts.UseMqtt(mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("broker")))

                    // The reply topic becomes wolverine/response/orders/{node}, so node 1 of
                    // this application and node 1 of another application on the same broker
                    // no longer subscribe to the same reply topic
                    .ScopeReplyTopicToApplication();
            }).StartAsync();
        #endregion
    }
}
