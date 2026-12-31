using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Oracle;
using Wolverine.Oracle.Transport;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;
using Xunit;

namespace OracleTests.Transport;

/// <summary>
/// GH-7162. An Oracle queue with tenant databases. When its listener drains (it stops, pauses, or an exclusive queue
/// moves to another node), its receiver hands the inbox rows this node owns back to any node, but only at the queue's
/// address. The listener of each database stamps its own "oracle://queue/database" address on its rows, so those stayed
/// owned by a node that is still alive, where no recovery looks.
/// </summary>
[Collection("oracle")]
public class draining_tenanted_queue_hands_back_its_rows_7162 : IAsyncLifetime
{
    private const string CompetingQueue = "competing7162";
    private const string ExclusiveQueue = "exclusive7162";

    // There is one Oracle database to test against, so the tenant shares it under a store name of its own
    private readonly string[] theTenants = ["red"];

    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE")
                    .RegisterStaticTenants(tenants => tenants.Register("red", Servers.OracleConnectionString))
                    .EnableMessageTransport(x => x.AutoProvision());

                opts.Discovery.DisableConventionalDiscovery();

                opts.ListenToOracleQueue(CompetingQueue).UseDurableInbox();
                opts.ListenToOracleQueue(ExclusiveQueue).ListenWithStrictOrdering().UseDurableInbox();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Theory]
    [InlineData(CompetingQueue)]
    [InlineData(ExclusiveQueue)]
    public async Task a_drained_listener_hands_back_its_rows_in_every_database(string queueName)
    {
        var runtime = theHost.GetRuntime();
        var stores = runtime.Stores.Main.As<MultiTenantedMessageStore>();

        var seeded = new List<(IMessageStore Store, Uri ReceivedAt, Guid[] Ids)>();
        foreach (var store in await databasesAsync(stores))
        {
            var receivedAt = OracleQueue.ToUri(queueName, store.Name);
            seeded.Add((store, receivedAt, await seedOwnedByThisNodeAsync(store, runtime, receivedAt)));
        }

        // The rows at the queue's own address, which were always handed back
        var bare = OracleQueue.ToUri(queueName, null);
        seeded.Add((stores.Main, bare, await seedOwnedByThisNodeAsync(stores.Main, runtime, bare)));

        // Owned by this node, which no recovery touches while it is alive
        foreach (var (store, receivedAt, ids) in seeded)
        {
            (await handedBackAsync(store, receivedAt, ids)).ShouldBe(0);
        }

        var agent = runtime.Endpoints.FindListeningAgent(bare).ShouldNotBeNull();
        await agent.StopAndDrainAsync();

        foreach (var (store, receivedAt, ids) in seeded)
        {
            var handedBack = await pollAsync(10.Seconds(),
                async () => await handedBackAsync(store, receivedAt, ids) == ids.Length);
            handedBack.ShouldBeTrue($"The rows at {receivedAt} in {store.Name} are still owned by this node");
        }
    }

    // The main database and every tenant database, each of which the queue listens to through a listener of its own
    private async Task<IReadOnlyList<IMessageStore>> databasesAsync(MultiTenantedMessageStore stores)
    {
        var list = new List<IMessageStore> { stores.Main };
        foreach (var tenant in theTenants)
        {
            list.Add((await stores.Source.FindAsync(tenant)).ShouldNotBeNull());
        }

        return list;
    }

    // How many of the seeded rows are owned by any node. Counted by id: rows an earlier run left behind can be there too
    private static async Task<int> handedBackAsync(IMessageStore store, Uri receivedAt, Guid[] ids)
    {
        var unowned = await store.LoadPageOfGloballyOwnedIncomingAsync(receivedAt, 1000);
        return unowned.Count(x => ids.Contains(x.Id));
    }

    private static async Task<Guid[]> seedOwnedByThisNodeAsync(IMessageStore store, IWolverineRuntime runtime, Uri receivedAt)
    {
        var serializer = runtime.Options.DefaultSerializer;

        var envelopes = Enumerable.Range(0, 3).Select(i =>
        {
            var id = Guid.NewGuid();
            var envelope = new Envelope(new OrphanedExclusiveOracleMessage7159(id))
            {
                Id = id,
                Destination = receivedAt,
                Status = EnvelopeStatus.Incoming,
                OwnerId = runtime.DurabilitySettings.AssignedNodeNumber,
                ContentType = serializer.ContentType,
                MessageType = typeof(OrphanedExclusiveOracleMessage7159).ToMessageTypeName(),
                SentAt = DateTimeOffset.UtcNow
            };

            envelope.Data = serializer.Write(envelope);

            return envelope;
        }).ToArray();

        await store.Inbox.StoreIncomingAsync(envelopes);

        return envelopes.Select(x => x.Id).ToArray();
    }

    private static async Task<bool> pollAsync(TimeSpan timeout, Func<Task<bool>> condition)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (await condition()) return true;
            await Task.Delay(100.Milliseconds());
        }

        return await condition();
    }
}
