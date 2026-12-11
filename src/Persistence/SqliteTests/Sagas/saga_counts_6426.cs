using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.RDBMS;
using Wolverine.Sqlite;

namespace SqliteTests.Sagas;

// GH-6426: open saga counts over the lightweight SQLite saga tables
public class saga_counts_6426 : SagaCountCompliance
{
    private SqliteTestDatabase? _database;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        _database = Servers.CreateDatabase(nameof(saga_counts_6426));
        opts.AddSagaType<CountedSaga>();
        opts.PersistMessagesWithSqlite(_database.ConnectionString);
    }

    protected override ValueTask CleanUpAsync()
    {
        _database?.Dispose();
        return ValueTask.CompletedTask;
    }
}
