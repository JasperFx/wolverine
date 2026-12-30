using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Transports;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// Hands messages that inbox recovery claimed, and the listener did not take, back to any node. While they are claimed
/// by this live node no other recovery takes them, so a release that fails is tried again until it lands or the host
/// stops, which gives back everything this node still owns. Only what this node still owns is released: a release whose
/// answer was lost may have landed, and another node may have claimed the message since.
/// </summary>
internal static class RecoveredInboxRelease
{
    private static readonly TimeSpan[] Pauses =
        [250.Milliseconds(), 1.Seconds(), 5.Seconds(), 15.Seconds(), 30.Seconds()];

    public static async Task ReleaseAsync(IMessageStore store, Uri destination, IReadOnlyList<Envelope> envelopes,
        DurabilitySettings settings, ILogger logger)
    {
        if (envelopes.Count == 0) return;

        try
        {
            await store.ReleaseClaimedIncomingAsync(settings.AssignedNodeNumber, envelopes).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (settings.Cancellation.IsCancellationRequested) return;

            logger.LogError(e,
                "Error trying to release {Count} un-enqueued messages for {Destination} back to any node. Trying again in the background",
                envelopes.Count, destination);

            // Not awaited: neither the recovery pass nor its next one waits for a database that is having trouble
            _ = Task.Run(() => keepTryingAsync(store, destination, envelopes, settings, logger));
        }
    }

    private static async Task keepTryingAsync(IMessageStore store, Uri destination, IReadOnlyList<Envelope> envelopes,
        DurabilitySettings settings, ILogger logger)
    {
        for (var attempt = 0; !settings.Cancellation.IsCancellationRequested; attempt++)
        {
            try
            {
                await Task.Delay(Pauses[Math.Min(attempt, Pauses.Length - 1)], settings.Clock, settings.Cancellation)
                    .ConfigureAwait(false);
                await store.ReleaseClaimedIncomingAsync(settings.AssignedNodeNumber, envelopes).ConfigureAwait(false);

                logger.LogInformation("Released {Count} un-enqueued messages for {Destination} back to any node",
                    envelopes.Count, destination);
                return;
            }
            catch (Exception e)
            {
                if (settings.Cancellation.IsCancellationRequested) return;

                logger.LogWarning(e, "Still could not release {Count} un-enqueued messages for {Destination}",
                    envelopes.Count, destination);
            }
        }
    }
}
