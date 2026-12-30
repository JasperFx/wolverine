using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.SqlServer;

namespace SqlServerTests.Sagas;

// GH-7095
[Collection("sqlserver")]
public class saga_in_an_application_without_the_sqlserver_package : SagaStorePackageReferenceCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "saga_package_7095");
    }
}
