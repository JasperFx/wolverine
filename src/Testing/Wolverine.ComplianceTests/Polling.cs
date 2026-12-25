namespace Wolverine.ComplianceTests;

/// <summary>
/// Waits for a condition instead of a fixed delay. A test that slept for "long enough" before asserting paid the whole
/// delay on every run, and still failed on a box slow enough to need longer; this returns as soon as the condition
/// holds and gives up at the timeout. It returns whether the condition was met, so the caller can make the same
/// assertion it made before, with the same failure message.
/// </summary>
public static class Polling
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(100);

    public static Task<bool> UntilAsync(Func<bool> condition, TimeSpan timeout, TimeSpan? interval = null,
        CancellationToken cancellation = default)
        => UntilAsync(() => Task.FromResult(condition()), timeout, interval, cancellation);

    public static async Task<bool> UntilAsync(Func<Task<bool>> condition, TimeSpan timeout, TimeSpan? interval = null,
        CancellationToken cancellation = default)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (true)
        {
            if (await condition()) return true;
            if (DateTimeOffset.UtcNow >= deadline) return false;

            await Task.Delay(interval ?? DefaultInterval, cancellation);
        }
    }
}
