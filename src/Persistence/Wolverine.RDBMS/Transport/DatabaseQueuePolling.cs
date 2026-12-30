using Wolverine.Configuration;

namespace Wolverine.RDBMS.Transport;

/// <summary>
///     How long the listener of one database backed queue waits between its polls, resolved from the queue's own settings,
///     the application's <see cref="DurabilitySettings.ScheduledJobPollingTime" />, and whether the queue is an actor slot
/// </summary>
/// <param name="Read">Between two reads of the queue, while it does not fill a batch</param>
/// <param name="LockRetry">Between two attempts to take the queue's fence lock, while another node holds it</param>
/// <param name="Scheduled">Between two passes of the loop that moves due scheduled messages into the queue</param>
internal readonly record struct DatabaseQueuePolling(TimeSpan Read, TimeSpan LockRetry, TimeSpan Scheduled)
{
    /// <summary>
    ///     GH-7113. How often an actor slot reads its queue unless the application says otherwise. A message to an actor on
    ///     another node waits for the next read, so the interval is most of that message's latency
    /// </summary>
    public static readonly TimeSpan ActorSlotRead = TimeSpan.FromMilliseconds(250);

    /// <summary>
    ///     Resolved when the listener is built, once all of the application's configuration has been applied. So a polling
    ///     interval set on the queue wins whether it was set before or after <c>UseActors()</c>
    /// </summary>
    public static DatabaseQueuePolling For(Endpoint queue, TimeSpan? pollingInterval, TimeSpan? scheduledInterval,
        DurabilitySettings settings)
    {
        var interval = pollingInterval ?? settings.ScheduledJobPollingTime;

        // An application that already polls faster than the actor slot default keeps its pace
        var read = pollingInterval == null && queue.IsActorSlot && ActorSlotRead < interval ? ActorSlotRead : interval;

        return new DatabaseQueuePolling(read, interval, scheduledInterval ?? interval);
    }
}
