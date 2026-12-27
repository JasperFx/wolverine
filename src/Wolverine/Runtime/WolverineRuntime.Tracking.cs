using System.Diagnostics;
using System.Diagnostics.Metrics;
using ImTools;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Logging;
using Wolverine.Persistence;
using Wolverine.Runtime.Metrics;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace Wolverine.Runtime;

public sealed partial class WolverineRuntime : IMessageTracker
{
    public const int SentEventId = 100;
    public const int ReceivedEventId = 101;
    public const int NoHandlerEventId = 106;
    public const int NoRoutesEventId = 107;
    public const int MovedToErrorQueueId = 108;
    public const int UndeliverableEventId = 108;
    public const int RescheduledEventId = 109;

    // GH-5146: these templates log the envelope's message type name and id, not the Envelope itself, so an
    // emitted entry no longer pays for Envelope.ToString()'s string concatenation (and a structured log
    // provider no longer captures the whole Envelope as a property value)
    private static readonly Action<ILogger, string, Guid, Exception?> _movedToErrorQueue;
    // A requeue or reschedule is the retry of a failed attempt, so it logs at the chain's FailureLogLevel (GH-5043) like
    // the failed attempt itself: one template per level
    private static readonly Action<ILogger, string, Guid, Exception?>[] _rescheduled =
        new Action<ILogger, string, Guid, Exception?>[(int)LogLevel.Critical + 1];
    private static readonly Action<ILogger, string?, string, Guid, string, Exception?> _noHandler;
    private static readonly Action<ILogger, string, Guid, Exception?> _noRoutes;
    private static readonly Action<ILogger, string, Guid, Exception?> _noRoutesForEvent;
    private static readonly Action<ILogger, string, string, Guid, string, string, Exception?> _received;
    private static readonly Action<ILogger, string, string, Guid, string, Exception?> _sent;
    private static readonly Action<ILogger, string, Guid, Exception?> _undeliverable;
    private readonly Counter<int> _deadLetterQueueCounter;
    private readonly Histogram<double> _effectiveTime;
    private readonly Histogram<double> _executionCounter;
    private readonly Counter<int> _failureCounter;
    private readonly Counter<int> _receivedCounter;
    private readonly Counter<int> _sentCounter;
    private readonly Counter<int> _successCounter;
    private readonly Counter<int> _deduplicationOutcomes;

    static WolverineRuntime()
    {
        _sent = LoggerMessage.Define<string, string, Guid, string>(LogLevel.Debug, SentEventId,
            "{CorrelationId}: Enqueued for sending {Name}#{Id} to {Destination}");

        _received = LoggerMessage.Define<string, string, Guid, string, string>(LogLevel.Debug, ReceivedEventId,
            "{CorrelationId}: Received {Name}#{Id} at {Destination} from {ReplyUri}");

        _noHandler = LoggerMessage.Define<string?, string, Guid, string>(LogLevel.Information, NoHandlerEventId,
            "{CorrelationId}: No known handler for {Name}#{Id} from {ReplyUri}");

        _noRoutes = LoggerMessage.Define<string, Guid>(LogLevel.Information, NoRoutesEventId,
            "No routes can be determined for {Name}#{Id}");

        // GH-6674: an event-store event published to Wolverine -- what UseFastEventForwarding does with every event
        // a session appends -- usually has no handler, and that is not news: most appended events are only ever
        // read by projections. Debug, and named for the event type rather than the store's Event<T> wrapper
        _noRoutesForEvent = LoggerMessage.Define<string, Guid>(LogLevel.Debug, NoRoutesEventId,
            "No routes can be determined for event {Name}#{Id}");

        for (var level = LogLevel.Trace; level <= LogLevel.Critical; level++)
        {
            _rescheduled[(int)level] = LoggerMessage.Define<string, Guid>(level, RescheduledEventId,
                "Envelope {Name}#{Id} was rescheduled to queue");
        }

        _movedToErrorQueue = LoggerMessage.Define<string, Guid>(LogLevel.Error, MovedToErrorQueueId,
            "Envelope {Name}#{Id} was moved to the error queue");

        _undeliverable = LoggerMessage.Define<string, Guid>(LogLevel.Information, UndeliverableEventId,
            "Discarding {Name}#{Id}");
    }

