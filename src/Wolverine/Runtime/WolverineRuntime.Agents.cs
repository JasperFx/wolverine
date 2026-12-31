using System.Collections.Concurrent;
using ImTools;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Util;

namespace Wolverine.Runtime;

public class UnknownWolverineNodeException : Exception
{
    public UnknownWolverineNodeException(Guid nodeId) : base(
        $"Attempting to make a remote call to an unknown node {nodeId}. This could be from that node having gone offline before the message was processed.")
    {
    }
}

public partial class WolverineRuntime : IAgentRuntime
{
    private bool _agentsAreDisabled;
    private Task? _healthCheckLoop;
    private Task? _heartbeatLoop;

    // GH-3698: executes the commands the health-check/assignment loop produces, on a persistent lane per
    // destination node, so neither a slow node nor a dead one can stop the leader from re-evaluating
    // assignments or hold up the other nodes. See AgentCommandDispatcher.
    private AgentCommandDispatcher? _dispatcher;

    private readonly CancellationTokenSource _agentCancellation;

    // GH-5257. Cancelled first thing in shutdown, before any endpoint drains. See Stopping.
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// GH-5257. Signals that this runtime has started shutting down, long before <see cref="Cancellation"/>
    /// does: shutdown cancels that only after every endpoint has drained, because the handlers it is draining
    /// still need persistence. An inline retry cooldown waits on this instead, so it cannot hold the drain
    /// for the rest of the cooldown.
    /// </summary>
    internal CancellationToken Stopping => _stopping.Token;

    public NodeAgentController? NodeController { get; internal set; }

    /// <summary>
    ///     GH-6255. The application's actor types and slots, or null when actors are not turned on
    /// </summary>
    internal Wolverine.Actors.IActorsRuntime? Actors { get; private set; }

    public Task StartLocallyAsync(Uri agentUri)
    {
        if (Cancellation.IsCancellationRequested || _agentsAreDisabled) return Task.CompletedTask;

        if (NodeController == null)
        {
            throw new InvalidOperationException("This WolverineRuntime does not support stateful agents");
        }

        return NodeController.StartAgentAsync(agentUri);
    }

    public Task StopLocallyAsync(Uri agentUri)
    {
        if (Cancellation.IsCancellationRequested || _agentsAreDisabled) return Task.CompletedTask;

        if (NodeController == null)
        {
            throw new InvalidOperationException("This WolverineRuntime does not support stateful agents");
        }

        return NodeController.StopAgentAsync(agentUri);
    }

    public async Task InvokeAsync(NodeDestination destination, IAgentCommand command)
    {
        var messageBus = new MessageBus(this);
        if (Options.UniqueNodeId == destination.NodeId)
        {
            await messageBus
                .InvokeAsync(command, _agentCancellation.Token);
        }
        else
        {
            await messageBus
                .EndpointFor(destination.ControlUri)
                .InvokeAsync(command, _agentCancellation.Token, 60.Seconds());
        }
    }

    public async Task<T> InvokeAsync<T>(NodeDestination destination, IAgentCommand command, TimeSpan? timeout = null) where T : class
    {
        var messageBus = new MessageBus(this);

        // GH-3604 / D3: callers that dispatch large agent batches (AssignAgents) pass a timeout scaled to the
        // batch size so a big, slow chunk isn't cut off by the fixed default reply window.
        var replyTimeout = timeout ?? 30.Seconds();

        if (Options.UniqueNodeId == destination.NodeId)
        {
            return await messageBus.InvokeAsync<T>(command, _agentCancellation.Token, replyTimeout);
        }

        // GH-2949: remote-node InvokeAsync<T> used to wait only 10s for the typed reply while
        // the same-node path above gets 30s. The asymmetry is backwards - a remote
        // request-reply traverses the control endpoint + serialization + network, so it needs
        // at least as much budget as a same-node in-memory call, not less. The 10s ceiling was
        // tight enough that loaded CI runners (especially the RavenDb leader-election tests
        // that chain `StartAgents` -> `AgentsStarted` during leadership takeover) hit it on a
        // real timing race and surfaced 'Timed out waiting for expected response
        // Wolverine.Runtime.Agents.AgentsStarted ... configured timeout of 10000 milliseconds'.
        return await messageBus
            .EndpointFor(destination.ControlUri)
            .InvokeAsync<T>(command, _agentCancellation.Token, replyTimeout);
    }

    public Uri[] AllRunningAgentUris()
    {
        return NodeController?.AllRunningAgentUris() ?? Array.Empty<Uri>();
    }

