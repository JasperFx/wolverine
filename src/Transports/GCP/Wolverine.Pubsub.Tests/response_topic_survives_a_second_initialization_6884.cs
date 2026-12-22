using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.Pubsub.Tests;

/// <summary>
/// GH-6884. The transport's endpoints are initialized twice when resource setup runs before the host starts
/// (WolverineSystemPart.FindResources(), then InitializeAsync at start up), and AssignedNodeNumber can change in
/// between. Each pass built a fresh response topic endpoint and replaced the old one, under a new name when the node
/// number had changed. The host is built but never started, so nothing connects to Pub/Sub
/// </summary>
public class response_topic_survives_a_second_initialization_6884
{
    private static IHost buildHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Identity6884";
            opts.Durability.Mode = DurabilityMode.Balanced;
            opts.UsePubsub("wolverine").EnableSystemEndpoints();
        });

        return builder.Build();
    }

    [Fact]
    public async Task a_second_pass_keeps_the_response_topic_endpoint()
    {
        using var host = buildHost();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<PubsubTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        var replies = transport.Topics.Single(x => x.IsUsedForReplies);
        replies.Compile(runtime);

        // The second pass, as the runtime's start up makes after resource setup
        await transport.InitializeEndpointsAsync(runtime);

        transport.Topics.Single(x => x.IsUsedForReplies).ShouldBeSameAs(replies);
    }

    [Fact]
    public async Task the_response_topic_from_the_first_pass_is_kept_when_the_node_number_changes()
    {
        using var host = buildHost();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<PubsubTransport>();

        response_topic_collision_6798.setAssignedNodeNumber(runtime.Options, 101);
        await transport.InitializeEndpointsAsync(runtime);
        var replies = transport.Topics.Single(x => x.IsUsedForReplies);
        replies.EndpointName.ShouldBe("wlvrn.responses.101");
        replies.Compile(runtime);

        // The node number changes before the second pass, as it can between resource setup and start up
        response_topic_collision_6798.setAssignedNodeNumber(runtime.Options, 202);
        await transport.InitializeEndpointsAsync(runtime);

        transport.Topics.Single(x => x.IsUsedForReplies).ShouldBeSameAs(replies);
        transport.Topics.ShouldNotContain(x => x.EndpointName == "wlvrn.responses.202");
        replies.EndpointName.ShouldBe("wlvrn.responses.101");
    }
}
