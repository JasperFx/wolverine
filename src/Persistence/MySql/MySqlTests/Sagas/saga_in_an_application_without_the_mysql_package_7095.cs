using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.MySql;

namespace MySqlTests.Sagas;

// GH-7095
[Collection("mysql")]
public class saga_in_an_application_without_the_mysql_package : SagaStorePackageReferenceCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, "saga_package_7095");
    }
}
