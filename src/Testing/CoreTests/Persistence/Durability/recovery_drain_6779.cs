using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Wolverine.Persistence.Durability;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
///     GH-6779. When the drain loop that outbox recovery, inbox recovery and the scheduled job poll share stops. Time is
///     a fake clock, and waiting for room advances it, so every stop is deterministic
/// </summary>
public class recovery_drain_6779
{
    private const int PageSize = 10;

    private readonly FakeTimeProvider theClock = new();
    private int thePagesTaken;
    private int theRoomChecks;

    // A store with `rows` rows left, a page of PageSize at a time
    private Func<int, RecoveryPage> storeWith(int rows)
    {
        var remaining = rows;
        return _ =>
        {
            var taken = Math.Min(PageSize, remaining);
            remaining -= taken;
            return new RecoveryPage(PageSize, taken);
        };
    }

    private Task<RecoveryDrainResult> drainAsync(Func<int, RecoveryPage> takePage, int maxPages = 1000,
        TimeSpan? budget = null, Func<RecoveryRoom>? room = null, bool waitForRoom = true,
        CancellationTokenSource? cancellation = null)
    {
        return RecoveryDrain.RunAsync(_ =>
            {
                thePagesTaken++;
                return Task.FromResult(takePage(thePagesTaken));
            }, maxPages, budget ?? 1.Hours(), () =>
            {
                theRoomChecks++;
                return room?.Invoke() ?? RecoveryRoom.Available;
            }, waitForRoom, theClock, waitOnTheClock, cancellation?.Token ?? TestContext.Current.CancellationToken);
    }

