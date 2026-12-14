using System.Data.Common;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using SharedPersistenceModels.Items;
using Shouldly;
using Wolverine;
using Wolverine.EntityFrameworkCore.Internals;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;

namespace EfCoreTests.MultiTenancy;

/// <summary>
/// GH-6529. The EF Core tenanted DbContext builders cache each tenant's connection string or data source, and never
/// let go of it when the tenant was deregistered (GH-5840). The removed tenant kept getting DbContexts over its old
/// database, and a tenant readmitted with another database kept the old one.
/// </summary>
public class tenanted_db_context_builders_forget_a_removed_tenant_6529
{
    private const string TenantId = "removed6529";

    private readonly WolverineOptions theOptions = new();
    private readonly ITenantedMessageSource theSource = Substitute.For<ITenantedMessageSource>();
    private readonly MultiTenantedMessageStore theStore;

    public tenanted_db_context_builders_forget_a_removed_tenant_6529()
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.LoggerFactory.Returns(NullLoggerFactory.Instance);
        runtime.Options.Returns(theOptions);

        theStore = new MultiTenantedMessageStore(Substitute.For<IMessageStore>(), runtime, theSource);
    }

    private void tenantDatabaseIs(string connectionString, DbDataSource? dataSource = null)
    {
        var database = Substitute.For<IMessageDatabase>();
        database.Settings.Returns(new DatabaseSettings { ConnectionString = connectionString, DataSource = dataSource });
        theSource.FindAsync(TenantId).Returns(new ValueTask<IMessageStore>(database));
    }

    private void deregister()
    {
        // What WolverineRuntime.DeregisterTenantAsync does to the store
        theOptions.RemovedTenants.Add(TenantId);
        theStore.EvictTenant(TenantId, []);
    }

    [Fact]
    public async Task by_connection_string()
    {
        string? used = null;
        var builder = new TenantedDbContextBuilderByConnectionString<ItemsDbContext>(Substitute.For<IServiceProvider>(),
            theStore, (_, connectionString, _) => used = connectionString.Value, []);

        tenantDatabaseIs("Host=first6529");
        await builder.BuildAsync(TenantId, CancellationToken.None);
        used.ShouldBe("Host=first6529");

        deregister();

        // The source refuses it too, so only the builder's own cache could hand out the old database
        theSource.FindAsync(TenantId)
            .Returns(ValueTask.FromException<IMessageStore>(new RemovedTenantException(TenantId)));
        await Should.ThrowAsync<RemovedTenantException>(async () =>
            await builder.BuildAsync(TenantId, CancellationToken.None));

        // Readmitted, with another database
        theOptions.RemovedTenants.Readmit(TenantId);
        tenantDatabaseIs("Host=second6529");

        await builder.BuildAsync(TenantId, CancellationToken.None);
        used.ShouldBe("Host=second6529");
    }

    [Fact]
    public async Task by_db_data_source()
    {
        DbDataSource? used = null;
        var builder = new TenantedDbContextBuilderByDbDataSource<ItemsDbContext>(Substitute.For<IServiceProvider>(),
            theStore, (_, dataSource, _) => used = dataSource, []);

        await using var first = NpgsqlDataSource.Create("Host=first6529");
        tenantDatabaseIs("Host=first6529", first);
        await builder.BuildAsync(TenantId, CancellationToken.None);
        used.ShouldBeSameAs(first);

        deregister();

        theSource.FindAsync(TenantId)
            .Returns(ValueTask.FromException<IMessageStore>(new RemovedTenantException(TenantId)));
        await Should.ThrowAsync<RemovedTenantException>(async () =>
            await builder.BuildAsync(TenantId, CancellationToken.None));

        theOptions.RemovedTenants.Readmit(TenantId);
        await using var second = NpgsqlDataSource.Create("Host=second6529");
        tenantDatabaseIs("Host=second6529", second);

        await builder.BuildAsync(TenantId, CancellationToken.None);
        used.ShouldBeSameAs(second);
    }
}
