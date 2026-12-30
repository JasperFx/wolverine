using Bobcat;
using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.WorkerQueues;

/// <summary>
/// GH-6431, reported with a careful analysis by matelb. A drain that times out (GH-4797) holds the inbox rows of
/// everything the drained receiver had until the work still running finishes. That is right for an envelope still
/// executing, but an envelope merely waiting in the execution block has never started, nothing is running it, and the
/// latch means it never will run on that receiver. Its row sat Incoming and owned by the live node, where no recovery
/// looks, until the slowest running handler ended -- minutes, with long handlers.
///
/// <para>Also: every release a drain or a listener restart makes gave up after about a second of attempts, so a
/// release that hit a database still down left rows owned by the node until it stopped.</para>
///
/// <para>Time is virtual: the drain timeout and the release back-off run on a <see cref="FakeTimeProvider" />, and the
/// running handler finishes only when the test says so.</para>
/// </summary>
public class queued_rows_released_when_the_drain_times_out_6431 : IAsyncLifetime
{
    private readonly MockWolverineRuntime theRuntime = new();
    private readonly IHandlerPipeline thePipeline = Substitute.For<IHandlerPipeline>();
    private readonly StubEndpoint theEndpoint = new("gh6431", new StubTransport());
    private readonly FakeTimeProvider theClock = new();

    private readonly TaskCompletionSource _runningEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finishRunning = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<Guid, int> _invoked = new();
    private readonly ConcurrentBag<(Guid Id, int Owner)> _reassigned = new();
    private readonly List<DurableReceiver> _receivers = new();

    private Envelope theRunningEnvelope = null!;

    public queued_rows_released_when_the_drain_times_out_6431()
    {
        theRuntime.DurabilitySettings.Clock = theClock;
        theRuntime.DurabilitySettings.DrainTimeout = 30.Seconds();
        theEndpoint.MaxDegreeOfParallelism = 1;

        // Every invocation is counted. One envelope runs until released; the rest finish at once
        thePipeline.InvokeAsync(Arg.Any<Envelope>(), Arg.Any<IChannelCallback>())
            .Returns(call =>
            {
                var envelope = call.Arg<Envelope>();
                _invoked.AddOrUpdate(envelope.Id, 1, (_, count) => count + 1);
                if (!ReferenceEquals(envelope, theRunningEnvelope)) return Task.CompletedTask;

                _runningEntered.TrySetResult();
                return _finishRunning.Task;
            });

        recordReassignments(theRuntime.Storage);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _finishRunning.TrySetResult();

        // Ends any background release retry
        theRuntime.DurabilitySettings.Cancel();
        foreach (var receiver in _receivers) receiver.SafeDispose();
        return ValueTask.CompletedTask;
    }

    private void recordReassignments(IMessageStore store, Func<bool>? fails = null)
    {
        store.ReassignIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>())
            .Returns(call =>
            {
                if (fails != null && fails()) throw new TimeoutException("The database is down");

                foreach (var envelope in call.Arg<IReadOnlyList<Envelope>>())
                {
                    _reassigned.Add((envelope.Id, call.Arg<int>()));
                }

                return Task.CompletedTask;
            });

        // GH-7105. Handing back checks the owner, so it is a call of its own
        store.ReleaseClaimedIncomingAsync(theRuntime.DurabilitySettings.AssignedNodeNumber, Arg.Any<IReadOnlyList<Envelope>>())
            .Returns(call =>
            {
                if (fails != null && fails()) throw new TimeoutException("The database is down");

                foreach (var envelope in call.Arg<IReadOnlyList<Envelope>>())
                {
                    _reassigned.Add((envelope.Id, TransportConstants.AnyNode));
                }

                return Task.CompletedTask;
            });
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

    private async Task<DurableReceiver> aReceiverWithOneRunningAndQueued(params Envelope[] queued)
    {
        var receiver = buildReceiver();

        theRunningEnvelope = anEnvelopeWithARow();
        await receiver.EnqueueAsync(theRunningEnvelope);
        await _runningEntered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        // One execution slot, so these wait behind the running one
        foreach (var envelope in queued) await receiver.EnqueueAsync(envelope);
        receiver.WaitingToStartCount.ShouldBe(queued.Length);

        return receiver;
    }

    /// <summary>
    /// The listener pausing for inbox recovery: latch, then a drain that times out on the running handler
    /// </summary>
    private async Task drainTimesOutAsync(DurableReceiver receiver)
    {
        receiver.Latch();
        var drain = receiver.DrainAsync().AsTask();
        await advanceUntilAsync(() => drain.IsCompleted, "The drain never timed out");
        await drain;
    }

    /// <summary>
    /// Move the virtual clock on until <paramref name="condition" /> holds. A real deadline bounds the wait.
    /// </summary>
    private Task advanceUntilAsync(Func<bool> condition, string message) => advanceUntilAsync(condition, () => message);

    private async Task advanceUntilAsync(Func<bool> condition, Func<string> message)
    {
        var deadline = DateTimeOffset.UtcNow.Add(15.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            theClock.Advance(5.Seconds());
            await Task.Delay(20.Milliseconds());
        }

        if (!condition()) throw new TimeoutException(message());
    }

