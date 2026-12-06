using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;

namespace PostgresqlTests;

// GH-6187 / GH-5602
public class scheduled_message_cancellation_compliance : ScheduledMessageCancellationCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "cancel_compliance");
    }
}
