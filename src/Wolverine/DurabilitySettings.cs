using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Transports;

namespace Wolverine;

public enum DurabilityMode
{
    /// <summary>
    /// The durability agent will be optimized to run in a single node. This is very useful
    /// for local development where you may be frequently stopping and restarting the service
    ///
    /// All known agents will automatically start on the local node. The recovered inbox/outbox
    /// messages will start functioning immediately
    /// </summary>
    Solo,

    /// <summary>
    /// Normal mode that assumes that Wolverine is running on multiple load balanced nodes
    /// with messaging active
    /// </summary>
    Balanced,

    /// <summary>
    /// Disables all message persistence to optimize Wolverine for usage within serverless functions
    /// like AWS Lambda or Azure Functions. Requires that all endpoints be inline
    /// </summary>
    Serverless,

    /// <summary>
    /// Optimizes Wolverine for usage as strictly a mediator tool. This completely disables all node
    /// persistence including the inbox and outbox
    /// </summary>
    MediatorOnly,

    /// <summary>
    /// The same lean runtime as <see cref="Serverless"/> -- no node registration, no node agents,
    /// no leader election, no local queues and no background durability timers -- but the message
    /// store's transactional outbox stays active. Outgoing envelopes are persisted inside the
    /// handler's transaction with an owner of "any node" (0), and are recovered by an externally
    /// triggered durability pass. See GH-5016
    /// </summary>
    ServerlessWithOutbox
}

/// <summary>
/// GH-4569. The part a node plays in a Balanced cluster during a blue/green rollout
/// </summary>
public enum NodeRole
{
    /// <summary>
    /// The default. The node handles messages and runs whatever agents the leader assigns it
    /// </summary>
    Serving,

    /// <summary>
    /// The node only warms up the projections of a new release before it is cut over to. It takes part in
    /// the agent cluster through the control queue, but never leads, never handles application messages,
    /// never recovers or schedules persisted envelopes, and only runs the projection agents that no
    /// serving node declares -- in rebuild mode, so their side effects are not published. Restart the
    /// node as <see cref="Serving"/> to cut over to it
    /// </summary>
    Warmup
}

/// <summary>
/// GH-6994. Which node succeeds a leader that leaves the cluster (see
/// <see cref="DurabilitySettings.HandOverAgentsOnShutdown" /> and <see cref="Wolverine.Runtime.IAgentRuntime.LeaveClusterAsync" />)
/// </summary>
public enum LeaderSuccession
{
    /// <summary>
    /// The default, and the behaviour before 7.5: whichever node takes the leadership lock first. A node that leaves tells
    /// the oldest node that can lead first, so in practice that one usually succeeds it
    /// </summary>
    OldestFirst,

    /// <summary>
    /// The newest node that stays and can lead succeeds a leader that leaves the cluster. In a rolling deploy that is
    /// usually a node with the new release. An older node leaves the leadership to it for one health check period (at
    /// least five seconds) before it tries to take it, in case the newest node cannot lead. A leader that stops without
    /// leaving the cluster, or dies, is still succeeded by whichever node takes the leadership lock first
    /// </summary>
    NewestFirst
}

/// <summary>
/// Controls how Wolverine chooses to identify received message uniqueness in message storage
/// </summary>
public enum MessageIdentity
{
    /// <summary>
    /// The default, "classic" behavior where Wolverine only identifies a received message by the unique message id
    /// </summary>
    IdOnly,
    
    /// <summary>
    /// Opt in to make Wolverine identify a received message by the combination of the message id and destination
    /// (received_at), so a single Wolverine process can receive the same message from multiple external listeners --
    /// one per handler type in a "Modular Monolith", for example
    /// </summary>
    IdAndDestination
}

public class DurabilitySettings : IDescribeMyself
{
    private readonly CancellationTokenSource _cancellation = new();
    private TenantIdStyle _tenantIdStyle = TenantIdStyle.CaseSensitive;

    /// <summary>
    /// For systems that use multi-tenancy, this controls how Wolverine does or does not "correct" the supplied tenant
    /// id, with the default behavior being to use case-sensitive tenant ids.
    ///
    /// Use the IServiceCollection.CritterStackDefaults() method to change this 
    /// </summary>
    public TenantIdStyle TenantIdStyle
    {
        get => _tenantIdStyle;
        internal set
        {
            _tenantIdStyle = value;
            TenantIdStyleHasChanged = true;
        }
    }
    
    internal bool TenantIdStyleHasChanged { get; set; }

    /// <summary>
    ///     Set by tenancy integrations (e.g. Wolverine's conjoined EF Core multi-tenancy)
    ///     that need the message store to provision its wolverine_tenants registry table
    ///     even without database-per-tenant master table tenancy
    /// </summary>
    public bool TenantRegistryRequired { get; set; }

    /// <summary>
    ///     How long a tenant database list discovered from a dynamic tenancy source stays current before
    ///     the next bulk enumeration re-reads it. <b>Defaults to zero — every bulk enumeration re-reads
    ///     the list, exactly as it always has.</b> Raise it to bound how often a large tenant fleet goes
    ///     back to the tenant registry.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Concurrent callers always share one refresh regardless of this value, and that sharing is not
    ///     opt-in. It is also the half that actually closes the connection storm this exists for: the cost
    ///     was every concurrent caller and every retry opening its own connection to the registry, not the
    ///     frequency of a single refresh.
    ///     </para>
    ///     <para>
    ///     Only applies to <see cref="DatabaseCardinality.DynamicMultiple" /> sources, where discovery is a
    ///     round trip to the tenant registry. A lookup that misses — <c>FindDatabaseAsync</c> — always
    ///     forces past this window, so a newly provisioned tenant database is never invisible to a
    ///     single-database lookup for this long.
    ///     </para>
    ///     <para>
    ///     A non-zero value does mean a database provisioned moments ago can be missing from a BULK
    ///     enumeration (<c>FindAllAsync</c>) until the window elapses. That is fine for the durability
    ///     sweeps, which is what the value is for; it is not fine for an application that provisions a
    ///     tenant and immediately expects to enumerate it, which is why zero is the default.
    ///     </para>
    /// </remarks>
    public TimeSpan TenantDatabaseListStaleTime { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// If set, this establishes a default database schema name for all registered message
    /// storage databases. Use this with a modular monolith approach where all modules target the same physical database. The default is null.
    /// </summary>
    public string? MessageStorageSchemaName { get; set; } = null;
    
    /// <summary>
    /// Control and optimize the durability agent behavior within Wolverine applications
    /// </summary>
    public DurabilityMode Mode { get; set; } = DurabilityMode.Balanced;

    /// <summary>
    /// Opt-in reconciliation for when more than one registered message store claims the <c>Main</c> role
    /// (GH-3226) — e.g. an event-store-backed main store (Marten / Polecat <c>IntegrateWithWolverine()</c>)
    /// combined with a database-backed transport (the SQL Server / PostgreSQL queues) that also registers an
    /// implicit <c>Main</c> store. The callback receives every <c>Main</c>-tagged store and returns the one to
    /// keep as <c>Main</c>; the others are demoted to <c>Ancillary</c> instead of Wolverine throwing
    /// "There must be exactly one message store tagged as the 'main' store". When left null (the default) the
    /// strict single-Main validation is enforced. Return null from the callback to also fall back to the
    /// strict validation.
    /// </summary>
    public Func<IReadOnlyList<Wolverine.Persistence.Durability.IMessageStore>,
        Wolverine.Persistence.Durability.IMessageStore?>? ResolveMainStoreOnConflict { get; set; }

    /// <summary>
    /// Direct Wolverine on how it judges the identity of a received message in the durable inbox. The default is
    /// <see cref="Wolverine.MessageIdentity.IdOnly"/>. Switch to <see cref="Wolverine.MessageIdentity.IdAndDestination"/>
    /// when a broker can deliver one message to several durable listening endpoints in the same process -- Wolverine
    /// gives every handler type of a message type its own handler chain, often on a listening endpoint of its own, so
    /// in a "Modular Monolith" those copies share an envelope id. The two give the inbox table a different primary
    /// key, so changing this changes the database schema
    /// </summary>
    public MessageIdentity MessageIdentity { get; set; } = MessageIdentity.IdOnly;

    /// <summary>
    /// GH-4012. The maximum number of times Wolverine will try to settle (ack/nack) a single broker
    /// delivery before giving up and letting the broker redeliver it.
    ///
    /// This is a budget shared across the whole completion path via <c>Envelope.AckAttempts</c>,
    /// which is the point: <c>RetryBlock.MaximumAttempts</c> bounds retries within a single
    /// <c>PostAsync</c>, but the durable path stacks two of them
    /// (<c>DurableReceiver._completeBlock</c> -> <c>Listener.CompleteAsync</c> ->
    /// <c>RabbitMqChannelCallback.Complete</c>), so their budgets multiplied to nine broker round
    /// trips with neither block able to see the other's count.
    ///
    /// Note this cannot bound a redeliver -> dedupe -> re-ack loop: every redelivery constructs a
    /// brand new envelope, so the counter starts over. Only a broker-side delivery count can do
    /// that.
    /// </summary>
    public int MaximumAckAttempts { get; set; } = 3;

    /// <summary>
    /// GH-4012 item 4. The most times a broker may <b>deliver</b> one message before Wolverine stops trying to
    /// process it and moves it to the dead letter queue instead. Zero — the default — leaves the broker's
    /// own limit in charge and changes nothing.
    ///
    /// <para>
    /// GH-4216: <b>this is a delivery count, not a redelivery count, despite the property name.</b> The first
    /// delivery is <c>1</c> on both Azure Service Bus and SQS, and the check is <c>count &gt; limit</c>, so
    /// <c>MaximumBrokerRedeliveries = 3</c> permits three deliveries and dead-letters on the fourth. A message
    /// delivered exactly the permitted number of times still gets to run. This summary previously said
    /// "redeliver", which describes a limit one delivery more generous than the one implemented.
    /// </para>
    /// </summary>
    /// <remarks>
    /// This is the counterpart to <see cref="MaximumAckAttempts" /> for the failure that one cannot reach.
    /// An in-process budget restarts at zero on every redelivery because each one constructs a brand new
    /// envelope; the broker's count does not, so it is the only thing that can bound a
    /// redeliver → dedupe → re-ack loop — the shape where a delivery can never be settled, the inbox
    /// deduplicates it on arrival, the settle fails again, and the broker delivers it once more.
    ///
    /// Read from whichever native signal the transport carries: RabbitMQ's <c>x-death</c> count, Amazon
    /// SQS's <c>ApproximateReceiveCount</c>, Azure Service Bus's <c>DeliveryCount</c>. A transport with no
    /// such signal leaves <c>Envelope.BrokerDeliveryCount</c> null and is unaffected.
    /// </remarks>
    public int MaximumBrokerRedeliveries { get; set; }

    /// <summary>
    /// GH-3711. The most successful handler completions a durable endpoint coalesces into one batched
    /// mark-as-handled <c>UPDATE</c> against the inbox. One flush is in flight at a time and every
    /// completion that arrives while it runs joins the next flush, so batches form from concurrency
    /// alone -- a lone completion is still flushed immediately, and every completion still waits for
    /// its own UPDATE to land before the message counts as handled. A batch that fails falls back to
    /// marking each envelope individually with retries. Set to 1 to mark every completion in its own
    /// round trip as before. Default 100.
    /// </summary>
    public int MarkAsHandledBatchSize { get; set; } = 100;

    /// <summary>
    /// GH-4319. The most concurrent durable local queue publishes Wolverine coalesces into one batched
    /// inbox <c>INSERT</c>. Same shape as <see cref="MarkAsHandledBatchSize" /> and deliberately timer-free:
    /// one flush is in flight at a time, every publish that arrives while it runs joins the next flush, and
    /// a lone publish is written immediately -- so trickle traffic pays exactly the one round trip it paid
    /// before and batches can only form where there was already a flush to hide behind. Every publisher
    /// still waits for its own row to land before <c>StoreAndForwardAsync</c> returns. A batch that fails
    /// rolls back whole and falls back to storing each envelope individually, so a duplicate envelope
    /// still raises <c>DuplicateIncomingEnvelopeException</c> for itself alone. Set to 1 to give every
    /// publish its own round trip as before. Default 100.
    /// </summary>
    public int StoreIncomingBatchSize { get; set; } = 100;

    /// <summary>
    /// GH-4319. The most concurrent non-transactional outbox stores Wolverine coalesces into one batched
    /// outgoing <c>INSERT</c>, and the most successful single-envelope sends it coalesces into one batched
    /// <c>DELETE</c>. Timer-free for a reason that matters more here than anywhere else in Wolverine: the
    /// outbox store <i>gates the send</i>, so a max-age window in front of it would delay delivery rather
    /// than bookkeeping -- GH-3490 measured that shape at a 5,767ms transit p50. A lone send is therefore
    /// stored and forwarded immediately and batches form only from concurrency. Set to 1 to give every
    /// send its own round trip as before. Default 100.
    /// </summary>
    public int StoreOutgoingBatchSize { get; set; } = 100;

    /// <summary>
    /// GH-5962. Opt in to storing a handler's durable outgoing messages as part of the handler itself, for a
    /// handler with no transactional middleware (no Marten session, DbContext or other outbox enlisted).
    /// When the handler returns, every message it cascaded or published to a durable destination is written
    /// to the message store in one batch, in one database transaction where the store supports it, before
    /// any of them is sent. A failure to store them is a failure of the message, so the message's error
    /// handling policies apply to it: retry, schedule, requeue or move to the dead letter queue.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Off by default. Without it, those messages are stored and sent one at a time after the handler has
    /// succeeded, and one that cannot be stored is logged and discarded while the message that cascaded it is
    /// still marked as handled.
    /// </para>
    /// <para>
    /// The batch is atomic within one message store. Messages bound for different databases (another tenant's,
    /// or an ancillary store) are stored per database, and a database that already committed its share is not
    /// rolled back if another one fails. Messages to non-durable destinations are sent as before.
    /// </para>
    /// </remarks>
    public bool PersistOutgoingMessagesBeforeCompletion { get; set; }

    /// <summary>
    /// If non-null, this directs Wolverine to "push" any message in the durable outbox that is older
    /// than the configured time even if the message is marked as owned by an active node
    /// </summary>
    /// <remarks>
    /// Defaults to 1 hour since 7.0 (GH-5519), and to 60 seconds under <see cref="DurabilityMode.ServerlessWithOutbox"/>.
    /// The outbox has no heartbeat, so this has to be longer than any time a live node legitimately holds an outgoing
    /// row it owns -- a sender latched by its circuit breaker through a broker outage, or all the delays of a ScheduleRetry() rule for
    /// sending failures together, say -- or the row is sent twice.
    /// Orphaned rows of a node that died are recovered without it, so this is only a backstop for rows a live node
    /// owns and has lost track of. <see cref="WolverineOptions.RestoreV6Defaults"/> restores 6.x's null outside
    /// ServerlessWithOutbox. A value set explicitly always wins, and outside ServerlessWithOutbox an explicit null turns it off.
    /// </remarks>
    public TimeSpan? OutboxStaleTime
    {
        // Under ServerlessWithOutbox an explicit null still means that mode's default, as it did in 6.x
        get => Mode == DurabilityMode.ServerlessWithOutbox
            ? _outboxStaleTime ?? ServerlessWithOutboxDefaultOutboxStaleTime
            : _outboxStaleTimeSet
                ? _outboxStaleTime
                : V6DefaultsRestored ? null : DefaultOutboxStaleTime;
        set
        {
            _outboxStaleTime = value;
            _outboxStaleTimeSet = true;
        }
    }

    private TimeSpan? _outboxStaleTime;
    private bool _outboxStaleTimeSet;

    internal static readonly TimeSpan ServerlessWithOutboxDefaultOutboxStaleTime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// GH-5519. The 7.0 default of <see cref="OutboxStaleTime"/> outside ServerlessWithOutbox
    /// </summary>
    internal static readonly TimeSpan DefaultOutboxStaleTime = TimeSpan.FromHours(1);

    /// <summary>
    /// GH-6562. Only used under <see cref="DurabilityMode.ServerlessWithOutbox"/>: how long a request waits for the
    /// broker to accept the messages it sends inline after its transaction commits, or after it writes the outbox row
    /// of a send with no transaction. A send that takes longer is given up on, so the request returns, and its outbox
    /// row is left for the next durability pass to send. The abandoned send may still reach the broker, in which case
    /// the pass sends that message a second time, which at-least-once delivery allows.
    /// </summary>
    /// <remarks>
    /// Defaults to 10 seconds under ServerlessWithOutbox, or to half of <see cref="OutboxStaleTime"/> when that is
    /// shorter. A value set explicitly has to be greater than zero and shorter than <see cref="OutboxStaleTime"/>, so
    /// that a pass never sends a row while the request that wrote it is still waiting on its send, and Wolverine refuses
    /// to start otherwise. An explicit null turns the timeout off, and a request then waits as long as the broker's client
    /// library takes to fail. Ignored in every other durability mode.
    /// </remarks>
    public TimeSpan? InlineSendTimeout
    {
        get
        {
            if (_inlineSendTimeoutSet) return _inlineSendTimeout;
            if (Mode != DurabilityMode.ServerlessWithOutbox) return null;

            var half = OutboxStaleTime is { } stale ? stale / 2 : ServerlessWithOutboxDefaultInlineSendTimeout;
            return half < ServerlessWithOutboxDefaultInlineSendTimeout ? half : ServerlessWithOutboxDefaultInlineSendTimeout;
        }
        set
        {
            _inlineSendTimeout = value;
            _inlineSendTimeoutSet = true;
        }
    }

    private TimeSpan? _inlineSendTimeout;
    private bool _inlineSendTimeoutSet;

    internal static readonly TimeSpan ServerlessWithOutboxDefaultInlineSendTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// GH-6562. The <see cref="InlineSendTimeout"/> in force: none outside <see cref="DurabilityMode.ServerlessWithOutbox"/>
    /// </summary>
    internal TimeSpan? EffectiveInlineSendTimeout =>
        Mode == DurabilityMode.ServerlessWithOutbox ? InlineSendTimeout : null;

    /// <summary>
    /// GH-6562. Refuse an <see cref="InlineSendTimeout"/> that is not greater than zero, or that a durability pass could
    /// outrun: one at or above <see cref="OutboxStaleTime"/>. Called at startup
    /// </summary>
    internal void ValidateInlineSendTimeout()
    {
        if (Mode != DurabilityMode.ServerlessWithOutbox || InlineSendTimeout is not { } timeout) return;

        if (timeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"Durability.{nameof(InlineSendTimeout)} is {timeout}, but it has to be greater than zero. Set it to null " +
                "to wait on inline sends without a timeout.");
        }

        if (OutboxStaleTime is { } stale && timeout >= stale)
        {
            throw new InvalidOperationException(
                $"Durability.{nameof(InlineSendTimeout)} is {timeout}, which is not shorter than " +
                $"Durability.{nameof(OutboxStaleTime)} ({stale}). Under {nameof(DurabilityMode.ServerlessWithOutbox)} a " +
                "durability pass sends an outbox row once it is older than OutboxStaleTime, so it could send a message " +
                "that the request which wrote it is still waiting to send. Make InlineSendTimeout shorter than " +
                "OutboxStaleTime.");
        }
    }

