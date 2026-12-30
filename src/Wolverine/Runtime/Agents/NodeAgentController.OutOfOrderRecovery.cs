using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    // GH-6892: how many times this node restarts one shard the daemon stopped on ProgressionOutOfOrder once it has
    // confirmed that no other node runs it, before it leaves the shard alone for an operator. Reset only after the
    // shard has run cleanly for DurabilitySettings.TransientFailureRestartMaxBackoff, like the transient budget.
    private const int MaxOrphanedOutOfOrderRestarts = 3;

    // GH-6892: restarts of shards stopped on ProgressionOutOfOrder, per agent, since the shard last ran cleanly.
    // Only touched from the serialized health-check path.
    private readonly Dictionary<Uri, (int Attempts, DateTimeOffset LastRestartAt)> _outOfOrderRestarts = new();

    // GH-6892: agents whose out-of-order restart budget is spent, so that is logged once per episode
    private readonly HashSet<Uri> _reportedOutOfOrderBudgetSpent = new();

    private sealed record OutOfOrderCandidate(Uri Uri, IAgent Agent, ShardFailure Failure);

    // GH-6892: an out-of-order shard that has since run cleanly for the backoff ceiling gets a fresh budget
    private void clearOutOfOrderRestartsOnceRunningCleanly(Uri agentUri)
    {
        if (_outOfOrderRestarts.TryGetValue(agentUri, out var restarted)
            && TimeProvider.GetUtcNow() - restarted.LastRestartAt >= _runtime.Options.Durability.TransientFailureRestartMaxBackoff)
        {
            _outOfOrderRestarts.Remove(agentUri);
            _reportedOutOfOrderBudgetSpent.Remove(agentUri);
        }
    }

    /// <summary>
    ///     GH-6892: restart local shards the daemon stopped on <see cref="ShardFailureCategory.ProgressionOutOfOrder" />
    ///     once no other node is running them.
    ///
    ///     <para>That failure means two processes were on the same shard, so <see cref="canSelfHeal" /> refuses to
    ///     restart it: a restart while the other copy runs adds a third. But the refusal outlives the other copy. When
    ///     the other copy has been stopped -- by the reconciliation sweep, a reassignment, or a process that went away --
    ///     nothing restarts this one, and the leader sends no command because the agent's row has not moved. The shard
    ///     stays stopped until the next deployment.</para>
    ///
    ///     <para>So a restart is made here only when every live peer has answered a presence query and none of them
    ///     runs the agent or is starting it, and no peer's assignment row claims it (that row is the reconciliation sweep's business). A
    ///     peer that does not answer leaves the shard alone for this tick. Each shard gets
    ///     <see cref="MaxOrphanedOutOfOrderRestarts" /> attempts, spaced like the transient-failure restarts, and every
    ///     attempt is logged.</para>
    /// </summary>
    private async Task restartOrphanedOutOfOrderShardsAsync(List<OutOfOrderCandidate> candidates, long sweepSequence)
    {
        var now = TimeProvider.GetUtcNow();
        var nodeNumber = _runtime.Options.Durability.AssignedNodeNumber;

        var due = new List<OutOfOrderCandidate>();
        foreach (var candidate in candidates)
        {
            var attempts = _outOfOrderRestarts.TryGetValue(candidate.Uri, out var state) ? state.Attempts : 0;
            if (attempts >= MaxOrphanedOutOfOrderRestarts)
            {
                if (_reportedOutOfOrderBudgetSpent.Add(candidate.Uri))
                {
                    _logger.LogError(
                        "Agent {AgentUri} on node {NodeNumber} stopped on ProgressionOutOfOrder again after {Attempts} restarts with no other node running it. It will be left alone until it is restarted by hand.",
                        candidate.Uri, nodeNumber, attempts);
                }

                continue;
            }

            // Measured from the failure, which a shard that failed again after a restart reports anew. The wait gives
            // whatever else is happening to the shard -- the other copy's stop, the reconciliation sweep moving the
            // row -- a tick or more to settle first, and grows per attempt like the transient-failure restarts.
            if (now - candidate.Failure.OccurredAt < transientRestartDelayFor(attempts))
            {
                continue;
            }

            due.Add(candidate);
        }

        if (due.Count == 0)
        {
            return;
        }

        NodeAgentState? cluster;
        try
        {
            cluster = await _persistence.LoadNodeAgentStateAsync(_cancellation.Token);
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Error loading node state while checking for other copies of shards stopped on ProgressionOutOfOrder on node {NodeNumber}",
                nodeNumber);
            return;
        }

        if (cluster?.Nodes == null)
        {
            return;
        }

        var selfId = _runtime.Options.UniqueNodeId;

        // GH-7104: after an outage, a peer that could not write its heartbeat either is still asked. It may well run the agent
        var staleTime = lastInTouch(now).Subtract(_runtime.Options.Durability.StaleNodeTimeout);
        var peers = cluster.Nodes.Where(x => x.NodeId != selfId && x.LastHealthCheck >= staleTime).ToArray();

        // A peer that holds the row either runs the agent, or is the reconciliation sweep's business: the copy that
        // runs takes the row, and the owner's sweep stops its own dead copy
        due = due.Where(x => !peers.Any(p => p.ActiveAgents.Contains(x.Uri))).ToList();
        if (due.Count == 0)
        {
            return;
        }

        // A peer that cannot be asked could be running it
        if (peers.Any(x => x.ControlUri == null))
        {
            return;
        }

        var asked = due.Select(x => x.Uri).ToArray();
        AgentPresenceReport?[] reports;
        try
        {
            reports = await Task.WhenAll(peers.Select(peer => _runtime.Agents.InvokeAsync<AgentPresenceReport>(
                new NodeDestination(peer.NodeId, peer.ControlUri!), new QueryAgentPresence(asked),
                PresenceQueryTimeout)));
        }
        catch (Exception e)
        {
            _logger.LogDebug(e,
                "Not every node answered whether it runs {Count} shard(s) stopped on ProgressionOutOfOrder on node {NodeNumber}; leaving them alone this time",
                asked.Length, nodeNumber);
            return;
        }

        if (reports.Any(x => x == null))
        {
            return;
        }

        // GH-7103: a peer that is still starting the shard, or has queued it, has no assignment row for it yet and does not
        // run it, but is about to. A peer before 7.5 doesn't say
        var elsewhere = reports.SelectMany(x => x!.Running.Concat(x.Starting ?? [])).ToHashSet();

        foreach (var candidate in due)
        {
            if (elsewhere.Contains(candidate.Uri))
            {
                continue;
            }

            // The presence queries awaited, so the registration may have moved on meanwhile
            if (!Agents.TryGetValue(candidate.Uri, out var registered) || !ReferenceEquals(registered, candidate.Agent)
                || _stoppingAgents.ContainsKey(candidate.Uri))
            {
                continue;
            }

            var attempt = (_outOfOrderRestarts.TryGetValue(candidate.Uri, out var previous) ? previous.Attempts : 0) + 1;
            _outOfOrderRestarts[candidate.Uri] = (attempt, now);

            _logger.LogWarning(
                "Agent {AgentUri} on node {NodeNumber} is stopped on ProgressionOutOfOrder, and no other node is running it; restarting it (attempt {Attempt} of {MaxAttempts}). Failure: {Failure}",
                candidate.Uri, nodeNumber, attempt, MaxOrphanedOutOfOrderRestarts, candidate.Failure);

            try
            {
                if (await evictAndRestartGuardedAsync(candidate.Uri, candidate.Agent, sweepSequence)
                    && candidate.Agent is EventSubscriptionAgent subscription)
                {
                    subscription.NotifyRestarted(
                        $"Restarted after ProgressionOutOfOrder with no other copy running (attempt {attempt} of {MaxOrphanedOutOfOrderRestarts}): {candidate.Failure.Message}");
                }
            }
            catch (Exception e)
            {
                // Counted in _failedStarts by StartAgentAsync, which is what the GH-3970 release path acts on
                _logger.LogError(e, "Error restarting agent {AgentUri} after ProgressionOutOfOrder", candidate.Uri);
            }
        }
    }
}
