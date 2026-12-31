using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Agents;

/// <summary>
///     GH-7104. While the message store cannot be reached, no node can write its heartbeat. The first one to get through
///     again used to find all others silent for longer than <see cref="DurabilitySettings.StaleNodeTimeout" />, and a leader
///     started all of their agents on itself, next to the copies that were still running.
///
///     <para>So a node that could not write its own heartbeat for a while reads nothing into the silence of the others during
///     that time. It judges them as of its last heartbeat before the gap, for one health check round, in which they can write
///     theirs. What it knew by then still holds: a node that had been silent for too long before the gap stays gone.</para>
///
///     <para>The same goes for a node that was frozen itself. It says nothing about who leads: the leadership lock is checked
///     on every health check, gap or not, so a former leader that wakes up steps down all the same.</para>
/// </summary>
public partial class NodeAgentController
{
    // The heartbeat timer and the health check both write heartbeats, and so does every start of an agent. Whichever gets
    // through first notes the gap, and it stays noted until a health check has given the others their round
    private readonly object _heartbeatLock = new();

    // This node's last heartbeat that reached the store. Null until its first
    private DateTimeOffset? _lastHeartbeat;

    // The last heartbeat before the gap. Null when there was none, or the others have had their round
    private DateTimeOffset? _outOfTouchSince;

    // Null until the first health check after the gap, which is when the round begins
    private DateTimeOffset? _othersHaveUntil;

    /// <summary>
    ///     How long this node may go without a heartbeat of its own before it stops trusting the silence of the others.
    ///     Another node may have written its last one up to a health check period before this node did, so with a gap one
    ///     period short of <see cref="DurabilitySettings.StaleNodeTimeout" /> it can look stale for no other reason than the
    ///     gap. Never less than two periods: missing one heartbeat is nothing out of the ordinary.
    /// </summary>
    private TimeSpan longestOrdinaryGap()
    {
        var period = _runtime.Options.Durability.HealthCheckPollingTime;
        var untilOthersLookStale = _runtime.Options.Durability.StaleNodeTimeout - period;

        return untilOthersLookStale > period * 2 ? untilOthersLookStale : period * 2;
    }

    private void noteHeartbeatWritten()
    {
        var now = TimeProvider.GetUtcNow();
        lock (_heartbeatLock)
        {
            noteGap(now);
            noteOwnershipGap(now);
            _lastHeartbeat = now;
            extendOwnership(now);
        }
    }

    // Within the lock
    private void noteGap(DateTimeOffset now)
    {
        if (_lastHeartbeat is not { } last || now - last < longestOrdinaryGap()) return;

        // A second gap before the others have had a whole round starts the round again, but what counts is still the
        // moment before the first
        _outOfTouchSince ??= last;
        _othersHaveUntil = null;
    }

    /// <summary>
    ///     As of when this health check judges the silence of the other nodes: <paramref name="now" />, or this node's last
    ///     heartbeat before a gap the others have not had time to recover from.
    /// </summary>
    private DateTimeOffset silenceCountsUntil(DateTimeOffset now)
    {
        lock (_heartbeatLock)
        {
            // Also here, because the store can stop answering, or this node freeze, between its heartbeat and its look at
            // the others
            noteGap(now);
            noteOwnershipGap(now);

            if (_outOfTouchSince is not { } since) return now;

            _othersHaveUntil ??= now + _runtime.Options.Durability.HealthCheckPollingTime;
            if (now < _othersHaveUntil) return since;

            _outOfTouchSince = null;
            _othersHaveUntil = null;
            return now;
        }
    }

    // The same moment, for whoever only wants to know and does not begin or end the round
    private DateTimeOffset lastInTouch(DateTimeOffset now)
    {
        lock (_heartbeatLock)
        {
            if (_outOfTouchSince is { } since) return since;
            return _lastHeartbeat is { } last && now - last >= longestOrdinaryGap() ? last : now;
        }
    }

    private WolverineNode[] findStaleNodes(IReadOnlyList<WolverineNode> nodes)
    {
        var selfNodeId = _runtime.Options.UniqueNodeId;
        var now = TimeProvider.GetUtcNow();
        var asOf = silenceCountsUntil(now);

        // A node that said it was leaving is judged as before: one that falls silent has most likely been killed
        var staleNodes = nodes
            .Where(x => x.NodeId != selfNodeId && x.LastHealthCheck < StaleCutoffFor(x, x.IsLeaving ? now : asOf))
            .ToArray();

        if (asOf != now)
        {
            var spared = nodes.Count(x => x.NodeId != selfNodeId && x.LastHealthCheck < StaleCutoffFor(x, now)) -
                         staleNodes.Length;
            if (spared > 0)
            {
                _logger.LogWarning(
                    "Node {NodeNumber} could not write its own health check for a while after {LastHeartbeat}, so it does not take {Count} other node(s) for gone that were silent in the same time. They have one health check round to write theirs",
                    _runtime.Options.Durability.AssignedNodeNumber, asOf, spared);
            }
        }

        return staleNodes;
    }
}
