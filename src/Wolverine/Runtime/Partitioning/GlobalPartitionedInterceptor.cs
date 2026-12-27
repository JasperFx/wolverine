using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Runtime.Partitioning;

/// <summary>
/// Wraps an IReceiver on non-paired external listeners to intercept messages
/// that match global partitioning rules and re-route them through Wolverine's
/// message routing for proper partition assignment.
/// </summary>
internal class GlobalPartitionedInterceptor : IReceiver, IHasQueueDepth, IReceiverWrapper
{
    private readonly IReceiver _inner;
    private readonly IWolverineRuntime _runtime;
    private readonly List<GlobalPartitionedMessageTopology> _topologies;
    private readonly ILogger _logger;
    private readonly ReRouteCoolDowns _coolDowns;

    // GH-6480. Every topology's bound when they all share one, which is nearly always, so the per-message lookup
    // is skipped
    private readonly TimeSpan? _uniformReRouteTimeout;

    // GH-7006. The listener's endpoint, whose TenantId tags every message it receives
    private readonly Endpoint? _endpoint;

    public GlobalPartitionedInterceptor(IReceiver inner, IWolverineRuntime runtime, Endpoint? endpoint = null)
    {
        _inner = inner;
        _runtime = runtime;
        _endpoint = endpoint;
        _topologies = runtime.Options.MessagePartitioning.GlobalPartitionedTopologies;
        _logger = runtime.LoggerFactory.CreateLogger<GlobalPartitionedInterceptor>();
        _coolDowns = runtime.Options.MessagePartitioning.ReRouteCoolDowns;

        var timeouts = _topologies.Select(x => x.ReRouteTimeoutLimit).Distinct().ToArray();
        _uniformReRouteTimeout = timeouts.Length switch
        {
            0 => GlobalPartitionedMessageTopology.DefaultReRouteTimeout,
            1 => timeouts[0],
            _ => null
        };
    }

    public IHandlerPipeline Pipeline => _inner.Pipeline;

    // GH-4188. ListeningAgent has to be able to see past this wrapper to the receiver that actually executes
    // messages -- otherwise everything behind it falls through EnqueueDirectlyAsync's type switch onto the throw,
    // and LatchReceiver silently latches nothing.
    public IReceiver Inner => _inner;

    // GH-4186. A pass-through wrapper has to pass the depth through too. Without this the wrapped receiver's
    // depth stopped at the wrapper and every endpoint in a global-partitioned topology reported a constant 0 --
    // which for a Buffered or Durable receiver also meant BackPressureAgent could never fire.
    public int QueueCount => _inner is IHasQueueDepth q ? q.QueueCount : 0;

    public DateTimeOffset? LastReceivedAt => (_inner as IHasQueueDepth)?.LastReceivedAt;

    // GH-4199: delegated for the same reason as QueueCount -- these wrappers NEST, so a partitioned receiver
    // behind both this and ReceiverWithRules needs every layer to pass the lane depths through.
    public PartitionedLaneDepth? LaneDepth => (_inner as IHasQueueDepth)?.LaneDepth;

    public async ValueTask ReceivedAsync(IListener listener, Envelope[] messages)
    {
        var passThrough = new List<Envelope>();

        foreach (var envelope in messages)
        {
            if (ShouldIntercept(envelope))
            {
                if (!await TryReRouteAsync(listener, envelope))
                {
                    passThrough.Add(envelope);
                }
            }
            else
            {
                passThrough.Add(envelope);
            }
        }

        if (passThrough.Count > 0)
        {
            await _inner.ReceivedAsync(listener, passThrough.ToArray());
        }
    }

    public async ValueTask ReceivedAsync(IListener listener, Envelope envelope)
    {
        if (ShouldIntercept(envelope))
        {
            if (await TryReRouteAsync(listener, envelope))
            {
                return;
            }
        }

        await _inner.ReceivedAsync(listener, envelope);
    }

