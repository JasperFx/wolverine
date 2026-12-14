using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Core;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports.Tcp;

namespace Wolverine;

public sealed partial class WolverineOptions
{
    private readonly IDictionary<string, IMessageSerializer>
        _serializers = new Dictionary<string, IMessageSerializer>();

    private IMessageSerializer? _defaultSerializer;

    /// <summary>
    /// Maximum number of envelopes accepted in a single inbound batch payload
    /// (HTTP batch endpoint, TCP wire protocol, Pub/Sub batch, etc.). Defaults
    /// to 1000. Raise this for high-throughput batch consumers that legitimately
    /// move batches larger than the default.
    /// </summary>
    public int MaxIncomingEnvelopeBatchSize { get; set; }
        = EnvelopeReaderLimits.Default.MaxBatchSize;

    /// <summary>
    /// Maximum size in bytes of an individual envelope's payload data segment.
    /// Defaults to 4 MiB. Raise this if you legitimately move large payloads
    /// (e.g. embedded blobs) over the wire protocol.
    /// </summary>
    public int MaxIncomingEnvelopeDataSize { get; set; }
        = EnvelopeReaderLimits.Default.MaxDataSize;

    /// <summary>
    /// Maximum number of headers an inbound envelope may declare. Defaults to
    /// 128. Headers are key/value string pairs read off the wire; the cap
    /// prevents an attacker-controlled count from driving an unbounded loop
    /// of small allocations.
    /// </summary>
    public int MaxIncomingEnvelopeHeaderCount { get; set; }
        = EnvelopeReaderLimits.Default.MaxHeaderCount;

    /// <summary>
    /// Maximum total byte size of a single inbound TCP transport frame
    /// (one batch of envelopes). Defaults to 32 MiB. The TCP receive path
    /// reads a 4-byte length prefix and allocates that many bytes before
    /// individual envelope contents are parsed; the cap prevents an
    /// attacker-controlled length from driving a multi-gigabyte allocation
    /// before the per-envelope guards can fire.
    /// </summary>
    public int MaxIncomingTcpFrameSize { get; set; } = WireProtocol.DefaultMaxFrameSize;

    /// <summary>
    ///     GH-6566. In <see cref="JasperFx.CodeGeneration.TypeLoadMode.Static" /> with reflection-based System.Text.Json
    ///     turned off (<see cref="JsonSerializer.IsReflectionEnabledByDefault" /> is false, as in every Native AOT
    ///     publish), fail at startup with a <see cref="MissingJsonTypeInfoException" /> listing every type that
    ///     Wolverine reads or writes as JSON and that has no <c>JsonTypeInfo</c> in the resolvers configured for it:
    ///     Wolverine.Http request and response bodies, the ProblemDetails shapes Wolverine.Http writes, and message
    ///     types sent, persisted or received with the <see cref="SystemTextJsonSerializer" />. Without the check each
    ///     one fails at runtime instead, on the first request or message that needs it. Default <c>true</c>; does
    ///     nothing in any other mode.
    /// </summary>
    public bool AssertAllJsonTypeInfoExists { get; set; } = true;

    /// <summary>
    ///     Testing hook for <see cref="AssertAllJsonTypeInfoExists" />: run the check whatever the code generation mode
    ///     and <see cref="JsonSerializer.IsReflectionEnabledByDefault" /> are, which a JIT test host cannot change
    /// </summary>
    internal bool AssertJsonTypeInfoInAnyModeForTesting { get; set; }

