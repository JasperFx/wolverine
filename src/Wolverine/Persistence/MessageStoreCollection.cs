using System.Collections.Immutable;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.Persistence;

public class MessageStoreCollection : IAgentFamily, IAsyncDisposable
{
    /// <summary>
    ///     GH-3954. A node-level marker saying "this node can run durability agents at all", published into
    ///     <see cref="Runtime.Agents.WolverineNode.Capabilities" /> at startup when the durability agent family
    ///     is registered, and consulted by the leader when it distributes <c>wolverinedb://</c> agents.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A node-level marker rather than the per-agent capability matching the blue/green and
    ///         group-affinity paths use, for two reasons. First, this family is an <see cref="IAgentFamily" />
    ///         and NOT an <see cref="IStaticAgentFamily" />, and only static families contribute to
    ///         <c>Capabilities</c> — so no <c>wolverinedb://</c> agent Uri has ever appeared there on any node,
    ///         capable or not, and per-agent matching would find zero capable nodes everywhere. Second,
    ///         <c>Capabilities</c> is a startup snapshot, while this family's agent list GROWS at runtime as
    ///         tenant databases are added; matching per agent would strand every later-added tenant database's
    ///         durability agent. Whether a node can run these agents is genuinely a per-node property —
    ///         <c>Durability.DurabilityAgentEnabled</c> turns the whole family on or off — so that is what gets
    ///         published.
    ///     </para>
    /// </remarks>
    public static readonly Uri DurabilityCapabilityUri = new("wolverine://durability-agents-enabled");

    private readonly IWolverineRuntime _runtime;
    private readonly List<MultiTenantedMessageStore> _multiTenanted = new();
    private readonly Dictionary<MultiTenantedMessageStore, ThrottledTenantRefresh> _tenantRefreshes = new();
    private ImHashMap<Uri, IMessageStore> _services = ImHashMap<Uri, IMessageStore>.Empty;
    private ImHashMap<Type, IMessageStore> _ancillaryStores = ImHashMap<Type, IMessageStore>.Empty;
    private bool _onlyOneDatabase;

    /// <summary>
    /// GH-6458. The rebuilt receivers' inbox releases that could not be made in one database, run before the next inbox
    /// write to it. Shared by every multi-tenanted store and the delegating inbox of this runtime.
    /// </summary>
    internal DeferredInboxReleases DeferredReleases { get; } = new();

    // GH-7158. One write brake per ancillary store, shared by every listener of this runtime, as the tenant databases'
    // brakes are shared in MultiTenantedMessageStore (GH-4659). Written under _brakeLock, read without it
    private ImHashMap<IMessageStore, TenantWriteBrake> _ancillaryBrakes = ImHashMap<IMessageStore, TenantWriteBrake>.Empty;
    private readonly object _brakeLock = new();

    /// <summary>
    /// GH-7158. The write brake of a single-database ancillary store, or null for a store that has none: the main store,
    /// which pauses the listener for inbox recovery instead, and a multi-tenanted store, whose tenant databases have
    /// brakes of their own inside it
    /// </summary>
    internal TenantWriteBrake? AncillaryWriteBrakeFor(IMessageStore store)
    {
        if (store is MultiTenantedMessageStore || ReferenceEquals(store, Main) ||
            (Main is MultiTenantedMessageStore tenanted && ReferenceEquals(store, tenanted.Main)))
        {
            return null;
        }

        if (_ancillaryBrakes.TryFind(store, out var brake)) return brake;

        lock (_brakeLock)
        {
            if (_ancillaryBrakes.TryFind(store, out brake)) return brake;

            brake = new TenantWriteBrake(_runtime.DurabilitySettings.TenantWriteBrakeCycle);
            _ancillaryBrakes = _ancillaryBrakes.AddOrUpdate(store, brake);
            return brake;
        }
    }

    public MessageStoreCollection(IWolverineRuntime runtime, IEnumerable<IMessageStore> stores, IEnumerable<AncillaryMessageStore> ancillaryMessageStores) 
    {
        _runtime = runtime;

        foreach (var store in stores.Concat(ancillaryMessageStores.Select(x => x.Inner)))
        {
            if (store is MultiTenantedMessageStore multiTenanted)
            {
                // GH-6458. One registry of deferred releases for the runtime, keyed by each database's own store
                multiTenanted.DeferredReleases = DeferredReleases;
                _multiTenanted.Add(multiTenanted);
                _tenantRefreshes[multiTenanted] =
                    new ThrottledTenantRefresh(multiTenanted.Source,
                        () => _runtime.Options.Durability.TenantDatabaseListStaleTime);
                categorizeStore(multiTenanted.Main);
            }
            else
            {
                categorizeStore(store);
            }
        }

        foreach (var ancillaryMessageStore in ancillaryMessageStores)
        {
            if (!_services.TryFind(ancillaryMessageStore.Inner.Uri, out var store))
            {
                store = ancillaryMessageStore.Inner;
            }
            
            _ancillaryStores = _ancillaryStores.AddOrUpdate(ancillaryMessageStore.MarkerType, store);
        }

        if (_services.Count() == 1)
        {
            _onlyOneDatabase = !_multiTenanted.Any();

            // Make sure in this case that the one, single store is really
            // the "Main" store. And do it early so that this happens
            // before we get to storage building
            var messageStore = _services.Enumerate().Single().Value;
            messageStore.PromoteToMain(_runtime);
            Main = messageStore;
        }
        else
        {
            var mains = _services.Enumerate().Select(x => x.Value).Where(x => x.Role == MessageStoreRole.Main)
                .ToArray();
            if (mains.Length == 1)
            {
                if (TryFindMultiTenantedForMainStore(mains[0], out var tenanted))
                {
                    Main = tenanted;
                }
                else
                {
                    Main = mains[0];
                }
            }
        }
        
    }

