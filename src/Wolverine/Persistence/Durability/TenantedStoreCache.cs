using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using ImTools;

namespace Wolverine.Persistence.Durability;

/// <summary>
///     GH-6526. The per-tenant message stores of a tenanted message source that builds one store per tenant id (the
///     PostgreSQL, SQL Server, MySQL, Oracle and SQLite tenancies). The hot path is a lock-free read of an
///     <see cref="ImHashMap{K,V}" />. Building a tenant's store runs at most once at a time per tenant id, whether
///     from a first lookup or from a refresh, and publishing it, like removing a tenant, happens under one lock that
///     also checks <see cref="RemovedTenants" />. So a tenant never gets two stores, a refresh never puts a removed
///     tenant back, and a store built for a tenant that was removed while it was being built is disposed rather than
///     published.
/// </summary>
internal sealed class TenantedStoreCache<T> where T : class, IMessageStore
{
    private readonly RemovedTenants _removed;
    private readonly object _publishLock = new();

    // One gate per tenant id, so building one tenant's store (which can migrate its database) never waits on another's
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _builds = new();

    private ImHashMap<string, T> _stores = ImHashMap<string, T>.Empty;

    public TenantedStoreCache(RemovedTenants removed)
    {
        _removed = removed;
    }

    public ImHashMap<string, T> Stores => Volatile.Read(ref _stores);

    public bool TryFind(string tenantId, [NotNullWhen(true)] out T? store)
    {
        return Stores.TryFind(tenantId, out store);
    }

    public bool Contains(string tenantId) => Stores.Contains(tenantId);

    /// <summary>
    ///     The tenant's store, building it with <paramref name="build" /> if there is none yet. Throws
    ///     <see cref="RemovedTenantException" /> for a tenant that was deregistered, including one deregistered while
    ///     its store was being built
    /// </summary>
    public async ValueTask<T> FindOrBuildAsync(string tenantId, Func<ValueTask<T>> build)
    {
        _removed.AssertNotRemoved(tenantId);

        if (TryFind(tenantId, out var existing)) return existing;

        var gate = _builds.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Some other caller built it while this one waited
            if (TryFind(tenantId, out existing)) return existing;
            _removed.AssertNotRemoved(tenantId);

            var store = await build().ConfigureAwait(false);
            if (tryPublish(tenantId, store, out existing)) return store;

            // Only removal can get here, since building is serialized per tenant: never hand out a store nothing tracks
            await disposeLoserAsync(store).ConfigureAwait(false);
            return existing ?? throw new RemovedTenantException(tenantId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    ///     For refresh: build the tenant's store if it is not there yet and the tenant was not deregistered
    /// </summary>
    public async ValueTask TryBuildAsync(string tenantId, Func<ValueTask<T>> build)
    {
        if (Contains(tenantId) || _removed.Contains(tenantId)) return;

        try
        {
            await FindOrBuildAsync(tenantId, build).ConfigureAwait(false);
        }
        catch (RemovedTenantException)
        {
            // Deregistered while the refresh was building it: nothing to add
        }
    }

    /// <summary>
    ///     GH-5840. Forget a deregistered tenant's store. Under the same lock as publishing, so a store built for the
    ///     tenant just before it was deregistered is either removed here or refused there
    /// </summary>
    public TenantStoreRemoval RemoveTenant(string tenantId)
    {
        lock (_publishLock)
        {
            return TenantStoreRemoval.FromPerTenantCache(ref _stores, tenantId);
        }
    }

    private bool tryPublish(string tenantId, T store, out T? existing)
    {
        lock (_publishLock)
        {
            if (_stores.TryFind(tenantId, out existing)) return false;

            if (_removed.Contains(tenantId))
            {
                existing = null;
                return false;
            }

            Volatile.Write(ref _stores, _stores.AddOrUpdate(tenantId, store));
            existing = null;
            return true;
        }
    }

    private static async ValueTask disposeLoserAsync(T store)
    {
        try
        {
            await store.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A store that was never started has little to dispose, and a failure here must not hide the real outcome
        }
    }
}
