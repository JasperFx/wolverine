using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Sends each envelope on its own and waits for the service to accept it
/// </summary>
internal class InlineEventHubSender : ISender
{
    private readonly AzureEventHub _hub;
    private readonly IOutgoingMapper<EventData> _mapper;
    private readonly EventHubProducerClient _producer;
    private readonly CancellationToken _cancellation;

    internal InlineEventHubSender(AzureEventHub hub, IOutgoingMapper<EventData> mapper, EventHubProducerClient producer,
        CancellationToken cancellation)
    {
        _hub = hub;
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

        try
        {
            using var batch = await EventHubSending.CreateBatchAsync(_producer,
                EventHubSending.PartitionKeyFor(envelope), _cancellation);

            if (!batch.TryAdd(data)) throw EventHubSending.TooLarge(envelope, batch, Destination);

            await _producer.SendAsync(batch, _cancellation);
            _hub.SendProblems.Succeeded(EventHubActivity.Send);
        }
        catch (Exception e) when (e is not MessageTooLargeException)
        {
            EventHubSending.RecordFailure(_hub, e, _cancellation);
            throw;
        }
    }
}
