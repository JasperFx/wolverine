using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Oracle;

namespace OracleTests;

// GH-6187 / GH-5602
[Collection("oracle")]
public class scheduled_message_cancellation_compliance : ScheduledMessageCancellationCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE");
    }
}

// GH-6200
[Collection("oracle")]
public class outbox_scheduled_message_cancellation_compliance : OutboxScheduledMessageCancellationCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE");
    }
}
