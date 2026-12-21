using System.Diagnostics.CodeAnalysis;
using System.Text;
using JasperFx.Core;
using RabbitMQ.Client;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.RabbitMQ.Internal;

/// <summary>
/// Responsible for mapping incoming and outgoing Wolverine Envelope objects to the
/// Rabbit MQ IBasicProperties object. Custom implementations of this can be used
/// to create interoperability with non-Wolverine applications through Rabbit MQ
/// </summary>
public interface IRabbitMqEnvelopeMapper : IEnvelopeMapper<IReadOnlyBasicProperties, IBasicProperties>;

public class RabbitMqEnvelopeMapper : EnvelopeMapper<IReadOnlyBasicProperties, IBasicProperties>, IRabbitMqEnvelopeMapper
{
    // Inherits EnvelopeMapper<,>'s reflection-based property mapping (chunk B
    // #2753 annotated the base ctor as [RequiresDynamicCode] +
    // [RequiresUnreferencedCode]). Suppress at the leaf so the cascade
    // doesn't propagate through Endpoint.buildMapper (an abstract method
    // overridden by every transport-specific endpoint). AOT-clean apps
    // either supply their own IRabbitMqEnvelopeMapper or preserve the
    // closed EnvelopeMapper<IReadOnlyBasicProperties, IBasicProperties> via
    // TrimmerRootDescriptor. See AOT guide.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Inherits EnvelopeMapper<,> reflective property mapping; AOT consumers supply their own mapper or preserve the closed type. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Inherits EnvelopeMapper<,> reflective property mapping; AOT consumers supply their own mapper or preserve the closed type. See AOT guide.")]
    public RabbitMqEnvelopeMapper(Endpoint endpoint, IWolverineRuntime runtime) : base(endpoint)
    {
        MapProperty(x => x.CorrelationId!, (e, p) => e.CorrelationId = p.CorrelationId,
            (e, p) => p.CorrelationId = e.CorrelationId);
        MapProperty(x => x.ContentType!, (e, p) => e.ContentType = p.ContentType,
            (e, p) => p.ContentType = e.ContentType);

        Action<Envelope, IReadOnlyBasicProperties> readId = (e, props) =>
        {
            if (Guid.TryParse(props.MessageId, out var id))
            {
                e.Id = id;
            }
            else
            {
                // Might not be a real Guid coming from the outside world
                e.Id = SequentialGuid.NextPostgresOrder();
            }
        };

        MapProperty(x => x.Id, readId,
            (e, props) => props.MessageId = e.Id.ToString());

        // GH-6821. DeliverBy was set on the application's clock, so the time it has left is too: the clock the route
        // stamped on the envelope, else the runtime's (a mapper may be built without a runtime)
        var clock = runtime?.DurabilitySettings?.Clock ?? TimeProvider.System;
        MapProperty(x => x.DeliverBy!, (_, _) => { }, (e, props) =>
        {
            if (e.DeliverBy.HasValue)
            {
                var ttl = Convert.ToInt32(e.DeliverBy.Value.Subtract((e.Clock ?? clock).GetUtcNow()).TotalMilliseconds);
                props.Expiration = ttl.ToString();
            }
        });

        MapProperty(x => x.MessageType!, (e, props) => e.MessageType = props.Type,
            (e, props) => props.Type = e.MessageType);
    }

    // writeIncomingHeaders below copies every incoming header with the exact same conversion as
    // tryReadIncomingHeader (byte[] -> UTF8, else ToString), so the typed reserved-header readers
    // can reuse those already-decoded values instead of re-reading and re-decoding the raw header
    // dictionary per property (GH-3492, same seam as Kafka in GH-3490).
    protected override bool preferCopiedIncomingHeaders => true;

    protected override void writeOutgoingHeader(IBasicProperties outgoing, string key, string value)
    {
        outgoing.Headers![key] = value;
    }

    // TODO -- this needs to be open for customizations. See the NServiceBus interop
    protected override bool tryReadIncomingHeader(IReadOnlyBasicProperties incoming, string key, out string? value)
    {
        if (incoming.Headers == null)
        {
            value = null;
            return false;
        }

        if (incoming.Headers.TryGetValue(key, out var raw))
        {
            value = (raw is byte[] b ? Encoding.UTF8.GetString(b) : raw!.ToString())!;
            return true;
        }

        value = null;
        return false;
    }

    protected override void writeIncomingHeaders(IReadOnlyBasicProperties incoming, Envelope envelope)
    {
        if (incoming.Headers == null) return;
        foreach (var pair in incoming.Headers)
        {
            envelope.Headers[pair.Key] =
                pair.Value is byte[] b ? Encoding.UTF8.GetString(b) : pair.Value?.ToString();
        }
    }
}