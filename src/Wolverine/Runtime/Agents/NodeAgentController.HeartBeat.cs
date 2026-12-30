using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;

namespace Wolverine.Runtime.Agents;

public record CheckAgentHealth : IAgentCommand, ISerializable
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        return runtime.Agents.DoHealthChecksAsync();
    }

    public byte[] Write()
    {
        return [];
    }

    public static object Read(byte[] bytes)
    {
        return new CheckAgentHealth();
    }
}

public partial class NodeAgentController
{
    public bool IsLeader { get; private set; }

    /// <summary>
    /// Write this node's heartbeat, wholly independent of the assignment/health-check evaluation in
    /// <see cref="DoHealthChecksAsync"/> and the agent-command drain that follows it. Runs on its own timer
    /// (<c>WolverineRuntime.writeHeartbeats</c>) so that no amount of slow command work — e.g. a leader
    /// burning remote <c>InvokeAsync&lt;AgentsStarted&gt;</c> reply timeouts while starting thousands of
    /// subscription agents — can delay the next heartbeat past <c>StaleNodeTimeout</c> and get a
    /// very-much-alive node ejected by its peers. That starvation was the D1 trigger of the
    /// projection-agent-assignment churn livelock (GH-3604): a busy leader looked dead precisely when it
    /// was doing the most work, was ejected, resurrected under a fresh node number, and the grid never
    /// recovered. Deliberately does NOT take <c>_healthCheckGuard</c>: the guard exists to serialise
    /// leadership-lease mutation inside <see cref="DoHealthChecksAsync"/>, and sharing it here would let the
    /// heartbeat inherit exactly the starvation this decoupling removes. Goes through
    /// <see cref="ensureLocalNodeRegisteredAsync"/> so that, when the assignment loop is starved, this
    /// independent loop still both writes the heartbeat AND re-registers the node's real identity if a peer
    /// deleted its row (GH-3604 / D2) — otherwise a starved-and-ejected node could never resurrect itself.
    /// </summary>
    public async Task WriteHeartbeatAsync()
    {
        if (_cancellation.IsCancellationRequested)
            return;

        try
        {
            await ensureLocalNodeRegisteredAsync(_cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // Shutting down; nothing to do.
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error writing the heartbeat for node {NodeNumber}",
                _runtime.Options.Durability.AssignedNodeNumber);
        }
    }

