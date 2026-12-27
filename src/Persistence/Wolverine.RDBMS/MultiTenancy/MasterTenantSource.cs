using System.Collections.Immutable;
using ImTools;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Weasel.Core;

namespace Wolverine.RDBMS.MultiTenancy;

public interface ITenantDatabaseRegistry
{
    Task<string> TryFindTenantConnectionString(string tenantId);
    Task<IReadOnlyList<Assignment<string>>> LoadAllTenantConnectionStrings();

    IDatabaseProvider Provider { get; }

    /// <summary>
    /// Add or update a tenant record in the master tenants table.
    /// </summary>
    Task AddTenantRecordAsync(string tenantId, string connectionString);

    /// <summary>
    /// Set the disabled flag on a tenant record.
    /// </summary>
    Task SetTenantDisabledAsync(string tenantId, bool disabled);

    /// <summary>
    /// Delete a tenant record entirely from the master tenants table.
    /// </summary>
    Task DeleteTenantRecordAsync(string tenantId);

    /// <summary>
    /// Load all tenant IDs that are currently disabled.
    /// </summary>
    Task<IReadOnlyList<string>> LoadDisabledTenantIdsAsync();
}

public class MasterTenantSource : IDynamicTenantSource<string>
{
    private readonly ITenantDatabaseRegistry _tenantRegistry;
    private readonly WolverineOptions _options;
    
    // Seed databases should probably go on
    private ImHashMap<string, string> _values = ImHashMap<string, string>.Empty;

    // GH-4586: what the tenants table says is switched off, so a disabled tenant can be refused as
    // disabled rather than reported as unknown
    private ImmutableHashSet<string> _disabled = ImmutableHashSet<string>.Empty;

    // GH-6526. _values and _disabled change only under _ledger.SyncRoot, and what a refresh or a cold lookup read from
    // the tenants table is never applied over a tenant an administrative operation changed after that read began
    private readonly TenantChangeLedger _ledger = new();

    // Maybe just push in options?
    // Get TenantIdStyle on WolverineOptions.Durability
    public MasterTenantSource(ITenantDatabaseRegistry tenantRegistry, WolverineOptions options)
    {
        _tenantRegistry = tenantRegistry;
        _options = options;
    }

    public DatabaseCardinality Cardinality => DatabaseCardinality.DynamicMultiple;
    public async ValueTask<string> FindAsync(string tenantId)
    {
        tenantId = _options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);

        if (_disabled.Contains(tenantId))
        {
            throw new DisabledTenantException(tenantId);
        }

        if (_values.TryFind(tenantId, out var connectionString)) return connectionString;

        var version = _ledger.Version;
        var stored = await _tenantRegistry.TryFindTenantConnectionString(tenantId);

        if (stored.IsEmpty())
        {
            throw new UnknownTenantIdException(tenantId);
        }

        // GH-4586: the registry hands back the row whatever its disabled flag says, so a tenant that
        // was switched off resolved here anyway on the first lookup after the cache lost it -- which
        // is every lookup, since DisableTenantAsync removes it from the cache. Ask before trusting a
        // row we have not resolved before; a hit is the cold path, once per tenant.
        await refreshDisabledAsync();

        connectionString = _tenantRegistry.Provider.AddApplicationNameToConnectionString(stored, _options.ServiceName);

        lock (_ledger.SyncRoot)
        {
            if (_disabled.Contains(tenantId))
            {
                throw new DisabledTenantException(tenantId);
            }

            // GH-6526: disabled, enabled, added or removed while this lookup read the table. The cache already holds
            // what that operation left, so answer from it rather than from the stale read
            if (_ledger.ChangedSince(tenantId, version))
            {
                return _values.TryFind(tenantId, out var current)
                    ? current
                    : throw new UnknownTenantIdException(tenantId);
            }

            _values = _values.AddOrUpdate(tenantId, connectionString);
        }

