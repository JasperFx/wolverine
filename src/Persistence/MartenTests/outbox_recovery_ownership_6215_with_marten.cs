using IntegrationTests;
using Marten;
using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Marten;

namespace MartenTests;

// GH-6215. Marten's message store is the PostgreSQL one, built through Marten's integration
public class outbox_recovery_ownership_6215_with_marten : OutboxRecoveryOwnershipCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "outbox_recovery_6215_marten";
            })
            .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "outbox_recovery_6215_marten");
    }
}
