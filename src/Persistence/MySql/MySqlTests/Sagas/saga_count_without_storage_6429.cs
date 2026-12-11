using IntegrationTests;
using MySqlConnector;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.MySql;
using Wolverine.RDBMS.Sagas;

namespace MySqlTests.Sagas;

// GH-6429: counting a lightweight MySQL saga type that has no table yet reads zero, creates nothing and logs no error
public class saga_count_without_storage_6429 : SagaCountWithoutStorageCompliance
{
    private const string Schema = "saga_count_noddl_mysql";
    private static readonly string Table = new SagaTableDefinition(typeof(NeverStartedCountedSaga), null).TableName;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, Schema);
    }

    protected override async Task DropSagaStorageAsync()
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"drop table if exists `{Schema}`.`{Table}`";
        try
        {
            await cmd.ExecuteNonQueryAsync();
        }
        catch (MySqlException)
        {
            // The schema itself does not exist yet
        }
    }

    protected override async Task<bool> SagaStorageExistsAsync()
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "select count(*) from information_schema.tables where table_schema = @schema and table_name = @table";
        cmd.Parameters.AddWithValue("@schema", Schema);
        cmd.Parameters.AddWithValue("@table", Table);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
    }
}
