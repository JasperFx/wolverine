namespace Wolverine;

/// <summary>
///     Instrument names, units and tag keys of Wolverine's OpenTelemetry metrics. Every instrument is published on
///     the single <see cref="MeterName" /> meter and named in the dotted <c>wolverine.*</c> form (7.0, GH-5128):
///     dots between namespace segments, underscores inside a multi-word segment.
/// </summary>
public class MetricsConstants
{
    /// <summary>
    ///     The name of the <see cref="System.Diagnostics.Metrics.Meter" /> every Wolverine runtime publishes its
    ///     metrics on, so <c>AddMeter("Wolverine")</c> collects them. The service is identified by the
    ///     OpenTelemetry resource and by the <see cref="SourceKey" /> tag on every measurement, not by the meter
    ///     name (before 7.0 the meter was named <c>Wolverine:{ServiceName}</c>).
    /// </summary>
    public const string MeterName = "Wolverine";

    public const string MessagesSent = "wolverine.messages.sent";
    public const string ExecutionTime = "wolverine.execution.time";
    public const string MessagesSucceeded = "wolverine.messages.succeeded";
    public const string DeadLetterQueue = "wolverine.dead_letter_queue";
    public const string FaultPublishFailures = "wolverine.fault_publish.failures";
    public const string EffectiveMessageTime = "wolverine.effective.time";

    public const string Milliseconds = "Milliseconds";
    public const string Messages = "Messages";
    public const string Requests = "Requests";
    public const string Connections = "Connections";

    // GH-6448: the units of the gRPC deduplication outcomes and of the idempotency guard's early rotations
    public const string Calls = "Calls";
    public const string Rotations = "Rotations";

    public const string InboxCount = "wolverine.inbox.count";
    public const string OutboxCount = "wolverine.outbox.count";
    public const string ScheduledCount = "wolverine.scheduled.count";

    // GH-6426. Open saga instances per saga type, from the same durability metrics sweep as the three counts above,
    // tagged with SourceKey, DatabaseKey (where the database is named) and SagaTypeKey. Summed over the tenants kept in
    // the database: the tenant is never a metric tag; IWolverineObserver.SagaCounts carries it
    public const string SagasOpen = "wolverine.sagas.open";
    public const string Sagas = "Sagas";

    /// <summary>GH-6426. The saga state type's full name in code, on <see cref="SagasOpen" /></summary>
    public const string SagaTypeKey = "wolverine.saga.type";

    // Connection budget, tagged by ServerKey. Server-scoped rather than database-scoped: the
    // connections are a resource of the server, shared by every database on it. See #3397.
    public const string DatabaseConnectionCount = "wolverine.database.connection.count";
    public const string DatabaseConnectionBudget = "wolverine.database.connection.budget";

    // marten#6420. Agents without a node, reported by the leader and tagged with SourceKey, AgentSchemeKey and
    // UnplacedReasonKey (the name of a Runtime.Agents.UnplacedReason)
    public const string AgentsUnplaced = "wolverine.agents.unplaced";
    // In braces, as OpenTelemetry writes a count: any other unit becomes part of the name in Prometheus
    public const string Agents = "{agent}";
    public const string AgentSchemeKey = "wolverine.agent.scheme";
    public const string UnplacedReasonKey = "wolverine.agent.unplaced_reason";

    // GH-4048. Broker lease renewal for envelopes queued but not yet settled under EndpointMode.NativeAck.
    // "lost" is split by LeaseLossStageKey because the two halves mean different things: "not-started" is
    // duplication that was PREVENTED (the queued copy is dropped without being completed or deferred),
    // "executing" is duplication that was REALIZED and can only be reported. A rising "executing" count is
    // the operator's signal that lane depth has outgrown the configured lease.
    public const string LeasesRenewed = "wolverine.leases.renewed";
    public const string LeasesLost = "wolverine.leases.lost";
    public const string LeaseCeilingReached = "wolverine.lease.ceiling_reached";
    public const string LeaseLossStageKey = "lease.loss.stage";

    // GH-4199. Opt-in in-memory duplicate suppression (GH-3710) dropped duplicates with nothing but a
    // LogDebug, so neither question an operator actually asks was answerable: "is my redelivery rate normal"
    // and "is the guard's window big enough". EarlyRotation is the second one -- a rotation forced by the
    // MaxTracked ceiling rather than by the clock means the effective window is SHORTER than the configured
    // one, which is otherwise indistinguishable from a healthy deployment.
    public const string DuplicatesSuppressed = "wolverine.duplicates.suppressed";
    public const string IdempotencyEarlyRotation = "wolverine.idempotency.early_rotation";

    // GH-5450. Namespaced because the bare "message.type" is an old OpenTelemetry RPC semantic-convention
    // attribute (now rpc.message.type), and backends that migrate old semconv names on ingest (Dash0) renamed
    // Wolverine's tag to rpc_message_type. The tracing tag (WolverineTracing.MessageType) is unaffected.
    public const string MessageTypeKey = "wolverine.message.type";
    public const string MessageDestinationKey = "message.destination";
    public const string TenantIdKey = "tenant.id";
    public const string MessagesReceived = "wolverine.messages.received";
    public const string MessagesFailed = "wolverine.execution.failure";
    public const string ExceptionType = "exception.type";
    public const string SourceKey = "source";

