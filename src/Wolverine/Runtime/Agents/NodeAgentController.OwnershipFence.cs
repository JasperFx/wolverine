using ImTools;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.Runtime.Agents;

/// <summary>
///     GH-7105. Work that only the owner of an agent may do, and that nothing but the agent's assignment keeps a second node
///     away from
/// </summary>
internal interface IFencedByHeartbeat
{
    /// <summary>
    ///     This node may have lost the agent, and does not know yet. Forget what is only true for the owner.
    ///     <see cref="OwnershipFence.IsInDoubt" /> is already true, and stays so until <see cref="OwnershipConfirmed" />
    /// </summary>
    void OwnershipInDoubt();

    /// <summary>
    ///     The agent is still this node's. Read again what another owner may have changed meanwhile. A failure keeps the work
    ///     held, and is tried again
    /// </summary>
    Task ReloadAsync(CancellationToken cancellation);

    /// <summary>The work may go on. <see cref="OwnershipFence.IsInDoubt" /> is false again</summary>
    void OwnershipConfirmed();
}

/// <summary>
///     GH-7105. Whether this node may still count on owning one agent
/// </summary>
internal sealed class OwnershipFence : IDisposable
{
    private readonly NodeAgentController _controller;
    private volatile int _confirmedGap;

    public OwnershipFence(NodeAgentController controller, Uri agentUri, IFencedByHeartbeat owner, int confirmedGap)
    {
        _controller = controller;
        AgentUri = agentUri;
        Owner = owner;
        _confirmedGap = confirmedGap;
    }

    public Uri AgentUri { get; }
    public IFencedByHeartbeat Owner { get; }

    /// <summary>
    ///     Asked ahead of every message: two volatile reads and a look at the clock. The clock matters, because a process that
    ///     was frozen goes on with its messages before any of its timers has run
    /// </summary>
    public bool IsInDoubt => _controller.IsOwnershipInDoubt(_confirmedGap);

    /// <summary>The gap this agent was last told about, so it is told once. Only used by the confirmation loop</summary>
    internal int AnnouncedGap { get; set; }

    internal bool IsConfirmedFor(int gap) => _confirmedGap == gap;
    internal void Confirm(int gap) => _confirmedGap = gap;

    /// <summary>
    ///     This node gives the agent up. Nothing confirms it any more, so one that is in doubt stays held
    /// </summary>
    public void Dispose() => _controller.RemoveOwnershipFence(this);
}

/// <summary>
///     GH-7105. A node whose own heartbeat is older than the others put up with has to assume they gave its agents away. It may
///     have been frozen (a paused VM, a laptop's sleep, a very long GC), and what it had in memory runs on when it wakes up. An
///     agent with an <see cref="OwnershipFence" /> holds its work from that moment, until this node has written a heartbeat, the
///     others have had time to act on what they decided before it, and the assignments read from the store after that say the
///     agent is still its own.
///
///     <para>It shares its clock and its last heartbeat with GH-7104 (see NodeAgentController.OutOfTouch.cs), which is why an
///     outage of the store ends well: every node holds, no leader moves anything for that silence, and every node finds its
///     agents still its own.</para>
/// </summary>
public partial class NodeAgentController
{
    // Until when this node's last heartbeat holds, in UTC ticks. Never runs out before the first one. Written under
    // _heartbeatLock, read without it
    private long _inTouchUntil = long.MaxValue;

    // Counts the gaps. The heartbeat timer may write a heartbeat a moment after the node woke up and before a message looks at
    // the clock, so the clock alone is not enough
    private volatile int _ownershipGaps;

    // Under _heartbeatLock: the heartbeat after which the latest gap began, the latest gap that is over for every fence, and
    // whether the confirmation loop runs
    private DateTimeOffset? _gapNotedAfter;
    private int _settledGap;
    private bool _confirmingOwnership;
    private bool _usesOwnershipFences;
    private ImHashMap<Uri, OwnershipFence> _ownershipFences = ImHashMap<Uri, OwnershipFence>.Empty;

    // Test seam: the waits of the confirmation loop. On real time, not the application's clock: they give other processes time
    internal Func<TimeSpan, CancellationToken, Task> WaitToConfirmOwnership { get; set; } = Task.Delay;

    // Test seam: awaited ahead of every heartbeat, to hold a node's heartbeats back as a freeze or an outage does
    internal Func<CancellationToken, Task>? BeforeHeartbeatForTesting { get; set; }

    /// <summary>
    ///     How long this node's own heartbeat holds. One period short of <see cref="DurabilitySettings.StaleNodeTimeout" />,
    ///     like <see cref="longestOrdinaryGap" />: the work has to stop before the others give it away, not at the same moment,
    ///     and the period in between covers a slow write, clocks that are a little apart and the message that began just before.
    ///     Nothing is held for one missed heartbeat, but with a timeout under three periods the timeout itself is the limit
    /// </summary>
    private TimeSpan heartbeatHoldsFor()
    {
        var durability = _runtime.Options.Durability;
        var period = durability.HealthCheckPollingTime;
        var timeout = durability.StaleNodeTimeout;

        var holds = longestOrdinaryGap();
        if (holds > timeout && timeout > period) holds = timeout;

        // The others are quicker to give up on a node that said it is leaving, which writes its heartbeat more often
        if (_leaving && durability.LeavingNodeStaleTimeout > TimeSpan.Zero && durability.LeavingNodeStaleTimeout < timeout)
        {
            var whileLeaving = durability.LeavingNodeStaleTimeout - leavingInterval();
            if (whileLeaving < holds) holds = whileLeaving;
        }

        return holds;
    }

