namespace Wolverine;

public static class EnvelopeConstants
{
    public const string JsonContentType = "application/json";
    public const string CorrelationIdKey = "correlation-id";
    public const string SagaIdKey = "saga-id";
    public const string IdKey = "id";
    public const string ConversationIdKey = "conversation-id";
    public const string ContentTypeKey = "content-type";
    public const string SourceKey = "source";
    public const string ReplyRequestedKey = "reply-requested";
    public const string DestinationKey = "destination";
    public const string ReplyUriKey = "reply-uri";
    public const string ExecutionTimeKey = "time-to-send";
    public const string SentAtKey = "sent-at";
    public const string AttemptsKey = "attempts";
    public const string AckRequestedKey = "ack-requested";
    public const string MessageTypeKey = "message-type";
    public const string AcceptedContentTypesKey = "accepted-content-types";
    public const string DeliverByKey = "deliver-by";
    public const string ParentIdKey = "parent-id";
    public const string IsResponseKey = "is-response";
    public const string TenantIdKey = "tenant-id";
    public const string GroupIdKey = "group-id";
    public const string DeduplicationIdKey = "deduplication-id";
    public const string PartitionKey = "partition-key";
    public const string TopicNameKey = "topic-name";
    public const string KeepUntilKey = "keep-until";
    public const string UserNameKey = "user-name";
    public const string CausationIdKey = "causation-id";

    /// <summary>
    ///     GH-6255. The identity of the actor a message is for, <c>actor://{name}/{id}</c>. A loose
    ///     <see cref="Envelope.Headers" /> entry rather than a mapped envelope property, so it travels through every
    ///     transport and the envelope serializer without changing any of them, and costs nothing for a message that is
    ///     not for an actor.
    /// </summary>
    public const string ActorIdKey = "actor-id";

    /// <summary>
    ///     GH-6257. The name of the actor reminder an envelope delivers
    /// </summary>
    public const string ActorReminderKey = "actor-reminder";

    /// <summary>
    ///     Actors wave 2 (GH-6939 / GH-6940). The actors an envelope acts for, as their identities
    ///     (<c>actor://{name}/{id}</c>), oldest first and separated by a single space. The last one is the envelope's
    ///     origin, the actor that sent it. On an ask through an actor's mailbox every listed actor is waiting on the
    ///     answer; on a request-then-continue request the one listed actor is the asker, which does not wait. A loose
    ///     <see cref="Envelope.Headers" /> entry like <see cref="ActorIdKey" />, so it travels through every transport
    ///     and the envelope serializer unchanged. It is never copied onto the messages a handler sends
    /// </summary>
    public const string ActorCallChainKey = "actor-call-chain";

    /// <summary>
    ///     GH-6940. The id of an actor's request-then-continue request, on the request and on the reply that answers it,
    ///     so the asking actor can tell which request a reply belongs to
    /// </summary>
    public const string ActorRequestIdKey = "actor-request-id";

    /// <summary>
    ///     GH-7088. Marks a reply to an actor's request that was given with the request's reply token, from outside a
    ///     Wolverine handler. The value is when the token expires, in Unix milliseconds, and never the token itself
    /// </summary>
    public const string ActorReplyTokenExpiryKey = "actor-reply-token-expiry";

    /// <summary>
    ///     GH-6939. Marks an ask through an actor's mailbox: the caller waits for the answer, and every actor in the
    ///     envelope's <see cref="ActorCallChainKey" /> waits with it
    /// </summary>
    public const string ActorAskKey = "actor-ask";

    /// <summary>
    ///     GH-6939. On the failure acknowledgement of an ask that the actor's node refused without running it: why
    ///     (Paused, Parked)
    /// </summary>
    public const string ActorAskRefusedKey = "actor-ask-refused";

    /// <summary>GH-6939. On the failure acknowledgement of an ask whose handler failed</summary>
    public const string ActorAskFailedKey = "actor-ask-failed";

    /// <summary>
    ///     The W3C id of the failed processing attempt that an error handling continuation retried, requeued or
    ///     rescheduled. The next attempt's span carries it as an <see cref="System.Diagnostics.ActivityLink" />.
    ///     Deliberately a loose <see cref="Envelope.Headers" /> entry rather than a mapped envelope property, so an
    ///     envelope that is never retried pays nothing for it in any transport mapper or in the envelope
    ///     serializer. See GH-4398.
    /// </summary>
    public const string PreviousAttemptActivityIdKey = "previous-attempt-activity-id";

    public const string StartsNewLinkedTraceKey = "starts-new-linked-trace";

    /// <summary>
    ///     GH-5695. On a copy of a message that a partitioned topology's slot made for one of the several handler types
    ///     of the message type: the handler type the copy runs. A slot runs a message with this header in that one
    ///     handler type, and expands a message without it into one copy per handler type
    /// </summary>
    public const string PartitionedHandlerTypeKey = "wolverine-handler-type";

    /// <summary>
    ///     Legacy timestamp format retained for reading older transport headers and persisted envelopes.
    ///     New transport headers use the invariant round-trip format ("o").
    /// </summary>
    internal const string TransportHeaderDateTimeFormat = "yyyy-MM-dd HH:mm:ss:ffffff Z";
}