using IntegrationTests;
using Marten;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Marten;

namespace MartenTests;

// GH-5671. Marten's message store is the PostgreSQL one, reached through IntegrateWithWolverine()
public class unknown_stored_message_types_on_marten : UnknownStoredMessageTypesCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "unknown_types_marten_5671";
        }).IntegrateWithWolverine();
    }
}
