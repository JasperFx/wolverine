using System.Collections.Concurrent;
using ImTools;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;

namespace Wolverine.Runtime.Agents;

public class EventStoreAgents : IAsyncDisposable
{
    private readonly IEventStore _store;
    private readonly IObserver<ShardState>[] _observers;

    // Only for the bookkeeping below, never while waiting for a database: every start and stop of this store takes it
    private readonly object _daemonLock = new();

    // The daemons being built right now. Building one goes to its database, so each has its own
    private readonly ConcurrentDictionary<DatabaseId, Lazy<DaemonBuild>> _daemonBuilds = new();

    // GH-5003: every wrapper this store has built, so a rebuild that runs outside a wrapper can hand
    // continuous execution back to the ones it stopped. A wrapper that has since been stopped stays in
    // here until its URI is built again, but reads Stopped and is skipped.
    private readonly ConcurrentDictionary<Uri, EventSubscriptionAgent> _builtAgents = new();
    private ImHashMap<DatabaseId, IProjectionDaemon> _daemons = ImHashMap<DatabaseId, IProjectionDaemon>.Empty;

    // The observer subscriptions taken out against each database's daemon Tracker, so they can be
    // disposed when this node stops owning that database instead of living until the whole store is
    // disposed. Absence of an entry means "not currently subscribed" - FindDaemonAsync re-subscribes a
    // cached daemon on reuse, so a database revoked and later reassigned still feeds its observers.
    private ImHashMap<DatabaseId, IDisposable[]> _observerSubscriptions = ImHashMap<DatabaseId, IDisposable[]>.Empty;

    // How many of each database's subscription agents are running on this node right now, so the 1->0
    // transition is detectable. Only mutated under _daemonLock.
    private ImHashMap<DatabaseId, int> _runningAgentCounts = ImHashMap<DatabaseId, int>.Empty;

    // Keyed by ShardName.RelativeUrl. Populated as a side effect of SupportedAgentsAsync, but also resolved
    // on demand by BuildAgentAsync (a node assigned an agent may never have enumerated its own shards). An
    // ImHashMap so the enumeration writes and the BuildAgentAsync reads are lock-free across threads. See
    // GH-3216.
    private ImHashMap<string, ShardName> _shardNames = ImHashMap<string, ShardName>.Empty;

