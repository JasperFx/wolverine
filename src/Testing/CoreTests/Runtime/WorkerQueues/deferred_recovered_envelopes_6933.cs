using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.WorkerQueues;

/// <summary>
/// GH-6933. An envelope that came out of the message store (a scheduled retry, inbox recovery, a dead letter replay) has
/// no broker delivery. Deferring it forwarded to the transport, which has nothing to hand back, and left the inbox row
/// owned by this live node, where no recovery looks for it before InboxStaleTime.
/// </summary>
public class deferred_recovered_envelopes_6933
{
    private readonly MockWolverineRuntime theRuntime = new();
    private readonly IListener theTransport = Substitute.For<IListener>();
    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly IMessageInbox theInbox = Substitute.For<IMessageInbox>();
    private readonly Envelope theEnvelope;

    public deferred_recovered_envelopes_6933()
    {
        theStore.Inbox.Returns(theInbox);
        theTransport.Address.Returns(new Uri("stub://recovered"));
        theEnvelope = new Envelope(new object())
        {
            Destination = new Uri("stub://recovered"),
            Attempts = 2,
            Store = theStore
        };
    }

    [Fact]
    public async Task a_latched_native_ack_receiver_releases_the_inbox_row()
    {
        var endpoint = new NativeAckStubEndpoint("recovered", new StubTransport()) { Mode = EndpointMode.NativeAck };
        endpoint.Compile(theRuntime);
        var pipeline = Substitute.For<IHandlerPipeline>();
        using var receiver = new NativeAckReceiver(endpoint, theRuntime, pipeline);

        // What a pause does to the retries already promoted into the receiver's memory
        receiver.Latch();
        await receiver.ReceivedAsync(new RetryOnInlineChannelCallback(theTransport, theRuntime), theEnvelope);
        await receiver.DrainAsync();

        await assertReleasedAsync();
        await pipeline.DidNotReceiveWithAnyArgs().InvokeAsync(default!, default!);
    }

    [Fact]
    public async Task a_requeue_persists_the_attempts_before_the_row_is_released()
    {
        await new RetryOnInlineChannelCallback(theTransport, theRuntime).DeferAsync(theEnvelope);

        await assertReleasedAsync();
        Received.InOrder(() =>
        {
            theInbox.IncrementIncomingEnvelopeAttemptsAsync(theEnvelope);
            theStore.ReassignIncomingAsync(TransportConstants.AnyNode, Arg.Any<IReadOnlyList<Envelope>>());
        });
    }

    [Fact]
    public async Task a_parallel_listener_releases_the_row_too()
    {
        var parallel = new ParallelListener(new Uri("stub://recovered"), [theTransport]);

        await new RetryOnInlineChannelCallback(parallel, theRuntime).DeferAsync(theEnvelope);

        await assertReleasedAsync();
    }

    // Throwing out of a requeue sends the envelope to the pipeline's last resort, which marks the row handled
    [Fact]
    public async Task a_release_the_store_refuses_does_not_throw()
    {
        theStore.ReassignIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>())
            .Returns(Task.FromException(new InvalidOperationException("The database is down")));

        await Should.NotThrowAsync(() =>
            new RetryOnInlineChannelCallback(theTransport, theRuntime).DeferAsync(theEnvelope).AsTask());

        await theInbox.DidNotReceive().MarkIncomingEnvelopeAsHandledAsync(theEnvelope);
    }

    private async Task assertReleasedAsync()
    {
        await theStore.Received(1).ReassignIncomingAsync(TransportConstants.AnyNode,
            Arg.Is<IReadOnlyList<Envelope>>(x => x.Count == 1 && ReferenceEquals(x[0], theEnvelope)));

        // The transport knows nothing of this envelope
        await theTransport.DidNotReceive().DeferAsync(Arg.Any<Envelope>());
    }
}
