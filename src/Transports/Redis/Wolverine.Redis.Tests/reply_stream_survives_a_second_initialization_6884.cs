using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Redis.Internal;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.Redis.Tests;

/// <summary>
/// GH-6884. The transport's endpoints are initialized twice when resource setup runs before the host starts
/// (WolverineSystemPart.FindResources(), then InitializeAsync at start up), and AssignedNodeNumber can change in
/// between. Each pass built a fresh reply stream endpoint and replaced the old one, under a new name when the node
/// number had changed. The host is built but never started, and the connection is opened lazily, so nothing
/// connects to Redis
/// </summary>
public class reply_stream_survives_a_second_initialization_6884
{
    private static IHost buildHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Identity6884";
            opts.Durability.Mode = DurabilityMode.Balanced;
            opts.UseRedisTransport("localhost:6379");
        });

        return builder.Build();
    }

    [Fact]
    public async Task a_second_pass_keeps_the_reply_stream_endpoint()
    {
        using var host = buildHost();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<RedisTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        var reply = transport.ReplyStream.ShouldNotBeNull();
        reply.Compile(runtime);

        // The second pass, as the runtime's start up makes after resource setup
        await transport.InitializeEndpointsAsync(runtime);

        transport.ReplyStream.ShouldBeSameAs(reply);
        transport.Endpoints().OfType<RedisStreamEndpoint>().Single(x => x.IsUsedForReplies).ShouldBeSameAs(reply);
    }

    [Fact]
    public async Task the_reply_stream_from_the_first_pass_is_kept_when_the_node_number_changes()
    {
        using var host = buildHost();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<RedisTransport>();

        runtime.Options.Durability.AssignedNodeNumber = 101;
        await transport.InitializeEndpointsAsync(runtime);
        var reply = transport.ReplyStream.ShouldNotBeNull();
        reply.StreamKey.ShouldBe("wolverine.response.identity6884.101");
        reply.Compile(runtime);

        // The node number changes before the second pass, as it can between resource setup and start up
        runtime.Options.Durability.AssignedNodeNumber = 202;
        await transport.InitializeEndpointsAsync(runtime);

        transport.ReplyStream.ShouldBeSameAs(reply);
        reply.StreamKey.ShouldBe("wolverine.response.identity6884.101");
        transport.Endpoints().OfType<RedisStreamEndpoint>().Single(x => x.IsUsedForReplies).ShouldBeSameAs(reply);
    }
}
