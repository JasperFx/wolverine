using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Microsoft.Extensions.Logging;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Sends an outgoing batch as one Event Hubs batch per partition key, or several when a key's events do not fit in one
/// </summary>
internal class EventHubSenderProtocol : ISenderProtocolWithPing
{
    /// <summary>
    /// How many partition keys are sent at once. Within one outgoing batch, events with the same key always go one
    /// after another
    /// </summary>
    internal const int MaximumParallelKeys = 10;

    private readonly AzureEventHub _hub;
    private readonly IOutgoingMapper<EventData> _mapper;
    private readonly EventHubProducerClient _producer;
    private readonly ILogger _logger;
    private readonly CancellationToken _cancellation;

    internal EventHubSenderProtocol(AzureEventHub hub, IOutgoingMapper<EventData> mapper,
        EventHubProducerClient producer, ILogger logger, CancellationToken cancellation)
    {
        _hub = hub;
        _mapper = mapper;
        _producer = producer;
        _logger = logger;
        _cancellation = cancellation;
    }

    public Task<bool> PingAsync() => EventHubSending.PingAsync(_producer, _cancellation);

    public async Task SendBatchAsync(ISenderCallback callback, OutgoingMessageBatch batch)
    {
        var groups = new Dictionary<string, KeyGroup>();
        List<Envelope>? unmappable = null;

        foreach (var envelope in batch.Messages)
        {
            try
            {
                var data = new EventData();
                _mapper.MapEnvelopeToOutgoing(envelope, data);

                // PartitionKeyFor never returns an empty key, so an empty one can stand for "no key" here
                var key = EventHubSending.PartitionKeyFor(envelope);
                if (!groups.TryGetValue(key ?? string.Empty, out var group))
                {
                    groups[key ?? string.Empty] = group = new KeyGroup(key);
                }

                group.Pending.Enqueue((envelope, data));
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                    "Error while mapping envelope {Name}#{Id} to an event for {Uri}. It can never be sent, so it is reported as a serialization failure",
                    envelope.MessageType, envelope.Id, _hub.Uri);
                (unmappable ??= []).Add(envelope);
            }
        }

        // Not Parallel.ForEachAsync with the token: a cancelled loop would skip groups, whose envelopes would then
        // never be reported. sendGroupAsync does not throw, so every group gets its turn
        await Parallel.ForEachAsync(groups.Values,
            new ParallelOptions { MaxDegreeOfParallelism = MaximumParallelKeys },
            async (group, _) => await sendGroupAsync(group));

        await reportAsync(callback, batch, groups.Values, unmappable);
    }

    // Never throws. What was sent, what is too large, and what is left Pending behind a failure all stay on the group
    private async Task sendGroupAsync(KeyGroup group)
    {
        try
        {
            while (group.Pending.Count > 0)
            {
                using var eventBatch = await EventHubSending.CreateBatchAsync(_producer, group.PartitionKey, _cancellation);

                var added = 0;
                foreach (var (_, data) in group.Pending)
                {
                    if (!eventBatch.TryAdd(data)) break;
                    added++;
                }

                if (added == 0)
                {
                    // It did not fit an empty batch, so it never will. The events behind it are not held up
                    var (envelope, _) = group.Pending.Dequeue();
                    group.TooLarge.Add((envelope, EventHubSending.TooLarge(envelope, eventBatch, _hub.Uri)));
                    continue;
                }

                await _producer.SendAsync(eventBatch, _cancellation);
                _hub.SendProblems.Succeeded(EventHubActivity.Send);

                for (var i = 0; i < added; i++) group.Sent.Add(group.Pending.Dequeue().Envelope);
            }
        }
        catch (Exception e)
        {
            // Stop here: sending the rest would put later events of this key ahead of the ones that failed
            group.Failure = e;
            EventHubSending.RecordFailure(_hub, e, _cancellation);
        }
    }

    private static async Task reportAsync(ISenderCallback callback, OutgoingMessageBatch batch,
        IReadOnlyCollection<KeyGroup> groups, List<Envelope>? unmappable)
    {
        var sent = groups.SelectMany(x => x.Sent).ToHashSet();
        if (sent.Count == batch.Messages.Count)
        {
            await callback.MarkSuccessfulAsync(batch);
            return;
        }

        if (sent.Count > 0)
        {
            await callback.MarkSuccessfulAsync(subset(sent.Contains));
        }

        if (unmappable != null)
        {
            await callback.MarkSerializationFailureAsync(new OutgoingMessageBatch(batch.Destination, unmappable));
        }

        foreach (var (envelope, exception) in groups.SelectMany(x => x.TooLarge))
        {
            await callback.MarkProcessingFailureAsync(new OutgoingMessageBatch(batch.Destination, [envelope]), exception);
        }

        // One report for each kind of failure, however many keys it hit: each report counts as a failure against the
        // circuit, and an outage fails every key the same way. Unlike failures are kept apart, because the sending
        // failure policies choose what to do with an envelope from the exception it is reported with
        foreach (var alike in groups.Where(x => x.Failure != null).GroupBy(x => kindOf(x.Failure!)))
        {
            var failed = alike.SelectMany(x => x.Pending.Select(p => p.Envelope)).ToHashSet();
            await callback.MarkProcessingFailureAsync(subset(failed.Contains), alike.First().Failure);
        }

        // In the order they were handed over
        OutgoingMessageBatch subset(Func<Envelope, bool> filter)
        {
            return new OutgoingMessageBatch(batch.Destination, batch.Messages.Where(filter).ToList());
        }
    }

    private static (Type, EventHubsException.FailureReason?) kindOf(Exception exception)
    {
        return (exception.GetType(), (exception as EventHubsException)?.Reason);
    }

    private class KeyGroup(string? partitionKey)
    {
        public string? PartitionKey { get; } = partitionKey;
        public Queue<(Envelope Envelope, EventData Data)> Pending { get; } = new();
        public List<Envelope> Sent { get; } = [];
        public List<(Envelope Envelope, Exception Exception)> TooLarge { get; } = [];
        public Exception? Failure { get; set; }
    }
}
