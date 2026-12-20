using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.AmazonSqs.Tests;

/// <summary>
/// GH-6795. With EnableSystemQueues(), the serverless modes created a per-process response queue on every cold
/// start that nobody consumed, left for the orphan clean-up, and stamped a reply-uri that pointed at it. As Rabbit MQ
/// (GH-5053) and MQTT (#6757) already did, the response queue is now skipped in those modes. No broker needed
/// </summary>
public class serverless_system_queues_6795
{
    private static IWolverineRuntime runtimeFor(WolverineOptions options)
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);
        runtime.Logger.Returns(NullLogger.Instance);
        return runtime;
    }

    [Theory]
    [InlineData(DurabilityMode.Serverless, false)]
    [InlineData(DurabilityMode.ServerlessWithOutbox, false)]
    [InlineData(DurabilityMode.Solo, true)]
    [InlineData(DurabilityMode.Balanced, true)]
    public async Task the_response_queue_is_only_built_outside_the_serverless_modes(DurabilityMode mode, bool expected)
    {
        var options = new WolverineOptions { ServiceName = "Serverless6795" };
        options.Durability.Mode = mode;
        options.UseAmazonSqsTransport().EnableSystemQueues();

        var transport = options.Transports.GetOrCreate<AmazonSqsTransport>();
        await transport.InitializeEndpointsAsync(runtimeFor(options));

        var responseQueues = transport.Queues
            .Where(x => x.Role == EndpointRole.System && x.IsUsedForReplies).ToArray();

        if (expected)
        {
            responseQueues.ShouldHaveSingleItem().QueueName.ShouldStartWith("wolverine-response-serverless6795-");
            transport.ReplyEndpoint().ShouldBeSameAs(responseQueues.Single());
        }
        else
        {
            responseQueues.ShouldBeEmpty();
            transport.SystemQueues.ShouldBeEmpty();
            transport.ReplyEndpoint().ShouldBeNull();
        }
    }
}