    /// <summary>
    /// GH-4902. Every distinct message store, main and ancillary, with each multi-tenanted store represented by
    /// its main database
    /// </summary>
    internal IReadOnlyList<IMessageStore> AllStores()
    {
        return _services.Enumerate().Select(x => x.Value).ToArray();
    }

    /// <summary>
    /// GH-4902. The envelope id generation every one of these stores prefers, or null when there are no stores,
    /// any store has no preference, or they disagree
    /// </summary>
    internal static EnvelopeIdGeneration? AgreedEnvelopeIdGeneration(IReadOnlyList<IMessageStore> stores)
    {
        if (stores.Count == 0) return null;

        var preferences = stores.Select(x => x.PreferredEnvelopeIdGeneration).Distinct().ToArray();
        return preferences.Length == 1 ? preferences[0] : null;
    }

    /// <summary>
    /// GH-6187. Every ancillary message store, with a multi-tenanted one as itself so it can still route by tenant
    /// </summary>
    internal IEnumerable<IMessageStore> AncillaryStores()
    {
        return _ancillaryStores.Enumerate().Select(x => x.Value).Distinct();
    }

    public bool HasAnyAncillaryStores()
    {
        return !_ancillaryStores.IsEmpty;
    }

    public IReadOnlyList<MultiTenantedMessageStore> MultiTenanted => _multiTenanted;

    // GH-5435. Agent Uris that two different databases turned out to share. Remembered, so a tenant database
    // discovered later with one of these Uris is qualified too, whatever order the databases were found in
    private readonly HashSet<Uri> _ambiguousAgentUris = new();

    // GH-5840. Durability agents of tenant databases deregistered from the fleet. The leader drops these from
    // every assignment evaluation, so a node that still runs one is told to stop it and none is ever placed again.
    // A store that comes back with the same Uri (a readmitted tenant) takes its agent off this list.
    private ImmutableHashSet<Uri> _removedAgentUris = ImmutableHashSet<Uri>.Empty;

    internal IReadOnlySet<Uri> RemovedAgentUris => _removedAgentUris;

    internal void MarkAgentsRemoved(IEnumerable<Uri> agentUris)
    {
        foreach (var uri in agentUris)
        {
            ImmutableInterlocked.Update(ref _removedAgentUris, x => x.Add(uri));
        }
    }

    /// <summary>
    ///     GH-5840. Whether the store's database is one this node must never take out: the main database, which a
    ///     tenant can point at too
    /// </summary>
    internal bool IsMainDatabase(IMessageStore store)
    {
        return _services.TryFind(store.Uri, out var existing) && existing.Role == MessageStoreRole.Main;
    }

    /// <summary>
    ///     GH-5840. Take a removed tenant database out of this collection, so nothing on this node enumerates it,
    ///     builds an agent for it or finds it by Uri, and remember its agent as removed. By Uri: the source only
    ///     hands over a store when no live tenant uses that database, and the instance registered here may be
    ///     another tenant's store over the same database. Idempotent.
    /// </summary>
    internal bool Deregister(IMessageStore store)
    {
        if (IsMainDatabase(store)) return false;

        MarkAgentsRemoved([store.Uri]);

        lock (_categorizeLock)
        {
            if (!_services.TryFind(store.Uri, out var existing) || existing.Role == MessageStoreRole.Main) return false;

            _services = _services.Without(store.Uri);
            return true;
        }
    }

    /// <summary>
    ///     GH-5840. When a removed tenant's store instance is the one registered for its database, but another store
    ///     still covers that database for a live tenant, register the other one instead. Returns false when this
    ///     instance was not the registered one.
    /// </summary>
    internal bool IsRegistered(IMessageStore store)
    {
        return _services.TryFind(store.Uri, out var existing) && ReferenceEquals(existing, store);
    }

    internal bool ReplaceRegistration(IMessageStore store, IMessageStore replacement)
    {
        lock (_categorizeLock)
        {
            if (!_services.TryFind(store.Uri, out var existing) || !ReferenceEquals(existing, store)) return false;

            _services = _services.AddOrUpdate(store.Uri, replacement);
            return true;
        }
    }

    private readonly object _categorizeLock = new();

    private void categorizeStore(IMessageStore store)
    {
        lock (_categorizeLock)
        {
            categorizeStoreUnlocked(store);
        }

        if (_removedAgentUris.Contains(store.Uri))
        {
            ImmutableInterlocked.Update(ref _removedAgentUris, x => x.Remove(store.Uri));
        }
    }

