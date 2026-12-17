using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Polecat;

namespace PolecatTests.Sagas;

// GH-6731: event-sourced parent and child sagas, with their links as Wolverine's own events in each saga's stream
public class event_sourced_saga_children_6731 : EventSourcedSagaChildrenCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "es_saga_children";
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();

        opts.Services.AddResourceSetupOnStartup();
    }
}
