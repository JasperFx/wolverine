using IntegrationTests;
using JasperFx;
using Marten;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Marten;

namespace MartenTests.Saga;

// GH-6424: the capabilities and the saga storage describe a saga kept by Marten the same way
public class saga_descriptors_6424 : SagaDescriptorCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(x =>
        {
            x.Connection(Servers.PostgresConnectionString);
            x.DatabaseSchemaName = "saga_descriptors";
            x.AutoCreateSchemaObjects = AutoCreate.All;
        }).IntegrateWithWolverine(w => w.MessageStorageSchemaName = "saga_descriptors_wolverine");
    }
}
