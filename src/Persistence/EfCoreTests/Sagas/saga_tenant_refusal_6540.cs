using IntegrationTests;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.EntityFrameworkCore;
using Wolverine.SqlServer;

namespace EfCoreTests.Sagas;

public class TenancySagaDbContext : DbContext
{
    public TenancySagaDbContext(DbContextOptions<TenancySagaDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CountedSaga>(map =>
        {
            map.ToTable("CountedSaga", "saga_tenancy_ef");
            map.HasKey(x => x.Id);
        });

        modelBuilder.Entity<RetainedSaga>(map =>
        {
            map.ToTable("RetainedSaga", "saga_tenancy_ef");
            map.HasKey(x => x.Id);
            map.Property(x => x.Touches);
        });

        modelBuilder.Entity<IdleDiagnosticsSaga>(map =>
        {
            map.ToTable("IdleDiagnosticsSaga", "saga_tenancy_ef");
            map.HasKey(x => x.Id);
            map.Property(x => x.Name);
            map.Property(x => x.Touches);
        });
    }
}

// GH-6540: a DbContext that is not multi-tenanted refuses a named tenant for queries and counts. A read by id still finds
// the saga in the one database (GH-6336)
public class saga_tenant_refusal_6540 : SagaTenantRefusalCompliance
{
    protected override bool RefusesTenantReads => false;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "saga_tenancy_ef_messages");
        opts.Services.AddDbContextWithWolverineIntegration<TenancySagaDbContext>(
            x => x.UseSqlServer(Servers.SqlServerConnectionString));
        opts.UseEntityFrameworkCoreTransactions();
        opts.UseEntityFrameworkCoreWolverineManagedMigrations();
        opts.Services.AddResourceSetupOnStartup();
    }
}
