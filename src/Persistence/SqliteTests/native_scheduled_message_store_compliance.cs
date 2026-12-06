using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Sqlite;

namespace SqliteTests;

[Collection("sqlite")]
public class native_scheduled_message_store_compliance : NativeScheduledMessageStoreCompliance, IAsyncLifetime
{
    private readonly SqliteTestDatabase _database =
        Servers.CreateDatabase(nameof(native_scheduled_message_store_compliance));

    protected override void configurePersistence(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlite(_database.ConnectionString);
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await base.DisposeAsync();
        _database.Dispose();
    }
}
