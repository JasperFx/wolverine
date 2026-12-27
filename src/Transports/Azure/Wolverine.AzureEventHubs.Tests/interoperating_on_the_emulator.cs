using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;
using Azure.Messaging.EventHubs.Producer;
using Azure.Storage.Blobs;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Postgresql;
using Wolverine.Runtime.Interop;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

/// <summary>
/// Dead letter hub, concurrency by key, raw JSON and CloudEvents. Listens to hub9 and hub10, dead letters into hub8
/// </summary>
public class interoperating_on_the_emulator : IAsyncLifetime
{
    private readonly string theRun = Guid.NewGuid().ToString("N");
    private readonly BlobContainerClient theCheckpoints = Checkpoints.NewContainer();
    private readonly List<IHost> _running = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _running.ToArray()) await stopAsync(host);
        await theCheckpoints.DeleteIfExistsAsync();
    }

    private async Task<IHost> startAsync(Action<WolverineOptions, AzureEventHubsConfiguration> configure)
    {
        var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.BrokerInitializationTimeout = TimeSpan.Zero;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(InteropHandler));
            opts.Services.AddResourceSetupOnStartup();
            configure(opts, opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString)
                .CheckpointToBlobStorage(theCheckpoints).DeadLetterHubName("hub8"));
        }).StartAsync(TestContext.Current.CancellationToken);

        _running.Add(host);
        return host;
    }

    private async Task stopAsync(IHost host)
    {
        _running.Remove(host);
        await host.StopAsync();
        host.Dispose();
    }

    private static void listenIn(EndpointMode mode, WolverineOptions opts, AzureEventHubListenerConfiguration listener)
    {
        switch (mode)
        {
            case EndpointMode.Inline:
                listener.ProcessInline();
                break;
            case EndpointMode.BufferedInMemory:
                listener.BufferedInMemory();
                break;
            default:
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "eventhubs_interop");
                listener.UseDurableInbox();
                break;
        }
    }

    // As an application without Wolverine would send it
    private static async Task sendAsync(string hub, string? key, params EventData[] events)
    {
        await using var producer = new EventHubProducerClient(Servers.AzureEventHubsConnectionString, hub);
        await producer.SendAsync(events, new SendEventOptions { PartitionKey = key }, TestContext.Current.CancellationToken);
    }

    private static async Task<EventData> readAsync(string hub, Func<EventData, bool> isExpected, int seconds = 45)
    {
        await using var consumer = new EventHubConsumerClient("group1", Servers.AzureEventHubsConnectionString, hub);
        using var timeout = new CancellationTokenSource(seconds.Seconds());

        await foreach (var received in consumer.ReadEventsAsync(timeout.Token))
        {
            if (isExpected(received.Data)) return received.Data;
        }

        throw new TimeoutException();
    }

    private Task<EventData> readDeadLetterAsync()
    {
        return readAsync("hub8", x => Encoding.UTF8.GetString(x.EventBody.ToMemory().Span).Contains(theRun));
    }

    private async Task<int> finishedPartitionsAsync(string hub)
    {
        // A partition that has finished nothing still has the checkpoint made for its starting position
        var store = new BlobCheckpointStore(theCheckpoints);
        await using var producer = new EventHubProducerClient(Servers.AzureEventHubsConnectionString, hub);
        var finished = 0;
        foreach (var partition in await producer.GetPartitionIdsAsync())
        {
            var end = await producer.GetPartitionPropertiesAsync(partition);
            var checkpoint = await store.GetCheckpointAsync(producer.FullyQualifiedNamespace, hub, "$Default", partition,
                TestContext.Current.CancellationToken);
            if (end.IsEmpty || checkpoint.StartingPosition ==
                EventPosition.FromOffset(end.LastEnqueuedOffsetString, false)) finished++;
        }

        return finished;
    }

    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Durable)]
    public async Task a_failed_message_goes_to_the_dead_letter_hub(EndpointMode mode)
    {
        var host = await startAsync((opts, _) => listenIn(mode, opts,
            opts.ListenToAzureEventHub("hub9").DefaultIncomingMessage<Doomed>().EnableNativeDeadLetterQueue()));

        // Large enough for the envelope to keep it in a pooled array
        var body = JsonSerializer.Serialize(new Doomed(theRun, new string('x', 100_000)));
        await sendAsync("hub9", "the-key", new EventData(body) { Properties = { ["color"] = "green" } });

        var dead = await readDeadLetterAsync();
        dead.EventBody.ToString().ShouldBe(body);
        dead.PartitionKey.ShouldBe("the-key");
        dead.Properties["color"].ShouldBe("green");
        dead.Properties[EnvelopeConstants.MessageTypeKey].ShouldBe(typeof(Doomed).FullName);
        dead.Properties[DeadLetterQueueConstants.ExceptionTypeHeader].ShouldBe(typeof(DivideByZeroException).FullName);
        dead.Properties[DeadLetterQueueConstants.ExceptionMessageHeader].ShouldBe("doomed");
        dead.Properties[DeadLetterQueueConstants.OriginalDestinationHeader].ShouldBe("eventhubs://hub/hub9");
        dead.Properties.ShouldContainKey(DeadLetterQueueConstants.OriginalPartitionHeader);
        dead.Properties.ShouldContainKey(DeadLetterQueueConstants.OriginalOffsetHeader);

        // The original is finished
        await stopAsync(host);
        (await finishedPartitionsAsync("hub9")).ShouldBe(4);
        InteropHandler.Attempts(theRun).ShouldBe(1);
    }

    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    public async Task a_missing_dead_letter_hub_loses_nothing(EndpointMode mode)
    {
        var first = await startAsync((opts, hubs) =>
        {
            hubs.DeadLetterHubName("no-such-hub");
            listenIn(mode, opts, opts.ListenToAzureEventHub("hub9").DefaultIncomingMessage<Doomed>().EnableNativeDeadLetterQueue());
        });

        first.GetRuntime().Endpoints.FindListeningAgent(AzureEventHubsEndpointUri.Hub("hub9")).ShouldBeOfType<ListeningAgent>()
            .Listener.ShouldBeOfType<EventHubListener>().DeadLetterRedeliveryDelay = 100.Milliseconds();

        var body = JsonSerializer.Serialize(new Doomed(theRun, new string('x', 100_000)));
        await sendAsync("hub9", "the-key", new EventData(body));

        // Tried again, not dropped
        await InteropHandler.WaitForAttemptsAsync(theRun, 2);
        await stopAsync(first);
        (await finishedPartitionsAsync("hub9")).ShouldBe(3);

        await startAsync((opts, _) => listenIn(mode, opts,
            opts.ListenToAzureEventHub("hub9").DefaultIncomingMessage<Doomed>().EnableNativeDeadLetterQueue()));
        (await readDeadLetterAsync()).EventBody.ToString().ShouldBe(body);
    }

    [Fact]
    public async Task with_a_message_store_a_missing_dead_letter_hub_falls_back_to_it()
    {
        var host = await startAsync((opts, hubs) =>
        {
            hubs.DeadLetterHubName("no-such-hub");
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "eventhubs_interop");
            opts.ListenToAzureEventHub("hub9").DefaultIncomingMessage<Doomed>().BufferedInMemory().EnableNativeDeadLetterQueue();
        });

        await sendAsync("hub9", null, new EventData(JsonSerializer.Serialize(new Doomed(theRun, ""))));

        var store = host.GetRuntime().Storage;
        for (var i = 0; i < 300; i++)
        {
            var stored = await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery(TimeRange.AllTime()) { PageSize = 1000 },
                TestContext.Current.CancellationToken);
            if (stored.Envelopes.Any(x => Encoding.UTF8.GetString(x.Envelope.Data!).Contains(theRun))) return;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("Never reached the dead letter storage");
    }

    [Fact]
    public async Task auto_provision_notices_a_missing_dead_letter_hub()
    {
        var ex = await Should.ThrowAsync<Exception>(() => startAsync((opts, hubs) =>
        {
            hubs.DeadLetterHubName("no-such-hub").AutoProvision();
            opts.ListenToAzureEventHub("hub9").EnableNativeDeadLetterQueue();
        }));

        ex.ToString().ShouldContain("no-such-hub");
    }

    [Fact]
    public async Task by_key_concurrency_keeps_each_key_in_order_within_a_partition()
    {
        await startAsync((opts, _) =>
        {
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "eventhubs_interop");
            opts.ListenToAzureEventHub("hub9").DefaultIncomingMessage<Keyed>().ProcessConcurrentlyByKey(PartitionSlots.Five);
        });

        // The service places the keys. With 12 keys in 4 partitions, some have to share one
        var keys = Enumerable.Range(0, 12).Select(x => $"key{x}").ToArray();
        await Task.WhenAll(keys.Select(key => sendAsync("hub9", key, Enumerable.Range(0, 5)
            .Select(i => new EventData(JsonSerializer.Serialize(new Keyed(theRun, key, i)))).ToArray())));

        var handled = await InteropHandler.WaitForKeyedAsync(theRun, 60);

        foreach (var group in handled.GroupBy(x => x.Key))
        {
            group.Select(x => x.Number).ShouldBe([0, 1, 2, 3, 4], group.Key);
            group.Select(x => x.GroupId).Distinct().ShouldBe([group.Key]);
        }

        handled.Max(x => x.InFlightInPartition).ShouldBeGreaterThan(1);
    }

    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Durable)]
    public async Task raw_json_both_ways(EndpointMode mode)
    {
        var snakeCase = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var host = await startAsync((opts, _) =>
        {
            listenIn(mode, opts, opts.ListenToAzureEventHub("hub9").ReceiveRawJson<Plain>(snakeCase));
            var publish = opts.PublishMessage<Plain>().ToAzureEventHub("hub9").PublishRawJson(snakeCase);
            if (mode == EndpointMode.Inline) publish.SendInline();
        });

        await host.MessageBus().PublishAsync(new Plain(theRun, 7));
        (await InteropHandler.WaitForPlainAsync(theRun)).Message.SomeNumber.ShouldBe(7);

        var data = await readAsync("hub9", x => Encoding.UTF8.GetString(x.EventBody.ToMemory().Span).Contains(theRun));
        data.EventBody.ToString().ShouldBe($$"""{"run":"{{theRun}}","some_number":7}""");
        data.Properties.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Durable)]
    public async Task receives_cloud_events(EndpointMode mode)
    {
        await startAsync((opts, _) =>
        {
            listenIn(mode, opts, opts.ListenToAzureEventHub("hub9").InteropWithCloudEvents());
        });

        var id = Guid.NewGuid();
        await sendAsync("hub9", null, new EventData(
            $$"""{"specversion":"1.0","id":"{{id}}","source":"shop","type":"com.example.plain","datacontenttype":"application/json","color":"green","data":{"run":"{{theRun}}","someNumber":7} }""")
        {
            // As the CloudEvents specification asks of senders over AMQP
            ContentType = "application/cloudevents+json; charset=utf-8"
        });

        var (message, envelope) = await InteropHandler.WaitForPlainAsync(theRun);
        message.SomeNumber.ShouldBe(7);
        envelope.Id.ShouldBe(id);
        envelope.Source.ShouldBe("shop");
        envelope.Headers["color"].ShouldBe("green");
    }

    [Fact]
    public async Task sends_cloud_events()
    {
        var host = await startAsync((opts, _) =>
        {
            opts.PublishMessage<Plain>().ToAzureEventHub("hub9").InteropWithCloudEvents();
        });

        await host.MessageBus().PublishAsync(new Plain(theRun, 7));

        var data = await readAsync("hub9", x => Encoding.UTF8.GetString(x.EventBody.ToMemory().Span).Contains(theRun));
        using var json = JsonDocument.Parse(data.EventBody.ToMemory());
        json.RootElement.GetProperty("specversion").GetString().ShouldBe("1.0");
        json.RootElement.GetProperty("type").GetString().ShouldBe("com.example.plain");
        json.RootElement.GetProperty("data").GetProperty("someNumber").GetInt32().ShouldBe(7);
    }

    [Fact]
    public async Task an_unknown_cloud_event_goes_to_the_dead_letter_hub()
    {
        await startAsync((opts, _) =>
        {
            opts.UnknownMessageBehavior = UnknownMessageBehavior.DeadLetterQueue;
            opts.ListenToAzureEventHub("hub9").InteropWithCloudEvents().BufferedInMemory().EnableNativeDeadLetterQueue();
        });

        await sendAsync("hub9", null, new EventData(
            $$"""{"specversion":"1.0","id":"{{theRun}}","source":"shop","type":"com.example.unknown","data":{} }"""));

        (await readDeadLetterAsync()).Properties[DeadLetterQueueConstants.ExceptionTypeHeader]
            .ShouldBe(typeof(UnknownMessageTypeNameException).FullName);
    }
}