    /// <summary>
    /// GH-6863. Raised each time this node finds that it was ejected by its peers while it was still alive (its node row
    /// was gone when it wrote its heartbeat). A durable sending agent drops every envelope it was handed before the
    /// latest raise instead of sending it: the ejection released the envelope's outbox row, so another node may already
    /// have recovered and sent it. The rows of the dropped envelopes that nobody has recovered yet are released by the
    /// node right after the raise, so they are recovered and sent once.
    /// </summary>
    internal int OutboxFence;

    /// <summary>
    /// The owner id stamped onto outgoing envelopes when they are written to the outbox. Under
    /// <see cref="DurabilityMode.ServerlessWithOutbox"/> there is no node record to own them, so they are
    /// written as owned by any node (0) from the start
    /// </summary>
    internal int OutgoingOwnerId => Mode == DurabilityMode.ServerlessWithOutbox
        ? TransportConstants.AnyNode
        : AssignedNodeNumber;

    /// <summary>
    /// GH-5193. When true (the default since 7.0), the relational message stores always create three small,
    /// additive schema objects whether or not the feature that reads them is turned on: the <c>timestamp</c>
    /// column on the incoming and outgoing envelope tables, the partial index on the outgoing <c>timestamp</c>
    /// column for the stale <c>owner_id = 0</c> predicate of a <see cref="DurabilityMode.ServerlessWithOutbox"/>
    /// durability pass, and the nullable <c>load_factor</c> column on the <c>wolverine_nodes</c> table. Turning
    /// on <see cref="InboxStaleTime"/>, <see cref="OutboxStaleTime"/> or <see cref="CapacityAwareAssignment"/>
    /// later is then a configuration change only, with no schema migration.
    /// </summary>
    /// <remarks>
    /// Only the schema is unconditional; the behaviour stays opt-in, and no statement reads or writes these
    /// objects unless its own setting is on. Set this to false, or call
    /// <see cref="WolverineOptions.RestoreV6Defaults"/>, for the Wolverine 6.x layout: each column is created
    /// only when its setting is on, and the outgoing timestamp index is not created. A value set explicitly wins
    /// over <see cref="WolverineOptions.RestoreV6Defaults"/>, whichever is called first. The document stores
    /// have no schema to provision and ignore this setting.
    /// </remarks>
    public bool AlwaysProvisionOptionalSchemaObjects
    {
        get => _alwaysProvisionOptionalSchemaObjects ?? !V6DefaultsRestored;
        set => _alwaysProvisionOptionalSchemaObjects = value;
    }

    private bool? _alwaysProvisionOptionalSchemaObjects;

    /// <summary>
    /// Set by <see cref="WolverineOptions.RestoreV6Defaults"/>, so the durability defaults Wolverine 7.0
    /// flipped resolve to their 6.x values unless they were set explicitly
    /// </summary>
    internal bool V6DefaultsRestored { get; set; }

    /// <summary>
    /// GH-6174. The application's clock: the <see cref="TimeProvider"/> registered in the container, or
    /// <see cref="TimeProvider.System"/> when there is none. Set when the runtime is built. It decides whether a message
    /// is scheduled for later, so a time the application computed from its own clock (a test's FakeTimeProvider, say) is
    /// compared with that same clock. GH-6181: the scheduled message pollers of the message stores and database queues
    /// decide what is due from this clock as well, and the retries Wolverine schedules itself (ScheduleRetry, a rate
    /// limit's pause, a dead letter write that failed) are timed from it. GH-6821: so is everything else Wolverine asks
    /// "what time is it now" about: keep_until and dead letter expiry, deduplication windows, saga LastModified,
    /// CompletedAt and retention, node heartbeats, stale-node cutoffs and leader leases, metrics windows, circuit breaker
    /// and rate limit windows, and the generated code's <c>now</c> arguments. What stays off it is listed in the docs
    /// (guide/durability/time-provider): real I/O deadlines and liveness stamps, receipt times, and the stale-time
    /// recovery cutoffs that compare timestamps the databases write on their own clocks.
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// GH-6932. The pauses between attempts at the store write that settles a failed broker delivery (a scheduled retry
    /// or a dead letter), while that delivery stays unacknowledged. After the last one it is handed back to the broker.
    /// </summary>
    internal TimeSpan[] SettlementWritePauses { get; set; } =
        [50.Milliseconds(), 250.Milliseconds(), 1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds()];

    /// <summary>
    /// GH-6932. How long the probe that decides whether a failed settling write means the message store is down waits
    /// for the store to answer. A probe that does not answer in time counts as the store being down.
    /// </summary>
    internal TimeSpan StoreOutageProbeTimeout { get; set; } = 5.Seconds();

    /// <summary>
    /// GH-6932. The first wait before probing a message store whose outage paused a listener. Each failed probe waits
    /// half as long again, up to <see cref="StoreRecoveryProbeMaxDelay" />.
    /// </summary>
    internal TimeSpan StoreRecoveryProbeFirstDelay { get; set; } = 1.Seconds();

    /// <summary>
    /// GH-6932. The longest wait between probes of a message store whose outage paused a listener
    /// </summary>
    internal TimeSpan StoreRecoveryProbeMaxDelay { get; set; } = 30.Seconds();

    /// <summary>
    /// Whether the relational stores create the incoming envelope table's <c>timestamp</c> column
    /// </summary>
    internal bool ProvisionsIncomingTimestamp => AlwaysProvisionOptionalSchemaObjects || InboxStaleTime.HasValue;

    /// <summary>
    /// Whether the relational stores create the outgoing envelope table's <c>timestamp</c> column
    /// </summary>
    internal bool ProvisionsOutgoingTimestamp => AlwaysProvisionOptionalSchemaObjects || OutboxStaleTime.HasValue;

    /// <summary>
    /// Whether the relational stores create the partial index on the outgoing <c>timestamp</c> column (GH-5016)
    /// </summary>
    internal bool ProvisionsOutgoingTimestampIndex => AlwaysProvisionOptionalSchemaObjects;

    /// <summary>
    /// GH-6894. Whether the relational message stores create a partial index on the stale clock of the inbox rows a
    /// node owns: <c>(timestamp)</c> filtered on <c>status = 'Incoming' and owner_id &lt;&gt; 0</c> on PostgreSQL,
    /// SQL Server and SQLite. It serves the stale half of a <see cref="DurabilityMode.ServerlessWithOutbox"/>
    /// durability pass's inbox recovery (the rows a request claimed and never finished, once
    /// <see cref="InboxStaleTime"/> has run out), so neither the page read nor its count scans the inbox. Defaults
    /// to true under <see cref="DurabilityMode.ServerlessWithOutbox"/> and false in every other mode, and to false
    /// after <see cref="WolverineOptions.RestoreV6Defaults"/> unless set explicitly.
    /// </summary>
    /// <remarks>
    /// Adding it to an existing inbox is a schema migration that reads the whole table, applied by AutoCreate at
    /// startup and by <c>db-apply</c>/<c>resources setup</c> like every other Wolverine schema object. PostgreSQL
    /// builds it with <c>CREATE INDEX CONCURRENTLY</c>, which does not block writes; SQL Server builds it offline,
    /// which blocks writes to the inbox for the length of the build. When this is false the index is neither
    /// created nor dropped, so one built ahead of an upgrade (online, by hand), or by another process of the same
    /// application running ServerlessWithOutbox, is left alone. The recovery queries work with or without it. Only
    /// created where the <c>timestamp</c> column is (see <see cref="AlwaysProvisionOptionalSchemaObjects"/>).
    /// MySQL and Oracle have no partial indexes, and read the stale rows through their existing status-led
    /// recover index instead, so this has no effect on them.
    /// </remarks>
    public bool ProvisionInboxStaleTimeIndex
    {
        get => _provisionInboxStaleTimeIndex ?? (Mode == DurabilityMode.ServerlessWithOutbox && !V6DefaultsRestored);
        set => _provisionInboxStaleTimeIndex = value;
    }

    private bool? _provisionInboxStaleTimeIndex;

    /// <summary>
    /// Whether the relational stores create the partial index on the incoming <c>timestamp</c> column (GH-6894)
    /// </summary>
    internal bool ProvisionsIncomingStaleTimeIndex => ProvisionsIncomingTimestamp && ProvisionInboxStaleTimeIndex;

    /// <summary>
    /// Whether the relational stores create the <c>load_factor</c> column on <c>wolverine_nodes</c> (GH-3959)
    /// </summary>
    internal bool ProvisionsNodeLoadFactor => AlwaysProvisionOptionalSchemaObjects || CapacityAwareAssignment;

    /// <summary>
    /// GH-5279. Opt in to a transaction-scoped durability pass lock for the message stores that support one, which
    /// today is PostgreSQL. Use this when the application reaches its database through a connection pooler in
    /// transaction mode, such as PgBouncer or Cloud SQL managed connection pooling, and runs
    /// <see cref="DurabilityMode.ServerlessWithOutbox"/> durability passes. Default is false, which keeps the
    /// session-level advisory lock
    /// </summary>
    /// <remarks>
    /// <para>A transaction-mode pooler only keeps a client on one server connection for the length of a
    /// transaction. A session-level advisory lock taken outside of a transaction can be taken on one server
    /// connection and released on another, so it stays held and later passes skip the store until that server
    /// connection is closed. With this option on, PostgreSQL takes <c>pg_try_advisory_xact_lock</c> inside a
    /// transaction on the dedicated lock connection, keeps that transaction open while the pass runs, and ends
    /// it when the pass is done, which releases the lock on the same server connection that took it.</para>
    /// <para>The trade-off: the lock connection is idle in an open transaction for as long as the pass runs.
    /// Marten's async daemon treats any session with an open transaction older than an event sequence gap as a
    /// possible reserver of that gap (see GH-3664). Marten's <c>IntegrateWithWolverine()</c> registers the pass
    /// lock with Marten's gap detection, which then ignores that session (GH-5620), so asynchronous projections do
    /// not wait on it. A Marten store that is not integrated with Wolverine still waits while a pass runs.
    /// PostgreSQL turns off the server-side <c>idle_in_transaction_session_timeout</c>
    /// for the lock transaction alone, but a PgBouncer <c>idle_transaction_timeout</c> shorter than a pass would
    /// still end the transaction and release the lock early, which the pass reports as an error when it releases
    /// the lock. A store that does not support this setting keeps its usual lock, and the pass logs a warning.</para>
    /// </remarks>
    public bool UseTransactionScopedDurabilityPassLock { get; set; }

