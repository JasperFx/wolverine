using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Postgresql;

namespace PostgresqlTests.Sagas;

// GH-7095
[Collection("Postgresql")]
public class saga_in_an_application_without_the_postgresql_package : SagaStorePackageReferenceCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "saga_package_7095");
    }
}
