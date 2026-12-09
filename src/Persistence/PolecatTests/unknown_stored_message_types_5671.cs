using IntegrationTests;
using Polecat;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Polecat;

namespace PolecatTests;

// GH-5671. Polecat's message store is the SQL Server one, reached through IntegrateWithWolverine()
public class unknown_stored_message_types_on_polecat : UnknownStoredMessageTypesCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddPolecat(m =>
        {
            m.ConnectionString = Servers.SqlServerConnectionString;
            m.DatabaseSchemaName = "unknown_types_polecat_5671";
        }).IntegrateWithWolverine();
    }
}
