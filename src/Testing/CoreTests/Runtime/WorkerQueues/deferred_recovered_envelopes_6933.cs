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

    // PauseAsync and an error policy's pause may come from inside a handler, so their drain does not wait for the lanes
    [Fact]
    public async Task a_drain_that_cannot_wait_releases_what_is_queued_behind_a_busy_lane()
    {
        var endpoint = new NativeAckStubEndpoint("recovered", new StubTransport())
        {
            Mode = EndpointMode.NativeAck, MaxDegreeOfParallelism = 1
        };
        endpoint.Compile(theRuntime);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = Substitute.For<IHandlerPipeline>();
        pipeline.InvokeAsync(Arg.Any<Envelope>(), Arg.Any<IChannelCallback>()).Returns(_ =>
        {
            entered.TrySetResult();
            return gate.Task;
        });
        theStore.ReleaseClaimedIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>()).Returns(_ =>
        {
            released.TrySetResult();
            return Task.CompletedTask;
        });

        using var receiver = new NativeAckReceiver(endpoint, theRuntime, pipeline);
        var running = new Envelope(new object()) { Destination = theEnvelope.Destination };
        var delivered = new Envelope(new object()) { Destination = theEnvelope.Destination };
        var broker = new RecordingListener();

        await receiver.ReceivedAsync(broker, running);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await receiver.ReceivedAsync(broker, delivered);
        await receiver.ReceivedAsync(new RetryOnInlineChannelCallback(theTransport, theRuntime), theEnvelope);

        await receiver.DrainAsync();
        gate.SetResult();
        await released.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        await assertReleasedAsync();
        await pipeline.Received(1).InvokeAsync(Arg.Any<Envelope>(), Arg.Any<IChannelCallback>());

        // Still the broker's, which redelivers it when the listener closes
        broker.Deferred.ShouldBeEmpty();
        broker.Completed.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_requeue_persists_the_attempts_before_the_row_is_released()
    {
        await new RetryOnInlineChannelCallback(theTransport, theRuntime).DeferAsync(theEnvelope);

        await assertReleasedAsync();
        Received.InOrder(() =>
        {
            _ = theInbox.IncrementIncomingEnvelopeAttemptsAsync(theEnvelope);
            _ = theStore.ReleaseClaimedIncomingAsync(theRuntime.DurabilitySettings.AssignedNodeNumber,
                Arg.Any<IReadOnlyList<Envelope>>());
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
        theStore.ReleaseClaimedIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>())
            .Returns(Task.FromException(new InvalidOperationException("The database is down")));

        await Should.NotThrowAsync(() =>
            new RetryOnInlineChannelCallback(theTransport, theRuntime).DeferAsync(theEnvelope).AsTask());

        await theInbox.DidNotReceive().MarkIncomingEnvelopeAsHandledAsync(theEnvelope);
    }

    private async Task assertReleasedAsync()
    {
        // GH-7151. Only if this node still owns it: after a long outage another node may have claimed it
        await theStore.Received(1).ReleaseClaimedIncomingAsync(theRuntime.DurabilitySettings.AssignedNodeNumber,
            Arg.Is<IReadOnlyList<Envelope>>(x => x.Count == 1 && ReferenceEquals(x[0], theEnvelope)));
        await theStore.DidNotReceive().ReassignIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>());

        // The transport knows nothing of this envelope
        await theTransport.DidNotReceive().DeferAsync(Arg.Any<Envelope>());
    }
}
