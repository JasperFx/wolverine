using System.Reflection;
using JasperFx.Core;
using Wolverine.Configuration;
using Wolverine.Runtime.Routing;
using Wolverine.Util;

namespace Wolverine.Runtime.Partitioning;

public class GlobalPartitionedMessageTopology : IPartitionedTopology
{
    /// <summary>
    /// GH-6480. How long a re-route of a message that arrived on a listener outside this topology may wait for
    /// its send to the slot before Wolverine gives up, defers the source message and logs a warning, unless
    /// <see cref="ReRouteTimeout"/> changes it
    /// </summary>
    public static readonly TimeSpan DefaultReRouteTimeout = 10.Seconds();

    private readonly WolverineOptions _options;
    private TimeSpan _reRouteTimeout = DefaultReRouteTimeout;
    private readonly List<Subscription> _subscriptions = new();
    private readonly List<Type> _exclusions = new();
    private readonly HashSet<string> _messageTypeNames = new(StringComparer.OrdinalIgnoreCase);
    private PartitionedMessageTopology? _externalTopology;
    private readonly List<PartitionedMessageTopology> _listenOnlyTopologies = new();
    private bool _allowListenOnlySlots;
    private LocalPartitionedMessageTopology? _localTopology;
    private EndpointMode _mode = EndpointMode.Durable;
    private bool _nativeAcks;

    public GlobalPartitionedMessageTopology(WolverineOptions options)
    {
        _options = options;
    }

    /// <summary>
    /// The slot set this topology publishes and re-routes to: the last UseSharded...() call
    /// </summary>
    internal PartitionedMessageTopology? ExternalTopology => _externalTopology;

    /// <summary>
    /// GH-6499. The slot sets of earlier UseSharded...() calls under <see cref="AllowListenOnlySlots"/>, in declaration
    /// order. They listen and run messages in the same partitions as <see cref="ExternalTopology"/>, but nothing is
    /// ever published or re-routed to them
    /// </summary>
    internal IReadOnlyList<PartitionedMessageTopology> ListenOnlyTopologies => _listenOnlyTopologies;
    internal LocalPartitionedMessageTopology? LocalTopology => _localTopology;

    /// <summary>
    /// GH-3709. True when <see cref="ProcessInParallelWithNativeAcks"/> has been called: the slots settle
    /// their own broker deliveries and there is no companion local topology or bridge at all.
    /// </summary>
    internal bool UsesNativeAcks => _nativeAcks;

    /// <summary>
    /// GH-6255. The mode of the slots and their companion local queues, Durable unless <see cref="Mode"/> changed it
    /// </summary>
    internal EndpointMode SlotMode => _mode;

    /// <summary>
    /// GH-6480. The bound on a re-route's send, <see cref="Timeout.InfiniteTimeSpan"/> for none
    /// </summary>
    internal TimeSpan ReRouteTimeoutLimit => _reRouteTimeout;

    /// <summary>
    /// Let this topology listen on the slots of more than one transport. Without it, a second UseSharded...() call on
    /// one topology is refused. With it, each later call makes the slot set before it <b>listen-only</b>, and the last
    /// call is the slot set this topology publishes and re-routes to.
    /// </summary>
    /// <remarks>
    /// <para>GH-6499. The case this exists for is an application that other services publish to directly on more than
    /// one transport -- a CritterWatch console whose monitored services each send to their own broker's slots -- and
    /// that runs the same handlers whichever transport a message arrived on. A listen-only slot set:</para>
    /// <list type="bullet">
    /// <item>listens on the same node as the publish target's slots: ownership is per slot index (GH-6501), so the
    /// node that owns slot <i>i</i> of the publish target also listens on slot <i>i</i> of every listen-only set, and a
    /// handoff moves them together. Slot <i>i</i> of every set is bridged into the same companion local queue
    /// <i>i</i>, so a group's messages run in one partition, on one node, whichever transport they arrived on;</item>
    /// <item>is drained with the publish target's slot: the companion queue's drain-on-handoff releases rows at the
    /// publish target's slot address and at every listen-only slot's address (GH-6502);</item>
    /// <item>is never published or re-routed to. Messages this application publishes, and messages re-routed from a
    /// listener outside the topology, go only to the last set's slots, and the re-route cool-down
    /// (<see cref="ReRouteTimeout"/>) is kept for that transport.</item>
    /// </list>
    /// <para>Every slot set must have the same number of slots, because slot <i>i</i> of each one is partition
    /// <i>i</i>. Under <see cref="ProcessInParallelWithNativeAcks"/> there is no companion local queue to bridge into:
    /// each listen-only slot settles its own deliveries and shards by group id right there, as the publish target's
    /// slots do, and the slot counts must still match.</para>
    /// <para>Call this before the second UseSharded...() call.</para>
    /// </remarks>
    public GlobalPartitionedMessageTopology AllowListenOnlySlots()
    {
        _allowListenOnlySlots = true;
        return this;
    }

