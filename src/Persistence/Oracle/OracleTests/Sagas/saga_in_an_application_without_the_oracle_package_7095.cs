using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Oracle;

namespace OracleTests.Sagas;

// GH-7095
[Collection("oracle")]
public class saga_in_an_application_without_the_oracle_package : SagaStorePackageReferenceCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE");
    }
}
