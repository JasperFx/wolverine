using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Transports;
using Xunit;
using FakeListener = CoreTests.Persistence.Durability.recover_incoming_drains_the_inbox_6779.FakeListener;

namespace CoreTests.Persistence.Durability;

/// <summary>
///     GH-6860. Inbox recovery claims a page only when the listener has room for a FULL page (or for all that is left),
///     not when it has room for any page at all. With a fast page read, room for "any page" let recovery top up a
///     nearly full listener in slivers of a dozen rows, one claim per sliver: on the SQL Server recovery bench that was
///     four times as many claims, each a quarter the size, and slower than before the page read got faster. Once the
///     listener has no room for a full page, recovery waits for it to come down to its restart limit, as GH-6779 meant
/// </summary>
public class recovery_waits_for_room_for_a_full_page_6860
{
    private const int PageSize = 10;
    private static readonly Uri theDestination = "local://inbox-full-page".ToUri();

    private readonly DurabilitySettings theSettings = new()
    {
        RecoveryBatchSize = PageSize,
        ScheduledJobPollingTime = 300.Milliseconds()
    };

    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly Queue<Envelope> theInbox = new();

    // The size of every page recovery asked the store for, in order
    private readonly List<int> thePagesRequested = [];

    public recovery_waits_for_room_for_a_full_page_6860()
    {
        theStore.LoadPageOfGloballyOwnedIncomingAsync(theDestination, Arg.Any<int>()).Returns(call =>
        {
            var limit = call.ArgAt<int>(1);
            var page = new List<Envelope>();
            lock (theInbox)
            {
                thePagesRequested.Add(limit);
                while (page.Count < limit && theInbox.TryDequeue(out var envelope)) page.Add(envelope);
            }

            return (IReadOnlyList<Envelope>)page;
        });

        theStore.TryClaimIncomingAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<Envelope>>())
            .Returns(call => call.ArgAt<IReadOnlyList<Envelope>>(1));
    }

    private void store(int count)
    {
        for (var i = 0; i < count; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = theDestination;
            theInbox.Enqueue(envelope);
        }
    }

    private Task<RecoveryDrainResult> recoverAsync(FakeListener listener, int count)
    {
        return DestinationRecovery.RecoverIncomingAsync(theStore, theDestination, listener, count,
            theSettings.InboxRecoveryMaxPagesPerPass,
            remaining => RecoverIncomingMessagesCommand.PageSizeFor(listener, remaining, theSettings), theSettings,
            NullLogger.Instance, null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_nearly_full_listener_is_not_handed_a_sliver()
    {
        store(100);

        // Room for 4 under its maximum of 30, not for a page of 10, and nothing finishes in the polling time
        var listener = new FakeListener(new BufferingLimits(30, 10));
        listener.SetQueueCount(25);

        var result = await recoverAsync(listener, 100);

        thePagesRequested.ShouldBeEmpty();
        listener.Received.ShouldBeEmpty();
        theInbox.Count.ShouldBe(100);
        result.StoppedBy.ShouldBe(RecoveryDrainStop.NoRoom);
        result.MayHaveMore.ShouldBeTrue();
    }

    [Fact]
    public async Task a_slow_listener_is_handed_only_full_pages()
    {
        store(100);
        theSettings.ScheduledJobPollingTime = 30.Seconds();
        var listener = new FakeListener(new BufferingLimits(30, 10));

        // Handlers finish one message every couple of milliseconds, so the listener spends most of the pass with a
        // little room, but not a page's worth
        using var stop = new CancellationTokenSource();
        var handlers = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(2, CancellationToken.None);
                listener.Finish(1);
            }
        }, CancellationToken.None);

        var result = await recoverAsync(listener, 100);
        await stop.CancelAsync();
        await handlers;

        result.Taken.ShouldBe(100);
        listener.Received.Count.ShouldBe(100);
        thePagesRequested.ShouldAllBe(x => x == PageSize);
        listener.PeakQueueCount.ShouldBeLessThanOrEqualTo(30);
    }

    [Fact]
    public async Task the_last_page_may_be_short()
    {
        store(25);
        var listener = new FakeListener(new BufferingLimits(30, 10)) { HandlesEverythingAtOnce = true };

        var result = await recoverAsync(listener, 25);

        result.Taken.ShouldBe(25);
        thePagesRequested.ShouldBe([10, 10, 5]);
    }

    [Fact]
    public async Task a_buffer_smaller_than_a_page_still_drains()
    {
        // Down at its restart limit of 2, a listener with a maximum of 5 has room for 2 at most, never for a page of
        // 10. A full page for it is what it can take
        store(20);
        theSettings.ScheduledJobPollingTime = 30.Seconds();
        var listener = new FakeListener(new BufferingLimits(5, 2));

        using var stop = new CancellationTokenSource();
        var handlers = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(2, CancellationToken.None);
                listener.Finish(1);
            }
        }, CancellationToken.None);

        var result = await recoverAsync(listener, 20).WaitAsync(20.Seconds(), TestContext.Current.CancellationToken);
        await stop.CancelAsync();
        await handlers;

        result.Taken.ShouldBe(20);
        listener.Received.Count.ShouldBe(20);
        listener.PeakQueueCount.ShouldBeLessThanOrEqualTo(5);
    }
}