    private void categorizeStoreUnlocked(IMessageStore store)
    {
        disambiguateAgentUri(store);

        if (_services.TryFind(store.Uri, out var existing))
        {
            if (store.Role == MessageStoreRole.Main && existing.Role != MessageStoreRole.Main)
            {
                _services = _services.AddOrUpdate(store.Uri, store);
            }
        }
        else
        {
            _services = _services.AddOrUpdate(store.Uri, store);
        }
    }

    /// <summary>
    /// GH-5435. A relational store's agent Uri leaves out the server port, so two tenant databases with one name
    /// on one host but different ports used to share a Uri. Only the first then got a durability agent, and
    /// the second database's scheduled messages were never released and its dead nodes' work never recovered.
    /// When that happens, each of the databases that is not the main store switches to a Uri that carries its
    /// port. A configuration without the collision keeps the Uri it always had.
    /// </summary>
    private void disambiguateAgentUri(IMessageStore store)
    {
        if (store.Role == MessageStoreRole.Main || store is not IPortQualifiedAgentUri qualifiable) return;

        if (_ambiguousAgentUris.Contains(store.Uri))
        {
            qualifiable.UsePortQualifiedUri();
            return;
        }

        if (!_services.TryFind(store.Uri, out var existing) || ReferenceEquals(existing, store)) return;

        // The same database reached twice (one database serving several tenant ids, say) is not a collision
        if (existing is not IPortQualifiedAgentUri other || other.AgentUriPort == qualifiable.AgentUriPort) return;

        var shared = store.Uri;
        _ambiguousAgentUris.Add(shared);
        qualifiable.UsePortQualifiedUri();

        if (existing.Role != MessageStoreRole.Main)
        {
            _services = _services.Without(shared);
            other.UsePortQualifiedUri();
            _services = _services.AddOrUpdate(existing.Uri, existing);
        }
    }

    private bool _hasInitialized;
    internal async ValueTask InitializeAsync()
    {
        if (_hasInitialized) return;
        _hasInitialized = true;

        foreach (var tenantedMessageStore in _multiTenanted)
        {
            await tenantedMessageStore.InitializeAsync(_runtime);
            await tenantedMessageStore.Source.RefreshAsync();
            foreach (var store in tenantedMessageStore.Source.AllActive())
            {
                categorizeStore(store);
            }
        }
        
        _onlyOneDatabase = _services.Count() == 1 && !_multiTenanted.Any();

        var mains = _services.Enumerate().Select(x => x.Value)
            .Where(x => x.Role == MessageStoreRole.Main).ToArray();

        // GH-3226: opt-in reconciliation for >1 Main store (e.g. an event-store-integrated main plus a
        // database-backed transport that also claims Main). The policy designates the store to keep as
        // Main and we demote the rest to Ancillary, rather than throwing.
        if (mains.Length > 1 && _runtime.Options.Durability.ResolveMainStoreOnConflict is { } resolveMain)
        {
            var chosen = resolveMain(mains);
            if (chosen != null && mains.Contains(chosen))
            {
                foreach (var demoted in mains.Where(x => !ReferenceEquals(x, chosen)))
                {
                    demoted.DemoteToAncillary();
                }

                mains = [chosen];
            }
        }

        if (mains.Length > 1)
        {
            throw new InvalidWolverineStorageConfigurationException(
                $"There must be exactly one message store tagged as the 'main' store, you may need to mark all but one message store as 'ancillary'. Found multiples: {mains.Select(x => x.Uri.ToString()).Join(", ")}");
        }

        if (mains.Length == 1)
        {
            if (TryFindMultiTenantedForMainStore(mains[0], out var tenanted))
            {
                Main = tenanted;
            }
            else
            {
                Main = mains[0];
            }
            
            return;
        }

        if (!_services.IsEmpty || _multiTenanted.Any())
        {
            throw new InvalidWolverineStorageConfigurationException(
                "There are valid message stores for this Wolverine system, but none has been designated as the 'Main' store");
        }

        Main = new NullMessageStore();
    }

    public IMessageStore Main { get; private set; } = new NullMessageStore();

    public DatabaseCardinality Cardinality()
    {
        if (_services.IsEmpty && !_multiTenanted.Any()) return DatabaseCardinality.None;
        
        if (_onlyOneDatabase) return DatabaseCardinality.Single;

        if (!_multiTenanted.Any()) return DatabaseCardinality.Single;

        if (_multiTenanted.Any(x => x.Source.Cardinality == DatabaseCardinality.DynamicMultiple))
            return DatabaseCardinality.DynamicMultiple;

        return DatabaseCardinality.StaticMultiple;
    }
    
    public async ValueTask<IReadOnlyList<IMessageStore>> FindAllAsync()
    {
        if (_onlyOneDatabase) return [Main];
        
        foreach (var tenantedMessageStore in _multiTenanted)
        {
            if (tenantedMessageStore.Source.Cardinality == DatabaseCardinality.DynamicMultiple)
            {
                await refreshTenantedDatabaseList(tenantedMessageStore);
            }
        }

        return new List<IMessageStore>(_services.Enumerate().Select(x => x.Value));
    }
    
