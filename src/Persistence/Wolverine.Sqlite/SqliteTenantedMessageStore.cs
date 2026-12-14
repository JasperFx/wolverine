using System.Data.Common;
using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;

namespace Wolverine.Sqlite;

internal class SqliteTenantedMessageStore : ITenantedMessageSource, ITenantStoreRemoval
{
    private readonly SqliteBackedPersistence _persistence;
    private readonly SagaTableDefinition[] _sagaTables;
    private readonly IWolverineRuntime _runtime;
    private readonly TenantedStoreCache<SqliteMessageStore> _stores;

    public SqliteTenantedMessageStore(IWolverineRuntime runtime, SqliteBackedPersistence persistence,
        SagaTableDefinition[] sagaTables)
    {
        _persistence = persistence;
        _sagaTables = sagaTables;
        _runtime = runtime;
        _stores = new TenantedStoreCache<SqliteMessageStore>(runtime.Options.RemovedTenants);
    }

    public DatabaseCardinality Cardinality => _persistence.ConnectionStringTenancy?.Cardinality ?? DatabaseCardinality.Single;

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

    public Task RefreshAsync()
    {
        return RefreshAsync(true);
    }

    public Task RefreshLiteAsync()
    {
        return RefreshAsync(false);
    }

    public async ValueTask<IMessageStore> FindAsync(string tenantId)
    {
        // GH-5840: a deregistered tenant is refused, so a stray message cannot rebuild its store. GH-6526: built once
        // per tenant, and never published for a tenant deregistered while it was being built
        return await _stores.FindOrBuildAsync(tenantId, async () =>
        {
            if (_persistence.ConnectionStringTenancy == null)
            {
                throw new InvalidOperationException("No multi-tenancy configured for SQLite");
            }

            var connectionString = await _persistence.ConnectionStringTenancy.FindAsync(tenantId);
            var store = buildTenantStoreForConnectionString(connectionString);

            store.TenantIds.Fill(tenantId);

            if (_runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None)
            {
                await store.Admin.MigrateAsync();
            }

            return store;
        });
    }

    private async Task RefreshAsync(bool withMigration)
    {
        if (_persistence.ConnectionStringTenancy == null)
        {
            return;
        }

        await _persistence.ConnectionStringTenancy.RefreshAsync();

        foreach (var assignment in _persistence.ConnectionStringTenancy.AllActiveByTenant())
        {
            // GH-5840: the tenancy can still list a tenant deregistered from this process, which TryBuildAsync skips.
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

    private SqliteMessageStore buildTenantStoreForConnectionString(string connectionString)
    {
        SqliteConnectionStringPolicy.AssertFileBased(connectionString, "tenant connection string");

        var dataSource = new WolverineSqliteDataSource(connectionString);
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
            SchemaName = _persistence.EnvelopeStorageSchemaName,
            // GH-3943: SQLite has no schemas. The name is folded into the table names as a prefix.
            SchemaNameIsTablePrefix = true
        };

        var store = new SqliteMessageStore(settings, _runtime.Options.Durability, dataSource,
            _runtime.LoggerFactory.CreateLogger<SqliteMessageStore>(), _sagaTables);
        store.Name = store.Describe().DatabaseUri().ToString();
        return store;
    }
}
