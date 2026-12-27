using Azure.Messaging.EventHubs;
using Wolverine.Runtime.Serialization;
using Wolverine.Util;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Sends and receives message bodies as plain JSON, without any Wolverine metadata
/// </summary>
internal class RawJsonMapper : IEventHubEnvelopeMapper
{
    private readonly AzureEventHub _hub;
    private readonly string? _messageTypeName;

    public RawJsonMapper(AzureEventHub hub)
    {
        _hub = hub;
        _messageTypeName = hub.MessageType?.ToMessageTypeName();
    }

    public void MapEnvelopeToOutgoing(Envelope envelope, EventData outgoing)
    {
        // Writes the body with this endpoint's serializer, unless the envelope already carries one
        outgoing.EventBody = new BinaryData(envelope.Data ??
                                            throw new InvalidOperationException($"Envelope {envelope.Id} has no body"));

        // A standard property of every event rather than one of Wolverine's own
        outgoing.ContentType = envelope.ContentType ?? EnvelopeConstants.JsonContentType;
    }

    public void MapIncomingToEnvelope(Envelope envelope, EventData incoming)
    {
        envelope.CopyBodyFrom(incoming.EventBody.ToMemory().Span);
        envelope.MessageType = _messageTypeName;
        envelope.SentAt = incoming.EnqueuedTime;

        // Without a serializer the body would be read with the application's default one, not with the options given to
        // ReceiveRawJson(). The content type finds the serializer again after the durable inbox
        if (_hub.DefaultSerializer is { } serializer)
        {
            envelope.Serializer = serializer;
            envelope.ContentType = serializer.ContentType;
        }

        foreach (var (key, value) in incoming.Properties)
        {
            if (!EnvelopeSerializer.ReservedHeaderKeys.Contains(key))
            {
                envelope.Headers.TryAdd(key, EventHubInterop.ReadValue(value));
            }
        }
    }
}