    internal TrackedSession? ActiveSession { get; set; }

    /// <summary>
    ///     GH-4931. Record one event-store session's committed streams against the active tracked session, if
    ///     there is one, attributed to the message <paramref name="context" /> was handling.
    /// </summary>
    /// <param name="store">GH-4977: the event store the session belongs to, when the integration can say.</param>
    internal void RecordAppendedEvents(MessageContext context, IReadOnlyList<StreamAction> streams,
        JasperFx.Events.EventStoreIdentity? store = null)
    {
        if (streams.Count == 0) return;
        ActiveSession?.RecordAppendedEvents(new AppendedEvents(context.Envelope, _serviceName, streams)
        {
            Store = store,
            TenantId = context.TenantId
        });
    }

    /// <summary>
    ///     GH-5385. Record the streams an event-store session committed that Wolverine did not open -- a Razor page's,
    ///     a Minimal API's or a controller's own injected session -- against the active tracked session, if there is
    ///     one. No envelope: it is not a message's commit.
    /// </summary>
    internal void RecordAppendedEventsOutsideAMessage(IReadOnlyList<StreamAction> streams,
        JasperFx.Events.EventStoreIdentity? store, string? tenantId)
    {
        // GH-5683. Read once: a tracked session on a shared host can end on another thread between a check and a
        // second read, and this runs inside the application's own SaveChangesAsync()
        var session = ActiveSession;
        if (streams.Count == 0 || session is null) return;
        if (Tracking.ConcurrentAppends.InsideConcurrentAppend.Value) return;

        session.RecordAppendedEvents(new AppendedEvents(null, _serviceName, streams)
        {
            Store = store,
            TenantId = tenantId
        });
    }

    /// <summary>
    ///     GH-4940. Record one Dynamic Consistency Boundary load against the active tracked session, if there is
    ///     one, attributed to the message <paramref name="context" /> was handling.
    /// </summary>
    internal void RecordLoadedBoundary(MessageContext context, Type modelType, EventTagQuery query)
        => ActiveSession?.RecordLoadedBoundary(new LoadedBoundary(context.Envelope, _serviceName, modelType, query));

    /// <summary>
    /// Build the metric tag set for an envelope: the standard tags (message.type + message.destination +
    /// tenant.id + any custom SetMetricsTag values) plus the <c>source</c> service-name tag. The
    /// <c>source</c> tag is added to *every* instrument (GH-3221) so a shared metrics backend that scrapes
    /// many services can slice each series per service.
    /// </summary>
    /// <remarks>
    /// GH-5146: building the tags allocates (message type, destination string, tenant, custom tags, source
    /// overflow the TagList's inline slots), so every caller checks the instrument's <c>Enabled</c> first and
    /// builds the set at most once per tracking call. With no listener attached, no tags are built at all.
    /// </remarks>
    private TagList metricTags(Envelope envelope)
    {
        var tags = envelope.ToMetricsHeaders();
        tags.Add(MetricsConstants.SourceKey, _serviceName);
        return tags;
    }

    /// <summary>
    /// GH-6343. The tags of the execution time, succeeded, failed and dead letter instruments: <see cref="metricTags" />,
    /// plus the actor alias when an actor handled the message, so latency and failures can be read per actor type and
    /// message type. Never the actor id or its tenant, which would be unbounded
    /// </summary>
    private TagList handledTags(Envelope envelope)
    {
        var tags = metricTags(envelope);
        if (Wolverine.Actors.ActorIdentity.AliasOf(envelope.ActorId) is { } alias)
        {
            tags.Add(MetricsConstants.ActorAliasKey, alias);
        }

        return tags;
    }

