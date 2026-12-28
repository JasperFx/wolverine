using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Oracle.ManagedDataAccess.Client;
using Shouldly;
using Weasel.Oracle;
using Wolverine;
using Wolverine.ComplianceTests.Partitioning;
using Wolverine.Configuration;
using Wolverine.Oracle;
using Wolverine.Oracle.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace OracleTests.Transport;

// GH-7056. UseShardedOracleQueues(): global partitioning, and with it actor slots, on Oracle queues, as
// UseShardedPostgresqlQueues(), UseShardedSqlServerQueues() and UseShardedMySqlQueues() (GH-7046) do on theirs
[Collection("oracle")]
public class global_partitioned_sharded_processing_oracle_7056 : IAsyncLifetime
{
    // In Oracle a schema is a user: this fixture's own, so its node table and queue tables are its alone
    private const string Schema = "WOLV_GLETTERS";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        OraLetterHandler.Received.Clear();

        await using (var conn = new OracleConnection(Servers.OracleConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(Schema);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // GH-6340: each slot's listener holds its queue's DBMS_LOCK lock while it reads it
                opts.Durability.FenceExclusiveDatabaseQueueListeners = true;

                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, Schema)
                    .EnableMessageTransport(t => t.TransportSchemaName(Schema).AutoProvision().AutoPurgeOnStartup());

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(OraLetterHandler));

                opts.MessagePartitioning.ByMessage<IOraLetterMessage>(x => x.Id.ToString());

                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedOracleQueues("oraletters", 4);
                    topology.MessagesImplementing<IOraLetterMessage>();
                });
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    // Oracle upper-cases every queue name
    private static readonly string[] SlotNames = ["ORALETTERS1", "ORALETTERS2", "ORALETTERS3", "ORALETTERS4"];

    [Fact]
    public void builds_the_expected_shard_queues()
    {
        var transport = _host.GetRuntime().Options.Transports.GetOrCreate<OracleTransport>();

        foreach (var name in SlotNames)
        {
            var queue = transport.Queues[name];
            queue.UsedInShardedTopology.ShouldBeTrue();
            queue.IsListener.ShouldBeTrue();
            queue.ListenerScope.ShouldBe(ListenerScope.Exclusive);

            // Global partitioning forces durable mode on every slot
            queue.Mode.ShouldBe(EndpointMode.Durable);

            // Each slot is tagged with its companion local queue
            queue.GlobalPartitionLocalQueueUri.ShouldNotBeNull();
        }
    }

    [Fact]
    public async Task each_slots_listener_holds_its_queues_lock()
    {
        var runtime = _host.GetRuntime();
        var transport = runtime.Options.Transports.GetOrCreate<OracleTransport>();

        foreach (var name in SlotNames)
        {
            var uri = transport.Queues[name].Uri;
            ListenerFenceStatus? status = null;
            for (var i = 0; i < 100; i++)
            {
                status = runtime.Endpoints.FindListeningAgent(uri)?.FenceStatus;
                if (status == ListenerFenceStatus.Held) break;
                await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
            }

            status.ShouldBe(ListenerFenceStatus.Held, $"the listener of {uri}");
        }
    }

    [Fact]
    public async Task every_message_of_a_group_is_handled_in_one_slot()
    {
        // GH-5736: ids that land on every shard, so the assertions below are not a dice roll
        var ids = ShardCoveringGroupIds.CoveringEveryShard(_host.GetRuntime().Options.MessagePartitioning, 4, 25,
            id => new OraLogA(id));

        // GH-7020. Until a slot has caught up (its inbox recovery's first pass included), its messages go through the
        // slot's queue, and from then on straight to the companion local queue. Both are the same slot, but they are two
        // destinations, so the messages are only sent once every slot has caught up
        var transport = _host.GetRuntime().Options.Transports.GetOrCreate<OracleTransport>();
        foreach (var name in SlotNames)
        {
            var slot = transport.Queues[name];
            for (var i = 0; i < 300 && slot.GlobalPartitionCatchUp?.IsCaughtUp != true; i++)
            {
                await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
            }

            (slot.GlobalPartitionCatchUp?.IsCaughtUp ?? false).ShouldBeTrue($"{slot.Uri} caught up");
        }

        var tracked = await _host
            .TrackActivity()
            .IncludeExternalTransports()
            .Timeout(120.Seconds())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async c =>
            {
                foreach (var id in ids)
                {
                    await c.PublishAsync(new OraLogA(id));
                    await c.PublishAsync(new OraLogB(id));
                }
            }));

        var envelopes = tracked.Executed.Envelopes().ToArray();

        // In single-node mode, global partitioning routes directly to companion local queues
        envelopes.Any(x => x.Destination == new Uri("local://global-oraletters1/")).ShouldBeTrue();
        envelopes.Any(x => x.Destination == new Uri("local://global-oraletters2/")).ShouldBeTrue();
        envelopes.Any(x => x.Destination == new Uri("local://global-oraletters3/")).ShouldBeTrue();
        envelopes.Any(x => x.Destination == new Uri("local://global-oraletters4/")).ShouldBeTrue();

        OraLetterHandler.Received.Count.ShouldBe(ids.Length * 2);
        foreach (var group in OraLetterHandler.Received.GroupBy(x => x.Id))
        {
            group.Select(x => x.Destination).Distinct().Count().ShouldBe(1);
        }
    }
}

public interface IOraLetterMessage
{
    Guid Id { get; }
}

public record OraLogA(Guid Id) : IOraLetterMessage;

public record OraLogB(Guid Id) : IOraLetterMessage;

public static class OraLetterHandler
{
    public static readonly ConcurrentBag<(Guid Id, Uri? Destination)> Received = new();

    public static void Handle(OraLogA message, Envelope envelope) => Received.Add((message.Id, envelope.Destination));
    public static void Handle(OraLogB message, Envelope envelope) => Received.Add((message.Id, envelope.Destination));
}
