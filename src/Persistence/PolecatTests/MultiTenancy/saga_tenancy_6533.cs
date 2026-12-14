using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Polecat;

namespace PolecatTests.MultiTenancy;

// GH-6533 / GH-6539 / GH-6540: Polecat with a database per tenant has no default tenant. The retention sweep and the
// idle queries visit each tenant's database, and no tenant at all is refused clearly
public class saga_tenancy_per_database_6533 : SagaDatabasePerTenantCompliance
{
    private string _red = null!;
    private string _blue = null!;

    protected override async Task CreateDatabasesAsync()
    {
        _red = await createAsync(Red);
        _blue = await createAsync(Blue);
    }

    private static async Task<string> createAsync(string tenant)
    {
        var catalog = Servers.SqlServerDatabaseName;
        var name = string.Equals(catalog, "master", StringComparison.OrdinalIgnoreCase)
            ? $"polecat_saga_tenancy_{tenant}"
            : $"{catalog}_polecat_saga_tenancy_{tenant}";

        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();

        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT DB_ID(@name)";
            check.Parameters.AddWithValue("@name", name);
            var exists = await check.ExecuteScalarAsync();
            if (exists is null || exists == DBNull.Value)
            {
                await using var create = conn.CreateCommand();
                create.CommandText = $"CREATE DATABASE [{name}]";
                await create.ExecuteNonQueryAsync();
            }
        }

        return new SqlConnectionStringBuilder(Servers.SqlServerConnectionString) { InitialCatalog = name }
            .ConnectionString;
    }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "saga_tenancy_mt";
                m.MultiTenantedDatabases(tenancy =>
                {
                    tenancy.AddTenant(Red, _red);
                    tenancy.AddTenant(Blue, _blue);
                });
            })
            .IntegrateWithWolverine(w =>
            {
                w.MessageStorageSchemaName = "saga_tenancy_mt_wolverine";
                w.MainDatabaseConnectionString = Servers.SqlServerConnectionString;
            });

        opts.Services.AddResourceSetupOnStartup();
    }
}

// GH-6534 / GH-6533: conjoined Polecat sagas are counted and swept per known tenant, with a default tenant
public class saga_tenancy_conjoined_6534 : SagaConjoinedTenancyCompliance
{
    protected override bool DefaultTenantUsageEnabled => true;

    protected override void ConfigureStorage(WolverineOptions opts)
        => PolecatConjoinedSagas.Configure(opts, "saga_tenancy_conjoined", true);
}

// GH-6534 / GH-6533: and without one
public class saga_tenancy_conjoined_without_default_tenant_6534 : SagaConjoinedTenancyCompliance
{
    protected override bool DefaultTenantUsageEnabled => false;

    protected override void ConfigureStorage(WolverineOptions opts)
        => PolecatConjoinedSagas.Configure(opts, "saga_tenancy_conjoined_nd", false);
}

internal static class PolecatConjoinedSagas
{
    public static void Configure(WolverineOptions opts, string schema, bool defaultTenantUsage)
    {
        opts.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = schema;

                // Conjoined documents without conjoined events: the per-type decision Polecat keeps to itself
                m.Policies.AllDocumentsAreMultiTenanted();
                m.DefaultTenantUsageEnabled = defaultTenantUsage;
            })
            .IntegrateWithWolverine(w => w.MessageStorageSchemaName = $"{schema}_wolverine");

        opts.Services.AddResourceSetupOnStartup();
    }
}

// GH-6540: a single-tenant Polecat store refuses a named tenant for queries, reads and counts
public class saga_tenant_refusal_6540 : SagaTenantRefusalCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "saga_tenant_refusal";
            })
            .IntegrateWithWolverine(w => w.MessageStorageSchemaName = "saga_tenant_refusal_wolverine");

        opts.Services.AddResourceSetupOnStartup();
    }
}
