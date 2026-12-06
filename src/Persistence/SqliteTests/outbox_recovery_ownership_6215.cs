using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Sqlite;

namespace SqliteTests;

// GH-6215. The outbox recovery's claim took a row whatever its owner, so two nodes recovering the same destination at
// once could both send it
[Collection("sqlite")]
public class outbox_recovery_ownership_6215 : OutboxRecoveryOwnershipCompliance
{
    private readonly SqliteTestDatabase _database = Servers.CreateDatabase(nameof(outbox_recovery_ownership_6215));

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
