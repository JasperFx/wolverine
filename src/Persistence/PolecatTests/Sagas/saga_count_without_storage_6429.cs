using IntegrationTests;
using JasperFx;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Polecat;

namespace PolecatTests.Sagas;

// GH-6429: counting a Polecat saga that was never stored neither creates its pc_doc table nor logs an error
public abstract class polecat_saga_count_without_storage_6429 : SagaCountWithoutStorageCompliance
{
    private const string Table = "pc_doc_neverstartedcountedsaga";

    protected abstract string Schema { get; }
    protected abstract AutoCreate AutoCreate { get; }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Services.AddPolecat(m =>
        {
            m.ConnectionString = Servers.SqlServerConnectionString;
            m.DatabaseSchemaName = Schema;
            m.AutoCreateSchemaObjects = AutoCreate;
        }).IntegrateWithWolverine();

        opts.Services.AddResourceSetupOnStartup();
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

public class polecat_saga_count_without_storage_create_or_update_6429 : polecat_saga_count_without_storage_6429
{
    protected override string Schema => "saga_count_noddl";
    protected override AutoCreate AutoCreate => AutoCreate.CreateOrUpdate;
}

public class polecat_saga_count_without_storage_none_6429 : polecat_saga_count_without_storage_6429
{
    protected override string Schema => "saga_count_noddl_none";
    protected override AutoCreate AutoCreate => AutoCreate.None;
}
