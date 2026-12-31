using IntegrationTests;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.MySql;
using Wolverine.MySql.Transport;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace MySqlTests.MultiTenancy;

/// <summary>
/// GH-7123. With a database per tenant, the queue's listening agent sits at "mysql://queue" and each database's listener
/// stamps "mysql://queue/database" onto what it receives. Batched messages were counted under the second address, and
/// back pressure reads the first, so it counted none of them.
/// </summary>
[Collection("mysql")]
public class tenant_database_listener_address_7123 : MySqlMultiTenancyContext
{
    private const string SchemaName = "listener_address_7123";
    private const string QueueName = "tenantaddress7123";

    private readonly string[] theTenants = ["red", "blue", "green"];

    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, SchemaName)
            .EnableMessageTransport(x => x.AutoProvision())
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", tenant1ConnectionString);
                tenants.Register("blue", tenant2ConnectionString);
                tenants.Register("green", tenant3ConnectionString);
            });

        opts.ListenToMySqlQueue(QueueName);

        opts.Services.AddResourceSetupOnStartup();
    }

    [Fact]
    public async Task a_database_listener_resolves_to_the_queue_listener()
    {
        var runtime = theHost.GetRuntime();
        var transport = runtime.Options.Transports.OfType<MySqlTransport>().Single();
        var bare = MySqlQueue.ToUri(QueueName, null);
        var counts = runtime.As<WolverineRuntime>().BatchingPendingCounts;

        var stores = runtime.Stores.Main.As<MultiTenantedMessageStore>();
        foreach (var tenant in theTenants)
        {
            var store = await stores.Source.FindAsync(tenant);
            var receivedAt = MySqlQueue.ToUri(QueueName, store.Name);

            transport.TryResolveListenerAddress(receivedAt).ShouldBe(bare);
            counts.Increment(receivedAt);
        }

        transport.TryResolveListenerAddress(bare).ShouldBeNull();
        counts.PendingFor(bare).ShouldBe(theTenants.Length);
    }
}