    // GH-6528. CAS, so two agent-list builds running at once never lose each other's shard names
    private void rememberShardName(ShardName shardName)
    {
        while (true)
        {
            var current = Volatile.Read(ref _shardNames);
            var next = current.AddOrUpdate(shardName.RelativeUrl, shardName);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _shardNames, next, current), current)) return;
        }
    }

    private IReadOnlyList<ShardName>? _projectionShardNames;

    /// <summary>
    ///     GH-4569: on a <see cref="NodeRole.Warmup" /> node only async projection shards are enumerated, so the
    ///     node neither advertises a subscription nor resolves one it is asked to build.
    /// </summary>
    internal bool ProjectionsOnly { get; set; }

    public EventStoreAgents(IEventStore store, IObserver<ShardState>[] observers)
    {
        _store = store;
        _observers = observers ?? [];
        Identity = _store.Identity;
    }
    
    public EventStoreIdentity Identity { get; }

    /// <summary>
    /// The node number this Wolverine node runs on (<see cref="DurabilitySettings.AssignedNodeNumber"/>),
    /// set by <see cref="EventSubscriptionAgentFamily.BuildAgentAsync"/> when this node is assigned an
    /// agent. Stamped onto each owned daemon's <see cref="ShardStateTracker.AssignedNodeNumber"/> so the
    /// extended-progression writer can persist <c>running_on_node</c> — this node's daemon only runs the
    /// agents assigned to this node, so the local node number is the assigned node for every state it
    /// publishes. Zero (the default) means unset. See marten#5001 / jasperfx#550.
    /// </summary>
    public int AssignedNodeNumber { get; set; }

    /// <summary>
    /// How many databases back this event store. The distribution in
    /// <see cref="EventSubscriptionAgentFamily.EvaluateAssignmentsAsync"/> keys off this: a store backed by
    /// multiple databases (static or dynamic) gets database-affine assignment — all of a database's agents
    /// kept together on one node so connection pools scale with the number of databases instead of
    /// nodes × databases — while a single-database store keeps the even blue/green spread.
    /// See JasperFx/jasperfx#486.
    /// </summary>
    public DatabaseCardinality DatabaseCardinality => _store.DatabaseCardinality;

    public async ValueTask DisposeAsync()
    {
        lock (_daemonLock)
        {
            _disposed = true;
        }

        foreach (var entry in _observerSubscriptions.Enumerate())
        {
            foreach (var subscription in entry.Value)
            {
                subscription.SafeDispose();
            }
        }

        _observerSubscriptions = ImHashMap<DatabaseId, IDisposable[]>.Empty;

        foreach (var entry in _daemons.Enumerate())
        {
            try
            {
                await entry.Value.StopAllAsync();
                entry.Value.SafeDispose();
            }
            catch (Exception)
            {
                // TODO -- probably want to log this just in case
            }
        }
    }

    public async ValueTask<IProjectionDaemon> FindDaemonAsync(DatabaseId databaseId)
    {
        // Fast path only when the daemon is cached AND currently subscribed - a daemon whose
        // subscriptions were released at the 1->0 transition has to go through the lock to be
        // re-subscribed before it's handed back out.
        if (_daemons.TryFind(databaseId, out var daemon) && _observerSubscriptions.TryFind(databaseId, out _))
        {
            stampAssignedNode(daemon);
            return daemon;
        }

        daemon ??= await buildDaemonAsync(databaseId);

        lock (_daemonLock)
        {
            stampAssignedNode(daemon);
            subscribeObservers(databaseId, daemon);
        }

        return daemon;
    }

    /// <summary>
    ///     How long the agents of a database wait for its projection daemon to be built, counted from the start of the build:
    ///     once it is over, they all fail at once instead of one by one. Set by
    ///     <see cref="EventSubscriptionAgentFamily.BuildAgentAsync" />.
    /// </summary>
    internal TimeSpan DaemonBuildTimeout { get; set; } = Timeout.InfiniteTimeSpan;

    /// <summary>
    ///     The clock <see cref="DaemonBuildTimeout" /> is counted on: the node agent controller's, so the two time limits on
    ///     one agent's start agree. Set by <see cref="EventSubscriptionAgentFamily.BuildAgentAsync" />.
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    // Deadline is null when there is no time limit
    private sealed record DaemonBuild(Task<IProjectionDaemon> Daemon, DateTimeOffset? Deadline);

    private bool _disposed;

    private async Task<IProjectionDaemon> buildDaemonAsync(DatabaseId databaseId)
    {
        // Lazy, because GetOrAdd can call its factory more than once
        var build = _daemonBuilds.GetOrAdd(databaseId, id => new Lazy<DaemonBuild>(() =>
            new DaemonBuild(buildAndRememberDaemonAsync(id),
                DaemonBuildTimeout == Timeout.InfiniteTimeSpan ? null : Clock.GetUtcNow() + DaemonBuildTimeout))).Value;

        if (build.Deadline is not { } deadline) return await build.Daemon;

        var remaining = deadline - Clock.GetUtcNow();
        try
        {
            // No timer is left running once the daemon is built
            return await build.Daemon.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Clock);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"The projection daemon for database {databaseId} of event store {Identity} has still not been built after {DaemonBuildTimeout}");
        }
    }

    private async Task<IProjectionDaemon> buildAndRememberDaemonAsync(DatabaseId databaseId)
    {
        // Never inside the Lazy above, which would hold up whoever asks for the same daemon in the meantime
        await Task.Yield();

        try
        {
            // An earlier build can have finished between looking for the daemon and asking for this build
            if (_daemons.TryFind(databaseId, out var daemon)) return daemon;

            daemon = await _store.BuildProjectionDaemonAsync(databaseId);
            lock (_daemonLock)
            {
                if (!_disposed)
                {
                    _daemons = _daemons.AddOrUpdate(databaseId, daemon);
                    return daemon;
                }
            }

            // Built after DisposeAsync swept the daemons, by a start the node had given up on (GH-6929), so nothing
            // else would ever stop or dispose it
            await daemon.StopAllAsync();
            daemon.SafeDispose();
            throw new ObjectDisposedException(GetType().Name,
                $"The projection daemon for database {databaseId} of event store {Identity} was built after the event store agents were disposed");
        }
        finally
        {
            // After it was remembered, or when it failed, so that the next agent tries again
            _daemonBuilds.TryRemove(databaseId, out _);
        }
    }

    // marten#5001: stamp this node's number onto the daemon's tracker so it rides every published
    // ShardState into the extended-progression running_on_node column. Idempotent; no-op until this node
    // has been assigned an agent (AssignedNodeNumber left 0).
    private void stampAssignedNode(IProjectionDaemon daemon)
    {
        if (AssignedNodeNumber != 0)
        {
            daemon.Tracker.AssignedNodeNumber = AssignedNodeNumber;
        }
    }

    // Callers must hold _daemonLock.
    private void subscribeObservers(DatabaseId databaseId, IProjectionDaemon daemon)
    {
        if (_observerSubscriptions.TryFind(databaseId, out _)) return;

        var subscriptions = _observers.Select(x => daemon.Tracker.Subscribe(x)).ToArray();
        _observerSubscriptions = _observerSubscriptions.AddOrUpdate(databaseId, subscriptions);
    }

    private void agentStarted(DatabaseId databaseId)
    {
        lock (_daemonLock)
        {
            _runningAgentCounts.TryFind(databaseId, out var count);
            _runningAgentCounts = _runningAgentCounts.AddOrUpdate(databaseId, count + 1);
        }
    }

    // The 1->0 transition: this node just stopped the last of a database's subscription agents, so it
    // has no further interest in that database's tracker. Drop the observer subscriptions rather than
    // holding them until the store is disposed (the standing TODO in FindDaemonAsync).
    //
    // The daemon itself is deliberately left cached and undisposed. It is shared - AllDaemonsAsync()
    // hands it to Polecat's IProjectionCoordinator, and TryRebuildRegisteredProjectionAsync holds it
    // across a rebuild - so disposing it here would be a use-after-dispose for anyone mid-borrow, and
    // removing it from _daemons would strand it from the disposal sweep in DisposeAsync. Fully
    // releasing the daemon needs a quiesce hook on the JasperFx side; see GH-3376.
    private void agentStopped(DatabaseId databaseId)
    {
        lock (_daemonLock)
        {
            _runningAgentCounts.TryFind(databaseId, out var count);

            // Clamp: a stop without a matching successful start must not drive this negative
            var remaining = Math.Max(0, count - 1);
            _runningAgentCounts = _runningAgentCounts.AddOrUpdate(databaseId, remaining);

            if (remaining > 0) return;

            if (_observerSubscriptions.TryFind(databaseId, out var subscriptions))
            {
                _observerSubscriptions = _observerSubscriptions.Without(databaseId);
                foreach (var subscription in subscriptions)
                {
                    subscription.SafeDispose();
                }
            }
        }
    }

    public async ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync(CancellationToken cancellation)
    {
        var list = new List<Uri>();

        // GH-5002: this runs on every leader heartbeat for every store. It used to build the store's whole usage
        // descriptor -- the highest event sequence and every projection, subscription, event type and tag type --
        // for the async shard names and the database topology alone
        var databases = await _store.TryDescribeDatabasesAsync(cancellation);
        if (databases == null) return list;

        var asyncShards = await asyncShardNamesAsync(cancellation);

        // wolverine#3280: under sharded databases + per-tenant event partitioning, multiple tenants are
        // co-located in one shard database and each draws its own event sequence, so a single store-global
        // agent per (shard, database) cannot track them — fan out one agent per (shard, tenant) instead.
        // For any other store (or a database with no tenants yet) keep the one store-global agent.
        void addAgentsForShard(DatabaseDescriptor database, DatabaseId id, ShardName shardName)
        {
            if (_store.DistributesAgentsPerTenant && database.TenantIds.Count > 0)
            {
                // Tenant ids are matched case-insensitively elsewhere in this class (see
                // TryResolveTenantDatabaseIdAsync), so dedupe the fan-out the same way, and skip blank ids —
                // a malformed usage descriptor must not yield duplicate or invalid per-tenant agent URIs.
                foreach (var tenantId in database.TenantIds
                             .Where(t => !string.IsNullOrWhiteSpace(t))
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var tenantShard = shardName.ForTenant(tenantId);
                    rememberShardName(tenantShard);
                    list.Add(EventSubscriptionAgentFamily.UriFor(_store.Identity, id, tenantShard));
                }
            }
            else
            {
                rememberShardName(shardName);
                list.Add(EventSubscriptionAgentFamily.UriFor(_store.Identity, id, shardName));
            }
        }

        // Using this to keep from double dipping
        var databaseIds = new List<DatabaseId>();
        foreach (var database in databases.Databases)
        {
            var id = new DatabaseId(database.ServerName, database.DatabaseName);
            databaseIds.Add(id);

            foreach (var shardName in asyncShards)
            {
                addAgentsForShard(database, id, shardName);
            }
        }

        if (databases.MainDatabase != null)
        {
            var database = databases.MainDatabase;
            var id = new DatabaseId(database.ServerName, database.DatabaseName);
            if (!databaseIds.Contains(id))
            {
                foreach (var shardName in asyncShards)
                {
                    addAgentsForShard(database, id, shardName);
                }
            }
        }

        return list;
    }

    // marten#6420: costs nothing unless a version registered with StartWhenReleased() is still held
    internal async ValueTask RefreshReleasesAsync(CancellationToken cancellation)
    {
        if (_store.ProjectionRollouts is { } rollouts)
        {
            await decidePriorVersionsAsync(cancellation);
            await rollouts.RefreshAsync(cancellation);
        }
    }

    // marten#6420: a store that keeps the prior version of a projection finds out once, at its start, whether that
    // version is still needed here. Until it has, it lists a version that its daemon refuses to start. Asking again
    // after that is free, and a store without a prior version is never asked
    private async ValueTask decidePriorVersionsAsync(CancellationToken cancellation)
    {
        if (_store.ProjectionRollouts is { } rollouts && _store.ShardsBesidePriorVersion().Count > 0)
        {
            await rollouts.StartAsync(cancellation);
        }
    }

    // marten#6420: a store without rollouts can't hold a version, so what it can start never changes
    internal int CountStartableShards()
        => _store.ProjectionRollouts == null ? 0 : _store.RegisteredShardNames().Count;

    // marten#6420: a marker for every version this node builds next to the version that is served. From memory
    internal IEnumerable<Uri> BuildingMarkers() => _store.ShardsBesidePriorVersion()
        .Select(x => EventSubscriptionAgentFamily.BuildingMarkerFor(_store.Identity, x.Current));

    // GH-5002: the store's async shards -- async projections and every subscription -- from its in-memory registry,
    // with no database work. A store that does not implement RegisteredShardNames still answers through the usage
    private async ValueTask<IReadOnlyList<ShardName>> asyncShardNamesAsync(CancellationToken cancellation)
    {
        await decidePriorVersionsAsync(cancellation);

        if (ProjectionsOnly)
        {
            _projectionShardNames ??= await asyncProjectionShardNamesAsync(cancellation);

            // marten#6420: the usage descriptor lists what is registered, held versions included
            return _store.ProjectionRollouts is { } rollouts
                ? _projectionShardNames.Where(x => !rollouts.IsHeld(x)).ToArray()
                : _projectionShardNames;
        }

        try
        {
            return _store.RegisteredShardNames();
        }
        catch (NotSupportedException)
        {
            var usage = await _store.TryCreateUsage(cancellation);
            return usage == null
                ? []
                : usage.Subscriptions
                    .Where(x => x.Lifecycle == ProjectionLifecycle.Async)
                    .SelectMany(x => x.ShardNames)
                    .ToArray();
        }
    }

    // GH-4569: RegisteredShardNames() does not carry the shard's role, so a warm-up node reads the usage
    // descriptor instead. That is the cost GH-5002 took off the heartbeat path, but only a warm-up node pays it,
    // once -- the registered projections never change for the life of the process -- and a warm-up node is never
    // the leader that enumerates on every evaluation.
    private async ValueTask<IReadOnlyList<ShardName>> asyncProjectionShardNamesAsync(CancellationToken cancellation)
    {
        var usage = await _store.TryCreateUsage(cancellation);
        return usage == null
            ? []
            : usage.Subscriptions
                .Where(x => x.Lifecycle == ProjectionLifecycle.Async && x.SubscriptionType != SubscriptionType.Subscription)
                .SelectMany(x => x.ShardNames)
                .ToArray();
    }

    /// <summary>
    /// Resolve the <see cref="DatabaseId" /> backing <paramref name="tenantId" /> under database-per-tenant
    /// multi-tenancy, using the store-agnostic tenant→database mapping carried on the usage descriptor.
    /// Returns null when the tenant isn't found (e.g. single-database tenancy, or an unknown tenant). See GH-3128.
    /// </summary>
    public async ValueTask<DatabaseId?> TryResolveTenantDatabaseIdAsync(string tenantId, CancellationToken cancellation)
    {
        var databases = await _store.TryDescribeDatabasesAsync(cancellation);
        if (databases == null)
        {
            return null;
        }

        var candidates = databases.Databases.ToList();
        if (databases.MainDatabase != null)
        {
            candidates.Add(databases.MainDatabase);
        }

        var match = candidates.FirstOrDefault(db => db.TenantIds.Contains(tenantId, StringComparer.OrdinalIgnoreCase));
        return match == null ? null : new DatabaseId(match.ServerName, match.DatabaseName);
    }

    public async Task<EventSubscriptionAgent> BuildAgentAsync(Uri uri, DatabaseId databaseId, string shardPath)
    {
        var shardName = await ResolveShardNameAsync(shardPath, CancellationToken.None);
        if (shardName == null)
        {
            throw new ArgumentOutOfRangeException(nameof(shardPath), ProjectionsOnly
                ? $"Unable to find a projection shard with path '{shardPath}'. This is a warm-up node (Durability.NodeRole is Warmup), which runs async projections only, never subscriptions"
                : $"Unable to find a shard with path '{shardPath}'");
        }

        var daemon = await FindDaemonAsync(databaseId);

        var agent = new EventSubscriptionAgent(uri, shardName, daemon)
        {
            StartsInRebuildMode = ProjectionsOnly,
            OnStarted = () => agentStarted(databaseId),
            OnStopped = () => agentStopped(databaseId),
            IsStorePaused = () => _paused
        };

        _builtAgents[uri] = agent;
        return agent;
    }

    /// <summary>
    /// Resolve a shard by its <c>RelativeUrl</c>. The cache is populated lazily as a side effect of
    /// <see cref="SupportedAgentsAsync" />, which only runs on the node that evaluates assignments (the
    /// leader). A node that is *assigned* an agent may never have enumerated its own shards yet, so on a
    /// cache miss enumerate the store's registered subscriptions directly before giving up — otherwise
    /// agent start fails non-deterministically on followers / after failover. See GH-3216.
    /// </summary>
    private async ValueTask<ShardName?> ResolveShardNameAsync(string shardPath, CancellationToken cancellation)
    {
        if (_shardNames.TryFind(shardPath, out var shardName))
        {
            return shardName;
        }

        // Populate the cache from the store usage (the same source SupportedAgentsAsync reads), then retry.
        await SupportedAgentsAsync(cancellation);

        return _shardNames.TryFind(shardPath, out shardName) ? shardName : null;
    }

    /// <summary>
    /// Rebuild a REGISTERED projection addressed by its shard identity, regardless of lifecycle
    /// (Inline / Live / Async) or whether it is currently distributed as a continuous agent. Unlike
    /// <see cref="SupportedAgentsAsync" /> — which only surfaces <see cref="ProjectionLifecycle.Async" />
    /// shards as distributable agents — this matches the shard across the full registered subscription set,
    /// builds the projection daemon for the owning database, and runs the daemon's rebuild. The daemon
    /// spins up a transient rebuild agent for that projection, replays to the high-water mark, then stops
    /// it — exactly the "spin up an agent just for the rebuild, then shut it down" behavior an operator
    /// wants when rebuilding a non-running (e.g. Inline) projection. Returns false when no registered shard
    /// matches <paramref name="shardIdentity" />. See GH-3163.
    /// </summary>
    public async Task<bool> TryRebuildRegisteredProjectionAsync(string shardIdentity, string? tenantId,
        CancellationToken cancellation)
    {
        if (!ShardName.TryParse(shardIdentity, out var baseName) || baseName is null)
        {
            return false;
        }

        var usage = await _store.TryCreateUsage(cancellation);
        if (usage == null)
        {
            return false;
        }

        // Match across ALL lifecycles — an Inline/Live projection still carries its ShardNames on the
        // descriptor (the descriptor populates them before the Async-only distribution filter), so a
        // registered-but-not-distributed projection resolves here even though it has no agent URI.
        var match = usage.Subscriptions
            .SelectMany(sub => sub.ShardNames.Select(shard => (Subscription: sub, Shard: shard)))
            .FirstOrDefault(x =>
                string.Equals(x.Shard.Identity, baseName.Identity, StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.Shard.RelativeUrl, baseName.RelativeUrl, StringComparison.OrdinalIgnoreCase));

        if (match.Shard == null)
        {
            return false;
        }

        // Resolve the owning database: database-per-tenant resolves the tenant's database; otherwise the
        // main/single database (single-database per-tenant rebuilds are scoped by the tenantId argument the
        // daemon's rebuild overload understands, not by a separate database).
        DatabaseId? databaseId = null;
        if (!string.IsNullOrEmpty(tenantId))
        {
            databaseId = await TryResolveTenantDatabaseIdAsync(tenantId, cancellation);
        }

        databaseId ??= ResolveDefaultDatabaseId(usage);
        if (databaseId == null)
        {
            return false;
        }

        var daemon = await FindDaemonAsync(databaseId);

        // Rebuild scope: today an event store can only rebuild an ENTIRE projection — every shard of the
        // projection at once — so we rebuild by the projection name. The "All" shard key (the canonical
        // identity, e.g. "Trip:All") denotes exactly that whole-projection rebuild. The ONE exception is
        // per-tenant partitioning, where an individual shard IS a single tenant's partition: a non-null
        // tenantId flows to the daemon's tenant overload to rebuild just that partition, leaving the other
        // tenants untouched. For a store-global projection the tenant is a no-op. RebuildProjectionAsync
        // builds a rebuild-mode agent, replays to the high-water mark, then stops it.
        try
        {
            await daemon.RebuildProjectionAsync(match.Subscription.Name, tenantId, cancellation);
        }
        finally
        {
            // GH-5003: the daemon's rebuild hard-stops this node's continuous agents for the projection and
            // never restarts them, whether it succeeds or throws. Hand them back here rather than leaving
            // NodeAgentController's sweep to notice -- it never does for an agent whose pre-rebuild failure
            // was an Other one, and it can only restart the rest by stopping and starting them again.
            if (!cancellation.IsCancellationRequested)
            {
                await resumeAgentsStoppedByRebuildAsync(daemon, match.Subscription.Name, tenantId);
            }
        }

        return true;
    }

    private async Task resumeAgentsStoppedByRebuildAsync(IProjectionDaemon daemon, string projectionName,
        string? tenantId)
    {
        // Only this daemon's agents were stopped, and a per-tenant rebuild only stops that tenant's
        // partition -- or the whole projection, when the projection isn't partitioned per tenant and the
        // tenant argument is a no-op, which is what a shard with no tenant of its own means.
        var stopped = _builtAgents.Values.Where(agent =>
            ReferenceEquals(agent.Daemon, daemon)
            && agent.ShardName.Name == projectionName
            && (tenantId == null || agent.ShardName.TenantId == null
                || string.Equals(agent.ShardName.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)));

        foreach (var agent in stopped)
        {
            await agent.TryResumeAfterRebuildAsync();
        }
    }

    private static DatabaseId? ResolveDefaultDatabaseId(EventStoreUsage usage)
    {
        if (usage.Database.MainDatabase != null)
        {
            return new DatabaseId(usage.Database.MainDatabase.ServerName, usage.Database.MainDatabase.DatabaseName);
        }

        var first = usage.Database.Databases.FirstOrDefault();
        return first == null ? null : new DatabaseId(first.ServerName, first.DatabaseName);
    }

    public async Task StartAllAsync(CancellationToken cancellationToken)
    {
        // GH-5002: the database topology is all this needs
        var databases = await _store.TryDescribeDatabasesAsync(cancellationToken);
        if (databases == null)
        {
            return;
        }

        foreach (var database in databases.Databases)
        {
            var id = new DatabaseId(database.ServerName, database.DatabaseName);
            var daemon = await FindDaemonAsync(id);

            await daemon.StartAllAsync();
        }

        if (databases.MainDatabase != null)
        {
            var id = new DatabaseId(databases.MainDatabase.ServerName, databases.MainDatabase.DatabaseName);
            var daemon = await FindDaemonAsync(id);

            await daemon.StartAllAsync();
        }
    }

    public async Task StopAllAsync(CancellationToken cancellationToken)
    {
        foreach (var kvEntry in _daemons.Enumerate())
        {
            var daemon = kvEntry.Value;
            await daemon.StopAllAsync();
        }
    }

    // GH-6605: the store's projection coordinator is paused. Read by every agent this store builds, so one started
    // during the pause is held rather than run
    private volatile bool _paused;
    private readonly SemaphoreSlim _pauseLock = new(1, 1);

    /// <summary>
    ///     GH-6605. Pause this store's projections on this node, for <c>IProjectionCoordinator.PauseAsync()</c>: a
    ///     test's reset, a catch-up. Every agent running here is held -- its shard stopped, its assignment kept, its
    ///     status Paused -- so NodeAgentController's GH-3519 wedge recovery cannot restart a shard in the middle of the
    ///     pause, as it did when a pause only stopped the daemons underneath running agents. An agent started during
    ///     the pause is held as well. Then the daemons are stopped, as before.
    /// </summary>
    internal async Task PauseAsync(CancellationToken cancellationToken)
    {
        await _pauseLock.WaitAsync(cancellationToken);
        try
        {
            _paused = true;
            foreach (var agent in _builtAgents.Values)
            {
                await agent.HoldAsync();
            }

            await StopAllAsync(cancellationToken);
        }
        finally
        {
            _pauseLock.Release();
        }
    }

    /// <summary>
    ///     GH-6605. Resume after <see cref="PauseAsync" />: start the shard of every agent the pause held. When it
    ///     held none -- nothing ran here, or the coordinator was never paused -- start the daemons wholesale, as a
    ///     resume always did.
    /// </summary>
    internal async Task ResumeAsync(CancellationToken cancellationToken)
    {
        await _pauseLock.WaitAsync(cancellationToken);
        try
        {
            _paused = false;

            var resumed = 0;
            var failures = new List<Exception>();
            foreach (var agent in _builtAgents.Values)
            {
                try
                {
                    if (await agent.ResumeHeldAsync()) resumed++;
                }
                catch (Exception e)
                {
                    // No longer held, so the wedge recovery restarts it on its next pass; the rest still resume
                    resumed++;
                    failures.Add(e);
                }
            }

            if (resumed == 0)
            {
                await StartAllAsync(cancellationToken);
            }

            if (failures.Count > 0)
            {
                throw new AggregateException("Some projection shards could not be resumed", failures);
            }
        }
        finally
        {
            _pauseLock.Release();
        }
    }

    /// <summary>
    /// GH-5092: the projection daemons this node is running right now, without building or subscribing
    /// anything. A daemon counts as running here when this node runs at least one subscription agent for its
    /// database, or when its high water loop is running (a daemon started wholesale through
    /// <see cref="StartAllAsync" />, which bypasses the agents). A database this node holds no agent for is
    /// left out even if a daemon for it is still cached from an earlier assignment.
    /// </summary>
    /// <remarks>
    /// The high water loop is node-local: every node holding an agent for a database runs its own loop for
    /// it. So this is the read a monitoring caller wants for that loop's health (<c>IsRunning</c>,
    /// <c>IsHighWaterStale</c>, <c>HighWaterLastPolledAt</c>) and for restarting it
    /// (<c>RestartHighWaterAgentAsync</c>).
    /// </remarks>
    public IReadOnlyList<IProjectionDaemon> RunningDaemons()
    {
        var counts = _runningAgentCounts;

        return _daemons.Enumerate()
            .Where(entry => isRunningHere(counts, entry.Key, entry.Value))
            .Select(entry => entry.Value)
            .ToList();
    }

    /// <summary>
    /// GH-5092: the daemon this node is running for <paramref name="databaseIdentifier" />, or null when this
    /// node is not running one for that database. Never builds a daemon. The identifier matches the daemon's
    /// <c>Tracker.DatabaseIdentifier</c> (the store's own identifier for the database), or the
    /// <see cref="DatabaseId.Identity" /> or database name Wolverine distributes agents by, ignoring case.
    /// </summary>
    public IProjectionDaemon? TryFindRunningDaemon(string databaseIdentifier)
    {
        if (string.IsNullOrWhiteSpace(databaseIdentifier)) return null;

        var counts = _runningAgentCounts;
        foreach (var entry in _daemons.Enumerate())
        {
            if (!isRunningHere(counts, entry.Key, entry.Value)) continue;

            if (string.Equals(entry.Value.Tracker?.DatabaseIdentifier, databaseIdentifier, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Key.Identity, databaseIdentifier, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Key.Name, databaseIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Value;
            }
        }

        return null;
    }

    private static bool isRunningHere(ImHashMap<DatabaseId, int> counts, DatabaseId databaseId, IProjectionDaemon daemon)
    {
        return (counts.TryFind(databaseId, out var count) && count > 0) || daemon.IsRunning;
    }

    /// <summary>
    /// The daemons this node is running, exactly as <see cref="RunningDaemons" />. GH-5092: this used to
    /// build, cache and subscribe observers to a daemon for EVERY database the store describes, including the
    /// databases this node runs no agent for, which undid the observer release that happens when a
    /// database's last local agent stops (GH-3376) and, on a sharded store, built hundreds of daemons per
    /// monitoring poll. The JasperFx contract for <c>IProjectionCoordinator.AllDaemonsAsync</c> is "all
    /// daemons currently running", and Marten's projection statuses and CritterWatch both read it as a call
    /// that only observes.
    /// </summary>
    public ValueTask<IReadOnlyList<IProjectionDaemon>> AllDaemonsAsync()
    {
        return new ValueTask<IReadOnlyList<IProjectionDaemon>>(RunningDaemons());
    }

    /// <summary>
    /// GH-5092: the daemon this node is running for a single-database store. Under Wolverine-managed
    /// distribution there is no daemon to hand back otherwise, and this never builds one, so it throws
    /// <see cref="DaemonNotRunningOnThisNodeException" /> when this node runs nothing for the store, or when
    /// the store has more than one database (use <see cref="DaemonForMainDatabaseAsync" /> there).
    /// </summary>
    public IProjectionDaemon DaemonForMainDatabase()
    {
        var running = RunningDaemons();
        if (_store.DatabaseCardinality == DatabaseCardinality.Single && running.Count == 1)
        {
            return running[0];
        }

        throw new DaemonNotRunningOnThisNodeException(_store.Identity, "the main database");
    }

    /// <summary>
    /// GH-5092: the daemon this node is running for the store's main database (or its only database).
    /// Throws <see cref="DaemonNotRunningOnThisNodeException" /> when this node runs nothing there; never
    /// builds a daemon.
    /// </summary>
    public async ValueTask<IProjectionDaemon> DaemonForMainDatabaseAsync()
    {
        var databases = await _store.TryDescribeDatabasesAsync(CancellationToken.None);
        var main = databases?.MainDatabase ?? (databases?.Cardinality == DatabaseCardinality.Single
            ? databases.Databases.FirstOrDefault()
            : null);

        if (main != null && _daemons.TryFind(new DatabaseId(main.ServerName, main.DatabaseName), out var daemon)
                         && isRunningHere(_runningAgentCounts, new DatabaseId(main.ServerName, main.DatabaseName), daemon))
        {
            return daemon;
        }

        throw new DaemonNotRunningOnThisNodeException(_store.Identity, "the main database");
    }

    /// <summary>
    /// GH-5092: the daemon this node is running for <paramref name="databaseIdentifier" /> (matched as in
    /// <see cref="TryFindRunningDaemon" />). Under Wolverine-managed distribution the agents for a database
    /// may be running on another node, and this never builds or starts a daemon to fill the gap, so it
    /// throws <see cref="DaemonNotRunningOnThisNodeException" /> when this node is not running one there.
    /// </summary>
    public ValueTask<IProjectionDaemon> DaemonForDatabase(string databaseIdentifier)
    {
        var daemon = TryFindRunningDaemon(databaseIdentifier);
        return daemon != null
            ? new ValueTask<IProjectionDaemon>(daemon)
            : throw new DaemonNotRunningOnThisNodeException(_store.Identity, $"database '{databaseIdentifier}'");
    }
}

/// <summary>
/// GH-5092: thrown by a Wolverine-managed projection coordinator's <c>DaemonForDatabase</c> /
/// <c>DaemonForMainDatabase</c> when this node is not running a daemon for that database. Under managed
/// distribution the database's agents may be running on another node, and the coordinator will not build
/// or start a daemon here to answer. Derives from <see cref="NotSupportedException" /> because that is what
/// these members threw unconditionally before, so existing handlers keep catching it.
/// </summary>
public class DaemonNotRunningOnThisNodeException : NotSupportedException
{
    public DaemonNotRunningOnThisNodeException(EventStoreIdentity store, string database)
        : base($"This node is not running a projection daemon for {database} of event store {store}. Under Wolverine-managed projection/subscription distribution only the daemons this node runs agents for are available here; the agents for that database may be running on another node.")
    {
        Store = store;
    }

    public EventStoreIdentity Store { get; }
}