    private Task waitOnTheClock(TimeSpan wait, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        theClock.Advance(wait);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task keeps_taking_pages_while_each_comes_back_full()
    {
        var result = await drainAsync(storeWith(PageSize * 4 + 3));

        // Four full pages, then the short one that says nothing is left
        result.ShouldBe(new RecoveryDrainResult(5, PageSize * 4 + 3, RecoveryDrainStop.ShortPage));
        result.MayHaveMore.ShouldBeFalse();
    }

    [Fact]
    public async Task an_exact_multiple_of_the_page_size_takes_one_empty_page_to_find_the_end()
    {
        var result = await drainAsync(storeWith(PageSize * 3));

        result.ShouldBe(new RecoveryDrainResult(4, PageSize * 3, RecoveryDrainStop.ShortPage));
    }

    [Fact]
    public async Task a_page_that_reads_more_than_it_asked_for_is_full()
    {
        // A store whose page query is not limited, or one asked for a page trimmed to the room left
        var pages = new Queue<RecoveryPage>([new RecoveryPage(3, 3), new RecoveryPage(1, 5), new RecoveryPage(4, 0)]);

        var result = await drainAsync(_ => pages.Dequeue());

        result.ShouldBe(new RecoveryDrainResult(3, 8, RecoveryDrainStop.ShortPage));
    }

    [Fact]
    public async Task stops_at_the_page_cap()
    {
        var result = await drainAsync(storeWith(PageSize * 100), maxPages: 3);

        result.ShouldBe(new RecoveryDrainResult(3, PageSize * 3, RecoveryDrainStop.PageCap));
        result.MayHaveMore.ShouldBeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task a_page_cap_of_one_or_less_is_one_page_per_pass(int maxPages)
    {
        var result = await drainAsync(storeWith(PageSize * 100), maxPages: maxPages);

        result.Pages.ShouldBe(1);
        result.StoppedBy.ShouldBe(RecoveryDrainStop.PageCap);
    }

    [Fact]
    public async Task stops_once_it_has_run_for_its_budget()
    {
        var store = storeWith(PageSize * 100);

        // Each page takes 2 seconds against a 5 second budget
        var result = await drainAsync(page =>
        {
            theClock.Advance(2.Seconds());
            return store(page);
        }, budget: 5.Seconds());

        result.ShouldBe(new RecoveryDrainResult(3, PageSize * 3, RecoveryDrainStop.Budget));
        result.MayHaveMore.ShouldBeTrue();
    }

    [Fact]
    public async Task checks_for_room_before_it_claims_anything()
    {
        var result = await drainAsync(storeWith(PageSize * 10), room: () => RecoveryRoom.Full, waitForRoom: false);

        result.ShouldBe(new RecoveryDrainResult(0, 0, RecoveryDrainStop.NoRoom));
        thePagesTaken.ShouldBe(0);
    }

    [Fact]
    public async Task waits_for_room_and_then_goes_on()
    {
        // Full for the first three checks, as a listener working its queue down would be
        var checks = 0;
        var start = theClock.GetUtcNow();

        var result = await drainAsync(storeWith(PageSize * 2 + 1),
            room: () => ++checks <= 3 ? RecoveryRoom.Full : RecoveryRoom.Available);

        result.ShouldBe(new RecoveryDrainResult(3, PageSize * 2 + 1, RecoveryDrainStop.ShortPage));

        // It waited three times, one room polling interval each, and claimed nothing until there was room
        (theClock.GetUtcNow() - start).ShouldBe(RecoveryDrain.RoomPollingInterval * 3);
    }

    [Fact]
    public async Task stops_when_no_room_comes_within_its_budget()
    {
        var start = theClock.GetUtcNow();

        var result = await drainAsync(storeWith(PageSize * 10), budget: 1.Seconds(), room: () => RecoveryRoom.Full);

        result.ShouldBe(new RecoveryDrainResult(0, 0, RecoveryDrainStop.NoRoom));
        result.MayHaveMore.ShouldBeTrue();

        // It waited exactly its budget, never longer
        (theClock.GetUtcNow() - start).ShouldBe(1.Seconds());
    }

    [Fact]
    public async Task does_not_wait_when_the_room_runs_out_part_way_and_it_is_told_not_to()
    {
        var store = storeWith(PageSize * 10);
        var start = theClock.GetUtcNow();

        // The scheduled job poll: room is gone after the second page, and the poll ends there
        var result = await drainAsync(store, room: () => thePagesTaken >= 2 ? RecoveryRoom.Full : RecoveryRoom.Available,
            waitForRoom: false);

        result.ShouldBe(new RecoveryDrainResult(2, PageSize * 2, RecoveryDrainStop.NoRoom));
        theClock.GetUtcNow().ShouldBe(start);
    }

    [Fact]
    public async Task stops_when_what_it_feeds_is_closed()
    {
        var result = await drainAsync(storeWith(PageSize * 10), room: () => RecoveryRoom.Closed);

        result.ShouldBe(new RecoveryDrainResult(0, 0, RecoveryDrainStop.Closed));
        thePagesTaken.ShouldBe(0);
    }

    [Fact]
    public async Task stops_when_what_it_feeds_latches_part_way()
    {
        // A sending agent that latches after two pages
        var result = await drainAsync(storeWith(PageSize * 10),
            room: () => thePagesTaken >= 2 ? RecoveryRoom.Closed : RecoveryRoom.Available);

        result.ShouldBe(new RecoveryDrainResult(2, PageSize * 2, RecoveryDrainStop.Closed));
        result.MayHaveMore.ShouldBeFalse();
    }

    [Fact]
    public async Task stops_when_a_page_halts_it()
    {
        var store = storeWith(PageSize * 10);

        var result = await drainAsync(page => page == 2 ? RecoveryPage.Halt(PageSize, PageSize) : store(page));

        result.ShouldBe(new RecoveryDrainResult(2, PageSize * 2, RecoveryDrainStop.Halted));
    }

    [Fact]
    public async Task stops_when_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var store = storeWith(PageSize * 10);

        var result = await drainAsync(page =>
        {
            if (page == 2) cancellation.Cancel();
            return store(page);
        }, cancellation: cancellation);

        result.ShouldBe(new RecoveryDrainResult(2, PageSize * 2, RecoveryDrainStop.Cancelled));
    }

    [Fact]
    public async Task stops_when_cancelled_while_waiting_for_room()
    {
        using var cancellation = new CancellationTokenSource();

        var result = await drainAsync(storeWith(PageSize * 10), room: () =>
        {
            if (theRoomChecks == 3) cancellation.Cancel();
            return RecoveryRoom.Full;
        }, cancellation: cancellation);

        result.ShouldBe(new RecoveryDrainResult(0, 0, RecoveryDrainStop.Cancelled));
    }
}

/// <summary>
///     GH-6779. A recovery poll that finds a destination's lane still running leaves its pass with the lane, which runs
///     the newest one it was left as soon as it finishes, so a drain stopped by its time budget does not sit out a whole
///     polling interval
/// </summary>
public class recovery_lanes_go_on_with_a_skipped_pass_6779
{
    private static readonly Uri theDestination = "stub://lane".ToUri();

