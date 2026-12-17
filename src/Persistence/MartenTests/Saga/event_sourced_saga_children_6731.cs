using IntegrationTests;
using JasperFx;
using Marten;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Marten;

namespace MartenTests.Saga;

// GH-6731: event-sourced parent and child sagas, with their links as Wolverine's own events in each saga's stream
public class event_sourced_saga_children_6731 : EventSourcedSagaChildrenCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(x =>
        {
            x.Connection(Servers.PostgresConnectionString);
            x.DatabaseSchemaName = "es_saga_children";
            x.AutoCreateSchemaObjects = AutoCreate.All;
            x.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine();
    }
}
