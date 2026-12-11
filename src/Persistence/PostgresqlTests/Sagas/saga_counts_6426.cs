using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace PostgresqlTests.Sagas;

// GH-6426: open saga counts over the lightweight PostgreSQL saga tables
public class saga_counts_6426 : SagaCountCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.AddSagaType<CountedSaga>();
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "saga_counts_pg");
    }
}
