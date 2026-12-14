using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.RDBMS;
using Wolverine.SqlServer;

namespace SqlServerTests.MultiTenancy;

// GH-6540: under database-per-tenant message storage, QuerySagasAsync reads a tenant's sagas from the tenant's own
// lightweight saga tables
public class saga_queries_per_tenant_6540 : SagaQueriesPerTenantCompliance
{
    private string _red = null!;
    private string _blue = null!;

    protected override async Task CreateDatabasesAsync()
    {
        _red = await createAsync(LaneDatabases.Name("saga_queries_red"));
        _blue = await createAsync(LaneDatabases.Name("saga_queries_blue"));
    }

    private static async Task<string> createAsync(string databaseName)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using (var cmd = conn.CreateCommand("SELECT DB_ID(@databaseName)"))
        {
            cmd.Parameters.AddWithValue("@databaseName", databaseName);
            var result = await cmd.ExecuteScalarAsync();
            if (result == null || result == DBNull.Value)
            {
                await conn.CreateCommand($"CREATE DATABASE [{databaseName}]").ExecuteNonQueryAsync();
            }
        }

        return new SqlConnectionStringBuilder(Servers.SqlServerConnectionString) { InitialCatalog = databaseName }
            .ConnectionString;
    }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.AddSagaType<CountedSaga>();
        opts.AddSagaType<RetainedSaga>();
        opts.AddSagaType<IdleDiagnosticsSaga>();

        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "saga_queries_mt")
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register(Red, _red);
                tenants.Register(Blue, _blue);
            });

        opts.Services.AddResourceSetupOnStartup();
    }
}
