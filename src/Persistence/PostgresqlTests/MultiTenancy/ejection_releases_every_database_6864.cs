using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Xunit;

namespace PostgresqlTests.MultiTenancy;

/// <summary>
/// GH-6864. When the leader ejects a dead node, its inbox and outbox rows are released at ejection in every message
/// database: the main database, the tenant database of the multi-tenanted main store and the ancillary store. There are
/// The orphan sweep is slowed down past the end of the test, so it cannot do it instead.
/// </summary>
public class ejection_releases_every_database_6864 : PostgresqlContext, IAsyncLifetime
{
    private const string TenantDatabase = "w6864_tenant";
    private readonly string theSuffix = Guid.NewGuid().ToString("N")[..8];
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();

        if (!await conn.DatabaseExists(TenantDatabase))
        {
            await new DatabaseSpecification().BuildDatabase(conn, TenantDatabase);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task a_dead_nodes_rows_are_released_in_the_tenant_and_ancillary_databases_at_ejection()
    {
        var tenantConnectionString = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
        {
            Database = TenantDatabase
        }.ConnectionString;

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                EjectedNodeReleaseScenario.ConfigureFastEjection(opts);

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, $"eject6864_{theSuffix}")
                    .RegisterStaticTenants(tenants => tenants.Register("red", tenantConnectionString));

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, $"eject6864_anc_{theSuffix}",
                    role: MessageStoreRole.Ancillary);

                opts.Services.AddResourceSetupOnStartup();
                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync(TestContext.Current.CancellationToken);

        // main database, tenant database, ancillary store
        await EjectedNodeReleaseScenario.AssertEveryDatabaseIsReleasedAtEjectionAsync(_host, 3);
    }
}
