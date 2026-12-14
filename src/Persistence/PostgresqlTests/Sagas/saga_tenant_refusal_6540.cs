using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace PostgresqlTests.Sagas;

// GH-6540: the lightweight PostgreSQL saga tables have no tenant column, so a message store that is not multi-tenanted
// refuses a named tenant for queries and counts. A read by id still finds the saga in the one database (GH-6336)
public class saga_tenant_refusal_6540 : SagaTenantRefusalCompliance
{
    protected override bool RefusesTenantReads => false;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.AddSagaType<CountedSaga>();
        opts.AddSagaType<RetainedSaga>();
        opts.AddSagaType<IdleDiagnosticsSaga>();
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "saga_tenant_refusal_pg");
        opts.Services.AddResourceSetupOnStartup();
    }
}
