using Microsoft.Data.Sqlite;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Sqlite;

namespace SqliteTests.Sagas;

// GH-6429: counting a lightweight SQLite saga type that has no table yet reads zero, creates nothing and logs no error
public class saga_count_without_storage_6429 : SagaCountWithoutStorageCompliance
{
    private SqliteTestDatabase? _database;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlite(_database!.ConnectionString);
    }

    protected override Task DropSagaStorageAsync()
    {
        // A new database file for every test
        _database = Servers.CreateDatabase(nameof(saga_count_without_storage_6429));
        return Task.CompletedTask;
    }

    protected override async Task<bool> SagaStorageExistsAsync()
    {
        await using var conn = new SqliteConnection(_database!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select count(*) from sqlite_master where type = 'table' and name like '%neverstartedcountedsaga%'";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
    }

    protected override ValueTask CleanUpAsync()
    {
        _database?.Dispose();
        return ValueTask.CompletedTask;
    }
}