    internal void RecordDeduplicationOutcome(Envelope? envelope, DeduplicatedExecutionOutcome outcome,
        string handlerType)
    {
        var (value, eventName) = outcome switch
        {
            DeduplicatedExecutionOutcome.Claimed => ("claimed", WolverineTracing.DeduplicationClaimed),
            DeduplicatedExecutionOutcome.Duplicate => ("duplicate", WolverineTracing.DeduplicationDuplicate),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
        };

        if (_deduplicationOutcomes.Enabled)
        {
            _deduplicationOutcomes.Add(1, new TagList
            {
                { MetricsConstants.DeduplicationOutcomeKey, value },
                { MetricsConstants.MessageTypeKey, envelope?.MessageType },
                { MetricsConstants.MessageHandlerKey, handlerType },
                { MetricsConstants.SourceKey, _serviceName }
            });
        }

        WolverineTracing.MessageActivity(envelope)?.AddEvent(new ActivityEvent(eventName));
    }

    public void Sent(Envelope envelope)
    {
        if (_sentCounter.Enabled)
        {
            _sentCounter.Add(1, metricTags(envelope));
        }

        if (Options.Metrics.Mode != WolverineMetricsMode.SystemDiagnosticsMeter
            && envelope.MessageType.IsNotEmpty()
            && !IsSystemEndpoint(envelope.Destination))
        {
            var accumulator = _accumulator.Value.FindAccumulator(envelope.MessageType!, envelope.Destination!);
            accumulator.EntryPoint.Post(new RecordSent(envelope.TenantId!, _serviceName));
        }

        ActiveSession?.MaybeRecord(MessageEventType.Sent, envelope, _serviceName, _uniqueNodeId);
        _sent(Logger, envelope.CorrelationId!, envelope.GetMessageTypeName(), envelope.Id,
            envelope.Destination?.ToString() ?? string.Empty,
            null);

        fireWireTapSuccess(envelope);
    }

    public void Received(Envelope envelope)
    {
        var isExternal = IsExternalDestination(envelope.Destination);

        if (isExternal && _receivedCounter.Enabled)
        {
            _receivedCounter.Add(1, metricTags(envelope));
        }

        if (isExternal && Options.Metrics.Mode != WolverineMetricsMode.SystemDiagnosticsMeter
            && envelope.MessageType.IsNotEmpty()
            && !IsSystemEndpoint(envelope.Destination))
        {
            var accumulator = _accumulator.Value.FindAccumulator(envelope.MessageType!, envelope.Destination!);
            accumulator.EntryPoint.Post(new RecordReceived(envelope.TenantId!, _serviceName));
        }

        ActiveSession?.Record(MessageEventType.Received, envelope, _serviceName, _uniqueNodeId);
        _received(Logger, envelope.CorrelationId!, envelope.GetMessageTypeName(), envelope.Id,
            envelope.Destination?.ToString() ?? string.Empty,
            envelope.ReplyUri?.ToString() ?? string.Empty, null);
    }

    public void ExecutionStarted(Envelope envelope)
    {
        envelope.StartTiming();
        ActiveSession?.Record(MessageEventType.ExecutionStarted, envelope, _serviceName, _uniqueNodeId);
    }

    public void ExecutionFinished(Envelope envelope)
    {
        ExecutionFinished(envelope, envelope.StopTiming());
    }

    // GH-5944: the Hybrid tracker stops the envelope's timer once and hands the same elapsed time to
    // both the OpenTelemetry instruments here and its own CritterWatch accumulator
    internal void ExecutionFinished(Envelope envelope, double time)
    {
        if (time >= 0 && _executionCounter.Enabled)
        {
            _executionCounter.Record(time, handledTags(envelope));
        }

        ActiveSession?.Record(MessageEventType.ExecutionFinished, envelope, _serviceName, _uniqueNodeId);
    }

