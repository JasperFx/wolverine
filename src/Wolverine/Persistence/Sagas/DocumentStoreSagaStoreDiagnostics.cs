using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Documents;
using JasperFx.Events.Documents;
using Wolverine.Configuration.Capabilities;
using Wolverine.Runtime;

namespace Wolverine.Persistence.Sagas;

/// <summary>
///     GH-6429. Whether documents of <paramref name="sagaType" /> can exist yet where <paramref name="session" /> reads,
///     answered by the store without applying schema: false when, for example, the document's table does not exist.
/// </summary>
internal delegate Task<bool> SagaDocumentStorageProbe(IDocumentReadOperations session, Type sagaType, string? tenantId,
    CancellationToken ct);

/// <summary>
///     GH-6534 / GH-6535. The tenants, never the default one, whose documents of <paramref name="sagaType" /> the store
///     keeps apart in a way Wolverine's message store tenancy does not show: each tenant with conjoined rows of the saga
///     type in the main database, or each tenant file of a Fisher store with a database per tenant. Answered by the store
///     without applying schema.
/// </summary>
internal delegate Task<IReadOnlyList<string>> SagaDocumentTenants(Type sagaType, CancellationToken ct);

/// <summary>
///     GH-5142. The <see cref="ISagaStoreDiagnostics" /> for a document store integration — Marten, Polecat or
///     Fisher — written once over the store-agnostic JasperFx document contracts
///     (<see cref="IDocumentSessionFactory" />, <see cref="IDocumentReadOperations" /> and
///     <see cref="DocumentQueryableExtensions" />) rather than once per store.
/// </summary>
/// <remarks>
///     <para>
///     This was Marten's alone. Polecat and Fisher registered the lightweight-RDBMS
///     <c>DatabaseSagaStoreDiagnostics</c> instead, which reads Wolverine's own saga tables. But a saga in a
///     Polecat or Fisher application is a Polecat or Fisher <b>document</b>, so those tables are never written,
///     and the saga explorer showed nothing for either store. That was the Polecat/Fisher gap.
///     </para>
///     <para>
///     A saga type belongs to this storage when the store's persistence provider is the one Wolverine would
///     choose for it — the first in consultation order, with selective providers such as EF Core ahead of the
///     catch-all document stores — so a host that also runs EF Core sagas does not see them listed twice.
///     </para>
/// </remarks>
internal sealed partial class DocumentStoreSagaStoreDiagnostics : ISagaStoreDiagnostics, ISagaIdleDiagnostics,
    ISagaRetentionSweeper, ISagaKnownTenants
{
    private readonly IWolverineRuntime _runtime;
    private readonly IDocumentSessionFactory _sessions;
    private readonly Type _providerType;
    private readonly string _storeName;
    private readonly Type? _ancillaryStoreType;
    private readonly object _gate = new();
    private Dictionary<string, (Type SagaType, Type IdType)>? _sagaIndex;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Type SagaType, string Tenant), bool> _storageSeen = new();

    /// <param name="runtime">The Wolverine runtime, for the handler graph and persistence providers.</param>
    /// <param name="sessions">The store's sessions, as the store-agnostic JasperFx factory.</param>
    /// <param name="providerType">
    ///     The store's <see cref="IPersistenceFrameProvider" /> implementation type, used to decide which saga
    ///     types this store owns.
    /// </param>
    /// <param name="storeName">The name reported on each <see cref="SagaDescriptor" />, e.g. "Marten".</param>
    /// <param name="ancillaryStoreType">
    ///     GH-5799. The marker type of the ancillary store these sessions come from, such as <c>IOtherStore</c>
    ///     in <c>[MartenStore(typeof(IOtherStore))]</c>, or null for the main store. A saga type belongs to the
    ///     store its handler chains are routed to, so the main store no longer claims an ancillary store's
    ///     sagas and then reads them from the wrong database.
    /// </param>
    public DocumentStoreSagaStoreDiagnostics(IWolverineRuntime runtime, IDocumentSessionFactory sessions,
        Type providerType, string storeName, Type? ancillaryStoreType = null)
    {
        _runtime = runtime;
        _sessions = sessions;
        _providerType = providerType;
        _storeName = storeName;
        _ancillaryStoreType = ancillaryStoreType;
    }

    /// <summary>
    ///     GH-6429. Asks the store, without applying any schema, whether a saga type's documents can exist yet for the
    ///     session's tenant: false when the store knows there is nothing stored, such as when the document's table has
    ///     not been created. <see cref="CountSagasAsync" /> answers zero without querying then, because a LINQ query is
    ///     the store's cue to create a missing table under <c>AutoCreate.CreateOrUpdate</c>, and fails on one under
    ///     <c>AutoCreate.None</c>. Each store integration supplies its own; without one the count queries directly.
    /// </summary>
    internal SagaDocumentStorageProbe? StorageProbe { get; init; }

    /// <summary>
    ///     GH-6513. Whether the store has a default tenant to open a session for. Marten and Polecat turn
    ///     <c>DefaultTenantUsageEnabled</c> off for every database-per-tenant style, and an application may turn it off
    ///     for conjoined tenancy; then a session without a tenant is refused, and no saga belongs to the default tenant.
    ///     <see cref="CountSagasAsync" /> then refuses the default tenant's count as one it cannot take, which the
    ///     durability metrics sweep leaves out, instead of failing on the store's refusal. Each store integration
    ///     supplies it from its own options; true when it does not.
    /// </summary>
    internal bool HasDefaultTenant { get; init; } = true;

    /// <summary>
    ///     GH-6540. Whether a named tenant scopes a read of a saga type to that tenant's sagas: true when the store keeps a
    ///     database per tenant, or keeps the saga type's documents conjoined. A store without tenancy for the saga type
    ///     answers a session for any tenant with every saga, so the queries, reads and counts refuse a named tenant there
    ///     rather than answer with an unfiltered result. Each store integration supplies it; without one every tenant is
    ///     taken as scoped, as before.
    /// </summary>
    internal Func<Type, bool>? ScopesTenants { get; init; }

    /// <summary>
    ///     GH-6534 / GH-6535. The tenants the store keeps apart without a message database of their own, which the saga
    ///     count and retention sweeps visit as well as the message store's (<see cref="ISagaKnownTenants" />). Each store
    ///     integration supplies it; without one there are none.
    /// </summary>
    internal SagaDocumentTenants? KnownTenants { get; init; }

    private bool canScopeToTenant(Type sagaType) => ScopesTenants?.Invoke(sagaType) ?? true;

    private string noDefaultTenant(Type sagaType)
        => $"{_storeName} has no default tenant (it keeps a database per tenant, or DefaultTenantUsageEnabled is off), so no {sagaType.FullNameInCode()} saga belongs to it";

    private string noTenancy(Type sagaType, string tenant)
        => $"{_storeName} keeps {sagaType.FullNameInCode()} sagas in one database and not conjoined, so it cannot tell tenant '{tenant}'s sagas from any other's";

    /// <summary>
    ///     GH-6539 / GH-6540. The tenant a query or idle query of <paramref name="sagaType" /> reads, normalized to null for
    ///     the default tenant. No tenant on a store without a default tenant, and a named tenant on a store without tenancy
    ///     for the saga type, are refused on <see cref="DocumentQueryOptions.TenantId" />.
    /// </summary>
    private string? queryTenantFor(Type sagaType, string? tenantId)
    {
        var tenant = SagaTermination.TenantOf(tenantId);
        if (tenant == null)
        {
            if (!HasDefaultTenant)
            {
                throw new DocumentCriteriaNotSupportedException(nameof(DocumentQueryOptions.TenantId),
                    noDefaultTenant(sagaType) + "; query a named tenant");
            }

            return null;
        }

        if (!canScopeToTenant(sagaType))
        {
            throw new DocumentCriteriaNotSupportedException(nameof(DocumentQueryOptions.TenantId), noTenancy(sagaType, tenant));
        }

        return tenant;
    }

    /// <summary>
    ///     GH-6539 / GH-6540. The tenant a read of one saga acts on, normalized to null for the default tenant, refused
    ///     with <see cref="NotSupportedException" /> by the same rules as <see cref="queryTenantFor" />.
    /// </summary>
    private string? readTenantFor(Type sagaType, string? tenantId)
    {
        var tenant = SagaTermination.TenantOf(tenantId);
        if (tenant == null)
        {
            if (!HasDefaultTenant) throw new NotSupportedException(noDefaultTenant(sagaType) + ". Read the saga of a named tenant.");
            return null;
        }

        if (!canScopeToTenant(sagaType)) throw new NotSupportedException(noTenancy(sagaType, tenant) + ".");
        return tenant;
    }

    public Task<IReadOnlyList<string>> KnownTenantsAsync(string sagaTypeName, CancellationToken ct)
        => sagaIndex().TryGetValue(sagaTypeName, out var entry)
            ? knownTenantsAsync(entry.SagaType, ct)
            : Task.FromResult<IReadOnlyList<string>>([]);

    private async Task<IReadOnlyList<string>> knownTenantsAsync(Type sagaType, CancellationToken ct)
    {
        IEnumerable<string?> tenants = KnownTenants == null ? [] : await KnownTenants(sagaType, ct).ConfigureAwait(false);

        // GH-6579. An ancillary store's own tenant databases. The count sweep of the main message database is the only
        // one that counts this store's sagas (an ancillary store's databases carry none, see SagaCountSweep), so each
        // tenant kept in one of them is a tenant the main database's sweep counts for this store's saga types
        if (_ancillaryStoreType != null && canScopeToTenant(sagaType))
        {
            tenants = tenants.Concat(SagaCountSweep.AllTenantsCounted(_runtime, _ancillaryStoreType));
        }

        return tenants.Where(x => SagaTermination.TenantOf(x) != null).Select(x => x!).Distinct().ToArray();
    }

    /// <summary>
    ///     GH-6533. The tenants the retention sweep visits for <paramref name="sagaType" />: every tenant the saga count
    ///     sweep counts across the message databases (<see cref="SagaCountSweep.AllTenantsCounted(IWolverineRuntime, Type)" />)
    ///     of this store's message store, plus the tenants the store keeps apart without a database of their own, less the
    ///     default tenant of a store that has none.
    /// </summary>
    private async Task<IReadOnlyList<string?>> retentionTenantsAsync(Type sagaType, CancellationToken ct)
    {
        // A store without tenancy for the saga type keeps every tenant's sagas where the default tenant's are
        if (!canScopeToTenant(sagaType)) return HasDefaultTenant ? [null] : [];

        // An ancillary store's tenancy is its own, not the main message store's: GH-6579, its own tenant databases
        var tenants = SagaCountSweep.AllTenantsCounted(_runtime, _ancillaryStoreType).ToList();
        foreach (var tenant in await knownTenantsAsync(sagaType, ct).ConfigureAwait(false))
        {
            if (!tenants.Contains(tenant)) tenants.Add(tenant);
        }

        if (!HasDefaultTenant) tenants.Remove(null);
        return tenants;
    }

    public Task<IReadOnlyList<SagaDescriptor>> GetRegisteredSagasAsync(CancellationToken ct)
    {
        var descriptors = sagaIndex().Values.Select(x => x.SagaType).Distinct()
            // GH-6424: SagaDescriptorBuilder marks an event-sourced saga's stream as its history
            .Select(x => SagaDescriptorBuilder.Build(_runtime.Options.HandlerGraph, x, _storeName))
            .ToArray();

        return Task.FromResult<IReadOnlyList<SagaDescriptor>>(descriptors);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Runs in a native image. Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code, so no new native code is needed. Same suppression the Marten-only copy carried (GH-5142).")]
    public Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, CancellationToken ct)
        => ReadSagaAsync(sagaTypeName, identity, null, ct);

    /// <summary>
    ///     GH-6336. Read a saga from a session for its tenant, which every document store opens for conjoined and
    ///     database-per-tenant tenancy alike
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Runs in a native image. Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code, so no new native code is needed. Same suppression the Marten-only copy carried (GH-5142).")]
    public async Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, string? tenantId,
        CancellationToken ct)
    {
        if (!sagaIndex().TryGetValue(sagaTypeName, out var entry)) return null;

        // GH-6539 / GH-6540
        var tenant = readTenantFor(entry.SagaType, tenantId);

        var coercedId = coerceIdentity(identity, entry.IdType);
        if (coercedId is null) return null;

        await using var session = tenant == null ? _sessions.QuerySession() : _sessions.QuerySession(tenant);

        // The saga type is only known at runtime, so close the generic load over it. Every store overrides
        // IDocumentReadOperations.LoadAsync<T>(object) to resolve its own identity types — int, long and
        // strong-typed ids included — so this is not limited to the Guid/string default.
        var task = (Task<object?>)typeof(DocumentStoreSagaStoreDiagnostics)
            .GetMethod(nameof(loadAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(entry.SagaType)
            .Invoke(null, [session, coercedId, ct])!;

        var saga = await task.ConfigureAwait(false);

        // GH-5415: an event-sourced saga the application keeps Live has no snapshot to load, so aggregate its stream
        if (saga is null && entry.SagaType.CanBeCastTo<EventSourcedSaga>())
        {
            saga = await aggregateAsync(entry.SagaType, coercedId, 0, null, ct, tenant).ConfigureAwait(false);
        }

        return saga is null ? null : buildInstance(entry.SagaType, identity, saga);
    }

    private static async Task<object?> loadAsync<TSaga>(IDocumentReadOperations session, object id,
        CancellationToken ct) where TSaga : notnull
    {
        return await session.LoadAsync<TSaga>(id, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SagaInstanceState>> ListSagaInstancesAsync(string sagaTypeName, int count,
        CancellationToken ct)
    {
        if (!sagaIndex().ContainsKey(sagaTypeName) || count <= 0) return Array.Empty<SagaInstanceState>();

        // Ordered by saga identity (the QuerySagasAsync default) so the sample is repeatable.
        var result = await QuerySagasAsync(sagaTypeName, new DocumentQueryOptions(1, count), ct).ConfigureAwait(false);
        return result.Instances;
    }

    public SagaQueryCapabilities GetQueryCapabilities(string sagaTypeName)
    {
        if (!sagaIndex().TryGetValue(sagaTypeName, out var owned) || isLiveEventSourced(owned.SagaType))
        {
            return SagaQueryCapabilities.None;
        }

        // GH-6596: filters and orderings need the JasperFx.DynamicLinq package, which applications opt into
        var capabilities = SagaQueryCapabilities.ForDynamicQueries();

        // GH-6540
        return capabilities with { CanScopeToTenant = canScopeToTenant(owned.SagaType) };
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Runs in a native image. Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code, so no new native code is needed. Same suppression the Marten-only copy carried (GH-5142).")]
    public Task<SagaQueryResult> QuerySagasAsync(string sagaTypeName, DocumentQueryOptions options,
        CancellationToken ct)
    {
        return QuerySagasAsync(sagaTypeName, options, false, ct);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Runs in a native image. Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code, so no new native code is needed. Same suppression the Marten-only copy carried (GH-5142).")]
    public async Task<SagaQueryResult> QuerySagasAsync(string sagaTypeName, DocumentQueryOptions options,
        bool includeCompleted, CancellationToken ct)
    {
        // GH-6514: a tenant's sagas are queried with a session for that tenant, as ReadSagaAsync (GH-6336) and
        // CountSagasAsync (GH-6426) read them: the tenant's own database under database-per-tenant tenancy, the
        // tenant's rows under conjoined tenancy. A store with a database per tenant has no default tenant, so without
        // this its sagas could not be listed at all. AllTenants is still refused
        var (tenantId, rest) = SagaQueryCriteria.TakeTenant(options);

        var (pageNumber, pageSize) = SagaQueryCriteria.Page(rest);
        SagaQueryCriteria.RefuseCriteria(rest, GetQueryCapabilities(sagaTypeName));
        if (!sagaIndex().TryGetValue(sagaTypeName, out var entry))
        {
            return SagaQueryResult.Empty(pageNumber, pageSize);
        }

        // GH-6539: no tenant on a store with no default tenant is refused, rather than failing on the store's refusal.
        // GH-6540: a named tenant on a store without tenancy for the saga type is refused, rather than answered with
        // every tenant's sagas
        var tenant = queryTenantFor(entry.SagaType, tenantId);

        await using var session = tenant == null ? _sessions.QuerySession() : _sessions.QuerySession(tenant);

        var helper = typeof(DocumentStoreSagaStoreDiagnostics)
            .GetMethod(nameof(querySagasAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(entry.SagaType);

        var task = (Task<SagaQueryResult>)helper.Invoke(null,
            [session, entry.SagaType, rest, includeCompleted, pageNumber, pageSize, ct])!;
        return await task.ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga criteria are refused through GetQueryCapabilities when dynamic code is unavailable.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Saga criteria are refused through GetQueryCapabilities when dynamic code is unavailable.")]
    private static async Task<SagaQueryResult> querySagasAsync<TSaga>(IDocumentReadOperations session,
        Type sagaType, DocumentQueryOptions options, bool includeCompleted, int pageNumber, int pageSize,
        CancellationToken ct)
        where TSaga : notnull
    {
        var source = SagaCompletionQueries.OpenOnly(session.Query<TSaga>(), includeCompleted);
        var queryable = SagaQueryCriteria.Apply(options, source, "Id");
        try
        {
            var total = await queryable.CountAsync(ct).ConfigureAwait(false);
            var sagas = await queryable.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync(ct)
                .ConfigureAwait(false);

            var list = new List<SagaInstanceState>(sagas.Count);
            foreach (var saga in sagas)
            {
                var id = extractIdentity(saga, sagaType) ?? Guid.Empty;
                list.Add(buildInstance(sagaType, id, saga));
            }

            return new SagaQueryResult(list, total, pageNumber, pageSize);
        }
        catch (Exception e) when (DocumentQueryCriteria.IsTranslationFailure(e))
        {
            throw options.Untranslatable(e);
        }
    }

    // GH-5839: complete one saga from outside its handlers, through the same store and saga index the reads use

    public bool SupportsSagaCompletion(string sagaTypeName)
        => sagaIndex().TryGetValue(sagaTypeName, out var entry) && entry.SagaType.CanBeCastTo<Saga>();

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public Task<SagaTerminationResult> CompleteSagaAsync(string sagaTypeName, object identity, string reason,
        CancellationToken ct)
        => CompleteSagaAsync(sagaTypeName, identity, reason, null, ct);

    // GH-6336. Every document store opens a session for a tenant, under conjoined and database-per-tenant tenancy alike
    // GH-6539: but there is no default tenant's saga to complete on a store without a default tenant
    public bool SupportsSagaCompletion(string sagaTypeName, string? tenantId)
        => SupportsSagaCompletion(sagaTypeName) && (HasDefaultTenant || SagaTermination.TenantOf(tenantId) != null);

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<SagaTerminationResult> CompleteSagaAsync(string sagaTypeName, object identity, string reason,
        string? tenantId, CancellationToken ct)
    {
        if (!SupportsSagaCompletion(sagaTypeName)) throw SagaTermination.NotSupported(sagaTypeName, _storeName);
        var tenant = SagaTermination.TenantOf(tenantId);
        var entry = sagaIndex()[sagaTypeName];

        // GH-6539
        if (tenant == null && !HasDefaultTenant)
        {
            throw new NotSupportedException(noDefaultTenant(entry.SagaType) + ". Complete the saga of a named tenant.");
        }

        var coercedId = coerceIdentity(identity, entry.IdType);
        if (coercedId is null)
        {
            return SagaTerminationResult.For(entry.SagaType, identity, SagaTerminationOutcome.NotFound);
        }

        Task<SagaTerminationOutcome> task;
        if (entry.SagaType.CanBeCastTo<EventSourcedSaga>())
        {
            // GH-5415: an event-sourced saga completes by an event in its stream, never by a delete
            task = (Task<SagaTerminationOutcome>)typeof(DocumentStoreSagaStoreDiagnostics)
                .GetMethod(nameof(completeEventSourcedAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(entry.SagaType)
                .Invoke(null, [_sessions, EventSessionAccess.StreamIdentityOf(coercedId), reason, tenant, ct])!;
        }
        else
        {
            task = (Task<SagaTerminationOutcome>)typeof(DocumentStoreSagaStoreDiagnostics)
                .GetMethod(nameof(completeDocumentAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(entry.SagaType)
                .Invoke(null, [_sessions, coercedId, SagaTermination.IsRetained(entry.SagaType, _runtime.Options), _runtime.Options.Durability.Clock, tenant, ct])!;
        }

        var outcome = await task.ConfigureAwait(false);

        // An archived stream ([ArchiveWhenCompleted]) is out of FetchForWriting's sight on some stores, though its
        // completed snapshot is still there to read
        if (outcome == SagaTerminationOutcome.NotFound && entry.SagaType.CanBeCastTo<EventSourcedSaga>() &&
            await ReadSagaAsync(sagaTypeName, coercedId, readableTenant(entry.SagaType, tenant), ct)
                .ConfigureAwait(false) is { IsCompleted: true })
        {
            outcome = SagaTerminationOutcome.AlreadyCompleted;
        }

        return SagaTerminationResult.For(entry.SagaType, identity, outcome);
    }

    // GH-6540: a read refuses a named tenant the store cannot scope to, where a completion does not, and every tenant's
    // saga is read where the default tenant's is
    private string? readableTenant(Type sagaType, string? tenant)
        => tenant != null && !canScopeToTenant(sagaType) ? null : tenant;

    private static async Task<SagaTerminationOutcome> completeDocumentAsync<TSaga>(IDocumentSessionFactory sessions,
        object id, bool retained, TimeProvider clock, string? tenant, CancellationToken ct) where TSaga : Saga
    {
        await using var session = tenant == null ? sessions.LightweightSession() : sessions.LightweightSession(tenant);
        var saga = await session.LoadAsync<TSaga>(id, ct).ConfigureAwait(false);
        if (saga is null) return SagaTerminationOutcome.NotFound;
        if (saga.IsCompleted()) return SagaTerminationOutcome.AlreadyCompleted;

        if (retained)
        {
            SagaTermination.MarkRetainedCompleted(saga, clock);

            // A store that keeps saga documents with numeric revisions (Marten) takes the revision on the document as
            // the new one, and refuses it unless the stored revision is the one this saga was loaded at: a saga a
            // handler changed in the meantime is refused with JasperFx's ConcurrencyException
            saga.Version++;

            // Store, not Update: not every store implements the store-agnostic Update. A retained saga is never deleted
            // by its handlers, only by the retention sweep long after it completed, so the upsert cannot bring back a
            // saga a handler removed in the meantime
            session.Store(saga);
        }
        else
        {
            session.Delete(saga);
        }

        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        return retained ? SagaTerminationOutcome.Retained : SagaTerminationOutcome.Deleted;
    }

    // GH-5558: Saga.LastModified is a member of every saga document (Marten also maps it onto mt_last_modified), so
    // the idle queries are plain LINQ over the saga type

    public bool SupportsIdleQueries(string sagaTypeName)
        => sagaIndex().TryGetValue(sagaTypeName, out var entry) && entry.SagaType.CanBeCastTo<Saga>();

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<long> CountIdleSagasAsync(string sagaTypeName, DateTimeOffset modifiedBefore, string? tenantId,
        CancellationToken ct)
    {
        if (!SupportsIdleQueries(sagaTypeName)) return 0;
        var entry = sagaIndex()[sagaTypeName];

        // GH-6533: a tenant's idle sagas are counted with a session for the tenant, as QuerySagasAsync reads them
        var tenant = queryTenantFor(entry.SagaType, tenantId);
        await using var session = tenant == null ? _sessions.QuerySession() : _sessions.QuerySession(tenant);
        var task = (Task<long>)typeof(DocumentStoreSagaStoreDiagnostics)
            .GetMethod(nameof(countIdleAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(entry.SagaType)
            .Invoke(null, [session, modifiedBefore, ct])!;
        return await task.ConfigureAwait(false);
    }

    private static async Task<long> countIdleAsync<TSaga>(IDocumentReadOperations session, DateTimeOffset modifiedBefore,
        CancellationToken ct) where TSaga : Saga
    {
        return await session.Query<TSaga>().Where(x => x.CompletedAt == null && x.LastModified < modifiedBefore)
            .CountAsync(ct).ConfigureAwait(false);
    }

    // GH-6426: an open saga count is a count over the saga documents of a session for the tenant, which every document
    // store opens for conjoined and database-per-tenant tenancy alike. An event-sourced saga kept Inline is counted by
    // its snapshot documents; one kept Live has no documents to count. GH-6429: a saga type whose documents cannot exist
    // yet (StorageProbe) counts zero without a query, so a count never creates a table nor fails on a missing one

    public bool SupportsSagaCounts(string sagaTypeName)
        => sagaIndex().TryGetValue(sagaTypeName, out var entry) && !isLiveEventSourced(entry.SagaType);

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<long> CountSagasAsync(string sagaTypeName, string? tenantId, CancellationToken ct)
    {
        if (!sagaIndex().TryGetValue(sagaTypeName, out var entry)) return 0;
        if (isLiveEventSourced(entry.SagaType))
        {
            throw new NotSupportedException(
                $"{entry.SagaType.FullNameInCode()} is an event-sourced saga kept Live, so {_storeName} keeps no saga documents to count.");
        }

        var tenant = SagaTermination.TenantOf(tenantId);
        if (tenant == null && !HasDefaultTenant)
        {
            throw new NotSupportedException(noDefaultTenant(entry.SagaType) + ". Count the sagas of a named tenant.");
        }

        // GH-6540: never every tenant's sagas counted as one tenant's
        if (tenant != null && !canScopeToTenant(entry.SagaType))
        {
            throw new DocumentCriteriaNotSupportedException(nameof(DocumentQueryOptions.TenantId), noTenancy(entry.SagaType, tenant));
        }

        await using var session = tenant == null ? _sessions.QuerySession() : _sessions.QuerySession(tenant);

        // GH-6429: a saga type that has never been stored has no table yet, and counting must neither create one nor
        // fail on its absence. Once the store has said the documents can exist, it is not asked again: tables are not
        // dropped under a running application
        var key = (entry.SagaType, tenant ?? string.Empty);
        if (StorageProbe != null && !_storageSeen.ContainsKey(key))
        {
            if (!await StorageProbe(session, entry.SagaType, tenant, ct).ConfigureAwait(false)) return 0;
            _storageSeen[key] = true;
        }

        var task = (Task<long>)typeof(DocumentStoreSagaStoreDiagnostics)
            .GetMethod(nameof(countOpenAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(entry.SagaType)
            .Invoke(null, [session, ct])!;
        return await task.ConfigureAwait(false);
    }

    private static async Task<long> countOpenAsync<TSaga>(IDocumentReadOperations session, CancellationToken ct)
        where TSaga : notnull
    {
        return await SagaCompletionQueries.OpenOnly(session.Query<TSaga>()).CountAsync(ct).ConfigureAwait(false);
    }

    // GH-5572: retained, completed sagas are swept with a plain DeleteWhere

    public string RetentionStoreName => _storeName;

    public IReadOnlyList<Type> SagaTypesForRetention() => sagaIndex().Values.Select(x => x.SagaType).Distinct().ToArray();

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<long> DeleteCompletedSagasAsync(Type sagaType, DateTimeOffset completedBefore, CancellationToken ct)
    {
        if (!sagaType.CanBeCastTo<Saga>() || !sagaIndex().ContainsKey(sagaType.FullName!)) return 0;

        // GH-6533: each tenant's sagas, in a session for the tenant: the tenant's own database under database-per-tenant
        // tenancy, the tenant's rows under conjoined tenancy. A session without a tenant saw only the default tenant's,
        // and failed on a store that has none
        long deleted = 0;
        foreach (var tenant in await retentionTenantsAsync(sagaType, ct).ConfigureAwait(false))
        {
            // GH-5415: an event-sourced saga's stream is archived, never deleted, and its snapshot removed
            if (sagaType.CanBeCastTo<EventSourcedSaga>())
            {
                deleted += await archiveCompletedAsync(sagaType, completedBefore, tenant, ct).ConfigureAwait(false);
                continue;
            }

            var task = (Task<long>)typeof(DocumentStoreSagaStoreDiagnostics)
                .GetMethod(nameof(deleteCompletedAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(sagaType)
                .Invoke(null, [_sessions, completedBefore, tenant, ct])!;
            deleted += await task.ConfigureAwait(false);
        }

        return deleted;
    }

    private static async Task<long> deleteCompletedAsync<TSaga>(IDocumentSessionFactory sessions,
        DateTimeOffset completedBefore, string? tenant, CancellationToken ct) where TSaga : Saga
    {
        await using var session = tenant == null ? sessions.LightweightSession() : sessions.LightweightSession(tenant);
        var count = await SagaCompletionQueries.CompletedBefore(session.Query<TSaga>(), completedBefore)
            .CountAsync(ct).ConfigureAwait(false);
        if (count == 0) return 0;

        session.DeleteWhere<TSaga>(x => x.CompletedAt != null && x.CompletedAt < completedBefore);
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        return count;
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<SagaQueryResult> QuerySagasByLastModifiedAsync(string sagaTypeName, SagaLastModifiedRange range,
        DocumentQueryOptions options, CancellationToken ct)
    {
        var (tenantId, rest) = SagaQueryCriteria.TakeTenant(options);

        var (pageNumber, pageSize) = SagaQueryCriteria.Page(rest);
        SagaQueryCriteria.RefuseCriteria(rest, GetQueryCapabilities(sagaTypeName));
        if (!SupportsIdleQueries(sagaTypeName)) return SagaQueryResult.Empty(pageNumber, pageSize);
        var entry = sagaIndex()[sagaTypeName];

        // GH-6533: a tenant's sagas, with a session for the tenant
        var tenant = queryTenantFor(entry.SagaType, tenantId);
        await using var session = tenant == null ? _sessions.QuerySession() : _sessions.QuerySession(tenant);
        var task = (Task<SagaQueryResult>)typeof(DocumentStoreSagaStoreDiagnostics)
            .GetMethod(nameof(queryByLastModifiedAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(entry.SagaType)
            .Invoke(null, [session, entry.SagaType, range, rest, pageNumber, pageSize, ct])!;
        return await task.ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga criteria are refused through GetQueryCapabilities when dynamic code is unavailable.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Saga criteria are refused through GetQueryCapabilities when dynamic code is unavailable.")]
    private static async Task<SagaQueryResult> queryByLastModifiedAsync<TSaga>(IDocumentReadOperations session,
        Type sagaType, SagaLastModifiedRange range, DocumentQueryOptions options, int pageNumber, int pageSize,
        CancellationToken ct) where TSaga : Saga
    {
        // GH-5572: a retained, completed saga is not idle
        var queryable = SagaLastModifiedQueries.Filter(SagaCompletionQueries.OpenOnly(session.Query<TSaga>()), range);
        queryable = SagaLastModifiedQueries.Order(queryable, options, "Id");

        try
        {
            var total = await queryable.CountAsync(ct).ConfigureAwait(false);
            var sagas = await queryable.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync(ct)
                .ConfigureAwait(false);

            var list = new List<SagaInstanceState>(sagas.Count);
            foreach (var saga in sagas)
            {
                var id = extractIdentity(saga, sagaType) ?? Guid.Empty;
                list.Add(buildInstance(sagaType, id, saga));
            }

            return new SagaQueryResult(list, total, pageNumber, pageSize);
        }
        catch (Exception e) when (DocumentQueryCriteria.IsTranslationFailure(e))
        {
            throw options.Untranslatable(e);
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Diagnostics only: serializes saga state for a monitoring tool. Saga state types are rooted by handler discovery. Same suppression the Marten-only copy carried (GH-5142).")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Diagnostics only: serializes saga state for a monitoring tool. Without reflection-based JSON in a native image this read fails, not message handling. Same suppression the Marten-only copy carried (GH-5142).")]
    private static SagaInstanceState buildInstance(Type sagaType, object identity, object saga)
    {
        var stateJson = JsonSerializer.SerializeToElement(saga, sagaType);
        var isCompleted = saga is Saga sagaBase && sagaBase.IsCompleted();

        // LastModified would cost a metadata round trip per saga in a list call, which is too much for a
        // diagnostic peek, so it is left null.
        return new SagaInstanceState(sagaType.FullNameInCode(), identity, isCompleted, stateJson, null);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Reads the conventional Id member of a saga state type rooted by handler discovery, whose Id the saga codegen already binds to.")]
    private static object? extractIdentity(object saga, Type sagaType)
    {
        var idMember = (MemberInfo?)sagaType.GetProperty("Id") ?? sagaType.GetField("Id");
        return idMember switch
        {
            PropertyInfo p => p.GetValue(saga),
            FieldInfo f => f.GetValue(saga),
            _ => null
        };
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Builds a strong-typed saga id from the value it wraps; the id type is rooted by the saga type, as for the aggregate load.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Builds a strong-typed saga id from the value it wraps; the id type is rooted by the saga type, as for the aggregate load.")]
    private static object? coerceIdentity(object identity, Type targetIdType)
    {
        if (identity is null) return null;
        if (identity.GetType() == targetIdType) return identity;

        // The interface boxes the id as object, so a caller may hand over a string for a Guid id (a URL
        // parameter rehydrated from JSON). Try the obvious conversions and give up quietly otherwise: null
        // reads upstream as "saga not found", which is right for a mistyped id.
        try
        {
            // GH-6701: a strong-typed id is built from the value it wraps, itself coerced from the text or value given
            var keyType = EventSourcedSagaPolicy.KeyTypeOf(targetIdType);
            if (keyType != targetIdType)
            {
                if (coerceIdentity(identity, keyType) is not { } key) return null;

                var valueType = ValueTypeInfo.ForType(targetIdType);
                return valueType.Ctor != null
                    ? valueType.Ctor.Invoke([key])
                    : valueType.Builder!.Invoke(null, [key]);
            }

            if (targetIdType == typeof(Guid) && identity is string s) return Guid.Parse(s);
            if (targetIdType == typeof(int) && identity is string si) return int.Parse(si);
            if (targetIdType == typeof(long) && identity is string sl) return long.Parse(sl);
            return Convert.ChangeType(identity, targetIdType);
        }
        catch
        {
            return null;
        }
    }

    private Dictionary<string, (Type SagaType, Type IdType)> sagaIndex()
    {
        if (_sagaIndex is not null) return _sagaIndex;
        lock (_gate)
        {
            if (_sagaIndex is not null) return _sagaIndex;

            var index = new Dictionary<string, (Type, Type)>(StringComparer.Ordinal);
            var rules = _runtime.Options.CodeGeneration;
            var container = _runtime.Options.HandlerGraph.Container;

            var sagaChains = _runtime.Options.HandlerGraph.SagaChains() // GH-5133: includes Separated saga chains
                .GroupBy(c => c.SagaType);

            foreach (var group in sagaChains)
            {
                var sagaType = group.Key;
                IPersistenceFrameProvider? owner;
                Type idType;
                try
                {
                    var chain = group.FirstOrDefault(c => c.DetermineAncillaryStoreType() != null) ?? group.First();

                    // The same precedence the saga chain's codegen uses: selective providers first, then the
                    // catch-all document stores in registration order, and a document store only takes a saga that
                    // belongs to it (GH-6476)
                    if (!rules.TryFindSagaPersistenceFrameProvider(container, sagaType, chain, out owner)) continue;
                    if (owner.GetType() != _providerType) continue;

                    // GH-5799: and the same store the saga chain's codegen writes to
                    if (!ownsStore(chain.DetermineAncillaryStoreType(), container)) continue;

                    idType = owner.DetermineSagaIdType(sagaType, chain, container);
                }
                catch
                {
                    // CanPersist may probe DI for a session or context. A resolution failure means this
                    // provider is not applicable, not that the whole diagnostic surface should fail.
                    continue;
                }

                // Indexed by FullName (canonical) and Name (caller-friendly short form) so the aggregator can
                // route on either.
                index.TryAdd(sagaType.FullName!, (sagaType, idType));
                index.TryAdd(sagaType.Name, (sagaType, idType));
            }

            _sagaIndex = index;
            return index;
        }
    }

    /// <summary>
    ///     GH-5799. Whether a saga chain routed to <paramref name="chainStoreType" /> (its
    ///     <c>DetermineAncillaryStoreType()</c>) commits to this store. An ancillary store owns exactly the chains
    ///     routed to it. The main store owns the rest, including a chain routed to a store type the container
    ///     cannot resolve to a document store, because the saga codegen falls back to the main store for those too.
    /// </summary>
    private bool ownsStore(Type? chainStoreType, IServiceContainer container)
    {
        if (_ancillaryStoreType != null) return chainStoreType == _ancillaryStoreType;
        if (chainStoreType == null) return true;

        return container.Services.GetService(chainStoreType) is not IDocumentSessionFactory;
    }
}
