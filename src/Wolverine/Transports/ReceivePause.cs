namespace Wolverine.Transports;

/// <summary>
/// GH-7118. The gate a receive loop waits at while back pressure has its listener paused in place. See
/// <see cref="IPausesForBackPressure"/>.
/// </summary>
internal sealed class ReceivePause
{
    private TaskCompletionSource? _resumed;

    public bool IsPaused => Volatile.Read(ref _resumed) != null;

    public void Pause()
    {
        Interlocked.CompareExchange(ref _resumed,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);
    }

    public void Resume()
    {
        Interlocked.Exchange(ref _resumed, null)?.TrySetResult();
    }

    /// <summary>
    /// Returns at once unless paused. Throws <see cref="OperationCanceledException"/> when cancelled while paused
    /// </summary>
    public async ValueTask WaitWhilePausedAsync(CancellationToken cancellationToken)
    {
        while (Volatile.Read(ref _resumed) is { } resumed)
        {
            await resumed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The same, for a loop that reports a heartbeat: <paramref name="heartbeat"/> runs at every
    /// <paramref name="interval"/> while paused, so that a paused loop is not taken for a hung one
    /// </summary>
    public async ValueTask WaitWhilePausedAsync(Action heartbeat, TimeSpan interval,
        CancellationToken cancellationToken)
    {
        while (Volatile.Read(ref _resumed) is { } resumed)
        {
            heartbeat();
            await Task.WhenAny(resumed.Task, Task.Delay(interval, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
