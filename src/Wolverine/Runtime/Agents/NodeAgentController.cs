using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;
using Wolverine.Transports;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    public static readonly Uri LeaderUri = new("wolverine://leader");

    /// <summary>
    ///     GH-4569: the capability a <see cref="NodeRole.Warmup" /> node publishes so the leader can tell it
    ///     apart from a serving node. Like <see cref="Wolverine.Persistence.MessageStoreCollection.DurabilityCapabilityUri" />
    ///     it is a node-level marker, not an agent: no family distributes the <c>wolverine</c> scheme, so the
    ///     leader never builds an assignment for it.
    /// </summary>
    public static readonly Uri WarmupRoleUri = new("wolverine://node-role/warmup");

    /// <summary>
    ///     GH-5163 follow-up. Whether a capability is a node-level marker such as <see cref="WarmupRoleUri" />
    ///     rather than an agent. Every marker uses the <c>wolverine</c> scheme, which no agent family
    ///     distributes (see <see cref="AssignmentGrid.FindDelta" />).
    /// </summary>
    internal static bool IsNodeMarker(Uri capability) => capability.Scheme == LeaderUri.Scheme;

    /// <summary>
    ///     The capability marker a node publishes when it understands pattern agent restrictions
    ///     (<see cref="IAgentFamilyPatterns" />), such as a version-wide projection pause. Like the other
    ///     <c>wolverine://</c> markers it is not an agent and needs no node-table change. A node without it runs an
    ///     older Wolverine that reads a pattern row as an exact restriction for an agent that does not exist, so while
    ///     such a node is live a pattern pause also writes exact rows for the agents that exist at that moment (see
    ///     <see cref="AgentRestrictionPatternCompatibility" />).
    /// </summary>
    public static readonly Uri PatternRestrictionsCapabilityUri = new("wolverine://features/agent-restriction-patterns");

    /// <summary>
    ///     Whether <paramref name="node" /> advertises <see cref="PatternRestrictionsCapabilityUri" />.
    /// </summary>
    public static bool SupportsPatternRestrictions(WolverineNode node)
        => node.Capabilities.Contains(PatternRestrictionsCapabilityUri);

    /// <summary>
    ///     Register the pattern grammar of every family on this node that has one, so <paramref name="restrictions" />
    ///     applies that family's pattern restrictions. The event-subscription version pattern is built in.
    /// </summary>
    internal AgentRestrictions UseFamilyPatterns(AgentRestrictions restrictions)
    {
        foreach (var family in _agentFamilies.Values)
        {
            if (family is IAgentFamilyPatterns patterns)
            {
                restrictions.UsePatterns(patterns);
            }
        }

        return restrictions;
    }

    /// <summary>
    ///     The agents this node's own pattern-aware families enumerate right now, which may include agents (a tenant
    ///     database added since startup) that no node advertised in its capabilities yet.
    /// </summary>
    internal async Task<IReadOnlyList<Uri>> CurrentAgentsOfPatternFamiliesAsync()
    {
        var list = new List<Uri>();
        foreach (var family in _agentFamilies.Values)
        {
            if (family is not IAgentFamilyPatterns) continue;

            try
            {
                list.AddRange(await family.SupportedAgentsAsync());
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error enumerating the agents of family {Scheme} for a pattern restriction",
                    family.Scheme);
            }
        }

        return list;
    }

    private readonly Dictionary<string, IAgentFamily>
        _agentFamilies = new();

    private readonly CancellationTokenSource _cancellation;
    private readonly ILogger _logger;
    private readonly INodeAgentPersistence _persistence;

    private readonly IWolverineRuntime _runtime;

    // May be valuable later
    #pragma warning disable CS0169
    private DateTimeOffset? _lastAssignmentCheck;
    #pragma warning restore CS0169
    private readonly IWolverineObserver _observer;
    private DateTimeOffset? _lastNodeAssignmentHealthCheckTrace;

    // GH-3604 / D2: the capabilities this node advertised at StartLocalAgentProcessingAsync. Kept so a node
    // whose row was deleted out from under it (peer ejection under churn) can re-register with its REAL
    // capabilities instead of an empty skeleton -- an empty-capability row is a candidate for nothing in
    // capability-matched distribution, which silently shrinks the cluster.
    private IReadOnlyList<Uri> _capabilities = Array.Empty<Uri>();

    // GH-3638: agents already reported as failed, so the sweep below and the restart suppression in
    // StartAgentAsync fire once per transition into failure rather than on every 30s tick. An entry is
    // dropped the moment the agent is seen running again, so a shard that recovers and later fails anew
    // reports the new failure.
    private readonly ConcurrentDictionary<Uri, byte> _reportedFailures = new();

    // GH-3888: agents this node has released after exhausting local auto-restarts, mapped to when this
    // node may advertise their capability again. While an entry is live, buildLocalNode() withholds the
    // agent's URI from the node's advertised capabilities — which is what keeps the leader's
    // capability-matched distribution from handing the agent straight back to the node that just failed
    // it. A ConcurrentDictionary because the independent heartbeat loop reads it (through
    // buildLocalNode on a row-resurrection) while the serialized health-check path mutates it.
    private readonly ConcurrentDictionary<Uri, DateTimeOffset> _releasedAgents = new();

    // GH-3888: agents that exhausted their local restart budget while NO live peer advertised the
    // capability to run them, so the release was declined. Used to log that once per episode rather
    // than on every sweep tick. Only touched from the serialized health-check path.
    private readonly HashSet<Uri> _reportedUnreleasable = new();

    // GH-4193: agents this node has already tried to restart after finding them Stopped with no failure
    // to report. Dropped the moment the agent is seen Running again, exactly like _reportedFailures, so
    // a shard that recovers and later wedges anew gets a fresh attempt while one that cannot stay up
    // does not re-drive a start on every tick. Only touched from the serialized health-check path.
    private readonly HashSet<Uri> _restartedWedgedAgents = new();

    // GH-4986: per-agent backoff for the restart after a transient failure. Attempts counts the restarts since
    // the shard last ran cleanly; LastRestartAt is when the latest one happened. Cleared once the shard has been
    // seen Running for longer than Durability.TransientFailureRestartMaxBackoff since that restart. Only touched
    // from the serialized health-check path, like the sets around it.
    private readonly Dictionary<Uri, (int Attempts, DateTimeOffset LastRestartAt)> _transientRestarts = new();

    // GH-3970: consecutive failures to BUILD or START an agent here, keyed by agent Uri. A failed build
    // leaves nothing in Agents, so the GH-3888 stall detector -- which sweeps the agents this node is
    // actually running -- structurally cannot see it, and no restart budget is ever consumed. Counting
    // the failures here is what gives that release path something to act on. A successful start removes
    // the entry. A ConcurrentDictionary because starts run with bounded parallelism (StartBatchAsync)
    // while the serialized health-check path reads the counts.
    private readonly ConcurrentDictionary<Uri, FailedStartRecord> _failedStarts = new();

    /// <summary>
    /// GH-3970: how many times in a row this node has failed to build/start one agent, and why it failed
    /// the last time. The exception is kept so the release decision can say what actually went wrong --
    /// for the reported field failure that is an <c>ArgumentOutOfRangeException</c> naming the projection
    /// version this node does not carry, which is exactly the detail an operator needs to see.
    /// </summary>
    internal sealed record FailedStartRecord(int Count, Exception? Failure)
    {
        public FailedStartRecord Next(Exception? failure) => new(Count + 1, failure ?? Failure);
    }

    /// <summary>
    /// GH-3888: clock for the release-embargo bookkeeping. Tests substitute it so the cooldown can be
    /// exercised without waiting it out; everything else uses the system clock.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    // 0=free, 1=busy; guards against concurrent DoHealthChecksAsync calls
    // from the heartbeat loop and a CheckAgentHealth message arriving
    // simultaneously. Prevents a race on _lastLockIndex / _lastLockETag in
    // lease-based backends (RavenDb, CosmosDb) that would corrupt the
    // leadership lock.
    private int _healthCheckGuard;

    private bool ShouldTraceHealthCheck()
    {
        if (!_runtime.DurabilitySettings.NodeAssignmentHealthCheckTracingEnabled)
        {
            return false;
        }

        if (_runtime.DurabilitySettings.NodeAssignmentHealthCheckTraceSamplingPeriod.HasValue)
        {
            var now = TimeProvider.GetUtcNow();
            if (_lastNodeAssignmentHealthCheckTrace.HasValue)
            {
                var elapsed = now - _lastNodeAssignmentHealthCheckTrace.Value;
                if (elapsed < _runtime.DurabilitySettings.NodeAssignmentHealthCheckTraceSamplingPeriod.Value)
                {
                    return false;
                }
            }

            _lastNodeAssignmentHealthCheckTrace = now;
        }

        return true;
    }

    internal NodeAgentController(IWolverineRuntime runtime,
        INodeAgentPersistence persistence,
        IEnumerable<IAgentFamily> agentControllers, ILogger logger, CancellationToken cancellation)
    {
        _observer = runtime.Observer;

        _runtime = runtime;
        _persistence = persistence;

        // GH-6821: heartbeats, stale-node cutoffs and the pending-assignment ledger all run on the application's clock.
        // Read through TimeProvider each time, so a test that swaps it moves both
        TimeProvider = runtime.DurabilitySettings?.Clock ?? TimeProvider.System;
        Clock = () => TimeProvider.GetUtcNow();
        foreach (var agentController in agentControllers)
        {
            _agentFamilies[agentController.Scheme] = agentController;
        }

        if (runtime.Options.Durability.Mode == DurabilityMode.Balanced)
        {
            _agentFamilies[ExclusiveListenerFamily.SchemeName] = new ExclusiveListenerFamily(runtime);
            _agentFamilies[LeaderPinnedListenerFamily.SchemeName] = new LeaderPinnedListenerFamily(runtime);

            // GH-2685: durable, dynamically-registered listener URIs (e.g. per-IoT-device
            // MQTT topics). Opt-in via Durability.EnableDynamicListeners — when off, the
            // family isn't instantiated and the listener-registry table is never queried.
            if (runtime.Options.Durability.EnableDynamicListeners)
            {
                _agentFamilies[DynamicListenerUriEncoding.SchemeName] =
                    new DynamicListenerAgentFamily(runtime);
            }
        }

        if (runtime.Options.Durability.DurabilityAgentEnabled)
        {
            _agentFamilies[_runtime.Stores.Scheme] = _runtime.Stores;
        }

        foreach (var family in runtime.Options.Transports.OfType<IAgentFamilySource>().SelectMany(x => x.BuildAgentFamilySources(runtime)))
        {
            _agentFamilies[family.Scheme] = family;
        }

        // GH-4569: a warm-up node runs projection agents and nothing else. The leader already keeps every
        // other family's agents off it, but a leader that predates node roles would not, so the node also
        // cannot build them: any other scheme it is asked to start fails as an unrecognized agent. A warm-up
        // node never leads, so it never needs these families to evaluate assignments either.
        if (runtime.Options.Durability.NodeRole == NodeRole.Warmup)
        {
            foreach (var scheme in _agentFamilies.Where(x => x.Value is not EventSubscriptionAgentFamily)
                         .Select(x => x.Key).ToArray())
            {
                _agentFamilies.Remove(scheme);
            }

            foreach (var family in _agentFamilies.Values.OfType<EventSubscriptionAgentFamily>())
            {
                family.UseWarmupRole();
            }
        }

        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _logger = logger;
    }

    public ConcurrentDictionary<Uri, IAgent> Agents { get; } = new();

    // GH-3748: background executor for remotely-received batched agent commands, created by
    // WolverineRuntime for Balanced-mode nodes. See DeferredAgentCommandRunner.
    private DeferredAgentCommandRunner? _deferredWork;

    internal DeferredAgentCommandRunner? DeferredWork
    {
        get => _deferredWork;
        set => _deferredWork = value;
    }

    /// <summary>
    ///     Claim the deferred command runner for disposal, so that only one of two racing teardown
    ///     passes owns it and the loser gets null rather than a field cleared out from under it.
    /// </summary>
    internal DeferredAgentCommandRunner? TakeDeferredWork() => Interlocked.Exchange(ref _deferredWork, null);

    // GH-3748: the serial control lane used to guarantee that a stop command arriving after a batch of
    // starts also EXECUTED after those starts. With batch execution deferred off the lane, that ordering
    // is kept per agent instead: every stop stamps a monotonic sequence for its agent, and a deferred
    // start skips (or immediately reverts) any agent whose stop is newer than the batch's acceptance.
    private long _commandSequence;
    private readonly ConcurrentDictionary<Uri, long> _stopRevocations = new();

    // GH-4240: agents whose deliberate stop is currently in flight. StopAgentAsync awaits the agent's own
    // teardown BEFORE it deregisters the agent and drops the assignment row, and a real event-subscription
    // shard reports Stopped from the moment that teardown begins. So for the whole duration of a stop the
    // agent is registered, Stopped, and reporting no failure -- indistinguishable, to anything reading
    // Agents, from the wedged shard ReportFailedLocalAgentsAsync exists to restart. Membership here is what
    // tells the two apart.
    private readonly ConcurrentDictionary<Uri, byte> _stoppingAgents = new();

    // GH-4407: agents whose start is currently in flight on this node. StartAgentAsync only registers an agent
    // once its (possibly retried) start completes, and the wedged-restart path deregisters it first, so for
    // the whole start the agent reads as "assigned here but not running" to the reconciliation sweep.
    // Membership here keeps the sweep from starting it a second time. GH-7103: the value is the command sequence as of
    // which it began, so a start that a later stop has revoked can be told from one that will stay.
    private readonly ConcurrentDictionary<Uri, long> _startingAgents = new();

    internal long CurrentCommandSequence => Volatile.Read(ref _commandSequence);

    private bool isRevokedSince(Uri agentUri, long sequence)
        => _stopRevocations.TryGetValue(agentUri, out var revokedAt) && revokedAt > sequence;

    /// <summary>
    ///     GH-3748: start one agent from a deferred batch, honoring any stop command that arrived after
    ///     the batch was accepted. Returns whether the agent is genuinely running here afterward.
    /// </summary>
    internal Task<bool> StartAgentGuardedAsync(Uri agentUri, long asOfSequence)
        => startAgentGuardedAsync(agentUri, asOfSequence, StartAgentAsync);

    private async Task<bool> startAgentGuardedAsync(Uri agentUri, long asOfSequence, Func<Uri, Task> start)
    {
        // GH-6925: accepted before this node was leaving, or sent before the leader knew. Not confirmed to the leader,
        // which places the agent elsewhere
        if (_leaving)
        {
            _logger.LogInformation("Not starting agent {AgentUri} on node {NodeNumber}, which is leaving the cluster",
                agentUri, _runtime.Options.Durability.AssignedNodeNumber);
            return false;
        }

        if (isRevokedSince(agentUri, asOfSequence))
        {
            _logger.LogInformation(
                "Skipping deferred start of agent {AgentUri} on node {NodeNumber}: a stop command arrived after the batch was accepted",
                agentUri, _runtime.Options.Durability.AssignedNodeNumber);
            return false;
        }

        await start(agentUri);

        // A stop that landed while this start was in flight found nothing to stop — its no-op must not
        // stand while the agent it aimed at comes up right behind it.
        if (isRevokedSince(agentUri, asOfSequence))
        {
            _logger.LogInformation(
                "Reverting deferred start of agent {AgentUri} on node {NodeNumber}: a stop command arrived while the start was in flight",
                agentUri, _runtime.Options.Durability.AssignedNodeNumber);
            await StopAgentAsync(agentUri);
            return false;
        }

        return true;
    }

    public bool HasStartedInSoloMode { get; private set; }

    internal void AddHandlers(WolverineRuntime runtime)
    {
        var handlers = runtime.Handlers;

        handlers.RegisterMessageType(typeof(StartAgent));
        handlers.RegisterMessageType(typeof(StartAgents));
        handlers.RegisterMessageType(typeof(AgentsStarted));
        handlers.RegisterMessageType(typeof(AgentsStopped));
        handlers.RegisterMessageType(typeof(StopAgent));
        handlers.RegisterMessageType(typeof(StopAgents));
        handlers.RegisterMessageType(typeof(DeregisterTenantOnLeader));
        handlers.RegisterMessageType(typeof(QueryAgentPresence));
        handlers.RegisterMessageType(typeof(AgentPresenceReport));
        handlers.RegisterMessageType(typeof(HandOverAgents));
        handlers.RegisterMessageType(typeof(NodeIsLeaving));
    }

    public async Task StopAsync(IMessageBus messageBus)
    {
        await stopAllAgentsAsync();
        await stopLeavingHeartbeatAsync();

        try
        {
            try
            {
                // CancellationToken.None: this is the teardown path, and a cancelled probe must not skip
                // the release.
                if (await _persistence.HasLeadershipLockAsync(CancellationToken.None))
                {
                    await _persistence.ReleaseLeadershipLockAsync();
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to release the leadership lock");
            }

            await _persistence.DeleteAsync(_runtime.Options.UniqueNodeId, _runtime.DurabilitySettings.AssignedNodeNumber);

            await _observer.NodeStopped();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to delete the exiting node from node persistence");
        }
    }

    private async Task stopAllAgentsAsync()
    {
        // GH-3604 / D3 (WO-7): drain every locally-running agent with bounded parallelism instead of one at a
        // time. On a node running a large agent universe (database-per-tenant Marten with thousands of
        // subscription shards) the old sequential loop could not finish inside a typical 30s SIGTERM grace
        // window, so k8s SIGKILLed the process mid-drain and abandoned unflushed daemon progression -->
        // ProgressionOutOfOrderException on the next start. A bounded fan-out makes the shutdown window usable.
        //
        // Deliberately NOT threading a cancellation token into StopAsync here (each still gets
        // CancellationToken.None as before): this is the shutdown path itself, and a cancelled drain would
        // leave agents half-stopped. Each StopAsync keeps its own try/catch so one wedged agent cannot abort
        // the drain of its peers.
        // A start still in flight, or one given up on (GH-6929) that has not returned yet, is in no list the drain
        // walks. Revoked here, it reverts itself whenever it returns instead of registering the agent and writing its
        // assignment row on a node that is going away (GH-5747's check at the end of startAgentAsync). The same helper a
        // leaving node uses (GH-6925)
        revokeStartsInFlight();

        var dop = Math.Max(1, _runtime.Options.Durability.MaxAgentStopParallelism);
        var options = new ParallelOptions { MaxDegreeOfParallelism = dop };

        await Parallel.ForEachAsync(Agents.ToArray(), options, async (entry, _token) =>
        {
            try
            {
                await entry.Value.StopAsync(CancellationToken.None);
                Agents.TryRemove(entry.Key, out _);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to stop agent {AgentUri}", entry.Value.Uri);
            }
        });
    }

    private ValueTask<IAgent> findAgentAsync(Uri uri)
    {
        if (_agentFamilies.TryGetValue(uri.Scheme, out var controller))
        {
            return controller.BuildAgentAsync(uri, _runtime);
        }

        throw new ArgumentOutOfRangeException(nameof(uri), $"Unrecognized agent scheme '{uri.Scheme}'");
    }

    public async Task StartAgentAsync(Uri agentUri)
    {
        try
        {
            await withinTimeLimitAsync(agentUri, _overdueStarts, "start", () => startAgentAsync(agentUri));
        }
        catch (TimeoutException e)
        {
            throw new AgentStartingException(agentUri, _runtime.Options.UniqueNodeId, e);
        }
    }

    private async Task startAgentAsync(Uri agentUri)
    {
        // GH-5747: a stop stamped after this point -- a pause that landed while the start was in flight, when
        // this node had not recorded the agent anywhere a pause could see -- is honored once the start completes
        var startedAt = CurrentCommandSequence;

        if (Agents.TryGetValue(agentUri, out var existing))
        {
            // Here already, but its store refused to start the shard. Ask again: on a Solo node this is the only retry
            // there is, because the sweep of ReportFailedLocalAgentsAsync does not run there.
            if (existing is IEventSubscriptionAgent { StartRefusal: not null } refused)
            {
                await retryRefusedStartAsync(agentUri, refused);
                if (isRegistered(agentUri, refused)) await upsertAssignmentAsync(agentUri);
                return;
            }

            // Idempotent for an agent that is genuinely still running -- or one deliberately Paused by an
            // error backoff / blue-green side-effect gate, which owns its own resume schedule and must not
            // be fought here.
            if (existing.Status != AgentStatus.Stopped)
            {
                // GH-3604 (D4): even though the agent is already running here, still re-upsert the
                // assignment row. If a peer wiped this live node's node_assignments rows out from under it
                // (e.g. an ejection/resurrection under churn), the leader keeps re-emitting AssignAgent for
                // the same (uri, node) pair forever because the grid never re-learns what is actually
                // running -- this early return was the exact no-op that made the loss permanent. The upsert
                // makes the grid self-healing after any assignment-row loss without a needless stop/start.
                await upsertAssignmentAsync(agentUri);
                return;
            }

            // GH-3638: a shard the daemon stopped on a failure that will recur on the exact same event --
            // a poison event, a body it cannot deserialize, an event type this deployment doesn't know, or
            // a progression row two processes are fighting over -- must NOT be swept back up by the
            // GH-3519 wedge recovery below. Restarting it re-runs the identical failure every
            // reevaluation, and each restart resets the operator's view of when and where it broke. Leave
            // it stopped, and surface the reason instead so somebody can act on it.
            if (existing is IEventSubscriptionAgent subscription && !canSelfHeal(subscription.Failure))
            {
                await reportAgentPausedAsync(agentUri, subscription.Failure);
                return;
            }

            // GH-3519: the agent is still registered on this node but its underlying shard has stopped
            // (e.g. an event-subscription shard that lost a first-assignment startup race and wedged, or
            // whose daemon execution loop faulted). The old blanket ContainsKey short-circuit treated any
            // registered agent as healthy forever, so the recurring reevaluation never resurrected a
            // wedged one -- it just sat in the 30s retry loop reporting a stale Running. Evict the dead
            // registration -- stopping it first to release any lingering daemon-side shard state -- so the
            // start below actually re-drives it.
            _logger.LogInformation(
                "Agent {AgentUri} is still registered on node {NodeNumber} but its shard is stopped; restarting it",
                agentUri, _runtime.Options.Durability.AssignedNodeNumber);

            await evictForRestartAsync(agentUri, existing);
        }

        // GH-5601: before anything is marked as starting, so a refused agent leaves nothing behind
        assertRunsWorkloadFor(agentUri);
        assertIsStaying(agentUri);
        assertListensToExternalTransportsFor(agentUri);

        _startingAgents[agentUri] = startedAt;
        try
        {
            var agent = await startWithRetriesAsync(agentUri);

            // Registered before the in-flight marker is released, so there is no moment the agent is neither
            Agents[agentUri] = agent;
        }
        catch (Exception e)
        {
            // GH-4676: the daemon classifies why a shard would not start, and two of those reasons say the
            // condition is not one this node can wait out. Report them for what they are instead of letting
            // them look like just another failed attempt.
            if (findUnstartableShard(e) is { } unstartable)
            {
                await reportUnstartableAgentAsync(agentUri, unstartable, e);
            }

            // GH-3970: count it before it propagates. The caller (StartBatchAsync) logs and swallows, and
            // the leader is told only that the agent is "unconfirmed" -- which it deliberately does not
            // treat as a failure (GH-3750) -- so without this ledger nothing anywhere distinguishes "this
            // node is still working on it" from "this node threw and will throw again". This node caught
            // the exception; it is the only place that knows.
            _failedStarts.AddOrUpdate(agentUri, _ => new FailedStartRecord(1, e), (_, existing) => existing.Next(e));
            throw;
        }
        finally
        {
            _startingAgents.TryRemove(agentUri, out _);
        }

        // GH-3638: a start that succeeded supersedes whatever failure was last reported for this agent, so
        // a later failure alerts again instead of being swallowed as a duplicate of the old one.
        _reportedFailures.TryRemove(agentUri, out _);

        // GH-3970: likewise for the failed-start budget -- the count is CONSECUTIVE failures, so anything
        // that comes up clears it and a later relapse gets a full budget of its own.
        _failedStarts.TryRemove(agentUri, out _);

        // GH-5747: checked before the assignment row is written, so a reverted start never records an agent that
        // is not running. The GH-3748 guard in StartAgentGuardedAsync covers deferred batches the same way, but
        // only those: an AssignAgent, a reconciliation start or a restart needed it as much.
        if (isRevokedSince(agentUri, startedAt))
        {
            _logger.LogInformation(
                "Reverting start of agent {AgentUri} on node {NodeNumber}: a stop command arrived while the start was in flight",
                agentUri, _runtime.Options.Durability.AssignedNodeNumber);
            await StopAgentAsync(agentUri);
            return;
        }

        await upsertAssignmentAsync(agentUri);
    }

    /// <summary>
    ///     GH-5747. A node counts an agent as running before it writes the agent's assignment row, and for the
    ///     whole of a start in flight it has neither, so for a moment the agent is placed nowhere that an
    ///     assignment evaluation can see. The leader's in-memory pending ledger covers a start the leader itself
    ///     dispatched, but a pause applied on any other node cannot see that ledger. These stops go to every live
    ///     node the evaluation did not already send one to for a newly paused agent: a node not running it
    ///     answers with a no-op, and a node still starting it reverts the start once it completes.
    /// </summary>
    internal AgentCommands StopPausedAgentsOnEveryNode(IReadOnlyList<WolverineNode> nodes,
        IReadOnlyList<AgentRestriction> changes, AgentCommands alreadyIssued)
    {
        var commands = new AgentCommands();

        // GH-5334: a receiving endpoint paused by its own URI is no family's agent, and no node runs it as one
        var pausedRows = changes.Where(x => x.Type == AgentRestrictionType.Paused).ToArray();
        var withPatterns = UseFamilyPatterns(new AgentRestrictions(pausedRows));
        var patterns = pausedRows.Where(x => withPatterns.IsPattern(x.AgentUri)).Select(x => x.AgentUri).ToArray();
        bool coveredByAPattern(Uri uri) => patterns.Any(p => withPatterns.Covers(p, uri));

        var exact = pausedRows
            .Select(x => x.AgentUri)
            .Where(x => _agentFamilies.ContainsKey(x.Scheme) && !coveredByAPattern(x))
            .Distinct()
            .ToArray();

        // A pattern pause (a version-wide projection pause) names no agent: stop every agent it covers that any node
        // runs or advertises, plus the exact rows written for older nodes. Batched per node, as there can be one per
        // tenant database
        var covered = patterns.Length == 0
            ? []
            : nodes.SelectMany(x => x.ActiveAgents.Concat(x.Capabilities))
                .Concat(pausedRows.Select(x => x.AgentUri))
                .Where(uri => !IsNodeMarker(uri) && _agentFamilies.ContainsKey(uri.Scheme) && coveredByAPattern(uri))
                .Distinct()
                .ToArray();

        if (exact.Length == 0 && covered.Length == 0)
        {
            return commands;
        }

        var selfId = _runtime.Options.UniqueNodeId;
        var staleTime = TimeProvider.GetUtcNow().Subtract(_runtime.Options.Durability.StaleNodeTimeout);

        // StopRemoteAgent runs the stop in process when the destination is this node, so its control URI is moot
        var destinations = nodes
            .Where(x => x.NodeId == selfId || (x.ControlUri != null && x.LastHealthCheck > staleTime))
            .Select(x => new NodeDestination(x.NodeId, x.ControlUri ?? NodeDestination.Empty().ControlUri))
            .DistinctBy(x => x.NodeId)
            .ToList();

        if (destinations.All(x => x.NodeId != selfId))
        {
            destinations.Add(new NodeDestination(selfId, NodeDestination.Empty().ControlUri));
        }

        var stopped = alreadyIssued.OfType<StopRemoteAgent>().Select(x => (x.AgentUri, x.Destination.NodeId))
            .Concat(alreadyIssued.OfType<StopRemoteAgents>()
                .SelectMany(x => x.AgentIds.Select(uri => (uri, x.Destination.NodeId))))
            .ToHashSet();

        foreach (var uri in exact)
        {
            foreach (var destination in destinations)
            {
                if (!stopped.Contains((uri, destination.NodeId)))
                {
                    commands.Add(new StopRemoteAgent(uri, destination));
                }
            }
        }

        foreach (var destination in destinations)
        {
            var batch = covered.Where(uri => !stopped.Contains((uri, destination.NodeId))).ToArray();
            if (batch.Length == 1)
            {
                commands.Add(new StopRemoteAgent(batch[0], destination));
            }
            else if (batch.Length > 1)
            {
                commands.Add(new StopRemoteAgents(destination, batch));
            }
        }

        return commands;
    }

    // Drop a dead registration -- stopping it first to release any lingering daemon-side shard state -- so
    // that the start which follows re-drives the agent rather than finding it registered and returning.
    private async Task evictForRestartAsync(Uri agentUri, IAgent existing)
    {
        // GH-4407: marked before the registration disappears, so the sweep never sees a gap
        _startingAgents[agentUri] = CurrentCommandSequence;
        Agents.TryRemove(agentUri, out _);
        try
        {
            await existing.StopAsync(_cancellation.Token);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error stopping wedged agent {AgentUri} before restarting it", agentUri);
        }
    }

    /// <summary>
    /// Start an agent, retrying a failure a bounded number of times before giving up on this tick.
    ///
    /// <para>GH-3519: a first-assignment start races whatever the agent depends on coming up. The reported
    /// shape is a multi-store Marten host where one event-subscription shard — a different one on every
    /// boot — was evaluated before its store's high-water detection was running and failed; the daemon now
    /// says so in as many words (<c>ShardStartException</c>, JasperFx/jasperfx#534) and releases the
    /// half-started shard (jasperfx#540), so the very next attempt succeeds. Without a local retry that
    /// attempt only came on the next assignment reevaluation, so the loser of the race sat idle for a full
    /// CheckAssignmentPeriod while its high-water mark climbed — the "permanent 30-second retry loop" in
    /// the report.</para>
    ///
    /// <para>Each attempt goes back through <see cref="findAgentAsync" />: a faulted start may have left
    /// the family's agent object unusable, and the family owns whether a rebuild is a fresh object or the
    /// same one. The exception thrown after the last attempt is the LAST failure with its cause intact —
    /// the daemon's reason for the final attempt is what an operator needs, not the first one's.</para>
    /// </summary>
    private async Task<IAgent> startWithRetriesAsync(Uri agentUri)
    {
        var maxAttempts = Math.Max(1, _runtime.Options.Durability.AgentStartRetryAttempts + 1);

        for (var attempt = 1; ; attempt++)
        {
            var agent = await findAgentAsync(agentUri);
            try
            {
                await agent.StartAsync(_cancellation.Token);

                // The store refuses the shard until somebody acts on its projection. The agent is placed all the same and
                // waits here, because starting it on another node is no answer. See retryRefusedStartsAsync().
                if (agent is IEventSubscriptionAgent { StartRefusal: { } refusal })
                {
                    await reportRefusedStartAsync(agentUri, refusal);
                    return agent;
                }

                await _observer.AgentStarted(agentUri);

                if (attempt > 1)
                {
                    _logger.LogInformation(
                        "Successfully started agent {AgentUri} on Node {NodeNumber} on attempt {Attempt}",
                        agentUri, _runtime.Options.Durability.AssignedNodeNumber, attempt);
                }
                else
                {
                    _logger.LogInformation("Successfully started agent {AgentUri} on Node {NodeNumber}", agentUri,
                        _runtime.Options.Durability.AssignedNodeNumber);
                }

                return agent;
            }
            catch (Exception e)
            {
                // GH-4676: spending the rest of the budget here is pure waste when the daemon has already
                // said the shard is not registered, or is paused on purpose. Neither answer changes in the
                // 750ms this loop would otherwise sleep, and StartAgentAsync reports the reason.
                if (attempt >= maxAttempts || _cancellation.IsCancellationRequested ||
                    findUnstartableShard(e) != null)
                {
                    throw new AgentStartingException(agentUri, _runtime.Options.UniqueNodeId, e);
                }

                var delay = _runtime.Options.Durability.AgentStartRetryDelay * attempt;
                _logger.LogWarning(e,
                    "Attempt {Attempt} of {MaxAttempts} to start agent {AgentUri} on node {NodeNumber} failed; retrying in {Delay}",
                    attempt, maxAttempts, agentUri, _runtime.Options.Durability.AssignedNodeNumber, delay);

                if (delay > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(delay, _cancellation.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Shutting down mid-retry. Report the start failure the caller was actually
                        // waiting on rather than a cancellation that says nothing about why it failed.
                        throw new AgentStartingException(agentUri, _runtime.Options.UniqueNodeId, e);
                    }
                }
            }
        }
    }

    // Persist that this node owns agentUri. AddAssignmentAsync is an upsert, so this is safe to call for a
    // freshly started agent or an already-running one whose assignment row may have been lost.
    // ensureLocalNodeRegisteredAsync first side-steps FK problems and timing issues (the assignment row
    // references the node row) and, via GH-3604 (D2), re-inserts this node's row with its real identity if a
    // peer deleted it out from under a still-live node.
    private async Task upsertAssignmentAsync(Uri agentUri)
    {
        try
        {
            await ensureLocalNodeRegisteredAsync(_cancellation.Token);
            await _persistence.AddAssignmentAsync(_runtime.Options.UniqueNodeId, agentUri, _cancellation.Token);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to persist the assignment of agent {AgentUri} to Node {NodeId}", agentUri,
                _runtime.Options.UniqueNodeId);
        }
    }

    // GH-4407: claim agentUri for this node only if no node owns it yet, and report whether the row is this
    // node's afterwards. Like upsertAssignmentAsync, registers the node row first so the assignment's FK holds.
    private async Task<bool> claimAssignmentAsync(Uri agentUri)
    {
        await ensureLocalNodeRegisteredAsync(_cancellation.Token);
        return await _persistence.TryClaimAssignmentAsync(_runtime.Options.UniqueNodeId, agentUri,
            _cancellation.Token);
    }

    public Task StopAgentAsync(Uri agentUri) => stopAgentAsync(agentUri, removeAssignment: true);

    // GH-4407: removeAssignment is false only for the reconciliation sweep stopping a copy whose row another
    // node owns. That row is the owner's claim, not this node's, so the stop must leave it alone -- on a store
    // whose delete was not owner-scoped, taking it along made the leader read the agent as unassigned and
    // place it again, which started the next duplicate.
    private async Task stopAgentAsync(Uri agentUri, bool removeAssignment)
    {
        // GH-3748: stamped before the attempt, so even a stop that finds nothing running revokes any
        // deferred start still queued or in flight for this agent. See StartAgentGuardedAsync.
        _stopRevocations[agentUri] = Interlocked.Increment(ref _commandSequence);

        // GH-3970: a stop ends this node's run of consecutive failed starts, whatever the reason for it.
        // Without this an agent that failed here, was placed elsewhere, and came back much later would
        // resume an ancient count and be released on its first fresh failure instead of getting the full
        // budget the setting promises.
        _failedStarts.TryRemove(agentUri, out _);

        // Reported again if the agent comes back here and its store still refuses it
        _refusedStarts.TryRemove(agentUri, out _);

        try
        {
            await withinTimeLimitAsync(agentUri, _overdueStops, "stop",
                () => stopRunningAgentAsync(agentUri, removeAssignment));
        }
        catch (TimeoutException e)
        {
            throw new AgentStoppingException(agentUri, _runtime.Options.UniqueNodeId, e);
        }
    }

    private async Task stopRunningAgentAsync(Uri agentUri, bool removeAssignment)
    {
        // GH-4240: claim the stop before any of it is observable. Deliberately NOT done by deregistering
        // the agent up front instead: AllRunningAgentUris() is what answers the leader's QueryAgentPresence
        // probe, and an agent that stays Running through its own teardown must keep answering "still here"
        // until the teardown finishes, or the leader reads a confirmed stop and starts the agent on the
        // destination while the source copy is still winding down.
        _stoppingAgents[agentUri] = default;

        try
        {
            if (Agents.TryGetValue(agentUri, out var agent))
            {
                try
                {
                    await agent.StopAsync(_cancellation.Token);
                    Agents.TryRemove(agentUri, out _);
                    _logger.LogInformation("Successfully stopped agent {AgentUri} on node {NodeNumber}", agentUri,
                        _runtime.Options.Durability.AssignedNodeNumber);

                    await _observer.AgentStopped(agentUri);
                }
                catch (Exception e)
                {
                    throw new AgentStoppingException(agentUri, _runtime.Options.UniqueNodeId, e);
                }
            }

            if (removeAssignment)
            {
                try
                {
                    await _persistence.RemoveAssignmentAsync(_runtime.Options.UniqueNodeId, agentUri,
                        _cancellation.Token);
                }
                catch (Exception e)
                {
                    _logger.LogError(e,
                        "Error trying to remove the assignment of agent {AgentUri} to Node {NodeId} in persistence",
                        agentUri, _runtime.Options.UniqueNodeId);
                }
            }
        }
        finally
        {
            // Released even when the stop threw. A stop that failed leaves an agent this node genuinely
            // cannot account for, and that is precisely the case the wedge sweep is for.
            _stoppingAgents.TryRemove(agentUri, out _);
        }
    }

    public Uri[] AllRunningAgentUris()
    {
        return Agents.Where(x => x.Value.Status != AgentStatus.Stopped).Select(x => x.Key).ToArray();
    }

    /// <summary>
    /// Whether an event-subscription agent's failure is one an automated restart could plausibly clear.
    /// GH-4986: decided by <see cref="ShardFailure.IsTransient" />, which JasperFx classifies from the exception
    /// itself (a pool exhausted, a timeout, a failover, a deadlock), and no longer by
    /// <see cref="ShardFailureCategory.Other" />, which only means "not tied to one event": a missing column is
    /// <see cref="ShardFailureCategory.Other" /> too, and restarting it would loop forever. A transient fault inside
    /// a projection's own lookup is restartable even though its category is
    /// <see cref="ShardFailureCategory.ApplyEvent" />. <see cref="ShardFailureCategory.ProgressionOutOfOrder" /> never
    /// is: it means two processes are on the same shard, and a restart adds a third. A null failure means the agent
    /// isn't reporting one — the ordinary wedged-shard case GH-3519 recovers — so it stays restartable.
    /// </summary>
    private static bool canSelfHeal(ShardFailure? failure)
        => failure == null || (failure.IsTransient && failure.Category != ShardFailureCategory.ProgressionOutOfOrder);

    /// <summary>
    /// Find a <see cref="ShardStartException" /> in an exception chain whose classified reason says that
    /// retrying is pointless. jasperfx#912 gave the daemon's start failures a <c>Reason</c> and an
    /// <c>IsTransient</c>; <c>ShardNotRegistered</c> (no such shard on this store — a misnamed or
    /// undeployed projection) and <c>AgentPaused</c> (the daemon is holding it stopped on purpose, almost
    /// always an error pause) are the two that describe a standing condition rather than a race.
    ///
    /// <para>The chain is walked rather than the exception type-tested, because by the time this is asked
    /// in <see cref="StartAgentAsync" /> the original has been wrapped in an
    /// <see cref="AgentStartingException" />. Returns null for every other exception, which keeps the
    /// pre-existing behaviour for <c>Faulted</c>, <c>Unknown</c> and the two transient reasons — the
    /// whole point of the classification is that only these two are new information. See GH-4676.</para>
    ///
    /// <para>A deliberate refusal by the store (<see cref="ShardStartRefusals.IsDeliberate" />, such as an unfinished
    /// rebuild) never gets here: <see cref="EventSubscriptionAgent" /> keeps it as its
    /// <see cref="IEventSubscriptionAgent.StartRefusal" /> instead of failing its start.</para>
    /// </summary>
    private static ShardStartException? findUnstartableShard(Exception? exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (findUnstartableShard(inner) is { } nested) return nested;
                }

                return null;
            }

            if (current is ShardStartException { IsTransient: false } shard &&
                shard.Reason is ShardStartFailureReason.ShardNotRegistered or ShardStartFailureReason.AgentPaused)
            {
                return shard;
            }
        }

        return null;
    }

    /// <summary>
    /// Report a start that failed for a reason no retry can change, once per transition. See GH-4676.
    /// </summary>
    private async Task reportUnstartableAgentAsync(Uri agentUri, ShardStartException shard, Exception thrown)
    {
        if (shard.Reason == ShardStartFailureReason.AgentPaused)
        {
            // GH-3638 already owns "this agent is paused and restarting it is the wrong move", including
            // the once-per-transition dedup, so this goes down that path rather than growing a second one.
            // Null failure: the daemon paused the shard before this node ever held an agent object, so
            // there is no ShardFailure to hand over and the reason travels to the observer on its own.
            await reportAgentPausedAsync(agentUri, null);
            return;
        }

        if (!_reportedFailures.TryAdd(agentUri, 0))
        {
            return;
        }

        _logger.LogError(thrown,
            "Agent {AgentUri} cannot be started on node {NodeNumber}: {Reason}. No shard by that name is registered on the store, so this is a configuration problem rather than a transient one and retrying will not fix it. Check that the projection or subscription is registered and named as the assignment expects.",
            agentUri, _runtime.Options.Durability.AssignedNodeNumber, shard.Reason);

        try
        {
            await _observer.AgentStartFailed(agentUri, shard.Reason, thrown);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error notifying observers that agent {AgentUri} could not be started", agentUri);
        }
    }

    /// <summary>
    /// Surface a locally-owned agent that stopped or paused on a failure: log it with the classified
    /// reason and notify observers, once per transition into the failed state. See GH-3637 / GH-3638.
    /// </summary>
    /// <param name="restartAfter">
    ///     GH-4986: when the sweep will restart the agent on its own, how long after the failure it will. Null for
    ///     a failure that needs an operator.
    /// </param>
    private async Task reportAgentPausedAsync(Uri agentUri, ShardFailure? failure, TimeSpan? restartAfter = null)
    {
        if (!_reportedFailures.TryAdd(agentUri, 0))
        {
            return;
        }

        if (failure != null && restartAfter != null)
        {
            _logger.LogWarning(
                "Agent {AgentUri} on node {NodeNumber} is not running because of a transient failure: {Failure}. It will be restarted once it has been paused for {Interval}.{Detail}",
                agentUri, _runtime.Options.Durability.AssignedNodeNumber, failure,
                restartAfter.Value, Environment.NewLine + failure.Detail);
        }
        else if (failure is { Category: ShardFailureCategory.ProgressionOutOfOrder })
        {
            // GH-6892: not restarted while another node may be running the same shard, but no longer left alone for
            // good. See restartOrphanedOutOfOrderShardsAsync().
            _logger.LogError(
                "Agent {AgentUri} on node {NodeNumber} is stopped on ProgressionOutOfOrder: {Failure}. It is not restarted while another node may be running it, and restarts once no other node runs it (up to {MaxAttempts} attempts).{Detail}",
                agentUri, _runtime.Options.Durability.AssignedNodeNumber, failure,
                MaxOrphanedOutOfOrderRestarts, Environment.NewLine + failure.Detail);
        }
        else
        {
            _logger.LogError(
                "Agent {AgentUri} on node {NodeNumber} is not running because of a failure it cannot recover from by restarting: {Failure}. It will be left alone until the underlying problem is resolved.{Detail}",
                agentUri, _runtime.Options.Durability.AssignedNodeNumber,
                failure?.ToString() ?? "no reason reported",
                failure == null ? string.Empty : Environment.NewLine + failure.Detail);
        }

        try
        {
            await _observer.AgentPaused(agentUri, failure);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error notifying observers that agent {AgentUri} paused", agentUri);
        }
    }

    /// <summary>
    /// GH-4193: re-drive a locally-owned agent found <see cref="AgentStatus.Stopped" /> with no failure
    /// to report. <see cref="StartAgentAsync" /> already knows how to replace a dead registration -- it
    /// evicts, stops, and starts again with retries -- so this only has to call it; the gap was that
    /// nothing ever did.
    /// </summary>
    /// <remarks>
    /// Deliberately <see cref="AgentStatus.Stopped" /> only. A <see cref="AgentStatus.Paused" /> agent
    /// with no failure is one whose owner schedules its own resume -- an error backoff, or the
    /// blue/green side-effect gate -- and restarting it here would fight that owner, which is the thing
    /// the anti-thrash guards in this class exist to prevent.
    /// </remarks>
    /// <param name="sweepSequence">
    ///     GH-6892: the command sequence taken before the sweep read its snapshot. The restart goes through
    ///     <see cref="StartAgentGuardedAsync" /> with it, so a stop stamped after the snapshot -- one that completed
    ///     while the sweep was busy with another agent, or that lands while this restart is evicting the old
    ///     registration -- wins over the restart instead of being undone by it. <see cref="StartAgentAsync" />'s own
    ///     stamp is taken after the eviction, too late to see either.
    /// </param>
    private async Task restartWedgedLocalAgentAsync(Uri agentUri, AgentStatus status, long sweepSequence)
    {
        if (status != AgentStatus.Stopped)
        {
            return;
        }

        // Once per transition into the wedged state, cleared when the agent is next seen Running.
        if (!_restartedWedgedAgents.Add(agentUri))
        {
            return;
        }

        _logger.LogInformation(
            "Agent {AgentUri} on node {NodeNumber} is still assigned here but its shard is stopped with no failure reported; restarting it",
            agentUri, _runtime.Options.Durability.AssignedNodeNumber);

        try
        {
            await StartAgentGuardedAsync(agentUri, sweepSequence);
        }
        catch (Exception e)
        {
            // A failed start is already counted and escalated by _failedStarts / the release path; the
            // sweep must not be taken down by one agent.
            _logger.LogError(e, "Error restarting wedged agent {AgentUri}", agentUri);
        }
    }

    /// <summary>
    /// Restart a locally-owned shard the daemon paused on a transient failure
    /// (<see cref="ShardFailure.IsTransient" />: a pool exhausted, a timeout, a failover). The daemon disposes such a
    /// shard and never resumes it; Marten's own ProjectionCoordinator restarts it once it has been paused for a
    /// health-check interval, but under Wolverine-managed distribution that coordinator does not run, so without
    /// this the shard stays paused until the process restarts.
    /// </summary>
    /// <remarks>
    /// GH-4986 review: <see cref="AgentStatus.Paused" /> only, never <see cref="AgentStatus.Stopped" /> -- a rebuild
    /// hard-stops a shard and leaves its old failure in place, so a Stopped shard with a failure can be a rebuild in
    /// flight, and restarting it would put a continuous agent on the rebuild's progression row. The wait grows per
    /// shard (<see cref="transientRestartDelayFor" />), because a shard failing on a starved pool is exactly the one
    /// that must not keep adding load to that pool. On a <see cref="NodeRole.Warmup" /> node the restart builds the
    /// agent through its family, so it comes back in Rebuild mode and resumes from its committed progress
    /// (JasperFx 2.88.0, StartAgentInRebuildModeAsync).
    /// </remarks>
    private async Task restartAfterTransientFailureAsync(Uri agentUri, IAgent agent, ShardFailure failure,
        long sweepSequence)
    {
        var attempts = _transientRestarts.TryGetValue(agentUri, out var state) ? state.Attempts : 0;
        var delay = transientRestartDelayFor(attempts);

        var now = TimeProvider.GetUtcNow();
        if (now - failure.OccurredAt < delay)
        {
            return;
        }

        _logger.LogWarning(
            "Agent {AgentUri} on node {NodeNumber} is {Status} on a transient {Category} failure; restarting it (attempt {Attempt}, after {Delay})",
            agentUri, _runtime.Options.Durability.AssignedNodeNumber, agent.Status, failure.Category, attempts + 1,
            delay);

        _transientRestarts[agentUri] = (attempts + 1, now);

        try
        {
            if (!await evictAndRestartGuardedAsync(agentUri, agent, sweepSequence))
            {
                return;
            }
        }
        catch (Exception e)
        {
            // Counted in _failedStarts by StartAgentAsync, which is what the GH-3970 release path acts on.
            _logger.LogError(e, "Error restarting agent {AgentUri} after a transient failure", agentUri);
            return;
        }

        // The evicted wrapper carries the OnRestarted callback CritterWatch wired onto it, so raise the notification
        // through it -- the stall-restart path raises the same one, and without it an operator only ever sees the
        // Critical "paused" alert until the shard reads Running again
        if (agent is EventSubscriptionAgent subscription)
        {
            subscription.NotifyRestarted(
                $"Restarted after a transient {failure.Category} failure (attempt {attempts + 1}): {failure.Message}");
        }
    }

    /// <summary>
    ///     GH-6892: evict a dead registration and start the agent again through <see cref="StartAgentGuardedAsync" />,
    ///     unless a stop stamped after <paramref name="sequence" /> says it no longer belongs on this node. Returns
    ///     whether the agent is running here afterwards.
    /// </summary>
    private async Task<bool> evictAndRestartGuardedAsync(Uri agentUri, IAgent existing, long sequence)
    {
        if (isRevokedSince(agentUri, sequence))
        {
            return false;
        }

        // The eviction stops the old shard, which can take as long as any stop, so it is inside the time limit too
        var isRunning = false;
        await withinTimeLimitAsync(agentUri, _overdueStarts, "restart",
            async () => isRunning = await evictAndStartAsync(agentUri, existing, sequence));
        return isRunning;
    }

    private async Task<bool> evictAndStartAsync(Uri agentUri, IAgent existing, long sequence)
    {
        await evictForRestartAsync(agentUri, existing);

        // A stop that landed during the eviction found nothing registered, so it has already done everything it
        // will do. Starting now would undo it; release the in-flight marker the eviction set instead.
        if (isRevokedSince(agentUri, sequence))
        {
            _startingAgents.TryRemove(agentUri, out _);
            _logger.LogInformation(
                "Not restarting agent {AgentUri} on node {NodeNumber}: a stop command arrived while its old registration was being evicted",
                agentUri, _runtime.Options.Durability.AssignedNodeNumber);
            return false;
        }

        return await startAgentGuardedAsync(agentUri, sequence, startAgentAsync);
    }

    /// <summary>
    /// GH-4986: how long after a transient failure the sweep waits before restart number <paramref name="attempts" />
    /// + 1 of the same shard: <see cref="DurabilitySettings.HealthCheckPollingTime" />, doubled for every restart
    /// since the shard last ran cleanly, and never more than
    /// <see cref="DurabilitySettings.TransientFailureRestartMaxBackoff" />. The first wait is the health-check
    /// interval because the daemon has only just exhausted its own retries when it pauses.
    /// </summary>
    private TimeSpan transientRestartDelayFor(int attempts)
    {
        var first = _runtime.Options.Durability.HealthCheckPollingTime;
        var ceiling = _runtime.Options.Durability.TransientFailureRestartMaxBackoff;

        // Clamp the exponent so the multiplication can't overflow long before the ceiling applies
        var factor = Math.Pow(2, Math.Min(attempts, 30));
        var ticks = Math.Min(first.Ticks * factor, ceiling.Ticks);

        return TimeSpan.FromTicks((long)Math.Max(first.Ticks, ticks));
    }

    /// <summary>
    /// Sweep this node's own agents for any that have stopped or paused underneath us on a reported
    /// failure. Runs on every node on every health-check tick, independently of leadership: the daemon
    /// pauses a shard on the node that owns it, and before this nothing in the assignment plane ever
    /// distinguished a paused shard from a running one — the anti-thrash guards kept it from being
    /// restarted in a loop, so its progress just silently flatlined. See GH-3637 / GH-3638.
    /// </summary>
    internal async Task ReportFailedLocalAgentsAsync()
    {
        List<ReleaseCandidate>? exhausted = null;
        List<OutOfOrderCandidate>? outOfOrder = null;
        List<(Uri Uri, IEventSubscriptionAgent Agent)>? refused = null;

        // GH-6892: taken before the snapshot, so a stop that lands while this loop is still awaiting an earlier
        // entry's restart revokes any restart the loop later makes from its stale copy of that entry
        var sweepSequence = CurrentCommandSequence;

        foreach (var entry in Agents.ToArray())
        {
            // GH-6892: the snapshot can be seconds old by the time an entry's turn comes, because the loop awaits
            // restarts. A deliberate stop that has completed in that time has removed the agent and cleared its
            // _stoppingAgents marker, so the stale entry reads exactly like a wedged shard. An entry that is no
            // longer the registered agent is not this node's to restart.
            if (!Agents.TryGetValue(entry.Key, out var registered) || !ReferenceEquals(registered, entry.Value))
            {
                continue;
            }

            // GH-4240: an agent being deliberately stopped right now is not a wedged shard, is not paused,
            // and is not asking to be placed elsewhere -- it is on its way out. Skipping the whole
            // evaluation is deliberate: restarting it here resurrects an agent the cluster has already
            // decided belongs somewhere else, and StartAgentAsync re-upserts the assignment row on the way
            // through, so the stop's own RemoveAssignmentAsync then lands on a row belonging to an agent
            // that is running again. The result is one durable assignment row and two live copies, which
            // the GH-2602 duplicate healer cannot see (it compares two nodes' durable rows) and therefore
            // never resolves.
            if (_stoppingAgents.ContainsKey(entry.Key))
            {
                continue;
            }

            if (entry.Value is not IEventSubscriptionAgent subscription)
            {
                continue;
            }

            // GH-5003: a shard whose projection is being rebuilt reads Stopped -- the rebuild hard-stopped it
            // and left its old failure in place -- for the whole replay. Restarting it here would put a
            // continuous agent on the same progression row as the rebuild. The rebuild hands continuous
            // execution back when it finishes, so leave it alone until then.
            if (subscription.IsRebuilding)
            {
                continue;
            }

            // Its store refuses to start the shard until somebody acts on the projection. Reported here as well, because a
            // rebuild that is interrupted while the agent runs leaves it refused without another start.
            if (subscription.StartRefusal is { } refusal)
            {
                if (!_refusedStarts.ContainsKey(entry.Key)) await reportRefusedStartAsync(entry.Key, refusal);
                (refused ??= new()).Add((entry.Key, subscription));
                continue;
            }

            // GH-3888: an agent that burned through its local auto-restart budget without ever
            // advancing is asking to be placed somewhere else. Checked BEFORE the Running
            // short-circuit below — a stalled shard still reads Running.
            if (subscription.LocalRestartsExhausted)
            {
                (exhausted ??= new()).Add(new ReleaseCandidate(entry.Key, subscription, null));
                continue;
            }

            // Status is read once: it delegates to the live daemon shard (GH-3519), so two reads in one
            // pass can legitimately disagree.
            var status = subscription.Status;
            if (status == AgentStatus.Running)
            {
                _reportedFailures.TryRemove(entry.Key, out _);
                _reportedUnreleasable.Remove(entry.Key);
                _restartedWedgedAgents.Remove(entry.Key);

                // GH-4986: the restart backoff starts over only once the shard has run cleanly for longer than the
                // backoff ceiling. Seeing it Running right after a restart says nothing yet: a shard on a starved
                // pool comes up and pauses again within one tick.
                if (_transientRestarts.TryGetValue(entry.Key, out var restarted)
                    && TimeProvider.GetUtcNow() - restarted.LastRestartAt >= _runtime.Options.Durability.TransientFailureRestartMaxBackoff)
                {
                    _transientRestarts.Remove(entry.Key);
                }

                clearOutOfOrderRestartsOnceRunningCleanly(entry.Key);

                // Started by a rebuild through the agent itself, not by a retry of this node
                await reportRefusalIsOverAsync(entry.Key);

                continue;
            }

            var failure = subscription.Failure;
            if (failure == null)
            {
                // GH-4193: this used to `continue`, on the grounds that GH-3519's recovery in
                // StartAgentAsync owns the ordinary wedged-shard case. It does not get the chance:
                // StartAgentAsync only runs when the leader emits an assignment command, and
                // AssignmentGrid.Agent.TryBuildAssignmentCommand returns false on
                // `AssignedNode == OriginalNode`. A local stop does not touch the persisted assignment
                // row, so the two stay equal forever and no command is ever built. Both recovery paths
                // deferred to each other and the shard's sequence never moved again -- reachable
                // deliberately through EventStoreAgents.TryRebuildRegisteredProjectionAsync (GH-3163),
                // whose transient rebuild stops the continuous agent and has no resumeContinuousAsync.
                //
                // The old comment's other reason -- "would fire on every stop" -- does not hold for an
                // agent still present in Agents: StopAgentAsync removes it from the dictionary and drops
                // the assignment row, so Stopped-and-still-registered is BY CONSTRUCTION a wedged shard
                // and never a deliberate stop.
                await restartWedgedLocalAgentAsync(entry.Key, status, sweepSequence);
                continue;
            }

            // GH-4986: Paused only. A Stopped shard that still carries a failure may be a rebuild in flight (see
            // restartAfterTransientFailureAsync), and Marten's own coordinator never restarts a Stopped one either.
            var restartable = status == AgentStatus.Paused && canSelfHeal(failure);

            await reportAgentPausedAsync(entry.Key, failure,
                restartable
                    ? transientRestartDelayFor(_transientRestarts.TryGetValue(entry.Key, out var previous) ? previous.Attempts : 0)
                    : null);

            if (restartable)
            {
                await restartAfterTransientFailureAsync(entry.Key, entry.Value, failure, sweepSequence);
            }

            // GH-6892: still refused above, but only while another copy may be running. Checked after the loop, once
            // for every such shard, against what the other nodes say they run.
            if (status == AgentStatus.Stopped && failure.Category == ShardFailureCategory.ProgressionOutOfOrder)
            {
                (outOfOrder ??= new()).Add(new OutOfOrderCandidate(entry.Key, entry.Value, failure));
            }
        }

        if (outOfOrder != null)
        {
            await restartOrphanedOutOfOrderShardsAsync(outOfOrder, sweepSequence);
        }

        if (refused != null)
        {
            await retryRefusedStartsAsync(refused, sweepSequence);
        }

        // GH-3970: the other half of the sweep. These agents are NOT in Agents -- the start threw before
        // anything could be registered -- so the loop above structurally cannot reach them. They ride the
        // same release policy: a bounded budget, a live capable peer required, and the same capability
        // embargo to stop the leader handing the agent straight back.
        var startBudget = _runtime.Options.Durability.MaxAgentStartFailuresBeforeRelease;
        if (startBudget > 0)
        {
            foreach (var entry in _failedStarts.ToArray())
            {
                if (entry.Value.Count < startBudget) continue;

                // A start that failed and then succeeded on a later tick has already cleared itself out
                // of the ledger, so anything still here has failed every attempt since.
                (exhausted ??= new()).Add(new ReleaseCandidate(entry.Key, null, entry.Value.Failure));
            }

            // And a start that threw nothing because it never returned
            foreach (var candidate in overdueStartsToRelease(startBudget))
            {
                (exhausted ??= new()).Add(candidate);
            }
        }

        if (exhausted != null)
        {
            await tryReleaseExhaustedAgentsAsync(exhausted);
        }
    }

    /// <summary>
    /// An agent this node wants to hand back so the leader can place it on a capable peer. Two sources,
    /// deliberately sharing one release policy and one embargo:
    ///
    /// <para><b>GH-3888</b> — a running <see cref="IEventSubscriptionAgent" /> that burned its node-local
    /// auto-restart budget without ever advancing. <see cref="Agent" /> is the live instance.</para>
    ///
    /// <para><b>GH-3970</b> — an agent that could not be built or started here at all, so there is no
    /// instance to carry a budget or report a <c>ShardFailure</c>. <see cref="Agent" /> is null and
    /// <see cref="StartFailure" /> is the last exception the start threw.</para>
    /// </summary>
    internal sealed record ReleaseCandidate(Uri Uri, IEventSubscriptionAgent? Agent, Exception? StartFailure)
    {
        public bool IsFailedStart => Agent is null;
    }

    /// <summary>
    /// GH-3888: release agents whose node-local auto-restart budget is exhausted, so the leader can
    /// place them on a healthy peer. The field failure this exists for: a node in a memory-starved /
    /// GC-death-spiral state keeps writing heartbeats (the heartbeat loop is deliberately cheap and
    /// isolated, GH-3604/D1), so it never looks stale to its peers — and the only recovery its stalled
    /// shards ever get is EventSubscriptionAgent's node-local stop/start, which re-runs the same starved
    /// conditions forever. 53 shards of a shared projection version sat frozen for sixteen minutes next
    /// to a healthy fleet advertising the same capability until a manual pod restart.
    ///
    /// <para>Release only happens when at least one other live node advertises the agent's URI as a
    /// capability — otherwise there is nowhere better to go, and the agent's budget is refunded so local
    /// retries continue rather than freezing the shard. A released agent's URI goes under a capability
    /// embargo (<see cref="DurabilitySettings.AgentReleaseCooldown" />): this node stops advertising it,
    /// which is what stops the leader's capability-matched distribution handing the agent straight back.
    /// The embargo is written to the node row FIRST, then the assignment is dropped, so no evaluation can
    /// observe the freed agent while this node still advertises for it.</para>
    /// </summary>
    private async Task tryReleaseExhaustedAgentsAsync(List<ReleaseCandidate> exhausted)
    {
        IReadOnlyList<WolverineNode> nodes;
        try
        {
            (nodes, _) = await _persistence.LoadNodeAgentStateAsync(_cancellation.Token);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error loading node state while evaluating stalled-agent release on node {NodeNumber}",
                _runtime.Options.Durability.AssignedNodeNumber);
            return;
        }

        var staleTime = TimeProvider.GetUtcNow().Subtract(_runtime.Options.Durability.StaleNodeTimeout);
        var selfId = _runtime.Options.UniqueNodeId;
        var peers = nodes
            .Where(x => x.NodeId != selfId && x.LastHealthCheck >= staleTime)
            .ToArray();

        // One set over every peer's capabilities rather than a list scan per exhausted agent
        var peerCapabilities = peers.SelectMany(p => p.Capabilities).ToHashSet();

        // GH-5098: a peer that advertises the same event subscription shard for another tenant (or store-wide)
        // can run this one too
        var peerCapabilityKeys = peerCapabilities
            .Select(EventSubscriptionAgentFamily.CapabilityKeyOf)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        var releasable = new List<ReleaseCandidate>();
        foreach (var pair in exhausted)
        {
            if (peerCapabilities.Contains(pair.Uri) ||
                EventSubscriptionAgentFamily.CapabilityKeyOf(pair.Uri) is { } key && peerCapabilityKeys.Contains(key))
            {
                releasable.Add(pair);
            }
            else
            {
                // Nowhere better to go: no live peer advertises this agent, so releasing it would
                // strand the shard entirely. Keep the pre-existing local retries — the least-bad
                // option — and say so once per episode rather than on every tick.
                //
                // GH-3970: this is also the branch every agent whose family is NOT an IStaticAgentFamily
                // lands in, permanently and by construction. Only static families contribute to a node's
                // advertised Capabilities, so a wolverinedb:// durability agent can never match a peer
                // here. That is the correct outcome — those agents have no capability-matched alternative
                // node to be released TO — and it means the pre-GH-3970 behaviour of retrying locally is
                // preserved exactly for them.
                if (_reportedUnreleasable.Add(pair.Uri))
                {
                    _logger.LogWarning(
                        "Agent {AgentUri} on node {NodeNumber} exhausted its local {Budget} budget, but no live peer advertises the capability to run it. Local retries continue.",
                        pair.Uri, _runtime.Options.Durability.AssignedNodeNumber,
                        pair.IsFailedStart ? "start" : "auto-restart");
                }

                // Refund the budget so local retries continue rather than freezing here. For a failed
                // start that means clearing the count: the next tick starts a fresh budget, and the
                // release is reconsidered only after another full run of failures.
                if (pair.IsFailedStart)
                {
                    _failedStarts.TryRemove(pair.Uri, out _);
                    refundOverdueStart(pair.Uri);
                }
                else
                {
                    pair.Agent!.ResetLocalRestartBudget();
                }
            }
        }

        if (releasable.Count == 0)
        {
            return;
        }

        // Embargo first, then persist the shrunk capability set, and only then let go of the agents:
        // the leader must never observe the released assignment gone while this node's row still
        // advertises the capability, or the very next evaluation hands the agent straight back.
        var embargoUntil = TimeProvider.GetUtcNow().Add(_runtime.Options.Durability.AgentReleaseCooldown);
        foreach (var pair in releasable)
        {
            _releasedAgents[pair.Uri] = embargoUntil;
        }

        try
        {
            await _persistence.ReregisterNodeAsync(buildLocalNode(), _cancellation.Token);
        }
        catch (Exception e)
        {
            // Roll the embargo back: the persisted row still advertises these capabilities, so letting
            // the agents go now would just bounce them back here. Try again on a later sweep tick.
            foreach (var pair in releasable)
            {
                _releasedAgents.TryRemove(pair.Uri, out _);
            }

            _logger.LogError(e,
                "Error persisting the reduced capability set while releasing stalled agents on node {NodeNumber}; release deferred",
                _runtime.Options.Durability.AssignedNodeNumber);
            return;
        }

        foreach (var candidate in releasable)
        {
            var uri = candidate.Uri;
            var failure = candidate.Agent?.Failure;

            if (candidate.IsFailedStart)
            {
                _logger.LogWarning(
                    "Agent {AgentUri} on node {NodeNumber} is being released because it does not start here ({Attempts} attempts, or as long as those may take). A live peer advertises the same capability, and the leader will reassign it there. This node will not advertise the capability again before {EmbargoUntil:u}. Last start failure: {Failure}",
                    uri, _runtime.Options.Durability.AssignedNodeNumber,
                    _runtime.Options.Durability.MaxAgentStartFailuresBeforeRelease, embargoUntil,
                    candidate.StartFailure?.ToString() ?? "none reported");
            }
            else
            {
                _logger.LogWarning(
                    "Agent {AgentUri} on node {NodeNumber} is being released after exhausting its local auto-restart budget without advancing. A live peer advertises the same capability, and the leader will reassign it there. This node will not advertise the capability again before {EmbargoUntil:u}. Last reported failure: {Failure}",
                    uri, _runtime.Options.Durability.AssignedNodeNumber, embargoUntil,
                    failure?.ToString() ?? "none reported");
            }

            try
            {
                // Still the right call for a failed start even though nothing is running: StopAgentAsync
                // skips the agent block when Agents has no entry and goes straight to
                // RemoveAssignmentAsync. Dropping that assignment row is the point — the embargo alone
                // stops this node being chosen again, but the row is what lets the leader place the agent
                // somewhere else.
                await StopAgentAsync(uri);
            }
            catch (Exception e)
            {
                // The agent stays registered locally, so the next sweep sees it still exhausted and
                // retries the release; the embargo entry is simply refreshed then.
                _logger.LogError(e, "Error stopping agent {AgentUri} while releasing it from node {NodeNumber}",
                    uri, _runtime.Options.Durability.AssignedNodeNumber);
                continue;
            }

            _reportedFailures.TryRemove(uri, out _);
            _reportedUnreleasable.Remove(uri);
            _failedStarts.TryRemove(uri, out _);

            try
            {
                await _observer.AgentReleased(uri, failure);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error notifying observers that agent {AgentUri} was released", uri);
            }
        }
    }

    /// <summary>
    /// GH-3888: lift release embargoes whose cooldown has lapsed and advertise those capabilities
    /// again. A node that has genuinely recovered (the transient node-level fault passed) becomes an
    /// ordinary candidate; one that is still sick will burn another full local restart budget before it
    /// releases again, so the steady-state worst case is one bounded move per cooldown rather than a
    /// reassignment storm.
    /// </summary>
    internal async Task RestoreExpiredReleaseEmbargoesAsync()
    {
        if (_releasedAgents.IsEmpty)
        {
            return;
        }

        var now = TimeProvider.GetUtcNow();

        // Not an agent whose start is still out: this node would only refuse it
        var expired = _releasedAgents.Where(x => x.Value <= now && !_overdueStarts.ContainsKey(x.Key))
            .Select(x => x.Key).ToArray();
        if (expired.Length == 0)
        {
            return;
        }

        foreach (var uri in expired)
        {
            _releasedAgents.TryRemove(uri, out _);
        }

        try
        {
            await _persistence.ReregisterNodeAsync(buildLocalNode(), _cancellation.Token);

            _logger.LogInformation(
                "Node {NodeNumber} is advertising {Count} previously released agent capability(ies) again now that the release cooldown has lapsed",
                _runtime.Options.Durability.AssignedNodeNumber, expired.Length);
        }
        catch (Exception e)
        {
            // Put the entries back (already due) so the next tick retries the re-advertisement;
            // otherwise the in-memory state would say "advertising" while the persisted row still
            // carries the shrunk capability set.
            foreach (var uri in expired)
            {
                _releasedAgents.TryAdd(uri, now);
            }

            _logger.LogError(e, "Error re-advertising released agent capabilities on node {NodeNumber}",
                _runtime.Options.Durability.AssignedNodeNumber);
        }
    }

    /// <summary>
    ///     THIS IS STRICTLY FOR TESTING
    /// </summary>
    internal async Task DisableAgentsAsync()
    {
        // GH-5760. Take the health check guard, and keep it: a tick already running renews the leadership lock, so
        // releasing the lock under it lets that renewal land after the release (or get the release refused as
        // stale), and the "disabled" node keeps the lock for a whole lease. Holding the guard also stops any later
        // tick or CheckAgentHealth from running on this node.
        while (Interlocked.CompareExchange(ref _healthCheckGuard, 1, 0) != 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }

        await stopLeavingHeartbeatAsync();

        var agents = Agents.Select(x => x.Value).ToArray();
        foreach (var agent in agents)
        {
            await agent.StopAsync(CancellationToken.None);
        }

        await _persistence.ReleaseLeadershipLockAsync();

        await _cancellation.CancelAsync();
    }
}

public class AgentStartingException : Exception
{
    public AgentStartingException(Uri agentUri, Guid nodeId, Exception? innerException) : base(
        $"Failed trying to start agent {agentUri} on node {nodeId}", innerException)
    {
    }
}

public class AgentStoppingException : Exception
{
    public AgentStoppingException(Uri agentUri, Guid nodeId, Exception? innerException) : base(
        $"Failed trying to stop agent {agentUri} on node {nodeId}", innerException)
    {
    }
}