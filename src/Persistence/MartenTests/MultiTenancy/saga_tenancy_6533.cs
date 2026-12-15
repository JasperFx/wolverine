using IntegrationTests;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Marten;

namespace MartenTests.MultiTenancy;

// GH-6533 / GH-6539 / GH-6540: Marten with a database per tenant has no default tenant. The retention sweep and the idle
// queries visit each tenant's database, and no tenant at all is refused clearly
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
        var name = Servers.PostgresDatabaseName == "postgres"
            ? $"marten_saga_tenancy_{tenant}"
            : $"{Servers.PostgresDatabaseName}_marten_saga_tenancy_{tenant}";

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        if (!await conn.DatabaseExists(name))
        {
            await new DatabaseSpecification().BuildDatabase(conn, name);
        }

        return new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Database = name }.ConnectionString;
    }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
            {
                m.DisableNpgsqlLogging = true;
                m.DatabaseSchemaName = "saga_tenancy_mt";
                m.MultiTenantedDatabases(tenancy =>
                {
                    tenancy.AddSingleTenantDatabase(_red, Red);
                    tenancy.AddSingleTenantDatabase(_blue, Blue);
                });
            })
            .IntegrateWithWolverine(w =>
            {
                w.MessageStorageSchemaName = "saga_tenancy_mt_wolverine";
                w.MainDatabaseConnectionString = Servers.PostgresConnectionString;
            });

        opts.Services.AddResourceSetupOnStartup();
    }
}

// GH-6579: the same sagas in an ANCILLARY Marten store with a database per tenant, next to a main store with one
// database. The main message store knows nothing of the ancillary store's tenants, so the count sweep counted none of
// them and the retention sweep visited only a default tenant the ancillary store does not have
public class saga_tenancy_ancillary_per_database_6579 : SagaDatabasePerTenantCompliance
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
        var name = Servers.PostgresDatabaseName == "postgres"
            ? $"marten_saga_ancillary_{tenant}"
            : $"{Servers.PostgresDatabaseName}_marten_saga_ancillary_{tenant}";

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        if (!await conn.DatabaseExists(name))
        {
            await new DatabaseSpecification().BuildDatabase(conn, name);
        }

        return new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Database = name }.ConnectionString;
    }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
            {
                m.DisableNpgsqlLogging = true;
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "saga_ancillary_main";
            })
            .IntegrateWithWolverine(w => w.MessageStorageSchemaName = "saga_ancillary_main_wolverine");

        opts.Services.AddMartenStore<ISagaTenancyAncillaryStore>(m =>
            {
                m.DisableNpgsqlLogging = true;
                m.DatabaseSchemaName = "saga_ancillary_mt";
                m.MultiTenantedDatabases(tenancy =>
                {
                    tenancy.AddSingleTenantDatabase(_red, Red);
                    tenancy.AddSingleTenantDatabase(_blue, Blue);
                });
            })
            .IntegrateWithWolverine(w =>
            {
                w.SchemaName = "saga_ancillary_mt_wolverine";
                w.MainConnectionString = Servers.PostgresConnectionString;
            });

        // The compliance sagas live in the ancillary store
        opts.Policies.UseAncillaryStorageFromNamespace(typeof(ISagaTenancyAncillaryStore), typeof(CountedSaga).Namespace!);

        opts.Services.AddResourceSetupOnStartup();
    }
}

public interface ISagaTenancyAncillaryStore : IDocumentStore;

// GH-6534 / GH-6533: conjoined Marten sagas are counted and swept per known tenant, with a default tenant
public class saga_tenancy_conjoined_6534 : SagaConjoinedTenancyCompliance
{
    protected override bool DefaultTenantUsageEnabled => true;

    protected override void ConfigureStorage(WolverineOptions opts)
        => MartenConjoinedSagas.Configure(opts, "saga_tenancy_conjoined", true);
}

// GH-6534 / GH-6533: and without one, as CritterWatch's TeleHealth and MultiStoreHost samples run
public class saga_tenancy_conjoined_without_default_tenant_6534 : SagaConjoinedTenancyCompliance
{
    protected override bool DefaultTenantUsageEnabled => false;

    protected override void ConfigureStorage(WolverineOptions opts)
        => MartenConjoinedSagas.Configure(opts, "saga_tenancy_conjoined_nd", false);
}

internal static class MartenConjoinedSagas
{
    public static void Configure(WolverineOptions opts, string schema, bool defaultTenantUsage)
    {
        opts.Services.AddMarten(m =>
            {
                m.DisableNpgsqlLogging = true;
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = schema;
                m.Policies.AllDocumentsAreMultiTenanted();
                m.Advanced.DefaultTenantUsageEnabled = defaultTenantUsage;
            })
            .IntegrateWithWolverine(w => w.MessageStorageSchemaName = $"{schema}_wolverine");

        opts.Services.AddResourceSetupOnStartup();
    }
}

// GH-6540: a single-tenant Marten store refuses a named tenant for queries, reads and counts
public class saga_tenant_refusal_6540 : SagaTenantRefusalCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
            {
                m.DisableNpgsqlLogging = true;
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "saga_tenant_refusal";
            })
            .IntegrateWithWolverine(w => w.MessageStorageSchemaName = "saga_tenant_refusal_wolverine");

        opts.Services.AddResourceSetupOnStartup();
    }
}
