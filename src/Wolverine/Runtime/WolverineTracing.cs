using System.Diagnostics;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Tags;

namespace Wolverine.Runtime;

public static class WolverineTracing
{
    // See https://opentelemetry.io/docs/reference/specification/trace/semantic_conventions/messaging/ for more information

    public const string MessageType = "messaging.message_type";

    // This needs to be the correlation id. Not necessarily the same thing as the message id
    public const string MessagingConversationId = "messaging.conversation_id"; // The Wolverine correlation Id
    public const string MessagingMessageId = "messaging.message_id";
    public const string MessagingSystem = "messaging.system"; // Use the destination Uri scheme
    public const string MessagingDestination = "messaging.destination"; // Use the destination Uri

    public const string MessageHandler = "message.handler";
    public const string HandlerType = "handler.type";

    public const string
        MessagingDestinationKind =
            "messaging.destination_kind"; // Not sure this is going to be helpful. queue or topic. Maybe port if TCP basically.

    public const string MessagingTempDestination = "messaging.temp_destination"; // boolean if this is temporary
    public const string PayloadSizeBytes = "messaging.message_payload_size_bytes";

    #region sample_wolverine_open_telemetry_tracing_spans_and_activities
    /// <summary>
    /// ActivityEvent marking when an incoming envelope is discarded
    /// </summary>
    public const string EnvelopeDiscarded = "wolverine.envelope.discarded";

    /// <summary>
    /// ActivityEvent marking when an incoming envelope is being moved to the error queue
    /// </summary>
    public const string MovedToErrorQueue = "wolverine.error.queued";

    /// <summary>
    /// ActivityEvent marking that a Fault&lt;T&gt; was successfully auto-published
    /// for an envelope being moved to the error queue or discarded.
    /// </summary>
    public const string FaultPublished = "wolverine.fault.published";

    /// <summary>
    /// ActivityEvent marking that auto-publishing a Fault&lt;T&gt; failed —
    /// the underlying error is logged and metered, never thrown.
    /// </summary>
    public const string FaultPublishFailed = "wolverine.fault.publish.failed";

    /// <summary>
    /// ActivityEvent marking that auto-publishing a Fault&lt;T&gt; was skipped because
    /// no routes are configured for the fault message type. Operator must wire either
    /// a remote subscriber (PublishMessage&lt;Fault&lt;T&gt;&gt;().To(...)) or a local handler.
    /// </summary>
    public const string FaultNoRoute = "wolverine.fault.no_route";

    /// <summary>
    /// ActivityEvent marking that auto-publishing was suppressed because the message being
    /// processed is itself a Fault&lt;T&gt; — Wolverine never publishes Fault&lt;Fault&lt;T&gt;&gt;.
    /// Almost always indicates a misconfigured recursive handler.
    /// </summary>
    public const string FaultRecursionSuppressed = "wolverine.fault.recursion_suppressed";

    /// <summary>
    /// ActivityEvent marking that a send-side dead-letter movement bypassed
    /// auto-Fault publishing (the fault subsystem is receive-side only). Emitted
    /// only when fault publishing is globally enabled — operators using per-type
    /// PublishFault opt-in only will not see this event.
    /// </summary>
    public const string FaultBypassedSendSide = "wolverine.fault.bypassed.send_side";

    /// <summary>
    /// ActivityEvent marking that an unknown-message-type DLQ movement bypassed
    /// auto-Fault publishing (no T to construct Fault&lt;T&gt; for). Emitted only
    /// when fault publishing is globally enabled.
    /// </summary>
    public const string FaultBypassedUnknownType = "wolverine.fault.bypassed.unknown_type";

    /// <summary>
    /// ActivityEvent marking when an incoming envelope does not have a known message
    /// handler and is being shunted to registered "NoHandler" actions
    /// </summary>
    public const string NoHandler = "wolverine.no.handler";
    
    /// <summary>
    /// ActivityEvent marking when a message failure is configured to pause the message listener
    /// where the message was handled. This is tied to error handling policies
    /// </summary>
    public const string PausedListener = "wolverine.paused.listener";
    
    /// <summary>
    /// Span that is emitted when a listener circuit breaker determines that there are too many
    /// failures and listening should be paused
    /// </summary>
    public const string CircuitBreakerTripped = "wolverine.circuit.breaker.triggered";
    
