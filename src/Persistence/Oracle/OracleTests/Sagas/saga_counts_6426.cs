using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Oracle;
using Wolverine.RDBMS;

namespace OracleTests.Sagas;

// GH-6426: open saga counts over the lightweight Oracle saga tables
public class saga_counts_6426 : SagaCountCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.AddSagaType<CountedSaga>();
        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE");
    }
}