        return connectionString;
    }

    private async Task refreshDisabledAsync()
    {
        var version = _ledger.Version;
        var disabled = await _tenantRegistry.LoadDisabledTenantIdsAsync();
        var fresh = disabled
            .Select(x => _options.Durability.TenantIdStyle.MaybeCorrectTenantId(x))
            .ToImmutableHashSet();

        lock (_ledger.SyncRoot)
        {
            // GH-6526: a tenant disabled or enabled since this read began keeps what that operation set
            foreach (var tenantId in _ledger.ChangedSince(version))
            {
                fresh = _disabled.Contains(tenantId) ? fresh.Add(tenantId) : fresh.Remove(tenantId);
            }

            _disabled = fresh;
        }
    }

    public async Task RefreshAsync()
    {
        var version = _ledger.Version;

        // LoadAllTenantConnectionStrings first, and not only out of habit: it is the call that seeds and
        // creates the tenants table, and this runs during resource setup on a database that may not have
        // one yet
        var allAssignments = await _tenantRegistry.LoadAllTenantConnectionStrings();

        await refreshDisabledAsync();

        lock (_ledger.SyncRoot)
        {
            foreach (var assignment in allAssignments)
            {
                var tenantId = _options.Durability.TenantIdStyle.MaybeCorrectTenantId(assignment.TenantId);

                // GH-6526: never bring back a tenant removed or disabled after this refresh read the table
                if (_values.Contains(tenantId) || _ledger.ChangedSince(tenantId, version)) continue;

                var connectionString =
                    _tenantRegistry.Provider.AddApplicationNameToConnectionString(assignment.Value, _options.ServiceName);

                _values = _values.AddOrUpdate(tenantId, connectionString);
            }
        }
    }

    public IReadOnlyList<string> AllActive()
    {
        return _values.Enumerate().Select(x => x.Value).Distinct().ToList();
    }

    public IReadOnlyList<Assignment<string>> AllActiveByTenant()
    {
        return _values.Enumerate().Select(pair => new Assignment<string>(pair.Key, pair.Value)).ToList();
    }

    public async Task AddTenantAsync(string tenantId, string connectionValue)
    {
        tenantId = _options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        await _tenantRegistry.AddTenantRecordAsync(tenantId, connectionValue);

        // GH-5840: adding a tenant through Wolverine readmits one that was deregistered from this process
        _options.RemovedTenants.Readmit(tenantId);

        var connectionString = _tenantRegistry.Provider.AddApplicationNameToConnectionString(connectionValue, _options.ServiceName);

        lock (_ledger.SyncRoot)
        {
            // AddTenantRecordAsync is an upsert that re-enables the row
            _disabled = _disabled.Remove(tenantId);
            _values = _values.AddOrUpdate(tenantId, connectionString);
            _ledger.RecordChange(tenantId);
        }
    }

    public async Task DisableTenantAsync(string tenantId)
    {
        tenantId = _options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        await _tenantRegistry.SetTenantDisabledAsync(tenantId, true);

        lock (_ledger.SyncRoot)
        {
            _values = _values.Without(tenantId);
            _disabled = _disabled.Add(tenantId);
            _ledger.RecordChange(tenantId);
        }
    }

    public async Task RemoveTenantAsync(string tenantId)
    {
        tenantId = _options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        await _tenantRegistry.DeleteTenantRecordAsync(tenantId);

        lock (_ledger.SyncRoot)
        {
            _values = _values.Without(tenantId);

            // the row is gone, so this tenant is now unknown rather than disabled
            _disabled = _disabled.Remove(tenantId);
            _ledger.RecordChange(tenantId);
        }
    }

    public async Task<IReadOnlyList<string>> AllDisabledAsync()
    {
        return await _tenantRegistry.LoadDisabledTenantIdsAsync();
    }

    public async Task EnableTenantAsync(string tenantId)
    {
        tenantId = _options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        await _tenantRegistry.SetTenantDisabledAsync(tenantId, false);

        // Re-populate the cache for this tenant
        var connectionString = await _tenantRegistry.TryFindTenantConnectionString(tenantId);

        lock (_ledger.SyncRoot)
        {
            _disabled = _disabled.Remove(tenantId);

            if (connectionString.IsNotEmpty())
            {
                _values = _values.AddOrUpdate(tenantId,
                    _tenantRegistry.Provider.AddApplicationNameToConnectionString(connectionString, _options.ServiceName));
            }

            _ledger.RecordChange(tenantId);
        }
    }
}