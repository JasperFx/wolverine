using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-7122 on Kafka. When the listener of a global partition slot starts again on the node that owns the slot, messages of
/// the slot's groups may still wait in the slot's topic. A message this node sends right then must not take the shortcut to
/// the companion local queue and run ahead of them: the slot catches up by a round trip through its topic first.
/// </summary>
public class global_partitioned_order_after_a_restart_7122 : IAsyncLifetime
{
    private const string SchemaName = "gh7122_kafka";
    private const int Waiting = 20;

    private readonly string _baseName = "gh7122" + Guid.NewGuid().ToString("N")[..8];
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        Gh7122KafkaHandler.Handled.Clear();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(SchemaName);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh7122Kafka";
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

                opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision()
                    .ConfigureConsumers(c => c.AutoOffsetReset = Dekaf.Consumer.AutoOffsetReset.Earliest);

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh7122KafkaHandler));

                opts.MessagePartitioning.ByMessage<Gh7122KafkaMessage>(x => x.Group);
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    // One slot, so every group is in it
                    topology.UseShardedKafkaTopics(_baseName, 1);
                    topology.Message<Gh7122KafkaMessage>();
                });
            }).StartAsync(TestContext.Current.CancellationToken);

        await waitUntilAsync(() => theSlot.Status == ListeningStatus.Accepting, () => "the slot never started");

        // Through the topic once, so the consumer group has an offset to come back to
        await _host.MessageBus().PublishAsync(new Gh7122KafkaMessage("a", 0));
        await waitUntilAsync(() => Gh7122KafkaHandler.Handled.Count == 1, () => "the first message never ran");
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private IListeningAgent theSlot =>
        _host.GetRuntime().Endpoints.FindListeningAgent(new Uri("kafka://topic/" + _baseName + "1"))!;

    [Fact]
    public async Task a_new_message_runs_after_the_ones_that_waited_while_the_slot_was_not_listening()
    {
        await theSlot.StopAndDrainAsync();

        // Nobody listens to the slot, so these go through its topic, as another node's would
        for (var i = 1; i <= Waiting; i++)
        {
            await _host.MessageBus().PublishAsync(new Gh7122KafkaMessage("a", i));
        }

        await theSlot.StartAsync();
        theSlot.Status.ShouldBe(ListeningStatus.Accepting);
        await _host.MessageBus().PublishAsync(new Gh7122KafkaMessage("a", Waiting + 1));

        await waitUntilAsync(() => Gh7122KafkaHandler.Handled.Count >= Waiting + 2,
            () => $"handled only {Gh7122KafkaHandler.Handled.Count} of {Waiting + 2}");
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);

        Gh7122KafkaHandler.Handled.Select(x => x.Number).ShouldBe(Enumerable.Range(0, Waiting + 2));
    }

    private static async Task waitUntilAsync(Func<bool> condition, Func<string> failure)
    {
        var deadline = DateTime.UtcNow.Add(60.Seconds());
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(failure());
            await Task.Delay(5.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }
}

public record Gh7122KafkaMessage(string Group, int Number);

public static class Gh7122KafkaHandler
{
    public static ConcurrentQueue<Gh7122KafkaMessage> Handled { get; } = new();

    public static void Handle(Gh7122KafkaMessage message) => Handled.Enqueue(message);
}
