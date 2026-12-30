using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Wolverine.Util;

namespace Wolverine;

public enum EnvelopeStatus
{
    Outgoing,
    Scheduled,
    Incoming,
    Handled
}

// Why is this a partial you ask?
// The elements in this file are all things that only matter
// inside the Wolverine runtime so we can keep it out of the WireProtocol
public partial class Envelope
{
    private bool _enqueued;

    private List<KeyValuePair<string, object?>>? _metricHeaders;
    private long _startTimestamp;
    private long _elapsedMs;

    internal Envelope(object message, ISendingAgent agent)
    {
        Message = message;
        Sender = agent;
        // GH-4720: this constructor, not MessageRoute, is what the agent control path goes through --
        // IAgentRuntime.InvokeAsync sends via EndpointFor(controlUri), and DestinationEndpoint builds the
        // envelope here. Compression is chosen by picking a serializer with its own content type, so the
        // receiving node resolves the right reader from the envelope header rather than sniffing the payload.
        Serializer = message is ISerializable
            ? agent.Endpoint.CompressAgentCommands && message is Runtime.Agents.IAgentCommand
                ? CompressedIntrinsicSerializer.Instance
                : IntrinsicSerializer.Instance
            : agent.Endpoint.DefaultSerializer;
        ContentType = Serializer!.ContentType;
        Destination = agent.Destination;
        ReplyUri = agent.ReplyUri?.MaybeCorrectScheme(agent.Destination.Scheme);
    }

    /// <summary>
    /// GH-5167. The group id a message store keeps for this envelope. A message scheduled for an endpoint without
    /// native scheduling is stored as a wrapper around the real envelope, and the group id is the real envelope's.
    /// The wrapper itself carries none, so releasing it is not grouped or sharded under the business identifier.
    /// </summary>
    [JsonIgnore]
    public string? StoredGroupId => GroupId ?? (Message as Envelope)?.GroupId;

    internal Envelope(object message, IMessageSerializer writer)
    {
        Message = message;
        Serializer = writer ?? throw new ArgumentNullException(nameof(writer));
        ContentType = writer.ContentType;
    }
    
    /// <summary>
    /// Helps denote to the transactional middleware that this envelope was
    /// persisted or not to aid in the "Handled" behavior
    /// </summary>
    [JsonIgnore]
    public bool WasPersistedInInbox { get; set; }

    /// <summary>
    /// GH-5586. Set when this envelope's inbox row was written for any node because its durable local queue was full
    /// (or latched) when the envelope joined a transaction. The flush after the commit leaves it in the inbox for
    /// recovery instead of waiting for room in the queue.
    /// </summary>
    [JsonIgnore]
    internal bool LeftInInboxForRecovery { get; set; }

    /// <summary>
    /// GH-5962. Set when this envelope was stored with the rest of its handler's durable outgoing messages
    /// (<see cref="DurabilitySettings.PersistOutgoingMessagesBeforeCompletion" />), so the flush after the
    /// handler only forwards it instead of storing it a second time.
    /// </summary>
    [JsonIgnore]
    internal bool PersistedBeforeCompletion { get; set; }

    /// <summary>
    /// GH-4135. Guards against reporting IMessageTracker.Received more than once for a single
    /// receipt. Partitioned processing deserializes an envelope up front -- through
    /// HandlerPipeline.TryDeserializeEnvelope, so it can read the group id off the message -- and the
    /// envelope then arrives at the pipeline already carrying a Message, which is the other branch
    /// that reports Received. Two reports per delivery double-counted the received metric, double-fed
    /// the CritterWatch accumulator, logged each receipt twice, and put two Received records in a
    /// tracked session so Received.SingleMessage&lt;T&gt;() failed against correct behaviour.
    /// </summary>
    [JsonIgnore]
    internal bool WasTrackedAsReceived { get; set; }

    [JsonIgnore]
    public IMessageSerializer? Serializer { get; set; }

    /// <summary>
    ///     Used by IMessageContext.Invoke<T> to denote the response type
    /// </summary>
    [JsonIgnore]
    internal Type? ResponseType { get; set; }

    /// <summary>
    ///     Also used by IMessageContext.Invoke<T> to catch the response
    /// </summary>
    [JsonIgnore]
    internal object? Response { get; set; }
    