    public void ExecutionFinished(Envelope envelope, Exception exception)
    {
        ExecutionFinished(envelope, exception, envelope.StopTiming());
    }

    internal void ExecutionFinished(Envelope envelope, Exception exception, double time)
    {
        var recordTime = time >= 0 && _executionCounter.Enabled;

        // One tag set serves both instruments; the exception type is only added for the failure counter
        if (recordTime || _failureCounter.Enabled)
        {
            var tags = handledTags(envelope);
            if (recordTime)
            {
                _executionCounter.Record(time, tags);
            }

            if (_failureCounter.Enabled)
            {
                // GH-6448: the full name, as OpenTelemetry's exception.type convention and the fault publish and actor
                // load failure counters have it
                tags.Add(MetricsConstants.ExceptionType, exception.GetType().FullName ?? exception.GetType().Name);
                _failureCounter.Add(1, tags);
            }
        }

        // GH-7033. The record of a failed execution carries its exception. An invoked message gets no MessageFailed
        // record, so this is the only place a tracked session learns that its handler threw
        ActiveSession?.Record(MessageEventType.ExecutionFinished, envelope, _serviceName, _uniqueNodeId, exception);
    }

    public void MessageSucceeded(Envelope envelope)
    {
        var recordCount = _successCounter.Enabled;
        var recordEffectiveTime = _effectiveTime.Enabled;
        var tags = recordCount || recordEffectiveTime ? handledTags(envelope) : default;
        if (recordCount)
        {
            _successCounter.Add(1, tags);
        }

        // An unset SentAt makes now - SentAt a ~56-year garbage figure; skip the effective-time
        // recording rather than publish it (CritterWatch#880's arithmetic half)
        if (envelope.SentAt == default)
        {
            ActiveSession?.Record(MessageEventType.MessageSucceeded, envelope, _serviceName, _uniqueNodeId);
            fireWireTapSuccess(envelope);
            return;
        }

        var time = DurabilitySettings.Clock.GetUtcNow().Subtract(envelope.SentAt.ToUniversalTime()).TotalMilliseconds;
        if (recordEffectiveTime)
        {
            _effectiveTime.Record(time, tags);
        }

        if (Options.Metrics.Mode != WolverineMetricsMode.SystemDiagnosticsMeter
            && envelope.MessageType.IsNotEmpty()
            && !IsSystemEndpoint(envelope.Destination))
        {
            var accumulator = _accumulator.Value.FindAccumulator(envelope.MessageType!, envelope.Destination!);
            accumulator.EntryPoint.Post(new RecordEffectiveTime(time, envelope.TenantId!));
        }

        ActiveSession?.Record(MessageEventType.MessageSucceeded, envelope, _serviceName, _uniqueNodeId);

        fireWireTapSuccess(envelope);
    }

    public void MessageFailed(Envelope envelope, Exception ex)
    {
        var recordCount = _deadLetterQueueCounter.Enabled;
        var recordEffectiveTime = _effectiveTime.Enabled;
        var tags = recordCount || recordEffectiveTime ? handledTags(envelope) : default;
        if (recordCount)
        {
            _deadLetterQueueCounter.Add(1, tags);
        }

        // Same unset-SentAt guard as MessageSucceeded (CritterWatch#880's arithmetic half)
        if (envelope.SentAt == default)
        {
            ActiveSession?.Record(MessageEventType.MessageFailed, envelope, _serviceName, _uniqueNodeId, ex);
            fireWireTapFailure(envelope, ex);
            return;
        }

        var time = DurabilitySettings.Clock.GetUtcNow().Subtract(envelope.SentAt.ToUniversalTime()).TotalMilliseconds;
        if (recordEffectiveTime)
        {
            _effectiveTime.Record(time, tags);
        }

        if (Options.Metrics.Mode != WolverineMetricsMode.SystemDiagnosticsMeter
            && envelope.MessageType.IsNotEmpty()
            && !IsSystemEndpoint(envelope.Destination))
        {
            var accumulator = _accumulator.Value.FindAccumulator(envelope.MessageType!, envelope.Destination!);
            accumulator.EntryPoint.Post(new RecordEffectiveTime(time, envelope.TenantId!));
        }

        // GH-4136: record MessageFailed, not Sent. Sent is NOT terminal -- an EnvelopeHistory only
        // completes a Sent record once a matching Received arrives -- so a failed message never
        // reached a terminal state in a tracked session and the session could only ever end by timing
        // out. It went unnoticed because the dead-letter path emits its own terminal
        // MovedToErrorQueue record, covering the one path anybody tested.
        ActiveSession?.Record(MessageEventType.MessageFailed, envelope, _serviceName, _uniqueNodeId, ex);

        fireWireTapFailure(envelope, ex);
    }

