using Microsoft.Extensions.Logging;
using Wolverine.Persistence;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    public AssignmentGrid? LastAssignments { get; internal set; }

    /// <summary>
    ///     marten#6420: whether an agent only builds a new projection version, according to the last evaluation
    /// </summary>
    internal bool IsBuilding(Uri agentUri) => LastAssignments?.IsBuilding(agentUri) ?? false;

    // GH-3604 / D3+D6, extended by GH-3698: leader-side, in-memory record of agent starts dispatched but not
    // yet confirmed running on their destination. A first-time assignment (grid Agent.OriginalNode == null)
    // is emitted as AssignAgent, but a heavily loaded node — e.g. one starting thousands of Marten
    // subscription agents — can take many assignment cycles to actually start each agent and persist its
    // assignment row. Until the next LoadNodeAgentState reflects it as running, the agent looks completely
    // unplaced, so without this ledger the leader re-decides its placement from scratch every evaluation:
    // re-emitting the SAME (agent -> node) AssignAgent, piling duplicate mega-batches onto the polled control
    // queue and writing ~one AssignmentChanged telemetry row per agent per cycle into the same database the
    // rebuild is already saturating — and, once the evaluation stopped waiting for the command drain,
    // dispatching the agent to a SECOND node with no stop for the copy already starting on the first.
    //
    // The ledger is projected onto the grid as Agent.PendingNode so that placement decisions and the commands
    // built from them account for the in-flight copy directly, rather than being filtered afterwards. It is
    // leader-only and in-memory: a new leader starts empty and safely re-drives everything.
    // Guards _pendingAssignments. The evaluation path is serialized by the health-check loop, but
    // GH-3750's ConfirmDispatched is called from the dispatcher's lane threads as commands resolve.
    private readonly object _pendingLock = new();

    private readonly Dictionary<Uri, PendingAssignment> _pendingAssignments = new();

    private readonly record struct PendingAssignment(Guid NodeId, DateTimeOffset SentAt, bool IsMove = false, Guid? SourceNodeId = null);

    private int _lastUndeclaredAssignmentCount;
    private int _lastAwaitingCapacityCount;
    private string _lastNoNodeForWorkloadReport = "";

    /// <summary>
    ///     GH-4897. How many assignment evaluations this node has run since it last assumed leadership; null
    ///     until it has ever been elected. Drives <see cref="DurabilitySettings.LeaderTakeoverHoldEvaluations" />.
    /// </summary>
    internal int? EvaluationsSinceElection { get; set; }

    /// <summary>
    ///     The clock the pending-assignment ledger stamps and ages its entries with. A simulation drives it in
    ///     evaluation-sized steps so the TTL backstop means "two evaluations" there exactly as it does here.
    /// </summary>
    internal Func<DateTimeOffset> Clock { get; set; }

    /// <summary>
    ///     GH-4897. The agents the stale nodes filtered out of this tick's snapshot were running. A dead
    ///     node's agents are orphans -- running nowhere, with no start in flight for them anywhere -- and
    ///     the takeover hold must never delay them: a leader whose predecessor died is precisely when they
    ///     turn up, and a cluster with a slow heartbeat may not evaluate again for a long time.
    /// </summary>
    internal HashSet<Uri> OrphanedByStaleNodes { get; set; } = [];

    /// <summary>
    ///     GH-4555. A placement the target node cannot honor is silent from the leader's side: the node throws
    ///     <c>Unable to find a shard with path '...'</c> on start, so no assignment row is ever written, so the
    ///     next evaluation sees the agent as unplaced and makes the identical decision. The reporter measured
    ///     that loop running for twelve hours at ~504 failed starts an hour, and had to reconstruct it from
    ///     application logs because the leader said nothing at all.
    ///
    ///     <para>
    ///     GH-4562/GH-4563 closed the placement bug that caused it, so this is a tripwire rather than a fix:
    ///     if the grid ever produces such a placement again, the cluster says so from the side that decided it.
    ///     </para>
    ///
    ///     <para>
    ///     Only agents that <b>some</b> node declares are checked. Durability and listener agents are
    ///     advertised at the family level rather than per URI -- <c>MessageStoreCollection</c> publishes one
    ///     <c>DurabilityCapabilityUri</c> for all of them -- so their absence from a node's capabilities means
    ///     nothing. And an agent no node declares is the case the GH-3341 rescue exists to place deliberately.
    ///     Latched on the count so a steady state is not re-logged every evaluation.
    ///     </para>
    /// </summary>
    internal static void WarnAboutUndeclaredAssignments(AssignmentGrid grid,
        IEnumerable<AssignmentGrid.Agent> beingIssued, ILogger logger, ref int lastReportedCount)
    {
        // Only the assignments this evaluation is actually dispatching, which in a settled cluster is
        // none: there is no reason to re-examine placements every node has already confirmed.
        var undeliverable = beingIssued
            .Where(x => x.AssignedNode != null && !x.AssignedNode.Declares(x.Uri))
            .Where(x => grid.Nodes.Any(n => n.Declares(x.Uri)))
            .ToArray();

        if (undeliverable.Length == lastReportedCount)
        {
            return;
        }

        lastReportedCount = undeliverable.Length;

        if (undeliverable.Length == 0)
        {
            return;
        }

        var sample = string.Join(", ", undeliverable.Take(5)
            .Select(x => $"{x.Uri} -> Node {x.AssignedNode!.AssignedId}"));

        logger.LogWarning(
            "{Count} agent assignment(s) were made to nodes that do not advertise the agent, and those agents cannot start there: {Sample}{More}. This is a Wolverine defect -- please report it with the node capability rows from wolverine_nodes.",
            undeliverable.Length, sample, undeliverable.Length > 5 ? $", and {undeliverable.Length - 5} more" : "");
    }

    /// <summary>
    ///     GH-5163. Capacity-aware assignment leaves agents unassigned when no serving node is accepting new
    ///     work, which is deliberate (GH-4590), but used to be silent. A parked steady state issues no commands
    ///     at all, so this is the only place the leader says what it decided. Latched on the count, so the
    ///     same steady state is not logged again on every evaluation.
    /// </summary>
    internal static void ReportAgentsAwaitingCapacity(AssignmentGrid grid, ILogger logger, ref int lastReportedCount)
    {
        var waiting = grid.AllAgents
            .Where(x => x.UnplacedReason == UnplacedReason.AwaitingCapacity)
            .ToArray();

        if (waiting.Length == lastReportedCount)
        {
            return;
        }

        lastReportedCount = waiting.Length;

        if (waiting.Length == 0)
        {
            return;
        }

        var sample = string.Join(", ", waiting.Take(5).Select(x => x.Uri.ToString()));

        logger.LogInformation(
            "{Count} agent(s) are waiting for capacity: no node is accepting new agents under capacity-aware assignment. They will be placed when a node has headroom again: {Sample}{More}",
            waiting.Length, sample, waiting.Length > 5 ? $", and {waiting.Length - 5} more" : "");
    }

    /// <summary>
    ///     GH-5601. Agents no live node runs the workload of are left unassigned with
    ///     <see cref="UnplacedReason.NoNodeForWorkload" />, and a parked steady state issues no commands, so say so.
    ///     One line per workload, latched on what is missing, so the same steady state is not logged again on every
    ///     evaluation.
    /// </summary>
    internal static void WarnAboutAgentsWithNoNodeForWorkload(AssignmentGrid grid, ILogger logger,
        ref string lastReport)
    {
        var missing = grid.AllAgents
            .Where(x => x.UnplacedReason == UnplacedReason.NoNodeForWorkload)
            .GroupBy(x => grid.RequiredWorkloadFor(x.Uri.Scheme))
            .OrderBy(x => x.Key)
            .ToArray();

        var report = string.Join(";", missing.Select(x => $"{x.Key}:{x.Count()}"));
        if (report == lastReport)
        {
            return;
        }

        lastReport = report;

        foreach (var group in missing)
        {
            var agents = group.ToArray();
            var sample = string.Join(", ", agents.Take(5).Select(x => x.Uri.ToString()));

            logger.LogWarning(
                "{Count} agent(s) need a node running the {Workload} workload, and no live node in this cluster runs it (Durability.Workloads), so they are not running anywhere. Start a node with {Workload}: {Sample}{More}",
                agents.Length, group.Key, group.Key, sample, agents.Length > 5 ? $", and {agents.Length - 5} more" : "");
        }
    }

    /// <summary>
    ///     GH-3750: refresh the pending-assignment ledger for agents a resolving batch command just
    ///     confirmed. The dispatcher's in-flight hold ends the moment the command resolves, but the
    ///     ledger entry still carries the SentAt from when the batch was DISPATCHED — for a batch of
    ///     slow starts that is minutes ago, so the TTL is instantly expired and the next evaluation
    ///     whose node-state snapshot predates the last assignment rows re-decides an agent that just
    ///     confirmed, emitting a stop at the very node that started it. Stamping confirmation time here
    ///     keeps the agent held on its node for the one snapshot cycle it takes the persisted row to
    ///     become visible, after which reconcilePendingAssignments retires the entry normally.
    /// </summary>
    internal void ConfirmDispatched(Uri[] agentUris, Guid nodeId)
    {
        if (agentUris.Length == 0)
        {
            return;
        }

        var now = Clock();

        lock (_pendingLock)
        {
            foreach (var uri in agentUris)
            {
                if (_pendingAssignments.TryGetValue(uri, out var pending) && pending.NodeId == nodeId)
                {
                    _pendingAssignments[uri] = pending with { SentAt = now };
                }
            }
        }
    }

    /// <summary>
    ///     GH-3698. Asks the command dispatcher whether a start for an agent is still queued or executing.
    ///     This is what lets a pending assignment be held until the dispatch is <i>confirmed or failed</i>
    ///     instead of for a fixed TTL — <c>2 x CheckAssignmentPeriod</c> is seconds, and a wave of slow agent
    ///     starts routinely runs for a minute or more. Null on a runtime with no dispatcher (operator-driven
    ///     <c>ApplyRestrictionsAsync</c> executes its own commands inline and awaits them), in which case only
    ///     the TTL applies.
    /// </summary>
    internal delegate bool PendingDispatchProbe(Uri agentUri, out Guid nodeId);

    internal PendingDispatchProbe? PendingDispatches { get; set; }

    // Tested w/ integration tests all the way
    public async Task<AgentCommands> EvaluateAssignmentsAsync(
        IReadOnlyList<WolverineNode> nodes,
        AgentRestrictions restrictions)
    {
        using var activity = ShouldTraceHealthCheck() 
            ? WolverineTracing.ActivitySource.StartActivity("wolverine_node_assignments") 
            : null;

        // Pattern restrictions of this node's own agent families, on top of the built-in ones
        UseFamilyPatterns(restrictions);

        // Not sure how this *could* happen, but we had a report of it happening in production
        // probably because someone messed w/ the database though
        if (!nodes.Any())
        {
            // At least use the current node
            nodes = new List<WolverineNode> { syntheticSelf() };
            nodes[0].AssignAgents([LeaderUri]);
        }
        else if (nodes.All(x => x.NodeId != _runtime.Options.UniqueNodeId))
        {
            // GH-2682 defense in depth: if the caller hands us a non-empty
            // node list that's missing the current node (e.g. a stale snapshot
            // read filtered self out), inject self so the assignment grid
            // doesn't omit the leader. The current node only owes the LeaderUri
            // here when IsLeader is true on this tick — the heartbeat path
            // upstream is responsible for actually calling AddAssignmentAsync.
            var self = syntheticSelf();
            if (IsLeader) self.AssignAgents([LeaderUri]);
            nodes = nodes.Concat(new[] { self }).ToList();
        }
        
        var grid = new AssignmentGrid();
        grid.OverloadShedBatchSize = Math.Max(1, _runtime.Options.Durability.OverloadShedBatchSize);

        // GH-5163 follow-up: a node's wolverine:// capabilities are markers about the node itself (durability
        // agents enabled, the warm-up role), not agents. Seeded as agents they sat in every grid as permanently
        // unassigned agents with no UnplacedReason, which a monitor reading the grid can only call unknown. The
        // nodes still carry them, which is all Node.Declares and the capability checks read.
        var capabilities = nodes.SelectMany(x => x.Capabilities).Where(x => !IsNodeMarker(x)).Distinct().ToArray();
        grid.WithAgents(capabilities);

        var capacityAware = _runtime.Options.Durability.CapacityAwareAssignment;
        var overloadThreshold = _runtime.Options.Durability.NodeOverloadThreshold;
        var acceptThreshold = _runtime.Options.Durability.NodeAcceptThreshold ?? Math.Max(0, overloadThreshold - 10);

        foreach (var node in nodes)
        {
            var gridNode = grid.WithNode(node);

            // GH-3959: only the leader flags overload, and only when the feature is on — a node that
            // advertises no load always counts as having headroom, which keeps stores without load
            // persistence on today's behavior. The receive line sits a 10-point hysteresis band below
            // the shed line so placement and shedding never fight around one threshold.
            gridNode.IsOverloaded = capacityAware
                                    && gridNode.LoadFactor.HasValue
                                    && gridNode.LoadFactor.Value >= overloadThreshold;
            gridNode.IsAcceptingAgents = !capacityAware
                                         || !gridNode.LoadFactor.HasValue
                                         || gridNode.LoadFactor.Value < acceptThreshold;
        }

        // GH-3785: the durability family places each database's agent next to that database's
        // event-subscription agents, which it can only see if those were assigned first — so it must
        // evaluate last. Everything else keeps its registration order (OrderBy is stable), which
        // previously put the durability family last only by Dictionary insertion-order accident.
        var families = _agentFamilies.Values
            .OrderBy(x => x.Scheme == PersistenceConstants.AgentScheme ? 1 : 0);

        // GH-5601: before any family distributes, so every pass knows which nodes run its agents' workload
        foreach (var family in _agentFamilies.Values)
        {
            grid.RequireWorkload(family.Scheme, family.RequiredWorkload);
        }

        foreach (var agentFamily in families)
        {
            try
            {
                var allAgents = await agentFamily.AllKnownAgentsAsync();
                grid.WithAgents(allAgents
                    .ToArray()); // Just in case something has gotten lost, and this is master anyway

                grid.KeepWhatOnlyLeavingNodesRun(agentFamily.Scheme, allAgents);

                // Apply this every time to pick up any agents from above
                grid.ApplyRestrictions(restrictions);

                // GH-3698: must run AFTER restrictions (an operator pause or pin outranks a pending
                // dispatch) and BEFORE the family distributes, so the distribution balances the remaining
                // agents *around* the ones already in flight instead of spreading everything evenly and
                // then having them yanked back. See the method.
                //
                // GH-4901: only this family's agents. Applied to the whole grid, the next family's pass put
                // every pending agent of the families before it back on its pending node, undoing their
                // decisions to move it -- so an agent queued for a node stayed there until it had started.
                applyPendingAssignments(grid, agentFamily.Scheme);

                await agentFamily.EvaluateAssignmentsAsync(grid);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to reevaluate agent assignments for '{Scheme}' agents",
                    agentFamily.Scheme);
            }
        }

        grid.ReturnUnplacedToLeavingNodes();

        var commands = new AgentCommands();
        var issued = new List<AssignmentGrid.Agent>();

        foreach (var agent in grid.AllAgents)
        {
            if (agent.TryBuildAssignmentCommand(out var agentCommand))
            {
                commands.Add(agentCommand);
                issued.Add(agent);
            }
        }

        holdUnplacedAgentsAfterTakeover(nodes, commands, issued);

        // Heal split-brain residue: if any agent is reported running on more
        // than one node — most likely because a stale leader and the current
        // leader both dispatched AssignAgent for the same agent in close
        // succession before the stale leader stepped down — emit a
        // StopRemoteAgent for the older copy. The freshest copy stays
        // running; the next assignment cycle will rebalance if needed. See
        // GH-2602.
        foreach (var report in grid.DuplicateAgentReports)
        {
            // Leadership is not an agent and has nothing to stop: the advisory lock and the assignment row
            // ARE its lifecycle, and a duplicate here is only ever a stale snapshot (a predecessor that died
            // inside StaleNodeTimeout, or the GH-2682 self-injection above beside a lagging row). Stopping
            // "the older copy" either invokes a dead node's lane, or -- when this node was enumerated first --
            // runs StopAgentAsync(LeaderUri) locally, whose owner-scoped delete takes this leader's own row.
            if (report.AgentUri == LeaderUri)
            {
                _logger.LogDebug(
                    "Ignoring a duplicate leader assignment reported on Node {ExistingNode} and Node {NewNode}; the leadership lock decides the leader, not the duplicate healer",
                    report.ExistingNode.AssignedId, report.NewNode.AssignedId);
                continue;
            }

            _logger.LogWarning(
                "Detected duplicate agent {AgentUri} reported running on Node {ExistingNode} and Node {NewNode} — sending StopRemoteAgent to the older copy to heal split-brain residue.",
                report.AgentUri, report.ExistingNode.AssignedId, report.NewNode.AssignedId);

            commands.Add(new StopRemoteAgent(report.AgentUri, report.ExistingNode.ToDestination()));
        }

        WarnAboutUndeclaredAssignments(grid, issued, _logger, ref _lastUndeclaredAssignmentCount);
        ReportAgentsAwaitingCapacity(grid, _logger, ref _lastAwaitingCapacityCount);
        WarnAboutAgentsWithNoNodeForWorkload(grid, _logger, ref _lastNoNodeForWorkloadReport);

        // GH-3604 / D3+D6: before the observer logs anything, so a slow start isn't punished with a
        // duplicate control-queue flood and a matching burst of AssignmentChanged telemetry rows.
        reconcilePendingAssignments(grid, commands);

        await _observer.AssignmentsChanged(grid, commands);

        LastAssignments = grid;
        LastAssignments.EvaluationTime = TimeProvider.GetUtcNow();

        if (commands.Any())
        {
            batchCommands(commands, grid);
        }

        return commands;
    }

    // GH-4897. A newly elected leader's first evaluations against a cluster its predecessor was running.
    //
    // The pending-assignment ledger above is leader-local and in-memory, so a start the previous leader
    // dispatched that has not yet come up as a persisted assignment row is invisible here: the agent has no
    // OriginalNode and no PendingNode and looks completely unplaced. Placing it straight away can send it to a
    // second node -- the dead leader's departure changed the node set, so the spread lands elsewhere -- while
    // the first copy is still starting. GH-2602 heals that a cycle later, but the agent ran twice.
    //
    // So for the first LeaderTakeoverHoldEvaluations evaluations after election, a bare first-time placement
    // is withheld: the agent is detached in the grid (so the observer and LastAssignments do not show a
    // placement that was never sent) and nothing is dispatched for it. Every move, stop and visibly running
    // agent proceeds. Next cycle the predecessor's starts have had a snapshot to appear as rows and are
    // grandfathered where they are; whatever is still unplaced then is placed normally.
    //
    // Except the orphans. An agent a STALE node was running has no OriginalNode either -- the stale node is
    // filtered out of the grid upstream -- but nothing is in flight for it anywhere; it is simply down. Those
    // are placed on this very evaluation. The leader-election compliance tests pin this: the survivors run
    // on a ten-minute heartbeat and trigger exactly one evaluation after the old leader goes stale, so a
    // held orphan there is an orphan that never gets placed.
    //
    // Skipped outright when no other node holds any assignment: a cold cluster's first leader, or a single
    // node, has no predecessor whose starts could be in flight, and must not pay a cycle for nothing.
    private void holdUnplacedAgentsAfterTakeover(IReadOnlyList<WolverineNode> nodes, AgentCommands commands,
        List<AssignmentGrid.Agent> issued)
    {
        if (EvaluationsSinceElection is not { } since)
        {
            return;
        }

        EvaluationsSinceElection = since + 1;

        var selfId = _runtime.Options.UniqueNodeId;
        var durability = _runtime.Options.Durability;

        var takingOver = nodes.Any(n => n.NodeId != selfId && n.ActiveAgents.Any(a => a != LeaderUri));
        var alone = nodes.All(n => n.NodeId == selfId);

        int hold;
        string reason;
        if (takingOver)
        {
            hold = durability.LeaderTakeoverHoldEvaluations;
            reason = "so starts the previous leader dispatched can surface as assignments before they are placed again";
        }
        else if (alone)
        {
            // GH-4569: the first node of a cold cluster. With nobody else registered yet every path hands it
            // the whole agent universe, and every node that joins afterwards is then served out of this node's
            // own lane as a stop-then-start -- on the reported fleet 37,310 of 37,388 agents started on the
            // first node before any peer got a share. Holding first-time placement back for a tick or two is
            // enough for pods that start together to register; a rollout that takes longer than that is what
            // AssignmentSettlePeriod is for. Gated on the size of the wave, so a single node that genuinely
            // runs a handful of agents is not made to wait on peers that are never coming.
            hold = durability.LeaderColdStartHoldEvaluations;
            reason = "so the nodes starting alongside it can register and take their share of the agents";
        }
        else
        {
            // Other nodes are here and none of them runs anything: nothing can be in flight from a predecessor,
            // and nobody is still arriving that this node need wait for. Null is "no hold is owed", the same
            // as never having been elected; the next election starts the count again.
            EvaluationsSinceElection = null;
            return;
        }

        if (since >= hold)
        {
            EvaluationsSinceElection = null;
            return;
        }

        var orphans = OrphanedByStaleNodes;

        bool holdable(int i) => commands[i] is AssignAgent && issued[i].OriginalNode == null
                                                            && issued[i].PendingNode == null
                                                            && !orphans.Contains(issued[i].Uri);

        if (alone)
        {
            var wave = 0;
            for (var i = 0; i < issued.Count; i++)
            {
                if (holdable(i)) wave++;
            }

            if (wave <= durability.AgentStartBatchSize)
            {
                EvaluationsSinceElection = null;
                return;
            }
        }

        var keptCommands = new List<IAgentCommand>(commands.Count);
        var keptAgents = new List<AssignmentGrid.Agent>(issued.Count);
        var held = 0;

        for (var i = 0; i < issued.Count; i++)
        {
            var agent = issued[i];
            if (holdable(i))
            {
                agent.Detach();
                agent.UnplacedReason = UnplacedReason.TakeoverHold;
                held++;
                continue;
            }

            keptCommands.Add(commands[i]);
            keptAgents.Add(agent);
        }

        if (held == 0)
        {
            return;
        }

        commands.Clear();
        commands.AddRange(keptCommands);
        issued.Clear();
        issued.AddRange(keptAgents);

        _logger.LogInformation(
            "Node {NodeNumber} is holding {Count} unplaced agent(s) back on evaluation {Evaluation} of {Hold} after assuming leadership, {Reason}",
            _runtime.Options.Durability.AssignedNodeNumber, held, since + 1, hold, reason);
    }

    // GH-3698: project the pending-assignment ledger onto the grid, so an agent whose start is already on
    // its way somewhere is a placement the distribution can SEE rather than a command to be filtered out
    // afterwards.
    //
    // Agent.OriginalNode comes from each node's PERSISTED ActiveAgents, and the assignment row only appears
    // once the agent is actually running, so a dispatched-but-unstarted agent looks completely unplaced. The
    // distribution pass therefore re-decides its placement from scratch on every evaluation and can send it
    // somewhere else. That did not matter while the leader's assignment loop was blocked behind the agent
    // command drain -- no evaluation ran during a wave at all -- but now that the two are decoupled an
    // evaluation lands every HealthCheckPollingTime while a wave of slow starts is still in flight, and the
    // re-target used to be emitted as a bare AssignAgent to the second node: the same agent running twice.
    //
    // Two things come out of this method. Agent.PendingNode, always, so TryBuildAssignmentCommand can make
    // every outcome account for the copy that may be coming up there -- a stop, or a stop-then-start, never a
    // bare start elsewhere. And, while the dispatch is still live, the placement itself: the agent is held on
    // the node we already chose.
    //
    // Runs BEFORE the family distributes precisely so the distribution sees those agents as already placed --
    // they count toward their node's share and are not in its "missing" queue, so it balances the genuinely
    // unassigned remainder around them. Pinning after the fact instead leaves the distribution's own even
    // split intact and then moves agents on top of it, which overloads whichever node the pins land on.
    //
    // Deliberately does NOT touch Agent.OriginalNode -- the ledger confirms entries by matching OriginalNode,
    // and fabricating one here would make every pending entry instantly self-confirming.
    private void applyPendingAssignments(AssignmentGrid grid, string scheme)
    {
        lock (_pendingLock)
        {
            applyPendingAssignmentsLocked(grid, scheme);
        }
    }

    private void applyPendingAssignmentsLocked(AssignmentGrid grid, string scheme)
    {
        if (_pendingAssignments.Count == 0)
        {
            return;
        }

        var now = Clock();

        // Backstop only, and it no longer decides on its own whether a dispatch is still live -- the
        // dispatcher does. This covers the window between a command completing on the wire and the
        // destination's assignment row turning up in a later LoadNodeAgentState.
        var ttl = _runtime.Options.Durability.CheckAssignmentPeriod * 2;

        var nodes = grid.Nodes.ToDictionary(x => x.NodeId);
        List<Uri>? abandoned = null;

        foreach (var agent in grid.AgentsForScheme(scheme))
        {
            if (!_pendingAssignments.TryGetValue(agent.Uri, out var pending)) continue;

            // Observed running on the very node we dispatched to: the wait is over, not a pending placement.
            // reconcilePendingAssignments clears the ledger entry below.
            //
            // GH-3852: this used to skip EVERY agent with an OriginalNode, which silently excluded the whole
            // reassignment case -- an agent being moved is still listed in its source node's persisted
            // ActiveAgents, so OriginalNode is set and PendingNode was never populated. The ledger armed on a
            // ReassignAgent (see reconcilePendingAssignmentsLocked) but could never apply one, so the leader
            // re-decided the same move from scratch on every evaluation until the source's assignment row
            // finally disappeared. Now only a MATCHING node ends the wait.
            if (agent.OriginalNode != null && agent.OriginalNode.NodeId == pending.NodeId) continue;

            if (!nodes.TryGetValue(pending.NodeId, out var node))
            {
                // The destination has left the cluster, so there is no copy there we could reach even if one
                // did come up, and nothing to hold the agent to. Free it to be placed from scratch.
                (abandoned ??= []).Add(agent.Uri);
                continue;
            }

            agent.PendingNode = node;
            agent.PendingMove = pending.IsMove;

            // The node a pending move is taking the agent FROM, while that node is still here: a re-drive of
            // the move has to stop the agent there first, however invisible the copy still is (its row only
            // appears once the start it is waiting in has run).
            agent.PendingSource = pending.SourceNodeId is { } source && nodes.TryGetValue(source, out var from) ? from : null;

            // The dispatcher holds a command from the moment it is queued until its lane is done with it,
            // whatever the outcome -- that, not the clock, is when a dispatch stops being outstanding.
            //
            // GH-6925: two dispatches that are no longer outstanding need no time to turn up. A leaving destination
            // refuses the start, and a move whose source has left the cluster has nothing left to stop.
            var sourceIsGone = pending.IsMove && agent.PendingSource == null && agent.OriginalNode == null;
            agent.PendingRetryDue = !isOutstanding(agent.Uri, pending.NodeId) &&
                                    (node.IsLeaving || sourceIsGone || now - pending.SentAt >= ttl);

            // An operator's pause or explicit pin outranks a dispatch we have not managed to complete.
            // Re-placing a paused agent here would resurrect the GH-3663 class of bug where a pause is
            // undone by the very evaluation meant to carry it out. PendingNode is still set, so the pause
            // goes out as a stop aimed at the node that may be starting it.
            if (agent.IsPaused || agent.IsPinned) continue;

            // Gone unconfirmed for long enough: let the distribution decide afresh. Moving it is safe now
            // only because PendingNode above turns the move into a stop-then-start.
            // GH-6925: except to a node that may be starting it after all, for want of only an answer.
            if (agent.PendingRetryDue && (!sourceIsGone || node.IsLeaving)) continue;

            if (agent.AssignedNode?.NodeId == pending.NodeId) continue;

            node.Assign(agent);
        }

        if (abandoned != null)
        {
            foreach (var uri in abandoned) _pendingAssignments.Remove(uri);
        }
    }

    private bool isOutstanding(Uri agentUri, Guid nodeId)
    {
        var probe = PendingDispatches;
        return probe != null && probe(agentUri, out var destination) && destination == nodeId;
    }

    // Bring the pending-assignment ledger up to date with what this evaluation observed and decided. See
    // _pendingAssignments.
    private void reconcilePendingAssignments(AssignmentGrid grid, AgentCommands commands)
    {
        lock (_pendingLock)
        {
            reconcilePendingAssignmentsLocked(grid, commands);
        }
    }

    private void reconcilePendingAssignmentsLocked(AssignmentGrid grid, AgentCommands commands)
    {
        var now = Clock();

        // Confirmation: an agent observed running on the very node we assigned it to is no longer pending.
        // The grid sets Agent.OriginalNode from each node's persisted ActiveAgents, so a matching
        // OriginalNode means the destination started it and persisted the assignment row since we last
        // emitted — the only question this ledger asks. Deliberately independent of what THIS evaluation
        // decides to do with the agent: GH-3663 hit the gap where the confirming evaluation was also the
        // one detaching the agent for an operator pause (AssignedNode == null), so the delivered entry was
        // never cleared and kept suppressing the post-restart AssignAgent for a full TTL.
        if (_pendingAssignments.Count > 0)
        {
            var known = new HashSet<Uri>();

            foreach (var agent in grid.AllAgents)
            {
                known.Add(agent.Uri);

                if (agent.OriginalNode != null
                    && _pendingAssignments.TryGetValue(agent.Uri, out var delivered)
                    && delivered.NodeId == agent.OriginalNode.NodeId)
                {
                    _pendingAssignments.Remove(agent.Uri);
                }
            }

            // An agent that has left its family altogether will never be confirmed and will never be
            // re-emitted, so nothing else would ever remove it. Without this the ledger only grows.
            foreach (var uri in _pendingAssignments.Keys.Where(x => !known.Contains(x)).ToArray())
            {
                _pendingAssignments.Remove(uri);
            }
        }

        // Arm from what we are about to dispatch. There is no suppression pass here any more: the grid
        // already declined to emit anything for an agent whose start is still live on its pending node.
        foreach (var command in commands)
        {
            switch (command)
            {
                case AssignAgent assign:
                    _pendingAssignments[assign.AgentUri] =
                        new PendingAssignment(assign.Destination.NodeId, now);
                    break;

                case ReassignAgent reassign:
                    // The stop half is synchronous within the command; what we are now waiting on is the
                    // start on the node taking the agent over.
                    _pendingAssignments[reassign.AgentUri] =
                        new PendingAssignment(reassign.ActiveNode.NodeId, now, IsMove: true, SourceNodeId: reassign.OriginalNode.NodeId);
                    break;

                case StopRemoteAgent stop:
                    // A stop aimed at the very node we were waiting on ends that wait -- this is the stop
                    // TryBuildAssignmentCommand emits for a pending agent that has just been paused or
                    // detached. A stop aimed anywhere else (GH-2602 split-brain healing picks off the older
                    // of two running copies) says nothing about a dispatch still on its way.
                    if (_pendingAssignments.TryGetValue(stop.AgentUri, out var awaiting)
                        && awaiting.NodeId == stop.Destination.NodeId)
                    {
                        _pendingAssignments.Remove(stop.AgentUri);
                    }

                    break;
            }
        }
    }

    // GH-6925: the most agents in one hand-over message, so it stays far below MaxIncomingEnvelopeDataSize. Whole groups,
    // so one larger than this still goes as one.
    private const int MaxAgentsPerHandOver = 500;

    private static IEnumerable<HandOver> handOversFor(AssignmentGrid grid, NodeDestination original,
        NodeDestination active, IEnumerable<Uri> agentUris)
    {
        var groups = new List<Uri[]>();
        var count = 0;

        foreach (var group in grid.HandOverGroupsOf(agentUris))
        {
            if (count > 0 && count + group.Length > MaxAgentsPerHandOver)
            {
                yield return new HandOver(original, active, groups.ToArray());
                groups.Clear();
                count = 0;
            }

            groups.Add(group);
            count += group.Length;
        }

        if (count > 0) yield return new HandOver(original, active, groups.ToArray());
    }

    private void batchCommands(List<IAgentCommand> commands, AssignmentGrid grid)
    {
        // GH-6925: what a leaving node has to give away, it hands over itself, group by group. See HandOver.
        var leaving = grid.Nodes.Where(x => x.IsLeaving).Select(x => x.NodeId).ToHashSet();
        if (leaving.Count > 0)
        {
            var moves = commands.OfType<ReassignAgent>().Where(x => leaving.Contains(x.OriginalNode.NodeId)).ToArray();
            if (moves.Length > 0)
            {
                commands.RemoveAll(x => x is ReassignAgent move && leaving.Contains(move.OriginalNode.NodeId));

                // marten#6420: apart from what is served, and after that, like every other batch below
                foreach (var pair in moves.GroupBy(x => (x.OriginalNode, x.ActiveNode, IsBuilding: grid.IsBuilding(x.AgentUri)))
                             .OrderBy(x => x.Key.IsBuilding))
                {
                    commands.AddRange(handOversFor(grid, pair.Key.OriginalNode, pair.Key.ActiveNode,
                        pair.Select(x => x.AgentUri)));
                }
            }
        }

        // GH-3604 / D3: chunk a destination's assignments into batches of at most AgentStartBatchSize rather
        // than one mega-batch. A node cannot start thousands of daemon agents inside one reply window; with
        // WO-5's pending-assignment ledger, one chunk in flight per destination at a time is enough.
        var batchSize = Math.Max(1, _runtime.Options.Durability.AgentStartBatchSize);

        // GH-4718: stops are chunked too -- AgentStartBatchSize bounded the starts and the reassignments, but a
        // node shedding every agent it holds (a scale-down, a rolling deploy, a rebalance away) emitted ONE
        // StopRemoteAgents carrying its whole assignment: at field scale that is thousands of agent URIs and a
        // serialized envelope of several MB, which the destination refuses to read at all past
        // Options.MaxIncomingEnvelopeDataSize, and which AgentBatchTimeouts.ReplyWindowFor then makes the
        // leader wait out for days. One knob bounds all three.
        //
        // GH-3749: reassignment was the one command type never batched, so a rebalance moving thousands of
        // agents emitted thousands of individual ReassignAgent commands -- each a serial StopAgent round
        // trip against the source inside one lane. Chunked like the starts: one chunk's stops per round
        // trip, and the confirmed remainder cascades as a single AssignAgents into the destination's lane.
        //
        // GH-4886 follow-up: this used to GroupBy each command type and then List.Remove every grouped
        // command from the list one at a time -- a scan per command over a list the size of the whole
        // evaluation, with a record-equality compare per element. A fresh leader's first evaluation of a
        // cold cluster emits one AssignAgent per agent, so at the reported scale that was sixty thousand
        // removals from a sixty-thousand-entry list: the same quadratic shape as the capability scan, on
        // the same evaluation. One pass now sorts each command into its batch key and the list is rebuilt
        // rather than edited in place. The result is unchanged: a group of one, or a command type that
        // never batches, keeps its place; the batches follow in first-seen group order, starts first.
        //
        // marten#6420: what is served never shares a batch with the build of a new projection version, so that the
        // dispatcher can let every build of a node wait for it.
        var starts = new BatchGroups<(NodeDestination, bool IsBuilding)>();
        var stops = new BatchGroups<(NodeDestination, bool IsBuilding)>();
        var reassignments = new BatchGroups<(NodeDestination, NodeDestination, bool IsBuilding)>();

        foreach (var command in commands)
        {
            switch (command)
            {
                case AssignAgent assign:
                    starts.Add((assign.Destination, grid.IsBuilding(assign.AgentUri)), assign.AgentUri);
                    break;
                case StopRemoteAgent stop:
                    stops.Add((stop.Destination, grid.IsBuilding(stop.AgentUri)), stop.AgentUri);
                    break;
                case ReassignAgent reassign:
                    reassignments.Add(
                        (reassign.OriginalNode, reassign.ActiveNode, grid.IsBuilding(reassign.AgentUri)), reassign.AgentUri);
                    break;
            }
        }

        if (!starts.AnyBatch && !stops.AnyBatch && !reassignments.AnyBatch)
        {
            return;
        }

        var rebuilt = new List<IAgentCommand>(commands.Count);
        foreach (var command in commands)
        {
            var batched = command switch
            {
                AssignAgent assign => starts.IsBatched((assign.Destination, grid.IsBuilding(assign.AgentUri))),
                StopRemoteAgent stop => stops.IsBatched((stop.Destination, grid.IsBuilding(stop.AgentUri))),
                ReassignAgent reassign => reassignments.IsBatched(
                    (reassign.OriginalNode, reassign.ActiveNode, grid.IsBuilding(reassign.AgentUri))),
                _ => false
            };

            if (!batched)
            {
                rebuilt.Add(command);
            }
        }

        foreach (var ((destination, _), uris) in starts.Batches)
        {
            foreach (var chunk in uris.Chunk(batchSize)) rebuilt.Add(new AssignAgents(destination, chunk));
        }

        foreach (var ((destination, _), uris) in stops.Batches)
        {
            foreach (var chunk in uris.Chunk(batchSize)) rebuilt.Add(new StopRemoteAgents(destination, chunk));
        }

        foreach (var ((original, active, _), uris) in reassignments.Batches)
        {
            foreach (var chunk in uris.Chunk(batchSize)) rebuilt.Add(new ReassignAgents(original, active, chunk));
        }

        commands.Clear();
        commands.AddRange(rebuilt);
    }

    /// <summary>
    ///     The agent URIs of one command type keyed by batch destination, in first-seen key order. A key with a
    ///     single URI is not a batch: that command stays as it was issued.
    /// </summary>
    private sealed class BatchGroups<TKey> where TKey : notnull
    {
        private readonly List<TKey> _keys = [];
        private readonly Dictionary<TKey, List<Uri>> _uris = new();

        public bool AnyBatch { get; private set; }

        public void Add(TKey key, Uri agentUri)
        {
            if (!_uris.TryGetValue(key, out var uris))
            {
                uris = [];
                _uris[key] = uris;
                _keys.Add(key);
            }

            uris.Add(agentUri);
            AnyBatch |= uris.Count > 1;
        }

        public bool IsBatched(TKey key) => _uris.TryGetValue(key, out var uris) && uris.Count > 1;

        public IEnumerable<(TKey Key, List<Uri> Uris)> Batches
            => _keys.Select(key => (key, _uris[key])).Where(x => x.Item2.Count > 1);
    }
}