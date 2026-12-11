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
/// the tenants assigned to it. A database that is neither, such as an ancillary store's, carries none.
/// </remarks>
internal static class SagaCountSweep
{
    /// <summary>
    /// The tenants whose saga counts go with <paramref name="store" />: null for the default tenant when it is the main
    /// message database, and the tenant ids kept in it when it is a tenant database of database-per-tenant storage.
    /// </summary>
    public static IReadOnlyList<string?> TenantsCountedWith(IWolverineRuntime runtime, IMessageStore store)
    {
        var storage = runtime.Storage;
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
                if (sameDatabase(assignment.Value, store) && !tenants.Contains(assignment.TenantId))
                {
                    tenants.Add(assignment.TenantId);
                }
            }

            return tenants;
        }

        return storage is not null && sameDatabase(storage, store) ? [null] : [];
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

            foreach (var tenant in tenants)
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
}
