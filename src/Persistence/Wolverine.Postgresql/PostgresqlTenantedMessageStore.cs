using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;

namespace Wolverine.Postgresql;

internal class PostgresqlTenantedMessageStore : ITenantedMessageSource, ITenantStoreRemoval
{
    private readonly PostgresqlBackedPersistence _persistence;
    private readonly SagaTableDefinition[] _sagaTables;
    private readonly IWolverineRuntime _runtime;
    private readonly TenantedStoreCache<PostgresqlMessageStore> _stores;
    
    public PostgresqlTenantedMessageStore(IWolverineRuntime runtime, PostgresqlBackedPersistence persistence,
        SagaTableDefinition[] sagaTables)
    {
        _persistence = persistence;
        _sagaTables = sagaTables;
        _runtime = runtime;
        _stores = new TenantedStoreCache<PostgresqlMessageStore>(runtime.Options.RemovedTenants);
    }

    public DatabaseCardinality Cardinality => _persistence.DataSourceTenancy?.Cardinality ??
                                              _persistence.ConnectionStringTenancy!.Cardinality;
    public async ValueTask<IMessageStore> FindAsync(string tenantId)
    {
        // GH-5840: a deregistered tenant is refused, so a stray message cannot rebuild its store. GH-6526: built once
        // per tenant, and never published for a tenant deregistered while it was being built
        return await _stores.FindOrBuildAsync(tenantId, async () =>
        {
            PostgresqlMessageStore store;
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

    private PostgresqlMessageStore buildTenantStoreForConnectionString(string connectionString)
    {
        PostgresqlMessageStore store;
        var npgsqlDataSource = _persistence.BuildDataSource(connectionString);
        var settings = new DatabaseSettings
        {
            // GH-4805. Tenant databases need the saga serializer options too -- a multi-tenanted
            // app's sagas live in these, not in the main database.
            SagaSerializerOptions = _persistence.SagaSerializerOptions,
            // Always disable command queues for tenant databases
            CommandQueuesEnabled = false,
            // TODO -- set the AutoCreate here
            DataSource = npgsqlDataSource,
            ConnectionString = connectionString,
            Role = MessageStoreRole.Tenant,
            ScheduledJobLockId = _persistence.ScheduledJobLockId,
            SchemaName = _persistence.EnvelopeStorageSchemaName
        };

        store = new PostgresqlMessageStore(settings, _runtime.Options.Durability, npgsqlDataSource,
            _runtime.LoggerFactory.CreateLogger<PostgresqlMessageStore>(), _sagaTables);
        store.Name = store.Describe().DatabaseUri().ToString();
        return store;
    }

    private PostgresqlMessageStore buildTenantStoreForDataSource(NpgsqlDataSource source)
    {
        PostgresqlMessageStore store;
        var settings = new DatabaseSettings
        {
            // GH-4805. Tenant databases need the saga serializer options too -- a multi-tenanted
            // app's sagas live in these, not in the main database.
            SagaSerializerOptions = _persistence.SagaSerializerOptions,
            // You always want the command queues disabled for non-default databases
            CommandQueuesEnabled = false,
            // TODO -- set the AutoCreate here
            DataSource = source,
            Role = MessageStoreRole.Tenant,
            ScheduledJobLockId = _persistence.ScheduledJobLockId,
            SchemaName = _persistence.EnvelopeStorageSchemaName
        };

        // The tenant's data source was registered by the caller, who owns it
        store = new PostgresqlMessageStore(settings, _runtime.Options.Durability, source,
            _runtime.LoggerFactory.CreateLogger<PostgresqlMessageStore>(), _sagaTables, ownsDataSource: false);

        // Same naming as the connection string path. Left unset, every tenant database registered by
        // NpgsqlDataSource kept the "default" name, and MultiTenantedQueueListener / MultiTenantedQueueSender
        // both cache per database BY NAME -- so only the first tenant database ever got a listener.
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

                    if (withMigration && _runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None)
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