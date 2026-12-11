using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Polecat;

namespace PolecatTests.Sagas;

// GH-6424: the capabilities and the saga storage describe a saga kept by Polecat the same way
public class saga_descriptors_6424 : SagaDescriptorCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddPolecat(m =>
        {
            m.ConnectionString = Servers.SqlServerConnectionString;
            m.DatabaseSchemaName = "saga_descriptors";
        }).IntegrateWithWolverine(w => w.MessageStorageSchemaName = "saga_descriptors_wolverine");

        opts.Services.AddResourceSetupOnStartup();
    }
}
