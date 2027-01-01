using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Shouldly;
using Weasel.Postgresql;
using Wolverine.ComplianceTests.Partitioning;
using Wolverine.Configuration;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ.Internal;
using Wolverine.RabbitMQ.Tests.Bugs;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// PublishToShardedRabbitQueues() and UseShardedRabbitQueues() always built their queues on the default broker. The
/// ...OnNamedBroker() variants build them on a broker registered with AddNamedRabbitMqBroker(). No broker is needed
/// here: this is all configuration.
/// </summary>
public class sharded_queues_on_named_broker
{
    private static readonly BrokerName TheName = new("internal");

    private readonly WolverineOptions theOptions = new();

    public sharded_queues_on_named_broker()
    {
        theOptions.UseRabbitMq();
        theOptions.AddNamedRabbitMqBroker(TheName, f => f.VirtualHost = "internal");
        theOptions.MessagePartitioning.ByMessage<IShardedLetter>(x => x.Id.ToString());
    }

    private RabbitMqTransport theDefaultBroker => theOptions.RabbitMqTransport();
    private RabbitMqTransport theNamedBroker => theOptions.RabbitMqTransport(TheName);

    private static readonly Uri[] TheNamedSlots =
    [
        new("internal://queue/orders1"),
        new("internal://queue/orders2"),
        new("internal://queue/orders3")
    ];

    private void assertSlotsAreOnlyOnTheNamedBroker()
    {
        theNamedBroker.Queues.Select(x => x.Uri).OrderBy(x => x.ToString()).ShouldBe(TheNamedSlots);
        theNamedBroker.Queues.ShouldAllBe(x => x.IsListener);
        theNamedBroker.Queues.ShouldAllBe(x => x.ListenerScope == ListenerScope.Exclusive);

        theDefaultBroker.Queues.ShouldBeEmpty();
    }

    [Fact]
    public void topology_without_a_broker_name_uses_the_default_broker()
    {
        var topology = new PartitionedMessageTopologyWithQueues(theOptions, PartitionSlots.Five, "orders", 3);

        topology.Slots.ShouldAllBe(x => x.Uri.Scheme == RabbitMqTransport.ProtocolName);
        theNamedBroker.Queues.ShouldBeEmpty();
    }

    [Fact]
    public void publish_to_sharded_queues_on_the_named_broker()
    {
        theOptions.MessagePartitioning.PublishToShardedRabbitQueuesOnNamedBroker(TheName, "orders", 3, topology =>
        {
            topology.MessagesImplementing<IShardedLetter>();
            topology.ConfigureSender(x => x.DeliverWithin(5.Minutes()));
            topology.ConfigureListening(x => x.BufferedInMemory());
        });

        var topology = theOptions.MessagePartitioning.ShardedMessageTopologies.Single();
        topology.Slots.Select(x => x.Uri).ShouldBe(TheNamedSlots);

        assertSlotsAreOnlyOnTheNamedBroker();
    }

