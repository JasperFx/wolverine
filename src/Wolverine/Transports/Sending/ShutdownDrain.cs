using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.Transports.Sending;

/// <summary>
///     A sending agent without an outbox behind it: what it still holds in memory when the application stops is lost, so
///     an orderly shutdown waits for it, for a limited time, and warns about what could not be sent. A transport that
///     queues messages in memory itself can be one too
/// </summary>
internal interface IDrainsAtShutdown
{
    /// <summary>
    ///     Whether something handed to this agent is still on its way. What is held back because the sending circuit is
    ///     open or paused is not: no wait would send it
    /// </summary>
    bool IsSending { get; }

    /// <summary>
    ///     GH-7150. Whether messages would be lost with this agent now: anything that is on its way, and what an open or
    ///     paused sending circuit or a scheduled retry holds back
    /// </summary>
    bool HoldsMessages { get; }

    /// <summary>
    ///     Start one last attempt with what a pause or a scheduled retry holds back, and answer true. Not when the
    ///     sending circuit is open: then the circuit watcher's pings say that the broker is down. Once at most
    /// </summary>
    bool TryResumeForLastAttempt();

    /// <summary>
    ///     Set when the last attempt ran out of time, so nothing waits for this agent again
    /// </summary>
    bool HasGivenUp { get; set; }

    /// <summary>
    ///     Send what is waiting for a batch to fill up now
    /// </summary>
    void FlushBatches();

    /// <summary>
    ///     Log one warning for all the messages this agent still holds, or nothing when it holds none. For when the
    ///     application stops, or the agent is removed
    /// </summary>
    void WarnAboutUnsentMessages();
}

internal static class ShutdownDrain
{
    // Of a long backlog the first ids are enough to find it in the logs
    internal const int MaximumIds = 20;

    // The senders make their last attempts at the same time. Short, because a broker that refused these messages before
    // may still not answer
    internal static readonly TimeSpan LastAttemptTime = 5.Seconds();

    private static readonly TimeSpan _pollingTime = 10.Milliseconds();

    /// <summary>
    ///     Wait until the agent has sent what it was handed, and then for one last attempt with what it holds back
    /// </summary>
    public static async Task DrainAsync(IDrainsAtShutdown agent, CancellationToken cancellation)
    {
        if (agent.HasGivenUp) return;

        // First what is on its way as usual, with all the time there is. If some of it arrives, a pause is over anyway
        await WaitUntilSentAsync(agent, cancellation).ConfigureAwait(false);
        if (cancellation.IsCancellationRequested || !agent.TryResumeForLastAttempt()) return;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(LastAttemptTime);
        await WaitUntilSentAsync(agent, limit.Token).ConfigureAwait(false);

        agent.HasGivenUp = agent.IsSending;
    }

    /// <summary>
    ///     Wait until the agent has sent what it was handed. The agent stays open, because a message can still arrive
    ///     while the rest of the application stops, and a batch that fails is sent again by the agent as usual
    /// </summary>
    private static async Task WaitUntilSentAsync(IDrainsAtShutdown agent, CancellationToken cancellation)
    {
        while (agent.IsSending && !cancellation.IsCancellationRequested)
        {
            // Every time: messages can still be on their way into a batch, or be put into a new one after a failure
            agent.FlushBatches();

            await Task.Delay(_pollingTime, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Not when it has expired. Nor when it is one of Wolverine's own: a command for a node that has gone would keep
    ///     the agent for that node's control endpoint for ever (GH-1908). So would a reply, which carries no expiry of its
    ///     own, so it counts only until it has waited for a whole idle timeout
    /// </summary>
    public static bool IsWorthKeeping(Envelope envelope, DurabilitySettings settings)
    {
        if (envelope.IsExpired() || IsWolverinesOwn(envelope)) return false;

        return !envelope.IsResponse ||
               settings.Clock.GetUtcNow() - envelope.SentAt < settings.SendingAgentIdleTimeout;
    }

    /// <summary>
    ///     A command or acknowledgement between nodes. It is no loss when the other node has gone
    /// </summary>
    public static bool IsWolverinesOwn(Envelope envelope) =>
        envelope.Message is IAgentCommand or IInternalMessage or INotToBeRouted;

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
    /// <param name="heldBack">How many of them wait for an open or paused sending circuit, or for a scheduled retry</param>
    public static void LogUnsent(ILogger logger, Uri destination, int total, int heldBack, IReadOnlyList<Envelope> known)
    {
        if (total == 0) return;

        var types = known.GroupBy(x => x.MessageType ?? "unknown type").Select(x => $"{x.Count()} x {x.Key}").Join(", ");
        var ids = known.Take(MaximumIds).Select(x => x.Id.ToString()).Join(", ");
        if (total > MaximumIds) ids += ", ...";

        logger.LogWarning(
            "{Count} message(s) to {Destination} were not sent, or not confirmed as sent. Nothing else has a copy, so take them as lost. {HeldBack} of them were held back, because the sending circuit was open or paused or because they were waiting for a scheduled retry. {OnTheirWay} were still on their way to the broker, so some of those may have arrived. Types: {MessageTypes}. Ids: {MessageIds}",
            total, destination, heldBack, total - heldBack, types, ids);
    }
}
