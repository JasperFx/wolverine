using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Tcp;
using Xunit;

namespace CoreTests.Bugs;

/// <summary>
/// GH-6014. Outgoing recovery builds the destination's endpoint durable when the recovery is the first thing to build
/// it, and a recovered row handed to a sending agent that is not durable is deleted rather than left to be recovered
/// and sent again forever
/// </summary>
public class Bug_6014_recovered_outgoing_through_a_non_durable_agent : IAsyncLifetime
{
    private static readonly Uri ConfiguredBuffered = "tcp://localhost:2614".ToUri();
    private static readonly Uri NeverConfigured = "tcp://localhost:2615".ToUri();

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<Bug6014Message>().ToPort(2614).BufferedInMemory();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public void an_endpoint_first_built_by_recovery_is_durable()
    {
        DestinationRecovery.SendingAgentForRecovery(_host.GetRuntime(), NeverConfigured)
            .IsDurable.ShouldBeTrue();
    }

    [Fact]
    public void an_endpoint_the_application_configured_keeps_its_mode()
    {
        DestinationRecovery.SendingAgentForRecovery(_host.GetRuntime(), ConfiguredBuffered)
            .IsDurable.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task a_row_handed_to_a_non_durable_agent_is_deleted(bool agentIsDurable, int expectedDeletes)
    {
        var runtime = _host.GetRuntime();

        var recovered = new Envelope(new Bug6014Message())
        {
            Destination = ConfiguredBuffered,
            Serializer = runtime.Options.DefaultSerializer,
            ContentType = runtime.Options.DefaultSerializer!.ContentType
        };

        var agent = Substitute.For<ISendingAgent>();
        agent.Destination.Returns(ConfiguredBuffered);
        agent.Latched.Returns(false);
        agent.IsDurable.Returns(agentIsDurable);
        agent.Endpoint.Returns(runtime.Endpoints.GetOrBuildSendingAgent(ConfiguredBuffered).Endpoint);

        var store = Substitute.For<IMessageStore>();
        var outbox = Substitute.For<IMessageOutbox>();
        store.Outbox.Returns(outbox);
        outbox.LoadOutgoingAsync(ConfiguredBuffered).Returns(new List<Envelope> { recovered });
        outbox.DiscardAndReassignOutgoingAsync(Arg.Any<Envelope[]>(), Arg.Any<Envelope[]>(), Arg.Any<int>())
            .Returns(Task.CompletedTask);

        await DestinationRecovery.RecoverOutgoingAsync(store, agent, 1, NullLogger.Instance, null,
            CancellationToken.None);

        await agent.Received(1).EnqueueOutgoingAsync(recovered);
        await outbox.Received(expectedDeletes).DeleteOutgoingAsync(recovered);
    }
}

public record Bug6014Message;
