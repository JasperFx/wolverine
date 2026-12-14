using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;

namespace Wolverine.MySql;

internal class MySqlTenantedMessageStore : ITenantedMessageSource, ITenantStoreRemoval
{
    private readonly MySqlBackedPersistence _persistence;
    private readonly SagaTableDefinition[] _sagaTables;
    private readonly IWolverineRuntime _runtime;
    private readonly TenantedStoreCache<MySqlMessageStore> _stores;

    public MySqlTenantedMessageStore(IWolverineRuntime runtime, MySqlBackedPersistence persistence,
        IEnumerable<SagaTableDefinition> sagaTables)
    {
        _persistence = persistence;
        _sagaTables = sagaTables.ToArray();
        _runtime = runtime;
        _stores = new TenantedStoreCache<MySqlMessageStore>(runtime.Options.RemovedTenants);
    }

    public DatabaseCardinality Cardinality => _persistence.DataSourceTenancy?.Cardinality ??
                                              _persistence.ConnectionStringTenancy!.Cardinality;

    public async ValueTask<IMessageStore> FindAsync(string tenantId)
    {
        // GH-5840: a deregistered tenant is refused, so a stray message cannot rebuild its store. GH-6526: built once
        // per tenant, and never published for a tenant deregistered while it was being built
        return await _stores.FindOrBuildAsync(tenantId, async () =>
        {
            MySqlMessageStore store;
            if (_persistence.DataSourceTenancy != null)
            {
                var source = await _persistence.DataSourceTenancy.FindAsync(tenantId);
                store = buildTenantStoreForDataSource(source);
            }
            else
            {
                var connectionString = await _persistence.ConnectionStringTenancy!.FindAsync(tenantId);
                store = buildTenantStoreForConnectionString(connectionString);
            }

            store.TenantIds.Fill(tenantId);

            if (_runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None)
            {
                await store.Admin.MigrateAsync();
            }

            return store;
        });
    }

    /// <summary>
    /// GH-3860. A MySQL schema IS a database, so the single configured envelope storage schema name that
    /// works for PostgreSQL and SQL Server — where a schema is a namespace *inside* the database named by
    /// the connection string — discards the tenant's own database entirely and collapses every tenant onto
    /// one physical set of tables. A tenant's database is therefore its schema. Falls back to the configured
    /// name only when the connection string names no database at all, which cannot address a tenant anyway.
    /// </summary>
    private string schemaNameFor(string? connectionString)
    {
        if (connectionString.IsEmpty()) return _persistence.EnvelopeStorageSchemaName;

        var database = new MySqlConnectionStringBuilder(connectionString).Database;

        return database.IsEmpty() ? _persistence.EnvelopeStorageSchemaName : database;
    }

    private MySqlMessageStore buildTenantStoreForConnectionString(string connectionString)
    {
        var dataSource = MySqlDataSourceFactory.Create(connectionString);
        var settings = new DatabaseSettings
        {
            // GH-4805. Tenant databases need the saga serializer options too -- a multi-tenanted
            // app's sagas live in these, not in the main database.
            SagaSerializerOptions = _persistence.SagaSerializerOptions,
            CommandQueuesEnabled = false,
            DataSource = dataSource,
            ConnectionString = connectionString,
            Role = MessageStoreRole.Tenant,
            ScheduledJobLockId = _persistence.ScheduledJobLockId,
            SchemaName = schemaNameFor(connectionString)
        };

        var store = new MySqlMessageStore(settings, _runtime.Options.Durability, dataSource,
            _runtime.LoggerFactory.CreateLogger<MySqlMessageStore>(), _sagaTables);
        store.Name = store.Describe().DatabaseUri().ToString();
        return store;
    }

    private MySqlMessageStore buildTenantStoreForDataSource(MySqlDataSource source)
    {
        var settings = new DatabaseSettings
        {
            // GH-4805. Tenant databases need the saga serializer options too -- a multi-tenanted
            // app's sagas live in these, not in the main database.
            SagaSerializerOptions = _persistence.SagaSerializerOptions,
            CommandQueuesEnabled = false,
            DataSource = source,
            Role = MessageStoreRole.Tenant,
            ScheduledJobLockId = _persistence.ScheduledJobLockId,
            SchemaName = schemaNameFor(source.ConnectionString)
        };

        // The tenant's data source was registered by the caller, who owns it
        var store = new MySqlMessageStore(settings, _runtime.Options.Durability, source,
            _runtime.LoggerFactory.CreateLogger<MySqlMessageStore>(), _sagaTables, ownsDataSource: false);

        // Same naming as the connection string path above. Left unset, every tenant registered by
        // MySqlDataSource kept the "default" name -- and both MultiTenantedQueueListener and
        // MultiTenantedQueueSender cache per database BY NAME, so all of them collapsed onto one entry:
        // only the first tenant database ever got a listener, and every tenant after the first sent its
        // messages into the first one's database.
        store.Name = store.Describe().DatabaseUri().ToString();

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
        if (_persistence.ConnectionStringTenancy != null)
        {
            await _persistence.ConnectionStringTenancy.RefreshAsync();

            foreach (var assignment in _persistence.ConnectionStringTenancy.AllActiveByTenant())
            {
                // GH-6526: shares the per-tenant build with FindAsync(), so a tenant never gets two stores
                await _stores.TryBuildAsync(assignment.TenantId, async () =>
                {
                    var store = buildTenantStoreForConnectionString(assignment.Value);
                    store.TenantIds.Fill(assignment.TenantId);

                    if (withMigration && _runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None)
                    {
                        await store.Admin.MigrateAsync();
                    }

                    return store;
                });
            }
        }
        else
        {
            await _persistence.DataSourceTenancy!.RefreshAsync();

            foreach (var assignment in _persistence.DataSourceTenancy.AllActiveByTenant())
            {
                // GH-6526: shares the per-tenant build with FindAsync(), so a tenant never gets two stores
                await _stores.TryBuildAsync(assignment.TenantId, async () =>
                {
                    var store = buildTenantStoreForDataSource(assignment.Value);
                    store.TenantIds.Fill(assignment.TenantId);

                    if (_runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None)
                    {
                        await store.Admin.MigrateAsync();
                    }

                    return store;
                });
            }
        }
    }

    /// <summary>
    ///     GH-5840. Forget a deregistered tenant's store; see <see cref="TenantStoreRemoval.FromPerTenantCache{T}" />
    /// </summary>
    public TenantStoreRemoval RemoveTenant(string tenantId)
    {
        return _stores.RemoveTenant(tenantId);
    }

    public IReadOnlyList<IMessageStore> AllActive()
    {
        return _stores.Stores.Enumerate().Select(x => x.Value).ToList();
    }

    public IReadOnlyList<Assignment<IMessageStore>> AllActiveByTenant()
    {
        return _stores.Stores.Enumerate().Select(x => new Assignment<IMessageStore>(x.Key, x.Value)).ToList();
    }

    public async ValueTask ConfigureDatabaseAsync(Func<IMessageDatabase, ValueTask> configureDatabase)
    {
        await RefreshAsync();
        foreach (var store in _stores.Stores.Enumerate().Select(x => x.Value).ToArray())
        {
            await configureDatabase(store);
        }
    }
}
