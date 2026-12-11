using IntegrationTests;
using Npgsql;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS.Sagas;

namespace PostgresqlTests.Sagas;

// GH-6429: a lightweight saga table only exists once a saga is stored (or AddSagaType() is called). Counting a saga
// type without one reads zero, creates nothing and logs no error
public class saga_count_without_storage_6429 : SagaCountWithoutStorageCompliance
{
    private const string Schema = "saga_count_noddl_pg";
    private static readonly string Table = new SagaTableDefinition(typeof(NeverStartedCountedSaga), null).TableName;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
    }

    protected override async Task DropSagaStorageAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"drop table if exists {Schema}.{Table}";
        await cmd.ExecuteNonQueryAsync();
    }

    protected override async Task<bool> SagaStorageExistsAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "select count(*) from information_schema.tables where table_schema = @schema and table_name = @table";
        cmd.Parameters.AddWithValue("schema", Schema);
        cmd.Parameters.AddWithValue("table", Table);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
    }
}