    /// <summary>
    /// Find all message stores that can be cast to the type T
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public async ValueTask<IReadOnlyList<T>> FindAllAsync<T>()
    {
        foreach (var tenantedMessageStore in _multiTenanted)
        {
            if (tenantedMessageStore.Source.Cardinality == DatabaseCardinality.DynamicMultiple)
            {
                await refreshTenantedDatabaseList(tenantedMessageStore);
            }
        }

        return _services.Enumerate().Select(x => x.Value).OfType<T>().ToList();
    }

    private async ValueTask refreshTenantedDatabaseList(MultiTenantedMessageStore tenantedMessageStore,
        bool force = false)
    {
        // GH-4267. Throttled, because every FindAllAsync() lands here and some of those callers are
        // retried. Categorizing below is not throttled: it is in-memory, and a store the source
        // created for a single-tenant lookup has to reach _services either way.
        //
        // force=true comes from FindDatabaseAsync, which only refreshes BECAUSE a lookup missed -- see
        // MaybeRefreshAsync. It still joins an in-flight refresh; it only declines to be answered from a
        // list the window is vouching for.
        await _tenantRefreshes[tenantedMessageStore].MaybeRefreshAsync(force);

        foreach (var store in tenantedMessageStore.Source.AllActive())
        {
            categorizeStore(store);
        }
    }

    public async ValueTask<IMessageStore?> FindDatabaseAsync(Uri uri)
    {
        if (_services.TryFind(uri, out var service))
        {
            return service;
        }

        // Force dynamic tenanted databases to refresh. Genuinely forced: this is the path where a newly
        // provisioned tenant database has to be found now, and the staleness window must not answer for it.
        foreach (var tenantedMessageStore in _multiTenanted)
        {
            if (tenantedMessageStore.Source.Cardinality == DatabaseCardinality.DynamicMultiple)
            {
                await refreshTenantedDatabaseList(tenantedMessageStore, force: true);
            }
        }
        
        // Try the lookup again
        if (_services.TryFind(uri, out service))
        {
            return service;
        }

        // We're going to force it to probe for missing DBs every time instead
        // of using a cached null in case it really does get added back later
        return null;
    }
 
    /// <summary>
    /// Find every message store that could hold data for one tenant. There is normally exactly one, but a
    /// modular monolith can have a tenanted ancillary store alongside the main one.
    /// </summary>
    /// <remarks>
    /// On a single-database deployment -- including conjoined tenancy, where every tenant shares one
    /// database -- this is the main store, exactly as <see cref="FindAllAsync()" /> and
    /// <see cref="FindDatabasesAsync" /> answer for that case.
    ///
    /// The tenant-aware counterpart to <see cref="FindDatabaseAsync" />. Callers that want to work against
    /// one tenant's storage directly -- querying its dead letters without hydrating every message body, say
    /// -- would otherwise have to walk <see cref="MultiTenanted" /> and resolve the tenant by hand.
    /// </remarks>
    public async ValueTask<IReadOnlyList<IMessageStore>> FindForTenantAsync(string tenantId)
    {
        // GH-4273. The same guard FindAllAsync and FindDatabasesAsync open with. Without it this returns an
        // EMPTY list for every tenant on a single-database deployment -- which is exactly the shape of
        // conjoined tenancy, where every tenant lives in one database behind a tenant_id column and
        // _multiTenanted is therefore empty. A caller asking for one tenant's storage got nothing back and
        // no error: for the dead letter query this method exists to serve, that reads as "this tenant is
        // clean" while its dead letter table is full.
        if (_onlyOneDatabase) return [Main];

        var list = new List<IMessageStore>();

        foreach (var tenantedMessageStore in _multiTenanted)
        {
            var store = await tenantedMessageStore.Source.FindAsync(tenantId);
            if (store != null)
            {
                list.Add(store);
                continue;
            }

            // A tenant this process has not seen yet may have been added elsewhere since the last refresh.
            if (tenantedMessageStore.Source.Cardinality == DatabaseCardinality.DynamicMultiple)
            {
                await tenantedMessageStore.Source.RefreshAsync();
            }

            store = await tenantedMessageStore.Source.FindAsync(tenantId);
            if (store != null)
            {
                list.Add(store);
            }
        }

        return list;
    }

    public async ValueTask<IReadOnlyList<IMessageStore>> FindDatabasesAsync(Uri[] uris)
    {
        if (_onlyOneDatabase) return [Main];
        
        var list = new List<IMessageStore>();
        foreach (var uri in uris)
        {
            var db = await FindDatabaseAsync(uri);
            if (db != null)
            {
                list.Add(db);
            }
        }

        return list;
    }

    public IMessageStore FindAncillaryStore(Type markerType)
    {
        if (_ancillaryStores.TryFind(markerType, out var store)) return store;

        throw new ArgumentOutOfRangeException(nameof(markerType),
            $"No known ancillary store for type {markerType.FullNameInCode()}. Known stores exist for {_ancillaryStores.Enumerate().Select(x => x.Key.FullNameInCode()).Join(", ")}");
    }

    public async Task DrainAsync()
    {
        foreach (var entry in _services.Enumerate())
        {
            await entry.Value.DrainAsync();
        }
    }

    public async Task MigrateAsync()
    {
        var stores = await FindAllAsync();
        foreach (var store in stores)
        {
            await store.Admin.MigrateAsync();
        }
    }

