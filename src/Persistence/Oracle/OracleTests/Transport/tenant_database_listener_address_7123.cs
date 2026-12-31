using IntegrationTests;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Oracle;
using Wolverine.Oracle.Transport;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace OracleTests.Transport;

/// <summary>
/// GH-7123. With a database per tenant, the queue's listening agent sits at "oracle://queue" and each database's listener
/// stamps "oracle://queue/database" onto what it receives. Batched messages were counted under the second address, and
/// back pressure reads the first, so it counted none of them.
/// </summary>
[Collection("oracle")]
public class tenant_database_listener_address_7123 : IAsyncLifetime
{
    private const string QueueName = "tenantaddress7123";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // There is one Oracle database to test against, so the tenant shares it
                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE")
                    .RegisterStaticTenants(tenants => tenants.Register("red", Servers.OracleConnectionString))
                    .EnableMessageTransport(x => x.AutoProvision());

                opts.ListenToOracleQueue(QueueName);

                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_database_listener_resolves_to_the_queue_listener()
    {
        var runtime = _host.GetRuntime();
        var transport = runtime.Options.Transports.OfType<OracleTransport>().Single();
        var bare = OracleQueue.ToUri(transport.SanitizeIdentifier(QueueName), null);

        var store = await runtime.Stores.Main.As<MultiTenantedMessageStore>().Source.FindAsync("red");
        var receivedAt = OracleQueue.ToUri(transport.SanitizeIdentifier(QueueName), store.Name);

        transport.TryResolveListenerAddress(receivedAt).ShouldBe(bare);
        transport.TryResolveListenerAddress(bare).ShouldBeNull();

        var counts = runtime.As<WolverineRuntime>().BatchingPendingCounts;
        counts.Increment(receivedAt);
        counts.PendingFor(runtime.Endpoints.FindListeningAgent(bare).ShouldNotBeNull().Endpoint.Uri).ShouldBe(1);
    }
}
