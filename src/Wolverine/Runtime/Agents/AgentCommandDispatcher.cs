using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Util;

namespace Wolverine.Runtime.Agents;

/// <summary>
///     Executes the agent commands the leader's assignment evaluation produces, on a <b>persistent lane per
///     destination node</b>: serial within a lane, concurrent across lanes, and never blocking the loop that
///     produced the commands.
///
///     <para>GH-3698. This replaced two earlier shapes, each of which had the same flaw in a different place.
///     Originally the drain was strictly serial across the whole cluster, so a node slow to start its share
///     held up every other node — cluster-wide start concurrency was capped at one node's
///     <c>MaxAgentStartParallelism</c> no matter how many nodes existed. Laning each <i>wave</i> by
///     destination fixed that, but left head-of-line blocking <i>between</i> waves: the pump awaited one
///     wave at a time, so a wave holding an <c>AssignAgents</c> aimed at a node that had just been removed
///     blocked on its <c>30s + chunkSize</c> reply window (or <c>AssignAgent</c>'s 60s acknowledgement) while
///     the re-targets to the surviving nodes queued up behind it and never ran. That regressed seven
///     leadership-takeover tests.</para>
///
///     <para>Lanes are therefore long-lived and independent: a lane wedged on a dead node drains nothing but
///     its own queue, and the agents it was carrying are free to be re-issued to a healthy node on the next
///     evaluation, into a different lane, immediately.</para>
/// </summary>
internal class AgentCommandDispatcher : IAsyncDisposable
{
    // Guid.Empty is the shared lane for every command that names no single destination. Those keep the
    // strictly-serial behaviour the whole drain used to have.
    private static readonly Guid SharedLane = Guid.Empty;

    private readonly Func<IAgentCommand, CancellationToken, Task<AgentCommands?>> _executor;
    private readonly ILogger _logger;
    private readonly CancellationToken _cancellation;

    // GH-6925: a hand-over has a lane per pair of nodes. It runs for as long as the leaving node paces it, and the
    // hand-overs to its other destinations must not wait for it. Every other command has only the one node.
    private readonly record struct LaneKey(Guid Node, Guid HandsOverTo = default);

    private readonly ConcurrentDictionary<LaneKey, Lane> _lanes = new();

    // GH-6925: latched when this node gives up the leadership because it is leaving
    private volatile bool _quiescing;

    // Commands queued or executing right now. An evaluation that re-emits work already in flight must not
    // queue it again -- the pending-assignment ledger only suppresses re-emission for its TTL, and a lane
    // busy with slow starts can outlive that easily.
    private readonly ConcurrentDictionary<IAgentCommand, byte> _queued = new();

    // The agents a start is queued or in flight for, and the node each was sent to. Suppression has to
    // happen at this level as well as per command, because successive evaluations re-chunk the unstarted
    // remainder differently, so two chunks naming overlapping agents are not equal as commands.
    //
    // Keyed on the DESTINATION as well as the agent, deliberately: an agent whose node went away has to be
    // free to move immediately, and a re-target is a different instruction, not a duplicate of the one in
    // flight. Keying on the agent alone strands it for as long as the doomed in-flight copy takes to time
    // out. Same semantics as NodeAgentController's pending-assignment ledger.
    private readonly ConcurrentDictionary<Uri, Guid> _inFlight = new();

    // GH-3852: the agents a reassignment is MOVING, and the node each is moving to. Deliberately separate
    // from _inFlight, because Enqueue must never consult this one: a reassignment carries a stop for the
    // agent's current node, and dropping it because a start is already pending is exactly the two-copies bug
    // StartedAgentsOf's comment guards against. This exists only so the leader's pending-assignment ledger
    // can tell that a move it already dispatched is still executing.
    //
    // Without it a pending reassignment falls back to the ledger's TTL backstop -- 2 x CheckAssignmentPeriod,
    // 60s by default -- which a batch's own reply window trivially outlives (AgentBatchTimeouts.ReplyWindowFor
    // is over 50 minutes at 100 agents), so the leader would resume re-deciding the move long before the
    // command it is waiting on had any chance to finish.
    private readonly ConcurrentDictionary<Uri, Guid> _moving = new();