    /// <summary>
    /// If non-null, this directs Wolverine to "push" any message in the durable inbox that is older
    /// than the configured time even if the message is marked as owned by an active node. Should NOT ever
    /// be necessary, but it's an imperfect world. Enable this if you see "stuck" envelopes
    /// </summary>
    /// <remarks>
    /// The age is measured from when a node last claimed the message -- on receipt, on recovery, or when a
    /// scheduled retry came due -- and only messages waiting to run are released, not scheduled ones (GH-5022).
    /// While a node holds a message in memory -- queued in a durable receiver, or running in a handler -- its
    /// clock is restarted three times per InboxStaleTime, so a long handler or a long local backlog is not
    /// released underneath itself. That needs a store implementing
    /// <see cref="Wolverine.Persistence.Durability.IMessageInboxHeartbeat" />, which every relational store does.
    /// Under <see cref="DurabilityMode.ServerlessWithOutbox"/> this defaults to 5 minutes, so a durability pass
    /// recovers the inbox rows of a process that died before its handler finished (GH-5037). That mode runs no
    /// durable receivers and so no heartbeat, so there it must be longer than the longest handler.
    /// Everywhere else this defaults to 1 hour since 7.0 (GH-5519): a backstop for rows a live node owns and has lost
    /// track of, long enough that a store without the heartbeat does not release a long handler's row underneath it.
    /// <see cref="WolverineOptions.RestoreV6Defaults"/> restores 6.x's null outside ServerlessWithOutbox. A value set
    /// explicitly always wins, and outside ServerlessWithOutbox an explicit null turns it off.
    /// </remarks>
    public TimeSpan? InboxStaleTime
    {
        // Under ServerlessWithOutbox an explicit null still means that mode's default, as it did in 6.x
        get => Mode == DurabilityMode.ServerlessWithOutbox
            ? _inboxStaleTime ?? ServerlessWithOutboxDefaultInboxStaleTime
            : _inboxStaleTimeSet
                ? _inboxStaleTime
                : V6DefaultsRestored ? null : DefaultInboxStaleTime;
        set
        {
            _inboxStaleTime = value;
            _inboxStaleTimeSet = true;
        }
    }

    private TimeSpan? _inboxStaleTime;
    private bool _inboxStaleTimeSet;

    internal static readonly TimeSpan ServerlessWithOutboxDefaultInboxStaleTime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// GH-5519. The 7.0 default of <see cref="InboxStaleTime"/> outside ServerlessWithOutbox
    /// </summary>
    internal static readonly TimeSpan DefaultInboxStaleTime = TimeSpan.FromHours(1);

    /// <summary>
    /// GH-4659. How long a tenant database's writes are held after it refuses one, before a single probe
    /// is let through to see whether it is back. Defaults to 2 seconds.
    /// </summary>
    /// <remarks>
    /// While a tenant's database is down, its stranded envelopes are deferred back to the broker and
    /// redelivered immediately, so every one of them retries as fast as the database can refuse a
    /// connection. This bounds the cost of that spin to one connection attempt per store per cycle; the
    /// refusals in between never reach the network. Raising it reduces the load on a database that is
    /// already struggling, at the cost of taking longer to notice it has recovered.
    /// GH-7158 (7.6): the same cycle brakes a listener's writes to a single-database ancillary store that refused one.
    /// </remarks>
    public TimeSpan TenantWriteBrakeCycle { get; set; } = 2.Seconds();

    /// <summary>
    /// GH-7135 / GH-7136. How long a received message waits before it goes back to the broker when its own message store
    /// refused it: one tenant's database, or an ancillary store, while the listener keeps running for the others. Without
    /// the wait it went round between the broker and the listener as fast as the store refused it. Defaults to 1 second.
    /// <see cref="TimeSpan.Zero"/> sends it back at once, as before 7.6.
    /// </summary>
    /// <remarks>
    /// A waiting message is still unacknowledged, so it holds a place of the broker's prefetch. At most
    /// <see cref="StoreOutageWaitingLimit"/> wait at once on each listener; the others go back at once.
    /// </remarks>
    public TimeSpan StoreOutageRedeliveryDelay { get; set; } = 1.Seconds();

    /// <summary>
    /// GH-7135 / GH-7136. How many messages one listener holds at most while they wait out
    /// <see cref="StoreOutageRedeliveryDelay"/>. They hold places of the broker's prefetch, so keep this well below the
    /// prefetch, or the messages of the stores that work can't get through. By default half the listener's
    /// <c>MaxDegreeOfParallelism</c>, at least 1: a quarter of the prefetch RabbitMQ gets by default for a durable or
    /// buffered listener.
    /// </summary>
    public int? StoreOutageWaitingLimit { get; set; }
    
    /// <summary>
    /// For persistence mechanisms that support this (PostgreSQL), this directs Wolverine to use partitioning
    /// based on the envelope status for the transactional inbox storage. This can be a performance optimization,
    /// but does require a database migration if enabled.
    ///
    /// Note that partitioning also weakens the inbox's uniqueness guarantee, because the primary key gains the
    /// status column and PostgreSQL can only enforce uniqueness within a single partition. One message identity
    /// can therefore exist as both Incoming and Scheduled at the same time, for example when a broker redelivers
    /// a message while the previous attempt is parked as a scheduled retry. The scheduled message poller resolves
    /// such a pair by discarding the scheduled copy in favor of the row that supersedes it, whether that row sits
    /// in the incoming or in the handled partition.
    ///
    /// When the superseding row is a handled one the pending retry is dropped and never executed. That is
    /// deliberate: promoting past it would re-execute a message that already completed, into a row that could
    /// never be marked handled because marking it handled is itself a cross-partition move onto the key the
    /// retained row still holds.
    ///
    /// When the superseding row is an incoming one it is executed in the retry's place. The discarded
    /// copy carries the retry state of the earlier attempt, so the surviving row is executed with the attempt count
    /// it was stored with rather than the one the retry had reached. The retry budget therefore restarts, and
    /// the message can be attempted more times than the endpoint's error policy nominally allows.
    ///
    /// Under <see cref="MessageIdentity.IdOnly"/> the identity is the envelope id alone, so a pair
    /// like this is resolved across listening endpoints rather than within one.
    ///
    /// A message retained after handling by <see cref="KeepAfterMessageHandling"/> sits in the handled partition,
    /// where the primary key no longer blocks an insert of the same identity. The inbox insert refuses such an
    /// identity itself, so a redelivery arriving inside that retention window is discarded as a duplicate with
    /// the same <see cref="Persistence.Durability.DuplicateIncomingEnvelopeException"/> the primary key raises
    /// without partitioning, whether it is stored alone, in a batch or inside the caller's transaction.
    ///
    /// That refusal reads the handled partition as of the insert, so a redelivery stored at the moment the first
    /// copy is being marked handled -- after its row left the incoming partition, before the handled row is
    /// committed -- can still land beside it and run again, a window the unpartitioned key does not have. Retiring
    /// that second copy is a cross-partition move onto the key the retained row holds, so it is discarded
    /// outright instead of flipped; the retained handled row is what serves the retention window and it is
    /// already there. Parking a retry for such an identity is the same shape and is resolved the same way -- a
    /// retained handled row is never dragged into the scheduled partition alongside the row being parked, and a
    /// redundant incoming copy gives way to a scheduled row that already exists.
    ///
    /// The Incoming/Scheduled pair does not raise <see cref="Persistence.Durability.DuplicateIncomingEnvelopeException"/>,
    /// which is the only path to <see cref="MaximumBrokerRedeliveries"/>. That setting dead-letters a delivery the
    /// inbox rejected as a duplicate and the listener could not settle; it does not bound duplicate execution, and
    /// that pair does not reach it.
    ///
    /// GH-6176: off by default, as in 6.x. It is an opt-in for an inbox that keeps a large handled history
    /// (<see cref="KeepAfterMessageHandling"/>), not a general optimization: marking a message handled moves its row
    /// from the incoming partition to the handled one, which made a durable local queue on PostgreSQL fall behind its
    /// publishers under load (GH-6093). Turning it on for an existing unpartitioned inbox rebuilds the table as a
    /// partitioned one on the next start, under an exclusive lock on the inbox table for as long as the copy takes;
    /// see the migration guide.
    /// </summary>
    public bool EnableInboxPartitioning { get; set; }

    /// <summary>
    ///     Should the message durability agent be enabled during execution.
    ///     The default is true.
    /// </summary>
    public bool DurabilityAgentEnabled { get; set; } = true;

    /// <summary>
    ///     GH-6331. When true, a listener on a database queue that runs on one node at a time (an exclusive listener,
    ///     a global partitioning slot, a sequential partition, or a listener pinned to the leader) only polls while it
    ///     holds a lock the database enforces for that queue: a session-level advisory lock on PostgreSQL, a
    ///     session-owned <c>sp_getapplock</c> on SQL Server, a named lock (<c>GET_LOCK</c>) on MySQL and a session-scoped
    ///     <c>DBMS_LOCK</c> lock on Oracle (which needs <c>EXECUTE</c> on <c>SYS.DBMS_LOCK</c>), each held on a dedicated
    ///     connection that the listener also polls through. A node that is hung or cut off from the leader then cannot go on reading the queue
    ///     beside the node the leader reassigned it to: the new owner waits for the lock instead.
    ///
    ///     The cost is one database connection per fenced queue on the node that owns it. SQLite queues are not fenced.
    ///
    ///     GH-7056 (7.5). This is unset by default, and then it reads as false. Left unset, the slots of an actor
    ///     topology on PostgreSQL, SQL Server, MySQL or Oracle queues are fenced anyway in
    ///     <see cref="DurabilityMode.Balanced"/> mode, and nothing else is. Set this to false to
    ///     turn the fence off for those slots too, or to true to fence every exclusive database queue listener. A node
    ///     with a fenced Oracle queue listener fails at startup when its database user lacks <c>EXECUTE</c> on
    ///     <c>SYS.DBMS_LOCK</c>.
    /// </summary>
    public bool FenceExclusiveDatabaseQueueListeners
    {
        get => _fenceExclusiveDatabaseQueueListeners ?? false;
        set => _fenceExclusiveDatabaseQueueListeners = value;
    }

    private bool? _fenceExclusiveDatabaseQueueListeners;

    /// <summary>
    ///     GH-7056. Whether the application set <see cref="FenceExclusiveDatabaseQueueListeners"/> itself, either way
    /// </summary>
    internal bool FenceWasSetExplicitly => _fenceExclusiveDatabaseQueueListeners.HasValue;

    /// <summary>
    ///     GH-7056. Whether the listener of this exclusive database queue endpoint holds the fence's lock: as
    ///     <see cref="FenceExclusiveDatabaseQueueListeners"/> says when the application set it, and otherwise only for
    ///     an endpoint that is fenced by default (an actor slot on PostgreSQL, SQL Server, MySQL or Oracle queues) in
    ///     <see cref="DurabilityMode.Balanced"/> mode
    /// </summary>
    internal bool FencesListenerOn(Endpoint endpoint) =>
        _fenceExclusiveDatabaseQueueListeners ?? (endpoint.FencedByDefaultInBalancedMode && Mode == DurabilityMode.Balanced);

    /// <summary>
    ///     GH-6226. Set by a command that starts the application's host beside the running application, such as
    ///     <c>kafka-replay</c>. Solo assumes its process is the only one: it clears the node table and releases every
    ///     inbox and outbox row on start, and releases the rows of node 1, the running application's own number, on
    ///     stop. With this set, a Solo start runs no node agent, scheduled message poller or recurring schedule,
    ///     registers no node and releases nothing at start. The process keeps its own per-process node number, so its
    ///     stop releases only the rows it took itself.
    ///
    ///     <para>GH-6242. A Balanced start joins the running cluster as a node with no workloads
    ///     (<see cref="NodeWorkloads.None" />), see <see cref="ApplyStartedBesideTheRunningApplication" />.</para>
    /// </summary>
    internal bool StartedBesideTheRunningApplication { get; set; }

    /// <summary>
    ///     GH-6242. A Balanced host started beside the running application (<see cref="StartedBesideTheRunningApplication" />)
    ///     registers and heartbeats like any node, because the running cluster's orphan sweep releases the inbox and
    ///     outbox rows of a node number that is in no node table, and the command's own rows would run a second time.
    ///     But it joins with no workloads, so the leader never assigns it an agent (durability, event subscriptions,
    ///     exclusive and leader-pinned listeners), it never leads, and it does not poll for scheduled messages. It is
    ///     a serving node whatever role the application is configured with, because a warm-up node must run
    ///     projections. Called at startup, after the async extensions, which may set the durability mode.
    /// </summary>
    internal void ApplyStartedBesideTheRunningApplication()
    {
        if (!StartedBesideTheRunningApplication || Mode != DurabilityMode.Balanced) return;

        Workloads = NodeWorkloads.None;
        NodeRole = NodeRole.Serving;
    }

    /// <summary>
    /// When true, scheduled-for-later messages destined for non-durable
    /// <see cref="Transports.Local.BufferedLocalQueue"/> instances route to
    /// <c>IMessageStore.Inbox</c> instead of the in-process
    /// <c>IScheduledJobProcessor</c>. Set via
    /// <see cref="IPolicies.AlwaysMakeScheduledMessagesDurable"/>.
    ///
    /// Other scheduling paths already provide durability without this flag — see the
    /// XML doc on <see cref="IPolicies.AlwaysMakeScheduledMessagesDurable"/> for the
    /// full matrix. No-ops when no message store is configured.
    ///
    /// GH-5519: on by default since 7.0, which only changes anything for an application with a message store; without
    /// one, scheduled messages to a buffered local queue stay in process as before, and no startup warning is written
    /// (that warning is only for an explicit opt-in). Set this to false, or call
    /// <see cref="WolverineOptions.RestoreV6Defaults"/>, for 6.x's in-process scheduling. A value set explicitly
    /// always wins.
    /// </summary>
    public bool AlwaysMakeScheduledMessagesDurable
    {
        get => _alwaysMakeScheduledMessagesDurable ?? !V6DefaultsRestored;
        set => _alwaysMakeScheduledMessagesDurable = value;
    }

    private bool? _alwaysMakeScheduledMessagesDurable;

    /// <summary>
    /// GH-5519. True when <see cref="AlwaysMakeScheduledMessagesDurable"/> was turned on explicitly rather than by the
    /// 7.0 default, which is the only case worth warning about when there is no message store
    /// </summary>
    internal bool AlwaysMakeScheduledMessagesDurableExplicitly => _alwaysMakeScheduledMessagesDurable == true;

    /// <summary>
    ///     GH-5572. How long completed sagas are kept before they are deleted, for every saga type whose storage
    ///     supports retention and that does not set its own period with <see cref="RetainWhenCompletedAttribute" />.
    ///     Null, the default, deletes a saga as soon as it completes. Set with
    ///     <see cref="IPolicies.RetainCompletedSagas" />.
    /// </summary>
    public TimeSpan? CompletedSagaRetention { get; set; }

    /// <summary>
    ///     GH-6483. Saga types whose completed instances are kept because something else in the application reads
    ///     them after they complete, such as the generated status endpoint of Wolverine.Http's
    ///     <c>AcceptedOperation&lt;TSaga&gt;</c>. The weakest source of retention: a saga type's own
    ///     <see cref="RetainWhenCompletedAttribute" /> and <see cref="CompletedSagaRetention" /> both win over it, and
    ///     like the global policy it only applies where the saga's storage supports retention.
    /// </summary>
    internal ConcurrentDictionary<Type, TimeSpan> ImpliedSagaRetention { get; } = new();

