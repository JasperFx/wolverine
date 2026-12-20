using IntegrationTests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.EntityFrameworkCore;
using Wolverine.Persistence.Sagas;
using Wolverine.SqlServer;

namespace EfCoreTests.Sagas;

// Maps the linked sagas WITHOUT MapSagaLinks(), so Saga.SagaLinks is not kept
public class UnlinkedSagaDbContext : DbContext
{
    public UnlinkedSagaDbContext(DbContextOptions<UnlinkedSagaDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LinkedParentSaga>(map =>
        {
            map.ToTable("LinkedParentSaga", "saga_links_6740");
            map.HasKey(x => x.Id);
        });

        modelBuilder.Entity<LinkedChildSaga>(map =>
        {
            map.ToTable("LinkedChildSaga", "saga_links_6740");
            map.HasKey(x => x.Id);
        });
    }
}

// GH-6740: a linked saga whose EF Core mapping leaves out SagaLinks stalled silently; it is refused instead
public class saga_links_without_mapping_6740
{
    private static Task<IHost> startAsync()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<LinkedParentSaga>()
                    .IncludeType<LinkedChildSaga>();
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "saga_links_6740");

                opts.Services.AddDbContextWithWolverineIntegration<UnlinkedSagaDbContext>(
                    x => x.UseSqlServer(Servers.SqlServerConnectionString));

                opts.UseEntityFrameworkCoreTransactions();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_parent_saga_without_mapped_links_is_refused()
    {
        using var host = await startAsync();

        var ex = await Should.ThrowAsync<InvalidSagaException>(() =>
            host.MessageBus().InvokeAsync(new StartLinkedParent(Guid.NewGuid().ToString(), ["a"]),
                TestContext.Current.CancellationToken));

        ex.Message.ShouldContain(nameof(LinkedParentSaga));
        ex.Message.ShouldContain(nameof(UnlinkedSagaDbContext));
        ex.Message.ShouldContain("MapSagaLinks()");
    }

    [Fact]
    public async Task a_child_saga_without_mapped_links_is_refused()
    {
        using var host = await startAsync();

        var ex = await Should.ThrowAsync<InvalidSagaException>(() =>
            host.MessageBus().InvokeAsync(new StartLinkedChild(Guid.NewGuid().ToString(), "label"),
                TestContext.Current.CancellationToken));

        ex.Message.ShouldContain(nameof(LinkedChildSaga));
        ex.Message.ShouldContain("MapSagaLinks()");
    }
}
