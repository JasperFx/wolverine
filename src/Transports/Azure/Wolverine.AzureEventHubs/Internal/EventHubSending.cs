using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using JasperFx.Core;
using Wolverine.Transports;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// What the inline and batched senders share
/// </summary>
internal static class EventHubSending
{
    /// <summary>
    /// The key that picks the event's partition: the envelope's group id when it has one, else its partition key, as
    /// for a Kafka record. Null lets the service choose. The envelope id is never used in its place, unlike with Kafka,
    /// because a batch has a single key and every event would then need a batch of its own
    /// </summary>
    public static string? PartitionKeyFor(Envelope envelope)
    {
        if (envelope.GroupId.IsNotEmpty()) return envelope.GroupId;
        return envelope.PartitionKey.IsNotEmpty() ? envelope.PartitionKey : null;
    }

    public static ValueTask<EventDataBatch> CreateBatchAsync(EventHubProducerClient producer, string? partitionKey,
        CancellationToken token)
    {
        return producer.CreateBatchAsync(new CreateBatchOptions { PartitionKey = partitionKey }, token);
    }

    public static MessageTooLargeException TooLarge(Envelope envelope, EventDataBatch batch, Uri endpointUri)
    {
        return new MessageTooLargeException(envelope, batch.MaximumSizeInBytes,
            $"No retry can help, because retrying does not make the message smaller. The Event Hubs tier sets the limit (256 KB on Basic, 1 MB on Standard and Premium, 20 MB on Dedicated), so either move '{endpointUri}' to a namespace with a larger limit, or keep the payload out of the message with a claim check (WolverineFx.AzureBlobStorage). Catch MessageTooLargeException in a sending failure policy to dead-letter or discard oversized messages");
    }

    /// <summary>
    /// Keeps a failed send for the health check, unless the event itself or a shutdown is to blame
    /// </summary>
    public static void RecordFailure(AzureEventHub hub, Exception exception, CancellationToken token)
    {
        if (token.IsCancellationRequested ||
            exception is EventHubsException { Reason: EventHubsException.FailureReason.MessageSizeExceeded }) return;

        hub.SendProblems.Failed(EventHubActivity.Send, null, exception);
    }

    /// <summary>
    /// Is the service reachable? Reads the hub's properties, which works with the right to send and writes nothing.
    /// Creating a batch would not do: once a producer has a link, it does that without asking the service
    /// </summary>
    public static async Task<bool> PingAsync(EventHubProducerClient producer, CancellationToken token)
    {
        try
        {
            await producer.GetEventHubPropertiesAsync(token);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Refused, so reached. Reporting false would keep the circuit open for an identity that may only send
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
