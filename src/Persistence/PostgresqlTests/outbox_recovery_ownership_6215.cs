using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Postgresql;

namespace PostgresqlTests;

// GH-6215. The outbox recovery's claim took a row whatever its owner, so two nodes recovering the same destination at
// once could both send it
public class outbox_recovery_ownership_6215 : OutboxRecoveryOwnershipCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "outbox_recovery_6215");
    }
}
