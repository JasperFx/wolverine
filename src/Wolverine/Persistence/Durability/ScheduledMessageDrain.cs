using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.Persistence.Durability;

/// <summary>
///     GH-6002. What one batch of a scheduled job poll did: how many due rows it read, and the envelopes it promoted
///     and handed to the local queues. A batch that could not take the scheduled job lock, or found nothing due, is
///     <see cref="None" />
/// </summary>
internal readonly record struct ScheduledBatch(int Fetched, IReadOnlyList<Envelope> Promoted)
{
    public static ScheduledBatch None { get; } = new(0, []);
}

/// <summary>
///     GH-6002. The drain loop every message store's scheduled job poll runs. A poll used to promote one batch of
///     <see cref="DurabilitySettings.RecoveryBatchSize" /> due messages and wait for the next
///     <see cref="DurabilitySettings.ScheduledJobPollingTime" /> tick, which held a burst of messages that come due
///     together to about 20 a second per store at the default settings. Now a poll keeps taking batches while each one
///     comes back full, and stops on the first of:
///     <list type="bullet">
///         <item>a batch that is not full, so nothing due is left</item>
///         <item><see cref="DurabilitySettings.ScheduledJobMaxBatchesPerPoll" /> batches</item>
///         <item><see cref="DurabilitySettings.ScheduledJobPollingTime" /> spent, so one poll never runs into the next
///         and another node can win the lock for the rest of a large burst</item>
///         <item>a local queue the last batch fed being at its buffering limit or not accepting, so a slow handler does
///         not pull an unbounded backlog into this process's memory. The rest is left for whichever node polls next</item>
///         <item>cancellation</item>
///     </list>
///     Each batch takes the scheduled job lock in its own short transaction, so no lock or transaction is held across
///     batches (GH-3664). GH-6779: the loop is the shared <see cref="RecoveryDrain" /> that outbox and inbox recovery
///     use too, told not to wait for room
/// </summary>
internal static class ScheduledMessageDrain
{
    public static async Task DrainAsync(IWolverineRuntime runtime, DurabilitySettings settings, int batchSize,
        ILogger logger, Func<CancellationToken, Task<ScheduledBatch>> pollOneBatchAsync, CancellationToken token)
    {
        // GH-6779. The shared recovery drain, without waiting for room: a full local queue ends the poll at once
        var promoted = 0;
        IReadOnlyList<Envelope> lastPromoted = [];
        Uri? full = null;

        var result = await RecoveryDrain.RunAsync(async t =>
            {
                var batch = await pollOneBatchAsync(t).ConfigureAwait(false);
                promoted += batch.Promoted.Count;
                lastPromoted = batch.Promoted;
                return new RecoveryPage(batchSize, batch.Fetched);
            }, settings.ScheduledJobMaxBatchesPerPoll, settings.ScheduledJobPollingTime,
            () => localQueuesHaveRoom(runtime, lastPromoted, out full) ? RecoveryRoom.Available : RecoveryRoom.Full,
            false, TimeProvider.System, null, token).ConfigureAwait(false);

        switch (result.StoppedBy)
        {
            case RecoveryDrainStop.PageCap:
                logger.LogDebug(
                    "Scheduled job poll stopped after {Batches} batches and {Promoted} promoted messages, the most one poll takes (DurabilitySettings.ScheduledJobMaxBatchesPerPoll). The rest is left for the next poll",
                    result.Pages, promoted);
                break;

            case RecoveryDrainStop.Budget:
                logger.LogDebug(
                    "Scheduled job poll stopped after {Batches} batches and {Promoted} promoted messages because it ran for the scheduled job polling time. The rest is left for the next poll",
                    result.Pages, promoted);
                break;

            case RecoveryDrainStop.NoRoom:
                logger.LogDebug(
                    "Scheduled job poll stopped after {Batches} batches and {Promoted} promoted messages because the listener at {Destination} is full or not accepting messages. The rest is left for the next poll",
                    result.Pages, promoted, full);
                break;
        }
    }

    // Whether every listener this batch fed on this node can take another batch. Only listeners on this node are
    // asked: a scheduled send to an external endpoint is forwarded, and its broker is not this poll's concern
    private static bool localQueuesHaveRoom(IWolverineRuntime runtime, IReadOnlyList<Envelope> promoted,
        out Uri? full)
    {
        full = null;
        if (promoted.Count == 0) return true;

        var endpoints = runtime.Endpoints;
        if (endpoints == null) return true;

        var checkedDestinations = new HashSet<Uri>();
        foreach (var envelope in promoted)
        {
            var destination = envelope.Destination;
            if (destination == null || !checkedDestinations.Add(destination)) continue;

            var circuit = destination.Scheme == TransportConstants.Local
                ? endpoints.FindListenerCircuit(destination)
                : endpoints.FindListeningAgent(destination) as IListenerCircuit;

            if (circuit?.Endpoint == null) continue;

            if (circuit.Status != ListeningStatus.Accepting ||
                circuit.QueueCount >= circuit.Endpoint.BufferingLimits.Maximum)
            {
                full = destination;
                return false;
            }
        }

        return true;
    }
}
