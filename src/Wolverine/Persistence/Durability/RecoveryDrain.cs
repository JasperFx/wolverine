namespace Wolverine.Persistence.Durability;

/// <summary>
///     GH-6779. Whether a recovery drain may take another page right now
/// </summary>
internal enum RecoveryRoom
{
    /// <summary>There is room for another page</summary>
    Available,

    /// <summary>
    ///     Full for now: a listener at its buffering limit, or a sending agent already holding as many envelopes as
    ///     recovery may hand it. A drain that waits for room checks again until there is room or its time is up
    /// </summary>
    Full,

    /// <summary>Not taking anything: latched, paused or stopped. The drain stops</summary>
    Closed
}

/// <summary>
///     GH-6779. Why a recovery drain stopped
/// </summary>
internal enum RecoveryDrainStop
{
    /// <summary>A page came back short, so nothing is left</summary>
    ShortPage,

    /// <summary>It took the most pages one pass may take</summary>
    PageCap,

    /// <summary>It ran for its time budget</summary>
    Budget,

    /// <summary>There was no room for another page, and none came before its time was up</summary>
    NoRoom,

    /// <summary>Whatever it feeds stopped taking anything: a latched sending agent, a listener that is not accepting</summary>
    Closed,

    /// <summary>The last page stopped the drain itself: nothing could be claimed, or the hand-off failed</summary>
    Halted,

    /// <summary>Cancelled, usually because the application is stopping</summary>
    Cancelled
}

/// <summary>
///     GH-6779. What one page of a recovery drain did
/// </summary>
/// <param name="Requested">How many rows the page asked the store for</param>
/// <param name="Taken">How many rows the store had for it. Fewer than <paramref name="Requested" /> means nothing is left</param>
/// <param name="Halted">The page stopped the drain: nothing it read could be claimed, or handing it over failed</param>
internal readonly record struct RecoveryPage(int Requested, int Taken, bool Halted = false)
{
    /// <summary>
    ///     A page that read as many rows as it asked for, so there may be more behind it
    /// </summary>
    public bool IsFull => !Halted && Taken > 0 && Taken >= Requested;

    public static RecoveryPage Halt(int requested, int taken) => new(requested, taken, true);

    /// <summary>
    ///     A page that read everything that was left, however many rows that was
    /// </summary>
    public static RecoveryPage Final(int taken) => new(taken + 1, taken);
}

/// <summary>
///     GH-6779. What one recovery drain did
/// </summary>
internal readonly record struct RecoveryDrainResult(int Pages, int Taken, RecoveryDrainStop StoppedBy)
{
    /// <summary>
    ///     Whether the drain stopped with rows likely left behind that the caller could go on with soon
    /// </summary>
    public bool MayHaveMore => StoppedBy is RecoveryDrainStop.PageCap or RecoveryDrainStop.Budget
        or RecoveryDrainStop.NoRoom;
}

/// <summary>
///     GH-6779. The one drain loop durable recovery uses: the outbox for one destination, the inbox for one listener,
///     and the scheduled job poll (GH-6002). It keeps taking pages while each one comes back full, and stops at the
///     first of:
///     <list type="bullet">
///         <item>a page that is not full, so nothing is left</item>
///         <item>the most pages one pass may take</item>
///         <item>its time budget, <see cref="DurabilitySettings.ScheduledJobPollingTime" /> in every caller</item>
///         <item>no room for another page: a listener at its buffering limit, or a sending agent holding as many
///         envelopes as recovery may hand it. A drain that waits for room checks again every
///         <see cref="RoomPollingInterval" /> until there is room or its time is up, so a destination that is slow to
///         take what it was given never has more than that in memory</item>
///         <item>whatever it feeds no longer taking anything (a latched sending agent, a stopped listener)</item>
///         <item>a page that stops the drain itself, or cancellation</item>
///     </list>
///     Room is checked before each page is claimed, so nothing is claimed that has nowhere to go.
/// </summary>
internal static class RecoveryDrain
{
    /// <summary>
    ///     How often a drain waiting for room checks again. Only in-memory counters are read, never a database
    /// </summary>
    public static readonly TimeSpan RoomPollingInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    ///     Drain pages until one of the stop conditions above, waiting for room within <paramref name="budget" />
    /// </summary>
    /// <param name="takePage">Claim and hand over one page</param>
    /// <param name="maxPages">The most pages one drain takes; anything below 1 is 1, and null is no page limit</param>
    /// <param name="budget">How long the drain may run, including any time spent waiting for room</param>
    /// <param name="hasRoom">Whether another page may be claimed right now</param>
    /// <param name="token">Cancellation</param>
    public static Task<RecoveryDrainResult> RunAsync(Func<CancellationToken, Task<RecoveryPage>> takePage,
        int? maxPages, TimeSpan budget, Func<RecoveryRoom> hasRoom, CancellationToken token)
    {
        return RunAsync(takePage, maxPages, budget, hasRoom, true, TimeProvider.System, null, token);
    }

    /// <param name="waitForRoom">
    ///     False to stop at once when there is no room, as the scheduled job poll does, rather than wait for it
    /// </param>
    /// <param name="time">The clock the budget is measured on</param>
    /// <param name="delay">How to wait between room checks. Task.Delay on <paramref name="time" /> by default; tests replace it</param>
    internal static async Task<RecoveryDrainResult> RunAsync(Func<CancellationToken, Task<RecoveryPage>> takePage,
        int? maxPages, TimeSpan budget, Func<RecoveryRoom> hasRoom, bool waitForRoom, TimeProvider time,
        Func<TimeSpan, CancellationToken, Task>? delay, CancellationToken token)
    {
        if (maxPages.HasValue) maxPages = Math.Max(1, maxPages.Value);
        delay ??= (wait, t) => Task.Delay(wait, time, t);

        var started = time.GetTimestamp();
        var pages = 0;
        var taken = 0;

        RecoveryDrainResult stop(RecoveryDrainStop reason) => new(pages, taken, reason);

        while (true)
        {
            if (token.IsCancellationRequested) return stop(RecoveryDrainStop.Cancelled);

            var room = hasRoom();
            while (room == RecoveryRoom.Full)
            {
                var left = budget - time.GetElapsedTime(started);
                if (!waitForRoom || left <= TimeSpan.Zero) return stop(RecoveryDrainStop.NoRoom);

                try
                {
                    await delay(left < RoomPollingInterval ? left : RoomPollingInterval, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return stop(RecoveryDrainStop.Cancelled);
                }

                if (token.IsCancellationRequested) return stop(RecoveryDrainStop.Cancelled);

                room = hasRoom();
            }

            if (room == RecoveryRoom.Closed) return stop(RecoveryDrainStop.Closed);

            var page = await takePage(token).ConfigureAwait(false);
            pages++;
            taken += page.Taken;

            if (page.Halted) return stop(RecoveryDrainStop.Halted);
            if (!page.IsFull) return stop(RecoveryDrainStop.ShortPage);
            if (maxPages.HasValue && pages >= maxPages.Value) return stop(RecoveryDrainStop.PageCap);
            if (time.GetElapsedTime(started) >= budget) return stop(RecoveryDrainStop.Budget);
        }
    }
}