    public async Task<AgentCommands> DoHealthChecksAsync()
    {
        if (_cancellation.IsCancellationRequested)
            return AgentCommands.Empty;

        // Re-entrancy guard: the heartbeat loop and a CheckAgentHealth
        // message handler can call DoHealthChecksAsync concurrently.
        // Without this, two callers race on shared mutable state in
        // TryAttainLeadershipLockAsync (_lastLockIndex / _lastLockETag),
        // causing one renewal to fail and triggering a spurious stepdown.
        // Non-blocking: if a health check is already in flight, skip.
        if (Interlocked.CompareExchange(ref _healthCheckGuard, 1, 0) != 0)
            return AgentCommands.Empty;

        try
        {
            return await DoHealthChecksInternalAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _healthCheckGuard, 0);
        }
    }

    // Build a full picture of THIS node's identity as the process currently knows it: the assigned node
    // number, the capabilities captured at startup, and the agents registered on it right now. Used both to
    // refresh the heartbeat and, on a miss, to re-register the node with its real identity.
    //
    // GH-3888: capabilities under a live release embargo are withheld. _capabilities stays the captured
    // source of truth; the embargo is applied at every point the node's identity is (re)persisted, so a
    // row resurrection after a peer ejection keeps the shrunk capability set too instead of quietly
    // re-advertising an agent this node just released for failing here.
    // GH-3959: takes an already-taken load sample when the caller has one. The default monitor smooths
    // its reading across calls, so sampling twice in one heartbeat would advance that filter twice per
    // tick and make the decay rate depend on which code path ran.
    private WolverineNode buildLocalNode(double? loadFactor = null)
    {
        var node = WolverineNode.For(_runtime.Options);
        node.AssignedNodeNumber = _runtime.Options.Durability.AssignedNodeNumber;
        node.Capabilities.AddRange(_leaving
            ? LeavingCapabilities()
            : _capabilities.Where(x => !_releasedAgents.ContainsKey(x)));
        node.AssignAgents(Agents.Keys.ToArray());
        node.LoadFactor = loadFactor ?? sampleLoad();
        return node;
    }

    // GH-3604 / D2: refresh this node's heartbeat, and if its row is gone -- a peer deleted it out from
    // under a still-live node under churn -- re-register with the REAL identity (same node number, captured
    // capabilities) and restore the agent assignment rows no peer has taken over, instead of letting each
    // store blindly insert a skeleton row (fresh number, no capabilities) that drops the node out of
    // capability-matched distribution and makes the grid re-issue its whole agent universe forever.
    private async Task ensureLocalNodeRegisteredAsync(CancellationToken token)
    {
        // Hot path: MarkHealthCheckAsync only needs the node id (it is an UPDATE by id), so pass the cheap
        // skeleton and only build the full identity picture (node number, capabilities, every running agent)
        // on the rare miss. buildLocalNode enumerates every agent on the node, so calling it every heartbeat
        // would be a real cost on the thousands-of-agents nodes this whole fix is about.
        // GH-3959: the load sample rides the skeleton so capacity advertisement refreshes on EVERY
        // heartbeat — the leader must never place agents against a stale reading.
        if (BeforeHeartbeatForTesting is { } hold) await hold(token);

        var load = sampleLoad();
        var skeleton = WolverineNode.For(_runtime.Options);
        skeleton.LoadFactor = load;
        var began = TimeProvider.GetUtcNow();
        var existed = await _persistence.MarkHealthCheckAsync(skeleton, token);

        // GH-7104: also when the row is gone, the store was reached
        noteHeartbeatWritten();

        // GH-7104: a write that hung for as long as the store was away carries the time it began. To the others this node
        // would still look silent until its next heartbeat, just when they decide who came back
        if (existed && TimeProvider.GetUtcNow() - began >= _runtime.Options.Durability.HealthCheckPollingTime)
        {
            skeleton.LastHealthCheck = TimeProvider.GetUtcNow();
            existed = await _persistence.MarkHealthCheckAsync(skeleton, token);
        }

        if (existed)
        {
            // GH-6863: only after a fence whose release could not reach every database
            if (Volatile.Read(ref _pendingOutgoingReleases) != null)
            {
                await retryPendingOutgoingReleasesAsync();
            }

            return;
        }

        // GH-6925: a hand-over the leader decided on before this node was taken for gone ends here. See HandOverAsync
        noteEjection();

        // GH-6863: a peer ejected this node while it was still alive, which released its outbox rows for recovery
        // elsewhere. Stop sending what it still holds in memory before anything else
        await fenceOutboxAfterEjectionAsync();

        var node = buildLocalNode(load);
        await _persistence.ReregisterNodeAsync(node, token);

        // GH-6043: claim only what nobody owns. The ejection released this node's agents, so a peer may already be
        // running one of them under its own row; taking that row back would make the peer stop its copy while this
        // node keeps the one it had when it was ejected. A copy left to a peer is stopped here by the reconciliation
        // sweep, which sees another node owning the row.
        var agentUris = node.ActiveAgents.ToArray();
        var restored = 0;
        foreach (var agentUri in agentUris)
        {
            if (await _persistence.TryClaimAssignmentAsync(_runtime.Options.UniqueNodeId, agentUri, token))
            {
                restored++;
            }
        }

        _logger.LogWarning(
            "Node {NodeNumber} re-registered its row after it was deleted out from under a still-live node (peer ejection); restored {Count} agent assignment(s) and left {Taken} to the node(s) that took them over",
            node.AssignedNodeNumber, restored, agentUris.Length - restored);
    }

    private async Task<AgentCommands> DoHealthChecksInternalAsync()
    {
        using var activity = ShouldTraceHealthCheck()
            ? WolverineTracing.ActivitySource.StartActivity("wolverine_node_assignments")
            : null;

        // Write the health check regardless, and due to GH-1232 do an upsert. GH-3604 / D2: if our row was
        // deleted out from under us by a peer, re-register with our real identity here rather than letting
        // the store insert a capability-less skeleton with a new node number. This is also performed
        // independently by WriteHeartbeatAsync on its own timer (GH-3604 / D1); keeping it here preserves the
        // GH-2682 "we just wrote our own heartbeat, so never consider self stale on this tick" invariant for
        // the assignment evaluation below. Both writers go through the same idempotent path, so they never
        // conflict.
        await ensureLocalNodeRegisteredAsync(_cancellation.Token);

        // GH-3637 / GH-3638: before any leadership work, surface this node's OWN agents that stopped or
        // paused on a failure. Deliberately here rather than in the leader-only branch below -- the daemon
        // pauses a shard on whichever node owns it, and a follower has to be able to report its own.
        // GH-3888: the same sweep also releases agents that exhausted their local auto-restart budget,
        // and the tick first lifts any release embargo whose cooldown has lapsed. All follower-capable
        // work, for the same reason. Wrapped so a fault here can never cost this node its heartbeat or
        // its leadership lease.
        //
        // GH-6925: a leaving node restarts nothing. Whatever is wrong with an agent, it is on its way to another node.
        try
        {
            if (!_leaving)
            {
                await RestoreExpiredReleaseEmbargoesAsync();
                await ReportFailedLocalAgentsAsync();
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to report failed agents on node {NodeNumber}",
                _runtime.Options.Durability.AssignedNodeNumber);
        }

        // GH-4407: taken BEFORE the snapshot is read, so a stop stamped after it -- one this snapshot cannot
        // know about -- revokes whatever the reconciliation sweep decides from it
        var snapshotSequence = CurrentCommandSequence;

        var (nodes, restrictions) = await _persistence.LoadNodeAgentStateAsync(_cancellation.Token);

        var orphanedByDepartedRows = noteDepartedRows(nodes);

        // Check for stale nodes that are no longer writing health checks. By
        // definition we just wrote our own heartbeat above, so we must never
        // consider ourselves stale on this tick — a stale snapshot read (read
        // replica lag, snapshot isolation, GC pause between the write and the
        // read, Oracle session-TZ round-trip, an aggressive StaleNodeTimeout)
        // could otherwise fold us into staleNodes. That path crashes
        // tryStartLeadershipAsync with NRE on `self!.AssignAgents([LeaderUri])`
        // *after* IsLeader=true, the lock is held, AssumedLeadership has
        // fired, and the assignment row is written — leaving the cluster in a
        // half-elected state with no agent dispatch. See GH-2682.
        //
        // GH-7104: nor do the others count as stale for a silence this node shared with them. See findStaleNodes
        var selfNodeId = _runtime.Options.UniqueNodeId;
        var staleNodes = findStaleNodes(nodes);
        nodes = nodes.Where(x => !staleNodes.Contains(x)).ToList();

        // GH-4897: what the stale nodes were running is orphaned, not in flight anywhere, and the takeover
        // hold below must place it straight away. Captured here because the stale nodes leave the grid.
        OrphanedByStaleNodes = staleNodes.SelectMany(x => x.ActiveAgents).Concat(orphanedByDepartedRows).ToHashSet();

        // Defensive: if the snapshot didn't include our own row at all
        // (read-after-write lag against the upsert above, brand-new node still
        // propagating), inject self so downstream leader-election and
        // assignment-evaluation code can find us. We rely on the next tick to
        // pick up the persisted row with its full Capabilities / ActiveAgents.
        var selfRowIsPersisted = nodes.Any(x => x.NodeId == selfNodeId);
        if (!selfRowIsPersisted)
        {
            nodes = nodes.Concat(new[] { syntheticSelf() }).ToList();
        }

        _liveNodes = nodes;

        // The node list is final for this tick, so record the membership now -- on every node, whatever its
        // role. A follower that keeps this warm knows the cluster it inherits the moment it wins an
        // election, which is what lets a new leader tell "the old leader died" from "the cluster is still
        // coming up". Only the leader branches below act on the answer.
        var waitForNodeSetToSettle = trackMembershipAndDecideWait(nodes);

        // Do it no matter what
        await ejectStaleNodes(staleNodes);

        // GH-5601: only a Messaging node can lead, so with none alive there is no leader to notice that nothing
        // consumes the queues. Every node says it instead.
        // GH-6925: nor is there anything to report while the last nodes of a cluster are shutting down.
        if (!nodes.Any(x => x.IsLeaving))
        {
            await WarnIfNoNodeRunsMessagingAsync(nodes);
        }

        // GH-3987: node-side assigned-vs-running reconciliation, follower-capable by design — the
        // divergences it heals live on the node that has them, and the leader structurally cannot see
        // them (a row with no runner looks assigned; a runner with no row is invisible to the grid).
        // Wrapped so a fault here can never cost this node its heartbeat or its leadership lease.
        //
        // Gated on the snapshot actually containing this node's PERSISTED row. The synthetic self
        // injected above carries an empty ActiveAgents list — a deterministic fiction, not a lagging
        // reading — so the consecutive-tick threshold cannot filter it: every synthetic tick would
        // count every local agent as "running but unclaimed", and after the threshold the sweep would
        // stop copies whose claim the stale snapshot attributes elsewhere, or re-claim rows over a
        // peer's newer write. The sweep only ever compares against durable truth it has actually seen.
        try
        {
            if (selfRowIsPersisted)
            {
                await (_leaving
                    ? settleAgentsOwnedByOthersAsync(nodes, snapshotSequence)
                    : ReconcileLocalAgentsAsync(nodes, restrictions, snapshotSequence));
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error reconciling local agents on node {NodeNumber}",
                _runtime.Options.Durability.AssignedNodeNumber);
        }

        // GH-6925: a leaving node never leads. It gives the leadership up while it still runs, after letting the moves it
        // has begun finish: the next leader knows nothing of them.
        if (_leaving)
        {
            if (IsLeader)
            {
                // Within the leave's own time, so the rest of the shutdown keeps its share
                if (QuiesceCommands is { } quiesce) await quiesce(quiesceTime());
                await stepDownAsync("this node is leaving the cluster", LogLevel.Information);
            }

            return AgentCommands.Empty;
        }

        // GH-4569: a node that may not lead -- a warm-up node of a blue/green rollout, say, whose store
        // enumerates a different agent set than the serving fleet's -- does everything above (heartbeat, local
        // sweeps, ejection) and nothing below. It never contends for the lock, and if its configuration changed
        // underneath an existing lease it lets go.
        if (!_runtime.Options.Durability.CanLead)
        {
            if (IsLeader)
            {
                await stepDownAsync(_runtime.Options.Durability.NodeRole == NodeRole.Warmup
                    ? "this node is a warm-up node (Durability.NodeRole is Warmup)"
                    : !_runtime.Options.Durability.Runs(NodeWorkloads.Messaging)
                        ? "this node does not run the Messaging workload (Durability.Workloads)"
                        : "this node is not eligible for leadership (Durability.LeadershipEligible is false)");
            }

            return AgentCommands.Empty;
        }

        // Detect lost leadership: we *thought* we were the leader (from a
        // previous heartbeat tick) but our underlying advisory lock has been
        // released server-side. With the AdvisoryLock.HasLock liveness ping
        // (Layer 1) this branch is reachable; without it, the bug from
        // GH-2602 manifests as two nodes simultaneously claiming leadership.
        // Step down cleanly here, then fall through to the normal election
        // path so this same tick either re-attains the lock (if no one else
        // has taken it) or peacefully becomes a follower.
        if (IsLeader && !await _persistence.HasLeadershipLockAsync(_cancellation.Token))
        {
            await stepDownAsync("the leadership advisory lock was released server-side");
        }

        // GH-6994: with newest-first succession, an older node leaves a leaving leader's place to the newest for a while
        if (leavesTheLeadershipToANewerNode(nodes))
        {
            return AgentCommands.Empty;
        }

        // Always call TryAttainLeadershipLockAsync. If we're already leader it
        // refreshes the lease so lease-based backends (RavenDb, Cosmos) don't
        // age out and trigger a false stepdown; otherwise it's the normal
        // election attempt.
        try
        {
            if (await _persistence.TryAttainLeadershipLockAsync(_cancellation.Token))
            {
                if (IsLeader)
                {
                    await reassertLeaderRowAsync(nodes, selfRowIsPersisted);

                    return waitForNodeSetToSettle
                        ? AgentCommands.Empty
                        : await EvaluateAssignmentsAsync(nodes, restrictions);
                }

                return await tryStartLeadershipAsync(nodes, restrictions, waitForNodeSetToSettle);
            }

            if (IsLeader)
            {
                await stepDownAsync("the leadership advisory lock could not be renewed");
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            // The node is stopping; cancellation of its leadership work is expected.
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to attain a leadership lock");
        }

        return AgentCommands.Empty;
    }

    /// <summary>
    /// Reverse the local effects of <see cref="tryStartLeadershipAsync"/> when
    /// the node discovers it is no longer the leader server-side. Stops the
    /// local <see cref="NodeAgentController.LeaderUri"/> agent so this node
    /// stops dispatching <c>AssignAgent</c> / <c>ReassignAgent</c> commands,
    /// best-effort releases the persistence-layer leadership lock, and
    /// notifies observers. The caller falls through to the normal election
    /// path so a fresh leadership election happens on the same tick. See
    /// GH-2602.
    /// </summary>
    internal async Task stepDownAsync(string reason, LogLevel level = LogLevel.Warning)
    {
        _logger.Log(level,
            "Node {NodeNumber} stepping down from leadership: {Reason}. Triggering a new leadership election.",
            _runtime.Options.Durability.AssignedNodeNumber, reason);

        IsLeader = false;

        try
        {
            if (Agents.ContainsKey(LeaderUri))
            {
                await StopAgentAsync(LeaderUri);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Error stopping the local leader agent during leadership step-down on node {NodeNumber}",
                _runtime.Options.Durability.AssignedNodeNumber);
        }

        try
        {
            await _persistence.ReleaseLeadershipLockAsync();
        }
        catch (Exception e)
        {
            _logger.LogDebug(e,
                "Error trying to release the leadership lock during step-down (non-fatal)");
        }

        try
        {
            await _observer.LostLeadership();
        }
        catch (Exception e)
        {
            _logger.LogDebug(e,
                "Observer.LostLeadership threw during step-down (non-fatal)");
        }
    }

    /// <summary>
    ///     The leader's persisted assignment row is written once, at takeover, and nothing else on the leader
    ///     ever rewrites it: the heartbeat only restores rows for agents in <see cref="Agents" /> (the leader
    ///     is not one), and the reconciliation sweep leaves <see cref="LeaderUri" /> alone by design. So a
    ///     lost row stayed lost for as long as the lease lasted, with every observer that reads the table
    ///     reporting no leader while the lock was held and the leader was placing agents. Whatever took it
    ///     -- the takeover-snapshot duplicate above, an operator's delete -- the holder of the lock puts it
    ///     back on its next tick. Only ever costs a query when the row is actually missing.
    /// </summary>
    private async Task reassertLeaderRowAsync(IReadOnlyList<WolverineNode> nodes, bool selfRowIsPersisted)
    {
        if (!selfRowIsPersisted) return;

        var self = nodes.FirstOrDefault(x => x.NodeId == _runtime.Options.UniqueNodeId);
        if (self == null || self.IsLeader()) return;

        try
        {
            await _persistence.AddAssignmentAsync(_runtime.Options.UniqueNodeId, LeaderUri, _cancellation.Token);
            self.AssignAgents([LeaderUri]);

            _logger.LogWarning(
                "Node {NodeNumber} holds the leadership lock but its persisted leader assignment was missing; the assignment row has been rewritten",
                _runtime.Options.Durability.AssignedNodeNumber);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to rewrite the leader assignment row for node {NodeNumber}",
                _runtime.Options.Durability.AssignedNodeNumber);
        }
    }

    private async Task<AgentCommands> tryStartLeadershipAsync(IReadOnlyList<WolverineNode> nodes,
        AgentRestrictions restrictions, bool waitForNodeSetToSettle = false)
    {
        try
        {
            await ensureLocalNodeRegisteredAsync(_cancellation.Token);
            // If this fails, release the leadership lock!
            await _persistence.AddAssignmentAsync(_runtime.Options.UniqueNodeId, LeaderUri,
                _cancellation.Token);
        }
        catch (Exception)
        {
            await _persistence.ReleaseLeadershipLockAsync();
            throw;
        }

        IsLeader = true;
        EvaluationsSinceElection = 0;

        _logger.LogInformation("Node {NodeNumber} ({NodeId}) successfully assumed leadership",
            _runtime.Options.Durability.AssignedNodeNumber, _runtime.Options.UniqueNodeId);

        await _observer.AssumedLeadership();

        // This is important, some of the assignment logic depends on knowing what the leader is
        var self = nodes.FirstOrDefault(x => x.NodeId == _runtime.Options.UniqueNodeId);
        self!.AssignAgents([LeaderUri]);

        // The snapshot was read BEFORE the upsert above, so a predecessor that crashed inside
        // StaleNodeTimeout still shows the leader assignment on its row. The upsert just moved that row
        // here -- it is the assignment table's primary key, one owner -- so make the snapshot say so too.
        // Left in place, the grid saw the leader "running" on two nodes and the GH-2602 duplicate healer
        // stopped the copy on whichever node the store enumerated first: this one, half the time, and the
        // local stop's owner-scoped delete took the row this takeover had just written.
        foreach (var other in nodes)
        {
            if (other.NodeId != self.NodeId) other.ActiveAgents.Remove(LeaderUri);
        }

        // The pass a brand new leader would run right here is the one AssignmentSettlePeriod exists to
        // hold back: it sees the pods that happen to be up at this instant, and every later arrival costs
        // another rebalance. Leadership itself is already taken, so nothing is lost by letting the next
        // health-check tick place the agents.
        return waitForNodeSetToSettle
            ? AgentCommands.Empty
            : await EvaluateAssignmentsAsync(nodes, restrictions);
    }

    /// <summary>
    ///     Told the id of every node that has left the cluster as this node sees it: a row this node ejected as
    ///     stale, or a row that was in the previous tick's snapshot and is gone from this one (a clean shutdown,
    ///     or an ejection by a peer). The runtime points this at the command dispatcher so the departed node's
    ///     lane is abandoned rather than left waiting out a reply window nobody will ever send (PR #4537's
    ///     finding). Invoked on every node, whatever its role; only a leader has lanes with anything in them.
    /// </summary>
    internal Action<Guid>? NodeDeparted { get; set; }

    // The node rows present in the previous tick's snapshot, BEFORE stale filtering, each with the agents it
    // was running, so a departure here means the row itself is gone and what it ran is known. Only ever
    // touched from the serialized health-check path.
    private Dictionary<Guid, Uri[]> _rowsLastTick = new();

    // Returns the agents the departed rows were running: a node that shut down cleanly deleted its own row,
    // and its agents are orphans exactly as a stale node's are. GH-4897 only knew the stale ones, so a new
    // leader held a cleanly departed predecessor's agents back for a takeover evaluation they did not need
    // -- paid on every leader change of every rolling deploy.
    private HashSet<Uri> noteDepartedRows(IReadOnlyList<WolverineNode> nodes)
    {
        var current = nodes.ToDictionary(x => x.NodeId, x => x.ActiveAgents.ToArray());
        var orphaned = new HashSet<Uri>();

        foreach (var (departed, itsAgents) in _rowsLastTick)
        {
            if (current.ContainsKey(departed)) continue;

            foreach (var uri in itsAgents) orphaned.Add(uri);
            noteNodeDeparted(departed);
        }

        _rowsLastTick = current;
        return orphaned;
    }

    private void noteNodeDeparted(Guid nodeId)
    {
        if (nodeId == _runtime.Options.UniqueNodeId) return;

        try
        {
            NodeDeparted?.Invoke(nodeId);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error handling the departure of node {NodeId}", nodeId);
        }
    }

    // The node ids seen on the previous health-check tick, and the timestamps that bound the current wait.
    // Only ever touched from the serialized health-check path.
    private HashSet<Guid> _knownNodes = [];
    private DateTimeOffset? _lastNodeJoin;
    private DateTimeOffset? _waitingSince;

    /// <summary>
    ///     Record this tick's cluster membership and answer whether the leader should hold its assignment
    ///     pass back until the node set stops changing. See
    ///     <see cref="DurabilitySettings.AssignmentSettlePeriod" /> for why, and
    ///     <see cref="DurabilitySettings.MaxAssignmentSettleTime" /> for the cap that keeps a cluster which
    ///     never goes quiet from never being assigned. The wait also ends the moment
    ///     <see cref="DurabilitySettings.AssignmentSettleNodeCount" /> nodes are live. A node leaving is
    ///     never waited out -- its agents are running nowhere.
    /// </summary>
    private bool trackMembershipAndDecideWait(IReadOnlyList<WolverineNode> nodes)
    {
        // GH-6925: a node that says it is leaving has departed as far as this is concerned, its agents have to move now
        var current = nodes.Where(x => !x.IsLeaving).Select(x => x.NodeId).ToHashSet();
        var joined = current.Count(x => !_knownNodes.Contains(x));
        var departed = _knownNodes.Count(x => !current.Contains(x));
        _knownNodes = current;

        var settlePeriod = _runtime.Options.Durability.AssignmentSettlePeriod;
        if (settlePeriod <= TimeSpan.Zero)
        {
            return false;
        }

        if (departed > 0)
        {
            endWait();
            return false;
        }

        var expectedNodes = _runtime.Options.Durability.AssignmentSettleNodeCount;
        if (expectedNodes > 0 && current.Count >= expectedNodes)
        {
            endWait();
            return false;
        }

        var now = TimeProvider.GetUtcNow();

        if (joined > 0)
        {
            _lastNodeJoin = now;
            _waitingSince ??= now;
        }

        if (_lastNodeJoin is null || _waitingSince is null)
        {
            return false;
        }

        if (now - _lastNodeJoin.Value >= settlePeriod)
        {
            endWait();
            return false;
        }

        var cap = _runtime.Options.Durability.MaxAssignmentSettleTime;
        var waited = now - _waitingSince.Value;
        if (cap > TimeSpan.Zero && waited >= cap)
        {
            _logger.LogInformation(
                "Node {NodeNumber} is assigning agents without waiting for the node set to settle; the cluster has kept changing for {Waited} (MaxAssignmentSettleTime)",
                _runtime.Options.Durability.AssignedNodeNumber, waited);

            endWait();
            return false;
        }

        _logger.LogDebug(
            "Node {NodeNumber} is holding agent assignment back for {Waited} while the node set settles; {Joined} node(s) joined on this tick",
            _runtime.Options.Durability.AssignedNodeNumber, waited, joined);

        return true;
    }

    private void endWait()
    {
        _lastNodeJoin = null;
        _waitingSince = null;
    }

    // GH-3604 / D1: consecutive stale-observation counts per node id, used to add hysteresis to the
    // destructive DeleteAsync. Only the observing node mutates it, from the serialized health-check path.
    private readonly Dictionary<Guid, int> _staleObservations = new();

    private async Task ejectStaleNodes(IReadOnlyList<WolverineNode> staleNodes)
    {
        // A node that is no longer stale on this tick resets its streak, so only a *sustained* absence ejects.
        var staleIds = staleNodes.Select(x => x.NodeId).ToHashSet();
        foreach (var recovered in _staleObservations.Keys.Where(id => !staleIds.Contains(id)).ToArray())
        {
            _staleObservations.Remove(recovered);
        }

        var threshold = Math.Max(1, _runtime.Options.Durability.StaleNodeEjectionThreshold);

        // Leader protection: only a node that currently holds the leadership lock may destroy another node's
        // row when that node is the current leader. A follower that merely sees the leader as stale must not
        // wipe it — the freed advisory lock lets a follower attain leadership through the normal election
        // path, and that confirmed new leader ejects the old row on a later tick. This prevents a transient
        // blip from destroying a live leader's row, ownership, and assignments.
        var holdsLeadership = await _persistence.HasLeadershipLockAsync(_cancellation.Token);

        // GH-3698: only the nodes actually deleted below get a DormantNodeEjected record. Reporting the whole
        // stale list wrote one for every node the checks here deliberately SPARE -- this node itself, a
        // leader a follower may not evict, and above all a node inside the GH-3604 hysteresis window. So a
        // node that blipped stale for one tick and recovered was recorded as ejected while still heartbeating,
        // which is exactly the contradiction reported: an "ejected" record alongside a fresh health_check.
        var ejected = new List<WolverineNode>();

        // As per GH-1116, don't delete yourself!
        foreach (var staleNode in staleNodes.Where(x => x.AssignedNodeNumber != _runtime.DurabilitySettings.AssignedNodeNumber))
        {
            var count = (_staleObservations.TryGetValue(staleNode.NodeId, out var previous) ? previous : 0) + 1;
            _staleObservations[staleNode.NodeId] = count;

            // Hysteresis: routing to the node already stopped this tick (it is filtered out of the assignment
            // grid upstream); wait for N consecutive observations before the irreversible delete.
            if (count < threshold)
            {
                _logger.LogDebug(
                    "Node {NodeId} (assigned node number {NodeNumber}) has missed its health check since {LastHealthCheck}; stale observation {Count} of {Threshold} before it is ejected",
                    staleNode.NodeId, staleNode.AssignedNodeNumber, staleNode.LastHealthCheck, count, threshold);
                continue;
            }

            if (staleNode.IsLeader() && !holdsLeadership)
            {
                continue;
            }

            await _persistence.DeleteAsync(staleNode.NodeId, staleNode.AssignedNodeNumber);

            // GH-6864: and in every ancillary store (with its tenant databases), so those rows come back at
            // ejection like the main database's do instead of waiting on each database's orphan sweep. Best-effort.
            await releaseEjectedNodeElsewhereAsync(staleNode.AssignedNodeNumber);

            _staleObservations.Remove(staleNode.NodeId);
            ejected.Add(staleNode);

            // Its row is gone from here on, so the next snapshot would report it anyway; saying so now spares
            // whatever is parked in its lane one more tick of waiting on a node that is not there.
            noteNodeDeparted(staleNode.NodeId);

            // GH-4852. This is the whole crash-recovery story for everything the dead node was holding -- the
            // delete above also releases every inbox and outbox envelope it owned -- and until now it was the
            // one link in that chain with no log line. Agents starting, orphan releases and inbox recovery all
            // log; the ejection that triggers them did not.
            _logger.LogWarning(
                "Ejected stale node {NodeId} (assigned node number {NodeNumber}) after {Count} consecutive missed health checks; its last health check was at {LastHealthCheck}. Its node record has been deleted and every inbox and outbox envelope it owned has been released for recovery",
                staleNode.NodeId, staleNode.AssignedNodeNumber, count, staleNode.LastHealthCheck);
        }

        if (ejected.Count != 0)
        {
            await _observer.StaleNodes(ejected);
        }
    }

    // GH-6863. The databases whose outbox rows this node could not release after its last outbox fence, retried on
    // every heartbeat until they are all done. Null when there is nothing to retry
    private IReadOnlyList<IMessageStore>? _pendingOutgoingReleases;

    /// <summary>
    ///     GH-6863. This node found its row gone: a peer ejected it while it was alive (a long pause, a frozen VM), and
    ///     the ejection released its inbox and outbox rows for recovery on other nodes. Two steps, in this order:
    ///     <list type="number">
    ///         <item>
    ///             Raise <see cref="DurabilitySettings.OutboxFence" />, so every durable sending agent drops the
    ///             envelopes it was handed before now instead of sending them. Another node may already have recovered
    ///             and sent them.
    ///         </item>
    ///         <item>
    ///             Release this node's outbox rows in every database (<c>owner_id = 0</c>). That covers the dropped
    ///             envelopes whose rows were written after the ejection, which nobody released: recovery sends them
    ///             once. Rows another node already claimed or sent are not this node's any more and are untouched.
    ///         </item>
    ///     </list>
    ///     The release comes after the raise so that no envelope can be dropped with a row the release missed. The node
    ///     then re-registers as before.
    /// </summary>
    private async Task fenceOutboxAfterEjectionAsync()
    {
        var settings = _runtime.DurabilitySettings;
        var fence = Interlocked.Increment(ref settings.OutboxFence);

        _logger.LogWarning(
            "Node {NodeNumber} was ejected by its peers while it was still running, which released its outbox envelopes for recovery on other nodes. It drops the outgoing envelopes it was still holding in memory (outbox fence {Fence}) and releases its outbox rows, so each of those messages is sent by recovery instead of a second time from here",
            settings.AssignedNodeNumber, fence);

        await releaseOutgoingOwnershipAsync(null);
    }

    private Task retryPendingOutgoingReleasesAsync()
    {
        var pending = Interlocked.Exchange(ref _pendingOutgoingReleases, null);
        return pending == null ? Task.CompletedTask : releaseOutgoingOwnershipAsync(pending);
    }

    private async Task releaseOutgoingOwnershipAsync(IReadOnlyList<IMessageStore>? only)
    {
        try
        {
            // Null for a substituted runtime in unit tests
            var stores = _runtime.Stores;
            if (stores == null) return;

            var failed = await stores.ReleaseOutgoingOwnershipAsync(_runtime.DurabilitySettings.OutgoingOwnerId, only,
                _logger);
            if (failed.Count != 0)
            {
                Interlocked.Exchange(ref _pendingOutgoingReleases, failed);
            }
        }
        catch (Exception e)
        {
            // Never expected: the release is best-effort per database and reports its failures
            _logger.LogError(e, "Error releasing the outbox rows of node {NodeNumber} after it was ejected",
                _runtime.DurabilitySettings.AssignedNodeNumber);
        }
    }

    private async Task releaseEjectedNodeElsewhereAsync(int nodeNumber)
    {
        try
        {
            // Null for a substituted runtime in unit tests
            var stores = _runtime.Stores;
            if (stores == null) return;

            await stores.ReleaseOwnershipOfEjectedNodeAsync(nodeNumber, _logger);
        }
        catch (Exception e)
        {
            // Never expected (the release is best-effort per database), but it must not cost the health check
            _logger.LogWarning(e,
                "Error releasing the envelopes of ejected node number {NodeNumber} outside the main database; the orphaned message sweeps will release them",
                nodeNumber);
        }
    }

    public void CancelHeartbeatChecking()
    {
        _cancellation.Cancel();
    }
}
