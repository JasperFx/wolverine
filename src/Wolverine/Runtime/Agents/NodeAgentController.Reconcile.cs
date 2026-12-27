using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Transports;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    // GH-3987: consecutive-tick observation streaks for local assignment discrepancies, keyed by agent
    // Uri. Only touched from the serialized health-check path. An entry is removed the moment the
    // discrepancy is no longer observed, so only a SUSTAINED mismatch is ever acted on — anything
    // legitimately in flight (a start racing its assignment row, a stop racing its row delete) clears
    // itself within a tick.
    private readonly Dictionary<Uri, int> _reconcileObservations = new();

    /// <summary>
    ///     GH-3987: the node-side assigned-vs-running reconciliation sweep. Runs on every node on every
    ///     health-check tick, independently of leadership. Compares what the durable assignment table
    ///     says this node owns against what is actually registered here, and heals both directions of
    ///     divergence the leader structurally cannot see:
    ///     <list type="bullet">
    ///         <item>an agent whose row says this node owns it but which is not registered here at all —
    ///         the "assigned but not running" wedge — is started;</item>
    ///         <item>an agent running here that no durable row accounts for is stopped if another live
    ///         node owns the durable claim and runs the agent (this copy is split-brain residue the GH-2602
    ///         healer cannot see, since it only compares durable rows), takes the row over if the owner
    ///         answers that it does not run the agent (GH-6892), or is re-claimed by restoring this node's
    ///         row if nobody owns it.</item>
    ///     </list>
    ///     The existing local sweep (<see cref="ReportFailedLocalAgentsAsync" />) covers agents that are
    ///     registered but wedged/paused; this one covers registration-vs-table divergence.
    ///
    ///     <para>The caller must only pass a snapshot that contains this node's PERSISTED row.
    ///     <c>DoHealthChecksInternalAsync</c> injects a synthetic self (empty ActiveAgents) when a lagging
    ///     read omits it, and skips this sweep on those ticks — a fabricated empty claim list is not a
    ///     transient the consecutive-tick threshold can filter, and acting on it would stop or re-claim
    ///     agents against state that was never real.</para>
    ///
    ///     <para>GH-4407: every action is decided from a snapshot, so each one defers to anything newer. A
    ///     stop stamped after <paramref name="snapshotSequence" /> wins over a start or a restored claim, a
    ///     start already in flight here is never started again, a stopped orphan leaves the owner's row where
    ///     it is, and a restored claim only takes a row nobody owns. Actions per tick are capped by
    ///     <see cref="DurabilitySettings.MaxLocalAgentReconciliationsPerTick" />.</para>
    /// </summary>
    internal async Task ReconcileLocalAgentsAsync(IReadOnlyList<WolverineNode> nodes, AgentRestrictions restrictions,
        long snapshotSequence)
    {
        var threshold = _runtime.Options.Durability.LocalAgentReconciliationThreshold;
        if (threshold <= 0)
        {
            return;
        }

        var self = nodes.FirstOrDefault(x => x.NodeId == _runtime.Options.UniqueNodeId);
        if (self == null)
        {
            // Snapshot lag; there is nothing trustworthy to compare against on this tick
            return;
        }

        var claimed = self.ActiveAgents.Where(x => x != LeaderUri).ToHashSet();
        var running = Agents.Keys.Where(x => x != LeaderUri).ToHashSet();
        var paused = restrictions.FindPausedAgentUris().ToHashSet();

        var mismatches = new List<(Uri Uri, bool RunningNotClaimed)>();

        foreach (var uri in running)
        {
            if (claimed.Contains(uri)) continue;
            if (_stoppingAgents.ContainsKey(uri)) continue;

            mismatches.Add((uri, true));
        }

        foreach (var uri in claimed)
        {
            if (running.Contains(uri)) continue;
            if (_stoppingAgents.ContainsKey(uri)) continue;

            // GH-4407: a start already in flight here is not missing -- it registers the moment it lands
            if (_startingAgents.ContainsKey(uri)) continue;

            // An agent this node released for failing here must not be dragged back by its own stale
            // row, an operator's pause outranks the row, and a row for a scheme this deployment cannot
            // run (blue/green) is a peer's business.
            if (_releasedAgents.ContainsKey(uri)) continue;
            if (paused.Contains(uri)) continue;
            if (!_agentFamilies.ContainsKey(uri.Scheme)) continue;

            mismatches.Add((uri, false));
        }

        // Streak accounting: reset anything that healed on its own, then only act on discrepancies
        // observed for `threshold` consecutive ticks.
        var current = mismatches.Select(x => x.Uri).ToHashSet();
        foreach (var recovered in _reconcileObservations.Keys.Where(x => !current.Contains(x)).ToArray())
        {
            _reconcileObservations.Remove(recovered);
        }

        var ready = new List<(Uri Uri, bool RunningNotClaimed, int Streak)>();
        foreach (var (uri, runningNotClaimed) in mismatches)
        {
            var count = (_reconcileObservations.TryGetValue(uri, out var previous) ? previous : 0) + 1;
            _reconcileObservations[uri] = count;

            if (count >= threshold)
            {
                ready.Add((uri, runningNotClaimed, count));
            }
        }

        if (ready.Count == 0)
        {
            return;
        }

        // GH-4407: bounded per tick. Whatever the cap defers keeps its streak, which keeps growing, so ordering
        // by streak means a deferred divergence goes ahead of newer ones on the next tick instead of starving.
        var cap = _runtime.Options.Durability.MaxLocalAgentReconciliationsPerTick;
        var ordered = ready.OrderByDescending(x => x.Streak).ToList();
        var actions = cap > 0 && ordered.Count > cap ? ordered.Take(cap).ToList() : ordered;

        if (actions.Count < ordered.Count)
        {
            _logger.LogInformation(
                "Node {NodeNumber} is reconciling {Count} agent(s) this tick and deferring {Deferred} to the next (MaxLocalAgentReconciliationsPerTick)",
                _runtime.Options.Durability.AssignedNodeNumber, actions.Count, ordered.Count - actions.Count);
        }

        // GH-6892: one presence query per owning node for every local copy about to be stopped because a peer owns
        // its row, so the decision below can tell an owner that runs the agent from one that only holds the row
        var ownerAnswers = await askOwnersWhetherTheyRunAsync(nodes, self,
            actions.Where(x => x.RunningNotClaimed).Select(x => x.Uri));

        foreach (var (uri, runningNotClaimed, _) in actions)
        {
            _reconcileObservations.Remove(uri);

            try
            {
                await reconcileAgentAsync(nodes, self, uri, runningNotClaimed, snapshotSequence, ownerAnswers);
            }
            catch (Exception e)
            {
                // One agent's failure must not take down the sweep; a failed start is already counted
                // and escalated by the _failedStarts / release machinery.
                _logger.LogError(e, "Error reconciling agent {AgentUri} on node {NodeNumber}", uri,
                    _runtime.Options.Durability.AssignedNodeNumber);
            }
        }
    }

    private async Task reconcileAgentAsync(IReadOnlyList<WolverineNode> nodes, WolverineNode self, Uri uri,
        bool runningNotClaimed, long snapshotSequence, IReadOnlyDictionary<Uri, bool> ownerAnswers)
    {
        var nodeNumber = _runtime.Options.Durability.AssignedNodeNumber;

        if (!runningNotClaimed)
        {
            _logger.LogWarning(
                "Agent {AgentUri} is durably assigned to node {NodeNumber} but is not running here; starting it",
                uri, nodeNumber);

            // GH-4407: through the revocation guard, so a stop that landed after this snapshot was read wins
            await StartAgentGuardedAsync(uri, snapshotSequence);
            return;
        }

        // A stop that landed after the snapshot has already changed the picture this decision was made from
        if (isRevokedSince(uri, snapshotSequence))
        {
            return;
        }

        var owner = nodes.FirstOrDefault(x => x.NodeId != self.NodeId && x.ActiveAgents.Contains(uri));

        // GH-6892: the row says the owner has the agent, and it answered that it does not run it -- a shard the
        // daemon stopped on ProgressionOutOfOrder stays registered there and keeps the row, but it is not running
        // and nothing restarts it. Stopping this copy would leave the agent running nowhere. Take the row for the
        // copy that is running instead; the owner's own sweep then finds its dead copy unclaimed, asks this node,
        // and stops it. An owner that runs the agent, or did not answer, keeps the row as before.
        if (owner != null && ownerAnswers.TryGetValue(uri, out var ownerRunsIt) && !ownerRunsIt)
        {
            // The presence query awaited, so check again for a stop that landed meanwhile, and that this copy is
            // still the running one
            if (isRevokedSince(uri, snapshotSequence) || !isRunningHere(uri))
            {
                return;
            }

            _logger.LogWarning(
                "Agent {AgentUri} is running on node {NodeNumber}, but its durable assignment belongs to node {OwnerNodeNumber}, which reports that it is not running it; moving the assignment to this node instead of stopping the running copy",
                uri, nodeNumber, owner.AssignedNodeNumber);

            await upsertAssignmentAsync(uri);
            return;
        }

        if (owner != null)
        {
            _logger.LogWarning(
                "Agent {AgentUri} is running on node {NodeNumber} but its durable assignment belongs to node {OwnerNodeNumber}; stopping the local copy",
                uri, nodeNumber, owner.AssignedNodeNumber);

            // GH-4407: the row is the owner's claim, so this stop must leave it where it is
            await stopAgentAsync(uri, removeAssignment: false);
            return;
        }

        _logger.LogWarning(
            "Agent {AgentUri} is running on node {NodeNumber} with no durable assignment row anywhere; restoring this node's claim",
            uri, nodeNumber);

        // GH-4407: only if it is still unowned. A peer may have claimed it since the snapshot was read, and an
        // upsert here would take the row out from under that peer.
        if (!await claimAssignmentAsync(uri))
        {
            _logger.LogInformation(
                "Agent {AgentUri} was claimed by another node before node {NodeNumber} could restore its own claim; leaving the row to its owner",
                uri, nodeNumber);
        }
    }

    // GH-6892: bounds each presence query on the health-check path, which is serialized, so an owner that is slow
    // to answer cannot hold up this node's tick for a whole reply window
    internal static readonly TimeSpan MinimumPresenceQueryTimeout = TimeSpan.FromSeconds(5);

    // GH-7011: room for the work at both ends on top of the two poll delays: the query's own poll and handling, the
    // reply's write and the requester's handling
    private static readonly TimeSpan PresenceQuerySlack = TimeSpan.FromSeconds(2);

    /// <summary>
    ///     GH-7011: the reply window for a <see cref="QueryAgentPresence" /> to a peer. The fixed five seconds GH-6892
    ///     chose is shorter than a round trip over a polled control endpoint: database control messaging polls every
    ///     five seconds once its queue has been quiet (GH-4321), so the query can wait up to five seconds for the
    ///     peer to read it and the reply up to five more for this node to read it. A live peer that answered every
    ///     time still timed out, and because the health-check tick (its interval plus the timeout) lines up with the
    ///     poll cycles, it timed out on every tick: a shard stopped on ProgressionOutOfOrder was never restarted.
    ///     Over a polled control endpoint the window is both poll delays plus some slack; anywhere else it stays at
    ///     five seconds.
    /// </summary>
    internal TimeSpan PresenceQueryTimeout => PresenceQueryTimeoutFor(_runtime.Options.Transports.NodeControlEndpoint);

    internal static TimeSpan PresenceQueryTimeoutFor(Endpoint? controlEndpoint)
    {
        if (controlEndpoint is not IPolledControlEndpoint polled)
        {
            return MinimumPresenceQueryTimeout;
        }

        // Every node shares the control transport, so this node's own poll delay stands for the peer's as well
        var roundTrip = polled.MaximumPollDelay + polled.MaximumPollDelay + PresenceQuerySlack;
        return roundTrip > MinimumPresenceQueryTimeout ? roundTrip : MinimumPresenceQueryTimeout;
    }

    // GH-6892: whether this node has a copy of the agent that is running in the sense QueryAgentPresence answers
    // for (see AllRunningAgentUris), so a shard Stopped on a failure does not count
    private bool isRunningHere(Uri uri) => Agents.TryGetValue(uri, out var agent) && agent.Status != JasperFx.AgentStatus.Stopped;

    /// <summary>
    ///     GH-6892: ask the node that owns each agent's row whether it actually runs the agent, for the local copies
    ///     that are running here but whose row another node owns. The answer only says something when the owner
    ///     replies: an owner that times out or fails is left out, and the caller keeps the old behaviour for it.
    ///     Batched to one query per owner.
    /// </summary>
    private async Task<IReadOnlyDictionary<Uri, bool>> askOwnersWhetherTheyRunAsync(IReadOnlyList<WolverineNode> nodes,
        WolverineNode self, IEnumerable<Uri> uris)
    {
        var answers = new Dictionary<Uri, bool>();

        var byOwner = uris
            .Where(isRunningHere)
            .Select(uri => (Uri: uri, Owner: nodes.FirstOrDefault(x => x.NodeId != self.NodeId && x.ActiveAgents.Contains(uri))))
            .Where(x => x.Owner?.ControlUri != null)
            .GroupBy(x => x.Owner!.NodeId);

        foreach (var group in byOwner)
        {
            var owner = group.First().Owner!;
            var asked = group.Select(x => x.Uri).ToArray();

            try
            {
                var report = await _runtime.Agents.InvokeAsync<AgentPresenceReport>(
                    new NodeDestination(owner.NodeId, owner.ControlUri!), new QueryAgentPresence(asked),
                    PresenceQueryTimeout);

                if (report == null)
                {
                    continue;
                }

                var running = report.Running.ToHashSet();
                foreach (var uri in asked)
                {
                    answers[uri] = running.Contains(uri);
                }
            }
            catch (Exception e)
            {
                _logger.LogDebug(e,
                    "Node {OwnerNodeNumber} did not answer whether it runs {Count} agent(s) whose assignment it owns; node {NodeNumber} leaves those rows to it",
                    owner.AssignedNodeNumber, asked.Length, _runtime.Options.Durability.AssignedNodeNumber);
            }
        }

        return answers;
    }
}
