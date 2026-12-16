using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.RDBMS;
using Wolverine.Sqlite;

namespace SqliteTests.Sagas;

// GH-5669: parent and child saga links kept with each saga's state in the lightweight SQLite saga tables
public class saga_children_5669 : SagaChildrenCompliance
{
    private SqliteTestDatabase? _database;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        // The same database for the host that restarts the application
        _database ??= Servers.CreateDatabase(nameof(saga_children_5669));
        opts.AddSagaType<LinkedParentSaga>();
        opts.AddSagaType<LinkedChildSaga>();
        opts.PersistMessagesWithSqlite(_database.ConnectionString);
    }

    protected override ValueTask CleanUpAsync()
    {
        _database?.Dispose();
        return ValueTask.CompletedTask;
    }
}