    /// <summary>
    /// Span emitted when a listening agent is started or restarted
    /// </summary>
    public const string StartingListener = "wolverine.starting.listener";
    
    /// <summary>
    /// Span emitted when a listening agent is stopping
    /// </summary>
    public const string StoppingListener = "wolverine.stopping.listener";
    
    /// <summary>
    /// Span emitted when a listening agent is being paused
    /// </summary>
    public const string PausingListener = "wolverine.pausing.listener";
    
    /// <summary>
    /// ActivityEvent marking that an incoming envelope is being requeued after a message
    /// processing failure
    /// </summary>
    public const string EnvelopeRequeued = "wolverine.envelope.requeued";
    
    /// <summary>
    /// ActivityEvent marking that an incoming envelope is being retried after a message
    /// processing failure
    /// </summary>
    public const string EnvelopeRetry = "wolverine.envelope.retried";
    
    /// <summary>
    /// ActivityEvent marking than an incoming envelope has been rescheduled for later
    /// execution after a failure
    /// </summary>
    public const string ScheduledRetry = "wolverine.envelope.rescheduled";
    
    /// <summary>
    /// Tag name trying to explain why a sender or listener was stopped or paused
    /// </summary>
    public const string StopReason = "wolverine.stop.reason";

    /// <summary>
    /// The Wolverine Uri that identifies what sending or listening endpoint the activity
    /// refers to
    /// </summary>
    public const string EndpointAddress = "wolverine.endpoint.address";
    
    /// <summary>
    /// A stop reason when back pressure policies call for a pause in processing in a single endpoint
    /// </summary>
    public const string TooBusy = "TooBusy";

    /// <summary>
    /// A span emitted when a sending agent for a specific endpoint is paused
    /// </summary>
    public const string SendingPaused = "wolverine.sending.pausing";
    
    /// <summary>
    /// A span emitted when a sending agent is resuming after having been paused
    /// </summary>
    public const string SendingResumed = "wolverine.sending.resumed";
    
    /// <summary>
    /// A stop reason when sending agents are paused after too many sender failures
    /// </summary>
    public const string TooManySenderFailures = "TooManySenderFailures";

    /// <summary>
    /// Activity tag for the saga identity value when processing a saga message
    /// </summary>
    public const string SagaId = "wolverine.saga.id";

    /// <summary>
    /// GH-6343. Activity tag for the identity of the actor a message is for, <c>actor://{name}/{id}</c>. On spans only,
    /// never on a metric, so a trace can be found by actor
    /// </summary>
    public const string ActorId = "wolverine.actor.id";

    /// <summary>
    /// GH-6343. Activity tag for the alias of the actor type a message is for
    /// </summary>
    public const string ActorAlias = "wolverine.actor.alias";

    /// <summary>
    /// Activity tag set when an envelope being processed carries a
    /// <see cref="Envelope.ScheduledTime"/> — i.e. it was previously
    /// scheduled for delayed delivery (saga timeout, deferred command,
    /// retry-with-delay, …) rather than dispatched immediately. Useful
    /// for trace queries that want to distinguish "first-time delivery"
    /// from "scheduled re-entry" in saga workflows where timeout
    /// messages re-enter the saga after a wait.
    /// </summary>
    public const string MessageScheduled = "wolverine.message.scheduled";

    /// <summary>
    /// The name of the opts.Schedules recurring schedule that published this envelope, carried on
    /// every activity for an occurrence (and consumed downstream by CritterWatch). Absent for
    /// everything that is not a recurring-message occurrence.
    /// </summary>
    public const string ScheduleName = "wolverine.schedule.name";

    /// <summary>
    /// The occurrence instant of the recurring schedule that published this envelope — which
    /// scheduled firing this span belongs to — as a round-trippable UTC timestamp. Absent for
    /// everything that is not a recurring-message occurrence. Deliberately a trace tag only and
    /// never a metrics tag: one distinct value per firing would make it unbounded cardinality.
    /// </summary>
    public const string ScheduleOccurrence = "wolverine.schedule.occurrence";