    // GH-4901: starts a lane has handed to its node (no longer withdrawable), and queued starts a reassignment
    // took off a lane, which that lane skips. _claims orders a lane taking a start up against a withdrawal.
    private readonly object _claims = new();
    private readonly Dictionary<Uri, Guid> _starting = new();
    private readonly HashSet<(Uri Agent, Guid Lane)> _withdrawn = [];

    // Starts a lane has handed to its node at some point, by (agent, node). A later start for the same pair is
    // a RE-DRIVE -- the leader re-sending a start whose assignment row has not surfaced yet -- and the agent
    // may well be running there already, so a reassignment must stop it at the source rather than withdraw
    // the queued re-drive as if nothing had ever run (found by the laned fleet_chaos_soak). Cleared when a
    // move or stop away from that node executes.
    private readonly HashSet<(Uri Agent, Guid Node)> _handedOver = [];

    // GH-3781: latched by DisposeAsync so a lane stops picking work up. Completing a channel writer does
    // NOT discard what is already buffered -- ReadAsync keeps handing it out -- so without this, shutdown
    // executed every command still queued for a node that had already gone, one reply window at a time.
    private volatile bool _disposing;

    /// <summary>
    ///     How long <see cref="DisposeAsync" /> will wait on a single lane before giving up on it. A lane
    ///     that honours the cancellation token unwinds in microseconds; this only exists so that a future
    ///     non-cancellable await inside a command can never again wedge <c>IHost.StopAsync()</c>. Settable
    ///     for tests.
    /// </summary>
    internal static TimeSpan LaneShutdownTimeout { get; set; } = 5.Seconds();

    /// <summary>
    ///     marten#6420. Whether an agent only builds a new projection version next to the one that is served. What a lane
    ///     has to do for those waits for everything else in that lane. A node that comes in with a new version gets its
    ///     share of the build before it gets what the node it replaces served, and the served agents must not wait for
    ///     that whole build to be started: until they run, readers see nothing new.
    /// </summary>
    internal Func<Uri, bool> IsBuilding { get; init; } = _ => false;

    internal AgentCommandDispatcher(
        Func<IAgentCommand, CancellationToken, Task<AgentCommands?>> executor,
        ILogger logger,
        CancellationToken cancellation)
    {
        _executor = executor;
        _logger = logger;
        _cancellation = cancellation;
    }

    /// <summary>
    ///     Number of live lanes. Exposed for tests and diagnostics.
    /// </summary>
    internal int LaneCount => _lanes.Count;

    /// <summary>
    ///     The agents a start is currently queued or in flight for. Exposed for tests.
    /// </summary>
    internal IReadOnlyDictionary<Uri, Guid> InFlightAgents => _inFlight;

    /// <summary>
    ///     Each lane's command currently handed to the executor, if any, and how many are queued behind it.
    ///     Lets a test drive the lanes deterministically. Exposed for tests.
    /// </summary>
    internal IEnumerable<(Guid Destination, IAgentCommand? Executing, int Queued)> LaneStates
        => _lanes.Select(pair => (pair.Key.Node, pair.Value.Executing, Volatile.Read(ref pair.Value.Queued)));

    /// <summary>
    ///     Is a start for this agent still queued or executing, and if so against which node? This is the
    ///     leader's "confirmed or failed" signal: an entry lives from the moment a command is queued until its
    ///     lane has finished with it, however it finished. GH-3698 — the pending-assignment ledger holds an
    ///     agent on its destination for exactly as long as this says the dispatch is still outstanding, rather
    ///     than for a fixed TTL that a wave of slow starts trivially outlives.
    /// </summary>
    //
    // A pending MOVE answers ahead of a start still in flight for the same agent: the move supersedes that
    // start (its stop is queued behind it), and the ledger entry the leader is asking about is the move's
    // destination. Answering the start's node instead made the move look lost the moment its TTL lapsed,
    // and a long start outlives the TTL routinely (found by the laned fleet_chaos_soak).
    public bool TryFindPendingDestination(Uri agentUri, out Guid nodeId)
        => _moving.TryGetValue(agentUri, out nodeId) || _inFlight.TryGetValue(agentUri, out nodeId);

