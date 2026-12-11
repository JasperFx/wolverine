using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Microsoft.Data.SqlClient;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.SqlServer;
using Wolverine.RDBMS;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Xunit;

namespace SqlServerTests.MultiTenancy;

/// <summary>
/// GH-6441. Who polls each relational store for due scheduled messages, per node, in every durability mode:
/// <list type="bullet">
///     <item>the main store and an ancillary store: the node-wide fan-out, on every node, from boot (GH-3376 kept them
///     there so scheduled messages do not wait on leader election)</item>
///     <item>a tenant database: its durability agent, which the cluster assigns to exactly one node (GH-3376)</item>
///     <item>with <c>DurabilityAgentEnabled = false</c> there are no durability agents, so the fan-out polls the
///     tenant databases too</item>
/// </list>
/// Never two pollers for one store on one node.
/// </summary>
public class one_scheduled_job_poller_per_store_6441 : IAsyncLifetime
{
    private readonly List<IHost> _hosts = [];
    private readonly string theSuffix = Guid.NewGuid().ToString("N")[..8];

    private string MainSchema => $"poll6441_{theSuffix}";
    private string AncillarySchema => $"poll6441_anc_{theSuffix}";
    private static string TenantDatabase => LaneDatabases.Name("w6441");

    public async ValueTask InitializeAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"IF DB_ID('{TenantDatabase}') IS NULL CREATE DATABASE [{TenantDatabase}]";
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
    }

    private async Task<IHost> startNodeAsync(DurabilityMode mode, bool durabilityAgents = true)
    {
        var tenantConnectionString = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
        {
            InitialCatalog = TenantDatabase
        }.ConnectionString;

        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = mode;
                opts.Durability.DurabilityAgentEnabled = durabilityAgents;

                // Fast assignment, so a Balanced cluster settles inside the test. These tests count pollers, they do
                // not time scheduled messages (the PostgreSQL scheduled_messages_across_durability_modes keeps default timings)
                opts.Durability.FirstHealthCheckExecution = 500.Milliseconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();

                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, MainSchema)
                    .RegisterStaticTenants(tenants => tenants.Register("red", tenantConnectionString));

                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, AncillarySchema,
                    role: MessageStoreRole.Ancillary);

                opts.Services.AddResourceSetupOnStartup();
                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private static async Task<(IMessageDatabase Main, IMessageDatabase Ancillary, IMessageDatabase Tenant)> storesOf(
        IHost host)
    {
        var stores = await ScheduledJobPollers.StoresAsync(host);
        return (stores.Single(x => x.Role == MessageStoreRole.Main),
            stores.Single(x => x.Role == MessageStoreRole.Ancillary),
            stores.Single(x => x.Role == MessageStoreRole.Tenant));
    }

    // Waits until every tenant database has a poller somewhere in the cluster, then a few more assignment cycles so a
    // second poller would have had time to appear
    private async Task settleAsync(IMessageStore tenant)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline &&
               _hosts.Sum(h => ScheduledJobPollers.CountByStore(h).For(tenant)) == 0)
        {
            await Task.Delay(250);
        }

        await Task.Delay(4.Seconds());
    }

    [Theory]
    [InlineData(DurabilityMode.Solo)]
    [InlineData(DurabilityMode.Balanced)]
    public async Task each_store_has_exactly_one_poller(DurabilityMode mode)
    {
        var host = await startNodeAsync(mode);
        var (main, ancillary, tenant) = await storesOf(host);

        await settleAsync(tenant);

        var counts = ScheduledJobPollers.CountByStore(host);
        counts.For(main).ShouldBe(1, $"main store pollers in {mode} mode");
        counts.For(ancillary).ShouldBe(1, $"ancillary store pollers in {mode} mode");
        counts.For(tenant).ShouldBe(1, $"tenant database pollers in {mode} mode");
        counts.Values.ShouldAllBe(x => x == 1);
    }

    [Fact]
    public async Task without_durability_agents_the_fan_out_polls_every_store_once()
    {
        var host = await startNodeAsync(DurabilityMode.Solo, durabilityAgents: false);
        var (main, ancillary, tenant) = await storesOf(host);

        await settleAsync(tenant);

        var counts = ScheduledJobPollers.CountByStore(host);
        counts.For(main).ShouldBe(1);
        counts.For(ancillary).ShouldBe(1);
        counts.For(tenant).ShouldBe(1);
    }

    [Fact]
    public async Task on_two_balanced_nodes_main_and_ancillary_poll_on_each_node_and_a_tenant_on_one()
    {
        var first = await startNodeAsync(DurabilityMode.Balanced);
        var second = await startNodeAsync(DurabilityMode.Balanced);
        var (main, ancillary, tenant) = await storesOf(first);

        await settleAsync(tenant);

        foreach (var node in _hosts)
        {
            var counts = ScheduledJobPollers.CountByStore(node);
            counts.For(main).ShouldBe(1, "the main store is polled on every node, the leader or not");
            counts.For(ancillary).ShouldBe(1, "an ancillary store is polled on every node, the leader or not");
            counts.For(tenant).ShouldBeLessThanOrEqualTo(1);
        }

        _hosts.Sum(h => ScheduledJobPollers.CountByStore(h).For(tenant))
            .ShouldBe(1, "a tenant database is polled by the one node its durability agent is assigned to");
    }

    /// <summary>
    /// The agent family a message database still implements (MessageDatabase.Agents.cs) is not registered, but it used to
    /// build an agent that always polled. It now follows the same rule as everything else
    /// </summary>
    [Fact]
    public async Task the_legacy_message_database_agent_family_follows_the_same_rule()
    {
        var host = await startNodeAsync(DurabilityMode.Solo);
        var (main, ancillary, tenant) = await storesOf(host);

        foreach (var (store, polls) in new[] { (main, false), (ancillary, false), (tenant, true) })
        {
            var agent = (DurabilityAgent)await ((IAgentFamily)store)
                .BuildAgentAsync(new Uri("wolverinedb://default"), host.GetRuntime());

            agent.AutoStartScheduledJobPolling.ShouldBe(polls, $"{store.Role} store");
        }
    }
}
