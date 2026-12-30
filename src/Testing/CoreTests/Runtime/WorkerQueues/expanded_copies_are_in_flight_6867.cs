using CoreTests.Persistence.Durability;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.WorkerQueues;

/// <summary>
/// GH-6867. A partitioned slot expands a message with several handler types into one copy per handler type
/// (GH-5695) and runs those copies inside the original envelope's execution. They are not entries in the
/// receiver's execution map, and InboxCustody holds them only when the InboxStaleTime heartbeat is on. #6805
/// skipped a recovered inbox row only when the receiver was still working on that id, so a copy whose row the
/// orphan sweep released could be queued again and run twice.
/// </summary>
public class expanded_copies_are_in_flight_6867 : IAsyncLifetime
{
    private readonly MockWolverineRuntime theRuntime = new();
    private readonly IHandlerPipeline thePipeline = Substitute.For<IHandlerPipeline>();
    private readonly StubEndpoint theEndpoint = new("gh6867", new StubTransport());
    private readonly List<DurableReceiver> _receivers = new();

    public expanded_copies_are_in_flight_6867()
    {
        theEndpoint.MaxDegreeOfParallelism = 1;
        thePipeline.InvokeAsync(Arg.Any<Envelope>(), Arg.Any<IChannelCallback>()).Returns(Task.CompletedTask);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        theRuntime.DurabilitySettings.Cancel();
        foreach (var receiver in _receivers) receiver.SafeDispose();
        return ValueTask.CompletedTask;
    }

    private DurableReceiver buildReceiver()
    {
        var receiver = new DurableReceiver(theEndpoint, theRuntime, thePipeline);
        _receivers.Add(receiver);
        return receiver;
    }

    private Envelope anEnvelope()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = theEndpoint.Uri;
        return envelope;
    }

    private static Envelope rowOf(Envelope envelope)
    {
        var row = ObjectMother.Envelope();
        row.Id = envelope.Id;
        row.Destination = envelope.Destination;
        return row;
    }

    private HashSet<Guid> inFlight(params Envelope[] envelopes)
    {
        return InFlightEnvelopes.Find(theRuntime, theEndpoint.Uri, envelopes.Select(rowOf).ToArray()) ?? [];
    }

    private void inboxWritesSucceed()
    {
        theRuntime.Storage.Inbox.StoreIncomingAsync(Arg.Any<IReadOnlyList<Envelope>>()).Returns(Task.CompletedTask);
        theRuntime.Storage.Inbox.MarkIncomingEnvelopeAsHandledAsync(Arg.Any<Envelope>()).Returns(Task.CompletedTask);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task expanded_copies_are_in_flight_until_the_original_execution_leaves_them(bool inboxHeartbeat)
    {
        if (inboxHeartbeat)
        {
            theRuntime.Storage.Inbox.Returns(Substitute.For<IMessageInbox, IMessageInboxHeartbeat>());
            theRuntime.DurabilitySettings.InboxStaleTime = 5.Minutes();
        }

        inboxWritesSucceed();

        var receiver = buildReceiver();
        receiver.HasInboxHeartbeat.ShouldBe(inboxHeartbeat);

        var original = anEnvelope();
        original.WasPersistedInInbox = true;

        var first = anEnvelope();
        var second = anEnvelope();
        var written = await receiver.StoreExpandedCopiesAsync(original, [first, second]);
        written.Select(x => x.Id).ShouldBe([first.Id, second.Id], ignoreOrder: true);

        // Neither copy was posted to the execution block. They run inside the original's execution.
        var stranger = anEnvelope();
        inFlight(first, second, original, stranger).ShouldBe([first.Id, second.Id], ignoreOrder: true);

        receiver.LeaveExpandedCopy(first);
        inFlight(first, second).ShouldBe([second.Id]);

        receiver.LeaveExpandedCopy(second);
        inFlight(first, second).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_copy_handed_back_before_it_runs_is_not_in_flight()
    {
        inboxWritesSucceed();
        var receiver = buildReceiver();

        var original = anEnvelope();
        var copy = anEnvelope();
        await receiver.StoreExpandedCopiesAsync(original, [copy]);

        inFlight(copy).ShouldBe([copy.Id]);

        // The host is stopping: the row is handed back, and the finally still leaves the copy
        receiver.AbandonExpandedCopy(copy);
        receiver.LeaveExpandedCopy(copy);

        inFlight(copy).ShouldBeEmpty();
    }

    [Fact]
    public async Task inbox_recovery_claims_but_does_not_queue_a_copy_the_original_execution_is_still_running()
    {
        inboxWritesSucceed();
        var receiver = buildReceiver();

        var original = anEnvelope();
        var copy = anEnvelope();
        await receiver.StoreExpandedCopiesAsync(original, [copy]);

        var orphan = anEnvelope();
        IReadOnlyList<Envelope> page = [rowOf(copy), rowOf(orphan)];

        var store = Substitute.For<IMessageStore>();
        var loaded = false;
        store.LoadPageOfGloballyOwnedIncomingAsync(theEndpoint.Uri, Arg.Any<int>()).Returns(_ =>
        {
            if (loaded) return (IReadOnlyList<Envelope>)[];
            loaded = true;
            return page;
        });

        var claimed = new List<Envelope>();
        store.TryClaimIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>()).Returns(call =>
        {
            var candidates = call.ArgAt<IReadOnlyList<Envelope>>(1);
            claimed.AddRange(candidates);
            return candidates;
        });

        var listener = new recover_incoming_drains_the_inbox_6779.FakeListener(new BufferingLimits(100, 50),
            theEndpoint) { HandlesEverythingAtOnce = true };

        var settings = new DurabilitySettings { RecoveryBatchSize = 10, ScheduledJobPollingTime = 300.Milliseconds() };

        await DestinationRecovery.RecoverIncomingAsync(store, theEndpoint.Uri, listener, 2,
            settings.InboxRecoveryMaxPagesPerPass,
            remaining => RecoverIncomingMessagesCommand.PageSizeFor(listener, remaining, settings), settings,
            NullLogger.Instance, null, TestContext.Current.CancellationToken, theRuntime);

        // The copy's row is owned here again, as it was before the sweep, and is not queued a second time
        claimed.Select(x => x.Id).ShouldBe([copy.Id, orphan.Id], ignoreOrder: true);
        listener.Received.Select(x => x.Id).ShouldBe([orphan.Id]);

        await store.DidNotReceive().ReassignIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>());
        await store.DidNotReceive().ReleaseClaimedIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>());

        receiver.LeaveExpandedCopy(copy);
    }
}