    /// <summary>
    /// Used internally only, tells Wolverine's cascading
    /// message logic to *not* publish the designated response
    /// message as a cascading message. Originally added for the
    /// Http transport request/reply
    /// </summary>
    [JsonIgnore]
    public bool DoNotCascadeResponse { get; set; }

    /// <summary>
    /// Used by the [AlwaysPublishResponse] attribute to explicitly signal
    /// that the response should be published as a cascading message in addition
    /// to being sent back via request/reply. This flag works for both in-process
    /// and remote request/reply scenarios.
    /// </summary>
    [JsonIgnore]
    public bool AlwaysPublishResponse { get; set; }

    /// <summary>
    ///     Status according to the message persistence
    /// </summary>
    [JsonIgnore]
    public EnvelopeStatus Status { get; set; }

    /// <summary>
    ///     Node owner of this message. 0 denotes that no node owns this message
    /// </summary>
    [JsonIgnore]
    public int OwnerId { get; set; }
    
    [JsonIgnore]
    internal bool InBatch { get; set; }

    // GH-3289: identifies which coalesced group a batch member belongs to when the batch was assembled by
    // CoalescingMessageBatcher (CoalesceBy). Members sharing a key get the same id, so ApplyItemException
    // can poison every member that collapsed into a flagged key. Null for non-coalesced batches.
    [JsonIgnore]
    internal int? BatchGroupId { get; set; }

    /// <summary>
    ///     GH-6255. The in-memory actor this envelope is being handled for, set by the actor slot's mailbox just before
    ///     the message runs. Runtime only, never serialized
    /// </summary>
    internal Actors.IActorActivation? ActorActivation { get; set; }

    /// <summary>
    ///     GH-6257. Set on an envelope an actor slot builds in memory to deliver a reminder that came due: the reminder it
    ///     delivers. Such an envelope is never in the inbox. Runtime only, never serialized
    /// </summary>
    internal Actors.ActorReminder? ActorReminderTick { get; set; }

    /// <summary>
    ///     GH-6939. Set by an actor's mailbox on an ask it refuses without running, such as one to a paused actor: the
    ///     executor answers the caller with the refusal instead of running the handler
    /// </summary>
    internal Actors.ActorAskRefusalNotice? ActorAskRefusal { get; set; }

    /// <summary>
    ///     Set by the executor on an actor ask whose handler failed after it was told to stop at the caller's deadline. The
    ///     caller is not sent that failure: it stops waiting at the same time, and reports the timeout itself
    /// </summary>
    internal bool ActorAskDeadlinePassed { get; set; }

    /// <summary>
    ///     GH-6942. Set by an actor's mailbox on a message that arrived when the actor's mailbox was full: the executor
    ///     dead-letters it, or discards it when <see cref="ActorMailboxOverflowDiscards" />, instead of running it
    /// </summary>
    internal Exception? ActorMailboxOverflow { get; set; }

    internal bool ActorMailboxOverflowDiscards { get; set; }

    /// <summary>
    ///     GH-6943. Set when a message that ran in an actor's mailbox ended for good: dead-lettered, or discarded by an
    ///     error policy. Read by the mailbox to charge the actor's failure budget
    /// </summary>
    internal Exception? ActorFinalFailure { get; set; }

    /// <summary>
    /// Set to <c>true</c> by <see cref="Runtime.WolverineRuntime.AcquireInternalEnvelope"/>
    /// when this envelope was pulled from <see cref="Runtime.WolverineRuntime.EnvelopePool"/>.
    /// Consumers downstream of the acquire site (e.g. the outgoing send path's
    /// <see cref="Transports.Sending.InlineSendingAgent"/> success branch) check this
    /// flag to know whether they should return the envelope to the pool when the
    /// envelope's lifecycle ends. Cleared by <see cref="Reset"/>. See wolverine#2955.
    /// </summary>
    internal bool FromPool { get; set; }
    
    [JsonIgnore]
    internal ISendingAgent? Sender { get; set; }

    [JsonIgnore]
    public IListener? Listener { get; internal set; }

    /// <summary>
    /// GH-6758. The application's clock (<see cref="DurabilitySettings.Clock" />), set once the runtime handles this
    /// envelope, so a delay scheduled on it counts from the clock the scheduled message pollers compare with. Null on an
    /// envelope the runtime has not handled, which counts from the real clock as before
    /// </summary>
    [JsonIgnore]
    internal TimeProvider? Clock { get; set; }

