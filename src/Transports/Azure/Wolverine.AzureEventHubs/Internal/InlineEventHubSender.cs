using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Sends each envelope on its own and waits for the service to accept it
/// </summary>
public class InlineEventHubSender : ISender
{
    private readonly IOutgoingMapper<EventData> _mapper;
    private readonly EventHubProducerClient _producer;
    private readonly CancellationToken _cancellation;

    public InlineEventHubSender(AzureEventHub hub, IOutgoingMapper<EventData> mapper, EventHubProducerClient producer,
        CancellationToken cancellation)
    {
        Destination = hub.Uri;
        _mapper = mapper;
        _producer = producer;
        _cancellation = cancellation;
    }

    public bool SupportsNativeScheduledSend => false;
    public Uri Destination { get; }

    public Task<bool> PingAsync() => EventHubSending.PingAsync(_producer, _cancellation);

    public async ValueTask SendAsync(Envelope envelope)
    {
        var data = new EventData();
        _mapper.MapEnvelopeToOutgoing(envelope, data);

        using var batch = await EventHubSending.CreateBatchAsync(_producer, EventHubSending.PartitionKeyFor(envelope),
            _cancellation);

        if (!batch.TryAdd(data)) throw EventHubSending.TooLarge(envelope, batch, Destination);

        await _producer.SendAsync(batch, _cancellation);
    }
}
