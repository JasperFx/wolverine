using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-6501, in a real Balanced cluster: two hosts in one process sharing one message store, with listen-only
/// RabbitMQ slots and PostgreSQL slots as the publish target. The node that owns partition i has to listen on slot i
/// of BOTH transports, and a handoff has to move both together.
/// </summary>
// No [Collection] here: NoParallelization.cs puts every class in this assembly into ONE collection, and a named
// collection would opt this class back out of it and run it beside the rest of the suite (see GH-5736)
public class slot_index_ownership_in_a_cluster_6501 : IAsyncLifetime
{
    private const string Schema = "idx6501";
    private const int SlotCount = 4;

    private readonly List<IHost> _hosts = new();

    public async ValueTask InitializeAsync()
    {
        ListenOnly6499Handler.Received.Clear();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        var drop = conn.CreateCommand();
        drop.CommandText = $"drop schema if exists {Schema}_queues cascade; drop schema if exists {Schema} cascade;";
        await drop.ExecuteNonQueryAsync();
        await conn.CloseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            host.GetRuntime().Agents.DisableHealthChecks();
        }

        foreach (var host in _hosts.ToArray())
        {
            await host.StopAsync();
            host.Dispose();
        }

        _hosts.Clear();
    }

    private async Task<IHost> startNodeAsync()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.FirstHealthCheckExecution = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema,
                    transportSchema: $"{Schema}_queues").AutoProvision();

                // No purge: a joining node would purge the queues out from under the running one
                opts.UseRabbitMq().AutoProvision();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ListenOnly6499Handler));
                opts.MessagePartitioning.ByMessage<ListenOnly6499Message>(x => x.Id.ToString());

                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.Message<ListenOnly6499Message>();
                    topology.AllowListenOnlySlots();
                    topology.UseShardedRabbitQueues("idx6501-rabbit", SlotCount);
                    topology.UseShardedPostgresqlQueues("idx6501_pg", SlotCount);
                });
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private static GlobalPartitionedMessageTopology topologyOf(IHost host) =>
        host.GetRuntime().Options.MessagePartitioning.GlobalPartitionedTopologies.Single();

    private static Uri[] postgresSlots(IHost host) => topologyOf(host).ExternalTopology!.Slots.Select(x => x.Uri).ToArray();
    private static Uri[] rabbitSlots(IHost host) => topologyOf(host).ListenOnlyTopologies.Single().Slots.Select(x => x.Uri).ToArray();

    private static bool listensOn(IHost host, Uri slot) =>
        host.GetRuntime().Endpoints.FindListeningAgent(slot) is { Status: ListeningStatus.Accepting };

    /// <summary>
    /// Every index owned by exactly one node, and that node -- and only that node -- listening on the index's slot on
    /// both transports
    /// </summary>
    private bool everyIndexOwnedOnceOnBothTransports()
    {
        var pg = postgresSlots(_hosts[0]);
        var rabbit = rabbitSlots(_hosts[0]);

        for (var i = 0; i < SlotCount; i++)
        {
            var owners = _hosts.Where(h => listensOn(h, pg[i])).ToArray();
            if (owners.Length != 1) return false;

            foreach (var host in _hosts)
            {
                if (listensOn(host, rabbit[i]) != (host == owners[0])) return false;
            }
        }

        return true;
    }

    private string describeOwnership()
    {
        return _hosts.Select(h =>
        {
            var owned = postgresSlots(h).Concat(rabbitSlots(h)).Where(x => listensOn(h, x)).Select(x => x.ToString());
            return $"node {h.GetRuntime().DurabilitySettings.AssignedNodeNumber}=[{owned.Join(", ")}]";
        }).Join("; ");
    }

    private async Task waitForAsync(Func<bool> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow.Add(90.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                // Has to hold across an assignment cycle to count as settled rather than mid-move
                await Task.Delay(1500.Milliseconds());
                if (condition()) return;
            }

            await Task.Delay(200.Milliseconds());
        }

        throw new TimeoutException($"{what} never happened. Ownership: {describeOwnership()}");
    }

    [Fact]
    public async Task the_node_that_owns_slot_i_listens_on_slot_i_of_every_transport_and_a_handoff_moves_both()
    {
        var first = await startNodeAsync();
        var second = await startNodeAsync();

        bool ownsSomething(IHost host) => postgresSlots(host).Any(x => listensOn(host, x));

        await waitForAsync(() => everyIndexOwnedOnceOnBothTransports() && ownsSomething(first) && ownsSomething(second),
            "Two nodes splitting the slot indexes, each with both transports' slots");

        // Messages arriving on either transport's slot are handled wherever that index lives
        var sent = new List<ListenOnly6499Message>();
        var bus = first.MessageBus();
        for (var i = 0; i < SlotCount; i++)
        {
            var viaRabbit = new ListenOnly6499Message(Guid.NewGuid(), i);
            await bus.EndpointFor(rabbitSlots(first)[i]).SendAsync(viaRabbit);
            sent.Add(viaRabbit);

            var viaPostgres = new ListenOnly6499Message(Guid.NewGuid(), i);
            await bus.EndpointFor(postgresSlots(first)[i]).SendAsync(viaPostgres);
            sent.Add(viaPostgres);
        }

        await waitForAsync(() => sent.All(m => ListenOnly6499Handler.Received.Any(x => x.Message.Id == m.Id)),
            "Every message sent to a slot on either transport being handled");

        // A graceful leave: the departing node's indexes move, and both transports' slots move with them
        var leaving = first;
        leaving.GetRuntime().Agents.DisableHealthChecks();
        await leaving.StopAsync(TestContext.Current.CancellationToken);
        leaving.Dispose();
        _hosts.Remove(leaving);

        await waitForAsync(() => everyIndexOwnedOnceOnBothTransports()
                                 && postgresSlots(second).All(x => listensOn(second, x))
                                 && rabbitSlots(second).All(x => listensOn(second, x)),
            "The remaining node taking over every index on both transports");
    }
}

