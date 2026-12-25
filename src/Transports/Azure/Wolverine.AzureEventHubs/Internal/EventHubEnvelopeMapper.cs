using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Azure.Messaging.EventHubs;
using Wolverine.Configuration;
using Wolverine.Transports;

namespace Wolverine.AzureEventHubs.Internal;

public class EventHubEnvelopeMapper : EnvelopeMapper<EventData, EventData>, IEventHubEnvelopeMapper
{
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Inherits EnvelopeMapper<,> reflective property mapping; AOT consumers supply their own mapper or preserve the closed type. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Inherits EnvelopeMapper<,> reflective property mapping; AOT consumers supply their own mapper or preserve the closed type. See AOT guide.")]
    public EventHubEnvelopeMapper(Endpoint endpoint) : base(endpoint)
    {
        MapProperty(x => x.Data!, (e, m) => e.CopyBodyFrom(m.EventBody.ToMemory().Span),
            (e, m) => m.EventBody = new BinaryData(e.Data!));

        MapProperty(x => x.ContentType!, (e, m) => e.ContentType = m.ContentType,
            (e, m) => m.ContentType = e.ContentType);

        MapProperty(x => x.CorrelationId!, (e, m) => e.CorrelationId = m.CorrelationId,
            (e, m) => m.CorrelationId = e.CorrelationId);

        MapProperty(x => x.Id, (e, m) =>
        {
            if (Guid.TryParse(m.MessageId, out var id)) e.Id = id;
        }, (e, m) => m.MessageId = e.Id.ToString());
    }

    // writeIncomingHeaders copies every property as the same string tryReadIncomingHeader would return
    protected override bool preferCopiedIncomingHeaders => true;
    protected override bool incomingHeaderCopyIsComplete => true;

    protected override void writeOutgoingHeader(EventData outgoing, string key, string value)
    {
        outgoing.Properties[key] = value;
    }

    protected override bool tryReadIncomingHeader(EventData incoming, string key, out string? value)
    {
        if (incoming.Properties.TryGetValue(key, out var raw))
        {
            value = readValue(raw);
            return value != null;
        }

        value = null;
        return false;
    }

    protected override void writeIncomingHeaders(EventData incoming, Envelope envelope)
    {
        foreach (var pair in incoming.Properties) envelope.Headers[pair.Key] = readValue(pair.Value);
    }

    // A header written by a Kafka client arrives as untyped bytes
    private static string? readValue(object? value)
    {
        return value switch
        {
            null => null,
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            ArraySegment<byte> bytes => Encoding.UTF8.GetString(bytes),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }
}
