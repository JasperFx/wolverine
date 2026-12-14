using IntegrationTests;
using JasperFx.Core;
using JasperFx.Documents;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Marten;
using Wolverine.Tracking;

namespace MartenTests.MultiTenancy;

// GH-6514: QuerySagasAsync honours DocumentQueryOptions.TenantId on a document store, reading the tenant's sagas with a
// session for that tenant, as ReadSagaAsync (GH-6336) and CountSagasAsync (GH-6426) already do. Marten with a database
// per tenant has no default tenant, so without a tenant there was no way to list or query its sagas at all
public class saga_queries_by_tenant : IAsyncLifetime
{
    private const string Red = "red";
    private const string Blue = "blue";
    private static readonly string SagaTypeName = typeof(CountedSaga).FullName!;

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var red = await createAsync(Red);
        var blue = await createAsync(Blue);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<CountedSaga>();

                opts.Services.AddMarten(m =>
                    {
                        m.DatabaseSchemaName = "saga_queries_by_tenant";
                        m.MultiTenantedDatabases(tenancy =>
                        {
                            tenancy.AddSingleTenantDatabase(red, Red);
                            tenancy.AddSingleTenantDatabase(blue, Blue);
                        });
                    })
                    .IntegrateWithWolverine(w =>
                    {
                        w.MessageStorageSchemaName = "saga_queries_by_tenant_wolverine";
                        w.MainDatabaseConnectionString = Servers.PostgresConnectionString;
                    });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private static async Task<string> createAsync(string tenant)
    {
        var name = Servers.PostgresDatabaseName == "postgres"
            ? $"marten_saga_queries_{tenant}"
            : $"{Servers.PostgresDatabaseName}_marten_saga_queries_{tenant}";

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        if (!await conn.DatabaseExists(name))
        {
            await new DatabaseSpecification().BuildDatabase(conn, name);
        }

        return new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Database = name }.ConnectionString;
    }

    [Fact]
    public async Task a_tenants_sagas_are_queried_in_that_tenants_own_database()
    {
        var run = Guid.NewGuid().ToString("N");
        await SagaQueriesByTenant.StartAsync(_host, Red, $"{run}-r1");
        await SagaQueriesByTenant.StartAsync(_host, Blue, $"{run}-b1");
        await SagaQueriesByTenant.StartAsync(_host, Blue, $"{run}-b2");

        var red = await SagaQueriesByTenant.QueryAsync(_host, Red, run);
        red.TotalCount.ShouldBe(1);
        red.Instances.Select(x => x.Identity).ShouldBe([$"{run}-r1"]);

        var blue = await SagaQueriesByTenant.QueryAsync(_host, Blue, run);
        blue.TotalCount.ShouldBe(2);
        blue.Instances.Select(x => x.Identity).ShouldBe([$"{run}-b1", $"{run}-b2"]);
    }

    [Fact]
    public async Task all_tenants_at_once_is_still_refused()
    {
        await Should.ThrowAsync<DocumentCriteriaNotSupportedException>(() =>
            _host.GetRuntime().SagaStorage.QuerySagasAsync(SagaTypeName,
                new DocumentQueryOptions(1, 10) { AllTenants = true }, TestContext.Current.CancellationToken));
    }
}

// GH-6514: the conjoined half of DocumentQueryOptions.TenantId: every tenant's sagas in one database, told apart by
// Marten's tenant column. A query without a tenant still reads the default tenant's sagas, as it did before
public class saga_queries_by_tenant_conjoined : IAsyncLifetime
{
    private const string Red = "red";
    private const string Blue = "blue";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<CountedSaga>();

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "saga_queries_conjoined";
                        m.Policies.AllDocumentsAreMultiTenanted();
                    })
                    .IntegrateWithWolverine(w => w.MessageStorageSchemaName = "saga_queries_conjoined_wolverine");

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_tenants_sagas_are_told_apart_from_the_other_tenants_in_one_database()
    {
        var run = Guid.NewGuid().ToString("N");
        await SagaQueriesByTenant.StartAsync(_host, Red, $"{run}-r1");
        await SagaQueriesByTenant.StartAsync(_host, Blue, $"{run}-b1");
        await SagaQueriesByTenant.StartAsync(_host, Blue, $"{run}-b2");

        var red = await SagaQueriesByTenant.QueryAsync(_host, Red, run);
        red.TotalCount.ShouldBe(1);
        red.Instances.Select(x => x.Identity).ShouldBe([$"{run}-r1"]);

        var blue = await SagaQueriesByTenant.QueryAsync(_host, Blue, run);
        blue.Instances.Select(x => x.Identity).ShouldBe([$"{run}-b1", $"{run}-b2"]);

        // No tenant is the default tenant, which has none of these
        var none = await SagaQueriesByTenant.QueryAsync(_host, null, run);
        none.TotalCount.ShouldBe(0);
    }
}

internal static class SagaQueriesByTenant
{
    private static readonly string SagaTypeName = typeof(CountedSaga).FullName!;

    public static Task StartAsync(IHost host, string tenantId, string id)
        => host.TrackActivity().ExecuteAndWaitAsync(c => c.InvokeForTenantAsync(tenantId, new StartCountedSaga(id)));

    // Only this run's sagas: the databases outlive a test run
    public static Task<Wolverine.Persistence.Sagas.SagaQueryResult> QueryAsync(IHost host, string? tenantId,
        string run)
        => host.GetRuntime().SagaStorage.QuerySagasAsync(SagaTypeName,
            new DocumentQueryOptions(1, 10) { TenantId = tenantId, Where = "Id.StartsWith(@0)", Arguments = [run] },
            TestContext.Current.CancellationToken);
}
