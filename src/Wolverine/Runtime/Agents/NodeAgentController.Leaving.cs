using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence;
using Wolverine.Util;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    /// <summary>
    ///     GH-6925. The marker a node publishes in its capabilities once it is leaving the cluster. Like
    ///     <see cref="WarmupRoleUri" /> it is a marker, not an agent. A leaving node also publishes that it runs no
    ///     workloads (<see cref="WorkloadsMarkerFor" />), so a leader that predates this marker moves its agents too.
    /// </summary>
    public static readonly Uri LeavingRoleUri = new("wolverine://node-role/leaving");

    private volatile bool _leaving;

    /// <summary>
    ///     GH-6925. This node is on its way out of the cluster: it starts no agents, never leads, and hands over what it
    ///     runs. There is no way back.
    /// </summary>
    internal bool IsLeaving
    {
        get => _leaving;
        set => _leaving = value;
    }

    /// <summary>
    ///     GH-6925. Lets the commands the leader has already handed out finish before it steps down, for at most the time
    ///     it is given, and drops the moves it had not begun. The runtime points this at the command dispatcher.
    /// </summary>
    internal Func<TimeSpan, Task>? QuiesceCommands { get; set; }

    // GH-6925: the longest a leader that leaves waits for the commands it handed out before it steps down
    private static readonly TimeSpan MaxQuiesceTime = 5.Seconds();

    // GH-6925: the longest the hand-overs under way get to finish once the time to begin new ones is up
    private static readonly TimeSpan MaxCloseTime = 5.Seconds();

    // GH-6925: a Stopwatch timestamp. Until then the hand-over may begin new groups; 0 before a leave began
    private long _handOverEndsAt;

    // The nodes this node saw on its last health check, stale ones left out
    private IReadOnlyList<WolverineNode> _liveNodes = [];

    private CancellationTokenSource? _leavingHeartbeat;
    private Task _leavingHeartbeatLoop = Task.CompletedTask;

    /// <summary>
    ///     GH-6925. Everything a node publishes about itself once it is leaving, instead of what it can run.
    /// </summary>
    internal static IEnumerable<Uri> LeavingCapabilities()
        => [LeavingRoleUri, WorkloadsMarkerFor(NodeWorkloads.None)!];

    /// <summary>
    ///     GH-6925. From when on a node that has not written a heartbeat counts as gone. A node that said it was leaving
    ///     and then fell silent most likely ran out of its grace period, so it is not given the benefit of the doubt a
    ///     healthy node gets: <see cref="DurabilitySettings.LeavingNodeStaleTimeout" /> instead of
    ///     <see cref="DurabilitySettings.StaleNodeTimeout" />, whichever is shorter. It writes its heartbeat several times
    ///     as often until its row is deleted, see <see cref="leavingInterval" />.
    /// </summary>
    internal DateTimeOffset StaleCutoffFor(WolverineNode node, DateTimeOffset now)
    {
        var durability = _runtime.Options.Durability;
        var timeout = durability.StaleNodeTimeout;
        var whenLeaving = durability.LeavingNodeStaleTimeout;

        return now.Subtract(node.IsLeaving && whenLeaving > TimeSpan.Zero && whenLeaving < timeout ? whenLeaving : timeout);
    }

    // Refused before anything is marked as starting, and without the start retries
    private void assertIsStaying(Uri agentUri)
    {
        if (!_leaving) return;

        throw new InvalidAgentException(
            $"Node {_runtime.Options.Durability.AssignedNodeNumber} is leaving the cluster, so it does not start agent {agentUri}.");
    }

    // A quarter of the health check period, and at least four heartbeats within LeavingNodeStaleTimeout
    private TimeSpan leavingInterval()
    {
        var durability = _runtime.Options.Durability;
        var ticks = durability.HealthCheckPollingTime.Ticks / 4;
        if (durability.LeavingNodeStaleTimeout > TimeSpan.Zero)
        {
            ticks = Math.Min(ticks, durability.LeavingNodeStaleTimeout.Ticks / 4);
        }

        return TimeSpan.FromTicks(Math.Clamp(ticks, 100.Milliseconds().Ticks, 5.Seconds().Ticks));
    }

    /// <summary>
    ///     GH-6925. A start still in flight, or one given up on (GH-6929) that has not returned yet, is in no list the
    ///     hand-over walks. Revoked here, it reverts itself whenever it returns instead of registering the agent and
    ///     writing its assignment row on a node that is leaving (GH-5747's check at the end of startAgentAsync).
    ///     The shutdown (stopAllAgentsAsync, the GH-6929 follow-up) calls it too.
    /// </summary>
    private void revokeStartsInFlight()
    {
        foreach (var agentUri in _startingAgents.Keys.Concat(_overdueStarts.Keys).Distinct().ToArray())
        {
            _stopRevocations[agentUri] = Interlocked.Increment(ref _commandSequence);
        }
    }

    // GH-6925: how long a leader that leaves still waits for the commands it handed out. Within the hand-over's own time
    private TimeSpan quiesceTime()
    {
        var endsAt = Interlocked.Read(ref _handOverEndsAt);
        if (endsAt == 0) return MaxQuiesceTime;

        var remaining = TimeProvider.System.GetElapsedTime(TimeProvider.System.GetTimestamp(), endsAt);
        return remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining < MaxQuiesceTime ? remaining : MaxQuiesceTime;
    }

    /// <summary>
    ///     GH-6925. Leave the cluster while this node still runs: publish that it is leaving, give up the leadership, and
    ///     wait until the other nodes have taken over its agents or <paramref name="timeout" /> has passed. All of it fits in
    ///     <paramref name="timeout" />: a leader's quiesce, the hand-overs, and the wait for those under way at the end.
    /// </summary>
    internal async Task LeaveAsync(TimeSpan timeout, CancellationToken token)
    {
        _leaving = true;
        revokeStartsInFlight();

        // Stopped while it was still starting: it registers as leaving, and never gets an agent
        if (!HasStartedLocalAgentWorkflowForBalancedMode) return;

        // Real elapsed time, not the application's clock: a shutdown window is real time
        var began = TimeProvider.System.GetTimestamp();

        // New groups are begun for the first part of the time. The rest is for the groups under way, which have been
        // stopped here and must still be started where they go
        var closing = timeout / 4 < MaxCloseTime ? timeout / 4 : MaxCloseTime;
        var handOverTime = timeout - closing;
        Interlocked.Exchange(ref _handOverEndsAt, began + (long)(handOverTime.TotalSeconds * Stopwatch.Frequency));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _cancellation.Token);
        linked.CancelAfter(timeout);
        token = linked.Token;

        var hadAgents = countAgentsToHandOver(null);
        var wasLeader = IsLeader;
        var nudged = false;

        try
        {
            // First, because a node whose row was deleted by its peers has to claim what it still runs. Without those rows
            // the leader would start it all elsewhere, next to the copies here
            await ensureLocalNodeRegisteredAsync(token);
            await _persistence.ReregisterNodeAsync(buildLocalNode(), token);

            startHeartbeatUntilGone();

            while (await lookAtTheClusterAsync(began, handOverTime, token))
            {
                var staying = _liveNodes.Where(x => x.NodeId != _runtime.Options.UniqueNodeId && !x.IsLeaving).ToArray();
                var done = countAgentsToHandOver(staying) == 0;

                if (!done || wasLeader && !nudged)
                {
                    await nudgeTheLeaderAsync(staying, nudged);
                    nudged = true;
                }

                if (done || !await waitForHandOversAsync(staying, began, handOverTime, token)) break;
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !_cancellation.IsCancellationRequested)
        {
            // The time is up, or the shutdown went ahead. What has not been handed over goes today's way
        }
        finally
        {
            await closeHandOversAsync(began, timeout, token);
        }

        if (hadAgents > 0)
        {
            _logger.LogInformation(
                "Node {NodeNumber} is leaving the cluster: {HandedOver} of its {Count} agents were handed over to other nodes in {Elapsed}",
                _runtime.Options.Durability.AssignedNodeNumber, hadAgents - countAgentsToHandOver(null), hadAgents,
                TimeProvider.System.GetElapsedTime(began));
        }
    }

    // A health check of its own: it loads the nodes, and steps down when this node is the leader. Waits for one already
    // running, a leader in the middle of an evaluation for instance, because that one began before this node was leaving
    private async Task<bool> lookAtTheClusterAsync(long began, TimeSpan timeout, CancellationToken token)
    {
        while (Interlocked.CompareExchange(ref _healthCheckGuard, 1, 0) != 0)
        {
            if (TimeProvider.System.GetElapsedTime(began) >= timeout) return false;
            await Task.Delay(10.Milliseconds(), token);
        }

        // Not waited for past the leave's own time, so one stuck on its database can't hold up the rest of the shutdown.
        // The guard is released once the health check itself is done, not when the leave stops waiting for it
        var check = DoHealthChecksInternalAsync();
        try
        {
            await check.WaitAsync(token);
            return true;
        }
        finally
        {
            _ = check.ContinueWith(_ => Interlocked.Exchange(ref _healthCheckGuard, 0), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>
    ///     GH-6925. The reconciliation sweep is off on a leaving node, because during a hand-over an agent is rightly not
    ///     running here for a moment. But a copy of an agent that another node took over while this one was thought dead
    ///     can't wait for the end of the hand-over: nobody is going to take it.
    /// </summary>
    private async Task settleAgentsOwnedByOthersAsync(IReadOnlyList<WolverineNode> nodes, long snapshotSequence)
    {
        var self = nodes.First(x => x.NodeId == _runtime.Options.UniqueNodeId);
        var ownedByOthers = nodes.Where(x => x != self).SelectMany(x => x.ActiveAgents).ToHashSet();
        var contested = Agents.Keys
            .Where(x => x != LeaderUri && ownedByOthers.Contains(x) && !_stoppingAgents.ContainsKey(x))
            .ToArray();

        if (contested.Length == 0) return;

        var ownerAnswers = await askOwnersWhetherTheyRunAsync(nodes, self, contested);
        foreach (var uri in contested)
        {
            await reconcileAgentAsync(nodes, self, uri, true, snapshotSequence, ownerAnswers);
        }
    }

    // Until the next look at the cluster is due. False when the time is up
    private async Task<bool> waitForHandOversAsync(WolverineNode[] staying, long began, TimeSpan timeout,
        CancellationToken token)
    {
        var waiting = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(waiting) < leavingInterval())
        {
            if (TimeProvider.System.GetElapsedTime(began) >= timeout) return false;
            if (countAgentsToHandOver(staying) == 0) return true;
            await Task.Delay(50.Milliseconds(), token);
        }

        return true;
    }

    // A group that has been stopped here must still be sent to where it goes. Bounded by what is left of the leave's
    // time: past it, today's path places it
    private async Task closeHandOversAsync(long began, TimeSpan timeout, CancellationToken token)
    {
        _handOverClosed = true;

        try
        {
            while (Volatile.Read(ref _groupsInHandOver) > 0 && TimeProvider.System.GetElapsedTime(began) < timeout)
            {
                await Task.Delay(50.Milliseconds(), token);
            }
        }
        catch (OperationCanceledException)
        {
            // The time is up, or the shutdown went ahead
        }
    }

    /// <summary>
    ///     GH-6925. The agents this node still has to get rid of. With the nodes that stay, only what one of them can
    ///     take: an agent of a projection version no other node has stops with this node, as it always did.
    ///     The durability agents are never waited for. They move like the others, but nothing stands still without them.
    /// </summary>
    private int countAgentsToHandOver(WolverineNode[]? staying)
    {
        // A start given up on (GH-6929) is neither waited for nor handed over. It was revoked when the leave began, so it
        // reverts itself whenever it returns, and the leader places the agent once this node is gone
        var candidates = Agents.Keys.Concat(_startingAgents.Keys)
            .Where(x => x != LeaderUri && x.Scheme != PersistenceConstants.AgentScheme && !_overdueStarts.ContainsKey(x))
            .Distinct()
            .ToArray();

        if (candidates.Length == 0) return Volatile.Read(ref _groupsInHandOver);
        if (staying == null) return candidates.Length;
        if (staying.Length == 0) return 0;

        var capabilities = staying.SelectMany(x => x.Capabilities).ToHashSet();
        var keys = capabilities.Select(EventSubscriptionAgentFamily.CapabilityKeyOf).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        return candidates.Count(canBeTaken) + Volatile.Read(ref _groupsInHandOver);

        bool canBeTaken(Uri uri)
        {
            if (capabilities.Contains(uri)) return true;
            if (EventSubscriptionAgentFamily.CapabilityKeyOf(uri) is { } key && keys.Contains(key)) return true;

            return _agentFamilies.TryGetValue(uri.Scheme, out var family) && family is not IStaticAgentFamily &&
                   staying.Any(x => x.Workloads.HasFlag(family.RequiredWorkload) &&
                                    !x.Capabilities.Contains(WarmupRoleUri));
        }
    }

    /// <summary>
    ///     GH-6925. The nodes to tell that this one is leaving, so they look at the cluster now instead of at their next
    ///     health check: the leader, or without one the first node in line that can lead, and all of them when that did
    ///     not produce a leader by the next round. With <see cref="LeaderSuccession.OldestFirst" /> (the default) the oldest
    ///     is asked first and whichever node takes the leadership lock first leads, as it always did. GH-6994: with
    ///     <see cref="LeaderSuccession.NewestFirst" /> the newest is asked first, and the older nodes leave the leadership to
    ///     it for a while (see <see cref="leavesTheLeadershipToANewerNode" />).
    /// </summary>
    internal static WolverineNode[] NodesToNudge(IReadOnlyList<WolverineNode> staying, bool nudgedBefore,
        LeaderSuccession succession = LeaderSuccession.OldestFirst)
    {
        var leader = staying.FirstOrDefault(x => x.IsLeader());
        if (leader != null) return [leader];

        var eligible = inLineToLead(staying, succession).ToArray();

        return nudgedBefore ? eligible : eligible.Take(1).ToArray();
    }

    // The nodes that can lead, first in line first
    private static IEnumerable<WolverineNode> inLineToLead(IEnumerable<WolverineNode> nodes, LeaderSuccession succession)
    {
        var eligible = nodes.Where(x => x.Workloads.HasFlag(NodeWorkloads.Messaging) && !x.Capabilities.Contains(WarmupRoleUri));

        return succession == LeaderSuccession.NewestFirst
            ? eligible.OrderByDescending(x => x.AssignedNodeNumber).ThenBy(x => x.NodeId)
            : eligible.OrderBy(x => x.AssignedNodeNumber).ThenBy(x => x.NodeId);
    }

    /// <summary>
    ///     GH-6994. Only with <see cref="LeaderSuccession.NewestFirst" />: whether this node leaves the leadership to the
    ///     newest node that stays, even when it is the first to notice that a leader that is leaving the cluster has let
    ///     go. In a rolling deploy this node may well be the next to go, and the leadership would move again. A leaving
    ///     node that is still recorded as the leader counts as none, since it may have let go of the lock already. For one
    ///     health check period at most (at least five seconds), in case the newest node cannot lead, but long enough for
    ///     the message that asks it to: a database control queue that has been quiet is read every five seconds. Nothing
    ///     changes when nobody is leaving: a leader that stops without leaving the cluster or dies is succeeded by whichever
    ///     node takes the lock first.
    /// </summary>
    private bool leavesTheLeadershipToANewerNode(IReadOnlyList<WolverineNode> nodes)
    {
        var self = _runtime.Options.UniqueNodeId;
        if (_runtime.Options.Durability.LeaderSuccession != LeaderSuccession.NewestFirst || IsLeader ||
            !nodes.Any(x => x.IsLeaving) || nodes.Any(x => x.IsLeader() && !x.IsLeaving) ||
            inLineToLead(nodes.Where(x => !x.IsLeaving), LeaderSuccession.NewestFirst).FirstOrDefault() is not { } newest ||
            newest.NodeId == self)
        {
            _leaderlessSince = null;
            return false;
        }

        var now = TimeProvider.GetUtcNow();
        _leaderlessSince ??= now;

        var period = _runtime.Options.Durability.HealthCheckPollingTime;
        return now - _leaderlessSince < (period > 5.Seconds() ? period : 5.Seconds());
    }

    // GH-6994. Only touched from the serialized health-check path
    private DateTimeOffset? _leaderlessSince;

    private async Task nudgeTheLeaderAsync(WolverineNode[] staying, bool nudgedBefore)
    {
        foreach (var node in NodesToNudge(staying, nudgedBefore, _runtime.Options.Durability.LeaderSuccession)
                     .Where(x => x.ControlUri != null))
        {
            try
            {
                await new MessageBus(_runtime).EndpointFor(node.ControlUri!).SendAsync(new NodeIsLeaving());
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Unable to tell node {NodeNumber} that this node is leaving", node.AssignedNodeNumber);
            }
        }
    }

    // GH-6925. The ordinary heartbeat ends as soon as the shutdown starts, long before the last agent has stopped. That
    // is too early for a node its peers give up on sooner than the others
    private async Task heartbeatUntilGoneAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var node = WolverineNode.For(_runtime.Options);
                node.LoadFactor = sampleLoad();

                // Its peers deleted the row: the health check puts it back, and what was handed over until now ends
                var existed = await _persistence.MarkHealthCheckAsync(node, token);

                // GH-7105: a long drain is no gap
                noteHeartbeatWritten();
                if (!existed) noteEjection();
                await Task.Delay(leavingInterval(), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error writing the heartbeat of a leaving node");
                await Task.Delay(leavingInterval(), CancellationToken.None);
            }
        }
    }

    /// <summary>
    ///     GH-7021. A node that stops cleanly is still alive while it drains its endpoints and stops its agents, however long
    ///     a running handler takes. Its ordinary heartbeat ends when the shutdown begins, so a drain longer than
    ///     <see cref="DurabilitySettings.StaleNodeTimeout" /> got the node ejected: the leader gave its agents away and
    ///     released its messages while it was still running one of them, and another node ran that message next to it.
    ///     This keeps writing the heartbeat until the node row is deleted at the end of <see cref="StopAsync" />.
    ///     Only in Balanced mode, once this node has joined the cluster; a leaving node (GH-6925) already does it.
    /// </summary>
    internal void KeepHeartbeatWhileStopping()
    {
        if (!HasStartedLocalAgentWorkflowForBalancedMode) return;
        startHeartbeatUntilGone();
    }

    /// <summary>
    ///     GH-7021. Stops what <see cref="KeepHeartbeatWhileStopping" /> started, for a shutdown that did not get as far as
    ///     <see cref="StopAsync" />: a node that has stopped must not go on looking alive. Does nothing once it has stopped.
    /// </summary>
    internal Task StopHeartbeatWhileStoppingAsync() => stopLeavingHeartbeatAsync();

    // Once, whichever began it: a leave (GH-6925) or a shutdown (GH-7021)
    private void startHeartbeatUntilGone()
    {
        var heartbeat = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _leavingHeartbeat, heartbeat, null) != null)
        {
            heartbeat.Dispose();
            return;
        }

        var token = heartbeat.Token;
        _leavingHeartbeatLoop = DetachedTask.Run(() => heartbeatUntilGoneAsync(token));
    }

    // Before the node row is deleted, so no heartbeat can follow it
    private async Task stopLeavingHeartbeatAsync()
    {
        var heartbeat = Interlocked.Exchange(ref _leavingHeartbeat, null);
        if (heartbeat == null) return;

        await heartbeat.CancelAsync();
#pragma warning disable VSTHRD003 // Started by LeaveAsync, and never throws
        await _leavingHeartbeatLoop;
#pragma warning restore VSTHRD003
        heartbeat.Dispose();
    }
}