    public IReadOnlyList<DatabaseId> AllLocallyOwnedDatabaseIds()
    {
        return AllRunningAgentUris()
            .Select(EventSubscriptionAgentFamily.DatabaseIdOf)
            .Where(id => id != null)
            .Select(id => id!)
            .Distinct()
            .ToList();
    }

    public bool IsLeader()
    {
        if (Options.Durability.Mode == DurabilityMode.Balanced && NodeController != null)
            return NodeController.IsLeader;
        return false;
    }

    public async Task KickstartHealthDetectionAsync()
    {
        if (NodeController != null)
        {
            await new MessageBus(this).InvokeAsync(new CheckAgentHealth(), Options.Durability.Cancellation);
        }
    }

    public Task<AgentCommands> DoHealthChecksAsync()
    {
        if (NodeController != null) return NodeController.DoHealthChecksAsync();
        return Task.FromResult(AgentCommands.Empty);
    }

    public void DisableHealthChecks()
    {
        _agentCancellation.Cancel();

        if (_healthCheckLoop == null) return;

        NodeController?.CancelHeartbeatChecking();
    }

    public async Task ApplyRestrictionsAsync(AgentRestrictions restrictions, CancellationToken cancellationToken)
    {
        // GH-3666: merge and persist the operator's restriction change BEFORE kickstarting health
        // detection. The kickstart runs a full leader assignment evaluation against the restrictions
        // currently in the database, so with the old order (kickstart first) that evaluation acted
        // against the operator's intent — for a pause it could briefly START the very agent being
        // paused (observed in the GH-3663 repro, where it also armed a pending-assignment ledger entry
        // for the doomed start), only for the merged evaluation below to stop it one beat later. With
        // the persist first, every evaluation that runs — the kickstart's included — sees the change.
        //
        // A pattern restriction (a version-wide projection pause) also writes exact rows for the agents it covers
        // now while any live node runs a Wolverine too old to read the pattern, and resuming it clears them; see
        // AgentRestrictionPatternCompatibility.
        var withPatterns = NodeController?.UseFamilyPatterns(restrictions) ?? restrictions;
        var pausesAPattern = restrictions.Current.Any(x =>
            x.Type == AgentRestrictionType.Paused && withPatterns.IsPattern(x.AgentUri));
        var localAgents = NodeController == null || !pausesAPattern
            ? []
            : await NodeController.CurrentAgentsOfPatternFamiliesAsync();
        var write = await AgentRestrictionPatternCompatibility.MergeAndPersistAsync(Storage.Nodes, restrictions,
            r => NodeController?.UseFamilyPatterns(r) ?? r, localAgents,
            (NodeController?.TimeProvider ?? TimeProvider.System).GetUtcNow().Subtract(Options.Durability.StaleNodeTimeout),
            cancellationToken);
        var (nodes, assignments, changes) = (write.Nodes, write.Merged, write.Changes);

        if (write.Compatibility.CompatibilityRowsAdded > 0)
        {
            Logger.LogInformation(
                "Node(s) {Nodes} do not understand pattern agent restrictions, so {Count} exact pause(s) were also written for the agents the pattern covers now",
                string.Join(", ", write.Compatibility.NodesWithoutPatternSupport), write.Compatibility.CompatibilityRowsAdded);
        }

        // Still worth doing before the explicit evaluation below: refreshes this node's heartbeat and,
        // on the leader, settles leadership/ejection state so the evaluation runs against a live grid.
        // The `nodes` snapshot above predating this heartbeat is fine — EvaluateAssignmentsAsync already
        // injects the current node if a stale snapshot omitted it (GH-2682).
        await KickstartHealthDetectionAsync();

        // GH-7152. The health check may have ejected a node meanwhile, and a node that has gone silent without being ejected
        // yet is no place to run an agent either: read the nodes again, and leave out those past StaleNodeTimeout. Placed
        // among the nodes read before, a pin moved a healthy agent to a node that was gone and waited for it to start there
        nodes = await liveNodesForRestrictionsAsync(cancellationToken);

        // GH-3396 / CritterWatch GH-698: EvaluateAssignmentsAsync *returns* the commands that carry
        // the restriction out to the cluster — pausing an agent detaches it from the grid, which
        // produces a StopRemoteAgent. Discarding that return value meant the pause was persisted and
        // then had NO immediate effect: the agent kept running until some later leader heartbeat
        // happened to re-read restrictions from the database. Every other caller of
        // EvaluateAssignmentsAsync pumps these commands; so does this one now.
        var commands = await NodeController!.EvaluateAssignmentsAsync(nodes, assignments);
        var failures = await executeAgentCommandsAsync(commands, cancellationToken);

        // GH-5747: the evaluation stops a paused agent only where a row or the leader's pending ledger places it.
        // A node that has started it, or is still starting it, without having written the row yet is invisible to
        // both, so the pause also goes to every other live node. These stops are speculative -- most land on nodes
        // not running the agent -- so a failure is logged rather than reported as a failed pause; the leader's
        // next evaluation remains the backstop.
        if (Options.Durability.Mode == DurabilityMode.Balanced)
        {
            var everywhere = NodeController.StopPausedAgentsOnEveryNode(nodes, changes, commands);
            if (everywhere.Count != 0)
            {
                foreach (var failure in await executeAgentCommandsAsync(everywhere, cancellationToken))
                {
                    Logger.LogWarning(failure,
                        "A stop sent to make sure a paused agent is not running on a node that has not recorded it failed");
                }
            }
        }

        // GH-5458: Solo has no assignment grid, so the evaluation above issues no stop for a paused agent and no
        // start for a released one. Carry the change out on this node now rather than leaving a pause to be
        // ignored and a release to wait for the next CheckAssignmentPeriod.
        if (Options.Durability.Mode == DurabilityMode.Solo && NodeController.HasStartedInSoloMode)
        {
            await NodeController.ApplySoloRestrictionsAsync();
        }

        // The in-memory copy is otherwise only ever loaded at startup, but ListeningAgent reads it
        // on every start attempt to decide whether a listener is meant to stay paused — so without
        // this a listener paused through restrictions would keep restarting until the node did.
        Restrictions = assignments;

        // GH-3698: the drain no longer lets one failed command discard the rest of the wave, but this is an
        // operator-initiated call — "your pause was applied" must not be the answer when the StopRemoteAgent
        // carrying it out failed. Every other command still ran, and the restriction is persisted either way.
        if (failures.Count != 0)
        {
            throw new AggregateException(
                "One or more agent commands carrying this restriction change failed. The restriction itself was persisted.",
                failures);
        }

        await assertReleasedAgentsAreRunningAsync(changes, NodeController.LastAssignments, cancellationToken, assignments);
    }

