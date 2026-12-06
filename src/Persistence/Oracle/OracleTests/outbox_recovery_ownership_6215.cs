using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Oracle;

namespace OracleTests;

// GH-6215. The outbox recovery's claim took a row whatever its owner, so two nodes recovering the same destination at
// once could both send it
[Collection("oracle")]
public class outbox_recovery_ownership_6215 : OutboxRecoveryOwnershipCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE");
    }
}
