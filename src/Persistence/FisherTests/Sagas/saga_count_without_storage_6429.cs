using Fisher;
using JasperFx;
using Microsoft.Data.Sqlite;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Fisher;

namespace FisherTests.Sagas;

// GH-6429: counting a Fisher saga that was never stored neither creates its fi_doc table in the SQLite file nor logs an
// error
public abstract class fisher_saga_count_without_storage_6429 : SagaCountWithoutStorageCompliance
{
    private FisherTestDatabase? _database;

    protected abstract AutoCreate AutoCreate { get; }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Services.AddFisher(m =>
            {
                m.Connection(_database!.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate;
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();
    }

    protected override Task DropSagaStorageAsync()
    {
        // A new database file for every test
        _database = Servers.CreateDatabase("saga_count_noddl");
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

public class fisher_saga_count_without_storage_create_or_update_6429 : fisher_saga_count_without_storage_6429
{
    protected override AutoCreate AutoCreate => AutoCreate.CreateOrUpdate;
}

public class fisher_saga_count_without_storage_none_6429 : fisher_saga_count_without_storage_6429
{
    protected override AutoCreate AutoCreate => AutoCreate.None;
}
