#nullable enable

using System.Text.Json;
using ImTools;
using JasperFx.CommandLine.Descriptions;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Batching;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Interop;
using Wolverine.Runtime.Routing;
using Wolverine.Runtime.Scheduled;
using Wolverine.Runtime.Serialization;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Util;

namespace Wolverine.Configuration;

public enum PartitionSlots
{
    Three = 3,
    Five = 5,
    Seven = 7,
    Nine = 9
}

/// <summary>
/// Marker interface that tells Wolverine internals that this endpoint directly
/// integrates with the active transactional inbox
/// </summary>
/// <remarks>
/// GH-4035. This is <i>only</i> about inbox integration: it routes scheduled retries to
/// <see cref="ScheduleRetryAsync"/> and it tells <c>DurableReceiver</c> that the endpoint persists
/// incoming messages itself, so the arrival INSERT is skipped and the delivery is completed on receipt.
/// Do not reuse it to mean "this queue has storage of its own" -- see <see cref="IStorageBackedQueue"/>.
/// </remarks>
public interface IDatabaseBackedEndpoint
{
    Task ScheduleRetryAsync(Envelope envelope, CancellationToken cancellation);
}

/// <summary>
/// Marker for a queue whose contents live in storage that Wolverine itself provisions -- the database
/// queue tables, or a Redis stream and its scheduled sorted set -- rather than in an external broker.
/// <see cref="Wolverine.Runtime.StorageExtensions.ClearAllWolverineStorageAsync"/> builds and empties
/// exactly these.
/// </summary>
/// <remarks>
/// GH-4035. This used to be inferred from <see cref="IDatabaseBackedEndpoint"/>, which meant a change
/// to an endpoint's <i>inbox</i> behaviour silently changed whether integration tests could reset it.
/// Removing that marker from the Redis stream endpoint in GH-4028 dropped Redis out of the reset with
/// nothing in CI able to see it. The two concerns are separate now: an endpoint may be either, both, or
/// neither.
/// </remarks>
public interface IStorageBackedQueue;

public enum TenancyBehavior
{
    /// <summary>
    /// In the case of being used within a multi-tenancy aware transport setup,
    /// this endpoint is tenant specific
    /// </summary>
    TenantAware,
    
    /// <summary>
    /// In the case of being used within a multi-tenancy aware transport setup,
    /// this endpoint is global across all tenants
    /// </summary>
    Global
}

/// <summary>
///     Defines how message listening or sending functions
///     at runtime
/// </summary>
public enum EndpointMode
{
    /// <summary>
    ///     Persistence backed inbox for listeners or outbox for sending endpoints
    /// </summary>
    Durable,

    /// <summary>
    ///     Outgoing or incoming messages are buffered in local, in memory queues
    /// </summary>
    BufferedInMemory,

    /// <summary>
    ///     Incoming messages are processed inline with the external message listening. Outgoing messages are delivered inline
    ///     with the triggering operation
    /// </summary>
    Inline,

    /// <summary>
    ///     Incoming messages flow through an in-memory (optionally group-partitioned) execution block while the broker
    ///     delivery is held unacknowledged, and are settled natively -- acked on handler success, nacked or dead-lettered
    ///     on terminal failure -- from the completion continuation. Buffered's throughput and partitioning with Inline's
    ///     no-loss guarantee, and no database involvement. See GH-3708.
    ///     <para>
    ///     Opt-in per transport: a transport must override <c>supportsNativeAck</c> to accept this mode, because most
    ///     settlement models cannot express out-of-order completion.
    ///     </para>
    /// </summary>
    NativeAck
}

public enum EndpointRole
{
    /// <summary>
    ///     This endpoint is configured by Wolverine itself
    /// </summary>
    System,

    /// <summary>
    ///     This endpoint is configured and owned by the application itself
    /// </summary>
    Application
}

public enum ListenerScope
{
    /// <summary>
    /// If this endpoint is a listener, it should be active on all nodes for
    /// competing consumers load balancing
    /// </summary>
    CompetingConsumers,

    /// <summary>
    /// If this endpoint is a listener, it should only be active on a single node.
    /// This is mostly appropriate for
    /// </summary>
    Exclusive, 
    
    /// <summary>
    /// This listening endpoint should only be active on leader nodes (or when running in Solo). This
    /// setting is probably only useful for administrative functions
    /// </summary>
    PinnedToLeader
}