    /// <summary>
    ///     Queue a command for its destination's lane, unless equivalent work is already queued or running.
    ///     Never blocks on execution.
    /// </summary>
    public void Enqueue(IAgentCommand command)
    {
        if (_cancellation.IsCancellationRequested || _disposing) return;
        if (_quiescing && MovedAgentsOf(command) != null) return;

        if (withdrawQueuedStarts(command) is not { } remaining) return;
        command = remaining;

        var destination = command.DestinationNodeId ?? SharedLane;

        var starting = StartedAgentsOf(command);
        if (starting.Length > 0)
        {
            var fresh = starting
                .Where(uri => !(_inFlight.TryGetValue(uri, out var pending) && pending == destination))
                .ToArray();

            if (fresh.Length == 0)
            {
                return;
            }

            if (fresh.Length != starting.Length)
            {
                // Only a batch can be narrowed to a subset; a single-agent AssignAgent is all-or-nothing and
                // would have been dropped above.
                command = command is AssignAgents batch
                    ? new AssignAgents(batch.Destination, fresh)
                    : command;
            }
        }

        // Command types without value equality fall back to reference equality and are simply never
        // collapsed, which is the old behaviour.
        if (!_queued.TryAdd(command, 0))
        {
            return;
        }

        foreach (var uri in StartedAgentsOf(command)) _inFlight[uri] = destination;

        // Keyed on the node the agents are moving TO, which for a reassignment is not this command's lane --
        // the lane is the SOURCE (see ReassignAgent.DestinationNodeId).
        var moving = MovedAgentsOf(command);
        if (moving != null)
        {
            foreach (var uri in moving.Value.Agents) _moving[uri] = moving.Value.Destination;
        }

        var lane = laneFor(command is HandOver handOver
            ? new LaneKey(destination, handOver.ActiveNode.NodeId)
            : new LaneKey(destination));
        Interlocked.Increment(ref lane.Queued);
        if (!lane.TryQueue(command, AgentsOf(command), IsBuilding))
        {
            Interlocked.Decrement(ref lane.Queued);
            // The lane is closed (shutdown). Let go of the claims so nothing is suppressed by a command that
            // will never run.
            release(command, destination);
        }
    }

    /// <summary>
    ///     GH-4901. A reassignment runs in its SOURCE node's lane so its stop lands behind any start still queued
    ///     there. A start that is only queued has not run anywhere, though, so moving it needs no stop -- and
    ///     waiting in the source lane held the move behind that node's whole backlog. Such starts are taken off
    ///     the source (its lane skips them) and sent straight to the destination's lane; only what the source has
    ///     already begun starting stays in the reassignment. Null when nothing is left of it.
    /// </summary>
    private IAgentCommand? withdrawQueuedStarts(IAgentCommand command)
    {
        if (MovedAgentsOf(command) is not { } move || command.DestinationNodeId is not { } source)
        {
            return command;
        }

        Uri[] withdrawn;
        lock (_claims)
        {
            withdrawn = move.Agents
                .Where(uri => _inFlight.TryGetValue(uri, out var owner) && owner == source && !_starting.ContainsKey(uri)
                              && !_handedOver.Contains((uri, source)))
                .ToArray();

            foreach (var uri in withdrawn)
            {
                _inFlight.TryRemove(uri, out _);
                _withdrawn.Add((uri, source));
            }
        }

        if (withdrawn.Length == 0)
        {
            return command;
        }

        var (original, active) = command switch
        {
            ReassignAgent one => (one.OriginalNode, one.ActiveNode),
            ReassignAgents many => (many.OriginalNode, many.ActiveNode),
            HandOver many => (many.OriginalNode, many.ActiveNode),
            _ => throw new InvalidOperationException($"Unexpected reassignment {command}")
        };

        Enqueue(withdrawn.Length == 1 ? new AssignAgent(withdrawn[0], active) : new AssignAgents(active, withdrawn));

        if (command is HandOver handOver) return handOver.Without(withdrawn);

        var rest = AgentUriSet.Missing(move.Agents, withdrawn);
        return rest.Length switch
        {
            0 => null,
            1 => new ReassignAgent(rest[0], original, active),
            _ => new ReassignAgents(original, active, rest)
        };
    }