public record Doomed(string Run, string Filler);

[MessageIdentity("com.example.plain")]
public record Plain(string Run, int SomeNumber);

public record Keyed(string Run, string Key, int Number);

public record HandledKey(string Run, string Key, int Number, string? GroupId, int InFlightInPartition);

public static class InteropHandler
{
    private static readonly ConcurrentQueue<string> _attempts = new();
    private static readonly ConcurrentQueue<(Plain Message, Envelope Envelope)> _plain = new();
    private static readonly List<HandledKey> _keyed = [];
    private static readonly Dictionary<int, int> _inFlight = [];

    public static void Handle(Doomed message)
    {
        _attempts.Enqueue(message.Run);
        throw new DivideByZeroException("doomed");
    }

    public static void Handle(Plain message, Envelope envelope) => _plain.Enqueue((message, envelope));

    public static async Task Handle(Keyed message, Envelope envelope)
    {
        var partition = envelope.PartitionId ?? -1;
        int inFlight;
        lock (_keyed) inFlight = _inFlight[partition] = _inFlight.GetValueOrDefault(partition) + 1;

        // The first of a key takes the longest, so the others overtake it if they can
        await Task.Delay(100 - message.Number * 20);

        lock (_keyed)
        {
            _inFlight[partition]--;
            _keyed.Add(new HandledKey(message.Run, message.Key, message.Number, envelope.GroupId, inFlight));
        }
    }

    public static int Attempts(string run) => _attempts.Count(x => x == run);

    public static async Task WaitForAttemptsAsync(string run, int count)
    {
        await waitAsync(() => Attempts(run) >= count);
    }

    public static async Task<(Plain Message, Envelope Envelope)> WaitForPlainAsync(string run)
    {
        await waitAsync(() => _plain.Any(x => x.Message.Run == run));
        return _plain.First(x => x.Message.Run == run);
    }

    public static async Task<IReadOnlyList<HandledKey>> WaitForKeyedAsync(string run, int count)
    {
        IReadOnlyList<HandledKey> handled = [];
        await waitAsync(() =>
        {
            lock (_keyed) handled = _keyed.Where(x => x.Run == run).ToArray();
            return handled.Count >= count;
        });
        return handled;
    }

    private static async Task waitAsync(Func<bool> condition)
    {
        // The emulator now and then takes about 14 seconds to replay old events
        for (var i = 0; i < 900 && !condition(); i++) await Task.Delay(50);
        condition().ShouldBeTrue();
    }
}