    public void NoHandlerFor(Envelope envelope)
    {
        ActiveSession?.Record(MessageEventType.NoHandlers, envelope, _serviceName, _uniqueNodeId);
        _noHandler(Logger, envelope.CorrelationId, envelope.GetMessageTypeName(), envelope.Id,
            envelope.ReplyUri?.ToString() ?? string.Empty,
            null);
    }

    public void NoRoutesFor(Envelope envelope)
    {
        ActiveSession?.Record(MessageEventType.NoRoutes, envelope, _serviceName, _uniqueNodeId);

        if (envelope.Message is IEvent e)
        {
            _noRoutesForEvent(Logger, e.EventType.Name, e.Id, null);
            return;
        }

        _noRoutes(Logger, envelope.GetMessageTypeName(), envelope.Id, null);
    }

    /// <summary>
    /// GH-4136: this is the <b>only</b> tracking event the dead-letter path reports, and it carries the
    /// exception. MoveToErrorQueue used to call MessageFailed as well, which was harmless while
    /// MessageFailed recorded the non-terminal Sent -- MovedToErrorQueue came last and swept every
    /// prior record complete. Once MessageFailed became terminal, two terminal records on one path
    /// broke both orderings: MessageFailed first completes the envelope and the session can resume
    /// before MovedToErrorQueue lands (TransportCompliance's "No ending activity detected"), while
    /// MovedToErrorQueue first stops sweeping the trailing Sent that the durable transports' own DLQ
    /// move produces, so the session never completes at all. One terminal event, reported last, is
    /// the only arrangement that satisfies both. MessageFailed's dead-letter counter, effective-time
    /// recording and failure wire tap are folded in here so no metric is lost.
    /// </summary>
    public void MovedToErrorQueue(Envelope envelope, Exception ex)
    {
        var recordCount = _deadLetterQueueCounter.Enabled;
        var recordEffectiveTime = _effectiveTime.Enabled;
        var tags = recordCount || recordEffectiveTime ? handledTags(envelope) : default;
        if (recordCount)
        {
            _deadLetterQueueCounter.Add(1, tags);
        }

        // Same unset-SentAt guard as MessageSucceeded (CritterWatch#880's arithmetic half)
        if (envelope.SentAt != default)
        {
            var time = DurabilitySettings.Clock.GetUtcNow().Subtract(envelope.SentAt.ToUniversalTime()).TotalMilliseconds;
            if (recordEffectiveTime)
            {
                _effectiveTime.Record(time, tags);
            }
        }

        ActiveSession?.Record(MessageEventType.MovedToErrorQueue, envelope, _serviceName, _uniqueNodeId, ex);
        fireWireTapFailure(envelope, ex);
        _movedToErrorQueue(Logger, envelope.GetMessageTypeName(), envelope.Id, ex);

        if (Options.Metrics.Mode != WolverineMetricsMode.SystemDiagnosticsMeter
            && envelope.MessageType.IsNotEmpty()
            && !IsSystemEndpoint(envelope.Destination))
        {
            var accumulator = _accumulator.Value.FindAccumulator(envelope.MessageType!, envelope.Destination!);
            accumulator.EntryPoint.Post(new RecordDeadLetter(ex.GetType().FullNameInCode(), envelope.TenantId!));
        }
    }

