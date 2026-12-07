using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.MySql;

namespace MySqlTests;

// GH-6215. The outbox recovery's claim took a row whatever its owner, so two nodes recovering the same destination at
// once could both send it
[Collection("mysql")]
public class outbox_recovery_ownership_6215 : OutboxRecoveryOwnershipCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, "outbox_recovery_6215");
    }
}
