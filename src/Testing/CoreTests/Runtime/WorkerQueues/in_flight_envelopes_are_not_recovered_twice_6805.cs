using System.Collections.Concurrent;
using Bobcat;
using CoreTests.Persistence.Durability;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
/// GH-6805. A node the cluster has taken for dead while it keeps running (a long GC pause, a frozen VM) has its
/// still-Incoming inbox rows handed back to any node by the orphan sweep. Inbox recovery on that same node used to
/// claim them and queue each message a second time while the first copy was still queued or running there, so every
/// one was handled twice. Recovery now asks the node's own receivers which of those envelopes they are still working
/// on, claims those rows back, and leaves them to the copy already in memory.
/// </summary>
public class in_flight_envelopes_are_not_recovered_twice_6805 : IAsyncLifetime
{
    private readonly MockWolverineRuntime theRuntime = new();
    private readonly IHandlerPipeline thePipeline = Substitute.For<IHandlerPipeline>();
    private readonly StubEndpoint theEndpoint = new("gh6805", new StubTransport());

    // Each envelope's behaviour in the pipeline, keyed by id: run once per invocation
    private readonly ConcurrentDictionary<Guid, Func<Envelope, IChannelCallback, int, Task>> _behaviours = new();
    private readonly ConcurrentDictionary<Guid, int> _invoked = new();
    private readonly List<DurableReceiver> _receivers = new();

    public in_flight_envelopes_are_not_recovered_twice_6805()
    {
        theEndpoint.MaxDegreeOfParallelism = 1;

        thePipeline.InvokeAsync(Arg.Any<Envelope>(), Arg.Any<IChannelCallback>())
            .Returns(call =>
            {
                var envelope = call.Arg<Envelope>();
                var attempt = _invoked.AddOrUpdate(envelope.Id, 1, (_, count) => count + 1);
                return _behaviours.TryGetValue(envelope.Id, out var behaviour)
                    ? behaviour(envelope, call.Arg<IChannelCallback>(), attempt)
                    : Task.CompletedTask;
            });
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

    private Envelope anEnvelopeWithARow()
    {
        var envelope = ObjectMother.Envelope();
        envelope.WasPersistedInInbox = true;
        envelope.Destination = theEndpoint.Uri;
        return envelope;
    }

    /// <summary>
    /// What inbox recovery would load for these envelopes: different instances, the same ids
    /// </summary>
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

    /// <summary>
    /// Blocks in the pipeline until the returned source is completed
    /// </summary>
    private TaskCompletionSource blockWhileRunning(Envelope envelope, TaskCompletionSource entered)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _behaviours[envelope.Id] = (_, _, _) =>
        {
            entered.TrySetResult();
            return release.Task;
        };

        return release;
    }

    private static async Task waitForAsync(Func<bool> condition, string message)
    {
        var deadline = DateTimeOffset.UtcNow.Add(10.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10.Milliseconds());
        }