    /// <summary>
    ///     Verify that every store's durable storage has actually been provisioned, throwing when it has
    ///     not. The counterpart to <see cref="MigrateAsync" /> for a system that provisions its storage ahead
    ///     of startup instead of building it there, and it has to cover the same set of stores: an ancillary
    ///     store whose schema was never provisioned fails whenever something first uses it, which can be a
    ///     long way from startup.
    /// </summary>
    /// <remarks>
    ///     GH-4166: this asks each store's cheap <see cref="IMessageStoreAdmin.AssertStorageProvisionedAsync" />,
    ///     NOT the full schema diff behind <see cref="IMessageStoreAdmin.AssertStorageExistsAsync" />. Startup
    ///     under AutoCreate.None must not pay for the introspection that setting exists to avoid.
    /// </remarks>
    public async Task AssertStorageProvisionedAsync(CancellationToken token)
    {
        var stores = await FindAllAsync();
        var exceptions = new List<Exception>();

        foreach (var store in stores)
        {
            try
            {
                await store.Admin.AssertStorageProvisionedAsync(token);
            }
            catch (Exception e)
            {
                exceptions.Add(e);
            }
        }

        if (exceptions.Count != 0)
        {
            throw new AggregateException(exceptions);
        }
    }

    public string Scheme => PersistenceConstants.AgentScheme;

    /// <summary>
    ///     GH-5601: the durability agents only go to nodes running the Durability workload
    /// </summary>
    public NodeWorkloads RequiredWorkload => NodeWorkloads.Durability;
    public async ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync()
    {
        var stores = await FindAllAsync<IMessageStoreWithAgentSupport>();
        return stores.Select(x => x.Uri).ToList();
    }

    public async ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
    {
        var database = await FindDatabaseAsync(uri);
        if (database is IMessageStoreWithAgentSupport agentSupport)
        {
            return agentSupport.BuildAgent(wolverineRuntime);
        }

        throw new ArgumentOutOfRangeException(nameof(uri), $"No database with Uri {uri} supports a durability agent");
    }

    public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync()
    {
        return AllKnownAgentsAsync();
    }

    public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
    {
        // GH-3785: a shard database's durability agent follows that database's event-subscription agents,
        // so the database attracts one node's connection pool instead of two. Depends on
        // NodeAgentController evaluating this family AFTER the event-subscription family. A database with
        // no projection agents in the grid falls back to the even spread.
        // GH-5840: before anything is placed, so a removed tenant database's agent is stopped wherever it runs
        // and never reassigned, however many times a node reports the removal
        foreach (var uri in _removedAgentUris)
        {
            assignments.Drop(uri, UnplacedReason.TenantRemoved);
        }

        var preference = DurabilityProjectionAffinity.BuildPreference(assignments);
        assignments.DistributeEvenlyWithAffinity(Scheme, preference.NodeFor, NodeCanRunDurabilityAgents);

        // The fallback is silent by design, so say out loud how much of it engaged -- see
        // DurabilityAffinityPreference. Logged only when the numbers move.
        _affinityLogger ??= _runtime.LoggerFactory.CreateLogger<MessageStoreCollection>();
        preference.ReportTo(_affinityLogger, ref _lastAffinityReport);

        WarnIfNoCapableNode(assignments, _affinityLogger, ref _warnedAboutNoCapableNode);

        return ValueTask.CompletedTask;
    }

    private ILogger? _affinityLogger;
    private (int Known, int Considered, int Matched) _lastAffinityReport;
    private bool _warnedAboutNoCapableNode;

    /// <summary>
    ///     GH-3954. Whether a node has published <see cref="DurabilityCapabilityUri" /> — i.e. it started with
    ///     <c>Durability.DurabilityAgentEnabled</c> on and registered this family.
    /// </summary>
    internal static bool NodeCanRunDurabilityAgents(AssignmentGrid.Node node)
    {
        return node.Capabilities.Contains(DurabilityCapabilityUri);
    }

    /// <summary>
    ///     GH-3954. The reported failure was silent: every queue table read zero while a nine-day backlog of
    ///     unrecovered envelopes sat in wolverine_outgoing_envelopes. Leaving the agents unassigned stops the
    ///     five-minute reassignment churn but is just as quiet on its own, so name the condition and the
    ///     setting that causes it. Latched so it is said once per transition, not every evaluation.
    /// </summary>
    internal static void WarnIfNoCapableNode(AssignmentGrid assignments, ILogger logger, ref bool alreadyWarned)
    {
        if (assignments.Nodes.Any(NodeCanRunDurabilityAgents))
        {
            alreadyWarned = false;
            return;
        }

        if (alreadyWarned)
        {
            return;
        }

        alreadyWarned = true;
        // GH-5601: two causes now, and the message names both, because they look the same from here: the leader
        // only sees that no node published the durability marker.
        logger.LogWarning(
            "No node in this Wolverine cluster can run durability agents, so none were assigned and no outgoing envelope recovery, scheduled message processing or node reassignment will happen for any message store. Either every node started with Durability.DurabilityAgentEnabled = false, or no live node runs the Durability workload (Durability.Workloads). Start at least one node with DurabilityAgentEnabled and the Durability workload.");
    }

