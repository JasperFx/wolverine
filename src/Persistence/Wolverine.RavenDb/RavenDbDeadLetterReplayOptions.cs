using Raven.Client.Documents.Subscriptions;

namespace Wolverine.RavenDb;

/// <summary>
/// Settings for the RavenDB data subscription that moves replayable dead letters back into the inbox.
/// Configure with <see cref="WolverineRavenDbExtensions.ConfigureRavenDbDeadLetterReplay" />.
/// </summary>
public class RavenDbDeadLetterReplayOptions
{
    /// <summary>
    /// The RavenDB subscription Wolverine reserves for dead letter replay in each database
    /// </summary>
    public const string SubscriptionName = "WolverineDeadLetterReplay";

    /// <summary>
    /// GH-6545. Opt in to deleting the unnamed replay subscriptions that Wolverine versions before 7.2 created on
    /// every host start. At startup, a node that runs dead letter replay deletes each subscription whose query is
    /// Wolverine's replay query, whose name is not <see cref="SubscriptionName" />, and that has no connected
    /// client. Off by default. The same cleanup is available on demand through
    /// <see cref="WolverineRavenDbExtensions.RemoveLegacyWolverineReplaySubscriptionsAsync" />.
    /// </summary>
    public bool RemoveLegacySubscriptionsOnStartup { get; set; }

    /// <summary>
    /// How long the replay worker waits before its first retry after a failure, such as RavenDB being unreachable
    /// or the subscription being deleted. Each further consecutive failure doubles the wait, up to
    /// <see cref="MaxRetryDelay" />. Default is 5 seconds.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest the replay worker waits between retries, and how often it checks again on a subscription that
    /// is disabled or does not match Wolverine's definition. Default is 1 minute.
    /// </summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Adjust the RavenDB subscription worker, for example its MaxDocsPerBatch, or the MaxErroneousPeriod after
    /// which the worker gives up reconnecting on its own and Wolverine's retries above take over. Wolverine always
    /// opens the worker with <see cref="SubscriptionOpeningStrategy.WaitForFree" />, so one node replays while the
    /// others wait to take over
    /// </summary>
    public Action<SubscriptionWorkerOptions>? ConfigureWorker { get; set; }

    internal TimeSpan DelayFor(int consecutiveFailures)
    {
        if (consecutiveFailures <= 1) return min(RetryDelay, MaxRetryDelay);

        // Doubling, capped well before the multiplication could overflow
        var factor = Math.Pow(2, Math.Min(consecutiveFailures - 1, 20));
        var ticks = Math.Min(RetryDelay.Ticks * factor, MaxRetryDelay.Ticks);
        return TimeSpan.FromTicks((long)ticks);
    }

    private static TimeSpan min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
