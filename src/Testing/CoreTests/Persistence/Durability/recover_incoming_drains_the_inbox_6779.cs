using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine.Configuration;
using Wolverine.ComplianceTests;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Persistence.Durability;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
///     GH-6779. Inbox recovery for one listener used to stop the first time the listener had no room for a page, and
///     nothing claimed more for it until the next recovery poll, so with handlers slower than the claim loop it ran at
///     about one buffer's worth per poll. A pass now waits, within the polling time, for a full listener to work its
///     queue down to <see cref="BufferingLimits.Restart" /> and goes on
/// </summary>
public class recover_incoming_drains_the_inbox_6779
{
    private const int PageSize = 10;
    private static readonly Uri theDestination = "local://inbox-drain".ToUri();

    private readonly DurabilitySettings theSettings = new()
    {
        RecoveryBatchSize = PageSize,
        ScheduledJobPollingTime = 300.Milliseconds()
    };

    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly Queue<Envelope> theInbox = new();
    private readonly FakeListener theListener = new(new BufferingLimits(30, 10));

    public recover_incoming_drains_the_inbox_6779()
    {
        theStore.LoadPageOfGloballyOwnedIncomingAsync(theDestination, Arg.Any<int>()).Returns(call =>
        {
            var limit = call.ArgAt<int>(1);
            var page = new List<Envelope>();
            lock (theInbox)
            {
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

    private Task<RecoveryDrainResult> recoverAsync(int count)
    {
        return DestinationRecovery.RecoverIncomingAsync(theStore, theDestination, theListener, count,
            theSettings.InboxRecoveryMaxPagesPerPass, remaining => RecoverIncomingMessagesCommand.PageSizeFor(theListener, remaining, theSettings), theSettings,
            NullLogger.Instance, null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_listener_that_keeps_up_takes_everything_in_one_pass()
    {
        store(57);
        theListener.HandlesEverythingAtOnce = true;

        var result = await recoverAsync(57);

        result.Taken.ShouldBe(57);
        theListener.Received.Count.ShouldBe(57);
        theInbox.ShouldBeEmpty();
    }

    [Fact]
    public async Task stops_at_the_count_the_poll_saw()
    {
        store(57);
        theListener.HandlesEverythingAtOnce = true;

        var result = await recoverAsync(25);

        // 10, 10, then a page of the 5 left of the count
        theListener.Received.Count.ShouldBe(25);
        result.StoppedBy.ShouldBe(RecoveryDrainStop.ShortPage);
    }

    [Fact]
    public async Task a_pass_takes_no_more_than_the_inbox_page_cap()
    {
        store(57);
        theListener.HandlesEverythingAtOnce = true;
        theSettings.InboxRecoveryMaxPagesPerPass = 2;

        var result = await recoverAsync(57);

        result.ShouldBe(new RecoveryDrainResult(2, PageSize * 2, RecoveryDrainStop.PageCap));
        result.MayHaveMore.ShouldBeTrue();
        theListener.Received.Count.ShouldBe(PageSize * 2);
        theInbox.Count.ShouldBe(57 - PageSize * 2);
    }

    [Fact]
    public async Task with_the_6x_defaults_a_relational_pass_has_no_page_limit_and_stops_on_a_short_page()
    {
        // 6.x relational inbox recovery took page after page while the listener had room, up to the poll's count
        store(57);
        theListener.HandlesEverythingAtOnce = true;
        theSettings.V6DefaultsRestored = true;
        theSettings.InboxRecoveryMaxPagesPerPass.ShouldBeNull();

        var result = await recoverAsync(100);

        result.ShouldBe(new RecoveryDrainResult(6, 57, RecoveryDrainStop.ShortPage));
        theListener.Received.Count.ShouldBe(57);
    }

    [Fact]
    public async Task with_the_6x_defaults_a_relational_pass_still_stops_when_the_listener_has_no_room()
    {
        store(100);
        theSettings.V6DefaultsRestored = true;

        var result = await recoverAsync(100);

        // Past one page, filling the listener to its maximum of 30, then nothing more for the polling time
        result.Pages.ShouldBeGreaterThan(1);
        result.StoppedBy.ShouldBe(RecoveryDrainStop.NoRoom);
        theListener.Received.Count.ShouldBe(30);
    }

    [Fact]
    public async Task with_the_6x_defaults_ravendb_and_cosmosdb_take_one_page_per_pass()
    {
        store(57);
        theListener.HandlesEverythingAtOnce = true;
        theSettings.V6DefaultsRestored = true;
        theSettings.DocumentStoreInboxRecoveryMaxPagesPerPass.ShouldBe(1);

        var result = await DestinationRecovery.RecoverIncomingAsync(theStore, theDestination, theListener, null,
            theSettings.DocumentStoreInboxRecoveryMaxPagesPerPass,
            remaining => RecoverIncomingMessagesCommand.PageSizeFor(theListener, remaining, theSettings), theSettings,
            NullLogger.Instance, null, TestContext.Current.CancellationToken);

        result.StoppedBy.ShouldBe(RecoveryDrainStop.PageCap);
        theListener.Received.Count.ShouldBe(PageSize);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public void an_explicit_inbox_page_cap_wins_for_every_store_over_the_6x_defaults(int? explicitCap)
    {
        theSettings.V6DefaultsRestored = true;
        theSettings.InboxRecoveryMaxPagesPerPass = explicitCap;

        theSettings.InboxRecoveryMaxPagesPerPass.ShouldBe(explicitCap);
        theSettings.DocumentStoreInboxRecoveryMaxPagesPerPass.ShouldBe(explicitCap);
    }

    [Fact]
    public void the_inbox_page_cap_is_1000_by_default_for_every_store()
    {
        theSettings.InboxRecoveryMaxPagesPerPass.ShouldBe(1000);
        theSettings.DocumentStoreInboxRecoveryMaxPagesPerPass.ShouldBe(1000);
    }

    [Fact]
    public async Task with_no_count_from_the_poll_a_pass_goes_on_until_a_page_comes_back_short()
    {
        // RavenDB and CosmosDB do not count what is waiting
        store(57);
        theListener.HandlesEverythingAtOnce = true;

        var result = await DestinationRecovery.RecoverIncomingAsync(theStore, theDestination, theListener, null,
            theSettings.DocumentStoreInboxRecoveryMaxPagesPerPass, remaining => RecoverIncomingMessagesCommand.PageSizeFor(theListener, remaining, theSettings), theSettings,
            NullLogger.Instance, null, TestContext.Current.CancellationToken);

        result.ShouldBe(new RecoveryDrainResult(6, 57, RecoveryDrainStop.ShortPage));
        theListener.Received.Count.ShouldBe(57);
        theInbox.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_listener_that_stays_full_gets_what_it_has_room_for_and_the_rest_waits_in_storage()
    {
        store(100);

        var result = await recoverAsync(100);

        // 10 + 10 + an exact fit of 10 fills the listener to its maximum of 30, then nothing for the polling time
        theListener.Received.Count.ShouldBe(30);
        theInbox.Count.ShouldBe(70);
        result.StoppedBy.ShouldBe(RecoveryDrainStop.NoRoom);
        result.MayHaveMore.ShouldBeTrue();
    }

    [Fact]
    public async Task waits_for_a_full_listener_to_come_down_to_its_restart_limit_and_goes_on()
    {
        store(100);
        theSettings.ScheduledJobPollingTime = 30.Seconds();

        // Handlers finish one message every couple of milliseconds
        using var stop = new CancellationTokenSource();
        var handlers = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(2, CancellationToken.None);
                theListener.Finish(1);
            }
        }, CancellationToken.None);

        var result = await recoverAsync(100);
        await stop.CancelAsync();
        await handlers;

        // All of it in one pass...
        result.Taken.ShouldBe(100);
        theListener.Received.Count.ShouldBe(100);

        // ...never past the listener's buffering limit, and after it was full, nothing more until it was down to its
        // restart limit
        theListener.PeakQueueCount.ShouldBeLessThanOrEqualTo(30);
        theListener.QueueCountsWhenHandedAPageAfterBeingFull.ShouldNotBeEmpty();
        theListener.QueueCountsWhenHandedAPageAfterBeingFull.ShouldAllBe(x => x <= 10);
    }

    [Fact]
    public async Task a_listener_that_stops_accepting_stops_the_pass()
    {
        store(100);
        theListener.HandlesEverythingAtOnce = true;
        theListener.StopAcceptingAfter = 20;

        var result = await recoverAsync(100);

        theListener.Received.Count.ShouldBe(20);
        result.StoppedBy.ShouldBe(RecoveryDrainStop.Closed);
        result.MayHaveMore.ShouldBeFalse();
    }

    [Fact]
    public async Task a_listener_latched_by_its_own_back_pressure_is_waited_for()
    {
        store(40);
        theListener.HandlesEverythingAtOnce = true;
        theListener.Status = ListeningStatus.TooBusy;
        theSettings.ScheduledJobPollingTime = 30.Seconds();

        var recovering = recoverAsync(40);
        (await SpecAssert.ContinuallyAsync(() => !theListener.Received.Any(), 100.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("theListener.Received stays empty for 100.Milliseconds()");

        // Back pressure lets go once the queue is down to the restart limit
        theListener.Status = ListeningStatus.Accepting;
        var result = await recovering.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        result.Taken.ShouldBe(40);
    }

    [Fact]
    public async Task a_single_node_listener_is_never_recovered_here()
    {
        store(10);
        // A local queue is never a single node listener, so a broker-style endpoint
        var exclusive = new FakeListener(new BufferingLimits(30, 10), new GatedEndpoint("exclusive")
        {
            ListenerScope = ListenerScope.Exclusive
        });

        var result = await DestinationRecovery.RecoverIncomingAsync(theStore, theDestination, exclusive, 10,
            theSettings.InboxRecoveryMaxPagesPerPass, remaining => RecoverIncomingMessagesCommand.PageSizeFor(exclusive, remaining, theSettings), theSettings,
            NullLogger.Instance, null, TestContext.Current.CancellationToken);

        result.StoppedBy.ShouldBe(RecoveryDrainStop.Closed);
        exclusive.Received.ShouldBeEmpty();
        theInbox.Count.ShouldBe(10);
    }

    [Fact]
    public void the_listener_room_uses_the_restart_limit_once_it_has_been_full()
    {
        var listener = new FakeListener(new BufferingLimits(30, 10));
        var hasRoomForAPage = true;
        var room = new ListenerRecoveryRoom(listener, () => hasRoomForAPage);

        listener.SetQueueCount(25);
        room.Check().ShouldBe(RecoveryRoom.Available);

        hasRoomForAPage = false;
        room.Check().ShouldBe(RecoveryRoom.Full);

        // Room for a page again, but not yet down to Restart
        hasRoomForAPage = true;
        listener.SetQueueCount(15);
        room.Check().ShouldBe(RecoveryRoom.Full);

        listener.SetQueueCount(10);
        room.Check().ShouldBe(RecoveryRoom.Available);

        // And once it has room again, the limit is the page size again
        listener.SetQueueCount(25);
        room.Check().ShouldBe(RecoveryRoom.Available);

        listener.Status = ListeningStatus.Stopped;
        room.Check().ShouldBe(RecoveryRoom.Closed);
    }

    /// <summary>
    ///     A listener whose queue grows by what it is handed and shrinks as its "handlers" finish
    /// </summary>
    public class FakeListener : IListenerCircuit
    {
        private readonly object _lock = new();
        private int _queueCount;
        private bool _wasFull;

        public FakeListener(BufferingLimits limits, Endpoint? endpoint = null)
        {
            Endpoint = endpoint ?? new LocalQueue("inbox-drain");
            Endpoint.BufferingLimits = limits;
        }

        public bool HandlesEverythingAtOnce { get; set; }
        public int StopAcceptingAfter { get; set; } = int.MaxValue;
        public List<Envelope> Received { get; } = [];
        public int PeakQueueCount { get; private set; }
        public List<int> QueueCountsWhenHandedAPageAfterBeingFull { get; } = [];

        public ListeningStatus Status { get; set; } = ListeningStatus.Accepting;
        public Endpoint Endpoint { get; }

        public int QueueCount
        {
            get
            {
                lock (_lock)
                {
                    if (_queueCount + 1 >= Endpoint.BufferingLimits.Maximum) _wasFull = true;
                    return _queueCount;
                }
            }
        }

        public void SetQueueCount(int count)
        {
            lock (_lock) _queueCount = count;
        }

        public void Finish(int count)
        {
            lock (_lock) _queueCount = Math.Max(0, _queueCount - count);
        }

        public Task EnqueueDirectlyAsync(IEnumerable<Envelope> envelopes)
        {
            lock (_lock)
            {
                var list = envelopes.ToList();
                if (_wasFull && list.Count > 0)
                {
                    QueueCountsWhenHandedAPageAfterBeingFull.Add(_queueCount);
                    _wasFull = false;
                }

                Received.AddRange(list);
                if (!HandlesEverythingAtOnce) _queueCount += list.Count;
                PeakQueueCount = Math.Max(PeakQueueCount, _queueCount);

                if (Received.Count >= StopAcceptingAfter) Status = ListeningStatus.Stopped;
            }

            return Task.CompletedTask;
        }

        public ValueTask PauseAsync(TimeSpan pauseTime) => ValueTask.CompletedTask;
        public ValueTask PauseWithDrainAsync(TimeSpan pauseTime) => ValueTask.CompletedTask;
        public ValueTask StartAsync() => ValueTask.CompletedTask;
    }
}
