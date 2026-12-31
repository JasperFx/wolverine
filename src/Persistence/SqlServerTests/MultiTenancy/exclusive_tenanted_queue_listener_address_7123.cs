using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace SqlServerTests.MultiTenancy;

/// <summary>
/// GH-7123 for an exclusive SQL Server queue with a database per tenant. SqlServerTransport.TryResolveListenerAddress
/// left exclusive queues out, a rule copied from PostgreSQL, where an exclusive queue listens through sticky agents of its
/// own per database. SQL Server has none: an exclusive queue listens through the same MultiTenantedQueueListener at the
/// queue's address as any other, so its batched messages were not counted for back pressure.
/// </summary>
public class exclusive_tenanted_queue_listener_address_7123 : MultiTenancyContext
{
    private const string QueueName = "exclusive7123";
    private const string SchemaName = "tq7123x";

    private readonly string[] theTenants = ["red", "blue", "green"];

    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

        opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, SchemaName, SchemaName)
            .AutoProvision();

        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName)
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", tenant1ConnectionString);
                tenants.Register("blue", tenant2ConnectionString);
                tenants.Register("green", tenant3ConnectionString);
            });

        opts.Services.AddResourceSetupOnStartup();

        opts.Discovery.DisableConventionalDiscovery();

        opts.ListenToSqlServerQueue(QueueName).ListenWithStrictOrdering().UseDurableInbox();
    }

    [Fact]
    public async Task batched_members_of_a_database_listener_count_for_the_exclusive_queue_listener()
    {
        var runtime = theHost.GetRuntime();
        var bare = SqlServerQueue.ToUri(QueueName, null);
        var transport = runtime.Options.Transports.OfType<SqlServerTransport>().Single();
        transport.Queues[QueueName].ListenerScope.ShouldBe(ListenerScope.Exclusive);

        runtime.Endpoints.FindListeningAgent(bare).ShouldNotBeNull("the exclusive queue listens at the queue's address");

        var counts = runtime.As<WolverineRuntime>().BatchingPendingCounts;
        foreach (var store in await tenantStoresAsync(runtime))
        {
            var receivedAt = SqlServerQueue.ToUri(QueueName, store.Name);

            // Before: null, so these were counted under an address that QueueCount never asks for
            transport.TryResolveListenerAddress(receivedAt).ShouldBe(bare);
            counts.Increment(receivedAt);
        }

        counts.PendingFor(bare).ShouldBe(theTenants.Length);
    }

    private async Task<IReadOnlyList<IMessageStore>> tenantStoresAsync(IWolverineRuntime runtime)
    {
        var stores = runtime.Stores.Main.As<MultiTenantedMessageStore>();
        var list = new List<IMessageStore>();
        foreach (var tenant in theTenants)
        {
            var store = await stores.Source.FindAsync(tenant);
            store.ShouldNotBeNull();
            list.Add(store!);
        }

        return list;
    }
}
