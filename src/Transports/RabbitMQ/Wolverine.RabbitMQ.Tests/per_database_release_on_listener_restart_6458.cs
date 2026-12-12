using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-6458. A rebuilt durable receiver hands back the inbox rows this node owns at its address before it claims
/// anything (GH-6431). With a database per tenant, that release retried until every database answered, so one tenant
/// database being down kept the listener stopped for every tenant. Now each database is released on its own and the
/// listener starts. The release for the database that was down is deferred until this node's first inbox write to it.
/// It is not retried in the background, because a release that ran after a new row was written would hand that row to
/// another node while it was being handled.
/// </summary>
public class per_database_release_on_listener_restart_6458 : IAsyncLifetime
{
    private readonly string theSuffix = Guid.NewGuid().ToString("N")[..8];
    private readonly MixedTenantTracker theTracker = new();

    private IHost _host = null!;
    private string _queueName = null!;
    private WolverineRuntime _runtime = null!;

    private string MainSchema => $"mt6458_{theSuffix}";
    private string TenantDatabase => $"w6458_red_{theSuffix}";

    private static string ConnectionStringFor(string database)
    {
        return new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
        {
            Database = database
        }.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        _queueName = RabbitTesting.NextQueueName();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            if (!await conn.DatabaseExists(TenantDatabase))
            {
                await new DatabaseSpecification().BuildDatabase(conn, TenantDatabase);
            }
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // Nothing but the listener may move the stranded row: no recovery of released rows
                opts.Durability.DurabilityAgentEnabled = false;

                opts.ApplicationAssembly = typeof(per_database_release_on_listener_restart_6458).Assembly;
                opts.Services.AddSingleton(theTracker);

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, MainSchema)
                    .RegisterStaticTenants(tenants => tenants.Register("red", ConnectionStringFor(TenantDatabase)));

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup().DisableDeadLetterQueueing();
                opts.PublishAllMessages().ToRabbitQueue(_queueName);
                opts.ListenToRabbitQueue(_queueName).UseDurableInbox();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<MixedTenantMessageHandler>();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        _runtime = _host.GetRuntime();
    }

    public async ValueTask DisposeAsync()
    {
        await setTenantDatabaseAcceptsConnectionsAsync(true);

        await _host.StopAsync();
        _host.Dispose();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {TenantDatabase} WITH (FORCE)", conn);
        await drop.ExecuteNonQueryAsync();
    }

    // Unlike dropping it, refusing connections keeps the stranded row for the assertions afterwards
    private async Task setTenantDatabaseAcceptsConnectionsAsync(bool accepts)
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await using var alter = new NpgsqlCommand(
                $"ALTER DATABASE {TenantDatabase} WITH ALLOW_CONNECTIONS {(accepts ? "true" : "false")}", conn);
            await alter.ExecuteNonQueryAsync();

            if (!accepts)
            {
                await using var terminate = new NpgsqlCommand(
                    $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{TenantDatabase}'", conn);
                await terminate.ExecuteNonQueryAsync();
            }
        }

        NpgsqlConnection.ClearAllPools();
    }

    private Uri QueueUri => new($"rabbitmq://queue/{_queueName}");

    private IListeningAgent theListeningAgent => _runtime.Endpoints.FindListeningAgent(QueueUri)!;

    private async Task<int> ownerOfAsync(IMessageStore tenantStore, Guid id)
    {
        var incoming = await tenantStore.Admin.AllIncomingAsync();
        return incoming.Single(x => x.Id == id).OwnerId;
    }

    [Fact]
    public async Task the_downed_tenant_database_is_released_before_the_first_write_to_it_once_it_is_back()
    {
        var tenantStore = await _runtime.Stores.MultiTenanted.Single().GetDatabaseAsync("red");
        var nodeNumber = _runtime.DurabilitySettings.AssignedNodeNumber;

        await theListeningAgent.StopAndDrainAsync();

        // A row this node still owns at the listener's address in the tenant database, as one the drain could not
        // hand back would be
        var stranded = ObjectMother.Envelope();
        stranded.OwnerId = nodeNumber;
        stranded.Destination = QueueUri;
        stranded.TenantId = "red";
        await tenantStore.Inbox.StoreIncomingAsync(stranded);

        await setTenantDatabaseAcceptsConnectionsAsync(false);

        // Before GH-6458 this never returned while the tenant database was down
        await theListeningAgent.StartAsync().AsTask().WaitAsync(60.Seconds(), TestContext.Current.CancellationToken);
        theListeningAgent.Status.ShouldBe(ListeningStatus.Accepting);

        _runtime.Stores.DeferredReleases.PendingFor(tenantStore).ShouldBe([QueueUri.ToString()]);

        // Every other tenant is served meanwhile
        var mainId = Guid.NewGuid();
        await _host.MessageBus().PublishAsync(new MixedTenantMessage(mainId));
        (await theTracker.WaitFor(mainId, 30.Seconds())).ShouldBeTrue();

        await setTenantDatabaseAcceptsConnectionsAsync(true);

        // Back, but nothing has been written there yet: the release has not run in the background
        (await ownerOfAsync(tenantStore, stranded.Id)).ShouldBe(nodeNumber);
        _runtime.Stores.DeferredReleases.PendingFor(tenantStore).ShouldNotBeEmpty();

        // The first write to the tenant database runs the deferred release first
        var redId = Guid.NewGuid();
        await _host.MessageBus().PublishAsync(new MixedTenantMessage(redId), new DeliveryOptions { TenantId = "red" });
        (await theTracker.WaitFor(redId, 60.Seconds())).ShouldBeTrue();

        (await ownerOfAsync(tenantStore, stranded.Id)).ShouldBe(TransportConstants.AnyNode);
        _runtime.Stores.DeferredReleases.PendingFor(tenantStore).ShouldBeEmpty();
        _runtime.Stores.DeferredReleases.HasPending.ShouldBeFalse();
    }
}
