using System.Collections.Concurrent;
using System.Text.Json;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using Shouldly;
using Weasel.Postgresql;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-7122. When the listener of a global partition slot starts again on the node that owns the slot, after a pause for an
/// inbox outage or because the slot came (back) to this node, messages of the slot's groups may still wait in the slot's
/// queue at the broker. A message this node sends right then must not take the shortcut to the companion local queue and
/// run ahead of them. A broker cannot say whether the queue is empty, so the slot catches up by a round trip: its messages
/// go through the queue until one this node sent there has come back.
/// </summary>
public class global_partitioned_order_after_a_restart_7122 : IAsyncLifetime
{
    private const string SchemaName = "gh7122_rabbit";
    private const int Waiting = 40;

    private readonly string _baseName = "gh7122_" + Guid.NewGuid().ToString("N")[..8] + "_";
    private readonly SlowDeliveryMapper _mapper = new();
    private IHost _host = null!;
    private IConnection _connection = null!;
    private IChannel _channel = null!;

    private string theQueue => _baseName + "1";

    public async ValueTask InitializeAsync()
    {
        Gh7122Handler.Handled.Clear();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(SchemaName);
        }

        _connection = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }
            .CreateConnectionAsync();
        _channel = await _connection.CreateChannelAsync();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh7122";
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

                opts.UseRabbitMq().AutoProvision().DisableDeadLetterQueueing();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh7122Handler));

                opts.MessagePartitioning.ByMessage<Gh7122Message>(x => x.Group);
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    // One slot, so every group is in it
                    topology.UseShardedRabbitQueues(_baseName, 1,
                        queues => queues.ConfigureListening(x => x.PreFetchCount(10).UseInterop(_mapper)));
                    topology.Message<Gh7122Message>();
                });
            }).StartAsync(TestContext.Current.CancellationToken);

        await waitUntilAsync(() => theSlot.Status == ListeningStatus.Accepting, () => "the slot never started");
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();

        await _channel.QueueDeleteAsync(theQueue);
        await _channel.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private IListeningAgent theSlot =>
        _host.GetRuntime().Endpoints.FindListeningAgent(new Uri("rabbitmq://queue/" + theQueue))!;

    [Fact]
    public async Task a_new_message_runs_after_the_ones_that_waited_through_a_pause()
    {
        await executeAsync($"alter table {SchemaName}.wolverine_incoming_envelopes rename to incoming_away");
        await publishWaitingAsync();

        await waitUntilAsync(() => theSlot.Status == ListeningStatus.Paused, () => $"the slot never paused: {theSlot.Status}");

        await executeAsync($"alter table {SchemaName}.incoming_away rename to wolverine_incoming_envelopes");

        await waitUntilAsync(() => theSlot.Status == ListeningStatus.Accepting, () => "the slot never resumed");
        await _host.MessageBus().PublishAsync(new Gh7122Message("a", Waiting + 1));

        await assertInOrderAsync();
    }

    [Fact]
    public async Task a_new_message_runs_after_the_ones_that_waited_while_the_slot_was_elsewhere()
    {
        // As when the slot moves to this node: nobody listens while the messages are sent
        await theSlot.StopAndDrainAsync();
        await publishWaitingAsync();

        await theSlot.StartAsync();
        theSlot.Status.ShouldBe(ListeningStatus.Accepting);
        await _host.MessageBus().PublishAsync(new Gh7122Message("a", Waiting + 1));

        await assertInOrderAsync();
    }

    private async Task assertInOrderAsync()
    {
        await waitUntilAsync(() => Gh7122Handler.Handled.Count >= Waiting + 1,
            () => $"handled only {Gh7122Handler.Handled.Count} of {Waiting + 1}");
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);

        Gh7122Handler.Handled.Select(x => x.Number).ShouldBe(Enumerable.Range(1, Waiting + 1));
    }

    // Straight to the slot's queue, as another node's publisher would send them
    private async Task publishWaitingAsync()
    {
        for (var i = 1; i <= Waiting; i++)
        {
            var properties = new BasicProperties
            {
                MessageId = Guid.NewGuid().ToString(),
                Type = typeof(Gh7122Message).ToMessageTypeName(),
                ContentType = "application/json",
                Persistent = true,
                Headers = new Dictionary<string, object?> { [EnvelopeConstants.GroupIdKey] = "a" }
            };

            await _channel.BasicPublishAsync("", theQueue, false, properties,
                JsonSerializer.SerializeToUtf8Bytes(new Gh7122Message("a", i)), TestContext.Current.CancellationToken);
        }
    }

    private static async Task waitUntilAsync(Func<bool> condition, Func<string> failure)
    {
        var deadline = DateTime.UtcNow.Add(30.Seconds());
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(failure());
            await Task.Delay(5.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.CreateCommand(sql).ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Maps what this test needs, and takes a little while over every delivery, so the messages that waited in the queue
    /// are still coming in when the new one is sent
    /// </summary>
    private class SlowDeliveryMapper : IRabbitMqEnvelopeMapper
    {
        public void MapIncomingToEnvelope(Envelope envelope, IReadOnlyBasicProperties incoming)
        {
            Thread.Sleep(15);

            envelope.Id = Guid.Parse(incoming.MessageId!);
            envelope.MessageType = incoming.Type;
            envelope.ContentType = incoming.ContentType;
            envelope.GroupId = System.Text.Encoding.UTF8.GetString((byte[])incoming.Headers![EnvelopeConstants.GroupIdKey]!);
        }

        public void MapEnvelopeToOutgoing(Envelope envelope, IBasicProperties outgoing)
        {
            outgoing.MessageId = envelope.Id.ToString();
            outgoing.Type = envelope.MessageType;
            outgoing.ContentType = envelope.ContentType;
            outgoing.Headers ??= new Dictionary<string, object?>();
            outgoing.Headers[EnvelopeConstants.GroupIdKey] = envelope.GroupId;
        }
    }
}

public record Gh7122Message(string Group, int Number);

public static class Gh7122Handler
{
    public static ConcurrentQueue<Gh7122Message> Handled { get; } = new();

    public static void Handle(Gh7122Message message) => Handled.Enqueue(message);
}
