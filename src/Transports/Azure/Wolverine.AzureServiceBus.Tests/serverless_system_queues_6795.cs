using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests;

/// <summary>
/// GH-6795. The serverless modes listen for nothing, but every cold start provisioned a per-process response queue
/// and a retry queue nobody consumed, and stamped a reply-uri that pointed at the response queue. As Rabbit MQ
/// (GH-5053) and MQTT (#6757) already did, the system queues are now skipped in those modes. No broker needed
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
    public async Task system_queues_are_only_built_outside_the_serverless_modes(DurabilityMode mode, bool expected)
    {
        var options = new WolverineOptions { ServiceName = "Serverless6795" };
        options.Durability.Mode = mode;
        options.UseAzureServiceBus("Endpoint=sb://fake.servicebus.windows.net/;SharedAccessKeyName=x;SharedAccessKey=y");

        var transport = options.Transports.GetOrCreate<AzureServiceBusTransport>();
        await transport.InitializeEndpointsAsync(runtimeFor(options));

        var systemQueues = transport.Queues.Where(x => x.Role == EndpointRole.System).ToArray();

        if (expected)
        {
            systemQueues.ShouldContain(x => x.QueueName.StartsWith("wolverine.response.Serverless6795."));
            systemQueues.ShouldContain(x => x.QueueName == "wolverine.retries.serverless6795");
            transport.ReplyEndpoint().ShouldNotBeNull().IsUsedForReplies.ShouldBeTrue();
        }
        else
        {
            systemQueues.ShouldBeEmpty();
            transport.ReplyEndpoint().ShouldBeNull();
        }
    }
}
