using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Runtime.Deduplication;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.RemoteInvocation;
using Wolverine.Runtime.Scheduled;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Wolverine.Util;

namespace Wolverine.Runtime.Routing;

public class MessageRoute : IMessageRoute, IMessageInvoker
{
    private static ImHashMap<Type, IList<IEnvelopeRule>> _rulesByMessageType =
        ImHashMap<Type, IList<IEnvelopeRule>>.Empty;

    private readonly IReplyTracker _replyTracker;
    private readonly MessagePartitioningRules _partitioning;
    private readonly IWolverineRuntime _runtime;
    private protected readonly Endpoint _endpoint;

    /// <summary>
    /// GH-2966: construct the right MessageRoute shape for an endpoint. Transports that carry the reply
    /// in the same request/response exchange (HTTP) get <see cref="InlineReplyMessageRoute"/>, which reads
    /// the reply straight off the protocol response instead of the reply-tracker/listener round trip.
    /// The shape is chosen once here at routing-compile time, so there is no per-message branching.
    /// </summary>
    public static MessageRoute For(Type messageType, Endpoint endpoint, IWolverineRuntime runtime)
    {
        return endpoint is IInlineRequestReplyEndpoint
            ? new InlineReplyMessageRoute(messageType, endpoint, runtime)
            : new MessageRoute(messageType, endpoint, runtime);
    }

    // CloseAndBuildAs<IMessageSerializer> on typeof(IntrinsicSerializer<>) closes
    // over the runtime-resolved message type when the type implements
    // ISerializable. Same reflective shape as the IntrinsicSerializer.Write path
    // suppressed in chunk D (#2756) — apps in TypeLoadMode.Static pre-discover
    // their ISerializable message types into a registered IMessageSerializer
    // cache at bootstrap, so this constructor's miss path never fires at steady
    // state. The AOT publishing guide documents the migration story.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Closed generic resolved from runtime messageType; AOT consumers pre-register ISerializable serializers. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Closed generic resolved from runtime messageType; AOT consumers pre-register ISerializable serializers. See AOT guide.")]
    public MessageRoute(Type messageType, Endpoint endpoint, IWolverineRuntime runtime)
    {
        IsLocal = endpoint is LocalQueue;
        _replyTracker = runtime.Replies;
        _partitioning = runtime.Options.MessagePartitioning;

        _runtime = runtime;

        if (!WolverineSystemPart.WithinDescription)
        {
            // Might need to force it to build out the sending agent if this is the first time it's been used.
            // The agent is deliberately NOT captured here -- see the Sender property.
            _ = endpoint.Agent ?? runtime.Endpoints.GetOrBuildSendingAgent(endpoint.Uri) ?? throw new ArgumentOutOfRangeException(nameof(endpoint), $"Endpoint {endpoint.Uri} does not have an active sending agent. Message type: {messageType.FullNameInCode()}");
        }

        IsLocal = endpoint is LocalQueue;

        if (messageType.CanBeCastTo(typeof(ISerializable)))
        {
            // GH-4232: through the cache, never closing the generic here. IntrinsicSerializer seeds the
            // framework's own ISerializable types by direct construction because the reflective close
            // throws MissingMethodException under Native AOT -- and this route is built for
            // FailureAcknowledgement on any app with an external endpoint, so closing it here killed
            // every AOT-published app at startup.
            // GH-4720: an agent command is a list of agent URIs, which at cluster scale is both large and
            // extremely compressible (measured 3.9x-24x). The compressed form is a SEPARATE content type, so
            // the receiving node selects it by the content type on the envelope rather than by sniffing the
            // payload -- and a node too old to know that content type fails to find a serializer by name
            // instead of misparsing gzip bytes as UTF-8.
            Serializer = runtime.Options.Durability.CompressAgentCommands
                         && messageType.CanBeCastTo(typeof(IAgentCommand))
                ? CompressedIntrinsicSerializer.Instance
                : IntrinsicSerializer.Instance.SerializerFor(messageType);
        }
        else if (WolverineSystemPart.WithinDescription)
        {
            Serializer = endpoint.DefaultSerializer!;
        }
        else
        {
            Serializer = endpoint.DefaultSerializer ?? throw new ArgumentOutOfRangeException(nameof(endpoint), "No DefaultSerializer on endpoint " + endpoint.Uri + ", Message type: " + messageType.FullNameInCode());
        }

        Rules.AddRange(endpoint.OutgoingRules);

        // GH-4180 follow up. Explicitly configured deduplication rules go in FIRST so that an
        // application's own opts.MessageDeduplication registration wins over a [DeduplicationIdentity]
        // baked into a message contract it merely consumes -- the rules only fill an empty id, so
        // whichever runs first decides.
        Rules.AddRange(runtime.Options.MessageDeduplication.RulesFor(messageType));

        Rules.AddRange(RulesForMessageType(messageType));

        // GH-5537: opts.Tracing.StartNewLinkedTraceFor() rules, resolved once per route
        Rules.AddRange(runtime.Options.Tracing.RulesFor(messageType));

        MessageType = messageType;

        _endpoint = endpoint;

        _checkForProtobufAsJson = isGeneratedByProtoc(messageType) ? 1 : 0;
    }

