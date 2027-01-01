using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace PostgresqlTests.MultiTenancy;

/// <summary>
/// GH-7163. On PostgreSQL an exclusive queue with a database per tenant listens through sticky agents, one per database,
/// and the listener of each database stamps "postgresql://queue/database" on the inbox rows it receives. The durability
/// agent did not see that address as a single node listener's, so it recovered orphaned rows there itself, and on a node
/// that does not run that database's agent the lookup fell back to the durable local queue: the message ran off the
/// exclusive node.
/// </summary>
public class exclusive_tenanted_queue_inbox_recovery_7163 : PostgresqlContext, IAsyncLifetime
{
    private const string QueueName = "exclusive7163";

    private readonly string theSuffix = Guid.NewGuid().ToString("N")[..8];
    private readonly string[] theTenants = ["red", "blue"];

    private IHost _host = null!;

    private string MainSchema => $"ex7163_{theSuffix}";
    private string TenantDatabase(string tenant) => $"w7163_{tenant}_{theSuffix}";

    private static string ConnectionStringFor(string database)
    {
        return new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
        {
            Database = database
        }.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();

            foreach (var tenant in theTenants)
            {
                var databaseName = TenantDatabase(tenant);
                if (!await conn.DatabaseExists(databaseName))
                {
                    await new DatabaseSpecification().BuildDatabase(conn, databaseName);
                }
            }

            await conn.CloseAsync();
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.PersistMessagesWithPostgresql(ConnectionStringFor("postgres"), MainSchema)
                    .EnableMessageTransport(transport => transport.TransportSchemaName(MainSchema))
                    .RegisterStaticTenants(tenants =>
                    {
                        foreach (var tenant in theTenants)
                        {
                            tenants.Register(tenant, ConnectionStringFor(TenantDatabase(tenant)));
                        }
                    });

                opts.Services.AddResourceSetupOnStartup();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<ExclusiveTenantedQueueMessageHandler>();

                // Exclusive, so the queue listens through the sticky per-database agents
                opts.ListenToPostgresqlQueue(QueueName).ListenWithStrictOrdering();
            }).StartAsync();

        // One agent per tenant database, plus the main database's
        var started = await _host.WaitUntilAssignmentsChangeTo(w =>
        {
            w.AgentScheme = StickyPostgresqlQueueListenerAgentFamily.StickyListenerSchema;
            w.ExpectRunningAgents(_host, theTenants.Length + 1);
        }, 30.Seconds());

        started.ShouldBeTrue("The sticky listener agents never started");
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_durability_agent_leaves_the_per_database_addresses_to_the_exclusive_listener()
    {
        var runtime = _host.GetRuntime();

        foreach (var store in await tenantStoresAsync(runtime))
        {
            runtime.Endpoints.ListenerOwnsItsInboxRecovery(PostgresqlQueue.ToUri(QueueName, store.Name))
                .ShouldBeTrue();
        }
    }

    [Fact]
    public async Task orphaned_rows_at_a_per_database_address_are_recovered_by_that_databases_listener()
    {
        var tracking = ExclusiveTenantedQueueMessages.Track();

        var runtime = _host.GetRuntime();

        var expected = new Dictionary<Guid, Uri>();
        foreach (var store in await tenantStoresAsync(runtime))
        {
            var receivedAt = PostgresqlQueue.ToUri(QueueName, store.Name);
            foreach (var id in await seedAsync(store, runtime, receivedAt, 3))
            {
                expected[id] = receivedAt;
            }
        }

        var succeeded = await waitForAsync(() => expected.Keys.All(tracking.ContainsKey), 60.Seconds());
        succeeded.ShouldBeTrue(
            $"Expected all {expected.Count} orphaned envelopes to be recovered, but only saw {tracking.Count}");

        // Each ran through the listener of its own database, never through a local queue
        foreach (var (id, receivedAt) in expected)
        {
            tracking[id].ShouldBe(receivedAt);
        }
    }

    [Fact]
    public async Task the_listener_of_each_database_has_the_settings_of_the_queue()
    {
        var runtime = _host.GetRuntime();
        var queue = runtime.Endpoints.EndpointFor(PostgresqlQueue.ToUri(QueueName, null))!;

        foreach (var store in await tenantStoresAsync(runtime))
        {
            var agent = runtime.Endpoints.FindListeningAgent(PostgresqlQueue.ToUri(QueueName, store.Name));
            agent.ShouldNotBeNull();

            agent.Endpoint.Mode.ShouldBe(queue.Mode);
            agent.Endpoint.ListenerScope.ShouldBe(ListenerScope.Exclusive);
            agent.Endpoint.MaxDegreeOfParallelism.ShouldBe(1);
        }
    }

    [Fact]
    public async Task a_message_handled_through_a_tenant_database_leaves_no_incoming_row_behind()
    {
        var tracking = ExclusiveTenantedQueueMessages.Track();
        var id = Guid.NewGuid();

        await _host.MessageBus().EndpointFor(PostgresqlQueue.ToUri(QueueName, null))
            .SendAsync(new ExclusiveTenantedQueueMessage(id, 0), new DeliveryOptions { TenantId = "red" });

        (await waitForAsync(() => tracking.ContainsKey(id), 30.Seconds())).ShouldBeTrue();

        // The durable inbox marks it handled once it ran. Wait out the write of that mark
        var store = (await tenantStoresAsync(_host.GetRuntime())).First();
        var stillIncoming = -1L;
        await waitForAsync(() =>
        {
            stillIncoming = countIncomingAsync(store, id).GetAwaiter().GetResult();
            return stillIncoming == 0;
        }, 10.Seconds());

        stillIncoming.ShouldBe(0);
    }

    private async Task<long> countIncomingAsync(IMessageStore store, Guid id)
    {
        await using var conn = new NpgsqlConnection(ConnectionStringFor(TenantDatabase("red")));
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select count(*) from {MainSchema}.wolverine_incoming_envelopes where id = @id and status = 'Incoming'";
        cmd.Parameters.AddWithValue("id", id);
        var count = (long)(await cmd.ExecuteScalarAsync())!;
        await conn.CloseAsync();
        return count;
    }

    [Fact]
    public async Task the_listener_of_each_database_recovers_from_that_database_only()
    {
        var runtime = _host.GetRuntime();
        var allStores = await runtime.Stores.FindAllAsync();
        allStores.Count.ShouldBeGreaterThan(1);

        foreach (var store in await tenantStoresAsync(runtime))
        {
            var agent = runtime.Endpoints.FindListeningAgent(PostgresqlQueue.ToUri(QueueName, store.Name));
            agent.ShouldNotBeNull();

            // The stores its own inbox recovery queries on every pass: one, not one per database
            var queried = allStores.Where(x => agent.Endpoint.InboxAddressesIn(x).Count > 0).ToArray();
            queried.Length.ShouldBe(1);
            queried[0].Name.ShouldBe(store.Name);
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
            var envelope = new Envelope(new ExclusiveTenantedQueueMessage(id, i))
            {
                Id = id,
                Destination = receivedAt,
                Status = EnvelopeStatus.Incoming,
                OwnerId = TransportConstants.AnyNode,
                ContentType = serializer.ContentType,
                MessageType = typeof(ExclusiveTenantedQueueMessage).ToMessageTypeName(),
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

public record ExclusiveTenantedQueueMessage(Guid Id, int Sequence);

public class ExclusiveTenantedQueueMessageHandler
{
    public static void Handle(ExclusiveTenantedQueueMessage message, Envelope envelope)
    {
        // The receiver that ran it stamps its own address as the reply address (the seeds leave it empty): a local queue's
        // when the durability agent recovered it there
        ExclusiveTenantedQueueMessages.Record(message.Id, envelope.ReplyUri!);
    }
}

/// <summary>
/// Which address each message was received at, as the receiver that ran it saw it
/// </summary>
public static class ExclusiveTenantedQueueMessages
{
    private static ConcurrentDictionary<Guid, Uri>? _received;

    public static ConcurrentDictionary<Guid, Uri> Track()
    {
        _received = new ConcurrentDictionary<Guid, Uri>();
        return _received;
    }

    public static void Record(Guid id, Uri destination) => _received?.TryAdd(id, destination);
}
