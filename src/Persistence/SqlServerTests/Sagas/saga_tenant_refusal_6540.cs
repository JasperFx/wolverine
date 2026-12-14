using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.RDBMS;
using Wolverine.SqlServer;

namespace SqlServerTests.Sagas;

// GH-6540: the lightweight SQL Server saga tables have no tenant column, so a message store that is not multi-tenanted
// refuses a named tenant for queries and counts. A read by id still finds the saga in the one database (GH-6336)
public class saga_tenant_refusal_6540 : SagaTenantRefusalCompliance
{
    protected override bool RefusesTenantReads => false;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.AddSagaType<CountedSaga>();
        opts.AddSagaType<RetainedSaga>();
        opts.AddSagaType<IdleDiagnosticsSaga>();
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "saga_tenant_refusal_ss");
        opts.Services.AddResourceSetupOnStartup();
    }
}