    // GH-4901: a start command less whatever a reassignment withdrew from it while it was queued, marked as
    // handed to the node so it can no longer be withdrawn. Null if nothing is left to start.
    //
    // An agent a NEWER start owns elsewhere is not claimed. A start queued for a node that has since gone (the
    // leader re-targets its agents the moment the node leaves the snapshot) reaches its lane long after a
    // newer start for the same agent was queued elsewhere and overwrote _inFlight; claiming it here anyway
    // overwrote the live start's _starting entry, and releasing it afterwards removed that entry, so the live
    // start looked merely queued to the next reassignment, which withdrew it and started the agent a second
    // time (found by the laned fleet_chaos_soak). An agent with NO _inFlight entry is still claimed: a
    // withdrawal clears the entry and relies on its re-enqueue to restore it, and that re-enqueue can be
    // collapsed as a duplicate of a start already queued here, leaving the only queued start for the agent
    // without an entry -- skipping it then strands the agent on a pending move no command will ever land.
    private IAgentCommand? claimStarts(IAgentCommand command, Guid destination)
    {
        var agents = StartedAgentsOf(command);
        if (agents.Length == 0)
        {
            return command;
        }

        Uri[] owned;
        lock (_claims)
        {
            owned = agents
                .Where(uri => !_withdrawn.Remove((uri, destination)))
                .Where(uri => !(_inFlight.TryGetValue(uri, out var owner) && owner != destination))
                .ToArray();

            foreach (var uri in owned)
            {
                _starting[uri] = destination;
                _handedOver.Add((uri, destination));
            }
        }

        if (owned.Length == agents.Length)
        {
            return command;
        }

        return owned.Length switch
        {
            0 => null,
            _ when command is AssignAgents batch => new AssignAgents(batch.Destination, owned),
            _ => command
        };
    }

    private void releaseStarts(IAgentCommand? claimed, Guid destination)
    {
        if (claimed == null) return;

        lock (_claims)
        {
            foreach (var uri in StartedAgentsOf(claimed))
            {
                if (_starting.TryGetValue(uri, out var owner) && owner == destination) _starting.Remove(uri);
            }
        }
    }

    /// <summary>
    ///     The agents a command would START somewhere. Deliberately only the first-time placements: a
    ///     <see cref="ReassignAgent" /> or <see cref="ReassignAgents" /> also stops the agents on their
    ///     previous node, so suppressing one because a start is already pending would drop that stop, and
    ///     the stop commands are not starts at all.
    /// </summary>
    internal static Uri[] StartedAgentsOf(IAgentCommand command) => command switch
    {
        AssignAgent assign => [assign.AgentUri],
        AssignAgents batch => batch.AgentIds,
        _ => []
    };

    /// <summary>
    ///     GH-3852: the agents a command is MOVING and the node they are moving to, or null for anything that
    ///     is not a reassignment. Feeds <see cref="_moving" /> only — never <see cref="Enqueue" />'s
    ///     suppression, for the reason given on <see cref="StartedAgentsOf" />.
    /// </summary>
    internal static (Uri[] Agents, Guid Destination)? MovedAgentsOf(IAgentCommand command) => command switch
    {
        ReassignAgent reassign => ([reassign.AgentUri], reassign.ActiveNode.NodeId),
        ReassignAgents batch => (batch.AgentUris, batch.ActiveNode.NodeId),
        HandOver batch => (batch.AgentUris, batch.ActiveNode.NodeId),
        _ => null
    };

    /// <summary>
    ///     Every agent a command is about, whatever it does with it.
    /// </summary>
    internal static Uri[] AgentsOf(IAgentCommand command) => command switch
    {
        StopRemoteAgent stop => [stop.AgentUri],
        StopRemoteAgents batch => batch.AgentIds,
        _ => MovedAgentsOf(command)?.Agents ?? StartedAgentsOf(command)
    };

