using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Kafka.Internals;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6885. The transport's endpoints are initialized twice when resource setup runs before the host starts
/// (WolverineSystemPart.FindResources(), then InitializeAsync at start up), and each pass added another
/// TopicRoutingRule to the wolverine.topics endpoint. The host is built but never started, so nothing connects to
/// Kafka
/// </summary>
public class topic_routing_rule_added_once_6885
{
    [Fact]
    public async Task a_second_initialization_adds_no_duplicate_topic_routing_rule()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Rules6885";
            opts.UseKafka(KafkaContainerFixture.ConnectionString);
        });

        using var host = builder.Build();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<KafkaTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        var topics = transport.Topics[KafkaTopic.WolverineTopicsName];
        topics.Compile(runtime);
        topics.OutgoingRules.OfType<TopicRoutingRule>().ShouldHaveSingleItem();

        // The second pass, as the runtime's start up makes after resource setup
        await transport.InitializeEndpointsAsync(runtime);
        topics.Compile(runtime);

        topics.OutgoingRules.OfType<TopicRoutingRule>().ShouldHaveSingleItem();
        topics.RoutingType.ShouldBe(RoutingMode.ByTopic);
    }
}