    // Within _heartbeatLock
    private void extendOwnership(DateTimeOffset now)
    {
        var ticks = heartbeatHoldsFor().Ticks;
        Volatile.Write(ref _inTouchUntil, ticks > long.MaxValue - now.UtcTicks ? long.MaxValue : now.UtcTicks + ticks);
    }

    // Within _heartbeatLock
    private void noteOwnershipGap(DateTimeOffset now)
    {
        if (_lastHeartbeat is not { } last || now.UtcTicks < _inTouchUntil || _gapNotedAfter == last) return;

        _gapNotedAfter = last;
        _ownershipGaps = _ownershipGaps + 1;
        startConfirmingOwnership();
    }

    internal bool IsOwnershipInDoubt(int confirmedGap)
    {
        if (_ownershipGaps != confirmedGap) return true;

        var now = TimeProvider.GetUtcNow();
        if (now.UtcTicks < Volatile.Read(ref _inTouchUntil)) return false;

        lock (_heartbeatLock)
        {
            // A heartbeat may have got in between
            if (now.UtcTicks < _inTouchUntil) return _ownershipGaps != confirmedGap;

            noteOwnershipGap(now);
            return true;
        }
    }

    /// <summary>
    ///     This application has agents with an <see cref="OwnershipFence" />. Without any, a gap is only counted
    /// </summary>
    internal void UseOwnershipFences()
    {
        lock (_heartbeatLock)
        {
            if (_usesOwnershipFences) return;
            _usesOwnershipFences = true;
            _settledGap = _ownershipGaps;
        }
    }

    /// <summary>
    ///     This node is starting <paramref name="agentUri" />. It starts in doubt when the node is just back from a gap: the
    ///     order to start it may be from before
    /// </summary>
    internal OwnershipFence FenceOwnership(Uri agentUri, IFencedByHeartbeat owner)
    {
        UseOwnershipFences();
        lock (_heartbeatLock)
        {
            var fence = new OwnershipFence(this, agentUri, owner, _settledGap) { AnnouncedGap = _settledGap };
            _ownershipFences = _ownershipFences.AddOrUpdate(agentUri, fence);
            return fence;
        }
    }

    internal void RemoveOwnershipFence(OwnershipFence fence)
    {
        lock (_heartbeatLock)
        {
            if (_ownershipFences.TryFind(fence.AgentUri, out var current) && ReferenceEquals(current, fence))
            {
                _ownershipFences = _ownershipFences.Without(fence.AgentUri);
            }
        }
    }

    // Within _heartbeatLock
    private void startConfirmingOwnership()
    {
        if (!_usesOwnershipFences || _confirmingOwnership) return;

        _confirmingOwnership = true;
        _ = DetachedTask.Run(confirmOwnershipAsync);
    }

    private OwnershipFence[] fencesInDoubt(int gap)
    {
        lock (_heartbeatLock)
        {
            return _ownershipFences.Enumerate().Select(x => x.Value).Where(x => !x.IsConfirmedFor(gap)).ToArray();
        }
    }

    private bool isInTouchSince(int gap)
    {
        lock (_heartbeatLock)
        {
            return _ownershipGaps == gap && TimeProvider.GetUtcNow().UtcTicks < _inTouchUntil;
        }
    }

