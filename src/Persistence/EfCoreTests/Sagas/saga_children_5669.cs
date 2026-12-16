using IntegrationTests;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.EntityFrameworkCore;
using Wolverine.SqlServer;

namespace EfCoreTests.Sagas;

#region sample_mapping_saga_links_with_ef_core
public class LinkedSagaDbContext : DbContext
{
    public LinkedSagaDbContext(DbContextOptions<LinkedSagaDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LinkedParentSaga>(map =>
        {
            map.ToTable("LinkedParentSaga", "saga_children");
            map.HasKey(x => x.Id);

            // The children this parent is waiting for
            map.MapSagaLinks();
        });

        modelBuilder.Entity<LinkedChildSaga>(map =>
        {
            map.ToTable("LinkedChildSaga", "saga_children");
            map.HasKey(x => x.Id);

            // The parent this child reports to
            map.MapSagaLinks();
        });
    }
}
#endregion

// GH-5669: parent and child saga links kept with each saga's state as EF Core mapped entities
public class saga_children_5669 : SagaChildrenCompliance
{
    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "saga_children_ef");

        opts.Services.AddDbContextWithWolverineIntegration<LinkedSagaDbContext>(
            x => x.UseSqlServer(Servers.SqlServerConnectionString));

        opts.UseEntityFrameworkCoreTransactions();
        opts.UseEntityFrameworkCoreWolverineManagedMigrations();
        opts.Services.AddResourceSetupOnStartup();
    }
}