    private bool wasReleased(Envelope envelope) =>
        _reassigned.Any(x => x.Id == envelope.Id && x.Owner == TransportConstants.AnyNode);

    private bool theAddressWasReleased() => theRuntime.Storage.Inbox.ReceivedCalls()
        .Any(x => x.GetMethodInfo().Name == nameof(IMessageInbox.ReleaseIncomingAsync));

    [Fact]
    public async Task queued_envelopes_are_handed_back_by_id_while_the_running_one_stays_held()
    {
        var queued1 = anEnvelopeWithARow();
        var queued2 = anEnvelopeWithARow();
        var receiver = await aReceiverWithOneRunningAndQueued(queued1, queued2);

        await drainTimesOutAsync(receiver);

        // Promptly: while the running handler has not finished
        await advanceUntilAsync(() => wasReleased(queued1) && wasReleased(queued2),
            "The rows of the queued envelopes were held until the running handler finished");

        _finishRunning.Task.IsCompleted.ShouldBeFalse();

        // GH-4797 still holds for the one still executing
        wasReleased(theRunningEnvelope).ShouldBeFalse();
        theAddressWasReleased().ShouldBeFalse();

        // The handler finishes. The two released envelopes reach the execution function now, and must not run there
        _finishRunning.TrySetResult();
        await advanceUntilAsync(() => receiver.ExecutionFinished, "The drained receiver never finished");
        receiver.WaitingToStartCount.ShouldBe(0);

        (await SpecAssert.ContinuallyAsync(() => !_invoked.ContainsKey(queued1.Id) && !_invoked.ContainsKey(queued2.Id), 100.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("neither released envelope runs for 100.Milliseconds()");
        _invoked[theRunningEnvelope.Id].ShouldBe(1);

        // Each row handed back exactly once
        _reassigned.Count(x => x.Id == queued1.Id).ShouldBe(1);
        _reassigned.Count(x => x.Id == queued2.Id).ShouldBe(1);
        wasReleased(theRunningEnvelope).ShouldBeFalse();
    }

    [Fact]
    public async Task every_waiting_envelope_either_runs_here_or_is_handed_back_never_both()
    {
        // Four slots, one held by a handler that outlives the drain, the rest churning through short handlers when
        // the latch lands. Every envelope is claimed exactly once: run here, skipped by the latch, or released by
        // the drain's timeout.
        theEndpoint.MaxDegreeOfParallelism = 4;
        var receiver = buildReceiver();

        theRunningEnvelope = anEnvelopeWithARow();
        await receiver.EnqueueAsync(theRunningEnvelope);
        await _runningEntered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        var others = Enumerable.Range(0, 300).Select(_ => anEnvelopeWithARow()).ToArray();
        foreach (var envelope in others) await receiver.EnqueueAsync(envelope);

        await drainTimesOutAsync(receiver);

        // Everything that did not run is handed back while the long handler is still running
        await advanceUntilAsync(() => others.All(x => _invoked.ContainsKey(x.Id) || wasReleased(x)),
            "Envelopes that never ran here were held until the running handler finished");
        _finishRunning.Task.IsCompleted.ShouldBeFalse();

        _finishRunning.TrySetResult();
        await advanceUntilAsync(() => receiver.ExecutionFinished, "The drained receiver never finished");
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);

        foreach (var envelope in others)
        {
            var ran = _invoked.TryGetValue(envelope.Id, out var runs) ? runs : 0;
            var released = _reassigned.Count(x => x.Id == envelope.Id);

            ran.ShouldBeLessThanOrEqualTo(1);
            released.ShouldBeLessThanOrEqualTo(1);
            (ran + released).ShouldBe(1, $"Envelope {envelope.Id} ran {ran} time(s) and was released {released} time(s)");
        }

        wasReleased(theRunningEnvelope).ShouldBeFalse();
    }

    [Fact]
    public async Task a_release_by_id_that_hits_a_database_still_down_is_retried_until_it_lands()
    {
        var databaseDown = true;
        recordReassignments(theRuntime.Storage, () => Volatile.Read(ref databaseDown));

        var queued = anEnvelopeWithARow();
        var receiver = await aReceiverWithOneRunningAndQueued(queued);
        await drainTimesOutAsync(receiver);

        // Longer than the bounded attempts used to last before giving up for good
        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        theClock.Advance(1.Minutes());
        (await SpecAssert.ContinuallyAsync(() => !wasReleased(queued), 200.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("wasReleased(queued) stays false for 200.Milliseconds()");

        Volatile.Write(ref databaseDown, false);
        await advanceUntilAsync(() => wasReleased(queued), "The release was given up on while the database was down");

        _invoked.ContainsKey(queued.Id).ShouldBeFalse();
        wasReleased(theRunningEnvelope).ShouldBeFalse();
    }

    [Fact]
    public async Task a_deferred_release_by_id_that_hits_a_database_still_down_is_retried_until_it_lands()
    {
        // The address is busy with a rebuilt receiver, so the old receiver's deferred release goes by id
        var databaseDown = true;
        recordReassignments(theRuntime.Storage, () => Volatile.Read(ref databaseDown));

        var previous = await aReceiverWithOneRunningAndQueued();
        previous.Latch();

        // Skipped by the latch: abandoned, and handed back by the deferred release once the handler finishes
        var skipped = anEnvelopeWithARow();
        await previous.EnqueueAsync(skipped);
        await drainTimesOutAsync(previous);

        var rebuilt = buildReceiver();
        await rebuilt.EnqueueAsync(anEnvelopeWithARow());

        _finishRunning.TrySetResult();
        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        theClock.Advance(1.Minutes());
        (await SpecAssert.ContinuallyAsync(() => !wasReleased(skipped), 200.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("wasReleased(skipped) stays false for 200.Milliseconds()");

        Volatile.Write(ref databaseDown, false);
        await advanceUntilAsync(() => wasReleased(skipped),
            "The deferred release was given up on while the database was down");

        theAddressWasReleased().ShouldBeFalse();
    }

    [Fact]
    public async Task a_blanket_release_that_hits_a_database_still_down_holds_the_address_until_it_lands()
    {
        var databaseDown = true;
        var landed = 0;
        theRuntime.Storage.Inbox.ReleaseIncomingAsync(Arg.Any<int>(), Arg.Any<Uri>())
            .Returns(_ =>
            {
                if (Volatile.Read(ref databaseDown)) throw new TimeoutException("The database is down");
                Interlocked.Increment(ref landed);
                return Task.CompletedTask;
            });

        // Nothing running, so the drain completes and makes the blanket release of the address itself
        var previous = buildReceiver();
        previous.Latch();
        await previous.DrainAsync();
        Volatile.Read(ref landed).ShouldBe(0);

        // A receiver starting at the address meanwhile must not claim anything under the release still to come
        var next = buildReceiver();
        var activation = next.ActivateAsync();
        (await SpecAssert.ContinuallyAsync(() => !activation.IsCompleted, 200.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue(
            "A receiver activated at the address before the release it waits for had landed");

        Volatile.Write(ref databaseDown, false);
        await advanceUntilAsync(() => Volatile.Read(ref landed) > 0,
            "The blanket release was given up on while the database was down");

        await activation.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_rebuilt_receivers_sweep_that_hits_a_database_still_down_is_retried_until_it_lands()
    {
        thePipeline.InvokeAsync(Arg.Any<Envelope>(), Arg.Any<IChannelCallback>()).Returns(Task.CompletedTask);

        var previous = buildReceiver();
        previous.Latch();
        await previous.DrainAsync();

        var databaseDown = true;
        var landed = 0;
        theRuntime.Storage.Inbox.ReleaseIncomingAsync(Arg.Any<int>(), Arg.Any<Uri>())
            .Returns(_ =>
            {
                if (Volatile.Read(ref databaseDown)) throw new TimeoutException("The database is down");
                Interlocked.Increment(ref landed);
                return Task.CompletedTask;
            });

        // The listener restarting at the same address
        var rebuilt = buildReceiver();
        var clear = rebuilt.ClearInFlightIncomingAsync();

        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        theClock.Advance(1.Minutes());
        (await SpecAssert.ContinuallyAsync("Volatile.Read(ref landed)", () => Volatile.Read(ref landed), 0, 200.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Volatile.Read(ref landed) stays 0 for 200.Milliseconds()");

        Volatile.Write(ref databaseDown, false);
        await advanceUntilAsync(() => clear.IsCompleted && Volatile.Read(ref landed) > 0,
            "The restarted listener's sweep was given up on while the database was down");
    }

    /// <summary>
    /// The guard on the back-off above: a restart that sweeps the address itself takes over from an earlier drain's
    /// release still waiting to retry, rather than waiting out its back-off before the new receiver can start
    /// </summary>
    [Fact]
    public async Task a_restart_whose_sweep_lands_does_not_wait_for_an_earlier_release_still_backing_off()
    {
        var databaseDown = true;
        theRuntime.Storage.Inbox.ReleaseIncomingAsync(Arg.Any<int>(), Arg.Any<Uri>())
            .Returns(_ => Volatile.Read(ref databaseDown)
                ? throw new TimeoutException("The database is down")
                : Task.CompletedTask);

        var previous = buildReceiver();
        previous.Latch();
        await previous.DrainAsync();

        // The database is back; the virtual clock does not move, so the earlier release never retries by itself
        Volatile.Write(ref databaseDown, false);

        var rebuilt = buildReceiver();
        await rebuilt.ClearInFlightIncomingAsync().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        await rebuilt.ActivateAsync().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_first_receiver_at_an_address_still_gives_up_on_its_sweep_rather_than_hold_up_startup()
    {
        theRuntime.Storage.Inbox.ReleaseIncomingAsync(Arg.Any<int>(), Arg.Any<Uri>())
            .Returns(_ => throw new TimeoutException("The database is down"));

        var receiver = buildReceiver();
        await receiver.ClearInFlightIncomingAsync().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
    }
}