    public void DiscardedEnvelope(Envelope envelope)
    {
        _undeliverable(Logger, envelope.GetMessageTypeName(), envelope.Id, null);
        ActiveSession?.Record(MessageEventType.Discarded, envelope, _serviceName, _uniqueNodeId);
    }

    /// <summary>GH-6557. The discard records the exception its message failed with</summary>
    public void DiscardedEnvelope(Envelope envelope, Exception exception)
    {
        _undeliverable(Logger, envelope.GetMessageTypeName(), envelope.Id, null);
        ActiveSession?.Record(MessageEventType.Discarded, envelope, _serviceName, _uniqueNodeId, exception);
    }

    public void Requeued(Envelope envelope)
    {
        Logger.LogInformation("Requeue for message {Id} of message type {MessageType}", envelope.Id, envelope.MessageType);
        ActiveSession?.Record(MessageEventType.Requeued, envelope, _serviceName, _uniqueNodeId);
        var level = requeueLogLevelFor(envelope);
        if (level is >= LogLevel.Trace and <= LogLevel.Critical)
        {
            _rescheduled[(int)level](Logger, envelope.GetMessageTypeName(), envelope.Id, null);
        }
    }

    /// <summary>
    ///     GH-6347. The envelope was rescheduled to run again at <paramref name="scheduledTime" />: a scheduled retry, a
    ///     rate limit's pause, or <c>ReScheduleAsync</c>. Only a tracked session listens, to see it as a scheduled message
    /// </summary>
    internal void RescheduledForRetry(Envelope envelope, DateTimeOffset scheduledTime)
    {
        ActiveSession?.RecordScheduledRetry(envelope, scheduledTime, _serviceName, _uniqueNodeId);
    }

    // GH-5661. Requeued runs on every requeue, scheduled retry and DeferAsync, so finding the level must never throw.
    // HandlerGraph.HandlerFor(Type) throws for a message type handled by more than one handler type (separated mode)
    private LogLevel requeueLogLevelFor(Envelope envelope)
    {
        // The level of the handler that actually ran this envelope, stamped by its executor
        if (envelope.HandlerFailureLogLevel is { } stamped) return stamped;

        // Not executed here (a batch member, a message with no handler): the chains of the message type, when
        // they agree on one level
        if (envelope.Message is { } message)
        {
            var chains = Handlers.ChainsFor(message.GetType());
            if (chains.Count > 0)
            {
                var level = chains[0].FailureLogLevel;
                var agree = true;
                for (var i = 1; i < chains.Count; i++)
                {
                    if (chains[i].FailureLogLevel != level)
                    {
                        agree = false;
                        break;
                    }
                }

                if (agree) return level;
            }
        }

        return Options.MessageFailureLogLevel ?? LogLevel.Error;
    }

    public void LogException(Exception ex, object? correlationId = null,
        string message = "Exception detected:")
    {
        ActiveSession?.LogException(ex, _serviceName, correlationId);
        Logger.LogError(ex, message);
    }

    public void LogStatus(string message)
    {
        ActiveSession?.LogStatus(message);
    }

    private void fireWireTapSuccess(Envelope envelope)
    {
        if (envelope.WireTap == null) return;
        try
        {
            _ = envelope.WireTap.RecordSuccessAsync(envelope);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Wire tap failed for envelope {EnvelopeId}", envelope.Id);
        }
    }

    private void fireWireTapFailure(Envelope envelope, Exception exception)
    {
        if (envelope.WireTap == null) return;
        try
        {
            _ = envelope.WireTap.RecordFailureAsync(envelope, exception);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Wire tap failed for envelope {EnvelopeId}", envelope.Id);
        }
    }