    private async Task confirmOwnershipAsync()
    {
        var token = _cancellation.Token;
        var settledFor = 0;
        var failures = 0;

        while (!token.IsCancellationRequested)
        {
            var gap = _ownershipGaps;
            announceDoubt(gap);

            try
            {
                // Not left to the heartbeat timer: after an outage it can be a whole period away, and everything waits for it
                if (!isInTouchSince(gap)) await ensureLocalNodeRegisteredAsync(token);

                if (_ownershipGaps == gap)
                {
                    if (settledFor != gap && await hasOtherNodesAsync(token))
                    {
                        await WaitToConfirmOwnership(timeToSettle(), token);
                    }

                    if (isInTouchSince(gap))
                    {
                        settledFor = gap;
                        await confirmWhatIsStillOursAsync(gap, token);
                        if (isOwnershipSettled(gap)) return;
                    }
                }

                failures = 0;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // The store is still away, most likely, and the heartbeat timer and the health check report that already
                _logger.Log(++failures == 1 ? LogLevel.Information : LogLevel.Debug, e,
                    "Node {NodeNumber} could not find out yet whether its actor slots are still its own. They stay held",
                    _runtime.Options.Durability.AssignedNodeNumber);
            }

            try
            {
                await WaitToConfirmOwnership(timeBetweenAttempts(), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private TimeSpan timeBetweenAttempts()
    {
        var period = _runtime.Options.Durability.HealthCheckPollingTime;
        return period < 1.Seconds() ? period : 1.Seconds();
    }

    /// <summary>
    ///     A leader that found this node silent may have decided to give its agents away just before the heartbeat, and the new
    ///     owner writes its assignment only once it has started the agent. So the assignments are read a health check period
    ///     after the heartbeat, plus what the order can wait in a control queue that is polled
    /// </summary>
    private TimeSpan timeToSettle()
    {
        var period = _runtime.Options.Durability.HealthCheckPollingTime;
        return _runtime.Options.Transports.NodeControlEndpoint is IPolledControlEndpoint polled
            ? period + polled.MaximumPollDelay
            : period;
    }

    // With no other node there is nobody to have given anything to
    private async Task<bool> hasOtherNodesAsync(CancellationToken token)
    {
        var (nodes, _) = await _persistence.LoadNodeAgentStateAsync(token);
        return nodes.Any(x => x.NodeId != _runtime.Options.UniqueNodeId);
    }

    private void announceDoubt(int gap)
    {
        var fences = fencesInDoubt(gap).Where(x => x.AnnouncedGap != gap).ToArray();
        if (fences.Length == 0) return;

        _logger.LogWarning(
            "Node {NodeNumber} wrote no health check for a while after {LastHeartbeat}, so its {Count} actor slot(s) may have been given to other nodes. It holds their messages and reminders until it has written one and read that they are still its own",
            _runtime.Options.Durability.AssignedNodeNumber, _gapNotedAfter, fences.Length);

        foreach (var fence in fences)
        {
            fence.AnnouncedGap = gap;
            fence.Owner.OwnershipInDoubt();
        }
    }

    private async Task confirmWhatIsStillOursAsync(int gap, CancellationToken token)
    {
        var fences = fencesInDoubt(gap);
        if (fences.Length == 0) return;

        // The assignment rows decide, and they are read here: neither Agents nor the last health check's snapshot will do
        var (nodes, _) = await _persistence.LoadNodeAgentStateAsync(token);
        var selfId = _runtime.Options.UniqueNodeId;
        var now = TimeProvider.GetUtcNow();

        foreach (var fence in fences)
        {
            var uri = fence.AgentUri;
            var owner = nodes.FirstOrDefault(x => x.NodeId != selfId && x.ActiveAgents.Contains(uri));
            if (owner != null)
            {
                // The leader has yet to place what a node that is gone was running
                if (owner.LastHealthCheck >= StaleCutoffFor(owner, now)) giveUpToItsOwner(uri, owner);
                continue;
            }

            if (!nodes.Any(x => x.NodeId == selfId && x.ActiveAgents.Contains(uri)))
            {
                // Nobody's. A start still on its way here writes the row itself
                if (!isRunningHere(uri) || _stoppingAgents.ContainsKey(uri)) continue;
                if (!await claimAssignmentAsync(uri)) continue;
            }

            await fence.Owner.ReloadAsync(token);

            lock (_heartbeatLock)
            {
                // Frozen or cut off again meanwhile: what was just read says nothing any more
                if (_ownershipGaps != gap || TimeProvider.GetUtcNow().UtcTicks >= _inTouchUntil) return;
                fence.Confirm(gap);
            }

            _logger.LogInformation("Agent {AgentUri} is still assigned to node {NodeNumber}. Its held messages and reminders go on",
                uri, _runtime.Options.Durability.AssignedNodeNumber);
            fence.Owner.OwnershipConfirmed();
        }
    }

    // Now, and not when the reconciliation sweep has seen it a few times: held here, the slot stands still. Its listener may
    // even be the one the broker gives the slot's messages to. The stop hands back what is held, and leaves the owner's row alone
    private void giveUpToItsOwner(Uri uri, WolverineNode owner)
    {
        if (_stoppingAgents.ContainsKey(uri) || !Agents.ContainsKey(uri)) return;

        _logger.LogWarning(
            "Agent {AgentUri} was given to node {OwnerNodeNumber} while node {NodeNumber} was out of touch; stopping the local copy, and what it holds goes to the new owner",
            uri, owner.AssignedNodeNumber, _runtime.Options.Durability.AssignedNodeNumber);

        // Not awaited: it can take as long as a handler that is still running, and the other slots wait for this loop
        _ = DetachedTask.Run(async () =>
        {
            try
            {
                await stopAgentAsync(uri, removeAssignment: false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error stopping agent {AgentUri}, which another node owns now", uri);
            }
        });
    }

    private bool isOwnershipSettled(int gap)
    {
        lock (_heartbeatLock)
        {
            if (_ownershipGaps != gap || _ownershipFences.Enumerate().Any(x => !x.Value.IsConfirmedFor(gap))) return false;

            _settledGap = gap;
            _confirmingOwnership = false;
            return true;
        }
    }
}
