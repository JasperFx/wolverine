using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Sqlite;

namespace SqliteTests;

// GH-6187 / GH-5602
[Collection("sqlite")]
public class scheduled_message_cancellation_compliance : ScheduledMessageCancellationCompliance
{
    private readonly SqliteTestDatabase _database =
        Servers.CreateDatabase(nameof(scheduled_message_cancellation_compliance));

    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlite(_database.ConnectionString);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _database.Dispose();
    }
}

// GH-6200
[Collection("sqlite")]
public class outbox_scheduled_message_cancellation_compliance : OutboxScheduledMessageCancellationCompliance
{
    private readonly SqliteTestDatabase _database =
        Servers.CreateDatabase(nameof(outbox_scheduled_message_cancellation_compliance));

    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlite(_database.ConnectionString);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _database.Dispose();
    }
}
