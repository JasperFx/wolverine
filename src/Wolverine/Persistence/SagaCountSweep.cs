using JasperFx.Documents;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;

namespace Wolverine.Persistence;

/// <summary>
/// GH-6426. Which saga counts the durability metrics sweep takes against a message database, and taking them.
/// </summary>
/// <remarks>
/// The rule follows the envelope counts: whichever node owns a database's durability agent counts against that
/// database, so a cluster counts each one once. The main message database carries the default tenant's sagas, for
/// every saga storage (an ancillary store's sagas and a RavenDB or EF Core saga included): the count is the saga
/// storage's own, wherever it keeps its sagas. Under database-per-tenant message storage each tenant database carries
/// the tenants assigned to it. A database that is neither, such as an ancillary store's, carries none. GH-6534 / GH-6535:
/// the main message database also carries each tenant a saga storage keeps apart there without a message database of
/// its own (<see cref="ISagaKnownTenants" />), such as each conjoined tenant, counted one by one. GH-6579: and each tenant
/// of an ancillary store's own tenant databases, for that store's saga types only.
/// </remarks>
internal static class SagaCountSweep
{
    /// <summary>
    /// The tenants whose saga counts go with <paramref name="store" />: null for the default tenant when it is the main
    /// message database, and the tenant ids kept in it when it is a tenant database of database-per-tenant storage.
    /// </summary>
    public static IReadOnlyList<string?> TenantsCountedWith(IWolverineRuntime runtime, IMessageStore store)
        => tenantsCountedWith(runtime.Storage, store);

    /// <summary>
    /// The tenants whose sagas <paramref name="storage" /> (the main message store, or an ancillary store's) keeps in
    /// <paramref name="store" />: see <see cref="TenantsCountedWith" />.
    /// </summary>
    private static IReadOnlyList<string?> tenantsCountedWith(IMessageStore? storage, IMessageStore store)
    {
        if (storage is MultiTenantedMessageStore multiTenanted)
        {
            var tenants = new List<string?>();
            var isMain = sameDatabase(multiTenanted.Main, store);
            if (isMain) tenants.Add(null);

            foreach (var assignment in multiTenanted.Source.AllActiveByTenant())
            {
                // A tenant kept in the main database shares its saga tables (a lightweight saga table has no tenant
                // column), so counting it as well would count the default tenant's sagas twice
                if (isMain || sameDatabase(multiTenanted.Main, assignment.Value)) continue;
                if (!sameDatabase(assignment.Value, store)) continue;

                // GH-6533: a source keyed by its database identifier rather than its tenant (Polecat's
                // "Polecat_{tenantId}") still names the tenants on the store it built. A source keyed by tenant is
                // counted by that tenant, as before
                var storeTenants = assignment.Value.TenantIds;
                IEnumerable<string> tenantIds = storeTenants.Count > 0 && !storeTenants.Contains(assignment.TenantId)
                    ? storeTenants
                    : [assignment.TenantId];
                foreach (var tenantId in tenantIds)
                {
                    if (!tenants.Contains(tenantId)) tenants.Add(tenantId);
                }
            }

            return tenants;
        }

        return storage is not null && sameDatabase(storage, store) ? [null] : [];
    }

    /// <summary>
    /// GH-6533. Every tenant <see cref="TenantsCountedWith" /> gives across all of the application's message databases:
    /// null for the default tenant, plus each tenant kept in a tenant database of database-per-tenant storage. A sweep
    /// over a saga storage's tenants (the retention sweep) visits each of these once, as the count sweep does across its
    /// databases.
    /// </summary>
    public static IReadOnlyList<string?> AllTenantsCounted(IWolverineRuntime runtime)
        => AllTenantsCounted(runtime, null);

    /// <summary>
    /// GH-6579. <see cref="AllTenantsCounted(IWolverineRuntime)" /> for the message store that goes with a saga storage:
    /// the main message store's when <paramref name="ancillaryStoreType" /> is null, else the ancillary store's own, so
    /// that each tenant database of an ancillary store with a database per tenant is visited too. Only the default
    /// tenant for an ancillary store that keeps one database, or none Wolverine knows of.
    /// </summary>
    public static IReadOnlyList<string?> AllTenantsCounted(IWolverineRuntime runtime, Type? ancillaryStoreType)
    {
        var storage = ancillaryStoreType == null ? runtime.Storage : ancillaryStorageOf(runtime, ancillaryStoreType);
        if (storage is not MultiTenantedMessageStore multiTenanted) return [null];

        var tenants = new List<string?>();
        var stores = new List<IMessageStore> { multiTenanted.Main };
        foreach (var assignment in multiTenanted.Source.AllActiveByTenant())
        {
            if (!stores.Any(x => sameDatabase(x, assignment.Value))) stores.Add(assignment.Value);
        }

        foreach (var store in stores)
        {
            foreach (var tenant in tenantsCountedWith(multiTenanted, store))
            {
                if (!tenants.Contains(tenant)) tenants.Add(tenant);
            }
        }

        return tenants;
    }

