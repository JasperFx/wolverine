using ImTools;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Wolverine.Runtime;

namespace Wolverine.Runtime.Agents;

public class EventSubscriptionAgentFamily : IStaticAgentFamily, IEventSubscriptionAgentFamily, IAgentFamilyPatterns,
    IAsyncDisposable
{
    public const string SchemeName = "event-subscriptions";

    /// <summary>
    ///     The scheme of a version-wide pause: one <see cref="AgentRestrictionType.Paused" /> restriction that covers
    ///     every agent of one version of one projection shard in one event store, across every database and every
    ///     tenant, including databases and tenants added after the pause. See <see cref="VersionPatternUriFor(EventStoreIdentity, string, string, uint)" />.
    /// </summary>
    public const string VersionPatternSchemeName = "event-subscriptions-version";
    private ImHashMap<string, EventStoreAgents> _stores = ImHashMap<string, EventStoreAgents>.Empty;
    private readonly IObserver<ShardState>[] _observers;
    private readonly CancellationTokenSource _cancellation = new();

    public static Uri UriFor(EventStoreIdentity storeIdentity, DatabaseId databaseId, ShardName name)
    {
        return new Uri($"{SchemeName}://{storeIdentity.Type}/{storeIdentity.Name}/{databaseId}/{name.RelativeUrl}");
    }

    /// <summary>
    ///     The pattern restriction URI that pauses version <paramref name="version" /> of the
    ///     <paramref name="projectionName" /> / <paramref name="shardKey" /> shard in the event store
    ///     <paramref name="storeIdentity" /> everywhere:
    ///     <c>event-subscriptions-version://{storeType}/{storeName}/{projection}/{shardKey}/v{version}</c>. Pass it to
    ///     <see cref="AgentRestrictions.PauseAgent" /> like any agent URI. It covers every database and every tenant of
    ///     that store (<see cref="CoversVersion" />), so a tenant database added while the pause stands stays paused.
    /// </summary>
    /// <param name="storeIdentity">The event store, as <c>IEventStore.Identity</c> gives it</param>
    /// <param name="projectionName">The projection or subscription name, as <c>ShardName.Name</c> gives it</param>
    /// <param name="shardKey">The shard key, <c>"All"</c> for a projection with a single shard</param>
    /// <param name="version">The projection version; 1 for an unversioned projection</param>
    public static Uri VersionPatternUriFor(EventStoreIdentity storeIdentity, string projectionName, string shardKey = "All",
        uint version = 1)
    {
        if (string.IsNullOrWhiteSpace(projectionName))
        {
            throw new ArgumentOutOfRangeException(nameof(projectionName), "A projection name is required");
        }

        if (string.IsNullOrWhiteSpace(shardKey))
        {
            throw new ArgumentOutOfRangeException(nameof(shardKey), "A shard key is required");
        }

        var effective = version == 0 ? 1u : version;
        return new Uri(
            $"{VersionPatternSchemeName}://{storeIdentity.Type}/{storeIdentity.Name}/{projectionName.ToLowerInvariant()}/{shardKey.ToLowerInvariant()}/v{effective}");
    }

    /// <summary>
    ///     The version pattern for the version of <paramref name="shard" /> in <paramref name="storeIdentity" />. The
    ///     shard's tenant, if any, is ignored: the pattern covers every tenant.
    /// </summary>
    public static Uri VersionPatternUriFor(EventStoreIdentity storeIdentity, ShardName shard)
        => VersionPatternUriFor(storeIdentity, shard.Name, shard.ShardKey, shard.Version);

    /// <summary>
    ///     Whether <paramref name="uri" /> is a version pattern (<see cref="VersionPatternSchemeName" />) rather than an
    ///     agent URI.
    /// </summary>
    public static bool IsVersionPattern(Uri uri)
        => uri.Scheme.Equals(VersionPatternSchemeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Whether the version pattern <paramref name="pattern" /> covers the event-subscription agent
    ///     <paramref name="agentUri" />: same store, projection, shard key and version, in any database and for any
    ///     tenant. False when either URI does not parse as its grammar.
    /// </summary>
    public static bool CoversVersion(Uri pattern, Uri agentUri)
    {
        if (!IsVersionPattern(pattern) || !agentUri.Scheme.Equals(SchemeName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var patternKey = VersionKeyOfPattern(pattern);
        return patternKey != null && patternKey == VersionKeyOf(agentUri);
    }

    /// <summary>
    ///     The database- and tenant-neutral key of an event-subscription agent URI: store type, store name, projection,
    ///     shard key and version, lowercased. Two agents share it exactly when they run the same version of the same
    ///     shard of the same store, in whichever database and for whichever tenant. Null for a URI of another scheme or
    ///     one that does not parse as this scheme's grammar.
    /// </summary>
    public static string? VersionKeyOf(Uri agentUri)
    {
        if (!agentUri.Scheme.Equals(SchemeName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // {type}/{store}/{database}/{projection}/{shardKey}/v{n}, see TenantNeutralKeyOf
        var neutral = TenantNeutralKeyOf(agentUri);
        if (neutral == null)
        {
            return null;
        }

        var parts = neutral.Split('/');
        return parts.Length == 6 ? $"{parts[0]}/{parts[1]}/{parts[3]}/{parts[4]}/{parts[5]}" : null;
    }

    private static string? VersionKeyOfPattern(Uri pattern)
    {
        // Segments: "/", {storeName}, {projection}, {shardKey}, v{n} (a bare number is read as the version too)
        var segments = pattern.Segments.Skip(1).Select(x => x.Trim('/')).Where(x => x.Length > 0).ToArray();
        if (segments.Length != 4 || pattern.Host.Length == 0)
        {
            return null;
        }

        var version = segments[3];
        if (version.Length > 0 && version.All(char.IsAsciiDigit))
        {
            version = "v" + version;
        }

        if (!IsVersionSegment(version))
        {
            return null;
        }

        return $"{pattern.Host}/{segments[0]}/{segments[1]}/{segments[2]}/{version}".ToLowerInvariant();
    }

    /// <inheritdoc />
    string IAgentFamilyPatterns.PatternScheme => VersionPatternSchemeName;

    /// <inheritdoc />
    bool IAgentFamilyPatterns.Covers(Uri pattern, Uri agentUri) => CoversVersion(pattern, agentUri);

    // The store Type rides in the agent URI's authority (host), and System.Uri lowercases the authority
    // while EventStoreIdentity.ToString() preserves the original casing. Normalize both the stored key
    // and the reverse lookup to one casing so a store whose Identity.Type has uppercase letters (e.g.
    // Polecat's "SqlServer") still round-trips from URI back to its EventStoreAgents. See GH-3168.
    private static string StoreKey(string identity) => identity.ToLowerInvariant();

    /// <summary>
    /// Resolve the agent <see cref="Uri" /> for a projection/subscription shard identified by its
    /// <paramref name="shardIdentity" /> (the JasperFx <c>ShardName.Identity</c>, e.g. <c>"Trip:All"</c>)
    /// and optional <paramref name="tenantId" />, across every store this family manages.
    ///
    /// <para>Resolution consults the <em>registered</em> subscription set, so it is independent of the
    /// shard's current run state — a paused, stopped, crashed, or not-yet-started projection still
    /// resolves (this is what makes restart/rebuild of a non-running projection possible; see GH-3124).
    /// Tooling such as CritterWatch uses this instead of composing agent URIs by hand — the URI grammar
    /// lives here, not in the consumer. Returns <c>null</c> when no matching registered shard is
    /// found.</para>
    ///
    /// <para>Handles store-global shards, single-database per-tenant partitioning (where the tenant is
    /// part of the shard's <c>RelativeUrl</c>), and database-per-tenant (sharded databases) — for the
    /// latter, a non-null <paramref name="tenantId" /> is resolved to its <c>DatabaseId</c> via the
    /// store's tenant→database mapping and matched by the database segment of the agent URI (GH-3128).</para>
    /// </summary>
    public ValueTask<Uri?> FindAgentUriAsync(string shardIdentity, string? tenantId,
        CancellationToken token = default)
    {
        return findAgentUriAsync(_stores.Enumerate().Select(x => x.Value).ToArray(), shardIdentity, tenantId, token);
    }

    /// <inheritdoc />
    public ValueTask<Uri?> FindAgentUriAsync(string storeIdentity, string shardIdentity, string? tenantId,
        CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(storeIdentity) || !_stores.TryFind(StoreKey(storeIdentity), out var agents))
        {
            return new ValueTask<Uri?>((Uri?)null);
        }

        return findAgentUriAsync([agents], shardIdentity, tenantId, token);
    }

    /// <summary>
    /// The shared resolution both <c>FindAgentUriAsync</c> overloads run, differing only in which stores are
    /// in scope. <see cref="MatchesShard" /> compares the trailing shard path alone, so restricting
    /// <paramref name="stores" /> to one store is what makes a projection name that appears in several stores
    /// resolve unambiguously. See GH-3647.
    /// </summary>
    private async ValueTask<Uri?> findAgentUriAsync(EventStoreAgents[] stores, string shardIdentity,
        string? tenantId, CancellationToken token)
    {
        if (!ShardName.TryParse(shardIdentity, out var baseName) || baseName is null)
        {
            return null;
        }

        var known = new List<Uri>();
        foreach (var store in stores)
        {
            known.AddRange(await store.SupportedAgentsAsync(_cancellation.Token).ConfigureAwait(false));
        }

        if (string.IsNullOrEmpty(tenantId))
        {
            return known.FirstOrDefault(u => MatchesShard(u, baseName.RelativeUrl));
        }

        // Single-database per-tenant partitioning: the tenant rides in the shard RelativeUrl, after the version of a
        // versioned projection (name/all/v2/tenant). ForTenant keeps the version; composing from the name and shard
        // key alone dropped it, so a tenant's shard of any versioned projection resolved to nothing.
        var perTenant = baseName.ForTenant(tenantId);
        var partitioned = known.FirstOrDefault(u => MatchesShard(u, perTenant.RelativeUrl));
        if (partitioned != null)
        {
            return partitioned;
        }

        // Database-per-tenant (sharded databases): the shard RelativeUrl is identical across tenant
        // databases, so resolve the tenant's database and match the base-shard agent URI in it. See GH-3128.
        foreach (var agents in stores)
        {
            var databaseId = await agents.TryResolveTenantDatabaseIdAsync(tenantId, token).ConfigureAwait(false);
            if (databaseId == null)
            {
                continue;
            }

            var candidate = UriFor(agents.Identity, databaseId, baseName);
            if (known.Contains(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool MatchesShard(Uri agentUri, string relativeUrl)
        => agentUri.AbsolutePath.TrimEnd('/').EndsWith("/" + relativeUrl, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async ValueTask<bool> TryRebuildRegisteredProjectionAsync(string shardIdentity, string? tenantId,
        CancellationToken token = default)
    {
        foreach (var entry in _stores.Enumerate())
        {
            if (await entry.Value.TryRebuildRegisteredProjectionAsync(shardIdentity, tenantId, token)
                    .ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryRebuildRegisteredProjectionAsync(string storeIdentity, string shardIdentity,
        string? tenantId, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(storeIdentity) || !_stores.TryFind(StoreKey(storeIdentity), out var agents))
        {
            return false;
        }

        return await agents.TryRebuildRegisteredProjectionAsync(shardIdentity, tenantId, token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The identity of the event store that owns an <c>event-subscriptions://</c> agent
    /// <paramref name="uri" />, in the form <see cref="TryRebuildRegisteredProjectionAsync(string,string,string?,CancellationToken)" />
    /// expects. Lets a caller holding a URI from <see cref="FindAgentUriAsync(string,string?,CancellationToken)" /> scope a rebuild to that
    /// store without decomposing the URI grammar itself — the grammar (see <see cref="UriFor" />) stays in
    /// here. Returns <c>null</c> for any URI that is not an agent URI of this scheme or that carries no
    /// store-name segment. See GH-3618.
    /// </summary>
    public static string? StoreIdentityOf(Uri uri)
    {
        if (uri.Scheme != SchemeName || uri.Segments.Length < 2)
        {
            return null;
        }

        var name = uri.Segments[1].Trim('/');
        return name.Length == 0 ? null : StoreKey($"{name}:{uri.Host}");
    }

    public EventSubscriptionAgentFamily(IEnumerable<IEventStore> stores, IEnumerable<IObserver<ShardState>> observers)
    {
        _observers = observers.ToArray();

        foreach (var store in stores)
        {
            _stores = _stores.AddOrUpdate(StoreKey(store.Identity.ToString()), new EventStoreAgents(store, _observers));
        }
    }

    public string Scheme => SchemeName;

    /// <summary>
    ///     GH-5601: projections and subscriptions only go to nodes running the Projections workload
    /// </summary>
    public NodeWorkloads RequiredWorkload => NodeWorkloads.Projections;

    /// <summary>
    ///     GH-4569: set on a <see cref="NodeRole.Warmup" /> node. The node then advertises -- and can build --
    ///     async projection shards only, never subscriptions: a subscription is a side effect by definition, and
    ///     the serving nodes keep running every one of them until cut over.
    /// </summary>
    internal bool IsWarmup { get; private set; }

    internal void UseWarmupRole()
    {
        IsWarmup = true;
        foreach (var entry in _stores.Enumerate())
        {
            entry.Value.ProjectionsOnly = true;
        }
    }

    // The enumeration AllKnownAgentsAsync handed the leader for the evaluation in progress, for
    // EvaluateAssignmentsAsync to reuse. Every enumeration rebuilds each store's usage descriptor, and for a
    // master-table tenancy that is a database round trip per store -- paid twice per evaluation when the
    // retirement pass asked again a few milliseconds later. Consumed once so a list can never outlive the
    // evaluation it was taken for.
    private IReadOnlyList<Uri>? _enumeratedForThisEvaluation;

    public async ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync()
    {
        var agents = await SupportedAgentsAsync();
        _enumeratedForThisEvaluation = agents;
        return agents;
    }

    public async ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
    {
        // First check that we aren't already running this!
        
        // name:type - segments[1]:Host
        // segments[2] database id
        // other segments get you the relative path
        
        var storeIdentity = StoreKey($"{uri.Segments[1].Trim('/')}:{uri.Host}");
        if (_stores.TryFind(storeIdentity, out var store))
        {
            var databaseId = DatabaseId.Parse(uri.Segments[2].Trim('/'));
            var shardPath = uri.Segments.Skip(3).Join("");

            // marten#5001: this node is being assigned an agent, so tell the store agents which node they
            // run on; the daemon stamps it onto every published ShardState (running_on_node telemetry).
            store.AssignedNodeNumber = wolverineRuntime.Options.Durability.AssignedNodeNumber;
            store.DaemonBuildTimeout = wolverineRuntime.Options.Durability.AgentWorkTimeLimit;
            store.Clock = wolverineRuntime.Options.Durability.Clock;

            var agent = await store.BuildAgentAsync(uri, databaseId, shardPath);

            // GH-3888: the local auto-restart budget comes from durability settings; the wrapper itself
            // has no runtime reference.
            agent.MaxLocalRestartsBeforeRelease =
                wolverineRuntime.Options.Durability.MaxLocalAgentRestartsBeforeRelease;

            return agent;
        }

        throw new AgentStartingException(uri, wolverineRuntime.Options.UniqueNodeId, new ArgumentOutOfRangeException(nameof(uri), "Unknown event projection or subscription"));
    }

    public async ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync()
    {
        var list = new List<Uri>();
        
        foreach (var entry in _stores.Enumerate())
        {
            var store = entry.Value;
            list.AddRange(await store.SupportedAgentsAsync(_cancellation.Token));
        }

        return list;
    }

    /// <summary>
    ///     marten#6420: look for projection versions that were released since the last look.
    /// </summary>
    internal async ValueTask RefreshReleasesAsync(CancellationToken cancellation)
    {
        foreach (var entry in _stores.Enumerate())
        {
            await entry.Value.RefreshReleasesAsync(cancellation);
        }
    }

    /// <summary>
    ///     marten#6420: the shards that can be started, over the stores where a version can wait for its release.
    /// </summary>
    internal int CountStartableShards() => _stores.Enumerate().Sum(x => x.Value.CountStartableShards());

    /// <summary>
    ///     marten#6420: the markers of every projection version this node builds next to the version that is served, over
    ///     all stores. See <see cref="BuildingMarkerFor" />.
    /// </summary>
    internal IEnumerable<Uri> BuildingMarkers() => _stores.Enumerate().SelectMany(x => x.Value.BuildingMarkers());

    public async ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
    {
        // Retire superseded agents FIRST — see RetireSupersededAgents below. The grid is seeded from every
        // node's ActiveAgents, so an agent that this family no longer enumerates (e.g. the store-global
        // agent for a database that just gained its first tenant, now replaced by per-tenant agents) is
        // still present and running in the grid; without retirement the distribution below would happily
        // keep it assigned and it would process events concurrently with its replacements.
        var retired = await RetireSupersededAgentsAsync(assignments);

        // JasperFx/jasperfx#486 / JasperFx/marten#4806: each store's agents are distributed in their own
        // pass, keyed off the store's database cardinality. A store backed by multiple databases gets
        // database-affine assignment — all of a shard database's agents (e.g. its per-tenant agents under
        // sharded tenancy + per-tenant event partitioning) kept together on one node, so a node opens
        // connection pools only to the databases it owns and pools scale with the number of databases
        // rather than nodes × databases (which otherwise exhausts a shared server's max_connections).
        // Single-database stores keep the even blue/green spread unchanged.
        var multiDatabaseStoreKeys = new HashSet<string>();
        foreach (var entry in _stores.Enumerate())
        {
            if (entry.Value.DatabaseCardinality is DatabaseCardinality.StaticMultiple
                or DatabaseCardinality.DynamicMultiple)
            {
                multiDatabaseStoreKeys.Add(entry.Key);
            }
        }

        foreach (var storeKey in multiDatabaseStoreKeys)
        {
            assignments.DistributeByGroupAffinity(SchemeName, DatabaseKeyOf,
                uri => !retired.Contains(uri) && StoreKeyOf(uri) == storeKey);
        }

        // Everything else — single-database stores and any URI that doesn't resolve to a known
        // multi-database store — keeps the pre-existing even distribution with blue/green semantics.
        assignments.DistributeEvenlyWithBlueGreenSemantics(SchemeName,
            uri => !retired.Contains(uri) && !multiDatabaseStoreKeys.Contains(StoreKeyOf(uri)));
    }

    /// <summary>
    /// Stop agents of this scheme that the current <see cref="SupportedAgentsAsync" /> enumeration no
    /// longer lists AND that have been superseded by a tenant-scoping change of the same shard: the
    /// supported set contains an agent for the same store, database, projection, shard key, and version
    /// that differs only in the tenant slot. That is exactly the runtime transition where a database gains
    /// its first tenant (store-global agent replaced by per-tenant agents) or loses one (per-tenant agent
    /// replaced by the store-global agent or the remaining tenants) — the stale agent tracks the same
    /// events as its replacements and MUST stop, or both run concurrently and double-process.
    ///
    /// <para>Deliberately narrower than "not in the supported set": blue/green rollouts legitimately run
    /// agents the evaluating node's own store does not enumerate (a green node's new projection or new
    /// version, matched purely through node capabilities), and those must keep running. A version bump
    /// changes the version slot — not the tenant slot — so it never matches this rule.</para>
    /// </summary>
    private async ValueTask<HashSet<Uri>> RetireSupersededAgentsAsync(AssignmentGrid assignments)
    {
        var retired = new HashSet<Uri>();

        var enumerated = Interlocked.Exchange(ref _enumeratedForThisEvaluation, null) ?? await SupportedAgentsAsync();
        var supported = enumerated.ToHashSet();
        var supportedTenantNeutral = supported
            .Select(TenantNeutralKeyOf)
            .Where(x => x != null)
            .ToHashSet();

        foreach (var agent in assignments.AgentsForScheme(SchemeName))
        {
            if (supported.Contains(agent.Uri))
            {
                continue;
            }

            var neutral = TenantNeutralKeyOf(agent.Uri);
            if (neutral == null || !supportedTenantNeutral.Contains(neutral))
            {
                continue;
            }

            retired.Add(agent.Uri);

            // Detaching a running agent leaves OriginalNode set with no AssignedNode, which is exactly
            // what makes TryBuildAssignmentCommand emit a StopRemoteAgent to wherever it runs. The
            // distribution passes exclude retired URIs so nothing re-assigns them.
            agent.Detach();

            // GH-5163 follow-up: stopped on purpose, so a monitor must not report it as waiting for a node
            agent.UnplacedReason = UnplacedReason.Superseded;
        }

        return retired;
    }

    /// <summary>
    /// Extract the <see cref="DatabaseId" /> of the shard database that an event-subscription agent
    /// <paramref name="uri" /> belongs to. The URI grammar (see <see cref="UriFor" />) lives here, so
    /// application code that needs to know which database an agent tracks should call this rather than
    /// decomposing the URI segments by hand. Returns <c>null</c> for any URI that is not an
    /// <c>event-subscriptions://</c> agent URI or that does not carry a parseable database segment.
    /// See GH-3340.
    /// </summary>
    public static DatabaseId? DatabaseIdOf(Uri uri)
    {
        if (uri.Scheme != SchemeName || uri.Segments.Length < 3)
        {
            return null;
        }

        return DatabaseId.TryParse(uri.Segments[2].Trim('/'), out var id) ? id : null;
    }

    /// <summary>
    /// The (type, name, databaseId) prefix of an event-subscription agent URI — the key group affinity
    /// distributes on, so every tenant/projection agent belonging to one shard database is co-located on
    /// the same node. Agent URIs are <c>event-subscriptions://{type}/{name}/{databaseId}/{shard...}</c>
    /// (see <see cref="UriFor"/>).
    ///
    /// <para>Public so that callers reasoning about agent placement per database — an admin view, a
    /// readiness probe, a test asserting co-location — can use the same key the distribution actually
    /// uses instead of re-implementing the URI grammar and silently drifting from it. See GH-3819.</para>
    /// </summary>
    public static string DatabaseKeyOf(Uri uri)
        => uri.Segments.Length >= 3
            ? $"{uri.Host}/{uri.Segments[1].Trim('/')}/{uri.Segments[2].Trim('/')}"
            : uri.AbsoluteUri;

    // The (type, name) prefix of an agent URI identifies the owning store; this reproduces the _stores
    // key exactly the way BuildAgentAsync does. A URI too short to carry a store name can't belong to any
    // store, so it gets a key no store key ever matches.
    internal static string StoreKeyOf(Uri uri)
        => uri.Segments.Length >= 2
            ? StoreKey($"{uri.Segments[1].Trim('/')}:{uri.Host}")
            : uri.AbsoluteUri;

    /// <summary>
    /// The agent URI with the tenant slot removed: store type + name + database + projection name + shard
    /// key + version. Two agent URIs share a tenant-neutral key exactly when they track the same shard of
    /// the same projection in the same database and differ only in tenant scoping (store-global vs
    /// per-tenant, or different tenants) — the supersession relation RetireSupersededAgentsAsync keys on.
    /// The shard path follows JasperFx's ShardName.RelativeUrl grammar,
    /// <c>{name}/{shardKey}[/v{version}][/{tenant}]</c>, so with three trailing segments a
    /// <c>v{digits}</c> third segment is the version (same heuristic as ShardName.TryParse) and anything
    /// else is a tenant. Returns null for a URI that doesn't parse as this scheme's grammar — such an
    /// agent is never treated as superseded.
    /// </summary>
    public static string? TenantNeutralKeyOf(Uri uri)
    {
        // Segments: "/", {storeName}, {databaseId}, {projectionName}, {shardKey}, [v{n} | tenant], [tenant]
        var segments = uri.Segments.Skip(1).Select(x => x.Trim('/')).Where(x => x.Length > 0).ToArray();
        if (segments.Length is < 4 or > 6)
        {
            return null;
        }

        var version = "v1";
        if (segments.Length == 5)
        {
            if (IsVersionSegment(segments[4]))
            {
                version = segments[4];
            }
            // else segments[4] is a tenant id and the shard is version 1
        }
        else if (segments.Length == 6)
        {
            if (!IsVersionSegment(segments[4]))
            {
                // Six segments only fit the grammar as name/shardKey/v{n}/tenant — anything else is
                // malformed, and a malformed URI must never look like somebody's supersession.
                return null;
            }

            version = segments[4];
        }

        return $"{uri.Host}/{segments[0]}/{segments[1]}/{segments[2]}/{segments[3]}/{version}"
            .ToLowerInvariant();
    }

    /// <summary>
    /// GH-5098: the key a node's capability for an agent of this scheme is matched on, which is the
    /// <see cref="TenantNeutralKeyOf" /> of the URI. Tenants are data, not code: a node that can run a
    /// store's <c>…/{shard}</c> agent can run <c>…/{shard}/{tenant}</c> for any tenant of that store, and a
    /// node that started before a tenant existed still advertises the pre-tenant set. Matching capabilities
    /// on the exact URI made such a node look like a different (blue/green) release and kept the new
    /// tenant's agents off it. A new projection, or a new version of one, still changes this key. Null for
    /// a URI of any other scheme, or one that does not parse as this scheme's grammar.
    /// </summary>
    internal static string? CapabilityKeyOf(Uri uri)
        => uri.Scheme.Equals(SchemeName, StringComparison.OrdinalIgnoreCase) ? TenantNeutralKeyOf(uri) : null;

    /// <summary>
    ///     marten#6420: the host of the marker a node publishes in its capabilities for every projection version it builds
    ///     next to the version that is served: <c>wolverine://projection-building/marten/main/claims/all/v53</c>. That a node
    ///     declares two versions does not say so, a node of an ordinary blue/green deployment may do that as well.
    /// </summary>
    internal const string BuildingMarkerHost = "projection-building";

    /// <summary>
    ///     marten#6420: the marker for a projection version that builds next to the version that is served.
    /// </summary>
    internal static Uri BuildingMarkerFor(EventStoreIdentity storeIdentity, ShardName name) => new(
        $"{NodeAgentController.LeaderUri.Scheme}://{BuildingMarkerHost}/{storeIdentity.Type}/{storeIdentity.Name}/{name.RelativeUrl}");

    private static bool IsVersionSegment(string segment)
        => segment.Length >= 2 && (segment[0] == 'v' || segment[0] == 'V') &&
           segment.Skip(1).All(char.IsAsciiDigit);

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores.Enumerate())
        {
            await store.Value.DisposeAsync();
        }
    }

    internal EventStoreAgents FindStore(EventStoreIdentity identity)
    {
        if (_stores.TryFind(StoreKey(identity.ToString()), out var store))
        {
            return store;
        }

        throw new ArgumentOutOfRangeException(nameof(identity),
            $"Unknown identity {identity}, known stores are {_stores.Enumerate().Select(x => x.Key).Join(", ")}");
    }
}