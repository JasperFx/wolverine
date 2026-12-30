using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace Wolverine.Transports.Sending;

/// <summary>
///     A sending agent without an outbox behind it: what it still holds in memory when the application stops is lost, so
///     an orderly shutdown waits for it, for a limited time, and warns about what could not be sent
/// </summary>
internal interface IDrainsAtShutdown
{
    /// <summary>
    ///     Whether something handed to this agent is still on its way. What is held back because the sending circuit is
    ///     open or paused is not: no wait would send it
    /// </summary>
    bool IsSending { get; }

    /// <summary>
    ///     Send what is waiting for a batch to fill up now
    /// </summary>
    void FlushBatches();

    /// <summary>
    ///     Log one warning for all the messages this agent still holds, or nothing when it holds none
    /// </summary>
    void WarnAboutUnsentMessages();
}

internal static class ShutdownDrain
{
    // Of a long backlog the first ids are enough to find it in the logs
    internal const int MaximumIds = 20;

    private static readonly TimeSpan _pollingTime = 10.Milliseconds();

    /// <summary>
    ///     Wait until the agent has sent what it was handed. The agent stays open, because a message can still arrive
    ///     while the rest of the application stops, and a batch that fails is sent again by the agent as usual
    /// </summary>
    public static async Task WaitUntilSentAsync(IDrainsAtShutdown agent, CancellationToken cancellation)
    {
        while (agent.IsSending && !cancellation.IsCancellationRequested)
        {
            // Every time: messages can still be on their way into a batch, or be put into a new one after a failure
            agent.FlushBatches();

            await Task.Delay(_pollingTime, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public static void FlushBatches(ISender sender)
    {
        switch (sender)
        {
            case BatchedSender batched:
                batched.FlushBatch();
                break;

            case TenantedSender tenanted:
                foreach (var inner in tenanted.DistinctSenders()) FlushBatches(inner);
                break;
        }
    }

    public static IEnumerable<Envelope> UnsentInBatches(ISender sender)
    {
        return sender switch
        {
            BatchedSender batched => batched.UnsentInBatches(),
            TenantedSender tenanted => tenanted.DistinctSenders().SelectMany(UnsentInBatches),
            _ => []
        };
    }

    /// <param name="total">All the messages, which can be more than the <paramref name="known"/> ones: a message on its way
    /// into a batch is counted and not listed</param>
    /// <param name="heldBack">How many of them wait for an open or paused sending circuit</param>
    public static void LogUnsent(ILogger logger, Uri destination, int total, int heldBack, IReadOnlyList<Envelope> known)
    {
        if (total == 0) return;

        var types = known.GroupBy(x => x.MessageType ?? "unknown type").Select(x => $"{x.Count()} x {x.Key}").Join(", ");
        var ids = known.Take(MaximumIds).Select(x => x.Id.ToString()).Join(", ");
        if (total > MaximumIds) ids += ", ...";

        logger.LogWarning(
            "{Count} message(s) to {Destination} are lost: they were not sent before the application stopped, and nothing else has a copy. {HeldBack} of them were held back because the sending circuit was open or paused. Types: {MessageTypes}. Ids: {MessageIds}",
            total, destination, heldBack, types, ids);
    }
}
