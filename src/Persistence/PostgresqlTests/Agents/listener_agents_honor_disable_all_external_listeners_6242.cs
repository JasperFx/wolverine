using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using PostgresqlTests.MultiTenancy;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;

namespace PostgresqlTests.Agents;

/// <summary>
/// GH-6242. <see cref="WolverineOptions.DisableAllExternalListeners" /> only stopped the listeners a host starts
/// with. The listeners the cluster starts as agents, exclusive and leader-pinned ones among them, went through
/// another path, so a node with the flag set started them whenever it was given them: by the leader, by itself while it
/// led, or by Solo, which starts every agent on its one node. The node now refuses them.
/// </summary>
public class listener_agents_honor_disable_all_external_listeners_6242 : IAsyncLifetime
{
    private const string Schema = "no_listener_agents_6242";
    private const string StrictQueue = "strict6242";
    private const string LeaderQueue = "leader6242";

    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(Schema);
        await conn.DropSchemaAsync(Schema + "_queues");
        await conn.CloseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private static void configure(WolverineOptions opts)
    {
        opts.ServiceName = "NoListenerAgents6242";
        opts.Durability.HealthCheckPollingTime = 1.Seconds();
        opts.Durability.CheckAssignmentPeriod = 1.Seconds();
        opts.Durability.FirstHealthCheckExecution = 250.Milliseconds();

        opts.DisableAllExternalListeners = true;

        opts.Discovery.DisableConventionalDiscovery();
    }

    /// <summary>
    ///     What the node ran over a few assignment periods, which is when a leader, or Solo, starts what it has not
    ///     started yet
    /// </summary>
    private static async Task<(HashSet<Uri> Agents, HashSet<string> Listeners)> observeAsync(IHost host)
    {
        var runtime = host.GetRuntime();

        var agents = new HashSet<Uri>();
        var listeners = new HashSet<string>();

        var deadline = DateTimeOffset.UtcNow.Add(5.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            agents.UnionWith(host.RunningAgents());
            listeners.UnionWith(runtime.Endpoints.ActiveListeners().Select(x => x.Endpoint.EndpointName));

            await Task.Delay(250, TestContext.Current.CancellationToken);
        }

        return (agents, listeners);
    }

    [Fact]
    public async Task a_balanced_leader_does_not_start_listener_agents_on_itself()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                configure(opts);
                opts.Durability.Mode = DurabilityMode.Balanced;

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema,
                    transportSchema: Schema + "_queues").AutoProvision();

                opts.ListenToPostgresqlQueue(StrictQueue).ListenWithStrictOrdering();
                opts.ListenToPostgresqlQueue(LeaderQueue).ListenOnlyAtLeader();
            }).StartAsync(TestContext.Current.CancellationToken);

        (await _host.WaitUntilAssumesLeadershipAsync(30.Seconds())).ShouldBeTrue();

        var (agents, listeners) = await observeAsync(_host);

        agents.Where(x => x.Scheme is ExclusiveListenerFamily.SchemeName or LeaderPinnedListenerFamily.SchemeName)
            .ShouldBeEmpty();
        listeners.ShouldNotContain(StrictQueue);
        listeners.ShouldNotContain(LeaderQueue);

        // The node still runs the agents that are not listeners
        agents.ShouldContain(x => x.Scheme == PersistenceConstants.AgentScheme);
    }

    [Fact]
    public async Task a_solo_node_does_not_start_sticky_queue_listener_agents()
    {
        // Solo starts every agent on its one node. Of the listener families, only the transport's sticky per-tenant
        // queue listeners are registered in Solo, so a tenant database puts one behind an exclusive queue
        const string tenantDatabase = "w6242_tenanta";
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            if (!await conn.DatabaseExists(tenantDatabase, ct: TestContext.Current.CancellationToken))
            {
                await new DatabaseSpecification().BuildDatabase(conn, tenantDatabase, TestContext.Current.CancellationToken);
            }

            await conn.CloseAsync();
        }

        var tenants = new RecordingTenantSource(new Dictionary<string, string>
        {
            ["tenanta"] = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
                { Database = tenantDatabase }.ConnectionString
        });

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                configure(opts);
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                    .EnableMessageTransport(transport => transport.TransportSchemaName(Schema + "_queues"))
                    .RegisterTenants(tenants);

                opts.Services.AddResourceSetupOnStartup();

                opts.ListenToPostgresqlQueue(StrictQueue).ExclusiveNodeWithParallelism(1);
            }).StartAsync(TestContext.Current.CancellationToken);

        var (agents, listeners) = await observeAsync(_host);

        agents.Where(x => x.Scheme == StickyPostgresqlQueueListenerAgentFamily.StickyListenerSchema).ShouldBeEmpty();
        listeners.ShouldNotContain(StrictQueue);

        agents.ShouldContain(x => x.Scheme == PersistenceConstants.AgentScheme);
    }
}
