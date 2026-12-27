#nullable enable

using System.Text;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Runtime.Serialization.Encryption;
using Wolverine.Util;

namespace Wolverine.Configuration;

// GH-6688. Reading a raw payload exactly as this endpoint's listener would, for contract tests against a system that is
// not Wolverine: the endpoint's own envelope mapper, then the serializer and message type lookup of the handler pipeline
public abstract partial class Endpoint
{
    private static readonly IReadOnlyDictionary<string, string?> NoHeaders = new Dictionary<string, string?>();

    /// <summary>
    ///     GH-6688. Read <paramref name="payload" /> as this endpoint's listener would read a message it received with
    ///     that body: through the endpoint's own envelope mapper (<c>ReceiveRawJson&lt;T&gt;()</c>,
    ///     <c>DefaultIncomingMessage&lt;T&gt;()</c>, an interop mapper or a custom one), then the serializer and message type
    ///     lookup the handler pipeline uses. Nothing is handled, stored or tracked. Use it for a contract test of the
    ///     payload a system that is not Wolverine sends:
    ///     <c>await runtime.Endpoints.EndpointFor(uri)!.ReadRawMessageAsync&lt;OrderPlaced&gt;(json)</c>
    /// </summary>
    /// <param name="payload">The message body as it arrives from the broker</param>
    /// <param name="headers">
    ///     The broker headers or attributes the message arrives with, if any. A raw message usually carries none
    /// </param>
    /// <returns>The message the listener would hand to its handler</returns>
    /// <exception cref="NotSupportedException">The endpoint's transport cannot read a raw payload this way</exception>
    /// <exception cref="InvalidOperationException">
    ///     The endpoint is not compiled yet, or the payload names no message type this application handles
    /// </exception>
    public async Task<object> ReadRawMessageAsync(byte[] payload, IReadOnlyDictionary<string, string?>? headers = null)
    {
        var envelope = MapRawMessage(payload, headers);
        return await ReadMessageFromAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    ///     GH-6688. <see cref="ReadRawMessageAsync(byte[], IReadOnlyDictionary{string, string?}?)" /> for a JSON (or any
    ///     text) body, encoded as UTF-8
    /// </summary>
    public Task<object> ReadRawMessageAsync(string json, IReadOnlyDictionary<string, string?>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        return ReadRawMessageAsync(Encoding.UTF8.GetBytes(json), headers);
    }

    /// <summary>
    ///     GH-6688. <see cref="ReadRawMessageAsync(byte[], IReadOnlyDictionary{string, string?}?)" />, and the message read
    ///     must be a <typeparamref name="T" />
    /// </summary>
    /// <exception cref="InvalidCastException">The listener read the payload as a message of another type</exception>
    public async Task<T> ReadRawMessageAsync<T>(byte[] payload, IReadOnlyDictionary<string, string?>? headers = null)
    {
        var message = await ReadRawMessageAsync(payload, headers).ConfigureAwait(false);
        return message is T typed
            ? typed
            : throw new InvalidCastException(
                $"The listener at {Uri} reads this payload as a {message.GetType().FullNameInCode()}, not a {typeof(T).FullNameInCode()}");
    }

    /// <summary>
    ///     GH-6688. <see cref="ReadRawMessageAsync{T}(byte[], IReadOnlyDictionary{string, string?}?)" /> for a JSON (or any
    ///     text) body, encoded as UTF-8
    /// </summary>
    public Task<T> ReadRawMessageAsync<T>(string json, IReadOnlyDictionary<string, string?>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        return ReadRawMessageAsync<T>(Encoding.UTF8.GetBytes(json), headers);
    }

    /// <summary>
    ///     GH-6688. Whether this endpoint's transport can map a raw payload as its listener would, which
    ///     <see cref="ReadRawMessageAsync(byte[], IReadOnlyDictionary{string, string?}?)" /> needs
    /// </summary>
    public virtual bool SupportsRawMessageReading => false;

    /// <summary>
    ///     GH-6688. The envelope this endpoint's listener builds for a message with this body and these headers, through
    ///     the endpoint's own envelope mapper. Not deserialized yet: <see cref="Envelope.Message" /> is set only by a
    ///     mapper that deserializes for itself
    /// </summary>
    internal Envelope MapRawMessage(byte[] payload, IReadOnlyDictionary<string, string?>? headers)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var runtime = Runtime ?? throw new InvalidOperationException(
            $"The endpoint {Uri} is not compiled yet. Read a raw message from an endpoint of a started host, as " +
            "runtime.Endpoints.EndpointFor(uri) returns it");

        if (!SupportsRawMessageReading)
        {
            throw new NotSupportedException(
                $"The {GetType().Name} endpoint at {Uri} cannot read a raw payload as its listener would. Raw message " +
                "reading is supported by the Kafka, RabbitMQ, Azure Service Bus, Amazon SQS and NATS endpoints");
        }

        var envelope = mapRawMessage(runtime, payload, headers ?? NoHeaders);

        // The rules every received envelope goes through before the handler pipeline (MaybeWrapReceiver): the
        // endpoint's default message type and tenant, and any incoming rule configured on it
        foreach (var rule in RulesForIncoming()) rule.Modify(envelope);

        return envelope;
    }