    /// <summary>
    ///     Override or get the default message serializer for the application. The default is
    ///     <see cref="SystemTextJsonSerializer"/> (wired in the <see cref="WolverineOptions"/>
    ///     constructor via <see cref="UseSystemTextJsonForSerialization(Action{JsonSerializerOptions}?)"/>). To restore the
    ///     5.x-and-earlier Newtonsoft.Json default, install the
    ///     <c>WolverineFx.Newtonsoft</c> package and call its
    ///     <c>UseNewtonsoftForSerialization()</c> extension method. As of Wolverine 6.0
    ///     the Newtonsoft surface lives in a separate NuGet package; see the
    ///     migration guide.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public IMessageSerializer DefaultSerializer
    {
        get
        {
            return _defaultSerializer ??=
                _serializers.Values.FirstOrDefault(x => x.ContentType == EnvelopeConstants.JsonContentType) ??
                _serializers.Values.First();
        }
        set
        {
            if (value == null)
            {
                throw new InvalidOperationException("The DefaultSerializer cannot be null");
            }

            _serializers[value.ContentType] = value;
            _defaultSerializer = value;
        }
    }

    public IMessageSerializer DetermineSerializer(Envelope envelope)
    {
        if (envelope.ContentType.IsEmpty())
        {
            return DefaultSerializer;
        }

        if (_serializers.TryGetValue(envelope.ContentType, out var serializer))
        {
            return serializer;
        }

        return DefaultSerializer;
    }

    /// <summary>
    ///     Use System.Text.Json as the default JSON serialization with optional configuration
    /// </summary>
    /// <param name="configuration"></param>
    public void UseSystemTextJsonForSerialization(Action<JsonSerializerOptions>? configuration = null)
    {
        var options = SystemTextJsonSerializer.DefaultOptions();

        configuration?.Invoke(options);

        var serializer = new SystemTextJsonSerializer(options);

        if (_defaultSerializer?.ContentType == "application/json")
        {
            _defaultSerializer = serializer;
        }
        else
        {
            _defaultSerializer ??= serializer;
        }

        _serializers[serializer.ContentType] = serializer;
    }

    /// <summary>
    ///     Use System.Text.Json as the default JSON serialization, resolving message type metadata
    ///     from a source generated <see cref="JsonSerializerContext"/> instead of reflection. The
    ///     serializer then calls the <c>JsonTypeInfo</c> overloads of <see cref="JsonSerializer"/>,
    ///     which is the trim and Native AOT safe path. Every message type sent or received through
    ///     the default serializer must be declared on the context with <c>[JsonSerializable]</c>;
    ///     a message type the context does not know fails serialization with a
    ///     <see cref="NotSupportedException"/>. To fall back to reflection for undeclared types,
    ///     combine resolvers in <paramref name="configuration"/>, e.g.
    ///     <c>o.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver())</c>.
    /// </summary>
    /// <param name="context">The source generated context covering the application's message types</param>
    /// <param name="configuration">Optional further configuration of the serializer options</param>
    public void UseSystemTextJsonForSerialization(JsonSerializerContext context,
        Action<JsonSerializerOptions>? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        UseSystemTextJsonForSerialization(options =>
        {
            options.TypeInfoResolver = context;
            configuration?.Invoke(options);
        });
    }

    internal IMessageSerializer FindSerializer(string contentType)
    {
        if (_serializers.TryGetValue(contentType, out var serializer))
        {
            return serializer;
        }

        throw new ArgumentOutOfRangeException(nameof(contentType));
    }

    /// <summary>
    /// Try to resolve a previously-registered serializer by its content-type.
    /// Returns null when the content-type is missing, or when no serializer is registered under it.
    /// </summary>
    internal IMessageSerializer? TryFindSerializer(string? contentType)
    {
        // Same guard as Endpoint.TryFindSerializer, which delegates here as its fallback. Without it
        // the dictionary lookup throws ArgumentNullException on an envelope that carries no content
        // type, which is not something a Try* method should do to its caller.
        if (contentType.IsEmpty())
        {
            return null;
        }

        if (_serializers.TryGetValue(contentType, out var s))
        {
            return s;
        }

        return null;
    }

    /// <summary>
    ///     Register an alternative serializer with this Wolverine application
    /// </summary>
    /// <param name="serializer"></param>
    public void AddSerializer(IMessageSerializer serializer)
    {
        _serializers[serializer.ContentType] = serializer;
    }
}
