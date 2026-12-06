using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.MySql;

namespace MySqlTests;

// GH-6187 / GH-5602
[Collection("mysql")]
public class scheduled_message_cancellation_compliance : ScheduledMessageCancellationCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, "cancel_compliance");
    }
}

// GH-6200
[Collection("mysql")]
public class outbox_scheduled_message_cancellation_compliance : OutboxScheduledMessageCancellationCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, "outbox_cancel_6200");
    }
}