    // GH-4324: both classifications below are pure functions of a destination Uri drawn from a
    // small bounded set (endpoints plus per-node reply queues), yet ran per message — the system
    // check with a full ToString() substring scan, the external check with two case-insensitive
    // scheme compares, 2-4x per message between them. One lock-free trie probe answers both; a
    // lost racing update just recomputes the same value next time.
    // GH-4665: instance-scoped, because the System half now asks the endpoint what role it plays and
    // that answer belongs to one runtime's configuration, not to the process.
    private ImHashMap<Uri, DestinationClassification> _destinationClassifications =
        ImHashMap<Uri, DestinationClassification>.Empty;

    [Flags]
    private enum DestinationClassification
    {
        None = 0,
        System = 1,
        External = 2
    }

    private DestinationClassification classifyDestination(Uri destination)
    {
        if (_destinationClassifications.TryFind(destination, out var classification))
        {
            return classification;
        }

        var isLocal = destination.Scheme.EqualsIgnoreCase(TransportConstants.Local);

        if (isSystemTraffic(destination, isLocal))
        {
            classification |= DestinationClassification.System;
        }

        if (!isLocal && !destination.Scheme.EqualsIgnoreCase("stub"))
        {
            classification |= DestinationClassification.External;
        }

        _destinationClassifications = _destinationClassifications.AddOrUpdate(destination, classification);
        return classification;
    }

    /// <summary>
    /// GH-4665. The question this answers is "is this Wolverine's own plumbing", and
    /// <see cref="EndpointRole" /> is what actually records that — it is already the discriminator
    /// <c>MessageTrackingFor</c> and <c>ExecutorFactory.trackerFor</c> use. This used to test the
    /// <c>local</c> scheme instead, which swept in every user queue: <see cref="LocalTransport" /> marks
    /// only <c>scheduled</c>, <c>durable</c> and <c>agents</c> as <see cref="EndpointRole.System" />, so a
    /// handler on an ordinary local queue had its dead letters silently dropped from the per-type and
    /// per-tenant metrics while its executions and failures were counted.
    /// </summary>
    private bool isSystemTraffic(Uri destination, bool isLocal)
    {
        // Per-node broker reply queues: named rather than registered as role-System everywhere, and the
        // token survives an Azure Service Bus application prefix, so this stays a Contains().
        if (destination.ToString().Contains("wolverine.response", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // The local reply queue is the same plumbing as those, but LocalTransport leaves it Application.
        if (isLocal && destination == TransportConstants.RepliesUri)
        {
            return true;
        }

        // One linear scan per distinct destination Uri, then never again -- the caller caches. Same shape
        // as EndpointCollection.IsSingleNodeListener. An unregistered destination is not system traffic:
        // counting a stray is far better than silently dropping a user's dead letters, which is the bug.
        return Endpoints.EndpointFor(destination)?.Role == EndpointRole.System;
    }

    /// <summary>
    /// Returns true if the destination URI belongs to Wolverine's own plumbing — a
    /// <c>wolverine.response</c> reply queue, or an endpoint whose <see cref="EndpointRole" /> is
    /// <see cref="EndpointRole.System" /> — which should not be tracked in the CritterWatch
    /// accumulation pipeline. A user's local queue is NOT system traffic.
    /// </summary>
    internal bool IsSystemEndpoint(Uri? destination)
    {
        return destination != null &&
               (classifyDestination(destination) & DestinationClassification.System) != 0;
    }

    /// <summary>
    /// Returns true if the destination URI points at an external transport endpoint —
    /// i.e. anything other than a local queue or a stub — the gate for the external
    /// send/receive counters.
    /// </summary>
    internal bool IsExternalDestination(Uri? destination)
    {
        return destination != null &&
               (classifyDestination(destination) & DestinationClassification.External) != 0;
    }
}