    private async Task<bool> TryReRouteAsync(IListener listener, Envelope envelope)
    {
        try
        {
            // Ensure message is deserialized before re-publishing
            if (envelope.Message == null)
            {
                var result = await Pipeline.TryDeserializeEnvelope(envelope);
                if (result is not NullContinuation)
                {
                    // Deserialization failed, let the inner receiver handle it
                    // (it will apply normal error handling)
                    return false;
                }
            }

            // GH-7006. The endpoint's tenant tags every message its listener receives, through a rule the receiver
            // behind this interceptor runs. A re-routed message never reaches that receiver, so the tenant is applied
            // here, before routing reads it. It wins over the message's own tenant, as it does for a message handled
            // on this listener
            var endpointTenantId = _endpoint?.TenantId;
            if (endpointTenantId.IsNotEmpty())
            {
                envelope.TenantId = endpointTenantId;
            }

            // The bus is seeded with the inbound envelope so PropagateHeadersRule and
            // every other IMetadataRule.ApplyCorrelation impl can read the originator
            // when they enrich each outbound envelope — same shape as the publish path
            // inside a regular handler. Context-correlation field copying (CorrelationId,
            // ConversationId, TenantId, UserName, ParentId, SagaId) happens in the bus's
            // overridden TrackEnvelopeCorrelation via Envelope.CopyContextCorrelationFrom,
            // so we don't need to re-state any of those fields on DeliveryOptions here.
            // The routing layer itself reads GroupId and SagaId, given here, and TenantId,
            // which the bus carries.
            var options = new DeliveryOptions
            {
                GroupId = envelope.GroupId,

                // GH-7005. A message grouped by the saga id header, or for an actor, with no id member of its own is
                // placed by the saga id it came with. TrackEnvelopeCorrelation copies it onto the outgoing envelope
                // only after the message is routed, too late to pick the slot
                SagaId = envelope.SagaId,
            };

            // GH-6480. Route through the bus exactly as before -- correlation, metadata rules and all -- but
            // capture the routed envelopes instead of letting the bus send them, so the sends below can be
            // bounded and the warning on a timeout can name where each one was going.
            var bus = new RouteBus(_runtime, envelope) { CapturedOutgoing = new List<Envelope>() };

            using var activity = StartReRouteActivity(envelope);

            await bus.PublishAsync(envelope.Message!, options);

            var outgoing = bus.CapturedOutgoing;
            var timeout = reRouteTimeoutFor(envelope);

            if (timeout != Timeout.InfiniteTimeSpan && tryFindCoolingDestination(outgoing, out var cooling, out var until))
            {
                _logger.LogDebug(
                    "Deferring globally partitioned message {MessageType} ({EnvelopeId}) without re-routing it to {Destination}: a re-route on the {Transport} transport timed out recently, and re-routes to any slot on it are deferred at once until {Until}",
                    envelope.MessageType, envelope.Id, cooling, transportNameFor(cooling), until);

                await deferUntilAsync(listener, envelope, until);
                return true;
            }

            var clock = _runtime.DurabilitySettings.Clock;
            var started = clock.GetTimestamp();

            foreach (var outbound in outgoing)
            {
                // Captured before the send starts: a successful inline send may hand a pooled envelope back to the
                // pool, which resets it, and a send that times out is still running when the warning is written
                var destination = outbound.Destination;
                var agent = outbound.Sender;

                var sending = sendAsync(outbound);
                if (sending.IsCompletedSuccessfully) continue;

                if (timeout == Timeout.InfiniteTimeSpan)
                {
                    await sending;
                    continue;
                }

                var task = sending.AsTask();
                var remaining = timeout - clock.GetElapsedTime(started);
                if (!await completesWithinAsync(task, remaining, clock))
                {
                    var coolsUntil = abandonTimedOutSend(task, envelope, destination, agent, timeout, clock);
                    await deferUntilAsync(listener, envelope, coolsUntil);
                    return true;
                }

                // Completed in time, but possibly faulted: GH-6480's other half. Throwing here is what lets the
                // catch below defer the source instead of acking it
                await task;
            }

            await listener.CompleteAsync(envelope);
            return true;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error re-routing globally partitioned message {MessageType}",
                envelope.MessageType ?? envelope.Message?.GetType().Name ?? "unknown");
            await listener.DeferAsync(envelope);
            return true;
        }
    }

    /// <summary>
    /// GH-6480. The source delivery is acked once this returns, so a send that failed has to throw here rather than
    /// be handed to a background retry. An inline sending agent (NativeAck and Inline slots) is asked to send once
    /// and throw on failure. A durable agent has already written the envelope to the outbox when its
    /// StoreAndForwardAsync returns, which is the guarantee the ack needs; a buffered agent never offered one.
    /// </summary>
    private static ValueTask sendAsync(Envelope outbound)
    {
        return outbound.Sender is InlineSendingAgent inline
            ? new ValueTask(inline.SendOrThrowAsync(outbound))
            : outbound.StoreAndForwardAsync();
    }

    private static async Task<bool> completesWithinAsync(Task sending, TimeSpan remaining, TimeProvider clock)
    {
        if (remaining <= TimeSpan.Zero) return sending.IsCompleted;

        using var cancellation = new CancellationTokenSource();
#pragma warning disable VSTHRD003 // the send was started by TryReRouteAsync for exactly this wait
        var winner = await Task.WhenAny(sending, Task.Delay(remaining, clock, cancellation.Token));
#pragma warning restore VSTHRD003
        if (winner != sending) return false;

        await cancellation.CancelAsync();
        return true;
    }

    private TimeSpan reRouteTimeoutFor(Envelope envelope)
    {
        if (_uniformReRouteTimeout.HasValue) return _uniformReRouteTimeout.Value;

        // Topologies with different bounds that both claim this message: the most patient one wins, so a topology
        // that opted out of the bound is never cut short by another one's
        TimeSpan? bound = null;
        foreach (var topology in _topologies)
        {
            var matches = envelope.Message != null
                ? topology.Matches(envelope.Message.GetType())
                : topology.MatchesByMessageTypeName(envelope.MessageType);
            if (!matches) continue;

            var limit = topology.ReRouteTimeoutLimit;
            if (limit == Timeout.InfiniteTimeSpan) return limit;
            if (bound == null || limit > bound) bound = limit;
        }

        return bound ?? GlobalPartitionedMessageTopology.DefaultReRouteTimeout;
    }

    // GH-6480 follow-up: the cool-down is per TRANSPORT, keyed by the destination's scheme, which is one per
    // transport instance (a named broker has its own). A slot transport that does not answer is nearly always a
    // connection-level problem, so one timeout should spare every slot on it, not just the one that timed out
    private static string? transportKeyFor(Uri? destination) => destination?.Scheme;

    private string transportNameFor(Uri? destination)
    {
        return destination == null
            ? "unknown"
            : _runtime.Options.Transports.ForScheme(destination.Scheme)?.Name ?? destination.Scheme;
    }

    private bool tryFindCoolingDestination(List<Envelope> outgoing, out Uri? destination, out DateTimeOffset until)
    {
        var now = _runtime.DurabilitySettings.Clock.GetUtcNow();
        foreach (var outbound in outgoing)
        {
            var key = transportKeyFor(outbound.Destination);
            if (key != null && _coolDowns.IsCoolingDown(key, now, out until))
            {
                destination = outbound.Destination;
                return true;
            }
        }

        destination = null;
        until = default;
        return false;
    }

    // Returns the end of the cool-down it started, which is when the deferred source is worth trying again
    private DateTimeOffset abandonTimedOutSend(Task sending, Envelope source, Uri? destination, ISendingAgent? agent,
        TimeSpan timeout, TimeProvider clock)
    {
        var transport = transportNameFor(destination);
        var endpointName = agent?.Endpoint?.EndpointName ?? destination?.ToString() ?? "unknown";
        var messageType = source.MessageType ?? source.Message?.GetType().Name ?? "unknown";

        var coolsUntil = clock.GetUtcNow().Add(timeout);
        var key = transportKeyFor(destination);
        if (key != null)
        {
            _coolDowns.Start(key, coolsUntil);
        }

        _logger.LogWarning(
            "Re-routing globally partitioned message {MessageType} ({EnvelopeId}) to slot endpoint {Endpoint} at {Destination} on the {Transport} transport did not complete within {Timeout}. "
            + "The source message was deferred so the broker redelivers it, and re-routes to any slot on the {Transport} transport are deferred at once for the next {Timeout}. "
            + "Check that the {Transport} transport is reachable; GlobalPartitionedMessageTopology.ReRouteTimeout() changes the bound",
            messageType, source.Id, endpointName, destination, transport, timeout, transport, timeout, transport);

        _ = observeAbandonedSendAsync(sending, destination, messageType, source.Id);

        return coolsUntil;
    }

    /// <summary>
    /// GH-6482. Defer a source that cannot be re-routed before <paramref name="until" />, the end of the cool-down,
    /// without handing it straight back. A plain <see cref="IChannelCallback.DeferAsync" /> on RabbitMQ puts it back on
    /// the queue at once, so it bounced between the broker and this listener until the cool-down ended.
    /// </summary>
    /// <remarks>
    /// A listener with native scheduled redelivery redelivers it at <paramref name="until" />. A listener whose
    /// deliveries can be held (<see cref="ISupportDelayedRequeue" />) keeps it unsettled until then and defers it after.
    /// Every other listener defers it at once, as before. Not the durable inbox's scheduled retry: a scheduled inbox
    /// envelope is enqueued straight into the receiver behind this interceptor, so it would be handled on this node
    /// instead of being re-routed to its slot.
    /// </remarks>
    private async ValueTask deferUntilAsync(IListener listener, Envelope envelope, DateTimeOffset until)
    {
        var clock = _runtime.DurabilitySettings.Clock;
        var delay = until - clock.GetUtcNow();

        if (delay > TimeSpan.Zero)
        {
            if (capabilityOf<ISupportNativeScheduling>(listener, envelope) is { NativeSchedulingEnabled: true } native)
            {
                await native.MoveToScheduledUntilAsync(envelope, until);
                return;
            }

            if (capabilityOf<ISupportDelayedRequeue>(listener, envelope) != null)
            {
                _ = holdThenDeferAsync(listener, envelope, delay, clock);
                return;
            }
        }

        await listener.DeferAsync(envelope);
    }

    // The listener handed to the receiver, or the one the envelope says it came in on when that is a wrapper
    private static T? capabilityOf<T>(IListener listener, Envelope envelope) where T : class
    {
        return listener as T ?? envelope.Listener as T;
    }

    private async Task holdThenDeferAsync(IListener listener, Envelope envelope, TimeSpan delay, TimeProvider clock)
    {
        try
        {
            await Task.Delay(delay, clock, _runtime.Cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down: hand the delivery back now rather than hold it while the listener stops
        }

        try
        {
            await listener.DeferAsync(envelope).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The broker still has the unsettled delivery and redelivers it once the listener's channel goes away
            _logger.LogWarning(e,
                "Failed to defer globally partitioned message {MessageType} ({EnvelopeId}) after holding it for a re-route cool-down",
                envelope.MessageType, envelope.Id);
        }
    }

    // The transport's send takes no cancellation token, so a send that timed out keeps running. Watch it so its
    // failure is not an unobserved task exception, and so a late success ends the cool-down early
    private async Task observeAbandonedSendAsync(Task sending, Uri? destination, string messageType, Guid sourceId)
    {
        try
        {
#pragma warning disable VSTHRD003 // the abandoned send, started by TryReRouteAsync; watching it is the point
            await sending.ConfigureAwait(false);
#pragma warning restore VSTHRD003

            var key = transportKeyFor(destination);
            if (key != null)
            {
                _coolDowns.End(key);
            }

            _logger.LogInformation(
                "A re-route of globally partitioned message {MessageType} ({EnvelopeId}) to {Destination} completed after it had timed out. The source was deferred, so the slot may receive this message twice",
                messageType, sourceId, destination);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                "A re-route of globally partitioned message {MessageType} ({EnvelopeId}) to {Destination} failed after it had timed out. The source was deferred and is re-routed again when it is redelivered",
                messageType, sourceId, destination);
        }
    }

    private static Activity? StartReRouteActivity(Envelope envelope)
    {
        if (envelope.ParentId.IsEmpty())
        {
            return null;
        }

        return WolverineTracing.ActivitySource.StartActivity(
            "wolverine global-partitioning re-route",
            ActivityKind.Internal,
            envelope.ParentId);
    }

    public ValueTask DrainAsync() => _inner.DrainAsync();
    public void Dispose() => _inner.Dispose();

    private bool ShouldIntercept(Envelope envelope)
    {
        // If message is already deserialized, check the Type directly
        if (envelope.Message != null)
        {
            return _topologies.Any(t => t.Matches(envelope.Message.GetType()));
        }

        // For transports that haven't deserialized yet (e.g. Kafka),
        // check by message type name from envelope metadata/headers
        if (envelope.MessageType != null)
        {
            return _topologies.Any(t => t.MatchesByMessageTypeName(envelope.MessageType));
        }

        return false;
    }

    /// <summary>
    /// MessageBus subclass used only by the global-partitioning re-route path.
    /// Three responsibilities:
    /// <list type="number">
    ///   <item>Seed <see cref="MessageContext.Envelope"/> with the inbound envelope so
    ///   <see cref="IEnvelopeRule.ApplyCorrelation"/> implementations such as
    ///   <c>PropagateHeadersRule</c> see <c>originator.Envelope</c> when they enrich
    ///   the outbound envelopes — without this seed those rules short-circuit and the
    ///   <c>PropagateIncomingHeadersToOutgoing</c> allowlist is silently ignored for
    ///   globally-partitioned messages.</item>
    ///   <item>Take the inbound <c>TenantId</c>, so the rules that work out a group id,
    ///   and so an actor's identity, see it while the message is routed.
    ///   <see cref="MessageBus.TrackEnvelopeCorrelation"/> runs too late for them.</item>
    ///   <item>Override <see cref="MessageBus.TrackEnvelopeCorrelation"/> so each
    ///   re-routed outbound envelope inherits the inbound's full context-correlation
    ///   set (<c>CorrelationId</c>, <c>ConversationId</c>, <c>TenantId</c>,
    ///   <c>UserName</c>, <c>ParentId</c>, <c>SagaId</c>) via
    ///   <see cref="Envelope.CopyContextCorrelationFrom"/> — the same forwarding
    ///   semantics already used by <c>ScheduledSendEnvelopeHandler</c> for unwrapped
    ///   scheduled sends and by <c>TrackedSession.ReplayAll</c> for replayed envelopes.
    ///   The base <c>TrackEnvelopeCorrelation</c> only pulls <c>CorrelationId</c> /
    ///   <c>TenantId</c> / <c>UserName</c> from the bus's own properties and writes a
    ///   fresh <c>ParentId</c> from <c>Activity.Current</c>, which is the wrong shape
    ///   for a forwarded envelope: <c>ConversationId</c> would restart, <c>SagaId</c>
    ///   would drop, and the trace would re-root at the interceptor hop instead of
    ///   continuing the inbound's parent.</item>
    /// </list>
    /// </summary>
    private sealed class RouteBus : MessageBus
    {
        private readonly Envelope _inbound;

        public RouteBus(IWolverineRuntime runtime, Envelope inbound) : base(runtime)
        {
            _inbound = inbound;
            Envelope = inbound;

            // GH-6997. Set here because TrackEnvelopeCorrelation runs after the message is routed. The setter turns no
            // tenant into the default tenant, which grouping by tenant id would then pick up
            if (inbound.TenantId.IsNotEmpty())
            {
                TenantId = inbound.TenantId;
            }
        }

        internal override void TrackEnvelopeCorrelation(Envelope outbound, Activity? activity)
        {
            // Preserve any per-message Source override (e.g. CloudEvents producer
            // setting a spec-valid `source` URI) before the inherited copy stamps
            // the application service name as a default.
            if (outbound.Source.IsEmpty())
            {
                outbound.Source = Runtime.Options.ServiceName;
            }

            outbound.CopyContextCorrelationFrom(_inbound);

            // The copy brings back the tenant id as it was received, and the message was routed with it in the
            // application's casing. A broker per tenant is found by the tenant id on the envelope
            if (outbound.TenantId.IsNotEmpty())
            {
                outbound.TenantId = TenantId;
            }

            outbound.Store = Storage;
        }
    }
}