public abstract class Endpoint<TMapper, TConcreteMapper> : Endpoint
    where TConcreteMapper : TMapper, IEnvelopeMapper
{
    protected Endpoint(Uri uri, EndpointRole role) : base(uri, role)
    {
        
    }

    private Action<TConcreteMapper, IWolverineRuntime>? _customizeMapping;

    protected internal void customizeMapping(Action<TConcreteMapper, IWolverineRuntime> customization)
    {
        _customizeMapping = customization ?? throw new ArgumentNullException(nameof(customization));
    }

    protected internal void registerMapperFactory(Func<IWolverineRuntime, TMapper> factory)
    {
        _mapperFactory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    private Func<IWolverineRuntime, TMapper>? _mapperFactory;
    
    public TMapper BuildMapper(IWolverineRuntime runtime)
    {
       if (EnvelopeMapper != null) return EnvelopeMapper;

       if (_mapperFactory != null)
       {
           return _mapperFactory(runtime);
       }
       
       var mapper = buildMapper(runtime);
       _customizeMapping?.Invoke(mapper, runtime);
       
       if (MessageType != null)
       {
           mapper.ReceivesMessage(MessageType);
       }

       return mapper;
    }

    protected abstract TConcreteMapper buildMapper(IWolverineRuntime runtime);


    /// <summary>
    /// When set, overrides the built in envelope mapping with a custom
    /// implementation
    /// </summary>
    public TMapper? EnvelopeMapper { get; set; }

    /// <summary>
    /// True when the user has explicitly wired a custom mapper instance or factory in
    /// place of the per-transport default <see cref="buildMapper"/>. Drives the
    /// <c>"Custom"</c> value on <see cref="Capabilities.EndpointDescriptor.InteropMode"/>
    /// so monitoring tools (e.g. CritterWatch) can flag endpoints that are using a
    /// non-default envelope shape. See #2641.
    /// </summary>
    protected internal override bool HasCustomEnvelopeMapper =>
        EnvelopeMapper is not null || _mapperFactory is not null;
}

/// <summary>
///     Configuration for a single message listener within a Wolverine application
/// </summary>
public abstract partial class Endpoint : ICircuitParameters, IDescribesProperties
{
    internal readonly List<IDelayedEndpointConfiguration> DelayedConfiguration = new();

    // GH-4262. DelayedConfiguration is mutated from two places that hold DIFFERENT locks --
    // RegisterDelayedConfiguration (from the DelayedEndpointConfiguration constructor, which a
    // routing convention calls under its own _senderRegistrationLock) and the Remove at the end of
    // DelayedEndpointConfiguration.Apply() -- while Compile() snapshots it under
    // EndpointCollection._channelLock. One unsynchronized List<T>, so neither excluded the other.
    //
    // A List<T> racing its own ToArray() hands back an array containing a NULL element, in BOTH
    // directions: RemoveAt nulls the vacated slot after decrementing _size, and Add publishes the
    // incremented _size before writing the element. Compile() then dereferenced that null. The lock
    // has to be owned by the ENDPOINT, because the per-configuration _locker cannot serialize two
    // different configurations mutating one endpoint's list.
    private readonly object _delayedConfigurationLock = new();
    private IMessageSerializer? _defaultSerializer;

    // GH-4262. volatile, so a thread taking the fast path in Compile() and seeing true is guaranteed
    // to see everything compile() wrote before it set this. A plain bool gave no such ordering, so a
    // caller could get a half-compiled endpoint back.
    private volatile bool _hasCompiled;
    private int _maxDegreeOfParallelism = Math.Max(Environment.ProcessorCount, 5);
    private BufferingLimits _bufferingLimits = new(1000, 500);

    private EndpointMode _mode = EndpointMode.BufferedInMemory;
    private string? _name;
    private ImHashMap<string, IMessageSerializer> _serializers = ImHashMap<string, IMessageSerializer>.Empty;

    internal ImHashMap<Type, MessageRoute> Routes = ImHashMap<Type, MessageRoute>.Empty;

    protected Endpoint(Uri uri, EndpointRole role)
    {
        Role = role;
        Uri = uri;
        EndpointName = uri.ToString();
    }

    /// <summary>
    /// Short, human-readable name of the underlying broker object kind this endpoint
    /// represents — e.g. <c>"queue"</c>, <c>"exchange"</c>, <c>"topic"</c>,
    /// <c>"subscription"</c>, <c>"stream"</c>. Each transport-specific subclass sets
    /// this value in its constructor; transports whose role is only knowable at
    /// runtime (e.g. <c>NatsEndpoint</c> choosing between Core <c>subject</c> and
    /// JetStream <c>stream</c>) override the property. Surfaced to CritterWatch and
    /// other diagnostic UIs to drive endpoint display. See GH-2601.
    /// </summary>
    public virtual string BrokerRole { get; protected set; } = "endpoint";

    /// <summary>
    /// Controls the maximum number of messages that could be processed at one time.
    /// Default is the greater of Environment.ProcessorCount or 5. Setting this to 1 makes this listening endpoint
    /// be ordered in its processing.
    ///
    /// Only applies to <see cref="EndpointMode.BufferedInMemory"/> and <see cref="EndpointMode.Durable"/>
    /// endpoints, because it governs the size of Wolverine's local execution block -- and an
    /// <see cref="EndpointMode.Inline"/> endpoint has no execution block at all. An Inline endpoint's
    /// concurrency is whatever the transport listener itself does; this value is normalized to 1 at
    /// <see cref="Compile"/> time for an Inline endpoint. See GH-3712.
    /// </summary>
    public int MaxDegreeOfParallelism
    {
        get => _maxDegreeOfParallelism;
        set
        {
            _maxDegreeOfParallelism = value;

            // GH-3712. Distinguishes "the user asked for parallelism" from "nobody ever touched this",
            // so the Inline coherence check can warn about the former without nagging about the default.
            MaxDegreeOfParallelismIsExplicit = true;
        }
    }

    /// <summary>
    /// GH-3712. Has anything actually assigned <see cref="MaxDegreeOfParallelism"/>, as opposed to
    /// leaving the Environment.ProcessorCount-derived default in place?
    /// </summary>
    internal bool MaxDegreeOfParallelismIsExplicit { get; private set; }

    /// <summary>
    /// GH-4059. The <see cref="EndpointMode"/> a LISTENING-side fluent call asked for -- <c>ProcessInline()</c>,
    /// <c>UseDurableInbox()</c>, <c>BufferedInMemory()</c>, <c>ProcessInParallelWithNativeAcks()</c> -- or null
    /// when the listening side never named one.
    /// </summary>
    internal EndpointMode? ListenerRequestedMode { get; private set; }

    /// <summary>
    /// GH-4059. The <see cref="EndpointMode"/> a SENDING-side fluent call asked for -- <c>SendInline()</c>,
    /// <c>UseDurableOutbox()</c>, <c>BufferedInMemory()</c> -- or null when the sending side never named one.
    /// </summary>
    internal EndpointMode? SubscriberRequestedMode { get; private set; }

    /// <summary>
    /// GH-4059. Assign <see cref="Mode"/> on behalf of the listening side, remembering that it was the
    /// listening side that asked.
    /// </summary>
    /// <remarks>
    /// <para><see cref="Mode"/> is one property governing both directions, so on any transport where
    /// publishing and listening resolve to the same <see cref="Endpoint"/> object -- a RabbitMQ queue, a Redis
    /// stream, a Pulsar topic -- whichever side's delayed configuration is applied last wins, and the other
    /// side's request disappears without a word.</para>
    ///
    /// <para>Recording the request separately from the outcome is what lets
    /// <see cref="ListenerConfigurationValidator"/> see the collision at all. A guard in the <see cref="Mode"/>
    /// setter could not: both sides are delayed configuration, so it would catch one ordering and miss the
    /// reverse -- the same reasoning as GH-3712's parallelism clamp.</para>
    /// </remarks>
    internal void RequestListenerMode(EndpointMode mode)
    {
        ListenerRequestedMode = mode;
        Mode = mode;
    }

    /// <summary>
    /// GH-4059. Assign <see cref="Mode"/> on behalf of the sending side, remembering that it was the sending
    /// side that asked. See <see cref="RequestListenerMode"/>.
    /// </summary>
    internal void RequestSubscriberMode(EndpointMode mode)
    {
        SubscriberRequestedMode = mode;
        Mode = mode;
    }

    /// <summary>
    /// GH-3712. The explicitly configured <see cref="MaxDegreeOfParallelism"/> that <see cref="Compile"/>
    /// discarded because this endpoint's mode ignores it. Null when nothing was discarded.
    /// </summary>
    internal int? DiscardedMaxDegreeOfParallelism { get; private set; }

    /// <summary>
    /// GH-3712. Does this endpoint's mode ignore <see cref="MaxDegreeOfParallelism"/> outright? Used by the
    /// diagnostics output so an ignored setting is never displayed as though it were live.
    /// </summary>
    internal bool ModeIgnoresParallelism => Mode == EndpointMode.Inline;

    /// <summary>
    /// GH-4061. Does this endpoint send synchronously, awaiting the transport, rather than through a batching
    /// sender?
    ///
    /// <para>
    /// Transports use this to choose between their inline sender and a <c>BatchedSender</c>. It is one property
    /// because getting it wrong is silent and total: a <c>BatchedSender</c> only functions once the sending agent
    /// has registered a callback on it, and <c>InlineSendingAgent</c> is NOT an <c>ISenderCallback</c>, so the
    /// registration in <c>EndpointCollection.CreateSendingAgent</c> is skipped for it. A transport that asks
    /// <c>Mode == EndpointMode.Inline</c> directly therefore hands a NativeAck endpoint an unregistered
    /// <c>BatchedSender</c> whose every send throws "This sender has not been registered."
    /// </para>
    ///
    /// <para>
    /// Ask this rather than comparing against <see cref="EndpointMode.Inline"/>, so that a future mode which also
    /// sends inline does not require finding all nine call sites again.
    /// </para>
    /// </summary>
    public bool SendsInline => Mode is EndpointMode.Inline or EndpointMode.NativeAck;

    /// <summary>
    /// GH-3712. Render <see cref="MaxDegreeOfParallelism"/> for diagnostics, saying "n/a" rather than
    /// printing a dead number for a mode that never reads it.
    /// </summary>
    internal string DescribeMaxDegreeOfParallelism()
    {
        return ModeIgnoresParallelism ? $"n/a ({Mode})" : MaxDegreeOfParallelism.ToString();
    }

    /// <summary>
    /// If specified, directs this endpoint to use by GroupId sharding in processing.
    /// Only impacts Buffered or Durable endpoints though -- an Inline endpoint has no execution block
    /// to shard, so Wolverine rejects that combination at bootstrap rather than silently dropping the
    /// grouping semantics. See GH-3712.
    /// </summary>
    public PartitionSlots? GroupShardingSlotNumber { get; set; }

    /// <summary>
    ///     GH-6255. Set on the companion local queue of one slot of the actor topology. The queue runs a mailbox per
    ///     actor instead of partitioned lanes, and the slot's listener tells the slot when this node gains or loses it
    /// </summary>
    internal Actors.IActorSlot? ActorSlot { get; set; }

    /// <summary>
    /// In the case of using "sticky handlers"
    /// </summary>
    [IgnoreDescription]
    public List<Type> StickyHandlers { get; } = new();

    private ImHashMap<Type, IMessageHandler> _stickyMessageHandlers = ImHashMap<Type, IMessageHandler>.Empty;

    /// <summary>
    /// Handle <paramref name="messageType" /> with a pre-built <paramref name="handler" /> on this listening
    /// endpoint only, the manual counterpart of <see cref="StickyHandlers" /> for handlers registered the
    /// way <see cref="WolverineOptions.AddMessageHandler(Type, IMessageHandler)" /> registers them. A message
    /// of that type received here runs this handler; everywhere else, including <c>InvokeAsync()</c>, it runs
    /// whatever handles the type globally. Registering a second handler for the same type on the same
    /// endpoint replaces the first.
    /// </summary>
    /// <remarks>
    /// A <see cref="MessageHandler" /> whose <see cref="MessageHandler.Chain" /> is unset gets a chain of its
    /// own when the endpoint compiles at startup, exactly as <c>AddMessageHandler</c> does (including <c>MessageHandler&lt;T&gt;.ConfigureChain()</c>),
    /// so error handling and logging configured for that chain apply to this endpoint's handling only. A handler
    /// whose chain is already set keeps it.
    /// </remarks>
    public void RegisterStickyMessageHandler(Type messageType, IMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        ArgumentNullException.ThrowIfNull(handler);

        _stickyMessageHandlers = _stickyMessageHandlers.AddOrUpdate(messageType, handler);
    }

    internal bool TryFindStickyMessageHandler(Type messageType, out IMessageHandler handler)
    {
        return _stickyMessageHandlers.TryFind(messageType, out handler!);
    }

    internal IEnumerable<KeyValuePair<Type, IMessageHandler>> AllStickyMessageHandlers()
    {
        return _stickyMessageHandlers.Enumerate().Select(x => new KeyValuePair<Type, IMessageHandler>(x.Key, x.Value));
    }

    /// <summary>
    /// Governs whether this endpoint should be "per tenant" or global in the case of using
    /// a broker per tenant
    /// </summary>
    public TenancyBehavior TenancyBehavior { get; set; } = TenancyBehavior.TenantAware;

    /// <summary>
    /// If a listener, what is the scope of the
    /// </summary>
    public ListenerScope ListenerScope { get; set; } = ListenerScope.CompetingConsumers;

    /// <summary>
    /// GH-3590. Is this endpoint's listener only ever active on ONE node of the cluster? Inbox recovery for
    /// such an endpoint is owned by the node hosting the listener (<see cref="ListenerInboxRecovery"/>) rather
    /// than by the per-database durability agent, which is assigned per database and routinely lands on a
    /// different node. Every guard that implements that hand-off asks *this* question, so that the two sides
    /// can never disagree and strand messages in between.
    /// </summary>
    internal virtual bool IsSingleNodeListener => ListenerScope != ListenerScope.CompetingConsumers;

    /// <summary>
    /// GH-7159. Every address this endpoint's inbox rows can carry in <paramref name="store"/>, which is what a single
    /// node listener's own inbox recovery (<see cref="ListenerInboxRecovery"/>) looks for there. Just this endpoint's
    /// address, except on a database queue with a database per tenant: the listener of each database underneath the
    /// queue's stamps that database's own address on the rows it receives
    /// </summary>
    internal virtual IReadOnlyList<Uri> InboxAddressesIn(IMessageStore store) => [Uri];

    /// <summary>
    /// GH-7162. Whether <see cref="InboxAddressesIn"/> can answer more than this endpoint's own address, so a draining
    /// receiver has more to hand back than the rows at <see cref="Uri"/>
    /// </summary>
    internal virtual bool InboxAddressesVaryByDatabase => false;

    /// <summary>
    ///     GH-6682. Whether this endpoint keys what it sends by the envelope's group id, so messages with the same group id
    ///     keep their order on the way through it (a Kafka topic's record key). The Event Model reports the order such a
    ///     sender keeps from the application's message partitioning rules.
    /// </summary>
    internal virtual bool KeysSendsByGroupId => false;

    /// <summary>
    ///     GH-6682 (jasperfx#1442). Whether the broker behind this endpoint delivers a message again when its listener does
    ///     not acknowledge it, after a crash, a lost connection or a nack. An Inline or NativeAck listener acknowledges
    ///     only after the handler is done, so on such a broker a crash cannot lose the message: the Event Model reports
    ///     that listener with <c>AcknowledgesAfterHandling</c>, at-least-once on its side without an inbox. False for a
    ///     local queue, TCP and anything else with no broker holding the message; a broker transport says so itself.
    /// </summary>
    internal virtual bool RedeliversUnacknowledged => false;

    /// <summary>
    ///     GH-7122. Whether the queue behind this endpoint hands its messages to a global partition slot's one consumer in
    ///     the order they were sent: a RabbitMQ queue, a Kafka topic with one partition, a NATS JetStream stream, an
    ///     exclusive or failover Pulsar subscription, a Redis stream, an Azure Service Bus queue or subscription with
    ///     sessions, an Amazon SQS FIFO queue. On such a slot a listener that does not report its reads catches up by a
    ///     round trip (see <see cref="Wolverine.Runtime.Partitioning.GlobalPartitionCatchUp" />). False for everything else,
    ///     whose slots take the local shortcut as soon as they listen, with the order of a group best effort
    /// </summary>
    internal virtual bool DeliversInOrderToOneConsumer => false;

    /// <summary>
    ///     GH-6715. Whether a <see cref="EndpointMode.BufferedInMemory"/> listener on this endpoint settles each delivery
    ///     only once its message is handled, rather than as soon as it is queued in memory (see
    ///     <c>ISettlesAfterHandlingListener</c>). Most buffered listeners acknowledge on receipt, so a crash loses what is
    ///     still in the buffer. One that settles after handling leaves that backlog with the broker, and with
    ///     <see cref="RedeliversUnacknowledged"/> the Event Model reports it with <c>AcknowledgesAfterHandling</c>, as it
    ///     does an inline listener. A Kafka topic says so; its committed offset never passes a record still queued.
    /// </summary>
    internal virtual bool BufferedListenerSettlesAfterHandling => false;

    /// <summary>
    /// Is OpenTelemetry enabled for this endpoint?
    /// </summary>
    public bool TelemetryEnabled { get; set; } = true;

    /// <summary>
    /// GH-6187. Never hand scheduled messages for this endpoint to the broker's own scheduling, even when the
    /// transport supports it. Wolverine holds them in its message store (or its in-memory scheduler without one)
    /// until they are due, which keeps them cancellable and reschedulable through Wolverine
    /// </summary>
    public bool NativeScheduledSendDisabled { get; set; }

    /// <summary>
    /// When using <see cref="EndpointMode.Inline"/>, setting this to <c>true</c> will allow
    /// already-ingested messages to continue processing while the receiver is draining, only
    /// deferring messages after the drain has fully completed. When <c>false</c> (the default),
    /// messages are deferred as soon as the drain begins.
    /// </summary>
    public bool ProcessInlineWhileDraining { get; set; }

    /// <summary>
    ///     Is the endpoint controlled and configured by the application or Wolverine itself?
    /// </summary>
    public EndpointRole Role { get; internal set; }

    /// <summary>
    ///     Local message buffering limits and restart thresholds for back pressure mechanics.
    ///     An <see cref="EndpointMode.Inline"/> endpoint never builds a <c>BackPressureAgent</c>, and neither does an
    ///     <see cref="EndpointMode.NativeAck"/> endpoint whose broker limits the unsettled deliveries itself -- see
    ///     <see cref="ShouldEnforceBackPressure"/>, GH-3712 and GH-7118.
    /// </summary>
    [ChildDescription]
    public BufferingLimits BufferingLimits
    {
        get => Volatile.Read(ref _bufferingLimits);
        set
        {
            // A full fence, see buildBatchMemberLimit()
            Interlocked.Exchange(ref _bufferingLimits, value);

            // GH-3712, same rationale as MaxDegreeOfParallelismIsExplicit
            BufferingLimitsAreExplicit = true;

            // GH-7130: back pressure reads the limits at each check, but this one has to be told
            Volatile.Read(ref _batchMemberLimit)?.Refresh();
        }
    }

    /// <summary>
    /// GH-3712. Has anything actually assigned <see cref="BufferingLimits"/>?
    /// </summary>
    internal bool BufferingLimitsAreExplicit { get; private set; }

    /// <summary>
    ///     If present, adds a circuit breaker to the active listening agent
    ///     for this endpoint at runtime
    /// </summary>
    [ChildDescription]
    public CircuitBreakerOptions? CircuitBreakerOptions { get; set; }

    // GH-6524. Copy-on-write: a routing convention adds a conventional subscription on the first publish of a message
    // type while ExplicitRouting, DurabilityPassInbox and endpoint policies read the subscriptions of every endpoint
    // on other threads, and two conventions can write the same endpoint
    private readonly CopyOnWriteList<Subscription> _subscriptions = new();

    public IList<Subscription> Subscriptions => _subscriptions;

    /// <summary>
    /// GH-6524. Add the conventional subscription for <paramref name="messageType"/> unless a subscription already
    /// matches it, as one atomic step across every convention writing to this endpoint
    /// </summary>
    internal bool TryAddConventionalSubscription(Type messageType)
    {
        return _subscriptions.AddIfMissing(s => s.Matches(messageType), Subscription.ForConventionalType(messageType));
    }


    /// <summary>
    /// For endpoints that send or receive messages in batches, this governs the maximum
    /// number of messages that will be received or sent in one batch. Defaults to 100.
    /// </summary>
    public int MessageBatchSize { get; set; } = 100;

    /// <summary>
    /// For endpoints that send messages in batches, this governs the maximum number
    /// of concurrent outgoing batches
    /// </summary>
    public int MessageBatchMaxDegreeOfParallelism { get; set; } = 1;

    /// <summary>
    /// For endpoints that send messages in batches, this is the maximum time the
    /// sender will wait to accumulate a full batch before flushing what it has.
    /// Defaults to 250ms.
    /// </summary>
    public TimeSpan MessageBatchTimeout { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    ///     Mark whether or not the receiver for this listener should use
    ///     message persistence for durability
    /// </summary>
    public EndpointMode Mode
    {
        get => _mode;
        set
        {
            // GH-3708. NativeAck is gated on its OWN predicate rather than through supportsMode(), deliberately.
            // supportsMode() is default-open -- the base returns true, and several overrides are written as
            // negations (TcpEndpoint's "mode != Inline", SignalRTransport's "mode != Durable") or as a blanket
            // true (HttpEndpoint) -- so routing this member through it would have every un-audited transport
            // silently accept a mode whose settlement model it cannot express. A separate default-false predicate
            // cannot be leaked by an existing override, so only a transport that opts in explicitly accepts it.
            if (value == EndpointMode.NativeAck && !supportsNativeAck)
            {
                throw new InvalidOperationException(
                    $"Endpoint of type {GetType().Name} does not support EndpointMode.{nameof(EndpointMode.NativeAck)}. " +
                    "Native ack processing requires a transport that settles each delivery individually and can settle " +
                    "deliveries out of order; the transport opts in by overriding supportsNativeAck.");
            }

            if (!supportsMode(value))
            {
                throw new InvalidOperationException(
                    $"Endpoint of type {GetType().Name} does not support EndpointMode.{value}");
            }

            _mode = value;
        }
    }

    /// <summary>
    /// GH-3710. When set, this listening endpoint drops -- and immediately settles -- a redelivery of a
    /// message id it has already seen within the configured window. Opt in with
    /// <c>IListenerConfiguration.WithInMemoryIdempotency()</c>; null means the guard does not exist for this
    /// endpoint and costs nothing. Inert on a <see cref="EndpointMode.Durable"/> endpoint, whose inbox
    /// already deduplicates by primary key.
    /// </summary>
    public InMemoryIdempotencySettings? InMemoryIdempotency { get; internal set; }

    /// <summary>
    /// GH-5200. Set by <c>IListenerConfiguration.WithoutInMemoryIdempotency()</c>: keeps a
    /// <see cref="EndpointMode.NativeAck"/> endpoint from getting the in-memory idempotency guard Wolverine 7.0
    /// gives it by default.
    /// </summary>
    internal bool InMemoryIdempotencyOptedOut { get; set; }

    /// <summary>
    /// GH-3710. Built once in <see cref="Compile"/> and deliberately owned by the ENDPOINT rather than the
    /// receiver: a receiver is rebuilt on back pressure recovery and on every listener restart, and those are
    /// precisely the moments that produce redeliveries. A guard scoped to the receiver would forget its
    /// contents at the one instant it is most needed.
    /// </summary>
    internal IIncomingIdempotencyGuard? IdempotencyGuard { get; private set; }

    public RoutingMode RoutingType { get; set; } = RoutingMode.Static;


    internal IWolverineRuntime? Runtime { get; set; }

    /// <summary>
    ///     GH-5196. Set by a tenant-aware broker transport under <see cref="TenantedIdBehavior.DeadLetterUnknownTenants" />:
    ///     an incoming message for a tenant id no registered tenant matches is dead lettered instead of handled
    /// </summary>
    internal UnknownBrokerTenantGuard? UnknownTenantGuard { get; set; }

    /// <summary>
    /// When true, this endpoint will resolve an <see cref="IWireTap"/> from the IoC container
    /// to record message success/failure for auditing purposes.
    /// </summary>
    internal bool UseWireTap { get; set; }

    /// <summary>
    /// Optional keyed service key for resolving a specific <see cref="IWireTap"/>
    /// implementation from the IoC container. When null, the default (non-keyed)
    /// IWireTap registration is used.
    /// </summary>
    internal string? WireTapServiceKey { get; set; }

    /// <summary>
    /// The resolved wire tap instance, populated during <see cref="Compile"/>.
    /// </summary>
    [IgnoreDescription]
    internal IWireTap? WireTap { get; set; }

    /// <summary>
    /// Used by <see cref="Capabilities.EndpointDescriptor"/> to surface a <c>"Custom"</c>
    /// interop mode when the user has wired a non-default envelope mapper for this
    /// endpoint. The base implementation returns <c>false</c> so non-typed endpoints
    /// (local queues, the database control transports, TCP, etc.) are reported as
    /// using the framework default. The generic <see cref="Endpoint{TMapper, TConcreteMapper}"/>
    /// overrides this. See #2641.
    /// </summary>
    [IgnoreDescription]
    protected internal virtual bool HasCustomEnvelopeMapper => false;

    /// <summary>
    ///     Get or override the default message serializer for just this endpoint
    /// </summary>
    /// <exception cref="ArgumentNullException"></exception>
    [IgnoreDescription]
    public IMessageSerializer? DefaultSerializer
    {
        get => _defaultSerializer;
        set
        {
            RegisterSerializer(value ?? throw new ArgumentNullException(nameof(value)));
            _defaultSerializer = value;
        }
    }

    /// <summary>
    ///     Descriptive Name for this listener. Optional.
    /// </summary>
    public string EndpointName
    {
        get => _name ?? Uri.ToString();
        set => _name = value;
    }

    /// <summary>
    ///     The actual address of the listener, including the transport scheme
    /// </summary>
    public Uri Uri { get; }

    /// <summary>
    ///     Is this endpoint used to listen for incoming messages?
    /// </summary>
    public bool IsListener { get; set; } // TODO -- in 3.0, switch this to using ListeningScope

    /// <summary>
    ///     Is this a preferred endpoint for replies to the system?
    /// </summary>
    public bool IsUsedForReplies { get; set; }

    [IgnoreDescription]
    public IList<IEnvelopeRule> OutgoingRules { get; } = new List<IEnvelopeRule>();
    
    [IgnoreDescription]
    public IList<IEnvelopeRule> IncomingRules { get; } = new List<IEnvelopeRule>();

    /// <summary>
    /// In some cases, you may want to tell Wolverine that any message
    /// coming into this endpoint are automatically tagged to a certain
    /// tenant id
    /// </summary>
    public virtual string? TenantId { get; set; }

    /// <summary>
    ///     The name of the external system on the other end of this endpoint — "Stripe", "Legacy ERP" —
    ///     when a listener receives from, or a sender publishes to, something outside this application.
    ///     Optional and purely descriptive (GH-3989): the <em>edge</em> of an Event Modeling translation
    ///     slice is derived from the endpoint itself, but the name is the one thing code cannot say, so it
    ///     is declared here and flows out through <c>EndpointDescriptor.ExternalSystem</c> and onto the
    ///     slice as an external-system element. Set with <c>.ExternalSystem("Stripe")</c> on the listener
    ///     or subscriber configuration.
    /// </summary>
    public string? ExternalSystemName { get; set; }

    /// <summary>
    ///     GH-6637. The handler chains a broker routing convention (<c>UseConventionalRouting()</c>) created this
    ///     listener for, by message type and handler type, so the Event Model can bind the listener to those chains'
    ///     slices as their inbound edge. Description only: unlike <see cref="MessageType" />, this changes nothing about
    ///     how the endpoint receives, routes or deserializes, which matters for a conventional listener that receives
    ///     several message types (a shared queue, a topic subscription). A chain stuck to this endpoint
    ///     (<see cref="StickyHandlers" />, <c>chain.Endpoints</c>) is bound through that already.
    /// </summary>
    internal List<(Type MessageType, Type HandlerType)> ConventionalListenerBindings { get; } = new();

    /// <summary>
    ///     GH-6637. Record that a routing convention created this listener for the chain of <paramref name="messageType" />
    ///     handled by <paramref name="handlerType" />. Idempotent.
    /// </summary>
    internal void RecordConventionalListenerBinding(Type messageType, Type handlerType)
    {
        if (ConventionalListenerBindings.Contains((messageType, handlerType))) return;
        ConventionalListenerBindings.Add((messageType, handlerType));
    }

    /// <summary>
    ///     GH-6609. Whether a message sent to this endpoint could arrive at <paramref name="listener" />, an application
    ///     listener of a host a tracked session tracks. A tracked session that tracks external transports completes a
    ///     send as soon as it is sent when no tracked host could receive it, rather than wait for a receive that never
    ///     comes. By default a queue (or a socket) is received only where it is listened to, and any other broker
    ///     endpoint (an exchange, a topic) might be routed by its broker to any listener of the same transport, since
    ///     that routing cannot be seen from here. A transport overrides this when it knows better
    /// </summary>
    protected internal virtual bool couldBeReceivedAt(Endpoint listener, Envelope envelope)
    {
        if (listener.Uri == Uri) return true;

        // A listener at a parent or child address, such as a database queue and its per-tenant copies
        if (isParentOrChildOf(listener.Uri, Uri)) return true;

        if (BrokerRole is "queue" or "socket") return false;

        return listener.Uri.Scheme.EqualsIgnoreCase(Uri.Scheme);
    }

    private static bool isParentOrChildOf(Uri one, Uri other)
    {
        var first = one.ToString().TrimEnd('/') + "/";
        var second = other.ToString().TrimEnd('/') + "/";
        return first.StartsWith(second, StringComparison.OrdinalIgnoreCase) ||
               second.StartsWith(first, StringComparison.OrdinalIgnoreCase);
    }

    internal IEnumerable<IEnvelopeRule> RulesForIncoming()
    {
        foreach (var rule in IncomingRules)
        {
            yield return rule;
        }

        if (MessageType != null)
        {
            yield return new MessageTypeRule(MessageType);
        }

        if (TenantId.IsNotEmpty())
        {
            yield return new TenantIdRule(TenantId);
        }
    }

    internal ISendingAgent? Agent { get; set; }

    /// <summary>
    ///     Optional default message type if this endpoint only receives one message type
    /// </summary>
    public Type? MessageType { get; set; }

    /// <summary>
    ///     Number of parallel listeners for this endpoint
    /// </summary>
    public int ListenerCount { get; set; } = 1;


    /// <summary>
    ///     Duration of time to wait before attempting to "ping" a transport
    ///     in an attempt to resume a broken sending circuit
    /// </summary>
    public TimeSpan PingIntervalForCircuitResume { get; set; } = 1.Seconds();

    /// <summary>
    ///     How many times outgoing message sending can fail before tripping
    ///     off the circuit breaker functionality. Applies to all transport types
    /// </summary>
    public int FailuresBeforeCircuitBreaks { get; set; } = 3;

    /// <summary>
    ///     Caps the number of envelopes held in memory for outgoing retries
    ///     if an outgoing transport fails.
    /// </summary>
    public int MaximumEnvelopeRetryStorage { get; set; } = 100;

    /// <summary>
    /// Per-endpoint failure handling policies for outgoing message send failures.
    /// When set, these rules take priority over the global SendingFailure policies.
    /// </summary>
    public SendingFailurePolicies? SendingFailure { get; set; }

    public virtual IDictionary<string, object> DescribeProperties()
    {
        var dict = new Dictionary<string, object>
        {
            { nameof(EndpointName), EndpointName },
            { nameof(Mode), Mode },
            { nameof(PingIntervalForCircuitResume), PingIntervalForCircuitResume },
            { nameof(FailuresBeforeCircuitBreaks), FailuresBeforeCircuitBreaks }
        };

        if (Mode == EndpointMode.BufferedInMemory)
        {
            dict.Add(nameof(MaximumEnvelopeRetryStorage), MaximumEnvelopeRetryStorage);
        }

        if (ShouldEnforceBackPressure())
        {
            dict.Add($"{nameof(BufferingLimits)}.{nameof(BufferingLimits.Maximum)}", BufferingLimits.Maximum);
            dict.Add($"{nameof(BufferingLimits)}.{nameof(BufferingLimits.Restart)}", BufferingLimits.Restart);
        }

        if (CircuitBreakerOptions != null)
        {
            dict.Add($"{nameof(CircuitBreakerOptions)}.{nameof(CircuitBreakerOptions.FailurePercentageThreshold)}",
                CircuitBreakerOptions.FailurePercentageThreshold);
            dict.Add($"{nameof(CircuitBreakerOptions)}.{nameof(CircuitBreakerOptions.PauseTime)}",
                CircuitBreakerOptions.PauseTime);
        }

        return dict;
    }

    internal MessageRoute RouteFor(Type messageType, IWolverineRuntime runtime)
    {
        if (Routes.TryFind(messageType, out var route))
        {
            return route;
        }

        route = MessageRoute.For(messageType, this, runtime);

        Routes = Routes.AddOrUpdate(messageType, route);

        return route;
    }
    


    internal void RegisterDelayedConfiguration(IDelayedEndpointConfiguration configuration)
    {
        lock (_delayedConfigurationLock)
        {
            DelayedConfiguration.Add(configuration);
        }
    }

    /// <summary>
    /// GH-4262. Called by <see cref="DelayedEndpointConfiguration{T}"/> once it has applied itself, so the
    /// removal shares the endpoint's lock with the Add above and with <see cref="Compile"/>'s snapshot.
    /// </summary>
    internal void RemoveDelayedConfiguration(IDelayedEndpointConfiguration configuration)
    {
        lock (_delayedConfigurationLock)
        {
            DelayedConfiguration.Remove(configuration);
        }
    }

    /// <summary>
    /// GH-4262. Snapshot the pending delayed configuration under the endpoint's lock. Deliberately
    /// returns rather than applying: Apply() runs user-supplied callbacks and takes its own lock, and
    /// holding this one across either invites a deadlock.
    /// </summary>
    private IDelayedEndpointConfiguration[] snapshotDelayedConfiguration()
    {
        lock (_delayedConfigurationLock)
        {
            return DelayedConfiguration.ToArray();
        }
    }

    // GH-4262. Compile's _hasCompiled check-then-act was a plain read at the top and a plain write at
    // the bottom, with no mutual exclusion over the body in between. Concurrent Compile on ONE endpoint
    // is reachable: EndpointFor, ExclusiveListeners, LeaderPinnedListeners and both StartListenerAsync
    // overloads all call it with no lock at all, while buildSendingAgent calls it under
    // EndpointCollection._channelLock. Two threads could therefore both read false and both run the
    // body -- running every endpoint policy twice, and losing entries from the serializer
    // pre-population below, which is a read-modify-write on an ImHashMap field
    // (_serializers = _serializers.AddOrUpdate(...)) rather than an atomic one.
    //
    // One monitor per endpoint closes it. Per-ENDPOINT deliberately, not shared: compiling two
    // unrelated endpoints at once is normal on every startup and must stay parallel. The lock is taken
    // AFTER EndpointCollection._channelLock on the buildSendingAgent path and is never taken while
    // holding _delayedConfigurationLock (snapshotDelayedConfiguration returns before anything is
    // applied), so it introduces no cycle among Wolverine's own locks.
    private readonly object _compileLock = new();

    /// <summary>
    /// GH-4720. Whether an <see cref="ISerializable" /> agent command sent through this endpoint is written
    /// with <see cref="CompressedIntrinsicSerializer" /> rather than the plain intrinsic one. Stamped from
    /// <c>Durability.CompressAgentCommands</c> at compile time, because the envelope constructor that makes
    /// this choice has the endpoint and nothing else.
    /// </summary>
    internal bool CompressAgentCommands { get; private set; }

    public void Compile(IWolverineRuntime runtime)
    {
        if (_hasCompiled)
        {
            return;
        }

        lock (_compileLock)
        {
            if (_hasCompiled)
            {
                return;
            }

            CompressAgentCommands = runtime.Options.Durability.CompressAgentCommands;

            compile(runtime);

            _hasCompiled = true;
        }
    }

    private void compile(IWolverineRuntime runtime)
    {
        Runtime = runtime;

        runtime.Options.HandlerGraph.RegisterStickyMessageHandlers(this);

        foreach (var policy in runtime.Options.Transports.EndpointPolicies)
        {
            if (policy is IDurabilityModeEndpointPolicy) continue;
            policy.Apply(this, runtime);
        }

        foreach (var configuration in snapshotDelayedConfiguration()) configuration.Apply();

        // GH-5051. The durability mode wins over the endpoint's own configuration. Applied before the delayed
        // configuration, the Serverless policies lost to a per-endpoint UseDurableOutbox() or SendInline().
        // Only the Serverless modes register one of these, so every other mode compiles exactly as before
        foreach (var policy in runtime.Options.Transports.EndpointPolicies)
        {
            if (policy is IDurabilityModeEndpointPolicy) policy.Apply(this, runtime);
        }

        DefaultSerializer ??= runtime.Options.DefaultSerializer;

        // GH-6914. The message type a listener declares (DefaultIncomingMessage<T>(), a transport's raw JSON listener)
        // is the type the handler pipeline reads the body as. It has to be known to the handler graph even when only
        // its subtypes have handlers -- an abstract, polymorphic base -- or the pipeline finds no type by that name and
        // completes the message as "no handler". The message read is dispatched on its runtime type
        if (MessageType != null)
        {
            runtime.Options.HandlerGraph.RegisterMessageType(MessageType);
        }

        if (UseWireTap)
        {
            WireTap = ResolveWireTap(runtime);
        }

        // Pre-populate the endpoint-local serializer cache with every globally-
        // registered serializer (keyed by content-type). This eliminates the
        // first-miss hot-path mutation in TryFindSerializer (formerly an
        // ImHashMap.AddOrUpdate on every previously-unseen content-type), making
        // steady-state lookups pure reads. Endpoint-level overrides registered
        // via RegisterSerializer prior to Compile() are preserved — they take
        // precedence because TryAdd skips entries already in the map.
        foreach (var pair in runtime.Options.ToSerializerDictionary())
        {
            if (!_serializers.Contains(pair.Key))
            {
                _serializers = _serializers.AddOrUpdate(pair.Key, pair.Value);
            }
        }

        normalizeForMode();

        // GH-5200 turned the GH-3710 guard on by default for NativeAck endpoints, and TestAllTransports showed it
        // loses messages there: a redelivery of a message that is still in flight is treated as a duplicate and
        // acknowledged, which on Pulsar settles the message while its first delivery is still being handled, so a
        // draining node loses it (Pulsar native_ack_mode). GH-5533 fixed that -- NativeAckReceiver now holds an
        // in-flight duplicate unsettled and settles it with the original's outcome -- but the guard stays opt-in
        // on every endpoint mode; turning it back on by default is a separate decision.

        // GH-3710. Durable endpoints deduplicate through the inbox's primary key, so a second, weaker
        // in-memory guard in front of it would only add memory. ListenerConfigurationValidator says so in
        // the log rather than leaving it silently inert.
        if (InMemoryIdempotency != null && IdempotencyGuard == null && Mode != EndpointMode.Durable &&
            this is not Transports.Local.LocalQueue)
        {
            // GH-4199: the meter and the endpoint tag come in here so the suppression counters are reported
            // per endpoint, alongside the GH-4048 lease instruments.
            // GH-6821: the generations rotate on the application's clock, like every other deduplication window
            var clock = runtime.DurabilitySettings.Clock;
            IdempotencyGuard = new GenerationalIdempotencyGuard(InMemoryIdempotency,
                runtime.DurabilitySettings.MessageIdentity, () => clock.GetUtcNow(), runtime.Meter, Uri);
        }
    }

    /// <summary>
    /// GH-3712. Converge the endpoint on one state per mode regardless of the order the fluent calls were
    /// made in. <c>ProcessInline()</c> used to clamp MaxDegreeOfParallelism eagerly, which meant
    /// <c>.MaximumParallelMessages(20).ProcessInline()</c> and <c>.ProcessInline().MaximumParallelMessages(20)</c>
    /// ended with different endpoint state for the same two calls. Doing it here -- after endpoint policies and
    /// all delayed configuration have run -- makes the final mode, not the call sequence, decide.
    /// </summary>
    private void normalizeForMode()
    {
        if (Mode != EndpointMode.Inline) return;

        if (MaxDegreeOfParallelismIsExplicit && _maxDegreeOfParallelism > 1)
        {
            DiscardedMaxDegreeOfParallelism = _maxDegreeOfParallelism;
        }

        // Assign the backing field directly so the "was explicitly set" flag still reflects
        // the *user's* intent rather than this normalization.
        _maxDegreeOfParallelism = 1;
    }

    private IWireTap? ResolveWireTap(IWolverineRuntime runtime)
    {
        var services = runtime.Services;
        if (WireTapServiceKey != null)
        {
            return services.GetKeyedService<IWireTap>(WireTapServiceKey);
        }

        return services.GetService<IWireTap>();
    }

    internal bool ShouldSendMessage(Type messageType)
    {
        // Subscriptions added by an IMessageRoutingConvention's PreregisterSenders pass
        // (GH-2588) are NOT explicit publish rules — they exist solely so endpoint
        // policies like UseDurableOutboxOnAllSendingEndpoints can see Subscriptions.Any()
        // at Compile() time. ExplicitRouting and the diagnostics command both call this
        // method to identify user-wired publish rules; counting conventional subscriptions
        // here would short-circuit past LocalRouting / MessageRoutingConventions and break
        // routing precedence for handled messages.
        return Subscriptions.Any(x => !x.IsFromConvention && x.Matches(messageType));
    }

    protected virtual bool supportsMode(EndpointMode mode)
    {
        return true;
    }

    /// <summary>
    /// GH-3708. Does this endpoint's transport accept <see cref="EndpointMode.NativeAck"/>? Default is <c>false</c> for
    /// every endpoint type -- unlike <see cref="supportsMode"/>, which is default-open. A transport may only answer true
    /// if it settles each delivery individually AND tolerates settling them out of order, because the partitioned
    /// execution block completes messages in handler-completion order rather than delivery order. Kafka, for instance,
    /// cannot: a cumulative offset commit has no way to express a gap.
    /// </summary>
    protected virtual bool supportsNativeAck => false;

    /// <summary>
    /// GH-4510. Can anything ever <em>send</em> to this endpoint? Default is <c>true</c>: almost every endpoint is
    /// either bidirectional or outbound. A listen-only endpoint answers <c>false</c> -- an Azure Service Bus
    /// subscription (you publish to its topic instead) and a Kafka topic group (you publish to the topic) are the
    /// two today, and both previously answered a <c>CreateSender</c> call by throwing.
    ///
    /// <para>
    /// This exists because a sticky handler binding says only "deliver this message type to this listener". It is
    /// not a claim that the endpoint is a valid local send target -- but <see cref="Transports.Local.LocalTransport"/>
    /// treated every sticky-bound endpoint as one, so <c>PrepopulateRoutingCache</c> built a sending agent for a
    /// receive-only subscription at startup and took the whole host down with it. A structural answer here is
    /// better than catching the throw, because it also keeps such an endpoint out of routing tables and
    /// diagnostics where it never belonged.
    /// </para>
    /// </summary>
    protected internal virtual bool supportsSending => true;

    /// <summary>
    /// GH-4510. Public read of <see cref="supportsSending"/> for the routing and local-transport code that has to
    /// ask the question from outside the endpoint's own assembly.
    /// </summary>
    internal bool CanSend => supportsSending;

    /// <summary>
    /// GH-4060. Can a message handed back to this listener with <see cref="IChannelCallback.DeferAsync"/> ever be
    /// delivered again? Default is <c>true</c>: nearly every listener sits on a broker cursor or a durable inbox
    /// row, so "hand this back" genuinely means "try it again later".
    ///
    /// <para>
    /// A listener answers <c>false</c> when its delivery has nowhere to come back from -- the motivating case is
    /// Pulsar's <c>TailFromLatest()</c>, which reads through a non-durable <c>Reader</c> that commits no cursor at
    /// all, so its <c>DeferAsync</c> is necessarily a no-op and a deferred message is simply gone. That is a
    /// defensible consequence of choosing an ephemeral cursor, but it makes every requeue-shaped error policy inert,
    /// which is not something the configuration says anywhere. <see cref="ListenerConfigurationValidator"/> reads
    /// this to warn about the combination at bootstrap.
    /// </para>
    /// </summary>
    protected internal virtual bool supportsRedelivery => true;
    /// GH-4048. Does this endpoint's broker put a clock on an <em>unsettled</em> delivery? True for SQS (visibility
    /// timeout), Azure Service Bus (lock duration), Pub/Sub (ack deadline) and JetStream (AckWait); false for
    /// RabbitMQ and Redis Streams, where an unacked delivery lives until the channel closes and there is nothing
    /// to renew.
    /// </summary>
    /// <remarks>
    /// This is the endpoint-side half of the lease contract. Under <see cref="EndpointMode.NativeAck"/> a delivery
    /// is held unsettled for lane queue time <em>plus</em> handler time, so an endpoint that answers true here must
    /// build a listener implementing <see cref="Transports.ISupportLeaseRenewal"/>. <c>ListeningAgent</c> enforces
    /// that at startup, deliberately: without the check, opting into NativeAck and forgetting renewal produces a
    /// silent duplicate generator instead of an error.
    /// </remarks>
    protected internal virtual bool holdsExpiringLease => false;

    /// <summary>
    /// GH-4047. Transport-specific configuration combinations that are only decidable once the FINAL state of the
    /// endpoint has settled -- after endpoint policies and every delayed <c>ListenerConfiguration</c> lambda have run
    /// in <see cref="Compile"/>. Return one message per problem; each is fatal and refuses the bootstrap.
    ///
    /// <para>
    /// <see cref="supportsNativeAck"/> answers "can this transport ever do native acks", which the <see cref="Mode"/>
    /// setter can ask the moment the mode is assigned. This hook answers the different question "can THIS endpoint,
    /// configured the way it actually ended up, do them" -- which the Mode setter cannot ask, because the offending
    /// setting may be applied after the mode. Pulsar is the motivating case: <c>AcknowledgeCumulative()</c> and
    /// <c>ProcessInParallelWithNativeAcks()</c> are individually legal, and whichever of the two the Mode setter
    /// happened to see first would decide whether the pair was caught. Validating after Compile makes the final
    /// state, not the call order, decide.
    /// </para>
    /// </summary>
    protected internal virtual IEnumerable<string> validateModeConfiguration()
    {
        yield break;
    }

    /// <summary>
    /// GH-6560. True when the durability mode never starts a listener, so nothing this endpoint's listener would do at
    /// runtime can happen: <see cref="DurabilityMode.Serverless"/>, <see cref="DurabilityMode.ServerlessWithOutbox"/> and
    /// <see cref="DurabilityMode.MediatorOnly"/>. Messages pushed to the application, or recovered by a durability pass,
    /// are handled without one. Known once the endpoint has compiled
    /// </summary>
    protected internal bool listenersNeverStart => Runtime?.Options.Durability.Mode is DurabilityMode.Serverless
        or DurabilityMode.ServerlessWithOutbox or DurabilityMode.MediatorOnly;

    /// <summary>
    /// GH-5809. The warning counterpart of <see cref="validateModeConfiguration"/>: transport-specific configuration
    /// that will work, but not in the way the user is likely to expect. Checked over the same final, compiled state at
    /// bootstrap for every listening endpoint. Return one message per problem; each is logged as a warning and the
    /// host still starts.
    /// </summary>
    protected internal virtual IEnumerable<string> listenerConfigurationWarnings()
    {
        yield break;
    }

    /// <summary>
    /// Check if this endpoint supports the specified mode
    /// </summary>
    public bool SupportsMode(EndpointMode mode)
    {
        return mode == EndpointMode.NativeAck ? supportsNativeAck : supportsMode(mode);
    }

    // Is this endpoint part of a sharded messaging topology?
    // If so, this should be "auto-started"
    internal bool UsedInShardedTopology { get; set; }

    /// <summary>
    /// If set, this endpoint is part of a global partitioned topology and messages
    /// should be forwarded to this companion local queue URI for processing.
    /// </summary>
    internal Uri? GlobalPartitionLocalQueueUri { get; set; }

    /// <summary>
    ///     GH-7056. Set on the slot endpoints of an actor topology on PostgreSQL, SQL Server, MySQL or Oracle queues: their
    ///     listeners hold the database queue fence in <see cref="DurabilityMode.Balanced"/> mode unless the application
    ///     set <see cref="DurabilitySettings.FenceExclusiveDatabaseQueueListeners"/> itself
    /// </summary>
    internal bool FencedByDefaultInBalancedMode { get; set; }

    /// <summary>
    ///     GH-7057. Set on the slot endpoints of an actor topology, whatever their transport, so a transport can give an
    ///     actor slot defaults of its own: RabbitMQ declares an actor slot queue with a single active consumer
    /// </summary>
    internal bool IsActorSlot { get; set; }

    /// <summary>
    /// GH-7020. On a slot of a global partitioned topology, the catch-up of the node that has just taken the slot or
    /// started listening to it again. The database queues catch up by their reads of the slot's queue, an ordered broker queue by a
    /// round trip through it (GH-7122). Null on every other endpoint, and on a node that has never listened to the slot
    /// </summary>
    internal Wolverine.Runtime.Partitioning.GlobalPartitionCatchUp? GlobalPartitionCatchUp { get; set; }

    /// <summary>
    /// GH-6499 / GH-6501. On a slot of a global partitioned topology's listen-only slot set
    /// (<c>GlobalPartitionedMessageTopology.AllowListenOnlySlots()</c>), the publish target's slot with the same index.
    /// The listen-only slot bridges into the same companion queue, is never published or re-routed to, and has no
    /// exclusive-listener agent of its own: it starts and stops with this slot's agent, on the same node
    /// </summary>
    internal Endpoint? PublishTargetSlot { get; set; }

    /// <summary>
    /// GH-6501. On a publish target's slot, the listen-only slots with the same index on every other slot set. Its
    /// exclusive-listener agent starts and stops them with it
    /// </summary>
    internal List<Endpoint> ListenOnlySlots { get; } = new();

    /// <summary>
    /// GH-7059. The node labels (<see cref="DurabilitySettings.NodeLabels"/>) a node must carry to be given this endpoint's
    /// exclusive-listener agent, from <c>GlobalPartitionedMessageTopology.OnlyOnNodesWith()</c>. Empty for anywhere
    /// </summary>
    internal string[] RequiredNodeLabels { get; set; } = [];

    /// <summary>
    /// GH-6499. True on the slots of a global partitioned topology's listen-only slot sets
    /// </summary>
    internal bool IsListenOnlyGlobalPartitionSlot => PublishTargetSlot != null;

    /// <summary>
    /// GH-7132. A slot whose listening agent begins a <see cref="GlobalPartitionCatchUp"/> on every start, if its listener
    /// reports its reads: the publish target's slots of a global partitioned topology
    /// </summary>
    internal bool IsGlobalPartitionSlotThatCatchesUp =>
        GlobalPartitionLocalQueueUri != null && !IsListenOnlyGlobalPartitionSlot;

    private bool _globalPartitionCatchUpPending;

    /// <summary>
    /// GH-7132. True on a slot from just before its listening agent builds the listener until the agent has begun the
    /// catch-up (or found the listener has none). A listener that reports its reads reads nothing meanwhile: the old
    /// owner may still have messages to hand back
    /// </summary>
    internal bool GlobalPartitionCatchUpPending
    {
        get => Volatile.Read(ref _globalPartitionCatchUpPending);
        set => Volatile.Write(ref _globalPartitionCatchUpPending, value);
    }

    /// <summary>
    /// GH-3867. Set when a <c>BatchMessagesOf</c> definition executes its assembled batches on this
    /// endpoint. Such a queue is its own cascade target: the messages it executes are absorbed into
    /// a batching channel and the resulting batch is enqueued right back onto it. With a bounded
    /// execution block that closes a cycle through the batching channel's own bounded buffers and
    /// can wedge, so these endpoints get an unbounded one — the same trade GH-3287 made for local
    /// queues. Back-pressure is preserved by <see cref="Runtime.Batching.BatchingPendingCounts" />,
    /// which counts pending members against the originating external listener.
    /// </summary>
    internal bool HostsBatchExecution { get; set; }

    public virtual bool AutoStartSendingAgent()
    {
        return UsedInShardedTopology || Subscriptions.Any();
    }

    internal IMessageSerializer? TryFindSerializer(string? contentType)
    {
        if (contentType.IsEmpty())
        {
            return null;
        }

        if (_serializers.TryFind(contentType, out var serializer))
        {
            return serializer;
        }

        // Compile() pre-seeds _serializers with every globally-registered content-
        // type, so reaching this fallback means the message arrived with a content-
        // type that wasn't registered at bootstrap. Read from the global registry
        // without mutating the endpoint cache — under sustained traffic with an
        // unregistered content-type that would otherwise be a hot-path write on
        // every call, but in practice this branch fires rarely (and the global
        // lookup is itself O(1) against a small dictionary).
        return Runtime?.Options.TryFindSerializer(contentType);
    }

    /// <summary>
    ///     Add an additional message serializer to just this endpoint
    /// </summary>
    /// <param name="serializer"></param>
    public void RegisterSerializer(IMessageSerializer serializer)
    {
        _serializers = _serializers.AddOrUpdate(serializer.ContentType, serializer);
    }

    /// <summary>
    ///     Build a message listener for this endpoint at runtime
    /// </summary>
    /// <param name="runtime"></param>
    /// <param name="receiver"></param>
    /// <returns></returns>
    public abstract ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver);

    internal IReceiver MaybeWrapReceiver(IReceiver inner)
    {
        var rules = RulesForIncoming().ToArray();
        return rules.Any() ? new ReceiverWithRules(inner, rules) : inner;
    }
    
    /// <summary>
    ///     Create new sending agent for this
    /// </summary>
    /// <param name="runtime"></param>
    /// <param name="replyUri"></param>
    /// <returns></returns>
    protected internal virtual ISendingAgent StartSending(IWolverineRuntime runtime,
        Uri? replyUri)
    {
        // Compile must be called before CreateSender so that delayed configuration
        // (like InteropWithCloudEvents) is applied before the sender calls BuildMapper()
        Compile(runtime);
        var sender = runtime.Options.ExternalTransportsAreStubbed
            ? new NullSender(Uri, runtime.Options.StubbedSends)
            : CreateSender(runtime);
        return runtime.Endpoints.CreateSendingAgent(replyUri, sender, this);
    }

    protected abstract ISender CreateSender(IWolverineRuntime runtime);

    // This is only surviving to support testing
    internal void ApplyEnvelopeRules(Envelope envelope)
    {
        foreach (var rule in OutgoingRules) rule.Modify(envelope);
    }

    public virtual bool ShouldEnforceBackPressure()
    {
        return Mode switch
        {
            // Handled on the transport's own callback, so there is no backlog to count
            EndpointMode.Inline => false,

            // GH-3708: a NativeAck endpoint never acks on receipt, so a broker with a limit on unsettled deliveries
            // stops delivering by itself. GH-7118: not every broker has one
            EndpointMode.NativeAck => !BrokerLimitsUnsettledDeliveries,
            _ => true
        };
    }

    private BatchMemberLimit? _batchMemberLimit;

    /// <summary>
    /// GH-7118. Does a message wait in front of its batch while <see cref="BatchMemberLimit"/> is used up? In the other
    /// modes back pressure counts the messages in batches and stops the listener, unless the transport has switched it off
    /// </summary>
    internal virtual bool LimitsMessagesInBatches => Mode is EndpointMode.NativeAck or EndpointMode.Inline;

    /// <summary>
    /// GH-7118. The limit on the messages of this listener that wait in batches. Built from
    /// <see cref="BufferingLimits"/> when the first batched message arrives, and follows it from then on (GH-7130)
    /// </summary>
    internal BatchMemberLimit BatchMemberLimit => _batchMemberLimit ?? buildBatchMemberLimit();

    private BatchMemberLimit buildBatchMemberLimit()
    {
        // Several lanes can get here at once, and they have to share one limit
        if (Interlocked.CompareExchange(ref _batchMemberLimit, new BatchMemberLimit(this), null) == null)
        {
            // GH-7130: BufferingLimits may have changed before the setter could see this limit
            _batchMemberLimit.Refresh();
        }

        return _batchMemberLimit;
    }

    /// <summary>
    /// GH-7118. Does the broker stop delivering once this endpoint holds a certain number of deliveries it has not
    /// settled? RabbitMQ's prefetch, JetStream's <c>MaxAckPending</c> and Pub/Sub's flow control do. How many messages
    /// one read may return is not such a limit. False puts an <see cref="EndpointMode.NativeAck"/> listener under
    /// <see cref="BufferingLimits"/>, and its listener then has to implement <c>IPausesForBackPressure</c>: stopping
    /// it would hand the messages it still holds back to the broker.
    /// </summary>
    internal virtual bool BrokerLimitsUnsettledDeliveries => true;

    /// <summary>
    /// GH-4199. The ceiling that actually bounds how many deliveries this endpoint can be holding when
    /// <see cref="ShouldEnforceBackPressure"/> is false -- normally the broker's prefetch window, which is what
    /// stands in for a <c>BackPressureAgent</c> on <see cref="EndpointMode.Inline"/> and, on most brokers,
    /// <see cref="EndpointMode.NativeAck"/>. Reported on <see cref="EndpointHealthSnapshot.InFlightLimit"/> so a
    /// monitoring consumer has something to read the depth against.
    ///
    /// <para>
    /// Null means "this transport has no such ceiling", which is a meaningful answer rather than a missing one:
    /// a consumer should render the depth with no denominator rather than invent one. Do NOT override this with
    /// a number that does not bound the unsettled window -- Redis Streams' read batch, for instance, is a
    /// per-read size and not a cap on unacked entries, so reporting it would recreate exactly the false headroom
    /// this exists to remove.
    /// </para>
    /// </summary>
    public virtual int? InFlightLimit => null;

    /// <summary>
    ///     One time initialization of this endpoint
    /// </summary>
    /// <param name="logger"></param>
    /// <returns></returns>
    public virtual ValueTask InitializeAsync(ILogger logger)
    {
        return ValueTask.CompletedTask;
    }

    internal string SerializerDescription(WolverineOptions options)
    {
        var dict = options.ToSerializerDictionary();
        var overrides = _serializers.Enumerate().Select(x => x.Value)
            .Where(x => !(x is EnvelopeReaderWriter));

        foreach (var serializer in overrides) dict[serializer.ContentType] = serializer;

        dict.Remove("binary/envelope");

        return dict.Select(x => $"{x.Value.GetType().ShortNameInCode()}").Join(", ");
    }

    public virtual bool TryBuildDeadLetterSender(IWolverineRuntime runtime, out ISender? deadLetterSender)
    {
        deadLetterSender = default;
        return false;
    }

    /// <summary>
    /// A transport-agnostic declaration of where this endpoint's dead letters effectively go —
    /// Wolverine's durable store (<see cref="DeadLetterStorageMode.Durable"/>), a native broker dead
    /// letter queue (<see cref="DeadLetterStorageMode.Native"/>), or a native queue bridged back into
    /// durable storage (<see cref="DeadLetterStorageMode.NativeWithRecovery"/>). Monitoring tools read
    /// this through <see cref="Capabilities.EndpointDescriptor.DeadLetterStorage"/> to detect
    /// endpoints whose dead letters are native and un-bridged. The default is
    /// <see cref="DeadLetterStorageMode.Durable"/>; transports with a native dead letter queue
    /// override this.
    /// </summary>
    public virtual DeadLetterStorageMode DeadLetterStorage => DeadLetterStorageMode.Durable;

    internal bool ShouldAutoStartAsListener(DurabilitySettings durability)
    {
        if (!IsListener) return false;
        switch (durability.Mode)
        {
            case DurabilityMode.Solo:
                return true;

            case DurabilityMode.Balanced:
                return ListenerScope == ListenerScope.CompetingConsumers;

            case DurabilityMode.MediatorOnly:
            case DurabilityMode.Serverless:
            case DurabilityMode.ServerlessWithOutbox:
                return false;
        }

        return true;
    }

    public CloudEventsMapper BuildCloudEventsMapper(IWolverineRuntime runtime, JsonSerializerOptions options)
    {
        return new CloudEventsMapper(runtime.Options.HandlerGraph, options);
    }
}