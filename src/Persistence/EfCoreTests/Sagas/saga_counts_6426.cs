using IntegrationTests;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.EntityFrameworkCore;
using Wolverine.SqlServer;

namespace EfCoreTests.Sagas;

public class CountedSagaDbContext : DbContext
{
    public CountedSagaDbContext(DbContextOptions<CountedSagaDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CountedSaga>(map =>
        {
            map.ToTable("CountedSaga", "saga_counts");
            map.HasKey(x => x.Id);
        });
    }
}

// GH-6426: open saga counts over an EF Core mapped saga
public class saga_counts_6426 : SagaCountCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "saga_counts_ef");

        opts.Services.AddDbContextWithWolverineIntegration<CountedSagaDbContext>(
            x => x.UseSqlServer(Servers.SqlServerConnectionString));

        opts.UseEntityFrameworkCoreTransactions();
        opts.UseEntityFrameworkCoreWolverineManagedMigrations();
        opts.Services.AddResourceSetupOnStartup();
    }
}
