using IntegrationTests;
using Microsoft.Data.SqlClient;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.RDBMS.Sagas;
using Wolverine.SqlServer;

namespace SqlServerTests.Sagas;

// GH-6429: counting a lightweight SQL Server saga type that has no table yet reads zero, creates nothing and logs no
// error (SqlClient reports the missing table as error 208)
public class saga_count_without_storage_6429 : SagaCountWithoutStorageCompliance
{
    private const string Schema = "saga_count_noddl_mssql";
    private static readonly string Table = new SagaTableDefinition(typeof(NeverStartedCountedSaga), null).TableName;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, Schema);
    }

    protected override async Task DropSagaStorageAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"IF OBJECT_ID('[{Schema}].[{Table}]', N'U') IS NOT NULL DROP TABLE [{Schema}].[{Table}]";
        await cmd.ExecuteNonQueryAsync();
    }

    protected override async Task<bool> SagaStorageExistsAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT CASE WHEN OBJECT_ID('[{Schema}].[{Table}]', N'U') IS NULL THEN 0 ELSE 1 END";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
    }
}
