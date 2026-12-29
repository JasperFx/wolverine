using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Runtime;
using Wolverine.Runtime.Batching;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.WorkerQueues;

/// <summary>
/// jasperfx#1544 (JasperFx 3.39) turned <c>RetryBlock.RetryWhileDraining</c> on by default: an item that fails while
/// the block is drained gets the attempts it has left, in place, and <c>DrainAsync</c> waits for them. Wolverine's
/// "keep trying until the store comes back or the host shuts down" blocks have <see cref="int.MaxValue" /> attempts
/// (GH-4664, GH-5105, F12, F3/B2), so with that default a drain during a store outage would wait out the whole outage,
/// and the drain is what releases this node's ownership of the rows. Those blocks opt out, so a drain gives the item
/// up as it did before JasperFx 3.39.
/// </summary>
public class draining_does_not_wait_out_an_outage_jasperfx_1544
{
    private readonly MockWolverineRuntime theRuntime = new();
    private int _attempts;

    private static readonly TimeSpan DrainBudget = 15.Seconds();

    [Fact]
    public async Task a_durable_receiver_drains_while_marking_handled_keeps_failing()
    {
        theRuntime.Storage.Inbox.MarkIncomingEnvelopeAsHandledAsync(Arg.Any<Envelope>()).Returns(_ =>
        {
            Interlocked.Increment(ref _attempts);
            return Task.FromException(new TimeoutException("the message store is unreachable"));
        });

        var receiver = new DurableReceiver(new StubEndpoint("one", new StubTransport()), theRuntime,
            Substitute.For<IHandlerPipeline>());

        try
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = theRuntime.DurabilitySettings.AssignedNodeNumber;

            await receiver.CompleteAsync(envelope);

            // Past the short pauses, into the unbounded ramp (1s, 2s, 5s, 10s, 30s ...)
            await waitForAttemptsAsync(4);

            // With RetryWhileDraining on, the drain would keep retrying in place for as long as the store is down
            await receiver.DrainAsync().AsTask().WaitAsync(DrainBudget, TestContext.Current.CancellationToken);

            await theAttemptsHaveStoppedAsync();
        }
        finally
        {
            receiver.SafeDispose();
        }
    }

    [Fact]
    public async Task batch_member_inbox_drains_while_marking_members_handled_keeps_failing()
    {
        theRuntime.Storage.Inbox.MarkIncomingEnvelopeAsHandledAsync(Arg.Any<IReadOnlyList<Envelope>>()).Returns(_ =>
        {
            Interlocked.Increment(ref _attempts);
            return Task.FromException(new TimeoutException("the message store is unreachable"));
        });

        using var inbox = new BatchMemberInbox(theRuntime, NullLogger.Instance, CancellationToken.None);

        var member = ObjectMother.Envelope();
        member.WasPersistedInInbox = true;
        member.Status = EnvelopeStatus.Incoming;

        var batch = ObjectMother.Envelope();
        batch.Batch = [member];

        await inbox.MarkMembersAsHandledAsync(batch);

        await waitForAttemptsAsync(4);

        await inbox.DrainAsync().WaitAsync(DrainBudget, TestContext.Current.CancellationToken);

        await theAttemptsHaveStoppedAsync();
    }

    [Fact]
    public async Task batch_member_inbox_drains_while_handing_a_member_back_keeps_failing()
    {
        theRuntime.Storage.Inbox.ScheduleExecutionAsync(Arg.Any<Envelope>()).Returns(_ =>
        {
            Interlocked.Increment(ref _attempts);
            return Task.FromException(new TimeoutException("the message store is unreachable"));
        });

        using var inbox = new BatchMemberInbox(theRuntime, NullLogger.Instance, CancellationToken.None);

        await inbox.HandBackAsync(ObjectMother.Envelope());

        await waitForAttemptsAsync(4);

        await inbox.DrainAsync().WaitAsync(DrainBudget, TestContext.Current.CancellationToken);

        await theAttemptsHaveStoppedAsync();
    }

    private async Task waitForAttemptsAsync(int expected)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (Volatile.Read(ref _attempts) < expected && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50.Milliseconds());
        }

        Volatile.Read(ref _attempts).ShouldBeGreaterThanOrEqualTo(expected);
    }

    private async Task theAttemptsHaveStoppedAsync()
    {
        // A drained block takes no more posts, so nothing is left to try again
        var afterDrain = Volatile.Read(ref _attempts);
        (await SpecAssert.ContinuallyAsync("Volatile.Read(ref _attempts)", () => Volatile.Read(ref _attempts), afterDrain, 2.Seconds())).ShouldBeTrue("Volatile.Read(ref _attempts) stays afterDrain for 2.Seconds()");
    }
}