    /// <summary>
    /// Bound how long a message that arrives on a listener outside this topology -- and so has to be re-routed to
    /// its slot -- may wait for that send. The re-route runs on the receiving listener's own receive path, so
    /// while it waits that listener takes in nothing else. When the send has not completed in time, Wolverine
    /// defers (requeues) the source message so the broker redelivers it, logs a warning naming the slot endpoint
    /// and its transport, and for the same length of time defers later re-routes to any slot on that transport at once,
    /// rather than letting each of them wait out the timeout again. The default is <see cref="DefaultReRouteTimeout"/>.
    /// </summary>
    /// <remarks>
    /// <para>Pass <see cref="Timeout.InfiniteTimeSpan"/> to wait for the send however long it takes, which is the
    /// behaviour before 7.1.</para>
    /// <para>A transport's own send cannot be cancelled, so a send that times out is abandoned rather than stopped.
    /// If it completes later, the message reaches the slot twice: once from the abandoned send and once when the
    /// deferred source is redelivered and re-routed. Delivery stays at-least-once; handlers on a global partitioned
    /// topology should already tolerate a duplicate.</para>
    /// </remarks>
    /// <param name="timeout">Greater than zero, or <see cref="Timeout.InfiniteTimeSpan"/></param>
    public GlobalPartitionedMessageTopology ReRouteTimeout(TimeSpan timeout)
    {
        if (timeout != Timeout.InfiniteTimeSpan && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout,
                "The re-route timeout must be greater than zero, or Timeout.InfiniteTimeSpan to wait for the send however long it takes");
        }

