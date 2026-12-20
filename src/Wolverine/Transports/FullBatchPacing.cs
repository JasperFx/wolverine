using JasperFx.Core;
using Wolverine.Runtime.WorkerQueues;

namespace Wolverine.Transports;

/// <summary>
/// GH-6777. The pause a polling listener takes between two full batches, shared by the database queue listeners.
/// A full batch means more is probably waiting, so the next poll starts at once while the receiver holds no more
/// than <see cref="BufferingLimits.Restart" /> messages. With more than that the handlers are behind, so the
/// listener leaves the rows where they are, for other nodes to take, until the handlers catch up or
/// <see cref="MaximumPause" /> has passed.
/// </summary>
/// <remarks>
/// This replaced a flat 250ms pause after every full batch (GH-6766), which capped a listener at four batches a
/// second however fast its handlers were: 80 messages a second with the default <c>MaximumMessagesToReceive</c>.
/// </remarks>
public static class FullBatchPacing
{
    /// <summary>
    /// The longest a listener waits for its handlers to catch up after a full batch, the same 250ms the flat
    /// pause used to be
    /// </summary>
    public static readonly TimeSpan MaximumPause = 250.Milliseconds();

    /// <summary>
    /// How often a waiting listener checks whether its handlers have caught up
    /// </summary>
    public static readonly TimeSpan RoomCheckInterval = 10.Milliseconds();

    /// <summary>
    /// Pace a listener that has no wakeup signal of its own
    /// </summary>
    public static Task PaceAfterFullBatchAsync(IReceiver receiver, BufferingLimits limits,
        CancellationToken cancellationToken)
    {
        return PaceAfterFullBatchAsync(receiver, limits, delayAsync, cancellationToken);
    }

    /// <param name="waitAsync">
    /// Waits for at most the given time, and returns true when something, such as a queue notification, asks for
    /// the next poll to start at once
    /// </param>
    internal static async Task PaceAfterFullBatchAsync(IReceiver receiver, BufferingLimits limits,
        Func<TimeSpan, CancellationToken, Task<bool>> waitAsync, CancellationToken cancellationToken)
    {
        // A receiver that reports no depth has nothing to wait for
        if (receiver is not IHasQueueDepth depth) return;

        var started = TimeProvider.System.GetTimestamp();
        while (depth.QueueCount > limits.Restart &&
               TimeProvider.System.GetElapsedTime(started) < MaximumPause)
        {
            if (await waitAsync(RoomCheckInterval, cancellationToken).ConfigureAwait(false)) return;
        }
    }

    private static async Task<bool> delayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        return false;
    }
}
