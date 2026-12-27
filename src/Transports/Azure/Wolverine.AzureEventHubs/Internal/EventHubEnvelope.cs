namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// An envelope read from an event hub, which knows the delivery to finish once it is handled
/// </summary>
internal sealed class EventHubEnvelope : Envelope
{
    public EventHubEnvelope(EventHubDelivery delivery)
    {
        Delivery = delivery;
        Offset = delivery.Position.SequenceNumber;
        if (int.TryParse(delivery.Progress.PartitionId, out var partitionId)) PartitionId = partitionId;
    }

    public EventHubDelivery Delivery { get; }
}
