using IntegrationTests;
using JasperFx;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Marten;

namespace MartenTests.Saga;

// GH-6429: counting a Marten saga that was never stored neither creates its mt_doc table nor logs an error
public abstract class marten_saga_count_without_storage_6429 : SagaCountWithoutStorageCompliance
{
    private const string Table = "mt_doc_neverstartedcountedsaga";

    protected abstract string Schema { get; }
    protected abstract AutoCreate AutoCreate { get; }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = Schema;
            m.AutoCreateSchemaObjects = AutoCreate;
        }).IntegrateWithWolverine();
        opts.Services.AddResourceSetupOnStartup();
    }

    protected override async Task DropSagaStorageAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"drop table if exists {Schema}.{Table} cascade";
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

public class marten_saga_count_without_storage_create_or_update_6429 : marten_saga_count_without_storage_6429
{
    protected override string Schema => "saga_count_noddl";
    protected override AutoCreate AutoCreate => AutoCreate.CreateOrUpdate;
}

public class marten_saga_count_without_storage_none_6429 : marten_saga_count_without_storage_6429
{
    protected override string Schema => "saga_count_noddl_none";
    protected override AutoCreate AutoCreate => AutoCreate.None;
}