    // 1 until the first message of a class generated by protoc went out as JSON, always 0 for every other message type
    private int _checkForProtobufAsJson;

    // By name, because Wolverine itself doesn't reference Google.Protobuf
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Only decides whether to log a warning; a trimmed interface means no warning.")]
    private static bool isGeneratedByProtoc(Type messageType)
    {
        return messageType.GetInterfaces().Any(x => x.FullName == "Google.Protobuf.IMessage");
    }

    /// <summary>
    ///     GH-7026. System.Text.Json writes a class generated by protoc, but reads it back without its repeated and map
    ///     fields, and nothing fails. Asked while sending rather than when the route is built, because routes are also
    ///     built for endpoints that the message type never goes to
    /// </summary>
    private void warnAboutProtobufAsJson(Envelope envelope)
    {
        if (envelope.Serializer is not SystemTextJsonSerializer json) return;

        // Never serialized
        if (_endpoint is LocalQueue { Mode: not EndpointMode.Durable }) return;

        // The application has its own way to write these classes as JSON
        if (json.Options.Converters.Any(x => x.CanConvert(MessageType))) return;

        if (Interlocked.Exchange(ref _checkForProtobufAsJson, 0) == 0) return;

        _runtime.Logger.LogWarning(
            "Message type {MessageType} is generated by protoc, but is sent to {Destination} as JSON. System.Text.Json can lose data of such a class without an error, repeated and map fields among it. Use the WolverineFx.Protobuf package and UseProtobufSerialization(), for the application or for this endpoint, on both sides",
            MessageType.FullNameInCode(), Uri);
    }

    public Uri Uri => _endpoint.Uri;

    /// <summary>
    ///     GH-6566. The endpoint this route sends to
    /// </summary>
    internal Endpoint Endpoint => _endpoint;

    public Type MessageType { get; }

    public bool IsLocal { get; }

    public IMessageSerializer Serializer { get; } = null!;
    /// <summary>
    ///     The sending agent for this route's endpoint, resolved on every read rather than captured once at
    ///     construction. GH-4868: the idle sending agent reaper (GH-1908) disposes the agent of any non-durable
    ///     endpoint that has been quiet for <see cref="DurabilitySettings.SendingAgentIdleTimeout" />, and
    ///     <c>EndpointCollection.RemoveSendingAgentAsync</c> clears <see cref="Endpoint.Agent" /> so the next use
    ///     rebuilds it (GH-3955). But this route is cached for the life of the process -- in
    ///     <see cref="Endpoint.Routes" /> and in <c>MessageRouterBase</c> -- so a captured agent outlived its own
    ///     disposal, and every later <c>InvokeAsync</c> through it (which is how every node agent command reaches
    ///     a peer's control queue) was posted onto a completed block and silently dropped. One null check per
    ///     read is the whole cost.
    /// </summary>
    public ISendingAgent Sender
    {
        get
        {
            var agent = _endpoint.Agent;
            if (agent != null)
            {
                return agent;
            }

            // Description mode never builds agents, and CreateForSending tolerates the null
            if (WolverineSystemPart.WithinDescription)
            {
                return null!;
            }

            return _runtime.Endpoints.GetOrBuildSendingAgent(_endpoint.Uri);
        }
    }

    public IList<IEnvelopeRule> Rules { get; } = new List<IEnvelopeRule>();

    public Task InvokeAsync(object message, MessageBus bus, CancellationToken cancellation = default,
        TimeSpan? timeout = null, DeliveryOptions? options = null)
    {
        return InvokeAsync<Acknowledgement>(message, bus, cancellation, timeout, options);
    }