    internal async Task<IAgent> StartScheduledJobProcessing(IWolverineRuntime runtime)
    {
        // First, find all unique message stores
        var stores = await FindAllAsync();
        var agents = stores.Select(x => x.StartScheduledJobs(runtime));
        return new CompositeAgent(new Uri("internal://scheduledjobs"), agents);
    }

    public bool TryFindMultiTenantedForMainStore(IMessageStore store, out MultiTenantedMessageStore multiTenanted)
    {
        multiTenanted = _multiTenanted.FirstOrDefault(x => x.Main.Uri == store.Uri)!;
        return multiTenanted != null;
    }

    /// <summary>
    ///     GH-5733. Solo mode's startup release, for every store that is not the main one (or a tenant database of
    ///     it), which <see cref="NodeAgentController.StartSoloModeAsync" /> releases on its own. Solo mode means this
    ///     is the only node, so whatever any node owned is released, as it is in the main store.
    /// </summary>
    internal async Task ReleaseAllOwnershipOfAncillaryStoresAsync()
    {
        if (_ancillaryStores.IsEmpty) return;

        var mainStores = new HashSet<IMessageStore>(ReferenceEqualityComparer.Instance) { Main };
        if (_runtime.Storage is MultiTenantedMessageStore mainTenanted)
        {
            mainStores.Add(mainTenanted.Main);
        }

        var released = new HashSet<IMessageStore>(ReferenceEqualityComparer.Instance);
        foreach (var store in _ancillaryStores.Enumerate().Select(x => x.Value))
        {
            if (mainStores.Contains(store) || !released.Add(store)) continue;

            try
            {
                // A multi-tenanted store releases in its main database and in every tenant database
                await store.Admin.ReleaseAllOwnershipAsync();
            }
            catch (Exception e)
            {
                _runtime.Logger.LogError(e,
                    "Error while releasing node ownership in ancillary message store {Store} at Solo mode startup. Envelopes it still holds for this node are recovered once their owner is released",
                    store.Uri);
            }
        }
    }

    /// <summary>
    ///     GH-6864. The rest of a stale node's ejection: release the rows it owned in every message database that the
    ///     node persistence's own <c>DeleteAsync</c> did not reach. That is every ancillary store, and every tenant
    ///     database of a multi-tenanted ancillary store. The main store already released the node's rows in its own
    ///     database and, for a multi-tenanted main store, in its tenant databases. Best-effort and in parallel; a
    ///     database that cannot be reached is logged and left to its own orphan sweep. Never throws.
    /// </summary>
    internal async Task ReleaseOwnershipOfEjectedNodeAsync(int nodeNumber, ILogger logger)
    {
        IReadOnlyList<IMessageStore> all;
        try
        {
            // Refreshes the tenant database lists of dynamic tenancy, throttled
            all = await FindAllAsync();
        }
        catch (Exception e)
        {
            logger.LogWarning(e,
                "Could not refresh the tenant database lists while ejecting node number {NodeNumber}; releasing its envelopes in the databases already known",
                nodeNumber);
            all = _services.Enumerate().Select(x => x.Value).ToArray();
        }

        var releasedByDelete = new HashSet<IMessageStore>(ReferenceEqualityComparer.Instance) { Main };
        if (Main is MultiTenantedMessageStore tenanted)
        {
            foreach (var database in tenanted.ActiveDatabases()) releasedByDelete.Add(database);
        }

        var others = all.Where(x => !releasedByDelete.Contains(x) && x is not NullMessageStore).ToArray();
        if (others.Length == 0) return;

        await EjectedNodeRelease.ReleaseAsync(others, nodeNumber, logger);
    }

