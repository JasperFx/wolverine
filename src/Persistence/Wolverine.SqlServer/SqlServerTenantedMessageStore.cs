using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;
using Wolverine.SqlServer.Persistence;
using Wolverine.SqlServer.Util;

namespace Wolverine.SqlServer;

internal class SqlServerTenantedMessageStore : ITenantedMessageSource, ITenantStoreRemoval
{
    private ImHashMap<string, SqlServerMessageStore> _values = ImHashMap<string, SqlServerMessageStore>.Empty;
    private readonly SqlServerBackedPersistence _persistence;
    private readonly SagaTableDefinition[] _sagaTables;
    private readonly IWolverineRuntime _runtime;
    private ImHashMap<string, SqlServerMessageStore> _stores = ImHashMap<string, SqlServerMessageStore>.Empty;
    
    public SqlServerTenantedMessageStore(IWolverineRuntime runtime, SqlServerBackedPersistence persistence,
        SagaTableDefinition[] sagaTables)
    {
        if (persistence.ConnectionStringTenancy == null)
        {
            throw new ArgumentOutOfRangeException(nameof(persistence), "No multi-tenancy configured for Sql Server");
        }
        
        _persistence = persistence;
        _sagaTables = sagaTables;
        _runtime = runtime;
    }

    public ITenantedSource<string> DataSource { get; set; } = null!;

    public DatabaseCardinality Cardinality => DataSource.Cardinality;
    public async ValueTask<IMessageStore> FindAsync(string tenantId)
    {
        // GH-5840: a deregistered tenant is refused, so a stray message cannot rebuild its store
        _runtime.Options.RemovedTenants.AssertNotRemoved(tenantId);

        if (_stores.TryFind(tenantId, out var store))
        {
            return store;
        }

        var connectionString = await _persistence.ConnectionStringTenancy!.FindAsync(tenantId);
        store = buildTenantStoreForConnectionString(connectionString);
        store.TenantIds.Fill(tenantId);
        
        if (_runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None)
        {
            await store.Admin.MigrateAsync();
        }
        
        _runtime.Options.RemovedTenants.AssertNotRemoved(tenantId);
        _stores = _stores.AddOrUpdate(tenantId, store);
        return store;
    }

    private SqlServerMessageStore buildTenantStoreForConnectionString(string connectionString)
    {
        SqlServerMessageStore store;
        
        // TODO -- do some idempotency so that you don't build two or more stores for the same tenant id
        var settings = new DatabaseSettings
        {
            // GH-4805. Tenant databases need the saga serializer options too -- a multi-tenanted
            // app's sagas live in these, not in the main database.
            SagaSerializerOptions = _persistence.SagaSerializerOptions,
            // Always disable command queues for tenant databases
            CommandQueuesEnabled = false,
            // TODO -- set the AutoCreate here
            ConnectionString = connectionString,
            Role = MessageStoreRole.Tenant,
            ScheduledJobLockId = _persistence.ScheduledJobLockId,
            SchemaName = _persistence.EnvelopeStorageSchemaName,
            // GH-6397. Tenant connections get the same callback as the main database
            ConfigureConnection = SqlServerConnections.Wrap(_persistence.ConnectionConfiguration)
        };

        store = new SqlServerMessageStore(settings, _runtime.Options.Durability,
            _runtime.LoggerFactory.CreateLogger<SqlServerMessageStore>(), _sagaTables);

        // Left unset, every tenant store kept the "default" name -- and both MultiTenantedQueueListener and
        // MultiTenantedQueueSender cache per database BY NAME. The sender keys that map by tenant id AND by
        // store name, so the second tenant hit the first tenant's entry and sent its messages into the wrong
        // database. Matches what the PostgreSQL, MySQL, SQLite and Oracle tenancies already do.
        store.Name = store.Describe().DatabaseUri().ToString();

        _persistence.ApplyStoreConfigurations(store);
        return store;
    }

    public Task RefreshAsync()
    {
        return RefreshAsync(true);
    }

    public Task RefreshLiteAsync()
    {
        return RefreshAsync(false);
    }

    public async Task RefreshAsync(bool withMigration)
    {
        await _persistence.ConnectionStringTenancy!.RefreshAsync();

        foreach (var assignment in _persistence.ConnectionStringTenancy!.AllActiveByTenant())
        {
            // TODO -- some idempotency
            if (!_stores.Contains(assignment.TenantId) && !_runtime.Options.RemovedTenants.Contains(assignment.TenantId))
            {
                var store = buildTenantStoreForConnectionString(assignment.Value);
                store.TenantIds.Fill(assignment.TenantId);
                
                if (withMigration && _runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None)
                {
                    await store.Admin.MigrateAsync();
                }
                
                _stores = _stores.AddOrUpdate(assignment.TenantId, store);
            }
        }
    }

    /// <summary>
    ///     GH-5840. Forget a deregistered tenant's store; see <see cref="TenantStoreRemoval.FromPerTenantCache{T}" />
    /// </summary>
    public TenantStoreRemoval RemoveTenant(string tenantId)
    {
        return TenantStoreRemoval.FromPerTenantCache(ref _stores, tenantId);
    }

    public IReadOnlyList<IMessageStore> AllActive()
    {
        return _stores.Enumerate().Select(x => x.Value).ToList();
    }

    public IReadOnlyList<Assignment<IMessageStore>> AllActiveByTenant()
    {
        return _stores.Enumerate().Select(x => new Assignment<IMessageStore>(x.Key, x.Value)).ToList();
    }

    public async ValueTask ConfigureDatabaseAsync(Func<IMessageDatabase, ValueTask> configureDatabase)
    {
        await RefreshAsync();
        foreach (var store in _stores.Enumerate().Select(x => x.Value).ToArray())
        {
            await configureDatabase(store);
        }
    }
}