/// <summary>
/// GH-6502. A database-queue slot set mixed with a broker slot set, each way round. The companion queue's slot
/// address is the publish target's slot whatever order the slots' listeners start in, every listen-only slot's
/// address is released beside it, and a drain-on-handoff hands back a row this node owns at the listen-only slot
/// </summary>
// No [Collection] here: NoParallelization.cs puts every class in this assembly into ONE collection, and a named
// collection would opt this class back out of it and run it beside the rest of the suite (see GH-5736)
public class companion_queue_slot_address_with_two_transports_6502 : IAsyncLifetime
{
    private const int SlotCount = 2;
    private IHost? _host;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private async Task<GlobalPartitionedMessageTopology> startAsync(bool postgresqlIsThePublishTarget)
    {
        var suffix = postgresqlIsThePublishTarget ? "pgtarget" : "mqtarget";

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, $"addr6502_{suffix}",
                        transportSchema: $"addr6502_{suffix}_queues")
                    .AutoProvision()
                    .AutoPurgeOnStartup();

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ListenOnly6499Handler));
                opts.MessagePartitioning.ByMessage<ListenOnly6499Message>(x => x.Id.ToString());

                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.Message<ListenOnly6499Message>();
                    topology.AllowListenOnlySlots();

                    if (postgresqlIsThePublishTarget)
                    {
                        topology.UseShardedRabbitQueues($"addr6502-{suffix}-rabbit", SlotCount);
                        topology.UseShardedPostgresqlQueues($"addr6502_{suffix}_pg", SlotCount);
                    }
                    else
                    {
                        topology.UseShardedPostgresqlQueues($"addr6502_{suffix}_pg", SlotCount);
                        topology.UseShardedRabbitQueues($"addr6502-{suffix}-rabbit", SlotCount);
                    }
                });
            }).StartAsync();

        return _host.GetRuntime().Options.MessagePartitioning.GlobalPartitionedTopologies.Single();
    }

    private DurableLocalQueue companionOf(Endpoint slot) =>
        (DurableLocalQueue)_host!.GetRuntime().Endpoints.AgentForLocalQueue(slot.GlobalPartitionLocalQueueUri!)!;

    private static void shouldAnswerToThePublishTarget(DurableLocalQueue companion, Endpoint target, Endpoint listenOnly)
    {
        companion.PartitionSlotUri.ShouldBe(target.Uri);
        companion.ListenOnlySlotUris.ShouldBe([listenOnly.Uri]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_companion_queue_answers_to_the_publish_target_whatever_the_start_order(bool postgresqlIsThePublishTarget)
    {
        var topology = await startAsync(postgresqlIsThePublishTarget);
        var runtime = _host!.GetRuntime();
        var token = TestContext.Current.CancellationToken;

        for (var i = 0; i < SlotCount; i++)
        {
            var target = topology.ExternalTopology!.Slots[i];
            var listenOnly = topology.ListenOnlyTopologies.Single().Slots[i];
            var companion = companionOf(target);

            shouldAnswerToThePublishTarget(companion, target, listenOnly);

            // The listen-only slot starts last
            await runtime.Endpoints.StopListenerAsync(listenOnly, token);
            await runtime.Endpoints.StopListenerAsync(target, token);
            await runtime.Endpoints.StartListenerAsync(target, token);
            await runtime.Endpoints.StartListenerAsync(listenOnly, token);
            shouldAnswerToThePublishTarget(companion, target, listenOnly);

            // The publish target's slot starts last
            await runtime.Endpoints.StopListenerAsync(listenOnly, token);
            await runtime.Endpoints.StopListenerAsync(target, token);
            await runtime.Endpoints.StartListenerAsync(listenOnly, token);
            await runtime.Endpoints.StartListenerAsync(target, token);
            shouldAnswerToThePublishTarget(companion, target, listenOnly);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_drain_on_handoff_releases_rows_at_the_listen_only_slot_too(bool postgresqlIsThePublishTarget)
    {
        var topology = await startAsync(postgresqlIsThePublishTarget);
        var runtime = _host!.GetRuntime();
        var store = _host!.Services.GetRequiredService<IMessageStore>();
        var token = TestContext.Current.CancellationToken;

        var target = topology.ExternalTopology!.Slots[0];
        var listenOnly = topology.ListenOnlyTopologies.Single().Slots[0];

        // A row this node owns at the listen-only slot's address, the way one that arrived through it and was not yet
        // run is stored
        var envelope = ObjectMother.Envelope();
        envelope.Destination = listenOnly.Uri;
        envelope.OwnerId = runtime.DurabilitySettings.AssignedNodeNumber;
        await store.Inbox.StoreIncomingAsync(envelope);

        (await store.LoadPageOfGloballyOwnedIncomingAsync(listenOnly.Uri, 10)).ShouldNotContain(x => x.Id == envelope.Id);

        // What the slot index's agent does when the leader moves it: the listen-only slot stops first, then the
        // publish target's slot, whose stop drains the companion queue
        await runtime.Endpoints.StopListenerAsync(listenOnly, token);
        await runtime.Endpoints.StopListenerAsync(target, token);

        (await store.LoadPageOfGloballyOwnedIncomingAsync(listenOnly.Uri, 10)).ShouldContain(x => x.Id == envelope.Id);
    }
}
