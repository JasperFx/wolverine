using IntegrationTests;
using JasperFx.Core;
using JasperFx.MultiTenancy;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.Tracking;

namespace PostgresqlTests.MultiTenancy;

/// <summary>
/// GH-6526. PostgresqlTenantedMessageStore resolved a tenant's message store read-then-write with no lock, so
/// concurrent first lookups of one tenant each built (and migrated) a store of their own, handed different callers
/// different stores, kept only the last one, and never disposed the others or their data sources. A refresh raced the
/// same way. Now one store is built per tenant, and every caller gets it.
/// </summary>
public class tenant_store_resolution_races_6526 : PostgresqlContext, IAsyncLifetime
{
    private const int Callers = 8;
    private static readonly string[] theTenants = ["red6526", "green6526", "blue6526"];

    private readonly string theSchema = $"mt6526_{Guid.NewGuid().ToString("N")[..8]}";
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // Nothing but these tests resolves or refreshes the tenants
                opts.Durability.TenantCheckPeriod = 1.Hours();
                opts.Durability.DurabilityAgentEnabled = false;

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, theSchema)
                    .UseMasterTableTenancy(_ => { });

                opts.Services.AddResourceSetupOnStartup();
                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync();

        // Known to the tenancy, but no message store is built for them until something asks
        var tenants = theHost.Services.GetServices<IDynamicTenantSource<string>>().OfType<MasterTenantSource>().Single();
        foreach (var tenantId in theTenants)
        {
            await tenants.AddTenantAsync(tenantId, Servers.PostgresConnectionString);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = $"drop schema if exists {theSchema} cascade";
        await command.ExecuteNonQueryAsync();
    }

    private ITenantedMessageSource theSource =>
        theHost.GetRuntime().Storage.ShouldBeOfType<MultiTenantedMessageStore>().Source;

    [Fact]
    public async Task concurrent_first_resolutions_build_one_store_per_tenant()
    {
        theSource.AllActiveByTenant().ShouldBeEmpty();

        var resolved = new IMessageStore[theTenants.Length, Callers];
        using var barrier = new Barrier(theTenants.Length * Callers);

        var callers = new List<Task>();
        for (var t = 0; t < theTenants.Length; t++)
        {
            for (var c = 0; c < Callers; c++)
            {
                var tenant = t;
                var caller = c;
                callers.Add(Task.Factory.StartNew(() =>
                {
                    barrier.SignalAndWait();
                    resolved[tenant, caller] = theSource.FindAsync(theTenants[tenant]).AsTask().GetAwaiter().GetResult();
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }
        }

        await Task.WhenAll(callers);

        var active = theSource.AllActiveByTenant();
        active.Count.ShouldBe(theTenants.Length);

        for (var t = 0; t < theTenants.Length; t++)
        {
            var cached = active.Single(x => x.TenantId == theTenants[t]).Value;
            for (var c = 0; c < Callers; c++)
            {
                resolved[t, c].ShouldBeSameAs(cached, $"caller {c} of tenant {theTenants[t]} got a store nothing tracks");
            }
        }
    }

    [Fact]
    public async Task a_refresh_racing_first_resolutions_builds_one_store_per_tenant()
    {
        using var barrier = new Barrier(Callers + 1);

        var callers = Enumerable.Range(0, Callers).Select(i => Task.Factory.StartNew(() =>
        {
            barrier.SignalAndWait();
            return theSource.FindAsync(theTenants[i % theTenants.Length]).AsTask().GetAwaiter().GetResult();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToList();

        var refresh = Task.Factory.StartNew(() =>
        {
            barrier.SignalAndWait();
            theSource.RefreshAsync().GetAwaiter().GetResult();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var stores = await Task.WhenAll(callers);
        await refresh;

        var active = theSource.AllActiveByTenant();
        active.Count.ShouldBe(theTenants.Length);

        for (var i = 0; i < Callers; i++)
        {
            stores[i].ShouldBeSameAs(active.Single(x => x.TenantId == theTenants[i % theTenants.Length]).Value);
        }
    }
}