    /// <summary>
    ///     GH-6688. Build the envelope the listener of this endpoint would build for a message with this body and these
    ///     headers, through the same envelope mapper and the same transport-specific steps. Override it together with
    ///     <see cref="SupportsRawMessageReading" />
    /// </summary>
    protected internal virtual Envelope mapRawMessage(IWolverineRuntime runtime, byte[] payload,
        IReadOnlyDictionary<string, string?> headers)
    {
        throw new NotSupportedException();
    }

    /// <summary>
    ///     GH-6688. The message in an envelope this endpoint's listener mapped, read as the handler pipeline reads it
    ///     (<see cref="HandlerPipeline.TryDeserializeEnvelope" />): the envelope's serializer, else the endpoint's one for
    ///     its content type, else the application's; then the message type by name among the types this application
    ///     handles. Where the pipeline would move the message to the error queue, this throws
    /// </summary>
    internal async ValueTask<object> ReadMessageFromAsync(Envelope envelope)
    {
        if (envelope.Message != null) return envelope.Message;

        var runtime = Runtime ?? throw new InvalidOperationException($"The endpoint {Uri} is not compiled yet");
        var options = runtime.Options;

        if (options.RequiredEncryptedListenerUris.Contains(Uri) &&
            envelope.ContentType != EncryptionHeaders.EncryptedContentType)
        {
            throw new EncryptionPolicyViolationException(envelope);
        }

        var serializer = envelope.Serializer ?? HandlerPipeline.SerializerFor(this, options, envelope);
        serializer.UnwrapEnvelopeIfNecessary(envelope);

        if (envelope.Message != null) return envelope.Message;

        if (envelope.Data == null)
        {
            throw new InvalidOperationException($"The listener at {Uri} mapped no message body from this payload");
        }

        if (envelope.MessageType.IsEmpty())
        {
            throw new InvalidOperationException(
                $"The listener at {Uri} cannot tell which message this payload is: it carries no message type header, and " +
                "the endpoint names no default message type. A raw listener names one with ReceiveRawJson<T>() or " +
                "DefaultIncomingMessage<T>()");
        }

        if (!options.HandlerGraph.TryFindMessageType(envelope.MessageType!, out var messageType))
        {
            throw new InvalidOperationException(
                $"The listener at {Uri} reads this payload as a '{envelope.MessageType}', but this application has no " +
                "handler for that message type, so the listener would not handle it");
        }

        if (options.IsEncryptionRequired(messageType) && envelope.ContentType != EncryptionHeaders.EncryptedContentType)
        {
            throw new EncryptionPolicyViolationException(envelope);
        }

        var message = serializer is IAsyncMessageSerializer asyncSerializer
            ? await asyncSerializer.ReadFromDataAsync(messageType, envelope).ConfigureAwait(false)
            : serializer.ReadFromData(messageType, envelope);

        if (message == null)
        {
            throw new InvalidOperationException(
                $"The listener at {Uri} could not read a {messageType.FullNameInCode()} from this payload");
        }

        // GH-6914. The type this endpoint declares is known to the handler graph whether or not it has a handler of its
        // own, so a polymorphic base reads as the subtype that does. The pipeline dispatches on the runtime type, and
        // one with no handler at all would not be handled, so say so here as before
        if (messageType == MessageType && options.HandlerGraph.HandlerFor(message.GetType(), this) == null)
        {
            throw new InvalidOperationException(
                $"The listener at {Uri} reads this payload as a '{message.GetType().FullNameInCode()}', but this application has no " +
                "handler for that message type, so the listener would not handle it");
        }

        return message;
    }
}
