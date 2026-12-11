using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.EntityFrameworkCore;
using Wolverine.SqlServer;

namespace EfCoreTests.Sagas;

public class NeverStartedSagaDbContext : DbContext
{
    public NeverStartedSagaDbContext(DbContextOptions<NeverStartedSagaDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NeverStartedCountedSaga>(map =>
        {
            map.ToTable("NeverStartedCountedSaga", saga_count_without_storage_6429.Schema);
            map.HasKey(x => x.Id);
        });
    }
}

// GH-6429: EF Core never creates a table on a query, so a mapped saga whose table has not been migrated yet makes the
// count a provider error. It reads as zero open sagas, without an error in the log
public class saga_count_without_storage_6429 : SagaCountWithoutStorageCompliance
{
    public const string Schema = "saga_count_noddl_ef";

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "saga_count_noddl_ef_messages");

        // Deliberately without UseEntityFrameworkCoreWolverineManagedMigrations(): nothing creates the saga's table
        opts.Services.AddDbContextWithWolverineIntegration<NeverStartedSagaDbContext>(
            x => x.UseSqlServer(Servers.SqlServerConnectionString));

        opts.UseEntityFrameworkCoreTransactions();
        opts.Services.AddResourceSetupOnStartup();
    }

    protected override async Task DropSagaStorageAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"IF OBJECT_ID('[{Schema}].[NeverStartedCountedSaga]', N'U') IS NOT NULL DROP TABLE [{Schema}].[NeverStartedCountedSaga]";
        await cmd.ExecuteNonQueryAsync();
    }

    protected override async Task<bool> SagaStorageExistsAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT CASE WHEN OBJECT_ID('[{Schema}].[NeverStartedCountedSaga]', N'U') IS NULL THEN 0 ELSE 1 END";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
    }
}
