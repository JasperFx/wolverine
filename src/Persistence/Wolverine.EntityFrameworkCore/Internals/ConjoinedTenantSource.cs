using System.Collections.Immutable;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.Runtime;

namespace Wolverine.EntityFrameworkCore.Internals;

/// <summary>
///     The authoritative tenant list for a conjoined multi-tenant DbContext, backed
///     by the message store's wolverine_tenants registry table. Registering this as
///     IDynamicTenantSource&lt;string&gt; lights up CritterWatch's tenant management --
///     add/disable/enable/remove fan out here. The "connection value" for every
///     tenant is the shared application database
/// </summary>
internal class ConjoinedTenantSource<T> : IDynamicTenantSource<string> where T : DbContext
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ConjoinedTenantSource<T>> _logger;
    private readonly object _locker = new();
    private ITenantDatabaseRegistry? _registry;
    private ImHashMap<string, string> _active = ImHashMap<string, string>.Empty;

    // GH-6526. _active and the disabled tenants change only under _ledger.SyncRoot, and a refresh never applies what it
    // read from the tenants table over a tenant an add, disable, enable or remove changed after that read began
    private readonly TenantChangeLedger _ledger = new();

    /// <summary>
    ///     GH-6526. This host's disabled tenants, which every context it builds is pinned to
    /// </summary>
    internal ConjoinedDisabledTenants Disabled { get; } = new();

    public ConjoinedTenantSource(IServiceProvider serviceProvider, ILogger<ConjoinedTenantSource<T>> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public DatabaseCardinality Cardinality => DatabaseCardinality.Single;

    private WolverineOptions options => _serviceProvider.GetRequiredService<IWolverineRuntime>().Options;

    private ITenantDatabaseRegistry registry
    {
        get
        {
            if (_registry != null)
            {
                return _registry;
            }

            lock (_locker)
            {
                if (_registry != null)
                {
                    return _registry;
                }

                var store = _serviceProvider.GetRequiredService<IMessageStore>();
                if (store is not ITenantDatabaseRegistry tenantRegistry)
                {
                    throw new InvalidOperationException(
                        $"Conjoined tenancy for {typeof(T).FullNameInCode()} requires relational database message storage with the wolverine_tenants registry table");
                }

                _registry = tenantRegistry;
                return _registry;
            }
        }
    }

    private string sharedConnectionString
    {
        get
        {
            var database = (IMessageDatabase)_serviceProvider.GetRequiredService<IMessageStore>();
            return database.Settings.ConnectionString ?? database.Settings.DataSource?.ConnectionString ?? string.Empty;
        }
    }

    private IConjoinedTenantPartitions<T>? partitions => _serviceProvider.GetService<IConjoinedTenantPartitions<T>>();

    public ValueTask<string> FindAsync(string tenantId)
    {
        tenantId = options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        if (Disabled.Contains(tenantId))
        {
            // GH-4586: the tenant is registered, it was switched off -- say which
            throw new DisabledTenantException(tenantId);
        }

        // Every conjoined tenant shares the application database
        return new ValueTask<string>(sharedConnectionString);
    }

    public async Task RefreshAsync()
    {
        var version = _ledger.Version;
        var assignments = await registry.LoadAllTenantConnectionStrings();
        var connectionString = sharedConnectionString;

        lock (_ledger.SyncRoot)
        {
            var active = ImHashMap<string, string>.Empty;
            foreach (var assignment in assignments)
            {
                if (_ledger.ChangedSince(assignment.TenantId, version)) continue;
                active = active.AddOrUpdate(assignment.TenantId, connectionString);
            }

            // A tenant added, or removed, since this read began keeps what that operation left
            foreach (var tenantId in _ledger.ChangedSince(version))
            {
                if (_active.TryFind(tenantId, out var current)) active = active.AddOrUpdate(tenantId, current);
            }

            _active = active;
        }

        await refreshDisabledAsync();
    }

    private async Task<IReadOnlyList<string>> refreshDisabledAsync()
    {
        var version = _ledger.Version;
        var disabled = await registry.LoadDisabledTenantIdsAsync();

        lock (_ledger.SyncRoot)
        {
            var fresh = disabled.ToImmutableHashSet();

            // GH-6526: a tenant disabled or enabled since this read began keeps what that operation set
            foreach (var tenantId in _ledger.ChangedSince(version))
            {
                fresh = Disabled.Contains(tenantId) ? fresh.Add(tenantId) : fresh.Remove(tenantId);
            }

            Disabled.Replace(fresh);
        }

        return disabled;
    }

    public IReadOnlyList<string> AllActive()
    {
        return _active.Enumerate().Select(x => x.Value).Distinct().ToList();
    }

    public IReadOnlyList<Assignment<string>> AllActiveByTenant()
    {
        return _active.Enumerate().Select(x => new Assignment<string>(x.Key, x.Value)).ToList();
    }

    public Task AddTenantAsync(string tenantId, string connectionValue)
    {
        throw new InvalidOperationException(
            "Conjoined multi-tenancy uses a single, shared application database -- tenants cannot be assigned their own connection string. Use AddTenantAsync(tenantId) instead.");
    }

    public async Task<string> AddTenantAsync(string tenantId, CancellationToken token = default)
    {
        tenantId = options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);

        // Empty connection string marks a conjoined (shared database) tenant record
        await registry.AddTenantRecordAsync(tenantId, string.Empty);
        var connectionString = sharedConnectionString;

        lock (_ledger.SyncRoot)
        {
            _active = _active.AddOrUpdate(tenantId, connectionString);
            Disabled.Enable(tenantId);
            _ledger.RecordChange(tenantId);
        }

        if (partitions != null)
        {
            var result = await partitions.AddTenantAsync(tenantId, token);
            if (!result.Succeeded)
            {
                // IDynamicTenantSource has nowhere to hand back the per-table
                // statuses, and a tenant registered without its partitions would
                // fail at its first write instead of here
                _logger.LogError(
                    "Registered conjoined tenant {TenantId} for {DbContextType}, but partition DDL failed for {Tables}",
                    tenantId, typeof(T).Name,
                    result.Failures.Select(x => x.TableName).Join(", "));

                throw new TenantPartitionException(result.Failures);
            }
        }

        _logger.LogInformation("Added conjoined tenant {TenantId} for {DbContextType}", tenantId, typeof(T).Name);
        return tenantId.ToLowerInvariant();
    }

    public async Task DisableTenantAsync(string tenantId)
    {
        tenantId = options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        await registry.SetTenantDisabledAsync(tenantId, true);

        lock (_ledger.SyncRoot)
        {
            Disabled.Disable(tenantId);
            _ledger.RecordChange(tenantId);
        }
    }

    public async Task EnableTenantAsync(string tenantId)
    {
        tenantId = options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        await registry.SetTenantDisabledAsync(tenantId, false);

        lock (_ledger.SyncRoot)
        {
            Disabled.Enable(tenantId);
            _ledger.RecordChange(tenantId);
        }
    }

    public async Task RemoveTenantAsync(string tenantId)
    {
        tenantId = options.Durability.TenantIdStyle.MaybeCorrectTenantId(tenantId);
        await registry.DeleteTenantRecordAsync(tenantId);

        lock (_ledger.SyncRoot)
        {
            _active = _active.Without(tenantId);
            Disabled.Enable(tenantId);
            _ledger.RecordChange(tenantId);
        }

        if (partitions != null)
        {
            // Hard delete for a partitioned conjoined tenant is the partition drop
            await partitions.DropTenantAsync(tenantId, deleteData: true);
        }
    }

    public async Task<IReadOnlyList<string>> AllDisabledAsync()
    {
        return await refreshDisabledAsync();
    }
}