    public IAsyncEnumerable<T> StreamAsync<T>(object message, MessageBus bus,
        CancellationToken cancellation = default,
        DeliveryOptions? options = null)
    {
        throw new NotSupportedException(
            $"StreamAsync is only supported for locally-handled messages. " +
            $"The message type '{message.GetType().FullNameInCode()}' is routed to a remote endpoint ({_endpoint.Uri}). " +
            $"Configure a local handler or use InvokeAsync<T> for remote request/reply.");
    }

    public Envelope CreateForSending(object message, DeliveryOptions? options, ISendingAgent localDurableQueue,
        WolverineRuntime runtime, string? topicName)
    {
        // GH-2897 defense-in-depth: a route can carry a null Sender if it was built during
        // description mode (WithinDescription) before the endpoint's sending agent existed.
        // Such routes are no longer cached, so this should never trip — but resolve the live
        // agent on demand rather than NRE inside the Envelope ctor (which dereferences
        // agent.Endpoint) if one ever reaches the send path.
        var sender = Sender ?? runtime.Endpoints.GetOrBuildSendingAgent(_endpoint.Uri)
            ?? throw new InvalidOperationException(
                $"Endpoint {_endpoint.Uri} does not have an active sending agent. Message type: {MessageType.FullNameInCode()}");

        // Pool the outgoing envelope when the sender's lifecycle is bounded —
        // i.e. inline-send agents that release the reference after the
        // synchronous send call returns. See wolverine#2955; AcquireOutgoingEnvelope
        // is a no-op (returns `new Envelope()`) for any other agent shape, so the
        // semantics here are unchanged for buffered / durable / local-queue routes.
        var envelope = runtime.AcquireOutgoingEnvelope(sender);

        // GH-6174 / GH-6821: the application's clock, so a time it scheduled from its own TimeProvider is judged by
        // that clock, a DeliverWithin rule counts from it, and SentAt is stamped from it
        var clock = runtime.DurabilitySettings.Clock;
        var utcNow = clock.GetUtcNow();
        envelope.Clock = clock;
        envelope.SentAt = utcNow;

        var destination = sender.Destination;
        envelope.Message = message;
        envelope.Sender = sender;
        envelope.Serializer = Serializer
            ?? (message is ISerializable ? IntrinsicSerializer.Instance : sender.Endpoint.DefaultSerializer);
        envelope.ContentType = envelope.Serializer?.ContentType;
        envelope.Destination = destination;
        envelope.ReplyUri = sender.ReplyUri?.MaybeCorrectScheme(destination.Scheme);
        envelope.TopicName = topicName;
        envelope.WireTap = _endpoint.WireTap;
        envelope.TenantId = options?.TenantId;
        envelope.GroupId = options?.GroupId;

        // GH-4484: a message grouped by the saga-id header needs its saga id before the group id is worked out.
        // DeliveryOptions.Override below stamps the same value again
        envelope.SagaId = options?.SagaId;

        // GH-4325: IsLocal is the ctor-computed answer to exactly this type test
        if (IsLocal)
        {
            envelope.Status = EnvelopeStatus.Incoming;
        }

        if (options != null && options.ContentType!.IsNotEmpty() && options.ContentType! != Serializer!.ContentType)
        {
            envelope.Serializer = runtime.Options.FindSerializer(options.ContentType);
            envelope.ContentType = envelope.Serializer.ContentType;
        }

        // Apply application wide message grouping policies after stamping any
        // explicit TenantId/GroupId from DeliveryOptions so partitioning can
        // make decisions on the final outgoing envelope metadata.
        envelope.GroupId = _partitioning.DetermineGroupId(envelope);

        // GH-4325: indexed loop — foreach over the IList-typed property boxes a List enumerator
        // per send, even when there are no rules at all (the common case)
        for (var i = 0; i < Rules.Count; i++)
        {
            Rules[i].Modify(envelope);
        }

        // Delivery options win
        options?.Override(envelope, utcNow);

        if (_checkForProtobufAsJson == 1)
        {
            warnAboutProtobufAsJson(envelope);
        }

        // Will need the topic persisted, see https://github.com/JasperFx/wolverine/issues/1100
        if (sender.Endpoint.RoutingType == RoutingMode.ByTopic && envelope.TopicName.IsEmpty())
        {
            envelope.TopicName = TopicRouting.DetermineTopicName(envelope);
        }

        if (envelope.IsScheduledForLater(utcNow))
        {
            if (IsLocal)
            {
                envelope.Status = EnvelopeStatus.Scheduled;
                envelope.OwnerId = TransportConstants.AnyNode;
                runtime.Logger.LogDebug("Envelope {EnvelopeId} ({MessageType}) marked as Scheduled for local execution at {Destination}", envelope.Id, envelope.MessageType, envelope.Destination);
            }
            else if (!sender.SupportsNativeScheduledSendFor(envelope, utcNow))
            {
                runtime.Logger.LogDebug("Envelope {EnvelopeId} ({MessageType}) wrapped for durable scheduled send to {Destination} (transport does not support native scheduling for this envelope)", envelope.Id, envelope.MessageType, envelope.Destination);
                return envelope.ForScheduledSend(localDurableQueue ?? throw new InvalidOperationException(
                    $"Unable to schedule a {MessageType.FullNameInCode()} message for later delivery to {envelope.Destination} because that transport does not support native scheduling and there is no local durable queue in Durability.Mode {runtime.Options.Durability.Mode}"));
            }
            else
            {
                runtime.Logger.LogDebug("Envelope {EnvelopeId} ({MessageType}) scheduled via native transport scheduling to {Destination}", envelope.Id, envelope.MessageType, envelope.Destination);
            }
        }
        else
        {
            envelope.OwnerId = runtime.Options.Durability.OutgoingOwnerId;
        }

        return envelope;
    }

