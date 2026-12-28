using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests.Partitioning;
using Wolverine.Configuration;
using Wolverine.MySql;
using Wolverine.MySql.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace MySqlTests.Transport;

// GH-7046. UseShardedMySqlQueues(): global partitioning, and with it actor slots, on MySQL queues, as
// UseShardedPostgresqlQueues() and UseShardedSqlServerQueues() do on theirs
[Collection("mysql")]
public class global_partitioned_sharded_processing_7046 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        MyLetterHandler.Received.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // GH-6340: each slot's listener holds its queue's GET_LOCK while it reads it
                opts.Durability.FenceExclusiveDatabaseQueueListeners = true;

                opts.UseMySqlPersistenceAndTransport(Servers.MySqlConnectionString, "gletters_my",
                        transportSchema: "gletters_my_queues")
                    .AutoProvision()
                    .AutoPurgeOnStartup();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MyLetterHandler));

                opts.MessagePartitioning.ByMessage<IMyLetterMessage>(x => x.Id.ToString());

                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedMySqlQueues("gletters", 4);
                    topology.MessagesImplementing<IMyLetterMessage>();
                });
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public void builds_the_expected_shard_queues()
    {
        var transport = _host.GetRuntime().Options.Transports.GetOrCreate<MySqlTransport>();

        foreach (var name in new[] { "gletters1", "gletters2", "gletters3", "gletters4" })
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
        var transport = runtime.Options.Transports.GetOrCreate<MySqlTransport>();

        foreach (var name in new[] { "gletters1", "gletters2", "gletters3", "gletters4" })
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
            id => new MyLogA(id));

        var tracked = await _host
            .TrackActivity()
            .IncludeExternalTransports()
            .Timeout(120.Seconds())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async c =>
            {
                foreach (var id in ids)
                {
                    await c.PublishAsync(new MyLogA(id));
                    await c.PublishAsync(new MyLogB(id));
                }
            }));

        var envelopes = tracked.Executed.Envelopes().ToArray();

        // In single-node mode, global partitioning routes directly to companion local queues
        envelopes.Any(x => x.Destination == new Uri("local://global-gletters1/")).ShouldBeTrue();
        envelopes.Any(x => x.Destination == new Uri("local://global-gletters2/")).ShouldBeTrue();
        envelopes.Any(x => x.Destination == new Uri("local://global-gletters3/")).ShouldBeTrue();
        envelopes.Any(x => x.Destination == new Uri("local://global-gletters4/")).ShouldBeTrue();

        MyLetterHandler.Received.Count.ShouldBe(ids.Length * 2);
        foreach (var group in MyLetterHandler.Received.GroupBy(x => x.Id))
        {
            group.Select(x => x.Destination).Distinct().Count().ShouldBe(1);
        }
    }
}

public interface IMyLetterMessage
{
    Guid Id { get; }
}

public record MyLogA(Guid Id) : IMyLetterMessage;

public record MyLogB(Guid Id) : IMyLetterMessage;

public static class MyLetterHandler
{
    public static readonly ConcurrentBag<(Guid Id, Uri? Destination)> Received = new();

    public static void Handle(MyLogA message, Envelope envelope) => Received.Add((message.Id, envelope.Destination));
    public static void Handle(MyLogB message, Envelope envelope) => Received.Add((message.Id, envelope.Destination));
}
