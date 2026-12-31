using ImTools;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;

namespace Wolverine.Configuration;

public interface IEndpointCollection : IAsyncDisposable
{
    ISendingAgent CreateSendingAgent(Uri? replyUri, ISender sender, Endpoint endpoint);
    IEnumerable<IListeningAgent> ActiveListeners();
    ISendingAgent GetOrBuildSendingAgent(Uri address, Action<Endpoint>? configureNewEndpoint = null);
    Endpoint? EndpointFor(Uri uri);

    /// <summary>
    /// The external slot endpoint whose global-partition companion local queue is this address, or null when
    /// the address is not a companion queue. See the implementation for why ownership cannot be asked of the
    /// local address itself.
    /// </summary>
    Uri? GlobalPartitionSlotFor(Uri localQueueUri);

    /// <summary>
    /// True when this address is itself a global partition's external slot endpoint -- the address a
    /// scheduled message to a global partition parks at (GH-4673). See the implementation for why that is
    /// not the same question as <see cref="GlobalPartitionSlotFor"/>.
    /// </summary>
    bool IsGlobalPartitionSlot(Uri address);

    ISendingAgent AgentForLocalQueue(string queueName);
    Endpoint? EndpointByName(string endpointName);
    IListeningAgent? FindListeningAgent(Uri uri);
    IListeningAgent? FindListeningAgent(string endpointName);
    Task StartListenersAsync();
    LocalQueue? LocalQueueForMessageType(Type messageType);
    IEnumerable<ISendingAgent> ActiveSendingAgents();
    ISendingAgent? AgentForLocalQueue(Uri uri);

    /// <summary>
    /// Collect a point-in-time health snapshot of all active endpoints.
    /// </summary>
    IReadOnlyList<EndpointHealthSnapshot> CollectEndpointHealth();

    /// <summary>
    /// Endpoints where the message listener should only be active on a single endpoint
    /// </summary>
    /// <returns></returns>
    IReadOnlyList<Endpoint> ExclusiveListeners();
    
    /// <summary>
    /// Endpoints where the message listener should only be active on the leader node
    /// </summary>
    /// <returns></returns>
    IReadOnlyList<Endpoint> LeaderPinnedListeners();

    Task StartListenerAsync(Endpoint endpoint, CancellationToken cancellationToken);
    Task StopListenerAsync(Endpoint endpoint, CancellationToken cancellationToken);

    IListenerCircuit? FindListenerCircuit(Uri address);

    /// <summary>
    /// Is the listening endpoint at this address scoped to a single node in the cluster -- i.e.
    /// <see cref="ListenerScope.Exclusive"/> or <see cref="ListenerScope.PinnedToLeader"/> rather than
    /// <see cref="ListenerScope.CompetingConsumers"/>? Inbox recovery for these endpoints is owned by the
    /// node hosting the listener itself, *not* by the database's durability agent. See GH-3590.
    /// </summary>
    bool IsSingleNodeListener(Uri address)
    {
        return EndpointFor(address) is { IsSingleNodeListener: true };
    }

}

public static class EndpointCollectionRecoveryExtensions
{
    /// <summary>
    /// Does the node hosting this address's listener own its inbox recovery, rather than the per-database
    /// durability agent? Every durability agent has to ask this before it recovers dormant inbox rows, because
    /// the agent is assigned per *database* and routinely runs on a node that may not execute this address.
    ///
    /// <para>Two kinds of address answer yes. A single node listener (GH-3590) is the obvious one. The other is
    /// a global partition's companion local queue: that address is live on every node --
    /// <c>LocalQueue.IsSingleNodeListener</c> is deliberately false (GH-3856) -- but only the node owning the
    /// slot may execute from it, so the agent recovering it means the message runs beside the owner under the
    /// same group id, which is the one thing global partitioning exists to prevent. See GH-4776; the slot's own
    /// <see cref="ListenerScope.Exclusive"/> listener drives recovery for the companion queue instead.</para>
    /// </summary>
    /// <remarks>
    /// Deliberately an extension method rather than a default interface member, and that is load-bearing rather
    /// than stylistic. A default member is intercepted by a mocking proxy like any other interface call, so a
    /// <c>Substitute.For&lt;IEndpointCollection&gt;()</c> would answer <c>false</c> without ever running this body
    /// -- silently un-skipping every single node listener in any test that stubs <c>IsSingleNodeListener</c>, which
    /// is exactly how the GH-3590 suite is written. A static method cannot be intercepted, so a substitute runs
    /// this logic for real and the stubbed members underneath it still answer.
    /// </remarks>
    public static bool ListenerOwnsItsInboxRecovery(this IEndpointCollection endpoints, Uri address)
    {
        return endpoints.IsSingleNodeListener(address) || endpoints.GlobalPartitionSlotFor(address) != null;
    }
}

public class EndpointCollection : IEndpointCollection
{
    private readonly object _channelLock = new();
    private readonly object _listenerLock = new();

    // GH-4646: this was a plain Dictionary. StartAgents.StartBatchAsync fans agent starts out across
    // up to Durability.MaxAgentStartParallelism threads (10 by default), so a failover that hands this
    // node several exclusive listener agents at once had that many threads writing the dictionary while
    // GlobalPartitionedRoute read it on every send. A read that caught a resize corrupted the instance
    // for good: every later lookup threw "Operations that change non-concurrent collections must have
    // exclusive access", and the node never routed again until it was replaced. ImHashMap gives the
    // send path a lock-free read; writers swap the map under _listenerLock so no start is lost.
    private ImHashMap<Uri, ListeningAgent> _listeners = ImHashMap<Uri, ListeningAgent>.Empty;
    private readonly WolverineOptions _options;
    private readonly WolverineRuntime _runtime;