    public MessageSubscriptionDescriptor Describe()
    {
        return new MessageSubscriptionDescriptor
        {
            // GH-4132: Serializer is only guaranteed non-null when this route was built outside of
            // description mode -- the constructor's WithinDescription branch deliberately accepts a
            // null DefaultSerializer from an endpoint the runtime never compiled. Describing a
            // topology must not be the thing that throws, so fall back the same way
            // WolverineDiagnosticsCommand does when it reads Serializer directly.
            ContentType = Serializer?.ContentType ?? _endpoint.DefaultSerializer?.ContentType ?? "application/json",
            Endpoint = _endpoint.Uri
        };
    }
        
    public Task<T> InvokeAsync<T>(object message, MessageBus bus,
        CancellationToken cancellation = default,
        TimeSpan? timeout = null, DeliveryOptions? options = null)
    {
        return RemoteInvokeAsync<T>(message, bus, cancellation, timeout, options);
    }

    internal async Task<T> RemoteInvokeAsync<T>(object message, MessageBus bus, CancellationToken cancellation,
        TimeSpan? timeout, DeliveryOptions? options, string? topicName = null)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        if (!bus.Runtime.Options.EnableRemoteInvocation)
        {
            throw new InvalidOperationException(
                $"Remote invocation is disabled in this application through the {nameof(WolverineOptions)}.{nameof(WolverineOptions.EnableRemoteInvocation)} value. Cannot invoke at requested endpoint {_endpoint.Uri}");
        }
        
        bus.Runtime.RegisterMessageType(typeof(T));

        timeout ??= bus.Runtime.Options.DefaultRemoteInvocationTimeout;

        var clock = bus.Runtime.DurabilitySettings?.Clock ?? TimeProvider.System;
        var envelope = new Envelope(message, Sender)
        {
            TenantId = options?.TenantId ?? bus.TenantId,
            TopicName = topicName,
            WireTap = _endpoint.WireTap,
            Clock = clock,

            // GH-7064. Stamped from the application's clock, as CreateForSending stamps a send (GH-6821)
            SentAt = clock.GetUtcNow()
        };
        
        options?.Override(envelope, clock.GetUtcNow());

        for (var i = 0; i < Rules.Count; i++)
        {
            Rules[i].Modify(envelope);
        }

        // GH-5537: an explicit DeliveryOptions.StartsNewLinkedTrace wins over a linked trace rule, even
        // on this path where the rules run after the delivery options
        if (options?.StartsNewLinkedTrace is { } startsNewLinkedTrace)
        {
            envelope.StartsNewLinkedTrace = startsNewLinkedTrace;
        }

        if (typeof(T) == typeof(Acknowledgement))
        {
            envelope.AckRequested = true;
        }
        else
        {
            envelope.ReplyRequested = typeof(T).ToMessageTypeName();
        }

        envelope.DeliverWithin = timeout.Value;
        envelope.Sender = Sender;

        @bus.TrackEnvelopeCorrelation(envelope, Activity.Current);
        
        // The request/reply envelope *must* use the envelope id for the conversation id
        // for proper tracking. See https://github.com/JasperFx/wolverine/issues/1176
        envelope.ConversationId = envelope.Id;

