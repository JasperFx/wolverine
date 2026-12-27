using System.Text;
using System.Text.Json;
using Azure.Messaging.EventHubs;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Util;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class EventHubInteropTests
{
    private static readonly DateTimeOffset theArrival = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    private static byte[] utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static EventData received(string body, string? partitionKey = null,
        Dictionary<string, object>? properties = null, Dictionary<string, object>? systemProperties = null)
    {
        return EventHubsModelFactory.EventData(new BinaryData(body), properties, systemProperties, partitionKey,
            sequenceNumber: 1, offsetString: "1", enqueuedTime: theArrival);
    }

    private static async Task<AzureEventHub> hubAsync(Action<WolverineOptions> configure)
    {
        var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.UseAzureEventHubs("Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b");
            configure(opts);
            opts.StubAllExternalTransports();
        }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var hub = runtime.Options.AzureEventHubsTransport().Hubs["orders"];
        hub.Compile(runtime);
        hub.EnvelopeMapper ??= hub.BuildMapper(runtime);
        await host.StopAsync(TestContext.Current.CancellationToken);
        return hub;
    }

    [Fact]
    public void the_key_of_a_kafka_record_counts_as_the_key()
    {
        var kafka = new Dictionary<string, object> { [EventHubInterop.KafkaKeyProperty] = utf8("kafka") };

        // The first is what Microsoft documents. Azure and the emulator have been seen to fill in both
        EventHubInterop.KeyOf(received("{}", systemProperties: kafka)).ShouldBe("kafka");
        EventHubInterop.KeyOf(received("{}", "amqp", systemProperties: kafka)).ShouldBe("amqp");
        EventHubInterop.KeyOf(received("{}")).ShouldBeNull();
    }

    // What Wolverine's Kafka transport writes. An event's own properties for these are out of a Kafka client's reach
    [Fact]
    public void the_default_mapper_reads_wolverine_headers_written_through_kafka()
    {
        var id = Guid.NewGuid();
        var data = received("{}", properties: new Dictionary<string, object>
        {
            [EnvelopeConstants.IdKey] = utf8(id.ToString()),
            [EnvelopeConstants.MessageTypeKey] = utf8("order"),
            [EnvelopeConstants.ContentTypeKey] = utf8("application/json"),
            [EnvelopeConstants.CorrelationIdKey] = utf8("abc"),
            [EnvelopeConstants.TenantIdKey] = utf8("blue")
        });

        var envelope = new Envelope();
        new EventHubEnvelopeMapper(new AzureEventHubsTransport().Hubs["orders"]).MapIncomingToEnvelope(envelope, data);

        envelope.Id.ShouldBe(id);
        envelope.MessageType.ShouldBe("order");
        envelope.ContentType.ShouldBe("application/json");
        envelope.CorrelationId.ShouldBe("abc");
        envelope.TenantId.ShouldBe("blue");
    }

    [Fact]
    public async Task raw_json_is_received_with_the_given_options()
    {
        var hub = await hubAsync(opts => opts.ListenToAzureEventHub("orders").ReceiveRawJson<RawOrder>(
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));

        var envelope = new Envelope();
        hub.EnvelopeMapper!.MapIncomingToEnvelope(envelope, received("""{"order_number":7}""",
            properties: new Dictionary<string, object> { ["color"] = utf8("grün"), [EnvelopeConstants.MessageTypeKey] = "other" }));

        envelope.MessageType.ShouldBe(typeof(RawOrder).ToMessageTypeName());
        envelope.SentAt.ShouldBe(theArrival);
        envelope.Headers["color"].ShouldBe("grün");
        envelope.Headers.ContainsKey(EnvelopeConstants.MessageTypeKey).ShouldBeFalse();
        envelope.Serializer!.ReadFromData(typeof(RawOrder), envelope).ShouldBe(new RawOrder(7));
    }

    [Fact]
    public async Task raw_json_is_sent_without_any_metadata()
    {
        var hub = await hubAsync(opts => opts.PublishMessage<RawOrder>().ToAzureEventHub("orders")
            .PublishRawJson(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));

        var envelope = new Envelope(new RawOrder(7)) { Serializer = hub.DefaultSerializer };
        envelope.Headers["color"] = "green";
        var data = new EventData();
        hub.EnvelopeMapper!.MapEnvelopeToOutgoing(envelope, data);

        data.EventBody.ToString().ShouldBe("""{"order_number":7}""");
        data.ContentType.ShouldBe("application/json");
        data.Properties.ShouldBeEmpty();
        data.MessageId.ShouldBeNull();
    }

    [Fact]
    public void by_key_concurrency_uses_the_inbox()
    {
        // Built, not started: a durable listener refuses to start without a message store, and this host has none
        using var host = Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.UseAzureEventHubs("Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b");
            opts.ListenToAzureEventHub("orders").ProcessConcurrentlyByKey(PartitionSlots.Five);
            opts.StubAllExternalTransports();
        }).Build();

        var runtime = host.GetRuntime();
        var hub = runtime.Options.AzureEventHubsTransport().Hubs["orders"];
        hub.Compile(runtime);

        hub.GroupByKey.ShouldBeTrue();
        hub.GroupShardingSlotNumber.ShouldBe(PartitionSlots.Five);
        hub.Mode.ShouldBe(EndpointMode.Durable);
    }

    [Fact]
    public async Task dead_letters_stay_in_storage_unless_the_listener_asks_for_the_hub()
    {
        var hub = await hubAsync(opts => opts.ListenToAzureEventHub("orders"));
        hub.DeadLetterStorage.ShouldBe(DeadLetterStorageMode.Durable);
        hub.Parent.Hubs.Contains(DeadLetterQueueConstants.DefaultQueueName).ShouldBeFalse();

        hub = await hubAsync(opts => opts.ListenToAzureEventHub("orders").EnableNativeDeadLetterQueue());
        hub.DeadLetterStorage.ShouldBe(DeadLetterStorageMode.Native);
        hub.Parent.Hubs.Contains(DeadLetterQueueConstants.DefaultQueueName).ShouldBeTrue();
    }

    [Fact]
    public async Task a_listener_on_the_dead_letter_hub_does_not_feed_itself()
    {
        var hub = await hubAsync(opts =>
        {
            opts.UseAzureEventHubs("Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b").DeadLetterHubName("orders");
            opts.ListenToAzureEventHub("orders").EnableNativeDeadLetterQueue();
        });

        hub.DeadLetterStorage.ShouldBe(DeadLetterStorageMode.Durable);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task a_dead_letter_that_is_too_large_goes_without_its_stack_trace(int refusals, bool sent)
    {
        var inner = new PickySender(refusals);
        var envelope = new Envelope { Data = [1] };
        envelope.Headers[DeadLetterQueueConstants.ExceptionStackHeader] = "at Somewhere()";
        envelope.Headers[DeadLetterQueueConstants.ExceptionMessageHeader] = "boom";

        var sender = new DeadLetterHubSender(inner);

        if (sent) await sender.SendAsync(envelope);
        else await Should.ThrowAsync<MessageTooLargeException>(() => sender.SendAsync(envelope).AsTask());

        inner.Attempts.ShouldBe(2);
        envelope.Headers.ContainsKey(DeadLetterQueueConstants.ExceptionStackHeader).ShouldBeFalse();
        envelope.Headers[DeadLetterQueueConstants.ExceptionMessageHeader].ShouldBe("boom");
    }

    private class PickySender(int refusals) : ISender
    {
        public int Attempts { get; private set; }
        public bool SupportsNativeScheduledSend => false;
        public Uri Destination { get; } = AzureEventHubsEndpointUri.Hub("dead");
        public Task<bool> PingAsync() => Task.FromResult(true);

        public ValueTask SendAsync(Envelope envelope)
        {
            return ++Attempts <= refusals
                ? throw new MessageTooLargeException(envelope, 1, "too large")
                : ValueTask.CompletedTask;
        }
    }
}

public record RawOrder(int OrderNumber);

public static class RawOrderHandler
{
    public static void Handle(RawOrder order)
    {
    }
}