    // GH-7152. This node always counts, as EvaluateAssignmentsAsync() puts it in when a snapshot leaves it out (GH-2682)
    private async Task<IReadOnlyList<WolverineNode>> liveNodesForRestrictionsAsync(CancellationToken cancellationToken)
    {
        var (nodes, _) = await Storage.Nodes.LoadNodeAgentStateAsync(cancellationToken);
        var staleBefore = (NodeController?.TimeProvider ?? TimeProvider.System).GetUtcNow()
            .Subtract(Options.Durability.StaleNodeTimeout);

        return nodes.Where(x => x.NodeId == Options.UniqueNodeId || x.LastHealthCheck >= staleBefore).ToArray();
    }

    /// <summary>
    ///     GH-4871. An UNCONFIRMED start is not a failure to the drain above -- AssignAgents races the reply
    ///     against presence polls, logs "confirmed 0 of 1 requested agents" and returns an empty command set,
    ///     because for the leader's own periodic evaluation the right answer is to try again next time (GH-3748 /
    ///     GH-3750). For an operator's restart or pin it is the whole answer: before this, a restart that
    ///     started nothing returned exactly like one that worked, and CritterWatch acknowledged it as a success
    ///     while the projection ran on no node (CritterWatch#1393, from the GH-4868 field case).
    ///
    ///     <para>
    ///     The store already knows the truth, and reading it is independent of how the commands reported: a node
    ///     writes the agent's assignment row before it replies to a start. It is a bounded WAIT rather than a
    ///     single read because the kickstart above runs its own evaluation whose commands go out through the
    ///     per-destination dispatcher asynchronously; whichever evaluation claims the agent first in the pending
    ///     ledger is the one that moves it, and when that is the kickstart's the inline drain has nothing to
    ///     await. A healthy change converges within milliseconds, so the wait only runs its full
    ///     <see cref="DurabilitySettings.AgentRestrictionConfirmationTimeout" /> when an agent genuinely will not
    ///     start.
    ///     </para>
    ///
    ///     <para>
    ///     Deliberately only the start direction. A pause's stop is awaited inline by the drain, and the stop's
    ///     own assignment delete is owner-scoped and best-effort -- a row that outlives a stop whose delete was
    ///     cancelled or failed would turn a pause that worked into a false failure here, whereas a missing row
    ///     after a release is exactly the condition this exists to report. Balanced only: a Solo node has no
    ///     leader and never persists assignments, so there is nothing to read there.
    ///     </para>
    ///
    ///     <para>
    ///     GH-5334: only URIs that some agent family owns. Pausing a receiving endpoint by its own URI is
    ///     supported -- the grid skips it and <c>ListeningAgent</c> honors the pause directly -- but no family
    ///     assigns that URI, so no assignment row can ever appear for it. Waiting for one ran the full timeout
    ///     and then threw on every lift, after the row was already gone, for a change that had worked.
    ///     </para>
    /// </summary>
    private async Task assertReleasedAgentsAreRunningAsync(IReadOnlyList<AgentRestriction> changes,
        AssignmentGrid? grid, CancellationToken cancellationToken, AgentRestrictions? merged = null)
    {
        if (Options.Durability.Mode != DurabilityMode.Balanced)
        {
            return;
        }

        // None covers both a lifted pause and a removed pin; either way the agent should be running somewhere.
        // The grid is the evaluation's own, built from every family's known agents. The exact rows a resumed
        // pattern had written for older nodes are released by that pattern, so they follow its rule below.
        var resumedPatterns = resumedPatternsIn(changes, merged);
        var shouldRun = changes
            .Where(x => x.Type is AgentRestrictionType.None or AgentRestrictionType.Pinned)
            .Where(x => !resumedPatterns.Any(p => x.Id == AgentRestrictions.CompatibilityIdFor(p, x.AgentUri)))
            .Select(x => x.AgentUri)
            .Where(x => grid == null || grid.HasAgent(x))
            .Concat(releasedByPatterns(resumedPatterns, grid, merged))
            .Distinct()
            .ToArray();

        if (shouldRun.Length == 0)
        {
            return;
        }

        // GH-6821: a wait on real agent I/O across the cluster, so monotonic system time, not the application's clock
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            var (nodes, _) = await Storage.Nodes.LoadNodeAgentStateAsync(cancellationToken);
            var assigned = nodes.SelectMany(x => x.ActiveAgents).ToHashSet();

            var notRunning = shouldRun.Where(x => !assigned.Contains(x)).ToList();
            if (notRunning.Count == 0)
            {
                return;
            }

            if (TimeProvider.System.GetElapsedTime(started) >= Options.Durability.AgentRestrictionConfirmationTimeout)
            {
                throw new AgentRestrictionsNotConfirmedException(notRunning);
            }

            await Task.Delay(250.Milliseconds(), cancellationToken);
        }
    }

    /// <summary>
    ///     A resumed pattern restriction (a version-wide pause) names no agent, so the agents it released are the ones
    ///     it covers that the evaluation has now placed. Only placed ones: a covered agent with no node that can run it
    ///     (a blue/green version no node runs yet) was never going to start, and is not the resume's failure.
    /// </summary>
    private static IEnumerable<Uri> releasedByPatterns(Uri[] resumed, AssignmentGrid? grid, AgentRestrictions? merged)
    {
        if (grid == null || merged == null || resumed.Length == 0) return [];

        return grid.AllAgents
            .Where(x => !x.IsPaused && x.AssignedNode != null && resumed.Any(p => merged.Covers(p, x.Uri)))
            .Select(x => x.Uri)
            .ToArray();
    }

    private static Uri[] resumedPatternsIn(IReadOnlyList<AgentRestriction> changes, AgentRestrictions? merged)
        => merged == null
            ? []
            : changes.Where(x => x.Type == AgentRestrictionType.None && merged.IsPattern(x.AgentUri))
                .Select(x => x.AgentUri)
                .ToArray();

    // Drains an AgentCommands cascade through the message bus. Commands can yield further commands,
    // so this keeps pumping until the queue is empty. The per-destination fan-out that makes this scale
    // with cluster size — and the reason it had to change — lives in AgentCommandDrain (GH-3698).
    private Task<IReadOnlyList<Exception>> executeAgentCommandsAsync(AgentCommands commands,
        CancellationToken cancellationToken)
    {
        return buildDrain().DrainAsync(commands, cancellationToken);
    }

    private AgentCommandDrain buildDrain()
    {
        // A MessageBus is not built to be shared across concurrent invocations, and the drain runs one lane
        // per destination node at the same time, so each command gets its own.
        return new AgentCommandDrain(
            async (command, token) => await new MessageBus(this).InvokeAsync<AgentCommands>(command, token),
            Logger);
    }

    public bool TryFindActiveAgent<T>(Uri agentUri, out T agent) where T : class
    {
        agent = default!;
        if (NodeController!.Agents.TryGetValue(agentUri, out var raw))
        {
            agent = (raw as T)!;
            return agent != null;
        }

        return false;
    }

    public IAgentRuntime Agents => this;

    private async Task startAgentsAsync()
    {
        // GH-6226. A command started beside a running Solo application (kafka-replay). It must not clear the node
        // table, release the running application's inbox and outbox rows, poll its scheduled messages or run its
        // agents and recurring schedules. It keeps its own per-process node number, so the release on stop only
        // touches what it took itself
        if (Options.Durability.Mode == DurabilityMode.Solo && Options.Durability.StartedBesideTheRunningApplication)
        {
            return;
        }

        if (Storage is NullMessageStore)
        {
            // A Solo host is always logically node 1, even with no durable store to coordinate
            // through. StartSoloModeAsync() — the only place a stored Solo node gets its number —
            // sits past this early return, so without this a storeless Solo host keeps its random
            // per-process default and leaks a churning id into heartbeats / envelope ownership.
            // Identity must be set here, before the messaging transports start; the matching
            // NodeStarted()/NodeStopped() lifecycle bookends are owned by SoloHeartbeatService so
            // they fire while transports are up. See #3188.
            if (Options.Durability.Mode == DurabilityMode.Solo)
            {
                Options.Durability.AssignedNodeNumber = 1;
            }

            // With no message store there is no node coordination for the recurring-message agent
            // to ride — but no cluster to coordinate either, so "single agent per cluster" is
            // satisfied by starting it directly. Recurring messages then run on the in-memory
            // scheduled model: the schedule itself survives a restart (the agent re-establishes
            // the next occurrence from the registrations), but an occurrence inside the restart
            // window is lost and nothing dedupes — the startup warning in HostService names both.
            // A lightweight run (codegen, describe, OpenAPI generation) only reads metadata, so it must
            // not publish occurrences.
            if (Options.Schedules.Any() && !Options.LightweightMode)
            {
                InMemoryRecurringAgent = _container.GetAllInstances<IAgentFamily>()
                    .OfType<Recurring.RecurringMessageAgent>().FirstOrDefault();

                if (InMemoryRecurringAgent != null)
                {
                    await ((IHostedService)InMemoryRecurringAgent).StartAsync(_agentCancellation.Token);
                }

                // GH-5168. The short-cadence schedules' timer agents, for the same reason: no cluster,
                // so "one agent per schedule" is just "start each one here".
                InMemoryRecurringTimers = _container.GetAllInstances<IAgentFamily>()
                    .OfType<Recurring.RecurringTimerAgentFamily>().FirstOrDefault();

                if (InMemoryRecurringTimers != null)
                {
                    await InMemoryRecurringTimers.StartAllLocallyAsync(_agentCancellation.Token);
                }
            }

            return;
        }

        switch (Options.Durability.Mode)
        {
            case DurabilityMode.Balanced:
                startNodeAgentController();
                break;


            case DurabilityMode.Solo:
                startNodeAgentController();
                await NodeController!.StartSoloModeAsync();
                break;


            case DurabilityMode.Serverless:
            case DurabilityMode.ServerlessWithOutbox:
            case DurabilityMode.MediatorOnly:
                break;
        }
    }

    /// <summary>
    /// GH-6931. Runs after the messaging transports have started, like startInMemoryScheduledJobs(). A scheduled retry
    /// is parked at the address of the listener it came from, and one that is already due was promoted before that
    /// listener existed. It then went to the endpoint's sending agent, and without an outbox behind that agent a send
    /// that failed lost the message: its inbox row was already gone.
    /// </summary>
    private async Task startDurableScheduledJobs()
    {
        if (Storage is NullMessageStore) return;

        // GH-6226. The running Solo application polls its own scheduled messages
        if (Options.Durability.Mode == DurabilityMode.Solo && Options.Durability.StartedBesideTheRunningApplication)
        {
            return;
        }

        // GH-4569: every Balanced node polls the scheduled rows of its stores whether or not it was
        // assigned anything, and executes what comes due on itself. A warm-up node must never run a
        // production message, so it does not poll at all; the serving nodes keep doing it.
        //
        // GH-5601: nor does a node without the Messaging workload. Its scheduled sends are persisted rows that
        // a messaging node's poller runs.
        if (Options.Durability.Mode == DurabilityMode.Balanced &&
            (Options.Durability.NodeRole != NodeRole.Serving || !Options.Durability.Runs(NodeWorkloads.Messaging)))
        {
            return;
        }

        DurableScheduledJobs = await _stores.Value.StartScheduledJobProcessing(this);
    }

    internal IAgent? DurableScheduledJobs { get; private set; }

    /// <summary>
    /// Set only on a storeless host, where the recurring-message agent is started directly rather
    /// than through node coordination. See the note in <c>startAgentsAsync</c>.
    /// </summary>
    internal IAgent? InMemoryRecurringAgent { get; private set; }

    /// <summary>
    /// GH-5168. Set only on a storeless host, where the recurring timer agents are started directly
    /// rather than through node coordination. See the note in <c>startAgentsAsync</c>.
    /// </summary>
    internal Recurring.RecurringTimerAgentFamily? InMemoryRecurringTimers { get; private set; }

    private void startNodeAgentController()
    {
        INodeAgentPersistence nodePersistence = Options.Durability.Mode == DurabilityMode.Balanced
            ? Storage.Nodes
            : new NullNodeAgentPersistence();

        NodeController = new NodeAgentController(this, nodePersistence, _container.GetAllInstances<IAgentFamily>(),
            LoggerFactory.CreateLogger<NodeAgentController>(), _agentCancellation.Token);

        NodeController.AddHandlers(this);

        // GH-3748: only a Balanced node receives batched agent commands over the wire; Solo executes
        // everything locally and inline.
        if (Options.Durability.Mode == DurabilityMode.Balanced)
        {
            NodeController.DeferredWork = new DeferredAgentCommandRunner(this, NodeController, _agentCancellation.Token);
            if (Actors is { HoldsSlotsWhenOutOfTouch: true }) NodeController.UseOwnershipFences();
        }
    }

    /// <summary>
    ///     GH-3748: send the typed reply for an agent command whose execution was deferred off the
    ///     control lane, correlated to the original request so the requester's pending
    ///     <c>InvokeAsync&lt;T&gt;</c> completes exactly as if the command had run inline. See
    ///     <see cref="DeferredAgentCommandRunner" />.
    /// </summary>
    internal async Task SendAgentCommandReplyAsync(Uri replyUri, Guid conversationId, object reply)
    {
        var envelope = RoutingFor(reply.GetType()).RouteToDestination(reply, replyUri, null);

        // What ReplyTracker.Complete matches on — see MessageContext.TrackEnvelopeCorrelation, which
        // stamps the same thing for an inline cascaded reply.
        envelope.ConversationId = conversationId;
        envelope.IsResponse = true;
        envelope.Source = Options.ServiceName;

        await envelope.StoreAndForwardAsync();
    }

    /// <summary>
    /// GH-4734. Claim this node's durable identity -- its row in the node table, and with it the
    /// <see cref="DurabilitySettings.AssignedNodeNumber" /> that every envelope it owns is stamped with --
    /// BEFORE the messaging transports start.
    ///
    /// <para>
    /// This used to happen in <see cref="startNodeAgentWorkflowAsync" />, after the listeners were already
    /// consuming. Until it ran, Durability.AssignedNodeNumber still held the per-process default from
    /// <see cref="WolverineOptions" /> -- a hash of a fresh Guid -- so a node starting on a queue backlog
    /// claimed those rows under an owner id that was in no node table. The orphaned-message sweep then
    /// released them as "previously owned by departed nodes" (the premise it states in
    /// ReleaseOrphanedMessagesCommand.liveOwnersAsync -- that an owner_id can only appear in the envelope
    /// table once that node's registration has committed -- was exactly what this order falsified), and the
    /// ones not yet processed ran a second time, with the same envelope id. One node was enough; no node had
    /// to fail. The durable inbox's no-more-than-once guarantee did not hold across any scale-up, restart or
    /// deploy that found a backlog.
    /// </para>
    ///
    /// <para>
    /// Nothing here needs a transport: <c>WolverineNode.For</c> reads
    /// <c>Options.Transports.NodeControlEndpoint</c>, which is established either at configuration time
    /// (broker control queues) or in <c>IMessageStore.Initialize</c>, both already done by this point;
    /// <c>PersistAsync</c> is a write against a schema <c>tryMigrateStorage()</c> has already migrated; and
    /// the <see cref="IStaticAgentFamily" /> instances were constructed back in <c>startAgentsAsync</c>. Solo
    /// mode has always done its registration here, in <c>startAgentsAsync</c> -- this brings Balanced into
    /// line with it rather than inventing a new order. The dispatcher and the heartbeat / health-check loops
    /// stay AFTER the transports, because those do talk over the control endpoint.
    /// </para>
    ///
    /// <para>
    /// GH-6927. The row this writes advertises the node's control endpoint, and the leader can send it a StartAgent the
    /// moment it sees the row, so a broker control queue is created just before this, in
    /// <c>provisionNodeControlEndpointAsync</c>.
    /// </para>
    /// </summary>
    private async Task registerLocalNodeAsync()
    {
        if (NodeController == null) return;

        // GH-6925: stopped before it had joined, so it joins as a node that is leaving
        if (_stopSignalReceived) _ = beginLeavingCluster();

        _startupAgentCommands = await NodeController.StartLocalAgentProcessingAsync(Options);
        Replies.AssignedNodeNumber = Options.Durability.AssignedNodeNumber;
    }

    private AgentCommands? _startupAgentCommands;

    private async Task startNodeAgentWorkflowAsync()
    {
        // GH-3698: commands execute on the dispatcher's per-destination lanes, independently of the loop
        // that produces them, so a long wave of slow agent starts can never stop assignments being
        // re-evaluated and a lane wedged on a dead node cannot block a healthy one. Built before the loops
        // start so the very first health check has somewhere to put its commands.
        // GH-3781: the AGENT cancellation, not the runtime-wide one -- matching NodeAgentController and
        // DeferredAgentCommandRunner above. StopAsync cancels _agentCancellation first and only calls
        // DurabilitySettings.Cancel() after teardownAgentsAsync has returned, so a dispatcher holding
        // Cancellation had a live token at exactly the moment teardown was awaiting its lanes: nothing
        // unwedged a lane mid-command against a peer that had already gone, and IHost.StopAsync sat there
        // for a full agent-batch reply window per queued command.
        _dispatcher = new AgentCommandDispatcher(
            async (command, token) => await new MessageBus(this).InvokeAsync<AgentCommands>(command, token),
            Logger, _agentCancellation.Token);

        if (NodeController != null)
        {
            // The dispatcher is the leader's "confirmed or failed" signal for a dispatched agent start; see
            // NodeAgentController.PendingDispatches.
            NodeController.PendingDispatches = _dispatcher.TryFindPendingDestination;

            // A node that has left the cluster takes its lane with it: nothing queued there can succeed, and
            // a command executing against it would otherwise wait out its whole reply window.
            NodeController.NodeDeparted = _dispatcher.AbandonLane;

            // GH-6925
            var dispatcher = _dispatcher;
            NodeController.QuiesceCommands = dispatcher.QuiesceAsync;

            // GH-4734: registration itself moved ahead of the transports (see registerLocalNodeAsync), but
            // anything it asks to be PUBLISHED has to wait until there is a transport to publish over.
            foreach (var command in _startupAgentCommands ?? AgentCommands.Empty)
            {
                await new MessageBus(this).PublishAsync(command);
            }

            _startupAgentCommands = null;
        }

        // GH-3604 (D1): the heartbeat runs on its OWN loop, independent of executeHealthChecks. See
        // writeHeartbeats. Start it first so a slow first assignment evaluation can't delay the very
        // first heartbeat either.
        // GH-4650. Both detached: each tick starts its own bounded activity, and neither loop should
        // inherit whatever was current when the host started.
        _heartbeatLoop = DetachedTask.Run(writeHeartbeats, Cancellation);
        _healthCheckLoop = DetachedTask.Run(executeHealthChecks, Cancellation);
    }

    // GH-3604 (D1): keep the node heartbeat wholly independent of DoHealthChecksAsync and the agent-command
    // drain in executeHealthChecks. Those two run serially in the same loop, so a leader that spends 60s
    // burning remote InvokeAsync<AgentsStarted> reply timeouts while starting thousands of subscription
    // agents used to delay its own next heartbeat past StaleNodeTimeout — looking dead to its peers
    // precisely when it was doing the most work, getting ejected, and resurrecting under a fresh node
    // number. This loop only ever does the cheap heartbeat write, so no amount of command work can starve
    // it.
    private async Task writeHeartbeats()
    {
        await Task.Delay(Options.Durability.FirstHealthCheckExecution, Cancellation);

        while (!Cancellation.IsCancellationRequested)
        {
            if (NodeController != null)
            {
                try
                {
                    await NodeController.WriteHeartbeatAsync();
                }
                catch (OperationCanceledException)
                {
                    // Nothing here
                }
                catch (Exception e)
                {
                    Logger.LogError(e, "Error trying to write the node heartbeat");
                }
            }

            await Task.Delay(Options.Durability.HealthCheckPollingTime, Cancellation);
        }
    }

    // GH-3698 (part 2): the health-check loop no longer executes the commands it produces. It used to await
    // DoHealthChecksAsync() and then the whole agent-command drain in the same loop body, so for as long as
    // a wave of agent starts was in flight, EvaluateAssignmentsAsync did not run at all -- and since the
    // observer early-returns on an empty command list, the leader wrote ZERO AssignmentChanged records the
    // entire time. That is why the reported cluster looked stalled and idle rather than merely slow: the
    // assignments still landing were the ones the current, still-running wave was delivering node by node,
    // while the evaluation that would have produced telemetry (and noticed a topology change) was parked
    // behind it. Same defect as GH-3604/D1, which decoupled the heartbeat; this decouples the other half.
    //
    // Commands are now handed to an independent dispatcher (AgentCommandDispatcher) and this loop moves
    // straight on to its next tick.
    private async Task executeHealthChecks()
    {
        // GH-6925: both waits end early when a node that is leaving asks for it. In a rolling deploy that is often just
        // after this one has started
        var requested = await _healthCheckRequested.WaitAsync(Options.Durability.FirstHealthCheckExecution, Cancellation);

        while (!Cancellation.IsCancellationRequested)
        {
            if (!requested)
            {
                await _healthCheckRequested.WaitAsync(Options.Durability.HealthCheckPollingTime, Cancellation);
            }

            requested = false;

            if (NodeController != null)
            {
                try
                {
                    var commands = await NodeController.DoHealthChecksAsync();

                    foreach (var command in commands)
                    {
                        _dispatcher?.Enqueue(command);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Nothing here
                }
                catch (Exception e)
                {
                    Logger.LogError(e, "Error trying to perform agent health checks");
                }
            }
        }
    }

    private async Task teardownAgentsAsync()
    {
        _heartbeatLoop?.SafeDispose();
        _healthCheckLoop?.SafeDispose();

        // Take each of these once. Re-reading a field after its own null check is what made a
        // redundant teardown pass throw NullReferenceException instead of no-opping: this method
        // clears every field it disposes, so the second reader saw the check pass and the
        // dereference fail. StopAsync latches earlier now, and this no longer depends on it.
        var dispatcher = Interlocked.Exchange(ref _dispatcher, null);
        if (dispatcher != null)
        {
            await dispatcher.DisposeAsync();
        }

        var controller = NodeController;
        if (controller == null)
        {
            return;
        }

        controller.PendingDispatches = null;
        controller.NodeDeparted = null;
        controller.QuiesceCommands = null;

        var deferredWork = controller.TakeDeferredWork();
        if (deferredWork != null)
        {
            // Safe to await: _agentCancellation is cancelled before teardown, so an in-flight batch
            // lets go at its next cancellation check rather than running to completion.
            await deferredWork.DisposeAsync();
        }

        var bus = new MessageBus(this);
        await controller.StopAsync(bus);
    }

    /// <summary>
    ///     STRICTLY FOR TESTING!!!!
    /// </summary>
    /// <param name="lastHeartbeatTime"></param>
    internal async Task DisableAgentsAsync(DateTimeOffset lastHeartbeatTime)
    {
        _agentsAreDisabled = true;
        _heartbeatLoop?.SafeDispose();
        _healthCheckLoop?.SafeDispose();

        // Same single-read discipline as teardownAgentsAsync; a test can run this concurrently with
        // a host shutdown, and this method additionally clears NodeController itself.
        var dispatcher = Interlocked.Exchange(ref _dispatcher, null);
        if (dispatcher != null)
        {
            await dispatcher.DisposeAsync();
        }

        var controller = NodeController;
        NodeController = null;
        if (controller == null)
        {
            return;
        }

        controller.PendingDispatches = null;
        controller.NodeDeparted = null;

        var deferredWork = controller.TakeDeferredWork();
        if (deferredWork != null)
        {
            await deferredWork.DisposeAsync();
        }

        await controller.DisableAgentsAsync();
        await Storage.Nodes.OverwriteHealthCheckTimeAsync(Options.UniqueNodeId, lastHeartbeatTime);
    }

    public Task<AgentCommands> StartLocalAgentProcessingAsync()
    {
        if (NodeController != null)
        {
            return NodeController.StartLocalAgentProcessingAsync(Options);
        }

        return Task.FromResult(AgentCommands.Empty);
    }
}