        condition().ShouldBeTrue(message);
    }

    [Fact]
    public async Task queued_and_running_envelopes_are_in_flight_until_their_execution_ends()
    {
        var receiver = buildReceiver();

        var running = anEnvelopeWithARow();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = blockWhileRunning(running, entered);

        await receiver.EnqueueAsync(running);
        await entered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        // One execution slot, so these wait behind the running one
        var queued1 = anEnvelopeWithARow();
        var queued2 = anEnvelopeWithARow();
        await receiver.EnqueueAsync(queued1);
        await receiver.EnqueueAsync(queued2);

        var notHere = anEnvelopeWithARow();

        inFlight(running, queued1, queued2, notHere).ShouldBe([running.Id, queued1.Id, queued2.Id], ignoreOrder: true);

        release.SetResult();

        // Nothing is left behind once they have all run: every exit takes the envelope out again
        await waitForAsync(() => inFlight(running, queued1, queued2).Count == 0,
            "An envelope was still counted as in flight after its execution ended");
        receiver.WaitingToStartCount.ShouldBe(0);
    }

    [Fact]
    public async Task envelopes_at_another_address_are_not_in_flight_for_this_one()
    {
        var receiver = buildReceiver();

        var running = anEnvelopeWithARow();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = blockWhileRunning(running, entered);

        await receiver.EnqueueAsync(running);
        await entered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        (InFlightEnvelopes.Find(theRuntime, "stub://elsewhere".ToUri(), [rowOf(running)]) ?? []).ShouldBeEmpty();

        // Nor for another runtime: two hosts in one process, as the fence tests run them
        (InFlightEnvelopes.Find(new MockWolverineRuntime(), theEndpoint.Uri, [rowOf(running)]) ?? []).ShouldBeEmpty();

        release.SetResult();
    }

    [Fact]
    public async Task a_requeued_envelope_is_still_in_flight_while_it_waits_to_run_again()
    {
        var receiver = buildReceiver();

        // The first run of this one requeues it (a Requeue continuation goes through DeferAsync). It lands behind the
        // blocker, so it waits in the block after the run that requeued it has ended
        var requeued = anEnvelopeWithARow();
        var blocker = anEnvelopeWithARow();
        var blockerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = blockWhileRunning(blocker, blockerEntered);

        var firstRunEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _behaviours[requeued.Id] = async (envelope, channel, attempt) =>
        {
            if (attempt == 1)
            {
                await channel.DeferAsync(envelope);
                firstRunEnded.TrySetResult();
            }
        };

        await receiver.EnqueueAsync(requeued);
        await receiver.EnqueueAsync(blocker);

        await firstRunEnded.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        await blockerEntered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        // The run that requeued it has finished, and the requeue has not started
        _invoked[requeued.Id].ShouldBe(1);
        inFlight(requeued).ShouldContain(requeued.Id);

        releaseBlocker.SetResult();

        await waitForAsync(() => _invoked.GetValueOrDefault(requeued.Id) == 2, "The requeued envelope never ran again");
        await waitForAsync(() => inFlight(requeued, blocker).Count == 0,
            "An envelope was still counted as in flight after its execution ended");
    }

    [Fact]
    public async Task a_requeue_already_running_in_another_slot_stays_in_flight_when_the_run_that_posted_it_ends_6868()
    {
        // GH-6868. Two execution slots, so the requeued run can start while the run that requeued it is still ending.
        // The older run's end used to remove the newer run's entry, leaving it untracked for the rest of its run
        theEndpoint.MaxDegreeOfParallelism = 2;
        var receiver = buildReceiver();

        var envelope = anEnvelopeWithARow();
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _behaviours[envelope.Id] = async (e, channel, attempt) =>
        {
            if (attempt == 1)
            {
                // Requeued, and still running when the requeue starts
                await channel.DeferAsync(e);
                await finishFirst.Task;
            }
            else
            {
                secondEntered.TrySetResult();
                await finishSecond.Task;
            }
        };

        await receiver.EnqueueAsync(envelope);
        await secondEntered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        // The first run ends while the second is still running
        finishFirst.SetResult();
        (await SpecAssert.ContinuallyAsync(() => inFlight(envelope).Contains(envelope.Id), 250.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("inFlight(envelope) keeps envelope.Id for 250.Milliseconds()");

        receiver.StillRunning().ShouldContain(envelope);

        // And the second run's own end takes the entry away: nothing is left behind
        finishSecond.SetResult();
        await waitForAsync(() => receiver.ExecutionEntryCount == 0, "The execution map kept an entry after both runs ended");
        inFlight(envelope).ShouldBeEmpty();
    }

    [Fact]
    public async Task every_way_out_of_an_execution_stops_counting_the_envelope()
    {
        var receiver = buildReceiver();

        var completed = anEnvelopeWithARow();
        _behaviours[completed.Id] = (envelope, channel, _) => channel.CompleteAsync(envelope).AsTask();

        var deadLettered = anEnvelopeWithARow();
        _behaviours[deadLettered.Id] = (envelope, channel, _) =>
            ((ISupportDeadLetterQueue)channel).MoveToErrorsAsync(envelope, new DivideByZeroException());

        var scheduled = anEnvelopeWithARow();
        _behaviours[scheduled.Id] = (envelope, channel, _) =>
            ((ISupportNativeScheduling)channel).MoveToScheduledUntilAsync(envelope, DateTimeOffset.UtcNow.AddHours(1));

        var requeuedThenCompleted = anEnvelopeWithARow();
        _behaviours[requeuedThenCompleted.Id] = async (envelope, channel, attempt) =>
        {
            if (attempt == 1)
            {
                await channel.DeferAsync(envelope);
            }
            else
            {
                await channel.CompleteAsync(envelope);
            }
        };

        // An exception escaping the pipeline is requeued by the execution itself
        var threwThenCompleted = anEnvelopeWithARow();
        _behaviours[threwThenCompleted.Id] = (_, _, attempt) =>
            attempt == 1 ? throw new InvalidOperationException("boom") : Task.CompletedTask;

        Envelope[] all = [completed, deadLettered, scheduled, requeuedThenCompleted, threwThenCompleted];
        foreach (var envelope in all) await receiver.EnqueueAsync(envelope);

        await waitForAsync(() => _invoked.GetValueOrDefault(requeuedThenCompleted.Id) == 2 &&
                                 _invoked.GetValueOrDefault(threwThenCompleted.Id) == 2 &&
                                 _invoked.ContainsKey(completed.Id) && _invoked.ContainsKey(deadLettered.Id) &&
                                 _invoked.ContainsKey(scheduled.Id),
            "Not every envelope ran as expected");

        await waitForAsync(() => inFlight(all).Count == 0,
            $"Still counted as in flight: {string.Join(", ", inFlight(all))}");
        receiver.WaitingToStartCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    // GH-6869. With the InboxStaleTime heartbeat on, custody holds the queued envelope until its turn in the execution
    // block comes round, after the running handler. Reading custody as in flight left its released row claimed and
    // never queued
    [InlineData(true)]
    public async Task an_envelope_a_drain_handed_back_before_it_started_is_not_in_flight(bool inboxHeartbeat)
    {
        if (inboxHeartbeat)
        {
            theRuntime.Storage.Inbox.Returns(Substitute.For<IMessageInbox, IMessageInboxHeartbeat>());
            theRuntime.DurabilitySettings.InboxStaleTime = 5.Minutes();
        }

        var clock = new FakeTimeProvider();
        theRuntime.DurabilitySettings.Clock = clock;
        theRuntime.DurabilitySettings.DrainTimeout = 30.Seconds();
        theRuntime.Storage.ReassignIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>())
            .Returns(Task.CompletedTask);

        var receiver = buildReceiver();
        receiver.HasInboxHeartbeat.ShouldBe(inboxHeartbeat);

        var running = anEnvelopeWithARow();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = blockWhileRunning(running, entered);
        await receiver.EnqueueAsync(running);
        await entered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        var queued = anEnvelopeWithARow();
        await receiver.EnqueueAsync(queued);

        // GH-6431: a drain that times out on the running handler hands the queued envelope's row back by id, and it
        // never runs here. Its row is the cluster's again, so recovery here must be free to take it
        receiver.Latch();
        var drain = receiver.DrainAsync().AsTask();
        var deadline = DateTimeOffset.UtcNow.Add(15.Seconds());
        while (!drain.IsCompleted && DateTimeOffset.UtcNow < deadline)
        {
            clock.Advance(5.Seconds());
            await Task.Delay(20.Milliseconds(), TestContext.Current.CancellationToken);
        }

        await drain;

        inFlight(running, queued).ShouldBe([running.Id]);

        release.SetResult();
        await waitForAsync(() => receiver.ExecutionFinished, "The drained receiver never finished");

        // Nothing runs there any more
        inFlight(running, queued).ShouldBeEmpty();
    }

    [Fact]
    public void a_batch_member_is_in_flight_until_its_batch_is_finished_with_it()
    {
        // Batch members are tracked whether or not the InboxStaleTime heartbeat is on
        var custody = new InboxCustody(tracksEveryEnvelope: false);

        var member = anEnvelopeWithARow();
        member.InBatch = true;
        custody.HoldForBatch(member, DateTimeOffset.UtcNow);

        var candidates = new HashSet<Guid> { member.Id, Guid.NewGuid() };

        var found = new HashSet<Guid>();
        custody.CollectBatchMembers(candidates, found);
        found.ShouldBe([member.Id]);

        // The batch's terminal clears the flag on every member it settles
        member.InBatch = false;
        found.Clear();
        custody.CollectBatchMembers(candidates, found);
        found.ShouldBeEmpty();

        custody.Clear();
    }

    [Fact]
    public async Task inbox_recovery_claims_but_does_not_queue_again_what_is_still_in_flight_on_this_node()
    {
        var receiver = buildReceiver();

        var running = anEnvelopeWithARow();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = blockWhileRunning(running, entered);
        await receiver.EnqueueAsync(running);
        await entered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        var queued = anEnvelopeWithARow();
        await receiver.EnqueueAsync(queued);

        // The orphan sweep handed all three rows back to any node: two are still in memory here, one is not
        var orphan = anEnvelopeWithARow();
        IReadOnlyList<Envelope> page = [rowOf(running), rowOf(queued), rowOf(orphan)];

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

        await DestinationRecovery.RecoverIncomingAsync(store, theEndpoint.Uri, listener, 3,
            settings.InboxRecoveryMaxPagesPerPass,
            remaining => RecoverIncomingMessagesCommand.PageSizeFor(listener, remaining, settings), settings,
            NullLogger.Instance, null, TestContext.Current.CancellationToken, theRuntime);

        // All three are owned by this node again, as they were before the sweep
        claimed.Select(x => x.Id).ShouldBe([running.Id, queued.Id, orphan.Id], ignoreOrder: true);

        // Only the one not already here is queued
        listener.Received.Select(x => x.Id).ShouldBe([orphan.Id]);

        // Nothing is released back to any node either: the copies in memory finish them
        await store.DidNotReceive().ReassignIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>());
        await store.DidNotReceive().ReleaseClaimedIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>());

        release.SetResult();
    }

    [Fact]
    public async Task inbox_recovery_without_a_runtime_queues_everything_it_claims_as_before()
    {
        var receiver = buildReceiver();

        var running = anEnvelopeWithARow();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = blockWhileRunning(running, entered);
        await receiver.EnqueueAsync(running);
        await entered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        var store = Substitute.For<IMessageStore>();
        var loaded = false;
        store.LoadPageOfGloballyOwnedIncomingAsync(theEndpoint.Uri, Arg.Any<int>()).Returns(_ =>
        {
            if (loaded) return (IReadOnlyList<Envelope>)[];
            loaded = true;
            return [rowOf(running)];
        });
        store.TryClaimIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>())
            .Returns(call => call.ArgAt<IReadOnlyList<Envelope>>(1));

        var listener = new recover_incoming_drains_the_inbox_6779.FakeListener(new BufferingLimits(100, 50),
            theEndpoint) { HandlesEverythingAtOnce = true };
        var settings = new DurabilitySettings { RecoveryBatchSize = 10, ScheduledJobPollingTime = 300.Milliseconds() };

        await DestinationRecovery.RecoverIncomingAsync(store, theEndpoint.Uri, listener, 1,
            settings.InboxRecoveryMaxPagesPerPass,
            remaining => RecoverIncomingMessagesCommand.PageSizeFor(listener, remaining, settings), settings,
            NullLogger.Instance, null, TestContext.Current.CancellationToken);

        listener.Received.Select(x => x.Id).ShouldBe([running.Id]);

        release.SetResult();
    }
}
