using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Where an inline or buffered listener puts messages that failed for good: the dead letter hub, or else the message store
/// </summary>
internal class DeadLetters
{
    private readonly ISender _hub;
    private readonly IWolverineRuntime _runtime;

    public DeadLetters(ISender hub, IWolverineRuntime runtime)
    {
        _hub = hub;
        _runtime = runtime;
    }

    /// <summary>
    /// Throws when neither took the message
    /// </summary>
    public async Task MoveAsync(Envelope envelope, Exception exception, ILogger logger)
    {
        DeadLetterQueueConstants.StampFailureMetadata(envelope, exception,
            _runtime.DurabilitySettings.DeadLetterFingerprinter);

        try
        {
            await _hub.SendAsync(envelope);
        }
        catch (Exception e)
        {
            var store = envelope.Store ?? _runtime.Storage;
            if (store is null or NullMessageStore) throw;

            await store.Inbox.MoveToDeadLetterStorageAsync(envelope, exception);
            logger.LogError(e,
                "Envelope {EnvelopeId} ({MessageType}) could not be sent to the dead letter hub {Hub}, so it was moved to dead letter storage in the message store instead",
                envelope.Id, envelope.MessageType, _hub.Destination);
        }
    }
}