    // GH-4445. The opts.Schedules schedule that published an occurrence, so the success / failure /
    // effective-time counters can be sliced per cron job. Bounded cardinality -- schedule names are
    // operator-defined and finite. The occurrence INSTANT is deliberately not here; it is a trace
    // tag only, because one series per firing is unbounded.
    public const string ScheduleNameKey = "schedule.name";

    // GH-5320. Occurrences of a SkipWhileRunning() recurring schedule that came due while the previous
    // occurrence was still being handled, and so were skipped. Tagged with ScheduleNameKey.
    public const string RecurringOccurrencesSkipped = "wolverine.recurring.occurrences_skipped";

    // GH-7004. Envelopes a buffered (in memory) sending agent dropped, oldest first, from what it set aside for retry
    // while its sending circuit was open, past the endpoint's MaximumEnvelopeRetryStorage. Tagged with
    // MessageDestinationKey (the endpoint) and SourceKey. A durable endpoint never drops: its envelopes stay in the outbox
    public const string SendingEnvelopesDropped = "wolverine.sending.envelopes_dropped";

    // How each request carrying an idempotency key ended: one measurement per request answered as a repeat or whose
    // claim was kept, tagged with DeduplicationOutcomeKey. A first request that fails gives its claim back and is not
    // counted.
    public const string DeduplicationOutcomes = "wolverine.http.deduplication.outcomes";
    public const string DeduplicationOutcomeKey = "wolverine.deduplication.outcome";

    // GH-5613. One measurement per message a [Deduplicated] handler chain refused as a duplicate or kept the claim of,
    // per chain, since each chain claims its own id (GH-5133).
    public const string MessageDeduplicationOutcomes = "wolverine.deduplication.outcomes";

    // GH-6343. The actor runtime. Every tag is bounded by configuration: the actor alias, the slot topology and slot
    // index, the reminder name, the passivation reason and the step transition. The actor id and the tenant are
    // deliberately never metric tags; the id is a tag on the handling span only (WolverineTracing.ActorId)
    public const string ActorsLoaded = "wolverine.actors.loaded";
    public const string ActorActivations = "wolverine.actors.activations";
    public const string ActorPassivations = "wolverine.actors.passivations";
    public const string ActorCompletions = "wolverine.actors.completions";
    public const string ActorLoadFailures = "wolverine.actors.load_failures";
    public const string ActorMailboxDepth = "wolverine.actors.mailbox.depth";
    public const string ActorMailboxWait = "wolverine.actors.mailbox.wait";
    public const string ActorRemindersFired = "wolverine.actors.reminders.fired";
    public const string ActorReminderLateness = "wolverine.actors.reminders.lateness";
    public const string ActorStepsRunning = "wolverine.actors.steps.running";
    public const string ActorStepsEnded = "wolverine.actors.steps.ended";

    // GH-6942. The depth of an actor's mailbox each message found when it arrived, by alias only; messages a full mailbox
    // turned away, by alias and overflow policy; mailboxes that reached the deep-mailbox warning
    public const string ActorMailboxDepthAtEnqueue = "wolverine.actors.mailbox.depth_at_enqueue";
    public const string ActorMailboxOverflows = "wolverine.actors.mailbox.overflows";
    public const string ActorMailboxDeep = "wolverine.actors.mailbox.deep";

    // GH-6943. Actors parked, by alias and why (failures, or a full mailbox under the Park policy)
    public const string ActorsParked = "wolverine.actors.parked";

    public const string Actors = "Actors";
    public const string Reminders = "Reminders";
    public const string Steps = "Steps";

    /// <summary>GH-6343. The actor type's alias, on the actor instruments and on the handling instruments of an actor's messages</summary>
    public const string ActorAliasKey = "wolverine.actor.alias";
    public const string ActorTopologyKey = "wolverine.actor.topology";
    public const string ActorSlotKey = "wolverine.actor.slot";
    public const string ActorPassivationReasonKey = "wolverine.actor.passivation.reason";
    public const string ActorReminderKey = "wolverine.actor.reminder";
    public const string ActorStepTransitionKey = "wolverine.actor.step.transition";
    public const string ActorMailboxOverflowKey = "wolverine.actor.mailbox.overflow";
    public const string ActorParkReasonKey = "wolverine.actor.park.reason";

    // GH-5831. One measurement per gRPC call to a [Deduplicated] method that was refused as a duplicate or kept its
    // claim, tagged with DeduplicationOutcomeKey, RpcServiceKey and RpcMethodKey. The gRPC twin of DeduplicationOutcomes.
    public const string GrpcDeduplicationOutcomes = "wolverine.grpc.deduplication.outcomes";

    // The OpenTelemetry RPC semantic convention names for the fully qualified gRPC service and the method within it
    public const string RpcServiceKey = "rpc.service";
    public const string RpcMethodKey = "rpc.method";

    public const string MessageHandlerKey = "wolverine.message.handler";
    public const string DatabaseKey = "database";
    public const string ServerKey = "server";
}