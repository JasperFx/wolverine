using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Amazon.SQS.Model;
using Wolverine.Configuration;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.AmazonSqs;

internal class RawJsonSqsEnvelopeMapper : ISqsEnvelopeMapper
{
    private readonly Type _defaultMessageType;
    private readonly JsonSerializerOptions? _serializerOptions;
    private readonly Endpoint? _endpoint;

    /// <summary>
    /// Reads and writes the raw JSON with exactly these options. <c>SendRawJsonMessage()</c> and a hand built inner
    /// mapper for <c>ReceiveSnsTopicMessage()</c> use this form
    /// </summary>
    public RawJsonSqsEnvelopeMapper(Type defaultMessageType, JsonSerializerOptions serializerOptions)
    {
        _defaultMessageType = defaultMessageType;
        _serializerOptions = serializerOptions;
    }

    /// <summary>
    /// GH-6693. Reads and writes the raw JSON through the endpoint's own serializer, the way Kafka's and NATS's
    /// <c>ReceiveRawJson()</c> and every <c>DefaultIncomingMessage&lt;T&gt;()</c> listener do: Wolverine's configured
    /// System.Text.Json settings (camel cased, case-insensitive reads) unless <c>ReceiveRawJsonMessage()</c> was given
    /// options of its own, which then become the endpoint's serializer. <c>ReceiveRawJsonMessage()</c> uses this form
    /// </summary>
    public RawJsonSqsEnvelopeMapper(Type defaultMessageType, Endpoint endpoint)
    {
        _defaultMessageType = defaultMessageType;
        _endpoint = endpoint;
    }

    public override string ToString() => "Raw JSON";

    // Reflection-based JsonSerializer.Serialize/Deserialize over a runtime-
    // resolved user message type. Same chunk D / E pattern (default JSON
    // serializer for IMessageSerializer): AOT-clean apps supply their own
    // ISqsEnvelopeMapper backed by a JsonSerializerContext (or pre-register
    // a JsonTypeInfo for the message type). See AOT guide.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Raw JSON SQS mapper uses reflection-based STJ over a runtime-resolved message type; AOT consumers supply a JsonSerializerContext-backed mapper. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Raw JSON SQS mapper uses reflection-based STJ over a runtime-resolved message type; AOT consumers supply a JsonSerializerContext-backed mapper. See AOT guide.")]
    public string BuildMessageBody(Envelope envelope)
    {
        if (_serializerOptions != null)
        {
            return JsonSerializer.Serialize(
                envelope.Message,
                _defaultMessageType,
                _serializerOptions);
        }

        var serializer = _endpoint!.DefaultSerializer ?? _endpoint.Runtime?.Options.DefaultSerializer
            ?? throw new InvalidOperationException($"The endpoint {_endpoint.Uri} has no serializer yet");

        return Encoding.UTF8.GetString(serializer.WriteMessage(envelope.Message!));
    }

    public IEnumerable<KeyValuePair<string, MessageAttributeValue>> ToAttributes(Envelope envelope)
    {
        yield return new KeyValuePair<string, MessageAttributeValue>(TransportConstants.ProtocolVersion,
            new MessageAttributeValue { StringValue = "1.0", DataType = "String" });
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Raw JSON SQS mapper uses reflection-based STJ over a runtime-resolved message type; AOT consumers supply a JsonSerializerContext-backed mapper. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Raw JSON SQS mapper uses reflection-based STJ over a runtime-resolved message type; AOT consumers supply a JsonSerializerContext-backed mapper. See AOT guide.")]
    public void ReadEnvelopeData(Envelope envelope, string messageBody, IDictionary<string, MessageAttributeValue> attributes)
    {
        // assuming json serialized message
        envelope.MessageType = _defaultMessageType.ToMessageTypeName();
        envelope.ContentType = EnvelopeConstants.JsonContentType;

        // The raw body is the message's serialized form. A durable listener has to persist it in the inbox, and
        // without Data an envelope that only has Message cannot be written there: no serializer is attached to
        // it, so the insert failed on every delivery and the listener was paused as if the inbox were down.
        envelope.Data = Encoding.UTF8.GetBytes(messageBody);

        if (_serializerOptions != null)
        {
            envelope.Message = JsonSerializer.Deserialize(
                messageBody,
                _defaultMessageType,
                _serializerOptions);

            return;
        }

        // GH-6693. Leave the message to the handler pipeline, which reads Data with the endpoint's serializer, as
        // Kafka's and NATS's raw JSON mappers do. The content type finds the same serializer again for an envelope
        // recovered from the durable inbox
        var serializer = _endpoint!.DefaultSerializer;
        if (serializer != null)
        {
            envelope.Serializer = serializer;
            envelope.ContentType = serializer.ContentType;
        }
    }
}