        return await sendAndAwaitReplyAsync<T>(envelope, bus, cancellation, timeout.Value).ConfigureAwait(false);
    }

    /// <summary>
    /// Send the request envelope and resolve the reply. The default (brokered) shape registers a
    /// <c>ReplyListener&lt;T&gt;</c> with the reply tracker and awaits the correlated reply envelope on the
    /// sender's listener loop. <see cref="InlineReplyMessageRoute"/> overrides this for transports whose
    /// protocol carries the reply in the same exchange (HTTP) — see GH-2966.
    /// </summary>
    protected virtual async Task<T> sendAndAwaitReplyAsync<T>(Envelope envelope, MessageBus bus,
        CancellationToken cancellation, TimeSpan timeout)
    {
        // GH-5016: the serverless modes start no listeners, so nothing would ever bring a brokered reply back, and
        // the caller would set off the remote handler and then wait out the whole timeout
        if (bus.Runtime.Options.Durability.Mode is DurabilityMode.Serverless or DurabilityMode.ServerlessWithOutbox)
        {
            throw new InvalidOperationException(
                $"Request/reply to {_endpoint.Uri} needs a listener to receive the reply, and DurabilityMode.{bus.Runtime.Options.Durability.Mode} runs no listeners. Use a transport that returns the reply in the same exchange, like Wolverine's HTTP transport, or send the message without waiting for a reply");
        }

        // GH-6792: with no reply-uri the receiver has nowhere to send the reply (MessageContext only answers an
        // envelope that carries one), so the caller would set off the remote handler and wait out the whole timeout
        if (envelope.ReplyUri == null)
        {
            throw new InvalidOperationException(NoReplyEndpointMessage(bus.Runtime.Options, _endpoint.Uri));
        }

        if (!_checkedForSharedReplyEndpoint)
        {
            _checkedForSharedReplyEndpoint = true;
            warnIfReplyEndpointIsShared(bus.Runtime);
        }

        var waiter = _replyTracker.RegisterListener<T>(envelope, cancellation, timeout);

        await Sender.EnqueueOutgoingAsync(envelope);

        return await waiter;
    }

    private bool _checkedForSharedReplyEndpoint;

    /// <summary>
    /// GH-6799. A transport with no reply endpoint of its own answers through one of the application's ordinary
    /// listeners. In Balanced mode every node of the application consumes that listener, so a reply reaches whichever
    /// node takes it, usually not the one waiting, and <c>InvokeAsync&lt;T&gt;()</c> times out now and then. Said once
    /// per route, the first time it is used for request/reply, rather than at every start-up of every application
    /// whose transport merely could be used that way
    /// </summary>
    private void warnIfReplyEndpointIsShared(IWolverineRuntime runtime)
    {
        if (runtime.Options.Durability.Mode != DurabilityMode.Balanced) return;

        try
        {
            var transport = runtime.Options.Transports.ForScheme(Sender.Destination.Scheme);
            var reply = transport?.ReplyEndpoint();
            if (!IsSharedReplyEndpoint(runtime.Options.Durability.Mode, reply, Sender.ReplyUri)) return;

            runtime.Logger.LogWarning(
                "Request/reply to {Destination} sends replies to {ReplyUri}, an application listener of the {Transport} transport that every node of this application consumes, not an endpoint for this node's replies alone. In DurabilityMode.Balanced a reply can reach another node, and the request then times out. Give the transport a reply endpoint per node, or mark a listener only this node consumes with UseForReplies()",
                Sender.Destination, reply!.Uri, transport!.Name);
        }
        catch (Exception e)
        {
            // Only advice; never the reason a request fails
            runtime.Logger.LogDebug(e, "Could not check the reply endpoint for {Destination}", Sender.Destination);
        }
    }

    /// <summary>
    /// GH-6799. True when <paramref name="reply"/>, the reply endpoint a sender stamps as <paramref name="senderReplyUri"/>,
    /// is an ordinary application listener that every node of a Balanced application consumes
    /// </summary>
    internal static bool IsSharedReplyEndpoint(DurabilityMode mode, Endpoint? reply, Uri? senderReplyUri)
    {
        return mode == DurabilityMode.Balanced && reply is { IsUsedForReplies: false, Role: EndpointRole.Application } &&
               reply.Uri == senderReplyUri;
    }

    /// <summary>
    /// GH-6792. Why request/reply to <paramref name="destination"/> cannot work, and what the transport says would fix it
    /// </summary>
    internal static string NoReplyEndpointMessage(WolverineOptions options, Uri destination)
    {
        var transport = options.Transports.ForScheme(destination.Scheme);
        var name = transport?.Name ?? destination.Scheme;

        var advice = transport is IDescribeReplyEndpointSetup describer
            ? describer.DescribeHowToEnableReplies()
            : $"Configure a {name} listener for this node and mark it with UseForReplies()";

        return
            $"Request/reply to {destination} needs a reply endpoint on the {name} transport, and this node has none, so the receiver could never send the reply back. {advice}. Or send the message without waiting for a reply";
    }

    public static IEnumerable<IEnvelopeRule> RulesForMessageType(Type type)
    {
        if (_rulesByMessageType.TryFind(type, out var rules))
        {
            return rules;
        }

        rules = type.GetAllAttributes<ModifyEnvelopeAttribute>().OfType<IEnvelopeRule>().ToList();

        // GH-4180 follow up. [DeduplicationIdentity] is not a ModifyEnvelopeAttribute because it is
        // valid on a member as well as on the message type, and a member attribute is never seen by
        // the type level scan above.
        var deduplication = DeduplicationIdentity.TryFindRule(type);
        if (deduplication != null)
        {
            rules.Add(deduplication);
        }

        // GH-5537: the marker interface is the interface flavor of [StartsNewLinkedTrace]
        if (type.CanBeCastTo<IStartsNewLinkedTrace>() && !rules.OfType<StartsNewLinkedTraceAttribute>().Any())
        {
            rules.Add(StartsNewLinkedTraceRule.Instance);
        }

        _rulesByMessageType = _rulesByMessageType.AddOrUpdate(type, rules);

        return rules;
    }

    public override string ToString()
    {
        return $"Send to {Sender.Destination}";
    }
}