    /// <summary>
    ///     GH-6483. Keep the completed instances of <paramref name="sagaType" /> for <paramref name="retention" />
    ///     unless the saga type sets its own retention or <see cref="CompletedSagaRetention" /> is set. Called by
    ///     integrations that read a saga after it completes, before Wolverine generates the saga's handlers.
    /// </summary>
    internal void ImplySagaRetention(Type sagaType, TimeSpan retention)
    {
        if (retention <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retention), retention,
                $"The implied retention of saga type {sagaType.FullName} must be positive");
        }

        // Two endpoints may imply retention for the same saga type: keep the longer period
        ImpliedSagaRetention.AddOrUpdate(sagaType, retention, (_, existing) => existing >= retention ? existing : retention);
    }

    /// <summary>
    ///     GH-5572. How often the node agent that deletes retained, completed sagas past their retention period runs
    ///     against each saga store. The default is one hour.
    /// </summary>
    public TimeSpan CompletedSagaSweepInterval { get; set; } = 1.Hours();

    /// <summary>
    ///     GH-5665. Record a message history for every saga kept as a document or a row, as if each carried
    ///     <see cref="RecordSagaHistoryAttribute" />. Off by default. Set with <see cref="IPolicies.RecordSagaHistory" />.
    /// </summary>
    public bool RecordSagaHistory { get; set; }

    /// <summary>
    ///     GH-5671. After the application starts, look in every message store, tenant databases included, for stored
    ///     messages whose message type name no handler or message type alias recognises -- incoming and scheduled
    ///     envelopes, dead letters that are not archived, and actor reminders -- and log a warning naming each unknown
    ///     type, how many messages have it and where they are. A renamed message type is the usual cause: until a
    ///     handler or an alias claims the old name again, those messages cannot be handled. Off by default. The check
    ///     runs in the background after startup, one query per store that counts by type name, and never delays
    ///     startup. The <c>describe</c> command always shows the same report when there is a message store
    /// </summary>
    public bool WarnAboutUnknownStoredMessageTypes { get; set; }

    /// <summary>
    ///     GH-5671. How long the check for <see cref="WarnAboutUnknownStoredMessageTypes" />, or the same report in
    ///     <c>describe</c>, waits for the message stores before it gives up on the stores that have not answered. The
    ///     default is 30 seconds
    /// </summary>
    public TimeSpan UnknownStoredMessageTypesTimeout { get; set; } = 30.Seconds();

    /// <summary>
    ///     GH-5665. Set while the handler graph is built when a saga type carries <see cref="RecordSagaHistoryAttribute" />
    /// </summary>
    internal bool SagaHistoryRequested { get; set; }

    /// <summary>
    ///     GH-5665. Whether the relational message stores create the <c>wolverine_saga_history</c> table: only when some
    ///     saga records its history
    /// </summary>
    internal bool ProvisionsSagaHistory => RecordSagaHistory || SagaHistoryRequested;

    /// <summary>
    ///     How long should successfully handled messages be kept to use in idempotency checking
    /// </summary>
    public TimeSpan KeepAfterMessageHandling { get; set; } = 5.Minutes();

    /// <summary>
    ///     GH-6826. How long an <c>Eager</c> idempotency check holds its claim on a message while the handler runs, on a
    ///     store that cannot hold a lock for that long (CosmosDB). The claim becomes the message's Handled record when the
    ///     handler commits and is given back when it fails. A process that dies in between leaves the claim, which a copy
    ///     of the message can take over once the lease runs out; a copy that arrives sooner is retried when the lease ends,
    ///     not discarded. Too short, and a copy of a slow handler that is still running is let through as though the first
    ///     had died, so the work runs twice; too long, and a message whose handler died waits that much longer. Set it
    ///     comfortably above your slowest handler. Expiry is judged by <see cref="Clock" />. The default is five minutes.
    /// </summary>
    public TimeSpan IdempotencyLease { get; set; } = 5.Minutes();

    /// <summary>
    ///     Polling interval for the background cleanup of expired, successfully handled incoming
    ///     envelopes (the idempotency records). This cleanup runs on its own timer in a dedicated
    ///     transaction, separate from the main recovery loop, so a slow cleanup cannot block inbox
    ///     recovery work. Default is 1 minute.
    /// </summary>
    public TimeSpan HandledMessageCleanupPollingTime { get; set; } = 1.Minutes();

    /// <summary>
    ///     The maximum number of expired, handled incoming envelopes deleted in a single bounded
    ///     DELETE statement for providers that support batching (currently PostgreSQL and SQL Server).
    ///     Smaller batches hold locks for less time and reduce contention with live inbox traffic
    ///     under heavy load. Default is 5000.
    /// </summary>
    public int HandledMessageCleanupBatchSize { get; set; } = 5000;

    /// <summary>
    ///     Safety cap on how many delete batches the handled-envelope cleanup runs in a single
    ///     polling cycle before yielding. Any remaining expired rows are cleaned up on the next
    ///     cycle. Default is 20.
    /// </summary>
    public int HandledMessageCleanupMaxBatchesPerCycle { get; set; } = 20;

    private MessageDeduplicationMode? _messageDeduplicationMode;
    private bool? _enableDeduplicatedResponses;
    private bool _v6DeduplicationDefaultsRestored;

    /// <summary>
    ///     GH-4757. Storage for <b>logical</b> message deduplication ids — the
    ///     <see cref="Envelope.DeduplicationId" /> an application sets to say "this is the same intent",
    ///     as opposed to <see cref="Envelope.Id" />, which identifies one delivery — and how those ids
    ///     are compared for equality.
    ///
    ///     <para>
    ///     The default is <see cref="Wolverine.MessageDeduplicationMode.CompareByHash" /> as of 7.0
    ///     (GH-5194), so every message store provisions the <c>wolverine_deduplication_hashed</c> table
    ///     and its cleanup job. It was <see cref="Wolverine.MessageDeduplicationMode.None" /> in 6.x.
    ///     <see cref="WolverineOptions.RestoreV6Defaults" /> puts the 6.x default back, and so does
    ///     setting this to <see cref="Wolverine.MessageDeduplicationMode.None" />, which provisions
    ///     nothing. An explicit setting always wins over either default.
    ///     </para>
    ///
    ///     <para>
    ///     The comparison is a binary one with
    ///     <see cref="Wolverine.MessageDeduplicationMode.CompareByHash" />, and therefore identical on
    ///     every engine. <see cref="Wolverine.MessageDeduplicationMode.CompareByString" /> preserves the
    ///     original GH-4180 table and comparison exactly, for an application that cannot take the schema
    ///     change.
    ///     </para>
    ///
    ///     <para>
    ///     Storage on its own does not deduplicate anything. Individual message handlers, HTTP endpoints
    ///     and gRPC methods opt in with <c>[Deduplicated]</c> or via
    ///     <c>Policies.RequireDeduplicationId()</c>.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     GH-5194. Why a default rather than "provision the table only when a chain uses it": the
    ///     message stores decide which tables they own when they are constructed and initialized, and
    ///     that happens before handler discovery at startup. The <c>resources setup</c> /
    ///     <c>db-apply</c> commands build the schema without discovering handlers at all, and HTTP
    ///     endpoints can be discovered after the storage has migrated. Usage is not known in time.
    /// </remarks>
    public MessageDeduplicationMode MessageDeduplicationMode
    {
        get => _messageDeduplicationMode ?? (_v6DeduplicationDefaultsRestored
            ? MessageDeduplicationMode.None
            : MessageDeduplicationMode.CompareByHash);
        set => _messageDeduplicationMode = value;
    }

    /// <summary>
    ///     GH-4742. Storage for <c>[DeduplicatedWithResponse]</c> HTTP endpoints, which answer a repeat
    ///     of a request with its first response. Provisions a separate <c>wolverine_deduplicated_responses</c>
    ///     table, so it is independent of <see cref="MessageDeduplicationMode" />. Claims expire after
    ///     <see cref="DeduplicationWindow" /> unless the endpoint sets its own, and are reaped on
    ///     <see cref="DeduplicationCleanupPollingTime" />.
    ///
    ///     <para>
    ///     On by default as of 7.0 (GH-5194), off in 6.x. <see cref="WolverineOptions.RestoreV6Defaults" />
    ///     turns it back off, and so does setting it to <see langword="false" />. An explicit setting
    ///     always wins over either default.
    ///     </para>
    /// </summary>
    public bool EnableDeduplicatedResponses
    {
        get => _enableDeduplicatedResponses ?? !_v6DeduplicationDefaultsRestored;
        set => _enableDeduplicatedResponses = value;
    }

    /// <summary>
    ///     GH-5194. Called by <see cref="WolverineOptions.RestoreV6Defaults" />: the deduplication defaults go
    ///     back to <see cref="Wolverine.MessageDeduplicationMode.None" /> and no deduplicated responses.
    ///     Values the application set explicitly, before or after, are left alone.
    /// </summary>
    internal void RestoreV6DeduplicationDefaults()
    {
        _v6DeduplicationDefaultsRestored = true;
    }

    /// <summary>
    ///     GH-5194. Make sure logical deduplication storage is on, for a feature that depends on it
    ///     (registering a recurring message). Leaves an explicit
    ///     <see cref="Wolverine.MessageDeduplicationMode.CompareByString" /> alone, promotes an explicit
    ///     <see cref="Wolverine.MessageDeduplicationMode.None" />, and pins
    ///     <see cref="Wolverine.MessageDeduplicationMode.CompareByHash" /> when nothing was set, so a later
    ///     <see cref="WolverineOptions.RestoreV6Defaults" /> cannot take it away again.
    /// </summary>
    internal void RequireMessageDeduplication()
    {
        if (_messageDeduplicationMode is null or MessageDeduplicationMode.None)
        {
            _messageDeduplicationMode = MessageDeduplicationMode.CompareByHash;
        }
    }

    /// <summary>
    ///     GH-4180. How long a logical deduplication claim is honoured before the reaper removes it.
    ///     Default is 24 hours.
    ///
    ///     <para>
    ///     This is the whole guarantee, so it is stated rather than inherited. It is NOT
    ///     <see cref="KeepAfterMessageHandling" />: that setting exists to absorb a broker redelivery
    ///     and defaults to five minutes, which would turn "idempotent" into "idempotent for a while" —
    ///     worse than no guarantee, because it holds in testing and fails in production.
    ///     </para>
    ///
    ///     <para>
    ///     Past this window the same logical id is accepted again. Size it against how long a duplicate
    ///     could plausibly arrive: an operator double-click is seconds, a console republish is minutes,
    ///     an agent that pre-publishes tomorrow's scheduled occurrences is a day.
    ///     </para>
    /// </summary>
    public TimeSpan DeduplicationWindow { get; set; } = 24.Hours();

    /// <summary>
    ///     GH-6809. When set, every gRPC <c>[Deduplicated]</c> method that does not choose its own
    ///     <see cref="Attributes.DeduplicatedAttribute.LeaseInSeconds" /> claims its key with a lease of this length
    ///     instead of for the whole <see cref="DeduplicationWindow" />, and extends the claim to the window once the
    ///     call succeeds. Null, the default, keeps the claim for the whole window from the start, as before.
    ///
    ///     <para>
    ///     The lease is what a hard kill costs. A process killed mid-call never releases its claim, so without a
    ///     lease every retry with that key is refused for the whole window although the work was never done; with
    ///     one, a retry after the lease runs out takes the stranded claim over and runs.
    ///     </para>
    ///
    ///     <para>
    ///     The length is a trade-off. Too short, and a retry of a slow call that is still running is let through as
    ///     though the first call had died, so the work runs twice. Too long, and a stranded key is refused for that
    ///     much longer. Set it comfortably above the slowest call you expect, such as five minutes for calls that
    ///     take seconds. A lease as long as the window or longer is no lease at all, and the claim is made for the
    ///     window.
    ///     </para>
    /// </summary>
    public TimeSpan? DeduplicationLease
    {
        get => _deduplicationLease;
        set
        {
            if (value.HasValue && value.Value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    $"{nameof(DeduplicationLease)} must be positive, or null for no lease");
            }

            _deduplicationLease = value;
        }
    }

    private TimeSpan? _deduplicationLease;

    /// <summary>
    ///     GH-4180. Polling interval for the reaper that deletes expired deduplication claims. Runs on
    ///     its own timer in its own transaction, off the recovery loop, for the same reason the
    ///     handled-envelope cleanup does (issue #3116). Default is 5 minutes — the table only needs to
    ///     be kept bounded, not kept current, and a claim that outlives its expiry by a few minutes
    ///     costs nothing but a row.
    /// </summary>
    public TimeSpan DeduplicationCleanupPollingTime { get; set; } = 5.Minutes();

    /// <summary>
    ///     GH-4180. Maximum number of expired deduplication claims deleted in a single bounded DELETE.
    ///     Default is 5000, matching <see cref="HandledMessageCleanupBatchSize" />.
    /// </summary>
    public int DeduplicationCleanupBatchSize { get; set; } = 5000;

    /// <summary>
    ///     Is the recurring (cron) message feature active on this application? Flipped by
    ///     registering the first schedule through <c>opts.Schedules</c>. Internal since 7.0 (GH-5521): it
    ///     was public, but setting it by hand was never supported.
    ///
    ///     <para>
    ///     It exists as a durability setting because the message stores read it: when
    ///     <see langword="true" />, the main store provisions the <c>wolverine_recurring_messages</c>
    ///     tracking table and builds a real <see cref="Persistence.Durability.IRecurringMessageStore" />.
    ///     When <see langword="false" /> — every application that has not registered a schedule —
    ///     providers return the null store and the schema is byte-identical to a Wolverine version
    ///     without the feature, so an upgrade forces no migration on anyone who has not asked for it.
    ///     </para>
    /// </summary>
    internal bool EnableRecurringMessages { get; set; }

    /// <summary>
    ///     GH-6256. Turned on by <c>opts.UseActors()</c>: the main relational store provisions the
    ///     <c>wolverine_actors</c> registry and the <c>wolverine_actor_reminders</c> table and builds a real actor store.
    ///     Off, nothing is provisioned, so an application without actors sees no schema change.
    /// </summary>
    internal bool EnableActors { get; set; }

    /// <summary>
    ///     GH-3475. Does any transport keep the broker's handle on messages it scheduled natively, so that they can be
    ///     cancelled or rescheduled from any node? Flipped by a transport option, such as Azure Service Bus's
    ///     <c>EnableNativeScheduledCancellation()</c>, never by hand.
    ///
    ///     <para>
    ///     When <see langword="true" />, the main relational store provisions the <c>wolverine_native_scheduled</c>
    ///     table and builds a real <see cref="Persistence.Durability.INativeScheduledMessageStore" />. When
    ///     <see langword="false" />, providers return the null store and provision nothing.
    ///     </para>
    /// </summary>
    internal bool TrackNativeScheduledMessages { get; set; }

    /// <summary>
    ///     Governs the page size for how many persisted incoming or outgoing messages
    ///     will be loaded at one time for attempted retries or scheduled jobs
    /// </summary>
    public int RecoveryBatchSize { get; set; } = 100;

    /// <summary>
    ///     GH-3971: polling interval for the sweep that releases inbox/outbox messages owned by nodes
    ///     that no longer exist. This runs on its own timer in a dedicated transaction, separate from the
    ///     main recovery loop.
    ///
    ///     <para>It used to ride <see cref="ScheduledJobPollingTime" />, which also drives scheduled
    ///     message execution and the recoverable-message checks — so slowing the sweep on a large inbox
    ///     also delayed scheduled delivery, an unrelated trade the operator never asked for. Default is 5
    ///     seconds, matching the previous cadence.</para>
    /// </summary>
    public TimeSpan OrphanedMessageSweepPollingTime { get; set; } = 5.Seconds();

    /// <summary>
    ///     GH-3971: the maximum number of envelopes whose ownership is released in a single bounded
    ///     UPDATE, for providers that support batching (currently PostgreSQL and SQL Server).
    ///
    ///     <para>Losing one node makes every envelope it owned qualify at once, in one statement. A
    ///     reported deployment lost ~910,000 rows' worth across its shards on a single node loss, with a
    ///     12 KB average body — several GB of rewrite per sweep run per shard, all of it holding locks
    ///     against live inbox traffic. Default is 5000.</para>
    /// </summary>
    public int OrphanedMessageReleaseBatchSize { get; set; } = 5000;

    /// <summary>
    ///     GH-3971: safety cap on how many release batches the orphaned-message sweep runs in a single
    ///     polling cycle before yielding. Any remaining orphans are picked up on the next cycle.
    ///     Default is 20.
    /// </summary>
    public int OrphanedMessageReleaseMaxBatchesPerCycle { get; set; } = 20;

    /// <summary>
    ///     How frequently Wolverine will attempt to reassign incoming or outgoing
    ///     persisted methods from nodes that are detected to be offline
    /// </summary>
    public TimeSpan NodeReassignmentPollingTime { get; set; } = 5.Seconds();

    /// <summary>
    ///     When should the first execution of the node reassignment job
    ///     execute after application startup.
    /// </summary>
    public TimeSpan FirstNodeReassignmentExecution { get; set; } = 0.Seconds();

    /// <summary>
    ///     Interval between collecting persisted and queued message metrics
    /// </summary>
    public TimeSpan MetricsCollectionSamplingInterval { get; set; } = 5.Seconds();

    /// <summary>
    ///     How long to wait before the first execution of polling
    ///     for ready, persisted scheduled messages
    /// </summary>
    public TimeSpan ScheduledJobFirstExecution { get; set; } = Random.Shared.Next(500, 5000).Milliseconds();

    /// <summary>
    ///     Polling interval for executing scheduled messages, and for the recovery of persisted incoming and outgoing
    ///     messages.
    ///
    ///     <para>It is also the time budget of each drain (GH-6002, GH-6779): one scheduled job poll, one pass of outbox
    ///     recovery for a destination and one pass of inbox recovery for a listener each keep taking pages for at most
    ///     this long, including any time spent waiting for the sending agent or the listener to have room. Raising it
    ///     lets one pass run longer as well as making the polls less frequent.</para>
    /// </summary>
    public TimeSpan ScheduledJobPollingTime { get; set; } = 5.Seconds();

    /// <summary>
    ///     GH-7126. While a global partition slot catches up after a move, how soon its inbox recovery looks again after a
    ///     pass that recovered messages, instead of a whole <see cref="ScheduledJobPollingTime" />: the slot counts as
    ///     caught up only after a pass that finds nothing. Internal: a test seam, so a test can hold a slot behind
    /// </summary>
    internal TimeSpan CatchUpRecoveryRepeat { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    ///     GH-6002. The most batches of <see cref="RecoveryBatchSize" /> due scheduled messages one scheduled job poll
    ///     promotes. A poll keeps taking batches while each one comes back full, so a burst of messages that come due
    ///     together drains in one poll instead of one batch every <see cref="ScheduledJobPollingTime" />. Each batch
    ///     takes and releases the scheduled job lock in its own short transaction.
    ///
    ///     <para>The poll also stops once it has run for <see cref="ScheduledJobPollingTime" />, or once a local queue it
    ///     feeds is at its buffering limit or is not accepting messages, so other nodes get a share of a large burst.
    ///     Default is 100. 1 is the 6.x behaviour of one batch per poll, which
    ///     <see cref="WolverineOptions.RestoreV6Defaults" /> puts back. A value set explicitly always wins.</para>
    /// </summary>
    public int ScheduledJobMaxBatchesPerPoll
    {
        get => _scheduledJobMaxBatchesPerPoll ?? (V6DefaultsRestored ? 1 : 100);
        set => _scheduledJobMaxBatchesPerPoll = value;
    }

    private int? _scheduledJobMaxBatchesPerPoll;

    /// <summary>
    ///     GH-6779. The most pages of <see cref="RecoveryBatchSize" /> outgoing envelopes one pass of outbox recovery
    ///     claims for a destination. A pass keeps taking pages while each one comes back full, so the messages an
    ///     interruption left in the outbox go out at the speed of the destination rather than one page every
    ///     <see cref="ScheduledJobPollingTime" />.
    ///
    ///     <para>A pass also stops once it has run for <see cref="ScheduledJobPollingTime" />, when the sending agent
    ///     latches, and while the sending agent holds <see cref="OutboxRecoveryMaxInFlight" /> envelopes or more it waits
    ///     for room before it claims another page. Default is 100. 1 is the 6.x behaviour of one page per pass, which
    ///     <see cref="WolverineOptions.RestoreV6Defaults" /> puts back. A value set explicitly always wins.</para>
    /// </summary>
    public int OutboxRecoveryMaxPagesPerPass
    {
        get => _outboxRecoveryMaxPagesPerPass ?? (V6DefaultsRestored ? 1 : 100);
        set => _outboxRecoveryMaxPagesPerPass = value;
    }

    private int? _outboxRecoveryMaxPagesPerPass;

    /// <summary>
    ///     GH-6779. The most pages one pass of inbox recovery claims for a listener, or null for no page limit. For a
    ///     listener that may run on any node, a page is <see cref="RecoveryBatchSize" /> incoming envelopes; for a listener
    ///     that only runs on one node (<c>ListenerScope.Exclusive</c> or <c>PinnedToLeader</c>), a page is one sweep of as
    ///     many as the listener has room for. A pass keeps taking pages while each one comes back full and the listener
    ///     has room, waiting within <see cref="ScheduledJobPollingTime" /> for a full listener to work its queue down to
    ///     <see cref="Wolverine.Transports.BufferingLimits.Restart" />. The relational stores also stop at the count of
    ///     waiting envelopes their recovery poll saw.
    ///
    ///     <para>Default is 1,000. <see cref="WolverineOptions.RestoreV6Defaults" /> puts back 6.x's behaviour, which
    ///     differed by store: the relational stores (and Marten, Polecat, Fisher and EF Core) and listeners that only run
    ///     on one node had no page limit, so this reads null; RavenDB and CosmosDB took one page per pass, and still do
    ///     under <see cref="WolverineOptions.RestoreV6Defaults" />. A value set explicitly, null included, always wins, for
    ///     every store.</para>
    /// </summary>
    public int? InboxRecoveryMaxPagesPerPass
    {
        get => _inboxRecoveryMaxPagesPerPassIsSet
            ? _inboxRecoveryMaxPagesPerPass
            : V6DefaultsRestored ? null : 1000;
        set
        {
            _inboxRecoveryMaxPagesPerPass = value;
            _inboxRecoveryMaxPagesPerPassIsSet = true;
        }
    }

    /// <summary>
    ///     GH-6779. The inbox page cap for RavenDB and CosmosDB, which took one page per pass in 6.x:
    ///     <see cref="InboxRecoveryMaxPagesPerPass" />, except that <see cref="WolverineOptions.RestoreV6Defaults" /> makes
    ///     it 1 rather than no limit
    /// </summary>
    internal int? DocumentStoreInboxRecoveryMaxPagesPerPass => _inboxRecoveryMaxPagesPerPassIsSet
        ? _inboxRecoveryMaxPagesPerPass
        : V6DefaultsRestored ? 1 : 1000;

    private int? _inboxRecoveryMaxPagesPerPass;
    private bool _inboxRecoveryMaxPagesPerPassIsSet;

    /// <summary>
    ///     GH-6779. How many envelopes a sending agent may hold in memory (waiting, batching or being sent, see
    ///     <see cref="Wolverine.Transports.Sending.ISendingQueueDepth" />) before outbox recovery stops claiming more of
    ///     that destination's outbox and waits for it to send what it has. Recovery claims a page only while the agent
    ///     holds fewer than this, so it never puts much more than this plus one page of <see cref="RecoveryBatchSize" />
    ///     into a destination's memory, however far behind the destination is. Messages your own code publishes count
    ///     against the limit too, so recovery gives way to them. Default is 1,000, the same as a listener's default
    ///     <see cref="Wolverine.Transports.BufferingLimits" />.
    ///
    ///     <para>Only outbox recovery reads this. Sending your own messages is never held back by it.</para>
    /// </summary>
    public int OutboxRecoveryMaxInFlight { get; set; } = 1000;

    public int AssignedNodeNumber { get; internal set; } = Guid.NewGuid().ToString().GetDeterministicHashCode();

    public CancellationToken Cancellation => _cancellation.Token;


    /// <summary>
    /// Time span before the first health check is executed
    /// </summary>
    public TimeSpan FirstHealthCheckExecution { get; set; } = 3.Seconds();

    /// <summary>
    /// Polling time between health checks
    /// </summary>
    public TimeSpan HealthCheckPollingTime { get; set; } = 10.Seconds();

    /// <summary>
    /// GH-4986. The longest a locally owned event subscription shard waits before it is restarted after the
    /// daemon paused it on a transient failure (<see cref="JasperFx.Events.Daemon.ShardFailure.IsTransient" />:
    /// a connection pool exhausted during a large rebuild, a timeout, a failover). The first restart comes
    /// <see cref="HealthCheckPollingTime" /> after the failure, and every further one for the same shard
    /// doubles that, up to this ceiling, so a shard failing on a starved pool does not keep adding load to
    /// exactly that pool. The shard's count starts over once it has run longer than this ceiling without
    /// failing again. Default five minutes.
    /// </summary>
    public TimeSpan TransientFailureRestartMaxBackoff { get; set; } = 5.Minutes();

    /// <summary>
    /// Age of health check data before a node is considered to be "stale" or dormant and
    /// will be recovered by the durability agent.
    ///
    /// <para>GH-7104 (7.5). A node that could not write its own health check for nearly this long, because the message store
    /// was down or because it was frozen itself, does not count the silence of the other nodes in that time. They get one
    /// more <see cref="HealthCheckPollingTime" /> to write theirs.</para>
    ///
    /// <para>GH-7105 (7.5). Nor does it trust its own agents after that time: another node may have been given them. Actor
    /// slots on a transport without a fence are held until it has read that they are still its own.</para>
    /// </summary>
    public TimeSpan StaleNodeTimeout { get; set; } = 1.Minutes();

    /// <summary>
    ///     GH-3604 / D1: how many consecutive health-check ticks the observing node must see another node
    ///     as stale before it destructively deletes that node's row (which also releases the node's
    ///     in-flight envelope ownership and its agent assignments). Routing to a stale node stops
    ///     immediately regardless — it is dropped from the assignment grid on the first observation — so
    ///     this only adds hysteresis to the irreversible delete, preventing a single stale snapshot read or
    ///     transient blip from ejecting a node that is really alive. Minimum (and default) 2.
    /// </summary>
    public int StaleNodeEjectionThreshold { get; set; } = 2;

    /// <summary>
    ///     GH-3701: a hard cap on the number of rows retained in the node record table
    ///     (<c>wolverine_node_records</c>), the append-only diagnostic log written by
    ///     <c>INodeAgentPersistence.LogRecordsAsync</c> and read back by <c>FetchRecentRecordsAsync</c>.
    ///     <see cref="NodeEventRecordExpirationTime" /> bounds those rows by *age* only, which puts no ceiling on
    ///     the table at all: a cluster churning assignments writes one <c>AssignmentChanged</c> row per agent per
    ///     decision, so millions of rows a day fit comfortably inside the age window and turn an
    ///     agent-assignment incident into a database capacity problem on top of it. This cap is applied on the
    ///     same housekeeping pass as the age sweep, every <see cref="NodeRecordPruningPeriod" />, against the
    ///     <c>Main</c> store only. Raise it on very large agent universes, where one assignment wave is already
    ///     thousands of rows. Set to zero or a negative number to keep the age sweep as the only bound, which
    ///     was the behavior before 6.24.1.
    /// </summary>
    public int NodeRecordRetention { get; set; } = 10_000;

    /// <summary>
    ///     GH-3701: how often the node record table is pruned, both by age
    ///     (<see cref="NodeEventRecordExpirationTime" />) and down to <see cref="NodeRecordRetention" /> rows.
    ///     Deliberately far slower than <see cref="ScheduledJobPollingTime" /> — this is a housekeeping scan
    ///     over a table nothing on the hot path reads, and until 6.24.1 it was being appended to every
    ///     five-second recovery batch instead.
    /// </summary>
    public TimeSpan NodeRecordPruningPeriod { get; set; } = 1.Hours();

    /// <summary>
    ///     How often should Wolverine do a full check that all assigned agents are
    ///     really running and try to restart (or stop) any differences from the last
    ///     good set of assignments
    /// </summary>
    public TimeSpan CheckAssignmentPeriod { get; set; } = 30.Seconds();

    /// <summary>
    ///     How long the cluster's node set must be unchanged before the leader runs its first agent
    ///     assignment pass. A rolling deploy brings pods up one at a time, and the leader assigns against
    ///     whatever nodes exist at that moment, so every pod that joins afterwards triggers another
    ///     rebalance. On a large agent universe -- database-per-tenant Marten with one subscription agent
    ///     per tenant per projection -- each wave is thousands of agent starts and stops, and the fleet is
    ///     below full throughput until the last one lands. Waiting for the node set to go quiet collapses
    ///     those waves into a single pass.
    ///
    ///     Only nodes <i>joining</i> are waited out. A node that leaves has taken its agents with it, so
    ///     that work is running nowhere and waiting would be exactly wrong -- a departure assigns
    ///     immediately and cancels any wait in progress. <see cref="MaxAssignmentSettleTime" /> bounds the
    ///     wait so a cluster that keeps gaining nodes is still served.
    ///
    ///     Zero (the default) keeps the previous behavior: assign on the first tick after leadership,
    ///     however new the node set is. The cost of a non-zero value is that a cold start runs no agents at
    ///     all until it elapses, so size it against the rollout it is meant to absorb -- tens of seconds for
    ///     a rolling deploy whose pods come up within a minute of each other.
    /// </summary>
    public TimeSpan AssignmentSettlePeriod { get; set; } = 0.Seconds();

    /// <summary>
    ///     The longest the leader will hold agent assignment back waiting for
    ///     <see cref="AssignmentSettlePeriod" /> of quiet. A cluster that gains a node every few seconds --
    ///     an autoscaler ramping up, or a node flapping in and out -- would otherwise never settle and never
    ///     be assigned. Measured from the first join of the current wait, not from process start. Ignored
    ///     when <see cref="AssignmentSettlePeriod" /> is zero. Default 1 minute.
    /// </summary>
    public TimeSpan MaxAssignmentSettleTime { get; set; } = 1.Minutes();

    /// <summary>
    ///     The node count that ends a <see cref="AssignmentSettlePeriod" /> wait early: once at least this
    ///     many nodes are live, the leader assigns without waiting the period out. This is the fast path for
    ///     a cold start of a deployment whose replica count you know — the timer is then only the fallback
    ///     for a pod that never arrives. Leave it at zero (the default, off) for a rolling deploy where the
    ///     outgoing pods are still live and counted, since the target would already be met on the first tick
    ///     and nothing would ever be waited out. Ignored when <see cref="AssignmentSettlePeriod" /> is zero.
    /// </summary>
    public int AssignmentSettleNodeCount { get; set; }

    /// <summary>
    ///     GH-4897. How many of its first assignment evaluations a newly elected leader spends NOT placing
    ///     agents that are running nowhere yet, when it took over a cluster whose other nodes already hold
    ///     assignments. The pending-assignment ledger is leader-local, so a new leader cannot see the starts
    ///     its predecessor dispatched that have not yet come up as persisted rows; placing those agents
    ///     straight away can send one to a second node while the first copy is still starting. Holding the
    ///     unplaced ones back for a snapshot cycle lets those rows appear and be kept where they are.
    ///
    ///     Only agents that are running nowhere and have no start in flight wait; moves, stops and every
    ///     agent already visible proceed. The hold only applies when another node already holds assignments;
    ///     a cold cluster's first leader is governed by <see cref="LeaderColdStartHoldEvaluations" /> instead.
    ///     Default 1. Zero disables it.
    /// </summary>
    public int LeaderTakeoverHoldEvaluations { get; set; } = 1;

    /// <summary>
    ///     GH-4569. How many assignment evaluations the first node of a cold cluster spends NOT placing agents
    ///     while it is the only node registered. With nobody else in the node table every distribution hands
    ///     that node the whole agent universe, and each node that joins afterwards is served out of the first
    ///     node's own lane as a stop-then-start: on the reported fleet 37,310 of 37,388 agents started on the
    ///     first node before any peer got a share. One or two evaluations is enough for pods that start
    ///     together to register and take their share from the outset.
    ///
    ///     Only applies when the wave being held is larger than <see cref="AgentStartBatchSize" />, so a single
    ///     node running a handful of agents is not made to wait for peers that are never coming, and ends the
    ///     moment a second node registers. A rollout whose pods arrive over a longer period is what
    ///     <see cref="AssignmentSettlePeriod" /> is for. Default 1. Zero disables it.
    /// </summary>
    public int LeaderColdStartHoldEvaluations { get; set; } = 1;

    /// <summary>
    ///     GH-4569. Whether this node may be elected leader of the cluster and run the agent assignment. Every
    ///     node is eligible by default. Set it to false on a node that should run agents but never decide
    ///     their placement -- the warm-up nodes of a blue/green rollout, whose own store enumerates the NEW
    ///     version's agents and which would otherwise evaluate the whole cluster from the least representative
    ///     node in it. An ineligible node still heartbeats, ejects stale peers, reconciles and sweeps its own
    ///     agents, and takes whatever assignments the leader gives it; it simply never contends for the
    ///     leadership lock. At least one node of the cluster must be eligible, or nothing is ever assigned.
    /// </summary>
    public bool LeadershipEligible { get; set; } = true;

    /// <summary>
    ///     GH-4569. The part this node plays in a blue/green rollout. The default is <see cref="Wolverine.NodeRole.Serving"/>.
    ///     A <see cref="Wolverine.NodeRole.Warmup"/> node warms up the new release's projections in the same cluster as
    ///     the serving nodes without doing any of their messaging, and is never eligible for leadership. The
    ///     role travels to the leader as a marker in the node's capabilities, so it needs no change to any
    ///     node table, but the serving nodes -- the leader among them -- must run a Wolverine version that
    ///     understands it before a warm-up node uses it.
    /// </summary>
    public NodeRole NodeRole { get; set; } = NodeRole.Serving;

    /// <summary>
    ///     GH-5601. The work this node takes on in a Balanced cluster. The default is <see cref="NodeWorkloads.All"/>.
    ///     Every node of one application runs the same code against the same message store, and this setting is
    ///     what lets one build run as an HTTP tier (<see cref="NodeWorkloads.None"/>), a messaging tier, and the
    ///     nodes that hold the durability agents. Read it from deployment configuration, e.g.
    ///     <c>Wolverine__Workloads=Messaging,Projections</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The setting travels to the leader as a marker in the node's capabilities, so no node table changes,
    ///         and a node without the marker (every 6.x node, and every node left on the default) reads as
    ///         <see cref="NodeWorkloads.All"/>. Roll workloads out only after every node runs 7.0.
    ///     </para>
    ///     <para>
    ///         Checked at startup: <see cref="NodeWorkloads.Durability"/> needs <see cref="NodeWorkloads.Messaging"/>,
    ///         and a <see cref="Wolverine.NodeRole.Warmup"/> node needs <see cref="NodeWorkloads.Projections"/>. A
    ///         <see cref="DurabilityMode.Solo"/> node runs everything whatever this says, and logs a warning when it
    ///         says otherwise. <see cref="DurabilityMode.MediatorOnly"/> and the serverless modes ignore it.
    ///     </para>
    /// </remarks>
    public NodeWorkloads Workloads { get; set; } = NodeWorkloads.All;

    /// <summary>
    ///     GH-7059. What this node is, in words the application chooses: <c>"imports"</c> on the nodes with the memory
    ///     or the file share an import needs, <c>"big-disk"</c>, <c>"eu-west"</c>. A global partitioned topology (an actor
    ///     type's included) can be kept to the nodes with a label through <c>OnlyOnNodesWith()</c>, and an operator can pin
    ///     an agent to a label with <see cref="Runtime.Agents.AgentRestrictions.PinAgentToNodeLabel" />, a pin that outlasts a
    ///     restart because a restarted node comes back with the same labels, if not the same node number. Read them from
    ///     deployment configuration, e.g. <c>Wolverine__Durability__NodeLabels__0=imports</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Labels are compared trimmed and in lower case. They travel to the leader as markers in the node's capabilities
    ///         (<c>wolverine://node-label/imports</c>), the same way <see cref="Workloads"/> does, so no node table changes on
    ///         any store. A node of a Wolverine older than 7.5 carries no labels, so it never takes a labelled topology's slots.
    ///     </para>
    ///     <para>Only <see cref="DurabilityMode.Balanced"/> uses them: a Solo node runs everything.</para>
    /// </remarks>
    public List<string> NodeLabels { get; set; } = new();

    /// <summary>
    ///     GH-5601. Run this node as an HTTP / publish-only node: it serves requests, invokes handlers inline, runs
    ///     its local queues and publishes through the outbox, but starts no application listeners, holds no agents,
    ///     does not poll for scheduled messages and never leads. Sets <see cref="Workloads"/> to
    ///     <see cref="NodeWorkloads.None"/>.
    /// </summary>
    public void RunAsHttpOnlyNode() => Workloads = NodeWorkloads.None;

    /// <summary>
    ///     GH-5601. Run this node as a messaging node that never holds the durability agents: listeners, the
    ///     listener agents, scheduled message polling, recurring schedules and projections. Sets
    ///     <see cref="Workloads"/> to <see cref="NodeWorkloads.Messaging"/> | <see cref="NodeWorkloads.Projections"/>.
    /// </summary>
    public void RunAsMessagingNode() => Workloads = NodeWorkloads.Messaging | NodeWorkloads.Projections;

    /// <summary>
    ///     GH-5601. Run this node as a node that may hold the durability agents, which means everything. Sets
    ///     <see cref="Workloads"/> to <see cref="NodeWorkloads.All"/>, the default, and is only named for symmetry
    ///     with <see cref="RunAsHttpOnlyNode"/> and <see cref="RunAsMessagingNode"/>.
    /// </summary>
    public void RunAsDurabilityNode() => Workloads = NodeWorkloads.All;

    /// <summary>
    ///     GH-5601. Whether this node runs every workload in <paramref name="workloads"/>.
    /// </summary>
    internal bool Runs(NodeWorkloads workloads) => (Workloads & workloads) == workloads;

    /// <summary>
    ///     Whether this node may contend for leadership: <see cref="LeadershipEligible"/>, never on a
    ///     <see cref="Wolverine.NodeRole.Warmup"/> node, and never on a node without
    ///     <see cref="NodeWorkloads.Messaging"/> (GH-5601).
    /// </summary>
    internal bool CanLead => LeadershipEligible && NodeRole == NodeRole.Serving && Runs(NodeWorkloads.Messaging);

    /// <summary>
    ///     GH-5601. Refuse a <see cref="Workloads"/> setting this node could not honor. Called at startup, before the
    ///     message store initializes. A Solo node's setting is ignored instead, with a warning, so a test fixture can
    ///     run an application configured as, say, an HTTP-only node in Solo mode.
    /// </summary>
    internal void ValidateWorkloads(Microsoft.Extensions.Logging.ILogger logger)
    {
        // These modes have no cluster to take part in, so there is nothing for the setting to decide
        if (Mode is DurabilityMode.MediatorOnly or DurabilityMode.Serverless or DurabilityMode.ServerlessWithOutbox)
        {
            return;
        }

        if (Runs(NodeWorkloads.Durability) && !Runs(NodeWorkloads.Messaging))
        {
            throw new InvalidOperationException(
                $"Durability.Workloads is '{Workloads}', which has {nameof(NodeWorkloads.Durability)} without " +
                $"{nameof(NodeWorkloads.Messaging)}. A node holding the durability agents recovers inbox envelopes " +
                "by running them through its own listeners, so it has to run Messaging too. Use " +
                $"'{NodeWorkloads.Messaging | NodeWorkloads.Durability}' or add {nameof(NodeWorkloads.Messaging)}.");
        }

        if (Mode == DurabilityMode.Solo)
        {
            if (Workloads != NodeWorkloads.All)
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger,
                    "Durability.Workloads is '{Workloads}', but this node runs in Solo mode, where the one node has to do everything, so it is ignored and the node runs All. Workloads only apply in Balanced mode",
                    Workloads);

                Workloads = NodeWorkloads.All;
            }

            return;
        }

        if (NodeRole == NodeRole.Warmup && !Runs(NodeWorkloads.Projections))
        {
            throw new InvalidOperationException(
                $"Durability.Workloads is '{Workloads}' on a {nameof(Wolverine.NodeRole.Warmup)} node. A warm-up node " +
                $"only warms up projections, so without {nameof(NodeWorkloads.Projections)} it could do nothing. " +
                $"Add {nameof(NodeWorkloads.Projections)}, or leave Workloads at All.");
        }
    }

    /// <summary>
    ///     GH-3604 / D3: the maximum number of agent assignments the leader packs into a single
    ///     <c>StartAgents</c> control message to a node. A node running a very large agent universe
    ///     (e.g. database-per-tenant Marten with thousands of subscription shards) cannot start
    ///     thousands of daemon agents inside one request/reply window, so assignments to a destination
    ///     are chunked into batches of this size and sent one chunk at a time. Default 50.
    /// </summary>
    public int AgentStartBatchSize { get; set; } = 50;

    /// <summary>
    ///     GH-4720. Compress agent command payloads on the wire, under the separate
    ///     <c>binary/wolverine+gzip</c> content type. On by default as of Wolverine 7.0 (GH-5200), off in 6.x.
    ///     <see cref="WolverineOptions.RestoreV6Defaults" /> turns it back off, and an explicit setting always
    ///     wins over either default.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     An agent command carries a list of agent URIs, which at cluster scale is both large and extremely
    ///     compressible — nearly all of it is repeated scheme, family, projection and database structure.
    ///     Measured 3.9x on a GUID-dominated URI shape and up to 24x on a structural one, at roughly 5ms for
    ///     7,592 agents. That shrinks the control queue rows a large cluster writes and re-reads on every
    ///     poll, and it raises the ceiling under <c>Options.MaxIncomingEnvelopeDataSize</c>.
    ///     </para>
    ///     <para>
    ///     <b>Every node in the cluster must run Wolverine 6.44 or later before the first 7.0 node starts.</b>
    ///     Reading the compressed format has been unconditional since 6.44, whatever this setting says, so a
    ///     6.44+ node reads what a 7.0 node writes. A node older than 6.44 does not know the content type and
    ///     rejects the command rather than misreading it -- loudly, but agent assignment to that node stops
    ///     until it is upgraded. If a rolling deploy has to go straight from an older 6.x to 7.0, set this to
    ///     <see langword="false" /> (or call <see cref="WolverineOptions.RestoreV6Defaults" />) until every
    ///     node is on 7.0, then remove the setting.
    ///     </para>
    ///     <para>
    ///     Compression does not REPLACE chunking by <see cref="AgentStartBatchSize" /> (GH-4718). It scales
    ///     the constant; it does not bound anything, and at tens of thousands of agents even a 10x saving is
    ///     back over the reader's limit.
    ///     </para>
    /// </remarks>
    public bool CompressAgentCommands
    {
        get => _compressAgentCommands ?? !V6DefaultsRestored;
        set => _compressAgentCommands = value;
    }

    private bool? _compressAgentCommands;

    /// <summary>
    ///     GH-3604 / D3: the maximum number of agents a receiving node starts concurrently when it
    ///     handles a <c>StartAgents</c> batch. Daemon-agent starts are I/O bound (database round-trips),
    ///     so starting them with bounded parallelism instead of serially lets a batch complete well
    ///     inside the reply window. Default 10.
    /// </summary>
    public int MaxAgentStartParallelism { get; set; } = 10;

    /// <summary>
    ///     GH-3604 / D3 (WO-7): the maximum number of agents this node stops concurrently when it is
    ///     draining every locally-running agent on shutdown. The old sequential drain
    ///     (<c>stopAllAgentsAsync</c>) could not finish thousands of daemon subscription agents inside a
    ///     typical 30s SIGTERM grace window, so agents were SIGKILLed mid-stop with unflushed progression.
    ///     A bounded fan-out makes the shutdown window usable at scale. Default 10.
    /// </summary>
    public int MaxAgentStopParallelism { get; set; } = 10;

    /// <summary>
    ///     GH-3748: once a batched agent command's initial reply window has elapsed without an answer,
    ///     the leader stops waiting passively and starts asking the destination node which of the
    ///     requested agents are actually running (or stopped) at this interval. Each poll is a cheap
    ///     read of the node's in-memory agent registry, so the interval mostly decides how quickly the
    ///     leader notices convergence. Default 10 seconds.
    /// </summary>
    public TimeSpan AgentProgressPollInterval { get; set; } = 10.Seconds();

    /// <summary>
    ///     GH-3748 / GH-3750: how long the leader tolerates ZERO observed progress on an in-flight
    ///     agent batch before giving up on the unconfirmed remainder and letting the next assignment
    ///     evaluation re-decide it. Any progress — one more agent confirmed running or stopped —
    ///     resets this clock, so a node that is slow but converging gets unbounded time while a node
    ///     that is wedged or gone costs a bounded wait. Sized to the slowest legitimate single agent
    ///     start we know of: a Marten projection shard replaying behind a version bump under the
    ///     daemon's bounded side-effect gate, which has a five-minute ceiling. Default 5 minutes.
    ///
    ///     <para>The node that starts or stops an agent waits no longer than this for that one agent either, and then goes
    ///     on with the others. A start that is still out after this long times
    ///     <see cref="MaxAgentStartFailuresBeforeRelease" /> is released to another node, as one that keeps failing is.</para>
    ///
    ///     <para>GH-7103 (7.5). This is not how long a start command that got lost costs. A node also says what it is
    ///     starting or has queued to start, and an agent it knows nothing about on two polls in a row
    ///     (<see cref="AgentProgressPollInterval" />) is not waited for any longer. The leader starts it again once
    ///     twice the <see cref="CheckAssignmentPeriod" /> has passed since the first command.</para>
    /// </summary>
    public TimeSpan AgentProgressStallTimeout { get; set; } = 5.Minutes();

    /// <summary>
    ///     <see cref="AgentProgressStallTimeout" /> as something a timer accepts: zero, negative or more than it can count
    ///     means no limit
    /// </summary>
    internal TimeSpan AgentWorkTimeLimit =>
        AgentProgressStallTimeout > TimeSpan.Zero && AgentProgressStallTimeout.TotalMilliseconds <= int.MaxValue
            ? AgentProgressStallTimeout
            : Timeout.InfiniteTimeSpan;

    /// <summary>
    ///     GH-4871: how long <see cref="IAgentRuntime.ApplyRestrictionsAsync" /> waits for an agent that an
    ///     operator's restart or pin should have put to work to show up in the persisted node assignments,
    ///     before it reports the change as not confirmed. The kickstarted health check dispatches its
    ///     assignment commands asynchronously, so the start may still be in flight when the inline drain
    ///     returns; a healthy start lands within milliseconds, so this only runs its full length when an
    ///     agent genuinely will not start. Default 10 seconds.
    /// </summary>
    public TimeSpan AgentRestrictionConfirmationTimeout { get; set; } = 10.Seconds();

    /// <summary>
    ///     GH-3519: how many extra times this node immediately re-tries an agent that failed to start,
    ///     before giving up and leaving it to the next assignment reevaluation. A first-assignment start
    ///     races the subsystems the agent depends on — an event-subscription shard evaluated before its
    ///     store's high-water detection is up is the reported case, and on a multi-store host a different
    ///     shard lost that race on every boot. Without a local retry the loser waited a full
    ///     <see cref="CheckAssignmentPeriod" /> (30s by default) doing nothing while its high-water mark
    ///     climbed. Set to 0 to restore the old single-attempt behavior. Default 2.
    /// </summary>
    public int AgentStartRetryAttempts { get; set; } = 2;

    /// <summary>
    ///     GH-3519: how long this node waits before each of the <see cref="AgentStartRetryAttempts" />
    ///     immediate re-tries of a failed agent start, multiplied by the attempt number so the second
    ///     retry waits twice as long as the first. Sized for a startup race that resolves in well under a
    ///     second, not for an outage — a failure that outlives these attempts is left to the next
    ///     assignment reevaluation rather than retried harder here. Default 250ms.
    /// </summary>
    public TimeSpan AgentStartRetryDelay { get; set; } = 250.Milliseconds();

    /// <summary>
    ///     GH-3888: how many node-local auto-restarts a stalled event-subscription agent may burn
    ///     without its sequence advancing before it gives up on this node. Once the budget is exhausted,
    ///     the node releases the agent's assignment — provided another live node advertises the
    ///     capability to run it — so the leader can place it on a healthy peer instead of retrying the
    ///     same conditions in the same place forever. Any observed progress resets the budget. Only a
    ///     self-healing failure (<c>ShardFailureCategory.Other</c>) ever reaches the auto-restart path
    ///     at all; per-event failures are surfaced and left alone (GH-3638). Set to 0 or a negative
    ///     number to disable release entirely and keep unbounded local retries (the pre-GH-3888
    ///     behavior). Default 3.
    /// </summary>
    public int MaxLocalAgentRestartsBeforeRelease { get; set; } = 3;

    /// <summary>
    ///     How many consecutive health-check ticks a mismatch between this node's persisted agent
    ///     assignments and its actually-running agents must be observed before the node reconciles
    ///     it. Set to 0 or a negative number to disable the reconciliation sweep. Default 3.
    /// </summary>
    public int LocalAgentReconciliationThreshold { get; set; } = 3;

    /// <summary>
    ///     GH-4407: the most reconciliation actions (starts, stops, restored claims) one node takes on a single
    ///     health-check tick. The sweep runs inside the serialized health check, ahead of the leader's
    ///     assignment pass on the leader node, so after something like a leader crash on a large fleet an
    ///     unbounded sweep could hold that pass back for as long as hundreds of agent starts take. Anything over
    ///     the cap keeps its place and is handled on a later tick, longest-standing first. Set to 0 or a
    ///     negative number for no cap. Default 50.
    /// </summary>
    public int MaxLocalAgentReconciliationsPerTick { get; set; } = 50;

    /// <summary>
    ///     Opt in to capacity-aware agent assignment. Each node advertises its current load (see
    ///     <see cref="NodeLoadMonitor" />) on every heartbeat; the leader prefers the least-loaded
    ///     nodes, never places onto a node at or above <see cref="NodeOverloadThreshold" />, and sheds
    ///     agents off overloaded nodes onto nodes that still have headroom. Requires a message store
    ///     that persists the load advertisement — PostgreSQL, SQL Server, MySQL, Oracle, SQLite, RavenDB
    ///     and Azure Cosmos DB all do (GH-4593); a store that does not is reported as a startup warning.
    ///     Off by default.
    ///     <para>
    ///         Setting this to true <b>requires</b> a <see cref="NodeLoadMonitor" />; there is no
    ///         default. Starting a host with this on and no monitor is a startup error.
    ///     </para>
    ///     <para>
    ///         How strictly load is honored depends on how constrained the placement already is.
    ///         <see cref="Runtime.Agents.AssignmentGrid.DistributeEvenly(string)" /> treats the overload
    ///         threshold as a hard line — every node is a candidate there, so refusing the overloaded
    ///         ones cannot strand an agent, and an agent waits rather than being piled onto a node that
    ///         cannot start it. The capability-aware paths — group affinity for multi-database event
    ///         stores, blue/green across mixed capabilities, and the durability-agent affinity spread —
    ///         treat it as a strong preference instead: their candidate sets are already narrowed by
    ///         declared capabilities, so a second hard constraint could empty one and leave a shard
    ///         database with no running agent at all. There, a node with headroom always wins, but an
    ///         overloaded node still beats nothing.
    ///     </para>
    ///     <para>
    ///         Group affinity additionally moves whole partitions off an overloaded node, at most
    ///         <see cref="OverloadShedBatchSize" /> per evaluation and only when another candidate can
    ///         take the entire partition — a shard database's agents are never split to relieve pressure.
    ///     </para>
    ///     <para>
    ///         On a relational store, the nullable <c>load_factor</c> column on the <c>wolverine_nodes</c>
    ///         table is always created (GH-5193, see <see cref="AlwaysProvisionOptionalSchemaObjects" />),
    ///         so turning this on needs no schema migration. Every statement naming the column is gated on
    ///         this flag, so leaving it off reads and writes nothing. With
    ///         <see cref="AlwaysProvisionOptionalSchemaObjects" /> turned off the column is only created when
    ///         this is on; with <c>AutoCreate.None</c> — or a process without DDL rights — apply the schema
    ///         migration before turning it on, otherwise every heartbeat fails against the missing column.
    ///         The document stores have no schema to migrate: an absent property simply reads back as
    ///         "not advertising".
    ///     </para>
    /// </summary>
    public bool CapacityAwareAssignment { get; set; }

    /// <summary>
    ///     Advertised load percentage at or above which a node is considered overloaded: it begins
    ///     shedding agents, and stops receiving new ones starting 10 points below this value (see
    ///     <see cref="NodeAcceptThreshold" />).
    ///     Default 90.
    /// </summary>
    public double NodeOverloadThreshold { get; set; } = 90;

    /// <summary>
    ///     GH-5163. Advertised load percentage below which a node receives new agents under
    ///     <see cref="CapacityAwareAssignment" />. When null (the default) this is 10 points below
    ///     <see cref="NodeOverloadThreshold" />. Keep it below the overload threshold so placement and
    ///     shedding do not fight around a single value.
    /// </summary>
    public double? NodeAcceptThreshold { get; set; }

    /// <summary>
    ///     Maximum number of agents per scheme the leader moves off an overloaded node in one
    ///     assignment evaluation. Default 1. Shedding only happens when some other node can take the
    ///     work — an overloaded node with nowhere to shed to keeps what it is running.
    /// </summary>
    public int OverloadShedBatchSize { get; set; } = 1;

    /// <summary>
    ///     Sampler for this node's own load. <b>Required</b> when
    ///     <see cref="CapacityAwareAssignment" /> is enabled — there is deliberately no default,
    ///     because what "load" means is specific to what the application does. See
    ///     <see cref="Runtime.Agents.INodeLoadMonitor" />, and
    ///     <see cref="Runtime.Agents.MemoryPressureLoadMonitor" /> for the memory case.
    /// </summary>
    public Runtime.Agents.INodeLoadMonitor? NodeLoadMonitor { get; set; }

    /// <summary>
    ///     GH-3970: how many consecutive assignment ticks may fail to <i>build or start</i> an agent on this
    ///     node before the node releases it to a capable peer, using the same embargo as
    ///     <see cref="MaxLocalAgentRestartsBeforeRelease" />.
    ///
    ///     <para>This is the counterpart budget for a failure that happens <b>before</b> there is an agent
    ///     instance at all. A start that throws out of <c>IAgentFamily.BuildAgentAsync</c> leaves nothing
    ///     registered on the node, so the stall detector — which sweeps the agents this node is actually
    ///     running — never sees it, and no restart budget is ever consumed. Without this the leader learns
    ///     only that the agent is "unconfirmed", which it deliberately does not treat as a failure
    ///     (GH-3750), so the assignment stands and the same agent is requested on the same node again on
    ///     every tick, forever.</para>
    ///
    ///     <para>Note each tick has already made <see cref="AgentStartRetryAttempts" /> + 1 attempts of its
    ///     own before it counts as one failure here, so the default is a deliberately patient
    ///     three-strikes over three separate assignment cycles rather than a hair trigger. A successful
    ///     start clears the count. Set to 0 or a negative number to disable release for failed starts and
    ///     keep the pre-GH-3970 behavior of retrying on the same node indefinitely. Default 3.</para>
    /// </summary>
    public int MaxAgentStartFailuresBeforeRelease { get; set; } = 3;

    /// <summary>
    ///     GH-3888: how long a node withholds a released agent's URI from its advertised capabilities
    ///     after exhausting local restarts on it. While the embargo is live, the leader's
    ///     capability-matched distribution cannot hand the agent straight back to the node that just
    ///     failed it — the anti-bounce half of the release policy. After it lapses, the node advertises
    ///     the capability again and becomes an ordinary candidate; a node that is still sick will burn
    ///     another full restart budget before releasing again, so the worst case is one bounded move per
    ///     cooldown rather than a reassignment storm. A process restart clears all embargoes, since
    ///     capabilities are recaptured at startup. Default 10 minutes.
    /// </summary>
    public TimeSpan AgentReleaseCooldown { get; set; } = 10.Minutes();

    /// <summary>
    /// Opt-in switch for the dynamic listener registry: persisted listener URIs that
    /// are activated at runtime in addition to the listeners declared statically
    /// through <see cref="WolverineOptions"/>. When <c>true</c>, <c>IMessageStore.Listeners</c>
    /// is backed by durable storage (and database-backed message stores create their
    /// listener registry table on first migration); when <c>false</c> (the default),
    /// <c>IMessageStore.Listeners</c> is a no-op store and no listener-registry
    /// schema is provisioned. Default is <c>false</c> so users upgrading Wolverine
    /// see no schema migration churn.
    /// </summary>
    public bool EnableDynamicListeners { get; set; } = false;

    /// <summary>
    /// If using any kind of dynamic multi-tenancy where Wolverine should discover new
    /// tenants, this is the polling time. Default is 5 seconds
    /// </summary>
    public TimeSpan TenantCheckPeriod { get; set; } = 5.Seconds();

    private TimeSpan _updateMetricsPeriod = 5.Seconds();

    /// <summary>
    /// If using any kind of message persistence, this is the polling time
    /// to update the metrics on the persisted envelope counts. Default is 5 seconds.
    /// Must be greater than zero. Use <see cref="DurabilityMetricsEnabled"/> to turn
    /// the polling off entirely.
    /// </summary>
    public TimeSpan UpdateMetricsPeriod
    {
        get => _updateMetricsPeriod;
        set
        {
            // The metrics sweeper paces its pass with Task.Delay, so a non-positive period
            // would hot-spin the sweep loop against every registered database rather than
            // fail. Reject it at configuration time instead.
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(UpdateMetricsPeriod), value,
                    $"{nameof(UpdateMetricsPeriod)} must be greater than zero. Set {nameof(DurabilityMetricsEnabled)} to false to disable durability metrics polling.");
            }

            _updateMetricsPeriod = value;
        }
    }

    /// <summary>
    /// Is the polling for durability metrics enabled? Default is true
    /// </summary>
    public bool DurabilityMetricsEnabled { get; set; } = true;

    /// <summary>
    /// GH-6426. Should the durability metrics sweep also count the open saga instances of every saga type, for the
    /// <c>wolverine.sagas.open</c> gauge and <c>IWolverineObserver.SagaCounts</c>? Each count is a <c>count(*)</c> (or
    /// the store's equivalent) over a saga table, run by the node that owns the database's durability agent, at most once
    /// per <see cref="SagaCountPeriod"/>. Rides the durability metrics sweep, so it is silent unless
    /// <see cref="DurabilityMetricsEnabled"/> is true. Default is true.
    /// </summary>
    public bool SagaCountsEnabled { get; set; } = true;

    private TimeSpan _sagaCountPeriod = 1.Minutes();

    /// <summary>
    /// GH-6426. The least time between two counts of the open saga instances in one database. Saga counts ride the
    /// durability metrics sweep (<see cref="UpdateMetricsPeriod"/>), but an exact count of a large saga table is dearer
    /// than the envelope counts, so they are taken on this longer period. A period shorter than
    /// <see cref="UpdateMetricsPeriod"/> counts on every sweep. Must be greater than zero. Default is 1 minute.
    /// </summary>
    public TimeSpan SagaCountPeriod
    {
        get => _sagaCountPeriod;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(SagaCountPeriod), value,
                    $"{nameof(SagaCountPeriod)} must be greater than zero. Set {nameof(SagaCountsEnabled)} to false to stop counting sagas.");
            }

            _sagaCountPeriod = value;
        }
    }

    /// <summary>
    /// Declares how many connections this application may take against each database server, and
    /// surfaces how many are actually in use. Rides the same sweep as the durability metrics, so
    /// it is silent unless <see cref="DurabilityMetricsEnabled"/> is true. See #3397.
    /// </summary>
    /// <example>
    /// <code>
    /// opts.Durability.ConnectionBudgets
    ///     .ForServer("pg-shard-a", 5432, maxConnections: 400)
    ///     .ForServer("pg-shard-b", 5432, maxConnections: 200);
    /// </code>
    /// </example>
    public ConnectionBudgets ConnectionBudgets { get; } = new();

    /// <summary>
    /// If DeadLetterQueueExpirationEnabled is true, this governs how long persisted
    /// dead letter queue messages will be retained. The default is 10 days from the time
    /// the message is persisted.
    /// </summary>
    public TimeSpan DeadLetterQueueExpiration { get; set; } = 10.Days();
    
    /// <summary>
    /// Governs whether or not dead letter queued messages have expiration enforced for database stored dead letter
    /// messages, after <see cref="DeadLetterQueueExpiration"/>. On by default since 7.0 (GH-5519); it was opt-in
    /// before. On a relational store this adds the <c>expires</c> column and its index to the dead letter table, an
    /// additive migration on the first start. Dead letters already stored have no expiration and are kept. Set this to
    /// false, or call <see cref="WolverineOptions.RestoreV6Defaults"/>, to keep dead letters until they are replayed
    /// or deleted. A value set explicitly always wins.
    /// </summary>
    public bool DeadLetterQueueExpirationEnabled
    {
        get => _deadLetterQueueExpirationEnabled ?? !V6DefaultsRestored;
        set => _deadLetterQueueExpirationEnabled = value;
    }

    private bool? _deadLetterQueueExpirationEnabled;

    /// <summary>
    /// GH-5209. How long an archived dead letter is retained in database storage, measured from when it was
    /// archived. <c>null</c> (the default) leaves archived dead letters under the same rules as any other
    /// dead letter, see <see cref="DeadLetterQueueExpirationEnabled"/>. When set, archived dead letters are
    /// deleted once this has passed since they were archived, whether or not
    /// <see cref="DeadLetterQueueExpirationEnabled"/> is set, and are no longer subject to
    /// <see cref="DeadLetterQueueExpiration"/>
    /// </summary>
    public TimeSpan? ArchivedDeadLetterRetention { get; set; }

    /// <summary>
    /// GH-5209. Computes the failure group of each message moved to dead letter storage. An
    /// <see cref="IDeadLetterFingerprinter"/> registered in the application's container replaces this
    /// at startup. The default is <see cref="DefaultDeadLetterFingerprinter"/>
    /// </summary>
    public IDeadLetterFingerprinter DeadLetterFingerprinter { get; set; } = new DefaultDeadLetterFingerprinter();

    /// <summary>
    /// Configurable time to keep records in the wolverine_node_records storage (or equivalent) for node records.
    /// Default is 5 days
    /// </summary>
    public TimeSpan NodeEventRecordExpirationTime { get; set; } = 5.Days();

    /// <summary>
    /// Health-check threshold for dead-letter-queue growth. When the persisted DLQ count grows
    /// faster than this many envelopes per minute between two consecutive health-check evaluations,
    /// the durability agent reports Degraded. Default is 100/min. See #2646.
    /// </summary>
    public int HealthDeadLetterGrowthPerMinuteThreshold { get; set; } = 100;

    /// <summary>
    /// Health-check threshold for stuck recovery / scheduled-job pollers. When the persisted
    /// inbox+outbox count (or the scheduled count) is non-zero and has not decreased over this
    /// many consecutive evaluations, the durability agent reports Degraded. Default is 3. See #2646.
    /// </summary>
    public int HealthStuckPollCycleThreshold { get; set; } = 3;

    /// <summary>
    /// Health-check threshold for consecutive persistence-layer failures. After this many
    /// consecutive failed poll cycles, the durability agent reports Unhealthy (a single failure
    /// reports Degraded). Default is 3. See #2646.
    /// </summary>
    public int HealthConsecutiveFailureUnhealthyThreshold { get; set; } = 3;

    /// <summary>
    ///     How long a sending agent can be idle before it is considered stale
    ///     and eligible for cleanup. Default is 5 minutes.
    /// </summary>
    public TimeSpan SendingAgentIdleTimeout { get; set; } = 5.Minutes();

    /// <summary>
    /// When this option is enabled retry block used in InlineSendingAgent will synchronously wait on sending task to assure the message is send.
    /// When set to <see langword="false"/> default behavior is used so InlineSendingAgent agent will try to send a message and when failed it will give control to caller and retry on other thread in async manner
    /// </summary>
    public bool UseSyncRetryBlock { get; set; }

    /// <summary>
    /// Controls whether health check operations emit telemetry traces for 'wolverine_node_assignments'. 
    /// Default is true to maintain backwards compatibility. Set to false to completely disable health check tracing.
    /// </summary>
    public bool NodeAssignmentHealthCheckTracingEnabled { get; set; } = true;

    /// <summary>
    /// When set, health check traces will be throttled to emit at most once per this time period.
    /// For example, set to 10 minutes to only emit traces every 10 minutes instead of every health check.
    /// This reduces telemetry volume while still providing periodic visibility.
    /// Default is null (no throttling - all health checks are traced when NodeAssignmentHealthCheckTracingEnabled is true).
    /// </summary>
    public TimeSpan? NodeAssignmentHealthCheckTraceSamplingPeriod { get; set; }

    /// <summary>
    /// GH-6925. Opt in to a node leaving the cluster before it stops: on the host's stop signal it gives up the
    /// leadership, takes no new agents, and hands the agents it runs over to the other nodes, one group (a shard database)
    /// at a time, before the rest of the shutdown goes on. Bounded by <see cref="NodeHandOverTimeout" />. Default is
    /// false, which stops a node exactly as before. Only applies to <see cref="DurabilityMode.Balanced" />.
    /// <see cref="Wolverine.Runtime.IAgentRuntime.LeaveClusterAsync" /> does the same on demand, with or without this
    /// setting.
    /// </summary>
    public bool HandOverAgentsOnShutdown { get; set; }

    /// <summary>
    /// GH-6925. How long a node that leaves the cluster (see <see cref="HandOverAgentsOnShutdown" /> and
    /// <see cref="Wolverine.Runtime.IAgentRuntime.LeaveClusterAsync" />) may take to hand its agents over to the other
    /// nodes, all of it included, before it goes on with its shutdown. It keeps running what has not been handed over
    /// yet, and it does not wait when there is nothing to hand over or no node to hand it to. Default is null, which is
    /// two thirds of the host's <c>HostOptions.ShutdownTimeout</c>: 20 seconds unless the application changed it, which
    /// leaves the rest of the shutdown its share. Zero or less means the node does not leave first at all.
    /// </summary>
    public TimeSpan? NodeHandOverTimeout { get; set; }

    /// <summary>
    /// GH-6925. How long a node that said it is leaving the cluster may go without a health check before the other nodes
    /// count it as gone and place its agents elsewhere, where <see cref="StaleNodeTimeout" /> applies to every other node.
    /// A leaving node writes its health check several times as often until its row is gone, so one that falls silent has
    /// most likely been killed at the end of its grace period. Its row is then ejected after
    /// <see cref="StaleNodeEjectionThreshold" /> checks like any stale node's. Default is 20 seconds, and it is never
    /// longer than <see cref="StaleNodeTimeout" />.
    /// </summary>
    public TimeSpan LeavingNodeStaleTimeout { get; set; } = 20.Seconds();

    /// <summary>
    /// GH-6994. Which node succeeds a leader that leaves the cluster. Default is <see cref="Wolverine.LeaderSuccession.OldestFirst" />,
    /// whichever node takes the leadership lock first, as before 7.5. <see cref="Wolverine.LeaderSuccession.NewestFirst" />
    /// hands the leadership to the newest node that stays, which in a rolling deploy usually runs the new release. Set it
    /// the same way on every node of the cluster
    /// </summary>
    public LeaderSuccession LeaderSuccession { get; set; } = LeaderSuccession.OldestFirst;

    /// <summary>
    /// Maximum time to wait for in-flight message handlers to complete during graceful
    /// shutdown before proceeding with the shutdown sequence. Default is 30 seconds. After that, a
    /// shutdown waits for the same time at most until the senders without an outbox have sent what
    /// they still hold in memory, all of them together.
    /// </summary>
    public TimeSpan DrainTimeout { get; set; } = 30.Seconds();

    /// <summary>
    ///     Get or set the logical Wolverine service name. By default, this is
    ///     derived from the name of a custom WolverineOptions
    /// </summary>
    internal void Cancel()
    {
        _cancellation.Cancel();
    }

    public OptionsDescription ToDescription()
    {
        var desc = new OptionsDescription { Subject = "Wolverine.DurabilitySettings" };
        desc.AddValue(nameof(Mode), Mode);
        desc.AddValue(nameof(MessageIdentity), MessageIdentity);
        desc.AddValue(nameof(DurabilityAgentEnabled), DurabilityAgentEnabled);
        desc.AddValue(nameof(FenceExclusiveDatabaseQueueListeners), FenceExclusiveDatabaseQueueListeners);
        desc.AddValue(nameof(Workloads), Workloads);
        desc.AddValue(nameof(NodeLabels), NodeLabels.Count == 0 ? "(none)" : string.Join(", ", NodeLabels));
        desc.AddValue(nameof(NodeRole), NodeRole);
        desc.AddValue(nameof(RecoveryBatchSize), RecoveryBatchSize);
        desc.AddValue(nameof(OrphanedMessageSweepPollingTime), OrphanedMessageSweepPollingTime);
        desc.AddValue(nameof(OrphanedMessageReleaseBatchSize), OrphanedMessageReleaseBatchSize);
        desc.AddValue(nameof(OrphanedMessageReleaseMaxBatchesPerCycle), OrphanedMessageReleaseMaxBatchesPerCycle);
        desc.AddValue(nameof(KeepAfterMessageHandling), KeepAfterMessageHandling);
        desc.AddValue(nameof(NodeReassignmentPollingTime), NodeReassignmentPollingTime);
        desc.AddValue(nameof(MetricsCollectionSamplingInterval), MetricsCollectionSamplingInterval);
        desc.AddValue(nameof(ScheduledJobPollingTime), ScheduledJobPollingTime);
        desc.AddValue(nameof(ScheduledJobMaxBatchesPerPoll), ScheduledJobMaxBatchesPerPoll);
        desc.AddValue(nameof(OutboxRecoveryMaxPagesPerPass), OutboxRecoveryMaxPagesPerPass);
        desc.AddValue(nameof(OutboxRecoveryMaxInFlight), OutboxRecoveryMaxInFlight);
        desc.AddValue(nameof(InboxRecoveryMaxPagesPerPass),
            InboxRecoveryMaxPagesPerPass?.ToString() ?? "no limit");
        desc.AddValue(nameof(HealthCheckPollingTime), HealthCheckPollingTime);
        desc.AddValue(nameof(TransientFailureRestartMaxBackoff), TransientFailureRestartMaxBackoff);
        desc.AddValue(nameof(StaleNodeTimeout), StaleNodeTimeout);
        desc.AddValue(nameof(CheckAssignmentPeriod), CheckAssignmentPeriod);
        desc.AddValue(nameof(AssignmentSettlePeriod), AssignmentSettlePeriod);
        desc.AddValue(nameof(MaxAssignmentSettleTime), MaxAssignmentSettleTime);
        desc.AddValue(nameof(AssignmentSettleNodeCount), AssignmentSettleNodeCount);
        desc.AddValue(nameof(LocalAgentReconciliationThreshold), LocalAgentReconciliationThreshold);
        desc.AddValue(nameof(MaxLocalAgentReconciliationsPerTick), MaxLocalAgentReconciliationsPerTick);
        desc.AddValue(nameof(CapacityAwareAssignment), CapacityAwareAssignment);
        desc.AddValue(nameof(NodeOverloadThreshold), NodeOverloadThreshold);
        desc.AddValue(nameof(OverloadShedBatchSize), OverloadShedBatchSize);
        desc.AddValue(nameof(TenantCheckPeriod), TenantCheckPeriod);
        desc.AddValue(nameof(UpdateMetricsPeriod), UpdateMetricsPeriod);
        desc.AddValue(nameof(DurabilityMetricsEnabled), DurabilityMetricsEnabled);
        desc.AddValue(nameof(SagaCountsEnabled), SagaCountsEnabled);
        desc.AddValue(nameof(SagaCountPeriod), SagaCountPeriod);
        desc.AddValue(nameof(DeadLetterQueueExpirationEnabled), DeadLetterQueueExpirationEnabled);
        desc.AddValue(nameof(DeadLetterQueueExpiration), DeadLetterQueueExpiration);
        desc.AddValue(nameof(ArchivedDeadLetterRetention), ArchivedDeadLetterRetention?.ToString() ?? "None");
        desc.AddValue(nameof(NodeEventRecordExpirationTime), NodeEventRecordExpirationTime);
        desc.AddValue(nameof(NodeRecordRetention), NodeRecordRetention);
        desc.AddValue(nameof(NodeRecordPruningPeriod), NodeRecordPruningPeriod);
        desc.AddValue(nameof(MaxLocalAgentRestartsBeforeRelease), MaxLocalAgentRestartsBeforeRelease);
        desc.AddValue(nameof(MaxAgentStartFailuresBeforeRelease), MaxAgentStartFailuresBeforeRelease);
        desc.AddValue(nameof(AgentReleaseCooldown), AgentReleaseCooldown);
        desc.AddValue(nameof(SendingAgentIdleTimeout), SendingAgentIdleTimeout);
        desc.AddValue(nameof(AgentRestrictionConfirmationTimeout), AgentRestrictionConfirmationTimeout);
        desc.AddValue(nameof(HandOverAgentsOnShutdown), HandOverAgentsOnShutdown);
        desc.AddValue(nameof(NodeHandOverTimeout), NodeHandOverTimeout?.ToString() ?? "Two thirds of HostOptions.ShutdownTimeout");
        desc.AddValue(nameof(LeavingNodeStaleTimeout), LeavingNodeStaleTimeout);
        desc.AddValue(nameof(LeaderSuccession), LeaderSuccession);
        desc.AddValue(nameof(DrainTimeout), DrainTimeout);
        desc.AddValue(nameof(EnableInboxPartitioning), EnableInboxPartitioning);
        desc.AddValue(nameof(MessageDeduplicationMode), MessageDeduplicationMode);
        if (MessageDeduplicationMode != MessageDeduplicationMode.None || EnableDeduplicatedResponses)
        {
            desc.AddValue(nameof(DeduplicationWindow), DeduplicationWindow);
            desc.AddValue(nameof(DeduplicationCleanupPollingTime), DeduplicationCleanupPollingTime);
            if (DeduplicationLease.HasValue) desc.AddValue(nameof(DeduplicationLease), DeduplicationLease.Value);
        }

        desc.AddValue(nameof(EnableDeduplicatedResponses), EnableDeduplicatedResponses);
        desc.AddValue(nameof(EnableRecurringMessages), EnableRecurringMessages);
        if (TrackNativeScheduledMessages) desc.AddValue(nameof(TrackNativeScheduledMessages), TrackNativeScheduledMessages);

        if (OutboxStaleTime.HasValue) desc.AddValue(nameof(OutboxStaleTime), OutboxStaleTime.Value);
        desc.AddValue(nameof(AlwaysProvisionOptionalSchemaObjects), AlwaysProvisionOptionalSchemaObjects);
        if (ProvisionInboxStaleTimeIndex) desc.AddValue(nameof(ProvisionInboxStaleTimeIndex), ProvisionInboxStaleTimeIndex);
        if (UseTransactionScopedDurabilityPassLock) desc.AddValue(nameof(UseTransactionScopedDurabilityPassLock), UseTransactionScopedDurabilityPassLock);
        if (InboxStaleTime.HasValue) desc.AddValue(nameof(InboxStaleTime), InboxStaleTime.Value);
        if (MessageStorageSchemaName != null) desc.AddValue(nameof(MessageStorageSchemaName), MessageStorageSchemaName);
        return desc;
    }
}