    /// <summary>
    /// Span emitted by the recurring message agent around the publish of each occurrence of an
    /// opts.Schedules schedule, tagged with <see cref="ScheduleName"/> and <see cref="ScheduleOccurrence"/>.
    /// It is the parent the occurrence's envelope points at, so every firing is its own bounded trace
    /// rather than a child of whatever activity happened to be current when the agent started.
    /// </summary>
    public const string RecurringOccurrence = "wolverine.recurring.occurrence";

    /// <summary>
    /// Activity tag for the saga type full name when processing a saga message
    /// </summary>
    public const string SagaType = "wolverine.saga.type";

    /// <summary>
    /// Activity tag for the aggregate stream identity when processing an aggregate handler workflow
    /// </summary>
    public const string StreamId = "wolverine.stream.id";

    /// <summary>
    /// Activity tag for the natural key an aggregate handler workflow loads its aggregate by. The stream id isn't
    /// known until the aggregate is loaded, so <see cref="StreamId" /> is set after the load. GH-5947.
    /// </summary>
    public const string StreamNaturalKey = "wolverine.stream.natural_key";

    /// <summary>
    /// Activity tag for the aggregate type full name when processing an aggregate handler workflow
    /// </summary>
    public const string StreamType = "wolverine.stream.type";

    /// <summary>
    /// Span name emitted when a streaming handler is executing via StreamAsync
    /// </summary>
    public const string StreamingExecution = "wolverine.streaming";

    /// <summary>
    /// ActivityEvent emitted when the handler phase of a streaming invocation completes
    /// and iteration of the returned sequence is about to begin
    /// </summary>
    public const string StreamingStarted = "wolverine.stream.handler.started";

    /// <summary>
    /// ActivityEvent emitted when a streaming handler sequence is fully consumed or cancelled
    /// </summary>
    public const string StreamingCompleted = "wolverine.stream.handler.completed";

    /// <summary>
    /// ActivityEvent emitted by the codegen wrapper around the user handler MethodCall
    /// immediately before the handler body runs. Opt-in via
    /// <c>WolverineOptions.Tracking.HandlerExecutionDiagnosticsEnabled</c>.
    /// </summary>
    public const string HandlerStarted = "wolverine.handler.started";

    /// <summary>
    /// ActivityEvent emitted by the codegen wrapper around the user handler MethodCall
    /// immediately after the handler body returns successfully. Opt-in via
    /// <c>WolverineOptions.Tracking.HandlerExecutionDiagnosticsEnabled</c>.
    /// </summary>
    public const string HandlerFinished = "wolverine.handler.finished";

    /// <summary>
    /// ActivityEvent emitted by the codegen wrapper around the FlushOutgoingMessages
    /// MethodCall immediately before the call. Opt-in via
    /// <c>WolverineOptions.Tracking.OutboxDiagnosticsEnabled</c>.
    /// </summary>
    public const string OutboxFlushing = "wolverine.outbox.flushing";

    /// <summary>
    /// ActivityEvent emitted by the codegen wrapper around the FlushOutgoingMessages
    /// MethodCall immediately after the call returns. Opt-in via
    /// <c>WolverineOptions.Tracking.OutboxDiagnosticsEnabled</c>.
    /// </summary>
    public const string OutboxPublished = "wolverine.outbox.published";

    /// <summary>
    /// Activity tag (milliseconds): elapsed time from producer <see cref="Envelope.SentAt"/>
    /// to consumer activity start. Opt-in via
    /// <c>WolverineOptions.Tracking.HandlerExecutionDiagnosticsEnabled</c>.
    /// </summary>
    public const string EnvelopeTransportLagMs = "wolverine.envelope.transport_lag_ms";

    /// <summary>
    /// Activity tag (milliseconds): elapsed time from worker-queue handoff
    /// (<see cref="Envelope.ReceivedAt"/>) to handler activity start. Opt-in via
    /// <c>WolverineOptions.Tracking.HandlerExecutionDiagnosticsEnabled</c>.
    /// </summary>
    public const string EnvelopeReceiveDwellMs = "wolverine.envelope.receive_dwell_ms";

    /// <summary>
    /// Span name emitted around inbound envelope deserialization. Opt-in via
    /// <c>WolverineOptions.Tracking.DeserializationSpanEnabled</c>.
    /// </summary>
    public const string Deserialize = "wolverine.deserialize";

