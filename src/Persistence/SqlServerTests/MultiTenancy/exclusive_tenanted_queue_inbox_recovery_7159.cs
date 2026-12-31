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
/// GH-7159. An exclusive SQL Server queue with a database per tenant. The durability agent leaves a single node
/// listener's inbox rows to the listener's own recovery loop, and that loop only looked for rows at the queue's address,
/// while the listener of each database stamps its own "sqlserver://queue/database" address on the rows it receives. Rows
/// a node left behind in any database were never recovered.
/// </summary>
public class exclusive_tenanted_queue_inbox_recovery_7159 : MultiTenancyContext
{
    private const string QueueName = "exclusive7159";
    private const string SchemaName = "tq7159x";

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

        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType<OrphanedSqlServerQueueMessageHandler>();

        opts.ListenToSqlServerQueue(QueueName).ListenWithStrictOrdering().UseDurableInbox();
    }

    [Fact]
    public async Task orphaned_envelopes_in_a_tenant_database_are_recovered_by_the_exclusive_listener()
    {
        using var tracking = OrphanedSqlServerQueueMessages.Track();

        var runtime = theHost.GetRuntime();

        var expected = new List<Guid>();
        foreach (var store in await tenantStoresAsync(runtime))
        {
            var receivedAt = SqlServerQueue.ToUri(QueueName, store.Name);
            expected.AddRange(await seedAsync(store, runtime, receivedAt, 3));
        }

        var succeeded = await waitForAsync(() => expected.All(tracking.Contains), 60.Seconds());

        succeeded.ShouldBeTrue(
            $"Expected all {expected.Count} orphaned envelopes across {theTenants.Length} tenant databases to be " +
            $"recovered for the exclusive queue, but only saw {tracking.Count}");
    }

    [Fact]
    public async Task orphaned_envelopes_in_the_main_database_are_recovered_by_the_exclusive_listener()
    {
        using var tracking = OrphanedSqlServerQueueMessages.Track();

        var runtime = theHost.GetRuntime();
        var main = runtime.Stores.Main.As<MultiTenantedMessageStore>().Main;

        // The main database has a listener of its own underneath the queue's, and it stamps its own address too. Rows at
        // the queue's address are recovered as they always were
        var expected = new List<Guid>();
        expected.AddRange(await seedAsync(main, runtime, SqlServerQueue.ToUri(QueueName, main.Name), 3));
        expected.AddRange(await seedAsync(main, runtime, SqlServerQueue.ToUri(QueueName, null), 3));

        var succeeded = await waitForAsync(() => expected.All(tracking.Contains), 60.Seconds());

        succeeded.ShouldBeTrue(
            $"Expected all {expected.Count} orphaned envelopes in the main database to be recovered for the " +
            $"exclusive queue, but only saw {tracking.Count}");
    }

    [Fact]
    public async Task the_durability_agent_leaves_the_per_database_addresses_to_the_exclusive_listener()
    {
        var runtime = theHost.GetRuntime();

        foreach (var store in await tenantStoresAsync(runtime))
        {
            runtime.Endpoints.ListenerOwnsItsInboxRecovery(SqlServerQueue.ToUri(QueueName, store.Name))
                .ShouldBeTrue();
        }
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

    private static async Task<Guid[]> seedAsync(IMessageStore store, IWolverineRuntime runtime, Uri receivedAt,
        int count)
    {
        var serializer = runtime.Options.DefaultSerializer;

        var envelopes = Enumerable.Range(0, count).Select(i =>
        {
            var id = Guid.NewGuid();
            var envelope = new Envelope(new OrphanedSqlServerQueueMessage(id, i))
            {
                Id = id,
                Destination = receivedAt,
                Status = EnvelopeStatus.Incoming,
                OwnerId = TransportConstants.AnyNode,
                ContentType = serializer.ContentType,
                MessageType = typeof(OrphanedSqlServerQueueMessage).ToMessageTypeName(),
                SentAt = DateTimeOffset.UtcNow
            };

            envelope.Data = serializer.Write(envelope);

            return envelope;
        }).ToArray();

        await store.Inbox.StoreIncomingAsync(envelopes);

        return envelopes.Select(x => x.Id).ToArray();
    }

    private static async Task<bool> waitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (condition()) return true;
            await Task.Delay(100.Milliseconds());
        }

        return condition();
    }
}