    private static IMessageStore? ancillaryStorageOf(IWolverineRuntime runtime, Type ancillaryStoreType)
    {
        var stores = runtime.Stores;
        return stores.HasAncillaryStoreFor(ancillaryStoreType) ? stores.FindAncillaryStore(ancillaryStoreType) : null;
    }

    private static bool sameDatabase(IMessageStore? one, IMessageStore other)
    {
        if (one is null) return false;
        if (ReferenceEquals(one, other)) return true;

        // The sweep keys its registrations by Uri, so the same Uri is the same database to it
        return one.Uri is not null && one.Uri == other.Uri;
    }

    /// <summary>
    /// Count every saga type <paramref name="diagnostics" /> can count, for each of <paramref name="tenants" />. A saga
    /// type or tenant the storage cannot count is left out, and a failing count is logged and left out too. Null when
    /// no saga type could even be listed.
    /// </summary>
    /// <param name="failing">
    /// The saga type and tenant pairs whose last count failed, so that a count that keeps failing is logged as an error
    /// once, and at debug level after that, rather than on every sweep. A count that succeeds again leaves it.
    /// </param>
    public static async Task<IReadOnlyList<SagaCount>?> CountAsync(ISagaStoreDiagnostics diagnostics,
        IReadOnlyList<string?> tenants, ILogger logger, Uri storeUri, HashSet<string> failing,
        CancellationToken cancellation)
    {
        IReadOnlyList<string> sagaTypes;
        try
        {
            var descriptors = await diagnostics.GetRegisteredSagasAsync(cancellation).ConfigureAwait(false);
            sagaTypes = descriptors
                .Select(x => x.StateType.FullName)
                .Where(x => !string.IsNullOrEmpty(x))
                .Distinct()
                .ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error listing the saga types to count for {Store}", storeUri);
            return null;
        }

        var counts = new List<SagaCount>();
        foreach (var sagaType in sagaTypes)
        {
            if (!diagnostics.SupportsSagaCounts(sagaType)) continue;

            var sagaTenants = await withKnownTenantsAsync(diagnostics, sagaType, tenants, logger, storeUri, failing,
                cancellation).ConfigureAwait(false);

            foreach (var tenant in sagaTenants)
            {
                cancellation.ThrowIfCancellationRequested();

                var key = sagaType + "/" + (tenant ?? string.Empty);
                try
                {
                    var count = await diagnostics.CountSagasAsync(sagaType, tenant, cancellation).ConfigureAwait(false);
                    counts.Add(new SagaCount(sagaType, tenant, count));
                    failing.Remove(key);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e) when (e is NotSupportedException or DocumentCriteriaNotSupportedException)
                {
                    // The storage keeps no per-tenant count for this saga type; that is not a failure
                    logger.LogDebug(e, "Saga type {SagaType} cannot be counted for tenant {TenantId}", sagaType,
                        tenant ?? "default");
                }
                catch (Exception e)
                {
                    var level = failing.Add(key) ? LogLevel.Error : LogLevel.Debug;
                    logger.Log(level, e, "Error counting the open {SagaType} sagas of tenant {TenantId} for {Store}",
                        sagaType, tenant ?? "default", storeUri);
                }
            }
        }

        return counts;
    }

    /// <summary>
    /// GH-6534 / GH-6535. The tenants to count <paramref name="sagaType" /> for: <paramref name="tenants" />, plus, where
    /// they include the default tenant's database, every tenant the saga storage keeps apart there without a message
    /// database of its own (<see cref="ISagaKnownTenants" />): each conjoined tenant, or each of Fisher's tenant files.
    /// </summary>
    private static async Task<IReadOnlyList<string?>> withKnownTenantsAsync(ISagaStoreDiagnostics diagnostics,
        string sagaType, IReadOnlyList<string?> tenants, ILogger logger, Uri storeUri, HashSet<string> failing,
        CancellationToken cancellation)
    {
        if (!tenants.Contains(null) || diagnostics is not ISagaKnownTenants knownTenants) return tenants;

        var key = sagaType + "/*known tenants*";
        try
        {
            var known = await knownTenants.KnownTenantsAsync(sagaType, cancellation).ConfigureAwait(false);
            failing.Remove(key);
            if (known.Count == 0) return tenants;

            var all = tenants.ToList();
            foreach (var tenant in known)
            {
                if (!all.Contains(tenant)) all.Add(tenant);
            }

            return all;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            var level = failing.Add(key) ? LogLevel.Error : LogLevel.Debug;
            logger.Log(level, e, "Error finding the tenants whose open {SagaType} sagas to count for {Store}", sagaType,
                storeUri);
            return tenants;
        }
    }
}
