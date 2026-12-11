using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.MySql;
using Wolverine.RDBMS;

namespace MySqlTests.Sagas;

// GH-6426: open saga counts over the lightweight MySQL saga tables
public class saga_counts_6426 : SagaCountCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.AddSagaType<CountedSaga>();
        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, "saga_counts_mysql");
    }
}