/// <summary>
/// GH-2966: <see cref="MessageRoute"/> for transports that carry the reply in the same request/response
/// exchange (e.g. HTTP). <c>InvokeAsync&lt;T&gt;</c> reads the reply straight off the protocol response —
/// no <c>ReplyListener&lt;T&gt;</c>, no listener loop on the sender, no cross-loop
/// <c>TaskCompletionSource</c>. Selected at routing-compile time by <see cref="MessageRoute.For"/> when
/// the endpoint implements <see cref="IInlineRequestReplyEndpoint"/>, so there is no per-message branching.
/// </summary>
internal class InlineReplyMessageRoute : MessageRoute
{
    private static readonly string _failureAckTypeName = typeof(FailureAcknowledgement).ToMessageTypeName();
    private readonly IInlineRequestReplyEndpoint _inline;

    public InlineReplyMessageRoute(Type messageType, Endpoint endpoint, IWolverineRuntime runtime)
        : base(messageType, endpoint, runtime)
    {
        _inline = (IInlineRequestReplyEndpoint)endpoint;
    }

    protected override async Task<T> sendAndAwaitReplyAsync<T>(Envelope envelope, MessageBus bus,
        CancellationToken cancellation, TimeSpan timeout)
    {
        envelope.Serializer ??= Serializer;
        var reply = await _inline.InvokeRemoteAsync(envelope, bus.Runtime, cancellation).ConfigureAwait(false);
        return completeReply<T>(reply, bus.Runtime);
    }

    // Translate the reply envelope read straight off the transport response into the caller's T,
    // preserving the brokered request/reply semantics — a receiver handler failure comes back as a
    // FailureAcknowledgement and is rethrown as WolverineRequestReplyException.
    private T completeReply<T>(Envelope reply, IWolverineRuntime runtime)
    {
        if (reply.Message is FailureAcknowledgement directAck)
        {
            throw new WolverineRequestReplyException(directAck.Message);
        }

        if (reply.MessageType == _failureAckTypeName)
        {
            var ack = (FailureAcknowledgement)IntrinsicSerializer.Instance.ReadFromData(typeof(FailureAcknowledgement), reply);
            throw new WolverineRequestReplyException(ack.Message);
        }

        if (typeof(T) == typeof(Acknowledgement))
        {
            return (T)(object)new Acknowledgement { RequestId = reply.ConversationId };
        }

        if (reply.Message is T alreadyTyped)
        {
            return alreadyTyped;
        }

        var serializer = reply.ContentType.IsNotEmpty()
            ? runtime.Options.FindSerializer(reply.ContentType)
            : Serializer;

        var message = serializer.ReadFromData(typeof(T), reply);
        if (message is T typed)
        {
            return typed;
        }

        throw new WolverineRequestReplyException(
            $"Inline request/reply to {Uri} returned a '{reply.MessageType}' reply that could not be read as {typeof(T).FullNameInCode()}");
    }
}