        _reRouteTimeout = timeout;
        return this;
    }

    /// <summary>
    /// Opt the partitioned slots — the external endpoints AND their companion local queues — out of
    /// the default <see cref="EndpointMode.Durable"/>. Use <see cref="EndpointMode.BufferedInMemory"/>
    /// for lossy, re-reported traffic (telemetry, metrics) where at-most-once delivery with
    /// sender-side FIFO ordering is sufficient and store-and-forwarding every envelope through the
    /// application's message store is the wrong trade (GH-3882). The default remains Durable.
    /// Order-independent: may be called before or after the external topology is configured.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="EndpointMode.Inline"/> is not valid here — partitioned slots depend on queueing
    /// (the external listener bridges into the companion local queue) that inline endpoints bypass.
    /// </exception>
    public GlobalPartitionedMessageTopology Mode(EndpointMode mode)
    {
        if (mode == EndpointMode.NativeAck)
        {
            // GH-3708. A global partitioned topology bridges its external listener into a companion LOCAL queue
            // (GlobalPartitionedReceiverBridge), and a local queue has no broker delivery to settle -- so the
            // native ack would have nothing to ack against. Endpoint-level PartitionProcessingByGroupId() on a
            // NativeAck listener is the supported shape for partitioned native-ack processing.
            throw new ArgumentOutOfRangeException(nameof(mode),
                $"{nameof(EndpointMode)}.{nameof(EndpointMode.NativeAck)} cannot be set through {nameof(Mode)}() on a global partitioned topology. "
                + "The default topology bridges each slot into a companion local queue, which has no broker delivery to settle natively. "
                + $"Call {nameof(ProcessInParallelWithNativeAcks)}() instead -- it removes the companion local topology and the bridge so the "
                + "slot listeners settle their own deliveries. PartitionProcessingByGroupId() directly on a native-ack listener is the "
                + "endpoint-level equivalent.");
        }

        if (mode == EndpointMode.Inline)
        {
            throw new ArgumentOutOfRangeException(nameof(mode),
                "EndpointMode.Inline is not supported for global partitioned topologies. Partitioned slots depend on queueing (the external listener bridges into the companion local queue), which inline endpoints bypass. Use Durable (default) or BufferedInMemory.");
        }

        _mode = mode;
        applyMode();
        return this;
    }

    /// <summary>
    /// Process this topology's slots in parallel with native broker acknowledgements instead of the
    /// durable inbox: each slot listener settles its own deliveries when the handler completes, and
    /// shards into sequential lanes by group id in memory. Partitioned clustering with no database at
    /// all — one exclusive consumer per slot across the cluster, no two messages of a group running
    /// concurrently, at-least-once delivery owned by the broker rather than by the inbox.
    /// </summary>
    /// <remarks>
    /// <para>GH-3709. This is what makes <see cref="EndpointMode.NativeAck"/> reachable from a global
    /// partitioned topology. The default topology bridges each external listener into a companion local
    /// queue and does the partitioned execution there (<c>GlobalPartitionedReceiverBridge</c>), which is
    /// exactly why <see cref="Mode"/> refuses NativeAck — a local queue has no broker delivery to settle.
    /// Calling this removes the companion topology and the bridge, so the slot's own receiver shards
    /// directly and the ack stays tied to the delivery's own channel.</para>
    ///
    /// <para>Trade-offs against the Durable default: no inbox insert or mark-handled per message and no
    /// database on the path, but also no inbox dedup, no outbox atomicity with handler side effects, and
    /// recovery is the broker's redelivery rather than inbox recovery. Ordering is per-slot best effort;
    /// two groups hashing to the same slot serialize against each other.</para>
    ///
    /// <para>The transport must opt in to <see cref="EndpointMode.NativeAck"/>. If it has not, applying
    /// the mode throws at bootstrap naming the endpoint type — see <c>Endpoint.supportsNativeAck</c>.</para>
    /// </remarks>
    public GlobalPartitionedMessageTopology ProcessInParallelWithNativeAcks()
    {
        _nativeAcks = true;
        _mode = EndpointMode.NativeAck;

        // A companion local topology may already exist if LocalQueues() ran first. It is meaningless
        // here -- drop it rather than leaving queues nothing routes to.
        _localTopology = null;

        // ...and so may the bridge, if a UseSharded...() call ran first and tagged its slots. GH-6499: with listen-only
        // slot sets that ordering is the likelier one, and every set has to settle its own deliveries
        foreach (var slot in allExternalSlots())
        {
            slot.GlobalPartitionLocalQueueUri = null;
        }

        applyMode();
        return this;
    }

    private string[] _requiredNodeLabels = [];

    /// <summary>
    /// GH-7059. The node labels a node must carry, every one of them, to own one of this topology's slots
    /// </summary>
    internal IReadOnlyList<string> RequiredNodeLabels => _requiredNodeLabels;

    /// <summary>
    /// GH-7059. Keep this topology's slots to the nodes that carry every one of <paramref name="labels"/>
    /// (<c>opts.Durability.NodeLabels</c>), for work that needs what only some nodes have: the memory or the file share an
    /// import needs, a GPU, a region. The leader spreads the slots evenly over those nodes alone. When no live node
    /// carries the labels, the slots stay unassigned, are placed nowhere else, and that is logged and reported on each
    /// slot's agent (<see cref="Agents.UnplacedReason.NoNodeWithLabels"/>) until a labelled node joins.
    /// Order-independent: may be called before or after the sharded endpoints are configured.
    /// </summary>
    /// <remarks>
    /// <para>Only a <see cref="DurabilityMode.Balanced"/> cluster assigns slots; a Solo node owns every slot whatever its
    /// labels. A slot an operator pinned to a node number stays on that node, labels or not.</para>
    /// </remarks>
    public GlobalPartitionedMessageTopology OnlyOnNodesWith(params string[] labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        if (labels.Length == 0)
        {
            throw new ArgumentException("Name at least one node label", nameof(labels));
        }

        _requiredNodeLabels = labels.Select(Agents.NodeAgentController.NormalizeLabel).Distinct()
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        applyNodeLabels();
        return this;
    }

    private void applyNodeLabels()
    {
        foreach (var slot in allExternalSlots())
        {
            slot.RequiredNodeLabels = _requiredNodeLabels;
        }
    }

    private void applyMode()
    {
        foreach (var slot in allExternalSlots())
        {
            slot.Mode = _mode;
        }

        if (_localTopology != null)
        {
            foreach (var slot in _localTopology.Slots)
            {
                slot.Mode = _mode;
            }
        }
    }

    public void LocalQueues(string baseQueueName, int numberOfEndpoints)
    {
        if (_nativeAcks)
        {
            throw new InvalidOperationException(
                $"A native-ack global partitioned topology has no companion local queues -- {nameof(ProcessInParallelWithNativeAcks)}() "
                + $"makes each slot settle its own broker deliveries, so there is nothing for {nameof(LocalQueues)}() to configure. "
                + $"Remove one of the two calls.");
        }

        _localTopology = new LocalPartitionedMessageTopology(_options, baseQueueName, numberOfEndpoints);
        applyMode();
    }

    internal void SetExternalTopology(Func<WolverineOptions, PartitionedMessageTopology> factory, string baseName)
    {
        SetExternalTopology(factory(_options), baseName);
    }

    internal void SetExternalTopology(PartitionedMessageTopology topology, string baseName)
    {
        if (_externalTopology != null)
        {
            // GH-6480 follow-up. A second UseSharded...() call used to replace the first silently, so every published
            // and re-routed message went to whichever transport was declared last while the earlier slots still
            // listened. It is refused unless the application says the earlier slots are meant to listen only (GH-6499)
            if (!_allowListenOnlySlots)
            {
                var existing = describeSlots(_externalTopology);
                var replacement = describeSlots(topology);
                throw new InvalidOperationException(
                    $"This global partitioned topology already has its slots on {existing}, and a second sharded endpoint call "
                    + $"would replace them with {replacement}. A global partitioned topology publishes and re-routes to exactly one "
                    + "slot set. If this application must also LISTEN on the earlier slots, because other services publish to them "
                    + $"directly, call {nameof(AllowListenOnlySlots)}() on the topology before the second UseSharded...() call: every "
                    + "earlier slot set then listens only, and the last one is the publish and re-route target (GH-6499). "
                    + "To partition on more than one transport with different handlers, declare one GlobalPartitioned() topology "
                    + "per transport and give each one the handler types it runs with HandledBy() (GH-5916).");
            }

            assertCanListenAlongside(topology);

            _listenOnlyTopologies.Add(_externalTopology);
        }

        _externalTopology = topology;

        // GH-3709. A native-ack topology has no companion local topology and no bridge: the slot's own
        // receiver shards by group id so the ack stays tied to the delivery's own channel.
        if (_localTopology == null && !_nativeAcks)
        {
            // Create companion local topology with matching slot count
            var localBaseName = $"global-{baseName}";
            _localTopology = new LocalPartitionedMessageTopology(_options, localBaseName, topology.Slots.Count);
        }

        // Stamp the topology's mode — Durable unless the user opted the slots into
        // BufferedInMemory via Mode() (GH-3882) — on every external endpoint and companion local
        // queue. Runs after the user's configure callback, which is why the opt-out lives on this
        // class rather than on the individual slots: a per-slot Mode set in the callback would be
        // overwritten here.
        applyMode();

        // GH-7059: OnlyOnNodesWith() may have come first
        applyNodeLabels();

        // Tag each external slot endpoint with its companion local queue URI. ListeningAgent wires the
        // GlobalPartitionedReceiverBridge off exactly this property, so leaving it null on a native-ack
        // topology is what keeps the bridge out of the picture -- there is no separate opt-out there.
        // Only tag if slot counts match; mismatches will be caught by AssertValidity().
        //
        // GH-6499. A listen-only slot set was tagged the same way when it was declared, so slot i of every set
        // bridges into companion queue i. Only the publish target's slots are left unmarked as listen-only.
        if (_localTopology != null && topology.Slots.Count == _localTopology.Slots.Count)
        {
            for (var i = 0; i < topology.Slots.Count; i++)
            {
                topology.Slots[i].GlobalPartitionLocalQueueUri = _localTopology.Slots[i].Uri;
            }
        }

        linkListenOnlySlotsToThePublishTarget();
    }

    /// <summary>
    /// GH-6501. Slot i of every listen-only set follows slot i of the publish target: one exclusive-listener agent per
    /// slot index, so the node that owns partition i listens on slot i of every transport. Recomputed on every call,
    /// because each call moves the publish target
    /// </summary>
    private void linkListenOnlySlotsToThePublishTarget()
    {
        foreach (var slot in allExternalSlots())
        {
            slot.PublishTargetSlot = null;
            slot.ListenOnlySlots.Clear();
        }

        var target = _externalTopology!;
        foreach (var listenOnly in _listenOnlyTopologies)
        {
            for (var i = 0; i < listenOnly.Slots.Count; i++)
            {
                var slot = listenOnly.Slots[i];
                slot.PublishTargetSlot = target.Slots[i];
                target.Slots[i].ListenOnlySlots.Add(slot);
            }
        }
    }

    private void assertCanListenAlongside(PartitionedMessageTopology topology)
    {
        // GH-6499. Slot i of every set is partition i, so a group has to hash to the same index on each of them
        var publishTarget = _externalTopology!;
        if (topology.Slots.Count != publishTarget.Slots.Count)
        {
            throw new InvalidOperationException(
                $"Every slot set of a global partitioned topology must have the same number of slots, because slot i of each one "
                + $"runs in partition i. {describeSlots(publishTarget)} has {publishTarget.Slots.Count} slots, but "
                + $"{describeSlots(topology)} has {topology.Slots.Count}. Give every UseSharded...() call on this topology the same "
                + "number of slots.");
        }

        var declared = allExternalSlots().Select(x => x.Uri).ToHashSet();
        var repeated = topology.Slots.FirstOrDefault(x => declared.Contains(x.Uri));
        if (repeated != null)
        {
            throw new InvalidOperationException(
                $"The slot endpoint {repeated.Uri} is already one of this global partitioned topology's slots. Each UseSharded...() "
                + "call on one topology must declare a different slot set.");
        }
    }

    /// <summary>
    /// The slots of the publish target and of every listen-only slot set
    /// </summary>
    private IEnumerable<Endpoint> allExternalSlots()
    {
        foreach (var listenOnly in _listenOnlyTopologies)
        {
            foreach (var slot in listenOnly.Slots) yield return slot;
        }

        if (_externalTopology != null)
        {
            foreach (var slot in _externalTopology.Slots) yield return slot;
        }
    }

    private string describeSlots(PartitionedMessageTopology topology)
    {
        var scheme = topology.Slots.FirstOrDefault()?.Uri.Scheme ?? topology.Uri.Scheme;
        var transport = _options.Transports.ForScheme(scheme)?.Name ?? scheme;
        return $"the {transport} transport ({topology.Uri})";
    }

    /// <summary>
    ///     Create a publishing rule for a single message type
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void Message<T>()
    {
        Message(typeof(T));
    }

    /// <summary>
    ///     Create a publishing rule for a single message type
    /// </summary>
    /// <param name="type"></param>
    public void Message(Type type)
    {
        _subscriptions.Add(Subscription.ForType(type));

        // Exclusions win regardless of declaration order, so don't seed the name cache that
        // MatchesByMessageTypeName reads (the pre-deserialization path) for an excluded type.
        // Except() performs the mirror-image removal for the other ordering.
        if (!_exclusions.Any(x => x.IsAssignableFrom(type)))
        {
            _messageTypeNames.Add(type.ToMessageTypeName());
        }
    }

    /// <summary>
    ///     Publish all messages implementing a marker interface or inheriting from a common
    ///     base class
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void MessagesImplementing<T>()
    {
        _subscriptions.Add(new Subscription { BaseType = typeof(T), Scope = RoutingScope.Implements });
    }

    internal List<IGroupingRule> GroupingRules { get; } = new();

    private readonly List<Type> _handlerTypes = new();

    /// <summary>
    ///     Declare that this topology runs the handlers in <typeparamref name="THandler"/>. This only matters for a
    ///     message type that more than one partitioned topology publishes, as in a modular monolith where each
    ///     module has its own global topology: each of its handler types runs only on the topology that declares it.
    ///     A message type published through just one topology runs all of its handlers there, declared or not.
    /// </summary>
    /// <typeparam name="THandler">The handler type</typeparam>
    public void HandledBy<THandler>()
    {
        HandledBy(typeof(THandler));
    }

    /// <summary>
    ///     Declare that this topology runs the handlers in these handler types. See <see cref="HandledBy{THandler}"/>
    /// </summary>
    public void HandledBy(params Type[] handlerTypes)
    {
        ArgumentNullException.ThrowIfNull(handlerTypes);
        foreach (var handlerType in handlerTypes)
        {
            ArgumentNullException.ThrowIfNull(handlerType);
            if (!_handlerTypes.Contains(handlerType)) _handlerTypes.Add(handlerType);
        }
    }

    string IPartitionedTopology.Name => _externalTopology?.Uri.ToString() ?? "a global partitioned topology";
    bool IPartitionedTopology.ListensLocally => true;
    IReadOnlyList<Type> IPartitionedTopology.HandlerTypes => _handlerTypes;
    bool IPartitionedTopology.Matches(Type messageType) => Matches(messageType);

    bool IPartitionedTopology.ExecutesAt(Endpoint endpoint)
    {
        if (_localTopology != null && _localTopology.Slots.Contains(endpoint)) return true;

        // An external slot normally bridges into its companion queue, but under native acks (GH-3709), or when the
        // "external" topology is itself made of local queues, the slot runs the message right there. GH-6499: that is
        // as true of a listen-only slot set as of the publish target's
        return allExternalSlots().Contains(endpoint);
    }

    bool IPartitionedTopology.TryMatch(Type messageType, IWolverineRuntime runtime, out IMessageRoute? route) =>
        TryMatch(messageType, runtime, out route);

    /// <summary>
    ///     Use the Envelope.TenantId as the GroupId of the message types published through this topology.
    ///     Unlike <see cref="MessagePartitioningRules.ByTenantId" />, this reaches no other message type.
    ///     A topology's own rules are consulted before the application-wide rules, and the application-wide
    ///     rules still apply to any of its messages that none of them match.
    /// </summary>
    public void GroupByTenantId()
    {
        GroupBy(new TenantGroupingRule());
    }

    /// <summary>
    ///     Determine the GroupId of the messages published through this topology that can be cast to
    ///     "T". This rule is consulted before the application-wide rules, which still apply to any of this
    ///     topology's messages it does not match.
    /// </summary>
    public void GroupBy<T>(Func<T, string> strategy)
    {
        GroupBy(new MessageGrouping<T>(strategy));
    }

    /// <summary>
    ///     Determine the GroupId of the messages published through this topology with a custom rule.
    ///     Rules on one topology are evaluated in the order they are declared, ahead of the application-wide
    ///     rules, which still apply to any of this topology's messages none of them match.
    /// </summary>
    public void GroupBy(IGroupingRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        GroupingRules.Add(rule);
        _options.MessagePartitioning.TopologyGroupingChanged();
    }

    /// <summary>
    ///     Create a publishing rule for all message types from within the
    ///     specified namespace
    /// </summary>
    /// <param name="namespace"></param>
    public void MessagesFromNamespace(string @namespace)
    {
        _subscriptions.Add(new Subscription
        {
            Match = @namespace,
            Scope = RoutingScope.Namespace
        });
    }

    /// <summary>
    ///     Create a publishing rule for all message types from within the
    ///     namespace holding the marker type "T"
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void MessagesFromNamespaceContaining<T>()
    {
        MessagesFromNamespace(typeof(T).Namespace!);
    }

    /// <summary>
    ///     Create a publishing rule for all messages from the given assembly
    /// </summary>
    /// <param name="assembly"></param>
    public void MessagesFromAssembly(Assembly assembly)
    {
        _subscriptions.Add(new Subscription(assembly));
    }

    /// <summary>
    ///     Create a publishing rule for all messages from the given assembly that contains the type T
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void MessagesFromAssemblyContaining<T>()
    {
        MessagesFromAssembly(typeof(T).Assembly);
    }

    public void AssertValidity()
    {
        if (!_subscriptions.Any())
        {
            throw new InvalidOperationException(
                "At least one message type matching policy is required for global partitioning");
        }

        if (_externalTopology == null)
        {
            throw new InvalidOperationException(
                "An external transport topology must be configured for global partitioning");
        }

        // GH-3709. A native-ack topology deliberately has no local topology, so the two rules below --
        // both of which exist to keep the companion queues lined up with the bridge -- do not apply.
        // The subscription and external-topology rules above still do.
        if (_nativeAcks)
        {
            return;
        }

        if (_localTopology == null)
        {
            throw new InvalidOperationException(
                "A local queue topology must be configured for global partitioning");
        }

        if (_externalTopology.Slots.Count != _localTopology.Slots.Count)
        {
            throw new InvalidOperationException(
                $"The external topology has {_externalTopology.Slots.Count} slots but the local topology has {_localTopology.Slots.Count} slots. These must match for global partitioning.");
        }

        // GH-6499. SetExternalTopology already refuses a listen-only set whose count differs from the publish target's,
        // so this is only reachable if LocalQueues() changed the companion topology afterward
        foreach (var listenOnly in _listenOnlyTopologies)
        {
            if (listenOnly.Slots.Count != _localTopology.Slots.Count)
            {
                throw new InvalidOperationException(
                    $"The listen-only slot set {listenOnly.Uri} has {listenOnly.Slots.Count} slots but the local topology has {_localTopology.Slots.Count} slots. These must match for global partitioning.");
            }
        }
    }

    /// <summary>
    /// Exclude a message type — or everything assignable to <typeparamref name="T"/>, so an
    /// interface or base class excludes its whole family — from this topology, even when a
    /// broader rule such as <see cref="MessagesImplementing{T}"/> would otherwise match it.
    /// Exclusions always win.
    /// </summary>
    /// <remarks>
    /// <para>The case this exists for: a message type that legitimately belongs to the topology on
    /// the way IN, but that the receiving application also re-publishes on its way somewhere else.
    /// Because both sides configure their own topology, excluding it on the <em>receiving</em> side
    /// keeps inbound partitioning intact while stopping that application's own re-publish from
    /// re-entering the topology and coming straight back to the handler that published it — an
    /// infinite loop that is invisible in configuration and shows up only as amplified load.</para>
    ///
    /// <para>Excluding a type does not stop this application <em>listening</em> for it on the
    /// topology's slots: the companion-queue bridge is wired per endpoint, not per message type. It
    /// only removes the type from this topology's publishing rules.</para>
    /// </remarks>
    public void Except<T>()
    {
        Except(typeof(T));
    }

    /// <summary>
    /// Exclude a message type — or everything assignable to <paramref name="type"/> — from this
    /// topology. See <see cref="Except{T}"/>.
    /// </summary>
    public void Except(Type type)
    {
        if (type == null) throw new ArgumentNullException(nameof(type));

        _exclusions.Add(type);
        _messageTypeNames.Remove(type.ToMessageTypeName());
    }

    internal bool Matches(Type messageType)
    {
        // Exclusions are checked first and win outright, so an Except<T>() cannot be defeated by
        // the order in which rules were declared.
        if (_exclusions.Any(x => x.IsAssignableFrom(messageType)))
        {
            return false;
        }

        return _subscriptions.Any(x => x.Matches(messageType));
    }

    /// <summary>
    /// Check if a message type name (from envelope metadata) matches this topology's subscriptions.
    /// This is used by the interceptor when the message hasn't been deserialized yet (e.g. Kafka).
    /// </summary>
    internal bool MatchesByMessageTypeName(string? messageTypeName)
    {
        return messageTypeName != null && _messageTypeNames.Contains(messageTypeName);
    }

    /// <summary>
    /// Pre-compute message type names for subscription scopes that can't be resolved from
    /// a string alone (e.g. MessagesImplementing, namespace, assembly).
    /// Called during startup with the set of known handler message types.
    /// </summary>
    internal void ResolveMessageTypeNames(IEnumerable<Type> knownMessageTypes)
    {
        foreach (var type in knownMessageTypes)
        {
            if (Matches(type))
            {
                _messageTypeNames.Add(type.ToMessageTypeName());
            }
        }
    }

    internal bool TryMatch(Type messageType, IWolverineRuntime runtime, out IMessageRoute? route)
    {
        route = default;

        if (!Matches(messageType))
        {
            return false;
        }

        if (_externalTopology == null)
        {
            return false;
        }

        // A native-ack topology has no local slots at all; every other topology needs them for the
        // local shortcut and is not routable until they exist.
        if (_localTopology == null && !_nativeAcks)
        {
            return false;
        }

        var externalRoutes = _externalTopology.Slots
            .Select(x => (IMessageRoute)MessageRoute.For(messageType, x, runtime))
            .ToArray();

        var localRoutes = _localTopology?.Slots
            .Select(x => (IMessageRoute)MessageRoute.For(messageType, x, runtime))
            .ToArray() ?? [];

        var externalEndpoints = _externalTopology.Slots.ToArray();

        route = new GlobalPartitionedRoute(
            _externalTopology.Uri,
            runtime.Options.MessagePartitioning,
            externalRoutes,
            localRoutes,
            externalEndpoints,
            _nativeAcks);

        return true;
    }
}