    private void release(IAgentCommand command, Guid destination)
    {
        _queued.TryRemove(command, out _);

        foreach (var uri in StartedAgentsOf(command))
        {
            // Only clear an entry this command still owns. A re-target queued while this command was running
            // has already overwritten it, and releasing that would let the re-target be issued twice.
            if (_inFlight.TryGetValue(uri, out var owner) && owner == destination)
            {
                _inFlight.TryRemove(uri, out _);
            }
        }

        // Same "only clear what this command still owns" rule, against the move's own destination rather
        // than the lane key.
        var moving = MovedAgentsOf(command);
        if (moving != null)
        {
            foreach (var uri in moving.Value.Agents)
            {
                if (_moving.TryGetValue(uri, out var owner) && owner == moving.Value.Destination)
                {
                    _moving.TryRemove(uri, out _);
                }
            }
        }

        // A move or a stop that has run at its node means the agent is no longer running there, so a later
        // start for it on that node is a first start again, not a re-drive.
        (Guid Node, Uri[]? Agents) stoppedAt = command switch
        {
            ReassignAgent one => (one.OriginalNode.NodeId, [one.AgentUri]),
            ReassignAgents many => (many.OriginalNode.NodeId, many.AgentUris),
            HandOver many => (many.OriginalNode.NodeId, many.AgentUris),
            StopRemoteAgent one => (one.Destination.NodeId, [one.AgentUri]),
            StopRemoteAgents many => (many.Destination.NodeId, many.AgentIds),
            _ => (Guid.Empty, null)
        };

        if (stoppedAt.Agents != null)
        {
            lock (_claims)
            {
                foreach (var uri in stoppedAt.Agents) _handedOver.Remove((uri, stoppedAt.Node));
            }
        }
    }

    private Lane laneFor(LaneKey key)
    {
        // GetOrAdd's factory can run more than once under contention, so the worker is started through a
        // Lazy inside the Lane rather than by the factory itself.
        var lane = _lanes.GetOrAdd(key, _ => new Lane());
        lane.Start(this, key.Node);
        return lane;
    }

    /// <summary>
    ///     The node behind <paramref name="nodeId" /> has left the cluster -- ejected as stale, or gone from the
    ///     node table on its own -- so nothing queued or executing in its lane can succeed any more. Everything
    ///     queued is dropped, the executing command is cancelled, and the lane is removed so a node that comes
    ///     back under the same id gets a fresh one.
    ///
    ///     <para>Without this a reassignment whose SOURCE had been killed sat in that node's lane for its whole
    ///     reply window -- <c>AgentBatchTimeouts.ReplyWindowFor</c>, twenty-five minutes at a batch of fifty --
    ///     because a dead node answers neither the stop nor the presence polls, and for all of that time the
    ///     leader's pending-assignment ledger held the agents as "moving", so nothing re-placed them. Ejection
    ///     had already freed the dead node's agents in the grid after about a minute; this makes the lane agree.
    ///     The shape mlh758 found in PR #4537.</para>
    /// </summary>
    public void AbandonLane(Guid nodeId)
    {
        if (nodeId == SharedLane) return;

        // GH-6925: a hand-over is lost with either of its nodes
        foreach (var key in _lanes.Keys.Where(x => x.Node == nodeId || x.HandsOverTo == nodeId).ToArray())
        {
            abandonLane(key);
        }
    }

    private void abandonLane(LaneKey key)
    {
        if (!_lanes.TryRemove(key, out var lane)) return;

        var nodeId = key.Node;
        lane.Queue.Writer.TryComplete();
        while (lane.TryTake(out var abandoned))
        {
            Interlocked.Decrement(ref lane.Queued);
            release(abandoned, nodeId);
        }

        // Whatever the lane's executing command claimed is released by its own finally once the cancellation
        // unwinds it. The hand-over record is this node's alone, and the node is gone.
        if (key.HandsOverTo == Guid.Empty)
        {
            lock (_claims)
            {
                _handedOver.RemoveWhere(x => x.Node == nodeId);
                _withdrawn.RemoveWhere(x => x.Lane == nodeId);
            }
        }

        lane.Abandon();

        _logger.LogInformation(
            "Abandoned the agent command lane for departed node {NodeId}; anything it was still working on will be re-evaluated",
            key.HandsOverTo == Guid.Empty ? nodeId : key.HandsOverTo);
    }