    /// <summary>
    /// ActivityEvent marking that the first request with an idempotency key did its work, and its claim on the key
    /// is kept for repeats to be answered from. GH-5613: or that a message or request with a
    /// <c>[Deduplicated]</c> id was let through, and its claim is kept
    /// </summary>
    public const string DeduplicationClaimed = "wolverine.deduplication.claimed";

    /// <summary>
    /// GH-5613. ActivityEvent marking that a message or request was refused by <c>[Deduplicated]</c>, because its id
    /// is already claimed
    /// </summary>
    public const string DeduplicationDuplicate = "wolverine.deduplication.duplicate";

    /// <summary>
    /// ActivityEvent marking that a repeat of a request was answered with the first request's stored response
    /// </summary>
    public const string DeduplicationReplayed = "wolverine.deduplication.replayed";

    /// <summary>
    /// ActivityEvent marking that an idempotency key was reused for a different request, which was refused
    /// </summary>
    public const string DeduplicationMismatched = "wolverine.deduplication.mismatched";

    /// <summary>
    /// ActivityEvent marking that a repeat was refused because the first request with its key is still running,
    /// or its claim has no stored response to answer with
    /// </summary>
    public const string DeduplicationInProgress = "wolverine.deduplication.in_progress";

    /// <summary>
    /// GH-5401. Span tag with how a <c>[WaitForProjection]</c> wait ended: Reached, TimedOut, Paused or Rebuilding
    /// </summary>
    public const string ProjectionWaitStatus = "wolverine.projection.wait_status";

    /// <summary>
    /// ActivityEvent marking that a <c>CachingKeyProvider</c> created with <c>serveLastKnownKeyOnRefreshFailure</c>
    /// could not refresh an expired encryption key, and served the key's last known bytes instead
    /// </summary>
    public const string EncryptionKeyLastKnownServed = "wolverine.encryption.key.last_known_served";

    /// <summary>
    /// Tag on <see cref="EncryptionKeyLastKnownServed"/> with the key-id whose last known bytes were served
    /// </summary>
    public const string EncryptionKeyId = "wolverine.encryption.key_id";

    /// <summary>
    /// GH-6054. ActivityEvent on the handler's activity when Wolverine's generated code loaded a Dynamic Consistency
    /// Boundary, recording which events the decision was folded over
    /// </summary>
    public const string DcbBoundaryLoaded = "wolverine.dcb.boundary.loaded";

    /// <summary>
    /// GH-6054. ActivityEvent on the handler's activity when a Dynamic Consistency Boundary's save was refused with a
    /// <c>DcbConcurrencyException</c>: another event inside the boundary was appended after it was loaded
    /// </summary>
    public const string DcbBoundaryConflict = "wolverine.dcb.boundary.conflict";

    /// <summary>
    /// GH-6054. The tags a DCB boundary was queried by, as <c>TagType=value</c> pairs joined by commas
    /// </summary>
    public const string DcbQueryTags = "wolverine.dcb.query.tags";

    /// <summary>
    /// GH-6054. The event type names a DCB boundary's query narrows to, joined by commas, when it narrows by type
    /// </summary>
    public const string DcbQueryEventTypes = "wolverine.dcb.query.event_types";

    /// <summary>
    /// GH-6054. How many events a DCB boundary folded
    /// </summary>
    public const string DcbBoundaryEventCount = "wolverine.dcb.boundary.event_count";

    /// <summary>
    /// GH-6054. The sequences of the events a DCB boundary folded, joined by commas, the first
    /// <see cref="DcbBoundarySequenceCap" /> of them
    /// </summary>
    public const string DcbBoundarySequences = "wolverine.dcb.boundary.sequences";

    /// <summary>
    /// GH-6054. True when <see cref="DcbBoundarySequences" /> holds only the first <see cref="DcbBoundarySequenceCap" />
    /// of the folded sequences
    /// </summary>
    public const string DcbBoundarySequencesTruncated = "wolverine.dcb.boundary.sequences_truncated";

    /// <summary>
    /// GH-6054. The highest sequence the store had seen when the DCB boundary was loaded (on a conflict: the one the
    /// refused save was checked against)
    /// </summary>
    public const string DcbBoundaryLastSeenSequence = "wolverine.dcb.boundary.last_seen_sequence";

