using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.MQTT.Internals;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.MQTT.Tests;

/// <summary>
/// GH-6885. Each initialization of the transport added another TopicRoutingRule to the wolverine.topics endpoint.
/// MQTT has no separate endpoint pass (InitializeEndpointsAsync is its InitializeAsync) and builds no stateful
/// resource, so resource setup does not reach it today; the rule is still added only once. The host is built but
/// never started, and nothing listens on the port, so the managed client only schedules a reconnect; both clients the
/// two passes build are stopped at the end
/// </summary>
public class topic_routing_rule_added_once_6885
{
    [Fact]
    public async Task a_second_initialization_adds_no_duplicate_topic_routing_rule()
    {
        var port = PortFinder.GetAvailablePort();

        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Rules6885";
            opts.UseMqtt(mqtt => mqtt
                .WithClientOptions(client => client.WithTcpServer("127.0.0.1", port))
                .WithAutoReconnectDelay(1.Minutes()));
        });

        using var host = builder.Build();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<MqttTransport>();

        // MQTT has no separate endpoint pass, so this is its InitializeAsync
        ITransport initialization = transport;

        await initialization.InitializeEndpointsAsync(runtime);
        var firstClient = transport.Client;
        try
        {
            var topics = transport.Topics[MqttTopic.WolverineTopicsName];
            topics.Compile(runtime);
            topics.OutgoingRules.OfType<TopicRoutingRule>().ShouldHaveSingleItem();

            // A second initialization of the same transport
            await initialization.InitializeEndpointsAsync(runtime);
            topics.Compile(runtime);

            topics.OutgoingRules.OfType<TopicRoutingRule>().ShouldHaveSingleItem();
            topics.RoutingType.ShouldBe(RoutingMode.ByTopic);
        }
        finally
        {
            foreach (var client in new[] { firstClient, transport.Client }.Distinct())
            {
                await client.StopAsync();
                client.Dispose();
            }
        }
    }
}