    // wall clock: only an envelope the runtime has not touched yet has no Clock, and it keeps the pre-7.3 behaviour
    private DateTimeOffset applicationNow() => Clock?.GetUtcNow() ?? DateTimeOffset.UtcNow;
    
    [JsonIgnore]
    public bool IsResponse { get; set; }
    
    [JsonIgnore]
    public Exception? Failure { get; set; }
    
    [JsonIgnore]
    internal Envelope[]? Batch { get; set; }

    /// <summary>
    /// CritterWatch#942 — set once when <see cref="Runtime.Batching.BatchingPendingCounts"/> settles
    /// this grouped batch envelope's members at its terminal, so a repeated CompleteAsync can't
    /// drive the pending count negative.
    /// </summary>
    internal bool BatchPendingSettled { get; set; }

    /// <summary>
    /// GH-4397 — true on a grouped batch envelope whose members were counted into their batching
    /// pipeline's total in <see cref="Runtime.Batching.BatchingPendingCounts"/>, so its terminal releases
    /// them. Set by whoever built the batch and counted it: <c>BatchingProcessor</c> for assembled batches
    /// and expired-member carriers, <c>BatchReplay</c> for a reduced batch. A batch nobody counted must
    /// not subtract members it never added.
    /// </summary>
    internal bool BatchPipelineCounted { get; set; }

    private Runtime.Batching.BatchMemberLimit? _batchPlace;

    /// <summary>
    /// GH-7118. The limit this batched message holds a place under, until its batch is finished
    /// </summary>
    [JsonIgnore]
    internal Runtime.Batching.BatchMemberLimit? BatchPlace
    {
        get => _batchPlace;
        set => _batchPlace = value;
    }

    /// <summary>
    /// GH-7118. Give the place back, at most once however often this is called
    /// </summary>
    internal void ReleaseBatchPlace()
    {
        Interlocked.Exchange(ref _batchPlace, null)?.Release();
    }

    [JsonIgnore]
    internal bool HasBeenAcked { get; set; }

    /// <summary>
    /// Latches the failure acknowledgement so the sender gets at most one per envelope, however many
    /// error handling paths try to send it
    /// </summary>
    [JsonIgnore]
    internal bool HasSentFailureAcknowledgement { get; set; }

    /// <summary>
    /// GH-4012. Counts real attempts to settle (ack/nack) this delivery with its broker, shared by
    /// every retry layer on the completion path so their budgets add rather than multiply. See
    /// <see cref="DurabilitySettings.MaximumAckAttempts"/>.
    ///
    /// Deliberately runtime-only and never persisted: each broker redelivery constructs a brand new
    /// envelope, so this cannot bound a redeliver -> dedupe -> re-ack loop.
    /// </summary>
    [JsonIgnore]
    internal int AckAttempts { get; set; }

    /// <summary>
    /// GH-6863. The <see cref="DurabilitySettings.OutboxFence" /> a durable sending agent saw when this envelope was
    /// handed to it. The agent does not send an envelope from before the latest fence: its node was ejected while it
    /// held it, so its outbox row may already have been recovered and sent by another node. Runtime-only.
    /// </summary>
    [JsonIgnore]
    internal int OutboxFence { get; set; }

    /// <summary>
    /// GH-4012. Records one settle attempt against this delivery's shared budget, returning false
    /// when the budget is already spent.
    ///
    /// A false return means "stop trying", NOT "fail": callers swallow rather than throw, because an
    /// unsettled delivery is the recoverable outcome -- the broker redelivers it and the durable
    /// inbox deduplicates. Throwing would just feed the enclosing RetryBlock.
    /// </summary>
    internal bool TryRecordAckAttempt(int maximumAttempts)
    {
        if (AckAttempts >= maximumAttempts)
        {
            return false;
        }

        AckAttempts++;
        return true;
    }

    /// <summary>
    /// The active wire tap for this envelope, set from the endpoint configuration
    /// during message receive or send. Used by the message tracker to record
    /// success/failure without coupling the tracking infrastructure to endpoint config.
    /// </summary>
    [JsonIgnore]
    internal IWireTap? WireTap { get; set; }

