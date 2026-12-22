using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
/// GH-6863. A node that stalls long enough to be ejected, and then resumes, used to send the outgoing envelopes it held
/// in memory even though the ejection had released their outbox rows and another node may already have recovered and
/// sent them. When the node finds its row gone it now raises its outbox fence, and a durable sending agent drops every
/// envelope it was handed before the fence instead of sending it.
/// </summary>
public class outbox_fence_after_ejection_6863 : IAsyncDisposable
{
    private readonly DurabilitySettings theSettings = new();
    private readonly LocalQueue theEndpoint = new("outbox-fence-6863")
    {
        FailuresBeforeCircuitBreaks = 1,
        // The circuit watcher must never resume the agent on its own here; the test resumes it
        PingIntervalForCircuitResume = 1.Hours()
    };

    private readonly ISender theSender = Substitute.For<ISender>();
    private readonly List<Guid> theSent = [];
    private readonly DurableSendingAgent theAgent;
    private bool theBrokerIsDown;

    public outbox_fence_after_ejection_6863()
    {
        theSender.Destination.Returns(theEndpoint.Uri);
        theSender.SendAsync(Arg.Any<Envelope>()).Returns(call =>
        {
            if (theBrokerIsDown) throw new InvalidOperationException("The broker is down");

            lock (theSent) theSent.Add(call.Arg<Envelope>().Id);
            return ValueTask.CompletedTask;
        });

        theAgent = new DurableSendingAgent(theSender, theSettings, NullLogger.Instance,
            Substitute.For<IMessageTracker>(), Substitute.For<IMessageOutbox>(), theEndpoint);
    }

    public async ValueTask DisposeAsync()
    {
        theSettings.Cancel();
        await theAgent.DisposeAsync();
    }

    private Envelope outgoing()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = theEndpoint.Uri;
        envelope.Status = EnvelopeStatus.Outgoing;
        envelope.DeliverBy = null;
        return envelope;
    }

    // The node holds an envelope in memory: the first send failed, so the agent latched and kept it for retry
    private async Task<Envelope> anEnvelopeHeldForRetryAsync()
    {
        theBrokerIsDown = true;

        var held = outgoing();
        await theAgent.EnqueueOutgoingAsync(held);

        theAgent.IsHeldForRetry(held.Id).ShouldBeTrue();
        theBrokerIsDown = false;

        return held;
    }

    [Fact]
    public async Task without_an_ejection_the_held_envelope_is_sent_when_the_agent_resumes()
    {
        var held = await anEnvelopeHeldForRetryAsync();

        await theAgent.ResumeSendingAsync();

        theSent.ShouldBe([held.Id]);
    }

    [Fact]
    public async Task an_envelope_held_across_an_ejection_is_not_sent_when_the_agent_resumes()
    {
        var held = await anEnvelopeHeldForRetryAsync();

        // The node finds it was ejected while it was paused
        Interlocked.Increment(ref theSettings.OutboxFence);

        await theAgent.ResumeSendingAsync();

        theSent.ShouldNotContain(held.Id);
        theAgent.IsHeldForRetry(held.Id).ShouldBeFalse();
    }

    [Fact]
    public async Task an_envelope_handed_over_after_the_fence_is_sent()
    {
        Interlocked.Increment(ref theSettings.OutboxFence);

        var fresh = outgoing();
        await theAgent.EnqueueOutgoingAsync(fresh);

        theSent.ShouldBe([fresh.Id]);
    }

    [Fact]
    public async Task an_envelope_stored_and_forwarded_after_the_fence_is_sent()
    {
        Interlocked.Increment(ref theSettings.OutboxFence);

        var fresh = outgoing();
        await theAgent.StoreAndForwardAsync(fresh);

        theSent.ShouldBe([fresh.Id]);
    }

    [Fact]
    public async Task the_node_raises_its_outbox_fence_when_it_finds_its_row_gone()
    {
        var options = new WolverineOptions { ApplicationAssembly = GetType().Assembly };
        options.Transports.NodeControlEndpoint =
            new CoreTests.Transports.FakeEndpoint("fake://self".ToUri(), EndpointRole.System);
        options.Durability.DurabilityAgentEnabled = false;

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        var persistence = Substitute.For<INodeAgentPersistence>();
        var controller = new NodeAgentController(runtime, persistence, Array.Empty<IAgentFamily>(),
            NullLogger<NodeAgentController>.Instance, CancellationToken.None);

        // Its row is there: nothing happens
        persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(true);
        await controller.WriteHeartbeatAsync();
        options.Durability.OutboxFence.ShouldBe(0);

        // A peer ejected it while it was paused
        persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(false);
        await controller.WriteHeartbeatAsync();

        options.Durability.OutboxFence.ShouldBe(1);

        // ...and it still rejoins as before
        await persistence.Received(1).ReregisterNodeAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>());
    }
}