    /// <summary>
    ///     GH-6863. Release this node's outbox rows (<c>owner_id = 0</c>) in every message database, or in only the
    ///     databases given, after it found that it had been ejected while it was still alive. The inbox rows are left
    ///     alone wherever the store can release the outbox on its own (<see cref="IReleaseOutgoingOwnership" />).
    ///     Best-effort and in parallel; answers the databases it could not release, for the caller to retry.
    /// </summary>
    internal async Task<IReadOnlyList<IMessageStore>> ReleaseOutgoingOwnershipAsync(int nodeNumber,
        IReadOnlyList<IMessageStore>? only, ILogger logger)
    {
        IReadOnlyList<IMessageStore> targets;
        if (only != null)
        {
            targets = only;
        }
        else
        {
            try
            {
                targets = await FindAllAsync();
            }
            catch (Exception e)
            {
                logger.LogWarning(e,
                    "Could not refresh the tenant database lists while releasing the outbox rows of node {NodeNumber}; releasing them in the databases already known",
                    nodeNumber);
                targets = _services.Enumerate().Select(x => x.Value).ToArray();
            }
        }

        var databases = targets.Where(x => x is not NullMessageStore)
            .Distinct(ReferenceEqualityComparer.Instance).Cast<IMessageStore>().ToArray();

        var failed = new System.Collections.Concurrent.ConcurrentBag<IMessageStore>();
        await Parallel.ForEachAsync(databases,
            new ParallelOptions { MaxDegreeOfParallelism = EjectedNodeRelease.MaxParallelism },
            async (database, _) =>
            {
                try
                {
                    if (database is IReleaseOutgoingOwnership outgoing)
                    {
                        await outgoing.ReleaseOutgoingOwnershipAsync(nodeNumber);
                    }
                    else
                    {
                        await database.Admin.ReleaseAllOwnershipAsync(nodeNumber);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Shutting down, and the shutdown releases everything this node owns anyway
                }
                catch (Exception e)
                {
                    failed.Add(database);
                    logger.LogWarning(e,
                        "Could not release the outbox rows of node {NodeNumber} in message store {Store}; trying again on the next heartbeat",
                        nodeNumber, database.Uri);
                }
            });

        return failed.ToArray();
    }

    public async Task ReleaseAllOwnershipAsync(int nodeNumber)
    {
        // Best-effort, per store. This runs during teardown — including after a FAILED or partial
        // startup, where an ancillary store's schema (e.g. wolverine_incoming_envelopes) may never
        // have been created and the release UPDATE throws (PostgreSQL 42P01, etc.). Releasing
        // ownership is itself optional: any envelopes left as owner_id = nodeNumber are reclaimed by
        // the durability agent's recovery polling on the next live node. So a single failing store
        // must not abort releasing the others, nor surface as an unhandled teardown error that masks
        // the real startup failure. See GH-3123.
        foreach (var store in _services.Enumerate().Select(x => x.Value))
        {
            try
            {
                await store.Admin.ReleaseAllOwnershipAsync(nodeNumber);
            }
            catch (Exception e)
            {
                _runtime.Logger.LogDebug(e,
                    "Error while releasing node ownership for message store {Store} during teardown. This is safe to ignore; ownership is reclaimed by recovery polling.",
                    store.Name);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        var stores = _services.Enumerate().Select(x => x.Value).ToArray();
        return stores.MaybeDisposeAllAsync();
    }

    public async Task ReplayDeadLettersAsync(Guid[] ids)
    {
        foreach (var database in await FindAllAsync())
        {
            await database.DeadLetters.ReplayAsync(new(ids), CancellationToken.None);
        }
    }

    public async Task ReplayDeadLettersAsync(string tenantId, Guid[] ids)
    {
        foreach (var tenantedMessageStore in _multiTenanted)
        {
            if (tenantedMessageStore.Source.Cardinality == DatabaseCardinality.DynamicMultiple)
            {
                await tenantedMessageStore.Source.RefreshAsync();
            }
            
            var tenanted = await tenantedMessageStore.Source.FindAsync(tenantId);
            if (tenanted != null)
            {
                await tenanted.DeadLetters.ReplayAsync(new(ids), CancellationToken.None);
            }
        }
    }

    public async Task DiscardDeadLettersAsync(Guid[] ids)
    {
        foreach (var database in await FindAllAsync())
        {
            await database.DeadLetters.DiscardAsync(new(ids), CancellationToken.None);
        }
    }

    public async Task DiscardDeadLettersAsync(string tenantId, Guid[] ids)
    {
        foreach (var tenantedMessageStore in _multiTenanted)
        {
            if (tenantedMessageStore.Source.Cardinality == DatabaseCardinality.DynamicMultiple)
            {
                await tenantedMessageStore.Source.RefreshAsync();
            }
            
            var tenanted = await tenantedMessageStore.Source.FindAsync(tenantId);
            if (tenanted != null)
            {
                await tenanted.DeadLetters.DiscardAsync(new(ids), CancellationToken.None);
            }
        }
    }

    private async Task<List<IMessageStore>> findStoresAsync(DeadLetterEnvelopeGetRequest request)
    {
        var list = new List<IMessageStore>();
        if (request.DatabaseUri != null)
        {
            var store = await FindDatabaseAsync(request.DatabaseUri);
            if (store != null)
            {
                list.Add(store);
            }
        }
        else if (request.TenantId != null)
        {
            list.AddRange(await FindForTenantAsync(request.TenantId));
        }
        else
        {
            list.AddRange(await FindAllAsync());
        }

        return list;
    }

    public async Task<IReadOnlyList<DeadLetterEnvelopeResults>> FetchDeadLetterEnvelopesAsync(
        DeadLetterEnvelopeGetRequest request, CancellationToken cancellation)
    {
        var query = new DeadLetterEnvelopeQuery
        {
            PageSize = (int)request.Limit,
            PageNumber = request.PageNumber,
            MessageType = request.MessageType,
            ExceptionType = request.ExceptionType,
            ExceptionMessage = request.ExceptionMessage,
            Replayable = request.Replayable,
            Range = new TimeRange(request.From, request.Until),
            ExceptionMessageMatch = request.ExceptionMessageMatch,
            FailureGroup = request.FailureGroup,
            SagaId = request.SagaId,
            Tag = request.Tag,
            Archived = request.Archived
        };

        var stores = await findStoresAsync(request);
        var list = new List<DeadLetterEnvelopeResults>();
        foreach (var store in stores)
        {
            var result = await store.DeadLetters.QueryAsync(query, cancellation);
            result.DatabaseUri = store.Uri;
            foreach (var envelope in result.Envelopes)
            {
                envelope.TryReadData(_runtime);
            }
            
            list.Add(result);
        }

        return list;
    }


    public bool HasAncillaryStoreFor(Type applicationType)
    {
        return _ancillaryStores.Contains(applicationType);
    }

    /// <summary>
    /// Every marker type that identifies an ancillary store -- a Marten or Polecat store interface,
    /// or an EF Core DbContext enrolled with Enroll&lt;T&gt;(). Used to associate a handler with an
    /// ancillary store when it takes one of these as a dependency instead of naming it with an
    /// attribute. See GH-3870.
    /// </summary>
    internal IEnumerable<Type> AncillaryMarkerTypes()
    {
        return _ancillaryStores.Enumerate().Select(x => x.Key);
    }

    private ImHashMap<string, IMessageStore> _messageTypeToAncillaryStore = ImHashMap<string, IMessageStore>.Empty;

    /// <summary>
    /// Register a mapping from a message type name to an ancillary store.
    /// Used so that DurableReceiver can persist incoming envelopes in the
    /// correct ancillary store when the handler targets a different database.
    /// </summary>
    internal void MapMessageTypeToAncillaryStore(string messageTypeName, Type ancillaryMarkerType)
    {
        if (_ancillaryStores.TryFind(ancillaryMarkerType, out var store))
        {
            _messageTypeToAncillaryStore = _messageTypeToAncillaryStore.AddOrUpdate(messageTypeName, store);
        }
    }

    /// <summary>
    /// Try to find the ancillary store that should be used to persist an incoming
    /// envelope based on the handler's [MartenStore] attribute. Returns null if
    /// the message type's handler uses the main store.
    /// </summary>
    public IMessageStore? TryFindAncillaryStoreForMessageType(string? messageTypeName)
    {
        if (messageTypeName == null) return null;
        return _messageTypeToAncillaryStore.TryFind(messageTypeName, out var store) ? store : null;
    }

    private ImHashMap<string, IMessageStore> _endpointMessageTypeToAncillaryStore =
        ImHashMap<string, IMessageStore>.Empty;

    // Every (endpoint, message type) pair that a sticky handler chain has spoken for, including the
    // ones that target the MAIN store and therefore have no entry in the map above.
    private ImHashMap<string, bool> _endpointMessageTypeIsStickyRouted = ImHashMap<string, bool>.Empty;

    private static string endpointMessageTypeKey(Uri endpointUri, string messageTypeName)
    {
        return $"{endpointUri}|{messageTypeName}";
    }

    /// <summary>
    /// Register the store that owns a message type's inbox row <i>at one specific endpoint</i>. A message
    /// type handled by several sticky handlers has a different answer per endpoint, which the message
    /// type keyed map above cannot represent -- there the chains collide on one key and the last one
    /// registered wins for every endpoint. See GH-3886.
    /// </summary>
    /// <param name="ancillaryMarkerType">
    /// Null when the sticky chain targets the main store. The pair is still recorded so that
    /// <see cref="TryFindAncillaryStoreForMessageType(Uri?,string?)"/> answers "main" rather than falling
    /// through to a sibling endpoint's ancillary store.
    /// </param>
    internal void MapEndpointMessageTypeToAncillaryStore(Uri endpointUri, string messageTypeName,
        Type? ancillaryMarkerType)
    {
        var key = endpointMessageTypeKey(endpointUri, messageTypeName);

        // First chain registered wins, to agree with the handler that will actually run:
        // HandlerGraph.HandlerFor(messageType, endpoint) selects the first chain bound to the endpoint, and this
        // loop walks the chains in that same order. Routing the envelope to a store chosen by a chain
        // that never executes is how GH-3870 left envelopes stranded in the wrong database.
        if (_endpointMessageTypeIsStickyRouted.Contains(key)) return;
        _endpointMessageTypeIsStickyRouted = _endpointMessageTypeIsStickyRouted.AddOrUpdate(key, true);

        if (ancillaryMarkerType != null && _ancillaryStores.TryFind(ancillaryMarkerType, out var store))
        {
            _endpointMessageTypeToAncillaryStore = _endpointMessageTypeToAncillaryStore.AddOrUpdate(key, store);
        }
    }

    /// <summary>
    /// Try to find the ancillary store that should persist an incoming envelope, preferring the answer
    /// registered for the endpoint the envelope actually arrived on. Falls back to the message type wide
    /// answer for any endpoint that has no sticky handler of its own. Returns null when the main store
    /// should be used.
    /// </summary>
    public IMessageStore? TryFindAncillaryStoreForMessageType(Uri? endpointUri, string? messageTypeName)
    {
        if (messageTypeName == null) return null;

        if (endpointUri != null)
        {
            var key = endpointMessageTypeKey(endpointUri, messageTypeName);

            if (_endpointMessageTypeToAncillaryStore.TryFind(key, out var byEndpoint))
            {
                return byEndpoint;
            }

            // A sticky handler here that targets the main store must not inherit a sibling endpoint's
            // ancillary store from the message type keyed fallback
            if (_endpointMessageTypeIsStickyRouted.Contains(key))
            {
                return null;
            }
        }

        return TryFindAncillaryStoreForMessageType(messageTypeName);
    }
}

public class InvalidWolverineStorageConfigurationException : Exception
{
    public InvalidWolverineStorageConfigurationException(string? message) : base(message)
    {
    }
}