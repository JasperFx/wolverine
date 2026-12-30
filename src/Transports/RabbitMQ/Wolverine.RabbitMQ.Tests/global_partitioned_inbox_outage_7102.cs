using System.Collections.Concurrent;
using System.Text.Json;
using Bobcat;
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
/// GH-7102. While the inbox database was unavailable, the listener of a global partition slot kept receiving, and every
/// message went round between the broker and the application until the database was back: some 57,000 deliveries for 50
/// messages in two minutes. The outage here is this test's own inbox table being renamed away, so nothing else that uses the
/// database notices.
/// </summary>
public class global_partitioned_inbox_outage_7102 : IAsyncLifetime
{
    private const string SchemaName = "gh7102_rabbit";
    private const int PreFetch = 10;
    private const int PerGroup = 25;
    private static readonly string[] Groups = ["a", "b"];

    private readonly string _baseName = "gh7102_" + Guid.NewGuid().ToString("N")[..8] + "_";
    private readonly DeliveryCountingMapper _mapper = new();
    private IHost? _host;
    private IConnection _connection = null!;
    private IChannel _channel = null!;

    private string theQueue => _baseName + "1";

    public async ValueTask InitializeAsync()
    {
        Gh7102Handler.Handled.Clear();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(SchemaName);
        }

        _connection = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }
            .CreateConnectionAsync();
        _channel = await _connection.CreateChannelAsync();
    }

    private async Task startAsync(bool quorum)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh7102";
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

                var rabbit = opts.UseRabbitMq().AutoProvision().DisableDeadLetterQueueing();
                if (quorum) rabbit.UseQuorumQueues();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh7102Handler));

                opts.MessagePartitioning.ByMessage<Gh7102Message>(x => x.Group);
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedRabbitQueues(_baseName, 2,
                        queues => queues.ConfigureListening(x => x.PreFetchCount(PreFetch).UseInterop(_mapper)));
                    topology.Message<Gh7102Message>();
                });
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await _channel.QueueDeleteAsync(_baseName + "1");
        await _channel.QueueDeleteAsync(_baseName + "2");
        await _channel.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private IListeningAgent theSlot =>
        _host!.GetRuntime().Endpoints.FindListeningAgent(new Uri("rabbitmq://queue/" + theQueue))!;

    // Straight to the slot's queue, as another node's publisher would send it
    private async Task publishAsync(int from)
    {
        for (var i = from; i < from + PerGroup; i++)
        {
            foreach (var group in Groups)
            {
                var properties = new BasicProperties
                {
                    MessageId = Guid.NewGuid().ToString(),
                    Type = typeof(Gh7102Message).ToMessageTypeName(),
                    ContentType = "application/json",
                    Persistent = true,
                    Headers = new Dictionary<string, object?> { [EnvelopeConstants.GroupIdKey] = group }
                };

                await _channel.BasicPublishAsync("", theQueue, false, properties,
                    JsonSerializer.SerializeToUtf8Bytes(new Gh7102Message(group, i)), TestContext.Current.CancellationToken);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_slot_pauses_for_every_outage_and_each_group_stays_in_order(bool quorum)
    {
        await startAsync(quorum);

        // Twice, because the companion queue that has to notice lives on through the slot's pause
        for (var outage = 1; outage <= 2; outage++)
        {
            var before = _mapper.Deliveries;

            await executeAsync($"alter table {SchemaName}.wolverine_incoming_envelopes rename to incoming_away");
            await publishAsync((outage - 1) * PerGroup + 1);

            await waitUntilAsync(() => theSlot.Status == ListeningStatus.Paused,
                () => $"the slot never paused in outage {outage}: it is {theSlot.Status} after {_mapper.Deliveries - before} deliveries");

            // Longer than the first two probes
            (await SpecAssert.ContinuallyAsync("theSlot.Status", () => theSlot.Status, ListeningStatus.Paused, 6.Seconds(),
                cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("the slot stays paused");

            // What the consumer had prefetched. Before the fix this was thousands
            (_mapper.Deliveries - before).ShouldBeLessThanOrEqualTo(PreFetch);
            (await _channel.MessageCountAsync(theQueue, TestContext.Current.CancellationToken)).ShouldBe((uint)(PerGroup * Groups.Length));

            await executeAsync($"alter table {SchemaName}.incoming_away rename to wolverine_incoming_envelopes");

            var expected = outage * PerGroup * Groups.Length;
            await waitUntilAsync(() => Gh7102Handler.Handled.Count >= expected,
                () => $"handled only {Gh7102Handler.Handled.Count} of {expected}");
            await Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);

            foreach (var group in Groups)
            {
                Gh7102Handler.Handled.Where(x => x.Group == group).Select(x => x.Number)
                    .ShouldBe(Enumerable.Range(1, outage * PerGroup), $"group {group} after outage {outage}");
            }

            theSlot.Status.ShouldBe(ListeningStatus.Accepting);
        }
    }

    private static async Task waitUntilAsync(Func<bool> condition, Func<string> failure)
    {
        var deadline = DateTime.UtcNow.Add(30.Seconds());
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(failure());
            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.CreateCommand(sql).ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Maps what this test needs, and counts every delivery the consumer gets</summary>
    private class DeliveryCountingMapper : IRabbitMqEnvelopeMapper
    {
        private int _deliveries;

        public int Deliveries => Volatile.Read(ref _deliveries);

        public void MapIncomingToEnvelope(Envelope envelope, IReadOnlyBasicProperties incoming)
        {
            Interlocked.Increment(ref _deliveries);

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

public record Gh7102Message(string Group, int Number);

public static class Gh7102Handler
{
    public static ConcurrentQueue<Gh7102Message> Handled { get; } = new();

    public static void Handle(Gh7102Message message) => Handled.Enqueue(message);
}
