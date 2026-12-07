using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.SqlServer;

namespace SqlServerTests.Persistence;

// GH-6215. The outbox recovery's claim (uspDiscardAndReassignOutgoing) took a row whatever its owner, so two nodes
// recovering the same destination at once could both send it
public class outbox_recovery_ownership_6215 : OutboxRecoveryOwnershipCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "outbox_recovery_6215");
    }
}
