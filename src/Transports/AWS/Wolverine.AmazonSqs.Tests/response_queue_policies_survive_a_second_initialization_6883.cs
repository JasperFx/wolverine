using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.AmazonSqs.Tests;

/// <summary>
/// GH-6883. The transport's endpoints are initialized twice when resource setup runs before the host starts, but
/// Endpoint.Compile() applies the endpoint policies only once. tryBuildSystemEndpoints assigned the response
/// queue's defaults on every pass, so the second pass undid a policy that made the response queue Inline. The host
/// is built but never started, so nothing connects to SQS
/// </summary>
public class response_queue_policies_survive_a_second_initialization_6883
{
    [Fact]
    public async Task a_policy_on_the_response_queue_survives_a_second_initialization()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Policies6883";
            opts.UseAmazonSqsTransport().EnableSystemQueues();
            opts.Policies.Add(new InlineSqsResponses6883());
        });

        using var host = builder.Build();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<AmazonSqsTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        var replies = transport.Queues.Single(x => x.EndpointName == AmazonSqsTransport.ResponseEndpointName);
        replies.Compile(runtime);
        replies.Mode.ShouldBe(EndpointMode.Inline);

        // The second pass, as the runtime's start up makes after resource setup
        await transport.InitializeEndpointsAsync(runtime);
        replies.Compile(runtime);

        transport.Queues.Single(x => x.EndpointName == AmazonSqsTransport.ResponseEndpointName)
            .ShouldBeSameAs(replies);
        replies.Mode.ShouldBe(EndpointMode.Inline);
        replies.MaxNumberOfMessages.ShouldBe(7);
        replies.Configuration.Attributes!["MessageRetentionPeriod"].ShouldBe("600");
        replies.IsListener.ShouldBeTrue();
        replies.IsUsedForReplies.ShouldBeTrue();
        replies.Role.ShouldBe(EndpointRole.System);

        transport.SystemQueues.Count(x => ReferenceEquals(x, replies)).ShouldBe(1);
    }

    [Fact]
    public async Task the_response_queue_still_gets_its_defaults_without_a_policy()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Defaults6883";
            opts.UseAmazonSqsTransport().EnableSystemQueues();
        });

        using var host = builder.Build();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<AmazonSqsTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        await transport.InitializeEndpointsAsync(runtime);

        var replies = transport.Queues.Single(x => x.EndpointName == AmazonSqsTransport.ResponseEndpointName);
        replies.Compile(runtime);
        replies.Mode.ShouldBe(EndpointMode.BufferedInMemory);
        replies.DeadLetterQueueName.ShouldBeNull();
        replies.Configuration.Attributes!["MessageRetentionPeriod"].ShouldBe("300");
    }
}

public class InlineSqsResponses6883 : IEndpointPolicy
{
    public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
    {
        if (endpoint is AmazonSqsQueue { EndpointName: AmazonSqsTransport.ResponseEndpointName } replies)
        {
            replies.Mode = EndpointMode.Inline;
            replies.MaxNumberOfMessages = 7;
            replies.Configuration.Attributes!["MessageRetentionPeriod"] = "600";
        }
    }
}
