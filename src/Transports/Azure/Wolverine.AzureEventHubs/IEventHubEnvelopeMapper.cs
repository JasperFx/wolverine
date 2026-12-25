using Azure.Messaging.EventHubs;
using Wolverine.Transports;

namespace Wolverine.AzureEventHubs;

/// <summary>
/// Maps between Wolverine envelopes and Azure Event Hubs events. The SDK uses one type for both directions
/// </summary>
public interface IEventHubEnvelopeMapper : IEnvelopeMapper<EventData, EventData>;
