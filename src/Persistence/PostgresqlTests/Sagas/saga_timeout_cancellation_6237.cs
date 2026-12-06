using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace PostgresqlTests.Sagas;

// GH-6237: a saga in the lightweight PostgreSQL saga tables cancels and reschedules its own timeouts
public class saga_timeout_cancellation_6237 : SagaTimeoutCancellationCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.AddSagaType<Trial>();
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "saga_timeout_cancel_pg");
    }
}