    private readonly RecoveryLanes theLanes = new(NullLogger.Instance);

    [Fact]
    public async Task the_newest_pass_left_while_the_lane_was_busy_runs_once_it_finishes()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new List<string>();

        theLanes.TryStart(RecoveryDirection.Outgoing, theDestination, async () =>
        {
            ran.Add("first");
            await first.Task;
        }).ShouldBeTrue();

        // Two polls come by while it is busy. Neither starts a second lane
        theLanes.TryStart(RecoveryDirection.Outgoing, theDestination, () =>
        {
            ran.Add("second");
            return Task.CompletedTask;
        }).ShouldBeFalse();

        theLanes.TryStart(RecoveryDirection.Outgoing, theDestination, () =>
        {
            ran.Add("third");
            return Task.CompletedTask;
        }).ShouldBeFalse();

        first.SetResult();
        await theLanes.WaitForIdleAsync().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        // Only the newest pass, and only once
        ran.ShouldBe(["first", "third"]);
        theLanes.Count.ShouldBe(0);
    }

    [Fact]
    public async Task a_lane_no_poll_came_by_just_finishes()
    {
        var runs = 0;

        theLanes.TryStart(RecoveryDirection.Incoming, theDestination, () =>
        {
            runs++;
            return Task.CompletedTask;
        }).ShouldBeTrue();

        await theLanes.WaitForIdleAsync().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        runs.ShouldBe(1);
        theLanes.IsRunning(RecoveryDirection.Incoming, theDestination).ShouldBeFalse();
    }

    [Fact]
    public async Task the_two_directions_have_their_own_lanes_and_their_own_skipped_passes()
    {
        var outgoing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new List<string>();

        theLanes.TryStart(RecoveryDirection.Outgoing, theDestination, () => outgoing.Task).ShouldBeTrue();
        theLanes.TryStart(RecoveryDirection.Outgoing, theDestination, () =>
        {
            lock (ran) ran.Add("outgoing again");
            return Task.CompletedTask;
        }).ShouldBeFalse();

        theLanes.TryStart(RecoveryDirection.Incoming, theDestination, () =>
        {
            lock (ran) ran.Add("incoming");
            return Task.CompletedTask;
        }).ShouldBeTrue();

        outgoing.SetResult();
        await theLanes.WaitForIdleAsync().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        ran.OrderBy(x => x).ShouldBe(["incoming", "outgoing again"]);
    }

    [Fact]
    public async Task a_pass_that_fails_still_goes_on_with_the_one_left_for_it()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRan = false;

        theLanes.TryStart(RecoveryDirection.Outgoing, theDestination, async () =>
        {
            await first.Task;
            throw new InvalidOperationException("boom");
        });

        theLanes.TryStart(RecoveryDirection.Outgoing, theDestination, () =>
        {
            secondRan = true;
            return Task.CompletedTask;
        });

        first.SetResult();
        await theLanes.WaitForIdleAsync().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        secondRan.ShouldBeTrue();
    }
}