    internal void StartTiming()
    {
        _startTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Returns the elapsed handler execution time in fractional milliseconds, or -1 if timing
    /// never started. Previously this truncated to whole milliseconds, which — combined with the
    /// callers' "only record positive values" guard — silently dropped every sub-millisecond
    /// execution and biased the wolverine.execution.time histogram upward for fast handlers
    /// (GH-3490).
    /// </summary>
    internal double StopTiming()
    {
        if (_startTimestamp == 0)
        {
            return -1;
        }

        var elapsed = Stopwatch.GetElapsedTime(_startTimestamp).TotalMilliseconds;
        _elapsedMs = (long)elapsed;
        return elapsed;
    }

    /// <summary>
    /// How long did the current execution take?
    /// </summary>
    [JsonIgnore]
    internal long ExecutionTime => _elapsedMs;

    /// <summary>
    /// </summary>
    /// <returns></returns>
    internal TagList ToMetricsHeaders()
    {
        var tagList = new TagList(CollectionsMarshal.AsSpan(_metricHeaders)) { { MetricsConstants.MessageTypeKey, MessageType } };

        if (Destination != null)
        {
            tagList.Add(MetricsConstants.MessageDestinationKey, Destination.ToString());
        }
        if (TenantId != null)
        {
            tagList.Add(MetricsConstants.TenantIdKey, TenantId);
        }

        // GH-4445. Read off the header rather than the SetMetricsTag seam: the metric tag list is a
        // private field that is never serialized, so an occurrence published on one node and handled
        // on another would reach the success / failure / effective-time counters with no attribution
        // at all. The header round-trips every transport, so the counters can be sliced per schedule
        // on whichever node actually handled the occurrence. Costs one lookup on a lazily-allocated
        // dictionary, which short-circuits to false for every message that has no headers.
        if (TryGetHeader(RecurringMessage.HeaderKey, out var scheduleName))
        {
            tagList.Add(MetricsConstants.ScheduleNameKey, scheduleName);
        }

        return tagList;
    }

    /// <summary>
    ///     Add an additional tag for information written to metrics. This is purposely
    ///     kept separate from open telemetry activity tracking
    /// </summary>
    /// <param name="tagName"></param>
    /// <param name="value"></param>
    public void SetMetricsTag(string tagName, object value)
    {
        _metricHeaders ??= [];
        _metricHeaders.Add(new KeyValuePair<string, object?>(tagName, value));
    }

    internal void MarkReceived(IListener listener, DateTimeOffset now, DurabilitySettings settings,
        IWireTap? wireTap = null)
    {
        Listener = listener;
        WireTap = wireTap;
        ReceivedAt = now;

        // GH-6821: from here on, expiry, delays and failure stamps on this envelope read the application's clock
        Clock = settings.Clock;

        // If this is a stream with multiple consumers, use the consumer-specific address
        if (listener is ISupportMultipleConsumers multiConsumerListener)
        {
            Destination = multiConsumerListener.ConsumerAddress;
        }
        else
        {
            Destination = listener.Address;
        }

        // GH-6181. Whether it is due reads the application's clock, the one its scheduled time was computed from and
        // the one the scheduled message poller compares it with. ReceivedAt stays on the real clock
        if (Status == EnvelopeStatus.Scheduled ||
            (ScheduledTime.HasValue && ScheduledTime.Value > settings.Clock.GetUtcNow()))
        {
            Status = EnvelopeStatus.Scheduled;
            OwnerId = TransportConstants.AnyNode;
        }
        else
        {
            Status = EnvelopeStatus.Incoming;
            OwnerId = settings.AssignedNodeNumber;
        }
    }

    /// <summary>
    ///     Copy the context-correlation fields (<see cref="CorrelationId"/>,
    ///     <see cref="ConversationId"/>, <see cref="TenantId"/>, <see cref="UserName"/>,
    ///     <see cref="ParentId"/>, <see cref="SagaId"/>) from <paramref name="source"/>
    ///     onto this envelope. Used wherever a wrapped scheduled envelope is unwrapped
    ///     and forwarded so the inner picks up the wrapper's context — the durable
    ///     scheduled-send unwrap path (<c>ScheduledSendEnvelopeHandler</c>) and the
    ///     in-memory tracked-session replay path (<c>TrackedSession.ReplayAll</c>).
    ///     See GH-2571 / PR #2572.
    /// </summary>
    internal void CopyContextCorrelationFrom(Envelope source)
    {
        CorrelationId = source.CorrelationId;
        ConversationId = source.ConversationId;
        TenantId = source.TenantId;
        UserName = source.UserName;
        ParentId = source.ParentId;
        SagaId = source.SagaId;
    }

    /// <summary>
    ///     GH-5138. A copy of a received envelope for one of several handler chains that each run it inline, so
    ///     that each one has an envelope of its own: its own id, attempt count and response
    /// </summary>
    internal Envelope CloneForInlineInvocation()
    {
        var copy = (Envelope)MemberwiseClone();
        copy.Id = IdGenerator();
        copy.Attempts = 0;
        copy.Response = null;
        return copy;
    }

    /// <summary>
    ///     GH-5695. A copy of an envelope received at a partitioned topology's slot for one of the several handler types
    ///     of its message type. It has an id of its own, derived from this envelope's id and the handler type so that
    ///     expanding the same envelope again produces the same copies, a header naming the handler type it runs, and
    ///     this envelope as its parent. Everything else, including the group id, tenant, saga id and the slot it was
    ///     received at, is kept
    /// </summary>
    internal Envelope CloneForPartitionedHandler(Guid id, string handlerTypeKey)
    {
        // Deliberately a plain Envelope rather than a MemberwiseClone: a transport's own envelope type (RabbitMqEnvelope,
        // AzureServiceBusEnvelope and the like) carries the broker delivery, and settling a copy must never settle --
        // ack, nack or requeue -- the original's delivery. A pooled body is materialized into an independent array
        // first, so no copy refers to a rented buffer the original hands back to the pool
        var copy = new Envelope
        {
            _data = SerializedDataIfAny,
            _message = _message,
            _deliverBy = _deliverBy,
            _deliverWithin = _deliverWithin,
            _headers = _headers == null ? new Dictionary<string, string?>() : new Dictionary<string, string?>(_headers),

            Id = id,
            ParentId = Id.ToString(),

            AckRequested = AckRequested,
            SentAt = SentAt,
            ReceivedAt = ReceivedAt,
            Source = Source,
            MessageType = MessageType,
            ReplyUri = ReplyUri,
            ReplyRequested = ReplyRequested,
            ContentType = ContentType,
            CorrelationId = CorrelationId,
            SagaId = SagaId,
            ConversationId = ConversationId,
            Destination = Destination,
            TenantId = TenantId,
            UserName = UserName,
            AcceptedContentTypes = AcceptedContentTypes,
            TopicName = TopicName,
            EndpointName = EndpointName,
            GroupId = GroupId,
            DeduplicationId = DeduplicationId,
            PartitionKey = PartitionKey,
            KeepUntil = KeepUntil,

            Serializer = Serializer,
            ResponseType = ResponseType,
            DoNotCascadeResponse = DoNotCascadeResponse,
            AlwaysPublishResponse = AlwaysPublishResponse,
            IsResponse = IsResponse,
            Status = Status,
            OwnerId = OwnerId,
            WireTap = WireTap,
            Store = Store
        };

        copy._headers[EnvelopeConstants.PartitionedHandlerTypeKey] = handlerTypeKey;

        // The listener is what a requeue or an inline retry's cooldown asks, but a listener that recovered the original
        // from the message store completes by marking the original's row, which is the original's business alone
        if (Listener is not IRecoveredEnvelopeListener) copy.Listener = Listener;

        return copy;
    }

    /// <summary>
    ///     Create a new Envelope that is a response to the current
    ///     Envelope
    /// </summary>
    /// <param name="message"></param>
    /// <returns></returns>
    internal Envelope CreateForResponse(object message)
    {
        var child = new Envelope
        {
            Message = message,
            CorrelationId = CorrelationId,
            ConversationId = Id,
            SagaId = SagaId,
            TenantId = TenantId
        };

        if (message.GetType().ToMessageTypeName() == ReplyRequested)
        {
            child.Destination = ReplyUri;
            child.AcceptedContentTypes = AcceptedContentTypes;
        }

        if (message is ISerializable)
        {
            child.Serializer = IntrinsicSerializer.Instance;
            child.ContentType = IntrinsicSerializer.MimeType;
        }

        return child;
    }

    /// <summary>
    /// GH-5556. On the Fault&lt;T&gt; that compensates a saga's own failed handler in this process: the live exception,
    /// so a <c>Compensate(T, TException)</c> method can take it. Never serialized
    /// </summary>
    internal Exception? CompensatingException { get; set; }

    /// <summary>
    /// GH-5661. The FailureLogLevel of the handler executing this envelope, stamped by the executor before the
    /// handler runs, so a requeue or reschedule logs at the level of the handler that actually failed. Asking the
    /// handler graph for "the" handler of the message type instead throws for a message type handled by more
    /// than one handler type (separated mode). Never serialized
    /// </summary>
    internal LogLevel? HandlerFailureLogLevel { get; set; }

    /// <summary>
    /// GH-5554. The durable faults to write in the same transaction as this envelope's dead-letter move, while it is
    /// being moved. Never serialized
    /// </summary>
    internal DeadLetterFaults? DeadLetterFaults { get; set; }

    /// <summary>
    /// GH-6673. Why the handler executing this envelope stopped before it ran, when a required entity it loads was not
    /// found and the chain logged and stopped rather than threw: "the required SubmittedCartData ('submittedCartData')
    /// was not found". Wolverine counts that execution a success, so a tracked session's records would otherwise say
    /// only MessageSucceeded. Set on a miss only, never serialized
    /// </summary>
    internal string? StoppedBecause { get; set; }

    internal ValueTask StoreAndForwardAsync()
    {
        if (_enqueued)
        {
            throw new InvalidOperationException("This envelope has already been enqueued");
        }

        if (Sender == null)
        {
            throw new InvalidOperationException("This envelope has not been routed");
        }

        _enqueued = true;

        return Sender.StoreAndForwardAsync(this);
    }

    internal void PrepareForIncomingPersistence(DateTimeOffset now, DurabilitySettings settings)
    {
        Status = IsScheduledForLater(now)
            ? EnvelopeStatus.Scheduled
            : EnvelopeStatus.Incoming;

        OwnerId = Status == EnvelopeStatus.Incoming
            ? settings.AssignedNodeNumber
            : TransportConstants.AnyNode;
    }

    internal async ValueTask QuickSendAsync()
    {
        if (_enqueued)
        {
            throw new InvalidOperationException("This envelope has already been enqueued");
        }

        if (Sender == null)
        {
            throw new InvalidOperationException("This envelope has not been routed");
        }

        _enqueued = true;

        if (Sender.Latched)
        {
            // If the sender is latched, it indicates that the endpoint is currently unavailable 
            // (e.g., due to a network disconnection or a failure in the transport).
            // In such cases, we should *not* attempt to send the message immediately.
            //
            // Instead, if the sender is a SendingAgent, we explicitly mark the envelope as failed 
            // so that it will be retried later when the connection is re-established. 
            //
            // This conditional block ensures that latched agents skip enqueuing the message, 
            // but still track the failure to maintain durability and retry logic.
            if (Sender is SendingAgent sendingAgent)
            {
                await sendingAgent.MarkProcessingFailureAsync(this, null);
            }

            return;
        }

        if (Sender.Endpoint?.TelemetryEnabled ?? false)
        {
            using var activity = WolverineTracing.StartSending(this);
            try
            {
                await Sender.EnqueueOutgoingAsync(this);
            }
            finally
            {
                activity?.Stop();
            }
        }
        else
        {
            await Sender.EnqueueOutgoingAsync(this);
        }
    }

    /// <summary>
    ///     Is this envelope for a "ping" message used by Wolverine to evaluate
    ///     whether a sending endpoint can be restarted
    /// </summary>
    /// <returns></returns>
    public bool IsPing()
    {
        return MessageType == PingMessageType;
    }

    public static Envelope ForPing(Uri destination)
    {
        return new Envelope
        {
            MessageType = PingMessageType,
            Data = [1, 2, 3, 4],
            ContentType = "wolverine/ping",
            Destination = destination,
            
            // According to both AWS SQS & Azure Service Bus docs, it does no
            // harm to send a session identifier to a non-FIFO queue, and it's 
            // most certainly needed for FIFO queues
            GroupId = Guid.NewGuid().ToString()
        };
    }

    /// <summary>
    /// GH-5310. The span <see cref="WolverineTracing.StartExecuting"/> started for the current execution of this
    /// envelope. The generated handler tags this span (handler type, saga and stream ids, audited members) through
    /// <see cref="WolverineTracing.MessageActivity"/> rather than <see cref="Activity.Current"/>, which a
    /// persistence integration may have moved onto its own span by the time those frames run.
    /// </summary>
    internal Activity? ExecutingActivity;

    internal void WriteTags(Activity activity)
    {
        activity.MaybeSetTag(WolverineTracing.MessagingSystem, Destination?.Scheme); // This needs to vary
        activity.MaybeSetTag(WolverineTracing.MessagingDestination, Destination);
        activity.SetTag(WolverineTracing.MessagingMessageId, Id);
        activity.SetTag(WolverineTracing.MessagingConversationId, CorrelationId);
        activity.SetTag(WolverineTracing.MessageType, MessageType); // Wolverine specific
        activity.MaybeSetTag(WolverineTracing.PayloadSizeBytes, MessagePayloadSize);
        activity.MaybeSetTag(MetricsConstants.TenantIdKey, TenantId);
        activity.MaybeSetTag(WolverineTracing.SagaId, SagaId);

        // GH-6343. The actor a message is for, so a trace can be found by actor
        if (ActorId is { } actorId)
        {
            activity.SetTag(WolverineTracing.ActorId, actorId);
            activity.MaybeSetTag(WolverineTracing.ActorAlias, Wolverine.Actors.ActorIdentity.AliasOf(actorId));
        }

        // True when this envelope was scheduled for delayed delivery and is
        // now being processed (or sent) past its ScheduledTime. Useful for
        // trace consumers that want to distinguish a saga-timeout
        // re-entrance from an immediate-delivery handle.
        if (ScheduledTime.HasValue)
        {
            activity.SetTag(WolverineTracing.MessageScheduled, true);
        }

        // An occurrence published by opts.Schedules carries its schedule's name in a header;
        // surfacing it as a tag is what lets trace consumers (CritterWatch among them) attribute
        // the handler span to the cron job that caused it.
        if (TryGetHeader(RecurringMessage.HeaderKey, out var scheduleName))
        {
            activity.MaybeSetTag(WolverineTracing.ScheduleName, scheduleName);
        }

        // ...and which firing of that schedule this span belongs to. Trace-only by design: the
        // instant takes a distinct value every occurrence, so it is fine on a span and would be
        // unbounded cardinality on a metric.
        if (TryGetHeader(RecurringMessage.OccurrenceHeaderKey, out var occurrence))
        {
            activity.MaybeSetTag(WolverineTracing.ScheduleOccurrence, occurrence);
        }
    }

    /// <summary>
    ///     Serializes the message now when its serializer is an <see cref="IAsyncMessageSerializer" />, so that a
    ///     later synchronous read of <see cref="Data" />, like the one every message store does when it writes the
    ///     envelope, finds the bytes in place instead of blocking on the async serializer
    /// </summary>
    internal ValueTask SerializeAheadAsync()
    {
        return Serializer is IAsyncMessageSerializer && _message != null ? EnsureDataAsync() : ValueTask.CompletedTask;
    }

    /// <summary>
    ///     Serializes the message unless the bytes already exist, awaiting an <see cref="IAsyncMessageSerializer" />
    ///     where reading <see cref="Data" /> would block on it
    /// </summary>
    internal async ValueTask EnsureDataAsync()
    {
        if (MessagePayloadSize == null)
        {
            await GetDataAsync().ConfigureAwait(false);
        }
    }

    internal ValueTask PersistAsync(IEnvelopeTransaction transaction)
    {
        if (Sender is { IsDurable: true })
        {
            if (Sender.Latched)
            {
                OwnerId = TransportConstants.AnyNode;
            }

            return new ValueTask(transaction.PersistAsync(this));
        }

        return ValueTask.CompletedTask;
    }

    internal bool IsFromLocalDurableQueue()
    {
        return Sender is DurableLocalQueue;
    }

    internal void MaybeCorrectReplyUri()
    {
        // GH-7088. The answer to an actor ask goes to the caller's node control endpoint, whose transport is rarely the
        // one the ask arrived on. With the scheme of the slot it named an endpoint that does not exist, so no ask from
        // another node was ever answered
        if (HasHeaders && Headers.ContainsKey(EnvelopeConstants.ActorAskKey)) return;

        if (ReplyUri != null && Destination != null)
        {
            ReplyUri = ReplyUri.MaybeCorrectScheme(Destination.Scheme);
        }
    }

    internal DeliveryOptions ToDeliveryOptions()
    {
        return new DeliveryOptions
        {
            AckRequested = AckRequested,
            DeduplicationId = DeduplicationId,
            DeliverBy = DeliverBy,
            Headers = Headers,
            IsResponse = IsResponse,
            PartitionKey = PartitionKey,
            TenantId = TenantId,
            ScheduledTime = ScheduledTime,
            SagaId = SagaId
        };
    }

    internal void ClearAnyScheduling()
    {
        Status = EnvelopeStatus.Incoming;
        ScheduledTime = null;
    }

    /// <summary>
    /// Zero every settable field so this envelope can be safely returned to
    /// an <see cref="Microsoft.Extensions.ObjectPool.ObjectPool{T}"/>. Hand-
    /// rolled rather than reflective so the JIT inlines it on the hot path;
    /// the <c>Reset_zeroes_every_settable_property</c> guard test
    /// (CoreTests) reflects over <see cref="Envelope"/>'s public surface
    /// post-Reset to catch drift when new fields are added without being
    /// zeroed here. See wolverine#2726.
    ///
    /// Reset is intentionally <b>not</b> equivalent to <c>new Envelope()</c>:
    /// a freshly-constructed envelope assigns <see cref="Id"/> from
    /// <see cref="IdGenerator"/> and <see cref="SentAt"/> from
    /// <see cref="DateTimeOffset.UtcNow"/>. Reset zeroes both — the pool
    /// consumer must re-stamp Id / SentAt before use. That's a deliberate
    /// shape: the pool only returns "blank slates"; framing values are the
    /// consumer's responsibility.
    /// </summary>
    internal void Reset()
    {
        // Private backing fields (Envelope.cs)
        // GH-4333: hand any pooled payload buffer back BEFORE dropping the reference to it. Reset is
        // the one point the runtime has already decided this envelope is finished with -- the same
        // decision that makes re-pooling the envelope itself safe.
        releasePooledBody();
        _data = null;
        _deliverBy = null;
        _deliverWithin = null;
        _message = null;
        _scheduleDelay = null;
        _scheduledTime = null;
        _headers = null;

        // Private backing fields (Envelope.Internals.cs)
        _enqueued = false;
        _metricHeaders = null;
        _startTimestamp = 0L;
        _elapsedMs = 0L;

        // Public settable properties — wire-protocol surface (Envelope.cs)
        AckRequested = false;
        Attempts = 0;
        SendAttempts = 0;
        SentAt = default;
        ReceivedAt = null;
        Source = null;
        MessageType = null;
        ReplyUri = null;
        ContentType = null;
        CorrelationId = null;
        SagaId = null;
        ConversationId = Guid.Empty;
        Destination = null;
        ParentId = null;
        TenantId = null;
        UserName = null;
        AcceptedContentTypes = DefaultAcceptedContentTypes;
        Id = Guid.Empty;
        ReplyRequested = null;
        TopicName = null;
        EndpointName = null;
        WasPersistedInOutbox = false;
        GroupId = null;
        DeduplicationId = null;
        PartitionKey = null;
        RoutingInformation = null;
        Offset = 0L;
        PartitionId = null;
        KeepUntil = null;

        // Public / internal settable properties — runtime-only (Envelope.Internals.cs)
        WasPersistedInInbox = false;
        CompensatingException = null;
        HandlerFailureLogLevel = null;
        DeadLetterFaults = null;
        StoppedBecause = null;
        LeftInInboxForRecovery = false;
        PersistedBeforeCompletion = false;
        WasTrackedAsReceived = false;
        Serializer = null;
        ResponseType = null;
        Response = null;
        DoNotCascadeResponse = false;
        AlwaysPublishResponse = false;
        Status = default;
        OwnerId = 0;
        InBatch = false;
        BatchGroupId = null;
        ActorActivation = null;
        ActorReminderTick = null;
        ActorAskRefusal = null;
        ActorAskDeadlinePassed = false;
        ActorMailboxOverflow = null;
        ActorMailboxOverflowDiscards = false;
        ActorFinalFailure = null;
        FromPool = false;
        Sender = null;
        Listener = null;
        Clock = null;
        IsResponse = false;
        Failure = null;
        Batch = null;
        BatchPendingSettled = false;
        BatchPipelineCounted = false;
        BatchPlace = null;
        HasBeenAcked = false;
        HasSentFailureAcknowledgement = false;
        AckAttempts = 0;
        OutboxFence = 0;
        WireTap = null;
        Store = null;
    }

    internal bool IsEmpty()
    {
        return (_message == null && (_data == null || (MessageType.IsEmpty()))) ;
    }
}