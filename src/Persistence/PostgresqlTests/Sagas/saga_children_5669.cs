using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace PostgresqlTests.Sagas;

// GH-5669: parent and child saga links kept with each saga's state
public class saga_children_5669 : SagaChildrenCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.AddSagaType<LinkedParentSaga>();
        opts.AddSagaType<LinkedChildSaga>();
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "saga_children_pg");
    }
}