    /// <summary>
    /// GH-6054. The model type a DCB boundary was folded into
    /// </summary>
    public const string DcbAggregateType = "wolverine.dcb.aggregate_type";

    /// <summary>
    /// GH-6054. How many folded sequences <see cref="DcbBoundarySequences" /> carries at most
    /// </summary>
    public const int DcbBoundarySequenceCap = 100;

    #endregion

    public static ActivitySource ActivitySource { get; } = new(
        "Wolverine",
        typeof(WolverineTracing).Assembly.GetName().Version!.ToString());

    public static Activity? StartStreaming(Envelope envelope)
    {
        return StartEnvelopeActivity(StreamingExecution, envelope);
    }

    public static Activity? StartSending(Envelope envelope)
    {
        return StartEnvelopeActivity("send", envelope, ActivityKind.Producer);
    }

    public static Activity? StartReceiving(Envelope envelope)
    {
        return StartReceivingSideActivity("receive", envelope, ActivityKind.Consumer);
    }

    public static Activity? StartExecuting(Envelope envelope)
    {
        var activity = StartReceivingSideActivity(envelope.MessageType ?? "process", envelope, ActivityKind.Internal);

        // GH-5310: remembered so the generated handler can tag this span even after a persistence
        // integration has made its own activity current (see MessageActivity below)
        envelope.ExecutingActivity = activity;
        return activity;
    }

    /// <summary>
    /// GH-5310. The span that the generated handler code tags with the handler type, saga id, stream id and
    /// audited members: the span started for the envelope's current execution while it is still running,
    /// otherwise <see cref="Activity.Current"/>. Reading <see cref="Activity.Current"/> alone is not enough,
    /// because a persistence integration can make its own activity current part way through a handler (Marten's
    /// <c>marten.connection</c> with <c>TrackConnections</c> on), and every tag after that point landed on it.
    /// Public only because generated code calls it.
    /// </summary>
    public static Activity? MessageActivity(Envelope? envelope)
    {
        var activity = envelope?.ExecutingActivity;
        return activity is { IsStopped: false } ? activity : Activity.Current;
    }

    public static Activity? StartEnvelopeActivity(string spanName, Envelope envelope,
        ActivityKind kind = ActivityKind.Internal)
    {
        var activity = envelope.ParentId.IsNotEmpty()
            ? ActivitySource.StartActivity(spanName, kind, envelope.ParentId)
            : ActivitySource.StartActivity(spanName, kind);

        if (activity == null)
        {
            return null;
        }

        envelope.WriteTags(activity);

        return activity;
    }

    private static Activity? StartReceivingSideActivity(string spanName, Envelope envelope, ActivityKind kind)
    {
        return envelope.StartsNewLinkedTrace
            ? StartNewLinkedTrace(spanName, envelope, kind)
            : StartEnvelopeActivity(spanName, envelope, kind);
    }

    private static Activity? StartNewLinkedTrace(string spanName, Envelope envelope, ActivityKind kind)
    {
        ActivityLink[]? links = ActivityContext.TryParse(envelope.ParentId, null, out var sender)
            ? [new ActivityLink(sender)]
            : null;

        var previous = Activity.Current;
        Activity.Current = null;

        var activity = ActivitySource.StartActivity(spanName, kind, default(ActivityContext), links: links);
        if (activity == null)
        {
            Activity.Current = previous;
            return null;
        }

        envelope.StartsNewLinkedTrace = false;
        envelope.ParentId = activity.Id;
        envelope.WriteTags(activity);

        return activity;
    }

    /// <summary>
    /// Called by the error handling continuations that give a failed envelope another attempt (retry now,
    /// scheduled retry, requeue) to remember which activity failed. See GH-4398.
    /// </summary>
    internal static void RecordPreviousAttempt(Envelope? envelope, Activity? activity)
    {
        var id = activity?.Id;
        if (envelope == null || id == null) return;

        envelope.Headers[EnvelopeConstants.PreviousAttemptActivityIdKey] = id;
    }