    [Fact]
    public void use_sharded_queues_on_the_named_broker_for_global_partitioning()
    {
        theOptions.MessagePartitioning.GlobalPartitioned(topology =>
        {
            topology.UseShardedRabbitQueuesOnNamedBroker(TheName, "orders", 3);
            topology.MessagesImplementing<IShardedLetter>();
        });

        var slots = theOptions.MessagePartitioning.GlobalPartitionedTopologies.Single().ExternalTopology!.Slots;
        slots.Select(x => x.Uri).ShouldBe(TheNamedSlots);
        slots.ShouldAllBe(x => x.Mode == EndpointMode.Durable);

        // Each slot is bridged into its companion local queue
        slots.Select(x => x.GlobalPartitionLocalQueueUri).ShouldBe([
            new Uri("local://global-orders1"),
            new Uri("local://global-orders2"),
            new Uri("local://global-orders3")
        ]);

        assertSlotsAreOnlyOnTheNamedBroker();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void native_ack_global_partitioning_on_the_named_broker(bool nativeAcksFirst)
    {
        theOptions.MessagePartitioning.GlobalPartitioned(topology =>
        {
            if (nativeAcksFirst) topology.ProcessInParallelWithNativeAcks();
            topology.UseShardedRabbitQueuesOnNamedBroker(TheName, "orders", 3);
            if (!nativeAcksFirst) topology.ProcessInParallelWithNativeAcks();

            topology.MessagesImplementing<IShardedLetter>();
        });

        theNamedBroker.Queues.ShouldAllBe(x => x.Mode == EndpointMode.NativeAck);
        theNamedBroker.Queues.ShouldAllBe(x => x.GlobalPartitionLocalQueueUri == null);

        assertSlotsAreOnlyOnTheNamedBroker();
    }

    [Fact]
    public void queue_names_use_the_identifier_prefix_of_the_named_broker()
    {
        theDefaultBroker.IdentifierPrefix = "shared";
        theNamedBroker.IdentifierPrefix = "mine";

        theOptions.MessagePartitioning.PublishToShardedRabbitQueuesOnNamedBroker(TheName, "orders", 3, topology =>
        {
            topology.MessagesImplementing<IShardedLetter>();
            topology.ConfigureSender(x => x.DeliverWithin(5.Minutes()));
        });

        // The slots, their listeners and their subscribers are all the same three queues
        theNamedBroker.Queues.Select(x => x.QueueName).OrderBy(x => x)
            .ShouldBe(["mine-orders1", "mine-orders2", "mine-orders3"]);
        theNamedBroker.Queues.ShouldAllBe(x => x.IsListener && x.UsedInShardedTopology);

        theDefaultBroker.Queues.ShouldBeEmpty();
    }
}

/// <summary>
/// Global partitioning end to end over sharded queues on a named broker. The named broker is on a virtual host of its
/// own and the default broker is connected too, so anything that still resolved the default broker would put its queues
/// or its messages on the wrong virtual host.
/// </summary>
public class global_partitioning_on_named_broker : IAsyncLifetime
{
    private const string SchemaName = "gp_named_broker";
    private const int SlotCount = 4;

    private static readonly BrokerName TheName = new("internal");

    private readonly string _virtualHost = "gp_named_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _baseName = "gpnamed" + Guid.NewGuid().ToString("N")[..8] + "-";
    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        NativeAckPartitionedProcessing.Ledger.Clear();
        NativeAckPartitionedProcessing.Dwell = 50.Milliseconds();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(SchemaName);
        await conn.CloseAsync();

        await RabbitVirtualHosts.CreateAsync(_virtualHost);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            host.GetRuntime().Agents.DisableHealthChecks();
        }

        foreach (var host in _hosts)
        {
            try
            {
                await host.StopAsync();
                host.Dispose();
            }
            catch (Exception)
            {
                // A host that will not shut down cleanly must not keep the virtual host from being deleted
            }
        }

        NativeAckPartitionedProcessing.Ledger.Clear();