    private ImHashMap<string, ISendingAgent> _localSenders = ImHashMap<string, ISendingAgent>.Empty;

    private ImHashMap<Uri, ISendingAgent> _senders = ImHashMap<Uri, ISendingAgent>.Empty!;

    internal EndpointCollection(WolverineRuntime runtime)
    {
        _runtime = runtime;
        _options = runtime.Options;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var kv in _senders.Enumerate())
        {
            var sender = kv.Value;
            if (sender is IAsyncDisposable ad)
            {
                try
                {
                    await ad.DisposeAsync();
                }
                catch (Exception)
                {
                    // Don't want this being thrown
                }
            }
            else if (sender is IDisposable d)
            {
                d.Dispose();
            }
        }

        foreach (var kv in _listeners.Enumerate()) await kv.Value.DisposeAsync();
    }

    public IEnumerable<ISendingAgent> ActiveSendingAgents()
    {
        return _senders.Enumerate().Select(x => x.Value);
    }

    public ISendingAgent CreateSendingAgent(Uri? replyUri, ISender sender, Endpoint endpoint)
    {
        try
        {
            endpoint.Compile(_runtime);
            var agent = buildSendingAgent(sender, endpoint);
            endpoint.Agent = agent;

            agent.ReplyUri = replyUri;

            endpoint.Agent = agent;

            if (sender is ISenderRequiresCallback senderRequiringCallback)
            {
                // GH-4073. This used to be a single `&&` with the agent test, so an agent that could not carry the
                // callback simply fell through and the sender was left unregistered. That is not a benign no-op:
                // BatchedSender -- the only ISenderRequiresCallback in the codebase -- throws "This sender has not
                // been registered." from inside its own block on the FIRST outgoing batch, on a worker thread the
                // caller never observes. The send just never happens, and the symptom that surfaces is a test or a
                // subscriber timing out, far away from the endpoint that was actually misconfigured.
                //
                // The pairing rule is total: ISenderCallback is implemented only by SendingAgent, the base of the
                // buffered and durable agents. So a callback-requiring sender is compatible with exactly the
                // BufferedInMemory and Durable modes, and a transport that builds one for an Inline or NativeAck
                // endpoint has a bug in its CreateSender gate. Fail the bootstrap loudly and name the fix.
                if (agent is not ISenderCallback callbackAgent)
                {
                    throw new InvalidOperationException(
                        $"Endpoint {endpoint.Uri} is in EndpointMode.{endpoint.Mode}, which sends through {agent.GetType().Name}, " +
                        $"but its transport built a {sender.GetType().Name} that requires an {nameof(ISenderCallback)} to deliver anything. " +
                        $"The transport's CreateSender is most likely gating its inline sender on 'Mode == EndpointMode.Inline'; " +
                        $"it should gate on the {nameof(Endpoint)}.{nameof(Endpoint.SendsInline)} predicate instead, which also covers " +
                        $"EndpointMode.{nameof(EndpointMode.NativeAck)}.");
                }

                senderRequiringCallback.RegisterCallback(callbackAgent);
            }

            return agent;
        }
        catch (Exception e)
        {
            throw new TransportEndpointException(sender.Destination,
                "Could not build sending sendingAgent. See inner exception.", e);
        }
    }

    public IEnumerable<IListeningAgent> ActiveListeners()
    {
        return _listeners.Enumerate().Select(x => x.Value);
    }

    public IReadOnlyList<EndpointHealthSnapshot> CollectEndpointHealth()
    {
        var snapshots = new List<EndpointHealthSnapshot>();

        foreach (var listener in ActiveListeners())
        {
            var loopHealth = receiveLoopHealthOf(listener);
            snapshots.Add(new EndpointHealthSnapshot(
                Uri: listener.Uri,
                EndpointName: listener.Endpoint.EndpointName,
                Direction: EndpointDirection.Listening,
                Status: listener.Status.ToString(),
                QueueCount: listener.QueueCount,
                LastQueueActivityAt: listener.LastQueueActivityAt,
                LastMessageSentAt: null,
                SenderLatched: false,
                // GH-4199: only report the buffering ceiling where it is actually enforced. Inline, and NativeAck
                // on a broker with a limit of its own, build no BackPressureAgent, so filling this in there hands
                // an operator headroom that does not exist -- invisible until GH-4186 made QueueCount real for those two modes.
                BufferLimit: listener.Endpoint.ShouldEnforceBackPressure()
                    ? listener.Endpoint.BufferingLimits?.Maximum
                    : null,
                ConnectionState: connectionStateOf(listener),
                ReceiveLoopStatus: loopHealth?.ReceiveLoopStatus ?? ReceiveLoopStatus.Unknown,
                LastReceiveLoopActivityAt: loopHealth?.LastReceiveLoopActivityAt,
                InFlightLimit: listener.Endpoint.InFlightLimit,
                LaneCount: listener.LaneDepth?.LaneCount,
                BusiestLaneCount: listener.LaneDepth?.BusiestLaneCount,
                ExemptLaneCount: listener.LaneDepth?.ExemptLaneCount));
        }

        foreach (var sender in _senders.Enumerate().Select(x => x.Value))
        {
            snapshots.Add(new EndpointHealthSnapshot(
                Uri: sender.Destination,
                EndpointName: sender.Endpoint?.EndpointName ?? "unknown",
                Direction: EndpointDirection.Sending,
                Status: sender.Latched ? "Latched" : "Active",
                QueueCount: 0,
                LastQueueActivityAt: null,
                LastMessageSentAt: sender.LastMessageSentAt,
                SenderLatched: sender.Latched,
                BufferLimit: null,
                ConnectionState: connectionStateOf(sender)));
        }

        return snapshots;
    }

    // Resolve the background receive-loop health for a listener. The agent itself may report it, otherwise reach
    // through to the IListener it owns. Listeners with no managed loop (push transports, local queues) report null.
    private static IReportReceiveLoopHealth? receiveLoopHealthOf(IListeningAgent agent)
    {
        if (agent is IReportReceiveLoopHealth reporter)
        {
            return reporter;
        }

        if (agent is ListeningAgent { Listener: IReportReceiveLoopHealth listenerReporter })
        {
            return listenerReporter;
        }

        return null;
    }

    // Resolve the underlying transport channel/connection state for a listener. The agent itself may report it
    // (IReportConnectionState), otherwise reach through to the IListener it owns. Transports without a connection
    // notion fall through to Unknown.
    private static TransportConnectionState connectionStateOf(IListeningAgent agent)
    {
        if (agent is IReportConnectionState reporter)
        {
            return reporter.ConnectionState;
        }

        if (agent is ListeningAgent { Listener: IReportConnectionState listenerReporter })
        {
            return listenerReporter.ConnectionState;
        }

        return TransportConnectionState.Unknown;
    }

    // Resolve the underlying transport channel/connection state for a sending agent. The agent itself may report it,
    // otherwise reach through to the ISender it wraps (SendingAgent / InlineSendingAgent both expose Sender).
    private static TransportConnectionState connectionStateOf(ISendingAgent agent)
    {
        if (agent is IReportConnectionState reporter)
        {
            return reporter.ConnectionState;
        }

        var sender = agent switch
        {
            SendingAgent sa => sa.Sender,
            InlineSendingAgent ia => ia.Sender,
            _ => null
        };

        return sender is IReportConnectionState senderReporter
            ? senderReporter.ConnectionState
            : TransportConnectionState.Unknown;
    }

    public ISendingAgent GetOrBuildSendingAgent(Uri address, Action<Endpoint>? configureNewEndpoint = null)
    {
        if (address == null)
        {
            throw new ArgumentNullException(nameof(address));
        }

        if (_senders.TryFind(address, out var agent))
        {
            return agent;
        }

        lock (_channelLock)
        {
            if (_senders.TryFind(address, out agent))
            {
                return agent;
            }

            agent = buildSendingAgent(address, configureNewEndpoint);
            _senders = _senders.AddOrUpdate(address, agent);

            if (agent is DurableLocalQueue || agent is BufferedLocalQueue)
            {
                _localSenders = _localSenders.AddOrUpdate(LocalTransport.QueueName(address), agent);
            }

            _runtime.Observer.EndpointAdded(agent.Endpoint);

            return agent;
        }
    }

    public Endpoint? EndpointFor(Uri uri)
    {
        var endpoint = _options.Transports.SelectMany(x => x.Endpoints()).FirstOrDefault(x => x.Uri == uri);
        endpoint?.Compile(_runtime);

        return endpoint;
    }

    public ISendingAgent AgentForLocalQueue(string queueName)
    {
        if (_localSenders.TryFind(queueName, out var agent))
        {
            return agent;
        }

        // GH-6528. No write to _localSenders here: GetOrBuildSendingAgent() already registers a durable or buffered
        // local queue under _channelLock, and an unlocked read-then-write from here could overwrite a queue that
        // another thread had just registered, so DrainAsync() and LatchAllReceivers() would skip it at shutdown
        return GetOrBuildSendingAgent($"local://{queueName}".ToUri());
    }

    public ISendingAgent? AgentForLocalQueue(Uri uri)
    {
        if (_senders.TryFind(uri, out var agent))
        {
            return agent;
        }

        var queueName = LocalTransport.QueueName(uri);
        return AgentForLocalQueue(queueName);
    }

    public IReadOnlyList<Endpoint> ExclusiveListeners()
    {
        var allEndpoints = _options
            .Transports
            .AllEndpoints().ToArray();

        foreach (var endpoint in allEndpoints)
        {
            endpoint.Compile(_runtime);
        }

        return allEndpoints
            .Where(x => x is { IsListener: true, ListenerScope: ListenerScope.Exclusive } and not LocalQueue)
            // GH-6501. A listen-only global partition slot has no agent of its own: it follows the publish target's
            // slot with the same index, whose agent starts and stops it on the same node
            .Where(x => !x.IsListenOnlyGlobalPartitionSlot)
            .ToList();
    }

    public IReadOnlyList<Endpoint> LeaderPinnedListeners()
    {
        var allEndpoints = _options
            .Transports
            .AllEndpoints().ToArray();

        foreach (var endpoint in allEndpoints)
        {
            endpoint.Compile(_runtime);
        }

        return allEndpoints
            .Where(x => x is { IsListener: true, ListenerScope: ListenerScope.PinnedToLeader })
            .ToList();
    }

    public Endpoint? EndpointByName(string endpointName)
    {
        return _options.Transports.AllEndpoints().FirstOrDefault(x => x.EndpointName == endpointName);
    }

    public IListeningAgent? FindListeningAgent(Uri uri)
    {
        return _listeners.TryFind(uri, out var agent) ? agent : null;
    }

    /// <summary>
    /// GH-7102. The agent that owns the listener a delivery came in through, by that listener's own address. A listener for
    /// one tenant's database or broker reports an address of its own, which is not the one its agent is registered under.
    /// </summary>
    internal IListeningAgent? FindListeningAgentForDelivery(Uri listenerAddress)
    {
        var agent = FindListeningAgent(listenerAddress);
        if (agent != null) return agent;

        var registered = resolveListenerAddress(listenerAddress);
        return registered == null ? null : FindListeningAgent(registered);
    }

    public IListeningAgent? FindListeningAgent(string endpointName)
    {
        return ActiveListeners().FirstOrDefault(x => x.Endpoint.EndpointName.EqualsIgnoreCase(endpointName));
    }

    public async Task StartListenersAsync()
    {
        if (!_options.DisableAllExternalListeners)
        {
            foreach (var endpoint in endpointsThisNodeListensTo())
            {
                await StartListenerAsync(endpoint, _runtime.Cancellation);
            }
        }

        // GH-6931. From here on the endpoint set is settled (conventional discovery has run and every listener
        // was compiled), so IsListenedToByThisNode may cache what it works out
        _listenersHaveStarted = true;
    }

    /// <summary>
    ///     The external endpoints this node starts a listener for at startup. Shared by <see cref="StartListenersAsync" />
    ///     and <see cref="IsListenedToByThisNode" />, so the two can never disagree about which endpoints those are.
    /// </summary>
    private IEnumerable<Endpoint> endpointsThisNodeListensTo()
    {
        var listeningEndpoints = _options.Transports.SelectMany(x => x.Endpoints())
            .Where(x => x is not LocalQueue)
            .Where(x => x.ShouldAutoStartAsListener(_options.Durability));

        // GH-4569: a warm-up node listens for agent commands and their replies, and for nothing else. That is
        // the control endpoint and the reply endpoint of the transport that owns it -- not every System-role
        // endpoint, because a System endpoint can still carry application traffic (the Azure Service Bus
        // retry queue redelivers application messages), and the reply endpoints of some transports are not
        // marked System at all.
        if (_options.Durability.NodeRole == NodeRole.Warmup)
        {
            var controlEndpoints = WarmupControlEndpoints(_options);
            listeningEndpoints = listeningEndpoints.Where(controlEndpoints.Contains);
        }
        // GH-5601: a node without the Messaging workload consumes no application queues. It still takes agent
        // commands, and it still gets the replies to requests its HTTP endpoints make, from any transport.
        else if (_options.Durability.Mode == DurabilityMode.Balanced && !_options.Durability.Runs(NodeWorkloads.Messaging))
        {
            var controlEndpoints = ControlAndReplyEndpoints(_options);
            listeningEndpoints = listeningEndpoints.Where(controlEndpoints.Contains);
        }

        return listeningEndpoints;
    }

    private bool _listenersHaveStarted;
    private ImHashMap<Uri, bool> _listenedToByThisNode = ImHashMap<Uri, bool>.Empty;

    /// <summary>
    ///     GH-6931. Is <paramref name="address" /> an external endpoint that this node listens to, whether or not its
    ///     listener is running at this moment? True for the endpoints <see cref="StartListenersAsync" /> starts: every
    ///     listener in Solo mode, the competing consumers in Balanced mode, and only the control and reply endpoints
    ///     on a warm-up node or one without the Messaging workload. False for local queues, for a single node listener
    ///     in Balanced mode (another node may be the one running it), for an address that is only sent to, and for
    ///     every address when this process starts no external listeners at all (stubbed transports,
    ///     <see cref="WolverineOptions.DisableAllExternalListeners" />).
    /// </summary>
    /// <remarks>
    ///     The scheduled poller asks this once per destination without a listener circuit on every pass, so the answer
    ///     is cached the way <see cref="IsSingleNodeListener" /> is. Only once the listeners have started, though:
    ///     before then a conventionally discovered listener may not exist yet, and a Solo node's tenant databases poll
    ///     in exactly that window. Before startup it is computed on each call and nothing is compiled, because compiling
    ///     an endpoint before its transport has initialized fixes its policies too early (GH-2588).
    /// </remarks>
    internal bool IsListenedToByThisNode(Uri address)
    {
        if (_listenedToByThisNode.TryFind(address, out var listens))
        {
            return listens;
        }

        var settled = _listenersHaveStarted;
        listens = computeIsListenedToByThisNode(address, settled);

        if (settled)
        {
            _listenedToByThisNode = _listenedToByThisNode.AddOrUpdate(address, listens);
        }

        return listens;
    }

    private bool computeIsListenedToByThisNode(Uri address, bool settled)
    {
        if (address.Scheme == TransportConstants.Local) return false;
        if (_options.DisableAllExternalListeners || _options.ExternalTransportsAreStubbed) return false;

        var listening = endpointsThisNodeListensTo().Select(x => x.Uri).ToArray();
        if (listening.Contains(address)) return true;

        // GH-4296. A database transport multi-tenanted by database stamps inbox rows with a per-database address
        // that no endpoint is registered under. Only asked once the transports are up: the translation is cached,
        // and a transport that has not initialized may not be able to answer it yet
        if (!settled) return false;

        var logicalAddress = resolveListenerAddress(address);
        return logicalAddress != null && listening.Contains(logicalAddress);
    }

    /// <summary>
    ///     GH-4569: the only endpoints a <see cref="NodeRole.Warmup" /> node listens to -- the node's control
    ///     endpoint, and the reply endpoint of the transport that owns it, where the answers to the agent
    ///     commands this node sends arrive.
    /// </summary>
    internal static IReadOnlyList<Endpoint> WarmupControlEndpoints(WolverineOptions options)
    {
        var control = options.Transports.NodeControlEndpoint;
        if (control == null) return [];

        var endpoints = new List<Endpoint> { control };

        var reply = options.Transports
            .FirstOrDefault(t => t.Endpoints().Contains(control))?
            .ReplyEndpoint();

        if (reply != null && !endpoints.Contains(reply))
        {
            endpoints.Add(reply);
        }

        return endpoints;
    }

    /// <summary>
    ///     GH-5601: the only endpoints a node without the <see cref="NodeWorkloads.Messaging" /> workload listens to --
    ///     what a warm-up node listens to (the control endpoint and its transport's reply endpoint), plus every other
    ///     transport's dedicated reply endpoint, so request/reply from an HTTP endpoint works over any broker.
    /// </summary>
    /// <remarks>
    ///     "Dedicated" is the point: a transport with no response queue of its own falls back to one of its
    ///     application listeners as its reply endpoint, and listening to that would consume application messages.
    ///     Only an endpoint marked as used for replies counts -- the response queues and subjects the brokers
    ///     create (not all of them are System endpoints: NATS's is not), or a listener the application itself
    ///     marked with <c>UseForReplies()</c>.
    /// </remarks>
    internal static IReadOnlyList<Endpoint> ControlAndReplyEndpoints(WolverineOptions options)
    {
        var endpoints = WarmupControlEndpoints(options).ToList();

        foreach (var transport in options.Transports)
        {
            if (transport.ReplyEndpoint() is { IsUsedForReplies: true } reply &&
                !endpoints.Contains(reply))
            {
                endpoints.Add(reply);
            }
        }

        return endpoints;
    }

    public async Task StopListenerAsync(Endpoint endpoint, CancellationToken cancellationToken)
    {
        if (_listeners.TryFind(endpoint.Uri, out var agent))
        {
            await agent.StopAndDrainAsync();
        }
    }

    private ImHashMap<Uri, bool> _singleNodeListeners = ImHashMap<Uri, bool>.Empty;

    public bool IsSingleNodeListener(Uri address)
    {
        // Cached because this is asked on every durability agent recovery pass, once per distinct
        // received_at destination, and EndpointFor() is a linear scan across every transport.
        if (_singleNodeListeners.TryFind(address, out var isSingleNode))
        {
            return isSingleNode;
        }

        // GH-7159. An inbox row of a database queue with a database per tenant carries the address of the listener of its
        // database, which no endpoint is registered under. The queue's own endpoint decides, and an exclusive queue's
        // listener recovers those rows itself (Endpoint.InboxAddressesIn)
        var endpoint = EndpointFor(address);
        if (endpoint == null && resolveListenerAddress(address) is { } logicalAddress)
        {
            endpoint = EndpointFor(logicalAddress);
        }

        // GH-7163. The address of a single node listener that only exists on the node running it, such as the sticky
        // per-database listener of an exclusive PostgreSQL queue
        if (endpoint == null && resolveSingleNodeListenerAddress(address) is { } singleNodeAddress)
        {
            endpoint = EndpointFor(singleNodeAddress);
        }

        isSingleNode = endpoint is { IsSingleNodeListener: true };
        _singleNodeListeners = _singleNodeListeners.AddOrUpdate(address, isSingleNode);

        return isSingleNode;
    }

    // GH-7163. Only asked by IsSingleNodeListener, which caches the answer
    private Uri? resolveSingleNodeListenerAddress(Uri address)
    {
        try
        {
            return _options.Transports.ForScheme(address.Scheme) is IResolveSingleNodeListenerAddress resolver
                ? resolver.TryResolveSingleNodeListenerAddress(address)
                : null;
        }
        catch (Exception e)
        {
            _runtime.Logger.LogDebug(e, "Unable to resolve a single node listener for inbox address {Address}", address);
            return null;
        }
    }

    private ImHashMap<Uri, Uri?> _globalPartitionSlots = ImHashMap<Uri, Uri?>.Empty;

    /// <summary>
    /// GH-4700. The external slot endpoint whose companion local queue is <paramref name="localQueueUri"/>,
    /// or null when that address is not a global partition's companion queue. The forward map is stamped on
    /// the external slot (<see cref="Endpoint.GlobalPartitionLocalQueueUri"/>, set in
    /// GlobalPartitionedMessageTopology), so the reverse lookup is a scan -- cached the way
    /// <see cref="IsSingleNodeListener"/> is, because the scheduled poller asks it once per distinct
    /// destination on every pass.
    ///
    /// Needed because a companion queue address answers "do I have a listener here?" with yes on EVERY node
    /// -- LocalQueue.IsSingleNodeListener is deliberately false (GH-3856) and FindListenerCircuit below
    /// builds a circuit for any local:// scheme. Slot ownership is the only thing that distinguishes the
    /// nodes, and it is a question about the EXTERNAL endpoint.
    /// </summary>
    public Uri? GlobalPartitionSlotFor(Uri localQueueUri)
    {
        if (_globalPartitionSlots.TryFind(localQueueUri, out var slotUri))
        {
            return slotUri;
        }

        // GH-6499. With listen-only slot sets, slot i of several transports bridges into the same companion queue.
        // The publish target's slot answers for it, since that is where this application sends the partition's messages
        slotUri = localQueueUri.Scheme == TransportConstants.Local
            ? _options.Transports.AllEndpoints()
                .Where(x => x.GlobalPartitionLocalQueueUri == localQueueUri)
                .OrderBy(x => x.IsListenOnlyGlobalPartitionSlot ? 1 : 0)
                .FirstOrDefault()?.Uri
            : null;

        _globalPartitionSlots = _globalPartitionSlots.AddOrUpdate(localQueueUri, slotUri);

        return slotUri;
    }

    private ImHashMap<Uri, bool> _isGlobalPartitionSlot = ImHashMap<Uri, bool>.Empty;

    /// <summary>
    /// GH-4822. A scheduled message to a global partition parks in the inbox at the external slot's own
    /// address (GH-4673), and <see cref="GlobalPartitionSlotFor"/> deliberately answers null for that address
    /// -- it is not a companion queue. Ownership still has to be settled for it at promotion time, though: a
    /// node that once owned the slot keeps its stopped listening agent registered, so
    /// <see cref="FindListenerCircuit"/> hands the envelopes to a listener with no receiver. Cached the same way
    /// as the other lookups here, because the scheduled poller asks once per distinct destination per pass.
    /// </summary>
    public bool IsGlobalPartitionSlot(Uri address)
    {
        if (_isGlobalPartitionSlot.TryFind(address, out var isSlot))
        {
            return isSlot;
        }

        isSlot = address.Scheme != TransportConstants.Local
                 && _options.Transports.AllEndpoints()
                     .Any(x => x.Uri == address && x.GlobalPartitionLocalQueueUri != null);

        _isGlobalPartitionSlot = _isGlobalPartitionSlot.AddOrUpdate(address, isSlot);

        return isSlot;
    }

    public IListenerCircuit? FindListenerCircuit(Uri address)
    {
        if (address.Scheme == TransportConstants.Local)
        {
            return (IListenerCircuit)GetOrBuildSendingAgent(address);
        }

        var agent = FindListeningAgent(address);
        if (agent != null)
        {
            return agent;
        }

        // GH-4296. The address on an inbox row is whatever listener stamped it, and that is not always an
        // address anything is registered under. A database transport that is multi-tenanted by database
        // registers ONE listening agent for the logical queue and then receives through a per-database
        // listener that stamps "postgresql://queue/database" -- so every orphaned row from a dead node is
        // addressed to a listener that does not exist by that name, and inbox recovery walked straight past
        // it forever. Ask the transport to translate before giving up.
        var logicalAddress = resolveListenerAddress(address);
        if (logicalAddress != null)
        {
            agent = FindListeningAgent(logicalAddress);
            if (agent != null)
            {
                return agent;
            }
        }

        return FindListeningAgent(TransportConstants.Durable);
    }

    private ImHashMap<Uri, Uri?> _resolvedListenerAddresses = ImHashMap<Uri, Uri?>.Empty;

    // Cached for the same reason IsSingleNodeListener is: this is asked on every durability agent recovery
    // pass, once per distinct received_at value.
    private Uri? resolveListenerAddress(Uri address)
    {
        if (_resolvedListenerAddresses.TryFind(address, out var resolved))
        {
            return resolved;
        }

        try
        {
            resolved = _options.Transports.ForScheme(address.Scheme)?.TryResolveListenerAddress(address);
        }
        catch (Exception e)
        {
            _runtime.Logger.LogDebug(e, "Unable to resolve a listening address for inbox address {Address}",
                address);
            resolved = null;
        }

        _resolvedListenerAddresses = _resolvedListenerAddresses.AddOrUpdate(address, resolved);

        return resolved;
    }

    public async Task StartListenerAsync(Endpoint endpoint, CancellationToken cancellationToken)
    {
        assertExternalListenersAreEnabled(endpoint);

        if (_listeners.TryFind(endpoint.Uri, out var agent))
        {
            if (agent.Status == ListeningStatus.Accepting) return;
            await agent.StartAsync();
            return;
        }

        endpoint.Compile(_runtime);
        await startAndRegisterAsync(new ListeningAgent(endpoint, _runtime));
    }

    public async Task StartListenerAsync(Endpoint endpoint, IListener listener, CancellationToken cancellationToken)
    {
        assertExternalListenersAreEnabled(endpoint);

        if (_listeners.TryFind(endpoint.Uri, out var agent))
        {
            if (agent.Status == ListeningStatus.Accepting) return;
            await agent.StartAsync();
            return;
        }

        endpoint.Compile(_runtime);
        await startAndRegisterAsync(new ListeningAgent(endpoint, _runtime));
    }

    /// <summary>
    ///     GH-6242. <see cref="WolverineOptions.DisableAllExternalListeners" /> used to be read only by
    ///     <see cref="StartListenersAsync" />, at startup. Every listener the cluster starts later as an agent (an
    ///     exclusive or leader-pinned listener, a dynamic listener, a sticky database queue) comes through here
    ///     instead, so a process with the flag set, such as the <c>kafka-replay</c> command beside a running Balanced
    ///     application, started them anyway and handled the application's live messages. Refused rather than skipped:
    ///     an agent that "started" without its listener would tell the leader the listener runs here while nothing
    ///     consumes it anywhere.
    /// </summary>
    private void assertExternalListenersAreEnabled(Endpoint endpoint)
    {
        if (!_options.DisableAllExternalListeners || endpoint is LocalQueue) return;

        throw new InvalidOperationException(
            $"Cannot start a listener for {endpoint.Uri}: this process disables all external listeners " +
            $"({nameof(WolverineOptions)}.{nameof(WolverineOptions.DisableAllExternalListeners)}).");
    }

    // GH-7129. An agent whose start failed is never registered, so nobody else would dispose it. A retry builds a new one
    private async Task startAndRegisterAsync(ListeningAgent agent)
    {
        try
        {
            await agent.StartAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            await agent.DisposeAsync();
            throw;
        }

        await registerListenerAsync(agent);
    }

    // The check-then-start above cannot be held under _listenerLock without serializing every agent
    // start, which is exactly the parallelism GH-3604 added. So the swap happens here instead, and a
    // second start of the SAME endpoint that slipped past the check loses: the registered agent stands
    // and the duplicate is disposed rather than left polling an exclusive queue unreachably.
    private async Task registerListenerAsync(ListeningAgent agent)
    {
        lock (_listenerLock)
        {
            if (!_listeners.TryFind(agent.Uri, out _))
            {
                _listeners = _listeners.AddOrUpdate(agent.Uri, agent);
                return;
            }
        }

        await agent.DisposeAsync();
    }

    public LocalQueue? LocalQueueForMessageType(Type messageType)
    {
        return _runtime.RoutingFor(messageType).Routes.OfType<MessageRoute>().FirstOrDefault(x => x.IsLocal)
            ?.Sender.Endpoint as LocalQueue;
    }

    private ISendingAgent buildSendingAgent(ISender sender, Endpoint endpoint)
    {
        // This is for the stub transport in the Storyteller specs
        if (sender is ISendingAgent a)
        {
            return a;
        }

        // Resolve combined sending failure policies (endpoint-specific takes priority over global)
        var sendingPolicies = resolveSendingFailurePolicies(endpoint);

        switch (endpoint.Mode)
        {
            case EndpointMode.Durable:
                var outbox = _runtime.Stores.HasAnyAncillaryStores()
                    ? new DelegatingMessageOutbox(_runtime.Storage.Outbox, _runtime.Stores)
                    : _runtime.Storage.Outbox;

                return new DurableSendingAgent(sender, _options.Durability,
                    _runtime.LoggerFactory.CreateLogger<DurableSendingAgent>(), _runtime.MessageTrackingFor(endpoint),
                    outbox, endpoint, _runtime, sendingPolicies);

            case EndpointMode.BufferedInMemory:
                return new BufferedSendingAgent(_runtime.LoggerFactory.CreateLogger<BufferedSendingAgent>(),
                    _runtime.MessageTrackingFor(endpoint), sender, _runtime.DurabilitySettings,
                    endpoint, _runtime, sendingPolicies);

            case EndpointMode.Inline:
                return new InlineSendingAgent(_runtime.LoggerFactory.CreateLogger<InlineSendingAgent>(), sender,
                    endpoint, _runtime.MessageTrackingFor(endpoint),
                    _runtime.DurabilitySettings, _runtime, sendingPolicies);

            case EndpointMode.NativeAck:
                // GH-3708 / GH-3709. Mode is a single property governing BOTH directions, so an endpoint that listens
                // with native acks and is also used for replies or sending arrives here.
                //
                // This deliberately maps to the INLINE sending agent rather than the buffered one, reversing the
                // original GH-3708 choice. NativeAck is a listening optimization -- nobody selects it for its sending
                // characteristics -- so the outgoing side should be the safe option rather than the fast one.
                //
                // The concrete failure that forced this: GlobalPartitionedInterceptor.TryReRouteAsync re-publishes a
                // message and then acks the SOURCE delivery. BufferedSendingAgent.storeAndForwardAsync posts to an
                // in-memory Block and returns before the envelope reaches the transport, so the source was being
                // settled while the only copy lived in this process's memory -- a crash in between lost the message
                // outright, with no redelivery because the source was already acked. Under the durable topology that
                // hop was safe because the re-publish hit the outbox first. InlineSendingAgent posts to a RetryBlock
                // that runs the send rather than queueing it, so the ack follows the send.
                //
                // Note this narrows the window rather than eliminating it: Wolverine publishes with RabbitMQ
                // publisher confirms disabled by default, so an inline send awaits the frame being written, not the
                // broker acknowledging it. Enabling confirms on these endpoints is the remaining step.
                return new InlineSendingAgent(_runtime.LoggerFactory.CreateLogger<InlineSendingAgent>(), sender,
                    endpoint, _runtime.MessageTrackingFor(endpoint),
                    _runtime.DurabilitySettings, _runtime, sendingPolicies);
        }

        throw new InvalidOperationException(
            $"Unknown {nameof(EndpointMode)} '{endpoint.Mode}' for the sending endpoint at {endpoint.Uri}");
    }

    private SendingFailurePolicies? resolveSendingFailurePolicies(Endpoint endpoint)
    {
        var globalPolicies = _options.SendingFailure;
        var endpointPolicies = endpoint.SendingFailure;

        if (endpointPolicies != null && globalPolicies.HasAnyRules)
        {
            return endpointPolicies.CombineWith(globalPolicies);
        }

        if (endpointPolicies != null)
        {
            return endpointPolicies;
        }

        if (globalPolicies.HasAnyRules)
        {
            return globalPolicies;
        }

        return null;
    }

    private ISendingAgent buildSendingAgent(Uri uri, Action<Endpoint>? configureNewEndpoint)
    {
        var transport = _options.Transports.ForScheme(uri.Scheme);
        if (transport == null)
        {
            throw new UnknownTransportException(
                $"There is no known transport type that can send to the Destination {uri}");
        }

        var endpoint = transport.GetOrCreateEndpoint(uri);
        configureNewEndpoint?.Invoke(endpoint);

        endpoint.Compile(_runtime);

        endpoint.Runtime ??= _runtime; // This is important for serialization
        return endpoint.StartSending(_runtime, transport.ReplyEndpoint()?.Uri);
    }

    /// <summary>
    /// Immediately latch all receivers to stop picking up new messages from their internal queues.
    /// During normal shutdown this is no longer called globally; instead each ListeningAgent
    /// latches its own receiver after stopping the listener (see StopAndDrainAsync).
    /// Kept to not break public api compatability.
    /// </summary>
    public void LatchAllReceivers()
    {
        foreach (var kv in _listeners.Enumerate())
        {
            kv.Value.LatchReceiver();
        }

        foreach (var queue in _localSenders.Enumerate().Select(x => x.Value).OfType<DurableLocalQueue>())
        {
            queue.LatchReceiver();
        }
    }

    public async Task DrainAsync()
    {
        await Task.WhenAll(ActiveListeners().ToArray().Select(async listener =>
        {
            try
            {
                await listener.StopAndDrainAsync();
            }
            catch (Exception e)
            {
                _runtime.Logger.LogError(e, "Failed to 'drain' outstanding messages in listener {Uri}", listener.Uri);
            }
        }));

        await Task.WhenAll(_localSenders.Enumerate().Select(x => x.Value).OfType<ILocalQueue>().Select(async queue =>
        {
            try
            {
                // GH-5254. BufferedReceiver.DrainAsync() only waits for in-flight messages when the receiver is
                // already latched -- unlatched, it assumes it was called from inside the handler pipeline, where
                // waiting would deadlock. Shutdown never latched a buffered local queue, so StopAsync() returned
                // with a handler still running, and the host then disposed its logging (and the rest of the
                // container) under it. DurableLocalQueue latches its own receiver in DrainAsync().
                if (queue is BufferedLocalQueue buffered)
                {
                    buffered.Latch();
                }

                await queue.DrainAsync();
            }
            catch (Exception e)
            {
                _runtime.Logger.LogError(e, "Failed to 'drain' outstanding messages in local sender {Queue}", queue);
            }
        }));
    }

    /// <summary>
    ///     Wait until the senders without an outbox have sent what they hold in memory, all of them at the same time. A
    ///     durable sender is left out: its messages are in the outbox. So are Wolverine's own control endpoints: a command
    ///     for a node that has gone is no loss, and waiting for that node would only hold up this one
    /// </summary>
    internal async Task DrainSendersAsync(CancellationToken cancellation)
    {
        // GH-7145. The node gives up its outbox rows after this, and then somebody else sends them
        foreach (var durable in _senders.Enumerate().Select(x => x.Value).OfType<DurableSendingAgent>())
        {
            durable.StopScheduledRetries();
        }

        await Task.WhenAll(sendersToDrain().Select(async agent =>
        {
            try
            {
                await ShutdownDrain.DrainAsync(agent, cancellation);
            }
            catch (Exception e)
            {
                _runtime.Logger.LogError(e, "Failed to 'drain' outgoing messages in the sender to {Uri}",
                    (agent as ISendingAgent)?.Destination ?? (object)agent);
            }
        }));
    }

    /// <summary>
    ///     One warning for each sender that still holds messages when nothing will be sent any more
    /// </summary>
    internal void WarnAboutUnsentMessages()
    {
        foreach (var agent in sendersToDrain()) agent.WarnAboutUnsentMessages();
    }

    private IDrainsAtShutdown[] sendersToDrain()
    {
        return _senders.Enumerate().Select(x => x.Value)
            .Where(x => x.Endpoint is not { Role: EndpointRole.System })
            .OfType<IDrainsAtShutdown>()
            // GH-7149. A transport whose client queues messages behind the sending agents' backs
            .Concat(_options.Transports.OfType<IDrainsAtShutdown>()).ToArray();
    }

    internal void StoreSendingAgent(ISendingAgent agent)
    {
        // GH-6528. Under the same lock as GetOrBuildSendingAgent(), so neither write can lose the other's
        lock (_channelLock)
        {
            _senders = _senders.AddOrUpdate(agent.Destination, agent);

            if (agent is DurableLocalQueue || agent is BufferedLocalQueue)
            {
                _localSenders = _localSenders.AddOrUpdate(LocalTransport.QueueName(agent.Destination), agent);
            }
        }
    }

    public bool HasSender(Uri uri)
    {
        return _senders.Contains(uri);
    }

    internal async Task RemoveSendingAgentAsync(Uri destination)
    {
        ISendingAgent? agent = null;
        lock (_channelLock)
        {
            if (!_senders.TryFind(destination, out agent)) return;
            _senders = _senders.Without(destination);
        }

        // Endpoint.Agent is a second, independent handle on the agent we are about to dispose, and
        // DestinationEndpoint and MessageRoute both read it. Leaving it set handed callers a disposed
        // agent long after this collection had forgotten it. See GH-3955.
        if (ReferenceEquals(agent.Endpoint.Agent, agent))
        {
            agent.Endpoint.Agent = null;
        }

        if (agent is IAsyncDisposable ad)
        {
            await ad.DisposeAsync();
        }
    }
}