    /// <summary>
    /// Link the activity running this attempt back to the failed attempt before it, then drop the header so the
    /// link is single-use and never travels onward with anything this attempt does next. A link rather than a
    /// parent because a retry does not temporally contain the attempt that failed before it -- the OpenTelemetry
    /// messaging conventions use a link for exactly this, as do MassTransit and Brighter.
    ///
    /// Runs once per message in the handler pipeline, which is the one place every attempt converges -- doing it
    /// at span start instead would hand the link to whichever span a receiver happened to start first. The
    /// HasHeaders guard keeps it from allocating the lazy headers dictionary on the overwhelmingly common
    /// envelope that carries none. See GH-4398.
    /// </summary>
    internal static void LinkToPreviousAttempt(Activity? activity, Envelope envelope)
    {
        if (!envelope.HasHeaders ||
            !envelope.Headers.Remove(EnvelopeConstants.PreviousAttemptActivityIdKey, out var previous))
        {
            return;
        }

        if (activity != null && ActivityContext.TryParse(previous, null, out var context))
        {
            activity.AddLink(new ActivityLink(context));
        }
    }

    /// <summary>
    /// GH-5547. Called by the continuations that retry a failed envelope inline (retry now, retry with cooldown,
    /// do then retry) immediately before the next attempt runs. That attempt runs from inside the failed one's
    /// error handling, so without this the failed attempt's span would stay open across every retry after it and
    /// the dead letter move at the end -- temporally containing the attempts it is only linked to (see
    /// <see cref="LinkToPreviousAttempt"/>), and no longer measuring how long the handler ran.
    ///
    /// Only the execution span started for this attempt is ended: <paramref name="activity"/> is whatever span the
    /// caller handed the continuation, and an inline listener hands over its receive span, which it stops itself
    /// and which is meant to contain everything done for the delivery. Whoever started the execution span still
    /// stops it in a finally block, which is a no-op on a stopped activity. The error status and the
    /// <c>exception</c> event are already on the span by now, since the executor records both before it chooses
    /// the continuation.
    /// </summary>
    internal static void EndAttemptBeforeInlineRetry(Envelope? envelope, Activity? activity)
    {
        if (activity == null || envelope == null || !ReferenceEquals(envelope.ExecutingActivity, activity))
        {
            return;
        }

        // Stop() also hands Activity.Current back to this span's parent in the flow that runs the retry, so a next
        // attempt with no parent id is started as a sibling of this one rather than as its child
        activity.Stop();
    }

    // GH-5311. Holds the exception last recorded on an activity, so the several catch blocks one
    // failure can pass through (executor, pipeline, receiver) add the "exception" event only once.
    private const string RecordedExceptionProperty = "wolverine.recorded_exception";

    /// <summary>
    /// GH-5311. Records the OpenTelemetry <c>exception</c> event (exception.type, exception.message,
    /// exception.stacktrace) on <paramref name="activity"/>, unless <paramref name="enabled"/> is false,
    /// no listener asked for the activity's data, or this exception is already recorded on it
    /// </summary>
    internal static void RecordException(this Activity? activity, Exception exception, bool enabled)
    {
        // GH-6054: a refused DCB save says which boundary it was refused over, whether or not exceptions are recorded
        activity.RecordDcbConflict(exception);

        if (!enabled || activity is not { IsAllDataRequested: true }) return;

        if (ReferenceEquals(activity.GetCustomProperty(RecordedExceptionProperty), exception)) return;

        activity.SetCustomProperty(RecordedExceptionProperty, exception);
        activity.AddException(exception);
    }

    /// <summary>
    /// GH-6054. Add the <see cref="DcbBoundaryLoaded" /> event to <paramref name="activity" />
    /// </summary>
    internal static void RecordDcbBoundaryLoaded(this Activity? activity, Type modelType, EventTagQuery query,
        IReadOnlyList<IEvent> events, long lastSeenSequence)
    {
        if (activity is not { IsAllDataRequested: true }) return;

        var tags = dcbQueryTags(query);
        tags[DcbAggregateType] = modelType.FullNameInCode();
        tags[DcbBoundaryEventCount] = events.Count;
        tags[DcbBoundarySequences] = string.Join(",", events.Take(DcbBoundarySequenceCap).Select(x => x.Sequence));
        tags[DcbBoundarySequencesTruncated] = events.Count > DcbBoundarySequenceCap;
        tags[DcbBoundaryLastSeenSequence] = lastSeenSequence;

        activity.AddEvent(new ActivityEvent(DcbBoundaryLoaded, tags: tags));
    }