        await RabbitVirtualHosts.DeleteAsync(_virtualHost);
    }

    private async Task<IHost> startHostAsync(Action<WolverineOptions> configure)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq().AutoProvision();
                opts.AddNamedRabbitMqBroker(TheName, f => f.VirtualHost = _virtualHost).AutoProvision();

                configure(opts);
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private Task<IHost> startClusterNodeAsync()
    {
        return startHostAsync(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Balanced;
            opts.Durability.CheckAssignmentPeriod = 1.Seconds();
            opts.Durability.HealthCheckPollingTime = 1.Seconds();
            opts.Durability.FirstHealthCheckExecution = 1.Seconds();
            opts.Durability.NodeReassignmentPollingTime = 1.Seconds();

            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

            opts.UseShardedLetters(topology =>
                topology.UseShardedRabbitQueuesOnNamedBroker(TheName, _baseName, SlotCount));
        });
    }

    private Uri[] theSlots => Enumerable.Range(1, SlotCount)
        .Select(i => new Uri($"{TheName.Name}://queue/{_baseName}{i}")).ToArray();

    private Uri[] slotsOwnedBy(IHost host) => theSlots
        .Where(x => host.GetRuntime().Endpoints.FindListeningAgent(x) is { Status: ListeningStatus.Accepting })
        .ToArray();

    private async Task waitForSlotsToSpreadAsync(IHost first, IHost second)
    {
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            var onFirst = slotsOwnedBy(first);
            var onSecond = slotsOwnedBy(second);

            if (onFirst.Length == SlotCount / 2 && onSecond.Length == SlotCount / 2 &&
                !onFirst.Intersect(onSecond).Any()) return;

            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        }

        throw new TimeoutException(
            $"The slots never spread over the two nodes. Saw [{string.Join<Uri>(", ", slotsOwnedBy(first))}] and [{string.Join<Uri>(", ", slotsOwnedBy(second))}]");
    }

    private async Task assertQueuesAreOnlyOnTheNamedBrokerAsync()
    {
        for (var i = 1; i <= SlotCount; i++)
        {
            (await queueExistsAsync(_virtualHost, _baseName + i)).ShouldBeTrue();
            (await queueExistsAsync("/", _baseName + i)).ShouldBeFalse();
        }
    }

    private static async Task<bool> queueExistsAsync(string virtualHost, string queueName)
    {
        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort, VirtualHost = virtualHost }
            .CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();

        try
        {
            await channel.QueueDeclarePassiveAsync(queueName);
            return true;
        }
        catch (OperationInterruptedException)
        {
            return false;
        }
    }

    [Fact]
    public async Task messages_reach_the_slots_of_another_node_through_the_named_broker()
    {
        var publisher = await startClusterNodeAsync();
        var other = await startClusterNodeAsync();

        await waitForSlotsToSpreadAsync(publisher, other);
        await assertQueuesAreOnlyOnTheNamedBrokerAsync();

        var ids = ShardCoveringGroupIds.CoveringEveryShard(publisher.GetRuntime().Options.MessagePartitioning,
            SlotCount, 20, id => new ShardedLetterA(id));

        Func<IMessageContext, Task> publishLetters = async bus =>
        {
            foreach (var id in ids)
            {
                await bus.PublishAsync(new ShardedLetterA(id));
                await bus.PublishAsync(new ShardedLetterB(id));
            }
        };

        var tracked = await publisher
            .TrackActivity()
            .AlsoTrack(other)
            .IncludeExternalTransports()
            .Timeout(60.Seconds())
            .ExecuteAndWaitAsync(publishLetters);

        // The messages for the other node's slots can only get there through the named broker. The publishing node hands
        // messages for its own slots straight to the companion local queues once each has caught up, after a round trip
        // through the slot's queue (GH-7122), so those may be among them too
        var throughTheBroker = tracked.Sent.Envelopes().Select(x => x.Destination!).Where(x => x.Scheme != "local")
            .Distinct().ToArray();
        throughTheBroker.ShouldBeSubsetOf(slotsOwnedBy(other).Concat(slotsOwnedBy(publisher)));
        foreach (var slot in slotsOwnedBy(other))
        {
            throughTheBroker.ShouldContain(slot);
        }

        ShardedLetterHandler.Received.Count.ShouldBe(ids.Length * 2);
        ShardedLetterHandler.Received.Select(x => x.Id).Distinct().ShouldBe(ids, ignoreOrder: true);
        ShardedProcessing.AssertGroupsNeverStraddleSlots();
    }

    [Fact]
    public async Task native_ack_slots_process_messages_from_the_named_broker()
    {
        // No message store at all: with native acks every message goes through the broker, even on a single node
        var host = await startHostAsync(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;

            opts.UseNativeAckLetters("NamedBroker", topology =>
            {
                topology.ProcessInParallelWithNativeAcks();
                topology.UseShardedRabbitQueuesOnNamedBroker(TheName, _baseName, SlotCount);
            });
        });

        await assertQueuesAreOnlyOnTheNamedBrokerAsync();

        var published = await NativeAckPartitionedProcessing.PumpOutLettersAsync([host.MessageBus], groupCount: 12,
            messagesPerGroup: 3, slotCount: SlotCount);

        (await NativeAckPartitionedProcessing.WaitForCompletionAsync(published, 60.Seconds()))
            .ShouldBeTrue("Not every published letter was handled inside the timeout");

        NativeAckPartitionedProcessing.Ledger.Handled.Select(x => x.Destination).Distinct()
            .ShouldBe(theSlots, ignoreOrder: true);

        NativeAckPartitionedProcessing.AssertNoIntraGroupConcurrency();
        NativeAckPartitionedProcessing.AssertEveryLetterWasHandled(published);
        NativeAckPartitionedProcessing.AssertGroupsNeverStraddleSlots();
    }
}
