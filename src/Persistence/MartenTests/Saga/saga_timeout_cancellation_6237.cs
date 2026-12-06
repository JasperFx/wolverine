using IntegrationTests;
using JasperFx;
using Marten;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Marten;

namespace MartenTests.Saga;

// GH-6237: a saga kept as a Marten document cancels and reschedules its own timeouts
public class saga_timeout_cancellation_6237 : SagaTimeoutCancellationCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(x =>
        {
            x.Connection(Servers.PostgresConnectionString);
            x.DatabaseSchemaName = "saga_timeout_cancel";
            x.AutoCreateSchemaObjects = AutoCreate.All;
        }).IntegrateWithWolverine(x => x.MessageStorageSchemaName = "saga_timeout_cancel");
    }
}