    // GH-6054. The DcbConcurrencyException last recorded on an activity, so the several catch blocks one failure
    // passes through add the conflict event only once
    private const string RecordedDcbConflictProperty = "wolverine.recorded_dcb_conflict";

    /// <summary>
    /// GH-6054. Add the <see cref="DcbBoundaryConflict" /> event when <paramref name="exception" /> is, or wraps, a
    /// <see cref="DcbConcurrencyException" />
    /// </summary>
    internal static void RecordDcbConflict(this Activity? activity, Exception exception)
    {
        if (activity is not { IsAllDataRequested: true }) return;

        var conflict = findDcbConflict(exception);
        if (conflict == null) return;

        if (ReferenceEquals(activity.GetCustomProperty(RecordedDcbConflictProperty), conflict)) return;
        activity.SetCustomProperty(RecordedDcbConflictProperty, conflict);

        var tags = dcbQueryTags(conflict.Query);
        tags[DcbBoundaryLastSeenSequence] = conflict.LastSeenSequence;

        activity.AddEvent(new ActivityEvent(DcbBoundaryConflict, tags: tags));
    }

    private static DcbConcurrencyException? findDcbConflict(Exception? exception)
    {
        while (exception != null)
        {
            if (exception is DcbConcurrencyException conflict) return conflict;

            if (exception is AggregateException { InnerExceptions.Count: 1 } aggregate)
            {
                exception = aggregate.InnerExceptions[0];
                continue;
            }

            exception = exception.InnerException;
        }

        return null;
    }

    private static ActivityTagsCollection dcbQueryTags(EventTagQuery query)
    {
        var tags = new ActivityTagsCollection
        {
            [DcbQueryTags] = string.Join(",",
                query.Conditions.Select(x => $"{x.TagType.Name}={x.TagValue}").Distinct())
        };

        var eventTypes = query.Conditions.Where(x => x.EventType != null).Select(x => x.EventType!.Name).Distinct()
            .ToArray();
        if (eventTypes.Length > 0)
        {
            tags[DcbQueryEventTypes] = string.Join(",", eventTypes);
        }

        return tags;
    }

    internal static void MaybeSetTag<T>(this Activity activity, string tagName, T? value)
    {
        if (value != null)
        {
            activity.SetTag(tagName, value);
        }
    }

    /// <summary>
    /// Stamp the handler activity with two timing tags derived from the envelope's
    /// wall-clock anchors:
    ///   <c>wolverine.envelope.transport_lag_ms</c> = (activity start − <see cref="Envelope.SentAt"/>),
    ///   <c>wolverine.envelope.receive_dwell_ms</c> = (activity start − <see cref="Envelope.ReceivedAt"/>).
    /// Skips negative values (clock drift) and skips the dwell tag when <c>ReceivedAt</c> is
    /// null (envelope hasn't been through a receiver, e.g. inline invocation). No-ops on a
    /// null activity so generated code can call this unconditionally.
    ///
    /// Public so the codegen frame
    /// <c>ApplyExecutionDiagnosticTagsFrame</c> can emit a fully qualified static call
    /// — this avoids a runtime if/then in the framework's <c>Executor</c> /
    /// <c>HandlerPipeline</c> for the opt-in <c>HandlerExecutionDiagnosticsEnabled</c>
    /// flag. When the flag is off the frame isn't emitted into the generated handler
    /// at all, and this method is never called.
    /// </summary>
    public static void ApplyExecutionDiagnosticTags(Activity? activity, Envelope envelope)
    {
        if (activity is null) return;

        var startUtc = activity.StartTimeUtc;

        var lagMs = (startUtc - envelope.SentAt.UtcDateTime).TotalMilliseconds;
        if (lagMs >= 0)
        {
            activity.SetTag(EnvelopeTransportLagMs, lagMs);
        }

        if (envelope.ReceivedAt.HasValue)
        {
            var dwellMs = (startUtc - envelope.ReceivedAt.Value.UtcDateTime).TotalMilliseconds;
            if (dwellMs >= 0)
            {
                activity.SetTag(EnvelopeReceiveDwellMs, dwellMs);
            }
        }
    }
}