using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace PostgresqlTests.MultiTenancy;

// GH-6540: under database-per-tenant message storage, QuerySagasAsync reads a tenant's sagas from the tenant's own
// lightweight saga tables, as the reads, completions, counts and idle queries already did
public class saga_queries_per_tenant_6540 : SagaQueriesPerTenantCompliance
{
    private string _red = null!;
    private string _blue = null!;

    protected override async Task CreateDatabasesAsync()
    {
        _red = await HistoryTenantDatabases.CreateAsync(Red);
        _blue = await HistoryTenantDatabases.CreateAsync(Blue);
    }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.AddSagaType<CountedSaga>();
        opts.AddSagaType<RetainedSaga>();
        opts.AddSagaType<IdleDiagnosticsSaga>();

        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "saga_queries_mt")
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register(Red, _red);
                tenants.Register(Blue, _blue);
            });

        opts.Services.AddResourceSetupOnStartup();
    }
}