    /// <summary>
    ///     GH-6925. This node is about to give up the leadership because it is leaving, and the next leader knows nothing
    ///     of what is on its way here. Moves that have not begun are dropped, the next leader decides on those afresh.
    ///     What has begun, and the starts, get <paramref name="timeout" /> to finish.
    /// </summary>
    public async Task QuiesceAsync(TimeSpan timeout)
    {
        _quiescing = true;

        var started = TimeProvider.System.GetTimestamp();
        while (_lanes.Values.Any(x => x.Executing != null || Volatile.Read(ref x.Queued) > 0) &&
               TimeProvider.System.GetElapsedTime(started) < timeout && !_cancellation.IsCancellationRequested)
        {
            await Task.Delay(50.Milliseconds());
        }
    }

    private async Task runLaneAsync(Lane lane, Guid destination)
    {
        var token = lane.Token;

        while (!_cancellation.IsCancellationRequested && !_disposing && !lane.Abandoned)
        {
            IAgentCommand command;
            try
            {
                command = await lane.TakeAsync(token);

                // Executing first, so the lane never looks idle while it holds a command
                lane.Executing = command;
                Interlocked.Decrement(ref lane.Queued);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ChannelClosedException)
            {
                return;
            }

            // GH-3781: completing the writer wakes this read with whatever is still buffered, so the
            // shutdown latch has to be re-checked HERE and not only in the loop condition. Anything
            // still queued when the node is going down is work for a cluster this node is leaving.
            if (_disposing)
            {
                release(command, destination);
                lane.Executing = null;
                return;
            }

            // GH-6925: see QuiesceAsync
            if (_quiescing && MovedAgentsOf(command) != null)
            {
                release(command, destination);
                lane.Executing = null;
                continue;
            }

            var claimed = claimStarts(command, destination);
            if (claimed == null)
            {
                // Every agent in it was withdrawn and re-targeted while it was queued
                release(command, destination);
                lane.Executing = null;
                continue;
            }

            lane.Executing = claimed;

            try
            {
                var cascaded = await _executor(claimed, token);
                if (cascaded != null && !lane.Abandoned)
                {
                    // Route a cascade back through Enqueue rather than executing it here, so it lands in the
                    // lane of the node it actually targets -- e.g. ReassignAgent runs in the source node's
                    // lane (GH-3749) and cascades an AssignAgent that belongs in the destination's lane.
                    foreach (var next in cascaded) Enqueue(next);
                }
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested || lane.Abandoned)
            {
                return;
            }
            catch (Exception e)
            {
                // A failure must cost this one command and nothing else. Before GH-3698 any exception -- most
                // realistically a TimeoutException from a chunk that outran its reply window -- unwound out
                // of the drain and DISCARDED every command still queued for every other node.
                _logger.LogError(e, "Error trying to execute agent command {Command} against node {NodeId}",
                    command, command.DestinationNodeId);
            }
            finally
            {
                // In-flight ownership first: a start whose claim is gone but whose ownership is not would look
                // queued, and a reassignment could withdraw it without stopping the copy that just came up.
                release(command, destination);
                releaseStarts(claimed, destination);
                lane.Executing = null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposing = true;

        foreach (var pair in _lanes)
        {
            pair.Value.Queue.Writer.TryComplete();

            // Abandon whatever is still buffered rather than executing it on the way out. Each of these
            // would otherwise cost its own reply window -- AgentBatchTimeouts.ReplyWindowFor(50) is 25.5
            // minutes -- and they are aimed at a cluster this node is in the middle of leaving.
            while (pair.Value.TryTake(out var abandoned))
            {
                Interlocked.Decrement(ref pair.Value.Queued);
                release(abandoned, pair.Key.Node);
            }
        }

        foreach (var pair in _lanes)
        {
            try
            {
                var worker = pair.Value.Worker;
                if (worker != null) await worker.WaitAsync(LaneShutdownTimeout);
            }
            catch (TimeoutException)
            {
                // GH-3781: a lane still holding on past the budget must not hold IHost.StopAsync() with it.
                // The whole wedge was one lane parked on a reply from a node that had already gone, with
                // teardownAgentsAsync -- and therefore the node's own deregistration -- queued behind it.
                _logger.LogWarning(
                    "Agent command lane for node {NodeId} did not finish within {Timeout} during shutdown; abandoning it",
                    pair.Key.Node == SharedLane ? null : pair.Key.Node, LaneShutdownTimeout);
            }
            catch (Exception)
            {
                // Shutting down; a lane that faulted on the way out is not interesting.
            }
        }

        _lanes.Clear();

        // Nothing is outstanding once the lanes are gone. Leaving these populated would make
        // TryFindPendingDestination claim a start is still on its way for the rest of the process.
        _queued.Clear();
        _inFlight.Clear();
        _moving.Clear();
        lock (_claims)
        {
            _starting.Clear();
            _withdrawn.Clear();
            _handedOver.Clear();
        }
    }

    /// <param name="Command">What to do</param>
    /// <param name="Waiting">The agents it is about when it waits for everything that is served, otherwise empty</param>
    /// <param name="Sequence">When it was queued</param>
    private readonly record struct Queued(IAgentCommand Command, Uri[] Waiting, long Sequence) : IComparable<Queued>
    {
        public int CompareTo(Queued other)
        {
            var byKind = (Waiting.Length > 0).CompareTo(other.Waiting.Length > 0);
            return byKind != 0 ? byKind : Sequence.CompareTo(other.Sequence);
        }
    }

    private class Lane
    {
        private Task? _worker;
        private readonly object _gate = new();
        private CancellationTokenSource? _cancellation;

        // In the order they were queued, except that a build waits for everything else. See IsBuilding
        public Channel<Queued> Queue { get; } =
            Channel.CreateUnboundedPrioritized(new UnboundedPrioritizedChannelOptions<Queued> { SingleReader = true });

        // The agents that some waiting build command is about, and how many of those there are
        private readonly Dictionary<Uri, int> _waiting = new();
        private long _sequence;

        /// <summary>
        ///     Commands about one agent always run in the order they were queued, also when its version stops being a
        ///     build in between: a stop that overtook the start would leave the agent running. So a command about an
        ///     agent that already waits, waits behind it.
        /// </summary>
        public bool TryQueue(IAgentCommand command, Uri[] agents, Func<Uri, bool> isBuilding)
        {
            lock (_waiting)
            {
                var waits = agents.Length > 0 && (agents.Any(_waiting.ContainsKey) || agents.All(isBuilding));
                if (!Queue.Writer.TryWrite(new Queued(command, waits ? agents : [], _sequence++))) return false;

                if (waits)
                {
                    foreach (var uri in agents) _waiting[uri] = _waiting.GetValueOrDefault(uri) + 1;
                }

                return true;
            }
        }

        public async ValueTask<IAgentCommand> TakeAsync(CancellationToken token)
            => taken(await Queue.Reader.ReadAsync(token));

        public bool TryTake([NotNullWhen(true)] out IAgentCommand? command)
        {
            command = Queue.Reader.TryRead(out var queued) ? taken(queued) : null;
            return command != null;
        }

        private IAgentCommand taken(Queued queued)
        {
            if (queued.Waiting.Length == 0) return queued.Command;

            lock (_waiting)
            {
                foreach (var uri in queued.Waiting)
                {
                    if (--_waiting[uri] == 0) _waiting.Remove(uri);
                }
            }

            return queued.Command;
        }

        public Task? Worker => _worker;

        public volatile IAgentCommand? Executing;
        public int Queued;

        // Latched by AbandonLane. The lane's own token is what unwinds the executing command, and this is
        // what the worker checks so an abandonment is never mistaken for the dispatcher shutting down.
        public volatile bool Abandoned;

        // The lane's token: the dispatcher's, plus this lane's own abandonment. Only meaningful once started.
        public CancellationToken Token => _cancellation?.Token ?? CancellationToken.None;

        public void Start(AgentCommandDispatcher parent, Guid destination)
        {
            if (_worker != null) return;

            lock (_gate)
            {
                _cancellation ??= CancellationTokenSource.CreateLinkedTokenSource(parent._cancellation);

                // GH-4650. Detached, so the lane never inherits whatever activity was current at the
                // first Enqueue for this destination -- today that is executeHealthChecks, outside any
                // span, but only by call ordering.
                _worker ??= DetachedTask.Run(() => parent.runLaneAsync(this, destination));
            }
        }

        public void Abandon()
        {
            Abandoned = true;
            lock (_gate)
            {
                _cancellation?.Cancel();
            }
        }
    }
}
