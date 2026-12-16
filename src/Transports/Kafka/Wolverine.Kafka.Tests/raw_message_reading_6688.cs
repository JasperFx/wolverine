using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Tracking;
using Wolverine.Util;
using Xunit;

namespace Wolverine.Kafka.Tests;

// GH-6688. A contract test of a raw JSON listener reads the sample payload exactly as the listener would: through the
// topic's own mapper (ReceiveRawJson<T>()'s, or the Wolverine one) and the serializer the handler pipeline picks. It
// needs no broker, so the host stubs its transports.

public record RawInventoryChanged(Guid ProductId, int Inventory);

public record RawPriceChanged(Guid ProductId, decimal OldPrice, decimal NewPrice);

public record RawUnhandled(Guid Id);

public static class RawContractHandlers
{
    public static void Handle(RawInventoryChanged message)
    {
    }

    public static void Handle(RawPriceChanged message)
    {
    }
}

public class raw_message_reading_6688 : IAsyncLifetime
{
    private static readonly Guid Product = Guid.Parse("0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69");
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString);

                // Wolverine's default System.Text.Json settings: camel case, case-insensitive reads
                opts.ListenToKafkaTopic("inventories").ReceiveRawJson<RawInventoryChanged>();

                // The pricing system writes snake case
                opts.ListenToKafkaTopic("price-changes").ReceiveRawJson<RawPriceChanged>(
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });

                // The Wolverine mapper: the message type travels in a header
                opts.ListenToKafkaTopic("wolverine-records");

                opts.ListenToKafkaTopic("unhandled").ReceiveRawJson<RawUnhandled>();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RawContractHandlers));
                opts.StubAllExternalTransports();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Configuration.Endpoint endpoint(string topic)
        => _host.GetRuntime().Endpoints.EndpointFor(new Uri($"kafka://topic/{topic}"))!;

    [Fact]
    public async Task reads_raw_json_with_the_default_settings()
    {
        const string sent = """
            {
              "productId": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69",
              "inventory": 5
            }
            """;

        var received = await endpoint("inventories").ReadRawMessageAsync<RawInventoryChanged>(sent);

        received.ShouldBe(new RawInventoryChanged(Product, 5));
    }

    [Fact]
    public async Task reads_raw_json_with_the_listeners_own_json_options()
    {
        const string sent = """{ "product_id": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69", "old_price": 10.00, "new_price": 12.50 }""";

        var received = await endpoint("price-changes").ReadRawMessageAsync(sent);

        received.ShouldBe(new RawPriceChanged(Product, 10.00m, 12.50m));
    }

    [Fact]
    public async Task a_payload_that_does_not_fit_the_contract_reads_wrongly_or_throws()
    {
        // Snake case on the camel case listener: nothing binds
        var received = await endpoint("inventories")
            .ReadRawMessageAsync<RawInventoryChanged>("""{ "product_id": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69", "inventory": 5 }""");
        received.ProductId.ShouldBe(Guid.Empty);

        await Should.ThrowAsync<JsonException>(() => endpoint("inventories").ReadRawMessageAsync("{ not json"));
    }

    [Fact]
    public async Task the_wolverine_mapper_reads_the_message_type_from_its_header()
    {
        var headers = new Dictionary<string, string?>
        {
            [EnvelopeConstants.MessageTypeKey] = typeof(RawInventoryChanged).ToMessageTypeName(),
            [EnvelopeConstants.ContentTypeKey] = EnvelopeConstants.JsonContentType
        };

        var received = await endpoint("wolverine-records")
            .ReadRawMessageAsync("""{ "productId": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69", "inventory": 2 }""", headers);

        received.ShouldBe(new RawInventoryChanged(Product, 2));
    }

    [Fact]
    public async Task no_message_type_at_all_says_how_to_name_one()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            endpoint("wolverine-records").ReadRawMessageAsync("{}"));

        ex.Message.ShouldContain("ReceiveRawJson<T>()");
    }

    [Fact]
    public async Task a_message_type_this_application_does_not_handle()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            endpoint("unhandled").ReadRawMessageAsync("""{ "id": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69" }"""));

        ex.Message.ShouldContain("has no handler for that message type");
    }

    [Fact]
    public async Task asking_for_the_wrong_type()
    {
        await Should.ThrowAsync<InvalidCastException>(() =>
            endpoint("inventories").ReadRawMessageAsync<RawPriceChanged>("{}"));
    }

    [Fact]
    public void a_kafka_topic_supports_raw_message_reading()
    {
        endpoint("inventories").SupportsRawMessageReading.ShouldBeTrue();
    }
}
