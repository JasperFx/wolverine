using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.AmazonSqs.Tests;

/// <summary>
/// GH-6884. The transport's endpoints are initialized twice when resource setup runs before the host starts
/// (WolverineSystemPart.FindResources(), then InitializeAsync at start up), and AssignedNodeNumber can change in
/// between. The response queue's name was recomputed on every pass, so the second pass built a second response queue
/// next to the one setup provisioned (#5202 on SQS). The host is built but never started, so nothing connects to SQS
/// </summary>
public class response_queue_identity_survives_a_second_initialization_6884
{
    [Fact]
    public async Task the_response_queue_from_the_first_pass_is_kept()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Identity6884";
            opts.Durability.Mode = DurabilityMode.Balanced;
            opts.UseAmazonSqsTransport().EnableSystemQueues();
        });

        using var host = builder.Build();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<AmazonSqsTransport>();

        runtime.Options.Durability.AssignedNodeNumber = 101;
        await transport.InitializeEndpointsAsync(runtime);
        var replies = transport.Queues.Single(x => x.EndpointName == AmazonSqsTransport.ResponseEndpointName);
        replies.QueueName.ShouldEndWith("101");
        replies.Compile(runtime);

        // The node number changes before the second pass, as it can between resource setup and start up
        runtime.Options.Durability.AssignedNodeNumber = 202;
        await transport.InitializeEndpointsAsync(runtime);
        replies.Compile(runtime);

        transport.Queues.Single(x => x.EndpointName == AmazonSqsTransport.ResponseEndpointName)
            .ShouldBeSameAs(replies);
        transport.Queues.ShouldNotContain(x => x.QueueName.EndsWith("202"));
        replies.QueueName.ShouldEndWith("101");
        replies.IsListener.ShouldBeTrue();
        replies.IsUsedForReplies.ShouldBeTrue();
        transport.SystemQueues.Single(x => x.IsUsedForReplies).ShouldBeSameAs(replies);
    }

    [Fact]
    public async Task the_first_pass_uses_the_node_number_assigned_by_then()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Identity6884";
            opts.Durability.Mode = DurabilityMode.Balanced;
            opts.UseAmazonSqsTransport().EnableSystemQueues();
        });

        using var host = builder.Build();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<AmazonSqsTransport>();

        runtime.Options.Durability.AssignedNodeNumber = 320;
        await transport.InitializeEndpointsAsync(runtime);

        transport.Queues.Single(x => x.EndpointName == AmazonSqsTransport.ResponseEndpointName)
            .QueueName.ShouldEndWith("320");
    }
}
